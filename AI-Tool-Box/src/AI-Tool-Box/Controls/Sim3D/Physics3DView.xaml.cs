using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace AI_Tool_Box.Controls.Sim3D;

/// <summary>物理 3D 场景数据（由 <c>PhysicsSimPage</c> 从二维模型填充）。世界 X-Y 平面映射到 3D 的 X-Y（z=0），并沿 z 向拉伸成体。</summary>
public sealed class Physics3DScene
{
    public List<(float X, float Y, float R)> Balls { get; } = new();
    public List<(float X1, float Y1, float X2, float Y2)> Segments { get; } = new();
    public List<(float X1, float X2, float Y)> Planes { get; } = new();
    public List<(float X, float Y, float W, float H)> Boards { get; } = new();
    public List<(float AX, float AY, float BX, float BY)> Springs { get; } = new();

    // 电路（2D 原理图立体化）：Kind 见 CircuitKind 枚举顺序，Closed 仅对开关有意义。
    public bool IsCircuit { get; set; }
    public List<(float X, float Y, int Kind, bool Closed)> CircuitElements { get; } = new();
    public List<(float AX, float AY, float BX, float BY)> Wires { get; } = new();

    public int Revision { get; set; }
}

/// <summary>
/// 物理 3D 视图：把运动 / 受力场景立体化——小球→球体、连线→圆柱、固定水平面→薄板、木板→长方体、弹簧→螺旋线。
/// </summary>
public sealed partial class Physics3DView : UserControl
{
    private static Color C(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);

    private static readonly Color BallColor = C(0x00, 0x97, 0xA7);
    private static readonly Color SegmentColor = C(0x37, 0x47, 0x4F);
    private static readonly Color PlaneColor = C(0xCF, 0xD8, 0xDC);
    private static readonly Color BoardColor = C(0xD7, 0xCC, 0xC8);
    private static readonly Color SpringColor = C(0xFF, 0x8A, 0x3D);
    private static readonly Color AnchorColor = C(0x60, 0x7D, 0x8B);
    private static readonly Color WireColor = C(0x45, 0x5A, 0x64);
    private static readonly Color BodyColor = C(0x26, 0x32, 0x38);

    private int _revision = -1;
    private bool _cameraInit;

    public event EventHandler<bool>? FullscreenChanged;

    public bool IsFullscreen => View.IsFullscreen;
    public void SetFullscreen(bool value) => View.SetFullscreen(value);
    public void InvalidateSurface() => View.InvalidateSurface();

    public Physics3DView()
    {
        InitializeComponent();
        View.FullscreenChanged += (_, v) => FullscreenChanged?.Invoke(this, v);
    }

    /// <summary>根据物理场景重建 3D 几何。若与上次相同（Revision 未变）则跳过，避免每帧重算。</summary>
    public void SetScene(Physics3DScene scene)
    {
        if (scene.Revision == _revision) return;
        _revision = scene.Revision;

        View.Scene.Clear();
        if (scene.IsCircuit) BuildCircuit(scene);
        else BuildMotion(scene);

        View.Scene.UpdateBounds();
        if (!_cameraInit) { _cameraInit = true; View.ResetView(); }  // 首次定位相机
        View.InvalidateSurface();
    }

    private void BuildMotion(Physics3DScene scene)
    {
        foreach (var (x, y, r) in scene.Balls)
            View.Scene.Meshes.Add(Primitives3D.Sphere(new Vector3(x, y, 0f), MathF.Max(0.12f, r), BallColor, 12, 18));

        foreach (var (x1, y1, x2, y2) in scene.Segments)
            AddCylinder(View.Scene, new Vector3(x1, y1, 0f), new Vector3(x2, y2, 0f), 0.05f, SegmentColor);

        foreach (var (x1, x2, y) in scene.Planes)
        {
            float cx = (x1 + x2) * 0.5f, w = MathF.Max(0.2f, MathF.Abs(x2 - x1));
            View.Scene.Meshes.Add(Primitives3D.Box(new Vector3(cx, y - 0.06f, 0f), new Vector3(w, 0.12f, 3.2f), PlaneColor));
        }

        foreach (var (x, y, w, h) in scene.Boards)
            View.Scene.Meshes.Add(Primitives3D.Box(
                new Vector3(x + w * 0.5f, y + h * 0.5f, 0f), new Vector3(w, h, 1.4f), BoardColor));

        foreach (var (ax, ay, bx, by) in scene.Springs)
        {
            AddHelix(View.Scene, new Vector3(ax, ay, 0f), new Vector3(bx, by, 0f), 0.16f, 4, 16, SpringColor);
            View.Scene.Meshes.Add(Primitives3D.Sphere(new Vector3(ax, ay, 0f), 0.14f, AnchorColor, 8, 12));
        }

        SourceText.Text = $"来源：物理运动场景 · {scene.Balls.Count} 球 · {scene.Planes.Count} 水平面 · "
            + $"{scene.Boards.Count} 木板 · {scene.Springs.Count} 弹簧";
        InfoText.Text = $"已立体化 {scene.Balls.Count + scene.Segments.Count + scene.Planes.Count + scene.Boards.Count + scene.Springs.Count} 个元素"
            + $"（共 {View.Scene.Meshes.Count} 个网格）。拖动=旋转 · 滚轮=缩放 · WASD=移动 · 空格/Shift=升降 · 方向键=转视角";
    }

    private void BuildCircuit(Physics3DScene scene)
    {
        foreach (var (ax, ay, bx, by) in scene.Wires)
            AddCylinder(View.Scene, new Vector3(ax, ay, 0f), new Vector3(bx, by, 0f), 0.045f, WireColor);

        foreach (var (x, y, kind, closed) in scene.CircuitElements)
            AddCircuitElement(x, y, kind, closed);

        SourceText.Text = $"来源：物理电路（原理图立体化）· {scene.CircuitElements.Count} 元件 · {scene.Wires.Count} 导线";
        InfoText.Text = $"已把原理图立体化：导线→圆柱 · 电阻→长方体 · 电池/电容→极板 · 电感→线圈 · 电流/电压表→圆环。"
            + $"拖动=旋转 · 滚轮=缩放 · WASD=移动 · 空格/Shift=升降 · 方向键=转视角";
    }

    private void AddCircuitElement(float x, float y, int kind, bool closed)
    {
        const float half = 0.6f;   // 与 PhysicsSimPage.ElementHalfLength 一致
        var c = new Vector3(x, y, 0f);
        // 两端引线
        AddCylinder(View.Scene, new Vector3(x - half, y, 0f), new Vector3(x - half * 0.45f, y, 0f), 0.04f, WireColor);
        AddCylinder(View.Scene, new Vector3(x + half * 0.45f, y, 0f), new Vector3(x + half, y, 0f), 0.04f, WireColor);

        switch (kind)
        {
            case 0: // 电池
                View.Scene.Meshes.Add(Primitives3D.Box(c + new Vector3(-0.12f, 0, 0), new Vector3(0.06f, 0.5f, 0.42f), BodyColor));
                View.Scene.Meshes.Add(Primitives3D.Box(c + new Vector3(0.12f, 0, 0), new Vector3(0.06f, 0.82f, 0.42f), BodyColor));
                break;
            case 1: // 电阻
                View.Scene.Meshes.Add(Primitives3D.Box(c, new Vector3(half * 0.9f, 0.32f, 0.32f), BodyColor));
                break;
            case 2: // 电容
                View.Scene.Meshes.Add(Primitives3D.Box(c + new Vector3(-0.1f, 0, 0), new Vector3(0.06f, 0.66f, 0.42f), BodyColor));
                View.Scene.Meshes.Add(Primitives3D.Box(c + new Vector3(0.1f, 0, 0), new Vector3(0.06f, 0.66f, 0.42f), BodyColor));
                break;
            case 3: // 电感（线圈）
                AddHelix(View.Scene, new Vector3(x - half * 0.45f, y, 0f), new Vector3(x + half * 0.45f, y, 0f), 0.14f, 4, 14, BodyColor);
                break;
            case 4: // 开关
                View.Scene.Meshes.Add(Primitives3D.Sphere(new Vector3(x - 0.27f, y, 0f), 0.07f, BodyColor, 8, 10));
                View.Scene.Meshes.Add(Primitives3D.Sphere(new Vector3(x + 0.27f, y, 0f), 0.07f, BodyColor, 8, 10));
                if (closed) AddCylinder(View.Scene, new Vector3(x - 0.27f, y, 0f), new Vector3(x + 0.27f, y, 0f), 0.045f, BodyColor);
                else AddCylinder(View.Scene, new Vector3(x - 0.27f, y, 0f), new Vector3(x + 0.3f, y + 0.3f, 0f), 0.045f, BodyColor);
                break;
            case 5: // 电流表
            case 6: // 电压表
                AddRing(View.Scene, c, half * 0.5f, BodyColor);
                break;
        }
    }

    /// <summary>首次显示时调用，让相机适配场景。</summary>
    public void ResetCamera()
    {
        View.ResetView();
        View.InvalidateSurface();
    }

    private static void AddCylinder(Scene3D s, Vector3 a, Vector3 b, float radius, Color color)
    {
        var delta = b - a;
        float len = delta.Length();
        if (len < 1e-4f) return;
        var cyl = Primitives3D.Cylinder(Vector3.Zero, radius, len, color, 10);
        Primitives3D.Transform(cyl, RotationFromTo(Vector3.UnitY, delta) * Matrix4x4.CreateTranslation((a + b) * 0.5f));
        s.Meshes.Add(cyl);
    }

    private static void AddHelix(Scene3D s, Vector3 a, Vector3 b, float amp, int turns, int stepsPerTurn, Color color)
    {
        var delta = b - a;
        float len = delta.Length();
        if (len < 1e-3f)
        {
            AddCylinder(s, a, b, 0.04f, color);
            return;
        }
        var dir = delta / len;
        var perpInPlane = Vector3.Normalize(Vector3.Cross(dir, Vector3.UnitZ));  // 平面内法向
        if (perpInPlane.LengthSquared() < 1e-6f) perpInPlane = Vector3.UnitX;
        int steps = Math.Max(1, turns) * Math.Max(4, stepsPerTurn);

        var mesh = s.Create();
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            float ang = t * turns * MathF.PI * 2f;
            var baseP = Vector3.Lerp(a, b, t);
            var offset = perpInPlane * (MathF.Cos(ang) * amp) + Vector3.UnitZ * (MathF.Sin(ang) * amp);
            mesh.Vertices.Add(baseP + offset);
        }
        for (int i = 0; i < steps; i++)
            mesh.Line(i, i + 1, color, 1.8f);
    }

    /// <summary>在 XY 平面内画一个圆环（用于电流/电压表表盘）。</summary>
    private static void AddRing(Scene3D s, Vector3 center, float radius, Color color)
    {
        const int segments = 28;
        for (int i = 0; i < segments; i++)
        {
            float a0 = i / (float)segments * MathF.PI * 2f;
            float a1 = (i + 1) / (float)segments * MathF.PI * 2f;
            // 用极细圆柱段拼成圆环，保证有厚度且能被平面着色正确渲染
            var p0 = center + new Vector3(MathF.Cos(a0) * radius, MathF.Sin(a0) * radius, 0f);
            var p1 = center + new Vector3(MathF.Cos(a1) * radius, MathF.Sin(a1) * radius, 0f);
            AddCylinder(s, p0, p1, 0.05f, color);
        }
    }

    private static Matrix4x4 RotationFromTo(Vector3 a, Vector3 b)
    {
        a = Vector3.Normalize(a);
        b = Vector3.Normalize(b);
        float d = Vector3.Dot(a, b);
        if (d > 0.99999f) return Matrix4x4.Identity;
        if (d < -0.99999f)
        {
            var axis = Vector3.Cross(a, Vector3.UnitX);
            if (axis.LengthSquared() < 1e-6f) axis = Vector3.Cross(a, Vector3.UnitY);
            return Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        var c = Vector3.Cross(a, b);
        float s = MathF.Sqrt((1f + d) * 2f);
        var q = new Quaternion(c.X / s, c.Y / s, c.Z / s, s * 0.5f);
        return Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
        => Panel.MaxHeight = Math.Max(160, e.NewSize.Height - 24);
}
