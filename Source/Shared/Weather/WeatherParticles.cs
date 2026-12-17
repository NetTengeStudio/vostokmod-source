using System;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

// Round-owned presentation pool. No reference is kept to a spawn point,
// no lifetime clocks rewind positions and none of these particles deposit.
public sealed class WeatherParticles : IDisposable
{
    public const int DrawBudget = 20480;
    public const float MaximumDriftHeight = SnowPhysics.SuspensionCeiling, SuspendedShare = .38f;
    public const float MeanDiameter = SnowVolume.MeanDiameter, MaximumDiameter = SnowVolume.MaximumDiameter;
    private const float StepSeconds = 1f / 60f;
    private readonly SnowVolume volume;
    private readonly SurfaceBank drift;
    private SnowField surface;
    private double driftRemainder;

    // A view change can reproject a sample but must never copy the previous
    // support height onto another roof, another slope or open air.
    private sealed class SurfaceBank
    {
        internal readonly double[] Travel;
        internal readonly float[] Origin, Height, Floor, Speed, Up, Quantile, Diameter, Alpha;
        internal readonly int[] Chain;
        internal readonly bool[] Suspended;
        internal int Length => Travel.Length;

        internal SurfaceBank(int count)
        {
            Travel = new double[count];
            Origin = new float[count]; Height = new float[count]; Floor = new float[count];
            Speed = new float[count]; Up = new float[count]; Quantile = new float[count];
            Diameter = new float[count]; Alpha = new float[count];
            Chain = new int[count]; Suspended = new bool[count];
            Array.Fill(Chain, -1);
        }
    }

    private bool disposed;
    internal SnowWindTile Gusts => volume.Gusts;
    public int Capacity => volume.Capacity + drift.Length;
    internal double PresentationTime => volume.Time;
    internal double WindTravel => volume.WindX;
    internal double VerticalTravel => volume.WindY;

    public WeatherParticles(int capacity, uint seed)
    {
        if (capacity <= 0 || capacity > DrawBudget) throw new ArgumentOutOfRangeException(nameof(capacity));
        drift = new SurfaceBank(Math.Min(768, capacity / 12));
        volume = new SnowVolume(capacity - drift.Length, seed);
        for (int i = 0; i < drift.Length; i++)
        {
            uint h = WeatherNoise.Hash(seed ^ unchecked((uint)i * 2654435761u));
            drift.Origin[i] = WeatherNoise.Unit(h);
            drift.Quantile[i] = WeatherNoise.Unit(h ^ 0x7f4a7c15u);
            drift.Suspended[i] = WeatherNoise.Unit(h ^ 0x632be5abu) < SuspendedShare;
            drift.Diameter[i] = DiameterOf(seed ^ 0xa511e9b3u, i) * (drift.Suspended[i] ? .006f : .012f);
        }
    }

    public static float DriftHeight(float wind) => SnowPhysics.HopHeight(wind);
    public static float DiameterOf(uint seed, int i) => SnowVolume.DiameterOf(seed, i);

    // Keep the public clock-bearing entry point for external consumers. Its
    // time parameter can be corrected by the server, so only dt drives motion.
    public void Step(in WeatherState state, double time, float dt, int active, in WeatherRect view, SnowField snow, WeatherAirflow air) =>
        Frame(state, dt, active, view, snow, air);

    internal void Frame(in WeatherState state, float dt, int active, in WeatherRect view, SnowField snow, WeatherAirflow air)
    {
        if (disposed) throw new ObjectDisposedException(nameof(WeatherParticles));
        if (snow == null) throw new ArgumentNullException(nameof(snow));
        if (!float.IsFinite(dt) || dt < 0 || dt > 1f) throw new ArgumentOutOfRangeException(nameof(dt));
        if (!Valid(view)) throw new ArgumentOutOfRangeException(nameof(view));

        if (!ReferenceEquals(surface, snow))
        {
            Array.Fill(drift.Chain, -1);
            Array.Clear(drift.Alpha);
            surface = snow;
        }
        int limit = Math.Clamp(active, 0, Capacity);
        int reserve = limit * drift.Length / Capacity;
        volume.Advance(state, dt, limit - reserve, view, air);
        driftRemainder += dt;
        while (driftRemainder + 1e-10 >= 1.0 / 60)
        {
            driftRemainder = Math.Max(0, driftRemainder - 1.0 / 60);
            AdvectSurface(state, view, air, reserve);
        }
    }

    internal void Present(float interpolationSeconds) => volume.Present(interpolationSeconds);

    private static bool Valid(in WeatherRect view) => view.Right > view.Left && view.Top > view.Bottom &&
        float.IsFinite(view.Right - view.Left) && float.IsFinite(view.Top - view.Bottom);

    private float LocalX(int i, in SnowVolume.Band band, float lead) =>
        SnowVolume.Band.Wrap(drift.Origin[i] * band.Width + drift.Travel[i] + drift.Speed[i] * lead - band.Centre.X, band.Width);

    private int Support(int chain, float x)
    {
        SnowTopology topology = surface.Topology;
        if ((uint)chain >= (uint)topology.Chains.Length) return -1;
        ref readonly SnowChain ch = ref topology.Chains[chain];
        if (x < ch.Bounds.Left || x > ch.Bounds.Right) return -1;
        int id = ch.NodeStart + topology.BinarySearchChainX(in ch, x);
        ref readonly SnowTopologyNode node = ref topology.Nodes[id];
        return x >= node.LeftX - .0001f && x <= node.RightX + .0001f && surface.Supported(id) ? id : -1;
    }

    private int SelectDeck(float x, float quantile, in WeatherRect view)
    {
        Span<int> hits = stackalloc int[64];
        int n = surface.Topology.QueryChainsX(x, x, hits);
        int start = (int)(quantile * n);
        for (int k = 0; k < n; k++)
        {
            int id = Support(hits[(start + k) % n], x);
            if (id < 0 || surface.AirborneFraction(id) <= .002f) continue;
            float top = surface.TopAt(id, x, includePrediction: true);
            if (top >= view.Bottom - MaximumDriftHeight && top <= view.Top) return id;
        }
        return -1;
    }

    private void AdvectSurface(in WeatherState state, in WeatherRect view, WeatherAirflow air, int limit)
    {
        SnowVolume.Band even = new(view, 0), odd = new(view, 1);
        float falloff = MathF.Exp(-StepSeconds / .09f);
        bool inRange = surface.Grid.Bounds.Overlaps(view);
        for (int i = 0; i < drift.Length; i++)
        {
            ref readonly SnowVolume.Band band = ref ((i & 1) == 0 ? ref even : ref odd);
            if (i >= limit || band.Weight == 0 || !inRange)
            {
                drift.Alpha[i] *= falloff;
                if (drift.Alpha[i] < .003f) drift.Chain[i] = -1;
                continue;
            }

            float x = band.Centre.X + LocalX(i, band, 0);
            bool bound = drift.Chain[i] >= 0;
            int ground = bound ? Support(drift.Chain[i], x) : SelectDeck(x, drift.Quantile[i], view);
            float weight = ground < 0 ? 0 : surface.AirborneFraction(ground);
            float floor = weight <= .002f ? 0 : surface.TopAt(ground, x, includePrediction: true);
            if (weight <= .002f || floor < view.Bottom - MaximumDriftHeight || floor > view.Top ||
                (bound && MathF.Abs(floor - drift.Floor[i]) > .12f + MathF.Abs(drift.Speed[i]) * StepSeconds))
            {
                // A free eave has no supporting plume. Don't drag a frozen
                // horizontal ribbon off the edge while waiting for a fade.
                drift.Alpha[i] *= falloff;
                if (drift.Alpha[i] < .003f) drift.Chain[i] = -1;
                drift.Speed[i] += (state.Wind.X - drift.Speed[i]) * (1f - falloff);
                drift.Travel[i] += drift.Speed[i] * StepSeconds;
                continue;
            }

            if (!bound)
            {
                drift.Chain[i] = surface.Topology.Nodes[ground].ChainId;
                drift.Height[i] = drift.Up[i] = 0;
            }
            drift.Floor[i] = floor;
            Vec2 wind = air?.Sample(new Vec2(x, floor + MathF.Max(.08f, drift.Height[i]))) ?? state.Wind;
            float target = wind.X * (drift.Suspended[i] ? 1f : .85f);
            float delta = drift.Speed[i] - target;
            drift.Travel[i] += target * StepSeconds + .09f * (1 - falloff) * delta;
            drift.Speed[i] = target + falloff * delta;
            drift.Alpha[i] += (weight - drift.Alpha[i]) * (1f - falloff);
            if (drift.Suspended[i])
            {
                float height = SnowPhysics.SuspendedHeight(wind.X, drift.Quantile[i]);
                drift.Height[i] += (height - drift.Height[i]) * (1f - falloff);
                continue;
            }

            // Integrate the remaining part of a saltation hop after impact.
            const float g = SnowPhysics.Gravity;
            float up = drift.Up[i];
            float hit = (up + MathF.Sqrt(up * up + 2f * g * MathF.Max(drift.Height[i], 0))) / g;
            float t = StepSeconds;
            if (hit <= t)
            {
                t -= hit;
                float height = DriftHeight(wind.X) * (.5f + drift.Quantile[i]);
                drift.Height[i] = 0;
                up = MathF.Sqrt(2 * g * MathF.Max(height, .001f));
            }
            drift.Height[i] = MathF.Max(0, drift.Height[i] + up * t - .5f * g * t * t);
            drift.Up[i] = up - g * t;
        }
    }

    public int Collect(in WeatherState state, in WeatherRect view, int active, Span<SnowParticle> output)
    {
        if (disposed || surface == null || output.IsEmpty || active <= 0 || !Valid(view)) return 0;
        int limit = Math.Min(output.Length, Math.Min(active, Capacity));
        int reserved = limit * drift.Length / Capacity;
        int n = volume.Collect(view, output[..(limit - reserved)]);
        int written = 0;
        for (int i = 0; i < n; i++)
        {
            SnowParticle p = output[i];
            p.Alpha *= Exposure(p.Position);
            if (p.Alpha > .003f) output[written++] = p;
        }

        SnowVolume.Band even = new(view, 0), odd = new(view, 1);
        for (int i = 0; i < drift.Length && written < limit; i++)
        {
            if (drift.Chain[i] < 0 || drift.Alpha[i] <= .003f) continue;
            ref readonly SnowVolume.Band band = ref ((i & 1) == 0 ? ref even : ref odd);
            float lead = volume.Interpolation;
            float dx = LocalX(i, band, lead);
            float x = band.Centre.X + dx;
            int ground = Support(drift.Chain[i], x);
            if (ground < 0 || surface.AirborneFraction(ground) <= .002f) continue;
            float floor = surface.TopAt(ground, x, includePrediction: true);
            if (MathF.Abs(floor - drift.Floor[i]) > .12f + MathF.Abs(drift.Speed[i]) * (StepSeconds + lead)) continue;
            float height = .004f + MathF.Max(0, drift.Height[i] + (drift.Suspended[i] ? 0 :
                drift.Up[i] * lead - .5f * SnowPhysics.Gravity * lead * lead));
            Vec2 point = new(x, floor + height);
            float alpha = band.Weight * band.Fade(point, view) * drift.Alpha[i];
            if (alpha <= .003f) continue;
            alpha *= Exposure(point) * (.78f + .22f * state.Drifting);
            if (alpha <= .003f) continue;
            float slope = surface.Topology.Nodes[ground].Slope;
            Vec2 trail = new Vec2(drift.Speed[i], drift.Up[i] + drift.Speed[i] * slope) * SnowVolume.Shutter;
            output[written++] = new SnowParticle {
                Slot = volume.Capacity + i, Position = point, Previous = point - trail, ShutterVector = trail,
                Relative = new Vec2(dx, floor - band.Centre.Y + height),
                Size = drift.Diameter[i], Alpha = MathF.Min(.88f, alpha),
                Layer = 2, Variant = (byte)(6 + (i & 1))
            };
        }
        return written;
    }

    private float Exposure(Vec2 world) => Exposure(surface, world);

    internal static float Exposure(SnowField surface, Vec2 world)
    {
        if (surface == null) return 0;
        WeatherGrid grid = surface.Grid;
        int at = grid.Index(world.X, world.Y);
        if (at < 0) return world.Y >= grid.Bounds.Bottom - 40f ? 1f : 0f;
        if (grid.Wall(at) || grid.ExposureShown(at) <= .002f || surface.InSnow(world)) return 0f;
        float exposure = grid.ExposureSmoothShown(world.X, world.Y);
        // Keep sheltered interiors distinct even when air flows through
        // an opening. Exact polygon testing also catches sub-grid walls.
        if (exposure <= .002f || !grid.SegmentClear(world, world)) return 0f;
        return grid.IsInterior(at) ? exposure * .16f : exposure;
    }

    public void Dispose()
    {
        surface = null;
        disposed = true;
    }
}
