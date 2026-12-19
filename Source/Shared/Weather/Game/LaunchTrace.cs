using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Plugins;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Weather;

// Observes a fixed GameScreen tick around its existing World.Step. Nothing feeds
// back into the engine, animation, or weather. The off path never touches a buffer.
internal static class LaunchTrace
{
    private const float DeltaThreshold = 3f; // native velocity units per second; magnitude of the change, not acceleration
    private const int LinesPerTick = 16;
    private const string CommandName = "vostok_launch_trace";

    private static Dictionary<Character, TickSamples> samples;
    private static bool enabled, inTick;
    private static int worldEntries, worldExits;
    private static long tick;

    private readonly record struct Sample(
        Vector2 Velocity, Vector2 Position, float FloorY, bool OnGround,
        bool InHull, bool InWater, ushort FrameId, PhysicsBody Body);

    private struct TickSamples
    {
        internal Sample Start, AtWorldEntry, AtWorldExit;
        internal bool HasWorldEntry, HasWorldExit;
    }

    internal static void Attach(Harmony harmony)
    {
        // Direct, allocation-free guards. A new HotDispatchHubs slot would add
        // a per-call capturing delegate even when diagnostics are disabled.
        ModuleHost.PatchRequired(harmony, AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Update), new[] { typeof(double) }),
            "LaunchTrace: GameScreen.Update(double)",
            prefix: new HarmonyMethod(typeof(LaunchTrace), nameof(BeforeTick)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(LaunchTrace), nameof(AfterTick)) { priority = Priority.Last });
        ModuleHost.PatchRequired(harmony, AccessTools.Method(typeof(World), nameof(World.Step), new[] { typeof(float) }),
            "LaunchTrace: World.Step(float)",
            prefix: new HarmonyMethod(typeof(LaunchTrace), nameof(BeforeWorld)) { priority = Priority.First },
            postfix: new HarmonyMethod(typeof(LaunchTrace), nameof(AfterWorld)) { priority = Priority.Last });
        ModuleHost.OnRelease(Stop);
        ModCommands.Register(CommandName, "vostok_launch_trace on|off: local fixed-tick velocity diagnostics", CommandFlags.DoNotRelayToServer, Command
#if SERVER
            // Explicitly deny remote execution; a native null handler can fall back to OnExecute.
            , remote: (_, _, _) => { }
#endif
        );
    }

    private static void Command(string[] args)
    {
        if (args.Length != 1 ||
            !(string.Equals(args[0], "on", StringComparison.OrdinalIgnoreCase) || string.Equals(args[0], "off", StringComparison.OrdinalIgnoreCase)))
        {
            ModLog.Message("Usage: vostok_launch_trace on|off");
            return;
        }
        if (string.Equals(args[0], "off", StringComparison.OrdinalIgnoreCase))
        {
            Stop();
            ModLog.Message("[vostok_launch_trace] off");
            return;
        }
        samples ??= new(64, ReferenceEqualityComparer.Instance);
        enabled = true;
        ModLog.Message("[vostok_launch_trace] on (|deltaV| >= 3 native units/s, fixed local tick, max 16 events per tick)");
    }

    internal static void ResetTick()
    {
        inTick = false;
        samples?.Clear();
    }

    private static void Stop()
    {
        enabled = false;
        ResetTick();
        samples = null;
    }

    private static void BeforeTick(GameScreen __instance)
    {
        if (!enabled || !ReferenceEquals(__instance, GameMain.GameScreen)) return;
        ResetTick();
        if (GameMain.World == null || GameMain.GameSession == null) return;
        try
        {
            tick = (long)Math.Round(Timing.TotalTime / Timing.Step);
            worldEntries = worldExits = 0;
            var characters = Character.CharacterList;
            for (int i = 0; i < characters.Count; i++)
                if (TryRead(characters[i], out Sample start))
                    samples[characters[i]] = new TickSamples { Start = start };
            inTick = true;
        }
        catch (Exception error) { DisableAfterFailure(error); }
    }

    private static void BeforeWorld(World __instance, float __0)
    {
        if (!enabled || !inTick || __0 <= 0f || !ReferenceEquals(__instance, GameMain.World)) return;
        if (++worldEntries == 1) CaptureWorld(entering: true);
    }

    private static void AfterWorld(World __instance, float __0, bool __runOriginal)
    {
        if (!enabled || !inTick || !__runOriginal || __0 <= 0f || !ReferenceEquals(__instance, GameMain.World)) return;
        if (++worldExits == 1) CaptureWorld(entering: false);
    }

    private static void CaptureWorld(bool entering)
    {
        try
        {
            var characters = Character.CharacterList;
            for (int i = 0; i < characters.Count; i++)
            {
                Character character = characters[i];
                if (!TryRead(character, out Sample current)) continue;
                ref TickSamples entry = ref CollectionsMarshal.GetValueRefOrNullRef(samples, character);
                if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref entry)) continue;
                if (entering) { entry.AtWorldEntry = current; entry.HasWorldEntry = true; }
                else { entry.AtWorldExit = current; entry.HasWorldExit = true; }
            }
        }
        catch (Exception error) { DisableAfterFailure(error); }
    }

    private static void AfterTick(GameScreen __instance, bool __runOriginal)
    {
        if (!enabled || !inTick || !ReferenceEquals(__instance, GameMain.GameScreen)) return;
        inTick = false;
        if (!__runOriginal || worldEntries != 1 || worldExits != 1) return;
        int events = 0;
        try
        {
            foreach (var pair in samples)
            {
                Character character = pair.Key;
                TickSamples taken = pair.Value;
                if (!TryRead(character, out Sample end)) continue;
                Sample before = taken.Start, after = end;
                string phase = "tick";
                float deltaSq = DeltaSquared(before, after);
                if (taken.HasWorldEntry && taken.HasWorldExit)
                {
                    Compare(taken.Start, taken.AtWorldEntry, "beforeWorld");
                    Compare(taken.AtWorldEntry, taken.AtWorldExit, "world");
                    Compare(taken.AtWorldExit, end, "afterWorld");
                }
                if (!(deltaSq >= DeltaThreshold * DeltaThreshold)) continue;
                if (events++ < LinesPerTick)
                    Emit(character.ID, tick, phase, before, after, deltaSq);

                void Compare(in Sample from, in Sample to, string boundary)
                {
                    float candidate = DeltaSquared(from, to);
                    if (candidate < deltaSq || (candidate == deltaSq && phase != "tick")) return;
                    deltaSq = candidate;
                    before = from;
                    after = to;
                    phase = boundary;
                }
            }
            if (events > LinesPerTick)
                ModLog.Message(FormattableString.Invariant($"[vostok_launch_trace] tick={tick} suppressed={events - LinesPerTick}"));
        }
        catch (Exception error) { DisableAfterFailure(error); }
    }

    private static bool TryRead(Character character, out Sample sample)
    {
        sample = default;
        if (character == null || character.Removed || !character.Enabled || !character.IsHumanoid ||
            character.AnimController is not { Frozen: false } anim) return false;
        PhysicsBody body = anim.ColliderControlsMovement ? anim.Collider : anim.MainLimb?.body;
        if (body == null || !body.Enabled) return false;
        Submarine submarine = character.Submarine;
        Vector2 worldVelocity = body.LinearVelocity + (submarine?.Velocity ?? Vector2.Zero);
        Vector2 worldPosition = character.WorldPosition;
        if (!float.IsFinite(worldVelocity.X) || !float.IsFinite(worldVelocity.Y) ||
            !float.IsFinite(worldPosition.X) || !float.IsFinite(worldPosition.Y)) return false;
        sample = new Sample(worldVelocity, worldPosition, anim.FloorY, anim.OnGround,
            character.CurrentHull != null, anim.InWater, submarine?.ID ?? 0, body);
        return true;
    }

    private static float DeltaSquared(in Sample before, in Sample after)
    {
        float squared = (after.Velocity - before.Velocity).LengthSquared();
        return float.IsFinite(squared) ? squared : 0f;
    }

    private static void Emit(ushort id, long atTick, string phase, in Sample before, in Sample after, float deltaSq)
    {
#if SERVER
        const string role = "server";
#else
        string role = WeatherService.Authority ? "sp" : "client";
#endif
        // A control-body switch is relevant evidence but is not by itself a
        // force on either body. Keep it explicit in the diagnostic output.
        bool bodyChanged = !ReferenceEquals(before.Body, after.Body);
        // This is a sampled support/height transition, not a fixture identity.
        bool supportChanged = before.OnGround != after.OnGround || before.FrameId != after.FrameId ||
            (float.IsFinite(before.FloorY) && float.IsFinite(after.FloorY) && MathF.Abs(before.FloorY - after.FloorY) > 0.05f);
        ModLog.Message(FormattableString.Invariant($"[vostok_launch_trace] role={role} char={id} tick={atTick} phase={phase} deltaV={MathF.Sqrt(deltaSq):F3} floorY={after.FloorY:F3} prevFloorY={before.FloorY:F3} supportChanged={supportChanged} bodyChanged={bodyChanged} groundBefore={before.OnGround} groundAfter={after.OnGround} frameBefore={before.FrameId} frameAfter={after.FrameId} velBefore=({before.Velocity.X:F3},{before.Velocity.Y:F3}) velAfter=({after.Velocity.X:F3},{after.Velocity.Y:F3}) inHull={after.InHull} inWater={after.InWater} pos=({after.Position.X:F2},{after.Position.Y:F2})"));
    }

    private static void DisableAfterFailure(Exception error)
    {
        Stop();
        try { ModLog.Warning("[vostok_launch_trace] disabled after diagnostic error: " + error.GetType().Name); }
        catch (Exception) { /* A diagnostic cannot change the native tick. */ }
    }
}
