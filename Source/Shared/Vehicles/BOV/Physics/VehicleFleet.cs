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

internal sealed class VehicleFleet
{
    internal const Category VehicleCollisionCategory = Category.Cat6;
    internal const Category VehicleCollisionMask = Category.Cat1 | Category.Cat2 | Category.Cat3 | Category.Cat4 |
        Category.Cat5 | Category.Cat6 | Category.Cat7 | Category.Cat8 | Category.Cat9;
    private const uint PresentationIntervalTicks = 6u;
    private const float RotorNoiseRange = 9000f;

    private readonly VehicleFleetStore store = new();
    private readonly VehicleBodySystem bodies;
    private readonly VehicleGunSystem guns;
    private readonly VehicleModuleFailures failures;
    private readonly VehicleProjectileStrikes strikes;
#if CLIENT
    private readonly VehicleClientReplication replication;
#endif
#if SERVER
    private byte presentationSequence;
#endif

    internal VehicleFleet()
    {
        bodies = new VehicleBodySystem(store);
        guns = new VehicleGunSystem(store);
        failures = new VehicleModuleFailures(store);
        strikes = new VehicleProjectileStrikes(store);
#if CLIENT
        replication = new VehicleClientReplication(store, bodies);
#endif
    }

    internal VehicleGunSystem Guns => guns;
    internal VehicleBodySystem Bodies => bodies;
    internal VehicleProjectileStrikes Strikes => strikes;

    internal uint Generation(ushort id)
    {
        if (!store.Vehicles.TryGetHandle(id, out uint handle)) return 0;
#if CLIENT
        if (GameMain.NetworkMember?.IsClient == true)
        {
            VehicleTacticalState tactical = store.Refs[VehicleFleetStore.SlotFromHandle(handle)].Tracked?.Tactical;
            return tactical is { HasSnapshot: true } ? tactical.Epoch : 0;
        }
#endif
        return handle;
    }

    internal int SlotCount => store.Vehicles.SlotCount;
    internal bool IsActive(int index) => store.Vehicles.IsActive(index);
    internal Item ItemAt(int index) => store.Refs[index].Item;
    internal void AccountConditionLoss(Item vehicle, float before)
    {
        if (vehicle == null || !store.Vehicles.TryGetHandle(vehicle.ID, out uint handle)) return;
        int slot = VehicleFleetStore.SlotFromHandle(handle);
        if (!ReferenceEquals(store.Refs[slot].Item, vehicle)) return;
        ref float observed = ref store.Hot[slot].LastCondition;
        observed = ConditionDamageAccounting.ExcludeHandledLoss(observed, before, vehicle.Condition);
    }

    internal bool Teleport(Item vehicle, Vector2 targetWorld)
    {
        if (!VehicleFleetStore.IsAuthoritative || vehicle is not { Removed: false, body: { Enabled: true } } ||
            !float.IsFinite(targetWorld.X) || !float.IsFinite(targetWorld.Y) || !store.Vehicles.Contains(vehicle.ID)) return false;
        var train = new List<Item>();
        var cables = new List<Item>();
        VehicleTowService.Train(vehicle, train, cables);
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        foreach (Item member in train)
        {
            if (member is not { Removed: false, body: { Enabled: true } } || !store.Vehicles.Contains(member.ID)) return false;
            VehicleGeometry geometry = VehicleGeometry.For(member);
            float half = MathF.Max(MathF.Abs(geometry.FrontExtent), MathF.Abs(geometry.RearExtent)) * member.Scale;
            Vector2 at = member.WorldPosition - vehicle.WorldPosition;
            minX = MathF.Min(minX, at.X - half); maxX = MathF.Max(maxX, at.X + half);
            minY = MathF.Min(minY, at.Y); maxY = MathF.Max(maxY, at.Y + geometry.HullHeight * member.Scale);
        }
        float lift = VehicleGeometry.For(vehicle).HullHeight * vehicle.Scale;
        Vector2 offset = default;
        bool clear = false;
        for (int attempt = 0; attempt < 16 && !clear; attempt++)
        {
            Vector2 placed = targetWorld + new Vector2(0, lift * (1 + attempt * .5f));
            offset = placed - vehicle.WorldPosition;
            Vector2 frame = Hull.FindHull(placed, null)?.Submarine?.Position ?? Vector2.Zero;
            clear = Clear(new Vector2(placed.X + minX, placed.Y + minY) - frame, new Vector2(placed.X + maxX, placed.Y + maxY) - frame, train);
        }
        if (!clear) return false;

        foreach (Item member in train)
        {
            store.Vehicles.TryGetHandle(member.ID, out uint handle);
            int index = VehicleFleetStore.SlotFromHandle(handle);
            Vector2 destination = member.WorldPosition + offset;
            Hull hull = Hull.FindHull(destination, null);
            Submarine frame = hull?.Submarine;
            member.CurrentHull = hull; member.Submarine = frame; member.body.Submarine = frame;
            member.SetTransform(ConvertUnits.ToSimUnits(destination) - (frame?.SimPosition ?? Vector2.Zero), 0f, findNewHull: false);
            member.body.LinearVelocity = Vector2.Zero;
            member.body.AngularVelocity = 0f;
            store.Hot[index].Drive.Reset();
            store.Hot[index].Telemetry.Clear();
            store.Hot[index].TurretVelocity = 0;
            VehicleBodySystem.UpdateGunCollision(member, in store.Hot[index], ref store.Cold[index]);
            if (store.Refs[index].Tracked is { } tracked) tracked.Relocations++;
        }
        foreach (Item cable in cables)
            if (cable is { Removed: false, ParentInventory: null }) cable.Move(offset);
        foreach (Character character in Character.CharacterList)
        {
            if (character is not { Removed: false }) continue;
            bool carried = VostokVehicleRiderComponent.TryGetSeat(character, out Item ridden, out _) && train.Contains(ridden) ||
                VehicleBoardingService.TryGetVehicle(character, out Item climbed) && train.Contains(climbed);
            if (carried) character.TeleportTo(character.WorldPosition + offset);
        }
        return true;
    }

    private static bool Clear(Vector2 min, Vector2 max, List<Item> ignored)
    {
        if (GameMain.World == null) return false;
        Vector2 simMin = ConvertUnits.ToSimUnits(min), simMax = ConvertUnits.ToSimUnits(max);
        var bounds = new FarseerPhysics.Collision.AABB(simMin, simMax);
        bool blocked = false;
        GameMain.World.QueryAABB(fixture =>
        {
            if (fixture.IsSensor || fixture.Body == null || fixture.Body.UserData is Item item && ignored.Contains(item) ||
                (fixture.CollisionCategories & (Barotrauma.Physics.CollisionLevel | Barotrauma.Physics.CollisionWall | VehicleCollisionCategory)) == 0 ||
                fixture.Body.UserData is Character or Limb) return true;
            for (int ix = 0; ix <= 6 && !blocked; ix++)
                for (int iy = 0; iy <= 3 && !blocked; iy++)
                {
                    Vector2 sample = new(MathHelper.Lerp(simMin.X, simMax.X, ix / 6f), MathHelper.Lerp(simMin.Y, simMax.Y, iy / 3f));
                    if (fixture.TestPoint(ref sample)) blocked = true;
                }
            return !blocked;
        }, ref bounds);
        return !blocked;
    }
    internal uint HandleAt(int index) => store.Vehicles.HandleAt(index);
    internal ushort ItemIdAt(int index) => store.Vehicles.GetItemId(index);
    internal bool Contains(ushort itemId) => store.Vehicles.Contains(itemId);

    internal bool TryGetItem(ushort itemId, out Item vehicle)
    {
        vehicle = null;
        if (!store.Vehicles.TryGetHandle(itemId, out uint handle)) { return false; }
        vehicle = store.Refs[VehicleFleetStore.SlotFromHandle(handle)].Item;
        return vehicle is { Removed: false };
    }

    internal VehicleTelemetry StateAt(int index) => store.Hot[index].Telemetry;
    internal float TrackPhaseAt(int index) => store.Hot[index].TrackPhase;
    internal ushort TransmissionAt(int index) => VehiclePresentationCodec.PackTransmission(in store.Hot[index].Drive, store.Hot[index].Spec.Drivetrain.ShiftTime);
    internal sbyte TurretAimAt(int index) => store.Hot[index].Spec.Geometry.Gun.AimFromElevation(store.Hot[index].TurretPitch);
    internal byte WeaponModeAt(int index) => store.Refs[index].Weapon?.CurrentMode ?? (byte)0;
    internal byte RoundsAt(int index, byte mode) => store.Refs[index].Weapon?.Count(mode) ?? (byte)0;
    internal ushort MagazineAt(int index) => store.Refs[index].Weapon?.PackedMagazine ?? (ushort)0;
    internal VehicleModuleState ModulesAt(int index) => store.Modules[index];

    internal byte PackedWeaponModeAndCooldownAt(int index)
        => VehiclePresentationCodec.PackWeaponModeAndCooldown(
            WeaponModeAt(index),
            store.Refs[index].Weapon?.ReserveFeeding == true ? store.Refs[index].Weapon.ReserveFeedRemaining : store.Hot[index].WeaponCooldown,
            store.Refs[index].Weapon?.ReserveFeeding == true ? VostokVehicleWeaponComponent.ReserveFeedSeconds : Cycle(index));

    internal float GetLocalCooldownProgress(ushort itemId)
    {
        if (!store.Vehicles.TryGetHandle(itemId, out uint handle)) { return 1f; }
        int index = VehicleFleetStore.SlotFromHandle(handle);
        VostokVehicleWeaponComponent weapon = store.Refs[index].Weapon;
        if (weapon?.ReserveFeeding == true) return Math.Clamp(1 - weapon.ReserveFeedRemaining / VostokVehicleWeaponComponent.ReserveFeedSeconds, 0, 1);
        float remaining = store.Hot[index].WeaponCooldown;
        if (!float.IsFinite(remaining) || remaining <= 0f) { return 1f; }
        return Math.Clamp(1f - remaining / Cycle(index), 0f, 1f);
    }

    private float Cycle(int index) => MathF.Max(store.Hot[index].WeaponCycle, MathF.Max(store.Hot[index].WeaponCooldown, .1f));

    internal float GetLocalGunElevation(ushort itemId)
        => store.Vehicles.TryGetHandle(itemId, out uint handle) ? store.Hot[VehicleFleetStore.SlotFromHandle(handle)].TurretPitch : 0f;

    private static readonly Identifier VehicleTagId = "vostok_vehicle".ToIdentifier();
    internal void Register(Item item)
    {
        if (item == null || item.Removed || item.body == null || !item.HasTag(VehicleTagId) || store.Vehicles.Contains(item.ID)) { return; }
        VostokVehicleComponent component = item.GetComponent<VostokVehicleComponent>();
        if (component == null || component.Spec.Wheeled == null && !component.Spec.Geometry.IsRotorcraft) { return; }
        if (!VehicleProjectileCatalog.TryGetVehicle(item.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) { return; }
        uint handle = store.Vehicles.Add(item.ID);
        if (handle == 0) { return; }

        store.EnsureCapacity();
        int index = VehicleFleetStore.SlotFromHandle(handle);
        ref VehicleSlotRefs refs = ref store.Refs[index];
        refs.Item = item;
        refs.Driver = VostokVehicleRiderComponent.ControllerForSeat(item, 0);
        refs.Gunner = VostokVehicleRiderComponent.WeaponController(item);
        refs.Fuel = item.GetComponent<VostokVehicleFuelComponent>();
        refs.Weapon = item.GetComponent<VostokVehicleWeaponComponent>();
        refs.Tracked = component;
        refs.FireControl = new(item, in definition.FireControl);

        ref HotVehicleStepState hot = ref store.Hot[index];
        hot.Spec = component.Spec;
        hot.ResetHotRuntime();
        if (hot.Spec.Wheeled != null)
        {
            hot.Drive.WheelContacts ??= new WheelContact[WheelDriveline.Axles];
            component.TreadSnow ??= new TreadSnowState();
            if (component.Interaction.Cabin != null)
                component.Interaction.Hatches = new C4310Hatches(item, component);
        }
        if (refs.Weapon != null)
        {
            hot.WeaponCooldown = hot.WeaponCycle = refs.Weapon.ReloadRemaining;
            hot.TurretPitch = refs.Weapon.GunElevation;
            hot.TurretTarget = hot.Spec.Geometry.Gun.AimFromElevation(hot.TurretPitch);
        }
        hot.LastCondition = item.Condition;
        store.Modules[index] = component.Modules;
#if CLIENT
        store.PresentationMask.Remove(index);
#endif
        try
        {
            bodies.ConfigureCollision(index, item, ref hot, ref store.Cold[index]);
            VehicleBodySystem.EnsureTurretState(item, ref hot, ref store.Cold[index]);
        }
        catch (Exception failure)
        {
            Unbind(index);
            Vostok.Core.ModLog.Error($"BOV_COLLISION_BIND {item.ID}: {failure}");
        }
    }

    internal void Remove(Item item)
    {
        if (item == null || !store.Vehicles.TryGetHandle(item.ID, out uint handle)) { return; }
        Unbind(VehicleFleetStore.SlotFromHandle(handle), false);
    }

    internal void Scan()
    {
        for (int i = 0; i < Item.ItemList.Count; i++) { Register(Item.ItemList[i]); }
    }

    internal void Clear()
    {
        for (int i = 0; i < store.Vehicles.SlotCount; i++)
        {
            if (store.Vehicles.IsActive(i)) { Unbind(i); }
        }
        store.Clear();
#if SERVER
        presentationSequence = 0;
#endif
        guns.Clear();
        bodies.Clear();
    }

    internal void Step(float fixedDeltaTime)
    {
        if (Screen.Selected is not GameScreen || GameMain.World == null || GameMain.GameSession?.GameMode?.Paused == true ||
            !float.IsFinite(fixedDeltaTime) || fixedDeltaTime <= 0f)
        {
            return;
        }

        store.Tick++;
#if SERVER
        store.Vehicles.UpdateNetworkFailsafe(store.Tick);
#endif

        int slotCount = store.Vehicles.SlotCount;
        for (int i = 0; i < slotCount; i++)
        {
            if (!store.Vehicles.IsActive(i)) { continue; }
            ref VehicleSlotRefs refs = ref store.Refs[i];
            Item vehicle = refs.Item;
            if (vehicle == null || vehicle.Removed || vehicle.body == null)
            {
                Unbind(i, false);
                continue;
            }

            ref HotVehicleStepState hot = ref store.Hot[i];
            if (refs.Tracked.Rotor is { } rotorFrame) rotorFrame.SyncWorldScale(vehicle.Scale, hot.Spec.Geometry.NominalScale);
            refs.Tracked.Interaction.Hatches?.Step(fixedDeltaTime);
            if (VehicleFleetStore.IsAuthoritative) refs.Tracked.Tactical.Step(fixedDeltaTime);
            else refs.Tracked.Tactical.PredictPose(fixedDeltaTime);
            VehicleBodySystem.EnsureCollisionGeometry(vehicle, ref hot, ref store.Cold[i]);
            VehicleBodySystem.EnsureTurretState(vehicle, ref hot, ref store.Cold[i]);
            VehicleBodySystem.EnsureWreckCollision(vehicle, ref hot, ref store.Cold[i]);
            store.Cold[i].GroundPayload?.Update(vehicle, ref hot);
            VehicleBodySystem.EnsureMassProperties(ref hot, vehicle.body.FarseerBody);
            failures.ObserveStructuralDamage(i, ref hot, vehicle);

            VehicleModuleState modules = store.Modules[i];
#if CLIENT
            if (GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(vehicle.ID, out VehicleModuleState receivedModules))
            { modules = receivedModules; store.Modules[i] = receivedModules; }
#endif
            if (VehicleFleetStore.IsAuthoritative) VehicleCrewModules.Refresh(vehicle, modules);
            if (refs.Tracked.Rotor is { } rotor && modules != null)
            {
                RotorcraftSectionSystem.Observe(vehicle, refs.Tracked, rotor, modules, ref store.Cold[i]);
                if (VehicleFleetStore.IsAuthoritative) RotorcraftContacts.SyncBlades(rotor, modules);
            }
            Controller controller = CanDrive(VostokVehicleRiderComponent.Occupant(vehicle, 0), modules) ? refs.Driver : null;
            ushort driverId = controller?.User?.ID ?? (ushort)0;
            if (driverId != hot.LastDriverId) ResetDriver(i, driverId);

            refs.Gunner = VostokVehicleRiderComponent.WeaponController(vehicle);
            ushort gunnerId = refs.Gunner?.User?.ID ?? (ushort)0;
            guns.SyncGunner(i, ref hot, refs.Weapon, gunnerId);
            VehicleDamageState damage = VehicleDamageModel.Resolve(vehicle, store.Modules[i]);
            if (refs.Tracked.Rotor != null)
            {
                if (VehicleFleetStore.IsAuthoritative)
                {
                    Character flightGunner = refs.Gunner?.User is { Removed: false, IsDead: false, IsIncapacitated: false } operatorCharacter ? operatorCharacter : null;
                    Character pilot = controller?.User is { Removed: false, IsDead: false, IsIncapacitated: false } driver ? driver :
                        flightGunner != null && VehicleRotorChannel.CanFly(vehicle, flightGunner) ? flightGunner : null;
                    refs.Tracked.AcceptStoreOwner(flightGunner);
                    refs.Tracked.AcceptRotorOwner(pilot);
                }
#if CLIENT
                if (vehicle.Condition <= 0f || !VehicleSensorSystem.LocalOperator(vehicle)) refs.Tracked.Rotor.Stores.SelectionChoice.Cancel();
                if (!RotorcraftInputSampler.Flying(vehicle, out _)) refs.Tracked.Rotor.Stores.SalvoChoice.Cancel();
                if (GameMain.NetworkMember != null)
                {
                    replication.StepRotorcraftClient(i, ref hot, vehicle, controller, fixedDeltaTime);
                    VehicleBodySystem.EnsureCollisionGeometry(vehicle, ref hot, ref store.Cold[i]);
                    VehicleBodySystem.UpdateGunCollision(vehicle, in hot, ref store.Cold[i]);
                    continue;
                }
                RotorcraftInputSampler.SampleLocal(vehicle, refs.Tracked.Rotor);
                Controller localGunner = VostokVehicleRiderComponent.ControllerForSeat(vehicle, VostokVehicleRiderComponent.WeaponStation(vehicle));
                if (localGunner?.User == Character.Controlled && VehicleTurretAim.TrySample(vehicle, localGunner, out sbyte rotorAim)) hot.TurretTarget = rotorAim;
#endif
                RotorcraftDynamics.Step(vehicle, refs.Tracked, modules, refs.Fuel, store.GroundProbe, store.Cold[i].RotorHull, ref hot, fixedDeltaTime);
                VehicleBodySystem.EnsureCollisionGeometry(vehicle, ref hot, ref store.Cold[i], true);
                VehicleBodySystem.UpdateGunCollision(vehicle, in hot, ref store.Cold[i]);
                refs.Tracked.Rotor.Countermeasures.Step(fixedDeltaTime);
                AircraftStoreLauncher.Step(vehicle, refs.Tracked, fixedDeltaTime);
                StepArmament(i, ref hot, ref refs, vehicle, modules, refs.Fuel, refs.Tracked.Rotor.State.Power.AnyRunning, fixedDeltaTime);
                continue;
            }

#if CLIENT
            if (GameMain.NetworkMember != null)
            {
                replication.StepMultiplayerClient(i, ref hot, vehicle, controller, driverId, in damage, fixedDeltaTime);
                VehicleBodySystem.UpdateGunCollision(vehicle, in hot, ref store.Cold[i]);
                continue;
            }

            bool driving = VehicleInputSampler.TrySample(vehicle, controller, out sbyte localThrottle, out byte localBrake, out sbyte localSteering);
            if (driving)
            {
                store.Vehicles.SetInput(store.Vehicles.HandleAt(i), localThrottle, localBrake * (1f / 255f), localSteering);
                if ((localThrottle != 0 || localBrake != 0 || localSteering != 0) && vehicle.body?.FarseerBody is { Awake: false } farseer)
                {
                    farseer.Awake = true;
                }
            }
            else { store.Vehicles.ClearDirectInput(i); }

            Controller gunner = refs.Gunner;
            if (gunner?.User == Character.Controlled && VehicleTurretAim.TrySample(vehicle, gunner, out sbyte localAim))
            {
                hot.TurretTarget = localAim;
            }
#endif

            VostokVehicleFuelComponent fuel = refs.Fuel;
            if (refs.Tracked.Ignition.MovementIntent(store.Vehicles.GetThrottle(i) != 0) && !refs.Tracked.Ignition.Requested && refs.Driver?.User != null)
                VehicleIgnition.Command(refs.Driver.User, vehicle, true);
            bool engineRunning = refs.Tracked.Ignition.Advance(refs.Tracked,
                fuel is not { HasFuel: false }, damage.EngineOutput, fixedDeltaTime);
            float fuelLeak = modules?.ResolvePerformance().FuelLeak == true
                ? (1f - modules.Health(VehicleModuleId.FuelTank)) * VehicleFuelModel.MaximumLeakUnitsPerSecond : 0f;
#if SERVER
            fuel?.Advance(engineRunning, hot.Telemetry.EngineLoad, fuelLeak, fixedDeltaTime);
#else
            if (GameMain.NetworkMember == null) { fuel?.Advance(engineRunning, hot.Telemetry.EngineLoad, fuelLeak, fixedDeltaTime); }
#endif
            engineRunning &= fuel is not { HasFuel: false };
            if (fuel is { HasFuel: false }) refs.Tracked.IgnitionOn = false;
            float drive = engineRunning ? store.Vehicles.GetThrottle(i) : 0f;
            float stop = store.Vehicles.GetBrake(i);
            float turn = store.Vehicles.GetSteering(i);
            refs.Tracked.Steering.ResolveControls(ref turn, ref drive, ref stop,
                damage.EngineOutput * damage.TransmissionEfficiency, driverId != 0, engineRunning, in hot.Telemetry, hot.Spec.Wheeled != null);
            if (driverId == 0 && !store.Vehicles.HasDirectInput(i))
            {
                drive = turn = 0;
                stop = VehicleTowService.UnoccupiedBrake(vehicle, ref hot.Drive);
            }
            refs.Tracked.Interaction.HoldForTraversal(ref drive, ref turn, ref stop, 1);
            WheeledDynamics.Step(vehicle, in hot.Spec, in damage, store.GroundProbe, drive, stop, fixedDeltaTime,
                ref hot.Drive, out hot.Telemetry, engineRunning, refs.Tracked.Steering.Projection);
            refs.Tracked.Steering.Step(vehicle, turn, drive, stop, engineRunning, in damage, in hot.Spec.Drivetrain,
                ref hot.Drive, in hot.Telemetry, fixedDeltaTime);
            VehicleBodySystem.EnsureCollisionGeometry(vehicle, ref hot, ref store.Cold[i]);
            VehicleBodySystem.EnsureMassProperties(ref hot, vehicle.body.FarseerBody);
            hot.Telemetry.FuelPercent = fuel == null
                ? byte.MaxValue
                : (byte)Math.Clamp((int)MathF.Round(fuel.Fraction * byte.MaxValue), fuel.HasFuel ? 1 : 0, byte.MaxValue);
            StepArmament(i, ref hot, ref refs, vehicle, modules, fuel, engineRunning, fixedDeltaTime);
            AdvanceTrackPhase(ref hot, vehicle, fixedDeltaTime);
            if (WheeledDiagnostics.Streaming && hot.Spec.Wheeled != null && store.Tick % 120u == 0)
                Vostok.Core.ModLog.Message(WheeledDiagnostics.Describe(vehicle, in hot.Telemetry, hot.Drive.EngineTorque, hot.Drive.ClutchTorque));
        }

#if SERVER
        if (store.Tick % VehicleMotionChannel.IntervalTicks == 0u) VehicleMotionChannel.SendFleet(this, store.Tick);
        if (store.Tick % VehicleRotorChannel.IntervalTicks == 0u) VehicleRotorChannel.SendFleet(this, store.Tick);
        if (store.Tick % VehicleSensorChannel.IntervalTicks == 0u) VehicleSensorChannel.SendFleet(this, store.Tick);
        if (store.Tick % PresentationIntervalTicks == 0u)
        {
            VehicleIgnitionChannel.SendFleet(this);
            if (store.Tick % 300u == 0) VehicleDecalChannel.SendBaseline(this);
            VehiclePresentationChannel.SendFleet(this, ++presentationSequence);
            VehicleModuleChannel.SendFleet(this, store.Tick % 300u == 0u);
            VehicleCrewStateChannel.SendFleet(this, store.Tick % 300u == 0u);
            VehicleFireControlChannel.SendFleet(this, store.Tick);
        }
#endif
    }

    private void StepArmament(int i, ref HotVehicleStepState hot, ref VehicleSlotRefs refs, Item vehicle, VehicleModuleState modules,
        VostokVehicleFuelComponent fuel, bool engineRunning, float fixedDeltaTime)
    {
        refs.FireControl.Step(fixedDeltaTime, hot.TurretTarget, refs.Weapon?.CurrentMode ?? 0, engineRunning, modules);
        if (refs.Tracked.Interaction.HasTraversal) hot.TurretVelocity = 0;
        else hot.Spec.Geometry.Gun.AdvanceElevationServo(ref hot.TurretPitch, ref hot.TurretVelocity,
            refs.FireControl.ResolveElevation(hot.TurretTarget), fixedDeltaTime);
        guns.UpdateWeapon(i, ref hot, ref refs, vehicle, fixedDeltaTime);
        if (VehicleFleetStore.IsAuthoritative) VehicleAutomaticGun.FireHeld(vehicle, refs.Gunner?.User, refs.Tracked);
        if (refs.Weapon != null)
        {
            refs.Weapon.ReloadRemaining = hot.WeaponCooldown;
            refs.Weapon.GunElevation = hot.TurretPitch;
        }
        VehicleBodySystem.UpdateGunCollision(vehicle, in hot, ref store.Cold[i]);
        bool moduleFire = failures.UpdateModuleFailures(i, vehicle, refs.Weapon, fuel, fixedDeltaTime);
        refs.Tracked.AdvanceThermal(hot.Telemetry.EngineRpm, hot.Telemetry.EngineLoad, engineRunning, moduleFire, fixedDeltaTime);
        hot.Telemetry.EngineTemperatureC = refs.Tracked.EngineTemperatureC;
        hot.Telemetry.BarrelTemperatureC = refs.Tracked.BarrelTemperatureC;
        if (VehicleFleetStore.IsAuthoritative && vehicle.AiTarget is { } aiTarget)
        {
            float engineNoise = engineRunning ? 1000f + Math.Clamp(hot.Telemetry.EngineLoad, 0, 1) * 3000f : 0;
            float motionNoise = refs.Tracked.Rotor != null
                ? refs.Tracked.Rotor.State.Power.RotorSpeed / hot.Spec.Geometry.Rotorcraft.Rotor.NominalSpeed * RotorNoiseRange
                : Math.Clamp(MathF.Abs(hot.Telemetry.BeltSpeed) / hot.Spec.Drivetrain.MaxSpeed, 0, 1) * 2500f;
            aiTarget.SoundRange = MathF.Max(aiTarget.SoundRange, MathF.Max(refs.Tracked.Interaction.Cabin?.Honking == true ? 6500f : engineNoise, motionNoise));
        }
        hot.LastCondition = vehicle.Condition;
    }

    internal bool SetInput(uint handle, float throttle, float brake) => store.Vehicles.SetInput(handle, throttle, brake);
    private static bool CanDrive(Character character, VehicleModuleState modules) =>
        character is { Removed: false, IsDead: false, IsIncapacitated: false, IsRagdolled: false, CanInteract: true, Stun: <= 0 } &&
        (modules == null || modules.Condition(VehicleModuleId.Driver) < VehicleModuleCondition.Disabled);

    internal void ResetDriver(Item vehicle, ushort driverId)
    {
        if (!store.Vehicles.TryGetHandle(vehicle.ID, out uint handle)) return;
        int index = VehicleFleetStore.SlotFromHandle(handle);
        if (store.Refs[index].Item == vehicle) ResetDriver(index, driverId);
    }

    private void ResetDriver(int index, ushort driverId)
    {
        ref VehicleSlotRefs refs = ref store.Refs[index];
        refs.Tracked?.Steering?.CancelAutomatic();
        if (refs.Tracked?.Interaction.Cabin != null && VehicleFleetStore.IsAuthoritative) WheeledDrive.Neutral(ref store.Hot[index].Drive);
        store.Vehicles.ResetNetworkInput(index);
        store.Vehicles.ClearDirectInput(index);
#if SERVER
        refs.InputOwner = null;
#else
        store.PresentationMask.Remove(index);
        store.Hot[index].LastPresentationSequence = 0;
#endif
        store.Hot[index].LastDriverId = driverId;
    }

    internal ushort DriverAt(int index)
    {
        Character driver = VostokVehicleRiderComponent.Occupant(store.Refs[index].Item, 0);
        return CanDrive(driver, store.Modules[index]) ? driver.ID : (ushort)0;
    }
    internal byte InputAckAt(int index) => store.Vehicles.InputAck(index);

#if SERVER
    internal bool AcceptInput(Client client, in VehicleInputPacket packet)
    {
        if (client?.Character is not { } character ||
            !store.Vehicles.TryGetHandle(packet.ItemId, out uint handle))
        {
            return false;
        }
        store.EnsureCapacity();
        int index = VehicleFleetStore.SlotFromHandle(handle);
        ref VehicleSlotRefs refs = ref store.Refs[index];
        Item item = refs.Item;
        if (refs.InputOwner != null && !VehicleCharacterOwnership.StillControls(refs.InputOwner, refs.Driver?.User))
            ResetDriver(index, 0);
        if (item is not { Removed: false, Condition: > 0, body: { Enabled: true } } || VostokVehicleRiderComponent.Occupant(item, 0) != character ||
            !CanDrive(character, store.Modules[index]) || !VehicleCharacterOwnership.StillControls(client, character)) return false;
        ref HotVehicleStepState hot = ref store.Hot[index];
        if (hot.LastDriverId != character.ID || !ReferenceEquals(refs.InputOwner, client))
        {
            ResetDriver(index, character.ID);
            refs.InputOwner = client;
        }
        bool accepted = store.Vehicles.SetNetworkInput(handle, packet.Sequence, packet.Throttle, packet.Brake, store.Tick, packet.Steering);

        if (accepted) refs.Tracked.Steering.ObserveRequest(packet.Steering,
            !packet.Brake && refs.Tracked.Ignition.State == VehicleIgnitionState.Running && refs.Fuel is not { HasFuel: false });
        if (accepted && (packet.Throttle != 0 || packet.Brake || packet.Steering != 0)) item.body.FarseerBody.Awake = true;
        return accepted;
    }

#endif
    internal bool TryGetMissionStatus(ushort itemId, out VehicleMissionStatus status)
    {
        status = default;
        if (!store.Vehicles.TryGetHandle(itemId, out uint handle)) return false;
        store.EnsureCapacity();
        int index = VehicleFleetStore.SlotFromHandle(handle);
        ref VehicleSlotRefs refs = ref store.Refs[index];
        ref HotVehicleStepState hot = ref store.Hot[index];
        if (refs.Item is not { Removed: false, body: not null } || refs.FireControl == null) return false;
        VehicleFireControlSnapshot snapshot = refs.FireControl.Snapshot;
        bool laid = refs.FireControl.Mission && snapshot.HasSolution && VehicleGunSystem.IsLaid(ref hot, ref refs, refs.Item.body);
        byte mode = refs.Weapon?.CurrentMode ?? 0;
        status = new VehicleMissionStatus(snapshot.HasSolution, laid, hot.WeaponCooldown, mode == 0 ? 0 : refs.Weapon.ReadyFor(mode), mode,
            refs.Gunner?.User != null, snapshot.Elevation, hot.TurretPitch);
        return true;
    }

    internal void SetMissionTarget(ushort itemId, Vector2? worldTarget, in VehicleMeteoState air)
    {
        if (!store.Vehicles.TryGetHandle(itemId, out uint handle)) return;
        store.Refs[VehicleFleetStore.SlotFromHandle(handle)].FireControl?.SetMission(worldTarget, in air);
    }

    internal bool TryFireMission(ushort itemId)
    {
        if (!store.Vehicles.TryGetHandle(itemId, out uint handle)) return false;
        store.EnsureCapacity();
        int index = VehicleFleetStore.SlotFromHandle(handle);
        ref VehicleSlotRefs refs = ref store.Refs[index];
        ref HotVehicleStepState hot = ref store.Hot[index];
        if (refs.Weapon == null || refs.Gunner?.User is not { IsDead: false, Removed: false } || hot.PendingWeaponFire != 0) return false;
        byte mode = refs.Weapon.CurrentMode != 0 ? refs.Weapon.CurrentMode : refs.Weapon.FirstLoadedMode();
        if (mode == 0) return false;
        if (refs.Weapon.CurrentMode == 0) refs.Weapon.Select(mode);
        hot.QueuedWeaponMode = mode; hot.PendingWeaponFire = 1;
        return true;
    }

    internal bool TryGetFireControl(ushort itemId, out VehicleFireControlSnapshot snapshot)
    {
        snapshot = default;
        if (!store.Vehicles.TryGetHandle(itemId, out uint handle)) return false;
        VehicleFireControl control = store.Refs[VehicleFleetStore.SlotFromHandle(handle)].FireControl;
        if (control == null) return false;
        snapshot = control.Snapshot;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void AdvanceTrackPhase(ref HotVehicleStepState hot, Item vehicle, float deltaTime)
    {
        if (vehicle.Scale <= 0f) { return; }
        float speed = hot.Drive.BeltSpeed;
        if (MathF.Abs(vehicle.GetComponent<VostokVehicleComponent>()?.Steering.YawRate ?? 0) > .0001f) speed = 0;
        if (!float.IsFinite(speed)) { return; }
        float travel = ConvertUnits.ToDisplayUnits(speed) * deltaTime / vehicle.Scale;
        if (!float.IsFinite(travel)) { return; }
        float phase = (hot.TrackPhase - travel) % hot.Spec.Geometry.LinkPitch;
        hot.TrackPhase = phase < 0f ? phase + hot.Spec.Geometry.LinkPitch : phase;
    }

    internal ReadOnlySpan<WheelContact> TruckContacts(ushort itemId) =>
        store.Vehicles.TryGetHandle(itemId, out uint handle) ? store.Hot[VehicleFleetStore.SlotFromHandle(handle)].Drive.WheelContacts : default;

    internal string DescribeTruck(ushort itemId)
    {
        if (!store.Vehicles.TryGetHandle(itemId, out uint handle)) return null;
        int index = VehicleFleetStore.SlotFromHandle(handle);
        ref HotVehicleStepState hot = ref store.Hot[index];
        return WheeledDiagnostics.Describe(store.Refs[index].Item, in hot.Telemetry, hot.Drive.EngineTorque, hot.Drive.ClutchTorque);
    }

    internal bool TryGetItemState(ushort itemId, out VehicleTelemetry state)
    {
        state = default;
        if (!store.Vehicles.TryGetHandle(itemId, out uint handle)) { return false; }
        state = store.Hot[VehicleFleetStore.SlotFromHandle(handle)].Telemetry;
        return true;
    }

    internal bool TryGetModuleState(ushort itemId, out VehicleModuleState state)
    {
        state = null;
        if (!store.Vehicles.TryGetHandle(itemId, out uint handle)) { return false; }
        state = store.Modules[VehicleFleetStore.SlotFromHandle(handle)];
        return state != null;
    }

    private void Unbind(int index, bool restoreCollision = true)
    {
        if (!store.Vehicles.IsActive(index)) { return; }
        ref VehicleSlotRefs refs = ref store.Refs[index];
        ref HotVehicleStepState hot = ref store.Hot[index];
        ref ColdVehicleBindingState cold = ref store.Cold[index];
        Item item = refs.Item;
        if (refs.Tracked != null)
        {
            if (refs.Tracked.Interaction.Hatches is { } doors) refs.Tracked.OpenTruckDoors = doors.OpenMask;
            refs.Tracked.Interaction.Hatches = null;
        }
#if CLIENT
        item?.GetComponent<VostokVehicleVisualComponent>()?.StopPresentation();
#endif
        if (VehicleFleetStore.IsAuthoritative && item != null && refs.Tracked?.TreadSnow is { Authoritative: true } ts)
        {
            Vostok.Weather.SnowPayload remaining = default;
            for (int c = 0; c < ts.Cells.Length; c++)
            {
                ref readonly TreadCell cell = ref ts.Cells[c];
                if (cell.Mass > 0 && cell.Volume > 0)
                    remaining.Add(cell.Material());
            }
            for (int i = 0; i < ts.Pending.Length; i++)
            {
                remaining.Add(ts.Pending[i]);
                remaining.Add(ts.Incoming[i]);
            }
            if (remaining.Mass > 0) WeatherBridge.ReleaseWheelSnow(item.WorldPosition, default, 0f, ref remaining);
            ts.Reset();
        }
        if (item != null) RotorWashField.Remove(item.ID);
        bodies.Release(index, restoreCollision);

        store.Vehicles.RemoveAt(index);
        refs = default;
        hot = default;
        hot.Drive.Reset();
        hot.Telemetry.Clear();
        cold = default;
        store.Modules[index] = null;
        guns.Forget(index);
#if CLIENT
        store.PresentationMask.Remove(index);
#endif
    }
}
