using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#if CLIENT && SNOW_RD
using Vostok.Contracts;
#endif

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
        // A staged solve is valid for exactly one DrawMap scope and one
        // receiver transform. A resize/cut/rebase must not mix two frames.
        private static ulong frame, candidateFrame;
        private static Camera receiverCamera;
        private static Matrix receiverTransform;
        private static Vector2 receiverOrigin;
        private static int receiverWidth, receiverHeight;

        internal static bool Prepared => prepared;
        internal static bool Composited => published && renderer?.HasZoneLight == true;
        internal static bool LastFramePrepared => lastFramePrepared;
        internal static bool LastFrameComposited => lastFrameComposited;
        internal static SkyLightEnvironment FrameLight => frameLight;
        internal static WeatherRect LastView => view;
        internal static SkyLightRenderer Renderer => renderer;
        // Never patch the getter. LightManager retains ownership of its native
        // map through resizes, device resets, foreign hooks and subsequent frames.
        internal static RenderTarget2D SceneMap(RenderTarget2D native) {
            if (!published) return native;
            if (!ReferenceEquals(native, nativeMap) || !SameReceiver() || !Composited)
                throw new InvalidOperationException("Vostok backdrop was already written; receiver changed before scene lighting.");
            return renderer.ResolvedMap;
        }
        internal static BlendState MultiplyKeepAlpha => Composited ? renderer?.MultiplyKeepAlpha : null;
        internal static void RestoreSceneAlpha(RenderTarget2D mainScene, RenderTarget2D damageable) {
            if (!published || !Composited || renderer == null || !SameReceiver()) return;
            renderer.RestoreSceneAlpha(mainScene, damageable);
        }
        internal static void UnderlayBackdrop(WeatherPainter painter) {
            if (!published || !Composited || renderer == null || painter == null || !SameReceiver()) return;
            if (painter.Sky is not RenderTarget2D { IsDisposed: false, IsContentLost: false } sky) return;
            var area = painter.SkyRegion;
            if (!(area.Right > area.Left && area.Top > area.Bottom)) return;
            renderer.UnderlayBackdrop(sky, area);
        }
        private static bool WholeViewport(GraphicsDevice graphics) {
            var v = graphics.Viewport;
            return v.X == 0 && v.Y == 0 && v.Width == GameMain.GraphicsWidth && v.Height == GameMain.GraphicsHeight;
        }
        private static bool SameReceiver() =>
            prepared && candidateFrame == frame && receiverCamera != null &&
            ReferenceEquals(receiverCamera, GameMain.GameScreen?.Cam) &&
            receiverWidth == GameMain.GraphicsWidth && receiverHeight == GameMain.GraphicsHeight &&
            receiverCamera.Transform == receiverTransform && WeatherMap.DrawFrame == receiverOrigin &&
            ReferenceEquals(grid, WeatherService.Grid) &&
            nativeMap is { IsDisposed: false, IsContentLost: false };

        internal static void Prepare(WeatherGrid field, in WeatherRect bounds) {
            unchecked { frame++; }
            prepared = WeatherService.Active && field != null && field.Bounds.Overlaps(bounds);
            candidate = published = false;
            nativeMap = null; receiverCamera = null;
            grid = field; view = bounds;
        }
        internal static void EndFrame() {
            if (prepared) { lastFramePrepared = candidate; lastFrameComposited = published; }
            prepared = candidate = published = false; nativeMap = null; grid = null; receiverCamera = null;
        }
        internal static void Suspend() { EndFrame(); lastFramePrepared = lastFrameComposited = false; }
        internal static void Release() {
            Suspend();
            renderer?.Dispose(); renderer = null; failedDevice = null; retryAt = 0;
        }
        private static void Disable(GraphicsDevice graphics, Exception failure, bool writeAttempted = false) {
            candidate = published = false; nativeMap = null; receiverCamera = null;
            renderer?.Dispose(); renderer = null;
            if (!ReferenceEquals(failedDevice, graphics))
                Core.ModLog.Warning((writeAttempted ? "Vostok backdrop submit failed; aborting this frame: " :
                    "Vostok weather bundle unavailable; retaining the native frame: ") + failure);
            failedDevice = graphics; retryAt = Timing.TotalTime + 10;
        }

        private static readonly List<(Hull Hull, Color Ambient)> savedHullAmbients = new(64);
        private static bool savedNativeAmbient;
        private static Color previousNativeAmbient;

        // Suppress vanilla LightManager.AmbientLight and flat visibleHulls rectangles during RenderLightMap
        // on active Vostok weather rounds so original.rgb contains purely real lamps on black (zero 1px Hull seams!).
        // Restored unconditionally in AfterLightMapFinalizer so native LOS luminance & Hull state stay untouched.
        internal static void BeforeLightMap(LightManager __instance) {
            savedNativeAmbient = false;
            savedHullAmbients.Clear();
            if (!ReferenceEquals(__instance, GameMain.LightManager) || WeatherClient.NestedMap ||
                !__instance.LightingEnabled || !prepared || grid == null) return;
            previousNativeAmbient = __instance.AmbientLight;
            savedNativeAmbient = true;
            __instance.AmbientLight = Color.Black;
            var hulls = Hull.HullList;
            for (int i = 0; i < hulls.Count; i++) {
                Hull h = hulls[i];
                if (h.Removed || h.AmbientLight == Color.TransparentBlack) continue;
                savedHullAmbients.Add((h, h.AmbientLight));
                h.AmbientLight = Color.TransparentBlack;
            }
        }

        internal static Exception AfterLightMapFinalizer(LightManager __instance, Exception __exception) {
            if (savedNativeAmbient && ReferenceEquals(__instance, GameMain.LightManager)) {
                __instance.AmbientLight = previousNativeAmbient;
                savedNativeAmbient = false;
            }
            for (int i = 0; i < savedHullAmbients.Count; i++) {
                var (hull, ambient) = savedHullAmbients[i];
                if (!hull.Removed) hull.AmbientLight = ambient;
            }
            savedHullAmbients.Clear();
            return __exception;
        }

        // All offscreen work happens after native lamps/gaps/clear, while no RT is
        // bound. Only mod targets are written; native light is ALWAYS available.
        internal static void AfterLightMap(LightManager __instance, GraphicsDevice graphics, Camera cam) {
            if(!ReferenceEquals(__instance,GameMain.LightManager)) return;
            if (WeatherClient.NestedMap || !__instance.LightingEnabled) return;
#if CLIENT && SNOW_RD
            var sink = SceneInspection.Sink;
            bool inspect = sink?.Wants(InspectLayer.Light) == true;
#endif
            // Another render can overwrite the borrowed native Color texture,
            // not the already committed private resolve. Drop only the meter
            // reference: never revoke or redraw the committed scene.
            if (published) {
#if CLIENT && SNOW_RD
                if (inspect) sink.Target(InspectPass.NativeLight, null);
#endif
                return;
            }
            candidate = false; nativeMap = null; receiverCamera = null;
            var map = __instance.LightMap;
            if (graphics.RenderTargetCount != 0 || cam == null || !ReferenceEquals(cam, GameMain.GameScreen?.Cam) ||
                !WholeViewport(graphics) || map is not { IsDisposed: false, IsContentLost: false, Format: SurfaceFormat.Color } ||
                !ReferenceEquals(map.GraphicsDevice, graphics)) {
#if CLIENT && SNOW_RD
                if (inspect) sink.Target(InspectPass.NativeLight, null);
#endif
                return;
            }
#if CLIENT && SNOW_RD
            // The engine pass is real even on a native-only frame. Never
            // capture pixels or make an inspector-only copy in the producer.
            if (inspect) sink.Target(InspectPass.NativeLight, map);
#endif
            if (!prepared || grid == null || (ReferenceEquals(failedDevice, graphics) && Timing.TotalTime < retryAt)) return;
            try {
                if (renderer != null && !renderer.Usable(graphics)) {
                    renderer.Dispose(); renderer = null;
                }
                renderer ??= new SkyLightRenderer(graphics, WeatherClient.LoadEffect("skylight", OperatingSystem.IsWindows() ? "dx11" : "opengl"));
                WeatherConfig cfg = WeatherService.Config;
                frameLight = WeatherLighting.Environment(WeatherService.Current, WeatherService.Sun, WeatherService.OutdoorLight,
                    cfg?.SunContrast ?? 1.14f, cfg?.MoonlessShare ?? WeatherLighting.MoonlessShare)
                    .WithIntensity(Core.VisualSettings.SkyLightIntensity);
                candidateFrame = frame; receiverCamera = cam; receiverTransform = cam.Transform;
                receiverOrigin = WeatherMap.DrawFrame;
                receiverWidth = GameMain.GraphicsWidth; receiverHeight = GameMain.GraphicsHeight;
                Matrix lightTransform = Matrix.CreateTranslation(receiverOrigin.X, -receiverOrigin.Y, 0) *
                    receiverTransform * Matrix.CreateScale(map.Width / (float)receiverWidth, map.Height / (float)receiverHeight, 1f);
                renderer.Stage(map, grid, view, lightTransform, WeatherService.UnitsPerMetre,
                    frameLight, WeatherService.Current.Extinction * (cfg?.HazeStrength ?? .72f), WeatherService.Current.Cloud);
                if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnBeforeSkyComposite(map);
                if (!renderer.CompositeWithLightMap(map, frameLight, drawEmitters: true)) return;
                candidate = true; nativeMap = map;
                if (Diagnostics.GpuPipelineProbe.Capturing)
                    Diagnostics.GpuPipelineProbe.OnAfterSkyComposite(renderer.ResolvedMap, renderer.IlluminationTarget);
            } catch (Exception failure) when (failure is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) {
                Disable(graphics, failure);
            }
        }

        internal static bool Present(SpriteBatch batch, RenderTarget2D background, WeatherPainter painter) {
            var graphics = background.GraphicsDevice;
            if (!candidate || published || !SameReceiver() || !WholeViewport(graphics) ||
                background.Format != SurfaceFormat.Color || background.Width != receiverWidth || background.Height != receiverHeight ||
                !ReferenceEquals(GameMain.GameScreen?.renderTargetBackground, background) || !GameMain.LightManager.LightingEnabled ||
                !ReferenceEquals(GameMain.LightManager.LightMap, nativeMap) || !renderer.Usable(graphics) ||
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
                Disable(graphics, failure, writeAttempted);
                // A failed command on an already targeted native framebuffer cannot
                // be unwritten. Abort DrawMap (its finalizer cleans up); do not run
                // the remaining passes as if the half-submitted frame were native.
                if (writeAttempted) throw;
                return false;
            }
#if CLIENT && SNOW_RD
            var sink = SceneInspection.Sink;
            if (sink?.Wants(InspectLayer.Light) == true) {
                sink.Target(InspectPass.ResolvedLight, renderer.ResolvedMap);
                sink.Target(InspectPass.LocalPower, renderer.LocalTarget);
            }
            if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnEarlySky(GameMain.GameScreen, true);
#endif
            return true;
        }

        // Compatibility entry point registered by VanillaWorldHighlights for IEngine.
        // Its gap predicate, like the native one, remains wholly owned by that engine.
        internal static IEnumerable<CodeInstruction> FilterExternalGapGlow(IEnumerable<CodeInstruction> instructions) => instructions;
    }
}
