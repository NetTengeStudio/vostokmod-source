using System;
using Barotrauma;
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
        if (geometry.CargoReach <= 0f) return false;
        bool otherService = VehicleTowService.InHand(character) != null || VehicleSupplyService.InHand(character) != null || VehicleRepairService.HasWrench(character);
        bool stationary = body.LinearVelocity.LengthSquared() <= StationarySpeedSquared && MathF.Abs(body.AngularVelocity) <= StationarySpin;
        return VehicleCargoZone.Opens(VehicleAccessGeometry.Local(vehicle, character.WorldPosition).X, geometry.RearExtent, geometry.CargoReach,
            !VehicleAccessGeometry.OnDeck(character, vehicle), otherService, stationary);
    }
}
