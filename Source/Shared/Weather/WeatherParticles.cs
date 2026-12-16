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
    private readonly DriftGrain[] drift;
    private SnowField surface;
    private double driftRemainder;
    private bool disposed;

    private struct DriftGrain
    {
        internal double Travel;
        internal float Origin, Height, Floor, Speed, Up, Quantile, Diameter, Alpha;
        internal bool Suspended, Bound;
    }

    public int Capacity => volume.Capacity + drift.Length;
    internal double PresentationTime => volume.Time;
    internal double WindTravel => volume.WindX;
    internal double VerticalTravel => volume.WindY;

    public WeatherParticles(int capacity, uint seed)
    {
        if (capacity <= 0 || capacity > DrawBudget) throw new ArgumentOutOfRangeException(nameof(capacity));
        drift = new DriftGrain[Math.Min(768, capacity / 12)];
        volume = new SnowVolume(capacity - drift.Length, seed);
        for (int i = 0; i < drift.Length; i++)
        {
            uint h = WeatherNoise.Hash(seed ^ unchecked((uint)i * 2654435761u));
            ref DriftGrain p = ref drift[i];
            p.Origin = WeatherNoise.Unit(h);
            p.Quantile = WeatherNoise.Unit(h ^ 0x7f4a7c15u);
            p.Suspended = WeatherNoise.Unit(h ^ 0x632be5abu) < SuspendedShare;
            p.Diameter = DiameterOf(seed ^ 0xa511e9b3u, i) * (p.Suspended ? .006f : .012f);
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

        surface = snow;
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

    private static float ProjectX(in DriftGrain p, in SnowVolume.Band band, float lead) =>
        band.Centre.X + SnowVolume.Band.Wrap(p.Origin * band.Width + p.Travel + p.Speed * lead - band.Centre.X, band.Width);

    private void AdvectSurface(in WeatherState state, in WeatherRect view, WeatherAirflow air, int limit)
    {
        SnowVolume.Band even = new(view, 0), odd = new(view, 1);
        float search = .5f * (view.Top - view.Bottom) + MaximumDriftHeight + surface.MaximumDepth;
        float falloff = MathF.Exp(-StepSeconds / .09f);
        for (int i = 0; i < drift.Length; i++)
        {
            ref DriftGrain p = ref drift[i];
            ref readonly SnowVolume.Band band = ref ((i & 1) == 0 ? ref even : ref odd);
            if (i >= limit || band.Weight == 0 || !surface.Grid.Bounds.Overlaps(view))
            {
                p.Alpha *= falloff;
                continue;
            }

            // Follow an actual supporting surface, not a phase modulus tied
            // to a column. Crossing a discontinuity retires the old image
            // before attaching it to a new deck.
            float x = ProjectX(p, band, 0);
            float probe = p.Bound ? p.Floor : band.Centre.Y;
            int ground = surface.FindGround(new Vec2(x, probe), search, search);
            float weight = ground < 0 ? 0 : surface.AirborneFraction(ground);
            float floor = weight <= .002f ? 0 : surface.TopAt(ground, x, includePrediction: true);
            if (weight <= .002f || floor < view.Bottom - MaximumDriftHeight || floor > view.Top ||
                (p.Bound && MathF.Abs(floor - p.Floor) > .12f + MathF.Abs(p.Speed) * StepSeconds))
            {
                p.Alpha *= falloff;
                if (p.Alpha < .003f) { p.Bound = false; p.Alpha = 0; }
                p.Speed += (state.Wind.X - p.Speed) * (1f - falloff);
                p.Travel += p.Speed * StepSeconds;
                continue;
            }

            p.Floor = floor;
            p.Bound = true;
            Vec2 wind = air?.Sample(new Vec2(x, floor + MathF.Max(.08f, p.Height))) ?? state.Wind;
            float target = wind.X * (p.Suspended ? 1f : .85f);
            float delta = p.Speed - target;
            p.Travel += target * StepSeconds + .09f * (1 - falloff) * delta;
            p.Speed = target + falloff * delta;
            p.Alpha += (weight - p.Alpha) * (1f - falloff);
            if (p.Suspended)
            {
                float height = SnowPhysics.SuspendedHeight(wind.X, p.Quantile);
                p.Height += (height - p.Height) * (1f - falloff);
                continue;
            }

            // Rebound occurs at the actual crossing of the local bed.
            // Retain the remainder of this step after impact.
            const float g = SnowPhysics.Gravity;
            float hit = (p.Up + MathF.Sqrt(p.Up * p.Up + 2f * g * MathF.Max(p.Height, 0))) / g;
            float t = StepSeconds;
            if (hit <= t)
            {
                t -= hit;
                float height = DriftHeight(wind.X) * (.5f + p.Quantile);
                p.Height = 0;
                p.Up = MathF.Sqrt(2 * g * MathF.Max(height, .001f));
            }
            p.Height = MathF.Max(0, p.Height + p.Up * t - .5f * g * t * t);
            p.Up -= g * t;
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
            ref readonly DriftGrain p = ref drift[i];
            if (!p.Bound || p.Alpha <= .003f) continue;
            ref readonly SnowVolume.Band band = ref ((i & 1) == 0 ? ref even : ref odd);
            float lead = volume.Interpolation;
            float y = p.Floor + .004f + MathF.Max(0f, p.Height + (p.Suspended ? 0 : p.Up * lead - .5f * SnowPhysics.Gravity * lead * lead));
            Vec2 point = new(ProjectX(p, band, lead), y);
            float alpha = band.Weight * band.Fade(point, view) * p.Alpha;
            if (alpha <= .003f) continue;
            alpha *= Exposure(point) * (.78f + .22f * state.Drifting);
            if (alpha <= .003f) continue;
            output[written++] = new SnowParticle {
                Slot = volume.Capacity + i, Position = point,
                Previous = point - new Vec2(p.Speed, p.Up) * SnowVolume.Shutter,
                Size = p.Diameter, Alpha = MathF.Min(.88f, alpha),
                Layer = 2, Variant = (byte)(6 + (i & 1))
            };
        }
        return written;
    }

    private float Exposure(Vec2 world)
    {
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
