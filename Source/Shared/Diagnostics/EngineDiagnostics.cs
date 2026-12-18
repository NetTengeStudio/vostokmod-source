using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Threading.Tasks;
using Barotrauma;
using HarmonyLib;
using Vostok.Core;

namespace Vostok.Diagnostics;

public sealed partial class EngineDiagnostics : IModule, IRoundEnd
{
    private const string HarmonyId = "vostok.optional.performance";
    private static Harmony hooks;
#if CLIENT
    private static Harmony frameHooks;
#endif
    private readonly struct Binding { internal readonly PerformanceZone Zone; internal readonly int Site; internal Binding(PerformanceZone zone, int site) { Zone = zone; Site = site; } }
    private static readonly Dictionary<MethodBase, Binding> zones = new();
    private static readonly List<string> bindings = new(), missing = new();
    private static readonly List<object> marks = new(256);
    private static readonly PerformanceProcessSample[] processWindows = new PerformanceProcessSample[120];
    private static Process process;
    private static readonly PerformanceSummary summary = new();
    private static PerformanceCapture capture;
    private static Task export;
    private static string scenario = "manual", exportPath, exportError;
    private static long deadline, armedAt, triggerDeadline, drawStart, nextSummary, lastProcessAt, lastProcessBytes, lastProcessFrame;
    private static TimeSpan lastCpu;
#if CLIENT
    private static bool pacingMeasured;
#endif
    private static double triggerMilliseconds;
    private static int mainThread, processWindowCount, processWindowHead;
    internal static PerformanceCapture Capture => capture;
    internal static PerformanceSummary Summary => summary;
    internal static PerformanceProcessSample ProcessSample { get; private set; }
    internal static string ExportPath => exportPath;
    internal static string ExportError => exportError;
    internal static IReadOnlyList<string> Missing => missing;
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true, WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vostok", "Performance", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture) + "-" + Environment.ProcessId);

    public void Attach(Harmony harmony)
    {
        mainThread = Environment.CurrentManagedThreadId;
        process ??= Process.GetCurrentProcess();
        ModCommands.Register("vostok_perf", "on|both [seconds]|capture [name] [seconds]|spike [ms] [seconds]|stop|off|status|table|inspect|compact|full|gpu on/off|server [seconds]|mark [name]|dump|frame|gpudump [tag]", Request);
        ModCommands.Register("vostok_modprof", "on [sec]|off|table|capture [sec]|both [sec] - lightweight zero-overhead-when-off module profiler", ModProfRequest);
        ModCommands.Register("vostok_profile", "start [name] [seconds]|stop|dump|frame|mark [name]|status", LegacyRequest);
#if CLIENT
        ModCommands.Register("vostok_snow_profile", "[tag] - capture screenshot + full snow/weather/lighting bug audit", SnowProfiler.Request);
#if VOSTOK_DIAG
        ModCommands.Register("vostok_diag", "on|off|status|audit|reload|snap [tag] - opt-in local loopback In-Engine Diagnostic Host", InEngineDiagHost.Command);
        var cliUpdateDiag = AccessTools.Method(typeof(Barotrauma.GameMain), "Update", new[] { typeof(Microsoft.Xna.Framework.GameTime) });
        if (cliUpdateDiag != null) harmony.Patch(cliUpdateDiag, postfix: ModuleHost.Bind(typeof(InEngineDiagHost), nameof(InEngineDiagHost.PumpMainThread)));
        var screenUpdateDiag = AccessTools.Method(typeof(Barotrauma.GameScreen), "Update", new[] { typeof(double) });
        if (screenUpdateDiag != null) harmony.Patch(screenUpdateDiag, prefix: ModuleHost.Bind(typeof(InEngineDiagHost), nameof(InEngineDiagHost.FilterGameScreenUpdate)));
        var ctlLocal = AccessTools.Method(typeof(Barotrauma.Character), "ControlLocalPlayer", new[] { typeof(float), typeof(Barotrauma.Camera), typeof(bool) });
        if (ctlLocal != null) harmony.Patch(ctlLocal, postfix: ModuleHost.Bind(typeof(InEngineDiagHost), nameof(InEngineDiagHost.StepActiveMoveScenario)));
        var mousePosGetter = AccessTools.PropertyGetter(typeof(Barotrauma.PlayerInput), nameof(Barotrauma.PlayerInput.MousePosition));
        if (mousePosGetter != null) harmony.Patch(mousePosGetter, postfix: ModuleHost.Bind(typeof(InEngineDiagHost), nameof(InEngineDiagHost.OverrideDiagMousePosition)));
        InEngineDiagHost.ApplyMuteIfRequested();
        if (Environment.GetEnvironmentVariable("VOSTOK_DIAG_READONLY_PREFS") == "1" && InEngineDiagHost.ShouldAutoEnable() && InEngineDiagHost.ShouldAutoMute())
            harmony.Patch(AccessTools.Method(typeof(GameSettings), nameof(GameSettings.SaveCurrentConfig), Type.EmptyTypes),
                prefix: ModuleHost.Bind(typeof(InEngineDiagHost), nameof(InEngineDiagHost.SkipPreferenceSave)));
        if (InEngineDiagHost.ShouldAutoEnable())
            InEngineDiagHost.Start(out _);
#endif
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VOSTOK_AUTO_PROBE")))
        {
            GpuPipelineProbe.CheckAutoInit();
            var probeUpdate = AccessTools.Method(typeof(Barotrauma.GameMain), "Update", new[] { typeof(Microsoft.Xna.Framework.GameTime) });
            if (probeUpdate != null) ModuleHost.PatchRequired(harmony, probeUpdate, "GameMain.Update(auto-probe)", postfix: ModuleHost.Bind(typeof(EngineDiagnostics), nameof(ClientAutoProbeTick)));
        }
#else
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VOSTOK_AUTO_PROBE")))
        {
            var srvUpdate = AccessTools.Method(typeof(Barotrauma.Networking.GameServer), "Update", new[] { typeof(float) });
            if (srvUpdate != null) ModuleHost.PatchRequired(harmony, srvUpdate, "GameServer.Update(auto-probe)", postfix: ModuleHost.Bind(typeof(EngineDiagnostics), nameof(ServerAutoProbeTick)));
        }
#endif
        PerformanceTelemetry.Attach();
#if CLIENT
        PerformanceOverlay.Attach(harmony);
#endif
    }
    public void RoundStart() {
#if CLIENT
        GpuPipelineProbe.CheckAutoInit();
#if VOSTOK_DIAG
        if (!InEngineDiagHost.Running && InEngineDiagHost.ShouldAutoEnable())
            InEngineDiagHost.Start(out _);
#endif
#endif
    }
    public void RoundEnd()
    {
        try { CancelFrame(); Stop(); }
        finally
        {
            PerformanceTelemetry.Reset(); WorkRelease();
#if CLIENT
            GpuPipelineProbe.Reset();
            PerformanceOverlay.Hide();
#endif
        }
    }
    public void Release()
    {
        try
        {
            RoundEnd();
#if CLIENT && VOSTOK_DIAG
            InEngineDiagHost.Stop();
#endif
        }
        finally { process?.Dispose(); process = null; capture = null; zones.Clear(); bindings.Clear(); missing.Clear(); marks.Clear(); }
    }

    private static void LegacyRequest(string[] args)
    {
        if (args.Length > 0 && args[0] == "start")
        {
            try { Start(args.Length > 1 ? args[1] : "manual", args.Length > 2 ? Parse(args[2], 1, 120) : 30); }
            catch (Exception error) { ModLog.Error("Performance: " + error.Message); }
            return;
        }
        Request(args);
    }
    private static double Parse(string value, double minimum, double maximum)
    { double parsed = double.Parse(value, CultureInfo.InvariantCulture); if (!double.IsFinite(parsed) || parsed < minimum || parsed > maximum) throw new ArgumentOutOfRangeException(nameof(value)); return parsed; }
    private static void Request(string[] args)
    {
        try
        {
            if (capture?.Running == true && Environment.CurrentManagedThreadId != capture.MainThread) throw new InvalidOperationException("Use the game console thread");
            string command = args.Length == 0 ? "status" : args[0];
            switch (command)
            {
                case "on": Start("live", args.Length > 1 ? Parse(args[1], 1, 120) : 0); break;
                case "capture": Start(args.Length > 1 ? args[1] : "manual", args.Length > 2 ? Parse(args[2], 1, 120) : 30); break;
                case "spike": Start("spike", args.Length > 2 ? Parse(args[2], 1, 120) : 60, args.Length > 1 ? Parse(args[1], 1, 10000) : 33.33); break;
                case "both":
                    double seconds = args.Length > 1 ? Parse(args[1], 1, 120) : 60; Start("client-and-host", seconds); PerformanceTelemetry.StartServer(seconds); break;
                case "server": PerformanceTelemetry.StartServer(args.Length > 1 ? Parse(args[1], 1, 120) : 60); break;
                case "stop": Stop(); break;
                case "off": Stop();
#if CLIENT
                    PerformanceOverlay.Hide();
#endif
                    break;
                case "compact":
#if CLIENT
                    PerformanceOverlay.Show(false);
#endif
                    break;
                case "full":
#if CLIENT
                    PerformanceOverlay.Show(true);
#endif
                    break;
                case "inspect":
#if CLIENT
                    PerformanceOverlay.Inspect();
#endif
                    break;
                case "gpu":
#if CLIENT
                    PerformanceGpu.Enable(args.Length < 2 || args[1] != "off");
#endif
                    break;
                case "mark": if (capture?.Running != true || marks.Count >= 256) throw new InvalidOperationException("An active capture accepts at most 256 marks"); marks.Add(new { at = Stopwatch.GetTimestamp(), name = args.Length > 1 ? args[1] : "event" }); break;
                case "dump": Dump(); break;
                case "frame": FrameRequest(); break;
                case "gpudump":
#if CLIENT
                    GpuPipelineProbe.ArmManual(args.Length > 1 ? args[1] : "manual");
#endif
                    break;
                case "status": PrintReport(); break;
                case "table": PrintTable(); break;
                default: throw new ArgumentException("Use vostok_perf on|both|spike|capture|stop|off|status|table|inspect|compact|full|server|gpu|mark|dump|frame|gpudump");
            }
        }
        catch (Exception error) { ModLog.Error("Performance: " + error.Message); }
    }

    internal static void Start(string label, double seconds, double spike = 0)
    {
        if (seconds < 0 || seconds > 120 || !double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (capture?.Running == true) throw new InvalidOperationException("Stop the active capture first");
        if (export?.IsCompleted == false) throw new InvalidOperationException("The preceding trace is still being written");
        mainThread = Environment.CurrentManagedThreadId;
        CancelFrame(); zones.Clear(); bindings.Clear(); missing.Clear(); marks.Clear(); scenario = label; exportError = null;
        hooks = new Harmony(HarmonyId);
        try
        {
            Target("Barotrauma.GameScreen", "Update", PerformanceZone.Screen);
            Target("Barotrauma.MapEntity", "UpdateAll", PerformanceZone.Entities);
            Target("Barotrauma.Items.Components.Powered", "UpdatePower", PerformanceZone.Power);
            Target("FarseerPhysics.Dynamics.World", "Step", PerformanceZone.Physics);
            Target("Barotrauma.EventManager", "Update", PerformanceZone.Events);
#if CLIENT
            Target("Barotrauma.Networking.GameClient", "Update", PerformanceZone.Network);
            Target("Barotrauma.GameScreen", "Draw", PerformanceZone.Screen);
            Target("Barotrauma.Lights.LightManager", "RenderLightMap", PerformanceZone.Lighting);
            Target("Barotrauma.GUI", "Draw", PerformanceZone.Gui);
            MethodInfo pacing = AccessTools.Method(typeof(Barotrauma.PerformanceCounter), "Update");
            if (pacing != null) { hooks.Patch(pacing, prefix: ModuleHost.Bind(typeof(EngineDiagnostics), nameof(Pacing))); bindings.Add("DrawPacing: " + pacing); }
            else missing.Add("DrawPacing: PerformanceCounter.Update");
            Target(typeof(Microsoft.Xna.Framework.Game), "EndDraw", PerformanceZone.Present);
            Target("Barotrauma.GameMain", "Update", PerformanceZone.EngineUpdate);
            Target("Barotrauma.GameMain", "Draw", PerformanceZone.EngineDraw);
#else
            Target("Barotrauma.Networking.GameServer", "Update", PerformanceZone.EngineUpdate);
#endif
            Target("Vostok.Weather.WeatherService", "Step", PerformanceZone.Weather);
            Target("Vostok.Weather.WeatherMap", "Rebuild", PerformanceZone.Map);
            Target("Vostok.Weather.Snow.SnowField", "StepWeather", PerformanceZone.Climate);
            Target("Vostok.Weather.Snow.SnowContacts", "StepAll", PerformanceZone.Contacts);
            Target("Vostok.Weather.Snow.SnowField", "StepGravity", PerformanceZone.Gravity);
            Target("Vostok.Weather.Snow.SnowContacts", "UpdateSupport", PerformanceZone.Support);
            Target("Vostok.Weather.WeatherNetwork", "Tick", PerformanceZone.SnowNetwork);
            Target("Vostok.Weather.WeatherNetwork", "Receive", PerformanceZone.SnowNetwork);
            Target("Vostok.Weather.Snow.SnowField", "PrepareAirborne", PerformanceZone.Drift);
            Target("Vostok.Weather.WeatherAirflow", "Step", PerformanceZone.Airflow);
            Target("Vostok.Weather.WeatherAirflow", "Advance", PerformanceZone.Airflow);
            Target("Vostok.Weather.WeatherParticles", "Step", PerformanceZone.Particles);
            Target("Vostok.Weather.WeatherParticles", "Advance", PerformanceZone.ParticleWorker);
            Target("Vostok.Weather.WeatherViewField", "Prepare", PerformanceZone.Field);
            Target("Vostok.Weather.WeatherExposure", "Rasterize", PerformanceZone.Exposure);
            Target("Vostok.Weather.WeatherViewField", "Ground", PerformanceZone.Ground);
            Target("Vostok.Weather.WeatherViewField", "Gusts", PerformanceZone.Gusts);
            Target("Vostok.Thermal.ThermalMap", "Step", PerformanceZone.Thermal);
            Target("Vostok.Vehicles.Physics.VehicleFleet", "Step", PerformanceZone.Vehicles);
#if CLIENT
            Target("Vostok.Vehicles.VehicleMeshRenderer", "Prepare", PerformanceZone.VehicleRender);
            Target("Vostok.Weather.WeatherPainter", "DrawFlakes", PerformanceZone.Flakes);
            Target("Vostok.Rendering.VostokPostProcess", "Apply", PerformanceZone.PostProcess);
            Target("Vostok.Weather.WeatherPainter", "Upload", PerformanceZone.SnowUpload);
            Target("Vostok.Weather.SnowSurfaceRenderer", "RebuildSection", PerformanceZone.SnowMesh);
            Target("Vostok.Weather.SnowSurfaceRenderer", "Draw", PerformanceZone.SnowDraw);
            Target("Vostok.Weather.WeatherPainter", "Atmosphere", PerformanceZone.Atmosphere);
            Target("Vostok.Weather.WeatherPainter", "RenderSky", PerformanceZone.Sky);
            Target("Vostok.Weather.WeatherJobs", "Join", PerformanceZone.WorkerWait);
            Target("Vostok.Weather.SkyLightRenderer", "Prepare", PerformanceZone.Skylight);
            Traffic("Barotrauma.Networking.LidgrenClientPeer", "Send", nameof(Sent));
            Traffic("Barotrauma.Networking.P2PClientPeer", "Send", nameof(Sent));
            Traffic("Barotrauma.Networking.GameClient", "ReadDataMessage", nameof(ReceivedClient));
#else
            Traffic("Barotrauma.Networking.LidgrenServerPeer", "Send", nameof(Sent));
            Traffic("Barotrauma.Networking.P2PServerPeer", "Send", nameof(Sent));
            Traffic("Barotrauma.Networking.GameServer", "ReadDataMessage", nameof(ReceivedServer));
#endif
            var next = new PerformanceCapture();
            long now = Stopwatch.GetTimestamp(); deadline = seconds > 0 ? now + (long)(seconds * Stopwatch.Frequency) : 0;
            armedAt = now + Stopwatch.Frequency / 2; triggerDeadline = 0; triggerMilliseconds = spike; drawStart = nextSummary = 0;
            lastProcessAt = now; lastCpu = process.TotalProcessorTime; lastProcessBytes = GC.GetTotalAllocatedBytes(false); lastProcessFrame = 0; ProcessSample = default;
            processWindowHead = processWindowCount = 0;
            summary.Refresh(next); WorkBaseline(); capture = next; Performance.Set(next);
#if CLIENT
            PerformanceOverlay.Show(true);
#endif
            ModLog.Message("Performance capture active; full frame intervals, exclusive spans, bounded worker traces. Stop with vostok_perf stop.");
        }
        catch { capture?.Stop(); capture = null; hooks?.UnpatchSelf(); hooks = null; Performance.Set(null);
#if CLIENT
            PerformanceGpu.Release(); PerformanceOverlay.Hide();
#endif
            throw;
        }
    }

    private static void Target(string type, string method, PerformanceZone zone) => Target(type.StartsWith("Vostok.", StringComparison.Ordinal) ? typeof(EngineDiagnostics).Assembly.GetType(type) : AccessTools.TypeByName(type), method, zone);
    private static void Target(Type type, string name, PerformanceZone zone)
    {
        bool found = false;
        if (type != null) foreach (MethodInfo method in AccessTools.GetDeclaredMethods(type))
        {
            if (method.Name != name || method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() == null) continue;
            zones[method] = new Binding(zone, bindings.Count);
            string prefix = zone == PerformanceZone.ParticleWorker ? nameof(WorkerBefore) : type == typeof(Weather.WeatherAirflow) && name == "Advance" ? nameof(AirflowBefore) : nameof(Before);
            var before = ModuleHost.Bind(typeof(EngineDiagnostics), prefix);
            before.priority = zone == PerformanceZone.Physics ? Priority.Last : Priority.First;
            var after = ModuleHost.Bind(typeof(EngineDiagnostics), nameof(After)); after.priority = Priority.Last;
            hooks.Patch(method, prefix: before, finalizer: after, transpiler: zone == PerformanceZone.EngineDraw ? ModuleHost.Bind(typeof(EngineDiagnostics), nameof(DrawEntry)) : null); bindings.Add(zone + ": " + type.FullName + "." + method); found = true;
        }
        if (!found) missing.Add(zone + ": " + type?.FullName + "." + name);
    }
    private static void Before(MethodBase __originalMethod, object __instance, out PerformanceScope __state)
    {
        __state = default;
        if (capture?.Running != true || Environment.CurrentManagedThreadId != mainThread || !zones.TryGetValue(__originalMethod, out Binding binding)) return;
        if (__instance is FarseerPhysics.Dynamics.World world && !ReferenceEquals(world, GameMain.World)) return;
        __state = Performance.Measure(binding.Zone, binding.Site);
        if (binding.Zone == PerformanceZone.EngineDraw)
        {
            drawStart = 0;
#if CLIENT
            pacingMeasured = false;
#endif
        }
    }
    private static void WorkerBefore(MethodBase __originalMethod, int begin, int end, out PerformanceScope __state)
    { __state = Performance.Measure(PerformanceZone.ParticleWorker, zones.TryGetValue(__originalMethod, out Binding binding) ? binding.Site : -1); Performance.Count(PerformanceCounter.ParticleSteps, Math.Max(0, end - begin)); Performance.Count(PerformanceCounter.WorkerRanges, 1); }
    private static void AirflowBefore(MethodBase __originalMethod, Weather.WeatherAirflow __instance, out PerformanceScope __state)
    { __state = Performance.Measure(PerformanceZone.Airflow, zones.TryGetValue(__originalMethod, out Binding binding) ? binding.Site : -1); Performance.Count(PerformanceCounter.PressureCells, __instance.ActivePressureCells); Performance.Count(PerformanceCounter.PressureIterations, (long)__instance.ActivePressureCells * Weather.WeatherAirflow.Iterations); }
    private static void SnapshotBatch(int start, int __result) { if (__result > start) Performance.Count(PerformanceCounter.SnapshotBlocks, __result - start); }
    private static IEnumerable<CodeInstruction> DrawEntry(IEnumerable<CodeInstruction> body)
    {
        var code = new List<CodeInstruction>(body);
        if (code.Count == 0) throw new InvalidOperationException("EngineDiagnostics.DrawEntry: empty target method body");
        var entry = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(EngineDiagnostics), nameof(DrawEntered)));
        entry.MoveLabelsFrom(code[0]);
        entry.MoveBlocksFrom(code[0]);
        code.Insert(0, entry);
        return code;
    }
    private static void DrawEntered() { if (capture?.Running == true) drawStart = Stopwatch.GetTimestamp(); }
    private static Exception After(PerformanceScope __state, Exception __exception)
    {
        __state.Finish(__exception);
        if (__state.Capture == null || !ReferenceEquals(capture, __state.Capture) || !capture.Running) return __exception;
        bool completed = __state.Zone == (int)PerformanceZone.EngineDraw;
#if SERVER
        completed = __state.Zone == (int)PerformanceZone.EngineUpdate;
#endif
        completed &= __state.Depth == 0;
        try
        {
            if (completed)
            {
#if CLIENT
                PerformanceGpu.End(capture);
#endif
                drawStart = 0; SampleWork();
                capture.Complete(Stopwatch.GetTimestamp(), GC.GetTotalAllocatedBytes(false), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)); Poll();
            }
#if CLIENT
            else if (__state.Zone == (int)PerformanceZone.EngineUpdate && __state.Depth == 0 && deadline != 0 && Stopwatch.GetTimestamp() >= deadline) Stop();
#endif
        }
        catch (Exception error) { ModLog.Once("Performance observer: " + error.Message); }
        return __exception;
    }
#if CLIENT
    private static void Pacing()
    {
        if (drawStart == 0 || pacingMeasured || capture?.Running != true) return;
        pacingMeasured = true; capture.Interval(PerformanceZone.DrawPacing, drawStart, Stopwatch.GetTimestamp()); PerformanceGpu.Begin(capture);
    }
#endif
    private static void Poll()
    {
        long now = Stopwatch.GetTimestamp();
        if (now - lastProcessAt >= Stopwatch.Frequency)
        {
            TimeSpan cpu = process.TotalProcessorTime; long bytes = GC.GetTotalAllocatedBytes(false);
            ProcessSample = new PerformanceProcessSample(now, now - lastProcessAt, (cpu - lastCpu).TotalMilliseconds, Math.Max(0, bytes - lastProcessBytes), capture.LastFrame - lastProcessFrame);
            processWindows[processWindowHead] = ProcessSample;
            processWindowHead = (processWindowHead + 1) % processWindows.Length;
            processWindowCount = Math.Min(processWindowCount + 1, processWindows.Length);
            lastProcessAt = now; lastCpu = cpu; lastProcessBytes = bytes; lastProcessFrame = capture.LastFrame;
        }
        if (now >= nextSummary)
        {
            using var measured = Performance.Measure(PerformanceZone.Diagnostics);
            summary.Refresh(capture); nextSummary = now + Stopwatch.Frequency / 4;
#if CLIENT
            PerformanceOverlay.Refresh();
#endif
        }
#if CLIENT
        PerformanceTelemetry.Poll();
#endif
        if (triggerMilliseconds > 0 && triggerDeadline == 0 && now >= armedAt && capture.Count > 0 && capture.Frame(capture.LastFrame).Duration * 1000d / capture.Frequency >= triggerMilliseconds)
            triggerDeadline = now + Stopwatch.Frequency / 5;
        if (deadline != 0 && now >= deadline || triggerDeadline != 0 && now >= triggerDeadline) Stop();
    }
    private static void ModProfRequest(string[] args)
    {
        try
        {
            string cmd = args.Length == 0 ? "table" : args[0].ToLowerInvariant();
            switch (cmd)
            {
                case "on": Start("modprof", args.Length > 1 ? Parse(args[1], 1, 120) : 0); break;
                case "off":
                case "stop": Stop(); break;
                case "capture": Start("modprof", args.Length > 1 ? Parse(args[1], 1, 120) : 15); break;
                case "both":
                    double sec = args.Length > 1 ? Parse(args[1], 1, 120) : 30;
                    Start("modprof-both", sec);
                    PerformanceTelemetry.StartServer(sec);
                    break;
                case "table":
                case "status": PrintTable(); break;
                default: ModLog.Message("Use: vostok_modprof on [sec]|off|table|capture [sec]|both [sec]"); break;
            }
        }
        catch (Exception error) { ModLog.Error("ModProf: " + error.Message); }
    }

    internal static void PrintTable()
    {
        if (capture == null || capture.Count == 0) { ModLog.Message("No recorded frames. Enable with: vostok_modprof on"); return; }
        summary.Refresh(capture);
        int frames = Math.Max(1, summary.Frames);
        ModLog.Message(FormattableString.Invariant($"[VostokModProf] {summary.Fps:F1} FPS | frame p50/p95/p99/max = {summary.P50:F2}/{summary.P95:F2}/{summary.P99:F2}/{summary.Maximum:F2} ms | spikes(>16.7ms)={summary.OverBudget}/{summary.Frames} | GC={summary.Gen0}/{summary.Gen1}/{summary.Gen2} | alloc={summary.Allocated / Math.Max(.001, summary.Seconds) / 1e6:F2} MB/s"));
        ModLog.Message("  Zone                 | Avg ms | Self ms| P99 ms | Max ms | Alloc B/f | Calls/f");
        int[] order = new int[PerformanceCapture.Zones];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => summary.Zones[b].TotalMilliseconds.CompareTo(summary.Zones[a].TotalMilliseconds));
        for (int k = 0; k < order.Length; k++)
        {
            int z = order[k];
            ref readonly PerformanceZoneSummary zs = ref summary.Zones[z];
            if (zs.Calls == 0 && zs.TotalMilliseconds < 0.01) continue;
            double avg = zs.TotalMilliseconds / frames, self = zs.SelfMilliseconds / frames;
            if (avg < 0.005 && zs.MaximumSelf < 0.2 && zs.Allocated / frames < 256) continue;
            string name = ((PerformanceZone)z).ToString();
            ModLog.Message(FormattableString.Invariant($"  {name,-20} | {avg,6:F2} | {self,6:F2} | {zs.P99Self,6:F2} | {zs.MaximumSelf,6:F2} | {zs.Allocated / frames,9} | {zs.Calls / (double)frames,7:F2}"));
        }
    }

    internal static void PrintReport()
    {
        if (capture == null || capture.Count == 0) { ModLog.Message("No recorded frames. Use vostok_perf on or vostok_perf both 60."); return; }
        summary.Refresh(capture);
        ModLog.Message(FormattableString.Invariant($"Full interval: {summary.Fps:F1} FPS; p50/p95/p99 {summary.P50:F2}/{summary.P95:F2}/{summary.P99:F2} ms; long {summary.OverBudget}/{summary.Frames}; allocated process {summary.Allocated / Math.Max(.001, summary.Seconds) / 1000000:F2} MB/s; GC {summary.Gen0}/{summary.Gen1}/{summary.Gen2}; trace overwritten={capture.OverwrittenEvents}; missing hooks={missing.Count}"));
        if (exportPath != null) ModLog.Message("Last export: " + exportPath);
        if (exportError != null) ModLog.Error("Trace export failed: " + exportError);
    }
    private static void Stop()
    {
        if (capture?.Running != true) return;
        capture.Stop(); Performance.Set(null);
        try { hooks?.UnpatchSelf(); }
        finally { hooks = null;
#if CLIENT
            PerformanceGpu.Release();
#endif
        }
        summary.Refresh(capture);
        var windows = new PerformanceProcessSample[processWindowCount];
        int first = (processWindowHead + processWindows.Length - processWindowCount) % processWindows.Length;
        int split = Math.Min(processWindows.Length - first, windows.Length);
        Array.Copy(processWindows, first, windows, 0, split);
        Array.Copy(processWindows, 0, windows, split, windows.Length - split);
        string folder = Folder;
        string environment = EnvironmentJson(performance: true);
        PerformanceCapture stopped = capture;
        exportPath = folder;
        export = Task.Run(() => { try { new PerformanceExport(stopped, environment, Environment.ProcessId, windows).Write(folder); } catch (Exception error) { exportError = error.ToString(); } });
#if CLIENT
        PerformanceOverlay.Refresh();
#endif
        ModLog.Message("Performance trace saving: " + folder);
    }
    private static void Traffic(string typeName, string name, string prefix)
    {
        Type type = AccessTools.TypeByName(typeName); if (type == null) return;
        foreach (MethodInfo method in AccessTools.GetDeclaredMethods(type)) if (method.Name == name && !method.IsAbstract && method.GetMethodBody() != null) {
            ParameterInfo[] parameters = method.GetParameters();
            int index = prefix == nameof(ReceivedServer) ? 1 : 0;
            Type expected = prefix == nameof(Sent) ? typeof(Barotrauma.Networking.IWriteMessage) : typeof(Barotrauma.Networking.IReadMessage);
            if (parameters.Length > index && expected.IsAssignableFrom(parameters[index].ParameterType)) hooks.Patch(method, prefix: ModuleHost.Bind(typeof(EngineDiagnostics), prefix));
        }
    }
    private static void Sent(Barotrauma.Networking.IWriteMessage __0) { if (__0 != null) Performance.Count(PerformanceCounter.SentBytes, __0.LengthBytes); }
    private static void ReceivedClient(Barotrauma.Networking.IReadMessage __0) { if (__0 != null) Performance.Count(PerformanceCounter.ReceivedBytes, __0.LengthBytes); }
    private static void ReceivedServer(Barotrauma.Networking.IReadMessage __1) { if (__1 != null) Performance.Count(PerformanceCounter.ReceivedBytes, __1.LengthBytes); }
    private static void FrameRequest()
    {
#if CLIENT
        if (capture?.Running == true || frameHooks != null) throw new InvalidOperationException("Stop the trace before a backbuffer readback");
        if (Screen.Selected != GameMain.GameScreen) throw new InvalidOperationException("A game frame requires the game screen");
        frameHooks = new Harmony("vostok.optional.frame");
        try { frameHooks.Patch(AccessTools.Method(typeof(GameMain), "Draw"), postfix: new HarmonyMethod(typeof(EngineDiagnostics), nameof(CompletedFrame)) { priority = Priority.Last }); }
        catch { CancelFrame(); throw; }
#else
        throw new InvalidOperationException("Frame capture is client-only");
#endif
    }
#if CLIENT
    private static bool autoProbeConnectAttempted;
    private static double autoProbeLastLog = -10, autoProbeLoadedAt = -1;
    private static void ClientAutoProbeTick()
    {
        bool loaded = GameMain.Instance?.HasLoaded == true;
        if (loaded && autoProbeLoadedAt < 0) autoProbeLoadedAt = Timing.TotalTime;
        if (Timing.TotalTime - autoProbeLastLog >= 5.0)
        {
            autoProbeLastLog = Timing.TotalTime;
            GpuPipelineProbe.LogExternal($"Tick HasLoaded={loaded} Screen={Screen.Selected?.GetType().Name} Session={GameMain.GameSession != null} Weather={Weather.WeatherService.Active} Cine={Cinematics.CinematicClient.BlocksInput} Ov={Cinematics.CinematicOverlay.DebugState}");
        }
        if (autoProbeConnectAttempted || !loaded || GameMain.GameSession != null) return;
        if (Screen.Selected != GameMain.MainMenuScreen || Timing.TotalTime - autoProbeLoadedAt < 1.5) return;
        autoProbeConnectAttempted = true;
        try
        {
            GpuPipelineProbe.LogExternal("Starting singleplayer QuickStart on ВОСТОК-10...");
            GameMain.MainMenuScreen.QuickStart(true, "ВОСТОК-10".ToIdentifier());
        }
        catch (Exception ex)
        {
            GpuPipelineProbe.LogExternal("QuickStart exception: " + ex);
        }
    }
#endif
#if SERVER
    private static bool autoProbeStarted, autoProbeReadyFlagged;
    private static double autoProbeClientSeenAt = -1;
    private static void ServerAutoProbeTick()
    {
        if (!autoProbeReadyFlagged && GameMain.Server != null)
        {
            autoProbeReadyFlagged = true;
            string rootDir = Environment.GetEnvironmentVariable("VOSTOK_AUTO_PROBE");
            if (!string.IsNullOrWhiteSpace(rootDir))
            {
                try { Directory.CreateDirectory(rootDir); File.WriteAllText(Path.Combine(rootDir, "server_ready.flag"), "ready"); }
                catch (Exception ex) { ModLog.RateLimited("autoprobe.readyflag", $"Failed to write server_ready.flag: {ex.GetType().Name}"); }
            }
        }
        if (autoProbeStarted || GameMain.Server == null) return;
        if (GameMain.Server.GameStarted) { autoProbeStarted = true; return; }
        if (GameMain.Server.ConnectedClients.Count == 0) { autoProbeClientSeenAt = -1; return; }
        if (autoProbeClientSeenAt < 0) autoProbeClientSeenAt = Timing.TotalTime;
        if (Timing.TotalTime - autoProbeClientSeenAt < 2.5) return;
        foreach (SubmarineInfo sub in SubmarineInfo.SavedSubmarines)
        {
            if (string.Equals(sub.Name, "ВОСТОК-10", StringComparison.OrdinalIgnoreCase))
            {
                GameMain.NetLobbyScreen.SelectedSub = sub;
                break;
            }
        }
        autoProbeStarted = true;
        var res = GameMain.Server.TryStartGame();
        ModLog.Message($"[AutoProbe] Server TryStartGame sub={GameMain.NetLobbyScreen.SelectedSub?.Name} result={res}");
    }
#endif
}
