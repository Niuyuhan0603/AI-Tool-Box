using System.Net.Http;
using System.Text.Json;

namespace AI_Tool_Box.Services;

/// <summary>
/// Ollama HTTP 探测工具：探测任意基地址（…、…/v1）的 /api/tags，返回已安装模型名。
/// 仅保留静态辅助方法；应用内推理已由 <see cref="LlamaCppService"/>（进程内 LLamaSharp）承担，
/// 旧的 HTTP 实例实现（面向 IOllamaService 的 BaseUrl/ListModelsAsync/GenerateStreamAsync）已移除。
/// </summary>
public static class OllamaService
{
    /// <summary>
    /// 探测任意地址（如 http://localhost:11434 或 …/v1）的 Ollama /api/tags，返回实际已安装模型。
    /// 服务不可用时返回空列表。
    /// </summary>
    public static async Task<IReadOnlyList<string>> ListModelsAtAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        var root = ToOllamaRoot(baseUrl);
        if (root.Length == 0) return Array.Empty<string>();
        try
        {
            using var resp = await ProbeHttp.GetAsync(root + "/api/tags", cancellationToken);
            if (!resp.IsSuccessStatusCode) return Array.Empty<string>();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
            return ReadTagNames(doc.RootElement);
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>把 OpenAI 兼容基地址（…/v1）归一化为 Ollama 根地址。</summary>
    public static string ToOllamaRoot(string? baseUrl)
    {
        var b = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) b = b[..^3].TrimEnd('/');
        return b;
    }

    /// <summary>是否为指向本机回环地址的端点（空基地址也视为本地）。本地端点走进程内推理，不依赖外部服务。</summary>
    public static bool IsLoopbackEndpoint(string? baseUrl)
    {
        var b = (baseUrl ?? string.Empty).Trim();
        if (b.Length == 0) return true;
        if (!Uri.TryCreate(ToOllamaRoot(b), UriKind.Absolute, out var uri)) return false;
        return uri.IsLoopback
               || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private static List<string> ReadTagNames(JsonElement root)
    {
        var list = new List<string>();
        if (root.TryGetProperty("models", out var models))
        {
            foreach (var m in models.EnumerateArray())
            {
                if (m.TryGetProperty("name", out var name))
                {
                    var n = name.GetString();
                    if (!string.IsNullOrWhiteSpace(n)) list.Add(n);
                }
            }
        }
        return list;
    }
}
