using System;
using System.Globalization;
using System.Xml.Linq;

namespace Vostok.Vehicles.Core;

internal enum VehicleEngineKind : byte { Diesel, Turbine, Petrol }

internal readonly struct DrivetrainSpec
{
    internal readonly float MaxDriveForce;
    internal readonly float MaxBrakeForce;
    internal readonly float MaxSpeed;
    internal readonly float MaxReverseSpeed;
    internal readonly float SlipGain;
    internal readonly float RollingCoefficient;
    internal readonly float IdleRpm;
    internal readonly float PeakTorqueRpm;
    internal readonly float RedlineRpm;
    internal readonly float PeakTorque;
    internal readonly float EngineResponseRpmPerSecond;
    internal readonly float FinalDrive;
    internal readonly float SprocketRadius;
    internal readonly float Efficiency;
    internal float ReverseRatio => reverseGears[0];
    private readonly float[] gears;
    private readonly float[] reverseGears;
    internal int ForwardGears => gears.Length;
    internal int ReverseGears => reverseGears.Length;
    internal float Gear1 => gears[0];
    internal readonly VehicleEngineKind Engine;
    internal readonly float ShiftUpRpm;
    internal readonly float ShiftDownRpm;
    internal readonly float ShiftTime;
    internal readonly float ClutchEngageRate;
    internal readonly float ClutchReleaseRate;
    internal readonly float TrackEquivalentMass;
    internal readonly float EngineDrag;
    internal readonly float MaximumPowerWatts;
    internal readonly float RatedRpm;
    internal readonly float EngineInertia;

    private DrivetrainSpec(float maxDriveForce, float maxBrakeForce, float maxSpeed, float maxReverseSpeed, float slipGain,
        float rollingCoefficient, float idleRpm, float peakTorqueRpm, float redlineRpm, float peakTorque,
        float engineResponseRpmPerSecond, float finalDrive, float sprocketRadius, float efficiency,
        float reverseRatio, float[] gears, VehicleEngineKind engine, float shiftUpRpm,
        float shiftDownRpm, float shiftTime, float clutchEngageRate, float clutchReleaseRate,
        float trackEquivalentMass, float engineDrag, float maximumPowerWatts = 617820f, float ratedRpm = 2000f, float engineInertia = 3f, float[] reverseGears = null)
    {
        MaxDriveForce = maxDriveForce;
        MaxBrakeForce = maxBrakeForce;
        MaxSpeed = maxSpeed;
        MaxReverseSpeed = maxReverseSpeed;
        SlipGain = slipGain;
        RollingCoefficient = rollingCoefficient;
        IdleRpm = idleRpm;
        PeakTorqueRpm = peakTorqueRpm;
        RedlineRpm = redlineRpm;
        PeakTorque = peakTorque;
        EngineResponseRpmPerSecond = engineResponseRpmPerSecond;
        FinalDrive = finalDrive;
        SprocketRadius = sprocketRadius;
        Efficiency = efficiency;
        this.reverseGears = reverseGears ?? [reverseRatio];
        this.gears = gears;
        Engine = engine;
        ShiftUpRpm = shiftUpRpm;
        ShiftDownRpm = shiftDownRpm;
        ShiftTime = shiftTime;
        ClutchEngageRate = clutchEngageRate;
        ClutchReleaseRate = clutchReleaseRate;
        TrackEquivalentMass = trackEquivalentMass;
        EngineDrag = engineDrag; MaximumPowerWatts = maximumPowerWatts; RatedRpm = ratedRpm; EngineInertia = engineInertia;
    }

    internal static DrivetrainSpec Tank => new(

        200000f, 300000f, 16.666667f, 1.166667f, 10f, .045f,
        800f, 1400f, 2300f, 3332f, 1100f,
        3.52f, 0.28f, 0.85f, 14.3f,
        [8.713f, 4.4f, 3.485f, 2.787f, 2.027f, 1.467f, 1f], VehicleEngineKind.Diesel,
        1950f, 1350f, 0.55f, 3.8f, 14f,
        12000f, 200f);

    internal static DrivetrainSpec FromXml(XElement element, float wheelRadius = float.NaN)
    {
        DrivetrainSpec baseline = Tank;
        float idleRpm = Read(element, "idlerpm", baseline.IdleRpm, 100f, 3000f);
        float peakTorqueRpm = Read(element, "peaktorquerpm", baseline.PeakTorqueRpm, idleRpm, 6000f);
        float redlineRpm = Read(element, "redlinerpm", baseline.RedlineRpm, peakTorqueRpm + 1f, 10000f);
        float shiftDownRpm = Read(element, "shiftdownrpm", baseline.ShiftDownRpm, idleRpm, redlineRpm - 1f);
        float shiftUpRpm = Read(element, "shiftuprpm", baseline.ShiftUpRpm, shiftDownRpm + 1f, redlineRpm);
        float[] gears = ReadGears(element, "gear", MinimumForwardGears, MaximumForwardGears, baseline.gears);
        float reverse = Read(element, "reverseratio", baseline.ReverseRatio, .1f, 20f);
        float[] reverseGears = ReadGears(element, "reversegear", 1, MaximumReverseGears, [reverse]);
        VehicleEngineKind engine = (string)element.Attribute("engine") switch
        { "turbine" => VehicleEngineKind.Turbine, "petrol" => VehicleEngineKind.Petrol, _ => VehicleEngineKind.Diesel };
        float legacyEfficiency = Read(element, "drivetrainenfficiency", baseline.Efficiency, 0.1f, 1f);
        float efficiency = Read(element, "efficiency", legacyEfficiency, 0.1f, 1f);

        return new DrivetrainSpec(
            Read(element, "maxdriveforce", baseline.MaxDriveForce, 1000f, 1000000f),
            Read(element, "maxbrakeforce", baseline.MaxBrakeForce, 1000f, 1000000f),
            Read(element, "maxspeed", baseline.MaxSpeed, 1f, 30f),
            Read(element, "maxreversespeed", baseline.MaxReverseSpeed, 0.1f, 20f),
            Read(element, "slipgain", baseline.SlipGain, 0.1f, 100f),
            Read(element, "rollingcoefficient", baseline.RollingCoefficient, 0f, .3f),
            idleRpm,
            peakTorqueRpm,
            redlineRpm,
            Read(element, "peaktorque", baseline.PeakTorque, 100f, 50000f),
            Read(element, "engineresponserate", baseline.EngineResponseRpmPerSecond, 100f, 30000f),
            Read(element, "finaldrive", baseline.FinalDrive, 0.1f, 30f),
            float.IsFinite(wheelRadius) && wheelRadius > 0 ? wheelRadius : Read(element, "sprocketradius", baseline.SprocketRadius, 0.05f, 2f),
            efficiency,
            reverse,
            gears,
            engine,
            shiftUpRpm,
            shiftDownRpm,
            Read(element, "shifttime", baseline.ShiftTime, 0f, 2f),
            Read(element, "clutchengagerate", baseline.ClutchEngageRate, 0.1f, 50f),
            Read(element, "clutchreleaserate", baseline.ClutchReleaseRate, 0.1f, 100f),
            Read(element, "trackequivalentmass", baseline.TrackEquivalentMass, 100f, 100000f),
            Read(element, "enginedrag", baseline.EngineDrag, 0f, 100000f),
            Read(element, "maximumpowerwatts", baseline.MaximumPowerWatts, 100000f, 2000000f),
            Read(element, "ratedrpm", baseline.RatedRpm, peakTorqueRpm, redlineRpm),
            Read(element, "engineinertia", baseline.EngineInertia, 0f, 50f), reverseGears);
    }

    internal float ForwardGearRatio(int gear) => gears[Math.Clamp(gear, 1, gears.Length) - 1];
    internal float ReverseGearRatio(int gear) => reverseGears[Math.Clamp(gear, 1, reverseGears.Length) - 1];
    internal float GearRatio(int gear) => gear < 0 ? ReverseGearRatio(-gear) : ForwardGearRatio(gear);

    private static float[] ReadGears(XElement element, string prefix, int minimum, int maximum, float[] fallback)
    {
        var ratios = new System.Collections.Generic.List<float>(maximum);
        float previous = 20.0001f;
        for (int gear = 1; gear <= maximum; gear++)
        {
            float ratio = Number(element, prefix + gear.ToString(CultureInfo.InvariantCulture), float.NaN);
            if (!float.IsFinite(ratio)) break;
            if (ratio < .1f || ratio >= previous) return fallback;
            ratios.Add(ratio); previous = ratio;
        }
        return ratios.Count >= minimum ? ratios.ToArray() : fallback;
    }

    internal const int MinimumForwardGears = 2, MaximumForwardGears = 8;
    internal const int MaximumReverseGears = 7;

    private static float Number(XElement element, string name, float fallback) =>
        float.TryParse((string)element.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : fallback;

    private static float Read(XElement element, string name, float fallback, float minimum, float maximum)
    {
        float value = Number(element, name, fallback);
        return float.IsFinite(value) && value >= minimum && value <= maximum ? value : fallback;
    }
}
