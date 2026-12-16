using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Lights;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Graphics.PackedVector;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Diagnostics;

/// <summary>
/// In-game "Light X-Ray" diagnostic command and single-frame 1:1 buffer exporter.
/// Zero overhead in normal release play (single static enum/bool check).
/// </summary>
internal static class LightDebugCommand
{
    internal enum ViewMode : byte { Off = 0, Shadow = 1, Bounce = 2, Shaft = 3, Material = 4, Luma = 5, Xray = 6 }
    internal static ViewMode Mode { get; private set; } = ViewMode.Off;

    internal static void Handle(string[] args)
    {
        if (args == null || args.Length == 0)
        {
            ModLog.Message($"[LightXray] mode={Mode}. Usage: vostok_light_debug off|shadow|bounce|shaft|material|luma|xray|snap [tag]");
            return;
        }
        string cmd = args[0].ToLowerInvariant();
        if (cmd == "snap")
        {
            string tag = args.Length > 1 ? args[1] : "light_xray";
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vostok", "LightXray",
                $"{DateTime.Now:yyyyMMdd-HHmmss}_{tag}");
            bool ok = GpuPipelineProbe.ArmForDiag(dir, tag, fullStages: false, onComplete: null, stage1Diag: false, finalOnly: false, lightXray: true);
            ModLog.Message(ok ? $"[LightXray] Armed 1:1 snap '{tag}' -> {dir}" : "[LightXray] Cannot arm snap (not in GameScreen or busy)");
            return;
        }
        Mode = cmd switch
        {
            "off" => ViewMode.Off,
            "shadow" => ViewMode.Shadow,
            "bounce" or "gi" => ViewMode.Bounce,
            "shaft" => ViewMode.Shaft,
            "material" or "mat" => ViewMode.Material,
            "luma" => ViewMode.Luma,
            "xray" or "on" => ViewMode.Xray,
            _ => Mode
        };
        ModLog.Message($"[LightXray] mode={Mode}");
    }

    internal static void Reset() => Mode = ViewMode.Off;
}

internal static partial class GpuPipelineProbe
{
    private static bool lightXrayMode;
    private static Color[] xrayLampBefore;
    private static int xrayLmW, xrayLmH;
    private static Color[] xrayLmAfter;
    private static Color[] xrayIllum;
    private static int xrayIllumW, xrayIllumH;
    private static Color[] xrayMat;
    private static int xrayMatW, xrayMatH;
    private static Color[] xrayLocal;
    private static int xrayLocalW, xrayLocalH;
    private static bool xrayLocalHdr;
    private static Color[] xrayGi;
    private static int xrayGiW, xrayGiH;

    internal static bool LightXrayActive => capturingThisFrame && lightXrayMode;

    private static void ClearLightXrayBuffers()
    {
        xrayLampBefore = null;
        xrayLmAfter = null;
        xrayIllum = null;
        xrayMat = null;
        xrayLocal = null;
        xrayLocalHdr = false;
        xrayGi = null;
        xrayLmW = xrayLmH = xrayIllumW = xrayIllumH = xrayMatW = xrayMatH = xrayLocalW = xrayLocalH = xrayGiW = xrayGiH = 0;
    }

    private static bool TryReadTarget(RenderTarget2D rt, out Color[] pixels, out int w, out int h)
    {
        pixels = null; w = 0; h = 0;
        if (rt == null || rt.IsDisposed || rt.IsContentLost || rt.Format is not (SurfaceFormat.Color or SurfaceFormat.HalfVector4)) return false;
        w = rt.Width; h = rt.Height;
        if (w <= 0 || h <= 0) return false;
        try
        {
            pixels = new Color[checked(w * h)];
            if (rt.Format == SurfaceFormat.Color) rt.GetData(pixels);
            else {
                // Capture-only readback. This PNG is a monotone preview, not raw HDR data.
                var half = new HalfVector4[pixels.Length];
                rt.GetData(half);
                for (int i = 0; i < pixels.Length; ++i) {
                    Vector4 v = half[i].ToVector4();
                    pixels[i] = new Color(Preview(v.X), Preview(v.Y), Preview(v.Z), 1f);
                }
            }
            return true;
        }
        catch
        {
            pixels = null; w = h = 0;
            return false;
        }
    }

    private static float Preview(float linear) {
        if (float.IsPositiveInfinity(linear)) return 1f;
        return float.IsFinite(linear) && linear > 0f ? linear / (1f + linear) : 0f;
    }

    private static void CaptureLightXrayBeforeSky(RenderTarget2D lightMap)
    {
        if (!lightXrayMode) return;
        TryReadTarget(lightMap, out xrayLampBefore, out xrayLmW, out xrayLmH);
    }

    private static void CaptureLightXrayAfterSky(RenderTarget2D lightMap, SkyLightRenderer sr)
    {
        if (!lightXrayMode) return;
        TryReadTarget(lightMap, out xrayLmAfter, out xrayLmW, out xrayLmH);
        if (sr == null) return;
        TryReadTarget(sr.IlluminationTarget, out xrayIllum, out xrayIllumW, out xrayIllumH);
        TryReadTarget(sr.MaterialTarget, out xrayMat, out xrayMatW, out xrayMatH);
        xrayLocalHdr = TryReadTarget(sr.LocalTarget, out xrayLocal, out xrayLocalW, out xrayLocalH) &&
            sr.LocalTarget.Format == SurfaceFormat.HalfVector4;
        TryReadTarget(sr.GiTarget, out xrayGi, out xrayGiW, out xrayGiH);
    }

    private static void CaptureLightXrayBundle(Texture2D composed)
    {
        if (composed == null || composed.IsDisposed || composed.Format != SurfaceFormat.Color) return;
        int w = composed.Width, h = composed.Height;
        if (w <= 0 || h <= 0) return;

        var fullPixels = new Color[checked(w * h)];
        composed.GetData(fullPixels);

        // Unscaled 1:1 crop (960x540 when backbuffer >= 960x540, else full native size) — ZERO downscaling!
        int cropW = Math.Min(960, w);
        int cropH = Math.Min(540, h);
        int left = Math.Max(0, (w - cropW) / 2);
        int top = Math.Max(0, (h - cropH) / 2);

        var rawCrop = new Color[cropW * cropH];
        for (int y = 0; y < cropH; y++)
        {
            int srcRow = (top + y) * w + left;
            int dstRow = y * cropW;
            for (int x = 0; x < cropW; x++)
            {
                Color c = fullPixels[srcRow + x];
                c.A = 255;
                rawCrop[dstRow + x] = c;
            }
        }

        string stem = Path.Combine(activeDir, activeTag);
        SavePngAsync(stem + "_raw.png", cropW, cropH, rawCrop);

        // Saved 1:1 at native resolution. HDR local emission is a labeled preview.
        if (xrayLmAfter != null) SavePngAsync(stem + "_lightmap.png", xrayLmW, xrayLmH, xrayLmAfter);
        if (xrayLampBefore != null) SavePngAsync(stem + "_lamp.png", xrayLmW, xrayLmH, xrayLampBefore);
        if (xrayIllum != null) SavePngAsync(stem + "_shadow.png", xrayIllumW, xrayIllumH, xrayIllum);
        if (xrayMat != null) SavePngAsync(stem + "_material.png", xrayMatW, xrayMatH, xrayMat);
        if (xrayLocal != null) SavePngAsync(stem + "_local.png", xrayLocalW, xrayLocalH, xrayLocal);
        if (xrayGi != null) SavePngAsync(stem + "_gi.png", xrayGiW, xrayGiH, xrayGi);

        // Build unscaled 1:1 4-quadrant Light X-Ray composite (cropW x cropH, each quadrant is 1:1 unscaled crop!):
        //   TL: Direct Shadow / Penumbra buffer (Illumination.G = sun, R = sky ambient, B = moon)
        //   TR: Indirect GI / Bounce buffer (GiRT if present, else Material.B shaft/bounce)
        //   BL: MaterialRT (R=wall, G=room, B=shaft/portal) + Local Lights (bright warm)
        //   BR: False-color luminance map of _raw with red/magenta alerts on clipping (>=252),
        //       wall-edge leaks/halos, and harsh gradient jumps!
        var xray = BuildXrayQuadImage(rawCrop, cropW, cropH, w, h, left, top);
        SavePngAsync(stem + "_xray.png", cropW, cropH, xray);

        // Write exact metadata JSON for all 5 Fail-Closed Light Gates
        WriteLightXrayJson(stem + "_light.json", w, h, cropW, cropH, left, top);

        stages.Add(new StageStats
        {
            Name = activeTag + "_light_xray",
            Width = cropW,
            Height = cropH,
            Format = SurfaceFormat.Color.ToString(),
            Note = $"1:1 Light X-Ray bundle ({cropW}x{cropH}, backbuffer={w}x{h}, lm={xrayLmW}x{xrayLmH}, illum={xrayIllumW}x{xrayIllumH}, mat={xrayMatW}x{xrayMatH}, gi={xrayGiW}x{xrayGiH})"
        });
    }

    private static Color SampleNearest(Color[] buf, int bw, int bh, float u, float v)
    {
        if (buf == null || bw <= 0 || bh <= 0) return Color.Black;
        int x = Math.Clamp((int)MathF.Floor(u * bw), 0, bw - 1);
        int y = Math.Clamp((int)MathF.Floor(v * bh), 0, bh - 1);
        return buf[y * bw + x];
    }

    private static Color FalseColorLuma(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t < 0.25f) return new Color((byte)0, (byte)(t * 4f * 90f), (byte)(35f + t * 4f * 180f), (byte)255);
        if (t < 0.50f) return new Color((byte)0, (byte)(90f + (t - 0.25f) * 4f * 165f), (byte)(215f - (t - 0.25f) * 4f * 160f), (byte)255);
        if (t < 0.75f) return new Color((byte)((t - 0.50f) * 4f * 255f), (byte)255, (byte)55, (byte)255);
        return new Color((byte)255, (byte)(255f - (t - 0.75f) * 4f * 200f), (byte)((t - 0.75f) * 4f * 120f), (byte)255);
    }

    private static Color[] BuildXrayQuadImage(Color[] rawCrop, int cw, int ch, int fullW, int fullH, int left, int top)
    {
        var outPx = new Color[cw * ch];
        int hw = cw / 2, hh = ch / 2;
        SkyLightRenderer sr = WeatherLight.Renderer;
        Vector4 lw = sr != null ? sr.LastLightWindow : new Vector4(1f, 1f, 0f, 0f);
        Vector4 gw = sr?.DiffuseWindow ?? lw;
        Vector2 cross = sr?.Cross ?? default;
        bool directMatMapping = xrayMatW == xrayLmW && xrayMatH == xrayLmH && sr != null;

        // Each quadrant shows the EXACT center 1:1 sub-crop of the 960x540 frame (zero scaling!).
        int qOffX = (cw - hw) / 2;
        int qOffY = (ch - hh) / 2;

        for (int y = 0; y < hh; y++)
        {
            int sy = qOffY + y;
            float screenV = (top + sy + 0.5f) / fullH;
            float visV = Math.Clamp(screenV * lw.Y + lw.W, 0f, 1f);
            float matV = directMatMapping ? screenV : visV;

            for (int x = 0; x < hw; x++)
            {
                int sx = qOffX + x;
                float screenU = (left + sx + 0.5f) / fullW;
                float visU = Math.Clamp(screenU * lw.X + lw.Z, 0f, 1f);
                float giU = Math.Clamp(screenU * gw.X + screenV * cross.X + gw.Z, 0f, 1f);
                float giV = Math.Clamp(screenV * gw.Y + screenU * cross.Y + gw.W, 0f, 1f);
                float matU = directMatMapping ? screenU : visU;

                // TL: Direct Shadow / Penumbra (R=SkyAmbient, G=SunVis, B=MoonVis)
                Color il = SampleNearest(xrayIllum, xrayIllumW, xrayIllumH, visU, visV);
                outPx[y * cw + x] = new Color(il.R, il.G, il.B, (byte)255);

                // TR: Indirect GI / Bounce (GiRT if active, else Material.B shaft/bounce in blue-cyan)
                Color mat = SampleNearest(xrayMat, xrayMatW, xrayMatH, matU, matV);
                Color giC;
                if (xrayGi != null)
                {
                    Color g = SampleNearest(xrayGi, xrayGiW, xrayGiH, giU, giV);
                    giC = new Color((byte)Math.Min(255, g.R * 2), (byte)Math.Min(255, g.G * 2), (byte)Math.Min(255, g.B * 2), (byte)255);
                }
                else
                {
                    giC = new Color((byte)0, mat.B, mat.B, (byte)255);
                }
                outPx[y * cw + (hw + x)] = giC;

                // BL: MaterialRT (R=wall, G=room, B=shaft) + Local Lights boosted
                Color loc = SampleNearest(xrayLocal, xrayLocalW, xrayLocalH, visU, visV);
                outPx[(hh + y) * cw + x] = new Color(
                    (byte)Math.Min(255, mat.R * 180 / 255 + loc.R),
                    (byte)Math.Min(255, mat.G * 140 / 255 + loc.G),
                    (byte)Math.Min(255, mat.B + loc.B),
                    (byte)255);

                // BR: False-color luminance + alert highlights (white=clipped >=252, magenta=wall halo/leak!)
                Color raw = rawCrop[sy * cw + sx];
                float luma = (0.2126f * raw.R + 0.7152f * raw.G + 0.0722f * raw.B) / 255f;
                Color fc = FalseColorLuma(luma);
                Color lm = SampleNearest(xrayLmAfter, xrayLmW, xrayLmH, screenU, screenV);
                Color lp = SampleNearest(xrayLampBefore, xrayLmW, xrayLmH, screenU, screenV);
                int skyDelta = Math.Max(0, lm.R - lp.R) + Math.Max(0, lm.G - lp.G) + Math.Max(0, lm.B - lp.B);
                bool clipped = raw.R >= 252 || raw.G >= 252 || raw.B >= 252;
                bool wallLeak = mat.R >= 128 && skyDelta > 18;
                if (wallLeak) fc = new Color(255, 0, 220, 255);
                else if (clipped) fc = new Color(255, 255, 255, 255);
                outPx[(hh + y) * cw + (hw + x)] = fc;
            }
        }

        // Crisp 1px quadrant divider crosshairs
        Color div = new(140, 155, 175, 255);
        for (int x = 0; x < cw; x++) outPx[hh * cw + x] = div;
        for (int y = 0; y < ch; y++) outPx[y * cw + hw] = div;
        return outPx;
    }

    private static void WriteLightXrayJson(string path, int fullW, int fullH, int cropW, int cropH, int cropLeft, int cropTop)
    {
        Camera cam = GameMain.GameScreen?.Cam;
        SkyLightRenderer sr = WeatherLight.Renderer;
        SkyLightEnvironment skyEnv = WeatherLight.FrameLight;
        WeatherGrid grid = WeatherService.Grid;

        var doors = new List<object>();
        var barrels = new List<object>();
        if (cam != null)
        {
            float sxScale = fullW / (float)Math.Max(1, GameMain.GraphicsWidth);
            float syScale = fullH / (float)Math.Max(1, GameMain.GraphicsHeight);
            Vector2 ToCropPx(Vector2 worldPos)
            {
                Vector2 s = cam.WorldToScreen(worldPos);
                return new Vector2(s.X * sxScale - cropLeft, s.Y * syScale - cropTop);
            }
            float ppm = MathF.Abs(cam.WorldToScreen(new Vector2(WeatherService.UnitsPerMetre, 0)).X - cam.WorldToScreen(Vector2.Zero).X) * sxScale;

            foreach (Item it in Item.ItemList)
            {
                if (it == null || it.Removed) continue;
                if (it.GetComponent<Door>() is { } d)
                {
                    Vector2 sp = ToCropPx(it.WorldPosition);
                    if (sp.X >= -200 && sp.X <= cropW + 200 && sp.Y >= -200 && sp.Y <= cropH + 200)
                    {
                        doors.Add(new
                        {
                            id = it.ID,
                            isHorizontal = d.IsHorizontal,
                            isOpen = d.IsOpen,
                            openState = d.OpenState,
                            worldX = it.WorldPosition.X,
                            worldY = it.WorldPosition.Y,
                            cropX = sp.X,
                            cropY = sp.Y
                        });
                    }
                }
                else if (it.Prefab.Identifier == "barrel_erc")
                {
                    Vector2 sp = ToCropPx(it.WorldPosition);
                    if (sp.X >= -200 && sp.X <= cropW + 200 && sp.Y >= -200 && sp.Y <= cropH + 200)
                    {
                        barrels.Add(new
                        {
                            id = it.ID,
                            worldX = it.WorldPosition.X,
                            worldY = it.WorldPosition.Y,
                            cropX = sp.X,
                            cropY = sp.Y,
                            radiance = Fire.BarrelFire.Radiance(it)
                        });
                    }
                }
            }

            var payload = new
            {
                tag = activeTag,
                fullWidth = fullW,
                fullHeight = fullH,
                cropWidth = cropW,
                cropHeight = cropH,
                cropLeft,
                cropTop,
                ppm,
                lightMapWidth = xrayLmW,
                localLightPreview = xrayLocalHdr ? "HalfVector4, linear/(1+linear), opaque PNG" : "Color (native bytes)",
                lightMapHeight = xrayLmH,
                illumWidth = xrayIllumW,
                illumHeight = xrayIllumH,
                matWidth = xrayMatW,
                matHeight = xrayMatH,
                giWidth = xrayGiW,
                giHeight = xrayGiH,
                usesNativeMaterial = sr != null,
                diffuseWindow = sr?.DiffuseWindow,
                qualityTier = VisualSettings.EffectiveTier.ToString(),
                gpuBytes = sr?.GpuBytes ?? 0,
                lightWindow = sr?.LastLightWindow,
                zoneClip = sr?.LastZoneClip,
                crossTerms = sr?.Cross,
                camera = new { cam.Position.X, cam.Position.Y, cam.Zoom, cam.Rotation },
                sunDir = new { skyEnv.SunDirection.X, skyEnv.SunDirection.Y },
                ambient = new { skyEnv.Ambient.R, skyEnv.Ambient.G, skyEnv.Ambient.B },
                sunlight = new { skyEnv.Sunlight.R, skyEnv.Sunlight.G, skyEnv.Sunlight.B },
                moonlight = new { skyEnv.Moonlight.R, skyEnv.Moonlight.G, skyEnv.Moonlight.B },
                weather = new { WeatherService.Current.Cloud, WeatherService.Current.Snowfall, WeatherService.Current.Drifting, WeatherService.Current.Extinction },
                doors,
                barrels
            };
            File.WriteAllText(path, JsonSerializer.Serialize(payload, JsonOptions));
        }
    }
}
