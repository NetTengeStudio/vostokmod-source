using System;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma;
using FarseerPhysics.Dynamics;
using HarmonyLib;
#if CLIENT
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#else
using Barotrauma.Networking;
#endif

namespace Vostok.Core;

/// <summary>
/// Consolidated Harmony dispatchers for Barotrauma's hot loop methods.
/// Installs ONE Prefix/Postfix per hot engine method, invokes ordered module slots with per-slot fault isolation,
/// and automatically unsubscribes on module Release().
/// </summary>
internal static class HotDispatchHubs
{
    private sealed class Slot<TDelegate> where TDelegate : Delegate
    {
        internal readonly string Name;
        internal readonly int Priority;
        internal readonly object Owner;
        internal readonly TDelegate Callback;
        internal readonly Action OnTrip;
        internal readonly SubsystemGuard Guard;

        internal Slot(string name, int priority, object owner, TDelegate callback, FaultRecoveryMode recoveryMode, Action onTrip)
        {
            Name = name;
            Priority = priority;
            Owner = owner;
            Callback = callback;
            OnTrip = onTrip;
            Guard = new SubsystemGuard(FaultPolicy.TripLimit, typeof(HotDispatchHubs).Assembly, ModLog.Error, recoveryMode);
        }
    }

    private sealed class OrderedSlots<TDelegate> where TDelegate : Delegate
    {
        private readonly object gate = new();
        private readonly List<Slot<TDelegate>> list = new();
        private volatile Slot<TDelegate>[] snapshot = Array.Empty<Slot<TDelegate>>();

        internal Slot<TDelegate>[] Snapshot => snapshot;
        internal int Count => snapshot.Length;

        internal void Add(string name, int priority, TDelegate callback, FaultRecoveryMode recoveryMode = FaultRecoveryMode.StatelessRetry, Action onTrip = null)
        {
            ArgumentNullException.ThrowIfNull(callback);
            object owner = ModuleHost.Registration;
            var slot = new Slot<TDelegate>(name ?? callback.Method.Name, priority, owner, callback, recoveryMode, onTrip);
            lock (gate)
            {
                list.Add(slot);
                list.Sort((a, b) =>
                {
                    int cmp = b.Priority.CompareTo(a.Priority);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.Name, b.Name);
                });
                snapshot = list.ToArray();
            }
            ModuleHost.OnRelease(() => Remove(slot));
        }

        private void Remove(Slot<TDelegate> slot)
        {
            lock (gate)
            {
                if (!list.Remove(slot)) return;
                snapshot = list.ToArray();
            }
        }

        internal void Clear()
        {
            lock (gate)
            {
                list.Clear();
                snapshot = Array.Empty<Slot<TDelegate>>();
            }
        }
    }

    private static readonly object installGate = new();
    private static Harmony hubHarmony;

    private static readonly OrderedSlots<Action<World, float>> worldStepPre = new();
    private static readonly OrderedSlots<Action<World, float, bool>> worldStepPost = new();
    private static bool worldStepInstalled;

#if CLIENT
    private static readonly OrderedSlots<Action<GameTime>> gameUpdatePost = new();
    private static readonly OrderedSlots<Action<double>> gameScreenUpdatePre = new();
    private static readonly OrderedSlots<Action<double>> gameScreenUpdatePost = new();
    private static readonly OrderedSlots<Action<SpriteBatch, Camera>> guiDrawPost = new();
    private static readonly OrderedSlots<Action<Character, float, Camera, bool>> controlLocalPost = new();
    private static bool gameUpdateInstalled, gameScreenUpdateInstalled, guiDrawInstalled, controlLocalInstalled;
#else
    private static readonly OrderedSlots<Action<float>> serverUpdatePost = new();
    private static bool serverUpdateInstalled;
#endif

    private static Harmony EnsureHarmony()
    {
        if (hubHarmony != null) return hubHarmony;
        hubHarmony = new Harmony("vostok.hub.hotdispatch");
        return hubHarmony;
    }

    internal static void SubscribeWorldStep(string name, int priority, Action<World, float> prefix = null, Action<World, float, bool> postfix = null,
        FaultRecoveryMode recoveryMode = FaultRecoveryMode.StatelessRetry, Action onTrip = null)
    {
        lock (installGate)
        {
            if (!worldStepInstalled)
            {
                MethodInfo target = AccessTools.Method(typeof(World), nameof(World.Step), new[] { typeof(float) });
                ModuleHost.PatchHub(EnsureHarmony(), target, "World.Step(float)",
                    prefix: new HarmonyMethod(typeof(HotDispatchHubs), nameof(OnWorldStepPre)) { priority = HarmonyLib.Priority.First + 100 },
                    postfix: new HarmonyMethod(typeof(HotDispatchHubs), nameof(OnWorldStepPost)));
                worldStepInstalled = true;
            }
            if (prefix != null) worldStepPre.Add(name + ".pre", priority, prefix, recoveryMode, onTrip);
            if (postfix != null) worldStepPost.Add(name + ".post", priority, postfix, recoveryMode, onTrip);
        }
    }

    internal static void InvokeWorldStepPreForTest(World world, float dt) => OnWorldStepPre(world, dt);
    internal static void InvokeWorldStepPostForTest(World world, float dt, bool runOriginal) => OnWorldStepPost(world, dt, runOriginal);
    internal static void AddWorldStepSlotForTest(string name, int priority, Action<World, float> prefix = null, Action<World, float, bool> postfix = null,
        FaultRecoveryMode recoveryMode = FaultRecoveryMode.StatelessRetry, Action onTrip = null)
    {
        if (prefix != null) worldStepPre.Add(name + ".pre", priority, prefix, recoveryMode, onTrip);
        if (postfix != null) worldStepPost.Add(name + ".post", priority, postfix, recoveryMode, onTrip);
    }

    private static void OnWorldStepPre(World __instance, float __0)
    {
        var slots = worldStepPre.Snapshot;
        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            s.Guard.Run(s.Name, () => s.Callback(__instance, __0), s.OnTrip);
        }
    }

    private static void OnWorldStepPost(World __instance, float __0, bool __runOriginal)
    {
        var slots = worldStepPost.Snapshot;
        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            s.Guard.Run(s.Name, () => s.Callback(__instance, __0, __runOriginal), s.OnTrip);
        }
    }

#if CLIENT
    internal static void SubscribeGameUpdate(string name, int priority, Action<GameTime> postfix,
        FaultRecoveryMode recoveryMode = FaultRecoveryMode.StatelessRetry, Action onTrip = null)
    {
        lock (installGate)
        {
            if (!gameUpdateInstalled)
            {
                MethodInfo target = AccessTools.Method(typeof(GameMain), "Update", new[] { typeof(GameTime) });
                ModuleHost.PatchHub(EnsureHarmony(), target, "GameMain.Update(GameTime)",
                    postfix: new HarmonyMethod(typeof(HotDispatchHubs), nameof(OnGameUpdatePost)));
                gameUpdateInstalled = true;
            }
            gameUpdatePost.Add(name, priority, postfix, recoveryMode, onTrip);
        }
    }

    private static void OnGameUpdatePost(GameTime __0)
    {
        var slots = gameUpdatePost.Snapshot;
        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            s.Guard.Run(s.Name, () => s.Callback(__0), s.OnTrip);
        }
    }

    internal static void SubscribeGameScreenUpdate(string name, int priority, Action<double> prefix = null, Action<double> postfix = null,
        FaultRecoveryMode recoveryMode = FaultRecoveryMode.StatelessRetry, Action onTrip = null)
    {
        lock (installGate)
        {
            if (!gameScreenUpdateInstalled)
            {
                MethodInfo target = AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Update), new[] { typeof(double) });
                ModuleHost.PatchHub(EnsureHarmony(), target, "GameScreen.Update(double)",
                    prefix: new HarmonyMethod(typeof(HotDispatchHubs), nameof(OnGameScreenUpdatePre)),
                    postfix: new HarmonyMethod(typeof(HotDispatchHubs), nameof(OnGameScreenUpdatePost)));
                gameScreenUpdateInstalled = true;
            }
            if (prefix != null) gameScreenUpdatePre.Add(name + ".pre", priority, prefix, recoveryMode, onTrip);
            if (postfix != null) gameScreenUpdatePost.Add(name + ".post", priority, postfix, recoveryMode, onTrip);
        }
    }

    private static void OnGameScreenUpdatePre(double __0)
    {
        var slots = gameScreenUpdatePre.Snapshot;
        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            s.Guard.Run(s.Name, () => s.Callback(__0), s.OnTrip);
        }
    }

    private static void OnGameScreenUpdatePost(double __0)
    {
        var slots = gameScreenUpdatePost.Snapshot;
        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            s.Guard.Run(s.Name, () => s.Callback(__0), s.OnTrip);
        }
    }

    internal static void SubscribeGuiDraw(string name, int priority, Action<SpriteBatch, Camera> postfix,
        FaultRecoveryMode recoveryMode = FaultRecoveryMode.StatelessRetry, Action onTrip = null)
    {
        lock (installGate)
        {
            if (!guiDrawInstalled)
            {
                MethodInfo target = AccessTools.Method(typeof(GUI), nameof(GUI.Draw), new[] { typeof(Camera), typeof(SpriteBatch) });
                ModuleHost.PatchHub(EnsureHarmony(), target, "GUI.Draw(Camera, SpriteBatch)",
                    postfix: new HarmonyMethod(typeof(HotDispatchHubs), nameof(OnGuiDrawPost)));
                guiDrawInstalled = true;
            }
            guiDrawPost.Add(name, priority, postfix, recoveryMode, onTrip);
        }
    }

    private static void OnGuiDrawPost(Camera __0, SpriteBatch __1)
    {
        var slots = guiDrawPost.Snapshot;
        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            s.Guard.Run(s.Name, () => s.Callback(__1, __0), s.OnTrip);
        }
    }

    internal static void SubscribeControlLocalPlayer(string name, int priority, Action<Character, float, Camera, bool> postfix,
        FaultRecoveryMode recoveryMode = FaultRecoveryMode.StatelessRetry, Action onTrip = null)
    {
        lock (installGate)
        {
            if (!controlLocalInstalled)
            {
                MethodInfo target = AccessTools.Method(typeof(Character), "ControlLocalPlayer", new[] { typeof(float), typeof(Camera), typeof(bool) });
                ModuleHost.PatchHub(EnsureHarmony(), target, "Character.ControlLocalPlayer",
                    postfix: new HarmonyMethod(typeof(HotDispatchHubs), nameof(OnControlLocalPost)));
                controlLocalInstalled = true;
            }
            controlLocalPost.Add(name, priority, postfix, recoveryMode, onTrip);
        }
    }

    private static void OnControlLocalPost(Character __instance, float __0, Camera __1, bool __2)
    {
        var slots = controlLocalPost.Snapshot;
        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            s.Guard.Run(s.Name, () => s.Callback(__instance, __0, __1, __2), s.OnTrip);
        }
    }
#else
    internal static void SubscribeServerUpdate(string name, int priority, Action<float> postfix,
        FaultRecoveryMode recoveryMode = FaultRecoveryMode.StatelessRetry, Action onTrip = null)
    {
        lock (installGate)
        {
            if (!serverUpdateInstalled)
            {
                MethodInfo target = AccessTools.Method(typeof(GameServer), nameof(GameServer.Update), new[] { typeof(float) });
                ModuleHost.PatchHub(EnsureHarmony(), target, "GameServer.Update(float)",
                    postfix: new HarmonyMethod(typeof(HotDispatchHubs), nameof(OnServerUpdatePost)));
                serverUpdateInstalled = true;
            }
            serverUpdatePost.Add(name, priority, postfix, recoveryMode, onTrip);
        }
    }

    private static void OnServerUpdatePost(float __0)
    {
        var slots = serverUpdatePost.Snapshot;
        for (int i = 0; i < slots.Length; i++)
        {
            var s = slots[i];
            s.Guard.Run(s.Name, () => s.Callback(__0), s.OnTrip);
        }
    }
#endif

    internal static void Reset()
    {
        lock (installGate)
        {
            worldStepPre.Clear();
            worldStepPost.Clear();
#if CLIENT
            gameUpdatePost.Clear();
            gameScreenUpdatePre.Clear();
            gameScreenUpdatePost.Clear();
            guiDrawPost.Clear();
            controlLocalPost.Clear();
            gameUpdateInstalled = gameScreenUpdateInstalled = guiDrawInstalled = controlLocalInstalled = false;
#else
            serverUpdatePost.Clear();
            serverUpdateInstalled = false;
#endif
            worldStepInstalled = false;
            if (hubHarmony != null)
            {
                try { hubHarmony.UnpatchSelf(); }
                catch (Exception ex) { ModLog.RateLimited("hub.unpatch", $"HotDispatchHubs unpatch error: {ex.Message}"); }
                hubHarmony = null;
            }
        }
    }
}
