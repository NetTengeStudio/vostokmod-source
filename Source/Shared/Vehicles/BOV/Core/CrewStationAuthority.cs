namespace Vostok.Vehicles.Core;

internal static class CrewStationAuthority
{
    internal static int WeaponStation(VehicleMobilityKind mobility, int driver, int gunner, bool driverAvailable, bool gunnerAvailable)
    {
        if (gunner >= 0 && gunnerAvailable) return gunner;
        return mobility == VehicleMobilityKind.Rotorcraft && driver >= 0 && driverAvailable ? driver : -1;
    }
}
