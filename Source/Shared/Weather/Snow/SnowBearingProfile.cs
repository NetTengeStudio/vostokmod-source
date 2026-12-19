using System;
using Vostok.Core;

namespace Vostok.Weather.Snow;

public static class SnowBearingProfile
{
    public const float VertexSpacingMetres = NodeStride * SnowTopology.NodeSpacing;
    public const int NodeStride = 4;
    public static float MaxPassableSlope => SnowTuning.MaxPassableSlope;
    public const float MinActiveBearingHeight = 0.025f;
    public static float SmoothRadiusMetres => SnowTuning.BearingSmoothRadius;
    private const float GateTaperRadius = 0.56f;
    private const float MinHeadroomClearance = 1.05f;

    public static float RawBearingThickness(float hBackVert, float hTreadVert, float activeCompaction)
    {
        if (!(hBackVert > 0) || !float.IsFinite(hBackVert + hTreadVert + activeCompaction)) return 0;
        float tread = Math.Clamp(hTreadVert, 0, hBackVert);
        return tread * SmoothStep(MinActiveBearingHeight * (1 - .5f * Math.Clamp(activeCompaction, 0, 1)), .065f, tread);
    }

    /// <summary>
    /// Extracts continuous passable bearing polyline runs within [minX, maxX] from SnowField.
    /// </summary>
    public static int ExtractRuns(
        SnowField field,
        float minX,
        float maxX,
        Span<Vec2> outPoints,
        Span<int> outRunStarts,
        Span<int> outRunCounts,
        Span<bool> outRunOneWay,
        out int runCount)
        => ExtractRuns(field, minX, maxX, outPoints, Span<float>.Empty, outRunStarts, outRunCounts, outRunOneWay,
            Span<Vec2>.Empty, Span<Vec2>.Empty, out runCount);

    /// <summary>
    /// Compatibility overload writing optional groundY per vertex.
    /// </summary>
    public static int ExtractRuns(
        SnowField field,
        float minX,
        float maxX,
        Span<Vec2> outPoints,
        Span<float> outGroundY,
        Span<int> outRunStarts,
        Span<int> outRunCounts,
        Span<bool> outRunOneWay,
        out int runCount)
        => ExtractRuns(field, minX, maxX, outPoints, outGroundY, outRunStarts, outRunCounts, outRunOneWay,
            Span<Vec2>.Empty, Span<Vec2>.Empty, out runCount);

    /// <summary>
    /// Extracts non-overlapping passable bearing runs for [minX, maxX] with exact shared boundary vertices
    /// on the global NodeStride grid and true geometric PrevVertex/NextVertex ghost vertices for Farseer ChainShape.
    /// </summary>
    public static int ExtractRuns(
        SnowField field,
        float minX,
        float maxX,
        Span<Vec2> outPoints,
        Span<float> outGroundY,
        Span<int> outRunStarts,
        Span<int> outRunCounts,
        Span<bool> outRunOneWay,
        Span<Vec2> outPrevGhosts,
        Span<Vec2> outNextGhosts,
        out int runCount,
        Span<int> outRunChains = default, Span<float> outVisibleY = default)
    {
        runCount = 0;
        if (field == null || field.Topology == null || field.Topology.Chains.Length == 0 ||
            !float.IsFinite(minX + maxX) || maxX <= minX)
            return 0;

        SnowTopology topo = field.Topology;
        float smoothRad = MathF.Max(0.12f, SnowTuning.BearingSmoothRadius);
        Span<int> hitChains = stackalloc int[64];
        int hits = topo.QueryChainsX(minX - smoothRad - 0.5f, maxX + smoothRad + 0.5f, hitChains);
        if (hits <= 0) return 0;

        int totalWritten = 0;
        Span<float> sampleX = stackalloc float[320];
        Span<float> sampleGround = stackalloc float[320];
        Span<float> sampleBearY = stackalloc float[320];
        Span<float> sampleMaxSnowY = stackalloc float[320];
        Span<float> sampleThick = stackalloc float[320];
        Span<bool> sampleOneWay = stackalloc bool[320];
        Span<int> sampleK = stackalloc int[320];

        bool writeGround = outGroundY.Length >= outPoints.Length;
        bool writeVisible = !outVisibleY.IsEmpty && outVisibleY.Length >= outPoints.Length;
        bool writeGhosts = outPrevGhosts.Length >= outRunStarts.Length && outNextGhosts.Length >= outRunStarts.Length;

        for (int h = 0; h < hits; h++)
        {
            if (runCount >= outRunStarts.Length || totalWritten >= outPoints.Length - 4) break;
            ref readonly SnowChain ch = ref topo.Chains[hitChains[h]];
            if (ch.NodeCount < 3) continue;
            if (ch.Bounds.Right < minX || ch.Bounds.Left > maxX) continue;

            // Pad extraction window well beyond [minX, maxX] so slope clamp & toe curvature match identically across chunk seams
            float padX = MathF.Max(smoothRad + 2.4f, 3.0f);
            int kLeftPad = Math.Max(0, topo.BinarySearchChainX(in ch, minX - padX));
            int kRightPad = Math.Min(ch.NodeCount - 1, topo.BinarySearchChainX(in ch, maxX + padX));
            if (kRightPad - kLeftPad < 2) continue;

            // Snap to global NodeStride grid so adjacent non-overlapping chunks share the EXACT same split vertex!
            int kStart = (kLeftPad / NodeStride) * NodeStride;
            int count = 0;
            for (int k = kStart; k <= kRightPad && count < sampleX.Length - 1; k += NodeStride)
            {
                SampleMacroNode(field, in ch, k, out float x, out float gy, out float thick, out float maxSnowH, out bool oneWay);
                sampleX[count] = x;
                sampleGround[count] = gy;
                sampleThick[count] = thick;
                sampleBearY[count] = gy + thick;
                sampleMaxSnowY[count] = gy + maxSnowH;
                sampleOneWay[count] = oneWay;
                sampleK[count] = k;
                count++;
            }
            if (kRightPad == ch.NodeCount - 1 && count > 0 && count < sampleX.Length)
            {
                int lastK = ch.NodeCount - 1;
                float endX = topo.Nodes[ch.NodeStart + lastK].X;
                if (endX - sampleX[count - 1] >= 0.08f)
                {
                    SampleMacroNode(field, in ch, lastK, out float x, out float gy, out float thick, out float maxSnowH, out bool oneWay);
                    sampleX[count] = x;
                    sampleGround[count] = gy;
                    sampleThick[count] = thick;
                    sampleBearY[count] = gy + thick;
                    sampleMaxSnowY[count] = gy + maxSnowH;
                    sampleOneWay[count] = oneWay;
                    sampleK[count] = lastK;
                    count++;
                }
            }
            if (count < 2) continue;

            float maxSlope = Math.Clamp(SnowTuning.MaxPassableSlope, 0.20f, 0.60f);
            ClampSlopes(sampleX, sampleGround, sampleBearY, sampleThick, count, maxSlope);

            // 2. Concave toe curvature limiter (MaxToeCurvature = 0.90 m^-1) so drift-to-flat transitions never jerk HumanoidAnimController!
            float maxCurv = MathF.Max(0.15f, SnowTuning.MaxToeCurvature);
            if (count >= 3)
            {
                for (int pass = 0; pass < 4; pass++)
                {
                    for (int i = 1; i < count - 1; i++)
                    {
                        float dxL = MathF.Max(0.06f, sampleX[i] - sampleX[i - 1]);
                        float dxR = MathF.Max(0.06f, sampleX[i + 1] - sampleX[i]);
                        float dxAvg = 0.5f * (dxL + dxR);
                        float yAvg = 0.5f * (sampleBearY[i - 1] + sampleBearY[i + 1]);
                        float maxConcaveSag = 0.5f * maxCurv * dxAvg * dxAvg;
                        if (yAvg - sampleBearY[i] > maxConcaveSag)
                        {
                            float lifted = yAvg - maxConcaveSag;
                            // Never float above actual visible snow surface (HBack)
                            float ceiling = MathF.Max(sampleGround[i], sampleMaxSnowY[i]);
                            float nextY = MathF.Min(ceiling, lifted);
                            if (nextY > sampleBearY[i])
                            {
                                sampleBearY[i] = nextY;
                                sampleThick[i] = MathF.Max(0f, nextY - sampleGround[i]);
                            }
                        }
                    }
                }
                // Light 3-tap C1 smoothing on lifted snow vertices, then final strict slope bound
                float prevY = sampleBearY[0];
                for (int i = 1; i < count - 1; i++)
                {
                    float curY = sampleBearY[i];
                    if (sampleThick[i] > 0.01f)
                    {
                        float avg = 0.25f * prevY + 0.50f * curY + 0.25f * sampleBearY[i + 1];
                        float clampedY = MathF.Min(MathF.Max(sampleGround[i], sampleMaxSnowY[i]), MathF.Max(sampleGround[i], avg));
                        sampleBearY[i] = clampedY;
                        sampleThick[i] = MathF.Max(0f, clampedY - sampleGround[i]);
                    }
                    prevY = curY;
                }
                ClampSlopes(sampleX, sampleGround, sampleBearY, sampleThick, count, maxSlope);
            }

            // The visual atlas has a sample at every field column. Collision
            // decimates that grid 4:1; capping only its retained vertices can
            // bridge an entire boot/rut trough between them. Bound each coarse
            // edge by the minimum fine-column tread depth over its own span.
            // Account for changes of native floor grade under the chord.
            if (writeVisible) sampleMaxSnowY[..count].Fill(float.PositiveInfinity);
            for (int i = 0; i + 1 < count; i++)
            {
                float dx = sampleX[i + 1] - sampleX[i];
                if (!(dx > 0)) continue;
                float cap = float.PositiveInfinity, visibleCap = float.PositiveInfinity;
                for (int k = sampleK[i]; k <= sampleK[i + 1]; k++)
                {
                    int n = ch.NodeStart + k;
                    ref readonly var node = ref topo.Nodes[n];
                    float t = (node.X - sampleX[i]) / dx;
                    float chordGround = sampleGround[i] + (sampleGround[i + 1] - sampleGround[i]) * t;
                    bool supported = field.Supported(n);
                    float cover = supported ? field.BearingDepth(n) : 0f;
                    float offset = node.GroundY - chordGround;
                    cap = MathF.Min(cap, cover + offset);
                    if (writeVisible)
                        visibleCap = MathF.Min(visibleCap, (supported ? field.GeometryTread(n) * node.InvNormalY : 0f) + offset);
                }
                for (int j = i; j <= i + 1; j++)
                {
                    if (writeVisible) sampleMaxSnowY[j] = MathF.Min(sampleMaxSnowY[j], sampleGround[j] + visibleCap);
                    sampleBearY[j] = MathF.Min(sampleBearY[j], sampleGround[j] + cap);
                    sampleThick[j] = MathF.Max(0f, sampleBearY[j] - sampleGround[j]);
                }
            }
            ClampSlopes(sampleX, sampleGround, sampleBearY, sampleThick, count, maxSlope);

            // Compute exact non-overlapping chunk boundary indices [chunkLo .. chunkHi]:
            // Bucket b ends at the FIRST sample index with sampleX >= maxX; Bucket b+1 starts at the FIRST sample index with sampleX >= minX (= prev maxX)!
            // Thus Chunk b ends on the EXACT same vertex index that Chunk b+1 begins on -> ZERO overlap, ZERO gap!
            int chunkLo = 0;
            while (chunkLo < count - 1 && sampleX[chunkLo] < minX) chunkLo++;
            if (chunkLo > 0 && sampleX[chunkLo] > minX && sampleX[chunkLo - 1] >= minX - 1e-4f) chunkLo--;

            int chunkHi = count - 1;
            while (chunkHi > 0 && sampleX[chunkHi - 1] >= maxX) chunkHi--;
            if (chunkHi <= chunkLo) continue;

            // Emit contiguous active runs intersecting [chunkLo .. chunkHi]
            int idx = 0;
            while (idx < count)
            {
                while (idx < count && sampleThick[idx] < MinActiveBearingHeight) idx++;
                if (idx >= count) break;

                int runEnd = idx;
                while (runEnd + 1 < count && sampleThick[runEnd + 1] >= MinActiveBearingHeight) runEnd++;

                // Include one ground anchor on each end of the physical snow run
                int fullStart = Math.Max(0, idx - 1);
                int fullEnd = Math.Min(count - 1, runEnd + 1);
                idx = runEnd + 1;

                // Clip strictly to this chunk's non-overlapping vertex span [chunkLo .. chunkHi]
                int emitStart = Math.Max(fullStart, chunkLo);
                int emitEnd = Math.Min(fullEnd, chunkHi);
                if (emitEnd <= emitStart) continue;

                int rawLen = emitEnd - emitStart + 1;
                if (rawLen < 2) continue;

                int needed = rawLen == 2 ? 3 : rawLen;
                if (runCount >= outRunStarts.Length || totalWritten + needed > outPoints.Length) break;

                int writeStart = totalWritten;
                bool anyOneWay = false;
                if (rawLen == 2)
                {
                    Vec2 p0 = MakeAnchorPoint(sampleX[emitStart], sampleGround[emitStart], sampleBearY[emitStart], sampleThick[emitStart]);
                    Vec2 p1 = MakeAnchorPoint(sampleX[emitEnd], sampleGround[emitEnd], sampleBearY[emitEnd], sampleThick[emitEnd]);
                    if (p1.X - p0.X < 0.06f) continue;
                    Vec2 pm = new(0.5f * (p0.X + p1.X), 0.5f * (p0.Y + p1.Y));
                    float g0 = sampleGround[emitStart], g1 = sampleGround[emitEnd], gm = 0.5f * (g0 + g1);
                    if (writeVisible)
                    {
                        float a = sampleMaxSnowY[emitStart], b = sampleMaxSnowY[emitEnd];
                        outVisibleY[totalWritten] = a; outVisibleY[totalWritten + 1] = .5f * (a + b);
                        outVisibleY[totalWritten + 2] = b;
                    }
                    if (writeGround) outGroundY[totalWritten] = g0;
                    outPoints[totalWritten++] = p0;
                    if (writeGround) outGroundY[totalWritten] = gm;
                    outPoints[totalWritten++] = pm;
                    if (writeGround) outGroundY[totalWritten] = g1;
                    outPoints[totalWritten++] = p1;
                    anyOneWay = sampleOneWay[emitStart] || sampleOneWay[emitEnd];
                }
                else
                {
                    for (int i = emitStart; i <= emitEnd; i++)
                    {
                        Vec2 pt = MakeAnchorPoint(sampleX[i], sampleGround[i], sampleBearY[i], sampleThick[i]);
                        if (totalWritten > writeStart && pt.X - outPoints[totalWritten - 1].X < 0.04f)
                            continue;
                        if (writeVisible) outVisibleY[totalWritten] = sampleMaxSnowY[i];
                        if (writeGround) outGroundY[totalWritten] = sampleGround[i];
                        outPoints[totalWritten++] = pt;
                        if (sampleOneWay[i]) anyOneWay = true;
                    }
                    int writtenHere = totalWritten - writeStart;
                    if (writtenHere == 2)
                    {
                        Vec2 a = outPoints[writeStart];
                        Vec2 b = outPoints[writeStart + 1];
                        if (b.X - a.X < 0.06f) { totalWritten = writeStart; continue; }
                        float ga = writeGround ? outGroundY[writeStart] : a.Y;
                        float gb = writeGround ? outGroundY[writeStart + 1] : b.Y;
                        if (writeVisible)
                        {
                            float capB = outVisibleY[writeStart + 1];
                            outVisibleY[writeStart + 1] = .5f * (outVisibleY[writeStart] + capB);
                            outVisibleY[totalWritten] = capB;
                        }
                        if (writeGround) outGroundY[writeStart + 1] = 0.5f * (ga + gb);
                        outPoints[writeStart + 1] = new Vec2(0.5f * (a.X + b.X), 0.5f * (a.Y + b.Y));
                        if (writeGround) outGroundY[totalWritten] = gb;
                        outPoints[totalWritten++] = b;
                    }
                    else if (writtenHere < 2)
                    {
                        totalWritten = writeStart;
                        continue;
                    }
                }

                // Extend Wall endpoints horizontally +0.18m into abutting vertical walls so climbing tall wall drifts never slips behind the chain
                bool leftAtWall = ch.LeftEnd == SnowEndKind.Wall && sampleK[emitStart] == 0 && sampleThick[emitStart] >= MinActiveBearingHeight;
                bool rightAtWall = ch.RightEnd == SnowEndKind.Wall && sampleK[emitEnd] == ch.NodeCount - 1 && sampleThick[emitEnd] >= MinActiveBearingHeight;
                if (leftAtWall)
                {
                    Vec2 first = outPoints[writeStart];
                    outPoints[writeStart] = new Vec2(first.X - 0.18f, first.Y);
                }
                if (rightAtWall)
                {
                    Vec2 last = outPoints[totalWritten - 1];
                    outPoints[totalWritten - 1] = new Vec2(last.X + 0.18f, last.Y);
                }

                if (writeGhosts)
                {
                    Vec2 pFirst = outPoints[writeStart];
                    Vec2 pSecond = outPoints[writeStart + 1];
                    Vec2 pPrevLast = outPoints[totalWritten - 2];
                    Vec2 pLast = outPoints[totalWritten - 1];

                    Vec2 prevGhost = (!leftAtWall && emitStart > fullStart)
                        ? MakeAnchorPoint(sampleX[emitStart - 1], sampleGround[emitStart - 1], sampleBearY[emitStart - 1], sampleThick[emitStart - 1])
                        : pFirst + (pFirst - pSecond);
                    Vec2 nextGhost = (!rightAtWall && emitEnd < fullEnd)
                        ? MakeAnchorPoint(sampleX[emitEnd + 1], sampleGround[emitEnd + 1], sampleBearY[emitEnd + 1], sampleThick[emitEnd + 1])
                        : pLast + (pLast - pPrevLast);

                    outPrevGhosts[runCount] = prevGhost;
                    outNextGhosts[runCount] = nextGhost;
                }

                outRunStarts[runCount] = writeStart;
                outRunCounts[runCount] = totalWritten - writeStart;
                outRunOneWay[runCount] = anyOneWay;
                if ((uint)runCount < (uint)outRunChains.Length) outRunChains[runCount] = ch.Id;
                runCount++;
            }
        }

        return totalWritten;
    }

    /// <summary>
    /// Evaluates the exact macro-smoothed, slope-clamped, toe-limited bearing Y (station-local metres)
    /// directly beneath point (x, refY) for diagnostics, crouch-guard, and telemetry.
    /// </summary>
    public static bool TrySampleBearingAt(SnowField field, float x, float refY, out float bearingY, out float groundY, out float bearingThick)
    {
        bearingY = groundY = bearingThick = 0f;
        if (field == null || !float.IsFinite(x + refY)) return false;

        Span<Vec2> pts = stackalloc Vec2[128];
        Span<float> gYs = stackalloc float[128];
        Span<int> starts = stackalloc int[16];
        Span<int> counts = stackalloc int[16];
        Span<bool> oneWays = stackalloc bool[16];
        int written = ExtractRuns(field, x - 1.4f, x + 1.4f, pts, gYs, starts, counts, oneWays, out int runCount);
        if (written <= 0 || runCount <= 0) return false;

        float bestScore = float.PositiveInfinity;
        bool found = false;
        for (int r = 0; r < runCount; r++)
        {
            int st = starts[r];
            int cnt = counts[r];
            for (int i = 0; i < cnt - 1; i++)
            {
                Vec2 a = pts[st + i];
                Vec2 b = pts[st + i + 1];
                if (x < a.X - 0.02f || x > b.X + 0.02f) continue;
                float span = MathF.Max(1e-4f, b.X - a.X);
                float t = Math.Clamp((x - a.X) / span, 0f, 1f);
                float by = a.Y + (b.Y - a.Y) * t;
                float gy = gYs[st + i] + (gYs[st + i + 1] - gYs[st + i]) * t;
                float dy = MathF.Abs(refY - by);
                if (dy < bestScore && refY >= gy - 0.45f && refY <= by + 1.85f)
                {
                    bestScore = dy;
                    bearingY = by;
                    groundY = gy;
                    bearingThick = MathF.Max(0f, by - gy);
                    found = true;
                }
            }
        }
        return found;
    }

    private static void ClampSlopes(Span<float> x, Span<float> ground, Span<float> bearY, Span<float> thick, int count, float maxSlope)
    {
        for (int i = 1; i < count; i++)
        {
            float dx = MathF.Max(0.04f, x[i] - x[i - 1]);
            float maxAllowedY = bearY[i - 1] + MathF.Max(ground[i] - ground[i - 1], maxSlope * dx);
            if (bearY[i] > maxAllowedY && bearY[i] > ground[i])
            {
                bearY[i] = MathF.Max(ground[i], maxAllowedY);
                thick[i] = MathF.Max(0f, bearY[i] - ground[i]);
            }
        }
        for (int i = count - 2; i >= 0; i--)
        {
            float dx = MathF.Max(0.04f, x[i + 1] - x[i]);
            float maxAllowedY = bearY[i + 1] + MathF.Max(ground[i] - ground[i + 1], maxSlope * dx);
            if (bearY[i] > maxAllowedY && bearY[i] > ground[i])
            {
                bearY[i] = MathF.Max(ground[i], maxAllowedY);
                thick[i] = MathF.Max(0f, bearY[i] - ground[i]);
            }
        }
    }

    private static Vec2 MakeAnchorPoint(float x, float groundY, float bearY, float thick)
    {
        // Ramp endpoint vertices sit flush/slightly tucked into solid ground (zero toe-stub lip)
        float y = thick < MinActiveBearingHeight ? MathF.Min(bearY, groundY - 0.01f) : bearY;
        return new Vec2(x, y);
    }

    private static void SampleMacroNode(
        SnowField field, in SnowChain ch, int localK,
        out float x, out float groundY, out float bearingThick, out float maxSnowVert, out bool oneWay)
    {
        SnowTopology topo = field.Topology;
        int cStart = ch.NodeStart;
        int cCount = ch.NodeCount;
        int idx = cStart + localK;
        ref readonly SnowTopologyNode center = ref topo.Nodes[idx];

        x = center.X;
        groundY = center.GroundY;
        oneWay = center.OneWay;
        maxSnowVert = 0f;

        if (!field.Supported(idx))
        {
            bearingThick = 0f;
            return;
        }

        float smoothRadius = MathF.Max(0.12f, SnowTuning.BearingSmoothRadius);
        int halfWindow = Math.Max(2, (int)MathF.Ceiling(smoothRadius / SnowTopology.NodeSpacing));
        int lo = Math.Max(0, localK - halfWindow);
        int hi = Math.Min(cCount - 1, localK + halfWindow);

        float sumBear = 0f;
        float sumW = 0f;
        float gateMask = 1f;

        for (int j = lo; j <= hi; j++)
        {
            int nIdx = cStart + j;
            ref readonly SnowTopologyNode nd = ref topo.Nodes[nIdx];
            float dist = MathF.Abs(nd.X - x);
            if (nd.IsGate && !field.Supported(nIdx) && dist < GateTaperRadius)
            {
                float g = SmoothStep(0.08f, GateTaperRadius, dist);
                if (g < gateMask) gateMask = g;
            }
            float w = 1f - dist / (smoothRadius + 0.04f);
            if (w <= 0f) continue;

            float invNy = nd.InvNormalY;
            float hb = field.Supported(nIdx) ? field.VisualBack(nIdx) * invNy : 0f;
            float ht = field.Supported(nIdx) ? field.BearingDepth(nIdx) : 0f;
            float ac = field.CompactionAt(nIdx);
            float rawBear = RawBearingThickness(hb, ht, ac);
            sumBear += rawBear * w;
            sumW += w;
        }

        float bearMacro = sumW > 1e-5f ? sumBear / sumW : 0f;
        maxSnowVert = field.BearingDepth(idx);

        // Only a real opening interrupts the bearing profile.
        float effGateMask = gateMask;
        float maxThick = MathF.Max(0f, maxSnowVert);
        float thick = Math.Clamp(bearMacro * effGateMask, 0f, maxThick);

        float clr = float.IsFinite(center.Clearance) ? center.Clearance : 10f;
        if (clr < MinHeadroomClearance + thick)
        {
            float maxHeadroomThick = MathF.Max(0f, clr - MinHeadroomClearance);
            thick = MathF.Min(thick, maxHeadroomThick);
        }

        bearingThick = MathF.Max(0f, thick);
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / MathF.Max(1e-5f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
