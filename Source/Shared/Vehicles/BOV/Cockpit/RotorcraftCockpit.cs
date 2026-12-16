using System;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Cockpit;

internal enum RotorGauge : byte
{
    Rotor, Ng0, Ng1, Tot0, Tot1, Torque, OilPressure0, OilPressure1, OilTemperature0, OilTemperature1, Fuel, FuelFlow, Hydraulics, Bus,
    Vertical, Airspeed, Altitude, LoadFactor, RadarAltitude, Count
}

internal enum RotorAlert : byte
{
    PullUp, RotorRpm, EngineFire, EngineFailure, Gearbox, VortexRing, BladeClash,
    Overtorque, BladeStall, GearWarning, BingoFuel, HydraulicsLow, OnBattery, AutomationLost, GearFault, OpticsFault, StoresFault, OverG, GroundResonance, OilLow,
    Hover, Apu, Overweight, Count
}

internal enum AlertCue : byte { None, Critical, Rotor, Gear, Missile, Laser, Count }

internal struct RotorcraftCockpitInputs
{
    internal Vector2 Velocity;
    internal Vector3 Up;
    internal float Pitch, Bank, Heading, Sideslip, Airspeed, ClimbRate, RadarAltitude, BaroAltitude, NeverExceed, LoadLimit, LoadFactor;
    internal float RotorShare, Torque, Ng0, Ng1, Power0, Power1, TakeoffPower, Collective;
    internal TurboshaftMode Mode0, Mode1;
    internal int Engines;
    internal float FuelKg, FuelCapacityKg, FuelFlowKgPerSecond;
    internal float GrossMassKg, MaximumTakeoffMassKg;
    internal RotorArrangement Arrangement;
    internal float SecondaryRpm;
    internal float Clearance, Separation, Resonance, Vibration, RotorPhase, VortexRing, Stall;
    internal float HydraulicPressure, GearExtension;
    internal ushort GearLights;
    internal int GearLegs;
    internal GearFault GearFaults;
    internal bool GearSelector, GearRetractable, EmergencyGearUsed, WeightOnWheels;
    internal bool Hover, Augmented, AutomationAvailable, AuxiliaryRunning, Burning, ElectricalAvailable, Running;
    internal RotorcraftWarnings Warnings;
    internal byte UpperBlades, LowerBlades, FullBlades, FullSecondaryBlades;
    internal uint LostSections;
    internal VehicleModuleState Modules;
    internal StoreSelection Selected;
    internal int SalvoSize, RocketsLeft, MissilesLeft;
    internal float MissileCooldown, MissileMinRange, MissileMaxRange, RocketMaxRange, TargetRange;
    internal int Flares, Chaff, FlareCapacity, ChaffCapacity;
    internal bool CountermeasuresOperable;
    internal bool StoresOperable, InPlane, MissileGuided, MissileLaunchAligned, SoloPilot;
    internal int GunReady, GunReserve, GunBox, GunBelt;
    internal float GunHeat, GunReload, GunSwitch, GunRange;
    internal bool GunAligned, GunFitted, GunFixed;
    internal string GunName, GunBeltCode, MissileName, RocketName;
    internal float SensorYaw, SensorElevation, SensorHealth, SensorAzimuthLimit, SensorElevationLimit, SensorDepressionLimit, Zoom;
    internal bool TargetKnown;
    internal Combat.TrackPhase LockPhase;
    internal Combat.TrackLoss LockFailure;
    internal float LockProgress;
    internal byte OpticMode;
    internal float Ambient;
}

internal readonly struct StationReadout
{
    internal readonly string Name;
    internal readonly StoreKind Kind;
    internal readonly int Rounds, Capacity;
    internal readonly bool Loaded;
    internal readonly float Side;

    internal StationReadout(string name, StoreKind kind, int rounds, int capacity, bool loaded, float side)
    { Name = name; Kind = kind; Rounds = rounds; Capacity = capacity; Loaded = loaded; Side = side; }
}

internal readonly struct HudGeometry
{
    internal readonly Vector2 Centre;
    internal readonly float PixelsPerDegree;

    internal HudGeometry(in CockpitRect hud, float fieldDegrees = HudField)
    {
        Centre = new Vector2(hud.X + hud.Width * .5f, hud.Y + hud.Height * .42f);
        PixelsPerDegree = hud.Height / fieldDegrees;
    }

    internal const float HudField = 34f;

    internal Vector2 Pitched(float pitchRadians, float bankRadians, float lineDegrees, float along)
    {
        float offset = (MathHelper.ToDegrees(pitchRadians) - lineDegrees) * PixelsPerDegree;
        (float s, float c) = MathF.SinCos(-bankRadians);
        var axis = new Vector2(c, s);
        var normal = new Vector2(-s, c);
        return Centre + normal * offset + axis * along;
    }

    internal Vector2 FlightPathMarker(float pitchRadians, float bankRadians, float flightPathRadians, float driftRadians)
    {
        float down = (MathHelper.ToDegrees(pitchRadians) - MathHelper.ToDegrees(flightPathRadians)) * PixelsPerDegree;
        float side = MathHelper.ToDegrees(driftRadians) * PixelsPerDegree;
        (float s, float c) = MathF.SinCos(-bankRadians);
        return Centre + new Vector2(c * side - s * down, s * side + c * down);
    }

    internal static float FlightPath(Vector2 velocity, float facing) =>
        velocity.LengthSquared() > .25f ? MathF.Atan2(velocity.Y, MathF.Max(MathF.Abs(velocity.X), 1e-3f)) : float.NaN;
}

internal sealed class RotorcraftCockpitModel
{
    internal const float NominalHydraulicMpa = 21f, BatteryVolts = 24f, GeneratorVolts = 28.5f, RotorOvershootHz = 1.2f;
    internal const float TotIdleC = 480f, TotRiseC = 520f, TotLightOffPeakC = 690f, TotTau = 2f, TotCoolTau = 25f;
    internal const float OilPressureIdle = 3.2f, OilPressureFull = 4.6f, OilTau = .6f, OilTempTau = 90f, OilTempRunningC = 78f;
    internal const float GyroSpinUpSeconds = 60f, GyroRunDownSeconds = 240f, GyroErectSeconds = 3f, GyroUsable = .35f;
    internal const float AccelerometerTau = .15f, BingoShare = .1f, LowFuelShare = .2f, ClearanceShare = .35f, OverGShare = .95f;

    internal RotorcraftCockpitInputs Inputs;
    internal readonly GaugeBank Gauges;
    internal readonly AlertPanel Alerts;
    internal readonly StationReadout[] Stations = new StationReadout[AircraftStores.MaximumStations];
    internal int StationCount;
    internal readonly VehicleSeatRole[] CrewRoles = new VehicleSeatRole[VehicleSeats.Max];
    internal readonly string[] CrewNames = new string[VehicleSeats.Max];
    internal int CrewCount { get; set; }
    internal int Passengers { get; set; }
    internal int PassengerCapacity { get; set; }
    internal CockpitDisplays Displays;
    internal CockpitStation Station { get; set; }
    internal CockpitLight Light { get; set; }
    internal bool Russian { get; set; }
    internal bool CursorMode { get; set; }
    internal int HoverDisplay = -1, HoverButton = -1;
    internal double Clock;
    internal float Power, Warmth, Shake, GForce;
    internal float StandbyPitch, StandbyBank, GyroSpin, CompassHeading, CompassRate, FlightPath = float.NaN, Drift;
    internal float Tot0, Tot1, OilPressure0, OilPressure1, OilTemperature0, OilTemperature1, Volts;
    internal ulong Conditions;
    internal int VoiceAlert = -1;
    internal double VoiceUntil;
    internal readonly CabinImmersion Cabin = new();
    internal CabinStimulus Stimulus;
    internal readonly Vector2[] Ccip = new Vector2[48];
    internal int CcipCount { get; set; }
    internal bool CcipValid { get; set; }
    internal readonly Readout[] Text = new Readout[48];
    internal readonly Readout[][] PageText = [new Readout[32], new Readout[32]];
    private bool primed;

    internal RotorcraftCockpitModel(float fuelCapacityKg)
    {
        float fuel = MathF.Max(1f, fuelCapacityKg);
        Span<GaugeSpec> specs = stackalloc GaugeSpec[(int)RotorGauge.Count];
        specs[(int)RotorGauge.Rotor] = new GaugeSpec(RotorOvershootHz, .55f, 0f, 120f, 0f, 0f, .004f, GaugeDrive.SelfPowered);
        specs[(int)RotorGauge.Ng0] = new GaugeSpec(1.4f, .6f, 0f, 110f, 0f, 0f, .003f, GaugeDrive.SelfPowered);
        specs[(int)RotorGauge.Ng1] = specs[(int)RotorGauge.Ng0];
        specs[(int)RotorGauge.Tot0] = new GaugeSpec(.9f, .7f, 0f, 1100f, 0f, 400f, .002f);
        specs[(int)RotorGauge.Tot1] = specs[(int)RotorGauge.Tot0];
        specs[(int)RotorGauge.Torque] = new GaugeSpec(1.6f, .5f, 0f, 150f, 0f, 0f, .006f);
        specs[(int)RotorGauge.OilPressure0] = new GaugeSpec(1f, .7f, 0f, 8f, 0f, 0f, .004f);
        specs[(int)RotorGauge.OilPressure1] = specs[(int)RotorGauge.OilPressure0];
        specs[(int)RotorGauge.OilTemperature0] = new GaugeSpec(.5f, .9f, -50f, 150f, -50f);
        specs[(int)RotorGauge.OilTemperature1] = specs[(int)RotorGauge.OilTemperature0];
        specs[(int)RotorGauge.Fuel] = new GaugeSpec(.4f, .9f, 0f, fuel, 0f, fuel / 20f);
        specs[(int)RotorGauge.FuelFlow] = new GaugeSpec(.6f, .8f, 0f, 1500f, 0f);
        specs[(int)RotorGauge.Hydraulics] = new GaugeSpec(1.2f, .6f, 0f, 30f, 0f, 0f, .004f);
        specs[(int)RotorGauge.Bus] = new GaugeSpec(2f, .7f, 0f, 32f, 0f);
        specs[(int)RotorGauge.Vertical] = new GaugeSpec(.35f, .7f, -30f, 30f, 0f, 0f, .002f, GaugeDrive.SelfPowered);
        specs[(int)RotorGauge.Airspeed] = new GaugeSpec(1f, .75f, 0f, 400f, 0f, 0f, .002f, GaugeDrive.SelfPowered);
        specs[(int)RotorGauge.Altitude] = new GaugeSpec(.8f, .85f, -500f, 9000f, 0f, 0f, 0f, GaugeDrive.SelfPowered);
        specs[(int)RotorGauge.LoadFactor] = new GaugeSpec(2.5f, .45f, -1f, 4f, 1f, 0f, .01f);
        specs[(int)RotorGauge.RadarAltitude] = new GaugeSpec(3f, .8f, 0f, 300f, 300f);
        Gauges = new GaugeBank(specs);
        Span<AlertSpec> alerts = stackalloc AlertSpec[(int)RotorAlert.Count];
        alerts[(int)RotorAlert.PullUp] = new AlertSpec(AlertLevel.Warning, (byte)AlertCue.Critical, false, 1.6f);
        alerts[(int)RotorAlert.RotorRpm] = new AlertSpec(AlertLevel.Warning, (byte)AlertCue.Rotor);
        alerts[(int)RotorAlert.EngineFire] = new AlertSpec(AlertLevel.Warning, (byte)AlertCue.Critical);
        alerts[(int)RotorAlert.EngineFailure] = new AlertSpec(AlertLevel.Warning, (byte)AlertCue.Critical, true);
        alerts[(int)RotorAlert.Gearbox] = new AlertSpec(AlertLevel.Warning, (byte)AlertCue.Critical);
        alerts[(int)RotorAlert.VortexRing] = new AlertSpec(AlertLevel.Warning, (byte)AlertCue.Rotor);
        alerts[(int)RotorAlert.BladeClash] = new AlertSpec(AlertLevel.Warning, (byte)AlertCue.Rotor, false, 1.6f);
        alerts[(int)RotorAlert.Overtorque] = new AlertSpec(AlertLevel.Caution, 0, true);
        alerts[(int)RotorAlert.BladeStall] = new AlertSpec(AlertLevel.Caution);
        alerts[(int)RotorAlert.GearWarning] = new AlertSpec(AlertLevel.Caution, (byte)AlertCue.Gear, false, 4f);
        alerts[(int)RotorAlert.BingoFuel] = new AlertSpec(AlertLevel.Caution, (byte)AlertCue.Critical, false, 30f);
        alerts[(int)RotorAlert.HydraulicsLow] = new AlertSpec(AlertLevel.Caution);
        alerts[(int)RotorAlert.OnBattery] = new AlertSpec(AlertLevel.Caution);
        alerts[(int)RotorAlert.AutomationLost] = new AlertSpec(AlertLevel.Caution);
        alerts[(int)RotorAlert.GearFault] = new AlertSpec(AlertLevel.Caution, 0, true);
        alerts[(int)RotorAlert.OpticsFault] = new AlertSpec(AlertLevel.Caution);
        alerts[(int)RotorAlert.StoresFault] = new AlertSpec(AlertLevel.Caution);
        alerts[(int)RotorAlert.OverG] = new AlertSpec(AlertLevel.Caution, 0, true);
        alerts[(int)RotorAlert.GroundResonance] = new AlertSpec(AlertLevel.Caution, (byte)AlertCue.Rotor, false, 2f);
        alerts[(int)RotorAlert.OilLow] = new AlertSpec(AlertLevel.Caution);
        alerts[(int)RotorAlert.Hover] = new AlertSpec(AlertLevel.Advisory);
        alerts[(int)RotorAlert.Apu] = new AlertSpec(AlertLevel.Advisory);
        alerts[(int)RotorAlert.Overweight] = new AlertSpec(AlertLevel.Caution);
        Alerts = new AlertPanel(alerts);
        Displays = new CockpitDisplays(MfdPage.Weapons, MfdPage.Systems);
    }

    internal static Word AlertWord(RotorAlert alert) => alert switch
    {
        RotorAlert.PullUp => Word.PullUp, RotorAlert.RotorRpm => Word.RotorRpm, RotorAlert.EngineFire => Word.EngineFire,
        RotorAlert.EngineFailure => Word.EngineFailure, RotorAlert.Gearbox => Word.Gearbox, RotorAlert.VortexRing => Word.VortexRing,
        RotorAlert.BladeClash => Word.BladeClash, RotorAlert.Overtorque => Word.Overtorque, RotorAlert.BladeStall => Word.BladeStall,
        RotorAlert.GearWarning => Word.GearWarning, RotorAlert.BingoFuel => Word.BingoFuel, RotorAlert.HydraulicsLow => Word.HydraulicsLow,
        RotorAlert.OnBattery => Word.OnBattery, RotorAlert.AutomationLost => Word.AutomationLost, RotorAlert.GearFault => Word.GearFault,
        RotorAlert.OpticsFault => Word.OpticsFault, RotorAlert.StoresFault => Word.StoresFault, RotorAlert.OverG => Word.OverG,
        RotorAlert.GroundResonance => Word.GroundResonance, RotorAlert.OilLow => Word.OilLow, RotorAlert.Hover => Word.Hover,
        RotorAlert.Overweight => Word.Overweight, _ => Word.Apu
    };

    internal bool Powered => Inputs.ElectricalAvailable && Volts > 18f;
    internal Word GunWord => Inputs.GunFixed ? Word.FixedGuns : Word.Cannon;

    internal void Reset()
    {
        primed = false;
        Cabin.Reset();
        Alerts.Clear();
        Gauges.Forget();
        VoiceAlert = -1;
        for (int i = 0; i < Text.Length; i++) Text[i].Reset();
        foreach (Readout[] page in PageText) for (int i = 0; i < page.Length; i++) page[i].Reset();
    }

    internal void Advance(float dt, double clock)
    {
        Clock = clock;
        ref RotorcraftCockpitInputs i = ref Inputs;
        if (!(dt > 0f) || !float.IsFinite(dt)) dt = 0f;
        if (!primed)
        {
            primed = true;
            StandbyPitch = i.Pitch; StandbyBank = i.Bank; GyroSpin = i.ElectricalAvailable ? 1f : 0f;
            CompassHeading = i.Heading; CompassRate = 0f;
            Tot0 = TotTarget(i.Mode0, i.Ng0, i.Power0, i.TakeoffPower, i.Ambient, Health(VehicleModuleId.Engine));
            Tot1 = TotTarget(i.Mode1, i.Ng1, i.Power1, i.TakeoffPower, i.Ambient, Health(VehicleModuleId.SecondEngine));
            OilTemperature0 = OilTemperature1 = i.Running ? OilTempRunningC : i.Ambient;
            OilPressure0 = OilPressure(i.Ng0, i.Mode0, Health(VehicleModuleId.Engine));
            OilPressure1 = OilPressure(i.Ng1, i.Mode1, Health(VehicleModuleId.SecondEngine));
            Volts = BusTarget(in i);
            Power = Warmth = Powered ? 1f : 0f;
            GForce = 1f;
        }
        StepDerived(dt);
        Capture();
        Gauges.Step(dt, Powered);
        if (dt == 0f) Gauges.Snap();
        float powerTarget = Powered ? 1f : 0f;
        Power = Follow(Power, powerTarget, dt, powerTarget > Power ? CockpitTokens.PowerWarmSeconds : CockpitTokens.PowerFadeSeconds * .35f);
        Warmth = Follow(Warmth, powerTarget, dt, powerTarget > Warmth ? CockpitTokens.PowerWarmSeconds : CockpitTokens.PowerFadeSeconds);
        Shake = Math.Clamp(i.Vibration * .5f + (i.RotorShare > .2f ? .08f * i.RotorShare : 0f), 0f, 1.5f);
        Cabin.Step(in Stimulus, GForce, dt);
        Conditions = Evaluate(in i);
        Alerts.Update(Powered ? Conditions : 0ul, clock);
        if (VoiceAlert >= 0 && clock >= VoiceUntil) VoiceAlert = -1;
    }

    internal bool PeekVoice(out int alert)
    {
        alert = -1;
        return Powered && Alerts.NextVoice(Clock, out alert);
    }

    internal void Speak(int alert, float duration)
    {
        Alerts.Spoken(alert, Clock, duration);
        VoiceAlert = alert; VoiceUntil = Clock + MathF.Max(1.2f, duration);
    }

    internal bool TakeVoice(float duration, out int alert)
    {
        if (!PeekVoice(out alert)) return false;
        Speak(alert, duration);
        return true;
    }

    private void StepDerived(float dt)
    {
        ref RotorcraftCockpitInputs i = ref Inputs;
        if (dt > 0f && float.IsFinite(i.LoadFactor)) GForce = Follow(GForce, Math.Clamp(i.LoadFactor, -3f, 6f), dt, AccelerometerTau);
        float e0 = Health(VehicleModuleId.Engine), e1 = Health(VehicleModuleId.SecondEngine);
        Tot0 = Follow(Tot0, TotTarget(i.Mode0, i.Ng0, i.Power0, i.TakeoffPower, i.Ambient, e0), dt, Running(i.Mode0) ? TotTau : TotCoolTau);
        Tot1 = Follow(Tot1, TotTarget(i.Mode1, i.Ng1, i.Power1, i.TakeoffPower, i.Ambient, e1), dt, Running(i.Mode1) ? TotTau : TotCoolTau);
        OilPressure0 = Follow(OilPressure0, OilPressure(i.Ng0, i.Mode0, e0), dt, OilTau);
        OilPressure1 = Follow(OilPressure1, OilPressure(i.Ng1, i.Mode1, e1), dt, OilTau);
        OilTemperature0 = Follow(OilTemperature0, Running(i.Mode0) ? OilTempRunningC + 25f * Load(i.Power0, i.TakeoffPower) + 30f * (1f - e0) : i.Ambient, dt, OilTempTau);
        OilTemperature1 = Follow(OilTemperature1, Running(i.Mode1) ? OilTempRunningC + 25f * Load(i.Power1, i.TakeoffPower) + 30f * (1f - e1) : i.Ambient, dt, OilTempTau);
        Volts = Follow(Volts, BusTarget(in i), dt, .25f);
        GyroSpin = Follow(GyroSpin, i.ElectricalAvailable && Volts > 18f ? 1f : 0f, dt, i.ElectricalAvailable && Volts > 18f ? GyroSpinUpSeconds / 3f : GyroRunDownSeconds / 3f);
        if (GyroSpin >= GyroUsable)
        {
            float erect = GyroErectSeconds / MathF.Max(.05f, GyroSpin);
            StandbyPitch = Follow(StandbyPitch, i.Pitch, dt, erect * .1f);
            StandbyBank = StandbyBank + MathHelper.WrapAngle(i.Bank - StandbyBank) * (dt > 0f ? 1f - MathF.Exp(-dt / (erect * .1f)) : 1f);
        }
        else if (dt > 0f)
        {
            float tumble = (GyroUsable - GyroSpin) / GyroUsable;
            StandbyBank = MathHelper.WrapAngle(StandbyBank + tumble * .6f * dt);
            StandbyPitch = Math.Clamp(StandbyPitch + tumble * .25f * dt, -1.2f, 1.2f);
        }
        float compassOmega = MathF.Tau * .45f;
        float target = CompassHeading + MathHelper.WrapAngle(i.Heading - CompassHeading);
        SecondOrder.Step(ref CompassHeading, ref CompassRate, target, compassOmega, .35f, dt);
        CompassHeading = MathHelper.WrapAngle(CompassHeading);
        FlightPath = HudGeometry.FlightPath(i.Velocity, 1f);
        Drift = i.Sideslip;
    }

    private void Capture()
    {
        ref RotorcraftCockpitInputs i = ref Inputs;
        GaugeBank g = Gauges;
        g.Set((int)RotorGauge.Rotor, i.RotorShare * 100f);
        g.Set((int)RotorGauge.Ng0, i.Ng0 * 100f);
        g.Set((int)RotorGauge.Ng1, i.Engines > 1 ? i.Ng1 * 100f : float.NaN);
        g.Set((int)RotorGauge.Tot0, Tot0);
        g.Set((int)RotorGauge.Tot1, i.Engines > 1 ? Tot1 : float.NaN);
        g.Set((int)RotorGauge.Torque, i.Torque * 100f);
        g.Set((int)RotorGauge.OilPressure0, OilPressure0);
        g.Set((int)RotorGauge.OilPressure1, i.Engines > 1 ? OilPressure1 : float.NaN);
        g.Set((int)RotorGauge.OilTemperature0, OilTemperature0);
        g.Set((int)RotorGauge.OilTemperature1, i.Engines > 1 ? OilTemperature1 : float.NaN);
        g.Set((int)RotorGauge.Fuel, i.FuelKg);
        g.Set((int)RotorGauge.FuelFlow, i.FuelFlowKgPerSecond * 3600f);
        g.Set((int)RotorGauge.Hydraulics, Health(VehicleModuleId.Hydraulics) > 0f ? i.HydraulicPressure * NominalHydraulicMpa : 0f);
        g.Set((int)RotorGauge.Bus, Volts);
        g.Set((int)RotorGauge.Vertical, i.ClimbRate);
        g.Set((int)RotorGauge.Airspeed, i.Airspeed * 3.6f);
        g.Set((int)RotorGauge.Altitude, i.BaroAltitude);
        g.Set((int)RotorGauge.LoadFactor, GForce);
        g.Set((int)RotorGauge.RadarAltitude, Health(VehicleModuleId.Electrical) > 0f ? i.RadarAltitude : float.NaN);
    }

    private ulong Evaluate(in RotorcraftCockpitInputs i)
    {
        ulong c = 0;
        if ((i.Warnings & RotorcraftWarnings.SinkRate) != 0) c |= Bit(RotorAlert.PullUp);
        if ((i.Warnings & RotorcraftWarnings.LowRotor) != 0) c |= Bit(RotorAlert.RotorRpm);
        if (i.Burning) c |= Bit(RotorAlert.EngineFire);
        if ((i.Warnings & RotorcraftWarnings.EngineFailure) != 0) c |= Bit(RotorAlert.EngineFailure);
        if (Health(VehicleModuleId.Transmission) < .3f) c |= Bit(RotorAlert.Gearbox);
        if ((i.Warnings & RotorcraftWarnings.VortexRing) != 0) c |= Bit(RotorAlert.VortexRing);
        if (i.RotorShare >= RotorcraftImpactMath.ClashRotorShare && i.Separation > 0f && float.IsFinite(i.Clearance) && i.Clearance < i.Separation * ClearanceShare && !i.WeightOnWheels) c |= Bit(RotorAlert.BladeClash);
        if ((i.Warnings & RotorcraftWarnings.Overtorque) != 0) c |= Bit(RotorAlert.Overtorque);
        if ((i.Warnings & RotorcraftWarnings.BladeStall) != 0) c |= Bit(RotorAlert.BladeStall);
        if ((i.Warnings & RotorcraftWarnings.GearUp) != 0) c |= Bit(RotorAlert.GearWarning);
        float share = i.FuelCapacityKg > 0f ? i.FuelKg / i.FuelCapacityKg : 1f;
        if (share < BingoShare) c |= Bit(RotorAlert.BingoFuel);
        if (i.Running && i.HydraulicPressure < .6f || Health(VehicleModuleId.Hydraulics) < .25f) c |= Bit(RotorAlert.HydraulicsLow);
        if (i.ElectricalAvailable && Volts < 26f) c |= Bit(RotorAlert.OnBattery);
        if (!i.AutomationAvailable) c |= Bit(RotorAlert.AutomationLost);
        if (i.GearFaults != GearFault.None) c |= Bit(RotorAlert.GearFault);
        if (i.SensorHealth < .25f) c |= Bit(RotorAlert.OpticsFault);
        if (!i.StoresOperable) c |= Bit(RotorAlert.StoresFault);
        if (i.LoadLimit > 0f && GForce > i.LoadLimit * OverGShare) c |= Bit(RotorAlert.OverG);
        if (i.Resonance > .25f) c |= Bit(RotorAlert.GroundResonance);
        if (Running(i.Mode0) && OilPressure0 < 2f || i.Engines > 1 && Running(i.Mode1) && OilPressure1 < 2f) c |= Bit(RotorAlert.OilLow);
        if (i.Hover && !i.WeightOnWheels) c |= Bit(RotorAlert.Hover);
        if (i.AuxiliaryRunning) c |= Bit(RotorAlert.Apu);
        if (i.MaximumTakeoffMassKg > 0f && i.GrossMassKg > i.MaximumTakeoffMassKg) c |= Bit(RotorAlert.Overweight);
        return c;
    }

    internal float Health(VehicleModuleId module) => Inputs.Modules?.Health(module) ?? 1f;

    internal static ulong Bit(RotorAlert alert) => 1ul << (int)alert;

    internal static bool Running(TurboshaftMode mode) => mode is TurboshaftMode.Running or TurboshaftMode.LightOff;

    private static float Load(float power, float takeoff) => takeoff > 0f ? Math.Clamp(power / takeoff, 0f, 1.3f) : 0f;

    internal static float TotTarget(TurboshaftMode mode, float ng, float power, float takeoff, float ambient, float health) => mode switch
    {
        TurboshaftMode.LightOff => TotLightOffPeakC,
        TurboshaftMode.Running => TotIdleC + TotRiseC * Load(power, takeoff) + 120f * (1f - Math.Clamp(health, 0f, 1f)),
        TurboshaftMode.Cranking => ambient + 40f * Math.Clamp(ng, 0f, 1f),
        _ => ambient
    };

    internal static float OilPressure(float ng, TurboshaftMode mode, float health)
    {
        if (mode is TurboshaftMode.Off or TurboshaftMode.Failed && ng < .05f) return 0f;
        float n = Math.Clamp(ng, 0f, 1.1f);
        float scale = OilPressureIdle / (.6f * .6f);
        return MathF.Min(OilPressureFull, scale * n * n) * (.3f + .7f * Math.Clamp(health, 0f, 1f));
    }

    internal static float BusTarget(in RotorcraftCockpitInputs i)
    {
        if (!i.ElectricalAvailable) return 0f;
        bool generator = i.AuxiliaryRunning || i.Running && i.RotorShare > .5f;
        return generator ? GeneratorVolts : BatteryVolts;
    }

    internal static float Follow(float value, float target, float dt, float tau)
    {
        if (!float.IsFinite(target)) return value;
        if (!float.IsFinite(value) || !(tau > 0f)) return target;
        if (!(dt > 0f)) return value;
        return target + (value - target) * MathF.Exp(-dt / tau);
    }

    internal float EnduranceSeconds => Inputs.FuelFlowKgPerSecond > 1e-4f ? Inputs.FuelKg / Inputs.FuelFlowKgPerSecond : float.NaN;

    internal float RangeMetres(float groundSpeed) => EnduranceSeconds * MathF.Max(0f, groundSpeed);

    internal WeaponWindow Window => WeaponWindowRules.Of(in Inputs);
}

internal enum WeaponWindow : byte { NoTarget, TooClose, InRange, TooFar, Blocked, Empty }

internal static class WeaponWindowRules
{
    internal static WeaponWindow Of(in RotorcraftCockpitInputs i)
    {
        int left = i.Selected switch { StoreSelection.Missiles => i.MissilesLeft, StoreSelection.Rockets => i.RocketsLeft, _ => i.GunReady + i.GunReserve };
        if (left <= 0) return WeaponWindow.Empty;
        if (!i.StoresOperable && i.Selected != StoreSelection.Cannon || i.Selected != StoreSelection.Cannon && !i.InPlane || i.Selected == StoreSelection.Cannon && !i.GunAligned)
            return WeaponWindow.Blocked;
        if (i.Selected == StoreSelection.Missiles && !i.TargetKnown || !float.IsFinite(i.TargetRange)) return WeaponWindow.NoTarget;
        float minimum = i.Selected == StoreSelection.Missiles ? i.MissileMinRange : 0f;
        float maximum = i.Selected switch { StoreSelection.Missiles => i.MissileMaxRange, StoreSelection.Rockets => i.RocketMaxRange, _ => i.GunRange };
        if (i.TargetRange < minimum) return WeaponWindow.TooClose;
        if (maximum > 0f && i.TargetRange > maximum) return WeaponWindow.TooFar;
        return i.Selected == StoreSelection.Missiles && !i.MissileLaunchAligned ? WeaponWindow.Blocked : WeaponWindow.InRange;
    }
}
