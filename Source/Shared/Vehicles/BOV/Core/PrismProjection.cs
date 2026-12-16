using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class PrismProjection
{
    internal const int MaximumSourceVertices = 8, MaximumHullVertices = 16, MaximumPieces = 3;

    internal static int Project(ReadOnlySpan<Vector2> outline, float minimumDepth, float maximumDepth, float scale,
        in Matrix orientation, Span<Vector2> hull, float weldDistance = 0f)
    {
        if (outline.Length is < 3 or > MaximumSourceVertices || hull.Length < MaximumHullVertices ||
            !float.IsFinite(minimumDepth) || !float.IsFinite(maximumDepth) || !(minimumDepth < maximumDepth) ||
            !float.IsFinite(scale) || !(scale > 0f) || !float.IsFinite(weldDistance) || weldDistance < 0f) throw new ArgumentException("Invalid projected prism");
        Span<Vector2> points = stackalloc Vector2[MaximumHullVertices];
        int length = outline.Length * 2;
        for (int i = 0; i < outline.Length; i++)
        {
            Vector2 p = outline[i] * scale;
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) throw new ArgumentException("Nonfinite prism vertex");
            for (int depth = 0; depth < 2; depth++)
            {
                float z = (depth == 0 ? minimumDepth : maximumDepth) * scale;
                Vector2 projected = new(p.X * orientation.M11 + p.Y * orientation.M21 + z * orientation.M31,
                    p.X * orientation.M12 + p.Y * orientation.M22 + z * orientation.M32);
                if (!float.IsFinite(projected.X) || !float.IsFinite(projected.Y)) throw new ArgumentException("Nonfinite prism orientation");
                points[i * 2 + depth] = projected;
            }
        }
        for (int i = 1; i < length; i++)
        {
            Vector2 value = points[i];
            int j = i;
            while (j > 0 && Compare(points[j - 1], value) > 0) { points[j] = points[j - 1]; j--; }
            points[j] = value;
        }
        int unique = 0;
        for (int i = 0; i < length; i++)
            if (unique == 0 || points[i] != points[unique - 1]) points[unique++] = points[i];
        if (unique < 3) return 0;
        Span<Vector2> chain = stackalloc Vector2[MaximumHullVertices * 2];
        int count = 0;
        for (int i = 0; i < unique; i++)
        {
            while (count >= 2 && Cross(chain[count - 2], chain[count - 1], points[i]) <= 0d) count--;
            chain[count++] = points[i];
        }
        int lower = count;
        for (int i = unique - 2; i >= 0; i--)
        {
            while (count > lower && Cross(chain[count - 2], chain[count - 1], points[i]) <= 0d) count--;
            chain[count++] = points[i];
        }
        count--;
        if (count < 3) return 0;
        float weldSquared = weldDistance * weldDistance;
        for (int i = 0; count > 3 && i < count;)
        {
            if (Vector2.DistanceSquared(chain[i], chain[(i + 1) % count]) > weldSquared) { i++; continue; }
            chain[(i + 1)..count].CopyTo(chain[i..]); count--;
            if (i > 0) i--;
        }
        chain[..count].CopyTo(hull);
        return count;
    }

    internal static int Piece(ReadOnlySpan<Vector2> hull, int piece, Span<Vector2> output)
    {
        if (hull.Length is < 3 or > MaximumHullVertices || (uint)piece >= MaximumPieces || output.Length < 8)
            throw new ArgumentException("Invalid convex partition");
        int triangles = hull.Length - 2, pieces = (triangles + 5) / 6;
        if (piece >= pieces) return 0;
        int start = 1 + triangles * piece / pieces;
        int end = 1 + triangles * (piece + 1) / pieces, count = 1;
        output[0] = hull[0];
        for (int i = start; i <= end; i++) output[count++] = hull[i];
        return count;
    }

    private static int Compare(Vector2 a, Vector2 b) => a.X < b.X ? -1 : a.X > b.X ? 1 : a.Y.CompareTo(b.Y);
    private static double Cross(Vector2 a, Vector2 b, Vector2 c) =>
        ((double)b.X - a.X) * ((double)c.Y - a.Y) - ((double)b.Y - a.Y) * ((double)c.X - a.X);
}
