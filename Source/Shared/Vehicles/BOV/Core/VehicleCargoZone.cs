namespace Vostok.Vehicles.Core;

internal static class VehicleCargoZone
{
    internal const float TailOverlap = 40f;

    internal static bool Contains(float localX, float rearExtent, float reach) =>
        reach > 0f && localX >= rearExtent - TailOverlap && localX <= rearExtent + reach;

    internal static bool Opens(float localX, float rearExtent, float reach, bool onGround, bool otherServiceInHand, bool stationary) =>
        onGround && !otherServiceInHand && stationary && Contains(localX, rearExtent, reach);
}
