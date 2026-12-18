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
    // Slot is a storage/quality rank, not a physical identity. These fields
    // are presentation-only, never sent or persisted. SI axes: +Y up.
    public long StableId;
    public double WorldX, WorldY, WorldVx, WorldVy;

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
    internal static double Phase64(double metres, double cellsPerMetre)
    {
        double cells = metres * cellsPerMetre;
        return cells - Math.Floor(cells / Side) * Side;
    }

    // Only the GPU uniform is narrowed to float, after scaled Euclidean reduction.
    internal static float Phase(double metres, float cellsPerMetre) => (float)Phase64(metres, cellsPerMetre);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double Blue(int ix, int iy) =>
        ((Pixels[(iy & 255) * Side + (ix & 255)] >> 16) & 255u) * (1.0 / 255);

    // Curl of the C2 interpolant. Both first derivatives vanish normally at
    // lattice knots, so neither crossing zero nor crossing a seam gives a kick.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Curl(double x, double y, out double curlX, out double curlY)
    {
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
        double u = x - ix, v = y - iy;
        double du = 30*u*u*(1-u)*(1-u), dv = 30*v*v*(1-v)*(1-v);
        double su = u*u*u*(u*(u*6-15)+10), sv = v*v*v*(v*(v*6-15)+10);
        double a = Blue(ix, iy), b = Blue(ix + 1, iy), c = Blue(ix, iy + 1), d = Blue(ix + 1, iy + 1);
        double cross = d-c-b+a;
        curlX = dv * ((c-a) + su*cross);
        curlY = -du * ((b-a) + sv*cross);
    }
}

// A material coordinate (signed fundamental image X/Y, rank) labels a worldline.
// The fixed step transports the whole material lattice, including off-screen
// images. Collect evaluates that SAME map at the labels intersecting a camera;
// it never steps a pool, chooses a wind sample for a slot, or resets a path.
internal sealed class SnowVolume
{
    internal const float MeanDiameter = 1.08f, MaximumDiameter = 3.2f;
    internal const float Shutter = 1f / 160f;
    internal const float FarParallax = .62f, MidParallax = 1f, NearParallax = 1.36f;
    private const double Tick = 1.0 / 60;
    private const float Step = (float)Tick;
    private readonly Plane[] planes;
    internal readonly SnowWindTile Gusts;
    private readonly uint seed;
    private double age, remainder, travelX, travelY, lastTravelX, lastTravelY;
    private double gustAmplitude, lastGustAmplitude;
    internal double OriginX { get; private set; }
    internal double OriginY { get; private set; }
    private float lead, density, budget;
    private Vec2 wind, gustWind;
    private WeatherGrid receiver;
    private bool initialized, frozen, stepped;
    private AirMap currentAir = new(), previousAir = new();

    // A dyadic selector over ONE world lattice, not two unrelated zoom
    // populations. Each parent's points are a strict subset of its children's:
    // keep the parent's two address bits, fade the other three children over
    // the octave. Only the fine-only samples disappear at the boundary, at
    // zero weight. A hard zoom still sees the same surviving material IDs.
    private readonly struct Band
    {
        private const int BaseOctave = -16;
        // The 108 x 67.5 m reference period covers a full octave of the
        // widest 32 x 20 m reference view, including the .63 far projection.
        private const double Width0 = 108, Height0 = 67.5;
        internal const double UnitWidth = Width0 / 65536, UnitHeight = Height0 / 65536;
        internal readonly Vec2 Centre;
        internal readonly double Width, Height, ReferenceArea;
        internal readonly long Stride, Mask;
        internal readonly float ChildWeight, Feather;

        internal Band(in WeatherRect view)
        {
            float w = view.Right - view.Left, h = view.Top - view.Bottom;
            Centre = new Vec2(view.Left + .5f*w, view.Bottom + .5f*h);
            double scale = Math.Max(w/32.0, h/20.0);
            double level = Math.Log2(scale);
            // 60 address bits span submillimetres to astronomical distances.
            int octave = Math.Clamp((int)Math.Floor(level), BaseOctave, BaseOctave + 60);
            Stride = 1L << (octave-BaseOctave); Mask = Stride-1;
            Width = UnitWidth * Stride; Height = UnitHeight * Stride;
            ChildWeight = 1f - WeatherNoise.Smooth((float)(level-octave));
            ReferenceArea = (Width0*scale)*(Height0*scale);
            Feather = MathF.Max(.001f, .04f * MathF.Min(w,h));
        }
    }

    // One fibre per storage rank; every physical image has this free-stream
    // drag/settling response, not the wind of a randomly chosen periodic copy.
    // X/Y and PrevX/PrevY are unwrapped displacements in double metres.
    private sealed class Plane
    {
        internal readonly int First, Count;
        internal readonly ulong[] AddressX, AddressY;
        internal readonly byte Layer;
        internal readonly float Parallax, Opacity;
        internal readonly double[] U, V, X, Y, PrevX, PrevY, Vx, Vy, Settling,
            Response, Drag, Phase, Flutter, Frequency;
        internal readonly float[] Size;
        internal readonly byte[] Variant;

        internal Plane(uint seed, byte layer, int first, int count, float parallax, float size, float opacity)
        {
            First = first; Count = count; int half = (count + 1) / 2;
            Layer = layer; Parallax = parallax; Opacity = opacity;
            U = new double[count]; V = new double[count]; AddressX = new ulong[count]; AddressY = new ulong[count];
            X = new double[count]; Y = new double[count]; PrevX = new double[count]; PrevY = new double[count];
            Vx = new double[count]; Vy = new double[count]; Settling = new double[count];
            Response = new double[count]; Drag = new double[count]; Phase = new double[count];
            Flutter = new double[count]; Frequency = new double[count]; Size = new float[count]; Variant = new byte[count];
            for (int i = 0; i < count; i++)
            {
                int slot = first + i, bank = i < half ? 0 : 1, rank = i - bank * half + 1;
                uint h = WeatherNoise.Hash(seed ^ unchecked((uint)slot * 747796405u));
                double x = rank * .7548776662466927 + bank * .41 + layer * .177 + .043 * WeatherNoise.Unit(h ^ 0x22f3d9u);
                double y = rank * .5698402909980532 + bank * .73 + layer * .283 + .043 * WeatherNoise.Unit(h ^ 0x1889a1u);
                // Low bits distribute reference-view samples by low discrepancy;
                // high bits select distinct parent residues at wider levels.
                x = (x - Math.Floor(x))*65536; y = (y - Math.Floor(y))*65536;
                AddressX[i] = (Mix(h ^ 0xcd13401bu) & ~65535UL) | (ulong)x;
                AddressY[i] = (Mix(h ^ 0xa9181a09u) & ~65535UL) | (ulong)y;
                U[i] = x - Math.Floor(x); V[i] = y - Math.Floor(y);
                Variant[i] = layer == 1 ? (byte)(4 + (h & 1)) : layer == 3 ? (byte)(6 + (h & 1)) : (byte)(h & 3);
                float diameter = DiameterOf(seed, slot);
                Size[i] = diameter * size;
                Settling[i] = SnowPhysics.FlakeFallSpeed(diameter);
                double tau = Math.Max(.01, Settling[i] / SnowPhysics.Gravity);
                Drag[i] = Math.Exp(-Tick / tau);
                Response[i] = tau * (1 - Drag[i]);
                Phase[i] = Math.Tau * WeatherNoise.Unit(h ^ 0x1883ad8u);
                Frequency[i] = Tick * (3.4 + Phase[i] * .42);
                Flutter[i] = .10 * Math.Sqrt(diameter / MeanDiameter);
            }
        }

        internal void Start(Vec2 v)
        {
            for (int i = 0; i < Count; ++i) { Vx[i] = v.X; Vy[i] = v.Y - Settling[i]; }
        }

        internal void Transport(Vec2 wind)
        {
            for (int i = 0; i < Count; ++i)
            {
                double phase = Phase[i] + Frequency[i];
                Phase[i] = phase >= Math.Tau ? phase - Math.Tau : phase;
                double tx = wind.X + Flutter[i] * Math.Sin(phase), ty = wind.Y - Settling[i];
                double rx = Vx[i] - tx, ry = Vy[i] - ty;
                PrevX[i] = X[i]; PrevY[i] = Y[i];
                X[i] += tx * Tick + rx * Response[i];
                Y[i] += ty * Tick + ry * Response[i];
                Vx[i] = tx + rx * Drag[i]; Vy[i] = ty + ry * Drag[i];
            }
        }
    }

    // Station-scale, two-component Eulerian displacement field. It transports
    // local flow DEFICITS along free-stream characteristics. A shared, bounded
    // map lets a particle entering an unvisited world cell receive that cell's
    // own history, not the history of the last image visited by the camera.
    // This is a reduced optical model; it does not carry mass or advect snow
    // profiles. Double fixed-step trajectories sample two immutable time slices.
    private sealed class AirMap
    {
        private const int Nx = 65, Ny = 33;
        private const double Memory = .20; // s: finite near-obstacle response
        private static readonly double Decay = Math.Exp(-Tick / Memory);
        private readonly double[] dx = new double[Nx * Ny], dy = new double[Nx * Ny];
        private double left, bottom, sx, sy;
        internal double Bound { get; private set; }

        internal void Update(AirMap old, WeatherAirflow air, double ox, double oy, Vec2 wind)
        {
            bool placed = air is { Placed: true };
            if (!placed && old.Bound == 0) { Bound = 0; return; }
            if (placed)
            {
                WeatherRect zone = air.SimulationBounds;
                const double margin = WeatherAirflow.ShelterReach;
                left = ox + zone.Left - margin; bottom = oy + zone.Bottom - margin;
                sx = (zone.Right - zone.Left + 2 * margin) / (Nx - 1);
                sy = (zone.Top - zone.Bottom + 2 * margin) / (Ny - 1);
            }
            else { left = old.left; bottom = old.bottom; sx = old.sx; sy = old.sy; }
            Bound = 0;
            double backX = wind.X * Tick, backY = wind.Y * Tick;
            for (int j = 0; j < Ny; j++)
            for (int i = 0; i < Nx; i++)
            {
                int k = j * Nx + i;
                if (i == 0 || j == 0 || i == Nx - 1 || j == Ny - 1) { dx[k] = dy[k] = 0; continue; }
                double wx = left + i * sx, wy = bottom + j * sy;
                old.Sample(wx - backX, wy - backY, out double x, out double y);
                Vec2 v = placed ? air.Sample(new Vec2((float)(wx - ox + x), (float)(wy - oy + y))) : wind;
                double gain = Memory * (1 - Decay);
                x = Decay * x + gain * (v.X - wind.X);
                y = Decay * y + gain * (v.Y - wind.Y);
                // Beyond the authored reach of the local solver its displacement
                // is no longer a valid near-field correction. Keep support finite.
                double lenSq = x*x + y*y;
                const double reach = WeatherAirflow.ShelterReach;
                if (lenSq > reach*reach) { double f = reach / Math.Sqrt(lenSq); x *= f; y *= f; }
                dx[k] = x; dy[k] = y;
                Bound = Math.Max(Bound, Math.Max(Math.Abs(x), Math.Abs(y)));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Sample(double wx, double wy, out double x, out double y)
        {
            x = y = 0;
            if (Bound == 0) return;
            double u = (wx - left) / sx, v = (wy - bottom) / sy;
            if (!(u >= 0 && u < Nx - 1 && v >= 0 && v < Ny - 1)) return;
            int ix = (int)u, iy = (int)v, k = iy*Nx + ix;
            u -= ix; v -= iy;
            double a = (1-u)*(1-v), b = u*(1-v), c = (1-u)*v, d = u*v;
            x = a*dx[k] + b*dx[k+1] + c*dx[k+Nx] + d*dx[k+Nx+1];
            y = a*dy[k] + b*dy[k+1] + c*dy[k+Nx] + d*dy[k+Nx+1];
        }
    }

    internal double Time => age + remainder + lead;
    internal double WindX => travelX + (remainder + lead) * wind.X;
    internal double WindY => travelY + (remainder + lead) * wind.Y;
    internal float Interpolation => (float)remainder + lead;
    internal int Capacity { get; }
    internal float BudgetFraction => budget / Capacity;

    internal SnowVolume(int capacity, uint seed)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity; this.seed = seed;
        int far = capacity * 38 / 100, near = capacity * 20 / 100, mid = capacity - far - near;
        planes = [
            new Plane(seed, 1, 0, far, FarParallax, .022f, .82f),
            new Plane(seed, 0, far, mid, MidParallax, .036f, .98f),
            new Plane(seed, 3, far + mid, near, NearParallax, .056f, .94f)
        ];
        Gusts = new SnowWindTile(seed);
    }

    // Absolute game metres, NOT a translation to accumulate. Never reset a
    // material fibre, grid history, phase, label, clock or shutter on a rebase.
    internal void SetOrigin(double worldX, double worldY)
    {
        if (!double.IsFinite(worldX) || !double.IsFinite(worldY)) throw new ArgumentOutOfRangeException(nameof(worldX));
        OriginX = worldX; OriginY = worldY;
    }

    internal static float DiameterOf(uint seed, int index) =>
        Math.Clamp(-MeanDiameter * MathF.Log(1f - .98f * WeatherNoise.Unit(
            seed ^ unchecked((uint)index * 747796405u) ^ 0xe3294af1u)), .35f, MaximumDiameter);

    // view is retained for headless/API compatibility. Camera, bank weight and
    // draw budget are deliberately absent from every equation of motion.
    internal void Advance(in WeatherState state, float dt, int limit, in WeatherRect view, WeatherAirflow air)
    {
        if (!float.IsFinite(dt) || dt < 0 || dt > 1f) throw new ArgumentOutOfRangeException(nameof(dt));
        float loft = .22f * Math.Clamp(state.Drifting, 0, 1) * Math.Clamp((state.WindSpeed - 3) / 8, 0, 1);
        float crystals = .12f * PolarSky.DiamondDust(state);
        float target = Math.Clamp(MathF.Max(state.Snowfall, loft) + crystals, 0, 1);
        limit = Math.Clamp(limit, 0, Capacity);
        // Curl supplies spatial displacement. Convert desired gust speed to an
        // eddy displacement using the turnover rate of the transported octave.
        if (!initialized)
        {
            initialized = true; density = target; budget = limit; wind = gustWind = state.Wind;
            double initSpeed = gustWind.Length();
            double initEddy = 1 + initSpeed * SnowWindTile.FineHz * (1 - SnowWindTile.SurfaceTransport);
            gustAmplitude = lastGustAmplitude = Math.Clamp(state.WindSpeed * state.Gustiness * .065, 0, 1.4) / initEddy;
            foreach (Plane p in planes) p.Start(wind);
        }
        double slip = Math.Sqrt((state.Wind.X - gustWind.X) * (state.Wind.X - gustWind.X) + (state.Wind.Y - gustWind.Y) * (state.Wind.Y - gustWind.Y));
        double speed = Math.Max(gustWind.Length(), state.Wind.Length()) + slip;
        double eddyRate = 1 + speed * SnowWindTile.FineHz * (1 - SnowWindTile.SurfaceTransport);
        double targetGust = Math.Clamp(state.WindSpeed * state.Gustiness * .065, 0, 1.4) / eddyRate;
        receiver = air?.Domain;
        frozen = dt == 0;
        if (frozen) return;
        lead = 0;
        remainder += dt;
        while (remainder + 1e-10 >= Tick)
        {
            remainder = Math.Max(0, remainder - Tick);
            float alpha = 1f - MathF.Exp(-Step / .32f);
            density += (target - density) * alpha;
            budget += (limit - budget) * (1f - MathF.Exp(-Step / .18f));
            gustWind = new Vec2(gustWind.X + (state.Wind.X - gustWind.X) * alpha, gustWind.Y + (state.Wind.Y - gustWind.Y) * alpha);
            double stepSlip = Math.Sqrt((state.Wind.X - gustWind.X) * (state.Wind.X - gustWind.X) + (state.Wind.Y - gustWind.Y) * (state.Wind.Y - gustWind.Y));
            double stepSpeed = Math.Max(gustWind.Length(), state.Wind.Length()) + stepSlip;
            double stepEddy = 1 + stepSpeed * SnowWindTile.FineHz * (1 - SnowWindTile.SurfaceTransport);
            double stepTargetGust = Math.Clamp(state.WindSpeed * state.Gustiness * .065, 0, 1.4) / stepEddy;
            lastGustAmplitude = gustAmplitude;
            gustAmplitude += (stepTargetGust - gustAmplitude) * (1 - Math.Exp(-Tick / .32));
            wind = state.Wind;
            foreach (Plane p in planes) p.Transport(wind);
            (previousAir, currentAir) = (currentAir, previousAir);
            currentAir.Update(previousAir, air, OriginX, OriginY, wind);
            lastTravelX = travelX; lastTravelY = travelY;
            // Transport the gust phase smoothly with gustWind so an abrupt wind reversal
            // never teleports the curl field past inertial particles.
            travelX += gustWind.X * Tick; travelY += gustWind.Y * Tick;
            age += Tick; stepped = true;
        }
    }

    internal void Present(float seconds)
    {
        if (!frozen) lead = float.IsFinite(seconds) ? Math.Clamp(seconds, 0, .05f) : 0;
    }

    // Unsigned avalanche across BOTH signed covering-space coordinates; a
    // quality slot alone labels many different particles. No hash is used for
    // motion, feedback or for deciding whether a discontinuity was physical.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong x)
    {
        x ^= x >> 30; x *= 0xbf58476d1ce4e5b9UL;
        x ^= x >> 27; x *= 0x94d049bb133111ebUL;
        return x ^ (x >> 31);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long Identity(int slot, long imageX, long imageY)
    {
        unchecked {
            ulong a = Mix((ulong)imageX), b = Mix((ulong)imageY + 0x9e3779b97f4a7c15UL);
            ulong c = ((ulong)seed << 32) | (uint)slot;
            return (long)(Mix(a ^ ((b << 29) | (b >> 35)) ^ Mix(c)) & 0x7fffffffffffffffUL);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Displacement(double x, double y, double tx, double ty, double amplitude, AirMap air, out double dx, out double dy)
    {
        // Euclidean reduction AFTER transport and octave scaling, in double.
        // Curl is sampled at the material's true world location, *not* at a
        // projected location and not at a different image of the same slot.
        dx = dy = 0;
        if (amplitude > 0) {
            Gusts.Curl(SnowWindTile.Phase64(x - tx * SnowWindTile.SurfaceTransport, SnowWindTile.FineHz),
                SnowWindTile.Phase64(y - ty * SnowWindTile.SurfaceTransport, SnowWindTile.FineHz), out double curlX, out double curlY);
            dx = amplitude * curlX; dy = amplitude * curlY;
        }
        air.Sample(x + dx, y + dy, out double lx, out double ly);
        dx += lx; dy += ly;
    }

    internal int Collect(in WeatherRect view, Span<SnowParticle> output) => Collect(view, output, OriginX, OriginY);

    // Live rendering supplies the interpolated station origin, without changing
    // the simulation origin or altering state during presentation.
    internal int Collect(in WeatherRect view, Span<SnowParticle> output, double drawOriginX, double drawOriginY,
        Func<Vec2, float> surfaceExposure = null)
    {
        if (!initialized || density <= .0001f || output.IsEmpty) return 0;
        Band b = new(view);
        double cx = drawOriginX + b.Centre.X, cy = drawOriginY + b.Centre.Y;
        float halfW = .5f * (view.Right - view.Left), halfH = .5f * (view.Top - view.Bottom);
        float opacity = MathF.Sqrt(MathF.Sqrt(density));
        double leadTime = remainder + lead, fwd = leadTime / Tick;
        // |d smoothstep5/du| <= 1.875. Conservatively bound both snapshots
        // and the shutter prediction; enumerate all image labels in physical
        // support instead of switching nearest images inside the visible area.
        double guard = (1 + fwd) * (1.875 * gustAmplitude + currentAir.Bound)
                     + fwd * (1.875 * lastGustAmplitude + previousAir.Bound);
        int count = 0;
        foreach (Plane p in planes)
        {
            // Rank budget is continuous across dyadic boundaries. Lattice
            // membership controls opacity only and never feeds integration.
            double fraction = Math.Min(1, b.ReferenceArea * 38.0 * Math.Sqrt(density) / Capacity) * (budget / Capacity);
            float need = (float)(p.Count*fraction);
            int end = Math.Min(p.Count, (int)MathF.Ceiling(need));
            float rampWidth = 1f/MathF.Max(1f, .12f*need);
            float peak = opacity*p.Opacity;
            double hw = halfW/p.Parallax + guard, hh = halfH/p.Parallax + guard;
            for (int i = 0; i < end && count < output.Length; i++)
            {
                float rankAlpha = peak * WeatherNoise.Smooth((need-i)*rampWidth);
                if (rankAlpha <= .002f) continue;
                long rx = (long)(p.AddressX[i] & (ulong)b.Mask), ry = (long)(p.AddressY[i] & (ulong)b.Mask);
                double sx = (rx+p.U[i])*Band.UnitWidth, sy = (ry+p.V[i])*Band.UnitHeight;
                double deltaX = stepped ? p.X[i] - p.PrevX[i] : p.Vx[i] * Tick;
                double deltaY = stepped ? p.Y[i] - p.PrevY[i] : p.Vy[i] * Tick;
                double dcx = cx - (sx + p.X[i] + fwd*deltaX);
                double dcy = cy - (sy + p.Y[i] + fwd*deltaY);
                long x0 = (long)Math.Ceiling((dcx - hw) / b.Width), x1 = (long)Math.Floor((dcx + hw) / b.Width);
                long y0 = (long)Math.Ceiling((dcy - hh) / b.Height), y1 = (long)Math.Floor((dcy + hh) / b.Height);
                for (long iy = y0; iy <= y1 && count < output.Length; ++iy)
                for (long ix = x0; ix <= x1 && count < output.Length; ++ix)
                {
                    // The ID and base position are both evaluated using
                    // fundamental labels, never an octave-specific image.
                    long px = unchecked(ix*b.Stride + rx), py = unchecked(iy*b.Stride + ry);
                    bool parent = (((unchecked((ulong)px) ^ p.AddressX[i]) |
                                    (unchecked((ulong)py) ^ p.AddressY[i])) & (ulong)b.Stride) == 0;
                    float weight = parent ? rankAlpha : rankAlpha * b.ChildWeight;
                    if (weight <= .002f) continue;
                    double bx = (px+p.U[i])*Band.UnitWidth + p.X[i], by = (py+p.V[i])*Band.UnitHeight + p.Y[i];
                    Displacement(bx, by, travelX, travelY, gustAmplitude, currentAir, out double dx, out double dy);
                    Displacement(bx - deltaX, by - deltaY, lastTravelX, lastTravelY, lastGustAmplitude, previousAir, out double oldX, out double oldY);
                    double vx = (deltaX + dx - oldX) / Tick, vy = (deltaY + dy - oldY) / Tick;
                    dx += vx * leadTime; dy += vy * leadTime;
                    Vec2 relative = new((float)(((bx - cx) + dx) * p.Parallax), (float)(((by - cy) + dy) * p.Parallax));
                    float edge = MathF.Min(halfW - MathF.Abs(relative.X), halfH - MathF.Abs(relative.Y));
                    float alpha = weight * WeatherNoise.Smooth(edge / b.Feather);
                    if (alpha <= .002f) continue;
                    Vec2 drawable = b.Centre + relative;
                    if (surfaceExposure != null || receiver != null) {
                        // Test physical shelter before parallax and receiver
                        // aperture after it. Use min, not the product of two
                        // measurements of the same column of attenuating air.
                        Vec2 physical = new((float)((bx-drawOriginX)+dx), (float)((by-drawOriginY)+dy));
                        float air = surfaceExposure != null ? surfaceExposure(physical) : SnowPhysics.Permeability(receiver, physical);
                        if (air <= .002f) continue;
                        if (p.Parallax != 1 && physical != drawable)
                            air = MathF.Min(air, surfaceExposure != null ? surfaceExposure(drawable) : SnowPhysics.Permeability(receiver, drawable));
                        alpha *= air;
                        if (alpha <= .003f) continue;
                    }
                    Vec2 shutter = new((float)(vx * p.Parallax * Shutter), (float)(vy * p.Parallax * Shutter));
                    output[count++] = new SnowParticle {
                        StableId = Identity(p.First+i, px, py), WorldX = bx + dx, WorldY = by + dy, WorldVx = vx, WorldVy = vy,
                        Slot = p.First + i, Position = drawable, Previous = drawable - shutter, Relative = relative, ShutterVector = shutter,
                        Size = p.Size[i], Alpha = alpha, Layer = p.Layer, Variant = p.Variant[i]
                    };
                }
            }
        }
        return count;
    }
}
