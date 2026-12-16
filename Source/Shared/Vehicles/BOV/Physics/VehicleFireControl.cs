using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleFireControl
{
    private readonly Item vehicle;
    private readonly VehicleLaserQuery laser;
    private readonly VehicleFireControlSpec spec;
    private readonly VostokVehicleWeaponComponent saved;
    private Fixture pendingSurface;
    private Vector2 measuredPoint, measuredVelocity, pendingPoint, pendingLocalPoint;
    private float age, delay, cooldown, solveTimer, energy, temperature, range, elevation, flightSeconds;
    private Vector2 measurementDirection;
    private bool hasMeasurement, pending, manual, hasSolution;
    private bool mission, trackerMeasurement;
    private Vector2 missionTarget;
    private VehicleMeteoState assumedAir = VehicleMeteoState.Standard;
    private uint pulse;
    internal VehicleRangeStatus Status { get; private set; }

    internal VehicleFireControl(Item vehicle, in VehicleFireControlSpec spec)
    {
        this.vehicle = vehicle; this.spec = spec.ToWorld(VehicleWorldScale.Range); laser = new(vehicle); saved = vehicle.GetComponent<VostokVehicleWeaponComponent>();
        energy = (saved?.FireControlEnergyFraction ?? 1) * spec.BatteryJoules;
        temperature = saved?.FireControlTemperatureC ?? 10;
    }

    internal VehicleFireControlSnapshot Snapshot => new(Status, range, elevation, flightSeconds,
        energy / spec.BatteryJoules, temperature, hasSolution, (byte)(saved?.ChargeIndex ?? 0), saved?.HighAngle == true);
    private bool Artillery => VehicleGeometry.For(vehicle).Artillery != null;

    private VehicleMeteoState AssumedAir =>
        Artillery ? VehicleFireSupport.Met.Assumed(vehicle.ID) : spec.WeatherSensors ? VehicleFireSupport.Air : VehicleMeteoState.Standard;

    internal void ResetOwner()
    {
        hasMeasurement = pending = manual = hasSolution = trackerMeasurement = false;
        measuredVelocity = default; pendingSurface = null;
        range = delay = solveTimer = 0; Status = VehicleRangeStatus.Standby;
    }

    internal void SetMission(Vector2? worldTarget, in VehicleMeteoState assumed)
    {
        if (worldTarget is not { } target)
        {
            if (!mission) return;
            mission = hasSolution = hasMeasurement = false; Status = VehicleRangeStatus.Standby;
            return;
        }
        Vector2 point = ConvertUnits.ToSimUnits(target);
        if (!mission || Vector2.DistanceSquared(point, missionTarget) > .0001f || assumed.Wind != assumedAir.Wind ||
            assumed.TemperatureC != assumedAir.TemperatureC || assumed.PressureHectopascal != assumedAir.PressureHectopascal)
        { hasSolution = false; solveTimer = 0; }
        mission = true; missionTarget = point; assumedAir = assumed;
        pending = manual = false; hasMeasurement = true;
    }
    internal bool Mission => mission;

    internal bool Command(VehicleRangeCommand command, sbyte aim, VehicleModuleState modules)
    {
        if (mission && command is VehicleRangeCommand.Pulse or VehicleRangeCommand.ManualUp or VehicleRangeCommand.ManualDown) return false;
        if (command == VehicleRangeCommand.Clear) { ResetOwner(); return true; }
        if (command is VehicleRangeCommand.Charge or VehicleRangeCommand.Trajectory)
        {
            if (!Artillery || saved == null) return false;
            if (command == VehicleRangeCommand.Charge)
                saved.Charge = (saved.ChargeIndex + 1) % VehicleGeometry.For(vehicle).Artillery.ChargeVelocity.Length;
            else saved.HighAngle = !saved.HighAngle;
            hasSolution = false; solveTimer = 0;
            return true;
        }
        if (command is VehicleRangeCommand.ManualUp or VehicleRangeCommand.ManualDown)
        {
            range = Math.Clamp((range > 0 ? range : spec.ManualStepMetres) +
                (command == VehicleRangeCommand.ManualUp ? spec.ManualStepMetres : -spec.ManualStepMetres), VehicleWorldScale.Range, spec.MaximumRangeMetres);
            manual = hasMeasurement = true; hasSolution = pending = false;
            measuredVelocity = default; age = solveTimer = 0; measurementDirection = MeasuringSight(aim).Direction;
            Status = VehicleRangeStatus.Manual;
            return true;
        }
        if (command != VehicleRangeCommand.Pulse || pending || cooldown > 0) return false;
        if (!Available(modules)) return false;
        if (vehicle.body is not { Enabled: true } body) return false;
        if (!MeasuringSight(aim).Valid)
        { Status = VehicleRangeStatus.Standby; return false; }
        energy -= spec.PulseJoules; temperature += spec.HeatPerPulseC;
        SaveResources();
        cooldown = spec.CooldownSeconds; delay = spec.DelaySeconds; pulse++;
        VehicleSightLine sight = MeasuringSight(aim);
        Vector2 origin = sight.Origin, direction = sight.Direction;
        float limit = vehicle.InWater ? spec.UnderwaterRangeMetres : spec.MaximumRangeMetres;
        laser.Measure(origin, direction, limit, out pendingPoint, out pendingSurface);
        if (pendingSurface != null && VehicleSmokeSystem.Blocks(ConvertUnits.ToDisplayUnits(origin), ConvertUnits.ToDisplayUnits(pendingPoint))) pendingSurface = null;
        if (pendingSurface != null) pendingLocalPoint = pendingSurface.Body.GetLocalPoint(pendingPoint - (VehicleLaserQuery.WorldFrame(pendingSurface)?.SimPosition ?? Vector2.Zero));
        measurementDirection = direction; pending = true; manual = hasMeasurement = hasSolution = false;
        Status = VehicleRangeStatus.Measuring;
        return true;
    }

    private bool Available(VehicleModuleState modules)
    {
        if (modules?.Condition(VehicleModuleId.Optics) >= VehicleModuleCondition.Disabled ||
            modules?.Condition(VehicleModuleId.Electrical) >= VehicleModuleCondition.Disabled)
        { Status = VehicleRangeStatus.Damaged; return false; }
        if (temperature >= spec.MaximumTemperatureC) { Status = VehicleRangeStatus.Overheated; return false; }
        if (energy < spec.PulseJoules) { Status = VehicleRangeStatus.NoPower; return false; }
        return true;
    }

    internal void Step(float dt, sbyte aim, byte ammunitionMode, bool engineRunning, VehicleModuleState modules)
    {
        cooldown = MathF.Max(0, cooldown - dt); age += dt;
        temperature = VehicleThermalModel.Advance(temperature, 10, 0, spec.HeatCapacity, spec.CoolingWattsPerKelvin, dt);
        bool electrical = modules?.Condition(VehicleModuleId.Electrical) < VehicleModuleCondition.Disabled || modules == null;
        if (engineRunning && electrical) energy = MathF.Min(spec.BatteryJoules, energy + spec.RechargeWatts * dt);
        SaveResources();
        if (!MeasuringSight(aim).Valid)
        { hasSolution = pending = hasMeasurement = false; Status = VehicleRangeStatus.Standby; return; }
        if (!electrical || modules?.Condition(VehicleModuleId.Optics) >= VehicleModuleCondition.Disabled)
        { hasSolution = pending = hasMeasurement = false; Status = VehicleRangeStatus.Damaged; return; }
        if (mission)
        {
            solveTimer -= dt;
            if (solveTimer > 0) return;
            solveTimer = .2f;
            SolveMission(ammunitionMode);
            return;
        }
        Combat.SensorSuite sensors = vehicle.GetComponent<VostokVehicleComponent>()?.Sensors;
        if (sensors?.Track.Locked == true)
        {
            trackerMeasurement = true; pending = manual = false; hasMeasurement = true;
            measuredPoint = sensors.Track.Position; measuredVelocity = sensors.Track.Velocity; age = 0f;
            range = Vector2.Distance(MeasuringSight(aim).Origin, measuredPoint);
        }
        else if (trackerMeasurement)
        { trackerMeasurement = hasMeasurement = hasSolution = false; Status = VehicleRangeStatus.NoReturn; return; }
        if (pending)
        {
            delay -= dt;
            if (delay > 0) return;
            pending = false;
            if (pendingSurface == null || !pendingSurface.Body.Enabled || VehicleSmokeSystem.Blocks(
                ConvertUnits.ToDisplayUnits(MeasuringSight(aim).Origin), ConvertUnits.ToDisplayUnits(pendingPoint)))
            { pendingSurface = null; hasMeasurement = hasSolution = false; Status = VehicleRangeStatus.NoReturn; return; }
            Submarine targetFrame = VehicleLaserQuery.WorldFrame(pendingSurface);
            Vector2 targetLocal = pendingSurface.Body.GetWorldPoint(pendingLocalPoint);
            pendingPoint = targetLocal + (targetFrame?.SimPosition ?? Vector2.Zero);
            Vector2 mount = MeasuringSight(aim).Origin;
            float actualRange = Vector2.Distance(mount, pendingPoint);
            if (actualRange <= .01f) { pendingSurface = null; hasMeasurement = hasSolution = false; Status = VehicleRangeStatus.NoReturn; return; }
            uint noise = pulse * 747796405u + vehicle.ID * 2891336453u;
            noise = (noise ^ (noise >> 16)) * 2246822519u;
            float error = ((noise & 65535u) / 32767.5f - 1) * (spec.ErrorMetres + actualRange * spec.RelativeError);
            range = Math.Clamp(actualRange + error, VehicleWorldScale.Range, spec.MaximumRangeMetres);
            measuredPoint = mount + Vector2.Normalize(pendingPoint - mount) * range;
            measuredVelocity = pendingSurface.Body.GetLinearVelocityFromWorldPoint(targetLocal) + (targetFrame?.Velocity ?? Vector2.Zero);
            pendingSurface = null; age = spec.DelaySeconds; hasMeasurement = true; solveTimer = 0;
        }
        if (!hasMeasurement) return;
        if (!manual && !trackerMeasurement && (age > spec.MeasurementLifetimeSeconds ||
            Vector2.Dot(MeasuringSight(aim).Direction, measurementDirection) < MathF.Cos(.012f)))
        { hasMeasurement = hasSolution = false; Status = VehicleRangeStatus.Standby; return; }
        solveTimer -= dt;
        if (solveTimer > 0) return;
        solveTimer = .2f;
        hasSolution = false;
        if (!VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return;
        string prefab = definition.Prefab(ammunitionMode);
        VehicleAutomaticMount automatic = vehicle.GetComponent<VostokVehicleComponent>().Tactical.Automatic(VehicleAutomaticStation.Main);
        VehicleProjectileSpec ammunition = default;
        bool shell = prefab != null && VehicleProjectileCatalog.TryGetForPrefab(prefab, out ammunition);
        if (!shell && automatic == null) { Status = VehicleRangeStatus.NoSolution; return; }
        VehicleMeteoState assumed = AssumedAir;
        ammunition = ammunition.Charged(saved?.ChargeVelocityFactor ?? 1).WithVelocityFactor(assumed.MuzzleVelocityFactor);
        PhysicsBody body = vehicle.body;
        Vector2 pivot = ConvertUnits.ToSimUnits(VehicleGeometry.For(vehicle).Gun.WorldMountPivot(vehicle));
        Vector2 target = manual ? pivot + ManualDirection(aim) * range : measuredPoint + measuredVelocity * age;
        if (!manual)
        {
            Vector2 delta = target - pivot;
            float distance = delta.Length();
            float limit = vehicle.InWater ? spec.UnderwaterRangeMetres : spec.MaximumRangeMetres;
            if (distance <= .01f || distance > limit || VehicleSmokeSystem.Blocks(ConvertUnits.ToDisplayUnits(pivot), ConvertUnits.ToDisplayUnits(target)) || !laser.Measure(pivot, delta / distance, distance + .5f,
                out Vector2 visible, out _) || Vector2.Distance(pivot, visible) < distance - 1f)
            { pendingSurface = null; hasMeasurement = hasSolution = false; Status = VehicleRangeStatus.NoReturn; return; }
        }
        Vector2 inherited = body.FarseerBody.GetLinearVelocityFromWorldPoint(pivot - (vehicle.Submarine?.SimPosition ?? Vector2.Zero)) +
            (vehicle.Submarine?.Velocity ?? Vector2.Zero);
        float facing = MathF.Cos(vehicle.GetComponent<VostokVehicleComponent>().Tactical.WorldTurretYaw);
        float angularVelocity = vehicle.GetComponent<VostokVehicleComponent>()?.Rotor?.State.AngularVelocity.Z ?? body.AngularVelocity;
        if (!shell)
        {
            VehicleBulletSpec bullet = automatic.Bullet;
            VehicleBulletTrajectory flight = new(bullet.Velocity, bullet.Drag, bullet.Range, assumed.MuzzleVelocityFactor);
            hasSolution = VehicleBallisticComputer.SolveBullet(in flight, pivot, ConvertUnits.ToSimUnits(automatic.Spec.MuzzleRun(VehicleGeometry.For(vehicle).Gun) * vehicle.Scale),
                ConvertUnits.ToSimUnits(automatic.Spec.MuzzleDrop * vehicle.Scale), inherited, target, measuredVelocity, body.Rotation, facing, angularVelocity,
                vehicle.InWater ? VehicleAir.Water : assumed.Flight, VehicleGeometry.For(vehicle).Gun, out VehicleFireSolution automaticSolution);
            elevation = automaticSolution.Elevation; flightSeconds = automaticSolution.FlightSeconds;
            Status = hasSolution ? manual ? VehicleRangeStatus.Manual : VehicleRangeStatus.Tracking : VehicleRangeStatus.NoSolution;
            return;
        }
        hasSolution = VehicleBallisticComputer.Solve(in ammunition, pivot,
            ConvertUnits.ToSimUnits(VehicleGeometry.For(vehicle).Gun.MuzzleDistance * vehicle.Scale), inherited, target,
            measuredVelocity, body.Rotation, facing,
            vehicle.InWater ? VehicleAir.Water : assumed.Flight, out VehicleFireSolution solution, VehicleGeometry.For(vehicle).Gun,
            !Artillery ? VehicleTrajectory.Direct : saved?.HighAngle == true ? VehicleTrajectory.High : VehicleTrajectory.Low, angularVelocity);
        elevation = solution.Elevation; flightSeconds = solution.FlightSeconds;
        Status = hasSolution ? manual ? VehicleRangeStatus.Manual : VehicleRangeStatus.Tracking : VehicleRangeStatus.NoSolution;
    }

    private void SolveMission(byte ammunitionMode)
    {
        hasSolution = false;
        if (!VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return;
        string prefab = definition.Prefab(ammunitionMode);
        if (prefab == null || !VehicleProjectileCatalog.TryGetForPrefab(prefab, out VehicleProjectileSpec ammunition))
        { Status = VehicleRangeStatus.NoSolution; return; }
        ammunition = ammunition.Charged(saved?.ChargeVelocityFactor ?? 1).WithVelocityFactor(assumedAir.MuzzleVelocityFactor);
        PhysicsBody body = vehicle.body;
        Vector2 pivot = ConvertUnits.ToSimUnits(VehicleGeometry.For(vehicle).Gun.WorldMountPivot(vehicle));
        Vector2 inherited = body.FarseerBody.GetLinearVelocityFromWorldPoint(pivot - (vehicle.Submarine?.SimPosition ?? Vector2.Zero)) +
            (vehicle.Submarine?.Velocity ?? Vector2.Zero);
        range = Vector2.Distance(pivot, missionTarget);
        float yaw = vehicle.GetComponent<VostokVehicleComponent>().Tactical.WorldTurretYaw;
        hasSolution = VehicleBallisticComputer.Solve(in ammunition, pivot,
            ConvertUnits.ToSimUnits(VehicleGeometry.For(vehicle).Gun.MuzzleDistance * vehicle.Scale), inherited, missionTarget, default,
            body.Rotation, MathF.Cos(yaw), assumedAir.Flight, out VehicleFireSolution solution,
            VehicleGeometry.For(vehicle).Gun, saved?.HighAngle == true ? VehicleTrajectory.High : VehicleTrajectory.Low, body.AngularVelocity);
        elevation = solution.Elevation; flightSeconds = solution.FlightSeconds;
        Status = hasSolution ? VehicleRangeStatus.Mission : VehicleRangeStatus.NoSolution;
    }

    private VehicleSightLine MeasuringSight(sbyte aim)
    {
        VostokVehicleComponent tracked = vehicle.GetComponent<VostokVehicleComponent>();
        if (tracked?.Sensors.Spec.Sight != null) return VehicleMissileSight.Of(vehicle);
        if (tracked?.Tactical.GunAligned != true) return default;
        VehicleGunGeometry gun = VehicleGeometry.For(vehicle).Gun;
        return new VehicleSightLine(ConvertUnits.ToSimUnits(gun.WorldMountPivot(vehicle)), gun.BarrelDirection(vehicle, gun.ElevationFromAim(aim)));
    }

    private Vector2 ManualDirection(sbyte aim)
    {
        VehicleGunGeometry gun = VehicleGeometry.For(vehicle).Gun;
        if (!Artillery) return gun.BarrelDirection(vehicle, gun.ElevationFromAim(aim));
        float yaw = vehicle.GetComponent<VostokVehicleComponent>()?.Tactical.WorldTurretYaw ?? 0;
        return new Vector2(MathF.Cos(yaw) < 0 ? 1 : -1, 0);
    }

    internal float ResolveElevation(sbyte aim) => hasSolution ? elevation : VehicleGeometry.For(vehicle).Gun.ElevationFromAim(aim);

    private void SaveResources()
    {
        if (saved == null) return;
        saved.FireControlEnergyFraction = energy / spec.BatteryJoules;
        saved.FireControlTemperatureC = temperature;
    }
}
