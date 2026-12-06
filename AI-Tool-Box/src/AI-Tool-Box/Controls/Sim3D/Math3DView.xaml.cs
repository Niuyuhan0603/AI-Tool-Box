using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using AI_Tool_Box.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace AI_Tool_Box.Controls.Sim3D;

/// <summary>
/// 数学 3D 视图：多种立体几何图形与参数曲面，参数以滑动条呈现（类似 Desmos），
/// 支持自定义参数的区间与步长，并可让某个参数自动连续变化（与滑块动画同步）。
/// </summary>
public sealed partial class Math3DView : UserControl
{
    private sealed class Param
    {
        public string Name = string.Empty;
        public double Min, Max, Step, Value;
        public Slider Slider = null!;
        public TextBox ValueBox = null!, MinBox = null!, MaxBox = null!, StepBox = null!;
    }

    private sealed class Shape
    {
        // 必须是属性：ComboBox.DisplayMemberPath 依赖 CLR 属性绑定，字段会导致下拉项文字为空。
        public string Name { get; set; } = string.Empty;
        public bool UsesExpr;
        public Param[] Params = Array.Empty<Param>();
        public Action<Scene3D, IReadOnlyDictionary<string, double>, string> Build = (_, _, _) => { };
    }

    private readonly List<Param> _params = new();
    private Shape _shape = null!;
    private bool _sync;
    private int _animDir = 1;

    public event EventHandler<bool>? FullscreenChanged;

    /// <summary>是否全屏（转发内部 3D 视图）。</summary>
    public bool IsFullscreen => View.IsFullscreen;

    /// <summary>设置全屏（转发内部 3D 视图）。</summary>
    public void SetFullscreen(bool value) => View.SetFullscreen(value);

    public Math3DView()
    {
        InitializeComponent();
        View.FullscreenChanged += (_, v) => FullscreenChanged?.Invoke(this, v);
        View.Animate += OnAnimate;
        ShapeCombo.ItemsSource = Shapes();
        ShapeCombo.DisplayMemberPath = nameof(Shape.Name);
        ShapeCombo.SelectedIndex = 0;
    }

    private static Color C(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);

    private static List<Shape> Shapes() => new()
    {
        new Shape
        {
            Name = "球体",
            Params = new[] { Prm("半径 r", 0.2, 5, 0.1, 1.5) },
            Build = (s, p, _) => s.Meshes.Add(Primitives3D.Sphere(Vector3.Zero, (float)F(p, "半径 r"), C(79, 163, 255), 18, 28)),
        },
        new Shape
        {
            Name = "圆柱",
            Params = new[] { Prm("半径 r", 0.2, 4, 0.1, 1.0), Prm("高 h", 0.2, 6, 0.1, 2.0), Prm("棱数 n", 3, 64, 1, 32) },
            Build = (s, p, _) => s.Meshes.Add(Primitives3D.Cylinder(Vector3.Zero, (float)F(p, "半径 r"), (float)F(p, "高 h"),
                C(88, 199, 168), (int)F(p, "棱数 n"), C(64, 168, 142))),
        },
        new Shape
        {
            Name = "圆锥",
            Params = new[] { Prm("底半径 r", 0.2, 4, 0.1, 1.0), Prm("高 h", 0.2, 6, 0.1, 2.0) },
            Build = (s, p, _) =>
            {
                float h = (float)F(p, "高 h");
                s.Meshes.Add(Primitives3D.Cone(new Vector3(0, -h * 0.5f, 0), (float)F(p, "底半径 r"), h, C(242, 166, 90)));
            },
        },
        new Shape
        {
            Name = "棱柱",
            Params = new[] { Prm("棱数 n", 3, 12, 1, 6), Prm("外接半径 r", 0.2, 4, 0.1, 1.0), Prm("高 h", 0.2, 6, 0.1, 2.0) },
            Build = (s, p, _) => s.Meshes.Add(Primitives3D.Prism(Vector3.Zero, (float)F(p, "外接半径 r"),
                (float)F(p, "高 h"), (int)F(p, "棱数 n"), C(142, 124, 240), C(116, 100, 214))),
        },
        new Shape
        {
            Name = "棱锥",
            Params = new[] { Prm("棱数 n", 3, 12, 1, 4), Prm("外接半径 r", 0.2, 4, 0.1, 1.0), Prm("高 h", 0.2, 6, 0.1, 2.0) },
            Build = (s, p, _) => s.Meshes.Add(Primitives3D.Pyramid(Vector3.Zero, (float)F(p, "外接半径 r"),
                (float)F(p, "高 h"), (int)F(p, "棱数 n"), C(232, 106, 138))),
        },
        new Shape
        {
            Name = "圆环",
            Params = new[] { Prm("大半径 R", 0.8, 5, 0.1, 2.0), Prm("小半径 r", 0.1, 2, 0.05, 0.6) },
            Build = (s, p, _) => s.Meshes.Add(Primitives3D.Torus(Vector3.Zero, (float)F(p, "大半径 R"), (float)F(p, "小半径 r"), C(90, 200, 250), 32, 16)),
        },
        new Shape
        {
            Name = "长方体",
            Params = new[] { Prm("长 a", 0.2, 6, 0.1, 2.0), Prm("高 b", 0.2, 6, 0.1, 1.6), Prm("宽 c", 0.2, 6, 0.1, 2.4) },
            Build = (s, p, _) => s.Meshes.Add(Primitives3D.Box(Vector3.Zero,
                new Vector3((float)F(p, "长 a"), (float)F(p, "高 b"), (float)F(p, "宽 c")), C(111, 177, 201))),
        },
        new Shape
        {
            Name = "正四面体",
            Params = new[] { Prm("外接半径 r", 0.3, 5, 0.1, 1.5) },
            Build = (s, p, _) => s.Meshes.Add(Primitives3D.Tetrahedron(Vector3.Zero, (float)F(p, "外接半径 r"), C(244, 211, 94))),
        },
        new Shape
        {
            Name = "正八面体",
            Params = new[] { Prm("外接半径 r", 0.3, 5, 0.1, 1.5) },
            Build = (s, p, _) => s.Meshes.Add(Primitives3D.Octahedron(Vector3.Zero, (float)F(p, "外接半径 r"), C(126, 217, 87))),
        },
        new Shape
        {
            Name = "函数曲面 z=f(x,y)",
            UsesExpr = true,
            Params = new[] { Prm("x 半宽", 0.5, 12, 0.5, 5), Prm("y 半宽", 0.5, 12, 0.5, 5), Prm("分辨率 N", 8, 90, 1, 44) },
            Build = (s, p, expr) =>
            {
                float a = (float)F(p, "x 半宽"), b = (float)F(p, "y 半宽");
                int n = Math.Clamp((int)F(p, "分辨率 N"), 4, 120);
                s.Meshes.Add(Primitives3D.Surface((x, y) =>
                {
                    double z;
                    try { z = ExpressionEvaluator.Evaluate(expr, x, y); }
                    catch { z = 0; }
                    if (double.IsNaN(z) || double.IsInfinity(z)) z = 0;
                    z = Math.Clamp(z, -20, 20);
                    return new Vector3(x, (float)(z * 0.7), y);
                }, -a, a, -b, b, n, n, C(110, 198, 255)));
            },
        },
        new Shape
        {
            Name = "波纹曲面",
            Params = new[] { Prm("振幅 a", 0.1, 3, 0.05, 0.8), Prm("频率 k", 0.2, 8, 0.1, 2.5) },
            Build = (s, p, _) =>
            {
                float amp = (float)F(p, "振幅 a"), k = (float)F(p, "频率 k");
                s.Meshes.Add(Primitives3D.Surface((x, y) =>
                {
                    float r = MathF.Sqrt(x * x + y * y);
                    return new Vector3(x, amp * MathF.Sin(k * r), y);
                }, -6f, 6f, -6f, 6f, 56, 56, C(155, 140, 255)));
            },
        },
        new Shape
        {
            Name = "螺旋面",
            Params = new[] { Prm("半径 a", 0.3, 3, 0.1, 1.5), Prm("螺距 b", 0.1, 1.5, 0.05, 0.5), Prm("圈数 n", 1, 4, 1, 2) },
            Build = (s, p, _) =>
            {
                float a = (float)F(p, "半径 a"), b = (float)F(p, "螺距 b");
                float turns = (float)F(p, "圈数 n");
                s.Meshes.Add(Primitives3D.Surface((u, v) =>
                    new Vector3(u * MathF.Cos(v), b * v, u * MathF.Sin(v)),
                    -a, a, 0f, 2f * MathF.PI * turns, 24, 96, C(255, 184, 107)));
            },
        },
    };

    private static Param Prm(string name, double min, double max, double step, double value) =>
        new() { Name = name, Min = min, Max = max, Step = step, Value = value };

    private static double F(IReadOnlyDictionary<string, double> p, string key) => p.TryGetValue(key, out var v) ? v : 0;

    // ==================== 形状切换 / 参数行 ====================

    private void OnShapeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ShapeCombo.SelectedItem is not Shape shape) return;
        _shape = shape;
        ExprHost.Visibility = shape.UsesExpr ? Visibility.Visible : Visibility.Collapsed;

        _params.Clear();
        foreach (var src in shape.Params)
            _params.Add(new Param { Name = src.Name, Min = src.Min, Max = src.Max, Step = src.Step, Value = src.Value });

        BuildParamRows();

        AnimCombo.Items.Clear();
        foreach (var p in _params) AnimCombo.Items.Add(p.Name);
        if (AnimCombo.Items.Count > 0) AnimCombo.SelectedIndex = 0;

        PlayToggle.IsChecked = false;
        PlayToggle.Content = "▶ 播放";
        Rebuild();
        View.ResetView();
    }

    private void BuildParamRows()
    {
        ParamHost.Children.Clear();
        foreach (var p in _params)
        {
            var row = new StackPanel { Spacing = 2 };

            var line1 = new Grid();
            line1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock { Text = p.Name, FontSize = 12, Foreground = new SolidColorBrush(C(90, 102, 114)), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 0);
            p.ValueBox = new TextBox { Text = Num(p.Value), Width = 70, FontFamily = new FontFamily("Consolas") };
            p.ValueBox.TextChanged += (_, _) => OnValueBoxChanged(p);
            Grid.SetColumn(p.ValueBox, 1);
            line1.Children.Add(label);
            line1.Children.Add(p.ValueBox);
            row.Children.Add(line1);

            p.Slider = new Slider
            {
                Minimum = p.Min,
                Maximum = p.Max,
                StepFrequency = p.Step > 0 ? p.Step : 0.01,
                Value = p.Value,
            };
            p.Slider.ValueChanged += (s, e) => OnSliderChanged(p, e.NewValue);
            row.Children.Add(p.Slider);

            var line3 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            line3.Children.Add(SmallBox("min", Num(p.Min), v => UpdateBound(p, 0, v), out p.MinBox));
            line3.Children.Add(SmallBox("max", Num(p.Max), v => UpdateBound(p, 1, v), out p.MaxBox));
            line3.Children.Add(SmallBox("步长", Num(p.Step), v => UpdateBound(p, 2, v), out p.StepBox));
            row.Children.Add(line3);

            ParamHost.Children.Add(row);
        }
    }

    private StackPanel SmallBox(string tag, string value, Action<double> onChange, out TextBox box)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        var lbl = new TextBlock { Text = tag, FontSize = 10, Foreground = new SolidColorBrush(C(107, 118, 128)), VerticalAlignment = VerticalAlignment.Center };
        box = new TextBox { Text = value, Width = 56, FontSize = 11, FontFamily = new FontFamily("Consolas") };
        var b = box;
        b.TextChanged += (_, _) =>
        {
            if (_sync) return;
            if (double.TryParse(b.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) onChange(v);
        };
        stack.Children.Add(lbl);
        stack.Children.Add(b);
        return stack;
    }

    private static string Num(double v) => Math.Round(v, 6).ToString("0.######", CultureInfo.InvariantCulture);

    private void OnSliderChanged(Param p, double value)
    {
        if (_sync) return;
        p.Value = value;
        _sync = true;
        p.ValueBox.Text = Num(value);
        _sync = false;
        Rebuild();
    }

    private void OnValueBoxChanged(Param p)
    {
        if (_sync) return;
        if (!double.TryParse(p.ValueBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return;
        v = Math.Clamp(v, p.Min, p.Max);
        p.Value = v;
        _sync = true;
        p.Slider.Value = v;
        _sync = false;
        Rebuild();
    }

    private void UpdateBound(Param p, int which, double value)
    {
        switch (which)
        {
            case 0: p.Min = value; break;
            case 1: p.Max = value; break;
            default: p.Step = value; break;
        }
        if (p.Min > p.Max) (p.Min, p.Max) = (p.Max, p.Min);
        p.Value = Math.Clamp(p.Value, p.Min, p.Max);
        _sync = true;
        p.Slider.Minimum = p.Min;
        p.Slider.Maximum = p.Max;
        p.Slider.StepFrequency = p.Step > 0 ? p.Step : 0.01;
        p.Slider.Value = p.Value;
        p.ValueBox.Text = Num(p.Value);
        _sync = false;
        Rebuild();
    }

    private void OnExprChanged(object sender, TextChangedEventArgs e) => Rebuild();

    // ==================== 重建几何 ====================

    private void Rebuild()
    {
        if (_shape is null) return;
        var dict = new Dictionary<string, double>();
        foreach (var p in _params) dict[p.Name] = p.Value;
        View.Scene.Clear();
        try
        {
            _shape.Build(View.Scene, dict, ExprBox?.Text ?? string.Empty);
        }
        catch
        {
            // 表达式非法时保持空场景，避免崩溃
        }
        View.Scene.UpdateBounds();
        View.InvalidateSurface();
    }

    // ==================== 参数动画 ====================

    private void OnPlayToggle(object sender, RoutedEventArgs e)
    {
        PlayToggle.Content = PlayToggle.IsChecked == true ? "⏸ 暂停" : "▶ 播放";
        _animDir = 1;
    }

    private bool OnAnimate(double dt)
    {
        if (PlayToggle.IsChecked != true || AnimCombo.SelectedIndex < 0 || AnimCombo.SelectedIndex >= _params.Count) return false;
        var p = _params[AnimCombo.SelectedIndex];
        double range = p.Max - p.Min;
        if (range <= 1e-9) return false;

        double step = p.Step > 0 ? p.Step : range / 100.0;
        double v = p.Value + _animDir * SpeedSlider.Value * range * 0.35 * dt;
        if (v >= p.Max) { v = p.Max; _animDir = -1; }
        if (v <= p.Min) { v = p.Min; _animDir = 1; }
        v = Math.Clamp(Math.Round(v / step) * step, p.Min, p.Max);

        p.Value = v;
        _sync = true;
        p.Slider.Value = v;
        p.ValueBox.Text = Num(v);
        _sync = false;
        Rebuild();
        return true;
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Panel.MaxHeight = Math.Max(160, e.NewSize.Height - 24);
    }
}
