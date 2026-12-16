using System;
using System.Collections.Generic;
using System.IO;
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

        internal static bool Prepared => prepared;
        internal static bool Composited => composited;
        internal static bool LastFramePrepared => lastFramePrepared;
        internal static bool LastFrameComposited => lastFrameComposited;
        internal static SkyLightEnvironment FrameLight => frameLight;
        internal static WeatherRect LastView => view;
        internal static SkyLightRenderer Renderer => renderer;

        internal static void Prepare(WeatherGrid field, in WeatherRect bounds) { prepared = WeatherService.Active; preparedThisFrame = false; composited = false; grid = field; view = bounds; }

        internal static bool IgnoreNativeGapGlow(Gap gap) => gap.IsRoomToRoom || preparedThisFrame && WeatherService.InZone(gap.WorldPosition);
        internal static void EndFrame() {
            if (prepared) { lastFramePrepared = preparedThisFrame; lastFrameComposited = composited; }
            prepared = false; preparedThisFrame = false; composited = false; grid = null;
        }
        internal static void Suspend() { lastFramePrepared = false; lastFrameComposited = false; EndFrame(); }
        internal static void Release() { Suspend(); renderer?.Dispose(); renderer = null; }

        internal static void BeforeLightMap(GraphicsDevice graphics, Camera cam) {
            composited = false;
            if (!prepared || grid == null || !GameMain.LightManager.LightingEnabled) return;
            Diagnostics.SnowLiveTrace.RenderState("light.prepare.before", graphics);
            renderer ??= new SkyLightRenderer(graphics, File.ReadAllBytes(Core.ModAssets.Resolve("Shaders/skylight_" + (OperatingSystem.IsWindows() ? "dx11" : "opengl") + ".mgfxo")));
            frameLight = WeatherLighting.Environment(WeatherService.Current, WeatherService.Sun, WeatherService.OutdoorLight)
                .WithIntensity(Core.VisualSettings.SkyLightIntensity);
#if SNOW_RD
            using var collectCost = Diagnostics.FrameCosts.LightCollect.Measure();
#endif
            renderer.Lights.BeginFrame(grid.LightGeometry, view);
            preparedThisFrame = true;
            Diagnostics.SnowLiveTrace.RenderState("light.prepare.after", graphics);
        }

        private static Matrix LightTransform(Camera cam, RenderTarget2D map) =>
            WeatherMap.DrawTransform(cam.Transform) * Matrix.CreateScale(
                map.Width / (float)GameMain.GraphicsWidth, map.Height / (float)GameMain.GraphicsHeight, 1f);

        internal static void AfterLightMap(LightManager __instance, GraphicsDevice graphics, SpriteBatch spriteBatch, Camera cam) {
            if (composited || !prepared || grid == null || __instance == null || !__instance.LightingEnabled) return;
            RenderTarget2D target = __instance.LightMap;
            if (target == null || target.IsDisposed) return;
            if (!preparedThisFrame || renderer == null) BeforeLightMap(graphics, cam);
            Matrix transform = LightTransform(cam, target);
            Diagnostics.SnowLiveTrace.RenderState("light.resolve.before", graphics);
            if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnBeforeSkyComposite(target);
            composited = renderer.CompositeWithLightMap(target, grid, view, transform, frameLight, WeatherService.UnitsPerMetre);
            if (Diagnostics.SnowLiveTrace.SampleFrame)
                Diagnostics.SnowLiveTrace.Write("RenderLightMap.sky", $"composited={composited} target={target.Width}x{target.Height} ambient={frameLight.Ambient.Luma:F4} sun={frameLight.Sunlight.Luma:F4} moon={frameLight.Moonlight.Luma:F4} zoneX={renderer.LastZoneClip.X:F3} zoneY={renderer.LastZoneClip.Y:F3} zoneZ={renderer.LastZoneClip.Z:F3} zoneW={renderer.LastZoneClip.W:F3}");
            if (Diagnostics.GpuPipelineProbe.Capturing) Diagnostics.GpuPipelineProbe.OnAfterSkyComposite(target, renderer.IlluminationTarget);
            Diagnostics.SnowLiveTrace.RenderState("light.resolve.after", graphics);
        }

        private static Color NativeAmbient(LightManager manager) =>
            prepared && preparedThisFrame ? Color.Black : manager.AmbientLight;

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
