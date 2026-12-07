using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Win32;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>依赖项的当前状态。</summary>
public enum DependencyStatus
{
    /// <summary>已就绪，可直接使用。</summary>
    Ready,
    /// <summary>完全缺失。</summary>
    Missing,
    /// <summary>部分文件存在但缺少关键组件。</summary>
    Incomplete,
    /// <summary>可选组件，缺失不影响核心功能。</summary>
    Optional,
}

/// <summary>依赖下载进度（0~100）。</summary>
public sealed record DependencyProgress(double Percent, string Message);

/// <summary>单项依赖的检测结果。</summary>
/// <param name="Id">依赖标识（用于触发安装）。</param>
/// <param name="Name">显示名称。</param>
/// <param name="Description">用途说明。</param>
/// <param name="Status">当前状态。</param>
/// <param name="Location">当前路径或缺失提示。</param>
/// <param name="TargetDirectory">「打开目录」指向的位置。</param>
/// <param name="CanAutoInstall">是否支持自动下载/复制。</param>
/// <param name="ActionLabel">安装按钮文案。</param>
/// <param name="SizeHint">体积/来源提示。</param>
/// <param name="IncludedInOneClick">是否纳入「一键下载所有缺失依赖」。</param>
public sealed record DependencyCheck(
    string Id,
    string Name,
    string Description,
    DependencyStatus Status,
    string Location,
    string TargetDirectory,
    bool CanAutoInstall,
    string ActionLabel,
    string SizeHint,
    bool IncludedInOneClick);

/// <summary>外部依赖检测与一键安装：LiteParse2.0 / FFmpeg / v2ray / llama.cpp 运行时 / WebView2 等。</summary>
public interface IDependencyBootstrapService
{
    /// <summary>检测全部依赖项。</summary>
    IReadOnlyList<DependencyCheck> CheckAll();

    /// <summary>安装（下载/复制）指定依赖，返回结果说明。</summary>
    Task<string> InstallAsync(string id, IProgress<DependencyProgress>? progress = null, CancellationToken ct = default);

    /// <summary>取得指定依赖的目标目录并确保目录存在（供「打开目录」使用）。</summary>
    string GetOpenDirectory(string id);
}

/// <summary>依赖引导实现：HttpClient 下载（带进度与 .part 临时文件）、Zip 解压、写回设置项。</summary>
public sealed class DependencyBootstrapService : IDependencyBootstrapService
{
    // 依赖标识
    private const string IdLiteParse = "litparse";
    private const string IdFfmpeg = "ffmpeg";
    private const string IdV2ray = "v2ray";
    private const string IdLlamaCpp = "llamacpp";
    private const string IdWebView2 = "webview2";
    private const string IdBetterOffice = "betteroffice";
    private const string IdModel = "model";

    // 下载源
    // 主源为 GitHub（下载失败自动切换 ghproxy/ghfast 镜像），备用源为 gyan.dev
    private const string FfmpegUrl =
        "https://github.com/BtbN/FFmpeg-Builds/releases/latest/download/ffmpeg-master-latest-win64-gpl.zip";
    private const string FfmpegFallbackUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
    private const string V2rayUrl = "https://github.com/v2fly/v2ray-core/releases/latest/download/v2ray-windows-64.zip";
    private const string LlamaCppLatestApi = "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=50";
    // API 不可用时的兜底版本（Windows x64 Vulkan 运行时）
    private const string LlamaCppFallbackUrl =
        "https://github.com/ggml-org/llama.cpp/releases/download/b13024/llama-b13024-bin-win-vulkan-x64.zip";
    private const string WebView2BootstrapperUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly ILogger _logger;
    private readonly IAppSettingsService _settings;
    private readonly FfmpegLocator _ffmpeg;
    private readonly IV2rayCoreService _v2ray;

    public DependencyBootstrapService(
        ILogger logger,
        IAppSettingsService settings,
        FfmpegLocator ffmpeg,
        IV2rayCoreService v2ray)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _ffmpeg = ffmpeg ?? throw new ArgumentNullException(nameof(ffmpeg));
        _v2ray = v2ray ?? throw new ArgumentNullException(nameof(v2ray));
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AI-Tool-Box/1.0");
        return client;
    }

    /// <summary>依赖下载目录：%LOCALAPPDATA%\AI-Tool-Box\deps\...</summary>
    private static string DepsDir(params string[] parts)
    {
        var all = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AI-Tool-Box",
            "deps"
        };
        all.AddRange(parts);
        var dir = Path.Combine(all.ToArray());
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ===== 检测 =====

    /// <inheritdoc/>
    public IReadOnlyList<DependencyCheck> CheckAll()
    {
        var list = new List<DependencyCheck>();
        Add(list, CheckLiteParse);
        Add(list, CheckFfmpeg);
        Add(list, CheckV2ray);
        Add(list, CheckLlamaCpp);
        Add(list, CheckWebView2);
        Add(list, CheckBetterOffice);
        Add(list, CheckModel);
        return list;
    }

    private void Add(List<DependencyCheck> list, Func<DependencyCheck> check)
    {
        try
        {
            list.Add(check());
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "依赖检测失败");
        }
    }

    private DependencyCheck CheckLiteParse()
    {
        var dir = LiteEngineLocator.Resolve();
        var exe = Path.Combine(dir, "lit.exe");
        var hasExe = File.Exists(exe);
        var langCount = 0;
        try
        {
            if (Directory.Exists(dir))
            {
                langCount = Directory.EnumerateFiles(dir, "*.traineddata").Count();
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "统计 LiteParse 语言包失败");
        }

        var status = hasExe && langCount > 0 ? DependencyStatus.Ready
            : hasExe ? DependencyStatus.Incomplete
            : DependencyStatus.Missing;
        var location = hasExe
            ? $"{dir}（{langCount} 个 .traineddata）"
            : dir;

        return new DependencyCheck(
            IdLiteParse,
            "LiteParse OCR 引擎（lit.exe + 语言包）",
            "本地 OCR / PDF 解析引擎。发布包已内置；若目录被误删，可从仓库根 LiteParse2.0 目录复制恢复。",
            status,
            location,
            dir,
            CanAutoInstall: true,
            ActionLabel: "从本地复制",
            SizeHint: "约 180 MB（随发布包分发）",
            IncludedInOneClick: true);
    }

    private DependencyCheck CheckFfmpeg()
    {
        var path = _ffmpeg.Resolve();
        var status = path is not null ? DependencyStatus.Ready : DependencyStatus.Missing;
        return new DependencyCheck(
            IdFfmpeg,
            "FFmpeg",
            "音视频转换、抽音频、视频处理等功能使用。下载后自动配置到设置页的 FFmpeg 路径。",
            status,
            path ?? "未检测到（PATH / 常见安装位置 / Assets\\ffmpeg.exe 均未找到）",
            DepsDir("ffmpeg", "bin"),
            CanAutoInstall: true,
            ActionLabel: "下载并配置",
            SizeHint: "约 90–160 MB",
            IncludedInOneClick: true);
    }

    private DependencyCheck CheckV2ray()
    {
        string? core;
        try
        {
            core = _v2ray.CorePath;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "检测 v2ray 核心失败");
            core = null;
        }

        var status = core is not null ? DependencyStatus.Ready : DependencyStatus.Missing;
        return new DependencyCheck(
            IdV2ray,
            "v2ray 核心（v2ray.exe）",
            "VPN 模块的转发核心（VMess WS+TLS）。下载后自动写入 VPN 核心路径。",
            status,
            core ?? "未检测到（内置 / GreenHub / PATH 均未找到）",
            DepsDir("v2ray"),
            CanAutoInstall: true,
            ActionLabel: "下载并配置",
            SizeHint: "约 15 MB",
            IncludedInOneClick: true);
    }

    private DependencyCheck CheckLlamaCpp()
    {
        var server = LlamaCppLocator.Resolve(_settings, "llama-server.exe");
        var mtmd = LlamaCppLocator.Resolve(_settings, "llama-mtmd-cli.exe");
        var status = server is not null && mtmd is not null ? DependencyStatus.Ready
            : server is not null || mtmd is not null ? DependencyStatus.Incomplete
            : DependencyStatus.Missing;
        var location = server is not null && mtmd is not null
            ? $"{Path.GetDirectoryName(server)}"
            : string.Join("；", new[]
            {
                server is null ? "缺少 llama-server.exe" : $"llama-server：{server}",
                mtmd is null ? "缺少 llama-mtmd-cli.exe" : $"llama-mtmd-cli：{mtmd}"
            });

        return new DependencyCheck(
            IdLlamaCpp,
            "llama.cpp 运行时（本地 AI / 多模态视觉）",
            "本地文本推理使用 llama-server.exe，多模态 OCR 使用 llama-mtmd-cli.exe。下载后自动写入运行时路径。",
            status,
            location,
            DepsDir("llama"),
            CanAutoInstall: true,
            ActionLabel: "下载并配置",
            SizeHint: "约 30–400 MB（优先 Vulkan/CPU）",
            IncludedInOneClick: true);
    }

    private DependencyCheck CheckWebView2()
    {
        var version = GetWebView2Version();
        var status = version is not null ? DependencyStatus.Ready : DependencyStatus.Missing;
        return new DependencyCheck(
            IdWebView2,
            "Microsoft Edge WebView2 Runtime",
            "网页导航、HTML 编辑器、EPUB 阅读等内嵌浏览功能的系统组件。缺失时下载官方在线安装器。",
            status,
            version is not null ? $"已安装（版本 {version}）" : "未安装（注册表未检测到 WebView2 Runtime）",
            Path.GetTempPath(),
            CanAutoInstall: true,
            ActionLabel: "下载并安装",
            SizeHint: "约 2 MB（在线安装器）",
            IncludedInOneClick: true);
    }

    private DependencyCheck CheckBetterOffice()
    {
        var configured = _settings.OfficeBundlePath;
        var dir = !string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)
            ? configured
            : Path.Combine(AppContext.BaseDirectory, "Assets", "betteroffice");
        var hasIndex = File.Exists(Path.Combine(dir, "index.html"));
        var hasBridge = File.Exists(Path.Combine(dir, "betteroffice.js"));
        var ready = hasIndex && hasBridge;
        var status = ready ? DependencyStatus.Ready : DependencyStatus.Optional;
        var location = ready
            ? dir
            : $"{dir}（{(hasIndex ? "缺少 betteroffice.js" : "缺少 index.html 与 betteroffice.js")}，可选组件）";

        return new DependencyCheck(
            IdBetterOffice,
            "BetterOffice 资源包（可选）",
            "Office ⇄ HTML 高保真转换的 WASM 资源包。需手动将发行包内的 index.html 与 betteroffice.js 放入目录。",
            status,
            location,
            dir,
            CanAutoInstall: false,
            ActionLabel: "打开目录",
            SizeHint: "手动放置（可选）",
            IncludedInOneClick: false);
    }

    private DependencyCheck CheckModel()
    {
        var dir = _settings.ModelDirectory;
        var (count, hasMmproj) = ScanGguf(dir);
        var status = count > 0 ? DependencyStatus.Ready : DependencyStatus.Optional;
        var location = count > 0
            ? $"{dir}（{count} 个 .gguf{(hasMmproj ? "，含 mmproj" : "，未发现 mmproj")}）"
            : $"{dir}（未发现 .gguf 模型）";

        return new DependencyCheck(
            IdModel,
            "本地 AI 模型（GGUF，可选）",
            "本地文本推理与多模态视觉 OCR 需要 .gguf 模型；多模态需在同一目录放置 mmproj*.gguf。体积通常数 GB，需自行下载。",
            status,
            location,
            dir,
            CanAutoInstall: false,
            ActionLabel: "打开目录",
            SizeHint: "手动下载（数 GB，可选）",
            IncludedInOneClick: false);
    }

    private static (int Count, bool HasMmproj) ScanGguf(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return (0, false);
        var count = 0;
        var hasMmproj = false;
        var visited = 0;
        try
        {
            var queue = new Queue<(string Dir, int Depth)>();
            queue.Enqueue((root, 0));
            while (queue.Count > 0 && visited < 3000)
            {
                var (dir, depth) = queue.Dequeue();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*.gguf"))
                    {
                        visited++;
                        count++;
                        if (Path.GetFileName(file).Contains("mmproj", StringComparison.OrdinalIgnoreCase))
                        {
                            hasMmproj = true;
                        }
                        if (visited >= 3000) break;
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "扫描模型目录失败：{Dir}", dir);
                }

                if (depth >= 3) continue;
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        queue.Enqueue((sub, depth + 1));
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "枚举模型子目录失败：{Dir}", dir);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "扫描 GGUF 模型失败：{Root}", root);
        }
        return (count, hasMmproj);
    }

    // ===== 安装 =====

    /// <inheritdoc/>
    public Task<string> InstallAsync(string id, IProgress<DependencyProgress>? progress = null, CancellationToken ct = default)
    {
        return id switch
        {
            IdLiteParse => InstallLiteParseAsync(progress, ct),
            IdFfmpeg => InstallFfmpegAsync(progress, ct),
            IdV2ray => InstallV2rayAsync(progress, ct),
            IdLlamaCpp => InstallLlamaCppAsync(progress, ct),
            IdWebView2 => InstallWebView2Async(progress, ct),
            _ => Task.FromResult("该项需要手动配置，已为你打开目标目录。"),
        };
    }

    /// <inheritdoc/>
    public string GetOpenDirectory(string id)
    {
        var check = CheckAll().FirstOrDefault(c => c.Id == id);
        var dir = check?.TargetDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = Path.GetTempPath();
        }
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "创建依赖目录失败：{Dir}", dir);
        }
        return dir;
    }

    private Task<string> InstallLiteParseAsync(IProgress<DependencyProgress>? progress, CancellationToken ct)
    {
        var target = Path.Combine(AppContext.BaseDirectory, "Assets", "LiteParse");
        var source = FindLiteParseSource();
        if (source is null)
        {
            return Task.FromResult($"未找到可复制的 LiteParse2.0 目录。请从发布包恢复 LiteParse2.0 文件夹（含 lit.exe 与 traineddata）到：{AppContext.BaseDirectory}");
        }

        progress?.Report(new DependencyProgress(5, "正在复制 lit.exe 与语言包…"));
        Directory.CreateDirectory(target);
        var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        var copied = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var dest = Path.Combine(target, relative);
            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(file, dest, overwrite: true);
            copied++;
            progress?.Report(new DependencyProgress(5 + 95.0 * copied / Math.Max(1, files.Length),
                $"正在复制：{Path.GetFileName(file)}（{copied}/{files.Length}）"));
        }
        progress?.Report(new DependencyProgress(100, "完成"));
        return Task.FromResult($"LiteParse 已就绪：{target}（{copied} 个文件）");
    }

    private string? FindLiteParseSource()
    {
        var target = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "LiteParse"));
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "LiteParse2.0");
            try
            {
                if (File.Exists(Path.Combine(candidate, "lit.exe"))
                    && !string.Equals(Path.GetFullPath(candidate), target, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "探测 LiteParse2.0 目录失败：{Dir}", candidate);
            }
        }
        return null;
    }

    private async Task<string> InstallFfmpegAsync(IProgress<DependencyProgress>? progress, CancellationToken ct)
    {
        var dir = DepsDir("ffmpeg", "bin");
        var exe = Path.Combine(dir, "ffmpeg.exe");
        if (!File.Exists(exe))
        {
            var zip = TempFile("ffmpeg", ".zip");
            try
            {
                progress?.Report(new DependencyProgress(0, "正在下载 FFmpeg…"));
                try
                {
                    await DownloadFileAsync(FfmpegUrl, zip, progress, "FFmpeg", ct, 0, 85);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Warning(ex, "FFmpeg 主源下载失败，改用备用源");
                    progress?.Report(new DependencyProgress(0, "主源不可用，正在从备用源下载 FFmpeg…"));
                    await DownloadFileAsync(FfmpegFallbackUrl, zip, progress, "FFmpeg", ct, 0, 85);
                }
                progress?.Report(new DependencyProgress(88, "正在解压 FFmpeg…"));
                ExtractZip(zip, entry =>
                {
                    var name = entry.Name;
                    return name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)
                           || name.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase);
                }, dir, flatten: true);
            }
            finally
            {
                TryDelete(zip);
            }
        }

        if (!File.Exists(exe))
        {
            throw new InvalidOperationException("压缩包中未找到 ffmpeg.exe，请稍后重试或手动指定路径。");
        }

        _ffmpeg.SetCustomPath(exe);
        progress?.Report(new DependencyProgress(100, "完成"));
        return $"FFmpeg 已下载并配置：{exe}";
    }

    private async Task<string> InstallV2rayAsync(IProgress<DependencyProgress>? progress, CancellationToken ct)
    {
        var dir = DepsDir("v2ray");
        var exe = Path.Combine(dir, "v2ray.exe");
        if (!File.Exists(exe))
        {
            var zip = TempFile("v2ray", ".zip");
            try
            {
                progress?.Report(new DependencyProgress(0, "正在下载 v2ray 核心…"));
                await DownloadFileAsync(V2rayUrl, zip, progress, "v2ray", ct, 0, 85);
                progress?.Report(new DependencyProgress(88, "正在解压 v2ray…"));
                ExtractZip(zip,
                    entry => entry.Name.Equals("v2ray.exe", StringComparison.OrdinalIgnoreCase),
                    dir, flatten: true);
            }
            finally
            {
                TryDelete(zip);
            }
        }

        if (!File.Exists(exe))
        {
            throw new InvalidOperationException("压缩包中未找到 v2ray.exe，请稍后重试。");
        }

        _v2ray.SetCorePath(exe);
        progress?.Report(new DependencyProgress(100, "完成"));
        return $"v2ray 核心已下载并配置：{exe}";
    }

    private async Task<string> InstallLlamaCppAsync(IProgress<DependencyProgress>? progress, CancellationToken ct)
    {
        var dir = DepsDir("llama");
        var server = Path.Combine(dir, "llama-server.exe");
        if (!File.Exists(server))
        {
            progress?.Report(new DependencyProgress(0, "正在查询 llama.cpp 最新版本…"));
            var url = await ResolveLlamaCppZipUrlAsync(ct);
            var zip = TempFile("llama", ".zip");
            try
            {
                progress?.Report(new DependencyProgress(3, "正在下载 llama.cpp 运行时…"));
                await DownloadFileAsync(url, zip, progress, "llama.cpp", ct, 3, 90);
                progress?.Report(new DependencyProgress(92, "正在解压 llama.cpp 运行时…"));
                ExtractZip(zip, entry =>
                {
                    var name = entry.Name;
                    return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                           || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                }, dir, flatten: true);
            }
            finally
            {
                TryDelete(zip);
            }
        }

        if (!File.Exists(server))
        {
            throw new InvalidOperationException("压缩包中未找到 llama-server.exe，请稍后重试。");
        }

        var mtmd = Path.Combine(dir, "llama-mtmd-cli.exe");
        _settings.LlamaServerPath = server;
        _settings.MtmdCliPath = File.Exists(mtmd) ? mtmd : string.Empty;
        progress?.Report(new DependencyProgress(100, "完成"));
        return $"llama.cpp 运行时已就绪：{dir}"
               + (File.Exists(mtmd) ? "（含 llama-mtmd-cli.exe）" : "（未包含 llama-mtmd-cli.exe）");
    }

    private async Task<string> InstallWebView2Async(IProgress<DependencyProgress>? progress, CancellationToken ct)
    {
        if (GetWebView2Version() is not null)
        {
            progress?.Report(new DependencyProgress(100, "已安装"));
            return "WebView2 Runtime 已安装，无需重复安装。";
        }

        // 完整离线包会在 Assets\WebView2 放置官方独立安装器，优先使用包内文件（免联网）
        var bundled = Path.Combine(AppContext.BaseDirectory, "Assets", "WebView2",
            "MicrosoftEdgeWebView2RuntimeInstallerX64.exe");
        if (File.Exists(bundled))
        {
            progress?.Report(new DependencyProgress(95, "正在启动包内安装器…"));
            Process.Start(new ProcessStartInfo { FileName = bundled, UseShellExecute = true });
            progress?.Report(new DependencyProgress(100, "安装程序已启动"));
            return "已启动包内 WebView2 离线安装器，请按向导完成安装，完成后点击「重新检测」。";
        }

        var installer = Path.Combine(Path.GetTempPath(), "MicrosoftEdgeWebview2Setup.exe");
        progress?.Report(new DependencyProgress(0, "正在下载 WebView2 安装程序…"));
        await DownloadFileAsync(WebView2BootstrapperUrl, installer, progress, "WebView2 安装程序", ct, 0, 90);
        progress?.Report(new DependencyProgress(95, "正在启动安装程序…"));
        Process.Start(new ProcessStartInfo
        {
            FileName = installer,
            UseShellExecute = true
        });
        progress?.Report(new DependencyProgress(100, "安装程序已启动"));
        return "已启动 WebView2 安装程序，请按向导完成安装，完成后点击「重新检测」。";
    }

    // ===== 下载/解压工具 =====

    /// <summary>下载文件；GitHub 源失败时自动尝试国内加速镜像。</summary>
    private async Task DownloadFileAsync(
        string url,
        string destPath,
        IProgress<DependencyProgress>? progress,
        string label,
        CancellationToken ct,
        double startPercent = 0,
        double endPercent = 100)
    {
        Exception? lastError = null;
        foreach (var candidate in ExpandMirrors(url))
        {
            try
            {
                await DownloadOnceAsync(candidate, destPath, progress, label, ct, startPercent, endPercent);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                TryDelete(destPath + ".part");
                _logger.Warning(ex, "下载失败，尝试备用源：{Url}", candidate);
            }
        }
        throw new InvalidOperationException($"下载失败：{lastError?.Message}", lastError);
    }

    /// <summary>原始地址 + GitHub 加速镜像（仅 GitHub 域名追加）。</summary>
    private static IEnumerable<string> ExpandMirrors(string url)
    {
        yield return url;
        if (url.Contains("github.com", StringComparison.OrdinalIgnoreCase)
            || url.Contains("githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            yield return "https://ghproxy.net/" + url;
            yield return "https://ghfast.top/" + url;
        }
    }

    private async Task DownloadOnceAsync(
        string url,
        string destPath,
        IProgress<DependencyProgress>? progress,
        string label,
        CancellationToken ct,
        double startPercent,
        double endPercent)
    {
        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var partPath = destPath + ".part";

        using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1;
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            var buffer = new byte[1 << 16];
            long received = 0;
            var lastReport = DateTime.MinValue;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                if (progress is not null && (DateTime.UtcNow - lastReport).TotalMilliseconds >= 150)
                {
                    lastReport = DateTime.UtcNow;
                    var percent = total > 0
                        ? startPercent + (endPercent - startPercent) * received / total
                        : startPercent;
                    var size = total > 0
                        ? $"{received / 1048576.0:F1} / {total / 1048576.0:F1} MB"
                        : $"{received / 1048576.0:F1} MB";
                    progress.Report(new DependencyProgress(percent, $"{label}：{size}"));
                }
            }
            await output.FlushAsync(ct);
        }

        if (File.Exists(destPath)) File.Delete(destPath);
        File.Move(partPath, destPath);
    }

    private static void ExtractZip(string zipPath, Func<ZipArchiveEntry, bool> filter, string destDir, bool flatten)
    {
        Directory.CreateDirectory(destDir);
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            if (!filter(entry)) continue;
            var name = flatten ? entry.Name : entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var dest = Path.Combine(destDir, name);
            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            entry.ExtractToFile(dest, overwrite: true);
        }
    }

    private static string TempFile(string prefix, string extension)
        => Path.Combine(Path.GetTempPath(), $"aitoolbox-{prefix}-{Guid.NewGuid():N}{extension}");

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时文件删除失败不影响结果
        }
    }

    /// <summary>从 llama.cpp 最近若干发布中选择 Windows x64 运行时包（优先 Vulkan，其次 CPU）。
    /// 注意：仓库的 "latest" 发布可能只是 nightly 标记（无二进制资产），因此遍历 release 列表。</summary>
    private static async Task<string> ResolveLlamaCppZipUrlAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LlamaCppLatestApi);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("无法读取 llama.cpp 发布信息。");
            }

            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var candidates = new List<(int Score, string Url)>();
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrEmpty(url)) continue;
                    var lower = name.ToLowerInvariant();
                    if (!lower.StartsWith("llama-", StringComparison.Ordinal)) continue; // 排除 cudart- 等附件
                    if (!lower.EndsWith(".zip")) continue;
                    if (!lower.Contains("win") || !lower.Contains("x64") || !lower.Contains("bin")) continue;
                    var score = lower.Contains("vulkan") ? 0
                        : lower.Contains("cpu") ? 1
                        : lower.Contains("avx2") ? 2
                        : 3;
                    candidates.Add((score, url));
                }

                var best = candidates.OrderBy(c => c.Score).FirstOrDefault();
                if (!string.IsNullOrEmpty(best.Url)) return best.Url;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "查询 llama.cpp 发布列表失败，使用内置兜底版本");
        }

        return LlamaCppFallbackUrl;
    }

    // ===== WebView2 检测 =====

    private static string? GetWebView2Version()
    {
        const string guid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        var subKeys = new[]
        {
            $@"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{guid}",
            $@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{guid}",
        };
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var subKey in subKeys)
            {
                try
                {
                    using var key = hive.OpenSubKey(subKey);
                    if (key?.GetValue("pv") is string version
                        && !string.IsNullOrWhiteSpace(version)
                        && version != "0.0.0.0")
                    {
                        return version;
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "读取 WebView2 注册表失败：{Key}", subKey);
                }
            }
        }
        return null;
    }
}
