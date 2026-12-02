using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.UI;

namespace AI_Tool_Box.Controls.Sim3D;

/// <summary>
/// 自研的轻量 3D 渲染器：把场景中的三角面/线段投影到屏幕，按深度排序（画家算法）后用 Win2D 填充。
/// 无需外部 3D 引擎，纯 C# + Direct2D（Win2D）。
/// </summary>
public sealed class Renderer3D
{
    public bool ShowGrid = true;
    public bool ShowAxes = true;
    public bool ShowWireframe;

    private struct Drawable
    {
        public float Depth;
        public bool IsLine;
        public Vector2 P0, P1, P2;
        public Color Color;
        public float Thickness;
    }

    private readonly List<Drawable> _buffer = new(8192);
    private Mesh3D? _grid;
    private Mesh3D? _axes;
    private float _gridExtent = -1f;

    public void Render(CanvasDrawingSession ds, ICanvasResourceCreator rc, Scene3D scene, Camera3D cam,
        float width, float height)
    {
        ds.Clear(Color.FromArgb(255, 10, 15, 22));
        if (width < 8f || height < 8f) return;

        var mvp = cam.View * cam.Projection(width / height);
        _buffer.Clear();

        foreach (var mesh in scene.Meshes) Project(mesh, mvp, cam.NearPlane, width, height);

        float extent = scene.HasBounds ? MathF.Max(4f, scene.Radius * 2.6f) : 10f;
        if (ShowGrid || ShowAxes)
        {
            if (_grid is null || MathF.Abs(_gridExtent - extent) > extent * 0.25f)
            {
                int half = 10;
                float step = extent / half;
                _gridExtent = extent;
                _grid = Primitives3D.Grid(half, step, Color.FromArgb(46, 120, 150, 180));
                _axes = Primitives3D.Axes(extent * 0.55f);
            }
            if (ShowGrid && _grid is not null) Project(_grid, mvp, cam.NearPlane, width, height);
            if (ShowAxes && _axes is not null) Project(_axes, mvp, cam.NearPlane, width, height);
        }

        // 画家算法：远的先画
        _buffer.Sort(static (a, b) => b.Depth.CompareTo(a.Depth));

        float wire = 1f / MathF.Max(1f, cam.Distance);
        foreach (var d in _buffer)
        {
            if (d.IsLine)
            {
                ds.DrawLine(d.P0, d.P1, d.Color, d.Thickness);
            }
            else
            {
                var pts = new[] { d.P0, d.P1, d.P2 };
                using var geo = CanvasGeometry.CreatePolygon(rc, pts);
                ds.FillGeometry(geo, d.Color);
                if (ShowWireframe)
                    ds.DrawGeometry(geo, Color.FromArgb(70, 235, 245, 255), wire * 30f + 0.6f);
            }
        }
    }

    private void Project(Mesh3D mesh, Matrix4x4 mvp, float near, float width, float height)
    {
        var v = mesh.Vertices;
        int n = v.Count;
        if (n == 0) return;

        var clip = new Vector4[n];
        var screen = new Vector2[n];
        var valid = new bool[n];
        for (int i = 0; i < n; i++)
        {
            var c = Vector4.Transform(new Vector4(v[i], 1f), mvp);
            clip[i] = c;
            if (c.W > near)
            {
                float ndcX = c.X / c.W;
                float ndcY = c.Y / c.W;
                screen[i] = new Vector2((ndcX * 0.5f + 0.5f) * width, (0.5f - ndcY * 0.5f) * height);
                valid[i] = true;
            }
        }

        var light = Vector3.Normalize(new Vector3(-0.45f, 0.86f, 0.3f));
        foreach (var t in mesh.Triangles)
        {
            if (!valid[t.A] || !valid[t.B] || !valid[t.C]) continue;
            var a = v[t.A];
            var b = v[t.B];
            var c2 = v[t.C];
            var normal = Vector3.Cross(b - a, c2 - a);
            float len = normal.Length();
            if (len < 1e-9f) continue;
            normal /= len;
            float shade = 0.4f + 0.6f * MathF.Abs(Vector3.Dot(normal, light));
            _buffer.Add(new Drawable
            {
                Depth = (clip[t.A].W + clip[t.B].W + clip[t.C].W) / 3f,
                IsLine = false,
                P0 = screen[t.A],
                P1 = screen[t.B],
                P2 = screen[t.C],
                Color = Shade(t.Color, shade),
            });
        }

        foreach (var s in mesh.Lines)
        {
            if (!valid[s.A] || !valid[s.B]) continue;
            _buffer.Add(new Drawable
            {
                Depth = (clip[s.A].W + clip[s.B].W) / 2f,
                IsLine = true,
                P0 = screen[s.A],
                P1 = screen[s.B],
                Color = s.Color,
                Thickness = s.Thickness,
            });
        }
    }

    private static Color Shade(Color c, float f) => Color.FromArgb(
        c.A,
        (byte)Math.Clamp(c.R * f, 0, 255),
        (byte)Math.Clamp(c.G * f, 0, 255),
        (byte)Math.Clamp(c.B * f, 0, 255));
}
