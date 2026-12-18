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

    public readonly record struct RoundContext(ulong Generation);

    public interface IRoundEnd {
        void RoundEnd();
    }

    public interface IRoundReady {
        void OnRoundReady(RoundContext context);
    }

    internal interface IContentModule {
        void OnContentLoaded(Harmony owner);
    }

    public static class ModuleHost {
        // Registrations made by a feature during attach/content publication are a lease, not
        // global services. During teardown ingress is quiesced first, then leases unwind LIFO.
        private sealed class Entry(ModuleSpec spec, Harmony owner) {
            internal readonly List<Action> Undo = new();
            internal readonly List<Entry> Children = new();
            internal readonly ModuleSpec Spec = spec;
            internal readonly Harmony Owner = owner;
            internal bool Started, Closed;
        }

        private sealed class OptionalHooks(Action<Harmony> install) : IModule {
            public void Attach(Harmony owner) => install(owner);
            public void RoundStart() { }
            public void Release() { } // only scoped registrations; parent owns shared simulation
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
            Exception cause = error.GetBaseException();
            string detail = ReferenceEquals(cause, error) ? error.Message :
                $"{error.Message} ({cause.GetType().Name}: {cause.Message})";
            string message = feature + ": " + detail;
            if (failures.Contains(message)) return;
            failures.Add(message);
            // An optional capability declining an unknown ABI is not a loader error.
            // 1.15.40 AddWarning -> NewMessage(isError:false), not ThrowError/MessageHandler.
            try { ModLog.Warning(message); }
            catch (Exception loggerError) {
                string unavailable = "diagnostics unavailable: " + loggerError.Message;
                if (!failures.Contains(unavailable)) failures.Add(unavailable);
            }
        }

        public static HarmonyMethod Bind(Type owner, string name) =>
            new HarmonyMethod(AccessTools.Method(owner, name) ?? throw new MissingMethodException(owner.FullName, name));

        internal static MethodInfo ResolveItemLoad() {
            MethodInfo target = AccessTools.DeclaredMethod(typeof(Item), nameof(Item.Load),
                new[] { typeof(ContentXElement), typeof(Submarine), typeof(IdRemap), typeof(bool), typeof(bool) });
            // A three-argument prefix is not an ABI. Never select the first nearly matching overload.
            return target is { IsStatic: true } && target.ReturnType == typeof(Item) ? target : null;
        }

        internal static void OnRelease(Action undo) => registering?.Undo.Add(undo);

        // Owned methods are unwound in reverse registration order. Harmony's owner
        // filter is essential when several mods use the same target or even patch body.
        // Also works in the standalone adapter fixture, outside a plugin transaction.
        internal static void Patch(Harmony owner, MethodBase target, HarmonyMethod prefix = null,
            HarmonyMethod postfix = null, HarmonyMethod transpiler = null, HarmonyMethod finalizer = null) {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(target);
            if (registering != null && !ReferenceEquals(registering.Owner, owner))
                throw new InvalidOperationException("patch owner differs from active registration");
            OnRelease(() => RemoveOwned(owner, target));
            owner.Patch(target, prefix, postfix, transpiler, finalizer, null);
        }

        internal static void PatchRequired(Harmony owner, MethodBase target, string label, HarmonyMethod prefix = null,
            HarmonyMethod postfix = null, HarmonyMethod transpiler = null, HarmonyMethod finalizer = null) {
            ArgumentNullException.ThrowIfNull(owner);
            if (target == null)
                throw new MissingMethodException($"Required Harmony target missing: {label}");
            Patch(owner, target, prefix, postfix, transpiler, finalizer);
        }

        // Shared hot-dispatch hub patches are owned by HotDispatchHubs (unpatched in ModuleHost.Release()),
        // never bound to the first subscribing module's registration lease or Undo list.
        internal static void PatchHub(Harmony hubOwner, MethodBase target, string label, HarmonyMethod prefix = null,
            HarmonyMethod postfix = null, HarmonyMethod transpiler = null, HarmonyMethod finalizer = null) {
            ArgumentNullException.ThrowIfNull(hubOwner);
            if (target == null)
                throw new MissingMethodException($"Required Harmony hub target missing: {label}");
            hubOwner.Patch(target, prefix, postfix, transpiler, finalizer, null);
        }

        internal static bool PatchOptional(Harmony owner, MethodBase target, string label, HarmonyMethod prefix = null,
            HarmonyMethod postfix = null, HarmonyMethod transpiler = null, HarmonyMethod finalizer = null) {
            ArgumentNullException.ThrowIfNull(owner);
            if (target == null) {
                ModLog.RateLimited("patch.opt.missing." + label, $"Optional Harmony target missing: {label}");
                return false;
            }
            Patch(owner, target, prefix, postfix, transpiler, finalizer);
            return true;
        }

        // Separate lease for optional presentation adapters. A rejected scene layout must
        // never tear down weather networking/physics, the parent or an unrelated owner.
        internal static bool AttachOptional(Harmony parent, string suffix, Action<Harmony> install) {
            ArgumentNullException.ThrowIfNull(install);
            Entry outer = registering;
            if (outer == null || !ReferenceEquals(outer.Owner, parent) || string.IsNullOrEmpty(suffix) || suffix.Contains('.'))
                throw new InvalidOperationException("optional hooks require a unique local name and a mounting owner");
            string id = outer.Spec.Id + "." + suffix;
            string harmonyId = parent.Id + "." + suffix;
            if (outer.Children.Exists(child => child.Spec.Id == id))
                throw new InvalidOperationException("duplicate optional feature: " + id);
            if (Harmony.HasAnyPatches(harmonyId)) {
                ReportFailure(id, new InvalidOperationException("existing patch owner retained"));
                return false;
            }
            var child = new Entry(new ModuleSpec(0, id, new OptionalHooks(install)), new Harmony(harmonyId));
            outer.Children.Add(child);
            outer.Undo.Add(() => Close(child));
            if (Enter(child, false)) return true;
            Close(child);
            return false;
        }

        internal static void CheckOwners(ModuleSpec[] plan) {
            var reserved = new HashSet<string>(StringComparer.Ordinal) { "vostok.host", "vostok.hub.hotdispatch" };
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
#if SERVER
            ModuleCatalog.DeclareDocuments();
#endif
            foreach (var spec in plan) {
                if (Blocked(spec)) continue;
                var entry = new Entry(spec, new Harmony("vostok." + spec.Id));
                modules.Add(entry);
                if (Enter(entry, false)) live.Add(spec.Id);
                else Close(entry);
            }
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
            Entry previous = registering;
            registering = entry;
            try {
                if (content) ((IContentModule)entry.Spec.Module).OnContentLoaded(entry.Owner);
                else entry.Spec.Module.Attach(entry.Owner);
                // A successfully installed child is still unpublished until its enclosing
                // attach completes. No command or route can enter a half-initialised module.
                if (previous == null) Publish(entry);
                return true;
            } catch (Exception error) {
                ReportFailure(entry.Spec.Id + (content ? " content" : " attach"), error);
                return false;
            } finally {
                registering = previous;
            }
        }

        private static void Publish(Entry entry) {
            VostokNet.CommitRoutes(entry);
            ModCommands.Commit(entry);
            foreach (var child in entry.Children) {
                if (child.Closed) continue;
                try { Publish(child); }
                catch (Exception error) {
                    ReportFailure(child.Spec.Id + " publication", error);
                    Close(child);
                }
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
            var context = new RoundContext(RoundGeneration);
            CharacterRuntime.Reset();
            // Phase 1: open the new round scope in VostokNet BEFORE any module's RoundStart() executes.
#if CLIENT
            VostokNet.RoundTransitionStarting(RoundGeneration);
#endif
            // Phase 2: module RoundStart().
            foreach (var entry in modules) {
                if (entry.Closed) continue;
                entry.Started = true;
                try { entry.Spec.Module.RoundStart(); }
                catch (Exception error) {
                    ReportFailure(entry.Spec.Id + " round start", error);
                    Disable(entry);
                }
            }
            // Phase 3: post-start hook for initial snapshots & dependent directors.
            foreach (var entry in modules) {
                if (entry.Closed || !entry.Started || entry.Spec.Module is not IRoundReady ready) continue;
                try { ready.OnRoundReady(context); }
                catch (Exception error) {
                    ReportFailure(entry.Spec.Id + " round ready", error);
                    Disable(entry);
                }
            }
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

        private static void RemoveOwned(Harmony owner, MethodBase target) {
            var info = Harmony.GetPatchInfo(target);
            if (info == null) return;
            foreach (string id in info.Owners) {
                if (!string.Equals(id, owner.Id, StringComparison.Ordinal)) continue;
                owner.Unpatch(target, HarmonyPatchType.All, owner.Id);
                return;
            }
        }

        private static void Unpatch(Harmony owner) {
            Cleanup(owner.Id, () => {
                // Older callers install directly through Harmony. Release the remaining
                // owned targets, never Harmony.UnpatchAll() or another mod's callbacks.
                var targets = owner.GetPatchedMethods().ToArray();
                for (int i = targets.Length - 1; i >= 0; --i) {
                    MethodBase target = targets[i];
                    Cleanup(owner.Id, () => RemoveOwned(owner, target));
                }
            });
        }

        private static void Silence(Entry entry) {
            ModCommands.Quiesce(entry);
            Cleanup(entry.Spec.Id, () => VostokNet.RemoveRoutes(entry));
            foreach (var child in entry.Children) if (!child.Closed) Silence(child);
        }

        private static void Close(Entry entry) {
            if (entry.Closed) return;
            entry.Closed = true;
            string id = entry.Spec.Id;
            live.Remove(id);
            Silence(entry);
            End(entry);
            for (int i = entry.Undo.Count - 1; i >= 0; i--) Cleanup(id, entry.Undo[i]);
            entry.Undo.Clear();
            entry.Children.Clear();
            ModCommands.Remove(entry);
            Unpatch(entry.Owner);
            PatchGuard.Forget(entry.Owner);
            Cleanup(id, entry.Spec.Module.Release);
        }

        internal static void Release() {
            if (hostHarmony == null) return;
            var binding = rounds;
            rounds = null;
            if (binding != null) Cleanup("round binding", binding.Dispose);
            for (int i = modules.Count - 1; i >= 0; i--) Close(modules[i]);
            modules.Clear();
            live.Clear();
            Cleanup("humans", Humans.Release);
            Cleanup("tags", Tagged.Release);
            Cleanup("migration", VostokComponentMigration.Release);
            Unpatch(hostHarmony);
            hostHarmony = null;
            HotDispatchHubs.Reset();
            PatchGuard.Reset();
            CharacterRuntime.Reset();
        }

        private sealed class RoundBinding(ISimpleHookService hooks) {
            private GameSession session;
            private Level level;
            private bool ready, active, startAttempted, stopAttempted;

            internal void Attach() {
                // A service may throw after installing; attempt deregistration only
                // for callbacks we actually submitted. Stale callbacks observe rounds != this.
                startAttempted = true;
                hooks.RegisterHook((PluginRoundStartedDelegate)Start);
                stopAttempted = true;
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
                if (stopAttempted) Cleanup("round end hook", () => hooks.DeregisterHook((PluginRoundEndedDelegate)Stop));
                if (startAttempted) Cleanup("round start hook", () => hooks.DeregisterHook((PluginRoundStartedDelegate)Start));
                stopAttempted = startAttempted = ready = false;
                Finish();
            }
        }
    }
}
