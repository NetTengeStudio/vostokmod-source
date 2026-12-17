using System;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

// Optical tracers only. Neither selecting an image nor sampling a roof
// transports material; authoritative mass lives in SnowFlights/SnowField.
public sealed class WeatherParticles : IDisposable
{
    public const int DrawBudget = 20480;
    public const float MaximumDriftHeight = SnowPhysics.SuspensionCeiling, SuspendedShare = .38f;
    public const float MeanDiameter = SnowVolume.MeanDiameter, MaximumDiameter = SnowVolume.MaximumDiameter;
    private const double StepSeconds = 1.0 / 60;
    private readonly SnowVolume volume;
    private readonly SurfaceBank drift;
    private readonly uint seed;
    private readonly Func<Vec2, float> surfaceExposure;
    private SnowField surface;
    private double driftRemainder;

    // Roof grains are finite real trajectories with a support claim. The
    // camera is not an emitter. Never move a grain from one roof to another
    // by wrapping X. A bounded slot may start a NEW, initially transparent
    // life only after the previous grain left support or faded completely.
    private sealed class SurfaceBank
    {
        internal readonly double[] X, Y, Vx, Vy, Floor, Height, Up;
        internal readonly float[] Quantile, Diameter, Alpha, Retry;
        internal readonly uint[] Attempt, Generation;
        internal readonly int[] Chain, Node;
        internal readonly bool[] Suspended;
        internal int Length => X.Length;

        internal SurfaceBank(int count)
        {
            X = new double[count]; Y = new double[count]; Vx = new double[count]; Vy = new double[count];
            Floor = new double[count]; Height = new double[count]; Up = new double[count];
            Quantile = new float[count]; Diameter = new float[count]; Alpha = new float[count]; Retry = new float[count];
            Attempt = new uint[count]; Generation = new uint[count];
            Chain = new int[count]; Node = new int[count]; Suspended = new bool[count];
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
        this.seed = seed; surfaceExposure = SampleExposure;
        drift = new SurfaceBank(Math.Min(768, capacity / 12));
        volume = new SnowVolume(capacity - drift.Length, seed);
        for (int i = 0; i < drift.Length; i++)
        {
            uint h = WeatherNoise.Hash(seed ^ unchecked((uint)i * 2654435761u));
            drift.Quantile[i] = WeatherNoise.Unit(h ^ 0x7f4a7c15u);
            drift.Suspended[i] = WeatherNoise.Unit(h ^ 0x632be5abu) < SuspendedShare;
            drift.Diameter[i] = DiameterOf(seed ^ 0xa511e9b3u, i) * (drift.Suspended[i] ? .006f : .012f);
        }
    }

    public static float DriftHeight(float wind) => SnowPhysics.HopHeight(wind);
    public static float DiameterOf(uint seed, int i) => SnowVolume.DiameterOf(seed, i);
    internal void SetOrigin(double x, double y) => volume.SetOrigin(x, y);

    // time may be corrected by the server; only dt drives motion.
    public void Step(in WeatherState state, double time, float dt, int active, in WeatherRect view, SnowField snow, WeatherAirflow air) =>
        Frame(state, dt, active, view, snow, air);

    internal void Frame(in WeatherState state, float dt, int active, in WeatherRect view, SnowField snow, WeatherAirflow air)
    {
        if (disposed) throw new ObjectDisposedException(nameof(WeatherParticles));
        if (snow == null) throw new ArgumentNullException(nameof(snow));
        if (!float.IsFinite(dt) || dt < 0 || dt > 1f) throw new ArgumentOutOfRangeException(nameof(dt));
        if (!Valid(view)) throw new ArgumentOutOfRangeException(nameof(view));

        if (!ReferenceEquals(surface, snow)) Rebind(snow);
        int limit = Math.Clamp(active, 0, Capacity);
        int reserve = limit * drift.Length / Capacity;
        volume.Advance(state, dt, limit - reserve, view, air);
        driftRemainder += dt;
        while (driftRemainder + 1e-10 >= StepSeconds)
        {
            driftRemainder = Math.Max(0, driftRemainder - StepSeconds);
            AdvectSurface(state, air);
        }
    }

    internal void Present(float interpolationSeconds) => volume.Present(interpolationSeconds);

    private static bool Valid(in WeatherRect view) => view.Right > view.Left && view.Top > view.Bottom &&
        float.IsFinite(view.Right - view.Left) && float.IsFinite(view.Top - view.Bottom);

    private static int Support(SnowField field, int chain, float x)
    {
        SnowTopology topo = field.Topology;
        if ((uint)chain >= (uint)topo.Chains.Length) return -1;
        ref readonly SnowChain ch = ref topo.Chains[chain];
        if (x < ch.Bounds.Left || x > ch.Bounds.Right) return -1;
        int n = ch.NodeStart + topo.BinarySearchChainX(in ch, x);
        ref readonly var node = ref topo.Nodes[n];
        return x >= node.LeftX - .0001f && x <= node.RightX + .0001f && field.Supported(n) ? n : -1;
    }

    private void Rebind(SnowField next)
    {
        var old = surface;
        surface = next;
        if (old == null || ReferenceEquals(old.Topology, next.Topology) || old.Topology.SameSupports(next.Topology)) return;
        // Topology epoch change. Follow the actual fixture and face, never a
        // new chain that merely shares an old integer index or horizontal X.
        Span<int> hits = stackalloc int[64];
        for (int i = 0; i < drift.Length; i++)
        {
            if (drift.Chain[i] < 0) continue;
            ref readonly var before = ref old.Topology.Nodes[drift.Node[i]];
            ulong supportId = old.Grid.Geometry.SnowSurfaceId(before.Shape);
            int owner = old.Grid.Geometry.SnowOwner(before.Shape);
            float x = (float)(drift.X[i] - volume.OriginX);
            int count = next.Topology.QueryChainsX(x, x, hits), candidate = -1;
            for (int h = 0; h < count; ++h)
            {
                int n = Support(next, hits[h], x);
                if (n < 0) continue;
                ref readonly var after = ref next.Topology.Nodes[n];
                if (after.Flags != before.Flags || next.Grid.Geometry.SnowSurfaceId(after.Shape) != supportId ||
                    next.Grid.Geometry.SnowOwner(after.Shape) != owner || MathF.Abs(after.Slope-before.Slope) > .01f ||
                    Math.Abs(volume.OriginY + next.TopAt(n, x, true) - drift.Floor[i]) > .012) continue;
                if (candidate >= 0) { candidate = -1; break; } // ambiguous provenance
                candidate = n;
            }
            if (candidate < 0) Retire(i);
            else { drift.Node[i] = candidate; drift.Chain[i] = next.Topology.Nodes[candidate].ChainId; }
        }
    }

    private void Retire(int i)
    {
        drift.Chain[i] = -1; drift.Alpha[i] = 0;
        drift.Retry[i] = .08f + .19f * drift.Quantile[i];
    }

    // Uniform node arc samples, independent of observer, quality tier and view.
    private void TryEmit(int i)
    {
        if (surface.Count == 0) return;
        uint key = seed ^ unchecked((uint)i * 2654435761u + 747796405u * ++drift.Attempt[i]);
        int n = (int)(WeatherNoise.Hash(key) * (ulong)surface.Count >> 32);
        ref readonly var node = ref surface.Topology.Nodes[n];
        float x = node.LeftX + node.Width * WeatherNoise.Unit(key ^ 0x7f4a7c15);
        if (!surface.Supported(n) || surface.AirborneFraction(n) <= .002f) { Retire(i); return; }
        drift.Chain[i] = node.ChainId; drift.Node[i] = n;
        drift.X[i] = volume.OriginX + x;
        drift.Y[i] = (drift.Floor[i] = volume.OriginY + surface.TopAt(n, x, true)) + .004;
        drift.Vx[i] = drift.Vy[i] = drift.Height[i] = drift.Up[i] = 0;
        drift.Alpha[i] = 0;
        ++drift.Generation[i];
    }

    private void AdvectSurface(in WeatherState state, WeatherAirflow air)
    {
        const double tau = .09;
        double decay = Math.Exp(-StepSeconds / tau);
        for (int i = 0; i < drift.Length; ++i)
        {
            if (drift.Chain[i] < 0)
            {
                drift.Retry[i] -= (float)StepSeconds;
                if (drift.Retry[i] <= 0) TryEmit(i);
                if (drift.Chain[i] < 0) continue;
            }
            double x0 = drift.X[i], y0 = drift.Y[i], vx = drift.Vx[i];
            float localX = (float)(x0 - volume.OriginX), localY = (float)(y0 - volume.OriginY);
            Vec2 wind = air?.Sample(new Vec2(localX, localY)) ?? state.Wind;
            double target = wind.X * (drift.Suspended[i] ? 1 : .85);
            double x = x0 + target * StepSeconds + (vx-target) * tau * (1-decay);
            localX = (float)(x - volume.OriginX);
            int n = Support(surface, drift.Chain[i], localX);
            if (n < 0) { Retire(i); continue; }
            double floor = volume.OriginY + surface.TopAt(n, localX, true);
            // A discontinuity in a face is the end of this plume; don't snap
            // across a step or transfer its height to another deck.
            if (Math.Abs(floor - drift.Floor[i]) > .12 + SnowTopology.MaxSlope * Math.Abs(x-x0))
            { Retire(i); continue; }
            float weight = surface.AirborneFraction(n);
            drift.Alpha[i] += (weight - drift.Alpha[i]) * (float)(1 - decay);
            if (weight <= .002f && drift.Alpha[i] < .003f) { Retire(i); continue; }
            double height = drift.Height[i], up = drift.Up[i];
            if (drift.Suspended[i])
                height += (SnowPhysics.SuspendedHeight(wind.X, drift.Quantile[i]) - height) * (1 - decay);
            else
            {
                const double gravity = SnowPhysics.Gravity;
                double hit = (up + Math.Sqrt(up*up + 2*gravity*Math.Max(height, 0))) / gravity;
                double t = StepSeconds;
                if (hit <= t)
                {
                    t -= hit; height = 0;
                    up = Math.Sqrt(2*gravity*Math.Max(.001, DriftHeight(wind.X)*(.5 + drift.Quantile[i])));
                }
                height = Math.Max(0, height + up*t - .5*gravity*t*t);
                up -= gravity*t;
            }
            drift.X[i] = x; drift.Y[i] = floor + .004 + height;
            drift.Vx[i] = target + (vx-target) * decay;
            drift.Vy[i] = (drift.Y[i] - y0) / StepSeconds;
            drift.Up[i] = up; drift.Height[i] = height;
            drift.Node[i] = n; drift.Floor[i] = floor;
        }
    }

    public int Collect(in WeatherState state, in WeatherRect view, int active, Span<SnowParticle> output) =>
        Collect(state, view, active, output, volume.OriginX, volume.OriginY);

    internal int Collect(in WeatherState state, in WeatherRect view, int active, Span<SnowParticle> output,
        double drawOriginX, double drawOriginY)
    {
        if (disposed || surface == null || output.IsEmpty || active <= 0 || !Valid(view)) return 0;
        int limit = Math.Min(output.Length, Math.Min(active, Capacity));
        int reserved = limit * drift.Length / Capacity;
        int written = volume.Collect(view, output[..(limit - reserved)], drawOriginX, drawOriginY, surfaceExposure);

        float hw = (view.Right - view.Left) * .5f, hh = (view.Top - view.Bottom) * .5f;
        Vec2 centre = new(view.Left + hw, view.Bottom + hh);
        float feather = MathF.Max(.001f, .08f*MathF.Min(hw, hh));
        double lead = volume.Interpolation;
        float need = drift.Length * volume.BudgetFraction;
        for (int i = 0; i < drift.Length && i < need && written < limit; i++)
        {
            if (drift.Chain[i] < 0 || drift.Alpha[i] <= .003f) continue;
            double wx = drift.X[i] + drift.Vx[i]*lead, wy = drift.Y[i] + drift.Vy[i]*lead;
            Vec2 point = new((float)(wx - drawOriginX), (float)(wy - drawOriginY));
            int ground = Support(surface, drift.Chain[i], point.X);
            if (ground < 0 || point.Y < surface.TopAt(ground, point.X, true)) continue;
            Vec2 relative = point - centre;
            float edge = MathF.Min(hw-MathF.Abs(relative.X), hh-MathF.Abs(relative.Y));
            float alpha = WeatherNoise.Smooth(edge/feather) * drift.Alpha[i] *
                WeatherNoise.Smooth((need-i)/MathF.Max(1f, .12f*need));
            if (alpha <= .003f) continue;
            alpha *= Exposure(surface, point) * (.78f + .22f * state.Drifting);
            if (alpha <= .003f) continue;
            Vec2 trail = new((float)(drift.Vx[i]*SnowVolume.Shutter), (float)(drift.Vy[i]*SnowVolume.Shutter));
            output[written++] = new SnowParticle {
                Slot = volume.Capacity + i, StableId = unchecked((long)(0x8000000000000000UL | ((ulong)(uint)i << 32) | drift.Generation[i])),
                WorldX = wx, WorldY = wy, WorldVx = drift.Vx[i], WorldVy = drift.Vy[i],
                Position = point, Previous = point - trail, ShutterVector = trail, Relative = relative,
                Size = drift.Diameter[i], Alpha = MathF.Min(.88f, alpha),
                Layer = 2, Variant = (byte)(6 + (i & 1))
            };
        }
        return written;
    }

    private float SampleExposure(Vec2 p) => Exposure(surface, p);

    internal static float Exposure(SnowField surface, Vec2 world)
    {
        if (surface == null) return 0;
        float air = SnowPhysics.Permeability(surface.Grid, world);
        return air > .002f && !surface.InSnow(world) ? air : 0;
    }

    public void Dispose() { surface = null; disposed = true; }
}
