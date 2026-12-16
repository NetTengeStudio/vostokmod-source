using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCrewProtection
{
    internal static void Install(Harmony harmony) => harmony.Patch(
        AccessTools.Method(typeof(Explosion), "DamageCharacters"),
        prefix: new HarmonyMethod(typeof(VehicleCrewProtection), nameof(BeforeBlast)),
        finalizer: new HarmonyMethod(typeof(VehicleCrewProtection), nameof(AfterBlast)));

    private static void BeforeBlast(Explosion __instance, Vector2 worldPosition, Entity damageSource,
        float range, out ExclusionLease<Character> __state)
    {
        __state = null;
        if (GameMain.NetworkMember?.IsClient == true || range <= 0) return;
        for (int i = 0; i < Plugin.VehicleSlotCount; i++)
        {
            Item vehicle = Plugin.VehicleAt(i);
            if (vehicle is not { Removed: false, Condition: > 0 } || damageSource == vehicle ||
                vehicle.GetComponent<VostokVehicleComponent>() is not { TurretDetached: false } tracked) continue;
            if (VehicleBlastField.InternalBurst(vehicle, worldPosition)) continue;
            for (int seat = 0; seat < tracked.Spec.Geometry.SeatCount; seat++)
            {
                Character crew = VostokVehicleRiderComponent.Occupant(vehicle, seat);
                if (crew == null || VostokVehicleRiderComponent.Exposed(crew)) continue;
                __state ??= new ExclusionLease<Character>(__instance.IgnoredCharacters);
                if (!__state.Add(crew)) continue;
                float distance = Vector2.Distance(crew.WorldPosition, worldPosition);
                if (distance < range)
                    tracked.Tactical.Concuss(seat, Math.Clamp(1 - distance / range, 0, 1) * .6f);
            }
        }
    }
    private static Exception AfterBlast(Explosion __instance, ExclusionLease<Character> __state, Exception __exception)
    {
        __state?.Dispose();
        return __exception;
    }
}
