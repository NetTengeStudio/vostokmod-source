using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal sealed class FrameCulling
{
    private Vector4[] bounds = new Vector4[16];
    private int count;

    internal int Count => count;

    internal void Clear() => count = 0;

    internal void Add(Vector2 minimum, Vector2 maximum, float margin)
    {
        if (count == bounds.Length) Array.Resize(ref bounds, bounds.Length * 2);
        bounds[count++] = new Vector4(minimum.X - margin, minimum.Y - margin, maximum.X + margin, maximum.Y + margin);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Reaches(int index, Vector2 from, Vector2 to)
    {
        if ((uint)index >= (uint)count) return true;
        ref readonly Vector4 box = ref bounds[index];
        return Segment(box, from, to);
    }

    internal static bool Segment(in Vector4 box, Vector2 from, Vector2 to)
    {
        if (MathF.Max(from.X, to.X) < box.X || MathF.Min(from.X, to.X) > box.Z || MathF.Max(from.Y, to.Y) < box.Y || MathF.Min(from.Y, to.Y) > box.W) return false;
        float enter = 0f, exit = 1f;
        Vector2 delta = to - from;
        return Slab(from.X, delta.X, box.X, box.Z, ref enter, ref exit) && Slab(from.Y, delta.Y, box.Y, box.W, ref enter, ref exit);
    }

    internal bool Overlaps(int index, Vector2 minimum, Vector2 maximum)
    {
        if ((uint)index >= (uint)count) return true;
        ref readonly Vector4 box = ref bounds[index];
        return maximum.X >= box.X && minimum.X <= box.Z && maximum.Y >= box.Y && minimum.Y <= box.W;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ViewportReaches(in Rectangle view, Vector2 position, float radius)
    {
        if (view.IsEmpty || !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(radius) || radius < 0f) return true;
        return position.X + radius >= view.Left && position.X - radius <= view.Right &&
            position.Y - radius <= view.Y && position.Y + radius >= view.Y - view.Height;
    }

    private static bool Slab(float origin, float delta, float low, float high, ref float enter, ref float exit)
    {
        if (MathF.Abs(delta) < 1e-9f) return origin >= low && origin <= high;
        float a = (low - origin) / delta, b = (high - origin) / delta;
        if (a > b) (a, b) = (b, a);
        enter = MathF.Max(enter, a); exit = MathF.Min(exit, b);
        return enter <= exit;
    }
}
