using System;
using Barotrauma;
using Vostok.Vehicles.Physics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal static class ForeignHits
{
    internal static void Install(Harmony harmony)
    {
        var target = AccessTools.Method(typeof(Item), nameof(Item.AddDamage),
            new[] { typeof(Character), typeof(Vector2), typeof(Attack), typeof(Vector2), typeof(float), typeof(bool) }) ??
            throw new MissingMethodException(typeof(Item).FullName, nameof(Item.AddDamage));
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(ForeignHits), nameof(Intercept)));
    }

    private static bool Intercept(Item __instance, Character attacker, Vector2 worldPosition, Attack attack, Vector2 impulseDirection,
        float deltaTime, ref AttackResult __result)
    {
        if (__instance is not { Removed: false } vehicle || attack == null || !vehicle.HasTag(Plugin.VehicleTagId) ||
            vehicle.GetComponent<VostokVehicleComponent>() is not { } tracked || tracked.Modules is not { } modules || vehicle.body == null)
            return true;
        __result = new AttackResult();
        if (GameMain.NetworkMember?.IsClient == true) return false;
        float penetration = ArmorLayers.ForeignPenetration(attack.StructureDamage, attack.ItemDamage, attack.Penetration);
        if (penetration <= 0) return false;
        Vector2 direction = impulseDirection.LengthSquared() > 1e-6f ? Vector2.Normalize(impulseDirection) :
            vehicle.WorldPosition - (attacker?.WorldPosition ?? worldPosition);
        if (direction.LengthSquared() < 1e-6f) direction = -Vector2.UnitY;
        float weight = attack.Duration > 0 ? Math.Clamp(deltaTime / attack.Duration, 0, 1) : 1f;
        uint seed = (uint)vehicle.ID * 2654435761u ^ (uint)(Timing.TotalTime * 1000) ^ (uint)(attacker?.ID ?? 0) * 40503u;
        ArmorStrike.Foreign(vehicle, tracked, modules, penetration, weight, worldPosition, Vector2.Normalize(direction), seed, attacker);
        return false;
    }
}
