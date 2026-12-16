using System;
using System.Runtime.CompilerServices;
using Vostok.Core;

namespace Vostok.Weather;

public struct SnowParticle
{
    public Vec2 Position, Previous;
    public float Size, Alpha;
    public byte Layer, Variant;
    public int Slot;
}

// One optically thin column of air in station metres, Y up. Unlike a clod
// in SnowFlights these samples carry NO mass; rendering, culling or changing
// quality can never change a tyre contact, deposit, checkpoint or network page.
internal sealed class SnowVolume
{
    internal const float MeanDiameter = 1.08f, MaximumDiameter = 3.2f;
    internal const float Shutter = 1f / 160f;
    private const double Tick = 1.0 / 60;
    private const float Step = (float)Tick;
    private readonly uint seed;
    private readonly Grain[] grains;
    private readonly int perBand;
    private double age, remainder, travelX, travelY;
    private float lead, density, budget;
    private Vec2 wind;
    private bool initialized, frozen;

    private struct Grain
    {
        internal Vec2 Origin, Velocity;
        internal double OffsetX, OffsetY;
        internal float Settling, Size, Phase, Flutter, Parallax, Opacity;
        internal byte Layer, Variant;
        internal bool Moving;
    }

    // Adjacent half-octaves of zoom overlap. Their periods change ONLY at
    // zero weight. For every visible band the torus seam is beyond the
    // padded camera AABB, including rolled/non-16:9 cameras. No visible
    // point ever gets rescaled or repopulated when the viewport changes.
    internal readonly struct Band
    {
        internal readonly Vec2 Centre;
        internal readonly float Width, Height, Weight, Feather;

        internal Band(in WeatherRect view, int parity)
        {
            float w = view.Right - view.Left, h = view.Top - view.Bottom;
            Centre = new Vec2(view.Left + .5f * w, view.Bottom + .5f * h);
            float level = 2 * MathF.Log2(MathF.Max(w / 32f, h / 20f));
            int lower = (int)MathF.Floor(level);
            bool upper = (lower & 1) != parity;
            float fraction = WeatherNoise.Smooth(level - lower);
            Weight = upper ? fraction : 1f - fraction;
            float scale = 1.52f * MathF.Pow(2, (upper ? lower + 1 : lower) * .5f);
            Width = 32 * scale;
            Height = 20 * scale;
            Feather = MathF.Max(.001f, .04f * MathF.Min(w, h));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static float Wrap(double offset, float span) =>
            (float)(offset - Math.Floor(offset / span + .5) * span);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float Fade(Vec2 world, in WeatherRect view)
        {
            float dx = MathF.Min(world.X - view.Left, view.Right - world.X);
            float dy = MathF.Min(world.Y - view.Bottom, view.Top - world.Y);
            return WeatherNoise.Smooth(MathF.Min(dx, dy) / Feather);
        }
    }

    internal double Time => age + remainder + lead;
    internal double WindX => travelX + (remainder + lead) * wind.X;
    internal double WindY => travelY + (remainder + lead) * wind.Y;
    internal float Interpolation => (float)remainder + lead;
    internal int Capacity => grains.Length;

    internal SnowVolume(int capacity, uint seed)
    {
        this.seed = seed;
        perBand = (capacity + 1) / 2;
        grains = new Grain[capacity];
        for (int i = 0; i < grains.Length; i++)
        {
            ref Grain g = ref grains[i];
            uint h = WeatherNoise.Hash(seed ^ unchecked((uint)i * 747796405u));
            // Low-discrepancy prefixes in both banks avoid a row-major cutoff
            // under the draw budget. The seeded jitter breaks lattice alignments.
            int rank = i / 2 + 1;
            double x = rank * .7548776662466927 + (i & 1) * .41 + .043 * WeatherNoise.Unit(h ^ 0x22f3d9u);
            double y = rank * .5698402909980532 + (i & 1) * .73 + .043 * WeatherNoise.Unit(h ^ 0x1889a1u);
            g.Origin = new Vec2((float)(x - Math.Floor(x)), (float)(y - Math.Floor(y)));
            float layer = WeatherNoise.Unit(h ^ 0xa2df83u);
            g.Layer = layer < .40f ? (byte)1 : layer < .86f ? (byte)0 : (byte)3;
            g.Variant = g.Layer == 1 ? (byte)(4 + (h & 1)) : g.Layer == 3 ? (byte)(6 + (h & 1)) : (byte)(h & 3);
            g.Parallax = g.Layer == 1 ? .63f : g.Layer == 0 ? 1f : 1.27f;
            float diameter = DiameterOf(seed, i);
            g.Size = diameter * (g.Layer == 1 ? .013f : g.Layer == 0 ? .022f : .03f);
            g.Settling = SnowPhysics.FlakeFallSpeed(diameter);
            g.Phase = MathF.Tau * WeatherNoise.Unit(h ^ 0x1883ad8u);
            g.Flutter = .10f * MathF.Sqrt(diameter / MeanDiameter);
            g.Opacity = g.Layer == 1 ? .60f : g.Layer == 0 ? .94f : .83f;
        }
    }

    internal static float DiameterOf(uint seed, int index) =>
        Math.Clamp(-MeanDiameter * MathF.Log(1f - .98f * WeatherNoise.Unit(
            seed ^ unchecked((uint)index * 747796405u) ^ 0xe3294af1u)), .35f, MaximumDiameter);

    // Time-of-day snapshots are not clocks for airborne matter. Fixed small
    // steps integrate wind drag even when the caller delivers several ticks
    // together. Presentation can be sampled any number of times in between.
    internal void Advance(in WeatherState state, float dt, int limit, in WeatherRect view, WeatherAirflow air)
    {
        float loft = .22f * Math.Clamp(state.Drifting, 0, 1) * Math.Clamp((state.WindSpeed - 3) / 8, 0, 1);
        float crystals = .12f * PolarSky.DiamondDust(state);
        float target = Math.Clamp(MathF.Max(state.Snowfall, loft) + crystals, 0, 1);
        limit = Math.Clamp(limit, 0, grains.Length);
        if (!initialized)
        {
            initialized = true;
            density = target;
            budget = limit;
            wind = state.Wind;
        }
        frozen = dt == 0;
        if (frozen) return;
        lead = 0;
        remainder += dt;
        Band even = new(view, 0), odd = new(view, 1);
        while (remainder + 1e-10 >= Tick)
        {
            remainder = Math.Max(0, remainder - Tick);
            density += (target - density) * (1f - MathF.Exp(-Step / .32f));
            budget += (limit - budget) * (1f - MathF.Exp(-Step / .18f));
            wind = state.Wind;
            if (density > .0001f)
            {
                Integrate(0, even, state, air);
                Integrate(1, odd, state, air);
            }
            travelX += wind.X * Tick;
            travelY += wind.Y * Tick;
            age += Tick;
        }
    }

    internal void Present(float seconds)
    {
        if (!frozen) lead = float.IsFinite(seconds) ? Math.Clamp(seconds, 0, .05f) : 0;
    }

    private float Demand(in Band band) => MathF.Min(budget * .5f,
        band.Width * band.Height * 6.4f * MathF.Sqrt(density) * (budget / grains.Length));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vec2 World(in Grain g, in Band band, float leadSeconds)
    {
        // Base motion is accumulated in doubles. A local perturbation stores
        // only the integral of velocity minus the prevailing air column.
        double x = g.Origin.X * band.Width + g.Parallax *
            (travelX + g.OffsetX - band.Centre.X + leadSeconds * g.Velocity.X);
        double y = g.Origin.Y * band.Height + g.Parallax *
            (travelY - age * g.Settling + g.OffsetY - band.Centre.Y + leadSeconds * g.Velocity.Y);
        return new Vec2(band.Centre.X + Band.Wrap(x, band.Width), band.Centre.Y + Band.Wrap(y, band.Height));
    }

    private void Integrate(int parity, in Band band, in WeatherState state, WeatherAirflow air)
    {
        if (band.Weight == 0) return;
        int n = Math.Min(perBand, (int)MathF.Ceiling(Demand(band)));
        float turbulence = MathF.Min(1.4f, state.WindSpeed * state.Gustiness * .065f);
        for (int i = parity; i < 2 * n && i < grains.Length; i += 2)
        {
            ref Grain g = ref grains[i];
            Vec2 point = World(g, band, 0);
            Vec2 flow = air?.Sample(point) ?? wind;
            if (turbulence > 0)
                flow += WeatherNoise.Curl(seed ^ 0xb5297a4du, point.X * .47f, point.Y * .47f, age) * turbulence;
            float flutter = g.Flutter * MathF.Sin((float)((age * (3.4 + g.Phase * .42) + g.Phase) % Math.Tau));
            flow += new Vec2(flutter, 0);
            if (!g.Moving)
            {
                g.Moving = true;
                g.Velocity = new Vec2(flow.X, flow.Y - g.Settling);
            }
            Vec2 motion = default;
            SnowPhysics.Advect(ref motion, ref g.Velocity, flow, g.Settling, Step);
            g.OffsetX += motion.X - wind.X * Tick;
            g.OffsetY += motion.Y - (wind.Y - g.Settling) * Tick;
        }
    }

    internal int Collect(in WeatherRect view, Span<SnowParticle> output)
    {
        if (!initialized || density <= .0001f || output.IsEmpty) return 0;
        Band even = new(view, 0), odd = new(view, 1);
        float evenNeed = Demand(even), oddNeed = Demand(odd);
        float opacity = MathF.Sqrt(MathF.Sqrt(density));
        int ranks = Math.Min(perBand, (int)MathF.Ceiling(MathF.Max(evenNeed, oddNeed)));
        int count = 0;
        for (int i = 0; i < 2 * ranks && i < grains.Length && count < output.Length; i++)
        {
            bool first = (i & 1) == 0;
            ref readonly Band band = ref (first ? ref even : ref odd);
            float need = first ? evenNeed : oddNeed;
            // Each rank fades in, not only the last integer slot.
            float ramp = WeatherNoise.Smooth((need - i / 2) / MathF.Max(1f, .12f * need));
            float alpha = band.Weight * opacity * ramp;
            if (alpha <= .002f) continue;
            ref readonly Grain g = ref grains[i];
            Vec2 p = World(g, band, Interpolation);
            alpha *= g.Opacity * band.Fade(p, view);
            if (alpha <= .002f) continue;
            // Reconstruct shutter history in the same periodic image. Never
            // connect two images, even after a camera teleport or wind reversal.
            Vec2 velocity = g.Moving ? g.Velocity : new Vec2(wind.X, wind.Y - g.Settling);
            output[count++] = new SnowParticle {
                Slot = i, Position = p, Previous = p - velocity * (g.Parallax * Shutter),
                Size = g.Size, Alpha = alpha, Layer = g.Layer, Variant = g.Variant
            };
        }
        return count;
    }
}
