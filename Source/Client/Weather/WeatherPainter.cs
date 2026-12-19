using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Rendering;

namespace Vostok.Weather {
    public sealed class WeatherPainter : IDisposable {
        private const int FullSkyWidth = 1920, FullSkyHeight = 1080;
        private const int BatchCapacity = WeatherParticles.DrawBudget + VostokWeatherWake.Capacity + VostokFootDebris.Capacity;
        private const int MaskSide = WeatherViewField.MaximumSide, GustSide = WeatherViewField.MaximumGustSide;
        private static readonly Vector3 FogAlbedo = new Vector3(.86f, .9f, .96f);
        private readonly GraphicsDevice device;
        private readonly Texture2D mask, gustMask, radial, white, flakeAtlas, windTile;
        private readonly uint[] maskTransfer = new uint[MaskSide * MaskSide];
        private readonly Color[] whitePixels = [Color.White], radialPixels = new Color[4096], atlasPixels;
        private readonly SnowWindTile potential;
        private bool restoreTextures;
        private Vector4 fieldExtent;
        private RenderTarget2D sky;
        private readonly RenderTarget2D atmosphere;
        private readonly float skyScale;
        private float cachedSun = float.NaN, cachedAzimuth, cachedHaze, cachedExposure;
        private Radiance cachedZenith, cachedSunlight;
        public const double SkyRefreshSeconds = .033;
        private const float SkyKeyTolerance = 4e-3f;
        private readonly float[] skyKey = new float[22], skyDrawnKey = new float[22];
        private double skyDrawnAt = double.NaN;
        private readonly WeatherViewField fallbackField;
        private WeatherViewField uploadedField;
        private ulong uploadedRevision, uploadedGustRevision;
        private WeatherRect maskArea, gustArea;
        internal long UploadedBytes { get; private set; }
        internal long VertexBytes => (cover?.UploadedBytes ?? 0) + (weatherBatch?.UploadedBytes ?? 0);
        internal long AtmosphericDrawCalls => weatherBatch?.DrawCalls ?? 0;
        internal long SnowSectionsBuilt => cover?.SectionsBuilt ?? 0;
        internal long SnowSlicesBuilt => cover?.SlicesBuilt ?? 0;
        internal long SkyUpdates { get; private set; }
        internal long AtmosphereUpdates { get; private set; }
        internal SnowParticles Particles { set => cover.Particles = value; }
        // Authored path lengths along a parallel view ray, not distances in the
        // XY playfield. DrawMap supplies no per-object depth at this stage.
        internal const float ForegroundAirMetres = 1.5f, ActionAirMetres = 4.5f;
        private float sunViewCosine;
        private readonly SpriteBatch screenBatch;
        // The game fork has no BlendState.AlphaBlend singleton. WeatherPS
        // outputs premultiplied scatter, unlike the straight flake atlas.
        private readonly BlendState scatterOver = new() {
            ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.InverseSourceAlpha,
            AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.InverseSourceAlpha
        };
        private readonly Effect fog, skyShader;
        private bool disposed;
        private readonly EffectTechnique farWeatherTech, midWeatherTech, weatherTech, preLightFlakeTech, flakeTech;
        private readonly EffectParameter transform, fogColor, farAlbedoParam, driftAlbedoParam, farOpticsParam, midOpticsParam, nearOpticsParam, paletteControlParam, layerOptics, windSettings, cameraSettings, snowSettings, crystals, weatherPhase, weatherCycle, cameraBasis, maskBounds, fogTexture, gustTexture, gustBounds, materialPass, particleTint, flakeAtlasParam, sceneLighting, lightScreen, airSource;
        private readonly EffectParameter tileTexture, zoneWindow, activeArea, flakeProfile, minimumPixels, debrisPhase;
        private readonly EffectParameter skyTransform, sunMoon, rayleigh, mie, observer, conditions, motion, skyCrystals, emission, ambient, sunlight, skyView, ozone, skyHaze;
        private ArcticAtmosphereProfile frameOptics;
        private readonly float altitudeKm, latitude;
        private readonly int baseMaskWidth;
        private readonly uint seed;
        private WeatherRect view, zone, skyRegion;
        private float skylineY;
        private Vector2 sunDirection;
        internal int VisibleFlakes => weatherBatch?.Count ?? 0;
        private Vector3 skyTint = Vector3.One;
        private readonly SnowSurfaceRenderer cover;
        private double visualAge, windTravel, verticalTravel, drawOriginX, drawOriginY;
        private readonly SnowParticle[] flakeBuffer = new SnowParticle[BatchCapacity];
        private readonly VostokWeatherBatch weatherBatch;
        private bool preparedFlakes, splitFlakesDrawn;
#if CLIENT && SNOW_RD
        // At most one successful DrawMap can lend its actual atmospheric
        // sample slice to the inspector. No material/device is read back.
        private int submittedSamples = -1;
        internal void BeginInspectionFrame() => submittedSamples = -1;
        internal bool TakeInspection(out ReadOnlySpan<SnowParticle> sample) {
            sample = submittedSamples < 0 ? default : flakeBuffer.AsSpan(0, submittedSamples);
            bool available = submittedSamples >= 0;
            submittedSamples = -1;
            return available;
        }
#endif
        private Vector2 batchCentre;

        public WeatherPainter(GraphicsDevice device, int maskWidth, int maskHeight, byte[] shader, byte[] skyBytes, byte[] snowBytes, uint seed, float altitudeMetres, float latitudeDegrees, float skyScale = 1) {
            altitudeKm = altitudeMetres / 1000; latitude = latitudeDegrees * (MathF.PI / 180);
            this.device = device;
            baseMaskWidth = maskWidth; this.seed = seed; this.skyScale = skyScale;
            fallbackField = WeatherClient.PreparedField ?? new WeatherViewField();
            potential = WeatherClient.AtmosphericParticles?.Gusts ?? new SnowWindTile(seed);
            try {
                EnsureSkyTarget();
                mask = new Texture2D(device, MaskSide, MaskSide);
                gustMask = new Texture2D(device, GustSide, GustSide, false, SurfaceFormat.Single);
                windTile = new Texture2D(device, SnowWindTile.Side, SnowWindTile.Side);
                white = new Texture2D(device, 1, 1);
                radial = new Texture2D(device, 64, 64);
                for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) {
                    float dx = (x - 31.5f) / 31.5f, dy = (y - 31.5f) / 31.5f;
                    float r2 = dx * dx + dy * dy, r = MathF.Sqrt(r2);
                    float theta = MathF.Atan2(dy, dx);
                    float hex = 1f + .16f * MathF.Cos(theta * 6f) * Math.Clamp(r * 2.2f, 0f, 1f);
                    float cr2 = r2 / (hex * hex);
                    float core = MathF.Exp(-cr2 * 10.5f) * .78f + MathF.Exp(-cr2 * 3.1f) * .22f;
                    radialPixels[y * 64 + x] = new Color(1f, 1f, 1f, core * Math.Clamp((1 - cr2) * 8, 0, 1));
                }
                atlasPixels = BuildFlakeAtlas();
                flakeAtlas = new Texture2D(device, 256, 128, false, SurfaceFormat.Color);
                UploadStatic();
                weatherBatch = new VostokWeatherBatch(device, BatchCapacity);
                screenBatch = new SpriteBatch(device);
                fog = new Effect(device, shader);
                transform = Param(fog, "MatrixTransform"); fogColor = Param(fog, "FogColor");
                farAlbedoParam = Param(fog, "FarAlbedo"); driftAlbedoParam = Param(fog, "DriftAlbedo");
                farOpticsParam = Param(fog, "FarOptics"); midOpticsParam = Param(fog, "MidOptics");
                nearOpticsParam = Param(fog, "NearOptics"); paletteControlParam = Param(fog, "PaletteControl");
                layerOptics = Param(fog, "LayerOptics"); windSettings = Param(fog, "WindSettings"); cameraSettings = Param(fog, "CameraSettings"); snowSettings = Param(fog, "SnowSettings"); crystals = fog.Parameters["Crystals"];
                cameraBasis = Param(fog, "CameraBasis"); maskBounds = Param(fog, "MaskBounds");
                fogTexture = Param(fog, "Texture");
                sceneLighting = Param(fog, "SceneLighting");
                airSource = Param(fog, "AirSource");
                lightScreen = Param(fog, "LightScreen");
                gustTexture = Param(fog, "GustTexture"); gustBounds = Param(fog, "GustBounds");
                materialPass = Param(fog, "MaterialPass"); particleTint = Param(fog, "ParticleTint"); flakeAtlasParam = Param(fog, "FlakeAtlas");
                tileTexture = fog.Parameters["WindTile"]; zoneWindow = fog.Parameters["ZoneWindow"];
                activeArea = Param(fog, "FieldExtent"); flakeProfile = Param(fog, "FlakeProfile");
                debrisPhase = Param(fog, "DebrisPhase");
                minimumPixels = Param(fog, "MinimumPixels");
                flakeProfile.SetValue(new Vector4(SnowFlake.PixelCoverage, SnowFlake.MaximumAspect, .5f / MaskSide, .5f / GustSide));
                minimumPixels.SetValue(new Vector4(SnowFlake.MinimumPixels(0), SnowFlake.MinimumPixels(1),
                    SnowFlake.MinimumPixels(2), SnowFlake.MinimumPixels(3)));
                flakeAtlasParam.SetValue(flakeAtlas);
                weatherPhase = fog.Parameters["WeatherPhase"]; weatherCycle = fog.Parameters["WeatherCycle"];
                farWeatherTech = fog.Techniques["FarColumnOver"] ?? throw new InvalidOperationException("Weather MGFX missing FarColumnOver");
                midWeatherTech = fog.Techniques["MidSpindrift"] ?? throw new InvalidOperationException("Weather MGFX missing MidSpindrift");
                weatherTech = fog.Techniques["ColumnOver"] ?? throw new InvalidOperationException("Weather MGFX missing ColumnOver");
                preLightFlakeTech = fog.Techniques["PreLightFlakes"] ?? throw new InvalidOperationException("Weather MGFX missing PreLightFlakes");
                flakeTech = fog.Techniques["ApertureFlakes"] ?? throw new InvalidOperationException("Weather MGFX missing ApertureFlakes");
                fog.CurrentTechnique = weatherTech;
                skyShader = new Effect(device, skyBytes);
                skyTransform = Param(skyShader, "MatrixTransform"); sunMoon = Param(skyShader, "SunMoon"); rayleigh = Param(skyShader, "Rayleigh"); mie = Param(skyShader, "Mie"); observer = Param(skyShader, "Observer");
                conditions = Param(skyShader, "Conditions"); motion = Param(skyShader, "Motion"); skyCrystals = Param(skyShader, "Crystals"); emission = Param(skyShader, "Emission"); ambient = Param(skyShader, "Ambient"); sunlight = Param(skyShader, "Sunlight"); skyView = Param(skyShader, "View"); ozone = Param(skyShader, "Ozone"); skyHaze = Param(skyShader, "Haze");
                skyShader.CurrentTechnique = skyShader.Techniques["MeteredBackdrop"] ?? throw new InvalidOperationException("Sky MGFX missing MeteredBackdrop");
                if (skyShader.Techniques["Atmosphere"] != null) {
                    atmosphere = new RenderTarget2D(device, 1024, 128, false, SurfaceFormat.HalfVector4, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
                    Param(skyShader, "AtmosphereSize").SetValue(new Vector2(atmosphere.Width, atmosphere.Height));
                }
                cover = new SnowSurfaceRenderer(device, snowBytes);
                device.DeviceResetting += Reset;
            } catch { Dispose(); throw; }
        }
        private static EffectParameter Param(Effect effect, string name) => effect.Parameters[name] ?? throw new InvalidOperationException("MGFX parameter missing: " + name);
        private static Vector4 Colour(Radiance c) => new Vector4(c.R, c.G, c.B, 1);
        public void Prepare(Vostok.Weather.Snow.SnowField snow, in WeatherRect zoneBounds, in WeatherRect cameraView, in WeatherRect bounds, Vec2 observer, in WeatherState state, in SolarState sun, double seconds, double day, float dayOfYear, LightColor sceneLight, WeatherAirflow air, float skyline) {
            fallbackField.Prepare(snow, bounds, baseMaskWidth, state, air);
            PrepareSnowCover(snow, bounds);
            Prepare(fallbackField, zoneBounds, cameraView, bounds, observer, state, sun, seconds, day, dayOfYear, sceneLight, skyline);
        }
        internal void Prepare(WeatherViewField field, in WeatherRect zoneBounds, in WeatherRect cameraView, in WeatherRect bounds, Vec2 observer, in WeatherState state, in SolarState sun, double seconds, double day, float dayOfYear, LightColor sceneLight, float skyline, bool hasMask = true, WeatherParticles pool = null) {
            using var span = FrameProfiler.Section(ProfileSection.Weather);
            if (restoreTextures) UploadStatic();
            weatherBatch.BeginFrame();
            preparedFlakes = false;
            splitFlakesDrawn = false;
            view = bounds; zone = zoneBounds; skylineY = skyline; sunDirection = new Vector2(-sun.Sun.X, sun.Sun.Y);
            sunViewCosine = MathF.Cos(sun.Azimuth) * MathF.Cos(sun.Altitude);
            // Fog and flakes use the same fixed-step clock and integrated
            // displacement. Redrawing (including the bloom mask), changing
            // quality or correcting the server clock cannot advance them.
            (drawOriginX, drawOriginY) = WeatherClient.AbsoluteMetres(WeatherMap.DrawFrame);
            var optical = pool ?? WeatherClient.AtmosphericParticles;
            visualAge = optical?.PresentationTime ?? 0;
            windTravel = optical?.WindTravel ?? 0;
            verticalTravel = optical?.VerticalTravel ?? 0;
            frameOptics = ArcticAtmosphereProfile.Evaluate(state, sun, sceneLight, skyTint, WeatherService.Config?.HazeStrength ?? .72f);
            RenderSky(cameraView, observer, state, sun, seconds, day, dayOfYear, sceneLight);
            frameOptics = ArcticAtmosphereProfile.Evaluate(state, sun, sceneLight, skyTint, WeatherService.Config?.HazeStrength ?? .72f);
            if (hasMask && field != null && field.Width > 0) Upload(field);
            else { maskArea = default; gustArea = default; fieldExtent = Vector4.One; }
        }
        private void UploadStatic() {
            white.SetData(whitePixels);
            radial.SetData(radialPixels);
            flakeAtlas.SetData(atlasPixels);
            windTile.SetData(potential.Pixels);
            restoreTextures = false;
        }

        private void Upload(WeatherViewField field) {
            bool ownerChanged = !ReferenceEquals(uploadedField, field);
            maskArea = field.Bounds; gustArea = field.GustBounds;
            int width = field.Width, height = field.Height;
            fieldExtent = new Vector4(width / (float)MaskSide, height / (float)MaskSide,
                field.GustWidth / (float)GustSide, field.GustHeight / (float)GustSide);
            if (ownerChanged || uploadedRevision != field.Revision) {
                int x = 0, y = 0, w = width, h = height;
                if (!ownerChanged && field.DirtyRegion(uploadedRevision, out int x0, out int y0, out int dw, out int dh)) {
                    x = x0; y = y0; w = dw; h = dh;
                }
                int count = w * h;
                var region = new Rectangle(x, y, w, h);
                if (w == width) mask.SetData(0, region, field.Pixels, y * width, count);
                else {
                    for (int row = 0; row < h; row++)
                        Array.Copy(field.Pixels, (y + row) * width + x, maskTransfer, row * w, w);
                    mask.SetData(0, region, maskTransfer, 0, count);
                }
                UploadedBytes += count * 4L;
                uploadedRevision = field.Revision;
                field.Uploaded();
            }
            if (ownerChanged || uploadedGustRevision != field.GustRevision) {
                var region = new Rectangle(0, 0, field.GustWidth, field.GustHeight);
                int count = region.Width * region.Height;
                gustMask.SetData(0, region, field.GustPixels, 0, count);
                UploadedBytes += count * 4L; uploadedGustRevision = field.GustRevision;
            }
            uploadedField = field;
        }

        private static Color[] BuildFlakeAtlas() {
            const int tile = 64, cols = 4, rows = 2, w = tile * cols, h = tile * rows;
            var pixels = new Color[w * h];
            for (int ty = 0; ty < rows; ty++) for (int tx = 0; tx < cols; tx++) {
                int id = ty * cols + tx;
                float rot = id * .79f + .31f;
                for (int y = 0; y < tile; y++) for (int x = 0; x < tile; x++) {
                    float px = (x - 31.5f) / 29f, py = (y - 31.5f) / 29f;
                    float r = MathF.Sqrt(px * px + py * py);
                    float th = MathF.Atan2(py, px) + rot;
                    float a = 0f;
                    if (id < 4) {
                        float lobes = 1f + .16f * MathF.Cos(th * 3f + id * 1.1f) + .11f * MathF.Sin(th * 5f - id * .7f) + .07f * MathF.Cos(th * 6f);
                        float d = r / lobes;
                        float puff = MathF.Exp(-d * d * 2.5f);
                        float c1x = px - .20f * MathF.Cos(rot), c1y = py - .20f * MathF.Sin(rot);
                        float c2x = px + .16f * MathF.Cos(rot + 2.1f), c2y = py + .16f * MathF.Sin(rot + 2.1f);
                        float c3x = px + .14f * MathF.Cos(rot + 4.2f), c3y = py + .14f * MathF.Sin(rot + 4.2f);
                        float agg = MathF.Max(MathF.Exp(-(c1x * c1x + c1y * c1y) * 6.2f) * .90f,
                            MathF.Max(MathF.Exp(-(c2x * c2x + c2y * c2y) * 7.2f) * .84f, MathF.Exp(-(c3x * c3x + c3y * c3y) * 8.0f) * .78f));
                        a = MathF.Max(puff, agg) * (1f - SmoothStep(.72f, 1.0f, r));
                    } else if (id < 6) {
                        float sx = id == 5 ? px * .84f : px * 1.04f, sy = id == 5 ? py * 1.24f : py * .94f;
                        float sr = MathF.Sqrt(sx * sx + sy * sy);
                        float mod = 1f + .14f * MathF.Cos(th * 4f + id) + .09f * MathF.Sin(th * 6f);
                        float sd = sr / mod;
                        float core = MathF.Exp(-sd * sd * 3.0f);
                        float halo = MathF.Exp(-sr * sr * 1.8f) * .48f;
                        a = MathF.Max(core, halo) * (1f - SmoothStep(.72f, .99f, r));
                    } else {
                        float gx = px * .92f + (id == 7 ? .06f : -.05f), gy = py * 1.22f + (id == 7 ? -.04f : .04f);
                        float r2 = gx * gx + gy * gy;
                        float g1 = MathF.Exp(-r2 * 2.8f);
                        float dx2 = px - .18f, dy2 = py + .10f;
                        float g2 = MathF.Exp(-(dx2 * dx2 + dy2 * dy2) * 6.8f) * .76f;
                        a = Math.Clamp(MathF.Max(g1, g2) * (1f - SmoothStep(.68f, .99f, MathF.Sqrt(r2))), 0f, 1f);
                    }
                    float lum = .94f + .06f * a;
                    pixels[(ty * tile + y) * w + (tx * tile + x)] = new Color(lum, lum, lum, Math.Clamp(a, 0f, 1f));
                }
            }
            return pixels;
        }
        private static float SmoothStep(float e0, float e1, float x) { float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f); return t * t * (3f - 2f * t); }
        private void Reset(object sender, EventArgs e) {
#if CLIENT && SNOW_RD
            submittedSamples = -1;
#endif
            uploadedField = null; cachedSun = float.NaN; skyDrawnAt = double.NaN;
            restoreTextures = true;
            preparedFlakes = false;
            splitFlakesDrawn = false;
        }
        public const float BackdropMetres = 2000, DriftLayerMetres = 15, StarScale = 150, SiderealRate = 1.00273790935f;
        private void EnsureSkyTarget() {
            PresentationParameters presentation = device.PresentationParameters;
            int width = Math.Max(256, (int)(Math.Min(FullSkyWidth, presentation.BackBufferWidth) * skyScale));
            int height = Math.Max(144, (int)(Math.Min(FullSkyHeight, presentation.BackBufferHeight) * skyScale));
            if (sky is { IsDisposed: false } && sky.Width == width && sky.Height == height && !sky.IsContentLost) return;
            var target = new RenderTarget2D(device, width, height, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            sky?.Dispose(); sky = target; skyDrawnAt = double.NaN;
        }

        private void RenderSky(in WeatherRect camera, Vec2 skyAnchor, in WeatherState state, in SolarState sun, double seconds, double day, float dayOfYear, LightColor sceneLight) {
            EnsureSkyTarget();
            float haze = PolarAtmosphere.Mie(state.Humidity, state.Snowfall);
            float sunRightAscension = MathF.Tau * (dayOfYear - 80) / 365.25f;
            float sidereal = sunRightAscension + MathF.Tau * SiderealRate * (float)(day - Math.Floor(day) - .5);
            float activity = PolarSky.AuroraActivity(seed, seconds);
            float azimuth = -MathF.IEEERemainder(sun.Azimuth, MathF.Tau);
            float moonAzimuth = -MathF.IEEERemainder(sun.MoonAzimuth, MathF.Tau);
            skyRegion = camera;
            // Fixed angular FOV from backbuffer aspect (zero zoom breathing or cursor-look sky motion!).
            float aspect = Math.Clamp(sky.Width / (float)Math.Max(1, sky.Height), .6f, 3.2f);
            const float vertical = 0.62f;
            float horizontal = Math.Clamp(vertical * aspect, 0.65f, 1.85f);
            float zoneCentreX = (zone.Left + zone.Right) * .5f;
            float centreAzimuth = (skyAnchor.X - zoneCentreX) * (1f / 1600f);
            float elevation = Math.Clamp(.11f + (skyAnchor.Y - skylineY) * (1f / 420f), -.16f, .55f);
            bool airChanged = !(MathF.Abs(sun.Altitude - cachedSun) <= .0012f && MathF.Abs(azimuth - cachedAzimuth) <= .0012f &&
                MathF.Abs(haze - cachedHaze) <= (PolarAtmosphere.HazyMie - PolarAtmosphere.CleanMie) / 256) || atmosphere?.IsContentLost == true;
            if (!SkyStale(state, sun, dayOfYear, sceneLight, activity, sidereal, seconds, centreAzimuth, elevation, horizontal, vertical, airChanged)) return;
            if (airChanged) {
                cachedSun = sun.Altitude; cachedAzimuth = azimuth; cachedHaze = haze;
                cachedExposure = PolarAtmosphere.Exposure(azimuth, cachedSun, altitudeKm, cachedHaze);
                cachedZenith = PolarAtmosphere.Scatter(0, MathF.PI / 2 - .01f, azimuth, cachedSun, altitudeKm, cachedHaze);
                cachedSunlight = PolarAtmosphere.Sunlight(cachedSun, altitudeKm, cachedHaze);
            }
            using (GraphicsPass.Capture(device)) {
                skyTransform.SetValue(Matrix.CreateOrthographicOffCenter(0, 1, 1, 0, 0, 1));
                sunMoon.SetValue(new Vector4(azimuth, sun.Altitude, moonAzimuth, sun.MoonAltitude));
                rayleigh.SetValue(new Vector4(PolarAtmosphere.RayleighR, PolarAtmosphere.RayleighG, PolarAtmosphere.RayleighB, PolarAtmosphere.RayleighHeight));
                mie.SetValue(new Vector4(cachedHaze, PolarAtmosphere.MieHeight, PolarAtmosphere.MieAsymmetry, PolarAtmosphere.SunIntensity));
                observer.SetValue(new Vector4(altitudeKm, cachedExposure, latitude, sidereal));
                ozone.SetValue(new Vector4(PolarAtmosphere.OzoneR, PolarAtmosphere.OzoneG, PolarAtmosphere.OzoneB, 0));
                skyView.SetValue(new Vector4(horizontal, vertical, elevation, centreAzimuth));
                conditions.SetValue(new Vector4(state.Cloud, 1 - sun.Twilight, activity, state.Drifting));
                // Sky FBM uses non-integral frequencies and has no shared
                // 1024 m period. Never fold a signed trajectory before those
                // scales. Sky animation uses the local optical clock; the
                // calendar and astronomical ephemeris stay server-owned.
                motion.SetValue(new Vector4((float)visualAge, (float)(windTravel * .0018),
                    (float)(verticalTravel * .0012), sun.MoonPhase));
                skyCrystals.SetValue(new Vector4(PolarSky.DiamondDust(state), state.Snowfall, StarScale, 0));
                float daySky = WeatherService.Config?.DaySkyBrightness ?? 1f;
                // Shared single-source-of-truth distant sky optical depth & horizon tint with weather.fx FarAlbedo.
                Vector3 horizonMist = frameOptics.FarAlbedo;
                skyHaze.SetValue(new Vector4(frameOptics.SkyHazeDepth,
                    horizonMist.X * LightMapGain * sceneLight.R,
                    horizonMist.Y * LightMapGain * sceneLight.G,
                    horizonMist.Z * LightMapGain * sceneLight.B));
                Radiance up = cachedZenith;
                ambient.SetValue(Colour(up)); sunlight.SetValue(Colour(cachedSunlight));
                Vector3 blue = new Vector3(up.R, up.G, up.B) / MathF.Max(1e-5f, MathF.Max(up.R, MathF.Max(up.G, up.B)));
                skyTint = Vector3.Lerp(Vector3.Lerp(Vector3.One, blue, .3f), new Vector3(.92f, .94f, .97f), Math.Clamp(state.Cloud, 0, 1));
                // Emissive sky composites directly AFTER LightMap * 2 via exact scene coverage
                // (never pre-boosted/clipped by 1/(2*sceneLight) in 8-bit UNORM!).
                emission.SetValue(new Vector4(daySky, daySky, daySky, 1));
                if (atmosphere != null && airChanged) {
                    device.Textures[0] = null; device.SetRenderTarget(atmosphere);
                    skyShader.CurrentTechnique = skyShader.Techniques["Atmosphere"];
                    screenBatch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, skyShader);
                    screenBatch.Draw(white, new Rectangle(0, 0, 1, 1), Color.White); screenBatch.End();
                    AtmosphereUpdates++;
                }
                device.SetRenderTarget(sky); skyShader.CurrentTechnique = skyShader.Techniques["MeteredBackdrop"];
                screenBatch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, skyShader);
                screenBatch.Draw(atmosphere ?? white, new Rectangle(0, 0, 1, 1), Color.White);
                screenBatch.End();
                SkyUpdates++;
            }
        }

        private bool SkyStale(in WeatherState state, in SolarState sun, float dayOfYear, LightColor sceneLight, float activity, float sidereal, double seconds, float centreAzimuth, float elevation, float horizontal, float vertical, bool airChanged) {
            float[] key = skyKey;
            key[0] = state.Cloud; key[1] = state.Drifting; key[2] = state.Snowfall; key[3] = state.Extinction; key[4] = state.Humidity; key[5] = state.Frost;
            key[6] = sun.Altitude; key[7] = sun.Azimuth; key[8] = sun.MoonAltitude; key[9] = sun.MoonAzimuth; key[10] = sun.MoonPhase; key[11] = sun.Twilight;
            key[12] = dayOfYear; key[13] = sceneLight.R; key[14] = sceneLight.G; key[15] = sceneLight.B; key[16] = activity; key[17] = sidereal;
            key[18] = centreAzimuth; key[19] = elevation; key[20] = horizontal; key[21] = vertical;

            bool stale = airChanged || double.IsNaN(skyDrawnAt) || seconds < skyDrawnAt || seconds - skyDrawnAt >= SkyRefreshSeconds;
            for (int i = 0; i < key.Length && !stale; i++) {
                float tol = i >= 18 ? 1e-5f : SkyKeyTolerance;
                stale = !(MathF.Abs(key[i] - skyDrawnKey[i]) <= tol);
            }
            if (!stale) return false;
            Array.Copy(key, skyDrawnKey, key.Length); skyDrawnAt = seconds;
            return true;
        }
        public const float LightMapGain = 2, DarkestLightMap = .055f;
        private static Vector3 UnlitRgb(LightColor sceneLight) {
            // The background passes through the native 2x multiply once.
            // At night converge to luminance to avoid tinting the aurora.
            float luma = MathF.Max(DarkestLightMap, sceneLight.Luma);
            float nightBlend = Math.Clamp((0.18f - sceneLight.Luma) / 0.13f, 0f, 1f);
            float r = MathF.Max(DarkestLightMap, sceneLight.R + (luma - sceneLight.R) * (nightBlend * 0.88f));
            float g = MathF.Max(DarkestLightMap, sceneLight.G + (luma - sceneLight.G) * (nightBlend * 0.88f));
            float b = MathF.Max(DarkestLightMap, sceneLight.B + (luma - sceneLight.B) * (nightBlend * 0.88f));
            const float MaxNightGain = 6.5f;
            return new Vector3(
                MathF.Min(MaxNightGain, 1f / (LightMapGain * r)),
                MathF.Min(MaxNightGain, 1f / (LightMapGain * g)),
                MathF.Min(MaxNightGain, 1f / (LightMapGain * b)));
        }

        public const float FieldOfView = 2.6f;
        public Texture2D Sky => sky;
        internal WeatherRect SkyRegion => skyRegion;
        public void DrawSky(SpriteBatch batch, float units, Vector2 origin = default) =>
            batch.Draw(sky, new Vector2(skyRegion.Left * units + origin.X, -skyRegion.Top * units - origin.Y), null, Color.White, 0, Vector2.Zero,
                new Vector2((skyRegion.Right - skyRegion.Left) * units / sky.Width, (skyRegion.Top - skyRegion.Bottom) * units / sky.Height), SpriteEffects.None, .99999f);
        public void DrawSnow(Vostok.Weather.Snow.SnowField snow, in WeatherState state, Matrix world, float units, float pixelsPerMetre, float layer = -1f)
        {
            if (snow == null) return;
            if (layer >= 1.5f)
            {
                cover.Draw(snow, view, state, sunDirection, skyTint, world, units, pixelsPerMetre, mask: false, passLayer: 2f);
                return;
            }
            if (layer <= 0f)
            {
                cover.Draw(snow, view, state, sunDirection, skyTint, world, units, pixelsPerMetre, mask: false, passLayer: 0f);
            }
            if (layer != 0f)
            {
                cover.Draw(snow, view, state, sunDirection, skyTint, world, units, pixelsPerMetre, mask: false, passLayer: 1f);
                cover.DrawRotor(view, state, sunDirection, skyTint, world, units, pixelsPerMetre);
            }
        }
        internal void DrawSnowPass1DiagnosticMask(Vostok.Weather.Snow.SnowField snow, in WeatherState state, Matrix world, float units, float pixelsPerMetre)
        {
            if (snow == null) return;
            cover.Draw(snow, view, state, sunDirection, skyTint, world, units, pixelsPerMetre, mask: false, passLayer: 1f, debugPass1Highlight: true);
        }
        internal void PrepareSnowCover(Snow.SnowField snow, in WeatherRect bounds) => cover.PrepareCoverFrame(snow, bounds);
        internal void InvalidateSnowCover() => cover.InvalidateCoverFrame();
        internal bool SnowCoverReady(Snow.SnowField snow) => cover.CoverFrameReady(snow);
        internal bool TryReadPackedCover(Snow.SnowField snow, int support, float x, out PackedSnowCover sample) =>
            cover.TryReadPackedCover(snow, support, x, out sample);
        internal bool TryReloadSnowMaterial(byte[] shaderBytes, out string error)
        {
            if (cover == null) { error = "SnowSurfaceRenderer not initialized"; return false; }
            return cover.TryReloadMaterial(shaderBytes, out error);
        }
        internal void DrawContactEffects(Snow.SnowField snow, Matrix world, float pixelsPerMetre) =>
            cover.DrawContactEffects(snow, view, world, WeatherService.UnitsPerMetre, pixelsPerMetre);
        internal RenderTarget2D BloomSource(RenderTarget2D source, Snow.SnowField snow, WeatherParticles pool, int active, in WeatherState state, double seconds, Matrix world, float units, float pixelsPerMetre, bool immersed, bool drawSnow) {
            bool hasAtmo = immersed && (weatherBatch.Count > 0 ||
                drawSnow && (state.Extinction > .03f || state.Drifting > .08f || state.Snowfall > .05f));
            // Work from the already lit, LOS-composited scene. Replaying
            // character and inventory draw calls here breaks occlusion,
            // masks held sources and allocates for every wearable.
            return cover.BloomSource(source, snow, view, state, sunDirection, skyTint, world, units,
                pixelsPerMetre, drawSnow, hasAtmo, this);
        }

        // Black coverage on the separate bloom input, never a second real
        // lighting pass. The original DrawMap target remains untouched.
        internal void DrawBloomMask(RenderTarget2D target, in WeatherState state, in Matrix world,
            float units, float pixelsPerMetre) {
            DrawAtmosphere(target.Width, target.Height, new Rectangle(0, 0, target.Width, target.Height),
                state, visualAge, pixelsPerMetre, world, units, mask: true);
            if (weatherBatch.Count > 0)
                DrawPreparedFlakesRange(flakeTech, splitFlakesDrawn ? 5 : 0, splitFlakesDrawn ? 1 : 6, state, world, units, pixelsPerMetre, mask: true);
        }
        public void DrawBlood(SpriteBatch batch, ReadOnlySpan<SnowBloodDrop> drops, float units, float pixelsPerMetre) {
            float diameter = MathF.Max(SnowBlood.Radius * 2, 1.2f / MathF.Max(1, pixelsPerMetre));
            for (int i = 0; i < drops.Length; i++) {
                ref readonly SnowBloodDrop drop = ref drops[i];
                Vec2 motion = drop.Position - drop.Previous;
                float length = MathF.Min(.12f, motion.Length());
                float angle = MathF.Atan2(-motion.Y, motion.X);
                batch.Draw(radial, new Vector2(drop.Position.X * units, -drop.Position.Y * units), null, new Color(.6f, .004f, .015f, .9f), angle,
                    new Vector2(32), new Vector2((diameter + length) * units / 64, diameter * units / 64), SpriteEffects.None, .001f);
            }
        }
        private void EnsurePreparedFlakes(Snow.SnowField snow, WeatherParticles pool, int active, in WeatherState state, bool mask) {
            if (preparedFlakes) return;
            WeatherRect bounds = skyRegion.Right > skyRegion.Left && skyRegion.Top > skyRegion.Bottom ? skyRegion : view;
            batchCentre = new Vector2(bounds.Left + .5f * (bounds.Right - bounds.Left),
                bounds.Bottom + .5f * (bounds.Top - bounds.Bottom));
            int flakes = pool.Collect(state, bounds, active, flakeBuffer.AsSpan(0, WeatherParticles.DrawBudget), drawOriginX, drawOriginY);
#if CLIENT && SNOW_RD
            if (!mask) submittedSamples = flakes;
#endif
#if SNOW_RD && VOSTOK_DIAG
            if (!mask) Diagnostics.InEngineDiagHost.SnowSeries.Flakes(flakeBuffer.AsSpan(0, flakes));
#endif
            if (snow != null && cover.Particles is { } contacts) {
                int wake = contacts.Wake.Collect(bounds, snow, contacts.RenderFraction, flakeBuffer.AsSpan(flakes), drawOriginX, drawOriginY);
#if SNOW_RD && VOSTOK_DIAG
                if (!mask) for (int i = 0; i < wake; i++)
                    Diagnostics.InEngineDiagHost.SnowSeries.Point(3, flakeBuffer[flakes + i].Position);
#endif
                flakes += wake;
                float tick = contacts.Debris.Interval;
                float fraction = contacts.RenderFraction;
                int grains = contacts.Debris.Collect(bounds, snow, fraction, flakeBuffer.AsSpan(flakes), drawOriginX, drawOriginY);
                debrisPhase.SetValue(new Vector4(fraction, .5f * Snow.SnowMaterial.Gravity * tick * tick * fraction * (1-fraction),
                    SnowVolume.Shutter / MathF.Max(.001f,tick), .48f));
#if SNOW_RD && VOSTOK_DIAG
                if (!mask) for (int i = 0; i < grains; i++)
                    Diagnostics.InEngineDiagHost.SnowSeries.Point(4, flakeBuffer[flakes + i].Position);
#endif
                flakes += grains;
            }
            weatherBatch.Upload(flakeBuffer.AsSpan(0, flakes));
            preparedFlakes = true;
        }

        // Slice 1 (pre-light, behind actors & front trusses): far blizzard flakes (Layer 1)
        internal void DrawFarFlakes(Snow.SnowField snow, WeatherParticles pool, int active, in WeatherState state,
            in Matrix world, float units, float pixelsPerMetre) {
            EnsurePreparedFlakes(snow, pool, active, state, mask: false);
            splitFlakesDrawn = true;
            if (weatherBatch.Count > 0) DrawPreparedFlakesRange(preLightFlakeTech, 0, 1, state, world, units, pixelsPerMetre, mask: false);
        }

        // Slice 2 (pre-light, in front of actors/K-4310, behind front trusses): mid snow + ground drift + wake/debris (Layers 0, 2, 4-6)
        internal void DrawMidFlakes(Snow.SnowField snow, WeatherParticles pool, int active, in WeatherState state,
            in Matrix world, float units, float pixelsPerMetre) {
            EnsurePreparedFlakes(snow, pool, active, state, mask: false);
            splitFlakesDrawn = true;
            if (weatherBatch.Count > 0) DrawPreparedFlakesRange(preLightFlakeTech, 1, 4, state, world, units, pixelsPerMetre, mask: false);
        }

        // Slice 3 (post-light, in front of front trusses): near hero flakes (Layer 3), or all strata if split passes did not run.
        public void DrawFlakes(Snow.SnowField snow, WeatherParticles pool, int active, in WeatherState state,
            in Matrix world, float units, float pixelsPerMetre, bool mask = false) {
            EnsurePreparedFlakes(snow, pool, active, state, mask);
            if (!mask && Diagnostics.SnowLiveTrace.SampleFrame)
                Diagnostics.SnowLiveTrace.Write("weather.flakes.draw", $"particles={weatherBatch.Count} budget={active} pixelMetres={1 / MathF.Max(1, pixelsPerMetre):F4}");
            if (weatherBatch.Count > 0) {
                int first = splitFlakesDrawn ? 5 : 0;
                int count = splitFlakesDrawn ? 1 : 6;
                DrawPreparedFlakesRange(flakeTech, first, count, state, world, units, pixelsPerMetre, mask);
            }
        }

        private void DrawPreparedFlakesRange(EffectTechnique tech, int firstBucket, int bucketCount,
            in WeatherState state, in Matrix world, float units, float pixelsPerMetre, bool mask) {
            Viewport target = device.Viewport;
            using (GraphicsPass.CaptureInPlace(device, 6)) {
                device.BlendState = cover.MaterialBlend;
                device.DepthStencilState = DepthStencilState.None;
                device.RasterizerState = RasterizerState.CullNone;
                Matrix local = world;
                double x = (double)batchCentre.X * units, y = -(double)batchCentre.Y * units;
                local.M41 = (float)(x * world.M11 + y * world.M21 + world.M41);
                local.M42 = (float)(x * world.M12 + y * world.M22 + world.M42);
                transform.SetValue(Matrix.CreateScale(units, -units, 1) * local *
                    Matrix.CreateOrthographicOffCenter(0, target.Width, target.Height, 0, 0, 1));
                BindField(batchCentre, state, pixelsPerMetre, mask, Vector2.One, flakes: true);
                try {
                    fog.CurrentTechnique = tech;
                    tech.Passes[0].Apply();
                    weatherBatch.DrawRange(firstBucket, bucketCount);
                } finally {
                    ReleaseLights();
                }
            }
        }

        private static Vector4 FieldTransform(in WeatherRect rect, Vector2 centre, float scaleX, float scaleY) =>
            rect.Right > rect.Left && rect.Top > rect.Bottom
                ? new Vector4(rect.Left - centre.X, rect.Top - centre.Y, scaleX / (rect.Right - rect.Left), -scaleY / (rect.Top - rect.Bottom))
                : Vector4.Zero;

        private bool CanSample(RenderTarget2D image) {
            if (image is not { IsDisposed: false, IsContentLost: false } || !ReferenceEquals(image.GraphicsDevice, device)) return false;
            return !GraphicsPass.IsCurrentTarget(device, image);
        }

        private void BindField(Vector2 centre, in WeatherState state, float pixelsPerMetre, bool mask,
            Vector2 screenScale, bool flakes) {
            bool hasMask = maskArea.Right > maskArea.Left && maskArea.Top > maskArea.Bottom;
            var native = Barotrauma.GameMain.LightManager is { LightingEnabled: true } manager ? manager.LightMap : null;
            var map = native == null ? null : WeatherLight.SceneMap(native);
            bool available = CanSample(map);
            bool resolved = available && !ReferenceEquals(map, native) && WeatherLight.Composited;
            var local = resolved && !mask ? WeatherLight.Renderer?.LocalTarget : null;
            sceneLighting.SetValue(available ? map : white);
            bool hasSource = CanSample(local);
            airSource.SetValue(hasSource ? local : white);
            // Without a local texture, shape light only from the resolved
            // field. The alpha channel remains valid on the custom map.
            lightScreen.SetValue(new Vector4(screenScale, available ? LightMapGain : 1f, resolved ? 1f : 0f));
            materialPass.SetValue(mask ? 1f : 0f);
            maskBounds.SetValue(FieldTransform(maskArea, centre, fieldExtent.X, fieldExtent.Y));
            gustBounds.SetValue(FieldTransform(gustArea, centre, fieldExtent.Z, fieldExtent.W));
            // Only the populated atlas window AND station zone own any weather.
            // Clamp-to-edge sampling outside that intersection must be neutral.
            WeatherRect domain = hasMask ? zone.Intersect(maskArea) : default;
            zoneWindow?.SetValue(new Vector4(domain.Left - centre.X, domain.Bottom - centre.Y,
                domain.Right - centre.X, domain.Top - centre.Y));
            activeArea.SetValue(fieldExtent);
            windSettings.SetValue(new Vector4(state.Wind.X, state.Wind.Y, Math.Clamp(state.Gustiness, 0, 1),
                1f / MathF.Max(1f, pixelsPerMetre)));
            Vector3 tint = Vector3.Lerp(new Vector3(.97f, .985f, 1f), skyTint, .16f);
            particleTint.SetValue(new Vector4(tint, hasSource ? 1f : 0f));
            fogTexture.SetValue(hasMask ? this.mask : white);
            gustTexture.SetValue(hasMask ? gustMask : white);
            tileTexture?.SetValue(windTile);
            farAlbedoParam.SetValue(new Vector4(frameOptics.FarAlbedo, 1f));
            driftAlbedoParam.SetValue(new Vector4(frameOptics.DriftAlbedo, 1f));
            farOpticsParam.SetValue(frameOptics.FarOptics);
            midOpticsParam.SetValue(frameOptics.MidOptics);
            nearOpticsParam.SetValue(frameOptics.NearOptics);
            paletteControlParam.SetValue(frameOptics.PaletteControl);
        }

        private void ReleaseLights() {
            sceneLighting.SetValue((Texture2D)null);
            airSource.SetValue((Texture2D)null);
        }

        private static float Phase(double value, double period) => (float)(value - Math.Floor(value / period) * period);
        internal void DrawFarAtmosphere(int width, int height, Rectangle screen, in WeatherState state, double seconds, float pixelsPerMetre, in Matrix world, float units) =>
            AtmosphereWorld(farWeatherTech, width, height, screen, state, seconds, pixelsPerMetre, world, units, mask: false);
        internal void DrawMidAtmosphere(int width, int height, Rectangle screen, in WeatherState state, double seconds, float pixelsPerMetre, in Matrix world, float units) =>
            AtmosphereWorld(midWeatherTech, width, height, screen, state, seconds, pixelsPerMetre, world, units, mask: false);
        public void DrawAtmosphere(int width, int height, Rectangle screen, in WeatherState state, double seconds, float pixelsPerMetre, bool mask = false) =>
            AtmosphereSlice(weatherTech, width, height, screen, state, seconds, pixelsPerMetre, new Vector4(skyRegion.Right - skyRegion.Left, 0, 0, skyRegion.Bottom - skyRegion.Top), new Vector2((skyRegion.Left + skyRegion.Right) * .5f, (skyRegion.Bottom + skyRegion.Top) * .5f), mask);
        public void DrawAtmosphere(int width, int height, Rectangle screen, in WeatherState state, double seconds, float pixelsPerMetre, in Matrix world, float units, bool mask = false) =>
            AtmosphereWorld(weatherTech, width, height, screen, state, seconds, pixelsPerMetre, world, units, mask);
        private void AtmosphereWorld(EffectTechnique tech, int width, int height, Rectangle screen, in WeatherState state, double seconds, float pixelsPerMetre, in Matrix world, float units, bool mask) {
            if (!float.IsFinite(units) || units <= 0) throw new ArgumentOutOfRangeException(nameof(units));
            Matrix inverse = Matrix.Invert(world);
            Vector2 centre = Vector2.Transform(new Vector2(screen.X + screen.Width * .5f, screen.Y + screen.Height * .5f), inverse) / units;
            Vector2 horizontal = Vector2.TransformNormal(new Vector2(screen.Width, 0), inverse) / units, vertical = Vector2.TransformNormal(new Vector2(0, screen.Height), inverse) / units;
            AtmosphereSlice(tech, width, height, screen, state, seconds, pixelsPerMetre, new Vector4(horizontal.X, -horizontal.Y, vertical.X, -vertical.Y), new Vector2(centre.X, -centre.Y), mask);
        }
        private void AtmosphereSlice(EffectTechnique tech, int width, int height, Rectangle screen, in WeatherState state, double seconds,
            float pixelsPerMetre, Vector4 basis, Vector2 centre, bool mask = false) {
            if (width <= 0 || height <= 0 || screen.Width <= 0 || screen.Height <= 0 ||
                maskArea.Right <= maskArea.Left || maskArea.Top <= maskArea.Bottom) return;
            using (GraphicsPass.CaptureInPlace(device, 6)) {
                transform.SetValue(Matrix.CreateOrthographicOffCenter(0, width, height, 0, 0, 1));
                BindField(centre, state, pixelsPerMetre, mask,
                    new Vector2(screen.Width / (float)width, screen.Height / (float)height), flakes: false);
                try {
                    fogColor.SetValue(new Vector4(frameOptics.NearScatterTint, 1f));
                    layerOptics.SetValue(new Vector4(state.Extinction * (WeatherService.Config?.HazeStrength ?? .72f), ForegroundAirMetres, ActionAirMetres, sunViewCosine));
                    cameraBasis.SetValue(basis);
                    cameraSettings.SetValue(new Vector4(screen.X / (float)width, screen.Y / (float)height,
                        SnowWindTile.CoarseHz, SnowWindTile.FineHz));
                    snowSettings.SetValue(new Vector4(state.Snowfall, state.Drifting, 1f - state.Cloud, VisualSettings.WeatherHaloBloom));
                    // Camera-relative texture coordinates with double phase
                    // reduction. Non-integer velocity scales precede modulo.
                    weatherPhase?.SetValue(new Vector4(
                        SnowWindTile.Phase(drawOriginX + centre.X - windTravel * SnowWindTile.ColumnTransport, SnowWindTile.CoarseHz),
                        SnowWindTile.Phase(drawOriginY + centre.Y - verticalTravel * SnowWindTile.ColumnTransport, SnowWindTile.CoarseHz),
                        SnowWindTile.Phase(drawOriginX + centre.X - windTravel * SnowWindTile.SurfaceTransport, SnowWindTile.FineHz),
                        SnowWindTile.Phase(drawOriginY + centre.Y - verticalTravel * SnowWindTile.SurfaceTransport, SnowWindTile.FineHz)));
                    weatherCycle?.SetValue(new Vector2(Phase(visualAge, 200) * (MathF.Tau / 200), 0));
                    crystals?.SetValue(new Vector4(PolarSky.DiamondDust(state), sunDirection.X, sunDirection.Y,
                        Math.Clamp(sunDirection.Y * 4 + .5f, 0, 1)));
                    fog.CurrentTechnique = tech;
                    screenBatch.Begin(SpriteSortMode.Immediate, scatterOver, SamplerState.LinearClamp,
                        DepthStencilState.None, RasterizerState.CullNone, fog);
                    try {
                        screenBatch.Draw(maskArea.Right > maskArea.Left ? this.mask : white, screen, Color.White);
                    } finally { screenBatch.End(); }
                } finally { ReleaseLights(); }
            }
        }

        public void Dispose() {
            if (disposed) return; disposed = true;
            device.DeviceResetting -= Reset;
            cover?.Dispose(); scatterOver.Dispose(); weatherBatch?.Dispose();
            flakeAtlas?.Dispose(); screenBatch?.Dispose(); sky?.Dispose(); atmosphere?.Dispose();
            mask?.Dispose(); gustMask?.Dispose(); windTile?.Dispose(); radial?.Dispose(); white?.Dispose();
            fog?.Dispose(); skyShader?.Dispose();
        }
    }
}
