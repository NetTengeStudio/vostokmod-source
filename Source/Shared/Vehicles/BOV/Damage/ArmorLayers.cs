using System;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal static class ArmorLayers
{
    internal const float SpacedReachDisplay = 320f, JetDisruption = .7f;
    private const float StructureMm = .6f, ItemMm = .15f, PenetrationBonus = .5f, MaximumForeignMm = 1500f;

    internal static float ForeignPenetration(float structureDamage, float itemDamage, float armorPenetration)
    {
        float mm = MathF.Max(0, structureDamage) * StructureMm + MathF.Max(0, itemDamage) * ItemMm;
        return Math.Clamp(mm * (1 + Math.Clamp(armorPenetration, 0, 1) * PenetrationBonus), 0, MaximumForeignMm);
    }

    internal static bool IsExterior(VehicleModuleId module) => module is VehicleModuleId.GunBarrel or
        VehicleModuleId.LeftTrack or VehicleModuleId.RightTrack or VehicleModuleId.RoadWheels or VehicleModuleId.Optics;

    internal static bool IsStructural(VehicleModuleId module) => !IsExterior(module) && !BehindArmor.IsInterior(module);

    internal static bool TryBacking(ReadOnlySpan<VehicleHitZone> zones, Vector2 entry, Vector2 direction, out VehicleHitZone backing, out Vector2 point)
    {
        backing = default; point = entry;
        if (direction.LengthSquared() < 1e-8f) return false;
        direction = Vector2.Normalize(direction);
        float nearest = SpacedReachDisplay;
        byte priority = 0;
        bool found = false;
        for (int i = 0; i < zones.Length; i++)
        {
            ref readonly VehicleHitZone zone = ref zones[i];
            if (!IsStructural(zone.Module) || !BehindArmor.RayIntersects(entry, direction, zone.Bounds, out float distance) ||
                distance > nearest + .001f || distance >= nearest - .001f && zone.Priority <= priority) continue;
            nearest = distance; priority = zone.Priority; backing = zone; found = true;
        }
        if (found) point = entry + direction * nearest;
        return found;
    }
}
