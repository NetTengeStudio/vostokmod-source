using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VostokSnowVerify;

/// <summary>
/// Compact, zero-external-dependency C# isolated live Barotrauma verification runner & contact-sheet stitcher.
///
/// Safety guarantees:
///   1. 100% MUTED via env VOSTOK_DIAG_MUTE=1 (in-memory SoundManager category muting; NEVER modifies config_player.xml).
///   2. Isolated port (VOSTOK_DIAG_PORT=47927), isolated session JSON & capture paths under D:\_AgentArtifacts\runs\...
///   3. Tracks ONLY its own spawned child PID(s) and kills ONLY them in finally; NEVER touches user processes or saves.
///   4. Never tampers with ApprovedAssemblies or Barotrauma security; if LuaCs plugin approval is required, reports cleanly.
/// </summary>
internal static partial class LiveGameVerifier
{
    public static int Run(string gameRoot, string outDir, int timeoutSeconds = 120, bool attachOnly = false, int stopPidAfter = 0, bool fullAnim = false)
    {
        Directory.CreateDirectory(outDir);
        string sessionPath = Path.Combine(outDir, "diag_session.json");
        string capturesDir = Path.Combine(outDir, "captures");
        Directory.CreateDirectory(capturesDir);
        if (!attachOnly && File.Exists(sessionPath)) File.Delete(sessionPath);

        string clientExe = Path.Combine(gameRoot, "Barotrauma.exe");
        if (!attachOnly && !File.Exists(clientExe))
        {
            Console.Error.WriteLine($"[LIVE] Barotrauma.exe not found at {clientExe}");
            return 2;
        }

        const int diagPort = 47927;
        Process clientProc = null;
        Process serverProc = null;
        var summaryLog = new List<string>();
        void Log(string msg) { Console.WriteLine(msg); summaryLog.Add(msg); }
        void SendServer(string cmd)
        {
            if (serverProc == null || serverProc.HasExited) return;
            try { serverProc.StandardInput.WriteLine(cmd); serverProc.StandardInput.Flush(); } catch { }
        }

        try
        {
            // Spawn isolated local DedicatedServer (-simpleio) on port 27025 so we never collide with user's game/server,
            // wait until DedicatedServer finishes loading mods and starts listening, then launch Barotrauma.exe -connect!
            string serverExe = Path.Combine(gameRoot, "DedicatedServer.exe");
            bool serverReady = false;
            if (File.Exists(serverExe))
            {
                var srvPsi = new ProcessStartInfo
                {
                    FileName = serverExe,
                    Arguments = "-name VostokLiveTest -port 27015 -queryport 27016 -public False -nopassword -maxplayers 4 -simpleio",
                    WorkingDirectory = gameRoot,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                serverProc = Process.Start(srvPsi);
                if (serverProc != null)
                {
                    var srvLines = new List<string>();
                    string srvLogPath = Path.Combine(outDir, "server_stdout.log");
                    void OnSrvLine(string line)
                    {
                        if (string.IsNullOrEmpty(line)) return;
                        lock (srvLines)
                        {
                            srvLines.Add(line);
                            try { File.AppendAllText(srvLogPath, line + Environment.NewLine); } catch { }
                        }
                        if (line.Contains("Server started", StringComparison.OrdinalIgnoreCase))
                            serverReady = true;
                        if (line.Contains("Server started", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("joined", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("disconnect", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("reject", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("starting round", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Vostok", StringComparison.OrdinalIgnoreCase))
                            Log($"[LIVE-SRV] {line}");
                    }
                    serverProc.OutputDataReceived += (_, e) => OnSrvLine(e.Data);
                    serverProc.ErrorDataReceived += (_, e) => OnSrvLine(e.Data);
                    serverProc.BeginOutputReadLine();
                    serverProc.BeginErrorReadLine();
                    Log($"[LIVE] Spawned isolated DedicatedServer PID={serverProc.Id}, waiting for 'Server started'...");
                    var srvSw = Stopwatch.StartNew();
                    while (!serverReady && !serverProc.HasExited && srvSw.Elapsed.TotalSeconds < 60)
                    {
                        Thread.Sleep(400);
                    }
                    Log($"[LIVE] DedicatedServer ready={serverReady} (waited {srvSw.Elapsed.TotalSeconds:F1}s)");
                }
            }
            if (!attachOnly)
            {
                // Remove hidden .last_crash.xml in isolated folder so Barotrauma never stalls on CrashInfoScreen
                string lastCrash = Path.Combine(gameRoot, ".last_crash.xml");
                try { if (File.Exists(lastCrash)) File.Delete(lastCrash); } catch { }

                var psi = new ProcessStartInfo
                {
                    FileName = clientExe,
                    Arguments = "-skipintro",
                    WorkingDirectory = gameRoot,
                    UseShellExecute = false
                };
                psi.Environment["VOSTOK_DIAG"] = "1";
                psi.Environment["VOSTOK_DIAG_MUTE"] = "1";
                psi.Environment["VOSTOK_DIAG_PORT"] = diagPort.ToString(CultureInfo.InvariantCulture);
                psi.Environment["VOSTOK_DIAG_SESSION"] = sessionPath;
                psi.Environment["VOSTOK_DIAG_CAPTURES"] = capturesDir;

                Log($"[LIVE] Launching isolated muted Barotrauma.exe (port={diagPort}, captures={capturesDir})...");
                clientProc = Process.Start(psi);
                if (clientProc == null)
                {
                    Log("[LIVE] Failed to spawn Barotrauma.exe");
                    return 2;
                }
                Log($"[LIVE] Spawned isolated Barotrauma PID={clientProc.Id}");
            }
            else
            {
                Log($"[LIVE] Attaching to running muted Barotrauma session at {sessionPath}...");
            }

            // Wait for InEngineDiagHost session JSON (up to timeoutSeconds; gives user time to click Approve in UI if DLL hash changed)
            string token = null;
            int actualPort = diagPort;
            var sw = Stopwatch.StartNew();
            bool printedApprovalHint = false;
            while (sw.Elapsed.TotalSeconds < timeoutSeconds)
            {
                if (clientProc != null && clientProc.HasExited)
                {
                    Log($"[LIVE] Barotrauma exited prematurely with code {clientProc.ExitCode}");
                    return 3;
                }
                string activeSession = File.Exists(sessionPath)
                    ? sessionPath
                    : (attachOnly ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vostok", "diag_session.json") : sessionPath);
                if (File.Exists(activeSession))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(activeSession));
                        token = doc.RootElement.GetProperty("token").GetString();
                        actualPort = doc.RootElement.GetProperty("port").GetInt32();
                        bool muted = doc.RootElement.TryGetProperty("muted", out var mp) && mp.GetBoolean();
                        Log($"[LIVE] Connected to InEngineDiagHost 127.0.0.1:{actualPort} (muted={muted}, elapsed={sw.Elapsed.TotalSeconds:F1}s)");
                        break;
                    }
                    catch { }
                }
                if (!printedApprovalHint && sw.Elapsed.TotalSeconds >= 18)
                {
                    printedApprovalHint = true;
                    Log("[LIVE] Still waiting for InEngineDiagHost... If Barotrauma is showing the Plugin Approval dialog for the rebuilt VostokModClient.dll, click Approve in the Barotrauma window!");
                }
                Thread.Sleep(500);
            }

            if (string.IsNullOrEmpty(token))
            {
                Log($"[LIVE] BLOCKED: InEngineDiagHost did not come up within {timeoutSeconds}s.");
                return 4;
            }

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{actualPort}"), Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            JsonElement Call(string endpoint, object body = null)
            {
                string json = body == null ? "{}" : JsonSerializer.Serialize(body);
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    try
                    {
                        using var content = new StringContent(json, Encoding.UTF8, "application/json");
                        HttpResponseMessage resp = http.PostAsync(endpoint, content).GetAwaiter().GetResult();
                        string text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (!resp.IsSuccessStatusCode)
                            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode} on {endpoint}: {text}");
                        return JsonDocument.Parse(text).RootElement.Clone();
                    }
                    catch (HttpRequestException) when (attempt < 5)
                    {
                        Thread.Sleep(1000);
                        // Refresh token/port in case LuaCs reloaded VostokModClient while joining server
                        if (File.Exists(sessionPath))
                        {
                            try
                            {
                                using var doc = JsonDocument.Parse(File.ReadAllText(sessionPath));
                                string newTok = doc.RootElement.GetProperty("token").GetString();
                                if (!string.IsNullOrEmpty(newTok))
                                    http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", newTok);
                            }
                            catch { }
                        }
                    }
                }
                throw new InvalidOperationException($"Failed HTTP call to {endpoint}");
            }

            JsonElement st0 = Call("/status");
            Log($"[LIVE] Initial status: screen={st0.GetProperty("screen").GetString()} inRound={st0.GetProperty("inRound").GetBoolean()} muted={st0.GetProperty("muted").GetBoolean()}");

            // Wait until Barotrauma finishes loading into MainMenuScreen (or GameScreen) before starting a round!
            for (int w = 0; w < 90; w++)
            {
                string scr = st0.GetProperty("screen").GetString() ?? "none";
                if (scr != "none" || st0.GetProperty("inRound").GetBoolean())
                {
                    Log($"[LIVE] Barotrauma ready at screen={scr} (waited {w * 0.5:F1}s)");
                    break;
                }
                Thread.Sleep(500);
                st0 = Call("/status");
            }
            Thread.Sleep(1200);

            // Join isolated local DedicatedServer via startlocalmptestsession 1 (waitKeyHit=false, real MP sync!)
            if (!st0.GetProperty("inRound").GetBoolean())
            {
                string scrNow = st0.GetProperty("screen").GetString() ?? "none";
                if (scrNow == "MainMenuScreen" || scrNow == "CrashInfoScreen")
                {
                    Log($"[LIVE] Joining isolated DedicatedServer via startlocalmptestsession 1 (from {scrNow})...");
                    Call("/scenario/run", new { action = "console", args = "startlocalmptestsession 1" });
                    for (int w = 0; w < 80; w++)
                    {
                        Thread.Sleep(500);
                        try { st0 = Call("/status"); } catch { continue; }
                        scrNow = st0.GetProperty("screen").GetString() ?? "none";
                        if (scrNow == "NetLobbyScreen" || scrNow == "GameScreen" || st0.GetProperty("inRound").GetBoolean())
                        {
                            Log($"[LIVE] Reached {scrNow} (waited {w * 0.5:F1}s)");
                            break;
                        }
                    }
                }
                if (scrNow == "NetLobbyScreen")
                {
                    Log("[LIVE] Selecting ВОСТОК-10 and starting round via DedicatedServer stdin...");
                    SendServer("sub \"ВОСТОК-10\"");
                    Thread.Sleep(700);
                    SendServer("start");
                    Thread.Sleep(700);
                    try { Call("/scenario/run", new { action = "console", args = "sub \"ВОСТОК-10\"" }); } catch { }
                    Thread.Sleep(500);
                    try { Call("/scenario/run", new { action = "console", args = "start" }); } catch { }
                }
                for (int w = 0; w < 120; w++)
                {
                    Thread.Sleep(600);
                    JsonElement st;
                    try { st = Call("/status"); }
                    catch { continue; }
                    string scr = st.GetProperty("screen").GetString() ?? "";
                    bool inR = st.GetProperty("inRound").GetBoolean();
                    bool sRdy = st.GetProperty("snowReady").GetBoolean();
                    int sNodes = st.GetProperty("snowNodes").GetInt32();
                    float dMs = st.GetProperty("weatherDrawMs").GetSingle();
                    if (w % 6 == 0)
                        Log($"[LIVE] Waiting round/draw: screen={scr} inRound={inR} snowReady={sRdy} nodes={sNodes} drawMs={dMs:F3}");
                    if (inR && sRdy && sNodes > 0 && scr == "GameScreen" && dMs > 0.0001f)
                    {
                        Log($"[LIVE] Round ready: sub={st.GetProperty("submarine").GetString()} authority={st.GetProperty("authority").GetBoolean()} fieldSynced={st.GetProperty("fieldSynced").GetBoolean()} chains={st.GetProperty("topoChains").GetInt32()} nodes={sNodes} drawMs={dMs:F3}");
                        break;
                    }
                }
                Thread.Sleep(1200);
            }

            // Skip any opening cinematic, enable server cheats/godmode, and set bright polar noon daylight (equinox so 00:00 is real dark night!)
            try { Call("/scenario/run", new { action = "skip_cinematic" }); } catch { }
            SendServer("enablecheats");
            SendServer("godmode");
            try { Call("/scenario/run", new { action = "console", args = "enablecheats" }); } catch { }
            try { Call("/scenario/run", new { action = "console", args = "godmode" }); } catch { }
            SendServer("weather time 12:00 0");
            SendServer("weather set Clear 0");
            try { Call("/scenario/run", new { action = "console", args = "weather time 12:00 0" }); } catch { }
            Thread.Sleep(350);
            try { Call("/scenario/run", new { action = "console", args = "weather set Clear 0" }); } catch { }
            Thread.Sleep(350);
            try { Call("/scenario/run", new { action = "unpause" }); } catch { }
            Thread.Sleep(900);

            // Inspect world to find controlled player and resolve exact ВОСТОК-10 WeatherMap->World offset
            JsonElement world0 = Call("/inspect/world").GetProperty("world");
            var chars = world0.GetProperty("characters");
            JsonElement c0 = default;
            bool hasChar = false;
            for (int i = 0; i < chars.GetArrayLength(); i++)
            {
                bool isCtrl = chars[i].TryGetProperty("controlled", out var ct) && ct.ValueKind == JsonValueKind.True;
                if (!hasChar || isCtrl)
                {
                    c0 = chars[i];
                    hasChar = true;
                    if (isCtrl) break;
                }
            }
            float charWorldX = 0f, charWorldY = 0f, charLocalX = 474f, charLocalY = 731f;
            bool charIndoors = true;
            if (hasChar)
            {
                charWorldX = c0.GetProperty("worldX").GetSingle();
                charWorldY = c0.GetProperty("worldY").GetSingle();
                charLocalX = c0.GetProperty("x").GetSingle();
                charLocalY = c0.GetProperty("y").GetSingle();
                charIndoors = c0.GetProperty("indoors").GetBoolean();
                Log($"[LIVE] Player initial pos=({charWorldX:F0},{charWorldY:F0}) local=({charLocalX:F2},{charLocalY:F2}) indoors={charIndoors}");
            }

            float frameX = charWorldX - charLocalX * 100f;
            float frameY = charWorldY - charLocalY * 100f;
            Log($"[LIVE] Resolved ВОСТОК-10 WeatherMap frame offset: ({frameX:F1}, {frameY:F1})");

            // Discover real outdoor snowy deck near Dome A (local X ~ 420..440, Y ~ charLocalY) via /inspect/world
            float deckLocalX = 424.0f, deckLocalY = charLocalY;
            Call("/camera", new { mode = "free", x = frameX + 430.0f * 100f, y = frameY + (charLocalY + 1.5f) * 100f, zoom = 0.85f });
            Thread.Sleep(350);
            JsonElement wDome = Call("/inspect/world", new { left = 418f, bottom = charLocalY - 4f, right = 442f, top = charLocalY + 8f }).GetProperty("world");
            JsonElement samples = wDome.GetProperty("snowSamples");
            Log($"[LIVE] Outdoor deck snow scan found {samples.GetArrayLength()} samples near x=418..442");
            bool foundDeck = false;
            for (int i = 0; i < samples.GetArrayLength(); i++)
            {
                float sx = samples[i].GetProperty("x").GetSingle();
                float sy = samples[i].GetProperty("y").GetSingle();
                float sh = samples[i].GetProperty("hBack").GetSingle();
                if (sh > 0.14f && sx >= 422f && sx <= 432f)
                {
                    deckLocalX = sx;
                    deckLocalY = sy;
                    foundDeck = true;
                    break;
                }
            }
            Log($"[LIVE] Selected outdoor deck spot: found={foundDeck} local=({deckLocalX:F2},{deckLocalY:F2})");

            if (!fullAnim)
            {
                // Capture Dome A roof & drifts (daylight clear) + topo overlay
                Call("/camera", new { mode = "free", x = frameX + 448.0f * 100f, y = frameY + (deckLocalY + 3.8f) * 100f, zoom = 1.45f });
                Thread.Sleep(400);
                JsonElement fDome = Call("/capture/frame", new { tag = "00_dome_a_day", fullStages = false });
                Log($"[LIVE] Dome A frame: {fDome.GetProperty("framePng").GetString()}");

                try { Call("/scenario/run", new { action = "debug_overlay", mode = "topo" }); } catch { }
                Thread.Sleep(250);
                JsonElement fDomeTopo = Call("/capture/frame", new { tag = "00b_dome_a_topo", fullStages = false });
                Log($"[LIVE] Dome A topo frame: {fDomeTopo.GetProperty("framePng").GetString()}");
                try { Call("/scenario/run", new { action = "debug_overlay", mode = "off" }); } catch { }

                // Capture Mountain Slope (scan around x=-165..-105 relative to charLocalY where real ВОСТОК-10 terrain rises)
                JsonElement wSlope = Call("/inspect/world", new { left = -165f, bottom = charLocalY - 10f, right = -105f, top = charLocalY + 45f }).GetProperty("world");
                JsonElement slopeSamples = wSlope.GetProperty("snowSamples");
                if (slopeSamples.GetArrayLength() > 0)
                {
                    var mid = slopeSamples[slopeSamples.GetArrayLength() / 2];
                    float mx = mid.GetProperty("x").GetSingle();
                    float my = mid.GetProperty("y").GetSingle();
                    Call("/camera", new { mode = "free", x = frameX + mx * 100f, y = frameY + (my + 2.0f) * 100f, zoom = 1.15f });
                    Thread.Sleep(400);
                    JsonElement fSlope = Call("/capture/frame", new { tag = "00c_mountain_slope", fullStages = false });
                    Log($"[LIVE] Mountain slope frame ({mx:F1},{my:F1}): {fSlope.GetProperty("framePng").GetString()}");
                }
            }

            // Teleport player onto real outdoor snowy deck (or directly onto the 1.6m drift crest in fullAnim mode for face-forward descent!)
            if (hasChar)
            {
                float targetWX = frameX + (fullAnim ? 438.3f : (deckLocalX + 1.0f)) * 100f;
                float targetWY = frameY + (fullAnim ? (deckLocalY + 2.85f) : (deckLocalY + 1.45f)) * 100f;
                Call("/camera", new { mode = "free", x = targetWX, y = targetWY, zoom = 1.6f });
                Thread.Sleep(250);
                Call("/scenario/run", new { action = "console", args = "teleport" });
                Thread.Sleep(600);

                // Calibrate cursor offset: if client cursor wasn't at screen center, shift camera by (target - actual) and teleport once more!
                JsonElement wProbe = Call("/inspect/world").GetProperty("world");
                var chProbe = wProbe.GetProperty("characters");
                for (int i = 0; i < chProbe.GetArrayLength(); i++)
                {
                    if (chProbe[i].TryGetProperty("controlled", out var ct) && ct.ValueKind == JsonValueKind.True)
                    {
                        float ax = chProbe[i].GetProperty("worldX").GetSingle();
                        float ay = chProbe[i].GetProperty("worldY").GetSingle();
                        bool ind = chProbe[i].GetProperty("indoors").GetBoolean();
                        Log($"[LIVE] Teleport pass 1: local=({chProbe[i].GetProperty("x").GetSingle():F2},{chProbe[i].GetProperty("y").GetSingle():F2}) world=({ax:F0},{ay:F0}) target=({targetWX:F0},{targetWY:F0}) indoors={ind}");
                        if (ind || MathF.Abs(ax - targetWX) > 120f || MathF.Abs(ay - targetWY) > 120f)
                        {
                            float corrCamX = targetWX + (targetWX - ax);
                            float corrCamY = targetWY + (targetWY - ay);
                            Call("/camera", new { mode = "free", x = corrCamX, y = corrCamY, zoom = 1.6f });
                            Thread.Sleep(250);
                            Call("/scenario/run", new { action = "console", args = "teleport" });
                            Thread.Sleep(800);
                        }
                        break;
                    }
                }
                JsonElement wAfter = Call("/inspect/world").GetProperty("world");
                var chAfter = wAfter.GetProperty("characters");
                for (int i = 0; i < chAfter.GetArrayLength(); i++)
                {
                    if (chAfter[i].TryGetProperty("controlled", out var ct) && ct.ValueKind == JsonValueKind.True)
                    {
                        Log($"[LIVE] Post-teleport player: local=({chAfter[i].GetProperty("x").GetSingle():F2},{chAfter[i].GetProperty("y").GetSingle():F2}) world=({chAfter[i].GetProperty("worldX").GetSingle():F0},{chAfter[i].GetProperty("worldY").GetSingle():F0}) indoors={chAfter[i].GetProperty("indoors").GetBoolean()} ragdolled={chAfter[i].GetProperty("ragdolled").GetBoolean()}");
                        break;
                    }
                }
            }

            if (fullAnim)
            {
                Log("[LIVE] === FULL FACE-FORWARD DESCENT & WALK CAPTURE MODE ===");
                try { Call("/scenario/run", new { action = "skip_cinematic" }); } catch { }
                Thread.Sleep(550); // Let character settle cleanly onto the 1.6m drift summit

                // 1. Face-forward descent from the 1.6m snowdrift summit down onto the 26cm deck (Dir=-1, moving LEFT!)
                Call("/camera", new { mode = "follow_player", x = 0f, y = -28f, zoom = 2.15f });
                Thread.Sleep(200);
                Log("[LIVE] Anim 1: Face-Forward 1.6m Snowdrift Descent (24f @ stride=3)...");
                Call("/scenario/run", new { action = "character_move", left = true, right = false, run = false, seconds = 2.6f });
                JsonElement aDesc = Call("/capture/sequence", new { tag = "anim_01_drift_descent_fwd", frames = 24, stride = 3, fullStages = false });
                StitchContactSheet(aDesc, Path.Combine(outDir, "sheet_anim_01_drift_descent_fwd.png"), cols: 6);
                SaveBootMacroSheet(aDesc, Path.Combine(outDir, "macro_boot_01_drift_descent_fwd.png"));

                // 2. Face-forward close-up walk & run on 26cm snowpack (Dir=-1, moving LEFT!)
                try { Call("/scenario/run", new { action = "skip_cinematic" }); } catch { }
                Call("/camera", new { mode = "follow_player", x = 0f, y = -38f, zoom = 2.55f });
                Thread.Sleep(150);
                Log("[LIVE] Anim 2: Face-Forward Close-Up Run on 26cm Snowpack (24f @ stride=3)...");
                Call("/scenario/run", new { action = "character_move", left = true, right = false, run = true, seconds = 2.2f });
                JsonElement aWalkFwd = Call("/capture/sequence", new { tag = "anim_02_flat_run_fwd", frames = 24, stride = 3, fullStages = false });
                StitchContactSheet(aWalkFwd, Path.Combine(outDir, "sheet_anim_02_flat_run_fwd.png"), cols: 6);
                SaveBootMacroSheet(aWalkFwd, Path.Combine(outDir, "macro_boot_02_flat_run_fwd.png"));

                JsonElement stF = Call("/status");
                JsonElement auF = Call("/audit");
                File.WriteAllText(Path.Combine(outDir, "live_status.json"), stF.ToString());
                File.WriteAllText(Path.Combine(outDir, "live_audit.json"), auF.ToString());
                Log($"[LIVE] FULL ANIM COMPLETE: drawMs={stF.GetProperty("weatherDrawMs").GetSingle():F2} supportBuilds={stF.GetProperty("supportBuilds").GetInt64()}");
                File.WriteAllLines(Path.Combine(outDir, "live_log.txt"), summaryLog);
                return 0;
            }

            // Lock close-up follow camera on player (zoom 2.15) so boots, snow pockets & particles are crystal clear
            Call("/camera", new { mode = "follow_player", x = 0f, y = -28f, zoom = 2.15f });
            Thread.Sleep(350);

            // Scenario 1: Daylight walk sequence (6 frames, stitched contact sheet)
            Log("[LIVE] Scenario 1: Daylight Walk sequence...");
            Call("/scenario/run", new { action = "character_move", right = true, run = false, seconds = 2.2f });
            JsonElement seqWalk = Call("/capture/sequence", new { tag = "01_walk_day", frames = 6, stride = 12, fullStages = false });
            StitchContactSheet(seqWalk, Path.Combine(outDir, "sheet_01_walk_day.png"), cols: 3);
            Thread.Sleep(400);

            // Scenario 2: Running sequence + MLS-MPM crumbs & flat undisturbed bridges
            Log("[LIVE] Scenario 2: Running sequence...");
            Call("/scenario/run", new { action = "character_move", right = true, run = true, seconds = 2.2f });
            JsonElement seqRun = Call("/capture/sequence", new { tag = "02_run_day", frames = 6, stride = 10, fullStages = false });
            StitchContactSheet(seqRun, Path.Combine(outDir, "sheet_02_run_day.png"), cols: 3);
            Thread.Sleep(400);

            // High-zoom close-up on freshly trampled boot footprints & undisturbed snow bridges
            Call("/camera", new { mode = "follow_player", x = -110f, y = -45f, zoom = 2.65f });
            Thread.Sleep(300);
            JsonElement fFoot = Call("/capture/frame", new { tag = "02b_closeup_footprints", fullStages = false });
            Log($"[LIVE] Closeup footprints frame: {fFoot.GetProperty("framePng").GetString()}");

            // Scenario 3: Jump & landing impact
            Call("/camera", new { mode = "follow_player", x = 0f, y = -25f, zoom = 2.05f });
            Thread.Sleep(250);
            Log("[LIVE] Scenario 3: Jump & landing...");
            Call("/scenario/run", new { action = "character_move", left = true, run = true, jump = true, seconds = 0.40f });
            JsonElement seqJump = Call("/capture/sequence", new { tag = "03_jump_land", frames = 6, stride = 8, fullStages = false });
            StitchContactSheet(seqJump, Path.Combine(outDir, "sheet_03_jump_land.png"), cols: 3);
            Thread.Sleep(500);

            // Scenario 4: Walk onto the real leeward airlock snowdrift (x=435..439.6) + physics/contacts debug overlay
            Log("[LIVE] Scenario 4: Deep drift climb (x=435..439.6, verifying zero seam V-crack & zero wall drop) + physics & contacts debug overlay...");
            Call("/camera", new { mode = "free", x = frameX + 437.8f * 100f, y = frameY + (deckLocalY + 1.5f) * 100f, zoom = 1.65f });
            Thread.Sleep(350);
            JsonElement fSeamFixed = Call("/capture/frame", new { tag = "04a_seam_drift_check", fullStages = false });
            Log($"[LIVE] Seam/drift check frame: {fSeamFixed.GetProperty("framePng").GetString()}");

            Call("/camera", new { mode = "follow_player", x = 80f, y = 10f, zoom = 1.65f });
            try { Call("/scenario/run", new { action = "debug_overlay", mode = "physics" }); } catch { }
            try { Call("/scenario/run", new { action = "debug_overlay", mode = "contacts" }); } catch { }
            Call("/scenario/run", new { action = "character_move", right = true, run = true, seconds = 2.8f });
            JsonElement seqDrift = Call("/capture/sequence", new { tag = "04_drift_climb_debug", frames = 6, stride = 14, fullStages = false });
            StitchContactSheet(seqDrift, Path.Combine(outDir, "sheet_04_drift_climb_debug.png"), cols: 3);
            try { Call("/scenario/run", new { action = "debug_overlay", mode = "off" }); } catch { }
            Thread.Sleep(250);
            JsonElement fDriftClean = Call("/capture/frame", new { tag = "04b_drift_clean", fullStages = false });
            Log($"[LIVE] Clean drift frame: {fDriftClean.GetProperty("framePng").GetString()}");

            // Scenario 5: Polar Night (00:00 real darkness!) with real flashlight/lantern cone on snow + Blizzard lighting check
            Log("[LIVE] Scenario 5: Polar Night lighting + Blizzard check...");
            Call("/camera", new { mode = "follow_player", x = 0f, y = -28f, zoom = 2.0f });
            SendServer("weather season polar_night");
            SendServer("weather time 00:00 0");
            SendServer("weather set Clear 0");
            try { Call("/scenario/run", new { action = "console", args = "weather season polar_night" }); } catch { }
            Thread.Sleep(350);
            try { Call("/scenario/run", new { action = "console", args = "weather time 00:00 0" }); } catch { }
            Thread.Sleep(350);
            try { Call("/scenario/run", new { action = "console", args = "weather set Clear 0" }); } catch { }
            Thread.Sleep(350);
            try { Call("/scenario/run", new { action = "console", args = "spawnitem flashlight inventory" }); } catch { }
            try { Call("/scenario/run", new { action = "console", args = "spawnitem lantern cursor" }); } catch { }
            Thread.Sleep(1100);
            JsonElement fNightLight = Call("/capture/frame", new { tag = "05a_night_light", fullStages = false });
            Log($"[LIVE] Night light frame: {fNightLight.GetProperty("framePng").GetString()}");

            SendServer("weather set Blizzard 0");
            try { Call("/scenario/run", new { action = "console", args = "weather set Blizzard 0" }); } catch { }
            Thread.Sleep(1100);
            JsonElement fNight = Call("/capture/frame", new { tag = "05b_night_blizzard", fullStages = true });
            Log($"[LIVE] Night blizzard frame: {fNight.GetProperty("framePng").GetString()} auditErrors={fNight.GetProperty("auditErrors").GetInt32()}");

            // Also snap a close-up of the worst audit spike (if any) in daylight so we can visually inspect it!
            JsonElement auditPre = Call("/audit");
            if (auditPre.TryGetProperty("report", out var repEl) && repEl.TryGetProperty("Metrics", out var metEl) && metEl.TryGetProperty("snow_worst_spike_x", out var spX))
            {
                float worstX = spX.GetSingle();
                SendServer("weather season equinox");
                SendServer("weather time 12:00 0");
                SendServer("weather set Clear 0");
                try { Call("/scenario/run", new { action = "console", args = "weather season equinox" }); } catch { }
                Thread.Sleep(350);
                try { Call("/scenario/run", new { action = "console", args = "weather time 12:00 0" }); } catch { }
                Thread.Sleep(350);
                try { Call("/scenario/run", new { action = "console", args = "weather set Clear 0" }); } catch { }
                Call("/camera", new { mode = "free", x = frameX + worstX * 100f, y = frameY + (deckLocalY + 1.5f) * 100f, zoom = 2.0f });
                Thread.Sleep(550);
                JsonElement fSpike = Call("/capture/frame", new { tag = "06_worst_spike_diag", fullStages = false });
                Log($"[LIVE] Worst spike ({worstX:F2}m) frame: {fSpike.GetProperty("framePng").GetString()}");
            }

            // Final status & audit
            JsonElement stFinal = Call("/status");
            JsonElement auditFinal = Call("/audit");
            File.WriteAllText(Path.Combine(outDir, "live_status.json"), stFinal.ToString());
            File.WriteAllText(Path.Combine(outDir, "live_audit.json"), auditFinal.ToString());
            Log($"[LIVE] Final status: drawMs={stFinal.GetProperty("weatherDrawMs").GetSingle():F2} prepMs={stFinal.GetProperty("weatherPrepareMs").GetSingle():F2} contactParticles={stFinal.GetProperty("contactParticlesEnabled").GetBoolean()} supportBuilds={stFinal.GetProperty("supportBuilds").GetInt64()} gcGen0={stFinal.GetProperty("gcGen0").GetInt32()}");
            Log("[LIVE] COMPLETE.");
            File.WriteAllLines(Path.Combine(outDir, "live_log.txt"), summaryLog);
            return 0;
        }
        catch (Exception ex)
        {
            Log($"[LIVE] ERROR: {ex}");
            File.WriteAllLines(Path.Combine(outDir, "live_log.txt"), summaryLog);
            return 5;
        }
        finally
        {
            // Terminate ONLY our own spawned child process PID(s)!
            if (serverProc != null)
            {
                try
                {
                    if (!serverProc.HasExited)
                    {
                        Console.WriteLine($"[LIVE] Stopping isolated DedicatedServer PID={serverProc.Id}...");
                        serverProc.Kill(entireProcessTree: true);
                        serverProc.WaitForExit(4000);
                    }
                }
                catch { }
                finally { serverProc.Dispose(); }
            }
            if (clientProc != null)
            {
                try
                {
                    if (!clientProc.HasExited)
                    {
                        Console.WriteLine($"[LIVE] Stopping isolated Barotrauma PID={clientProc.Id}...");
                        clientProc.Kill(entireProcessTree: true);
                        clientProc.WaitForExit(5000);
                    }
                }
                catch { }
                finally { clientProc.Dispose(); }
            }
            else if (stopPidAfter > 0)
            {
                try
                {
                    using Process p = Process.GetProcessById(stopPidAfter);
                    if (!p.HasExited)
                    {
                        Console.WriteLine($"[LIVE] Stopping approved isolated Barotrauma PID={stopPidAfter}...");
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(5000);
                    }
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// Stitches captured PNG frames from /capture/sequence into a single clean downsampled contact-sheet PNG
    /// using pure C# PngCodec + PngWriter (zero external Python or image dependencies).
    /// </summary>
    public static void StitchContactSheet(JsonElement seqResult, string outPngPath, int cols = 3)
    {
        if (!seqResult.TryGetProperty("files", out var filesEl) || filesEl.GetArrayLength() == 0) return;
        var paths = new List<string>();
        foreach (var el in filesEl.EnumerateArray())
        {
            string p = el.GetString();
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) paths.Add(p);
        }
        if (paths.Count == 0) return;

        var tiles = new List<(int w, int h, byte[] rgba)>(paths.Count);
        foreach (string p in paths)
            tiles.Add(PngCodec.ReadRgbaPng(p));

        int srcW = tiles[0].w, srcH = tiles[0].h;
        int tileW = Math.Min(640, srcW);
        int tileH = Math.Max(1, (int)MathF.Round(srcH * (tileW / (float)srcW)));
        int rows = (tiles.Count + cols - 1) / cols;
        int pad = 6;
        int outW = cols * tileW + (cols + 1) * pad;
        int outH = rows * tileH + (rows + 1) * pad;
        byte[] sheet = new byte[outW * outH * 4];
        for (int i = 0; i < sheet.Length; i += 4)
        {
            sheet[i] = 14; sheet[i + 1] = 18; sheet[i + 2] = 24; sheet[i + 3] = 255;
        }

        for (int idx = 0; idx < tiles.Count; idx++)
        {
            int c = idx % cols;
            int r = idx / cols;
            int ox = pad + c * (tileW + pad);
            int oy = pad + r * (tileH + pad);
            var (sw, sh, src) = tiles[idx];
            for (int y = 0; y < tileH; y++)
            {
                int sy = Math.Clamp((int)((y + 0.5f) * sh / tileH), 0, sh - 1);
                int dstRow = (oy + y) * outW;
                int srcRow = sy * sw;
                for (int x = 0; x < tileW; x++)
                {
                    int sx = Math.Clamp((int)((x + 0.5f) * sw / tileW), 0, sw - 1);
                    int d = (dstRow + ox + x) * 4;
                    int s = (srcRow + sx) * 4;
                    sheet[d] = src[s];
                    sheet[d + 1] = src[s + 1];
                    sheet[d + 2] = src[s + 2];
                    sheet[d + 3] = 255;
                }
            }
        }
        PngWriter.SaveRgba(outPngPath, outW, outH, sheet);
        Console.WriteLine($"[LIVE] Contact sheet saved -> {outPngPath} ({tiles.Count} frames, {outW}x{outH})");
    }

    /// <summary>
    /// Extracts 6 evenly-spaced 2.5x enlarged macro crops centered on the character's boots/snow contact zone
    /// so boot occlusion, footprint depressions, and floating crumbs are audited at pixel resolution on every live run.
    /// </summary>
    public static void SaveBootMacroSheet(JsonElement seqResult, string outPngPath)
    {
        if (!seqResult.TryGetProperty("files", out var filesEl) || filesEl.GetArrayLength() == 0) return;
        var allPaths = new List<string>();
        foreach (var el in filesEl.EnumerateArray())
        {
            string p = el.GetString();
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) allPaths.Add(p);
        }
        if (allPaths.Count == 0) return;

        int picks = Math.Min(6, allPaths.Count);
        var chosen = new List<(int w, int h, byte[] rgba)>(picks);
        for (int i = 0; i < picks; i++)
        {
            int idx = picks == 1 ? 0 : (int)MathF.Round(i * (allPaths.Count - 1f) / (picks - 1f));
            chosen.Add(PngCodec.ReadRgbaPng(allPaths[idx]));
        }

        const int cols = 3, rows = 2;
        const int cropW = 360, cropH = 260;
        const int tileW = 720, tileH = 520; // 2x nearest-crisp pixel inspection!
        const int pad = 6;
        int outW = cols * tileW + (cols + 1) * pad;
        int outH = rows * tileH + (rows + 1) * pad;
        byte[] sheet = new byte[outW * outH * 4];
        for (int i = 0; i < sheet.Length; i += 4)
        {
            sheet[i] = 14; sheet[i + 1] = 18; sheet[i + 2] = 24; sheet[i + 3] = 255;
        }

        for (int idx = 0; idx < chosen.Count; idx++)
        {
            var (sw, sh, src) = chosen[idx];
            // Auto-locate the dark character boots/legs centroid in the central frame band so every 2x macro crop
            // stays dead-center on the snow/boot contact zone even when camera lead shifts!
            double sumX = 0, sumY = 0, sumW = 0;
            int yMinScan = (int)(sh * 0.25f), yMaxScan = (int)(sh * 0.85f);
            int xMinScan = (int)(sw * 0.12f), xMaxScan = (int)(sw * 0.88f);
            for (int y = yMinScan; y < yMaxScan; y += 2)
            {
                int row = y * sw;
                for (int x = xMinScan; x < xMaxScan; x += 2)
                {
                    int p = (row + x) * 4;
                    int luma = (src[p] * 3 + src[p + 1] * 6 + src[p + 2]) / 10;
                    // Character uniform/boots have low luma (5..55) while sky is ~100..130 and snow is >165;
                    // exclude solid black deck/building slabs (luma < 4)
                    if (luma >= 4 && luma <= 52)
                    {
                        double w = y > sh * 0.45 ? 1.5 : 0.7;
                        sumX += x * w;
                        sumY += y * w;
                        sumW += w;
                    }
                }
            }
            int cx = sumW > 30 ? (int)(sumX / sumW) : (int)(sw * 0.50f);
            int cy = sumW > 30 ? (int)(sumY / sumW) + 32 : (int)(sh * 0.58f);
            cx = Math.Clamp(cx, cropW / 2, sw - cropW / 2);
            cy = Math.Clamp(cy, cropH / 2, sh - cropH / 2);
            int sx0 = cx - cropW / 2;
            int sy0 = cy - cropH / 2;
            int ox = pad + (idx % cols) * (tileW + pad);
            int oy = pad + (idx / cols) * (tileH + pad);
            for (int y = 0; y < tileH; y++)
            {
                int sy = Math.Clamp(sy0 + y / 2, 0, sh - 1);
                int dstRow = (oy + y) * outW;
                int srcRow = sy * sw;
                for (int x = 0; x < tileW; x++)
                {
                    int sx = Math.Clamp(sx0 + x / 2, 0, sw - 1);
                    int d = (dstRow + ox + x) * 4;
                    int s = (srcRow + sx) * 4;
                    sheet[d] = src[s];
                    sheet[d + 1] = src[s + 1];
                    sheet[d + 2] = src[s + 2];
                    sheet[d + 3] = 255;
                }
            }
        }
        PngWriter.SaveRgba(outPngPath, outW, outH, sheet);
        Console.WriteLine($"[LIVE] 2x Boot macro sheet saved -> {outPngPath} ({chosen.Count} crops, {outW}x{outH})");
    }

    private static void StitchPathList(JsonElement seqResult, string propName, string outPngPath, int cols)
    {
        if (!seqResult.TryGetProperty(propName, out var filesEl) || filesEl.GetArrayLength() == 0) return;
        var paths = new List<string>();
        foreach (var el in filesEl.EnumerateArray())
        {
            string p = el.GetString();
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) paths.Add(p);
        }
        if (paths.Count == 0) return;

        var tiles = new List<(int w, int h, byte[] rgba)>(paths.Count);
        foreach (string p in paths) tiles.Add(PngCodec.ReadRgbaPng(p));

        int srcW = tiles[0].w, srcH = tiles[0].h;
        int tileW = Math.Min(480, srcW);
        int tileH = Math.Max(1, (int)MathF.Round(srcH * (tileW / (float)srcW)));
        int rows = (tiles.Count + cols - 1) / cols;
        int pad = 4;
        int outW = cols * tileW + (cols + 1) * pad;
        int outH = rows * tileH + (rows + 1) * pad;
        byte[] sheet = new byte[outW * outH * 4];
        for (int i = 0; i < sheet.Length; i += 4)
        {
            sheet[i] = 12; sheet[i + 1] = 16; sheet[i + 2] = 22; sheet[i + 3] = 255;
        }
        for (int idx = 0; idx < tiles.Count; idx++)
        {
            int c = idx % cols, r = idx / cols;
            int ox = pad + c * (tileW + pad), oy = pad + r * (tileH + pad);
            var (sw, sh, src) = tiles[idx];
            for (int y = 0; y < tileH; y++)
            {
                int sy = Math.Clamp((int)((y + 0.5f) * sh / tileH), 0, sh - 1);
                int dstRow = (oy + y) * outW;
                int srcRow = sy * sw;
                for (int x = 0; x < tileW; x++)
                {
                    int sx = Math.Clamp((int)((x + 0.5f) * sw / tileW), 0, sw - 1);
                    int d = (dstRow + ox + x) * 4, s = (srcRow + sx) * 4;
                    sheet[d] = src[s]; sheet[d + 1] = src[s + 1]; sheet[d + 2] = src[s + 2]; sheet[d + 3] = 255;
                }
            }
        }
        PngWriter.SaveRgba(outPngPath, outW, outH, sheet);
    }

    /// <summary>
    /// Stage 1 ("Bare Core") isolated unpaused MP capture harness on ВОСТОК-10.
    /// Captures synchronous clean + overlay + 4x macro clean + 4x macro Pass 1 bright-green + telemetry.csv
    /// for all 4 required Stage 1 scenarios, terminating ONLY its own spawned PIDs.
    /// </summary>
    public static int RunStage1(string gameRoot, string outDir, int timeoutSeconds = 120)
    {
        Directory.CreateDirectory(outDir);
        string scratchDir = @"D:\_AgentArtifacts\runs\stage1_mp_session";
        Directory.CreateDirectory(scratchDir);
        string sessionPath = Path.Combine(scratchDir, "diag_session.json");
        if (File.Exists(sessionPath)) File.Delete(sessionPath);

        string clientExe = Path.Combine(gameRoot, "Barotrauma.exe");
        string serverExe = Path.Combine(gameRoot, "DedicatedServer.exe");
        if (!File.Exists(clientExe) || !File.Exists(serverExe))
        {
            Console.Error.WriteLine($"[STAGE1-LIVE] Missing Barotrauma.exe or DedicatedServer.exe in {gameRoot}");
            return 2;
        }

        const int diagPort = 47929;
        Process serverProc = null;
        Process clientProc = null;
        var logLines = new List<string>();
        void Log(string msg) { Console.WriteLine(msg); logLines.Add($"[{DateTime.Now:HH:mm:ss.fff}] {msg}"); }

        try
        {
            const int ownerKey = 133742;

            // 1. Launch isolated muted Barotrauma Client (it hosts its own DedicatedServer via native ChildServerRelay with -ownerkey)
            string lastCrash = Path.Combine(gameRoot, ".last_crash.xml");
            try { if (File.Exists(lastCrash)) File.Delete(lastCrash); } catch { }

            var cliPsi = new ProcessStartInfo
            {
                FileName = clientExe,
                Arguments = "-skipintro",
                WorkingDirectory = gameRoot,
                UseShellExecute = false
            };
            cliPsi.Environment["VOSTOK_DIAG"] = "1";
            cliPsi.Environment["VOSTOK_DIAG_MUTE"] = "1";
            cliPsi.Environment["VOSTOK_DIAG_PORT"] = diagPort.ToString(CultureInfo.InvariantCulture);
            cliPsi.Environment["VOSTOK_DIAG_SESSION"] = sessionPath;
            cliPsi.Environment["VOSTOK_DIAG_CAPTURES"] = outDir;

            clientProc = Process.Start(cliPsi);
            if (clientProc == null) { Log("Failed to start Barotrauma"); return 2; }
            Log($"Spawned isolated muted Barotrauma PID={clientProc.Id}");

            // Wait for InEngineDiagHost
            string token = null;
            int actualPort = diagPort;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < timeoutSeconds)
            {
                if (clientProc.HasExited) { Log($"Barotrauma exited early code={clientProc.ExitCode}"); return 3; }
                if (File.Exists(sessionPath))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(sessionPath));
                        token = doc.RootElement.GetProperty("token").GetString();
                        actualPort = doc.RootElement.GetProperty("port").GetInt32();
                        Log($"DiagHost connected on 127.0.0.1:{actualPort} (muted={doc.RootElement.GetProperty("muted").GetBoolean()})");
                        break;
                    }
                    catch { }
                }
                Thread.Sleep(500);
            }
            if (string.IsNullOrEmpty(token)) { Log("Timed out waiting for DiagHost"); return 4; }

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{actualPort}"), Timeout = TimeSpan.FromSeconds(90) };
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            JsonElement Call(string endpoint, object body = null)
            {
                string json = body == null ? "{}" : JsonSerializer.Serialize(body);
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    try
                    {
                        using var content = new StringContent(json, Encoding.UTF8, "application/json");
                        HttpResponseMessage resp = http.PostAsync(endpoint, content).GetAwaiter().GetResult();
                        string text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (!resp.IsSuccessStatusCode)
                            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode} on {endpoint}: {text}");
                        return JsonDocument.Parse(text).RootElement.Clone();
                    }
                    catch (HttpRequestException) when (attempt < 5)
                    {
                        Thread.Sleep(1000);
                        if (File.Exists(sessionPath))
                        {
                            try
                            {
                                using var doc = JsonDocument.Parse(File.ReadAllText(sessionPath));
                                string nt = doc.RootElement.GetProperty("token").GetString();
                                if (!string.IsNullOrEmpty(nt))
                                    http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", nt);
                            }
                            catch { }
                        }
                    }
                }
                throw new InvalidOperationException($"Failed HTTP call to {endpoint}");
            }

            // Wait for MainMenuScreen -> join local MP -> start ВОСТОК-10 round
            JsonElement st0 = Call("/status");
            for (int w = 0; w < 90; w++)
            {
                string scr = st0.GetProperty("screen").GetString() ?? "none";
                if (scr != "none" || st0.GetProperty("inRound").GetBoolean()) break;
                Thread.Sleep(500);
                st0 = Call("/status");
            }
            Thread.Sleep(1000);

            if (!st0.GetProperty("inRound").GetBoolean())
            {
                string scrNow = st0.GetProperty("screen").GetString() ?? "none";
                if (scrNow == "MainMenuScreen" || scrNow == "CrashInfoScreen")
                {
                    Call("/scenario/run", new { action = "host_local_mp", port = 27035, queryPort = 27036, ownerKey, name = "client1", serverName = "VostokStage1MP" });
                    for (int w = 0; w < 90; w++)
                    {
                        Thread.Sleep(500);
                        try { st0 = Call("/status"); } catch { continue; }
                        scrNow = st0.GetProperty("screen").GetString() ?? "none";
                        if (scrNow == "NetLobbyScreen" || scrNow == "GameScreen" || st0.GetProperty("inRound").GetBoolean()) break;
                    }
                }
                if (scrNow == "NetLobbyScreen")
                {
                    Thread.Sleep(600);
                    try { Call("/scenario/run", new { action = "console", args = "sub \"ВОСТОК-10\"", server = true }); } catch { }
                    Thread.Sleep(600);
                    try { Call("/scenario/run", new { action = "console", args = "start", server = true }); } catch { }
                }
                bool syncedOk = false;
                for (int w = 0; w < 120; w++)
                {
                    Thread.Sleep(600);
                    JsonElement st;
                    try { st = Call("/status"); } catch { continue; }
                    if (st.GetProperty("inRound").GetBoolean() && st.GetProperty("snowReady").GetBoolean() &&
                        st.GetProperty("fieldSynced").GetBoolean() &&
                        st.GetProperty("snowNodes").GetInt32() > 0 && st.GetProperty("screen").GetString() == "GameScreen" &&
                        st.GetProperty("weatherDrawMs").GetSingle() > 0.0001f)
                    {
                        syncedOk = true;
                        Log($"MP Round LIVE: sub={st.GetProperty("submarine").GetString()} authority={st.GetProperty("authority").GetBoolean()} snowReady={st.GetProperty("snowReady").GetBoolean()} fieldSynced={st.GetProperty("fieldSynced").GetBoolean()} supportBuilds={st.GetProperty("supportBuilds").GetInt64()} nodes={st.GetProperty("snowNodes").GetInt32()}");
                        break;
                    }
                }
                if (!syncedOk)
                {
                    JsonElement stFail = Call("/status");
                    Log($"ERROR: MP snow sync did not complete! status={stFail}");
                    return 6;
                }
                Thread.Sleep(1400);
            }

            // Wait for any round-start intro cinematic (e.g. Mi-8 arrival) to finish its sync handshake and launch,
            // then STOP it cleanly on the server so it never hijacks the player or sweeps rotor wake during scenarios!
            bool sawCinematic = false;
            for (int w = 0; w < 22; w++)
            {
                Thread.Sleep(350);
                try
                {
                    JsonElement stC = Call("/status");
                    int activeC = stC.TryGetProperty("activeCinematics", out var ac) ? ac.GetInt32() : 0;
                    if (activeC > 0)
                    {
                        sawCinematic = true;
                        JsonElement stopRes = Call("/scenario/run", new { action = "stop_cinematics" });
                        Log($"Stopped active server cinematics (w={w}): activeBefore={activeC} stopped={stopRes.GetProperty("stopped").GetInt32()} remaining={stopRes.GetProperty("remaining").GetInt32()}");
                        Thread.Sleep(500);
                    }
                    else if (sawCinematic)
                    {
                        Log($"Confirmed all server cinematics cleared (w={w}).");
                        break;
                    }
                }
                catch { }
            }
            try { Call("/scenario/run", new { action = "console", args = "enablecheats", server = true }); } catch { }
            Thread.Sleep(250);
            try { Call("/scenario/run", new { action = "console", args = "godmode", server = true }); } catch { }
            try { Call("/scenario/run", new { action = "console", args = "weather season equinox", server = true }); } catch { }
            try { Call("/scenario/run", new { action = "console", args = "weather time 12:00 0", server = true }); } catch { }
            try { Call("/scenario/run", new { action = "console", args = "weather set Clear 0", server = true }); } catch { }
            try { Call("/scenario/run", new { action = "unpause" }); } catch { }
            Thread.Sleep(900);
            try { Call("/scenario/run", new { action = "stop_cinematics" }); } catch { }
            Thread.Sleep(350);

            // Resolve ВОСТОК-10 WeatherMap->World offset & verified Stage 1 capture sites (long pristine flat deck + ~1.6m climbable drift)
            JsonElement world0 = Call("/inspect/world").GetProperty("world");
            var chars0 = world0.GetProperty("characters");
            float charWorldX = 0f, charWorldY = 0f, charLocalX = 474f, charLocalY = 731f;
            for (int i = 0; i < chars0.GetArrayLength(); i++)
            {
                if (chars0[i].TryGetProperty("controlled", out var ct) && ct.ValueKind == JsonValueKind.True)
                {
                    charWorldX = chars0[i].GetProperty("worldX").GetSingle();
                    charWorldY = chars0[i].GetProperty("worldY").GetSingle();
                    charLocalX = chars0[i].GetProperty("x").GetSingle();
                    charLocalY = chars0[i].GetProperty("y").GetSingle();
                    break;
                }
            }
            float frameX = charWorldX - charLocalX * 100f;
            float frameY = charWorldY - charLocalY * 100f;
            Log($"Frame offset=({frameX:F1}, {frameY:F1}) initialLocal=({charLocalX:F2}, {charLocalY:F2})");

            JsonElement sites = Call("/inspect/stage1_sites").GetProperty("sites");
            JsonElement flat = sites.GetProperty("flatDeck");
            JsonElement drift = sites.GetProperty("drift");

            float flatStartX = flat.GetProperty("found").GetBoolean() ? flat.GetProperty("startX").GetSingle() : 415.0f;
            float flatEndX = flat.GetProperty("found").GetBoolean() ? flat.GetProperty("endX").GetSingle() : 435.0f;
            float flatLen = flat.GetProperty("found").GetBoolean() ? flat.GetProperty("length").GetSingle() : 20.0f;
            float deckLocalY = flat.GetProperty("found").GetBoolean() ? flat.GetProperty("groundY").GetSingle() : charLocalY;

            // Parse 4 well-separated pristine untrampled flat-deck slots (each verified HBack >= 0.22m!)
            var slotPos = new (float x, float y, float h)[4];
            for (int s = 0; s < 4; s++)
                slotPos[s] = (flatStartX + 2.5f + s * MathF.Min(14f, MathF.Max(4f, (flatLen - 6f) / 3.2f)), deckLocalY, 0.25f);
            if (flat.TryGetProperty("slots", out var slotsEl) && slotsEl.ValueKind == JsonValueKind.Array)
            {
                for (int s = 0; s < Math.Min(4, slotsEl.GetArrayLength()); s++)
                {
                    slotPos[s] = (
                        slotsEl[s].GetProperty("x").GetSingle(),
                        slotsEl[s].GetProperty("groundY").GetSingle(),
                        slotsEl[s].GetProperty("hBack").GetSingle());
                }
            }

            bool driftFound = drift.GetProperty("found").GetBoolean();
            float driftCrestX = driftFound ? drift.GetProperty("crestX").GetSingle() : flatEndX - 2.0f;
            float driftCrestY = driftFound ? drift.GetProperty("crestGroundY").GetSingle() : deckLocalY;
            float driftCrestH = driftFound ? drift.GetProperty("crestHBack").GetSingle() : 1.50f;
            float driftToeX = driftFound && drift.TryGetProperty("toeX", out var toeEl) ? toeEl.GetSingle() : flatStartX + 3.0f;
            float driftAppX = driftFound ? drift.GetProperty("approachX").GetSingle() : flatStartX + 2.0f;
            float driftAppY = driftFound ? drift.GetProperty("approachGroundY").GetSingle() : deckLocalY;
            int driftDir = driftFound ? drift.GetProperty("approachDir").GetInt32() : 1;
            Log($"Stage1Sites: flatDeck found={flat.GetProperty("found").GetBoolean()} x=[{flatStartX:F2}..{flatEndX:F2}] len={flatLen:F2}m avgH={flat.GetProperty("avgHBack").GetSingle():F2}m | slots=[({slotPos[0].x:F1},h={slotPos[0].h:F2}), ({slotPos[1].x:F1},h={slotPos[1].h:F2}), ({slotPos[2].x:F1},h={slotPos[2].h:F2}), ({slotPos[3].x:F1},h={slotPos[3].h:F2})] | drift found={driftFound} crest=({driftCrestX:F2},{driftCrestY:F2}) h={driftCrestH:F2}m toe={driftToeX:F2} approach=({driftAppX:F2},{driftAppY:F2}) dir={driftDir}");

            void TeleportToLocal(float lx, float ly)
            {
                float wx = frameX + lx * 100f;
                float wy = frameY + ly * 100f;
                Call("/camera", new { mode = "free", x = wx, y = wy, zoom = 1.6f });
                Thread.Sleep(200);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    Call("/scenario/run", new { action = "teleport_mp", x = wx, y = wy });
                    Thread.Sleep(450);
                    JsonElement wp = Call("/inspect/world").GetProperty("world");
                    var cp = wp.GetProperty("characters");
                    for (int i = 0; i < cp.GetArrayLength(); i++)
                    {
                        if (cp[i].TryGetProperty("controlled", out var ct) && ct.ValueKind == JsonValueKind.True)
                        {
                            float alx = cp[i].GetProperty("x").GetSingle();
                            float aly = cp[i].GetProperty("y").GetSingle();
                            if (MathF.Abs(alx - lx) <= 1.8f && MathF.Abs(aly - ly) <= 2.5f)
                            {
                                Log($"  Teleport OK -> target=({lx:F2},{ly:F2}) actual=({alx:F2},{aly:F2})");
                                try { Call("/scenario/run", new { action = "unpause" }); } catch { }
                                return;
                            }
                            Log($"  Teleport retry {attempt + 1}: target=({lx:F2},{ly:F2}) actual=({alx:F2},{aly:F2})");
                            try { Call("/scenario/run", new { action = "stop_cinematics" }); } catch { }
                            break;
                        }
                    }
                }
                try { Call("/scenario/run", new { action = "unpause" }); } catch { }
            }

            void RunScenario(string folderName, string desc, int frames, int stride, object moveCmd, float zoom, float camOffY = -28f, int preMoveDelayMs = 160)
            {
                string scenDir = Path.Combine(outDir, folderName);
                Directory.CreateDirectory(scenDir);
                Call("/camera", new { mode = "follow_player", x = 0f, y = camOffY, zoom });
                Thread.Sleep(200);
                Log($"Capturing {folderName}: {desc} ({frames}f @ stride={stride})...");
                if (moveCmd != null)
                {
                    Call("/scenario/run", moveCmd);
                    if (preMoveDelayMs > 0) Thread.Sleep(preMoveDelayMs);
                }
                JsonElement seq = Call("/capture/sequence", new { tag = folderName, frames, stride, stage1 = true, outDir = scenDir });
                StitchPathList(seq, "files", Path.Combine(scenDir, "sheet_clean.png"), cols: 6);
                StitchPathList(seq, "overlayFiles", Path.Combine(scenDir, "sheet_overlay.png"), cols: 6);
                StitchPathList(seq, "macroCleanFiles", Path.Combine(scenDir, "sheet_macro4x_clean.png"), cols: 6);
                StitchPathList(seq, "macroPass1Files", Path.Combine(scenDir, "sheet_macro4x_pass1.png"), cols: 6);
                Log($"  -> {folderName} done: {seq.GetProperty("captured").GetInt32()} frames, auditErrors={seq.GetProperty("auditErrors").GetInt32()}");
            }

            // SCENARIO 1a: Forward Walking on pristine untrampled flat open deck (slot 0)
            TeleportToLocal(slotPos[0].x, slotPos[0].y + 1.35f);
            Thread.Sleep(550);
            RunScenario("01a_walk_deck", "Forward walking on pristine flat open snow deck", frames: 12, stride: 4,
                new { action = "character_move", right = true, left = false, run = false, crouch = false, jump = false, aimDir = 1, seconds = 2.6f }, zoom: 2.25f, preMoveDelayMs: 220);
            Thread.Sleep(350);

            // SCENARIO 1b: Forward Sprinting on separate pristine untrampled flat open deck (slot 1)
            TeleportToLocal(slotPos[1].x, slotPos[1].y + 1.35f);
            Thread.Sleep(550);
            RunScenario("01b_run_deck", "Forward sprinting on pristine flat open snow deck", frames: 12, stride: 4,
                new { action = "character_move", right = true, left = false, run = true, crouch = false, jump = false, aimDir = 1, seconds = 2.6f }, zoom: 2.25f, preMoveDelayMs: 260);
            Thread.Sleep(400);

            // SCENARIO 2: Airborne Jump/Drop & Full Two-Foot Upright Landing on pristine >= 0.25m snow (slot 2)
            TeleportToLocal(slotPos[2].x, slotPos[2].y + 1.35f);
            Thread.Sleep(450);
            {
                string scenDir = Path.Combine(outDir, "02_jump_land");
                Directory.CreateDirectory(scenDir);
                Call("/camera", new { mode = "follow_player", x = 0f, y = -28f, zoom = 2.10f });
                Thread.Sleep(150);
                Log("Capturing 02_jump_land: Airborne drop and full two-foot landing on pristine flat open deck (24f @ stride=2)...");
                Call("/scenario/run", new { action = "teleport_mp", x = frameX + slotPos[2].x * 100f, y = frameY + (slotPos[2].y + 1.95f) * 100f });
                Call("/scenario/run", new { action = "character_move", right = true, left = false, run = false, crouch = false, jump = false, aimDir = 1, seconds = 2.4f });
                Thread.Sleep(60); // Skip 3-4 stabilization ticks after teleport so frame 0 is cleanly airborne without teleport artifact
                JsonElement seq = Call("/capture/sequence", new { tag = "02_jump_land", frames = 24, stride = 2, stage1 = true, outDir = scenDir });
                StitchPathList(seq, "files", Path.Combine(scenDir, "sheet_clean.png"), cols: 6);
                StitchPathList(seq, "overlayFiles", Path.Combine(scenDir, "sheet_overlay.png"), cols: 6);
                StitchPathList(seq, "macroCleanFiles", Path.Combine(scenDir, "sheet_macro4x_clean.png"), cols: 6);
                StitchPathList(seq, "macroPass1Files", Path.Combine(scenDir, "sheet_macro4x_pass1.png"), cols: 6);
                Log($"  -> 02_jump_land done: {seq.GetProperty("captured").GetInt32()} frames, auditErrors={seq.GetProperty("auditErrors").GetInt32()}");
            }
            Thread.Sleep(500);

            // SCENARIO 3a: Full Forward Climb from flat deck toe up onto ~1.6m snowdrift crest
            bool climbRight = driftDir >= 0;
            int climbAim = climbRight ? 1 : -1;
            TeleportToLocal(driftAppX, driftAppY + 1.35f);
            Thread.Sleep(600);
            RunScenario("03a_drift_climb", $"Forward climb onto {driftCrestH:F2}m snowdrift crest", frames: 24, stride: 7,
                new { action = "character_move", right = climbRight, left = !climbRight, run = false, crouch = false, jump = false, aimDir = climbAim, seconds = 6.5f }, zoom: 1.80f, camOffY: -10f, preMoveDelayMs: 220);
            Thread.Sleep(450);

            // SCENARIO 3b: Full Forward Descent from ~1.6m drift crest completely past toe onto flat deck
            int descendAim = -climbAim;
            TeleportToLocal(driftCrestX - driftDir * 0.65f, driftCrestY + MathF.Max(1.85f, driftCrestH + 1.15f));
            Thread.Sleep(750);
            RunScenario("03b_drift_full_descent", $"Full forward descent from {driftCrestH:F2}m drift onto flat deck", frames: 24, stride: 8,
                new { action = "character_move", left = climbRight, right = !climbRight, run = false, crouch = false, jump = false, aimDir = descendAim, seconds = 7.0f }, zoom: 1.80f, camOffY: -15f, preMoveDelayMs: 320);
            Thread.Sleep(450);

            // SCENARIO 4: Pre-crouched Forward Crouch-Walk on pristine untrampled flat open snow deck (slot 3)
            TeleportToLocal(slotPos[3].x, slotPos[3].y + 1.35f);
            Thread.Sleep(550);
            Call("/scenario/run", new { action = "character_move", right = false, left = false, run = false, crouch = true, jump = false, aimDir = 1, seconds = 0.85f });
            Thread.Sleep(600);
            RunScenario("04_crouch_walk", "Forward crouch-walking on pristine flat open snow deck", frames: 16, stride: 4,
                new { action = "character_move", right = true, left = false, run = false, crouch = true, jump = false, aimDir = 1, seconds = 3.2f }, zoom: 2.35f, camOffY: -36f, preMoveDelayMs: 120);

            JsonElement stFinal = Call("/status");
            JsonElement auditFinal = Call("/audit");
            File.WriteAllText(Path.Combine(outDir, "live_status.json"), stFinal.ToString());
            File.WriteAllText(Path.Combine(outDir, "live_audit.json"), auditFinal.ToString());
            Log($"STAGE 1 LIVE CAPTURE COMPLETE: drawMs={stFinal.GetProperty("weatherDrawMs").GetSingle():F2} contactParticles={stFinal.GetProperty("contactParticlesEnabled").GetBoolean()} supportBuilds={stFinal.GetProperty("supportBuilds").GetInt64()} pumpNetworkExceptions={stFinal.GetProperty("pumpNetworkExceptions")}");
            File.WriteAllLines(Path.Combine(outDir, "capture_log.txt"), logLines);
            return 0;
        }
        catch (Exception ex)
        {
            Log($"ERROR: {ex}");
            File.WriteAllLines(Path.Combine(outDir, "capture_log.txt"), logLines);
            return 5;
        }
        finally
        {
            if (serverProc != null)
            {
                try
                {
                    if (!serverProc.HasExited)
                    {
                        Console.WriteLine($"[STAGE1-LIVE] Stopping own DedicatedServer PID={serverProc.Id}...");
                        serverProc.Kill(entireProcessTree: true);
                        serverProc.WaitForExit(4000);
                    }
                }
                catch { }
                finally { serverProc.Dispose(); }
            }
            if (clientProc != null)
            {
                try
                {
                    if (!clientProc.HasExited)
                    {
                        Console.WriteLine($"[STAGE1-LIVE] Stopping own Barotrauma PID={clientProc.Id}...");
                        clientProc.Kill(entireProcessTree: true);
                        clientProc.WaitForExit(5000);
                    }
                }
                catch { }
                finally { clientProc.Dispose(); }
            }
        }
    }

    public static int RunStage2(string gameRoot, string outDir, int timeoutSeconds = 150, bool physics = false, bool loadSmoke = false, bool airfield = false, bool review = false, bool truck = false, bool intro = false, bool snowNet = false, bool lightRd = false)
    {
        Directory.CreateDirectory(outDir);
        string scratchDir = truck || review || snowNet ? Path.Combine(outDir,"session") : physics ? @"D:\_AgentArtifacts\runs\snow_overhaul_work" : @"D:\_AgentArtifacts\runs\stage2_mp_session";
        Directory.CreateDirectory(scratchDir);
        string sessionPath = Path.Combine(scratchDir, "diag_session.json");
        if (File.Exists(sessionPath)) File.Delete(sessionPath);

        string clientExe = Path.Combine(gameRoot, "Barotrauma.exe");
        string serverExe = Path.Combine(gameRoot, "DedicatedServer.exe");
        if (!File.Exists(clientExe) || !File.Exists(serverExe))
        {
            Console.Error.WriteLine($"[STAGE2-LIVE] Missing Barotrauma.exe or DedicatedServer.exe in {gameRoot}");
            return 2;
        }

        int diagPort = lightRd ? 47962 : snowNet ? 47971 : truck ? 47942 : review ? (airfield ? 47956 : 47954) : 47930;
        Process clientProc = null;
        var protectedFiles = new List<FileStream>();
        var logLines = new List<string>();
        void Log(string msg) { Console.WriteLine(msg); logLines.Add($"[{DateTime.Now:HH:mm:ss.fff}] {msg}"); }

        try
        {
            const int ownerKey = 133743;
            int serverPort = 27035, serverQuery = 27036;
            if (physics)
            {
                string allowedRoot = snowNet ? Path.Combine(BuildFreshness.SourceModRoot,"captures","net16","game") : @"D:\_AgentArtifacts\runs\baro_isolated";
                if (!string.Equals(Path.GetFullPath(gameRoot),allowedRoot,StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Wrong isolated root");
                var ss = XElement.Load(Path.Combine(gameRoot,"serversettings.xml"));
                if (!int.TryParse((string)ss.Attribute("port"), out serverPort) || serverPort is <1024 or >65535 ||
                    !int.TryParse((string)ss.Attribute("queryport"), out serverQuery) || serverQuery is <1024 or >65535 ||
                    serverPort == serverQuery || (bool?)ss.Attribute("AllowModDownloads") != false ||
                    (bool?)ss.Attribute("IsPublic") != false)
                    throw new InvalidOperationException("Expected a private isolated server with mod downloads disabled.");
                foreach (string root in new[]{gameRoot,@"C:\Steam\steamapps\common\Barotrauma"})
                    foreach (string f in new[]{"config_player.xml",@"Data\approvedassemblies.xml"})
                        protectedFiles.Add(File.Open(Path.Combine(root,f),FileMode.Open,FileAccess.Read,FileShare.Read));
            }

            var stale = BuildFreshness.CheckFiles(BuildFreshness.SourceModRoot, gameRoot);
            if (stale.Count != 0)
            {
                foreach (string e in stale) Console.Error.WriteLine("[STALE-BUILD] " + e);
                return 6;
            }

            string lastCrash = Path.Combine(gameRoot, ".last_crash.xml");
            try { if (File.Exists(lastCrash)) File.Delete(lastCrash); } catch { }

            var cliPsi = new ProcessStartInfo
            {
                FileName = clientExe,
                Arguments = "-skipintro",
                WorkingDirectory = gameRoot,
                UseShellExecute = false
            };
            cliPsi.Environment["VOSTOK_DIAG"] = "1";
            cliPsi.Environment["VOSTOK_DIAG_MUTE"] = "1";
            cliPsi.Environment["VOSTOK_DIAG_PORT"] = diagPort.ToString(CultureInfo.InvariantCulture);
            cliPsi.Environment["VOSTOK_DIAG_SESSION"] = sessionPath;
            cliPsi.Environment["VOSTOK_DIAG_CAPTURES"] = outDir;

            if (physics)
            {
                cliPsi.WindowStyle = ProcessWindowStyle.Hidden;
                cliPsi.Environment["ALSOFT_DRIVERS"] = "null";
                cliPsi.Environment["VOSTOK_DIAG_READONLY_PREFS"] = "1";
                if ((review || truck || snowNet) && !airfield) cliPsi.Environment["VOSTOK_DIAG_START_ON_DECK"] = "1";
                cliPsi.Environment["SDL_AUDIODRIVER"] = "dummy";
                cliPsi.Environment["ALSOFT_LOGLEVEL"] = "3";
                cliPsi.Environment["ALSOFT_LOGFILE"] = Path.Combine(outDir,"openal.log");
                cliPsi.Environment["SteamAppId"] = "602960";
            }

            clientProc = Process.Start(cliPsi);
            if (clientProc == null) { Log("Failed to start Barotrauma"); return 2; }
            Log($"Spawned isolated muted Barotrauma PID={clientProc.Id}");

            string token = null;
            int actualPort = diagPort;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < timeoutSeconds)
            {
                if (clientProc.HasExited) { Log($"Barotrauma exited early code={clientProc.ExitCode}"); return 3; }
                if (File.Exists(sessionPath))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(sessionPath));
                        token = doc.RootElement.GetProperty("token").GetString();
                        actualPort = doc.RootElement.GetProperty("port").GetInt32();
                        Log($"DiagHost connected on 127.0.0.1:{actualPort} (muted={doc.RootElement.GetProperty("muted").GetBoolean()})");
                        break;
                    }
                    catch { }
                }
                Thread.Sleep(500);
            }
            if (string.IsNullOrEmpty(token)) { Log("Timed out waiting for DiagHost"); return 4; }

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{actualPort}"), Timeout = TimeSpan.FromSeconds(90) };
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            JsonElement Call(string endpoint, object body = null)
            {
                string json = body == null ? "{}" : JsonSerializer.Serialize(body);
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    try
                    {
                        using var content = new StringContent(json, Encoding.UTF8, "application/json");
                        HttpResponseMessage resp = http.PostAsync(endpoint, content).GetAwaiter().GetResult();
                        string text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (!resp.IsSuccessStatusCode)
                            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode} on {endpoint}: {text}");
                        return JsonDocument.Parse(text).RootElement.Clone();
                    }
                    catch (HttpRequestException) when (attempt < 5)
                    {
                        Thread.Sleep(1000);
                        if (File.Exists(sessionPath))
                        {
                            try
                            {
                                using var doc = JsonDocument.Parse(File.ReadAllText(sessionPath));
                                string nt = doc.RootElement.GetProperty("token").GetString();
                                if (!string.IsNullOrEmpty(nt))
                                    http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", nt);
                            }
                            catch { }
                        }
                    }
                }
                throw new InvalidOperationException($"Failed HTTP call to {endpoint}");
            }

            JsonElement st0 = Call("/status");
            string stagedMvid = BuildFreshness.MvidOf(BuildFreshness.ResolveStagedClient(BuildFreshness.SourceModRoot));
            string runningMvid = st0.GetProperty("mvid").GetString();
            if (!string.Equals(stagedMvid, runningMvid, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"[STALE-BUILD] running module {runningMvid} is not the staged build {stagedMvid}");
                return 6;
            }
            Log($"Build stamp OK mvid={runningMvid}");
            if (loadSmoke)
            {
                string expected = typeof(Vostok.Weather.WeatherConfig).Module.ModuleVersionId.ToString("D");
                string loaded = st0.GetProperty("mvid").GetString();
                bool muted = st0.GetProperty("muted").GetBoolean();
                File.WriteAllText(Path.Combine(outDir, "smoke-status.json"), st0.ToString());
                Log($"Isolated load smoke PID={clientProc.Id} loaded={loaded} expected={expected} muted={muted}");
                return string.Equals(loaded, expected, StringComparison.OrdinalIgnoreCase) && muted ? 0 : 7;
            }
            for (int w = 0; w < 90; w++)
            {
                string scr = st0.GetProperty("screen").GetString() ?? "none";
                if (scr != "none" || st0.GetProperty("inRound").GetBoolean()) break;
                Thread.Sleep(500);
                st0 = Call("/status");
            }
            Thread.Sleep(1000);

            if (lightRd) return new LightReview(Call, Log, outDir).Run();
            if (intro) return new SnowReview(Call, Log, outDir).Arrival();
            if (truck && airfield) return RunTruck(Call, Log, outDir, false);
            if (review && airfield) return new SnowReview(Call, Log, outDir).Run();
            if (physics && airfield) return RunAirfield(Call, Log, outDir);
            if (!st0.GetProperty("inRound").GetBoolean())
            {
                string scrNow = st0.GetProperty("screen").GetString() ?? "none";
                if (scrNow == "MainMenuScreen" || scrNow == "CrashInfoScreen")
                {
                    if(snowNet && File.Exists(Path.Combine(outDir,"server-stdout.log")))
                        File.Move(Path.Combine(outDir,"server-stdout.log"),Path.Combine(outDir,"previous-stdout.log"),true);
                    Call("/scenario/run", new { action = "host_local_mp", port = serverPort, queryPort = serverQuery, ownerKey, name = "client1", serverName = "VostokStage2MP", deferConnect = physics });
                    if (physics)
                    {
                        string stdout = Path.Combine(outDir, "server-stdout.log");
                        var startup = Stopwatch.StartNew();
                        bool ServerReady()
                        {
                            if (!File.Exists(stdout)) return false;
                            using var stream = new FileStream(stdout, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            using var reader = new StreamReader(stream);
                            return reader.ReadToEnd().Contains("Server started", StringComparison.OrdinalIgnoreCase);
                        }
                        while (!ServerReady())
                        {
                            if (startup.Elapsed.TotalSeconds > 90) throw new TimeoutException("Isolated dedicated server startup");
                            Thread.Sleep(250);
                        }
                        Log($"Dedicated server ready after {startup.Elapsed.TotalSeconds:F1}s");
                        Call("/scenario/run", new { action = "connect_local_mp", port = serverPort, ownerKey, name = "client1" });
                    }
                    for (int w = 0; w < 90; w++)
                    {
                        Thread.Sleep(500);
                        try { st0 = Call("/status"); } catch { continue; }
                        scrNow = st0.GetProperty("screen").GetString() ?? "none";
                        if (scrNow == "NetLobbyScreen" || scrNow == "GameScreen" || st0.GetProperty("inRound").GetBoolean()) break;
                    }
                }
                if (scrNow == "NetLobbyScreen")
                {
                    Thread.Sleep(600);
                    try { Call("/scenario/run", new { action = "console", args = "sub \"ВОСТОК-10\"", server = true }); } catch { }
                    Thread.Sleep(600);
                    try { Call("/scenario/run", new { action = "console", args = "start", server = true }); } catch { }
                }
                bool syncedOk = false;
                for (int w = 0; w < (snowNet ? 270 : 120); w++)
                {
                    Thread.Sleep(600);
                    JsonElement st;
                    try { st = Call("/status"); } catch { continue; }
                    if (st.GetProperty("inRound").GetBoolean() && st.GetProperty("snowReady").GetBoolean() &&
                        st.GetProperty("fieldSynced").GetBoolean() &&
                        st.GetProperty("snowNodes").GetInt32() > 0 && st.GetProperty("screen").GetString() == "GameScreen" &&
                        st.GetProperty("weatherDrawMs").GetSingle() > 0.0001f)
                    {
                        syncedOk = true;
                        Log($"MP Round LIVE: sub={st.GetProperty("submarine").GetString()} authority={st.GetProperty("authority").GetBoolean()} snowReady={st.GetProperty("snowReady").GetBoolean()} fieldSynced={st.GetProperty("fieldSynced").GetBoolean()} contactParticles={st.GetProperty("contactParticlesEnabled").GetBoolean()} nodes={st.GetProperty("snowNodes").GetInt32()}");
                        break;
                    }
                    if (physics)
                    {
                        if(snowNet && w%8==0) Log($"Join {w} {st.GetProperty("snowProgress")} received={st.GetProperty("snowReceived")}");
                        string path = Path.Combine(outDir, "geometry.json");
                        if (st.GetProperty("fieldSynced").GetBoolean() && st.GetProperty("snowReady").GetBoolean() && !File.Exists(path))
                            File.WriteAllText(path, Call("/inspect/snow_geometry").GetRawText());
                        if (w % 15 == 0) File.WriteAllText(Path.Combine(outDir, "round.json"), Call("/inspect/round").GetRawText());
                    }
                }
                if (!syncedOk)
                {
                    if (physics) File.WriteAllText(Path.Combine(outDir, "round.json"), Call("/inspect/round").GetRawText());
                    JsonElement stFail = Call("/status");
                    Log($"ERROR: MP snow sync did not complete! status={stFail}");
                    return 6;
                }
                Thread.Sleep(1400);
            }

            if (snowNet)
            {
                Call("/scenario/run",new {action="console",args="enablecheats",server=true});
                Thread.Sleep(500);
                Call("/scenario/run",new {action="unpause"});
                var deck=Call("/inspect/stage1_sites").GetProperty("sites").GetProperty("flatDeck");
                Log($"Net16 deck found={deck.GetProperty("found")}");
                var origin=Call("/inspect/snow_geometry").GetProperty("frame");
                if(deck.GetProperty("found").GetBoolean())
                {
                    float x=origin.GetProperty("X").GetSingle()+deck.GetProperty("midX").GetSingle()*100;
                    float y=origin.GetProperty("Y").GetSingle()+deck.GetProperty("groundY").GetSingle()*100+135;
                    Call("/scenario/run",new { action="stop_cinematics" });
                    Call("/camera",new {mode="free",x,y,zoom=1.6f});
                    Thread.Sleep(250);
                    Call("/scenario/run",new { action="teleport_mp",x,y });
                    Thread.Sleep(1200);
                    Log($"Net16 deck target ({x},{y}), controlled={Call("/status").GetProperty("controlled")}");
                    Call("/scenario/run",new { action="character_move",right=true,run=false,seconds=4f });
                }
                Call("/scenario/run",new { action="console",args="weather dig",server=false });
                uint first=0, last=0;
                for(int sample=0;sample<95;sample++)
                {
                    if(sample==10 || sample==20)
                        Call("/scenario/run",new {action="character_move",left=sample==10,right=sample==20,run=false,seconds=4f});
                    var status=Call("/status");
                    last=status.GetProperty("snowCommit").GetUInt32();
                    if(sample==0) first=last;
                    Log($"Net16 verified={last} hot={status.GetProperty("snowHot")} fix={status.GetProperty("snowFix")} received={status.GetProperty("snowReceived")} {status.GetProperty("snowProgress")}");
                    File.WriteAllText(Path.Combine(outDir,"network.json"),status.GetRawText());
                    if(last>=first+900 && status.GetProperty("snowHybrid").GetBoolean() &&
                        status.GetProperty("snowHot").GetInt32()>0 &&
                        status.GetProperty("snowProgress").GetString().Contains("pending=0 waiting=False",StringComparison.Ordinal)) return 0;
                    Thread.Sleep(500);
                }
                return 8;
            }

            bool sawCinematic = false;
            for (int w = 0; w < 22; w++)
            {
                Thread.Sleep(350);
                try
                {
                    JsonElement stC = Call("/status");
                    int activeC = stC.TryGetProperty("activeCinematics", out var ac) ? ac.GetInt32() : 0;
                    if (activeC > 0)
                    {
                        sawCinematic = true;
                        Call("/scenario/run", new { action = "stop_cinematics" });
                        Thread.Sleep(500);
                    }
                    else if (sawCinematic) break;
                }
                catch { }
            }
            try { Call("/scenario/run", new { action = "console", args = "enablecheats", server = true }); } catch { }
            Thread.Sleep(250);
            try { Call("/scenario/run", new { action = "console", args = "godmode", server = true }); } catch { }
            try { Call("/scenario/run", new { action = "console", args = "weather season equinox", server = true }); } catch { }
            try { Call("/scenario/run", new { action = "console", args = "weather time 12:00 0", server = true }); } catch { }
            try { Call("/scenario/run", new { action = "console", args = "weather set Clear 0", server = true }); } catch { }
            try { Call("/scenario/run", new { action = "unpause" }); } catch { }
            Thread.Sleep(900);
            try { Call("/scenario/run", new { action = "stop_cinematics" }); } catch { }
            Thread.Sleep(350);

            JsonElement world0 = Call("/inspect/world", new { left = -2000f, bottom = -2000f, right = 4000f, top = 4000f }).GetProperty("world");
            var chars0 = world0.GetProperty("characters");
            float charWorldX = 0f, charWorldY = 0f, charLocalX = 474f, charLocalY = 731f;
            bool hasControlled = false;
            string firstCharName = null;
            for (int i = 0; i < chars0.GetArrayLength(); i++)
            {
                if (firstCharName == null && chars0[i].TryGetProperty("name", out var nm)) firstCharName = nm.GetString();
                if (chars0[i].TryGetProperty("controlled", out var ct) && ct.ValueKind == JsonValueKind.True &&
                    (!(review || truck) || !chars0[i].TryGetProperty("seated",out var mounted) || !mounted.GetBoolean()))
                {
                    charWorldX = chars0[i].GetProperty("worldX").GetSingle();
                    charWorldY = chars0[i].GetProperty("worldY").GetSingle();
                    charLocalX = chars0[i].GetProperty("x").GetSingle();
                    charLocalY = chars0[i].GetProperty("y").GetSingle();
                    hasControlled = true;
                    break;
                }
            }
            if (!hasControlled)
            {
                Log($"No controlled character yet (found {chars0.GetArrayLength()} chars, first={firstCharName ?? "none"}); spawning human and assigning to client1...");
                var existingIds = new HashSet<int>();
                for (int i = 0; i < chars0.GetArrayLength(); i++)
                    if (chars0[i].TryGetProperty("id", out var eid)) existingIds.Add(eid.GetInt32());
                try { Call("/scenario/run", new { action = "console", args = "spawn human inside", server = true }); } catch { }
                Thread.Sleep(1100);
                world0 = Call("/inspect/world", new { left = -2000f, bottom = -2000f, right = 4000f, top = 4000f }).GetProperty("world");
                chars0 = world0.GetProperty("characters");
                string spawnedName = null;
                for (int i = 0; i < chars0.GetArrayLength(); i++)
                {
                    int cid = chars0[i].TryGetProperty("id", out var eid) ? eid.GetInt32() : -1;
                    string cname = chars0[i].TryGetProperty("name", out var nm) ? nm.GetString() : null;
                    if (!existingIds.Contains(cid) && !string.IsNullOrEmpty(cname)) { spawnedName = cname; break; }
                }
                var tryCmds = new List<string>();
                if (!string.IsNullOrEmpty(spawnedName)) tryCmds.Add($"setclientcharacter \"client1\" \"{spawnedName}\"");
                if (!string.IsNullOrEmpty(firstCharName)) tryCmds.Add($"setclientcharacter \"client1\" \"{firstCharName}\"");
                tryCmds.Add("respawnnow");
                foreach (string cmd in tryCmds)
                {
                    try { Call("/scenario/run", new { action = "console", args = cmd, server = true }); } catch { }
                    Thread.Sleep(800);
                    world0 = Call("/inspect/world", new { left = -2000f, bottom = -2000f, right = 4000f, top = 4000f }).GetProperty("world");
                    chars0 = world0.GetProperty("characters");
                    for (int i = 0; i < chars0.GetArrayLength(); i++)
                    {
                        if (chars0[i].TryGetProperty("controlled", out var ct) && ct.ValueKind == JsonValueKind.True &&
                    (!(review || truck) || !chars0[i].TryGetProperty("seated",out var mounted) || !mounted.GetBoolean()))
                        {
                            charWorldX = chars0[i].GetProperty("worldX").GetSingle();
                            charWorldY = chars0[i].GetProperty("worldY").GetSingle();
                            charLocalX = chars0[i].GetProperty("x").GetSingle();
                            charLocalY = chars0[i].GetProperty("y").GetSingle();
                            hasControlled = true;
                            Log($"Controlled character active after '{cmd}' at local=({charLocalX:F2},{charLocalY:F2})");
                            break;
                        }
                    }
                    if (hasControlled) break;
                }
            }
            float frameX = charWorldX - charLocalX * 100f;
            float frameY = charWorldY - charLocalY * 100f;
            float normalZoom = 1f;
            if (physics)
            {
                var status = Call("/status");
                if (!string.Equals(status.GetProperty("submarine").GetString(),"ВОСТОК-10",StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Wrong submarine: " + status.GetProperty("submarine"));
                normalZoom = status.GetProperty("camera").GetProperty("DefaultZoom").GetSingle();
                JsonElement geometry = Call("/inspect/snow_geometry");
                File.WriteAllText(Path.Combine(outDir,"geometry.json"),geometry.GetRawText());
                frameX = geometry.GetProperty("frame").GetProperty("X").GetSingle(); frameY = geometry.GetProperty("frame").GetProperty("Y").GetSingle();
            }
            if ((review || truck) && !hasControlled) throw new InvalidOperationException("No unseated test character");
            string rejectedDrive = null;
            Log($"Frame offset=({frameX:F1}, {frameY:F1}) initialLocal=({charLocalX:F2}, {charLocalY:F2})");

            JsonElement sites = Call("/inspect/stage1_sites").GetProperty("sites");
            JsonElement flat = sites.GetProperty("flatDeck");
            JsonElement drift = sites.GetProperty("drift");
            float flatStartX = flat.GetProperty("found").GetBoolean() ? flat.GetProperty("startX").GetSingle() : -28.0f;
            float flatEndX = flat.GetProperty("found").GetBoolean() ? flat.GetProperty("endX").GetSingle() : 58.0f;
            float flatLen = flat.GetProperty("found").GetBoolean() ? flat.GetProperty("length").GetSingle() : 80.0f;
            float deckLocalY = flat.GetProperty("found").GetBoolean() ? flat.GetProperty("groundY").GetSingle() : charLocalY;
            bool driftFound = drift.GetProperty("found").GetBoolean();
            float driftAppX = driftFound ? drift.GetProperty("approachX").GetSingle() : flatStartX + 2.0f;
            float driftAppY = driftFound ? drift.GetProperty("approachGroundY").GetSingle() : deckLocalY;
            int driftDir = driftFound ? drift.GetProperty("approachDir").GetInt32() : 1;

            var slotPos = new (float x, float y, float h)[4];
            for (int s = 0; s < 4; s++)
                slotPos[s] = (flatStartX + 2.5f + s * MathF.Min(14f, MathF.Max(4f, (flatLen - 6f) / 3.2f)), deckLocalY, 0.28f);
            if (flat.TryGetProperty("slots", out var slotsEl) && slotsEl.ValueKind == JsonValueKind.Array)
            {
                for (int s = 0; s < Math.Min(4, slotsEl.GetArrayLength()); s++)
                    slotPos[s] = (slotsEl[s].GetProperty("x").GetSingle(), slotsEl[s].GetProperty("groundY").GetSingle(), slotsEl[s].GetProperty("hBack").GetSingle());
            }
            Log($"Stage2Sites: flatDeck x=[{flatStartX:F2}..{flatEndX:F2}] len={flatLen:F2}m | slots=[({slotPos[0].x:F1}), ({slotPos[1].x:F1}), ({slotPos[2].x:F1}), ({slotPos[3].x:F1})]");
            if (physics && !flat.GetProperty("found").GetBoolean()) throw new InvalidOperationException("No measured outdoor deck");

            int truckResult = 0;
            if (truck) truckResult = RunTruck(Call, Log, outDir, true);
            else CaptureStandardScenarios();

            void TeleportToLocal(float lx, float ly)
            {
                float wx = frameX + lx * 100f;
                float wy = frameY + ly * 100f;
                try { Call("/scenario/run", new { action = "character_move", left = false, right = false, run = false, crouch = false, jump = false, ragdoll = false, seconds = 0.05f }); } catch { }
                Call("/camera", new { mode = "free", x = wx, y = wy, zoom = 1.6f });
                Thread.Sleep(200);
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    try { Call("/scenario/run", new { action = "stop_cinematics" }); } catch { }
                    Call("/scenario/run", new { action = "teleport_mp", x = wx, y = wy });
                    Thread.Sleep(550);
                    JsonElement wp = Call("/inspect/world").GetProperty("world");
                    var cp = wp.GetProperty("characters");
                    for (int i = 0; i < cp.GetArrayLength(); i++)
                    {
                        if (cp[i].TryGetProperty("controlled", out var ct) && ct.ValueKind == JsonValueKind.True)
                        {
                            float alx = cp[i].GetProperty("x").GetSingle();
                            float aly = cp[i].GetProperty("y").GetSingle();
                            if (MathF.Abs(alx - lx) <= 1.25f && MathF.Abs(aly - ly) <= 2.4f)
                            {
                                Log($"  Teleport OK -> target=({lx:F2},{ly:F2}) actual=({alx:F2},{aly:F2})");
                                try { Call("/scenario/run", new { action = "unpause" }); } catch { }
                                Thread.Sleep(250);
                                return;
                            }
                            Log($"  Teleport retry {attempt + 1}: target=({lx:F2},{ly:F2}) actual=({alx:F2},{aly:F2})");
                            try { Call("/scenario/run", new { action = "stop_cinematics" }); } catch { }
                            break;
                        }
                    }
                }
            }

            void CaptureStandardScenarios()
            {
            void RunScenario(string folderName, string desc, int frames, int stride, object moveCmd, float zoom, string camMode = "follow_player", float camOffY = -28f, int preMoveDelayMs = 160, ushort targetId = 0)
            {
                string scenDir = Path.Combine(outDir, folderName);
                Directory.CreateDirectory(scenDir);
                Call("/camera", new { mode = camMode, x = 0f, y = camOffY, zoom, itemId = targetId });
                Thread.Sleep(200);
                Log($"Capturing {folderName}: {desc} ({frames}f @ stride={stride})...");
                if (moveCmd != null)
                {
                    Call("/scenario/run", moveCmd);
                    if (preMoveDelayMs > 0) Thread.Sleep(preMoveDelayMs);
                }
                if (review)
                {
                    // Two native game frames at different zooms during the same motion.
                    void Shot(string tag)
                    {
                        Call("/capture/frame",new {tag,outDir=scenDir,fullStages=false,stage1=false});
                        File.WriteAllText(Path.Combine(scenDir,tag+".json"),Call("/status").ToString());
                    }
                    Shot("normal");
                    Thread.Sleep(Math.Max(180,frames*stride*7));
                    Call("/camera",new {mode=camMode,x=0f,y=targetId!=0 ? -62f : -60f,
                        zoom=targetId!=0 ? 1.61f : 2.52f,itemId=targetId});
                    Thread.Sleep(250);
                    Shot("detail");
                    Thread.Sleep(Math.Max(0, frames*stride*8-250));
                    return;
                }
                JsonElement seq = Call("/capture/sequence", new { tag = folderName, frames, stride, stage1 = true, outDir = scenDir });
                StitchPathList(seq, "files", Path.Combine(scenDir, "sheet_clean.png"), cols: 6);
                StitchPathList(seq, "overlayFiles", Path.Combine(scenDir, "sheet_overlay.png"), cols: 6);
                StitchPathList(seq, "macroCleanFiles", Path.Combine(scenDir, "sheet_macro4x_clean.png"), cols: 6);
                StitchPathList(seq, "macroPass1Files", Path.Combine(scenDir, "sheet_macro4x_pass1.png"), cols: 6);
                Log($"  -> {folderName} done: {seq.GetProperty("captured").GetInt32()} frames, auditErrors={seq.GetProperty("auditErrors").GetInt32()}");
            }

            if (physics)
            {
                // Select camera locations from the captured collision geometry in station-local metres.
                string dir = Path.Combine(outDir, "06_map_topology_overview");
                Directory.CreateDirectory(dir);
                using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir,"geometry.json")));
                var shapes = json.RootElement.GetProperty("shapes").EnumerateArray().ToArray();
                float B(JsonElement s,string key) => s.GetProperty("bounds").GetProperty(key).GetSingle();
                void View(string tag,float x,float y,float zoom)
                {
                    Call("/camera",new {mode="free",x=frameX+x*100,y=frameY+y*100,zoom}); Thread.Sleep(280);
                    var pic = Call("/capture/frame",new {tag,stage1=false,fullStages=false,outDir=dir});
                    Log($"  map {tag}: local=({x:F2},{y:F2}) {pic.GetProperty("framePng")}");
                }
                View("open_deck",slotPos[1].x,slotPos[1].y+1f,.65f);
                var gate = shapes.Where(s=>s.GetProperty("gate").GetBoolean() && B(s,"Top")-B(s,"Bottom")>B(s,"Right")-B(s,"Left")).OrderBy(s=>-B(s,"Top")).First();
                float gx = (B(gate,"Left")+B(gate,"Right"))*.5f;
                View("entrance_"+gate.GetProperty("owner").GetInt32(),gx,(B(gate,"Bottom")+B(gate,"Top"))*.5f,.8f);
                var roof = shapes.Where(s=>!s.GetProperty("gate").GetBoolean() && B(s,"Right")-B(s,"Left")>3f && B(s,"Bottom")>B(gate,"Bottom") && B(s,"Bottom")<B(gate,"Top")+6f).OrderBy(s=>Math.Abs((B(s,"Left")+B(s,"Right"))*.5f-gx)).First();
                View("canopy_"+roof.GetProperty("owner").GetInt32(),(B(roof,"Left")+B(roof,"Right"))*.5f,B(roof,"Bottom")-.4f,.7f);
                var stairShape = shapes.FirstOrDefault(s => s.TryGetProperty("stairs", out var stProp) && stProp.GetBoolean());
                if (stairShape.ValueKind == JsonValueKind.Object)
                    View("stairs_"+stairShape.GetProperty("owner").GetInt32(), (B(stairShape,"Left")+B(stairShape,"Right"))*.5f, (B(stairShape,"Bottom")+B(stairShape,"Top"))*.5f, .75f);

                // Write explicit topology_audit.json with coordinate system metadata
                var stTopo = Call("/status");
                var topoAudit = new
                {
                    map = "ВОСТОК-10",
                    coords = "weather_local_m_y_up",
                    units = "metres",
                    origin = new { frameX, frameY },
                    totalShapes = shapes.Length,
                    totalGates = shapes.Count(s => s.GetProperty("gate").GetBoolean()),
                    totalStairs = shapes.Count(s => s.TryGetProperty("stairs", out var sp) && sp.GetBoolean()),
                    totalHulls = json.RootElement.GetProperty("hulls").GetArrayLength(),
                    topoChains = stTopo.GetProperty("topoChains").GetInt32(),
                    snowNodes = stTopo.GetProperty("snowNodes").GetInt32(),
                    flatDeck = new { startX = flatStartX, endX = flatEndX, lengthM = flatLen, groundY = deckLocalY }
                };
                File.WriteAllText(Path.Combine(dir, "topology_audit.json"), JsonSerializer.Serialize(topoAudit, new JsonSerializerOptions { WriteIndented = true }));

                // 01_walk_run_latency_cohesion: walk + run + 3s rest hold + honest no-Mi8 timing window
                Call("/scenario/run", new { action = "reset_timings" });
                for (int gait=0;gait<2;gait++)
                {
                    TeleportToLocal(slotPos[gait].x,slotPos[gait].y+1.3f); Thread.Sleep(450);
                    RunScenario(Path.Combine("01_walk_run_latency_cohesion",gait==0 ? "walk" : "run"),"Measured gameplay zoom",10,4,
                        new {action="character_move",right=true,run=gait==1,seconds=3.2f},normalZoom,preMoveDelayMs:160);
                }
                Thread.Sleep(3000);
                RunScenario(Path.Combine("01_walk_run_latency_cohesion", "hold_3s"), "Cohesion check after 3s rest", 6, 4, null, normalZoom, preMoveDelayMs: 0);
                File.WriteAllText(Path.Combine(outDir, "01_walk_run_latency_cohesion", "timings_no_mi8.json"), Call("/status").ToString());

                // 02_prone_ragdoll_roll: fall + 3s lie + roll
                if (review)
                {
                    var snowReview = new SnowReview(Call, Log, outDir);
                    TeleportToLocal(slotPos[1].x,slotPos[1].y+1.35f);
                    Thread.Sleep(950);
                    bool focused = Environment.GetEnvironmentVariable("VOSTOK_REVIEW_FOCUS") == "snow";
                    if (!focused) snowReview.MultiplayerShovel();
                    snowReview.Openings(true);
                    if (focused) return;
                }
                float x = slotPos[2].x, y = slotPos[2].y;
                TeleportToLocal(x,y+1.15f);
                Call("/scenario/run",new {action="teleport_mp",x=frameX+x*100,y=frameY+(y+2.2f)*100});
                RunScenario("02_prone_ragdoll_roll","Fall, 3s lie, and roll on snow deck",22,11,new {action="character_move",left=false,right=true,ragdoll=true,seconds=10f},normalZoom,camOffY:0,preMoveDelayMs:0);
                Call("/scenario/run",new {action="character_move",left=false,right=false,seconds=.25f}); Thread.Sleep(500);
            }
            else
            {
            // 1a. Daytime walking (soft powder puff + footprint/skirt regression check)
            TeleportToLocal(slotPos[0].x, slotPos[0].y + 1.35f);
            Thread.Sleep(550);
            RunScenario("01a_walk_deck", "Daytime walking with soft contact powder on pristine deck", frames: 12, stride: 4,
                new { action = "character_move", right = true, left = false, run = false, crouch = false, jump = false, aimDir = 1, seconds = 2.6f }, zoom: 2.25f, preMoveDelayMs: 220);
            Thread.Sleep(350);

            // 1b. Daytime sprinting (stronger powder trail + footprint readability)
            TeleportToLocal(slotPos[1].x, slotPos[1].y + 1.35f);
            Thread.Sleep(550);
            RunScenario("01b_run_deck", "Daytime sprinting with billowing powder trail on pristine deck", frames: 12, stride: 4,
                new { action = "character_move", right = true, left = false, run = true, crouch = false, jump = false, aimDir = 1, seconds = 2.6f }, zoom: 2.25f, preMoveDelayMs: 260);
            Thread.Sleep(400);

            // 2. Daytime jump & landing (impact powder cloud against contrasting slate-blue sky + 6+ stationary frames after landing)
            {
                float jumpX = slotPos[0].x + 7.5f;
                float jumpY = slotPos[0].y;
                TeleportToLocal(jumpX, jumpY + 1.35f);
                Thread.Sleep(450);
                string scenDir = Path.Combine(outDir, "02_jump_land");
                Directory.CreateDirectory(scenDir);
                Call("/camera", new { mode = "follow_player", x = 0f, y = -28f, zoom = 2.10f });
                Thread.Sleep(150);
                Log($"Capturing 02_jump_land at x={jumpX:F2}: Daytime drop & two-foot landing with impact powder cloud + stationary rest tail (24f @ stride=2)...");
                Call("/scenario/run", new { action = "teleport_mp", x = frameX + jumpX * 100f, y = frameY + (jumpY + 1.95f) * 100f });
                // Brief forward nudge in air only (0.20s) so landing occurs around frames 6..10 and frames 14..23 are completely stationary (dX ~= 0)
                Call("/scenario/run", new { action = "character_move", right = true, left = false, run = false, crouch = false, jump = false, aimDir = 1, seconds = 0.20f });
                Thread.Sleep(50);
                JsonElement seq = Call("/capture/sequence", new { tag = "02_jump_land", frames = 24, stride = 2, stage1 = true, outDir = scenDir });
                StitchPathList(seq, "files", Path.Combine(scenDir, "sheet_clean.png"), cols: 6);
                StitchPathList(seq, "overlayFiles", Path.Combine(scenDir, "sheet_overlay.png"), cols: 6);
                StitchPathList(seq, "macroCleanFiles", Path.Combine(scenDir, "sheet_macro4x_clean.png"), cols: 6);
                StitchPathList(seq, "macroPass1Files", Path.Combine(scenDir, "sheet_macro4x_pass1.png"), cols: 6);
                Log($"  -> 02_jump_land done: {seq.GetProperty("captured").GetInt32()} frames, auditErrors={seq.GetProperty("auditErrors").GetInt32()}");
            }
            Thread.Sleep(500);

            }

            // 3. WeatherBov vehicle driving on snow (bovc4310 6x6 truck, strictly excluding Mi-8 rotorcraft)
            {
                // Seed deeper test snow (0.50m) so wheel ruts, Pass 1 tyre cover and snow plume read clearly on wide shot
                try { Call("/scenario/run", new { action = "console", args = "weather snowdepth 0.50", server = true }); } catch { }
                Thread.Sleep(700);

                // Start well right of flatStartX so the left-facing C-4310 has 26m+ of flat deck and stops BEFORE the cliff edge
                float safeRightX = flatStartX + MathF.Min(flatLen - 10f, MathF.Max(28f, flatLen * 0.72f));
                float vehLocalX = safeRightX;
                float vehLocalY = deckLocalY + 1.5f;
                TeleportToLocal(vehLocalX, vehLocalY);
                Thread.Sleep(500);

                bool TryInspectTruck(out ushort vid, out float tx, out float ty, out bool seated, out bool boarding, out string ignState, out bool hasFuel, out float fuelAmt, out float dir, out string wheelDiag)
                {
                    vid = 0; tx = vehLocalX; ty = deckLocalY; seated = false; boarding = false; ignState = "Unknown"; hasFuel = false; fuelAmt = 0f; dir = -1f; wheelDiag = "";
                    JsonElement wAll = Call("/inspect/world", new { left = -200f, bottom = -200f, right = 1200f, top = 2500f }).GetProperty("world");
                    var vehs = wAll.GetProperty("vehicles");
                    for (int i = 0; i < vehs.GetArrayLength(); i++)
                    {
                        string pref = vehs[i].GetProperty("prefab").GetString() ?? "";
                        if (string.Equals(pref,"bovc4310",StringComparison.OrdinalIgnoreCase))
                        {
                            tx = vehs[i].GetProperty("x").GetSingle();
                            ty = vehs[i].GetProperty("y").GetSingle();
                            vid = (ushort)vehs[i].GetProperty("id").GetInt32();
                            seated = vehs[i].TryGetProperty("seated", out var se) && se.ValueKind == JsonValueKind.True;
                            boarding = vehs[i].TryGetProperty("boarding", out var bo) && bo.ValueKind == JsonValueKind.True;
                            ignState = vehs[i].TryGetProperty("ignitionState", out var ig) ? (ig.GetString() ?? "Unknown") : "Unknown";
                            hasFuel = !vehs[i].TryGetProperty("hasFuel", out var hf) || hf.ValueKind == JsonValueKind.True;
                            fuelAmt = vehs[i].TryGetProperty("fuel", out var fl) ? fl.GetSingle() : -1f;
                            dir = vehs[i].TryGetProperty("dir", out var dr) ? dr.GetSingle() : -1f;
                            float wr = vehs[i].TryGetProperty("wheelRadius", out var wre) ? wre.GetSingle() : 0f;
                            float sby = vehs[i].TryGetProperty("snowBaseY", out var sbe) ? sbe.GetSingle() : 0f;
                            string wos = vehs[i].TryGetProperty("wheelOffsets", out var woe) ? woe.ToString() : "[]";
                            wheelDiag = $"wheelR={wr:F3} snowBaseY={sby:F3} wheelOffs={wos}";
                            return true;
                        }
                    }
                    return false;
                }

                bool foundTruck = TryInspectTruck(out ushort vehId, out float actualVehX, out float actualVehY, out bool isSeated, out bool isBoarding, out string ignState, out bool hasFuel, out float fuelAmt, out float vehDir, out string wheelDiag);
                if (!foundTruck)
                {
                    Call("/camera", new { mode = "free", x = frameX + vehLocalX * 100f, y = frameY + (deckLocalY + 2.4f) * 100f, zoom = 0.85f });
                    Call("/scenario/run", new { action = "character_move", right = false, left = false, run = false, crouch = false, jump = false, aimDir = 1, aimY = 0.50f, seconds = 0.8f });
                    Thread.Sleep(250);
                    Call("/scenario/run", new { action = "console", args = "spawnitem bovc4310 cursor", server = true });
                    Thread.Sleep(1600);
                    foundTruck = TryInspectTruck(out vehId, out actualVehX, out actualVehY, out isSeated, out isBoarding, out ignState, out hasFuel, out fuelAmt, out vehDir, out wheelDiag);
                }

                if (foundTruck && vehId != 0)
                {
                    Log($"Found ground WeatherBov id={vehId} pos=({actualVehX:F2},{actualVehY:F2}) dir={vehDir:F0} hasFuel={hasFuel}({fuelAmt:F0}) {wheelDiag}");
                    // Teleport right next to the C-4310 cab door (-2.9m along forward direction from truck center)
                    TeleportToLocal(actualVehX - 2.9f * MathF.Sign(vehDir == 0 ? 1f : vehDir), actualVehY + 0.25f);
                    Thread.Sleep(500);
                    Call("/scenario/run", new { action = "board_vehicle", id = vehId, seat = 0 });
                    // Wait for door boarding animation to complete (do NOT interrupt with character_move!)
                    for (int poll = 0; poll < 30; poll++)
                    {
                        Thread.Sleep(250);
                        TryInspectTruck(out _, out actualVehX, out actualVehY, out isSeated, out isBoarding, out ignState, out hasFuel, out fuelAmt, out vehDir, out wheelDiag);
                        if (isSeated) break;
                        if (!isBoarding && poll > 0 && poll % 6 == 0)
                        {
                            Log($"  Boarding retry at poll {poll} (seated={isSeated} boarding={isBoarding})...");
                            Call("/scenario/run", new { action = "board_vehicle", id = vehId, seat = 0 });
                        }
                    }
                    Log($"  Vehicle boarding status: seated={isSeated} boarding={isBoarding} ign={ignState} hasFuel={hasFuel}({fuelAmt:F0}) {wheelDiag}");

                    // Turn on ignition and wait until engine is Running
                    Call("/scenario/run", new { action = "vehicle_ignition", id = vehId, on = true });
                    for (int poll = 0; poll < 24; poll++)
                    {
                        Thread.Sleep(200);
                        TryInspectTruck(out _, out actualVehX, out actualVehY, out isSeated, out isBoarding, out ignState, out hasFuel, out fuelAmt, out vehDir, out wheelDiag);
                        if (ignState.Equals("Running", StringComparison.OrdinalIgnoreCase)) break;
                    }
                    Log($"  Vehicle ignition status: ign={ignState} startX={actualVehX:F2} {wheelDiag}");

                    float driveStartX = actualVehX;
                    void SampleDrive(string label)
                    {
                        if (!review) return;
                        var sample=Call("/scenario/run",new {action="truck_observe",id=vehId});
                        File.WriteAllText(Path.Combine(outDir,"axles_"+label+".json"),sample.ToString());
                    }
                    SampleDrive("idle");
                    // Engage forward throttle for a controlled 12-16m run, stopping well before the left cliff edge (flatStartX + 6m)
                    float availRun = MathF.Max(10f, actualVehX - (flatStartX + 9f));
                    float driveSec = Math.Clamp(availRun / 3.8f, 3.2f, 5.2f);
                    Call("/scenario/run", new { action = "vehicle_drive", id = vehId, throttle = 1, brake = 0, steering = 0, seconds = driveSec });
                    Thread.Sleep(750);
                    SampleDrive("start");
                    RunScenario(physics ? "03_vehicle_bovc4310" : "03_vehicle_snow", "WeatherBov C-4310 driving across snow deck (tyre skirt and wheel powder)", frames: 18, stride: physics ? 10 : 8,
                        new { action = "vehicle_drive", id = vehId, throttle = 1, brake = 0, steering = 0, seconds = MathF.Max(2.2f, driveSec - 0.8f) },
                        zoom: 0.90f, camMode: "follow_vehicle", camOffY: -15f, preMoveDelayMs: 180, targetId: vehId);
                    if (review)
                    {
                        for (int tick=0; tick<30; tick++)
                        {
                            SampleDrive(tick.ToString("D2"));
                            TryInspectTruck(out _, out float nowX, out _, out _, out _, out _, out _, out _, out _, out _);
                            if (MathF.Abs(nowX - driveStartX) >= 8.5f) break;
                            if (tick%8==0) Call("/scenario/run",new { action="vehicle_drive",id=vehId,throttle=1,brake=0,steering=0,seconds=4f });
                            Thread.Sleep(300);
                        }
                    }
                    TryInspectTruck(out _, out float driveEndX, out float driveEndY, out _, out _, out _, out _, out _, out _, out wheelDiag);
                    Log($"  Vehicle drive distance: startX={driveStartX:F2} -> endX={driveEndX:F2} (|dX|={MathF.Abs(driveEndX - driveStartX):F2}m, cliffX={flatStartX:F2}) {wheelDiag}");
                    // Brake and exit cleanly
                    Call("/scenario/run", new { action = "vehicle_drive", id = vehId, throttle = 0, brake = 255, steering = 0, seconds = 0.8f });
                    Thread.Sleep(500);
                    try { Call("/scenario/run", new { action = "board_vehicle", id = vehId, exit = true }); } catch { }
                    Thread.Sleep(700);
                    if (physics && (!isSeated || !ignState.Equals("Running", StringComparison.OrdinalIgnoreCase) || MathF.Abs(driveEndX - driveStartX) < 8f || driveEndX < flatStartX + 3.0f))
                        rejectedDrive = $"REJECT 03: seating={isSeated} ign={ignState} dX={MathF.Abs(driveEndX - driveStartX):F2}m endX={driveEndX:F2} cliffX={flatStartX:F2}";
                }
                else
                {
                    Log("WARNING: No ground WeatherBov vehicle (bovc4310) found/spawned for 03_vehicle_snow!");
                    if (physics) throw new InvalidOperationException("REJECT 03: bovc4310 missing");
                }
            }

            // 4. Night scene with snow, real battery-powered flashlight beam, and deck-level lit red flare illuminating snow/footprints/powder
            {
                try { Call("/scenario/run", new { action = "console", args = "weather season equinox", server = true }); } catch { }
                try { Call("/scenario/run", new { action = "console", args = "weather time 00:00 0", server = true }); } catch { }
                try { Call("/scenario/run", new { action = "console", args = "weather set Clear 0", server = true }); } catch { }
                Thread.Sleep(700);

                // Use clean unobstructed flat deck slot (slotPos[3]) so no foreground railing blocks the snow or light
                float nightStartX = slotPos[3].x;
                float nightStartY = slotPos[3].y + 1.35f;
                float flareX = nightStartX + 2.4f;

                // Spawn red flare, ignite it via InputType.Shoot (flare has isshootable="true"), and drop directly onto the snow 2.4m ahead
                TeleportToLocal(flareX, nightStartY);
                Thread.Sleep(450);
                try { Call("/scenario/run", new { action = "console", args = "spawnitem flare inventory", server = true }); } catch { }
                Thread.Sleep(450);
                try { Call("/scenario/run", new { action = "equip_flare", hand = "right" }); } catch { }
                Thread.Sleep(250);
                // Press Shoot (without Aim) to ignite the shootable flare on the server without throwing it away
                Call("/scenario/run", new { action = "character_move", right = false, left = false, run = false, crouch = false, jump = false, aim = false, shoot = true, aimDir = 1, seconds = 0.25f });
                Thread.Sleep(450);
                JsonElement dropRes = Call("/scenario/run", new { action = "drop_flare" });
                Log($"  Night red flare dropped at x={flareX:F2}: {dropRes}");
                Thread.Sleep(350);

                // Teleport back to walk start, spawn flashlight + charged batterycell, insert battery, equip in RightHand
                TeleportToLocal(nightStartX, nightStartY);
                Thread.Sleep(450);
                try { Call("/scenario/run", new { action = "console", args = "spawnitem flashlight inventory", server = true }); } catch { }
                try { Call("/scenario/run", new { action = "console", args = "spawnitem batterycell inventory", server = true }); } catch { }
                Thread.Sleep(550);
                JsonElement flRes = Call("/scenario/run", new { action = "equip_flashlight" });
                Log($"  Night flashlight equipped: {flRes}");
                Thread.Sleep(450);

                RunScenario(physics ? Path.Combine("01_walk_run_latency_cohesion","night") : "04_night_flashlight_beacon", "Night walk on snow with player flashlight beam and deck-level red flare light", frames: physics ? 6 : 16, stride: 5,
                    new { action = "character_move", right = true, left = false, run = false, crouch = false, jump = false, aim = true, aimDir = 1, aimY = 0.72f, seconds = 4.5f },
                    zoom: physics ? normalZoom : 1.95f, camMode: "follow_player", camOffY: -18f, preMoveDelayMs: 260);
            }

            }

            JsonElement stFinal = Call("/status");
            JsonElement auditFinal = Call("/audit");
            File.WriteAllText(Path.Combine(outDir, "live_status.json"), stFinal.ToString());
            File.WriteAllText(Path.Combine(outDir, "live_audit.json"), auditFinal.ToString());

            // 5. Live 2-client MP Late-Join verification after snow deformation by walking/ragdoll/bovc4310
            if (physics)
            {
                string ljDir = Path.Combine(outDir, "06_map_topology_overview", "mp_late_join");
                Directory.CreateDirectory(ljDir);
                string c2Session = Path.Combine(ljDir, "diag_session_c2.json");
                if (File.Exists(c2Session)) File.Delete(c2Session);
                Process c2Proc = null;
                try
                {
                    var c2Psi = new ProcessStartInfo
                    {
                        FileName = Path.Combine(gameRoot, "Barotrauma.exe"),
                        Arguments = "-skipintro",
                        WorkingDirectory = gameRoot,
                        UseShellExecute = false
                    };
                    c2Psi.WindowStyle = ProcessWindowStyle.Hidden;
                    c2Psi.Environment["ALSOFT_DRIVERS"] = "null";
                    c2Psi.Environment["SteamAppId"] = "602960";
                    c2Psi.Environment["VOSTOK_DIAG"] = "1";
                    c2Psi.Environment["VOSTOK_DIAG_MUTE"] = "1";
                    c2Psi.Environment["VOSTOK_DIAG_PORT"] = "47938";
                    c2Psi.Environment["VOSTOK_DIAG_SESSION"] = c2Session;
                    c2Psi.Environment["VOSTOK_DIAG_CAPTURES"] = ljDir;
                    c2Psi.Environment["VOSTOK_DIAG_READONLY_PREFS"] = "1";
                    string c2Tok = null;
                    int c2Port = 47938;
                    for (int launchTry = 1; launchTry <= 3 && string.IsNullOrEmpty(c2Tok); launchTry++)
                    {
                        if (File.Exists(c2Session)) File.Delete(c2Session);
                        Log($"[LATE-JOIN] Spawning second isolated muted Barotrauma client2 (attempt {launchTry}/3)...");
                        c2Proc = Process.Start(c2Psi);
                        var sw2 = Stopwatch.StartNew();
                        while (sw2.Elapsed.TotalSeconds < 60 && c2Proc != null && !c2Proc.HasExited)
                        {
                            if (File.Exists(c2Session))
                            {
                                try
                                {
                                    using var doc = JsonDocument.Parse(File.ReadAllText(c2Session));
                                    c2Tok = doc.RootElement.GetProperty("token").GetString();
                                    c2Port = doc.RootElement.GetProperty("port").GetInt32();
                                    break;
                                }
                                catch { }
                            }
                            Thread.Sleep(500);
                        }
                        if (string.IsNullOrEmpty(c2Tok))
                        {
                            try { if (c2Proc != null && !c2Proc.HasExited) c2Proc.Kill(entireProcessTree: true); } catch { }
                            c2Proc?.Dispose(); c2Proc = null;
                            Thread.Sleep(1500);
                        }
                    }
                    if (string.IsNullOrEmpty(c2Tok)) throw new InvalidOperationException("Late-join client2 DiagHost did not start after 3 attempts");
                    using var http2 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{c2Port}"), Timeout = TimeSpan.FromSeconds(60) };
                    http2.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", c2Tok);
                    JsonElement Call2(string ep, object body = null)
                    {
                        string j = body == null ? "{}" : JsonSerializer.Serialize(body);
                        using var c = new StringContent(j, Encoding.UTF8, "application/json");
                        var r = http2.PostAsync(ep, c).GetAwaiter().GetResult();
                        string t = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (!r.IsSuccessStatusCode) throw new InvalidOperationException($"C2 HTTP {(int)r.StatusCode} on {ep}: {t}");
                        return JsonDocument.Parse(t).RootElement.Clone();
                    }
                    for (int w = 0; w < 60; w++)
                    {
                        var s2 = Call2("/status");
                        if ((s2.GetProperty("screen").GetString() ?? "none") != "none") break;
                        Thread.Sleep(500);
                    }
                    Call2("/scenario/run", new { action = "connect_local_mp", port = serverPort, name = "client2_latejoin" });
                    bool c2Synced = false;
                    JsonElement c2Status = default;
                    for (int w = 0; w < 100; w++)
                    {
                        Thread.Sleep(600);
                        try { c2Status = Call2("/status"); } catch { continue; }
                        if (w % 5 == 2 && c2Status.GetProperty("screen").GetString() == "NetLobbyScreen")
                            Call2("/scenario/run", new { action = "lab_join_round" });
                        if (c2Status.GetProperty("inRound").GetBoolean() &&
                            c2Status.GetProperty("snowReady").GetBoolean() &&
                            c2Status.GetProperty("fieldSynced").GetBoolean() &&
                            c2Status.GetProperty("snowNodes").GetInt32() > 0 &&
                            c2Status.GetProperty("screen").GetString() == "GameScreen")
                        {
                            c2Synced = true;
                            break;
                        }
                    }
                    if (!c2Synced) throw new InvalidOperationException("Late-join client2 failed to sync snow field mid-round: " + c2Status);
                    Thread.Sleep(1000);
                    try { Call("/scenario/run", new { action = "console", args = "weather time 12:00 0", server = true }); } catch { }
                    Thread.Sleep(500);
                    int common = 0, mismatch = 0, total = 0;
                    bool walked = false;
                    if (review)
                    {
                        TeleportToLocal(slotPos[0].x, slotPos[0].y+1.35f);
                        Thread.Sleep(1250);
                        float before = Call("/status").GetProperty("controlled").GetProperty("worldX").GetSingle();
                        Call("/scenario/run",new {action="character_move",right=true,run=false,seconds=1.5f});
                        Thread.Sleep(2300);
                        float after = Call("/status").GetProperty("controlled").GetProperty("worldX").GetSingle();
                        walked = Math.Abs(after-before) > 25;
                        Log($"[WALK] x={before:F1} -> {after:F1}");
                    }
                    if (review || truck)
                    {
                        // Both peers can lead between two HTTP reads. Never compare a
                        // partial replay (revision zero) or a peer to its own history.
                        var seen = new Dictionary<(int, uint), string>();
                        var other = new Dictionary<(int, uint), string>();
                        var matched = new HashSet<int>();
                        var syncWindow=System.Diagnostics.Stopwatch.StartNew();
                        while(syncWindow.Elapsed.TotalSeconds<35)
                        {
                            var a=Call("/inspect/snow_blocks");
                            var b=Call2("/inspect/snow_blocks");
                            if (a.GetProperty("generation").GetUInt32()!=b.GetProperty("generation").GetUInt32())
                                throw new InvalidOperationException("Different snow field generations");
                            var left=a.GetProperty("blocks");
                            var right=b.GetProperty("blocks");
                            total=left.GetArrayLength();
                            if (total!=right.GetArrayLength()) throw new InvalidOperationException("Different block counts");
                            void Observe(JsonElement entries,Dictionary<(int,uint),string> own,Dictionary<(int,uint),string> peer)
                            {
                                int i=0;
                                foreach(var entry in entries.EnumerateArray())
                                {
                                    var revision=entry.GetProperty("revision").GetUInt32();
                                    if(revision!=0)
                                    {
                                        var value=entry.GetProperty("hash").GetString();
                                        own[(i,revision)]=value;
                                        if(peer.TryGetValue((i,revision),out var hash))
                                        {
                                            if(hash==value) matched.Add(i);
                                            else mismatch++;
                                        }
                                    }
                                    i++;
                                }
                            }
                            Observe(left,seen,other);
                            Observe(right,other,seen);
                            common=matched.Count;
                            if (common==total || mismatch>0) break;
                            Thread.Sleep(200);
                        }
                        var c1s = Call("/status");
                        var c2s = Call2("/status");
                        Log($"[REPLICA] {common}/{total} blocks matched at equal revision, mismatches={mismatch} | c1(commit={c1s.GetProperty("snowCommit")} prog={c1s.GetProperty("snowProgress")}) c2(commit={c2s.GetProperty("snowCommit")} prog={c2s.GetProperty("snowProgress")})");
                    }
                    if (truck)
                    {
                        if (mismatch != 0 || common != total || total == 0) return 10;
                        int remoteResult = CheckTruckReplica(Call, Call2, Log, outDir);
                        return truckResult == 0 ? remoteResult : truckResult;
                    }
                    bool walkWireMatch = walked && total > 0 && common == total && mismatch == 0;
                    if (review) Log($"[WALK] walkWireMatch={walkWireMatch}");
                    JsonElement c1Now = Call("/status");
                    c2Status = Call2("/status");
                    Call2("/camera", new { mode = "free", x = frameX + slotPos[1].x * 100f, y = frameY + (slotPos[1].y + 1.0f) * 100f, zoom = 1.2f });
                    Thread.Sleep(400);
                    var ljFrame = Call2("/capture/frame", new { tag = "late_join_client2", outDir = ljDir, fullStages = false,
                        stage1 = Environment.GetEnvironmentVariable("VOSTOK_SNOW_LATE_SECTION")=="1" });
                    var ljReport = new
                    {
                        synced = c2Synced, common, mismatch, total, walkWireMatch,
                        client1Nodes = c1Now.GetProperty("snowNodes").GetInt32(),
                        client2Nodes = c2Status.GetProperty("snowNodes").GetInt32(),
                        client1Checksum = c1Now.GetProperty("snowWireChecksum").GetString(),
                        client2Checksum = c2Status.GetProperty("snowWireChecksum").GetString(),
                        nodesMatch = c1Now.GetProperty("snowNodes").GetInt32() == c2Status.GetProperty("snowNodes").GetInt32(),
                        client2PumpExceptions = c2Status.GetProperty("pumpNetworkExceptions").GetInt32(),
                        client2DrawMs = c2Status.GetProperty("weatherDrawMs").GetSingle(),
                        framePng = ljFrame.GetProperty("framePng").GetString()
                    };
                    File.WriteAllText(Path.Combine(ljDir, "mp_late_join_report.json"), JsonSerializer.Serialize(ljReport, new JsonSerializerOptions { WriteIndented = true }));
                    Log($"[LATE-JOIN] sampled nodes={ljReport.client1Nodes}/{ljReport.client2Nodes} checksum={ljReport.client1Checksum}/{ljReport.client2Checksum} pumpEx={ljReport.client2PumpExceptions} drawMs={ljReport.client2DrawMs:F3}");
                    if (!ljReport.nodesMatch || ljReport.client2PumpExceptions != 0 || mismatch>0 || (review && !walkWireMatch))
                        throw new InvalidOperationException("Late-join verification failed: " + JsonSerializer.Serialize(ljReport));
                }
                finally
                {
                    if (c2Proc != null)
                    {
                        try { if (!c2Proc.HasExited) { c2Proc.Kill(entireProcessTree: true); c2Proc.WaitForExit(4000); } } catch { }
                        finally { c2Proc.Dispose(); }
                    }
                }
            }
            int pumpNetworkExceptions = stFinal.GetProperty("pumpNetworkExceptions").GetInt32();
            Log($"STAGE 2 LIVE CAPTURE COMPLETE: drawMs={stFinal.GetProperty("weatherDrawMs").GetSingle():F2} contactParticles={stFinal.GetProperty("contactParticlesEnabled").GetBoolean()} snowParticles={stFinal.GetProperty("snowParticles").GetInt32()} supportBuilds={stFinal.GetProperty("supportBuilds").GetInt64()} pumpNetworkExceptions={pumpNetworkExceptions} pumpCalls={stFinal.GetProperty("pumpCalls")}");
            if (rejectedDrive != null) throw new InvalidOperationException(rejectedDrive);
            if (physics && (pumpNetworkExceptions!=0 || stFinal.GetProperty("pumpCalls").GetInt64()==0)) return 8;
            File.WriteAllLines(Path.Combine(outDir, "capture_log.txt"), logLines);
            return 0;
        }
        catch (Exception ex)
        {
            Log($"ERROR: {ex}");
            File.WriteAllLines(Path.Combine(outDir, "capture_log.txt"), logLines);
            return 5;
        }
        finally
        {
            if (clientProc != null)
            {
                try
                {
                    if (!clientProc.HasExited)
                    {
                        Console.WriteLine($"[STAGE2-LIVE] Stopping own Barotrauma PID={clientProc.Id}...");
                        clientProc.Kill(entireProcessTree: true);
                        clientProc.WaitForExit(5000);
                    }
                }
                catch { }
                finally { clientProc.Dispose(); }
            }
            foreach (var file in protectedFiles) file.Dispose();
            if (physics) File.WriteAllLines(Path.Combine(outDir,"capture_log.txt"),logLines);
        }
    }
}
