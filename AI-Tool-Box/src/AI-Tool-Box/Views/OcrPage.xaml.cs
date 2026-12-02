using AI_Tool_Box.Services;
using AI_Tool_Box.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Serilog;
using System.Text.Json;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace AI_Tool_Box.Views;

/// <summary>本地 OCR 页：图片 / PDF 选择 → 语言选择 → 识别 → 复制 / 注入网页焦点输入框。</summary>
public sealed partial class OcrPage : Page
{
    private readonly ILogger _logger;
    private readonly OcrViewModel _viewModel;

    /// <summary>暴露 ViewModel 供 XAML x:Bind 绑定。</summary>
    public OcrViewModel ViewModel => _viewModel;

    /// <summary>初始化 OcrPage，注入 ViewModel。</summary>
    public OcrPage()
    {
        InitializeComponent();

        _logger = App.Services.GetService(typeof(ILogger)) as ILogger
                  ?? Serilog.Log.Logger;

        _viewModel = App.Services.GetRequiredService<OcrViewModel>();
        DataContext = _viewModel;

        _logger.Information("OcrPage 已加载");

        // Ctrl + 鼠标滚轮缩放 PDF 预览页（普通滚轮仍为滚动）
        PdfScroller.PointerWheelChanged += OnPdfScrollerPointerWheelChanged;
        // 首次显示 PDF 时窗口可能尚未完成布局，等尺寸就绪后再做一次“适应宽度”
        PdfScroller.SizeChanged += OnPdfScrollerSizeChanged;

        // 悬浮球：拖拽移动 + 点击展开菜单；位置持久化到 %LOCALAPPDATA%\AI-Tool-Box\ocr_fab_pos.json
        // Button 自身会处理指针事件，这里用 handledEventsToo 确保拖拽逻辑总被调用
        OcrFab.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnFabPointerPressed), handledEventsToo: true);
        OcrFab.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnFabPointerMoved), handledEventsToo: true);
        OcrFab.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnFabPointerReleased), handledEventsToo: true);
        OcrFab.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnFabPointerCaptureLost), handledEventsToo: true);
        OcrFab.Click += OnFabClick;
        RootGrid.SizeChanged += OnRootGridSizeChanged;
        FabMenuPanel.SizeChanged += OnFabMenuSizeChanged;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    // ==================== 悬浮球（FAB）：拖拽 / 位置持久化 / 功能菜单 ====================

    private const double FabSize = 52;
    private const double FabEdgeMargin = 24;
    private const double FabMinEdge = 8;
    private const double FabDragThreshold = 4;
    private const double MenuGap = 12;

    private static readonly string FabPositionPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AI-Tool-Box", "ocr_fab_pos.json");

    private bool _fabPointerCaptured;
    private bool _fabMoved;
    private bool _fabPositionInitialized;
    private bool _fabMenuOpen;
    private bool _updatingMenuLayout;
    private uint _fabPointerId;
    private Point _fabPressPoint;
    private double _fabStartLeft;
    private double _fabStartTop;

    private void OnPageLoaded(object sender, RoutedEventArgs e) => EnsureFabPosition();

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (_fabPositionInitialized) SaveFabPosition();
        CloseFabMenu();
    }

    /// <summary>首次布局就绪后恢复上次位置，否则放到右下角（距边 24）。</summary>
    private void EnsureFabPosition()
    {
        if (_fabPositionInitialized || RootGrid.ActualWidth <= 0 || RootGrid.ActualHeight <= 0) return;
        _fabPositionInitialized = true;

        if (TryLoadFabPosition(out var left, out var top))
        {
            SetFabPosition(left, top);
        }
        else
        {
            SetFabPosition(
                RootGrid.ActualWidth - FabSize - FabEdgeMargin,
                RootGrid.ActualHeight - FabSize - FabEdgeMargin);
        }

        OcrFab.Opacity = 1;
    }

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        EnsureFabPosition();
        if (!_fabPositionInitialized) return;

        var left = Canvas.GetLeft(OcrFab);
        var top = Canvas.GetTop(OcrFab);
        if (!double.IsNaN(left) && !double.IsNaN(top)) SetFabPosition(left, top);
        if (_fabMenuOpen) UpdateFabMenuLayout();
    }

    /// <summary>把悬浮球放到指定位置并限制在窗口可视区内。</summary>
    private void SetFabPosition(double left, double top)
    {
        var maxLeft = Math.Max(FabMinEdge, RootGrid.ActualWidth - FabSize - FabMinEdge);
        var maxTop = Math.Max(FabMinEdge, RootGrid.ActualHeight - FabSize - FabMinEdge);
        Canvas.SetLeft(OcrFab, Math.Clamp(left, FabMinEdge, maxLeft));
        Canvas.SetTop(OcrFab, Math.Clamp(top, FabMinEdge, maxTop));
    }

    private void OnFabPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(OcrFab).Properties.IsLeftButtonPressed) return;

        _fabPointerCaptured = true;
        _fabMoved = false;
        _fabPointerId = e.Pointer.PointerId;
        _fabPressPoint = e.GetCurrentPoint(RootGrid).Position;
        _fabStartLeft = Canvas.GetLeft(OcrFab);
        _fabStartTop = Canvas.GetTop(OcrFab);
        if (double.IsNaN(_fabStartLeft)) _fabStartLeft = 0;
        if (double.IsNaN(_fabStartTop)) _fabStartTop = 0;
        OcrFab.CapturePointer(e.Pointer);
    }

    private void OnFabPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_fabPointerCaptured || e.Pointer.PointerId != _fabPointerId) return;

        var position = e.GetCurrentPoint(RootGrid).Position;
        var dx = position.X - _fabPressPoint.X;
        var dy = position.Y - _fabPressPoint.Y;
        if (!_fabMoved && (Math.Abs(dx) > FabDragThreshold || Math.Abs(dy) > FabDragThreshold))
        {
            _fabMoved = true;
        }

        if (!_fabMoved) return;

        SetFabPosition(_fabStartLeft + dx, _fabStartTop + dy);
        e.Handled = true;
    }

    private void OnFabPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_fabPointerCaptured || e.Pointer.PointerId != _fabPointerId) return;

        _fabPointerCaptured = false;
        OcrFab.ReleasePointerCapture(e.Pointer);

        if (_fabMoved)
        {
            SaveFabPosition();
            if (_fabMenuOpen) UpdateFabMenuLayout();
        }
    }

    private void OnFabPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _fabPointerCaptured = false;
    }

    /// <summary>点击（非拖动）展开/收起菜单；拖动结束后的 Click 直接忽略。</summary>
    private void OnFabClick(object sender, RoutedEventArgs e)
    {
        if (_fabMoved)
        {
            _fabMoved = false;
            return;
        }

        if (_fabMenuOpen) CloseFabMenu();
        else OpenFabMenu();
    }

    private void OpenFabMenu()
    {
        _fabMenuOpen = true;
        FabMenuPanel.Visibility = Visibility.Visible;
        OcrFabRotation.Angle = 45; // 加号旋转成关闭态，提示当前已展开
        UpdateFabMenuLayout();
        // 完成一次布局后再聚焦菜单首个动作，键盘用户可直接 Tab 在菜单内移动
        FabMenuPanel.UpdateLayout();
        PickImageButton.Focus(FocusState.Keyboard);
    }

    private void CloseFabMenu()
    {
        if (!_fabMenuOpen) return;
        _fabMenuOpen = false;
        FabMenuPanel.Visibility = Visibility.Collapsed;
        OcrFabRotation.Angle = 0;
        OcrFab.Focus(FocusState.Programmatic);
    }

    private void OnCloseMenuClick(object sender, RoutedEventArgs e) => CloseFabMenu();

    /// <summary>Esc 关闭菜单（ComboBox 下拉打开时第一次 Esc 先关闭下拉，符合同类交互习惯）。</summary>
    private void OnMenuKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || !_fabMenuOpen) return;
        e.Handled = true;
        CloseFabMenu();
    }

    /// <summary>菜单内容高度变化（如展开设置）后重新贴合悬浮球，避免超出窗口可视区。</summary>
    private void OnFabMenuSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_fabMenuOpen || _updatingMenuLayout) return;
        // 延后到本次布局结束再校正，避免在布局回调内重复 Measure
        DispatcherQueue.TryEnqueue(UpdateFabMenuLayout);
    }

    /// <summary>菜单贴近悬浮球展开，并整体限制在窗口可视区内（窗口过窄/过矮时自动滚动）。</summary>
    private void UpdateFabMenuLayout()
    {
        if (_updatingMenuLayout) return;
        _updatingMenuLayout = true;
        try
        {
            var viewportWidth = RootGrid.ActualWidth;
            var viewportHeight = RootGrid.ActualHeight;
            if (viewportWidth <= 0 || viewportHeight <= 0) return;

            // 菜单始终限制在窗口可视区内：窗口越小，菜单越窄/越矮，内容通过内部 ScrollViewer 滚动查看
            const double edge = 12;
            var availableWidth = Math.Max(1, viewportWidth - edge * 2);
            var availableHeight = Math.Max(1, viewportHeight - edge * 2);
            FabMenuPanel.MaxWidth = availableWidth;
            FabMenuPanel.MaxHeight = availableHeight;
            FabMenuPanel.Width = Math.Min(400, availableWidth);

            FabMenuPanel.Measure(new Size(availableWidth, availableHeight));
            var menuWidth = FabMenuPanel.DesiredSize.Width > 0 ? FabMenuPanel.DesiredSize.Width : FabMenuPanel.Width;
            var menuHeight = FabMenuPanel.DesiredSize.Height > 0
                ? FabMenuPanel.DesiredSize.Height
                : Math.Min(480, availableHeight);

            var fabLeft = Canvas.GetLeft(OcrFab);
            var fabTop = Canvas.GetTop(OcrFab);
            if (double.IsNaN(fabLeft)) fabLeft = viewportWidth - FabSize - FabEdgeMargin;
            if (double.IsNaN(fabTop)) fabTop = viewportHeight - FabSize - FabEdgeMargin;

            // 悬浮球在右半屏 → 菜单放左侧，反之放右侧；竖直方向让菜单底边与悬浮球底边对齐
            var left = fabLeft + FabSize / 2 > viewportWidth / 2
                ? fabLeft - menuWidth - MenuGap
                : fabLeft + FabSize + MenuGap;
            left = Math.Clamp(left, edge, Math.Max(edge, viewportWidth - menuWidth - edge));

            var top = Math.Clamp(
                fabTop + FabSize - menuHeight,
                edge,
                Math.Max(edge, viewportHeight - menuHeight - edge));

            Canvas.SetLeft(FabMenuPanel, left);
            Canvas.SetTop(FabMenuPanel, top);
        }
        finally
        {
            _updatingMenuLayout = false;
        }
    }

    private sealed class FabPositionState
    {
        public double Left { get; set; }
        public double Top { get; set; }
    }

    private static bool TryLoadFabPosition(out double left, out double top)
    {
        left = 0;
        top = 0;
        try
        {
            if (!File.Exists(FabPositionPath)) return false;
            var state = JsonSerializer.Deserialize<FabPositionState>(File.ReadAllText(FabPositionPath));
            if (state is null || double.IsNaN(state.Left) || double.IsNaN(state.Top)) return false;
            left = state.Left;
            top = state.Top;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SaveFabPosition()
    {
        try
        {
            var dir = Path.GetDirectoryName(FabPositionPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var state = new FabPositionState
            {
                Left = Canvas.GetLeft(OcrFab),
                Top = Canvas.GetTop(OcrFab),
            };
            File.WriteAllText(FabPositionPath, JsonSerializer.Serialize(state));
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "保存 OCR 悬浮球位置失败");
        }
    }

    // ==================== PDF 多页预览（Windows.Data.Pdf 渲染，镜像 PdfViewerPage） ====================

    private Windows.Data.Pdf.PdfDocument? _pdfDoc;
    private int _pdfPageCount;
    private int _pdfPageIndex = 1;
    private double _pdfScale = 1.0;
    private bool _pdfNeedFit;

    /// <summary>打开文件选择器选择图片。</summary>
    private async void OnPickImageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.Thumbnail,
                SuggestedStartLocation = PickerLocationId.PicturesLibrary
            };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".gif");
            picker.FileTypeFilter.Add(".tif");
            picker.FileTypeFilter.Add(".tiff");
            picker.FileTypeFilter.Add(".webp");

            // WinUI 3: FileOpenPicker 需要绑定到当前窗口句柄
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                ResetPdfPreview();
                await _viewModel.SetSourceFileAsync(file);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "选择图片失败");
            _viewModel.Status = $"选择图片失败：{ex.Message}";
        }
    }

    /// <summary>选择 PDF 并立即调用 LiteParse2.0 提取文字。</summary>
    private async void OnRecognizePdfClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".pdf");

            // WinUI 3: FileOpenPicker 需要绑定到当前窗口句柄
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            await _viewModel.SetSourceFileAsync(file);
            // 先渲染 PDF 预览（多页可翻页查看），再执行整份 PDF 的文字提取
            await LoadPdfPreviewAsync(file);
            if (_viewModel.RecognizeCommand.CanExecute(null))
            {
                _viewModel.RecognizeCommand.Execute(null);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "选择 PDF 失败");
            _viewModel.Status = $"选择 PDF 失败：{ex.Message}";
        }
    }

    /// <summary>加载 PDF 并渲染首页预览（按窗口宽度自适应）。</summary>
    private async Task LoadPdfPreviewAsync(StorageFile file)
    {
        try
        {
            _pdfDoc = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
            _pdfPageCount = (int)_pdfDoc.PageCount;
            _pdfPageIndex = 1;
            _pdfScale = 1.0;
            _pdfNeedFit = true;
            await RenderPdfPageAsync(fitWidth: true);
            _viewModel.Status = $"PDF 已加载（共 {_pdfPageCount} 页）：可翻页 / 缩放预览，点击「开始识别」提取全文，或「识别当前页」逐页识别。";
            _logger.Information("OCR PDF 预览已加载：{Path}（{Pages} 页）", file.Path, _pdfPageCount);
        }
        catch (Exception ex)
        {
            _pdfDoc = null;
            _logger.Error(ex, "加载 PDF 预览失败：{Path}", file.Path);
            _viewModel.Status = $"PDF 预览加载失败：{ex.Message}";
        }
    }

    /// <summary>清理 PDF 预览状态（切换到图片时调用）。</summary>
    private void ResetPdfPreview()
    {
        _pdfDoc = null;
        _pdfPageCount = 0;
        _pdfPageIndex = 1;
        _pdfNeedFit = false;
        PdfPageImage.Source = null;
        PdfPageIndicator.Text = "– / –";
    }

    /// <summary>渲染当前页到位图（2× 超采样提升清晰度）并显示；fitWidth=true 时按窗口宽度自适应。</summary>
    private async Task RenderPdfPageAsync(bool fitWidth = false)
    {
        if (_pdfDoc is null) return;
        try
        {
            var page = _pdfDoc.GetPage((uint)(_pdfPageIndex - 1));
            var size = page.Size;

            if (fitWidth)
            {
                var viewport = PdfScroller.ViewportWidth > 0 ? PdfScroller.ViewportWidth : PdfScroller.ActualWidth;
                if (viewport > 0)
                {
                    _pdfScale = Math.Max(0.2, (viewport - 24) / Math.Max(1.0, size.Width));
                    _pdfNeedFit = false;
                }
            }
            _pdfScale = Math.Clamp(_pdfScale, 0.2, 6);

            var dispW = Math.Max(1.0, size.Width * _pdfScale);
            var dispH = Math.Max(1.0, size.Height * _pdfScale);
            var renderScale = _pdfScale * 2.0;

            var options = new Windows.Data.Pdf.PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(size.Width * renderScale)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(size.Height * renderScale)),
            };
            using var stream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream, options);
            stream.Seek(0);

            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            PdfPageImage.Source = bmp;
            PdfPageImage.Width = dispW;
            PdfPageImage.Height = dispH;
            PdfPageImage.Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill;

            PdfPageIndicator.Text = $"{_pdfPageIndex} / {_pdfPageCount}";

            if (fitWidth)
            {
                await Task.Yield();
                PdfScroller.ChangeView(0, 0, null, disableAnimation: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "渲染 PDF 预览页失败：Page={Page}", _pdfPageIndex);
            _viewModel.Status = $"PDF 预览渲染失败：{ex.Message}";
        }
    }

    private void OnPdfPrevClick(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc is null || _pdfPageIndex <= 1) return;
        _pdfPageIndex--;
        _ = RenderPdfPageAsync();
    }

    private void OnPdfNextClick(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc is null || _pdfPageIndex >= _pdfPageCount) return;
        _pdfPageIndex++;
        _ = RenderPdfPageAsync();
    }

    private void OnPdfZoomInClick(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc is null) return;
        _pdfScale = Math.Min(6, _pdfScale * 1.2);
        _ = RenderPdfPageAsync();
    }

    private void OnPdfZoomOutClick(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc is null) return;
        _pdfScale = Math.Max(0.2, _pdfScale / 1.2);
        _ = RenderPdfPageAsync();
    }

    private async void OnPdfFitWidthClick(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc is null) return;
        await RenderPdfPageAsync(fitWidth: true);
    }

    /// <summary>PDF 预览区尺寸就绪后，补做一次“适应宽度”（首次显示时窗口布局可能尚未完成）。</summary>
    private void OnPdfScrollerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_pdfNeedFit || _pdfDoc is null || PdfScroller.ViewportWidth <= 0) return;
        _ = RenderPdfPageAsync(fitWidth: true);
    }

    /// <summary>Ctrl + 鼠标滚轮缩放 PDF 预览页（普通滚轮仍为滚动）。</summary>
    private void OnPdfScrollerPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_pdfDoc is null) return;
        var ctrl = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        var delta = e.GetCurrentPoint(PdfScroller).Properties.MouseWheelDelta;
        _pdfScale = Math.Clamp(_pdfScale * (delta > 0 ? 1.15 : 0.87), 0.2, 6);
        e.Handled = true;
        _ = RenderPdfPageAsync();
    }

    /// <summary>把当前预览页渲染为临时图片文件，再交给既有 OCR 管线逐页识别。</summary>
    private async void OnRecognizeCurrentPageClick(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc is null)
        {
            _viewModel.Status = "请先选择 PDF 文件。";
            return;
        }

        StorageFile? temp = null;
        try
        {
            var page = _pdfDoc.GetPage((uint)(_pdfPageIndex - 1));
            var size = page.Size;
            var options = new Windows.Data.Pdf.PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(size.Width * 2)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(size.Height * 2)),
            };

            var tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
            var folder = await StorageFolder.GetFolderFromPathAsync(tempDir);
            temp = await folder.CreateFileAsync($"atb_ocrpdf_{Guid.NewGuid():N}.png", CreationCollisionOption.ReplaceExisting);
            using (var stream = await temp.OpenAsync(FileAccessMode.ReadWrite))
            {
                await page.RenderToStreamAsync(stream, options);
            }

            await _viewModel.RecognizePageImageAsync(temp.Path, _pdfPageIndex, _pdfPageCount);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "识别 PDF 当前页失败：Page={Page}", _pdfPageIndex);
            _viewModel.Status = $"识别当前页失败：{ex.Message}";
        }
        finally
        {
            if (temp is not null)
            {
                try { await temp.DeleteAsync(); }
                catch
                {
                    // 临时文件删除失败：忽略（下次启动可清理）
                }
            }
        }
    }
}
