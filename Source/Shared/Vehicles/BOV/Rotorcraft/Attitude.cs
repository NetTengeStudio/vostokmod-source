using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct Attitude
{
    internal Vector3 Forward, Up, Left;

    internal static Attitude FacingLeft => new() { Forward = -Vector3.UnitX, Up = Vector3.UnitY, Left = -Vector3.UnitZ };

    internal static Attitude Planar(float screenTilt, float heading)
    {
        float c = MathF.Cos(screenTilt), s = MathF.Sin(screenTilt), along = MathF.Cos(heading), depth = MathF.Sin(heading);
        return new Attitude
        {
            Forward = new Vector3(-along * c, -along * s, -depth),
            Up = new Vector3(-s, c, 0f),
            Left = new Vector3(depth * c, depth * s, -along)
        };
    }

    internal static Attitude FromAngles(float screenTilt, float depthTilt, float heading)
    {
        Attitude a = FacingLeft;
        a.RotateWorld(Vector3.UnitY, -heading);
        a.RotateWorld(Vector3.UnitX, depthTilt);
        a.RotateWorld(Vector3.UnitZ, screenTilt);
        return a;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly Vector3 ToWorld(Vector3 body) => Forward * body.X + Up * body.Y + Left * body.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly Vector3 ToBody(Vector3 world) => new(Vector3.Dot(world, Forward), Vector3.Dot(world, Up), Vector3.Dot(world, Left));

    internal readonly float ScreenTilt => MathF.Atan2(-Up.X, Up.Y);

    internal readonly float DepthTilt => MathF.Asin(Math.Clamp(Up.Z, -1f, 1f));

    internal readonly float Heading
    {
        get
        {
            Attitude level = this;
            level.RotateWorld(Vector3.UnitZ, -ScreenTilt);
            level.RotateWorld(Vector3.UnitX, -level.DepthTilt);
            return MathF.Atan2(-level.Forward.Z, -level.Forward.X);
        }
    }

    internal readonly float Facing => Forward.X <= 0f ? 1f : -1f;

    internal readonly Vector3 UpError(Vector3 desired)
    {
        Vector3 axis = Vector3.Cross(Up, desired);
        float sine = axis.Length();
        float cosine = Math.Clamp(Vector3.Dot(Up, desired), -1f, 1f);
        if (sine > 1e-6f) return axis * (MathF.Atan2(sine, cosine) / sine);
        return cosine < 0f ? Forward * MathF.PI : Vector3.Zero;
    }

    internal void RotateWorld(Vector3 axis, float angle)
    {
        if (angle == 0f) return;
        Forward = Rotate(Forward, axis, angle);
        Up = Rotate(Up, axis, angle);
        Left = Rotate(Left, axis, angle);
    }

    internal void Integrate(Vector3 worldRate, float dt)
    {
        float rate = worldRate.Length();
        if (rate * dt > 1e-7f) RotateWorld(worldRate / rate, rate * dt);
        Orthonormalize();
    }

    internal void Orthonormalize()
    {
        Forward = SafeNormalize(Forward, -Vector3.UnitX);
        Left = SafeNormalize(Vector3.Cross(Forward, Up), -Vector3.UnitZ);
        Up = Vector3.Cross(Left, Forward);
    }

    internal readonly bool IsFinite => Finite(Forward) && Finite(Up) && Finite(Left);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        float length = v.Length();
        return length > 1e-6f && float.IsFinite(length) ? v / length : fallback;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 Rotate(Vector3 v, Vector3 axis, float angle)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return v * c + Vector3.Cross(axis, v) * s + axis * (Vector3.Dot(axis, v) * (1f - c));
    }
}
