using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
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
        private static bool prepared, preparedThisFrame, composited, lastFramePrepared, lastFrameComposited;
        private static SkyLightEnvironment frameLight;
        private static Color nativeAmbient;
        private static GraphicsDevice failedDevice;
        private static double retryAt;
        private static bool staged;

        internal static bool Prepared => prepared;
        internal static bool Composited => composited && renderer?.HasZoneLight == true;
        internal static bool LastFramePrepared => lastFramePrepared;
        internal static bool LastFrameComposited => lastFrameComposited;
        internal static SkyLightEnvironment FrameLight => frameLight;
        internal static WeatherRect LastView => view;
        internal static SkyLightRenderer Renderer => renderer;

        internal static void Prepare(WeatherGrid field, in WeatherRect bounds) {
            prepared = WeatherService.Active && field != null && field.Bounds.Overlaps(bounds);
            staged = preparedThisFrame = composited = false;
            grid = field; view = bounds;
        }

        internal static bool IgnoreNativeGapGlow(Gap gap) {
            if (gap.IsRoomToRoom) return true;
            if (!preparedThisFrame) return false;
            var p = WeatherMap.Local(gap.WorldPosition);
            float reach = 1.5f * Math.Max(gap.Rect.Width, gap.Rect.Height) / WeatherService.UnitsPerMetre;
            return renderer.Lights.CanReplace(p.X, p.Y, reach);
        }
        internal static void EndFrame() {
            if (prepared) { lastFramePrepared = preparedThisFrame; lastFrameComposited = composited; }
            prepared = staged = preparedThisFrame = composited = false; grid = null;
        }
        internal static void Suspend() { lastFramePrepared = false; lastFrameComposited = false; EndFrame(); }
        internal static void Release() {
            Suspend();
            renderer?.Dispose();
            renderer = null;
            failedDevice = null;
            retryAt = 0;
        }

        private static void Disable(GraphicsDevice graphics, Exception failure) {
            staged = preparedThisFrame = composited = false;
            renderer?.Dispose();
            renderer = null;
            // Do not hit disk, rebuild targets or log once per frame on
            // unsupported hardware. A new device can retry immediately.
            if (!ReferenceEquals(failedDevice, graphics))
                Core.ModLog.Error("Vostok lighting disabled; native lighting retained on unprepared frames: " + failure);
            failedDevice = graphics;
            retryAt = Timing.TotalTime + 10;
        }

        internal static void BeforeLightMap(GraphicsDevice graphics, Camera cam) {
            staged = preparedThisFrame = composited = false;
            if (!prepared || grid == null || !GameMain.LightManager.LightingEnabled || graphics.RenderTargetCount != 0 ||
                (ReferenceEquals(failedDevice, graphics) && Timing.TotalTime < retryAt)) return;
            var map = GameMain.LightManager.LightMap;
            if (map is not { IsDisposed: false, IsContentLost: false } || !ReferenceEquals(map.GraphicsDevice, graphics)) return;
            Diagnostics.SnowLiveTrace.RenderState("light.prepare.before", graphics);
            try {
                if (renderer != null && !renderer.Usable(graphics)) {
                    renderer.Dispose();
                    renderer = null;
                }
                renderer ??= new SkyLightRenderer(graphics, WeatherClient.LoadEffect("skylight", OperatingSystem.IsWindows() ? "dx11" : "opengl"));
                WeatherConfig cfg = WeatherService.Config;
                frameLight = WeatherLighting.Environment(WeatherService.Current, WeatherService.Sun, WeatherService.OutdoorLight,
                    cfg?.SunContrast ?? 1.14f, cfg?.MoonlessShare ?? WeatherLighting.MoonlessShare)
                    .WithIntensity(Core.VisualSettings.SkyLightIntensity);
                renderer.Stage(map, grid, view, LightTransform(cam, map), WeatherService.UnitsPerMetre,
                    frameLight, WeatherService.Current.Extinction * (cfg?.HazeStrength ?? .72f));
                staged = true;
            } catch (Exception failure) when (failure is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) {
                Disable(graphics, failure);
                return;
            }
            Diagnostics.SnowLiveTrace.RenderState("light.prepare.after", graphics);
        }

        private static Matrix LightTransform(Camera cam, RenderTarget2D map) =>
            WeatherMap.DrawTransform(cam.Transform) * Matrix.CreateScale(
                map.Width / (float)GameMain.GraphicsWidth, map.Height / (float)GameMain.GraphicsHeight, 1f);

        internal static void AfterLightMap(LightManager __instance, GraphicsDevice graphics, SpriteBatch spriteBatch, Camera cam) {
            if (composited || !preparedThisFrame || !prepared || grid == null || __instance == null || !__instance.LightingEnabled) return;
            RenderTarget2D target = __instance.LightMap;
            if (!renderer.Staged(target) || graphics.RenderTargetCount != 0) return;
            Diagnostics.SnowLiveTrace.RenderState("light.resolve.before", graphics);
            if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnBeforeSkyComposite(target);
            try {
                composited = renderer.CompositeWithLightMap(target, frameLight, nativeAmbient);
                if (composited) failedDevice = null;
            } catch (Exception failure) when (failure is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) {
                // A device fault during commit cannot be repaired by invoking
                // RenderLightMap again: doing so reruns foreign Harmony hooks
                // and mutates the game's light scheduler. Fail closed instead.
                Disable(graphics, failure);
                return;
            }
            if (Diagnostics.SnowLiveTrace.SampleFrame)
                Diagnostics.SnowLiveTrace.Write("RenderLightMap.sky", $"composited={composited} target={target.Width}x{target.Height} ambient={frameLight.Ambient.Luma:F4} sun={frameLight.Sunlight.Luma:F4} moon={frameLight.Moonlight.Luma:F4} zoneX={renderer.LastZoneClip.X:F3} zoneY={renderer.LastZoneClip.Y:F3} zoneZ={renderer.LastZoneClip.Z:F3} zoneW={renderer.LastZoneClip.W:F3}");
            if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnAfterSkyComposite(target, renderer.IlluminationTarget);
            Diagnostics.SnowLiveTrace.RenderState("light.resolve.after", graphics);
        }

        private static Color NativeAmbient(LightManager manager) {
            // LightManager recreates targets inside RenderLightMap. This
            // precise Clear call happens after resize, before foreground draws.
            nativeAmbient = manager.AmbientLight;
            preparedThisFrame = prepared && staged && ReferenceEquals(manager, GameMain.LightManager) &&
                renderer.Staged(manager.LightMap);
            // Keep the original clear even in a fully covered view: a camera
            // crossing the edge must not change native lamp saturation.
            return nativeAmbient;
        }

        private static void CollectVolume(LightSource light, SpriteBatch batch, BasicEffect effect,
            Matrix transform, bool allowRecalculation, ref int recalculations) {
            if (prepared && preparedThisFrame && !light.IsBackground) {
#if SNOW_RD
                using var collectCost = Diagnostics.FrameCosts.LightCollect.Measure();
#endif
                if (renderer.Lights.Collect(light)) return;
            }
            // Out-of-range and overflow lights are still native lights.
            light.DrawLightVolume(batch, effect, transform, allowRecalculation, ref recalculations);
        }

        internal static IEnumerable<CodeInstruction> FilterExternalGapGlow(IEnumerable<CodeInstruction> instructions) =>
            ReplaceGapGlow(instructions, requireMatch: false);

        internal static IEnumerable<CodeInstruction> InsertComposite(IEnumerable<CodeInstruction> instructions) =>
            ReplaceGapGlow(instructions, requireMatch: true);

        private static IEnumerable<CodeInstruction> ReplaceGapGlow(IEnumerable<CodeInstruction> instructions, bool requireMatch) {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo roomGap = AccessTools.PropertyGetter(typeof(Gap), nameof(Gap.IsRoomToRoom)) ??
                throw new InvalidOperationException("WeatherLight: Gap.IsRoomToRoom getter not found");
            MethodInfo filter = AccessTools.Method(typeof(WeatherLight), nameof(IgnoreNativeGapGlow)) ??
                throw new InvalidOperationException("WeatherLight: IgnoreNativeGapGlow method not found");
            MethodInfo volume = AccessTools.Method(typeof(LightSource), nameof(LightSource.DrawLightVolume));
            MethodInfo collect = AccessTools.Method(typeof(WeatherLight), nameof(CollectVolume));
            FieldInfo ambient = AccessTools.Field(typeof(LightManager), nameof(LightManager.AmbientLight));
            MethodInfo clear = AccessTools.Method(typeof(WeatherLight), nameof(NativeAmbient));
            MethodInfo clearMap = AccessTools.Method(typeof(GraphicsDevice), nameof(GraphicsDevice.Clear), new[] { typeof(Color) }) ??
                throw new MissingMethodException(nameof(GraphicsDevice), nameof(GraphicsDevice.Clear));
            int replaced = 0, volumes = 0, clears = 0;
            for (int i = 0; i < code.Count; i++) {
                if (requireMatch && code[i].Calls(volume)) {
                    code[i].opcode = OpCodes.Call;
                    code[i].operand = collect;
                    volumes++;
                }
                // Replace ONLY graphics.Clear(AmbientLight). Other reads in this
                // very method regulate the player halo and external gap colour.
                // Hull.AmbientLight, native sprites and gameplay are untouched.
                if (requireMatch && i + 1 < code.Count && code[i].opcode == OpCodes.Ldfld &&
                    Equals(code[i].operand, ambient) && code[i + 1].Calls(clearMap)) {
                    clears++;
                    code[i].opcode = OpCodes.Call;
                    code[i].operand = clear;
                }
                if (code[i].Calls(roomGap)) {
                    code[i].opcode = OpCodes.Call;
                    code[i].operand = filter;
                    replaced++;
                }
            }
            if (requireMatch && (replaced != 1 || volumes != 2 || clears != 1)) {
                throw new InvalidOperationException($"WeatherLight: unexpected LightManager.RenderLightMap layout (gaps={replaced}, volumes={volumes}, clears={clears})");
            }
            return code;
        }
    }
}
