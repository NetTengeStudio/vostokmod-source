using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Barotrauma;
using HarmonyLib;
using Vostok.Core;

namespace Vostok.Diagnostics {
    public sealed partial class EngineDiagnostics {
        private static void CancelFrame() {
#if CLIENT
            frameHooks?.UnpatchSelf(); frameHooks = null;
#endif
        }
#if CLIENT
        private static void CompletedFrame() {
            CancelFrame();
            try {
                string folder = Folder; Directory.CreateDirectory(folder);
                LightDiagnostics.Capture(folder);
                Snapshot(folder, true);
                ModLog.Message("Game frame and matching state saved: " + folder);
            } catch (Exception error) { ModLog.Error("Frame capture: " + error); }
        }
#endif
        private static void Dump() { string folder = Folder; Directory.CreateDirectory(folder); Snapshot(folder); ModLog.Message("Diagnostics saved: " + folder); }
        private static string EnvironmentJson(bool gameFrame = false, bool performance = false) {
            var assemblies = new List<object>();
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies()) if (!assembly.IsDynamic) assemblies.Add(new { name = assembly.GetName().Name, version = assembly.GetName().Version?.ToString(), mvid = assembly.ManifestModule.ModuleVersionId });
            var patches = new List<object>();
            foreach (MethodBase method in Harmony.GetAllPatchedMethods()) {
                Patches info = Harmony.GetPatchInfo(method);
                if (info != null) patches.Add(new { method = method.DeclaringType?.FullName + "." + method, owners = info.Owners });
            }
            return JsonSerializer.Serialize(new { kind = performance ? "performance" : gameFrame ? "game-backbuffer" : "diagnostic-snapshot", scenario, process = Environment.ProcessId, machine = PerformanceTelemetry.Machine, runtime = Environment.Version.ToString(), processors = Environment.ProcessorCount, round = GameMain.GameSession?.RoundDuration, weather = Weather.WeatherService.Active, epoch = Weather.WeatherService.Epoch, time = Weather.WeatherService.Clock.Seconds, frozen = Weather.WeatherService.Clock.Frozen, state = Weather.WeatherService.Current, seed = Weather.WeatherService.Director?.Seed, fingerprint = Weather.WeatherMap.Fingerprint, bindings, missing, marks, processSample = ProcessSample, remote = PerformanceTelemetry.Remote, assemblies, patches }, Options);
        }
        private static void Snapshot(string folder, bool gameFrame = false) {
            File.WriteAllText(Path.Combine(folder, "environment.json"), EnvironmentJson(gameFrame));
            GeometryDiagnostics.Write(folder);
#if CLIENT
            LightDiagnostics.Write(folder);
            SnowProfiler.WriteReport(folder);
#endif
        }
    }
}
