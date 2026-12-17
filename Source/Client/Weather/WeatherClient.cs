using System.Reflection;
using System.Collections.Generic;
using FarseerPhysics.Dynamics;
using System;
using System.IO;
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
            set { quality = Math.Clamp(value, .1f, 1); Prefs.Set("weather.quality", quality.ToString(System.Globalization.CultureInfo.InvariantCulture)); painter?.Dispose(); painter = null; }
        }
        internal static void Attach(Harmony harmony) {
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
            MethodInfo drawMap = AccessTools.Method(typeof(GameScreen), nameof(GameScreen.DrawMap));
            HarmonyMethod traceFrame = ModuleHost.Bind(typeof(SnowLiveTrace), nameof(SnowLiveTrace.BeginFrame));
            traceFrame.priority = Priority.First + 1;
            harmony.Patch(drawMap, prefix: traceFrame);
            harmony.Patch(drawMap, prefix: ModuleHost.Bind(typeof(WeatherClient), nameof(Begin)), postfix: ModuleHost.Bind(typeof(WeatherClient), nameof(End)), finalizer: ModuleHost.Bind(typeof(WeatherClient), nameof(FinalizeDraw)));
            harmony.Patch(AccessTools.Method(typeof(WaterRenderer), nameof(WaterRenderer.RenderAir)),
                postfix: ModuleHost.Bind(typeof(WeatherClient), nameof(RestoreCoverage)));
            HarmonyMethod beforeLight = ModuleHost.Bind(typeof(WeatherLight), nameof(WeatherLight.BeforeLightMap));
            beforeLight.priority = Priority.First;
            harmony.Patch(AccessTools.Method(typeof(LightManager), nameof(LightManager.RenderLightMap)),
                prefix: beforeLight,
                postfix: ModuleHost.Bind(typeof(WeatherLight), nameof(WeatherLight.AfterLightMap)),
                transpiler: ModuleHost.Bind(typeof(WeatherLight), nameof(WeatherLight.InsertComposite)));
            harmony.Patch(AccessTools.Method(typeof(Submarine), nameof(Submarine.DrawBack)),
                prefix: ModuleHost.Bind(typeof(WeatherClient), nameof(Background)));
            // Unique boundary before character submission, ahead of the cabin slice flush.
            HarmonyMethod behindActors = ModuleHost.Bind(typeof(WeatherClient), nameof(BackgroundAfter));
            behindActors.priority = Priority.First + 1;
            harmony.Patch(AccessTools.Method(typeof(Submarine), nameof(Submarine.DrawPaintedColors)),
                prefix: behindActors);
            harmony.Patch(AccessTools.Method(typeof(Submarine), nameof(Submarine.DrawFront)),
                prefix: ModuleHost.Bind(typeof(WeatherClient), nameof(Cover)),
                postfix: ModuleHost.Bind(typeof(WeatherClient), nameof(WeatherFront)));
            HarmonyMethod charSight = ModuleHost.Bind(typeof(WeatherClient), nameof(AllowCharacterDraw));
            harmony.Patch(AccessTools.Method(typeof(Character), nameof(Character.Draw), new[] { typeof(SpriteBatch), typeof(Camera) }), prefix: charSight);
            harmony.Patch(AccessTools.Method(typeof(Character), nameof(Character.DrawFront), new[] { typeof(SpriteBatch), typeof(Camera) }), prefix: charSight);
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
            particles = new WeatherParticles(WeatherService.Config.Particles, WeatherService.Director.Seed);
            airflow = new WeatherAirflow();
            field = new WeatherViewField();
            WeatherAudio.Start();
        }
        internal static void Step(float dt) {
            Vostok.Footsteps.Footfall.DrainDeferredAudio();
            WeatherAudio.Step(dt);
            Snow.SnowField snow = SnowRuntime.Field;
            Particles.Step(dt, WeatherService.Active ? WeatherService.Current : default, snow, airflow);
            snow?.Flights.Present(dt);
            if (snow != null) blood.Step(snow, WeatherService.Clock.Seconds);
            if (snow == null || particles == null || airflow == null || GameMain.GameScreen?.Cam == null) return;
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
            double seconds = WeatherService.Clock.Seconds;
            float elapsed = WeatherService.Clock.Frozen ? 0 : dt;
            if (overlapsZone) {
                snow.PrepareAirborne(state, seen, elapsed);
                Particles.EmitRoofEaveFlakes(SnowRuntime.Topology, snow, state, seen, elapsed);
                airflow.Place(WeatherService.Grid, new Vec2((seen.Left + seen.Right) * .5f, (seen.Bottom + seen.Top) * .5f), state.Wind);
                airflow.Step(state.Wind, elapsed);
            }
            float area = (seen.Right - seen.Left) * (seen.Top - seen.Bottom);
            float activity = Math.Clamp(MathF.Max(state.Snowfall, state.Drifting) * 3f + PolarSky.DiamondDust(state), 0f, 1f);
            // Scale strictly client-side cosmetic snowflakes by VisualSettings.CosmeticParticleScale (0 impact on physics/MP!)
            float flakeScale = quality * VisualSettings.CosmeticParticleScale;
            active = Math.Clamp((int)MathF.Ceiling(area * activity * flakeScale * 42f / 32f) * 32, 0, particles.Capacity);
            particles.Frame(state, seconds, elapsed, active, seen, snow, overlapsZone ? airflow : null);
            if (!overlapsZone) return;
            bool moved = MathF.Abs(seen.Left - lastFieldSeen.Left) > .5f || MathF.Abs(seen.Bottom - lastFieldSeen.Bottom) > .5f ||
                MathF.Abs(seen.Right - lastFieldSeen.Right) > .5f || MathF.Abs(seen.Top - lastFieldSeen.Top) > .5f;
            fieldTimer += dt;
            ulong surface = snow.SurfaceStamp(seen.Left, seen.Right);
            bool changed = surface != lastFieldSurface || snow.AirRevision != lastAirRevision ||
                WeatherService.Grid.AirRevision != lastExposureRevision;
            bool periodic = fieldTimer >= .033f && (MathF.Abs(state.Wind.X) > .25f || state.Snowfall > .01f || state.Drifting > .01f);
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
            sightEyeComputed = false;
            WeatherNetwork.BeginSnowDraw();
            Diagnostics.GpuPipelineProbe.OnDrawMapBegin();
            framePrepareTicks = frameFlakesTicks = frameAtmosphereTicks = coverTicks = 0;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try {
                SnowLiveTrace.RenderState("DrawMap.prepare.before", graphics);
                Prepare(graphics);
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
            WeatherLight.Prepare(WeatherService.Grid, seen);
            if (SnowRuntime.Field == null || field == null) return;
            if (viewOverlapsZone && (field.Width == 0 || view.Left < field.Bounds.Left || view.Right > field.Bounds.Right ||
                view.Top > field.Bounds.Top || view.Bottom < field.Bounds.Bottom)) {
                int maskWidth = Math.Max(64, (int)(WeatherService.Config.MaskWidth * quality));
                field.Prepare(SnowRuntime.Field, view, maskWidth, WeatherService.Current, airflow);
                lastFieldSeen = seen; lastFieldSurface = SnowRuntime.Field.SurfaceStamp(seen.Left, seen.Right);
                lastAirRevision = SnowRuntime.Field.AirRevision; lastExposureRevision = WeatherService.Grid.AirRevision;
            }
            if (painter == null) {
                int width = Math.Max(64, (int)(WeatherService.Config.MaskWidth * quality));
                string profile = OperatingSystem.IsWindows() ? "dx11" : "opengl";
                painter = new WeatherPainter(graphics, width, Math.Max(32, width * graphics.Viewport.Height / Math.Max(1, graphics.Viewport.Width)), File.ReadAllBytes(ModAssets.Resolve("Shaders/weather_" + profile + ".mgfxo")), File.ReadAllBytes(ModAssets.Resolve("Shaders/sky_" + profile + ".mgfxo")), File.ReadAllBytes(ModAssets.Resolve("Shaders/snow_" + profile + ".mgfxo")), WeatherService.Director.Seed, WeatherService.Config.Altitude, WeatherService.Config.Latitude, Math.Clamp(quality, .5f, 1));
                painter.Particles = Particles;
            }
            if (SnowRuntime.Field == null) return;
            WeatherState state = WeatherService.Current; double seconds = WeatherService.Clock.Seconds;
            SolarState sun = WeatherService.Sun;
            Vector2 listener = Cinematics.CinematicClient.BlocksInput ? camera.Position : Character.Controlled?.WorldPosition ?? camera.Position;
            Vec2 observer = WeatherMap.Local(listener);
            // Open Antarctic surface/airspace (including Mi-8 approach flights outside station bounds) always receives sky & weather
            immersed = zone.Contains(observer.X, observer.Y) || observer.Y >= zone.Bottom - 40f;
            Particles.RenderFraction = Math.Clamp((float)Timing.Alpha, 0f, 1f);
            float renderLead = Particles.RenderFraction * (float)Timing.Step;
            particles.Present(WeatherService.Clock.Frozen ? 0 : renderLead);
            painter.Prepare(field, zone, seen, view, observer, state, sun, seconds, WeatherService.Director.Day(seconds), WeatherService.Director.DayOfYear(seconds), WeatherService.OutdoorLight, skyline, hasMask: viewOverlapsZone, particleTime: particles.PresentationTime);
            SnowRuntime.Field?.Flights.SetRenderLead(renderLead);
            backCalls = 0; covered = false; backSnowDrawn = false; drawing = true;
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
        private const float BackdropMargin = .5f;
        private static WeatherRect Backdrop(in WeatherRect seen) {
            float growX = (seen.Right - seen.Left) * BackdropMargin, growY = (seen.Top - seen.Bottom) * BackdropMargin;
            return new WeatherRect(seen.Left - growX, seen.Bottom - growY, seen.Right + growX, seen.Top + growY);
        }
        private static void Background(SpriteBatch spriteBatch) {
            if (!drawing) return;
            backCalls++;
            if (backCalls != 2 || !immersed) return;
            if (WeatherLight.Composited) spriteBatch.GraphicsDevice.Clear(Color.Transparent);
            else painter.DrawSky(spriteBatch, WeatherService.UnitsPerMetre, WeatherMap.DrawFrame);
        }
        // WaterShader writes opaque alpha even for transparent air. Restore
        // coverage from the undistorted world before front structures are drawn.
        private static void RestoreCoverage(RenderTarget2D texture) {
            if (drawing && immersed && WeatherLight.Composited)
                WeatherLight.Renderer.RestoreCoverage(texture);
        }
        internal static void ApplyLightMap(Texture2D map) {
            if (drawing && immersed && WeatherLight.Composited)
                WeatherLight.Renderer.PreserveCoverage();
            GraphicsQuad.UseBasicEffect(map);
        }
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
                if (snowVisible) painter.DrawFlakes(SnowRuntime.Field, particles, active, state, transform, WeatherService.UnitsPerMetre, pixelsPerMetre);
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
        private static Vec2 sightEye;
        private static bool sightEyeComputed, sightEyeValid;

        private static bool EntitySight => drawing && immersed && WeatherLight.Composited &&
            WeatherService.Grid != null && GameMain.LightManager is { LosEnabled: true, LosMode: not LosMode.None } &&
            LightManager.ViewTarget != null && GameMain.LightManager.LosAlpha >= .05f;

        private static Vec2 LocalDraw(Vector2 world) {
            Vector2 delta = world - WeatherMap.DrawFrame;
            return new Vec2(delta.X, delta.Y) / WeatherService.UnitsPerMetre;
        }

        private static bool TryGetSightEye(out Vec2 eye) {
            if (!sightEyeComputed) {
                sightEyeComputed = true;
                sightEyeValid = false;
                WeatherGrid grid = WeatherService.Grid;
                Entity target = LightManager.ViewTarget;
                if (grid != null && target != null) {
                    Vec2 baseLocal = LocalDraw(target.DrawPosition);
                    Vec2 chosen = baseLocal;
                    if (target is Character viewer &&
                        viewer.AnimController?.GetLimb(LimbType.Head) is { IsSevered: false, Removed: false } head) {
                        Vec2 headLocal = LocalDraw(head.body.DrawPosition);
                        if (grid.LightGeometry.SegmentClear(baseLocal, headLocal, includeGates: true))
                            chosen = headLocal;
                    }
                    if (grid.Bounds.Contains(chosen.X, chosen.Y)) {
                        sightEye = chosen;
                        sightEyeValid = true;
                    }
                }
            }
            eye = sightEye;
            return sightEyeValid;
        }

        private static bool AllowCharacterDraw(Character __instance) {
            if (!EntitySight || __instance == null ||
                ReferenceEquals(__instance, LightManager.ViewTarget) ||
                ReferenceEquals(__instance, Character.Controlled))
                return true;
            if (!TryGetSightEye(out Vec2 eye)) return true;
            WeatherGeometry geo = WeatherService.Grid.LightGeometry;
            Vec2 center = LocalDraw(__instance.DrawPosition);
            if (geo.SegmentClear(eye, center, includeGates: true)) return true;
            if (geo.SegmentClear(eye, new Vec2(center.X - .35f, center.Y), includeGates: true)) return true;
            if (geo.SegmentClear(eye, new Vec2(center.X + .35f, center.Y), includeGates: true)) return true;
            Ragdoll anim = __instance.AnimController;
            if (anim != null) {
                Limb head = anim.GetLimb(LimbType.Head);
                if (head is { Removed: false, IsSevered: false } &&
                    geo.SegmentClear(eye, LocalDraw(head.body.DrawPosition), includeGates: true))
                    return true;
                Limb main = anim.MainLimb;
                if (main is { Removed: false } &&
                    geo.SegmentClear(eye, LocalDraw(main.body.DrawPosition), includeGates: true))
                    return true;
            }
            return false;
        }

        private static bool StationSight => drawing && covered && immersed && painter != null &&
            WeatherLight.Composited && GameMain.LightManager.LosEnabled &&
            GameMain.LightManager.LosMode != LosMode.None && LightManager.ViewTarget != null;

        internal static void DrawLitAtmosphere(SpriteBatch batch) {
            if (!StationSight) FinishAtmosphere(batch);
        }
        internal static void RenderSight(SpriteBatch batch) {
            if (!StationSight) { GraphicsQuad.Render(); return; }
            var lights = GameMain.LightManager;
            float injury = Math.Clamp((Character.Controlled?.CharacterHealth?.DamageOverlayTimer ?? 0) * .5f, 0, .5f);
            WeatherLight.Renderer.DrawSkyBehind(painter.Sky, painter.SkyRegion);
            WeatherLight.Renderer.DrawSight(GameMain.GameScreen.renderTargetBackground, lights.LosTexture, lights.LosAlpha, injury,
                lights.LosMode == LosMode.Opaque, lights.ObstructVisionAmount, WeatherService.Config?.IndoorDarkFloor ?? .002f);
            FinishAtmosphere(batch, skipSky: true);
        }
        private static void FinishAtmosphere(SpriteBatch batch, bool skipSky = false) {
            if (drawing && covered && painter != null && immersed) {
                Camera cam = GameMain.GameScreen.Cam;
                Matrix transform = WeatherMap.DrawTransform(cam.Transform);
                SnowLiveTrace.RenderState("weather.atmosphere.before", batch.GraphicsDevice);
                if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnLitBeforeAtmosphere(GameMain.GameScreen);
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!skipSky && WeatherLight.Composited) WeatherLight.Renderer.DrawSkyBehind(painter.Sky, painter.SkyRegion);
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
            if (painter == null || GameMain.GameScreen?.Cam == null) return source;
            Camera camera = GameMain.GameScreen.Cam;
            bool drawSnow = snowVisible && drawing && covered && backSnowDrawn && (SnowRuntime.Ready || SnowRuntime.RenderReady) && SnowRuntime.Field != null;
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
        private static Exception FinalizeDraw(Exception __exception) { End(); return __exception; }
        internal static void Release() { End(); Vostok.Footsteps.Footfall.ClearDeferredAudio(); SnowDebugOverlay.Reset(); WeatherLight.Release(); WeatherLightHalos.Release(); painter?.Dispose(); painter = null; particles?.Dispose(); particles = null; airflow = null; field = null; skylineGrid = null; blood.Clear(); Particles.Clear(); WeatherAudio.Release(); }
    }
}
