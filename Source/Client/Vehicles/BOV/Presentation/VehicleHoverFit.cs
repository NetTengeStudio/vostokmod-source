using System;
using Barotrauma;
using Vostok.Vehicles.Damage;
using Vostok.Vehicles.Physics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleHoverFit
{
    private const float Margin = 18f;

    internal static void Install(Harmony harmony)
    {
        var method = AccessTools.Method(typeof(Item), nameof(Item.IsMouseOn), new[] { typeof(Vector2) });
        if (method == null) return;
        harmony.Patch(method, postfix: new HarmonyMethod(typeof(VehicleHoverFit), nameof(IsMouseOnPostfix)));
    }

    private static void IsMouseOnPostfix(Item __instance, Vector2 position, ref bool __result)
    {
        if (!__result || __instance?.body == null || !__instance.HasTag(Plugin.VehicleTagId) ||
            __instance.GetComponent<VostokVehicleComponent>() is not { } tracked) return;
        Vector2 point = DamageSpace.Point(__instance, position);
        ReadOnlySpan<VehicleHitZone> zones = tracked.ActiveDamageZones;
        for (int i = 0; i < zones.Length; i++)
        {
            Rectangle box = zones[i].Bounds;
            if (point.X >= box.Left - Margin && point.X <= box.Right + Margin && point.Y >= box.Top - Margin && point.Y <= box.Bottom + Margin) return;
        }
        __result = false;
    }
}
