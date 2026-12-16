using System;
using Barotrauma;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleOpticalTracking
{
    internal const float VisibilitySeconds = .05f, SurfaceContrast = .3f;
    private readonly Item vehicle;
    private readonly VehicleLaserQuery laser;
    private Fixture surface;
    private Entity target;
    private Character owner;
    private Vector2 localPoint;
    private float visibilityClock;
    private bool visible;
    private float cueAge;

    internal VehicleOpticalTracking(Item vehicle) { this.vehicle = vehicle; laser = new(vehicle, hitCharacters: true); }

    internal bool Engage(VostokVehicleComponent tracked, Character operatorCharacter, uint expected = 0, ulong generation = 0)
    {
        SensorSuite suite = tracked.Sensors;
        if (suite.Spec.Sight is not { } sight || suite.Spec.Tracker == null) return false;
        Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.SightMount);
        Vector3 line = suite.Sight.Direction(in attitude);
        if (!suite.Sight.InPlane(in attitude)) { if (expected == 0) Release(tracked, TrackLoss.OutOfArc); return false; }
        Vector2 origin = VehicleSensorFrames.Sim(vehicle, tracked, sight.Mount, suite.Spec.SightMount);
        Vector2 direction = Vector2.Normalize(new Vector2(line.X, line.Y));
        if (suite.SightHealth < .25f || !laser.Measure(origin, direction, sight.Range * VehicleWorldScale.Range, out Vector2 point, out Fixture hit))
        { if (expected == 0) Release(tracked, TrackLoss.NoContrast); return false; }
        Entity observed = EntityOf(hit);
        if (expected != 0)
        {
            int index = VehicleCombatWorld.Targets.Find(expected);
            if (index < 0 || VehicleCombatWorld.Targets[index].Generation != generation || observed?.ID != VehicleCombatWorld.Targets[index].Entity) return false;
        }
        Submarine frame = VehicleLaserQuery.WorldFrame(hit);
        TrackMeasurement measurement = Measure(tracked, sight, origin, point, VelocityOf(hit, point - (frame?.SimPosition ?? Vector2.Zero), frame), observed);
        if (measurement.Contrast < suite.Spec.Tracker.MinimumContrast) { if (expected == 0) Release(tracked, TrackLoss.NoContrast); return false; }
        surface = hit; target = observed; owner = operatorCharacter;
        localPoint = hit.Body.GetLocalPoint(point - (frame?.SimPosition ?? Vector2.Zero));
        visibilityClock = 0f; visible = true;
        OpticalTracker.Engage(ref suite.Track, in measurement, target?.ID ?? 0);
        suite.CuedTrack = 0; cueAge = 0f;
        suite.Revision++;
        return true;
    }

    internal bool Cue(VostokVehicleComponent tracked, Character operatorCharacter)
    {
        SensorSuite suite = tracked.Sensors;
        if (!(suite.Spec.CueSeconds > 0f) || !suite.Powered || suite.RadarHealth <= .25f || suite.SightHealth <= .25f || !suite.Radar.Emitting) return false;
        SightSpec sight = suite.Spec.Sight;
        Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.SightMount);
        Vector2 origin = VehicleSensorFrames.Sim(vehicle, tracked, sight.Mount, suite.Spec.SightMount);
        int index = RadarCue.Select(suite.Radar, origin, suite.Sight.WorldAngle(in attitude), sight.FieldOfView / MathF.Max(1f, suite.Sight.Zoom) * .5f);
        if (index < 0) return false;
        Release(tracked, TrackLoss.None);
        suite.CuedTrack = suite.Radar.Tracks[index].Id; owner = operatorCharacter; cueAge = 0f;
        return true;
    }

    private void StepCue(VostokVehicleComponent tracked, float dt)
    {
        SensorSuite suite = tracked.Sensors;
        if (!suite.Powered || suite.SightHealth <= .25f || suite.RadarHealth <= .25f || !suite.Radar.Emitting)
        { Release(tracked, TrackLoss.Damaged); return; }
        if (owner is not { Removed: false, IsDead: false, IsIncapacitated: false } || VostokVehicleRiderComponent.WeaponOperator(vehicle) != owner)
        { Release(tracked, TrackLoss.OperatorLost); return; }
        int index = suite.Radar.Find(suite.CuedTrack);
        cueAge += dt;
        if (index < 0 || suite.Radar.Tracks[index].Status == RadarTrackStatus.Tentative)
        { Release(tracked, TrackLoss.TargetRemoved); return; }
        if (cueAge >= suite.Spec.CueSeconds) { Release(tracked, TrackLoss.NoContrast); return; }
        ref readonly RadarTrack track = ref suite.Radar.Tracks[index];
        SightSpec sight = suite.Spec.Sight;
        Vector2 origin = VehicleSensorFrames.Sim(vehicle, tracked, sight.Mount, suite.Spec.SightMount);
        float command = RadarCue.SearchAngle(in track, origin, cueAge, suite.Spec.CueScanSeconds, suite.Spec.Radar.AngleNoise);
        Vector2 velocity = VehicleSensorFrames.Velocity(vehicle, tracked, origin, sight.Mount, suite.Spec.SightMount);
        StabilizedSight.Command(ref suite.Sight, command, RadarCue.LineRate(in track, origin, velocity));
        visibilityClock -= dt;
        Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.SightMount);
        float error = MathF.Abs(MathHelper.WrapAngle(command - suite.Sight.WorldAngle(in attitude)));
        if (visibilityClock > 0f || error > OpticalTracker.GateRadians(suite.Spec.Tracker, sight, suite.Sight.Zoom)) return;
        visibilityClock = VisibilitySeconds;
        Engage(tracked, owner, track.Target, track.Generation);
    }

    internal bool Target(VostokVehicleComponent tracked, out Vector2 point)
    {
        point = default;
        SensorSuite suite = tracked.Sensors;
        if (suite.Track.Active) { point = suite.Track.Position; return true; }
        if (suite.Spec.Sight is not { } sight || suite.SightHealth < .25f || !(sight.LaserRange > 0f)) return false;
        Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.SightMount);
        if (!suite.Sight.InPlane(in attitude)) return false;
        Vector3 line = suite.Sight.Direction(in attitude);
        Vector2 origin = VehicleSensorFrames.Sim(vehicle, tracked, sight.Mount, suite.Spec.SightMount);
        return laser.Measure(origin, Vector2.Normalize(new Vector2(line.X, line.Y)), sight.LaserRange * VehicleWorldScale.Range, out point, out _);
    }

    internal void Step(VostokVehicleComponent tracked, float dt)
    {
        SensorSuite suite = tracked.Sensors;
        if (suite.CuedTrack != 0 && !suite.Track.Active) { StepCue(tracked, dt); return; }
        if (!suite.Track.Active || suite.Spec.Sight is not { } sight || suite.Spec.Tracker is not { } spec) { surface = null; target = null; owner = null; return; }
        TrackMeasurement measurement = Observe(tracked, sight, dt);
        TrackPhase before = suite.Track.Phase;
        OpticalTracker.Step(spec, sight, ref suite.Track, in measurement, suite.Sight.Zoom, dt);
        if (suite.Track.Phase != before) suite.Revision++;
        if (!suite.Track.Active) { surface = null; target = null; owner = null; return; }
        StabilizedSight.Command(ref suite.Sight, suite.Track.Angle, suite.Track.Rate);
    }

    internal void Release(VostokVehicleComponent tracked, TrackLoss loss)
    {
        OpticalTracker.Release(ref tracked.Sensors.Track, loss);
        tracked.Sensors.CuedTrack = 0; cueAge = 0f;
        surface = null; target = null; owner = null; visible = false; visibilityClock = 0f;
        tracked.Sensors.Revision++;
    }

    private TrackMeasurement Observe(VostokVehicleComponent tracked, SightSpec sight, float dt)
    {
        if (owner is not { Removed: false, IsDead: false, IsIncapacitated: false } || VostokVehicleRiderComponent.WeaponOperator(vehicle) != owner ||
            vehicle is not { Removed: false, Condition: > 0f, body: { Enabled: true } })
            return new TrackMeasurement { Fault = TrackLoss.OperatorLost };
        if (tracked.Sensors.SightHealth < .25f || !tracked.Sensors.Powered) return new TrackMeasurement { Fault = TrackLoss.Damaged };
        if (surface?.Body is not { Enabled: true } body || body.World != GameMain.World || !body.FixtureList.Contains(surface) ||
            target is { Removed: true } || target != null && !ReferenceEquals(Entity.FindEntityByID(target.ID), target))
            return new TrackMeasurement { Fault = TrackLoss.TargetRemoved };
        Submarine frame = VehicleLaserQuery.WorldFrame(surface);
        Vector2 local = body.GetWorldPoint(localPoint);
        Vector2 point = local + (frame?.SimPosition ?? Vector2.Zero);
        Vector2 origin = VehicleSensorFrames.Sim(vehicle, tracked, sight.Mount, tracked.Sensors.Spec.SightMount);
        float range = Vector2.Distance(origin, point);
        if (range > sight.Range * VehicleWorldScale.Range) return new TrackMeasurement { Fault = TrackLoss.OutOfRange };
        Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, tracked.Sensors.Spec.SightMount);
        Vector2 delta = point - origin;
        float angle = MathF.Atan2(delta.Y, delta.X);
        StabilizedSight.Gimbal(sight, in attitude, angle, out float yaw, out float elevation);
        Vector3 body3 = attitude.ToBody(new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0f));
        float trueYaw = MathF.Atan2(-body3.Z, body3.X), trueElevation = MathF.Atan2(body3.Y, MathF.Sqrt(body3.X * body3.X + body3.Z * body3.Z));
        if (MathF.Abs(trueYaw - yaw) > .001f || MathF.Abs(trueElevation - elevation) > .001f) return new TrackMeasurement { Fault = TrackLoss.OutOfArc };
        visibilityClock -= dt;
        if (visibilityClock <= 0f)
        {
            visibilityClock = VisibilitySeconds;
            float distance = delta.Length();
            visible = distance > .01f && laser.Measure(origin, delta / distance, distance + .05f, out _, out Fixture hit) &&
                (ReferenceEquals(hit, surface) || target != null && ReferenceEquals(EntityOf(hit), target));
        }
        if (!visible) return new TrackMeasurement { Fault = TrackLoss.Occluded };
        return Measure(tracked, sight, origin, point, VelocityOf(surface, local, frame), target);
    }

    private TrackMeasurement Measure(VostokVehicleComponent tracked, SightSpec sight, Vector2 origin, Vector2 point, Vector2 velocity, Entity observed)
    {
        Vector2 delta = point - origin;
        float scale = VehicleWorldScale.Range;
        float rangeMetres = delta.Length() / scale;
        float chord = Seekers.SmokeChord(origin, point, VehicleCombatWorld.Smoke) / scale;
        SensorBand band = sight.Thermal ? SensorBand.ThermalInfrared : SensorBand.Visible;
        float transmission = CombatPhysics.Transmission(band, rangeMetres, chord, VehicleCombatWorld.Weather);
        float signature = observed != null && VehicleCombatWorld.Targets.Find(observed.ID) is var index and >= 0 ? VehicleCombatWorld.Targets[index].Contrast : SurfaceContrast;
        float contrast = OpticalTracker.Contrast(signature, rangeMetres, sight.Visibility, transmission, tracked.Sensors.SightHealth);
        return new TrackMeasurement { Valid = true, Angle = MathF.Atan2(delta.Y, delta.X), Range = rangeMetres, Contrast = contrast, Position = point, Velocity = velocity,
            ObservedDestroyed = observed is Character { IsDead: true } or Item { Condition: <= 0f } };
    }

    private static Vector2 VelocityOf(Fixture fixture, Vector2 framePoint, Submarine frame) =>
        fixture.Body.GetLinearVelocityFromWorldPoint(framePoint) + (frame?.Velocity ?? Vector2.Zero);

    private static object OwnerOf(Fixture fixture) => fixture.Body.UserData is PhysicsBody body ? body.UserData : fixture.Body.UserData;
    internal static Entity EntityOf(Fixture fixture) => OwnerOf(fixture) switch { Limb limb => limb.character, Entity entity => entity, _ => null };
}
