using System;
using System.Runtime.CompilerServices;
using Vostok.Core;

namespace Vostok.Weather {
    public struct SnowParticle { public Vec2 Position, Previous; public float Size, Alpha; public byte Layer, Variant; }

    /// <summary>
    /// World-space spatially coherent atmospheric snowfall and surface-saltation field.
    /// Flakes live in an infinite, stationary world-space tile lattice advected continuously by wind and gravity.
    /// The camera determines ONLY visible tiles and smooth LOD density — never flake distribution, wrapping, or spawning.
    /// Mathematically eliminates rectangular snowfall borders, vertical/horizontal curtains, void cells, and zoom density jumps.
    /// </summary>
    public sealed class WeatherParticles : IDisposable {
        public const int DrawBudget = 20480;
        public const float Margin = 3f, MaximumDriftHeight = SnowPhysics.SuspensionCeiling, SuspendedShare = .38f;
        public const float MeanDiameter = 1.08f, MaximumDiameter = 3.2f, Flutter = .10f;
        public const float ShortestLife = 8, LongestLife = 16;
        public const int MaximumHelpers = 7, ParallelGrain = 2048;

        private const float TileMetres = 6f;
        private const float InvTileMetres = 1f / TileMetres;
        private const int StrataSide = 8; // 8x8 = 64 stratified 0.75m x 0.75m cells per 6m x 6m world tile
        private const int StrataPerTile = StrataSide * StrataSide;
        private const float ExposureSeconds = 1f / 140f;
        private const float TickSeconds = 1f / 60f;
        private const float DriftColumnMetres = 0.85f;
        private const int DriftSlotsPerColumn = 4;

        // 8x8 Bayer / recursive low-discrepancy rank order [0..63] so ANY prefix 0..k is maximally uniform across every m²
        private static readonly byte[] StrataOrderX = BuildStrataOrder(true);
        private static readonly byte[] StrataOrderY = BuildStrataOrder(false);

        private readonly uint seed;
        private readonly int capacity;
        private readonly double[] advectX = new double[4];
        private readonly double[] advectY = new double[4];
        private readonly float[] layerSettling = new float[4];

        private double simTime;
        private float pendingTime;
        private float renderLead;
        private WeatherState lastState;
        private Snow.SnowField activeSnow;
        private WeatherAirflow activeAir;
        private bool driftActive;
        private bool disposed;

        public int Helpers { get; init; }
        public int Capacity => capacity;
        public static float DriftHeight(float wind) => SnowPhysics.HopHeight(wind);

        public WeatherParticles(int capacity, uint seed) {
            if (capacity <= 0 || capacity > DrawBudget) throw new ArgumentOutOfRangeException(nameof(capacity));
            this.capacity = capacity;
            this.seed = seed;
            // Characteristic settling speeds per atmospheric depth plane
            layerSettling[0] = SnowPhysics.FlakeFallSpeed(MeanDiameter * 1.15f);
            layerSettling[1] = SnowPhysics.FlakeFallSpeed(MeanDiameter * 0.92f);
            layerSettling[2] = SnowPhysics.GrainSettling;
            layerSettling[3] = SnowPhysics.GrainSettling * 0.55f;
        }

        private static byte[] BuildStrataOrder(bool returnX) {
            // Standard 8x8 Bayer matrix maps (x, y) -> rank [0..63]; invert to rank -> (x, y)
            var result = new byte[StrataPerTile];
            for (int y = 0; y < StrataSide; y++) {
                for (int x = 0; x < StrataSide; x++) {
                    int rank = BayerRank8(x, y);
                    result[rank] = (byte)(returnX ? x : y);
                }
            }
            return result;
        }

        private static int BayerRank8(int x, int y) {
            int v = 0;
            for (int bit = 0; bit < 3; bit++) {
                int bx = (x >> bit) & 1;
                int by = (y >> bit) & 1;
                // Interleave finest bit into MSB so ANY prefix 0..k spreads uniformly across the whole tile:
                // 0:(0,0), 1:(4,4), 2:(4,0), 3:(0,4), 4:(2,2), 5:(6,6)...
                int q = ((bx ^ by) << 1) | by;
                v |= q << ((2 - bit) * 2);
            }
            return v;
        }

        public static float DiameterOf(uint seed, int i) =>
            Math.Clamp(-MeanDiameter * MathF.Log(1f - .98f * WeatherNoise.Unit(seed ^ unchecked((uint)i * 747796405u) ^ 0xe3294af1u)), .35f, MaximumDiameter);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Perspective(byte layer) => layer == 1 ? .62f : layer == 3 ? 1.38f : 1f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint TileHash(uint seed, int layer, int tx, int ty, int slot) {
            uint h = seed ^ unchecked((uint)layer * 0x9e3779b9u);
            h ^= unchecked((uint)tx * 0x85ebca6bu);
            h = (h ^ (h >> 13)) * 0xc2b2ae35u;
            h ^= unchecked((uint)ty * 0x27d4eb2du);
            h = (h ^ (h >> 15)) * 0x165667b1u;
            h ^= unchecked((uint)slot * 0x2c1b3c6du);
            h ^= h >> 16;
            return h;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        // Blowing snow stays airborne in the drifting regime even when
        // precipitation is zero. This affects optics only, never accumulation.
        internal static float SuspendedAmount(in WeatherState state)
        {
            float loft = .22f * Math.Clamp(state.Drifting, 0, 1) * Math.Clamp((state.WindSpeed - 3) / 8, 0, 1);
            return Math.Clamp(MathF.Max(state.Snowfall, loft), 0, 1);
        }

        private static float OutdoorExposure(WeatherGrid grid, Vec2 p) {
            if (grid.Bounds.Contains(p.X, p.Y)) return grid.Exposure(grid.Index(p.X, p.Y));
            return p.Y >= grid.Bounds.Bottom - 40f ? 1f : 0f;
        }

        private void EnsurePrepared(in WeatherRect view, Snow.SnowField snow) {
            snow.Grid.Geometry.Seal();
            activeSnow = snow;
        }

        public void Step(in WeatherState state, double time, float dt, int active, in WeatherRect view, Snow.SnowField snow, WeatherAirflow air) {
            if (disposed) throw new ObjectDisposedException(nameof(WeatherParticles));
            if (snow == null) throw new ArgumentNullException(nameof(snow));
            if (!float.IsFinite(dt) || dt < 0f || dt > 1f) throw new ArgumentOutOfRangeException(nameof(dt));
            if (!float.IsFinite(view.Right - view.Left) || !float.IsFinite(view.Top - view.Bottom) || view.Right <= view.Left || view.Top <= view.Bottom)
                throw new ArgumentOutOfRangeException(nameof(view));

            lastState = state;
            simTime = time;
            activeAir = air;
            driftActive = state.Drifting > .001f || state.WindSpeed >= 2.5f;
            EnsurePrepared(view, snow);

            if (dt > 0f) {
                for (int layer = 0; layer < 4; layer++) {
                    float persp = Perspective((byte)layer);
                    advectX[layer] += (double)state.Wind.X * persp * dt;
                    advectY[layer] += (double)(state.Wind.Y - layerSettling[layer]) * persp * dt;
                }
            }
            renderLead = 0f;
        }

        internal void Frame(in WeatherState state, double time, float dt, int active, in WeatherRect view, Snow.SnowField snow, WeatherAirflow air) {
            if (disposed) return;
            lastState = state;
            activeAir = air;
            driftActive = state.Drifting > .001f || state.WindSpeed >= 2.5f;
            EnsurePrepared(view, snow);

            pendingTime = MathF.Min(pendingTime + MathF.Max(0f, dt), TickSeconds * 3f);
            while (pendingTime + 1e-7f >= TickSeconds) {
                pendingTime = MathF.Max(0f, pendingTime - TickSeconds);
                Step(state, time - pendingTime, TickSeconds, active, view, snow, air);
            }
            renderLead = pendingTime;
        }

        internal void Present(float interpolationSeconds) {
            renderLead = pendingTime + MathF.Max(0f, interpolationSeconds);
        }

        public int Collect(in WeatherState state, in WeatherRect view, int active, Span<SnowParticle> output) {
            if (disposed || activeSnow == null || output.IsEmpty || active <= 0) return 0;

            Snow.SnowField snow = activeSnow;
            WeatherGrid grid = snow.Grid;
            WeatherAirflow air = activeAir;
            int budget = Math.Min(Math.Clamp(active, 0, capacity), output.Length);
            if (budget <= 0) return 0;

            float viewW = view.Right - view.Left;
            float viewH = view.Top - view.Bottom;
            if (!(viewW > 0f && viewH > 0f)) return 0;
            float viewArea = viewW * viewH;

            float precip = MathF.Pow(SuspendedAmount(state), .45f);
            float diamond = PolarSky.DiamondDust(state);
            float crystalDensity = precip * (.76f + .24f * state.Gustiness) + diamond * .22f;
            float turbulence = MathF.Min(1.65f, state.WindSpeed * state.Gustiness * .10f);
            double presentTime = simTime + renderLead;

            // Fixed physical areal densities per 6m x 6m (36 m²) world tile — completely invariant to camera position & zoom!
            // Stratified across 3 true visual depth planes:
            //   Layer 1 (far background haze): subtle smaller low-alpha flakes moving at 0.62x parallax
            //   Layer 0 (midground primary): varied natural snowflakes & wind streaks at 1.00x
            //   Layer 3 (near-camera bokeh flurries): sparse larger bright crystals sweeping fast at 1.38x
            float wantL0 = precip > .001f ? Math.Clamp(precip * 42f, 0f, StrataPerTile) : 0f;
            float wantL1 = precip > .001f ? Math.Clamp(precip * 38f, 0f, StrataPerTile) : 0f;
            float wantL3 = crystalDensity > .002f ? Math.Clamp(crystalDensity * 20f, 0f, StrataPerTile) : 0f;
            float tileCountEst = MathF.Max(1f, viewArea * (InvTileMetres * InvTileMetres));
            float totalAtmEst = tileCountEst * (wantL0 + wantL1 + wantL3);

            // Reserve up to 18% of budget for Layer 2 surface saltation/drifting when active
            int driftReserve = driftActive ? Math.Min(budget / 5, (int)(viewW / DriftColumnMetres) * DriftSlotsPerColumn) : 0;
            int atmBudget = Math.Max(0, budget - driftReserve);
            float lodScale = totalAtmEst > atmBudget && totalAtmEst > 1f ? (atmBudget / totalAtmEst) * 0.96f : 1f;

            int written = 0;

            // Emit Layer 0 (midground), Layer 1 (far background), Layer 3 (near-camera bokeh flurries)
            if (wantL0 > 0.01f && written < atmBudget)
                written = CollectAtmosphericLayer(0, wantL0 * lodScale, precip, 0.94f, 0.020f, 0.68f, view, state, presentTime, turbulence, snow, grid, air, output, written, atmBudget);
            if (wantL1 > 0.01f && written < atmBudget)
                written = CollectAtmosphericLayer(1, wantL1 * lodScale, precip, 0.60f, 0.0115f, 0.26f, view, state, presentTime, turbulence, snow, grid, air, output, written, atmBudget);
            if (wantL3 > 0.01f && written < atmBudget)
                written = CollectAtmosphericLayer(3, wantL3 * lodScale, crystalDensity, 0.95f, 0.027f, 0.92f, view, state, presentTime, turbulence, snow, grid, air, output, written, atmBudget);

            // Emit Layer 2: world-space snow-surface drifting / saltation + Mi-8 rotor wash entrainment
            if (driftActive && written < budget)
                written = CollectDriftLayer(view, state, presentTime, snow, grid, air, output, written, budget);

            return written;
        }

        private int CollectAtmosphericLayer(
            byte layer,
            float targetPerTile,
            float densityAlpha,
            float layerGain,
            float sizeScale,
            float curlScale,
            in WeatherRect view,
            in WeatherState state,
            double time,
            float turbulence,
            Snow.SnowField snow,
            WeatherGrid grid,
            WeatherAirflow air,
            Span<SnowParticle> output,
            int written,
            int maxOut)
        {
            // Fade each stratum in continuously. An integer change in the LOD
            // budget must not promote a partly visible flake to full opacity.
            int slotsToTest = Math.Clamp((int)MathF.Ceiling(targetPerTile), 0, StrataPerTile);
            if (slotsToTest <= 0) return written;

            float persp = Perspective(layer);
            double ax = advectX[layer] + (double)state.Wind.X * persp * renderLead;
            double ay = advectY[layer] + (double)(state.Wind.Y - layerSettling[layer]) * persp * renderLead;

            // Pad tile range by 1.4 m to account for curl turbulence & flutter displacement without any edge clipping
            float pad = 1.4f + MathF.Min(7f, state.WindSpeed * persp * .14f);
            int tx0 = (int)Math.Floor((view.Left - pad - ax) * InvTileMetres);
            int tx1 = (int)Math.Floor((view.Right + pad - ax) * InvTileMetres);
            int ty0 = (int)Math.Floor((view.Bottom - pad - ay) * InvTileMetres);
            int ty1 = (int)Math.Floor((view.Top + pad - ay) * InvTileMetres);

            float maxAlpha = layer == 0 ? .96f : layer == 1 ? .88f : .86f;
            float baseSettling = layerSettling[layer];
            float invStrata = TileMetres / StrataSide;
            float coarsePad = 1.6f + turbulence * 0.6f;
            float cullLeft = view.Left - coarsePad, cullRight = view.Right + coarsePad;
            float cullBottom = view.Bottom - coarsePad, cullTop = view.Top + coarsePad;

            for (int ty = ty0; ty <= ty1 && written < maxOut; ty++) {
                double tileBaseY = ty * (double)TileMetres + ay;
                for (int tx = tx0; tx <= tx1 && written < maxOut; tx++) {
                    double tileBaseX = tx * (double)TileMetres + ax;
                    for (int s = 0; s < slotsToTest && written < maxOut; s++) {
                        uint h = TileHash(seed, layer, tx, ty, s);
                        float slotAlphaScale = WeatherNoise.Smooth(Math.Clamp(targetPerTile - s, 0f, 1f));
                        float jx = 0.12f + 0.76f * WeatherNoise.Unit(h ^ 0x9e3779b9u);
                        float jy = 0.12f + 0.76f * WeatherNoise.Unit(h ^ 0x85ebca6bu);
                        float bx = (float)(tileBaseX + (StrataOrderX[s] + jx) * invStrata);
                        float by = (float)(tileBaseY + (StrataOrderY[s] + jy) * invStrata);
                        if (bx < cullLeft || bx > cullRight || by < cullBottom || by > cullTop) continue;

                        // Per-flake settling differential wrapped seamlessly inside the 8m tile period
                        float diam = Math.Clamp(-MeanDiameter * MathF.Log(1f - .98f * WeatherNoise.Unit(h ^ 0xe3294af1u)), .35f, MaximumDiameter);
                        float phase = WeatherNoise.Unit(h ^ 0x28913364u) * MathF.Tau;
                        float flutterFreq = 3.8f + 2.8f * (phase * (1f / MathF.Tau));
                        float flutter = layer >= 2 ? 0f : Flutter * MathF.Sqrt(diam / MeanDiameter) * MathF.Sin((float)((time * flutterFreq + phase) % Math.Tau));

                        // Continuous world-space curl eddy + local aerodynamic flow (building wakes & Mi-8 rotor wash!)
                        Vec2 eddy = turbulence > 0f ? WeatherNoise.Curl(seed ^ 0xb5297a4du, bx * curlScale, by * curlScale, time) : default;
                        eddy = new Vec2(eddy.X, Math.Clamp(eddy.Y * .55f, -1.2f, 1.2f));
                        Vec2 disp = new(eddy.X * turbulence * 0.42f + flutter * 0.35f, eddy.Y * turbulence * 0.30f);

                        Vec2 world = new(bx + disp.X, by + disp.Y);
                        Vec2 localWind = air != null ? air.Sample(world) : state.Wind;
                        // Local rotor downwash / building wake smoothly displaces flakes from the uniform advection plane
                        Vec2 windDelta = localWind - state.Wind;
                        if (windDelta.LengthSquared() > 0.04f) {
                            world += windDelta * (0.14f * persp);
                        }

                        if (!view.Contains(world.X, world.Y)) continue;

                        float exposure = OutdoorExposure(grid, world);
                        if (exposure <= 0.01f) continue;
                        if (!grid.SegmentClear(world, world) || snow.InSnow(world)) continue;

                        float alpha = MathF.Min(MathF.Sqrt(densityAlpha) * exposure * layerGain * slotAlphaScale, maxAlpha);
                        if (alpha <= .004f) continue;

                        Vec2 vel = (localWind + eddy * turbulence + new Vec2(flutter, -baseSettling)) * persp;
                        byte variant = layer == 0 ? (byte)(h & 3) : layer == 1 ? (byte)(1 + (h % 5)) : (byte)(6 + (h & 1));
                        output[written++] = new SnowParticle {
                            Position = world,
                            Previous = world - vel * ExposureSeconds,
                            Size = diam * sizeScale,
                            Alpha = alpha,
                            Layer = layer,
                            Variant = variant
                        };
                    }
                }
            }
            return written;
        }

        private int CollectDriftLayer(
            in WeatherRect view,
            in WeatherState state,
            double time,
            Snow.SnowField snow,
            WeatherGrid grid,
            WeatherAirflow air,
            Span<SnowParticle> output,
            int written,
            int maxOut)
        {
            const float spanX = DriftColumnMetres * 2.5f;
            int c0 = (int)Math.Floor((view.Left - spanX) / DriftColumnMetres);
            int c1 = (int)Math.Ceiling((view.Right + 1f) / DriftColumnMetres);
            float viewMidY = (view.Bottom + view.Top) * 0.5f;
            float viewHalfH = (view.Top - view.Bottom) * 0.5f + MaximumDriftHeight + snow.MaximumDepth;
            // Integrated displacement keeps every grain continuous across gusts,
            // reversals and long rounds. Never multiply elapsed time by current wind.
            double driftDistance = (advectX[2] + state.Wind.X * (double)renderLead) * .85;

            for (int col = c0; col <= c1 && written < maxOut; col++) {
                float colBaseX = col * DriftColumnMetres;
                for (int slot = 0; slot < DriftSlotsPerColumn && written < maxOut; slot++) {
                    uint h = TileHash(seed ^ 0x4f1bbcdcu, 2, col, slot, 0);
                    float speedFactor = 0.65f + 0.55f * WeatherNoise.Unit(h ^ 0x3c6ef372u);
                    double phaseX = driftDistance * speedFactor / spanX + WeatherNoise.Unit(h ^ 0x9e3779b9u);
                    float progress = (float)(phaseX - Math.Floor(phaseX));
                    float x = colBaseX + progress * spanX;
                    float edge = WeatherNoise.Smooth(MathF.Min(1f, 8f * MathF.Min(progress, 1f - progress)));
                    if (x < view.Left || x > view.Right) continue;

                    int ground = snow.FindGround(new Vec2(x, viewMidY), viewHalfH, viewHalfH);
                    if (ground < 0) continue;
                    float airborne = snow.AirborneFraction(ground);
                    if (airborne <= 0.005f) continue;

                    float top = snow.TopAt(ground, x, includePrediction: true);
                    if (top < view.Bottom - MaximumDriftHeight || top > view.Top + 0.5f) continue;

                    Vec2 wind = air != null ? air.Sample(new Vec2(x, top + 0.08f)) : state.Wind;
                    bool suspended = WeatherNoise.Unit(h ^ 0x7f4a7c15u) < SuspendedShare;
                    Vec2 pos;
                    Vec2 vel;
                    float fade;

                    if (suspended) {
                        float band = SnowPhysics.SuspendedHeight(wind.X, WeatherNoise.Unit(h ^ 0x632be5abu));
                        float osc = 0.04f * MathF.Sin((float)(time * 3.2) + WeatherNoise.Unit(h ^ 0x1b873593u) * MathF.Tau);
                        pos = new Vec2(x, top + MathF.Max(0.02f, band + osc));
                        vel = wind - new Vec2(0f, SnowPhysics.FineSettling);
                        fade = 0.88f;
                    } else {
                        float hop = MathF.Min(MaximumDriftHeight, DriftHeight(wind.X) * WeatherNoise.Mix(.5f, 1.5f, WeatherNoise.Unit(h ^ 0xa511e9b3u)));
                        float lift = MathF.Sqrt(MathF.Max(0.01f, 2f * SnowPhysics.Gravity * hop));
                        float flightDur = MathF.Max(0.12f, 2f * lift / SnowPhysics.Gravity);
                        // Lock the bounce to distance, including when flight duration
                        // varies with local wind. Fade at landing and at slot wrap.
                        double cycles = phaseX * 2.0 + WeatherNoise.Unit(h ^ 0x68e31da4u);
                        float tPhase = (float)(cycles - Math.Floor(cycles)) * flightDur;
                        float hy = lift * tPhase - 0.5f * SnowPhysics.Gravity * tPhase * tPhase;
                        pos = new Vec2(x, top + 0.004f + MathF.Max(0f, hy));
                        vel = new Vec2(wind.X * .85f, lift - SnowPhysics.Gravity * tPhase);
                        fade = MathF.Sin(Math.Clamp(tPhase / flightDur, 0f, 1f) * MathF.PI);
                    }

                    if (!view.Contains(pos.X, pos.Y)) continue;
                    float exposure = OutdoorExposure(grid, pos);
                    if (exposure <= 0.01f || !grid.SegmentClear(pos, pos) || snow.InSnow(pos)) continue;

                    float alpha = Math.Clamp(airborne * 1.35f * exposure * edge * fade * (1f + state.Drifting * .75f), 0f, .86f);
                    if (alpha <= 0.005f) continue;

                    float diam = Math.Clamp(-MeanDiameter * MathF.Log(1f - .98f * WeatherNoise.Unit(h ^ 0xe3294af1u)), .35f, MaximumDiameter) * (suspended ? .42f : 1f);
                    output[written++] = new SnowParticle {
                        Position = pos,
                        Previous = pos - vel * ExposureSeconds,
                        Size = diam * .012f,
                        Alpha = alpha,
                        Layer = 2,
                        Variant = (byte)(6 + (h & 1))
                    };
                }
            }
            return written;
        }

        public void Dispose() { disposed = true; }
    }
}
