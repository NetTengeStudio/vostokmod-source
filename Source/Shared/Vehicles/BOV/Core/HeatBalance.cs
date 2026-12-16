using System;

namespace Vostok.Vehicles.Core;

internal static class HeatBalance
{
    internal static float Advance(float temperatureC, float ambientC, float heatWatts,
        float capacityJoulesPerKelvin, float coolingWattsPerKelvin, float deltaTime)
    {
        if (!float.IsFinite(deltaTime) || deltaTime <= 0) return temperatureC;
        if (!float.IsFinite(temperatureC) || !float.IsFinite(ambientC) || !float.IsFinite(heatWatts) ||
            !float.IsFinite(capacityJoulesPerKelvin) || capacityJoulesPerKelvin <= 0 ||
            !float.IsFinite(coolingWattsPerKelvin) || coolingWattsPerKelvin <= 0) return ambientC;
        float equilibrium = ambientC + MathF.Max(0, heatWatts) / coolingWattsPerKelvin;
        float retained = MathF.Exp(-coolingWattsPerKelvin * deltaTime / capacityJoulesPerKelvin);
        return Math.Clamp(equilibrium + (temperatureC - equilibrium) * retained, -100f, 1000f);
    }
}
