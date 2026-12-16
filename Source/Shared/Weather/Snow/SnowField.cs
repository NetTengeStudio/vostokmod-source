using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vostok.Core;

namespace Vostok.Weather.Snow;

public readonly struct SnowDepressionEvent
{
    public readonly Vec2 Position;
    public readonly Vec2 Normal;
    public readonly float DeltaDepth;
    public readonly float VelocityX;
    public readonly float Compaction;
    public readonly float CrustBroken;
    public readonly float Stain;
    public readonly byte Kind;

    public SnowDepressionEvent(
        Vec2 position, Vec2 normal, float deltaDepth, float velocityX,
        float compaction, float crustBroken, float stain, byte kind)
    {
        Position = position;
        Normal = normal;
        DeltaDepth = deltaDepth;
        VelocityX = velocityX;
        Compaction = compaction;
        CrustBroken = crustBroken;
        Stain = stain;
        Kind = kind;
    }
}

public sealed partial class SnowField
{
    public const float MinRenderDepth = 0.003f;
    public const float MinSupportDepth = 0.015f;
    public const float TireFlightMinimumVolume = 0.0008f;
    public const float MaxWireDepth = 3.20f;
    public const float InvMaxWireDepth = 1f / MaxWireDepth;

    public const float OpenDeckEquilibrium = 0.38f;
    public const float WallDriftEquilibrium = 1.38f;
    public const float ResidualTreadFloor = 0.042f;
    public const float MaxSnowSlope = 0.64f;

    private const float MaxSlumpTransferFraction = 0.18f;
    private const int WeatherSliceMinNodes = 512;
    private const int MaxDepressionEvents = 128;
    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;
    internal const int ProfileBlockSize = 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float CohesiveWallSlope(float density, float crust, float stepH, float baseRepose, float columnH) =>
        SurfaceYieldSlope(SnowMaterial.CompactionMetric(density), crust, baseRepose, 0f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SurfaceYieldSlope(float compaction, float crust, float baseRepose, float wetness)
    {
        float powderSlope = Math.Clamp(baseRepose + .40f + wetness * .32f, .85f, 1.35f);
        float bond = SmoothStep(.14f, .25f, MathF.Max(compaction, MathF.Max(crust, wetness * .55f)));
        return powderSlope + (2.14f - powderSlope) * bond;
    }

    public readonly SnowTopology Topology;
    public readonly WeatherConfig Config;
    public WeatherGrid Grid => replayGrid ?? Topology.Grid;
    public float MaximumDepth => MathF.Min(MaxWireDepth, MathF.Max(0.5f, Config?.MaximumDepth ?? 3.0f));

    public readonly float[] HBack;
    public readonly float[] HTread;
    public readonly float[] Density;
    public readonly float[] ActiveCompaction;
    public readonly float[] Crust;
    public readonly float[] Stain;
    public readonly float[] FrontMask;
    public readonly float[] Airborne;
    public readonly float[] PredDeltaBack;
    public readonly float[] PredDeltaTread;

    public bool HasActivePrediction => activePredNodes.Count > 0;
    public readonly SnowFlights Flights = new();
    internal SnowJournal Journal;
    internal readonly RotorSnowLift RotorLift = new();
    public Func<Vec2, Vec2> ExternalWind { get; set; }
    public Func<Vec2, Vec2, (bool Hit, Vec2 Point, Vec2 Normal)> CharacterFallHit { get; set; }

    private readonly ulong[] chainStamps;
    private readonly ulong[] resetStamps, blockStamps;
    private ulong surfaceClock;
    private readonly float[] chainMaxHeight;
    private readonly float[] nodeNaturalCap;
    private readonly float[] nodeHardCap;
    private readonly float[] nodeShelter;
    private readonly float[] baseFrontMask;
    private readonly float[] vehicleFrontCut;
    private readonly double[] weatherVisitedAt;
    private readonly float[] pendingSnowfall;
    private readonly float[] pendingRefill;
    private int[] steepRoofChains = Array.Empty<int>();
    private int[] gateChains = Array.Empty<int>();

    internal const float DefaultPredictionHold = 0.42f;
    internal const uint MaxPredictionHoldTicks = 48;

    private readonly bool[] predActive;
    private readonly List<int> activePredNodes = new(128);
    private readonly uint[] predTick;
    private uint lastConfirmedTick;

    public readonly double[] PowderMass, CompactedMass;
    public readonly float[] MeltFilm, HFront;
    private readonly ulong[] activeBlockBits;
    private readonly float[] predictionHold;
    private readonly bool[] pressedTread;
    private float gravityClock;
    private readonly bool[] slumpQueued;
    private List<int> slumpQueue = new(256);
    private List<int> nextSlumpQueue = new(256);
    private readonly float[] deltaVol;
    private readonly double[] deltaMass, deltaPacked, outgoingMass;
    private readonly double[] deltaStainMass;
    private readonly int[] slumpTouched;
    private readonly bool[] transferTouched;
    private int slumpTouchedCount;

    private readonly List<SnowDepressionEvent> depressions = new(MaxDepressionEvents);
    private double weatherClock;
    private int weatherCursor, weatherNodeOffset;
    private float avalancheClock;
    private float snowWetness;
    private bool saltationWasActive;

    public int Count => Topology.Nodes.Length;
    public uint Revision { get; private set; }
    public uint AirRevision { get; private set; }
    public long SlumpVisits { get; private set; }
    public long SlumpTransfers { get; private set; }
    public double TotalSnowfallMass { get; private set; }
    public double TotalErodedMass { get; private set; }

    public event Action<int, bool> NodeChanged;

    public SnowField(SnowTopology topology, WeatherConfig config = null)
    {
        Topology = topology ?? throw new ArgumentNullException(nameof(topology));
        Config = config;

        int n = topology.Nodes.Length;
        activePredNodes.EnsureCapacity(n);
        slumpQueue.EnsureCapacity(n);
        nextSlumpQueue.EnsureCapacity(n);
        HBack = new float[n];
        HTread = new float[n];
        Density = new float[n];
        ActiveCompaction = new float[n];
        Crust = new float[n];
        Stain = new float[n];
        FrontMask = new float[n];
        Airborne = new float[n];
        PredDeltaBack = new float[n];
        PredDeltaTread = new float[n];

        predActive = new bool[n];
        nodeNaturalCap = new float[n];
        nodeHardCap = new float[n];
        nodeShelter = new float[n];
        baseFrontMask = new float[n];
        vehicleFrontCut = new float[n];
        weatherVisitedAt = new double[n];
        pendingSnowfall = new float[n];
        pendingRefill = new float[n];

        PowderMass = new double[n];
        CompactedMass = new double[n];
        HFront = new float[n];
        int totalBlocks = (n + 31) >> 5;
        activeBlockBits = new ulong[(totalBlocks + 63) >> 6];
        predictionHold = new float[n];
        predTick = new uint[n];
        pressedTread = new bool[n];
        activePredNodes.EnsureCapacity(n);
        slumpQueue.EnsureCapacity(n);
        nextSlumpQueue.EnsureCapacity(n);
        slumpQueue.EnsureCapacity(n);
        nextSlumpQueue.EnsureCapacity(n);
        slumpQueued = new bool[n];
        deltaVol = new float[n];
        deltaMass = new double[n];
        deltaPacked = new double[n];
        outgoingMass = new double[n];
        MeltFilm = new float[n];
        deltaStainMass = new double[n];
        slumpTouched = new int[n];
        transferTouched = new bool[n];

        int chainCount = topology.Chains.Length;
        chainStamps = new ulong[chainCount];
        resetStamps = new ulong[chainCount];
        blockStamps = new ulong[(n + ProfileBlockSize - 1) / ProfileBlockSize];
        chainMaxHeight = new float[chainCount];

        Array.Fill(Density, SnowMaterial.FreshDensity);
        Array.Fill(FrontMask, 1f);
        Array.Fill(baseFrontMask, 1f);
        PrecomputeStructuralLimits();
    }

    private void PrecomputeStructuralLimits()
    {
        float maxD = MaximumDepth;
        float repose = Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent, 0.35f, 0.95f);
        float gateFade = MathF.Max(0.05f, SnowTuning.GateFadeRadius);
        int fadeNodes = (int)MathF.Ceiling(gateFade / SnowTopology.NodeSpacing) + 1;

        var steepList = new List<int>(8);
        var gateChainList = new List<int>(8);

        for (int c = 0; c < Topology.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[c];
            int start = ch.NodeStart, count = ch.NodeCount;
            float maxChainCap = 0.55f;
            bool hasSteep = false;
            if (ch.HasGates) gateChainList.Add(c);

            for (int k = 0; k < count; k++)
            {
                int idx = start + k;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                if (MathF.Abs(nd.Slope) > 0.34f) hasSteep = true;

                float clr = float.IsFinite(nd.Clearance) ? nd.Clearance : maxD;
                float ny = Math.Clamp(float.IsFinite(nd.NormalY) ? nd.NormalY : 1f, 0.01f, 1f);
                float hard = MathF.Max(0f, MathF.Min(maxD * ny, MathF.Max(0f, clr - 0.04f) * ny));
                nodeHardCap[idx] = hard;

                if (nd.IsBridge)
                {
                    nodeNaturalCap[idx] = -1f;
                    nodeShelter[idx] = 0f;
                    continue;
                }

                if (nd.IsIndoorReceiver)
                {
                    nodeNaturalCap[idx] = 0f;
                    nodeShelter[idx] = 0f;
                    if (hard > maxChainCap) maxChainCap = hard;
                    continue;
                }

                float wallShelter = MathF.Max(
                    EvalWallShelter(ch.LeftEnd, ch.LeftWallHeight, k * SnowTopology.NodeSpacing),
                    EvalWallShelter(ch.RightEnd, ch.RightWallHeight, (count - 1 - k) * SnowTopology.NodeSpacing));
                float expoShelter = Math.Clamp((0.72f - nd.WindExposure) / 0.55f, 0f, 1f);
                float shelter = Math.Clamp(MathF.Max(wallShelter, expoShelter * 0.75f), 0f, 1f);
                nodeShelter[idx] = shelter;

                float eaveDist = MathF.Min(nd.DistLeftEave, nd.DistRightEave);
                float eaveCap = maxD;
                if (float.IsFinite(eaveDist) && eaveDist < 0.85f)
                {
                    float u = Math.Clamp(eaveDist / 0.85f, 0f, 1f);
                    float smooth = u * u * (3f - 2f * u);
                    float reposeCap = 0.018f + eaveDist * repose;
                    float pillowCap = 0.025f + (0.48f * MathF.Sqrt(u) * 0.55f + 0.42f * smooth * 0.45f);
                    eaveCap = MathF.Min(reposeCap, pillowCap);
                }

                float slopeHold = Math.Clamp(1.0f - MathF.Max(0f, MathF.Abs(nd.Slope) - 0.22f) * 0.42f, 0.28f, 1.0f);
                float baseOpenCap = MathF.Max(OpenDeckEquilibrium, Math.Clamp(Config?.InitialDepth ?? OpenDeckEquilibrium, OpenDeckEquilibrium, 0.58f));
                float openCap = baseOpenCap + (WallDriftEquilibrium - baseOpenCap) * shelter;
                float natural = MathF.Min(MathF.Min(openCap * slopeHold, eaveCap), hard * nd.InvNormalY);
                nodeNaturalCap[idx] = MathF.Max(0f, MathF.Min(hard, natural * ny));
                if (hard > maxChainCap) maxChainCap = hard;
            }

            InterpolateNegativeRun(nodeNaturalCap, start, count, OpenDeckEquilibrium * 0.72f);
            SmoothCaps(start, count);
            ApplyStairsFrontMask(start, count, gateFade, fadeNodes);

            chainMaxHeight[c] = maxChainCap;
            if (hasSteep && count >= 4) steepList.Add(c);
        }

        steepRoofChains = steepList.Count > 0 ? steepList.ToArray() : Array.Empty<int>();
        gateChains = gateChainList.Count > 0 ? gateChainList.ToArray() : Array.Empty<int>();
        Array.Copy(baseFrontMask, FrontMask, baseFrontMask.Length);
        RefreshGateFrontMasks();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EvalWallShelter(SnowEndKind end, float wallHeight, float dist)
    {
        if (end != SnowEndKind.Wall || wallHeight < 0.25f) return 0f;
        float reach = Math.Clamp(wallHeight * 2.8f, 1.4f, 4.4f);
        if (dist >= reach) return 0f;
        float t = 1f - dist / reach;
        return t * t * Math.Clamp(wallHeight / 0.9f, 0.35f, 1.0f);
    }

    private void SmoothCaps(int start, int count)
    {
        if (count < 3) return;
        for (int pass = 0; pass < 4; pass++)
        {
            float prev = MathF.Max(0f, nodeNaturalCap[start]);
            for (int k = 1; k < count - 1; k++)
            {
                int idx = start + k;
                float cur = MathF.Max(0f, nodeNaturalCap[idx]);
                float next = MathF.Max(0f, nodeNaturalCap[idx + 1]);
                nodeNaturalCap[idx] = MathF.Max(0f, MathF.Min(nodeHardCap[idx], 0.25f * prev + 0.50f * cur + 0.25f * next));
                prev = cur;
            }
        }
    }

    private void ApplyStairsFrontMask(int start, int count, float gateFade, int fadeNodes)
    {
        for (int k = 0; k < count; k++)
        {
            int idx = start + k;
            if (!Topology.Nodes[idx].IsStairs) continue;
            float sx = Topology.Nodes[idx].X;
            int lo = Math.Max(0, k - fadeNodes), hi = Math.Min(count - 1, k + fadeNodes);
            for (int j = lo; j <= hi; j++)
            {
                int nIdx = start + j;
                float m = SmoothStep(0.02f, gateFade, MathF.Abs(Topology.Nodes[nIdx].X - sx));
                if (m < baseFrontMask[nIdx]) baseFrontMask[nIdx] = m;
            }
        }
    }

    public void RefreshGateFrontMasks()
    {
        if (gateChains.Length == 0) return;
        float gateFade = MathF.Max(0.05f, SnowTuning.GateFadeRadius);
        int fadeNodes = (int)MathF.Ceiling(gateFade / SnowTopology.NodeSpacing) + 1;
        for (int g = 0; g < gateChains.Length; g++)
            RefreshGateChainFrontMask(gateChains[g], gateFade, fadeNodes);
    }

    private void RefreshGateChainFrontMask(int c, float gateFade, int fadeNodes)
    {
        ref readonly SnowChain ch = ref Topology.Chains[c];
        int start = ch.NodeStart, count = ch.NodeCount;
        bool changed = false;

        for (int k = 0; k < count; k++)
        {
            int idx = start + k;
            float desired = MathF.Min(baseFrontMask[idx], 1f - vehicleFrontCut[idx]);
            if (MathF.Abs(FrontMask[idx] - desired) > 0.005f) { FrontMask[idx] = desired; changed = true; }
        }

        for (int k = 0; k < count; k++)
        {
            int idx = start + k;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            if (!nd.IsGate || Supported(idx)) continue;
            float gx = nd.X;
            int lo = Math.Max(0, k - fadeNodes), hi = Math.Min(count - 1, k + fadeNodes);
            for (int j = lo; j <= hi; j++)
            {
                int nIdx = start + j;
                float m = MathF.Min(MathF.Min(baseFrontMask[nIdx], 1f - vehicleFrontCut[nIdx]), SmoothStep(0.02f, gateFade, MathF.Abs(Topology.Nodes[nIdx].X - gx)));
                if (m < FrontMask[nIdx] - 0.002f) { FrontMask[nIdx] = m; changed = true; }
            }
        }

        if (changed) TouchChain(c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ChainStamp(int chainId) => (uint)chainId < (uint)chainStamps.Length ? chainStamps[chainId] : 0UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Mass(int i) => PowderMass[i] + CompactedMass[i];

    private double Volume(int i, float back, float tread) =>
        .5 * Topology.Nodes[i].ArcWidth * ((double)back + tread);

    private double MassShare(int i, double volume) =>
        NodeVolume(i) > 0 ? Mass(i) * Math.Clamp(volume / NodeVolume(i), 0, 1) : 0;

    private double PackedShare(int i, double mass) =>
        Mass(i) > 0 ? CompactedMass[i] * Math.Clamp(mass / Mass(i), 0, 1) : 0;

    // Geometry is a request. At the packing limit the remaining grains support
    // the load. Never destroy mass by clamping the resulting bulk density.
    private void Store(int i, float back, float tread, double mass, double packed, bool press = false)
    {
        if (mass <= 0)
        {
            pressedTread[i] = false;
            PowderMass[i] = CompactedMass[i] = 0;
            HBack[i] = HTread[i] = HFront[i] = MeltFilm[i] = 0;
            Density[i] = SnowMaterial.FreshDensity;
            return;
        }
        back = MathF.Max(0, back);
        tread = Math.Clamp(tread, 0, back);
        double v = Volume(i, back, tread);
        double supported = Math.Clamp(v, mass / SnowMaterial.MaxDensity, mass / SnowMaterial.MinDensity);
        if (v != supported)
        {
            float mean = (float)(supported / Topology.Nodes[i].ArcWidth);
            float bevel = Math.Clamp(.5f * (back - tread), 0, MathF.Max(0, MathF.Min(mean, nodeHardCap[i] - mean)));
            back = mean + bevel;
            tread = mean - bevel;
        }
        float rho = (float)(mass / supported);
        if (press) packed = Math.Max(packed, mass * SnowMaterial.CompactionMetric(rho));
        CompactedMass[i] = Math.Clamp(packed, 0, mass);
        PowderMass[i] = mass - CompactedMass[i];
        HBack[i] = back;
        HTread[i] = tread;
        if (back - tread < .0005f) pressedTread[i] = false;
        HFront[i] = tread + (back - tread) * SnowTuning.FrontLipRatio;
        Density[i] = rho;
    }

    internal void SeedColumn(int i, float back, float tread, float density)
    {
        double mass = Volume(i, back, tread) * density;
        Store(i, back, tread, mass, mass * SnowMaterial.CompactionMetric(density));
        if (mass == 0) Density[i] = density;
        MeltFilm[i] = 0;
    }

    private void Withdraw(int i, float back, float tread, double dm, bool press = false)
    {
        double retained = Math.Max(0, Mass(i) - dm);
        Store(i, back, tread, retained, PackedShare(i, retained), press);
    }

    private double Snowfall(int i, float back, float tread, float freshDensity)
    {
        double increase = Math.Max(0, Volume(i, back, tread) - Volume(i, HBack[i], HTread[i]));
        double dm = increase * freshDensity;
        Store(i, back, tread, Mass(i) + dm, CompactedMass[i]);
        MeltFilm[i] *= MathF.Exp(-120 * (float)increase / Topology.Nodes[i].ArcWidth);
        return dm;
    }

    private void TouchNode(int idx)
    {
        blockStamps[idx / ProfileBlockSize] = chainStamps[Topology.Nodes[idx].ChainId] = ++surfaceClock;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TouchChain(int c)
    {
        resetStamps[c] = chainStamps[c] = ++surfaceClock;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong ProfileBlockStamp(int c, int block) => Math.Max(resetStamps[c], blockStamps[block]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float ChainMaxEnvelopeHeight(int chainId) =>
        (uint)chainId < (uint)chainMaxHeight.Length ? MathF.Max(0.95f, chainMaxHeight[chainId] + 0.24f) : 1.15f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float EffectivePerpDepth(int idx) => 0.5f * (HBack[idx] + HTread[idx]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float NodeVolume(int idx) => Topology.Nodes[idx].ArcWidth * EffectivePerpDepth(idx);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float NodeMass(int idx) => (float)Mass(idx);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float VisualBack(int idx)
    {
        float v = HBack[idx] + PredDeltaBack[idx];
        return float.IsFinite(v) ? Math.Clamp(v, 0f, MaxWireDepth) : 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float VisualTread(int idx)
    {
        float b = MathF.Max(0f, VisualBack(idx));
        float v = HTread[idx] + PredDeltaTread[idx];
        return float.IsFinite(v) ? Math.Clamp(v, 0f, b) : 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Depth(int idx) => (uint)idx < (uint)Count ? HBack[idx] * Topology.Nodes[idx].InvNormalY : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float TreadDepth(int idx) => (uint)idx < (uint)Count ? HTread[idx] * Topology.Nodes[idx].InvNormalY : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float FrontDepth(int idx, bool includePrediction = true)
    {
        if ((uint)idx >= (uint)Count) return 0f;
        float invNy = Topology.Nodes[idx].InvNormalY;
        if (!includePrediction) return HFront[idx] * invNy;
        float b = (includePrediction ? VisualBack(idx) : HBack[idx]) * invNy;
        float t = (includePrediction ? VisualTread(idx) : HTread[idx]) * invNy;
        return t + (b - t) * SnowTuning.FrontLipRatio;
    }

    internal float FrontHeightAtX(int support, float x, bool includePrediction = true)
    {
        ref readonly SnowChain chain = ref Topology.Chains[Topology.Nodes[support].ChainId];
        int first = chain.NodeStart, last = first + chain.NodeCount - 1;
        int nearest = first + Topology.BinarySearchChainX(in chain, x);
        int left = Math.Max(first, Topology.Nodes[nearest].X > x ? nearest - 1 : nearest);
        int right = Math.Min(last, left + 1);
        float span = Topology.Nodes[right].X - Topology.Nodes[left].X;
        float f = span > 0f ? Math.Clamp((x - Topology.Nodes[left].X) / span, 0f, 1f) : 0f;
        float f2 = f * f, f3 = f2 * f;
        float p0 = FrontDepth(Math.Max(first, left - 1), includePrediction);
        float p1 = FrontDepth(left, includePrediction);
        float p2 = FrontDepth(right, includePrediction);
        float p3 = FrontDepth(Math.Min(last, right + 1), includePrediction);
        float d0 = p1 - p0, d1 = p2 - p1, d2 = p3 - p2;
        float a0 = MathF.Abs(d0), a1 = MathF.Abs(d1), a2 = MathF.Abs(d2);
        float sgn1 = d1 >= 0f ? 1f : -1f;
        float m1 = (d0 * d1 >= 1e-8f) ? sgn1 * MathF.Min(MathF.Min(a0, a1) * 1.5f, 0.5f * (a0 + a1)) : 0f;
        float m2 = (d1 * d2 >= 1e-8f) ? sgn1 * MathF.Min(MathF.Min(a1, a2) * 1.5f, 0.5f * (a1 + a2)) : 0f;
        float depth = MathF.Max(0f, (2f * f3 - 3f * f2 + 1f) * p1 + (f3 - 2f * f2 + f) * m1
            + (-2f * f3 + 3f * f2) * p2 + (f3 - f2) * m2);
        return Topology.Nodes[nearest].GroundAt(x) + depth;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float CompactionAt(int idx) =>
        (uint)idx < (uint)Count ? MathF.Max(SnowMaterial.CompactionMetric(Density[idx]), ActiveCompaction[idx]) : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float AirborneFraction(int idx) => (uint)idx < (uint)Count ? Airborne[idx] : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool InSnow(Vec2 point)
    {
        int id = FindCover(point, 0f, includePrediction: true);
        if (id < 0) return false;
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[id];
        float g = nd.GroundAt(point.X);
        return point.Y >= g - 0.01f && point.Y <= g + VisualBack(id) * nd.InvNormalY;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MayHitCover(Vec2 a, Vec2 b)
    {
        float minX = MathF.Min(a.X, b.X) - 0.12f, maxX = MathF.Max(a.X, b.X) + 0.12f;
        float minY = MathF.Min(a.Y, b.Y) - 0.12f, maxY = MathF.Max(a.Y, b.Y) + 0.12f;
        if (maxX < Topology.Bounds.Left || minX > Topology.Bounds.Right ||
            minY > Topology.Bounds.Top + MaximumDepth || maxY < Topology.Bounds.Bottom - 0.25f)
            return false;
        Span<int> hits = stackalloc int[32];
        return Topology.QueryChainsX(minX, maxX, hits) > 0;
    }

    public bool TryLeaveLip(int nodeIdx, Vec2 impact, Vec2 normal, float vx, out Vec2 outlet, out float dir)
    {
        outlet = default;
        dir = 0f;
        if ((uint)nodeIdx >= (uint)Count) return false;
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[nodeIdx];
        ref readonly SnowChain ch = ref Topology.Chains[nd.ChainId];

        bool nearLeft = ch.LeftEnd == SnowEndKind.FreeEave && nd.DistLeftEave < 0.22f && (vx <= 0.05f || nd.Slope > 0.22f);
        bool nearRight = ch.RightEnd == SnowEndKind.FreeEave && nd.DistRightEave < 0.22f && (vx >= -0.05f || nd.Slope < -0.22f);
        if (!nearLeft && !nearRight) return false;

        if (nearLeft && (!nearRight || nd.DistLeftEave <= nd.DistRightEave))
        {
            dir = -1f;
            outlet = new Vec2(ch.LeftPoint.X - 0.07f, ch.LeftPoint.Y + 0.02f);
            return true;
        }
        dir = 1f;
        outlet = new Vec2(ch.RightPoint.X + 0.07f, ch.RightPoint.Y + 0.02f);
        return true;
    }

    public void PrepareAirborne(in WeatherState weather, in WeatherRect view, float dt)
    {
        if (Topology.Chains.Length == 0) return;
        float windMag = weather.Wind.Length();
        float windThreshCfg = Config?.WindThreshold ?? 5f;
        float wetPenalty = 1f + snowWetness * 0.65f;
        Span<int> hits = stackalloc int[128];
        int count = Topology.QueryChainsX(view.Left - 1f, view.Right + 1f, hits);
        bool changed = false;

        for (int h = 0; h < count; h++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[hits[h]];
            for (int k = 0; k < ch.NodeCount; k++)
            {
                int idx = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                if (nd.X < view.Left - 1f || nd.X > view.Right + 1f) continue;
                float next = 0f;
                if (HBack[idx] > MinRenderDepth)
                {
                    float w = windMag * nd.WindExposure;
                    bool inWake = false;
                    if (ExternalWind != null)
                    {
                        Vec2 ext = ExternalWind(new Vec2(nd.X, nd.GroundY + HBack[idx] * nd.InvNormalY + 0.08f));
                        inWake = ext.LengthSquared() > 0.01f;
                        w = (weather.Wind * nd.WindExposure + ext).Length();
                    }
                    float crit = SnowMaterial.WindThreshold(windThreshCfg, Density[idx]) * (1f + 0.45f * Crust[idx]) * wetPenalty;
                    float excess = Math.Clamp((w - crit) / MathF.Max(1f, crit), 0f, 4f);
                    next = Math.Clamp(excess * 0.38f + (inWake ? 0.35f : 0f), 0f, 1f);
                }
                if (MathF.Abs(next - Airborne[idx]) > 0.03f) { Airborne[idx] = next; changed = true; }
            }
        }
        if (changed) AirRevision++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float GroundAt(int idx, float x) => Topology.Nodes[idx].GroundAt(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float TopAt(int idx, float x, bool includePrediction = false)
    {
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
        return nd.GroundAt(x) + (includePrediction ? VisualBack(idx) : HBack[idx]) * nd.InvNormalY;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float TreadYAt(int idx, float x, bool includePrediction = false)
    {
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
        return nd.GroundAt(x) + (includePrediction ? VisualTread(idx) : HTread[idx]) * nd.InvNormalY;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Supported(int idx)
    {
        if ((uint)idx >= (uint)Count) return false;
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
        return !nd.IsGate || Grid.Geometry.SupportsSnowAtX(nd.Shape, nd.X);
    }

    public double TotalMass
    {
        get
        {
            double sum = 0.0;
            ReadOnlySpan<SnowTopologyNode> nodes = Topology.Nodes;
            for (int i = 0; i < nodes.Length; i++)
                sum += Mass(i);
            return sum;
        }
    }

    public ulong ComputeStateChecksum()
    {
        ulong h = FnvOffset;
        for (int i = 0; i < Count; i++)
        {
            ReadWireNode(i, out ushort bq, out ushort tq, out byte dq, out byte cq, out byte sq);
            h = (h ^ bq ^ ((ulong)tq << 16) ^ ((ulong)dq << 32) ^ ((ulong)cq << 40) ^ ((ulong)sq << 48)) * FnvPrime;
        }
        return h;
    }

    public ulong ComputeWireChecksum()
    {
        ulong h = FnvOffset;
        for (int i = 0; i < Count; i++)
        {
            ReadWireNode6(i, out ushort bq, out ushort tq, out byte cq, out byte sq);
            h = (h ^ bq ^ ((ulong)tq << 16) ^ ((ulong)cq << 32) ^ ((ulong)sq << 40)) * FnvPrime;
        }
        return h;
    }

    public ulong SurfaceStamp(float leftX, float rightX)
    {
        Span<int> hits = stackalloc int[128];
        int count = Topology.QueryChainsX(leftX, rightX, hits);
        ulong h = FnvOffset;
        for (int i = 0; i < count; i++)
        {
            int c = hits[i];
            ref readonly SnowChain ch = ref Topology.Chains[c];
            int first = (ch.NodeStart + Topology.BinarySearchChainX(in ch, leftX)) / ProfileBlockSize;
            int last = (ch.NodeStart + Topology.BinarySearchChainX(in ch, rightX)) / ProfileBlockSize;
            for (int b = first; b <= last; b++) h = (h ^ ProfileBlockStamp(c, b)) * FnvPrime;
        }
        return h;
    }

    public int FindClosestNode(Vec2 point, float above, float below, float maxHalfX = 0.24f) =>
        Topology.FindClosestNode(point, above, below + MaximumDepth, maxHalfX);

    public int FindGround(Vec2 point, float above, float below)
    {
        if (Topology.Chains.Length == 0) return -1;
        Span<int> hits = stackalloc int[64];
        int count = Topology.QueryChainsX(point.X - 0.20f, point.X + 0.20f, hits);
        int best = -1;
        float bestDist = float.PositiveInfinity;

        for (int h = 0; h < count; h++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[hits[h]];
            if (point.Y < ch.Bounds.Bottom - above - 0.5f || point.Y > ch.Bounds.Top + below + MaxWireDepth) continue;
            int local = Topology.BinarySearchChainX(in ch, point.X);
            int lo = Math.Max(0, local - 2), hi = Math.Min(ch.NodeCount - 1, local + 2);
            for (int k = lo; k <= hi; k++)
            {
                int idx = ch.NodeStart + k;
                if (!Supported(idx)) continue;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                float dx = MathF.Abs(nd.X - point.X);
                if (dx > 0.22f) continue;
                float dy = point.Y - nd.GroundAt(point.X);
                if (dy < -above || dy > below) continue;
                float score = dx * 2.0f + MathF.Abs(dy);
                if (score < bestDist) { bestDist = score; best = idx; }
            }
        }
        return best;
    }

    public int FindCover(Vec2 point, float reachBelow, bool includePrediction = true) =>
        FindCoverCore(point, reachBelow, includePrediction, false);

    // Contacts have a broad tolerance for boots. Applying it to a grain re-captures
    // newly released mass on the next column of the retracting door every tick.
    internal int FlightCover(Vec2 point, bool includePrediction = false) =>
        FindCoverCore(point, 0f, includePrediction, true);

    private int FindCoverCore(Vec2 point, float reachBelow, bool includePrediction, bool exact)
    {
        if (Topology.Chains.Length == 0) return -1;
        Span<int> hits = stackalloc int[64];
        int count = Topology.QueryChainsX(point.X - 0.20f, point.X + 0.20f, hits);
        int best = -1;
        float bestDist = float.PositiveInfinity;

        for (int h = 0; h < count; h++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[hits[h]];
            if (point.Y < ch.Bounds.Bottom - 0.45f || point.Y > ch.Bounds.Top + reachBelow + MaxWireDepth) continue;
            int local = Topology.BinarySearchChainX(in ch, point.X);
            int lo = Math.Max(0, local - 2), hi = Math.Min(ch.NodeCount - 1, local + 2);
            for (int k = lo; k <= hi; k++)
            {
                int idx = ch.NodeStart + k;
                if (!Supported(idx)) continue;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                float dx = MathF.Abs(nd.X - point.X);
                if (dx > (exact ? .5f * nd.Width + .0001f : .22f)) continue;
                float back = includePrediction ? VisualBack(idx) : HBack[idx];
                if (back < MinRenderDepth) continue;
                float g = nd.GroundAt(point.X);
                float top = g + back * nd.InvNormalY;
                if (point.Y < g - (exact ? .001f : .28f) || point.Y > top + reachBelow) continue;
                float score = dx * 2.0f + MathF.Abs(point.Y - top);
                if (score < bestDist) { bestDist = score; best = idx; }
            }
        }
        return best;
    }

    public bool TopUnder(float x, float y, float reachBelow, out float topY, out int bestNode)
    {
        topY = float.NegativeInfinity;
        bestNode = -1;
        if (Topology.Chains.Length == 0) return false;
        Span<int> hits = stackalloc int[64];
        int count = Topology.QueryChainsX(x - 0.10f, x + 0.10f, hits);
        for (int h = 0; h < count; h++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[hits[h]];
            if (x < ch.Bounds.Left - 0.08f || x > ch.Bounds.Right + 0.08f) continue;
            int idx = ch.NodeStart + Topology.BinarySearchChainX(in ch, x);
            if (!Supported(idx)) continue;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            if (MathF.Abs(nd.X - x) > nd.Width * 1.15f) continue;
            float t = nd.GroundAt(x) + VisualBack(idx) * nd.InvNormalY;
            if (t > y + 0.15f || t < y - reachBelow) continue;
            if (t > topY) { topY = t; bestNode = idx; }
        }
        return bestNode >= 0;
    }

    public bool SampleUnderfoot(
        Vec2 point, float below,
        out float verticalDepth, out float treadDepth, out float compaction,
        out float groundY, out float slope)
    {
        int idx = FindCover(point, below, includePrediction: true);
        if (idx < 0) idx = FindGround(point, 0.35f, below + 0.5f);
        if (idx < 0)
        {
            verticalDepth = treadDepth = compaction = groundY = slope = 0f;
            return false;
        }
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
        float invNy = nd.InvNormalY;
        verticalDepth = VisualBack(idx) * invNy;
        treadDepth = VisualTread(idx) * invNy;
        compaction = SnowMaterial.CompactionMetric(Density[idx]);
        groundY = nd.GroundAt(point.X);
        slope = nd.Slope;
        return true;
    }

    public bool SampleVehicleSurface(Vec2 point, float reach, out SnowVehicleSurface surface, float travelDir = 0f, float tyreRadius = .596f)
    {
        surface = default;
        if (!float.IsFinite(point.X + point.Y + reach) || reach <= 0f || !Grid.Bounds.Contains(point.X, point.Y))
            return false;

        int id = FindGround(point, 0.08f, reach + MaximumDepth);
        if (id < 0) return false;
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[id];
        float bottom = nd.GroundAt(point.X);
        float hBack = HBack[id], hTread = HTread[id];
        float top = bottom + hTread * nd.InvNormalY;
        float backTop = bottom + hBack * nd.InvNormalY;
        if (backTop - bottom < MinSupportDepth || backTop < point.Y - reach) return false;
        if (!Grid.Geometry.SnowSegmentClear(new Vec2(point.X, MathF.Max(point.Y, bottom + 0.015f)), new Vec2(point.X, MathF.Max(top, bottom + 0.02f))))
            return false;

        float aheadDepth = hTread * nd.InvNormalY;
        ref readonly SnowChain ch = ref Topology.Chains[nd.ChainId];
        if (MathF.Abs(travelDir) > 0.05f)
        {
            float toe = MathF.CopySign(1.16f * tyreRadius, travelDir);
            int aIdx = ch.NodeStart + Topology.BinarySearchChainX(in ch, point.X + toe);
            // Look down the actual lane, never into the uncrushed far wall.
            aheadDepth = TreadDepth(aIdx);
        }
        else
        {
            int lIdx = ch.NodeStart + Math.Max(0, nd.LocalIndex - 7);
            int rIdx = ch.NodeStart + Math.Min(ch.NodeCount - 1, nd.LocalIndex + 7);
            aheadDepth = MathF.Max(aheadDepth, MathF.Max(HBack[lIdx] * Topology.Nodes[lIdx].InvNormalY, HBack[rIdx] * Topology.Nodes[rIdx].InvNormalY));
        }

        float rho = Math.Clamp(Density[id], SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
        float effRho = hTread < hBack - 0.008f
            ? Math.Clamp(rho * (hBack / MathF.Max(0.08f, hTread)), rho, SnowMaterial.MaxDensity)
            : rho;
        float bond = Crust[id];
        surface = new SnowVehicleSurface(
            id, bottom, top, effRho,
            SnowMaterial.YieldPressure(effRho, bond),
            145000f + 950000f * SnowMaterial.CompactionMetric(effRho),
            SnowMaterial.Cohesion(effRho, bond) * (1f + snowWetness * 0.35f),
            SnowMaterial.SurfaceFriction(effRho),
            aheadDepth, bond);
        return true;
    }

    public void Initialize(float depth, float density = SnowMaterial.FreshDensity)
    {
        float clampedDensity = Math.Clamp(density, SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
        float clampedDepth = Math.Clamp(depth, 0f, MaximumDepth);

        for (int c = 0; c < Topology.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[c];
            float maxH = 0.55f;
            for (int k = 0; k < ch.NodeCount; k++)
            {
                int idx = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                float exp = MathF.Max(nd.SkyExposure, nd.WindExposure * 0.65f);
                float d = (exp > 0.02f || clampedDepth > 0f && nd.Clearance >= 0.12f)
                    ? MathF.Min(nodeHardCap[idx], clampedDepth * nd.NormalY)
                    : 0f;
                if (nd.SkyBlocked || nd.IsIndoorReceiver || !Supported(idx) || (exp < 0.02f && Grid.IsInterior(Grid.Index(nd.X, nd.GroundY + 0.16f)))) d = 0f;
                ResetNode(idx, d, clampedDensity, 0.12f);
                if (d > maxH) maxH = d;
            }
            SeedEnvelope(ch.NodeStart,ch.NodeCount);
            chainMaxHeight[c] = MathF.Max(chainMaxHeight[c], maxH);
            TouchChain(c);
        }

        ResetFieldOverlays();
    }

    public void SeedEquilibrium(float nominalDepth, float windX, float nominalDensity = 148f)
    {
        weatherClock = 0;
        weatherCursor = 0;
        weatherNodeOffset = 0;
        avalancheClock = 0;
        saltationWasActive = false;
        slumpQueue.Clear();
        Array.Clear(slumpQueued);
        float windSign = windX >= 0f ? 1f : -1f;
        float baseDeck = nominalDepth <= 0.40f
            ? Math.Clamp(nominalDepth, 0f, MaximumDepth)
            : Math.Clamp(0.42f + (nominalDepth - 0.40f) * 0.45f, 0.40f, 0.62f);
        float wallScale = Math.Clamp(nominalDepth / OpenDeckEquilibrium, 0.35f, 2.6f);
        float baseDensity = Math.Clamp(nominalDensity, SnowMaterial.MinDensity, SnowMaterial.PackedDensity);

        for (int c = 0; c < Topology.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[c];
            int start = ch.NodeStart, count = ch.NodeCount;
            uint chainSeed = (uint)(ch.Id * 73856093 ^ 0x517CC1B7);

            for (int k = 0; k < count; k++)
            {
                int idx = start + k;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                ResetNode(idx, 0f, baseDensity, 0f);

                if (nd.IsBridge) { HBack[idx] = HTread[idx] = -1f; Crust[idx] = 0.18f; continue; }
                if (nd.IsIndoorReceiver || !Supported(idx)) continue;

                float exposure = MathF.Max(Math.Clamp(nd.SkyExposure, 0f, 1f), Math.Clamp(nd.WindExposure, 0f, 1f) * 0.72f);
                if (exposure < 0.03f || nominalDepth <= 0.002f || (nd.Clearance < 0.30f && exposure < 0.25f)) continue;

                float sastrugi = EvalSastrugiFbm(nd.X, windSign, chainSeed, out float crestFactor);
                // Short structural ledges abutting a wall (e.g., <3.8m flanges) form soft snow pillows instead of giant straight-edged triangular wedges.
                float chainWallScale = wallScale * Math.Clamp((ch.LengthX - 1.20f) / 2.60f, 0.05f, 1f);
                float wallDrift = EvalWallDrift(ch.LeftEnd, ch.LeftWallHeight, k * SnowTopology.NodeSpacing, windSign > 0f, chainWallScale)
                    + EvalWallDrift(ch.RightEnd, ch.RightWallHeight, (count - 1 - k) * SnowTopology.NodeSpacing, windSign < 0f, chainWallScale);
                if (ch.LengthX < 4.5f) wallDrift = MathF.Min(wallDrift, MathF.Max(0f, ch.LengthX * 0.14f));

                float eaveSculpt = 1f;
                if (ch.LeftEnd == SnowEndKind.FreeEave && k < 12) eaveSculpt *= SmoothUnit(k / 12f);
                if (ch.RightEnd == SnowEndKind.FreeEave && count - 1 - k < 12) eaveSculpt *= SmoothUnit((count - 1 - k) / 12f);

                float slopeHold = Math.Clamp(1.0f - MathF.Max(0f, MathF.Abs(nd.Slope) - 0.22f) * 0.38f, 0.34f, 1.0f);
                float rawDepth = (baseDeck * sastrugi * eaveSculpt * slopeHold + wallDrift) * MathF.Sqrt(exposure);
                if (nd.StationOwned && nd.SkyExposure > .65f && !nd.IsStairs && MathF.Abs(nd.Slope) < .12f)
                {
                    float fullCover = baseDeck * (.30f + .79f * sastrugi) * eaveSculpt;
                    rawDepth = MathF.Max(rawDepth, fullCover);
                }
                float maxAllowed = MathF.Max(0f, MathF.Min(nodeHardCap[idx], nodeNaturalCap[idx]));
                float minAllowed = (exposure >= 0.16f && nd.Clearance >= 0.36f)
                    ? MathF.Min(maxAllowed, 0.035f * exposure * eaveSculpt * nd.NormalY)
                    : 0f;
                float d = Math.Clamp(rawDepth * nd.NormalY, minAllowed, maxAllowed);

                HBack[idx] = HTread[idx] = d;
                float shelter = nodeShelter[idx];
                float windPack = Math.Clamp(nd.WindExposure * (1f - shelter * 0.6f), 0f, 1f);
                Density[idx] = Math.Clamp(baseDensity + 34f * windPack - 20f * shelter + 16f * crestFactor, 102f, 255f);
                Crust[idx] = Math.Clamp(0.12f + 0.34f * windPack + 0.10f * crestFactor - 0.14f * shelter, 0.04f, 0.56f);
            }

            InterpolateNegativeRun(HBack, start, count, baseDeck * 0.72f);
            for (int k = 0; k < count; k++) HTread[start + k] = HBack[start + k];

            if (count >= 3) SmoothEquilibriumChain(in ch, start, count);
            for (int i = start; i < start + count; ++i)
                if (Topology.Nodes[i].SkyBlocked) ResetNode(i, 0, baseDensity, 0);
                else SeedColumn(i, HBack[i], HTread[i], Density[i]);

            SeedEnvelope(start,count);
            float maxH = 0.55f;
            for (int k = 0; k < count; k++) if (HBack[start + k] > maxH) maxH = HBack[start + k];
            chainMaxHeight[c] = MathF.Max(chainMaxHeight[c], maxH);
            TouchChain(c);
        }

        ResetFieldOverlays();
    }

    private static float EvalSastrugiFbm(float x, float windSign, uint seed, out float crestFactor)
    {
        float wx = x * windSign;
        float warp = 0.85f * ValueNoise1D(wx * 0.14f, seed ^ 0xA24BAED5u);
        float macro = AsymmetricDune(ValueNoise1D(wx * 0.26f + warp, seed ^ 0x1B873593u));
        float meso = AsymmetricDune(ValueNoise1D(wx * 0.72f - warp * 0.5f, seed ^ 0x85EBCA6Bu));
        float micro = ValueNoise1D(wx * 2.15f, seed ^ 0xC2B2AE35u);
        crestFactor = Math.Clamp(macro * 0.65f + meso * 0.35f, 0f, 1f);
        return Math.Clamp(0.82f + 0.24f * macro + 0.10f * meso + 0.035f * micro, 0.56f, 1.24f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float AsymmetricDune(float n)
    {
        float u = Math.Clamp(n * 0.5f + 0.5f, 0f, 1f);
        float skewed = MathF.Pow(u, 0.72f) * (1.35f - 0.35f * u);
        return skewed * 2f - 1f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ValueNoise1D(float x, uint seed)
    {
        int i = (int)MathF.Floor(x);
        float t = x - i;
        float u = t * t * (3f - 2f * t);
        float a = WeatherNoise.Unit(seed + (uint)i * 2654435761u) * 2f - 1f;
        float b = WeatherNoise.Unit(seed + (uint)(i + 1) * 2654435761u) * 2f - 1f;
        return a + (b - a) * u;
    }

    private static float EvalWallDrift(SnowEndKind end, float wallHeight, float dist, bool isLeeward, float wallScale)
    {
        if (end != SnowEndKind.Wall || wallHeight < 0.25f) return 0f;
        float hW = Math.Clamp(wallHeight, 0.45f, 3.2f);
        float reach = isLeeward ? Math.Clamp(hW * 3.8f, 2.2f, 6.4f) : Math.Clamp(hW * 2.8f, 1.6f, 4.4f);
        if (dist >= reach) return 0f;
        float u = dist / reach;
        float hScale = Math.Clamp(hW / 1.15f, 0.42f, 1.45f);
        if (isLeeward)
        {
            float du = (u - 0.08f) / 0.38f;
            float core = MathF.Exp(-du * du) * (1f - u * 0.70f);
            float tail = (1f - u) * (1f - u) * 0.42f;
            return MathF.Min(1.15f, core + tail) * 0.52f * wallScale * hScale;
        }
        float ds = u / 0.16f, de = (u - 0.42f) / 0.26f;
        float scour = -0.10f * MathF.Exp(-ds * ds) * MathF.Min(1.4f, wallScale) * hScale;
        float echoDune = 0.24f * MathF.Exp(-de * de) * (1f - u * 0.45f) * wallScale * hScale;
        return scour + echoDune;
    }

    private void SmoothEquilibriumChain(in SnowChain ch, int start, int count)
    {
        EnforceChainSlopeLimit(in ch, 0, count - 1, 0.56f);
        for (int pass = 0; pass < 6; pass++)
        {
            ref readonly SnowTopologyNode n0 = ref Topology.Nodes[start];
            float prevY = n0.GroundY + HBack[start] * n0.InvNormalY;
            for (int k = 1; k < count - 1; k++)
            {
                int idx = start + k;
                ref readonly SnowTopologyNode nc = ref Topology.Nodes[idx];
                ref readonly SnowTopologyNode nn = ref Topology.Nodes[idx + 1];
                float curY = nc.GroundY + HBack[idx] * nc.InvNormalY;
                float nextY = nn.GroundY + HBack[idx + 1] * nn.InvNormalY;
                float smY = 0.25f * prevY + 0.50f * curY + 0.25f * nextY;
                prevY = curY;
                HBack[idx] = HTread[idx] = Math.Clamp((smY - nc.GroundY) * nc.NormalY, 0f, MathF.Max(0f, nodeHardCap[idx]));
            }
        }
        EnforceChainSlopeLimit(in ch, 0, count - 1, 0.56f);
        for (int pass = 0; pass < 2; pass++)
        {
            for (int k = 1; k < count - 1; k++)
            {
                int idx = start + k;
                if (HBack[idx] <= 0.008f) continue;
                ref readonly SnowTopologyNode nl = ref Topology.Nodes[idx - 1];
                ref readonly SnowTopologyNode nc = ref Topology.Nodes[idx];
                ref readonly SnowTopologyNode nr = ref Topology.Nodes[idx + 1];
                float yL = nl.GroundY + HBack[idx - 1] * nl.InvNormalY;
                float yC = nc.GroundY + HBack[idx] * nc.InvNormalY;
                float yR = nr.GroundY + HBack[idx + 1] * nr.InvNormalY;
                float maxY = 0.5f * (yL + yR) + 0.032f;
                if (yC > maxY && yC > yL + 0.028f && yC > yR + 0.028f)
                    HBack[idx] = HTread[idx] = Math.Clamp((maxY - nc.GroundY) * nc.NormalY, 0f, MathF.Max(0f, nodeHardCap[idx]));
            }
        }
    }

    private void ResetNode(int idx, float depth, float density, float crust)
    {
        SeedColumn(idx, depth, depth, density);
        ActiveCompaction[idx] = 0f;
        Crust[idx] = crust;
        Stain[idx] = 0f;
        Airborne[idx] = 0f;
        PredDeltaBack[idx] = PredDeltaTread[idx] = 0f;
        predActive[idx] = false;
        predictionHold[idx] = 0f;
        predTick[idx] = 0;
        pendingSnowfall[idx] = pendingRefill[idx] = 0f;
        weatherVisitedAt[idx] = weatherClock;
    }

    private void ResetFieldOverlays()
    {
        Array.Clear(vehicleFrontCut);
        Array.Copy(baseFrontMask, FrontMask, baseFrontMask.Length);
        RefreshGateFrontMasks();
        activePredNodes.Clear();
        Array.Clear(predActive);
        Array.Clear(pressedTread);
        Array.Clear(activeBlockBits);
        Array.Clear(predictionHold);
        Array.Clear(predTick);
        lastConfirmedTick = 0;
        gravityClock = 0;
        Flights.Clear();
        Revision++;
    }

    public void TransferFrom(SnowField previous, Vec2 offset)
    {
        if (previous == null || previous.Count == 0) return;
        bool sameLayout = previous.Topology.LayoutHash == Topology.LayoutHash && previous.Count == Count;
        for (int c = 0; c < Topology.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[c];
            float maxH = 0.55f;
            for (int k = 0; k < ch.NodeCount; k++)
            {
                int idx = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                int prevNode = sameLayout ? idx : previous.Topology.FindClosestNode(new Vec2(nd.X - offset.X, nd.GroundY - offset.Y), 0.18f, 0.28f);
                if (prevNode < 0) continue;
                float hard = MathF.Max(0f, nodeHardCap[idx]);
                float back = Math.Min(hard, previous.HBack[prevNode]);
                float tread = Math.Min(back, previous.HTread[prevNode]);
                double v = previous.Volume(prevNode, previous.HBack[prevNode], previous.HTread[prevNode]);
                double share = v > 0 ? Volume(idx, back, tread) / v : 0;
                Store(idx, back, tread, previous.Mass(prevNode) * share, previous.CompactedMass[prevNode] * share);
                MeltFilm[idx] = previous.MeltFilm[prevNode];
                pressedTread[idx] = previous.pressedTread[prevNode];
                ActiveCompaction[idx] = Math.Clamp(previous.ActiveCompaction[prevNode], 0f, 1f);
                Crust[idx] = Math.Clamp(previous.Crust[prevNode], 0f, 1f);
                Stain[idx] = Math.Clamp(previous.Stain[prevNode], 0f, 1f);
                Airborne[idx] = Math.Clamp(previous.Airborne[prevNode], 0f, 1f);
                if (HBack[idx] > maxH) maxH = HBack[idx];
            }
            chainMaxHeight[c] = MathF.Max(chainMaxHeight[c], maxH);
            TouchChain(c);
        }
        if (sameLayout)
        {
            Array.Copy(previous.vehicleFrontCut, vehicleFrontCut, Count);
            Array.Copy(previous.FrontMask, FrontMask, Count);
            Array.Copy(previous.pendingSnowfall, pendingSnowfall, Count);
            Array.Copy(previous.pendingRefill, pendingRefill, Count);
        }
        else
        {
            Array.Clear(vehicleFrontCut);
            Array.Copy(baseFrontMask, FrontMask, baseFrontMask.Length);
        }
        RefreshGateFrontMasks();
        Flights.CopyFrom(previous.Flights, offset);
        Revision++;
    }

    public void TranslateAir(Vec2 delta)
    {
        using var entry = Journal?.Capture(SnowOp.Translate, delta, 0, 0, []);
        Flights.TranslateOutsideStation(Topology, delta);
    }

    public void DropUnsupportedGateSnow(float dt = 1f / 60f)
    {
        foreach (int c in gateChains)
        {
            ref readonly SnowChain ch = ref Topology.Chains[c];
            for (int k = 0; k < ch.NodeCount; k++)
            {
                int idx = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                if (!nd.IsGate) continue;
                float open = Grid.Geometry.GateOpenFraction(nd.Shape);
                if (open <= 0 || HBack[idx] <= 0) continue;
                float aperture = Grid.Geometry.ExposedWidth(nd.Shape, nd.X, nd.Width, out float outlet);
                if (aperture <= 0) continue;
                float hash = WeatherNoise.Unit((uint)idx * 73856093u);
                float rate = (.65f + 2.8f * open) / (1 + CompactionAt(idx));
                float drain = aperture * rate * dt;
                // Start on the upper face. The sweep must cross the actual gap, including any deck below.
                Vec2 origin = new(outlet, nd.GroundY + .02f);
                Vec2 velocity = new((hash - .5f) * .28f, -.32f - hash * .25f);
                ReleaseNodeSnowToFlight(idx, drain, origin, velocity, isEdgeCollapse: false);
            }
        }
        // Detached columns take priority over eroding the banks. This order
        // prevents one lip exhausting the flight pool in a multi-deck shaft.
        foreach (int c in gateChains)
        {
            ref readonly SnowChain ch = ref Topology.Chains[c];
            for (int k = 0; k < ch.NodeCount && Flights.CanAcceptSpill; k++)
            {
                int idx = ch.NodeStart + k;
                if (!Topology.Nodes[idx].IsGate || Supported(idx)) continue;
                if (k > 0 && Supported(idx - 1)) ShedHatchBank(in ch, idx, -1, dt);
                if (k + 1 < ch.NodeCount && Supported(idx + 1)) ShedHatchBank(in ch, idx, 1, dt);
            }
        }
    }

    // Fracture the exposed shoulder over a physical runout, including the
    // stationary deck beyond the moving leaf. Book only accepted flight mass.
    private void ShedHatchBank(in SnowChain chain, int hole, int side, float dt)
    {
        ref readonly var gap = ref Topology.Nodes[hole];
        float repose = Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent, .42f, .62f);
        int end = chain.NodeStart + chain.NodeCount;
        for (int i = hole + side; i >= chain.NodeStart && i < end; i += side)
        {
            ref readonly var n = ref Topology.Nodes[i];
            float x = MathF.Abs(n.X - gap.X);
            if (x > 1.35f || !Supported(i) || !Flights.CanAcceptSpill ||
                MathF.Abs(n.GroundY - gap.GroundY) > .09f) break;
            if (HBack[i] <= .012f) continue;
            float bond = MathF.Max(Crust[i], CompactionAt(i));
            float slope = repose + .22f * bond;
            float toe = MathF.Sqrt(x * x + .065f * .065f) - .065f;
            // The first supported grain sits at the shoe of the jamb. Its height
            // vanishes as the available run approaches the unsupported edge.
            float lip = SmoothStep(.02f, .14f, x);
            float limit = (.003f + lip * (toe * slope + .012f * bond)) * n.NormalY;
            if (HBack[i] <= limit + .001f) continue;
            float fraction = (1f - limit / HBack[i]) * (1f - MathF.Exp(-dt * (24f - 11f * bond)));
            Vec2 origin = new(gap.X, gap.GroundY + .035f);
            Vec2 velocity = new(-side * (.23f + .38f * x), -.36f);
            ReleaseNodeSnowToFlight(i, NodeVolume(i) * fraction, origin, velocity, isEdgeCollapse: true);
        }
    }

    public void SpillThroughVerticalDoor(in WeatherRect doorRect, float deltaOpen, float openFraction, bool flipped = false)
    {
        if (deltaOpen <= 0f || openFraction <= .06f || !Flights.CanAcceptSpill) return;
        float height = doorRect.Top - doorRect.Bottom;
        float clearance = height * openFraction;
        float sill = flipped ? height - clearance : 0f;
        if (clearance <= 0) return;
        float probeY = doorRect.Bottom + 0.35f;
        int leftCell = Grid.Index(doorRect.Left - 0.35f, probeY);
        int rightCell = Grid.Index(doorRect.Right + 0.35f, probeY);
        bool leftIn = leftCell >= 0 && Grid.IsInterior(leftCell);
        bool rightIn = rightCell >= 0 && Grid.IsInterior(rightCell);
        if (leftIn == rightIn) return;

        float inwardSign = leftIn ? -1f : 1f;
        float entryX = leftIn ? doorRect.Right : doorRect.Left;
        float outStart = leftIn ? doorRect.Right : doorRect.Left - 0.85f;
        float outEnd = leftIn ? doorRect.Right + 0.85f : doorRect.Left;

        Span<int> hits = stackalloc int[32];
        int count = Topology.QueryChainsX(outStart, outEnd, hits);
        float spillFrac = 1f - MathF.Exp(-1.6f * deltaOpen);

        for (int h = 0; h < count; h++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[hits[h]];
            if (ch.Bounds.Top < doorRect.Bottom - 0.55f || ch.Bounds.Bottom > doorRect.Bottom + 0.75f) continue;
            for (int k = 0; k < ch.NodeCount; k++)
            {
                int idx = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                if (nd.IsIndoorReceiver || nd.IsGate || nd.X < outStart || nd.X > outEnd) continue;
                if (MathF.Abs(nd.GroundY - doorRect.Bottom) > 0.55f) continue;
                float depth = HBack[idx];
                if (depth <= sill + 0.10f) continue;

                float distOutside = MathF.Abs(nd.X - (leftIn ? doorRect.Right : doorRect.Left));
                float falloff = Math.Clamp(1f - distOutside / 0.85f, 0f, 1f);
                if (falloff <= 0.05f) continue;

                float bond = MathF.Max(CompactionAt(idx), Crust[idx]);
                float looseness = Math.Clamp(1.05f - 0.52f * bond, 0.25f, 1.05f);
                float takeVol = NodeVolume(idx) * MathF.Min(.60f, spillFrac * falloff * looseness) * (1f - sill / depth);
                if (takeVol <= 1e-6f) continue;

                float hash = WeatherNoise.Unit((uint)(idx * 83492791 ^ (int)Revision * 297121507));
                float y = doorRect.Bottom + sill + MathF.Min(clearance - .03f, MathF.Min(.48f, depth - sill) * (.72f + .2f * hash));
                Vec2 origin = new(entryX + inwardSign * .025f, y);
                if (!Grid.Geometry.SnowSegmentClear(new Vec2(nd.X, y), origin)) continue;
                Vec2 vel = new(inwardSign * (1.35f + .9f * openFraction + .35f * hash), -0.10f - 0.15f * hash);
                ReleaseNodeSnowToFlight(idx, takeVol, origin, vel, isEdgeCollapse: true);
            }
        }
    }

    public void SlumpOpenVerticalDoor(in WeatherRect doorRect, float openFraction, bool flipped, float dt)
    {
        if (openFraction <= 0.15f || dt <= 0f || !Flights.CanAcceptSpill) return;
        float height = doorRect.Top - doorRect.Bottom;
        float clearance = height * openFraction;
        float sill = flipped ? height - clearance : 0f;
        if (clearance < 0.12f) return;

        float probeY = doorRect.Bottom + 0.35f;
        int leftCell = Grid.Index(doorRect.Left - 0.35f, probeY);
        int rightCell = Grid.Index(doorRect.Right + 0.35f, probeY);
        bool leftIn = leftCell >= 0 && Grid.IsInterior(leftCell);
        bool rightIn = rightCell >= 0 && Grid.IsInterior(rightCell);
        if (leftIn == rightIn) return;

        float inwardSign = leftIn ? -1f : 1f;
        float doorEdgeX = leftIn ? doorRect.Right : doorRect.Left;
        float outStart = leftIn ? doorRect.Right : doorRect.Left - 0.95f;
        float outEnd = leftIn ? doorRect.Right + 0.95f : doorRect.Left;
        float repose = Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent, 0.42f, 0.62f);

        Span<int> hits = stackalloc int[16];
        int count = Topology.QueryChainsX(outStart, outEnd, hits);
        float rate = 1f - MathF.Exp(-dt * 4.5f);

        for (int h = 0; h < count; h++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[hits[h]];
            if (ch.Bounds.Top < doorRect.Bottom - 0.55f || ch.Bounds.Bottom > doorRect.Bottom + 0.75f) continue;
            for (int k = 0; k < ch.NodeCount; k++)
            {
                int idx = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                if (nd.IsIndoorReceiver || nd.IsGate || nd.X < outStart || nd.X > outEnd) continue;
                if (MathF.Abs(nd.GroundY - doorRect.Bottom) > 0.55f) continue;
                float dist = MathF.Abs(nd.X - doorEdgeX);
                // Round the toe tangentially into the sill, asymptotic to repose.
                float toe = MathF.Sqrt(dist * dist + .095f * .095f) - .095f;
                float maxNatural = MathF.Max(0f, doorRect.Bottom + sill - nd.GroundY
                    + .018f + toe * repose) * nd.NormalY;
                float depth = HBack[idx];
                if (depth <= maxNatural + .002f) continue;

                float excess = MathF.Min(depth - maxNatural, depth * 0.35f) * rate;
                float takeVol = NodeVolume(idx) * (excess / depth);
                if (takeVol <= 1e-6f) continue;

                float hash = WeatherNoise.Unit((uint)(idx * 83492791 ^ (int)Revision * 297121507));
                float y = doorRect.Bottom + sill + MathF.Min(clearance - 0.04f, MathF.Min(0.38f, depth - sill) * (0.45f + 0.35f * hash));
                Vec2 origin = new(doorEdgeX + inwardSign * 0.04f, y);
                if (!Grid.Geometry.SnowSegmentClear(new Vec2(nd.X, y), origin)) continue;
                Vec2 vel = new(inwardSign * (0.65f + 0.55f * openFraction + 0.25f * hash), -0.18f - 0.14f * hash);
                if (ReleaseNodeSnowToFlight(idx, takeVol, origin, vel, isEdgeCollapse: true))
                {
                    if (k > 0) EnqueueSlump(idx - 1, ch.Id);
                    if (k + 1 < ch.NodeCount) EnqueueSlump(idx + 1, ch.Id);
                }
            }
        }
    }

    private bool ReleaseNodeSnowToFlight(int idx, float requestedVol, Vec2 origin, Vec2 baseVel, bool isEdgeCollapse)
    {
        float availVol = NodeVolume(idx);
        // Pending transfers in this repose pass already own part of the column.
        float takeVol = MathF.Min(availVol + MathF.Min(0f, deltaVol[idx]), requestedVol);
        if (takeVol <= 0f || !Flights.CanAcceptSpill) return false;

        ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
        float rho = Density[idx], crust = Crust[idx], comp = ActiveCompaction[idx], stain = Stain[idx];
        bool cohesive = !nd.IsGate && (rho >= 215f || crust >= .30f || comp >= .32f);
        int portions = Math.Clamp((int)MathF.Ceiling(takeVol / (cohesive ? .008f : .005f)), 1, cohesive ? 3 : 5);
        // Under pressure give each remaining column a trajectory before spending slots on finer splits.
        if (Flights.Count > SnowFlights.Capacity / 2 || isEdgeCollapse) portions = 1;
        if (nd.IsGate) portions = 1;
        double launchedVol = 0, launchedMass = 0;
        for (int p = 0; p < portions && Flights.CanAcceptSpill; p++)
        {
            double volume = (takeVol - launchedVol) / (portions - p);
            double dm = Math.Min(MassShare(idx, volume), Mass(idx) - outgoingMass[idx] - launchedMass);
            if (dm <= 0) break;
            var chunk = new SnowPayload { Volume = volume, Mass = dm, Stain = stain };
            uint seed = (uint)idx * 2654435761u + (uint)p * 747796405u + Revision;
            float u = WeatherNoise.Unit(seed), v = WeatherNoise.Unit(seed ^ 0x9E3779B9u);
            Vec2 pos = origin + new Vec2(0f, isEdgeCollapse || nd.IsGate ? 0f : HBack[idx] * (p + v) / portions);
            Vec2 velocity = baseVel + new Vec2((u - .5f) * (cohesive ? .17f : .39f), -.35f * v);
            bool ok = cohesive
                ? Flights.LaunchClod(pos, velocity, (u - .5f) * 7f, .8f + .9f * v, ref chunk, nd.Width)
                : Flights.Launch(pos, velocity, ref chunk, nd.Width);
            if (!ok) break;
            launchedVol += volume;
            launchedMass += dm;
        }
        if (launchedVol <= 0) return false;
#if SNOW_RD
        float oldGateBack = HBack[idx], oldGateTread = HTread[idx];
#endif
        float keep = (float)Math.Max(0, 1 - launchedMass / Mass(idx));
        Withdraw(idx, HBack[idx] * keep, HTread[idx] * keep, launchedMass);
#if SNOW_RD
        SnowMutationTrace.Record(idx, SnowMutationSource.Gate, oldGateBack, HBack[idx], oldGateTread, HTread[idx], -launchedMass);
#endif
        if (keep == 0) ActiveCompaction[idx] = Crust[idx] = Stain[idx] = 0;

        MarkDirty(idx, isContact: true, queueSlump: !processingSlump);
        // Trajectories carry their own grains and veil. Emit debris only on genuine impacts.
        return true;
    }

    public float StampFootContinuous(
        Vec2 prevSole, Vec2 curSole, Vec2 heel, Vec2 toe,
        float stanceWeight, float downSpeed, float velX, float dt,
        bool predicted, byte eventKind = 0, float relaxation = 0f)
    {
        using var entry = predicted ? null : Journal?.Capture(SnowOp.Foot,curSole,.14f,0f,[heel.X,heel.Y,toe.X,toe.Y,stanceWeight,downSpeed,velX,dt,eventKind,relaxation]);
        if (!(dt > 0f) || !float.IsFinite(prevSole.X + prevSole.Y + curSole.X + curSole.Y + heel.X + heel.Y + toe.X + toe.Y + stanceWeight + downSpeed + velX))
            return 0f;

        float sw = Math.Clamp(stanceWeight, 0f, 1f);
        float ds = MathF.Max(0f, downSpeed);
        Vec2 mid = new(curSole.X, MathF.Min(curSole.Y, MathF.Min(heel.Y, toe.Y)));
        int center = FindCover(mid, 0.55f, includePrediction: predicted);
        if (center < 0) return 0f;

        ref readonly SnowTopologyNode cn = ref Topology.Nodes[center];
        ref readonly SnowChain ch = ref Topology.Chains[cn.ChainId];

        // The pad has a flat centre and a C2 continuous shoulder. Never extend
        // the imprint over the distance travelled since the previous sample.
        float sweepLeft = curSole.X, sweepRight = curSole.X;
        float heelLeft = MathF.Min(heel.X, toe.X), heelRight = MathF.Max(heel.X, toe.X);

        float halfKernel = MathF.Max(0.05f, SnowTuning.FootKernelHalfWidth);
        float totalRadius = halfKernel + MathF.Max(0.04f, SnowTuning.FootBevelWidth)
            + .105f*SmoothStep(.22f,.44f,Depth(center)+SnowTuning.FootBackDropRatio*
                (Depth(center)-TreadDepth(center))/(1f-SnowTuning.FootBackDropRatio));
        float tau = relaxation > 0 ? relaxation : SnowTuning.FootCompactTau;
        float stanceRate = 1f - MathF.Exp(-dt * sw / MathF.Max(.01f, tau));
        if (stanceRate <= 1e-5f) return 0f;

        float impactExtraBase = (eventKind == 1 || ds > 1.20f) ? Math.Clamp((ds - 1.20f) * 0.024f, 0f, 0.045f) : 0f;
        int kLeft = Math.Max(0, Topology.BinarySearchChainX(in ch, sweepLeft - totalRadius - 0.08f));
        int kRight = Math.Min(ch.NodeCount - 1, Topology.BinarySearchChainX(in ch, sweepRight + totalRadius + 0.08f));

        float maxDrop = 0f, maxCrustBreak = 0f;
        double displacedMass = 0.0, displacedVol = 0.0, displacedStainMass = 0.0;
        float rimBias = MathF.Abs(velX) > .20f ? MathF.Sign(velX) : 0f;
        double rimBudget = FootRimCapacity(in ch, curSole.X, totalRadius, .18f, rimBias);
        float rBack = SnowTuning.FootBackDropRatio;
        float invOneMinusR = 1f / MathF.Max(0.10f, 1f - rBack);
        float minPad = SnowTuning.MinResidualPad;

        for (int k = kLeft; k <= kRight; k++)
        {
            int idx = ch.NodeStart + k;
            if (!Supported(idx)) continue;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];

            float dx = nd.X < sweepLeft ? (sweepLeft - nd.X) : (nd.X > sweepRight ? (nd.X - sweepRight) : 0f);
            if (dx >= totalRadius) continue;

            float flat = .58f * halfKernel;
            float w = QuinticFade((dx - flat) / (totalRadius - flat));
            if (w <= 0.005f) continue;

            float backPerp = predicted ? VisualBack(idx) : HBack[idx];
            float treadPerp = predicted ? VisualTread(idx) : HTread[idx];
            if (backPerp < 0.012f) continue;

            float invNy = nd.InvNormalY;
            float ny = Math.Clamp(nd.NormalY, 0.01f, 1f);
            float backVert = backPerp * invNy;
            float treadVert = MathF.Min(backVert, treadPerp * invNy);
            float activeComp = Math.Clamp(ActiveCompaction[idx], 0f, 1f);

            float soleYAtX = curSole.Y;
            if (heelRight - heelLeft > 1e-4f)
            {
                float tSole = Math.Clamp(heel.X <= toe.X ? (nd.X - heelLeft) / (heelRight - heelLeft) : (heelRight - nd.X) / (heelRight - heelLeft), 0f, 1f);
                soleYAtX = heel.Y + (toe.Y - heel.Y) * tSole;
            }

            float soleVert = MathF.Max(0f, soleYAtX - nd.GroundAt(nd.X));
            if (soleVert >= treadVert - 0.0005f) continue;

            float cavityDrop = MathF.Max(0f, backVert - treadVert) * invOneMinusR;
            float hBack0 = backVert + rBack * cavityDrop;
            float softSink0 = SnowBearingProfile.SoftSink(hBack0);
            float cavityComp = softSink0 > 0.01f ? Math.Clamp(cavityDrop / softSink0, 0f, 1f) : 0f;
            float effActiveComp = MathF.Max(activeComp, cavityComp);
            float nodeBearingVert = SnowBearingProfile.RawBearingThickness(backVert, treadVert, effActiveComp);
            float impactExtra = impactExtraBase * (1f - effActiveComp * 0.80f);
            float floorVert = MathF.Min(backVert, backVert >= minPad * 1.5f ? MathF.Max(minPad, nodeBearingVert - impactExtra) : backVert * 0.35f);
            float clampedSoleVert = MathF.Max(floorVert, MathF.Min(treadVert, soleVert));

            float stanceTargetVert = MathF.Max(floorVert, hBack0 - (hBack0 - clampedSoleVert) * w);
            float dzVert = (treadVert - stanceTargetVert) * stanceRate;
            if (treadVert-stanceTargetVert < .00015f) continue;
            if (treadVert-stanceTargetVert-dzVert<.00015f) dzVert=treadVert-stanceTargetVert;

            float newTreadVert = MathF.Max(floorVert, treadVert - dzVert);
            float actualDzVert = MathF.Max(0f, treadVert - newTreadVert);
            if (actualDzVert <= 0) continue;

            float hardCap = MathF.Max(0f, nodeHardCap[idx]);
            float newTread = Math.Clamp(newTreadVert * ny, 0f, hardCap);
            float backDropVert = actualDzVert * rBack;
            if (MathF.Abs(nd.Slope) > 0.14f)
                backDropVert = MathF.Min(backDropVert, MathF.Max(0.02f, MathF.Min(backVert * 0.38f, 0.095f)));
            float newBack = Math.Clamp(MathF.Max(newTreadVert, backVert - backDropVert) * ny, newTread, hardCap);

            // Both the speculative footprint and the solver spend the same rim capacity,
            // including lateral powder ejection before the packing limit is reached.
            float rho = Math.Clamp(Density[idx], SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
            float oldVol = nd.ArcWidth * 0.5f * (backPerp + treadPerp);
            double oldMass = Mass(idx);
            float newVol = nd.ArcWidth * 0.5f * (newBack + newTread);
            // A small fraction is pushed sideways even before the pore space
            // runs out. The remainder compacts in place.
            // Exact integral of (1-c) across the loading interval, including
            // saturation. An endpoint sample over-ejects at coarse rates.
            float dc = actualDzVert/MathF.Max(.03f,softSink0);
            float free = 1f-effActiveComp;
            float used = MathF.Min(free,dc);
            double lateralMass = MassShare(idx, oldVol - newVol) * .030f *
                used*(free-.5f*used)/MathF.Max(1e-8f,dc);
            float available = (float)Math.Max(0, rimBudget - displacedMass);
            lateralMass = Math.Min(lateralMass, available);
            float minVol = (float)((oldMass - available) / SnowMaterial.MaxDensity);
            if (newVol < minVol)
            {
                float fraction = Math.Clamp((oldVol - minVol) / MathF.Max(1e-10f, oldVol - newVol), 0f, 1f);
                if (fraction <= 0) continue;
                newBack = backPerp + fraction * (newBack - backPerp);
                newTread = treadPerp + fraction * (newTread - treadPerp);
                actualDzVert *= fraction;
                newVol = nd.ArcWidth * .5f * (newBack + newTread);
            }
            double movedMass = Math.Clamp(Math.Max(lateralMass, oldMass - newVol * SnowMaterial.MaxDensity),
                0, Math.Min(oldMass, Math.Max(0, rimBudget - displacedMass)));
            if (predicted)
            {
                displacedMass += movedMass;
                ApplyPredictedDepression(idx, newBack, newTread, DefaultPredictionHold);
                maxDrop = MathF.Max(maxDrop, actualDzVert);
                continue;
            }
            if (movedMass > 0)
            {
                displacedMass += movedMass;
                displacedVol += movedMass / MathF.Max(SnowMaterial.FreshDensity, rho * 0.94f);
                displacedStainMass += movedMass * Stain[idx];
            }

            // A plastic print remains load bearing purely via compacted/pressed snow physics (zero artificial timers).
            pressedTread[idx] = true;
            float prevCrust = Crust[idx];
            float nextCrust = prevCrust>.4f && actualDzVert>.012f ? .22f*prevCrust : prevCrust * MathF.Max(0.15f, 1f - actualDzVert * (6.5f + snowWetness * 2.5f));
            if (prevCrust - nextCrust > maxCrustBreak) maxCrustBreak = prevCrust - nextCrust;

            Withdraw(idx, newBack, newTread, movedMass, press: true);
#if SNOW_RD
            SnowMutationTrace.Record(idx, SnowMutationSource.Foot, backPerp, HBack[idx], treadPerp, HTread[idx], -movedMass);
#endif
            ActiveCompaction[idx] = Math.Clamp(activeComp + actualDzVert / MathF.Max(0.03f, softSink0), 0f, 1f);
            Crust[idx] = nextCrust < 0.04f ? 0f : nextCrust;

            if (actualDzVert > maxDrop) maxDrop = actualDzVert;
            MarkDirty(idx, isContact: true, queueSlump: actualDzVert > .003f);
        }

        if (!predicted && displacedMass > 0)
        {
            double remFoot = DepositLateralBerm(in ch, curSole.X, totalRadius, 0.18f, displacedMass, displacedVol, displacedStainMass,
                rimBias, SnowTuning.FootRimMaxHeight);
            if (remFoot > 1e-12)
                ReturnUnplacedMass(in ch, kLeft, kRight, remFoot, (float)Math.Clamp(displacedStainMass / displacedMass, 0.0, 1.0));
        }

        if (!predicted && maxDrop > 0.004f)
            RelaxLocalSlope(in ch, Math.Max(0, kLeft - 3), Math.Min(ch.NodeCount - 1, kRight + 3), predicted: false);

        if (eventKind != byte.MaxValue && SnowTuning.EnableContactParticles && (maxDrop >= 0.008f || maxCrustBreak >= 0.16f))
        {
            EmitDepression(new SnowDepressionEvent(
                new Vec2(curSole.X, cn.GroundAt(curSole.X) + VisualTread(center) * cn.InvNormalY),
                new Vec2(cn.NormalX, cn.NormalY),
                MathF.Max(maxDrop, maxCrustBreak * 0.04f),
                velX, CompactionAt(center), maxCrustBreak, Stain[center], eventKind));
        }

        if (!predicted && maxDrop > 0f) Journal?.SetActualDepth(maxDrop);
        return maxDrop;
    }

    public float StampFoot(
        Vec2 heel, Vec2 toe, float bootWidth, float normalForce, Vec2 footVel, float dt,
        bool predicted, byte eventKind = 0, float tangentForce = 0f)
    {
        if (!(normalForce > 0f) || !(dt > 0f)) return 0f;
        Vec2 sole = new(0.5f * (heel.X + toe.X), MathF.Min(heel.Y, toe.Y));
        return StampFootContinuous(sole, sole, heel, toe, Math.Clamp(normalForce / 1100f, 0.25f, 1f), MathF.Max(0f, -footVel.Y), footVel.X, dt, predicted, eventKind);
    }

    public float StampFoot(Vec2 worldPos, float halfWidth, float downSpeed, float velX, float bodyMass, bool predicted, float? soleY = null)
    {
        float half = Math.Clamp(halfWidth, 0.11f, 0.16f);
        float y = soleY ?? worldPos.Y;
        float weightN = Math.Clamp(bodyMass * SnowMaterial.Gravity * (downSpeed > 1.2f ? 1.55f + downSpeed * 0.35f : 1.08f), 450f, 3800f);
        return StampFoot(new Vec2(worldPos.X - half, y), new Vec2(worldPos.X + half, y), 0.115f, weightN, new Vec2(velX, -downSpeed), 0.016f, predicted, downSpeed > 1.35f ? (byte)1 : (byte)0);
    }

    // Deep-snow biomechanics (FootCarryPayload + Swept-Volume + Brittle Crust Fracture + Forward Deposit/Airborne Spray):
    // Shallow snow (<0.18m) keeps crisp boot prints; deep loose snow (>=0.22m) is sheared by boot+shin,
    // carried in a bounded Lagrangian payload, and thrown/deposited ahead as an organic asymmetric furrow + mound.
    public float SweepFootCarry(Vec2 prevSole, Vec2 curSole, Vec2 footVel, float dt, ref SnowPayload carry, bool predicted)
    {
        if (!(dt > 0f) || !float.IsFinite(prevSole.X + prevSole.Y + curSole.X + curSole.Y + footVel.X + footVel.Y))
            return 0f;
        float moveX = curSole.X - prevSole.X;
        float absMove = MathF.Abs(moveX);
        if (absMove < .0005f || absMove > 0.65f) return 0f;

        using var entry = predicted ? null : Journal?.Capture(
            SnowOp.FootCarry, curSole, .18f, 0f,
            [prevSole.X, prevSole.Y, footVel.X, footVel.Y, dt, carry.Stain],
            carry.Mass, carry.Volume);

        int center = FindCover(curSole, 0.55f, includePrediction: predicted);
        if (center < 0) return 0f;
        ref readonly SnowTopologyNode cn = ref Topology.Nodes[center];
        ref readonly SnowChain ch = ref Topology.Chains[cn.ChainId];

        float dir = MathF.Sign(moveX);
        // Only activate carry/excavation in deep snow (>=0.22m); shallow snow keeps crisp footprints.
        float depthAtCenter = (predicted ? VisualBack(center) : HBack[center]) * cn.InvNormalY;
        if (depthAtCenter < 0.22f && carry.Mass <= 0.0) return 0f;

        const double maxBootCarryVolume = 0.024; // m^2 cross-section capacity (boot + lower shin)
        float x0 = MathF.Min(prevSole.X, curSole.X) - 0.14f;
        float x1 = MathF.Max(prevSole.X, curSole.X) + 0.14f;
        float spanW = MathF.Max(0.20f, x1 - x0);
        int k0 = Math.Max(0, Topology.BinarySearchChainX(in ch, x0));
        int k1 = Math.Min(ch.NodeCount - 1, Topology.BinarySearchChainX(in ch, x1));

        // Pass 1: measure smooth raised-cosine swept cut volume across [x0, x1] (zero boxcar step or orphan spikes)
        double totalWantedVol = 0.0;
        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            if (!Supported(idx)) continue;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            float u = Math.Clamp((nd.X - x0) / spanW, 0f, 1f);
            float bell = 0.5f * (1f - MathF.Cos(u * (2f * MathF.PI)));
            if (bell <= 0.02f) continue;

            float backPerp = predicted ? VisualBack(idx) : HBack[idx];
            float treadPerp = predicted ? VisualTread(idx) : HTread[idx];
            float backVert = backPerp * nd.InvNormalY;
            float depthFade = SmoothStep(0.16f, 0.28f, backVert);
            if (depthFade <= 0.01f) continue;

            float groundY = nd.GroundAt(nd.X);
            float surfaceY = groundY + backVert;
            float soleAboveGround = MathF.Max(SnowTuning.MinResidualPad, curSole.Y - groundY);
            float immersed = surfaceY - (groundY + soleAboveGround);
            if (immersed < 0.035f) continue;

            float comp = ActiveCompaction[idx];
            float looseness = Math.Clamp(1f - 0.65f * comp, 0.18f, 1f);
            float strain = SweepStrain(bell, absMove, spanW, depthFade, looseness);
            float cut = MathF.Max(0, treadPerp - soleAboveGround*nd.NormalY)*strain;
            float newTread = treadPerp-cut;
            float newBack = backPerp-cut*.30f;
            double dv = NodeVolume(idx) - Volume(idx, newBack, newTread);
            if (dv > 1e-5) totalWantedVol += dv;
        }

        double roomVol = Math.Max(0.0, maxBootCarryVolume - carry.Volume);
        float takeFrac = totalWantedVol > 1e-6 ? (float)Math.Min(1.0, roomVol / totalWantedVol) : 0f;

        // Pass 2: apply uniform smooth bell excavation across the whole span
        float totalCut = 0f;
        float maxNodeCut = 0f;
        float maxCrustFracture = 0f;
        if (takeFrac > 1e-4f)
        {
            for (int k = k0; k <= k1; k++)
            {
                int idx = ch.NodeStart + k;
                if (!Supported(idx)) continue;
                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                float u = Math.Clamp((nd.X - x0) / spanW, 0f, 1f);
                float bell = 0.5f * (1f - MathF.Cos(u * (2f * MathF.PI)));
                if (bell <= 0.02f) continue;

                float backPerp = predicted ? VisualBack(idx) : HBack[idx];
                float treadPerp = predicted ? VisualTread(idx) : HTread[idx];
                float backVert = backPerp * nd.InvNormalY;
                float depthFade = SmoothStep(0.16f, 0.28f, backVert);
                if (depthFade <= 0.01f) continue;

                float groundY = nd.GroundAt(nd.X);
                float surfaceY = groundY + backVert;
                float soleAboveGround = MathF.Max(SnowTuning.MinResidualPad, curSole.Y - groundY);
                float immersed = surfaceY - (groundY + soleAboveGround);
                if (immersed < 0.035f) continue;

                float comp = ActiveCompaction[idx];
                float looseness = Math.Clamp(1f - 0.65f * comp, 0.18f, 1f);
                float strain = SweepStrain(bell, absMove, spanW, depthFade, looseness) * takeFrac;
                float cut = MathF.Max(0, treadPerp - soleAboveGround*nd.NormalY)*strain;
                float newTread = treadPerp-cut;
                float newBack = backPerp-cut*.30f;
                double oldVol = NodeVolume(idx);
                double newVol = Volume(idx, newBack, newTread);
                if (oldVol - newVol <= 1e-6) continue;

                if (predicted)
                {
                    double pMass = Mass(idx);
                    double pTakenMass = Math.Max(pMass - newVol * SnowMaterial.MaxDensity,
                        MassShare(idx, oldVol - newVol) * .14);
                    if (pTakenMass <= 0 || pTakenMass > pMass) continue;
                    double pTakenVol = pTakenMass / Math.Max(SnowMaterial.FreshDensity, Density[idx]);
                    carry.Add(new SnowPayload { Mass = pTakenMass, Volume = pTakenVol, Stain = Stain[idx] });
                    // Server returns ~60% of swept HBack via forward DepositPayload; keep predicted HBack conservative
                    // so client never over-drops HBack below server and springs back in PredDecay.
                    float predBack = MathF.Max(newTread, backPerp - cut * 0.12f);
                    ApplyPredictedDepression(idx, predBack, newTread, DefaultPredictionHold);
                    totalCut += (backPerp - predBack) * nd.InvNormalY;
                    continue;
                }

                double takenMass = Math.Max(Mass(idx)-newVol*SnowMaterial.MaxDensity,
                    MassShare(idx, oldVol-newVol)*.14);
                if (takenMass <= 0) continue;

                float prevCrust = Crust[idx];
                if (prevCrust > 0.40f)
                {
                    float dropCrust = MathF.Min(prevCrust, 0.45f);
                    Crust[idx] = prevCrust - dropCrust;
                    if (dropCrust > maxCrustFracture) maxCrustFracture = dropCrust;
                }
                Withdraw(idx, newBack, newTread, takenMass, press: false);
#if SNOW_RD
                SnowMutationTrace.Record(idx, SnowMutationSource.Foot, backPerp, HBack[idx], treadPerp, HTread[idx], -takenMass);
#endif
                double takenVol = takenMass/Math.Max(SnowMaterial.FreshDensity,Density[idx]);
                carry.Add(new SnowPayload { Mass = takenMass, Volume = takenVol, Stain = Stain[idx] });
                float nodeDrop = MathF.Max(backPerp - HBack[idx], treadPerp - HTread[idx]);
                if (nodeDrop > maxNodeCut) maxNodeCut = nodeDrop;
                totalCut += (backPerp - newBack) * nd.InvNormalY;
                MarkDirty(idx, isContact: true, queueSlump: true);
            }
        }

        if(!predicted && totalCut>0) StepReposeSlumping();

        // Release carried snow ahead of the toe: ~70% smooth cosine forward mound, ~30% airborne clods/spray under wind
        if (predicted && carry.Mass > 1e-5)
        {
            // Keep local carry volume budget synchronized with server release rate without mutating authoritative field.
            double releaseShare = 1 - Math.Exp(-absMove / .095);
            carry.TakeVolume(carry.Volume * releaseShare);
        }
        else if (!predicted && carry.Mass > 1e-5)
        {
            double releaseShare = 1-Math.Exp(-absMove/.095);
            SnowPayload release = carry.TakeVolume(carry.Volume * releaseShare);
            if (release.Mass > 0)
            {
                if (SnowFlights.Capacity - Flights.Count > 8 && (maxCrustFracture > 0.15f || MathF.Abs(footVel.X) > 0.75f))
                {
                    SnowPayload airPart = release.TakeVolume(release.Volume * 0.30);
                    if (airPart.Mass > 0)
                    {
                        Vec2 launchOrigin = new(curSole.X + dir * 0.14f, curSole.Y + 0.12f);
                        Vec2 launchVel = new(dir * Math.Clamp(MathF.Abs(footVel.X) * 0.65f + 0.85f, 0.7f, 2.8f), 1.15f + 0.35f * maxCrustFracture);
                        bool launched = maxCrustFracture > 0.15f
                            ? Flights.LaunchClod(launchOrigin, launchVel, dir * 5f, 1.35f, ref airPart, 0.08f)
                            : Flights.Launch(launchOrigin, launchVel, ref airPart, 0.09f);
                        if (!launched && airPart.Mass > 0) release.Add(airPart);
                    }
                }
                // Pass hintNode=-1 so DepositPayload resolves forward target ahead of toe (wide smooth apron, zero spikes)
                Vec2 depositTarget = new(curSole.X + dir * 0.44f, curSole.Y + 0.04f);
                DepositPayload(depositTarget, 0.42f, ref release, -1, dir * 0.22f);
                if (release.Mass > 0)
                {
                    DepositPayload(curSole, 0.52f, ref release, -1, dir * 0.18f);
                    if (release.Mass > 0) carry.Add(release);
                }
            }
        }
        if (!predicted && maxNodeCut > 0f) Journal?.SetActualDepth(maxNodeCut);
        return totalCut;
    }

    internal void MarkAllTreadsPressedForTest() => Array.Fill(pressedTread, true);
    internal bool IsBlockActive(int block) => (uint)(block >> 6) < (uint)activeBlockBits.Length && (activeBlockBits[block >> 6] & (1UL << (block & 63))) != 0;
    internal void ClearBlockActive(int block) { if ((uint)(block >> 6) < (uint)activeBlockBits.Length) activeBlockBits[block >> 6] &= ~(1UL << (block & 63)); }

    public float StampBelly(Vec2 bellyCenter, float halfSpan, float bellyHeightY, float velX, float dt, bool predicted)
    {
        using var entry = predicted ? null : Journal?.Capture(SnowOp.Belly,bellyCenter,halfSpan,0f,[halfSpan,bellyHeightY,velX,dt]);
        if (dt <= 0f || halfSpan <= 0f || !float.IsFinite(bellyCenter.X + bellyHeightY + velX + dt + halfSpan)) return 0f;
        int center = FindCover(new Vec2(bellyCenter.X, bellyHeightY), 0f, includePrediction: predicted);
        if (center < 0) return 0f;

        ref readonly SnowTopologyNode cn = ref Topology.Nodes[center];
        ref readonly SnowChain ch = ref Topology.Chains[cn.ChainId];

        float radius = MathF.Min(halfSpan, 3.60f);
        float bellyPerp = MathF.Max(0, (bellyHeightY - cn.GroundAt(bellyCenter.X)) * cn.NormalY);
        int spanNodes = (int)MathF.Ceiling((radius + 0.20f) / SnowTopology.NodeSpacing) + 1;
        int k0 = Math.Max(0, cn.LocalIndex - spanNodes), k1 = Math.Min(ch.NodeCount - 1, cn.LocalIndex + spanNodes);

        float maxCut = 0f, speed = MathF.Abs(velX);
        float dir = speed > 0.12f ? MathF.Sign(velX) : 0f;
        double displacedMass = 0.0, displacedVol = 0.0, displacedStain = 0.0;
        double receiverBudget = predicted
            ? 0.0
            : (dir != 0f
                ? BowWaveCapacity(in ch, bellyCenter.X, radius * 0.94f, 0.72f, dir)
                : FootRimCapacity(in ch, bellyCenter.X, radius * 0.92f, 0.40f, 0f));

        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            float dist = MathF.Abs(nd.X - bellyCenter.X);
            if (dist >= radius || !Supported(idx)) continue;

            float back = predicted ? VisualBack(idx) : HBack[idx];
            float tread = predicted ? VisualTread(idx) : HTread[idx];
            if (back <= bellyPerp) continue;

            // Each sampled strip follows the bed tangent, not a single
            // horizontal blade spanning the whole wheelbase on a hill.
            float cut = SnowTyreMaterial.PermanentStroke(back, back - bellyPerp);
            if (cut < 1e-6f) continue;
            float targetBack = back - cut;
            float newTread = MathF.Min(tread, targetBack);

            if (predicted) { ApplyPredictedDepression(idx, targetBack, newTread, DefaultPredictionHold); if (cut > maxCut) maxCut = cut; continue; }

            float rho = Math.Clamp(Density[idx], SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
            double avail = Math.Max(0.0, receiverBudget - displacedMass);
            float swept = MathF.Min(1, speed * dt / (2 * radius));
            double moved = CompactNodeInPlace(idx, ref targetBack, ref newTread, swept, avail, out bool applied);
            if (!applied) continue;
#if SNOW_RD
            SnowMutationTrace.Record(idx, SnowMutationSource.Body, back, HBack[idx], tread, HTread[idx], -moved);
#endif
            cut = back - targetBack;
            if (moved > 0)
            {
                displacedMass += moved;
                displacedVol += moved / MathF.Max(SnowMaterial.FreshDensity, rho * 0.92f);
                displacedStain += moved * Stain[idx];
            }
            Crust[idx] *= Math.Clamp(1 - cut / back, 0f, 1f);
            if (cut > maxCut) maxCut = cut;
            MarkDirty(idx, isContact: true, queueSlump: true);
        }

        if (!predicted && displacedMass > 0)
        {
            double remMass = dir != 0f
                ? DepositBowWave(in ch, bellyCenter.X, radius * 0.94f, 0.72f, dir, displacedMass, displacedVol, displacedStain)
                : DepositLateralBerm(in ch, bellyCenter.X, radius * 0.92f, 0.40f, displacedMass, displacedVol, displacedStain, 0f);
            if (remMass > 1e-12)
                ReturnUnplacedMass(in ch, k0, k1, remMass, (float)Math.Clamp(displacedStain / displacedMass, 0.0, 1.0));
        }
        if (!predicted && maxCut > 0f) Journal?.SetActualDepth(maxCut);
        return maxCut;
    }

    public float StampWheel(
        Vec2 contactPos, float halfLen, float width, float loadForce,
        float velX, float slipSpeed, float sinkageHint, float dt,
        bool tracked, bool predicted, out SnowPayload pickup,
        float plowWork = 0f, float shearWork = 0f, bool resolvedTyre = false, float tyreRadius = .596f)
    {
        using var entry = predicted ? null : Journal?.Capture(SnowOp.Wheel,contactPos,halfLen+.08f,0f,[halfLen,width,loadForce,velX,slipSpeed,sinkageHint,dt,tracked?1:0,plowWork,shearWork,resolvedTyre?1:0,tyreRadius]);
        pickup = default;
        if (!(loadForce > 0f) || !(dt > 0f) || !float.IsFinite(contactPos.X + contactPos.Y + loadForce)) return 0f;
        int center = resolvedTyre && !tracked
            ? FindGround(contactPos, .04f, .04f)
            : FindCover(contactPos, 0.85f, includePrediction: predicted);
        if (center < 0 && resolvedTyre && !tracked)
        {
            // Earlier resolved-tyre journals stored a point on the loaded
            // surface rather than its bed. Accept that same packet layout.
            center = FindCover(contactPos, .85f, includePrediction: predicted);
            if (center >= 0) contactPos = new Vec2(contactPos.X, Topology.Nodes[center].GroundAt(contactPos.X));
        }
        if (center < 0) return 0f;

        ref readonly SnowTopologyNode cn = ref Topology.Nodes[center];
        ref readonly SnowChain ch = ref Topology.Chains[cn.ChainId];

        if (resolvedTyre && !tracked)
        {
            float tyreDrop = RollTyre(in ch, center, contactPos, halfLen, width, loadForce, velX, slipSpeed, dt,
                predicted, plowWork, shearWork, tyreRadius, sinkageHint, out pickup);
            if (!predicted && tyreDrop > 0f) Journal?.SetActualDepth(tyreDrop);
            return tyreDrop;
        }

        float radius = Math.Clamp(halfLen + (tracked ? 0.08f : 0.06f), 0.14f, tracked ? 3.20f : 0.95f);
        float pressure = Math.Clamp(loadForce / MathF.Max(0.04f, radius * 2f * Math.Clamp(width, 0.20f, 0.85f)), 2500f, 220000f);
        int spanNodes = (int)MathF.Ceiling((radius + 0.34f) / SnowTopology.NodeSpacing) + 1;
        int k0 = Math.Max(0, cn.LocalIndex - spanNodes), k1 = Math.Min(ch.NodeCount - 1, cn.LocalIndex + spanNodes);

        float maxDrop = 0f, maxCrustBreak = 0f;
        double bowMass = 0.0, bowVol = 0.0, bowStainMass = 0.0;
        double sideMass = 0.0, sideVol = 0.0, sideStainMass = 0.0;
        bool moving = MathF.Abs(velX) > 0.10f || MathF.Abs(slipSpeed) > 0.18f || plowWork > 0.01f;
        float travelDir = MathF.Abs(velX) > 0.06f ? MathF.Sign(velX) : 0f;
        float bowWidth = tracked ? 0.85f : MathF.Max(0.90f, radius * 2.8f);
        float sideDir = MathF.Abs(slipSpeed) > 0.35f ? -MathF.Sign(slipSpeed) : travelDir;
        double bowBudget = !predicted && travelDir != 0f ? BowWaveCapacity(in ch, contactPos.X, radius * 0.96f, bowWidth, travelDir) : 0.0;
        double sideBudget = !predicted ? FootRimCapacity(in ch, contactPos.X, radius * 0.92f, 0.38f, sideDir) : 0.0;

        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            float dist = MathF.Abs(nd.X - contactPos.X);
            if (dist >= radius) continue;

            float back = predicted ? VisualBack(idx) : HBack[idx];
            float tread = predicted ? VisualTread(idx) : HTread[idx];
            if (back < 0.018f) continue;

            float u = dist / radius;
            float flatFrac = tracked ? 0.56f : 0.36f;
            float w = u <= flatFrac ? 1f : QuinticFade((u - flatFrac) / (1f - flatFrac));

            float rho = Math.Clamp(Density[idx], SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
            float treadHardenedRho = tread < back - 0.008f
                ? Math.Clamp(rho * (back / MathF.Max(0.08f, tread)), rho, SnowMaterial.MaxDensity)
                : rho;
            float bond = Crust[idx];
            float floorPad = back >= 0.09f ? (tracked ? 0.045f : 0.058f) : back * 0.38f;
            float maxPen = MathF.Max(0f, tread - floorPad);
            float contactPerpH = MathF.Max(floorPad, (contactPos.Y - nd.GroundAt(nd.X)) * Math.Clamp(nd.NormalY, 0.01f, 1f));
            if (sinkageHint > 0.005f)
                maxPen = MathF.Min(maxPen, MathF.Max(MathF.Max(sinkageHint * 1.15f, MathF.Max(0f, tread - contactPerpH)), 0.10f));
            if (maxPen < 0.0008f) continue;

            var tmp = new SnowNode { Volume = nd.ArcWidth * tread, Mass = nd.ArcWidth * tread * treadHardenedRho, Stain = Stain[idx] };
            float compArea = SnowMaterial.Compact(ref tmp, nd.ArcWidth, pressure * w, maxPen, radius, dt, ref bond, out float cBreak);
            if (cBreak > maxCrustBreak) maxCrustBreak = cBreak;
            if (compArea <= 1e-7f)
            {
                if (!predicted && MathF.Abs(bond - Crust[idx]) > 0.005f) { Crust[idx] = bond; MarkDirty(idx, isContact: true, queueSlump: false); }
                continue;
            }

            float dzTread = MathF.Min(maxPen, (compArea / nd.ArcWidth) * 1.38f);
            if (moving && travelDir != 0f)
            {
                float excessAboveTrack = MathF.Max(0f, (tread - dzTread) - (contactPerpH + 0.04f));
                if (excessAboveTrack > 0.002f)
                    dzTread = MathF.Min(maxPen, dzTread + excessAboveTrack * (tracked ? 0.58f : 0.35f) * w);
            }

            float newTread = MathF.Max(floorPad, tread - dzTread);
            float newBack = back - w * MathF.Max(0f, back - newTread - (tracked ? 0.04f : 0.16f));

            dzTread = tread - newTread;
            float wheelDeadband = moving ? 0.0001f : 0.0015f;
            if (MathF.Max(dzTread, back - newBack) < wheelDeadband) continue;

            if (tracked && SnowTuning.VehicleFrontCutBlend > 0.001f && w > 0.01f)
            {
                float cut = Math.Clamp(SnowTuning.VehicleFrontCutBlend * w, 0f, 1f);
                if (cut > vehicleFrontCut[idx]) vehicleFrontCut[idx] = cut;
                float targetMask = MathF.Min(baseFrontMask[idx], 1f - vehicleFrontCut[idx]);
                if (targetMask < FrontMask[idx] - 0.002f) { FrontMask[idx] = targetMask; TouchNode(idx); }
            }

            if (predicted) { ApplyPredictedDepression(idx, newBack, newTread, DefaultPredictionHold); if (dzTread > maxDrop) maxDrop = dzTread; continue; }

            float looseFrac = 1f - SnowMaterial.CompactionMetric(rho);
            float plowBoost = Math.Clamp(plowWork * 0.00045f, 0f, 0.16f);
            float displaceFrac = moving
                ? Math.Clamp(((tracked ? 0.38f : 0.44f) + plowBoost) * (0.34f + 0.66f * looseFrac), 0.06f, 0.56f)
                : 0.04f * looseFrac;
            double availBudget = Math.Max(0.0, bowBudget - bowMass) + Math.Max(0.0, sideBudget - sideMass);
            pressedTread[idx] = true;
            double moved = CompactNodeInPlace(idx, ref newBack, ref newTread, displaceFrac, availBudget, out bool applied);
            if (!applied)
            {
                if (HBack[idx] - HTread[idx] < .0005f) pressedTread[idx] = false;
                continue;
            }
#if SNOW_RD
            SnowMutationTrace.Record(idx, SnowMutationSource.Tyre, back, HBack[idx], tread, HTread[idx], -moved);
#endif
            dzTread = tread - newTread;
            float newRho = Density[idx];

            float slipMag = MathF.Abs(slipSpeed) + Math.Clamp(shearWork * 0.0012f, 0f, 1.5f);
            if (moved > 0 && slipMag > 0.32f && pickup.Volume < (tracked ? 0.005 : 0.010))
            {
                double take = moved * Math.Clamp(slipMag * (tracked ? 0.07f : 0.15f) * (1f + snowWetness * 0.25f), 0.05f, 0.38f);
                pickup.Add(new SnowPayload { Mass = take, Volume = take / MathF.Max(140f, newRho), Stain = Stain[idx] });
                moved -= take;
            }

            if (moved > 0)
            {
                double invRho = 1.0 / MathF.Max(SnowMaterial.FreshDensity, rho * 0.90f);
                double stainVal = Stain[idx];
                if (travelDir != 0f)
                {
                    float bowShare = tracked ? 0.94f : 0.88f;
                    double bowAvail = Math.Max(0.0, bowBudget - bowMass);
                    double sideAvail = Math.Max(0.0, sideBudget - sideMass);
                    double toBow = Math.Min(moved * bowShare, bowAvail);
                    double toSide = Math.Min(moved - toBow, sideAvail);
                    double extraBow = Math.Min(moved - toBow - toSide, Math.Max(0.0, bowAvail - toBow));
                    toBow += extraBow;
                    if (toBow > 0) { bowMass += toBow; bowVol += toBow * invRho; bowStainMass += toBow * stainVal; }
                    if (toSide > 0) { sideMass += toSide; sideVol += toSide * invRho; sideStainMass += toSide * stainVal; }
                    double leftover = moved - toBow - toSide;
                    if (leftover > 1e-12)
                        pickup.Add(new SnowPayload { Mass = leftover, Volume = leftover * invRho, Stain = (float)stainVal });
                }
                else { sideMass += moved; sideVol += moved * invRho; sideStainMass += moved * stainVal; }
            }

            float invNy = nd.InvNormalY;
            float oldBear = SnowBearingProfile.RawBearingThickness(back * invNy, tread * invNy, ActiveCompaction[idx]);
            float candComp = MathF.Max(ActiveCompaction[idx], Math.Clamp(SnowMaterial.CompactionMetric(newRho) + 0.25f * w, 0f, 0.92f));
            if (SnowBearingProfile.RawBearingThickness(newBack * invNy, newTread * invNy, candComp) <= oldBear + 1e-5f)
                ActiveCompaction[idx] = candComp;

            Crust[idx] = bond;
            if (dzTread > maxDrop) maxDrop = dzTread;
            MarkDirty(idx, isContact: true, queueSlump: newBack < back - 0.003f);
        }

        if (!predicted && bowMass > 0 && travelDir != 0f)
        {
            double remBow = DepositBowWave(in ch, contactPos.X, radius * 0.96f, bowWidth, travelDir, bowMass, bowVol, bowStainMass);
            if (remBow > 1e-12)
            {
                double f = remBow / bowMass;
                sideMass += remBow; sideVol += bowVol * f; sideStainMass += bowStainMass * f;
            }
        }
        if (!predicted && sideMass > 0)
        {
            double remSide = DepositLateralBerm(in ch, contactPos.X, radius * 0.92f, 0.38f, sideMass, sideVol, sideStainMass, sideDir);
            if (remSide > 1e-12)
                ReturnUnplacedMass(in ch, k0, k1, remSide, (float)Math.Clamp(sideStainMass / sideMass, 0.0, 1.0));
        }

        if (SnowTuning.EnableContactParticles && (maxDrop >= 0.010f || (moving && maxCrustBreak >= 0.15f)))
        {
            EmitDepression(new SnowDepressionEvent(
                new Vec2(contactPos.X, cn.GroundAt(contactPos.X) + VisualTread(center) * cn.InvNormalY),
                new Vec2(cn.NormalX, cn.NormalY),
                MathF.Max(maxDrop, maxCrustBreak * 0.04f),
                velX + slipSpeed * 0.55f, CompactionAt(center), maxCrustBreak, Stain[center], tracked ? (byte)3 : (byte)2));
        }

        if (!predicted && maxDrop > 0f) Journal?.SetActualDepth(maxDrop);
        return maxDrop;
    }

    internal float StampProne(Vec2 sole, float halfSpan, float pressurePa, float impulsePerArea,
        float velX, float dt, bool predicted, bool emitImpact = true)
    {
        using var entry = predicted ? null : Journal?.Capture(SnowOp.Prone,sole,halfSpan,0f,[halfSpan,pressurePa,impulsePerArea,velX,dt]);
        if (!(pressurePa > 0f && dt > 0f) || !float.IsFinite(sole.X + sole.Y + halfSpan + pressurePa + impulsePerArea + dt + velX)) return 0f;
        int center = FindCover(sole, 0.35f, includePrediction: predicted);
        if (center < 0) return 0f;

        ref readonly SnowTopologyNode cn = ref Topology.Nodes[center];
        ref readonly SnowChain ch = ref Topology.Chains[cn.ChainId];
        float radius = MathF.Max(SnowTopology.NodeSpacing, halfSpan) + SnowTopology.NodeSpacing;
        int span = (int)MathF.Ceiling(radius / SnowTopology.NodeSpacing) + 1;
        const float arrestSeconds = 0.10f;
        float load = pressurePa + MathF.Max(0f, impulsePerArea) / arrestSeconds;
        float response = impulsePerArea > 0f ? 1f : 1f - MathF.Exp(-dt / arrestSeconds);
        float maxDrop = 0f;

        for (int k = Math.Max(0, cn.LocalIndex - span); k <= Math.Min(ch.NodeCount - 1, cn.LocalIndex + span); k++)
        {
            int i = ch.NodeStart + k;
            ref readonly SnowTopologyNode n = ref Topology.Nodes[i];
            float u = MathF.Abs(n.X - sole.X) / radius;
            if (u >= 1f || !Supported(i)) continue;

            float back = predicted ? VisualBack(i) : HBack[i], tread = predicted ? VisualTread(i) : HTread[i];
            float rho = Density[i], p = load * QuinticFade(u);
            float active = MathF.Min(back * 0.38f, SnowTuning.ActiveLayerDepth * 0.45f);
            float target = back - active * p / (p + SnowMaterial.YieldPressure(rho, Crust[i]));
            double oldM = Mass(i);
            target = MathF.Max(target, (float)(2 * oldM / (SnowMaterial.MaxDensity * n.ArcWidth)) - back);
            float dz = (tread - target) * response;
            if (dz <= 0.00005f) continue;

            maxDrop = MathF.Max(maxDrop, dz);
            if (predicted) SetPredictedProfile(i, back, tread - dz, DefaultPredictionHold);

            if (impulsePerArea > 0f)
            {
                float side = n.X < sole.X ? -1f : 1f;
                int j = ch.NodeStart + Topology.BinarySearchChainX(in ch, sole.X + side * radius * (1f + 0.7f * u));
                if (j != i && !LockedWall(j) && MathF.Abs(Topology.Nodes[j].X - sole.X) >= radius && Supported(j))
                {
                    float shoulder = predicted ? VisualBack(j) : HBack[j];
                    float room = MathF.Min(nodeHardCap[j], back + SnowTuning.FootRimMaxHeight) - shoulder;
                    float v = MathF.Min(MathF.Max(0f, room) * Topology.Nodes[j].ArcWidth, n.ArcWidth * dz * 0.08f);
                    if (v > 0f)
                    {
                        float h = v / Topology.Nodes[j].ArcWidth;
                        if (predicted) { SetPredictedProfile(j, shoulder + h, VisualTread(j) + h, DefaultPredictionHold); continue; }
                        double dm = MassShare(i, v);
                        MixDepositedSnow(j, ch.Id, h, h, dm, Stain[i], 1f);
                        oldM -= dm;
                        chainMaxHeight[ch.Id] = MathF.Max(chainMaxHeight[ch.Id], HBack[j]);
                        MarkDirty(j, isContact: true, queueSlump: false);
                    }
                }
            }
            if (predicted) continue;
            Store(i, back, tread - dz, oldM, PackedShare(i, oldM), press: true);
            ActiveCompaction[i] = MathF.Max(ActiveCompaction[i], (back - HTread[i]) / MathF.Max(back, SnowTuning.ActiveLayerDepth));
            MarkDirty(i, isContact: true, queueSlump: false);
        }

        if (emitImpact && impulsePerArea > 0f && maxDrop > 0.001f && SnowTuning.EnableContactParticles)
        {
            EmitDepression(new SnowDepressionEvent(
                new Vec2(sole.X, cn.GroundAt(sole.X) + VisualTread(center) * cn.InvNormalY),
                new Vec2(cn.NormalX, cn.NormalY), maxDrop, velX, CompactionAt(center), 0f, Stain[center], 7));
        }
        if (!predicted && maxDrop > 0f) Journal?.SetActualDepth(maxDrop);
        return maxDrop;
    }

    public float StampBody(Vec2 pos, float halfWidth, float sinkFraction, float velX, bool predicted)
    {
        using var entry = predicted ? null : Journal?.Capture(SnowOp.Body,pos,halfWidth,0f,[halfWidth,sinkFraction,velX]);
        int center = FindCover(pos, 0.70f, includePrediction: predicted);
        if (center < 0) return 0f;

        ref readonly SnowTopologyNode cn = ref Topology.Nodes[center];
        ref readonly SnowChain ch = ref Topology.Chains[cn.ChainId];

        float radius = Math.Clamp(halfWidth, 0.12f, 0.95f), bevel = .52f, totalR = radius + bevel;
        int spanNodes = (int)MathF.Ceiling((totalR + 0.32f) / SnowTopology.NodeSpacing) + 1;
        int k0 = Math.Max(0, cn.LocalIndex - spanNodes), k1 = Math.Min(ch.NodeCount - 1, cn.LocalIndex + spanNodes);

        float maxDrop = 0f, maxCrust = 0f, clampedSink = Math.Clamp(sinkFraction, 0.15f, 0.96f);
        double displacedMass = 0.0, displacedVol = 0.0, displacedStainMass = 0.0;
        float lateralFrac = MathF.Abs(velX) > 0.25f ? 0.22f : 0.10f;
        float bodyDir = MathF.Sign(velX);
        double rimBudget = predicted ? 0.0 : FootRimCapacity(in ch, pos.X, radius * 0.90f, 0.36f, bodyDir);

        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            float dist = MathF.Abs(nd.X - pos.X);
            if (dist >= totalR) continue;

            float back = predicted ? VisualBack(idx) : HBack[idx];
            float tread = predicted ? VisualTread(idx) : HTread[idx];
            if (back < 0.018f) continue;

            float w = dist <= radius ? 1f : QuinticFade((dist - radius) / bevel);
            float floorPad = back >= 0.085f ? ResidualTreadFloor : back * 0.38f;
            // The side wall follows a rounded contact envelope. Repeated
            // residence cannot turn the feathered kernel into a box cutter.
            float rim=MathF.Max(0,dist-radius+.035f);
            float contactFloor=floorPad+.92f*(MathF.Sqrt(rim*rim+.0025f)-.05f);
            float targetTread = MathF.Max(contactFloor, back - (back - floorPad) * clampedSink * w);
            if (targetTread >= tread - 0.001f) continue;

            float drop = tread - targetTread;
            float newBack = MathF.Min(back, targetTread + 0.048f);
            if (predicted) { ApplyPredictedDepression(idx, newBack, targetTread, DefaultPredictionHold); if (drop > maxDrop) maxDrop = drop; continue; }

            float rho = Math.Clamp(Density[idx], SnowMaterial.MinDensity, SnowMaterial.MaxDensity);
            double avail = Math.Max(0.0, rimBudget - displacedMass);
            double moved = CompactNodeInPlace(idx, ref newBack, ref targetTread, lateralFrac, avail, out bool applied);
            if (!applied) continue;
#if SNOW_RD
            SnowMutationTrace.Record(idx, SnowMutationSource.Body, back, HBack[idx], tread, HTread[idx], -moved);
#endif
            drop = tread - targetTread;
            if (moved > 0)
            {
                displacedMass += moved;
                displacedVol += moved / MathF.Max(SnowMaterial.FreshDensity, rho * 0.94f);
                displacedStainMass += moved * Stain[idx];
            }

            if (Crust[idx] > maxCrust) maxCrust = Crust[idx];
            ActiveCompaction[idx] = MathF.Max(ActiveCompaction[idx], Math.Clamp(drop / MathF.Max(0.08f, SnowTuning.ActiveLayerDepth * 0.6f), 0f, 0.85f));
            Crust[idx] *= 0.30f;
            if (drop > maxDrop) maxDrop = drop;
            MarkDirty(idx, isContact: true, queueSlump: newBack < back - 0.003f);
        }

        if (!predicted && displacedMass > 0)
        {
            double remBody = DepositLateralBerm(in ch, pos.X, radius * 0.90f, 0.36f, displacedMass, displacedVol, displacedStainMass, bodyDir);
            if (remBody > 1e-12)
                ReturnUnplacedMass(in ch, k0, k1, remBody, (float)Math.Clamp(displacedStainMass / displacedMass, 0.0, 1.0));
        }
        if (maxDrop > 0.004f)
            RelaxLocalSlope(in ch, Math.Max(0, k0 - 2), Math.Min(ch.NodeCount - 1, k1 + 2), predicted);

        if(!predicted && maxDrop>0f) RelaxBodySection(in ch,k0,k1);
        if (SnowTuning.EnableContactParticles && maxDrop >= 0.012f)
        {
            EmitDepression(new SnowDepressionEvent(
                new Vec2(pos.X, cn.GroundAt(pos.X) + VisualTread(center) * cn.InvNormalY),
                new Vec2(cn.NormalX, cn.NormalY), maxDrop, velX, CompactionAt(center), maxCrust, Stain[center], 4));
        }
        if (!predicted && maxDrop > 0f) Journal?.SetActualDepth(maxDrop);
        return maxDrop;
    }

    public void PressInto(Vec2 pos, float radius, float depth) =>
        StampBody(pos, Math.Clamp(radius, 0.14f, 1.2f), Math.Clamp(depth / 0.32f, 0.20f, 0.92f), 0f, predicted: false);

    public SnowPayload Excavate(Vec2 pos, float span, float maxDepth, double maxMass, float surfaceY)
    {
        using var entry = Journal?.Capture(SnowOp.Dig,pos,span*.5f,0f,[span,maxDepth,surfaceY],maxMass);
        if (maxDepth <= 0.001f || maxMass <= 1e-5) return default;
        int center = FindGround(pos, 0.65f, 1.35f);
        if (center < 0) return default;

        ref readonly SnowTopologyNode cn = ref Topology.Nodes[center];
        ref readonly SnowChain ch = ref Topology.Chains[cn.ChainId];

        float radius = Math.Clamp(span * 0.5f, 0.12f, 2.5f);
        int spanNodes = (int)MathF.Ceiling(radius / SnowTopology.NodeSpacing) + 1;
        int k0 = Math.Max(0, cn.LocalIndex - spanNodes), k1 = Math.Min(ch.NodeCount - 1, cn.LocalIndex + spanNodes);

        double totalDesiredMass = 0.0;
        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            float cutPerp = EvalExcavateCut(idx, pos.X, radius, maxDepth);
            if (cutPerp < 0.0005f) continue;
            float newBack = MathF.Max(0f, HBack[idx] - cutPerp);
            float newTread = MathF.Min(newBack, MathF.Max(0f, HTread[idx] - cutPerp));
            float dVol = MathF.Max(0f, (EffectivePerpDepth(idx) - 0.5f * (newBack + newTread)) * Topology.Nodes[idx].ArcWidth);
            totalDesiredMass += MassShare(idx, dVol);
        }
        if (totalDesiredMass <= 1e-7) return default;

        double massScale = totalDesiredMass > maxMass ? Math.Clamp(maxMass / totalDesiredMass, 0.0, 1.0) : 1.0;
        SnowPayload extracted = default;
        float maxCut = 0f, maxCrust = 0f;

        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            float cutPerp = (float)(EvalExcavateCut(idx, pos.X, radius, maxDepth) * massScale);
            if (cutPerp < 0.0005f) continue;

            float newBack = MathF.Max(0f, HBack[idx] - cutPerp);
            float newTread = MathF.Min(newBack, MathF.Max(0f, HTread[idx] - cutPerp));
            float dVol = MathF.Max(0f, (EffectivePerpDepth(idx) - 0.5f * (newBack + newTread)) * Topology.Nodes[idx].ArcWidth);
            if (dVol <= 1e-7f) continue;

            double dm = MassShare(idx, dVol);
            extracted.Add(new SnowPayload { Mass = dm, Volume = dVol, Stain = Stain[idx] });
            if (Crust[idx] > maxCrust) maxCrust = Crust[idx];
#if SNOW_RD
            float oldExBack = HBack[idx], oldExTread = HTread[idx];
#endif
            Withdraw(idx, newBack, newTread, dm);
#if SNOW_RD
            SnowMutationTrace.Record(idx, SnowMutationSource.Shovel, oldExBack, HBack[idx], oldExTread, HTread[idx], -dm);
#endif
            Crust[idx] = 0f;
            if (newBack < MinRenderDepth) { Stain[idx] = 0f; ActiveCompaction[idx] = 0f; }
            if (cutPerp > maxCut) maxCut = cutPerp;
            MarkDirty(idx, isContact: true, queueSlump: true);
        }

        if (maxCut >= 0.008f)
            LevelExcavatedFloor(in ch, Math.Max(0, k0 - 2), Math.Min(ch.NodeCount - 1, k1 + 2));

        if (maxCut >= 0.015f)
        {
            EmitDepression(new SnowDepressionEvent(
                new Vec2(pos.X, cn.GroundAt(pos.X) + HTread[center] * cn.InvNormalY),
                new Vec2(cn.NormalX, cn.NormalY), maxCut, 0f, SnowMaterial.CompactionMetric(Density[center]), maxCrust, Stain[center], 5));
        }

        if (maxCut > 0f) Journal?.SetActualDepth(maxCut);
        return extracted;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float EvalExcavateCut(int idx, float centerX, float radius, float maxDepth)
    {
        if (HBack[idx] < MinRenderDepth) return 0f;
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
        float dist = MathF.Abs(nd.X - centerX);
        if (dist >= radius) return 0f;
        float u = dist / radius;
        float w = u <= 0.42f ? 1f : QuinticFade((u - 0.42f) / 0.58f);
        return MathF.Min(HBack[idx], maxDepth * nd.NormalY * w);
    }

    private void LevelExcavatedFloor(in SnowChain ch, int l0, int l1)
    {
        for (int pass = 0; pass < 3; pass++)
        {
            slumpTouchedCount = 0;
            for (int k = l0 + 1; k < l1; k++)
            {
                int idx = ch.NodeStart + k;
                float cur = HBack[idx];
                if (cur <= MinRenderDepth || cur > 0.14f) continue;
                int iL = idx - 1, iR = idx + 1;
                float avg = 0.5f * (HBack[iL] + HBack[iR]);
                if (cur <= avg + 0.003f) continue;

                float halfMoveVol = (cur - avg) * 0.275f * Topology.Nodes[idx].ArcWidth;
                QueueTransfer(idx, iL, halfMoveVol, MathF.Max(0f, nodeHardCap[iL] - EffectivePerpDepth(iL)));
                QueueTransfer(idx, iR, halfMoveVol, MathF.Max(0f, nodeHardCap[iR] - EffectivePerpDepth(iR)));
            }
            if (slumpTouchedCount == 0) break;
            CommitTransfers(weather: true);
        }
    }

    public void Carve(Vec2 pos, float radius, float amount) =>
        Excavate(pos, radius * 2f, amount, double.MaxValue, pos.Y);

    public SnowPayload PickUpPowder(Vec2 pos, float halfSpan, float filmDepth, bool preview)
    {
        if (filmDepth <= 0.0004f) return default;
        int center = FindCover(pos, 0.35f, includePrediction: preview);
        if (center < 0) return default;
        float takeH = MathF.Min(filmDepth, HBack[center] * 0.25f);
        if (takeH <= 0.0003f) return default;
        float span = Math.Clamp(halfSpan * 2f, 0.08f, 0.32f);
        float vol = takeH * span;
        if (preview) return new SnowPayload { Volume = vol, Mass = vol * Density[center], Stain = Stain[center] };
        return Excavate(pos, MathF.Max(0.10f, span), takeH, vol * Density[center] * 1.1f, pos.Y);
    }

    public bool DepositPayload(Vec2 pos, float spread, ref SnowPayload payload, int hintNode = -1, float runout = 0f)
    {
        using var entry = Journal?.Capture(SnowOp.Deposit,pos,spread,0f,[spread,hintNode,runout,payload.Stain],payload.Mass,payload.Volume);
        if (payload.Mass <= 0 || payload.Volume <= 0) return false;
        Vec2 target = new(pos.X + runout * 0.35f, pos.Y);
        int center = hintNode >= 0 && hintNode < Count ? hintNode : FindGround(target, 0.75f, 1.40f);
        if (center < 0) center = FindGround(pos, 0.75f, 1.40f);
        if (center < 0) return false;

        ref readonly SnowTopologyNode cn = ref Topology.Nodes[center];
        ref readonly SnowChain ch = ref Topology.Chains[cn.ChainId];
        if (hintNode < 0 && MathF.Abs(cn.Slope) > 0.38f && HBack[center] > 0.45f) return false;

        float r = cn.IsIndoorReceiver
            ? Math.Clamp(MathF.Max(spread * 1.18f, 0.98f), 0.80f, 2.4f)
            : Math.Clamp(spread * 0.78f, 0.12f, 2.4f);
        float skew = Math.Clamp(runout * 0.42f, -0.40f, 0.40f);
        float rNear = r * (1f - 0.32f * MathF.Abs(skew)), rFar = r * (1f + 0.42f * MathF.Abs(skew));
        int spanNodes = (int)MathF.Ceiling(MathF.Max(rNear, rFar) / SnowTopology.NodeSpacing) + 1;
        int k0 = Math.Max(0, cn.LocalIndex - spanNodes), k1 = Math.Min(ch.NodeCount - 1, cn.LocalIndex + spanNodes);

        bool clump = !cn.IsIndoorReceiver && spread >= 0.42f && payload.Volume > 0.008;
        float heapPhase = target.X * 2.7f + (float)payload.Volume * 19.3f;

        double totalWeight = 0.0;
        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            float w = EvalHeapWeight(idx, target.X, skew, rNear, rFar, clump, heapPhase);
            if (cn.IsIndoorReceiver && w > 0f)
            {
                // Taper spilled snow smoothly near indoor chain boundaries so doorways and hatch shafts never get 90-degree snow walls.
                float distEdge = MathF.Min(Topology.Nodes[idx].X - ch.Bounds.Left, ch.Bounds.Right - Topology.Nodes[idx].X);
                float edgeTaper = MathF.Min(0.32f, (ch.Bounds.Right - ch.Bounds.Left) * 0.28f);
                w *= SmoothStep(0.0f, edgeTaper, distEdge);
            }
            if (w > 0f) totalWeight += w * Topology.Nodes[idx].ArcWidth;
        }
        if (totalWeight <= 1e-7) return false;

        double beforeMass = payload.Mass, startVol = payload.Volume;
        float payloadStain = payload.Stain;
        double depositedVol = 0.0, depositedMass = 0.0;
        float maxAddPerp = 0f;

        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            float w = EvalHeapWeight(idx, target.X, skew, rNear, rFar, clump, heapPhase);
            if (cn.IsIndoorReceiver && w > 0f)
            {
                float distEdge = MathF.Min(Topology.Nodes[idx].X - ch.Bounds.Left, ch.Bounds.Right - Topology.Nodes[idx].X);
                float edgeTaper = MathF.Min(0.32f, (ch.Bounds.Right - ch.Bounds.Left) * 0.28f);
                w *= SmoothStep(0.0f, edgeTaper, distEdge);
            }
            if (w <= 0f) continue;

            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            float room = MathF.Max(0f, nodeHardCap[idx] - HBack[idx]);
            double addVol = Math.Min(startVol - depositedVol, Math.Min(startVol * (w * nd.ArcWidth / totalWeight), room * nd.ArcWidth));
            if (addVol <= 0f) continue;

            float addPerp = (float)(addVol / nd.ArcWidth);
            double addMass = beforeMass * (addVol / startVol);
#if SNOW_RD
            float oldDepBack = HBack[idx], oldDepTread = HTread[idx];
#endif
            MixDepositedSnow(idx, ch.Id, addPerp, addPerp, addMass, payloadStain, 0.45f);
#if SNOW_RD
            SnowMutationTrace.Record(idx, SnowMutationSource.Deposit, oldDepBack, HBack[idx], oldDepTread, HTread[idx], addMass);
#endif
            depositedVol += addVol;
            depositedMass += addMass;
            if (addPerp > maxAddPerp) maxAddPerp = addPerp;
            MarkDirty(idx, isContact: true, queueSlump: true);
        }

        if (depositedMass <= 0.0) return false;
        // Repose runs once per gravity tick, independent of the number of grains landing.

        payload.Mass = Math.Max(0.0, beforeMass - depositedMass);
        payload.Volume = Math.Max(0.0, startVol - depositedVol);
        if (depositedVol >= startVol * (1.0 - 1e-13)) payload = default;
        if (maxAddPerp > 0f) Journal?.SetActualDepth(maxAddPerp);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float EvalHeapWeight(int idx, float targetX, float skew, float rNear, float rFar, bool clump, float phase)
    {
        if (!Supported(idx) || nodeHardCap[idx] - HBack[idx] <= 0.001f) return 0f;
        float x = Topology.Nodes[idx].X;
        float signedDx = x - targetX;
        float sideR = (skew == 0f || MathF.Sign(signedDx) == MathF.Sign(skew)) ? rFar : rNear;
        float u = MathF.Abs(signedDx) / sideR;
        if (u >= 1f) return 0f;
        float w = QuinticFade(u);
        if (clump)
        {
            float flank = Math.Clamp((u - 0.18f) / 0.42f, 0f, 1f);
            float lump = 1f + flank * (0.22f * MathF.Sin(x * 4.4f + phase) + 0.14f * MathF.Cos(x * 7.6f - phase * 0.7f));
            w *= Math.Clamp(lump, 0.66f, 1.38f);
        }
        return w;
    }

    public void Deposit(Vec2 pos, float radius, float amount)
    {
        if (amount <= 0.001f) return;
        float vol = amount * Math.Clamp(radius, 0.20f, 1.8f);
        var load = new SnowPayload { Volume = vol, Mass = vol * SnowMaterial.FreshDensity };
        DepositPayload(pos, radius * 2f, ref load);
    }

    public void Spill(Vec2 origin, Vec2 velocity, ref SnowPayload payload, float width)
    {
        if (payload.Mass > 0) Flights.Launch(origin, velocity, ref payload, width);
    }

    public void ReleaseTireChunk(Vec2 origin, Vec2 velocity, float spin, ref SnowPayload payload)
    {
        if (payload.Mass <= 0) return;
        if (payload.Volume >= TireFlightMinimumVolume) Flights.LaunchClod(origin, velocity, spin, 1.15f, ref payload, 0.24f);
        else DepositPayload(origin, 0.24f, ref payload);
    }

    public void AddStain(Vec2 pos, float radius, float amount)
    {
        using var entry = Journal?.Capture(SnowOp.Stain,pos,radius,0,[radius,amount]);
        if (amount <= 0.002f) return;
        int center = FindCover(pos, 0.85f, includePrediction: false);
        if (center < 0) return;
        ref readonly SnowTopologyNode cn = ref Topology.Nodes[center];
        ref readonly SnowChain ch = ref Topology.Chains[cn.ChainId];

        float r = Math.Clamp(radius, 0.08f, 0.65f);
        int span = (int)MathF.Ceiling(r / SnowTopology.NodeSpacing) + 1;
        for (int k = Math.Max(0, cn.LocalIndex - span); k <= Math.Min(ch.NodeCount - 1, cn.LocalIndex + span); k++)
        {
            int idx = ch.NodeStart + k;
            if (HBack[idx] < MinRenderDepth) continue;
            float dist = MathF.Abs(Topology.Nodes[idx].X - pos.X);
            if (dist >= r) continue;
            float ns = Math.Clamp(Stain[idx] + amount * QuinticFade(dist / r), 0f, 1f);
            if (ns > Stain[idx] + 0.003f) { Stain[idx] = ns; MarkDirty(idx, isContact: false, queueSlump: false); }
        }
    }

    private double BowWaveCapacity(in SnowChain ch, float centerX, float innerDist, float waveWidth, float travelDir)
    {
        float dir = travelDir >= 0f ? 1f : -1f;
        float startAhead = innerDist * 0.75f, outerDist = innerDist + waveWidth, spanAhead = outerDist - startAhead;
        if (spanAhead <= 1e-4f) return 0.0;
        int kCenter = Topology.BinarySearchChainX(in ch, centerX + dir * (innerDist + waveWidth * 0.42f));
        int span = (int)MathF.Ceiling((waveWidth * 0.75f + 0.12f) / SnowTopology.NodeSpacing) + 1;
        int k0 = Math.Max(0, kCenter - span), k1 = Math.Min(ch.NodeCount - 1, kCenter + span);

        double weightSum = 0.0, minCapacity = double.PositiveInfinity;
        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            if (!Supported(idx) || LockedWall(idx)) continue;
            float ahead = (Topology.Nodes[idx].X - centerX) * dir;
            float room = nodeHardCap[idx] - HBack[idx];
            if (ahead < startAhead || ahead >= outerDist || room <= 0.002f) continue;
            float u = (ahead - startAhead) / spanAhead;
            float lobe = MathF.Sin(Math.Clamp(u, 0f, 1f) * MathF.PI);
            double weight = lobe * lobe * (1.28f - 0.52f * u) * Topology.Nodes[idx].ArcWidth;
            if (weight <= 0.0) continue;
            weightSum += weight;
            double cap = Math.Max(0.0, room * Topology.Nodes[idx].ArcWidth * SnowMaterial.FreshDensity);
            minCapacity = Math.Min(minCapacity, cap / weight);
        }
        return weightSum > 1e-7 ? minCapacity * weightSum : 0.0;
    }

    private double DepositBowWave(
        in SnowChain ch, float centerX, float innerDist, float waveWidth, float travelDir,
        double mass, double volume, double stainMass)
    {
        if (mass <= 0.0) return 0.0;
        float dir = travelDir >= 0f ? 1f : -1f;
        float startAhead = innerDist * 0.75f, outerDist = innerDist + waveWidth, spanAhead = outerDist - startAhead;
        if (spanAhead <= 1e-4f) return mass;
        int kCenter = Topology.BinarySearchChainX(in ch, centerX + dir * (innerDist + waveWidth * 0.42f));
        int span = (int)MathF.Ceiling((waveWidth * 0.75f + 0.12f) / SnowTopology.NodeSpacing) + 1;
        int k0 = Math.Max(0, kCenter - span), k1 = Math.Min(ch.NodeCount - 1, kCenter + span);

        double weightSum = 0.0;
        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            if (!Supported(idx) || LockedWall(idx)) continue;
            float ahead = (Topology.Nodes[idx].X - centerX) * dir;
            if (ahead < startAhead || ahead >= outerDist || nodeHardCap[idx] - HBack[idx] <= 0.002f) continue;
            float u = (ahead - startAhead) / spanAhead;
            float lobe = MathF.Sin(Math.Clamp(u, 0f, 1f) * MathF.PI);
            weightSum += lobe * lobe * (1.28f - 0.52f * u) * Topology.Nodes[idx].ArcWidth;
        }
        if (weightSum <= 1e-7) return mass;

        float stain = mass > 1e-6 ? (float)(stainMass / mass) : 0f;
        double depositedMass = 0.0;
        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            if (!Supported(idx) || LockedWall(idx)) continue;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            float ahead = (nd.X - centerX) * dir;
            if (ahead < startAhead || ahead >= outerDist) continue;
            float room = MathF.Max(0f, nodeHardCap[idx] - HBack[idx]);
            if (room <= 0.002f) continue;

            float u = (ahead - startAhead) / spanAhead;
            float lobe = MathF.Sin(Math.Clamp(u, 0f, 1f) * MathF.PI);
            double frac = (lobe * lobe * (1.28f - 0.52f * u) * nd.ArcWidth) / weightSum;
            float rawAddH = (float)(volume * frac) / nd.ArcWidth;
            float addH = MathF.Min(room, rawAddH);
            double appliedM = Math.Min(mass - depositedMass,
                mass * frac * (rawAddH > 1e-9f ? Math.Clamp((double)addH / rawAddH, 0.0, 1.0) : 1.0));
            float nextBack = MathF.Min(nodeHardCap[idx], HBack[idx] + addH);
            float nextTread = MathF.Min(nextBack, HTread[idx] + addH);
            double maxRoomMass = Math.Max(0.0, Volume(idx, nextBack, nextTread) * SnowMaterial.MaxDensity - Mass(idx));
            appliedM = Math.Min(appliedM, maxRoomMass);
            if (appliedM <= 0.0) continue;

#if SNOW_RD
            float oldBwBack = HBack[idx], oldBwTread = HTread[idx];
#endif
            MixDepositedSnow(idx, ch.Id, addH, addH, appliedM, stain, 0.65f);
#if SNOW_RD
            SnowMutationTrace.Record(idx, SnowMutationSource.Deposit, oldBwBack, HBack[idx], oldBwTread, HTread[idx], appliedM);
#endif
            depositedMass += appliedM;
            MarkDirty(idx, isContact: true, queueSlump: true);
        }
        return Math.Max(0.0, mass - depositedMass);
    }

    // Reserve pore volume before cutting a footprint. Purely physical plastic tread wall (no timer locks).
    private bool LockedWall(int i) => pressedTread[i];

    private double FootRimCapacity(in SnowChain ch, float centerX, float innerDist, float bermWidth, float tangentDir)
    {
        float outerDist = innerDist + bermWidth;
        int kCenter = Topology.BinarySearchChainX(in ch, centerX);
        int span = (int)MathF.Ceiling(outerDist / SnowTopology.NodeSpacing) + 1;
        int k0 = Math.Max(0, kCenter - span), k1 = Math.Min(ch.NodeCount - 1, kCenter + span);

        double weightSum = 0.0, minCapacity = double.PositiveInfinity;
        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            float signed = Topology.Nodes[idx].X - centerX, dist = MathF.Abs(signed);
            if (dist < innerDist || dist >= outerDist || HBack[idx] <= 0.03f || !Supported(idx) || LockedWall(idx)) continue;
            float s = MathF.Sin((dist - innerDist) / bermWidth * MathF.PI);
            float dirBias = tangentDir != 0f ? (MathF.Sign(signed) == MathF.Sign(tangentDir) ? 1.28f : 0.72f) : 1.0f;
            double weight = s * s * dirBias * Topology.Nodes[idx].ArcWidth;
            if (weight <= 0) continue;
            weightSum += weight;
            minCapacity = Math.Min(minCapacity, Math.Max(0, Volume(idx, HBack[idx], HTread[idx]) * SnowMaterial.MaxDensity - Mass(idx)) / weight);
        }
        return weightSum > 1e-7 ? minCapacity * weightSum : 0;
    }

    private double DepositLateralBerm(
        in SnowChain ch, float centerX, float innerDist, float bermWidth,
        double mass, double volume, double stainMass, float tangentDir, float maxBermHeight = 0.015f)
    {
        if (mass <= 0.0) return 0.0;
        float outerDist = innerDist + bermWidth;
        int kCenter = Topology.BinarySearchChainX(in ch, centerX);
        int span = (int)MathF.Ceiling(outerDist / SnowTopology.NodeSpacing) + 1;
        int k0 = Math.Max(0, kCenter - span), k1 = Math.Min(ch.NodeCount - 1, kCenter + span);

        double weightSum = 0.0;
        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            float signed = Topology.Nodes[idx].X - centerX, dist = MathF.Abs(signed);
            if (dist < innerDist || dist >= outerDist || HBack[idx] <= 0.03f || !Supported(idx) || LockedWall(idx)) continue;
            float s = MathF.Sin((dist - innerDist) / bermWidth * MathF.PI);
            float dirBias = tangentDir != 0f ? (MathF.Sign(signed) == MathF.Sign(tangentDir) ? 1.28f : 0.72f) : 1.0f;
            weightSum += s * s * dirBias * Topology.Nodes[idx].ArcWidth;
        }
        if (weightSum <= 1e-7) return mass;

        float stain = mass > 1e-6 ? (float)(stainMass / mass) : 0f;
        float perStepCap = MathF.Max(.001f, maxBermHeight);
        float crestCap = MathF.Min(.010f, maxBermHeight);
        float leftBase = HBack[ch.NodeStart + k0];
        float rightBase = HBack[ch.NodeStart + k1];
        float spanInv = k1 > k0 ? 1f / (k1 - k0) : 0f;
        float bermHeightCap = MathF.Max(0.004f, maxBermHeight);
        double depositedMass = 0.0;

        for (int k = k0; k <= k1; k++)
        {
            int idx = ch.NodeStart + k;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            float signed = nd.X - centerX, dist = MathF.Abs(signed);
            if (dist < innerDist || dist >= outerDist || HBack[idx] <= 0.03f || !Supported(idx) || LockedWall(idx)) continue;

            float s = MathF.Sin((dist - innerDist) / bermWidth * MathF.PI);
            float dirBias = tangentDir != 0f ? (MathF.Sign(signed) == MathF.Sign(tangentDir) ? 1.28f : 0.72f) : 1.0f;
            double frac = (s * s * dirBias * nd.ArcWidth) / weightSum;

            float prevH = k > 0 ? HBack[idx - 1] : HBack[idx];
            float nextH = k + 1 < ch.NodeCount ? HBack[idx + 1] : HBack[idx];
            float hard = MathF.Max(0f, nodeHardCap[idx]);
            float baselineH = leftBase + (rightBase - leftBase) * ((k - k0) * spanInv);
            float neighborCap = 0.5f * (prevH + nextH) + crestCap;
            float localCeiling = MathF.Min(hard, MathF.Min(neighborCap, baselineH + bermHeightCap));
            float addH = MathF.Min(perStepCap, MathF.Min(MathF.Max(0f, localCeiling - HBack[idx]), (float)(volume * frac) / nd.ArcWidth));
            float nextBack = MathF.Min(hard, HBack[idx] + addH);
            float nextTread = MathF.Min(nextBack, HTread[idx] + addH);
            double maxRoomMass = Math.Max(0.0, Volume(idx, nextBack, nextTread) * SnowMaterial.MaxDensity - Mass(idx));
            double addM = Math.Min(mass - depositedMass, Math.Min(mass * frac, maxRoomMass));
            if (addM <= 0.0) continue;

#if SNOW_RD
            float oldBermBack = HBack[idx], oldBermTread = HTread[idx];
#endif
            MixDepositedSnow(idx, ch.Id, addH, addH, addM, stain, 1f);
#if SNOW_RD
            SnowMutationTrace.Record(idx, SnowMutationSource.Deposit, oldBermBack, HBack[idx], oldBermTread, HTread[idx], addM);
#endif
            depositedMass += addM;
            MarkDirty(idx, isContact: true, queueSlump: true);
        }
        return Math.Max(0.0, mass - depositedMass);
    }

    private void ReturnUnplacedMass(in SnowChain ch, int k0, int k1, double remMass, float stain)
    {
        if (remMass <= 1e-12) return;
        for (int pass = 0; pass < 2 && remMass > 1e-12; pass++)
        {
            for (int k = k0; k <= k1 && remMass > 1e-12; k++)
            {
                int idx = ch.NodeStart + k;
                if (!Supported(idx)) continue;
                double roomMass = pass == 0
                    ? Math.Max(0.0, Volume(idx, HBack[idx], HTread[idx]) * SnowMaterial.MaxDensity - Mass(idx))
                    : Math.Max(0.0, Volume(idx, nodeHardCap[idx], nodeHardCap[idx]) * SnowMaterial.MaxDensity - Mass(idx));
                if (roomMass <= 1e-12) continue;
                double put = Math.Min(remMass, roomMass);
                float addH = pass == 0 ? 0f : MathF.Min(MathF.Max(0f, nodeHardCap[idx] - HBack[idx]), (float)(put / (SnowMaterial.MaxDensity * Topology.Nodes[idx].ArcWidth)));
#if SNOW_RD
                float oldRetBack = HBack[idx], oldRetTread = HTread[idx];
#endif
                MixDepositedSnow(idx, ch.Id, addH, addH, put, stain, 1f);
#if SNOW_RD
                SnowMutationTrace.Record(idx, SnowMutationSource.Deposit, oldRetBack, HBack[idx], oldRetTread, HTread[idx], put);
#endif
                remMass -= put;
                MarkDirty(idx, isContact: true, queueSlump: false);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double CompactNodeInPlace(int idx, float newBack, float newTread, float displaceFrac)
    {
        double volume = Volume(idx, newBack, newTread);
        double moved = Math.Max(Mass(idx) - volume * SnowMaterial.MaxDensity,
            MassShare(idx, NodeVolume(idx) - volume) * displaceFrac);
        Withdraw(idx, newBack, newTread, moved, press: true);
        return moved;
    }

    private double CompactNodeInPlace(int idx, ref float newBack, ref float newTread, float displaceFrac, double maxDisplaceMass, out bool applied)
    {
        double oldMass = Mass(idx);
        double oldVol = NodeVolume(idx);
        double newVol = Volume(idx, newBack, newTread);
        double avail = Math.Max(0.0, maxDisplaceMass);
        double minVol = (oldMass - avail) / SnowMaterial.MaxDensity;
        if (newVol < minVol)
        {
            double dv = oldVol - newVol;
            if (dv <= 1e-10 || oldVol <= minVol)
            {
                applied = false;
                return 0.0;
            }
            float fraction = (float)Math.Clamp((oldVol - minVol) / dv, 0.0, 1.0);
            if (fraction <= 0f)
            {
                applied = false;
                return 0.0;
            }
            newBack = HBack[idx] + fraction * (newBack - HBack[idx]);
            newTread = HTread[idx] + fraction * (newTread - HTread[idx]);
            newVol = Volume(idx, newBack, newTread);
        }
        double moved = Math.Clamp(
            Math.Max(oldMass - newVol * SnowMaterial.MaxDensity, MassShare(idx, Math.Max(0.0, oldVol - newVol)) * displaceFrac),
            0.0, Math.Min(oldMass, avail));
        Withdraw(idx, newBack, newTread, moved, press: true);
        applied = true;
        return moved;
    }

    private void MixDepositedSnow(int idx, int chainId, float addBack, float addTread, double addMass, float addStain, float crustKeep)
    {
        double oldMass = Mass(idx), totalMass = oldMass + addMass;
        if (totalMass <= 0) return;
        float back = MathF.Min(nodeHardCap[idx], HBack[idx] + addBack);
        float tread = MathF.Min(back, HTread[idx] + addTread);
        Store(idx, back, tread, totalMass, CompactedMass[idx], press: addBack == 0);
        Stain[idx] = Math.Clamp((float)((Stain[idx] * oldMass + addStain * addMass) / totalMass), 0f, 1f);
        MeltFilm[idx] *= MathF.Exp(-120 * addBack);
        Crust[idx] *= crustKeep;
        chainMaxHeight[chainId] = MathF.Max(chainMaxHeight[chainId], HBack[idx]);
    }

    private bool processingSlump;
    public void StepReposeSlumping()
    {
        if (slumpQueue.Count == 0) return;
        processingSlump = true;
        float baseRepose = Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent, 0.42f, 0.62f);

        for (int subPass = 0; subPass < 4 && slumpQueue.Count > 0; subPass++)
        {
            slumpTouchedCount = 0;
            nextSlumpQueue.Clear();
            ReadOnlySpan<int> qSpan = CollectionsMarshal.AsSpan(slumpQueue);
            foreach(int i in qSpan) slumpQueued[i]=false;
            foreach(int i in qSpan)
            {
                ref readonly var node=ref Topology.Nodes[i];
                if(node.LocalIndex+1<Topology.Chains[node.ChainId].NodeCount) YieldSection(i);
            }

            for (int q = 0; q < qSpan.Length; q++)
            {
                int idx = qSpan[q];
                SlumpVisits++;

                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                ref readonly SnowChain ch = ref Topology.Chains[nd.ChainId];

                // FreeEave edge collapse: snow pushed over an unsupported platform/roof edge or open doorway falls cleanly
                if (Supported(idx) && HBack[idx] > 0.04f &&
                    ((nd.LocalIndex == 0 && ch.LeftEnd == SnowEndKind.FreeEave) ||
                     (nd.LocalIndex == ch.NodeCount - 1 && ch.RightEnd == SnowEndKind.FreeEave)))
                {
                    float eaveBond = MathF.Max(CompactionAt(idx), Crust[idx]);
                    float eaveHold = 0.055f + eaveBond * 0.22f;
                    if (HBack[idx] > eaveHold + 0.015f)
                    {
                        bool isLeft = nd.LocalIndex == 0 && ch.LeftEnd == SnowEndKind.FreeEave;
                        float dir = isLeft ? -1f : 1f;
                        // Bound discharge by the fall available at the last
                        // supported edge. Downstream transport must catch up first.
                        int upstream=isLeft?idx+1:idx-1;
                        float supply=ch.NodeCount>1
                            ? MathF.Max(0,Depth(idx)-Depth(upstream)+.044f)*nd.NormalY
                            : HBack[idx];
                        float excessH = MathF.Min(supply,MathF.Min(HBack[idx] * 0.28f, HBack[idx] - eaveHold));
                        float releaseVol = 0.5f * (excessH + MathF.Max(0f, excessH - (HBack[idx] - HTread[idx]))) * nd.ArcWidth;
                        Vec2 lipOrigin = new(nd.X + dir * (nd.Width * 0.65f + 0.05f), nd.GroundY + HBack[idx] * 0.45f);
                        Vec2 lipVel = new(dir * (0.28f + 0.18f * (1f - eaveBond)), -0.22f);
                        // Collapse over a FreeEave only when there is an actual vertical drop-off past the edge (roof/platform edge, not a flush doorway threshold).
                        bool clearHoriz = Grid.Geometry.SnowSegmentClear(new Vec2(nd.X, nd.GroundY + MathF.Min(0.14f, HBack[idx] * 0.45f)), lipOrigin);
                        bool hasDropOff = clearHoriz && Grid.Geometry.SnowSegmentClear(new Vec2(lipOrigin.X, nd.GroundY + 0.08f), new Vec2(lipOrigin.X, nd.GroundY - 0.32f));
                        if (hasDropOff && !Flights.CanAcceptSpill) EnqueueNextSlump(idx, ch.Id);
                        if (hasDropOff && releaseVol>1e-8f && ReleaseNodeSnowToFlight(idx, releaseVol, lipOrigin, lipVel, isEdgeCollapse: true))
                        {
                            SlumpTransfers++;
                            EnqueueNextSlump(isLeft ? idx + 1 : idx - 1, ch.Id);
                            EnqueueNextSlump(idx, ch.Id);
                        }
                    }
                }

                if (nd.LocalIndex >= ch.NodeCount - 1) continue;

                int rIdx = idx + 1;
                ref readonly SnowTopologyNode rnd = ref Topology.Nodes[rIdx];
                float dx = MathF.Max(0.02f, rnd.X - nd.X);
                float yL = nd.GroundY + HBack[idx] * nd.InvNormalY;
                float yR = rnd.GroundY + HBack[rIdx] * rnd.InvNormalY;
                float dy = yL - yR;
                // Steep structural faces shed via the avalanche operator.
                // Bound the bed component so thickness diffusion and gravity
                // cannot pump the same pair in opposite directions at rest.
                float grade=nd.GroundY-rnd.GroundY;
                if(MathF.Abs(grade)>.45f*dx)
                    dy=Depth(idx)-Depth(rIdx)+Math.Clamp(grade,-.45f*dx,.45f*dx);
                int hi = dy > 0f ? idx : rIdx, lo = dy > 0f ? rIdx : idx;
                if (!Supported(hi) || HBack[hi] <= .002f) continue;

                // Open hatch / gate edge undercutting: snow bordering an unsupported opening collapses to natural repose slope
                if (!Supported(lo))
                {
                    ref readonly SnowTopologyNode edgeDonor = ref Topology.Nodes[hi];
                    ref readonly SnowTopologyNode holeNode = ref Topology.Nodes[lo];
                    float edgeBond = MathF.Max(CompactionAt(hi), Crust[hi]);
                    float overhangHold = edgeBond < 0.25f
                        ? (0.012f + edgeBond * 0.05f)
                        : (0.022f + edgeBond * 0.065f);
                    if (HBack[hi] > overhangHold)
                    {
                        float dropFrac = edgeBond < 0.25f ? 0.32f : 0.22f;
                        float dropH = MathF.Min(HBack[hi] * dropFrac, HBack[hi] - overhangHold * 0.55f);
                        float releaseVol = 0.5f * (dropH + MathF.Max(0f, dropH - (HBack[hi] - HTread[hi]))) * edgeDonor.ArcWidth;
                        float inwardDir = MathF.Sign(holeNode.X - edgeDonor.X);
                        Vec2 lipOrigin = new(holeNode.X, holeNode.GroundY + .045f);
                        Vec2 lipVel = new(inwardDir * (0.28f + 0.16f * (1f - edgeBond)), -0.38f);
                        // Retry the exposed pair even when the flight pool is full.
                        EnqueueNextSlump(idx, ch.Id);
                        if (ReleaseNodeSnowToFlight(hi, releaseVol, lipOrigin, lipVel, isEdgeCollapse: true))
                        {
                            SlumpTransfers++;
                            EnqueueNextSlump(hi, ch.Id);
                            int behindEdge = hi + (hi - lo);
                            EnqueueNextSlump(behindEdge, ch.Id);
                        }
                    }
                    continue;
                }

                ref readonly SnowTopologyNode donor = ref Topology.Nodes[hi];
                float step = MathF.Abs(dy);
                float comp = CompactionAt(hi), bond = MathF.Max(comp, Crust[hi]);
                float yield = dx * SurfaceYieldSlope(comp, Crust[hi], baseRepose, snowWetness);
                bool nearGate = ch.HasGates && IsNearGate(in ch, hi);
                bool nearFreeEave = (ch.LeftEnd == SnowEndKind.FreeEave && hi - ch.NodeStart <= 8)
                    || (ch.RightEnd == SnowEndKind.FreeEave && ch.NodeStart + ch.NodeCount - 1 - hi <= 8);
                if (donor.IsIndoorReceiver)
                    yield = MathF.Min(yield, dx * MathF.Min(0.42f, baseRepose * 0.80f));
                else if (nearGate || nearFreeEave)
                    yield = MathF.Min(yield, dx * (baseRepose + bond * .40f));

                int behind = hi + (hi - lo);
                if (behind >= ch.NodeStart && behind < ch.NodeStart + ch.NodeCount)
                {
                    float crest = MathF.Max(yL, yR);
                    float freeFace = MathF.Min(step, crest - Topology.Nodes[behind].GroundY - Depth(behind));
                    // Round genuine sharp peaks/ridges (higher than both sides) without collapsing flat cut rims.
                    if (freeFace > 0f)
                    {
                        float release = SmoothStep(.13f * dx, .36f * dx, freeFace);
                        yield += release * (MathF.Min(yield, .265f * dx) - yield);
                    }
                }

                if (step < yield + .0006f) continue;
                float transferH = MathF.Min(HBack[hi] * .22f, (step - yield) * MaxSlumpTransferFraction * donor.NormalY);
                float volume = .5f * (transferH + MathF.Max(0f, transferH - HBack[hi] + HTread[hi])) * donor.ArcWidth;
                if (QueueTransfer(hi, lo, volume, nodeHardCap[lo] - EffectivePerpDepth(lo)) > 0f) SlumpTransfers++;
            }

            CommitTransfers(weather: false);
            (slumpQueue, nextSlumpQueue) = (nextSlumpQueue, slumpQueue);
            nextSlumpQueue.Clear();
        }
        processingSlump = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AccumulateSlump(int idx, float dv, double dm, double dsm, double packed = 0)
    {
        if (!transferTouched[idx])
        {
            transferTouched[idx] = true;
            slumpTouched[slumpTouchedCount++] = idx;
        }
        deltaVol[idx] += dv;
        deltaMass[idx] += dm;
        if (dm < 0)
        {
            outgoingMass[idx] -= dm;
            deltaPacked[idx] -= PackedShare(idx, -dm);
        }
        else deltaPacked[idx] += packed;
        deltaStainMass[idx] += dsm;
    }

    private float QueueTransfer(int from, int to, float requested, float roomDepth)
    {
        bool locked = LockedWall(to);
        if (LockedWall(from) && HBack[from] - HTread[from] > .0005f) return 0;
        float available = NodeVolume(from) + MathF.Min(0f, deltaVol[from]);
        float room = roomDepth * Topology.Nodes[to].ArcWidth - deltaVol[to];
        // An external peak can collapse into the remaining pore space
        // of a compacted wall without raising either face of the print.
        if (locked)
        {
            float poreMass = (float)(Volume(to, HBack[to], HTread[to]) * SnowMaterial.MaxDensity - Mass(to) - deltaMass[to]);
            room = MathF.Min(room, poreMass / MathF.Max(1, Density[from]));
        }
        float v = MathF.Min(requested, MathF.Min(available, room));
        if (v <= 1e-9f) return 0f;
        double m = Math.Min(Mass(from) - outgoingMass[from], MassShare(from, v)), s = m * Stain[from];
        if (m <= 0) return 0;
        v = MathF.Min(v, (float)(NodeVolume(from) * (m / Mass(from))));
        AccumulateSlump(from, -v, -m, -s);
        AccumulateSlump(to, locked ? 0 : v, m, s, locked ? m : PackedShare(from, m));
        return v;
    }

    private void CommitTransfers(bool weather)
    {
        for (int t = 0; t < slumpTouchedCount; t++)
        {
            int i = slumpTouched[t];
            transferTouched[i] = false;
            float dv = deltaVol[i];
            double dm = deltaMass[i], ds = deltaStainMass[i], dp = deltaPacked[i];
            deltaVol[i] = 0;
            deltaMass[i] = deltaStainMass[i] = outgoingMass[i] = deltaPacked[i] = 0;
            if (dv == 0 && dm == 0 && ds == 0 && dp == 0) continue;

            ref readonly SnowTopologyNode n = ref Topology.Nodes[i];
            double oldM = Mass(i), mass = oldM + dm;
#if SNOW_RD
            float oldBack = HBack[i], oldTread = HTread[i];
#endif
            // Saltating grains settle into the pores of a pressed tread. A loose
            // layer only starts above it once the bed reaches its packed density.
            // Keep the entire incoming mass, including grains that fill pores.
            if (weather && dv > 0 && dm > 0 && LockedWall(i))
            {
                double pore = Math.Max(0, NodeVolume(i) * SnowMaterial.PackedDensity - oldM);
                double caught = Math.Min(dm, pore);
                dv *= (float)(1 - caught / dm);
                dp += caught;
            }
            float h = dv / n.ArcWidth;
            float back, tread;
            if (h >= 0f)
            {
                float rawBack = HBack[i] + h;
                back = MathF.Min(nodeHardCap[i], rawBack);
                float overflow = rawBack - back;
                tread = Math.Clamp(HTread[i] + h + overflow, 0f, back);
            }
            else
            {
                float rawTread = HTread[i] + h;
                tread = MathF.Max(0f, rawTread);
                float underflow = tread - rawTread;
                back = Math.Clamp(HBack[i] + h - underflow, tread, nodeHardCap[i]);
            }
            Store(i, back, tread, mass, CompactedMass[i] + dp);
#if SNOW_RD
            SnowMutationTrace.Record(i, weather ? SnowMutationSource.Saltation : SnowMutationSource.Repose, oldBack, HBack[i], oldTread, HTread[i], dm);
#endif
            Stain[i] = mass > 0 ? Math.Clamp((float)((oldM * Stain[i] + ds) / mass), 0f, 1f) : 0;
            if (h > 0) MeltFilm[i] *= MathF.Exp(-120 * h);
            chainMaxHeight[n.ChainId] = MathF.Max(chainMaxHeight[n.ChainId], HBack[i]);
            MarkDirty(i, isContact: false, queueSlump: weather);
            if (!weather) for (int j = i - 1; j <= i + 1; j++) EnqueueNextSlump(j, n.ChainId);
        }
        slumpTouchedCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsNearGate(in SnowChain ch, int idx)
    {
        if (Topology.Nodes[idx].IsGate) return true;
        int lo = Math.Max(ch.NodeStart, idx - 6);
        int hi = Math.Min(ch.NodeStart + ch.NodeCount - 1, idx + 6);
        for (int k = lo; k <= hi; k++)
            if (Topology.Nodes[k].IsGate) return true;
        return false;
    }

    public void CheckRoofAvalanches(in WeatherState weather, float dt)
    {
        avalancheClock += dt;
        if (avalancheClock < 0.25f) return;
        avalancheClock = 0f;
        if (!Flights.CanAcceptSpill || steepRoofChains.Length == 0) return;

        float wetSlip = 1f - snowWetness * 0.28f;
        for (int sc = 0; sc < steepRoofChains.Length; sc++)
        {
            ref readonly SnowChain ch = ref Topology.Chains[steepRoofChains[sc]];
            int start = ch.NodeStart, count = ch.NodeCount;
            if (count < 4) continue;

            int runStart = -1;
            for (int k = 0; k <= count; k++)
            {
                bool unstable = false;
                if (k < count)
                {
                    int idx = start + k;
                    ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                    float h = HBack[idx];
                    if (MathF.Abs(nd.Slope) > 0.36f && h > 0.26f)
                    {
                        float rho = Density[idx];
                        float tau = rho * SnowMaterial.Gravity * h * MathF.Abs(nd.NormalX);
                        float basalCohesion = (48f + 190f * SnowMaterial.CompactionMetric(rho) + 150f * Crust[idx]) * wetSlip;
                        float basalFriction = rho * SnowMaterial.Gravity * h * nd.NormalY * (0.36f * wetSlip);
                        float windPush = MathF.Abs(weather.Wind.X) * nd.WindExposure * 3.5f;
                        unstable = (tau + windPush) > (basalCohesion + basalFriction);
                    }
                }

                if (unstable && runStart < 0) runStart = k;
                else if (!unstable && runStart >= 0)
                {
                    int runLen = k - runStart;
                    bool downLeft = Topology.Nodes[start + runStart + runLen / 2].Slope > 0f;
                    int toe = downLeft ? runStart : k - 1;
                    bool openToe = (downLeft ? ch.LeftEnd : ch.RightEnd) == SnowEndKind.FreeEave;
                    for (int j = toe; openToe && (uint)j < (uint)count; j += downLeft ? -1 : 1)
                        openToe = Topology.Nodes[start + j].Slope * (downLeft ? 1 : -1) > .18f && Supported(start + j);
                    if (runLen >= 5 && openToe && Flights.CanAcceptSpill)
                        DetachRoofSlab(in ch, runStart, runLen);
                    runStart = -1;
                }
            }
        }
    }

    private void DetachRoofSlab(in SnowChain ch, int localStart, int localLen)
    {
        SnowPayload slab = default;
        float sumSlope = 0f;
        int taken = 0;

        bool uphillIsRight = Topology.Nodes[ch.NodeStart + localStart + localLen / 2].Slope >= 0f;
        bool uphillAtFreeEave = uphillIsRight
            ? (localStart + localLen >= ch.NodeCount - 2 && ch.RightEnd == SnowEndKind.FreeEave)
            : (localStart <= 2 && ch.LeftEnd == SnowEndKind.FreeEave);

        float Cut(int j, float back)
        {
            float edgeTaper = 1.0f;
            int distUp = uphillIsRight ? (localLen - 1 - j) : j;
            int distDown = uphillIsRight ? j : (localLen - 1 - j);
            if (!uphillAtFreeEave && distUp < 3) edgeTaper *= distUp == 0 ? 0.55f : (distUp == 1 ? 0.80f : 0.94f);
            if (distDown < 2) edgeTaper *= distDown == 0 ? 0.72f : 0.90f;
            return MathF.Max(0f, back - .07f) * .80f * edgeTaper;
        }

        for (int j = 0; j < localLen; j++)
        {
            int idx = ch.NodeStart + localStart + j;
            float cut = Cut(j, HBack[idx]);
            if (cut < 0.015f) continue;
            ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
            float newBack = MathF.Max(0.055f, HBack[idx] - cut);
            float dVol = MathF.Max(0f, (EffectivePerpDepth(idx) - 0.5f * (newBack + MathF.Min(newBack, HTread[idx]))) * nd.ArcWidth);
            if (dVol <= 1e-6f) continue;
            slab.Add(new SnowPayload { Mass = MassShare(idx, dVol), Volume = dVol, Stain = Stain[idx] });
            sumSlope += nd.Slope;
            taken++;
        }

        if (taken == 0 || slab.Mass <= 0.1) return;
        float avgSlope = sumSlope / taken;
        float dirX = avgSlope >= 0f ? -1f : 1f;
        Vec2 down = Vec2.Normalize(new Vec2(dirX, -MathF.Abs(avgSlope)));

        int pieces = Math.Clamp((int)MathF.Ceiling((float)slab.Volume / 0.11f), localLen >= 10 ? 4 : 2, 12);
        Span<float> weights = stackalloc float[12];
        float wSum = 0f;
        uint seedBase = (uint)(ch.Id * 73856093 ^ localStart * 19349663 ^ taken * 83492791);
        for (int p = 0; p < pieces; p++)
        {
            float u = WeatherNoise.Unit(seedBase + (uint)(p * 2654435761u));
            weights[p] = 0.35f + 1.85f * u * u;
            wSum += weights[p];
        }

        double launched = 0;
        for (int p = 0; p < pieces && Flights.CanAcceptSpill; p++)
        {
            float uPos = WeatherNoise.Unit(seedBase + (uint)(p * 1597334677u + 17u));
            float uH = WeatherNoise.Unit(seedBase + (uint)(p * 3812015801u + 31u));
            float uSpd = WeatherNoise.Unit(seedBase + (uint)(p * 2246822519u + 53u));

            float frac = Math.Clamp((p + 0.18f + 0.64f * uPos) / pieces, 0.04f, 0.96f);
            int spawnLocal = Math.Clamp(localStart + (int)(frac * (localLen - 1)), 0, ch.NodeCount - 1);
            int sIdx = ch.NodeStart + spawnLocal;
            ref readonly SnowTopologyNode sNd = ref Topology.Nodes[sIdx];
            double share = weights[p] / MathF.Max(1e-5f, wSum);
            double pMass = slab.Mass * share, pVol = slab.Volume * share;

            Vec2 origin = new(sNd.X + dirX * (0.04f + 0.18f * uPos), sNd.GroundY + (HBack[sIdx] - Cut(spawnLocal - localStart, HBack[sIdx])) * sNd.InvNormalY + 0.03f + 0.11f * uH);
            float speed = 1.95f + 1.85f * uSpd + (1f - frac) * 0.45f;
            float spin = -dirX * (0.8f + 4.2f * uH) * (uPos > 0.25f ? 1f : -0.6f);
            float chunkWidth = Math.Clamp((localLen * SnowTopology.NodeSpacing) * (float)share * 1.15f, 0.09f, 0.34f);
            Vec2 launchVel = down * speed + new Vec2(dirX * (0.25f + 0.55f * uPos), 0.05f + 0.28f * uH);

            int subCount = Math.Max(1, (int)Math.Ceiling(pVol / 0.17));
            double subMass = pMass / subCount, subVol = pVol / subCount;
            float subWidth = Math.Clamp(chunkWidth / subCount, 0.09f, 0.34f);
            for (int s = 0; s < subCount && Flights.CanAcceptSpill; s++)
            {
                var subPiece = new SnowPayload { Mass = subMass, Volume = subVol, Stain = slab.Stain };
                Vec2 subOrigin = subCount == 1 ? origin : origin + new Vec2(dirX * (0.04f * s), 0.03f * s);
                Vec2 subVel = subCount == 1 ? launchVel : launchVel + new Vec2(dirX * (0.12f * s), 0.06f * s);
                if (Flights.LaunchSlab(subOrigin, subVel, spin, ref subPiece, subWidth)) launched += subVol;
            }
        }

        if (launched <= 0) return;
        double released = Math.Min(1.0, launched / slab.Volume);
        for (int j = 0; j < localLen; j++)
        {
            int i = ch.NodeStart + localStart + j;
            float cut = Cut(j, HBack[i]);
            if (cut < .015f) continue;
            float back = MathF.Max(.055f, HBack[i] - cut);
            float tread = Math.Min(back, HTread[i]);
            float dv = (EffectivePerpDepth(i) - .5f * (back + tread)) * Topology.Nodes[i].ArcWidth;
            if (dv <= 1e-6f) continue;
            Withdraw(i, HBack[i] + (back - HBack[i]) * (float)released,
                HTread[i] + (tread - HTread[i]) * (float)released, MassShare(i, dv) * released);
            Crust[i] *= 1f - .75f * (float)released;
            MarkDirty(i, isContact: true, queueSlump: true);
        }

        if (SnowTuning.EnableContactParticles)
        {
            for (int b = 0; b < 3; b++)
            {
                int bIdx = ch.NodeStart + Math.Clamp(localStart + (localLen * (b + 1)) / 4, 0, ch.NodeCount - 1);
                ref readonly SnowTopologyNode bNd = ref Topology.Nodes[bIdx];
                EmitDepression(new SnowDepressionEvent(
                    new Vec2(bNd.X, bNd.GroundY + HBack[bIdx] * bNd.InvNormalY + 0.05f),
                    new Vec2(bNd.NormalX, bNd.NormalY), 0.18f, down.X * 2.8f, 0.20f, 0.55f, slab.Stain, 1));
            }
        }
    }

    public void StepWeather(in WeatherState weather, float dt, IReadOnlyList<WeatherRect> rotorWakes = null)
    {
        using var localWeather = Journal?.Suppress();
        if (dt <= 0f || !float.IsFinite(dt) || Count == 0) return;
        StepReposeSlumping();

        float targetWet = Math.Clamp((weather.Temperature + 4f) / 6f, 0f, 1f) * (0.45f + 0.55f * Math.Clamp(weather.Humidity, 0f, 1f));
        snowWetness += (targetWet - snowWetness) * (1f - MathF.Exp(-dt * 0.08f));

        float fallRate = (Config?.SnowRate ?? 0.00012f) * Math.Clamp(weather.Snowfall, 0f, 1.5f);
        float windSpeed = MathF.Abs(weather.Wind.X);
        float drifting = Math.Clamp(weather.Drifting, 0f, 1.5f);
        bool hasWakes = rotorWakes is { Count: > 0 } && ExternalWind != null;
        float windThreshCfg = Config?.WindThreshold ?? 5f;
        float transportRateCfg = Config?.TransportRate ?? 3f;
        bool activeWeather = fallRate > 1e-6f || drifting > 0.02f || windSpeed >= windThreshCfg * 0.7f || hasWakes || weather.Temperature > -4f;
        if (!activeWeather)
        {
            if (saltationWasActive) { Array.Clear(Airborne); AirRevision++; saltationWasActive = false; }
            return;
        }
        saltationWasActive = true;
        weatherClock += dt;

        int budget = Math.Min(Count, Math.Max(WeatherSliceMinNodes, (int)MathF.Ceiling(Count * dt * 2.25f)));
        int processed = 0, chainCount = Topology.Chains.Length, chainsChecked = 0;
        int windDir = weather.Wind.X >= 0f ? 1 : -1;
        float coldSinter = Math.Clamp((-weather.Temperature - 15f) / 45f, 0.15f, 1.0f);
        float refreezeCrust = weather.Temperature < -6f && snowWetness > 0.05f ? snowWetness * 0.014f : 0f;
        bool anyAirChanged = false, anyFrontMaskHealed = false;

        while (processed < budget && chainsChecked < chainCount)
        {
            int c = weatherCursor;
            ref readonly SnowChain ch = ref Topology.Chains[c];
            int first = weatherNodeOffset;
            // Process chains up to one atlas chunk (81.9m) atomically so rotor-wash / wind saltation flux
            // is never dumped at an arbitrary mid-chain slice boundary (which creates periodic Nyquist teeth).
            if (first == 0 && ch.NodeCount <= SnowTopology.MaxNodesPerAtlasChunk && processed > 0 && processed + ch.NodeCount > budget)
                break;
            int slice = ch.NodeCount <= SnowTopology.MaxNodesPerAtlasChunk
                ? ch.NodeCount - first
                : Math.Min(ch.NodeCount - first, budget - processed);
            weatherNodeOffset += slice;
            if (weatherNodeOffset == ch.NodeCount)
            {
                weatherCursor = (weatherCursor + 1) % chainCount;
                weatherNodeOffset = 0;
                chainsChecked++;
            }
            if (slice == 0) continue;

            int kStart = windDir > 0 ? first : first + slice - 1;
            int kEnd = windDir > 0 ? first + slice : first - 1;
            slumpTouchedCount = 0;
            bool chainDirty = false;
            bool needReverseTransport = false;
            float fluxVol = 0f; double fluxMass = 0f, fluxStain = 0f;

            void FlushFluxAtGapOrEnd(int endIdx, int dir, bool atOpenGap, bool atFreeEave, float windVelX, ref float fVol, ref double fMass, ref double fStain)
            {
                if (fVol <= 0 || fMass <= 0) { fVol = 0; fMass = fStain = 0; return; }
                if (atOpenGap || atFreeEave)
                {
                    if (Flights.CanAcceptDrift && endIdx >= 0)
                    {
                        ref readonly SnowTopologyNode e = ref Topology.Nodes[endIdx];
                        var packet = new SnowPayload { Volume = fVol, Mass = fMass, Stain = fMass > 1e-6f ? (float)(fStain / fMass) : 0f };
                        float vx = MathF.Abs(windVelX) > 0.1f ? windVelX * 0.34f : dir * 3.0f;
                        Flights.Launch(new(e.X + MathF.CopySign(.06f, vx), e.GroundY + Depth(endIdx) + .02f), new(vx, 0.38f + 0.16f * drifting), ref packet, .16f);
                        if (packet.Mass > 1e-7) Flights.RecordExport(packet.Mass);
                    }
                    else
                    {
                        Flights.RecordExport(fMass);
                    }
                    fVol = 0; fMass = fStain = 0;
                    return;
                }

                // Non-eave boundary (wall or mega-chain slice end): spread deposit smoothly over a windward apron
                // instead of dumping the whole accumulated flux into a single node spike, exporting only true overflow.
                if (endIdx >= 0 && Supported(endIdx))
                {
                    ref readonly SnowChain chRef = ref Topology.Chains[Topology.Nodes[endIdx].ChainId];
                    int localEnd = Topology.Nodes[endIdx].LocalIndex;
                    const int ApronNodes = 10;
                    int backStep = -dir;
                    int kMin = first, kMax = first + slice - 1;
                    int apronCount = 0;
                    for (int step = 0; step < ApronNodes; step++)
                    {
                        int kApron = localEnd + backStep * step;
                        if (kApron < kMin || kApron > kMax || kApron < 0 || kApron >= chRef.NodeCount) break;
                        if (!Supported(chRef.NodeStart + kApron)) break;
                        apronCount++;
                    }
                    if (apronCount > 0)
                    {
                        float wSum = apronCount * (apronCount + 1) * 0.5f;
                        float origVol = fVol; double origMass = fMass, origStain = fStain;
                        float usedVol = 0f; double usedMass = 0f, usedStain = 0f;
                        for (int step = 0; step < apronCount; step++)
                        {
                            int nIdx = chRef.NodeStart + localEnd + backStep * step;
                            float wantV = origVol * ((apronCount - step) / wSum);
                            float maxApronRise = 0.0012f * Topology.Nodes[nIdx].NormalY;
                            float roomV = MathF.Max(0f, MathF.Min(nodeHardCap[nIdx] - EffectivePerpDepth(nIdx), maxApronRise) * Topology.Nodes[nIdx].ArcWidth - deltaVol[nIdx]);
                            float putV = MathF.Min(wantV, roomV);
                            if (putV <= 0) continue;
                            float share = Math.Clamp(putV / origVol, 0f, 1f);
                            double putM = Math.Min(origMass - usedMass, origMass * share), putS = origStain * share;
                            AccumulateSlump(nIdx, putV, putM, putS);
                            usedVol += putV; usedMass += putM; usedStain += putS;
                        }
                        fVol = MathF.Max(0f, origVol - usedVol);
                        fMass = Math.Max(0, origMass - usedMass);
                        fStain = Math.Max(0, origStain - usedStain);
                    }
                }
                if (fMass > 1e-7f) Flights.RecordExport(fMass);
                fVol = 0; fMass = fStain = 0;
            }

            int lastSupportedPrimary = -1;
            for (int k = kStart; k != kEnd; k += windDir)
            {
                int idx = ch.NodeStart + k;
                float elapsed = (float)(weatherClock - weatherVisitedAt[idx]);
                weatherVisitedAt[idx] = weatherClock;
                // This cursor also affects the subsequent accumulated precipitation.
                // The hybrid audit tracks it even below the visible fill threshold.
                if (Journal != null && (k == kStart || (idx & 31) == (windDir > 0 ? 0 : 31)))
                    Journal.MarkWeather(idx);
                // Whole-chain scheduling can make a visit longer than half a second.
                // Integrate all of the elapsed weather time, independent of atlas boundaries.
                elapsed = MathF.Min(elapsed > 0f ? elapsed : dt, 3f);
                if (!Supported(idx))
                {
                    FlushFluxAtGapOrEnd(lastSupportedPrimary, windDir, atOpenGap: true, atFreeEave: false, weather.Wind.X, ref fluxVol, ref fluxMass, ref fluxStain);
                    continue;
                }
                lastSupportedPrimary = idx;

                ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                float sky = nd.SkyExposure, windExp = nd.WindExposure, shelter = nodeShelter[idx];
                float exp = MathF.Max(sky, windExp * 0.65f);

                Vec2 localWind = weather.Wind * windExp;
                bool inRotorWake = false;                Vec2 rotorWind = default;
                if (hasWakes)
                {
                    float surfY = nd.GroundY + HBack[idx] * nd.InvNormalY;
                    for (int w = 0; w < rotorWakes.Count; w++)
                    {
                        if (!rotorWakes[w].Contains(nd.X, surfY)) continue;
                        Vec2 ext = ExternalWind(new Vec2(nd.X, surfY + 0.08f));
                        localWind += ext;
                        rotorWind = ext;
                        inRotorWake = ext.LengthSquared() > 0.01f;
                        break;
                    }
                }
                float localWindMag = localWind.Length();

                if (!nd.SkyBlocked && !nd.IsIndoorReceiver && fallRate > 1e-6f && sky > 0.03f)
                    chainDirty |= ApplySnowfall(idx, c, in nd, fallRate, sky, elapsed);

                float cavity = HBack[idx] - HTread[idx];
                if (!nd.SkyBlocked && !nd.IsIndoorReceiver &&
                    cavity > .002f && drifting > .04f && fallRate > 0 && sky > .04f && localWindMag > windThreshCfg)
                    chainDirty |= CaptureWindblownSnow(idx, in nd, cavity, fallRate, drifting, sky, localWindMag, elapsed);
                else if (cavity <= 0.002f && pendingRefill[idx] > 0f)
                    pendingRefill[idx] = 0f;

                if (MeltFilm[idx] > 0.004f && weather.Temperature < -1.5f)
                    chainDirty |= StepThermodynamics(idx, weather.Temperature, elapsed);

                if (vehicleFrontCut[idx] > 0f && (drifting > 0.04f || fallRate > 1e-6f) && exp > 0.04f)
                {
                    if (HealVehicleMask(idx, in nd, fallRate, drifting, exp, elapsed))
                        anyFrontMaskHealed = chainDirty = true;
                }

                float critWind = SnowMaterial.WindThreshold(windThreshCfg, Density[idx]) * (1f + 0.45f * Crust[idx]) * (1f + snowWetness * 0.65f);
                float excess = Math.Clamp((localWindMag - critWind) / MathF.Max(1f, critWind), 0f, 4f);
                float nextAir = HBack[idx] > MinRenderDepth ? Math.Clamp(excess * 0.38f + (inRotorWake ? 0.35f : 0f), 0f, 1f) : 0f;
                if (MathF.Abs(nextAir - Airborne[idx]) > 0.03f) { Airborne[idx] = nextAir; anyAirChanged = true; }

                if (localWind.X * windDir < -0.1f)
                {
                    needReverseTransport = true;
                }
                else if (excess > 0f && HBack[idx] > (inRotorWake ? .0005f : .04f) && (shelter < .45f || inRotorWake) && localWind.X * windDir > .1f)
                {
                    int nextK = k + windDir;
                    bool downstreamFull = nextK >= first && nextK < first + slice
                        && Supported(ch.NodeStart + nextK)
                        && (nodeHardCap[ch.NodeStart + nextK] - EffectivePerpDepth(ch.NodeStart + nextK)) <= 0.002f;
                    if (!downstreamFull)
                    {
                        // Wind-packed polar firn (Density >= 180 kg/m3) retains a dense sub-base under rotor wash so boots stay immersed in Pass 1 snow, while fresh loose powder (125 kg/m3) scours clean to the deck.
                        float firnBase = SmoothStep(145f, 185f, Density[idx]) * MathF.Min(0.35f, nodeNaturalCap[idx] * 0.62f);
                        float scourLimit = inRotorWake ? firnBase : MathF.Max(0.24f, nodeNaturalCap[idx] * 0.72f);
                        float avail = MathF.Max(0f, HBack[idx] - scourLimit);
                        float erodeH = MathF.Min(avail, transportRateCfg * 0.00028f * (0.35f + 0.65f * drifting) * excess * excess * elapsed);
                        if (inRotorWake)
                        {
                            float mobility = 1f - SmoothStep(.35f, .80f, MathF.Max(Crust[idx], CompactionAt(idx)));
                            float dose = MathF.Max(erodeH, .012f * excess * elapsed)*mobility;
                            erodeH = avail*(1f-MathF.Exp(-dose/MathF.Max(.065f,avail)));
                        }
                        else erodeH = MathF.Min(erodeH, 0.012f);

                        if (erodeH > 1e-6f)
                        {
                            float v = MathF.Min(.5f * (erodeH + MathF.Max(0f, erodeH - HBack[idx] + HTread[idx])) * nd.ArcWidth, NodeVolume(idx) + MathF.Min(0f, deltaVol[idx]));
                            if (v > 1e-9f)
                            {
                                double m = Math.Max(0, Math.Min(Mass(idx) - outgoingMass[idx], MassShare(idx, v))), s = m * Stain[idx];
                                v = m > 0 ? (float)(NodeVolume(idx) * (m / Mass(idx))) : 0;
                                AccumulateSlump(idx, -v, -m, -s);
                                float suspFrac = !inRotorWake && drifting > 0.35f && excess > 0.75f
                                    ? Math.Clamp(0.10f * (excess - 0.75f) * (1f - shelter), 0f, 0.16f)
                                    : 0f;
                                double suspM = m * suspFrac;
                                if (suspM > 0.0) Flights.RecordExport(suspM);
                                float keep = 1f - suspFrac;
                                fluxVol += v * keep;
                                fluxMass += m - suspM;
                                fluxStain += s * keep;
                                TotalErodedMass += m;
                                if (inRotorWake) RecordRotorLift(in nd, idx, rotorWind, (float)m, critWind, localWindMag, weather.Wind);
                            }
                        }
                    }
                }

                if (fluxVol > 1e-8f)
                {
                    float trapFactor = Math.Clamp(shelter * 0.72f + (excess <= 0f ? 0.35f : 0.06f), 0.04f, 0.92f);
                    float cap = MathF.Max(0f, nodeHardCap[idx] - EffectivePerpDepth(idx));
                    float maxRise = (cavity > 0.001f ? 0.00095f : 0.00190f) * nd.NormalY;
                    float availRoom = MathF.Max(0f, MathF.Min(cap, maxRise) * nd.ArcWidth - deltaVol[idx]);
                    float takeV = MathF.Min(fluxVol * trapFactor, availRoom);
                    if (takeV > 1e-9f)
                    {
                        float share = Math.Clamp(takeV / fluxVol, 0f, 1f);
                        double takeM = fluxMass * share, takeS = fluxStain * share;
                        AccumulateSlump(idx, takeV, takeM, takeS);
                        fluxVol -= takeV; fluxMass -= takeM; fluxStain -= takeS;
                    }
                }

                if (HBack[idx] > 0.04f)
                {
                    if (fallRate < 0.00004f && ((localWindMag > 3.5f && localWindMag < 20f) || refreezeCrust > 0f))
                    {
                        float targetCrust = Math.Clamp(0.28f + 0.36f * coldSinter * windExp + (refreezeCrust > 0f ? 0.25f : 0f), 0.15f, 0.78f);
                        if (Crust[idx] < targetCrust)
                        {
                            Crust[idx] = MathF.Min(targetCrust, Crust[idx] + (0.0018f * coldSinter + refreezeCrust) * elapsed);
                            TouchNode(idx);
                        }
                    }
                    else if (snowWetness > 0.25f && Crust[idx] > 0.08f)
                    {
                        Crust[idx] = MathF.Max(0.05f, Crust[idx] - snowWetness * 0.008f * elapsed);
                        TouchNode(idx);
                    }

                    if (HBack[idx] > 0.18f && Density[idx] < 260f && (fallRate > 1e-6f || drifting > 0.10f))
                    {
                        float overburden = Density[idx] * SnowMaterial.Gravity * HBack[idx];
                        float settle = MathF.Min(0.00018f * elapsed, overburden * 1.2e-8f * elapsed);
                        if (settle > 1e-6f)
                        {
                            // Settle both faces by the same thickness. Never carve a
                            // new cavity on a level bed or lift a trench off the floor.
                            float drop = MathF.Min(HTread[idx], settle);
                            float back = HBack[idx] - drop;
                            float tread = HTread[idx] - drop;
                            if (Volume(idx, back, tread) * 280 >= Mass(idx) && outgoingMass[idx] == 0)
                                Store(idx, back, tread, Mass(idx), CompactedMass[idx], press: true);
                            MarkDirty(idx, false, false);
                        }
                    }
                }
            }

            bool primaryRight = windDir > 0;
            bool primaryAtEave = (primaryRight ? weatherNodeOffset == 0 : first == 0) && (primaryRight ? ch.RightEnd : ch.LeftEnd) == SnowEndKind.FreeEave;
            FlushFluxAtGapOrEnd(primaryAtEave ? ch.NodeStart + (primaryRight ? ch.NodeCount - 1 : 0) : lastSupportedPrimary,
                windDir, atOpenGap: false, atFreeEave: primaryAtEave, weather.Wind.X, ref fluxVol, ref fluxMass, ref fluxStain);

            if (needReverseTransport)
            {
                int revDir = -windDir;
                int rkStart = revDir > 0 ? first : first + slice - 1;
                int rkEnd = revDir > 0 ? first + slice : first - 1;
                float rVol = 0f; double rMass = 0f, rStain = 0f;
                int lastSupportedRev = -1;
                float revElapsed = MathF.Min(dt, 3.0f);
                for (int k = rkStart; k != rkEnd; k += revDir)
                {
                    int idx = ch.NodeStart + k;
                    if (!Supported(idx))
                    {
                        FlushFluxAtGapOrEnd(lastSupportedRev, revDir, atOpenGap: true, atFreeEave: false, revDir * 6f, ref rVol, ref rMass, ref rStain);
                        continue;
                    }
                    lastSupportedRev = idx;

                    ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
                    float windExp = nd.WindExposure, shelter = nodeShelter[idx];
                    Vec2 localWind = weather.Wind * windExp;
                    bool inRotorWake = false;                    Vec2 rotorWind = default;
                    if (hasWakes)
                    {
                        float surfY = nd.GroundY + HBack[idx] * nd.InvNormalY;
                        for (int w = 0; w < rotorWakes.Count; w++)
                        {
                            if (!rotorWakes[w].Contains(nd.X, surfY)) continue;
                            Vec2 ext = ExternalWind(new Vec2(nd.X, surfY + 0.08f));
                            localWind += ext;
                            rotorWind = ext;
                            inRotorWake = ext.LengthSquared() > 0.01f;
                            break;
                        }
                    }
                    float localWindMag = localWind.Length();
                    float critWind = SnowMaterial.WindThreshold(windThreshCfg, Density[idx]) * (1f + 0.45f * Crust[idx]) * (1f + snowWetness * 0.65f);
                    float excess = Math.Clamp((localWindMag - critWind) / MathF.Max(1f, critWind), 0f, 4f);
                    float cavity = HBack[idx] - HTread[idx];

                    if (excess > 0f && HBack[idx] > (inRotorWake ? .0005f : .04f) && (shelter < .45f || inRotorWake) && localWind.X * revDir > .1f)
                    {
                        int nextK = k + revDir;
                        bool downstreamFull = nextK >= first && nextK < first + slice
                            && Supported(ch.NodeStart + nextK)
                            && (nodeHardCap[ch.NodeStart + nextK] - EffectivePerpDepth(ch.NodeStart + nextK)) <= 0.002f;
                        if (!downstreamFull)
                        {
                            // Wind-packed polar firn (Density >= 180 kg/m3) retains a dense sub-base under rotor wash so boots stay immersed in Pass 1 snow, while fresh loose powder (125 kg/m3) scours clean to the deck.
                            float firnBase = SmoothStep(145f, 185f, Density[idx]) * MathF.Min(0.35f, nodeNaturalCap[idx] * 0.62f);
                            float scourLimit = inRotorWake ? firnBase : MathF.Max(0.24f, nodeNaturalCap[idx] * 0.72f);
                            float avail = MathF.Max(0f, HBack[idx] - scourLimit);
                            float erodeH = MathF.Min(avail, transportRateCfg * 0.00028f * (0.35f + 0.65f * drifting) * excess * excess * revElapsed);
                            if (inRotorWake)
                            {
                                float mobility = 1f - SmoothStep(.35f, .80f, MathF.Max(Crust[idx], CompactionAt(idx)));
                                erodeH = MathF.Min(avail, MathF.Max(erodeH, .012f * excess * revElapsed) * mobility);
                            }
                            else erodeH = MathF.Min(erodeH, 0.012f);

                            if (erodeH > 1e-6f)
                            {
                                float v = MathF.Min(.5f * (erodeH + MathF.Max(0f, erodeH - HBack[idx] + HTread[idx])) * nd.ArcWidth, NodeVolume(idx) + MathF.Min(0f, deltaVol[idx]));
                                if (v > 1e-9f)
                                {
                                    double m = Math.Max(0, Math.Min(Mass(idx) - outgoingMass[idx], MassShare(idx, v))), s = m * Stain[idx];
                                v = m > 0 ? (float)(NodeVolume(idx) * (m / Mass(idx))) : 0;
                                    AccumulateSlump(idx, -v, -m, -s);
                                    float suspFrac = !inRotorWake && drifting > 0.35f && excess > 0.75f
                                        ? Math.Clamp(0.10f * (excess - 0.75f) * (1f - shelter), 0f, 0.16f)
                                        : 0f;
                                    double suspM = m * suspFrac;
                                    if (suspM > 0.0) Flights.RecordExport(suspM);
                                    float keep = 1f - suspFrac;
                                    rVol += v * keep; rMass += m - suspM; rStain += s * keep;
                                    TotalErodedMass += m;
                                    if (inRotorWake) RecordRotorLift(in nd, idx, rotorWind, (float)m, critWind, localWindMag, weather.Wind);
                                }
                            }
                        }
                    }

                    if (rVol > 1e-8f)
                    {
                        float trapFactor = Math.Clamp(shelter * 0.72f + (excess <= 0f ? 0.35f : 0.06f), 0.04f, 0.92f);
                        float cap = MathF.Max(0f, nodeHardCap[idx] - EffectivePerpDepth(idx));
                        float maxRise = (cavity > 0.001f ? 0.00095f : 0.00190f) * nd.NormalY;
                        float availRoom = MathF.Max(0f, MathF.Min(cap, maxRise) * nd.ArcWidth - deltaVol[idx]);
                        float takeV = MathF.Min(rVol * trapFactor, availRoom);
                        if (takeV > 1e-9f)
                        {
                            float share = Math.Clamp(takeV / rVol, 0f, 1f);
                            double takeM = rMass * share, takeS = rStain * share;
                            AccumulateSlump(idx, takeV, takeM, takeS);
                            rVol -= takeV; rMass -= takeM; rStain -= takeS;
                        }
                    }
                }

                bool revRight = revDir > 0;
                bool revAtEave = (revRight ? weatherNodeOffset == 0 : first == 0) && (revRight ? ch.RightEnd : ch.LeftEnd) == SnowEndKind.FreeEave;
                FlushFluxAtGapOrEnd(revAtEave ? ch.NodeStart + (revRight ? ch.NodeCount - 1 : 0) : lastSupportedRev,
                    revDir, atOpenGap: false, atFreeEave: revAtEave, revDir * 6f, ref rVol, ref rMass, ref rStain);
            }

            CommitTransfers(weather: true);
            if (chainDirty) Revision++;
            processed += slice;
        }

        if (slumpQueue.Count > 0) StepReposeSlumping();
        if (anyFrontMaskHealed && gateChains.Length > 0) RefreshGateFrontMasks();
        if (anyAirChanged) AirRevision++;
    }

    private bool ApplySnowfall(int idx, int chainId, in SnowTopologyNode nd, float fallRate, float sky, float elapsed)
    {
        float room = MathF.Max(0f, nodeHardCap[idx] - HBack[idx]);
        pendingSnowfall[idx] = MathF.Min(room, pendingSnowfall[idx] + fallRate * sky * nd.NormalY * elapsed);
        if (pendingSnowfall[idx] < 0.00055f) return false;

        float maxStepAdd = MathF.Max(0.0008f, fallRate * sky * nd.NormalY * elapsed * 1.15f);
        float addH = MathF.Min(pendingSnowfall[idx], maxStepAdd);
        pendingSnowfall[idx] = MathF.Max(0f, pendingSnowfall[idx] - addH);
        float back = MathF.Min(nodeHardCap[idx], HBack[idx] + addH);
#if SNOW_RD
        float oldBack = HBack[idx], oldTread = HTread[idx];
#endif
        double addMass = Snowfall(idx, back, MathF.Min(back, HTread[idx] + addH), SnowMaterial.FreshDensity + snowWetness * 55f);
#if SNOW_RD
        SnowMutationTrace.Record(idx, SnowMutationSource.Snowfall, oldBack, HBack[idx], oldTread, HTread[idx], addMass);
#endif
        float activeDepth = MathF.Max(0.12f, MathF.Min(HBack[idx], SnowTuning.ActiveLayerDepth));
        ActiveCompaction[idx] *= activeDepth / (activeDepth + addH);
        Crust[idx] *= activeDepth / (activeDepth + addH * 1.5f);
        if (Stain[idx] > 0f)
        {
            Stain[idx] *= MathF.Exp(-addH * 6.5f);
            if (Stain[idx] < 0.002f) Stain[idx] = 0f;
        }
        TotalSnowfallMass += addMass;
        if (HBack[idx] > chainMaxHeight[chainId]) chainMaxHeight[chainId] = HBack[idx];
        TouchNode(idx);
        NodeChanged?.Invoke(idx, false);
        return true;
    }

    private bool CaptureWindblownSnow(int idx, in SnowTopologyNode nd, float cavity, float fallRate,
        float drifting, float exposure, float wind, float elapsed)
    {
        // Horizontal flux of windblown snow intercepted by a recessed cavity (eddy trapping).
        // Bounded by aerodynamic capture efficiency and drifting flux (~<= 2.85x snowfall in blizzard).
        float fallSpeed = MathF.Max(0.1f, Config?.SnowFallSpeed ?? 0.8f);
        float windThresh = MathF.Max(1f, Config?.WindThreshold ?? 5f);
        float excessWind = MathF.Max(0f, wind - windThresh);
        float driftFactor = Math.Clamp(drifting, 0f, 1.5f);
        float captureEff = 0.16f * (excessWind / (excessWind + windThresh * 0.40f));
        float horizCapture = (fallRate / fallSpeed) * wind * driftFactor * captureEff;
        float maxDriftCapture = fallRate * 2.85f * MathF.Min(1f, driftFactor);
        float refillRate = MathF.Min(horizCapture, maxDriftCapture) * exposure * nd.NormalY * elapsed;

        pendingRefill[idx] = MathF.Min(cavity, pendingRefill[idx] + refillRate);
        if (pendingRefill[idx] < 0.00055f && !(cavity <= 0.004f && pendingRefill[idx] >= cavity - 0.0001f)) return false;

        float maxStepFill = MathF.Max(0.0008f, refillRate * 1.15f);
        float fill = MathF.Min(cavity, MathF.Min(pendingRefill[idx], maxStepFill));
        pendingRefill[idx] = MathF.Max(0f, pendingRefill[idx] - fill);
        if (fill <= 0.0002f) return false;

#if SNOW_RD
        float oldBack = HBack[idx], oldTread = HTread[idx];
#endif
        double addMass = Snowfall(idx, HBack[idx], MathF.Min(HBack[idx], HTread[idx] + fill), SnowMaterial.FreshDensity);
#if SNOW_RD
        SnowMutationTrace.Record(idx, SnowMutationSource.WindRefill, oldBack, HBack[idx], oldTread, HTread[idx], addMass);
#endif
        float activeDepth = MathF.Max(0.12f, MathF.Min(HBack[idx], SnowTuning.ActiveLayerDepth));
        ActiveCompaction[idx] *= activeDepth / (activeDepth + fill);
        if (Stain[idx] > 0f)
        {
            Stain[idx] *= MathF.Exp(-fill * 5.5f);
            if (Stain[idx] < 0.002f) Stain[idx] = 0f;
        }
        TotalSnowfallMass += addMass;
        TouchNode(idx);
        NodeChanged?.Invoke(idx, false);
        return true;
    }

    private bool HealVehicleMask(int idx, in SnowTopologyNode nd, float fallRate, float drifting, float exp, float elapsed)
    {
        float maskHeal = MathF.Min(0.06f, (fallRate * 32f + drifting * 0.018f) * exp * nd.NormalY * elapsed);
        float nextCut = vehicleFrontCut[idx] - maskHeal;
        if (nextCut < 0.005f) nextCut = 0f;
        if (nextCut == vehicleFrontCut[idx]) return false;

        vehicleFrontCut[idx] = nextCut;
        float targetMask = MathF.Min(baseFrontMask[idx], 1f - nextCut);
        if (targetMask <= FrontMask[idx] + 0.008f && !(nextCut == 0f && targetMask > FrontMask[idx] + 0.001f)) return false;

        FrontMask[idx] = targetMask;
        TouchNode(idx);
        NodeChanged?.Invoke(idx, false);
        return true;
    }

    public void StepGravity(in WeatherState weather, float dt)
    {
        using var localGravity = Journal?.Suppress();
        if (dt <= 0f || !float.IsFinite(dt)) return;
        gravityClock += dt;
        DropUnsupportedGateSnow(dt);
        StepReposeSlumping();
        CheckRoofAvalanches(in weather, dt);
        Flights.Step(this, in weather, dt);
    }

    public void StepClientPredictionDecay(float dt)
    {
        if (dt <= 0f || activePredNodes.Count == 0) return;
        // Hold unconfirmed predictions across MP RTT + 12-tick journal span, then smoothly decay
        // any unconfirmed phantom to 0 and cleanly remove predActive / activePredNodes entries.
        float decay = MathF.Exp(-dt * 2.5f);
        float confirmedDecay = MathF.Exp(-dt * 14f);
        for (int i = activePredNodes.Count - 1; i >= 0; i--)
        {
            int idx = activePredNodes[i];
            if (!predActive[idx])
            {
                activePredNodes[i] = activePredNodes[^1];
                activePredNodes.RemoveAt(activePredNodes.Count - 1);
                continue;
            }
            predictionHold[idx] -= dt;
            if (predictionHold[idx] > 0f) continue;
            // Do not fade while the first journal span covering this stamp
            // is still in flight. Bound the extension on a disconnected link.
            if (lastConfirmedTick != 0 && unchecked((int)(lastConfirmedTick - predTick[idx])) < SnowJournal.Interval &&
                predictionHold[idx] > -(MaxPredictionHoldTicks * SnowJournal.Dt - DefaultPredictionHold)) continue;
#if SNOW_RD
            float oldVisB = VisualBack(idx), oldVisT = VisualTread(idx);
#endif
            float db = PredDeltaBack[idx] * (PredDeltaBack[idx] > 0f ? confirmedDecay : decay);
            float dtread = PredDeltaTread[idx] * (PredDeltaTread[idx] > 0f ? confirmedDecay : decay);
            if (MathF.Abs(db) < 0.001f) db = 0f;
            if (MathF.Abs(dtread) < 0.001f) dtread = 0f;
            PredDeltaBack[idx] = db;
            PredDeltaTread[idx] = dtread;
#if SNOW_RD
            float newVisB = VisualBack(idx), newVisT = VisualTread(idx);
            if (newVisB != oldVisB || newVisT != oldVisT)
                SnowMutationTrace.Record(idx, SnowMutationSource.PredDecay, oldVisB, newVisB, oldVisT, newVisT, 0.0);
#endif
            TouchNode(idx);
            if (db == 0f && dtread == 0f)
            {
                predActive[idx] = false;
                predTick[idx] = 0;
                activePredNodes[i] = activePredNodes[^1];
                activePredNodes.RemoveAt(activePredNodes.Count - 1);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ReadWireNode6(int idx, out ushort hBackQ, out ushort hTreadQ, out byte compactionQ, out byte stainQ)
    {
        float hb = float.IsFinite(HBack[idx]) ? Math.Clamp(HBack[idx], 0f, MaxWireDepth) : 0f;
        float ht = float.IsFinite(HTread[idx]) ? Math.Clamp(HTread[idx], 0f, hb) : 0f;
        hBackQ = (ushort)Math.Clamp((int)MathF.Round(hb * InvMaxWireDepth * 65535f), 0, 65535);
        hTreadQ = (ushort)Math.Clamp((int)MathF.Round(ht * InvMaxWireDepth * 65535f), 0, (int)hBackQ);
        compactionQ = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(ActiveCompaction[idx], 0f, 1f) * 255f), 0, 255);
        stainQ = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(Stain[idx], 0f, 1f) * 255f), 0, 255);
    }

    public float ApplyAuthoritativeNode6(
        int idx, ushort hBackQ, ushort hTreadQ, byte compactionQ, byte stainQ,
        bool emitRemoteVfx = false, double mass = -1, byte packed = 0, byte crust = 0, byte film = 0)
    {
        if ((uint)idx >= (uint)Count) return 0f;
        float nb = hBackQ * (MaxWireDepth / 65535f);
        float nt = MathF.Min(nb, hTreadQ * (MaxWireDepth / 65535f));
        float wireActive = compactionQ * (1f / 255f);
        float ns = stainQ * (1f / 255f);
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
        float derivedCrust = nb > 0.04f && (nb - nt) < 0.015f
            ? Math.Clamp(0.12f + 0.28f * nd.WindExposure, 0.04f, 0.45f)
            : 0.06f;

        float prevTread = HTread[idx], prevCrust = Crust[idx];
        RebasePrediction(idx, nb, nt, out float prevVisTread);
        if (mass >= 0)
        {
            Store(idx, nb, nt, mass, mass * (packed / 255.0));
            MeltFilm[idx] = film / 255f;
            Crust[idx] = crust / 255f;
        }
        else
        {
            // Older peers have no mass channel. Only their six-byte samples
            // require an approximate initial density.
            SeedColumn(idx, nb, nt, SnowMaterial.FreshDensity + wireActive * (SnowMaterial.PackedDensity - SnowMaterial.FreshDensity));
            Crust[idx] = derivedCrust;
        }
        ActiveCompaction[idx] = wireActive;
        Stain[idx] = ns;

        if (vehicleFrontCut[idx] > 0f && (nt > prevTread + 0.0003f || nb - nt < 0.008f))
        {
            float nextCut = vehicleFrontCut[idx] - (nt > prevTread + 0.0003f ? MathF.Min(0.12f, (nt - prevTread) * 16f) : 0.06f);
            vehicleFrontCut[idx] = nextCut < 0.005f ? 0f : nextCut;
            float targetMask = MathF.Min(baseFrontMask[idx], 1f - vehicleFrontCut[idx]);
            if (targetMask > FrontMask[idx] + 0.002f)
            {
                FrontMask[idx] = targetMask;
                if (Topology.Chains[nd.ChainId].HasGates)
                {
                    float gateFade = MathF.Max(0.05f, SnowTuning.GateFadeRadius);
                    RefreshGateChainFrontMask(nd.ChainId, gateFade, (int)MathF.Ceiling(gateFade / SnowTopology.NodeSpacing) + 1);
                }
            }
        }

        if (nb > chainMaxHeight[nd.ChainId]) chainMaxHeight[nd.ChainId] = nb;
        TouchNode(idx);
        Revision++;

        float drop = prevVisTread - nt;
        if (emitRemoteVfx && SnowTuning.EnableContactParticles && drop >= 0.015f)
            EmitRemoteDepression(idx, drop, MathF.Max(0f, prevCrust - derivedCrust));
        return drop > 0f ? drop : 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ReadWireNode(int idx, out ushort hBackQ, out ushort hTreadQ, out byte densityQ, out byte crustQ, out byte stainQ)
    {
        float hb = float.IsFinite(HBack[idx]) ? Math.Clamp(HBack[idx], 0f, MaxWireDepth) : 0f;
        float ht = float.IsFinite(HTread[idx]) ? Math.Clamp(HTread[idx], 0f, hb) : 0f;
        hBackQ = (ushort)Math.Clamp((int)MathF.Round(hb * InvMaxWireDepth * 65535f), 0, 65535);
        hTreadQ = (ushort)Math.Clamp((int)MathF.Round(ht * InvMaxWireDepth * 65535f), 0, (int)hBackQ);
        float dNorm = (Math.Clamp(Density[idx], SnowMaterial.MinDensity, SnowMaterial.MaxDensity) - SnowMaterial.MinDensity)
            / (SnowMaterial.MaxDensity - SnowMaterial.MinDensity);
        densityQ = (byte)Math.Clamp((int)MathF.Round(dNorm * 255f), 0, 255);
        crustQ = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(Crust[idx], 0f, 1f) * 255f), 0, 255);
        stainQ = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(Stain[idx], 0f, 1f) * 255f), 0, 255);
    }

    public float ApplyAuthoritativeNode(
        int idx, ushort hBackQ, ushort hTreadQ, byte densityQ, byte crustQ, byte stainQ,
        bool emitRemoteVfx = false)
    {
        if ((uint)idx >= (uint)Count) return 0f;
        float nb = hBackQ * (MaxWireDepth / 65535f);
        float nt = MathF.Min(nb, hTreadQ * (MaxWireDepth / 65535f));
        float nr = SnowMaterial.MinDensity + densityQ * ((SnowMaterial.MaxDensity - SnowMaterial.MinDensity) / 255f);
        float nc = crustQ * (1f / 255f);
        float ns = stainQ * (1f / 255f);

        ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
        float troughVert = MathF.Max(0f, (nb - nt) * nd.InvNormalY);
        float r = SnowTuning.FootBackDropRatio;
        float softS = SnowBearingProfile.SoftSink(nb * nd.InvNormalY + (r / MathF.Max(0.10f, 1f - r)) * troughVert);
        float inferredActive = troughVert > 0.002f && softS > 0.01f ? Math.Clamp(troughVert / ((1f - r) * softS), 0f, 1f) : 0f;
        float densActive = Math.Clamp((nr - 220f) / (SnowMaterial.PackedDensity - 220f), 0f, 1f);

        RebasePrediction(idx, nb, nt, out float prevVisTread);
        float prevCrust = Crust[idx];
        SeedColumn(idx, nb, nt, nr);
        ActiveCompaction[idx] = MathF.Max(inferredActive, densActive);
        Crust[idx] = nc; Stain[idx] = ns;

        if (nb > chainMaxHeight[nd.ChainId]) chainMaxHeight[nd.ChainId] = nb;
        TouchNode(idx);
        Revision++;

        float drop = prevVisTread - nt;
        if (emitRemoteVfx && SnowTuning.EnableContactParticles && drop >= 0.015f)
            EmitRemoteDepression(idx, drop, MathF.Max(0f, prevCrust - nc));
        return drop > 0f ? drop : 0f;
    }

    public void EmitRemoteDepression(int idx, float drop, float crustBroken = 0f)
    {
        if (!SnowTuning.EnableContactParticles || (uint)idx >= (uint)Count || drop < 0.015f) return;
        ref readonly SnowTopologyNode nd = ref Topology.Nodes[idx];
        EmitDepression(new SnowDepressionEvent(
            new Vec2(nd.X, nd.GroundY + HTread[idx] * nd.InvNormalY + 0.015f),
            new Vec2(nd.NormalX, nd.NormalY), drop, 0f, CompactionAt(idx), crustBroken, Stain[idx], 0));
    }

    public ReadOnlySpan<SnowDepressionEvent> DrainDepressions() => CollectionsMarshal.AsSpan(depressions);
    public void ClearDepressions() => depressions.Clear();

    private void EnforceChainSlopeLimit(in SnowChain ch, int kStart, int kEnd, float maxSlope)
    {
        if (kEnd <= kStart) return;
        for (int k = kStart + 1; k <= kEnd; k++) ClampSlopePair(ch.NodeStart + k - 1, ch.NodeStart + k, maxSlope);
        for (int k = kEnd - 1; k >= kStart; k--) ClampSlopePair(ch.NodeStart + k + 1, ch.NodeStart + k, maxSlope);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClampSlopePair(int iRef, int iCur, float maxSlope)
    {
        ref readonly SnowTopologyNode nRef = ref Topology.Nodes[iRef];
        ref readonly SnowTopologyNode nCur = ref Topology.Nodes[iCur];
        float dx = MathF.Max(0.02f, MathF.Abs(nCur.X - nRef.X));
        float yRef = nRef.GroundY + HBack[iRef] * nRef.InvNormalY;
        float yCur = nCur.GroundY + HBack[iCur] * nCur.InvNormalY;
        if (yCur <= yRef + maxSlope * dx) return;
        float targetH = MathF.Max(0f, (yRef + maxSlope * dx - nCur.GroundY) * nCur.NormalY);
        HBack[iCur] = targetH;
        if (HTread[iCur] > targetH) HTread[iCur] = targetH;
    }

    private void RelaxLocalSlope(in SnowChain ch, int kStart, int kEnd, bool predicted)
    {
        if (predicted || kEnd <= kStart) return;
        for (int pass = 0; pass < 2; pass++)
        {
            slumpTouchedCount = 0;
            for (int k = kStart; k < kEnd; k++)
            {
                int iL = ch.NodeStart + k, iR = iL + 1;
                if (!Supported(iL) || !Supported(iR)) continue;
                ref readonly SnowTopologyNode nL = ref Topology.Nodes[iL];
                ref readonly SnowTopologyNode nR = ref Topology.Nodes[iR];
                float dx = MathF.Max(0.02f, nR.X - nL.X);

                // Bound bed-slope component so steep terrain slopes never flatten fresh footprints downhill.
                float grade = Math.Clamp(nL.GroundY - nR.GroundY, -0.20f * dx, 0.20f * dx);
                float dyB = (HBack[iL] * nL.InvNormalY - HBack[iR] * nR.InvNormalY) + grade;
                int hi = dyB > 0f ? iL : iR, lo = dyB > 0f ? iR : iL;
                float limit = SurfaceYieldSlope(CompactionAt(hi), Crust[hi], 0.68f, snowWetness) * dx;
                if (MathF.Abs(dyB) <= limit) continue;

                ref readonly SnowTopologyNode nHi = ref Topology.Nodes[hi];
                float movePerp = MathF.Min(HBack[hi] * 0.18f, (MathF.Abs(dyB) - limit) * 0.34f * nHi.NormalY);
                float dV = 0.5f * (movePerp + MathF.Max(0f, movePerp - HBack[hi] + HTread[hi])) * nHi.ArcWidth;
                QueueTransfer(hi, lo, dV, MathF.Max(0f, nodeHardCap[lo] - EffectivePerpDepth(lo)));
            }
            if (slumpTouchedCount > 0) CommitTransfers(weather: true);
        }
    }

    private void ClearPredictionNode(int idx)
    {
        PredDeltaBack[idx] = PredDeltaTread[idx] = 0f;
        predictionHold[idx] = 0f;
        predTick[idx] = 0;
        predActive[idx] = false;
    }

    private void CompactActivePredNodes()
    {
        for (int i = activePredNodes.Count - 1; i >= 0; i--)
        {
            int idx = activePredNodes[i];
            if (predActive[idx]) continue;
            activePredNodes[i] = activePredNodes[^1];
            activePredNodes.RemoveAt(activePredNodes.Count - 1);
        }
    }

    private bool RebasePredictionCore(int idx, float back, float tread)
    {
        if (!predActive[idx]) return false;
        if (back <= 0f)
        {
            ClearPredictionNode(idx);
            return true;
        }
        float oldPb = PredDeltaBack[idx], oldPt = PredDeltaTread[idx];
        float shiftB = back - HBack[idx];
        float shiftT = tread - HTread[idx];

        float pb = oldPb;
        if (pb < 0f && shiftB <= 0.0005f) pb = MathF.Min(0f, pb - shiftB);
        else if (pb > 0f && shiftB >= -0.0005f) pb = MathF.Max(0f, pb - shiftB);

        float pt = oldPt;
        if (pt < 0f && shiftT <= 0.0005f) pt = MathF.Min(0f, pt - shiftT);
        else if (pt > 0f && shiftT >= -0.0005f) pt = MathF.Max(0f, pt - shiftT);

        float visB = Math.Clamp(back + pb, 0f, MaxWireDepth);
        pb = visB - back;
        float visT = Math.Clamp(tread + pt, 0f, visB);
        pt = visT - tread;

        if (MathF.Abs(pb) < 0.0005f) pb = 0f;
        if (MathF.Abs(pt) < 0.0005f) pt = 0f;

        PredDeltaBack[idx] = pb;
        PredDeltaTread[idx] = pt;
        if (pb == 0f && pt == 0f)
        {
            ClearPredictionNode(idx);
            return true;
        }
        return pb != oldPb || pt != oldPt;
    }

    private bool RebasePredictionForAdopt(int idx, float back, float tread, uint confirmedTick)
    {
        bool changed = RebasePredictionCore(idx, back, tread);
        if (predActive[idx] &&
            unchecked((int)(confirmedTick - predTick[idx])) >= (int)MaxPredictionHoldTicks)
        {
            predictionHold[idx] = 0f;
        }
        return changed;
    }

    private void RebasePrediction(int idx, float back, float tread, out float prevVisTread)
    {
        prevVisTread = VisualTread(idx);
        if (!predActive[idx]) return;
        RebasePredictionCore(idx, back, tread);
    }

    private void SetPredictedProfile(int idx, float back, float tread, float holdSeconds = DefaultPredictionHold)
    {
        PredDeltaBack[idx] = back - HBack[idx];
        PredDeltaTread[idx] = tread - HTread[idx];
        if (holdSeconds > predictionHold[idx]) predictionHold[idx] = holdSeconds;
        predTick[idx] = lastConfirmedTick;
        if (!predActive[idx]) { predActive[idx] = true; activePredNodes.Add(idx); }
        TouchNode(idx);
    }

    private void ApplyPredictedDepression(int idx, float targetBack, float targetTread, float holdSeconds = DefaultPredictionHold)
    {
        bool changed = false;
        float dtread = targetTread - HTread[idx];
        if (dtread < PredDeltaTread[idx] - 0.001f) { PredDeltaTread[idx] = dtread; changed = true; }
        float dback = targetBack - HBack[idx];
        if (dback < PredDeltaBack[idx] - 0.001f) { PredDeltaBack[idx] = dback; changed = true; }
        if (!changed)
        {
            if (predActive[idx] && holdSeconds > predictionHold[idx])
            {
                predictionHold[idx] = holdSeconds;
                predTick[idx] = lastConfirmedTick;
            }
            return;
        }
        if (holdSeconds > predictionHold[idx]) predictionHold[idx] = holdSeconds;
        predTick[idx] = lastConfirmedTick;
        if (!predActive[idx]) { predActive[idx] = true; activePredNodes.Add(idx); }
        TouchNode(idx);
    }

    private void MarkDirty(int idx, bool isContact, bool queueSlump)
    {
        int chainId = Topology.Nodes[idx].ChainId;
        int block = idx >> 5;
        activeBlockBits[block >> 6] |= 1UL << (block & 63);
        int adj=(idx&31)<2 ? idx-2 : (idx&31)>29 ? idx+2 : idx;
        if(adj!=idx && (uint)adj<(uint)Count && Topology.Nodes[adj].ChainId==chainId)
            activeBlockBits[adj>>11] |= 1UL << ((adj>>5)&63);
        TouchNode(idx);
        Revision++;
        NodeChanged?.Invoke(idx, isContact);
        if (queueSlump)
        {
            EnqueueSlump(idx - 2, chainId);
            EnqueueSlump(idx - 1, chainId);
            EnqueueSlump(idx, chainId);
            EnqueueSlump(idx + 1, chainId);
        }
    }

    private void EnqueueSlump(int idx, int chainId)
    {
        if ((uint)idx >= (uint)Count || slumpQueued[idx] || Topology.Nodes[idx].ChainId != chainId) return;
        slumpQueued[idx] = true;
        slumpQueue.Add(idx);
    }

    private void EnqueueNextSlump(int idx, int chainId)
    {
        if ((uint)idx >= (uint)Count || slumpQueued[idx] || Topology.Nodes[idx].ChainId != chainId) return;
        slumpQueued[idx] = true;
        nextSlumpQueue.Add(idx);
    }

    private void RecordRotorLift(in SnowTopologyNode node, int idx, Vec2 rotorWind, float mass, float threshold, float flowSpeed, Vec2 wind)
    {
        float ambientExcess = MathF.Max(0, wind.Length() * node.WindExposure - threshold);
        float combinedExcess = MathF.Max(.001f, flowSpeed - threshold);
        float share = Math.Clamp(ambientExcess / combinedExcess, 0, 1);
        float addedMass = mass * (1f - share * share);
        if (addedMass <= 0 || node.SkyExposure < .08f) return;
        Vec2 point = new(node.X, node.GroundY + HBack[idx] * node.InvNormalY + .08f);
        if (!Grid.Geometry.SnowSegmentClear(point, point + Vec2.UnitY * .38f)) return;
        RotorLift.Record(point, rotorWind, addedMass);
    }

    internal void EmitBootImpact(Vec2 edge, float vx, float descent, float compaction, bool landing)
    {
        if (!SnowTuning.EnableContactParticles) return;
        int idx = FindCover(edge, .55f, includePrediction: true);
        if (idx < 0 || !Supported(idx) || Depth(idx) < MinSupportDepth) return;
        ref readonly var n = ref Topology.Nodes[idx];
        float y = n.GroundAt(edge.X) + VisualBack(idx) * n.InvNormalY;
        float energy = Math.Clamp(.011f + descent * .012f + MathF.Abs(vx) * .006f, .011f, .10f);
        EmitDepression(new SnowDepressionEvent(new Vec2(edge.X, y), new Vec2(n.NormalX, n.NormalY),
            energy, vx, compaction, Crust[idx], Stain[idx], landing ? (byte)1 : (byte)6));
    }

    private void EmitDepression(in SnowDepressionEvent ev)
    {
        if (SnowTuning.EnableContactParticles && depressions.Count < MaxDepressionEvents)
            depressions.Add(ev);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float QuinticFade(float t)
    {
        float u = 1f - Math.Clamp(t, 0f, 1f);
        return u * u * u * (u * (u * 6f - 15f) + 10f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SmoothUnit(float t) => t * t * (3f - 2f * t);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / MathF.Max(1e-5f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static void InterpolateNegativeRun(float[] arr, int start, int count, float fallback)
    {
        int first = -1, last = -1;
        for (int k = 0; k < count; k++)
        {
            if (arr[start + k] < 0f) continue;
            if (first < 0) first = k;
            last = k;
        }
        if (first < 0) { for (int k = 0; k < count; k++) arr[start + k] = fallback; return; }
        for (int k = 0; k < first; k++) arr[start + k] = arr[start + first];
        for (int k = last + 1; k < count; k++) arr[start + k] = arr[start + last];
        int prev = first;
        for (int k = first + 1; k <= last; k++)
        {
            if (arr[start + k] < 0f) continue;
            int gap = k - prev;
            if (gap > 1)
            {
                float a = arr[start + prev], b = arr[start + k], inv = 1f / gap;
                for (int g = 1; g < gap; g++) arr[start + prev + g] = a + (b - a) * (g * inv);
            }
            prev = k;
        }
    }
}
