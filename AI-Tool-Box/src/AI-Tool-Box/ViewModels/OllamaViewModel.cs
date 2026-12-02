using AI_Tool_Box.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using System.Collections.ObjectModel;
using System.Text;
using Windows.Storage.Pickers;

namespace AI_Tool_Box.ViewModels;

/// <summary>推理设备下拉项：Key 持久化为 auto/CUDA0/CPU，Label 供界面显示。</summary>
public sealed record DeviceOption(string Key, string Label)
{
    /// <summary>ComboBox 直接显示 Label。</summary>
    public override string ToString() => Label;
}

/// <summary>本地 AI 推理页 VM：设备/模型目录 → 上下文长度 → 预热/释放模型 → 模型列表 → 性能监测。</summary>
public partial class OllamaViewModel : ObservableObject
{
    /// <summary>上下文长度可选档位（token）。</summary>
    private static readonly int[] ContextSteps = [1024, 2048, 4096, 8192, 16384];

    private readonly ILogger _logger;
    private readonly IOllamaRuntimeService _runtime;
    private readonly IOllamaService _ollama;
    private readonly IAppSettingsService _settings;
    private readonly StringBuilder _log = new();
    private bool _suppressDevicePersist;

    [ObservableProperty] private string _modelRoot = LocalModelCatalog.ModelsRoot;
    [ObservableProperty] private string _status = "本地 llama.cpp：无需 Ollama 服务，按需加载模型目录中的 GGUF。";
    [ObservableProperty] private bool _serverRunning;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _logText = string.Empty;
    [ObservableProperty] private string _metricsSummary = "暂无推理记录：运行一次对话或自动答题后会自动记录。";
    [ObservableProperty] private string _recommendationText = string.Empty;
    [ObservableProperty] private DeviceOption? _selectedDeviceOption;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedModelHint))]
    private LocalModelInfo? _selectedModel;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecommendedContextText))]
    private int _recommendedContextSize;

    /// <summary>推理设备下拉选项（自动 / CUDA0… / CPU）。</summary>
    public ObservableCollection<DeviceOption> DeviceOptions { get; } = new();

    /// <summary>已安装模型列表（附带兼容性标记）。</summary>
    public ObservableCollection<LocalModelInfo> Models { get; } = new();

    /// <summary>当前选中模型不可用时的提示文字；可用或未选中时为空。</summary>
    public string SelectedModelHint =>
        SelectedModel is { Compatible: false } model ? $"该模型不可用：{model.Reason}" : string.Empty;

    /// <summary>最近 N 次推理的性能记录（旧 → 新）。</summary>
    public ObservableCollection<LocalInferenceMetric> Metrics { get; } = new();

    /// <summary>构造：注入运行时管理、模型服务、设置服务与日志。</summary>
    public OllamaViewModel(ILogger logger, IOllamaRuntimeService runtime, IOllamaService ollama,
        IAppSettingsService settings)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _ollama = ollama ?? throw new ArgumentNullException(nameof(ollama));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        BuildDeviceOptions();
    }

    /// <summary>完整 llama.cpp server 路径，允许用户显式选择任意磁盘的运行时。</summary>
    public string RuntimePath
    {
        get => _settings.LlamaServerPath;
        set { _settings.LlamaServerPath = value; OnPropertyChanged(); }
    }

    /// <summary>上下文长度下拉的选中索引（映射到 1024/2048/4096/8192/16384）。</summary>
    public int SelectedContextIndex
    {
        get
        {
            var idx = Array.FindIndex(ContextSteps, s => s >= _settings.LocalContextSize);
            return idx < 0 ? ContextSteps.Length - 1 : idx;
        }
        set
        {
            if (value < 0 || value >= ContextSteps.Length) return;
            _settings.LocalContextSize = ContextSteps[value];
            OnPropertyChanged();
            OnPropertyChanged(nameof(ContextSizeText));
            AppendLog($"上下文长度已设为 {ContextSteps[value]}（下一次推理生效，无需重启）");
            RefreshMetrics();
        }
    }

    /// <summary>当前实际生效的上下文长度文本。</summary>
    public string ContextSizeText => $"当前生效：{_ollama.ContextSize} token";

    /// <summary>推荐值文本（随性能记录动态更新）。</summary>
    public string RecommendedContextText => $"推荐值：{RecommendedContextSize} token";

    /// <summary>状态区展示的推理设备（含“需重启生效”提示）。</summary>
    public string DeviceStatusText => _runtime is LlamaCppService { IsServeProcessRunning: true } cpp
        ? cpp.DeviceSummary : InferenceDevices.Describe(SelectedDeviceOption?.Key ?? _settings.InferenceDevice);

    /// <summary>设置卡片的设备说明。</summary>
    public string DeviceHint =>
        "选择独立显卡后，下次加载模型时会通过 CUDA_VISIBLE_DEVICES 固定到该卡；CUDA 12 运行时不完整时自动回退 CPU。";

    private bool CanRun => !IsBusy;

    /// <summary>追加一行日志。</summary>
    private void AppendLog(string line)
    {
        _log.AppendLine($"[{DateTime.Now:HH:mm:ss}] {line}");
        LogText = _log.ToString();
    }

    /// <summary>页面上屏时自动检测一次。</summary>
    public async Task InitializeAsync()
    {
        try
        {
            await InferenceDevices.RefreshAsync();
            BuildDeviceOptions();
            await RefreshStatusAsync();
            RefreshMetrics();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "本地 AI 推理页面初始化失败");
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RefreshStatusAsync()
    {
        IsBusy = true;
        try
        {
            ModelRoot = LocalModelCatalog.ModelsRoot;
            ServerRunning = _runtime.IsServeProcessRunning;
            var selectedName = SelectedModel?.Name;
            var models = await _ollama.ListModelInfosAsync();
            Models.Clear();
            foreach (var m in models) Models.Add(m);
            SelectedModel = Models.FirstOrDefault(m => m.Name == selectedName) ?? Models.FirstOrDefault(m => m.Compatible);

            var unsupported = models.Count(m => !m.Compatible);
            Status = models.Count == 0
                ? $"未找到可用 GGUF：请把 *.gguf 放到模型目录（当前：{ModelRoot}，含子目录），或放入应用 Assets\\models。"
                : unsupported == 0
                    ? $"已发现 {models.Count} 个主模型；{(ServerRunning ? "运行时已加载模型。" : "文件检查通过，点击预热验证实际兼容性。")}"
                    : $"已发现 {models.Count} 个模型，其中 {unsupported} 个当前后端不支持（列表中标灰）；" +
                      $"可用模型 {(ServerRunning ? "权重已预热。" : "首次推理时会自动加载权重。")}";
            AppendLog($"检测完成：模型目录={ModelRoot}，模型={models.Count} 个（不受支持 {unsupported} 个），" +
                      $"推理设备={DeviceStatusText}，权重={(ServerRunning ? "已加载" : "未加载")}");
            foreach (var bad in models.Where(m => !m.Compatible))
            {
                AppendLog($"模型 {bad.Name}：{bad.Reason}");
            }
            RefreshMetrics();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "检测本地推理状态失败");
            Status = $"检测失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>重新枚举 nvidia-smi（用户插拔 eGPU / 更新驱动后可刷新）。</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RefreshDevicesAsync()
    {
        IsBusy = true;
        try
        {
            var gpus = await InferenceDevices.RefreshAsync();
            BuildDeviceOptions();
            AppendLog(gpus.Count == 0
                ? "未检测到 NVIDIA 显卡（nvidia-smi 不可用）：仅保留「自动」与「CPU」。"
                : $"检测到 {gpus.Count} 块 NVIDIA 显卡：{string.Join("、", gpus.Select(g => $"CUDA{g.Index} {g.DisplayName}"))}");
            OnPropertyChanged(nameof(DeviceStatusText));
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "刷新推理设备失败");
            AppendLog($"刷新设备失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>选择模型目录（任意磁盘），切换后释放旧权重并按新目录重扫。</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task BrowseModelDirectoryAsync()
    {
        try
        {
            AppendLog("打开模型目录选择器…");
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null)
            {
                AppendLog("已取消模型目录选择。");
                return;
            }

            ApplyModelDirectory(folder.Path);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "选择模型目录失败");
            Status = $"选择模型目录失败：{ex.Message}（可直接在上方输入框粘贴路径后点「应用」）";
            AppendLog(Status);
        }
    }

    /// <summary>应用输入框里的模型目录（支持粘贴、环境变量、带引号的路径）。</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private void ApplyModelDirectoryFromInput() => ApplyModelDirectoryText(ModelRoot);

    /// <summary>输入框失焦/回车时触发（x:Bind 默认 LostFocus 更新）。</summary>
    partial void OnModelRootChanged(string value) => ApplyModelDirectoryText(value);

    /// <summary>校验并应用用户输入的路径；无效时回退到当前生效目录。</summary>
    private void ApplyModelDirectoryText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;

        var raw = value.Trim().Trim('"');
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(raw)));
        }
        catch (Exception ex)
        {
            Status = $"路径无效：{raw}";
            AppendLog($"{Status}（{ex.Message}）");
            ResetModelRootText();
            return;
        }

        if (!Directory.Exists(full))
        {
            Status = $"目录不存在：{full}";
            AppendLog(Status);
            ResetModelRootText();
            return;
        }

        var current = NormalizePath(_settings.ModelDirectory);
        if (string.Equals(full, current, StringComparison.OrdinalIgnoreCase)) return;

        ApplyModelDirectory(full);
    }

    private void ResetModelRootText()
    {
        var current = _settings.ModelDirectory;
        if (!string.Equals(ModelRoot, current, StringComparison.Ordinal)) ModelRoot = current;
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { return path; }
    }

    private void ApplyModelDirectory(string path)
    {
        path = NormalizePath(path);
        if (string.Equals(path, NormalizePath(_settings.ModelDirectory), StringComparison.OrdinalIgnoreCase))
        {
            AppendLog($"模型目录未变化：{path}");
            return;
        }

        var hadWeights = _runtime.IsServeProcessRunning;
        _settings.ModelDirectory = path;      // 同时同步 LocalModelCatalog 静态根目录
        ModelRoot = LocalModelCatalog.ModelsRoot;
        _runtime.StopServe();                 // 旧目录的权重不再适用
        ServerRunning = false;

        AppendLog($"模型目录已切换为 {ModelRoot}" + (hadWeights ? "（已释放旧目录权重）" : string.Empty) +
                  "；点「重新扫描」或下一次推理时按新目录加载。");
        Status = $"模型目录已切换：{ModelRoot}";
        RefreshModelsCommand.Execute(null);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task WarmupAsync()
    {
        IsBusy = true;
        Status = "正在预热加载模型（首次可能需要几秒）…";
        AppendLog("预热加载模型…");
        try
        {
            var ok = _runtime is LlamaCppService cpp
                ? await cpp.WarmupAsync(SelectedModel?.Name)
                : await _runtime.StartServeAsync();
            ServerRunning = _runtime.IsServeProcessRunning;
            Status = ok
                ? $"预热完成：{DeviceStatusText}。"
                : $"预热失败：{_runtime.LastStartFailure ?? "原因未知（详见日志）。"}";
            AppendLog(Status);
            OnPropertyChanged(nameof(DeviceStatusText));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "预热模型失败");
            Status = $"预热异常：{ex.Message}";
            AppendLog(Status);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void ReleaseModel()
    {
        IsBusy = true;
        try
        {
            _runtime.StopServe();
            ServerRunning = _runtime.IsServeProcessRunning;
            Status = "已释放模型缓存（下一次推理会重新加载）。";
            AppendLog(Status);
        }
        catch (Exception ex)
        {
            Status = $"释放失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RefreshModelsAsync()
    {
        IsBusy = true;
        try
        {
            var selectedName = SelectedModel?.Name;
            var models = await _ollama.ListModelInfosAsync();
            Models.Clear();
            foreach (var m in models) Models.Add(m);
            SelectedModel = Models.FirstOrDefault(m => m.Name == selectedName) ?? Models.FirstOrDefault(m => m.Compatible);
            var unsupported = models.Count(m => !m.Compatible);
            AppendLog($"已重新扫描模型目录：{Models.Count} 个 GGUF（其中 {unsupported} 个不受支持，{LocalModelCatalog.ModelsRoot}）");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>刷新性能表并重新计算推荐上下文长度。</summary>
    [RelayCommand]
    public void RefreshMetrics()
    {
        Metrics.Clear();
        foreach (var m in _ollama.GetRecentMetrics()) Metrics.Add(m);

        var (recommended, reason) = _ollama.RecommendContextSize();
        RecommendedContextSize = recommended;
        RecommendationText = $"{reason} 当前值：{_ollama.ContextSize} token。";
        MetricsSummary = Metrics.Count == 0
            ? "暂无推理记录：运行一次对话或自动答题后会自动记录。"
            : $"最近 {Metrics.Count} 次：平均耗时 {Metrics.Average(m => m.ElapsedSeconds):F1}s，" +
              $"平均 {Metrics.Average(m => m.TokensPerSecond):F1} token/s，" +
              $"平均首字 {Metrics.Average(m => m.FirstChunkMs):F0}ms。";
        ApplyRecommendedContextCommand.NotifyCanExecuteChanged();
    }

    /// <summary>一键应用推荐上下文长度。</summary>
    [RelayCommand(CanExecute = nameof(CanApplyRecommendation))]
    private void ApplyRecommendedContext()
    {
        if (RecommendedContextSize <= 0) return;
        _settings.LocalContextSize = RecommendedContextSize;
        OnPropertyChanged(nameof(SelectedContextIndex));
        OnPropertyChanged(nameof(ContextSizeText));
        AppendLog($"已应用推荐上下文长度：{RecommendedContextSize} token（下一次推理生效）");
        RefreshMetrics();
    }

    private bool CanApplyRecommendation => RecommendedContextSize > 0;

    /// <summary>按 nvidia-smi 枚举结果重建设备下拉，并恢复已保存的选择。</summary>
    private void BuildDeviceOptions()
    {
        var preferred = _settings.InferenceDevice;
        _suppressDevicePersist = true;
        try
        {
            DeviceOptions.Clear();
            DeviceOptions.Add(new DeviceOption(InferenceDevices.Auto, "自动"));

            var gpus = InferenceDevices.Enumerate();
            foreach (var gpu in gpus)
            {
                var key = $"CUDA{gpu.Index}";
                DeviceOptions.Add(new DeviceOption(key, $"{key} · {gpu.DisplayName}"));
            }

            // 已保存但当前枚举不到的显卡（如驱动异常）：保留占位，避免选择被静默重置
            if (preferred.StartsWith("CUDA", StringComparison.OrdinalIgnoreCase)
                && !DeviceOptions.Any(o => string.Equals(o.Key, preferred, StringComparison.OrdinalIgnoreCase)))
            {
                DeviceOptions.Add(new DeviceOption(preferred, $"{preferred}（未检测到该显卡）"));
            }

            DeviceOptions.Add(new DeviceOption(InferenceDevices.Cpu, "CPU"));

            SelectedDeviceOption = DeviceOptions.FirstOrDefault(
                o => string.Equals(o.Key, preferred, StringComparison.OrdinalIgnoreCase)) ?? DeviceOptions[0];
        }
        finally
        {
            _suppressDevicePersist = false;
        }

        OnPropertyChanged(nameof(DeviceStatusText));
    }

    partial void OnSelectedDeviceOptionChanged(DeviceOption? value)
    {
        if (_suppressDevicePersist || value is null) return;
        if (string.Equals(_settings.InferenceDevice, value.Key, StringComparison.OrdinalIgnoreCase))
        {
            OnPropertyChanged(nameof(DeviceStatusText));
            return;
        }

        _settings.InferenceDevice = value.Key;
        var hint = "下一次加载模型生效，无需重启应用";
        AppendLog($"推理设备已设为 {value.Label}（{value.Key}）；{hint}");
        OnPropertyChanged(nameof(DeviceStatusText));
    }

    partial void OnIsBusyChanged(bool value)
    {
        RefreshStatusCommand.NotifyCanExecuteChanged();
        WarmupCommand.NotifyCanExecuteChanged();
        ReleaseModelCommand.NotifyCanExecuteChanged();
        RefreshModelsCommand.NotifyCanExecuteChanged();
        RefreshDevicesCommand.NotifyCanExecuteChanged();
        BrowseModelDirectoryCommand.NotifyCanExecuteChanged();
    }
}
