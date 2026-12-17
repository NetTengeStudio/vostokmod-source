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
        VehicleEntryFrame frame = new(geometry.FrontExtent, geometry.RearExtent, geometry.RearClimb, item.Scale, geometry.FrontClimb);
        bool turretGone = item.GetComponent<VostokVehicleComponent>()?.TurretDetached == true;
        for (byte i = 0; i < geometry.SeatCount; i++)
        {
            if (geometry.Seats[i].Entry != entry || turretGone && geometry.Seats[i].Turret || VostokVehicleRiderComponent.Occupant(item, i) != null ||
                !VehicleBoardingService.AvailableTo(item, i, character) || !C4310Hatches.CanTraverse(item, i)) continue;
            Vector2 sill = VehicleAccessGeometry.HatchLocal(item, i);
            if (truck && VehicleEntryReach.Door(in frame, local.X, local.Y, sill.X, sill.Y, out _) == VehicleEntryVerdict.TooFar)
                continue;
            float distance = MathF.Abs(targetX - sill.X);
            if (distance < closest) { closest = distance; seat = i; }
        }
        return seat;
    }
    private const float DoorSelectDistance = 220f;
}
