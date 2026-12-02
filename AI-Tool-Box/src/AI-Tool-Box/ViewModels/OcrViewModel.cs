using AI_Tool_Box.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueController = Microsoft.UI.Dispatching.DispatcherQueueController;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using Serilog;
using System.Collections.ObjectModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace AI_Tool_Box.ViewModels;

/// <summary>OCR 语言项包装（LiteParse2.0）：区分可用与缺失（目录固定 11 种常用语言：联合国 6 种工作语言 + 日/韩/德/葡/中文繁体）。</summary>
public sealed class OcrLanguageItem
{
    /// <summary>初始化 OCR 语言项。</summary>
    public OcrLanguageItem(string code, string displayName, bool isInstalled, string category)
    {
        Code = code ?? throw new ArgumentNullException(nameof(code));
        DisplayName = displayName ?? code;
        IsInstalled = isInstalled;
        Category = category ?? string.Empty;
    }

    /// <summary>Tesseract 兼容语言代码（LiteParse2.0 / lit.exe 使用，如 chi_sim / eng）。</summary>
    public string Code { get; }

    /// <summary>用户友好显示名。</summary>
    public string DisplayName { get; }

    /// <summary>该语言 traineddata 是否随 LiteParse2.0 引擎目录分发到本地。</summary>
    public bool IsInstalled { get; }

    /// <summary>分类："推荐 · 联合国工作语言"、"推荐 · 常用外语"、"本地已下载"。</summary>
    public string Category { get; }
}

/// <summary>带格式识别的代码语言配置：决定最小缩进单元；IndentWidth=0 表示普通文本模式（不按代码对齐）。</summary>
public sealed class OcrCodeStyle
{
    /// <summary>初始化代码语言配置。</summary>
    public OcrCodeStyle(string name, int indentWidth, bool useTabs)
    {
        Name = name;
        IndentWidth = indentWidth;
        UseTabs = useTabs;
    }

    /// <summary>显示名（含缩进单元说明）。</summary>
    public string Name { get; }

    /// <summary>最小缩进单元（空格数）；0 表示普通文本模式。</summary>
    public int IndentWidth { get; }

    /// <summary>是否用 Tab 表示一级缩进（Go）。</summary>
    public bool UseTabs { get; }
}

/// <summary>OCR 模型选项：本地内置 lit.exe（默认离线），或模型目录中扫描到的某个多模态模型（llama-mtmd-cli + 主模型 + mmproj）。</summary>
public sealed partial class OcrEngineOption : ObservableObject
{
    /// <summary>初始化引擎选项。</summary>
    public OcrEngineOption(string name, bool usesMtmd, bool isEnabled, string hint)
    {
        _name = name ?? throw new ArgumentNullException(nameof(name));
        UsesMtmd = usesMtmd;
        _isEnabled = isEnabled;
        _hint = hint ?? string.Empty;
    }

    /// <summary>显示名（多模态项会随扫描结果动态更新为实际模型名）。</summary>
    [ObservableProperty]
    private string _name;

    /// <summary>是否走 llama-mtmd-cli 多模态识别。</summary>
    public bool UsesMtmd { get; }

    /// <summary>多模态模型主文件路径（仅 UsesMtmd=true 的项有值）。</summary>
    public string? ModelPath { get; init; }

    /// <summary>mmproj 视觉投影文件路径（仅 UsesMtmd=true 的项有值）。</summary>
    public string? MmprojPath { get; init; }

    /// <summary>是否可选（多模态缺文件时禁用）。</summary>
    [ObservableProperty]
    private bool _isEnabled;

    /// <summary>ToolTip：可用说明或缺什么、该放到哪里。</summary>
    [ObservableProperty]
    private string _hint = string.Empty;
}

/// <summary>本地 OCR 视图模型（LiteParse2.0 / lit.exe 引擎，随应用分发、无需安装；语言数据完全离线）：
/// 图片 / PDF 上传 → 语言选择 → 识别 → 复制/注入网页。</summary>
public partial class OcrViewModel : ObservableObject
{
    private readonly ILogger _logger;
    private readonly ILiteParseOcrService _ocr;
    private readonly IWebShellService _webShell;
    private readonly ILocalAiTextProcessor? _localAi;
    private readonly IMtmdOcrService? _mtmd;
    private readonly ILiteCliRunner? _liteCli;
    private readonly IAppSettingsService? _settings;
    private readonly DispatcherQueue _dispatcher;
    private StorageFile? _sourceFile = null;

    [ObservableProperty]
    private IReadOnlyList<OcrLanguageItem> _availableLanguages = Array.Empty<OcrLanguageItem>();

    [ObservableProperty]
    private OcrLanguageItem? _selectedLanguage;

    /// <summary>当前待识别文件路径（图片或 PDF）。</summary>
    [ObservableProperty]
    private string? _sourceFilePath;

    /// <summary>是否选择了 PDF（用于左侧标题与占位提示切换）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceTitle))]
    [NotifyPropertyChangedFor(nameof(PdfHintText))]
    private bool _isPdf;

    [ObservableProperty]
    private Microsoft.UI.Xaml.Media.ImageSource? _previewImage;

    [ObservableProperty]
    private string _resultText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyCanExecuteChangedFor(nameof(RecognizeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RecognizeFormattedCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyResultCommand))]
    [NotifyCanExecuteChangedFor(nameof(InjectToWebCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = "请先选择图片或 PDF，再选择识别语言。";

    // ===== 本地 AI 后处理（识别结果纠错 / 断行合并） =====
    /// <summary>是否对识别结果做本地 AI 后处理（修正乱码/错误断行）。</summary>
    [ObservableProperty]
    private bool _localAiPostProcess;

    /// <summary>是否存在可用的纯文本模型（视觉/多模态模型不算）。</summary>
    [ObservableProperty]
    private bool _localAiAvailable;

    /// <summary>用户选定的本地 AI 模型名。</summary>
    [ObservableProperty]
    private string? _selectedLocalAiModel;

    /// <summary>可选纯文本模型列表（已排除视觉模型）。</summary>
    public ObservableCollection<string> LocalAiModels { get; } = new();

    /// <summary>本地 AI 后处理复选框的提示文字（无纯文本模型时说明原因）。</summary>
    public string LocalAiToolTip => LocalAiAvailable
        ? "识别完成后用本地纯文本模型修正 OCR 乱码/错误断行/粘连字符（需逐块推理，速度较慢）。"
        : "本地 AI 后处理需要一个纯文本 GGUF 模型（如 Qwen2.5-1.5B-Instruct）；视觉/多模态模型不能用于此";

    // ===== OCR 模型选择（唯一下拉：内置 lit.exe + 扫描到的多模态模型） =====
    /// <summary>唯一 OCR 模型下拉：索引 0 固定为本地内置 lit.exe，其后为扫描到的多模态模型（选中即写入并持久化路径）。</summary>
    public ObservableCollection<OcrEngineOption> EngineOptions { get; } = new()
    {
        new OcrEngineOption("本地内置（lit.exe）", false, true, "LiteParse2.0 / lit.exe：随应用分发，速度较快，适合文本层清晰或普通扫描件。"),
    };

    [ObservableProperty]
    private OcrEngineOption? _selectedEngine;

    /// <summary>重建下拉期间抑制选中项联动（避免自动写入路径 / 递归探测）。</summary>
    private bool _syncingEngines;

    /// <summary>当前是否选择多模态模型。</summary>
    public bool UseMtmdEngine => SelectedEngine?.UsesMtmd == true;

    /// <summary>多模态引擎是否可用（缺文件时禁用选项并提示）。</summary>
    [ObservableProperty]
    private bool _mtmdAvailable;

    /// <summary>多模态可用性说明（含期望路径），显示于设置区域。</summary>
    [ObservableProperty]
    private string _mtmdAvailabilityText = "正在检测本地多模态 OCR…";

    /// <summary>OCR 模型下拉框的提示文字（不可用时说明缺什么）。</summary>
    public string MtmdToolTip => MtmdAvailabilityText;

    // ===== 多模态路径设置（持久化到 app_settings.json） =====
    [ObservableProperty]
    private string _mtmdCliPath = string.Empty;
    [ObservableProperty]
    private string _mtmdModelPath = string.Empty;
    [ObservableProperty]
    private string _mtmdMmprojPath = string.Empty;
    [ObservableProperty]
    private double _mtmdGpuLayersValue = 99;

    // ===== 逐页进度（PDF 多模态识别） =====
    [ObservableProperty]
    private double _progressValue;
    [ObservableProperty]
    private string _progressText = string.Empty;
    [ObservableProperty]
    private bool _showProgress;

    /// <summary>是否已加载文件（图片或 PDF）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoFilePlaceholderVisibility))]
    [NotifyCanExecuteChangedFor(nameof(RecognizeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RecognizeFormattedCommand))]
    private bool _hasFile;

    /// <summary>是否不在忙状态（操作按钮启用条件）。</summary>
    public bool IsNotBusy => !IsBusy;

    /// <summary>左侧预览区标题（图片 → 图片预览；PDF → PDF 文件）。</summary>
    public string SourceTitle => IsPdf ? "PDF 文件" : "图片预览";

    /// <summary>选择 PDF 后在预览区的提示文本（PDF 无法直接渲染预览）。</summary>
    public string PdfHintText => IsPdf
        ? "已选择 PDF 文件，点击「开始识别」提取全文文字。\n（多页结果会保留「--- Page N ---」分页标记）"
        : string.Empty;

    /// <summary>无文件占位符显示状态（无文件=Visible，有文件=Collapsed）。</summary>
    public Microsoft.UI.Xaml.Visibility NoFilePlaceholderVisibility
        => HasFile ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>带格式识别的模式清单：普通文本 + 各代码语言（缩进单元不同）。</summary>
    public IReadOnlyList<OcrCodeStyle> CodeStyles { get; } = new[]
    {
        new OcrCodeStyle("普通文本 / 界面截图（按原样还原空格）", 0, false),
        new OcrCodeStyle("Python（缩进 4 空格）", 4, false),
        new OcrCodeStyle("JavaScript / TypeScript（缩进 2 空格）", 2, false),
        new OcrCodeStyle("Java / C / C++ / C#（缩进 4 空格）", 4, false),
        new OcrCodeStyle("Go（缩进 Tab）", 4, true),
        new OcrCodeStyle("Rust（缩进 4 空格）", 4, false),
        new OcrCodeStyle("HTML / CSS（缩进 2 空格）", 2, false),
        new OcrCodeStyle("SQL（缩进 4 空格）", 4, false),
        new OcrCodeStyle("JSON / YAML（缩进 2 空格）", 2, false),
    };

    [ObservableProperty]
    private OcrCodeStyle? _selectedCodeStyle;

    /// <summary>初始化 OcrViewModel。</summary>
    public OcrViewModel(ILogger logger, ILiteParseOcrService ocr, IWebShellService webShell,
        ILocalAiTextProcessor? localAi = null, IMtmdOcrService? mtmd = null,
        ILiteCliRunner? liteCli = null, IAppSettingsService? settings = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
        _webShell = webShell ?? throw new ArgumentNullException(nameof(webShell));
        _localAi = localAi;
        _mtmd = mtmd;
        _liteCli = liteCli;
        _settings = settings;
        _dispatcher = DispatcherQueue.GetForCurrentThread() ?? DispatcherQueueController.CreateOnDedicatedThread().DispatcherQueue;

        if (_settings is not null)
        {
            // 直接写字段，避免触发持久化/重复探测
            _mtmdCliPath = _settings.MtmdCliPath;
            _mtmdModelPath = _settings.MtmdModelPath;
            _mtmdMmprojPath = _settings.MtmdMmprojPath;
            _mtmdGpuLayersValue = _settings.MtmdGpuLayers;
        }

        SelectedCodeStyle = CodeStyles[0];
        SelectedEngine = EngineOptions[0];
        _ = LoadLanguagesAsync();
        _ = InitializeLocalAiAsync();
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
        try
        {
            await Task.Run(() => availability = _mtmd.Probe());
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "多模态 OCR 探测失败");
        }
        await _dispatcher.EnqueueOrRunAsync(() => ApplyMtmdAvailability(availability));
    }

    /// <summary>重新检测多模态引擎（丢弃缓存后重新扫描模型目录）。</summary>
    [RelayCommand]
    private Task RefreshMtmd()
    {
        _mtmd?.Invalidate();
        return RefreshMtmdAvailabilityAsync();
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

        MtmdAvailabilityText = availability is null
            ? "多模态 OCR 服务未注册（未注入 IMtmdOcrService）。"
            : MtmdAvailable
                ? $"可用：{availability.Message}"
                : $"不可用：{BuildMtmdHint(availability)}";

        OnPropertyChanged(nameof(MtmdToolTip));

        // 当前选中的多模态模型变为不可用 → 回退 lit.exe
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

    private static string BuildMtmdHint(MtmdAvailability? availability)
    {
        if (availability is null) return "多模态 OCR 服务未注册。";
        if (availability.Available) return availability.Message;

        var sb = new System.Text.StringBuilder(availability.Message);
        if (availability.ExpectedPaths.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("期望路径（按顺序查找）：");
            foreach (var p in availability.ExpectedPaths) sb.AppendLine("· " + p);
        }
        return sb.ToString();
    }

    partial void OnSelectedEngineChanged(OcrEngineOption? value)
    {
        OnPropertyChanged(nameof(UseMtmdEngine));
        if (_syncingEngines) return;
        if (value?.UsesMtmd != true || string.IsNullOrWhiteSpace(value.ModelPath)) return;

        // 选中多模态模型：写入并持久化 MtmdModelPath / MtmdMmprojPath，随后清缓存重探使 CLI 使用新模型
        if (!string.Equals(MtmdModelPath, value.ModelPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(MtmdMmprojPath, value.MmprojPath ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            MtmdModelPath = value.ModelPath!;
            MtmdMmprojPath = value.MmprojPath ?? string.Empty;
            _mtmd?.Invalidate();
            _ = RefreshMtmdAvailabilityAsync();
        }
    }

    // 路径变更即时持久化；探测由菜单中的「重新检测」或关闭菜单后统一执行（避免逐字符扫描模型目录）
    partial void OnMtmdCliPathChanged(string value)
    {
        if (_settings is not null) _settings.MtmdCliPath = value ?? string.Empty;
    }

    partial void OnMtmdModelPathChanged(string value)
    {
        if (_settings is not null) _settings.MtmdModelPath = value ?? string.Empty;
    }

    partial void OnMtmdMmprojPathChanged(string value)
    {
        if (_settings is not null) _settings.MtmdMmprojPath = value ?? string.Empty;
    }

    partial void OnMtmdGpuLayersValueChanged(double value)
    {
        if (_settings is null || double.IsNaN(value)) return;
        var n = (int)Math.Clamp(Math.Round(value), 0, 1024);
        if (_settings.MtmdGpuLayers != n) _settings.MtmdGpuLayers = n;
    }

    /// <summary>加载可选纯文本模型列表；视觉/多模态模型不会出现在列表中。</summary>
    private async Task InitializeLocalAiAsync()
    {
        if (_localAi is null) return;
        try
        {
            var models = await _localAi.ListTextModelsAsync();
            await _dispatcher.EnqueueOrRunAsync(() =>
            {
                LocalAiModels.Clear();
                foreach (var m in models) LocalAiModels.Add(m);
                LocalAiAvailable = models.Count > 0;
                SelectedLocalAiModel = models.Count > 0 ? models[0] : null;
                if (!LocalAiAvailable) LocalAiPostProcess = false;
            });
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "加载本地 AI 文本模型列表失败");
        }
    }

    partial void OnLocalAiAvailableChanged(bool value) => OnPropertyChanged(nameof(LocalAiToolTip));

    /// <summary>识别结果的可选本地 AI 后处理（失败/无模型时返回原文，不阻断识别流程）。</summary>
    private async Task<string> ApplyLocalAiAsync(string text)
    {
        if (!LocalAiPostProcess || !LocalAiAvailable || _localAi is null || string.IsNullOrWhiteSpace(text))
        {
            return text;
        }
        Status = $"正在本地 AI 后处理…（{SelectedLocalAiModel ?? "默认模型"}）";
        try
        {
            return await _localAi.PolishOcrTextAsync(text, SelectedLocalAiModel);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "本地 AI 后处理失败，返回原始识别结果");
            return text;
        }
    }

    partial void OnResultTextChanged(string value)
    {
        CopyResultCommand.NotifyCanExecuteChanged();
        InjectToWebCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedLanguageChanged(OcrLanguageItem? value)
    {
        RecognizeCommand.NotifyCanExecuteChanged();
        RecognizeFormattedCommand.NotifyCanExecuteChanged();
    }

    private bool CanRecognize() => !IsBusy && HasFile && SelectedLanguage is not null && SelectedLanguage.IsInstalled;
    private bool CanRecognizeFormatted() => CanRecognize();
    private bool CanCopyResult() => !IsBusy && !string.IsNullOrEmpty(ResultText);
    private bool CanInjectToWeb() => !IsBusy && !string.IsNullOrEmpty(ResultText);

    /// <summary>扫描 LiteParse2.0 引擎目录加载语言列表（语言数据随引擎离线分发，无需下载）。</summary>
    [RelayCommand]
    private async Task LoadLanguagesAsync()
    {
        try
        {
            var list = (await _ocr.GetLanguagesAsync())
                .Select(l => new OcrLanguageItem(l.Code, l.DisplayName, l.IsInstalled, l.Category))
                .ToList();

            var installedCount = list.Count(l => l.IsInstalled);
            await _dispatcher.EnqueueOrRunAsync(() =>
            {
                AvailableLanguages = list;
                if (SelectedLanguage is null || !list.Any(l => l.Code == SelectedLanguage.Code))
                {
                    SelectedLanguage = list.FirstOrDefault(l => l.IsInstalled && l.Code.StartsWith("chi_sim", StringComparison.OrdinalIgnoreCase))
                                    ?? list.FirstOrDefault(l => l.IsInstalled && l.Code.StartsWith("eng", StringComparison.OrdinalIgnoreCase))
                                    ?? list.FirstOrDefault(l => l.IsInstalled);
                }
                Status = $"已加载 {list.Count} 种推荐语言（可用 {installedCount} 种）。LiteParse2.0 引擎目录：{_ocr.EngineDirectory}。";
            });
            _logger.Information("LiteParse2.0 语言列表加载完成：共 {Total} / 可用 {Installed}", list.Count, installedCount);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "加载 LiteParse2.0 语言列表失败");
            Status = $"加载语言列表失败：{ex.Message}";
        }
    }

    /// <summary>设置待识别文件（图片或 PDF；由 Page 层 FileOpenPicker 调用）。</summary>
    public async Task SetSourceFileAsync(StorageFile file)
    {
        if (file is null)
        {
            return;
        }
        _sourceFile = file;
        SourceFilePath = file.Path;
        IsPdf = Path.GetExtension(file.Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        HasFile = true;

        // PDF 无法直接作为图片预览，只显示文件名与提示
        if (IsPdf)
        {
            PreviewImage = null;
            Status = "PDF 已加载，请选择语言后点击「开始识别」提取文字。";
            _logger.Information("OCR PDF 已加载：{Path}", file.Path);
            return;
        }

        try
        {
            // 预览图（BitmapImage 需要 UI 线程创建，这里通过 Dispatcher 保证）
            Microsoft.UI.Xaml.Media.ImageSource? preview = null;
            await _dispatcher.EnqueueOrRunAsync(async () =>
            {
                var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                using var ras = await file.OpenAsync(FileAccessMode.Read);
                await bmp.SetSourceAsync(ras);
                preview = bmp;
            });
            PreviewImage = preview;

            Status = "图片已加载，请选择语言后点击“开始识别”。";
            _logger.Information("OCR 图片已加载：{Path}", file.Path);
        }
        catch (Exception ex)
        {
            HasFile = false;
            PreviewImage = null;
            _logger.Error(ex, "加载图片失败：{Path}", file.Path);
            Status = $"加载图片失败：{ex.Message}";
        }
    }

    /// <summary>执行 OCR / PDF 文本提取（LiteParse2.0 / lit.exe 在后台进程运行）。</summary>
    [RelayCommand(CanExecute = nameof(CanRecognize))]
    private async Task RecognizeAsync()
    {
        if (_sourceFile is null || SelectedLanguage is null)
        {
            return;
        }

        var useMtmd = UseMtmdEngine && _mtmd is not null;
        IsBusy = true;
        ResultText = string.Empty;
        Status = useMtmd
            ? (IsPdf ? "本地多模态 OCR：准备渲染 PDF 页面…" : "本地多模态 OCR 识别中…")
            : IsPdf
                ? $"PDF 解析中…（{SelectedLanguage.DisplayName}）"
                : $"识别中…（{SelectedLanguage.DisplayName}）";
        try
        {
            var text = useMtmd
                ? await RecognizeWithMtmdAsync(_sourceFile.Path, IsPdf)
                : await _ocr.RecognizeAsync(_sourceFile.Path, SelectedLanguage.Code);
            text = await ApplyLocalAiAsync(text);
            ResultText = text;
            Status = string.IsNullOrEmpty(ResultText)
                ? (IsPdf ? "PDF 解析完成，但未提取到任何文字。" : "识别完成，但未提取到任何文字。")
                : IsPdf
                    ? $"PDF 文字提取完成，共 {ResultText.Length} 字符（多页已拼接，保留分页标记；引擎：{(useMtmd ? "本地多模态" : "lit.exe")}）。"
                    : $"识别完成，共 {ResultText.Length} 字符（引擎：{(useMtmd ? "本地多模态" : "lit.exe")}）。可复制或直接注入网页焦点输入框。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "OCR 识别失败");
            Status = $"识别失败：{ex.Message}";
        }
        finally
        {
            ShowProgress = false;
            IsBusy = false;
        }
    }

    /// <summary>本地多模态识别：图片直接识别；PDF 先用 lit.exe 以 300 DPI 渲染各页为 PNG，再逐页识别并按页拼接。
    /// 运行期失败（如显存不足、模型损坏）自动回退 lit.exe。</summary>
    private async Task<string> RecognizeWithMtmdAsync(string sourcePath, bool isPdf)
    {
        if (_mtmd is null)
        {
            return await _ocr.RecognizeAsync(sourcePath, SelectedLanguage?.Code ?? "chi_sim");
        }

        try
        {
            if (!isPdf)
            {
                ProgressValue = 0.5;
                return await _mtmd.RecognizeAsync(sourcePath);
            }

            if (_liteCli is null)
            {
                throw new InvalidOperationException("lit.exe 渲染服务未就绪，无法把 PDF 转成页面图片。");
            }

            var tempDir = Path.Combine(Path.GetTempPath(), $"atb-mtmd-{Guid.NewGuid():N}");
            try
            {
                ShowProgress = true;
                ProgressValue = 0;
                ProgressText = "渲染 PDF 页面…";
                Status = "本地多模态 OCR：正在把 PDF 渲染为页面图片（300 DPI）…";
                var pngs = await _liteCli.ScreenshotAsync(sourcePath, dpi: 300, outputDir: tempDir);
                if (pngs.Count == 0)
                {
                    throw new InvalidOperationException("PDF 未渲染出任何页面图片。");
                }

                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < pngs.Count; i++)
                {
                    ProgressValue = (double)i / pngs.Count;
                    ProgressText = $"{i + 1}/{pngs.Count} 页";
                    Status = $"本地多模态 OCR 识别中…（第 {i + 1}/{pngs.Count} 页）";
                    var pageText = await _mtmd.RecognizeAsync(pngs[i]);
                    if (sb.Length > 0) sb.AppendLine();
                    sb.AppendLine($"--- 第 {i + 1} 页 ---");
                    sb.AppendLine(pageText.TrimEnd());
                }
                ProgressValue = 1;
                return sb.ToString();
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); }
                catch { /* 临时目录清理失败可忽略 */ }
                ShowProgress = false;
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "本地多模态 OCR 未成功，回退 lit.exe");
            Status = $"本地多模态 OCR 未成功（{ex.Message}），已回退 lit.exe 重试…";
            return await _ocr.RecognizeAsync(sourcePath, SelectedLanguage?.Code ?? "chi_sim");
        }
    }

    /// <summary>识别 PDF 当前预览页：先把该页渲染为图片文件（由 View 层完成），再走既有图片 OCR 流程。</summary>
    /// <param name="pageImagePath">当前页渲染得到的临时图片路径。</param>
    /// <param name="pageNumber">页码（1 起，用于状态提示）。</param>
    /// <param name="pageCount">总页数。</param>
    public async Task RecognizePageImageAsync(string pageImagePath, int pageNumber, int pageCount)
    {
        if (SelectedLanguage is null)
        {
            Status = "请先选择识别语言。";
            return;
        }

        var useMtmd = UseMtmdEngine && _mtmd is not null;
        IsBusy = true;
        ResultText = string.Empty;
        Status = useMtmd
            ? $"本地多模态识别第 {pageNumber} / {pageCount} 页中…"
            : $"识别第 {pageNumber} / {pageCount} 页中…（{SelectedLanguage.DisplayName}）";
        try
        {
            var text = useMtmd
                ? await RecognizeWithMtmdAsync(pageImagePath, isPdf: false)
                : await _ocr.RecognizeAsync(pageImagePath, SelectedLanguage.Code);
            text = await ApplyLocalAiAsync(text);
            ResultText = text;
            Status = string.IsNullOrEmpty(text)
                ? $"第 {pageNumber} 页识别完成，但未提取到文字。"
                : $"第 {pageNumber} 页识别完成，共 {text.Length} 字符。";
            _logger.Information("PDF 第 {Page}/{Total} 页识别完成：{Len} 字符", pageNumber, pageCount, text.Length);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "识别 PDF 第 {Page} 页失败", pageNumber);
            Status = $"识别第 {pageNumber} 页失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>带格式识别：按字符坐标还原空格与缩进（代码模式按所选语言的最小缩进单元对齐）。</summary>
    [RelayCommand(CanExecute = nameof(CanRecognizeFormatted))]
    private async Task RecognizeFormattedAsync()
    {
        if (_sourceFile is null || SelectedLanguage is null)
        {
            return;
        }

        var style = SelectedCodeStyle;
        var codeMode = style is { IndentWidth: > 0 };
        IsBusy = true;
        ResultText = string.Empty;
        Status = codeMode
            ? $"代码识别中…（{SelectedLanguage.DisplayName} · {style!.Name}）"
            : $"带格式识别中…（{SelectedLanguage.DisplayName} · 普通文本模式）";
        try
        {
            var text = await _ocr.RecognizeFormattedAsync(
                _sourceFile.Path,
                SelectedLanguage.Code,
                style?.IndentWidth ?? 0,
                style?.UseTabs ?? false);
            text = await ApplyLocalAiAsync(text);
            ResultText = text;
            Status = string.IsNullOrEmpty(ResultText)
                ? "带格式识别完成，但未提取到任何文字。"
                : $"带格式识别完成，共 {ResultText.Length} 字符（{(codeMode ? style!.Name : "普通文本模式")}）。";
            _logger.Information("带格式识别完成：{Mode}，{Len} 字符", codeMode ? style!.Name : "普通文本", ResultText.Length);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "带格式识别失败");
            Status = $"带格式识别失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>复制识别结果到剪贴板。</summary>
    [RelayCommand(CanExecute = nameof(CanCopyResult))]
    private void CopyResult()
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText(ResultText);
            Clipboard.SetContent(dp);
            Clipboard.Flush();
            Status = "识别结果已复制到剪贴板。";
            _logger.Information("OCR 结果已复制到剪贴板：{Len} 字符", ResultText.Length);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "复制到剪贴板失败");
            Status = $"复制失败：{ex.Message}";
        }
    }

    /// <summary>注入识别结果到当前网页焦点输入框。</summary>
    [RelayCommand(CanExecute = nameof(CanInjectToWeb))]
    private async Task InjectToWebAsync()
    {
        if (!_webShell.IsAvailable)
        {
            Status = "无可用网页：请先在侧栏“网址导航”打开网页，并在网页上点击激活输入框后再点此按钮。";
            return;
        }
        IsBusy = true;
        try
        {
            var ok = await _webShell.InjectToActiveElementAsync(ResultText);
            Status = ok
                ? "识别结果已注入到当前网页焦点输入框。"
                : "注入失败：当前网页焦点元素不支持写入，请先点击网页输入框激活后再试。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "注入网页失败");
            Status = $"注入失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>DispatcherQueue 扩展：如果当前线程就是 Dispatcher 线程则直接执行，否则 Enqueue。</summary>
internal static class DispatcherQueueExtensions
{
    internal static Task EnqueueOrRunAsync(this DispatcherQueue dispatcher, Action action)
    {
        if (dispatcher.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            try
            {
                action();
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("DispatcherQueue 已关闭，无法调度到 UI 线程。"));
        }
        return tcs.Task;
    }

    internal static Task EnqueueOrRunAsync(this DispatcherQueue dispatcher, Func<Task> func)
    {
        if (dispatcher.HasThreadAccess)
        {
            return func();
        }
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, async () =>
        {
            try
            {
                await func();
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("DispatcherQueue 已关闭，无法调度到 UI 线程。"));
        }
        return tcs.Task;
    }
}
