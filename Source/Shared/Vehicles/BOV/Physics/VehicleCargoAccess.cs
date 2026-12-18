using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCargoAccess
{
    private const float StationarySpeedSquared = .25f, StationarySpin = .2f;

    internal static bool CanOpen(Character character, Item vehicle)
    {
        if (character is not { Removed: false, IsDead: false, IsIncapacitated: false, CanInteract: true } ||
            vehicle is not { Removed: false, body: { Enabled: true } body } || VostokVehicleRiderComponent.IsSeated(character)) return false;
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        if (geometry.CargoReach <= 0f || VehicleBoardingService.IsBoarding(character) || VehicleApproachService.IsApproaching(character)) return false;
        bool otherService = VehicleTowService.InHand(character) != null || VehicleSupplyService.InHand(character) != null || VehicleRepairService.HasWrench(character);
        bool truck = C4310Passage.IsTruck(vehicle);
        bool stationary = truck ? C4310Passage.Stationary(vehicle) : body.LinearVelocity.LengthSquared() <= StationarySpeedSquared && MathF.Abs(body.AngularVelocity) <= StationarySpin;
        if (!VehicleCargoZone.Opens(VehicleAccessGeometry.Local(vehicle, character.WorldPosition).X, geometry.RearExtent, geometry.CargoReach,
            !VehicleAccessGeometry.OnDeck(character, vehicle), otherService, stationary)) return false;
        if (!truck) return true;
        Vector2 cursor = VehicleAccessGeometry.Local(vehicle, character.CursorWorldPosition);
        if (character.SelectedItem != vehicle && cursor.X >= 404 && cursor.X < geometry.RearExtent - 40 &&
            cursor.Y >= geometry.SweepLower && cursor.Y <= geometry.SweepUpper) return false;
        return VehicleAccessGeometry.CanReach(character, vehicle, out _);
    }
}
