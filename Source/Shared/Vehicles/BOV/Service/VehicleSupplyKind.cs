using System;
using Microsoft.Xna.Framework;
using Barotrauma;
using Vostok.Vehicles.Physics;
using Vector2 = Microsoft.Xna.Framework.Vector2;

namespace Vostok.Vehicles.Service;

internal enum VehicleSupplyKind : byte
{
    MachineGunAmmunition,
    Smoke,
    Fuel,
    Extinguisher,
    ArmourPiercing,
    HighExplosive,
    ShapedCharge,
    ReactiveArmor,
    Flares,
    Chaff,
    Count
}

internal static class VehicleSupplyRules
{
    private const int MachineGunReserveCapacity = 450, SmokeCapacity = 6;
    private const float HatchServiceRange = 320f, HullServiceRange = 170f;

    internal static VehicleSupplyKind Parse(string text, bool legacySmoke) => text?.ToLowerInvariant() switch
    {
        "smoke" => VehicleSupplyKind.Smoke,
        "fuel" => VehicleSupplyKind.Fuel,
        "extinguisher" => VehicleSupplyKind.Extinguisher,
        "ap" => VehicleSupplyKind.ArmourPiercing,
        "he" => VehicleSupplyKind.HighExplosive,
        "heat" => VehicleSupplyKind.ShapedCharge,
        "flares" => VehicleSupplyKind.Flares,
        "chaff" => VehicleSupplyKind.Chaff,
        "era" => VehicleSupplyKind.ReactiveArmor,
        "mg" => VehicleSupplyKind.MachineGunAmmunition,
        _ => legacySmoke ? VehicleSupplyKind.Smoke : VehicleSupplyKind.MachineGunAmmunition
    };

    internal static bool AllowedWhileBurning(VehicleSupplyKind kind) => kind == VehicleSupplyKind.Extinguisher;

    internal static bool Busy(VehicleSupplyKind kind, VostokVehicleComponent tracked) =>
        kind == VehicleSupplyKind.MachineGunAmmunition && tracked.Tactical.MachineGunReload > 0;

    internal static int Missing(VehicleSupplyKind kind, Item vehicle, VostokVehicleComponent tracked) => kind switch
    {
        VehicleSupplyKind.MachineGunAmmunition => (tracked.Spec.Geometry.Tactical.CommanderGun ? MachineGunReserveCapacity - tracked.Tactical.MachineGunReserve : 0) +
            (tracked.Tactical.Automatic(Core.VehicleAutomaticStation.Main)?.ReserveRoom ?? 0) + (tracked.Tactical.Automatic(Core.VehicleAutomaticStation.Coaxial)?.ReserveRoom ?? 0),
        VehicleSupplyKind.Flares or VehicleSupplyKind.Chaff when tracked.Rotor is { Report.WeightOnWheels: true } countermeasures =>
            countermeasures.Countermeasures.Missing(countermeasures.Spec.Countermeasures, kind == VehicleSupplyKind.Flares ? Combat.DecoyKind.Flare : Combat.DecoyKind.Chaff),
        VehicleSupplyKind.Smoke => SmokeCapacity - tracked.Tactical.SmokeRounds,
        VehicleSupplyKind.Fuel => vehicle.GetComponent<VostokVehicleFuelComponent>() is { } fuel && float.IsFinite(fuel.Fuel)
            ? (int)MathF.Ceiling(MathF.Max(0, fuel.Capacity - fuel.Fuel)) : 0,
        VehicleSupplyKind.Extinguisher => tracked.Burning || tracked.EngineTemperatureC > 100 ? 1 : 0,
        VehicleSupplyKind.ArmourPiercing or VehicleSupplyKind.HighExplosive or VehicleSupplyKind.ShapedCharge when tracked.Rotor is { } rotor =>
            MissingStores(rotor, ShellType(kind)),
        VehicleSupplyKind.ArmourPiercing or VehicleSupplyKind.HighExplosive or VehicleSupplyKind.ShapedCharge =>
            MissingRounds(vehicle, vehicle.GetComponent<VostokVehicleWeaponComponent>(), ShellType(kind)),
        VehicleSupplyKind.ReactiveArmor => System.Numerics.BitOperations.PopCount((tracked.Modules.AddOnLost | tracked.Modules.AddOnDamaged) & Damage.AddOnSections.Mask(tracked.AddOns.Length)) +
            tracked.Tactical.ProtectionMissing,
        _ => 0
    };

    internal static void Apply(VehicleSupplyKind kind, Item vehicle, VostokVehicleComponent tracked, int units)
    {
        switch (kind)
        {
            case VehicleSupplyKind.MachineGunAmmunition:
                units -= tracked.Tactical.Automatic(Core.VehicleAutomaticStation.Coaxial)?.Resupply(units) ?? 0;
                units -= tracked.Tactical.Automatic(Core.VehicleAutomaticStation.Main)?.Resupply(units) ?? 0;
                if (tracked.Spec.Geometry.Tactical.CommanderGun)
                    tracked.Tactical.MachineGunReserve = Math.Min(MachineGunReserveCapacity, tracked.Tactical.MachineGunReserve + units);
                break;
            case VehicleSupplyKind.Flares or VehicleSupplyKind.Chaff when tracked.Rotor is { } countermeasures:
                countermeasures.Countermeasures.Resupply(countermeasures.Spec.Countermeasures, kind == VehicleSupplyKind.Flares ? Combat.DecoyKind.Flare : Combat.DecoyKind.Chaff, units);
                countermeasures.Revision++;
                break;
            case VehicleSupplyKind.Smoke: tracked.Tactical.SmokeRounds += units; break;
            case VehicleSupplyKind.Fuel:
                if (vehicle.GetComponent<VostokVehicleFuelComponent>() is { } fuel) fuel.Fuel = MathF.Min(fuel.Capacity, fuel.Fuel + units);
                break;
            case VehicleSupplyKind.Extinguisher:
                tracked.FireSuppressionSeconds = 30;
                tracked.EngineTemperatureC = MathF.Min(tracked.EngineTemperatureC, 60);
                break;
            case VehicleSupplyKind.ReactiveArmor: tracked.Tactical.ReloadProtection(units - tracked.Modules.RestoreAddOns(units)); break;
            case VehicleSupplyKind.ArmourPiercing or VehicleSupplyKind.HighExplosive or VehicleSupplyKind.ShapedCharge when tracked.Rotor is { } rotor:
                RestockStores(rotor, ShellType(kind), units);
                break;
            default:
                if (vehicle.GetComponent<VostokVehicleWeaponComponent>() is { } weapon)
                    for (int i = 0; i < units && SlotFor(vehicle, weapon, ShellType(kind)) is > 0 and var slot && weapon.AddRound(slot); i++) { }
                break;
        }
        tracked.Tactical.Revision++;
    }

    internal static bool AtHatch(VehicleSupplyKind kind, Item vehicle) => kind is VehicleSupplyKind.MachineGunAmmunition or
        VehicleSupplyKind.ArmourPiercing or VehicleSupplyKind.HighExplosive or VehicleSupplyKind.ShapedCharge &&
        vehicle?.GetComponent<VostokVehicleComponent>()?.Rotor == null;

    internal static Vector2 ServicePoint(VehicleSupplyKind kind, Item vehicle, Vector2 worker) =>
        AtHatch(kind, vehicle) ? VehiclePoseSockets.HatchWorld(vehicle, 2) : VehicleAccessGeometry.NearestHullPoint(vehicle, worker);

    internal static bool InRange(VehicleSupplyKind kind, Item vehicle, Vector2 worker)
    {
        if (!AtHatch(kind, vehicle)) return Vector2.DistanceSquared(worker, VehicleAccessGeometry.NearestHullPoint(vehicle, worker)) <= HullServiceRange * HullServiceRange;
        float along = MathF.Abs(VehicleAccessGeometry.Local(vehicle, worker).X - VehicleAccessGeometry.HatchLocal(vehicle, 2).X) * vehicle.Scale;
        return along <= HatchServiceRange;
    }

    private static VehicleAmmunitionType ShellType(VehicleSupplyKind kind) => kind switch
    {
        VehicleSupplyKind.ArmourPiercing => VehicleAmmunitionType.Apfsds,
        VehicleSupplyKind.HighExplosive => VehicleAmmunitionType.HighExplosive,
        _ => VehicleAmmunitionType.Heat
    };

    private static byte SlotFor(Item vehicle, VostokVehicleWeaponComponent weapon, VehicleAmmunitionType type)
    {
        if (weapon.TotalCount >= weapon.StowedLimit ||
            !VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return 0;
        for (byte mode = 1; mode <= definition.ShellSlots; mode++)
            if (VehicleProjectileCatalog.TryGetForPrefab(definition.Prefab(mode), out VehicleProjectileSpec spec) && spec.Type == type &&
                weapon.Count(mode) < weapon.CapacityFor(mode)) return mode;
        return 0;
    }

    private static int MissingStores(Rotorcraft.RotorcraftRuntime rotor, VehicleAmmunitionType type)
    {
        if (!rotor.Report.WeightOnWheels) return 0;
        int missing = 0;
        foreach (Rotorcraft.StoreType store in rotor.Spec.Stores.Types)
            if (VehicleProjectileCatalog.TryGetForPrefab(store.Ammunition, out VehicleProjectileSpec spec) && spec.Type == type)
                missing += Rotorcraft.AircraftStores.Missing(rotor.Spec.Stores, rotor.Stores, store.Ammunition);
        return missing;
    }

    private static void RestockStores(Rotorcraft.RotorcraftRuntime rotor, VehicleAmmunitionType type, int units)
    {
        foreach (Rotorcraft.StoreType store in rotor.Spec.Stores.Types)
            if (units > 0 && VehicleProjectileCatalog.TryGetForPrefab(store.Ammunition, out VehicleProjectileSpec spec) && spec.Type == type)
                units -= Rotorcraft.AircraftStores.Restock(rotor.Spec.Stores, rotor.Stores, store.Ammunition, units);
    }

    private static int MissingRounds(Item vehicle, VostokVehicleWeaponComponent weapon, VehicleAmmunitionType type)
    {
        if (weapon == null || !VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return 0;
        int missing = 0;
        for (byte mode = 1; mode <= definition.ShellSlots; mode++)
            if (VehicleProjectileCatalog.TryGetForPrefab(definition.Prefab(mode), out VehicleProjectileSpec spec) && spec.Type == type)
                missing += weapon.CapacityFor(mode) - weapon.Count(mode);
        return Math.Max(0, Math.Min(missing, weapon.StowedLimit - weapon.TotalCount));
    }

}
