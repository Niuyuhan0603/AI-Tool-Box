using AI_Tool_Box.Controls;
using AI_Tool_Box.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Serilog;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windows.Data.Pdf;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace AI_Tool_Box.Views;

/// <summary>
/// 错题本导入预览窗口（独立可缩放窗口）：直接预览来源文件（PDF 原文 / DOCX 渲染 HTML / 图片），
/// 支持按页局部选题并累积到 <see cref="Selected"/>。
///   • PDF：Windows.Data.Pdf 逐页渲染；可缩放（＋/－/适应宽度/100% 或 Ctrl+滚轮）并滚动；
///         框选=像截图工具一样任意方向拖拽矩形（记录 PDF 坐标点的 CropBox），
///         并把裁剪区域渲染成 PNG 缩略图写入 ThumbnailPath / AnswerImagePath。
///   • 图片：框选后用 BitmapDecoder 裁剪为 PNG（同时作为缩略图）。
///   • DOCX：word/document.xml → HTML 在 WebView2 中渲染，取选中范围的 HTML 片段。
/// 由调用方通过 <see cref="ShowDialogAsync"/> 打开；返回 Primary 表示用户确认选题。
/// </summary>
public sealed partial class WrongBookImportDialog : Window
{
    private readonly ILogger _logger;
    private readonly ITransformService _transform;
    private readonly string _path;
    private readonly string _fileName;
    private readonly string _ext;
    private readonly ObservableCollection<WrongBookImportRow> _added = new();

    // 窗口返回值（取消/关闭 → None，确认 → Primary）
    private readonly TaskCompletionSource<ContentDialogResult> _tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ContentDialogResult _result = ContentDialogResult.None;
    private bool _initialActivated;
    private bool _resizeGuard;

    // 右侧操作面板显示/隐藏
    private bool _panelHidden;
    private double _panelWidth = 300;

    private bool _isPdf, _isImage, _isDocx;

    // PDF
    private PdfDocument? _pdf;
    private int _pdfPages;
    private int _pageIndex = 1;

    // 缩放（显示比例）
    private double _scale = 1.0;
    private bool _initialFitDone;
    private bool _userZoomed;   // 用户手动缩放过则不再跟随窗口宽度自动适配
    private double _lastFitVw;  // 上次自动适配时的预览区宽度（用于过滤拖拽分隔条的高频事件）

    // 源尺寸（PDF 点 / 图片像素）与显示尺寸
    private double _pageW, _pageH;
    private double _dispW = 1, _dispH = 1;

    // 框选
    private bool _cropping;
    private Windows.Foundation.Point _cropStart;

    // 分隔条拖拽
    private bool _splitDragging;
    private double _splitStartX;
    private double _splitStartWidth;

    /// <summary>确认加入的错题集合（对话框「确定选题」后由调用方读取）。</summary>
    public IReadOnlyList<WrongQuestion> Selected => _added.Select(r => r.Question).ToList();

    /// <summary>初始化导入预览窗口。</summary>
    public WrongBookImportDialog(ILogger logger, ITransformService transform, string filePath)
    {
        InitializeComponent();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _transform = transform ?? throw new ArgumentNullException(nameof(transform));
        _path = filePath;
        _fileName = Path.GetFileName(filePath);
        _ext = Path.GetExtension(filePath).ToLowerInvariant();
        Title = "导入预览与选题";
        AddedList.ItemsSource = _added;
        PreviewScroller.PointerWheelChanged += OnPreviewWheelChanged;
        PreviewScroller.SizeChanged += OnPreviewSizeChanged;
        Activated += OnFirstActivated;
        Closed += OnWindowClosed;
        AppWindow.Changed += OnAppWindowChanged;
        InitWindow();
    }

    /// <summary>
    /// 打开窗口并等待用户选择结果：Primary = 已确认选题（读取 <see cref="Selected"/>），None = 取消/关闭。
    /// 窗口首次激活后开始加载预览，避免 WebView2 在无窗口句柄时初始化。
    /// </summary>
    public Task<ContentDialogResult> ShowDialogAsync()
    {
        if (!_initialActivated) Activate();
        return _tcs.Task;
    }

    /// <summary>设置窗口默认大小（1240×900）并相对主窗口居中；显式允许缩放/最大化。</summary>
    private void InitWindow()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsResizable = true;
                presenter.IsMaximizable = true;
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "设置导入预览窗口可缩放属性失败");
        }

        // 小屏幕上按工作区收敛，避免窗口大于屏幕导致底部按钮不可见
        RectInt32? work = null;
        try
        {
            work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)?.WorkArea;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "读取显示器工作区失败，按默认尺寸打开");
        }

        var w = Math.Clamp(1240, 720, Math.Max(720, (work?.Width ?? 1600) - 40));
        var h = Math.Clamp(900, 520, Math.Max(520, (work?.Height ?? 1000) - 40));

        try
        {
            AppWindow.Resize(new SizeInt32(w, h));

            // 以主窗口中心为参考居中；主窗口不可用时退化为工作区居中
            var host = App.MainWindow?.AppWindow;
            int x, y;
            if (host is not null)
            {
                x = host.Position.X + (host.Size.Width - w) / 2;
                y = host.Position.Y + (host.Size.Height - h) / 2;
            }
            else
            {
                x = (work?.X ?? 0) + ((work?.Width ?? w) - w) / 2;
                y = (work?.Y ?? 0) + ((work?.Height ?? h) - h) / 2;
            }
            if (work is { } wa)
            {
                // 保证整窗落在工作区内（标题栏与底部按钮始终可见）
                x = Math.Clamp(x, wa.X, wa.X + Math.Max(0, wa.Width - w));
                y = Math.Clamp(y, wa.Y, wa.Y + Math.Max(0, wa.Height - h));
            }
            AppWindow.Move(new PointInt32(x, y));
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "初始化导入预览窗口尺寸失败，使用系统默认尺寸");
        }
    }

    /// <summary>窗口首次激活后加载预览并做首次「适应宽度」。</summary>
    private async void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_initialActivated || args.WindowActivationState == WindowActivationState.Deactivated) return;
        _initialActivated = true;
        Activated -= OnFirstActivated;

        await LoadSourceAsync();
        // 若布局的 SizeChanged 早于文件加载触发，这里补一次按实际视口宽度的适配
        if (!_initialFitDone && (_isPdf || _isImage) && _pageW > 0 && PreviewScroller.ViewportWidth > 2)
        {
            _initialFitDone = true;
            _lastFitVw = PreviewScroller.ViewportWidth;
            _scale = FitScale();
            await ApplyZoomAsync();
        }
        UpdateConfirmState();
    }

    /// <summary>限制窗口最小尺寸，保证按钮条与操作面板始终可见（小窗口时内容仍可内部滚动）。</summary>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidSizeChange || _resizeGuard) return;
        var size = sender.Size;
        var w = Math.Max(size.Width, 720);
        var h = Math.Max(size.Height, 520);
        if (w == size.Width && h == size.Height) return;
        try
        {
            _resizeGuard = true;
            sender.Resize(new SizeInt32(w, h));
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "限制导入预览窗口最小尺寸失败");
        }
        finally
        {
            _resizeGuard = false;
        }
    }

    /// <summary>窗口关闭：回传结果（未经确认一律 None），解除事件订阅并关闭本窗口自己的 WebView2。</summary>
    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        AppWindow.Changed -= OnAppWindowChanged;
        _tcs.TrySetResult(_result);

        try
        {
            // 独立窗口不会随主窗口卸载，必须显式关闭 DOCX 预览的 WebView2，避免 msedgewebview2 残留
            DocxWeb.Close();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "关闭导入预览 WebView2 失败");
        }
        finally
        {
            WebView2Lifecycle.Unregister(DocxWeb);
        }
    }

    private async Task LoadSourceAsync()
    {
        try
        {
            _isPdf = _ext == ".pdf";
            _isDocx = _ext == ".docx";
            _isImage = !_isPdf && !_isDocx;

            TypeText.Text = _isPdf ? "PDF 原文预览" : _isDocx ? "DOCX（渲染为 HTML）" : "图片预览";
            var pageVis = _isPdf ? Visibility.Visible : Visibility.Collapsed;
            PrevBtn.Visibility = NextBtn.Visibility = PageIndicator.Visibility = pageVis;
            AddRegionBtn.Visibility = (_isPdf || _isImage) ? Visibility.Visible : Visibility.Collapsed;
            AddSelectionBtn.Visibility = _isDocx ? Visibility.Visible : Visibility.Collapsed;
            TargetBox.Visibility = (_isPdf || _isImage) ? Visibility.Visible : Visibility.Collapsed;
            ZoomBar.Visibility = (_isPdf || _isImage) ? Visibility.Visible : Visibility.Collapsed;
            HintText.Text = _isPdf
                ? "在页面上任意方向拖拽框选题目区域后点「加入错题」；不框选则整页加入。选中的区域会生成缩略图显示在「题目」栏。"
                : _isImage
                    ? "在图片上任意方向拖拽框选题目区域后点「加入错题」；不框选则整图加入。"
                    : "在左侧文档中选中题目文字后点「加入选中文字」（保留为 HTML）。";
            InfoText.Text = $"文件：{_fileName}｜类型：{TypeText.Text}｜每加入一条即为一道错题。";

            if (_isPdf)
            {
                await LoadPdfAsync();
            }
            else if (_isImage)
            {
                await LoadImageAsync();
            }
            else
            {
                await LoadDocxAsync();
            }
            EmptyHint.Visibility = Visibility.Collapsed;
            StatusText.Text = "预览已就绪：先按页/文字加入题目，再加入至少 1 条后点右下角「确定选题」。";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "加载导入预览失败：{Path}", _path);
            EmptyHint.Text = $"加载失败：{ex.Message}";
            EmptyHint.Visibility = Visibility.Visible;
            StatusText.Text = $"加载失败：{ex.Message}";
        }
    }

    // ==================== PDF ====================

    private async Task LoadPdfAsync()
    {
        var file = await StorageFile.GetFileFromPathAsync(_path);
        _pdf = await PdfDocument.LoadFromFileAsync(file);
        _pdfPages = (int)_pdf.PageCount;
        _pageIndex = 1;
        using (var page = _pdf.GetPage(0))
        {
            _pageW = page.Size.Width;
            _pageH = page.Size.Height;
        }
        _scale = FitScale();
        await RenderPdfPageAsync();
    }

    /// <summary>渲染当前 PDF 页（超采样 2x 提升清晰度），并按缩放设置显示尺寸。</summary>
    private async Task RenderPdfPageAsync()
    {
        if (_pdf is null) return;
        using var page = _pdf.GetPage((uint)(_pageIndex - 1));
        var size = page.Size;
        _pageW = size.Width;
        _pageH = size.Height;

        var renderScale = _scale * 2.0;
        const double maxPx = 4096;
        if (_pageW * renderScale > maxPx) renderScale = maxPx / Math.Max(1.0, _pageW);
        if (_pageH * renderScale > maxPx) renderScale = Math.Min(renderScale, maxPx / Math.Max(1.0, _pageH));
        renderScale = Math.Max(renderScale, 0.05);

        var destW = (uint)Math.Max(1, Math.Round(_pageW * renderScale));
        var destH = (uint)Math.Max(1, Math.Round(_pageH * renderScale));

        var options = new PdfPageRenderOptions
        {
            DestinationWidth = destW,
            DestinationHeight = destH
        };
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, options);
        stream.Seek(0);

        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(stream);
        PreviewImage.Source = bmp;

        ApplyDisplaySize();
        PageIndicator.Text = $"{_pageIndex} / {_pdfPages}";
        ZoomText.Text = $"{_scale * 100:0}%";
        PreviewScroller.ChangeView(0, 0, null, disableAnimation: true);
    }

    // ==================== 图片 ====================

    private async Task LoadImageAsync()
    {
        var file = await StorageFile.GetFileFromPathAsync(_path);
        using (var ras = await file.OpenAsync(FileAccessMode.Read))
        {
            var decoder = await BitmapDecoder.CreateAsync(ras);
            _pageW = decoder.PixelWidth;
            _pageH = decoder.PixelHeight;
        }

        var bmp = new BitmapImage();
        using (var stream = await file.OpenReadAsync())
        {
            await bmp.SetSourceAsync(stream);
        }
        PreviewImage.Source = bmp;

        _scale = FitScale();
        ApplyDisplaySize();
        ZoomText.Text = $"{_scale * 100:0}%";
    }

    // ==================== DOCX ====================

    private async Task LoadDocxAsync()
    {
        PreviewScroller.Visibility = Visibility.Collapsed;
        DocxWeb.Visibility = Visibility.Visible;
        WebView2Lifecycle.Register(DocxWeb);
        await DocxWeb.EnsureCoreWebView2Async(await WebShell.GetSharedEnvironmentAsync());
        var html = await _transform.DocxToHtmlAsync(_path);
        DocxWeb.NavigateToString(WrapHtml(html));
    }

    /// <summary>
    /// DOCX 预览包装（仅预览层，不改动 <see cref="ITransformService.DocxToHtmlAsync"/> 的核心解析）：
    ///   • 页面按固定设计宽度（A4 正文宽约 820px）排版，注入脚本按 WebView2 可视宽度整体 zoom 缩放，
    ///     窗口/弹窗尺寸变化时重算 → 页面横向始终完整可见，不会只露出左侧一部分；
    ///   • 标题兜底：转换层对 w:jc=end/right 会输出 text-align:right 或过大的左缩进，
    ///     会把标题推到右侧并裁切；这里把标题的右对齐收敛为左对齐，并把越界的顶层块拉回左边界。
    /// </summary>
    private static string WrapHtml(string body) => """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<style>
  html,body{margin:0;padding:0;background:#ffffff;color:#111418;
    font-family:'Segoe UI','Microsoft YaHei',sans-serif;font-size:15px;line-height:1.85;
    overflow-x:hidden}
  #doc{width:820px;box-sizing:border-box;padding:16px 22px;margin:0 auto;
    overflow-wrap:break-word;word-wrap:break-word}
  img{max-width:100%;height:auto}
  table{border-collapse:collapse;max-width:100%}
  td,th{border:1px solid #99A3AD;padding:4px 6px}
  p{margin:0 0 8px}
  h1,h2,h3,h4,h5,h6{margin:.6em 0 .4em;line-height:1.4;overflow-wrap:break-word}
  ::selection{background:#7fd4ff}
</style>
</head>
<body>
<div id="doc">__BODY__</div>
<script>
(function () {
  var DESIGN = 820;                       // 页面设计宽度（A4 正文宽度）
  var doc = document.getElementById('doc');

  // 标题对齐/越界兜底：DOCX 转换可能带入 text-align:right 或过大的左缩进，
  // 导致标题贴右侧甚至被裁切；这里只做最小纠正，正文的对齐/缩进保持原样。
  function normalize() {
    var heads = doc.querySelectorAll('h1,h2,h3,h4,h5,h6');
    for (var i = 0; i < heads.length; i++) {
      if (heads[i].style.textAlign === 'right') heads[i].style.textAlign = 'left';
    }
    var tops = doc.children;
    for (var j = 0; j < tops.length; j++) {
      var el = tops[j];
      // 顶层块被转换为右对齐时（常见于文档标题），预览统一按左对齐显示，避免贴右被裁切
      if (el.style.textAlign === 'right') el.style.textAlign = 'left';
      // 顶层段落出现异常大的左缩进（>90px）时拉回左边界，避免正文/标题被推出可视区
      if (el.offsetLeft > 90) {
        el.style.marginLeft = '0';
        el.style.paddingLeft = '0';
        el.style.textIndent = '0';
      }
    }
  }

  // 按容器可用宽度整体缩放：页面宽度（820）始终缩放到 WebView2 可视宽度，
  // 因此窗口/弹窗尺寸变化后页面仍能横向完整显示。
  function fit() {
    var vw = document.documentElement.clientWidth || window.innerWidth || DESIGN;
    var z = Math.max(0.3, Math.min(1.6, (vw - 6) / DESIGN));
    doc.style.zoom = z;
  }

  function refresh() { fit(); normalize(); }

  // WebView2 尺寸变化会触发 window.resize；不额外用 ResizeObserver，避免滚动条出现/消失时反复重算
  window.addEventListener('resize', fit);
  refresh();
  document.addEventListener('DOMContentLoaded', refresh);
})();
</script>
</body>
</html>
""".Replace("__BODY__", body);

    // ==================== 缩放 / 显示尺寸 ====================

    /// <summary>按预览区实际可视宽度计算「适应宽度」的缩放比例（跟随窗口/面板宽度变化）。</summary>
    private double FitScale()
    {
        var vw = PreviewScroller.ViewportWidth;
        // 布局尚未完成时 ViewportWidth 为 0，退化为容器实际宽度（窗口缩放后同样依赖 ActualWidth）
        if (vw <= 2) vw = PreviewScroller.ActualWidth;
        if (vw <= 2) vw = 760; // 仍无有效宽度时的兜底（后续 SizeChanged 会按真实宽度重算）
        var s = (vw - 28) / Math.Max(1.0, _pageW);
        return Math.Clamp(s, 0.2, 5.0);
    }

    /// <summary>把当前缩放应用到显示尺寸（图片无需重渲染；PDF 由 RenderPdfPageAsync 调用）。</summary>
    private void ApplyDisplaySize()
    {
        _dispW = Math.Max(1.0, _pageW * _scale);
        _dispH = Math.Max(1.0, _pageH * _scale);
        PreviewImage.Width = _dispW;
        PreviewImage.Height = _dispH;
        PreviewImage.Stretch = Stretch.Fill;
        CropCanvas.Width = _dispW;
        CropCanvas.Height = _dispH;
        CropCanvas.IsHitTestVisible = true;
        ResetCrop();
    }

    private async Task ApplyZoomAsync()
    {
        _initialFitDone = true;
        if (_isPdf)
        {
            await RenderPdfPageAsync();
        }
        else if (_isImage)
        {
            ApplyDisplaySize();
        }
        if (_isPdf || _isImage) ZoomText.Text = $"{_scale * 100:0}%";
    }

    private async void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        _userZoomed = true;
        _scale = Math.Clamp(_scale * 1.2, 0.2, 5.0);
        await ApplyZoomAsync();
    }

    private async void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        _userZoomed = true;
        _scale = Math.Clamp(_scale / 1.2, 0.2, 5.0);
        await ApplyZoomAsync();
    }

    private async void OnFitWidthClick(object sender, RoutedEventArgs e)
    {
        _userZoomed = false;   // 恢复为跟随预览区宽度自动适配
        _scale = FitScale();
        await ApplyZoomAsync();
    }

    private async void OnZoomResetClick(object sender, RoutedEventArgs e)
    {
        _userZoomed = true;
        _scale = 1.0;
        await ApplyZoomAsync();
    }

    /// <summary>Ctrl + 滚轮缩放（普通滚轮仍为滚动）。</summary>
    private async void OnPreviewWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!(_isPdf || _isImage)) return;
        var ctrl = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        var delta = e.GetCurrentPoint(PreviewScroller).Properties.MouseWheelDelta;
        _userZoomed = true;
        _scale = Math.Clamp(_scale * (delta > 0 ? 1.1 : 0.9), 0.2, 5.0);
        e.Handled = true;
        await ApplyZoomAsync();
    }

    /// <summary>
    /// 预览区尺寸变化（含拖拽窗口边框、拖拽分隔条、隐藏/显示右侧面板）时按实际容器宽度重算「适应宽度」：
    /// 窗口刚打开时 ViewportWidth 往往是 0，这里退化为容器的 ActualWidth 兜底；
    /// 只要用户没手动缩放，就每次尺寸变化都重新适配（PDF 重渲染 / 图片重设显示尺寸）。
    /// </summary>
    private async void OnPreviewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!(_isPdf || _isImage)) return;
        var vw = PreviewScroller.ViewportWidth;
        if (vw <= 2) vw = PreviewScroller.ActualWidth;
        if (_pageW <= 0 || vw <= 2) return;
        if (_userZoomed) return;
        var fit = FitScale();
        // 拖拽分隔条会连续触发 SizeChanged：宽度变化小于 8px 时不重渲染，避免卡顿
        if (_initialFitDone && (Math.Abs(vw - _lastFitVw) < 8 || Math.Abs(fit - _scale) < 0.005)) return;
        _initialFitDone = true;
        _lastFitVw = vw;
        _scale = fit;
        await ApplyZoomAsync();
    }

    // ==================== 框选（截图式） ====================

    private void ResetCrop()
    {
        CropRect.Visibility = Visibility.Collapsed;
        Canvas.SetLeft(CropRect, 0);
        Canvas.SetTop(CropRect, 0);
        CropRect.Width = 0;
        CropRect.Height = 0;
        _cropping = false;
    }

    private void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!(_isPdf || _isImage)) return;
        var pt = e.GetCurrentPoint(CropCanvas).Position;
        _cropping = true;
        _cropStart = pt;
        CropRect.Visibility = Visibility.Visible;
        Canvas.SetLeft(CropRect, pt.X);
        Canvas.SetTop(CropRect, pt.Y);
        CropRect.Width = 0;
        CropRect.Height = 0;
        CropCanvas.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnCanvasPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_cropping) return;
        var pt = e.GetCurrentPoint(CropCanvas).Position;
        // 任意方向：始终用较小/较大值定位，因此从任意起点向任意方向拖拽都正确
        var x = Math.Min(pt.X, _cropStart.X);
        var y = Math.Min(pt.Y, _cropStart.Y);
        Canvas.SetLeft(CropRect, x);
        Canvas.SetTop(CropRect, y);
        CropRect.Width = Math.Abs(pt.X - _cropStart.X);
        CropRect.Height = Math.Abs(pt.Y - _cropStart.Y);
        e.Handled = true;
    }

    private void OnCanvasPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_cropping) return;
        _cropping = false;
        CropCanvas.ReleasePointerCapture(e.Pointer);
        if (CropRect.Width < 6 || CropRect.Height < 6) ResetCrop();
    }

    private void OnCanvasPointerCaptureLost(object sender, PointerRoutedEventArgs e) => _cropping = false;

    private bool HasSelection => CropRect.Visibility == Visibility.Visible
                                 && CropRect.Width >= 6 && CropRect.Height >= 6;

    /// <summary>当前选区在「显示坐标」下的位置与宽高。</summary>
    private (double Left, double Top, double Width, double Height) Selection()
        => (Canvas.GetLeft(CropRect), Canvas.GetTop(CropRect), CropRect.Width, CropRect.Height);

    // ==================== 分隔条（调整预览区宽度） ====================

    private void OnSplitterPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _splitDragging = true;
        _splitStartX = e.GetCurrentPoint(RootGrid).Position.X;
        _splitStartWidth = BodyGrid.ColumnDefinitions[2].Width.Value;
        Splitter.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnSplitterPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitDragging) return;
        var x = e.GetCurrentPoint(RootGrid).Position.X;
        var delta = _splitStartX - x; // 向左拖拽 → 预览区变宽（面板变窄）
        var w = Math.Clamp(_splitStartWidth + delta, 200, 560);
        BodyGrid.ColumnDefinitions[2].Width = new GridLength(w);
        e.Handled = true;
    }

    private void OnSplitterPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _splitDragging = false;
        Splitter.ReleasePointerCapture(e.Pointer);
    }

    private void OnSplitterPointerCaptureLost(object sender, PointerRoutedEventArgs e) => _splitDragging = false;

    // ==================== 加入错题 ====================

    private async void OnAddRegionClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isPdf) await AddPdfItemAsync();
            else if (_isImage) await AddImageItemAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "加入错题失败");
            StatusText.Text = $"加入失败：{ex.Message}";
        }
    }

    private async Task AddPdfItemAsync()
    {
        double[]? box = null;
        if (HasSelection)
        {
            var (left, top, w, h) = Selection();
            var x1 = left / _scale;
            var x2 = (left + w) / _scale;
            var y1 = (_dispH - (top + h)) / _scale;
            var y2 = (_dispH - top) / _scale;
            box = new[] { x1, y1, x2, y2 };
        }

        StatusText.Text = "正在生成题目缩略图…";
        var thumb = await RenderPdfThumbAsync(box);

        var q = new WrongQuestion
        {
            Kind = "pdf",
            SourcePath = _path,
            SourcePage = _pageIndex,
            CropBox = box,
            Question = $"PDF《{_fileName}》第 {_pageIndex} 页" + (box is null ? "（整页）" : "（裁剪区域）")
        };
        AssignImageTarget(q, thumb);
        AddItem(q);
        ResetCrop();
    }

    private async Task AddImageItemAsync()
    {
        string? imagePath = _path;
        var cropped = false;
        if (HasSelection)
        {
            var (left, top, w, h) = Selection();
            var sx = _pageW / Math.Max(1.0, _dispW);
            var sy = _pageH / Math.Max(1.0, _dispH);
            var x = (int)Math.Clamp(Math.Round(left * sx), 0, Math.Max(0, _pageW - 1));
            var y = (int)Math.Clamp(Math.Round(top * sy), 0, Math.Max(0, _pageH - 1));
            var cw = (int)Math.Clamp(Math.Round(w * sx), 1, Math.Max(1, (int)_pageW - x));
            var ch = (int)Math.Clamp(Math.Round(h * sy), 1, Math.Max(1, (int)_pageH - y));
            imagePath = await CropImageToPngAsync(_path, (uint)x, (uint)y, (uint)cw, (uint)ch);
            cropped = true;
        }
        var q = new WrongQuestion
        {
            Kind = "image",
            SourcePath = cropped ? imagePath! : _path,
            Question = $"图片《{_fileName}》" + (cropped ? "（裁剪区域）" : "（整图）")
        };
        AssignImageTarget(q, imagePath);
        AddItem(q);
        ResetCrop();
    }

    private async void OnAddSelectionClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DocxWeb.CoreWebView2 is null)
            {
                StatusText.Text = "文档尚未就绪，请稍候再试。";
                return;
            }
            const string js =
                "(function(){var s=window.getSelection();if(!s||s.rangeCount===0)return '';"
                + "var r=s.getRangeAt(0).cloneContents();var d=document.createElement('div');"
                + "d.appendChild(r);return d.innerHTML;})()";
            var raw = await DocxWeb.CoreWebView2.ExecuteScriptAsync(js);
            var html = JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(html))
            {
                StatusText.Text = "请先在文档中选中要加入的题目文字。";
                return;
            }
            var plain = StripTags(html);
            var caption = plain.Length > 40 ? plain[..40] + "…" : plain;
            var q = new WrongQuestion
            {
                Kind = "html",
                SourcePath = _path,
                HtmlContent = html,
                Question = $"DOCX《{_fileName}》选中内容：{caption}"
            };
            AddItem(q);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "加入 DOCX 选中内容失败");
            StatusText.Text = $"加入失败：{ex.Message}";
        }
    }

    /// <summary>根据「加入为」选择，把缩略图路径写入题目或答案图片字段。</summary>
    private void AssignImageTarget(WrongQuestion q, string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        if (TargetBox.SelectedIndex == 1) q.AnswerImagePath = path;
        else q.ThumbnailPath = path;
    }

    private void AddItem(WrongQuestion q)
    {
        _added.Insert(0, new WrongBookImportRow(q));
        AddedCountText.Text = $"已加入 {_added.Count} 条";
        StatusText.Text = $"已加入：{q.Question}";
        UpdateConfirmState();
    }

    /// <summary>同步「确定选题」按钮可用状态与提示（未加入条目时禁用并说明原因）。</summary>
    private void UpdateConfirmState()
    {
        var has = _added.Count > 0;
        ConfirmBtn.IsEnabled = has;
        ConfirmHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>点击「确定选题」：没有任何条目时不允许关闭并提示原因，否则回传 Primary 并关闭窗口。</summary>
    private void TryConfirm()
    {
        if (_added.Count == 0)
        {
            StatusText.Text = "尚未加入题目：请先框选/选中文字并点「加入…」，再加入至少 1 条后才能确定选题。";
            UpdateConfirmState();
            return;
        }
        _result = ContentDialogResult.Primary;
        Close();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e) => TryConfirm();

    /// <summary>取消：直接关闭窗口，调用方从 ShowDialogAsync 得到 None。</summary>
    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>隐藏/显示右侧操作面板：隐藏后预览区占满窗口宽度（PDF/DOCX 随 SizeChanged 重新适配）。</summary>
    private void OnTogglePanelClick(object sender, RoutedEventArgs e)
    {
        _panelHidden = !_panelHidden;
        if (_panelHidden)
        {
            // 记录当前面板宽度（可能已被分隔条拖拽调整），便于原样恢复
            if (BodyGrid.ColumnDefinitions[2].Width.IsAbsolute)
            {
                _panelWidth = Math.Max(200, BodyGrid.ColumnDefinitions[2].Width.Value);
            }
            BodyGrid.ColumnDefinitions[2].Width = new GridLength(0);
            PanelScroll.Visibility = Visibility.Collapsed;
            Splitter.Visibility = Visibility.Collapsed;
            TogglePanelBtn.Content = "显示右侧面板";
        }
        else
        {
            BodyGrid.ColumnDefinitions[2].Width = new GridLength(_panelWidth);
            PanelScroll.Visibility = Visibility.Visible;
            Splitter.Visibility = Visibility.Visible;
            TogglePanelBtn.Content = "隐藏右侧面板";
        }
    }

    /// <summary>列表选中项变化：在状态栏回显，明确「点击条目即选中」。</summary>
    private void OnAddedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AddedList.SelectedItem is not WrongBookImportRow row) return;
        var index = _added.IndexOf(row);
        StatusText.Text = $"已选中第 {index + 1} 条：{row.Display}";
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (AddedList.SelectedItem is WrongBookImportRow row)
        {
            _added.Remove(row);
            AddedCountText.Text = $"已加入 {_added.Count} 条";
            StatusText.Text = "已移除选中条目。";
            UpdateConfirmState();
        }
        else
        {
            StatusText.Text = "请先在列表中选中要移除的条目。";
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _added.Clear();
        AddedCountText.Text = "已加入 0 条";
        StatusText.Text = "已清空本次加入的条目。";
        UpdateConfirmState();
    }

    // ==================== 翻页 ====================

    private async void OnPrevClick(object sender, RoutedEventArgs e)
    {
        if (_pdf is null || _pageIndex <= 1) return;
        _pageIndex--;
        await RenderPdfPageAsync();
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_pdf is null || _pageIndex >= _pdfPages) return;
        _pageIndex++;
        await RenderPdfPageAsync();
    }

    // ==================== 缩略图生成 ====================

    /// <summary>把 PDF 指定区域（PDF 坐标点，左下原点；null=整页）渲染成 PNG 缩略图，返回文件路径。</summary>
    private async Task<string?> RenderPdfThumbAsync(double[]? box)
    {
        if (_pdf is null) return null;
        using var page = _pdf.GetPage((uint)(_pageIndex - 1));
        var size = page.Size;

        var rs = 2.5;
        const double maxPx = 4096;
        if (size.Width * rs > maxPx) rs = maxPx / Math.Max(1.0, size.Width);
        if (size.Height * rs > maxPx) rs = Math.Min(rs, maxPx / Math.Max(1.0, size.Height));
        rs = Math.Max(rs, 0.05);

        var destW = (uint)Math.Max(1, Math.Round(size.Width * rs));
        var destH = (uint)Math.Max(1, Math.Round(size.Height * rs));

        var options = new PdfPageRenderOptions { DestinationWidth = destW, DestinationHeight = destH };
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, options);

        if (box is { Length: 4 })
        {
            // PDF 坐标（左下原点）→ 像素区域（左上原点）
            var px = (uint)Math.Clamp(Math.Round(box[0] * rs), 0, Math.Max(0, (double)destW - 1));
            var py = (uint)Math.Clamp(Math.Round((size.Height - box[3]) * rs), 0, Math.Max(0, (double)destH - 1));
            var pw = (uint)Math.Clamp(Math.Round((box[2] - box[0]) * rs), 1, Math.Max(1.0, destW - px));
            var ph = (uint)Math.Clamp(Math.Round((box[3] - box[1]) * rs), 1, Math.Max(1.0, destH - py));
            return await CropStreamToPngAsync(stream, px, py, pw, ph);
        }
        return await SaveStreamToAssetAsync(stream, "wb");
    }

    /// <summary>按矩形区域裁剪图片文件为 PNG，保存到资源目录并返回路径。</summary>
    private static async Task<string> CropImageToPngAsync(string srcPath, uint x, uint y, uint w, uint h)
    {
        var file = await StorageFile.GetFileFromPathAsync(srcPath);
        using var ras = await file.OpenAsync(FileAccessMode.Read);
        return await CropStreamToPngAsync(ras, x, y, w, h);
    }

    /// <summary>从任意图片流按矩形区域裁剪并编码为 PNG 保存，返回文件路径。</summary>
    private static async Task<string> CropStreamToPngAsync(IRandomAccessStream source, uint x, uint y, uint w, uint h)
    {
        source.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(source);
        var cx = Math.Min(x, decoder.PixelWidth - 1);
        var cy = Math.Min(y, decoder.PixelHeight - 1);
        var cw = Math.Max(1, Math.Min(w, decoder.PixelWidth - cx));
        var ch = Math.Max(1, Math.Min(h, decoder.PixelHeight - cy));

        var transform = new BitmapTransform
        {
            Bounds = new BitmapBounds { X = cx, Y = cy, Width = cw, Height = ch }
        };
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var bytes = pixelData.DetachPixelData();

        using var outStream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, cw, ch, decoder.DpiX, decoder.DpiY, bytes);
        await encoder.FlushAsync();
        return await SaveStreamToAssetAsync(outStream, "wb");
    }

    /// <summary>把 PNG 流写入错题本资源目录，返回文件路径。</summary>
    private static async Task<string> SaveStreamToAssetAsync(IRandomAccessStream stream, string prefix)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI-Tool-Box", "wrongbook-assets");
        Directory.CreateDirectory(dir);
        var outPath = Path.Combine(dir, $"{prefix}-{Guid.NewGuid():N}.png");
        stream.Seek(0);
        await using var fs = File.Create(outPath);
        await stream.AsStreamForRead().CopyToAsync(fs);
        return outPath;
    }

    private static string StripTags(string html)
    {
        var text = Regex.Replace(html ?? string.Empty, "<[^>]+>", string.Empty);
        text = System.Net.WebUtility.HtmlDecode(text);
        return Regex.Replace(text, @"\s+", " ").Trim();
    }
}

/// <summary>导入列表显示行：绑定 <see cref="WrongQuestion.Display"/> 文本与裁剪缩略图。</summary>
public sealed class WrongBookImportRow
{
    /// <summary>源错题条目。</summary>
    public WrongQuestion Question { get; }

    /// <summary>列表显示文本。</summary>
    public string Display { get; }

    /// <summary>缩略图（题目缩略图优先，其次答案图片；无则 null）。</summary>
    public ImageSource? Thumb { get; }

    /// <summary>构造显示行并加载缩略图。</summary>
    public WrongBookImportRow(WrongQuestion question)
    {
        Question = question;
        Display = question.Display;
        Thumb = LoadThumb(question);
    }

    private static ImageSource? LoadThumb(WrongQuestion q)
    {
        var path = !string.IsNullOrEmpty(q.ThumbnailPath) ? q.ThumbnailPath : q.AnswerImagePath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            return new BitmapImage(new Uri(path));
        }
        catch
        {
            return null;
        }
    }
}
