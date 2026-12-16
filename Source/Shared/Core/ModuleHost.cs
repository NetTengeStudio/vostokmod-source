using System;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;

namespace Vostok.Core {
    public interface IModule {
        void Attach(Harmony harmony);
        void RoundStart();
        void Release();
    }

    public interface IRoundEnd {
        void RoundEnd();
    }

    public static class ModuleHost {
        private sealed class Entry {
            public readonly IModule Module;
            public readonly Harmony Harmony;
            public Entry(IModule module, Harmony harmony) { Module = module; Harmony = harmony; }
        }

        private static readonly List<Entry> modules = new();
        private static readonly List<string> failures = new();
        private static Harmony hostHarmony;
        private static bool roundActive;
        private static PluginRoundStartedDelegate onRoundStart;
        private static PluginRoundEndedDelegate onRoundEnd;

        public static IReadOnlyList<string> Failures => failures;
        public static int AttachedCount => modules.Count;

        public static void ReportFailure(string feature, Exception error) {
            string detail = error.InnerException != null ? $"{error.Message} ({error.InnerException.GetType().Name}: {error.InnerException.Message})" : error.Message;
            string message = feature + ": " + detail;
            if (!failures.Contains(message)) failures.Add(message);
            ModLog.Error(message);
        }

        public static HarmonyMethod Bind(Type owner, string name) =>
            new HarmonyMethod(AccessTools.Method(owner, name) ?? throw new MissingMethodException(owner.FullName, name));

        internal static MethodInfo ResolveItemLoad() {
            MethodInfo exact = AccessTools.Method(typeof(Item), nameof(Item.Load),
                new[] { typeof(ContentXElement), typeof(Submarine), typeof(IdRemap), typeof(bool), typeof(bool) });
            if (exact != null) return exact;
            foreach (MethodInfo method in typeof(Item).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)) {
                if (method.Name != nameof(Item.Load) || method.ReturnType != typeof(Item)) continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length >= 3 &&
                    parameters[0].ParameterType == typeof(ContentXElement) &&
                    parameters[1].ParameterType == typeof(Submarine) &&
                    parameters[2].ParameterType == typeof(IdRemap)) {
                    return method;
                }
            }
            return null;
        }

        public static void Attach(string harmonyId, params IModule[] set) {
            if (hostHarmony != null) return;
            CharacterRuntime.Reset();
            failures.Clear();
            hostHarmony = new Harmony(harmonyId + ".host");

            if (VostokServices.Hooks is { } hooks) {
                onRoundStart = OnRoundStarted;
                onRoundEnd = OnRoundEnded;
                hooks.RegisterHook(onRoundStart);
                hooks.RegisterHook(onRoundEnd);
            } else {
                ReportFailure("simple hook service", new InvalidOperationException("ISimpleHookService unavailable"));
            }

            try { VostokComponentMigration.Attach(hostHarmony); }
            catch (Exception error) { ReportFailure("component migration", error); }
            try { Tagged.Attach(hostHarmony); }
            catch (Exception error) { ReportFailure("tag registry", error); }
            try { Humans.Attach(hostHarmony); }
            catch (Exception error) { ReportFailure("human registry", error); }

            for (int i = 0; i < set.Length; i++) {
                IModule module = set[i];
                if (module == null) continue;
                bool duplicate = false;
                for (int j = 0; j < modules.Count; j++) {
                    if (ReferenceEquals(modules[j].Module, module)) { duplicate = true; break; }
                }
                if (duplicate) { ModLog.Once($"{Name(module)} is already attached"); continue; }
                var feature = new Harmony(harmonyId + "." + module.GetType().FullName + "." + i);
                try {
                    module.Attach(feature);
                    modules.Add(new Entry(module, feature));
                    PatchGuard.Cover(feature);
                } catch (Exception error) {
                    ReportFailure(Name(module), error);
                    Rollback(feature);
                    Retreat(module);
                }
            }
            PatchGuard.Cover(hostHarmony);
            PatchGuard.WatchOverrides(hostHarmony);
        }

        public static void Release() {
            EndRoundPostfix();
            if (VostokServices.Hooks is { } hooks) {
                if (onRoundStart != null) hooks.DeregisterHook(onRoundStart);
                if (onRoundEnd != null) hooks.DeregisterHook(onRoundEnd);
            }
            onRoundStart = null;
            onRoundEnd = null;

            for (int i = modules.Count - 1; i >= 0; i--) {
                Entry entry = modules[i];
                Rollback(entry.Harmony);
                Retreat(entry.Module);
            }
            modules.Clear();
            Humans.Release();
            Tagged.Release();
            VostokComponentMigration.Release();
            Rollback(hostHarmony);
            hostHarmony = null;
            PatchGuard.Reset();
            CharacterRuntime.Reset();
        }

        private static void OnRoundStarted(GameSession session) => StartRoundPostfix();
        private static void OnRoundEnded(GameSession session) => EndRoundPostfix();

        public static void StartRoundPostfix() {
            EndRoundPostfix();
            roundActive = true;
            CharacterRuntime.Reset();
            for (int i = 0; i < modules.Count; i++) {
                IModule module = modules[i].Module;
                try { module.RoundStart(); }
                catch (Exception error) { ReportFailure(Name(module) + " round start", error); }
            }
#if CLIENT
            VostokNet.RoundStarted();
#endif
        }

        public static void EndRoundPostfix() {
            if (!roundActive) return;
            roundActive = false;
#if CLIENT
            VostokNet.RoundEnded();
#endif
            for (int i = modules.Count - 1; i >= 0; i--) {
                if (modules[i].Module is not IRoundEnd ending) continue;
                try { ending.RoundEnd(); }
                catch (Exception error) { ReportFailure(Name(modules[i].Module) + " round end", error); }
            }
        }

        private static void Rollback(Harmony harmony) {
            if (harmony == null) return;
            try { harmony.UnpatchSelf(); }
            catch (Exception error) { ModLog.Error($"harmony rollback failed: {error.Message}"); }
        }

        private static void Retreat(IModule module) {
            try { module.Release(); }
            catch (Exception error) { ModLog.Error($"{Name(module)} does not release: {error.Message}"); }
        }

        private static string Name(IModule module) => module.GetType().Name;
    }
}
