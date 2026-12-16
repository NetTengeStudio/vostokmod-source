using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal enum SensorBand : byte { Visible, ThermalInfrared, MidInfrared, Ultraviolet, Laser, Radar, Count }

internal enum RecognitionLevel : byte { None, Detected, Recognised, Identified }

internal readonly struct Weather
{
    internal readonly float VisibilityKm, Humidity, Rain;
    internal Weather(float visibilityKm, float humidity, float rain) { VisibilityKm = visibilityKm; Humidity = humidity; Rain = rain; }
    internal static Weather Clear => new(40f, .5f, 0f);
}

internal static class CombatPhysics
{
    internal const float Boltzmann = 1.380649e-23f, ReferenceTemperature = 290f, SpeedOfLight = 299792458f;
    internal const float JohnsonDetection = 1f, JohnsonRecognition = 4f, JohnsonIdentification = 6.4f;
    private static readonly float[] SmokeExtinction = { .08f, .05f, .06f, .11f, .07f, 0f };

    internal static float ClearExtinction(SensorBand band, in Weather weather)
    {
        float visible = 3.912f / MathF.Max(.05f, weather.VisibilityKm) * .001f;
        float water = Math.Clamp(weather.Humidity, 0f, 1f);
        float rain = MathF.Max(0f, weather.Rain);
        return band switch
        {
            SensorBand.Visible => visible,
            SensorBand.Laser => visible * .75f,
            SensorBand.ThermalInfrared => visible * .3f + (.05f + .25f * water) * .001f + rain * .0004f,
            SensorBand.MidInfrared => visible * .45f + (.08f + .15f * water) * .001f + rain * .0004f,
            SensorBand.Ultraviolet => visible * 1.6f + .4f * .001f,
            _ => rain * .00002f
        };
    }

    internal static float SmokeExtinctionPerMetre(SensorBand band) => SmokeExtinction[(int)band];

    internal static float Transmission(SensorBand band, float rangeMetres, float smokeChordMetres, in Weather weather)
    {
        if (!(rangeMetres > 0f)) return 1f;
        float depth = ClearExtinction(band, in weather) * rangeMetres + SmokeExtinctionPerMetre(band) * MathF.Max(0f, smokeChordMetres);
        return MathF.Exp(-depth);
    }

    internal static float CircleChord(Vector2 from, Vector2 to, Vector2 centre, float radius)
    {
        Vector2 d = to - from;
        float length = d.Length();
        if (!(length > 1e-5f) || !(radius > 0f)) return 0f;
        Vector2 u = d / length;
        float along = Vector2.Dot(centre - from, u);
        float offset2 = Vector2.DistanceSquared(from + u * along, centre);
        float r2 = radius * radius;
        if (offset2 >= r2) return 0f;
        float half = MathF.Sqrt(r2 - offset2);
        return MathF.Max(0f, MathF.Min(length, along + half) - MathF.Max(0f, along - half));
    }

    internal static float ResolvableCycles(float criticalSizeMetres, float rangeMetres, float fieldOfViewRadians, int pixels)
    {
        if (!(rangeMetres > 0f) || !(fieldOfViewRadians > 0f) || pixels <= 0) return 0f;
        float instantaneous = fieldOfViewRadians / pixels;
        return criticalSizeMetres / (rangeMetres * instantaneous * 2f);
    }

    internal static float JohnsonProbability(float cycles, float required)
    {
        if (!(cycles > 0f)) return 0f;
        float ratio = cycles / required;
        float exponent = 2.7f + .7f * ratio;
        float power = MathF.Pow(ratio, exponent);
        return power / (1f + power);
    }

    internal static RecognitionLevel Recognition(float cycles, float transmission, float threshold = .5f)
    {
        float effective = cycles * Math.Clamp(transmission, 0f, 1f);
        if (JohnsonProbability(effective, JohnsonIdentification) >= threshold) return RecognitionLevel.Identified;
        if (JohnsonProbability(effective, JohnsonRecognition) >= threshold) return RecognitionLevel.Recognised;
        if (JohnsonProbability(effective, JohnsonDetection) >= threshold) return RecognitionLevel.Detected;
        return RecognitionLevel.None;
    }

    internal static float ThermalContrast(float targetCelsius, float backgroundCelsius, float emissivity, float transmission) =>
        (targetCelsius - backgroundCelsius) * Math.Clamp(emissivity, 0f, 1f) * Math.Clamp(transmission, 0f, 1f);

    internal static float ThermalDetection(float contrastKelvin, float netdKelvin, float cycles, float required = JohnsonDetection)
    {
        float snr = MathF.Abs(contrastKelvin) / MathF.Max(1e-3f, netdKelvin);
        float sensitivity = snr / (snr + 4f);
        return JohnsonProbability(cycles * sensitivity, required);
    }

    internal static float RadarSignalToNoise(float peakPowerWatts, float gain, float wavelengthMetres, float crossSection, float rangeMetres,
        float bandwidthHz, float noiseFigure, float losses, int pulses)
    {
        if (!(rangeMetres > 0f)) return float.PositiveInfinity;
        float r2 = rangeMetres * rangeMetres;
        float numerator = peakPowerWatts * gain * gain * wavelengthMetres * wavelengthMetres * MathF.Max(0f, crossSection) * MathF.Max(1, pulses);
        float denominator = 1984.4017f * r2 * r2 * Boltzmann * ReferenceTemperature * bandwidthHz * noiseFigure * losses;
        return numerator / denominator;
    }

    internal static float SwerlingOneDetection(float snr, float falseAlarm) =>
        !(snr > 0f) ? 0f : MathF.Pow(Math.Clamp(falseAlarm, 1e-12f, .5f), 1f / (1f + snr));

    internal static float RadarRange(float peakPowerWatts, float gain, float wavelengthMetres, float crossSection, float bandwidthHz,
        float noiseFigure, float losses, int pulses, float requiredSnr)
    {
        float numerator = peakPowerWatts * gain * gain * wavelengthMetres * wavelengthMetres * crossSection * MathF.Max(1, pulses);
        float denominator = 1984.4017f * Boltzmann * ReferenceTemperature * bandwidthHz * noiseFigure * losses * requiredSnr;
        return MathF.Pow(numerator / denominator, .25f);
    }

    internal static float InterceptRange(float peakPowerWatts, float gain, float wavelengthMetres, float receiverSensitivityWatts, float receiverGain = 1f) =>
        MathF.Sqrt(peakPowerWatts * gain * receiverGain * wavelengthMetres * wavelengthMetres / (157.91367f * MathF.Max(1e-20f, receiverSensitivityWatts)));

    internal static float InterceptedPower(float peakPowerWatts, float gain, float wavelengthMetres, float rangeMetres, float receiverGain = 1f) =>
        rangeMetres > 0f ? peakPowerWatts * gain * receiverGain * wavelengthMetres * wavelengthMetres / (157.91367f * rangeMetres * rangeMetres) : float.PositiveInfinity;

    internal static float PointIrradiance(float radiantIntensity, float rangeMetres, float transmission) =>
        rangeMetres > 0f ? MathF.Max(0f, radiantIntensity) * Math.Clamp(transmission, 0f, 1f) / (rangeMetres * rangeMetres) : float.PositiveInfinity;

    internal static float LaserReturn(float pulseJoules, float reflectivity, float apertureMetres, float rangeMetres, float transmission, float spotOnTarget = 1f)
    {
        if (!(rangeMetres > 0f)) return float.PositiveInfinity;
        float aperture = MathF.PI * apertureMetres * apertureMetres * .25f;
        float twoWay = transmission * transmission;
        return pulseJoules * Math.Clamp(reflectivity, 0f, 1f) * Math.Clamp(spotOnTarget, 0f, 1f) * aperture * twoWay / (MathF.PI * rangeMetres * rangeMetres);
    }

    internal static float BeamSpot(float divergenceRadians, float rangeMetres, float exitDiameterMetres) => exitDiameterMetres + divergenceRadians * rangeMetres;

    internal static float SpotFill(float spotDiameter, float targetSize) => spotDiameter <= targetSize ? 1f : (targetSize * targetSize) / (spotDiameter * spotDiameter);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Bearing(Vector2 from, Vector2 to) => MathF.Atan2(to.Y - from.Y, to.X - from.X);

    internal static float TimeToGo(Vector2 relativePosition, Vector2 relativeVelocity)
    {
        float closing = -Vector2.Dot(relativePosition, relativeVelocity) / MathF.Max(1e-4f, relativePosition.Length());
        return closing > 1e-3f ? relativePosition.Length() / closing : float.PositiveInfinity;
    }

    internal static float LineOfSightRate(Vector2 relativePosition, Vector2 relativeVelocity)
    {
        float r2 = relativePosition.LengthSquared();
        return r2 > 1e-8f ? (relativePosition.X * relativeVelocity.Y - relativePosition.Y * relativeVelocity.X) / r2 : 0f;
    }

    internal static bool InSector(float bearing, float centre, float halfWidth) => MathF.Abs(MathHelper.WrapAngle(bearing - centre)) <= halfWidth;
}
