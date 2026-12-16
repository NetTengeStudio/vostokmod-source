using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

[InlineArray(6)]
internal struct GearContactForces
{
    private Vector2 first;
}

internal static class GearContactEnergy
{
    internal static float Overload(float compression, float travel, float stopStiffness)
    {
        if (!(compression > travel) || !(travel > 0f) || !float.IsFinite(compression)) return 0f;
        float overtravel = (compression - travel) / travel;
        return 2f * overtravel + (1f + stopStiffness) * overtravel * overtravel;
    }

    internal static float Observe(ref float peak, float overload)
    {
        if (!(overload > 0f)) return 0f;
        float increment = MathF.Max(0f, overload - peak);
        peak = MathF.Max(peak, overload);
        return increment;
    }
}
