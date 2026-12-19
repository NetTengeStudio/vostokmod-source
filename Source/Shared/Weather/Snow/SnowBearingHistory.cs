using System;
using Vostok.Core;

namespace Vostok.Weather.Snow;

/// <summary>Last installed collision lines in station metres, independent of fixture identity.
/// Substrate, not chain ID, identifies a physical floor after a topology renumbering.</summary>
internal sealed class SnowBearingHistory
{
    internal const float MaxRise = .002f; // metres per native step, never per actor/rebuild
    internal const float MaxDrop = .012f;
    private const float GroundTolerance = .012f;
    private const float EpsX = .00001f;
    private Vec2[] points = Array.Empty<Vec2>();
    private float[] ground = Array.Empty<float>();
    private int[] starts = Array.Empty<int>(), counts = Array.Empty<int>();
    private int runs;

    private static float Interp(float x, Vec2 a, Vec2 b) =>
        a.Y + (b.Y - a.Y) * Math.Clamp((x - a.X) / (b.X - a.X), 0f, 1f);

    private int Segment(int start, int count, float x)
    {
        int lo = start, hi = start + count - 1;
        while (hi - lo > 1)
        {
            int m = (lo + hi) >> 1;
            if (points[m].X <= x) lo = m; else hi = m;
        }
        return lo;
    }

    private float GroundAt(int i, float x) =>
        Interp(x, new(points[i].X, ground[i]), new(points[i + 1].X, ground[i + 1]));

    internal bool TryFloor(float x, float substrate, out float y)
    {
        y = substrate;
        bool found = false;
        float best = GroundTolerance;
        for (int r = 0; r < runs; r++)
        {
            int s = starts[r], n = counts[r];
            if (n < 2 || x < points[s].X - EpsX || x > points[s + n - 1].X + EpsX) continue;
            int k = Segment(s, n, x);
            float error = MathF.Abs(GroundAt(k, x) - substrate);
            if (error > best) continue;
            float priorY = Interp(x, points[k], points[k + 1]);
            if (found && error == best && priorY >= y) continue;
            y = priorY; best = error; found = true;
        }
        return found;
    }

    // Scratch lives on the chunk, not on the hot frame. A retained knot must
    // be inside a CURRENT run, on matching substrate and more than a native
    // minimum edge length from its neighbours. Unchanged layouts allocate nothing.
    internal Vec2[] Refined = Array.Empty<Vec2>();
    internal float[] RefinedGround = Array.Empty<float>(), RefinedVisible = Array.Empty<float>();
    internal int[] RefinedStarts = Array.Empty<int>(), RefinedCounts = Array.Empty<int>();
    private float[] candidates = Array.Empty<float>();

    private bool Aligned(ReadOnlySpan<Vec2> dst, ReadOnlySpan<float> substrate,
        ReadOnlySpan<int> newStarts, ReadOnlySpan<int> newCounts, int newRuns)
    {
        if (runs != newRuns) return false;
        for (int r = 0; r < newRuns; r++)
        {
            int s = newStarts[r], n = newCounts[r];
            if (starts[r] != s || counts[r] != n) return false;
            for (int i = s; i < s+n; i++)
                if (points[i].X != dst[i].X || ground[i] != substrate[i]) return false;
        }
        return true;
    }

    private void Append(int k, Vec2 p, float g, float v)
    {
        if (Refined.Length <= k)
        {
            int n = Math.Max(32, 2 * Refined.Length);
            Array.Resize(ref Refined, n); Array.Resize(ref RefinedGround, n); Array.Resize(ref RefinedVisible, n);
        }
        Refined[k] = p; RefinedGround[k] = g; RefinedVisible[k] = v;
    }

    // The target may have removed an old valley OR a bank. Preserve interior
    // support knots while the replacement chord cannot make the transition at
    // both limits. No knot from an absent run survives a real hatch opening.
    // Once the chord fits again, the next publication uses its ordinary mesh.
    internal int Refine(ReadOnlySpan<Vec2> target, ReadOnlySpan<float> bed, ReadOnlySpan<float> visible,
        ReadOnlySpan<int> newStarts, ReadOnlySpan<int> newCounts, int newRuns, float spacing)
    {
        if (runs == 0 || Aligned(target, bed, newStarts, newCounts, newRuns)) return 0;
        if (RefinedStarts.Length < newRuns)
        {
            RefinedStarts = new int[newRuns]; RefinedCounts = new int[newRuns];
        }
        if (candidates.Length < points.Length) candidates = new float[points.Length];
        int written = 0;
        bool added = false;
        for (int r = 0; r < newRuns; r++)
        {
            int start = newStarts[r], end = start + newCounts[r], first = written;
            Append(written++, target[start], bed[start], visible[start]);
            for (int k = start + 1; k < end; k++)
            {
                Vec2 a = target[k-1], b = target[k];
                float ga = bed[k-1], gb = bed[k], va = visible[k-1], vb = visible[k];
                TryFloor(a.X, ga, out float prevA); TryFloor(b.X, gb, out float prevB);
                Vec2 appliedA = new(a.X, Advance(a.Y, prevA, va)), appliedB = new(b.X, Advance(b.Y, prevB, vb));
                int n = 0; bool needKnots = false;
                for (int j = 0; j < runs; j++)
                {
                    int s = starts[j], m = counts[j];
                    if (m < 2 || points[s].X >= b.X || points[s+m-1].X <= a.X) continue;
                    for (int i = Segment(s,m,a.X); i < s+m && points[i].X < b.X; i++)
                    {
                        float x = points[i].X;
                        if (x <= a.X + spacing || x >= b.X - spacing) continue;
                        float t = (x-a.X)/(b.X-a.X), g = ga+(gb-ga)*t;
                        if (MathF.Abs(g-ground[i]) > GroundTolerance) continue;
                        candidates[n++] = x;
                        float required = Advance(Interp(x,a,b), points[i].Y, va+(vb-va)*t);
                        // On disappearing split/merge boundaries keep the toe explicitly.
                        needKnots |= MathF.Abs(required-Interp(x,appliedA,appliedB)) > .00001f ||
                            i == s || i == s+m-1;
                    }
                }
                if (needKnots)
                {
                    candidates.AsSpan(0,n).Sort();
                    for (int j=0; j<n; j++)
                    {
                        float x=candidates[j];
                        if (x <= Refined[written-1].X + spacing) continue;
                        float t=(x-a.X)/(b.X-a.X);
                        Append(written++, new(x,Interp(x,a,b)), ga+(gb-ga)*t, va+(vb-va)*t);
                        added=true;
                    }
                }
                Append(written++, b, gb, vb);
            }
            RefinedStarts[r] = first; RefinedCounts[r] = written-first;
        }
        return added ? written : 0;
    }

    internal bool Limit(Span<Vec2> dst, ReadOnlySpan<float> substrate, ReadOnlySpan<int> newStarts,
        ReadOnlySpan<int> newCounts, int newRuns, ReadOnlySpan<float> visibleY = default)
    {
        bool aligned = Aligned(dst, substrate, newStarts, newCounts, newRuns);
        if (aligned || runs == 0)
        {
            bool pending = false;
            for (int r = 0; r < newRuns; r++)
                for (int i = newStarts[r]; i < newStarts[r] + newCounts[r]; i++)
                {
                    Vec2 p = dst[i];
                    float y = Advance(p.Y, aligned ? points[i].Y : substrate[i], visibleY.IsEmpty ? p.Y : visibleY[i]);
                    pending |= y != p.Y;
                    dst[i] = new(p.X, y);
                }
            return pending;
        }
        bool limited = false;
        for (int r = 0; r < newRuns; r++)
        {
            int start = newStarts[r], end = start + newCounts[r];
            for (int k = start; k < end; k++)
            {
                Vec2 p = dst[k];
                TryFloor(p.X, substrate[k], out float prior);
                float y = Advance(p.Y, prior, visibleY.IsEmpty ? p.Y : visibleY[k]);
                limited |= y != p.Y;
                dst[k] = new(p.X, y);
            }
            for (int k = start; k + 1 < end; k++)
            {
                Vec2 a = dst[k], b = dst[k + 1];
                float ga = substrate[k], gb = substrate[k + 1];
                int layer = -1, first = 0, last = 0;
                float best = GroundTolerance;
                for (int j = 0; j < runs; j++)
                {
                    int s = starts[j], n = counts[j];
                    if (n < 2 || a.X < points[s].X - EpsX || b.X > points[s + n - 1].X + EpsX) continue;
                    int l = Segment(s,n,a.X), h = Segment(s,n,b.X);
                    float err = MathF.Max(MathF.Abs(ga - GroundAt(l,a.X)), MathF.Abs(gb - GroundAt(h,b.X)));
                    if (err > best) continue;
                    best = err; layer = j; first = l; last = h;
                }
                if (layer < 0)
                {
                    float ya = MathF.Min(a.Y, ga + MaxRise), yb = MathF.Min(b.Y, gb + MaxRise);
                    limited |= ya < a.Y || yb < b.Y;
                    dst[k] = new(a.X, ya); dst[k + 1] = new(b.X, yb);
                    continue;
                }
                // Only nearly coincident or collinear old knots remain inside
                // a refined edge. Correct its NEAR endpoint instead of lowering
                // a distant bank for a feature too close for two Farseer vertices.
                for (int i = first + 1; i <= last && points[i].X < b.X; i++)
                {
                    float t = (points[i].X-a.X)/(b.X-a.X);
                    float excess = Interp(points[i].X,a,b) - (points[i].Y + MaxRise);
                    if (excess <= 0f) continue;
                    if (t <= .5f) a = new(a.X, a.Y-excess/(1f-t));
                    else b = new(b.X, b.Y-excess/t);
                    limited = true;
                }
                dst[k]=a; dst[k+1]=b;
            }
        }
        return limited;
    }

    // Smooth ordinary settling only inside actual visible material. A deleted
    // bank or rut rim cannot remain an invisible midair support while it decays.
    private static float Advance(float target, float prior, float visibleY) =>
        MathF.Min(visibleY, Math.Clamp(target, prior - MaxDrop, prior + MaxRise));

    internal void Remember(ReadOnlySpan<Vec2> installed, ReadOnlySpan<float> substrates,
        ReadOnlySpan<int> runStarts, ReadOnlySpan<int> runCounts)
    {
        if (points.Length < installed.Length)
        {
            points = new Vec2[Math.Max(installed.Length, Math.Max(16, 2 * points.Length))];
            ground = new float[points.Length];
        }
        if (starts.Length < runStarts.Length)
        {
            starts = new int[Math.Max(runStarts.Length, Math.Max(4, 2 * starts.Length))];
            counts = new int[starts.Length];
        }
        installed.CopyTo(points); substrates.CopyTo(ground); runStarts.CopyTo(starts); runCounts.CopyTo(counts);
        runs = runStarts.Length;
    }

    internal void Clear() => runs = 0;
}
