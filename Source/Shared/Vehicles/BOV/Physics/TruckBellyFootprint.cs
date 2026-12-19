using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

// Ground view of an authored length and out-of-plane width. The same
// yaw terms are used by the chassis polygons, tyre gauge and belly strips.
internal readonly struct TruckGroundProjection
{
    internal readonly float Along, Across;

    internal TruckGroundProjection(float absoluteCosine)
    {
        Along = Math.Clamp(absoluteCosine, 0f, 1f);
        Across = MathF.Sqrt(MathF.Max(0f, 1f - Along * Along));
    }

    internal float Span(float length, float width) => Along * length + Across * width;

    // Keep the side profile convex and its fixture topology stable. Transform
    // about the authored outline's own center: this gives the exact projected
    // horizontal envelope of that outline extruded by its authored breadth.
    internal void Outline(float center, float length, float width, out float scale, out float offset)
    {
        scale = Span(length, width) / length;
        offset = center * (Along - scale);
    }
}

// Project the rectangle BETWEEN the wheel stations and inside the tyres.
// At 90 degrees its lateral breadth remains: the contact cannot vanish.
internal readonly struct TruckBellyFootprint
{
    internal readonly float Start, Span;
    private readonly float firstX, lastX, lateral, cosine;
    private readonly double shortAxis, longAxis, area;

    internal TruckBellyFootprint(float first, float last, float width, float projection)
    {
        float length = MathF.Abs(last - first);
        var planar = new TruckGroundProjection(projection);
        float a = length * planar.Along, b = width * planar.Across;
        firstX = MathF.Min(first, last); lastX = MathF.Max(first, last); lateral = b; cosine = planar.Along;
        Span = planar.Span(length, width);
        Start = (first + last) * .5f * planar.Along - Span * .5f;
        shortAxis = Math.Min(a, b); longAxis = Math.Max(a, b); area = (double)length * width;
    }

    // All longitudinal stations that can project to this strip centre.
    // In a side view this is a single point; end-on it is the full wheelbase.
    internal void SourceRange(float projectedX, out float low, out float high)
    {
        if (cosine <= 1e-6f) { low = firstX; high = lastX; return; }
        low = Math.Clamp((projectedX - lateral * .5f) / cosine, firstX, lastX);
        high = Math.Clamp((projectedX + lateral * .5f) / cosine, firstX, lastX);
    }

    internal static float Width(float bodyWidth, float tyreWidth) =>
        MathF.Min((bodyWidth - tyreWidth) * 0.44f, 0.92f);

    internal static void ClipEdge(Vector2 a, Vector2 b, float low, float high, ref float bottom)
    {
        if (b.X < a.X) (a, b) = (b, a);
        if (b.X < low || a.X > high) return;
        if (a.X == b.X) { bottom = MathF.Min(bottom, MathF.Min(a.Y, b.Y)); return; }
        float x = b.Y >= a.Y ? MathF.Max(a.X, low) : MathF.Min(b.X, high);
        bottom = MathF.Min(bottom, a.Y + (b.Y - a.Y) * ((x - a.X) / (b.X - a.X)));
    }

    // Distribution of the sum of two uniform projected coordinates. Each
    // fixed-X strip receives only the part of the footprint inside it.
    private double Fraction(double x)
    {
        if (shortAxis < 1e-7 * longAxis) return Math.Clamp(x / longAxis, 0d, 1d);
        if (x < shortAxis) return x * x / (2d * shortAxis * longAxis);
        if (x <= longAxis) return (x - .5d * shortAxis) / longAxis;
        double tail = Math.Max(0d, shortAxis + longAxis - x);
        return 1d - tail * tail / (2d * shortAxis * longAxis);
    }

    internal float StripWidth(int index, int count)
    {
        if (!(Span > 0f) || count <= 0) return 0f;
        double pitch = (shortAxis + longAxis) / count;
        return (float)(area * (Fraction((index + 1) * pitch) - Fraction(index * pitch)) / pitch);
    }
}
