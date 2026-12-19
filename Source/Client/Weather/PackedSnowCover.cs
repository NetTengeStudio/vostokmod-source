using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics.PackedVector;

namespace Vostok.Weather;

/// <summary>Logical profile of the baked ChainCover effect before raster bevel, noise and coverage.</summary>
internal readonly record struct PackedSnowCover(float GroundY, float BackY, float TreadY, float FrontY, float FrontMask)
{
    // Keep shader operation order and its constants. In particular evaluate
    // from the packed channels, not a second spline of already blended knots.
    internal static PackedSnowCover Sample(float x, in SnowChainVertex vertex,
        ReadOnlySpan<HalfVector4> heights, ReadOnlySpan<HalfVector4> state, float frontLipRatio)
    {
        Vector4 segment = vertex.SegOriginAndTangent, atlas = vertex.SegRangeAndAtlas;
        float u = Math.Clamp((x - segment.X) * (1f / MathF.Max(.002f, segment.Z)), 0f, atlas.X);
        float node = atlas.Y + u * atlas.Z;
        float integral = MathF.Floor(node), f = node - integral;
        int column = (int)integral + SnowProfileAtlas.PadTexels;
        int last = heights.Length - 1;
        int i0 = Math.Clamp(column, 0, last), i1 = Math.Clamp(column + 1, 0, last);
        Vector4 a = heights[Math.Clamp(column - 1, 0, last)].ToVector4();
        Vector4 b = heights[i0].ToVector4(), c = heights[i1].ToVector4();
        Vector4 d = heights[Math.Clamp(column + 2, 0, last)].ToVector4();
        float back = Hermite(a.X, b.X, c.X, d.X, f), tread = Hermite(a.Y, b.Y, c.Y, d.Y, f);
        float ground = segment.Y + u * segment.W;
        float front = back - (1f - frontLipRatio) * MathF.Max(0f, back - tread);
        float mask0 = state[i0].ToVector4().Y, mask1 = state[i1].ToVector4().Y;
        float mask = Math.Clamp(mask0 + f * (mask1 - mask0), 0f, 1f);
        return new PackedSnowCover(ground, ground + back, ground + tread, ground + front, mask);
    }

    private static float Hermite(float a, float b, float c, float d, float f)
    {
        float delta = c - b;
        float m0 = Tangent(b - a, delta), m1 = Tangent(d - c, delta);
        float cubic = m0 + m1 - 2f * delta;
        float quad = delta - m0 - cubic;
        return b + f * (m0 + f * (quad + f * cubic));
    }

    private static float Tangent(float span, float centre)
    {
        if (span * centre < 1e-8f) return 0f;
        float a = MathF.Abs(span), b = MathF.Abs(centre);
        return (centre >= 0f ? 1f : -1f) * MathF.Min(1.5f * MathF.Min(a, b), .5f * (a + b));
    }
}
