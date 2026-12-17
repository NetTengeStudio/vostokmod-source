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
        float closest = entry == VehicleEntryKind.Door ? DoorSelectDistance / item.Scale : float.PositiveInfinity;
        Vector2 local = VehicleAccessGeometry.Local(item, character.WorldPosition);
        VehicleGeometry geometry = VehicleGeometry.For(item);
        bool turretGone = item.GetComponent<VostokVehicleComponent>()?.TurretDetached == true;
        for (byte i = 0; i < geometry.SeatCount; i++)
        {
            if (geometry.Seats[i].Entry != entry || turretGone && geometry.Seats[i].Turret || VostokVehicleRiderComponent.Occupant(item, i) != null ||
                !VehicleBoardingService.AvailableTo(item, i, character) || !C4310Hatches.CanTraverse(item, i)) continue;
            float distance = MathF.Abs(local.X - VehicleAccessGeometry.HatchLocal(item, i).X);
            if (distance < closest) { closest = distance; seat = i; }
        }
        return seat;
    }
    private const float DoorSelectDistance = 220f;
}
