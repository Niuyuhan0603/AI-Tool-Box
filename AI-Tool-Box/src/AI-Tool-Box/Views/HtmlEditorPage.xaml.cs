using AI_Tool_Box.Controls;
using AI_Tool_Box.Services;
using AI_Tool_Box.Services.OfficeRoundTrip;
using AI_Tool_Box.ViewModels;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Serilog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace AI_Tool_Box.Views;

/// <summary>
/// HTML 工作台：项目式（工作文件夹 + 多文档）+ 三套类型工具（表格 / 演示 / 文档）
/// + WebView2 contenteditable 富文本 + 可外链 JS 交互组件 + 多格式导出。
/// </summary>
public sealed partial class HtmlEditorPage : Page
{
    private const string ChartJsUrl = "https://cdn.jsdelivr.net/npm/chart.js@4.4.1/dist/chart.umd.min.js";
    private const string AnimeJsUrl = "https://cdn.jsdelivr.net/npm/animejs@3.2.2/lib/anime.min.js";

    // ===== xlsx 无限画布尺寸与配色（集中定义，便于调整） =====
    private const int SheetCellWidth = 96;
    private const int SheetCellHeight = 24;
    private const int SheetInitWidth = 4000;
    private const int SheetInitHeight = 2000;
    private const int SheetGrowWidth = 2000;
    private const int SheetGrowHeight = 1000;
    private const string SheetGridMinorColor = "#E6E6E6";
    private const string SheetGridMajorColor = "#D9D9D9";

    /// <summary>文档正文中的类型标记，保证混用能力集时每份文档仍按自身类型保存/加载。</summary>
    private static readonly Regex KindMarkerRegex = new(
        @"<!--\s*hv-kind:\s*(?<kind>[a-z]+)\s*-->",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ILogger _logger;
    private readonly IAiQuickService _ai;
    private readonly IOfficeExportService _export;
    private readonly IPptxExportService _pptx;
    private readonly IPresentationService _presentation;
    private readonly IOfficeRoundTripService _officeRoundTrip;
    private readonly HtmlProjectService _projects;

    private bool _webReady;
    private bool _helperReady;
    private bool _previewReady;
    private bool _uiReady;
    private bool _suppressKindChanged;
    private bool _suppressDocChanged;

    // 页面实例会被导航服务缓存复用：Loaded 会在每次切回时再次触发，
    // 若重复设置 Editor.Source 会重载 WebView（内容回到起始空白页），因此只初始化一次。
    private bool _webViewInitialized;
    private bool _sessionRestored;
    private DispatcherQueueTimer? _autoSaveTimer;

    // AI 生成幻灯片：同一时刻只允许一个生成任务，取消按钮通过该令牌中止请求。
    private CancellationTokenSource? _slidesAiCts;
    private bool _slidesAiBusy;

    private HtmlProject? _project;
    private HtmlProjectKind _kind = HtmlProjectKind.Document;
    private readonly Dictionary<string, HtmlProjectKind> _docKinds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<HtmlProjectKind, string> _scratchDocuments = new();
    private string? _currentDocPath;
    private string? _pendingHtml;

    /// <summary>初始化页面并解析依赖服务。</summary>
    public HtmlEditorPage()
    {
        InitializeComponent();
        _logger = App.Services.GetService(typeof(ILogger)) as ILogger ?? Serilog.Log.Logger;
        _ai = App.Services.GetRequiredService<IAiQuickService>();
        _export = App.Services.GetRequiredService<IOfficeExportService>();
        _pptx = App.Services.GetRequiredService<IPptxExportService>();
        _presentation = App.Services.GetRequiredService<IPresentationService>();
        _officeRoundTrip = App.Services.GetRequiredService<IOfficeRoundTripService>();
        _projects = new HtmlProjectService(_logger);

        ApplyKindUi();
        HeaderProjectText.Text = $"未打开项目 · {KindLabel(_kind)}";
        _uiReady = true;

        Loaded += OnLoaded;
        Unloaded += OnPageUnloaded;
        _logger.Information("HtmlEditorPage 已加载");
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (WebView2Lifecycle.IsShuttingDown)
        {
            return;
        }

        WebView2Lifecycle.Register(Editor);
        try
        {
            // 恢复上次项目 / 文档（页面被重建或应用重启后可回到上次内容）
            if (!_sessionRestored)
            {
                _sessionRestored = true;
                await RestoreSessionAsync();
            }

            StartAutoSave();
            RefreshOfficeEngineStatus();

            // 关键：页面缓存复用时会再次触发 Loaded；此时 WebView 仍在，重复设置 Source
            // 会重新加载编辑器页面并把编辑区重置为起始内容（表现为“切走再切回内容丢失”）。
            if (_webViewInitialized && Editor.CoreWebView2 is not null) return;

            _webViewInitialized = true;
            _webReady = false;
            _helperReady = false;

            var env = await WebShell.GetSharedEnvironmentAsync();
            await Editor.EnsureCoreWebView2Async(env);
            Editor.DefaultBackgroundColor = Windows.UI.Color.FromArgb(255, 10, 15, 20);
            // 页面实例可能被导航缓存复用：先注销再订阅，避免重复挂接
            var core = Editor.CoreWebView2 ?? throw new InvalidOperationException("WebView2 初始化后未返回内核。");
            core.WebMessageReceived -= OnWebMessage;
            core.WebMessageReceived += OnWebMessage;
            Editor.Source = new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Web", "editor", "index.html"));
        }
        catch (Exception ex)
        {
            _webViewInitialized = false;
            _logger.Error(ex, "HTML 编辑器初始化失败");
            StatusText.Text = $"编辑器初始化失败：{ex.Message}";
        }
    }

    /// <summary>离开页面（切到其它功能）时立即落盘，确保返回时内容不丢失。</summary>
    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _autoSaveTimer?.Stop();
        _ = PersistBeforeLeaveAsync();
    }

    /// <summary>每 20 秒静默保存一次，避免意外重载 / 崩溃导致未保存内容丢失。</summary>
    private void StartAutoSave()
    {
        if (_autoSaveTimer is not null)
        {
            _autoSaveTimer.Start();
            return;
        }
        var queue = DispatcherQueue;
        if (queue is null) return;
        _autoSaveTimer = queue.CreateTimer();
        _autoSaveTimer.Interval = TimeSpan.FromSeconds(20);
        _autoSaveTimer.Tick += async (_, _) => await SaveCurrentDocumentAsync(silent: true);
        _autoSaveTimer.Start();
    }

    private async Task PersistBeforeLeaveAsync()
    {
        try
        {
            await SaveCurrentDocumentAsync(silent: true);
            if (_project is not null)
            {
                _project.LastDocumentPath = _currentDocPath;
                _projects.SaveManifest(_project);
                _projects.SaveSession(_project, _currentDocPath);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "离开 HTML 编辑器时保存状态失败");
        }
    }

    /// <summary>恢复上次打开的项目与文档；没有历史会话时保持默认空白。</summary>
    private async Task RestoreSessionAsync()
    {
        try
        {
            var session = _projects.LoadSession();
            if (session is null) return;
            var project = _projects.Open(session.ProjectRoot);
            await BindProjectAsync(project, session.DocumentPath);
            StatusText.Text = $"已恢复上次项目：{project.Name}";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "恢复上次 HTML 编辑会话失败");
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

            switch (type)
            {
                case "ready":
                    _webReady = true;
                    _ = InitializeEditorAsync();
                    break;

                case "ai":
                    _ = HandleAiAsync(GetString(root, "mode"), GetString(root, "text"));
                    break;

                case "pick-media":
                    _ = HandlePickMediaAsync(GetString(root, "kind"));
                    break;

                case "slides-changed":
                {
                    // 页内模态框确认后才真正插入 / 删除 / 复制 / 撤回：由 JS 回传最新页索引再刷新缩略图。
                    if (root.TryGetProperty("index", out var idxEl)
                        && idxEl.ValueKind == JsonValueKind.Number
                        && idxEl.TryGetInt32(out var slideIndex))
                    {
                        _pptxActiveIndex = Math.Max(0, slideIndex);
                    }
                    if (_kind == HtmlProjectKind.Presentation)
                    {
                        _ = RunScriptAsync($"window.__officeWorkspace.showSlide({_pptxActiveIndex});");
                        _ = RefreshSlideThumbsAsync();
                    }
                    break;
                }

                case "office-page":
                    OnOfficePageMessage(root);
                    break;

                case "hv-status":
                {
                    var hvStatus = GetString(root, "message");
                    if (!string.IsNullOrWhiteSpace(hvStatus))
                    {
                        StatusText.Text = hvStatus;
                    }
                    break;
                }

                case "textsel":
                {
                    // 画布内是否有文字选区：驱动右侧常驻格式控件的可用性。
                    SetTextToolsEnabled(root.TryGetProperty("has", out var hasEl)
                                       && hasEl.ValueKind == JsonValueKind.True);
                    break;
                }

                case "selection":
                    ApplySelectionToPropertyPane(root);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "处理编辑器消息失败");
        }
    }

    private static string GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) ? (v.GetString() ?? string.Empty) : string.Empty;

    private void Send(object payload)
    {
        if (!_webReady || Editor.CoreWebView2 is null) return;
        Editor.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
    }

    /// <summary>把 JS 辅助层注入编辑器并载入当前内容。</summary>
    private async Task InitializeEditorAsync()
    {
        try
        {
            await RunScriptAsync(EditorHelperScript);
            _helperReady = true;
            await RunScriptAsync(KindModeScript);

            // 优先使用待加载内容；若 WebView 意外重载，则按当前文档路径重新读取，
            // 绝不回退到“新建空白页”，避免已保存内容被起始模板覆盖。
            var html = _pendingHtml;
            if (html is null && !string.IsNullOrEmpty(_currentDocPath))
            {
                html = _projects.ReadBody(_currentDocPath);
                var detected = _docKinds.TryGetValue(_currentDocPath, out var knownKind)
                    ? knownKind
                    : DetectDocKind(html);
                if (detected != _kind)
                {
                    _kind = detected;
                    ApplyKindUi();
                }
                html = StripKindMarker(html);
                if (_project is not null) html = _projects.ToDisplayHtml(_project.RootPath, html);
            }
            _pendingHtml = null;
            await SetEditorHtmlAsync(html ?? HtmlProjectService.StarterBody(_kind));
            StatusText.Text = _currentDocPath is null
                ? "编辑器就绪。"
                : $"已打开文档：{Path.GetFileName(_currentDocPath)}";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "编辑器脚本初始化失败");
            StatusText.Text = $"编辑器初始化失败：{ex.Message}";
        }
    }

    // ==================== 编辑器脚本桥 ====================

    private async Task RunScriptAsync(string js)
    {
        if (Editor.CoreWebView2 is null)
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再操作。";
            return;
        }

        try
        {
            await Editor.CoreWebView2.ExecuteScriptAsync(js);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "执行编辑器脚本失败");
            StatusText.Text = $"操作失败：{ex.Message}";
        }
    }

    /// <summary>把 HTML 写入编辑区（同时执行其中的外链/内联脚本，使交互组件在编辑时可见）。</summary>
    private async Task SetEditorHtmlAsync(string html)
    {
        if (!_webReady || !_helperReady || Editor.CoreWebView2 is null)
        {
            _pendingHtml = html;
            return;
        }

        await RunScriptAsync("__hv.setContent(" + JsonSerializer.Serialize(html ?? string.Empty) + ");");
        await ApplyKindModeAsync();
    }

    /// <summary>在当前光标处插入 HTML 片段，并执行片段中的脚本。</summary>
    private async Task InsertSnippetAsync(string html)
        => await RunScriptAsync("__hv.insertHtml(" + JsonSerializer.Serialize(html ?? string.Empty) + ");");

    private async Task<(string Html, string Text)> RequestContentAsync()
    {
        if (!_webReady || Editor.CoreWebView2 is null) return (string.Empty, string.Empty);
        try
        {
            if (_kind == HtmlProjectKind.Spreadsheet && _helperReady)
            {
                await RunScriptAsync("window.__hvSheet && window.__hvSheet.commit();");
            }
            var raw = await Editor.CoreWebView2.ExecuteScriptAsync("__hv.getContent()");
            return ParseContent(raw);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "读取编辑器内容失败");
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>ExecuteScriptAsync 结果是“字符串的 JSON 形式”，需先解包再解析。</summary>
    private static (string Html, string Text) ParseContent(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw == "null") return (string.Empty, string.Empty);
        string text;
        try
        {
            text = JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
        }
        catch (JsonException)
        {
            text = raw;
        }

        if (string.IsNullOrWhiteSpace(text) || text == "null") return (string.Empty, string.Empty);
        try
        {
            using var doc = JsonDocument.Parse(text);
            return (GetString(doc.RootElement, "html"), GetString(doc.RootElement, "text"));
        }
        catch (JsonException)
        {
            return (string.Empty, string.Empty);
        }
    }

    // ==================== 项目 / 文档 ====================

    private async void OnNewProjectClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var nameBox = new TextBox { Header = "项目名称", Text = "我的项目" };
            var kinds = new RadioButtons { MaxColumns = 1 };
            kinds.Items.Add("电子表格 · xlsx 能力集");
            kinds.Items.Add("演示文稿 · pptx 能力集");
            kinds.Items.Add("文档 · docx 能力集");
            kinds.SelectedIndex = (int)_kind;

            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(nameBox);
            panel.Children.Add(new TextBlock
            {
                Text = "项目类型决定右侧工具按钮集合，创建后也可在左栏切换。",
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(kinds);

            var dialog = new ContentDialog
            {
                Title = "新建项目（工作文件夹）",
                Content = panel,
                PrimaryButtonText = "选择存放位置并创建",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var parent = await PickFolderAsync("选择项目的存放位置");
            if (parent is null) return;

            await SaveCurrentDocumentAsync(silent: true);
            var project = _projects.Create(parent, nameBox.Text, (HtmlProjectKind)Math.Max(0, kinds.SelectedIndex));
            await BindProjectAsync(project);
            if (project.Kind == HtmlProjectKind.Spreadsheet && !string.IsNullOrEmpty(_currentDocPath))
            {
                await SetEditorHtmlAsync(BuildSheetCanvasBody());
                await SaveCurrentDocumentAsync(silent: true);
            }
            StatusText.Text = $"项目已创建：{project.RootPath}";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "新建项目失败");
            StatusText.Text = $"新建项目失败：{ex.Message}";
        }
    }

    private async void OnOpenProjectClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await PickFolderAsync("选择已有项目文件夹");
            if (folder is null) return;

            await SaveCurrentDocumentAsync(silent: true);
            var project = _projects.Open(folder);
            await BindProjectAsync(project);
            StatusText.Text = project.Documents.Count == 0
                ? $"已打开项目：{project.RootPath}（目录内暂无 HTML 文档，可点“新建文档”）。"
                : $"已打开项目：{project.RootPath}（{project.Documents.Count} 份文档）。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "打开项目失败");
            StatusText.Text = $"打开项目失败：{ex.Message}";
        }
    }

    private async Task BindProjectAsync(HtmlProject project, string? preferredDocumentPath = null)
    {
        _project = project;
        _kind = project.Kind;
        _docKinds.Clear();
        foreach (var document in project.Documents)
        {
            _docKinds[document.FilePath] = DetectDocKind(_projects.ReadBody(document.FilePath));
        }
        ApplyKindUi();

        HeaderProjectText.Text = $"{project.Name} · {KindLabel(_kind)}";
        ProjectNameText.Text = project.Name;
        ProjectPathText.Text = project.RootPath;

        // 文档选择优先级：显式指定（上次会话）> project.json 记录的最近文档 > 第一份文档
        var target = preferredDocumentPath is null
            ? null
            : project.Documents.FirstOrDefault(
                d => string.Equals(d.FilePath, preferredDocumentPath, StringComparison.OrdinalIgnoreCase));
        target ??= project.LastDocumentPath is null
            ? null
            : project.Documents.FirstOrDefault(
                d => string.Equals(d.FilePath, project.LastDocumentPath, StringComparison.OrdinalIgnoreCase));
        target ??= project.Documents.FirstOrDefault();

        RefreshDocList(target?.FilePath);
        _currentDocPath = null;
        if (target is not null)
        {
            await LoadDocumentAsync(target);
        }
        else
        {
            await SetEditorHtmlAsync(HtmlProjectService.StarterBody(_kind));
        }

        project.LastDocumentPath = target?.FilePath;
        _projects.SaveManifest(project);
        _projects.SaveSession(project, _currentDocPath);
    }

    private void RefreshDocList(string? selectPath)
    {
        _suppressDocChanged = true;
        DocList.ItemsSource = null;
        DocList.ItemsSource = _project?.Documents;
        if (selectPath is not null && _project is not null)
        {
            DocList.SelectedItem = _project.Documents.FirstOrDefault(
                d => string.Equals(d.FilePath, selectPath, StringComparison.OrdinalIgnoreCase));
        }
        _suppressDocChanged = false;
    }

    private async void OnDocumentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _suppressDocChanged) return;
        if (DocList.SelectedItem is not HtmlProjectDocument doc) return;
        if (string.Equals(doc.FilePath, _currentDocPath, StringComparison.OrdinalIgnoreCase)) return;
        await LoadDocumentAsync(doc);
    }

    private async Task LoadDocumentAsync(HtmlProjectDocument doc)
    {
        await SaveCurrentDocumentAsync(silent: true);
        _currentDocPath = doc.FilePath;
        SaveStateText.Text = $"当前文档：{doc.FilePath}";
        StatusText.Text = $"已打开文档：{doc.FileName}";

        var body = _projects.ReadBody(doc.FilePath);

        // 每份文档按自身类型恢复：先读取类型标记/内容特征，再注入对应的编辑样式。
        var docKind = _docKinds.TryGetValue(doc.FilePath, out var knownKind)
            ? knownKind
            : DetectDocKind(body);
        if (docKind != _kind)
        {
            _kind = docKind;
            ApplyKindUi();
            HeaderProjectText.Text = _project is null
                ? $"未打开项目 · {KindLabel(_kind)}"
                : $"{_project.Name} · {KindLabel(_kind)}";
        }
        body = StripKindMarker(body);

        if (_project is not null)
        {
            var root = _project.RootPath;
            // 打开时也做一次资源本地化：把历史文档里的绝对路径复制进 assets 并改写为相对路径
            var localized = await Task.Run(() => _projects.LocalizeDocumentAssets(root, body));
            if (!string.Equals(localized, body, StringComparison.Ordinal))
            {
                body = localized;
                await _projects.SaveDocumentAsync(doc.FilePath, doc.Title, WithKindMarker(body, _kind), _kind);
                _logger.Information("文档内绝对路径已本地化：{Path}", doc.FilePath);
            }

            // 项目内 assets/ 相对引用展开成 file:// 以便 WebView 预览；保存时再转回相对路径
            body = _projects.ToDisplayHtml(root, body);
            _project.LastDocumentPath = doc.FilePath;
            _projects.SaveManifest(_project);
            _projects.SaveSession(_project, doc.FilePath);
        }
        await SetEditorHtmlAsync(body);
    }

    private async void OnNewDocumentClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_project is null)
            {
                StatusText.Text = "请先新建或打开一个项目，再创建文档。";
                return;
            }

            var title = await PromptTextAsync("新建文档", "文档名称",
                $"{KindDocPrefix(_kind)} {_project.Documents.Count + 1}");
            if (string.IsNullOrWhiteSpace(title)) return;

            await SaveCurrentDocumentAsync(silent: true);
            var doc = _projects.AddDocument(_project, title);
            _docKinds[doc.FilePath] = _kind;
            RefreshDocList(doc.FilePath);
            _currentDocPath = doc.FilePath;
            SaveStateText.Text = $"当前文档：{doc.FilePath}";
            StatusText.Text = $"已新建文档：{doc.FileName}";
            if (_kind == HtmlProjectKind.Spreadsheet)
            {
                await SetEditorHtmlAsync(BuildSheetCanvasBody());
                await SaveCurrentDocumentAsync(silent: true);
            }
            else
            {
                await SetEditorHtmlAsync(_projects.ReadBody(doc.FilePath));
            }
            _projects.SaveSession(_project, doc.FilePath);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "新建文档失败");
            StatusText.Text = $"新建文档失败：{ex.Message}";
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_project is null || string.IsNullOrEmpty(_currentDocPath))
        {
            await SaveAsAsync();
            return;
        }

        await SaveCurrentDocumentAsync(silent: false);
    }

    private async Task SaveCurrentDocumentAsync(bool silent)
    {
        if (string.IsNullOrEmpty(_currentDocPath)) return;
        await CommitSheetEditAsync();
        var (html, _) = await RequestContentAsync();
        if (string.IsNullOrWhiteSpace(html))
        {
            if (!silent) StatusText.Text = "没有可保存的内容。";
            return;
        }
        html = WithKindMarker(html, _kind);

        try
        {
            // 保存前把文档中引用的一切本地文件复制进项目 assets/ 并改写为相对路径，保证项目可整体分发
            if (_project is not null)
            {
                var root = _project.RootPath;
                html = await Task.Run(() => _projects.LocalizeDocumentAssets(root, html));
                _project.LastDocumentPath = _currentDocPath;
                _projects.SaveManifest(_project);
                _projects.SaveSession(_project, _currentDocPath);
            }

            var title = Path.GetFileNameWithoutExtension(_currentDocPath);
            await _projects.SaveDocumentAsync(_currentDocPath, title, html, _kind);
            SaveStateText.Text = $"已保存：{_currentDocPath}（{DateTime.Now:HH:mm:ss}）";
            if (!silent) StatusText.Text = $"已保存到：{_currentDocPath}";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "保存文档失败");
            if (!silent) StatusText.Text = $"保存失败：{ex.Message}";
        }
    }

    private async void OnSaveAsClick(object sender, RoutedEventArgs e) => await SaveAsAsync();

    private async Task SaveAsAsync()
    {
        try
        {
            await CommitSheetEditAsync();
            var (html, _) = await RequestContentAsync();
            if (string.IsNullOrWhiteSpace(html))
            {
                StatusText.Text = "没有可保存的内容。";
                return;
            }
            html = WithKindMarker(html, _kind);

            var suggested = string.IsNullOrEmpty(_currentDocPath)
                ? $"document-{DateTime.Now:yyyyMMdd-HHmmss}"
                : Path.GetFileNameWithoutExtension(_currentDocPath);
            var path = await PickSaveAsync("HTML 网页", ".html", suggested);
            if (path is null) return;

            if (_project is not null)
            {
                var root = _project.RootPath;
                html = await Task.Run(() => _projects.LocalizeDocumentAssets(root, html));
            }

            await _projects.SaveDocumentAsync(path, Path.GetFileNameWithoutExtension(path), html, _kind);
            SaveStateText.Text = $"已另存为：{path}";
            StatusText.Text = $"已另存为：{path}";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "另存为失败");
            StatusText.Text = $"另存为失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 能力集切换：只切换工具分组与编辑器样式，绝不把当前文档改成另一种排版。
    /// 项目已打开且目标类型不同时，需确认后新建一份目标类型文档（原文档保持不变）。
    /// </summary>
    private async void OnKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _suppressKindChanged) return;
        var index = KindChoices.SelectedIndex;
        if (index < 0) return;

        var requested = (HtmlProjectKind)index;
        if (requested == _kind)
        {
            UpdateToolPanels();
            return;
        }

        if (_project is null)
        {
            var (currentHtml, _) = await RequestContentAsync();
            _scratchDocuments[_kind] = currentHtml;
            _kind = requested;
            ApplyKindUi();
            var nextHtml = _scratchDocuments.TryGetValue(requested, out var scratch) ? scratch
                : requested == HtmlProjectKind.Spreadsheet ? BuildSheetCanvasBody() : HtmlProjectService.StarterBody(requested);
            await SetEditorHtmlAsync(nextHtml);
            StatusText.Text = $"已切换到{KindLabel(_kind)}，不同类型草稿分别保留；请保存或创建项目以持久化。";
            return;
        }

        var confirm = new ContentDialog
        {
            Title = "切换能力集",
            Content = new TextBlock
            {
                Text = $"当前项目类型为「{KindLabel(_kind)}」，切换到「{KindLabel(requested)}」"
                       + $"需要新建一份{KindLabel(requested)}类型文档，是否新建？",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "新建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            RevertKindSelection();
            return;
        }

        await CreateDocumentOfKindAsync(requested);
    }

    /// <summary>取消切换时把单选状态还原到当前文档类型，不触碰任何内容。</summary>
    private void RevertKindSelection()
    {
        _suppressKindChanged = true;
        KindChoices.SelectedIndex = (int)_kind;
        _suppressKindChanged = false;
        UpdateToolPanels();
        SyncOfficeWorkspaceUi();
        StatusText.Text = $"仍使用「{KindLabel(_kind)}」能力集，文档未改动。";
    }

    /// <summary>按用户确认的类型新建一份文档；旧文档先按自身类型保存，内容与排版保持不变。</summary>
    private async Task CreateDocumentOfKindAsync(HtmlProjectKind kind)
    {
        if (_project is null) return;
        try
        {
            await SaveCurrentDocumentAsync(silent: true);

            var title = await PromptTextAsync("新建文档", "文档名称",
                $"{KindDocPrefix(kind)} {_project.Documents.Count + 1}");
            if (string.IsNullOrWhiteSpace(title))
            {
                RevertKindSelection();
                return;
            }

            _kind = kind;
            _project.Kind = kind;
            _projects.SaveManifest(_project);

            var doc = _projects.AddDocument(_project, title);
            _docKinds[doc.FilePath] = kind;
            RefreshDocList(doc.FilePath);
            _currentDocPath = doc.FilePath;
            SaveStateText.Text = $"当前文档：{doc.FilePath}";

            var body = kind == HtmlProjectKind.Spreadsheet
                ? BuildSheetCanvasBody()
                : _projects.ReadBody(doc.FilePath);
            await SetEditorHtmlAsync(body);
            if (kind == HtmlProjectKind.Spreadsheet)
            {
                await SaveCurrentDocumentAsync(silent: true);
            }

            ApplyKindUi();
            SyncPptxUi();
            HeaderProjectText.Text = $"{_project.Name} · {KindLabel(_kind)}";
            _projects.SaveSession(_project, doc.FilePath);
            StatusText.Text = $"已新建{KindLabel(kind)}类型文档：{doc.FileName}（原文档保持不变）。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "按能力集新建文档失败");
            StatusText.Text = $"新建文档失败：{ex.Message}";
            RevertKindSelection();
        }
    }

    private void ApplyKindUi()
    {
        _suppressKindChanged = true;
        KindChoices.SelectedIndex = (int)_kind;
        _suppressKindChanged = false;
        UpdateToolPanels();
        SyncOfficeWorkspaceUi();
        SyncPptxUi();
    }

    private void UpdateToolPanels()
    {
        SheetTools.Visibility = _kind == HtmlProjectKind.Spreadsheet ? Visibility.Visible : Visibility.Collapsed;
        DeckTools.Visibility = _kind == HtmlProjectKind.Presentation ? Visibility.Visible : Visibility.Collapsed;
        DocTools.Visibility = _kind == HtmlProjectKind.Document ? Visibility.Visible : Visibility.Collapsed;
        ToolGroupTitle.Text = _kind switch
        {
            HtmlProjectKind.Spreadsheet => "表格工具（xlsx 能力集）",
            HtmlProjectKind.Presentation => "演示工具（pptx 能力集）",
            _ => "文档工具（docx 能力集）",
        };
    }

    /// <summary>空网格画布正文：xlsx 文档首次创建时使用，单元格由注入脚本按需生成。</summary>
    private static string BuildSheetCanvasBody() => "<div class=\"hv-sheet-canvas\" data-hv-sheet=\"1\"></div>";

    private static string KindKey(HtmlProjectKind kind) => kind switch
    {
        HtmlProjectKind.Spreadsheet => "spreadsheet",
        HtmlProjectKind.Presentation => "presentation",
        _ => "document",
    };

    /// <summary>读取正文中的类型标记；没有标记时返回 null。</summary>
    private static HtmlProjectKind? ReadKindMarker(string html)
    {
        var match = KindMarkerRegex.Match(html ?? string.Empty);
        if (!match.Success) return null;
        return match.Groups["kind"].Value.ToLowerInvariant() switch
        {
            "spreadsheet" => HtmlProjectKind.Spreadsheet,
            "presentation" => HtmlProjectKind.Presentation,
            "document" => HtmlProjectKind.Document,
            _ => null,
        };
    }

    private static string StripKindMarker(string html) => KindMarkerRegex.Replace(html ?? string.Empty, string.Empty);

    /// <summary>保存前写入当前文档类型标记，混用能力集时仍能正确恢复各自排版。</summary>
    private static string WithKindMarker(string html, HtmlProjectKind kind)
        => $"<!--hv-kind:{KindKey(kind)}-->" + StripKindMarker(html);

    /// <summary>优先使用正文标记判断文档类型，其次按内容特征，最后回退到项目类型。</summary>
    private HtmlProjectKind DetectDocKind(string body)
    {
        var marker = ReadKindMarker(body);
        if (marker is not null) return marker.Value;
        if (body.Contains("class=\"slide", StringComparison.OrdinalIgnoreCase))
        {
            return HtmlProjectKind.Presentation;
        }
        if (body.Contains("data-hv-sheet", StringComparison.OrdinalIgnoreCase)
            || body.Contains("hv-sheet-canvas", StringComparison.OrdinalIgnoreCase))
        {
            return HtmlProjectKind.Spreadsheet;
        }
        return _project?.Kind ?? HtmlProjectKind.Document;
    }

    /// <summary>把当前文档类型对应的编辑样式注入编辑器（docx 纸张 / pptx 16:9 / xlsx 网格画布）。</summary>
    private async Task ApplyKindModeAsync()
    {
        if (!_webReady || !_helperReady || Editor.CoreWebView2 is null) return;
        await RunScriptAsync("window.__hvKind && window.__hvKind.apply("
                             + JsonSerializer.Serialize(KindKey(_kind)) + ");");
        await RunScriptAsync("window.__officeWorkspace && window.__officeWorkspace.setMode("
                             + JsonSerializer.Serialize(KindKey(_kind)) + ");");
        RequestRefit();
    }

    /// <summary>保存前结束 xlsx 单元格编辑，避免把 contenteditable 状态写进文档。</summary>
    private async Task CommitSheetEditAsync()
    {
        if (_kind != HtmlProjectKind.Spreadsheet || !_webReady || !_helperReady) return;
        await RunScriptAsync("window.__hvSheet && window.__hvSheet.commit();");
    }

    private void OnSampleClick(object sender, RoutedEventArgs e)
    {
        _ = ApplySampleAsync();
    }

    private async Task ApplySampleAsync()
    {
        if (_kind == HtmlProjectKind.Spreadsheet)
        {
            await SetEditorHtmlAsync(BuildSheetCanvasBody());
        }
        else
        {
            await SetEditorHtmlAsync(HtmlProjectService.StarterBody(_kind));
        }
        StatusText.Text = "已插入当前类型的示例内容。";
    }

    private static string KindLabel(HtmlProjectKind kind) => kind switch
    {
        HtmlProjectKind.Spreadsheet => "电子表格",
        HtmlProjectKind.Presentation => "演示文稿",
        _ => "文档",
    };

    private static string KindDocPrefix(HtmlProjectKind kind) => kind switch
    {
        HtmlProjectKind.Spreadsheet => "表格",
        HtmlProjectKind.Presentation => "幻灯片",
        _ => "文档",
    };

    // ==================== 选择器 / 输入框 ====================

    private async Task<string?> PickFolderAsync(string title)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add("*");
        picker.SettingsIdentifier = "HtmlEditorProjectFolder";
        picker.CommitButtonText = "选择此文件夹";
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private async Task<string?> PromptTextAsync(string title, string header, string initial)
    {
        var box = new TextBox { Header = header, Text = initial };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text?.Trim() : null;
    }

    private async Task<string?> PickSaveAsync(string typeName, string ext, string? suggestedName = null)
    {
        var picker = new FileSavePicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeChoices.Add(typeName, new[] { ext });
        picker.SuggestedFileName = suggestedName ?? $"document-{DateTime.Now:yyyyMMdd-HHmmss}";
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    private void ShowBusy(bool busy, string status)
    {
        BusyRing.IsActive = busy;
        StatusText.Text = status;
    }

    /// <summary>刷新工具栏中的 BetterOffice 只读状态（未安装 / 已就绪 + 版本）。</summary>
    private void RefreshOfficeEngineStatus()
    {
        try
        {
            var probe = _officeRoundTrip.Probe();
            OfficeEngineStatusText.Text = probe.IsAvailable
                ? "DOCX / PPTX：C# 原生 · XLSX 扩展就绪"
                : "DOCX / PPTX：C# 原生 · XLSX 扩展未安装";
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "刷新 BetterOffice 状态失败");
            OfficeEngineStatusText.Text = "BetterOffice：探测失败";
        }
    }

    private static string OfficeStatusLabel(OfficeRoundTripStatus status) => status switch
    {
        OfficeRoundTripStatus.Available => "已就绪",
        OfficeRoundTripStatus.Incomplete => "安装不完整",
        _ => "未安装",
    };

    // ==================== 表格工具 ====================

    private async void OnSheetInsertTableClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.insertTable();");

    private async void OnSheetRowClick(object sender, RoutedEventArgs e)
    {
        var below = sender is FrameworkElement { Tag: "below" };
        await RunScriptAsync($"__hv.insertRow({(below ? "true" : "false")});");
    }

    private async void OnSheetDeleteRowClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.deleteRow();");

    private async void OnSheetColClick(object sender, RoutedEventArgs e)
    {
        var right = sender is FrameworkElement { Tag: "right" };
        await RunScriptAsync($"__hv.insertCol({(right ? "true" : "false")});");
    }

    private async void OnSheetDeleteColClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.deleteCol();");

    private async void OnSheetMergeClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.mergeRight();");

    private async void OnSheetUnmergeClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.unmerge();");

    private async void OnSheetHeaderClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.boldRow();");

    private async void OnSheetCellColorClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.cellBackground();");

    private async void OnSheetSumClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.sumColumn();");

    private async void OnSheetChartClick(object sender, RoutedEventArgs e)
        => await InsertSnippetAsync(BuildChartSnippet("bar", ChartJsUrl));

    // ==================== xlsx 画布 / 框线面板 ====================

    /// <summary>网格显隐：只影响画布背景，不改动任何单元格内容。</summary>
    private async void OnSheetGridToggleClick(object sender, RoutedEventArgs e)
    {
        var visible = (sender as ToggleButton)?.IsChecked == true;
        await RunScriptAsync($"window.__hvSheet && window.__hvSheet.setGrid({(visible ? "true" : "false")});");
    }

    private async void OnSheetAlignClick(object sender, RoutedEventArgs e)
    {
        var align = (sender as FrameworkElement)?.Tag as string ?? "left";
        await RunScriptAsync($"window.__hvSheet && window.__hvSheet.align({JsonSerializer.Serialize(align)});");
    }

    private async void OnSheetNumberFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || !_helperReady || SheetNumberFormatBox.SelectedIndex < 0) return;
        var format = SheetNumberFormatBox.SelectedIndex == 0 ? "text" : "general";
        await RunScriptAsync($"window.__hvSheet && window.__hvSheet.numberFormat({JsonSerializer.Serialize(format)});");
    }

    /// <summary>打开「表格框线」面板（xlsx 单元格与 docx 表格共用）。</summary>
    private void OnOpenBorderPanelClick(object sender, RoutedEventArgs e) => OpenPptxTools("border");

    /// <summary>把线型 / 颜色 / 作用范围应用到 xlsx 选区或 docx 表格选中区域。</summary>
    private async void OnApplyBorderClick(object sender, RoutedEventArgs e)
    {
        var scope = (sender as FrameworkElement)?.Tag as string ?? "all";
        var style = (BorderLineBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "thin";
        var color = BorderColorPicker.Color;
        var hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        await RunScriptAsync(
            $"window.__hvSheet && window.__hvSheet.applyBorder("
            + $"{JsonSerializer.Serialize(style)}, {JsonSerializer.Serialize(hex)}, {JsonSerializer.Serialize(scope)});");
    }

    // ==================== 演示工具 ====================

    private async void OnDeckSlideClick(object sender, RoutedEventArgs e)
    {
        var layout = (sender as FrameworkElement)?.Tag as string ?? "content";
        // 页内模态框确认后，JS 会回传 slides-changed（含最新页索引），由 OnWebMessage 刷新缩略图。
        // 这里不再立即刷新，避免“弹窗还没确认就抓图”导致缩略图与正文不同步。
        var anchor = _pptxActiveIndex;
        await RunScriptAsync($"__hv.newSlide({JsonSerializer.Serialize(layout)}, {anchor});");
        StatusText.Text = "请在页内窗口中输入标题，确定后自动插入幻灯片。";
    }

    private async void OnDeckMediaClick(object sender, RoutedEventArgs e)
    {
        var kind = (sender as FrameworkElement)?.Tag as string ?? "image";
        await HandlePickMediaAsync(kind);
    }

    private async void OnDeckFrameClick(object sender, RoutedEventArgs e)
        => await InsertWebPageAsync();

    private async void OnDeckNotesClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.addNotes();");

    private async void OnDeckBackgroundClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.slideBackground();");

    // ==================== 文档工具 ====================

    private async void OnDocBlockClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || tag.Length == 0) return;
        await RunScriptAsync($"__hv.block({JsonSerializer.Serialize(tag)});");
    }

    private async void OnDocCommandClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name } || name.Length == 0) return;
        await RunScriptAsync($"__hv.cmd({JsonSerializer.Serialize(name)});");
    }

    private async void OnDocTableClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.insertTable();");

    private async void OnDocLinkClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("__hv.link();");

    private async void OnDocImageClick(object sender, RoutedEventArgs e)
        => await HandlePickMediaAsync("image");

    private async void OnAiRewriteClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("askAi('rewrite');");

    private async void OnAiContinueClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("askAi('continue');");

    private async void OnAiPolishClick(object sender, RoutedEventArgs e)
        => await RunScriptAsync("askAi('polish');");

    // ==================== AI 生成幻灯片（结构化大纲） ====================

    /// <summary>
    /// 「AI 生成幻灯片」：主题 + 页数 + 模型 → 按 JSON Schema 生成并自动重试 → 预览 → 全部插入。
    /// （入口在顶部主操作条，不遮挡画布。）
    /// </summary>
    private async void OnAiGenerateSlidesClick(object sender, RoutedEventArgs e)
    {
        if (_slidesAiBusy) return;
        if (!_webReady || Editor.CoreWebView2 is null)
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再生成幻灯片。";
            return;
        }
        if (XamlRoot is null) return;

        try
        {
            var picker = App.Services.GetRequiredService<AiModelPickerViewModel>();
            var service = App.Services.GetRequiredService<ISlidesAiService>();
            var local = App.Services.GetRequiredService<IOllamaService>();

            // 复用全局厂商/模型选择器；本地档案尚未拉到候选时回退到本机模型目录。
            var models = picker.Models.ToList();
            if (models.Count == 0 && (picker.IsLocal || (picker.EffectiveProfile?.NoKeyRequired ?? false)))
            {
                try
                {
                    models = (await local.ListModelsAsync()).ToList();
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "读取本机模型列表失败");
                }
            }

            var topicBox = new TextBox
            {
                Header = "演示主题",
                PlaceholderText = "例如：面向高中生的量子计算入门",
                MinWidth = 360,
                TextWrapping = TextWrapping.Wrap,
            };
            var countBox = new NumberBox
            {
                Header = "页数（1–20）",
                Minimum = 1,
                Maximum = 20,
                Value = 6,
                SmallChange = 1,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            };
            var modelBox = new ComboBox
            {
                Header = "模型",
                MinWidth = 360,
                IsEditable = true,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            foreach (var item in models) modelBox.Items.Add(item);
            var defaultModel = picker.EffectiveModel;
            if (string.IsNullOrWhiteSpace(defaultModel) && models.Count > 0) defaultModel = models[0];
            modelBox.Text = defaultModel;

            var hint = new TextBlock
            {
                Text = models.Count == 0 && string.IsNullOrWhiteSpace(defaultModel)
                    ? "请先在设置里配置模型（设置 → AI API 配置）。"
                    : $"当前提供商：{picker.EffectiveProfile?.DisplayName ?? "未选择"}"
                      + (models.Count == 0 ? "（暂无候选列表，可直接填写模型名）" : string.Empty),
                FontSize = 11,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 400,
            };
            var progress = new ProgressBar
            {
                IsIndeterminate = true,
                Visibility = Visibility.Collapsed,
            };
            var status = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Visibility = Visibility.Collapsed,
            };

            var panel = new StackPanel { Spacing = 10, MinWidth = 360, MaxWidth = 420 };
            panel.Children.Add(topicBox);
            panel.Children.Add(countBox);
            panel.Children.Add(modelBox);
            panel.Children.Add(hint);
            panel.Children.Add(progress);
            panel.Children.Add(status);

            var dialog = new ContentDialog
            {
                Title = "AI 生成幻灯片",
                Content = new ScrollViewer
                {
                    Content = panel,
                    MaxHeight = 460,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                },
                PrimaryButtonText = "生成",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };

            SlideOutline? outline = null;
            string? failure = null;
            string? rawOutput = null;

            dialog.CloseButtonClick += (_, _) => _slidesAiCts?.Cancel();
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                if (_slidesAiBusy)
                {
                    args.Cancel = true;
                    return;
                }

                var topic = (topicBox.Text ?? string.Empty).Trim();
                var model = (modelBox.Text ?? string.Empty).Trim();
                if (topic.Length == 0)
                {
                    args.Cancel = true;
                    status.Text = "请输入演示主题。";
                    status.Visibility = Visibility.Visible;
                    topicBox.Focus(FocusState.Programmatic);
                    return;
                }
                if (models.Count == 0 && model.Length == 0)
                {
                    args.Cancel = true;
                    status.Text = "请先在设置里配置模型。";
                    status.Visibility = Visibility.Visible;
                    return;
                }

                // 保持对话框打开，完成后手动 Hide；期间可点「取消」中止请求。
                args.Cancel = true;
                _slidesAiBusy = true;
                using var cts = new CancellationTokenSource();
                _slidesAiCts = cts;
                var count = double.IsNaN(countBox.Value)
                    ? 6
                    : (int)Math.Clamp(Math.Round(countBox.Value), 1, 20);

                progress.Visibility = Visibility.Visible;
                status.Text = "正在请求模型（输出不合规会自动重试，最多 3 次）…";
                status.Visibility = Visibility.Visible;
                topicBox.IsEnabled = false;
                countBox.IsEnabled = false;
                modelBox.IsEnabled = false;
                var closed = false;

                try
                {
                    outline = await service.GenerateOutlineAsync(
                        topic, count, model.Length == 0 ? null : model, cts.Token);
                    closed = true;
                    dialog.Hide();
                }
                catch (OperationCanceledException)
                {
                    status.Text = "已取消生成。";
                    status.Visibility = Visibility.Visible;
                }
                catch (SlidesAiException ex)
                {
                    failure = ex.Message;
                    rawOutput = ex.RawOutput;
                    closed = true;
                    dialog.Hide();
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "AI 生成幻灯片失败");
                    failure = $"生成失败：{ex.Message}";
                    closed = true;
                    dialog.Hide();
                }
                finally
                {
                    _slidesAiBusy = false;
                    _slidesAiCts = null;
                    progress.Visibility = Visibility.Collapsed;
                    if (!closed)
                    {
                        topicBox.IsEnabled = true;
                        countBox.IsEnabled = true;
                        modelBox.IsEnabled = true;
                    }
                }
            };

            await dialog.ShowAsync();
            // 上一对话框关闭动画尚未结束时立刻弹新对话框会被 WinUI 拒绝，留一点间隔。
            await Task.Delay(50);

            if (outline is not null)
            {
                await ShowSlideOutlinePreviewAsync(outline);
            }
            else if (failure is not null)
            {
                await ShowSlidesAiFailureAsync(failure, rawOutput);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "打开 AI 生成幻灯片对话框失败");
            StatusText.Text = $"AI 生成幻灯片失败：{ex.Message}";
        }
    }

    /// <summary>生成结果预览：列出每页标题与要点条数，确认后一次性插入。</summary>
    private async Task ShowSlideOutlinePreviewAsync(SlideOutline outline)
    {
        var header = new TextBlock
        {
            Text = outline.Title,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var summary = new TextBlock
        {
            Text = $"共 {outline.Slides.Count} 页；确认后插入当前页之后，并跳转到第一张新页。",
            FontSize = 11,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
        };

        var itemsPanel = new StackPanel { Spacing = 4 };
        for (var i = 0; i < outline.Slides.Count; i++)
        {
            var slide = outline.Slides[i];
            itemsPanel.Children.Add(new TextBlock
            {
                Text = $"{i + 1}. {slide.Title}（{slide.Bullets.Count} 条要点）",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        var listScroll = new ScrollViewer
        {
            Content = itemsPanel,
            MaxHeight = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        var panel = new StackPanel { Spacing = 8, MinWidth = 380, MaxWidth = 460 };
        panel.Children.Add(header);
        panel.Children.Add(summary);
        panel.Children.Add(listScroll);

        var dialog = new ContentDialog
        {
            Title = "预览：AI 生成大纲",
            Content = panel,
            PrimaryButtonText = "全部插入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await InsertSlideOutlineAsync(outline.Slides);
    }

    /// <summary>把大纲一次性写入编辑器（__hv.insertSlideData），刷新缩略图并跳到第一张新页。</summary>
    private async Task InsertSlideOutlineAsync(IReadOnlyList<SlideOutlineItem> slides)
    {
        if (slides.Count == 0) return;
        if (!_webReady || Editor.CoreWebView2 is null)
        {
            StatusText.Text = "编辑器尚未就绪，无法插入幻灯片。";
            return;
        }

        try
        {
            var payload = JsonSerializer.Serialize(slides
                .Select(s => new { title = s.Title, bullets = s.Bullets, notes = s.Notes })
                .ToArray());
            var raw = await Editor.CoreWebView2.ExecuteScriptAsync(
                $"window.__hv && __hv.insertSlideData ? __hv.insertSlideData({payload}) : null");
            var (firstIndex, count) = ParseInsertSlideResult(raw);
            if (count <= 0)
            {
                StatusText.Text = "插入失败：编辑器未返回插入结果。";
                return;
            }

            StatusText.Text = $"已插入 {count} 页 AI 幻灯片（从第 {firstIndex + 1} 页开始）。";
            _logger.Information("AI 幻灯片已插入：{Count} 页，起始页={FirstIndex}", count, firstIndex + 1);

            await RefreshSlideThumbsAsync();
            if (firstIndex >= 0)
            {
                await RunScriptAsync(
                    $"window.__hvx && __hvx.goto ? __hvx.goto({firstIndex}, true) : __hv.selectPage({firstIndex});");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "插入 AI 幻灯片失败");
            StatusText.Text = $"插入 AI 幻灯片失败：{ex.Message}";
        }
    }

    /// <summary>解析 __hv.insertSlideData 的返回值（ExecuteScriptAsync 返回 JSON 文本）。</summary>
    private static (int FirstIndex, int Count) ParseInsertSlideResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null") return (-1, 0);
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                return ParseInsertSlideResult(root.GetString());
            }
            if (root.ValueKind != JsonValueKind.Object) return (-1, 0);

            var first = root.TryGetProperty("firstIndex", out var f) && f.ValueKind == JsonValueKind.Number
                ? f.GetInt32()
                : -1;
            var count = root.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number
                ? c.GetInt32()
                : 0;
            return (first, count);
        }
        catch (JsonException)
        {
            return (-1, 0);
        }
    }

    /// <summary>失败提示：说明已自动重试 3 次，并提供「查看原始输出」只读文本框。</summary>
    private async Task ShowSlidesAiFailureAsync(string message, string? rawOutput)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 360, MaxWidth = 440 };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        });
        if (!string.IsNullOrWhiteSpace(rawOutput))
        {
            panel.Children.Add(new TextBlock
            {
                Text = "可点击下方「查看原始输出」，检查模型最后一次返回的内容。",
                FontSize = 11,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var dialog = new ContentDialog
        {
            Title = "AI 生成失败",
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (!string.IsNullOrWhiteSpace(rawOutput)) dialog.PrimaryButtonText = "查看原始输出";

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(rawOutput))
        {
            await Task.Delay(50);
            await ShowSlidesAiRawOutputAsync(rawOutput);
        }
    }

    /// <summary>只读展示模型最后一次原始输出。</summary>
    private async Task ShowSlidesAiRawOutputAsync(string rawOutput)
    {
        var box = new TextBox
        {
            Text = rawOutput,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            MinWidth = 360,
            MaxWidth = 640,
            Height = 320,
        };

        var dialog = new ContentDialog
        {
            Title = "模型原始输出",
            Content = box,
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot,
        };
        await dialog.ShowAsync();
    }

    // ==================== 交互组件（外链 JS 库） ====================

    private async void OnInsertWidgetClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var presets = new[] { "Chart.js · 柱状图", "Chart.js · 折线图", "anime.js · 动画", "自定义脚本库" };
            var presetBox = new ComboBox { Header = "交互组件", MinWidth = 320 };
            foreach (var preset in presets) presetBox.Items.Add(preset);
            presetBox.SelectedIndex = 0;

            var urlBox = new TextBox
            {
                Header = "CDN 脚本地址（导出 HTML 中的 <script src>）",
                Text = ChartJsUrl,
                MinWidth = 320,
            };
            var hint = new TextBlock
            {
                Text = "组件以 <script src> 外链库 + 内联初始化脚本写入正文；导出的 HTML 单独打开即可运行（需联网加载 CDN）。",
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 360,
            };
            presetBox.SelectionChanged += (_, _) =>
            {
                urlBox.Text = presetBox.SelectedIndex switch
                {
                    0 or 1 => ChartJsUrl,
                    2 => AnimeJsUrl,
                    _ => urlBox.Text,
                };
            };

            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(presetBox);
            panel.Children.Add(urlBox);
            panel.Children.Add(hint);

            var dialog = new ContentDialog
            {
                Title = "插入脚本 / 交互组件",
                Content = panel,
                PrimaryButtonText = "插入",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var snippet = presetBox.SelectedIndex switch
            {
                0 => BuildChartSnippet("bar", urlBox.Text),
                1 => BuildChartSnippet("line", urlBox.Text),
                2 => BuildAnimeSnippet(urlBox.Text),
                _ => BuildCustomSnippet(urlBox.Text),
            };
            await InsertSnippetAsync(snippet);
            StatusText.Text = "已插入交互组件（导出 HTML 时保留外链脚本引用）。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "插入交互组件失败");
            StatusText.Text = $"插入交互组件失败：{ex.Message}";
        }
    }

    /// <summary>Chart.js 图表组件：外链 CDN + 内联初始化，导出后可独立运行。</summary>
    private static string BuildChartSnippet(string chartType, string? scriptUrl)
    {
        var url = string.IsNullOrWhiteSpace(scriptUrl) ? ChartJsUrl : scriptUrl.Trim();
        var id = "hv" + Guid.NewGuid().ToString("N")[..8];
        var sb = new StringBuilder();
        sb.AppendLine("<div class=\"js-widget\" style=\"max-width:680px;margin:14px 0;padding:10px 12px;border:1px solid #99A3AD;border-radius:10px\">");
        sb.AppendLine("  <canvas id=\"cv-" + id + "\" height=\"240\"></canvas>");
        sb.AppendLine("</div>");
        sb.AppendLine("<script src=\"" + WebUtility.HtmlEncode(url) + "\"></script>");
        sb.AppendLine("<script>");
        sb.AppendLine("(function(){");
        sb.AppendLine("  var cv = document.getElementById('cv-" + id + "');");
        sb.AppendLine("  if (!cv || !window.Chart || cv.__hvBound) return;");
        sb.AppendLine("  cv.__hvBound = true;");
        sb.AppendLine("  new Chart(cv, { type: '" + (chartType == "line" ? "line" : "bar") + "',");
        sb.AppendLine("    data: { labels: ['一季度','二季度','三季度','四季度'],");
        sb.AppendLine("      datasets: [{ label: '销售额（万元）', data: [12, 19, 8, 24], borderWidth: 2, tension: 0.35 }] },");
        sb.AppendLine("    options: { responsive: true, plugins: { legend: { position: 'bottom' } } } });");
        sb.AppendLine("})();");
        sb.AppendLine("</script>");
        sb.AppendLine("<p><br></p>");
        return sb.ToString();
    }

    /// <summary>anime.js 动画组件：外链 CDN + 内联动画脚本。</summary>
    private static string BuildAnimeSnippet(string? scriptUrl)
    {
        var url = string.IsNullOrWhiteSpace(scriptUrl) ? AnimeJsUrl : scriptUrl.Trim();
        var id = "hv" + Guid.NewGuid().ToString("N")[..8];
        var sb = new StringBuilder();
        sb.AppendLine("<div class=\"js-widget\" style=\"margin:14px 0;padding:14px;border:1px solid #99A3AD;border-radius:10px\">");
        sb.AppendLine("  <div id=\"box-" + id + "\" style=\"width:64px;height:64px;border-radius:12px;background:#00C8E0\"></div>");
        sb.AppendLine("  <p style=\"font-size:12px;color:#55606B;margin:10px 0 0\">anime.js 动画示例：方块循环平移 + 旋转。</p>");
        sb.AppendLine("</div>");
        sb.AppendLine("<script src=\"" + WebUtility.HtmlEncode(url) + "\"></script>");
        sb.AppendLine("<script>");
        sb.AppendLine("(function(){");
        sb.AppendLine("  var box = document.getElementById('box-" + id + "');");
        sb.AppendLine("  if (!box || !window.anime || box.__hvBound) return;");
        sb.AppendLine("  box.__hvBound = true;");
        sb.AppendLine("  anime({ targets: box, translateX: [0, 220, 0], rotate: [0, 180, 360],");
        sb.AppendLine("    duration: 2600, loop: true, easing: 'easeInOutQuad' });");
        sb.AppendLine("})();");
        sb.AppendLine("</script>");
        sb.AppendLine("<p><br></p>");
        return sb.ToString();
    }

    /// <summary>自定义 CDN 库：仅插入脚本引用与占位容器。</summary>
    private static string BuildCustomSnippet(string? scriptUrl)
    {
        var url = (scriptUrl ?? string.Empty).Trim();
        var sb = new StringBuilder();
        sb.AppendLine("<div class=\"js-widget\" style=\"margin:14px 0;padding:12px;border:1px dashed #99A3AD;border-radius:10px\">");
        sb.AppendLine("  <p style=\"margin:0;font-size:13px;color:#55606B\">交互组件占位：在此编写依赖该库的 DOM 结构与内联初始化脚本。</p>");
        sb.AppendLine("</div>");
        if (url.Length > 0)
        {
            sb.AppendLine("<script src=\"" + WebUtility.HtmlEncode(url) + "\"></script>");
        }
        sb.AppendLine("<script>");
        sb.AppendLine("/* 在这里编写初始化逻辑，例如 new Lib(document.querySelector('.js-widget')); */");
        sb.AppendLine("</script>");
        sb.AppendLine("<p><br></p>");
        return sb.ToString();
    }

    // ==================== 插入网页 / JS 演示程序 ====================

    /// <summary>
    /// 插入网页：可选择本地 HTML 文件（复制到项目 assets 后以 iframe 内嵌）或输入外链网址。
    /// XAML 绑定命令名：<c>InsertWebPageCommand</c>。
    /// </summary>
    [RelayCommand]
    public async Task InsertWebPageAsync()
    {
        try
        {
            if (_project is null)
            {
                StatusText.Text = "请先新建或打开一个项目：网页文件会复制到项目 assets，保证项目可整体分发。";
                return;
            }

            var modes = new RadioButtons { MaxColumns = 1 };
            modes.Items.Add("选择本地 HTML 文件（复制到项目 assets 并内嵌 iframe）");
            modes.Items.Add("输入网址（外链 iframe，需联网）");
            modes.SelectedIndex = 0;

            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock
            {
                Text = "本地 HTML 会连同项目一起分发；外链网址离线不可用。",
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 360,
            });
            panel.Children.Add(modes);

            var dialog = new ContentDialog
            {
                Title = "插入网页",
                Content = panel,
                PrimaryButtonText = "继续",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            if (modes.SelectedIndex == 1)
            {
                var url = await PromptTextAsync("插入网页", "网址", "https://");
                if (string.IsNullOrWhiteSpace(url) || url.Trim() == "https://") return;
                await InsertSnippetAsync(BuildFrameSnippet(ExpandRemoteUrl(url.Trim())));
                StatusText.Text = "已插入外链网页（需联网，离线分发时不可用）。";
                return;
            }

            var file = await PickOpenFileAsync("选择要插入的 HTML 文件", ".html", ".htm");
            if (file is null) return;

            var relative = await _projects.ImportAssetAsync(_project.RootPath, file);
            await InsertSnippetAsync(BuildFrameSnippet(ToProjectAbsoluteUri(_project.RootPath, relative)));
            SaveStateText.Text = $"网页已本地化：{relative}";
            StatusText.Text = $"已插入网页：{Path.GetFileName(file)}（已复制到项目 {relative}）";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "插入网页失败");
            StatusText.Text = $"插入网页失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 插入 JS 演示程序：支持①单个 .js ②单个 .html ③整个文件夹（自动识别主 HTML）。
    /// 全部复制到 &lt;项目&gt;/assets/js-demo/&lt;名称&gt;/ 并以 iframe 内嵌运行。
    /// XAML 绑定命令名：<c>InsertJsDemoCommand</c>。
    /// </summary>
    [RelayCommand]
    public async Task InsertJsDemoAsync()
    {
        try
        {
            if (_project is null)
            {
                StatusText.Text = "请先新建或打开一个项目：JS 演示程序会复制到项目 assets，保证项目可整体分发。";
                return;
            }

            var modes = new ComboBox { Header = "演示程序来源", MinWidth = 320 };
            modes.Items.Add("单个 JS 文件（自动生成运行页面）");
            modes.Items.Add("单个 HTML 文件");
            modes.Items.Add("文件夹（自动识别主 HTML）");
            modes.SelectedIndex = 0;

            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(modes);
            panel.Children.Add(new TextBlock
            {
                Text = "程序将在嵌入显示区的 iframe 中运行；文件全部复制到项目 assets/js-demo/ 下。",
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 360,
            });

            var dialog = new ContentDialog
            {
                Title = "插入 JS 演示程序",
                Content = panel,
                PrimaryButtonText = "继续",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var root = _project.RootPath;
            switch (modes.SelectedIndex)
            {
                case 1:
                {
                    var file = await PickOpenFileAsync("选择 HTML 文件", ".html", ".htm");
                    if (file is null) return;
                    var demoName = UniqueDemoFolder(root, Path.GetFileNameWithoutExtension(file));
                    var relative = await _projects.ImportAssetAsync(root, file, "js-demo/" + demoName);
                    await FinishJsDemoAsync(relative);
                    return;
                }
                case 2:
                {
                    var folder = await PickFolderAsync("选择 JS 演示程序文件夹");
                    if (folder is null) return;
                    var htmlFiles = HtmlProjectService.FindHtmlFiles(folder);
                    if (htmlFiles.Count == 0)
                    {
                        StatusText.Text = "所选文件夹内没有 HTML 文件，无法识别主页面。";
                        return;
                    }
                    var main = HtmlProjectService.PickMainHtml(folder);
                    if (main is null)
                    {
                        main = await ChooseMainHtmlAsync(htmlFiles);
                        if (main is null) return;
                    }

                    var demoName = UniqueDemoFolder(root, Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
                    var folderRelative = await _projects.ImportAssetFolderAsync(root, folder, "js-demo/" + demoName);
                    var mainRelative = (folderRelative + "/" + Path.GetRelativePath(folder, main).Replace('\\', '/')).TrimStart('/');
                    await FinishJsDemoAsync(mainRelative);
                    return;
                }
                default:
                {
                    var file = await PickOpenFileAsync("选择 JS 文件", ".js", ".mjs");
                    if (file is null) return;
                    var demoName = UniqueDemoFolder(root, Path.GetFileNameWithoutExtension(file));
                    var jsRelative = await _projects.ImportAssetAsync(root, file, "js-demo/" + demoName);
                    // 单 JS 无宿主页面：生成一个可运行的 index.html 包裹
                    var demoDir = Path.Combine(root, Path.GetDirectoryName(jsRelative)?.Replace('/', Path.DirectorySeparatorChar) ?? string.Empty);
                    Directory.CreateDirectory(demoDir);
                    var hostPath = Path.Combine(demoDir, "index.html");
                    if (!File.Exists(hostPath))
                    {
                        await File.WriteAllTextAsync(
                            hostPath,
                            BuildJsDemoHostHtml(demoName, Path.GetFileName(jsRelative)),
                            new UTF8Encoding(false));
                    }
                    await FinishJsDemoAsync((Path.GetDirectoryName(jsRelative) ?? string.Empty).Replace('\\', '/') + "/index.html");
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "插入 JS 演示程序失败");
            StatusText.Text = $"插入 JS 演示程序失败：{ex.Message}";
        }
    }

    private async Task FinishJsDemoAsync(string mainRelative)
    {
        var root = _project!.RootPath;
        await InsertSnippetAsync(BuildFrameSnippet(ToProjectAbsoluteUri(root, mainRelative), "480px"));
        SaveStateText.Text = $"演示程序已本地化：{mainRelative}";
        StatusText.Text = $"已插入 JS 演示程序：{mainRelative}（在嵌入 iframe 中运行）";
    }

    /// <summary>文件夹内存在多个 HTML 时，让用户选择主页面。</summary>
    private async Task<string?> ChooseMainHtmlAsync(System.Collections.Generic.IReadOnlyList<string> files)
    {
        var box = new ComboBox { Header = "主页面 HTML", MinWidth = 320 };
        foreach (var f in files) box.Items.Add(Path.GetFileName(f));
        box.SelectedIndex = 0;

        var dialog = new ContentDialog
        {
            Title = "选择演示程序主页面",
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        var index = box.SelectedIndex;
        return index >= 0 && index < files.Count ? files[index] : null;
    }

    /// <summary>把项目内相对路径转换为 file:// 绝对地址（供 WebView2 编辑区显示）。</summary>
    private static string ToProjectAbsoluteUri(string projectRoot, string relative)
        => new Uri(Path.Combine(projectRoot, relative.Replace('/', Path.DirectorySeparatorChar))).AbsoluteUri;

    private static string ExpandRemoteUrl(string url)
    {
        var text = url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : text;
    }

    /// <summary>内嵌 iframe 演示块：固定 16:9 容器，填满幻灯片内容区；加载失败由页面内脚本显示占位与链接。</summary>
    private static string BuildFrameSnippet(string src, string height = "460px")
    {
        var sb = new StringBuilder();
        sb.AppendLine("<div class=\"html-embed\" style=\"position:relative;width:100%;aspect-ratio:16/9;"
                      + "max-height:100%;border:1px solid #99A3AD;border-radius:10px;"
                      + "overflow:hidden;background:#fff;margin:8px 0\">");
        sb.AppendLine("  <iframe src=\"" + WebUtility.HtmlEncode(src) + "\" loading=\"lazy\""
                      + " style=\"position:absolute;inset:0;width:100%;height:100%;border:0;display:block;"
                      + "background:#fff\" allow=\"autoplay; fullscreen; clipboard-write\"></iframe>");
        sb.AppendLine("</div>");
        sb.AppendLine("<p><br></p>");
        return sb.ToString();
    }

    /// <summary>单个 JS 文件的运行宿主页面：脚本以相对路径引用，随项目一起分发。</summary>
    private static string BuildJsDemoHostHtml(string title, string scriptFileName)
    {
        var safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "JS 演示程序" : title);
        return "<!DOCTYPE html>\n<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
               + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
               + "<title>" + safeTitle + "</title>"
               + "<style>html,body{margin:0;height:100%;background:#fff;color:#111418;"
               + "font-family:'Segoe UI','Microsoft YaHei',sans-serif}#app{min-height:420px;padding:16px}"
               + "canvas{max-width:100%}</style></head><body>"
               + "<div id=\"app\"><canvas id=\"canvas\" width=\"800\" height=\"420\"></canvas></div>"
               + "<script src=\"" + WebUtility.HtmlEncode(scriptFileName) + "\"></script>"
               + "</body></html>";
    }

    /// <summary>在 assets/js-demo 下生成不重名的演示目录名。</summary>
    private static string UniqueDemoFolder(string projectRoot, string? baseName)
    {
        var raw = string.IsNullOrWhiteSpace(baseName) ? "js-demo" : baseName!.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) raw = raw.Replace(c, '_');
        if (raw.Length == 0) raw = "js-demo";
        var candidate = raw;
        var index = 2;
        while (Directory.Exists(Path.Combine(projectRoot, HtmlProjectService.AssetsFolderName, "js-demo", candidate)))
        {
            candidate = $"{raw}-{index++}";
        }
        return candidate;
    }

    /// <summary>通用打开文件选择器（返回绝对路径）。</summary>
    private async Task<string?> PickOpenFileAsync(string title, params string[] extensions)
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SettingsIdentifier = "HtmlEditorOpenFile",
            CommitButtonText = title,
        };
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    // ==================== AI / 媒体 ====================

    private async Task HandleAiAsync(string mode, string text)
    {
        try
        {
            ShowBusy(true, "AI 处理中…");
            var instruction = mode switch
            {
                "rewrite" => "你是中文写作助手。请改写用户给出的片段：保持原意，语言更通顺、书面化，只输出改写后的纯文本（可用简单 Markdown）。",
                "continue" => "你是中文写作助手。请自然地续写下面这段内容（约 200–400 字），只输出续写部分，不要重复原文。",
                _ => "你是中文写作助手。请润色下面的整篇文章：保留原有结构与事实，修正语病、统一文风；只输出润色后的完整正文（可用简单 Markdown）。",
            };
            var result = await _ai.AskAsync(instruction, text);
            Send(new { type = "ai-result", mode, html = AiTextToHtml(result) });
            ShowBusy(false, "AI 结果已应用。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "AI 处理失败");
            Send(new { type = "ai-error", message = ex.Message });
            ShowBusy(false, $"AI 失败：{ex.Message}");
        }
    }

    /// <summary>把 AI 返回的简单 Markdown 转成 HTML 片段。</summary>
    private static string AiTextToHtml(string text)
    {
        var sb = new StringBuilder();
        foreach (var raw in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            var encoded = WebUtility.HtmlEncode(line).Replace("**", string.Empty);
            if (line.StartsWith("### ")) sb.Append($"<h3>{WebUtility.HtmlEncode(line[4..])}</h3>");
            else if (line.StartsWith("## ")) sb.Append($"<h2>{WebUtility.HtmlEncode(line[3..])}</h2>");
            else if (line.StartsWith("# ")) sb.Append($"<h1>{WebUtility.HtmlEncode(line[2..])}</h1>");
            else if (line.StartsWith("- ") || line.StartsWith("* ")) sb.Append($"<p>• {WebUtility.HtmlEncode(line[2..])}</p>");
            else sb.Append($"<p>{encoded}</p>");
        }
        return sb.ToString();
    }

    /// <summary>弹出文件选择器选取媒体（图片/视频/音频），复制进项目 assets 后回传可预览的项目内地址。</summary>
    private async Task HandlePickMediaAsync(string kind)
    {
        try
        {
            if (_project is null)
            {
                StatusText.Text = "请先新建或打开一个项目：插入的多媒体会复制到项目 assets 文件夹，保证项目可整体分发。";
                return;
            }

            var picker = new FileOpenPicker();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            switch (kind)
            {
                case "video":
                    picker.SuggestedStartLocation = PickerLocationId.VideosLibrary;
                    foreach (var e in new[] { ".mp4", ".webm", ".ogg", ".mov", ".m4v" }) picker.FileTypeFilter.Add(e);
                    break;
                case "audio":
                    picker.SuggestedStartLocation = PickerLocationId.MusicLibrary;
                    foreach (var e in new[] { ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".flac" }) picker.FileTypeFilter.Add(e);
                    break;
                default:
                    picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
                    foreach (var e in new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg" }) picker.FileTypeFilter.Add(e);
                    break;
            }
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            // 统一入口：外部文件复制到 <项目>/assets/，文档中只保留相对路径（保存时自动改写）
            var relative = await _projects.ImportAssetAsync(_project.RootPath, file.Path);
            var absolute = Path.Combine(_project.RootPath, relative.Replace('/', Path.DirectorySeparatorChar));
            Send(new { type = "insert-media", kind, src = new Uri(absolute).AbsoluteUri, name = file.Name });
            SaveStateText.Text = $"素材已本地化：{relative}";
            StatusText.Text = $"已插入{KindMediaLabel(kind)}：{file.Name}（已复制到项目 {relative}）";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "选择媒体文件失败");
            StatusText.Text = $"选择媒体失败：{ex.Message}";
        }
    }

    private static string KindMediaLabel(string kind) => kind switch
    {
        "video" => "视频",
        "audio" => "音频",
        _ => "图片",
    };

    // ==================== Office 导入 / 导出（BetterOffice 可用时优先） ====================

    /// <summary>导入 .docx / .pptx / .xlsx：仅在 BetterOffice 就绪时执行，未安装则说明原因。</summary>
    private async void OnImportOfficeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            picker.FileTypeFilter.Add(".docx");
            picker.FileTypeFilter.Add(".pptx");
            picker.FileTypeFilter.Add(".xlsx");
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            await SaveCurrentDocumentAsync(silent: true);
            if (Path.GetExtension(file.Path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                ShowBusy(true, "正在通过可选 Office 扩展导入 XLSX…");
                var sheet = await _officeRoundTrip.ToHtmlAsync(file.Path);
                _kind = HtmlProjectKind.Spreadsheet;
                ApplyKindUi();
                await SetEditorHtmlAsync(sheet);
            }
            else
            {
                ShowBusy(true, $"正在原生导入 {file.Name}…");
                var result = await App.Services.GetRequiredService<OfficeImportService>().ImportAsync(file.Path);
                _kind = result.Kind;
                if (_project is not null)
                {
                    var document = _projects.AddDocument(_project, Path.GetFileNameWithoutExtension(file.Name));
                    _currentDocPath = document.FilePath;
                    _docKinds[document.FilePath] = result.Kind;
                    RefreshDocList(document.FilePath);
                    _project.LastDocumentPath = document.FilePath;
                    _projects.SaveManifest(_project);
                    _projects.SaveSession(_project, document.FilePath);
                }
                else
                {
                    _currentDocPath = null;
                }
                ApplyKindUi();
                await SetEditorHtmlAsync(result.Html);
                await SaveCurrentDocumentAsync(silent: true);
                if (_kind == HtmlProjectKind.Presentation) { await RefreshSlideThumbsAsync(); RequestRefit(); }
                foreach (var warning in result.Warnings) _logger.Warning("Office 导入：{Warning}", warning);
                SaveStateText.Text = string.Join("；", result.Warnings);
            }
            ShowBusy(false, $"已导入 {file.Name}，可继续编辑并导出。");
        }
        catch (OfficeRoundTripUnavailableException ex)
        {
            _logger.Error(ex, "BetterOffice 导入不可用");
            ShowBusy(false, $"导入失败：{ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导入 Office 文件失败");
            ShowBusy(false, $"导入失败：{ex.Message}");
        }
        finally
        {
            RefreshOfficeEngineStatus();
        }
    }

    /// <summary>Word → PPT：按 h1（章节）/ h2（内容页）层级映射为幻灯片，保留列表、表格与图片。</summary>
    private async void OnWordToPptClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            picker.FileTypeFilter.Add(".docx");
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            ShowBusy(true, $"正在解析 {file.Name} 的标题结构…");
            await SaveCurrentDocumentAsync(silent: true);

            var imported = await App.Services.GetRequiredService<OfficeImportService>().ImportAsync(file.Path);
            var docTitle = Path.GetFileNameWithoutExtension(file.Name);
            var mapped = DocxToPptStructureMapper.Map(imported.Html, docTitle);
            if (string.IsNullOrWhiteSpace(mapped.Html) || mapped.SlideCount == 0)
            {
                ShowBusy(false, "未从 Word 中识别到可用内容，未生成幻灯片。");
                return;
            }

            _kind = HtmlProjectKind.Presentation;
            if (_project is not null)
            {
                var document = _projects.AddDocument(_project, docTitle + "（演示）");
                _currentDocPath = document.FilePath;
                _docKinds[document.FilePath] = _kind;
                RefreshDocList(document.FilePath);
                _project.LastDocumentPath = document.FilePath;
                _projects.SaveManifest(_project);
                _projects.SaveSession(_project, document.FilePath);
            }
            else
            {
                _currentDocPath = null;
            }

            ApplyKindUi();
            await SetEditorHtmlAsync(mapped.Html);
            await SaveCurrentDocumentAsync(silent: true);
            await RefreshSlideThumbsAsync();
            RequestRefit();

            var note = mapped.Warnings.Count > 0 ? string.Join("；", mapped.Warnings) : "结构映射完成";
            ShowBusy(false, $"已由 Word 生成 {mapped.SlideCount} 页幻灯片（{note}）。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Word 转 PPT 失败");
            ShowBusy(false, $"Word 转 PPT 失败：{ex.Message}");
        }
    }

    // ==================== 导出 ====================
    private async void OnExportHtmlClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (html, _) = await RequestContentAsync();
            if (string.IsNullOrWhiteSpace(html)) { StatusText.Text = "没有可导出的内容。"; return; }
            var path = await PickSaveAsync("HTML 网页", ".html");
            if (path is null) return;
            await _projects.ExportHtmlAsync(path, WithKindMarker(html, _kind), _kind);
            StatusText.Text = $"已导出 HTML：{path}";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出 HTML 失败");
            StatusText.Text = $"导出失败：{ex.Message}";
        }
    }

    private async void OnExportPdfClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (html, _) = await RequestContentAsync();
            if (string.IsNullOrWhiteSpace(html)) { StatusText.Text = "没有可导出的内容。"; return; }
            var path = await PickSaveAsync("PDF 文档", ".pdf");
            if (path is null) return;
            ShowBusy(true, "正在生成 PDF…");
            var core = Editor.CoreWebView2 ?? throw new InvalidOperationException("编辑器尚未就绪。");
            var settings = core.Environment.CreatePrintSettings();
            settings.ShouldPrintBackgrounds = true;
            settings.ShouldPrintHeaderAndFooter = false;
            settings.MarginTop = settings.MarginBottom = settings.MarginLeft = settings.MarginRight = 0;
            settings.ScaleFactor = 1;
            if (_kind != HtmlProjectKind.Spreadsheet)
            {
                var raw = await core.ExecuteScriptAsync(_kind == HtmlProjectKind.Document
                    ? "window.__officeWorkspace.documentSettings()"
                    : "(function(){var p=document.querySelector('#paper section.slide');return {width:(parseFloat(p?.dataset.hvWidth)||960)*25.4/96,height:(parseFloat(p?.dataset.hvHeight)||540)*25.4/96};})()");
                using var page = JsonDocument.Parse(raw);
                settings.PageWidth = page.RootElement.GetProperty("width").GetDouble() / 25.4;
                settings.PageHeight = page.RootElement.GetProperty("height").GetDouble() / 25.4;
            }
            if (!await core.PrintToPdfAsync(path, settings)) throw new IOException("WebView2 未完成 PDF 输出。");
            ShowBusy(false, $"已导出 PDF：{path}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出 PDF 失败");
            ShowBusy(false, $"导出 PDF 失败：{ex.Message}");
        }
    }

    private async Task<string> CaptureOfficeLayoutAsync()
    {
        var core = Editor.CoreWebView2 ?? throw new InvalidOperationException("编辑器尚未就绪。");
        await core.ExecuteScriptAsync("document.activeElement && document.activeElement.blur();");
        var raw = await core.ExecuteScriptAsync("window.__officeLayout.capture()");
        return JsonSerializer.Deserialize<string>(raw) ?? throw new InvalidOperationException("布局采集未返回内容。");
    }

    private async void OnExportDocxClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (html, _) = await RequestContentAsync();
            if (string.IsNullOrWhiteSpace(html)) { StatusText.Text = "没有可导出的内容。"; return; }
            var path = await PickSaveAsync("Word 文档", ".docx");
            if (path is null) return;

            ShowBusy(true, "正在生成原生 DOCX…");
            var layout = await CaptureOfficeLayoutAsync();
            var result = await App.Services.GetRequiredService<DocxExportService>().ExportAsync(layout,
                _project?.RootPath ?? Path.GetDirectoryName(_currentDocPath) ?? "", path);
            foreach (var warning in result.Warnings) _logger.Warning("DOCX：{Warning}", warning);
            SaveStateText.Text = string.Join("；", result.Warnings);
            ShowBusy(false, $"已导出 DOCX：{path}（{result.Warnings.Count} 条提示）");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出 DOCX 失败");
            ShowBusy(false, $"导出 DOCX 失败：{ex.Message}");
        }
        finally
        {
            RefreshOfficeEngineStatus();
        }
    }

    private async void OnExportPptxClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (html, _) = await RequestContentAsync();
            if (string.IsNullOrWhiteSpace(html)) { StatusText.Text = "没有可导出的内容。"; return; }
            var path = await PickSaveAsync("PowerPoint 演示文稿", ".pptx");
            if (path is null) return;

            try
            {
                ShowBusy(true, "正在生成原生 PPTX…");
                var projectRoot = _project?.RootPath
                                  ?? (string.IsNullOrEmpty(_currentDocPath)
                                      ? string.Empty
                                      : Path.GetDirectoryName(_currentDocPath) ?? string.Empty);
                var layout = await CaptureOfficeLayoutAsync();
                var result = await _pptx.ExportAsync(layout, projectRoot, path);
                foreach (var warning in result.Warnings)
                {
                    _logger.Warning("PPTX 导出警告：{Warning}", warning);
                }
                ShowBusy(false, $"已导出 {result.Slides} 页 / {result.Shapes} 个元素（{result.Warnings.Count} 条警告）");
                return;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "原生 PPTX 导出失败");
                ShowBusy(false, $"PPTX 导出失败：{ex.Message}。原文件未被替换，可使用“导出 HTML”保留交互内容。");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出 PPTX 失败");
            ShowBusy(false, $"导出 PPTX 失败：{ex.Message}");
        }
        finally
        {
            RefreshOfficeEngineStatus();
        }
    }

    /// <summary>
    /// 原 PPTX 导出方式（BetterOffice 优先，未安装时用内置最小 PPTX 写入器）。
    /// 保留为原生导出失败后的次级兜底；仍失败时由调用方回退到 HTML 导出。
    /// </summary>
    private async Task ExportPptxLegacyAsync(string html, string path)
    {
        var probe = _officeRoundTrip.Probe();
        if (probe.IsAvailable)
        {
            var bytes = await _officeRoundTrip.FromHtmlAsync(html, ".pptx");
            await File.WriteAllBytesAsync(path, bytes);
            return;
        }

        _export.ExportPptxFromHtml(html, path);
    }

    /// <summary>导出 .xlsx：当前没有内置实现，仅在 BetterOffice 就绪时提供。</summary>
    private async void OnExportXlsxClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (html, _) = await RequestContentAsync();
            if (string.IsNullOrWhiteSpace(html)) { StatusText.Text = "没有可导出的内容。"; return; }

            var probe = _officeRoundTrip.Probe();
            if (!probe.IsAvailable)
            {
                StatusText.Text = $"BetterOffice {OfficeStatusLabel(probe.Status)}，无法导出 XLSX（无内置 XLSX 导出）。{probe.Message}";
                return;
            }

            var path = await PickSaveAsync("Excel 工作簿", ".xlsx");
            if (path is null) return;

            ShowBusy(true, "正在通过 BetterOffice 生成 XLSX…");
            var bytes = await _officeRoundTrip.FromHtmlAsync(html, ".xlsx");
            await File.WriteAllBytesAsync(path, bytes);
            ShowBusy(false, $"已导出 XLSX（BetterOffice）：{path}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出 XLSX 失败");
            ShowBusy(false, $"导出 XLSX 失败：{ex.Message}");
        }
        finally
        {
            RefreshOfficeEngineStatus();
        }
    }

    private async void OnExportSvgClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (html, _) = await RequestContentAsync();
            if (string.IsNullOrWhiteSpace(html)) { StatusText.Text = "没有可导出的内容。"; return; }
            var path = await PickSaveAsync("SVG 图片", ".svg");
            if (path is null) return;
            await File.WriteAllTextAsync(path, _export.BuildSvgFromHtml(html), new UTF8Encoding(false));
            StatusText.Text = $"已导出 SVG：{path}";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出 SVG 失败");
            StatusText.Text = $"导出失败：{ex.Message}";
        }
    }

    // ==================== 演示文稿 ====================

    /// <summary>演示模式预览：把当前内容按约定切分为幻灯片，加载进应用内全屏播放器覆盖层。</summary>
    private async void OnPreviewDeckClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (html, _) = await RequestContentAsync();
            if (string.IsNullOrWhiteSpace(html)) { StatusText.Text = "没有可预览的内容。"; return; }

            var slides = _presentation.SplitSlides(html);
            var player = _presentation.BuildPlayerHtml(slides, "演示文稿预览");

            // 写入临时文件再导航：file:// 源可正常加载媒体（相对/绝对引用均可）
            var tmpDir = Path.Combine(Path.GetTempPath(), "AI-Tool-Box");
            Directory.CreateDirectory(tmpDir);
            var tmpFile = Path.Combine(tmpDir, $"deck-preview-{Guid.NewGuid():N}.html");
            await File.WriteAllTextAsync(tmpFile, player, new UTF8Encoding(false));

            var env = await WebShell.GetSharedEnvironmentAsync();
            DeckPreviewOverlay.Visibility = Visibility.Visible;
            WebView2Lifecycle.Register(DeckPreview);
            await DeckPreview.EnsureCoreWebView2Async(env);
            _previewReady = true;
            DeckPreview.CoreWebView2.Navigate(new Uri(tmpFile).AbsoluteUri);

            StatusText.Text = $"演示预览中：共 {slides.Count} 页（点击页面前进、方向键翻页、Esc 退出）。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "演示文稿预览失败");
            StatusText.Text = $"预览失败：{ex.Message}";
        }
    }

    /// <summary>退出演示预览：隐藏覆盖层并停播媒体（导航到空白页）。</summary>
    private void OnExitPreviewClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_previewReady && DeckPreview.CoreWebView2 is not null)
            {
                DeckPreview.CoreWebView2.Navigate("about:blank");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "退出预览时停止播放失败");
        }
        DeckPreviewOverlay.Visibility = Visibility.Collapsed;
        StatusText.Text = "已退出演示预览。";
    }

    /// <summary>导出演示文稿 HTML：写便携播放器；含本地媒体时生成同名 .assets 文件夹并复制媒体。</summary>
    private async void OnExportDeckClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (html, _) = await RequestContentAsync();
            if (string.IsNullOrWhiteSpace(html)) { StatusText.Text = "没有可导出的内容。"; return; }
            var path = await PickSaveAsync("演示文稿 HTML", ".html", $"presentation-{DateTime.Now:yyyyMMdd-HHmmss}");
            if (path is null) return;
            ShowBusy(true, "正在生成演示文稿…");
            var result = await _presentation.ExportAsync(html, path, Path.GetFileNameWithoutExtension(path));
            var mediaNote = result.MediaCount > 0
                ? $"，媒体 {result.MediaCount} 个 → {result.AssetFolder}"
                : "，无嵌入媒体";
            ShowBusy(false, $"已导出演示文稿：{result.HtmlPath}（{result.SlideCount} 页{mediaNote}）");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出演示文稿失败");
            ShowBusy(false, $"导出演示文稿失败：{ex.Message}");
        }
    }

    // ==================== 注入编辑器的 JS 辅助层 ====================

    /// <summary>
    /// 类型隔离脚本：docx 纸张 / pptx 16:9 / xlsx 无限网格画布。
    /// 只注入与文档类型相关的样式与交互，绝不把一份文档重排成另一种格式。
    /// </summary>
    private static readonly string KindModeScript = $$"""
(function () {
  if (window.__hvKind) return;

  var CW = {{SheetCellWidth}}, CH = {{SheetCellHeight}};
  var INIT_W = {{SheetInitWidth}}, INIT_H = {{SheetInitHeight}};
  var GROW_W = {{SheetGrowWidth}}, GROW_H = {{SheetGrowHeight}};
  var MINOR = '{{SheetGridMinorColor}}';
  var MAJOR = '{{SheetGridMajorColor}}';

  var sheetActive = false;
  var currentKind = 'document';
  var canvas = null;
  var sheetW = INIT_W, sheetH = INIT_H;
  var editing = null;
  var sel = { r0: 0, c0: 0, r1: 0, c1: 0 };
  var selBox = null, rowHl = null, colHl = null;

  function paperEl() { return document.getElementById('paper'); }
  function wrapEl() { return document.getElementById('wrap'); }

  function post(msg) {
    try {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage({ type: 'hv-status', message: msg });
      }
    } catch (e) { }
  }

  function ensureStyle() {
    if (document.getElementById('hv-sheet-style')) return;
    var st = document.createElement('style');
    st.id = 'hv-sheet-style';
    st.textContent = [
      'html #paper.hv-sheet-mode{max-width:none;width:auto;margin:0;padding:0;border-radius:0;box-shadow:none;background:#fff;}',
      'html #paper.hv-docx-mode{max-width:820px;margin:0 auto;padding:40px 48px;}',
      'html #paper.hv-sheet-mode .hv-sheet-notes{max-width:900px;margin:0 auto;padding:18px 24px;background:#fff;position:relative;z-index:1;}',
      'html #paper .hv-sheet-canvas{position:relative;background-color:#fff;background-image:'
        + 'repeating-linear-gradient(to right,' + MAJOR + ' 0,' + MAJOR + ' 1px,transparent 1px,transparent ' + (CW * 5) + 'px),'
        + 'repeating-linear-gradient(to bottom,' + MAJOR + ' 0,' + MAJOR + ' 1px,transparent 1px,transparent ' + (CH * 5) + 'px),'
        + 'repeating-linear-gradient(to right,' + MINOR + ' 0,' + MINOR + ' 1px,transparent 1px,transparent ' + CW + 'px),'
        + 'repeating-linear-gradient(to bottom,' + MINOR + ' 0,' + MINOR + ' 1px,transparent 1px,transparent ' + CH + 'px);}',
      'html #paper .hv-sheet-canvas.hv-grid-off{background-image:none!important;}',
      'html #paper .hv-cell{position:absolute;box-sizing:border-box;z-index:2;display:flex;align-items:center;padding:0 6px;'
        + 'font:13px/' + CH + 'px "Segoe UI","Microsoft YaHei",sans-serif;white-space:nowrap;overflow:hidden;color:#111418;cursor:cell;}',
      'html #paper .hv-cell[data-fmt="general"]{justify-content:flex-end;}',
      'html #paper .hv-cell[contenteditable="true"]{display:block;white-space:pre;overflow:visible;height:auto!important;min-height:' + CH + 'px;'
        + 'padding:2px 6px;background:#fff;outline:2px solid #0078D4;z-index:30;box-shadow:0 2px 10px rgba(0,0,0,.2);}',
      '#hv-sheet-sel{position:fixed;display:none;pointer-events:none;border:2px solid #0078D4;box-sizing:border-box;z-index:9990;}',
      '#hv-sheet-row,#hv-sheet-col{position:fixed;display:none;pointer-events:none;background:rgba(0,120,212,.08);z-index:9989;}'
    ].join('');
    (document.head || document.documentElement).appendChild(st);
  }

  function ensureOverlays() {
    if (!selBox || !selBox.isConnected) {
      selBox = document.createElement('div');
      selBox.id = 'hv-sheet-sel';
      document.body.appendChild(selBox);
    }
    if (!rowHl || !rowHl.isConnected) {
      rowHl = document.createElement('div');
      rowHl.id = 'hv-sheet-row';
      document.body.appendChild(rowHl);
    }
    if (!colHl || !colHl.isConnected) {
      colHl = document.createElement('div');
      colHl.id = 'hv-sheet-col';
      document.body.appendChild(colHl);
    }
  }

  function hideSel() {
    if (selBox) selBox.style.display = 'none';
    if (rowHl) rowHl.style.display = 'none';
    if (colHl) colHl.style.display = 'none';
  }

  function applySize() {
    if (!canvas) return;
    canvas.style.width = sheetW + 'px';
    canvas.style.height = sheetH + 'px';
    canvas.setAttribute('data-w', sheetW);
    canvas.setAttribute('data-h', sheetH);
  }

  function growTo(w, h) {
    sheetW = Math.max(sheetW, w);
    sheetH = Math.max(sheetH, h);
    applySize();
  }

  function ensureCanvasCovers(r, c) {
    while ((c + 2) * CW > sheetW) sheetW += GROW_W;
    while ((r + 2) * CH > sheetH) sheetH += GROW_H;
    applySize();
  }

  function createCell(r, c, text) {
    if (!canvas) return null;
    var el = document.createElement('div');
    el.className = 'hv-cell';
    el.setAttribute('data-r', String(r));
    el.setAttribute('data-c', String(c));
    el.style.left = (c * CW) + 'px';
    el.style.top = (r * CH) + 'px';
    el.style.width = CW + 'px';
    el.style.height = CH + 'px';
    var align = canvas.getAttribute('data-align');
    if (align) el.style.textAlign = align;
    var fmt = canvas.getAttribute('data-fmt');
    if (fmt) el.setAttribute('data-fmt', fmt);
    el.textContent = text || '';
    canvas.appendChild(el);
    return el;
  }

  function cellAt(r, c) {
    if (!canvas) return null;
    return canvas.querySelector('.hv-cell[data-r="' + r + '"][data-c="' + c + '"]');
  }

  function ensureCell(r, c) {
    return cellAt(r, c) || createCell(r, c, '');
  }

  function readCell(r, c) {
    var el = cellAt(r, c);
    return el ? (el.textContent || '') : '';
  }

  function tableToCells(table, startRow) {
    var row = startRow;
    for (var i = 0; i < table.rows.length; i++) {
      var cells = table.rows[i].cells;
      var col = 0;
      for (var j = 0; j < cells.length; j++) {
        var cell = cells[j];
        var span = Math.max(1, parseInt(cell.getAttribute('colspan') || '1', 10) || 1);
        var text = (cell.textContent || '').replace(/\s+/g, ' ').trim();
        if (text) createCell(row, col, text);
        col += span;
      }
      row++;
    }
    return row;
  }

  /** 旧版表格文档：把表格内容转成画布单元格，其余正文保留在画布上方。 */
  function buildCanvas(paper) {
    var notes = document.createElement('div');
    notes.className = 'hv-sheet-notes';
    while (paper.firstChild) notes.appendChild(paper.firstChild);

    var cvs = document.createElement('div');
    cvs.className = 'hv-sheet-canvas';
    cvs.setAttribute('data-hv-sheet', '1');

    var tables = notes.querySelectorAll('table');
    var offset = 0;
    for (var i = 0; i < tables.length; i++) {
      offset = tableToCells(tables[i], offset) + 1;
      if (tables[i].parentNode) tables[i].parentNode.removeChild(tables[i]);
    }

    var keepNotes = notes.textContent.trim().length > 0
      || notes.querySelector('img,video,audio,iframe,canvas,script,style');
    if (keepNotes) paper.appendChild(notes);
    paper.appendChild(cvs);
    return cvs;
  }

  function initSheet() {
    var paper = paperEl();
    if (!paper) return;
    editing = null;
    ensureStyle();
    paper.classList.remove('hv-docx-mode');
    paper.classList.add('hv-sheet-mode');
    try { paper.contentEditable = 'false'; } catch (e) { }
    paper.style.width = '';
    paper.style.maxWidth = '';
    paper.style.margin = '';
    paper.style.zoom = '';

    canvas = paper.querySelector('.hv-sheet-canvas');
    if (!canvas) canvas = buildCanvas(paper);
    if (!canvas) return;
    canvas.setAttribute('data-hv-sheet', '1');

    var w = parseInt(canvas.getAttribute('data-w') || '', 10) || INIT_W;
    var h = parseInt(canvas.getAttribute('data-h') || '', 10) || INIT_H;
    sheetW = Math.max(INIT_W, w);
    sheetH = Math.max(INIT_H, h);
    applySize();

    var cells = canvas.querySelectorAll('.hv-cell');
    var maxR = 0, maxC = 0;
    for (var i = 0; i < cells.length; i++) {
      var el = cells[i];
      el.removeAttribute('contenteditable');
      var r = parseInt(el.getAttribute('data-r') || '0', 10);
      var c = parseInt(el.getAttribute('data-c') || '0', 10);
      el.style.left = (c * CW) + 'px';
      el.style.top = (r * CH) + 'px';
      el.style.width = CW + 'px';
      el.style.height = CH + 'px';
      if (r > maxR) maxR = r;
      if (c > maxC) maxC = c;
    }
    while ((maxC + 2) * CW > sheetW) sheetW += GROW_W;
    while ((maxR + 2) * CH > sheetH) sheetH += GROW_H;
    applySize();

    ensureOverlays();
    bindCanvasEvents(canvas);
    bindGlobalEvents();
    watchPaper();

    var first = canvas.querySelector('.hv-cell');
    if (first) {
      var fr = parseInt(first.getAttribute('data-r') || '0', 10);
      var fc = parseInt(first.getAttribute('data-c') || '0', 10);
      sel = { r0: fr, c0: fc, r1: fr, c1: fc };
    } else {
      sel = { r0: 0, c0: 0, r1: 0, c1: 0 };
    }
    sheetActive = true;
    renderSel();
  }

  function teardownSheet() {
    sheetActive = false;
    commitEditing();
    hideSel();
    var paper = paperEl();
    if (paper) {
      paper.classList.remove('hv-sheet-mode');
      try { paper.contentEditable = 'true'; } catch (e) { }
    }
  }

  function coordsFromEvent(ev) {
    if (!canvas) return null;
    var rect = canvas.getBoundingClientRect();
    var c = Math.floor((ev.clientX - rect.left) / CW);
    var r = Math.floor((ev.clientY - rect.top) / CH);
    if (r < 0 || c < 0) return null;
    return { r: r, c: c };
  }

  function setSel(r, c, extend) {
    if (extend) {
      sel.r1 = r;
      sel.c1 = c;
    } else {
      sel.r0 = sel.r1 = r;
      sel.c0 = sel.c1 = c;
    }
    ensureCanvasCovers(r, c);
    renderSel();
  }

  function renderSel() {
    ensureOverlays();
    if (!sheetActive || !canvas || !canvas.isConnected) { hideSel(); return; }
    var rect = canvas.getBoundingClientRect();
    if (rect.width < 1) { hideSel(); return; }
    var r0 = Math.min(sel.r0, sel.r1), r1 = Math.max(sel.r0, sel.r1);
    var c0 = Math.min(sel.c0, sel.c1), c1 = Math.max(sel.c0, sel.c1);

    selBox.style.display = 'block';
    selBox.style.left = (rect.left + c0 * CW) + 'px';
    selBox.style.top = (rect.top + r0 * CH) + 'px';
    selBox.style.width = ((c1 - c0 + 1) * CW) + 'px';
    selBox.style.height = ((r1 - r0 + 1) * CH) + 'px';

    rowHl.style.display = 'block';
    rowHl.style.left = rect.left + 'px';
    rowHl.style.top = (rect.top + sel.r0 * CH) + 'px';
    rowHl.style.width = Math.max(0, rect.width) + 'px';
    rowHl.style.height = CH + 'px';

    colHl.style.display = 'block';
    colHl.style.left = (rect.left + sel.c0 * CW) + 'px';
    colHl.style.top = rect.top + 'px';
    colHl.style.width = CW + 'px';
    colHl.style.height = Math.max(0, rect.height) + 'px';
  }

  function scrollCellIntoView(r, c) {
    var wrap = wrapEl();
    if (!wrap || !canvas) return;
    var rect = canvas.getBoundingClientRect();
    var wr = wrap.getBoundingClientRect();
    var left = rect.left + c * CW;
    var top = rect.top + r * CH;
    if (left < wr.left) wrap.scrollLeft -= (wr.left - left) + CW;
    else if (left + CW > wr.right) wrap.scrollLeft += (left + CW - wr.right) + CW;
    if (top < wr.top) wrap.scrollTop -= (wr.top - top) + CH;
    else if (top + CH > wr.bottom) wrap.scrollTop += (top + CH - wr.bottom) + CH;
  }

  function moveSel(dr, dc) {
    var r = Math.max(0, sel.r1 + dr);
    var c = Math.max(0, sel.c1 + dc);
    sel = { r0: r, c0: c, r1: r, c1: c };
    ensureCanvasCovers(r, c);
    renderSel();
    scrollCellIntoView(r, c);
  }

  function commitEditing() {
    if (!editing) return;
    var cell = editing;
    editing = null;
    cell.removeAttribute('contenteditable');
    var text = (cell.innerText || cell.textContent || '').replace(/\r?\n/g, ' ');
    cell.textContent = text;
    cell.style.width = CW + 'px';
    cell.style.height = CH + 'px';
  }

  function beginEdit(cell, seed) {
    if (!cell) return;
    commitEditing();
    editing = cell;
    cell.setAttribute('contenteditable', 'true');
    cell.style.width = CW + 'px';
    try { cell.focus(); } catch (e) { }
    if (seed !== undefined && seed !== null) cell.textContent = seed;
    try {
      var range = document.createRange();
      range.selectNodeContents(cell);
      if (seed === undefined || seed === null) range.selectNodeContents(cell);
      else range.collapse(false);
      var s = window.getSelection();
      s.removeAllRanges();
      s.addRange(range);
    } catch (e) { }
    renderSel();
  }

  function bindCanvasEvents(cvs) {
    if (cvs.__hvSheetBound) return;
    cvs.__hvSheetBound = true;

    cvs.addEventListener('mousedown', function (ev) {
      if (!sheetActive) return;
      var target = ev.target;
      var cell = target && target.closest ? target.closest('.hv-cell') : null;
      if (editing && cell === editing) return;
      if (editing) commitEditing();
      ev.preventDefault();
      var pt = coordsFromEvent(ev);
      if (!pt) return;
      setSel(pt.r, pt.c, ev.shiftKey);
    }, true);

    cvs.addEventListener('dblclick', function (ev) {
      if (!sheetActive) return;
      ev.preventDefault();
      var pt = coordsFromEvent(ev);
      if (!pt) return;
      setSel(pt.r, pt.c, false);
      beginEdit(ensureCell(pt.r, pt.c));
    }, true);
  }

  function onKeyDown(ev) {
    if (!sheetActive) return;
    if (editing) {
      if (ev.key === 'Escape') {
        ev.preventDefault();
        commitEditing();
        renderSel();
      } else if (ev.key === 'Enter') {
        ev.preventDefault();
        commitEditing();
        moveSel(1, 0);
      } else if (ev.key === 'Tab') {
        ev.preventDefault();
        commitEditing();
        moveSel(0, ev.shiftKey ? -1 : 1);
      }
      return;
    }

    var handled = true;
    switch (ev.key) {
      case 'ArrowUp': moveSel(-1, 0); break;
      case 'ArrowDown': moveSel(1, 0); break;
      case 'ArrowLeft': moveSel(0, -1); break;
      case 'ArrowRight': moveSel(0, 1); break;
      case 'Tab': moveSel(0, ev.shiftKey ? -1 : 1); break;
      case 'Enter': moveSel(1, 0); break;
      default:
        if (ev.key && ev.key.length === 1 && !ev.ctrlKey && !ev.metaKey && !ev.altKey) {
          beginEdit(ensureCell(sel.r0, sel.c0), ev.key);
        } else {
          handled = false;
        }
    }
    if (handled) {
      ev.preventDefault();
      ev.stopPropagation();
    }
  }

  function onScroll() {
    if (!sheetActive || !canvas) return;
    renderSel();
    var wrap = wrapEl();
    if (!wrap) return;
    if (wrap.scrollLeft + wrap.clientWidth > sheetW - CW * 4) growTo(sheetW + GROW_W, sheetH);
    if (wrap.scrollTop + wrap.clientHeight > sheetH - CH * 6) growTo(sheetW, sheetH + GROW_H);
  }

  function bindGlobalEvents() {
    if (window.__hvSheetEvents) return;
    window.__hvSheetEvents = true;
    document.addEventListener('mousedown', function (ev) {
      if (!sheetActive || !editing) return;
      var target = ev.target;
      if (target === editing || (editing.contains && editing.contains(target))) return;
      commitEditing();
    }, true);
    document.addEventListener('keydown', onKeyDown, true);
    window.addEventListener('resize', renderSel);
    var wrap = wrapEl();
    if (wrap) wrap.addEventListener('scroll', onScroll, { passive: true });
  }

  /** 撤回等操作可能整体替换 #paper.innerHTML：画布被换掉时自动重新初始化。 */
  function watchPaper() {
    if (window.__hvSheetObserver) return;
    var paper = paperEl();
    if (!paper || !window.MutationObserver) return;
    window.__hvSheetObserver = new MutationObserver(function () {
      if (!sheetActive || currentKind !== 'spreadsheet') return;
      if (!canvas || !canvas.isConnected) setTimeout(function () {
        if (sheetActive && currentKind === 'spreadsheet') initSheet();
      }, 0);
    });
    window.__hvSheetObserver.observe(paper, { childList: true });
  }

  function eachSelected(fn) {
    var r0 = Math.min(sel.r0, sel.r1), r1 = Math.max(sel.r0, sel.r1);
    var c0 = Math.min(sel.c0, sel.c1), c1 = Math.max(sel.c0, sel.c1);
    for (var r = r0; r <= r1; r++) {
      for (var c = c0; c <= c1; c++) {
        var cell = cellAt(r, c);
        if (cell) fn(cell, r, c);
      }
    }
  }

  function align(dir) {
    if (!sheetActive || !canvas) return false;
    var value = dir === 'center' ? 'center' : (dir === 'right' ? 'right' : 'left');
    canvas.setAttribute('data-align', value);
    eachSelected(function (cell) { cell.style.textAlign = value; });
    ensureCell(sel.r0, sel.c0).style.textAlign = value;
    return true;
  }

  function numberFormat(fmt) {
    if (!sheetActive || !canvas) return false;
    var value = fmt === 'general' ? 'general' : 'text';
    canvas.setAttribute('data-fmt', value);
    eachSelected(function (cell) { cell.setAttribute('data-fmt', value); });
    ensureCell(sel.r0, sel.c0).setAttribute('data-fmt', value);
    return true;
  }

  function setGrid(visible) {
    if (!canvas) return false;
    if (visible) canvas.classList.remove('hv-grid-off');
    else canvas.classList.add('hv-grid-off');
    return true;
  }

  function lineCss(style, color) {
    if (style === 'none') return 'none';
    if (style === 'medium') return '2px solid ' + color;
    if (style === 'thick') return '3px solid ' + color;
    if (style === 'double') return '3px double ' + color;
    return '1px solid ' + color;
  }

  function sideFlags(r, c, r0, r1, c0, c1, scope) {
    if (scope === 'all') return { t: 1, b: 1, l: 1, r: 1 };
    if (scope === 'outer') {
      return { t: r === r0 ? 1 : 0, b: r === r1 ? 1 : 0, l: c === c0 ? 1 : 0, r: c === c1 ? 1 : 0 };
    }
    return { t: 0, b: r < r1 ? 1 : 0, l: 0, r: c < c1 ? 1 : 0 };
  }

  function applySides(cell, flags, css, clearOpposite) {
    var blank = clearOpposite ? 'none' : '';
    cell.style.borderTop = flags.t ? css : blank;
    cell.style.borderBottom = flags.b ? css : blank;
    cell.style.borderLeft = flags.l ? css : blank;
    cell.style.borderRight = flags.r ? css : blank;
  }

  function applySheetBorder(style, color, scope) {
    if (!sheetActive || !canvas) return false;
    var r0 = Math.min(sel.r0, sel.r1), r1 = Math.max(sel.r0, sel.r1);
    var c0 = Math.min(sel.c0, sel.c1), c1 = Math.max(sel.c0, sel.c1);
    var css = lineCss(style, color);
    var clearOpposite = scope === 'outer' && style !== 'none';
    var tooMany = (r1 - r0 + 1) * (c1 - c0 + 1) > 5000;
    for (var r = r0; r <= r1; r++) {
      for (var c = c0; c <= c1; c++) {
        var cell = cellAt(r, c);
        if (!cell && (style === 'none' || tooMany)) continue;
        cell = cell || createCell(r, c, '');
        applySides(cell, sideFlags(r, c, r0, r1, c0, c1, scope), css, clearOpposite);
      }
    }
    return true;
  }

  function closestTable(node) {
    while (node && node !== document.body) {
      if (node.nodeType === 1 && node.tagName === 'TABLE') return node;
      node = node.parentNode;
    }
    return null;
  }

  function selectedTableBounds(table) {
    var s = window.getSelection();
    if (!s || !s.rangeCount) return null;
    var range = s.getRangeAt(0);
    if (!table.contains(range.commonAncestorContainer)) return null;
    var cells = table.querySelectorAll('td,th');
    var picked = [];
    for (var i = 0; i < cells.length; i++) {
      try { if (range.intersectsNode(cells[i])) picked.push(cells[i]); } catch (e) { }
    }
    if (picked.length <= 1) return null;
    var r0 = 1e9, r1 = -1, c0 = 1e9, c1 = -1;
    for (var j = 0; j < picked.length; j++) {
      var row = picked[j].parentNode;
      var ri = row.rowIndex;
      r0 = Math.min(r0, ri); r1 = Math.max(r1, ri);
      c0 = Math.min(c0, picked[j].cellIndex); c1 = Math.max(c1, picked[j].cellIndex);
    }
    return { r0: r0, r1: r1, c0: c0, c1: c1 };
  }

  function applyTableBorder(style, color, scope) {
    var paper = paperEl();
    if (!paper) return false;
    var table = null;
    var s = window.getSelection();
    if (s && s.rangeCount) table = closestTable(s.getRangeAt(0).startContainer);
    if (!table) table = paper.querySelector('table');
    if (!table) {
      post('框线：当前文档没有表格，请先在 docx 中插入表格。');
      return false;
    }

    var css = lineCss(style, color);
    var rows = table.rows;
    var r0 = 0, c0 = 0, r1 = Math.max(0, rows.length - 1), c1 = 0;
    for (var i = 0; i < rows.length; i++) c1 = Math.max(c1, rows[i].cells.length - 1);
    var bounds = selectedTableBounds(table);
    if (bounds) { r0 = bounds.r0; r1 = bounds.r1; c0 = bounds.c0; c1 = bounds.c1; }

    var clearOpposite = scope === 'outer' && style !== 'none';
    for (var r = r0; r <= r1; r++) {
      var row = rows[r];
      if (!row) continue;
      for (var c = c0; c <= c1; c++) {
        var cell = row.cells[c];
        if (!cell) continue;
        applySides(cell, sideFlags(r, c, r0, r1, c0, c1, scope), css, clearOpposite);
      }
    }
    return true;
  }

  function applyBorder(style, color, scope) {
    if (sheetActive) return applySheetBorder(style, color, scope || 'all');
    return applyTableBorder(style, color, scope || 'all');
  }

  function applyKind(kind) {
    var paper = paperEl();
    if (!paper) return;
    currentKind = kind;
    paper.classList.toggle('hv-presentation-mode', kind === 'presentation');
    ensureStyle();
    if (kind === 'spreadsheet') {
      initSheet();
      try { if (window.__hvx && window.__hvx.disableEditChrome) window.__hvx.disableEditChrome(); } catch (e) { }
      return;
    }
    teardownSheet();
    if (kind === 'presentation') {
      paper.classList.remove('hv-docx-mode');
      if (!paper.querySelector('section.slide')) {
        var page = document.createElement('section'); page.className = 'slide';
        while (paper.firstChild) page.appendChild(paper.firstChild);
        paper.appendChild(page);
      }
      var firstPage = paper.querySelector('section.slide');
      paper.style.setProperty('--hv-slide-width', (parseFloat(firstPage.dataset.hvWidth) || 960) + 'px');
      paper.style.setProperty('--hv-slide-height', (parseFloat(firstPage.dataset.hvHeight) || 540) + 'px');
      try { if (window.__hvx && window.__hvx.ensureEditChrome) window.__hvx.ensureEditChrome(); } catch (e) { }
      return;
    }
    paper.classList.add('hv-docx-mode');
    paper.style.width = '';
    paper.style.maxWidth = '';
    paper.style.margin = '';
    paper.style.zoom = '';
    try { if (window.__hvx && window.__hvx.disableEditChrome) window.__hvx.disableEditChrome(); } catch (e) { }
  }

  window.__hvKind = { apply: applyKind };
  window.__hvSheet = {
    commit: commitEditing,
    setGrid: setGrid,
    align: align,
    numberFormat: numberFormat,
    applyBorder: applyBorder,
    isActive: function () { return sheetActive; },
    select: function (r, c) { setSel(r, c, false); },
    read: readCell
  };
})();
""";

    // ==================== 常驻文字格式 / 图表 ====================

    /// <summary>画布内是否有文字选区：切换常驻格式区的可用性，避免无选区时误操作。</summary>
    private void SetTextToolsEnabled(bool enabled)
    {
        if (TextFormatPanel is null) return;
        TextFormatPanel.IsEnabled = enabled;
    }

    private async void OnApplyHighlightClick(object sender, RoutedEventArgs e)
    {
        var hex = ToHex(HighlightColorPicker.Color);
        await RunScriptAsync($"window.__hvFormat && __hvFormat.setHighlight({JsonSerializer.Serialize(hex)});");
        StatusText.Text = $"已应用高亮：{hex}。";
    }

    private async void OnLineHeightChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_webReady || LineHeightBox?.SelectedItem is not ComboBoxItem item) return;
        if (!double.TryParse(item.Tag as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return;
        }
        await RunScriptAsync(
            $"window.__hvFormat && __hvFormat.setLineHeight({value.ToString(CultureInfo.InvariantCulture)});");
        StatusText.Text = $"行距：{value:0.##}。";
    }

    private async void OnLetterSpacingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_webReady || LetterSpacingBox?.SelectedItem is not ComboBoxItem item) return;
        if (!double.TryParse(item.Tag as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return;
        }
        await RunScriptAsync(
            $"window.__hvFormat && __hvFormat.setLetterSpacing({value.ToString(CultureInfo.InvariantCulture)});");
        StatusText.Text = $"字间距：{value:0.##} px。";
    }

    private async void OnToggleBulletsClick(object sender, RoutedEventArgs e)
    {
        await RunScriptAsync("window.__hvFormat && __hvFormat.toggleBullets();");
        StatusText.Text = "已切换所选段落的项目符号。";
    }

    private async void OnIndentClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string;
        if (!double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var delta))
        {
            return;
        }
        await RunScriptAsync(
            $"window.__hvFormat && __hvFormat.indent({delta.ToString(CultureInfo.InvariantCulture)});");
        StatusText.Text = delta > 0 ? "已增加缩进 24px。" : "已减少缩进 24px。";
    }

    private async void OnClearFormatClick(object sender, RoutedEventArgs e)
    {
        await RunScriptAsync("window.__hvFormat && __hvFormat.clearFormat();");
        StatusText.Text = "已清除所选文字的内联格式。";
    }

    private async void OnOpenChartModalClick(object sender, RoutedEventArgs e)
    {
        if (!_webReady || !_helperReady)
        {
            StatusText.Text = "编辑器尚未就绪，请稍候再试。";
            return;
        }
        await RunScriptAsync("window.__hv && window.__hv.openChartModal && window.__hv.openChartModal();");
        StatusText.Text = "图表：选择类型并填写数据，确认后插入为可拖动、可缩放的图片。";
    }

    /// <summary>
    /// 编辑器辅助脚本：隐藏内页旧工具栏、提供表格/幻灯片/排版/脚本执行等能力。
    /// 通过 ExecuteScriptAsync 注入，避免改动 Assets/Web/editor/index.html。
    /// </summary>
    private const string EditorHelperScript = """
(function () {
  if (window.__hv) return;
  var paper = document.getElementById('paper');
  if (!paper) return;

  var bar = document.getElementById('bar');
  if (bar) bar.style.display = 'none';
  var hint = document.getElementById('hint');
  if (hint) hint.style.display = 'none';
  var wrap = document.getElementById('wrap');
  if (wrap) { wrap.style.top = '0px'; wrap.style.padding = '12px 14px'; }

  var ranScripts = new WeakSet();

  /* 编辑视图专用样式只注入 <head>，不写进 #paper，因此 getContent()/导出不会被污染。
     section 固定 16:9、overflow:hidden，作为幻灯片的硬边界（不可缩放）。 */
  var style = document.createElement('style');
  style.id = 'hv-edit-style';
  style.textContent = 'html #paper section.slide{position:relative;box-sizing:border-box;width:100%;'
    + 'max-width:100%;aspect-ratio:16/9;height:auto;margin:0 auto 24px;padding:26px 30px;'
    + 'overflow:hidden;background:#fff;border:1px solid #C6D4E2;border-radius:10px;resize:none}'
    + 'html #paper section.slide img,html #paper section.slide video{max-width:100%}'
    + 'html #paper .html-embed{position:relative;width:100%;aspect-ratio:16/9;max-height:100%;'
    + 'overflow:hidden;border:1px solid #99A3AD;border-radius:10px;background:#fff;margin:8px 0}'
    + 'html #paper .html-embed iframe{position:absolute;inset:0;width:100%;height:100%;'
    + 'border:0;display:block;background:#fff}'
    + '#paper td,#paper th{min-width:28px}'
    + '#paper .js-widget canvas{max-width:100%}';
  (document.head || document.documentElement).appendChild(style);

  /* ---------- 编辑状态：撤销栈与选区只存在内存，覆盖层只挂在 body ---------- */
  var MAX_UNDO = 50;
  var undoStack = [];
  var redoStack = [];
  var restoring = false;
  var savedRange = null;          // 克隆的 Range（不保存 Selection 对象）
  var selectedSection = null;     // 整页选中
  var selectedEl = null;          // 单选时的主元素（多选时为 selection[0]）
  var selection = [];             // 多选集合（元素级）
  var elBox = null;               // 8 个缩放手柄 + 裁剪按钮
  var multiBox = null;            // 多选合并外框
  var marqueeBox = null;          // 空白处拖拽的矩形选框
  var guideLayer = null;          // 对齐参考线浮层（body 级，不入正文）
  var gridSnap = false;           // Ctrl+Shift+G 网格吸附
  var GRID = 8, SNAP = 6, MARQUEE_MIN = 8;
  try { gridSnap = localStorage.getItem('hv-grid-snap') === '1'; } catch (e) { }
  var sectionRing = null;
  var sectionBar = null;
  var activeModal = null;
  var cropState = null;
  var watchedFrames = new WeakSet();
  var frameErrors = [];
  var syncQueued = false;
  var downHtml = null;            // 指针按下时的 HTML 快照（拖拽/缩放的撤销基线）
  var typingBefore = null;        // 一段连续输入开始前的快照
  var typingTimer = null;

  function mk(tag, css, text) {
    var el = document.createElement(tag);
    if (css) el.style.cssText = css;
    if (text !== undefined && text !== null) el.textContent = text;
    return el;
  }

  function post(payload) {
    try { if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage(payload); } catch (e) { }
  }

  function status(msg) {
    try { console.log('[hv] ' + msg); } catch (e) { }
    post({ type: 'hv-status', message: msg });
  }

  function isInPaper(node) { return !!node && (node === paper || paper.contains(node)); }

  function sectionOf(node) {
    if (!node) return null;
    if (node.nodeType === 3) node = node.parentNode;
    while (node && node !== paper) {
      if (node.nodeType === 1 && node.tagName === 'SECTION' && node.classList.contains('slide')) return node;
      node = node.parentNode;
    }
    return null;
  }

  /* 唯一的页数真值：只统计顶层 section.slide（过滤粘贴产生的嵌套 section）。 */
  function slides() {
    var all = paper.querySelectorAll('section.slide');
    var out = [];
    for (var i = 0; i < all.length; i++) {
      var el = all[i], p = el.parentElement, nested = false;
      while (p && p !== paper) {
        if (p.tagName === 'SECTION' && p.classList.contains('slide')) { nested = true; break; }
        p = p.parentElement;
      }
      if (!nested) out.push(el);
    }
    return out;
  }

  function lastSection() {
    var list = slides();
    return list.length ? list[list.length - 1] : null;
  }

  /* 当前页：选区所在页 → 已保存选区所在页 → 整页选中的页。 */
  function activeSection() {
    var sec = null;
    try {
      var sel = window.getSelection();
      if (sel && sel.rangeCount) sec = sectionOf(sel.getRangeAt(0).startContainer);
    } catch (e) { }
    if (sec) return sec;
    if (savedRange) { sec = sectionOf(savedRange.startContainer); if (sec) return sec; }
    if (selectedSection && selectedSection.parentNode) return selectedSection;
    return null;
  }

  /* ---------- 选区保存 / 恢复 ---------- */
  /* force=true：用户直接操作（mouseup/keyup）或代码插入后，覆盖保存；
     force=false：只由 selectionchange 触发，不允许用“折叠光标”覆盖已有的文字选区，
     避免点击宿主工具栏导致 WebView 失焦折叠选区时丢掉用户选中范围。 */
  function saveRange(force) {
    try {
      var sel = window.getSelection();
      if (!sel || !sel.rangeCount) return;
      var r = sel.getRangeAt(0);
      if (!isInPaper(r.commonAncestorContainer)) return;
      if (!force && savedRange && !savedRange.collapsed && r.collapsed) return;
      savedRange = r.cloneRange();
    } catch (e) { }
  }

  function setSelectionRange(range) {
    try {
      var sel = window.getSelection();
      if (!sel) return false;
      var host = editableHost(range.startContainer) || paper;
      try { host.focus({ preventScroll: true }); } catch (e) { try { host.focus(); } catch (e2) { } }
      sel.removeAllRanges();
      sel.addRange(range);
      return true;
    } catch (e) { return false; }
  }

  function restoreRange() {
    if (!savedRange) return false;
    try {
      var node = savedRange.commonAncestorContainer;
      if (!node || !isInPaper(node)) { savedRange = null; return false; }
      return setSelectionRange(savedRange);
    } catch (e) {
      savedRange = null;
      return false;
    }
  }

  /* 把“是否存在文字选区”回传宿主，用于启用 / 禁用右侧常驻格式控件。 */
  var lastTextSelState = null;
  function postTextSelectionState() {
    var has = false;
    try {
      var sel = window.getSelection();
      if (sel && sel.rangeCount && !sel.isCollapsed) {
        var r = sel.getRangeAt(0);
        if (isInPaper(r.commonAncestorContainer)) {
          has = String(sel.toString() || '').replace(/\s+/g, '').length > 0;
        }
      }
      /* 焦点在宿主工具栏时用保存的 Range 维持可用；回到画布后以真实选区为准。 */
      if (!has && !document.hasFocus() && savedRange && !savedRange.collapsed) {
        has = isInPaper(savedRange.commonAncestorContainer)
          && String(savedRange.toString() || '').replace(/\s+/g, '').length > 0;
      }
      /* xlsx 网格由 __hvSheet 管理，不启用文字格式工具栏，避免误改单元格布局。 */
      if (has && paper.querySelector('.hv-sheet-canvas')) has = false;
    } catch (e) { }
    if (has !== lastTextSelState) {
      lastTextSelState = has;
      post({ type: 'textsel', has: has });
    }
    positionFloatBar();
  }

  /* ---------- 撤回 / 重做（#paper.innerHTML 快照，最多 50 步） ---------- */
  function pushUndoState(before) {
    if (restoring || before == null) return;
    if (before === paper.innerHTML) return;
    undoStack.push(before);
    if (undoStack.length > MAX_UNDO) undoStack.shift();
    redoStack.length = 0;
  }

  function applyHtml(html, note) {
    restoring = true;
    try { paper.innerHTML = html == null ? '' : html; } catch (e) { }
    savedRange = null;
    selectedEl = null;
    selection = [];
    selectedSection = null;
    hideElBox();
    hideMultiBox();
    clearGuides();
    hideSectionChrome();
    exitCrop();
    restoring = false;
    runScripts();
    watchFrames();
    try { if (window.__hvx && window.__hvx.ring) window.__hvx.ring(); } catch (e) { }
    postSelectionInfo();
    post({ type: 'slides-changed', action: 'history' });
    if (note) status(note);
  }

  function undo() {
    var cur = paper.innerHTML;
    while (undoStack.length && undoStack[undoStack.length - 1] === cur) undoStack.pop();
    if (!undoStack.length) { toast('没有可撤回的操作'); return false; }
    var prev = undoStack.pop();
    redoStack.push(cur);
    applyHtml(prev, '已撤回上一步');
    return true;
  }

  function redo() {
    var cur = paper.innerHTML;
    if (!redoStack.length) { toast('没有可重做的操作'); return false; }
    var next = redoStack.pop();
    undoStack.push(cur);
    if (undoStack.length > MAX_UNDO) undoStack.shift();
    applyHtml(next, '已重做一步');
    return true;
  }

  /* ---------- 浮动层定位 ---------- */
  function requestSync() {
    if (syncQueued) return;
    syncQueued = true;
    requestAnimationFrame(function () { syncQueued = false; syncChrome(); });
  }

  function placeFixed(box, r) {
    box.style.left = Math.round(r.left) + 'px';
    box.style.top = Math.round(r.top) + 'px';
    box.style.width = Math.max(1, Math.round(r.width)) + 'px';
    box.style.height = Math.max(1, Math.round(r.height)) + 'px';
  }

  function syncChrome() {
    var list = selectionList();
    if (list.length > 1) positionMultiBox(list);
    else if (selectedEl && selectedEl.parentNode) positionElBox(selectedEl);
    else if (elBox) elBox.style.display = 'none';
    if (selectedSection && selectedSection.parentNode) positionSectionChrome(selectedSection);
    else hideSectionChrome();
    positionCrop();
    if (list.length === 1) postSelectionInfo();
    positionFloatBar();
    var vh = window.innerHeight || document.documentElement.clientHeight;
    for (var i = frameErrors.length - 1; i >= 0; i--) {
      var fe = frameErrors[i];
      if (!fe.frame || !fe.frame.parentNode) { removeFrameError(i); continue; }
      var r = fe.frame.getBoundingClientRect();
      if (r.width < 4 || r.height < 4 || r.bottom < 0 || r.top > vh) { fe.box.style.display = 'none'; continue; }
      fe.box.style.display = 'flex';
      placeFixed(fe.box, r);
    }
  }

  /* ---------- 选出八个缩放手柄 ---------- */
  var HANDLE_POS = {
    nw: ['0%', '0%'], n: ['50%', '0%'], ne: ['100%', '0%'], e: ['100%', '50%'],
    se: ['100%', '100%'], s: ['50%', '100%'], sw: ['0%', '100%'], w: ['0%', '50%']
  };
  var HANDLE_CURSOR = {
    nw: 'nwse-resize', se: 'nwse-resize', ne: 'nesw-resize', sw: 'nesw-resize',
    n: 'ns-resize', s: 'ns-resize', e: 'ew-resize', w: 'ew-resize'
  };

  function ensureElBox() {
    if (elBox && elBox.parentNode) return elBox;
    elBox = mk('div', 'position:fixed;z-index:9992;display:none;box-sizing:border-box;'
      + 'border:1px solid #00C8E0;pointer-events:none');
    var dirs = ['nw', 'n', 'ne', 'e', 'se', 's', 'sw', 'w'];
    for (var i = 0; i < dirs.length; i++) {
      var d = dirs[i];
      var h = mk('div', 'position:absolute;width:10px;height:10px;margin:-5px 0 0 -5px;background:#fff;'
        + 'border:1px solid #00A6C0;border-radius:2px;pointer-events:auto');
      h.style.left = HANDLE_POS[d][0];
      h.style.top = HANDLE_POS[d][1];
      h.style.cursor = HANDLE_CURSOR[d];
      h.setAttribute('data-hv-dir', d);
      elBox.appendChild(h);
    }
    var dragTab = mk('button', 'position:absolute;left:0;top:-30px;padding:2px 8px;'
      + 'border:1px solid #00A6C0;border-radius:6px;background:#E6F7FB;color:#0B6C7C;'
      + 'font:12px/18px "Segoe UI","Microsoft YaHei",sans-serif;cursor:move;pointer-events:auto', '⠿ 拖动');
    dragTab.setAttribute('data-hv-drag', '1');
    elBox.appendChild(dragTab);
    var rotHandle = mk('div', 'position:absolute;right:-8px;top:-34px;width:16px;height:16px;'
      + 'border:1px solid #00A6C0;border-radius:50%;background:#fff;color:#0B6C7C;'
      + 'display:flex;align-items:center;justify-content:center;cursor:grab;pointer-events:auto;'
      + 'font:11px/1 "Segoe UI",sans-serif;user-select:none', '↻');
    rotHandle.title = '拖动旋转（按住 Shift 每 15°吸附）';
    rotHandle.setAttribute('data-hv-rot-handle', '1');
    elBox.appendChild(rotHandle);
    var crop = mk('button', 'position:absolute;right:0;bottom:-32px;padding:3px 10px;'
      + 'border:1px solid #00A6C0;border-radius:6px;background:#E6F7FB;color:#0B6C7C;'
      + 'font:12px/18px "Segoe UI","Microsoft YaHei",sans-serif;cursor:pointer;'
      + 'pointer-events:auto;display:none', '裁剪');
    crop.setAttribute('data-hv-crop', '1');
    elBox.appendChild(crop);
    elBox.addEventListener('pointerdown', onElBoxDown);
    document.body.appendChild(elBox);
    return elBox;
  }

  function onElBoxDown(e) {
    var t = e.target;
    if (!t || !selectedEl) return;
    if (t.getAttribute && t.getAttribute('data-hv-drag')) {
      e.preventDefault();
      e.stopPropagation();
      startElementDrag(e, selectedEl, true);
      return;
    }
    if (t.getAttribute && t.getAttribute('data-hv-crop')) {
      e.preventDefault();
      e.stopPropagation();
      enterCrop(selectedEl);
      return;
    }
    if (t.getAttribute && t.getAttribute('data-hv-rot-handle')) {
      e.preventDefault();
      e.stopPropagation();
      startRotate(e);
      return;
    }
    var dir = t.getAttribute && t.getAttribute('data-hv-dir');
    if (!dir) return;
    e.preventDefault();
    e.stopPropagation();
    startResize(e, dir);
  }

  function hideElBox() { if (elBox) elBox.style.display = 'none'; }

  /* 有效选中集合：过滤已被移除的节点，保持 selectedEl 与首项同步。 */
  function selectionList() {
    var out = [];
    for (var i = 0; i < selection.length; i++) {
      var el = selection[i];
      if (el && el.parentNode && isInPaper(el)) out.push(el);
    }
    selection = out;
    return out;
  }

  function selectElement(el, additive) {
    if (!el || !isInPaper(el)) return;
    if (additive) {
      var sec = sectionOf(el);
      if (selection.length && sectionOf(selection[0]) !== sec) {
        selection = [el]; // 跨页 Shift+点击退化为单选，避免整体拖动越界
      } else {
        var idx = selection.indexOf(el);
        if (idx >= 0) selection.splice(idx, 1);
        else selection.push(el);
      }
    } else {
      selection = [el];
    }
    if (!selection.length) { clearElementSelection(); return; }
    selectedEl = selection[0];
    selectedSection = null;
    hideSectionChrome();
    refreshSelectionChrome();
  }

  function clearElementSelection() {
    selectedEl = null;
    selection = [];
    hideElBox();
    hideMultiBox();
    postSelectionInfo();
  }

  /* 单选 → 8 向手柄；多选 → 合并虚线外框。 */
  function refreshSelectionChrome() {
    var list = selectionList();
    if (!list.length) { clearElementSelection(); return; }
    selectedEl = list[0];
    if (list.length === 1) {
      hideMultiBox();
      ensureElBox();
      elBox.style.display = 'block';
      var crop = elBox.querySelector('[data-hv-crop]');
      if (crop) crop.style.display = list[0].tagName === 'IMG' ? 'block' : 'none';
      positionElBox(list[0]);
    } else {
      hideElBox();
      positionMultiBox(list);
    }
    postSelectionInfo();
  }

  /* 元素框跟随旋转：用未旋转的布局尺寸定位，再整体叠加同样的旋转角。 */
  function positionElBox(el) {
    if (!el || !el.parentNode) { clearElementSelection(); return; }
    var sec = sectionOf(el);
    var left, top, w, h;
    var rot = currentRot(el);

    if (sec) {
      var box = paddingBox(sec);
      var z = viewScale();
      var sl = parseFloat(el.style.left), st = parseFloat(el.style.top);
      if (!isNaN(sl) && !isNaN(st)) {
        left = box.left + sl * z;
        top = box.top + st * z;
        w = el.offsetWidth * z;
        h = el.offsetHeight * z;
      } else {
        var r0 = el.getBoundingClientRect();
        left = r0.left; top = r0.top; w = r0.width; h = r0.height;
      }
    } else {
      var r = el.getBoundingClientRect();
      left = r.left; top = r.top; w = r.width; h = r.height;
    }

    elBox.style.display = 'block';
    elBox.style.left = Math.round(left) + 'px';
    elBox.style.top = Math.round(top) + 'px';
    elBox.style.width = Math.max(1, Math.round(w)) + 'px';
    elBox.style.height = Math.max(1, Math.round(h)) + 'px';
    elBox.style.transformOrigin = 'center center';
    elBox.style.transform = rot ? 'rotate(' + rot + 'deg)' : 'none';
  }

  function ensureMultiBox() {
    if (multiBox && multiBox.parentNode) return multiBox;
    multiBox = mk('div', 'position:fixed;z-index:9992;display:none;box-sizing:border-box;'
      + 'border:1px dashed #00C8E0;background:rgba(0,200,224,.06);pointer-events:none');
    multiBox.setAttribute('data-hv-multi', '1');
    var tag = mk('div', 'position:absolute;left:0;top:-22px;padding:1px 8px;background:#00C8E0;'
      + 'color:#fff;border-radius:8px;white-space:nowrap;'
      + 'font:11px/16px "Segoe UI","Microsoft YaHei",sans-serif', '已选 0 项');
    tag.setAttribute('data-hv-multi-tag', '1');
    multiBox.appendChild(tag);
    document.body.appendChild(multiBox);
    return multiBox;
  }

  function hideMultiBox() { if (multiBox) multiBox.style.display = 'none'; }

  function positionMultiBox(list) {
    if (!list || !list.length) { hideMultiBox(); return; }
    ensureMultiBox();
    var l = Infinity, t = Infinity, r = -Infinity, b = -Infinity;
    for (var i = 0; i < list.length; i++) {
      var q = list[i].getBoundingClientRect();
      if (q.width < 1 && q.height < 1) continue;
      if (q.left < l) l = q.left;
      if (q.top < t) t = q.top;
      if (q.right > r) r = q.right;
      if (q.bottom > b) b = q.bottom;
    }
    if (!isFinite(l)) { hideMultiBox(); return; }
    multiBox.style.display = 'block';
    multiBox.style.left = Math.round(l) + 'px';
    multiBox.style.top = Math.round(t) + 'px';
    multiBox.style.width = Math.max(1, Math.round(r - l)) + 'px';
    multiBox.style.height = Math.max(1, Math.round(b - t)) + 'px';
    var tag = multiBox.querySelector('[data-hv-multi-tag]');
    if (tag) tag.textContent = '已选 ' + list.length + ' 项';
  }

  /* ---------- 边界：section 的 padding-box ---------- */
  /* PPTX 视图会给 #paper 设置 CSS zoom；指针增量是屏幕像素，需要除以缩放比才能换算成 style 的 CSS 像素。 */
  function viewScale() {
    var z = 1;
    try {
      var raw = String(getComputedStyle(paper).zoom || '');
      if (raw.indexOf('%') >= 0) z = parseFloat(raw) / 100;
      else z = parseFloat(raw);
    } catch (e) { }
    return z && !isNaN(z) && z > 0 ? z : 1;
  }

  function paddingBox(sec) {
    var r = sec.getBoundingClientRect();
    var cs = getComputedStyle(sec);
    var bl = parseFloat(cs.borderLeftWidth) || 0;
    var bt = parseFloat(cs.borderTopWidth) || 0;
    var w = sec.clientWidth, h = sec.clientHeight;
    return { left: r.left + bl, top: r.top + bt, width: w, height: h };
  }

  /* 静态流的图片/iframe 第一次拖动时转为绝对定位，保持当前视觉位置。 */
  function ensureAbsolute(el, sec) {
    if (!sec) return;
    var cs = getComputedStyle(el);
    if (cs.position === 'absolute') return;
    var er = el.getBoundingClientRect();
    var box = paddingBox(sec);
    var z = viewScale();
    var w = el.offsetWidth, h = el.offsetHeight;
    el.style.position = 'absolute';
    el.style.margin = '0';
    el.style.maxWidth = 'none';
    el.style.left = Math.round((er.left - box.left) / z) + 'px';
    el.style.top = Math.round((er.top - box.top) / z) + 'px';
    el.style.width = w + 'px';
    el.style.height = h + 'px';
    el.style.zIndex = '5';
  }

  /* ---------- 对齐参考线 + 吸附 ---------- */
  function isObjectEl(el) {
    if (!el || el.nodeType !== 1) return false;
    /* xlsx 网格单元格/画布由 __hvSheet 自行管理，不纳入元素拖拽与框选。 */
    if (el.classList && (el.classList.contains('hv-cell') || el.classList.contains('hv-sheet-canvas'))) return false;
    var tag = el.tagName;
    if (tag === 'IMG' || tag === 'VIDEO' || tag === 'IFRAME' || tag === 'CANVAS') return true;
    if (el.classList && (el.classList.contains('html-embed') || el.classList.contains('js-widget')
      || el.classList.contains('hv-chart'))) return true;
    try { if (getComputedStyle(el).position === 'absolute') return true; } catch (e) { }
    return false;
  }

  /* 从点击节点向上找到当前页内的可选择对象（不越出 section）。 */
  function objectOf(node, sec) {
    var el = node;
    /* 图表内部是 img，点击时必须整体选中 .hv-chart 而不是图片本身。 */
    var chart = el && el.closest ? el.closest('.hv-chart') : null;
    if (chart && isInPaper(chart) && (!sec || sec.contains(chart))) return chart;
    while (el && el !== sec) {
      if (isObjectEl(el)) return el;
      el = el.parentElement;
    }
    return null;
  }

  function ensureGuideLayer() {
    if (guideLayer && guideLayer.parentNode) return guideLayer;
    guideLayer = mk('div', 'position:fixed;inset:0;z-index:9993;pointer-events:none;display:none');
    document.body.appendChild(guideLayer);
    return guideLayer;
  }

  function clearGuides() {
    if (!guideLayer) return;
    guideLayer.innerHTML = '';
    guideLayer.style.display = 'none';
  }

  /* 参考线按“页面坐标（section padding-box 内 CSS px）”落位到屏幕。 */
  function showGuides(vline, hline, sec, label) {
    if (!sec || (vline == null && hline == null)) { clearGuides(); return; }
    ensureGuideLayer();
    guideLayer.innerHTML = '';
    guideLayer.style.display = 'block';
    var box = paddingBox(sec);
    var r = sec.getBoundingClientRect();
    var z = viewScale();
    if (vline != null) {
      var gv = mk('div', 'position:fixed;width:0;border-left:1px dashed #FF3B7F;pointer-events:none');
      gv.style.left = Math.round(box.left + vline * z) + 'px';
      gv.style.top = Math.round(r.top) + 'px';
      gv.style.height = Math.round(r.height) + 'px';
      guideLayer.appendChild(gv);
    }
    if (hline != null) {
      var gh = mk('div', 'position:fixed;height:0;border-top:1px dashed #FF3B7F;pointer-events:none');
      gh.style.top = Math.round(box.top + hline * z) + 'px';
      gh.style.left = Math.round(r.left) + 'px';
      gh.style.width = Math.round(r.width) + 'px';
      guideLayer.appendChild(gh);
    }
    if (label) {
      var tip = mk('div', 'position:fixed;padding:2px 8px;background:#FF3B7F;color:#fff;'
        + 'border-radius:6px;white-space:nowrap;pointer-events:none;'
        + 'font:11px/16px "Segoe UI","Microsoft YaHei",sans-serif', label);
      tip.style.left = Math.round(r.left + 8) + 'px';
      tip.style.top = Math.round(r.bottom - 28) + 'px';
      guideLayer.appendChild(tip);
    }
  }

  /* 收集吸附目标线：页面中心 / 页边距 / 其他元素 的左中右、上中下。 */
  function collectSnapTargets(sec, exclude, box) {
    var xs = [], ys = [];
    function pushX(v, label) { if (isFinite(v)) xs.push({ v: v, label: label }); }
    function pushY(v, label) { if (isFinite(v)) ys.push({ v: v, label: label }); }

    pushX(0, '页面左边缘');
    pushX(box.width / 2, '页面中心');
    pushX(box.width, '页面右边缘');
    pushY(0, '页面上边缘');
    pushY(box.height / 2, '页面中心');
    pushY(box.height, '页面下边缘');

    var cs = getComputedStyle(sec);
    var padL = parseFloat(cs.paddingLeft) || 0, padR = parseFloat(cs.paddingRight) || 0;
    var padT = parseFloat(cs.paddingTop) || 0, padB = parseFloat(cs.paddingBottom) || 0;
    pushX(padL, '页面左边距');
    pushX(box.width - padR, '页面右边距');
    pushY(padT, '页面上边距');
    pushY(box.height - padB, '页面下边距');

    var nodes = sec.querySelectorAll('*');
    var z = viewScale();
    for (var i = 0; i < nodes.length; i++) {
      var el = nodes[i];
      if (exclude && exclude.indexOf(el) >= 0) continue;
      if (!isObjectEl(el)) continue;
      var r = el.getBoundingClientRect();
      if (r.width < 1 || r.height < 1) continue;
      var l = (r.left - box.left) / z, t = (r.top - box.top) / z;
      var w = r.width / z, h = r.height / z;
      pushX(l, '元素左边缘'); pushX(l + w / 2, '元素中心'); pushX(l + w, '元素右边缘');
      pushY(t, '元素上边缘'); pushY(t + h / 2, '元素中心'); pushY(t + h, '元素下边缘');
    }
    return { xs: xs, ys: ys };
  }

  function snapAxis(values, list) {
    var best = null;
    for (var i = 0; i < values.length; i++) {
      for (var j = 0; j < list.length; j++) {
        var d = list[j].v - values[i];
        if (Math.abs(d) <= SNAP && (!best || Math.abs(d) < Math.abs(best.d))) {
          best = { d: d, v: list[j].v, label: list[j].label };
        }
      }
    }
    return best;
  }

  /* 移动吸附：返回位置修正量 + 参考线位置；Alt 关闭。 */
  function snapRect(l, t, w, h, sec, exclude, altKey) {
    var res = { dx: 0, dy: 0, vline: null, hline: null, label: '' };
    if (altKey || !sec) return res;
    var box = paddingBox(sec);
    if (!box.width || !box.height) return res;
    var targets = collectSnapTargets(sec, exclude, box);
    var sx = snapAxis([l, l + w / 2, l + w], targets.xs);
    var sy = snapAxis([t, t + h / 2, t + h], targets.ys);
    if (sx) { res.dx = sx.d; res.vline = sx.v; res.label = sx.label; }
    else if (gridSnap) { res.dx = Math.round(l / GRID) * GRID - l; }
    if (sy) { res.dy = sy.d; res.hline = sy.v; res.label = res.label ? (res.label + '、' + sy.label) : sy.label; }
    else if (gridSnap) { res.dy = Math.round(t / GRID) * GRID - t; }
    return res;
  }

  /* 缩放吸附：仅吸附正在移动的边。 */
  function snapResizeEdges(dir, l, t, w, h, sec, altKey) {
    var res = { dl: 0, dt: 0, dw: 0, dh: 0, vline: null, hline: null, label: '' };
    if (altKey || !sec) return res;
    var box = paddingBox(sec);
    if (!box.width || !box.height) return res;
    var targets = collectSnapTargets(sec, [selectedEl], box);
    if (dir.indexOf('e') >= 0) {
      var se = snapAxis([l + w], targets.xs);
      if (se) { res.dw = se.d; res.vline = se.v; res.label = se.label; }
      else if (gridSnap) { res.dw = Math.round((l + w) / GRID) * GRID - (l + w); }
    } else if (dir.indexOf('w') >= 0) {
      var sw = snapAxis([l], targets.xs);
      if (sw) { res.dl = sw.d; res.dw = -sw.d; res.vline = sw.v; res.label = sw.label; }
      else if (gridSnap) { var nl = Math.round(l / GRID) * GRID; res.dl = nl - l; res.dw = -res.dl; }
    }
    if (dir.indexOf('s') >= 0) {
      var ss = snapAxis([t + h], targets.ys);
      if (ss) { res.dh = ss.d; res.hline = ss.v; res.label = res.label ? (res.label + '、' + ss.label) : ss.label; }
      else if (gridSnap) { res.dh = Math.round((t + h) / GRID) * GRID - (t + h); }
    } else if (dir.indexOf('n') >= 0) {
      var sn = snapAxis([t], targets.ys);
      if (sn) { res.dt = sn.d; res.dh = -sn.d; res.hline = sn.v; res.label = res.label ? (res.label + '、' + sn.label) : sn.label; }
      else if (gridSnap) { var nt = Math.round(t / GRID) * GRID; res.dt = nt - t; res.dh = -res.dt; }
    }
    return res;
  }

  function startResize(e, dir) {
    var el = selectedEl;
    if (!el) return;
    var sec = sectionOf(el);
    if (sec) ensureAbsolute(el, sec);

    var startX = e.clientX, startY = e.clientY;
    var startW = el.offsetWidth, startH = el.offsetHeight;
    var startL = parseFloat(el.style.left) || 0;
    var startT = parseFloat(el.style.top) || 0;
    var ratio = startW > 0 && startH > 0 ? startW / startH : 1;
    var before = paper.innerHTML;
    var box = sec ? paddingBox(sec) : null;
    var z = viewScale();

    function move(ev) {
      var ang = currentRot(el) * Math.PI / 180;
      var dx0 = (ev.clientX - startX) / z, dy0 = (ev.clientY - startY) / z;
      // 旋转后手柄方向与屏幕坐标不同，先把位移投影到元素本地轴。
      var dx = dx0 * Math.cos(ang) + dy0 * Math.sin(ang);
      var dy = -dx0 * Math.sin(ang) + dy0 * Math.cos(ang);
      var w = startW, h = startH;
      if (dir.indexOf('e') >= 0) w = startW + dx;
      if (dir.indexOf('w') >= 0) w = startW - dx;
      if (dir.indexOf('s') >= 0) h = startH + dy;
      if (dir.indexOf('n') >= 0) h = startH - dy;
      if (ev.shiftKey) {
        if (dir.indexOf('e') >= 0 || dir.indexOf('w') >= 0) h = w / ratio;
        else w = h * ratio;
      }
      w = Math.max(24, w);
      h = Math.max(24, h);
      var l = dir.indexOf('w') >= 0 ? startL + (startW - w) : startL;
      var t = dir.indexOf('n') >= 0 ? startT + (startH - h) : startT;
      var snap = snapResizeEdges(dir, l, t, w, h, sec, ev.altKey);
      l += snap.dl; t += snap.dt; w += snap.dw; h += snap.dh;
      w = Math.max(24, w);
      h = Math.max(24, h);
      if (snap.vline != null || snap.hline != null || snap.label) {
        showGuides(snap.vline, snap.hline, sec, snap.label ? '已对齐：' + snap.label : '');
      } else {
        clearGuides();
      }
      if (box) {
        w = Math.min(w, box.width);
        h = Math.min(h, box.height);
        l = Math.max(0, Math.min(l, box.width - w));
        t = Math.max(0, Math.min(t, box.height - h));
        el.style.left = Math.round(l) + 'px';
        el.style.top = Math.round(t) + 'px';
      }
      el.style.width = Math.round(w) + 'px';
      el.style.height = Math.round(h) + 'px';
      el.style.maxWidth = 'none';
      requestSync();
    }

    function up() {
      document.removeEventListener('pointermove', move);
      document.removeEventListener('pointerup', up);
      clearGuides();
      if (paper.innerHTML !== before) pushUndoState(before);
      clampAllSections();
      requestSync();
    }

    document.addEventListener('pointermove', move);
    document.addEventListener('pointerup', up);
  }

  /* ---------- 旋转手柄：拖动 ↻ 旋转，角度写入 data-hv-rot（导出 PPTX 时转 a:xfrm/@rot） ---------- */
  function currentRot(el) {
    var v = parseFloat(el && el.getAttribute ? el.getAttribute('data-hv-rot') : '');
    return isNaN(v) ? 0 : v;
  }

  function applyRot(el, deg) {
    var d = Math.round(deg);
    while (d > 180) d -= 360;
    while (d < -180) d += 360;
    if (d === 0) {
      el.removeAttribute('data-hv-rot');
      el.style.transform = '';
      return 0;
    }
    el.setAttribute('data-hv-rot', String(d));
    el.style.transform = 'rotate(' + d + 'deg)';
    return d;
  }

  function startRotate(e) {
    var el = selectedEl;
    if (!el) return;
    var r = el.getBoundingClientRect();
    var cx = r.left + r.width / 2;
    var cy = r.top + r.height / 2;
    var startAngle = Math.atan2(e.clientY - cy, e.clientX - cx);
    var base = currentRot(el);
    var before = paper.innerHTML;

    function move(ev) {
      var a = Math.atan2(ev.clientY - cy, ev.clientX - cx);
      var deg = base + (a - startAngle) * 180 / Math.PI;
      if (ev.shiftKey) deg = Math.round(deg / 15) * 15;
      applyRot(el, deg);
      positionElBox(el);
      requestSync();
    }

    function up() {
      document.removeEventListener('pointermove', move);
      document.removeEventListener('pointerup', up);
      if (paper.innerHTML !== before) pushUndoState(before);
      refreshSelectionChrome();
      requestSync();
      status('已旋转：' + currentRot(el) + '°');
    }

    document.addEventListener('pointermove', move);
    document.addEventListener('pointerup', up);
  }

  function resetRotation() {
    var el = selectionList()[0];
    if (!el) return false;
    var before = paper.innerHTML;
    applyRot(el, 0);
    if (paper.innerHTML !== before) pushUndoState(before);
    refreshSelectionChrome();
    requestSync();
    return true;
  }

  /* ---------- 选中文字 / 对象的内联浮动工具条 ---------- */
  var floatBar = null;
  var floatTextGroup = null;
  var floatObjGroup = null;

  function fbSep(host) {
    var s = mk('div', 'width:1px;height:18px;background:#D7E3EF;margin:0 3px');
    host.appendChild(s);
    return s;
  }

  function fbBtn(host, label, title, fn, extraStyle) {
    var b = mk('button', 'min-width:26px;height:24px;padding:0 6px;border:0;border-radius:5px;'
      + 'background:transparent;color:#0B3A4A;cursor:pointer;'
      + 'font:12px/1 "Segoe UI","Microsoft YaHei",sans-serif;' + (extraStyle || ''));
    b.textContent = label;
    if (title) b.title = title;
    b.addEventListener('pointerdown', function (e) { e.preventDefault(); });
    b.addEventListener('click', function (e) {
      e.preventDefault();
      e.stopPropagation();
      try { fn(); } catch (err) { }
      setTimeout(function () { positionFloatBar(); }, 0);
    });
    host.appendChild(b);
    return b;
  }

  function stepFontSize(delta) {
    var base = 16;
    try {
      var sel = window.getSelection();
      var node = sel && sel.rangeCount ? sel.getRangeAt(0).startContainer : null;
      var host = node && node.nodeType === 1 ? node : (node ? node.parentElement : null);
      if (host) base = parseFloat(getComputedStyle(host).fontSize) || 16;
    } catch (e) { }
    var next = Math.max(8, Math.min(200, Math.round(base + delta)));
    fontSize(next);
  }

  function ensureFloatBar() {
    if (floatBar && floatBar.parentNode) return floatBar;
    floatBar = mk('div', 'position:fixed;z-index:9997;display:none;align-items:center;gap:1px;'
      + 'padding:4px 5px;background:#FFFFFF;border:1px solid #C6D4E2;border-radius:9px;'
      + 'box-shadow:0 6px 20px rgba(10,25,40,.22);white-space:nowrap');
    floatTextGroup = mk('div', 'display:flex;align-items:center;gap:1px');
    floatObjGroup = mk('div', 'display:flex;align-items:center;gap:1px');

    fbBtn(floatTextGroup, 'B', '加粗', function () { cmd('bold'); }, 'font-weight:700');
    fbBtn(floatTextGroup, 'I', '斜体', function () { cmd('italic'); }, 'font-style:italic');
    fbBtn(floatTextGroup, 'U', '下划线', function () { cmd('underline'); }, 'text-decoration:underline');
    fbBtn(floatTextGroup, 'S', '删除线', function () { cmd('strikeThrough'); }, 'text-decoration:line-through');
    fbSep(floatTextGroup);
    fbBtn(floatTextGroup, 'A-', '缩小字号', function () { stepFontSize(-2); });
    fbBtn(floatTextGroup, 'A+', '放大字号', function () { stepFontSize(2); });

    var fbFont = document.createElement('select');
    fbFont.title = '字体';
    var fbFonts = [['', '字体'], ['Microsoft YaHei', '微软雅黑'], ['SimSun', '宋体'],
      ['SimHei', '黑体'], ['KaiTi', '楷体'], ['Arial', 'Arial'],
      ['Calibri', 'Calibri'], ['Georgia', 'Georgia'], ['Times New Roman', 'Times']];
    for (var ff = 0; ff < fbFonts.length; ff++) addOption(fbFont, fbFonts[ff][0], fbFonts[ff][1]);
    fbFont.style.cssText = 'height:24px;max-width:86px;border:1px solid #D7E3EF;border-radius:5px;'
      + 'font-size:12px;background:#fff;color:#0B3A4A';
    fbFont.addEventListener('pointerdown', function (e) { e.stopPropagation(); });
    fbFont.addEventListener('change', function () {
      if (fbFont.value) fontFamily(fbFont.value);
      setTimeout(positionFloatBar, 0);
    });
    floatTextGroup.appendChild(fbFont);

    var fbSize = document.createElement('input');
    fbSize.type = 'number';
    fbSize.min = '8';
    fbSize.max = '200';
    fbSize.value = '16';
    fbSize.title = '字号 (pt)';
    fbSize.style.cssText = 'width:50px;height:24px;border:1px solid #D7E3EF;border-radius:5px;'
      + 'font-size:12px;padding:0 4px;color:#0B3A4A';
    fbSize.addEventListener('change', function () {
      var v = parseInt(fbSize.value, 10);
      if (v >= 8 && v <= 200) fontSize(v);
      setTimeout(positionFloatBar, 0);
    });
    floatTextGroup.appendChild(fbSize);

    var fbLh = document.createElement('select');
    fbLh.title = '行距';
    addOption(fbLh, '', '行距');
    addOption(fbLh, '1', '1.0');
    addOption(fbLh, '1.15', '1.15');
    addOption(fbLh, '1.5', '1.5');
    addOption(fbLh, '2', '2.0');
    fbLh.style.cssText = 'height:24px;max-width:64px;border:1px solid #D7E3EF;border-radius:5px;'
      + 'font-size:12px;background:#fff;color:#0B3A4A';
    fbLh.addEventListener('pointerdown', function (e) { e.stopPropagation(); });
    fbLh.addEventListener('change', function () {
      if (fbLh.value) setLineHeight(fbLh.value);
      setTimeout(positionFloatBar, 0);
    });
    floatTextGroup.appendChild(fbLh);

    fbSep(floatTextGroup);
    var fbColors = ['#111418', '#2E86DE', '#27AE60', '#E67E22', '#E74C3C', '#8E44AD'];
    for (var fi = 0; fi < fbColors.length; fi++) {
      (function (hex) {
        fbBtn(floatTextGroup, '', '文字颜色 ' + hex, function () { foreColor(hex); },
          'width:16px;min-width:16px;height:16px;padding:0;border-radius:50%;background:' + hex);
      })(fbColors[fi]);
    }
    fbSep(floatTextGroup);
    fbBtn(floatTextGroup, '⇤', '左对齐', function () { cmd('justifyLeft'); });
    fbBtn(floatTextGroup, '↔', '居中', function () { cmd('justifyCenter'); });
    fbBtn(floatTextGroup, '⇥', '右对齐', function () { cmd('justifyRight'); });
    fbSep(floatTextGroup);
    fbBtn(floatTextGroup, '•', '项目符号', function () { cmd('insertUnorderedList'); });
    fbBtn(floatTextGroup, '1.', '编号列表', function () { cmd('insertOrderedList'); });

    fbSep(floatObjGroup);
    fbBtn(floatObjGroup, '复制', '复制对象 (Ctrl+D)', function () { duplicateSelection(); });
    fbBtn(floatObjGroup, '删除', '删除对象 (Delete)', function () { deleteSelection(); });
    fbBtn(floatObjGroup, '置顶', '置于最上层', function () { zOrder('front'); });
    fbBtn(floatObjGroup, '置底', '置于最下层', function () { zOrder('back'); });
    fbBtn(floatObjGroup, '↺', '取消旋转', function () { resetRotation(); });

    floatBar.appendChild(floatTextGroup);
    floatBar.appendChild(floatObjGroup);
    document.body.appendChild(floatBar);
    return floatBar;
  }

  function hideFloatBar() {
    if (floatBar) floatBar.style.display = 'none';
  }

  function positionFloatBar() {
    var rect = null, hasText = false, hasObj = false;
    try {
      var sel = window.getSelection();
      if (sel && sel.rangeCount && !sel.isCollapsed && isInPaper(sel.getRangeAt(0).commonAncestorContainer)) {
        var r = sel.getRangeAt(0).getBoundingClientRect();
        if (r && (r.width > 2 || r.height > 2)) { rect = r; hasText = true; }
      }
    } catch (e) { }

    if (!rect) {
      var list = selectionList();
      if (list.length === 1 && list[0].parentNode) {
        rect = list[0].getBoundingClientRect();
        hasObj = true;
      }
    }
    if (!rect || (rect.width < 2 && rect.height < 2)) { hideFloatBar(); return; }

    var bar = ensureFloatBar();
    floatTextGroup.style.display = hasText ? 'flex' : 'none';
    floatObjGroup.style.display = hasObj ? 'flex' : 'none';
    if (!hasText && !hasObj) { hideFloatBar(); return; }

    bar.style.display = 'flex';
    bar.style.left = '0px';
    bar.style.top = '0px';
    var bw = bar.offsetWidth || 240;
    var bh = bar.offsetHeight || 32;
    var vw = window.innerWidth || document.documentElement.clientWidth;
    var vh = window.innerHeight || document.documentElement.clientHeight;
    var left = Math.Min(Math.Max(6, rect.left + rect.width / 2 - bw / 2), Math.max(6, vw - bw - 6));
    // 上移 46px：让出对象框顶部的“拖动 / 旋转”手柄区域，否则小图标选中后手柄会被浮动工具条盖住而无法拖动。
    var top = rect.top - bh - 46;
    if (top < 6) top = Math.min(rect.bottom + 46, Math.max(6, vh - bh - 6));
    bar.style.left = Math.round(left) + 'px';
    bar.style.top = Math.round(top) + 'px';
  }

  /* 拖动 / 缩放 / 绘制结束后，把所有绝对定位元素夹回所在 section。 */
  function clampAllSections() {
    var list = slides();
    for (var i = 0; i < list.length; i++) {
      var sec = list[i];
      var box = paddingBox(sec);
      if (!box.width || !box.height) continue;
      var nodes = sec.querySelectorAll('*');
      for (var j = 0; j < nodes.length; j++) {
        var el = nodes[j];
        var cs;
        try { cs = getComputedStyle(el); } catch (e) { continue; }
        if (cs.position !== 'absolute') continue;
        var op = el.offsetParent;
        if (op && op !== sec) continue;
        if (!el.style.left && !el.style.top) continue;
        var l = parseFloat(el.style.left);
        var t = parseFloat(el.style.top);
        if (isNaN(l)) l = 0;
        if (isNaN(t)) t = 0;
        var r = el.getBoundingClientRect();
        var z = viewScale();
        var w = el.offsetWidth || (r.width / z), h = el.offsetHeight || (r.height / z);
        if (w > box.width) { w = box.width; el.style.width = Math.round(w) + 'px'; }
        if (h > box.height && cs.height !== 'auto') { h = box.height; el.style.height = Math.round(h) + 'px'; }
        var nl = Math.max(0, Math.min(l, Math.max(0, box.width - w)));
        var nt = Math.max(0, Math.min(t, Math.max(0, box.height - h)));
        if (Math.abs(nl - l) > 0.5) el.style.left = Math.round(nl) + 'px';
        if (Math.abs(nt - t) > 0.5) el.style.top = Math.round(nt) + 'px';
      }
    }
    /* 拖动 / 缩放图表后，把新几何写回 img，保证导出 pptx 位置与尺寸一致。 */
    syncAllChartExportBoxes();
  }

  /* ---------- 整页选中：页面高亮环 + 浮动工具条（body 级，不入正文） ---------- */
  function ensureSectionChrome() {
    if (sectionRing && sectionRing.parentNode) return;
    sectionRing = mk('div', 'position:fixed;z-index:9991;pointer-events:none;display:none;'
      + 'border:2px dashed #27AE60;border-radius:12px;box-sizing:border-box;'
      + 'box-shadow:0 0 0 3px rgba(39,174,96,.12)');
    sectionRing.appendChild(mk('div', 'position:absolute;left:0;top:-24px;padding:1px 8px;'
      + 'background:#27AE60;color:#fff;border-radius:8px;white-space:nowrap;'
      + 'font:11px/18px "Segoe UI","Microsoft YaHei",sans-serif', '整页选中'));
    document.body.appendChild(sectionRing);

    sectionBar = mk('div', 'position:fixed;z-index:9995;display:none;gap:6px;padding:4px 6px;'
      + 'background:#FFFFFF;border:1px solid #C6D4E2;border-radius:8px;'
      + 'box-shadow:0 4px 14px rgba(10,25,40,.25);'
      + 'font:12px/20px "Segoe UI","Microsoft YaHei",sans-serif');
    sectionBar.style.display = 'none';
    addBarBtn(sectionBar, '复制页', function () { copySection(); });
    addBarBtn(sectionBar, '删除页', function () { deleteSection(); });
    addBarBtn(sectionBar, '背景', function () { showBackgroundModal(); });
    addBarBtn(sectionBar, '取消选择', function () { clearSectionSelection(); });
    sectionBar.addEventListener('pointerdown', function (e) { e.stopPropagation(); });
    document.body.appendChild(sectionBar);
  }

  function addBarBtn(host, text, fn) {
    var b = mk('button', 'padding:2px 9px;border:1px solid #C6D4E2;border-radius:6px;'
      + 'background:#F4F9FC;color:#0B3A4A;cursor:pointer;'
      + 'font:12px/20px "Segoe UI","Microsoft YaHei",sans-serif', text);
    b.addEventListener('click', function (e) { e.preventDefault(); e.stopPropagation(); fn(); });
    host.appendChild(b);
    return b;
  }

  function selectSection(sec) {
    if (!sec) return;
    clearElementSelection();
    selectedSection = sec;
    ensureSectionChrome();
    var range = document.createRange();
    try { range.selectNodeContents(sec); } catch (e) { return; }
    if (setSelectionRange(range)) savedRange = range.cloneRange();
    positionSectionChrome(sec);
    postSelectionInfo();
  }

  function clearSectionSelection() {
    selectedSection = null;
    hideSectionChrome();
    postSelectionInfo();
  }

  function hideSectionChrome() {
    if (sectionRing) sectionRing.style.display = 'none';
    if (sectionBar) sectionBar.style.display = 'none';
  }

  function positionSectionChrome(sec) {
    if (!sectionRing || !sectionBar) return;
    var r = sec.getBoundingClientRect();
    var vw = window.innerWidth || document.documentElement.clientWidth;
    var vh = window.innerHeight || document.documentElement.clientHeight;
    if (r.bottom < 0 || r.top > vh) { sectionRing.style.display = 'none'; sectionBar.style.display = 'none'; return; }
    sectionRing.style.display = 'block';
    sectionRing.style.left = Math.round(r.left - 2) + 'px';
    sectionRing.style.top = Math.round(r.top - 2) + 'px';
    sectionRing.style.width = Math.max(1, Math.round(r.width + 4)) + 'px';
    sectionRing.style.height = Math.max(1, Math.round(r.height + 4)) + 'px';
    sectionBar.style.display = 'flex';
    var bw = sectionBar.offsetWidth || 250;
    var bh = sectionBar.offsetHeight || 30;
    var left = Math.min(Math.max(6, r.right - bw), vw - bw - 6);
    var top = r.top - bh - 8;
    if (top < 6) top = Math.min(r.top + 8, vh - bh - 6);
    sectionBar.style.left = Math.round(left) + 'px';
    sectionBar.style.top = Math.round(top) + 'px';
  }

  function copySection() {
    var sec = selectedSection;
    if (!sec || !sec.parentNode) return;
    var before = paper.innerHTML;
    var clone = sec.cloneNode(true);
    sec.parentNode.insertBefore(clone, sec.nextSibling);
    pushUndoState(before);
    var idx = slides().indexOf(clone);
    post({ type: 'slides-changed', action: 'copy', index: idx });
    status('已复制当前页');
    requestSync();
  }

  function deleteSection() {
    var sec = selectedSection;
    if (!sec || !sec.parentNode) return;
    var list = slides();
    if (list.length <= 1) { toast('至少保留一页幻灯片'); return; }
    var before = paper.innerHTML;
    var idx = list.indexOf(sec);
    sec.parentNode.removeChild(sec);
    pushUndoState(before);
    clearSectionSelection();
    var rest = slides().length;
    post({ type: 'slides-changed', action: 'delete', index: Math.max(0, Math.min(idx, rest - 1)) });
    status('已删除当前页');
  }

  /* ---------- 通用模态框（替代 prompt：WebView2 可能禁用脚本对话框） ---------- */
  function showModal(panel, confirm) {
    closeModal();
    var mask = mk('div', 'position:fixed;inset:0;background:rgba(8,18,28,.45);z-index:10000;'
      + 'display:flex;align-items:center;justify-content:center;padding:16px;box-sizing:border-box');
    mask.className = 'hv-modal';
    var shell = mk('div', 'background:#fff;color:#111418;border-radius:12px;padding:16px 18px;'
      + 'width:min(440px,94vw);max-height:86vh;overflow:auto;box-sizing:border-box;'
      + 'box-shadow:0 18px 48px rgba(0,0,0,.35);'
      + 'font:14px/1.6 "Segoe UI","Microsoft YaHei",sans-serif');
    shell.appendChild(panel);
    mask.appendChild(shell);
    mask.addEventListener('pointerdown', function (e) { if (e.target === mask) closeModal(); });
    mask.addEventListener('keydown', function (e) {
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); closeModal(); return; }
      if (e.key === 'Enter' && !e.shiftKey && typeof confirm === 'function') {
        var tag = e.target && e.target.tagName;
        if (tag === 'TEXTAREA' || tag === 'SELECT' || tag === 'BUTTON'
          || (e.target && e.target.type === 'file')) return;
        e.preventDefault();
        e.stopPropagation();
        confirm();
      }
    });
    document.body.appendChild(mask);
    activeModal = mask;
    var focusable = shell.querySelector('input:not([type=file]),select,textarea,button');
    if (focusable) {
      setTimeout(function () {
        try { focusable.focus(); if (focusable.select) focusable.select(); } catch (e) { }
      }, 0);
    }
    return mask;
  }

  function closeModal() {
    if (activeModal && activeModal.parentNode) activeModal.parentNode.removeChild(activeModal);
    activeModal = null;
  }

  function field(label, control) {
    var wrap = mk('div', 'margin:0 0 10px');
    wrap.appendChild(mk('div', 'font-size:12px;color:#5B7284;margin-bottom:4px', label));
    control.style.cssText = (control.style.cssText ? control.style.cssText + ';' : '')
      + 'width:100%;box-sizing:border-box;padding:6px 8px;border:1px solid #C6D4E2;'
      + 'border-radius:6px;font-size:14px;background:#fff;color:#111418';
    wrap.appendChild(control);
    return wrap;
  }

  function addOption(select, value, text) {
    var op = document.createElement('option');
    op.value = value;
    op.textContent = text;
    select.appendChild(op);
  }

  function modalButton(text, primary) {
    return mk('button', 'padding:6px 14px;border-radius:8px;cursor:pointer;'
      + 'font:13px/18px "Segoe UI","Microsoft YaHei",sans-serif;'
      + (primary ? 'border:1px solid #00A6C0;background:#00A6C0;color:#fff'
        : 'border:1px solid #C6D4E2;background:#fff;color:#234'), text);
  }

  /* ---------- 新建幻灯片 ---------- */
  function showNewSlideModal(kind, atIndex) {
    var preset = kind === 'title' ? '标题页' : (kind === 'two' ? '对比页' : '新幻灯片');
    var kindLabel = kind === 'title' ? '标题页' : (kind === 'two' ? '两栏对比页' : '标题 + 要点');

    var panel = mk('div');
    panel.appendChild(mk('h3', 'margin:0 0 8px;font-size:16px;color:#111418', '新建幻灯片'));
    panel.appendChild(mk('div', 'font-size:12px;color:#5B7284;margin:0 0 12px', '版式：' + kindLabel));

    var titleInput = mk('input');
    titleInput.type = 'text';
    titleInput.value = preset;
    var subInput = mk('input');
    subInput.type = 'text';
    subInput.value = '';

    panel.appendChild(field('标题', titleInput));
    panel.appendChild(field('副标题 / 要点（可留空）', subInput));

    var buttons = mk('div', 'display:flex;justify-content:flex-end;gap:8px;margin-top:10px');
    var cancel = modalButton('取消', false);
    var ok = modalButton('确定', true);
    buttons.appendChild(cancel);
    buttons.appendChild(ok);
    panel.appendChild(buttons);

    function confirm() {
      var title = (titleInput.value || '').trim() || preset;
      var sub = (subInput.value || '').trim();
      closeModal();
      insertSlide(kind, title, sub, atIndex);
      return true;
    }

    ok.addEventListener('click', function (e) { e.preventDefault(); confirm(); });
    cancel.addEventListener('click', function (e) { e.preventDefault(); closeModal(); });
    showModal(panel, confirm);
  }

  function insertSlide(kind, title, sub, atIndex) {
    var before = paper.innerHTML;
    var html;
    if (kind === 'title') {
      html = '<section class="slide"><h1>' + esc(title || '标题页') + '</h1>'
        + (sub ? '<p>' + esc(sub) + '</p>' : '<p>副标题 / 演讲人</p>')
        + '</section>';
    } else if (kind === 'two') {
      html = '<section class="slide"><h1>' + esc(title || '对比页') + '</h1>'
        + '<div style="display:flex;gap:18px;flex-wrap:wrap">'
        + '<div style="flex:1 1 240px"><h3>左栏</h3><p>' + (sub ? esc(sub) : '在此输入…') + '</p></div>'
        + '<div style="flex:1 1 240px"><h3>右栏</h3><p>在此输入…</p></div></div></section>';
    } else {
      html = '<section class="slide"><h1>' + esc(title || '新幻灯片') + '</h1><ul>'
        + (sub ? '<li>' + esc(sub) + '</li>' : '')
        + '<li>要点二</li><li>要点三</li></ul></section>';
    }

    var holder = document.createElement('div');
    holder.innerHTML = html;
    var sec = holder.firstElementChild;
    if (!sec) return;

    var list = slides();
    var anchor = (typeof atIndex === 'number' && atIndex >= 0 && atIndex < list.length)
      ? list[atIndex] : currentSection();
    if (anchor && anchor.parentNode) anchor.parentNode.insertBefore(sec, anchor.nextSibling);
    else if (list.length) list[list.length - 1].parentNode.appendChild(sec);
    else paper.appendChild(sec);

    pushUndoState(before);
    var idx = slides().indexOf(sec);
    status('已新建幻灯片（第 ' + (idx + 1) + ' 页）');
    post({ type: 'slides-changed', action: 'insert', index: idx });
    setTimeout(function () {
      try {
        if (window.__hvx && window.__hvx.goto) window.__hvx.goto(idx, true);
        else sec.scrollIntoView({ block: 'center' });
      } catch (e) {
        try { sec.scrollIntoView({ block: 'center' }); } catch (e2) { }
      }
      requestSync();
    }, 40);
  }

  /* ---------- 网页 iframe：16:9 容器 + 8s 超时占位 ---------- */
  function normalizeUrl(url) {
    var text = String(url || '').trim();
    if (!text) return '';
    if (!/^[a-zA-Z][a-zA-Z0-9+.-]*:/.test(text)) text = 'https://' + text;
    return text;
  }

  function frameHtml(url) {
    return '<div class="html-embed"><iframe src="' + esc(url) + '" loading="lazy"'
      + ' allow="autoplay; fullscreen; clipboard-write"></iframe></div><p><br></p>';
  }

  function showFrameModal() {
    var panel = mk('div');
    panel.appendChild(mk('h3', 'margin:0 0 12px;font-size:16px;color:#111418', '插入网页 / 交互程序'));
    var urlInput = mk('input');
    urlInput.type = 'text';
    urlInput.value = 'https://';
    panel.appendChild(field('网址', urlInput));
    panel.appendChild(mk('div', 'font-size:11px;color:#5B7284;margin:0 0 10px',
      '插入为 16:9 内嵌窗口；加载失败或 8 秒未完成时会显示占位与链接。'));

    var buttons = mk('div', 'display:flex;justify-content:flex-end;gap:8px;margin-top:6px');
    var cancel = modalButton('取消', false);
    var ok = modalButton('插入', true);
    buttons.appendChild(cancel);
    buttons.appendChild(ok);
    panel.appendChild(buttons);

    function confirm() {
      var url = normalizeUrl(urlInput.value);
      if (!url || url === 'https://') { toast('请输入网页地址'); return false; }
      closeModal();
      var node = insertHtml(frameHtml(url));
      if (node) selectElement(node);
      status('已插入网页：' + url);
      return true;
    }

    ok.addEventListener('click', function (e) { e.preventDefault(); confirm(); });
    cancel.addEventListener('click', function (e) { e.preventDefault(); closeModal(); });
    showModal(panel, confirm);
  }

  function attachFrameWatch(frame) {
    var src = frame.getAttribute('src') || '';
    var timer = setTimeout(function () { showFrameError(frame, src); }, 8000);
    frame.addEventListener('load', function () {
      clearTimeout(timer);
      hideFrameError(frame);
    });
  }

  function watchFrames() {
    var frames = paper.querySelectorAll('iframe');
    for (var i = 0; i < frames.length; i++) {
      var f = frames[i];
      if (watchedFrames.has(f)) continue;
      watchedFrames.add(f);
      attachFrameWatch(f);
    }
  }

  function removeFrameError(index) {
    var fe = frameErrors[index];
    if (fe && fe.box && fe.box.parentNode) fe.box.parentNode.removeChild(fe.box);
    frameErrors.splice(index, 1);
  }

  function hideFrameError(frame) {
    for (var i = frameErrors.length - 1; i >= 0; i--) {
      if (frameErrors[i].frame === frame) removeFrameError(i);
    }
  }

  function showFrameError(frame, src) {
    hideFrameError(frame);
    var box = mk('div', 'position:fixed;z-index:9994;box-sizing:border-box;padding:12px;'
      + 'display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;'
      + 'background:#F7FAFC;color:#111418;border:1px dashed #C42B1C;border-radius:8px;'
      + 'font:13px/1.6 "Segoe UI","Microsoft YaHei",sans-serif;text-align:center;'
      + 'box-shadow:0 8px 24px rgba(10,25,40,.18)');
    box.appendChild(mk('div', 'font-weight:600;color:#C42B1C', '网页加载失败'));
    box.appendChild(mk('div', 'font-size:11px;color:#5B7284;word-break:break-all;max-width:100%;'
      + 'max-height:48px;overflow:hidden;text-overflow:ellipsis', src || '（无效地址）'));
    var retry = mk('button', 'padding:4px 10px;border:1px solid #00C8E0;border-radius:6px;'
      + 'background:#fff;color:#0B6C7C;cursor:pointer;'
      + 'font:12px/18px "Segoe UI","Microsoft YaHei",sans-serif', '重试');
    retry.addEventListener('click', function () {
      hideFrameError(frame);
      try { frame.src = src || frame.src; } catch (e) { }
      attachFrameWatch(frame);
    });
    box.appendChild(retry);
    document.body.appendChild(box);
    frameErrors.push({ frame: frame, box: box });
    syncChrome();
  }

  /* ---------- 背景（纯色 / 图片 Base64） ---------- */
  function resolveBgTargets(scope, start, end, host) {
    var list = slides();
    if (!list.length) return [paper];
    if (scope === 'all') return list;
    if (scope === 'range') {
      var a = Math.max(1, start) - 1;
      var b = Math.max(a + 1, end);
      return list.slice(a, b);
    }
    var target = host && list.indexOf(host) >= 0 ? host : (currentSection() || list[0]);
    return [target];
  }

  function applyBackgroundTo(targets, mode, value) {
    for (var i = 0; i < targets.length; i++) {
      var el = targets[i];
      if (!el) continue;
      if (mode === 'image') {
        el.style.backgroundImage = 'url("' + String(value).replace(/"/g, '%22') + '")';
        el.style.backgroundSize = 'cover';
        el.style.backgroundPosition = 'center';
        el.style.backgroundRepeat = 'no-repeat';
      } else {
        el.style.background = value;
        el.style.backgroundImage = 'none';
        el.style.backgroundSize = '';
        el.style.backgroundPosition = '';
        el.style.backgroundRepeat = '';
      }
    }
  }

  function showBackgroundModal() {
    var list = slides();
    var host = selectedSection || currentSection() || (list.length ? list[0] : paper);
    var currentColor = '#F7FAFC';
    try {
      var rgb = getComputedStyle(host).backgroundColor;
      if (rgb && /^rgb/i.test(rgb)) currentColor = rgbToHex(rgb);
    } catch (e) { }

    var panel = mk('div');
    panel.appendChild(mk('h3', 'margin:0 0 12px;font-size:16px;color:#111418', '幻灯片背景'));

    var typeSel = mk('select');
    addOption(typeSel, 'color', '纯色');
    addOption(typeSel, 'image', '图片');

    var colorInput = mk('input');
    colorInput.type = 'color';
    colorInput.value = currentColor;
    var colorRow = field('背景颜色', colorInput);

    var bgData = '';
    var fileInput = mk('input');
    fileInput.type = 'file';
    fileInput.accept = 'image/*';
    var fileName = mk('div', 'font-size:11px;color:#5B7284;margin-top:4px',
      '未选择（图片以 Base64 内嵌，随文档保存）');
    var fileRow = mk('div', 'margin:0 0 10px;display:none');
    fileRow.appendChild(mk('div', 'font-size:12px;color:#5B7284;margin-bottom:4px', '背景图片'));
    fileRow.appendChild(fileInput);
    fileRow.appendChild(fileName);

    var scopeSel = mk('select');
    addOption(scopeSel, 'current', '当前页');
    addOption(scopeSel, 'all', '全部页');
    addOption(scopeSel, 'range', '指定页范围');
    var scopeRow = field('应用范围', scopeSel);

    var startInput = mk('input');
    startInput.type = 'number';
    startInput.min = '1';
    startInput.value = '1';
    var endInput = mk('input');
    endInput.type = 'number';
    endInput.min = '1';
    endInput.value = String(Math.max(1, list.length));
    var rangeRow = mk('div', 'display:none;gap:8px;margin:0 0 10px');
    rangeRow.appendChild(field('起始页', startInput));
    rangeRow.appendChild(field('结束页', endInput));

    fileInput.addEventListener('change', function () {
      var f = fileInput.files && fileInput.files[0];
      if (!f) return;
      var reader = new FileReader();
      reader.onload = function () {
        bgData = String(reader.result || '');
        fileName.textContent = f.name + '（已读取）';
      };
      reader.onerror = function () { toast('读取图片失败'); };
      reader.readAsDataURL(f);
    });

    typeSel.addEventListener('change', function () {
      var isImage = typeSel.value === 'image';
      colorRow.style.display = isImage ? 'none' : 'block';
      fileRow.style.display = isImage ? 'block' : 'none';
    });
    scopeSel.addEventListener('change', function () {
      rangeRow.style.display = scopeSel.value === 'range' ? 'flex' : 'none';
    });

    panel.appendChild(field('背景类型', typeSel));
    panel.appendChild(colorRow);
    panel.appendChild(fileRow);
    panel.appendChild(scopeRow);
    panel.appendChild(rangeRow);
    panel.appendChild(mk('div', 'font-size:11px;color:#5B7284;margin:4px 0 10px',
      '范围按幻灯片页计算；整篇没有 section 时只作用于编辑视图。'));

    var buttons = mk('div', 'display:flex;justify-content:flex-end;gap:8px;margin-top:6px');
    var cancel = modalButton('取消', false);
    var apply = modalButton('应用背景', true);
    buttons.appendChild(cancel);
    buttons.appendChild(apply);
    panel.appendChild(buttons);

    function confirm() {
      var mode = typeSel.value;
      var value = mode === 'image' ? bgData : colorInput.value;
      if (mode === 'image' && !value) { toast('请先选择背景图片'); return false; }
      var targets = resolveBgTargets(scopeSel.value,
        parseInt(startInput.value, 10) || 1,
        parseInt(endInput.value, 10) || 1,
        host);
      var before = paper.innerHTML;
      applyBackgroundTo(targets, mode, value);
      if (paper.innerHTML !== before) pushUndoState(before);
      closeModal();
      status('背景已应用到 ' + targets.length + ' 页');
      post({ type: 'slides-changed', action: 'background' });
      return true;
    }

    apply.addEventListener('click', function (e) { e.preventDefault(); confirm(); });
    cancel.addEventListener('click', function (e) { e.preventDefault(); closeModal(); });
    showModal(panel, confirm);
  }

  function rgbToHex(rgb) {
    var m = String(rgb).match(/rgba?\(([^)]+)\)/);
    if (!m) return '#F7FAFC';
    var p = m[1].split(',').map(function (v) { return parseInt(v, 10); });
    function h(n) {
      n = Math.max(0, Math.min(255, isNaN(n) ? 0 : n));
      var s = n.toString(16);
      return s.length === 1 ? '0' + s : s;
    }
    return '#' + h(p[0]) + h(p[1]) + h(p[2]);
  }

  /* ---------- 图片裁剪：九宫格遮罩 ---------- */
  function enterCrop(img) {
    if (!img || img.tagName !== 'IMG') return;
    exitCrop();
    var rect = img.getBoundingClientRect();
    var layer = mk('div', 'position:fixed;inset:0;z-index:9999;pointer-events:none');
    var maskBox = mk('div', 'position:fixed;box-sizing:border-box;border:1px dashed #fff;'
      + 'box-shadow:0 0 0 9999px rgba(0,0,0,.45);pointer-events:auto;cursor:move;'
      + 'background-image:linear-gradient(to right,rgba(255,255,255,.35) 1px,transparent 1px),'
      + 'linear-gradient(to bottom,rgba(255,255,255,.35) 1px,transparent 1px);'
      + 'background-size:33.333% 33.333%');
    layer.appendChild(maskBox);

    cropState = { img: img, l: 0.1, t: 0.1, r: 0.1, b: 0.1, layer: layer, maskBox: maskBox };

    var dirs = ['nw', 'n', 'ne', 'e', 'se', 's', 'sw', 'w'];
    for (var i = 0; i < dirs.length; i++) {
      var d = dirs[i];
      var h = mk('div', 'position:absolute;width:11px;height:11px;margin:-6px 0 0 -6px;'
        + 'background:#fff;border:1px solid #00A6C0;border-radius:2px;pointer-events:auto');
      h.style.left = HANDLE_POS[d][0];
      h.style.top = HANDLE_POS[d][1];
      h.style.cursor = HANDLE_CURSOR[d];
      (function (dir) {
        h.addEventListener('pointerdown', function (e) { startCropDrag(e, dir); });
      })(d);
      maskBox.appendChild(h);
    }
    maskBox.addEventListener('pointerdown', function (e) {
      if (e.target === maskBox) startCropDrag(e, 'move');
    });

    var bar = mk('div', 'position:fixed;left:50%;bottom:28px;transform:translateX(-50%);'
      + 'z-index:10001;display:flex;gap:8px;padding:6px 8px;background:#fff;'
      + 'border:1px solid #C6D4E2;border-radius:10px;box-shadow:0 10px 28px rgba(0,0,0,.25);'
      + 'pointer-events:auto');
    var cancel = modalButton('取消', false);
    var ok = modalButton('应用裁剪', true);
    cancel.addEventListener('click', function (e) { e.preventDefault(); exitCrop(); });
    ok.addEventListener('click', function (e) { e.preventDefault(); confirmCrop(); });
    bar.appendChild(cancel);
    bar.appendChild(ok);
    layer.appendChild(bar);

    document.body.appendChild(layer);
    positionCrop();
  }

  function exitCrop() {
    if (cropState && cropState.layer && cropState.layer.parentNode) {
      cropState.layer.parentNode.removeChild(cropState.layer);
    }
    cropState = null;
  }

  function positionCrop() {
    if (!cropState) return;
    var img = cropState.img;
    if (!img.parentNode) { exitCrop(); return; }
    var rect = img.getBoundingClientRect();
    var s = cropState;
    var left = rect.left + rect.width * s.l;
    var top = rect.top + rect.height * s.t;
    var width = Math.max(8, rect.width * (1 - s.l - s.r));
    var height = Math.max(8, rect.height * (1 - s.t - s.b));
    var m = s.maskBox;
    m.style.left = Math.round(left) + 'px';
    m.style.top = Math.round(top) + 'px';
    m.style.width = Math.round(width) + 'px';
    m.style.height = Math.round(height) + 'px';
  }

  function startCropDrag(e, mode) {
    if (!cropState) return;
    e.preventDefault();
    e.stopPropagation();
    var img = cropState.img;
    var rect = img.getBoundingClientRect();
    var startX = e.clientX, startY = e.clientY;
    var startL = cropState.l, startT = cropState.t, startR = cropState.r, startB = cropState.b;
    var wFrac = 1 - startL - startR;
    var hFrac = 1 - startT - startB;

    function move(ev) {
      var dx = (ev.clientX - startX) / Math.max(1, rect.width);
      var dy = (ev.clientY - startY) / Math.max(1, rect.height);
      var l = startL, t = startT, r = startR, b = startB;
      if (mode === 'move') {
        l = Math.max(0, Math.min(startL + dx, 1 - wFrac));
        t = Math.max(0, Math.min(startT + dy, 1 - hFrac));
        r = 1 - l - wFrac;
        b = 1 - t - hFrac;
      } else {
        if (mode.indexOf('w') >= 0) l = Math.max(0, Math.min(startL + dx, 1 - startR - 0.05));
        if (mode.indexOf('e') >= 0) r = Math.max(0, Math.min(startR - dx, 1 - startL - 0.05));
        if (mode.indexOf('n') >= 0) t = Math.max(0, Math.min(startT + dy, 1 - startB - 0.05));
        if (mode.indexOf('s') >= 0) b = Math.max(0, Math.min(startB - dy, 1 - startT - 0.05));
      }
      cropState.l = l;
      cropState.t = t;
      cropState.r = r;
      cropState.b = b;
      positionCrop();
    }

    function up() {
      document.removeEventListener('pointermove', move);
      document.removeEventListener('pointerup', up);
    }

    document.addEventListener('pointermove', move);
    document.addEventListener('pointerup', up);
  }

  function confirmCrop() {
    if (!cropState) return;
    var img = cropState.img;
    var rect = img.getBoundingClientRect();
    var l = Math.max(0, Math.min(1, cropState.l));
    var t = Math.max(0, Math.min(1, cropState.t));
    var r = Math.max(0, Math.min(1, cropState.r));
    var b = Math.max(0, Math.min(1, cropState.b));
    var sec = sectionOf(img);
    var before = paper.innerHTML;
    var z = viewScale();
    var baseW = rect.width / z, baseH = rect.height / z;

    var nw = Math.max(24, baseW * (1 - l - r));
    var nh = Math.max(24, baseH * (1 - t - b));
    img.style.objectFit = 'cover';
    img.style.objectPosition = Math.round((l + (1 - l - r) / 2) * 100) + '% '
      + Math.round((t + (1 - t - b) / 2) * 100) + '%';
    img.style.clipPath = 'inset(0%)';
    if (sec) {
      ensureAbsolute(img, sec);
      var box = paddingBox(sec);
      var il = parseFloat(img.style.left) || 0;
      var it = parseFloat(img.style.top) || 0;
      img.style.width = Math.round(nw) + 'px';
      img.style.height = Math.round(nh) + 'px';
      img.style.maxWidth = 'none';
      img.style.left = Math.round(Math.max(0, Math.min(il + baseW * l, box.width - nw))) + 'px';
      img.style.top = Math.round(Math.max(0, Math.min(it + baseH * t, box.height - nh))) + 'px';
    } else {
      img.style.width = Math.round(nw) + 'px';
      img.style.height = Math.round(nh) + 'px';
    }

    if (paper.innerHTML !== before) pushUndoState(before);
    exitCrop();
    selectElement(img);
    status('已裁剪图片');
  }

  /* ---------- 键盘：Ctrl+A 作用域、Ctrl+Z/Y ---------- */
  function editableHost(node) {
    var el = node;
    if (!el) return null;
    if (el.nodeType === 3) el = el.parentElement;
    while (el && el !== paper) {
      if (el.getAttribute) {
        var ce = el.getAttribute('contenteditable');
        if (ce === 'true' || ce === '') return el;
      }
      el = el.parentElement;
    }
    return null;
  }

  document.addEventListener('keydown', function (e) {
    var t = e.target;
    if (t && t.closest && t.closest('.hv-modal')) return;
    if (t && (t.tagName === 'INPUT' || t.tagName === 'TEXTAREA' || t.tagName === 'SELECT')) return;

    if (e.key === 'Escape' && cropState) {
      e.preventDefault();
      exitCrop();
      return;
    }

    var editing = !!editableHost(t);
    var list = selectionList();

    /* 删除 / 方向键微移（文本框编辑态让位给原生编辑） */
    if (!editing && list.length) {
      if (e.key === 'Delete' || e.key === 'Backspace') {
        e.preventDefault();
        deleteSelection();
        return;
      }
      if (e.key === 'ArrowLeft' || e.key === 'ArrowRight' || e.key === 'ArrowUp' || e.key === 'ArrowDown') {
        e.preventDefault();
        var step = e.shiftKey ? 10 : 1;
        var adx = e.key === 'ArrowLeft' ? -step : e.key === 'ArrowRight' ? step : 0;
        var ady = e.key === 'ArrowUp' ? -step : e.key === 'ArrowDown' ? step : 0;
        moveSelection(adx, ady);
        return;
      }
    }

    var meta = e.ctrlKey || e.metaKey;
    if (!meta) return;
    var key = (e.key || '').toLowerCase();

    /* Ctrl+D 复制选中元素（偏移 12px） */
    if (key === 'd') {
      if (editing) return;
      e.preventDefault();
      duplicateSelection();
      return;
    }

    /* Ctrl+Shift+G 切换 8px 网格吸附 */
    if (key === 'g' && e.shiftKey) {
      if (editing) return;
      e.preventDefault();
      toggleGridSnap();
      return;
    }

    /* Ctrl+] / Ctrl+[ 层级（配合 Shift 置顶/置底） */
    if (e.key === ']' || e.key === '}') {
      if (editing) return;
      e.preventDefault();
      zOrder(e.shiftKey || e.key === '}' ? 'front' : 'up');
      return;
    }
    if (e.key === '[' || e.key === '{') {
      if (editing) return;
      e.preventDefault();
      zOrder(e.shiftKey || e.key === '{' ? 'back' : 'down');
      return;
    }

    if (key === 'a') {
      if (editing) {
        e.preventDefault();
        var range = document.createRange();
        range.selectNodeContents(editing);
        if (setSelectionRange(range)) savedRange = range.cloneRange();
        return;
      }
      var sec = sectionOf(t) || currentSection();
      if (sec) {
        e.preventDefault();
        selectSection(sec);
      } else {
        e.preventDefault();
        var pr = document.createRange();
        pr.selectNodeContents(paper);
        if (setSelectionRange(pr)) savedRange = pr.cloneRange();
      }
      return;
    }

    if (key === 'z') {
      if (editing) return; // 文本框内保留浏览器原生撤销，避免整体 innerHTML 回滚打断输入
      flushTypingUndo();
      e.preventDefault();
      if (e.shiftKey) redo(); else undo();
      return;
    }

    if (key === 'y') {
      if (editing) return;
      flushTypingUndo();
      e.preventDefault();
      redo();
    }
  }, true);

  /* ---------- 元素操作：删除 / 复制 / 微移 / 层级 / 网格 ---------- */
  function deleteSelection() {
    var list = selectionList();
    if (!list.length) return 0;
    var before = paper.innerHTML;
    for (var i = 0; i < list.length; i++) {
      if (list[i].parentNode) list[i].parentNode.removeChild(list[i]);
    }
    clearElementSelection();
    if (paper.innerHTML !== before) pushUndoState(before);
    status('已删除 ' + list.length + ' 个元素');
    requestSync();
    return list.length;
  }

  function moveSelection(dx, dy) {
    var list = selectionList();
    if (!list.length) return false;
    var before = paper.innerHTML;
    for (var i = 0; i < list.length; i++) {
      var el = list[i];
      var sec = sectionOf(el);
      if (!sec) continue;
      ensureAbsolute(el, sec);
      var box = paddingBox(sec);
      var l = (parseFloat(el.style.left) || 0) + dx;
      var t = (parseFloat(el.style.top) || 0) + dy;
      l = Math.max(0, Math.min(l, Math.max(0, box.width - el.offsetWidth)));
      t = Math.max(0, Math.min(t, Math.max(0, box.height - el.offsetHeight)));
      el.style.left = Math.round(l) + 'px';
      el.style.top = Math.round(t) + 'px';
    }
    if (paper.innerHTML !== before) pushUndoState(before);
    requestSync();
    return true;
  }

  function duplicateSelection() {
    var list = selectionList();
    if (!list.length) return false;
    var before = paper.innerHTML;
    var clones = [];
    for (var i = 0; i < list.length; i++) {
      var el = list[i];
      var sec = sectionOf(el);
      if (!sec || !el.parentNode) continue;
      var c = el.cloneNode(true);
      el.parentNode.insertBefore(c, el.nextSibling);
      ensureAbsolute(c, sec);
      var box = paddingBox(sec);
      var l = (parseFloat(c.style.left) || 0) + 12;
      var t = (parseFloat(c.style.top) || 0) + 12;
      l = Math.max(0, Math.min(l, Math.max(0, box.width - c.offsetWidth)));
      t = Math.max(0, Math.min(t, Math.max(0, box.height - c.offsetHeight)));
      c.style.left = Math.round(l) + 'px';
      c.style.top = Math.round(t) + 'px';
      clones.push(c);
    }
    if (!clones.length) return false;
    if (paper.innerHTML !== before) pushUndoState(before);
    selection = clones;
    selectedEl = clones[0];
    refreshSelectionChrome();
    status('已复制 ' + clones.length + ' 个元素');
    requestSync();
    return true;
  }

  function zOrder(mode) {
    var list = selectionList();
    if (!list.length) return false;
    var before = paper.innerHTML;
    var i, el;
    for (i = 0; i < list.length; i++) {
      el = list[i];
      try {
        if (getComputedStyle(el).position === 'static') el.style.position = 'relative';
      } catch (e) { }
    }
    function zi(node) {
      var v = parseInt(node.style.zIndex, 10);
      if (isNaN(v)) {
        try { v = parseInt(getComputedStyle(node).zIndex, 10); } catch (e) { v = 0; }
      }
      return isNaN(v) ? 0 : v;
    }
    if (mode === 'front' || mode === 'back') {
      var parent = list[0].parentNode;
      var maxZ = 0, minZ = 0, first = true;
      var kids = parent ? parent.children : [];
      for (i = 0; i < kids.length; i++) {
        if (list.indexOf(kids[i]) >= 0) continue;
        var vz = zi(kids[i]);
        if (first) { maxZ = minZ = vz; first = false; }
        else { if (vz > maxZ) maxZ = vz; if (vz < minZ) minZ = vz; }
      }
      var base = mode === 'front' ? maxZ + 1 : minZ - 1;
      for (i = 0; i < list.length; i++) {
        list[i].style.zIndex = String(base + (mode === 'front' ? i : -i));
      }
    } else {
      var delta = mode === 'up' ? 1 : -1;
      for (i = 0; i < list.length; i++) {
        list[i].style.zIndex = String(zi(list[i]) + delta);
      }
    }
    if (paper.innerHTML !== before) pushUndoState(before);
    requestSync();
    status('层级：' + ({ front: '置顶', back: '置底', up: '上移一层', down: '下移一层' }[mode] || mode));
    return true;
  }

  function toggleGridSnap() {
    gridSnap = !gridSnap;
    try { localStorage.setItem('hv-grid-snap', gridSnap ? '1' : '0'); } catch (e) { }
    status('8px 网格吸附：' + (gridSnap ? '开' : '关'));
    return gridSnap;
  }

  /* ---------- 指针：整页选中 / 图片拖动 / 撤销基线 ---------- */
  function onPaperPointerDown(e) {
    if (e.button !== 0) return;
    var t = e.target;
    if (!t || !t.tagName) return;
    if (t.closest && t.closest('.hvx-tb-handle,.hvx-tb-body')) {
      clearElementSelection();
      clearSectionSelection();
      return;
    }
    var sec = sectionOf(t);
    if (!sec) {
      if (t === paper) { clearElementSelection(); clearSectionSelection(); }
      return;
    }
    var blankP = t.tagName === 'P' && !(t.textContent || '').trim();
    if (t === sec || t === paper || blankP) {
      e.preventDefault();
      startPageDrag(e, sec);
      return;
    }
    clearSectionSelection();
    var obj = objectOf(t, sec);
    if (obj) {
      if (e.shiftKey) {
        e.preventDefault();
        selectElement(obj, true);
        return;
      }
      if (!(selection.length > 1 && selection.indexOf(obj) >= 0)) selectElement(obj, false);
      if (obj.tagName !== 'IFRAME') startElementDrag(e, obj);
      return;
    }
    clearElementSelection();
  }

  /* 空白处按下：移动 >8px 判为框选，否则松手仍是整页选中（保持原行为）。 */
  function startPageDrag(e, sec) {
    var startX = e.clientX, startY = e.clientY;
    var moved = false;

    function move(ev) {
      if (!moved) {
        if (Math.abs(ev.clientX - startX) + Math.abs(ev.clientY - startY) <= MARQUEE_MIN) return;
        moved = true;
        if (selectedSection === sec) clearSectionSelection();
        clearElementSelection();
        if (!marqueeBox || !marqueeBox.parentNode) {
          marqueeBox = mk('div', 'position:fixed;z-index:9994;pointer-events:none;display:none;'
            + 'box-sizing:border-box;border:1px solid #2F80ED;background:rgba(47,128,237,.12)');
          document.body.appendChild(marqueeBox);
        }
        marqueeBox.style.display = 'block';
      }
      var l = Math.min(startX, ev.clientX), t = Math.min(startY, ev.clientY);
      marqueeBox.style.left = Math.round(l) + 'px';
      marqueeBox.style.top = Math.round(t) + 'px';
      marqueeBox.style.width = Math.max(1, Math.abs(ev.clientX - startX)) + 'px';
      marqueeBox.style.height = Math.max(1, Math.abs(ev.clientY - startY)) + 'px';
    }

    function up() {
      document.removeEventListener('pointermove', move);
      document.removeEventListener('pointerup', up);
      if (!moved) { selectSection(sec); return; }
      var rect = marqueeBox ? marqueeBox.getBoundingClientRect() : null;
      if (marqueeBox) marqueeBox.style.display = 'none';
      selectIntersecting(sec, rect);
    }

    document.addEventListener('pointermove', move);
    document.addEventListener('pointerup', up);
  }

  function selectIntersecting(sec, rect) {
    if (!sec || !rect) return;
    var hits = [];
    var nodes = sec.querySelectorAll('*');
    for (var i = 0; i < nodes.length; i++) {
      var el = nodes[i];
      if (!isObjectEl(el)) continue;
      var nested = false, p = el.parentElement;
      while (p && p !== sec) {
        if (isObjectEl(p)) { nested = true; break; }
        p = p.parentElement;
      }
      if (nested) continue;
      var r = el.getBoundingClientRect();
      if (r.width < 1 || r.height < 1) continue;
      if (r.right < rect.left || r.left > rect.right || r.bottom < rect.top || r.top > rect.bottom) continue;
      hits.push(el);
    }
    if (!hits.length) { clearElementSelection(); clearSectionSelection(); return; }
    selection = hits;
    selectedEl = hits[0];
    selectedSection = null;
    hideSectionChrome();
    refreshSelectionChrome();
    status('框选了 ' + hits.length + ' 个元素');
  }

  function startElementDrag(e, el, explicitUndo) {
    var sec = sectionOf(el);
    var startX = e.clientX, startY = e.clientY;
    var moved = false;
    var before = paper.innerHTML;
    var z = viewScale();
    var group = (selection.length > 1 && selection.indexOf(el) >= 0) ? selectionList().slice() : [el];
    var starts = [], union = null;
    if (el.tagName === 'IMG' || (el.classList && el.classList.contains('hv-chart'))) e.preventDefault();

    function begin() {
      if (sec) {
        for (var i = 0; i < group.length; i++) ensureAbsolute(group[i], sec);
      }
      starts = [];
      union = { l: Infinity, t: Infinity, r: -Infinity, b: -Infinity };
      for (var j = 0; j < group.length; j++) {
        var g = group[j];
        var gl = parseFloat(g.style.left) || 0, gt = parseFloat(g.style.top) || 0;
        var gw = g.offsetWidth, gh = g.offsetHeight;
        starts.push({ el: g, l: gl, t: gt, w: gw, h: gh });
        if (gl < union.l) union.l = gl;
        if (gt < union.t) union.t = gt;
        if (gl + gw > union.r) union.r = gl + gw;
        if (gt + gh > union.b) union.b = gt + gh;
      }
    }

    function move(ev) {
      if (!moved) {
        if (Math.abs(ev.clientX - startX) + Math.abs(ev.clientY - startY) < 4) return;
        moved = true;
        begin();
      }
      if (!sec || !starts.length) return;
      var box = paddingBox(sec);
      var uw = union.r - union.l, uh = union.b - union.t;
      var dx = (ev.clientX - startX) / z;
      var dy = (ev.clientY - startY) / z;
      dx = Math.max(-union.l, Math.min(dx, box.width - union.r));
      dy = Math.max(-union.t, Math.min(dy, box.height - union.b));
      var nl = union.l + dx, nt = union.t + dy;
      var snap = snapRect(nl, nt, uw, uh, sec, group, ev.altKey);
      nl += snap.dx; nt += snap.dy;
      nl = Math.max(0, Math.min(nl, Math.max(0, box.width - uw)));
      nt = Math.max(0, Math.min(nt, Math.max(0, box.height - uh)));
      dx = nl - union.l; dy = nt - union.t;
      for (var k = 0; k < starts.length; k++) {
        var s = starts[k];
        s.el.style.left = Math.round(s.l + dx) + 'px';
        s.el.style.top = Math.round(s.t + dy) + 'px';
      }
      showGuides(snap.vline, snap.hline, sec, snap.label ? '已对齐：' + snap.label : '');
      requestSync();
    }

    function up() {
      document.removeEventListener('pointermove', move);
      document.removeEventListener('pointerup', up);
      clearGuides();
      if (moved) {
        clampAllSections();
        if (explicitUndo && paper.innerHTML !== before) pushUndoState(before);
        requestSync();
      }
    }

    document.addEventListener('pointermove', move);
    document.addEventListener('pointerup', up);
  }

  /* 全局撤销基线：指针在 #paper 内按下 → 松开后若 HTML 有变化就记一步。 */
  document.addEventListener('pointerdown', function (e) {
    var t = e.target;
    if (t && t.closest && t.closest('.hv-modal,#hv-el-box,#hv-page-bar')) { downHtml = null; return; }
    downHtml = isInPaper(t) ? paper.innerHTML : null;
  }, true);

  document.addEventListener('pointerup', function () {
    if (downHtml === null) return;
    var before = downHtml;
    downHtml = null;
    setTimeout(function () {
      if (paper.innerHTML !== before) {
        pushUndoState(before);
        clampAllSections();
      }
      requestSync();
    }, 0);
  }, true);

  paper.addEventListener('pointerdown', onPaperPointerDown);

  /* 只保存“用户主动”产生的选区：点击宿主工具栏导致 WebView 失焦时，
     浏览器可能把选区折叠并触发 selectionchange，若直接覆盖 savedRange 就会丢掉用户选中文本。 */
  var lastUserSelectAt = 0;
  function markUserSelect() { lastUserSelectAt = Date.now(); }
  paper.addEventListener('pointerdown', markUserSelect, true);
  paper.addEventListener('keydown', markUserSelect, true);
  document.addEventListener('selectionchange', function () {
    postTextSelectionState();
    if (!document.hasFocus()) return;
    if (Date.now() - lastUserSelectAt > 1500) return;
    saveRange(false);
  });
  paper.addEventListener('mouseup', saveRange);
  paper.addEventListener('keyup', saveRange);

  /* 双击图表 → 回填 data-chart 重新编辑（确认后重绘并整体替换，纳入撤回栈）。 */
  paper.addEventListener('dblclick', function (e) {
    var t = e.target;
    var chart = t && t.closest ? t.closest('.hv-chart') : null;
    if (!chart || !isInPaper(chart)) return;
    e.preventDefault();
    e.stopPropagation();
    if (!chart.getAttribute('data-chart')) {
      status('该图表缺少可编辑数据');
      return;
    }
    showChartModal(chart);
  });

  /* 连续输入（含删除/粘贴）也纳入撤回栈：避免拦截 Ctrl+Z 后原生撤销失效。 */
  function flushTypingUndo() {
    if (typingTimer) { clearTimeout(typingTimer); typingTimer = null; }
    if (typingBefore === null) return;
    var before = typingBefore;
    typingBefore = null;
    if (paper.innerHTML !== before) pushUndoState(before);
  }
  paper.addEventListener('beforeinput', function (e) {
    if (restoring || editableHost(e.target)) return;
    if (typingBefore === null) typingBefore = paper.innerHTML;
  }, true);
  paper.addEventListener('input', function (e) {
    if (editableHost(e.target) || typingBefore === null) return;
    if (typingTimer) clearTimeout(typingTimer);
    typingTimer = setTimeout(flushTypingUndo, 700);
  });
  paper.addEventListener('blur', flushTypingUndo);
  window.addEventListener('resize', requestSync);
  if (wrap) wrap.addEventListener('scroll', requestSync);
  document.addEventListener('scroll', requestSync, true);

  function toast(msg) {
    if (typeof window.flash === 'function') { window.flash(msg); return; }
    alert(msg);
  }

  function esc(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }

  function ensureCaret() {
    var host = activeSection() || paper;
    try { paper.focus(); } catch (e) { }
    var sel = window.getSelection();
    var range = document.createRange();
    range.selectNodeContents(host);
    range.collapse(false);
    if (sel) { sel.removeAllRanges(); sel.addRange(range); }
    savedRange = range.cloneRange();
  }

  // 依次执行片段中的脚本：外链库加载完成后再跑内联初始化，保证 Chart.js/anime.js 可用
  function execScriptNode(old) {
    return new Promise(function (resolve) {
      if (!old.parentNode) { resolve(); return; }
      var s = document.createElement('script');
      for (var k = 0; k < old.attributes.length; k++) {
        s.setAttribute(old.attributes[k].name, old.attributes[k].value);
      }
      var src = old.getAttribute('src');
      var text = old.textContent || '';
      if (src) {
        var timer = setTimeout(resolve, 8000);
        s.onload = function () { clearTimeout(timer); resolve(); };
        s.onerror = function () { clearTimeout(timer); toast('外部脚本加载失败：' + src); resolve(); };
        s.async = false;
        old.parentNode.replaceChild(s, old);
      } else {
        s.text = text;
        old.parentNode.replaceChild(s, old);
        resolve();
      }
    });
  }

  function runScripts() {
    var scripts = paper.querySelectorAll('script');
    var pending = [];
    for (var i = 0; i < scripts.length; i++) {
      var old = scripts[i];
      if (ranScripts.has(old)) continue;
      ranScripts.add(old);
      pending.push(old);
    }
    var chain = Promise.resolve();
    for (var j = 0; j < pending.length; j++) {
      (function (node) { chain = chain.then(function () { return execScriptNode(node); }); })(pending[j]);
    }
  }

  function makeFragment(html) {
    var template = document.createElement('template');
    template.innerHTML = html || '';
    return template.content;
  }

  /* 插入位置：优先恢复上次选区；选区失效时落到当前页末尾（绝不跨页乱插）。 */
  function resolveInsertTarget() {
    restoreRange();
    try {
      var sel = window.getSelection();
      if (sel && sel.rangeCount) {
        var r = sel.getRangeAt(0);
        if (isInPaper(r.commonAncestorContainer)) {
          var sec = sectionOf(r.commonAncestorContainer);
          // 整页选中（selectNodeContents 产生的 Range）只表示“选中页”，
          // 插入内容时落到该页末尾，避免 deleteContents 误删整页。
          if (sec && !r.collapsed && r.startContainer === sec && r.endContainer === sec) {
            var endRange = document.createRange();
            endRange.selectNodeContents(sec);
            endRange.collapse(false);
            return { range: endRange, host: sec };
          }
          return { range: r, host: sec || paper };
        }
      }
    } catch (e) { }
    return { host: currentSection() || lastSection() || paper };
  }

  function insertHtml(html) {
    var before = paper.innerHTML;
    var target = resolveInsertTarget();
    var fragment = makeFragment(html);
    var picked = fragment.querySelector ? fragment.querySelector('img,video,iframe') : null;
    var last = fragment.lastChild;
    if (target.range) {
      try {
        target.range.deleteContents();
        target.range.insertNode(fragment);
        if (last) {
          var r2 = document.createRange();
          r2.setStartAfter(last);
          r2.collapse(true);
          var sel = window.getSelection();
          sel.removeAllRanges();
          sel.addRange(r2);
        }
      } catch (e) {
        target.host.appendChild(makeFragment(html));
        picked = null;
      }
    } else {
      target.host.appendChild(fragment);
    }
    if (paper.innerHTML !== before) pushUndoState(before);
    saveRange(true);
    runScripts();
    watchFrames();
    return picked;
  }

  /* 图片/视频/音频插入统一走这里（宿主回传 insert-media 后，index.html 会调用它）。 */
  function insertMedia(kind, src, name) {
    var safeSrc = esc(src || '');
    var safeName = esc(name || '');
    var html;
    if (kind === 'video') {
      html = '<video controls src="' + safeSrc + '" style="max-width:100%"></video><p><br></p>';
    } else if (kind === 'audio') {
      html = '<audio controls src="' + safeSrc + '" style="width:100%"></audio><p><br></p>';
    } else {
      html = '<img src="' + safeSrc + '" alt="' + safeName + '" style="max-width:100%;height:auto"><p><br></p>';
    }
    var node = insertHtml(html);
    if (node && (node.tagName === 'IMG' || node.tagName === 'VIDEO')) {
      selectElement(node);
    }
  }

  /* 所有格式命令先恢复上次选区，再执行，执行后重新保存 Range（修复“选中文字后点按钮无效”）。 */
  function runCommand(fn) {
    if (!restoreRange()) ensureCaret();
    var before = paper.innerHTML;
    var ok = false;
    try { ok = fn() !== false; } catch (e) { toast('格式命令执行失败'); }
    if (paper.innerHTML !== before) pushUndoState(before);
    saveRange(true);
    return ok;
  }

  function cmd(name, value) {
    if (!name) return false;
    return runCommand(function () {
      return document.execCommand(name, false, value === undefined ? null : value);
    });
  }

  function cmdValue(name, value) { return cmd(name, value); }

  function block(tag) {
    if (!tag) return false;
    return runCommand(function () {
      return document.execCommand('formatBlock', false, tag);
    });
  }

  function foreColor(hex) {
    return runCommand(function () {
      document.execCommand('styleWithCSS', false, true);
      return document.execCommand('foreColor', false, hex);
    });
  }

  function fontSize(px) {
    var n = parseFloat(px) || 0;
    if (n <= 0) return false;
    return runCommand(function () {
      document.execCommand('styleWithCSS', false, false);
      document.execCommand('fontSize', false, '7');
      var fonts = paper.querySelectorAll('font[size="7"]');
      for (var i = 0; i < fonts.length; i++) {
        var el = fonts[i];
        var span = document.createElement('span');
        span.style.fontSize = n + 'px';
        span.innerHTML = el.innerHTML;
        el.parentNode.replaceChild(span, el);
      }
      return true;
    });
  }

  function fontFamily(name) {
    return runCommand(function () {
      document.execCommand('styleWithCSS', false, false);
      return document.execCommand('fontName', false, name);
    });
  }

  /* ---------- 常驻文字格式：行距 / 字间距 / 项目符号 / 缩进 / 清除格式 ---------- */
  /* 统一流程：restoreRange() → 应用 → pushUndoState(before) → saveRange(true)。 */
  function runTextFormat(fn) {
    if (!restoreRange()) return false;
    var before = paper.innerHTML;
    var ok = false;
    try { ok = fn() !== false; } catch (e) { toast('格式操作失败'); }
    if (paper.innerHTML !== before) pushUndoState(before);
    saveRange(true);
    return ok;
  }

  function nearestTextBlock(node) {
    while (node && node !== paper) {
      if (node.nodeType === 1) {
        var tag = node.tagName;
        if (tag !== 'SECTION'
          && /^(P|H[1-6]|LI|BLOCKQUOTE|PRE|TD|TH|DIV|FIGCAPTION)$/.test(tag)) return node;
      }
      node = node.parentNode;
    }
    return null;
  }

  /* 选区覆盖的块级元素（只取叶子块，避免把整栏 div 当成段落）。 */
  function rangeTextBlocks() {
    var out = [];
    var sel = window.getSelection();
    if (!sel || !sel.rangeCount) return out;
    var r = sel.getRangeAt(0);
    if (!isInPaper(r.commonAncestorContainer)) return out;
    if (r.collapsed) {
      var one = nearestTextBlock(r.startContainer);
      if (one) out.push(one);
      return out;
    }
    var host = sectionOf(r.commonAncestorContainer) || paper;
    var nodes = host.querySelectorAll('p,h1,h2,h3,h4,h5,h6,li,blockquote,pre,td,th,div,figcaption');
    for (var i = 0; i < nodes.length; i++) {
      var el = nodes[i];
      if (el.classList && (el.classList.contains('hv-chart') || el.classList.contains('hvx-textbox')
        || el.classList.contains('hv-cell') || el.classList.contains('hv-sheet-canvas'))) continue;
      if (el.closest && (el.closest('.hv-chart') || el.closest('.hvx-textbox') || el.closest('.hv-cell'))) continue;
      var hasBlockChild = false;
      for (var c = 0; c < el.children.length; c++) {
        if (/^(P|H[1-6]|LI|BLOCKQUOTE|PRE|TD|TH|DIV|FIGCAPTION)$/.test(el.children[c].tagName)) {
          hasBlockChild = true;
          break;
        }
      }
      if (hasBlockChild) continue;
      try { if (r.intersectsNode(el)) out.push(el); } catch (e) { }
    }
    if (!out.length) {
      var fallback = nearestTextBlock(r.startContainer);
      if (fallback) out.push(fallback);
    }
    return out;
  }

  function setLineHeight(v) {
    var n = parseFloat(v);
    if (!isFinite(n) || n <= 0) return false;
    return runTextFormat(function () {
      var blocks = rangeTextBlocks();
      for (var i = 0; i < blocks.length; i++) blocks[i].style.lineHeight = String(n);
      return blocks.length > 0;
    });
  }

  function setLetterSpacing(v) {
    var n = parseFloat(v);
    if (!isFinite(n)) return false;
    return runTextFormat(function () {
      var blocks = rangeTextBlocks();
      for (var i = 0; i < blocks.length; i++) blocks[i].style.letterSpacing = n + 'px';
      return blocks.length > 0;
    });
  }

  function indentBlocks(delta) {
    var d = parseFloat(delta);
    if (!isFinite(d) || !d) return false;
    return runTextFormat(function () {
      var blocks = rangeTextBlocks();
      for (var i = 0; i < blocks.length; i++) {
        var el = blocks[i];
        var cur = parseFloat(el.style.paddingLeft);
        if (isNaN(cur)) cur = parseFloat(getComputedStyle(el).paddingLeft) || 0;
        el.style.paddingLeft = Math.max(0, Math.round(cur + d)) + 'px';
      }
      return blocks.length > 0;
    });
  }

  /* 把 <li> 变回普通 <p>（保留行距等内联样式），并清理空列表。 */
  function liftListItem(li) {
    var list = li.parentNode;
    if (!list || (list.tagName !== 'UL' && list.tagName !== 'OL')) return null;
    var p = document.createElement('p');
    p.innerHTML = li.innerHTML;
    if (li.getAttribute('style')) p.setAttribute('style', li.getAttribute('style'));
    list.parentNode.insertBefore(p, list);
    list.removeChild(li);
    if (!list.querySelector('li') && list.parentNode) list.parentNode.removeChild(list);
    return p;
  }

  /* 列表切换会重建节点：把选区放到新块上，避免下一次点击时 range 失效。 */
  function selectBlockContents(el) {
    if (!el || !el.parentNode) return;
    try {
      var r = document.createRange();
      r.selectNodeContents(el);
      var sel = window.getSelection();
      sel.removeAllRanges();
      sel.addRange(r);
      savedRange = r.cloneRange();
    } catch (e) { }
  }

  /* 按父节点分组，把连续段落整体包进 <ul><li>。 */
  function wrapBlocksInList(blocks) {
    var firstLi = null, i = 0;
    while (i < blocks.length) {
      var parent = blocks[i].parentNode;
      if (!parent) { i++; continue; }
      var group = [blocks[i]];
      i++;
      while (i < blocks.length && blocks[i].parentNode === parent) {
        group.push(blocks[i]);
        i++;
      }
      var ul = document.createElement('ul');
      ul.style.cssText = 'margin:6px 0;padding-left:24px';
      parent.insertBefore(ul, group[0]);
      for (var j = 0; j < group.length; j++) {
        var b = group[j];
        if (b.tagName === 'LI') {
          ul.appendChild(b);
          if (!firstLi) firstLi = b;
          continue;
        }
        var li = document.createElement('li');
        li.innerHTML = b.innerHTML;
        if (b.getAttribute('style')) li.setAttribute('style', b.getAttribute('style'));
        ul.appendChild(li);
        if (!firstLi) firstLi = li;
        if (b.parentNode === parent) parent.removeChild(b);
      }
      if (!ul.children.length && ul.parentNode) ul.parentNode.removeChild(ul);
    }
    return firstLi;
  }

  function toggleBullets() {
    return runTextFormat(function () {
      var blocks = rangeTextBlocks();
      var usable = [];
      var i;
      for (i = 0; i < blocks.length; i++) {
        var tag = blocks[i].tagName;
        if (tag === 'TD' || tag === 'TH') continue;
        usable.push(blocks[i]);
      }
      if (!usable.length) return false;
      var allList = true;
      for (i = 0; i < usable.length; i++) {
        if (usable[i].tagName !== 'LI') { allList = false; break; }
      }
      if (allList) {
        var lis = [], firstP = null;
        for (i = 0; i < usable.length; i++) if (lis.indexOf(usable[i]) < 0) lis.push(usable[i]);
        for (i = 0; i < lis.length; i++) {
          var lifted = liftListItem(lis[i]);
          if (!firstP) firstP = lifted;
        }
        if (firstP) selectBlockContents(firstP);
        return true;
      }
      var tops = [];
      for (i = 0; i < usable.length; i++) {
        var el = usable[i];
        if (el.tagName === 'LI') {
          var p = liftListItem(el);
          if (p) tops.push(p);
        } else {
          tops.push(el);
        }
      }
      var created = wrapBlocksInList(tops);
      if (created) selectBlockContents(created);
      return true;
    });
  }

  function clearTextFormat() {
    return runTextFormat(function () {
      document.execCommand('removeFormat', false, null);
      var blocks = rangeTextBlocks();
      for (var i = 0; i < blocks.length; i++) {
        var b = blocks[i];
        b.removeAttribute('style');
        var styled = b.querySelectorAll('[style]');
        for (var j = 0; j < styled.length; j++) styled[j].removeAttribute('style');
      }
      return blocks.length > 0;
    });
  }

  function setHighlight(hex) {
    if (!hex) return false;
    return runTextFormat(function () {
      document.execCommand('styleWithCSS', false, true);
      var ok = document.execCommand('hiliteColor', false, hex);
      if (!ok) ok = document.execCommand('backColor', false, hex);
      return ok;
    });
  }

  window.__hvFormat = {
    setLineHeight: setLineHeight,
    setLetterSpacing: setLetterSpacing,
    toggleBullets: toggleBullets,
    indent: indentBlocks,
    clearFormat: clearTextFormat,
    setHighlight: setHighlight
  };

  function insertTable() {
    var rows = parseInt(prompt('行数（不含表头）', '4') || '4', 10);
    var cols = parseInt(prompt('列数', '5') || '5', 10);
    rows = Math.max(1, Math.min(rows || 1, 60));
    cols = Math.max(1, Math.min(cols || 1, 20));
    var html = '<table><thead><tr>';
    for (var c = 0; c < cols; c++) html += '<th>列' + (c + 1) + '</th>';
    html += '</tr></thead><tbody>';
    for (var r = 0; r < rows; r++) {
      html += '<tr>';
      for (var c2 = 0; c2 < cols; c2++) html += '<td>&nbsp;</td>';
      html += '</tr>';
    }
    html += '</tbody></table><p><br></p>';
    insertHtml(html);
  }

  function link() {
    var url = prompt('链接地址', 'https://');
    if (!url || url === 'https://') return;
    ensureCaret();
    var sel = window.getSelection();
    if (sel && sel.toString()) { document.execCommand('createLink', false, url); return; }
    insertHtml('<a href="' + esc(url) + '">' + esc(url) + '</a>');
  }

  function insertFrame() { showFrameModal(); }
  try { window.insertFrame = insertFrame; } catch (e) { }

  /* ---------- 表格 ---------- */
  function cellOf(node) {
    while (node && node.nodeType === 3) node = node.parentNode;
    while (node && node !== paper) {
      if (node.tagName === 'TD' || node.tagName === 'TH') return node;
      node = node.parentNode;
    }
    return null;
  }

  function currentCell() {
    var sel = window.getSelection();
    var cell = sel && sel.anchorNode ? cellOf(sel.anchorNode) : null;
    if (cell) return cell;
    var table = paper.querySelector('table');
    if (!table || !table.rows.length) return null;
    var row = table.rows[table.rows.length - 1];
    return row.cells.length ? row.cells[0] : null;
  }

  function tableOf(node) {
    while (node && node !== paper) {
      if (node.tagName === 'TABLE') return node;
      node = node.parentNode;
    }
    return null;
  }

  function makeCell() {
    var td = document.createElement('td');
    td.innerHTML = '&nbsp;';
    return td;
  }

  function selectCell(td) {
    if (!td) return;
    try { paper.focus(); } catch (e) { }
    var range = document.createRange();
    range.selectNodeContents(td);
    range.collapse(true);
    var sel = window.getSelection();
    sel.removeAllRanges();
    sel.addRange(range);
  }

  function insertRow(below) {
    var cell = currentCell();
    if (!cell) { toast('请先把光标放到表格单元格内'); return; }
    var row = cell.parentNode;
    var nr = document.createElement('tr');
    for (var i = 0; i < row.cells.length; i++) nr.appendChild(makeCell());
    if (below) row.parentNode.insertBefore(nr, row.nextSibling);
    else row.parentNode.insertBefore(nr, row);
    selectCell(nr.cells[0]);
  }

  function deleteRow() {
    var cell = currentCell();
    if (!cell) { toast('请先把光标放到表格单元格内'); return; }
    var row = cell.parentNode;
    var table = tableOf(cell);
    if (table && table.rows.length <= 1) { toast('表格至少需要保留一行'); return; }
    row.parentNode.removeChild(row);
  }

  function insertCol(right) {
    var cell = currentCell();
    if (!cell) { toast('请先把光标放到表格单元格内'); return; }
    var table = tableOf(cell);
    if (!table) return;
    var index = cell.cellIndex + (right ? 1 : 0);
    for (var i = 0; i < table.rows.length; i++) {
      var row = table.rows[i];
      var ref = row.cells[Math.min(index, row.cells.length)] || null;
      row.insertBefore(makeCell(), ref);
    }
  }

  function deleteCol() {
    var cell = currentCell();
    if (!cell) { toast('请先把光标放到表格单元格内'); return; }
    var table = tableOf(cell);
    if (!table) return;
    var index = cell.cellIndex;
    if (table.rows.length && table.rows[0].cells.length <= 1) { toast('表格至少需要保留一列'); return; }
    for (var i = 0; i < table.rows.length; i++) {
      if (table.rows[i].cells[index]) table.rows[i].deleteCell(index);
    }
  }

  function mergeRight() {
    var cell = currentCell();
    if (!cell) { toast('请先把光标放到表格单元格内'); return; }
    var next = cell.nextElementSibling;
    if (!next) { toast('右侧没有可合并的单元格'); return; }
    var span = parseInt(cell.getAttribute('colspan') || '1', 10);
    var span2 = parseInt(next.getAttribute('colspan') || '1', 10);
    cell.setAttribute('colspan', String(span + span2));
    cell.innerHTML = (cell.innerHTML || '') + (next.innerHTML || '');
    next.parentNode.removeChild(next);
  }

  function unmerge() {
    var cell = currentCell();
    if (!cell) { toast('请先把光标放到表格单元格内'); return; }
    var span = parseInt(cell.getAttribute('colspan') || '1', 10);
    if (span <= 1) { toast('当前单元格没有合并'); return; }
    cell.setAttribute('colspan', '1');
    var ref = cell;
    for (var i = 1; i < span; i++) {
      var td = makeCell();
      ref.parentNode.insertBefore(td, ref.nextSibling);
      ref = td;
    }
  }

  function boldRow() {
    var cell = currentCell();
    if (!cell) { toast('请先把光标放到表格单元格内'); return; }
    var row = cell.parentNode;
    for (var i = 0; i < row.cells.length; i++) {
      row.cells[i].style.fontWeight = 'bold';
      row.cells[i].style.background = '#EEF3F7';
    }
  }

  function cellBackground() {
    var cell = currentCell();
    if (!cell) { toast('请先把光标放到表格单元格内'); return; }
    var color = prompt('单元格背景色（如 #FFF59D）', '#FFF59D');
    if (!color) return;
    cell.style.background = color;
  }

  function sumColumn() {
    var cell = currentCell();
    if (!cell) { toast('请先把光标放到表格单元格内'); return; }
    var table = tableOf(cell);
    if (!table) return;
    var index = cell.cellIndex;
    var total = 0;
    for (var i = 0; i < table.rows.length; i++) {
      var row = table.rows[i];
      if (row.cells[0] && (row.cells[0].innerText || '').trim() === '合计') continue;
      var target = row.cells[index];
      if (!target) continue;
      var v = parseFloat((target.innerText || '').replace(/[^0-9.\-]/g, ''));
      if (!isNaN(v)) total += v;
    }
    total = Math.round(total * 100) / 100;
    var cols = table.rows[0].cells.length;
    var sumRow = document.createElement('tr');
    for (var k = 0; k < cols; k++) {
      var td = makeCell();
      if (k === 0) td.textContent = '合计';
      if (k === index) td.textContent = String(total);
      sumRow.appendChild(td);
    }
    (table.tBodies[0] || table).appendChild(sumRow);
  }

  /* ---------- 幻灯片 ---------- */
  function currentSection() { return activeSection(); }

  function newSlide(kind, atIndex) { showNewSlideModal(kind, atIndex); }

  function addNotes() {
    var text = prompt('幻灯片备注（导出时写入 HTML 注释，放映时不显示）', '');
    if (!text) return;
    var comment = document.createComment(' 备注：' + text + ' ');
    var section = currentSection();
    if (section) section.parentNode.insertBefore(comment, section.nextSibling);
    else paper.appendChild(comment);
    toast('备注已写入注释');
  }

  function slideBackground() { showBackgroundModal(); }

  /* AI 结构化幻灯片：直接写入 section.slide，不弹输入框。
     data 为单个 {title,bullets,notes} 或数组；atIndex 复用“当前页之后依次追加”的语义。
     返回 {firstIndex, count}，供宿主刷新缩略图并跳到第一张新页。 */
  function insertSlideData(data, atIndex) {
    var list = Array.isArray(data) ? data : (data ? [data] : []);
    if (!list.length) return { firstIndex: -1, count: 0 };

    var before = paper.innerHTML;
    var all = slides();
    var anchor;
    if (typeof atIndex === 'number' && atIndex >= 0 && atIndex < all.length) {
      anchor = all[atIndex];
    } else {
      anchor = currentSection() || all[all.length - 1] || null;
    }

    var inserted = [];
    for (var i = 0; i < list.length; i++) {
      var item = list[i] || {};
      var title = String(item.title == null ? '' : item.title).trim() || ('第 ' + (i + 1) + ' 页');
      var bullets = Array.isArray(item.bullets) ? item.bullets : [];

      var html = '<section class="slide"><h1>' + esc(title) + '</h1><ul>';
      for (var b = 0; b < bullets.length; b++) {
        var text = String(bullets[b] == null ? '' : bullets[b]).trim();
        if (text) html += '<li>' + esc(text) + '</li>';
      }
      html += '</ul></section>';

      var holder = document.createElement('div');
      holder.innerHTML = html;
      var sec = holder.firstElementChild;
      if (!sec) continue;

      var notes = item.notes == null ? '' : String(item.notes).trim();
      if (notes) {
        var comment = document.createComment(' 备注：' + notes.replace(/--/g, '—') + ' ');
        if (anchor && anchor.parentNode) anchor.parentNode.insertBefore(comment, anchor.nextSibling);
        else paper.appendChild(comment);
        anchor = comment;
      }

      if (anchor && anchor.parentNode) anchor.parentNode.insertBefore(sec, anchor.nextSibling);
      else if (all.length) all[all.length - 1].parentNode.appendChild(sec);
      else paper.appendChild(sec);
      anchor = sec;
      inserted.push(sec);
    }

    if (!inserted.length) return { firstIndex: -1, count: 0 };

    pushUndoState(before);
    var firstSectionEl = inserted[0];
    var firstIndex = slides().indexOf(firstSectionEl);
    status('已插入 ' + inserted.length + ' 页 AI 幻灯片');
    post({ type: 'slides-changed', action: 'insert', index: firstIndex });
    setTimeout(function () {
      try {
        if (window.__hvx && window.__hvx.goto) window.__hvx.goto(firstIndex, true);
        else {
          selectSection(firstSectionEl);
          firstSectionEl.scrollIntoView({ block: 'center' });
        }
      } catch (e) {
        try { firstSectionEl.scrollIntoView({ block: 'center' }); } catch (e2) { }
      }
      requestSync();
    }, 40);
    return { firstIndex: firstIndex, count: inserted.length };
  }

  /* ---------- 离线图表：Canvas 2D 自绘 → PNG dataURL ---------- */
  var CHART_W = 960, CHART_H = 540, CHART_DPR = 2;
  var CHART_PALETTE = ['#2E86DE', '#00C8E0', '#27AE60', '#E67E22', '#8E44AD', '#E74C3C', '#F1C40F', '#34495E'];
  var CHART_PALETTES = {
    blue: ['#2E86DE', '#00C8E0', '#27AE60', '#E67E22', '#8E44AD', '#E74C3C', '#F1C40F', '#34495E'],
    warm: ['#E74C3C', '#F2603C', '#F39C12', '#E67E22', '#D35400', '#C0392B', '#F1C40F', '#8E44AD'],
    fresh: ['#27AE60', '#16A085', '#2ECC71', '#1ABC9C', '#3498DB', '#9B59B6', '#F1C40F', '#34495E'],
    mono: ['#2C3E50', '#34495E', '#5D6D7E', '#7F8C8D', '#95A5A6', '#AEB6BF', '#566573', '#2C3E50']
  };

  function chartPalette(theme, count, paletteName) {
    var preset = paletteName && CHART_PALETTES[paletteName];
    var pal = preset ? preset.slice() : (theme ? [theme].concat(CHART_PALETTE) : CHART_PALETTE.slice());
    var out = [];
    for (var i = 0; i < count; i++) out.push(pal[i % pal.length]);
    return out;
  }

  function chartFmt(v) {
    var n = Number(v) || 0;
    if (Math.abs(n - Math.round(n)) < 1e-6) return String(Math.round(n));
    return (Math.round(n * 10) / 10).toString();
  }

  function niceStep(raw) {
    if (!isFinite(raw) || raw <= 0) return 1;
    var pow = Math.pow(10, Math.floor(Math.log(raw) / Math.LN10));
    var v = raw / pow;
    var m = v <= 1 ? 1 : (v <= 2 ? 2 : (v <= 5 ? 5 : 10));
    return m * pow;
  }

  function drawLegend(ctx, items, W, y) {
    if (!items || !items.length) return;
    ctx.font = '15px "Segoe UI","Microsoft YaHei",sans-serif';
    ctx.textAlign = 'left';
    var widths = [], total = 0, i;
    for (i = 0; i < items.length; i++) {
      var w = ctx.measureText(items[i].name).width + 34;
      widths.push(w);
      total += w + 16;
    }
    var x = Math.max(18, (W - total) / 2);
    for (i = 0; i < items.length; i++) {
      ctx.fillStyle = items[i].color;
      ctx.fillRect(x, y - 7, 14, 14);
      ctx.fillStyle = '#3A4A57';
      ctx.fillText(items[i].name, x + 20, y);
      x += widths[i] + 16;
    }
  }

  function drawAxisChart(ctx, cfg, labels, series, colors, legend, showValues) {
    var W = CHART_W, H = CHART_H;
    var left = cfg.showAxis === false ? 28 : 78, right = W - 40;
    var top = cfg.title ? 92 : 58;
    var bottom = H - (legend ? 74 : 46);
    var pw = right - left, ph = bottom - top;
    var all = [0], i, j, si;
    for (si = 0; si < series.length; si++) {
      var vals = series[si].values || [];
      for (i = 0; i < vals.length; i++) all.push(Number(vals[i]) || 0);
    }
    var min = 0, max = 0;
    for (i = 0; i < all.length; i++) {
      if (all[i] < min) min = all[i];
      if (all[i] > max) max = all[i];
    }
    if (max === min) max = min + 1;
    var step = niceStep((max - min) / 4);
    var yMax = Math.ceil(max / step) * step;
    var yMin = min < 0 ? Math.floor(min / step) * step : 0;
    if (yMax <= yMin) yMax = yMin + step;
    function yOf(v) { return bottom - (v - yMin) / (yMax - yMin) * ph; }

    if (cfg.showAxis !== false) {
      ctx.font = '15px "Segoe UI","Microsoft YaHei",sans-serif';
      ctx.textAlign = 'right';
      for (i = 0; i <= 4; i++) {
        var v = yMin + (yMax - yMin) * i / 4;
        var gy = yOf(v);
        ctx.strokeStyle = i === 0 ? '#9AA7B4' : '#E3EAF1';
        ctx.lineWidth = 1;
        ctx.beginPath(); ctx.moveTo(left, gy); ctx.lineTo(right, gy); ctx.stroke();
        ctx.fillStyle = '#5B7284';
        ctx.fillText(chartFmt(v), left - 10, gy);
      }

      var slot = labels.length ? pw / labels.length : pw;
      ctx.textAlign = 'center';
      ctx.fillStyle = '#5B7284';
      for (i = 0; i < labels.length; i++) {
        var text = String(labels[i]);
        if (text.length > 8) text = text.slice(0, 7) + '…';
        ctx.fillText(text, left + slot * i + slot / 2, bottom + 18);
      }
    }
    var slot = labels.length ? pw / labels.length : pw;

    if (cfg.type === 'line') {
      ctx.lineWidth = 3;
      for (si = 0; si < series.length; si++) {
        var sv = series[si].values || [];
        ctx.strokeStyle = colors[si];
        ctx.beginPath();
        for (i = 0; i < labels.length; i++) {
          var px = left + slot * i + slot / 2;
          var py = yOf(Number(sv[i]) || 0);
          if (i === 0) ctx.moveTo(px, py); else ctx.lineTo(px, py);
        }
        ctx.stroke();
        for (i = 0; i < labels.length; i++) {
          var px2 = left + slot * i + slot / 2;
          var val = Number(sv[i]) || 0;
          var py2 = yOf(val);
          ctx.beginPath();
          ctx.arc(px2, py2, 5, 0, Math.PI * 2);
          ctx.fillStyle = '#FFFFFF';
          ctx.fill();
          ctx.fillStyle = colors[si];
          ctx.fill();
          ctx.beginPath();
          ctx.arc(px2, py2, 4, 0, Math.PI * 2);
          ctx.fillStyle = colors[si];
          ctx.fill();
          if (showValues) {
            ctx.fillStyle = '#3A4A57';
            ctx.font = '13px "Segoe UI","Microsoft YaHei",sans-serif';
            ctx.textAlign = 'center';
            ctx.fillText(chartFmt(val), px2, val >= 0 ? py2 - 15 : py2 + 17);
          }
        }
      }
    } else {
      var m = series.length || 1;
      var barW = Math.max(4, Math.min(64, slot / (m + 1)));
      var yBase = yOf(0);
      for (i = 0; i < labels.length; i++) {
        for (si = 0; si < m; si++) {
          var s = series[si];
          if (!s) continue;
          var value = Number((s.values || [])[i]) || 0;
          var bx = left + slot * i + slot / 2 - (m * barW) / 2 + si * barW;
          var by = yOf(value);
          ctx.fillStyle = colors[si];
          ctx.fillRect(bx + 2, Math.min(by, yBase), Math.max(2, barW - 4), Math.max(1, Math.abs(yBase - by)));
          if (showValues) {
            ctx.fillStyle = '#3A4A57';
            ctx.font = '13px "Segoe UI","Microsoft YaHei",sans-serif';
            ctx.textAlign = 'center';
            ctx.fillText(chartFmt(value), bx + barW / 2, value >= 0 ? by - 12 : by + 14);
          }
        }
      }
    }

    if (legend && series.length) {
      var items = [];
      for (i = 0; i < series.length; i++) {
        items.push({ name: series[i].name || ('系列' + (i + 1)), color: colors[i] });
      }
      drawLegend(ctx, items, W, H - 22);
    }
  }

  function drawPieChart(ctx, cfg, labels, series, colors, legend, showValues) {
    var W = CHART_W, H = CHART_H;
    var vals = (series[0] && series[0].values) ? series[0].values : [];
    var total = 0, i;
    for (i = 0; i < vals.length; i++) total += Math.max(0, Number(vals[i]) || 0);
    if (total <= 0) total = 1;
    var top = cfg.title ? 96 : 62;
    var bottom = H - (legend ? 60 : 24);
    var cy = (top + bottom) / 2;
    var r = Math.max(70, Math.min(W - 180, bottom - top) * 0.42);
    var inner = cfg.type === 'donut' ? r * 0.55 : 0;
    var start = -Math.PI / 2;
    for (i = 0; i < labels.length; i++) {
      var v = Math.max(0, Number(vals[i]) || 0);
      var ang = v / total * Math.PI * 2;
      ctx.beginPath();
      ctx.moveTo(W / 2, cy);
      ctx.arc(W / 2, cy, r, start, start + ang);
      ctx.closePath();
      ctx.fillStyle = colors[i % colors.length];
      ctx.fill();
      ctx.strokeStyle = '#FFFFFF';
      ctx.lineWidth = 2;
      ctx.stroke();
      if (showValues && ang > 0.22) {
        var mid = start + ang / 2;
        var rr = inner ? (r + inner) / 2 : r * 0.66;
        ctx.fillStyle = '#FFFFFF';
        ctx.font = 'bold 16px "Segoe UI","Microsoft YaHei",sans-serif';
        ctx.textAlign = 'center';
        ctx.fillText(Math.round(v / total * 100) + '%',
          W / 2 + Math.cos(mid) * rr, cy + Math.sin(mid) * rr);
      }
      start += ang;
    }
    if (inner) {
      ctx.beginPath();
      ctx.arc(W / 2, cy, inner, 0, Math.PI * 2);
      ctx.fillStyle = '#FFFFFF';
      ctx.fill();
    }
    if (legend) {
      var items = [];
      for (i = 0; i < labels.length; i++) {
        items.push({ name: String(labels[i]), color: colors[i % colors.length] });
      }
      drawLegend(ctx, items, W, H - 22);
    }
  }

  function drawChart(cfg) {
    var cv = document.createElement('canvas');
    cv.width = CHART_W * CHART_DPR;
    cv.height = CHART_H * CHART_DPR;
    var ctx = cv.getContext('2d');
    ctx.scale(CHART_DPR, CHART_DPR);
    ctx.fillStyle = '#FFFFFF';
    ctx.fillRect(0, 0, CHART_W, CHART_H);
    ctx.textBaseline = 'middle';
    var labels = cfg.labels || [];
    var series = cfg.series || [];
    var isPie = cfg.type === 'pie' || cfg.type === 'donut';
    var colors = chartPalette(cfg.theme, Math.max(1, isPie ? labels.length : series.length), cfg.palette);
    var title = (cfg.title || '').trim();
    var legend = cfg.showLegend !== false;
    var showValues = cfg.showValues !== false;
    if (title) {
      ctx.fillStyle = '#111418';
      ctx.font = 'bold 28px "Microsoft YaHei","Segoe UI",sans-serif';
      ctx.textAlign = 'center';
      ctx.fillText(title, CHART_W / 2, 46);
    }
    if (isPie) drawPieChart(ctx, cfg, labels, series, colors, legend, showValues);
    else drawAxisChart(ctx, cfg, labels, series, colors, legend, showValues);
    return cv.toDataURL('image/png');
  }

  /* 数据文本：每行“标签,数值”或“标签,值1,值2”。 */
  function parseChartInput(text) {
    var labels = [], rows = [], maxSeries = 0, i, p;
    var lines = String(text || '').split(/\r?\n/);
    for (i = 0; i < lines.length; i++) {
      var line = lines[i].trim();
      if (!line) continue;
      var parts = line.split(/[,，\t]/);
      if (parts.length < 2) continue;
      var label = parts[0].trim();
      if (!label) continue;
      var vals = [];
      for (p = 1; p < parts.length; p++) {
        var n = parseFloat(String(parts[p]).replace(/[^\d.\-]/g, ''));
        vals.push(isFinite(n) ? n : 0);
      }
      labels.push(label);
      rows.push(vals);
      if (vals.length > maxSeries) maxSeries = vals.length;
    }
    var series = [];
    for (var s = 0; s < maxSeries; s++) {
      var values = [];
      for (var r = 0; r < rows.length; r++) {
        values.push(rows[r][s] === undefined ? 0 : rows[r][s]);
      }
      series.push({ name: '系列' + (s + 1), values: values });
    }
    return { labels: labels, series: series };
  }

  function chartCfgToText(cfg) {
    var labels = cfg.labels || [];
    var series = cfg.series || [];
    var lines = [];
    for (var i = 0; i < labels.length; i++) {
      var row = [labels[i]];
      for (var s = 0; s < series.length; s++) {
        row.push(chartFmt((series[s].values || [])[i]));
      }
      lines.push(row.join(','));
    }
    return lines.join('\n');
  }

  function chartHost() {
    var sec = currentSection() || lastSection();
    if (sec) return sec;
    var page = paper.querySelector('.hv-doc-page');
    return page || paper;
  }

  /* 导出器直接读取 img 的 data-office-* 作为几何信息：图表外框变化后写回 img。 */
  function syncChartExportBox(chart) {
    var img = chart ? chart.querySelector('img') : null;
    if (!img) return;
    var w = chart.offsetWidth, h = chart.offsetHeight;
    if (!w || !h) return;
    img.setAttribute('data-office-x', String(Math.round(parseFloat(chart.style.left) || 0)));
    img.setAttribute('data-office-y', String(Math.round(parseFloat(chart.style.top) || 0)));
    img.setAttribute('data-office-width', String(Math.round(w)));
    img.setAttribute('data-office-height', String(Math.round(h)));
  }

  function syncAllChartExportBoxes() {
    var list = paper.querySelectorAll('.hv-chart');
    for (var i = 0; i < list.length; i++) syncChartExportBox(list[i]);
  }

  function insertChartNode(cfg) {
    var url = drawChart(cfg);
    var host = chartHost();
    if (getComputedStyle(host).position === 'static') host.style.position = 'relative';
    var box = host === paper
      ? { width: Math.max(480, paper.clientWidth || CHART_W), height: CHART_H }
      : paddingBox(host);
    var w = Math.min(560, Math.max(300, Math.round(box.width - 80)));
    var h = Math.round(w * 9 / 16);
    var l = Math.max(0, Math.round((box.width - w) / 2));
    var t = Math.max(0, Math.round((box.height - h) / 2));
    var before = paper.innerHTML;
    var node = document.createElement('div');
    node.className = 'hv-chart';
    node.setAttribute('data-chart', JSON.stringify(cfg));
    node.style.cssText = 'position:absolute;left:' + l + 'px;top:' + t + 'px;width:' + w + 'px;'
      + 'height:' + h + 'px;z-index:6';
    var img = document.createElement('img');
    img.src = url;
    img.alt = cfg.title || '图表';
    img.style.cssText = 'width:100%;height:100%;display:block;pointer-events:none';
    node.appendChild(img);
    host.appendChild(node);
    syncChartExportBox(node);
    if (paper.innerHTML !== before) pushUndoState(before);
    saveRange(true);
    selectElement(node);
    clampAllSections();
    requestSync();
    status('已插入图表：双击图表可重新编辑数据');
    return true;
  }

  function updateChartNode(node, cfg) {
    var before = paper.innerHTML;
    var url = drawChart(cfg);
    var img = node.querySelector('img');
    if (!img) {
      img = document.createElement('img');
      img.style.cssText = 'width:100%;height:100%;display:block;pointer-events:none';
      node.appendChild(img);
    }
    img.src = url;
    img.alt = cfg.title || '图表';
    node.setAttribute('data-chart', JSON.stringify(cfg));
    syncChartExportBox(node);
    if (paper.innerHTML !== before) pushUndoState(before);
    saveRange(true);
    requestSync();
    status('图表已更新');
    return true;
  }

  function showChartModal(existing) {
    var cfg = {
      type: 'bar', title: '', theme: '#2E86DE',
      showLegend: true, showValues: true, labels: [], series: []
    };
    if (existing) {
      try {
        var raw = existing.getAttribute('data-chart');
        if (raw) cfg = JSON.parse(raw);
      } catch (e) { }
    }

    var panel = mk('div');
    panel.appendChild(mk('h3', 'margin:0 0 8px;font-size:16px;color:#111418',
      existing ? '编辑图表' : '插入图表'));
    panel.appendChild(mk('div', 'font-size:12px;color:#5B7284;margin:0 0 12px',
      '离线自绘为 PNG 图片，导出演示文稿时无需执行脚本。'));

    var preview = mk('img');
    preview.style.cssText = 'display:block;width:100%;max-width:420px;border:1px solid #D7E3EF;'
      + 'border-radius:8px;background:#F7FAFC;margin:0 0 10px';
    panel.appendChild(preview);

    var type = document.createElement('select');
    addOption(type, 'bar', '柱状图');
    addOption(type, 'line', '折线图');
    addOption(type, 'pie', '饼图');
    addOption(type, 'donut', '环形图');
    type.value = cfg.type || 'bar';

    var titleInput = mk('input');
    titleInput.type = 'text';
    titleInput.value = cfg.title || '';

    var dataInput = document.createElement('textarea');
    dataInput.rows = 6;
    dataInput.value = chartCfgToText(cfg);
    dataInput.placeholder = '每行：标签,数值\n多系列：标签,值1,值2';

    var themeInput = mk('input');
    themeInput.type = 'color';
    themeInput.value = /^#[0-9a-fA-F]{6}$/.test(cfg.theme || '') ? cfg.theme : '#2E86DE';

    var legend = document.createElement('input');
    legend.type = 'checkbox';
    legend.checked = cfg.showLegend !== false;
    var valuesChk = document.createElement('input');
    valuesChk.type = 'checkbox';
    valuesChk.checked = cfg.showValues !== false;

    var palette = document.createElement('select');
    addOption(palette, 'blue', '商务蓝');
    addOption(palette, 'warm', '暖色系');
    addOption(palette, 'fresh', '清新绿');
    addOption(palette, 'mono', '单色灰');
    palette.value = cfg.palette || 'blue';

    var axisChk = document.createElement('input');
    axisChk.type = 'checkbox';
    axisChk.checked = cfg.showAxis !== false;

    panel.appendChild(field('图表类型', type));
    panel.appendChild(field('标题（可留空）', titleInput));
    panel.appendChild(field('数据（每行：标签,数值；多系列：标签,值1,值2）', dataInput));
    panel.appendChild(field('配色方案', palette));
    panel.appendChild(field('主题色（自定义主色，优先于配色方案的第一色）', themeInput));

    var opts = mk('div', 'display:flex;gap:16px;align-items:center;flex-wrap:wrap;'
      + 'font-size:13px;color:#234;margin:0 0 8px');
    var l1 = mk('label', 'display:flex;gap:6px;align-items:center');
    l1.appendChild(legend);
    l1.appendChild(mk('span', '', '显示图例'));
    opts.appendChild(l1);
    var l2 = mk('label', 'display:flex;gap:6px;align-items:center');
    l2.appendChild(valuesChk);
    l2.appendChild(mk('span', '', '显示数值'));
    opts.appendChild(l2);
    var l3 = mk('label', 'display:flex;gap:6px;align-items:center');
    l3.appendChild(axisChk);
    l3.appendChild(mk('span', '', '显示坐标轴'));
    opts.appendChild(l3);
    panel.appendChild(opts);

    var err = mk('div', 'color:#C42B1C;font-size:12px;margin:0 0 6px;display:none');
    panel.appendChild(err);

    var buttons = mk('div', 'display:flex;justify-content:flex-end;gap:8px;margin-top:6px');
    var cancel = modalButton('取消', false);
    var ok = modalButton(existing ? '保存修改' : '插入图表', true);
    buttons.appendChild(cancel);
    buttons.appendChild(ok);
    panel.appendChild(buttons);

    function buildCfg() {
      var parsed = parseChartInput(dataInput.value);
      return {
        type: type.value,
        title: titleInput.value.trim(),
        theme: themeInput.value,
        palette: palette.value,
        showLegend: legend.checked,
        showValues: valuesChk.checked,
        showAxis: axisChk.checked,
        labels: parsed.labels,
        series: parsed.series
      };
    }

    function refreshPreview() {
      var next = buildCfg();
      if (!next.labels.length) { preview.removeAttribute('src'); return; }
      try { preview.src = drawChart(next); } catch (e) { }
    }

    var liveInputs = [type, dataInput, titleInput, themeInput, palette];
    for (var li = 0; li < liveInputs.length; li++) {
      liveInputs[li].addEventListener('input', refreshPreview);
      liveInputs[li].addEventListener('change', refreshPreview);
    }
    legend.addEventListener('change', refreshPreview);
    valuesChk.addEventListener('change', refreshPreview);
    axisChk.addEventListener('change', refreshPreview);
    refreshPreview();

    function confirm() {
      var parsed = parseChartInput(dataInput.value);
      if (!parsed.labels.length) {
        err.textContent = '请至少输入一行有效数据，例如：一月,120';
        err.style.display = 'block';
        return false;
      }
      var next = buildCfg();
      closeModal();
      if (existing && existing.parentNode) updateChartNode(existing, next);
      else insertChartNode(next);
      return true;
    }

    ok.addEventListener('click', function (e) { e.preventDefault(); confirm(); });
    cancel.addEventListener('click', function (e) { e.preventDefault(); closeModal(); });
    showModal(panel, confirm);
  }

  /* ---------- 内置版式模板（全部内联样式，导出 HTML / PPTX 均生效） ---------- */
  var TPL_SCHEMES = {
    light:    { bg: '#FFFFFF', ink: '#111418', sub: '#5B7284', accent: '#2E86DE', soft: '#EEF4FB', line: '#D7E3EF' },
    dark:     { bg: '#121A24', ink: '#F2F6FA', sub: '#9FB2C4', accent: '#34D3E8', soft: '#1C2734', line: '#2C3B4D' },
    academic: { bg: '#FBFBF7', ink: '#1F2A24', sub: '#55645B', accent: '#2F6B4F', soft: '#EDF3EE', line: '#D3DED6' },
    vivid:    { bg: '#FFF8F3', ink: '#221510', sub: '#7A5C4E', accent: '#F2603C', soft: '#FDECE3', line: '#F3D6C8' }
  };

  function tplWrap(s, inner) {
    return '<section class="slide" style="background:' + s.bg + ';color:' + s.ink
      + ';font-family:\'Microsoft YaHei\',\'Segoe UI\',sans-serif;box-sizing:border-box;'
      + 'display:flex;flex-direction:column;gap:2px">' + inner + '</section>';
  }

  function tplHead(s, kicker, title) {
    return '<div style="display:flex;align-items:center;gap:10px;margin:0 0 10px">'
      + '<span style="width:26px;height:4px;background:' + s.accent + ';border-radius:2px;display:inline-block"></span>'
      + '<span style="font-size:12px;letter-spacing:2px;color:' + s.sub + '">' + kicker + '</span></div>'
      + '<div style="margin:0 0 14px;font-size:30px;line-height:1.25;font-weight:700">' + title + '</div>';
  }

  function tplCard(s, inner, extra) {
    return '<div style="flex:1 1 0;min-width:0;background:' + s.soft + ';border:1px solid ' + s.line
      + ';border-radius:12px;padding:16px 18px;' + (extra || '') + '">' + inner + '</div>';
  }

  function tplPlaceholder(s, text) {
    return '<div style="flex:1 1 0;min-width:0;border:2px dashed ' + s.line + ';border-radius:12px;'
      + 'display:flex;align-items:center;justify-content:center;color:' + s.sub
      + ';font-size:13px;text-align:center;padding:12px">' + text + '</div>';
  }

  function buildTemplate(id, s) {
    var i;
    if (id === 'cover') {
      return '<div style="flex:1 1 auto;display:flex;flex-direction:column;justify-content:center">'
        + '<div style="width:72px;height:6px;background:' + s.accent + ';border-radius:3px;margin:0 0 24px"></div>'
        + '<div style="font-size:46px;font-weight:700;line-height:1.18">在此输入演示标题</div>'
        + '<div style="margin-top:16px;font-size:18px;color:' + s.sub + '">副标题 · 演讲人 · 2026</div></div>';
    }
    if (id === 'toc') {
      var items = ['项目背景与目标', '核心方案说明', '实施计划与里程碑', '预期收益与总结'];
      var cells = '';
      for (i = 0; i < items.length; i++) {
        cells += '<div style="display:flex;align-items:center;gap:12px;background:' + s.soft
          + ';border-radius:10px;padding:12px 14px">'
          + '<span style="font-size:22px;font-weight:700;color:' + s.accent + '">0' + (i + 1) + '</span>'
          + '<span style="font-size:16px">' + items[i] + '</span></div>';
      }
      return tplHead(s, 'CONTENTS', '目录')
        + '<div style="flex:1;display:grid;grid-template-columns:1fr 1fr;gap:14px;align-content:start">'
        + cells + '</div>';
    }
    if (id === 'bullets') {
      var pts = ['要点一：说明现状与问题', '要点二：给出解决方法', '要点三：展示关键数据', '要点四：下一步行动'];
      var ul = '';
      for (i = 0; i < pts.length; i++) {
        ul += '<li style="margin:0 0 12px;font-size:17px;line-height:1.5">' + pts[i] + '</li>';
      }
      return tplHead(s, 'OVERVIEW', '标题 + 要点')
        + '<ul style="flex:1;margin:0;padding-left:24px;color:' + s.ink + '">' + ul + '</ul>';
    }
    if (id === 'two') {
      return tplHead(s, 'COMPARE', '两栏对比')
        + '<div style="flex:1;display:flex;gap:16px;align-items:stretch">'
        + tplCard(s, '<div style="font-size:16px;font-weight:700;margin-bottom:8px;color:' + s.accent + '">方案 A</div>'
          + '<div style="font-size:14px;line-height:1.7;color:' + s.sub + '">在此填写方案 A 的优势与说明。</div>')
        + tplCard(s, '<div style="font-size:16px;font-weight:700;margin-bottom:8px;color:' + s.accent + '">方案 B</div>'
          + '<div style="font-size:14px;line-height:1.7;color:' + s.sub + '">在此填写方案 B 的优势与说明。</div>')
        + '</div>';
    }
    if (id === 'three') {
      var cards = '';
      for (i = 1; i <= 3; i++) {
        cards += tplCard(s, '<div style="width:30px;height:30px;border-radius:50%;background:' + s.accent
          + ';color:#fff;display:flex;align-items:center;justify-content:center;font-size:14px;font-weight:700;margin-bottom:10px">'
          + i + '</div><div style="font-size:15px;font-weight:700;margin-bottom:6px">要点 ' + i + '</div>'
          + '<div style="font-size:13px;line-height:1.6;color:' + s.sub + '">补充说明文字。</div>');
      }
      return tplHead(s, 'KEY POINTS', '三栏卡片')
        + '<div style="flex:1;display:flex;gap:14px;align-items:stretch">' + cards + '</div>';
    }
    if (id === 'chart') {
      return tplHead(s, 'DATA', '数据图表')
        + '<div style="flex:1;display:flex;gap:18px;align-items:stretch">'
        + tplCard(s, '<div style="font-size:14px;font-weight:700;margin-bottom:10px">关键结论</div>'
          + '<div style="font-size:13px;line-height:1.8;color:' + s.sub + '">· 结论一<br/>· 结论二<br/>· 结论三</div>', 'flex:0 0 34%')
        + tplPlaceholder(s, '在此插入图表<br/>（左侧「图形 → 插入图表…」）')
        + '</div>';
    }
    if (id === 'timeline') {
      var nodes = ['2024 Q1', '2024 Q3', '2025 Q1', '2025 Q4'];
      var row = '';
      for (i = 0; i < nodes.length; i++) {
        row += '<div style="flex:1;text-align:center;position:relative">'
          + '<div style="height:3px;background:' + s.line + ';margin-top:14px"></div>'
          + '<div style="width:14px;height:14px;border-radius:50%;background:' + s.accent
          + ';margin:-8px auto 10px;border:3px solid ' + s.bg + '"></div>'
          + '<div style="font-size:13px;font-weight:700;margin-bottom:4px">' + nodes[i] + '</div>'
          + '<div style="font-size:12px;color:' + s.sub + '">阶段说明</div></div>';
      }
      return tplHead(s, 'ROADMAP', '时间线')
        + '<div style="flex:1;display:flex;gap:6px;align-items:flex-start">' + row + '</div>';
    }
    if (id === 'quote') {
      return '<div style="flex:1;display:flex;flex-direction:column;justify-content:center;padding:0 40px">'
        + '<div style="font-size:64px;line-height:1;color:' + s.accent + ';font-family:Georgia,serif">&#8220;</div>'
        + '<div style="font-size:26px;line-height:1.5;font-weight:600;margin:8px 0 18px">把最重要的一句话放在这里，让观众记住这一页。</div>'
        + '<div style="font-size:14px;color:' + s.sub + '">— 引用来源 / 演讲人</div></div>';
    }
    if (id === 'image') {
      return tplHead(s, 'VISUAL', '图文页')
        + '<div style="flex:1;display:flex;gap:18px;align-items:stretch">'
        + '<div style="flex:1 1 0;display:flex;flex-direction:column;justify-content:center">'
        + '<div style="font-size:14px;line-height:1.9;color:' + s.sub + '">在此填写正文说明。<br/>'
        + '可继续分条描述关键信息。</div></div>'
        + tplPlaceholder(s, '在此插入图片<br/>（左侧「图片 → 插入图片」）')
        + '</div>';
    }
    if (id === 'ending') {
      return '<div style="flex:1;display:flex;flex-direction:column;align-items:center;justify-content:center">'
        + '<div style="width:72px;height:6px;background:' + s.accent + ';border-radius:3px;margin-bottom:22px"></div>'
        + '<div style="font-size:44px;font-weight:700">谢谢观看</div>'
        + '<div style="margin-top:16px;font-size:16px;color:' + s.sub + '">联系方式 ·邮箱 / 电话 / 网址</div></div>';
    }
    return '';
  }

  function insertSlideTemplate(id, scheme, atIndex) {
    var s = TPL_SCHEMES[scheme] || TPL_SCHEMES.light;
    var inner = buildTemplate(id, s);
    if (!inner) return { ok: false, index: -1 };
    var holder = document.createElement('div');
    holder.innerHTML = tplWrap(s, inner);
    var sec = holder.firstElementChild;
    if (!sec) return { ok: false, index: -1 };

    var before = paper.innerHTML;
    var list = slides();
    var anchor = (typeof atIndex === 'number' && atIndex >= 0 && atIndex < list.length)
      ? list[atIndex] : (currentSection() || null);
    if (anchor && anchor.parentNode) anchor.parentNode.insertBefore(sec, anchor.nextSibling);
    else if (list.length) list[list.length - 1].parentNode.appendChild(sec);
    else paper.appendChild(sec);

    pushUndoState(before);
    var idx = slides().indexOf(sec);
    post({ type: 'slides-changed', action: 'insert', index: idx });
    setTimeout(function () {
      try { if (window.__hvx && window.__hvx.goto) window.__hvx.goto(idx, true); } catch (e) { }
      requestSync();
    }, 40);
    return { ok: true, index: idx };
  }

  /* ---------- 一键应用配色方案到全部幻灯片（导出 PPTX 时生效） ---------- */
  function applyScheme(scheme) {
    var s = TPL_SCHEMES[scheme] || TPL_SCHEMES.light;
    var before = paper.innerHTML;
    var list = slides();
    var i, j;
    for (i = 0; i < list.length; i++) {
      var sec = list[i];
      // 只改背景色，保留背景图片；文字颜色写入内联样式，导出 PPTX 才能读到。
      sec.style.backgroundColor = s.bg;
      sec.style.color = s.ink;
      var nodes = sec.querySelectorAll('h1,h2,h3,p,li,blockquote,td,th,span,strong,em,div');
      for (j = 0; j < nodes.length; j++) {
        var n = nodes[j];
        if (n.closest && (n.closest('.hv-chart') || n.closest('.js-widget') || n.closest('.html-embed'))) continue;
        if (!n.style.color) n.style.color = s.ink;
      }
    }
    if (paper.innerHTML !== before) pushUndoState(before);
    requestSync();
    return true;
  }

  /* ---------- 形状库 / 图标库（插入到当前页中央，可拖动缩放） ---------- */
  var HV_SHAPES = {
    rect: function (c) { return '<rect x="2" y="2" width="96" height="96" fill="' + c + '"/>'; },
    round: function (c) { return '<rect x="2" y="2" width="96" height="96" rx="16" fill="' + c + '"/>'; },
    ellipse: function (c) { return '<ellipse cx="50" cy="50" rx="48" ry="48" fill="' + c + '"/>'; },
    triangle: function (c) { return '<polygon points="50,4 96,94 4,94" fill="' + c + '"/>'; },
    diamond: function (c) { return '<polygon points="50,3 97,50 50,97 3,50" fill="' + c + '"/>'; },
    hexagon: function (c) { return '<polygon points="25,5 75,5 98,50 75,95 25,95 2,50" fill="' + c + '"/>'; },
    pentagon: function (c) { return '<polygon points="50,3 97,38 79,95 21,95 3,38" fill="' + c + '"/>'; },
    star5: function (c) { return '<polygon points="50,3 61,38 98,38 68,60 79,95 50,73 21,95 32,60 2,38 39,38" fill="' + c + '"/>'; },
    star6: function (c) { return '<polygon points="50,3 62,25 88,12 84,40 97,50 84,60 88,88 62,75 50,97 38,75 12,88 16,60 3,50 16,40 12,12 38,25" fill="' + c + '"/>'; },
    heart: function (c) { return '<path d="M50 90 C18 68 6 52 6 36 A22 22 0 0 1 50 28 A22 22 0 0 1 94 36 C94 52 82 68 50 90Z" fill="' + c + '"/>'; },
    cloud: function (c) { return '<path d="M30 80 A20 20 0 0 1 26 42 A26 26 0 0 1 76 36 A17 17 0 0 1 80 80 Z" fill="' + c + '"/>'; },
    arrowRight: function (c) { return '<polygon points="4,38 62,38 62,16 96,50 62,84 62,62 4,62" fill="' + c + '"/>'; },
    arrowUp: function (c) { return '<polygon points="38,96 38,38 16,38 50,4 84,38 62,38 62,96" fill="' + c + '"/>'; },
    arrowLeft: function (c) { return '<polygon points="96,38 38,38 38,16 4,50 38,84 38,62 96,62" fill="' + c + '"/>'; },
    arrowDown: function (c) { return '<polygon points="38,4 38,62 16,62 50,96 84,62 62,62 62,4" fill="' + c + '"/>'; },
    chevron: function (c) { return '<polygon points="4,10 40,50 4,90 28,90 66,50 28,10" fill="' + c + '"/>'; },
    cross: function (c) { return '<polygon points="38,4 62,4 62,38 96,38 96,62 62,62 62,96 38,96 38,62 4,62 4,38 38,38" fill="' + c + '"/>'; },
    callout: function (c) { return '<path d="M12 10 H88 A4 4 0 0 1 92 14 V66 A4 4 0 0 1 88 70 H52 L32 92 L36 70 H12 A4 4 0 0 1 8 66 V14 A4 4 0 0 1 12 10 Z" fill="' + c + '"/>'; },
    doubleArrow: function (c) { return '<polygon points="4,50 30,24 30,42 70,42 70,24 96,50 70,76 70,58 30,58 30,76" fill="' + c + '"/>'; },
    line: function (c) { return '<rect x="4" y="45" width="92" height="10" rx="5" fill="' + c + '"/>'; }
  };

  function placeInCurrentPage(el, w, h) {
    var sec = currentSection() || (slides().length ? slides()[slides().length - 1] : paper);
    if (!sec || !sec.appendChild) sec = paper;
    var pw = Math.max(120, sec.clientWidth || 900);
    var ph = Math.max(90, sec.clientHeight || 500);
    var left = Math.max(8, Math.round((pw - w) / 2));
    var top = Math.max(8, Math.round((ph - h) / 2));
    el.style.position = 'absolute';
    el.style.left = left + 'px';
    el.style.top = top + 'px';
    el.style.width = w + 'px';
    el.style.height = h + 'px';
    el.style.zIndex = '6';
    el.style.margin = '0';
    sec.appendChild(el);
    return el;
  }

  /* 矢量形状：DOM 里保留 SVG（可改填充/描边），导出 PPTX 时映射为原生预设形状。 */
  function renderShapeSvg(el) {
    var name = el.getAttribute('data-hv-shape');
    var fill = el.getAttribute('data-hv-fill') || '#2E86DE';
    var stroke = el.getAttribute('data-hv-stroke') || '';
    var sw = parseFloat(el.getAttribute('data-hv-stroke-width') || '0') || 0;
    var body = HV_SHAPES[name] ? HV_SHAPES[name](fill) : '';
    var extra = stroke && sw > 0 ? ' stroke="' + stroke + '" stroke-width="' + sw + '"' : '';
    el.innerHTML = '<svg viewBox="0 0 100 100" preserveAspectRatio="none" '
      + 'style="width:100%;height:100%;display:block;overflow:visible">'
      + '<g' + extra + '>' + body + '</g></svg>';
  }

  function insertLibraryShape(name, color) {
    if (!HV_SHAPES[name]) return false;
    var w = name === 'line' ? 240 : 180;
    var h = name === 'line' ? 24 : 140;
    var el = document.createElement('div');
    el.className = 'hv-shape';
    el.setAttribute('data-hv-shape', name);
    el.setAttribute('data-hv-fill', color || '#2E86DE');
    el.style.cursor = 'move';
    el.style.overflow = 'visible';
    renderShapeSvg(el);
    var before = paper.innerHTML;
    placeInCurrentPage(el, w, h);
    pushUndoState(before);
    selectedEl = el;
    selection = [el];
    refreshSelectionChrome();
    requestSync();
    return true;
  }

  function setShapeStyle(fill, stroke, strokeWidth) {
    var el = selectionList()[0];
    if (!el || !el.getAttribute || !el.getAttribute('data-hv-shape')) return false;
    var before = paper.innerHTML;
    if (fill) el.setAttribute('data-hv-fill', fill === 'none' ? '' : fill);
    if (stroke != null) el.setAttribute('data-hv-stroke', stroke === 'none' ? '' : stroke);
    if (strokeWidth != null) el.setAttribute('data-hv-stroke-width', String(strokeWidth));
    renderShapeSvg(el);
    if (paper.innerHTML !== before) pushUndoState(before);
    refreshSelectionChrome();
    requestSync();
    return true;
  }

  function insertLibraryIcon(glyph, color) {
    var g = String(glyph || '').trim();
    if (!g) return false;
    var el = document.createElement('div');
    el.className = 'hv-icon';
    el.textContent = g;
    el.style.overflow = 'hidden';
    el.style.lineHeight = '1';
    el.style.fontSize = '56px';
    el.style.color = color || '#2E86DE';
    el.style.cursor = 'move';
    var before = paper.innerHTML;
    placeInCurrentPage(el, 80, 80);
    pushUndoState(before);
    selectedEl = el;
    selection = [el];
    refreshSelectionChrome();
    requestSync();
    return true;
  }

  /* 右侧属性面板：读取 / 写入选中对象的几何信息（页内 CSS 像素）。 */
  function selectionBox() {
    var el = (selectionList()[0]) || null;
    if (!el) return null;
    var sec = sectionOf(el);
    var box = sec ? paddingBox(sec) : null;
    if (!box) return null;
    var z = viewScale();
    var r = el.getBoundingClientRect();
    return {
      x: Math.round((r.left - box.left) / z),
      y: Math.round((r.top - box.top) / z),
      w: Math.round(el.offsetWidth),
      h: Math.round(el.offsetHeight)
    };
  }

  function setSelectionBox(box) {
    var el = selectionList()[0];
    if (!el || !box) return false;
    var sec = sectionOf(el);
    if (!sec) return false;
    var before = paper.innerHTML;
    ensureAbsolute(el, sec);
    var b = paddingBox(sec);
    var l = Math.max(0, Math.min(Number(box.x) || 0, Math.max(0, b.width - 8)));
    var t = Math.max(0, Math.min(Number(box.y) || 0, Math.max(0, b.height - 8)));
    var w = Math.max(8, Number(box.w) || el.offsetWidth);
    var h = Math.max(8, Number(box.h) || el.offsetHeight);
    el.style.left = Math.round(l) + 'px';
    el.style.top = Math.round(t) + 'px';
    el.style.width = Math.round(w) + 'px';
    el.style.height = Math.round(h) + 'px';
    if (paper.innerHTML !== before) pushUndoState(before);
    refreshSelectionChrome();
    requestSync();
    return true;
  }

  /* 把“当前选中的是什么”回传宿主，驱动属性面板动态显示。 */
  var lastSelectionSig = '';
  function selectionKindOf(el) {
    if (!el) return 'none';
    var tag = el.tagName;
    if (tag === 'IMG') return 'image';
    if (tag === 'TABLE') return 'table';
    if (tag === 'IFRAME' || tag === 'VIDEO' || tag === 'CANVAS' || tag === 'AUDIO') return 'media';
    if (el.classList && el.classList.contains('hv-chart')) return 'chart';
    if (el.classList && (el.classList.contains('hv-shape') || el.classList.contains('hv-icon'))) return 'shape';
    var pos = '';
    try { pos = getComputedStyle(el).position; } catch (e) { }
    return pos === 'absolute' ? 'shape' : 'text';
  }

  function postSelectionInfo() {
    var info = { type: 'selection', kind: 'none' };
    var list = selectionList();
    if (list.length > 1) {
      info.kind = 'multi';
      info.count = list.length;
    } else if (list.length === 1) {
      var el = list[0];
      info.kind = selectionKindOf(el);
      info.tag = String(el.tagName || '').toLowerCase();
      var b = selectionBox();
      if (b) { info.x = b.x; info.y = b.y; info.w = b.w; info.h = b.h; }
      if (el.getAttribute && el.getAttribute('data-hv-shape')) {
        info.shape = el.getAttribute('data-hv-shape');
        info.fill = el.getAttribute('data-hv-fill') || '';
        info.stroke = el.getAttribute('data-hv-stroke') || '';
        info.strokeWidth = parseFloat(el.getAttribute('data-hv-stroke-width') || '0') || 0;
      }
    } else if (selectedSection) {
      info.kind = 'slide';
    }
    var sig = JSON.stringify(info);
    if (sig === lastSelectionSig) return;
    lastSelectionSig = sig;
    post(info);
  }

  /* ---------- 一键美化：统一标题层级、段落间距，并把绝对定位对象吸附到 8px 网格 ---------- */
  function beautify() {
    var before = paper.innerHTML;
    var list = slides();
    var grid = 8;
    var headings = 0, boxes = 0;

    function snap(v, min) {
      return Math.max(min, Math.round(v / grid) * grid);
    }

    for (var i = 0; i < list.length; i++) {
      var sec = list[i];

      var hs = sec.querySelectorAll('h1,h2,h3,h4,h5,h6');
      for (var h = 0; h < hs.length; h++) {
        var el = hs[h];
        var tag = el.tagName;
        var size = tag === 'H1' ? 34 : tag === 'H2' ? 24 : tag === 'H3' ? 18 : 15;
        el.style.fontSize = size + 'px';
        el.style.lineHeight = '1.3';
        el.style.margin = tag === 'H1' ? '0 0 14px' : '0 0 10px';
        el.style.fontWeight = (tag === 'H1' || tag === 'H2') ? '700' : '600';
        el.style.textAlign = 'left';
        headings++;
      }

      var ps = sec.querySelectorAll('p,li');
      for (var p = 0; p < ps.length; p++) {
        ps[p].style.lineHeight = '1.7';
        if (ps[p].tagName === 'P') ps[p].style.margin = '0 0 10px';
      }

      var kids = sec.querySelectorAll('*');
      for (var k = 0; k < kids.length; k++) {
        var obj = kids[k];
        if (obj === sec) continue;
        var pos = '';
        try { pos = getComputedStyle(obj).position; } catch (e) { }
        if (pos !== 'absolute') continue;
        // 旋转对象按外接矩形吸附会偏移，跳过。
        if (obj.getAttribute && obj.getAttribute('data-hv-rot')) continue;
        var l = parseFloat(obj.style.left), t = parseFloat(obj.style.top);
        var w = parseFloat(obj.style.width), hh = parseFloat(obj.style.height);
        if (!isNaN(l)) obj.style.left = snap(l, 0) + 'px';
        if (!isNaN(t)) obj.style.top = snap(t, 0) + 'px';
        if (!isNaN(w)) obj.style.width = snap(w, grid) + 'px';
        if (!isNaN(hh)) obj.style.height = snap(hh, grid) + 'px';
        boxes++;
      }
    }

    if (paper.innerHTML !== before) {
      pushUndoState(before);
      requestSync();
    }
    status('一键美化：已统一 ' + list.length + ' 页的标题（' + headings + ' 处）与对象网格（' + boxes + ' 个）。');
    return { ok: true, slides: list.length, headings: headings, boxes: boxes };
  }

  /* ---------- 幻灯片排序：把 from 页移动到 to 位置 ---------- */
  function moveSlide(from, to) {
    var list = slides();
    if (from < 0 || to < 0 || from >= list.length || to >= list.length || from === to) return false;
    var before = paper.innerHTML;
    var node = list[from];
    var anchor = list[to];
    if (!node || !anchor || !anchor.parentNode) return false;
    if (from < to) anchor.parentNode.insertBefore(node, anchor.nextSibling);
    else anchor.parentNode.insertBefore(node, anchor);
    pushUndoState(before);
    post({ type: 'slides-changed', action: 'reorder', from: from, to: to });
    setTimeout(function () {
      try { if (window.__hvx && window.__hvx.goto) window.__hvx.goto(to, true); } catch (e) { }
      requestSync();
    }, 30);
    return true;
  }

  /* ---------- 对齐 / 分布（多选按并集，单选按整页） ---------- */
  function selectionRects() {
    var list = selectionList();
    var out = [];
    for (var i = 0; i < list.length; i++) {
      var el = list[i];
      var sec = sectionOf(el);
      if (!sec) continue;
      var box = paddingBox(sec);
      if (!box) continue;
      var z = viewScale();
      var l = parseFloat(el.style.left), t = parseFloat(el.style.top);
      if (isNaN(l) || isNaN(t)) {
        var r = el.getBoundingClientRect();
        l = (r.left - box.left) / z;
        t = (r.top - box.top) / z;
      }
      out.push({ el: el, l: l, t: t, w: el.offsetWidth, h: el.offsetHeight, sec: sec, box: box });
    }
    return out;
  }

  function alignSelection(mode) {
    var items = selectionRects();
    if (!items.length) return false;
    var before = paper.innerHTML;
    var refL = 0, refT = 0, refR = 0, refB = 0;
    if (items.length === 1) {
      refL = 0; refT = 0;
      refR = items[0].box.width; refB = items[0].box.height;
    } else {
      refL = Infinity; refT = Infinity; refR = -Infinity; refB = -Infinity;
      for (var i = 0; i < items.length; i++) {
        refL = Math.min(refL, items[i].l);
        refT = Math.min(refT, items[i].t);
        refR = Math.max(refR, items[i].l + items[i].w);
        refB = Math.max(refB, items[i].t + items[i].h);
      }
    }
    for (var k = 0; k < items.length; k++) {
      var it = items[k];
      var l = it.l, t = it.t;
      if (mode === 'left') l = refL;
      else if (mode === 'center') l = refL + (refR - refL - it.w) / 2;
      else if (mode === 'right') l = refR - it.w;
      else if (mode === 'top') t = refT;
      else if (mode === 'middle') t = refT + (refB - refT - it.h) / 2;
      else if (mode === 'bottom') t = refB - it.h;
      ensureAbsolute(it.el, it.sec);
      it.el.style.left = Math.round(l) + 'px';
      it.el.style.top = Math.round(t) + 'px';
    }
    if (paper.innerHTML !== before) pushUndoState(before);
    refreshSelectionChrome();
    requestSync();
    return true;
  }

  function distributeSelection(axis) {
    var items = selectionRects();
    if (items.length < 3) return false;
    items.sort(function (a, b) { return axis === 'h' ? a.l - b.l : a.t - b.t; });
    var before = paper.innerHTML;
    if (axis === 'h') {
      var first = items[0], last = items[items.length - 1];
      var total = (last.l + last.w) - first.l;
      var used = 0;
      for (var i = 0; i < items.length; i++) used += items[i].w;
      var gap = (total - used) / (items.length - 1);
      var cursor = first.l;
      for (var k = 0; k < items.length; k++) {
        items[k].el.style.left = Math.round(cursor) + 'px';
        cursor += items[k].w + gap;
      }
    } else {
      var f = items[0], l2 = items[items.length - 1];
      var totalV = (l2.t + l2.h) - f.t;
      var usedV = 0;
      for (var j = 0; j < items.length; j++) usedV += items[j].h;
      var gapV = (totalV - usedV) / (items.length - 1);
      var cur = f.t;
      for (var m = 0; m < items.length; m++) {
        items[m].el.style.top = Math.round(cur) + 'px';
        cur += items[m].h + gapV;
      }
    }
    if (paper.innerHTML !== before) pushUndoState(before);
    refreshSelectionChrome();
    requestSync();
    return true;
  }

  window.__hv = {
    version: 2,
    setContent: function (html) {
      restoring = true;
      paper.innerHTML = html || '';
      savedRange = null;
      selectedEl = null;
      selection = [];
      selectedSection = null;
      hideElBox();
      hideMultiBox();
      clearGuides();
      hideSectionChrome();
      exitCrop();
      undoStack.length = 0;
      redoStack.length = 0;
      restoring = false;
      runScripts();
      watchFrames();
    },
    getContent: function () {
      // 分页容器与隐藏页只属于编辑视图，不写入项目文件。
      var html = window.__officeWorkspace ? window.__officeWorkspace.cleanHtml() : paper.innerHTML;
      return JSON.stringify({ html: html, text: paper.innerText });
    },
    insertHtml: insertHtml,
    insertMedia: insertMedia,
    runScripts: runScripts,
    cmd: cmd,
    cmdValue: cmdValue,
    block: block,
    foreColor: foreColor,
    fontSize: fontSize,
    fontFamily: fontFamily,
    insertTable: insertTable,
    link: link,
    insertFrame: insertFrame,
    openChartModal: function () { showChartModal(null); },
    insertRow: insertRow,
    deleteRow: deleteRow,
    insertCol: insertCol,
    deleteCol: deleteCol,
    mergeRight: mergeRight,
    unmerge: unmerge,
    boldRow: boldRow,
    cellBackground: cellBackground,
    sumColumn: sumColumn,
    newSlide: newSlide,
    insertSlideData: insertSlideData,
    insertSlideTemplate: insertSlideTemplate,
    applyScheme: applyScheme,
    insertLibraryShape: insertLibraryShape,
    insertLibraryIcon: insertLibraryIcon,
    setShapeStyle: setShapeStyle,
    beautify: beautify,
    moveSlide: moveSlide,
    alignSelection: alignSelection,
    distributeSelection: distributeSelection,
    selectionBox: selectionBox,
    setSelectionBox: setSelectionBox,
    addNotes: addNotes,
    slideBackground: slideBackground,
    setSlideBackground: function (scope, mode, value, start, end) {
      var targets = resolveBgTargets(scope || 'current', start || 1, end || start || 1,
        selectedSection || currentSection());
      var before = paper.innerHTML;
      applyBackgroundTo(targets, mode === 'image' ? 'image' : 'color', value || '');
      if (paper.innerHTML !== before) pushUndoState(before);
      post({ type: 'slides-changed', action: 'background' });
      return targets.length;
    },
    undo: undo,
    redo: redo,
    canUndo: function () { return undoStack.length > 0; },
    canRedo: function () { return redoStack.length > 0; },
    selectPage: function (i) { var list = slides(); if (list[i]) selectSection(list[i]); },
    clampAll: clampAllSections,
    zOrder: zOrder,
    deleteSelection: deleteSelection,
    duplicateSelection: duplicateSelection,
    toggleGridSnap: toggleGridSnap
  };

  // 覆盖 index.html 的默认插入实现：支持选区恢复、16:9 iframe、图片选中手柄。
  try { window.insertMedia = insertMedia; } catch (e) { }

  // 按任务约定暴露克隆后的选区 Range（只读 getter，方便宿主/调试查看）。
  try {
    Object.defineProperty(window.__hv, 'savedRange', {
      get: function () { return savedRange; },
      configurable: true
    });
  } catch (e) { }

  /* __hvx 由 HtmlEditorPage.Pptx.cs 注入（本任务不改该文件）：
     这里在它出现后包一层，使演示文稿工具的格式命令同样先还原选区、并纳入撤回栈。 */
  function patchPptx() {
    if (!window.__hvx || window.__hvx.__hvPatched) return true;
    window.__hvx.__hvPatched = true;

    function wrapFormat(name) {
      var orig = window.__hvx[name];
      if (typeof orig !== 'function') return;
      window.__hvx[name] = function () {
        if (!restoreRange()) ensureCaret();
        var before = paper.innerHTML;
        var result = orig.apply(window.__hvx, arguments);
        if (paper.innerHTML !== before) pushUndoState(before);
        saveRange(true);
        return result;
      };
    }

    function wrapChange(name, afterPointerUp) {
      var orig = window.__hvx[name];
      if (typeof orig !== 'function') return;
      window.__hvx[name] = function () {
        var before = paper.innerHTML;
        var result = orig.apply(window.__hvx, arguments);
        if (afterPointerUp) {
          var handler = function () {
            document.removeEventListener('pointerup', handler, true);
            setTimeout(function () {
              if (paper.innerHTML !== before) pushUndoState(before);
              clampAllSections();
              requestSync();
            }, 0);
          };
          document.addEventListener('pointerup', handler, true);
        } else if (paper.innerHTML !== before) {
          pushUndoState(before);
        }
        return result;
      };
    }

    wrapFormat('cmd');
    wrapFormat('applyFontSize');
    wrapFormat('applyFontFamily');
    wrapFormat('applyForeColor');
    wrapChange('addTextBox', false);
    wrapChange('beginDraw', true);
    wrapChange('insertIntoPage', false);
    wrapChange('removePage', false);
    wrapChange('setBackground', false);
    wrapChange('clearBackground', false);
    return true;
  }

  var patchTries = 0;
  var patchTimer = setInterval(function () {
    patchTries++;
    if (patchPptx() || patchTries > 200) clearInterval(patchTimer);
  }, 600);

  watchFrames();
})();
""";
}
