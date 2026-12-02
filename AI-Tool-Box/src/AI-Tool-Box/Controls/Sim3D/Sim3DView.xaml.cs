using System;
using System.Collections.Generic;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace AI_Tool_Box.Controls.Sim3D;

/// <summary>
/// 通用 3D 视图控件：内置相机与渲染器，支持鼠标拖动旋转、右键拖动平移、滚轮缩放、
/// WASD 前后左右、空格/Shift 升降、方向键转视角。数学/物理/化学三页共用。
/// </summary>
public sealed partial class Sim3DView : UserControl
{
    private readonly Renderer3D _renderer = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly HashSet<VirtualKey> _keys = new();

    private bool _dragging;
    private bool _panning;
    private Windows.Foundation.Point _lastPoint;
    private DateTime _lastTick = DateTime.UtcNow;

    /// <summary>当前场景（页面重建几何后调用 <see cref="InvalidateSurface"/> 重绘）。</summary>
    public Scene3D Scene { get; } = new();

    /// <summary>相机。</summary>
    public Camera3D Camera { get; } = new();

    /// <summary>是否处于全屏状态。</summary>
    public bool IsFullscreen { get; private set; }

    /// <summary>全屏状态变化事件（页面据此收起侧栏 / 隐藏页头）。参数为是否全屏。</summary>
    public event EventHandler<bool>? FullscreenChanged;

    /// <summary>每帧动画回调，参数为距上一帧的秒数。页面可借此让参数自动连续变化（与滑块同步）。</summary>
    public event Func<double, bool>? Animate;

    public Sim3DView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _timer.Tick += OnTick;
    }

    public bool ShowGrid
    {
        get => _renderer.ShowGrid;
        set { _renderer.ShowGrid = value; GridToggle.IsChecked = value; InvalidateSurface(); }
    }

    public bool ShowAxes
    {
        get => _renderer.ShowAxes;
        set { _renderer.ShowAxes = value; AxesToggle.IsChecked = value; InvalidateSurface(); }
    }

    /// <summary>请求重绘。</summary>
    public void InvalidateSurface() => Surface?.Invalidate();

    /// <summary>重置相机以适配当前场景包围盒。</summary>
    public void ResetView()
    {
        if (Scene.HasBounds)
        {
            float radius = Scene.Radius;
            float dist = radius / MathF.Tan(Camera.Fov * 0.5f) * 1.25f;
            Camera.Reset(Scene.Center, dist);
        }
        else
        {
            Camera.Reset(System.Numerics.Vector3.Zero, 12f);
        }
        InvalidateSurface();
    }

    public void SetFullscreen(bool value)
    {
        if (IsFullscreen == value) return;
        IsFullscreen = value;
        FullButton.Content = value ? "退出全屏" : "全屏";
        try
        {
            var aw = App.MainWindow?.AppWindow;
            if (aw is not null)
                aw.SetPresenter(value
                    ? Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen
                    : Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
        }
        catch
        {
            // 无 AppWindow（例如设计器/无头环境）时忽略，仅做容器内全屏
        }
        FullscreenChanged?.Invoke(this, value);
        InvalidateSurface();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _lastTick = DateTime.UtcNow;
        _timer.Start();
        Focus(FocusState.Programmatic);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _keys.Clear();
    }

    private void OnTick(object? sender, object e)
    {
        var now = DateTime.UtcNow;
        double dt = (now - _lastTick).TotalSeconds;
        _lastTick = now;
        if (dt > 0.1) dt = 0.1;

        if (ActualWidth < 1 || ActualHeight < 1) return;  // 隐藏时不做无谓渲染

        bool moved = false;

        // 方向键：转动视角
        const float orbitSpeed = 1.3f;
        float dy = 0f, dp = 0f;
        if (_keys.Contains(VirtualKey.Left)) dy -= orbitSpeed * (float)dt;
        if (_keys.Contains(VirtualKey.Right)) dy += orbitSpeed * (float)dt;
        if (_keys.Contains(VirtualKey.Up)) dp += orbitSpeed * (float)dt;
        if (_keys.Contains(VirtualKey.Down)) dp -= orbitSpeed * (float)dt;
        if (dy != 0f || dp != 0f) { Camera.Orbit(dy, dp); moved = true; }

        // WASD：前后左右（沿视线水平方向）
        float speed = MathF.Max(1.5f, Camera.Distance * 0.9f) * (float)dt;
        float fwd = 0f, right = 0f;
        if (_keys.Contains(VirtualKey.W)) fwd += speed;
        if (_keys.Contains(VirtualKey.S)) fwd -= speed;
        if (_keys.Contains(VirtualKey.A)) right -= speed;
        if (_keys.Contains(VirtualKey.D)) right += speed;

        // 空格上升 / Shift 下降
        float vert = 0f;
        if (_keys.Contains(VirtualKey.Space)) vert += speed;
        if (_keys.Contains(VirtualKey.Shift)) vert -= speed;

        if (fwd != 0f || right != 0f) { Camera.PanHorizontal(fwd, right); moved = true; }
        if (vert != 0f) { Camera.MoveVertical(vert); moved = true; }

        // 页面参数动画（与滑块同步）
        if (Animate is not null && Animate(dt)) moved = true;

        if (moved) InvalidateSurface();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float w = (float)sender.ActualWidth;
        float h = (float)sender.ActualHeight;
        _renderer.Render(args.DrawingSession, sender, Scene, Camera, w, h);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Programmatic);
        var pt = e.GetCurrentPoint(Surface);
        _lastPoint = pt.Position;
        _dragging = pt.Properties.IsLeftButtonPressed;
        _panning = pt.Properties.IsRightButtonPressed;
        if (_dragging || _panning) Surface.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging && !_panning) return;
        var pt = e.GetCurrentPoint(Surface);
        var pos = pt.Position;
        float dx = (float)(pos.X - _lastPoint.X);
        float dy = (float)(pos.Y - _lastPoint.Y);
        _lastPoint = pos;

        if (_panning)
        {
            float scale = Camera.Distance * 0.0016f;
            Camera.PanHorizontal(dy * scale, -dx * scale);
        }
        else
        {
            Camera.Orbit(-dx * 0.008f, -dy * 0.008f);
        }
        InvalidateSurface();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        _panning = false;
        Surface.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(Surface);
        int delta = pt.Properties.MouseWheelDelta;
        Camera.Zoom(delta > 0 ? 0.9f : 1.1f);
        InvalidateSurface();
        e.Handled = true;
    }

    private void OnResetClick(object sender, RoutedEventArgs e) => ResetView();

    private void OnOverlayToggle(object sender, RoutedEventArgs e)
    {
        _renderer.ShowGrid = GridToggle.IsChecked == true;
        _renderer.ShowAxes = AxesToggle.IsChecked == true;
        InvalidateSurface();
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => SetFullscreen(!IsFullscreen);

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsCameraKey(e.Key))
        {
            _keys.Add(e.Key);
            e.Handled = true;
        }
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (IsCameraKey(e.Key))
        {
            _keys.Remove(e.Key);
            e.Handled = true;
        }
    }

    private static bool IsCameraKey(VirtualKey k) => k switch
    {
        VirtualKey.W or VirtualKey.A or VirtualKey.S or VirtualKey.D => true,
        VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right => true,
        VirtualKey.Space or VirtualKey.Shift => true,
        _ => false,
    };
}
