using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>多模态 OCR 可用性状态。</summary>
public enum MtmdAvailabilityStatus
{
    /// <summary>CLI、模型、mmproj 均已解析到。</summary>
    Available,
    /// <summary>未找到 llama-mtmd-cli.exe。</summary>
    MissingCli,
    /// <summary>未扫描到可用的多模态模型（同一文件夹缺少主模型或 mmproj）。</summary>
    MissingModel,
    /// <summary>未找到 mmproj 视觉投影文件（mmproj*.gguf）。</summary>
    MissingMmproj,
}

/// <summary>扫描到的多模态模型候选项：同一文件夹内的主模型 + mmproj 组合。</summary>
/// <param name="DisplayName">界面显示名（文件夹名 + 量化标记 + 体积）。</param>
/// <param name="ModelPath">主模型 *.gguf 路径。</param>
/// <param name="MmprojPath">同一文件夹内的 mmproj*.gguf 路径。</param>
/// <param name="SizeBytes">主模型体积（字节，读取失败为 0）。</param>
/// <param name="Architecture">GGUF 中的 general.architecture（读取失败为 null）。</param>
public sealed record MtmdModelOption(
    string DisplayName,
    string ModelPath,
    string MmprojPath,
    long SizeBytes,
    string? Architecture);

/// <summary>多模态 OCR 探测结果：状态 + 已解析路径 + 扫描到的模型候选 + 期望路径清单（供 UI / 日志对照放文件）。</summary>
/// <param name="Status">可用性状态。</param>
/// <param name="CliPath">已解析到的 llama-mtmd-cli.exe（可能为 null）。</param>
/// <param name="ModelPath">已解析到的视觉模型（可能为 null）。</param>
/// <param name="MmprojPath">已解析到的 mmproj 文件（可能为 null）。</param>
/// <param name="ExpectedPaths">按解析顺序给出的期望路径清单（用于诊断）。</param>
/// <param name="Message">人类可读说明（缺什么、该放到哪里）。</param>
/// <param name="Options">模型目录中扫描到的多模态模型候选（按体积降序）。</param>
/// <param name="Selected">当前生效的候选项（设置命中项或第一个可用项）。</param>
public sealed record MtmdAvailability(
    MtmdAvailabilityStatus Status,
    string? CliPath,
    string? ModelPath,
    string? MmprojPath,
    IReadOnlyList<string> ExpectedPaths,
    string Message,
    IReadOnlyList<MtmdModelOption> Options,
    MtmdModelOption? Selected)
{
    /// <summary>三项是否齐备。</summary>
    public bool Available => Status == MtmdAvailabilityStatus.Available;

    /// <summary>期望路径清单（每行一条），用于 ToolTip / 日志。</summary>
    public string ExpectedPathsText => ExpectedPaths.Count == 0
        ? string.Empty
        : string.Join(Environment.NewLine, ExpectedPaths);
}

/// <summary>llama.cpp 多模态 CLI（llama-mtmd-cli.exe）OCR：把图片交给模型目录中扫描到的多模态模型识别为纯文本。
/// 用户手动下载运行时与 mmproj；缺文件时通过 <see cref="Probe"/> 明确告知，由调用方回退 lit.exe。</summary>
public interface IMtmdOcrService
{
    /// <summary>探测 CLI / 模型 / mmproj 是否就绪（读取当前设置，路径允许为空）。</summary>
    MtmdAvailability Probe();

    /// <summary>扫描模型目录，返回所有「主模型 + 同目录 mmproj」组合（按体积降序，缓存 5 秒）。</summary>
    IReadOnlyList<MtmdModelOption> DiscoverModels();

    /// <summary>清空扫描与探测缓存，使下一次 <see cref="Probe"/> / <see cref="DiscoverModels"/> 立即重新扫描。</summary>
    void Invalidate();

    /// <summary>识别单张图片，返回 CLI 标准输出文本；不可用或执行失败时抛出可读异常。</summary>
    /// <param name="imagePath">待识别图片（PNG/JPG）。</param>
    /// <param name="prompt">识别提示词；null 时使用内置“逐行识别、保持换行”提示词。</param>
    /// <param name="ct">取消令牌。</param>
    Task<string> RecognizeAsync(string imagePath, string? prompt = null, CancellationToken ct = default);
}

/// <summary>llama-mtmd-cli.exe 封装实现：路径全部来自 <see cref="IAppSettingsService"/>，进程用 ArgumentList 传递参数（含空格路径自动加引号）。</summary>
public sealed class MtmdOcrService : IMtmdOcrService
{
    /// <summary>默认识别提示词：逐行还原文字，不翻译、不解释。</summary>
    public const string DefaultPrompt =
        "请逐行识别图片中的所有文字，严格保持原始换行与阅读顺序，不要翻译、不要解释、不要添加任何额外内容。";

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan ModelCacheTtl = TimeSpan.FromSeconds(5);
    private const int MaxScanDepth = 3;

    /// <summary>从文件名提取量化标记（Q4_K_M / Q8_0 / IQ4_XS / BF16 / F16 等）。</summary>
    private static readonly Regex QuantRegex = new(
        @"(?<![A-Za-z0-9])(IQ\d+_[A-Z0-9]+|Q\d+_K_[A-Z]+|Q\d+_K|Q\d+_\d|Q\d+_[01]|BF16|FP16|F16|F32)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ILogger _logger;
    private readonly IAppSettingsService _settings;
    private readonly LlamaCppService _runtime;
    private string? _cliHelpPath;
    private string _cliHelp = string.Empty;
    private readonly object _probeGate = new();
    private readonly object _modelsGate = new();
    private string _lastProbeSignature = string.Empty;
    private MtmdAvailability? _cachedProbe;
    private DateTime _cachedProbeAtUtc;
    private IReadOnlyList<MtmdModelOption>? _cachedModels;
    private DateTime _cachedModelsAtUtc;
    private IReadOnlyList<string> _lastScannedDirectories = Array.Empty<string>();

    /// <summary>初始化多模态 OCR 服务。</summary>
    public MtmdOcrService(ILogger logger, IAppSettingsService settings, LlamaCppService runtime)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _runtime = runtime;
    }

    /// <inheritdoc/>
    public MtmdAvailability Probe()
    {
        lock (_probeGate)
        {
            // 短时间内重复探测（UI 刷新 + 逐页识别）复用结果；保留 2 秒窗口，确保「重新检测」立即可生效
            if (_cachedProbe is not null && (DateTime.UtcNow - _cachedProbeAtUtc).TotalSeconds < 2)
            {
                return _cachedProbe;
            }

            var result = ProbeCore();
            _cachedProbe = result;
            _cachedProbeAtUtc = DateTime.UtcNow;
            return result;
        }
    }

    private MtmdAvailability ProbeCore()
    {
        var expected = new List<string>();
        var modelDir = ResolveModelDirectory();

        // ---- CLI：设置 → 模型目录 → 模型目录\llama-mtmd → 应用目录 Assets\mtmd ----
        var cliCandidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_settings.MtmdCliPath)) cliCandidates.Add(_settings.MtmdCliPath.Trim());
        cliCandidates.Add(Path.Combine(modelDir, "llama-mtmd-cli.exe"));
        cliCandidates.Add(Path.Combine(modelDir, "llama-mtmd", "llama-mtmd-cli.exe"));
        cliCandidates.Add(Path.Combine(AppContext.BaseDirectory, "Assets", "mtmd", "llama-mtmd-cli.exe"));
        var cli = FirstExisting(cliCandidates, expected, "llama-mtmd-cli.exe");

        // 用户显式选择优先，缺文件时报告该配置错误，不能悄悄换成另一份 OCR 模型。
        var options = DiscoverModels().ToList();
        var configuredModel = _settings.MtmdModelPath?.Trim();
        var configuredMmproj = _settings.MtmdMmprojPath?.Trim();
        MtmdModelOption? selected = null;
        string? model;
        string? mmproj;
        if (!string.IsNullOrWhiteSpace(configuredModel))
        {
            expected.Add(configuredModel);
            model = File.Exists(configuredModel) ? configuredModel : null;
            mmproj = !string.IsNullOrWhiteSpace(configuredMmproj)
                ? File.Exists(configuredMmproj) ? configuredMmproj : null
                : model is null ? null : FindMmproj(Path.GetDirectoryName(model)!);
            if (!string.IsNullOrWhiteSpace(configuredMmproj)) expected.Add(configuredMmproj);
            if (model is not null && mmproj is not null)
            {
                selected = new MtmdModelOption(BuildDisplayName(Path.GetDirectoryName(model)!, model, TryGetLength(model)),
                    model, mmproj, TryGetLength(model), TryReadArchitecture(model));
                options.RemoveAll(o => string.Equals(o.ModelPath, model, StringComparison.OrdinalIgnoreCase));
                options.Insert(0, selected);
            }
        }
        else
        {
            selected = options.FirstOrDefault();
            model = selected?.ModelPath;
            mmproj = !string.IsNullOrWhiteSpace(configuredMmproj)
                ? File.Exists(configuredMmproj) ? configuredMmproj : null : selected?.MmprojPath;
        }

        if (options.Count == 0)
        {
            expected.Add($"{Path.Combine(modelDir, "**", "*.gguf")}（同一文件夹需同时包含主模型与 mmproj*.gguf）");
            foreach (var dir in GetLastScannedDirectories().Take(20)) expected.Add($"{dir}（已扫描）");
        }

        var status = cli is null ? MtmdAvailabilityStatus.MissingCli
            : model is null ? MtmdAvailabilityStatus.MissingModel
            : mmproj is null ? MtmdAvailabilityStatus.MissingMmproj
            : MtmdAvailabilityStatus.Available;

        var message = status switch
        {
            MtmdAvailabilityStatus.MissingCli =>
                $"未找到 llama-mtmd-cli.exe，请放到 {Path.Combine(modelDir, "llama-mtmd-cli.exe")}（或在设置中填写 MtmdCliPath）。",
            MtmdAvailabilityStatus.MissingModel =>
                "未找到可用多模态模型：同一文件夹需同时包含主模型 *.gguf 与 mmproj*.gguf。" +
                BuildScannedDirectoriesText(modelDir),
            MtmdAvailabilityStatus.MissingMmproj =>
                $"未找到 mmproj 视觉投影文件（mmproj*.gguf），请与模型放在同一目录：{(model is not null ? Path.GetDirectoryName(model) : modelDir)}。",
            _ => $"多模态 OCR 就绪：CLI={cli}；模型={model}；mmproj={mmproj}。",
        };

        var availability = new MtmdAvailability(
            status,
            cli,
            model,
            mmproj,
            expected.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            message,
            options,
            selected);

        LogProbe(availability);
        return availability;
    }

    /// <inheritdoc/>
    public IReadOnlyList<MtmdModelOption> DiscoverModels()
    {
        lock (_modelsGate)
        {
            if (_cachedModels is not null && (DateTime.UtcNow - _cachedModelsAtUtc) < ModelCacheTtl)
            {
                return _cachedModels;
            }
        }

        var models = ScanModelFolders(out var scannedDirectories);
        lock (_modelsGate)
        {
            _cachedModels = models;
            _cachedModelsAtUtc = DateTime.UtcNow;
            _lastScannedDirectories = scannedDirectories;
        }
        return models;
    }

    /// <inheritdoc/>
    public void Invalidate()
    {
        lock (_modelsGate)
        {
            _cachedModels = null;
            _cachedModelsAtUtc = DateTime.MinValue;
        }
        lock (_probeGate)
        {
            _cachedProbe = null;
            _cachedProbeAtUtc = DateTime.MinValue;
        }
    }

    /// <summary>解析模型目录（空时回退到 %LOCALAPPDATA%\AI-Tool-Box\models）。</summary>
    private string ResolveModelDirectory()
    {
        var dir = _settings.ModelDirectory;
        return string.IsNullOrWhiteSpace(dir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI-Tool-Box", "models")
            : dir.Trim();
    }

    /// <summary>扫描模型目录（深度 ≤3，跳过 llama-mtmd 与隐藏目录），为每个「主模型 + mmproj」组合生成候选项。</summary>
    private IReadOnlyList<MtmdModelOption> ScanModelFolders(out List<string> scannedDirectories)
    {
        var options = new List<MtmdModelOption>();
        var scanned = new List<string>();
        scannedDirectories = scanned;

        var root = ResolveModelDirectory();
        if (!Directory.Exists(root)) return options;

        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((root, 0));
        while (pending.Count > 0)
        {
            var (dir, depth) = pending.Dequeue();
            scanned.Add(dir);

            List<string> ggufFiles;
            try
            {
                ggufFiles = Directory.EnumerateFiles(dir, "*.gguf", SearchOption.TopDirectoryOnly).ToList();
            }
            catch (Exception)
            {
                ggufFiles = new List<string>();
            }

            var mmprojs = ggufFiles.Where(IsMmprojFile).ToList();
            var mains = ggufFiles.Where(f => !IsMmprojFile(f)).ToList();
            if (mmprojs.Count > 0 && mains.Count > 0)
            {
                // 同一文件夹有多个 mmproj 时取体积最大的一个，主模型各生成一个候选项
                var mmproj = mmprojs
                    .Select(f => (Path: f, Size: TryGetLength(f)))
                    .OrderByDescending(x => x.Size)
                    .First().Path;

                foreach (var main in mains)
                {
                    var size = TryGetLength(main);
                    options.Add(new MtmdModelOption(
                        BuildDisplayName(dir, main, size),
                        main,
                        mmproj,
                        size,
                        TryReadArchitecture(main)));
                }
            }

            if (depth >= MaxScanDepth) continue;
            string[] subdirs;
            try
            {
                subdirs = Directory.GetDirectories(dir);
            }
            catch (Exception)
            {
                continue;
            }
            foreach (var sub in subdirs)
            {
                if (ShouldSkipDirectory(sub)) continue;
                pending.Enqueue((sub, depth + 1));
            }
        }

        return options
            .OrderByDescending(o => o.SizeBytes)
            .ThenBy(o => o.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsMmprojFile(string path) =>
        Path.GetFileName(path).Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldSkipDirectory(string dir)
    {
        try
        {
            var name = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(name)) return true;
            if (name.Equals("llama-mtmd", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.StartsWith(".", StringComparison.Ordinal)) return true;
            var attrs = File.GetAttributes(dir);
            return attrs.HasFlag(FileAttributes.Hidden) || attrs.HasFlag(FileAttributes.System);
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static long TryGetLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception) { return 0; }
    }

    private static string? TryReadArchitecture(string path)
    {
        try { return GgufInspector.Inspect(path).Architecture; }
        catch (Exception) { return null; }
    }

    /// <summary>生成显示名：文件夹名 · 量化标记 · 体积（GB，1 位小数）。</summary>
    private static string BuildDisplayName(string dir, string modelPath, long sizeBytes)
    {
        var folder = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folder)) folder = Path.GetFileNameWithoutExtension(modelPath);

        var sb = new StringBuilder(folder);
        var quant = QuantRegex.Match(Path.GetFileNameWithoutExtension(modelPath));
        if (quant.Success) sb.Append(" · ").Append(quant.Value.ToUpperInvariant());
        if (sizeBytes > 0) sb.Append(" · ").Append((sizeBytes / 1024d / 1024d / 1024d).ToString("0.0")).Append("GB");
        return sb.ToString();
    }

    private string BuildScannedDirectoriesText(string modelDir)
    {
        var dirs = GetLastScannedDirectories();
        if (dirs.Count == 0) return $"模型目录：{modelDir}（未扫描到任何子目录）。";
        var preview = string.Join(Environment.NewLine + "· ", dirs.Take(20));
        return $"模型目录：{modelDir}，已扫描 {dirs.Count} 个目录：{Environment.NewLine}· {preview}";
    }

    private IReadOnlyList<string> GetLastScannedDirectories()
    {
        lock (_modelsGate) return _lastScannedDirectories;
    }

    /// <inheritdoc/>
    public async Task<string> RecognizeAsync(string imagePath, string? prompt = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            throw new FileNotFoundException("待识别图片不存在。", imagePath);
        }

        var availability = Probe();
        if (!availability.Available)
        {
            var expected = availability.ExpectedPaths.Count == 0
                ? string.Empty
                : $"{Environment.NewLine}期望路径：{Environment.NewLine}{availability.ExpectedPathsText}";
            throw new InvalidOperationException($"本地多模态 OCR 不可用：{availability.Message}{expected}");
        }

        using var lease = await _runtime.AcquireVisionLeaseAsync(ct).ConfigureAwait(false);
        if (_cliHelpPath != availability.CliPath)
        {
            _cliHelp = await LlamaCppLocator.HelpAsync(availability.CliPath!, ct).ConfigureAwait(false);
            _cliHelpPath = availability.CliPath;
        }
        var finalPrompt = string.IsNullOrWhiteSpace(prompt) ? DefaultPrompt : prompt!;
        var gpuLayers = _settings.InferenceDevice.Equals("CPU", StringComparison.OrdinalIgnoreCase)
            ? 0 : Math.Max(0, _settings.MtmdGpuLayers);
        var total = Stopwatch.StartNew();

        var (stdout, stderr, exitCode) = await RunOnceAsync(availability, imagePath, finalPrompt, gpuLayers, ct)
            .ConfigureAwait(false);

        if (exitCode != 0 && gpuLayers != 0)
        {
            // MX250 等小显存显卡在 -ngl 99 时可能因显存不足失败：自动改用纯 CPU 重试一次
            _logger.Warning("llama-mtmd-cli GPU 模式失败（-ngl {Ngl}，退出码 {Code}），改用 -ngl 0 重试：{Error}",
                gpuLayers, exitCode, Clip(stderr));
            (stdout, stderr, exitCode) = await RunOnceAsync(availability, imagePath, finalPrompt, 0, ct)
                .ConfigureAwait(false);
        }

        total.Stop();
        _logger.Information("llama-mtmd-cli 识别结束：退出码={Code}，总耗时={Elapsed}ms，图片={Image}，输出长度={Length}",
            exitCode, total.ElapsedMilliseconds, Path.GetFileName(imagePath), stdout.Length);

        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"llama-mtmd-cli 识别失败（退出码 {exitCode}）：{Clip(stderr)}");
        }

        var text = Regex.Replace(stdout, @"<think>[\s\S]*?</think>", string.Empty, RegexOptions.IgnoreCase)
            .Replace("\r\n", "\n").Trim();
        if (text.Length == 0)
        {
            throw new InvalidOperationException("llama-mtmd-cli 执行成功，但未返回任何文本（可能是图片无文字或模型未正确加载）。");
        }
        return text;
    }

    /// <summary>启动一次 CLI；返回 stdout / stderr / 退出码（超时抛 TimeoutException）。</summary>
    private async Task<(string Stdout, string Stderr, int ExitCode)> RunOnceAsync(
        MtmdAvailability availability, string imagePath, string prompt, int gpuLayers, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = availability.CliPath!,
            WorkingDirectory = Path.GetDirectoryName(availability.CliPath!) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // ArgumentList 由 .NET 负责加引号，含空格路径（如 E:\AI Models\...）可正确传递
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add(availability.ModelPath!);
        psi.ArgumentList.Add("--mmproj");
        psi.ArgumentList.Add(availability.MmprojPath!);
        psi.ArgumentList.Add("--image");
        psi.ArgumentList.Add(imagePath);
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(prompt);
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("2048");
        psi.ArgumentList.Add("--temp");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-ngl");
        psi.ArgumentList.Add(_cliHelp.Contains("--fit-target", StringComparison.Ordinal) && gpuLayers > 0
            ? "auto" : Math.Min(gpuLayers, 8).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (_cliHelp.Contains("--fit-target", StringComparison.Ordinal) && gpuLayers > 0)
        {
            psi.ArgumentList.Add("--fit-target");
            psi.ArgumentList.Add("384");
        }
        if (_cliHelp.Contains("--no-mmproj-offload", StringComparison.Ordinal))
        {
            // 投影也占显存；小显存设备优先将视觉编码留在 CPU，文本层仍可部分卸载。
            psi.ArgumentList.Add("--no-mmproj-offload");
        }
        if (gpuLayers == 0 && _cliHelp.Contains("--no-op-offload", StringComparison.Ordinal)) psi.ArgumentList.Add("--no-op-offload");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(Math.Max(2048, _settings.LocalContextSize).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (_cliHelp.Contains("--no-warmup", StringComparison.Ordinal)) psi.ArgumentList.Add("--no-warmup");
        if (_settings.InferenceDevice.StartsWith("CUDA", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(_settings.InferenceDevice.AsSpan(4), out var device) && device >= 0)
            psi.Environment["CUDA_VISIBLE_DEVICES"] = device.ToString(System.Globalization.CultureInfo.InvariantCulture);

        _logger.Information("llama-mtmd-cli 调用：图片={Image}，-ngl={Ngl}，超时={Timeout}s",
            imagePath, gpuLayers, DefaultTimeout.TotalSeconds);

        var elapsed = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"无法启动 llama-mtmd-cli：{ex.Message}", ex);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultTimeout);
        using var killReg = timeoutCts.Token.Register(() => TryKill(process));

        // 并发读取 stdout/stderr，避免管道缓冲区塞满导致子进程阻塞
        var outTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException(
                $"llama-mtmd-cli 识别超时（{DefaultTimeout.TotalSeconds:0} 秒）：{Path.GetFileName(imagePath)}（可减少页数或换更小模型后重试）");
        }

        var stdout = await outTask.ConfigureAwait(false);
        var stderr = (await errTask.ConfigureAwait(false)).Trim();
        elapsed.Stop();

        // stderr 一律入日志（含耗时与退出码），便于排查 -ngl / 显存 / 模型加载问题
        if (stderr.Length > 0)
        {
            _logger.Information("llama-mtmd-cli stderr（退出码 {Code}，耗时 {Elapsed}ms）：{Stderr}",
                process.ExitCode, elapsed.ElapsedMilliseconds, Clip(stderr));
        }
        return (stdout, stderr, process.ExitCode);
    }

    private void LogProbe(MtmdAvailability availability)
    {
        var signature = $"{availability.Status}|{availability.CliPath}|{availability.ModelPath}|{availability.MmprojPath}";
        if (signature == _lastProbeSignature) return;
        _lastProbeSignature = signature;

        if (availability.Available)
        {
            _logger.Information("多模态 OCR 就绪：{Message}", availability.Message);
        }
        else
        {
            _logger.Warning("多模态 OCR 不可用（{Status}）：{Message}{NewLine}期望路径清单：{NewLine}{Paths}",
                availability.Status, availability.Message, Environment.NewLine, availability.ExpectedPathsText);
        }
    }

    private static string? FirstExisting(IEnumerable<string> candidates, List<string> expected, string label)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            expected.Add(candidate);
            if (File.Exists(candidate)) return candidate;
        }
        expected.Add($"{label}（以上位置均未找到）");
        return null;
    }

    /// <summary>在模型同目录查找 mmproj*.gguf / *mmproj*.gguf。</summary>
    private static string? FindMmproj(string dir)
    {
        if (!Directory.Exists(dir)) return null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.gguf", SearchOption.TopDirectoryOnly))
            {
                if (Path.GetFileName(file).Contains("mmproj", StringComparison.OrdinalIgnoreCase)) return file;
            }
        }
        catch (Exception)
        {
            // 目录不可访问：按未找到处理
        }
        return null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 进程已退出/已释放：忽略
        }
    }

    private static string Clip(string text) => text.Length > 2000 ? text[..2000] + "…" : text;
}
