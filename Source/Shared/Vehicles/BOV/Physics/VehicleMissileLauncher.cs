using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleMissileLauncher
{
    private const byte Slot = 1;
    private const float BlastLengthDisplay = 120f, BlastRadiusDisplay = 260f, BlastStun = .6f;

    internal static bool Command(Item vehicle, Character gunner, VostokVehicleComponent tracked)
    {
        if (VehicleGeometry.For(vehicle).Launcher is not { } spec) return false;
        ref LauncherState state = ref tracked.Tactical.Launcher;
        if (spec.Mount != LauncherMount.Bore && !state.Commanded) { state.Commanded = true; tracked.Tactical.Revision++; return true; }
        LauncherInput input = Input(vehicle, tracked, spec, 0f);
        float aim = spec.Mount == LauncherMount.Elevating ? AimElevation(vehicle, tracked, spec) : state.Elevation;
        if (MissileLauncher.Block(spec, in state, in input, aim) != LaunchBlock.None) return false;
        return Fire(vehicle, gunner, tracked, spec);
    }

    internal static void Stow(VostokVehicleComponent tracked)
    {
        if (!tracked.Tactical.Launcher.Commanded) return;
        tracked.Tactical.Launcher.Commanded = false;
        tracked.Tactical.Revision++;
    }

    internal static void Step(Item vehicle, VostokVehicleComponent tracked, float dt)
    {
        if (GameMain.NetworkMember?.IsClient == true || VehicleGeometry.For(vehicle).Launcher is not { } spec || !(dt > 0f)) return;
        ref LauncherState state = ref tracked.Tactical.Launcher;
        LauncherInput input = Input(vehicle, tracked, spec, dt);
        MissileLauncher.Lose(ref state, input.Stock);
        if (FollowsSight(tracked, spec) && input.Crew && input.Powered && input.DriveHealth > 0 && tracked.Sensors.Sight.LineKnown)
        {
            var hull = VehicleSensorFrames.Hull(vehicle, tracked);
            float line = tracked.Sensors.Sight.Line;
            float yaw = MissileLauncher.AimAzimuth(in hull, new Vector3(MathF.Cos(line), MathF.Sin(line), 0));
            if (MathF.Abs(MathHelper.WrapAngle(tracked.Tactical.TurretTarget - yaw)) > .0001f)
            { tracked.Tactical.TurretTarget = yaw; tracked.Tactical.Revision++; }
        }
        if (spec.Mount == LauncherMount.Elevating) state.ElevationCommand = AimElevation(vehicle, tracked, spec);
        if (MissileLauncher.Step(spec, ref state, in input)) tracked.Tactical.Revision++;
    }

    internal static LauncherInput Input(Item vehicle, VostokVehicleComponent tracked, LauncherSpec spec, float dt)
    {
        VehicleModuleState modules = tracked.Modules;
        bool equipped = VehicleGeometry.For(vehicle).Equips(VehicleModuleId.LauncherDrive);
        float drive = equipped ? modules.Health(VehicleModuleId.LauncherDrive) : 1f;
        bool powered = VehicleSensorSystem.Supply(vehicle, tracked, out float electrical) && electrical > 0f;
        Character gunner = VostokVehicleRiderComponent.WeaponOperator(vehicle);
        return new LauncherInput
        {
            Stock = vehicle.GetComponent<VostokVehicleWeaponComponent>()?.Count(Slot) ?? 0,
            Guiding = tracked.Sensors.BeamHolders,
            Speed = (vehicle.body?.LinearVelocity.Length() ?? 0f) / VehicleWorldScale.Speed,
            DriveHealth = spec.Mount == LauncherMount.Bore ? 1f : drive,
            Powered = powered || spec.Mount == LauncherMount.Bore && spec.DeploySeconds <= 0f,
            Crew = gunner is { IsDead: false, IsIncapacitated: false } && modules.Condition(VehicleModuleId.Gunner) < VehicleModuleCondition.Disabled,
            Tracking = tracked.Sensors.Powered && tracked.Sensors.SightHealth > .25f && tracked.Sensors.Track.Locked && !tracked.Sensors.Track.ObservedDestroyed,
            Dt = dt
        };
    }

    internal static bool FollowsSight(VostokVehicleComponent tracked, LauncherSpec spec) =>
        spec.FollowSight && tracked.Tactical.Launcher.Commanded && tracked.Sensors.Powered && tracked.Sensors.SightHealth > .25f &&
        (tracked.Sensors.Track.Locked && !tracked.Sensors.Track.ObservedDestroyed || tracked.Sensors.BeamHolders > 0);

    internal static float Swing(Item vehicle, VostokVehicleComponent tracked, LauncherSpec spec) => spec.Mount == LauncherMount.Bore
        ? Plugin.GetLocalGunElevation(vehicle.ID)
        : tracked.Tactical.Launcher.Elevation - spec.StowedElevation;

    internal static float Elevation(Item vehicle, VostokVehicleComponent tracked, LauncherSpec spec) => spec.Mount == LauncherMount.Bore
        ? Plugin.GetLocalGunElevation(vehicle.ID)
        : tracked.Tactical.Launcher.Elevation;

    internal static Vector3 Muzzle(LauncherSpec spec, int tube, float swing)
    {
        Vector3 arm = spec.Tubes[tube] - spec.Pivot;
        float c = MathF.Cos(swing), s = MathF.Sin(swing);
        return spec.Pivot + new Vector3(arm.X * c + arm.Y * s, -arm.X * s + arm.Y * c, arm.Z);
    }

    internal static Vector2 World(Item vehicle, LauncherSpec spec, Vector3 local) =>
        VehiclePoseSockets.World(vehicle, VehiclePoseSockets.Transform(vehicle, local, spec.Turret));

    internal static Vector2 Direction(Item vehicle, LauncherSpec spec, Vector3 muzzle, float elevation)
    {
        Vector3 ahead = muzzle + new Vector3(-MathF.Cos(elevation), MathF.Sin(elevation), 0f) * 100f;
        Vector2 along = World(vehicle, spec, ahead) - World(vehicle, spec, muzzle);
        return along.LengthSquared() > 1e-4f ? Vector2.Normalize(along) : Vector2.Zero;
    }

    private static float AimElevation(Item vehicle, VostokVehicleComponent tracked, LauncherSpec spec)
    {
        if (!VehicleMissileSight.Beam(vehicle, out GuidanceBeam beam)) return tracked.Tactical.Launcher.ElevationCommand;
        var mount = VehicleSensorFrames.Mounted(vehicle, tracked, spec.Turret ? SensorMount.Turret : SensorMount.Hull);
        Vector3 line = tracked.Sensors.Spec.Sight != null
            ? tracked.Sensors.Sight.Direction(VehicleSensorFrames.Mounted(vehicle, tracked, tracked.Sensors.Spec.SightMount))
            : new Vector3(beam.Direction, 0f);
        return MissileLauncher.AimElevation(in mount, line);
    }

    private static bool Fire(Item vehicle, Character gunner, VostokVehicleComponent tracked, LauncherSpec spec)
    {
        VostokVehicleWeaponComponent weapon = vehicle.GetComponent<VostokVehicleWeaponComponent>();
        if (weapon == null || Entity.Spawner == null || !Plugin.CanSpawnVehicleProjectile ||
            !VehicleProjectileCatalog.TryGetForPrefab(spec.Ammunition, out VehicleProjectileSpec ammunition) ||
            !ItemPrefab.Prefabs.TryGet(spec.Ammunition, out ItemPrefab prefab)) return false;
        float swing = Swing(vehicle, tracked, spec), elevation = Elevation(vehicle, tracked, spec);
        ref LauncherState state = ref tracked.Tactical.Launcher;
        int tube = FirstReady(spec, state);
        if (tube < 0) return false;
        Vector3 muzzle3 = Muzzle(spec, tube, swing);
        Vector2 world = World(vehicle, spec, muzzle3), direction = Direction(vehicle, spec, muzzle3, elevation);
        if (direction == Vector2.Zero) return false;
        if (VehicleProjectileCatalog.TryGetMissile(spec.Ammunition, out VehicleMissileSpec missile) && missile.Commanded)
        {
            if (!VehicleMissileSight.Beam(vehicle, out GuidanceBeam beam)) return false;
            if (spec.Mount == LauncherMount.Elevating)
            {
                var mount = VehicleSensorFrames.Mounted(vehicle, tracked, spec.Turret ? SensorMount.Turret : SensorMount.Hull);
                Vector3 aim = tracked.Sensors.Spec.Sight != null
                    ? tracked.Sensors.Sight.Direction(VehicleSensorFrames.Mounted(vehicle, tracked, tracked.Sensors.Spec.SightMount))
                    : new Vector3(beam.Direction, 0f);
                if (!MissileLauncher.Aligned(in mount, elevation, aim, spec.LaunchAlignment)) return false;
            }
            var line = new VehicleSightLine(beam.Origin, beam.Direction);
            VehicleOpticalTracking optics = tracked.OpticalTracking ??= new VehicleOpticalTracking(vehicle);
            Vector2 target = optics.Target(tracked, out Vector2 measured) ? measured : beam.Origin + beam.Direction * missile.ControlRange;
            if (!VehicleMissileMath.LaunchEnvelope(in missile, ConvertUnits.ToSimUnits(world), direction, in line, target)) return false;
        }
        if (!weapon.TakeStowed(Slot)) return false;
        MissileLauncher.Take(spec, ref state);
        tracked.Tactical.Revision++;
        Submarine sub = vehicle.Submarine;
        Vector2 spawn = world - (sub?.Position ?? Vector2.Zero);
        Vector2 spawnSim = ConvertUnits.ToSimUnits(spawn);
        Action<Item> launch = round =>
        {
            if (round?.GetComponent<Projectile>() is not { } projectile || round.body == null || vehicle.Removed || vehicle.body is not { Enabled: true } body)
            { if (round != null) Entity.Spawner?.AddEntityToRemoveQueue(round); return; }
            projectile.Launcher = vehicle; projectile.Attacker = gunner;
            round.Submarine = sub; round.body.Submarine = sub;
            projectile.Shoot(gunner, spawnSim, spawnSim, MathF.Atan2(direction.Y, direction.X),
                new System.Collections.Generic.List<FarseerPhysics.Dynamics.Body> { body.FarseerBody }, GameMain.NetworkMember?.IsServer == true);
            round.body.FarseerBody.LinearVelocity = body.FarseerBody.LinearVelocity + direction * ammunition.MuzzleVelocityMetersPerSecond;
            round.body.FarseerBody.IsBullet = true;
            if (!Plugin.RegisterVehicleProjectile(projectile, in ammunition)) { Entity.Spawner?.AddItemToRemoveQueue(round); return; }
            if (spec.Signature == LaunchSignature.Gun)
                VehicleImpactChannel.Emit(vehicle.ID, world, VehicleCosmeticEventKind.Shot, VehicleImpactChannel.PackAngle(direction), VehicleShotSignature.Encode(in ammunition));
            else
                VehicleImpactChannel.Emit(vehicle.ID, world, VehicleCosmeticEventKind.Launch, VehicleImpactChannel.PackAngle(direction), LaunchEvent(spec, tube));
            if (spec.Signature != LaunchSignature.Cold) VehicleBlastStun.Apply(world - direction * BlastLengthDisplay, BlastRadiusDisplay, BlastStun);
        };
        if (sub != null) Entity.Spawner.AddItemToSpawnQueue(prefab, spawn, sub, onSpawned: launch);
        else Entity.Spawner.AddItemToSpawnQueue(prefab, spawn, onSpawned: launch);
        if (vehicle.AiTarget is { } noise) noise.SoundRange = noise.MaxSoundRange;
        return true;
    }

    internal const byte GroundLaunch = 0x80;

    internal static byte LaunchEvent(LauncherSpec spec, int tube) => (byte)(GroundLaunch | (spec.Signature == LaunchSignature.Cold ? 0x40 : 0) | tube & 7);

    private static int FirstReady(LauncherSpec spec, in LauncherState state)
    {
        for (int tube = 0; tube < spec.Count; tube++) if ((state.Ready >> tube & 1) != 0) return tube;
        return -1;
    }
}
