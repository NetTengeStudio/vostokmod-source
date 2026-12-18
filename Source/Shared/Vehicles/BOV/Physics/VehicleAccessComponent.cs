using System;
using Microsoft.Xna.Framework;
using Barotrauma;
using Vostok.Vehicles.Core;
using Barotrauma.Items.Components;

namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleAccessComponent : ItemComponent
{
    public VostokVehicleAccessComponent(Item item, ContentXElement element) : base(item, element) { name = "VehicleAccessComponent"; IsActive = true; }

    public override bool Select(Character character)
    {
        if (character is not { Removed: false, IsDead: false, CanInteract: true } || VostokVehicleRiderComponent.IsSeated(character) ||
            !character.CanInteractWith(item) || VehicleCargoAccess.CanOpen(character, item)) return false;
        bool request = IsPlayerRequest(character);
        if (VehicleTowService.InHand(character) is { } cable)
        {
#if CLIENT
            if (request && character == Character.Controlled) Input.VehicleTowChannel.Send(item, cable);
#endif
            return false;
        }
        if (VehicleSupplyService.InHand(character) is { } supply)
        {
#if CLIENT
            if (request && character == Character.Controlled) VehicleSupplyChannel.Request(item, supply);
#endif
            return false;
        }
        if (VehicleRepairService.HasWrench(character)) return true;
        if (character.SelectedItem == item) character.SelectedItem = null;
        if (!request) return false;
        if (VehicleBoardingService.IsBoarding(character)) return false;
#if CLIENT
        if (C4310Passage.IsTruck(item)) { RequestEntry(character); return false; }
#endif
        bool onDeck = VehicleAccessGeometry.OnDeck(character, item);
        byte seat = NearestFreeEntry(character, onDeck ? VehicleEntryKind.Hatch : VehicleEntryKind.Door);
        if (!onDeck && seat == VehicleSeats.Exit && !VehicleGeometry.For(item).IsRotorcraft && !C4310Passage.IsTruck(item)) seat = VehicleSeats.Deck;
        if (seat == VehicleSeats.Exit)
            return VehicleBoardingService.Deny(character, item, 0, VehicleAccessFailure.Occupied);
#if CLIENT
        if (GameMain.NetworkMember != null) Input.VehicleSeatChannel.Send(item.ID, seat);
        else Plugin.AcceptLocalSeatCommand(character, item.ID, seat);
#else
        Plugin.BeginBoarding(character, item.ID, seat);
#endif
        return false;
    }

#if CLIENT
    // Native selection still wins for cargo, tools and focused items.
    internal static void ProximitySelect(Character worker)
    {
        if (worker.FocusedItem != null || worker.FocusedCharacter != null || worker.SelectedItem != null ||
            worker.SelectedCharacter != null || !worker.CanInteract || VehicleUiInput.PointerBlocked ||
            VehicleApproachService.IsApproaching(worker) || VehicleBoardingService.IsBoarding(worker) ||
            VehicleSupplyService.InHand(worker) != null || VehicleTowService.InHand(worker) != null ||
            VehicleRepairService.HasWrench(worker)) return;
        float best = 255 * 255;
        VostokVehicleAccessComponent choice = null;
        for (int i = 0; i < Plugin.VehicleSlotCount; i++)
        {
            Item vehicle = Plugin.VehicleAt(i);
            if (!C4310Passage.IsTruck(vehicle) || !C4310Passage.Stationary(vehicle) || VehicleCargoAccess.CanOpen(worker, vehicle)) continue;
            float d = MathF.Min(Vector2.DistanceSquared(worker.WorldPosition, VehicleBoardingService.Hatch(vehicle, 0)),
                Vector2.DistanceSquared(worker.WorldPosition, VehicleBoardingService.Hatch(vehicle, 2)));
            if (d >= best || !VehicleAccessGeometry.CanReach(worker, vehicle, out _)) continue;
            best = d;
            choice = vehicle.GetComponent<VostokVehicleAccessComponent>();
        }
        choice?.RequestEntry(worker);
    }

    private double lastEntry = double.NegativeInfinity;
    private void RequestEntry(Character worker)
    {
        if (Timing.TotalTime - lastEntry < .12) return;
        lastEntry = Timing.TotalTime;
        byte seat = NearestFreeEntry(worker, VehicleEntryKind.Door);
        if (seat == VehicleSeats.Exit) VehicleBoardingService.Deny(worker, item, 0, VehicleAccessFailure.Occupied);
        else if (GameMain.NetworkMember != null) Input.VehicleSeatChannel.Send(item.ID, seat);
        else Plugin.AcceptLocalSeatCommand(worker, item.ID, seat);
    }
#endif
    private static bool IsPlayerRequest(Character character)
    {
#if CLIENT
        return character == Character.Controlled ? character.IsKeyHit(InputType.Select) : GameMain.NetworkMember == null && !character.IsRemotelyControlled;
#else
        return !character.IsRemotePlayer;
#endif
    }

    private byte NearestFreeEntry(Character character, VehicleEntryKind entry)
    {
        byte seat = VehicleSeats.Exit;
        bool truck = entry == VehicleEntryKind.Door && C4310Passage.IsTruck(item);
        float closest = entry == VehicleEntryKind.Door && !truck ? DoorSelectDistance / item.Scale : float.PositiveInfinity;
        Vector2 local = VehicleAccessGeometry.Local(item, character.WorldPosition);
        VehicleGeometry geometry = VehicleGeometry.For(item);
        float targetX = local.X;
        if (truck)
        {
            // Use the clicked door group. Mirrored vehicles use the same local
            // coordinates. Keyboard/AI selection falls back to the actor.
            var cursor = VehicleAccessGeometry.Local(item, character.CursorWorldPosition);
            if (cursor.X >= geometry.FrontExtent && cursor.X <= geometry.RearExtent &&
                cursor.Y >= geometry.SweepLower && cursor.Y <= geometry.SweepUpper)
                targetX = cursor.X;
        }

        bool turretGone = item.GetComponent<VostokVehicleComponent>()?.TurretDetached == true;
        for (byte i = 0; i < geometry.SeatCount; i++)
        {
            if (geometry.Seats[i].Entry != entry || turretGone && geometry.Seats[i].Turret || VostokVehicleRiderComponent.Occupant(item, i) != null ||
                !VehicleBoardingService.AvailableTo(item, i, character) || !C4310Hatches.CanTraverse(item, i)) continue;
            Vector2 sill = VehicleAccessGeometry.HatchLocal(item, i);
            if (truck && C4310Passage.Reach(item, local, i, out _) == VehicleEntryVerdict.TooFar)
                continue;
            if (truck)
            {
                float heading = VehicleClimbPlan.Yaw(item);
                var door = geometry.Seats[i].Hatch;
                sill.X = door.X * MathF.Abs(MathF.Cos(heading)) + door.Z * item.body.Dir * MathF.Sin(heading);
            }
            float distance = MathF.Abs(targetX - sill.X);
            if (truck && i >= 2 && geometry.Seats[i].Hatch.Z * item.body.Dir < 0) distance += 1;
            if (distance < closest) { closest = distance; seat = i; }
        }
        return seat;
    }
    private const float DoorSelectDistance = 220f;
}
