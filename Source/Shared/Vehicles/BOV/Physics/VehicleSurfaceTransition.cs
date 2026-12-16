using System;

namespace Vostok.Vehicles.Physics;

internal static class VehicleSurfaceTransition
{
    internal static float Advance(float previous, float target, float travelMetres,
        float contactLengthMetres, bool continuousContact)
    {
        if (!continuousContact || !float.IsFinite(previous) || travelMetres <= 0.000001f)
            return target;
        if (!float.IsFinite(travelMetres) || !float.IsFinite(contactLengthMetres) || contactLengthMetres <= 0f)
            return target;
        float remaining = MathF.Exp(-travelMetres / contactLengthMetres);
        return target + (previous - target) * remaining;
    }
}
