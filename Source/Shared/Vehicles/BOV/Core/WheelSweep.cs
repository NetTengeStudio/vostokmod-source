using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class WheelSweep
{
    internal static bool Segment(Vector2 anchor, Vector2 up, float radius, float maximum,
        Vector2 a, Vector2 b, ref float nearest, ref Vector2 point, ref Vector2 normal)
    {
        bool found = false;
        Vector2 edge = b - a;
        float squared = edge.LengthSquared();
        if (squared > 1e-12f)
        {
            Vector2 outward = new(edge.Y, -edge.X);
            outward /= MathF.Sqrt(squared);
            float support = Vector2.Dot(outward, up);
            if (support > .2f)
            {
                float length = (Vector2.Dot(anchor - a, outward) - radius) / support;
                Vector2 contact = anchor - up * length - outward * radius;
                float along = Vector2.Dot(contact - a, edge) / squared;
                if (along >= 0 && along <= 1 && length >= -radius && length <= maximum && length < nearest)
                { nearest = length; point = contact; normal = outward; found = true; }
            }
        }
        found |= Vertex(anchor, up, radius, maximum, a, ref nearest, ref point, ref normal);
        found |= Vertex(anchor, up, radius, maximum, b, ref nearest, ref point, ref normal);
        return found;
    }

    internal static bool Vertex(Vector2 anchor, Vector2 up, float radius, float maximum,
        Vector2 vertex, ref float nearest, ref Vector2 point, ref Vector2 normal)
    {
        Vector2 relative = anchor - vertex;
        float vertical = Vector2.Dot(relative, up);
        float lateralSquared = MathF.Max(0, relative.LengthSquared() - vertical * vertical);
        float radicand = radius * radius - lateralSquared;
        if (!(radicand >= 0) || !(radius > 0)) return false;
        float height = MathF.Sqrt(radicand);
        float length = vertical - height;
        if (height <= radius * .2f || length < -radius || length > maximum || length >= nearest) return false;
        nearest = length; point = vertex; normal = (relative - up * length) / radius;
        return true;
    }
}
