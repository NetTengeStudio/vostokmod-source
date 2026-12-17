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

namespace Vostok.Weather {
    internal static class WeatherClient {
        private static WeatherPainter painter;
        private static GraphicsDevice painterDevice;
        private static bool painterRejected;
        private static double retryPainterAt;
        private const float ViewRefreshSeconds = 1f / 30f;
        private static WeatherParticles particles;
        private static WeatherAirflow airflow;
        private static WeatherViewField field;
        internal static WeatherViewField PreparedField => field;
        internal static WeatherAirflow Airflow => airflow;
        internal static WeatherPainter Painter => painter;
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
        private static int backCalls, active;
        private static float fieldTimer;
        private static ulong lastFieldSurface;
        private static uint lastAirRevision, lastExposureRevision;
        private static WeatherRect lastFieldSeen;
        private static bool covered, backSnowDrawn, drawing, immersed, viewOverlapsZone;
        private static bool snowVisible = true;
        private static float quality = 1;
        internal static float Quality {
            get => quality;
            set {
                float next = Math.Clamp(value, .1f, 1);
                if (quality == next) return;
                quality = next;
                Prefs.Set("weather.quality", quality.ToString(System.Globalization.CultureInfo.InvariantCulture));
                ReleasePainter();
                if (WeatherService.Active) PreparePainter(GameMain.Instance?.GraphicsDevice);
            }
        }
        internal static void Attach(Harmony harmony) {
            MethodInfo drawMap = AccessTools.Method(typeof(GameScreen), nameof(GameScreen.DrawMap));
            WeatherScenePipeline.Install(harmony);
            WeatherBackdropContract.Install(harmony, drawMap);
            SnowBloomBridge.Attach(harmony);
            MapWallSnow.Attach(harmony);
            ModCommands.Register("vostok_snow_draw", "on|off", args => {
                if (args is not { Length: 1 } || (args[0] != "on" && args[0] != "off")) {
                    ModLog.Message("Usage: vostok_snow_draw on|off");
                    return;
                }
                snowVisible = args[0] == "on";
                ModLog.Message("Snow drawing " + args[0]);
            });
            ModCommands.Register("vostok_snow_debug", "topo [on|off] | off | stats", SnowDebugOverlay.HandleCommand);
            ModCommands.Register("vostok_light_debug", "off|shadow|bounce|shaft|material|luma|xray|snap [tag]", LightDebugCommand.Handle);
            HarmonyMethod traceFrame = ModuleHost.Bind(typeof(SnowLiveTrace), nameof(SnowLiveTrace.BeginFrame));
            traceFrame.priority = Priority.First + 1;
            harmony.Patch(drawMap, prefix: traceFrame);
            harmony.Patch(drawMap, prefix: ModuleHost.Bind(typeof(WeatherClient), nameof(Begin)), postfix: ModuleHost.Bind(typeof(WeatherClient), nameof(End)), finalizer: ModuleHost.Bind(typeof(WeatherClient), nameof(FinalizeDraw)));
            // Observe the completed native map. Never redirect a lamp, suppress gap glow,
            // intercept RenderAir or set a native scene target from our lighting stage.
            harmony.Patch(AccessTools.Method(typeof(LightManager), nameof(LightManager.RenderLightMap)),
                postfix: ModuleHost.Bind(typeof(WeatherLight), nameof(WeatherLight.AfterLightMap)));
            harmony.Patch(AccessTools.Method(typeof(Submarine), nameof(Submarine.DrawBack)),
                prefix: ModuleHost.Bind(typeof(WeatherClient), nameof(CountBackgroundCalls)));
            // Unique boundary before character submission, ahead of the cabin slice flush.
            HarmonyMethod behindActors = ModuleHost.Bind(typeof(WeatherClient), nameof(BackgroundAfter));
            behindActors.priority = Priority.First + 1;
            harmony.Patch(AccessTools.Method(typeof(Submarine), nameof(Submarine.DrawPaintedColors)),
                prefix: behindActors);
            harmony.Patch(AccessTools.Method(typeof(Submarine), nameof(Submarine.DrawFront)),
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
            Vostok.Rendering.GraphicsPass.Prewarm();
            if (ReferenceEquals(Thread.CurrentThread, GameMain.MainThread))
                PreparePainter(GameMain.Instance?.GraphicsDevice);
            WeatherAudio.Start();
        }
        private static void ReleasePainter() {
            painter?.Dispose();
            painter = null;
            painterDevice = null;
            painterRejected = false; retryPainterAt = 0;
        }
        private static bool PreparePainter(GraphicsDevice graphics) {
            if (graphics == null || graphics.IsDisposed) return false;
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
            if (snow == null || particles == null || airflow == null || GameMain.GameScreen?.Cam == null || WeatherService.Grid == null) return;
            airflow.ExternalWind = WeatherBov.ExternalRotor ? RotorWind : null;
            airflow.ExternalWindConcurrent = WeatherBov.RotorWindConcurrent;
            WeatherRect seen = Covering(GameMain.GameScreen.Cam, WeatherMap.Frame);
            bool overlapsZone = WeatherService.Grid.Bounds.Overlaps(seen);
            if (!ReferenceEquals(skylineGrid, WeatherService.Grid)) {
                skylineGrid = WeatherService.Grid;
                WeatherRect zone = skylineGrid.Bounds;
                skyline = skylineGrid.Skyline((zone.Left + zone.Right) * .5f, (zone.Right - zone.Left) * .5f);
            }
            WeatherState state = WeatherService.Current;
            float elapsed = WeatherService.Clock.Frozen ? 0 : dt;
            if (overlapsZone) {
                snow.PrepareAirborne(state, seen, elapsed);
                Particles.EmitRoofEaveFlakes(SnowRuntime.Topology, snow, state, seen, elapsed);
                airflow.Place(WeatherService.Grid, new Vec2((seen.Left + seen.Right) * .5f, (seen.Bottom + seen.Top) * .5f), state.Wind);
                airflow.Step(state.Wind, elapsed);
            }
            // Budget is a density target, not a crop of the first rows.
            // Keep space for samples fading out when a quality tier changes.
            int target = (int)MathF.Ceiling(particles.Capacity * quality * VisualSettings.CosmeticParticleScale);
            particles.Frame(state, elapsed, target, seen, snow, overlapsZone ? airflow : null);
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
        private static void Begin(GraphicsDevice graphics) {
            WeatherNetwork.BeginSnowDraw();
            Diagnostics.GpuPipelineProbe.OnDrawMapBegin();
            framePrepareTicks = frameFlakesTicks = frameAtmosphereTicks = coverTicks = 0;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try {
                SnowLiveTrace.RenderState("DrawMap.prepare.before", graphics);
                drawing = covered = backSnowDrawn = immersed = viewOverlapsZone = false;
                backCalls = 0;
                try { Prepare(graphics); }
                catch (Exception failure) when (failure is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) {
                    // Nothing has been presented: a lost/incompatible weather resource must
                    // not leave lighting, sky or snow half enabled for this DrawMap.
                    WeatherLight.Suspend();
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
            WeatherRect zone = WeatherService.Grid.Bounds, seen = Covering(camera, WeatherMap.DrawFrame);
            viewOverlapsZone = zone.Overlaps(seen);
            view = viewOverlapsZone ? zone.Intersect(seen) : seen;
            if (SnowRuntime.Field == null || field == null || particles == null || !PreparePainter(graphics)) {
                WeatherLight.Suspend();
                return;
            }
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
            immersed = viewOverlapsZone || observer.Y >= zone.Bottom - 40f;
            if (immersed) WeatherLight.Prepare(WeatherService.Grid, seen);
            else WeatherLight.Suspend();
            Particles.RenderFraction = Math.Clamp((float)Timing.Alpha, 0f, 1f);
            float renderLead = Particles.RenderFraction * (float)Timing.Step;
            particles.Present(WeatherService.Clock.Frozen ? 0 : renderLead);
            painter.Prepare(field, zone, seen, view, observer, state, sun, seconds, WeatherService.Director.Day(seconds), WeatherService.Director.DayOfYear(seconds), WeatherService.OutdoorLight, skyline, hasMask: viewOverlapsZone, pool: particles);
            SnowRuntime.Field?.Flights.SetRenderLead(renderLead);
            // Frame remains native until ActivateBackdrop publishes the verified bundle.
        }
        private const float CoverMargin = .12f;
        private static WeatherRect Covering(Camera camera, Vector2 frame) {
            Matrix inv = Matrix.Invert(camera.Transform);
            float w = GameMain.GraphicsWidth * .5f, h = GameMain.GraphicsHeight * .5f;
            Vector2 centre = Vector2.Transform(new Vector2(w, h), inv);
            centre = (new Vector2(centre.X, -centre.Y) - frame) / WeatherService.UnitsPerMetre;
            float dx = (MathF.Abs(inv.M11) * w + MathF.Abs(inv.M21) * h) * (1 + CoverMargin) / WeatherService.UnitsPerMetre;
            float dy = (MathF.Abs(inv.M12) * w + MathF.Abs(inv.M22) * h) * (1 + CoverMargin) / WeatherService.UnitsPerMetre;
            return new WeatherRect(centre.X - dx, centre.Y - dy, centre.X + dx, centre.Y + dy);
        }
        private static void CountBackgroundCalls() { if (WeatherLight.Prepared) backCalls++; }
        // Direct DrawMap callsite only. At this boundary there are no actors, items
        // or foreground pixels; native occludable structures are still drawn afterwards.
        internal static void ActivateBackdrop(SpriteBatch batch, RenderTarget2D background) {
            if (drawing || !immersed || !viewOverlapsZone || painter == null) return;
            var graphics = batch.GraphicsDevice;
            if (graphics.RenderTargetCount != 1 || background is not { IsDisposed: false, IsContentLost: false } ||
                !Vostok.Rendering.GraphicsPass.IsCurrentTarget(graphics, background) ||
                background.Width != graphics.Viewport.Width || background.Height != graphics.Viewport.Height) return;
            drawing = WeatherLight.Present(background, painter);
        }

        internal static void ApplyLightMap(Texture2D map) =>
            GraphicsQuad.UseBasicEffect(map is RenderTarget2D native ? WeatherLight.SceneMap(native) : map);
        private static void BackgroundAfter(SpriteBatch spriteBatch, bool editing) {
            // Native DrawMap submits the last background batch before any character pass.
            // True 2.5D order: Back structures -> Pass 0 Back Snow & Cavity -> Immersed crates/items -> Characters/Vehicles -> Pass 1 Foreground Collar.
            if (editing || !drawing || !snowVisible || backSnowDrawn || !viewOverlapsZone ||
                painter == null || !painter.HasSnowMaterial || (!SnowRuntime.Ready && !SnowRuntime.RenderReady) || SnowRuntime.Field == null) return;
            backSnowDrawn = true;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            Camera cam = GameMain.GameScreen.Cam;
            spriteBatch.End();
            SnowLiveTrace.RenderState("snow.back.before", spriteBatch.GraphicsDevice);
            try {
                painter.DrawSnow(SnowRuntime.Field, WeatherService.Current, WeatherMap.DrawTransform(cam.Transform),
                    WeatherService.UnitsPerMetre, PixelsPerMetre(cam), 0f);
                if (SnowLiveTrace.SampleFrame) SnowLiveTrace.Write("snow.back", $"DrawBackCall={backCalls} revision={SnowRuntime.Field.Revision}");
            }
            finally {
                SnowLiveTrace.RenderState("snow.back.after", spriteBatch.GraphicsDevice);
                ResumeFront(spriteBatch, cam);
                coverTicks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            }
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
            if (editing || predicate != null || !drawing || painter == null || covered || SnowRuntime.Field == null) return;
            covered = true;
            if (!snowVisible || !viewOverlapsZone) return;
            if (backSnowDrawn && immersedItems.Count != 0) predicate = frontOfSnow;
            bool snowRenderable = SnowRuntime.Ready || SnowRuntime.RenderReady;
            if (!snowRenderable || (!backSnowDrawn && !Particles.HasRotorParticles)) return;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            Camera cam = GameMain.GameScreen.Cam;
            spriteBatch.End();
            SnowLiveTrace.RenderState("snow.front.before", spriteBatch.GraphicsDevice);
            try {
                if (snowRenderable) {
                    Matrix transform = WeatherMap.DrawTransform(cam.Transform);
                    float pixelsPerMetre = PixelsPerMetre(cam);
                    painter.DrawSnow(SnowRuntime.Field, WeatherService.Current, transform,
                        WeatherService.UnitsPerMetre, pixelsPerMetre, 1f);
                    if (Diagnostics.GpuPipelineProbe.Stage1CaptureActive) {
                        Diagnostics.GpuPipelineProbe.NotifyPass1Drawn(painter, SnowRuntime.Field,
                            WeatherService.Current, transform, WeatherService.UnitsPerMetre, pixelsPerMetre);
                    }
                    if (backSnowDrawn && (Snow.SnowTuning.EnableContactParticles || SnowRuntime.Field.Flights.Count > 0)) {
                        painter.DrawContactEffects(SnowRuntime.Field, transform, pixelsPerMetre);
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
            if (!drawing || !covered || painter == null) return;
            Camera cam = GameMain.GameScreen.Cam;
            Matrix transform = WeatherMap.DrawTransform(cam.Transform);
            float pixelsPerMetre = PixelsPerMetre(cam);
            WeatherState state = WeatherService.Current;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            spriteBatch.End();
            SnowLiveTrace.RenderState("weather.front.before", spriteBatch.GraphicsDevice);
            long drawEnd = 0;
            try {
                if (immersed && snowVisible) painter.DrawFlakes(SnowRuntime.Field, particles, active, state, transform, WeatherService.UnitsPerMetre, pixelsPerMetre);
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
            if (drawing && covered && painter != null && immersed) {
                Camera cam = GameMain.GameScreen.Cam;
                Matrix transform = WeatherMap.DrawTransform(cam.Transform);
                SnowLiveTrace.RenderState("weather.atmosphere.before", batch.GraphicsDevice);
                if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnLitBeforeAtmosphere(GameMain.GameScreen);
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                painter.DrawAtmosphere(GameMain.GraphicsWidth, GameMain.GraphicsHeight,
                    new Rectangle(0, 0, GameMain.GraphicsWidth, GameMain.GraphicsHeight), WeatherService.Current,
                    WeatherService.Clock.Seconds, PixelsPerMetre(cam), transform, WeatherService.UnitsPerMetre);
                frameAtmosphereTicks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                AtmosphereMilliseconds = SmoothElapsed(AtmosphereMilliseconds, frameAtmosphereTicks);
                SnowLiveTrace.RenderState("weather.atmosphere.after", batch.GraphicsDevice);
                if (SnowLiveTrace.SampleFrame) SnowLiveTrace.Write("weather.atmosphere", $"extinction={WeatherService.Current.Extinction:F4} los={GameMain.LightManager.LosMode} losEnabled={GameMain.LightManager.LosEnabled}");
                if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnLitAfterAtmosphere(GameMain.GameScreen);
            }
            if (SnowDebugOverlay.AnyEnabled) SnowDebugOverlay.Draw(batch);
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
            bool drawSnow = snowVisible && backSnowDrawn && (SnowRuntime.Ready || SnowRuntime.RenderReady) && SnowRuntime.Field != null;
            Matrix transform = WeatherMap.DrawTransform(camera.Transform) * Matrix.CreateScale(source.Width / (float)GameMain.GraphicsWidth, source.Height / (float)GameMain.GraphicsHeight, 1);
            return painter.BloomSource(source, SnowRuntime.Field, particles, active, WeatherService.Current, WeatherService.Clock.Seconds, transform, WeatherService.UnitsPerMetre, PixelsPerMetre(camera) * source.Width / GameMain.GraphicsWidth, immersed, drawSnow);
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
        private static Exception FinalizeDraw(Exception __exception) { if (__exception != null) End(); return __exception; }
        internal static void Release() { End(); Vostok.Footsteps.Footfall.ClearDeferredAudio(); SnowDebugOverlay.Reset(); WeatherLight.Release(); WeatherLightHalos.Release(); ReleasePainter(); particles?.Dispose(); particles = null; airflow = null; field = null; skylineGrid = null; blood.Clear(); Particles.Clear(); WeatherAudio.Release(); }
    }
}
