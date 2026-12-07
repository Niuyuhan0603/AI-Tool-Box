using AI_Tool_Box.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace AI_Tool_Box.Views;

/// <summary>
/// 右下角独立待办提醒窗：WinUI3 无边框圆角窗口，置顶显示，
/// 定位到鼠标所在显示器的工作区右下角（多屏切换时也能出现在当前屏幕）。
/// </summary>
public sealed partial class TodoReminderWindow : Window
{
    private const int WindowWidthDip = 360;
    private const int WindowHeightDip = 176;
    private const int EdgeDip = 16;
    private const double DragThreshold = 4;

    private static readonly List<TodoReminderWindow> OpenWindows = new();

    private readonly TodoService _todo;
    private readonly TodoItem _item;
    private bool _dragging;
    private bool _moved;
    private uint _pointerId;
    private PointInt32 _startWindowPos;
    private POINT _startCursor;

    public TodoReminderWindow(TodoService todo, TodoItem item)
    {
        InitializeComponent();
        _todo = todo;
        _item = item;

        Title = "待办提醒";
        ExtendsContentIntoTitleBar = true;
        TitleText.Text = item.Title;
        TimeText.Text = $"设定时间：{item.DueAt:yyyy-MM-dd HH:mm}";
        var repeat = item.RepeatEnabled
            ? $"延时重复提醒：第 {item.RemindedTimes} 次，额外 {item.RepeatCount} 次（每次 {item.RepeatDelayMinutes} 分钟）"
            : $"第 {item.RemindedTimes} 次提醒";
        MessageText.Text = repeat;

        ConfigureWindow();
        // 内容加载后再按实际 DPI 校正一次尺寸 / 圆角 / 位置；跨屏拖动时同步更新。
        Root.Loaded += (_, _) =>
        {
            ConfigureWindow();
            if (Root.XamlRoot is not null)
            {
                Root.XamlRoot.Changed += (_, _) => ConfigureWindow();
            }
        };
        OpenWindows.Add(this);
        Closed += (_, _) => OpenWindows.Remove(this);
    }

    /// <summary>关闭全部提醒窗口（应用退出时调用）。</summary>
    internal static void CloseAll()
    {
        foreach (var window in OpenWindows.ToArray())
        {
            try
            {
                window.Close();
            }
            catch
            {
                // 退出阶段窗口可能已销毁，忽略。
            }
        }
        OpenWindows.Clear();
    }

    private void ConfigureWindow()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            // 用 Win32 DPI（而非可能尚未更新的 XamlRoot 缩放）计算物理尺寸，避免高 DPI 下内容被裁切。
            var dpi = GetDpiForWindow(hwnd);
            var scale = dpi > 0 ? dpi / 96.0 : (Root.XamlRoot?.RasterizationScale ?? 1.0);
            var w = (int)Math.Round(WindowWidthDip * scale);
            var h = (int)Math.Round(WindowHeightDip * scale);

            // Win10 无 DWM 圆角：用窗口区域裁出圆角矩形，与桌宠保持一致。
            try
            {
                var radius = (int)Math.Round(16 * scale);
                var region = CreateRoundRectRgn(0, 0, w + 1, h + 1, radius, radius);
                if (region != IntPtr.Zero) SetWindowRgn(hwnd, region, true);
            }
            catch
            {
                // 圆角设置失败时保留直角窗口。
            }

            // 以鼠标所在显示器为基准：多屏 / 切换屏幕时都能出现在当前工作区右下角。
            DisplayArea area;
            if (GetCursorPos(out var cursor))
            {
                area = DisplayArea.GetFromPoint(new PointInt32(cursor.x, cursor.y), DisplayAreaFallback.Primary);
            }
            else
            {
                area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            }

            var work = area.WorkArea;
            var index = Math.Max(0, OpenWindows.Count);
            var x = work.X + work.Width - w - (int)Math.Round(EdgeDip * scale);
            var y = work.Y + work.Height - h - (int)Math.Round(EdgeDip * scale)
                    - index * (h + (int)Math.Round(8 * scale));
            if (y < work.Y + (int)Math.Round(EdgeDip * scale)) y = work.Y + (int)Math.Round(EdgeDip * scale);
            AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        }
        catch
        {
            // 窗口定位失败不影响提醒内容显示。
        }
    }

    // ==================== 拖动 ====================

    private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(Card).Properties.IsLeftButtonPressed) return;
        if (!GetCursorPos(out _startCursor)) return;
        _dragging = true;
        _moved = false;
        _pointerId = e.Pointer.PointerId;
        _startWindowPos = AppWindow.Position;
        Card.CapturePointer(e.Pointer);
    }

    private void OnCardPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || e.Pointer.PointerId != _pointerId) return;
        if (!GetCursorPos(out var cursor)) return;
        var dx = cursor.x - _startCursor.x;
        var dy = cursor.y - _startCursor.y;
        if (!_moved && (Math.Abs(dx) > DragThreshold || Math.Abs(dy) > DragThreshold)) _moved = true;
        if (!_moved) return;
        AppWindow.Move(new PointInt32(_startWindowPos.X + dx, _startWindowPos.Y + dy));
    }

    private void OnCardPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Card.ReleasePointerCapture(e.Pointer);
    }

    private void OnCardPointerCaptureLost(object sender, PointerRoutedEventArgs e) => _dragging = false;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnAckClick(object sender, RoutedEventArgs e)
    {
        _todo.MarkDone(_item.Id);
        Close();
    }

    private void OnSnoozeClick(object sender, RoutedEventArgs e)
    {
        var minutes = _item.RepeatEnabled ? _item.RepeatDelayMinutes : 10;
        _todo.Snooze(_item.Id, minutes);
        Close();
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
