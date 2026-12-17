using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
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

    internal interface IContentModule {
        void OnContentLoaded(Harmony owner);
    }

    public static class ModuleHost {
        private sealed class Entry(ModuleSpec spec, Harmony owner) {
            internal readonly ModuleSpec Spec = spec;
            internal readonly Harmony Owner = owner;
            internal bool Started, Closed;
        }

        private static readonly List<Entry> modules = new();
        private static readonly HashSet<string> live = new(StringComparer.Ordinal);
        private static readonly List<string> failures = new();
        private static Harmony hostHarmony;
        private static RoundBinding rounds;
        [ThreadStatic] private static Entry registering;
        internal static object Registration => registering;
        internal static bool RestartRequired { get; private set; }
        internal static ulong RoundGeneration { get; private set; }
        public static IReadOnlyList<string> Failures => failures;
        public static int AttachedCount => live.Count;

        public static void ReportFailure(string feature, Exception error) {
            string detail = error.InnerException != null ? $"{error.Message} ({error.InnerException.GetType().Name}: {error.InnerException.Message})" : error.Message;
            string message = feature + ": " + detail;
            if (!failures.Contains(message)) failures.Add(message);
            try { ModLog.Error(message); }
            catch (Exception loggerError) {
                string unavailable = "diagnostics unavailable: " + loggerError.Message;
                if (!failures.Contains(unavailable)) failures.Add(unavailable);
            }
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

        internal static void CheckOwners(ModuleSpec[] plan) {
            var reserved = new HashSet<string>(StringComparer.Ordinal) { "vostok.host" };
            foreach (var spec in plan) reserved.Add("vostok." + spec.Id);
            foreach (var method in Harmony.GetAllPatchedMethods()) {
                if (Harmony.GetPatchInfo(method) is not { } patches) continue;
                foreach (string id in patches.Owners) {
                    if (reserved.Contains(id) || id.StartsWith("vostok.net.fastdispatch.", StringComparison.Ordinal))
                        throw new InvalidOperationException("occupied patch owner, restart required: " + id);
                }
            }
        }

        internal static void Attach(ModuleSpec[] plan) {
            if (hostHarmony != null || RestartRequired) throw new InvalidOperationException("module host is not available");
            failures.Clear();
            CharacterRuntime.Reset();
            hostHarmony = new Harmony("vostok.host");
            rounds = new RoundBinding(VostokServices.Hooks ?? throw new InvalidOperationException("round hooks unavailable"));
            rounds.Attach();
            VostokComponentMigration.Attach(hostHarmony);
            Tagged.Attach(hostHarmony);
            Humans.Attach(hostHarmony);
            ModuleCatalog.DeclareDocuments();
            foreach (var spec in plan) {
                if (Blocked(spec)) continue;
                var entry = new Entry(spec, new Harmony("vostok." + spec.Id));
                modules.Add(entry);
                if (Enter(entry, false)) live.Add(spec.Id);
                else Close(entry);
            }
            PatchGuard.Cover(hostHarmony);
            PatchGuard.WatchOverrides(hostHarmony);
        }

        private static bool Blocked(ModuleSpec spec) {
            if (spec.Requires == null) return false;
            foreach (string id in spec.Requires) {
                if (live.Contains(id)) continue;
                ReportFailure(spec.Id + " blocked", new InvalidOperationException("requires " + id));
                return true;
            }
            return false;
        }

        private static bool Enter(Entry entry, bool content) {
            registering = entry;
            try {
                if (content) ((IContentModule)entry.Spec.Module).OnContentLoaded(entry.Owner);
                else entry.Spec.Module.Attach(entry.Owner);
                PatchGuard.Cover(entry.Owner);
                VostokNet.CommitRoutes(entry);
                ModCommands.Commit(entry);
                return true;
            } catch (Exception error) {
                Cleanup(entry.Spec.Id, () => VostokNet.RemoveRoutes(entry));
                ModCommands.Remove(entry);
                ReportFailure(entry.Spec.Id + (content ? " content" : " attach"), error);
                return false;
            } finally {
                registering = null;
            }
        }

        internal static void ContentLoaded() {
            foreach (var entry in modules) {
                if (entry.Closed || entry.Spec.Module is not IContentModule) continue;
                if (!Enter(entry, true)) Disable(entry);
            }
#if CLIENT
            VostokNet.ClientContentLoaded();
#endif
            rounds.Open();
        }

        private static void Disable(Entry failed) {
            live.Remove(failed.Spec.Id);
            foreach (var entry in modules) {
                if (!entry.Closed && live.Contains(entry.Spec.Id) && Blocked(entry.Spec)) live.Remove(entry.Spec.Id);
            }
            for (int i = modules.Count - 1; i >= 0; i--) {
                if (!live.Contains(modules[i].Spec.Id)) Close(modules[i]);
            }
        }

        private static void StartRound() {
            RoundGeneration++;
            CharacterRuntime.Reset();
            foreach (var entry in modules) {
                if (entry.Closed) continue;
                entry.Started = true;
                try { entry.Spec.Module.RoundStart(); }
                catch (Exception error) {
                    ReportFailure(entry.Spec.Id + " round start", error);
                    Disable(entry);
                }
            }
#if CLIENT
            VostokNet.RoundStarted();
#endif
        }

        private static void EndRound() {
#if CLIENT
            VostokNet.RoundEnded();
#endif
            for (int i = modules.Count - 1; i >= 0; i--) {
                if (!End(modules[i])) Disable(modules[i]);
            }
        }

        private static bool End(Entry entry) {
            if (!entry.Started) return true;
            entry.Started = false;
            if (entry.Spec.Module is not IRoundEnd ending) return true;
            try { ending.RoundEnd(); return true; }
            catch (Exception error) { ReportFailure(entry.Spec.Id + " round end", error); return false; }
        }

        internal static void Cleanup(string feature, Action release) {
            try { release(); }
            catch (Exception error) {
                RestartRequired = true;
                ReportFailure(feature + " cleanup", error);
            }
        }

        private static void Unpatch(Harmony owner) {
            Cleanup(owner.Id, () => {
                foreach (var target in owner.GetPatchedMethods().ToArray())
                    Cleanup(owner.Id, () => owner.Unpatch(target, HarmonyPatchType.All, owner.Id));
            });
        }

        private static void Close(Entry entry) {
            if (entry.Closed) return;
            entry.Closed = true;
            string id = entry.Spec.Id;
            live.Remove(id);
            Cleanup(id, () => VostokNet.RemoveRoutes(entry));
            ModCommands.Remove(entry);
            End(entry);
            Unpatch(entry.Owner);
            PatchGuard.Forget(entry.Owner);
            Cleanup(id, entry.Spec.Module.Release);
        }

        internal static void Release() {
            if (hostHarmony == null) return;
            var binding = rounds;
            rounds = null;
            binding?.Dispose();
            for (int i = modules.Count - 1; i >= 0; i--) Close(modules[i]);
            modules.Clear();
            live.Clear();
            Cleanup("humans", Humans.Release);
            Cleanup("tags", Tagged.Release);
            Cleanup("migration", VostokComponentMigration.Release);
            Unpatch(hostHarmony);
            hostHarmony = null;
            PatchGuard.Reset();
            CharacterRuntime.Reset();
        }

        private sealed class RoundBinding(ISimpleHookService hooks) {
            private GameSession session;
            private Level level;
            private bool ready, active;

            internal void Attach() {
                hooks.RegisterHook((PluginRoundStartedDelegate)Start);
                hooks.RegisterHook((PluginRoundEndedDelegate)Stop);
            }

            internal void Open() {
                ready = true;
                Start(GameMain.GameSession);
            }

            private void Start(GameSession current) {
                if (rounds != this || current?.IsRunning != true || !ReferenceEquals(current, GameMain.GameSession)) return;
                if (active && ReferenceEquals(session, current) && ReferenceEquals(level, current.Level)) return;
                if (active) Finish();
                session = current;
                level = current.Level;
                if (!ready) return;
                active = true;
                StartRound();
            }

            private void Stop(GameSession current) {
                if (rounds == this && ReferenceEquals(session, current) && current?.IsRunning == false) Finish();
            }

            private void Finish() {
                session = null;
                level = null;
                if (!active) return;
                active = false;
                EndRound();
            }

            internal void Dispose() {
                Cleanup("round end hook", () => hooks.DeregisterHook((PluginRoundEndedDelegate)Stop));
                Cleanup("round start hook", () => hooks.DeregisterHook((PluginRoundStartedDelegate)Start));
                Finish();
            }
        }
    }
}
