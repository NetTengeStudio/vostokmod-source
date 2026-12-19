using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vostok.Core;

namespace Vostok.Weather.Snow;

public enum SnowEndKind : byte
{
    FreeEave = 0,
    Wall = 1
}

[Flags]
public enum SnowNodeFlags : byte
{
    None = 0,
    Gate = 1 << 0,
    Platform = 1 << 1,
    Stairs = 1 << 2,
    StationOwned = 1 << 3,
    Bridge = 1 << 4,
    IndoorReceiver = 1 << 5
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct SnowChainSegment
{
    public readonly Vec2 A;
    public readonly Vec2 B;
    public readonly Vec2 Normal;
    public readonly float Slope;
    public readonly int Shape;
    public readonly SnowNodeFlags Flags;
    public readonly bool IsWeldStart;

    public SnowChainSegment(Vec2 a, Vec2 b, int shape, SnowNodeFlags flags, bool isWeldStart)
    {
        A = a;
        B = b;
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        Normal = len > 1e-6f ? new Vec2(-dy / len, dx / len) : Vec2.UnitY;
        Slope = dx > 1e-6f ? dy / dx : 0f;
        Shape = shape;
        Flags = flags;
        IsWeldStart = isWeldStart;
    }

    public float LengthX => B.X - A.X;
    public float ArcLength => MathF.Sqrt((B.X - A.X) * (B.X - A.X) + (B.Y - A.Y) * (B.Y - A.Y));
}

[StructLayout(LayoutKind.Sequential)]
public struct SnowTopologyNode
{
    public float X;
    public float GroundY;
    public float NormalX;
    public float NormalY;
    public float Slope;
    public float Width;
    public float Clearance;
    public float SkyExposure;
    public bool SkyBlocked;
    public float WindExposure;
    public float SxLeft;
    public float SxRight;
    public float DistLeftEave;
    public float DistRightEave;
    public int ChainId;
    public int LocalIndex;
    public int Shape;
    public SnowNodeFlags Flags;

    public readonly bool IsGate => (Flags & SnowNodeFlags.Gate) != 0;
    public readonly bool IsPlatform => (Flags & SnowNodeFlags.Platform) != 0;
    public readonly bool OneWay => (Flags & SnowNodeFlags.Platform) != 0;
    public readonly bool IsStairs => (Flags & SnowNodeFlags.Stairs) != 0;
    public readonly bool StationOwned => (Flags & SnowNodeFlags.StationOwned) != 0;
    public readonly bool IsBridge => (Flags & SnowNodeFlags.Bridge) != 0;
    public readonly bool IsIndoorReceiver => (Flags & SnowNodeFlags.IndoorReceiver) != 0;
    public readonly float LeftX => X - Width * 0.5f;
    public readonly float RightX => X + Width * 0.5f;
    public readonly float InvNormalY => 1f / MathF.Max(0.45f, NormalY);
    public readonly float ArcWidth => Width * MathF.Sqrt(1f + Slope * Slope);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly float GroundAt(float x) => GroundY + (x - X) * Slope;
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct SnowChain
{
    public readonly int Id;
    public readonly int NodeStart;
    public readonly int NodeCount;
    public readonly int SegmentStart;
    public readonly int SegmentCount;
    public readonly int WeldedSeams;
    public readonly int AtlasChunkCount;
    public readonly WeatherRect Bounds;
    public readonly Vec2 LeftPoint;
    public readonly Vec2 RightPoint;
    public readonly Vec2 LeftNormal;
    public readonly Vec2 RightNormal;
    public readonly float LengthX;
    public readonly float ArcLength;
    public readonly float LeftWallHeight;
    public readonly float RightWallHeight;
    public readonly SnowEndKind LeftEnd;
    public readonly SnowEndKind RightEnd;
    public readonly bool StationOwned;
    public readonly bool HasGates;

    public SnowChain(
        int id, int nodeStart, int nodeCount, int segmentStart, int segmentCount,
        int weldedSeams, int atlasChunkCount, in WeatherRect bounds,
        Vec2 leftPoint, Vec2 rightPoint, Vec2 leftNormal, Vec2 rightNormal,
        float lengthX, float arcLength, float leftWallHeight, float rightWallHeight,
        SnowEndKind leftEnd, SnowEndKind rightEnd, bool stationOwned, bool hasGates)
    {
        Id = id;
        NodeStart = nodeStart;
        NodeCount = nodeCount;
        SegmentStart = segmentStart;
        SegmentCount = segmentCount;
        WeldedSeams = weldedSeams;
        AtlasChunkCount = atlasChunkCount;
        Bounds = bounds;
        LeftPoint = leftPoint;
        RightPoint = rightPoint;
        LeftNormal = leftNormal;
        RightNormal = rightNormal;
        LengthX = lengthX;
        ArcLength = arcLength;
        LeftWallHeight = leftWallHeight;
        RightWallHeight = rightWallHeight;
        LeftEnd = leftEnd;
        RightEnd = rightEnd;
        StationOwned = stationOwned;
        HasGates = hasGates;
    }
}

public readonly struct SnowTopologyStats
{
    public readonly int InputPolygons;
    public readonly int FilteredThinTrim;
    public readonly int RejectedButtCaps;
    public readonly int RawUpwardEdges;
    public readonly int PostEnvelopeSegments;
    public readonly int ExposedSegments;
    public readonly int ChainCount;
    public readonly int NodeCount;
    public readonly int WeldedSeamCount;
    public readonly int FreeEaveCount;
    public readonly int WallEndCount;
    public readonly int AtlasTotalChunks;
    public readonly float MaxChainLengthMetres;

    public SnowTopologyStats(
        int inputPolygons, int filteredThinTrim, int rejectedButtCaps, int rawUpwardEdges,
        int postEnvelopeSegments, int exposedSegments, int chainCount, int nodeCount,
        int weldedSeamCount, int freeEaveCount, int wallEndCount, int atlasTotalChunks,
        float maxChainLengthMetres)
    {
        InputPolygons = inputPolygons;
        FilteredThinTrim = filteredThinTrim;
        RejectedButtCaps = rejectedButtCaps;
        RawUpwardEdges = rawUpwardEdges;
        PostEnvelopeSegments = postEnvelopeSegments;
        ExposedSegments = exposedSegments;
        ChainCount = chainCount;
        NodeCount = nodeCount;
        WeldedSeamCount = weldedSeamCount;
        FreeEaveCount = freeEaveCount;
        WallEndCount = wallEndCount;
        AtlasTotalChunks = atlasTotalChunks;
        MaxChainLengthMetres = maxChainLengthMetres;
    }
}

public sealed class SnowTopology
{
    public const float NodeSpacing = 0.04f;
    public const float MaxSlope = 1.85f;
    public const int AtlasWidth = 2048;
    public const int AtlasPadTexels = 3;
    public const int MaxNodesPerAtlasChunk = AtlasWidth - AtlasPadTexels * 2;

    private const float InvNodeSpacing = 1f / NodeSpacing;
    private const float GeometryEps = 0.0005f;
    private const float MinSegmentWidth = 0.015f;
    private const float MinChainLengthX = 0.30f;
    private const float ThinTrimThickness = 0.14f;
    private const float ThinTrimThicknessSq = ThinTrimThickness * ThinTrimThickness;
    private const float ThinTrimAspect = 3.0f;
    private const float ThinTrimAspectSq = ThinTrimAspect * ThinTrimAspect;
    private const float ButtCapMaxLength = 0.56f;
    private const float ButtCapMaxLengthSq = ButtCapMaxLength * ButtCapMaxLength;
    private const float ButtCapMinAspect = 1.8f;
    private const float ButtCapMinSlope = 0.85f;
    private const float EnvelopeBandMetres = 0.55f;
    private const float MinClearanceMetres = 0.12f;
    private const float ExposureProbeStep = 0.16f;
    private const float WeldMaxGapX = 3.5f * NodeSpacing;
    private const float WeldMaxOverlapX = 0.36f;
    private const float WeldMaxStepY = 0.38f;
    private const float WeldMaxVerticalStepNear = 0.26f;
    private const float WeldMaxBridgeSlope = 2.4f;
    private const float WallThresholdMetres = 0.08f;
    private const float BucketWidth = 4.0f;
    private const float InvBucketWidth = 1f / BucketWidth;

    public readonly WeatherGrid Grid;
    public readonly SnowChain[] Chains;
    public readonly SnowChainSegment[] Segments;
    public readonly SnowTopologyNode[] Nodes;
    public readonly SnowTopologyStats Stats;
    public readonly ulong LayoutHash;
    public readonly bool StationOnly;
    public readonly WeatherRect Bounds;

    private readonly float[] nodeX;
    private readonly SpatialIndex spatial;

    private struct CandidateSegment
    {
        public Vec2 A;
        public Vec2 B;
        public float Slope;
        public int Shape;
        public ulong SourceId;
        public SnowNodeFlags Flags;
    }

    private readonly struct Interval
    {
        public readonly float Start;
        public readonly float End;
        public Interval(float start, float end) { Start = start; End = end; }
    }

    private readonly struct IndexedInterval
    {
        public readonly int SegIndex;
        public readonly float Start;
        public readonly float End;
        public IndexedInterval(int segIndex, float start, float end)
        {
            SegIndex = segIndex;
            Start = start;
            End = end;
        }
    }

    private readonly struct WeldEdge
    {
        public readonly int From;
        public readonly int To;
        public readonly float Score;
        public WeldEdge(int from, int to, float score) { From = from; To = to; Score = score; }
    }

    private readonly struct SpatialIndex
    {
        private readonly int[] bucketOffsets;
        private readonly int[] bucketChains;
        private readonly int[] chainFirstBucket;
        private readonly int bucketOrigin;
        private readonly int bucketCount;

        internal SpatialIndex(SnowChain[] chains, in WeatherRect bounds)
        {
            if (chains.Length == 0)
            {
                bucketOrigin = 0;
                bucketCount = 0;
                bucketOffsets = new[] { 0 };
                bucketChains = Array.Empty<int>();
                chainFirstBucket = Array.Empty<int>();
                return;
            }

            bucketOrigin = (int)MathF.Floor(bounds.Left * InvBucketWidth) - 1;
            int bucketEnd = (int)MathF.Floor(bounds.Right * InvBucketWidth) + 2;
            bucketCount = Math.Max(1, bucketEnd - bucketOrigin);
            int[] counts = new int[bucketCount];
            chainFirstBucket = new int[chains.Length];

            for (int i = 0; i < chains.Length; i++)
            {
                int b0 = Math.Clamp((int)MathF.Floor(chains[i].Bounds.Left * InvBucketWidth) - bucketOrigin, 0, bucketCount - 1);
                int b1 = Math.Clamp((int)MathF.Floor(chains[i].Bounds.Right * InvBucketWidth) - bucketOrigin, 0, bucketCount - 1);
                chainFirstBucket[i] = b0;
                for (int b = b0; b <= b1; b++) counts[b]++;
            }

            bucketOffsets = new int[bucketCount + 1];
            for (int b = 0; b < bucketCount; b++) bucketOffsets[b + 1] = bucketOffsets[b] + counts[b];
            bucketChains = new int[bucketOffsets[bucketCount]];
            int[] writeCursor = new int[bucketCount];
            Array.Copy(bucketOffsets, writeCursor, bucketCount);

            for (int i = 0; i < chains.Length; i++)
            {
                int b0 = chainFirstBucket[i];
                int b1 = Math.Clamp((int)MathF.Floor(chains[i].Bounds.Right * InvBucketWidth) - bucketOrigin, 0, bucketCount - 1);
                for (int b = b0; b <= b1; b++) bucketChains[writeCursor[b]++] = i;
            }
        }

        internal int QueryX(float leftX, float rightX, SnowChain[] chains, Span<int> output)
        {
            if (bucketCount == 0 || rightX < leftX || output.IsEmpty) return 0;
            int b0 = Math.Clamp((int)MathF.Floor(leftX * InvBucketWidth) - bucketOrigin, 0, bucketCount - 1);
            int b1 = Math.Clamp((int)MathF.Floor(rightX * InvBucketWidth) - bucketOrigin, 0, bucketCount - 1);
            int count = 0;
            ref SnowChain chainsRef = ref MemoryMarshal.GetArrayDataReference(chains);
            ref int bucketRef = ref MemoryMarshal.GetArrayDataReference(bucketChains);
            ref int firstRef = ref MemoryMarshal.GetArrayDataReference(chainFirstBucket);

            for (int b = b0; b <= b1 && count < output.Length; b++)
            {
                int start = bucketOffsets[b];
                int end = bucketOffsets[b + 1];
                for (int k = start; k < end && count < output.Length; k++)
                {
                    int id = Unsafe.Add(ref bucketRef, k);
                    if (b != b0 && Unsafe.Add(ref firstRef, id) < b) continue;
                    ref readonly SnowChain c = ref Unsafe.Add(ref chainsRef, id);
                    if (c.Bounds.Right < leftX || c.Bounds.Left > rightX) continue;
                    output[count++] = id;
                }
            }
            return count;
        }
    }

    private readonly struct HullIndex
    {
        private readonly WeatherRect[] sorted;
        private readonly int[] originalIdx;
        private readonly float[] prefixMaxRight;

        internal HullIndex(ReadOnlySpan<WeatherRect> source)
        {
            int n = source.Length;
            if (n == 0)
            {
                sorted = Array.Empty<WeatherRect>();
                originalIdx = Array.Empty<int>();
                prefixMaxRight = Array.Empty<float>();
                return;
            }
            sorted = new WeatherRect[n];
            originalIdx = new int[n];
            for (int i = 0; i < n; i++) { sorted[i] = source[i]; originalIdx[i] = i; }
            Array.Sort(sorted, originalIdx, Comparer<WeatherRect>.Create(static (a, b) => a.Left.CompareTo(b.Left)));
            prefixMaxRight = new float[n];
            float maxR = float.NegativeInfinity;
            for (int i = 0; i < n; i++)
            {
                if (sorted[i].Right > maxR) maxR = sorted[i].Right;
                prefixMaxRight[i] = maxR;
            }
        }

        internal void CollectCuts(WeatherGrid grid, Vec2 a, Vec2 b, float dx, float slope, int self, List<Interval> cuts, ReadOnlySpan<WeatherRect> receivers, Action<string, int, Vec2, Vec2, int> trace)
        {
            int n = sorted.Length;
            if (n == 0) return;

            int lo = 0, hi = n;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (prefixMaxRight[mid] <= a.X) lo = mid + 1;
                else hi = mid;
            }

            float y = a.Y + 0.025f;
            bool flat = MathF.Abs(slope) < 1e-6f;
            float invSlope = flat ? 0f : 1f / slope;

            for (int i = lo; i < n; i++)
            {
                WeatherRect hull = sorted[i];
                if (hull.Left >= b.X) break;
                if (hull.Right <= a.X) continue;

                float rLo = hull.Left, rHi = hull.Right;
                if (flat)
                {
                    if (y <= hull.Bottom || y >= hull.Top) continue;
                }
                else
                {
                    float x0 = a.X + (hull.Bottom - y) * invSlope;
                    float x1 = a.X + (hull.Top - y) * invSlope;
                    rLo = MathF.Max(rLo, MathF.Min(x0, x1));
                    rHi = MathF.Min(rHi, MathF.Max(x0, x1));
                }

                rLo = MathF.Max(a.X, rLo);
                rHi = MathF.Min(b.X, rHi);
                if (rHi - rLo <= GeometryEps) continue;
                // Some concrete forecourts have a pressure hull but an open
                // side. Keep the deck below those hulls. Flood classification
                // uses closed gates, so opening a door cannot create a new floor.
                if (grid.Geometry.IsSnowFoundation(self) && !grid.HasRoomAir(hull)) continue;
                AddHullCutExcludingReceivers(a, dx, slope, rLo, rHi, self, originalIdx[i], receivers, cuts, trace);
            }
        }

        private static void AddHullCutExcludingReceivers(
            Vec2 a, float dx, float slope, float rLo, float rHi,
            int self, int hullIdx, ReadOnlySpan<WeatherRect> receivers, List<Interval> cuts,
            Action<string, int, Vec2, Vec2, int> trace)
        {
            if (receivers.IsEmpty)
            {
                cuts.Add(new Interval((rLo - a.X) / dx, (rHi - a.X) / dx));
                trace?.Invoke("room", self, new Vec2(rLo, a.Y + (rLo - a.X) * slope), new Vec2(rHi, a.Y + (rHi - a.X) * slope), hullIdx);
                return;
            }

            Span<Interval> rem = stackalloc Interval[16];
            Span<Interval> next = stackalloc Interval[16];
            int remCount = 1;
            rem[0] = new Interval(rLo, rHi);
            float midY = a.Y + ((0.5f * (rLo + rHi)) - a.X) * slope;

            for (int r = 0; r < receivers.Length && remCount > 0; r++)
            {
                WeatherRect rz = receivers[r];
                if (rz.Right <= rLo || rz.Left >= rHi || midY < rz.Bottom || midY > rz.Top) continue;
                int nextCount = 0;
                for (int k = 0; k < remCount; k++)
                {
                    Interval iv = rem[k];
                    if (rz.Right <= iv.Start || rz.Left >= iv.End)
                    {
                        if (nextCount < next.Length) next[nextCount++] = iv;
                        continue;
                    }
                    if (rz.Left > iv.Start + GeometryEps && nextCount < next.Length)
                        next[nextCount++] = new Interval(iv.Start, rz.Left);
                    if (rz.Right < iv.End - GeometryEps && nextCount < next.Length)
                        next[nextCount++] = new Interval(rz.Right, iv.End);
                }
                for (int k = 0; k < nextCount; k++) rem[k] = next[k];
                remCount = nextCount;
            }

            for (int k = 0; k < remCount; k++)
            {
                float lo = rem[k].Start, hi = rem[k].End;
                if (hi - lo <= GeometryEps) continue;
                cuts.Add(new Interval((lo - a.X) / dx, (hi - a.X) / dx));
                trace?.Invoke("room", self, new Vec2(lo, a.Y + (lo - a.X) * slope), new Vec2(hi, a.Y + (hi - a.X) * slope), hullIdx);
            }
        }
    }

    private SnowTopology(
        WeatherGrid grid, SnowChain[] chains, SnowChainSegment[] segments, SnowTopologyNode[] nodes,
        SnowTopologyStats stats, ulong layoutHash, bool stationOnly, in WeatherRect bounds)
    {
        Grid = grid;
        Chains = chains;
        Segments = segments;
        Nodes = nodes;
        Stats = stats;
        LayoutHash = layoutHash;
        StationOnly = stationOnly;
        Bounds = bounds;

        nodeX = nodes.Length == 0 ? Array.Empty<float>() : new float[nodes.Length];
        for (int i = 0; i < nodes.Length; i++) nodeX[i] = nodes[i].X;
        spatial = new SpatialIndex(chains, in bounds);
    }

    public static SnowTopology Build(WeatherGrid grid) => Build(grid, null);

    internal static SnowTopology Build(WeatherGrid grid, Action<string, int, Vec2, Vec2, int> trace)
    {
        if (grid == null) throw new ArgumentNullException(nameof(grid));
        WeatherGeometry geo = grid.Geometry;
        geo.Seal();
        WeatherRect zone = grid.Bounds;
        int polyCount = geo.Count;
        HullIndex hullIndex = new(grid.SnowHulls);
        WeatherRect[] indoorReceivers = CollectIndoorReceiverZones(grid, geo, zone);

        bool[] ignoreTrim = new bool[polyCount];
        List<int> polyOrder = new(polyCount);
        int inputPolygons = 0;
        int filteredThinTrim = 0;
        bool stationOnly = true;

        for (int shape = 0; shape < polyCount; shape++)
        {
            bool isGate = geo.IsGate(shape);
            if (!isGate && !geo.SupportsSnow(shape)) continue;
            if (!geo.SnowBounds(shape).Overlaps(zone)) continue;
            inputPolygons++;
            if (geo.SnowOwner(shape) > 0) stationOnly = false;

            if (!isGate && !geo.IsSnowPlatform(shape) && !geo.IsSnowStairs(shape) &&
                IsThinDecorativePolygon(geo.SnowVertices(shape), geo.SnowBounds(shape)))
            {
                ignoreTrim[shape] = true;
                filteredThinTrim++;
                continue;
            }
            polyOrder.Add(shape);
        }

        polyOrder.Sort((a, b) =>
        {
            int cmp = (geo.SnowOwner(a) < 0 ? 0 : 1).CompareTo(geo.SnowOwner(b) < 0 ? 0 : 1);
            if (cmp != 0) return cmp;
            cmp = geo.SnowSurfaceId(a).CompareTo(geo.SnowSurfaceId(b));
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        List<CandidateSegment> clipped = new(Math.Max(64, polyOrder.Count * 2));
        Span<int> nearby = polyCount <= 1024 ? stackalloc int[polyCount] : new int[polyCount];
        List<Interval> blocked = new(16);
        int rawUpwardEdges = 0;
        int rejectedButtCaps = 0;

        for (int pIdx = 0; pIdx < polyOrder.Count; pIdx++)
        {
            int shape = polyOrder[pIdx];
            bool isGate = geo.IsGate(shape);
            bool isPlatform = geo.IsSnowPlatform(shape);
            bool isStairs = geo.IsSnowStairs(shape);
            int owner = geo.SnowOwner(shape);
            WeatherRect bounds = geo.SnowBounds(shape);
            if (isPlatform || isStairs || (isGate && !geo.IsHorizontalGate(shape))) continue;

            ulong sourceId = geo.SnowSurfaceId(shape);
            SnowNodeFlags flags =
                (isGate ? SnowNodeFlags.Gate : SnowNodeFlags.None) |
                (isPlatform ? SnowNodeFlags.Platform : SnowNodeFlags.None) |
                (isStairs ? SnowNodeFlags.Stairs : SnowNodeFlags.None) |
                (owner < 0 ? SnowNodeFlags.StationOwned : SnowNodeFlags.None);

            ReadOnlySpan<Vec2> verts = geo.SnowVertices(shape);
            int nVerts = verts.Length;
            for (int e = 0; e < nVerts; e++)
            {
                Vec2 left = verts[(e + 1) % nVerts];
                Vec2 right = verts[e];
                float dx = right.X - left.X;
                if (dx <= GeometryEps) continue;
                float dy = right.Y - left.Y;
                float slope = dy / dx;
                if (MathF.Abs(slope) > MaxSlope) continue;

                if (!isGate && !isPlatform && !isStairs && IsRotatedSlabButtCap(verts, e, dx, dy, slope))
                {
                    rejectedButtCaps++;
                    continue;
                }

                float x0 = MathF.Max(left.X, zone.Left);
                float x1 = MathF.Min(right.X, zone.Right);
                if (x1 - x0 <= MinSegmentWidth) continue;

                Vec2 a = new(x0, left.Y + (x0 - left.X) * slope);
                Vec2 b = new(x1, right.Y + (x1 - right.X) * slope);
                if (MathF.Max(a.Y, b.Y) < zone.Bottom || MathF.Min(a.Y, b.Y) > zone.Top) continue;
                rawUpwardEdges++;
                trace?.Invoke("edge", shape, a, b, -1);

                blocked.Clear();
                CollectPlacementCuts(grid, geo, in hullIndex, ignoreTrim, indoorReceivers, a, b, shape, -1, nearby, blocked, trace);
                WeatherRect queryBounds = new(
                    x0 - GeometryEps, MathF.Min(a.Y, b.Y) - GeometryEps,
                    x1 + GeometryEps, MathF.Max(a.Y, b.Y) + GeometryEps);
                int hitCount = geo.SnowOverlapping(queryBounds, nearby);
                for (int k = 0; k < hitCount; k++)
                {
                    int other = nearby[k];
                    if (other == shape || geo.IsGate(other) || ignoreTrim[other]) continue;
                    ulong otherSource = geo.SnowSurfaceId(other);
                    bool winsCoincidence = isGate || otherSource < sourceId || (otherSource == sourceId && other < shape);
                    if (geo.SnowCoverInterval(other, a, b, GeometryEps, winsCoincidence, out float enter, out float exit))
                    {
                        blocked.Add(new Interval(enter, exit));
                        trace?.Invoke("overlapping fixture", shape, a + (b - a) * enter, a + (b - a) * exit, other);
                    }
                }

                EmitRemainingIntervals(clipped, a, b, slope, shape, sourceId, flags, blocked);
            }
        }

        List<CandidateSegment> envelope = ResolveUpperEnvelope(clipped);
        List<CandidateSegment> exposed = FilterByOutwardExposure(grid, geo, indoorReceivers, envelope);
        if (trace != null)
        {
            for (int i = 0; i < clipped.Count; i++) trace("clipped", clipped[i].Shape, clipped[i].A, clipped[i].B, -1);
            for (int i = 0; i < envelope.Count; i++) trace("envelope", envelope[i].Shape, envelope[i].A, envelope[i].B, -1);
            for (int i = 0; i < exposed.Count; i++) trace("exposed", exposed[i].Shape, exposed[i].A, exposed[i].B, -1);
        }

        return AssembleChains(grid, geo, in hullIndex, ignoreTrim, indoorReceivers, exposed, stationOnly,
            inputPolygons, filteredThinTrim, rejectedButtCaps, rawUpwardEdges, envelope.Count, trace);
    }

    private static void EmitRemainingIntervals(
        List<CandidateSegment> dst, Vec2 a, Vec2 b, float slope,
        int shape, ulong sourceId, SnowNodeFlags flags, List<Interval> cuts)
    {
        if (cuts.Count == 0)
        {
            dst.Add(new CandidateSegment { A = a, B = b, Slope = slope, Shape = shape, SourceId = sourceId, Flags = flags });
            return;
        }
        cuts.Sort(static (u, v) => u.Start.CompareTo(v.Start));
        float cursor = 0f;
        for (int k = 0; k < cuts.Count; k++)
        {
            Interval iv = cuts[k];
            if (iv.Start > cursor) EmitClipped(dst, a, b, slope, cursor, iv.Start, shape, sourceId, flags);
            if (iv.End > cursor) cursor = iv.End;
        }
        if (cursor < 1f) EmitClipped(dst, a, b, slope, cursor, 1f, shape, sourceId, flags);
    }

    private static void EmitClipped(
        List<CandidateSegment> dst, Vec2 a, Vec2 b, float slope, float t0, float t1,
        int shape, ulong sourceId, SnowNodeFlags flags)
    {
        Vec2 p0 = t0 <= 0f ? a : a + (b - a) * t0;
        Vec2 p1 = t1 >= 1f ? b : a + (b - a) * t1;
        if (p1.X - p0.X < MinSegmentWidth) return;
        dst.Add(new CandidateSegment { A = p0, B = p1, Slope = slope, Shape = shape, SourceId = sourceId, Flags = flags });
    }

    private static WeatherRect[] CollectIndoorReceiverZones(WeatherGrid grid, WeatherGeometry geo, in WeatherRect zone)
    {
        List<WeatherRect> zones = new(8);
        for (int shape = 0; shape < geo.Count; shape++)
        {
            if (!geo.IsGate(shape)) continue;
            WeatherRect b = geo.SnowBounds(shape);
            if (!b.Overlaps(zone)) continue;
            float w = b.Right - b.Left;
            float h = b.Top - b.Bottom;
            if (geo.IsHorizontalGate(shape))
            {
                // Reserve the entire shaft even when another closed hatch currently blocks it.
                float top = b.Bottom - 0.05f;
                float bottom = MathF.Max(zone.Bottom, b.Bottom - 24f);
                if (top > bottom + 0.1f)
                {
                    zones.Add(new WeatherRect(
                        MathF.Max(zone.Left, b.Left - 2.4f), bottom,
                        MathF.Min(zone.Right, b.Right + 2.4f), top));
                }
            }
            else
            {
                // Vertical exterior door: activate indoor threshold floor on the interior side
                int leftIdx = grid.Index(b.Left - 0.35f, b.Bottom + 0.35f);
                int rightIdx = grid.Index(b.Right + 0.35f, b.Bottom + 0.35f);
                bool leftIn = leftIdx >= 0 && grid.IsInterior(leftIdx);
                bool rightIn = rightIdx >= 0 && grid.IsInterior(rightIdx);
                if (leftIn != rightIn)
                {
                    float rx0 = leftIn ? MathF.Max(zone.Left, b.Left - 2.6f) : b.Right - 0.15f;
                    float rx1 = leftIn ? b.Left + 0.15f : MathF.Min(zone.Right, b.Right + 2.6f);
                    if (rx1 > rx0 + 0.1f)
                    {
                        zones.Add(new WeatherRect(rx0, b.Bottom - 0.45f, rx1, b.Bottom + 0.45f));
                    }
                }
            }
        }
        return zones.Count > 0 ? zones.ToArray() : Array.Empty<WeatherRect>();
    }

    private static bool IsInReceiverZone(ReadOnlySpan<WeatherRect> receivers, float x, float y)
    {
        for (int i = 0; i < receivers.Length; i++)
        {
            ref readonly WeatherRect r = ref receivers[i];
            if (x >= r.Left && x <= r.Right && y >= r.Bottom && y <= r.Top) return true;
        }
        return false;
    }

    private static void CollectPlacementCuts(
        WeatherGrid grid, WeatherGeometry geo, in HullIndex hullIndex, bool[] trim,
        ReadOnlySpan<WeatherRect> receivers,
        Vec2 a, Vec2 b, int self, int otherEnd, Span<int> nearby, List<Interval> cuts,
        Action<string, int, Vec2, Vec2, int> trace = null)
    {
        float dx = b.X - a.X;
        float slope = (b.Y - a.Y) / dx;
        WeatherRect bounds = new(a.X, MathF.Min(a.Y, b.Y) - 0.04f, b.X, grid.Bounds.Top + 0.01f);
        int n = geo.SnowOverlapping(bounds, nearby, includeOpenGates: true);

        for (int j = 0; j < n; j++)
        {
            int id = nearby[j];
            if (id == self || id == otherEnd || geo.IsSnowStairs(id)) continue;
            WeatherRect box = geo.SnowBounds(id);
            if (trim[id] && box.Top - box.Bottom > box.Right - box.Left) continue;
            ReadOnlySpan<Vec2> vs = geo.SnowVertices(id);
            float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
            Vec2 prev = vs[^1];
            float d0 = prev.Y - (a.Y + slope * (prev.X - a.X)) - GeometryEps;
            for (int vi = 0; vi < vs.Length; vi++)
            {
                Vec2 v = vs[vi];
                float d = v.Y - (a.Y + slope * (v.X - a.X)) - GeometryEps;
                if (d >= 0f) { lo = MathF.Min(lo, v.X); hi = MathF.Max(hi, v.X); }
                if ((d0 > 0f) != (d > 0f))
                {
                    float x = prev.X + (v.X - prev.X) * (d0 / (d0 - d));
                    lo = MathF.Min(lo, x); hi = MathF.Max(hi, x);
                }
                prev = v; d0 = d;
            }

            lo = MathF.Max(a.X, lo);
            hi = MathF.Min(b.X, hi);
            if (hi - lo <= GeometryEps) continue;
            float highest = MathF.Max(a.Y + slope * (lo - a.X), a.Y + slope * (hi - a.X));
            if (box.Bottom >= highest + MinClearanceMetres) continue;
            cuts.Add(new Interval((lo - a.X) / dx, (hi - a.X) / dx));
            trace?.Invoke("vertical polygon", self, new Vec2(lo, a.Y + (lo - a.X) * slope), new Vec2(hi, a.Y + (hi - a.X) * slope), id);
        }

        if (!geo.IsGate(self) || !geo.IsHorizontalGate(self))
            hullIndex.CollectCuts(grid, a, b, dx, slope, self, cuts, receivers, trace);
    }

    private static bool IsThinDecorativePolygon(ReadOnlySpan<Vec2> verts, in WeatherRect bounds)
    {
        if (verts.Length < 3) return true;
        float bw = bounds.Right - bounds.Left;
        float bh = bounds.Top - bounds.Bottom;
        if (bw < 0.16f && bh >= bw * ThinTrimAspect) return true;

        if (verts.Length == 4)
        {
            float e0Sq = (verts[1] - verts[0]).LengthSquared();
            float e1Sq = (verts[2] - verts[1]).LengthSquared();
            float minSq = MathF.Min(e0Sq, e1Sq);
            float maxSq = MathF.Max(e0Sq, e1Sq);
            return minSq < ThinTrimThicknessSq && maxSq >= minSq * ThinTrimAspectSq;
        }

        float minThickness = float.PositiveInfinity;
        float maxSpan = 0f;
        for (int i = 0; i < verts.Length; i++)
        {
            Vec2 edge = verts[(i + 1) % verts.Length] - verts[i];
            float lenSq = edge.LengthSquared();
            if (lenSq < 1e-10f) continue;
            float invLen = 1f / MathF.Sqrt(lenSq);
            Vec2 n = new(-edge.Y * invLen, edge.X * invLen);
            float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
            for (int j = 0; j < verts.Length; j++)
            {
                float d = Vec2.Dot(verts[j], n);
                if (d < lo) lo = d;
                if (d > hi) hi = d;
            }
            float thick = hi - lo;
            if (thick < minThickness) minThickness = thick;
            if (thick > maxSpan) maxSpan = thick;
        }
        return minThickness < ThinTrimThickness && maxSpan >= minThickness * ThinTrimAspect;
    }

    private static bool IsRotatedSlabButtCap(ReadOnlySpan<Vec2> verts, int edgeIndex, float dx, float dy, float slope)
    {
        if (verts.Length != 4 || MathF.Abs(slope) <= ButtCapMinSlope) return false;
        float edgeLenSq = dx * dx + dy * dy;
        if (edgeLenSq > ButtCapMaxLengthSq) return false;
        float edgeLen = MathF.Sqrt(edgeLenSq);

        int i0 = edgeIndex, i1 = (edgeIndex + 1) & 3, i2 = (edgeIndex + 2) & 3, i3 = (edgeIndex + 3) & 3;
        float adjLen = 0.5f * ((verts[i2] - verts[i1]).Length() + (verts[i0] - verts[i3]).Length());
        return adjLen >= edgeLen * ButtCapMinAspect;
    }

    private static List<CandidateSegment> ResolveUpperEnvelope(List<CandidateSegment> input)
    {
        int n = input.Count;
        if (n <= 1) return input;

        input.Sort(static (u, v) =>
        {
            int cmp = u.A.X.CompareTo(v.A.X);
            if (cmp != 0) return cmp;
            cmp = v.A.Y.CompareTo(u.A.Y);
            return cmp != 0 ? cmp : u.SourceId.CompareTo(v.SourceId);
        });

        List<IndexedInterval> allCuts = new(n);
        for (int i = 0; i < n; i++)
        {
            CandidateSegment a = input[i];
            if (a.B.X - a.A.X <= MinSegmentWidth) continue;
            bool aGate = (a.Flags & SnowNodeFlags.Gate) != 0;

            for (int j = i + 1; j < n; j++)
            {
                CandidateSegment b = input[j];
                if (b.A.X >= a.B.X - GeometryEps) break;
                if (aGate != ((b.Flags & SnowNodeFlags.Gate) != 0)) continue;

                float ox0 = MathF.Max(a.A.X, b.A.X);
                float ox1 = MathF.Min(a.B.X, b.B.X);
                if (ox1 - ox0 <= GeometryEps) continue;

                float ya0 = a.A.Y + (ox0 - a.A.X) * a.Slope;
                float ya1 = a.A.Y + (ox1 - a.A.X) * a.Slope;
                float yb0 = b.A.Y + (ox0 - b.A.X) * b.Slope;
                float yb1 = b.A.Y + (ox1 - b.A.X) * b.Slope;
                float d0 = ya0 - yb0, d1 = ya1 - yb1;

                if ((d0 > GeometryEps && d1 < -GeometryEps) || (d0 < -GeometryEps && d1 > GeometryEps))
                {
                    float denom = a.Slope - b.Slope;
                    if (MathF.Abs(denom) > 1e-5f)
                    {
                        float xCross = Math.Clamp(ox0 - d0 / denom, ox0, ox1);
                        ApplyEnvelopeHalf(allCuts, i, j, in a, in b, ox0, xCross, ya0, yb0, 0f, 0f);
                        ApplyEnvelopeHalf(allCuts, i, j, in a, in b, xCross, ox1, 0f, 0f, ya1, yb1);
                        continue;
                    }
                }

                float abs0 = MathF.Abs(d0), abs1 = MathF.Abs(d1);
                if (MathF.Min(abs0, abs1) > EnvelopeBandMetres) continue;

                float subX0 = ox0, subX1 = ox1;
                if (MathF.Max(abs0, abs1) > EnvelopeBandMetres)
                {
                    float slopeDiff = MathF.Abs(a.Slope - b.Slope);
                    if (slopeDiff > 1e-4f)
                    {
                        if (abs0 <= EnvelopeBandMetres) subX1 = MathF.Min(ox1, ox0 + (EnvelopeBandMetres - abs0) / slopeDiff);
                        else subX0 = MathF.Max(ox0, ox1 - (EnvelopeBandMetres - abs1) / slopeDiff);
                    }
                }
                if (subX1 - subX0 <= GeometryEps) continue;

                float midX = 0.5f * (subX0 + subX1);
                float midDiff = (a.A.Y + (midX - a.A.X) * a.Slope) - (b.A.Y + (midX - b.A.X) * b.Slope);
                bool bLoses = midDiff > GeometryEps || (midDiff >= -GeometryEps && (a.SourceId < b.SourceId || (a.SourceId == b.SourceId && a.Shape <= b.Shape)));
                if (bLoses) AddSuppression(allCuts, j, in b, subX0, subX1);
                else AddSuppression(allCuts, i, in a, subX0, subX1);
            }
        }

        if (allCuts.Count == 0) return input;

        allCuts.Sort(static (u, v) =>
        {
            int cmp = u.SegIndex.CompareTo(v.SegIndex);
            return cmp != 0 ? cmp : u.Start.CompareTo(v.Start);
        });

        List<CandidateSegment> result = new(n);
        int cutPos = 0, cutTotal = allCuts.Count;
        for (int i = 0; i < n; i++)
        {
            CandidateSegment seg = input[i];
            if (cutPos >= cutTotal || allCuts[cutPos].SegIndex != i)
            {
                result.Add(seg);
                continue;
            }
            float cursor = 0f;
            while (cutPos < cutTotal && allCuts[cutPos].SegIndex == i)
            {
                IndexedInterval iv = allCuts[cutPos++];
                if (iv.Start > cursor) EmitClipped(result, seg.A, seg.B, seg.Slope, cursor, iv.Start, seg.Shape, seg.SourceId, seg.Flags);
                if (iv.End > cursor) cursor = iv.End;
            }
            if (cursor < 1f) EmitClipped(result, seg.A, seg.B, seg.Slope, cursor, 1f, seg.Shape, seg.SourceId, seg.Flags);
        }
        return result;
    }

    private static void ApplyEnvelopeHalf(
        List<IndexedInterval> cuts, int idxA, int idxB,
        in CandidateSegment a, in CandidateSegment b,
        float x0, float x1, float ya0, float yb0, float ya1, float yb1)
    {
        if (x1 - x0 <= GeometryEps) return;
        float d = (ya0 - yb0) + (ya1 - yb1);
        float sep0 = MathF.Abs(ya0 - yb0), sep1 = MathF.Abs(ya1 - yb1);
        float subX0 = x0, subX1 = x1;
        if (MathF.Max(sep0, sep1) > EnvelopeBandMetres)
        {
            float slopeDiff = MathF.Abs(a.Slope - b.Slope);
            if (slopeDiff > 1e-4f)
            {
                float reach = EnvelopeBandMetres / slopeDiff;
                if (sep0 < sep1) subX1 = MathF.Min(x1, x0 + reach);
                else subX0 = MathF.Max(x0, x1 - reach);
            }
        }
        if (subX1 - subX0 <= GeometryEps) return;
        if (d > 0f) AddSuppression(cuts, idxB, in b, subX0, subX1);
        else AddSuppression(cuts, idxA, in a, subX0, subX1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddSuppression(List<IndexedInterval> cuts, int idx, in CandidateSegment seg, float x0, float x1)
    {
        float invLen = 1f / MathF.Max(1e-6f, seg.B.X - seg.A.X);
        float t0 = Math.Clamp((x0 - seg.A.X) * invLen, 0f, 1f);
        float t1 = Math.Clamp((x1 - seg.A.X) * invLen, 0f, 1f);
        if (t1 - t0 > 1e-5f) cuts.Add(new IndexedInterval(idx, t0, t1));
    }

    private static List<CandidateSegment> FilterByOutwardExposure(WeatherGrid grid, WeatherGeometry geo, ReadOnlySpan<WeatherRect> receivers, List<CandidateSegment> input)
    {
        List<CandidateSegment> output = new(input.Count);
        List<byte> probeKind = new(64); // 0 = rejected, 1 = outdoor, 2 = indoor receiver

        for (int i = 0; i < input.Count; i++)
        {
            CandidateSegment seg = input[i];
            float spanX = seg.B.X - seg.A.X;
            if (spanX < MinSegmentWidth) continue;

            float dy = seg.B.Y - seg.A.Y;
            float invLen = 1f / MathF.Sqrt(spanX * spanX + dy * dy);
            Vec2 tangent = new(spanX * invLen, dy * invLen);
            Vec2 normal = new(-tangent.Y, tangent.X);
            float inwardReach = MathF.Min(0.32f, 0.5f * spanX);


            int probes = Math.Max(1, (int)MathF.Ceiling(spanX / ExposureProbeStep));
            probeKind.Clear();

            for (int k = 0; k < probes; k++)
            {
                float t = (k + 0.5f) / probes;
                float px = seg.A.X + spanX * t;
                float py = seg.A.Y + dy * t;
                if (ComputeClearance(geo, px, py, 1.0f) < MinClearanceMetres)
                {
                    probeKind.Add(0);
                    continue;
                }
                Vec2 inward = t < 0.5f ? tangent : new Vec2(-tangent.X, -tangent.Y);
                bool leaf = (seg.Flags & SnowNodeFlags.Gate) != 0;
                bool clearAbove = !leaf || geo.SnowSegmentClear(new Vec2(px, py + .025f),
                    new Vec2(px, grid.Bounds.Top + .01f), includeGates: true, ignoreThinVertical: true);
                if (clearAbove && IsPointOutdoorExposed(grid, geo, new Vec2(px, py), normal, inward, inwardReach, out _, out _, leaf))
                    probeKind.Add(1);
                else if (leaf || IsInReceiverZone(receivers, px, py))
                    probeKind.Add(2);
                else
                    probeKind.Add(0);
            }

            int runStart = -1;
            byte runKind = 0;
            for (int k = 0; k <= probes; k++)
            {
                byte kind = k < probes ? probeKind[k] : (byte)0;
                if (kind != runKind)
                {
                    if (runStart >= 0 && runKind != 0)
                    {
                        SnowNodeFlags flags = runKind == 2 ? (seg.Flags | SnowNodeFlags.IndoorReceiver) : seg.Flags;
                        EmitClipped(output, seg.A, seg.B, seg.Slope, (float)runStart / probes, (float)k / probes, seg.Shape, seg.SourceId, flags);
                    }
                    runStart = kind != 0 ? k : -1;
                    runKind = kind;
                }
            }
        }
        return output;
    }

    private static bool IsPointOutdoorExposed(
        WeatherGrid grid, WeatherGeometry geo, Vec2 surfacePoint, Vec2 normal,
        Vec2 inwardTangent, float inwardReach, out float sky, out float wind, bool isGate = false)
    {
        Vec2 origin = surfacePoint + normal * 0.02f;
        Vec2 probe = surfacePoint + normal * 0.16f;
        int idx = grid.Index(probe.X, probe.Y);

        if (idx >= 0 && grid.IsSolid(idx))
            TryEscapeProbe(grid, geo, origin, surfacePoint + normal * 0.38f, ref probe, ref idx);
        if (idx >= 0 && grid.IsSolid(idx))
            TryEscapeProbe(grid, geo, surfacePoint + new Vec2(0f, 0.02f), new Vec2(surfacePoint.X, surfacePoint.Y + 0.38f), ref probe, ref idx);
        if (idx >= 0 && grid.IsSolid(idx) && inwardReach >= 0.06f)
            TryEscapeProbe(grid, geo, origin, surfacePoint + normal * 0.22f + inwardTangent * inwardReach, ref probe, ref idx);
        if (isGate && idx >= 0 && (grid.IsSolid(idx) || grid.IsInterior(idx)))
        {
            // Exterior roof hatches sit directly on the upper boundary of an interior Hull; a coarse WeatherGrid cell
            // straddling that boundary can be flagged Interior even though open sky begins immediately above the hatch.
            float lift = MathF.Max(0.45f, grid.Cell * 1.15f);
            Vec2 above = new(surfacePoint.X, surfacePoint.Y + lift);
            if (geo.SnowSegmentClear(origin, above, includeGates: true, ignoreThinVertical: true))
            {
                int aIdx = grid.Index(above.X, above.Y);
                if (aIdx < 0 ? above.Y >= grid.Bounds.Top : (!grid.IsSolid(aIdx) && !grid.IsInterior(aIdx)))
                {
                    probe = above;
                    idx = aIdx;
                }
            }
        }

        sky = grid.LightExposureAt(probe.X, probe.Y);
        wind = grid.ExposureAt(probe.X, probe.Y);
        if (idx < 0) return probe.Y >= grid.Bounds.Top && probe.X >= grid.Bounds.Left && probe.X <= grid.Bounds.Right;
        return !grid.IsInterior(idx) && (!grid.IsSolid(idx) || sky >= 0.04f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TryEscapeProbe(WeatherGrid grid, WeatherGeometry geo, Vec2 from, Vec2 candidate, ref Vec2 probe, ref int idx)
    {
        if (!geo.SnowSegmentClear(from, candidate, includeGates: true, ignoreThinVertical: true)) return;
        int cIdx = grid.Index(candidate.X, candidate.Y);
        if (cIdx >= 0 ? !grid.IsSolid(cIdx) : candidate.Y >= grid.Bounds.Top)
        {
            probe = candidate;
            idx = cIdx;
        }
    }

    private static SnowTopology AssembleChains(
        WeatherGrid grid, WeatherGeometry geo, in HullIndex hullIndex, bool[] ignoreTrim,
        ReadOnlySpan<WeatherRect> receivers,
        List<CandidateSegment> exposed, bool stationOnly,
        int inputPolygons, int filteredThinTrim, int rejectedButtCaps,
        int rawUpwardEdges, int postEnvelopeCount, Action<string, int, Vec2, Vec2, int> trace)
    {
        int m = exposed.Count;
        if (m == 0)
        {
            SnowTopologyStats emptyStats = new(
                inputPolygons, filteredThinTrim, rejectedButtCaps, rawUpwardEdges,
                postEnvelopeCount, 0, 0, 0, 0, 0, 0, 0, 0f);
            return new SnowTopology(grid, Array.Empty<SnowChain>(), Array.Empty<SnowChainSegment>(),
                Array.Empty<SnowTopologyNode>(), emptyStats, 14695981039346656037UL, stationOnly, grid.Bounds);
        }

        exposed.Sort(static (u, v) =>
        {
            int cmp = u.A.X.CompareTo(v.A.X);
            if (cmp != 0) return cmp;
            cmp = v.A.Y.CompareTo(u.A.Y);
            return cmp != 0 ? cmp : u.SourceId.CompareTo(v.SourceId);
        });

        int[] nextSeg = new int[m];
        int[] prevSeg = new int[m];
        Array.Fill(nextSeg, -1);
        Array.Fill(prevSeg, -1);

        List<WeldEdge> candidateEdges = new(m * 2);
        List<Interval> bridgeCuts = new(4);
        Span<int> bridgeNeighbors = geo.Count <= 1024 ? stackalloc int[geo.Count] : new int[geo.Count];

        for (int i = 0; i < m; i++)
        {
            CandidateSegment u = exposed[i];
            bool uStation = (u.Flags & SnowNodeFlags.StationOwned) != 0;
            float minX = u.B.X - WeldMaxOverlapX;
            float maxX = u.B.X + WeldMaxGapX;

            int lo = 0, hi = m;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (exposed[mid].A.X < minX) lo = mid + 1;
                else hi = mid;
            }

            for (int j = lo; j < m; j++)
            {
                if (i == j) continue;
                CandidateSegment v = exposed[j];
                if (v.A.X > maxX) break;

                if (((v.Flags & SnowNodeFlags.IndoorReceiver) != 0) != ((u.Flags & SnowNodeFlags.IndoorReceiver) != 0)) continue;
                if (((v.Flags & SnowNodeFlags.StationOwned) != 0) != uStation &&
                    (MathF.Abs(v.A.X - u.B.X) > 0.26f || MathF.Abs(v.A.Y - u.B.Y) > 0.26f)) continue;

                float dx = v.A.X - u.B.X;
                if (dx < -WeldMaxOverlapX || dx > WeldMaxGapX) continue;
                if (dx < 0f ? (v.B.X <= u.B.X + 0.02f || v.A.X <= u.A.X + 0.01f) : v.B.X <= u.B.X + GeometryEps) continue;

                float absDy = MathF.Abs(v.A.Y - u.B.Y);
                if (absDy > WeldMaxStepY) continue;

                if (dx > 0.04f)
                {
                    if (absDy / dx > WeldMaxBridgeSlope) continue;
                }
                else
                {
                    float evalY = dx < 0f ? (u.A.Y + (v.A.X - u.A.X) * u.Slope) : u.B.Y;
                    if (MathF.Abs(v.A.Y - evalY) > WeldMaxVerticalStepNear) continue;
                }

                if (dx > 0.015f && WallBlocksBridge(geo, u.B, v.A)) continue;
                if (dx > GeometryEps)
                {
                    if (u.Shape == v.Shape) continue;
                    bridgeCuts.Clear();
                    CollectPlacementCuts(grid, geo, in hullIndex, ignoreTrim, receivers, u.B, v.A, u.Shape, v.Shape, bridgeNeighbors, bridgeCuts);
                    if (bridgeCuts.Count != 0) continue;
                }

                candidateEdges.Add(new WeldEdge(i, j, MathF.Abs(dx) + 1.6f * absDy + 0.10f * MathF.Abs(u.Slope - v.Slope)));
            }
        }

        candidateEdges.Sort(static (x, y) =>
        {
            int cmp = x.Score.CompareTo(y.Score);
            if (cmp != 0) return cmp;
            cmp = x.From.CompareTo(y.From);
            return cmp != 0 ? cmp : x.To.CompareTo(y.To);
        });

        for (int k = 0; k < candidateEdges.Count; k++)
        {
            WeldEdge edge = candidateEdges[k];
            if (nextSeg[edge.From] >= 0 || prevSeg[edge.To] >= 0) continue;
            bool cycle = false;
            for (int walk = edge.To; walk >= 0; walk = nextSeg[walk])
            {
                if (walk == edge.From) { cycle = true; break; }
            }
            if (cycle) continue;
            nextSeg[edge.From] = edge.To;
            prevSeg[edge.To] = edge.From;
        }

        List<SnowChain> allChains = new(Math.Max(16, m / 2));
        List<SnowChainSegment> allSegments = new(m + m / 2);
        List<SnowTopologyNode> allNodes = new(m * 16);
        List<CandidateSegment> chainScratch = new(32);

        float bLeft = float.PositiveInfinity, bRight = float.NegativeInfinity;
        float bBottom = float.PositiveInfinity, bTop = float.NegativeInfinity;
        int totalWelds = 0, totalEaves = 0, totalWalls = 0, totalAtlasChunks = 0;
        float maxChainLength = 0f;

        for (int start = 0; start < m; start++)
        {
            if (prevSeg[start] >= 0) continue;
            chainScratch.Clear();
            for (int cur = start; cur >= 0; cur = nextSeg[cur]) chainScratch.Add(exposed[cur]);

            int segStart = allSegments.Count;
            int weldedHere = 0;
            bool hasGates = false;
            bool chainStationOwned = (chainScratch[0].Flags & SnowNodeFlags.StationOwned) != 0;

            for (int k = 0; k < chainScratch.Count; k++)
            {
                CandidateSegment seg = chainScratch[k];
                if ((seg.Flags & SnowNodeFlags.Gate) != 0) hasGates = true;
                if (k == 0)
                {
                    allSegments.Add(new SnowChainSegment(seg.A, seg.B, seg.Shape, seg.Flags, isWeldStart: false));
                    continue;
                }

                SnowChainSegment prev = allSegments[^1];
                float dx = seg.A.X - prev.B.X;
                float dy = seg.A.Y - prev.B.Y;
                weldedHere++;

                if (dx > 0.004f)
                {
                    SnowNodeFlags bridgeFlags = (prev.Flags & SnowNodeFlags.StationOwned) | SnowNodeFlags.Bridge;
                    allSegments.Add(new SnowChainSegment(prev.B, seg.A, prev.Shape, bridgeFlags, isWeldStart: true));
                    allSegments.Add(new SnowChainSegment(seg.A, seg.B, seg.Shape, seg.Flags, isWeldStart: false));
                }
                else if (dx < -0.004f)
                {
                    float xJoin = ComputeOverlapJoinX(prev.A, prev.B, prev.Slope, seg.A, seg.B, seg.Slope);
                    float yJoinPrev = prev.A.Y + (xJoin - prev.A.X) * prev.Slope;
                    float yJoinNext = seg.A.Y + (xJoin - seg.A.X) * seg.Slope;
                    float yDiff = MathF.Abs(yJoinPrev - yJoinNext);

                    if (yDiff <= 0.015f)
                    {
                        Vec2 joinPt = new(xJoin, MathF.Max(yJoinPrev, yJoinNext));
                        if (joinPt.X - prev.A.X > GeometryEps)
                            allSegments[^1] = new SnowChainSegment(prev.A, joinPt, prev.Shape, prev.Flags, prev.IsWeldStart);
                        else
                            allSegments.RemoveAt(allSegments.Count - 1);
                        if (seg.B.X - joinPt.X > GeometryEps)
                            allSegments.Add(new SnowChainSegment(joinPt, seg.B, seg.Shape, seg.Flags, isWeldStart: true));
                    }
                    else
                    {
                        EmitBevelBridge(allSegments, prev, in seg, xJoin, xJoin, yDiff, 0.30f);
                    }
                }
                else if (MathF.Abs(dy) <= 0.015f)
                {
                    Vec2 shared = new(0.5f * (prev.B.X + seg.A.X), 0.5f * (prev.B.Y + seg.A.Y));
                    if (shared.X - prev.A.X > GeometryEps)
                        allSegments[^1] = new SnowChainSegment(prev.A, shared, prev.Shape, prev.Flags, prev.IsWeldStart);
                    if (seg.B.X - shared.X > GeometryEps)
                        allSegments.Add(new SnowChainSegment(shared, seg.B, seg.Shape, seg.Flags, isWeldStart: true));
                }
                else
                {
                    EmitBevelBridge(allSegments, prev, in seg, prev.B.X, seg.A.X, MathF.Abs(dy), 0.25f);
                }
            }

            int segCount = allSegments.Count - segStart;
            if (segCount <= 0) continue;

            float cLeft = float.PositiveInfinity, cRight = float.NegativeInfinity;
            float cBottom = float.PositiveInfinity, cTop = float.NegativeInfinity;
            float arcLen = 0f;
            for (int s = segStart; s < segStart + segCount; s++)
            {
                SnowChainSegment seg = allSegments[s];
                cLeft = MathF.Min(cLeft, seg.A.X);
                cRight = MathF.Max(cRight, seg.B.X);
                cBottom = MathF.Min(cBottom, MathF.Min(seg.A.Y, seg.B.Y));
                cTop = MathF.Max(cTop, MathF.Max(seg.A.Y, seg.B.Y));
                arcLen += seg.ArcLength;
            }
            float lengthX = cRight - cLeft;
            if (lengthX < MinChainLengthX)
            {
                if (trace != null)
                {
                    for (int s = segStart; s < segStart + segCount; s++)
                        trace("short chain", allSegments[s].Shape, allSegments[s].A, allSegments[s].B, -1);
                }
                allSegments.RemoveRange(segStart, segCount);
                continue;
            }

            SnowChainSegment firstSeg = allSegments[segStart];
            SnowChainSegment lastSeg = allSegments[segStart + segCount - 1];
            bool chainIsIndoor = (firstSeg.Flags & SnowNodeFlags.IndoorReceiver) != 0;
            // Ignore doors/hatches (gates) and small trim/gaps when classifying solid retaining walls so doorways & hatch edges never get 90-degree cliff cuts.
            // Indoor receiver chains (under hatches & inside doorways) always use FreeEave so spilled drifts never terminate in a 90-degree vertical wall.
            float leftWall = chainIsIndoor ? 0f : MathF.Max(
                geo.SnowRetainingHeight(firstSeg.A.X - 0.03f, firstSeg.A.Y, 2.2f, ignoreThinVertical: true, ignoreGates: true),
                geo.SnowRetainingHeight(firstSeg.A.X - 0.075f, firstSeg.A.Y, 2.2f, ignoreThinVertical: true, ignoreGates: true));
            float rightWall = chainIsIndoor ? 0f : MathF.Max(
                geo.SnowRetainingHeight(lastSeg.B.X + 0.03f, lastSeg.B.Y, 2.2f, ignoreThinVertical: true, ignoreGates: true),
                geo.SnowRetainingHeight(lastSeg.B.X + 0.075f, lastSeg.B.Y, 2.2f, ignoreThinVertical: true, ignoreGates: true));
            SnowEndKind leftEnd = leftWall >= 0.22f ? SnowEndKind.Wall : SnowEndKind.FreeEave;
            SnowEndKind rightEnd = rightWall >= 0.22f ? SnowEndKind.Wall : SnowEndKind.FreeEave;

            int chainId = allChains.Count;
            int nodeStart = allNodes.Count;
            SampleChainNodes(grid, geo, allSegments, segStart, segCount, chainId, leftEnd, rightEnd, allNodes);
            int nodeCount = allNodes.Count - nodeStart;
            if (nodeCount < 2)
            {
                allNodes.RemoveRange(nodeStart, nodeCount);
                allSegments.RemoveRange(segStart, segCount);
                continue;
            }

            int atlasChunks = (nodeCount + MaxNodesPerAtlasChunk - 1) / MaxNodesPerAtlasChunk;
            WeatherRect chainBounds = new(cLeft, cBottom, cRight, cTop);
            allChains.Add(new SnowChain(
                chainId, nodeStart, nodeCount, segStart, segCount, weldedHere, atlasChunks,
                in chainBounds, firstSeg.A, lastSeg.B, firstSeg.Normal, lastSeg.Normal,
                lengthX, arcLen, leftWall, rightWall, leftEnd, rightEnd, chainStationOwned, hasGates));

            bLeft = MathF.Min(bLeft, cLeft);
            bRight = MathF.Max(bRight, cRight);
            bBottom = MathF.Min(bBottom, cBottom);
            bTop = MathF.Max(bTop, cTop);
            totalWelds += weldedHere;
            if (leftEnd == SnowEndKind.FreeEave) totalEaves++; else totalWalls++;
            if (rightEnd == SnowEndKind.FreeEave) totalEaves++; else totalWalls++;
            totalAtlasChunks += atlasChunks;
            if (lengthX > maxChainLength) maxChainLength = lengthX;
        }

        SnowChain[] chainsArr = allChains.ToArray();
        SnowChainSegment[] segmentsArr = allSegments.ToArray();
        SnowTopologyNode[] nodesArr = allNodes.ToArray();

        ulong hash = 14695981039346656037UL;
        hash = (hash ^ (uint)chainsArr.Length) * 1099511628211UL;
        for (int i = 0; i < chainsArr.Length; i++)
        {
            ref readonly SnowChain c = ref chainsArr[i];
            hash = (hash ^ (uint)c.NodeCount ^ ((ulong)c.LeftEnd << 32) ^ ((ulong)c.RightEnd << 40)) * 1099511628211UL;
            hash = (hash ^ BitConverter.SingleToUInt32Bits(MathF.Round(c.LeftPoint.X, 3))) * 1099511628211UL;
            hash = (hash ^ BitConverter.SingleToUInt32Bits(MathF.Round(c.LeftPoint.Y, 3))) * 1099511628211UL;
            hash = (hash ^ BitConverter.SingleToUInt32Bits(MathF.Round(c.RightPoint.X, 3))) * 1099511628211UL;
            hash = (hash ^ BitConverter.SingleToUInt32Bits(MathF.Round(c.RightPoint.Y, 3))) * 1099511628211UL;
        }

        SnowTopologyStats stats = new(
            inputPolygons, filteredThinTrim, rejectedButtCaps, rawUpwardEdges,
            postEnvelopeCount, exposed.Count, chainsArr.Length, nodesArr.Length,
            totalWelds, totalEaves, totalWalls, totalAtlasChunks, maxChainLength);
        WeatherRect totalBounds = chainsArr.Length > 0 ? new WeatherRect(bLeft, bBottom, bRight, bTop) : grid.Bounds;
        return new SnowTopology(grid, chainsArr, segmentsArr, nodesArr, stats, hash, stationOnly, totalBounds);
    }

    private static void EmitBevelBridge(
        List<SnowChainSegment> allSegments, SnowChainSegment prev, in CandidateSegment seg,
        float prevRefX, float nextRefX, float yDiff, float trimRatio)
    {
        float desiredHalf = Math.Clamp(yDiff * 0.45f, 0.025f, 0.06f);
        float trimPrev = MathF.Min(desiredHalf, MathF.Max(0f, prevRefX - prev.A.X) * trimRatio);
        float trimNext = MathF.Min(desiredHalf, MathF.Max(0f, seg.B.X - nextRefX) * trimRatio);
        float pxEnd = prevRefX - trimPrev;
        float nxStart = nextRefX + trimNext;
        Vec2 pEnd = new(pxEnd, prev.A.Y + (pxEnd - prev.A.X) * prev.Slope);
        Vec2 nStart = new(nxStart, seg.A.Y + (nxStart - seg.A.X) * seg.Slope);

        if (pEnd.X - prev.A.X > GeometryEps)
            allSegments[^1] = new SnowChainSegment(prev.A, pEnd, prev.Shape, prev.Flags, prev.IsWeldStart);
        else
            pEnd = prev.A;

        if (nStart.X - pEnd.X > GeometryEps)
        {
            SnowNodeFlags bridgeFlags = (prev.Flags & SnowNodeFlags.StationOwned) | SnowNodeFlags.Bridge;
            allSegments.Add(new SnowChainSegment(pEnd, nStart, prev.Shape, bridgeFlags, isWeldStart: true));
        }
        if (seg.B.X - nStart.X > GeometryEps)
            allSegments.Add(new SnowChainSegment(nStart, seg.B, seg.Shape, seg.Flags, isWeldStart: false));
    }

    private static float ComputeOverlapJoinX(Vec2 a0, Vec2 a1, float slopeA, Vec2 b0, Vec2 b1, float slopeB)
    {
        float lo = MathF.Max(a0.X + GeometryEps, b0.X);
        float hi = MathF.Min(a1.X, b1.X - GeometryEps);
        if (hi <= lo) return 0.5f * (b0.X + a1.X);

        float denom = slopeA - slopeB;
        if (MathF.Abs(denom) > 1e-4f)
        {
            float xCross = lo - ((a0.Y + (lo - a0.X) * slopeA) - (b0.Y + (lo - b0.X) * slopeB)) / denom;
            if (xCross >= lo && xCross <= hi) return xCross;
        }
        return 0.5f * (lo + hi);
    }

    private static bool WallBlocksBridge(WeatherGeometry geo, Vec2 b, Vec2 c)
    {
        Vec2 p0 = new(b.X + 0.005f, b.Y + 0.06f);
        Vec2 p1 = new(c.X - 0.005f, c.Y + 0.06f);
        if (p1.X <= p0.X || geo.SnowSegmentClear(p0, p1, includeGates: false, ignoreThinVertical: true))
            return false;

        float highY = MathF.Max(b.Y, c.Y) + 0.24f;
        return !geo.SnowSegmentClear(new Vec2(b.X + 0.005f, highY), new Vec2(c.X - 0.005f, highY), includeGates: false, ignoreThinVertical: true);
    }

    private static void SampleChainNodes(
        WeatherGrid grid, WeatherGeometry geo, List<SnowChainSegment> segments,
        int segStart, int segCount, int chainId, SnowEndKind leftEnd, SnowEndKind rightEnd,
        List<SnowTopologyNode> output)
    {
        int nodeStart = output.Count;
        float runningArc = 0f;
        int localIdx = 0;
        bool leftFree = leftEnd == SnowEndKind.FreeEave;
        bool rightFree = rightEnd == SnowEndKind.FreeEave;

        for (int s = segStart; s < segStart + segCount; s++)
        {
            SnowChainSegment seg = segments[s];
            float spanX = seg.B.X - seg.A.X;
            if (spanX <= GeometryEps) continue;
            int steps = SegmentColumns(spanX, segCount);
            float stepX = spanX / steps;
            float segArc = seg.ArcLength;
            float stepArc = segArc / steps;
            Vec2 segTangent = new(seg.Normal.Y, -seg.Normal.X);
            float inwardReach = MathF.Min(0.32f, 0.5f * spanX);
            bool isBridgeSeg = (seg.Flags & SnowNodeFlags.Bridge) != 0;
            float bridgeTopY = isBridgeSeg ? MathF.Max(seg.A.Y, seg.B.Y) : 0f;
            float prevNy = s > segStart ? MathF.Max(0.45f, segments[s - 1].Normal.Y) : MathF.Max(0.45f, seg.Normal.Y);
            float nextNy = s + 1 < segStart + segCount ? MathF.Max(0.45f, segments[s + 1].Normal.Y) : MathF.Max(0.45f, seg.Normal.Y);
            float prevNx = s > segStart ? segments[s - 1].Normal.X : seg.Normal.X;
            float nextNx = s + 1 < segStart + segCount ? segments[s + 1].Normal.X : seg.Normal.X;

            for (int k = 0; k < steps; k++)
            {
                float bridgeT = isBridgeSeg ? (k + 0.5f) / steps : 0f;
                float nodeNx = isBridgeSeg ? prevNx + (nextNx - prevNx) * bridgeT : seg.Normal.X;
                float nodeNy = isBridgeSeg ? MathF.Max(0.45f, prevNy + (nextNy - prevNy) * bridgeT) : MathF.Max(0.45f, seg.Normal.Y);
                float x = seg.A.X + (k + 0.5f) * stepX;
                float y = seg.A.Y + (x - seg.A.X) * seg.Slope;
                float clearance = ComputeClearance(geo, x, isBridgeSeg ? MathF.Max(y, bridgeTopY) : y, 6.0f);
                Vec2 inward = k < (steps >> 1) ? segTangent : new Vec2(-segTangent.X, -segTangent.Y);
                float sky, wind;
                if ((seg.Flags & SnowNodeFlags.IndoorReceiver) != 0)
                {
                    sky = 0f;
                    wind = 0f;
                }
                else
                {
                    IsPointOutdoorExposed(grid, geo, new Vec2(x, y), seg.Normal, inward, inwardReach, out sky, out wind, (seg.Flags & SnowNodeFlags.Gate) != 0);
                }
                float arcPos = runningArc + (k + 0.5f) * stepArc;

                output.Add(new SnowTopologyNode
                {
                    X = x,
                    GroundY = y,
                    NormalX = nodeNx,
                    NormalY = nodeNy,
                    Slope = seg.Slope,
                    Width = stepX,
                    Clearance = clearance,
                    SkyExposure = sky,
                    WindExposure = wind,
                    DistLeftEave = leftFree ? arcPos : float.PositiveInfinity,
                    DistRightEave = rightFree ? arcPos : float.PositiveInfinity,
                    ChainId = chainId,
                    LocalIndex = localIdx++,
                    Shape = seg.Shape,
                    Flags = seg.Flags
                });
            }
            runningArc += segArc;
        }

        Span<SnowTopologyNode> span = CollectionsMarshal.AsSpan(output).Slice(nodeStart);
        if (rightFree)
        {
            for (int i = 0; i < span.Length; i++)
                span[i].DistRightEave = MathF.Max(0f, runningArc - span[i].DistRightEave);
        }
        SmoothChainVisuals(span, segCount > 1);
        // Keep the visibility veto separate from smoothed aerodynamic exposure.
        // Sheltered nodes remain receivers for shovels and material in flight.
        for (int i = 0; i < span.Length; i++)
        {
            ref var n = ref span[i];
            Vec2 start = new(n.X, n.GroundY + .012f);
            float rise = MathF.Max(.1f, grid.Bounds.Top - start.Y + 1);
            var rooms = grid.Geometry.IsSnowFoundation(n.Shape) ? grid.OpticalRooms : grid.SnowHulls;
            n.SkyBlocked = n.IsIndoorReceiver || n.IsPlatform || !SkyRay(grid, rooms, start, rise, 0);
            if (n.SkyBlocked) { n.SkyExposure = 0; n.SxLeft = n.SxRight = 1f; continue; }
            // Cosine-weighted 5-ray sky hemisphere mask (-45, -22, 0, +22, +45 deg)
            float cosWeight = 1.0f; // 0 deg
            float cosSum = 1.0f;
            const float c22 = 0.9272f, c45 = 0.7071f;
            if (SkyRay(grid, rooms, start, rise, -0.404f)) cosWeight += c22;
            if (SkyRay(grid, rooms, start, rise, 0.404f)) cosWeight += c22;
            if (SkyRay(grid, rooms, start, rise, -1.0f)) cosWeight += c45;
            if (SkyRay(grid, rooms, start, rise, 1.0f)) cosWeight += c45;
            cosSum += 2f * c22 + 2f * c45;
            n.SkyExposure *= 0.35f + 0.65f * (cosWeight / cosSum);

            // Directional Winstral Sx shelter index (left/right max upwind elevation angle)
            n.SxLeft = ComputeWinstralSx(grid, start, -1f);
            n.SxRight = ComputeWinstralSx(grid, start, 1f);
        }
    }

    private static float ComputeWinstralSx(WeatherGrid grid, Vec2 start, float dir)
    {
        // Probe 4 elevation angles (10, 25, 45, 65 deg) up to 12m upwind: returns max obstructed tan(angle) in [0..1]
        const float reach = 12f;
        float maxShelter = 0f;
        ReadOnlySpan<float> slopes = stackalloc float[] { 0.176f, 0.466f, 1.0f, 2.14f };
        ReadOnlySpan<float> weights = stackalloc float[] { 0.25f, 0.50f, 0.78f, 1.0f };
        for (int s = 0; s < slopes.Length; s++)
        {
            Vec2 end = start + new Vec2(dir * reach, reach * slopes[s]);
            if (!grid.Geometry.SnowSegmentClear(start, end)) maxShelter = weights[s];
        }
        return maxShelter;
    }

    private static bool SkyRay(WeatherGrid grid, ReadOnlySpan<WeatherRect> rooms, Vec2 start, float rise, float slope)
    {
        Vec2 end = start + new Vec2(slope * rise, rise);
        if (!grid.Geometry.SnowSegmentClear(start, end)) return false;
        foreach (var room in rooms)
        {
            float y0 = MathF.Max(0, room.Bottom - start.Y);
            float y1 = MathF.Min(rise, room.Top - start.Y);
            if (y1 <= y0) continue;
            float a = start.X + y0 * slope, b = start.X + y1 * slope;
            if (MathF.Max(a,b) > room.Left && MathF.Min(a,b) < room.Right) return false;
        }
        return true;
    }

    private static void SmoothChainVisuals(Span<SnowTopologyNode> span, bool multiSegment)
    {
        int n = span.Length;
        if (n < 3) return;

        Span<float> skyA = n <= 512 ? stackalloc float[n] : new float[n];
        Span<float> skyB = n <= 512 ? stackalloc float[n] : new float[n];
        Span<float> windA = n <= 512 ? stackalloc float[n] : new float[n];
        Span<float> windB = n <= 512 ? stackalloc float[n] : new float[n];

        for (int i = 0; i < n; i++)
        {
            skyA[i] = span[i].SkyExposure;
            windA[i] = span[i].WindExposure;
        }

        for (int pass = 0; pass < 2; pass++)
        {
            Span<float> srcS = pass == 0 ? skyA : skyB;
            Span<float> dstS = pass == 0 ? skyB : skyA;
            Span<float> srcW = pass == 0 ? windA : windB;
            Span<float> dstW = pass == 0 ? windB : windA;

            dstS[0] = (srcS[0] * 3f + srcS[1]) * 0.25f;
            dstW[0] = (srcW[0] * 3f + srcW[1]) * 0.25f;
            for (int i = 1; i < n - 1; i++)
            {
                if (span[i].Clearance < MinClearanceMetres)
                {
                    dstS[i] = srcS[i];
                    dstW[i] = srcW[i];
                    continue;
                }
                dstS[i] = (srcS[i - 1] + srcS[i] * 2f + srcS[i + 1]) * 0.25f;
                dstW[i] = (srcW[i - 1] + srcW[i] * 2f + srcW[i + 1]) * 0.25f;
            }
            dstS[n - 1] = (srcS[n - 2] + srcS[n - 1] * 3f) * 0.25f;
            dstW[n - 1] = (srcW[n - 2] + srcW[n - 1] * 3f) * 0.25f;
        }

        for (int i = 0; i < n; i++)
        {
            span[i].SkyExposure = skyA[i];
            float w = windA[i];
            if (i > 0 && i < n - 1)
            {
                float dSlope = span[i + 1].Slope - span[i - 1].Slope;
                float denom = MathF.Max(0.04f, span[i].Width * 2f);
                float curvature = Math.Clamp(dSlope / denom, -4f, 4f);
                w = Math.Clamp(w * (1f - curvature * 0.045f), 0f, 1f);
            }
            span[i].WindExposure = w;
        }

        if (!multiSegment) return;

        Span<float> nxA = skyA;
        Span<float> nyA = windA;
        Span<float> nxB = skyB;
        Span<float> nyB = windB;

        for (int i = 0; i < n; i++)
        {
            nxA[i] = span[i].NormalX;
            nyA[i] = span[i].NormalY;
        }

        for (int pass = 0; pass < 2; pass++)
        {
            Span<float> sx = pass == 0 ? nxA : nxB;
            Span<float> sy = pass == 0 ? nyA : nyB;
            Span<float> dx = pass == 0 ? nxB : nxA;
            Span<float> dy = pass == 0 ? nyB : nyA;

            dx[0] = sx[0];
            dy[0] = sy[0];
            for (int i = 1; i < n - 1; i++)
            {
                float cx = sx[i], cy = sy[i];
                float wx = cx * 2f, wy = cy * 2f;
                if (sx[i - 1] * cx + sy[i - 1] * cy > 0.55f) { wx += sx[i - 1]; wy += sy[i - 1]; }
                else { wx += cx; wy += cy; }
                if (sx[i + 1] * cx + sy[i + 1] * cy > 0.55f) { wx += sx[i + 1]; wy += sy[i + 1]; }
                else { wx += cx; wy += cy; }
                float inv = 1f / MathF.Max(1e-5f, MathF.Sqrt(wx * wx + wy * wy));
                dx[i] = wx * inv;
                dy[i] = MathF.Max(0.45f, wy * inv);
            }
            dx[n - 1] = sx[n - 1];
            dy[n - 1] = sy[n - 1];
        }

        for (int i = 0; i < n; i++)
        {
            span[i].NormalX = nxA[i];
            span[i].NormalY = nyA[i];
        }
    }

    private static float ComputeClearance(WeatherGeometry geo, float x, float y, float maxReach)
    {
        const float eps = 0.025f;
        if (!geo.SnowImpact(new Vec2(x, y + eps), new Vec2(x, y + maxReach), out float t, out _, ignoreThinVertical: true))
            return maxReach;
        return t * (maxReach - eps) + eps;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<SnowChainSegment> ChainSegments(int chainId)
    {
        ref readonly SnowChain c = ref Chains[chainId];
        return Segments.AsSpan(c.SegmentStart, c.SegmentCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<SnowTopologyNode> ChainNodes(int chainId)
    {
        ref readonly SnowChain c = ref Chains[chainId];
        return Nodes.AsSpan(c.NodeStart, c.NodeCount);
    }

    // Geometry, conservative remeshing, and the GPU atlas must agree even at
    // half-integer boundaries: x / .04f and x * 25f can round differently.
    internal static int SegmentColumns(float spanX, int count) =>
        Math.Max(count == 1 ? 2 : 1, (int)MathF.Round(spanX * InvNodeSpacing));

    // LayoutHash is the existing wire fingerprint of chain endpoints/counts.
    // It is NOT evidence that each fixture/segment at a given index survived.
    internal bool SameSupports(SnowTopology other)
    {
        if (other == null || LayoutHash != other.LayoutHash || Nodes.Length != other.Nodes.Length ||
            Segments.Length != other.Segments.Length || Chains.Length != other.Chains.Length) return false;
        for (int c = 0; c < Chains.Length; c++)
            if (Chains[c].SegmentCount != other.Chains[c].SegmentCount || Chains[c].NodeCount != other.Chains[c].NodeCount)
                return false;
        for (int i = 0; i < Segments.Length; i++)
        {
            ref readonly var a = ref Segments[i];
            ref readonly var b = ref other.Segments[i];
            if (a.A.X != b.A.X || a.A.Y != b.A.Y || a.B.X != b.B.X || a.B.Y != b.B.Y ||
                a.Flags != b.Flags || Grid.Geometry.SnowOwner(a.Shape) != other.Grid.Geometry.SnowOwner(b.Shape) ||
                Grid.Geometry.SnowSurfaceId(a.Shape) != other.Grid.Geometry.SnowSurfaceId(b.Shape)) return false;
        }
        return true;
    }

    // Same physical address space does not imply the same live collision or
    // gate binding. In particular a harmless polygon insertion can reindex all
    // subsequent shapes. The caller adopts the replacement topology wholesale
    // only when its cached solver limits and the journal's gate order agree.
    internal bool CanRebind(SnowTopology other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (!SameSupports(other) || Grid.Gates != other.Grid.Gates ||
            Grid.Bounds.Left != other.Grid.Bounds.Left || Grid.Bounds.Right != other.Grid.Bounds.Right ||
            Grid.Bounds.Bottom != other.Grid.Bounds.Bottom || Grid.Bounds.Top != other.Grid.Bounds.Top ||
            !Grid.SameSnowDomain(other.Grid)) return false;
        for (int gate = 0; gate < Grid.Gates; gate++)
        {
            int a = Grid.GateShape(gate), b = other.Grid.GateShape(gate);
            if (Grid.Geometry.SnowSurfaceId(a) != other.Grid.Geometry.SnowSurfaceId(b) ||
                Grid.Geometry.SnowOwner(a) != other.Grid.Geometry.SnowOwner(b) ||
                ((Grid.Geometry.GateFlags(a) ^ other.Grid.Geometry.GateFlags(b)) & 6) != 0) return false;
        }
        for (int c = 0; c < Chains.Length; c++)
        {
            ref readonly var a = ref Chains[c];
            ref readonly var b = ref other.Chains[c];
            if (a.LeftWallHeight != b.LeftWallHeight || a.RightWallHeight != b.RightWallHeight) return false;
        }
        for (int i = 0; i < Nodes.Length; i++)
        {
            ref readonly var a = ref Nodes[i];
            ref readonly var b = ref other.Nodes[i];
            if (a.Clearance != b.Clearance || a.SkyBlocked != b.SkyBlocked ||
                a.SkyExposure != b.SkyExposure || a.WindExposure != b.WindExposure) return false;
        }
        return true;
    }

    internal bool SameShapeBindings(SnowTopology other)
    {
        for (int i = 0; i < Segments.Length; i++)
            if (Segments[i].Shape != other.Segments[i].Shape) return false;
        return true;
    }

    public int QueryChainsX(float leftX, float rightX, Span<int> output) =>
        spatial.QueryX(leftX, rightX, Chains, output);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int BinarySearchChainX(in SnowChain ch, float x)
    {
        int count = ch.NodeCount;
        if (count <= 1) return 0;

        ref float xBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(nodeX), ch.NodeStart);
        float firstX = xBase;
        if (x <= firstX) return 0;
        if (x >= Unsafe.Add(ref xBase, count - 1)) return count - 1;

        int guess = Math.Clamp((int)((x - firstX) * InvNodeSpacing), 0, count - 1);
        float gx = Unsafe.Add(ref xBase, guess);
        int lo, hi;
        if (gx < x)
        {
            if (guess + 1 < count && Unsafe.Add(ref xBase, guess + 1) >= x)
                return (Unsafe.Add(ref xBase, guess + 1) - x) < (x - gx) ? guess + 1 : guess;
            lo = guess + 1;
            hi = count - 1;
        }
        else
        {
            if (guess > 0 && Unsafe.Add(ref xBase, guess - 1) <= x)
                return (x - Unsafe.Add(ref xBase, guess - 1)) < (gx - x) ? guess - 1 : guess;
            lo = 0;
            hi = guess;
        }

        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (Unsafe.Add(ref xBase, mid) < x) lo = mid + 1;
            else hi = mid;
        }
        if (lo > 0 && MathF.Abs(Unsafe.Add(ref xBase, lo - 1) - x) < MathF.Abs(Unsafe.Add(ref xBase, lo) - x))
            lo--;
        return lo;
    }

    public int FindClosestNode(Vec2 point, float above, float below, float maxHalfX = 0.24f)
    {
        if (Chains.Length == 0) return -1;
        Span<int> hits = stackalloc int[64];
        int count = spatial.QueryX(point.X - maxHalfX, point.X + maxHalfX, Chains, hits);
        int best = -1;
        float bestScore = float.PositiveInfinity;
        ref SnowChain chainsRef = ref MemoryMarshal.GetArrayDataReference(Chains);
        ref SnowTopologyNode nodesRef = ref MemoryMarshal.GetArrayDataReference(Nodes);

        for (int h = 0; h < count; h++)
        {
            ref readonly SnowChain ch = ref Unsafe.Add(ref chainsRef, hits[h]);
            if (point.Y < ch.Bounds.Bottom - above - 0.5f || point.Y > ch.Bounds.Top + below + 3.5f) continue;

            int local = BinarySearchChainX(in ch, point.X);
            int lo = Math.Max(0, local - 2);
            int hi = Math.Min(ch.NodeCount - 1, local + 2);
            for (int k = lo; k <= hi; k++)
            {
                int idx = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref Unsafe.Add(ref nodesRef, idx);
                float dx = MathF.Abs(nd.X - point.X);
                if (dx > maxHalfX) continue;
                float dy = point.Y - nd.GroundAt(point.X);
                if (dy < -above || dy > below) continue;
                float score = dx * 2.2f + MathF.Abs(dy);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = idx;
                }
            }
        }
        return best;
    }
}
