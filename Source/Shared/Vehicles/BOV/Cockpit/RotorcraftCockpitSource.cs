using System;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Cockpit;

internal readonly struct RotorcraftWorldReading
{
    internal readonly Vector2 Velocity;
    internal readonly float RadarAltitude, BaroAltitude, FuelShare, Ambient;
    internal readonly bool Burning;
    internal readonly VehicleModuleState Modules;
    internal readonly Combat.SensorSuite Sensors;

    internal RotorcraftWorldReading(Vector2 velocity, float radarAltitude, float baroAltitude, float fuelShare, bool burning, VehicleModuleState modules,
        float ambient = 15f, Combat.SensorSuite sensors = null)
    {
        Velocity = velocity; RadarAltitude = radarAltitude; BaroAltitude = baroAltitude; FuelShare = fuelShare; Burning = burning; Modules = modules; Ambient = ambient;
        Sensors = sensors;
    }
}

internal static class RotorcraftCockpitSource
{
    internal static void Read(RotorcraftRuntime runtime, in RotorcraftWorldReading world, ref RotorcraftCockpitInputs i, RotorcraftCockpitModel model)
    {
        RotorcraftSpec spec = runtime.Spec;
        ref readonly RotorcraftState state = ref runtime.State;
        float fuelShare = float.IsFinite(world.FuelShare) ? Math.Clamp(world.FuelShare, 0f, 1f) : 0f;
        var instruments = new RotorcraftInstruments(in state, spec, in runtime.Report, world.Velocity, world.RadarAltitude, fuelShare, runtime.Control.Lever);
        Attitude attitude = state.Attitude;
        i.Velocity = world.Velocity;
        i.Up = attitude.Up;
        i.Pitch = instruments.Pitch; i.Bank = instruments.Bank; i.Heading = instruments.Heading;
        var velocity3 = new Vector3(world.Velocity, 0f);
        float along = Vector3.Dot(velocity3, attitude.Forward), side = Vector3.Dot(velocity3, attitude.Left);
        i.Sideslip = world.Velocity.LengthSquared() > 1f ? MathF.Atan2(side, MathF.Max(MathF.Abs(along), 1e-3f)) : 0f;
        i.Airspeed = instruments.Airspeed; i.ClimbRate = instruments.ClimbRate; i.RadarAltitude = instruments.RadarAltitude; i.BaroAltitude = world.BaroAltitude;
        i.NeverExceed = spec.Airframe.NeverExceedSpeed; i.LoadLimit = spec.Airframe.LoadFactorLimit; i.LoadFactor = runtime.Accelerometer.LoadFactor;
        i.RotorShare = instruments.Rotor; i.Torque = instruments.Torque; i.Ng0 = instruments.GasGenerator0; i.Ng1 = instruments.GasGenerator1;
        i.Power0 = state.Power.Engine0.Power; i.Power1 = state.Power.Engine1.Power; i.TakeoffPower = spec.Engines.TakeoffPowerWatts; i.Collective = instruments.Collective;
        i.Mode0 = state.Power.Engine0.Mode; i.Mode1 = state.Power.Engine1.Mode; i.Engines = spec.Engines.Count;
        i.FuelCapacityKg = spec.Airframe.FuelMassKg; i.FuelKg = fuelShare * spec.Airframe.FuelMassKg;
        i.GrossMassKg = runtime.Mass.Mass; i.MaximumTakeoffMassKg = spec.Airframe.MaximumTakeoffMassKg;
        i.Arrangement = spec.Rotor.Arrangement;
        i.SecondaryRpm = spec.TailRotor == null ? 0f : state.Power.RotorSpeed * spec.TailRotor.DriveRatio * (60f / MathF.Tau);
        float shaft = MathF.Max(0f, state.Power.Engine0.Power) + MathF.Max(0f, state.Power.Engine1.Power);
        i.FuelFlowKgPerSecond = (state.Power.Engine0.Mode is TurboshaftMode.Off or TurboshaftMode.Failed) && (state.Power.Engine1.Mode is TurboshaftMode.Off or TurboshaftMode.Failed)
            ? 0f : shaft * spec.Engines.SpecificFuelKgPerJoule;
        i.Clearance = runtime.Report.Coaxial.Clearance; i.Separation = spec.Rotor.Separation; i.Resonance = instruments.Resonance;
        i.Vibration = runtime.Report.Vibration.Length(); i.RotorPhase = runtime.RotorPhase; i.VortexRing = state.Flow.VortexRing; i.Stall = state.Flow.StallFraction;
        i.HydraulicPressure = instruments.GearPressure; i.GearExtension = instruments.Gear; i.GearLights = instruments.GearLights; i.GearLegs = spec.Gear.Length;
        i.GearFaults = instruments.GearFaults; i.GearSelector = state.Gear.Selector; i.GearRetractable = spec.RetractableGear; i.EmergencyGearUsed = state.Gear.EmergencyUsed;
        i.WeightOnWheels = runtime.Report.WeightOnWheels;
        i.Hover = runtime.Control.Hovering; i.Augmented = !runtime.Input.Unaugmented; i.AutomationAvailable = runtime.AutomationAvailable;
        i.AuxiliaryRunning = state.Power.AuxiliaryRunning; i.Burning = world.Burning; i.Running = instruments.Running;
        i.Modules = world.Modules;
        i.ElectricalAvailable = world.Modules == null || world.Modules.Condition(VehicleModuleId.Electrical) < VehicleModuleCondition.Disabled;
        i.Warnings = instruments.Warnings;
        i.UpperBlades = runtime.UpperBlades; i.LowerBlades = runtime.LowerBlades; i.FullBlades = RotorBlades.Full(spec.Rotor.Blades);
        i.FullSecondaryBlades = RotorBlades.Full(spec.TailRotor?.Rotor.Blades ?? spec.Rotor.Blades);
        i.LostSections = runtime.LostSections;
        StoresSpec stores = spec.Stores;
        i.Selected = runtime.Stores.DisplayedSelection;
        i.SalvoSize = AircraftStores.DisplayedSalvoSize(stores, runtime.Stores);
        i.RocketsLeft = AircraftStores.Remaining(stores, runtime.Stores, StoreKind.Rockets);
        i.MissilesLeft = AircraftStores.Remaining(stores, runtime.Stores, StoreKind.Missiles);
        i.MissileCooldown = runtime.Stores.MissileCooldown;
        i.Flares = runtime.Countermeasures.Flares; i.Chaff = runtime.Countermeasures.Chaff;
        i.FlareCapacity = spec.Countermeasures.Flares; i.ChaffCapacity = spec.Countermeasures.Chaff;
        i.CountermeasuresOperable = i.ElectricalAvailable && !runtime.Ejected &&
            (world.Modules == null || world.Modules.Condition(VehicleModuleId.Stores) < VehicleModuleCondition.Disabled);
        i.StoresOperable = world.Modules == null || world.Modules.Condition(VehicleModuleId.Stores) < VehicleModuleCondition.Disabled;
        i.InPlane = AircraftStores.InPlane(attitude.Forward);
        Combat.SensorSuite sensors = world.Sensors;
        if (sensors?.Spec.Sight is { } sight)
        {
            i.SensorYaw = sensors.Sight.Yaw; i.SensorElevation = sensors.Sight.Elevation; i.TargetKnown = sensors.Track.Locked;
            i.LockPhase = sensors.Track.Phase; i.LockFailure = sensors.Track.Loss;
            i.LockProgress = sensors.Spec.Tracker is { } tracker ? sensors.Track.LockAge / tracker.LockSeconds : 0f;
            i.SensorAzimuthLimit = sight.Azimuth; i.SensorElevationLimit = sight.Elevation; i.SensorDepressionLimit = sight.Depression;
        }
        i.Ambient = world.Ambient;
        ref CabinStimulus cabin = ref model.Stimulus;
        cabin.Vibration = runtime.Report.Vibration; cabin.RotorSpeed = state.Power.RotorSpeed; cabin.BladePassages = spec.Rotor.BladePassagesPerRevolution;
        cabin.Airspeed = instruments.Airspeed;
        cabin.StationHealth = world.Modules?.Health(model.Station switch { CockpitStation.Pilot => VehicleModuleId.Driver, CockpitStation.Engineer => VehicleModuleId.Troops, _ => VehicleModuleId.Gunner }) ?? 1f;
        model.StationCount = Math.Min(stores.Stations.Length, model.Stations.Length);
        string rockets = null, missiles = null;
        for (int s = 0; s < model.StationCount; s++)
        {
            ref readonly StoreStation station = ref stores.Stations[s];
            StoreType type = station.Type;
            model.Stations[s] = station.Loaded
                ? new StationReadout(model.Russian ? type.NameRu : type.Name, type.Kind, runtime.Stores.Rounds[s], type.Rounds, true, station.Side)
                : new StationReadout(null, StoreKind.Rockets, 0, 0, false, station.Side);
            if (!station.Loaded) continue;
            if (type.Kind == StoreKind.Rockets) rockets ??= model.Russian ? type.NameRu : type.Name;
            else missiles ??= model.Russian ? type.NameRu : type.Name;
        }
        i.RocketName = rockets; i.MissileName = missiles;
    }
}
