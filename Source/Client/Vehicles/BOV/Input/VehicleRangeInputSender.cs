using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static class VehicleRangeInputSender
{
    private static OwnedSequence8 sequence;
    private static byte previousKeys;

    internal static void Reset() { sequence.Reset(); previousKeys = 0; }

    internal static bool Request(Item item, VehicleRangeCommand command)
    {
        if (item?.body is not { Enabled: true } || Character.Controlled is not { IsDead: false, Removed: false } character ||
            !VostokVehicleRiderComponent.TryGetSeat(character, out Item seated, out int seat) || seated != item || seat != VostokVehicleRiderComponent.WeaponStation(item)) return false;
        byte next = sequence.Next(item.ID, character.ID);
        if (GameMain.NetworkMember == null) return Plugin.AcceptRangeCommand(character, item.ID, next, command);
        VehicleFireControlChannel.Send(item.ID, next, command);
        return true;
    }

    internal static void Update(Item item, Controller gunner)
    {
        byte keys = (byte)((VehicleClientSettings.Rangefinder.IsDown() ? 1 : 0) |
            (VehicleClientSettings.RangeIncrease.IsDown() ? 2 : 0) |
            (VehicleClientSettings.RangeDecrease.IsDown() ? 4 : 0) |
            (VehicleClientSettings.RangeClear.IsDown() ? 8 : 0) |
            (VehicleClientSettings.Charge.IsDown() ? 16 : 0) | (VehicleClientSettings.Trajectory.IsDown() ? 32 : 0));
        byte pressed = (byte)(keys & ~previousKeys); previousKeys = keys;
        if (VehicleUiInput.KeyboardBlocked || item?.body is not { Enabled: true } ||
            Character.Controlled is not { IsDead: false, Removed: false } character || gunner?.User != character || pressed == 0) return;
        if ((pressed & 48) != 0 && VehicleGeometry.For(item).Artillery == null) pressed &= 15;
        if (pressed == 0) return;
        VehicleRangeCommand command = (pressed & 8) != 0 ? VehicleRangeCommand.Clear : (pressed & 1) != 0 ? VehicleRangeCommand.Pulse :
            (pressed & 2) != 0 ? VehicleRangeCommand.ManualUp : (pressed & 4) != 0 ? VehicleRangeCommand.ManualDown :
            (pressed & 16) != 0 ? VehicleRangeCommand.Charge : VehicleRangeCommand.Trajectory;
        byte next = sequence.Next(item.ID, character.ID);
        if (GameMain.NetworkMember == null) Plugin.AcceptRangeCommand(character, item.ID, next, command);
        else VehicleFireControlChannel.Send(item.ID, next, command);
    }
}
