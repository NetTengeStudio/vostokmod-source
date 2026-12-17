using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Vostok.Core;

// Observe only explicitly opted-in boundaries. A finalizer cannot roll back a partly
// executed native method, GPU write or physics step. Never swallow or retry the call,
// and never remove a patch inferred from a stack trace (several owners may share it).
public static class PatchGuard
{
    private static readonly Dictionary<Harmony, HashSet<MethodBase>> watched = new();
    private static readonly FaultBreaker repeated = new(FaultPolicy.TripLimit);
    private static readonly HarmonyMethod observe = new(typeof(PatchGuard), nameof(Contain));
    public static int Covered { get; private set; }
    public static int Tripped { get; private set; }

    public static void Watch(Harmony owner, MethodBase target)
    {
        if (target == null) return;
        if (!watched.TryGetValue(owner, out var set)) watched.Add(owner, set = new());
        if (!set.Add(target)) return;
        try { ModuleHost.Patch(owner, target, finalizer: observe); Covered++; }
        catch { set.Remove(target); throw; }
    }

    public static Exception Contain(Exception __exception, MethodBase __originalMethod)
    {
        if (__exception == null) return null;
        try
        {
            MethodBase origin = FaultPolicy.Origin(__exception);
            if (origin != null && ReferenceEquals(origin.DeclaringType?.Assembly, typeof(PatchGuard).Assembly))
            {
                string site = FaultPolicy.KeyOf(__originalMethod) + " <- " + FaultPolicy.KeyOf(origin);
                bool first = repeated.Count(site) == 0;
                if (repeated.Record(site)) Tripped++;
                if (first) ModLog.Warning("Patch exception propagated: " + site + ": " + __exception.Message);
            }
        }
        catch (Exception) { /* Observing a failure must never replace it. */ }
        return __exception;
    }

    internal static void Forget(Harmony owner)
    {
        if (watched.Remove(owner, out var sites)) Covered -= sites.Count;
    }

    public static void Reset() { watched.Clear(); repeated.Reset(); Covered = Tripped = 0; }
}
