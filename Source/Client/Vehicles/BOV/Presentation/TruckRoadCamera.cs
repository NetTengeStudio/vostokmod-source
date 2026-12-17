using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Lights;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Vehicles.Physics;
#if SNOW_RD
using Vostok.Contracts;
#endif

namespace Vostok.Vehicles;

// Camera.MoveCamera reads an already selected vanilla/road-cabin TargetPos.
// Bias only the value on the IL stack used to form its follow displacement.
// We never set TargetPos, Position, Zoom, rotation, pan, aim or shake. Its own integrator
// still moves the camera, with its normal drag/zoom and interpolation.
internal static class TruckRoadCamera
{
    private static bool warning;
    private static TruckRideLead lead;
    private static Camera current;
    private static Item owner;
    private static Character rider;
    private static int seat;
    private static double sampledAt;
    private static float lastZoom;
    private static Vector2 lastPosition;
#if SNOW_RD
    private static Vector2 baseMetres;
#endif

    internal static void Install(Harmony harmony)
    {
        warning = false;
        MethodInfo method = AccessTools.DeclaredMethod(typeof(Camera), nameof(Camera.MoveCamera),
            [typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(bool?)]);
        if (method == null || method.IsStatic || method.ReturnType != typeof(void))
        {
            ModLog.Warning("VOSTOK: civilian truck road camera unavailable (unknown MoveCamera signature).");
            return;
        }
        var patch = ModuleHost.Bind(typeof(TruckRoadCamera), nameof(Bind));
        patch.priority = Priority.Last;
        try { harmony.Patch(method, transpiler: patch); }
        catch (Exception ex)
        {
            harmony.Unpatch(method, patch.method);
            Warn("could not bind MoveCamera: " + ex.Message);
        }
    }

    private static void Warn(string reason)
    {
        if (warning) return;
        warning = true;
        ModLog.Warning("VOSTOK: civilian truck road camera unavailable: " + reason);
    }

    // Require both the free-camera branch and the exact native follow expression.
    // Unknown or ambiguous method bodies keep every instruction unmodified.
    internal static IEnumerable<CodeInstruction> Bind(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var get = AccessTools.PropertyGetter(typeof(Camera), nameof(Camera.TargetPos));
        var zero = AccessTools.PropertyGetter(typeof(Vector2), nameof(Vector2.Zero));
        Type[] vv = [typeof(Vector2), typeof(Vector2)];
        var eq = AccessTools.DeclaredMethod(typeof(Vector2), "op_Equality", vv);
        var add = AccessTools.DeclaredMethod(typeof(Vector2), "op_Addition", vv);
        var sub = AccessTools.DeclaredMethod(typeof(Vector2), "op_Subtraction", vv);
        var position = AccessTools.DeclaredField(typeof(Camera), "position");
        int probe = -1, use = -1, count = 0;
        for (int i = 1; i < code.Count; i++)
        {
            if (get == null || !code[i].Calls(get)) continue;
            count++;
            if (code[i-1].opcode != OpCodes.Ldarg_0) continue;
            if (i+2 < code.Count && zero != null && eq != null && code[i+1].Calls(zero) && code[i+2].Calls(eq)) probe = i;
            if (i+5 < code.Count && code[i+1].IsLdloc() && add != null && code[i+2].Calls(add) &&
                code[i+3].opcode == OpCodes.Ldarg_0 && position != null && code[i+4].LoadsField(position) &&
                sub != null && code[i+5].Calls(sub)) use = i;
        }
        if (count != 2 || probe < 0 || use <= probe)
        {
            Reset();
            Warn("unknown or ambiguous native follow expression");
            return code;
        }
        // Insert later site first. Labels/exception boundaries on the original
        // instructions stay put; no branch enters a half-built argument list.
        code.InsertRange(use + 1, [new(OpCodes.Ldarg_0),
            new(OpCodes.Call, AccessTools.DeclaredMethod(typeof(TruckRoadCamera), nameof(Bias)))]);
        code.InsertRange(probe + 1, [new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_1), new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_S, (byte)4),
            new(OpCodes.Call, AccessTools.DeclaredMethod(typeof(TruckRoadCamera), nameof(Observe)))]);
        return code;
    }

    internal static void Reset()
    {
        current = null; owner = null; rider = null; seat = -1;
        sampledAt = double.NaN; lastZoom = 0; lastPosition = default;
        lead.Reset();
#if SNOW_RD
        baseMetres = default;
#endif
    }

    // First load: observe actual follow/free mode, leave its zero sentinel alone.
    private static Vector2 Observe(Vector2 original, Camera camera, float dt, bool allowMove, bool allowInput)
    {
        if (camera == null || !ReferenceEquals(camera, GameMain.GameScreen?.Cam)) return original;
        if (Screen.Selected != GameMain.GameScreen || !allowMove || !allowInput || camera.Freeze ||
            original == Vector2.Zero || camera.MovementLockTimer > 0 ||
            GameMain.Instance is not { Paused: false } || GameMain.GameSession?.GameMode?.Paused == true ||
            Cinematics.CinematicClient.BlocksInput || Character.Controlled is not { Removed: false, IsDead: false, AllowInput: true } character ||
            !VostokVehicleRiderComponent.TryGetSeat(character, out Item item, out int station) ||
            item?.Prefab.Identifier != "bovc4310" || item is not { Removed: false, Condition: > 0, body.Enabled: true } ||
            (LightManager.ViewTarget != character && LightManager.ViewTarget != item) ||
            !(float.IsFinite(dt) && dt > 0 && camera.Zoom > 0))
        {
            if (current != null) Reset();
            return original;
        }

        double time = Timing.TotalTime;
        Vector2 position = ConvertUnits.ToSimUnits(camera.Position);
        Vector2 velocity = item.body.LinearVelocity + (item.Submarine?.Velocity ?? default);
        bool changed = current != camera || owner != item || rider != character || seat != station;
        // A replay/cinematic seek or hard lens/position cut must not inherit
        // the old road lead even if it happens in the very same simulation tick.
        float zoom = camera.Zoom, jump = 6f + velocity.Length() * MathF.Min(.25f, dt);
        bool cut = dt > .25f || time < sampledAt || time - sampledAt > Math.Max(.05, 2 * dt) ||
            lastZoom > 0 && (zoom > 1.8f * lastZoom || lastZoom > 1.8f * zoom) ||
            Vector2.DistanceSquared(lastPosition, position) > jump * jump;
        if (changed || cut) Reset();
        current = camera; rider = character; owner = item; seat = station;
        lastZoom = zoom; lastPosition = position;
        if (time != sampledAt)
        {
            Vector2 view = ConvertUnits.ToSimUnits(camera.Resolution.ToVector2() / zoom);
            lead.Advance(item.ID, station, ConvertUnits.ToSimUnits(original), velocity,
                TruckRideLead.ViewBounds(view.X, view.Y, camera.Rotation), dt);
            sampledAt = time;
        }
        return original;
    }

    // Second load: additive exactly once, with NO mutable loan to other code.
    private static Vector2 Bias(Vector2 original, Camera camera)
    {
        if (current != camera) return original;
#if SNOW_RD
        baseMetres = ConvertUnits.ToSimUnits(original);
#endif
        return original + ConvertUnits.ToDisplayUnits(lead.Offset);
    }

#if SNOW_RD
    internal static void Inspect(IDebugVisualLayer sink, Item item)
    {
        if (owner != item || current == null || current != Screen.Selected?.Cam || rider != Character.Controlled ||
            current.TargetPos == Vector2.Zero || Cinematics.CinematicClient.BlocksInput || GameMain.Instance is not { Paused: false } ||
            GameMain.GameSession?.GameMode?.Paused == true ||
            !VostokVehicleRiderComponent.TryGetSeat(rider, out var stillSeated, out var station) ||
            stillSeated != item || station != seat) return;
        Vector2 a = baseMetres, h = lead.Bounds;
        long key = ((long)item.ID << 8) | (byte)seat;
        Mark(InspectMark.CameraLead, a, a + lead.Offset, lead.Offset.Length());
        Vector2 p = a - h, q = a + h, b = new(q.X, p.Y), d = new(p.X, q.Y);
        Mark(InspectMark.CameraBounds, p, b, 0); Mark(InspectMark.CameraBounds, b, q, 0);
        Mark(InspectMark.CameraBounds, q, d, 0); Mark(InspectMark.CameraBounds, d, p, 0);
        void Mark(InspectMark mark, Vector2 start, Vector2 end, float value)
        {
            var line = new InspectLine(mark, key, start.X, start.Y, end.X, end.Y, value);
            sink.Line(in line);
        }
    }
#endif
}
