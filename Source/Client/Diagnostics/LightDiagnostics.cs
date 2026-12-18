using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;

namespace Vostok.Diagnostics {
    internal static class LightDiagnostics {
        internal static void Capture(string folder) {
            GraphicsDevice graphics = GameMain.Instance.GraphicsDevice;
            if (graphics.RenderTargetCount != 0) throw new InvalidOperationException("The completed frame is not on the backbuffer");
            int width = graphics.PresentationParameters.BackBufferWidth, height = graphics.PresentationParameters.BackBufferHeight;
            var pixels = new Color[checked(width * height)]; graphics.GetBackBufferData(pixels);
            using var texture = new Texture2D(graphics, width, height, false, SurfaceFormat.Color);
            texture.SetData(pixels);
            using FileStream stream = File.Create(Path.Combine(folder, "game-frame.png")); texture.SaveAsPng(stream, width, height);
        }
        internal static void Write(string folder) {
            LightManager manager = GameMain.LightManager;
            var registered = new HashSet<LightSource>(); var active = new HashSet<LightSource>();
            if (manager != null) {
                if (manager.lights != null) foreach (LightSource light in manager.lights) registered.Add(light);
                if (manager.activeLights != null) foreach (LightSource light in manager.activeLights) active.Add(light);
            }
            var rows = new List<object>();
            foreach (Item item in Item.ItemList) foreach (ItemComponent component in item.Components) if (component is LightComponent light) {
                LightSource source = light.Light;
                rows.Add(new { id = item.ID, prefab = item.Prefab.Identifier.ToString(), position = item.WorldPosition, hull = item.CurrentHull?.ID, condition = item.Condition, hidden = item.IsHidden, on = light.IsOn, activeComponent = light.IsActive, watts = light.PowerConsumption, voltage = light.Voltage, minimumVoltage = light.MinVoltage,
                    source = source == null ? null : new { enabled = source.Enabled, colour = source.Color, range = source.Range, brightness = source.CurrentBrightness, shadows = source.CastShadows, background = source.IsBackground, aboveLevel = Level.IsPositionAboveLevel(source.WorldPosition), position = source.Position, world = source.WorldPosition, parentSub = source.ParentSub?.ID, recalculate = source.NeedsRecalculation, registered = registered.Contains(source), selectedForDraw = active.Contains(source) } });
            }
            Camera camera = GameMain.GameScreen?.Cam;
            var graphics = GameMain.Instance.GraphicsDevice;
            Weather.SkyLightEnvironment skyEnv = Weather.WeatherLight.FrameLight;
            Weather.LightColor outdoor = Weather.WeatherService.OutdoorLight;
            var ov = Cinematics.CinematicOverlay.DebugState;
            object lightMapSample = null;
            if (manager?.LightMap is { IsDisposed: false, IsContentLost: false } lmRt && lmRt.Width >= 4 && lmRt.Height >= 4) {
                try {
                    var px = new Color[1];
                    lmRt.GetData(0, new Rectangle(lmRt.Width / 2, lmRt.Height / 2, 1, 1), px, 0, 1); Color cMid = px[0];
                    lmRt.GetData(0, new Rectangle(lmRt.Width / 2, lmRt.Height / 8, 1, 1), px, 0, 1); Color cTop = px[0];
                    lmRt.GetData(0, new Rectangle((lmRt.Width * 5) / 6, lmRt.Height / 2, 1, 1), px, 0, 1); Color cRight = px[0];
                    lightMapSample = new { center = new { cMid.R, cMid.G, cMid.B }, top = new { cTop.R, cTop.G, cTop.B }, right = new { cRight.R, cRight.G, cRight.B } };
                } catch (Exception ex) { ModLog.RateLimited("lightdiag.readback", $"LightMap readback skipped: {ex.GetType().Name}"); }
            }
            File.WriteAllText(Path.Combine(folder, "lights.json"), JsonSerializer.Serialize(new {
                enabled = manager?.LightingEnabled,
                visibleLimit = GameSettings.CurrentConfig.Graphics.VisibleLightLimit,
                lightmapScale = GameSettings.CurrentConfig.Graphics.LightMapScale,
                los = manager == null ? null : new { enabled = manager.LosEnabled, mode = manager.LosMode.ToString(), alpha = manager.LosAlpha, obstructVision = manager.ObstructVisionAmount, viewTarget = LightManager.ViewTarget?.ToString(), ambient = manager.AmbientLight },
                cinematic = new { blocksInput = Cinematics.CinematicClient.BlocksInput, overlayActive = Cinematics.CinematicOverlay.Active, fade = ov.Fade, bars = ov.Bars, intro = ov.Intro, syncVeil = ov.SyncVeil, ownsFade = ov.OwnsFade, screenFadeToBlack = GameMain.GameScreen?.fadeToBlackState ?? 0f, hudDisabled = GUI.DisableHUD },
                weather = new { active = Weather.WeatherService.Active, synchronized = Weather.WeatherService.Synchronized, lightPrepared = Weather.WeatherLight.LastFramePrepared, lightComposited = Weather.WeatherLight.LastFrameComposited, outdoor = new { outdoor.R, outdoor.G, outdoor.B }, skyAmbient = new { skyEnv.Ambient.R, skyEnv.Ambient.G, skyEnv.Ambient.B }, skySun = new { skyEnv.Sunlight.R, skyEnv.Sunlight.G, skyEnv.Sunlight.B }, view = Weather.WeatherLight.LastView, gridBounds = Weather.WeatherService.Grid?.Bounds },
                registered = registered.Count, selected = active.Count, camera = camera == null ? null : new { camera.Position, camera.WorldView, camera.Zoom, camera.Rotation, camera.Transform }, viewport = graphics?.Viewport, lightMap = manager?.LightMap == null ? null : new { manager.LightMap.Width, manager.LightMap.Height, manager.LightMap.IsContentLost, sample = lightMapSample }, metrics = graphics?.Metrics, rows, limits = "Snapshot at command time; selected list describes the most recently completed lightmap; IsActive=false may be a valid sleeping static lamp"
            }, new JsonSerializerOptions { IncludeFields = true, WriteIndented = true }));
        }
    }
}
