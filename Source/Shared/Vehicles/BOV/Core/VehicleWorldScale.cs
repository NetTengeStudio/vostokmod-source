using System;

namespace Vostok.Vehicles.Core;

internal static class VehicleWorldScale
{
    internal const float Default = .12f, Minimum = .02f, Maximum = 1f;
    private static float range = Default;

    internal static float Range => range;
    internal static float Speed => MathF.Sqrt(range);

    internal static void Configure(float value) => range = float.IsFinite(value) ? Math.Clamp(value, Minimum, Maximum) : Default;

    internal static float FlightSpeed(float realSpeed) => realSpeed * MathF.Sqrt(range);
    internal static float FlightDragPerMetre(float realDragPerMetre) => realDragPerMetre / range;
    internal static float FlightDistance(float realDistance) => realDistance * range;
    internal static float FlightAngle(float realAngle) => realAngle / range;
    internal static float RealEnergy(float flightEnergy) => flightEnergy / range;
}
