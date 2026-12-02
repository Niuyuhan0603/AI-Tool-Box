using System.Collections.ObjectModel;
using AI_Tool_Box.Models;
using AI_Tool_Box.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Serilog;

namespace AI_Tool_Box.ViewModels;

/// <summary>
/// 全应用复用的 AI 厂商/模型选择器：各功能页绑定同一单例，选中项与上次使用记录持久化到
/// ai_assist_settings.json（SelectedProfileId + 档案 DefaultModel）。
/// </summary>
public sealed partial class AiModelPickerViewModel : ObservableObject
{
    private readonly ILogger _logger;
    private readonly IAiAssistSettingsService _settings;
    private readonly IOllamaService _local;
    private readonly DispatcherQueue? _dispatcher;

    /// <summary>同步选中项时避免重复持久化/递归刷新。</summary>
    private bool _syncing;

    /// <summary>可选提供商档案（与设置页共用同一份设置对象）。</summary>
    public ObservableCollection<AiAssistProfile> Profiles { get; } = new();

    /// <summary>当前提供商可选的模型候选。</summary>
    public ObservableCollection<string> Models { get; } = new();

    /// <summary>当前选中的提供商档案。</summary>
    [ObservableProperty] private AiAssistProfile? _selectedProfile;

    /// <summary>当前选中的模型标识（ComboBox 可编辑，允许手填）。</summary>
    [ObservableProperty] private string _selectedModel = string.Empty;

    /// <summary>当前提供商是否为本地推理（免鉴权）。</summary>
    [ObservableProperty] private bool _isLocal;

    /// <summary>选择器状态提示。</summary>
    [ObservableProperty] private string _statusText = "选择 AI 厂商与模型（默认沿用上次选择）。";

    /// <summary>实际使用的档案：未选时回退全局选中档案。</summary>
    public AiAssistProfile? EffectiveProfile =>
        SelectedProfile
        ?? Profiles.FirstOrDefault(p => p.Id == _settings.Settings.SelectedProfileId)
        ?? Profiles.FirstOrDefault();

    /// <summary>实际使用的模型：未选时回退档案默认模型。</summary>
    public string EffectiveModel =>
        string.IsNullOrWhiteSpace(SelectedModel)
            ? EffectiveProfile?.DefaultModel ?? string.Empty
            : SelectedModel.Trim();

    /// <summary>初始化：载入档案与上次选择，并刷新模型列表。</summary>
    public AiModelPickerViewModel(
        ILogger logger,
        IAiAssistSettingsService settings,
        IOllamaService local)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _local = local ?? throw new ArgumentNullException(nameof(local));
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        RefreshProfiles();
        var s = _settings.Settings;
        SelectedProfile = Profiles.FirstOrDefault(p => p.Id == s.SelectedProfileId) ?? Profiles.FirstOrDefault();
        if (SelectedProfile is null)
        {
            StatusText = "未配置 AI 提供商，请到「设置 → AI API 配置」添加。";
            return;
        }

        IsLocal = SelectedProfile.NoKeyRequired;
        _syncing = true;
        SelectedModel = string.IsNullOrWhiteSpace(SelectedProfile.DefaultModel)
            ? SelectedProfile.Models.FirstOrDefault() ?? string.Empty
            : SelectedProfile.DefaultModel;
        _syncing = false;
        StatusText = $"当前：{SelectedProfile.DisplayName} / {(string.IsNullOrWhiteSpace(SelectedModel) ? "未选择模型" : SelectedModel)}";
        RefreshModels();
    }

    /// <summary>设置页/侧栏增删或切换档案后调用：重载下拉并同步全局选中档案。</summary>
    public void RefreshProfiles()
    {
        Profiles.Clear();
        foreach (var p in _settings.Settings.Profiles) Profiles.Add(p);
        var target = Profiles.FirstOrDefault(p => p.Id == _settings.Settings.SelectedProfileId)
                     ?? Profiles.FirstOrDefault();
        if (target is not null && (SelectedProfile is null || SelectedProfile.Id != target.Id))
        {
            SelectedProfile = target;
        }
        else if (target is null)
        {
            SelectedProfile = null;
        }
        else if (!_syncing && !string.IsNullOrWhiteSpace(target.DefaultModel) &&
                 !string.Equals(SelectedModel, target.DefaultModel, StringComparison.Ordinal))
        {
            // 设置页/侧栏修改了当前档案的默认模型：同步到选择器
            _syncing = true;
            SelectedModel = target.DefaultModel;
            _syncing = false;
        }
    }

    partial void OnSelectedProfileChanged(AiAssistProfile? value)
    {
        if (_syncing) return;
        if (value is null)
        {
            IsLocal = false;
            Models.Clear();
            StatusText = "未选择 AI 提供商。";
            return;
        }

        IsLocal = value.NoKeyRequired;
        if (_settings.Settings.SelectedProfileId != value.Id)
        {
            _settings.Settings.SelectedProfileId = value.Id;
            _settings.Save();
        }

        _syncing = true;
        SelectedModel = string.IsNullOrWhiteSpace(value.DefaultModel)
            ? value.Models.FirstOrDefault() ?? string.Empty
            : value.DefaultModel;
        _syncing = false;

        StatusText = $"当前：{value.DisplayName} / {(string.IsNullOrWhiteSpace(SelectedModel) ? "未选择模型" : SelectedModel)}";
        RefreshModels();
    }

    partial void OnSelectedModelChanged(string value)
    {
        if (_syncing) return;
        var profile = SelectedProfile;
        if (profile is null) return;
        var model = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(model)) return;

        if (profile.DefaultModel != model)
        {
            profile.DefaultModel = model;
            _settings.Save();
        }
        StatusText = $"当前：{profile.DisplayName} / {model}";
    }

    /// <summary>手动刷新当前提供商的模型候选。</summary>
    [RelayCommand]
    public void RefreshModels() => _ = RefreshModelsAsync();

    private async Task RefreshModelsAsync()
    {
        var profile = SelectedProfile;
        if (profile is null) return;

        IReadOnlyList<string> models = profile.Models;
        try
        {
            if (profile.NoKeyRequired)
            {
                // 回环地址：直接枚举本机 GGUF（进程内推理）；远端免鉴权服务走 /api/tags
                models = OllamaService.IsLoopbackEndpoint(profile.BaseUrl)
                    ? await _local.ListModelsAsync()
                    : await OllamaService.ListModelsAtAsync(profile.BaseUrl);
            }
            else
            {
                // 远端厂商：优先用档案里保存的候选；旧档案为空时按基地址匹配内置预置表
                if (models.Count == 0)
                {
                    var preset = AiProviderPresets.All.FirstOrDefault(p =>
                        !p.NoKeyRequired &&
                        string.Equals(p.BaseUrl.TrimEnd('/'), (profile.BaseUrl ?? string.Empty).TrimEnd('/'),
                            StringComparison.OrdinalIgnoreCase));
                    if (preset is not null) models = preset.Models;
                }
                if (models.Count == 0 && !string.IsNullOrWhiteSpace(profile.DefaultModel))
                {
                    models = [profile.DefaultModel];
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "读取 AI 模型列表失败：{Profile}", profile.DisplayName);
        }

        RunOnUi(() => ApplyModels(profile, models));
    }

    private void ApplyModels(AiAssistProfile profile, IReadOnlyList<string> models)
    {
        if (SelectedProfile is null || SelectedProfile.Id != profile.Id) return;

        Models.Clear();
        foreach (var m in models) Models.Add(m);

        if (Models.Count > 0 && !Models.Contains(SelectedModel))
        {
            _syncing = true;
            SelectedModel = Models[0];
            _syncing = false;
            if (profile.DefaultModel != SelectedModel)
            {
                profile.DefaultModel = SelectedModel;
                _settings.Save();
            }
        }

        if (Models.Count == 0)
        {
            StatusText = profile.NoKeyRequired
                ? "本机暂未读取到可用模型；请确认模型目录后点「刷新」。"
                : $"当前提供商暂未提供模型候选，可直接手填模型名（默认 {profile.DefaultModel}）。";
            return;
        }

        StatusText = $"当前：{profile.DisplayName} / {EffectiveModel}（共 {Models.Count} 个候选）";
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            action();
            return;
        }
        _dispatcher.TryEnqueue(() => action());
    }
}
