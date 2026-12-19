using System.Reflection;
using System.Collections.Generic;
using FarseerPhysics.Dynamics;
using System;
using System.IO;
using System.Buffers.Binary;
using System.Threading;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Diagnostics;
#if CLIENT && SNOW_RD
using Vostok.Contracts;
#endif

namespace Vostok.Weather {
    internal static class WeatherClient {
        private static WeatherPainter painter;
        private static GraphicsDevice painterDevice;
        private static bool painterRejected, sceneAvailable;
        private static double retryPainterAt;
        private const float ViewRefreshSeconds = 1f / 30f;
        private static WeatherParticles particles;
        private static WeatherAirflow airflow;
        private static WeatherViewField field;
        internal static WeatherViewField PreparedField => field;
        internal static WeatherAirflow Airflow => airflow;
        internal static WeatherPainter Painter => painter;
        internal static (double X, double Y) AbsoluteMetres(Vector2 frame) {
            double u = WeatherService.UnitsPerMetre;
            return (frame.X / u, frame.Y / u);
        }
        internal static object GetVfxMetrics() => new { DrawnParticles = Particles.Count, HasRotorParticles = Particles.HasRotorParticles,
            BootParticles = Particles.BootParticles, Flakes = painter?.VisibleFlakes ?? 0, Snowfall = WeatherService.Current.Snowfall, AirBudget = active };
        internal static WeatherParticles AtmosphericParticles => particles;
        internal static int ActiveAtmosphericParticles => active;
        internal static (bool Immersed, bool ViewOverlapsZone, int BackCalls, bool Covered, bool BackSnowDrawn, WeatherRect View) DebugState =>
            (immersed, viewOverlapsZone, backCalls, covered, backSnowDrawn, view);
        private static WeatherGrid skylineGrid;
        private static readonly Identifier CineMarkerTag = "scpitd_cinematic".ToIdentifier();
        private static readonly HashSet<Item> immersedItems = new();
        private static readonly Predicate<MapEntity> frontOfSnow = InFrontOfSnow;
        private static readonly SnowBloodParticles blood = new SnowBloodParticles();
        internal static readonly SnowParticles Particles = new();
        private static float skyline;
        private static WeatherRect view;
        private static int backCalls, active, airborneStrip;
        private static float fieldTimer;
        private static ulong lastFieldSurface;
        private static uint lastAirRevision, lastExposureRevision;
        private static WeatherRect lastFieldSeen;
        private static bool covered, backSnowDrawn, farAtmosphereDrawn, drawing, immersed, viewOverlapsZone;
        private static bool snowVisible = true;
        private static bool weatherVisualsEnabled = true;
        internal static bool WeatherVisualsEnabled { get => weatherVisualsEnabled; set => weatherVisualsEnabled = value; }
        private static float quality = 1;
        internal static float Quality {
            get => quality;
            set {
                float next = Math.Clamp(value, .1f, 1);
                if (quality == next) return;
                quality = next;
                Prefs.Set("weather.quality", quality.ToString(System.Globalization.CultureInfo.InvariantCulture));
                ReleasePainter();
                if (sceneAvailable && WeatherService.Active) PreparePainter(GameMain.Instance?.GraphicsDevice);
            }
        }
        internal static void Attach(Harmony parent) {
            sceneAvailable = ModuleHost.AttachOptional(parent, "scene", AttachScene);
            ModuleHost.OnRelease(() => sceneAvailable = false);
        }

        private static void AttachScene(Harmony harmony) {
            MethodInfo drawMap = AccessTools.DeclaredMethod(typeof(GameScreen), nameof(GameScreen.DrawMap),
                new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double) });
            WeatherScenePipeline.Install(harmony);
            WeatherBackdropContract.Install(harmony, drawMap);
            ModCommands.Register("vostok_snow_draw", "on|off", args => {
                if (args is not { Length: 1 } || (args[0] != "on" && args[0] != "off")) {
                    ModLog.Message("Usage: vostok_snow_draw on|off");
                    return;
                }
                snowVisible = args[0] == "on";
                ModLog.Message("Snow drawing " + args[0]);
            });
            ModCommands.Register("vostok_weather_fx", "on|off", args => {
                if (args is not { Length: 1 } || (args[0] != "on" && args[0] != "off")) {
                    ModLog.Message("Usage: vostok_weather_fx on|off");
                    return;
                }
                weatherVisualsEnabled = args[0] == "on";
                ModLog.Message("Weather atmosphere VFX " + args[0]);
            });
#if CLIENT && SNOW_RD
            ModCommands.Register("vostok_snow_debug", "topo [on|off] | off | stats", args => {
                if (LocalDebugRound()) SnowDebugOverlay.HandleCommand(args);
                else ModLog.Message("Snow diagnostics require a local single-player round.");
            });
            ModCommands.Register("vostok_light_debug", "off|shadow|bounce|shaft|material|luma|xray|snap [tag]", args => {
                if (LocalDebugRound()) LightDebugCommand.Handle(args);
                else ModLog.Message("Light diagnostics require a local single-player round.");
            });
#endif
            HarmonyMethod traceFrame = ModuleHost.Bind(typeof(SnowLiveTrace), nameof(SnowLiveTrace.BeginFrame));
            traceFrame.priority = Priority.First + 1;
            ModuleHost.Patch(harmony, drawMap, prefix: traceFrame);
            ModuleHost.Patch(harmony, drawMap, prefix: ModuleHost.Bind(typeof(WeatherClient), nameof(Begin)), postfix: ModuleHost.Bind(typeof(WeatherClient), nameof(EndMap)), finalizer: ModuleHost.Bind(typeof(WeatherClient), nameof(FinalizeDraw)));
            // Observe the completed native map. Never redirect a lamp, suppress gap glow,
            // intercept RenderAir or set a native scene target from our lighting stage.
            ModuleHost.Patch(harmony, AccessTools.DeclaredMethod(typeof(LightManager), nameof(LightManager.RenderLightMap),
                new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(Camera), typeof(RenderTarget2D) }),
                prefix: ModuleHost.Bind(typeof(WeatherLight), nameof(WeatherLight.BeforeLightMap)),
                postfix: ModuleHost.Bind(typeof(WeatherLight), nameof(WeatherLight.AfterLightMap)),
                finalizer: ModuleHost.Bind(typeof(WeatherLight), nameof(WeatherLight.AfterLightMapFinalizer)));
            ModuleHost.Patch(harmony, AccessTools.DeclaredMethod(typeof(Submarine), nameof(Submarine.DrawBack),
                new[] { typeof(SpriteBatch), typeof(bool), typeof(Predicate<MapEntity>) }),
                prefix: ModuleHost.Bind(typeof(WeatherClient), nameof(CountBackgroundCalls)));
            // Unique boundary before character submission, ahead of the cabin slice flush.
            HarmonyMethod behindActors = ModuleHost.Bind(typeof(WeatherClient), nameof(BackgroundAfter));
            behindActors.priority = Priority.First + 1;
            ModuleHost.Patch(harmony, AccessTools.DeclaredMethod(typeof(Submarine), nameof(Submarine.DrawPaintedColors),
                new[] { typeof(SpriteBatch), typeof(bool), typeof(Predicate<MapEntity>), typeof(float) }),
                prefix: behindActors);
            ModuleHost.Patch(harmony, AccessTools.DeclaredMethod(typeof(Submarine), nameof(Submarine.DrawFront),
                new[] { typeof(SpriteBatch), typeof(bool), typeof(Predicate<MapEntity>) }),
                prefix: ModuleHost.Bind(typeof(WeatherClient), nameof(Cover)),
                postfix: ModuleHost.Bind(typeof(WeatherClient), nameof(WeatherFront)));
        }
        internal static void TraceAssets() {
            string profile = OperatingSystem.IsWindows() ? "dx11" : "opengl";
            SnowLiveTrace.Write("graphics.profile", $"effectProfile={profile} snowVisible={snowVisible}");
            foreach (string effect in new[] { "weather", "snow", "sky", "skylight", "vostok_post" })
                foreach (string backend in new[] { "dx11", "opengl" })
                    SnowLiveTrace.Asset($"Shaders/{effect}_{backend}.mgfxo");
            SnowLiveTrace.Asset(SnowSurfaceRenderer.MaterialAsset);
            foreach (string effect in new[] { "vehicle_surface", "vehicle_picture_alpha" })
                SnowLiveTrace.Asset($"Content/Vehicles/Shaders/{effect}_{profile}.mgfxo");
        }
        private static readonly Func<Vec2, Vec2> RotorWind = WeatherBov.RotorWind;
        internal static Vec2 WindAt(Vector2 world) => airflow != null && WeatherService.Active && WeatherService.InZone(world) ? airflow.Sample(WeatherMap.Local(world)) : default;
        internal static bool TryReloadSnowShader(out string message)
        {
            if (painter == null)
            {
                message = "WeatherPainter not initialized (enter a round first)";
                return false;
            }
            string profile = OperatingSystem.IsWindows() ? "dx11" : "opengl";
            string path = ModAssets.Resolve("Shaders/snow_" + profile + ".mgfxo");
            if (!File.Exists(path))
            {
                message = "Shader file missing: " + path;
                return false;
            }
            byte[] bytes = File.ReadAllBytes(path);
            if (!painter.TryReloadSnowMaterial(bytes, out string err))
            {
                message = "Shader hot-reload rolled back: " + err;
                return false;
            }
#if SNOW_RD
            Diagnostics.GpuPipelineProbe.RecordShader("Shaders/snow_" + profile + ".mgfxo", bytes);
#endif
            message = $"Reloaded {path} ({bytes.Length} B, MGFX v{bytes[4]}) + SnowSurfaceTex.png cleanly.";
            return true;
        }
        internal static void BloodDrop(Vec2 point, Vec2 velocity, double born) { if (SnowRuntime.Field != null) blood.Spawn(SnowRuntime.Field, point, velocity, born, WeatherService.Clock.Seconds); }
        internal static void Start() {
            SnowBloomBridge.Reset();
            skylineGrid = null; lastFieldSurface = 0; lastFieldSeen = default; fieldTimer = 0f;
            Particles.Clear();
            Vostok.Footsteps.Footfall.ClearDeferredAudio();
            quality = Prefs.Number("weather.quality", 1, .1f, 1);
            particles?.Dispose();
            active = 0;
            particles = new WeatherParticles(WeatherService.Config.Particles, WeatherService.Director.Seed);
            airflow = new WeatherAirflow();
            field = new WeatherViewField();
            if (sceneAvailable) {
                Vostok.Rendering.GraphicsPass.Prewarm();
                if (ReferenceEquals(Thread.CurrentThread, GameMain.MainThread))
                    PreparePainter(GameMain.Instance?.GraphicsDevice);
            }
            WeatherAudio.Start();
        }
        private static void ReleasePainter() {
            painter?.Dispose();
            painter = null;
            painterDevice = null;
            painterRejected = false; retryPainterAt = 0;
        }
        private static bool PreparePainter(GraphicsDevice graphics) {
            if (!sceneAvailable || graphics == null || graphics.IsDisposed) return false;
            if (!ReferenceEquals(painterDevice, graphics)) {
                ReleasePainter();
                painterDevice = graphics;
            }
            if (painterRejected) {
                if (Timing.TotalTime < retryPainterAt) return false;
                ReleasePainter(); painterDevice = graphics;
            }
            if (painter != null) return true;
            // Allocate normal-size render resources at round start (and on explicit
            // quality/device transitions), not while attaching the world/LOS passes.
            try {
                string backend = OperatingSystem.IsWindows() ? "dx11" : "opengl";
                byte[] weather = LoadEffect("weather", backend);
                byte[] sky = LoadEffect("sky", backend);
                byte[] snow = LoadEffect("snow", backend);
                int width = Math.Max(64, (int)(WeatherService.Config.MaskWidth * quality));
                int height = Math.Max(32, width * Math.Max(1, GameMain.GraphicsHeight) / Math.Max(1, GameMain.GraphicsWidth));
                painter = new WeatherPainter(graphics, width, height, weather, sky, snow,
                    WeatherService.Director.Seed, WeatherService.Config.Altitude, WeatherService.Config.Latitude, Math.Clamp(quality, .5f, 1));
                painter.Particles = Particles;
                return true;
            } catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) {
                painterRejected = true; retryPainterAt = Timing.TotalTime + 10;
                ModLog.Warning("Vostok weather frame unavailable on this graphics device: " + error.Message +
                    ". Vanilla lighting settings and snow simulation are unchanged.");
                return false;
            }
        }
        internal static byte[] LoadEffect(string name, string backend) {
            string relative = "Shaders/" + name + "_" + backend + ".mgfxo";
            string path = ModAssets.Resolve(relative);
            if (!File.Exists(path)) throw new FileNotFoundException("Missing MGFX: " + relative, path);
            byte[] data = File.ReadAllBytes(path);
            const int signature = 0x5846474D; // "MGFX" in little-endian v8 files.
            if (data.Length < 14 || BinaryPrimitives.ReadInt32LittleEndian(data) != signature ||
                data[4] != 8 || data[5] != (backend == "dx11" ? 1 : 0))
                throw new InvalidDataException("Invalid MGFX v8 envelope for " + relative);
#if SNOW_RD
            Diagnostics.GpuPipelineProbe.RecordShader(relative, data);
#endif
            return data;
        }
        internal static void Step(float dt) {
            Vostok.Footsteps.Footfall.DrainDeferredAudio();
            WeatherAudio.Step(dt);
            Snow.SnowField snow = SnowRuntime.Field;
            Particles.Step(dt, WeatherService.Active ? WeatherService.Current : default, snow, airflow);
            snow?.Flights.Present(dt);
            if (snow != null) blood.Step(snow, WeatherService.Clock.Seconds);
            if (snow == null || particles == null || airflow == null || WeatherService.Grid == null) return;
            airflow.ExternalWind = WeatherBov.ExternalRotor ? RotorWind : null;
            airflow.ExternalWindConcurrent = WeatherBov.RotorWindConcurrent;
            var simFrame = WeatherMap.Frame;
            var (sx, sy) = AbsoluteMetres(simFrame);
            particles.SetOrigin(sx, sy);
            Camera observerCamera = GameMain.GameScreen?.Cam;
            WeatherRect seen = observerCamera == null ? WeatherService.Grid.Bounds :
                Covering(observerCamera, simFrame, observerCamera.Resolution.X, observerCamera.Resolution.Y);
            bool overlapsZone = observerCamera != null && WeatherService.Grid.Bounds.Overlaps(seen);
            if (!ReferenceEquals(skylineGrid, WeatherService.Grid)) {
                skylineGrid = WeatherService.Grid; airborneStrip = 0;
                WeatherRect zone = skylineGrid.Bounds;
                skyline = skylineGrid.Skyline((zone.Left + zone.Right) * .5f, (zone.Right - zone.Left) * .5f);
            }
            WeatherState state = WeatherService.Current;
            float elapsed = WeatherService.Clock.Frozen ? 0 : dt;
            // Physical air and emitter phases persist while spectating or
            // outside the zone. Only presentation atlases below use the camera.
            var station = WeatherService.Grid.Bounds;
            airflow.PlaceStation(WeatherService.Grid, state.Wind);
            airflow.Step(state.Wind, elapsed);
            if (elapsed > 0) {
                // Refresh all station surfaces over at most 15 ticks; bounded
                // strips use the field's existing spatial index, not the view.
                int strips = Math.Max(1, (int)Math.Ceiling((station.Right - station.Left) / 12.0));
                float span = (station.Right - station.Left) / strips;
                for (int n = 0, count = (strips + 14) / 15; n < count; ++n) {
                    int i = airborneStrip;
                    airborneStrip = (i + 1) % strips;
                    snow.PrepareAirborne(state, new WeatherRect(station.Left + i*span, station.Bottom,
                        station.Left + (i+1)*span, station.Top), elapsed);
                }
                Particles.EmitRoofEaveFlakes(SnowRuntime.Topology, snow, state, station, elapsed);
            }
            // Budget is a density target, not a crop of the first rows.
            // Keep space for samples fading out when a quality tier changes.
            int target = (int)MathF.Ceiling(particles.Capacity * MathF.Min(quality, VisualSettings.CosmeticParticleScale));
            particles.Frame(state, elapsed, target, seen, snow, airflow);
            active = particles.Capacity;
            if (!overlapsZone) return;
            bool moved = MathF.Abs(seen.Left - lastFieldSeen.Left) > .5f || MathF.Abs(seen.Bottom - lastFieldSeen.Bottom) > .5f ||
                MathF.Abs(seen.Right - lastFieldSeen.Right) > .5f || MathF.Abs(seen.Top - lastFieldSeen.Top) > .5f;
            fieldTimer += elapsed;
            ulong surface = snow.SurfaceStamp(seen.Left, seen.Right);
            bool changed = surface != lastFieldSurface || snow.AirRevision != lastAirRevision ||
                WeatherService.Grid.AirRevision != lastExposureRevision;
            bool periodic = fieldTimer >= ViewRefreshSeconds && (MathF.Abs(state.Wind.X) > .25f || state.Snowfall > .01f || state.Drifting > .01f);
            if (moved || periodic || changed) {
                fieldTimer = 0;
                field.Prepare(snow, WeatherService.Grid.Bounds.Intersect(seen), Math.Max(64, (int)(WeatherService.Config.MaskWidth * quality)), state, airflow);
                lastFieldSeen = seen; lastFieldSurface = surface;
                lastAirRevision = snow.AirRevision; lastExposureRevision = WeatherService.Grid.AirRevision;
            }
        }
        internal static float PrepareMilliseconds { get; private set; }
        internal static float DrawMilliseconds { get; private set; }
        internal static float AtmosphereMilliseconds { get; private set; }

        private const int TimingWindowCapacity = 2048;
        private static readonly float[] histPrepare = new float[TimingWindowCapacity];
        private static readonly float[] histDraw = new float[TimingWindowCapacity];
        private static readonly float[] histAtmosphere = new float[TimingWindowCapacity];
        private static readonly float[] histTotalDraw = new float[TimingWindowCapacity];
        private static readonly float[] sortScratch = new float[TimingWindowCapacity];
        private static int timingHead, timingCount;
        private static float peakPrepare, peakDraw, peakAtmosphere, peakTotalDraw;
        private static long framePrepareTicks, frameFlakesTicks, frameAtmosphereTicks;

        internal readonly record struct PassTimingStats(float AvgMs, float P95Ms, float MaxMs, float LastMs);
        internal readonly record struct WeatherTimingSnapshot(
            int Samples,
            PassTimingStats Prepare,
            PassTimingStats Draw,
            PassTimingStats Atmosphere,
            PassTimingStats TotalDraw);

        internal static void ResetTimingWindow() {
            timingHead = 0; timingCount = 0;
            peakPrepare = peakDraw = peakAtmosphere = peakTotalDraw = 0f;
            framePrepareTicks = frameFlakesTicks = frameAtmosphereTicks = 0;
        }

        private static float TicksToMs(long ticks) => ticks * 1000f / System.Diagnostics.Stopwatch.Frequency;

        private static void RecordFrameTimings() {
            float p = TicksToMs(framePrepareTicks);
            float d = TicksToMs(coverTicks + frameFlakesTicks);
            float a = TicksToMs(frameAtmosphereTicks);
            float tot = d + a;
            histPrepare[timingHead] = p;
            histDraw[timingHead] = d;
            histAtmosphere[timingHead] = a;
            histTotalDraw[timingHead] = tot;
            timingHead = (timingHead + 1) % TimingWindowCapacity;
            if (timingCount < TimingWindowCapacity) timingCount++;
            if (p > peakPrepare) peakPrepare = p;
            if (d > peakDraw) peakDraw = d;
            if (a > peakAtmosphere) peakAtmosphere = a;
            if (tot > peakTotalDraw) peakTotalDraw = tot;
            VisualSettings.ObserveFrameTimeMs(tot + p, (float)Timing.Step);
        }

        private static PassTimingStats SummarizePass(float[] ring, float peak) {
            int n = timingCount;
            if (n <= 0) return default;
            float sum = 0f;
            for (int i = 0; i < n; i++) {
                float v = ring[i];
                sortScratch[i] = v;
                sum += v;
            }
            Array.Sort(sortScratch, 0, n);
            int idx95 = Math.Clamp((int)MathF.Ceiling(n * 0.95f) - 1, 0, n - 1);
            int lastIdx = (timingHead - 1 + TimingWindowCapacity) % TimingWindowCapacity;
            return new PassTimingStats(
                MathF.Round(sum / n, 3),
                MathF.Round(sortScratch[idx95], 3),
                MathF.Round(peak, 3),
                MathF.Round(ring[lastIdx], 3));
        }

        internal static WeatherTimingSnapshot GetTimingSnapshot() => new(
            timingCount,
            SummarizePass(histPrepare, peakPrepare),
            SummarizePass(histDraw, peakDraw),
            SummarizePass(histAtmosphere, peakAtmosphere),
            SummarizePass(histTotalDraw, peakTotalDraw));

        private static float Smooth(float current, long started) => SmoothElapsed(current, System.Diagnostics.Stopwatch.GetTimestamp() - started);
        private static float SmoothElapsed(float current, long ticks) => current + (ticks * 1000f / System.Diagnostics.Stopwatch.Frequency - current) * .05f;
        private static int nestedMaps;
        private static bool inMap;
        internal static bool NestedMap => nestedMaps!=0;
        internal static bool TryReadPackedSnowCover(Snow.SnowField snow, int support, float x, out PackedSnowCover sample)
        {
            sample = default;
            return inMap && !NestedMap && painter != null && painter.TryReadPackedCover(snow, support, x, out sample);
        }
        internal static bool TryReadLastPreparedSnowCoverDiagnostic(Snow.SnowField snow, int support, float x, out PackedSnowCover sample)
        {
            sample = default;
            return !NestedMap && painter != null && painter.TryReadPackedCover(snow, support, x, out sample);
        }
        private static void Begin(GameScreen __instance, GraphicsDevice graphics, SpriteBatch spriteBatch,out bool __state) {
            if(inMap){__state=false;nestedMaps++;return;}
            inMap=true;__state=true;
            painter?.InvalidateSnowCover();
#if CLIENT && SNOW_RD
            painter?.BeginInspectionFrame();
#endif
            WeatherNetwork.BeginSnowDraw();
            Diagnostics.GpuPipelineProbe.OnDrawMapBegin();
            framePrepareTicks = frameFlakesTicks = frameAtmosphereTicks = coverTicks = 0;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try {
                SnowLiveTrace.RenderState("DrawMap.prepare.before", graphics);
                drawing = covered = backSnowDrawn = farAtmosphereDrawn = immersed = viewOverlapsZone = false;
                backCalls = 0;
                try { Prepare(graphics); }
                catch (Exception failure) when (failure is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) {
                    // Nothing has been presented: a lost/incompatible weather resource must
                    // not leave lighting, sky or snow half enabled for this DrawMap.
                    WeatherLight.Suspend();
                    painter?.InvalidateSnowCover();
                    if (!painterRejected) ModLog.Warning("Weather frame preparation failed; using native rendering: " + failure);
                    painterRejected = true; retryPainterAt = Timing.TotalTime + 10;
                }
                SnowLiveTrace.RenderState("DrawMap.prepare.after", graphics);
                if (SnowLiveTrace.SampleFrame) SnowLiveTrace.Write("DrawMap.begin", $"preparing={drawing} ready={SnowRuntime.Ready} overlaps={viewOverlapsZone} immersed={immersed} viewport={graphics.Viewport.Width}x{graphics.Viewport.Height} cameraZoom={GameMain.GameScreen.Cam.Zoom:F3}");
            }
            finally {
                framePrepareTicks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                PrepareMilliseconds = SmoothElapsed(PrepareMilliseconds, framePrepareTicks);
            }
        }
        private static void Prepare(GraphicsDevice graphics) {
            WeatherLight.EndFrame();
            if (!WeatherService.Active || WeatherService.Grid == null) { WeatherLight.Suspend(); return; }
            Camera camera = GameMain.GameScreen.Cam;
            WeatherRect zone = WeatherService.Grid.Bounds, seen = Covering(camera, WeatherMap.DrawFrame, graphics.Viewport.Width, graphics.Viewport.Height);
            viewOverlapsZone = zone.Overlaps(seen);
            view = viewOverlapsZone ? zone.Intersect(seen) : seen;
            if (SnowRuntime.Field is not { } snow || field == null || particles == null || !PreparePainter(graphics)) {
                WeatherLight.Suspend();
                return;
            }
            // Native light-map staging can request a truck's local contour
            // before DrawBack. Prepare the same packed rows for that reader,
            // both color passes, the foundation and any mask/bloom replay.
            if (viewOverlapsZone && snowVisible && (SnowRuntime.Ready || SnowRuntime.RenderReady))
                painter.PrepareSnowCover(snow, view);
            if (viewOverlapsZone && (field.Width == 0 || view.Left < field.Bounds.Left || view.Right > field.Bounds.Right ||
                view.Top > field.Bounds.Top || view.Bottom < field.Bounds.Bottom)) {
                int maskWidth = Math.Max(64, (int)(WeatherService.Config.MaskWidth * quality));
                field.Prepare(SnowRuntime.Field, view, maskWidth, WeatherService.Current, airflow);
                lastFieldSeen = seen; lastFieldSurface = SnowRuntime.Field.SurfaceStamp(seen.Left, seen.Right);
                lastAirRevision = SnowRuntime.Field.AirRevision; lastExposureRevision = WeatherService.Grid.AirRevision;
            }
            WeatherState state = WeatherService.Current; double seconds = WeatherService.Clock.Seconds;
            SolarState sun = WeatherService.Sun;
            // Covering already inverted the actual camera transform relative
            // to DrawFrame. Detached cameras must not inherit the controlled
            // character's altitude or project fog from a distant submarine.
            // Body exposure for weather gameplay and audio stays independent.
            Vec2 observer = new((seen.Left + seen.Right) * .5f, (seen.Bottom + seen.Top) * .5f);
            // Anchor sky parallax to the character/camera target rather than mouse-look cursor offset,
            // so moving the cursor around never shifts the sky, sun halo, clouds, or horizon.
            Vec2 skyAnchor = camera.TargetPos != Vector2.Zero && Character.Controlled is { Removed: false }
                ? WeatherMap.Local(camera.TargetPos)
                : observer;
            immersed = viewOverlapsZone || observer.Y >= zone.Bottom - 40f;
            if (immersed) WeatherLight.Prepare(WeatherService.Grid, seen);
            else WeatherLight.Suspend();
            Particles.RenderFraction = Math.Clamp((float)Timing.Alpha, 0f, 1f);
            float renderLead = Particles.RenderFraction * (float)Timing.Step;
            particles.Present(WeatherService.Clock.Frozen ? 0 : renderLead);
            painter.Prepare(field, zone, seen, view, skyAnchor, state, sun, seconds, WeatherService.Director.Day(seconds), WeatherService.Director.DayOfYear(seconds), WeatherService.OutdoorLight, skyline, hasMask: viewOverlapsZone, pool: particles);
            SnowRuntime.Field?.Flights.SetRenderLead(renderLead);
            // Frame remains native until ActivateBackdrop publishes the verified bundle.
        }
#if CLIENT && SNOW_RD
        private static SnowParticle[] inspectionBuffer;
        private static bool LocalDebugRound() => GameMain.NetworkMember == null && GameMain.Client == null &&
            GameMain.GameSession is { IsRunning: true } && ReferenceEquals(Screen.Selected, GameMain.GameScreen);
        // Called from the SP inspector's completed DrawMap, not from either
        // fixed ticks or a bloom replay. Even with disabled snow/no MGFX the
        // real CPU physics can be inspected without claiming a render exists.
        internal static void PublishSnowInspection(Camera camera, Viewport viewport) {
            var sink = SceneInspection.Sink;
            if (sink == null || !sink.Wants(InspectLayer.Snow) || camera == null ||
                !WeatherService.Active || SnowRuntime.Field is not { } snow || particles == null ||
                viewport.Width < 1 || viewport.Height < 1) return;
            Vector2 frame = WeatherMap.DrawFrame;
            var (drawOriginX, drawOriginY) = AbsoluteMetres(frame);
            WeatherRect bounds = Covering(camera, frame, viewport.Width, viewport.Height);
            ReadOnlySpan<SnowParticle> flakes;
            if (!sceneAvailable || painter == null || !painter.TakeInspection(out flakes)) {
                if (inspectionBuffer == null || inspectionBuffer.Length != particles.Capacity) inspectionBuffer = new SnowParticle[particles.Capacity];
                int n = particles.Collect(WeatherService.Current, bounds, active, inspectionBuffer, drawOriginX, drawOriginY);
                flakes = inspectionBuffer.AsSpan(0, n);
            }
            var grid = snow.Grid;
            var box = grid.Bounds.Intersect(bounds);
            if (!(box.Right > box.Left && box.Top > box.Bottom)) return;
            double cell = grid.Cell;
            int x0 = Math.Max(0, (int)Math.Ceiling((box.Left - grid.Origin.X)/cell));
            int x1 = Math.Min(grid.Width, (int)Math.Floor((box.Right - grid.Origin.X)/cell));
            int y0 = Math.Max(0, (int)Math.Ceiling((box.Bottom - grid.Origin.Y)/cell));
            int y1 = Math.Min(grid.Height, (int)Math.Floor((box.Top - grid.Origin.Y)/cell));
            int stride = Math.Max(1, (Math.Max(x1-x0+1, y1-y0+1)+31)/32);
            for (int i = (x0+stride-1)/stride*stride; i <= x1; i += stride) {
                double x = drawOriginX + grid.Origin.X + i*cell;
                sink.Line(new InspectLine(InspectMark.SnowGrid, i, x, drawOriginY+box.Bottom, x, drawOriginY+box.Top, 0));
            }
            for (int j = (y0+stride-1)/stride*stride; j <= y1; j += stride) {
                double y = drawOriginY + grid.Origin.Y + j*cell;
                sink.Line(new InspectLine(InspectMark.SnowGrid, ~j, drawOriginX+box.Left, y, drawOriginX+box.Right, y, 0));
            }
            int every = Math.Max(1, (flakes.Length+95)/96);
            for (int i = 0; i < flakes.Length; i += every) {
                ref readonly var p = ref flakes[i];
                const double horizon = .10; // seconds; endpoints remain SI world metres
                double v = Math.Sqrt(p.WorldVx*p.WorldVx + p.WorldVy*p.WorldVy);
                sink.Line(new InspectLine(InspectMark.SnowVelocity, p.StableId, p.WorldX,p.WorldY,
                    p.WorldX+horizon*p.WorldVx, p.WorldY+horizon*p.WorldVy, v));
            }
        }
#endif

        private const float CoverMargin = .12f;
        private static WeatherRect Covering(Camera camera, Vector2 frame, int width, int height) {
            // SpriteBatch.Transform is in display units, +Y down. Invert
            // the actual rolled basis and cancel the frame before narrowing.
            Matrix inv = Matrix.Invert(camera.Transform);
            float w = width * .5f, h = height * .5f;
            Vector2 centre = new(
                (float)(((double)w*inv.M11 + (double)h*inv.M21 + inv.M41 - frame.X) / WeatherService.UnitsPerMetre),
                (float)((-(double)w*inv.M12 - (double)h*inv.M22 - inv.M42 - frame.Y) / WeatherService.UnitsPerMetre));
            float dx = (MathF.Abs(inv.M11) * w + MathF.Abs(inv.M21) * h) * (1 + CoverMargin) / WeatherService.UnitsPerMetre;
            float dy = (MathF.Abs(inv.M12) * w + MathF.Abs(inv.M22) * h) * (1 + CoverMargin) / WeatherService.UnitsPerMetre;
            return new WeatherRect(centre.X - dx, centre.Y - dy, centre.X + dx, centre.Y + dy);
        }
        private static void CountBackgroundCalls() { if (!NestedMap && WeatherLight.Prepared) backCalls++; }
        // Direct DrawMap callsite only. At this boundary there are no actors, items
        // or foreground pixels; native occludable structures are still drawn afterwards.
        internal static void ActivateBackdrop(SpriteBatch batch, RenderTarget2D background) {
            if (NestedMap || drawing || !immersed || !viewOverlapsZone || painter == null) return;
            var graphics = batch.GraphicsDevice;
            if (graphics.RenderTargetCount != 1 || background is not { IsDisposed: false, IsContentLost: false } ||
                !Vostok.Rendering.GraphicsPass.IsCurrentTarget(graphics, background) ||
                background.Width != graphics.Viewport.Width || background.Height != graphics.Viewport.Height) return;
            drawing = WeatherLight.Present(batch, background, painter);
        }

        internal static void ApplyLightMap(Texture2D map) {
            if (!NestedMap && map is RenderTarget2D native) {
                map = WeatherLight.SceneMap(native);
                if (drawing && immersed && WeatherLight.MultiplyKeepAlpha is { } keepAlpha && map?.GraphicsDevice is { } gd)
                    gd.BlendState = keepAlpha;
            }
            GraphicsQuad.UseBasicEffect(map);
        }
        private static void BackgroundAfter(SpriteBatch spriteBatch, bool editing) {
            // Native DrawMap submits the last background batch before any character pass.
            // True 2.5D order:
            //   Back structures -> Slice 1 Far Atmosphere & Far Flakes (L1) -> Pass 0 Back Snow & Cavity ->
            //   Immersed crates/items -> Characters/Vehicles -> Pass 1 Foreground Collar ->
            //   Slice 2 Mid Spindrift & Mid Flakes (L0/L2/L4-6) -> Front Trusses -> LightMap ->
            //   Slice 3 Foreground Volumetric Air, Headlight Beams & Hero Flakes (L3).
            if (NestedMap || editing || !drawing || !viewOverlapsZone || painter == null) return;
            bool drawFarAtmo = weatherVisualsEnabled && !farAtmosphereDrawn && immersed;
            bool drawBackSnow = snowVisible && !backSnowDrawn && painter.SnowCoverReady(SnowRuntime.Field) &&
                (SnowRuntime.Ready || SnowRuntime.RenderReady) && SnowRuntime.Field != null;
            if (!drawFarAtmo && !drawBackSnow) return;
            if (drawFarAtmo) farAtmosphereDrawn = true;
            if (drawBackSnow) backSnowDrawn = true;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            Camera cam = GameMain.GameScreen.Cam;
            Matrix transform = WeatherMap.DrawTransform(cam.Transform);
            float pixelsPerMetre = PixelsPerMetre(cam);
            WeatherState state = WeatherService.Current;
            spriteBatch.End();
            SnowLiveTrace.RenderState("snow.back.before", spriteBatch.GraphicsDevice);
            try {
                if (drawFarAtmo) {
                    Viewport vp = spriteBatch.GraphicsDevice.Viewport;
                    painter.DrawFarAtmosphere(vp.Width, vp.Height, new Rectangle(0, 0, vp.Width, vp.Height),
                        state, WeatherService.Clock.Seconds, pixelsPerMetre, transform, WeatherService.UnitsPerMetre);
                    if (snowVisible && particles != null) {
                        painter.DrawFarFlakes(SnowRuntime.Field, particles, active, state, transform,
                            WeatherService.UnitsPerMetre, pixelsPerMetre);
                    }
                }
                if (drawBackSnow) {
                    painter.DrawSnow(SnowRuntime.Field, state, transform, WeatherService.UnitsPerMetre, pixelsPerMetre, 0f);
                    if (SnowLiveTrace.SampleFrame) SnowLiveTrace.Write("snow.back", $"DrawBackCall={backCalls} revision={SnowRuntime.Field.Revision}");
                }
            }
            finally {
                SnowLiveTrace.RenderState("snow.back.after", spriteBatch.GraphicsDevice);
                ResumeFront(spriteBatch, cam);
                coverTicks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            }
            if (!drawBackSnow) return;
            // Draw snow-immersed crates/barrels/deck props ON TOP OF Pass 0 back snow, STRICTLY BEHIND characters (depth >= 0.48 > human 0.10..0.35),
            // and partially occluded from the front by Pass 1 foreground collar in Cover().
            FindImmersedItems(SnowRuntime.Field);
            foreach (Item item in immersedItems) {
                float safeDepth = Math.Clamp(item.GetDrawDepth(), .48f, .50f);
                item.Draw(spriteBatch, false, false, null, safeDepth);
            }
            Vostok.Fire.BarrelFire.DrawDeckFire(spriteBatch, cam);
        }
        private static void Cover(SpriteBatch spriteBatch, bool editing, ref Predicate<MapEntity> predicate) {
            if (NestedMap || editing || predicate != null || !drawing || painter == null || covered) return;
            covered = true;
            if (!viewOverlapsZone) return;
            if (backSnowDrawn && immersedItems.Count != 0) predicate = frontOfSnow;
            bool snowRenderable = snowVisible && SnowRuntime.Field != null && (SnowRuntime.Ready || SnowRuntime.RenderReady);
            bool drawGroundSnow = snowRenderable && (backSnowDrawn || Particles.HasRotorParticles);
            bool drawMidWeather = weatherVisualsEnabled && immersed;
            if (!drawGroundSnow && !drawMidWeather) return;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            Camera cam = GameMain.GameScreen.Cam;
            Matrix transform = WeatherMap.DrawTransform(cam.Transform);
            float pixelsPerMetre = PixelsPerMetre(cam);
            WeatherState state = WeatherService.Current;
            spriteBatch.End();
            SnowLiveTrace.RenderState("snow.front.before", spriteBatch.GraphicsDevice);
            try {
                // WaterRenderer.RenderWater overwrites renderTargetFinal.a with 1.0; restore exact
                // foreground scene coverage from renderTarget + renderTargetDamageable before DrawFront
                // so the emissive sky underlay composites strictly behind scene objects after LightMap * 2.
                if (GameMain.GameScreen is { } gs)
                {
#if SNOW_RD
                    Diagnostics.GpuPipelineProbe.OnSnowBoundary("06a_restore_coverage", gs.renderTargetFinal);
                    Diagnostics.GpuPipelineProbe.OnSnowBoundary("06b_damageable", gs.renderTargetDamageable);
#endif
                    WeatherLight.RestoreSceneAlpha(gs.renderTarget, gs.renderTargetDamageable);
#if SNOW_RD
                    Diagnostics.GpuPipelineProbe.OnSnowBoundary("06c_front_snow", gs.renderTargetFinal);
#endif
                }
                if (drawGroundSnow) {
                    painter.DrawSnow(SnowRuntime.Field, state, transform, WeatherService.UnitsPerMetre, pixelsPerMetre, 1f);
                    if (Diagnostics.GpuPipelineProbe.Stage1CaptureActive && painter.SnowCoverReady(SnowRuntime.Field)) {
                        Diagnostics.GpuPipelineProbe.NotifyPass1Drawn(painter, SnowRuntime.Field,
                            state, transform, WeatherService.UnitsPerMetre, pixelsPerMetre);
                    }
                    if (backSnowDrawn && (Snow.SnowTuning.EnableContactParticles || SnowRuntime.Field.Flights.Count > 0)) {
                        painter.DrawContactEffects(SnowRuntime.Field, transform, pixelsPerMetre);
                    }
                }
                if (drawMidWeather) {
                    Viewport vp = spriteBatch.GraphicsDevice.Viewport;
                    painter.DrawMidAtmosphere(vp.Width, vp.Height, new Rectangle(0, 0, vp.Width, vp.Height),
                        state, WeatherService.Clock.Seconds, pixelsPerMetre, transform, WeatherService.UnitsPerMetre);
                    if (snowVisible && particles != null) {
                        painter.DrawMidFlakes(SnowRuntime.Field, particles, active, state, transform,
                            WeatherService.UnitsPerMetre, pixelsPerMetre);
                    }
                }
                if (SnowLiveTrace.SampleFrame) SnowLiveTrace.Write("snow.front", $"coveredItems={immersedItems.Count}");
            }
            finally {
                SnowLiveTrace.RenderState("snow.front.after", spriteBatch.GraphicsDevice);
                ResumeFront(spriteBatch, cam);
                coverTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
            }
        }
        internal static bool IsImmersedProp(Item item) => backSnowDrawn && immersedItems.Contains(item);
        private static bool InFrontOfSnow(MapEntity entity) => entity is not Item item || !immersedItems.Contains(item);
        private static void FindImmersedItems(Snow.SnowField snow) {
            immersedItems.Clear();
            Vector2 frame = WeatherMap.DrawFrame;
            float units = WeatherService.UnitsPerMetre, scale = FarseerPhysics.ConvertUnits.ToDisplayUnits(1f) / units;
            WeatherGrid grid = WeatherService.Grid;
            IReadOnlyList<MapEntity> visible = Submarine.visibleEntities ?? MapEntity.MapEntityList;
            for (int i = 0; i < visible.Count; i++) {
                if (visible[i] is not Item { Removed: false, DrawOverWater: true, InWater: false, ParentInventory: null } item ||
                    WeatherBov.IsVehicle(item)) continue;
                if (item.GetComponent<Barotrauma.Items.Components.Door>() != null ||
                    item.GetComponent<Barotrauma.Items.Components.Ladder>() != null ||
                    item.GetComponent<Barotrauma.Items.Components.Wire>() != null ||
                    item.GetComponent<Barotrauma.Items.Components.Controller>() != null) continue;

                if (item.body is { Enabled: true, FarseerBody: { Enabled: true, BodyType: FarseerPhysics.BodyType.Dynamic } body } physics &&
                    item.GetComponent<Barotrauma.Items.Components.Holdable>() is not { Attached: true }) {
                    physics.UpdateDrawPosition();
                    Vector2 p = (physics.DrawPosition - frame) / units;
                    // Include the entire drawn pan and shaft even when the small
                    // physical fixture is resting above a neighbouring crest.
                    if (item.GetComponent<VostokSnowShovel>() != null ||
                        Snow.SnowContacts.IntersectsCover(snow, body, new Vec2(p.X, p.Y), physics.DrawRotation, scale, in view))
                        immersedItems.Add(item);
                    continue;
                }

                // Static deck props & burning barrels (e.g. barrel_erc at SpriteDepth=0.49) must never draw over characters
                // or over Pass 1 foreground snow when sitting on snow-zone decks.
                float sd = item.SpriteDepth;
                bool barrel = item.Prefab.Identifier.Value.Contains("barrel", StringComparison.OrdinalIgnoreCase);
                if (!barrel && (sd < .35f || sd > .505f)) continue;
                if (item.HasTag(CineMarkerTag)) continue;
                Rectangle wr = item.WorldRect;
                Vec2 center = new((wr.X + wr.Width * 0.5f - frame.X) / units, (wr.Y - wr.Height * 0.5f - frame.Y) / units);
                Vec2 bottom = new(center.X, (wr.Y - wr.Height - frame.Y) / units);
                float halfWidth = wr.Width * .5f / units;
                if (center.X + halfWidth < view.Left || center.X - halfWidth > view.Right ||
                    bottom.Y > view.Top || bottom.Y + wr.Height / units < view.Bottom) continue;
                bool exposed = grid != null && grid.Bounds.Contains(center.X, center.Y) && grid.ExposureAt(center.X, center.Y) > 0.15f;
                bool nearSnow = snow.FindCover(bottom, 0.55f, includePrediction: true) >= 0;
                if (exposed || nearSnow) immersedItems.Add(item);
            }
        }
        private static long coverTicks;
        private static void WeatherFront(SpriteBatch spriteBatch) {
            if (NestedMap || !drawing || !covered || painter == null) return;
            Camera cam = GameMain.GameScreen.Cam;
            Matrix transform = WeatherMap.DrawTransform(cam.Transform);
            float pixelsPerMetre = PixelsPerMetre(cam);
            WeatherState state = WeatherService.Current;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            spriteBatch.End();
            SnowLiveTrace.RenderState("weather.front.before", spriteBatch.GraphicsDevice);
            long drawEnd = 0;
            try {
                if (snowVisible && backSnowDrawn && (SnowRuntime.Ready || SnowRuntime.RenderReady) && painter.SnowCoverReady(SnowRuntime.Field)) {
                    // Blend the 0.48 m concrete ground slab directly beneath outdoor snow chains seamlessly
                    // into the snow texture (strictly after Submarine.DrawFront draws CC_CW_H4 and before LightMap * 2;
                    // never touches indoor room floors, roofs, or bridges).
#if SNOW_RD
                    Diagnostics.GpuPipelineProbe.OnSnowBoundary("06d_foundation", GameMain.GameScreen.renderTargetFinal);
#endif
                    painter.DrawSnow(SnowRuntime.Field, state, transform, WeatherService.UnitsPerMetre, pixelsPerMetre, 2f);
                }
                if (SnowLiveTrace.SampleFrame) SnowLiveTrace.Write("snow.particles", $"atmosphereBudget={active} contactParticles={Particles.Count} flights={SnowRuntime.Field?.Flights.Count ?? 0} snowfall={state.Snowfall:F3} drifting={state.Drifting:F3} wind={state.Wind.X:F2},{state.Wind.Y:F2} pixelsPerMetre={pixelsPerMetre:F2}");
                if (blood.Active.Length > 0) {
                    spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearClamp, DepthStencilState.None, transformMatrix: transform);
                    try { painter.DrawBlood(spriteBatch, blood.Active, WeatherService.UnitsPerMetre, pixelsPerMetre); }
                    finally { spriteBatch.End(); }
                }
                drawEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                // Exclude synchronous GPU probe readback from runtime DrawMilliseconds telemetry
                if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnAfterWeatherFront(GameMain.GameScreen);
            }
            finally {
                SnowLiveTrace.RenderState("weather.front.after", spriteBatch.GraphicsDevice);
                ResumeFront(spriteBatch, cam);
                long endTicks = drawEnd != 0 ? drawEnd : System.Diagnostics.Stopwatch.GetTimestamp();
                frameFlakesTicks = endTicks - started;
                DrawMilliseconds = SmoothElapsed(DrawMilliseconds, coverTicks + frameFlakesTicks);
            }
        }
        // A single, unconditional scene boundary. Barotrauma's LOS, injury,
        // character foreground and post effects run after this callback.
        internal static void DrawLitAtmosphere(SpriteBatch batch) {
            if (NestedMap) return;
            if (drawing && covered && painter != null && immersed) {
                // Composite full-dynamic-range emissive sky strictly behind lit foreground objects
                // using exact preserved scene coverage (renderTargetFinal.a) before foreground fog.
#if SNOW_RD
                Diagnostics.GpuPipelineProbe.OnSnowBoundary("07a_underlay", GameMain.GameScreen.renderTargetFinal);
#endif
                WeatherLight.UnderlayBackdrop(painter);
            }
            if (weatherVisualsEnabled && drawing && covered && painter != null && immersed) {
                Camera cam = GameMain.GameScreen.Cam;
                Matrix transform = WeatherMap.DrawTransform(cam.Transform);
                float pixelsPerMetre = PixelsPerMetre(cam);
                WeatherState state = WeatherService.Current;
                SnowLiveTrace.RenderState("weather.atmosphere.before", batch.GraphicsDevice);
                if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnLitBeforeAtmosphere(GameMain.GameScreen);
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                Viewport viewport = batch.GraphicsDevice.Viewport;
                painter.DrawAtmosphere(viewport.Width, viewport.Height,
                    new Rectangle(0, 0, viewport.Width, viewport.Height), state,
                    WeatherService.Clock.Seconds, pixelsPerMetre, transform, WeatherService.UnitsPerMetre);
                if (snowVisible && particles != null)
                    painter.DrawFlakes(SnowRuntime.Field, particles, active, state, transform, WeatherService.UnitsPerMetre, pixelsPerMetre);
                Vostok.Vehicles.Effects.FxRenderer.DrawTruckLightVolumetrics(batch.GraphicsDevice, cam, state);
                frameAtmosphereTicks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                AtmosphereMilliseconds = SmoothElapsed(AtmosphereMilliseconds, frameAtmosphereTicks);
                SnowLiveTrace.RenderState("weather.atmosphere.after", batch.GraphicsDevice);
                if (SnowLiveTrace.SampleFrame) SnowLiveTrace.Write("weather.atmosphere", $"extinction={state.Extinction:F4} los={GameMain.LightManager.LosMode} losEnabled={GameMain.LightManager.LosEnabled}");
                if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnLitAfterAtmosphere(GameMain.GameScreen);
            }
#if CLIENT && SNOW_RD
            if (SnowDebugOverlay.AnyEnabled && LocalDebugRound()) SnowDebugOverlay.Draw(batch);
#endif
        }
        private static void ResumeFront(SpriteBatch spriteBatch, Camera cam) =>
            spriteBatch.Begin(SpriteSortMode.BackToFront, BlendState.NonPremultiplied, null, DepthStencilState.None, null, null, cam.Transform);
        private static float PixelsPerMetre(Camera cam) =>
            WeatherService.UnitsPerMetre * new Vector2(cam.Transform.M11, cam.Transform.M12).Length();
        internal static RenderTarget2D BloomSource(RenderTarget2D source)
        {
            // The HDR pass can be called without a completed DrawMap; never
            // replay the previous frame's pre-packed snow in that case.
            if (source == null || !drawing || !covered || painter == null || GameMain.GameScreen?.Cam == null) return source;
            Camera camera = GameMain.GameScreen.Cam;
            bool drawSnow = snowVisible && backSnowDrawn && (SnowRuntime.Ready || SnowRuntime.RenderReady) && painter.SnowCoverReady(SnowRuntime.Field);
            Matrix transform = WeatherMap.DrawTransform(camera.Transform) * Matrix.CreateScale(source.Width / (float)GameMain.GraphicsWidth, source.Height / (float)GameMain.GraphicsHeight, 1);
            return painter.BloomSource(source, SnowRuntime.Field, particles, active, WeatherService.Current, WeatherService.Clock.Seconds, transform, WeatherService.UnitsPerMetre, PixelsPerMetre(camera) * source.Width / GameMain.GraphicsWidth, immersed && weatherVisualsEnabled, drawSnow);
        }
        private static void End() {
            if (drawing) {
                RecordFrameTimings();
                if (SnowLiveTrace.SampleFrame)
                    SnowLiveTrace.Write("DrawMap.end", $"backCalls={backCalls} frontReached={covered} backSnowDrawn={backSnowDrawn} lightmapComposited={WeatherLight.Composited}");
            }
            drawing = false; immersedItems.Clear(); WeatherLight.EndFrame();
            WeatherNetwork.EndSnowDraw();
        }
        private static void EndMap(bool __state,bool __runOriginal) {
            if(!__state)return;
            inMap=false;End();
        }
        private static Exception FinalizeDraw(Exception __exception,bool __state) {
            if(!__state){if(nestedMaps>0)nestedMaps--;}
            else if(__exception!=null){inMap=false;End();}
            return __exception;
        }
        internal static void Release() {
#if CLIENT && SNOW_RD
            inspectionBuffer = null;
#endif
            inMap=false;nestedMaps=0;End(); Vostok.Footsteps.Footfall.ClearDeferredAudio(); SnowDebugOverlay.Reset(); WeatherLight.Release(); WeatherLightHalos.Release(); ReleasePainter(); particles?.Dispose(); particles = null; airflow = null; field = null; skylineGrid = null; blood.Clear(); Particles.Clear(); WeatherAudio.Release(); }
    }
}
