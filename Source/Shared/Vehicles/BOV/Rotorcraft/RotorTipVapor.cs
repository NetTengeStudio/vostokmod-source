using System;

namespace Vostok.Vehicles.Rotorcraft;

internal static class RotorTipVapor
{
    internal const float CoreChordShare = .1f, PoissonExponent = .2857f, CondensationBandK = 2f, MinimumPressureRatio = .5f;

    internal static float Circulation(float thrust, int blades, float density, float omega, float radius)
    {
        if (!(thrust > 0f) || blades <= 0 || !(density > 0f) || !(omega > 0f) || !(radius > 0f)) return 0f;
        return 2f * (thrust / blades) / (density * omega * radius * radius);
    }

    internal static float CorePressureDrop(float circulation, float chord, float density)
    {
        if (!(circulation > 0f) || !(chord > 0f) || !(density > 0f)) return 0f;
        float swirl = circulation / (MathF.Tau * CoreChordShare * chord);
        return density * swirl * swirl;
    }

    internal static float CoreCooling(float pressureDrop, float pressurePa, float temperatureK)
    {
        if (!(pressureDrop > 0f) || !(pressurePa > 0f) || !(temperatureK > 0f)) return 0f;
        float ratio = MathF.Max(MinimumPressureRatio, 1f - pressureDrop / pressurePa);
        return temperatureK * (1f - MathF.Pow(ratio, PoissonExponent));
    }

    internal static float Intensity(float coolingK, float temperatureC, float dewPointC)
    {
        if (!float.IsFinite(coolingK) || !float.IsFinite(temperatureC) || !float.IsFinite(dewPointC)) return 0f;
        float spread = MathF.Max(0f, temperatureC - dewPointC);
        return Math.Clamp((coolingK - spread) / CondensationBandK, 0f, 1f);
    }

    internal static float Intensity(float thrust, int blades, float omega, float radius, float chord, float density, float pressurePa, float temperatureC, float dewPointC)
    {
        float circulation = Circulation(thrust, blades, density, omega, radius);
        float cooling = CoreCooling(CorePressureDrop(circulation, chord, density), pressurePa, temperatureC + 273.15f);
        return Intensity(cooling, temperatureC, dewPointC);
    }
}
