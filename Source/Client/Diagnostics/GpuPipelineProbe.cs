using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Blink;
using Vostok.Cinematics;
using Vostok.Core;
using Vostok.Rendering;
using Vostok.Vehicles;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Diagnostics;

/// <summary>
/// Single-frame intermediate GPU RenderTarget & state capture for isolating exact darkening/compositing passes.
/// Zero overhead when not armed (single static bool check).
/// </summary>
internal static partial class GpuPipelineProbe
{
    private sealed class StageStats
    {
        public string Name;
        public int Width, Height;
        public string Format;
        public bool IsContentLost;
        public float[] MeanRgb;
        public float[] MaxRgb;
        public float[] P95Rgb;
        public float[] TopRightMeanRgb;
        public float[] CenterMeanRgb;
        public float[] BottomCenterMeanRgb;
        public string Note;
#if SNOW_RD
        public string FileSha256;
#endif
    }

    private const string HarmonyId = "vostok.gpu.pipeline.probe";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private static Harmony endFrameHook;
    private static string activeDir;
    private static string activeTag;
    private static readonly List<StageStats> stages = new(16);
    private static bool armed;
    private static bool capturingThisFrame;
    private static bool captureFullStages = true, captureFinalOnly, sequenceFrame;
    private static bool stage1Mode;
    private static bool stage1Pass1Drawn;
    private static WeatherPainter stage1Pass1Painter;
    private static SnowField stage1Pass1Snow;
    private static WeatherState stage1Pass1State;
    private static Matrix stage1Pass1Transform;
    private static float stage1Pass1Units;
    private static float stage1Pass1Ppm;
    private static RenderTarget2D stage1Pass1Rt;
    private static RenderTarget2D stage1OverlayRt;
    private static SpriteBatch stage1Batch;
    private static BlendState stage1EraseBlend;
    private static int stage1Pass1BootPixels;
    private static readonly ConcurrentQueue<Task> pendingPngSaves = new();
    private static Action<string, int, bool> onDiagComplete;
    private static bool aircraftCaptured;
    private static bool autoEnabled;
    private static bool autoCutsceneEarlyDone, autoCutsceneMidDone, autoSkipIssued, autoGameplayDone, autoExitIssued;
    private static double autoCutsceneVisibleSince = -1, autoGameplaySince = -1, autoDoneAt = -1;
    private static string autoRootDir;

    internal static bool Capturing => capturingThisFrame;
    internal static bool Stage1CaptureActive => capturingThisFrame && stage1Mode;
    internal static int LastStage1Pass1BootPixels => stage1Pass1BootPixels;
    internal static readonly float[] TyreCoverM = new float[3];

    internal static void CheckAutoInit()
    {
        string env = Environment.GetEnvironmentVariable("VOSTOK_AUTO_PROBE");
        if (string.IsNullOrWhiteSpace(env)) { autoEnabled = false; return; }
        autoEnabled = true;
        autoRootDir = env == "1"
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vostok", "GpuProbes")
            : env;
        autoCutsceneEarlyDone = autoCutsceneMidDone = autoSkipIssued = autoGameplayDone = autoExitIssued = false;
        autoCutsceneVisibleSince = autoGameplaySince = autoDoneAt = -1;
        LogAuto($"RoundStart CheckAutoInit root={autoRootDir}");
    }

    internal static void LogExternal(string msg) => LogAuto(msg);

    private static void LogAuto(string msg)
    {
        if (!autoEnabled || string.IsNullOrWhiteSpace(autoRootDir)) return;
        try
        {
            Directory.CreateDirectory(autoRootDir);
            File.AppendAllText(Path.Combine(autoRootDir, "client_probe.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}");
        }
        catch (Exception ex) { ModLog.RateLimited("gpuprobe.log", $"GpuPipelineProbe log write failed: {ex.GetType().Name}"); }
    }

    internal static void ArmManual(string tag = "manual")
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vostok", "GpuProbes");
        Arm(root, string.IsNullOrWhiteSpace(tag) ? "manual" : tag, fullStages: true, exactDir: null, onComplete: null);
    }

    internal static bool ArmForDiag(string exactDir, string tag, bool fullStages, Action<string, int, bool> onComplete, bool stage1Diag = false, bool finalOnly = false, bool lightXray = false, bool sequence = false)
    {
        if (Screen.Selected != GameMain.GameScreen || armed || capturingThisFrame) return false;
        stage1Mode = stage1Diag;
        lightXrayMode = lightXray;
        ClearLightXrayBuffers();
        stage1Pass1Drawn = false;
        stage1Pass1Painter = null;
        stage1Pass1Snow = null;
        stage1Pass1BootPixels = 0;
        Array.Fill(TyreCoverM,float.NaN);
        Arm(null, string.IsNullOrWhiteSpace(tag) ? "diag" : tag, (stage1Diag || lightXray) ? false : fullStages, exactDir, onComplete);
        captureFinalOnly = finalOnly;
        sequenceFrame = sequence;
        return true;
    }

    internal static void NotifyPass1Drawn(
        WeatherPainter painter, SnowField snow, in WeatherState state,
        Matrix transform, float units, float pixelsPerMetre)
    {
        if (!Stage1CaptureActive || painter == null || snow == null) return;
        stage1Pass1Painter = painter;
        stage1Pass1Snow = snow;
        stage1Pass1State = state;
        stage1Pass1Transform = transform;
        stage1Pass1Units = units;
        stage1Pass1Ppm = pixelsPerMetre;
        stage1Pass1Drawn = true;
    }

    internal static bool FlushPendingSaves()
    {
        var tasks = new List<Task>(16);
        while (pendingPngSaves.TryDequeue(out Task t)) tasks.Add(t);
        if (tasks.Count > 0)
        {
            try { return Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(30)); }
            catch (Exception ex) { ModLog.Error($"[GpuProbe] Sequence write failed: {ex.Message}"); return false; }
        }
        return true;
    }

    private static void Arm(string root, string tag, bool fullStages = true, string exactDir = null, Action<string, int, bool> onComplete = null)
    {
        if (Screen.Selected != GameMain.GameScreen) return;
        activeTag = tag;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        activeDir = !string.IsNullOrWhiteSpace(exactDir) ? exactDir : Path.Combine(root, $"{stamp}_{tag}");
        Directory.CreateDirectory(activeDir);
        stages.Clear();
        aircraftCaptured = false;
        captureFullStages = fullStages;
        captureFinalOnly = false;
        sequenceFrame = false;
        onDiagComplete = onComplete;
        armed = true;
        capturingThisFrame = false;

        // Reinstalling a Harmony postfix for every frame stalls the client
        // while the dedicated server continues the simulation.
        if (endFrameHook == null)
        {
            var drawMethod = AccessTools.Method(typeof(GameMain), "Draw", new[] { typeof(GameTime) });
            if (drawMethod != null)
            {
                endFrameHook = new Harmony(HarmonyId);
                endFrameHook.Patch(drawMethod, postfix: new HarmonyMethod(typeof(GpuPipelineProbe), nameof(OnGameDrawEnd)) { priority = Priority.Last });
            }
        }
        ModLog.Message($"[GpuProbe] Armed ({tag}) -> {activeDir}");
        LogAuto($"Armed tag={tag} dir={activeDir}");
    }

    internal static void CaptureAircraft(Item item, Texture2D far, Texture2D near, Color tint, Vector2 screen)
    {
        if (!capturingThisFrame || !captureFullStages || aircraftCaptured || tint.A == 0) return;
        if (screen.X < 0 || screen.Y < 0 || screen.X > GameMain.GraphicsWidth || screen.Y > GameMain.GraphicsHeight) return;
        aircraftCaptured = true;
        string note = $"item={item.ID} screen=({screen.X:F0},{screen.Y:F0}) tint={tint}";
        CaptureTarget("12_aircraft_far_slice", far, note);
        if (near != null) CaptureTarget("13_aircraft_near_slice", near, note);
    }

    internal static void OnDrawMapBegin()
    {
#if SNOW_RD
        ++drawMapFrame;
#endif
        if (autoEnabled && !armed && !capturingThisFrame && Screen.Selected == GameMain.GameScreen && WeatherService.Active)
        {
            double now = Timing.TotalTime;
            var ov = CinematicOverlay.DebugState;
            bool inCutscene = CinematicClient.BlocksInput;
            if (inCutscene)
            {
                if (autoCutsceneVisibleSince < 0) autoCutsceneVisibleSince = now;
                double elapsed = now - autoCutsceneVisibleSince;
                if (!autoCutsceneEarlyDone && elapsed >= 3.0)
                {
                    autoCutsceneEarlyDone = true;
                    Arm(autoRootDir, "cutscene_early");
                }
                else if (!autoCutsceneMidDone && elapsed >= 8.0)
                {
                    autoCutsceneMidDone = true;
                    Arm(autoRootDir, "cutscene_mid");
                }
                else if (autoCutsceneMidDone && !autoSkipIssued && elapsed >= 9.5)
                {
                    autoSkipIssued = true;
                    LogAuto("Skipping cutscene to capture gameplay reference...");
                    CinematicClient.Skip(Array.Empty<string>());
                }
            }
            else if (!inCutscene && ov.Intro < 0.05f && !ov.SyncVeil && Character.Controlled != null)
            {
                if (autoGameplaySince < 0) autoGameplaySince = now;
                if (!autoGameplayDone && now - autoGameplaySince >= 2.5)
                {
                    autoGameplayDone = true;
                    autoDoneAt = now;
                    Arm(autoRootDir, "gameplay");
                }
                else if (autoGameplayDone && !autoExitIssued && autoDoneAt > 0 && now - autoDoneAt >= 1.5)
                {
                    autoExitIssued = true;
                    LogAuto("All auto-probe stages completed; exiting Barotrauma cleanly.");
                    GameMain.Instance?.Exit();
                }
            }
        }

        if (armed)
        {
            armed = false;
            capturingThisFrame = true;
            stage1Pass1Drawn = false;
            stages.Clear();
        }
    }

    internal static void OnBeforeSkyComposite(RenderTarget2D lightMap)
    {
        if (!capturingThisFrame) return;
        if (lightXrayMode) CaptureLightXrayBeforeSky(lightMap);
        if (!captureFullStages) return;
        CaptureTarget("03_lightmap_before_sky", lightMap, "Native LightManager.LightMap, before the optional private resolve");
    }

    internal static void OnAfterSkyComposite(RenderTarget2D lightMap, RenderTarget2D illumination)
    {
        if (!capturingThisFrame) return;
        if (lightXrayMode) CaptureLightXrayAfterSky(lightMap, WeatherLight.Renderer);
        if (!captureFullStages) return;
#if SNOW_RD
        CaptureTarget("02m_screen_material", WeatherLight.Renderer?.MaterialTarget, "Screen-space wall/room/sky/contact channels (not the world GI atlas)");
        CaptureTarget("02h_local_power", WeatherLight.Renderer?.LocalTarget, "Local source RGB power; raw RGBA16F LE, not display luma");
#endif
        CaptureTarget("02_skylight_illumination", illumination, "SkyLightRenderer.illumination after Prepare");
        CaptureTarget("04_lightmap_after_sky", lightMap, "Private resolved light/optical map, not an in-place mutation of LightManager.LightMap");
    }

    internal static void OnAfterWeatherFront(GameScreen screen)
    {
        if (!capturingThisFrame || !captureFullStages || screen == null) return;
        CaptureTarget("05_rt_background", screen.renderTargetBackground, "GameScreen.renderTargetBackground (Level.DrawBack + DrawSky)");
        CaptureTarget("06_rt_main_unlit", screen.renderTarget, "GameScreen.renderTarget (background + back structures + characters + back snow)");
        CaptureTarget("07_rt_final_before_lightmap", screen.renderTargetFinal, "GameScreen.renderTargetFinal right after WeatherFront, BEFORE LightMap multiply");
    }

#if SNOW_RD
    internal static void OnSnowBoundary(string stage, Texture2D target)
    {
        if (capturingThisFrame && captureFullStages)
            CaptureTarget(stage, target, "Snow/scene boundary immediately before " + stage);
    }
#endif

    internal static void OnLitBeforeAtmosphere(GameScreen screen)
    {
        if (!capturingThisFrame || !captureFullStages) return;
        CaptureTarget("07b_lit_scene_before_atmosphere", screen.renderTargetFinal, "World lit, early sky already behind structures; before aerial perspective and LOS");
    }

    internal static void OnLitAfterAtmosphere(GameScreen screen)
    {
        if (!capturingThisFrame || !captureFullStages) return;
        CaptureTarget("07c_lit_scene_after_atmosphere", screen.renderTargetFinal, "Aerial perspective and halos applied, before LOS");
    }

    internal static void OnBeforeCompose(GameScreen screen, Texture2D scene)
    {
        if (!capturingThisFrame || !captureFullStages) return;
        CaptureTarget("08_rt_final_after_lightmap_and_los", scene, "GameScreen.renderTargetFinal AFTER LightMap multiply + LOS, entering VehicleScenePostProcess.Compose");
        if (GameMain.LightManager?.LosTexture is { } losTex)
            CaptureTarget("11_los_texture", losTex, "LightManager.LosTexture");
    }

    internal static void OnAfterCompose(Texture2D composed)
    {
        if (!capturingThisFrame) return;
        if (lightXrayMode)
        {
            CaptureLightXrayBundle(composed);
            return;
        }
        if (stage1Mode)
        {
            CaptureStage1Bundle(composed);
            return;
        }
        if (captureFullStages)
            CaptureTarget("09_postprocess_composed", composed, "Output of VehicleScenePostProcess.Compose (Fx + VostokPostProcess + VehicleOptics)");
        else if (!captureFinalOnly)
            CaptureTarget(activeTag, composed, "Fast composed frame capture for diagnostic sequence/snap");
    }

    private static void CaptureStage1Bundle(Texture2D composed)
    {
        if (composed == null || composed.IsDisposed || composed.Format != SurfaceFormat.Color) return;
        GraphicsDevice gd = composed.GraphicsDevice;
        int w = composed.Width, h = composed.Height;
        if (w <= 0 || h <= 0) return;

        var cleanPixels = new Color[checked(w * h)];
        composed.GetData(cleanPixels);

        // 1. Save pure clean frame asynchronously (zero main-thread PNG stall)
        SavePngAsync(Path.Combine(activeDir, activeTag + "_clean.png"), w, h, cleanPixels);

        // 2. Determine controlled character boots RENDERED screen position for 4x macro crop (160x120 -> 640x480)
        Camera cam = GameMain.GameScreen?.Cam;
        int bootCx = w / 2, bootCy = h / 2;
        int bootBoxLeft = Math.Max(0, bootCx - 32);
        int bootBoxRight = Math.Min(w - 1, bootCx + 32);
        int bootBoxTop = Math.Max(0, bootCy - 24);
        int bootBoxBot = Math.Min(h - 1, bootCy + 24);
        if (cam != null && Character.Controlled is { Removed: false } ch)
        {
            static Vector2 LimbRenderPos(Limb limb)
            {
                if (limb?.body != null)
                {
                    limb.body.UpdateDrawPosition();
                    Vector2 dp = limb.body.DrawPosition;
                    if (float.IsFinite(dp.X + dp.Y) && (dp.X != 0f || dp.Y != 0f))
                        return dp;
                }
                return limb.WorldPosition;
            }

            float sxScale = w / (float)Math.Max(1, GameMain.GraphicsWidth);
            float syScale = h / (float)Math.Max(1, GameMain.GraphicsHeight);
            Vector2 ToTargetPx(Vector2 worldPos)
            {
                Vector2 s = cam.WorldToScreen(worldPos);
                return new Vector2(s.X * sxScale, s.Y * syScale);
            }

            Vector2 bootWorld = (ch.AnimController?.Collider?.DrawPosition is { } cdp && float.IsFinite(cdp.X + cdp.Y) && (cdp.X != 0f || cdp.Y != 0f)
                ? cdp : ch.WorldPosition) + new Vector2(0f, -55f);
            Limb lf = ch.AnimController?.GetLimb(LimbType.LeftFoot);
            Limb rf = ch.AnimController?.GetLimb(LimbType.RightFoot);
            bool hasL = lf != null && !lf.IsSevered;
            bool hasR = rf != null && !rf.IsSevered;
            Vector2 lWorld = hasL ? LimbRenderPos(lf) : bootWorld;
            Vector2 rWorld = hasR ? LimbRenderPos(rf) : bootWorld;

            if (WeatherBov.IsSeated(ch) && ch.SelectedItem is { Removed: false } seatedVeh)
            {
                Vector2 vehWorld = seatedVeh.body != null ? seatedVeh.body.DrawPosition : seatedVeh.WorldPosition;
                if (!float.IsFinite(vehWorld.X + vehWorld.Y) || (vehWorld.X == 0f && vehWorld.Y == 0f))
                    vehWorld = seatedVeh.WorldPosition;
                bootWorld = vehWorld + new Vector2(0f, -52f);
                Vector2 vPx = ToTargetPx(bootWorld);
                bootBoxLeft = Math.Clamp((int)MathF.Floor(vPx.X) - 96, 0, w - 1);
                bootBoxRight = Math.Clamp((int)MathF.Ceiling(vPx.X) + 96, 0, w - 1);
                bootBoxTop = Math.Clamp((int)MathF.Floor(vPx.Y) - 36, 0, h - 1);
                bootBoxBot = Math.Clamp((int)MathF.Ceiling(vPx.Y) + 36, 0, h - 1);
            }
            else if (ch.IsRagdolled && ch.AnimController?.GetLimb(LimbType.Torso) is { } torso)
            {
                bootWorld = LimbRenderPos(torso);
                Vector2 t = ToTargetPx(bootWorld);
                bootBoxLeft = Math.Clamp((int)t.X - 42,0,w-1); bootBoxRight = Math.Clamp((int)t.X + 42,0,w-1);
                bootBoxTop = Math.Clamp((int)t.Y - 22,0,h-1); bootBoxBot = Math.Clamp((int)t.Y + 22,0,h-1);
            }
            else if (hasL && hasR)
            {
                // When feet are split vertically (e.g. one-foot jump landing or steep slope), anchor macro Y on the
                // lower (snow-contact) foot + 14 display units (~14cm up toward ankle/snow surface) so neither the
                // landed boot nor deep-drift emerging boots ever clip off the crop edges!
                float centerX = 0.5f * (lWorld.X + rWorld.X);
                float centerY = MathF.Abs(lWorld.Y - rWorld.Y) > 18f
                    ? MathF.Min(lWorld.Y, rWorld.Y) + 14f
                    : 0.5f * (lWorld.Y + rWorld.Y) + 14f;
                bootWorld = new Vector2(centerX, centerY);

                Vector2 lPx = ToTargetPx(lWorld);
                Vector2 rPx = ToTargetPx(rWorld);
                bootBoxLeft = Math.Clamp((int)MathF.Floor(MathF.Min(lPx.X, rPx.X)) - 28, 0, w - 1);
                bootBoxRight = Math.Clamp((int)MathF.Ceiling(MathF.Max(lPx.X, rPx.X)) + 28, 0, w - 1);
                bootBoxTop = Math.Clamp((int)MathF.Floor(MathF.Min(lPx.Y, rPx.Y)) - 26, 0, h - 1);
                bootBoxBot = Math.Clamp((int)MathF.Ceiling(MathF.Max(lPx.Y, rPx.Y)) + 26, 0, h - 1);
            }
            else
            {
                Vector2 soleWorld = hasL ? lWorld : (hasR ? rWorld : bootWorld);
                bootWorld = soleWorld + new Vector2(0f, 14f);
                Vector2 sPx = ToTargetPx(soleWorld);
                bootBoxLeft = Math.Clamp((int)MathF.Floor(sPx.X) - 32, 0, w - 1);
                bootBoxRight = Math.Clamp((int)MathF.Ceiling(sPx.X) + 32, 0, w - 1);
                bootBoxTop = Math.Clamp((int)MathF.Floor(sPx.Y) - 26, 0, h - 1);
                bootBoxBot = Math.Clamp((int)MathF.Ceiling(sPx.Y) + 26, 0, h - 1);
            }

            Vector2 scr = ToTargetPx(bootWorld);
            bootCx = Math.Clamp((int)MathF.Round(scr.X), 0, w - 1);
            bootCy = Math.Clamp((int)MathF.Round(scr.Y), 0, h - 1);
        }

        const int cropW = 240;
        const int cropH = 128;
        const int scale = 4;
        int actualCropW = Math.Min(cropW, w);
        int actualCropH = Math.Min(cropH, h);
        int x0 = Math.Clamp(bootCx - actualCropW / 2, 0, Math.Max(0, w - actualCropW));
        int y0 = Math.Clamp(bootCy - actualCropH / 2, 0, Math.Max(0, h - actualCropH));

        int macroW = actualCropW * scale;
        int macroH = actualCropH * scale;
        var macroClean = new Color[macroW * macroH];
        for (int cy = 0; cy < actualCropH; cy++)
        {
            int srcRow = (y0 + cy) * w + x0;
            for (int cx = 0; cx < actualCropW; cx++)
            {
                Color c = cleanPixels[srcRow + cx];
                c.A = 255;
                int dy0 = cy * scale;
                int dx0 = cx * scale;
                for (int sy = 0; sy < scale; sy++)
                {
                    int dstRow = (dy0 + sy) * macroW + dx0;
                    for (int sx = 0; sx < scale; sx++)
                        macroClean[dstRow + sx] = c;
                }
            }
        }
        if (!activeTag.StartsWith("truck_", StringComparison.Ordinal))
            SavePngAsync(Path.Combine(activeDir, activeTag + "_macro4x_clean.png"), macroW, macroH, macroClean);

        // 3. Render Pass 1 diagnostic bright-green mask cleanly AFTER DrawMap (never switches away from renderTargetFinal!)
        //    ONLY executes if WeatherClient.Cover genuinely drew Pass 1 on this exact frame!
        Color[] pass1Pixels = null;
#if VOSTOK_DIAG
        Item captureVehicle = InEngineDiagHost.CaptureVehicle;
#else
        Item captureVehicle = null;
#endif
        string maskError = null;
        int beforeFront = -1;
        float sxMask = w / (float)Math.Max(1, GameMain.GraphicsWidth);
        float syMask = h / (float)Math.Max(1, GameMain.GraphicsHeight);
        if (stage1Pass1Drawn && stage1Pass1Painter != null && stage1Pass1Snow != null)
        {
            try
            {
                if (stage1Pass1Rt == null || stage1Pass1Rt.IsDisposed || stage1Pass1Rt.Width != w || stage1Pass1Rt.Height != h)
                {
                    stage1Pass1Rt?.Dispose();
                    stage1Pass1Rt = new RenderTarget2D(gd, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
                }
                float sxScale = w / (float)Math.Max(1, GameMain.GraphicsWidth);
                float syScale = h / (float)Math.Max(1, GameMain.GraphicsHeight);
                Matrix p1Transform = (MathF.Abs(sxScale - 1f) > 1e-3f || MathF.Abs(syScale - 1f) > 1e-3f)
                    ? stage1Pass1Transform * Matrix.CreateScale(sxScale, syScale, 1f)
                    : stage1Pass1Transform;
                float p1Ppm = stage1Pass1Ppm * sxScale;
                using (GraphicsPass.Capture(gd, 3))
                {
                    gd.SetRenderTarget(stage1Pass1Rt);
                    gd.Clear(Color.Transparent);
                    stage1Pass1Painter.DrawSnowPass1DiagnosticMask(stage1Pass1Snow, in stage1Pass1State, p1Transform, stage1Pass1Units, p1Ppm);
                    if (captureVehicle != null)
                    {
                        gd.SetRenderTarget(null);
                        var raw = new Color[w * h];
                        stage1Pass1Rt.GetData(raw);
                        beforeFront = 0; foreach (Color p in raw) if (p.G >= 128) beforeFront++;
                        gd.SetRenderTarget(stage1Pass1Rt);
                    }
                    // Punch out foreground railings, posts, and beams drawn AFTER Pass 1 in Submarine.DrawFront
                    // so the green Pass 1 diagnostic mask matches the exact occlusion order of clean Pass 1.
                    if (cam != null)
                    {
                        stage1Batch ??= new SpriteBatch(gd);
                        stage1EraseBlend ??= new BlendState
                        {
                            ColorSourceBlend = Blend.Zero,
                            ColorDestinationBlend = Blend.InverseSourceAlpha,
                            AlphaSourceBlend = Blend.Zero,
                            AlphaDestinationBlend = Blend.InverseSourceAlpha
                        };
                        Matrix frontTransform = (MathF.Abs(sxScale - 1f) > 1e-3f || MathF.Abs(syScale - 1f) > 1e-3f)
                            ? cam.Transform * Matrix.CreateScale(sxScale, syScale, 1f)
                            : cam.Transform;
                        var frontEntities = Submarine.visibleEntities ?? MapEntity.MapEntityList;
                        stage1Batch.Begin(SpriteSortMode.BackToFront, stage1EraseBlend, null, DepthStencilState.None, RasterizerState.CullNone, null, frontTransform);
                        try
                        {
                            for (int ei = 0; ei < frontEntities.Count; ei++)
                            {
                                MapEntity e = frontEntities[ei];
                                if (e == null || e.Removed || !e.DrawOverWater) continue;
                                if (e is Structure || (e is Item it && it.ParentInventory == null && it.body?.BodyType != FarseerPhysics.BodyType.Dynamic))
                                    e.Draw(stage1Batch, false, false);
                            }
                        }
                        finally { stage1Batch.End(); }
                    }
                }
                pass1Pixels = new Color[w * h];
                stage1Pass1Rt.GetData(pass1Pixels);
            }
            catch (Exception ex)
            {
                ModLog.Error("[GpuProbe] Pass1 diagnostic mask render error: " + ex.Message);
                maskError = ex.ToString();
                pass1Pixels = null;
            }
        }
#if SNOW_RD
        if (cam != null && pass1Pixels != null && stage1Pass1Snow != null)
            SnowSection(cam, w, h, bootCx, bootCy, cleanPixels, pass1Pixels, captureVehicle != null);
#endif
        if (captureVehicle != null && cam != null)
        {
            var readings = new object[TyreCoverM.Length];
            for (int axle = 0; axle < readings.Length; axle++)
            {
                try
                {
                    bool opaque = VehicleMeshRenderer.ReadTyreBottom(captureVehicle, axle, stage1Batch ??= new SpriteBatch(gd), out Vector2 bottom, out string detail);
                    Vector2 px = cam.WorldToScreen(bottom);
                    float x = px.X * sxMask, y = px.Y * syMask;
                    float ppm = (px.Y - cam.WorldToScreen(bottom + new Vector2(0, WeatherService.UnitsPerMetre)).Y) * syMask;
                    int col = (int)x, row = Math.Clamp((int)y, 0, h - 1), bound = Math.Clamp((int)(y + .35f * ppm), 0, h - 1);
                    if (opaque && pass1Pixels != null && ppm > 1 && (uint)col < w && y >= 0 && y < h)
                    {
                        while (row < bound && pass1Pixels[row*w+col].G < 128) row++;
                        if (pass1Pixels[row*w+col].G >= 128)
                        {
                            while (row > 0 && pass1Pixels[(row-1)*w+col].G >= 128) row--;
                            TyreCoverM[axle] = (y - row) / ppm;
                        }
                    }
                    readings[axle] = new { axle, opaque, detail, x, y, ppm, row, bound, cover = TyreCoverM[axle] };
                }
                catch (Exception ex) { readings[axle] = new { axle, error = ex.ToString() }; }
            }
            int afterFront = -1;
            if (pass1Pixels != null) { afterFront = 0; foreach (var p in pass1Pixels) if (p.G >= 128) afterFront++; }
            File.WriteAllText(Path.Combine(activeDir, activeTag + "_vehicle.json"), JsonSerializer.Serialize(new {
                pass1 = stage1Pass1Drawn, beforeFront, afterFront, maskError, readings,
#if VOSTOK_DIAG
                drive = InEngineDiagHost.InspectDrive(captureVehicle)
#else
                drive = (object)null
#endif
                }, JsonOptions));
            // Tyre captures use full-resolution pixels above, not the boot crop.
            if (activeTag.StartsWith("truck_", StringComparison.Ordinal)) return;
        }

        int p1BootHits = 0;

        var macroPass1 = new Color[macroW * macroH];
        for (int cy = 0; cy < actualCropH; cy++)
        {
            int py = y0 + cy;
            int srcRow = py * w + x0;
            for (int cx = 0; cx < actualCropW; cx++)
            {
                int px = x0 + cx;
                Color baseC = cleanPixels[srcRow + cx];
                Color outC = new(baseC.R, baseC.G, baseC.B, (byte)255);
                if (pass1Pixels != null)
                {
                    // Under NonPremultiplied on Transparent: G = 1.0 * alpha (linear), A = alpha^2
                    Color p1c = pass1Pixels[srcRow + cx];
                    byte p1a = Math.Max(p1c.A, p1c.G);
                    if (p1a > 6)
                    {
                        if (px >= bootBoxLeft && px <= bootBoxRight && py >= bootBoxTop && py <= bootBoxBot && p1a >= 24)
                            p1BootHits++;
                        float a = p1a * (1f / 255f);
                        // High-contrast bright green highlight preserving subtle silhouette shading
                        float blend = Math.Clamp(0.45f + 0.55f * a, 0.45f, 0.92f);
                        byte r = (byte)Math.Clamp((int)MathF.Round(baseC.R * (1f - blend) + 12f * blend), 0, 255);
                        byte g = (byte)Math.Clamp((int)MathF.Round(baseC.G * (1f - blend) + 255f * blend), 0, 255);
                        byte b = (byte)Math.Clamp((int)MathF.Round(baseC.B * (1f - blend) + 48f * blend), 0, 255);
                        outC = new Color(r, g, b, (byte)255);
                    }
                }
                int dy0 = cy * scale;
                int dx0 = cx * scale;
                for (int sy = 0; sy < scale; sy++)
                {
                    int dstRow = (dy0 + sy) * macroW + dx0;
                    for (int sx = 0; sx < scale; sx++)
                        macroPass1[dstRow + sx] = outC;
                }
            }
        }
        stage1Pass1BootPixels = p1BootHits;
        SavePngAsync(Path.Combine(activeDir, activeTag + "_macro4x_pass1.png"), macroW, macroH, macroPass1);

        // 4. Synchronous Stage 1 overlay frame (HBack, HTread, HFront, H_bearing, heel->toe) from exact same frame
        if (cam != null)
        {
            try
            {
                if (stage1OverlayRt == null || stage1OverlayRt.IsDisposed || stage1OverlayRt.Width != w || stage1OverlayRt.Height != h)
                {
                    stage1OverlayRt?.Dispose();
                    stage1OverlayRt = new RenderTarget2D(gd, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
                }
                stage1Batch ??= new SpriteBatch(gd);
                using (GraphicsPass.Capture(gd, 2))
                {
                    gd.SetRenderTarget(stage1OverlayRt);
                    stage1Batch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
                    try { stage1Batch.Draw(composed, new Rectangle(0, 0, w, h), Color.White); }
                    finally { stage1Batch.End(); }
                    SnowDebugOverlay.DrawStage1Overlay(stage1Batch, cam);
                }
                var overlayPixels = new Color[w * h];
                stage1OverlayRt.GetData(overlayPixels);
                SavePngAsync(Path.Combine(activeDir, activeTag + "_overlay.png"), w, h, overlayPixels);
            }
            catch (Exception ex)
            {
                ModLog.Error("[GpuProbe] Stage 1 overlay capture error: " + ex.Message);
            }
        }

        stages.Add(new StageStats
        {
            Name = activeTag + "_stage1",
            Width = w,
            Height = h,
            Format = SurfaceFormat.Color.ToString(),
            Note = $"Stage 1 synchronous bundle: clean + overlay + macro4x_clean + macro4x_pass1 (pass1Drawn={stage1Pass1Drawn}, pass1BootPx={p1BootHits}, boot=({bootCx},{bootCy}))"
        });
    }

    private static void SavePngAsync(string fullPath, int w, int h, Color[] pixels)
    {
        pendingPngSaves.Enqueue(Task.Run(() =>
        {
            try { WriteRgbaPng(fullPath, w, h, pixels); }
            catch (Exception ex) { ModLog.Error($"[GpuProbe] Async PNG write error ({fullPath}): {ex.Message}"); }
        }));
    }

    private static void WriteRgbaPng(string fullPath, int width, int height, Color[] pixels, bool keepAlpha = false)
    {
        string dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = File.Create(fullPath);
        fs.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8; ihdr[9] = 6; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WritePngChunk(fs, "IHDR", ihdr);

        int stride = width * 4;
        byte[] raw = new byte[height * (stride + 1)];
        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            raw[dst++] = 0;
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                Color c = pixels[row + x];
                raw[dst++] = c.R;
                raw[dst++] = c.G;
                raw[dst++] = c.B;
                raw[dst++] = keepAlpha ? c.A : (byte)255;
            }
        }
        using var comp = new MemoryStream(raw.Length / 3);
        using (var zlib = new ZLibStream(comp, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        WritePngChunk(fs, "IDAT", comp.GetBuffer().AsSpan(0, (int)comp.Length));
        WritePngChunk(fs, "IEND", ReadOnlySpan<byte>.Empty);
    }

    private static readonly uint[] PngCrcTable = BuildPngCrcTable();
    private static uint[] BuildPngCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    private static void WritePngChunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        Span<byte> t = stackalloc byte[4] { (byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3] };
        s.Write(t);
        if (data.Length > 0) s.Write(data);
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < 4; i++) crc = PngCrcTable[(crc ^ t[i]) & 0xFF] ^ (crc >> 8);
        for (int i = 0; i < data.Length; i++) crc = PngCrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(len, ~crc);
        s.Write(len);
    }

    private static void OnGameDrawEnd()
    {
        if (!capturingThisFrame) return;
        capturingThisFrame = false;
        bool wasStage1 = stage1Mode;
        bool wasLightXray = lightXrayMode;
        stage1Mode = false;
        lightXrayMode = false;
        ClearLightXrayBuffers();
        stage1Pass1Drawn = false;
        stage1Pass1Painter = null;
        stage1Pass1Snow = null;
#if VOSTOK_DIAG
        if (!InEngineDiagHost.Running)
        {
            try { endFrameHook?.UnpatchSelf(); }
            catch (Exception ex) { ModLog.RateLimited("gpuprobe.unpatch", $"GpuPipelineProbe unpatch failed: {ex.Message}"); }
            endFrameHook = null;
        }
#else
        try { endFrameHook?.UnpatchSelf(); }
        catch (Exception ex) { ModLog.RateLimited("gpuprobe.unpatch", $"GpuPipelineProbe unpatch failed: {ex.Message}"); }
        endFrameHook = null;
#endif

        Action<string, int, bool> cb = onDiagComplete;
        onDiagComplete = null;
        string dir = activeDir;
        bool ok = false;
        try
        {
            if (captureFullStages && WeatherClient.Painter?.Sky is { } skyTex)
                CaptureTarget("01_sky_rt", skyTex, "WeatherPainter.Sky procedural sky texture");
            if (captureFullStages)
                CaptureBackBuffer("10_backbuffer_final");
            else if (!wasStage1 && !wasLightXray && stages.Count == 0)
                CaptureBackBuffer(activeTag);
            if (captureFullStages)
            {
                WriteSummary();
                LightDiagnostics.Write(dir);
                SnowProfiler.WriteReport(dir);
            }
            ok = true;
            ModLog.Message($"[GpuProbe] Completed capture ({activeTag}, {stages.Count} stages) -> {dir}");
            LogAuto($"Completed tag={activeTag} stages={stages.Count}");
        }
        catch (Exception ex)
        {
            ModLog.Error("[GpuProbe] Error: " + ex);
        }
        finally
        {
            cb?.Invoke(dir, stages.Count, ok);
        }
    }

    private static void CaptureBackBuffer(string name)
    {
        GraphicsDevice gd = GameMain.Instance?.GraphicsDevice;
        if (gd == null || gd.RenderTargetCount != 0) return;
        int w = gd.PresentationParameters.BackBufferWidth, h = gd.PresentationParameters.BackBufferHeight;
        if (w <= 0 || h <= 0) return;
        var pixels = new Color[checked(w * h)];
        gd.GetBackBufferData(pixels);
        SaveAndAnalyze(gd, name, w, h, SurfaceFormat.Color, false, pixels, "Final backbuffer after GraphicsQuad.Render + fadeToBlack + GUI + CinematicOverlay");
    }

    private static void CaptureTarget(string name, Texture2D tex, string note)
    {
        if (tex == null || tex.IsDisposed)
        {
            stages.Add(new StageStats { Name = name, Note = note + " [NULL/DISPOSED]" });
            return;
        }
#if SNOW_RD
        if (captureFullStages && tex.Format == SurfaceFormat.HalfVector4)
        {
            CaptureHalf(name, tex, note);
            return;
        }
#endif
        if (tex.Format != SurfaceFormat.Color)
        {
            stages.Add(new StageStats { Name = name, Width = tex.Width, Height = tex.Height, Format = tex.Format.ToString(), Note = note + " [NON-COLOR FORMAT]" });
            return;
        }
        bool lost = tex is RenderTarget2D rt && rt.IsContentLost;
        try
        {
            var pixels = new Color[checked(tex.Width * tex.Height)];
            tex.GetData(pixels);
            SaveAndAnalyze(tex.GraphicsDevice, name, tex.Width, tex.Height, tex.Format, lost, pixels, note);
        }
        catch (Exception ex)
        {
            stages.Add(new StageStats { Name = name, Width = tex.Width, Height = tex.Height, Format = tex.Format.ToString(), IsContentLost = lost, Note = note + " [ERR: " + ex.Message + "]" });
        }
    }

    private static void SaveAndAnalyze(GraphicsDevice gd, string name, int w, int h, SurfaceFormat fmt, bool lost, Color[] pixels, string note)
    {
        // The sequence already owns the CPU readback. Avoid uploading the
        // texture again and running the PNG encoder on the simulation thread.
        // Unique frame names, original RGBA bytes, same per-frame statistics.
        if (sequenceFrame && !captureFullStages)
        {
            string path = Path.Combine(activeDir, name + ".png");
            pendingPngSaves.Enqueue(Task.Run(() => WriteRgbaPng(path, w, h, pixels, keepAlpha:true)));
        }
#if SNOW_RD
        else if (captureFullStages)
            WriteRgbaPng(Path.Combine(activeDir, name + ".png"), w, h, pixels, keepAlpha:true);
#endif
        else using (var copy = new Texture2D(gd, w, h, false, SurfaceFormat.Color))
        {
            copy.SetData(pixels);
            using FileStream fs = File.Create(Path.Combine(activeDir, name + ".png"));
            copy.SaveAsPng(fs, w, h);
        }

        double sumR = 0, sumG = 0, sumB = 0;
        int maxR = 0, maxG = 0, maxB = 0;
        int[] histR = new int[256], histG = new int[256], histB = new int[256];
        double trR = 0, trG = 0, trB = 0; int trN = 0;
        double cR = 0, cG = 0, cB = 0; int cN = 0;
        double bcR = 0, bcG = 0, bcB = 0; int bcN = 0;

        int trX0 = (w * 65) / 100, trX1 = (w * 95) / 100, trY0 = (h * 18) / 100, trY1 = (h * 42) / 100;
        int cX0 = (w * 35) / 100, cX1 = (w * 65) / 100, cY0 = (h * 35) / 100, cY1 = (h * 65) / 100;
        int bcX0 = (w * 35) / 100, bcX1 = (w * 65) / 100, bcY0 = (h * 68) / 100, bcY1 = (h * 86) / 100;

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                Color p = pixels[row + x];
                sumR += p.R; sumG += p.G; sumB += p.B;
                if (p.R > maxR) maxR = p.R;
                if (p.G > maxG) maxG = p.G;
                if (p.B > maxB) maxB = p.B;
                histR[p.R]++; histG[p.G]++; histB[p.B]++;
                if (x >= trX0 && x < trX1 && y >= trY0 && y < trY1) { trR += p.R; trG += p.G; trB += p.B; trN++; }
                if (x >= cX0 && x < cX1 && y >= cY0 && y < cY1) { cR += p.R; cG += p.G; cB += p.B; cN++; }
                if (x >= bcX0 && x < bcX1 && y >= bcY0 && y < bcY1) { bcR += p.R; bcG += p.G; bcB += p.B; bcN++; }
            }
        }

        int total = Math.Max(1, w * h);
        static int Percentile(int[] hist, int count, double p)
        {
            int target = (int)(count * p);
            int acc = 0;
            for (int i = 0; i < 256; i++) { acc += hist[i]; if (acc >= target) return i; }
            return 255;
        }

        stages.Add(new StageStats
        {
            Name = name,
            Width = w,
            Height = h,
            Format = fmt.ToString(),
#if SNOW_RD
            FileSha256 = captureFullStages ? FileHash(Path.Combine(activeDir, name + ".png")) : null,
#endif
            IsContentLost = lost,
            MeanRgb = new[] { (float)(sumR / total), (float)(sumG / total), (float)(sumB / total) },
            MaxRgb = new[] { (float)maxR, (float)maxG, (float)maxB },
            P95Rgb = new[] { (float)Percentile(histR, total, 0.95), (float)Percentile(histG, total, 0.95), (float)Percentile(histB, total, 0.95) },
            TopRightMeanRgb = trN > 0 ? new[] { (float)(trR / trN), (float)(trG / trN), (float)(trB / trN) } : null,
            CenterMeanRgb = cN > 0 ? new[] { (float)(cR / cN), (float)(cG / cN), (float)(cB / cN) } : null,
            BottomCenterMeanRgb = bcN > 0 ? new[] { (float)(bcR / bcN), (float)(bcG / bcN), (float)(bcB / bcN) } : null,
            Note = note
        });
    }

    private static void WriteSummary()
    {
        Camera cam = GameMain.GameScreen?.Cam;
        LightManager lm = GameMain.LightManager;
        var wState = WeatherClient.DebugState;
        var ov = CinematicOverlay.DebugState;
        SkyLightEnvironment skyEnv = WeatherLight.FrameLight;
        SkyLightRenderer sr = WeatherLight.Renderer;

        var payload = new
        {
            tag = activeTag,
#if SNOW_RD
            capture = CaptureIdentity(cam),
#endif
            timestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            camera = cam == null ? null : new { cam.Position, cam.WorldView, cam.Zoom, cam.Rotation },
            weatherClient = new { WeatherClient.AtmosphereMilliseconds, wState.Immersed, wState.ViewOverlapsZone, wState.BackCalls, wState.Covered, wState.BackSnowDrawn, wState.View, skyRegion = WeatherClient.Painter?.SkyRegion },
            weatherLight = new
            {
                WeatherLight.Prepared,
                WeatherLight.LastFramePrepared,
                WeatherLight.LastFrameComposited,
                skyEnv.Ambient,
                skyEnv.Sunlight,
                skyEnv.Moonlight,
                zoneClip = sr?.LastZoneClip,
                lightWindow = sr?.LastLightWindow,
                diffuseWindow = sr?.DiffuseWindow,
                crossTerms = sr?.Cross
            },
            lightManager = lm == null ? null : new
            {
                lm.LightingEnabled,
                lm.AmbientLight,
                lm.LosEnabled,
                losMode = lm.LosMode.ToString(),
                lm.LosAlpha,
                lm.ObstructVisionAmount,
                viewTarget = LightManager.ViewTarget?.ToString()
            },
            overlays = new
            {
                cinematicBlocksInput = CinematicClient.BlocksInput,
                overlayActive = CinematicOverlay.Active,
                ov.Fade,
                ov.Bars,
                ov.Intro,
                ov.SyncVeil,
                ov.OwnsFade,
                screenFadeToBlack = GameMain.GameScreen?.fadeToBlackState ?? 0f,
                blinkDarkness = BlinkClient.Darkness,
                concussionLevel = VehicleConcussion.Level,
                crewOwnsWorld = VehicleCrewScreen.OwnsWorld,
                charGrainStrength = Character.Controlled?.GrainStrength ?? 0f,
                charObstructVision = Character.Controlled?.ObstructVisionAmount ?? 0f,
                opticsThermal = VehicleOptics.ThermalEnabled,
                opticsMode = VehicleOptics.OpticMode,
                opticsVehicle = VehicleOptics.LocalVehicleId,
                bloomEnabled = VisualSettings.BloomEnabled,
                bloomIntensity = VisualSettings.BloomIntensity,
                bloomThreshold = VisualSettings.BloomThreshold
            },
            stages
        };

        File.WriteAllText(Path.Combine(activeDir, "gpu_probe.json"), JsonSerializer.Serialize(payload, JsonOptions));
    }

    internal static void Reset()
    {
        armed = false;
        capturingThisFrame = false;
        stage1Mode = false;
        lightXrayMode = false;
        ClearLightXrayBuffers();
        LightDebugCommand.Reset();
        stage1Pass1Drawn = false;
        stage1Pass1Painter = null;
        stage1Pass1Snow = null;
        stage1Pass1BootPixels = 0;
        FlushPendingSaves();
        stage1Pass1Rt?.Dispose(); stage1Pass1Rt = null;
        stage1OverlayRt?.Dispose(); stage1OverlayRt = null;
        stage1Batch?.Dispose(); stage1Batch = null;
        try { endFrameHook?.UnpatchSelf(); }
        catch (Exception ex) { ModLog.RateLimited("gpuprobe.unpatch", $"GpuPipelineProbe unpatch failed: {ex.Message}"); }
        endFrameHook = null;
        autoCutsceneEarlyDone = autoCutsceneMidDone = autoSkipIssued = autoGameplayDone = autoExitIssued = false;
        autoCutsceneVisibleSince = autoGameplaySince = autoDoneAt = -1;
    }
}
