using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class LandingSite
{
    internal static bool Fit(ReadOnlySpan<Vector2> points, out float normalY, out float unevenness)
    {
        normalY = 0; unevenness = 0;
        if (points.Length < 3) return false;
        Vector2 origin = points[0];
        double x = 0, y = 0, xx = 0, xy = 0;
        for (int i = 0; i < points.Length; i++)
        {
            Vector2 p = points[i] - origin;
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) return false;
            x += p.X; y += p.Y; xx += (double)p.X * p.X; xy += (double)p.X * p.Y;
        }
        double variance = xx - x * x / points.Length;
        double slope = variance > 1e-10 ? (xy - x * y / points.Length) / variance : 0;
        double intercept = (y - slope * x) / points.Length;
        normalY = (float)(1 / Math.Sqrt(1 + slope * slope));
        for (int i = 0; i < points.Length; i++)
        {
            Vector2 p = points[i] - origin;
            unevenness = MathF.Max(unevenness, (float)Math.Abs(p.Y - slope * p.X - intercept));
        }
        return float.IsFinite(normalY) && float.IsFinite(unevenness);
    }
}
