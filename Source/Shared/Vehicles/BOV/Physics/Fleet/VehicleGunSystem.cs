using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Input;
#if SERVER
using Barotrauma.Networking;
#endif
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Damage;
using FarseerPhysics;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleGunSystem
{
#if SERVER
    private readonly SlotMask turretAimSequenceMask = new(), weaponSequenceMask = new();
#endif
    private readonly VehicleFleetStore store;

    internal VehicleGunSystem(VehicleFleetStore store) { this.store = store; }

    internal bool AcceptRangeCommand(Character character, ushort itemId, byte sequence, VehicleRangeCommand command)
    {
        if (!VehicleFleetStore.IsAuthoritative || character is not { IsDead: false, Removed: false } ||
            command < VehicleRangeCommand.Pulse || command > VehicleRangeCommand.Last ||
            !store.Vehicles.TryGetHandle(itemId, out uint handle)) return false;
        int index = VehicleFleetStore.SlotFromHandle(handle);
        ref VehicleSlotRefs refs = ref store.Refs[index];
        if (refs.Item is not { Removed: false } || VostokVehicleRiderComponent.WeaponOperator(refs.Item) != character || refs.FireControl == null ||
            character.IsIncapacitated || character.Stun > 0f) return false;
        ref HotVehicleStepState hot = ref store.Hot[index];
        SyncGunner(index, ref hot, refs.Weapon, character.ID);
        if (hot.HasRangeSequence != 0 && (!Sequence8.IsNewer(sequence, hot.RangeSequence) ||
            store.Tick - hot.LastRangeCommandTick < 6u)) return false;
        hot.HasRangeSequence = 1; hot.RangeSequence = sequence; hot.LastRangeCommandTick = store.Tick;
        return refs.FireControl.Command(command, hot.TurretTarget, store.Modules[index]);
    }

    internal bool AcceptWeaponCommand(Character character, ushort itemId, byte mode, bool fire, sbyte aim)
    {
        if (character is not { IsDead: false, Removed: false } || mode > 3 || aim == sbyte.MinValue ||
            !store.Vehicles.TryGetHandle(itemId, out uint handle)) { return false; }
        int index = VehicleFleetStore.SlotFromHandle(handle);
        ref VehicleSlotRefs refs = ref store.Refs[index];
        if (refs.Item is not { Removed: false } || VostokVehicleRiderComponent.WeaponOperator(refs.Item) != character || refs.Weapon == null || !character.AllowInput)
        {
            return false;
        }
        ref HotVehicleStepState hot = ref store.Hot[index];
        SyncGunner(index, ref hot, refs.Weapon, character.ID);
        hot.TurretTarget = aim;
        if (mode != 0 && mode != refs.Weapon.CurrentMode && refs.Weapon.CurrentMode != 0)
        {
            hot.WeaponCooldown = hot.WeaponCycle = ReloadSeconds(index, ref hot);
            refs.Weapon.ReloadRemaining = hot.WeaponCooldown;
            refs.Weapon.BeginCycle(WeaponCycleKind.AmmoSwitch);
        }
        refs.Weapon.Select(mode);
        if (fire && mode != 0)
        {
            hot.QueuedWeaponMode = mode;
            hot.PendingWeaponFire = 1;
        }
        return true;
    }

#if SERVER
    internal bool AcceptWeaponCommand(Client client, in VehicleWeaponPacket packet)
    {
        if (client?.Character == null || !store.Vehicles.TryGetHandle(packet.ItemId, out uint handle)) { return false; }
        int index = VehicleFleetStore.SlotFromHandle(handle);
        ref VehicleSlotRefs refs = ref store.Refs[index];
        if (VostokVehicleRiderComponent.WeaponOperator(refs.Item) != client.Character) { return false; }
        ref HotVehicleStepState hot = ref store.Hot[index];
        SyncGunner(index, ref hot, refs.Weapon, client.Character.ID);
        if (weaponSequenceMask.Contains(index) && !Sequence8.IsNewer(packet.Sequence, hot.WeaponSequence)) { return false; }
        if (!AcceptWeaponCommand(client.Character, packet.ItemId, packet.Mode, packet.Fire, packet.Aim)) { return false; }
        hot.WeaponSequence = packet.Sequence;
        weaponSequenceMask.Add(index);
        return true;
    }

    internal bool AcceptTurretAim(Client client, ushort itemId, byte sequence, sbyte aim)
    {
        if (client?.Character is not { IsDead: false } character || aim == sbyte.MinValue ||
            !store.Vehicles.TryGetHandle(itemId, out uint handle)) { return false; }
        int index = VehicleFleetStore.SlotFromHandle(handle);
        ref VehicleSlotRefs refs = ref store.Refs[index];
        if (refs.Item is not { Removed: false } || VostokVehicleRiderComponent.ControllerForSeat(refs.Item, VostokVehicleRiderComponent.WeaponStation(refs.Item))?.User != character) { return false; }
        ref HotVehicleStepState hot = ref store.Hot[index];
        SyncGunner(index, ref hot, refs.Weapon, character.ID);
        if (turretAimSequenceMask.Contains(index) && !Sequence8.IsNewer(sequence, hot.TurretAimSequence)) { return false; }
        hot.TurretAimSequence = sequence;
        turretAimSequenceMask.Add(index);
        hot.TurretTarget = aim;
        return true;
    }
#endif

#if !SERVER
    internal void AcceptLocalTurretAim(ushort itemId, sbyte aim)
    {
        if (aim == sbyte.MinValue || !store.Vehicles.TryGetHandle(itemId, out uint handle)) { return; }
        store.Hot[VehicleFleetStore.SlotFromHandle(handle)].TurretTarget = aim;
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SyncGunner(int index, ref HotVehicleStepState hot, VostokVehicleWeaponComponent weapon, ushort gunnerId)
    {
        if (gunnerId == hot.LastGunnerId) { return; }
        store.Refs[index].Gunner = VostokVehicleRiderComponent.WeaponController(store.Refs[index].Item);
        System.Array.Clear(store.Refs[index].Tracked.Tactical.TriggerHeld);
        if (store.Refs[index].Tracked.Rotor is { } rotor) Vostok.Vehicles.Rotorcraft.AircraftStores.ReleaseTrigger(rotor.Stores);
        hot.TurretTarget = hot.Spec.Geometry.Gun.AimFromElevation(hot.TurretPitch);
        hot.TurretVelocity = 0f;
        store.Refs[index].FireControl?.ResetOwner();
        hot.RangeSequence = hot.HasRangeSequence = 0;
        hot.LastRangeCommandTick = 0;
#if SERVER
        hot.TurretAimSequence = 0;
        turretAimSequenceMask.Remove(index);
        hot.WeaponSequence = 0;
        weaponSequenceMask.Remove(index);
#endif
        if (gunnerId != 0 && weapon is { CurrentMode: 0 }) weapon.Select(weapon.FirstLoadedMode());
        hot.PendingWeaponFire = 0;
        hot.QueuedWeaponMode = 0;
        hot.LastGunnerId = gunnerId;
    }

    internal void UpdateWeapon(int index, ref HotVehicleStepState hot, ref VehicleSlotRefs refs, Item vehicle, float deltaTime)
    {
#if CLIENT
        if (GameMain.NetworkMember != null) { return; }
#endif
        hot.WeaponCooldown = MathF.Max(0f, hot.WeaponCooldown - deltaTime);
        VostokVehicleWeaponComponent magazine = refs.Weapon;
        bool canFeed = hot.PendingWeaponSpawn == 0 && hot.WeaponCooldown == 0 && refs.Gunner?.User is { IsDead: false, IsIncapacitated: false, Removed: false } &&
            vehicle.body != null && vehicle.body.LinearVelocity.LengthSquared() <= .09f && refs.Tracked.Steering.Aligned &&
            store.Modules[index]?.Condition(VehicleModuleId.AmmunitionRack) < VehicleModuleCondition.Disabled &&
            store.Modules[index]?.Condition(VehicleModuleId.Gunner) < VehicleModuleCondition.Disabled;
        if (magazine?.AdvanceReserveFeed(deltaTime, canFeed) == true)
        {
            hot.WeaponCooldown = hot.WeaponCycle = ReloadSeconds(index, ref hot);
            magazine.BeginCycle(WeaponCycleKind.Reload);
        }
        if (magazine?.ReserveFeeding == true) { hot.PendingWeaponFire = 0; return; }
        if (refs.Tracked.Interaction.HasTraversal) { hot.PendingWeaponFire = 0; return; }
        if (hot.PendingWeaponFire == 0) { return; }
        hot.PendingWeaponFire = 0;
        VostokVehicleWeaponComponent weapon = refs.Weapon;
        Character gunner = refs.Gunner?.User;
        byte mode = hot.QueuedWeaponMode;
        if (hot.WeaponCooldown > 0f || hot.PendingWeaponSpawn != 0 || weapon == null || gunner is not { IsDead: false, Removed: false } ||
            !refs.Tracked.Tactical.GunAligned || store.Modules[index]?.Condition(VehicleModuleId.AmmunitionRack) >= VehicleModuleCondition.Disabled ||
            mode == 0 || Entity.Spawner == null || !Plugin.CanSpawnVehicleProjectile ||
            vehicle.body is not { Enabled: true } body || !Laid(ref hot, ref refs, body)) { return; }
        if (!VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(),
            out VehicleBodyDefinition definition)) { return; }
        if (weapon.ReadyFor(mode) == 0)
        {
            if (canFeed) weapon.BeginReserveFeed(mode);
            return;
        }
        string prefabId = definition.Prefab(mode);
        if (prefabId == null || !VehicleProjectileCatalog.TryGetForPrefab(prefabId, out VehicleProjectileSpec ammunition) ||
            !ItemPrefab.Prefabs.TryGet(prefabId, out ItemPrefab prefab) || weapon.Count(mode) == 0) { return; }
        ammunition = ammunition.Charged(weapon.ChargeVelocityFactor).WithVelocityFactor(VehicleFireSupport.Air.MuzzleVelocityFactor);

        uint shotHandle = store.Vehicles.HandleAt(index);
        hot.PendingWeaponSpawn = 1;
        Vector2 spawnPivot = VehicleGeometry.For(vehicle).Gun.WorldMountPivot(vehicle, submarineLocal: true);

        Action<Item> launchShell = shell =>
        {
            if (!store.Vehicles.TryResolve(shotHandle, out int currentIndex) || store.Refs[currentIndex].Item != vehicle)
            {
                if (shell != null) { Entity.Spawner?.AddEntityToRemoveQueue(shell); }
                return;
            }
            ref HotVehicleStepState currentHot = ref store.Hot[currentIndex];
            currentHot.PendingWeaponSpawn = 0;
            if (vehicle.Removed || vehicle.body is not { Enabled: true } currentBody ||
                shell?.GetComponent<Projectile>() is not { } projectile || shell.body == null ||
                gunner is not { IsDead: false, Removed: false } || store.Refs[currentIndex].Gunner?.User != gunner ||
                store.Refs[currentIndex].Weapon != weapon || currentHot.WeaponCooldown > 0f ||
                store.Modules[currentIndex]?.Condition(VehicleModuleId.Gunner) >= VehicleModuleCondition.Disabled ||
                store.Modules[currentIndex]?.Condition(VehicleModuleId.GunBarrel) >= VehicleModuleCondition.Disabled ||
                store.Modules[currentIndex]?.Condition(VehicleModuleId.GunMantlet) >= VehicleModuleCondition.Disabled ||
                store.Modules[currentIndex]?.Condition(VehicleModuleId.AmmunitionRack) >= VehicleModuleCondition.Disabled ||
                store.Refs[currentIndex].Tracked.Interaction.HasTraversal ||
                !store.Refs[currentIndex].Tracked.Tactical.GunAligned || !Plugin.CanSpawnVehicleProjectile || !weapon.TryConsume(mode))
            {
                if (shell != null) Entity.Spawner?.AddEntityToRemoveQueue(shell);
                return;
            }
            Body chassis = currentBody.FarseerBody;
            float direction = currentBody.Dir, scale = vehicle.Scale, pitch = currentHot.TurretPitch;
            pitch = MathF.Max(pitch, VehicleGunClearance.MinimumElevation(vehicle, store.Refs[currentIndex].Tracked.Tactical.WorldTurretYaw));
            float chassisAngle = currentBody.Rotation;
            Vector2 localPivot = VehicleGeometry.For(vehicle).Gun.WorldMountPivot(vehicle, submarineLocal: true);
            Vector2 localMuzzle = VehicleGeometry.For(vehicle).Gun.MuzzleWorld(vehicle, pitch, submarineLocal: true);
            Vector2 shotDirection = VehicleGeometry.For(vehicle).Gun.BarrelDirection(vehicle, pitch);
            float shotRotation = MathF.Atan2(shotDirection.Y, shotDirection.X);
            currentHot.WeaponCooldown = currentHot.WeaponCycle = ReloadSeconds(currentIndex, ref currentHot);
            weapon.ReloadRemaining = currentHot.WeaponCooldown;
            weapon.BeginCycle(WeaponCycleKind.Reload);
            VehicleFireSupport.OnShot(vehicle);
            store.Refs[currentIndex].Tracked.HeatBarrel(in ammunition);
            for (int seat = 0; seat < VehicleGeometry.For(vehicle).SeatCount; seat++)
                if (VostokVehicleRiderComponent.Occupant(vehicle, seat) is { IsDead: false })
                    store.Refs[currentIndex].Tracked.Tactical.Concuss(seat, seat == 1 ? .18f : .12f);
            chassis.ApplyLinearImpulse(-shotDirection * (ammunition.MassKg * ammunition.ReferenceMuzzleVelocityMetersPerSecond),
                ConvertUnits.ToSimUnits(localPivot));
            List<Body> ignoredBodies = new(2) { chassis };
            if (store.Cold[currentIndex].GunBody is { } gunBody) ignoredBodies.Add(gunBody);
            shell.Submarine = vehicle.Submarine;
            shell.body.Submarine = vehicle.Submarine;
            projectile.Launcher = vehicle;
            projectile.Attacker = gunner;
            projectile.Shoot(gunner, ConvertUnits.ToSimUnits(localPivot), ConvertUnits.ToSimUnits(localMuzzle),
                shotRotation, ignoredBodies, GameMain.NetworkMember?.IsServer == true);
            Vector2 worldMuzzle = VehicleGeometry.For(vehicle).Gun.MuzzleWorld(vehicle, pitch);
            VehicleImpactChannel.Emit(vehicle.ID, worldMuzzle, VehicleCosmeticEventKind.Shot,
                VehicleImpactChannel.PackAngle(shotDirection), VehicleShotSignature.Encode(in ammunition));
            if (vehicle.AiTarget is { } aiTarget) aiTarget.SoundRange = aiTarget.MaxSoundRange;
            VehicleBlastStun.Apply(worldMuzzle, 320f + 200f * VehicleShotSignature.Scale(VehicleShotSignature.Encode(in ammunition)), .3f + .25f * VehicleShotSignature.Scale(VehicleShotSignature.Encode(in ammunition)));
            if (shell.body is { Enabled: true } shellPhysics)
            {
                shellPhysics.FarseerBody.LinearVelocity = chassis.GetLinearVelocityFromWorldPoint(ConvertUnits.ToSimUnits(localMuzzle)) +
                    shotDirection * ammunition.MuzzleVelocityMetersPerSecond;
                shellPhysics.FarseerBody.IsBullet = true;
                if (!Plugin.RegisterVehicleProjectile(projectile, in ammunition))
                    Entity.Spawner?.AddItemToRemoveQueue(shell);
            }
        };

        if (vehicle.Submarine is { } sub)
        {
            Entity.Spawner.AddItemToSpawnQueue(prefab, spawnPivot, sub, onSpawned: launchShell);
        }
        else
        {
            Entity.Spawner.AddItemToSpawnQueue(prefab, spawnPivot, onSpawned: launchShell);
        }
    }

    internal float ReloadSeconds(int index, ref HotVehicleStepState hot)
    {
        VehicleGeometry geometry = hot.Spec.Geometry;
        if (geometry.Loading.Loaders == 0) return geometry.ReloadSeconds;
        Item vehicle = store.Refs[index].Item;
        int working = 0;
        if (store.Modules[index]?.Condition(VehicleModuleId.Loader) < VehicleModuleCondition.Disabled)
            for (int seat = VehicleSeats.Stations; seat < geometry.SeatCount; seat++)
                if (geometry.Seats[seat].Role == VehicleSeatRole.Loader &&
                    VostokVehicleRiderComponent.Occupant(vehicle, seat) is { IsDead: false, IsIncapacitated: false }) working++;
        return geometry.Loading.Reload(geometry.ReloadSeconds, working);
    }

    internal static bool IsLaid(ref HotVehicleStepState hot, ref VehicleSlotRefs refs, PhysicsBody body) => Laid(ref hot, ref refs, body);

    private static bool Laid(ref HotVehicleStepState hot, ref VehicleSlotRefs refs, PhysicsBody body)
    {
        VehicleGeometry geometry = hot.Spec.Geometry;
        if (geometry.Loading.Stationary && (body.LinearVelocity.LengthSquared() > .0025f || MathF.Abs(hot.Drive.BeltSpeed) > .05f)) return false;
        if (geometry.Artillery == null || refs.FireControl?.Snapshot.HasSolution != true) return true;
        return MathF.Abs(hot.TurretPitch - refs.FireControl.ResolveElevation(hot.TurretTarget)) <= geometry.Artillery.LayingTolerance &&
            MathF.Abs(hot.TurretVelocity) < .02f;
    }

    internal void Forget(int index)
    {
#if SERVER
        turretAimSequenceMask.Remove(index);
        weaponSequenceMask.Remove(index);
#endif
    }

    internal void Clear()
    {
#if SERVER
        turretAimSequenceMask.Clear(); weaponSequenceMask.Clear();
#endif
    }
}
