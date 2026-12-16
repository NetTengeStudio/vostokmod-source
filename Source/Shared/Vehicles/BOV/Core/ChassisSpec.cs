using System;
using Barotrauma;

namespace Vostok.Vehicles.Core;

internal readonly struct ChassisSpec
{
    internal readonly float ContactHeight;
    internal readonly float SweepSpeedThreshold;
    internal readonly float SweepSkin;
    internal readonly float SurfaceTransitionLength;

    private ChassisSpec(float contactHeight, float sweepSpeedThreshold, float sweepSkin, float surfaceTransitionLength)
    {
        ContactHeight = contactHeight;
        SweepSpeedThreshold = sweepSpeedThreshold;
        SweepSkin = sweepSkin;
        SurfaceTransitionLength = surfaceTransitionLength;
    }

    internal static ChassisSpec Tank => new(-.164f, 4f, 0.06f, 0.72f);

    internal static ChassisSpec FromXml(ContentXElement element)
    {
        ChassisSpec baseline = Tank;
        return new ChassisSpec(
            Read(element, "contactheight", baseline.ContactHeight, -2f, 2f),
            Read(element, "sweepspeedthreshold", baseline.SweepSpeedThreshold, 1f, 30f),
            Read(element, "sweepskin", baseline.SweepSkin, 0.005f, 0.5f),
            Read(element, "surfacetransitionlength", baseline.SurfaceTransitionLength, 0.05f, 4f));
    }

    private static float Read(ContentXElement element, string name, float fallback, float minimum, float maximum)
    {
        float value = element.GetAttributeFloat(name, fallback);
        return float.IsFinite(value) && value >= minimum && value <= maximum ? value : fallback;
    }
}
