using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using PcCleaner.Core;

namespace PcCleaner.Translate;

public sealed class TranslateResult
{
    public bool Ok { get; set; }
    public string Text { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Error { get; set; }
    public long ElapsedMs { get; set; }
    public bool FromCache { get; set; }
}

/// <summary>翻译引擎：内置本地小模型（GGUF）/ 本地大模型（Ollama、OpenAI 兼容）/ 免费在线接口。</summary>
public sealed class Translator
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(120)
    };

    /// <summary>统一的提示词：一句话给译文，单词额外给中文释义（相当于词典）。</summary>
    public static string SystemPrompt { get; set; } =
        "你是翻译和词典助手。把用户输入翻译成中文；输入是中文时翻译成英文。" +
        "如果输入只是一个单词或短语，先给译文，然后另起一行给中文释义（词性 + 常用义项）。" +
        "只输出译文和释义，不要加“翻译：”之类的说明，不要 Markdown。";

    // 简单结果缓存：同一个词来回看时秒出，也省得反复加载模型
    private static readonly Dictionary<string, TranslateResult> Cache = new(StringComparer.OrdinalIgnoreCase);
    private const int CacheMax = 300;

    /// <summary>
    /// 缓存用的模型身份：内置引擎取"实际解析到的文件名 + 字节数"，换了模型文件就一定换键；
    /// 其它引擎沿用配置里的模型名。
    /// </summary>
    private static string ModelIdentity(string engine, AppConfig cfg)
    {
        if (engine == "local-gguf")
        {
            try
            {
                var p = LocalGgufEngine.ResolvePath(cfg.GgufModel);
                if (!string.IsNullOrEmpty(p))
                {
                    var fi = new FileInfo(p);
                    return fi.Name + "#" + fi.Length;
                }
            }
            catch { }
            return "(no-model)";
        }
        return cfg.GgufModel ?? "";
    }

    public async Task<TranslateResult> TranslateAsync(string text, AppConfig cfg, CancellationToken ct,
        Action<string> onPartial = null)
    {
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0) return new TranslateResult { Ok = false, Error = "没有取到需要翻译的文字" };
        if (text.Length > 1500) text = text.Substring(0, 1500);

        var engine = string.IsNullOrWhiteSpace(cfg.TranslateEngine) ? "local-gguf" : cfg.TranslateEngine;
        // 缓存键要带上"真正用到的模型身份"，否则换了模型文件（名字没变、或配置留空按体积取最大的）还会命中旧模型的译文
        var cacheKey = engine + "|" + (cfg.LocalModel ?? "") + "|" + ModelIdentity(engine, cfg) + "|" + text;
        if (engine != "online-google")
        {
            lock (Cache)
                if (Cache.TryGetValue(cacheKey, out var hit))
                    return new TranslateResult
                    {
                        Ok = true, Text = hit.Text, Provider = hit.Provider, FromCache = true, ElapsedMs = 0
                    };
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var result = engine switch
            {
                "local-gguf" => await LocalGgufEngine.TranslateAsync(text, cfg, onPartial, ct),
                "local-openai" => await TranslateOpenAiAsync(text, cfg, ct),
                "online-mymemory" => await TranslateMyMemoryAsync(text, cfg, ct),
                "online-google" => await TranslateGoogleAsync(text, cfg, ct),
                _ => await TranslateOllamaAsync(text, cfg, onPartial, ct)
            };

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            if (result.Ok)
            {
                lock (Cache)
                {
                    if (Cache.Count >= CacheMax) Cache.Clear();
                    Cache[cacheKey] = new TranslateResult { Ok = true, Text = result.Text, Provider = result.Provider };
                }
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            return new TranslateResult { Ok = false, Error = "翻译请求超时或已取消（首次调用本地大模型可能要加载模型，稍后重试会快很多）", Provider = EngineName(engine) };
        }
        catch (HttpRequestException ex)
        {
            Log.Warn($"[翻译] {engine} 连接失败：{ex.Message}");
            return new TranslateResult
            {
                Ok = false,
                Error = "连不上翻译引擎（" + (engine == "local-openai" ? "OpenAI 兼容服务" : "Ollama") +
                        " 未启动或地址不对）。请确认服务已运行，地址填 " + ModelCatalog.DefaultBase(engine) + "。",
                Provider = EngineName(engine)
            };
        }
        catch (Exception ex)
        {
            Log.Warn($"[翻译] {engine} 失败：{ex.Message}");
            return new TranslateResult { Ok = false, Error = ex.Message, Provider = EngineName(engine) };
        }
    }

    public static string EngineName(string engine) => engine switch
    {
        "local-gguf" => "内置本地模型",
        "local-openai" => "本地 OpenAI 兼容接口",
        "online-mymemory" => "在线 MyMemory",
        "online-google" => "在线 Google",
        _ => "本地 Ollama"
    };

    // ---------------- 本地 Ollama（流式，显示首个字更快） ----------------
    private static async Task<TranslateResult> TranslateOllamaAsync(string text, AppConfig cfg, Action<string> onPartial, CancellationToken ct)
    {
        // 用户可能把地址填成 .../v1 或 .../api，这里统一纠正成服务根地址
        var baseUrl = ModelCatalog.NormalizeBase(cfg.LocalBaseUrl);
        if (baseUrl.Length == 0) baseUrl = ModelCatalog.DefaultBase("local-ollama");
        var url = baseUrl + "/api/chat";

        var model = string.IsNullOrWhiteSpace(cfg.LocalModel) ? "qwen3.5:2b-q4_K_M" : cfg.LocalModel.Trim();
        var raw = await PostOllamaAsync(url, model, text, true, onPartial, ct);

        // 个别旧版本 Ollama 不认 think 参数，去掉再试一次
        if (raw.Status == 400 && raw.Body.Contains("think", StringComparison.OrdinalIgnoreCase))
            raw = await PostOllamaAsync(url, model, text, false, onPartial, ct);

        if (raw.Status == 404)
        {
            // 模型没装是最常见的原因：列出已安装模型，便于用户直接改选
            var list = await ModelCatalog.ListAsync("local-ollama", baseUrl, ct);
            var hint = list.Ok
                ? "当前已安装：" + string.Join("、", list.Models.Take(8)) + "。点【刷新模型列表】重新选择。"
                : "请先在命令行执行 ollama list 确认模型名，或 ollama pull " + model + "。";
            return new TranslateResult
            {
                Ok = false,
                Error = $"模型“{model}”不存在（404）。{hint}",
                Provider = "本地 Ollama"
            };
        }
        if (raw.Status is < 200 or >= 300)
            return new TranslateResult { Ok = false, Error = $"Ollama 返回 {raw.Status}：{Trim(raw.Body)}", Provider = "本地 Ollama" };

        var content = CleanOutput(raw.Content ?? raw.Body);
        if (string.IsNullOrWhiteSpace(content))
            return new TranslateResult { Ok = false, Error = "Ollama 没有返回内容（可能是思考型模型只输出了推理过程，可在本机 ollama 里换个非思考模型）", Provider = "本地 Ollama" };

        onPartial?.Invoke(content);
        return new TranslateResult { Ok = true, Text = content, Provider = "本地 Ollama" };
    }

    private sealed record OllamaRaw(int Status, string Body, string Content);

    private static async Task<OllamaRaw> PostOllamaAsync(string url, string model, string text, bool sendThink, Action<string> onPartial, CancellationToken ct)
    {
        var body = new Dictionary<string, object>
        {
            ["model"] = model,
            ["stream"] = true,
            ["keep_alive"] = "30m",
            ["messages"] = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = text }
            },
            ["options"] = new { temperature = 0, top_p = 0.9, num_predict = 320 }
        };
        if (sendThink) body["think"] = false;

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var status = (int)resp.StatusCode;

        if (status is < 200 or >= 300)
            return new OllamaRaw(status, await resp.Content.ReadAsStringAsync(ct), null);

        var sb = new StringBuilder();
        var rawAll = new StringBuilder();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!reader.EndOfStream)
        {
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(line)) continue;
            rawAll.AppendLine(line);
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("error", out var err))
                    return new OllamaRaw(status, err.GetString() ?? line, null);
                if (doc.RootElement.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    sb.Append(c.GetString());
                    onPartial?.Invoke(sb.ToString());
                }
            }
            catch (JsonException) { }
        }

        return new OllamaRaw(status, rawAll.ToString(), sb.ToString());
    }

    // ---------------- 本地 OpenAI 兼容 ----------------
    private static async Task<TranslateResult> TranslateOpenAiAsync(string text, AppConfig cfg, CancellationToken ct)
    {
        var baseUrl = ModelCatalog.NormalizeBase(cfg.LocalBaseUrl);
        if (baseUrl.Length == 0) baseUrl = ModelCatalog.DefaultBase("local-openai");
        var url = baseUrl + "/v1/chat/completions";

        var body = new
        {
            model = string.IsNullOrWhiteSpace(cfg.LocalModel) ? "local-model" : cfg.LocalModel,
            temperature = 0,
            max_tokens = 320,
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = text }
            }
        };

        using var resp = await Http.PostAsync(url,
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return new TranslateResult { Ok = false, Error = $"接口返回 {(int)resp.StatusCode}：{Trim(raw)}", Provider = "本地 OpenAI 兼容接口" };

        using var doc = JsonDocument.Parse(raw);
        var content = doc.RootElement.TryGetProperty("choices", out var choices) &&
                      choices.GetArrayLength() > 0 &&
                      choices[0].TryGetProperty("message", out var msg) &&
                      msg.TryGetProperty("content", out var c)
            ? c.GetString()
            : null;

        return FromContent(content, "本地 OpenAI 兼容接口");
    }

    // ---------------- 在线 MyMemory ----------------
    // MyMemory 是免费「翻译记忆库」：同一句可能返回多条众包译文，首条经常是原样返回、
    // 甚至别的语言的条目（例如 obsolete → "laos na"）。所以这里把所有候选都收集起来，
    // 只挑「确实换了语言、且像目标语言」的那条，都不合格就直接报错，绝不把垃圾当译文。
    private static async Task<TranslateResult> TranslateMyMemoryAsync(string text, AppConfig cfg, CancellationToken ct)
    {
        bool toChinese = !IsChinese(text);
        string target = toChinese
            ? (string.IsNullOrWhiteSpace(cfg.TargetLang) ? "zh-CN" : cfg.TargetLang)
            : "en";
        if (target.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) target = "zh-CN";
        string pair = (IsChinese(text) ? "zh-CN" : "en") + "|" + target;

        // mt=1：让服务器把机器翻译结果也放进来（默认只给记忆库条目，质量更差）
        var url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(text) +
                  "&langpair=" + Uri.EscapeDataString(pair) + "&mt=1";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 PcCleaner/1.3");
        using var resp = await Http.SendAsync(req, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return new TranslateResult
            {
                Ok = false,
                Error = $"MyMemory 返回 HTTP {(int)resp.StatusCode}（免费接口有频率限制，稍后重试或换引擎）",
                Provider = "在线 MyMemory"
            };

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        // 额度用完 / 参数被拒：服务器仍然回 200，但正文是提示语，不能当译文
        bool quota = root.TryGetProperty("quotaFinished", out var q) && q.ValueKind == JsonValueKind.True;
        string detail = root.TryGetProperty("responseDetails", out var rd0) && rd0.ValueKind == JsonValueKind.String
            ? rd0.GetString() ?? "" : "";
        int status = root.TryGetProperty("responseStatus", out var st) && st.ValueKind == JsonValueKind.Number
            ? st.GetInt32() : 200;

        if (quota || detail.Contains("QUOTA", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
            return new TranslateResult
            {
                Ok = false,
                Error = "MyMemory 今日免费额度已用完（每个 IP 每天约 5000 词，这里的提示原文：" +
                        Trim(detail) + "）。明天再用，或改用内置本地模型 / 本地 Ollama / 在线 Google。",
                Provider = "在线 MyMemory"
            };
        if (status != 200 && status != 0)
            return new TranslateResult
            {
                Ok = false,
                Error = $"MyMemory 拒绝了这次请求（responseStatus={status}）：{Trim(detail)}",
                Provider = "在线 MyMemory"
            };

        // 收集所有候选：首选 responseData，再按质量排序取 matches
        var candidates = new List<(string Text, double Score)>();
        if (root.TryGetProperty("responseData", out var rd) &&
            rd.TryGetProperty("translatedText", out var tt) && tt.ValueKind == JsonValueKind.String)
        {
            double m = rd.TryGetProperty("match", out var mm) && mm.ValueKind == JsonValueKind.Number ? mm.GetDouble() : 0;
            candidates.Add((tt.GetString() ?? "", m));
        }
        if (root.TryGetProperty("matches", out var matches) && matches.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in matches.EnumerateArray())
            {
                if (!item.TryGetProperty("translation", out var tv) || tv.ValueKind != JsonValueKind.String) continue;
                double quality = item.TryGetProperty("quality", out var qv) && qv.ValueKind == JsonValueKind.Number ? qv.GetDouble() : 0;
                double m = item.TryGetProperty("match", out var mv) && mv.ValueKind == JsonValueKind.Number ? mv.GetDouble() : 0;
                candidates.Add((tv.GetString() ?? "", quality + m * 10));
            }
        }

        string best = null;
        double bestScore = double.MinValue;
        foreach (var (cand, score) in candidates)
        {
            var c = CleanOutput(cand);
            if (c.Length == 0) continue;
            if (!LooksLikeTranslation(text, c, toChinese)) continue;
            if (score > bestScore) { bestScore = score; best = c; }
        }

        if (best == null)
            return new TranslateResult
            {
                Ok = false,
                Error = "MyMemory 没给出可用译文：它是免费众包记忆库，这个词/句多半只有「原样返回」或别的语言的词条，" +
                        "程序已经把这些都过滤掉了。建议改用内置本地模型或本地 Ollama。",
                Provider = "在线 MyMemory"
            };

        // MyMemory 习惯给短词补一个句号，原文没有标点就去掉
        if (best.Length > 1 && "。.".Contains(best[^1]) && !"。.!?！？".Contains(text.Trim()[^1]))
            best = best.TrimEnd('。', '.').Trim();

        return new TranslateResult { Ok = true, Text = best, Provider = "在线 MyMemory" };
    }

    /// <summary>候选译文是否像「真的翻译过」：不是原样返回，且符合目标语言的字符特征。</summary>
    private static bool LooksLikeTranslation(string source, string candidate, bool toChinese)
    {
        var a = Normalize(source);
        var b = Normalize(candidate);
        if (b.Length == 0) return false;
        if (a == b) return false;                       // 原样返回
        if (b.Contains("MYMEMORY", StringComparison.OrdinalIgnoreCase)) return false;
        if (b.Contains("PLEASE SELECT", StringComparison.OrdinalIgnoreCase)) return false;
        if (b.Contains("NO QUERY", StringComparison.OrdinalIgnoreCase)) return false;
        if (b.Contains("INVALID", StringComparison.OrdinalIgnoreCase)) return false;

        bool hasCjk = HasCjk(candidate);
        if (toChinese) return hasCjk;                    // 译成中文却没有汉字 = 别的语言的词条
        return !hasCjk;                                  // 译成英文却夹着汉字 = 没翻
    }

    private static bool HasCjk(string s)
    {
        foreach (var ch in s)
            if (ch >= 0x4E00 && ch <= 0x9FFF) return true;
        return false;
    }

    private static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in (s ?? "").ToLowerInvariant())
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        return sb.ToString();
    }

    // ---------------- 在线 Google ----------------
    private static async Task<TranslateResult> TranslateGoogleAsync(string text, AppConfig cfg, CancellationToken ct)
    {
        var tl = IsChinese(text) ? "en" : (string.IsNullOrWhiteSpace(cfg.TargetLang) ? "zh-CN" : cfg.TargetLang);
        var url = "https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl=" +
                  Uri.EscapeDataString(tl) + "&dt=t&q=" + Uri.EscapeDataString(text);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 PcCleaner/1.2");
        using var resp = await Http.SendAsync(req, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return new TranslateResult { Ok = false, Error = $"Google 返回 {(int)resp.StatusCode}（国内网络可能不可用）", Provider = "在线 Google" };

        using var doc = JsonDocument.Parse(raw);
        var sb = new StringBuilder();
        if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
        {
            foreach (var seg in doc.RootElement[0].EnumerateArray())
            {
                if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                    sb.Append(seg[0].GetString());
            }
        }
        return FromContent(sb.ToString(), "在线 Google");
    }

    private static TranslateResult FromContent(string content, string provider)
    {
        content = CleanOutput(content);
        if (string.IsNullOrWhiteSpace(content))
            return new TranslateResult { Ok = false, Error = "引擎返回内容为空", Provider = provider };
        return new TranslateResult { Ok = true, Text = content, Provider = provider };
    }

    /// <summary>清理模型输出：去掉代码块、翻译前缀、多余空行。</summary>
    public static string CleanOutput(string content)
    {
        var s = (content ?? string.Empty).Replace("\r\n", "\n").Trim();
        if (s.Length == 0) return s;

        s = s.Trim('`').Trim();
        if (s.StartsWith("```")) s = s.Substring(3);
        s = s.Replace("```", "");

        foreach (var prefix in new[] { "翻译：", "翻译:", "译文：", "译文:" })
        {
            if (s.StartsWith(prefix)) s = s.Substring(prefix.Length).Trim();
        }

        while (s.Contains("\n\n\n")) s = s.Replace("\n\n\n", "\n\n");
        return s.Trim().Trim('"').Trim();
    }

    private static string Trim(string s) => string.IsNullOrEmpty(s) ? "" : (s.Length > 200 ? s.Substring(0, 200) : s);

    public static bool IsChinese(string text)
    {
        foreach (var ch in text)
            if (ch >= 0x4E00 && ch <= 0x9FFF) return true;
        return false;
    }

    public static void ClearCache()
    {
        lock (Cache) Cache.Clear();
    }
}
