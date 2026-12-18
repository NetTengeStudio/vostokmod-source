using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleRiderComponent : ItemComponent, IHumanoidPoseSource
{
    private const float ExitClearanceDisplay = 80f, ExposedHatchFraction = .55f;
#if CLIENT
    private const float HiddenRefreshTime = 0.15f;
#endif

    private static readonly Dictionary<Character, VostokVehicleRiderComponent> seatOwner = new();
    private static readonly Dictionary<Item, Controller[]> controllerCache = new();
    private readonly Vector2 seatOffset;
    private readonly Vector2 opticOffset;
    private readonly int controllerIndex;
    private const float MinimumZoomFactor = .3f;
    private readonly float minZoomFactor;
    private readonly float maxZoomFactor;
    private Controller controller;
    private Character rider;
    private Vector2 preBoardPosition;
#if SERVER
    private Barotrauma.Networking.Client seatedOwner;
#endif
#if CLIENT
    private float priorInvisibleTimer;
    private double boardedAt;
#endif

    public VostokVehicleRiderComponent(Item item, ContentXElement element) : base(item, element)
    {
        name = "VehicleRiderComponent";
        seatOffset = new Vector2(ReadOffset(element, "seatx", 0f), ReadOffset(element, "seaty", 145f));
        opticOffset = new Vector2(ReadOffset(element, "opticx", seatOffset.X), ReadOffset(element, "opticy", seatOffset.Y));
        controllerIndex = Math.Clamp(element.GetAttributeInt("seatindex", 0), 0, VehicleSeats.Max - 1);
        float defaultMinZoom = controllerIndex == 0 ? 0.95f : 0.70f;
        float defaultMaxZoom = controllerIndex == 0 ? 1.25f : 1.85f;
        float minimum = element.GetAttributeFloat("minzoom", defaultMinZoom);
        float maximum = element.GetAttributeFloat("maxzoom", defaultMaxZoom);
        minZoomFactor = float.IsFinite(minimum) ? Math.Clamp(minimum, MinimumZoomFactor, 2.5f) : defaultMinZoom;
        maxZoomFactor = float.IsFinite(maximum) ? Math.Clamp(maximum, minZoomFactor, 4f) : MathF.Max(minZoomFactor, defaultMaxZoom);
        IsActive = true;
    }

    public override void OnItemLoaded()
    {
        base.OnItemLoaded();
        if (controllerIndex < 10 && item.GetComponent<VostokVehicleComponent>()?.Interaction.Cabin is { } cab)
            cab.Stations[controllerIndex] = this;
    }

    private static float ReadOffset(ContentXElement source, string name, float fallback)
    {
        float value = source.GetAttributeFloat(name, fallback);
        return float.IsFinite(value) && MathF.Abs(value) <= 2000f ? value : fallback;
    }

    internal static bool IsSeated(Character character) => TryGetSeat(character, out _, out _);

    internal static void DetachForTraversal(Character character, Item vehicle)
    {
        if (seatOwner.TryGetValue(character, out var owner) && owner.item == vehicle) owner.Detach();
    }

    internal static void ReleaseUnavailable(Character character)
    {
        if (seatOwner.TryGetValue(character, out var owner)) owner.ReleaseUnavailable();
    }

    private static void Clear(Controller station, Character user, bool leaving)
    {
        if (station == null || station.User != user) return;
        if (leaving && user is { Removed: false, AnimController: not null }) station.CancelUsing(user);
        station.User = null;
        station.IsActive = false;
        if (leaving && user is { Removed: false } && user.SelectedItem == station.Item) user.SelectedItem = null;
    }

    private void Detach(bool transfer = false)
    {
        Character user = rider;
        if (user == null) return;
        rider = null;
#if SERVER
        seatedOwner = null;
#endif
        if (!seatOwner.TryGetValue(user, out var owner) || owner != this) return;
        seatOwner.Remove(user);
        Clear(controller, user, !transfer);
        if (!transfer && !user.Removed && user.SelectedItem == item) user.SelectedItem = null;
        if (controllerIndex == 0) Plugin.ResetDriver(item);
        if (!transfer) HumanoidPoseDriver.Release(user, this);
#if CLIENT
        RestoreVisibility(user);
#endif
    }

    private void ReleaseUnavailable()
    {
        Character user = rider;
        Detach();
        if (!VehicleFleetStore.IsAuthoritative || user is not { Removed: false, AnimController.Collider: not null } ||
            item.body is not { Removed: false }) return;
        if (C4310Passage.IsTruck(item)) C4310Passage.Recover(item, user, controllerIndex, preBoardPosition);
        else if (VehicleGeometry.For(item).DoorGeometry == null && TryFindExitPosition(user, out Vector2 exit))
            ApplyServerExit(user, exit, VehicleCrewPoses.PointVelocity(item, exit, user) + (user.Submarine?.Velocity ?? Vector2.Zero));
    }

    internal static bool Enclosed(Character character) => IsSeated(character) && !Exposed(character);

    internal static bool Exposed(Character character) => IsSeated(character) && seatOwner.TryGetValue(character, out var owner) &&
        owner.controllerIndex == 2 && owner.item.GetComponent<VostokVehicleComponent>() is { TurretDetached: false } tracked &&
        tracked.Spec.Geometry.Tactical.CommanderGun && tracked.Tactical.HatchFraction > ExposedHatchFraction;

    Item IHumanoidPoseSource.Frame(Character character) => character == rider ? item : null;

    bool IHumanoidPoseSource.Evaluate(Character character, HumanoidSkeleton skeleton, float deltaTime, ref HumanoidPose pose)
    {
        if (character != rider || item.Removed || item.body is not { Enabled: true }) return false;
        if (Exposed(character) && item.GetComponent<VostokVehicleComponent>() is { } tracked)
            VehicleCrewPoses.Commander(skeleton, character, item, tracked.Tactical,
                (tracked.Tactical.HatchFraction - ExposedHatchFraction) / (1 - ExposedHatchFraction), ref pose, deltaTime);
        else if (VehicleGeometry.For(item) is { IsRotorcraft: true } geometry && controllerIndex < geometry.SeatCount && float.IsFinite(geometry.Seats[controllerIndex].Headroom))
            VehicleCrewPoses.Cockpit(skeleton, character, item, SeatWorldPosition(), VehiclePoseSockets.HatchWorld(item, controllerIndex),
                SeatPoint(SeatLocal(item, controllerIndex).X, geometry.Seats[controllerIndex].Headroom), NoseFacing(), ref pose,
                geometry.Seats[controllerIndex].Role is VehicleSeatRole.Driver or VehicleSeatRole.Gunner, geometry.Seats[controllerIndex].SeatDepth, deltaTime);
        else VehicleCrewPoses.Seated(skeleton, character, item, SeatWorldPosition(), character.AnimController.Dir, ref pose, deltaTime);
        return true;
    }

    internal static void GetZoomLimits(Item vehicle, int seat, out float minZoom, out float maxZoom)
    {
        if (vehicle != null)
            for (int i = 0; i < vehicle.Components.Count; i++)
                if (vehicle.Components[i] is VostokVehicleRiderComponent owner && owner.controllerIndex == seat)
                {
                    minZoom = owner.minZoomFactor;
                    maxZoom = owner.maxZoomFactor;
                    return;
                }
        minZoom = seat == 0 ? 0.95f : 0.70f;
        maxZoom = seat == 0 ? 1.25f : 1.85f;
    }

    internal static Vector2 SeatLocal(Item vehicle, int seat)
    {
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        if (geometry.CrewVisibleSeated && (uint)seat < (uint)geometry.SeatCount)
            return new Vector2(geometry.Seats[seat].Seating.X, geometry.Seats[seat].Seating.Y);
        for (int i = 0; i < vehicle.Components.Count; i++)
            if (vehicle.Components[i] is VostokVehicleRiderComponent owner && owner.controllerIndex == seat) return owner.seatOffset;
        return VehicleAccessGeometry.HatchLocal(vehicle, (byte)seat);
    }

    internal static Vector2 OpticWorldPosition(Item vehicle, int seat)
    {
        for (int i = 0; i < vehicle.Components.Count; i++)
            if (vehicle.Components[i] is VostokVehicleRiderComponent owner && owner.controllerIndex == seat)
                return owner.SeatPoint(owner.opticOffset.X, owner.opticOffset.Y);
        return vehicle.WorldPosition;
    }

    internal static bool PrepareExit(Item vehicle, Character character) =>
        TryGetSeat(character, out Item ride, out _) && ride == vehicle && seatOwner[character].TryFindExitPosition(character, out _);

    private static VostokVehicleRiderComponent Station(Item vehicle, Controller target)
    {
        if (target == null) return null;
        for (int i = 0; i < vehicle.Components.Count; i++)
            if (vehicle.Components[i] is VostokVehicleRiderComponent station &&
                ControllerForSeat(vehicle, station.controllerIndex) == target) return station;
        return null;
    }

    internal static bool TryMount(Item vehicle, Character character, Controller target)
    {
        if (!VehicleFleetStore.IsAuthoritative || character is not { IsDead: false, Removed: false, AnimController: HumanoidAnimController } ||
            Station(vehicle, target) is not { } owner || target.User is { Removed: false } other && other != character ||
            owner.rider != null && owner.rider != character || !VehicleBoardingService.AvailableTo(vehicle, owner.controllerIndex, character)) return false;
        if (seatOwner.TryGetValue(character, out var previous))
        {
            if (previous.item != vehicle || !IsSeated(character)) return false;
            if (previous == owner) return true;
            if (C4310Passage.IsTruck(vehicle) && ((previous.controllerIndex < 2) != (owner.controllerIndex < 2) ||
                !character.CanInteract || character.Stun > 0 || character.IsRagdolled || !C4310Passage.Stationary(vehicle))) return false;
        }
        owner.Board(character, target);
        return true;
    }

    internal static void CommitSeat(Item vehicle, Character character)
    {
        foreach (Controller target in GetControllers(vehicle))
            if (target.User == character && Station(vehicle, target) is { } owner)
            {
                if (owner.rider != character) owner.Board(character, target);
                return;
            }
    }

    internal static bool RestoreSeat(Item vehicle, Character character, int seat)
    {
        Controller target = ControllerForSeat(vehicle, seat);
        if (target == null || target.User != null && target.User != character || Station(vehicle, target) is not { rider: null } owner ||
            seatOwner.ContainsKey(character)) return false;
        owner.Board(character, target);
        return true;
    }

#if CLIENT
    internal static void ApplyRoster(Item vehicle, in VehicleCrewRoster roster)
    {
        if (roster.Count != VehicleGeometry.For(vehicle).SeatCount || vehicle.body is not { Enabled: true } ||
            vehicle.Condition <= 0f && C4310Passage.IsTruck(vehicle)) return;
        for (int i = 0; i < vehicle.Components.Count; i++)
        {
            if (vehicle.Components[i] is not VostokVehicleRiderComponent slot) continue;
            int seat = slot.controllerIndex;
            if (slot.rider is { } current && (current.IsDead || current.Removed || current.ID != roster[seat] ||
                Entity.FindEntityByID(current.ID) != current || VehicleBoardingService.IsBoarding(current)))
                slot.Detach(!current.Removed && !current.IsDead && roster.Contains(current.ID) &&
                    Entity.FindEntityByID(current.ID) == current && !VehicleBoardingService.IsBoarding(current));
            slot.Reconcile();
        }
        for (int seat = 0; seat < roster.Count; seat++)
        {
            ushort id = roster[seat];
            if (id == 0 || Occupant(vehicle, seat)?.ID == id ||
                Entity.FindEntityByID(id) is not Character { Removed: false, IsDead: false, AnimController: HumanoidAnimController } actor ||
                VehicleBoardingService.IsBoarding(actor)) continue;
            RestoreSeat(vehicle, actor, seat);
        }
    }
#endif

    internal static bool RollbackSeat(Item vehicle, Character character)
    {
        if (!TryGetSeat(character, out Item ride, out _) || ride != vehicle) return false;
        var owner = seatOwner[character];
        Vector2 start = owner.preBoardPosition;
        owner.Detach();
        character.TeleportTo(start);
        return true;
    }

    internal static bool TryExit(Item vehicle, Character character)
    {
        if (!VehicleFleetStore.IsAuthoritative || !TryGetSeat(character, out Item ride, out int seat) || ride != vehicle) return false;
        var owner = seatOwner[character];
        bool truck = C4310Passage.IsTruck(vehicle);
        if (truck && (!C4310Passage.Stopped(vehicle) || !character.CanInteract || character.Stun > 0 || character.IsRagdolled))
            return VehicleBoardingService.Deny(character, vehicle, (byte)seat, VehicleAccessFailure.Moving);
        if (truck && (!C4310Passage.Stationary(vehicle) || !VehicleBoardingService.Intact(character) ||
            vehicle.GetComponent<VostokVehicleComponent>().Modules.Health(VehicleModuleId.Hatch) <= .1f))
        {
            // Immobilised mid-turn, rolled over or unable to climb. Only release a
            // living occupant if an unobstructed rescue landing was found first.
            if (!C4310Passage.Recover(vehicle, character, seat, owner.preBoardPosition))
                return VehicleBoardingService.Deny(character, vehicle, (byte)seat, VehicleAccessFailure.Obstructed);
            return true;
        }
        if (!owner.TryFindExitPosition(character, out Vector2 exit))
            return truck && VehicleBoardingService.Deny(character, vehicle, (byte)seat, VehicleAccessFailure.ClimbBlocked);
        if (!VehicleBoardingService.BeginEmerge(character, vehicle, (byte)seat, exit))
        {
            if (C4310Passage.IsTruck(vehicle) || VehicleGeometry.For(vehicle).DoorGeometry != null) return false;
            ApplyServerExit(character, exit, VehicleCrewPoses.PointVelocity(vehicle, exit, character) +
                (character.Submarine?.Velocity ?? Vector2.Zero));
            return true;
        }
        owner.Detach();
        return true;
    }

    internal static void ApplyServerExit(Character character, Vector2 position, Vector2 worldVelocity)
    {
        if (character?.AnimController == null || character.Removed ||
            !float.IsFinite(position.X) || !float.IsFinite(position.Y) ||
            !float.IsFinite(worldVelocity.X) || !float.IsFinite(worldVelocity.Y)) return;
        if (VehicleBoardingService.IsEmerging(character)) return;
        if (seatOwner.TryGetValue(character, out var owner)) owner.Detach();
        character.TeleportTo(position);
        Vector2 velocity = worldVelocity - (character.Submarine?.Velocity ?? Vector2.Zero);
        character.AnimController.Collider.LinearVelocity = velocity;
        foreach (Limb limb in character.AnimController.Limbs)
            if (limb is { Removed: false, IsSevered: false, body: { } body }) body.LinearVelocity = velocity;
    }

    internal static bool TryGetSeat(Character character, out Item vehicle, out int seatIndex)
    {
        if (character is { Removed: false, IsDead: false } && seatOwner.TryGetValue(character, out var owner) &&
            owner.rider == character && owner.item is { Removed: false, body.Enabled: true } seated &&
            (owner.controller?.User == character || C4310Passage.IsTruck(seated)))
        {
            vehicle = seated;
            seatIndex = owner.controllerIndex;
            return true;
        }
        vehicle = null;
        seatIndex = -1;
        return false;
    }

    internal static int WeaponStation(Item vehicle)
    {
        if (vehicle is not { Removed: false, Condition: > 0, body: { Enabled: true } }) return -1;
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        int driver = -1, gunner = -1;
        for (int seat = 0; seat < geometry.SeatCount; seat++)
        {
            if (geometry.Seats[seat].Role == VehicleSeatRole.Driver && driver < 0) driver = seat;
            if (geometry.Seats[seat].Role == VehicleSeatRole.Gunner && gunner < 0) gunner = seat;
        }
        return CrewStationAuthority.WeaponStation(geometry.Mobility.Kind, driver, gunner, Available(driver), Available(gunner));

        bool Available(int seat) => seat >= 0 && Occupant(vehicle, seat) is { IsIncapacitated: false, Stun: <= 0f };
    }

    internal static Controller WeaponController(Item vehicle) => ControllerForSeat(vehicle, WeaponStation(vehicle));

    internal static Character WeaponOperator(Item vehicle) => WeaponController(vehicle)?.User;

    internal static Character Occupant(Item vehicle, int seatIndex)
    {
        if (C4310Passage.IsTruck(vehicle))
        {
            if ((uint)seatIndex >= 10) return null;
            var slot = vehicle.GetComponent<VostokVehicleComponent>()?.Interaction.Cabin?.Stations[seatIndex];
            return slot?.rider is { Removed: false, IsDead: false } actor && vehicle is { Removed: false, body.Enabled: true } ? actor : null;
        }
        Character user = ControllerForSeat(vehicle, seatIndex)?.User;
        return TryGetSeat(user, out Item owner, out int seat) && owner == vehicle && seat == seatIndex ? user : null;
    }

    internal static Controller ControllerForSeat(Item vehicle, int seatIndex)
    {
        Controller[] controllers = GetControllers(vehicle);
        return (uint)seatIndex < (uint)controllers.Length ? controllers[seatIndex] : null;
    }

    private static Controller[] GetControllers(Item vehicle)
    {
        if (vehicle == null) return Array.Empty<Controller>();
        if (controllerCache.TryGetValue(vehicle, out Controller[] controllers)) return controllers;
        var components = vehicle.Components;
        int count = 0;
        for (int i = 0; i < components.Count; i++) if (components[i] is Controller) count++;
        controllers = count == 0 ? Array.Empty<Controller>() : new Controller[count];
        for (int i = 0, write = 0; i < components.Count; i++)
            if (components[i] is Controller found) controllers[write++] = found;
        controllerCache.Add(vehicle, controllers);
        return controllers;
    }

    internal static void ResetAll()
    {
        if (seatOwner.Count > 0)
            foreach (var owner in new List<VostokVehicleRiderComponent>(seatOwner.Values)) owner.Detach();
        foreach (Controller[] stations in controllerCache.Values)
            foreach (Controller station in stations)
                if (station?.User is { } user) Clear(station, user, true);
        seatOwner.Clear();
        controllerCache.Clear();
    }

    private void Reconcile()
    {
        controller ??= ControllerForSeat(item, controllerIndex);
        if (controller == null) return;
        if (controller.User is { } raw && raw != rider) Clear(controller, raw, false);
        if (rider == null) return;
        if (controller.User != rider) controller.User = rider;
        if (!controller.IsActive) controller.IsActive = true;
        if (rider.SelectedItem != item) rider.SelectedItem = item;
#if CLIENT
        if (!VehicleFleetStore.IsAuthoritative && C4310Passage.IsTruck(item) && !HumanoidPoseDriver.IsDriven(rider))
            HumanoidPoseDriver.Acquire(rider, this);
#endif
    }

    public override void UpdateBroken(float deltaTime, Camera cam)
    {
        if (rider != null && C4310Passage.IsTruck(item)) ReleaseUnavailable();
        else base.UpdateBroken(deltaTime, cam);
    }

    public override void Update(float deltaTime, Camera cam)
    {
        if (rider is { IsDead: true } or { Removed: true } || item.Removed || item.body is not { Enabled: true } ||
            rider != null && C4310Passage.IsTruck(item) && VehicleFleetStore.IsAuthoritative &&
            (rider.IsIncapacitated || rider.IsRagdolled || rider.DisabledByEvent || !HumanoidPoseDriver.IsDriven(rider)))
        {
            ReleaseUnavailable();
            return;
        }
#if SERVER
        if (rider != null && (seatedOwner == null || !VehicleCharacterOwnership.StillControls(seatedOwner, rider)))
        {
            var next = VehicleCharacterOwnership.OwnerFor(rider);
            if (next != seatedOwner && controllerIndex == 0) Plugin.ResetDriver(item);
            if (seatedOwner != null && (next == null || next.Connection == null)) { ReleaseUnavailable(); return; }
            seatedOwner = next;
        }
#endif
        Reconcile();
        if (rider == null) return;
#if CLIENT
        if (!C4310Passage.IsTruck(item))
        {
            if (Exposed(rider) || VehicleGeometry.For(item).CrewVisibleSeated) { if (rider.InvisibleTimer <= HiddenRefreshTime + .001f) rider.InvisibleTimer = 0; }
            else rider.InvisibleTimer = MathF.Max(rider.InvisibleTimer, HiddenRefreshTime);
        }
#endif
        if (C4310Passage.IsTruck(item)) return;
        VehicleModuleState cabin = item.GetComponent<VostokVehicleComponent>()?.Modules;
#if CLIENT
        if (GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote)) cabin = remote;
#endif
        if (!Exposed(rider) && item.Condition > 0f && cabin?.Health(VehicleModuleId.Hatch) > .25f && cabin.Health(VehicleModuleId.HullSide) > 0f)
        {
            rider.OxygenAvailable = 100f;
            rider.Oxygen = MathF.Max(rider.Oxygen, 99f);
            rider.PressureProtection = float.MaxValue;
        }
    }

    private void Board(Character character, Controller target)
    {
        controller = target;
        rider = character;
#if SERVER
        seatedOwner = VehicleCharacterOwnership.OwnerFor(character);
#endif
        if (seatOwner.TryGetValue(character, out VostokVehicleRiderComponent previous) && previous != this)
        {
            preBoardPosition = previous.preBoardPosition;
            previous.rider = null;
            Clear(previous.controller, character, false);
            if (previous.controllerIndex == 0) Plugin.ResetDriver(previous.item);
#if SERVER
            previous.seatedOwner = null;
#endif
#if CLIENT
            priorInvisibleTimer = previous.priorInvisibleTimer;
            boardedAt = previous.boardedAt;
#endif
        }
        else
        {
            preBoardPosition = character.WorldPosition;
#if CLIENT
            priorInvisibleTimer = character.InvisibleTimer;
            boardedAt = Timing.TotalTime;
#endif
        }
        if (controllerIndex == 0) Plugin.ResetDriver(item, character.ID);
        seatOwner[character] = this;
        controller.User = character;
        controller.IsActive = true;
        HumanoidPoseDriver.Acquire(character, this);
        if (character.SelectedItem != item) character.SelectedItem = item;
    }

    private float NoseFacing()
    {
        if (item.GetComponent<VostokVehicleComponent>() is { Rotor: { } rotor }) return rotor.State.Attitude.Forward.X >= 0f ? 1 : -1;
        float projection = item.GetComponent<VostokVehicleComponent>()?.Steering.Projection ?? 1;
        return MathF.Sign(VehicleGeometry.For(item).FrontExtent) * (item.body.Dir < 0f ? -1f : 1f) * projection >= 0 ? 1 : -1;
    }

#if CLIENT
    internal Vector3 CabinSeatMetres()
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        Vector2 local = SeatLocal(item, controllerIndex);
        return geometry.ModelMetres(new Vector3(local.X, local.Y, geometry.Seats[controllerIndex].SeatDepth));
    }
#endif

    private Vector2 SeatWorldPosition()
    {
        Vector2 local = SeatLocal(item, controllerIndex);
        return SeatPoint(local.X, local.Y);
    }

    private Vector2 SeatPoint(float x, float y)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        if (!geometry.IsRotorcraft) return LocalToWorld(x, y, projectHeading: true);
        float depth = controllerIndex < geometry.SeatCount ? geometry.Seats[controllerIndex].SeatDepth : 0f;
        return VehiclePoseSockets.World(item, new Vector3(x, y, depth));
    }

    private Vector2 LocalToWorld(float x, float y, bool projectHeading = false)
    {
        float rotation = item.body.Rotation, cosine = MathF.Cos(rotation), sine = MathF.Sin(rotation);
        float flip = item.body.Dir < 0f ? -1f : 1f;
        if (projectHeading) flip *= item.GetComponent<VostokVehicleComponent>()?.Steering.Projection ?? 1;
        Vector2 local = new(x * flip * item.Scale, y * item.Scale);
        return item.WorldPosition + new Vector2(local.X * cosine - local.Y * sine, local.X * sine + local.Y * cosine);
    }

#if CLIENT
    private void RestoreVisibility(Character character)
    {
        if (!C4310Passage.IsTruck(item) && character.InvisibleTimer <= HiddenRefreshTime + 0.001f)
            character.InvisibleTimer = MathF.Max(0f, priorInvisibleTimer - (float)(Timing.TotalTime - boardedAt));
    }
#endif

    private bool TryFindExitPosition(Character character, out Vector2 exit)
    {
        exit = preBoardPosition;
        if (C4310Passage.IsTruck(item))
        {
            return character.CanInteract && C4310Passage.Stationary(item) && C4310Hatches.CanTraverse(item, controllerIndex) &&
                C4310Passage.Exit(item, character, (byte)controllerIndex, out exit, C4310Hatches.Held(item, controllerIndex));
        }
        VehicleWorldClearance clearance = new(character, item.Removed ? item : null);
        if (item.body == null) return clearance.Fits(exit);
        VehicleWorldClearance path = new(character, item);
        Vector2 seat = SeatWorldPosition();
        float boardGap = Vector2.Distance(preBoardPosition, item.WorldPosition);
        if (boardGap <= 400f && clearance.Fits(preBoardPosition) && path.HasLineOfSight(seat, preBoardPosition)) return true;
        VehicleGeometry geometry = VehicleGeometry.For(item);
        if (geometry.DoorGeometry != null)
        {
            float height = VehicleClimbPlan.MeasureHeight(item, character);
            var route = geometry.Seats[controllerIndex].Hatch.Z < 0 ? geometry.DoorGeometry.Negative : geometry.DoorGeometry.Positive;
            Vector2 candidate = new(Vostok.Vehicles.Animation.DoorChoreography.LandingX(route.LowerGrip.X, MathF.Sign(geometry.FrontExtent), height), -geometry.GroundY + height);
            if (!VehicleClimbPlan.CaptureDoorGround(item, character, (byte)controllerIndex, candidate, out candidate)) return false;
            exit = VehicleAccessGeometry.DoorWorld(item, candidate, geometry.Seats[controllerIndex].Hatch.Z);

            if (path.Fits(exit)) return true;
            Vostok.Core.ModLog.Message("BOV_EXIT door exit does not fit: character #" + character.ID + " exit at " + exit.X.ToString("0.0") + "," + exit.Y.ToString("0.0") + " vehicle at " + item.WorldPosition.X.ToString("0.0") + "," + item.WorldPosition.Y.ToString("0.0") + " blocked by " + (path.Blocker ?? "unknown"), Microsoft.Xna.Framework.Color.Orange);
            return false;
        }
        if (boardGap > 400f)
            DebugConsole.NewMessage("BOV_EXIT board point is far: character #" + character.ID + " boarded at " + preBoardPosition.X.ToString("0") + "," + preBoardPosition.Y.ToString("0") + ", vehicle #" + item.ID + " now at " + item.WorldPosition.X.ToString("0") + "," + item.WorldPosition.Y.ToString("0") + ", gap " + (boardGap / 100f).ToString("0.0") + " m, return-to-board limit 4.0 m", Microsoft.Xna.Framework.Color.Orange);
        float localExtent = MathF.Max(-geometry.FrontExtent, geometry.RearExtent) + ExitClearanceDisplay;
        float roof = seatOffset.Y + geometry.HullHeight + ExitClearanceDisplay;
        for (int ring = 0; ring <= 6; ring++)
            for (int side = ring == 0 ? 0 : -1; side <= 1; side++)
            {
                Vector2 candidate = ring == 0 ? LocalToWorld(0, roof) :
                    LocalToWorld(side * (localExtent + (ring - 1) * 80f), side == 0 ? roof + ring * 80f : seatOffset.Y + (ring - 1) * 80f);
                if (clearance.Fits(candidate) && path.HasLineOfSight(seat, candidate)) { exit = candidate; return true; }
            }
        return false;
    }

    protected override void RemoveComponentSpecific()
    {
        ReleaseUnavailable();
        if (controllerIndex < 10 && item.GetComponent<VostokVehicleComponent>()?.Interaction.Cabin is { } cab &&
            cab.Stations[controllerIndex] == this) cab.Stations[controllerIndex] = null;
        controllerCache.Remove(item);
        base.RemoveComponentSpecific();
    }
}
