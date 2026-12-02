using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.UI;

namespace AI_Tool_Box.Controls.Sim3D;

/// <summary>带颜色的三角面。</summary>
public struct Tri
{
    public int A, B, C;
    public Color Color;
}

/// <summary>带颜色与线宽的线段。</summary>
public struct Seg
{
    public int A, B;
    public Color Color;
    public float Thickness;
}

/// <summary>一个网格：顶点 + 三角面 + 线段。所有坐标都在世界坐标系（建模时已烘焙）。</summary>
public sealed class Mesh3D
{
    public readonly List<Vector3> Vertices = new();
    public readonly List<Tri> Triangles = new();
    public readonly List<Seg> Lines = new();

    public int Add(Vector3 p)
    {
        Vertices.Add(p);
        return Vertices.Count - 1;
    }

    public void Face(int a, int b, int c, Color color) => Triangles.Add(new Tri { A = a, B = b, C = c, Color = color });

    public void Quad(int a, int b, int c, int d, Color color)
    {
        Face(a, b, c, color);
        Face(a, c, d, color);
    }

    public void Line(int a, int b, Color color, float thickness = 1.4f) =>
        Lines.Add(new Seg { A = a, B = b, Color = color, Thickness = thickness });
}

/// <summary>一个 3D 场景：若干网格，附带包围盒（用于自动取景）。</summary>
public sealed class Scene3D
{
    public readonly List<Mesh3D> Meshes = new();
    public Vector3 Min, Max;
    public bool HasBounds;

    public Mesh3D Create()
    {
        var m = new Mesh3D();
        Meshes.Add(m);
        return m;
    }

    public void Clear()
    {
        Meshes.Clear();
        HasBounds = false;
        Min = Vector3.Zero;
        Max = Vector3.Zero;
    }

    public Vector3 Center => (Min + Max) * 0.5f;

    public float Radius => HasBounds ? MathF.Max(0.5f, (Max - Min).Length() * 0.5f) : 1f;

    /// <summary>重新计算包围盒（重建场景后调用）。</summary>
    public void UpdateBounds()
    {
        HasBounds = false;
        foreach (var m in Meshes)
        {
            foreach (var v in m.Vertices)
            {
                if (!HasBounds)
                {
                    Min = Max = v;
                    HasBounds = true;
                }
                else
                {
                    Min = Vector3.Min(Min, v);
                    Max = Vector3.Max(Max, v);
                }
            }
        }
    }
}

/// <summary>常用立体几何图形工厂（球 / 圆柱 / 圆锥 / 棱柱 / 棱锥 / 圆环 / 长方体 / 正多面体 / 参数曲面）。</summary>
public static class Primitives3D
{
    /// <summary>球体。</summary>
    public static Mesh3D Sphere(Vector3 center, float radius, Color color, int stacks = 14, int slices = 22)
    {
        var m = new Mesh3D();
        var idx = new int[stacks + 1, slices + 1];
        for (int i = 0; i <= stacks; i++)
        {
            float phi = MathF.PI * i / stacks;
            float y = MathF.Cos(phi) * radius;
            float rr = MathF.Sin(phi) * radius;
            for (int j = 0; j <= slices; j++)
            {
                float theta = 2f * MathF.PI * j / slices;
                idx[i, j] = m.Add(center + new Vector3(rr * MathF.Cos(theta), y, rr * MathF.Sin(theta)));
            }
        }
        for (int i = 0; i < stacks; i++)
            for (int j = 0; j < slices; j++)
                m.Quad(idx[i, j], idx[i + 1, j], idx[i + 1, j + 1], idx[i, j + 1], color);
        return m;
    }

    /// <summary>沿 Y 轴的圆柱（底面在下）。</summary>
    public static Mesh3D Cylinder(Vector3 center, float radius, float height, Color side, int segments = 32, Color? cap = null)
    {
        var m = new Mesh3D();
        float y0 = center.Y - height * 0.5f, y1 = center.Y + height * 0.5f;
        var bottom = new int[segments];
        var top = new int[segments];
        for (int j = 0; j < segments; j++)
        {
            float t = 2f * MathF.PI * j / segments;
            float x = MathF.Cos(t) * radius, z = MathF.Sin(t) * radius;
            bottom[j] = m.Add(new Vector3(center.X + x, y0, center.Z + z));
            top[j] = m.Add(new Vector3(center.X + x, y1, center.Z + z));
        }
        int bc = m.Add(new Vector3(center.X, y0, center.Z));
        int tc = m.Add(new Vector3(center.X, y1, center.Z));
        Color cc = cap ?? side;
        for (int j = 0; j < segments; j++)
        {
            int k = (j + 1) % segments;
            m.Quad(bottom[j], bottom[k], top[k], top[j], side);
            m.Face(bc, bottom[k], bottom[j], cc);
            m.Face(tc, top[j], top[k], cc);
        }
        return m;
    }

    /// <summary>底面在 baseCenter 的圆锥（沿 +Y）。</summary>
    public static Mesh3D Cone(Vector3 baseCenter, float radius, float height, Color side, int segments = 32)
    {
        var m = new Mesh3D();
        var ring = new int[segments];
        for (int j = 0; j < segments; j++)
        {
            float t = 2f * MathF.PI * j / segments;
            ring[j] = m.Add(baseCenter + new Vector3(MathF.Cos(t) * radius, 0f, MathF.Sin(t) * radius));
        }
        int apex = m.Add(baseCenter + new Vector3(0f, height, 0f));
        int bc = m.Add(baseCenter);
        for (int j = 0; j < segments; j++)
        {
            int k = (j + 1) % segments;
            m.Face(ring[j], ring[k], apex, side);
            m.Face(bc, ring[k], ring[j], side);
        }
        return m;
    }

    /// <summary>正 n 棱柱。</summary>
    public static Mesh3D Prism(Vector3 center, float radius, float height, int sides, Color side, Color? cap = null)
    {
        return Cylinder(center, radius, height, side, Math.Max(3, sides), cap);
    }

    /// <summary>正 n 棱锥。</summary>
    public static Mesh3D Pyramid(Vector3 center, float radius, float height, int sides, Color side)
    {
        return Cone(center - new Vector3(0f, height * 0.5f, 0f), radius, height, side, Math.Max(3, sides));
    }

    /// <summary>圆环（在 XZ 平面，主轴 Y）。</summary>
    public static Mesh3D Torus(Vector3 center, float major, float minor, Color color, int majorSeg = 24, int minorSeg = 12)
    {
        var m = new Mesh3D();
        var idx = new int[majorSeg, minorSeg];
        for (int i = 0; i < majorSeg; i++)
        {
            float u = 2f * MathF.PI * i / majorSeg;
            var dir = new Vector3(MathF.Cos(u), 0f, MathF.Sin(u));
            var ringCenter = center + dir * major;
            for (int j = 0; j < minorSeg; j++)
            {
                float v = 2f * MathF.PI * j / minorSeg;
                var p = ringCenter + dir * (MathF.Cos(v) * minor) + new Vector3(0f, MathF.Sin(v) * minor, 0f);
                idx[i, j] = m.Add(p);
            }
        }
        for (int i = 0; i < majorSeg; i++)
            for (int j = 0; j < minorSeg; j++)
            {
                int i2 = (i + 1) % majorSeg, j2 = (j + 1) % minorSeg;
                m.Quad(idx[i, j], idx[i2, j], idx[i2, j2], idx[i, j2], color);
            }
        return m;
    }

    /// <summary>长方体（轴对齐）。</summary>
    public static Mesh3D Box(Vector3 center, Vector3 size, Color color)
    {
        var m = new Mesh3D();
        var h = size * 0.5f;
        int[] v =
        {
            m.Add(center + new Vector3(-h.X, -h.Y, -h.Z)),
            m.Add(center + new Vector3(h.X, -h.Y, -h.Z)),
            m.Add(center + new Vector3(h.X, h.Y, -h.Z)),
            m.Add(center + new Vector3(-h.X, h.Y, -h.Z)),
            m.Add(center + new Vector3(-h.X, -h.Y, h.Z)),
            m.Add(center + new Vector3(h.X, -h.Y, h.Z)),
            m.Add(center + new Vector3(h.X, h.Y, h.Z)),
            m.Add(center + new Vector3(-h.X, h.Y, h.Z)),
        };
        m.Quad(v[0], v[1], v[2], v[3], color); // 后
        m.Quad(v[4], v[7], v[6], v[5], color); // 前
        m.Quad(v[0], v[4], v[5], v[1], color); // 下
        m.Quad(v[3], v[2], v[6], v[7], color); // 上
        m.Quad(v[0], v[3], v[7], v[4], color); // 左
        m.Quad(v[1], v[5], v[6], v[2], color); // 右
        return m;
    }

    /// <summary>正四面体。</summary>
    public static Mesh3D Tetrahedron(Vector3 center, float radius, Color color)
    {
        var m = new Mesh3D();
        var v = new[]
        {
            new Vector3(1, 1, 1),
            new Vector3(1, -1, -1),
            new Vector3(-1, 1, -1),
            new Vector3(-1, -1, 1),
        };
        var ids = new int[4];
        for (int i = 0; i < 4; i++) ids[i] = m.Add(center + Vector3.Normalize(v[i]) * radius);
        m.Face(ids[0], ids[1], ids[2], color);
        m.Face(ids[0], ids[3], ids[1], color);
        m.Face(ids[0], ids[2], ids[3], color);
        m.Face(ids[1], ids[3], ids[2], color);
        return m;
    }

    /// <summary>正八面体。</summary>
    public static Mesh3D Octahedron(Vector3 center, float radius, Color color)
    {
        var m = new Mesh3D();
        int px = m.Add(center + new Vector3(radius, 0, 0));
        int nx = m.Add(center + new Vector3(-radius, 0, 0));
        int py = m.Add(center + new Vector3(0, radius, 0));
        int ny = m.Add(center + new Vector3(0, -radius, 0));
        int pz = m.Add(center + new Vector3(0, 0, radius));
        int nz = m.Add(center + new Vector3(0, 0, -radius));
        void F(int a, int b, int c) => m.Face(a, b, c, color);
        F(py, pz, px); F(py, px, nz); F(py, nz, nx); F(py, nx, pz);
        F(ny, px, pz); F(ny, nz, px); F(ny, nx, nz); F(ny, pz, nx);
        return m;
    }

    /// <summary>参数曲面：f(u,v) → 世界坐标，按法线朝向做简单光照着色。</summary>
    public static Mesh3D Surface(Func<float, float, Vector3> f, float u0, float u1, float v0, float v1,
        int nu, int nv, Color color)
    {
        var m = new Mesh3D();
        var idx = new int[nu + 1, nv + 1];
        for (int i = 0; i <= nu; i++)
        {
            float u = u0 + (u1 - u0) * i / nu;
            for (int j = 0; j <= nv; j++)
            {
                float v = v0 + (v1 - v0) * j / nv;
                idx[i, j] = m.Add(f(u, v));
            }
        }
        for (int i = 0; i < nu; i++)
            for (int j = 0; j < nv; j++)
                m.Quad(idx[i, j], idx[i + 1, j], idx[i + 1, j + 1], idx[i, j + 1], color);
        return m;
    }

    /// <summary>地面网格（XZ 平面），范围 [-half, half]，间距 step。</summary>
    public static Mesh3D Grid(int half, float step, Color color)
    {
        var m = new Mesh3D();
        float ext = half * step;
        for (int i = -half; i <= half; i++)
        {
            float p = i * step;
            var c = i == 0 ? Color.FromArgb(150, color.R, color.G, color.B) : color;
            m.Line(m.Add(new Vector3(p, 0f, -ext)), m.Add(new Vector3(p, 0f, ext)), c, 1f);
            m.Line(m.Add(new Vector3(-ext, 0f, p)), m.Add(new Vector3(ext, 0f, p)), c, 1f);
        }
        return m;
    }

    /// <summary>坐标轴（X 红 / Y 绿 / Z 蓝），带箭头。</summary>
    public static Mesh3D Axes(float length)
    {
        var m = new Mesh3D();
        var x = Color.FromArgb(255, 232, 86, 86);
        var y = Color.FromArgb(255, 106, 205, 120);
        var z = Color.FromArgb(255, 90, 150, 232);
        var o = m.Add(Vector3.Zero);
        m.Line(o, m.Add(new Vector3(length, 0, 0)), x, 2f);
        m.Line(o, m.Add(new Vector3(0, length, 0)), y, 2f);
        m.Line(o, m.Add(new Vector3(0, 0, length)), z, 2f);
        // 箭头（小圆锥）
        AddArrowHead(m, new Vector3(length, 0, 0), Vector3.UnitX, x);
        AddArrowHead(m, new Vector3(0, length, 0), Vector3.UnitY, y);
        AddArrowHead(m, new Vector3(0, 0, length), Vector3.UnitZ, z);
        return m;
    }

    private static void AddArrowHead(Mesh3D m, Vector3 tip, Vector3 dir, Color color)
    {
        float r = 0.09f * tip.Length();
        float h = 0.28f * tip.Length();
        var baseC = tip - dir * h;
        var up = MathF.Abs(dir.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY;
        var e1 = Vector3.Normalize(Vector3.Cross(dir, up));
        var e2 = Vector3.Normalize(Vector3.Cross(dir, e1));
        const int seg = 12;
        var ring = new int[seg];
        for (int i = 0; i < seg; i++)
        {
            float t = 2f * MathF.PI * i / seg;
            ring[i] = m.Add(baseC + (e1 * MathF.Cos(t) + e2 * MathF.Sin(t)) * r);
        }
        int apex = m.Add(tip);
        int bc = m.Add(baseC);
        for (int i = 0; i < seg; i++)
        {
            int k = (i + 1) % seg;
            m.Face(ring[i], ring[k], apex, color);
            m.Face(bc, ring[k], ring[i], color);
        }
    }

    /// <summary>把网格绕 pivot 旋转（列主序 Matrix4x4 直接作用于点）。</summary>
    public static void Transform(Mesh3D m, Matrix4x4 matrix)
    {
        for (int i = 0; i < m.Vertices.Count; i++)
            m.Vertices[i] = Vector3.Transform(m.Vertices[i], matrix);
    }
}
