using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class AircraftStoreLauncher
{
    private const float BlastLength = 3f, BlastRadiusDisplay = 220f, BlastStun = .5f;

    internal static void Step(Item vehicle, VostokVehicleComponent tracked, float dt)
    {
        if (GameMain.NetworkMember?.IsClient == true || tracked.Rotor is not { } runtime || !(dt > 0f) || vehicle.Condition <= 0f) return;
        StoresSpec spec = runtime.Spec.Stores;
        AircraftStoresState state = runtime.Stores;
        PilotInput input = runtime.CurrentInput();
        Character pilot = runtime.HasPilot ? tracked.RotorInputOwner : null;
        bool pilotFit = pilot is { Removed: false, IsDead: false, IsIncapacitated: false, AllowInput: true } &&
            VostokVehicleRiderComponent.TryGetSeat(pilot, out Item seated, out int seat) && ReferenceEquals(seated, vehicle) &&
            (seat == 0 || seat == 1 && VostokVehicleRiderComponent.Occupant(vehicle, 0) is not { IsDead: false, IsIncapacitated: false });
        if (pilotFit)
        {
            state.SalvoOwner = runtime.InputOwner; state.SalvoSequence = runtime.InputSequence;
            state.Salvo = input.Salvo < spec.SalvoSizes.Length ? input.Salvo : state.Salvo;
        }
        if (pilotFit && input.Rockets && Operable(tracked)) AircraftStores.Hold(state);
        if (pilotFit && input.Cannon && Operator(vehicle) == pilot)
        {
            tracked.Tactical.TriggerHeld[(int)VehicleAutomaticStation.Main] = VehicleTacticalState.TriggerLease;
            VehicleAutomaticGun.Fire(vehicle, pilot, tracked, VehicleAutomaticStation.Main);
        }
        Span<int> fired = stackalloc int[8];
        if (!Operable(tracked) || Operator(vehicle) == null) AircraftStores.ReleaseTrigger(state);
        int count = AircraftStores.StepRockets(spec, state, dt, fired);
        Character attacker = state.Selected == StoreSelection.Rockets && Operator(vehicle) is { } gunner ? gunner : pilotFit ? pilot : null;
        for (int i = 0; i < count; i++)
            if (!Launch(vehicle, runtime, fired[i], attacker)) state.Rounds[fired[i]]++;
    }

    internal static bool Permits(RotorcraftRuntime runtime, VehicleTacticalCommand command)
    {
        StoreSelection selected = runtime.Stores.Selected;
        return command switch
        {
            VehicleTacticalCommand.Automatic => selected == StoreSelection.Cannon,
            VehicleTacticalCommand.Launcher => selected == StoreSelection.Missiles,
            VehicleTacticalCommand.StoreTrigger => selected == StoreSelection.Rockets,
            _ => true
        };
    }

    internal static bool Select(VostokVehicleComponent tracked, byte value, Character owner, uint sequence, uint? ownerEpoch = null)
    {
        if (tracked.Rotor is not { } runtime || owner == null) return false;
        tracked.AcceptStoreOwner(owner);
        StoreSelection previous = runtime.Stores.Selected;
        if (!AircraftStores.Select(runtime.Spec.Stores, runtime.Stores, value, owner.ID, sequence, ownerEpoch)) return false;
        if (previous != runtime.Stores.Selected) tracked.Tactical.TriggerHeld[(int)VehicleAutomaticStation.Main] = 0f;
        runtime.Revision++;
        return true;
    }

    internal static bool Trigger(VostokVehicleComponent tracked)
    {
        if (tracked.Rotor is not { } runtime || runtime.Stores.Selected != StoreSelection.Rockets || !Operable(tracked)) return false;
        AircraftStores.Hold(runtime.Stores);
        return true;
    }

    internal static bool Command(Item vehicle, Character gunner, VostokVehicleComponent tracked)
    {
        if (GameMain.NetworkMember?.IsClient == true || vehicle is not { Removed: false, Condition: > 0f, body: { Enabled: true } } ||
            tracked.Rotor is not { } runtime || !Operable(tracked) || gunner is not { Removed: false, IsDead: false, IsIncapacitated: false } || Operator(vehicle) != gunner) return false;
        int candidate = AircraftStores.MissileStation(runtime.Spec.Stores, runtime.Stores);
        if (candidate < 0 || !AircraftStores.InPlane(runtime.State.Attitude.Forward)) return false;
        ref readonly StoreStation mount = ref runtime.Spec.Stores.Stations[candidate];
        if (!VehicleProjectileCatalog.TryGetMissile(mount.Type.Ammunition, out VehicleMissileSpec missile)) return false;
        Vector3 offset = runtime.WorldOffset(mount.Muzzle), forward3 = runtime.State.Attitude.Forward;
        Vector2 muzzle = vehicle.body.FarseerBody.WorldCenter + new Vector2(offset.X, offset.Y) + (vehicle.Submarine?.SimPosition ?? Vector2.Zero);
        Vector2 forward = Vector2.Normalize(new Vector2(forward3.X, forward3.Y));
        VehicleSightLine line;
        Vector2 target;
        if (missile.Commanded)
        {
            if (!VehicleMissileSight.Beam(vehicle, out Combat.GuidanceBeam beam)) return false;
            VehicleOpticalTracking optics = tracked.OpticalTracking ??= new VehicleOpticalTracking(vehicle);
            if (!optics.Target(tracked, out target)) return false;
            line = new VehicleSightLine(beam.Origin, beam.Direction);
        }
        else if (missile.Guidance == VehicleMissileGuidance.Homing)
        {
            if (!VehicleProjectileCatalog.TryGetHoming(mount.Type.Ammunition, out VehicleHomingSpec homing)) return false;
            VehicleSeekerVisibility visibility = tracked.StoreSeekerVisibility ??= new VehicleSeekerVisibility(vehicle);
            visibility.Step(VehicleMissileSight.VisibilitySeconds);
            int acquired = Combat.Seekers.Acquire(in homing.Seeker, VehicleCombatWorld.Targets, muzzle, forward,
                VehicleCombatWorld.Smoke, vehicle.ID, visibility);
            if (acquired < 0) return false;
            target = VehicleCombatWorld.Targets[acquired].Position;
            line = new VehicleSightLine(muzzle, Vector2.Normalize(target - muzzle));
        }
        else return false;
        if (!VehicleMissileMath.LaunchEnvelope(in missile, muzzle, forward, line, target)) return false;
        AircraftStoresState state = runtime.Stores;
        int station = AircraftStores.LaunchMissile(runtime.Spec.Stores, state);
        if (station < 0) return false;
        if (Launch(vehicle, runtime, station, gunner)) return true;
        state.Rounds[station]++;
        state.MissileCooldown = 0f;
        return false;
    }

    internal static Character Operator(Item vehicle) =>
        VostokVehicleRiderComponent.WeaponOperator(vehicle) is { IsDead: false, IsIncapacitated: false } occupant ? occupant : null;

    private static bool Operable(VostokVehicleComponent tracked) =>
        tracked.Modules.Condition(VehicleModuleId.Stores) < VehicleModuleCondition.Disabled;

    private static bool Launch(Item vehicle, RotorcraftRuntime runtime, int index, Character attacker)
    {
        ref readonly StoreStation station = ref runtime.Spec.Stores.Stations[index];
        Attitude attitude = runtime.State.Attitude;
        if (vehicle.body?.FarseerBody is not { } body || Entity.Spawner == null || !Plugin.CanSpawnVehicleProjectile ||
            !AircraftStores.InPlane(attitude.Forward) ||
            !VehicleProjectileCatalog.TryGetForPrefab(station.Type.Ammunition, out VehicleProjectileSpec ammunition) ||
            !ItemPrefab.Prefabs.TryGet(station.Type.Ammunition, out ItemPrefab prefab)) return false;
        Vector3 forward3 = attitude.Forward;
        Vector2 direction = Vector2.Normalize(new Vector2(forward3.X, forward3.Y));
        Vector3 muzzle3 = runtime.WorldOffset(station.Muzzle), tail3 = runtime.WorldOffset(station.Centre - Vector3.UnitX * station.Type.Length * .5f);
        Vector2 muzzleSim = body.WorldCenter + new Vector2(muzzle3.X, muzzle3.Y);
        Vector2 tailSim = body.WorldCenter + new Vector2(tail3.X, tail3.Y);
        Vector2 muzzle = ConvertUnits.ToDisplayUnits(muzzleSim);
        Submarine sub = vehicle.Submarine;
        StoreKind kind = station.Type.Kind;
        Action<Item> launch = round =>
        {
            if (round?.GetComponent<Projectile>() is not { } projectile || round.body == null || vehicle.Removed || vehicle.body is not { Enabled: true } carrier)
            { if (round != null) Entity.Spawner?.AddEntityToRemoveQueue(round); return; }
            projectile.Launcher = vehicle; projectile.Attacker = attacker;
            round.Submarine = sub; round.body.Submarine = sub;
            projectile.Shoot(attacker, muzzleSim, muzzleSim, MathF.Atan2(direction.Y, direction.X), new List<FarseerPhysics.Dynamics.Body> { carrier.FarseerBody },
                GameMain.NetworkMember?.IsServer == true);
            round.body.FarseerBody.IsBullet = true;
            if (!Plugin.RegisterVehicleProjectile(projectile, in ammunition)) { Entity.Spawner?.AddItemToRemoveQueue(round); return; }
            Vector2 world = muzzle + (sub?.Position ?? Vector2.Zero);
            VehicleImpactChannel.Emit(vehicle.ID, world, VehicleCosmeticEventKind.Launch, VehicleImpactChannel.PackAngle(direction), (byte)kind);
            Vector2 blast = ConvertUnits.ToDisplayUnits(tailSim) + (sub?.Position ?? Vector2.Zero) - direction * (BlastLength * 100f);
            VehicleBlastStun.Apply(blast, BlastRadiusDisplay, BlastStun);
        };
        if (sub != null) Entity.Spawner.AddItemToSpawnQueue(prefab, muzzle, sub, onSpawned: launch);
        else Entity.Spawner.AddItemToSpawnQueue(prefab, muzzle, onSpawned: launch);
        if (vehicle.AiTarget is { } target) target.SoundRange = target.MaxSoundRange;
        return true;
    }
}
