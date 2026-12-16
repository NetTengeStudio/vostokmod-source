using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

[Flags]
internal enum RotorcraftWarnings : ushort
{
    None = 0,
    LowRotor = 1,
    Overtorque = 2,
    VortexRing = 4,
    BladeStall = 8,
    SinkRate = 16,
    EngineFailure = 32,
    LowFuel = 64,
    GearUp = 128
}

internal readonly struct RotorcraftInstruments
{
    internal const float RadarRange = 300f, LowRotorShare = .9f, TorqueLimit = 1f, TorqueCaution = .9f, FlowWarning = .3f, LowFuelShare = .15f;
    internal const float SinkHeight = 30f, SinkRate = 6f, GearHeight = 15f, GearSpeed = 20f;
    internal readonly float Airspeed, GroundSpeed, ClimbRate, RadarAltitude, Pitch, Bank, Heading, Rotor, Torque, GasGenerator0, GasGenerator1;
    internal readonly float Collective, Fuel, Gear, FlightPathAngle, GearPressure, Resonance;
    internal readonly ushort GearLights;
    internal readonly GearFault GearFaults;
    internal readonly RotorcraftWarnings Warnings;
    internal readonly bool Running;

    internal RotorcraftInstruments(in RotorcraftState state, RotorcraftSpec spec, in RotorcraftReport report, Vector2 velocity, float radarAltitude,
        float fuel, float collective)
    {
        Airspeed = Finite(report.Airspeed);
        GroundSpeed = Finite(velocity.Length());
        ClimbRate = Finite(velocity.Y);
        RadarAltitude = radarAltitude >= 0f && radarAltitude < RadarRange ? radarAltitude : float.NaN;
        Attitude attitude = state.Attitude;
        Pitch = MathF.Asin(Math.Clamp(attitude.Forward.Y, -1f, 1f));
        Bank = MathF.Atan2(attitude.Left.Y, attitude.Up.Y);
        float heading = attitude.IsFinite ? attitude.Heading : 0f;
        Heading = heading < 0f ? heading + MathF.Tau : heading;
        Rotor = Finite(state.Power.RotorSpeed / MathF.Max(1e-3f, spec.Rotor.NominalSpeed));
        Torque = Finite(report.RotorTorqueRatio);
        GasGenerator0 = Finite(state.Power.Engine0.GasGenerator);
        GasGenerator1 = Finite(state.Power.Engine1.GasGenerator);
        Collective = Math.Clamp(Finite(collective), 0f, 1f);
        Fuel = Math.Clamp(Finite(fuel), 0f, 1f);
        Gear = LandingGearModel.Extension(spec.Gear, in state.Gear);
        GearLights = 0;
        for (int i = 0; i < spec.Gear.Length; i++) GearLights |= (ushort)((int)LandingGearModel.Light(in state.Gear.Legs[i]) << (2 * i));
        GearFaults = LandingGearModel.AllFaults(spec.Gear, in state.Gear);
        GearPressure = state.Gear.Pressure;
        Resonance = report.Resonance;
        Running = state.Power.AnyRunning;
        float horizontal = MathF.Abs(velocity.X);
        FlightPathAngle = GroundSpeed > .5f ? MathF.Atan2(velocity.Y, MathF.Max(horizontal, 1e-3f)) : 0f;
        RotorcraftWarnings warnings = RotorcraftWarnings.None;
        if (Running && Rotor < LowRotorShare) warnings |= RotorcraftWarnings.LowRotor;
        if (Torque > TorqueLimit) warnings |= RotorcraftWarnings.Overtorque;
        if (state.Flow.VortexRing > FlowWarning) warnings |= RotorcraftWarnings.VortexRing;
        if (state.Flow.StallFraction > FlowWarning) warnings |= RotorcraftWarnings.BladeStall;
        bool low = !float.IsNaN(RadarAltitude);
        if (low && RadarAltitude < SinkHeight && ClimbRate < -SinkRate) warnings |= RotorcraftWarnings.SinkRate;
        if (state.Power.Engine0.Mode == TurboshaftMode.Failed || state.Power.Engine1.Mode == TurboshaftMode.Failed) warnings |= RotorcraftWarnings.EngineFailure;
        if (Fuel < LowFuelShare) warnings |= RotorcraftWarnings.LowFuel;
        if (spec.RetractableGear && (Gear < .99f || GearLights != AllGreen(spec.Gear.Length)) && low && RadarAltitude < GearHeight && GroundSpeed < GearSpeed && ClimbRate < 0f) warnings |= RotorcraftWarnings.GearUp;
        Warnings = warnings;
    }

    internal bool Has(RotorcraftWarnings warning) => (Warnings & warning) != 0;

    internal GearLight Light(int leg) => (GearLight)(GearLights >> (2 * leg) & 3);

    internal static ushort AllGreen(int legs)
    {
        ushort lights = 0;
        for (int i = 0; i < legs; i++) lights |= (ushort)((int)GearLight.Green << (2 * i));
        return lights;
    }

    internal static RotorcraftWarnings Worst(RotorcraftWarnings warnings)
    {
        foreach (RotorcraftWarnings candidate in Severity)
            if ((warnings & candidate) != 0) return candidate;
        return RotorcraftWarnings.None;
    }

    private static readonly RotorcraftWarnings[] Severity =
    {
        RotorcraftWarnings.SinkRate, RotorcraftWarnings.LowRotor, RotorcraftWarnings.EngineFailure, RotorcraftWarnings.VortexRing,
        RotorcraftWarnings.Overtorque, RotorcraftWarnings.BladeStall, RotorcraftWarnings.GearUp, RotorcraftWarnings.LowFuel
    };

    private static float Finite(float value) => float.IsFinite(value) ? value : 0f;
}
