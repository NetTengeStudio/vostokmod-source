using System;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal sealed class WheeledSpec
{
    internal readonly float ClutchTorque, LaunchRpm, GovernorSeconds, ThrottleRise, ThrottleFall;
    internal readonly float TireRelaxation, ShiftHoldSeconds, LowRangeRatio;
    internal readonly float ImpactSafeSpeed, ImpactEnergyPerHealth, CrewCrushStroke;
    internal readonly int SolverIterations, Cylinders;
    internal readonly float FuelDensity;
    internal readonly float DeflatedRadius, DeflatedGrip, DeflatedRolling, ContactWidthMetres;
    internal readonly float[] DriveShare, BrakeShare, InertiaShare;

    internal WheeledSpec(XElement source)
    {
        DriveShare = Distribution(source, "driveDistribution", false);
        BrakeShare = Distribution(source, "brakeDistribution", false);
        InertiaShare = Distribution(source, "inertiaDistribution", true);
        if (source.Attribute("contactWidthMetres") == null) throw new ArgumentException("Wheeled.contactWidthMetres is required.");
        ContactWidthMetres = Read(source, "contactWidthMetres", 0, .2f, 3f);
        LowRangeRatio = Read(source, "lowRangeRatio", 1f, 1f, 4f);
        ClutchTorque = Read(source, "clutchTorqueNm", 1100, 100, 10000);
        LaunchRpm = Read(source, "launchRpm", 1000, 200, 5000);
        GovernorSeconds = Read(source, "governorSeconds", .18f, .02f, 2);
        ThrottleRise = Read(source, "throttleRisePerSecond", 1.8f, .1f, 20);
        ThrottleFall = Read(source, "throttleFallPerSecond", 5, .1f, 30);
        TireRelaxation = Read(source, "tireRelaxationMetres", .32f, .02f, 2);
        ShiftHoldSeconds = Read(source, "shiftHoldSeconds", .8f, .1f, 4);
        ImpactSafeSpeed = Read(source, "impactSafeSpeed", 2, .1f, 20);
        ImpactEnergyPerHealth = Read(source, "impactJoulesPerHealth", 180000, 1000, 10000000);
        CrewCrushStroke = Read(source, "crewCrushStrokeMetres", .35f, .01f, 2);
        FuelDensity = Read(source, "fuelDensityKgPerLitre", .832f, .6f, 1.2f);
        DeflatedRadius = Read(source, "deflatedRadiusFraction", .72f, .3f, .95f);
        DeflatedGrip = Read(source, "deflatedGripFraction", .25f, .01f, 1);
        DeflatedRolling = Read(source, "deflatedRollingMultiplier", 5, 1, 20);
        SolverIterations = (int)Read(source, "solverIterations", 20, 8, 64);
        if (Read(source, "solverIterations", 20, 8, 64) != SolverIterations)
            throw new ArgumentException("Wheeled.solverIterations must be an integer.");
        float cylinders = Read(source, "cylinders", 8, 1, 24);
        Cylinders = (int)cylinders;
        if (cylinders != Cylinders) throw new ArgumentException("Wheeled.cylinders must be an integer.");
    }

    private static float[] Distribution(XElement source, string name, bool positive)
    {
        string[] values = ((string)source.Attribute(name) ?? "1 1 1").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (values.Length != WheelDriveline.Axles) throw new ArgumentException($"Wheeled.{name} requires one weight per axle.");
        var shares = new float[values.Length];
        double sum = 0;
        for (int i = 0; i < values.Length; i++)
        {
            if (!float.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                !float.IsFinite(value) || value < 0 || positive && value == 0)
                throw new ArgumentException($"Wheeled.{name} contains an invalid weight.");
            shares[i] = value; sum += value;
        }
        if (!(sum > 0)) throw new ArgumentException($"Wheeled.{name} requires a positive total weight.");
        for (int i = 0; i < shares.Length; i++) shares[i] = (float)(shares[i] / sum);
        return shares;
    }

    private static float Read(XElement source, string name, float fallback, float minimum, float maximum)
    {
        if (source.Attribute(name) == null) return fallback;
        if (!float.TryParse((string)source.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
            !float.IsFinite(value) || value < minimum || value > maximum)
            throw new ArgumentException($"Wheeled.{name} must be finite and in [{minimum}, {maximum}].");
        return value;
    }

    internal void ValidateAxles(ReadOnlySpan<Vector2> axles)
    {
        if (axles.Length != 3) throw new ArgumentException("The wheeled driveline requires three axles.");
        for (int i = 0; i < axles.Length; i++)
            if (!float.IsFinite(axles[i].X) || !float.IsFinite(axles[i].Y) || i > 0 && axles[i].X <= axles[i - 1].X)
                throw new ArgumentException("Wheeled axles must be finite, distinct and ordered from front to rear.");
    }
}
