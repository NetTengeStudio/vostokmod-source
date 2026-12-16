using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class TrackSuspensionPresentation
{
    internal static int StaticCompressionQuantized(in SuspensionSpec suspension, float gravity)
    {
        if (suspension.RestLength <= 0f || suspension.FrequencyHz <= 0f || !float.IsFinite(gravity))
        {
            return 0;
        }

        float omega = 2f * MathF.PI * suspension.FrequencyHz;
        float staticCompression = MathF.Abs(gravity) / (omega * omega);
        return Math.Clamp((int)MathF.Round(staticCompression * (255f / suspension.RestLength)), 0, 255);
    }

    internal static float WheelOffsetDisplay(int quantizedCompression, in SuspensionSpec suspension,
        in ChassisSpec chassis, float pixelsPerMeter, float itemScale, VehicleGeometry geometry = null)
    {
        if (suspension.RestLength <= 0f || !float.IsFinite(chassis.ContactHeight) ||
            !float.IsFinite(pixelsPerMeter) ||
            !float.IsFinite(itemScale) || itemScale <= 0f)
        {
            return 0f;
        }

        float compression = MathHelper.Clamp(quantizedCompression, 0, 255) * (suspension.RestLength / 255f);
        geometry ??= VehicleGeometry.Reference;
        float maximum = geometry.BeltRadius * .75f;
        float displayScale = pixelsPerMeter / itemScale;

        float groundY = (suspension.RestLength - compression - chassis.ContactHeight) * displayScale;
        float beltOuterY = geometry.LowerRun + geometry.LinkThickness * .5f;
        return MathHelper.Clamp(groundY - beltOuterY, -maximum, maximum);
    }
}
