using System;
using Barotrauma;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleSensorSystem
{
    internal sealed class Horizon(Item vehicle) : IRadarHorizon
    {
        private readonly VehicleLaserQuery query = new(vehicle, hitCharacters: true);
        private int budget;

        internal void Begin(int rays) => budget = rays;

        public RadarVisibility Visibility(Vector2 from, in TargetSignature target)
        {
            if (budget <= 0) return RadarVisibility.Deferred;
            budget--;
            Vector2 delta = target.Position - from;
            float length = delta.Length();
            if (!(length > .01f) || !query.Measure(from, delta / length, length, out _, out Fixture hit)) return RadarVisibility.Clear;
            return target.Entity != 0 && VehicleOpticalTracking.EntityOf(hit)?.ID == target.Entity ? RadarVisibility.Clear : RadarVisibility.Blocked;
        }

        public float Altitude(Vector2 point) => (point.Y - ConvertUnits.ToSimUnits(Level.Loaded?.BottomPos ?? 0f)) / VehicleWorldScale.Range;
    }

    private const int RaysPerRadarStep = 6;

    internal static void StepAll(float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt)) return;
        bool authoritative = GameMain.NetworkMember == null || GameMain.NetworkMember.IsServer;
        int slots = Plugin.VehicleSlotCount;
        for (int i = 0; i < slots; i++)
        {
            if (Plugin.VehicleAt(i) is not { Removed: false, body: not null } vehicle || vehicle.GetComponent<VostokVehicleComponent>() is not { } tracked) continue;
            SensorSuite suite = tracked.Sensors;
            if (!suite.Spec.Any) continue;
            if (authoritative) Step(vehicle, tracked, suite, dt);
            else if (LocalOperator(vehicle)) Predict(vehicle, tracked, suite, dt);
        }
    }

    internal static bool LocalOperator(Item vehicle) =>
        Character.Controlled is { IsDead: false } local && VostokVehicleRiderComponent.WeaponOperator(vehicle) == local;

    internal static void Refresh(Item vehicle, VostokVehicleComponent tracked, SensorSuite suite)
    {
        VehicleModuleState modules = tracked.Modules;
        bool powered = Supply(vehicle, tracked, out float electrical);
        if (suite.Powered != powered) { suite.Powered = powered; suite.Revision++; }
        suite.SightHealth = suite.Spec.Sight != null && powered ? MathF.Min(modules.Health(suite.Spec.SightModule), electrical) : 0f;
        suite.RadarHealth = suite.Spec.Radar != null && powered ? MathF.Min(modules.Health(suite.Spec.RadarModule), electrical) : 0f;
        suite.WarningHealth = suite.Spec.Warning != null && powered ? MathF.Min(modules.Health(suite.Spec.WarningModule), electrical) : 0f;
    }

    internal static bool Supply(Item vehicle, VostokVehicleComponent tracked, out float electrical)
    {
        VehicleModuleState modules = tracked.Modules;
        electrical = modules.Condition(VehicleModuleId.Electrical) >= VehicleModuleCondition.Disabled ? 0f : modules.Health(VehicleModuleId.Electrical);
        return vehicle.Condition > 0f && electrical > 0f && Supplied(vehicle, tracked, modules);
    }

    private static bool Supplied(Item vehicle, VostokVehicleComponent tracked, VehicleModuleState modules)
    {
        if (tracked.Rotor is { } rotor) return rotor.State.Power.AnyRunning || rotor.State.Power.AuxiliaryRunning;
        if (tracked.Ignition.State == VehicleIgnitionState.Running && modules.Condition(VehicleModuleId.Engine) < VehicleModuleCondition.Disabled) return true;
        return tracked.Spec.Geometry.Equips(VehicleModuleId.PowerUnit) && modules.Condition(VehicleModuleId.PowerUnit) < VehicleModuleCondition.Disabled;
    }

    private static void Step(Item vehicle, VostokVehicleComponent tracked, SensorSuite suite, float dt)
    {
        Refresh(vehicle, tracked, suite);
        if (suite.Spec.Sight is { } sight)
        {
            Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.SightMount);
            if (suite.Track.Active || suite.CuedTrack != 0) (tracked.OpticalTracking ??= new VehicleOpticalTracking(vehicle)).Step(tracked, dt);
            StabilizedSight.Step(sight, ref suite.Sight, in attitude, VehicleSensorFrames.Rate(vehicle, tracked), suite.SightHealth, dt);
        }
        float scale = VehicleWorldScale.Range;
        if (suite.Spec.Radar is { } radar)
        {
            Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.RadarMount);
            float boresight = MathF.Atan2(attitude.Forward.Y, attitude.Forward.X);
            Horizon horizon = tracked.SensorHorizon ??= new Horizon(vehicle);
            horizon.Begin(RaysPerRadarStep);
            uint before = suite.Radar.Revision;
            Vector2 origin = VehicleSensorFrames.Sim(vehicle, tracked, radar.Mount, suite.Spec.RadarMount);
            SearchRadar.Step(radar, suite.Radar, origin, boresight, VehicleCombatWorld.Targets,
                horizon, vehicle.ID, suite.RadarHealth, suite.Powered && suite.RadarEnabled, scale, dt,
                VehicleSensorFrames.Velocity(vehicle, tracked, origin, radar.Mount, suite.Spec.RadarMount));
            if (suite.Radar.Revision != before) suite.Revision++;
        }
        if (suite.Spec.Warning is { } warning && vehicle.body?.FarseerBody is { } body)
        {
            Horizon horizon = tracked.SensorHorizon ??= new Horizon(vehicle);
            horizon.Begin(WarningState.Capacity);
            uint before = suite.Warnings.Revision;
            ThreatWarning.Step(warning, suite.Warnings, vehicle.ID, ConvertUnits.ToSimUnits(vehicle.WorldPosition), body.LinearVelocity + (vehicle.Submarine?.Velocity ?? Vector2.Zero),
                VehicleCombatWorld.Targets, suite.WarningHealth, suite.Powered, scale, dt, horizon, VehicleCombatWorld.Smoke, VehicleCombatWorld.Weather);
            if (suite.Warnings.Revision != before) suite.Revision++;
        }
        Emit(vehicle, tracked, suite);
    }

    private static void Predict(Item vehicle, VostokVehicleComponent tracked, SensorSuite suite, float dt)
    {
        if (suite.Spec.Sight is not { } sight) return;
        Refresh(vehicle, tracked, suite);
        Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.SightMount);
        if (suite.Track.Active) StabilizedSight.Command(ref suite.Sight, MathHelper.WrapAngle(suite.Track.Angle + suite.Track.Rate * dt), suite.Track.Rate);
        StabilizedSight.Step(sight, ref suite.Sight, in attitude, VehicleSensorFrames.Rate(vehicle, tracked), suite.SightHealth, dt);
    }

    private static void Emit(Item vehicle, VostokVehicleComponent tracked, SensorSuite suite)
    {
        EmitterFlags emitting = EmitterFlags.None;
        uint target = 0;
        if (suite.Powered && suite.RadarEnabled && suite.RadarHealth > .25f && suite.Radar.Emitting) emitting |= EmitterFlags.RadarSearch;
        if (suite.Powered && suite.SightHealth >= .25f && suite.BeamHolders > 0) { emitting |= EmitterFlags.LaserBeam; target = suite.Track.Active ? suite.Track.TargetId : 0u; }
        if(suite.Powered && suite.SightHealth >= .25f && suite.DesignatorHolders>0 && suite.Spec.Sight is {DesignatorRange:>0})
        {emitting|=EmitterFlags.LaserDesignate;target=suite.Track.Active ? suite.Track.TargetId : 0u;}
        if (emitting == suite.Emitting && target == suite.EmitterTarget) return;
        suite.Emitting = emitting; suite.EmitterTarget = target; suite.Revision++;
    }

    internal static void Publish(Item vehicle, VostokVehicleComponent tracked, SignatureField field)
    {
        SensorSuite suite = tracked.Sensors;
        Refresh(vehicle, tracked, suite);
        Emit(vehicle,tracked,suite);
        if (!suite.Powered) return;
        if (suite.Radar.Emitting && suite.RadarEnabled && suite.RadarHealth > .25f && suite.Spec.Radar is { } radar)
        {
            Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.RadarMount);
            field.Add(new TargetSignature
            {
                Handle = 0x30000u | vehicle.ID, Entity = vehicle.ID, Generation = Plugin.VehicleGeneration(vehicle.ID), Kind = SignatureKind.Emitter,
                Position = VehicleSensorFrames.Sim(vehicle, tracked, radar.Mount, suite.Spec.RadarMount), Emitters = EmitterFlags.RadarSearch,
                EmitterBearing = MathHelper.WrapAngle(MathF.Atan2(attitude.Forward.Y, attitude.Forward.X) + suite.Radar.Antenna),
                EmitterBeam = radar.Beam * .5f, EmitterReach = radar.Range * 1.5f
            });
        }
        EmitterFlags laser = suite.Emitting & (EmitterFlags.LaserBeam | EmitterFlags.LaserRange | EmitterFlags.LaserDesignate);
        if (suite.SightHealth > .25f && suite.Spec.Sight is { } sight && laser != EmitterFlags.None)
        {
            Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.SightMount);
            field.Add(new TargetSignature
            {
                Handle = 0x40000u | vehicle.ID, Entity = vehicle.ID, Generation = Plugin.VehicleGeneration(vehicle.ID), Kind = SignatureKind.Emitter,
                Position = VehicleSensorFrames.Sim(vehicle, tracked, sight.Mount, suite.Spec.SightMount), Emitters = laser, EmitterTarget = suite.EmitterTarget,
                EmitterBearing = suite.Sight.WorldAngle(in attitude), EmitterBeam = .002f,
                EmitterReach = MathF.Max(sight.BeamRange,MathF.Max(sight.LaserRange,sight.DesignatorRange))
            });
        }
    }
}
