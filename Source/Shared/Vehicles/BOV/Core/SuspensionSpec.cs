using System;
using Barotrauma;

namespace Vostok.Vehicles.Core;

internal readonly struct SuspensionSpec
{
    internal readonly float ProbeTravel;
    internal readonly float RestLength;
    internal readonly float FrequencyHz;
    internal readonly float CompressionDampingRatio;
    internal readonly float ReboundDampingRatio;
    internal readonly float BumpStopLength;
    internal readonly float BumpStopMultiplier;
    internal readonly float MaxLoadFactor;
    internal readonly float Grip;

    private SuspensionSpec(float probeTravel, float restLength, float frequencyHz,
        float compressionDampingRatio, float reboundDampingRatio, float bumpStopLength,
        float bumpStopMultiplier, float maxLoadFactor, float grip)
    {
        ProbeTravel = probeTravel;
        RestLength = restLength;
        FrequencyHz = frequencyHz;
        CompressionDampingRatio = compressionDampingRatio;
        ReboundDampingRatio = reboundDampingRatio;
        BumpStopLength = bumpStopLength;
        BumpStopMultiplier = bumpStopMultiplier;
        MaxLoadFactor = maxLoadFactor;
        Grip = grip;
    }

    internal static SuspensionSpec Tank => new(0.75f, 0.5f, 1.17f, 0.61f, 0.77f, 0.18f, 0.5f, 2.75f, 0.9f);

    internal static SuspensionSpec FromXml(ContentXElement element)
    {
        SuspensionSpec baseline = Tank;
        float probeTravel = Read(element, "probetravel", baseline.ProbeTravel, 0.1f, 3f);
        float restLength = Read(element, "restlength", baseline.RestLength, 0.05f, 2f);
        if (restLength >= probeTravel) { restLength = probeTravel * 0.9f; }
        float bumpStopLength = Read(element, "bumpstoplength", baseline.BumpStopLength, 0f, restLength);

        return new SuspensionSpec(
            probeTravel,
            restLength,
            Read(element, "suspensionfrequency", baseline.FrequencyHz, 0.25f, 8f),
            Read(element, "compressiondampingratio", baseline.CompressionDampingRatio, 0f, 3f),
            Read(element, "rebounddampingratio", baseline.ReboundDampingRatio, 0f, 3f),
            bumpStopLength,
            Read(element, "bumpstopmultiplier", baseline.BumpStopMultiplier, 0f, 20f),
            Read(element, "maxloadfactor", baseline.MaxLoadFactor, 1f, 12f),
            Read(element, "grip", baseline.Grip, 0.05f, 1.5f));
    }

    internal SuspensionTuning Resolve(float bodyMass, float gravityAcceleration, int roadWheels)
    {
        if (roadWheels is < TrackedLayout.MinWheeledAxles or > TrackedLayout.MaxRoadWheels)
            throw new ArgumentOutOfRangeException(nameof(roadWheels));
        float mass = MathF.Max(bodyMass, 1f);
        float wheelMass = mass / roadWheels;
        float omega = 2f * MathF.PI * FrequencyHz;
        float springRate = wheelMass * omega * omega;
        float criticalDamping = 2f * wheelMass * omega;
        float gravity = MathF.Max(MathF.Abs(gravityAcceleration), 0.1f);
        float staticWheelLoad = wheelMass * gravity;
        return new SuspensionTuning(
            springRate,
            criticalDamping * CompressionDampingRatio,
            criticalDamping * ReboundDampingRatio,
            springRate * BumpStopMultiplier,
            staticWheelLoad,
            mass * gravity * MaxLoadFactor);
    }

    private static float Read(ContentXElement element, string name, float fallback, float minimum, float maximum)
    {
        float value = element.GetAttributeFloat(name, fallback);
        return float.IsFinite(value) && value >= minimum && value <= maximum ? value : fallback;
    }
}

internal readonly struct SuspensionTuning
{
    internal readonly float SpringRate;
    internal readonly float CompressionDamperRate;
    internal readonly float ReboundDamperRate;
    internal readonly float BumpStopRate;
    internal readonly float StaticWheelLoad;
    internal readonly float MaxTotalLoad;

    internal SuspensionTuning(float springRate, float compressionDamperRate, float reboundDamperRate,
        float bumpStopRate, float staticWheelLoad, float maxTotalLoad)
    {
        SpringRate = springRate;
        CompressionDamperRate = compressionDamperRate;
        ReboundDamperRate = reboundDamperRate;
        BumpStopRate = bumpStopRate;
        StaticWheelLoad = staticWheelLoad;
        MaxTotalLoad = maxTotalLoad;
    }
}
