using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal readonly struct RotorDiscFrame
{
    internal readonly Vector3 Forward, Up, Left;

    internal RotorDiscFrame(float longitudinal, float lateral)
    {
        float c = MathF.Cos(longitudinal), s = MathF.Sin(longitudinal), cl = MathF.Cos(lateral), sl = MathF.Sin(lateral);
        Forward = new(c, -s * cl, s * sl);
        Up = new(s, c * cl, -c * sl);
        Left = new(0f, sl, cl);
    }

    internal RotorDiscFrame(Vector3 axis)
    {
        Up = Vector3.Normalize(axis);
        Vector3 along = Vector3.UnitX - Up * Up.X;
        if (along.LengthSquared() < 1e-6f) along = Vector3.UnitZ - Up * Up.Z;
        Forward = Vector3.Normalize(along);
        Left = Vector3.Cross(Forward, Up);
    }

    internal Vector3 Blade(float phase, float radius) => (-Forward * MathF.Cos(phase) + Left * MathF.Sin(phase)) * radius;

    internal Matrix MeshRotation => new(Forward.X, -Forward.Y, -Forward.Z, 0f,
        -Up.X, Up.Y, Up.Z, 0f, -Left.X, Left.Y, Left.Z, 0f, 0f, 0f, 0f, 1f);
}
