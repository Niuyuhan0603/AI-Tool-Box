using System;
using System.Numerics;

namespace AI_Tool_Box.Controls.Sim3D;

/// <summary>
/// 轻量 3D 相机：以 Target 为注视点做轨道旋转（鼠标拖动 / 方向键），
/// 可沿视线水平平移（WASD）与升降（空格 / Shift），滚轮缩放。纯 System.Numerics 实现。
/// </summary>
public sealed class Camera3D
{
    public Vector3 Target = Vector3.Zero;
    public float Distance = 12f;
    public float Yaw = 0.7f;    // 绕 Y 轴（弧度）
    public float Pitch = 0.42f; // 俯仰（弧度）
    public float Fov = 0.85f;
    public float NearPlane = 0.05f;
    public float FarPlane = 2000f;
    public float MinDistance = 0.2f;
    public float MaxDistance = 500f;

    /// <summary>相机（视点）世界坐标。</summary>
    public Vector3 Position
    {
        get
        {
            float cp = MathF.Cos(Pitch);
            var dir = new Vector3(MathF.Cos(Yaw) * cp, MathF.Sin(Pitch), MathF.Sin(Yaw) * cp);
            return Target + dir * Distance;
        }
    }

    public Vector3 Forward => Vector3.Normalize(Target - Position);

    public Vector3 RightVector
    {
        get
        {
            var r = Vector3.Cross(Forward, Vector3.UnitY);
            return r.LengthSquared() < 1e-6f ? Vector3.UnitX : Vector3.Normalize(r);
        }
    }

    public Matrix4x4 View => Matrix4x4.CreateLookAt(Position, Target, Vector3.UnitY);

    public Matrix4x4 Projection(float aspect) =>
        Matrix4x4.CreatePerspectiveFieldOfView(Fov, MathF.Max(aspect, 0.05f), NearPlane, FarPlane);

    public void Orbit(float dYaw, float dPitch)
    {
        Yaw += dYaw;
        Pitch = Math.Clamp(Pitch + dPitch, -1.52f, 1.52f);
    }

    public void Zoom(float factor) => Distance = Math.Clamp(Distance * factor, MinDistance, MaxDistance);

    /// <summary>沿视线水平方向（前/后）与右方向（左/右）平移注视点。</summary>
    public void PanHorizontal(float forwardAmount, float rightAmount)
    {
        var f = Forward;
        f.Y = 0f;
        if (f.LengthSquared() > 1e-6f) f = Vector3.Normalize(f);
        Target += f * forwardAmount + RightVector * rightAmount;
    }

    public void MoveVertical(float amount) => Target += Vector3.UnitY * amount;

    public void Reset(Vector3 target, float distance)
    {
        Target = target;
        Distance = Math.Clamp(distance, MinDistance, MaxDistance);
        Yaw = 0.7f;
        Pitch = 0.42f;
    }
}
