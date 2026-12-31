using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using LLama;
using LLama.Common;
using LLama.Sampling;
using PcCleaner.Core;

namespace PcCleaner.Translate;

/// <summary>
/// 内置本地小模型引擎：直接用 llama.cpp（LLamaSharp）加载 GGUF 模型，不需要 Ollama、不需要联网。
/// 模型默认放在 exe 同目录的 models 文件夹里，整个文件夹拷到别的电脑就能用。
/// llama.cpp 的原生库（llama.dll / ggml*.dll）以资源形式嵌在 exe 里，运行时解压到本地缓存再加载，
/// 所以发布出去的仍然只是一个 exe + models 文件夹。
/// </summary>
public static class LocalGgufEngine
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly object LoadLock = new();

    private static LLamaWeights _weights;
    private static string _loadedPath;
    private static bool _nativeReady;
    private static readonly object NativeLock = new();

    /// <summary>模型目录：exe 同目录下的 models。调试运行时向上找项目里的 models。</summary>
    public static string ModelsDir { get; } = FindModelsDir();

    private static string FindModelsDir()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "models");
        try { if (Directory.Exists(beside) && Directory.GetFiles(beside, "*.gguf").Length > 0) return beside; } catch { }

        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 5 && dir != null; i++, dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "models");
                try
                {
                    if (Directory.Exists(candidate) && Directory.GetFiles(candidate, "*.gguf").Length > 0) return candidate;
                }
                catch { }
            }
        }
        catch { }

        return beside;
    }

    /// <summary>当前使用的模型文件路径（按配置名解析，找不到就自动挑体积最大的）。</summary>
    public static string ResolvePath(string configuredName)
    {
        var dir = ModelsDir;

        if (!string.IsNullOrWhiteSpace(configuredName))
        {
            var raw = configuredName.Trim();
            if (Path.IsPathRooted(raw) && File.Exists(raw)) return raw;
        }

        try
        {
            if (!Directory.Exists(dir)) return null;
        }
        catch { return null; }

        if (!string.IsNullOrWhiteSpace(configuredName))
        {
            var name = Path.GetFileName(configuredName.Trim());
            var direct = Path.Combine(dir, name);
            if (File.Exists(direct)) return direct;

            var hit = SafeFiles(dir).FirstOrDefault(f =>
                string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }

        return PickDefault(SafeFiles(dir));
    }

    /// <summary>目录里所有 .gguf 模型（按文件名排序）。</summary>
    public static List<string> ListModels()
    {
        try { return SafeFiles(ModelsDir).Select(Path.GetFileName).OrderBy(n => n).ToList(); }
        catch { return new List<string>(); }
    }

    public static bool HasModel => ResolvePath(null) != null;

    private static IEnumerable<string> SafeFiles(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return Array.Empty<string>();
            return Directory.GetFiles(dir, "*.gguf", SearchOption.TopDirectoryOnly)
                .Where(f => new FileInfo(f).Length > 1024 * 1024)
                .OrderByDescending(f => new FileInfo(f).Length);
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>默认挑体积最大的那个（体积大的一般更聪明）。</summary>
    private static string PickDefault(IEnumerable<string> files)
        => files.OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();

    // ---------------- 翻译 ----------------

    /// <summary>单行输出：只翻译。</summary>
    private const string TranslateOnlyPrompt =
        "把用户输入翻译成中文；输入是中文时翻译成英文。只输出译文本身，不要任何说明、不要引号、不要 Markdown。";

    /// <summary>单词额外要释义时的提示词。</summary>
    private const string ExplainPrompt =
        "你是汉语词典。用一句中文解释用户给出的词：先写词性（如 n./v./adj.，中文词可省），再写最常用的中文意思；" +
        "只输出这一句中文，不要英文，不要重复词条本身，不要列举多个义项编号。";

    public static async Task<TranslateResult> TranslateAsync(string text, AppConfig cfg, Action<string> onPartial, CancellationToken ct)
    {
        var path = ResolvePath(cfg.GgufModel);
        if (path == null)
        {
            return new TranslateResult
            {
                Ok = false,
                Provider = "内置本地模型",
                Error = "没找到内置模型文件。请把 .gguf 模型放到：" + ModelsDir +
                        "（例如 qwen2.5-0.5b-instruct-q4_k_m.gguf），或改用在线的其它引擎。"
            };
        }

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureNative();

            if (_weights == null || !string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
            {
                onPartial?.Invoke("翻译中…（首次使用需要加载模型，约 1-3 秒）");
                var loaded = await Task.Run(() => Load(path), ct).ConfigureAwait(false);
                lock (LoadLock)
                {
                    _weights?.Dispose();
                    _weights = loaded;
                    _loadedPath = path;
                }
            }

            LLamaWeights weights;
            lock (LoadLock) weights = _weights;

            // 先按原文语言定方向，再发指令：之前用的是"中文翻英文/英文翻中文"两可的一句话，
            // 1.5B 这类模型碰到英文长句会犹豫（实测 "The cache has gone stale…" 干脆不动手），
            // 明确告诉它"这是英文，翻成中文"就正常了。
            bool srcIsChinese = HasCjk(text);
            var firstPrompt = srcIsChinese ? ForceEnglishPrompt : ForceChinesePrompt;

            var translated = await RunAsync(weights, path, firstPrompt, text, 220, onPartial, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(translated))
                return new TranslateResult { Ok = false, Provider = "内置本地模型", Error = "模型没有输出内容，可换一个更大的模型试试" };

            var result = Translator.CleanOutput(translated);
            bool partial = false;

            // 小模型常见的“偷懒”：中文输入直接原样抄一遍。发现是原文照抄就换更强的指令再翻一次。
            if (IsEcho(text, result))
            {
                try
                {
                    onPartial?.Invoke("重新翻译…");
                    var forced = HasCjk(text) ? ForceEnglishPrompt : ForceChinesePrompt;
                    var again = await RunAsync(weights, path, forced, text, 260, null, ct).ConfigureAwait(false);
                    var againClean = Translator.CleanOutput(again);

                    // 重试后必须真的换了语言：中文输入得出现英文、英文输入得出现汉字，否则算失败
                    bool langOk = !string.IsNullOrWhiteSpace(againClean) && !IsEcho(text, againClean) &&
                                  (HasCjk(text) ? !HasCjk(againClean) : HasCjk(againClean));
                    if (langOk) result = againClean;
                    else if (HasCjk(text) && text.Length > 20)
                    {
                        // 长中文小模型整段翻不动，就按标点切成短句逐句翻，再拼起来
                        var parts = SplitForTranslate(text);
                        if (parts.Count > 1)
                        {
                            onPartial?.Invoke("分段翻译…");
                            var outs = new List<string>();
                            int failed = 0;
                            foreach (var part in parts)
                            {
                                ct.ThrowIfCancellationRequested();
                                var one = Translator.CleanOutput(await RunAsync(weights, path, ForceEnglishPrompt, part, 120, null, ct).ConfigureAwait(false));
                                bool ok = !string.IsNullOrWhiteSpace(one) && !IsEcho(part, one) && !HasCjk(one);
                                if (ok) outs.Add(one); else failed++;
                            }
                            var joined = string.Join(" ", outs).Trim();
                            if (joined.Length > 0)
                            {
                                partial = failed > 0;
                                result = failed > 0 ? joined + "（有 " + failed + " 小段未译出）" : joined;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Log.Warn("[翻译] 重试翻译失败：" + ex.Message); }
            }

            // 兜底：无论如何都要真的换语言——中文输入必须出英文、英文输入必须出中文，否则老实报错
            // （先校验正文再补释义，否则释义里的中文会把校验带偏）
            bool wrongLanguage = HasCjk(text) ? HasCjk(result) : !HasCjk(result);
            if (!partial && (wrongLanguage || (HasCjk(text) && IsEcho(text, result))))
            {
                return new TranslateResult
                {
                    Ok = false,
                    Provider = "内置本地模型",
                    Error = "内置小模型没能译出这句：" + Short(text) +
                            "\n\n可以：把【翻译引擎】换成「本地 Ollama」用更大的模型；或缩短选中的文字；或改用在线引擎。"
                };
            }

            // 单个单词/短语：再问一次释义，凑成“译文 + 词性释义”，相当于小型词典。
            if (IsWordOrPhrase(text) && ExplainCapable(path))
            {
                try
                {
                    onPartial?.Invoke(result + "\n\n正在生成释义…");
                    var explain = await RunAsync(weights, path, ExplainPrompt, text, 120, null, ct).ConfigureAwait(false);
                    explain = Translator.CleanOutput(explain);
                    if (LooksLikeDefinition(explain, text, result))
                        result = result + "\n" + explain;
                }
                catch (Exception ex) { Log.Warn("[翻译] 释义生成失败：" + ex.Message); }
            }

            return new TranslateResult { Ok = true, Text = result, Provider = "内置本地模型" };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new TranslateResult { Ok = false, Provider = "内置本地模型", Error = "已取消" };
        }
        catch (DllNotFoundException ex)
        {
            Log.Error("内置模型运行库缺失", ex);
            return new TranslateResult
            {
                Ok = false, Provider = "内置本地模型",
                Error = "找不到 llama 运行库（llama.dll/ggml.dll）。请用完整的发布目录，或重新发布程序。"
            };
        }
        catch (Exception ex)
        {
            Log.Warn("[翻译] 内置模型失败：" + ex);
            var inner = ex.GetBaseException();
            var msg = inner == ex ? ex.Message : ex.Message + "（" + inner.Message + "）";
            return new TranslateResult { Ok = false, Provider = "内置本地模型", Error = "内置模型出错：" + msg };
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>被判定为“照抄原文”时的第二次尝试：把话说绝，只准出目标语言。</summary>
    private const string ForceEnglishPrompt =
        "请把用户给出的中文翻译成英文。只输出英文译文，不要出现任何汉字，不要解释，不要引号。";

    private const string ForceChinesePrompt =
        "请把用户给出的英文翻译成中文。只输出中文译文，不要出现英文原文，不要解释，不要引号。";

    /// <summary>文本里是否含汉字。</summary>
    private static bool HasCjk(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (var ch in s) if (ch >= 0x4E00 && ch <= 0x9FFF) return true;
        return false;
    }

    /// <summary>译文与原文是否几乎一样（小模型把输入原样抄回来）。</summary>
    private static bool IsEcho(string source, string result)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(result)) return false;
        var a = new string(source.Where(ch => !char.IsWhiteSpace(ch) && !char.IsPunctuation(ch)).ToArray());
        var b = new string(result.Where(ch => !char.IsWhiteSpace(ch) && !char.IsPunctuation(ch)).ToArray());
        if (a.Length == 0 || b.Length == 0) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;

        // 相似度：公共前缀/包含关系也算照抄（模型常常在原文上小改几个字）
        if (b.Contains(a, StringComparison.OrdinalIgnoreCase) || a.Contains(b, StringComparison.OrdinalIgnoreCase)) return true;
        int same = 0, n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++) if (a[i] == b[i]) same++;
        return n > 6 && same / (double)n > 0.85;
    }

    /// <summary>取一小段用于错误提示的文字。</summary>
    private static string Short(string s)
    {
        s = (s ?? string.Empty).Replace("\n", " ").Trim();
        return s.Length > 18 ? "「" + s.Substring(0, 18) + "…」" : "「" + s + "」";
    }

    /// <summary>把长句按标点切成短段（每段 8–40 字），给小模型逐段翻译用。</summary>
    private static List<string> SplitForTranslate(string text)
    {
        var parts = new List<string>();
        var sb = new System.Text.StringBuilder();
        const string seps = "。！？；，、!?;,：:\n";

        foreach (var ch in text)
        {
            sb.Append(ch);
            bool isSep = seps.IndexOf(ch) >= 0;
            if ((isSep && sb.Length >= 8) || sb.Length >= 40)
            {
                var piece = sb.ToString().Trim().Trim('。', '！', '？', '；', '，', '、', '!', '?', ';', ',', ':', '：');
                if (piece.Length > 0) parts.Add(piece);
                sb.Clear();
            }
        }
        var tail = sb.ToString().Trim().Trim('。', '！', '？', '；', '，', '、', '!', '?', ';', ',', ':', '：');
        if (tail.Length > 0) parts.Add(tail);
        return parts;
    }

    /// <summary>模型太小（<200MB）时不做释义，避免输出乱码般的半成品。</summary>
    private static bool ExplainCapable(string modelPath)
    {
        try { return new FileInfo(modelPath).Length >= 200L * 1024 * 1024; }
        catch { return false; }
    }

    /// <summary>过滤掉半成品释义：重复词条、漏出提示词模板、与译文相同的一律丢弃。</summary>
    private static bool LooksLikeDefinition(string explain, string source, string translated)
    {
        if (string.IsNullOrWhiteSpace(explain)) return false;
        explain = explain.Trim();
        if (explain.Length < 4) return false;
        if (!Translator.IsChinese(explain)) return false;
        if (string.Equals(explain.Trim('。', '；', ' '), translated.Trim('。', '；', ' '), StringComparison.OrdinalIgnoreCase)) return false;

        string[] leaks = { "中文词", "词性", "最常用的中文意思", "中文意思", "可省", "如 n.", "词条", "输出：" };
        foreach (var leak in leaks)
            if (explain.Contains(leak, StringComparison.Ordinal)) return false;

        return true;
    }

    /// <summary>判断是不是单个单词/短语（这种情况才额外给词典释义）。</summary>
    private static bool IsWordOrPhrase(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0 || text.Length > 40) return false;
        if (text.EndsWith(".") || text.EndsWith("!") || text.EndsWith("?") ||
            text.EndsWith("。") || text.EndsWith("！") || text.EndsWith("？")) return false;

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (Translator.IsChinese(text)) return text.Length <= 6 && words.Length <= 2;
        return words.Length <= 3;
    }

    private static async Task<string> RunAsync(LLamaWeights weights, string path, string system, string user,
        int maxTokens, Action<string> onPartial, CancellationToken ct)
    {
        var mp = new ModelParams(path) { ContextSize = 2048, GpuLayerCount = 0 };
        var executor = new StatelessExecutor(weights, mp)
        {
            ApplyTemplate = true,
            SystemMessage = system
        };
        var ip = new InferenceParams
        {
            MaxTokens = maxTokens,
            AntiPrompts = new List<string> { "<|im_end|>", "<|endoftext|>" },
            SamplingPipeline = new DefaultSamplingPipeline
            {
                Temperature = 0.2f,
                TopP = 0.9f,
                RepeatPenalty = 1.1f
            }
        };

        var sb = new StringBuilder();
        await foreach (var piece in executor.InferAsync(user, ip, ct))
        {
            sb.Append(piece);
            onPartial?.Invoke(sb.ToString());
        }
        return sb.ToString();
    }

    private static LLamaWeights Load(string path)
    {
        EnsureNative();
        Log.Info("[翻译] 加载内置模型：" + path);
        var mp = new ModelParams(path) { ContextSize = 2048, GpuLayerCount = 0 };
        return LLamaWeights.LoadFromFile(mp);
    }

    // ---------------- 原生库（llama.cpp） ----------------

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectoryW(string path);

    /// <summary>
    /// 从 exe 内嵌资源里解压 llama.cpp 原生库并加载。
    /// 这样发布出去只有一个 exe，不依赖安装目录里额外的 dll 文件，也能放在中文路径下。
    /// </summary>
    private static void EnsureNative()
    {
        if (_nativeReady) return;
        lock (NativeLock)
        {
            if (_nativeReady) return;

            // 老 CPU 没有 AVX2 时用 noavx 版 ggml-cpu.dll
            var isa = Avx2.IsSupported ? "avx2" : "noavx";
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PcCleaner", "llama", isa);
            Directory.CreateDirectory(dir);

            string[] files = { "ggml-base.dll", "ggml-cpu.dll", "ggml.dll", "llama.dll" };
            foreach (var file in files)
            {
                var target = Path.Combine(dir, file);
                if (File.Exists(target) && new FileInfo(target).Length > 0) continue;
                ExtractResource("PcCleaner.native." + isa + "." + file, target);
            }

            SetDllDirectoryW(dir);
            foreach (var file in files)
            {
                // 按依赖顺序预加载，后面的 llama.dll 会自动复用已加载的 ggml*
                NativeLibrary.Load(Path.Combine(dir, file));
            }

            try
            {
                // 关掉 llama.cpp 的日志刷屏
                LLama.Native.NativeLibraryConfig.All.WithLogCallback((level, msg) => { });
            }
            catch { }

            _nativeReady = true;
        }
    }

    private static void ExtractResource(string name, string target)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(name);
        if (stream == null) throw new DllNotFoundException("程序内缺少运行库资源：" + name);

        var tmp = target + ".tmp";
        using (var fs = File.Create(tmp)) stream.CopyTo(fs);
        if (File.Exists(target)) File.Delete(target);
        File.Move(tmp, target);
    }

    /// <summary>换模型时释放旧模型占用的内存。</summary>
    public static void Reset()
    {
        lock (LoadLock)
        {
            try { _weights?.Dispose(); } catch { }
            _weights = null;
            _loadedPath = null;
        }
        Translator.ClearCache();
    }
}
