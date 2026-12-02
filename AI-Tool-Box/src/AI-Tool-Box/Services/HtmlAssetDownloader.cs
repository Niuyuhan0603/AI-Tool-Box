using Serilog;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AI_Tool_Box.Services;

/// <summary>
/// 外部网络素材下载器：把 HTML 中引用的 http(s) 资源缓存到 &lt;项目&gt;/assets/vendor/，
/// 使导出的网页可离线、可整体分发。同一 URL 在同一项目内只下载一次
/// （记录在 assets/vendor/manifest.json）。
/// </summary>
public sealed class HtmlAssetDownloader
{
    /// <summary>外部素材子目录名（相对 assets）。</summary>
    public const string VendorFolderName = "vendor";

    /// <summary>CSS 内字体文件子目录名（相对 assets/vendor）。</summary>
    public const string FontsFolderName = "fonts";

    /// <summary>URL → 本地相对路径 的缓存文件名。</summary>
    public const string ManifestFileName = "manifest.json";

    /// <summary>单文件大小上限：20MB。</summary>
    private const long MaxDownloadBytes = 20L * 1024 * 1024;

    /// <summary>单次请求超时：15 秒。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>共享 HttpClient（避免频繁创建导致的端口耗尽）。</summary>
    private static readonly HttpClient Http = CreateHttpClient();

    /// <summary>按「清单路径 + URL」串行化，保证同一 URL 只下载一次。</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UrlGates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按清单路径加锁，避免并发写 manifest.json 时互相覆盖。</summary>
    private static readonly ConcurrentDictionary<string, object> ManifestLocks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>CSS url(...) 引用。</summary>
    private static readonly Regex CssUrlRegex = new(
        @"url\(\s*(?<q>[""']?)(?<url>[^""')]+)\k<q>\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>常见 Content-Type → 扩展名映射（URL 无扩展名时兜底）。</summary>
    private static readonly Dictionary<string, string> ContentTypeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["text/css"] = ".css",
        ["text/javascript"] = ".js",
        ["application/javascript"] = ".js",
        ["application/x-javascript"] = ".js",
        ["text/ecmascript"] = ".js",
        ["application/json"] = ".json",
        ["text/plain"] = ".txt",
        ["text/html"] = ".html",
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/gif"] = ".gif",
        ["image/svg+xml"] = ".svg",
        ["image/webp"] = ".webp",
        ["image/avif"] = ".avif",
        ["image/x-icon"] = ".ico",
        ["image/vnd.microsoft.icon"] = ".ico",
        ["font/woff2"] = ".woff2",
        ["font/woff"] = ".woff",
        ["font/ttf"] = ".ttf",
        ["font/otf"] = ".otf",
        ["application/font-woff"] = ".woff",
        ["application/font-woff2"] = ".woff2",
        ["application/x-font-ttf"] = ".ttf",
        ["application/x-font-opentype"] = ".otf",
        ["application/vnd.ms-fontobject"] = ".eot",
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["audio/mpeg"] = ".mp3",
        ["audio/ogg"] = ".ogg",
        ["audio/wav"] = ".wav",
    };

    private static readonly HashSet<string> KnownExtensions =
        new(ContentTypeExtensions.Values, StringComparer.OrdinalIgnoreCase);

    private readonly ILogger _logger;

    /// <summary>构造函数：注入日志器。</summary>
    public HtmlAssetDownloader(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// 下载单个外部资源到 &lt;projectAssetsDir&gt;/vendor/，返回相对项目根的路径（assets/vendor/xxx）。
    /// 失败（超时 / 超限 / 非 2xx）返回 null 并记录日志；data: 视为已内嵌直接返回 null。
    /// </summary>
    public Task<string?> DownloadAsync(string url, string projectAssetsDir, CancellationToken ct)
        => DownloadAsync(url, projectAssetsDir, VendorFolderName, ct);

    /// <summary>下载单个外部资源到指定子目录（相对 assets），返回相对项目根的路径。</summary>
    public async Task<string?> DownloadAsync(
        string url, string projectAssetsDir, string? subFolder, CancellationToken ct)
    {
        var raw = (url ?? string.Empty).Trim();
        if (raw.Length == 0 || string.IsNullOrWhiteSpace(projectAssetsDir)) return null;

        // data: 已经内嵌在文档里，无需下载
        if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;

        // 协议相对地址按 https 处理
        if (raw.StartsWith("//", StringComparison.Ordinal)) raw = "https:" + raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;

        var assetsDir = Path.GetFullPath(projectAssetsDir);
        var projectRoot = GetProjectRoot(assetsDir);
        var manifestPath = Path.Combine(assetsDir, VendorFolderName, ManifestFileName);

        var gate = UrlGates.GetOrAdd(manifestPath + "|" + uri.AbsoluteUri, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var manifest = LoadManifest(manifestPath);
            if (manifest.TryGetValue(uri.AbsoluteUri, out var cached))
            {
                var cachedPath = Path.Combine(projectRoot, cached.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(cachedPath)) return cached;
            }

            var fetched = await FetchAsync(uri, ct).ConfigureAwait(false);
            if (fetched is null) return null;

            var fileName = BuildFileName(uri, fetched.Value.MediaType);
            var folder = Path.Combine(assetsDir, NormalizeSubFolder(subFolder).Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(folder);
            var dest = EnsureUniquePath(folder, fileName);

            await File.WriteAllBytesAsync(dest, fetched.Value.Bytes, ct).ConfigureAwait(false);
            var relative = ToRelative(projectRoot, dest);

            var sync = ManifestLocks.GetOrAdd(manifestPath, _ => new object());
            lock (sync)
            {
                var latest = LoadManifest(manifestPath);
                latest[uri.AbsoluteUri] = relative;
                SaveManifest(manifestPath, latest);
            }

            _logger.Information("外部资源已下载：{Url} → {Relative}（{Bytes} 字节）",
                uri.AbsoluteUri, relative, fetched.Value.Bytes.Length);
            return relative;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "下载外部资源失败，已保留原链接：{Url}", uri.AbsoluteUri);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 下载样式表，并把 CSS 内 url(...) 引用的字体等资源再下载到 assets/vendor/fonts/，
    /// 改写为相对 CSS 文件的位置（最多两层，避免递归过深）。
    /// </summary>
    public async Task<string?> DownloadStylesheetAsync(string url, string projectAssetsDir, CancellationToken ct)
    {
        var relative = await DownloadAsync(url, projectAssetsDir, VendorFolderName, ct).ConfigureAwait(false);
        if (relative is null) return null;
        try
        {
            await RewriteCssAssetsAsync(projectAssetsDir, relative, 1, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "处理 CSS 内字体引用失败：{Url}", url);
        }
        return relative;
    }

    /// <summary>扫描并本地化 CSS 文件中的 url(...) 引用，depth 上限 2。</summary>
    private async Task RewriteCssAssetsAsync(
        string projectAssetsDir, string cssProjectRelative, int depth, CancellationToken ct)
    {
        if (depth > 2) return;
        var assetsDir = Path.GetFullPath(projectAssetsDir);
        var projectRoot = GetProjectRoot(assetsDir);
        var cssPath = Path.Combine(projectRoot, cssProjectRelative.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(cssPath)) return;

        var css = await File.ReadAllTextAsync(cssPath, ct).ConfigureAwait(false);
        var matches = CssUrlRegex.Matches(css);
        if (matches.Count == 0) return;

        var edits = new List<(int Index, int Length, string Text)>();
        foreach (Match m in matches)
        {
            var raw = WebUtility.HtmlDecode(m.Groups["url"].Value.Trim());
            if (raw.Length == 0 || raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            if (!IsExternalHttp(raw)) continue;

            var sub = LooksLikeFont(raw) ? $"{VendorFolderName}/{FontsFolderName}" : VendorFolderName;
            var rel = await DownloadAsync(raw, assetsDir, sub, ct).ConfigureAwait(false);
            if (rel is null) continue;

            var destAbs = Path.Combine(projectRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            var localUrl = Path.GetRelativePath(Path.GetDirectoryName(cssPath)!, destAbs).Replace('\\', '/');
            edits.Add((m.Index, m.Length, "url(\"" + localUrl + "\")"));

            // CSS 内再引用 CSS（如 @import）时递归一层，最多两层
            if (depth < 2 && rel.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
            {
                await RewriteCssAssetsAsync(assetsDir, rel, depth + 1, ct).ConfigureAwait(false);
            }
        }

        if (edits.Count == 0) return;
        var sb = new StringBuilder(css);
        foreach (var e in edits.OrderByDescending(x => x.Index))
        {
            sb.Remove(e.Index, e.Length).Insert(e.Index, e.Text);
        }
        await File.WriteAllTextAsync(cssPath, sb.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
        };
        var client = new HttpClient(handler) { Timeout = RequestTimeout };
        // 伪装成常见浏览器，确保字体 CDN 返回 woff2 而不是旧格式
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    /// <summary>流式下载并限制大小，超过 20MB 直接放弃。</summary>
    private async Task<DownloadedAsset?> FetchAsync(Uri uri, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.Warning("外部资源返回 {Status}，已保留原链接：{Url}", (int)response.StatusCode, uri);
                return null;
            }

            if (response.Content.Headers.ContentLength is long length && length > MaxDownloadBytes)
            {
                _logger.Warning("外部资源超过 20MB 上限，已保留原链接：{Url}", uri);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxDownloadBytes)
                {
                    _logger.Warning("外部资源超过 20MB 上限，已保留原链接：{Url}", uri);
                    return null;
                }
                buffer.Write(chunk, 0, read);
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            return new DownloadedAsset(buffer.ToArray(), mediaType);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.Warning("下载外部资源超时（15 秒），已保留原链接：{Url}", uri);
            return null;
        }
        catch (HttpRequestException ex)
        {
            _logger.Warning(ex, "下载外部资源失败，已保留原链接：{Url}", uri);
            return null;
        }
    }

    /// <summary>根据 URL 与 Content-Type 生成安全的文件名（无扩展名时按类型补全）。</summary>
    private static string BuildFileName(Uri uri, string? mediaType)
    {
        var name = SafeFileName(Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath)));
        var ext = Path.GetExtension(name);
        var mapped = ExtensionFor(mediaType);

        if (ext.Length == 0)
        {
            // 形如 https://fonts.googleapis.com/css2 的地址：用主机名做基名，便于识别
            if (name.Length == 0 || name.Equals("css", StringComparison.OrdinalIgnoreCase)) name = uri.Host;
            name = (name.Length == 0 ? "asset" : name) + (mapped ?? ".bin");
        }
        else if (mapped is not null && !KnownExtensions.Contains(ext))
        {
            name += mapped;
        }

        if (name.Length > 96)
        {
            var suffix = Path.GetExtension(name);
            name = name[..Math.Max(1, 96 - suffix.Length)] + suffix;
        }
        return name;
    }

    private static string? ExtensionFor(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return null;
        var key = mediaType.Split(';')[0].Trim();
        return ContentTypeExtensions.TryGetValue(key, out var ext) ? ext : null;
    }

    private static bool LooksLikeFont(string url)
    {
        if (url.Contains("fonts.gstatic.com", StringComparison.OrdinalIgnoreCase)) return true;
        var path = url;
        var query = path.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0) path = path[..query];
        var ext = Path.GetExtension(path);
        return ext.Equals(".woff2", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".woff", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".otf", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".eot", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExternalHttp(string url)
    {
        var raw = (url ?? string.Empty).Trim();
        if (raw.StartsWith("//", StringComparison.Ordinal)) raw = "https:" + raw;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static Dictionary<string, string> LoadManifest(string manifestPath)
    {
        try
        {
            if (!File.Exists(manifestPath)) return new Dictionary<string, string>(StringComparer.Ordinal);
            var json = File.ReadAllText(manifestPath);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static void SaveManifest(string manifestPath, Dictionary<string, string> manifest)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
            File.WriteAllText(
                manifestPath,
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch
        {
            // 清单写失败不影响本次下载结果，下次会重新下载
        }
    }

    private static string EnsureUniquePath(string dir, string fileName)
    {
        var dest = Path.Combine(dir, fileName);
        if (!File.Exists(dest)) return dest;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var index = 2;
        do
        {
            dest = Path.Combine(dir, $"{stem} ({index++}){ext}");
        } while (File.Exists(dest));
        return dest;
    }

    private static string GetProjectRoot(string assetsDir)
    {
        var trimmed = assetsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrEmpty(parent) ? trimmed : parent;
    }

    private static string ToRelative(string root, string path)
        => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string NormalizeSubFolder(string? subFolder)
    {
        if (string.IsNullOrWhiteSpace(subFolder)) return string.Empty;
        var parts = subFolder.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != "." && p != "..")
            .Select(p => SafeFileName(p));
        return string.Join('/', parts);
    }

    private static string SafeFileName(string? name)
    {
        var raw = (name ?? string.Empty).Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) raw = raw.Replace(c, '_');
        raw = raw.Trim().TrimEnd('.');
        return raw;
    }

    private readonly record struct DownloadedAsset(byte[] Bytes, string? MediaType);
}
