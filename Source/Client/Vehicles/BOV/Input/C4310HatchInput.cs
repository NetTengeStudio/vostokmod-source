using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static class C4310HatchInput
{
    private static bool Outside(Character worker, C4310Hatches doors, out Vector2 cursor, out int index)
    {
        cursor = default;
        index = 0;
        if (VehicleUiInput.PointerBlocked || Cinematics.CinematicClient.BlocksInput || Screen.Selected?.Cam is not { } camera ||
            worker.SelectedItem != null || worker.Inventory?.GetItemInLimbSlot(InvSlotType.LeftHand) != null ||
            worker.Inventory?.GetItemInLimbSlot(InvSlotType.RightHand) != null) return false;
        cursor = camera.ScreenToWorld(PlayerInput.MousePosition);
        return doors.Pick(cursor, out index);
    }

    internal static void Update()
    {
        if (VehicleUiInput.KeyboardBlocked || Cinematics.CinematicClient.BlocksInput ||
            Character.Controlled is not { IsDead: false, Removed: false, AllowInput: true } worker) return;
        if (VostokVehicleRiderComponent.TryGetSeat(worker, out Item item, out int seat) &&
            C4310Hatches.For(item) is { } inside)
        {
            if (worker.IsIncapacitated || worker.Stun > 0 || worker.IsRagdolled || !worker.CanInteract) return;
            var cab = inside.Cabin;
            if (VehicleClientSettings.Hatch.IsHit())
                C4310HatchChannel.Request(worker, inside, inside.InsideLeaf(seat), true, default);
            else if (seat < 2 && VehicleClientSettings.Heater.IsHit())
                C4310HatchChannel.Switch(worker, inside, C4310Switch.Heater, !cab.Requested);
            else if (seat == 0 && VehicleClientSettings.Parking.IsHit())
                C4310HatchChannel.Switch(worker, inside, C4310Switch.Parking, !cab.Parking);
            else if (seat == 0 && VehicleClientSettings.Lamps.IsHit())
                C4310HatchChannel.Switch(worker, inside, C4310Switch.Lights, !cab.Lights);
            else if (seat == 0 && VehicleClientSettings.Horn.IsHit())
                C4310HatchChannel.Switch(worker, inside, C4310Switch.Horn, true);
        }
        else if (PlayerInput.KeyHit(InputType.Select))
            VostokVehicleAccessComponent.ProximitySelect(worker);
        else if (PlayerInput.KeyHit(InputType.Use) && C4310Hatches.For(worker.FocusedItem) is { } doors &&
            Outside(worker, doors, out Vector2 cursor, out int index))
            C4310HatchChannel.Request(worker, doors, index, false, cursor);
    }

    private static KeyOrMouse binding;
    private static string[] hints;
    private static bool russian;

    internal static string Hint(Character worker, Item vehicle, bool ru)
    {
        if (C4310Hatches.For(vehicle) is not { } doors || !Outside(worker, doors, out _, out int leaf)) return null;
        var map = GameSettings.CurrentConfig.KeyMap;
        var key = map.Bindings[InputType.Use];
        if (hints == null || key != binding || ru != russian)
        {
            binding = key;
            russian = ru;
            string prefix = "[" + map.KeyBindText(InputType.Use).Value + "] ";
            hints = ru ? [prefix + "Открыть дверь кабины", prefix + "Закрыть дверь кабины", prefix + "Открыть дверь кузова", prefix + "Закрыть дверь кузова"]
                : [prefix + "Open cab door", prefix + "Close cab door", prefix + "Open body door", prefix + "Close body door"];
        }
        return hints[(leaf & 2) + (doors.NextOpen(leaf) ? 0 : 1)];
    }
}
