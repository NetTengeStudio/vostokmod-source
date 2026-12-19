#if VOSTOK_DIAG
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Lights;
using Barotrauma.Networking;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Diagnostics;

/// <summary>
/// Secure, opt-in local-only (127.0.0.1) In-Engine Diagnostic Control Host.
/// Disabled by default (zero sockets/overhead in normal gameplay).
/// Activated via `vostok_diag on`, env `VOSTOK_DIAG=1`, or sentinel `%LOCALAPPDATA%\Vostok\diag.enable`.
/// All game/Farseer/GraphicsDevice mutations run strictly on Barotrauma's main Update/Draw thread.
/// </summary>
internal static partial class InEngineDiagHost
{
    private const int PreferredPort = 47921;
    private const int MaxBodyBytes = 256 * 1024;
    internal static bool SkipPreferenceSave() => false;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        IncludeFields = true,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private sealed class PendingRequest
    {
        internal string Method;
        internal string Path;
        internal string Body;
        internal TaskCompletionSource<(int Status, string Json)> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class CameraOverride
    {
        internal string Mode; // "free" | "follow_player" | "follow_vehicle"
        internal float X, Y, Zoom;
        internal ushort TargetItemId;
        internal bool PrevFreeze;
    }

    private sealed class MoveScenario
    {
        internal double EndTime;
        internal bool Left, Right, Run, Crouch, Jump, Aim, Use, Shoot, Ragdoll;
        internal int AimDir; // +1 right, -1 left, 0 unchanged
        internal float AimY = 0.50f;
        internal float AimX = 0.82f;
    }

    private sealed class VehicleDriveScenario
    {
        internal double EndTime;
        internal ushort ItemId;
        internal sbyte Throttle;
        internal byte Brake;
        internal sbyte Steering;
    }

    private sealed class SequenceJob
    {
        internal string Dir;
        internal string Tag;
        internal int TotalFrames;
        internal int Stride;
        internal bool FullStages;
        internal bool Stage1Diag;
        internal int Captured;
        internal int TickCounter;
        internal long GlobalTick;
        internal bool WaitingForProbe;
        internal List<string> Files = new();
        internal List<string> OverlayFiles = new();
        internal List<string> MacroCleanFiles = new();
        internal List<string> MacroPass1Files = new();
        internal List<string> TelemetryRows = new();
        internal bool HasPrevFoot;
        internal float PrevLeftFootX, PrevLeftBearingY, PrevLeftSoleY;
        internal float PrevRightFootX, PrevRightBearingY, PrevRightSoleY;
        internal TaskCompletionSource<(int Status, string Json)> Completion;
    }

    private static readonly ConcurrentQueue<PendingRequest> queue = new();
    private static readonly object lifecycleLock = new();
    private static TcpListener listener;
    private static CancellationTokenSource cts;
    private static Thread acceptThread;
    private static byte[] tokenBytes;
    private static string tokenHex;
    private static int boundPort;
    private static bool running;
    private static bool processExitHooked;

    private static CameraOverride camOverride;
    private static MoveScenario activeMove;
    private static SequenceJob activeSeq;
    private static bool diagMuted;
    private static bool diagPaused;
    private static int diagStepFrames;
    private static float diagTimeScale = 1f;

    internal static bool Running => running;
    internal static int Port => boundPort;

    private static string VostokLocalDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vostok");
    internal static string SessionFilePath
    {
        get
        {
            string env = Environment.GetEnvironmentVariable("VOSTOK_DIAG_SESSION");
            return !string.IsNullOrWhiteSpace(env) ? env : Path.Combine(VostokLocalDir, "diag_session.json");
        }
    }
    internal static string EnableSentinelPath => Path.Combine(VostokLocalDir, "diag.enable");
    internal static string CapturesRoot
    {
        get
        {
            string env = Environment.GetEnvironmentVariable("VOSTOK_DIAG_CAPTURES");
            return !string.IsNullOrWhiteSpace(env) ? env : Path.Combine(VostokLocalDir, "DiagCaptures");
        }
    }

    internal static string MuteSentinelPath => Path.Combine(VostokLocalDir, "diag.mute");

    private static double nextMuteCheck;
    private static bool cachedAutoMute;

    internal static bool ShouldAutoMute()
    {
        double now = Timing.TotalTime;
        if (now < nextMuteCheck && nextMuteCheck > 0) return cachedAutoMute;
        nextMuteCheck = now + 2.0;
        string env = Environment.GetEnvironmentVariable("VOSTOK_DIAG_MUTE");
        if (!string.IsNullOrWhiteSpace(env) && env != "0" && !env.Equals("false", StringComparison.OrdinalIgnoreCase))
            return cachedAutoMute = true;
        return cachedAutoMute = File.Exists(MuteSentinelPath);
    }

    internal static void ApplyMuteIfRequested()
    {
        if (!diagMuted && !ShouldAutoMute()) return;
        diagMuted = true;
        ApplyMuteInternal();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyMuteInternal()
    {
        var sm = GameMain.SoundManager;
        if (sm == null) return;
        sm.SetCategoryGainMultiplier(Barotrauma.Sounds.SoundManager.SoundCategoryDefault, 0f, 0);
        sm.SetCategoryGainMultiplier(Barotrauma.Sounds.SoundManager.SoundCategoryUi, 0f, 0);
        sm.SetCategoryGainMultiplier(Barotrauma.Sounds.SoundManager.SoundCategoryWaterAmbience, 0f, 0);
        sm.SetCategoryGainMultiplier(Barotrauma.Sounds.SoundManager.SoundCategoryMusic, 0f, 0);
        sm.SetCategoryGainMultiplier(Barotrauma.Sounds.SoundManager.SoundCategoryVoip, 0f, 0);
    }

    /// <summary>
    /// Optional Harmony Prefix on GameScreen.Update(double) enabling deterministic pause, single-step N frames,
    /// and slow-motion timescale strictly when diagnostic time control is active (zero cost in normal play).
    /// </summary>
    internal static bool FilterGameScreenUpdate(ref double deltaTime)
    {
        if (!running) return true;
#if SNOW_RD
        // Count admitted local GameScreen.Update entries, not server/network ticks.
        if (!diagPaused || diagStepFrames > 0) ++AdmittedUpdate;
#endif
        if (diagPaused)
        {
            if (diagStepFrames > 0)
            {
                diagStepFrames--;
                deltaTime = Math.Clamp(deltaTime * diagTimeScale, 1.0 / 240.0, 1.0 / 30.0);
                return true;
            }
            return false;
        }
        if (diagTimeScale < 0.999f)
            deltaTime *= diagTimeScale;
        return true;
    }

#if SNOW_RD
    internal static long AdmittedUpdate { get; private set; }
    internal static bool ScenePaused => running && diagPaused && diagStepFrames == 0;
#endif

    internal static bool ShouldAutoEnable()
    {
        string env = Environment.GetEnvironmentVariable("VOSTOK_DIAG");
        if (!string.IsNullOrWhiteSpace(env) && env != "0" && !env.Equals("false", StringComparison.OrdinalIgnoreCase))
            return true;
        return File.Exists(EnableSentinelPath);
    }

    internal static void Command(string[] args)
    {
        if (args == null || args.Length == 0 || args[0] == "status")
        {
            ModLog.Message(running
                ? $"[VostokDiag] ACTIVE on 127.0.0.1:{boundPort} | session={SessionFilePath} | RenderDoc={RenderDocBridge.Available} ({RenderDocBridge.ApiVersion})"
                : $"[VostokDiag] OFF (enable via 'vostok_diag on', VOSTOK_DIAG=1, or {EnableSentinelPath})");
            return;
        }
        switch (args[0].ToLowerInvariant())
        {
            case "on":
            case "start":
                if (Start(out string startMsg)) ModLog.Message("[VostokDiag] " + startMsg);
                else ModLog.Error("[VostokDiag] " + startMsg);
                break;
            case "off":
            case "stop":
                Stop();
                ModLog.Message("[VostokDiag] Stopped and removed session token.");
                break;
            case "reload":
                if (WeatherClient.TryReloadSnowShader(out string relMsg)) ModLog.Message("[VostokDiag] " + relMsg);
                else ModLog.Error("[VostokDiag] " + relMsg);
                break;
            case "audit":
                var rep = DiagnosticAudit.Run();
                ModLog.Message($"[VostokDiag] Audit passed={rep.Passed} errors={rep.ErrorCount} warnings={rep.WarningCount}");
                foreach (var f in rep.Findings)
                    ModLog.Message($"  [{f.Severity}] {f.Category} @({f.WorldX:F2},{f.WorldY:F2}): {f.Message}");
                break;
            case "snap":
                string tag = args.Length > 1 ? args[1] : "manual_diag";
                string dir = Path.Combine(CapturesRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}_{Sanitize(tag)}");
                if (GpuPipelineProbe.ArmForDiag(dir, tag, fullStages: true, (outDir, stages, ok) =>
                {
                    try { WriteFrameSidecar(outDir); } catch { }
                }))
                    ModLog.Message($"[VostokDiag] Armed full frame snapshot -> {dir}");
                else
                    ModLog.Error("[VostokDiag] Could not arm snapshot (not in GameScreen or capture busy).");
                break;
            default:
                ModLog.Message("Usage: vostok_diag on|off|status|audit|reload|snap [tag]");
                break;
        }
    }

    internal static bool Start(out string message)
    {
        lock (lifecycleLock)
        {
            if (running)
            {
                message = $"Already active on 127.0.0.1:{boundPort}";
                return true;
            }
            try
            {
                RenderDocBridge.EnsureProbed();
                int reqPort = PreferredPort;
                string envPort = Environment.GetEnvironmentVariable("VOSTOK_DIAG_PORT");
                if (!string.IsNullOrWhiteSpace(envPort) && int.TryParse(envPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort) && parsedPort > 1024 && parsedPort < 65535)
                    reqPort = parsedPort;
                TcpListener tcp;
                try
                {
                    tcp = new TcpListener(IPAddress.Loopback, reqPort);
                    tcp.Start();
                }
                catch (SocketException)
                {
                    tcp = new TcpListener(IPAddress.Loopback, 0);
                    tcp.Start();
                }

                boundPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
                byte[] raw = new byte[32];
                RandomNumberGenerator.Fill(raw);
                tokenHex = Convert.ToHexString(raw).ToLowerInvariant();
                tokenBytes = Encoding.ASCII.GetBytes(tokenHex);

                cts = new CancellationTokenSource();
                listener = tcp;
                running = true;
                if (!processExitHooked)
                {
                    processExitHooked = true;
                    AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
                }

                string sessionPath = SessionFilePath;
                string sessionDir = Path.GetDirectoryName(sessionPath);
                if (!string.IsNullOrEmpty(sessionDir)) Directory.CreateDirectory(sessionDir);
                var info = new
                {
                    pid = Environment.ProcessId,
                    host = "127.0.0.1",
                    port = boundPort,
                    token = tokenHex,
                    muted = ShouldAutoMute(),
                    mvid = typeof(InEngineDiagHost).Module.ModuleVersionId.ToString("D"),
                    gameVersion = SafeGameVersion(),
                    renderDocAvailable = RenderDocBridge.Available,
                    renderDocVersion = RenderDocBridge.ApiVersion,
                    startedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                };
                File.WriteAllText(sessionPath, JsonSerializer.Serialize(info, JsonOpts));

                acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "VostokDiagLoopback" };
                acceptThread.Start(cts.Token);

                message = $"Listening on 127.0.0.1:{boundPort} (auth token written to {SessionFilePath})";
                return true;
            }
            catch (Exception ex)
            {
                Stop();
                message = "Failed to start: " + ex.Message;
                return false;
            }
        }
    }

    internal static void Stop()
    {
        lock (lifecycleLock)
        {
            running = false;
            try { cts?.Cancel(); } catch { }
            try { listener?.Stop(); } catch { }
            listener = null;
            cts?.Dispose();
            cts = null;
            acceptThread = null;
            tokenBytes = null;
            tokenHex = null;
            boundPort = 0;
            camOverride = null;
            activeMove = null;
            if (activeSeq != null)
            {
                activeSeq.Completion?.TrySetResult((500, "{\"ok\":false,\"error\":\"Diagnostic host stopped\"}"));
                activeSeq = null;
            }
            while (queue.TryDequeue(out PendingRequest req))
                req.Completion.TrySetResult((503, "{\"ok\":false,\"error\":\"Diagnostic host stopped\"}"));
            try { if (File.Exists(SessionFilePath)) File.Delete(SessionFilePath); } catch { }
        }
    }

    private static void AcceptLoop(object state)
    {
        var ct = (CancellationToken)state;
        while (!ct.IsCancellationRequested && running)
        {
            TcpClient client = null;
            try
            {
                TcpListener l = listener;
                if (l == null) break;
                client = l.AcceptTcpClient();
                ThreadPool.QueueUserWorkItem(_ => HandleClient(client, ct));
            }
            catch (SocketException) { if (ct.IsCancellationRequested) break; }
            catch (ObjectDisposedException) { break; }
            catch { client?.Dispose(); }
        }
    }

    private static void HandleClient(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 15000;
                // Extra defense-in-depth: strictly enforce loopback peer
                if (client.Client.RemoteEndPoint is not IPEndPoint ep || !IPAddress.IsLoopback(ep.Address))
                    return;

                using NetworkStream ns = client.GetStream();
                if (!ReadHttpRequest(ns, out string method, out string path, out string authHeader, out string body))
                {
                    WriteHttpResponse(ns, 400, "{\"ok\":false,\"error\":\"Malformed HTTP request\"}");
                    return;
                }

                if (!ValidateBearer(authHeader))
                {
                    WriteHttpResponse(ns, 401, "{\"ok\":false,\"error\":\"Unauthorized\"}");
                    return;
                }

                var pending = new PendingRequest { Method = method, Path = path, Body = body };
                queue.Enqueue(pending);

                if (!pending.Completion.Task.Wait(TimeSpan.FromSeconds(25), ct))
                {
                    WriteHttpResponse(ns, 504, "{\"ok\":false,\"error\":\"Main thread command timeout\"}");
                    return;
                }
                var (status, json) = pending.Completion.Task.Result;
                WriteHttpResponse(ns, status, json);
            }
            catch { }
        }
    }

    private static bool ValidateBearer(string authHeader)
    {
        byte[] expected = tokenBytes;
        if (expected == null || string.IsNullOrWhiteSpace(authHeader)) return false;
        const string prefix = "Bearer ";
        if (!authHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        byte[] supplied = Encoding.ASCII.GetBytes(authHeader.Substring(prefix.Length).Trim());
        if (supplied.Length != expected.Length) return false;
        return CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    private static bool ReadHttpRequest(NetworkStream ns, out string method, out string path, out string auth, out string body)
    {
        method = path = auth = body = null;
        byte[] headerBuf = new byte[8192];
        int filled = 0;
        int headerEnd = -1;
        while (filled < headerBuf.Length)
        {
            int r = ns.Read(headerBuf, filled, headerBuf.Length - filled);
            if (r <= 0) return false;
            filled += r;
            for (int i = Math.Max(0, filled - r - 3); i <= filled - 4; i++)
            {
                if (headerBuf[i] == '\r' && headerBuf[i + 1] == '\n' && headerBuf[i + 2] == '\r' && headerBuf[i + 3] == '\n')
                {
                    headerEnd = i + 4;
                    break;
                }
            }
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return false;

        string headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd - 4);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return false;
        string[] reqLine = lines[0].Split(' ');
        if (reqLine.Length < 2) return false;
        method = reqLine[0].ToUpperInvariant();
        path = reqLine[1].Split('?')[0];

        int contentLen = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            int sep = lines[i].IndexOf(':');
            if (sep <= 0) continue;
            string k = lines[i].Substring(0, sep).Trim();
            string v = lines[i].Substring(sep + 1).Trim();
            if (k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) auth = v;
            else if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(v, out contentLen);
        }
        if (contentLen < 0 || contentLen > MaxBodyBytes) return false;
        if (contentLen == 0) { body = "{}"; return true; }

        byte[] bodyBuf = new byte[contentLen];
        int already = Math.Min(contentLen, filled - headerEnd);
        if (already > 0) Buffer.BlockCopy(headerBuf, headerEnd, bodyBuf, 0, already);
        int got = already;
        while (got < contentLen)
        {
            int r = ns.Read(bodyBuf, got, contentLen - got);
            if (r <= 0) return false;
            got += r;
        }
        body = Encoding.UTF8.GetString(bodyBuf);
        return true;
    }

    private static void WriteHttpResponse(NetworkStream ns, int status, string json)
    {
        string reason = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", 409 => "Conflict", 504 => "Gateway Timeout", _ => "Error" };
        byte[] payload = Encoding.UTF8.GetBytes(json ?? "{}");
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        ns.Write(headBytes, 0, headBytes.Length);
        ns.Write(payload, 0, payload.Length);
        ns.Flush();
    }

    // -------------------------------------------------------------------------
    // Main-Thread Execution Pump (called strictly inside GameMain.Update postfix)
    // -------------------------------------------------------------------------

    private static string SafeGameVersion()
    {
        try { return ReadGameVersionRaw(); }
        catch { return "headless"; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ReadGameVersionRaw() => GameMain.Version?.ToString() ?? "";

    internal static void PumpMainThread()
    {
        ApplyMuteIfRequested();
        if (!running) return;

        if (flightItem != null) FlyAirfield();
        if (activeMove != null) StepActiveMoveScenario();
        if (camOverride != null) ApplyCameraOverride();
        if (activeSeq != null) StepActiveSequence();

        int processed = 0;
        while (processed < 8 && queue.TryDequeue(out PendingRequest req))
        {
            processed++;
            try
            {
                if (req.Path == "/reload/dll")
                {
                    req.Completion.TrySetResult((400, JsonSerializer.Serialize(new
                    {
                        ok = false,
                        error = "Live DLL hot-swap is unsupported by LuaCs/Barotrauma CLR assembly load context. Rebuild DLLs and restart Barotrauma cleanly; shaders/textures support safe hot-reload via /reload/shaders."
                    }, JsonOpts)));
                    continue;
                }
                ExecuteOnMainThread(req);
            }
            catch (Exception ex)
            {
                req.Completion.TrySetResult((500, JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts)));
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void OverrideDiagMousePosition(ref Vector2 __result)
    {
        MoveScenario m = activeMove;
        if (m == null || m.AimDir == 0 || Timing.TotalTime >= m.EndTime) return;
        int gw = GameMain.GraphicsWidth;
        int gh = GameMain.GraphicsHeight;
        if (gw <= 0 || gh <= 0) return;
        __result = new Vector2(m.AimDir > 0 ? gw * m.AimX : gw * (1f - m.AimX), gh * m.AimY);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void StepActiveMoveScenario()
    {
        MoveScenario m = activeMove;
        if (m == null) return;
        Character c = Character.Controlled;
        if (c == null || c.Removed || Timing.TotalTime >= m.EndTime)
        {
            activeMove = null;
            return;
        }
        if (m.AimDir != 0 && c.AnimController != null)
            c.AnimController.TargetDir = m.AimDir > 0 ? Direction.Right : Direction.Left;
        if (m.Left) c.SetInput(InputType.Left, hit: false, held: true);
        if (m.Right) c.SetInput(InputType.Right, hit: false, held: true);
        if (m.Run) c.SetInput(InputType.Run, hit: false, held: true);
        if (m.Crouch) c.SetInput(InputType.Crouch, hit: false, held: true);
        if (m.Ragdoll) c.SetInput(InputType.Ragdoll, hit: false, held: true);
        if (m.Aim) c.SetInput(InputType.Aim, hit: false, held: true);
        if (m.Use) c.SetInput(InputType.Use, hit: true, held: true);
        if (m.Shoot) c.SetInput(InputType.Shoot, hit: true, held: true);
        if (m.Jump && (c.InWater || c.IsClimbing)) c.SetInput(InputType.Up, hit: true, held: true);
    }

    private static volatile VehicleDriveScenario activeVehicleDrive;

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool TryGetVehicleDriveOverride(ushort itemId, out sbyte throttle, out byte brake, out sbyte steering)
    {
        VehicleDriveScenario d = activeVehicleDrive;
        if (d == null)
        {
            throttle = 0; brake = 0; steering = 0;
            return false;
        }
        if (Timing.TotalTime >= d.EndTime)
        {
            activeVehicleDrive = null;
            throttle = 0; brake = 0; steering = 0;
            return false;
        }
        if (d.ItemId != 0 && d.ItemId != itemId)
        {
            throttle = 0; brake = 0; steering = 0;
            return false;
        }
        throttle = d.Throttle;
        brake = d.Brake;
        steering = d.Steering;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyCameraOverride()
    {
        CameraOverride co = camOverride;
        Camera cam = GameMain.GameScreen?.Cam;
        if (co == null || cam == null) return;
        Vector2 target = new(co.X, co.Y);
        if (co.Mode == "follow_player" && Character.Controlled is { Removed: false } ch)
            target = ch.WorldPosition + new Vector2(co.X, co.Y);
        else if (co.Mode == "follow_vehicle")
        {
            Item veh = FindVehicle(co.TargetItemId);
            if (veh != null) target = veh.WorldPosition + new Vector2(co.X, co.Y);
        }
        float zoom = co.Zoom;
#if SNOW_RD
        SnowSeries.Pan(ref target, ref zoom);
#endif
        cam.Freeze = true;
        cam.StopMovement();
        cam.Position = target;
        cam.TargetPos = target;
        if (zoom > .05f)
        {
            float previousMax = cam.MaxZoom;
            try
            {
                cam.MaxZoom = MathF.Max(previousMax, MathF.Min(6f, zoom));
                cam.Zoom = Math.Clamp(zoom, .1f, 6f);
            }
            finally { cam.MaxZoom = previousMax; }
        }
        cam.UpdateTransform(interpolate: false, updateListener: false);
        Submarine.CullEntities(cam);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StepActiveSequence()
    {
        SequenceJob seq = activeSeq;
        if (seq == null) return;
        seq.GlobalTick++;
        if (seq.WaitingForProbe) return;
        seq.TickCounter++;
        if (seq.TickCounter < seq.Stride && seq.Captured > 0) return;
        seq.TickCounter = 0;

        int frameIdx = seq.Captured;
        long captureTick = seq.GlobalTick;
        string frameTag = $"frame_{frameIdx:D3}";
        seq.WaitingForProbe = true;
        // Full-stage filenames are stable stage IDs. Never reuse their directory for another frame.
        string frameDir = seq.FullStages && !seq.Stage1Diag ? Path.Combine(seq.Dir, frameTag) : seq.Dir;
        bool armed = GpuPipelineProbe.ArmForDiag(frameDir, frameTag, seq.FullStages, (dir, stageCount, ok) =>
        {
            try
            {
                if (!ok) throw new IOException("Frame readback failed.");
                if (seq.Stage1Diag)
                {
                    seq.Files.Add(Path.Combine(dir, frameTag + "_clean.png"));
                    seq.OverlayFiles.Add(Path.Combine(dir, frameTag + "_overlay.png"));
                    seq.MacroCleanFiles.Add(Path.Combine(dir, frameTag + "_macro4x_clean.png"));
                    seq.MacroPass1Files.Add(Path.Combine(dir, frameTag + "_macro4x_pass1.png"));
                    seq.TelemetryRows.Add(BuildStage1TelemetryCsvRow(seq, frameIdx, captureTick, GpuPipelineProbe.LastStage1Pass1BootPixels));
                }
                else
                {
                    string metaPath = Path.Combine(dir, frameTag + "_meta.json");
                    File.WriteAllText(metaPath, JsonSerializer.Serialize(BuildWorldInspect(null), JsonOpts));
                    seq.Files.Add(Path.Combine(dir, (seq.FullStages ? "10_backbuffer_final" : frameTag) + ".png"));
                }
            }
            catch (Exception ex)
            {
                activeSeq = null;
                seq.Completion.TrySetResult((500, JsonSerializer.Serialize(new { ok = false, frameIdx, error = ex.Message }, JsonOpts)));
                return;
            }
            seq.Captured++;
            seq.WaitingForProbe = false;
            if (seq.Captured >= seq.TotalFrames)
            {
                activeSeq = null;
                if (!GpuPipelineProbe.FlushPendingSaves() || !seq.Files.TrueForAll(File.Exists))
                {
                    seq.Completion.TrySetResult((500, "{\"ok\":false,\"error\":\"Incomplete sequence capture\"}"));
                    return;
                }
                if (seq.Stage1Diag)
                {
                    var csvLines = new List<string>(seq.TelemetryRows.Count + 1)
                    {
                        "frame,tick,time_s,charX,charY,onGround,crouching,ragdolled,leftFootX,leftSoleY,leftBearingY,leftBearingDeltaAtSameX,leftSoleMinusBearing,leftHBack,leftHTread,leftHFront,leftStanceWeight,rightFootX,rightSoleY,rightBearingY,rightBearingDeltaAtSameX,rightSoleMinusBearing,rightHBack,rightHTread,rightHFront,rightStanceWeight,pass1BootPixels,torsoX,torsoY,torsoSpeed,torsoNode,torsoHBack,torsoHTread,torsoHFront,torsoFrontMask,nodeMass,zoom,weatherDrawMs,contactParticles,truckId,truckX,coverFrontM,coverMidM,coverRearM,pass1FrontM,pass1MidM,pass1RearM"
                    };
                    csvLines.AddRange(seq.TelemetryRows);
                    File.WriteAllLines(Path.Combine(seq.Dir, "telemetry.csv"), csvLines);
                }
                var audit = DiagnosticAudit.Run();
                File.WriteAllText(Path.Combine(seq.Dir, "sequence_audit.json"), JsonSerializer.Serialize(audit, JsonOpts));
                seq.Completion.TrySetResult((200, JsonSerializer.Serialize(new
                {
                    ok = true,
                    dir = seq.Dir,
                    captured = seq.Captured,
                    files = seq.Files,
                    overlayFiles = seq.OverlayFiles,
                    macroCleanFiles = seq.MacroCleanFiles,
                    macroPass1Files = seq.MacroPass1Files,
                    telemetryCsv = seq.Stage1Diag ? Path.Combine(seq.Dir, "telemetry.csv") : null,
                    auditPassed = audit.Passed,
                    auditErrors = audit.ErrorCount,
                    auditWarnings = audit.WarningCount
                }, JsonOpts)));
            }
        }, stage1Diag: seq.Stage1Diag, sequence:true);

        if (!armed)
        {
            activeSeq = null;
            seq.Completion.TrySetResult((409, "{\"ok\":false,\"error\":\"Cannot arm sequence capture (not in GameScreen or probe busy)\"}"));
        }
    }

    internal static Item CaptureVehicle => camOverride?.Mode=="follow_vehicle" ? FindVehicle(camOverride.TargetItemId) : null;

    internal static float AppliedDrive, AppliedBrake;
    internal static ushort SampledVehicle;
    internal static object InspectDrive(Item truck)
    {
        var controller = Vehicles.Physics.VostokVehicleRiderComponent.ControllerForSeat(truck, 0);
        var vehicle = truck.GetComponent<Vehicles.Physics.VostokVehicleComponent>();
        var contacts = Vehicles.Plugin.TruckContacts(truck.ID);
        var visual = truck.GetComponent<Vehicles.VostokVehicleVisualComponent>();
        var wheels = new object[3];
        bool received = Vehicles.VehiclePresentationChannel.TryGet(truck.ID, out var remote);
        for (int i = 0; i < wheels.Length; i++)
        {
            var c = i < contacts.Length ? contacts[i] : default;
            var motion = visual != null ? visual.MeshMotion : default;
            bool packed = Vehicles.Physics.WheeledSnow.UnpackTread(motion.TreadState, i, out float slip, out float tireSnowLoad);
            bool wire = received && motion.TreadState == remote.PackedCompressions;
            float cover = 0;
            bool supported = WeatherClient.Particles.TryTyreCover(SnowRuntime.Field, truck.ID, i, out cover);
            var field = SnowRuntime.Field;
            Vec2 pt = WeatherMap.Local(FarseerPhysics.ConvertUnits.ToDisplayUnits(c.Point + (truck.Submarine?.SimPosition ?? Vector2.Zero)));
            int node = c.Load > 0 ? field?.FindCover(pt,.6f) ?? -1 : -1;
            wheels[i] = new { c.Load, c.GroundSpeed, c.SlipSpeed, c.SnowSinkage, c.SoilResistance,
                c.SlipRatio, tireSnowLoad, slip, wire, packed, supported, cover,
                rim = motion.WheelSpeed(i), phase = motion.WheelAngleAt(i, false),
                bottom = node < 0 ? 0 : pt.Y - field.Topology.Nodes[node].GroundAt(pt.X),
                back = node < 0 ? 0 : field.Depth(node), tread = node < 0 ? 0 : field.TreadDepth(node),
                density = node < 0 ? 0 : field.Density[node], mask = node < 0 ? 0 : field.FrontMask[node] };
        }
        return new { x = WeatherMap.Local(truck.WorldPosition).X, vx = truck.body.LinearVelocity.X, id = truck.ID,
            driver = controller?.User?.ID, controlled = Character.Controlled?.ID, ui = Vehicles.VehicleUiInput.Mode.ToString(),
            requested = activeVehicleDrive?.Throttle, until = activeVehicleDrive?.EndTime, now=Timing.TotalTime, SampledVehicle, AppliedDrive, AppliedBrake,
            ignition = vehicle?.Ignition.State.ToString(), traversing = vehicle?.Interaction.HasTraversal, velocity = truck.body.LinearVelocity, wheels };
    }

    private static string BuildStage1TelemetryCsvRow(SequenceJob seq, int frameIdx, long tick, int pass1BootPx)
    {
        Character c = Character.Controlled;
        if (c == null || c.Removed)
            throw new InvalidOperationException("No controlled character at capture");

        Vec2 loc = WeatherMap.Local(c.WorldPosition);
        bool onGround = c.AnimController?.OnGround ?? false;
        bool crouching = c.AnimController is HumanoidAnimController { Crouching: true };
        bool ragdolled = c.IsRagdolled;

        SnowContacts.TryFootStage1Telemetry(c, LimbType.LeftFoot, out FootStage1Telemetry l);
        SnowContacts.TryFootStage1Telemetry(c, LimbType.RightFoot, out FootStage1Telemetry r);

        float leftBearDeltaSameX = 0f;
        float rightBearDeltaSameX = 0f;
        SnowField field = SnowRuntime.Field;
        if (seq != null && seq.HasPrevFoot && field != null)
        {
            if (l.BearingY > 0.01f && seq.PrevLeftBearingY > 0.01f &&
                SnowBearingProfile.TrySampleBearingAt(field, seq.PrevLeftFootX, seq.PrevLeftSoleY, out float lNowAtPrevX, out _, out _))
                leftBearDeltaSameX = lNowAtPrevX - seq.PrevLeftBearingY;
            if (r.BearingY > 0.01f && seq.PrevRightBearingY > 0.01f &&
                SnowBearingProfile.TrySampleBearingAt(field, seq.PrevRightFootX, seq.PrevRightSoleY, out float rNowAtPrevX, out _, out _))
                rightBearDeltaSameX = rNowAtPrevX - seq.PrevRightBearingY;
        }
        if (seq != null)
        {
            seq.HasPrevFoot = true;
            seq.PrevLeftFootX = l.Sole.X;
            seq.PrevLeftBearingY = l.BearingY;
            seq.PrevLeftSoleY = l.Sole.Y;
            seq.PrevRightFootX = r.Sole.X;
            seq.PrevRightBearingY = r.BearingY;
            seq.PrevRightSoleY = r.Sole.Y;
        }

        static string F(float v) => float.IsFinite(v) ? v.ToString("F4", CultureInfo.InvariantCulture) : "0";
        Limb torso = c.AnimController?.GetLimb(LimbType.Torso);
        Vec2 tp = torso == null ? loc : WeatherMap.Local(torso.WorldPosition);
        int node = field?.FindCover(tp,.6f) ?? -1;
        string Node(float v) => node < 0 ? "" : F(v);
        ushort truckId = camOverride?.Mode == "follow_vehicle" ? camOverride.TargetItemId : (ushort)0;
        Item truck = truckId == 0 ? null : FindVehicle(truckId);
        string Cover(int axle) => truck != null && WeatherClient.Particles.TryTyreCover(field,truck.ID,axle,out float meters) ? F(meters) : "";
        string PixelCover(int axle)=>float.IsFinite(GpuPipelineProbe.TyreCoverM[axle])?F(GpuPipelineProbe.TyreCoverM[axle]):"";
        return string.Join(",",
            frameIdx.ToString(CultureInfo.InvariantCulture),
            tick.ToString(CultureInfo.InvariantCulture),
            Timing.TotalTime.ToString("F3", CultureInfo.InvariantCulture),
            F(loc.X), F(loc.Y),
            onGround ? "1" : "0", crouching ? "1" : "0", ragdolled ? "1" : "0",
            F(l.Sole.X), F(l.Sole.Y), F(l.BearingY), F(leftBearDeltaSameX), F(l.Sole.Y - l.BearingY), F(l.HBack), F(l.HTread), F(l.HFront), F(l.StanceWeight),
            F(r.Sole.X), F(r.Sole.Y), F(r.BearingY), F(rightBearDeltaSameX), F(r.Sole.Y - r.BearingY), F(r.HBack), F(r.HTread), F(r.HFront), F(r.StanceWeight),
            pass1BootPx.ToString(CultureInfo.InvariantCulture), F(tp.X), F(tp.Y), F(torso?.body?.LinearVelocity.Length() ?? 0), node,
            Node(node < 0 ? 0 : field.Depth(node)),Node(node < 0 ? 0 : field.TreadDepth(node)),Node(node < 0 ? 0 : field.FrontDepth(node)),
            Node(node < 0 ? 0 : field.FrontMask[node]),Node(node < 0 ? 0 : field.NodeMass(node)), F(GameMain.GameScreen.Cam.Zoom),
            F(WeatherClient.DrawMilliseconds), WeatherClient.Particles.Count, truckId, truck == null ? "" : F(WeatherMap.Local(truck.WorldPosition).X), Cover(0),Cover(1),Cover(2),PixelCover(0),PixelCover(1),PixelCover(2));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExecuteOnMainThread(PendingRequest req)
    {
        using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
        JsonElement root = doc.RootElement;

        switch (req.Path)
        {
            case "/status":
                req.Completion.TrySetResult((200, JsonSerializer.Serialize(BuildStatus(), JsonOpts)));
                return;

            case "/audit":
                WeatherRect? roi = TryParseRect(root);
                var rep = DiagnosticAudit.Run(roi);
                req.Completion.TrySetResult((200, JsonSerializer.Serialize(new { ok = true, report = rep }, JsonOpts)));
                return;

            case "/inspect/world":
                req.Completion.TrySetResult((200, JsonSerializer.Serialize(new { ok = true, world = BuildWorldInspect(TryParseRect(root)) }, JsonOpts)));
                return;

            case "/inspect/stage1_sites":
                req.Completion.TrySetResult((200, JsonSerializer.Serialize(new { ok = true, sites = BuildStage1Sites() }, JsonOpts)));
                return;

            case "/inspect/snow_blocks":
            {
                var legacyReplica = WeatherNetwork.ClientReplica;
                bool hybrid = WeatherNetwork.LiveSnow && WeatherNetwork.ConfirmedField != null;
                var field = hybrid ? WeatherNetwork.ConfirmedField : SnowRuntime.Field;
                if ((!hybrid && legacyReplica == null) || field == null) { req.Completion.TrySetResult((409,"{}")); return; }
                int blockCount = hybrid ? SnowFieldReplication.CountFor(field.Count) : legacyReplica.BlockCount;
                uint verifiedTick = hybrid ? (WeatherNetwork.ReplicaBusy ? 0u : WeatherNetwork.VerifiedTick) : 0u;
                uint gen = hybrid ? WeatherService.Epoch : WeatherNetwork.ClientGeneration;
                var blocks = new object[blockCount];
                for (int b = 0; b < blocks.Length; b++)
                {
                    ulong hash = 14695981039346656037UL;
                    int end = Math.Min((b+1)*SnowFieldReplication.BlockSize, field.Count);
                    for (int i = b*SnowFieldReplication.BlockSize; i < end; i++)
                    {
                        field.ReadWireNode6(i, out ushort back, out ushort tread, out byte comp, out byte stain);
                        hash = unchecked((hash ^ back ^ ((ulong)tread << 16) ^ ((ulong)comp << 32) ^ ((ulong)stain << 40)) * 1099511628211UL);
                    }
                    uint rev = hybrid ? verifiedTick : legacyReplica.BlockRevision(b);
                    blocks[b] = new { revision = rev, hash = hash.ToString("X16") };
                }
                req.Completion.TrySetResult((200,JsonSerializer.Serialize(new {generation=gen, blocks}, JsonOpts)));
                return;
            }
            case "/inspect/snow_geometry":
                if (WeatherService.Grid is not { } grid || SnowRuntime.Topology == null) { req.Completion.TrySetResult((409,"{}")); return; }
                var geo = grid.Geometry;
                var shapes = new List<object>(geo.Count);
                int gate = 0;
                for (int i = 0; i < geo.Count; i++)
                {
                    bool isGate = geo.IsGate(i);
                    int owner = geo.SnowOwner(i);
                    Structure wall = !isGate && owner < 0 ? Entity.FindEntityByID((ushort)-owner) as Structure : null;
                    shapes.Add(new { owner, source = geo.SnowSurfaceId(i), shadow = wall?.CastShadow ?? true, prefab = wall?.Prefab.Identifier.Value, platform = geo.IsSnowPlatform(i), stairs = geo.IsSnowStairs(i),
                        gate = isGate, open = isGate && grid.GateOpened(gate++), supports = geo.SupportsSnow(i), bounds = geo.SnowBounds(i), vertices = geo.SnowVertices(i).ToArray() });
                }
                var hulls = new List<object>();
                foreach (var h in Hull.HullList) if (!h.Removed && h.Submarine == Submarine.MainSub) hulls.Add(new { id=h.ID, bounds = new WeatherRect(h.Rect.X/100f,(h.Rect.Y-h.Rect.Height)/100f,(h.Rect.X+h.Rect.Width)/100f,h.Rect.Y/100f) });
                req.Completion.TrySetResult((200,JsonSerializer.Serialize(new { map = Submarine.MainSub.Info.Name, frame = WeatherMap.Frame,
                    hidden = Submarine.MainSub.HiddenSubPosition, layout = SnowRuntime.Topology.LayoutHash, windX = WeatherService.Current.Wind.X, grid.Bounds, grid.Cell, grid.Penetration, hulls, shapes },JsonOpts)));
                return;

            case "/inspect/round":
                var messages = new List<string>();
                var dialogs = new List<string>();
                foreach (var component in GUIMessageBox.MessageBoxes)
                    if (component is GUIMessageBox box && !box.Closed)
                        dialogs.Add($"{box.Header?.Text} {box.Text?.Text}".Trim());
                for (int i = Math.Max(0, DebugConsole.Messages.Count - 90); i < DebugConsole.Messages.Count; i++) messages.Add(DebugConsole.Messages[i].Text);
                req.Completion.TrySetResult((200,JsonSerializer.Serialize(new { screen = Screen.Selected?.GetType().Name,
                    controlled = Character.Controlled?.ID, starting = GameMain.Client?.RoundStarting, started = GameMain.Client?.GameStarted,
                    serverAlive = ChildServerRelay.IsProcessAlive, serverCrash = ChildServerRelay.CrashString, dialogs, messages }, JsonOpts)));
                return;

            case "/camera":
                req.Completion.TrySetResult(HandleCamera(root));
                return;

            case "/time":
                req.Completion.TrySetResult(HandleTime(root));
                return;

            case "/capture/frame":
                HandleCaptureFrame(root, req);
                return;

            case "/capture/sequence":
                HandleCaptureSequence(root, req);
                return;

            case "/reload/shaders":
                bool relOk = WeatherClient.TryReloadSnowShader(out string relMsg);
                req.Completion.TrySetResult((relOk ? 200 : 400, JsonSerializer.Serialize(new { ok = relOk, message = relMsg }, JsonOpts)));
                return;

            case "/reload/dll":
                req.Completion.TrySetResult((400, JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = "Live DLL hot-swap is unsupported by LuaCs/Barotrauma CLR assembly load context. Rebuild DLLs and restart Barotrauma cleanly; shaders/textures support safe hot-reload via /reload/shaders."
                }, JsonOpts)));
                return;

            case "/record/start":
                int sec = GetInt(root, "seconds", 30);
                SnowSessionRecording.Command(new[] { "start", Math.Clamp(sec, 1, 180).ToString(CultureInfo.InvariantCulture) });
                req.Completion.TrySetResult((200, JsonSerializer.Serialize(new { ok = true, active = SnowSessionRecording.IsActive, folder = SnowSessionRecording.ActiveFolder }, JsonOpts)));
                return;

            case "/record/stop":
                string lastFolder = SnowSessionRecording.ActiveFolder;
                SnowSessionRecording.Command(new[] { "stop" });
                req.Completion.TrySetResult((200, JsonSerializer.Serialize(new { ok = true, savedFolder = lastFolder, vosrPath = string.IsNullOrEmpty(lastFolder) ? null : Path.Combine(lastFolder, "snow-session.vosr") }, JsonOpts)));
                return;

            case "/record/status":
                req.Completion.TrySetResult((200, JsonSerializer.Serialize(new { ok = true, active = SnowSessionRecording.IsActive, folder = SnowSessionRecording.ActiveFolder }, JsonOpts)));
                return;

            case "/scenario/run":
                req.Completion.TrySetResult(HandleScenario(root));
                return;

            case "/renderdoc/capture":
                uint frames = (uint)Math.Clamp(GetInt(root, "frames", 1), 1, 8);
                string rdTag = Sanitize(GetStr(root, "tag", "vostok"));
                Directory.CreateDirectory(CapturesRoot);
                string tpl = Path.Combine(CapturesRoot, $"rdc_{DateTime.Now:yyyyMMdd-HHmmss}_{rdTag}");
                bool rdOk = RenderDocBridge.Trigger(tpl, frames, out uint prevCnt, out string rdMsg);
                RenderDocBridge.TryGetLatestCapture(out string latestRdc, out ulong ts);
                req.Completion.TrySetResult((rdOk ? 200 : 400, JsonSerializer.Serialize(new
                {
                    ok = rdOk,
                    available = RenderDocBridge.Available,
                    apiVersion = RenderDocBridge.ApiVersion,
                    previousCaptureCount = prevCnt,
                    currentCaptureCount = RenderDocBridge.CaptureCount,
                    latestCapturePath = latestRdc,
                    latestTimestamp = ts,
                    template = tpl,
                    message = rdMsg
                }, JsonOpts)));
                return;

            default:
                req.Completion.TrySetResult((404, "{\"ok\":false,\"error\":\"Unknown endpoint\"}"));
                return;
        }
    }

    internal static bool HasCameraOverride => camOverride != null;

    private static (int, string) HandleCamera(JsonElement root)
    {
        Camera cam = GameMain.GameScreen?.Cam;
        if (cam == null) return (409, "{\"ok\":false,\"error\":\"No active GameScreen Camera\"}");
        string mode = GetStr(root, "mode", "free").ToLowerInvariant();
        if (mode == "release" || mode == "off")
        {
            if (camOverride != null) cam.Freeze = camOverride.PrevFreeze;
            camOverride = null;
            return (200, "{\"ok\":true,\"mode\":\"released\"}");
        }
        bool prevFreeze = camOverride?.PrevFreeze ?? cam.Freeze;
        camOverride = new CameraOverride
        {
            Mode = mode,
            X = GetFloat(root, "x", mode == "free" ? cam.Position.X : 0f),
            Y = GetFloat(root, "y", mode == "free" ? cam.Position.Y : 0f),
            Zoom = GetFloat(root, "zoom", cam.Zoom),
            TargetItemId = (ushort)Math.Clamp(GetInt(root, "itemId", 0), 0, ushort.MaxValue),
            PrevFreeze = prevFreeze
        };
        ApplyCameraOverride();
        return (200, JsonSerializer.Serialize(new { ok = true, mode, position = new { cam.Position.X, cam.Position.Y }, cam.Zoom }, JsonOpts));
    }

    private static (int, string) HandleTime(JsonElement root)
    {
        if (root.TryGetProperty("paused", out _))
            diagPaused = GetBool(root, "paused", diagPaused);
        if (root.TryGetProperty("timeScale", out _))
            diagTimeScale = Math.Clamp(GetFloat(root, "timeScale", 1f), 0.05f, 1.0f);
        int step = GetInt(root, "stepFrames", 0);
        if (step > 0)
        {
            diagPaused = true;
            diagStepFrames += Math.Clamp(step, 1, 120);
        }
        return (200, JsonSerializer.Serialize(new
        {
            ok = true,
            paused = diagPaused,
            timeScale = diagTimeScale,
            pendingSteps = diagStepFrames
        }, JsonOpts));
    }

    private static void HandleCaptureFrame(JsonElement root, PendingRequest req)
    {
        string tag = Sanitize(GetStr(root, "tag", "frame"));
        bool finalOnly = GetBool(root, "finalOnly", false);
        bool lightXray = GetBool(root, "lightXray", false);
        bool full = !finalOnly && !lightXray && GetBool(root, "fullStages", true);
        bool stage1 = !lightXray && GetBool(root, "stage1", false);
        string customDir = GetStr(root, "outDir", "");
        string dir = !string.IsNullOrWhiteSpace(customDir) ? customDir : Path.Combine(CapturesRoot, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}_{tag}");
        Directory.CreateDirectory(dir);
        bool armed = GpuPipelineProbe.ArmForDiag(dir, tag, full, (outDir, stageCount, ok) =>
        {
            GpuPipelineProbe.FlushPendingSaves();
            DiagnosticAudit.Report audit = null;
            try
            {
                audit = WriteFrameSidecar(outDir);
            }
            catch { }
            string primaryPng = Path.Combine(outDir, (lightXray ? tag + "_raw" : (stage1 ? tag + "_clean" : (full ? "09_postprocess_composed" : tag))) + ".png");
            req.Completion.TrySetResult((ok ? 200 : 500, JsonSerializer.Serialize(new
            {
                ok,
                dir = outDir,
                framePng = primaryPng,
                xrayPng = lightXray ? Path.Combine(outDir, tag + "_xray.png") : null,
                overlayPng = stage1 ? Path.Combine(outDir, tag + "_overlay.png") : null,
                macroCleanPng = stage1 ? Path.Combine(outDir, tag + "_macro4x_clean.png") : null,
                macroPass1Png = stage1 ? Path.Combine(outDir, tag + "_macro4x_pass1.png") : null,
                pass1BootPixels = stage1 ? GpuPipelineProbe.LastStage1Pass1BootPixels : 0,
                backbufferPng = Path.Combine(outDir, (full ? "10_backbuffer_final" : tag) + ".png"),
                stages = stageCount,
                auditPassed = audit?.Passed ?? false,
                auditErrors = audit?.ErrorCount ?? 0,
                auditWarnings = audit?.WarningCount ?? 0
            }, JsonOpts)));
        }, stage1Diag: stage1, finalOnly: finalOnly, lightXray: lightXray);
        if (!armed)
            req.Completion.TrySetResult((409, "{\"ok\":false,\"error\":\"Cannot arm frame capture (not in GameScreen or capture busy)\"}"));
    }

    private static void HandleCaptureSequence(JsonElement root, PendingRequest req)
    {
        if (activeSeq != null)
        {
            req.Completion.TrySetResult((409, "{\"ok\":false,\"error\":\"Sequence capture already running\"}"));
            return;
        }
        string tag = Sanitize(GetStr(root, "tag", "seq"));
        int frames = Math.Clamp(GetInt(root, "frames", 8), 1, 60);
        int stride = Math.Clamp(GetInt(root, "stride", 4), 1, 60);
        bool full = GetBool(root, "fullStages", false);
        bool stage1 = GetBool(root, "stage1", false);
        string customDir = GetStr(root, "outDir", "");
        string dir = !string.IsNullOrWhiteSpace(customDir) ? customDir : Path.Combine(CapturesRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}_{tag}_seq");
        Directory.CreateDirectory(dir);
        activeSeq = new SequenceJob
        {
            Dir = dir,
            Tag = tag,
            TotalFrames = frames,
            Stride = stride,
            FullStages = full,
            Stage1Diag = stage1,
            Completion = req.Completion
        };
    }

    private static (int, string) HandleScenario(JsonElement root)
    {
        string action = GetStr(root, "action", "").ToLowerInvariant();
        switch (action)
        {
            case "weather":
                string cmdArgs = GetStr(root, "args", "");
                string[] parts = cmdArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) return (400, "{\"ok\":false,\"error\":\"Missing weather args\"}");
                string res = WeatherCommands.Execute(parts, Character.Controlled);
                return (200, JsonSerializer.Serialize(new { ok = true, output = res }, JsonOpts));

            case "character_move":
                if (Character.Controlled == null) return (409, "{\"ok\":false,\"error\":\"No controlled character\"}");
                float dur = Math.Clamp(GetFloat(root, "seconds", 1.5f), 0.05f, 12f);
                bool mvLeft = GetBool(root, "left", false);
                bool mvRight = GetBool(root, "right", true);
                int aimDir = GetInt(root, "aimDir", mvRight ? 1 : (mvLeft ? -1 : 1));
                activeMove = new MoveScenario
                {
                    EndTime = Timing.TotalTime + dur,
                    Left = mvLeft,
                    Right = mvRight,
                    Run = GetBool(root, "run", false),
                    Crouch = GetBool(root, "crouch", false),
                    Ragdoll = GetBool(root, "ragdoll", false),
                    Jump = GetBool(root, "jump", false),
                    Aim = GetBool(root, "aim", false),
                    Use = GetBool(root, "use", false),
                    Shoot = GetBool(root, "shoot", false),
                    AimDir = aimDir,
                    AimX = Math.Clamp(GetFloat(root, "aimX", 0.82f), 0.5f, 1f),
                    AimY = Math.Clamp(GetFloat(root, "aimY", 0.50f), 0.15f, 0.85f)
                };
                return (200, JsonSerializer.Serialize(new { ok = true, duration = dur, aimDir }, JsonOpts));

            case "board_vehicle":
            {
                Character pch = Character.Controlled;
                if (pch == null || pch.Removed) return (409, "{\"ok\":false,\"error\":\"No controlled character\"}");
                bool exit = GetBool(root, "exit", false);
                ushort targetId = (ushort)GetInt(root, "id", 0);
                Item veh = FindVehicle(targetId);
                if (veh == null) return (404, "{\"ok\":false,\"error\":\"No WeatherBov vehicle found\"}");
                byte seat = exit ? Vostok.Vehicles.Core.VehicleSeats.Exit : (byte)Math.Clamp(GetInt(root, "seat", 0), 0, 9);
                bool accepted = GameMain.NetworkMember != null;
                if (accepted)
                    Vostok.Vehicles.Input.VehicleSeatChannel.Send(veh.ID, seat);
                else
                    accepted = Vostok.Vehicles.Plugin.AcceptLocalSeatCommand(pch, veh.ID, seat);
                bool seated = Vostok.Vehicles.Physics.VostokVehicleRiderComponent.TryGetSeat(pch, out Item seatedVeh, out int curSeat) && seatedVeh == veh;
                bool boarding = Vostok.Vehicles.Physics.VehicleBoardingService.IsBoarding(pch);
                return (200, JsonSerializer.Serialize(new { ok = true, vehicleId = veh.ID, prefab = veh.Prefab.Identifier.Value, seat, accepted, seated, curSeat = seated ? curSeat : -1, boarding }, JsonOpts));
            }

            case "vehicle_ignition":
            {
                Character pch = Character.Controlled;
                if (pch == null || pch.Removed) return (409, "{\"ok\":false,\"error\":\"No controlled character\"}");
                ushort targetId = (ushort)GetInt(root, "id", 0);
                Item veh = FindVehicle(targetId);
                if (veh == null) return (404, "{\"ok\":false,\"error\":\"No WeatherBov vehicle found\"}");
                bool on = GetBool(root, "on", true);
                if (GameMain.NetworkMember != null)
                    Vostok.Vehicles.VehicleIgnitionChannel.Request(veh, on);
                else
                    Vostok.Vehicles.Physics.VehicleIgnition.Command(pch, veh, on);
                var comp = veh.GetComponent<Vostok.Vehicles.Physics.VostokVehicleComponent>();
                var fuel = veh.GetComponent<Vostok.Vehicles.Physics.VostokVehicleFuelComponent>();
                return (200, JsonSerializer.Serialize(new
                {
                    ok = true,
                    vehicleId = veh.ID,
                    requested = on,
                    ignitionOn = comp?.IgnitionOn ?? false,
                    ignitionState = comp?.Ignition.State.ToString() ?? "Unknown",
                    hasFuel = fuel == null || fuel.HasFuel,
                    fuel = MathF.Round(fuel?.Fuel ?? -1f, 2)
                }, JsonOpts));
            }

            case "truck_observe":
            {
                Item truck = FindVehicle((ushort)GetInt(root, "id", 0));
                if (truck == null) return (404, "{}");
                return (200, JsonSerializer.Serialize(InspectDrive(truck), JsonOpts));
            }
            case "truck_wreck":
            {
                if (GameMain.NetworkMember != null || !WeatherService.Authority || !SnowRuntime.Ready)
                    return (409, "{}");
                Item truck = FindVehicle((ushort)GetInt(root, "id", 0));
                if (truck?.Prefab.Identifier != "bovc4310") return (404, "{}");
                truck.Condition = 0;
                return (200, "{}");
            }
            case "truck_spawn":
            {
                if (GameMain.NetworkMember != null || !WeatherService.Authority || !SnowRuntime.Ready)
                    return (409, "{}");
                var spawn = new Vector2(GetFloat(root, "x", 0), GetFloat(root, "y", 0));
                Item truck = new Item(ItemPrefab.Prefabs["bovc4310".ToIdentifier()], spawn, null);
                return (200, JsonSerializer.Serialize(new { id = truck.ID }, JsonOpts));
            }
            case "vehicle_drive":
            {
                ushort targetId = (ushort)GetInt(root, "id", 0);
                Item veh = FindVehicle(targetId);
                if (veh == null) return (404, "{\"ok\":false,\"error\":\"No WeatherBov vehicle found\"}");
                float driveDur = Math.Clamp(GetFloat(root, "seconds", 3.0f), 0.05f, 20f);
                sbyte throttle = (sbyte)Math.Clamp(GetInt(root, "throttle", 1), -1, 1);
                byte brake = (byte)Math.Clamp(GetInt(root, "brake", 0), 0, 255);
                sbyte steering = (sbyte)Math.Clamp(GetInt(root, "steering", 0), -1, 1);
                activeVehicleDrive = new VehicleDriveScenario
                {
                    EndTime = Timing.TotalTime + driveDur,
                    ItemId = veh.ID,
                    Throttle = throttle,
                    Brake = brake,
                    Steering = steering
                };
                return (200, JsonSerializer.Serialize(new { ok = true, vehicleId = veh.ID, throttle, brake, steering, duration = driveDur }, JsonOpts));
            }

            case "equip_flashlight":
            {
                Character fch = Character.Controlled;
                if (fch?.Inventory == null || fch.Removed) return (409, "{\"ok\":false,\"error\":\"No controlled character\"}");
                Item fl = fch.Inventory.FindItemByIdentifier("flashlight".ToIdentifier(), recursive: true);
                if (fl == null) return (404, "{\"ok\":false,\"error\":\"No flashlight in inventory\"}");
                Item existingBat = fl.OwnInventory?.FindItemByIdentifier("batterycell".ToIdentifier(), recursive: true);
                if (existingBat == null)
                {
                    Item looseBat = fch.Inventory.FindItemByIdentifier("batterycell".ToIdentifier(), recursive: true);
                    if (looseBat != null && fl.OwnInventory != null)
                    {
                        fl.OwnInventory.TryPutItem(looseBat, fch, createNetworkEvent: true);
                        existingBat = looseBat;
                    }
                }
                int rhSlot = fch.Inventory.FindLimbSlot(InvSlotType.RightHand);
#if SNOW_RD
                // The native flashlight also fits the head slot, freeing both hands for the shovel.
                if (GetBool(root, "head", false)) rhSlot = fch.Inventory.FindLimbSlot(InvSlotType.Head);
#endif
                bool moved = rhSlot >= 0 && fch.Inventory.TryPutItem(fl, rhSlot, allowSwapping: true, allowCombine: false, user: fch, createNetworkEvent: true);
                LightComponent lc = fl.GetComponent<LightComponent>();
                if (lc != null) lc.IsOn = GetBool(root, "on", true);
                return (200, JsonSerializer.Serialize(new
                {
                    ok = true,
                    moved,
                    rhSlot,
                    itemId = fl.ID,
                    hasBattery = existingBat != null,
                    batteryCondition = existingBat != null ? MathF.Round(existingBat.Condition, 1) : 0f,
                    lightIsOn = lc?.IsOn ?? false,
                    voltage = lc != null ? MathF.Round(lc.Voltage, 2) : 0f
                }, JsonOpts));
            }

            case "equip_flare":
            {
                Character fch = Character.Controlled;
                if (fch?.Inventory == null || fch.Removed) return (409, "{\"ok\":false,\"error\":\"No controlled character\"}");
                Item flare = fch.Inventory.FindItemByIdentifier("flare".ToIdentifier(), recursive: true);
                if (flare == null) return (404, "{\"ok\":false,\"error\":\"No flare in inventory\"}");
                string hand = GetStr(root, "hand", "right");
                InvSlotType slotType = hand.Equals("left", StringComparison.OrdinalIgnoreCase) ? InvSlotType.LeftHand : InvSlotType.RightHand;
                int slot = fch.Inventory.FindLimbSlot(slotType);
                bool moved = slot >= 0 && fch.Inventory.TryPutItem(flare, slot, allowSwapping: true, allowCombine: false, user: fch, createNetworkEvent: true);
                LightComponent lc = flare.GetComponent<LightComponent>();
                return (200, JsonSerializer.Serialize(new { ok = true, moved, slot, itemId = flare.ID, lightIsOn = lc?.IsOn ?? false }, JsonOpts));
            }

            case "drop_flare":
            {
                Character fch = Character.Controlled;
                if (fch?.Inventory == null || fch.Removed) return (409, "{\"ok\":false,\"error\":\"No controlled character\"}");
                Item flare = fch.Inventory.FindItemByIdentifier("flare".ToIdentifier(), recursive: true);
                if (flare == null) return (404, "{\"ok\":false,\"error\":\"No flare in inventory\"}");
                float offsetX = GetFloat(root, "offsetX", 220f);
                LightComponent lc = flare.GetComponent<LightComponent>();
                flare.Drop(fch, createNetworkEvent: true);
                if (flare.body != null && MathF.Abs(offsetX) > 1f)
                {
                    Vector2 shifted = flare.body.SimPosition + new Vector2(FarseerPhysics.ConvertUnits.ToSimUnits(offsetX), FarseerPhysics.ConvertUnits.ToSimUnits(24f));
                    flare.body.SetTransform(shifted, 0f);
                    flare.body.LinearVelocity = Vector2.Zero;
                }
                return (200, JsonSerializer.Serialize(new { ok = true, itemId = flare.ID, lightIsOn = lc?.IsOn ?? false, offsetX }, JsonOpts));
            }

            case "teleport_character":
                Character ch = Character.Controlled;
                if (ch == null || ch.Removed) return (409, "{\"ok\":false,\"error\":\"No controlled character\"}");
                float tx = GetFloat(root, "x", ch.WorldPosition.X);
                float ty = GetFloat(root, "y", ch.WorldPosition.Y);
                ch.TeleportTo(new Vector2(tx, ty));
                return (200, JsonSerializer.Serialize(new { ok = true, pos = new { x = tx, y = ty } }, JsonOpts));

            case "snow_reset":
                if (SnowRuntime.Field == null || !WeatherService.Authority)
                    return (409, "{\"ok\":false,\"error\":\"SnowRuntime not ready or client lacks authority\"}");
                float depth = Math.Clamp(GetFloat(root, "depth", 0.45f), 0.05f, 2.0f);
                float density = Math.Clamp(GetFloat(root, "density", 135f), 85f, 450f);
                SnowRuntime.Field.SeedEquilibrium(depth, WeatherService.Current.Wind.X, density);
                return (200, JsonSerializer.Serialize(new { ok = true, depth, density }, JsonOpts));

            case "skip_cinematic":
                Cinematics.CinematicClient.Skip(Array.Empty<string>());
                return (200, "{\"ok\":true,\"action\":\"skip_cinematic\"}");

            case "stop_cinematics":
            {
                int stopped = Cinematics.CinematicClient.StopAll();
                Intro.IntroDirectorClient.RequestSkip();
                return (200, JsonSerializer.Serialize(new { ok = true, action = "stop_cinematics", stopped, remaining = Cinematics.CinematicClient.ActiveViewCount }, JsonOpts));
            }

            case "intro_status":
                return (200, JsonSerializer.Serialize(new
                {
                    ok = true,
                    serverState = Intro.IntroDirectorServer.State.ToString(),
                    serverSteps = Intro.IntroDirectorServer.StepCount,
                    serverDiag = Intro.IntroDirectorServer.DiagReason,
                    serverElapsed = MathF.Round(Intro.IntroDirectorServer.ElapsedSec, 3),
                    serverEpoch = Intro.IntroDirectorServer.Epoch,
                    serverSeed = Intro.IntroDirectorServer.Seed,
                    disembarkedMask = Intro.IntroDirectorServer.DisembarkedMask,
                    heliCond = MathF.Round(Intro.IntroDirectorServer.LastHeliCond, 1),
                    heliGrounded = Intro.IntroDirectorServer.LastHeliGrounded,
                    heliCritical = Intro.IntroDirectorServer.LastHeliCritical,
                    heliDx = MathF.Round(Intro.IntroDirectorServer.LastHeliPos.X - Intro.IntroDirectorServer.Anchor.PadCenterMetres.X, 2),
                    heliDy = MathF.Round(Intro.IntroDirectorServer.LastHeliPos.Y - Intro.IntroDirectorServer.Anchor.PadGroundYMetres, 2),
                    clientState = Intro.IntroDirectorClient.ActiveState.ToString(),
                    clientElapsed = MathF.Round(Intro.IntroDirectorClient.LocalElapsed, 3),
                    cameraActive = Intro.IntroDirectorClient.IsCameraActive,
                    blocksInput = Intro.IntroDirectorClient.BlocksInput,
                    rttMs = MathF.Round(Intro.IntroDirectorClient.SmoothedRttMs, 1),
                    timeScale = MathF.Round(Intro.IntroDirectorClient.TimeScale, 3)
                }, JsonOpts));

            case "intro_restart":
                if (Intro.IntroDirectorServer.Authority) Intro.IntroDirectorServer.RestartNow();
                return (200, JsonSerializer.Serialize(new { ok = true, serverState = Intro.IntroDirectorServer.State.ToString() }, JsonOpts));

            case "intro_skip":
                Intro.IntroDirectorClient.RequestSkip();
                return (200, JsonSerializer.Serialize(new { ok = true, clientState = Intro.IntroDirectorClient.ActiveState.ToString() }, JsonOpts));

#if SNOW_RD
            case "snow_series":
                return SnowSeries.Start(root);
#endif
            case "reset_timings":
                FrameCosts.Clear();
                WeatherClient.ResetTimingWindow();
                return (200, JsonSerializer.Serialize(new { ok = true, action = "reset_timings" }, JsonOpts));

            case "unpause":
            case "dismiss_ui":
                DebugConsole.IsOpen = false;
                DebugConsole.Paused = false;
                if (GUI.PauseMenuOpen) GUI.TogglePauseMenu();
                GUI.SettingsMenuOpen = false;
                foreach (var component in GUIMessageBox.MessageBoxes.ToArray())
                    if (component is GUIMessageBox box && !box.Closed) box.Close();
                Rp.ActPanel.Hide();
                Rp.SearchPanel.Shut();
                Inv.InvUi.Close();
                return (200, JsonSerializer.Serialize(new { ok = true, paused = GameMain.Instance?.Paused ?? false }, JsonOpts));

            case "console":
                string cArgs = GetStr(root, "args", "");
                if (string.IsNullOrWhiteSpace(cArgs)) return (400, "{\"ok\":false,\"error\":\"Missing console args\"}");
                if (GameMain.Client != null && GetBool(root, "server", false))
                    GameMain.Client.SendConsoleCommand(cArgs);
                else
                    DebugConsole.ExecuteCommand(cArgs);
                return (200, JsonSerializer.Serialize(new { ok = true, command = cArgs }, JsonOpts));

            case "debug_overlay":
                string modeArgs = GetStr(root, "mode", "off");
                SnowDebugOverlay.HandleCommand(modeArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                return (200, JsonSerializer.Serialize(new { ok = true, mode = modeArgs }, JsonOpts));

            case "build_drift":
                if (SnowRuntime.Field == null || !WeatherService.Authority)
                    return (409, "{\"ok\":false,\"error\":\"SnowRuntime not ready or client lacks authority\"}");
                float dX = GetFloat(root, "x", Character.Controlled != null ? WeatherMap.Local(Character.Controlled.WorldPosition).X + 2.5f : 0f);
                float dY = GetFloat(root, "y", Character.Controlled != null ? WeatherMap.Local(Character.Controlled.WorldPosition).Y : 0f);
                float dHeight = Math.Clamp(GetFloat(root, "height", 1.45f), 0.25f, 2.2f);
                float dHalfW = Math.Clamp(GetFloat(root, "halfWidth", 2.8f), 0.8f, 6.0f);
                for (int pass = 0; pass < 4; pass++)
                    SnowRuntime.Field.Deposit(new Vec2(dX, dY + 0.5f), dHalfW * (1f - pass * 0.14f), dHeight * 0.32f);
                return (200, JsonSerializer.Serialize(new { ok = true, x = dX, height = dHeight, halfWidth = dHalfW }, JsonOpts));

            case "lab_steam_notice":
            {
                if (Screen.Selected == GameMain.MainMenuScreen)
                    foreach (var component in GUIMessageBox.MessageBoxes.ToArray())
                        if (component is GUIMessageBox box && box.Text?.Text?.ToString().Contains("Steam") == true && box.Buttons.Count == 1)
                            box.Close();
                return (200, "{}");
            }
            case "lab_join_round":
            {
                if (Screen.Selected == GameMain.NetLobbyScreen && GameMain.Client?.GameStarted == true)
                    GameMain.Client.SendJoinOngoingRequest(null);
                return (200, "{}");
            }
            case "connect_local_mp":
            {
                int port = GetInt(root, "port", NetConfig.DefaultPort);
                int ownerKey = GetInt(root, "ownerKey", 0);
                string name = GetStr(root, "name", "client1");
                Option<int> keyOpt = ownerKey != 0 ? Option<int>.Some(ownerKey) : Option<int>.None();
                GameMain.Client = new GameClient(name, new LidgrenEndpoint(IPAddress.Loopback, port), "localhost", keyOpt);
                return (200, JsonSerializer.Serialize(new { ok = true, port, hasOwnerKey = ownerKey != 0 }, JsonOpts));
            }

            case "host_local_mp":
            {
                int port = GetInt(root, "port", NetConfig.DefaultPort);
                int queryPort = GetInt(root, "queryPort", NetConfig.DefaultQueryPort);
                int ownerKey = GetInt(root, "ownerKey", 133742);
                if (ownerKey <= 0) ownerKey = 133742;
                string name = GetStr(root, "name", "client1");
                string srvName = GetStr(root, "serverName", "VostokStage1MP");
                string srvExe = Path.Combine(Directory.GetCurrentDirectory(), OperatingSystem.IsWindows() ? "DedicatedServer.exe" : "DedicatedServer");
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = srvExe,
                    WorkingDirectory = Directory.GetCurrentDirectory(),
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                foreach (string a in new[]
                {
                    "-name", srvName,
                    "-port", port.ToString(CultureInfo.InvariantCulture),
                    "-queryport", queryPort.ToString(CultureInfo.InvariantCulture),
                    "-public", "False",
                    "-nopassword",
                    "-maxplayers", "4",
                    "-ownerkey", ownerKey.ToString(CultureInfo.InvariantCulture),
                    "-lenienthandshake"
                }) psi.ArgumentList.Add(a);
                bool trace = Environment.GetEnvironmentVariable("VOSTOK_DIAG_READONLY_PREFS") == "1";
                psi.RedirectStandardOutput = psi.RedirectStandardError = trace;
                ChildServerRelay.Start(psi);
                if (trace)
                {
                    var server = ChildServerRelay.Process;
                    _ = SaveServerStream(server.StandardOutput, Path.Combine(CapturesRoot, "server-stdout.log"));
                    _ = SaveServerStream(server.StandardError, Path.Combine(CapturesRoot, "server-stderr.log"));
                }
                if (trace && GetBool(root, "deferConnect", false))
                    return (200, JsonSerializer.Serialize(new { ok = true, port, hosted = true }, JsonOpts));
                Thread.Sleep(1500);
                GameMain.Client = new GameClient(name, new LidgrenEndpoint(IPAddress.Loopback, port), srvName, Option<int>.Some(ownerKey));
                return (200, JsonSerializer.Serialize(new { ok = true, port, ownerKey, hosted = true }, JsonOpts));
            }

            case "teleport_mp":
            {
                if (GameMain.Client?.ClientPeer == null)
                    return (409, "{\"ok\":false,\"error\":\"Not connected to MP server\"}");
                float wx = GetFloat(root, "x", 0f);
                float wy = GetFloat(root, "y", 0f);
                IWriteMessage msg = new WriteOnlyMessage();
                msg.WriteByte((byte)ClientPacketHeader.SERVER_COMMAND);
                msg.WriteUInt16((ushort)ClientPermissions.ConsoleCommands);
                msg.WriteString("teleportcharacter");
                msg.WriteSingle(wx);
                msg.WriteSingle(wy);
                GameMain.Client.ClientPeer.Send(msg, DeliveryMethod.Reliable);
                return (200, JsonSerializer.Serialize(new { ok = true, worldX = wx, worldY = wy }, JsonOpts));
            }

            case "inspect_shovel":
            {
                var actor = Character.Controlled;
                var inv = actor?.Inventory;
                var tool = inv?.FindItemByIdentifier("vostok_snow_shovel".ToIdentifier(), recursive:false);
                if (tool != null && GetBool(root,"equip",false) && !actor.HasEquippedItem(tool))
                    inv.TryPutItem(tool,actor,new List<InvSlotType> {InvSlotType.RightHand | InvSlotType.LeftHand},createNetworkEvent:true);
                var blade = tool?.GetComponent<VostokSnowShovel>();
                return (200, JsonSerializer.Serialize(new { found=blade!=null, equipped=tool!=null && actor.HasEquippedItem(tool),
                    stroke=blade?.StrokeId, load=blade?.DisplayVolume, kg=blade?.CarriedMassKg,
                    flights=SnowRuntime.Field?.Flights.Count }, JsonOpts));
            }
            case "airfield_actor":
            case "airfield_spawn":
            case "airfield_passenger":
            case "airfield_gear":
            case "airfield_fly":
            case "airfield_observe":
                return Airfield(root,action);
            case "start_sandbox":
                return StartSandboxRound(GetStr(root, "sub", "ВОСТОК-10"), GetStr(root, "seed", "vostok_diag_1"));

            case "find_snowy_hatch":
            {
                SnowField field = SnowRuntime.Field;
                if (field == null || Submarine.MainSub == null)
                    return (409, "{\"ok\":false,\"error\":\"SnowField or Submarine not ready\"}");
                var hatches = new List<object>();
                foreach (Gap gap in Gap.GapList)
                {
                    if (gap.Removed || gap.Submarine != Submarine.MainSub || gap.ConnectedDoor == null) continue;
                    Door d = gap.ConnectedDoor;
                    if (!d.IsHorizontal || d.Impassable || d.IsBroken) continue;
                    Rectangle gr = gap.Rect;
                    WeatherRect r = new(gr.X / 100f, (gr.Y - gr.Height) / 100f, (gr.X + gr.Width) / 100f, gr.Y / 100f);
                    float maxDepth = 0f;
                    int gateNodes = 0, indoorBelow = 0;
                    for (int i = 0; i < field.Topology.Nodes.Length; i++)
                    {
                        ref readonly SnowTopologyNode nd = ref field.Topology.Nodes[i];
                        if (nd.IsGate && nd.X >= r.Left - 0.1f && nd.X <= r.Right + 0.1f && MathF.Abs(nd.GroundY - r.Top) < 0.6f)
                        {
                            gateNodes++;
                            if (field.HBack[i] > maxDepth) maxDepth = field.HBack[i];
                        }
                        if (nd.IsIndoorReceiver && nd.X >= r.Left - 2.4f && nd.X <= r.Right + 2.4f && nd.GroundY < r.Bottom && nd.GroundY > r.Bottom - 24.5f)
                            indoorBelow++;
                    }
                    hatches.Add(new
                    {
                        itemId = d.Item.ID,
                        prefab = d.Item.Prefab.Identifier.Value,
                        worldX = MathF.Round(d.Item.WorldPosition.X, 1),
                        worldY = MathF.Round(d.Item.WorldPosition.Y, 1),
                        localX = MathF.Round(0.5f * (r.Left + r.Right), 2),
                        localY = MathF.Round(r.Top, 2),
                        openState = MathF.Round(d.OpenState, 3),
                        isOpen = d.IsOpen,
                        gateNodes,
                        maxDepth = MathF.Round(maxDepth, 3),
                        indoorBelow
                    });
                }
                return (200, JsonSerializer.Serialize(new { ok = true, count = hatches.Count, hatches }, JsonOpts));
            }

            case "set_door":
            {
                ushort doorId = (ushort)GetInt(root, "id", 0);
                bool open = GetBool(root, "open", true);
                Item item = Entity.FindEntityByID(doorId) as Item;
                Door door = item?.GetComponent<Door>();
                if (door == null) return (404, "{\"ok\":false,\"error\":\"Door not found\"}");
                if (GameMain.Client != null)
                    GameMain.Client.SendConsoleCommand($"weather door {doorId} {(open ? "open" : "close")}");
                else
                {
                    if (open) door.Stuck = 0f;
                    door.SetState(open, isNetworkMessage: false, sendNetworkMessage: true, forcedOpen: true);
                }
                return (200, JsonSerializer.Serialize(new { ok = true, itemId = doorId, isOpen = door.IsOpen, openState = MathF.Round(door.OpenState, 3) }, JsonOpts));
            }

            case "find_world_spots":
            {
                SnowField field = SnowRuntime.Field;
                WeatherGrid grid = WeatherService.Grid;
                var barrels = new List<object>();
                var extDoors = new List<object>();
                var vehicles = new List<object>();
                foreach (Item it in Item.ItemList)
                {
                    if (it == null || it.Removed || it.ParentInventory != null) continue;
                    string idStr = it.Prefab.Identifier.Value;
                    if (WeatherBov.IsVehicle(it))
                    {
                        Vector2 doorW = it.WorldPosition;
                        if (Vehicles.Core.VehicleGeometry.For(it)?.SeatCount > 3)
                            doorW = Vehicles.Physics.VehicleBoardingService.Hatch(it, 3);
                        vehicles.Add(new
                        {
                            itemId = it.ID,
                            prefab = idStr,
                            worldX = MathF.Round(it.WorldPosition.X, 1),
                            worldY = MathF.Round(it.WorldPosition.Y, 1),
                            doorWorldX = MathF.Round(doorW.X, 1),
                            doorWorldY = MathF.Round(doorW.Y, 1)
                        });
                        continue;
                    }
                    if (idStr.Contains("barrel", StringComparison.OrdinalIgnoreCase))
                    {
                        Vec2 loc = WeatherMap.Local(it.WorldPosition);
                        float exp = grid != null && grid.Bounds.Contains(loc.X, loc.Y) ? grid.ExposureAt(loc.X, loc.Y) : 0f;
                        int near = field?.FindCover(new Vec2(loc.X, loc.Y - 0.5f), 0.85f) ?? -1;
                        if (exp > 0.15f || near >= 0)
                            barrels.Add(new { itemId = it.ID, prefab = idStr, on = it.GetComponent<LightComponent>()?.IsOn,
                                enabled = it.GetComponent<LightComponent>()?.Light?.Enabled,
                                heatWatts = Vostok.Thermal.ThermalMap.SourcePower(it),
                                meltedKg = Vostok.Thermal.ThermalMap.MeltedMass(it),
                                meltFilm = near >= 0 ? field.MeltFilm[near] : 0,
                                nearFlux = WeatherService.Authority ? Vostok.Thermal.ThermalMap.RadiationAt(it.WorldPosition + new Vector2(72, 90)) : 0f,
                                farFlux = WeatherService.Authority ? Vostok.Thermal.ThermalMap.RadiationAt(it.WorldPosition + new Vector2(460, 90)) : 0f,
                                radiance = Vostok.Fire.BarrelFire.Radiance(it), wet = it.InWater, condition = it.Condition, worldX = MathF.Round(it.WorldPosition.X, 1), worldY = MathF.Round(it.WorldPosition.Y, 1), depth = near >= 0 ? MathF.Round(field.HBack[near], 3) : 0f, spriteDepth = it.SpriteDepth });
                    }
                    if (it.GetComponent<Door>() is { IsHorizontal: false, Impassable: false, IsBroken: false } vd)
                    {
                        Vec2 loc = WeatherMap.Local(it.WorldPosition);
                        float expL = grid != null && grid.Bounds.Contains(loc.X - 0.85f, loc.Y) ? grid.ExposureAt(loc.X - 0.85f, loc.Y) : 0f;
                        float expR = grid != null && grid.Bounds.Contains(loc.X + 0.85f, loc.Y) ? grid.ExposureAt(loc.X + 0.85f, loc.Y) : 0f;
                        float exp = MathF.Max(expL, expR);
                        float snowL = field != null && field.SampleUnderfoot(new Vec2(loc.X - 0.85f, loc.Y - 0.65f), 1.6f, out float hbL, out _, out _, out _, out _) ? hbL : 0f;
                        float snowR = field != null && field.SampleUnderfoot(new Vec2(loc.X + 0.85f, loc.Y - 0.65f), 1.6f, out float hbR, out _, out _, out _, out _) ? hbR : 0f;
                        float maxSnow = MathF.Max(snowL, snowR);
                        if (maxSnow >= 0.08f && exp > 0.05f)
                            extDoors.Add(new { itemId = it.ID, prefab = idStr, worldX = MathF.Round(it.WorldPosition.X, 1), worldY = MathF.Round(it.WorldPosition.Y, 1), snowL = MathF.Round(snowL, 3), snowR = MathF.Round(snowR, 3), maxSnow = MathF.Round(maxSnow, 3), isOpen = vd.IsOpen });
                    }
                }
                return (200, JsonSerializer.Serialize(new { ok = true, barrels, extDoors, vehicles }, JsonOpts));
            }

            case "hatch_mass_stats":
            {
                SnowField field = SnowRuntime.Field;
                if (field == null) return (409, "{\"ok\":false,\"error\":\"SnowField not ready\"}");
                float cx = GetFloat(root, "localX", 0f);
                float cy = GetFloat(root, "localY", 0f);
                double topMass = 0.0, botMass = 0.0, airborne = 0.0;
                int localCount = 0;
                foreach (int index in field.Flights.Active)
                {
                    ref readonly var drop = ref field.Flights.At(index);
                    if (MathF.Abs(drop.Position.X - cx) > 3.5f ||
                        drop.Position.Y < cy - 24.5f || drop.Position.Y > cy + 1.2f) continue;
                    airborne += drop.Payload.Mass;
                    localCount++;
                }
                float topMax = 0f, botMax = 0f;
                for (int i = 0; i < field.Topology.Nodes.Length; i++)
                {
                    ref readonly SnowTopologyNode nd = ref field.Topology.Nodes[i];
                    if (MathF.Abs(nd.X - cx) > 3.5f) continue;
                    double m = field.Mass(i);
                    if (nd.IsIndoorReceiver && nd.GroundY < cy - 0.1f && nd.GroundY > cy - 24.5f)
                    {
                        botMass += m;
                        if (field.HBack[i] > botMax) botMax = field.HBack[i];
                    }
                    else if (!nd.IsIndoorReceiver && MathF.Abs(nd.GroundY - cy) < 1.2f)
                    {
                        topMass += m;
                        if (field.HBack[i] > topMax) topMax = field.HBack[i];
                    }
                }
                return (200, JsonSerializer.Serialize(new
                {
                    ok = true,
                    topMass = Math.Round(topMass, 6),
                    botMass = Math.Round(botMass, 6),
                    flightMass = Math.Round(airborne, 6),
                    flightCount = localCount,
                    allFlightMass = Math.Round(field.Flights.Mass, 6),
                    topMax = MathF.Round(topMax, 3),
                    botMax = MathF.Round(botMax, 3)
                }, JsonOpts));
            }

            default:
                return (400, JsonSerializer.Serialize(new { ok = false, error = "Unsupported scenario action: " + action }, JsonOpts));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task SaveServerStream(StreamReader reader, string path)
    {
        try
        {
            using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(output) { AutoFlush = true };
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                await writer.WriteLineAsync(line).ConfigureAwait(false);
        }
        catch (IOException ex) { DebugConsole.AddWarning("Isolated server log: " + ex.Message); }
    }

    private static (int, string) StartSandboxRound(string subQuery, string seedStr)
    {
        SubmarineInfo.RefreshSavedSubs();
        SubmarineInfo chosen = null;
        foreach (SubmarineInfo s in SubmarineInfo.SavedSubmarines)
        {
            if (s.Name.Equals(subQuery, StringComparison.OrdinalIgnoreCase)) { chosen = s; break; }
        }
        if (chosen == null)
        {
            foreach (SubmarineInfo s in SubmarineInfo.SavedSubmarines)
            {
                if (s.Name.Contains(subQuery, StringComparison.OrdinalIgnoreCase)) { chosen = s; break; }
            }
        }
        if (chosen == null)
            return (404, JsonSerializer.Serialize(new { ok = false, error = "Submarine not found: " + subQuery }, JsonOpts));
        var session = new GameSession(chosen, GameModePreset.DevSandbox);
        GameMain.GameSession = session;
        session.StartRound(seedStr);
        GameMain.GameScreen?.Select();
        return (200, JsonSerializer.Serialize(new { ok = true, sub = chosen.Name, seed = seedStr }, JsonOpts));
    }

    private static DiagnosticAudit.Report WriteFrameSidecar(string outDir)
    {
        var audit = DiagnosticAudit.Run();
        File.WriteAllText(Path.Combine(outDir, "audit.json"), JsonSerializer.Serialize(audit, JsonOpts));
        File.WriteAllText(Path.Combine(outDir, "world_slice.json"), JsonSerializer.Serialize(BuildWorldInspect(null), JsonOpts));
        return audit;
    }

    private static object BuildStatus()
    {
        Camera cam = GameMain.GameScreen?.Cam;
        SnowField snow = SnowRuntime.Field;
        return new
        {
            ok = true,
            pid = Environment.ProcessId,
            port = boundPort,
            mvid = typeof(InEngineDiagHost).Module.ModuleVersionId.ToString("D"),
            gameVersion = GameMain.Version?.ToString() ?? "",
            screen = Screen.Selected?.GetType().Name ?? "none",
            inRound = GameMain.GameSession?.IsRunning == true,
            submarine = Submarine.MainSub?.Info?.Name ?? "",
            authority = WeatherService.Authority,
            weatherActive = WeatherService.Active,
            snowReady = SnowRuntime.Ready,
            fieldSynced = WeatherNetwork.FieldSynced,
            snowHybrid = WeatherNetwork.LiveSnow,
            snowCommit = WeatherNetwork.VerifiedTick,
            snowHot = WeatherNetwork.FastStamps,
            snowFix = WeatherNetwork.Repairs,
            snowReceived = WeatherNetwork.ReceivedBytes,
            snowProgress = WeatherNetwork.Progress,
            topoChains = SnowRuntime.Topology?.Chains.Length ?? 0,
            fieldNodes = snow?.Count ?? 0,
            fieldRevision = snow?.Revision ?? 0,
            snowNodes = snow?.Count ?? 0,
            snowRevision = snow?.Revision ?? 0,
            snowChecksum = snow != null ? snow.ComputeStateChecksum().ToString("X16") : "0",
            snowWireChecksum = snow != null ? snow.ComputeWireChecksum().ToString("X16") : "0",
            snowFlights = snow?.Flights.Count ?? 0,
            snowParticles = WeatherClient.Particles.Count,
            rotorParticles = WeatherClient.Particles.RotorCount,
            contactParticlesEnabled = SnowTuning.EnableContactParticles,
            supportBuilds = SnowContacts.SupportBuilds,
            activeCinematics = Cinematics.CinematicClient.ActiveViewCount,
            muted = diagMuted,
            diagPaused,
            diagTimeScale,
            gcGen0 = GC.CollectionCount(0),
            gcGen1 = GC.CollectionCount(1),
            gcGen2 = GC.CollectionCount(2),
            gcAllocatedBytes = GC.GetTotalAllocatedBytes(false),
            camera = cam == null ? null : new { cam.Position.X, cam.Position.Y, cam.Zoom, cam.DefaultZoom, cam.Freeze },
            controlled = Character.Controlled is { Removed: false } ctrl ? new { id = ctrl.ID, worldX = MathF.Round(ctrl.WorldPosition.X, 1), worldY = MathF.Round(ctrl.WorldPosition.Y, 1) } : null,
            cameraOverride = camOverride?.Mode ?? "none",
            recordingActive = SnowSessionRecording.IsActive,
            renderDocAvailable = RenderDocBridge.Available,
            renderDocVersion = RenderDocBridge.ApiVersion,
            pumpNetworkExceptions = WeatherService.PumpExceptions, pumpCalls = WeatherService.PumpCalls,
            weatherDrawMs = WeatherClient.DrawMilliseconds,
            weatherPrepareMs = WeatherClient.PrepareMilliseconds,
            weatherAtmosphereMs = WeatherClient.AtmosphereMilliseconds,
            frameCosts = FrameCosts.Snapshot(),
            weatherTimings = WeatherClient.GetTimingSnapshot(),
            vfxTimings = WeatherClient.GetVfxMetrics()
        };
    }

    private static object InspectSnowSupport(SnowTopology topology, in SnowTopologyNode node)
    {
        if ((uint)node.Shape >= (uint)topology.Grid.Geometry.Count) return null;
        object match = null;
        foreach (ref readonly var segment in topology.ChainSegments(node.ChainId))
        {
            if (segment.Shape != node.Shape || segment.Flags != node.Flags ||
                node.X <= segment.A.X || node.X >= segment.B.X) continue;
            if (match != null) return null; // Ambiguous fixtures cannot identify a contact.
            match = new
            {
                owner = topology.Grid.Geometry.SnowOwner(segment.Shape),
                surface = topology.Grid.Geometry.SnowSurfaceId(segment.Shape).ToString("X16"),
                flags = (int)segment.Flags,
                segment = new[] { segment.A.X, segment.A.Y, segment.B.X, segment.B.Y }
            };
        }
        return match;
    }

    private static object BuildWorldInspect(WeatherRect? roi)
    {
        Camera cam = GameMain.GameScreen?.Cam;
        WeatherRect rect = roi ?? (cam != null
            ? new WeatherRect(
                (cam.WorldView.X - WeatherMap.DrawFrame.X) / WeatherService.UnitsPerMetre,
                (cam.WorldView.Y - cam.WorldView.Height - WeatherMap.DrawFrame.Y) / WeatherService.UnitsPerMetre,
                (cam.WorldView.X + cam.WorldView.Width - WeatherMap.DrawFrame.X) / WeatherService.UnitsPerMetre,
                (cam.WorldView.Y - WeatherMap.DrawFrame.Y) / WeatherService.UnitsPerMetre)
            : new WeatherRect(-20f, -10f, 20f, 15f));

        var snowSamples = new List<object>(256);
        SnowField snow = SnowRuntime.Field;
        if (snow != null)
        {
            SnowTopology topo = snow.Topology;
            for (int i = 0; i < snow.Count && snowSamples.Count < 400; i++)
            {
                ref readonly SnowTopologyNode c = ref topo.Nodes[i];
                if (c.RightX < rect.Left || c.LeftX > rect.Right || c.GroundY < rect.Bottom - 2f || c.GroundY > rect.Top + 2f) continue;
                snowSamples.Add(new
                {
                    id = i,
                    chain = c.ChainId,
                    displayTread = MathF.Round(snow.DisplayHeight(i, true), 4),
                    support = InspectSnowSupport(topo, in c),
                    x = MathF.Round(c.X, 3),
                    y = MathF.Round(c.GroundY, 3),
                    hBack = MathF.Round(snow.HBack[i], 4),
                    hTread = MathF.Round(snow.HTread[i], 4),
                    hFront = MathF.Round(snow.FrontDepth(i, includePrediction: true), 4),
                    density = MathF.Round(snow.Density[i], 1),
                    activeComp = MathF.Round(snow.ActiveCompaction[i], 3),
                    crust = MathF.Round(snow.Crust[i], 3),
                    frontMask = MathF.Round(snow.FrontMask[i], 3)
                });
            }
        }

        var chars = new List<object>();
        foreach (Character c in Character.CharacterList)
        {
            if (c == null || c.Removed || !c.Enabled) continue;
            Vec2 loc = WeatherMap.Local(c.WorldPosition);
            var feet = new List<object>();
            if (c.AnimController?.Limbs != null)
            {
                foreach (Limb l in c.AnimController.Limbs)
                {
                    if (l == null || l.IsSevered || (l.type != LimbType.LeftFoot && l.type != LimbType.RightFoot)) continue;
                    Vec2 fl = WeatherMap.Local(l.WorldPosition);
                    SnowContacts.TryFootStage1Telemetry(c, l.type, out FootStage1Telemetry ft);
                    feet.Add(new
                    {
                        limb = l.type.ToString(),
                        loadedBootNode = SnowContacts.ObservedLoadedBootNode(c, l.type, snow),
                        x = MathF.Round(fl.X, 3),
                        y = MathF.Round(fl.Y, 3),
                        soleY = MathF.Round(ft.Sole.Y, 4),
                        bearingY = MathF.Round(ft.BearingY, 4),
                        soleMinusBearing = MathF.Round(ft.Sole.Y - ft.BearingY, 4),
                        hBack = MathF.Round(ft.HBack, 4),
                        hTread = MathF.Round(ft.HTread, 4),
                        hFront = MathF.Round(ft.HFront, 4),
                        stanceWeight = MathF.Round(ft.StanceWeight, 3),
                        onGround = ft.OnGround,
                        heelX = MathF.Round(ft.Heel.X, 3),
                        heelY = MathF.Round(ft.Heel.Y, 3),
                        toeX = MathF.Round(ft.Toe.X, 3),
                        toeY = MathF.Round(ft.Toe.Y, 3),
                        vx = MathF.Round(ft.Velocity.X, 2),
                        vy = MathF.Round(ft.Velocity.Y, 2),
                        sink = MathF.Round(ft.Sinkage, 3)
                    });
                }
            }
            chars.Add(new
            {
                id = c.ID,
                name = c.Name,
                controlled = ReferenceEquals(c, Character.Controlled),
                indoors = WeatherService.IndoorAt(c.WorldPosition),
                ragdolled = c.IsRagdolled,
                c.Enabled, c.IsVisible, c.InvisibleTimer, frozen = c.AnimController?.Frozen, simple = c.AnimController?.SimplePhysicsEnabled,
                water = c.AnimController?.InWater, selected = c.SelectedItem?.ID, attached = c.IsAttachedToController(),
                seated = Vehicles.Physics.VostokVehicleRiderComponent.IsSeated(c),
                driven = Vehicles.Animation.HumanoidPoseDriver.IsDriven(c),
                footActive = c.AnimController?.GetLimb(LimbType.LeftFoot)?.body.Enabled,
                footPhysics = c.AnimController?.GetLimb(LimbType.LeftFoot)?.body.PhysEnabled,
                excluded = SnowContacts.ExemptCharacter(c,c.AnimController), inZone = WeatherService.InZone(c.WorldPosition),
                x = MathF.Round(loc.X, 3),
                y = MathF.Round(loc.Y, 3),
                worldX = MathF.Round(c.WorldPosition.X, 1),
                worldY = MathF.Round(c.WorldPosition.Y, 1),
                feet
            });
        }

        var vehicles = new List<object>();
        IReadOnlyList<MapEntity> visible = Submarine.visibleEntities ?? MapEntity.MapEntityList;
        Character ctrl = Character.Controlled;
        for (int i = 0; i < visible.Count; i++)
        {
            if (visible[i] is not Item { Removed: false } item || !WeatherBov.IsVehicle(item)) continue;
            Vec2 vloc = WeatherMap.Local(item.WorldPosition);
            var vcomp = item.GetComponent<Vostok.Vehicles.Physics.VostokVehicleComponent>();
            var vfuel = item.GetComponent<Vostok.Vehicles.Physics.VostokVehicleFuelComponent>();
            var vvis = item.GetComponent<Vostok.Vehicles.VostokVehicleVisualComponent>();
            int sIdx = -1;
            bool isSeatedHere = ctrl != null && Vostok.Vehicles.Physics.VostokVehicleRiderComponent.TryGetSeat(ctrl, out Item sv, out sIdx) && sv == item;
            bool isBoardingHere = ctrl != null && Vostok.Vehicles.Physics.VehicleBoardingService.TryGetVehicle(ctrl, out Item bv) && bv == item;
            float[] wheelOffs = Array.Empty<float>();
            if (vvis != null)
            {
                ReadOnlySpan<float> wo = vvis.MeshMotion.WheelOffsets;
                wheelOffs = new float[wo.Length];
                for (int w = 0; w < wo.Length; w++) wheelOffs[w] = MathF.Round(wo[w], 2);
            }
            float wheelR = vcomp != null ? MathF.Round(vcomp.Spec.Geometry.WheelRadius * item.Scale / 100f, 3) : 0f;
            float snowBaseY = 0f;
            if (snow != null && SnowBearingProfile.TrySampleBearingAt(snow, vloc.X, vloc.Y, out float bearY, out _, out float hBear))
                snowBaseY = MathF.Round(bearY - hBear, 3);
            vehicles.Add(new
            {
                id = item.ID,
                prefab = item.Prefab.Identifier.Value,
                x = MathF.Round(vloc.X, 3),
                y = MathF.Round(vloc.Y, 3),
                worldX = MathF.Round(item.WorldPosition.X, 1),
                worldY = MathF.Round(item.WorldPosition.Y, 1),
                vx = MathF.Round(item.body?.LinearVelocity.X ?? 0f, 2),
                vy = MathF.Round(item.body?.LinearVelocity.Y ?? 0f, 2),
                dir = item.body?.Dir ?? 1f,
                seated = isSeatedHere,
                seatIndex = isSeatedHere ? sIdx : -1,
                boarding = isBoardingHere,
                cabinOpening = Vostok.Vehicles.Physics.VehicleBoardingService.HatchOpening(item, 0),
                ignitionOn = vcomp?.IgnitionOn ?? false,
                ignitionState = vcomp?.Ignition.State.ToString() ?? "Unknown",
                hasFuel = vfuel == null || vfuel.HasFuel,
                fuel = MathF.Round(vfuel?.Fuel ?? -1f, 2),
                wheelRadius = wheelR,
                wheelOffsets = wheelOffs,
                snowBaseY
            });
        }

        WeatherState ws = WeatherService.Current;
        return new
        {
            roi = new { rect.Left, rect.Bottom, rect.Right, rect.Top },
            weather = new { ws.Temperature, windX = ws.Wind.X, windY = ws.Wind.Y, ws.Snowfall, ws.Drifting, ws.Cloud, clockSec = WeatherService.Clock.Seconds },
            weatherEpoch = WeatherService.Epoch,
            topologyEpoch = SnowRuntime.TopologyEpoch,
            snowLayout = snow?.Topology.LayoutHash.ToString("X16"),
            snowVerifiedTick = WeatherNetwork.VerifiedTick,
            snowCount = snowSamples.Count,
            snowSamples,
            characters = chars,
            vehicles
        };
    }

    private static object BuildStage1Sites()
    {
        SnowField snow = SnowRuntime.Field;
        SnowTopology topo = SnowRuntime.Topology;
        if (snow == null || topo == null || topo.Chains.Length == 0)
            return new { ready = false };

        // 1. Find longest continuous pristine flat outdoor snow deck (|slope| <= 0.055, hBack in [0.22..0.44], FrontMask >= 0.85, no gates/stairs/cliffs)
        bool flatFound = false;
        int flatChain = -1;
        int flatRunStartK = 0, flatRunEndK = 0;
        float flatStartX = 0f, flatEndX = 0f, flatLen = 0f, flatGroundY = 0f, flatAvgH = 0f;

        for (int c = 0; c < topo.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref topo.Chains[c];
            if (ch.NodeCount < 40) continue;

            int nodeStart = ch.NodeStart;
            int runStart = -1;
            float sumY = 0f, sumH = 0f;
            int runCount = 0;

            void CloseRun(int runEnd)
            {
                if (runStart < 0 || runEnd <= runStart) { runStart = -1; return; }
                float sx = topo.Nodes[nodeStart + runStart].X;
                float ex = topo.Nodes[nodeStart + runEnd].X;
                float len = ex - sx;
                if (len > flatLen)
                {
                    flatFound = true;
                    flatChain = c;
                    flatRunStartK = runStart;
                    flatRunEndK = runEnd;
                    flatStartX = sx;
                    flatEndX = ex;
                    flatLen = len;
                    flatGroundY = sumY / Math.Max(1, runCount);
                    flatAvgH = sumH / Math.Max(1, runCount);
                }
                runStart = -1;
            }

            for (int k = 0; k < ch.NodeCount; k++)
            {
                int idx = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref topo.Nodes[idx];
                float hb = snow.HBack[idx] * nd.InvNormalY;
                bool ok = nd.StationOwned && !nd.IsGate && !nd.IsStairs && !nd.OneWay &&
                          MathF.Abs(nd.Slope) <= 0.005f &&
                          hb >= 0.22f && hb <= 0.80f &&
                          snow.FrontMask[idx] >= 0.85f &&
                          (!float.IsFinite(nd.Clearance) || nd.Clearance >= 2.1f) &&
                          !snow.Grid.IsInterior(snow.Grid.Index(nd.X, nd.GroundY + 0.6f));
                if (ok && runStart >= 0)
                {
                    ref readonly SnowTopologyNode prev = ref topo.Nodes[idx - 1];
                    if (MathF.Abs(nd.GroundY - prev.GroundY) > 0.10f) ok = false;
                }
                if (ok)
                {
                    if (runStart < 0) { runStart = k; sumY = 0f; sumH = 0f; runCount = 0; }
                    sumY += nd.GroundY;
                    sumH += hb;
                    runCount++;
                }
                else
                {
                    CloseRun(k - 1);
                }
            }
            CloseRun(ch.NodeCount - 1);
        }

        // Choose up to 4 well-separated pristine slots along the flat deck (each with verified groundY and HBack >= 0.23m across [x..x+6m])
        var flatSlots = new List<object>(4);
        if (flatFound && flatChain >= 0)
        {
            ref readonly SnowChain fch = ref topo.Chains[flatChain];
            float usableLen = MathF.Max(0f, flatEndX - flatStartX - 8.0f);
            float spacing = MathF.Min(14.0f, usableLen / 3.2f);
            for (int s = 0; s < 4; s++)
            {
                float targetX = flatStartX + 2.5f + s * MathF.Max(4.5f, spacing);
                int kBest = Math.Clamp(topo.BinarySearchChainX(in fch, targetX), flatRunStartK, flatRunEndK);
                int idx = fch.NodeStart + kBest;
                ref readonly SnowTopologyNode sn = ref topo.Nodes[idx];
                float minH = float.PositiveInfinity;
                for (int j = 0; j < 120 && kBest + j <= flatRunEndK; j++)
                {
                    int jIdx = fch.NodeStart + kBest + j;
                    float jh = snow.HBack[jIdx] * topo.Nodes[jIdx].InvNormalY;
                    if (jh < minH) minH = jh;
                }
                flatSlots.Add(new
                {
                    x = MathF.Round(sn.X, 3),
                    groundY = MathF.Round(sn.GroundY, 3),
                    hBack = MathF.Round(snow.HBack[idx] * sn.InvNormalY, 3),
                    minSpanHBack = MathF.Round(float.IsFinite(minH) ? minH : 0f, 3)
                });
            }
        }

        // 2. Find best climbable ~1.6m snowdrift (hBack in [1.05..2.25] closest to 1.60m) with continuous ramp down to shallow flat deck (<= 0.38m)
        bool driftFound = false;
        int driftChain = -1, driftDir = 1;
        float driftCrestX = 0f, driftCrestY = 0f, driftCrestH = 0f;
        float driftToeX = 0f, driftAppX = 0f, driftAppY = 0f, driftBestScore = float.PositiveInfinity;

        for (int c = 0; c < topo.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref topo.Chains[c];
            if (ch.NodeCount < 60) continue;

            for (int k = 2; k < ch.NodeCount - 2; k++)
            {
                int idx = ch.NodeStart + k;
                ref readonly SnowTopologyNode nd = ref topo.Nodes[idx];
                float hb = snow.HBack[idx] * nd.InvNormalY;
                if (hb < 1.05f || hb > 2.25f) continue;
                if (nd.IsGate || nd.IsStairs || snow.FrontMask[idx] < 0.7f) continue;
                if (float.IsFinite(nd.Clearance) && nd.Clearance < hb + 1.35f) continue;
                if (snow.Grid.IsInterior(snow.Grid.Index(nd.X, nd.GroundY + hb + 0.5f))) continue;

                // Evaluate left approach (dir=+1) and right approach (dir=-1)
                for (int dir = -1; dir <= 1; dir += 2)
                {
                    int toeK = -1;
                    int appK = -1;
                    float appMinH = hb;
                    bool validApproach = true;
                    for (int step = 1; step <= 190; step++)
                    {
                        int ak = k - dir * step;
                        if (ak < 1 || ak >= ch.NodeCount - 1) break;
                        int aIdx = ch.NodeStart + ak;
                        ref readonly SnowTopologyNode an = ref topo.Nodes[aIdx];
                        if (an.IsGate || an.IsStairs) { validApproach = false; break; }
                        float ah = snow.HBack[aIdx] * an.InvNormalY;
                        if (float.IsFinite(an.Clearance) && an.Clearance < ah + 1.35f) { validApproach = false; break; }
                        float distX = MathF.Abs(nd.X - an.X);
                        if (ah < appMinH) appMinH = ah;
                        if (toeK < 0 && ah <= 0.40f)
                            toeK = ak;
                        if (toeK >= 0)
                        {
                            float pastToe = MathF.Abs(topo.Nodes[ch.NodeStart + toeK].X - an.X);
                            if (pastToe >= 0.85f)
                            {
                                appK = ak;
                                if (pastToe >= 1.15f) break;
                            }
                        }
                        else if (distX >= 4.2f && ah <= 0.50f)
                        {
                            appK = ak;
                        }
                    }
                    if (!validApproach || appK < 0) continue;

                    float score = MathF.Abs(hb - 1.58f) + (appMinH > 0.38f ? 0.35f : 0f);
                    if (score < driftBestScore)
                    {
                        driftBestScore = score;
                        driftFound = true;
                        driftChain = c;
                        driftDir = dir;
                        driftCrestX = nd.X;
                        driftCrestY = nd.GroundY;
                        driftCrestH = hb;
                        int tk = toeK >= 0 ? toeK : appK;
                        driftToeX = topo.Nodes[ch.NodeStart + tk].X;
                        ref readonly SnowTopologyNode appNode = ref topo.Nodes[ch.NodeStart + appK];
                        driftAppX = appNode.X;
                        driftAppY = appNode.GroundY;
                    }
                }
            }
        }

        return new
        {
            ready = true,
            helipad = LandingSite(),
            flatDeck = new
            {
                found = flatFound,
                chainId = flatChain,
                startX = MathF.Round(flatStartX, 3),
                endX = MathF.Round(flatEndX, 3),
                midX = MathF.Round(0.5f * (flatStartX + flatEndX), 3),
                length = MathF.Round(flatLen, 2),
                groundY = MathF.Round(flatGroundY, 3),
                avgHBack = MathF.Round(flatAvgH, 3),
                slots = flatSlots
            },
            drift = new
            {
                found = driftFound,
                chainId = driftChain,
                crestX = MathF.Round(driftCrestX, 3),
                crestGroundY = MathF.Round(driftCrestY, 3),
                crestHBack = MathF.Round(driftCrestH, 3),
                toeX = MathF.Round(driftToeX, 3),
                approachX = MathF.Round(driftAppX, 3),
                approachGroundY = MathF.Round(driftAppY, 3),
                approachDir = driftDir
            }
        };
    }

    private static Item FindVehicle(ushort id)
    {
        foreach (Item item in Item.ItemList)
        {
            if (item == null || item.Removed || !WeatherBov.IsVehicle(item)) continue;
            if (id == 0 || item.ID == id) return item;
        }
        return null;
    }

    private static WeatherRect? TryParseRect(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("left", out _) || !root.TryGetProperty("right", out _)) return null;
        return new WeatherRect(
            GetFloat(root, "left", -10f),
            GetFloat(root, "bottom", -5f),
            GetFloat(root, "right", 10f),
            GetFloat(root, "top", 10f));
    }

    private static string GetStr(JsonElement e, string name, string fallback) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? fallback : fallback;

    private static int GetInt(JsonElement e, string name, int fallback) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.TryGetInt32(out int v) ? v : fallback;

    private static float GetFloat(JsonElement e, string name, float fallback) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.TryGetSingle(out float v) ? v : fallback;

    private static bool GetBool(JsonElement e, string name, bool fallback) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False) ? p.GetBoolean() : fallback;

    private static string Sanitize(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "diag";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
        return sb.Length == 0 ? "diag" : sb.ToString();
    }
}
#endif
