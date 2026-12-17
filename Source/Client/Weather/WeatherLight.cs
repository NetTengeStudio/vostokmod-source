using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Weather {
    internal static class WeatherLight {
        private static WeatherGrid grid;
        private static WeatherRect view;
        private static SkyLightRenderer renderer;
        private static RenderTarget2D nativeMap;
        private static bool prepared, candidate, published, lastFramePrepared, lastFrameComposited;
        private static SkyLightEnvironment frameLight;
        private static GraphicsDevice failedDevice;
        private static double retryAt;

        internal static bool Prepared => prepared;
        internal static bool Composited => published && renderer?.HasZoneLight == true;
        internal static bool LastFramePrepared => lastFramePrepared;
        internal static bool LastFrameComposited => lastFrameComposited;
        internal static SkyLightEnvironment FrameLight => frameLight;
        internal static WeatherRect LastView => view;
        internal static SkyLightRenderer Renderer => renderer;
        // Never patch the getter. LightManager retains ownership of its native
        // map through resizes, device resets, foreign hooks and subsequent frames.
        internal static RenderTarget2D SceneMap(RenderTarget2D native) =>
            Composited && ReferenceEquals(nativeMap, native) ? renderer.ResolvedMap : native;

        internal static void Prepare(WeatherGrid field, in WeatherRect bounds) {
            prepared = WeatherService.Active && field != null && field.Bounds.Overlaps(bounds);
            candidate = published = false;
            nativeMap = null;
            grid = field; view = bounds;
        }
        internal static void EndFrame() {
            if (prepared) { lastFramePrepared = candidate; lastFrameComposited = published; }
            prepared = candidate = published = false; nativeMap = null; grid = null;
        }
        internal static void Suspend() { EndFrame(); lastFramePrepared = lastFrameComposited = false; }
        internal static void Release() {
            Suspend();
            renderer?.Dispose(); renderer = null; failedDevice = null; retryAt = 0;
        }
        private static void Disable(GraphicsDevice graphics, Exception failure) {
            candidate = published = false; nativeMap = null;
            renderer?.Dispose(); renderer = null;
            if (!ReferenceEquals(failedDevice, graphics))
                Core.ModLog.Warning("Vostok weather bundle unavailable; retaining the native frame: " + failure);
            failedDevice = graphics; retryAt = Timing.TotalTime + 10;
        }

        // All offscreen work happens after native lamps/gaps/clear, while no RT is
        // bound. Only mod targets are written; native light is ALWAYS available.
        internal static void AfterLightMap(LightManager __instance, GraphicsDevice graphics, Camera cam) {
            if (published) return; // A nested foreign light pass cannot revoke a committed frame.
            candidate = false; nativeMap = null;
            if (!prepared || grid == null || !ReferenceEquals(__instance, GameMain.LightManager) ||
                !__instance.LightingEnabled || graphics.RenderTargetCount != 0 ||
                (ReferenceEquals(failedDevice, graphics) && Timing.TotalTime < retryAt)) return;
            var map = __instance.LightMap;
            if (map is not { IsDisposed: false, IsContentLost: false } || !ReferenceEquals(map.GraphicsDevice, graphics)) return;
            try {
                if (renderer != null && !renderer.Usable(graphics)) {
                    renderer.Dispose(); renderer = null;
                }
                renderer ??= new SkyLightRenderer(graphics, WeatherClient.LoadEffect("skylight", OperatingSystem.IsWindows() ? "dx11" : "opengl"));
                WeatherConfig cfg = WeatherService.Config;
                frameLight = WeatherLighting.Environment(WeatherService.Current, WeatherService.Sun, WeatherService.OutdoorLight,
                    cfg?.SunContrast ?? 1.14f, cfg?.MoonlessShare ?? WeatherLighting.MoonlessShare)
                    .WithIntensity(Core.VisualSettings.SkyLightIntensity);
                Matrix lightTransform = WeatherMap.DrawTransform(cam.Transform) * Matrix.CreateScale(
                    map.Width / (float)GameMain.GraphicsWidth, map.Height / (float)GameMain.GraphicsHeight, 1f);
                renderer.Stage(map, grid, view, lightTransform, WeatherService.UnitsPerMetre,
                    frameLight, WeatherService.Current.Extinction * (cfg?.HazeStrength ?? .72f));
                if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnBeforeSkyComposite(map);
                if (!renderer.CompositeWithLightMap(map, frameLight)) return;
                candidate = true; nativeMap = map;
                if (Diagnostics.GpuPipelineProbe.Capturing)
                    Diagnostics.GpuPipelineProbe.OnAfterSkyComposite(renderer.ResolvedMap, renderer.IlluminationTarget);
            } catch (Exception failure) when (failure is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) {
                Disable(graphics, failure);
            }
        }

        internal static bool Present(RenderTarget2D background, WeatherPainter painter) {
            var graphics = background.GraphicsDevice;
            if (!candidate || published || !GameMain.LightManager.LightingEnabled ||
                !ReferenceEquals(GameMain.LightManager.LightMap, nativeMap) ||
                nativeMap is not { IsDisposed: false, IsContentLost: false } || !renderer.Usable(graphics) ||
                !renderer.HasZoneLight || painter.Sky is not RenderTarget2D { IsDisposed: false, IsContentLost: false } sky ||
                !ReferenceEquals(sky.GraphicsDevice, graphics) || ReferenceEquals(sky, background)) return false;
            var area = painter.SkyRegion;
            if (!(area.Right > area.Left && area.Top > area.Bottom)) return false;
            bool writeAttempted = false;
            try {
#if SNOW_RD
                if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnEarlySky(GameMain.GameScreen, false);
#endif
                renderer.PresentBackdrop(sky, area, ref writeAttempted);
                published = true; failedDevice = null;
            } catch (Exception failure) when (failure is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) {
                Disable(graphics, failure);
                // A failed command on an already targeted native framebuffer cannot
                // be unwritten. Abort DrawMap (its finalizer cleans up); do not run
                // the remaining passes as if the half-submitted frame were native.
                if (writeAttempted) throw;
                return false;
            }
#if SNOW_RD
            if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnEarlySky(GameMain.GameScreen, true);
#endif
            return true;
        }

        // Compatibility entry point registered by VanillaWorldHighlights for IEngine.
        // Its gap predicate, like the native one, remains wholly owned by that engine.
        internal static IEnumerable<CodeInstruction> FilterExternalGapGlow(IEnumerable<CodeInstruction> instructions) => instructions;
    }
}
