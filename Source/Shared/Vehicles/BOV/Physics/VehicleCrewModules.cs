using System;
using Barotrauma;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCrewModules
{
    internal static bool IsCrew(VehicleModuleId module) => VehicleModuleState.IsCrew(module);

    internal static VehicleModuleId For(VehicleSeatRole role) => role switch
    {
        VehicleSeatRole.Driver => VehicleModuleId.Driver,
        VehicleSeatRole.Gunner => VehicleModuleId.Gunner,
        VehicleSeatRole.Commander => VehicleModuleId.Commander,
        VehicleSeatRole.Loader => VehicleModuleId.Loader,
        _ => VehicleModuleId.Troops
    };

    internal static void Refresh(Item vehicle, VehicleModuleState modules)
    {
        if (vehicle == null || modules == null) return;
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        Span<float> sum = stackalloc float[VehicleModuleState.ModuleCount];
        Span<int> count = stackalloc int[VehicleModuleState.ModuleCount];
        sum.Clear(); count.Clear();
        for (int seat = 0; seat < geometry.SeatCount; seat++)
        {
            Character occupant = VostokVehicleRiderComponent.Occupant(vehicle, seat);
            if (occupant == null || occupant.Removed) continue;
            int module = (int)For(geometry.Seats[seat].Role);
            sum[module] += occupant.IsDead || occupant.MaxVitality <= 0 ? 0 : Math.Clamp(occupant.Vitality / occupant.MaxVitality, 0, 1);
            count[module]++;
        }
        for (int module = 0; module < count.Length; module++)
            if (count[module] > 0) modules.ReplaceCrew((VehicleModuleId)module, sum[module] / count[module]);
    }

    internal static bool TurretMounted(VehicleGeometry geometry, VehicleModuleId module)
    {
        if (!IsCrew(module)) return VehicleZoneMap.TurretMounted(module);
        for (int seat = 0; seat < geometry.SeatCount; seat++)
            if (For(geometry.Seats[seat].Role) == module) return geometry.Seats[seat].Turret;
        return false;
    }

    internal static bool Present(VehicleGeometry geometry, VehicleModuleId module)
    {
        if (geometry.IsRotorcraft ? VehicleModuleState.IsGroundOnly(module) : VehicleModuleState.IsRotorcraftOnly(module)) return false;
        if (VehicleModuleState.IsEquipment(module)) return geometry.Equips(module);
        if (geometry.WeaponKind == VehicleWeaponKind.None)
        {
            if (module is VehicleModuleId.Turret or VehicleModuleId.GunMantlet or VehicleModuleId.GunBarrel) return false;
            if (module == VehicleModuleId.AmmunitionRack && geometry.Launcher == null && !geometry.Tactical.CommanderGun &&
                geometry.Automatic[(int)VehicleAutomaticStation.Coaxial] == null) return false;
            if (module == VehicleModuleId.Optics && geometry.Sensors.Sight == null) return false;
        }
        if (module == VehicleModuleId.GunMantlet && !geometry.Mantlet && geometry.Automatic[(int)VehicleAutomaticStation.Coaxial] == null) return false;
        if (!IsCrew(module)) return true;
        for (int seat = 0; seat < geometry.SeatCount; seat++)
            if (For(geometry.Seats[seat].Role) == module) return true;
        return false;
    }

    internal static int Seats(VehicleGeometry geometry, VehicleModuleId module, Span<int> seats)
    {
        int found = 0;
        for (int seat = 0; seat < geometry.SeatCount && found < seats.Length; seat++)
            if (For(geometry.Seats[seat].Role) == module) seats[found++] = seat;
        return found;
    }
}
