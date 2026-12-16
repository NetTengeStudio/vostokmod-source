namespace Vostok.Vehicles.Core;

internal static class TrackedLayout
{
    internal const int MinRoadWheels = 4, MaxRoadWheels = 8;
    internal const int MinWheeledAxles = 2;
    internal const int SweepRayCount = 5;
}

internal static class VehicleWeaponLimits
{
    internal const int MaximumReady = 100, MaximumStowed = 255;
    internal const float MaximumReloadSeconds = 60;
}
