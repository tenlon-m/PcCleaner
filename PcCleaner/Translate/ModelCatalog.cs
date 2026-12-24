using System.Net.Http;
using System.Text.Json;
using PcCleaner.Core;

namespace PcCleaner.Translate;

public sealed class ModelListResult
{
    public List<string> Models { get; } = new();
    public string Error { get; set; }
    public bool Ok => Models.Count > 0;
}

/// <summary>查询本地模型服务已安装的模型：Ollama 用 /api/tags，OpenAI 兼容用 /v1/models。</summary>
public static class ModelCatalog
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };

    /// <summary>把用户可能填的各种完整地址归一化成服务根地址（去掉 /v1、/api、/api/chat 等尾巴）。</summary>
    public static string NormalizeBase(string url)
    {
        var s = (url ?? string.Empty).Trim();
        if (s.Length == 0) return string.Empty;
        s = s.TrimEnd('/');

        string[] suffixes =
        {
            "/v1/chat/completions", "/api/chat", "/api/generate", "/api/tags", "/v1/models", "/v1", "/api"
        };
        foreach (var suffix in suffixes)
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(0, s.Length - suffix.Length).TrimEnd('/');
                break;
            }
        }
        return s;
    }

    public static string DefaultBase(string engine)
        => engine == "local-openai" ? "http://127.0.0.1:1234" : "http://127.0.0.1:11434";

    public static async Task<ModelListResult> ListAsync(string engine, string baseUrl, CancellationToken ct)
    {
        var root = NormalizeBase(baseUrl);
        if (root.Length == 0) root = DefaultBase(engine);

        var errors = new List<string>();

        if (engine != "local-openai")
        {
            var ollama = await TryOllamaAsync(root, ct);
            if (ollama.Ok) return ollama;
            if (!string.IsNullOrEmpty(ollama.Error)) errors.Add(ollama.Error);
        }

        var openai = await TryOpenAiAsync(root, ct);
        if (openai.Ok) return openai;
        if (!string.IsNullOrEmpty(openai.Error)) errors.Add(openai.Error);

        return new ModelListResult { Error = string.Join("；", errors.Distinct()) };
    }

    private static async Task<ModelListResult> TryOllamaAsync(string root, CancellationToken ct)
    {
        var result = new ModelListResult();
        try
        {
            using var resp = await Http.GetAsync(root + "/api/tags", ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                result.Error = $"Ollama /api/tags 返回 {(int)resp.StatusCode}";
                return result;
            }

            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in models.EnumerateArray())
                {
                    var name = m.TryGetProperty("name", out var n) ? n.GetString()
                        : m.TryGetProperty("model", out var mo) ? mo.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name) && !result.Models.Contains(name)) result.Models.Add(name);
                }
            }
            if (!result.Ok) result.Error = "Ollama 里还没有任何模型（先 ollama pull 一个）";
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result.Error = "连接 Ollama 超时";
            return result;
        }
        catch (Exception ex)
        {
            result.Error = "无法连接 Ollama（" + Short(ex.Message) + "）";
            return result;
        }
    }

    private static async Task<ModelListResult> TryOpenAiAsync(string root, CancellationToken ct)
    {
        var result = new ModelListResult();
        foreach (var url in new[] { root + "/v1/models", root + "/models" })
        {
            try
            {
                using var resp = await Http.GetAsync(url, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode) continue;

                using var doc = JsonDocument.Parse(raw);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) continue;

                foreach (var m in data.EnumerateArray())
                {
                    var id = m.TryGetProperty("id", out var i) ? i.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(id) && !result.Models.Contains(id)) result.Models.Add(id);
                }
                if (result.Ok) return result;
            }
            catch (Exception ex) { result.Error = "OpenAI 兼容接口不可用（" + Short(ex.Message) + "）"; }
        }
        return result;
    }

    /// <summary>从已安装模型里挑一个默认模型：优先保留当前设置，否则挑 qwen，再否则第一个。</summary>
    public static string PickDefault(IReadOnlyList<string> models, string current, out bool switched)
    {
        switched = false;
        if (models == null || models.Count == 0) return current;

        if (!string.IsNullOrWhiteSpace(current) &&
            models.Any(m => string.Equals(m, current, StringComparison.OrdinalIgnoreCase)))
            return current;

        var preferred = models
            .Where(m => !m.Contains("embed", StringComparison.OrdinalIgnoreCase))
            .Where(m => m.Contains("qwen", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(ParamBillions)
            .FirstOrDefault()
            ?? models.FirstOrDefault(m => !m.Contains("embed", StringComparison.OrdinalIgnoreCase))
            ?? models[0];
        switched = true;
        return preferred;
    }

    /// <summary>从模型名里大致解析参数量（如 qwen3.5:4b-q4_K_M → 4），用于优先选能力更强的模型。</summary>
    private static double ParamBillions(string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(name ?? "", @"(\d+(?:\.\d+)?)\s*[bB](?![a-zA-Z])");
        return m.Success && double.TryParse(m.Groups[1].Value, out var v) ? v : 0;
    }

    private static string Short(string s) => string.IsNullOrEmpty(s) ? "" : (s.Length > 90 ? s.Substring(0, 90) : s);
}
