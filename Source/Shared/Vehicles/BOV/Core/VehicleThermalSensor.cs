using System;

namespace Vostok.Vehicles.Core;

internal static class VehicleThermalSensor
{
    internal static float Radiance(float temperatureC, float emissivity = .95f, float ambientC = 10f)
    {
        ambientC = Math.Clamp(float.IsFinite(ambientC) ? ambientC : 10f, -50f, 600f);
        emissivity = Math.Clamp(float.IsFinite(emissivity) ? emissivity : .95f, .05f, 1f);
        float temperature = Math.Clamp(float.IsFinite(temperatureC) ? temperatureC : ambientC, -50f, 600f) + 273.15f;
        float ambient = ambientC + 273.15f;
        float apparent = emissivity * Fourth(temperature) + (1f - emissivity) * Fourth(ambient);
        return Math.Clamp((apparent - Fourth(253.15f)) / (Fourth(473.15f) - Fourth(253.15f)), 0f, 1f);
    }

    private static float Fourth(float value) { float squared = value * value; return squared * squared; }
}
