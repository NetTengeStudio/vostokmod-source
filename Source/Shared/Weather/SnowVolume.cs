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

    // GPU inputs relative to the centre of the submitted view. Never recover
    // sub-centimetre motion by subtracting two rounded kilometre positions.
    internal Vec2 Relative, ShutterVector;
}

// One period of the scalar potential shared by the client integrator and
// weather.fx. RGBA are independent octaves; B drives the small eddies in both.
// Interpolate *across* the last/first texel and not across the whole viewport.
internal sealed class SnowWindTile
{
    internal const int Side = 256;
    internal const float CoarseHz = .125f, FineHz = .5f;
    internal const double ColumnTransport = .26, SurfaceTransport = .72;
    internal readonly uint[] Pixels = new uint[Side * Side];

    internal SnowWindTile(uint seed)
    {
        for (int i = 0; i < Pixels.Length; i++)
            Pixels[i] = WeatherNoise.Hash(seed ^ 0xb5297a4du ^ unchecked((uint)i * 747796405u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Phase(double metres, float cellsPerMetre)
    {
        double cells = metres * cellsPerMetre;
        return (float)(cells - Math.Floor(cells / Side) * Side);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float Blue(int ix, int iy) =>
        ((Pixels[(iy & 255) * Side + (ix & 255)] >> 16) & 255u) * (1f / 255f);

    // Curl of the C2 interpolant. Both first derivatives vanish normally at
    // lattice knots, so neither crossing zero nor crossing a seam gives a kick.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Vec2 Curl(float x, float y)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
        float u = x - ix, v = y - iy;
        float du = 30 * u * u * (1 - u) * (1 - u), dv = 30 * v * v * (1 - v) * (1 - v);
        float a = Blue(ix, iy), b = Blue(ix + 1, iy), c = Blue(ix, iy + 1), d = Blue(ix + 1, iy + 1);
        return new Vec2(dv * WeatherNoise.Mix(c - a, d - b, WeatherNoise.Smooth(u)),
                       -du * WeatherNoise.Mix(b - a, d - c, WeatherNoise.Smooth(v)));
    }
}

// Camera-independent precipitation in station metres, Y up. Only SnowFlights
// carries mass. Clearing, hiding or resampling this volume changes no profile.
internal sealed class SnowVolume
{
    internal const float MeanDiameter = 1.08f, MaximumDiameter = 3.2f;
    internal const float Shutter = 1f / 160f;
    private const double Tick = 1.0 / 60;
    private const float Step = (float)Tick;
    private readonly Plane[] planes;
    internal readonly SnowWindTile Gusts;
    private double age, remainder, travelX, travelY;
    private float lead, density, budget;
    private Vec2 wind;
    private bool initialized, frozen;

    // Adjacent half-octaves overlap. Each bank changes period only at zero
    // weight. Even at the widest active zoom the period covers the whole
    // rolled camera AABB: 1.52 / sqrt(2) > 1. The seam lies beyond the edge.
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

    // SoA, with physically contiguous prefixes per zoom bank. Cold appearance
    // data is not read during fixed updates. Slots stay stable across budgets.
    private sealed class Plane
    {
        internal readonly int First, Count, Split;
        internal readonly byte Layer;
        internal readonly float Parallax, Opacity;
        internal readonly float[] U, V, Vx, Vy, Settling, Response, Drag, Phase, Flutter, Frequency, Size;
        internal readonly double[] OffsetX, OffsetY;
        internal readonly byte[] Variant;
        internal readonly bool[] Moving;

        internal Plane(uint seed, byte layer, int first, int count, float parallax, float size, float opacity)
        {
            First = first; Count = count; Split = (count + 1) / 2;
            Layer = layer; Parallax = parallax; Opacity = opacity;
            U = new float[count]; V = new float[count]; Vx = new float[count]; Vy = new float[count];
            OffsetX = new double[count]; OffsetY = new double[count];
            Settling = new float[count]; Response = new float[count]; Drag = new float[count];
            Phase = new float[count]; Flutter = new float[count]; Frequency = new float[count];
            Size = new float[count]; Variant = new byte[count]; Moving = new bool[count];
            for (int i = 0; i < count; i++)
            {
                int slot = first + i, bank = i < Split ? 0 : 1, rank = i - bank * Split + 1;
                uint h = WeatherNoise.Hash(seed ^ unchecked((uint)slot * 747796405u));
                // Each plane, each bank and every quality prefix are spatially
                // distributed. Different Cranley rotations decorrelate planes.
                double x = rank * .7548776662466927 + bank * .41 + layer * .177 + .043 * WeatherNoise.Unit(h ^ 0x22f3d9u);
                double y = rank * .5698402909980532 + bank * .73 + layer * .283 + .043 * WeatherNoise.Unit(h ^ 0x1889a1u);
                U[i] = (float)(x - Math.Floor(x)); V[i] = (float)(y - Math.Floor(y));
                Variant[i] = layer == 1 ? (byte)(4 + (h & 1)) : layer == 3 ? (byte)(6 + (h & 1)) : (byte)(h & 3);
                float diameter = DiameterOf(seed, slot);
                Size[i] = diameter * size;
                Settling[i] = SnowPhysics.FlakeFallSpeed(diameter);
                float tau = MathF.Max(.01f, Settling[i] / SnowPhysics.Gravity);
                Drag[i] = MathF.Exp(-Step / tau);
                Response[i] = tau * (1f - Drag[i]);
                Phase[i] = MathF.Tau * WeatherNoise.Unit(h ^ 0x1883ad8u);
                Frequency[i] = Step * (3.4f + Phase[i] * .42f);
                Flutter[i] = .10f * MathF.Sqrt(diameter / MeanDiameter);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Vec2 Relative(int i, in Band band, double dx, double dy, double time, float prediction, Vec2 velocity) =>
            new(Band.Wrap(U[i] * band.Width + Parallax * (dx + OffsetX[i] + prediction * velocity.X), band.Width),
                Band.Wrap(V[i] * band.Height + Parallax * (dy - time * Settling[i] + OffsetY[i] + prediction * velocity.Y), band.Height));
    }

    internal double Time => age + remainder + lead;
    internal double WindX => travelX + (remainder + lead) * wind.X;
    internal double WindY => travelY + (remainder + lead) * wind.Y;
    internal float Interpolation => (float)remainder + lead;
    internal int Capacity { get; }

    internal SnowVolume(int capacity, uint seed)
    {
        Capacity = capacity;
        int far = capacity * 40 / 100, near = capacity * 14 / 100, mid = capacity - far - near;
        planes = [
            new Plane(seed, 1, 0, far, .63f, .013f, .60f),
            new Plane(seed, 0, far, mid, 1f, .022f, .94f),
            new Plane(seed, 3, far + mid, near, 1.27f, .030f, .83f)
        ];
        Gusts = new SnowWindTile(seed);
    }

    internal static float DiameterOf(uint seed, int index) =>
        Math.Clamp(-MeanDiameter * MathF.Log(1f - .98f * WeatherNoise.Unit(
            seed ^ unchecked((uint)index * 747796405u) ^ 0xe3294af1u)), .35f, MaximumDiameter);

    // No wall clock, network timestamp or draw call can advance precipitation.
    internal void Advance(in WeatherState state, float dt, int limit, in WeatherRect view, WeatherAirflow air)
    {
        float loft = .22f * Math.Clamp(state.Drifting, 0, 1) * Math.Clamp((state.WindSpeed - 3) / 8, 0, 1);
        float crystals = .12f * PolarSky.DiamondDust(state);
        float target = Math.Clamp(MathF.Max(state.Snowfall, loft) + crystals, 0, 1);
        limit = Math.Clamp(limit, 0, Capacity);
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
        float turbulence = Math.Clamp(state.WindSpeed * state.Gustiness * .065f, 0, 1.4f);
        while (remainder + 1e-10 >= Tick)
        {
            remainder = Math.Max(0, remainder - Tick);
            density += (target - density) * (1f - MathF.Exp(-Step / .32f));
            budget += (limit - budget) * (1f - MathF.Exp(-Step / .18f));
            wind = state.Wind;
            if (density > .0001f)
            {
                Integrate(0, even, turbulence, air);
                Integrate(1, odd, turbulence, air);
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

    private float Fraction(in Band band) => MathF.Min(1f, band.Width * band.Height * 12.8f * MathF.Sqrt(density) / Capacity)
        * (budget / Capacity);

    private void Integrate(int bank, in Band band, float turbulence, WeatherAirflow air)
    {
        if (band.Weight == 0) return;
        float fraction = Fraction(band);
        double dx = travelX - band.Centre.X, dy = travelY - band.Centre.Y;
        float ex = SnowWindTile.Phase(band.Centre.X - travelX * SnowWindTile.SurfaceTransport, SnowWindTile.FineHz);
        float ey = SnowWindTile.Phase(band.Centre.Y - travelY * SnowWindTile.SurfaceTransport, SnowWindTile.FineHz);
        foreach (Plane p in planes)
        {
            int start = bank * p.Split, capacity = bank == 0 ? p.Split : p.Count - start;
            int end = start + Math.Min(capacity, (int)MathF.Ceiling(capacity * fraction));
            for (int i = start; i < end; i++)
            {
                Vec2 local = p.Relative(i, band, dx, dy, age, 0, default);
                Vec2 flow = air?.Sample(band.Centre + local) ?? wind;
                if (turbulence > 0)
                    flow += Gusts.Curl(ex + local.X * SnowWindTile.FineHz, ey + local.Y * SnowWindTile.FineHz) * turbulence;
                float phase = p.Phase[i] + p.Frequency[i];
                p.Phase[i] = phase >= MathF.Tau ? phase - MathF.Tau : phase;
                float tx = flow.X + p.Flutter[i] * MathF.Sin(phase), ty = flow.Y - p.Settling[i];
                // Closed-form exponential drag as in SnowPhysics.Advect. Store
                // only the perturbation from the double-precision mean column.
                float rx = p.Moving[i] ? p.Vx[i] - tx : 0;
                float ry = p.Moving[i] ? p.Vy[i] - ty : 0;
                p.Moving[i] = true;
                p.Vx[i] = tx + rx * p.Drag[i]; p.Vy[i] = ty + ry * p.Drag[i];
                p.OffsetX[i] += (tx - wind.X) * Tick + rx * p.Response[i];
                p.OffsetY[i] += (flow.Y - wind.Y) * Tick + ry * p.Response[i];
            }
        }
    }

    internal int Collect(in WeatherRect view, Span<SnowParticle> output)
    {
        if (!initialized || density <= .0001f || output.IsEmpty) return 0;
        Band even = new(view, 0), odd = new(view, 1);
        float evenNeed = Fraction(even), oddNeed = Fraction(odd);
        float opacity = MathF.Sqrt(MathF.Sqrt(density));
        float prediction = Interpolation;
        int count = 0;
        foreach (Plane p in planes)
        for (int bank = 0; bank < 2; bank++)
        {
            ref readonly Band band = ref (bank == 0 ? ref even : ref odd);
            if (band.Weight <= .002f) continue;
            double dx = travelX - band.Centre.X, dy = travelY - band.Centre.Y;
            int start = bank * p.Split, capacity = bank == 0 ? p.Split : p.Count - start;
            float need = capacity * (bank == 0 ? evenNeed : oddNeed);
            float rampWidth = 1f / MathF.Max(1f, .12f * need);
            int end = start + Math.Min(capacity, (int)MathF.Ceiling(need));
            float peak = band.Weight * opacity * p.Opacity;
            for (int i = start; i < end && count < output.Length; i++)
            {
                Vec2 velocity = p.Moving[i] ? new Vec2(p.Vx[i], p.Vy[i]) : new Vec2(wind.X, wind.Y - p.Settling[i]);
                Vec2 relative = p.Relative(i, band, dx, dy, age, prediction, velocity);
                Vec2 world = band.Centre + relative;
                float alpha = peak * band.Fade(world, view);
                if (alpha <= .002f) continue;
                alpha *= WeatherNoise.Smooth((need - (i - start)) * rampWidth);
                if (alpha <= .002f) continue;
                // Reconstruct shutter history in this same periodic image,
                // never by joining samples separated by a cut or a wrap.
                Vec2 streak = velocity * (p.Parallax * Shutter);
                output[count++] = new SnowParticle {
                    Slot = p.First + i, Position = world, Previous = world - streak, Relative = relative, ShutterVector = streak,
                    Size = p.Size[i], Alpha = alpha, Layer = p.Layer, Variant = p.Variant[i]
                };
            }
        }
        return count;
    }
}
