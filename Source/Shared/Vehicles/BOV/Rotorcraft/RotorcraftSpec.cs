using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal enum RotorArrangement : byte { Coaxial, Conventional }

internal readonly struct Nozzle
{
    internal readonly Vector3 Exit, Direction;
    internal Nozzle(Vector3 exit, Vector3 direction) { Exit = exit; Direction = direction; }
}

internal sealed class RotorSpec
{
    internal readonly RotorArrangement Arrangement;
    internal readonly int Blades, Rotors;
    private readonly float upperBladePhase, lowerBladePhase;
    private readonly float[] bladeAzimuths;
    private readonly Vector2[] bladeUnbalance;
    internal float BladePhase(int rotor) => rotor == 0 ? upperBladePhase : lowerBladePhase;
    internal readonly float Radius, Chord, LiftSlope, ProfileDrag, Twist, NominalSpeed, Inertia, LockNumber, HubStiffness;
    internal readonly float InducedFactor, InterferenceFactor, CollectiveMinimum, CollectiveMaximum, CyclicLongitudinal, CyclicLateral;
    internal readonly float DifferentialCollective, WakeShare, DragDivergenceMach, StallLoading, Separation, ShaftTilt, FlapStop;
    internal readonly Vector3 Hub;
    internal readonly float RotationDirection;
    internal readonly float ShaftLateral;
    internal readonly RotorDiscFrame MeshFrame;

    internal float BladeAzimuth(int blade) => bladeAzimuths[blade];
    internal Vector2 Unbalance(byte mask) => bladeUnbalance[mask & (bladeUnbalance.Length - 1)];

    internal int NearestBlade(float azimuth)
    {
        int best = 0;
        float error = float.PositiveInfinity;
        for (int i = 0; i < Blades; i++)
        {
            float delta = MathF.Abs(MathHelper.WrapAngle(azimuth - bladeAzimuths[i]));
            if (delta < error) { error = delta; best = i; }
        }
        return best;
    }

    internal float Area => MathF.PI * Radius * Radius;
    internal float Solidity => Rotors * Blades * Chord / (MathF.PI * Radius);
    internal float TipSpeed => NominalSpeed * Radius;
    internal float FlapTimeConstant(float omega) => 16f / (LockNumber * MathF.Max(1f, omega));
    internal int BladePassagesPerRevolution => Rotors * Blades;

    internal float Health(in RotorcraftDamage damage) => Arrangement == RotorArrangement.Coaxial
        ? Math.Clamp(.5f * (damage.UpperRotor + damage.LowerRotor), 0, 1) : Math.Clamp(damage.UpperRotor, 0, 1);

    internal float BladeShare(in RotorcraftDamage damage) => Arrangement == RotorArrangement.Coaxial
        ? Math.Clamp(.5f * (damage.UpperBlades + damage.LowerBlades), 0, 1) : Math.Clamp(damage.UpperBlades, 0, 1);

    internal RotorSpec(XElement e, Vector3 centerOfMass)
    {
        Arrangement = VehicleModelData.Text(e, "arrangement") switch
        {
            "coaxial" => RotorArrangement.Coaxial,
            "single" => RotorArrangement.Conventional,
            _ => throw new InvalidDataException("Unknown rotor arrangement")
        };
        Rotors = Arrangement == RotorArrangement.Coaxial ? 2 : 1;
        RotationDirection = e.Attribute("rotationDirection") == null ? 1 : VehicleModelData.Number(e, "rotationDirection", -1, 1);
        if (RotationDirection is not (-1 or 1)) throw new InvalidDataException("Rotor rotation direction must be -1 or 1");
        Blades = VehicleModelData.Integer(e, "blades", 2, 8);
        bladeAzimuths = new float[Blades];
        string[] angles = ((string)e.Attribute("bladeAzimuthsDegrees"))?.Split(',');
        if (angles != null && angles.Length != Blades) throw new InvalidDataException("Blade azimuths must cover each blade");
        for (int i = 0; i < Blades; i++)
        {
            float angle = angles == null ? i * MathF.Tau / Blades : float.Parse(angles[i], CultureInfo.InvariantCulture) * MathF.PI / 180;
            if (!float.IsFinite(angle)) throw new InvalidDataException("Blade azimuth must be finite");
            bladeAzimuths[i] = MathHelper.WrapAngle(angle);
            for (int prior = 0; prior < i; prior++)
                if (MathF.Abs(MathHelper.WrapAngle(bladeAzimuths[prior] - bladeAzimuths[i])) < .01f)
                    throw new InvalidDataException("Duplicate blade azimuth");
        }
        bladeUnbalance = new Vector2[1 << Blades];
        for (int mask = 1; mask < bladeUnbalance.Length; mask++)
        {
            int blade = System.Numerics.BitOperations.TrailingZeroCount((uint)mask);
            bladeUnbalance[mask] = bladeUnbalance[mask & (mask - 1)] + new Vector2(MathF.Cos(bladeAzimuths[blade]), MathF.Sin(bladeAzimuths[blade]));
        }
        upperBladePhase = VehicleModelData.Number(e, "upperBladePhase", 0f, MathF.Tau / Blades);
        lowerBladePhase = VehicleModelData.Number(e, "lowerBladePhase", 0f, MathF.Tau / Blades);
        Radius = VehicleModelData.Number(e, "radiusMetres", .25f, 20);
        Chord = VehicleModelData.Number(e, "chordMetres", .05f, 2);
        LiftSlope = VehicleModelData.Number(e, "liftSlope", 4, 7);
        ProfileDrag = VehicleModelData.Number(e, "profileDrag", .004f, .03f);
        Twist = VehicleModelData.Number(e, "twistDegrees", -20, 0) * MathF.PI / 180f;
        NominalSpeed = VehicleModelData.Number(e, "nominalRpm", 100, 4000) * MathF.PI / 30f;
        Inertia = VehicleModelData.Number(e, "inertia", 1, 200000);
        LockNumber = VehicleModelData.Number(e, "lockNumber", 2, 15);
        HubStiffness = VehicleModelData.Number(e, "hubStiffness", 0, 5000000);
        InducedFactor = VehicleModelData.Number(e, "inducedFactor", 1, 1.4f);
        InterferenceFactor = VehicleModelData.Number(e, "interferenceFactor", 1, 1.4f);
        CollectiveMinimum = VehicleModelData.Number(e, "collectiveMinDegrees", -25, 10) * MathF.PI / 180f;
        CollectiveMaximum = VehicleModelData.Number(e, "collectiveMaxDegrees", 5, 45) * MathF.PI / 180f;
        if (CollectiveMaximum <= CollectiveMinimum) throw new InvalidDataException("Collective range inverted");
        CyclicLongitudinal = VehicleModelData.Number(e, "cyclicLongitudinalDegrees", 2, 20) * MathF.PI / 180f;
        CyclicLateral = VehicleModelData.Number(e, "cyclicLateralDegrees", 2, 20) * MathF.PI / 180f;
        DifferentialCollective = VehicleModelData.Number(e, "differentialDegrees", .5f, 10) * MathF.PI / 180f;
        WakeShare = VehicleModelData.Number(e, "wakeShare", 0, .8f);
        DragDivergenceMach = VehicleModelData.Number(e, "dragDivergenceMach", .6f, .95f);
        StallLoading = VehicleModelData.Number(e, "stallLoading", .08f, .2f);
        Separation = VehicleModelData.Number(e, "separationMetres", 0, 5);
        ShaftTilt = VehicleModelData.Number(e, "shaftTiltDegrees", -10, 15) * MathF.PI / 180f;
        ShaftLateral = e.Attribute("shaftLateralDegrees") == null ? 0 : VehicleModelData.Number(e, "shaftLateralDegrees", -15, 15) * MathF.PI / 180;
        if (e.Attribute("meshAxisX") != null)
        {
            Vector3 axis = new(VehicleModelData.Number(e, "meshAxisX", -1, 1), VehicleModelData.Number(e, "meshAxisY", -1, 1),
                VehicleModelData.Number(e, "meshAxisZ", -1, 1));
            if (MathF.Abs(axis.LengthSquared() - 1) > .002f) throw new InvalidDataException("Mesh rotor axis must be a unit vector");
            MeshFrame = new RotorDiscFrame(axis);
        }
        else MeshFrame = new RotorDiscFrame(0, 0);
        FlapStop = VehicleModelData.Number(e, "flapStopDegrees", 1, 20) * MathF.PI / 180f;
        Hub = new Vector3(VehicleModelData.Number(e, "hubX", -20, 20), VehicleModelData.Number(e, "hubY", -12, 12),
            e.Attribute("hubZ") == null ? 0 : VehicleModelData.Number(e, "hubZ", -12, 12)) - centerOfMass;
    }
}

internal sealed class TurboshaftSpec
{
    internal readonly int Count;
    internal readonly float TakeoffPowerWatts, EmergencyPowerWatts, IdleGasGenerator, SpoolUpSeconds, SpoolDownSeconds;
    internal readonly float StarterSeconds, LightOffSeconds, AuxiliarySeconds, TransmissionLimitWatts, TransmissionEfficiency;
    internal readonly float SpecificFuelKgPerJoule, GovernorGain, GovernorIntegral, AccessoryWatts, RotorBrakeTorque;

    internal TurboshaftSpec(XElement e)
    {
        Count = VehicleModelData.Integer(e, "count", 1, 2);
        TakeoffPowerWatts = VehicleModelData.Number(e, "takeoffKw", 100, 6000) * 1000f;
        EmergencyPowerWatts = VehicleModelData.Number(e, "emergencyKw", TakeoffPowerWatts / 1000f, 7000) * 1000f;
        IdleGasGenerator = VehicleModelData.Number(e, "idleGasGenerator", .4f, .85f);
        SpoolUpSeconds = VehicleModelData.Number(e, "spoolUpSeconds", .5f, 20);
        SpoolDownSeconds = VehicleModelData.Number(e, "spoolDownSeconds", .3f, 20);
        StarterSeconds = VehicleModelData.Number(e, "starterSeconds", 1, 60);
        LightOffSeconds = VehicleModelData.Number(e, "lightOffSeconds", 1, 60);
        AuxiliarySeconds = VehicleModelData.Number(e, "auxiliarySeconds", 0, 60);
        TransmissionLimitWatts = VehicleModelData.Number(e, "transmissionKw", 100, 12000) * 1000f;
        TransmissionEfficiency = VehicleModelData.Number(e, "transmissionEfficiency", .8f, 1);
        SpecificFuelKgPerJoule = VehicleModelData.Number(e, "sfcGramsPerKwh", 150, 600) / 3.6e9f;
        GovernorGain = VehicleModelData.Number(e, "governorGain", .1f, 20);
        GovernorIntegral = VehicleModelData.Number(e, "governorIntegral", 0, 20);
        AccessoryWatts = VehicleModelData.Number(e, "accessoryKw", 0, 500) * 1000f;
        RotorBrakeTorque = VehicleModelData.Number(e, "rotorBrakeKnm", 0, 200) * 1000f;
    }
}

internal sealed class AirframeSpec
{
    internal readonly float EmptyMassKg, FuelMassKg, NeverExceedSpeed, LoadFactorLimit;
    internal readonly float MaximumTakeoffMassKg;
    internal readonly Vector3 Inertia, FlatPlate, CenterOfMass;
    internal readonly float WingArea, WingLiftSlope, WingStallDegrees, WingIncidence, FinArea, FinArm, StabilizerArea, StabilizerArm, StabilizerIncidence, TailSlope, RudderAuthority;
    internal readonly float DownloadArea, Length, Width, SkinFriction, SkinRollingResistance;

    internal AirframeSpec(XElement e)
    {
        EmptyMassKg = VehicleModelData.Number(e, "emptyMassKg", 200, 60000);
        MaximumTakeoffMassKg = e.Attribute("maximumTakeoffMassKg") == null ? 0f : VehicleModelData.Number(e, "maximumTakeoffMassKg", EmptyMassKg, 80000);
        CenterOfMass = new Vector3(VehicleModelData.Number(e, "centerX", -10, 10), VehicleModelData.Number(e, "centerY", -5, 10),
            e.Attribute("centerZ") == null ? 0f : VehicleModelData.Number(e, "centerZ", -5, 5));
        FuelMassKg = VehicleModelData.Number(e, "fuelMassKg", 10, 20000);
        NeverExceedSpeed = VehicleModelData.Number(e, "neverExceedKmh", 50, 600) / 3.6f;
        LoadFactorLimit = VehicleModelData.Number(e, "loadFactorLimit", 1.5f, 6);
        Inertia = new Vector3(VehicleModelData.Number(e, "rollInertia", 100, 500000), VehicleModelData.Number(e, "yawInertia", 100, 500000),
            VehicleModelData.Number(e, "pitchInertia", 100, 500000));
        FlatPlate = new Vector3(VehicleModelData.Number(e, "frontalArea", .2f, 30), VehicleModelData.Number(e, "verticalArea", 1, 120),
            VehicleModelData.Number(e, "sideArea", 1, 120));
        DownloadArea = VehicleModelData.Number(e, "downloadArea", 0, 120);
        Length = VehicleModelData.Number(e, "lengthMetres", 1, 60);
        Width = VehicleModelData.Number(e, "widthMetres", .3f, 20);
        SkinFriction = VehicleModelData.Number(e, "skinFriction", .05f, 1.5f);
        SkinRollingResistance = e.Attribute("skinRollingResistanceMetres") == null ? 0f : VehicleModelData.Number(e, "skinRollingResistanceMetres", 0f, .1f);
        WingArea = VehicleModelData.Number(e, "wingArea", 0, 40);
        WingLiftSlope = VehicleModelData.Number(e, "wingLiftSlope", 1, 6.3f);
        WingStallDegrees = VehicleModelData.Number(e, "wingStallDegrees", 5, 25);
        WingIncidence = VehicleModelData.Number(e, "wingIncidenceDegrees", -10, 15) * MathF.PI / 180f;
        StabilizerIncidence = VehicleModelData.Number(e, "stabilizerIncidenceDegrees", -15, 15) * MathF.PI / 180f;
        FinArea = VehicleModelData.Number(e, "finArea", 0, 20);
        FinArm = VehicleModelData.Number(e, "finArm", 0, 20);
        StabilizerArea = VehicleModelData.Number(e, "stabilizerArea", 0, 20);
        StabilizerArm = VehicleModelData.Number(e, "stabilizerArm", 0, 20);
        TailSlope = VehicleModelData.Number(e, "tailLiftSlope", 1, 6.3f);
        RudderAuthority = VehicleModelData.Number(e, "rudderDegrees", 0, 40) * MathF.PI / 180f;
    }
}

internal sealed class FlightControlSpec
{
    internal readonly float MaximumTilt, MaximumBank, AttitudeRate, AttitudeGain, RateGain, YawRate, YawGain, HoverTiltLimit, CollectiveRate, AssistReleaseSeconds, AssistReturnSeconds;
    private const float CascadeSeparation = 4f;
    internal float VelocityBandwidth => AttitudeGain / CascadeSeparation;
    internal float HoverSpeedGain => VelocityBandwidth / RotorcraftFlightModel.Gravity;
    internal float HoverPositionGain => VelocityBandwidth / CascadeSeparation;
    internal float HoverDriftIntegral => HoverSpeedGain * VelocityBandwidth / CascadeSeparation;
    internal float PlanJerk => RotorcraftFlightModel.Gravity * AttitudeRate;
    internal float SettleJerk => PlanJerk / CascadeSeparation;
    internal readonly float StickSeconds, PedalSeconds, Expo, AutomationHydraulics, AutomationRotorShare, ClimbRate, TouchdownRate;

    internal FlightControlSpec(XElement e)
    {
        MaximumTilt = VehicleModelData.Number(e, "maximumTiltDegrees", 5, 60) * MathF.PI / 180f;
        MaximumBank = VehicleModelData.Number(e, "maximumBankDegrees", 0, 60) * MathF.PI / 180f;
        AttitudeRate = VehicleModelData.Number(e, "attitudeRateDegrees", 2, 120) * MathF.PI / 180f;
        AttitudeGain = VehicleModelData.Number(e, "attitudeGain", .1f, 20);
        RateGain = VehicleModelData.Number(e, "rateGain", 0, 10);
        YawRate = VehicleModelData.Number(e, "yawRateDegrees", 5, 180) * MathF.PI / 180f;
        YawGain = VehicleModelData.Number(e, "yawGain", .1f, 20);
        HoverTiltLimit = VehicleModelData.Number(e, "hoverTiltDegrees", 0, 30) * MathF.PI / 180f;
        CollectiveRate = VehicleModelData.Number(e, "collectiveRate", .05f, 3);
        AssistReleaseSeconds = VehicleModelData.Number(e, "assistReleaseSeconds", .02f, 5);
        AssistReturnSeconds = VehicleModelData.Number(e, "assistReturnSeconds", .02f, 5);
        StickSeconds = VehicleModelData.Number(e, "stickSeconds", .01f, 2);
        PedalSeconds = VehicleModelData.Number(e, "pedalSeconds", .01f, 2);
        Expo = VehicleModelData.Number(e, "expo", 0, 1);
        AutomationHydraulics = VehicleModelData.Number(e, "automationHydraulics", 0, 1);
        AutomationRotorShare = VehicleModelData.Number(e, "automationRotorShare", 0, .95f);
        ClimbRate = VehicleModelData.Number(e, "climbMetresPerSecond", .1f, 20f);
        TouchdownRate = VehicleModelData.Number(e, "touchdownMetresPerSecond", .1f, 10f);
    }
}

internal sealed class RotorcraftImpactSpec
{
    internal readonly float SafeHullSpeed, CrushStroke, BladeFractureEnergy, BreakupFactor;

    internal RotorcraftImpactSpec(XElement e)
    {
        SafeHullSpeed = VehicleModelData.Number(e, "safeHullSpeed", 0f, 5f);
        CrushStroke = VehicleModelData.Number(e, "crushStrokeMetres", .01f, 2f);
        BladeFractureEnergy = VehicleModelData.Number(e, "bladeFractureJoules", 100f, 1000000f);
        BreakupFactor = VehicleModelData.Number(e, "breakupFactor", 1.5f, 20f);
    }
}

internal sealed class RotorcraftSpec
{
    internal readonly RotorSpec Rotor;
    internal readonly AntitorqueRotorSpec TailRotor;
    internal readonly TurboshaftSpec Engines;
    internal readonly AirframeSpec Airframe;
    internal readonly FlightControlSpec Controls;
    internal readonly RotorcraftImpactSpec Impact;
    internal readonly RotorcraftWreckSpec Wreck;
    internal readonly GearLeg[] Gear;
    internal readonly GearSystemSpec GearSystem;
    internal readonly StoresSpec Stores;
    internal readonly CountermeasureSpec Countermeasures;
    internal readonly AirframeSection[] Sections;
    internal readonly Nozzle[] Exhausts;
    internal readonly float GunAzimuth, HubAboveWheels;

    internal bool RetractableGear => GearSystem.Retractable;

    internal RotorSpec RotorAt(int index) => index == 1 && TailRotor != null ? TailRotor.Rotor : Rotor;

    internal float TailInertia(float bladeShare) => TailRotor == null ? 0 : TailRotor.Rotor.Inertia * TailRotor.DriveRatio * TailRotor.DriveRatio *
        Math.Clamp(bladeShare, 1f / Math.Max(1, TailRotor.Rotor.Blades), 1f);

    internal float RotationRatio(int index) => TailRotor != null
        ? index == 0 ? Rotor.RotationDirection : TailRotor.DriveRatio * TailRotor.Rotor.RotationDirection
        : index == 0 ? 1 : -1;

    internal Vector3 HubAt(int index) => TailRotor != null ? RotorAt(index).Hub
        : Rotor.Hub + Vector3.UnitY * (Rotor.Separation * .5f * (index == 0 ? 1 : -1));

    internal RotorDiscFrame DiscAt(int index, in RotorcraftState state) => index == 1 && TailRotor != null
        ? new RotorDiscFrame(TailRotor.Axis) : new RotorDiscFrame(Rotor.ShaftTilt + state.FlapLongitudinal, Rotor.ShaftLateral + state.FlapLateral);

    internal RotorDiscFrame MeshDiscAt(int index) => index == 1 && TailRotor != null
        ? new RotorDiscFrame(TailRotor.Axis) : Rotor.MeshFrame;

    internal RotorcraftSpec(XElement e)
    {
        GunAzimuth = VehicleModelData.Number(e, "gunAzimuthDegrees", 0, 90) * MathF.PI / 180f;
        Airframe = new AirframeSpec(VehicleModelData.Child(e, "Airframe"));
        Sections = AirframeSections.Read(e, Airframe);
        Rotor = new RotorSpec(VehicleModelData.Child(e, "Rotor"), Airframe.CenterOfMass);
        if (Rotor.Arrangement == RotorArrangement.Conventional)
            TailRotor = new AntitorqueRotorSpec(VehicleModelData.Child(e, "TailRotor"), Airframe.CenterOfMass, Rotor);
        else if (e.Element("TailRotor") != null) throw new InvalidDataException("Coaxial arrangement cannot fit an antitorque rotor");
        Engines = new TurboshaftSpec(VehicleModelData.Child(e, "Engines"));
        Controls = new FlightControlSpec(VehicleModelData.Child(e, "Controls"));
        Impact = new RotorcraftImpactSpec(VehicleModelData.Child(e, "Impact"));
        Wreck = new RotorcraftWreckSpec(VehicleModelData.Child(e, "Wreck"));
        if (Airframe.LoadFactorLimit * RotorcraftFlightModel.Gravity * Impact.CrushStroke <= .5f * Impact.SafeHullSpeed * Impact.SafeHullSpeed) throw new InvalidDataException("Hull crush capacity must exceed its harmless contact energy");
        XElement gear = VehicleModelData.Child(e, "Gear");
        GearSystem = new GearSystemSpec(gear, Rotor);
        Stores = e.Element("Stores") is { } stores ? new StoresSpec(stores, Airframe.CenterOfMass, (string)e.Parent?.Element("Weapon")?.Attribute("kind") != "none") : StoresSpec.None;
        Countermeasures = e.Element("Countermeasures") is { } countermeasures ? new CountermeasureSpec(countermeasures) : CountermeasureSpec.None;
        var loadout = new AircraftStoresState();
        loadout.Fill(Stores);
        Gear = ReadGear(gear, Airframe, AircraftStores.Payload(Stores, loadout));
        float lowestWheel = float.MaxValue;
        foreach (GearLeg leg in Gear) lowestWheel = MathF.Min(lowestWheel, leg.Mount.Y - leg.Tyre.Radius);
        HubAboveWheels = Rotor.Hub.Y - lowestWheel;
        var nozzles = new List<Nozzle>(2);
        foreach (XElement nozzle in e.Elements("Exhaust"))
        {
            var direction = new Vector3(VehicleModelData.Number(nozzle, "dx", -1, 1), VehicleModelData.Number(nozzle, "dy", -1, 1), VehicleModelData.Number(nozzle, "dz", -1, 1));
            if (direction.LengthSquared() < .25f) throw new InvalidDataException("Exhaust direction is not a unit vector");
            nozzles.Add(new Nozzle(new Vector3(VehicleModelData.Number(nozzle, "x", -20, 20), VehicleModelData.Number(nozzle, "y", -10, 10),
                VehicleModelData.Number(nozzle, "z", -10, 10)) - Airframe.CenterOfMass, Vector3.Normalize(direction)));
        }
        if (nozzles.Count != Engines.Count) throw new InvalidDataException("Each turboshaft needs one measured exhaust");
        Exhausts = nozzles.ToArray();
    }

    private static GearLeg[] ReadGear(XElement gear, AirframeSpec airframe, in PayloadMoments stores)
    {
        var elements = new List<XElement>(gear.Elements("Leg"));
        if (elements.Count is < 3 or > LandingGearModel.MaximumLegs) throw new InvalidDataException("A rotorcraft stands on three to six gear legs");
        Span<Vector3> mounts = stackalloc Vector3[elements.Count];
        float mass = airframe.EmptyMassKg + airframe.FuelMassKg + stores.Mass;
        for (int i = 0; i < elements.Count; i++) mounts[i] = Point(elements[i], "") - airframe.CenterOfMass;
        Vector3 loaded = stores.FirstMoment / mass;
        Span<Vector3> arms = stackalloc Vector3[elements.Count];
        for (int i = 0; i < elements.Count; i++) arms[i] = mounts[i] - loaded;
        Span<float> loads = stackalloc float[elements.Count];
        LandingGearModel.StaticLoads(arms, mass * RotorcraftFlightModel.Gravity, loads);
        var legs = new GearLeg[elements.Count];
        for (int i = 0; i < legs.Length; i++)
        {
            XElement leg = elements[i];
            var rig=new GearRig(leg);
            float radius = VehicleModelData.Number(leg, "wheelRadius", .05f, 1);
            var strut = new OleoStrut(VehicleModelData.Number(leg, "travel", .02f, 1.5f), VehicleModelData.Number(leg, "compressionRatio", 1.5f, 10),
                VehicleModelData.Number(leg, "staticShare", .2f, .9f), VehicleModelData.Number(leg, "polytropic", 1, 1.4f),
                VehicleModelData.Number(leg, "dampingRatio", .05f, 2), VehicleModelData.Number(leg, "reboundFactor", 1, 6),
                VehicleModelData.Number(leg, "orificeKneeMetresPerSecond", .1f, 10), VehicleModelData.Number(leg, "ultimateLoadFactor", 1.5f, 12), loads[i]*rig.StrokeTangent(0).Y);
            var tyre = new GearTyre(radius, VehicleModelData.Number(leg, "rimShare", .3f, .9f), VehicleModelData.Number(leg, "tyreDeflection", .05f, .6f),
                VehicleModelData.Number(leg, "rolling", 0, .5f), VehicleModelData.Number(leg, "sideFriction", .1f, 1.5f),
                VehicleModelData.Number(leg, "brakeFriction", 0, 1), VehicleModelData.Number(leg, "burstLoadFactor", 1.5f, 12), loads[i],
                VehicleModelData.Number(leg, "contactWidthMetres", .01f, 2));
            bool castors = (string)leg.Attribute("castor") == "true";
            legs[i] = new GearLeg(mounts[i], Point(leg, "hinge") - airframe.CenterOfMass, strut, tyre,
                VehicleModelData.Number(leg, "retractDegrees", -180, 180) * MathF.PI / 180f, VehicleModelData.Number(leg, "massKg", 1, 2000), castors,
                castors ? VehicleModelData.Number(leg, "trailMetres", .01f, 1) : 0f, castors ? VehicleModelData.Number(leg, "castorDampingNms", 0, 10000) : 0f,
                castors ? VehicleModelData.Number(leg, "castorDegrees", 5, 180) * MathF.PI / 180f : 0f, rig);
        }
        return legs;
    }

    private static Vector3 Point(XElement e, string prefix) => prefix.Length == 0
        ? new Vector3(VehicleModelData.Number(e, "x", -20, 20), VehicleModelData.Number(e, "y", -10, 10), VehicleModelData.Number(e, "z", -10, 10))
        : new Vector3(VehicleModelData.Number(e, prefix + "X", -20, 20), VehicleModelData.Number(e, prefix + "Y", -10, 10), VehicleModelData.Number(e, prefix + "Z", -10, 10));
}
