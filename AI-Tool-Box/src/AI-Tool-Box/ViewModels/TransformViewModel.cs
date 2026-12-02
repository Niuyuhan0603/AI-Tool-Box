using AI_Tool_Box.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Web.WebView2.Core;
using Serilog;
using System.Collections.ObjectModel;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace AI_Tool_Box.ViewModels;

public enum TransformMode
{
    DocxToPdf = 0,
    PdfToDocx = 1,
    VideoToMp4 = 2,
    LinkDownload = 3,
    /// <summary>通用音视频格式互转（按目标扩展名自动选择 ffmpeg 参数）。</summary>
    MediaConvert = 4,
    /// <summary>EPUB 电子书 → PDF（解压 epub 取 XHTML 正文，经 WebView2 打印为 PDF）。</summary>
    EpubToPdf = 5,
}

/// <summary>文件转换 VM。</summary>
public partial class TransformViewModel : ObservableObject
{
    private readonly ILogger _logger;
    private readonly ITransformService _transform;
    private readonly ISnifferService? _sniffer; // 可选：Task10 复用 T9 m3u8 下载
    private readonly FfmpegLocator _ffmpeg;
    private readonly IPdfToolService _pdfTool;   // 纯 C# PDF 编辑（PDFsharp）
    private readonly ILiteCliRunner _liteCli;    // lit.exe：文本提取 / 页面渲染
    private readonly ILocalAiTextProcessor? _localAi; // 本地 AI 文本后处理（可选）
    private readonly IMtmdOcrService? _mtmd;     // 本地多模态 OCR（llama-mtmd-cli + 扫描到的多模态模型，可选）
    private readonly IAppSettingsService? _settings; // 多模态模型选择持久化（可选）
    private Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher; // 批量任务在后台线程更新 UI 用

    [ObservableProperty] private TransformMode _mode = TransformMode.DocxToPdf;
    [ObservableProperty] private string _inputPath = string.Empty;
    [ObservableProperty] private string _outputPath = string.Empty;
    [ObservableProperty] private string _downloadUrl = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _status = "选择任务类型，选取源文件或输入下载直链，点击转换/下载。";
    [ObservableProperty] private string _previewText = string.Empty;
    [ObservableProperty] private int _httpConcurrency = 128;
    [ObservableProperty] private int _m3u8Concurrency = 128;
    [ObservableProperty] private string? _ffmpegPath;

    /// <summary>PDF→DOCX 高保真模式：单次解析同时还原表格（真实 DOCX 表格）与字体/字号；关闭则走结构化 Markdown。</summary>
    [ObservableProperty] private bool _pdfHighFidelity = true;

    // ===== 本地 AI 后处理（PDF→Word / 批量任务 PDF→Word 共用） =====
    /// <summary>是否在写 DOCX 前用本地纯文本 GGUF 修正 OCR 乱码/断行（启用后走结构化 Markdown 路径）。</summary>
    [ObservableProperty] private bool _localAiPostProcess;
    /// <summary>是否存在可用的纯文本模型（视觉/多模态模型不算）。</summary>
    [ObservableProperty] private bool _localAiAvailable;
    /// <summary>用户选定的本地 AI 模型名。</summary>
    [ObservableProperty] private string? _selectedLocalAiModel;

    /// <summary>可选纯文本模型列表（已排除视觉模型）。</summary>
    public ObservableCollection<string> LocalAiModels { get; } = new();

    /// <summary>本地 AI 后处理复选框的提示文字（无纯文本模型时说明原因）。</summary>
    public string LocalAiToolTip => LocalAiAvailable
        ? "对 lit.exe 提取的文本做本地 AI 后处理（修正 OCR 乱码/错误断行/粘连字符）；启用后改走结构化 Markdown 路径，速度较慢。"
        : "本地 AI 后处理需要一个纯文本 GGUF 模型（如 Qwen2.5-1.5B-Instruct）；视觉/多模态模型不能用于此";

    // ===== PDF→Word 的 OCR 模型选择（唯一下拉：内置 lit.exe + 多模态模型） =====
    /// <summary>唯一 OCR 模型下拉：索引 0 固定为本地内置 lit.exe，其后为扫描到的多模态模型（选中即写入并持久化路径）。</summary>
    public ObservableCollection<OcrEngineOption> EngineOptions { get; } = new()
    {
        new OcrEngineOption("本地内置（lit.exe）", false, true, "LiteParse2.0 / lit.exe：保留表格与字体版式（高保真模式）。"),
    };

    [ObservableProperty] private OcrEngineOption? _selectedEngine;
    [ObservableProperty] private bool _mtmdAvailable;
    [ObservableProperty] private string _mtmdEngineHint = "正在检测本地多模态 OCR…";

    /// <summary>重建下拉期间抑制选中项联动（避免自动写入路径 / 递归探测）。</summary>
    private bool _syncingEngines;

    /// <summary>当前是否选择多模态模型（显式选择才生效，纯文本写 DOCX、无高保真版式）。</summary>
    public bool UseMtmdEngine => SelectedEngine?.UsesMtmd == true;

    partial void OnSelectedEngineChanged(OcrEngineOption? value)
    {
        OnPropertyChanged(nameof(UseMtmdEngine));
        if (_syncingEngines) return;
        if (value?.UsesMtmd != true || string.IsNullOrWhiteSpace(value.ModelPath)) return;

        // 选中多模态模型：持久化模型 + mmproj 路径，随后清缓存重探使转换使用新模型
        if (_settings is not null &&
            (!string.Equals(_settings.MtmdModelPath, value.ModelPath, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(_settings.MtmdMmprojPath, value.MmprojPath ?? string.Empty, StringComparison.OrdinalIgnoreCase)))
        {
            _settings.MtmdModelPath = value.ModelPath!;
            _settings.MtmdMmprojPath = value.MmprojPath ?? string.Empty;
        }

        _mtmd?.Invalidate();
        _ = RefreshMtmdAvailabilityAsync();
    }

    /// <summary>多模态可用性探测（后台读取路径，回到 UI 线程更新选项状态）。</summary>
    private async Task RefreshMtmdAvailabilityAsync()
    {
        if (_mtmd is null)
        {
            ApplyMtmdAvailability(null);
            return;
        }

        MtmdAvailability? availability = null;
        try { await Task.Run(() => availability = _mtmd.Probe()); }
        catch (Exception ex) { _logger.Warning(ex, "多模态 OCR 探测失败"); }

        Dispatch(() => ApplyMtmdAvailability(availability));
    }

    private void ApplyMtmdAvailability(MtmdAvailability? availability)
    {
        MtmdAvailable = availability?.Available == true;

        // 重建唯一的 OCR 模型下拉：内置项保持不变，其后追加扫描到的多模态模型
        _syncingEngines = true;
        try
        {
            SyncEngineOptions(availability?.Options ?? Array.Empty<MtmdModelOption>());
            var desiredPath = SelectedEngine?.UsesMtmd == true ? SelectedEngine.ModelPath : null;
            SelectedEngine = string.IsNullOrWhiteSpace(desiredPath)
                ? EngineOptions[0]
                : EngineOptions.FirstOrDefault(o =>
                    string.Equals(o.ModelPath, desiredPath, StringComparison.OrdinalIgnoreCase)) ?? EngineOptions[0];
        }
        finally
        {
            _syncingEngines = false;
        }

        MtmdEngineHint = availability is null
            ? "多模态 OCR 服务未注册。"
            : MtmdAvailable
                ? "可用：多模态结果按纯文本写入 DOCX（不做高保真版式）。"
                : BuildMtmdUnavailableHint(availability);

        if (!MtmdAvailable && UseMtmdEngine)
        {
            SelectedEngine = EngineOptions[0];
            Status = "本地多模态 OCR 不可用，已回退 lit.exe。";
        }
    }

    /// <summary>同步「本地内置 + 多模态模型」候选；路径序列一致时不做增删，避免 ComboBox 选中项抖动。</summary>
    private void SyncEngineOptions(IReadOnlyList<MtmdModelOption> options)
    {
        var same = EngineOptions.Count - 1 == options.Count;
        if (same)
        {
            for (var i = 0; i < options.Count; i++)
            {
                if (!string.Equals(EngineOptions[i + 1].ModelPath, options[i].ModelPath, StringComparison.OrdinalIgnoreCase))
                {
                    same = false;
                    break;
                }
            }
        }

        if (same)
        {
            for (var i = 0; i < options.Count; i++) EngineOptions[i + 1].IsEnabled = MtmdAvailable;
            return;
        }

        while (EngineOptions.Count > 1) EngineOptions.RemoveAt(EngineOptions.Count - 1);
        foreach (var m in options)
        {
            EngineOptions.Add(new OcrEngineOption(m.DisplayName, usesMtmd: true, isEnabled: MtmdAvailable, hint: m.ModelPath)
            {
                ModelPath = m.ModelPath,
                MmprojPath = m.MmprojPath,
            });
        }
    }

    /// <summary>重新检测多模态引擎（丢弃缓存后重新扫描模型目录）。</summary>
    [RelayCommand]
    private Task RefreshMtmd()
    {
        _mtmd?.Invalidate();
        return RefreshMtmdAvailabilityAsync();
    }

    private static string BuildMtmdUnavailableHint(MtmdAvailability availability)
    {
        var sb = new System.Text.StringBuilder(availability.Message);
        if (availability.ExpectedPaths.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("期望路径（按顺序查找）：");
            foreach (var p in availability.ExpectedPaths) sb.AppendLine("· " + p);
        }
        return sb.ToString();
    }

    // ===== FFmpeg 设置卡片 =====
    [ObservableProperty] private string? _customFfmpegPath;
    private bool _suppressFfmpegPersist;

    public ObservableCollection<string> RecentOutputs { get; } = new();

    public TransformViewModel(ILogger logger, ITransformService transform, ISnifferService? sniffer = null, FfmpegLocator? ffmpeg = null,
        IPdfToolService? pdfTool = null, ILiteCliRunner? liteCli = null, ILocalAiTextProcessor? localAi = null,
        IMtmdOcrService? mtmd = null, IAppSettingsService? settings = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _transform = transform ?? throw new ArgumentNullException(nameof(transform));
        _sniffer = sniffer;
        _ffmpeg = ffmpeg ?? new FfmpegLocator();
        _pdfTool = pdfTool ?? new PdfToolService(logger);
        _liteCli = liteCli ?? new LiteCliRunner(logger);
        _localAi = localAi;
        _mtmd = mtmd;
        _settings = settings;
        _suppressFfmpegPersist = true;
        CustomFfmpegPath = _ffmpeg.GetCustomPath();
        _suppressFfmpegPersist = false;
        ReloadFfmpeg();
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        SelectedEngine = EngineOptions[0];
        _ = InitializeLocalAiAsync();
        _ = RefreshMtmdAvailabilityAsync();
    }

    /// <summary>加载可选纯文本模型列表；视觉/多模态模型不会出现在列表中。</summary>
    private async Task InitializeLocalAiAsync()
    {
        if (_localAi is null) return;
        try
        {
            var models = await _localAi.ListTextModelsAsync();
            void Apply()
            {
                LocalAiModels.Clear();
                foreach (var m in models) LocalAiModels.Add(m);
                LocalAiAvailable = models.Count > 0;
                SelectedLocalAiModel = models.Count > 0 ? models[0] : null;
                if (!LocalAiAvailable) LocalAiPostProcess = false;
            }
            if (_dispatcher is null || _dispatcher.HasThreadAccess) Apply();
            else _dispatcher.TryEnqueue(Apply);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "加载本地 AI 文本模型列表失败");
        }
    }

    partial void OnLocalAiAvailableChanged(bool value) => OnPropertyChanged(nameof(LocalAiToolTip));

    // ==================== FFmpeg 设置 ====================

    private void ReloadFfmpeg()
    {
        var p = _transform.LocateFfmpeg();
        FfmpegPath = p is null ? "未检测到（请在上方指定外部 ffmpeg.exe 路径，或安装 ffmpeg 并加入系统 PATH）" : p;
    }

    partial void OnCustomFfmpegPathChanged(string? value)
    {
        if (_suppressFfmpegPersist) return;
        _ffmpeg.SetCustomPath(string.IsNullOrWhiteSpace(value) ? null : value);
        ReloadFfmpeg();
        Status = string.IsNullOrWhiteSpace(value) ? "已清除 FFmpeg 自定义路径（恢复默认解析）。" : "已保存 FFmpeg 自定义路径。";
    }

    [RelayCommand]
    private void RefreshFfmpeg()
    {
        ReloadFfmpeg();
        Status = "已刷新 FFmpeg 检测。";
    }

    [RelayCommand]
    private async Task BrowseFfmpeg()
    {
        try
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            picker.FileTypeFilter.Add(".exe");
            var f = await picker.PickSingleFileAsync();
            if (f is not null) CustomFfmpegPath = f.Path; // 触发持久化与刷新
        }
        catch (Exception ex) { _logger.Error(ex, "选择 ffmpeg.exe 失败"); Status = $"选择失败：{ex.Message}"; }
    }

    [RelayCommand]
    private void ResetFfmpeg()
    {
        if (string.IsNullOrWhiteSpace(CustomFfmpegPath))
        {
            Status = "当前未设置自定义 FFmpeg 路径（已在使用默认解析）。";
            return;
        }
        CustomFfmpegPath = null; // 触发持久化与刷新
    }

    partial void OnModeChanged(TransformMode value)
    {
        Progress = 0;
        PreviewText = string.Empty;
        // 切换任务类型后，源/输出路径属于上一类型，清空以免残留（新类型选取源文件时会自动补全输出路径）。
        InputPath = string.Empty;
        OutputPath = string.Empty;
        Status = value switch
        {
            TransformMode.DocxToPdf => "选择 .docx 文件并指定输出 .pdf（本地渲染，正确显示中文与段落层级）。",
            TransformMode.PdfToDocx => "选择 .pdf 文件并指定输出 .docx（一次解析：表格优先 + 字体/字号还原）。",
            TransformMode.VideoToMp4 => "选择任意视频源文件，调用 FFmpeg 转为 MP4（H.264 + AAC，faststart）。",
            TransformMode.LinkDownload => "粘贴直链或 m3u8：HTTP 直链自动 Range 分块；m3u8 自动调用媒体嗅探器下载器。",
            TransformMode.EpubToPdf => "选择 .epub 电子书并指定输出 .pdf（按章节顺序提取正文后本地打印，保留中文）。",
            _ => Status
        };
    }

    [RelayCommand]
    private async Task PickInputFile()
    {
        try
        {
            var picker = new FileOpenPicker();
            // 关联窗口句柄（WinUI3 必填）
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            picker.FileTypeFilter.Add("*");
            var f = await picker.PickSingleFileAsync();
            if (f is not null)
            {
                InputPath = f.Path;
                Status = $"已选择源文件：{f.Name}";
                if (Mode == TransformMode.DocxToPdf &&
                    string.IsNullOrEmpty(OutputPath) &&
                    InputPath.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
                {
                    OutputPath = Path.ChangeExtension(InputPath, ".pdf");
                }
                if (Mode == TransformMode.PdfToDocx &&
                    string.IsNullOrEmpty(OutputPath) &&
                    InputPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    OutputPath = Path.ChangeExtension(InputPath, ".docx");
                }
                if (Mode == TransformMode.VideoToMp4 &&
                    string.IsNullOrEmpty(OutputPath) &&
                    !InputPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    OutputPath = Path.ChangeExtension(InputPath, ".mp4");
                }
                if (Mode == TransformMode.EpubToPdf &&
                    string.IsNullOrEmpty(OutputPath) &&
                    InputPath.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
                {
                    OutputPath = Path.ChangeExtension(InputPath, ".pdf");
                }
                if (Mode == TransformMode.MediaConvert && !string.IsNullOrEmpty(OutputPath) &&
                    string.Equals(Path.GetExtension(InputPath), Path.GetExtension(OutputPath), StringComparison.OrdinalIgnoreCase))
                {
                    OutputPath = string.Empty; // 同格式时清空，避免误覆盖源文件
                    Status = $"已选择源文件：{f.Name}（请选择不同扩展名的输出格式）";
                }
                if ((Mode == TransformMode.DocxToPdf || Mode == TransformMode.PdfToDocx))
                {
                    // 预览在后台线程解析；但 PreviewText 绑定到 XAML TextBox，
                    // 必须在 UI 线程更新，否则跨线程写控件会抛 COMException (0x8001010E)。
                    var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                    void SetPreview(string text)
                    {
                        if (dispatcher is null) { PreviewText = text; return; }
                        dispatcher.TryEnqueue(() => PreviewText = text);
                    }
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var preview = Mode == TransformMode.DocxToPdf
                                ? await _transform.DocxExtractTextAsync(InputPath)
                                : await _liteCli.ParseToTextAsync(InputPath);
                            SetPreview(preview.Length > 10_000 ? preview[..10_000] : preview);
                        }
                        catch (Exception ex) { SetPreview($"预览失败：{ex.Message}"); }
                    });
                }
            }
        }
        catch (Exception ex) { _logger.Error(ex, "选择输入文件失败"); Status = $"选择失败：{ex.Message}"; }
    }

    [RelayCommand]
    private async Task PickOutputFile()
    {
        try
        {
            var picker = new FileSavePicker();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            picker.FileTypeChoices.Add("PDF", new[] { ".pdf" });
            picker.FileTypeChoices.Add("Word 文档", new[] { ".docx" });
            picker.FileTypeChoices.Add("MP4 视频", new[] { ".mp4" });
            picker.FileTypeChoices.Add("MP3 音频", new[] { ".mp3" });
            picker.FileTypeChoices.Add("无损 FLAC", new[] { ".flac" });
            picker.FileTypeChoices.Add("WAV 音频", new[] { ".wav" });
            picker.FileTypeChoices.Add("MKV 视频", new[] { ".mkv" });
            picker.FileTypeChoices.Add("任意", new[] { "*" });
            if (!string.IsNullOrEmpty(OutputPath))
            {
                picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
                picker.SuggestedFileName = Path.GetFileName(OutputPath);
            }
            var f = await picker.PickSaveFileAsync();
            if (f is not null) OutputPath = f.Path;
        }
        catch (Exception ex) { _logger.Error(ex, "选择输出文件失败"); Status = $"选择失败：{ex.Message}"; }
    }

    private IProgress<double> MakeProgress()
    {
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        var p = new Progress<double>(d =>
        {
            dispatcher?.TryEnqueue(() => Progress = d);
        });
        return p;
    }

    /// <summary>设置粗阶段进度（0..1）与状态文字。用于无法获取真实进度的单次阻塞转换（WebView2 打印 / lit.exe 解析）。</summary>
    private void Stage(double fraction, string message)
    {
        Progress = fraction;
        Status = message;
    }

    /// <summary>
    /// PDF→DOCX 单一管线（**每次转换最多调用一次 lit.exe**）：
    /// 本地 AI 后处理开启 → 一次 <c>--format markdown</c>，先由纯文本模型纠正 OCR 乱码/断行，再写 DOCX；
    /// 高保真开启 → 一次 <c>--format json --extract-blocks</c>，表格用 blocks 重建为真实 DOCX 表格，其余文字按 run 还原字体/字号；
    /// 高保真关闭 → 一次 <c>--format markdown</c>（结构化标题/列表/表格），由 Open XML 生成 DOCX。
    /// 返回本次实际使用的还原路径，供状态栏/任务行说明。
    /// </summary>
    private async Task<string> ConvertPdfToDocxAsync(string pdfPath, string outDocx, Action<double, string>? stage = null)
    {
        // 显式选择本地多模态：lit.exe 逐页渲染 300 DPI PNG → 扫描到的多模态模型逐页识别 → 纯文本写 DOCX（不做高保真版式）。
        // 运行期失败（显存不足/模型损坏）自动回退下面的 lit.exe 路径。
        if (UseMtmdEngine && MtmdAvailable && _mtmd is not null)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"aibox-mtmd-{Guid.NewGuid():N}");
            try
            {
                stage?.Invoke(0.03, "多模态 OCR：渲染 PDF 页面（300 DPI）…");
                var pngs = await _liteCli.ScreenshotAsync(pdfPath, dpi: 300, outputDir: tempDir);
                if (pngs.Count == 0)
                {
                    throw new InvalidOperationException("PDF 未渲染出任何页面图片。");
                }

                var lines = new List<string>();
                for (int i = 0; i < pngs.Count; i++)
                {
                    stage?.Invoke(0.08 + 0.82 * i / pngs.Count, $"多模态 OCR 识别第 {i + 1}/{pngs.Count} 页…");
                    var text = await _mtmd.RecognizeAsync(pngs[i]);
                    if (lines.Count > 0) lines.Add(string.Empty);
                    lines.Add($"--- 第 {i + 1} 页 ---");
                    foreach (var line in text.Replace("\r\n", "\n").Split('\n')) lines.Add(line);
                }

                stage?.Invoke(0.92, "写出 DOCX（多模态 OCR 纯文本）…");
                await _transform.WriteDocxFromLinesAsync(outDocx, lines, title: Path.GetFileNameWithoutExtension(pdfPath));
                return $"多模态 OCR（{SelectedEngine?.Name ?? "自动扫描模型"}，纯文本，无版式还原）";
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "多模态 OCR 失败，回退 lit.exe 路径：{Path}", pdfPath);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); }
                catch { /* 临时目录清理失败可忽略 */ }
            }
        }

        // 本地 AI 后处理开启时：lit.exe 提取 Markdown（扫描件自动 OCR）→ 本地纯文本模型纠正乱码/断行 → 写 DOCX。
        if (LocalAiPostProcess && LocalAiAvailable && _localAi is not null)
        {
            stage?.Invoke(0.05, "提取 PDF 结构（Markdown，单次调用）…");
            var mdForAi = await _liteCli.ParseToMarkdownAsync(pdfPath);
            if (string.IsNullOrWhiteSpace(mdForAi))
                throw new InvalidOperationException("未提取到文字（可能是空文档或引擎未返回内容）。");

            stage?.Invoke(0.3, "正在本地 AI 后处理（修正 OCR 乱码/断行）…");
            var polished = await _localAi.PolishOcrTextAsync(mdForAi, SelectedLocalAiModel);
            if (string.IsNullOrWhiteSpace(polished)) polished = mdForAi; // 后处理失败时回退原文

            stage?.Invoke(0.75, "写出 DOCX（本地 AI 后处理结果）…");
            await _transform.WriteDocxFromMarkdownAsync(outDocx, polished, title: Path.GetFileNameWithoutExtension(pdfPath));
            return PdfHighFidelity
                ? "本地 AI 后处理（结构化 Markdown；高保真表格/字体本次未启用）"
                : "本地 AI 后处理（结构化 Markdown）";
        }

        if (PdfHighFidelity)
        {
            stage?.Invoke(0.05, "解析 PDF（版式 + 表格结构，单次调用）…");
            var json = await _liteCli.ParseToJsonAsync(pdfPath);
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidOperationException("PDF 引擎未返回版式数据（可能是空文档）。");

            stage?.Invoke(0.65, "重建 DOCX（表格优先，还原字体/字号）…");
            var result = await _transform.WriteDocxFromPdfLayoutAsync(
                outDocx, json, title: Path.GetFileNameWithoutExtension(pdfPath));
            if (!result.Written)
                throw new InvalidOperationException($"高保真重建失败：{result.Strategy}。可关闭「高保真模式」改用结构化 Markdown。");
            return result.Strategy;
        }

        stage?.Invoke(0.05, "提取 PDF 结构（Markdown，单次调用）…");
        var md = await _liteCli.ParseToMarkdownAsync(pdfPath);
        if (string.IsNullOrWhiteSpace(md))
            throw new InvalidOperationException("未提取到文字（可能是扫描件/图片型 PDF，请启用高保真模式走 OCR 版式解析）。");

        stage?.Invoke(0.7, "写出 DOCX（结构化）…");
        await _transform.WriteDocxFromMarkdownAsync(outDocx, md, title: Path.GetFileNameWithoutExtension(pdfPath));
        return "结构化 Markdown（关闭高保真：标题/列表/表格按阅读顺序）";
    }

    private bool CanRun => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        IsBusy = true;
        Progress = 0;
        try
        {
            switch (Mode)
            {
                case TransformMode.DocxToPdf:
                    {
                        if (string.IsNullOrWhiteSpace(InputPath) || !File.Exists(InputPath)) throw new FileNotFoundException("请选择存在的 .docx 文件。");
                        if (string.IsNullOrWhiteSpace(OutputPath)) throw new ArgumentException("请选择输出 PDF 路径。");
                        Status = "本地渲染 DOCX（保留中文与段落层级）…";
                        await DocxToPdfAsync(InputPath, OutputPath, Stage);
                        Progress = 1;
                        Status = $"已导出 PDF：{OutputPath}";
                        RecentOutputs.Insert(0, OutputPath);
                    }
                    break;
                case TransformMode.PdfToDocx:
                    {
                        if (string.IsNullOrWhiteSpace(InputPath) || !File.Exists(InputPath)) throw new FileNotFoundException("请选择存在的 .pdf 文件。");
                        if (string.IsNullOrWhiteSpace(OutputPath)) throw new ArgumentException("请选择输出 DOCX 路径。");
                        var strategy = await ConvertPdfToDocxAsync(InputPath, OutputPath, Stage);
                        Progress = 1;
                        Status = $"已导出 DOCX：{OutputPath}（本次路径：{strategy}）";
                        RecentOutputs.Insert(0, OutputPath);
                    }
                    break;
                case TransformMode.EpubToPdf:
                    {
                        if (string.IsNullOrWhiteSpace(InputPath) || !File.Exists(InputPath)) throw new FileNotFoundException("请选择存在的 .epub 文件。");
                        if (string.IsNullOrWhiteSpace(OutputPath)) throw new ArgumentException("请选择输出 PDF 路径。");
                        await EpubToPdfAsync(InputPath, OutputPath, Stage);
                        Progress = 1;
                        Status = $"已导出 PDF：{OutputPath}";
                        RecentOutputs.Insert(0, OutputPath);
                    }
                    break;
                case TransformMode.VideoToMp4:
                    {
                        if (string.IsNullOrWhiteSpace(InputPath) || !File.Exists(InputPath)) throw new FileNotFoundException("请选择存在的视频文件。");
                        if (string.IsNullOrWhiteSpace(OutputPath)) throw new ArgumentException("请选择输出 MP4 路径。");
                        Status = "开始调用 FFmpeg 转码（可长时间运行）…";
                        var result = await _transform.ConvertToMp4Async(InputPath, OutputPath, progress: MakeProgress());
                        Status = $"转码完成：{result}";
                        RecentOutputs.Insert(0, result);
                    }
                    break;
                case TransformMode.MediaConvert:
                    {
                        if (string.IsNullOrWhiteSpace(InputPath) || !File.Exists(InputPath)) throw new FileNotFoundException("请选择存在的音视频文件。");
                        if (string.IsNullOrWhiteSpace(OutputPath)) throw new ArgumentException("请选择输出文件路径（扩展名决定目标格式，如 .mp3/.mkv/.flac）。");
                        if (string.Equals(Path.GetExtension(InputPath), Path.GetExtension(OutputPath), StringComparison.OrdinalIgnoreCase))
                            throw new ArgumentException("输入与输出扩展名相同，请选择不同的目标格式。");
                        Status = $"开始音视频转换（{Path.GetExtension(OutputPath).TrimStart('.').ToUpperInvariant()}）…";
                        var result = await _transform.ConvertMediaAsync(InputPath, OutputPath, progress: MakeProgress());
                        Status = $"转换完成：{result}";
                        RecentOutputs.Insert(0, result);
                    }
                    break;
                case TransformMode.LinkDownload:
                    {
                        if (string.IsNullOrWhiteSpace(DownloadUrl)) throw new ArgumentException("请输入要下载的直链 URL（HTTP/HTTPS 或 m3u8）。");
                        var url = DownloadUrl.Trim();
                        if (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                        {
                            if (_sniffer is null) throw new InvalidOperationException("嗅探器未就绪（Task 9 未初始化）。");
                            Status = "调用媒体嗅探器的 m3u8 下载器…";
                            var item = new SnifferResourceItem
                            {
                                Url = url,
                                Kind = SnifferResourceKind.M3u8,
                                Title = string.IsNullOrWhiteSpace(OutputPath) ? $"m3u8-download-{DateTime.Now:yyyyMMdd-HHmmss}" : Path.GetFileNameWithoutExtension(OutputPath),
                                PageUrl = url,
                            };
                            var task = await _sniffer.DownloadAsync(item,
                                saveDir: string.IsNullOrWhiteSpace(OutputPath) ? null : Path.GetDirectoryName(OutputPath),
                                m3u8Concurrency: Math.Max(1, M3u8Concurrency));
                            Status = task.IsCompleted
                                ? $"m3u8 下载完成：{task.LocalPath}"
                                : $"m3u8 下载任务已派发：{task.Status} {task.ProgressPercentDisplay}";
                            RecentOutputs.Insert(0, task.LocalPath);
                        }
                        else
                        {
                            if (string.IsNullOrWhiteSpace(OutputPath))
                            {
                                OutputPath = Path.Combine(
                                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                    "Downloads",
                                    Uri.TryCreate(url, UriKind.Absolute, out var u) ? (string.IsNullOrWhiteSpace(u.LocalPath.Trim('/')) ? $"file-{Guid.NewGuid():N}" : Path.GetFileName(u.LocalPath.TrimEnd('/'))) : $"file-{Guid.NewGuid():N}");
                            }
                            Status = "HTTP Range 分块下载…";
                            var path = await _transform.DownloadHttpRangeAsync(url, OutputPath,
                                concurrency: Math.Max(1, HttpConcurrency),
                                progress: MakeProgress());
                            Status = $"下载完成：{path}";
                            RecentOutputs.Insert(0, path);
                        }
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "转换/下载失败");
            Status = $"失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            if (Progress < 1 && Progress > 0) Progress = 0;
            RunCommand.NotifyCanExecuteChanged();
        }
    }

    partial void OnIsBusyChanged(bool value) => RunCommand.NotifyCanExecuteChanged();

    // ==================== PDF 工具（纯 C#：PDFsharp 编辑 + lit.exe 文本/渲染） ====================

    /// <summary>PDF 输出目录：%USERPROFILE%\Downloads\AI-Tool-Box\Transform\</summary>
    private static string PdfOutputDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AI-Tool-Box", "Transform");

    [ObservableProperty] private string _pdfStatus = "图片→PDF / PDF合并 / PDF→PNG，输出保存到 下载\\AI-Tool-Box\\Transform\\。全部本地处理，完全离线。";
    [ObservableProperty] private bool _pdfBusy;
    [ObservableProperty] private double _pdfProgress;

    private bool CanPdf => !PdfBusy;

    // ===== 办公文件：DOCX → PDF（WebView2 打印，保留中文/段落）与 PDF → DOCX（PDF 引擎提取文字） =====

    private CoreWebView2? _printWeb;

    /// <summary>由页面把负责打印的 CoreWebView2 交给 VM（必须在 UI 线程调用）。</summary>
    public void AttachPrintWeb(CoreWebView2 web) => _printWeb = web;

    /// <summary>把 DOCX 转成 HTML 后用 WebView2 打印为 PDF（避免标准 Helvetica 无法显示中文）。</summary>
    private async Task DocxToPdfAsync(string docxPath, string outPdf, Action<double, string>? stage = null)
    {
        stage?.Invoke(0.05, "解析 DOCX 内容…");
        var bodyHtml = await _transform.DocxToHtmlAsync(docxPath);
        await PrintHtmlToPdfAsync(bodyHtml, Path.GetFileNameWithoutExtension(docxPath), outPdf, stage);
    }

    /// <summary>
    /// EPUB → PDF：解压 epub 按 spine 顺序取出各章 XHTML 正文，拼成可打印 HTML 后由 WebView2 打印为 PDF。
    /// 仅保留文字与基本结构（标题/段落/列表/表格），epub 内嵌图片与自定义 CSS 不参与打印。
    /// </summary>
    private async Task EpubToPdfAsync(string epubPath, string outPdf, Action<double, string>? stage = null)
    {
        stage?.Invoke(0.05, "解压 EPUB 并提取章节正文…");
        var bodyHtml = await _transform.EpubToHtmlAsync(epubPath);
        if (string.IsNullOrWhiteSpace(bodyHtml))
            throw new InvalidOperationException("EPUB 内未提取到可打印的正文内容。");
        stage?.Invoke(0.25, "排版中…");
        await PrintHtmlToPdfAsync(bodyHtml, Path.GetFileNameWithoutExtension(epubPath), outPdf, stage);
    }

    /// <summary>把 HTML 片段包装成完整打印页并用 WebView2 打印为 PDF（DOCX→PDF 与 EPUB→PDF 共用）。</summary>
    private async Task PrintHtmlToPdfAsync(string bodyHtml, string title, string outPdf, Action<double, string>? stage = null)
    {
        if (_printWeb is null)
            throw new InvalidOperationException("PDF 打印组件尚未就绪（WebView2 正在初始化），请稍候重试。");
        var html = BuildPrintHtml(bodyHtml, title);
        var tmp = Path.Combine(Path.GetTempPath(), $"aibox-print-{Guid.NewGuid():N}.html");
        await File.WriteAllTextAsync(tmp, html, new System.Text.UTF8Encoding(false));
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e)
            {
                _printWeb.NavigationCompleted -= Handler;
                tcs.TrySetResult(e.IsSuccess);
            }
            _printWeb.NavigationCompleted += Handler;
            stage?.Invoke(0.35, "渲染页面…");
            _printWeb.Navigate(new Uri(tmp).AbsoluteUri);
            if (!await tcs.Task) throw new InvalidOperationException("内容渲染失败，无法打印为 PDF。");

            var settings = _printWeb.Environment.CreatePrintSettings();
            settings.Orientation = CoreWebView2PrintOrientation.Portrait;
            settings.ShouldPrintBackgrounds = true;
            settings.MarginTop = 0.4;
            settings.MarginBottom = 0.4;
            settings.MarginLeft = 0.4;
            settings.MarginRight = 0.4;

            var dir = Path.GetDirectoryName(outPdf);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            stage?.Invoke(0.75, "打印为 PDF…");
            var ok = await _printWeb.PrintToPdfAsync(outPdf, settings);
            if (!ok || !File.Exists(outPdf)) throw new InvalidOperationException("打印为 PDF 失败。");
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* 临时文件清理失败可忽略 */ }
        }
    }

    /// <summary>把 DOCX 转出的 HTML 片段包装成完整可打印页面（UTF-8 + 中文字体 + A4 版式）。</summary>
    private static string BuildPrintHtml(string bodyHtml, string title)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>");
        sb.Append(System.Net.WebUtility.HtmlEncode(title));
        sb.Append("</title><style>");
        sb.Append("@page{size:A4;margin:16mm;}");
        sb.Append("body{font-family:\"Microsoft YaHei\",\"SimSun\",\"Segoe UI\",serif;font-size:12pt;line-height:1.6;color:#111;margin:0;}");
        sb.Append("h1{font-size:20pt;margin:14pt 0 8pt;}h2{font-size:17pt;margin:12pt 0 6pt;}h3{font-size:15pt;margin:10pt 0 6pt;}");
        sb.Append("h4,h5,h6{font-size:13pt;margin:8pt 0 4pt;}p{margin:0 0 6pt;}img{max-width:100%;}");
        // 表格（EPUB 章节里常见）：合并边框 + 浅色表头，避免打印成无边线的散排文字
        sb.Append("table{border-collapse:collapse;width:100%;margin:6pt 0;}th,td{border:1px solid #999;padding:4pt 6pt;vertical-align:top;}th{background:#f2f2f2;}");
        sb.Append("</style></head><body>");
        sb.Append(bodyHtml);
        sb.Append("</body></html>");
        return sb.ToString();
    }

    /// <summary>WebView2（DOCX→PDF 打印）初始化失败回调。</summary>
    public void OnPrintWebInitFailed(string? message) => Status = $"PDF 打印组件初始化失败：{message}";

    partial void OnPdfBusyChanged(bool value)
    {
        ImagesToPdfCommand.NotifyCanExecuteChanged();
        MergePdfsCommand.NotifyCanExecuteChanged();
        PdfToPngsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanPdf))]
    private async Task ImagesToPdf()
    {
        try
        {
            var files = await PickFilesAsync(".jpg", ".jpeg", ".png");
            if (files.Count == 0) return;
            PdfBusy = true;
            PdfStatus = $"图片合成 PDF（{files.Count} 张）…";
            var outPath = UniqueOutputPath(Path.Combine(PdfOutputDir, $"images-{Stamp()}.pdf"));
            await Task.Run(() => _pdfTool.ImagesToPdf(files, outPath));
            PdfStatus = $"PDF 输出：{outPath}";
            RecentOutputs.Insert(0, outPath);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "图片转 PDF 失败");
            PdfStatus = $"图片转 PDF 失败：{ex.Message}";
        }
        finally { PdfBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanPdf))]
    private async Task MergePdfs()
    {
        try
        {
            var files = await PickFilesAsync(".pdf");
            if (files.Count == 0) return;
            if (files.Count < 2) { PdfStatus = "PDF 合并至少需要选择 2 个文件。"; return; }
            PdfBusy = true;
            PdfStatus = $"合并 {files.Count} 个 PDF…";
            var outPath = UniqueOutputPath(Path.Combine(PdfOutputDir, $"merged-{Stamp()}.pdf"));
            await Task.Run(() => _pdfTool.Merge(files, outPath));
            PdfStatus = $"PDF 输出：{outPath}";
            RecentOutputs.Insert(0, outPath);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "PDF 合并失败");
            PdfStatus = $"PDF 合并失败：{ex.Message}";
        }
        finally { PdfBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanPdf))]
    private async Task PdfToPngs()
    {
        try
        {
            var files = await PickFilesAsync(".pdf");
            if (files.Count == 0) return;
            var src = files[0];
            PdfBusy = true;
            PdfProgress = 0;
            var stem = SanitizeFileName(Path.GetFileNameWithoutExtension(src));
            var tmp = Path.Combine(Path.GetTempPath(), $"aibox-png-{Guid.NewGuid():N}");
            try
            {
                // 输出目录可能尚未创建（首次使用），提前建好，避免 File.Copy 抛 DirectoryNotFoundException。
                Directory.CreateDirectory(PdfOutputDir);
                var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                var total = _pdfTool.GetPageCount(src);

                if (total <= 0)
                {
                    // 无法读取页数：回退为一次性渲染 + 粗阶段进度
                    PdfStatus = "PDF 逐页转 PNG（300 DPI）…";
                    PdfProgress = 0.1;
                    var all = await _liteCli.ScreenshotAsync(src, dpi: 300, outputDir: tmp);
                    PdfProgress = 0.9;
                    var saved0 = 0;
                    for (int i = 0; i < all.Count; i++)
                    {
                        var dest = UniqueOutputPath(Path.Combine(PdfOutputDir, $"{stem}-page-{i + 1}.png"));
                        File.Copy(all[i], dest, overwrite: true);
                        RecentOutputs.Insert(0, dest);
                        saved0++;
                    }
                    PdfProgress = 1;
                    PdfStatus = saved0 == 0 ? "未生成 PNG（可能是空文档）。" : $"已导出 {saved0} 张 PNG（300 DPI）到 {PdfOutputDir}";
                    return;
                }

                // 逐页渲染：多线程并行调用 lit.exe（每页一个进程），实时汇报真实进度。
                PdfStatus = $"渲染中 0/{total}（300 DPI，多线程）…";
                var results = new string?[total];
                int done = 0;
                var parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
                using var sem = new SemaphoreSlim(parallelism);
                var tasks = new List<Task>(total);
                for (int i = 0; i < total; i++)
                {
                    int page = i + 1;
                    await sem.WaitAsync();
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            var pdir = Path.Combine(tmp, $"p{page}");
                            var one = await _liteCli.ScreenshotAsync(src, dpi: 300, outputDir: pdir, pages: page.ToString());
                            if (one.Count > 0) results[page - 1] = one[0];
                        }
                        catch (Exception ex)
                        {
                            _logger.Warning(ex, "PDF 第 {Page} 页渲染失败", page);
                        }
                        finally
                        {
                            sem.Release();
                            var c = System.Threading.Interlocked.Increment(ref done);
                            var frac = (double)c / total;
                            dispatcher?.TryEnqueue(() =>
                            {
                                PdfProgress = frac;
                                PdfStatus = $"渲染中 {c}/{total}（300 DPI，多线程）…";
                            });
                        }
                    }));
                }
                await Task.WhenAll(tasks);

                var saved = 0;
                for (int i = 0; i < total; i++)
                {
                    if (results[i] is null) continue;
                    var dest = UniqueOutputPath(Path.Combine(PdfOutputDir, $"{stem}-page-{i + 1}.png"));
                    File.Copy(results[i]!, dest, overwrite: true);
                    RecentOutputs.Insert(0, dest);
                    saved++;
                }
                PdfProgress = 1;
                PdfStatus = saved == 0 ? "未生成 PNG（可能是空文档）。" : $"已导出 {saved} 张 PNG（300 DPI）到 {PdfOutputDir}";
            }
            finally
            {
                try { Directory.Delete(tmp, recursive: true); } catch { /* 临时目录清理失败可忽略 */ }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "PDF 转 PNG 失败");
            PdfStatus = $"PDF 转 PNG 失败：{ex.Message}";
        }
        finally
        {
            if (PdfProgress < 1) PdfProgress = 0;
            PdfBusy = false;
        }
    }

    // ==================== NCM 转换（个人格式转换） ====================

    [ObservableProperty] private string _ncmStatus = "选择 .ncm 文件（可多选）后开始转换；输出 .mp3/.flac 保存在源文件所在目录。";
    [ObservableProperty] private string _ncmProgressText = string.Empty;
    [ObservableProperty] private string _ncmSummary = "未选择文件";
    [ObservableProperty] private bool _ncmBusy;

    private List<string> _ncmFiles = new();

    private bool CanConvertNcm => !NcmBusy;

    partial void OnNcmBusyChanged(bool value) => ConvertNcmCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private async Task PickNcmFiles()
    {
        try
        {
            var files = await PickFilesAsync(".ncm");
            if (files.Count == 0) return;
            _ncmFiles = files.ToList();
            NcmSummary = _ncmFiles.Count == 1
                ? Path.GetFileName(_ncmFiles[0])
                : $"{_ncmFiles.Count} 个文件（{Path.GetFileName(_ncmFiles[0])} …）";
            NcmStatus = $"已选择 {_ncmFiles.Count} 个 .ncm 文件，点击「开始转换」。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "选择 NCM 文件失败");
            NcmStatus = $"选择失败：{ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanConvertNcm))]
    private async Task ConvertNcm()
    {
        if (_ncmFiles.Count == 0)
        {
            NcmStatus = "请先选择 .ncm 文件。";
            return;
        }
        NcmBusy = true;
        try
        {
            int ok = 0, fail = 0;
            string lastOut = string.Empty;
            for (int i = 0; i < _ncmFiles.Count; i++)
            {
                var file = _ncmFiles[i];
                NcmProgressText = $"{i + 1}/{_ncmFiles.Count}";
                NcmStatus = $"转换中 {i + 1}/{_ncmFiles.Count}：{Path.GetFileName(file)}";
                try
                {
                    var r = await Task.Run(() => _transform.ConvertNcmAsync(file));
                    ok++;
                    lastOut = r.OutputPath;
                    RecentOutputs.Insert(0, r.OutputPath);
                }
                catch (Exception exFile)
                {
                    fail++;
                    _logger.Error(exFile, "NCM 单文件转换失败：{File}", file);
                    NcmStatus = $"失败 {Path.GetFileName(file)}：{exFile.Message}";
                }
            }
            NcmStatus = $"NCM 转换完成：成功 {ok} / 失败 {fail}。" +
                        (lastOut.Length > 0 ? $" 最新输出：{lastOut}" : string.Empty);
        }
        finally
        {
            NcmBusy = false;
            NcmProgressText = string.Empty;
        }
    }

    // ==================== 批量任务（一个文件 = 一个任务，多文件并发） ====================

    /// <summary>批量任务可选类型：索引 ↔ (模式, 标签, 源文件扩展名)。</summary>
    private static readonly (TransformMode Mode, string Label, string[] Exts)[] BatchKinds =
    {
        (TransformMode.DocxToPdf, "Word→PDF", new[] { ".docx" }),
        (TransformMode.PdfToDocx, "PDF→Word", new[] { ".pdf" }),
        (TransformMode.VideoToMp4, "视频→MP4", new[] { ".mp4", ".mkv", ".avi", ".mov", ".flv", ".wmv", ".webm", ".m4v", ".ts", ".m2ts" }),
        (TransformMode.MediaConvert, "音视频互转", new[] { ".mp3", ".flac", ".wav", ".mkv", ".mp4", ".m4a", ".aac", ".ogg", ".opus", ".avi", ".mov", ".webm" }),
        (TransformMode.EpubToPdf, "EPUB→PDF", new[] { ".epub" }),
    };

    /// <summary>音视频互转的目标格式（与 ComboBox 项顺序一致）。</summary>
    private static readonly string[] MediaTargetExts = { ".mp3", ".flac", ".wav", ".mkv", ".mp4" };

    /// <summary>WebView2 打印为 PDF 必须串行（多任务时用此锁排队）。</summary>
    private static readonly SemaphoreSlim PrintLock = new(1, 1);

    public ObservableCollection<ConvertTask> Tasks { get; } = new();

    [ObservableProperty] private int _taskKindIndex;
    [ObservableProperty] private int _taskTargetFormatIndex;
    [ObservableProperty] private string _taskStatus = "选择任务类型后「添加文件…」（可多选），每个文件生成一个任务，点击「开始全部」并发执行。";
    [ObservableProperty] private bool _tasksBusy;

    private bool CanRunTasks => !TasksBusy;

    partial void OnTasksBusyChanged(bool value) => RunTasksCommand.NotifyCanExecuteChanged();

    /// <summary>把 UI 更新调度回 UI 线程（批量任务在后台线程运行）。</summary>
    private void Dispatch(Action action)
    {
        var d = _dispatcher;
        if (d is null || d.HasThreadAccess) action();
        else d.TryEnqueue(() => action());
    }

    [RelayCommand]
    private async Task AddBatchFiles()
    {
        try
        {
            var kind = BatchKinds[Math.Clamp(TaskKindIndex, 0, BatchKinds.Length - 1)];
            var files = await PickFilesAsync(kind.Exts);
            if (files.Count == 0) return;

            var targetExt = kind.Mode switch
            {
                TransformMode.DocxToPdf => ".pdf",
                TransformMode.PdfToDocx => ".docx",
                TransformMode.VideoToMp4 => ".mp4",
                TransformMode.EpubToPdf => ".pdf",
                TransformMode.MediaConvert => MediaTargetExts[Math.Clamp(TaskTargetFormatIndex, 0, MediaTargetExts.Length - 1)],
                _ => ".out",
            };

            var added = 0;
            var skipped = 0;
            foreach (var f in files)
            {
                if (kind.Mode == TransformMode.MediaConvert &&
                    string.Equals(Path.GetExtension(f), targetExt, StringComparison.OrdinalIgnoreCase))
                {
                    skipped++; // 音视频互转：目标格式不能与源相同
                    continue;
                }
                Tasks.Add(new ConvertTask(f, Path.ChangeExtension(f, targetExt), kind.Mode, kind.Label));
                added++;
            }
            TaskStatus = $"已添加 {added} 个任务（列表共 {Tasks.Count} 个）" +
                         (skipped > 0 ? $"，跳过 {skipped} 个（目标格式与源相同）" : "") + "。点击「开始全部」并发执行。";
        }
        catch (Exception ex) { _logger.Error(ex, "添加批量任务失败"); TaskStatus = $"添加失败：{ex.Message}"; }
    }

    [RelayCommand]
    private void ClearTasks()
    {
        if (TasksBusy) { TaskStatus = "任务执行中，无法清空。"; return; }
        Tasks.Clear();
        TaskStatus = "任务列表已清空。";
    }

    [RelayCommand(CanExecute = nameof(CanRunTasks))]
    private async Task RunTasks()
    {
        var pending = Tasks.Where(t => t.State is ConvertTaskState.Queued or ConvertTaskState.Failed).ToList();
        if (pending.Count == 0) { TaskStatus = "没有待执行的任务（可先「添加文件…」）。"; return; }

        _dispatcher ??= Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        TasksBusy = true;
        var total = pending.Count;
        var parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        TaskStatus = $"开始执行 {total} 个任务（并发 {parallelism}）…";

        using var sem = new SemaphoreSlim(parallelism);
        int finished = 0;
        try
        {
            var runners = pending.Select(t => Task.Run(async () =>
            {
                await sem.WaitAsync();
                try { await RunOneTaskAsync(t); }
                finally
                {
                    sem.Release();
                    var c = System.Threading.Interlocked.Increment(ref finished);
                    Dispatch(() => TaskStatus = BuildTaskSummary(c, total));
                }
            })).ToList();

            await Task.WhenAll(runners);
            TaskStatus = BuildTaskSummary(total, total);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "批量任务执行异常");
            TaskStatus = $"批量任务执行异常：{ex.Message}";
        }
        finally { TasksBusy = false; }
    }

    private string BuildTaskSummary(int finished, int total)
    {
        var ok = Tasks.Count(x => x.State == ConvertTaskState.Done);
        var fail = Tasks.Count(x => x.State == ConvertTaskState.Failed);
        return finished >= total
            ? $"全部完成：成功 {ok}，失败 {fail}（共 {total} 个）。"
            : $"进度 {finished}/{total}（成功 {ok}，失败 {fail}）…";
    }

    /// <summary>执行单个任务：按模式调用对应管线，并实时更新该任务的进度/状态。</summary>
    private async Task RunOneTaskAsync(ConvertTask t)
    {
        void SetState(ConvertTaskState s, double p, string m) => Dispatch(() => { t.State = s; t.Progress = p; t.Message = m; });
        void SetProgress(double p) => Dispatch(() => t.Progress = p);
        var progress = new Progress<double>(SetProgress);

        try
        {
            SetState(ConvertTaskState.Running, 0.02, "开始…");
            string? note = null; // 本次实际走的还原路径（PDF→Word 用于完成提示）
            switch (t.Mode)
            {
                case TransformMode.DocxToPdf:
                    // WebView2 打印为独占资源：串行排队
                    await PrintLock.WaitAsync();
                    try
                    {
                        await DocxToPdfAsync(t.InputPath, t.OutputPath,
                            (p, m) => Dispatch(() => { t.Progress = p; t.Message = m; }));
                    }
                    finally { PrintLock.Release(); }
                    break;

                case TransformMode.PdfToDocx:
                {
                    var strategy = await ConvertPdfToDocxAsync(t.InputPath, t.OutputPath,
                        (p, m) => Dispatch(() => { t.Progress = p; t.Message = m; }));
                    note = strategy;
                    break;
                }

                case TransformMode.EpubToPdf:
                    // WebView2 打印为独占资源：与 Word→PDF 共用串行锁
                    await PrintLock.WaitAsync();
                    try
                    {
                        await EpubToPdfAsync(t.InputPath, t.OutputPath,
                            (p, m) => Dispatch(() => { t.Progress = p; t.Message = m; }));
                    }
                    finally { PrintLock.Release(); }
                    break;

                case TransformMode.VideoToMp4:
                    SetProgress(0);
                    Dispatch(() => t.Message = "FFmpeg 转码 MP4…");
                    await _transform.ConvertToMp4Async(t.InputPath, t.OutputPath, progress);
                    break;

                case TransformMode.MediaConvert:
                    if (string.Equals(Path.GetExtension(t.InputPath), Path.GetExtension(t.OutputPath), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("目标格式与源格式相同。");
                    SetProgress(0);
                    Dispatch(() => t.Message = $"FFmpeg 转换（{Path.GetExtension(t.OutputPath).TrimStart('.').ToUpperInvariant()}）…");
                    await _transform.ConvertMediaAsync(t.InputPath, t.OutputPath, progress);
                    break;

                default:
                    throw new NotSupportedException($"批量任务不支持该类型：{t.Mode}");
            }

            SetState(ConvertTaskState.Done, 1, note is null
                ? $"完成 → {Path.GetFileName(t.OutputPath)}"
                : $"完成 → {Path.GetFileName(t.OutputPath)}（{note}）");
            Dispatch(() => RecentOutputs.Insert(0, t.OutputPath));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "批量任务失败：{File}", t.InputPath);
            SetState(ConvertTaskState.Failed, t.Progress, $"失败：{ex.Message}");
        }
    }

    // ==================== 公共工具 ====================

    private static FileOpenPicker MakeOpenPicker(params string[] extensions)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        foreach (var e in extensions) picker.FileTypeFilter.Add(e);
        return picker;
    }

    private static async Task<IReadOnlyList<string>> PickFilesAsync(params string[] extensions)
    {
        var picked = await MakeOpenPicker(extensions).PickMultipleFilesAsync();
        return picked.Select(f => f.Path).ToList();
    }

    private static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss");

    private static string SanitizeFileName(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch);
        }
        return sb.ToString().Trim();
    }

    private static string UniqueOutputPath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? ".";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
