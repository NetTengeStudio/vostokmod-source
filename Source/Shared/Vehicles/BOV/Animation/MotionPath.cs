using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal static class MotionPath
{
    internal static Vector2 Evaluate(ReadOnlySpan<Vector2> points, float u)
    {
        int segments = points.Length - 1;
        if (segments < 1) return points.Length == 1 ? points[0] : Vector2.Zero;
        if (u <= 0) return points[0];
        if (u >= 1) return points[^1];
        u = Math.Clamp(u, 0, 1);
        Span<float> lengths = stackalloc float[segments];
        float total = 0;
        for (int i = 0; i < segments; i++) { lengths[i] = MathF.Sqrt(Vector2.Distance(points[i], points[i + 1])); total += lengths[i]; }
        if (total <= 1e-5f) return points[0];
        float target = u * total;
        int segment = 0;
        while (segment < segments - 1 && target > lengths[segment]) { target -= lengths[segment]; segment++; }
        float local = lengths[segment] <= 1e-5f ? 0 : Math.Clamp(target / lengths[segment], 0, 1);
        Vector2 p0 = segment > 0 ? points[segment - 1] : 2 * points[0] - points[1];
        Vector2 p1 = points[segment], p2 = points[segment + 1];
        Vector2 p3 = segment + 2 < points.Length ? points[segment + 2] : 2 * p2 - p1;
        return Centripetal(p0, p1, p2, p3, local);
    }

    private static Vector2 Centripetal(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float u)
    {
        float t0 = 0;
        float t1 = t0 + Knot(p0, p1), t2 = t1 + Knot(p1, p2), t3 = t2 + Knot(p2, p3);
        float t = t1 + (t2 - t1) * u;
        Vector2 a1 = Mix(p0, p1, t0, t1, t), a2 = Mix(p1, p2, t1, t2, t), a3 = Mix(p2, p3, t2, t3, t);
        Vector2 b1 = Mix(a1, a2, t0, t2, t), b2 = Mix(a2, a3, t1, t3, t);
        return Mix(b1, b2, t1, t2, t);
    }

    private static float Knot(Vector2 a, Vector2 b) => MathF.Max(1e-4f, MathF.Pow(Vector2.DistanceSquared(a, b), .25f));

    private static Vector2 Mix(Vector2 a, Vector2 b, float ta, float tb, float t) =>
        tb - ta <= 1e-6f ? a : (tb - t) / (tb - ta) * a + (t - ta) / (tb - ta) * b;
}
