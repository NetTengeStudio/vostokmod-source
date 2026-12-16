using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleMeteoState
{
    internal const float StandardTemperatureC = 15f, StandardPressureHectopascal = 1013.25f;
    private const float SpecificGasConstantDryAir = 287.05f;
    internal const float MuzzleVelocityPerDegree = .0007f;
    internal const float StandardHumidity = .6f, MagnusB = 17.62f, MagnusC = 243.12f;

    internal readonly float TemperatureC, PressureHectopascal, RelativeHumidity, VisibilityMetres, Precipitation;
    internal readonly Vector2 Wind;

    internal VehicleMeteoState(float temperatureC, float pressureHectopascal, Vector2 wind, float relativeHumidity = StandardHumidity, float visibilityMetres = 2000f, float precipitation = 0f)
    {
        TemperatureC = temperatureC; PressureHectopascal = pressureHectopascal; Wind = wind;
        RelativeHumidity = float.IsFinite(relativeHumidity) ? Math.Clamp(relativeHumidity, .01f, 1f) : StandardHumidity;
        VisibilityMetres = float.IsFinite(visibilityMetres) ? Math.Max(1f, visibilityMetres) : 2000f;
        Precipitation = float.IsFinite(precipitation) ? Math.Max(0f, precipitation) : 0f;
    }

    internal float DewPointC
    {
        get
        {
            float gamma = MathF.Log(RelativeHumidity) + MagnusB * TemperatureC / (MagnusC + TemperatureC);
            return MagnusC * gamma / (MagnusB - gamma);
        }
    }

    internal static VehicleMeteoState Standard => new(StandardTemperatureC, StandardPressureHectopascal, Vector2.Zero);

    internal float AirDensity => PressureHectopascal * 100f / (SpecificGasConstantDryAir * (TemperatureC + 273.15f));

    internal float MuzzleVelocityFactor => 1f + MuzzleVelocityPerDegree * (TemperatureC - StandardTemperatureC);

    internal Vector2 FlightWind => new(VehicleWorldScale.FlightSpeed(Wind.X), VehicleWorldScale.FlightSpeed(Wind.Y));

    internal VehicleAir Flight => new(AirDensity, FlightWind, VehicleAir.SoundSpeedReal(TemperatureC));
}

internal static class VehicleMeteo
{
    internal const float FreshSeconds = 300f, StaleSeconds = 900f;

    private static uint Hash(uint value)
    {
        value ^= value >> 16; value *= 0x7feb352du; value ^= value >> 15; value *= 0x846ca68bu; value ^= value >> 16;
        return value;
    }

    private static float Unit(uint seed, uint salt) => (Hash(seed * 2654435761u ^ salt * 0x9e3779b9u) & 0xffffff) / (float)0x1000000;

    private static float Noise(uint seed, uint channel, double seconds, double period)
    {
        double x = seconds / period;
        long cell = (long)Math.Floor(x);
        float t = (float)(x - cell);
        t = t * t * (3 - 2 * t);
        float a = Unit(seed, channel * 131u + (uint)cell) * 2 - 1, b = Unit(seed, channel * 131u + (uint)(cell + 1)) * 2 - 1;
        return a + (b - a) * t;
    }

    internal static uint SeedOf(string levelSeed)
    {
        uint hash = 2166136261u;
        if (levelSeed != null) foreach (char c in levelSeed) hash = (hash ^ c) * 16777619u;
        return Hash(hash);
    }

    internal static VehicleMeteoState At(uint seed, double seconds)
    {
        float baseTemperature = -8f + 30f * Unit(seed, 1);
        float temperature = baseTemperature + 3.5f * Noise(seed, 2, seconds, 1800) + 1.2f * Noise(seed, 3, seconds, 420);
        float pressure = 1000f + 28f * Unit(seed, 4) + 4f * Noise(seed, 5, seconds, 2400);
        float strength = 1.5f + 10f * Unit(seed, 6);
        float direction = Unit(seed, 7) < .5f ? -1f : 1f;
        float steady = direction * strength * (.75f + .25f * Noise(seed, 8, seconds, 900));
        float gust = 1.6f * (.4f + .6f * Unit(seed, 9)) * Noise(seed, 10, seconds, 23) + .9f * Noise(seed, 11, seconds, 7);
        float vertical = .8f * Noise(seed, 12, seconds, 160) + .3f * Noise(seed, 13, seconds, 11);
        float humidity = .3f + .62f * Unit(seed, 14) + .08f * Noise(seed, 15, seconds, 1200);
        return new VehicleMeteoState(temperature, pressure, new Vector2(steady + gust, vertical), humidity);
    }

    internal static float Trust(float ageSeconds) =>
        ageSeconds <= FreshSeconds ? 1f : ageSeconds >= StaleSeconds ? 0f : 1f - (ageSeconds - FreshSeconds) / (StaleSeconds - FreshSeconds);
}
