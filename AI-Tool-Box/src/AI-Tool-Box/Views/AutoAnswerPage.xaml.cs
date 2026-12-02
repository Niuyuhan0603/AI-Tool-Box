using AI_Tool_Box.Models;
using AI_Tool_Box.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Serilog;
using System.Net.Http.Headers;

namespace AI_Tool_Box.Views;

/// <summary>自动答题页：离线（手动拾取区域 + 本地 AI 推理生成代码 + 自动提交）与联网（AI 驱动浏览器控制器）两种模式。
/// 右侧内嵌 WebShell，用于页面拾取与自动操作。</summary>
public sealed partial class AutoAnswerPage : Page
{
    private readonly ILogger _logger;
    private readonly IWebShellService _web;
    private readonly IAutoAnswerService _autoAnswer;
    private readonly IBrowserControllerService _browser;
    private readonly IAutoAnswerSettingsService _settings;
    private readonly IOllamaService _ollama;
    private readonly IAiAssistSettingsService _assist;
    private readonly IApiKeyService _keys;

    private CancellationTokenSource? _pickCts;
    private CancellationTokenSource? _runCts;

    /// <summary>联网答题可选 API 档案项（连通性测试通过的）。</summary>
    private sealed class ApiChoice
    {
        public AiAssistProfile Profile { get; init; } = null!;
        public string Display { get; init; } = string.Empty;
        public override string ToString() => Display;
    }

    private bool _apisLoaded;
    private bool _apisTesting;

    /// <summary>初始化自动答题页。</summary>
    public AutoAnswerPage()
    {
        InitializeComponent();

        _logger = App.Services.GetService(typeof(ILogger)) as ILogger ?? Serilog.Log.Logger;
        _web = App.Services.GetRequiredService<IWebShellService>();
        _autoAnswer = App.Services.GetRequiredService<IAutoAnswerService>();
        _browser = App.Services.GetRequiredService<IBrowserControllerService>();
        _settings = App.Services.GetRequiredService<IAutoAnswerSettingsService>();
        _ollama = App.Services.GetRequiredService<IOllamaService>();
        _assist = App.Services.GetRequiredService<IAiAssistSettingsService>();
        _keys = App.Services.GetRequiredService<IApiKeyService>();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        LoadSettingsToUi();
        _ = RefreshModelsAsync();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.MainWindow is MainWindow mw)
            {
                mw.AttachWebShellTo(WebShellSlot, addressBarVisible: true);
                _logger.Information("AutoAnswerPage Loaded：已挂载 WebShell");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "AutoAnswerPage 挂载 WebShell 失败");
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.MainWindow is MainWindow mw)
            {
                mw.DetachWebShellFrom(WebShellSlot);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "AutoAnswerPage 归还 WebShell 失败");
        }

        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        _pickCts?.Cancel();
        _runCts?.Cancel();
    }

    // ===== 模式切换 =====
    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OfflinePanel is null || OnlinePanel is null) return; // 构造期保护
        var online = ModeSelector.SelectedIndex == 1;
        OfflinePanel.Visibility = online ? Visibility.Collapsed : Visibility.Visible;
        OnlinePanel.Visibility = online ? Visibility.Visible : Visibility.Collapsed;

        // 首次进入联网模式：后台逐个测试 API 档案连通性，仅把通过的填入选择框
        if (online && !_apisLoaded)
        {
            _ = RefreshOnlineApisAsync();
        }
    }

    // ===== 联网答题 API 选择（仅显示连通性测试通过的档案） =====
    private async void OnRetestApisClick(object sender, RoutedEventArgs e) => await RefreshOnlineApisAsync();

    private async Task RefreshOnlineApisAsync()
    {
        if (_apisTesting) return;
        _apisTesting = true;
        RetestApisButton.IsEnabled = false;
        ApiTestStatusText.Text = "正在测试各 API 档案连通性…";

        try
        {
            var profiles = _assist.Settings.Profiles;
            var passed = new List<ApiChoice>();
            foreach (var p in profiles)
            {
                if (await TestProfileAsync(p))
                {
                    passed.Add(new ApiChoice
                    {
                        Profile = p,
                        Display = string.IsNullOrWhiteSpace(p.DefaultModel)
                            ? p.DisplayName
                            : $"{p.DisplayName}（{p.DefaultModel}）"
                    });
                }
            }

            _apisLoaded = true;
            var prevId = _assist.Settings.SelectedProfileId;
            OnlineApiSelector.ItemsSource = passed;
            ApiTestStatusText.Text = passed.Count == 0
                ? "没有连通性测试通过的档案：请到「设置 → 右侧栏AI辅助」配置 API-Key 后重试。"
                : $"通过 {passed.Count} 个档案（共 {profiles.Count} 个）。";

            var pick = passed.FirstOrDefault(c => c.Profile.Id == prevId) ?? passed.FirstOrDefault();
            OnlineApiSelector.SelectedItem = pick; // null 时清空选择
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "联网答题 API 连通性测试失败");
            ApiTestStatusText.Text = $"测试失败：{ex.Message}";
        }
        finally
        {
            _apisTesting = false;
            RetestApisButton.IsEnabled = true;
        }
    }

    /// <summary>测试单个档案连通性（GET /models，20 秒超时，与设置页逻辑一致）。</summary>
    private async Task<bool> TestProfileAsync(AiAssistProfile profile)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(profile.BaseUrl)) return false;
            var key = profile.NoKeyRequired ? null : _keys.Load($"assist:{profile.Id}");
            if (!profile.NoKeyRequired && string.IsNullOrWhiteSpace(key)) return false;

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var baseUrl = profile.BaseUrl.TrimEnd('/');
            using var request = profile.Kind == "anthropic"
                ? new HttpRequestMessage(HttpMethod.Get, baseUrl + "/v1/models")
                : new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
            if (!profile.NoKeyRequired && !string.IsNullOrWhiteSpace(key))
            {
                if (profile.Kind == "anthropic")
                {
                    request.Headers.Add("x-api-key", key);
                    request.Headers.Add("anthropic-version", "2023-06-01");
                }
                else
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                }
            }

            using var response = await http.SendAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void OnOnlineApiChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OnlineApiSelector.SelectedItem is not ApiChoice choice) return;
        if (_assist.Settings.SelectedProfileId != choice.Profile.Id)
        {
            _assist.Settings.SelectedProfileId = choice.Profile.Id;
            _assist.Save();
            _logger.Information("联网自动答题改用 API 档案：{Name}", choice.Profile.DisplayName);
        }
        OnlineModelBox.ItemsSource = GetModelCandidates(choice.Profile);
        OnlineModelBox.Text = choice.Profile.DefaultModel;
        Log($"联网答题 API：{choice.Display}");
    }

    /// <summary>档案的模型候选：已保存的优先，否则按基地址匹配内置预置表，最后退回默认模型。</summary>
    private static IReadOnlyList<string> GetModelCandidates(AiAssistProfile profile)
    {
        if (profile.Models.Count > 0) return profile.Models;
        var preset = AiProviderPresets.All.FirstOrDefault(p =>
            !p.NoKeyRequired &&
            string.Equals(p.BaseUrl.TrimEnd('/'), (profile.BaseUrl ?? string.Empty).TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase));
        if (preset is not null && preset.Models.Count > 0) return preset.Models;
        return string.IsNullOrWhiteSpace(profile.DefaultModel) ? Array.Empty<string>() : [profile.DefaultModel];
    }

    // ===== 设置读写 =====
    private void LoadSettingsToUi()
    {
        var s = _settings.Settings;
        var site = _settings.SelectedSite;

        UrlTemplateBox.Text = site.UrlTemplate;
        StartIndexBox.Value = site.StartIndex;
        StepBox.Value = site.Step;
        LanguageBox.Text = site.Language;
        ProblemSelectorBox.Text = site.ProblemSelector;
        TypeSelectorBox.Text = site.TypeSelector;
        SubmitSelectorBox.Text = site.SubmitSelector;
        ErrorSelectorBox.Text = site.ErrorRegionSelector;

        BaseUrlBox.Text = IsLocalEndpoint(s.OllamaBaseUrl) ? string.Empty : s.OllamaBaseUrl;
        RunCountBox.Value = s.RunCount;
        MaxStepsBox.Value = s.MaxSteps;
        ModelBox.Text = s.OllamaModel;

        UpdateContextUi();
    }

    private void SaveUiToSettings()
    {
        var site = _settings.SelectedSite;
        site.UrlTemplate = UrlTemplateBox.Text?.Trim() ?? string.Empty;
        site.StartIndex = ToInt(StartIndexBox.Value, 1001);
        site.Step = Math.Max(1, ToInt(StepBox.Value, 1));
        site.Language = string.IsNullOrWhiteSpace(LanguageBox.Text) ? "C++" : LanguageBox.Text.Trim();
        site.ProblemSelector = ProblemSelectorBox.Text?.Trim() ?? string.Empty;
        site.TypeSelector = TypeSelectorBox.Text?.Trim() ?? string.Empty;
        site.SubmitSelector = SubmitSelectorBox.Text?.Trim() ?? string.Empty;
        site.ErrorRegionSelector = ErrorSelectorBox.Text?.Trim() ?? string.Empty;

        var s = _settings.Settings;
        s.OllamaBaseUrl = string.IsNullOrWhiteSpace(BaseUrlBox.Text)
            ? "inproc://llamasharp"
            : BaseUrlBox.Text.Trim();
        s.RunCount = Math.Max(1, ToInt(RunCountBox.Value, 1));
        s.MaxSteps = Math.Max(1, ToInt(MaxStepsBox.Value, 30));
        s.OllamaModel = ModelBox.Text?.Trim() ?? string.Empty;

        _settings.Save();
    }

    private static int ToInt(double v, int fallback) => double.IsNaN(v) ? fallback : (int)v;

    // ===== 题库 / 上下文（本机 JSON，离线推理与联网 API 共用） =====
    private void UpdateContextUi()
    {
        ContextCountText.Text = $"{_settings.Context.Count} 条";
        ContextPathText.Text = _settings.Context.FilePath;
    }

    private void OnSaveContextClick(object sender, RoutedEventArgs e)
    {
        _settings.Context.Save();
        UpdateContextUi();
        Log($"题库已保存到本机：{_settings.Context.FilePath}");
    }

    private void OnReloadContextClick(object sender, RoutedEventArgs e)
    {
        _settings.Context.Load();
        UpdateContextUi();
        Log($"已从本机重新加载题库：{_settings.Context.Count} 条。");
    }

    private void OnAddContextItemClick(object sender, RoutedEventArgs e)
    {
        var question = ContextQuestionBox.Text?.Trim() ?? string.Empty;
        if (question.Length == 0)
        {
            Log("请先填写题目内容再保存用例。");
            return;
        }

        _settings.Context.AddOrUpdate(new AutoAnswerContextItem
        {
            Title = ContextTitleBox.Text?.Trim() ?? string.Empty,
            Question = question,
            Answer = ContextAnswerBox.Text?.Trim() ?? string.Empty,
            Tags = ContextTagsBox.Text?.Trim() ?? string.Empty
        });

        ContextTitleBox.Text = string.Empty;
        ContextQuestionBox.Text = string.Empty;
        ContextAnswerBox.Text = string.Empty;
        ContextTagsBox.Text = string.Empty;
        UpdateContextUi();
        Log($"已保存用例到本机题库（共 {_settings.Context.Count} 条）。");
    }

    private async void OnImportContextClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                ViewMode = Windows.Storage.Pickers.PickerViewMode.List,
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".json");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var json = await Windows.Storage.FileIO.ReadTextAsync(file);
            var n = _settings.Context.ImportFromJson(json);
            UpdateContextUi();
            Log($"已从 {file.Name} 导入题库：合并 {n} 条，当前共 {_settings.Context.Count} 条。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导入答题上下文失败");
            Log($"导入题库失败：{ex.Message}");
        }
    }

    private async void OnExportContextClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"auto_answer_context_{DateTime.Now:yyyyMMdd_HHmm}"
            };
            picker.FileTypeChoices.Add("JSON 题库", new List<string> { ".json" });
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            await Windows.Storage.FileIO.WriteTextAsync(file, _settings.Context.ExportToJson());
            Log($"题库已导出：{file.Path}（共 {_settings.Context.Count} 条，可直接分享给他人导入）。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出答题上下文失败");
            Log($"导出题库失败：{ex.Message}");
        }
    }

    private async void OnClearContextClick(object sender, RoutedEventArgs e)
    {
        if (_settings.Context.Count == 0)
        {
            Log("本机题库已是空的。");
            return;
        }

        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "清空题库",
                Content = $"将删除本机保存的 {_settings.Context.Count} 条用例，且不可撤销。是否继续？",
                PrimaryButtonText = "清空",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            _settings.Context.Clear();
            UpdateContextUi();
            Log("已清空本机题库上下文。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "清空答题上下文失败");
            Log($"清空题库失败：{ex.Message}");
        }
    }

    // ===== 登录态检查 =====
    private async void OnCheckLoginClick(object sender, RoutedEventArgs e)
    {
        if (!_web.IsAvailable)
        {
            Log("当前没有打开的网页：请先在右侧浏览器打开题目页面。");
            return;
        }
        try
        {
            var pageText = await _web.GetContentAsync();
            var state = AutoAnswerLoginDetector.Detect(pageText);
            Log(state switch
            {
                AutoAnswerLoginState.LoggedIn => "登录态检查：已登录。",
                AutoAnswerLoginState.LoggedOut => "登录态检查：未登录，请先在右侧浏览器登录后再自动答题。",
                _ => "登录态检查：无法判定（页面缺少登录/退出标记）；仍可尝试运行，但提交可能失败。"
            });
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "登录态检查失败");
            Log($"登录态检查失败：{ex.Message}");
        }
    }

    /// <summary>空 / inproc:// / 回环地址：使用进程内推理，不依赖 11434。</summary>
    private static bool IsLocalEndpoint(string? url) =>
        string.IsNullOrWhiteSpace(url)
        || url.StartsWith("inproc", StringComparison.OrdinalIgnoreCase)
        || OllamaService.IsLoopbackEndpoint(url);

    // ===== 本地 AI 模型列表 =====
    private async void OnRefreshModelsClick(object sender, RoutedEventArgs e) => await RefreshModelsAsync();

    private async Task RefreshModelsAsync()
    {
        ModelStatusText.Text = "正在读取本机已安装模型…";
        try
        {
            if (!IsLocalEndpoint(BaseUrlBox.Text))
            {
                _ollama.BaseUrl = BaseUrlBox.Text!.Trim();
            }
            var models = await _ollama.ListModelsAsync();
            var current = ModelBox.Text;
            ModelBox.ItemsSource = models;
            if (!string.IsNullOrWhiteSpace(current)) ModelBox.Text = current;
            else if (models.Count > 0) ModelBox.Text = models[0];

            ModelStatusText.Text = models.Count == 0
                ? "未读取到模型：请确认 Ollama 模型目录或 Assets\\models 中已有 GGUF 文件。"
                : $"已读取 {models.Count} 个模型（进程内推理）。";
        }
        catch (Exception ex)
        {
            ModelStatusText.Text = $"读取失败：{ex.Message}";
        }
    }

    // ===== 页面拾取 =====
    private async void OnPickProblemClick(object sender, RoutedEventArgs e) => await PickAsync(ProblemSelectorBox, "题目区域");
    private async void OnPickTypeClick(object sender, RoutedEventArgs e) => await PickAsync(TypeSelectorBox, "代码输入区");
    private async void OnPickSubmitClick(object sender, RoutedEventArgs e) => await PickAsync(SubmitSelectorBox, "提交按钮");
    private async void OnPickErrorClick(object sender, RoutedEventArgs e) => await PickAsync(ErrorSelectorBox, "判题结果区");

    private async Task PickAsync(TextBox target, string label)
    {
        if (_pickCts is not null)
        {
            _pickCts.Cancel();
            _pickCts = null;
            Log($"已取消「{label}」拾取。");
            return;
        }

        if (!_web.IsAvailable)
        {
            Log("当前没有打开的网页：请先在右侧浏览器中打开题目页面。");
            return;
        }

        _pickCts = new CancellationTokenSource();
        Log($"区域拾取「{label}」：在右侧网页移动鼠标高亮目标区域，左键单击选取，Esc 取消。");
        try
        {
            var region = await _web.PickRegionAsync(_pickCts.Token);
            if (region is not null)
            {
                target.Text = region.Selector;
                Log(string.IsNullOrWhiteSpace(region.Label)
                    ? $"「{label}」→ {region.Selector}"
                    : $"「{label}」→ {region.Selector}（区域：{region.Label}）");
            }
            else
            {
                Log($"「{label}」拾取已取消或失败。");
            }
        }
        catch (Exception ex)
        {
            Log($"拾取「{label}」失败：{ex.Message}");
        }
        finally
        {
            _pickCts?.Dispose();
            _pickCts = null;
        }
    }

    // ===== 预览 / 运行 =====
    private async void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        SaveUiToSettings();
        var site = _settings.SelectedSite;
        var url = BuildUrl(site.UrlTemplate, site.StartIndex);
        if (string.IsNullOrWhiteSpace(url))
        {
            Log("请先填写题组网址规律。");
            return;
        }
        Log($"打开预览：{url}");
        await _web.NavigateAsync(url);
    }

    private async void OnRunOfflineClick(object sender, RoutedEventArgs e)
    {
        if (_autoAnswer.IsRunning || _browser.IsRunning)
        {
            Log("已有任务在运行，请先停止。");
            return;
        }

        SaveUiToSettings();
        var site = _settings.SelectedSite;
        var s = _settings.Settings;

        if (string.IsNullOrWhiteSpace(site.UrlTemplate)) { Log("请填写题组网址规律。"); return; }
        if (string.IsNullOrWhiteSpace(site.TypeSelector)) { Log("请先拾取「代码输入区」。"); return; }
        if (string.IsNullOrWhiteSpace(site.SubmitSelector)) { Log("请先拾取「提交按钮」。"); return; }
        if (string.IsNullOrWhiteSpace(s.OllamaModel)) { Log("请先在「本地 AI 推理」中选择或填写模型。"); return; }
        if (!_web.IsAvailable) { Log("当前没有打开的网页，请先在右侧打开题目页。"); return; }

        _runCts = new CancellationTokenSource();
        SetRunning(true, online: false);
        var progress = new Progress<AutoAnswerProgress>(p => Log(p.Message));

        try
        {
            await _autoAnswer.RunOfflineAsync(site, s.OllamaModel, s.OllamaBaseUrl, s.RunCount, progress, _runCts.Token);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "离线自动答题失败");
            Log($"离线任务异常：{ex.Message}");
        }
        finally
        {
            SetRunning(false, online: false);
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private async void OnRunOnlineClick(object sender, RoutedEventArgs e)
    {
        if (_autoAnswer.IsRunning || _browser.IsRunning)
        {
            Log("已有任务在运行，请先停止。");
            return;
        }

        var goal = GoalBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(goal))
        {
            Log("请填写任务目标。");
            return;
        }

        SaveUiToSettings();
        // 联网模式使用当前选中的 API 档案 + 模型（浏览器控制器走 IAiQuickService 的全局选中档案）
        if (OnlineApiSelector.SelectedItem is ApiChoice onlineChoice &&
            !string.IsNullOrWhiteSpace(OnlineModelBox.Text))
        {
            onlineChoice.Profile.DefaultModel = OnlineModelBox.Text.Trim();
            _assist.Save();
        }
        _runCts = new CancellationTokenSource();
        SetRunning(true, online: true);
        var progress = new Progress<string>(Log);

        try
        {
            // 远端 API 链路：同样把本机题库/上下文拼进目标（与离线推理共用同一份文件）
            var context = _settings.Context.BuildPrompt(goal);
            var fullGoal = string.IsNullOrWhiteSpace(context) ? goal : goal + "\n\n" + context;
            if (!string.IsNullOrWhiteSpace(context)) Log($"已注入本机题库上下文（{_settings.Context.Count} 条）。");

            var result = await _browser.RunAsync(fullGoal, _settings.Settings.MaxSteps, progress, _runCts.Token);
            Log($"结束：{result}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "AI 浏览器控制失败");
            Log($"联网任务异常：{ex.Message}");
        }
        finally
        {
            SetRunning(false, online: true);
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private void OnStopClick(object sender, RoutedEventArgs e)
    {
        _runCts?.Cancel();
        _pickCts?.Cancel();
        Log("已请求停止…");
    }

    private void SetRunning(bool running, bool online)
    {
        RunOfflineButton.IsEnabled = !running;
        RunOnlineButton.IsEnabled = !running;
        StopOfflineButton.IsEnabled = running;
        StopOnlineButton.IsEnabled = running;
        OfflineRing.IsActive = running && !online;
        OnlineRing.IsActive = running && online;
    }

    private static string BuildUrl(string template, int n)
    {
        if (string.IsNullOrWhiteSpace(template)) return string.Empty;
        return template.Contains("{n}", StringComparison.Ordinal)
            ? template.Replace("{n}", n.ToString(), StringComparison.Ordinal)
            : template + n;
    }

    // ===== 日志 =====
    private void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        if (DispatcherQueue.HasThreadAccess)
        {
            AppendLog(line);
        }
        else
        {
            DispatcherQueue.TryEnqueue(() => AppendLog(line));
        }
    }

    private void AppendLog(string line)
    {
        LogBox.Text += line + Environment.NewLine;
        LogBox.SelectionStart = LogBox.Text.Length;
    }
}
