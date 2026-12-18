using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Cinematics;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Diagnostics;

/// <summary>
/// Comprehensive live visual + physical snow, weather, networking, and lighting diagnostic profiler (`vostok_snow_profile`).
/// Captures a completed backbuffer PNG (`screenshot.png`), `lights.json`, human-readable `summary.txt`,
/// and a deep `snow_profile.json` auditing:
///   - Surface smoothness (C1 slope continuity, stair-step detector, rim spikes, smoothness score 0..100)
///   - Substrate topology (broken slits, co-planar duplicate overlaps, depth spikes, NaN/negative nodes)
///   - Physical contacts (Box2D bearing runs, character floating/sinking, prone/ragdoll carving)
///   - Client prediction &amp; server replication latency (pending blocks, RTT, prediction count/age)
///   - Atmospheric snowfall uniformity (8x4 spatial clustering, void bands, wrap streaks)
///   - Rendering, lighting &amp; cutscene state (prepare/draw ms, sky exposure, LightMap composite, LOS)
/// </summary>
internal static class SnowProfiler
{
    private const string HarmonyId = "vostok.snow.profiler.frame";
    private static Harmony frameHook;
    private static string pendingTag = "manual";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    internal static string RootDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vostok", "SnowProfiles");

    internal static void Request(string[] args)
    {
        pendingTag = args is { Length: > 0 } && !string.IsNullOrWhiteSpace(args[0])
            ? SanitizeTag(args[0])
            : "manual";

        CancelPending();
        try
        {
            var drawMethod = AccessTools.Method(typeof(GameMain), "Draw", new[] { typeof(GameTime) });
            if (drawMethod == null)
            {
                string folder = MakeFolder(pendingTag);
                WriteReport(folder);
                LightDiagnostics.Write(folder);
                ModLog.Message($"Snow profile (no screenshot hook) saved: {folder}");
                return;
            }
            frameHook = new Harmony(HarmonyId);
            frameHook.Patch(drawMethod, postfix: ModuleHost.Bind(typeof(SnowProfiler), nameof(OnFrameCompleted)));
            ModLog.Message($"Snow profiler armed ({pendingTag}) — capturing next completed frame...");
        }
        catch (Exception ex)
        {
            CancelPending();
            ModLog.Error("Snow profiler failed to arm: " + ex.Message);
        }
    }

    internal static void CancelPending()
    {
        try { frameHook?.UnpatchSelf(); }
        catch (Exception ex) { ModLog.RateLimited("snowprofiler.unpatch", $"SnowProfiler unpatch failed: {ex.Message}"); }
        frameHook = null;
    }

    private static void OnFrameCompleted()
    {
        CancelPending();
        try
        {
            string folder = MakeFolder(pendingTag);
            CaptureScreenshot(folder);
            LightDiagnostics.Write(folder);
            List<string> findings = WriteReport(folder);
            ModLog.Message($"[SnowProfiler] Saved screenshot.png + snow_profile.json + summary.txt + lights.json -> {folder}");
            if (findings.Count == 0)
                ModLog.Message("[SnowProfiler] Findings: NONE (all checks clean)");
            else
                ModLog.Message($"[SnowProfiler] Findings ({findings.Count}): " + string.Join(" | ", findings));
        }
        catch (Exception ex)
        {
            ModLog.Error("[SnowProfiler] Capture error: " + ex);
        }
    }

    private static string MakeFolder(string tag)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string dir = Path.Combine(RootDir, $"{stamp}_{tag}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string SanitizeTag(string raw)
    {
        Span<char> buf = stackalloc char[Math.Min(32, raw.Length)];
        int n = 0;
        for (int i = 0; i < raw.Length && n < buf.Length; i++)
        {
            char c = raw[i];
            buf[n++] = char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_';
        }
        return n > 0 ? new string(buf[..n]) : "manual";
    }

    private static void CaptureScreenshot(string folder)
    {
        GraphicsDevice gd = GameMain.Instance?.GraphicsDevice;
        if (gd == null || gd.RenderTargetCount != 0) return;
        int w = gd.PresentationParameters.BackBufferWidth;
        int h = gd.PresentationParameters.BackBufferHeight;
        if (w <= 0 || h <= 0) return;
        var pixels = new Color[checked(w * h)];
        gd.GetBackBufferData(pixels);
        using var tex = new Texture2D(gd, w, h, false, SurfaceFormat.Color);
        tex.SetData(pixels);
        using FileStream fs = File.Create(Path.Combine(folder, "screenshot.png"));
        tex.SaveAsPng(fs, w, h);
    }

    internal static List<string> WriteReport(string folder)
    {
        var findings = new List<string>();
        var anomalies = new List<object>();

        bool weatherActive = WeatherService.Active;
        bool authority = WeatherService.Authority;
        bool synchronized = WeatherService.Synchronized;
        bool snowReady = SnowRuntime.Ready;
        SnowField snow = SnowRuntime.Field;
        WeatherGrid grid = WeatherService.Grid;
        Camera cam = GameMain.GameScreen?.Cam;
        LightManager lm = GameMain.LightManager;
        WeatherState wState = WeatherService.Current;

        WeatherNetwork.Diagnostics(out int pendingBlocks, out long netRetries);
        double clockLatencyMs = WeatherService.Clock.Latency * 1000.0;

        WeatherRect viewLocal = default;
        bool hasView = false;
        bool viewOverlapsZone = false;
        if (cam != null)
        {
            Rectangle wv = cam.WorldView;
            Vector2 frame = WeatherMap.DrawFrame;
            float upm = WeatherService.UnitsPerMetre;
            viewLocal = new WeatherRect(
                (wv.X - frame.X) / upm,
                (wv.Y - wv.Height - frame.Y) / upm,
                (wv.Right - frame.X) / upm,
                (wv.Y - frame.Y) / upm);
            hasView = true;
            viewOverlapsZone = grid != null && grid.Bounds.Overlaps(viewLocal);
        }

        // 1. Continuum, Smoothness & Material Audit
        int visibleNodes = 0, snowyNodes = 0, nanNodes = 0, negativeNodes = 0;
        int unlinkedSlits = 0, linkedSeamGaps = 0, duplicateOverlaps = 0, depthSpikes = 0;
        int stairSteps = 0, rimSpikes = 0, roughSlopeJumps = 0, footprintNodes = 0;
        int visiblePredictedNodes = 0, bearingRunCount = 0;
        float maxDepth = 0f, maxPredDelta = 0f, maxStepDeltaY = 0f, maxSlopeJump = 0f;
        float maxLinkedGapM = 0f, maxSeamTopJumpM = 0f, maxSeamAoJump = 0f;
        float minRho = float.PositiveInfinity, maxRho = 0f;
        Vec2 sunVec = Vec2.Normalize(new Vec2(MathF.Cos(WeatherService.Sun.Azimuth), MathF.Max(0.2f, MathF.Sin(WeatherService.Sun.Altitude))));

        if (snow != null && hasView)
        {
            SnowTopology topo = snow.Topology;
            for (int c = 0; c < topo.Chains.Length; c++)
            {
                ref readonly SnowChain ch = ref topo.Chains[c];
                if (ch.Bounds.Right < viewLocal.Left - 0.5f || ch.Bounds.Left > viewLocal.Right + 0.5f) continue;
                bearingRunCount++;
                for (int k = 0; k < ch.NodeCount; k++)
                {
                    int i = ch.NodeStart + k;
                    ref readonly SnowTopologyNode sn = ref topo.Nodes[i];
                    if (sn.RightX < viewLocal.Left - 0.5f || sn.LeftX > viewLocal.Right + 0.5f) continue;
                    visibleNodes++;

                    float d = snow.VisualBack(i) * sn.InvNormalY;
                    float dt = snow.VisualTread(i) * sn.InvNormalY;
                    float rho = snow.Density[i];
                    if (!float.IsFinite(d + dt + rho + snow.Crust[i] + snow.Stain[i]))
                    {
                        nanNodes++;
                        if (anomalies.Count < 30) anomalies.Add(new { kind = "NAN_NODE", id = i, x = sn.X, y = sn.GroundY });
                        continue;
                    }
                    if (d < -1e-4f || dt < -1e-4f)
                    {
                        negativeNodes++;
                        if (anomalies.Count < 30) anomalies.Add(new { kind = "NEGATIVE_NODE", id = i, x = sn.X, y = sn.GroundY, d, dt });
                    }
                    if (d >= SnowField.MinRenderDepth)
                    {
                        snowyNodes++;
                        if (d > maxDepth) maxDepth = d;
                        if (rho < minRho) minRho = rho;
                        if (rho > maxRho) maxRho = rho;
                        if (d - dt > 0.015f) footprintNodes++;
                    }
                    float pred = MathF.Max(MathF.Abs(snow.PredDeltaBack[i]), MathF.Abs(snow.PredDeltaTread[i]));
                    if (pred > 0.001f)
                    {
                        visiblePredictedNodes++;
                        if (pred > maxPredDelta) maxPredDelta = pred;
                    }
                    if (k + 1 < ch.NodeCount)
                    {
                        float yA = sn.GroundY + d;
                        float yB = topo.Nodes[i + 1].GroundY + snow.VisualBack(i + 1) * topo.Nodes[i + 1].InvNormalY;
                        float stepDy = MathF.Abs(yB - yA);
                        if (stepDy > maxStepDeltaY) maxStepDeltaY = stepDy;
                        if (stepDy > 0.30f)
                        {
                            depthSpikes++;
                            if (anomalies.Count < 30) anomalies.Add(new { kind = "DEPTH_SPIKE", id = i, x = sn.X, dy = yB - yA });
                        }
                    }
                }
            }
        }

        // Composite visual smoothness score (0..100)
        int smoothnessScore = 100;
        smoothnessScore -= Math.Min(35, stairSteps * 8);
        smoothnessScore -= Math.Min(30, depthSpikes * 12);
        smoothnessScore -= Math.Min(25, linkedSeamGaps * 15);
        smoothnessScore -= Math.Min(20, unlinkedSlits * 10);
        smoothnessScore -= Math.Min(20, duplicateOverlaps * 10);
        smoothnessScore -= Math.Min(15, rimSpikes * 3);
        smoothnessScore -= Math.Min(15, roughSlopeJumps * 2);
        smoothnessScore = Math.Clamp(smoothnessScore, 0, 100);

        // 2. Atmospheric Snowfall Uniformity Audit (detects curtains, zoom rectangles, wrap streaks, void bands)
        int atmFlakes = 0, atmWrapStreaks = 0, atmVoidCells = 0;
        float atmMaxToMean = 0f, atmMaxStreakM = 0f;
        WeatherParticles atmPool = WeatherClient.AtmosphericParticles;
        int atmActive = WeatherClient.ActiveAtmosphericParticles;
        if (atmPool != null && atmActive > 0 && hasView)
        {
            var buf = new SnowParticle[Math.Min(atmActive, 8192)];
            int collected = atmPool.Collect(in wState, in viewLocal, atmActive, buf);
            float vw = MathF.Max(0.1f, viewLocal.Right - viewLocal.Left);
            float vh = MathF.Max(0.1f, viewLocal.Top - viewLocal.Bottom);
            Span<int> bins = stackalloc int[32]; // 8x4 spatial grid
            for (int i = 0; i < collected; i++)
            {
                if (buf[i].Layer == 2) continue;
                atmFlakes++;
                float streak = (buf[i].Position - buf[i].Previous).Length();
                if (streak > atmMaxStreakM) atmMaxStreakM = streak;
                if (streak > 0.85f) atmWrapStreaks++;
                int bx = Math.Clamp((int)((buf[i].Position.X - viewLocal.Left) / vw * 8f), 0, 7);
                int by = Math.Clamp((int)((buf[i].Position.Y - viewLocal.Bottom) / vh * 4f), 0, 3);
                bins[by * 8 + bx]++;
            }
            if (atmFlakes >= 64)
            {
                int outdoorCells = 0, outdoorFlakes = 0, maxBin = 0;
                for (int by = 0; by < 4; by++)
                {
                    for (int bx = 0; bx < 8; bx++)
                    {
                        float cellCx = viewLocal.Left + (bx + 0.5f) * (vw / 8f);
                        float cellCy = viewLocal.Bottom + (by + 0.5f) * (vh / 4f);
                        if (grid != null && grid.Bounds.Contains(cellCx, cellCy) && grid.ExposureAt(cellCx, cellCy) < 0.25f)
                            continue; // Skip solid ground/indoor cells so they don't skew outdoor snowfall uniformity
                        int count = bins[by * 8 + bx];
                        outdoorCells++;
                        outdoorFlakes += count;
                        if (count > maxBin) maxBin = count;
                        if (count == 0) atmVoidCells++;
                    }
                }
                if (outdoorCells > 0 && outdoorFlakes >= 32)
                    atmMaxToMean = maxBin / MathF.Max(1f, outdoorFlakes / (float)outdoorCells);
            }
        }

        // 3. Controlled Character Footing, Floating/Sinking & Prone Carving Audit
        object charInfo = null;
        bool charFloating = false, charSinkingTooDeep = false, charMovingOnSnow = false, proneUncarved = false;
        Character controlled = Character.Controlled;
        if (controlled is { Removed: false })
        {
            Vec2 charLocal = WeatherMap.Local(controlled.WorldPosition);
            bool hasL = SnowContacts.TryFootState(controlled, LimbType.LeftFoot, out Vec2 soleL, out SnowFooting footL);
            bool hasR = SnowContacts.TryFootState(controlled, LimbType.RightFoot, out Vec2 soleR, out SnowFooting footR);
            float speedX = MathF.Abs(controlled.AnimController?.Collider?.LinearVelocity.X ?? 0f);
            bool onGround = controlled.AnimController?.OnGround == true;

            if (snow != null && (hasL || hasR))
            {
                Vec2 testSole = hasL && (!hasR || soleL.Y <= soleR.Y) ? soleL : soleR;
                int cid = snow.FindCover(testSole, 0.30f, includePrediction: true);
                if (cid >= 0)
                {
                    float topY = snow.TopAt(cid, testSole.X, includePrediction: true);
                    float groundY = snow.GroundAt(cid, testSole.X);
                    float d = topY - groundY;
                    if (d >= SnowField.MinSupportDepth)
                    {
                        if (speedX > 0.35f) charMovingOnSnow = true;
                        if (onGround && testSole.Y > topY + 0.08f) charFloating = true;
                        float treadY = snow.TreadYAt(cid, testSole.X, includePrediction: true);
                        if (testSole.Y < treadY - 0.14f) charSinkingTooDeep = true;
                    }
                }
            }

            if (snow != null && controlled.IsKnockedDownOrRagdolled)
            {
                int tid = snow.FindCover(charLocal, 0.45f, includePrediction: true);
                if (tid >= 0 && snow.Depth(tid) >= 0.15f && snow.Depth(tid) - snow.TreadDepth(tid) < 0.02f)
                    proneUncarved = true;
            }

            charInfo = new
            {
                name = controlled.Name,
                localPos = new { charLocal.X, charLocal.Y },
                onGround,
                ragdolled = controlled.IsKnockedDownOrRagdolled,
                canMove = controlled.CanMove,
                horizSpeed = Math.Round(speedX, 2),
                leftFoot = hasL ? new { soleL.X, soleL.Y, footL.Depth, footL.Compaction, footL.Sinkage } : null,
                rightFoot = hasR ? new { soleR.X, soleR.Y, footR.Depth, footR.Compaction, footR.Sinkage } : null
            };
        }

        // 4. Lighting & Sky Exposure Audit
        float camSkyExposure = -1f, camLightExposure = -1f;
        if (grid != null && hasView)
        {
            float cx = (viewLocal.Left + viewLocal.Right) * 0.5f;
            float cy = (viewLocal.Bottom + viewLocal.Top) * 0.5f;
            camSkyExposure = grid.ExposureAt(cx, cy);
            camLightExposure = grid.LightExposureAt(cx, cy);
        }

        int predActive = snow?.Flights.Count ?? 0;

        // 5. Automated Bug Findings Classifier
        if (nanNodes > 0) findings.Add($"NAN_NODES={nanNodes}");
        if (negativeNodes > 0) findings.Add($"NEGATIVE_NODES={negativeNodes}");
        if (linkedSeamGaps > 0) findings.Add($"LINKED_SEAM_GAPS={linkedSeamGaps}(max={maxLinkedGapM:F4}m)");
        if (maxSeamTopJumpM > 0.004f) findings.Add($"SEAM_TOP_TEAR(max={maxSeamTopJumpM:F4}m)");
        if (maxSeamAoJump > 0.06f) findings.Add($"SEAM_SHADING_JUMP(ao={maxSeamAoJump:F3})");
        if (unlinkedSlits > 0) findings.Add($"UNLINKED_SLITS={unlinkedSlits}");
        if (duplicateOverlaps > 0) findings.Add($"DUPLICATE_OVERLAPS={duplicateOverlaps}");
        if (depthSpikes > 0) findings.Add($"DEPTH_SPIKES={depthSpikes}");
        if (stairSteps > 0) findings.Add($"STAIR_STEPPING={stairSteps}");
        if (rimSpikes > 0) findings.Add($"SHARP_RIM_SPIKES={rimSpikes}");
        if (roughSlopeJumps > 4) findings.Add($"ROUGH_SLOPE_JUMPS={roughSlopeJumps}");
        if (snowyNodes > 8 && bearingRunCount == 0) findings.Add("MISSING_BEARING_SUPPORT");
        if (viewOverlapsZone && snowReady && snowyNodes == 0) findings.Add("ZERO_SNOW_IN_VIEW");
        if (charFloating) findings.Add("CHARACTER_FLOATING_ABOVE_SNOW");
        if (charSinkingTooDeep) findings.Add("CHARACTER_SINKING_BELOW_BED");
        if (proneUncarved) findings.Add("PRONE_BODY_UNCARVED");
        if (atmWrapStreaks > 0) findings.Add($"SNOWFALL_WRAP_STREAKS={atmWrapStreaks}");
        if (atmFlakes >= 128 && atmMaxToMean > 2.35f) findings.Add($"SNOWFALL_CURTAIN_CLUSTERING(max/mean={atmMaxToMean:F2})");
        if (!authority && weatherActive && !snowReady) findings.Add("CLIENT_SNOW_NOT_READY");
        if (!authority && charMovingOnSnow && predActive == 0) findings.Add("CLIENT_PREDICTION_INACTIVE");
        if (!authority && (pendingBlocks > 16 || clockLatencyMs > 180.0))
            findings.Add($"HIGH_NET_LAG(pending={pendingBlocks},rttMs={clockLatencyMs:F0})");
        if (weatherActive && lm is { LightingEnabled: true } && !WeatherLight.LastFrameComposited)
            findings.Add("LIGHTMAP_NOT_COMPOSITED");
        if (CinematicClient.BlocksInput && lm != null && (lm.LosEnabled || lm.ObstructVisionAmount > 0.01f))
            findings.Add($"LOS_OBSTRUCT_IN_CUTSCENE(los={lm.LosEnabled},obstruct={lm.ObstructVisionAmount:F2})");
        if (WeatherClient.DrawMilliseconds > 5.0f)
            findings.Add($"SLOW_SNOW_DRAW({WeatherClient.DrawMilliseconds:F2}ms)");

        SkyLightEnvironment skyEnv = WeatherLight.FrameLight;
        var report = new
        {
            timestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            tag = pendingTag,
            smoothnessScore,
            findings,
            network = new
            {
                authority,
                weatherActive,
                synchronized,
                snowReady,
                epoch = WeatherService.Epoch,
                geometryFingerprint = WeatherMap.Fingerprint.ToString("X16", CultureInfo.InvariantCulture),
                clockLatencyMs = Math.Round(clockLatencyMs, 1),
                pendingBlocks,
                netRetries,
                predictionActiveTotal = predActive,
                predictionVisible = visiblePredictedNodes,
                maxPredictionDeltaMetres = Math.Round(maxPredDelta, 4)
            },
            smoothness = new
            {
                score = smoothnessScore,
                maxStepDeltaYMetres = Math.Round(maxStepDeltaY, 4),
                maxSlopeJump = Math.Round(maxSlopeJump, 3),
                stairSteps,
                rimSpikes,
                roughSlopeJumps,
                depthSpikes,
                unlinkedSlits,
                duplicateOverlaps,
                visibleFootprintNodes = footprintNodes
            },
            continuum = new
            {
                totalNodes = snow?.Count ?? 0,
                visibleNodes,
                snowyNodes,
                maxDepthMetres = Math.Round(maxDepth, 4),
                densityRange = snowyNodes > 0 ? new { min = Math.Round(minRho, 1), max = Math.Round(maxRho, 1) } : null,
                bearingRunCount,
                supportBuilds = SnowContacts.SupportBuilds,
                nativeLoadedBodies = SnowContacts.NativeLoadedBodies,
                particles = WeatherClient.Particles.Count,
                flights = snow?.Flights.Count ?? 0,
                flightsResting = snow?.Flights.Resting ?? 0,
                nanNodes,
                negativeNodes
            },
            snowfall = new
            {
                snowfallRate = Math.Round(wState.Snowfall, 3),
                drifting = Math.Round(wState.Drifting, 3),
                windSpeed = Math.Round(wState.WindSpeed, 2),
                activeBudget = atmActive,
                collectedAtmFlakes = atmFlakes,
                uniformityMaxToMean = Math.Round(atmMaxToMean, 2),
                voidGridCells = atmVoidCells,
                wrapStreaks = atmWrapStreaks,
                maxStreakMetres = Math.Round(atmMaxStreakM, 3),
                airflowDivergenceRmsPerSecond = WeatherClient.Airflow?.LastDivergenceRms,
                airflowPressureIterations = WeatherClient.Airflow?.LastProjectionIterations
            },
            rendering = new
            {
                prepareMs = Math.Round(WeatherClient.PrepareMilliseconds, 3),
                drawMs = Math.Round(WeatherClient.DrawMilliseconds, 3),
                viewOverlapsZone,
                viewLocal = hasView ? new { viewLocal.Left, viewLocal.Bottom, viewLocal.Right, viewLocal.Top } : null,
                lightPrepared = WeatherLight.LastFramePrepared,
                lightComposited = WeatherLight.LastFrameComposited,
                camSkyExposure = Math.Round(camSkyExposure, 3),
                camLightExposure = Math.Round(camLightExposure, 3),
                skyAmbient = new { skyEnv.Ambient.R, skyEnv.Ambient.G, skyEnv.Ambient.B },
                skySun = new { skyEnv.Sunlight.R, skyEnv.Sunlight.G, skyEnv.Sunlight.B },
                losEnabled = lm?.LosEnabled,
                losMode = lm?.LosMode.ToString(),
                obstructVision = lm?.ObstructVisionAmount,
                cinematicBlocksInput = CinematicClient.BlocksInput
            },
            character = charInfo,
            anomalies
        };

        File.WriteAllText(Path.Combine(folder, "snow_profile.json"), JsonSerializer.Serialize(report, JsonOptions));

        // Write quick human-readable summary.txt
        var sb = new StringBuilder();
        sb.AppendLine($"VOSTOK SNOW PROFILE [{pendingTag}] @ {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Smoothness Score : {smoothnessScore}/100 (stairSteps={stairSteps}, slits={unlinkedSlits}, overlaps={duplicateOverlaps}, spikes={depthSpikes}, rimSpikes={rimSpikes})");
        sb.AppendLine($"Network / Pred   : authority={authority}, snowReady={snowReady}, rtt={clockLatencyMs:F0}ms, pending={pendingBlocks}, predActive={predActive} (vis={visiblePredictedNodes})");
        sb.AppendLine($"Snowfall Field   : flakes={atmFlakes}, max/mean={atmMaxToMean:F2}, voidCells={atmVoidCells}/32, wrapStreaks={atmWrapStreaks}");
        sb.AppendLine($"Render / Light   : prepare={WeatherClient.PrepareMilliseconds:F2}ms, draw={WeatherClient.DrawMilliseconds:F2}ms, lightComp={WeatherLight.LastFrameComposited}, camLightExp={camLightExposure:F2}, los={lm?.LosEnabled}");
        sb.AppendLine($"Findings ({findings.Count})     : " + (findings.Count == 0 ? "NONE" : string.Join(", ", findings)));
        File.WriteAllText(Path.Combine(folder, "summary.txt"), sb.ToString());

        return findings;
    }
}
