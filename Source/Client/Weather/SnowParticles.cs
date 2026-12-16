using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

/// <summary>
/// Unified, material-driven physical snow ejecta & aerosol solver for VOSTOK SNOW 2.0.
/// Replaces the legacy fragmented SnowImpactView + SnowWheelEjecta + cookie-cutter footstep sprays
/// with ONE coherent zero-allocation particle engine driven strictly by contact kinematics and snow state:
///   - Clod: cohesive snow chunks & fractured crust slabs with spin, gravity, ground/arch collision & impact shattering
///   - Spray: directional ballistic granular jets along slip/push-off/wheel tangential vectors
///   - Sparkle: crisp cold ice-crystal facets catching polar sunlight
///   - Mist: turbulent wind- and wall-reactive fine powder clouds (rich in cold dry powder, suppressed in wet slush)
/// </summary>
internal sealed class SnowParticles
{
    internal enum Kind : byte { Clod = 0, Spray = 1, Sparkle = 2, Mist = 3, BootGrain = 4, BootDust = 5 }

    internal struct Item
    {
        internal Vec2 Position, Velocity, Previous;
        internal float Radius, Length, Angle, Spin;
        internal float Age, Lifetime;
        internal float Opacity, Solidity, Drag, GravityScale;
        internal float Stain, Seed;
        internal uint ArchKey;
        internal float ArchCeiling;
        internal Kind Kind;
        internal byte ShattersLeft;
        internal bool LegacyRotor;
    }

    private struct WheelArch
    {
        internal Vec2 Center, Velocity;
        internal float Radius;
        internal float SnowLine, HubX;
        internal Vec2 DrawBottom;
        internal float DrawRadius;
        internal double SeenAt;
    }

    internal const int Capacity = 2048;
    internal readonly VostokWeatherWake Wake = new();

    private readonly Item[] items = new Item[Capacity];
    private readonly int[] activeSlots = new int[Capacity];
    private readonly int[] slotPos = new int[Capacity];
    private const int MaxArches = 96;
    private readonly Dictionary<uint, WheelArch> arches = new(MaxArches);
    private int cursor;
    private int rotorCount;
    private float saltationResidue, eaveResidue;
    private int eaveChainCursor;
    private readonly int[] eaveChainBuf = new int[128];
    private readonly Vec2[] recentLandingPos = new Vec2[16];
    private readonly float[] recentLandingTime = new float[16];
    private int recentLandingCursor;
    private uint rng = 0x51A7F3C9u;

    internal int Count { get; private set; }
    internal bool HasRotorParticles => rotorCount != 0;
    internal int RotorCount => rotorCount;
    internal float Clock { get; private set; }
    internal uint Revision { get; private set; }
    internal float RenderFraction { get; set; } = 1f;
    private float lastStep;

    // Interpolate the actual collision-resolved path. Extrapolating the last
    // velocity would put bouncing grains inside roofs or across wheel arches.
    internal Item Sample(int slot)
    {
        Item p = items[slot];
        if (p.Age > 0 && RenderFraction < 1f)
        {
            float lag = MathF.Min(p.Age, lastStep * (1f - RenderFraction));
            p.Position = Vec2.Lerp(p.Previous, p.Position, RenderFraction);
            p.Age -= lag;
            p.Angle -= lag * p.Spin;
        }
        return p;
    }
    internal ReadOnlySpan<int> Active => activeSlots.AsSpan(0, Count);

    internal SnowParticles()
    {
        Array.Fill(slotPos, -1);
        Array.Fill(recentLandingTime, -10f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly Item At(int slot) => ref items[slot];

    internal void Clear()
    {
        Count = 0;
        rotorCount = 0;
        Clock = 0f;
        saltationResidue = eaveResidue = 0f;
        eaveChainCursor = 0;
        Array.Fill(recentLandingTime, -10f);
        Array.Fill(slotPos, -1);
        arches.Clear();
        Wake.Clear();
        Revision++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float NextUnit()
    {
        uint x = rng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        rng = x;
        return (x & 0x00FFFFFFu) * (1f / 16777216f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float NextSigned() => NextUnit() * 2f - 1f;

    private void Spawn(in Item piece)
    {
        int slot;
        if (Count < Capacity)
        {
            while (slotPos[cursor] >= 0) cursor = (cursor + 1) % Capacity;
            slot = cursor;
            slotPos[slot] = Count;
            activeSlots[Count++] = slot;
            cursor = (cursor + 1) % Capacity;
        }
        else
        {
            // Evict oldest / lowest-priority slot (prefer Mist/Spray over large Clods)
            slot = activeSlots[0];
            float bestScore = -1f;
            int samples = Math.Min(24, Count);
            for (int i = 0; i < samples; i++)
            {
                int cand = activeSlots[(cursor + i) % Count];
                float lifeFrac = items[cand].Age / MathF.Max(0.05f, items[cand].Lifetime);
                float score = lifeFrac + (items[cand].Kind == Kind.Clod ? -0.3f : 0.15f);
                if (score > bestScore) { bestScore = score; slot = cand; }
            }
            cursor = (cursor + 7) % Capacity;
            if (items[slot].LegacyRotor) rotorCount--;
        }
        items[slot] = piece;
        items[slot].Previous = piece.Position;
        if (piece.LegacyRotor) rotorCount++;
        Revision++;
    }

    private void RemoveAtActiveIndex(int activeIdx)
    {
        int slot = activeSlots[activeIdx];
        if (items[slot].LegacyRotor) rotorCount--;
        int lastSlot = activeSlots[--Count];
        activeSlots[activeIdx] = lastSlot;
        slotPos[lastSlot] = activeIdx;
        slotPos[slot] = -1;
        Revision++;
    }

    // -------------------------------------------------------------------------
    // Physically Driven Contact Emitters (Footsteps, Landings, Shovel, Wheels, Rotor)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Consumes unified SnowField depression & crust-fracture events (local prediction, authoritative sim,
    /// or remote MP 7-byte block deltas) to emit immediate wind-swept powder wisps, directional frost spray,
    /// and crisp angular crust shards when sintered surface crust breaks.
    /// </summary>
    // A boot compresses the snow around one edge. The initial impulse is
    // relative to the boot, wind enters through drag only after separation.
    internal int BootParticles
    {
        get
        {
            int n = 0;
            foreach (int i in Active) if (items[i].Kind is Kind.BootDust or Kind.BootGrain) n++;
            return n;
        }
    }

    internal void EmitBootBurst(in SnowDepressionEvent hit)
    {
        Vec2 n = hit.Normal.LengthSquared() > .001f ? Vec2.Normalize(hit.Normal) : Vec2.UnitY;
        Vec2 tangent = new(n.Y, -n.X);
        float speed = Math.Clamp(MathF.Abs(hit.VelocityX) / 4.2f, 0, 1);
        bool landing = hit.Kind == 1;
        float drive = Math.Clamp(.52f * speed + hit.DeltaDepth * 6f + (landing ? .42f : 0), 0, 1);
        float hard = Math.Clamp(MathF.Max(hit.Compaction, hit.CrustBroken), 0, 1);
        float run = Math.Clamp((MathF.Abs(hit.VelocityX) - 1.1f) / 2.7f, 0, 1);
        int pieces = landing ? 16 + (int)(drive * 6) : 4 + (int)(run * 9);
        int dust = (int)MathF.Round((1f - hard) * .40f * pieces);
        int grains = pieces - dust;
        float aft = hit.VelocityX > 0 ? -1 : 1;
        for (int k = 0; k < grains + dust; k++)
        {
            bool fine = k >= grains;
            float side = landing ? ((k & 1) == 0 ? 1 : -1) : aft * (NextUnit() < .18f ? -.45f : 1f);
            float size = NextUnit();
            float lift = (.49f + 1.33f * drive) * (.66f + NextUnit() * .66f);
            float slip = (.28f + drive * 1.18f) * (.45f + NextUnit() * .73f);
            float r = fine ? .006f + size * .006f : .011f + size * .012f;
            Spawn(new Item
            {
                Kind = fine ? Kind.BootDust : Kind.BootGrain,
                Position = hit.Position + tangent * (.014f * NextSigned()) + n * .008f,
                Velocity = n * lift + tangent * (side * slip),
                Radius = r, Length = 1.15f * r, Angle = NextUnit() * MathF.Tau, Spin = NextSigned() * 11f,
                Drag = fine ? 5.2f : 1.35f - .55f * hard, GravityScale = fine ? .68f : 1f,
                Lifetime = (fine ? .17f : .26f) + .21f * drive + NextUnit() * .065f,
                Opacity = fine ? .20f + .15f * size : .72f + .21f * size,
                Solidity = fine ? .12f : .42f + .36f * hard, Stain = hit.Stain, Seed = NextUnit() * 97f
            });
        }
    }

    internal void ConsumeFieldDepressions(SnowField field, in WeatherState state)
    {
        if (field == null) return;
        if (!SnowTuning.EnableContactParticles)
        {
            field.ClearDepressions();
            return;
        }
        ReadOnlySpan<SnowDepressionEvent> events = field.DrainDepressions();
        if (events.IsEmpty) return;

        Vec2 windCarry = state.Wind * 0.24f;
        for (int i = 0; i < events.Length; i++)
        {
            ref readonly SnowDepressionEvent ev = ref events[i];
            if (ev.DeltaDepth < (ev.Kind == 1 ? 0.001f : 0.008f) && ev.CrustBroken < 0.14f) continue;

            // The local gait (also evaluated for nearby replicated limbs) owns
            // the burst. A terrain block acknowledgement is not another foot.
            if (ev.Kind == 0 && ev.VelocityX == 0) continue;
            if (ev.Kind is 0 or 1 or 6)
            {
                EmitBootBurst(in ev);
                continue;
            }
            float absVx = MathF.Abs(ev.VelocityX);
            if ((ev.Kind == 2 || ev.Kind == 3) && absVx < 0.20f && ev.DeltaDepth < 0.025f) continue;

            Vec2 normal = ev.Normal.LengthSquared() > 0.001f ? Vec2.Normalize(ev.Normal) : Vec2.UnitY;
            Vec2 tangent = new(normal.Y, -normal.X);
            float comp = Math.Clamp(ev.Compaction, 0f, 1f);
            float loose = 1f - comp;
            float crust = Math.Clamp(ev.CrustBroken, 0f, 1f);
            float speedFactor = Math.Clamp((absVx - 0.30f) / 2.60f, 0f, 1.0f);
            float intensity = Math.Clamp(MathF.Max(ev.DeltaDepth / 0.12f, crust * 0.75f) * (0.75f + 0.55f * speedFactor), 0.25f, 1.55f);

            int mistCount;
            int sprayCount;
            int clodCount = 0;
            float spreadX;
            float liftBase;
            float mistAlphaScale = 1.0f;
            float mistRadiusScale = 1.0f;
            switch (ev.Kind)
            {
                case 2: // Vehicle tire
                case 3: // Vehicle track
                    mistCount = Math.Clamp((int)MathF.Round((2.4f + 2.2f * loose) * intensity), 2, 6);
                    sprayCount = Math.Clamp((int)MathF.Round((1.5f + 2.0f * speedFactor) * intensity), 1, 4);
                    clodCount = 0;
                    spreadX = 0.95f + 0.45f * speedFactor;
                    liftBase = 0.26f + 0.16f * speedFactor;
                    mistAlphaScale = 1.05f;
                    mistRadiusScale = 1.25f;
                    break;
                case 7: // A torso impact displaces powder to both sides.
                    mistCount = 4;
                    sprayCount = 4;
                    spreadX = 1.45f;
                    liftBase = .61f;
                    break;
                case 4: // Crate / body
                case 5: // Shovel carve
                    mistCount = Math.Clamp((int)MathF.Round((2.0f + 1.8f * loose) * intensity), 2, 5);
                    sprayCount = Math.Clamp((int)MathF.Round(2.0f * intensity), 1, 3);
                    clodCount = (ev.Kind == 5 && crust > 0.20f) ? Math.Clamp((int)MathF.Round(1.4f * intensity), 1, 2) : 0;
                    spreadX = 0.62f;
                    liftBase = 0.26f;
                    mistAlphaScale = 1.0f;
                    mistRadiusScale = 1.05f;
                    break;
                default: continue;
            }

            // Soft, volumetric wind-blown snow powder puffs that billow naturally around boots, tires, and shovels
            for (int k = 0; k < mistCount; k++)
            {
                float u = NextUnit();
                float dir = ev.Kind == 7 ? ((k & 1) == 0 ? -1f : 1f) : absVx > 0.30f
                    ? (NextUnit() < 0.76f ? -MathF.Sign(ev.VelocityX) : MathF.Sign(ev.VelocityX))
                    : (NextUnit() < 0.5f ? -1f : 1f);
                float r = (0.032f + 0.030f * u * MathF.Min(1.35f, intensity)) * mistRadiusScale;
                Vec2 pos = ev.Position + tangent * (dir * (0.04f + 0.12f * NextUnit())) + normal * (0.026f + 0.055f * NextUnit());
                Vec2 vel = windCarry
                    + tangent * (dir * (0.28f + spreadX * (0.4f + 0.6f * NextUnit())))
                    + normal * (liftBase + (0.22f + 0.28f * loose) * NextUnit());
                Spawn(new Item
                {
                    Position = pos,
                    Velocity = vel,
                    Radius = r,
                    Length = r * (1.28f + 0.45f * u),
                    Angle = NextUnit() * MathF.Tau,
                    Spin = NextSigned() * 2.0f,
                    Lifetime = .22f + .19f * NextUnit(),
                    Opacity = Math.Clamp((0.20f + 0.14f * loose) * (0.84f + 0.26f * intensity) * mistAlphaScale, 0.14f, 0.48f),
                    Solidity = 0.08f,
                    Drag = 4.2f,
                    GravityScale = 0.06f,
                    Stain = ev.Stain,
                    Seed = NextUnit() * 97f,
                    Kind = Kind.Mist
                });
            }

            // Crisp directional snow crystals kicking off boots/wheels/shovels
            for (int k = 0; k < sprayCount; k++)
            {
                float u = NextUnit();
                float r = 0.012f + 0.012f * u;
                float side = ev.Kind == 7 ? ((k & 1) == 0 ? -1f : 1f) : MathF.Sign(NextSigned());
                Vec2 pos = ev.Position + tangent * (side * (0.01f + 0.06f * u)) + normal * (0.018f + 0.042f * NextUnit());
                Vec2 vel = windCarry * 0.85f
                    + tangent * (side * (0.28f + spreadX * (0.35f + 0.65f * u)))
                    + normal * (liftBase * 1.15f + 0.62f * NextUnit());
                Spawn(new Item
                {
                    Position = pos,
                    Velocity = vel,
                    Radius = r,
                    Length = r * (1.25f + 0.55f * u),
                    Angle = NextUnit() * MathF.Tau,
                    Spin = NextSigned() * 5.0f,
                    Lifetime = 0.30f + 0.26f * NextUnit(),
                    Opacity = Math.Clamp((0.55f + 0.30f * u) * mistAlphaScale, 0.48f, 0.90f),
                    Solidity = 0.34f,
                    Drag = 2.2f,
                    GravityScale = 0.72f,
                    Stain = ev.Stain,
                    Seed = NextUnit() * 97f,
                    Kind = Kind.Spray
                });
            }

            // Crisp angular crust fracture shards / compacted snow clods
            for (int k = 0; k < clodCount; k++)
            {
                float u = NextUnit();
                float dir = MathF.Abs(ev.VelocityX) > 0.30f
                    ? (NextUnit() < 0.72f ? MathF.Sign(ev.VelocityX) : -MathF.Sign(ev.VelocityX))
                    : (NextUnit() < 0.5f ? -1f : 1f);
                float r = 0.0085f + 0.0115f * u * MathF.Min(1.35f, intensity);
                Vec2 pos = ev.Position + tangent * (NextSigned() * 0.10f) + normal * (0.018f + 0.030f * NextUnit());
                Vec2 vel = tangent * (ev.VelocityX * 0.30f + dir * (0.28f + spreadX * 0.72f * NextUnit()))
                    + normal * (liftBase * 1.40f + (0.45f + 0.55f * crust) * NextUnit());
                Spawn(new Item
                {
                    Position = pos,
                    Velocity = vel,
                    Radius = r,
                    Length = r * (1.18f + 0.55f * crust),
                    Angle = NextUnit() * MathF.Tau,
                    Spin = NextSigned() * (8.5f + 6.0f * crust),
                    Lifetime = 0.34f + 0.32f * NextUnit(),
                    Opacity = 0.80f + 0.16f * MathF.Max(comp, crust),
                    Solidity = Math.Clamp(0.68f + 0.26f * MathF.Max(comp, crust), 0.65f, 0.96f),
                    Drag = 0.65f,
                    GravityScale = 1.0f,
                    Stain = ev.Stain,
                    Seed = NextUnit() * 97f,
                    Kind = Kind.Clod,
                    ShattersLeft = crust > 0.45f ? (byte)1 : (byte)0
                });
            }

            // Crisp cold Antarctic ice-crystal sparkle glints only on strong crust shatter (never on calm walking)
            if (crust > 0.28f && ev.Kind != 0 && state.Temperature < -8f)
            {
                int glints = Math.Clamp((int)MathF.Round((1.5f + 2.5f * crust) * intensity), 1, 4);
                for (int k = 0; k < glints; k++)
                {
                    float r = 0.0042f + 0.0032f * NextUnit();
                    Spawn(new Item
                    {
                        Position = ev.Position + tangent * (NextSigned() * 0.14f) + normal * (0.025f + 0.06f * NextUnit()),
                        Velocity = windCarry * 0.85f + tangent * (NextSigned() * 0.45f) + normal * (0.35f + 0.45f * NextUnit()),
                        Radius = r,
                        Length = r * 1.15f,
                        Angle = NextUnit() * MathF.Tau,
                        Spin = NextSigned() * 12f,
                        Lifetime = 0.18f + 0.18f * NextUnit(),
                        Opacity = 0.62f + 0.30f * crust,
                        Solidity = 0.95f,
                        Drag = 2.8f,
                        GravityScale = 0.45f,
                        Stain = 0f,
                        Seed = NextUnit() * 97f,
                        Kind = Kind.Sparkle
                    });
                }
            }
        }

        field.ClearDepressions();
    }

    /// <summary>
    /// Continuous 60 FPS fractional-accumulator emitter for wind saltation grains and FreeEave roof shedding.
    /// Separate per-frame budgets & round-robin chain iteration guarantee zero timer bursts and zero roof starvation.
    /// </summary>
    internal void EmitRoofEaveFlakes(SnowTopology topo, SnowField field, in WeatherState state, in WeatherRect view, float dt)
    {
        if (topo == null || field == null || dt <= 0f) return;
        float windX = state.Wind.X;
        float windSpeed = MathF.Abs(windX);
        if (windSpeed < 3.5f) return;

        int hitCount = topo.QueryChainsX(view.Left - 1.5f, view.Right + 1.5f, eaveChainBuf);
        if (hitCount <= 0) return;

        float windStrength = Math.Clamp((windSpeed - 3.5f) / 14f, 0.15f, 1.0f);
        float viewSpan = Math.Clamp(view.Right - view.Left, 4f, 48f);

        // 1. Continuous 60 FPS surface saltation grains (separate budget from roof eaves)
        int saltBudget = 0;
        if (windSpeed > 7f && state.Drifting > .02f)
        {
            float saltRate = viewSpan * windStrength * MathF.Sqrt(state.Drifting) * 14f;
            saltationResidue = MathF.Min(12f, saltationResidue + dt * saltRate);
            saltBudget = Math.Min(8, (int)saltationResidue);
            saltationResidue -= saltBudget;
        }

        // 2. Continuous 60 FPS FreeEave roof corner shedding (never starved by saltation)
        float eaveRate = (6f + 22f * windStrength) * (0.55f + 0.45f * Math.Clamp(state.Drifting + state.Snowfall, 0f, 1f));
        eaveResidue = MathF.Min(8f, eaveResidue + dt * eaveRate);
        int eaveBudget = Math.Min(4, (int)eaveResidue);
        eaveResidue -= eaveBudget;

        if (saltBudget == 0 && eaveBudget == 0) return;

        int startIdx = eaveChainCursor % hitCount;
        eaveChainCursor = (eaveChainCursor + 1) & 0x7FFFFFFF;
        int saltSpawned = 0, eaveSpawned = 0;

        for (int step = 0; step < hitCount && (saltSpawned < saltBudget || eaveSpawned < eaveBudget); step++)
        {
            ref readonly SnowChain ch = ref topo.Chains[eaveChainBuf[(startIdx + step) % hitCount]];
            if (ch.NodeCount < 3 || ch.Bounds.Top < view.Bottom || ch.Bounds.Bottom > view.Top) continue;

            if (saltSpawned < saltBudget)
            {
                float x0 = MathF.Max(view.Left, ch.Bounds.Left);
                float x1 = MathF.Min(view.Right, ch.Bounds.Right);
                if (x1 > x0 + 0.12f)
                {
                    int attempts = Math.Min(saltBudget - saltSpawned, Math.Max(1, (int)((x1 - x0) * 0.45f)));
                    for (int j = 0; j < attempts && saltSpawned < saltBudget; j++)
                    {
                        float x = x0 + (x1 - x0) * NextUnit();
                        int i = ch.NodeStart + topo.BinarySearchChainX(in ch, x);
                        ref readonly var node = ref topo.Nodes[i];
                        if (node.IsIndoorReceiver || !field.Supported(i) || field.HBack[i] < .04f ||
                            node.WindExposure < .1f) continue;
                        float size = .004f + .005f * NextUnit();
                        Spawn(new Item
                        {
                            Position = new Vec2(x, field.TopAt(i, x, true) + .018f + .065f * NextUnit()),
                            Velocity = new Vec2(windX * (.26f + .18f * NextUnit()), .12f + .22f * NextUnit()),
                            Radius = size, Length = size, Lifetime = .18f + .22f * NextUnit(),
                            Opacity = .15f + .16f * NextUnit(), GravityScale = .24f, Drag = 1.1f,
                            Seed = NextUnit() * 97f, Kind = Kind.Spray, Solidity = .33f
                        });
                        saltSpawned++;
                    }
                }
            }

            if (eaveSpawned < eaveBudget && ch.LeftEnd == SnowEndKind.FreeEave && (windX < -3.0f || windSpeed > 9.0f))
            {
                int idx = ch.NodeStart;
                float depth = field.HBack[idx];
                if (depth >= 0.08f)
                {
                    ref readonly SnowTopologyNode nd = ref topo.Nodes[idx];
                    if (view.Contains(nd.X, nd.GroundY))
                    {
                        SpawnEaveFlake(new Vec2(nd.X - 0.03f, nd.GroundY + depth * 0.55f), state.Wind, field.Stain[idx]);
                        eaveSpawned++;
                    }
                }
            }

            if (eaveSpawned < eaveBudget && ch.RightEnd == SnowEndKind.FreeEave && (windX > 3.0f || windSpeed > 9.0f))
            {
                int idx = ch.NodeStart + ch.NodeCount - 1;
                float depth = field.HBack[idx];
                if (depth >= 0.08f)
                {
                    ref readonly SnowTopologyNode nd = ref topo.Nodes[idx];
                    if (view.Contains(nd.X, nd.GroundY))
                    {
                        SpawnEaveFlake(new Vec2(nd.X + 0.03f, nd.GroundY + depth * 0.55f), state.Wind, field.Stain[idx]);
                        eaveSpawned++;
                    }
                }
            }
        }
    }

    internal void EmitShovelSlice(Vec2 pos, Vec2 dir, float intensity, float compaction, float crust, float stain, bool entryBurst)
    {
        if (!SnowTuning.EnableContactParticles) return;
        float clampedI = Math.Clamp(intensity, 0.25f, 1.3f);
        float loose = 1f - Math.Clamp(compaction, 0f, 1f);
        Vec2 n = dir.LengthSquared() > 1e-4f ? Vec2.Normalize(dir) : Vec2.UnitY;
        Vec2 t = new(n.Y, -n.X);

        int sprays = entryBurst ? 4 : 2;
        for (int k = 0; k < sprays; k++)
        {
            float u = NextUnit();
            float r = 0.007f + 0.008f * u;
            Spawn(new Item
            {
                Position = pos + t * (NextSigned() * 0.08f) + new Vec2(0f, 0.02f + 0.04f * NextUnit()),
                Velocity = n * (0.45f + 0.85f * clampedI * (0.5f + 0.5f * NextUnit())) + t * (NextSigned() * (0.35f + 0.45f * clampedI)),
                Radius = r, Length = r * (1.25f + 0.45f * u),
                Angle = NextUnit() * MathF.Tau, Spin = NextSigned() * 9f,
                Lifetime = 0.22f + 0.20f * NextUnit(),
                Opacity = 0.54f + 0.30f * u,
                Solidity = 0.38f + 0.28f * compaction,
                Drag = 2.1f, GravityScale = 0.80f,
                Stain = stain, Seed = NextUnit() * 97f, Kind = Kind.Spray
            });
        }

        if (entryBurst || NextUnit() < 0.65f * (0.4f + 0.6f * loose))
        {
            float u = NextUnit();
            float r = 0.024f + 0.024f * u * clampedI;
            Spawn(new Item
            {
                Position = pos + t * (NextSigned() * 0.09f) + new Vec2(0f, 0.025f + 0.035f * NextUnit()),
                Velocity = n * (0.28f + 0.42f * clampedI * NextUnit()) + t * (NextSigned() * 0.40f),
                Radius = r, Length = r * 1.35f,
                Angle = NextUnit() * MathF.Tau, Spin = NextSigned() * 2.2f,
                Lifetime = 0.22f + 0.18f * NextUnit(),
                Opacity = Math.Clamp((0.18f + 0.14f * loose) * clampedI, 0.12f, 0.36f),
                Solidity = 0.08f, Drag = 4.0f, GravityScale = 0.10f,
                Stain = stain, Seed = NextUnit() * 97f, Kind = Kind.Mist
            });
        }

        if (crust > 0.18f || (entryBurst && compaction > 0.35f))
        {
            float r = 0.008f + 0.008f * NextUnit();
            Spawn(new Item
            {
                Position = pos + t * (NextSigned() * 0.06f) + new Vec2(0f, 0.025f),
                Velocity = n * (0.55f + 0.65f * NextUnit()) + t * (NextSigned() * 0.55f),
                Radius = r, Length = r * 1.25f,
                Angle = NextUnit() * MathF.Tau, Spin = NextSigned() * 11f,
                Lifetime = 0.28f + 0.24f * NextUnit(),
                Opacity = 0.82f, Solidity = 0.78f,
                Drag = 0.85f, GravityScale = 1.0f,
                Stain = stain, Seed = NextUnit() * 97f, Kind = Kind.Clod
            });
        }
    }

    internal void EmitShovelThrowPuff(Vec2 pos, Vec2 dir, float load, float compaction, float stain)
    {
        if (!SnowTuning.EnableContactParticles) return;
        Vec2 n = dir.LengthSquared() > 1e-4f ? Vec2.Normalize(dir) : new Vec2(1f, 0.4f);
        Vec2 t = new(-n.Y, n.X);
        float scale = Math.Clamp(0.45f + load * 0.85f, 0.45f, 1.3f);
        for (int k = 0; k < 2; k++)
        {
            float u = NextUnit();
            float r = 0.007f + 0.007f * u;
            Spawn(new Item
            {
                Position = pos + t * (NextSigned() * 0.07f),
                Velocity = n * (1.2f + 1.4f * scale * (0.6f + 0.4f * NextUnit())) + t * (NextSigned() * 0.55f),
                Radius = r, Length = r * 1.4f,
                Angle = NextUnit() * MathF.Tau, Spin = NextSigned() * 10f,
                Lifetime = 0.24f + 0.22f * NextUnit(),
                Opacity = 0.48f + 0.28f * u,
                Solidity = 0.35f + 0.3f * compaction,
                Drag = 2.4f, GravityScale = 0.78f,
                Stain = stain, Seed = NextUnit() * 97f, Kind = Kind.Spray
            });
        }
        float rm = 0.026f + 0.022f * NextUnit();
        Spawn(new Item
        {
            Position = pos + t * (NextSigned() * 0.06f),
            Velocity = n * (0.85f + 0.65f * NextUnit()) + t * (NextSigned() * 0.35f),
            Radius = rm, Length = rm * 1.45f,
            Angle = NextUnit() * MathF.Tau, Spin = NextSigned() * 2.4f,
            Lifetime = 0.22f + 0.16f * NextUnit(),
            Opacity = 0.18f + 0.10f * scale,
            Solidity = 0.08f, Drag = 4.2f, GravityScale = 0.12f,
            Stain = stain, Seed = NextUnit() * 97f, Kind = Kind.Mist
        });
    }

    private void SpawnEaveFlake(Vec2 pos, Vec2 wind, float stain)
    {
        bool tinyMist = NextUnit() < 0.40f;
        float r = tinyMist ? (0.018f + 0.016f * NextUnit()) : (0.005f + 0.005f * NextUnit());
        Vec2 vel = new(
            wind.X * (0.28f + 0.22f * NextUnit()) + NextSigned() * 0.20f,
            -0.18f - 0.26f * NextUnit() + wind.Y * 0.15f);
        Spawn(new Item
        {
            Position = pos,
            Velocity = vel,
            Radius = r,
            Length = r * (tinyMist ? 1.55f : 1.35f),
            Angle = NextUnit() * MathF.Tau,
            Spin = NextSigned() * 4.5f,
            Lifetime = tinyMist ? (0.48f + 0.42f * NextUnit()) : (0.65f + 0.55f * NextUnit()),
            Opacity = tinyMist ? (0.09f + 0.09f * NextUnit()) : (0.22f + 0.18f * NextUnit()),
            Solidity = tinyMist ? 0.06f : 0.24f,
            Drag = tinyMist ? 3.2f : 1.9f,
            GravityScale = tinyMist ? 0.12f : 0.34f,
            Stain = stain,
            Seed = NextUnit() * 97f,
            Kind = tinyMist ? Kind.Mist : Kind.Spray
        });
    }

    /// <summary>
    /// Adds replicated snow-flight landing splashes (shovel throws, roof slides, avalanche clods).
    /// </summary>
    internal void AddLandings(ReadOnlySpan<SnowLanding> landings)
    {
        for (int i = 0; i < landings.Length; i++)
        {
            ref readonly SnowLanding l = ref landings[i];
            bool duplicate = false;
            for (int r = 0; r < recentLandingPos.Length; r++)
            {
                if (Clock - recentLandingTime[r] <= 0.35f && (recentLandingPos[r] - l.Position).LengthSquared() <= 0.1225f)
                {
                    duplicate = true;
                    break;
                }
            }
            if (duplicate) continue;
            recentLandingPos[recentLandingCursor] = l.Position;
            recentLandingTime[recentLandingCursor] = Clock;
            recentLandingCursor = (recentLandingCursor + 1) & (recentLandingPos.Length - 1);

            Vec2 normal = l.Normal.LengthSquared() > 0.001f ? Vec2.Normalize(l.Normal) : Vec2.UnitY;
            Vec2 tangent = new(normal.Y, -normal.X);
            float strength = Math.Clamp(l.Strength, 0.25f, 1.5f);
            float rad = Math.Clamp(l.Radius, 0.04f, 0.35f);

            int mistN = Math.Clamp((int)MathF.Round(3f + strength * 4f), 3, 8);
            for (int k = 0; k < mistN; k++)
            {
                float u = NextUnit();
                float r = .017f + rad * (.17f + .22f * u);
                Spawn(new Item
                {
                    Position = l.Position + tangent * (NextSigned() * rad * 0.7f) + normal * (0.015f + 0.045f * NextUnit()),
                    Velocity = tangent * (NextSigned() * (0.45f + strength * 0.75f)) + normal * (0.26f + strength * 0.45f * NextUnit()),
                    Radius = r,
                    Length = r * 1.45f,
                    Angle = NextUnit() * MathF.Tau,
                    Spin = NextSigned() * 3.0f,
                    Lifetime = .22f + .19f * NextUnit(),
                    Opacity = Math.Clamp(0.14f + 0.10f * strength, 0.12f, 0.26f),
                    Solidity = 0.09f,
                    Drag = 4.2f,
                    GravityScale = .29f,
                    Seed = NextUnit() * 97f,
                    Kind = Kind.Mist
                });
            }

            int sprayN = Math.Clamp((int)MathF.Round(4f + strength * 5f), 4, 10);
            for (int k = 0; k < sprayN; k++)
            {
                float u = NextUnit();
                float r = 0.005f + 0.007f * u;
                Spawn(new Item
                {
                    Position = l.Position + tangent * (NextSigned() * rad * 0.75f) + normal * (0.012f + 0.025f * NextUnit()),
                    Velocity = tangent * (NextSigned() * (0.45f + strength * 0.70f)) + normal * (0.18f + strength * 0.30f * NextUnit()),
                    Radius = r,
                    Length = r * (1.35f + 0.65f * u),
                    Angle = NextUnit() * MathF.Tau,
                    Spin = NextSigned() * 9f,
                    Lifetime = 0.24f + 0.22f * NextUnit(),
                    Opacity = 0.36f + 0.24f * u,
                    Solidity = 0.38f,
                    Drag = 2.6f,
                    GravityScale = 0.85f,
                    Seed = NextUnit() * 97f,
                    Kind = Kind.Spray
                });
            }

            if (strength > 0.45f)
            {
                int crumbs = Math.Clamp((int)MathF.Round(2f + strength * 2.5f), 2, 5);
                for (int k = 0; k < crumbs; k++)
                {
                    float r = 0.007f + 0.007f * NextUnit();
                    Spawn(new Item
                    {
                        Position = l.Position + tangent * (NextSigned() * rad * 0.6f) + normal * 0.015f,
                        Velocity = tangent * (NextSigned() * (0.35f + strength * 0.45f)) + normal * (0.12f + strength * 0.22f * NextUnit()),
                        Radius = r,
                        Length = r * 1.2f,
                        Angle = NextUnit() * MathF.Tau,
                        Spin = NextSigned() * 8f,
                        Lifetime = 0.28f + 0.24f * NextUnit(),
                        Opacity = 0.74f,
                        Solidity = 0.72f,
                        Drag = 1.4f,
                        GravityScale = 1.0f,
                        Seed = NextUnit() * 97f,
                        Kind = Kind.Clod
                    });
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Vehicle Wheels, Tire Tread Releases & Mi-8 Rotor Outwash
    // -------------------------------------------------------------------------

    internal void RegisterArch(uint archKey, Vec2 center, float radius, Vec2 bodyVelocity, float snowLine = float.NaN, float hubX = float.NaN)
    {
        if (arches.Count == MaxArches && !arches.ContainsKey(archKey))
        {
            uint oldest = 0;
            double seen = double.PositiveInfinity;
            foreach (var entry in arches)
                if (entry.Value.SeenAt < seen) { oldest = entry.Key; seen = entry.Value.SeenAt; }
            arches.Remove(oldest);
        }
        arches[archKey] = new WheelArch { Center = center, Radius = radius, Velocity = bodyVelocity, SeenAt = Timing.TotalTime, SnowLine = snowLine, HubX = hubX };
    }

    internal bool TryTyreCover(SnowField field, ushort id, int axle, out float cover)
    {
        cover = 0;
        if (field == null || !arches.TryGetValue(((uint)id << 2) | (uint)axle, out var a) || Timing.TotalTime - a.SeenAt > .2 || !float.IsFinite(a.HubX + a.SnowLine)) return false;
        float bottom = a.SnowLine - SnowTuning.TyreCoverMetres;
        int i = field.FindCover(new(a.HubX,bottom),.45f);
        if (i < 0 || field.FrontMask[i] < .5f) return false;
        cover = field.FrontHeightAtX(i, a.HubX) - bottom;
        return true;
    }

    internal void SetDrawTyre(ushort id,int axle,Microsoft.Xna.Framework.Vector2 worldHub,float radius)
    {
        uint key=((uint)id<<2)|(uint)axle;
        if(!arches.TryGetValue(key,out var a))return;
        var local=(worldHub-WeatherMap.DrawFrame)/WeatherService.UnitsPerMetre;
        a.DrawRadius=radius/WeatherService.UnitsPerMetre; a.DrawBottom=new(local.X,local.Y-a.DrawRadius); arches[key]=a;
    }

    internal int WriteTyreLips(in WeatherRect view,Microsoft.Xna.Framework.Vector4[] lips)
    {
        int count=0; Array.Clear(lips);
        foreach (var pair in arches)
        {
            WheelArch a = pair.Value;
            if (a.DrawRadius<=0 || Timing.TotalTime-a.SeenAt>.2 || !float.IsFinite(a.SnowLine) || !view.Contains(a.DrawBottom.X,a.DrawBottom.Y))continue;
            lips[count++]=new(a.DrawBottom.X,a.DrawBottom.Y+SnowTuning.TyreCoverMetres,1f/a.DrawRadius,1f);
            if(count==lips.Length)break;
        }
        return count;
    }

    // A single emitter for contact powder and shedding. The fractional
    // budget belongs to the axle, so slow rolling is independent of FPS.
    internal void EmitWheel(Vec2 hub, float radius, Vec2 forward, Vec2 up, float depth, float compact,
        float slipRatio, float rim, float acceleration, float coating, float normalLoad, float dt,
        uint key, ref float residue, bool transferDust = false)
    {
        float speed = MathF.Abs(rim);
        if (!SnowTuning.EnableContactParticles || speed < .12f || dt <= 0) return;
        float slip = Math.Clamp((MathF.Abs(slipRatio) - .16f) / .72f, 0f, 1f);
        float spin = Math.Clamp(slip * 1.55f, 0, 1) * Math.Clamp(speed / .8f, 0f, 1f);
        float fast = Math.Clamp((speed - 1.2f) / 4.5f, 0f, 1f);
        float supply = depth > 0 ? Math.Clamp((depth + SnowTuning.TyreCoverMetres) / .10f, 0f, 1f)
            * Math.Clamp(normalLoad * 4f, .3f, 1f) * (1f - .28f * compact) : 0f;
        float shed = coating * Math.Clamp((speed * speed / radius + MathF.Abs(acceleration)) / 30f, 0, 1);
        // Density per metre of travel at crawl speed, then a continuous fan as slip builds.
        float rate = supply * (18f * MathF.Min(speed, 2f) + 170f * fast + 460f * spin) + 65f * shed;
        residue += dt * rate;
        int count = Math.Min(32, (int)residue);
        residue -= MathF.Floor(residue);
        Vec2 rear = -forward * MathF.Sign(rim);
        for (int i = 0; i < count; ++i)
        {
            // Angles measured from the downward radius towards the rear.
            float angle = .64f + .39f * NextUnit();
            (float sin, float cos) = MathF.SinCos(angle);
            Vec2 radial = rear * sin - up * cos;
            Vec2 tangent = rear * cos + up * sin;
            float launch = Math.Clamp(speed * .77f + 3.2f * spin, .38f, 7f) * (.56f + .52f * NextUnit());
            float pick = NextUnit();
            bool clod = pick < .10f + .19f * spin;
            bool dust = !clod && pick > .78f;
            if (dust && transferDust) continue; // fine fraction already emitted by Wake
            float r = clod ? .011f + .010f * NextUnit() : .004f + .005f * NextUnit();
            Spawn(new Item
            {
                Position = hub + radial * (radius + r),
                Velocity = tangent * launch + radial * (.09f * launch * NextUnit()),
                Radius = r, Length = r * (1f + .25f * NextUnit()),
                Angle = NextUnit() * MathF.Tau, Spin = NextSigned() * 14f,
                Lifetime = .20f + .28f * NextUnit() + .10f * fast,
                Opacity = dust ? .13f : .62f + .32f * NextUnit(),
                Solidity = clod ? .85f : dust ? .08f : .48f,
                Drag = clod ? .75f : dust ? 4f : 1.8f,
                GravityScale = clod ? 1f : dust ? .23f : .72f,
                ArchKey = key, ArchCeiling = hub.Y + radius * 1.15f,
                Seed = NextUnit() * 97f, Kind = clod ? Kind.Clod : Kind.Spray
            });
        }
    }

    internal void EmitRotorOutwash(
        Vec2 groundPoint, Vec2 tangent, Vec2 normal, float reachMetres, float outwashSpeed,
        float liftFactor, float compaction, float scaleDt)
    {
        const int MaxRotorParticles = 240;
        if (rotorCount >= MaxRotorParticles || liftFactor <= 0.03f || outwashSpeed <= 0.6f || reachMetres <= 0.3f) return;
        SnowField field = SnowRuntime.Field;
        float looseness = Math.Clamp(1.1f - compaction * 0.72f, 0.28f, 1f);
        float rate = Math.Clamp(liftFactor * looseness * outwashSpeed * 0.72f * scaleDt * 26f, 0f, 12f);
        int pairs = Math.Clamp((int)MathF.Floor(rate * 0.5f + NextUnit()), 0, 5);
        if (pairs == 0) return;

        float maxReach = MathF.Min(reachMetres, 10.5f);
        for (int p = 0; p < pairs && rotorCount + 2 <= MaxRotorParticles; p++)
        {
            float baseDist = (0.10f + 0.72f * NextUnit()) * maxReach;
            float baseSpd = MathF.Min(outwashSpeed, 16.0f) * (0.48f + 0.42f * NextUnit());
            float lip = Math.Clamp(baseDist / MathF.Max(0.25f, maxReach), 0f, 1f);
            float curl = lip * lip * (0.72f + 0.36f * NextUnit());
            bool isMist = NextUnit() < 0.52f + 0.14f * curl;

            // Emit strictly symmetric left/right pair around the rotor axis (zero-alloc)
            for (int side = 0; side < 2; side++)
            {
                float outSign = side == 0 ? 1f : -1f;
                float dist = baseDist * (0.90f + 0.20f * NextUnit());
                Vec2 pos = groundPoint + tangent * (outSign * dist) + normal * (0.08f + NextUnit() * 0.24f);
                // Strictly verify snow-covered deck underneath so no flat pancake overhangs platform edges
                if (field != null)
                {
                    if (!field.TopUnder(pos.X, pos.Y + 0.85f, 1.8f, out float topY, out int node) || field.HBack[node] < 0.025f)
                        continue;
                    pos = new Vec2(pos.X, topY + 0.08f + NextUnit() * 0.22f);
                }
                float spd = baseSpd * (0.90f + 0.20f * NextUnit());
                Vec2 vel = tangent * (outSign * spd * (1f - 0.36f * curl))
                    + normal * (0.55f + curl * 3.6f * liftFactor);

                float r = isMist
                    ? (0.14f + 0.16f * NextUnit())
                    : (0.015f + 0.018f * NextUnit());
                Spawn(new Item
                {
                    Position = pos,
                    Velocity = vel,
                    Radius = r,
                    Length = isMist
                        ? MathF.Min(0.96f, r * (2.4f + MathF.Min(1.5f, spd * 0.08f)))
                        : r * (1.85f + MathF.Min(1.3f, spd * 0.08f)),
                    Angle = NextUnit() * MathF.Tau,
                    Spin = outSign * -(1.6f + 2.4f * NextUnit()),
                    Lifetime = isMist ? (0.85f + NextUnit() * 0.65f) : (0.50f + NextUnit() * 0.42f),
                    Opacity = isMist
                        ? Math.Clamp(0.22f + 0.24f * liftFactor * looseness, 0.18f, 0.46f)
                        : Math.Clamp(0.62f + 0.28f * looseness, 0.54f, 0.88f),
                    Solidity = isMist ? 0.20f : 0.44f,
                    Drag = isMist ? 2.1f : 1.6f,
                    GravityScale = isMist ? 0.05f : 0.55f,
                    Seed = NextUnit() * 97f,
                    Kind = isMist ? Kind.Mist : Kind.Spray,
                    LegacyRotor = true
                });
            }
        }
    }

    // -------------------------------------------------------------------------
    // Physical Integration: Wind Advection, Drag, Wheel-Arch Deflection, Terrain Bounce & Shattering
    // -------------------------------------------------------------------------

    internal void Step(float dt, in WeatherState weather, SnowField snow, WeatherAirflow flow = null)
    {
        if (dt <= 0f || !float.IsFinite(dt)) return;
        float step = lastStep = MathF.Min(dt, .05f);
        Clock += step;
        Wake.Step(step, weather, snow, flow);
        if (Count == 0)
        {
            if (snow != null) ConsumeFieldDepressions(snow, in weather);
            return;
        }
        WeatherGrid grid = snow?.Topology?.Grid;
        WeatherGeometry geo = grid?.Geometry;
        double now = Timing.TotalTime;
        bool hasFlow = flow is { Placed: true };
        Vec2 flowCentre = hasFlow ? flow.Centre : default;

        for (int i = Count - 1; i >= 0; i--)
        {
            int slot = activeSlots[i];
            ref Item p = ref items[slot];
            p.Age += step;
            if (p.Age >= p.Lifetime)
            {
                RemoveAtActiveIndex(i);
                continue;
            }

            // Sample ambient + rotor airflow for realistic wind-reactive powder plumes
            float exposure = grid != null ? grid.ExposureAt(p.Position.X, p.Position.Y) : 1f;
            Vec2 airVel = weather.Wind * exposure;
            if (!p.LegacyRotor && hasFlow &&
                MathF.Abs(p.Position.X - flowCentre.X) < WeatherAirflow.Width * WeatherAirflow.Cell * .49f &&
                MathF.Abs(p.Position.Y - flowCentre.Y) < WeatherAirflow.Height * WeatherAirflow.Cell * .49f)
                airVel = flow.Sample(p.Position);
            else if (snow?.ExternalWind != null) airVel += snow.ExternalWind(p.Position);

            if (p.Kind is Kind.BootGrain or Kind.BootDust)
            {
                // In the near-surface boundary layer the free stream is shielded.
                airVel *= .11f + .18f * Math.Clamp(p.Age * 5f, 0, 1);
            }

            // Exponential aerodynamic drag toward local wind + gravity settling
            float decay = MathF.Exp(-p.Drag * step);
            Vec2 rel = p.Velocity - airVel;
            Vec2 newVel = airVel + rel * decay + new Vec2(0f, -SnowMaterial.Gravity * p.GravityScale * step);

            // Prevent rotor outwash from hanging as a flat sheet past helipad edges: curl down & dissipate off-deck
            if (p.LegacyRotor && snow != null && !snow.TopUnder(p.Position.X, p.Position.Y + 1.4f, 3.0f, out _, out _))
            {
                p.Age += step * 2.0f;
                newVel = new Vec2(newVel.X * MathF.Exp(-2.5f * step), newVel.Y - 2.6f * step);
            }

            // Soft swirling lift turbulence on Mist plumes (preserve sleek wind-stretched spindrift ribbons!)
            if (p.Kind == Kind.Mist)
            {
                bool isSpindrift = p.Length > p.Radius * 2.2f;
                if (isSpindrift)
                {
                    float aspect = p.Length / MathF.Max(0.005f, p.Radius);
                    p.Radius += step * 0.010f;
                    p.Length = p.Radius * aspect;
                    newVel = new Vec2(newVel.X, newVel.Y + MathF.Sin(p.Age * 6.5f + p.Seed) * 0.09f * step);
                }
                else
                {
                    p.Radius = MathF.Min(.45f, p.Radius + step * (.032f + .002f * weather.WindSpeed));
                    p.Length = p.Radius * 1.45f;
                    newVel = new Vec2(newVel.X, newVel.Y + MathF.Sin(p.Age * 5.2f + p.Seed) * 0.25f * step);
                }
            }
            else if (p.Kind == Kind.Sparkle)
            {
                newVel = new Vec2(newVel.X + MathF.Sin(p.Age * 7.5f + p.Seed) * 0.65f * step, newVel.Y);
            }

            Vec2 prevPos = p.Previous = p.Position;
            Vec2 nextPos = prevPos + (p.Velocity + newVel) * (0.5f * step);
            p.Angle += p.Spin * step;

            // Wheel-arch deflection for vehicle ejecta (shatters clods hitting the fender liner!)
            if (p.ArchKey != 0 && arches.TryGetValue(p.ArchKey, out WheelArch arch) && (now - arch.SeenAt) < 0.25)
            {
                Vec2 toP = nextPos - arch.Center;
                float distSq = toP.LengthSquared();
                // Only a crossing of the liner can deflect a grain. Once it
                // leaves below the fender it is free to follow its ballistic arc.
                Vec2 previous = prevPos - arch.Center + arch.Velocity * step;
                if (previous.LengthSquared() <= arch.Radius * arch.Radius && distSq > arch.Radius * arch.Radius &&
                    nextPos.Y > arch.Center.Y - arch.Radius * .2f && nextPos.Y <= p.ArchCeiling + .15f)
                {
                    float dist = MathF.Sqrt(distSq);
                    Vec2 inward = -toP / MathF.Max(0.05f, dist);
                    float impactSpd = -Vec2.Dot(newVel - arch.Velocity, inward);
                    if (impactSpd > 0.2f)
                    {
                        nextPos = arch.Center - inward * (arch.Radius * 0.98f);
                        newVel += inward * (impactSpd * 1.15f);
                        newVel *= 0.65f;
                        if (p.Kind == Kind.Clod && p.ShattersLeft > 0 && impactSpd > 2.2f)
                        {
                            Item parent = p;
                            RemoveAtActiveIndex(i);
                            ShatterClod(in parent, nextPos, inward, impactSpd);
                            continue;
                        }
                    }
                }
            }

            // Solid terrain / wall reaction: snow clods NEVER roll or slide across surfaces!
            if (geo != null && geo.SnowImpact(prevPos, nextPos, out float hitT, out Vec2 normal))
            {
                Vec2 hitPos = prevPos + (nextPos - prevPos) * hitT + normal * 0.008f;
                float impactSpd = -Vec2.Dot(newVel, normal);
                if (p.Kind == Kind.Mist)
                {
                    // Soft powder cloud gently rolls/dissipates along walls/floor
                    newVel = (newVel - normal * MathF.Min(0f, Vec2.Dot(newVel, normal))) * 0.65f + normal * 0.08f;
                    nextPos = hitPos;
                }
                else
                {
                    // Clods and spray arrest immediately on impact, crumbling into a subtle micro-puff of dust
                    bool puff = p.ArchKey == 0 && p.Kind == Kind.Clod && impactSpd > 0.55f;
                    Item parent = p;
                    RemoveAtActiveIndex(i);
                    if (puff) SpawnImpactPuff(in parent, hitPos, normal, impactSpd);
                    continue;
                }
            }
            else if (snow != null && newVel.Y <= 0.05f && HitSurface(snow, in p, prevPos, nextPos, out float surfaceY))
            {
                if (p.Kind != Kind.Mist)
                {
                    // Clods & spray embed instantly into snowpack — ZERO rolling pebbles on snow!
                    bool puff = p.ArchKey == 0 && p.Kind == Kind.Clod && MathF.Abs(newVel.Y) > 0.45f;
                    Item parent = p;
                    RemoveAtActiveIndex(i);
                    if (puff) SpawnImpactPuff(in parent, new Vec2(nextPos.X, surfaceY + .008f), Vec2.UnitY, MathF.Abs(newVel.Y));
                    continue;
                }
                newVel = new Vec2(newVel.X * 0.82f, MathF.Max(0.04f, -newVel.Y * 0.16f));
                if (!p.LegacyRotor) nextPos = new Vec2(nextPos.X, surfaceY + .006f);
            }

            p.Position = nextPos;
            p.Velocity = newVel;
        }
        Revision++;
        if (snow != null) ConsumeFieldDepressions(snow, in weather);
    }

    private static bool HitSurface(SnowField snow, in Item p, Vec2 from, Vec2 to, out float height)
    {
        height = to.Y;
        if (p.LegacyRotor) return p.Age > .06f && snow.InSnow(to);
        if (p.Age <= .04f || to.Y >= from.Y) return false;
        if (snow.TopUnder(to.X, from.Y + 0.012f, from.Y - to.Y + 0.03f, out float topY, out _) && to.Y <= topY)
        {
            height = topY;
            return true;
        }
        return false;
    }

    private void SpawnImpactPuff(in Item parent, Vec2 pos, Vec2 normal, float impactSpeed)
    {
        Vec2 tangent = new(normal.Y, -normal.X);
        float r = Math.Clamp(parent.Radius * 2.2f, 0.024f, 0.055f);
        Spawn(new Item
        {
            Position = pos + normal * 0.012f,
            Velocity = normal * (0.14f + MathF.Min(0.35f, impactSpeed * 0.08f)) + tangent * NextSigned() * 0.28f,
            Radius = r,
            Length = r * 1.35f,
            Angle = NextUnit() * MathF.Tau,
            Spin = NextSigned() * 2.5f,
            Lifetime = 0.26f + NextUnit() * 0.24f,
            Opacity = Math.Clamp(0.11f + impactSpeed * 0.03f, 0.10f, 0.20f),
            Solidity = 0.08f,
            Drag = 5.2f,
            GravityScale = 0.04f,
            Stain = parent.Stain,
            Seed = NextUnit() * 97f,
            Kind = Kind.Mist
        });
    }

    private void ShatterClod(in Item parent, Vec2 pos, Vec2 normal, float impactSpeed)
    {
        Vec2 tangent = new(normal.Y, -normal.X);
        int shards = parent.Radius > 0.025f ? 3 : 2;
        for (int k = 0; k < shards; k++)
        {
            float side = (k - (shards - 1) * 0.5f) * 0.85f + NextSigned() * 0.35f;
            float r = MathF.Max(0.009f, parent.Radius * (0.48f + 0.18f * NextUnit()));
            Spawn(new Item
            {
                Position = pos + tangent * (side * 0.02f) + normal * 0.01f,
                Velocity = tangent * (side * (0.5f + impactSpeed * 0.32f)) + normal * (0.35f + impactSpeed * 0.24f * NextUnit()),
                Radius = r,
                Length = r * 1.2f,
                Angle = NextUnit() * MathF.Tau,
                Spin = NextSigned() * 12f,
                Lifetime = 0.28f + NextUnit() * 0.32f,
                Opacity = parent.Opacity * 0.88f,
                Solidity = parent.Solidity * 0.85f,
                Drag = 1.4f,
                GravityScale = 0.95f,

                Seed = NextUnit() * 97f,
                Kind = Kind.Spray,
                ShattersLeft = 0
            });
        }
        if (parent.Solidity < .8f)
        {
            Spawn(new Item
            {
                Position = pos + normal * 0.02f,
                Velocity = normal * (0.25f + impactSpeed * 0.12f) + tangent * NextSigned() * 0.45f,
                Radius = parent.Radius * 2.4f,
                Length = parent.Radius * 3.0f,
                Lifetime = 0.45f + NextUnit() * 0.45f,
                Opacity = 0.28f,
                Solidity = 0.10f,
                Drag = 4.2f,
                GravityScale = 0.06f,
                Seed = NextUnit() * 97f,
                Kind = Kind.Mist
            });
        }
    }
}
