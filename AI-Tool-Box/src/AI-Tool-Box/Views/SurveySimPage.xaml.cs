using System.Text;
using System.Text.Json;
using AI_Tool_Box.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Serilog;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace AI_Tool_Box.Views;

/// <summary>问卷模拟答卷：解析问卷星公开页面，生成权重后在本机采样；第 4 步可多线程并发提交（可选虚拟 IP 出口）。</summary>
public sealed partial class SurveySimPage : Page
{
    private readonly WjxSurveyService _service;
    private readonly IWjxSubmitService _submitService;
    private readonly ILogger _logger = Serilog.Log.Logger;
    private SurveyDefinition? _survey;
    private SurveyWeightProfile? _weights;
    private List<SurveyResponse> _responses = [];
    private bool _busy;
    private CancellationTokenSource? _weightCts;
    private CancellationTokenSource? _submitCts;

    // 流式打字机：HTTP 回调在后台线程只写缓冲，UI 定时器逐字取出来显示，避免跨线程直接改控件。
    private readonly StringBuilder _aiIncoming = new();
    private readonly object _aiIncomingLock = new();
    private int _aiShownLength;
    private bool _aiStreamEnded = true;
    private DispatcherQueueTimer? _typeTimer;

    /// <summary>预填 Prompt 模板：用户可在此基础上自行修改。</summary>
    private const string DefaultPrompt =
        "目标人群：22 岁本科在读学生，理工科，月生活费约 2000 元，关注性价比与校园活动。请按该人群的真实回答倾向分配权重。";

    public SurveySimPage()
    {
        InitializeComponent();
        _service = App.Services.GetRequiredService<WjxSurveyService>();
        _submitService = App.Services.GetRequiredService<IWjxSubmitService>();
        PersonaBox.Text = DefaultPrompt;
        UpdateAiHint();
        UpdateButtons();

        // 页面离开时中止在跑的提交/权重请求，避免离开页面后继续向问卷星发送。
        Unloaded += (_, _) =>
        {
            _typeTimer?.Stop();
            try { _weightCts?.Cancel(); } catch (ObjectDisposedException) { }
            try { _submitCts?.Cancel(); } catch (ObjectDisposedException) { }
        };
    }

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusText.Text = "请先粘贴问卷星公网链接。";
            return;
        }

        SetBusy(true, "正在读取问卷页面…");
        try
        {
            _survey = await _service.FetchAsync(url);
            _weights = null;
            _responses = [];
            QuestionList.ItemsSource = _survey.Questions;
            WeightList.ItemsSource = null;
            PreviewBox.Text = string.Empty;
            SurveyTitleText.Text = $"{_survey.Title} · 共 {_survey.Questions.Count} 题";
            StatusText.Text = "导入成功。下一步生成答案权重。";
            WeightStatusText.Text = string.Empty;
            ResultStatusText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导入问卷失败：{Url}", url);
            _survey = null;
            QuestionList.ItemsSource = null;
            SurveyTitleText.Text = string.Empty;
            StatusText.Text = $"导入失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnGenerateWeightsClick(object sender, RoutedEventArgs e)
    {
        if (_survey is null)
        {
            WeightStatusText.Text = "请先导入问卷。";
            return;
        }

        var useAi = IsAiMode();
        if (useAi)
        {
            StartTypewriter();
        }
        else
        {
            AiRawOutputBox.Text = string.Empty;
            AiStreamingRow.Visibility = Visibility.Collapsed;
        }
        // AI 请求最长等待 120 秒：避免网络/网关无响应时界面一直转圈（此前表现为“卡死”）。
        _weightCts?.Dispose();
        _weightCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = _weightCts.Token;
        // 后台线程只追加缓冲；逐字显示交给 UI 定时器（真正的打字机效果）。
        var progress = new InlineProgress(delta =>
        {
            lock (_aiIncomingLock)
            {
                _aiIncoming.Append(delta);
            }
        });

        SetBusy(true, useAi ? "AI 正在生成权重（最长 120 秒，可点“取消”）…" : "正在生成本地权重…");
        try
        {
            _weights = useAi
                ? await _service.GenerateWeightsWithAiAsync(_survey, PersonaBox.Text.Trim(), progress, ct)
                : _service.BuildUniformProfile(_survey);

            BindWeights();
            WeightStatusText.Text = $"{_weights.Summary} · 共 {_weights.Questions.Count} 题";
            ResultStatusText.Text = "权重已生成，可以生成模拟答卷。";
        }
        catch (OperationCanceledException)
        {
            _logger.Information("问卷权重生成已取消或超时");
            _weights = _service.BuildUniformProfile(_survey);
            BindWeights();
            WeightStatusText.Text = "已取消（或超过 120 秒超时），已改用本地均匀权重。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "生成问卷权重失败");
            WeightStatusText.Text = $"生成失败：{ex.Message}";
            if (useAi)
            {
                _weights = _service.BuildUniformProfile(_survey);
                BindWeights();
                WeightStatusText.Text += " 已自动改用本地均匀权重。";
            }
        }
        finally
        {
            if (useAi)
            {
                // 请求结束（成功/失败/取消）后继续把缓冲里剩余的字符打完再停。
                _aiStreamEnded = true;
            }
            _weightCts?.Dispose();
            _weightCts = null;
            SetBusy(false);
        }
    }

    private void OnCancelWeightsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _weightCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 请求恰好已结束并释放了取消源，忽略即可。
        }
        WeightStatusText.Text = "正在取消…";
    }

    private async void OnGenerateSamplesClick(object sender, RoutedEventArgs e)
    {
        if (_survey is null || _weights is null)
        {
            ResultStatusText.Text = "请先导入问卷并生成权重。";
            return;
        }

        var count = double.IsNaN(SampleCountBox.Value) ? 100 : (int)SampleCountBox.Value;
        SetBusy(true);
        ResultStatusText.Text = "正在本机生成模拟答卷…";
        try
        {
            _responses = await Task.Run(() => _service.Simulate(_survey, _weights, count));
            PreviewBox.Text = _service.BuildPreview(_survey, _responses, 20);
            ResultStatusText.Text = $"已生成 {_responses.Count} 份模拟答卷，可在第 4 步提交（或先导出保存到本机）。";
            SubmitProgressBar.Value = 0;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "生成模拟答卷失败");
            ResultStatusText.Text = $"生成失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnExportCsvClick(object sender, RoutedEventArgs e)
    {
        if (_survey is null || _responses.Count == 0) return;
        await SaveAsync("问卷模拟答卷", ".csv", _service.ToCsv(_survey, _responses));
    }

    private async void OnExportJsonClick(object sender, RoutedEventArgs e)
    {
        if (_survey is null || _responses.Count == 0) return;
        await SaveAsync("问卷模拟答卷", ".json", _service.ToResponsesJson(_survey, _responses));
    }

    private async void OnExportWeightsClick(object sender, RoutedEventArgs e)
    {
        if (_survey is null || _weights is null) return;
        await SaveAsync("问卷答案权重", ".json", _service.ToWeightsJson(_survey, _weights));
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(PreviewBox.Text)) return;
        var package = new DataPackage();
        package.SetText(PreviewBox.Text);
        Clipboard.SetContent(package);
        ResultStatusText.Text = "预览已复制到剪贴板。";
    }

    // ===== 4. 提交答卷 =====

    /// <summary>
    /// 导入已导出的答卷 JSON（tests\问卷模拟答卷.json 同格式：{ sourceUrl, samples:[{ Index, Answers }] }）。
    /// 问卷本身没导入时，会按 JSON 里的 sourceUrl 自动导入题目，方便直接用测试数据验证提交。
    /// </summary>
    private async void OnLoadJsonClick(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".json");
        WinRT.Interop.InitializeWithWindow.Initialize(
            picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));

        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        SetBusy(true, "正在读取答卷 JSON…");
        SubmitStatusText.Text = "正在读取答卷 JSON…";
        try
        {
            var text = await FileIO.ReadTextAsync(file);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("samples", out var samples) || samples.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("JSON 中没有 samples 数组，请选择本页「导出答卷 JSON」生成的文件。");
            }

            var list = new List<SurveyResponse>();
            foreach (var item in samples.EnumerateArray())
            {
                if (!item.TryGetProperty("Answers", out var answers) || answers.ValueKind != JsonValueKind.Object)
                {
                    answers = item.TryGetProperty("answers", out var lower) ? lower : default;
                }

                var response = new SurveyResponse
                {
                    Index = item.TryGetProperty("Index", out var indexEl) && indexEl.TryGetInt32(out var index)
                        ? index
                        : list.Count + 1
                };
                if (answers.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in answers.EnumerateObject())
                    {
                        response.Answers[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString() ?? string.Empty
                            : prop.Value.ToString();
                    }
                }
                list.Add(response);
            }

            if (list.Count == 0)
            {
                throw new InvalidOperationException("JSON 中没有可用的答卷样本。");
            }

            // 题目结构以当前导入的问卷为准；没有时按 JSON 的 sourceUrl 导入。
            if (_survey is null)
            {
                var url = root.TryGetProperty("sourceUrl", out var urlEl) ? urlEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(url))
                {
                    throw new InvalidOperationException("请先导入问卷，或确认 JSON 中带有 sourceUrl。");
                }
                UrlBox.Text = url;
                _survey = await _service.FetchAsync(url);
                QuestionList.ItemsSource = _survey.Questions;
                SurveyTitleText.Text = $"{_survey.Title} · 共 {_survey.Questions.Count} 题";
            }

            _responses = list;
            PreviewBox.Text = _service.BuildPreview(_survey, _responses, 20);
            SubmitProgressBar.Value = 0;
            ResultStatusText.Text = $"已从文件导入 {list.Count} 份答卷：{file.Name}";
            SubmitStatusText.Text = $"待提交 {list.Count} 份。选择线程数后点「开始提交」。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导入答卷 JSON 失败");
            SubmitStatusText.Text = $"导入失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        if (_survey is null || _responses.Count == 0)
        {
            SubmitStatusText.Text = "请先生成或导入答卷。";
            return;
        }

        var threads = double.IsNaN(SubmitThreadBox.Value) ? 4 : (int)SubmitThreadBox.Value;
        var options = new SurveySubmitOptions
        {
            Threads = threads,
            UseVirtualIp = VirtualIpSwitch.IsOn
        };

        _submitCts?.Dispose();
        _submitCts = new CancellationTokenSource();
        var ct = _submitCts.Token;
        var progress = new Progress<SurveySubmitProgress>(ApplySubmitProgress);

        SetSubmitting(true);
        SubmitStatusText.Text = $"正在提交 {_responses.Count} 份答卷（{options.Threads} 线程" +
                                (options.UseVirtualIp ? "，虚拟 IP 出口" : "，直连") + "）…";
        // 条件表达式中的 lambda 无法推断委托类型：先显式声明，虚拟 IP 关闭时传 null（全部直连）。
        Func<int, CancellationToken, Task<int>>? provideExit = options.UseVirtualIp
            ? (worker, token) => _submitService.PrepareVirtualIpAsync(worker, WjxSubmitService.ExitPortFor(worker), token)
            : null;

        try
        {
            await _submitService.SubmitAsync(
                _survey,
                _responses,
                options,
                _ => new SocketsHttpHandler { AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(10) },
                provideExit,
                progress,
                ct);
        }
        catch (OperationCanceledException)
        {
            SubmitStatusText.Text = "已停止提交。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "提交问卷答卷失败");
            SubmitStatusText.Text = $"提交失败：{ex.Message}";
        }
        finally
        {
            _submitCts?.Dispose();
            _submitCts = null;
            SetSubmitting(false);
        }
    }

    private void OnCancelSubmitClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _submitCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 提交恰好已结束并释放了取消源，忽略即可。
        }
        SubmitStatusText.Text = "正在停止（已发出的请求会完成）…";
    }

    private void ApplySubmitProgress(SurveySubmitProgress p)
    {
        var handled = p.Done + p.Failed;
        SubmitProgressBar.Maximum = Math.Max(1, p.Total);
        SubmitProgressBar.Value = Math.Min(handled, p.Total);

        SubmitStatusText.Text = "成功 " + p.Done + " / 失败 " + p.Failed + " / 共 " + p.Total +
                                (p.Threads > 0 ? "（" + p.Threads + " 线程" +
                                                 (p.VirtualIps > 0 ? "，" + p.VirtualIps + " 个虚拟 IP" : "，直连") + "）" : "") +
                                "\n" + p.LastMessage;
    }

    private void OnAiModeChanged(object sender, SelectionChangedEventArgs e) => UpdateAiHint();

    private bool IsAiMode() => (AiModeBox.SelectedItem as ComboBoxItem)?.Tag as string == "ai";

    private void UpdateAiHint()
    {
        // XAML 中 ComboBox 的 SelectedIndex 会在 InitializeComponent 期间触发 SelectionChanged，
        // 此时后面的 AiModeHintText 尚未创建，必须判空，否则页面构造抛 NullReferenceException。
        if (AiModeBox is null || AiModeHintText is null)
        {
            return;
        }

        AiModeHintText.Text = IsAiMode()
            ? "AI 模式会把问卷题目、选项与预填 Prompt 发送到“设置 → 默认 AI”中选中的模型；原始输出会流式显示在下方，模拟答卷与导出文件只保存在本机。"
            : "完全离线：只在本机按均匀权重生成，不发送任何数据。";
    }

    private void BindWeights()
    {
        if (_survey is null || _weights is null)
        {
            return;
        }

        var rows = new List<WeightRow>();
        foreach (var question in _survey.Questions)
        {
            var weights = _weights.Questions.FirstOrDefault(x => x.QuestionId == question.Id);
            if (weights is null)
            {
                continue;
            }

            var distribution = question.Type == "matrix"
                ? string.Join("  ", weights.Answers
                    .GroupBy(a => a.Row ?? "")
                    .Select(g => $"{g.Key}: " + string.Join(" / ", g.Select(a => $"{a.Text} {a.Weight:P0}"))))
                : string.Join("  ", weights.Answers.Select(a => $"{a.Text} {a.Weight:P0}"));

            rows.Add(new WeightRow
            {
                Title = $"{question.Id}. {question.Title}",
                Distribution = distribution
            });
        }
        WeightList.ItemsSource = rows;
    }

    private async Task SaveAsync(string suggestedName, string extension, string content)
    {
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = suggestedName };
            picker.FileTypeChoices.Add(extension.TrimStart('.').ToUpperInvariant(), new List<string> { extension });
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));

            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            await FileIO.WriteTextAsync(file, content, Windows.Storage.Streams.UnicodeEncoding.Utf8);
            ResultStatusText.Text = $"已保存：{file.Path}";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出问卷模拟结果失败");
            ResultStatusText.Text = $"导出失败：{ex.Message}";
        }
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        ImportProgress.IsActive = busy;
        ImportProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        AiModeBox.IsEnabled = !busy;
        PersonaBox.IsEnabled = !busy;
        if (!string.IsNullOrWhiteSpace(status))
        {
            StatusText.Text = status;
        }
        UpdateButtons();
    }

    /// <summary>提交中：提交相关的输入与按钮单独锁定（不影响前面的导入/生成步骤）。</summary>
    private void SetSubmitting(bool submitting)
    {
        SubmitRing.IsActive = submitting;
        SubmitRing.Visibility = submitting ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var submitting = _submitCts is not null;
        var canEdit = !_busy && !submitting;

        ImportButton.IsEnabled = canEdit;
        GenerateWeightsButton.IsEnabled = canEdit && _survey is not null;
        CancelWeightsButton.IsEnabled = _busy && _weightCts is not null;
        GenerateSamplesButton.IsEnabled = canEdit && _weights is not null;
        ExportCsvButton.IsEnabled = canEdit && _responses.Count > 0;
        ExportJsonButton.IsEnabled = canEdit && _responses.Count > 0;
        ExportWeightsButton.IsEnabled = canEdit && _weights is not null;
        CopyButton.IsEnabled = canEdit && !string.IsNullOrEmpty(PreviewBox?.Text);

        SubmitThreadBox.IsEnabled = canEdit;
        VirtualIpSwitch.IsEnabled = canEdit;
        LoadJsonButton.IsEnabled = canEdit;
        SubmitButton.IsEnabled = canEdit && _survey is not null && _responses.Count > 0;
        CancelSubmitButton.IsEnabled = submitting;
    }

    /// <summary>启动逐字显示：清空缓冲，开启“AI 生成中”动画与 UI 定时器。</summary>
    private void StartTypewriter()
    {
        lock (_aiIncomingLock)
        {
            _aiIncoming.Clear();
        }
        _aiShownLength = 0;
        _aiStreamEnded = false;
        AiRawOutputBox.Text = string.Empty;
        AiStreamingRow.Visibility = Visibility.Visible;
        AiStreamingRing.IsActive = true;
        AiStreamingText.Text = "AI 生成中…";

        if (_typeTimer is null)
        {
            _typeTimer = DispatcherQueue.CreateTimer();
            _typeTimer.Interval = TimeSpan.FromMilliseconds(30);
            _typeTimer.Tick += OnTypeTimerTick;
        }
        _typeTimer.Start();
    }

    /// <summary>UI 定时器：从缓冲里逐字取出内容追加到文本框，形成打字机效果。</summary>
    private void OnTypeTimerTick(DispatcherQueueTimer sender, object args)
    {
        string snapshot;
        lock (_aiIncomingLock)
        {
            snapshot = _aiIncoming.ToString();
        }

        if (_aiShownLength < snapshot.Length)
        {
            // 积压越多每次补得越快：平时逐字出现，接收很快时也能追上。
            var remaining = snapshot.Length - _aiShownLength;
            var step = Math.Clamp(remaining / 10 + 1, 1, 60);
            _aiShownLength = Math.Min(snapshot.Length, _aiShownLength + step);
            AiRawOutputBox.Text = snapshot[.._aiShownLength];
            AiRawOutputBox.SelectionStart = AiRawOutputBox.Text.Length;
            AiStreamingText.Text = $"AI 生成中…（已显示 {_aiShownLength} 字）";
        }
        else if (_aiStreamEnded)
        {
            sender.Stop();
            AiStreamingRing.IsActive = false;
            AiStreamingRow.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>同步转发的 IProgress：在后台线程只写缓冲，不直接操作控件。</summary>
    private sealed class InlineProgress : IProgress<string>
    {
        private readonly Action<string> _onReport;
        public InlineProgress(Action<string> onReport) => _onReport = onReport;
        public void Report(string value) => _onReport(value);
    }
}

/// <summary>权重预览行。</summary>
public sealed class WeightRow
{
    public string Title { get; set; } = "";
    public string Distribution { get; set; } = "";
}
