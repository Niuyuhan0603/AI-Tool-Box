using System.Diagnostics;
using System.IO;
using System.Text;
using Serilog;

namespace AI_Tool_Box.Services;

/// <summary>lit.exe（LiteParse2.0）命令行封装：文档文本提取与页面截图，完全离线。</summary>
public interface ILiteCliRunner
{
    /// <summary>提取文档文本（先走 PDF 文本层；扫描/图片型 PDF 自动回退中文 OCR）。</summary>
    Task<string> ParseToTextAsync(string filePath, string? password = null, CancellationToken ct = default);

    /// <summary>提取文档为 Markdown（保留标题/段落/列表/表格等结构；扫描/图片型 PDF 自动回退中文 OCR）。</summary>
    Task<string> ParseToMarkdownAsync(string filePath, string? password = null, CancellationToken ct = default);

    /// <summary>提取版式 JSON（每页文字项的坐标/字体/字号 + 矢量线 + 版式块），供 PDF→DOCX 重建表格与字体。
    /// 一次调用即可拿到「表格结构 + 文字 run 元数据」，调用方不要再追加 markdown 解析。返回从首个 '{' 起的 JSON 子串。</summary>
    Task<string> ParseToJsonAsync(string filePath, string? password = null, CancellationToken ct = default);

    /// <summary>逐页渲染为 PNG，返回生成的 PNG 文件路径（按页序）。<paramref name="pages"/> 为 1 基页码（如 "3" 或 "1,3,5"），null/空表示全部页。</summary>
    Task<IReadOnlyList<string>> ScreenshotAsync(string filePath, int dpi, string outputDir, string? password = null, string? pages = null, CancellationToken ct = default);
}

/// <summary>lit.exe（LiteParse2.0）命令行封装实现。进程调用范式与 <see cref="LiteParseOcrService"/> 保持一致。</summary>
public sealed class LiteCliRunner : ILiteCliRunner
{
    private readonly ILogger _logger;
    private readonly string? _engineDirOverride;

    /// <param name="logger">Serilog 日志。</param>
    /// <param name="engineDirOverride">引擎目录覆盖（测试/便携场景；null 时自动定位）。</param>
    public LiteCliRunner(ILogger logger, string? engineDirOverride = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _engineDirOverride = string.IsNullOrWhiteSpace(engineDirOverride) ? null : engineDirOverride;
    }

    /// <summary>引擎目录（含 lit.exe 与 *.traineddata）。</summary>
    public string EngineDirectory => _engineDirOverride ?? LiteEngineLocator.Resolve();

    /// <inheritdoc/>
    public async Task<string> ParseToTextAsync(string filePath, string? password = null, CancellationToken ct = default)
    {
        var engineDir = EngineDirectory;
        var textArgs = new List<string> { "parse", filePath, "--format", "text", "-q", "--tessdata-path", engineDir };
        var textLayer = await RunAsync(textArgs, password, ct).ConfigureAwait(false);
        if (textLayer.Trim().Length >= 5) return textLayer;

        // 文本层近乎为空 → 扫描件/图片型 PDF：回退中文 OCR
        // chi_sim+eng：同时识别中文与拉丁字母/数字（仅 chi_sim 时数字/字母常被误识为乱码）。
        // --dpi 300：提高渲染分辨率，显著改善扫描件 OCR 准确率（lit.exe 默认仅 150）。
        _logger.Information("lit.exe 文本层为空，改用 OCR（chi_sim+eng, 300dpi）重试：{Path}", filePath);
        var ocrArgs = new List<string> { "parse", filePath, "--format", "text", "-q", "--ocr-language", "chi_sim+eng", "--dpi", "300", "--tessdata-path", engineDir };
        try
        {
            return await RunAsync(ocrArgs, password, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "lit.exe OCR 兜底失败，返回文本层结果");
            return textLayer;
        }
    }

    /// <inheritdoc/>
    public async Task<string> ParseToMarkdownAsync(string filePath, string? password = null, CancellationToken ct = default)
    {
        var engineDir = EngineDirectory;
        // --image-mode off：剥离位图引用，仅保留结构化文本（图片不进入 DOCX）
        var mdArgs = new List<string> { "parse", filePath, "--format", "markdown", "--image-mode", "off", "-q", "--tessdata-path", engineDir };
        var native = await RunAsync(mdArgs, password, ct).ConfigureAwait(false);
        if (native.Trim().Length >= 5) return native;

        // 文本层近乎为空 → 扫描件/图片型 PDF：回退中文 OCR
        // chi_sim+eng：同时识别中文与拉丁字母/数字；--dpi 300：提高 OCR 渲染分辨率。
        _logger.Information("lit.exe markdown 文本层为空，改用 OCR（chi_sim+eng, 300dpi）重试：{Path}", filePath);
        var ocrArgs = new List<string> { "parse", filePath, "--format", "markdown", "--image-mode", "off", "-q", "--ocr-language", "chi_sim+eng", "--dpi", "300", "--tessdata-path", engineDir };
        try
        {
            return await RunAsync(ocrArgs, password, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "lit.exe markdown OCR 兜底失败，返回文本层结果");
            return native;
        }
    }

    /// <inheritdoc/>
    public async Task<string> ParseToJsonAsync(string filePath, string? password = null, CancellationToken ct = default)
    {
        var engineDir = EngineDirectory;
        // --extract-text-metadata：文字项带 font_name/font_size；--extract-vector-graphics：矢量线（用于下划线启发式）；
        // --extract-blocks：版式块（heading/paragraph/table…，表格含逐单元格 bbox），
        //   使一次调用同时拿到「表格结构 + run 字体元数据」，PDF→DOCX 无需再跑一次 markdown。
        // --ocr-language chi_sim+eng + --dpi 300：扫描件可读数字/字母；不影响文本层 PDF 的字体元数据。
        var args = new List<string>
        {
            "parse", filePath, "--format", "json", "--image-mode", "off",
            "--extract-text-metadata", "--extract-vector-graphics", "--extract-blocks",
            "-q", "--ocr-language", "chi_sim+eng", "--dpi", "300", "--tessdata-path", engineDir
        };
        var raw = await RunAsync(args, password, ct).ConfigureAwait(false);
        // lit.exe 输出可能含非 JSON 前导日志，从首个 '{' 起截取。
        var idx = raw.IndexOf('{');
        return idx >= 0 ? raw[idx..] : raw;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ScreenshotAsync(string filePath, int dpi, string outputDir, string? password = null, string? pages = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDir);
        var args = new List<string> { "screenshot", filePath, "--output-dir", outputDir, "--dpi", dpi.ToString(), "-q" };
        if (!string.IsNullOrWhiteSpace(pages))
        {
            args.Add("--target-pages");
            args.Add(pages);
        }
        await RunAsync(args, password, ct).ConfigureAwait(false);

        // lit.exe 输出 page_1.png / page_2.png …，按页码（自然序）返回
        return Directory.EnumerateFiles(outputDir, "page_*.png")
            .OrderBy(ExtractPageNumber)
            .ToList();
    }

    private static int ExtractPageNumber(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var digits = new string(name.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var n) ? n : 0;
    }

    /// <summary>启动 lit.exe 并返回 stdout；退出码非 0 时抛出含 stderr 摘要的异常。</summary>
    private async Task<string> RunAsync(IReadOnlyList<string> args, string? password, CancellationToken ct)
    {
        var engineDir = EngineDirectory;
        var litPath = Path.Combine(engineDir, "lit.exe");
        if (!File.Exists(litPath))
        {
            throw new FileNotFoundException("LiteParse2.0 引擎未找到：lit.exe", litPath);
        }

        var psi = new ProcessStartInfo
        {
            FileName = litPath,
            WorkingDirectory = engineDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["TESSDATA_PREFIX"] = engineDir;
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (!string.IsNullOrEmpty(password))
        {
            psi.ArgumentList.Add("--password");
            psi.ArgumentList.Add(password);
        }

        _logger.Information("lit.exe 调用：{Args}", string.Join(' ', args));

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"无法启动 lit.exe：{ex.Message}", ex);
        }

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程已退出/已释放：忽略
            }
        });

        // 并发读取 stdout/stderr，避免管道缓冲区塞满导致子进程阻塞
        var outTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        var stdout = await outTask.ConfigureAwait(false);
        var err = (await errTask.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0)
        {
            var snippet = err.Length > 300 ? err[..300] : err;
            throw new InvalidOperationException($"lit.exe 执行失败（退出码 {process.ExitCode}）：{snippet}");
        }
        return stdout;
    }
}
