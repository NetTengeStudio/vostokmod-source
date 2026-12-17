using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace Vostok.Core {
    public static class PatchGuard {
        private static readonly Assembly mine = typeof(PatchGuard).Assembly;
        private static readonly FaultBreaker breaker = new FaultBreaker(FaultPolicy.TripLimit);
        private static readonly Dictionary<MethodBase, List<Harmony>> covers = new Dictionary<MethodBase, List<Harmony>>();
        private static readonly HarmonyMethod finalizer = new HarmonyMethod(AccessTools.Method(typeof(PatchGuard), nameof(Contain)));

        public static int Covered { get; private set; }
        public static int Swallowed { get; private set; }
        public static int Tripped { get; private set; }
        public static int Skipped { get; private set; }

        public static void Cover(Harmony harmony) {
            MethodBase[] methods;
            try { methods = harmony.GetPatchedMethods().ToArray(); }
            catch (Exception error) {
                ModLog.Error("patch guard cannot list patched methods: " + error.Message);
                return;
            }
            for (int i = 0; i < methods.Length; i++) { Watch(harmony, methods[i]); }
        }

        public static void Watch(Harmony harmony, MethodBase method) {
            if (method == null) { return; }
            try {
                if (covers.TryGetValue(method, out List<Harmony> owners) && owners.Contains(harmony)) { return; }
                harmony.Patch(method, finalizer: finalizer);
                if (owners == null) { covers[method] = owners = new List<Harmony>(2); }
                owners.Add(harmony);
                Covered++;
            } catch (Exception error) {
                Skipped++;
                ModLog.Once("patch guard skips " + FaultPolicy.KeyOf(method) + ": " + error.Message);
            }
        }

        public static void WatchOverrides(Harmony harmony) {
            Type[] types;
            try { types = mine.GetTypes(); }
            catch (ReflectionTypeLoadException error) { types = error.Types.Where(type => type != null).ToArray(); }
            const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (int i = 0; i < types.Length; i++) {
                if (!typeof(ItemComponent).IsAssignableFrom(types[i]) || types[i].IsGenericTypeDefinition) { continue; }
                MethodInfo[] methods = types[i].GetMethods(Declared);
                for (int j = 0; j < methods.Length; j++) {
                    MethodInfo method = methods[j];
                    if (method.IsAbstract || !method.IsVirtual || method.GetBaseDefinition().DeclaringType == method.DeclaringType) { continue; }
                    Watch(harmony, method);
                }
            }
        }

        public static Exception Contain(Exception __exception, MethodBase __originalMethod) {
            if (__exception == null) { return null; }
            try {
                if (!FaultPolicy.Owns(__exception, mine)) { return __exception; }
                string targetKey = FaultPolicy.KeyOf(__originalMethod);
                MethodInfo culprit = FindFaultingPatch(__originalMethod, __exception, out Harmony culpritOwner);
                string breakerKey = culprit != null ? targetKey + " -> " + FaultPolicy.KeyOf(culprit) : targetKey;
                Swallowed++;
                bool tripped = breaker.Record(breakerKey);
                if (breaker.Count(breakerKey) == 1) { ModLog.Error("contained " + FaultPolicy.Describe(__exception, mine) + " in " + breakerKey); }
                if (tripped) { Trip(__originalMethod, targetKey, culprit, culpritOwner); }
                return null;
            } catch (Exception) {
                return __exception;
            }
        }

        internal static void Forget(Harmony owner) {
            foreach (var pair in covers) {
                if (!pair.Value.Remove(owner)) continue;
                Covered--;
                if (pair.Value.Count == 0) covers.Remove(pair.Key);
            }
        }

        public static void Reset() {
            covers.Clear();
            breaker.Reset();
            Covered = 0;
            Swallowed = 0;
            Tripped = 0;
            Skipped = 0;
        }

        private static MethodInfo FindFaultingPatch(MethodBase method, Exception error, out Harmony culpritOwner) {
            culpritOwner = null;
            if (method == null || error == null || !covers.TryGetValue(method, out List<Harmony> owners)) { return null; }
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null) { return null; }
            for (int depth = 0; error != null && depth < 8; depth++, error = error.InnerException) {
                System.Diagnostics.StackFrame[] frames = new System.Diagnostics.StackTrace(error, false).GetFrames();
                if (frames == null) { continue; }
                for (int i = 0; i < frames.Length; i++) {
                    MethodBase frameMethod = frames[i].GetMethod();
                    if (frameMethod == null || !ReferenceEquals(frameMethod.DeclaringType?.Assembly, mine)) { continue; }
                    MethodInfo matched = MatchPatch(info.Prefixes, frameMethod, owners, out culpritOwner)
                        ?? MatchPatch(info.Postfixes, frameMethod, owners, out culpritOwner)
                        ?? MatchPatch(info.Finalizers, frameMethod, owners, out culpritOwner);
                    if (matched != null) { return matched; }
                }
            }
            return null;
        }

        private static MethodInfo MatchPatch(IReadOnlyCollection<Patch> list, MethodBase frameMethod, List<Harmony> owners, out Harmony owner) {
            owner = null;
            if (list == null) { return null; }
            foreach (Patch p in list) {
                if (p?.PatchMethod == null || p.PatchMethod == finalizer.method) { continue; }
                if (!ReferenceEquals(p.PatchMethod, frameMethod) &&
                    (!ReferenceEquals(p.PatchMethod.Module, frameMethod.Module) || p.PatchMethod.MetadataToken != frameMethod.MetadataToken)) { continue; }
                for (int i = 0; i < owners.Count; i++) {
                    if (string.Equals(owners[i].Id, p.owner, StringComparison.Ordinal)) {
                        owner = owners[i];
                        return p.PatchMethod;
                    }
                }
            }
            return null;
        }

        private static void Trip(MethodBase method, string key, MethodInfo culprit, Harmony culpritOwner) {
            Tripped++;
            if (method == null || !covers.ContainsKey(method)) return;
            if (culprit != null && culpritOwner != null && Harmony.GetPatchInfo(method) is { } info) {
                bool Shared(Patch patch) => patch.PatchMethod == culprit && patch.owner != culpritOwner.Id;
                if (info.Prefixes.Any(Shared) || info.Postfixes.Any(Shared) || info.Finalizers.Any(Shared) ||
                    info.Transpilers.Any(Shared) || info.ILManipulators.Any(Shared)) {
                    ModLog.Error("shared patch has no unique owner: " + key);
                    return;
                }
                try {
                    culpritOwner.Unpatch(method, culprit);
                    ModLog.Error(key + " patch " + FaultPolicy.KeyOf(culprit) + " failed " + FaultPolicy.TripLimit + " times; only that patch is removed and other hooks keep running");
                    return;
                } catch (Exception error) {
                    ModLog.Error("patch guard cannot surgically unpatch " + key + " -> " + FaultPolicy.KeyOf(culprit) + ": " + error.Message);
                }
            }
            ModLog.Error("patch owner not isolated, retaining other hooks: " + key);
        }
    }
}
