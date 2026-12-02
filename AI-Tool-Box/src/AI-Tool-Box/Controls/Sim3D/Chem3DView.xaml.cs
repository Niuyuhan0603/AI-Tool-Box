using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace AI_Tool_Box.Controls.Sim3D;

/// <summary>
/// 化学 3D 视图：把「原子拼装」的分子图或「无机配合物」构型立体化。
/// 分子图用三维力导向布局生成一个合理的立体构象；配合物按几何构型顶点摆放配体。
/// </summary>
public sealed partial class Chem3DView : UserControl
{
    private enum Mode { None, Builder, Complex }

    private Mode _mode = Mode.None;
    private IReadOnlyList<string> _elements = Array.Empty<string>();
    private IReadOnlyList<(int A, int B, int Order)> _bonds = Array.Empty<(int, int, int)>();
    private string _metal = "Co";
    private IReadOnlyList<(string Ligand, float X, float Y, float Z)> _sites = Array.Empty<(string, float, float, float)>();
    private int _seed;

    public event EventHandler<bool>? FullscreenChanged;

    public bool IsFullscreen => View.IsFullscreen;
    public void SetFullscreen(bool value) => View.SetFullscreen(value);
    public void InvalidateSurface() => View.InvalidateSurface();

    public Chem3DView()
    {
        InitializeComponent();
        View.FullscreenChanged += (_, v) => FullscreenChanged?.Invoke(this, v);
    }

    private static Color C(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);

    private static Color ElementColor(string el) => el switch
    {
        "C" => C(0x4C, 0x56, 0x6A),
        "H" => C(0xE6, 0xED, 0xF3),
        "O" => C(0xFF, 0x6B, 0x6B),
        "N" => C(0x6F, 0xA8, 0xFF),
        "S" => C(0xFF, 0xD1, 0x66),
        "P" => C(0xFF, 0x9F, 0x45),
        "F" => C(0x69, 0xDB, 0x7C),
        "Cl" => C(0x63, 0xE6, 0xBE),
        "Br" => C(0xE5, 0x99, 0xF7),
        "I" => C(0xB1, 0x97, 0xFC),
        "B" => C(0xFF, 0xA8, 0xA8),
        "Si" => C(0xA9, 0xBC, 0xC9),
        _ => C(0xA9, 0xBC, 0xC9),
    };

    // ==================== 对外接口 ====================

    /// <summary>显示「原子拼装」的分子图（元素列表 + 键列表）。</summary>
    public void SetBuilderGraph(IReadOnlyList<string> elements, IReadOnlyList<(int A, int B, int Order)> bonds)
    {
        _mode = elements.Count == 0 ? Mode.None : Mode.Builder;
        _elements = elements;
        _bonds = bonds;
        SourceText.Text = "来源：原子拼装（自己连接原子）";
        Rebuild();
    }

    /// <summary>显示「无机化学 / 配合物」选中构型（中心金属 + 各配体顶点坐标）。</summary>
    public void SetComplex(string metal, IReadOnlyList<(string Ligand, float X, float Y, float Z)> sites)
    {
        _mode = sites.Count == 0 ? Mode.None : Mode.Complex;
        _metal = metal;
        _sites = sites;
        SourceText.Text = $"来源：配合物 [{metal}…] · 配位数 {sites.Count}";
        Rebuild();
    }

    public void Clear()
    {
        _mode = Mode.None;
        View.Scene.Clear();
        View.InvalidateSurface();
        InfoText.Text = "暂无 3D 结构：请先在「原子拼装」中搭一个分子，或在「无机化学 / 配合物」中生成一个构型。";
    }

    private void OnRegenerate(object sender, RoutedEventArgs e)
    {
        _seed++;
        Rebuild();
    }

    // ==================== 重建场景 ====================

    private void Rebuild()
    {
        View.Scene.Clear();
        switch (_mode)
        {
            case Mode.Builder when _elements.Count > 0:
                BuildBuilder();
                break;
            case Mode.Complex when _sites.Count > 0:
                BuildComplex();
                break;
            default:
                InfoText.Text = "暂无 3D 结构：请先在「原子拼装」中搭一个分子，或在「无机化学 / 配合物」中生成一个构型。";
                View.InvalidateSurface();
                return;
        }
        View.Scene.UpdateBounds();
        View.ResetView();
        View.InvalidateSurface();
    }

    private void BuildBuilder()
    {
        int n = _elements.Count;
        var pos = Layout3D(n, _bonds);

        // 原子球
        for (int i = 0; i < n; i++)
        {
            string el = _elements[i];
            float r = el == "H" ? 0.26f : 0.40f;
            View.Scene.Meshes.Add(Primitives3D.Sphere(pos[i], r, ElementColor(el), 12, 18));
        }

        // 键
        foreach (var (a, b, order) in _bonds)
        {
            if (a < 0 || b < 0 || a >= n || b >= n) continue;
            AddBond(View.Scene, pos[a], pos[b], Math.Clamp(order, 1, 3), C(0x7A, 0x8A, 0x99));
        }

        InfoText.Text = $"分子图：{n} 个原子（不含氢）、{_bonds.Count} 根键。已生成一个三维立体构象，可拖动查看。";
    }

    private void BuildComplex()
    {
        int cn = _sites.Count;
        // 归一化配体方向，按统一键长摆放
        float bondLen = 2.0f;
        View.Scene.Meshes.Add(Primitives3D.Sphere(Vector3.Zero, 0.55f, MetalColor(_metal), 14, 22));

        for (int i = 0; i < cn; i++)
        {
            var (lig, x, y, z) = _sites[i];
            var v = new Vector3(x, y, z);
            if (v.LengthSquared() < 1e-6f) v = new Vector3(1, 0, 0);
            var dir = Vector3.Normalize(v);
            var site = dir * bondLen;

            AddBond(View.Scene, Vector3.Zero, site, 1, C(0x5B, 0x6B, 0x7A));
            // 配体用一个小球簇表示（按配体首元素着色）
            var color = ElementColor(LeadingElement(lig));
            View.Scene.Meshes.Add(Primitives3D.Sphere(site, 0.34f, color, 10, 16));
        }

        InfoText.Text = $"配合物 [{_metal}] 的立体构型（{cn} 配位）。可拖动查看空间取向。";
    }

    private static string LeadingElement(string ligand)
    {
        if (string.IsNullOrEmpty(ligand)) return "C";
        if (ligand.StartsWith("NH", StringComparison.OrdinalIgnoreCase)) return "N";
        if (ligand.StartsWith("OH", StringComparison.OrdinalIgnoreCase) || ligand.StartsWith("H2O", StringComparison.OrdinalIgnoreCase)) return "O";
        if (ligand.StartsWith("Cl", StringComparison.OrdinalIgnoreCase)) return "Cl";
        if (ligand.StartsWith("Br", StringComparison.OrdinalIgnoreCase)) return "Br";
        if (ligand.StartsWith("CN", StringComparison.OrdinalIgnoreCase)) return "C";
        if (ligand.StartsWith("CO", StringComparison.OrdinalIgnoreCase)) return "O";
        if (ligand.StartsWith("P", StringComparison.OrdinalIgnoreCase)) return "P";
        if (ligand.StartsWith("S", StringComparison.OrdinalIgnoreCase)) return "S";
        return ligand.Substring(0, 1).ToUpperInvariant();
    }

    private static Color MetalColor(string metal) => metal switch
    {
        "Co" => C(0x6F, 0xA8, 0xFF),
        "Cr" => C(0xB1, 0x97, 0xFC),
        "Fe" => C(0xFF, 0x9F, 0x45),
        "Pt" => C(0x9F, 0xE3, 0xF5),
        "Cu" => C(0xFF, 0xB3, 0x8A),
        "Ni" => C(0x69, 0xDB, 0x7C),
        "Zn" => C(0xA9, 0xBC, 0xC9),
        "Au" => C(0xFF, 0xD1, 0x66),
        "Ag" => C(0xDC, 0xEE, 0xF7),
        _ => C(0xCF, 0xE3, 0xEE),
    };

    // ==================== 三维力导向布局 ====================

    private Vector3[] Layout3D(int n, IReadOnlyList<(int A, int B, int Order)> bonds)
    {
        var pos = new Vector3[n];
        if (n == 0) return pos;
        if (n == 1) { pos[0] = Vector3.Zero; return pos; }

        // 初值：球面均匀分布（由序号决定，确定性）+ 轻微种子扰动
        var rnd = new Random(1234 + _seed);
        for (int i = 0; i < n; i++)
        {
            float y = n == 1 ? 0 : 1f - 2f * i / (n - 1);
            float r = MathF.Sqrt(MathF.Max(0f, 1f - y * y));
            float theta = i * 2.399963f;
            pos[i] = new Vector3(r * MathF.Cos(theta), y, r * MathF.Sin(theta)) * 2f
                     + new Vector3((float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f) * 0.4f;
        }

        const float ideal = 1.0f;
        float step = 0.15f;
        for (int iter = 0; iter < 420; iter++)
        {
            var f = new Vector3[n];
            // 排斥
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                {
                    var d = pos[i] - pos[j];
                    float dist = MathF.Max(d.Length(), 0.15f);
                    var u = d / dist;
                    var rep = u * (0.55f / (dist * dist));
                    f[i] += rep;
                    f[j] -= rep;
                }
            // 成键吸引
            foreach (var (a, b, _) in bonds)
            {
                if (a < 0 || b < 0 || a >= n || b >= n) continue;
                var d = pos[a] - pos[b];
                float dist = MathF.Max(d.Length(), 1e-4f);
                var u = d / dist;
                var att = u * ((dist - ideal) * 0.45f);
                f[a] -= att;
                f[b] += att;
            }
            for (int i = 0; i < n; i++)
                pos[i] += f[i] * step;
            step *= 0.992f;
        }

        // 归一化平均键长 → 1.3，并居中
        if (bonds.Count > 0)
        {
            float sum = 0; int cnt = 0;
            foreach (var (a, b, _) in bonds)
            {
                if (a < 0 || b < 0 || a >= n || b >= n) continue;
                sum += Vector3.Distance(pos[a], pos[b]);
                cnt++;
            }
            if (cnt > 0 && sum > 1e-4f)
            {
                float scale = 1.3f * cnt / sum;
                for (int i = 0; i < n; i++) pos[i] *= scale;
            }
        }
        var center = Vector3.Zero;
        for (int i = 0; i < n; i++) center += pos[i];
        center /= n;
        for (int i = 0; i < n; i++) pos[i] -= center;
        return pos;
    }

    // ==================== 键的几何 ====================

    private static void AddBond(Scene3D s, Vector3 p1, Vector3 p2, int order, Color color)
    {
        var delta = p2 - p1;
        float len = delta.Length();
        if (len < 1e-4f) return;
        var dir = delta / len;
        var perp = Perpendicular(dir);
        float r = 0.065f;

        void One(Vector3 offset)
        {
            var cyl = Primitives3D.Cylinder(Vector3.Zero, r, len, color, 8);
            var m = RotationFromTo(Vector3.UnitY, delta) * Matrix4x4.CreateTranslation((p1 + p2) * 0.5f + offset);
            Primitives3D.Transform(cyl, m);
            s.Meshes.Add(cyl);
        }

        if (order <= 1)
        {
            One(Vector3.Zero);
        }
        else
        {
            float off = 0.11f;
            for (int k = 0; k < order; k++)
            {
                float t = (k - (order - 1) / 2f) * off;
                One(perp * t);
            }
        }
    }

    private static Vector3 Perpendicular(Vector3 dir)
    {
        var axis = MathF.Abs(Vector3.Dot(dir, Vector3.UnitX)) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
        var p = Vector3.Cross(dir, axis);
        return p.LengthSquared() < 1e-6f ? Vector3.UnitZ : Vector3.Normalize(p);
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
    {
        Panel.MaxHeight = Math.Max(160, e.NewSize.Height - 24);
    }
}
