using AI_Tool_Box.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Graphics;

namespace AI_Tool_Box.Views;

/// <summary>
/// 桌面悬浮球桌宠：64×64 圆角窗口，复用开机界面的苯环绘制动画与 SplashScreen.png Logo，
/// 两者反复淡入淡出切换；可拖动，点击打开主界面或设置中指定的功能页。
/// </summary>
public sealed partial class DesktopPetWindow : Window
{
    private const int PetSizeDip = 64;
    private const double DragThreshold = 4;

    private readonly IAppSettingsService _settings;
    private readonly Action<string?> _openAction;
    private readonly DispatcherQueueTimer _animTimer;
    private readonly DateTime _animStart = DateTime.UtcNow;
    private readonly string _posPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AI-Tool-Box", "pet_pos.json");

    private bool _ringStarted;
    private bool _dragging;
    private bool _moved;
    private uint _pointerId;
    private PointInt32 _startWindowPos;
    private POINT _startCursor;
    // 窗口内“可见桌宠”区域的偏移与边长（物理像素），用于位置记忆与边界约束。
    private int _petOffsetX;
    private int _petOffsetY;
    private int _petSize = PetSizeDip;
    private double _lastRasterScale = -1;

    public DesktopPetWindow(IAppSettingsService settings, Action<string?> openAction)
    {
        InitializeComponent();
        _settings = settings;
        _openAction = openAction;

        Title = "AI-Tool-Box 桌宠";
        ExtendsContentIntoTitleBar = true;
        try { AppWindow.IsShownInSwitchers = false; } catch { }

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        LoadLogo();
        Root.Loaded += (_, _) =>
        {
            ApplySizeAndPosition();
            // 仅响应缩放比例变化（跨显示器 / 改缩放）；XamlRoot.Changed 也可能由尺寸变化触发，
            // 若不判断会导致“缩小→被系统放宽→再缩小”的循环。
            if (Root.XamlRoot is not null)
            {
                _lastRasterScale = Root.XamlRoot.RasterizationScale;
                Root.XamlRoot.Changed += (_, _) =>
                {
                    var raster = Root.XamlRoot?.RasterizationScale ?? _lastRasterScale;
                    if (Math.Abs(raster - _lastRasterScale) < 0.01) return;
                    _lastRasterScale = raster;
                    ApplySizeAndPosition();
                };
            }
        };

        _animTimer = DispatcherQueue.CreateTimer();
        _animTimer.Interval = TimeSpan.FromMilliseconds(33);
        _animTimer.IsRepeating = true;
        _animTimer.Tick += (_, _) => UpdateAnimation();
        _animTimer.Start();
        Closed += (_, _) => _animTimer.Stop();
        UpdateAnimation();
    }

    /// <summary>加载与开机界面相同的 Assets/SplashScreen.png。</summary>
    private void LoadLogo()
    {
        try
        {
            var splashPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "SplashScreen.png");
            if (System.IO.File.Exists(splashPath))
            {
                LogoImage.Source = new BitmapImage(new Uri(splashPath));
            }
        }
        catch
        {
            // Logo 加载失败时保留空白，不影响桌宠交互。
        }
    }

    private void ApplySizeAndPosition()
    {
        try
        {
            // 以 Win32 DPI 为准（XamlRoot.RasterizationScale 在窗口刚创建/未显示时可能仍是 1.0）。
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var dpi = GetDpiForWindow(hwnd);
            var scale = dpi > 0 ? dpi / 96.0 : (Root.XamlRoot?.RasterizationScale ?? 1.0);
            var target = Math.Max(32, (int)Math.Round(PetSizeDip * scale));

            // Win10/WinUI3 对带标题栏的窗口有系统最小宽度（约 136 DIP，150% 下 202px），
            // 直接把窗口缩到 64 会被系统放宽，导致客户区比内容还小、桌宠被裁掉。
            // 做法：窗口保持系统允许的最小尺寸，把窗口区域裁剪成窗口内部居中的 64×64 圆角矩形。
            AppWindow.Resize(new SizeInt32(target, target));
            var size = AppWindow.Size;
            var client = AppWindow.ClientSize;
            var needW = target + Math.Max(0, size.Width - client.Width);
            var needH = target + Math.Max(0, size.Height - client.Height);
            if (size.Width < needW || size.Height < needH)
            {
                AppWindow.Resize(new SizeInt32(Math.Max(size.Width, needW), Math.Max(size.Height, needH)));
                size = AppWindow.Size;
                client = AppWindow.ClientSize;
            }

            var offX = Math.Max(0, (size.Width - client.Width) / 2);
            var offY = Math.Max(0, (size.Height - client.Height) / 2);
            var regionLeft = offX + Math.Max(0, (client.Width - target) / 2);
            var regionTop = offY + Math.Max(0, (client.Height - target) / 2);
            _petOffsetX = regionLeft;
            _petOffsetY = regionTop;
            _petSize = target;

            // Win10 不支持 DWM 圆角：用窗口区域裁出圆角方形（同时影响点击热区）。
            try
            {
                var radius = (int)Math.Round(14 * scale);
                var region = CreateRoundRectRgn(regionLeft, regionTop,
                    regionLeft + target, regionTop + target, radius, radius);
                if (region != IntPtr.Zero) SetWindowRgn(hwnd, region, true);
            }
            catch
            {
                // 圆角区域设置失败时保留直角窗口。
            }

            if (TryLoadPosition(out var savedLeft, out var savedTop))
            {
                // 记忆的是“可见桌宠”的左上角，换算成窗口左上角后夹回当前工作区。
                var posX = savedLeft - regionLeft;
                var posY = savedTop - regionTop;
                var savedArea = DisplayArea.GetFromPoint(new PointInt32(savedLeft, savedTop), DisplayAreaFallback.Primary);
                var savedWork = savedArea.WorkArea;
                var minX = savedWork.X - regionLeft;
                var maxX = savedWork.X + savedWork.Width - target - regionLeft;
                var minY = savedWork.Y - regionTop;
                var maxY = savedWork.Y + savedWork.Height - target - regionTop;
                posX = (int)Math.Clamp(posX, minX, Math.Max(minX, maxX));
                posY = (int)Math.Clamp(posY, minY, Math.Max(minY, maxY));
                AppWindow.Move(new PointInt32(posX, posY));
                LogLayout(dpi, scale, target);
                return;
            }

            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = area.WorkArea;
            AppWindow.Move(new PointInt32(
                work.X + work.Width - target - 24 - regionLeft,
                work.Y + work.Height - target - 24 - regionTop));
            LogLayout(dpi, scale, target);
        }
        catch
        {
            // 定位失败不影响桌宠显示。
        }
    }

    /// <summary>输出桌宠窗口实际尺寸 / DPI / 内容尺寸，便于排查显示裁切问题。</summary>
    private void LogLayout(uint dpi, double scale, int px)
    {
        try
        {
            var size = AppWindow.Size;
            var client = AppWindow.ClientSize;
            var pos = AppWindow.Position;
            Serilog.Log.Information(
                "PetLayout dpi={Dpi} scale={Scale:F2} px={Px} window={W}x{H} client={CW}x{CH} xaml={XW:F1}x{XH:F1} raster={Raster:F2} pos={PX},{PY}",
                dpi, scale, px, size.Width, size.Height, client.Width, client.Height,
                Root.ActualWidth, Root.ActualHeight, Root.XamlRoot?.RasterizationScale ?? -1,
                pos.X, pos.Y);
        }
        catch
        {
            // 仅诊断日志，失败可忽略。
        }
    }

    // ==================== 动画：Logo ⇄ 苯环（绘制 + 淡入淡出） ====================

    private void UpdateAnimation()
    {
        var t = (DateTime.UtcNow - _animStart).TotalSeconds % 6.0;
        double ring;
        if (t < 2.0) ring = 0;
        else if (t < 2.5) ring = (t - 2.0) / 0.5;
        else if (t < 4.5) ring = 1;
        else if (t < 5.0) ring = 1 - (t - 4.5) / 0.5;
        else ring = 0;

        ring = Math.Clamp(ring, 0, 1);
        RingLayer.Opacity = ring;
        LogoImage.Opacity = 1 - ring;

        // 2.0s：苯环整体不透明度为 0 时重置并重放开机同款绘制动画，避免看到线条突跳。
        if (t >= 2.0 && !_ringStarted)
        {
            _ringStarted = true;
            try { RingStory.Begin(); } catch { }
        }
        else if (t < 2.0)
        {
            _ringStarted = false;
        }
    }

    // ==================== 拖动 / 点击 ====================

    private void OnPetPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(PetCard);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (!GetCursorPos(out _startCursor)) return;

        _dragging = true;
        _moved = false;
        _pointerId = e.Pointer.PointerId;
        _startWindowPos = AppWindow.Position;
        PetCard.CapturePointer(e.Pointer);
    }

    private void OnPetPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || e.Pointer.PointerId != _pointerId) return;
        if (!GetCursorPos(out var cursor)) return;

        var dx = cursor.x - _startCursor.x;
        var dy = cursor.y - _startCursor.y;
        if (!_moved && (Math.Abs(dx) > DragThreshold || Math.Abs(dy) > DragThreshold)) _moved = true;
        if (!_moved) return;

        AppWindow.Move(new PointInt32(_startWindowPos.X + dx, _startWindowPos.Y + dy));
    }

    private void OnPetPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        PetCard.ReleasePointerCapture(e.Pointer);
        if (_moved)
        {
            SavePosition();
        }
        else
        {
            var target = _settings.PetTargetTag;
            _openAction(string.IsNullOrWhiteSpace(target) ? null : target);
        }
    }

    private void OnPetPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        if (_moved) SavePosition();
    }

    private void OnOpenMainClick(object sender, RoutedEventArgs e)
        => _openAction(string.IsNullOrWhiteSpace(_settings.PetTargetTag) ? null : _settings.PetTargetTag);

    private void OnHidePetClick(object sender, RoutedEventArgs e)
    {
        try { AppWindow.Hide(); } catch { }
    }

    // ==================== 位置持久化 ====================

    private sealed class PetPosition
    {
        public int Left { get; set; }
        public int Top { get; set; }
    }

    private bool TryLoadPosition(out int left, out int top)
    {
        left = 0;
        top = 0;
        try
        {
            if (!File.Exists(_posPath)) return false;
            var state = JsonSerializer.Deserialize<PetPosition>(File.ReadAllText(_posPath));
            if (state is null) return false;
            left = state.Left;
            top = state.Top;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SavePosition()
    {
        try
        {
            var pos = AppWindow.Position;
            var dir = System.IO.Path.GetDirectoryName(_posPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 保存“可见桌宠”的左上角（窗口本身可能比桌宠大，含不可见的边距）。
            File.WriteAllText(_posPath, JsonSerializer.Serialize(new PetPosition
            {
                Left = pos.X + _petOffsetX,
                Top = pos.Y + _petOffsetY,
            }));
        }
        catch
        {
            // 位置保存失败可忽略。
        }
    }

    // ==================== Win32 ====================

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
}
