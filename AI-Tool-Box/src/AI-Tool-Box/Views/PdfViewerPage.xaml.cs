using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Serilog;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace AI_Tool_Box.Views;

/// <summary>
/// PDF 查看器（C# 原生实现）：
///   • 查看/翻页/缩放：Windows.Data.Pdf（系统内置渲染，无 JS）
///   • 批注（文字/画笔）：AnnotCanvas 叠加（TextBlock / Polyline），坐标记录为 PDF 坐标
///   • 裁剪：拖拽矩形选区 → 应用后写入 CropBox
///   • 合并 / 导出：纯 C#（PDFsharp，<see cref="AI_Tool_Box.Services.IPdfToolService"/>）本地处理
/// </summary>
public sealed partial class PdfViewerPage : Page
{
    private readonly ILogger _logger;
    private readonly AI_Tool_Box.Services.IPdfToolService _pdfTool;

    private enum Tool { Pan, Text, Pen, Crop }
    private Tool _tool = Tool.Pan;

    private Windows.Data.Pdf.PdfDocument? _doc;
    private int _pageCount;
    private int _pageIndex = 1;
    private double _scale = 1.2;
    private StorageFile? _pdfFile;
    private double _renderW = 1, _renderH = 1;

    // 查看模式：单页（默认，可批注/裁剪）/ 滑动查看（连续滚动浏览全部页，按需渲染）
    private bool _continuous;
    private readonly List<Image> _contImages = new();
    private readonly List<double> _contHeights = new();
    private readonly HashSet<int> _contRendered = new();
    private double _contPageWidth = 1;
    private bool _contBusy;
    private CancellationTokenSource? _contResizeCts;

    // 批注：PDF 坐标（左下原点）
    private sealed class PdfPoint { public double X; public double Y; }
    private sealed class AnnotItem
    {
        public int Page;
        public string Kind = "text";          // text | pen
        public double X, Y;
        public string? Text;
        public List<PdfPoint>? Points;
    }
    private readonly List<AnnotItem> _annots = new();

    // 交互状态
    private bool _drawing;                    // 画笔进行中
    private readonly List<PdfPoint> _penPoints = new();
    private Polyline? _curPolyline;
    private bool _cropping;                   // 裁剪进行中
    private Point _cropStart;

    public PdfViewerPage()
    {
        InitializeComponent();
        _logger = App.Services.GetService(typeof(ILogger)) as ILogger
                  ?? Serilog.Log.Logger;
        _pdfTool = App.Services.GetService(typeof(AI_Tool_Box.Services.IPdfToolService)) as AI_Tool_Box.Services.IPdfToolService
                   ?? new AI_Tool_Box.Services.PdfToolService(_logger);

        // Ctrl + 鼠标滚轮缩放
        ViewScroller.PointerWheelChanged += OnViewPointerWheelChanged;
        // 滑动查看模式：滚动时按需渲染可见页并同步页码
        ViewScroller.ViewChanged += OnViewScrollerViewChanged;
    }

    /// <summary>Ctrl + 滚轮缩放页面（普通滚轮仍为滚动）。</summary>
    private void OnViewPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_doc is null) return;
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        if (_continuous)
        {
            StatusText.Text = "滑动查看模式按窗口宽度自动适配；如需缩放请切回「单页」。";
            return;
        }
        var delta = e.GetCurrentPoint(ViewScroller).Properties.MouseWheelDelta;
        _scale = Math.Clamp(_scale * (delta > 0 ? 1.15 : 0.87), 0.3, 8);
        e.Handled = true;
        StatusText.Text = $"缩放：{_scale:P0}";
        _ = RenderPageAsync();
    }

    // ==================== 打开 / 渲染 ====================

    private async void OnOpenClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".pdf");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            await OpenDocumentAsync(file);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "打开 PDF 失败");
            StatusText.Text = $"打开失败：{ex.Message}";
        }
    }

    private async Task OpenDocumentAsync(StorageFile file)
    {
        try
        {
            StatusText.Text = $"正在打开：{file.Name}…";
            var doc = await LoadPdfWithPasswordAsync(file);
            _doc = doc;
            _pdfFile = file;
            _pageCount = (int)doc.PageCount;
            _pageIndex = 1;
            _annots.Clear();
            // 首次打开即按视口宽度适配，保证页面横向完整可见（之前固定 1.2 倍，窄窗口下右侧被裁）
            _scale = FitWidthScale();
            EmptyHint.Visibility = Visibility.Collapsed;
            await RenderCurrentViewAsync();
            StatusText.Text = $"已打开：{file.Name}（{_pageCount} 页）";
            _logger.Information("PDF 已打开：{Path}（{Pages} 页）", file.Path, _pageCount);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "加载 PDF 失败：{Path}", file.Path);
            StatusText.Text = $"打开失败：{ex.Message}";
        }
    }

    /// <summary>加载 PDF：先尝试无密码；加密文档（需密码）时弹窗输入密码后重载。</summary>
    private async Task<Windows.Data.Pdf.PdfDocument> LoadPdfWithPasswordAsync(StorageFile file)
    {
        try
        {
            return await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
        }
        catch (Exception ex)
        {
            _logger.Information("PDF 加载失败（可能加密）：{Error}", ex.Message);
            var password = await PromptPasswordAsync();
            if (string.IsNullOrEmpty(password))
            {
                throw new InvalidOperationException("未输入密码，无法打开加密的 PDF。");
            }
            StatusText.Text = "正在用密码打开…";
            return await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file, password);
        }
    }

    /// <summary>用 Windows.Data.Pdf 渲染当前页到位图并显示（超采样 2x 提升清晰度）。</summary>
    private async Task RenderPageAsync()
    {
        if (_doc is null) return;
        try
        {
            var page = _doc.GetPage((uint)(_pageIndex - 1));
            var size = page.Size; // PDF 点
            var dispW = Math.Max(1.0, size.Width * _scale);   // 显示逻辑尺寸
            var dispH = Math.Max(1.0, size.Height * _scale);
            var renderScale = _scale * 2.0;                    // 超采样：渲染 2x 分辨率，显示时缩回（更清晰）
            var destW = (uint)Math.Max(1, Math.Round(size.Width * renderScale));
            var destH = (uint)Math.Max(1, Math.Round(size.Height * renderScale));
            _renderW = dispW;
            _renderH = dispH;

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
            PageImage.Source = bmp;
            PageImage.Width = dispW;
            PageImage.Height = dispH;
            PageImage.Stretch = Stretch.Fill;   // 超采样位图缩放到显示尺寸
            AnnotCanvas.Width = dispW;
            AnnotCanvas.Height = dispH;
            AnnotCanvas.IsHitTestVisible = true;

            PageIndicator.Text = $"{_pageIndex} / {_pageCount}";
            CropRect.Visibility = Visibility.Collapsed;
            CropHint.Visibility = Visibility.Collapsed;
            _cropping = false;
            _drawing = false;
            DrawAnnotsForPage();

            // 关键修复：重新渲染后重置滚动位置，避免缩小/翻页后页面内容不完整（右侧被裁切/停留旧偏移）
            await System.Threading.Tasks.Task.Yield();
            ViewScroller.ChangeView(0, 0, null, disableAnimation: true);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "渲染 PDF 页失败：Page={Page}", _pageIndex);
            StatusText.Text = $"渲染失败：{ex.Message}";
        }
    }

    /// <summary>把当前页批注绘制到 AnnotCanvas。</summary>
    private void DrawAnnotsForPage()
    {
        AnnotCanvas.Children.Clear();
        foreach (var a in _annots)
        {
            if (a.Page != _pageIndex) continue;
            if (a.Kind == "text")
            {
                var tb = new TextBlock
                {
                    Text = a.Text ?? "",
                    FontSize = 14,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(235, 230, 30, 30)),
                    FontFamily = new FontFamily("Microsoft YaHei")
                };
                Canvas.SetLeft(tb, a.X * _scale);
                Canvas.SetTop(tb, _renderH - a.Y * _scale);
                AnnotCanvas.Children.Add(tb);
            }
            else if (a.Kind == "pen" && a.Points is { Count: > 1 })
            {
                var pl = new Polyline
                {
                    Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(235, 230, 30, 30)),
                    StrokeThickness = 2
                };
                foreach (var p in a.Points)
                {
                    pl.Points.Add(new Point(p.X * _scale, _renderH - p.Y * _scale));
                }
                AnnotCanvas.Children.Add(pl);
            }
        }
    }

    // ==================== 坐标转换 ====================

    private PdfPoint ToPdf(Point canvasPt)
    {
        return new PdfPoint { X = canvasPt.X / _scale, Y = (_renderH - canvasPt.Y) / _scale };
    }

    // ==================== 翻页 / 缩放 ====================

    private void OnPrevClick(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _pageIndex <= 1) return;
        _pageIndex--;
        if (_continuous)
        {
            ScrollToContinuousPage(_pageIndex);
            PageIndicator.Text = $"{_pageIndex} / {_pageCount}";
            return;
        }
        _ = RenderPageAsync();
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _pageIndex >= _pageCount) return;
        _pageIndex++;
        if (_continuous)
        {
            ScrollToContinuousPage(_pageIndex);
            PageIndicator.Text = $"{_pageIndex} / {_pageCount}";
            return;
        }
        _ = RenderPageAsync();
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        if (_continuous)
        {
            StatusText.Text = "滑动查看模式按窗口宽度自动适配；如需缩放请切回「单页」。";
            return;
        }
        _scale = Math.Min(5, _scale * 1.2);
        if (_doc is not null) _ = RenderPageAsync();
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        if (_continuous)
        {
            StatusText.Text = "滑动查看模式按窗口宽度自动适配；如需缩放请切回「单页」。";
            return;
        }
        _scale = Math.Max(0.3, _scale / 1.2);
        if (_doc is not null) _ = RenderPageAsync();
    }

    private async void OnFitWidthClick(object sender, RoutedEventArgs e)
    {
        if (_doc is null) return;
        if (_continuous)
        {
            await ApplyViewModeAsync();   // 重新按当前视口宽度排布全部页
            return;
        }
        try
        {
            _scale = FitWidthScale();
            await RenderPageAsync();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "适应宽度失败");
        }
    }

    /// <summary>按查看区可视宽度计算「适应宽度」比例（窗口很窄时也能看到整页横向）。</summary>
    private double FitWidthScale()
    {
        if (_doc is null) return 1.2;
        var avail = ViewScroller.ViewportWidth;
        if (avail <= 2) return 1.2;
        using var page = _doc.GetPage((uint)Math.Max(0, _pageIndex - 1));
        return Math.Clamp((avail - 24) / Math.Max(1.0, page.Size.Width), 0.3, 5.0);
    }

    // ==================== 查看模式（单页 / 滑动查看） ====================

    /// <summary>切换「单页」与「滑动查看」；再次点击当前模式时保持选中（ToggleButton 默认会取消勾选）。</summary>
    private async void OnViewModeClick(object sender, RoutedEventArgs e)
    {
        var want = ReferenceEquals(sender, ContinuousModeBtn);
        SingleModeBtn.IsChecked = !want;
        ContinuousModeBtn.IsChecked = want;
        if (_continuous == want) return;
        _continuous = want;
        await ApplyViewModeAsync();
    }

    /// <summary>按当前模式刷新视图。</summary>
    private Task RenderCurrentViewAsync()
        => _continuous ? ApplyViewModeAsync() : RenderPageAsync();

    /// <summary>应用当前查看模式：单页显示（可批注/裁剪）或连续滚动（只读浏览全部页）。</summary>
    private async Task ApplyViewModeAsync()
    {
        if (!_continuous)
        {
            ContinuousPanel.Visibility = Visibility.Collapsed;
            ViewHost.Visibility = Visibility.Visible;
            if (_doc is null) return;
            await RenderPageAsync();
            StatusText.Text = $"单页模式：第 {_pageIndex} / {_pageCount} 页。";
            return;
        }

        CropRect.Visibility = Visibility.Collapsed;
        CropHint.Visibility = Visibility.Collapsed;
        _cropping = false;
        if (_doc is null) return;

        ViewHost.Visibility = Visibility.Collapsed;
        ContinuousPanel.Visibility = Visibility.Visible;
        BuildContinuousLayout();
        ScrollToContinuousPage(_pageIndex);
        await Task.Yield();
        await RenderVisibleContinuousPagesAsync();
        StatusText.Text = $"滑动查看：共 {_pageCount} 页，上下滚动逐页浏览（批注/裁剪请切回「单页」）。";
    }

    /// <summary>按当前视口宽度为每一页建立占位（图片按滚动按需渲染，避免大文档一次性渲染卡死）。</summary>
    private void BuildContinuousLayout()
    {
        ContinuousPanel.Children.Clear();
        _contImages.Clear();
        _contHeights.Clear();
        _contRendered.Clear();
        if (_doc is null) return;

        _contPageWidth = Math.Max(160, ViewScroller.ViewportWidth - 48);
        var stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 120, 140, 160));
        var paper = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));

        for (var i = 0; i < _pageCount; i++)
        {
            using var page = _doc.GetPage((uint)i);
            var size = page.Size;
            var h = Math.Max(1.0, _contPageWidth * size.Height / Math.Max(1.0, size.Width));
            _contHeights.Add(h);

            var img = new Image { Stretch = Stretch.Fill, Width = _contPageWidth, Height = h };
            var holder = new Border
            {
                Child = img,
                Width = _contPageWidth,
                Height = h,
                BorderThickness = new Thickness(1),
                BorderBrush = stroke,
                CornerRadius = new CornerRadius(4),
                Background = paper
            };
            ContinuousPanel.Children.Add(holder);
            _contImages.Add(img);
        }

        // 立即完成测量，保证随后 ChangeView 的滚动目标有效（否则会被当成 0 而停在首页）
        ContinuousPanel.UpdateLayout();
    }

    /// <summary>在连续模式下渲染当前滚动可见（含上下各一屏缓冲）的页面。</summary>
    private async Task RenderVisibleContinuousPagesAsync()
    {
        if (_doc is null || !_continuous || _contBusy || _contImages.Count == 0) return;
        _contBusy = true;
        try
        {
            var top = ViewScroller.VerticalOffset;
            var bottom = top + Math.Max(1.0, ViewScroller.ViewportHeight);
            double y = 0;
            for (var i = 0; i < _contHeights.Count; i++)
            {
                var h = _contHeights[i];
                if (y + h >= top - 300 && y <= bottom + 300 && !_contRendered.Contains(i))
                {
                    await RenderContinuousPageAsync(i);
                }
                y += h + 12;
                if (y > bottom + 300) break;
            }
        }
        finally
        {
            _contBusy = false;
        }
    }

    /// <summary>渲染连续模式下的单页（超采样 2x，上限 1600px 宽）。</summary>
    private async Task RenderContinuousPageAsync(int index)
    {
        if (_doc is null || index < 0 || index >= _contImages.Count) return;
        _contRendered.Add(index);
        try
        {
            using var page = _doc.GetPage((uint)index);
            var size = page.Size;
            var renderW = Math.Min(1600, Math.Max(320, _contPageWidth * 2));
            var options = new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(renderW)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(renderW * size.Height / Math.Max(1.0, size.Width)))
            };
            using var stream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream, options);
            stream.Seek(0);

            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            var img = _contImages[index];
            img.Source = bmp;
            img.Width = _contPageWidth;
            img.Height = _contHeights[index];
        }
        catch (Exception ex)
        {
            _contRendered.Remove(index);
            _logger.Warning(ex, "连续模式渲染 PDF 页失败：Page={Page}", index + 1);
        }
    }

    /// <summary>把连续视图滚动到指定页（从 1 开始）。</summary>
    private void ScrollToContinuousPage(int page)
    {
        if (page < 1 || page > _contHeights.Count) return;
        double y = 0;
        for (var i = 0; i < page - 1; i++) y += _contHeights[i] + 12;
        ViewScroller.ChangeView(null, y, null, disableAnimation: true);
    }

    /// <summary>连续模式下按滚动居中位置回写当前页码。</summary>
    private void UpdatePageIndexFromScroll()
    {
        if (_contHeights.Count == 0) return;
        var center = ViewScroller.VerticalOffset + ViewScroller.ViewportHeight / 2;
        double y = 0;
        for (var i = 0; i < _contHeights.Count; i++)
        {
            if (center <= y + _contHeights[i] + 12)
            {
                var idx = i + 1;
                if (idx != _pageIndex)
                {
                    _pageIndex = idx;
                    PageIndicator.Text = $"{_pageIndex} / {_pageCount}";
                }
                return;
            }
            y += _contHeights[i] + 12;
        }
    }

    private async void OnViewScrollerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_continuous) return;
        UpdatePageIndexFromScroll();
        await RenderVisibleContinuousPagesAsync();
    }

    /// <summary>窗口尺寸变化：连续模式重新按新宽度排布（180ms 防抖，避免拖拽窗口时反复重建）。</summary>
    private async void OnViewScrollerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_continuous || _doc is null) return;
        var cts = new CancellationTokenSource();
        _contResizeCts?.Cancel();
        _contResizeCts = cts;
        try
        {
            await Task.Delay(180, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (!_continuous || _doc is null) return;
        BuildContinuousLayout();
        ScrollToContinuousPage(_pageIndex);
        await Task.Yield();
        await RenderVisibleContinuousPagesAsync();
    }

    // ==================== 工具切换 ====================

    private void OnToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb)
        {
            ToolPanBtn.IsChecked = ReferenceEquals(tb, ToolPanBtn);
            ToolTextBtn.IsChecked = ReferenceEquals(tb, ToolTextBtn);
            ToolPenBtn.IsChecked = ReferenceEquals(tb, ToolPenBtn);
            ToolCropBtn.IsChecked = ReferenceEquals(tb, ToolCropBtn);
        }
        _tool = ReferenceEquals(sender, ToolTextBtn) ? Tool.Text
            : ReferenceEquals(sender, ToolPenBtn) ? Tool.Pen
            : ReferenceEquals(sender, ToolCropBtn) ? Tool.Crop
            : Tool.Pan;
        if (_tool != Tool.Crop)
        {
            CropRect.Visibility = Visibility.Collapsed;
            CropHint.Visibility = Visibility.Collapsed;
            _cropping = false;
        }
    }

    // ==================== 叠加层交互（画笔 / 文字 / 裁剪） ====================

    private async void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_doc is null) return;
        var pt = e.GetCurrentPoint(AnnotCanvas).Position;

        if (_tool == Tool.Pen)
        {
            _drawing = true;
            _penPoints.Clear();
            _penPoints.Add(ToPdf(pt));
            _curPolyline = new Polyline
            {
                Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(235, 230, 30, 30)),
                StrokeThickness = 2
            };
            _curPolyline.Points.Add(pt);
            AnnotCanvas.Children.Add(_curPolyline);
            AnnotCanvas.CapturePointer(e.Pointer);
        }
        else if (_tool == Tool.Crop)
        {
            _cropping = true;
            _cropStart = pt;
            CropRect.Visibility = Visibility.Visible;
            CropHint.Visibility = Visibility.Visible;
            Canvas.SetLeft(CropRect, pt.X);
            Canvas.SetTop(CropRect, pt.Y);
            CropRect.Width = 0;
            CropRect.Height = 0;
            AnnotCanvas.CapturePointer(e.Pointer);
        }
        else if (_tool == Tool.Text)
        {
            var text = await PromptInputAsync("输入批注文字：");
            if (!string.IsNullOrWhiteSpace(text))
            {
                var pdf = ToPdf(pt);
                _annots.Add(new AnnotItem
                {
                    Page = _pageIndex,
                    Kind = "text",
                    X = pdf.X,
                    Y = pdf.Y,
                    Text = text.Trim()
                });
                DrawAnnotsForPage();
            }
        }
    }

    private void OnCanvasPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_doc is null) return;
        var pt = e.GetCurrentPoint(AnnotCanvas).Position;

        if (_tool == Tool.Pen && _drawing && _curPolyline is not null)
        {
            _penPoints.Add(ToPdf(pt));
            _curPolyline.Points.Add(pt);
        }
        else if (_tool == Tool.Crop && _cropping)
        {
            var x = Math.Min(pt.X, _cropStart.X);
            var y = Math.Min(pt.Y, _cropStart.Y);
            Canvas.SetLeft(CropRect, x);
            Canvas.SetTop(CropRect, y);
            CropRect.Width = Math.Abs(pt.X - _cropStart.X);
            CropRect.Height = Math.Abs(pt.Y - _cropStart.Y);
        }
    }

    private void OnCanvasPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_tool == Tool.Pen && _drawing)
        {
            _drawing = false;
            if (_penPoints.Count >= 2)
            {
                _annots.Add(new AnnotItem { Page = _pageIndex, Kind = "pen", Points = new List<PdfPoint>(_penPoints) });
            }
            _penPoints.Clear();
            _curPolyline = null;
        }
        else if (_tool == Tool.Crop && _cropping)
        {
            _cropping = false;
            // 过小的选区视为取消
            if (CropRect.Width < 8 || CropRect.Height < 8)
            {
                CropRect.Visibility = Visibility.Collapsed;
                CropHint.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnCanvasPointerExited(object sender, PointerRoutedEventArgs e)
    {
        // 画笔拖出画布时结束当前笔画（避免无限绘制）
        if (_tool == Tool.Pen && _drawing)
        {
            _drawing = false;
            if (_penPoints.Count >= 2)
            {
                _annots.Add(new AnnotItem { Page = _pageIndex, Kind = "pen", Points = new List<PdfPoint>(_penPoints) });
            }
            _penPoints.Clear();
            _curPolyline = null;
        }
    }

    private void OnClearAnnotsClick(object sender, RoutedEventArgs e)
    {
        var clearAll = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (clearAll) _annots.Clear();
        else _annots.RemoveAll(a => a.Page == _pageIndex);
        DrawAnnotsForPage();
        StatusText.Text = clearAll ? "已清除全部批注" : "已清除当前页批注";
    }

    // ==================== 导出 / 裁剪 / 合并 ====================

    private async void OnExportClick(object sender, RoutedEventArgs e) => await ExportAnnotatedAsync();

    private async void OnApplyCropClick(object sender, RoutedEventArgs e) => await ExportAnnotatedAsync(applyCrop: true);

    /// <summary>收集批注（+可选裁剪）→ 纯 C#（PDFsharp）烘焙导出 → 保存。</summary>
    private async Task ExportAnnotatedAsync(bool applyCrop = false)
    {
        if (_doc is null || _pdfFile is null)
        {
            StatusText.Text = "请先打开 PDF 文档。";
            return;
        }
        try
        {
            var annots = new List<AI_Tool_Box.Services.PdfAnnotation>();
            foreach (var a in _annots)
            {
                if (a.Kind == "text")
                {
                    annots.Add(new AI_Tool_Box.Services.PdfAnnotation(a.Page, "text", a.X, a.Y, a.Text, null));
                }
                else if (a.Kind == "pen" && a.Points is { Count: > 1 })
                {
                    annots.Add(new AI_Tool_Box.Services.PdfAnnotation(a.Page, "pen", a.X, a.Y, null,
                        a.Points.Select(p => new AI_Tool_Box.Services.PdfPoint(p.X, p.Y)).ToList()));
                }
            }

            AI_Tool_Box.Services.PdfCropRect? crop = null;
            if (applyCrop && CropRect.Visibility == Visibility.Visible)
            {
                var x1 = Canvas.GetLeft(CropRect) / _scale;
                var y1 = (_renderH - (Canvas.GetTop(CropRect) + CropRect.Height)) / _scale;
                var x2 = (Canvas.GetLeft(CropRect) + CropRect.Width) / _scale;
                var y2 = (_renderH - Canvas.GetTop(CropRect)) / _scale;
                crop = new AI_Tool_Box.Services.PdfCropRect(_pageIndex, x1, y1, x2, y2);
            }

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = _pdfFile.Name
            };
            picker.FileTypeChoices.Add("PDF 文档", new List<string> { ".pdf" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                StatusText.Text = "已取消保存。";
                return;
            }

            StatusText.Text = "正在导出…";
            var srcPath = _pdfFile.Path;
            var outPath = file.Path;
            await Task.Run(() => _pdfTool.ExportAnnotated(srcPath, annots, crop, outPath));
            StatusText.Text = $"已保存：{outPath}";
            _logger.Information("PDF 已保存：{Path}", outPath);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "导出 PDF 失败");
            StatusText.Text = $"导出失败：{ex.Message}";
        }
    }

    private async void OnMergeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".pdf");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count < 2)
            {
                StatusText.Text = "合并需要至少选择 2 个 PDF 文件。";
                return;
            }

            var save = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "merged.pdf"
            };
            save.FileTypeChoices.Add("PDF 文档", new List<string> { ".pdf" });
            WinRT.Interop.InitializeWithWindow.Initialize(save, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var outFile = await save.PickSaveFileAsync();
            if (outFile is null)
            {
                StatusText.Text = "已取消保存。";
                return;
            }

            var paths = files.Select(f => f.Path).ToList();
            var outPath = outFile.Path;
            StatusText.Text = $"正在合并 {files.Count} 个 PDF…";
            await Task.Run(() => _pdfTool.Merge(paths, outPath));
            StatusText.Text = $"已保存：{outPath}";
            _logger.Information("PDF 已合并：{Path}", outPath);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "合并 PDF 失败");
            StatusText.Text = $"合并失败：{ex.Message}";
        }
    }

    // ==================== 简易输入框 ====================

    private static async Task<string?> PromptInputAsync(string title)
    {
        // 使用本页 XamlRoot 承载对话框
        if (App.MainWindow is not MainWindow mw || mw.Content is not FrameworkElement root)
        {
            return null;
        }
        var box = new TextBox { PlaceholderText = "输入文字…", Width = 300 };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            XamlRoot = root.XamlRoot
        };
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary ? box.Text : null;
    }

    /// <summary>弹出密码输入框（加密 PDF）。</summary>
    private static async Task<string?> PromptPasswordAsync()
    {
        if (App.MainWindow is not MainWindow mw || mw.Content is not FrameworkElement root)
        {
            return null;
        }
        var box = new PasswordBox { PlaceholderText = "输入 PDF 密码…", Width = 300 };
        var dialog = new ContentDialog
        {
            Title = "该 PDF 受密码保护",
            Content = box,
            PrimaryButtonText = "打开",
            CloseButtonText = "取消",
            XamlRoot = root.XamlRoot
        };
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary ? box.Password : null;
    }
}
