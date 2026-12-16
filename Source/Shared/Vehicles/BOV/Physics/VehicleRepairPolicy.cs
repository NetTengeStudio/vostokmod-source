using Barotrauma;

namespace Vostok.Vehicles.Physics;

internal static class VehicleRepairPolicy
{
    private static readonly Identifier TrackKitTag = "bovtrackkit".ToIdentifier();
    private static readonly Identifier EngineKitTag = "bovenginekit".ToIdentifier();
    private static readonly Identifier WeaponKitTag = "bovweaponkit".ToIdentifier();
    private static readonly Identifier ArmorKitTag = "bovarmorkit".ToIdentifier();

    internal static uint ModulesFor(Item parts)
    {
        if (parts == null) return 0;
        if (parts.HasTag(TrackKitTag)) return Bit(VehicleModuleId.LeftTrack) | Bit(VehicleModuleId.RightTrack) | Bit(VehicleModuleId.RoadWheels) | Bit(VehicleModuleId.LandingGear);
        if (parts.HasTag(EngineKitTag)) return Bit(VehicleModuleId.Engine) | Bit(VehicleModuleId.SecondEngine) | Bit(VehicleModuleId.Hydraulics) | Bit(VehicleModuleId.Transmission) | Bit(VehicleModuleId.FuelTank) | Bit(VehicleModuleId.Electrical) | Bit(VehicleModuleId.PowerUnit);
        if (parts.HasTag(WeaponKitTag)) return Bit(VehicleModuleId.GunBarrel) | Bit(VehicleModuleId.GunMantlet) | Bit(VehicleModuleId.Turret) | Bit(VehicleModuleId.Optics) | Bit(VehicleModuleId.AmmunitionRack) | Bit(VehicleModuleId.Radar) | Bit(VehicleModuleId.LauncherDrive) | Bit(VehicleModuleId.WarningReceiver);
        if (parts.HasTag(ArmorKitTag)) return Bit(VehicleModuleId.HullFront) | Bit(VehicleModuleId.HullSide) | Bit(VehicleModuleId.HullRear) | Bit(VehicleModuleId.Hatch) | Bit(VehicleModuleId.UpperRotor) | Bit(VehicleModuleId.LowerRotor);
        return uint.MaxValue & ~(Bit(VehicleModuleId.Driver) | Bit(VehicleModuleId.Gunner) | Bit(VehicleModuleId.Commander));
    }
    internal static bool RepairsHull(Item parts) => (ModulesFor(parts) & Bit(VehicleModuleId.HullSide)) != 0;
    private static uint Bit(VehicleModuleId module) => 1u << (int)module;
}
