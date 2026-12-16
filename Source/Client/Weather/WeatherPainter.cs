using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Rendering;

namespace Vostok.Weather {
    public sealed class WeatherPainter : IDisposable {
        private const int FullSkyWidth = 1920, FullSkyHeight = 1080, MaxFlakesPerDraw = 16383;
        private static readonly Vector3 FogAlbedo = new Vector3(.86f, .9f, .96f);
        private readonly GraphicsDevice device;
        private Texture2D mask, gustMask;
        private uint[] maskTransfer = Array.Empty<uint>();
        private readonly Texture2D radial, white, flakeAtlas;
        private RenderTarget2D sky;
        private readonly RenderTarget2D atmosphere;
        private readonly float skyScale;
        private float cachedSun = float.NaN, cachedAzimuth, cachedHaze, cachedExposure;
        private Radiance cachedZenith, cachedSunlight;
        public const double SkyRefreshSeconds = .033;
        private const float SkyKeyTolerance = 4e-3f;
        private readonly float[] skyKey = new float[21], skyDrawnKey = new float[21];
        private double skyDrawnAt = double.NaN;
        private readonly WeatherViewField fallbackField = new();
        private WeatherViewField uploadedField;
        private ulong uploadedRevision, uploadedGustRevision;
        private WeatherRect maskArea, gustArea;
        internal long UploadedBytes { get; private set; }
        internal long VertexBytes => cover?.UploadedBytes ?? 0;
        internal long SnowSectionsBuilt => cover?.SectionsBuilt ?? 0;
        internal long SnowSlicesBuilt => cover?.SlicesBuilt ?? 0;
        internal long SkyUpdates { get; private set; }
        internal long AtmosphereUpdates { get; private set; }
        internal SnowParticles Particles { set => cover.Particles = value; }
        private Vector2 observerPosition;
        private readonly SpriteBatch screenBatch;
        private readonly Effect fog, skyShader;
        private readonly EffectTechnique weatherTech, flakeTech;
        private readonly EffectParameter transform, fogColor, fogSettings, windSettings, cameraSettings, snowSettings, crystals, backdropMean, weatherPhase, weatherCycle, cameraBasis, maskBounds, fogTexture, gustTexture, gustBounds, materialPass, particleTint, flakeAtlasParam, sceneLighting, lightScreen;
        private readonly EffectParameter skyTransform, sunMoon, rayleigh, mie, observer, conditions, motion, skyCrystals, emission, ambient, sunlight, skyView, ozone, skyHaze;
        private readonly float altitudeKm, latitude;
        private readonly int baseMaskWidth;
        private int maskWidth, maskHeight;
        private readonly uint seed;
        private WeatherRect view, zone, skyRegion;
        private float skylineY;
        private Vector2 sunDirection;
        internal int VisibleFlakes => Math.Max(0, cachedFlakeCount);
        private Vector3 skyTint = Vector3.One;
        private float exteriorLuma;
        private float distanceScale;
        private readonly SnowSurfaceRenderer cover;
        private readonly SnowBackdrop backdrop;
        private double previousTime = double.NaN, visualAge, windTravel, verticalTravel;
        private Vec2 previousWind;
        private readonly SnowParticle[] flakeBuffer = new SnowParticle[WeatherParticles.DrawBudget];
        private readonly VertexPositionColorTexture[] flakeVertices = new VertexPositionColorTexture[MaxFlakesPerDraw * 4];
        private readonly ushort[] flakeIndices = new ushort[MaxFlakesPerDraw * 6];
        private static readonly Vector4[] FlakeUvs = BuildFlakeUvs();
        private DynamicVertexBuffer flakeVertexBuffer;
        private IndexBuffer flakeIndexBuffer;
        private bool flakeIndexDirty = true;
        private int cachedFlakeCount = -1;
        private bool cachedFlakeBufferUploaded;
        private float cachedFlakePixelsPerMetre;

        private static Vector4[] BuildFlakeUvs() {
            var uvs = new Vector4[8];
            for (int texId = 0; texId < 8; texId++) {
                int colIdx = texId & 3, rowIdx = (texId >> 2) & 1;
                uvs[texId] = new Vector4(
                    (colIdx * 64 + .5f) * (1f / 256f), (rowIdx * 64 + .5f) * (1f / 128f),
                    (colIdx * 64 + 63.5f) * (1f / 256f), (rowIdx * 64 + 63.5f) * (1f / 128f));
            }
            return uvs;
        }
        public WeatherPainter(GraphicsDevice device, int maskWidth, int maskHeight, byte[] shader, byte[] skyBytes, byte[] snowBytes, uint seed, float altitudeMetres, float latitudeDegrees, float skyScale = 1) {
            altitudeKm = altitudeMetres / 1000; latitude = latitudeDegrees * (MathF.PI / 180);
            this.device = device; this.maskWidth = maskWidth; this.maskHeight = maskHeight; baseMaskWidth = maskWidth; this.seed = seed; this.skyScale = skyScale;
            try {
                EnsureSkyTarget();
                mask = new Texture2D(device, maskWidth, maskHeight);
                gustMask = new Texture2D(device, 1, 1, false, SurfaceFormat.Single);
                white = new Texture2D(device, 1, 1); white.SetData(new[] { Color.White });
                radial = new Texture2D(device, 64, 64); var data = new Color[4096];
                for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) {
                    float dx = (x - 31.5f) / 31.5f, dy = (y - 31.5f) / 31.5f;
                    float r2 = dx * dx + dy * dy, r = MathF.Sqrt(r2);
                    float theta = MathF.Atan2(dy, dx);
                    float hex = 1f + .16f * MathF.Cos(theta * 6f) * Math.Clamp(r * 2.2f, 0f, 1f);
                    float cr2 = r2 / (hex * hex);
                    float core = MathF.Exp(-cr2 * 10.5f) * .78f + MathF.Exp(-cr2 * 3.1f) * .22f;
                    data[y * 64 + x] = new Color(1f, 1f, 1f, core * Math.Clamp((1 - cr2) * 8, 0, 1));
                }
                radial.SetData(data);
                flakeAtlas = BuildFlakeAtlas(device);
                for (int i = 0; i < MaxFlakesPerDraw; i++) {
                    int v = i * 4, at = i * 6;
                    flakeIndices[at] = (ushort)v; flakeIndices[at + 1] = (ushort)(v + 1); flakeIndices[at + 2] = (ushort)(v + 2);
                    flakeIndices[at + 3] = (ushort)(v + 2); flakeIndices[at + 4] = (ushort)(v + 1); flakeIndices[at + 5] = (ushort)(v + 3);
                }
                screenBatch = new SpriteBatch(device);
                fog = new Effect(device, shader);
                transform = Param(fog, "MatrixTransform"); fogColor = Param(fog, "FogColor"); fogSettings = Param(fog, "FogSettings"); windSettings = Param(fog, "WindSettings"); cameraSettings = Param(fog, "CameraSettings"); snowSettings = Param(fog, "SnowSettings"); crystals = Param(fog, "Crystals");
                cameraBasis = Param(fog, "CameraBasis"); maskBounds = Param(fog, "MaskBounds");
                backdropMean = Param(fog, "BackdropMean");
                fogTexture = Param(fog, "Texture");
                sceneLighting = Param(fog, "SceneLighting");
                lightScreen = Param(fog, "LightScreen");
                gustTexture = Param(fog, "GustTexture"); gustBounds = Param(fog, "GustBounds");
                materialPass = Param(fog, "MaterialPass"); particleTint = Param(fog, "ParticleTint"); flakeAtlasParam = Param(fog, "FlakeAtlas");
                flakeAtlasParam.SetValue(flakeAtlas);
                backdrop = new SnowBackdrop(device, fog);
                weatherPhase = Param(fog, "WeatherPhase"); weatherCycle = Param(fog, "WeatherCycle");
                weatherTech = fog.Techniques["Weather"] ?? throw new InvalidOperationException("Weather MGFX technique missing");
                flakeTech = fog.Techniques["Flakes"] ?? throw new InvalidOperationException("Flakes MGFX technique missing");
                fog.CurrentTechnique = weatherTech;
                skyShader = new Effect(device, skyBytes);
                skyTransform = Param(skyShader, "MatrixTransform"); sunMoon = Param(skyShader, "SunMoon"); rayleigh = Param(skyShader, "Rayleigh"); mie = Param(skyShader, "Mie"); observer = Param(skyShader, "Observer");
                conditions = Param(skyShader, "Conditions"); motion = Param(skyShader, "Motion"); skyCrystals = Param(skyShader, "Crystals"); emission = Param(skyShader, "Emission"); ambient = Param(skyShader, "Ambient"); sunlight = Param(skyShader, "Sunlight"); skyView = Param(skyShader, "View"); ozone = Param(skyShader, "Ozone"); skyHaze = Param(skyShader, "Haze");
                skyShader.CurrentTechnique = skyShader.Techniques["Sky"] ?? throw new InvalidOperationException("Sky MGFX technique missing");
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
            Prepare(fallbackField, zoneBounds, cameraView, bounds, observer, state, sun, seconds, day, dayOfYear, sceneLight, skyline);
        }
        internal void Prepare(WeatherViewField field, in WeatherRect zoneBounds, in WeatherRect cameraView, in WeatherRect bounds, Vec2 observer, in WeatherState state, in SolarState sun, double seconds, double day, float dayOfYear, LightColor sceneLight, float skyline, bool hasMask = true, double particleTime = double.NaN) {
            using var span = FrameProfiler.Section(ProfileSection.Weather);
            cachedFlakeCount = -1; cachedFlakeBufferUploaded = false;
            view = bounds; zone = zoneBounds; skylineY = skyline; sunDirection = new Vector2(-sun.Sun.X, sun.Sun.Y);
            observerPosition = new Vector2(observer.X, observer.Y);
            exteriorLuma = Math.Clamp(sceneLight.Luma * LightMapGain, .045f, .98f);
            if (!double.IsFinite(particleTime)) particleTime = seconds;
            if (double.IsFinite(previousTime)) {
                double dt = Math.Max(0d, particleTime - previousTime);
                visualAge += dt;
                windTravel += dt * (previousWind.X + state.Wind.X) * .5;
                verticalTravel += dt * (previousWind.Y + state.Wind.Y) * .5;
            }
            previousTime = particleTime; previousWind = state.Wind;
            RenderSky(cameraView, state, sun, seconds, day, dayOfYear, sceneLight);
            float dx = MathF.Max(MathF.Abs(bounds.Left - observer.X), MathF.Abs(bounds.Right - observer.X)), dy = MathF.Max(MathF.Abs(bounds.Bottom - observer.Y), MathF.Abs(bounds.Top - observer.Y));
            distanceScale = MathF.Max(1, MathF.Sqrt(dx * dx + dy * dy));
            if (hasMask && field != null && field.Width > 0) Upload(field);
            else { maskArea = default; gustArea = default; }
        }
        private void Upload(WeatherViewField field) {
            bool ownerChanged = !ReferenceEquals(uploadedField, field);
            bool resized = maskWidth != field.Width || maskHeight != field.Height;
            if (resized) {
                mask.Dispose(); maskWidth = field.Width; maskHeight = field.Height;
                mask = new Texture2D(device, maskWidth, maskHeight);
            }
            maskArea = field.Bounds; gustArea = field.GustBounds;
            if (resized || ownerChanged || uploadedRevision != field.Revision) {
                int count = field.Pixels.Length;
                if (!resized && !ownerChanged && field.DirtyRegion(uploadedRevision, out int x, out int y, out int width, out int height) && width * height < count) {
                    count = width * height;
                    var region = new Rectangle(x, y, width, height);
                    if (width == maskWidth) mask.SetData(0, region, field.Pixels, y * maskWidth, count);
                    else {
                        if (maskTransfer.Length < count) maskTransfer = new uint[count];
                        for (int row = 0; row < height; row++) Array.Copy(field.Pixels, (y + row) * maskWidth + x, maskTransfer, row * width, width);
                        mask.SetData(0, region, maskTransfer, 0, count);
                    }
                }
                else mask.SetData(field.Pixels);
                UploadedBytes += count * 4L; uploadedRevision = field.Revision; field.Uploaded();
            }
            bool gustResized = gustMask.Width != field.GustWidth || gustMask.Height != field.GustHeight;
            if (gustResized) { gustMask.Dispose(); gustMask = new Texture2D(device, field.GustWidth, field.GustHeight, false, SurfaceFormat.Single); }
            if (gustResized || ownerChanged || uploadedGustRevision != field.GustRevision) {
                gustMask.SetData(field.GustPixels); UploadedBytes += field.GustPixels.Length * 4L; uploadedGustRevision = field.GustRevision;
            }
            uploadedField = field;
        }
        private static Texture2D BuildFlakeAtlas(GraphicsDevice device) {
            const int tile = 64, cols = 4, rows = 2, w = tile * cols, h = tile * rows;
            var atlas = new Texture2D(device, w, h, false, SurfaceFormat.Color);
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
            atlas.SetData(pixels);
            return atlas;
        }
        private static float SmoothStep(float e0, float e1, float x) { float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f); return t * t * (3f - 2f * t); }
        private void Reset(object sender, EventArgs e) { uploadedField = null; cachedSun = float.NaN; skyDrawnAt = double.NaN; flakeIndexDirty = true; cachedFlakeCount = -1; cachedFlakeBufferUploaded = false; }
        public const float BackdropMetres = 2000, DriftLayerMetres = 15, StarScale = 150, SiderealRate = 1.00273790935f;
        private void EnsureSkyTarget() {
            PresentationParameters presentation = device.PresentationParameters;
            int width = Math.Max(256, (int)(Math.Min(FullSkyWidth, presentation.BackBufferWidth) * skyScale));
            int height = Math.Max(144, (int)(Math.Min(FullSkyHeight, presentation.BackBufferHeight) * skyScale));
            if (sky != null && sky.Width == width && sky.Height == height && !sky.IsContentLost) return;
            var target = new RenderTarget2D(device, width, height, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            sky?.Dispose(); sky = target; skyDrawnAt = double.NaN;
        }

        private void RenderSky(in WeatherRect camera, in WeatherState state, in SolarState sun, double seconds, double day, float dayOfYear, LightColor sceneLight) {
            EnsureSkyTarget();
            float haze = PolarAtmosphere.Mie(state.Humidity, state.Snowfall);
            float sunRightAscension = MathF.Tau * (dayOfYear - 80) / 365.25f;
            float sidereal = sunRightAscension + MathF.Tau * SiderealRate * (float)(day - Math.Floor(day) - .5);
            float activity = PolarSky.AuroraActivity(seed, seconds);
            float azimuth = -MathF.IEEERemainder(sun.Azimuth, MathF.Tau);
            float moonAzimuth = -MathF.IEEERemainder(sun.MoonAzimuth, MathF.Tau);
            skyRegion = camera;
            float camW = MathF.Max(1f, camera.Right - camera.Left);
            float camH = MathF.Max(1f, camera.Top - camera.Bottom);
            float aspect = Math.Clamp(camW / camH, .6f, 3.2f);
            float zoomBreath = Math.Clamp(MathF.Pow(camW / 24f, .14f), .86f, 1.18f);
            float horizontal = Math.Clamp(1.08f * (aspect / 1.7777778f) * zoomBreath, .72f, 1.68f);
            float vertical = horizontal / aspect;
            float camCentreX = (camera.Left + camera.Right) * .5f;
            float camCentreY = (camera.Bottom + camera.Top) * .5f;
            float zoneCentreX = (zone.Left + zone.Right) * .5f;
            float centreAzimuth = Math.Clamp((camCentreX - zoneCentreX) * (1f / 900f), -.35f, .35f);
            float elevation = Math.Clamp(.14f + (camCentreY - skylineY) * (1f / 320f), -.12f, .52f);
            bool airChanged = !(MathF.Abs(sun.Altitude - cachedSun) <= .0012f && MathF.Abs(azimuth - cachedAzimuth) <= .0012f &&
                MathF.Abs(haze - cachedHaze) <= (PolarAtmosphere.HazyMie - PolarAtmosphere.CleanMie) / 256) || atmosphere?.IsContentLost == true;
            if (!SkyStale(state, sun, dayOfYear, sceneLight, activity, sidereal, seconds, centreAzimuth, elevation, horizontal, airChanged)) return;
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
                motion.SetValue(new Vector4((float)(seconds % 20000), Phase(windTravel * .0018, 1024.0), Phase(verticalTravel * .0012, 1024.0), sun.MoonPhase));
                skyCrystals.SetValue(new Vector4(PolarSky.DiamondDust(state), state.Snowfall, StarScale, 0));
                float drift = state.Drifting / MathF.Max(.05f, state.Drifting + state.Snowfall + state.Cloud * .5f);
                skyHaze.SetValue(new Vector4(state.Extinction * WeatherNoise.Mix(DriftLayerMetres, BackdropMetres, MathF.Pow(1 - Math.Clamp(drift, 0, 1), 3)), FogAlbedo.X * LightMapGain * sceneLight.R, FogAlbedo.Y * LightMapGain * sceneLight.G, FogAlbedo.Z * LightMapGain * sceneLight.B));
                Radiance up = cachedZenith;
                ambient.SetValue(Colour(up)); sunlight.SetValue(Colour(cachedSunlight));
                Vector3 blue = new Vector3(up.R, up.G, up.B) / MathF.Max(1e-5f, MathF.Max(up.R, MathF.Max(up.G, up.B)));
                skyTint = Vector3.Lerp(Vector3.Lerp(Vector3.One, blue, .3f), new Vector3(.92f, .94f, .97f), Math.Clamp(state.Cloud, 0, 1));
                Vector3 unlit = UnlitRgb(sceneLight);
                emission.SetValue(new Vector4(unlit.X, unlit.Y, unlit.Z, 1));
                if (atmosphere != null && airChanged) {
                    device.Textures[0] = null; device.SetRenderTarget(atmosphere);
                    skyShader.CurrentTechnique = skyShader.Techniques["Atmosphere"];
                    screenBatch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, skyShader);
                    screenBatch.Draw(white, new Rectangle(0, 0, 1, 1), Color.White); screenBatch.End();
                    AtmosphereUpdates++;
                }
                device.SetRenderTarget(sky); skyShader.CurrentTechnique = skyShader.Techniques["Sky"];
                screenBatch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, skyShader);
                screenBatch.Draw(atmosphere ?? white, new Rectangle(0, 0, 1, 1), Color.White);
                screenBatch.End();
                SkyUpdates++;
            }
        }

        private bool SkyStale(in WeatherState state, in SolarState sun, float dayOfYear, LightColor sceneLight, float activity, float sidereal, double seconds, float centreAzimuth, float elevation, float horizontal, bool airChanged) {
            float[] key = skyKey;
            key[0] = state.Cloud; key[1] = state.Drifting; key[2] = state.Snowfall; key[3] = state.Extinction; key[4] = state.Humidity; key[5] = state.Frost;
            key[6] = sun.Altitude; key[7] = sun.Azimuth; key[8] = sun.MoonAltitude; key[9] = sun.MoonAzimuth; key[10] = sun.MoonPhase; key[11] = sun.Twilight;
            key[12] = dayOfYear; key[13] = sceneLight.R; key[14] = sceneLight.G; key[15] = sceneLight.B; key[16] = activity; key[17] = sidereal;
            key[18] = centreAzimuth; key[19] = elevation; key[20] = horizontal;

            bool stale = airChanged || double.IsNaN(skyDrawnAt) || seconds < skyDrawnAt || seconds - skyDrawnAt >= SkyRefreshSeconds;
            for (int i = 0; i < key.Length && !stale; i++) stale = !(MathF.Abs(key[i] - skyDrawnKey[i]) <= (i >= 18 ? .0004f : SkyKeyTolerance));
            if (!stale) return false;
            Array.Copy(key, skyDrawnKey, key.Length); skyDrawnAt = seconds;
            return true;
        }
        public const float LightMapGain = 2, DarkestLightMap = .055f;
        private static float Unlit(float light) => 1 / (LightMapGain * MathF.Max(DarkestLightMap, light));
        private static Vector3 UnlitRgb(LightColor sceneLight) {
            // Balance channels toward scalar luma at polar night so green aurora never pre-amplifies Red by 20x
            // (which turned the night sky behind burning barrels into a neon-magenta semicircle!)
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
        internal bool HasSnowMaterial => cover.HasCoverMaterial;
        internal bool TryReloadSnowMaterial(byte[] shaderBytes, out string error)
        {
            if (cover == null) { error = "SnowSurfaceRenderer not initialized"; return false; }
            return cover.TryReloadMaterial(shaderBytes, out error);
        }
        internal void DrawContactEffects(Snow.SnowField snow, Matrix world, float pixelsPerMetre) =>
            cover.DrawContactEffects(snow, view, world, WeatherService.UnitsPerMetre, pixelsPerMetre);
        internal RenderTarget2D BloomSource(RenderTarget2D source, Snow.SnowField snow, WeatherParticles pool, int active, in WeatherState state, double seconds, Matrix world, float units, float pixelsPerMetre, bool immersed, bool drawSnow, Barotrauma.Camera cam) {
            bool hasAtmo = drawSnow && immersed && (state.Extinction > .03f || state.Drifting > .08f || state.Snowfall > .05f);
            bool hasChars = HasVisibleCharacters();
            RenderTarget2D result = cover.BloomSource(source, snow, view, state, sunDirection, skyTint, world, units, pixelsPerMetre, drawSnow, hasAtmo || hasChars);
            if (ReferenceEquals(result, source)) return result;
            bool doChars = hasChars && cam != null;
            if (doChars || hasAtmo) {
                using (GraphicsPass.Capture(device, 2)) {
                    device.Textures[0] = null;
                    device.SetRenderTarget(result);
                    if (doChars) MaskCharactersForBloom(cam, result.Width, result.Height);
                    if (hasAtmo) {
                        DrawAtmosphere(result.Width, result.Height, new Rectangle(0, 0, result.Width, result.Height), state, seconds, pixelsPerMetre, world, units, mask: true);
                        if (pool != null && active > 0 && snow != null) DrawFlakes(snow, pool, active, state, world, units, pixelsPerMetre, mask: true);
                    }
                }
            }
            return result;
        }
        private static bool HasVisibleCharacters() {
            var chars = Barotrauma.Character.CharacterList;
            for (int i = 0; i < chars.Count; i++) {
                Barotrauma.Character c = chars[i];
                if (c.Enabled && c.IsVisible && c.InvisibleTimer <= 0f) return true;
            }
            return false;
        }
        private static bool HasActiveLight(Barotrauma.Item item) {
            var lc = item.GetComponent<Barotrauma.Items.Components.LightComponent>();
            return lc != null && lc.IsOn && lc.Light is { Enabled: true, CurrentBrightness: > .05f };
        }
        private static bool HasActiveLimbLight(Barotrauma.Limb limb) {
            foreach (var ll in limb.LimbLights)
                if (ll.LightSource is { Enabled: true, CurrentBrightness: > .05f }) return true;
            return false;
        }
        private void MaskCharactersForBloom(Barotrauma.Camera cam, int width, int height) {
            Effect solid = Barotrauma.GameMain.LightManager?.SolidColorEffect;
            Effect deform = Barotrauma.DeformableSprite.Effect;
            if (solid == null || deform == null) return;
            EffectTechnique prevSolid = solid.CurrentTechnique;
            EffectTechnique prevDeform = deform.CurrentTechnique;
            Matrix charTransform = cam.Transform * Matrix.CreateScale(width / (float)Math.Max(1, Barotrauma.GameMain.GraphicsWidth), height / (float)Math.Max(1, Barotrauma.GameMain.GraphicsHeight), 1f);
            var chars = Barotrauma.Character.CharacterList;
            Color maskColor = new Color(0, 0, 0, 255);
            bool anyDeform = false;
            try {
                device.BlendState = BlendState.NonPremultiplied;
                device.DepthStencilState = DepthStencilState.None;
                device.RasterizerState = RasterizerState.CullNone;
                solid.CurrentTechnique = solid.Techniques["SolidVertexColor"];
                screenBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, null, DepthStencilState.None, RasterizerState.CullNone, solid, charTransform);
                try {
                    for (int i = 0; i < chars.Count; i++) {
                        Barotrauma.Character c = chars[i];
                        if (!c.Enabled || !c.IsVisible || c.InvisibleTimer > 0f || c.AnimController == null) continue;
                        Barotrauma.Limb[] limbs = c.AnimController.Limbs;
                        for (int l = 0; l < limbs.Length; l++) {
                            Barotrauma.Limb limb = limbs[l];
                            if (limb.IsSevered || limb.ReplacedByProsthesis || HasActiveLimbLight(limb)) continue;
                            if (limb.DeformSprite != null) { anyDeform = true; continue; }
                            limb.Draw(screenBatch, cam, maskColor);
                        }
                        if (c.Inventory is { } inv) {
                            Barotrauma.Item right = inv.GetItemInLimbSlot(Barotrauma.InvSlotType.RightHand);
                            if (right is { Removed: false } && !HasActiveLight(right)) right.Draw(screenBatch, editing: false, overrideColor: maskColor);
                            Barotrauma.Item left = inv.GetItemInLimbSlot(Barotrauma.InvSlotType.LeftHand);
                            if (left is { Removed: false } && !ReferenceEquals(left, right) && !HasActiveLight(left)) left.Draw(screenBatch, editing: false, overrideColor: maskColor);
                        }
                    }
                } finally { screenBatch.End(); }

                if (anyDeform) {
                    device.BlendState = BlendState.NonPremultiplied;
                    device.DepthStencilState = DepthStencilState.None;
                    device.RasterizerState = RasterizerState.CullNone;
                    deform.CurrentTechnique = deform.Techniques["DeformShaderSolidVertexColor"];
                    deform.CurrentTechnique.Passes[0].Apply();
                    screenBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, null, DepthStencilState.None, RasterizerState.CullNone, solid, charTransform);
                    try {
                        for (int i = 0; i < chars.Count; i++) {
                            Barotrauma.Character c = chars[i];
                            if (!c.Enabled || !c.IsVisible || c.InvisibleTimer > 0f || c.AnimController == null) continue;
                            Barotrauma.Limb[] limbs = c.AnimController.Limbs;
                            for (int l = 0; l < limbs.Length; l++) {
                                Barotrauma.Limb limb = limbs[l];
                                if (limb.IsSevered || limb.ReplacedByProsthesis || limb.DeformSprite == null || HasActiveLimbLight(limb)) continue;
                                limb.Draw(screenBatch, cam, maskColor);
                            }
                        }
                    } finally { screenBatch.End(); }
                }
            } finally {
                solid.CurrentTechnique = prevSolid;
                deform.CurrentTechnique = prevDeform;
            }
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
        public void DrawFlakes(Vostok.Weather.Snow.SnowField snow, WeatherParticles pool, int active, in WeatherState state, in Matrix world, float units, float pixelsPerMetre, bool mask = false) {
            float pixel = 1 / MathF.Max(pixelsPerMetre, 1);
            int flakes;
            if (cachedFlakeCount >= 0 && MathF.Abs(pixelsPerMetre - cachedFlakePixelsPerMetre) < 1e-3f) {
                flakes = cachedFlakeCount;
            } else {
                WeatherRect flakeBounds = skyRegion.Right > skyRegion.Left && skyRegion.Top > skyRegion.Bottom ? skyRegion : view;
                flakes = pool.Collect(state, flakeBounds, active, flakeBuffer);
                cachedFlakeCount = flakes;
                cachedFlakePixelsPerMetre = pixelsPerMetre;
                cachedFlakeBufferUploaded = false;
            }
#if SNOW_RD
            if (!mask) Diagnostics.InEngineDiagHost.SnowSeries.Flakes(flakeBuffer.AsSpan(0, flakes));
#endif
            if (!mask && Diagnostics.SnowLiveTrace.SampleFrame)
                Diagnostics.SnowLiveTrace.Write("weather.flakes.draw", $"particles={flakes} budget={active} pixelMetres={pixel:F4}");
            if (flakes <= 0) return;
            Viewport target = device.Viewport;
            if (flakeVertexBuffer == null || flakeVertexBuffer.IsDisposed) {
                flakeVertexBuffer = new DynamicVertexBuffer(device, typeof(VertexPositionColorTexture), MaxFlakesPerDraw * 4, BufferUsage.WriteOnly);
                cachedFlakeBufferUploaded = false;
            }
            if (flakeIndexBuffer == null || flakeIndexBuffer.IsDisposed || flakeIndexDirty) {
                if (flakeIndexBuffer == null || flakeIndexBuffer.IsDisposed)
                    flakeIndexBuffer = new IndexBuffer(device, IndexElementSize.SixteenBits, flakeIndices.Length, BufferUsage.WriteOnly);
                flakeIndexBuffer.SetData(flakeIndices);
                flakeIndexDirty = false;
            }
            using (GraphicsPass.Capture(device)) {
                device.BlendState = BlendState.NonPremultiplied;
                device.DepthStencilState = DepthStencilState.None;
                device.RasterizerState = RasterizerState.CullNone;
                device.SamplerStates[0] = SamplerState.LinearClamp;
                device.Textures[0] = flakeAtlas;
                transform.SetValue(world * Matrix.CreateOrthographicOffCenter(0, target.Width, target.Height, 0, 0, 1));
                materialPass.SetValue(mask ? 1f : 0f);
                flakeAtlasParam.SetValue(flakeAtlas);
                fog.CurrentTechnique = flakeTech;
                if (cachedFlakeBufferUploaded && flakes <= MaxFlakesPerDraw) {
                    device.SetVertexBuffer(flakeVertexBuffer);
                    device.Indices = flakeIndexBuffer;
                    flakeTech.Passes[0].Apply();
                    device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, flakes * 2);
                    return;
                }
                // Flakes are drawn BEFORE Barotrauma's 2x LightMap multiply, so output pure snow-albedo RGB
                // (never pre-darkened by sceneLuminance) so flakes stay crisp against overcast skies and catch floodlights naturally.
                float skyPeak = MathF.Max(.26f, MathF.Max(skyTint.X, MathF.Max(skyTint.Y, skyTint.Z)));
                Vector3 normSky = skyTint / skyPeak;
                Vector3 fore = Vector3.Lerp(new Vector3(.99f, .995f, 1f), normSky, .08f);
                Vector3 mid = Vector3.Lerp(new Vector3(.94f, .965f, .995f), normSky, .18f) * .95f;
                Vector3 drift = Vector3.Lerp(new Vector3(.95f, .975f, 1f), normSky, .16f) * .96f;
                byte foreR = (byte)Math.Clamp((int)(fore.X * 255f), 0, 255), foreG = (byte)Math.Clamp((int)(fore.Y * 255f), 0, 255), foreB = (byte)Math.Clamp((int)(fore.Z * 255f), 0, 255);
                byte midR = (byte)Math.Clamp((int)(mid.X * 255f), 0, 255), midG = (byte)Math.Clamp((int)(mid.Y * 255f), 0, 255), midB = (byte)Math.Clamp((int)(mid.Z * 255f), 0, 255);
                byte driftR = (byte)Math.Clamp((int)(drift.X * 255f), 0, 255), driftG = (byte)Math.Clamp((int)(drift.Y * 255f), 0, 255), driftB = (byte)Math.Clamp((int)(drift.Z * 255f), 0, 255);
                float covHalf = SnowFlake.PixelCoverage * units * .5f;
                float halfUnits = units * .5f;
                int offset = 0;
                while (offset < flakes) {
                    int batch = Math.Min(MaxFlakesPerDraw, flakes - offset);
                    int vCount = 0;
                    for (int k = 0; k < batch; k++) {
                        int i = offset + k;
                        ref readonly SnowParticle p = ref flakeBuffer[i];
                        float dx = p.Position.X - p.Previous.X, dy = p.Position.Y - p.Previous.Y;
                        SnowFlake.Footprint(p.Size, pixel, p.Layer, p.Alpha, out float size, out float alpha);
                        float speedSq = dx * dx + dy * dy;
                        float speed = speedSq > 1e-10f ? MathF.Sqrt(speedSq) : 0f;
                        float length = SnowFlake.Streak(speed * 1.1f, size);
                        float halfLen = (length + size) * covHalf;
                        float halfThick = SnowFlake.ThicknessMetres(size) * halfUnits;
                        float ax, ay;
                        if (speed > 1e-5f) { float inv = 1f / speed; ax = dx * inv; ay = -dy * inv; }
                        else { float a = (p.Variant & 7) * (MathF.PI * .25f); ax = MathF.Cos(a); ay = MathF.Sin(a); }
                        float lx = ax * halfLen, ly = ay * halfLen, wx = -ay * halfThick, wy = ax * halfThick;
                        float cx = p.Position.X * units, cy = -p.Position.Y * units;
                        byte aByte = (byte)Math.Clamp((int)(alpha * 255f), 0, 255);
                        Color col = p.Layer == 0 ? new Color(foreR, foreG, foreB, aByte) : p.Layer == 1 ? new Color(midR, midG, midB, aByte) : new Color(driftR, driftG, driftB, aByte);
                        int texId = p.Variant % FlakeUvs.Length;
                        Vector4 uv = FlakeUvs[texId];
                        ref VertexPositionColorTexture v0 = ref flakeVertices[vCount];
                        ref VertexPositionColorTexture v1 = ref flakeVertices[vCount + 1];
                        ref VertexPositionColorTexture v2 = ref flakeVertices[vCount + 2];
                        ref VertexPositionColorTexture v3 = ref flakeVertices[vCount + 3];
                        v0.Position.X = cx - lx - wx; v0.Position.Y = cy - ly - wy; v0.Position.Z = 0f; v0.Color = col; v0.TextureCoordinate.X = uv.X; v0.TextureCoordinate.Y = uv.Y;
                        v1.Position.X = cx + lx - wx; v1.Position.Y = cy + ly - wy; v1.Position.Z = 0f; v1.Color = col; v1.TextureCoordinate.X = uv.Z; v1.TextureCoordinate.Y = uv.Y;
                        v2.Position.X = cx - lx + wx; v2.Position.Y = cy - ly + wy; v2.Position.Z = 0f; v2.Color = col; v2.TextureCoordinate.X = uv.X; v2.TextureCoordinate.Y = uv.W;
                        v3.Position.X = cx + lx + wx; v3.Position.Y = cy + ly + wy; v3.Position.Z = 0f; v3.Color = col; v3.TextureCoordinate.X = uv.Z; v3.TextureCoordinate.Y = uv.W;
                        vCount += 4;
                    }
                    flakeVertexBuffer.SetData(flakeVertices, 0, vCount, SetDataOptions.Discard);
                    device.SetVertexBuffer(flakeVertexBuffer);
                    device.Indices = flakeIndexBuffer;
                    flakeTech.Passes[0].Apply();
                    device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, batch * 2);
                    offset += batch;
                }
                if (flakes <= MaxFlakesPerDraw) cachedFlakeBufferUploaded = true;
            }
        }
        private static float Phase(double value, double period) => (float)(value - Math.Floor(value / period) * period);
        public void DrawAtmosphere(int width, int height, Rectangle screen, in WeatherState state, double seconds, float pixelsPerMetre, bool mask = false) =>
            Atmosphere(width, height, screen, state, seconds, pixelsPerMetre, new Vector4(view.Right - view.Left, 0, 0, view.Bottom - view.Top), new Vector2((view.Left + view.Right) * .5f, (view.Bottom + view.Top) * .5f), mask);
        public void DrawAtmosphere(int width, int height, Rectangle screen, in WeatherState state, double seconds, float pixelsPerMetre, in Matrix world, float units, bool mask = false) {
            if (!float.IsFinite(units) || units <= 0) throw new ArgumentOutOfRangeException(nameof(units));
            Matrix inverse = Matrix.Invert(world);
            Vector2 centre = Vector2.Transform(new Vector2(screen.X + screen.Width * .5f, screen.Y + screen.Height * .5f), inverse) / units;
            Vector2 horizontal = Vector2.TransformNormal(new Vector2(screen.Width, 0), inverse) / units, vertical = Vector2.TransformNormal(new Vector2(0, screen.Height), inverse) / units;
            Atmosphere(width, height, screen, state, seconds, pixelsPerMetre, new Vector4(horizontal.X, -horizontal.Y, vertical.X, -vertical.Y), new Vector2(centre.X, -centre.Y), mask);
        }
        private void Atmosphere(int width, int height, Rectangle screen, in WeatherState state, double seconds, float pixelsPerMetre, Vector4 basis, Vector2 centre, bool mask = false) {
            using (GraphicsPass.Capture(device, 3)) {
                transform.SetValue(Matrix.CreateOrthographicOffCenter(0, width, height, 0, 0, 1));
                // Atmosphere and parallax flakes are drawn after the scene multiply.
                // Use the same resolved irradiance as the two pre-lit cover passes.
                var lm = !mask && Barotrauma.GameMain.LightManager is { LightingEnabled: true } lights
                    ? lights.LightMap : null;
                bool useMap = lm is { IsDisposed: false };
                sceneLighting.SetValue(useMap ? lm : white);
                lightScreen.SetValue(new Vector4(width, height, useMap ? LightMapGain : 1f, useMap ? exteriorLuma : 1f));
                Vector3 litFog = FogAlbedo * .90f;
                fogColor.SetValue(new Vector4(litFog, 1));
                Vector3 flakeMist = Vector3.Min(new Vector3(.99f), Vector3.Lerp(new Vector3(.97f, .985f, 1f), skyTint, .16f) * 1.02f);
                particleTint.SetValue(new Vector4(flakeMist, 1));
                materialPass.SetValue(mask ? 1f : 0f);
                fogSettings.SetValue(new Vector4(state.Extinction, observerPosition.X, observerPosition.Y, MathF.Min(distanceScale * .18f, 2.5f)));
                windSettings.SetValue(new Vector4(state.Wind.X, state.Wind.Y, 0, 1 / MathF.Max(1, pixelsPerMetre)));
                cameraSettings.SetValue(new Vector4(centre.X, centre.Y, view.Right - view.Left, view.Top - view.Bottom));
                cameraBasis.SetValue(basis); maskBounds.SetValue(new Vector4(maskArea.Left, maskArea.Bottom, maskArea.Right - maskArea.Left, maskArea.Top - maskArea.Bottom));
                gustBounds.SetValue(new Vector4(gustArea.Left, gustArea.Bottom, gustArea.Right - gustArea.Left, gustArea.Top - gustArea.Bottom));
                gustTexture.SetValue(gustMask);
                snowSettings.SetValue(new Vector4(state.Snowfall, state.Drifting, 1f - state.Cloud, VisualSettings.WeatherHaloBloom));
                if (mask) backdropMean.SetValue(Vector2.Zero);
                else {
                    backdrop.Prepare(basis, centre, screen, width, height, new Vector2(state.Wind.X, state.Wind.Y), WeatherParticles.SuspendedAmount(state), visualAge, windTravel, verticalTravel);
                    backdropMean.SetValue(backdrop.Mean);
                }
                weatherPhase.SetValue(new Vector4((float)(windTravel * .72), (float)(verticalTravel * .72), (float)(windTravel * .26), (float)(verticalTravel * .26)));
                weatherCycle.SetValue(new Vector2(Phase(visualAge, 200) * (MathF.Tau / 200), (float)(visualAge * .04)));
                crystals.SetValue(new Vector4(PolarSky.DiamondDust(state), sunDirection.X, sunDirection.Y, Math.Clamp(sunDirection.Y * 4 + .5f, 0, 1)));
                device.BlendState = BlendState.NonPremultiplied; device.DepthStencilState = DepthStencilState.None; device.RasterizerState = RasterizerState.CullNone;
                device.Textures[0] = this.mask; device.SamplerStates[0] = SamplerState.LinearClamp;
                fogTexture.SetValue(this.mask);
                if (!mask) backdrop.Draw(false);
                fog.CurrentTechnique = weatherTech;
                screenBatch.Begin(SpriteSortMode.Immediate, BlendState.NonPremultiplied, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, fog);
                screenBatch.Draw(this.mask, screen, Color.White);
                screenBatch.End();
                if (!mask) {
                    device.Textures[0] = this.mask;
                    backdrop.Draw(true);
                }
                sceneLighting.SetValue((Texture2D)null);
            }
        }
        public void Dispose() { device.DeviceResetting -= Reset; backdrop?.Dispose(); cover?.Dispose(); flakeVertexBuffer?.Dispose(); flakeIndexBuffer?.Dispose(); flakeAtlas?.Dispose(); screenBatch?.Dispose(); sky?.Dispose(); atmosphere?.Dispose(); mask?.Dispose(); gustMask?.Dispose(); radial?.Dispose(); white?.Dispose(); fog?.Dispose(); skyShader?.Dispose(); }
    }
}
