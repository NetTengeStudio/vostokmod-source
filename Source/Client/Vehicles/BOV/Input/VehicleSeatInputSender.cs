using Barotrauma;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace Vostok.Vehicles;

internal static class VehicleSeatInputSender
{
    private const float BoardingRadiusSquared = 950f * 950f;
    private static byte previousKeyMask;
    private static bool previousStartIntent;
    private static Item startIntentOwner;

    private static byte NextCrewSeat(Item vehicle, int current)
    {
        Core.VehicleGeometry geometry = Core.VehicleGeometry.For(vehicle);
        int first = C4310Passage.IsTruck(vehicle) ? 2 : Core.VehicleSeats.Stations;
        int extra = geometry.SeatCount - first;
        int start = current >= first ? current - first + 1 : 0;
        for (int i = 0; i < extra; i++)
        {
            int seat = first + (start + i) % extra;
            if (seat != current && VostokVehicleRiderComponent.Occupant(vehicle, seat) == null &&
                VehicleBoardingService.AvailableTo(vehicle, seat, null)) return (byte)seat;
        }
        return Core.VehicleSeats.Max;
    }

    internal static void Update()
    {
        VehicleSeatChannel.PumpExit();
        Character character = Character.Controlled;
        if (Screen.Selected != GameMain.GameScreen || character is not { IsDead: false, Removed: false })
        {
            previousKeyMask = 0; previousStartIntent = false; startIntentOwner = null;
            return;
        }

        byte mask = 0;
        if (VehicleClientSettings.Driver.IsDown()) { mask |= 1; }
        if (VehicleClientSettings.Gunner.IsDown()) { mask |= 2; }
        if (VehicleClientSettings.Commander.IsDown()) { mask |= 4; }
        if (VehicleClientSettings.Exit.IsDown()) { mask |= 8; }
        if (VehicleClientSettings.Ignition.IsDown()) { mask |= 16; }
        if (VehicleClientSettings.CrewSeat.IsDown()) { mask |= 32; }

        byte pressed = (byte)(mask & ~previousKeyMask);
        previousKeyMask = mask;
        if (VehicleUiInput.KeyboardBlocked || !character.AllowInput || character.IsRagdolled || character.Stun > 0 ||
            Cinematics.CinematicClient.BlocksInput) return;
        if (VostokVehicleRiderComponent.TryGetSeat(character, out Item ignitionVehicle, out int ignitionRole) && ignitionRole == 0 &&
            ignitionVehicle.GetComponent<VostokVehicleComponent>() is { } tracked)
        {
            bool intent = VehicleClientSettings.Forward.IsDown() || PlayerInput.KeyDown(InputType.Up) ||
                VehicleClientSettings.Reverse.IsDown() || PlayerInput.KeyDown(InputType.Down);
            if (startIntentOwner != ignitionVehicle) { startIntentOwner = ignitionVehicle; previousStartIntent = false; }
            bool edge = intent && !previousStartIntent;
            previousStartIntent = intent;
            if ((pressed & 16) != 0) VehicleIgnitionChannel.Request(ignitionVehicle, !tracked.IgnitionOn);
            else if (!tracked.Ignition.Manual && !tracked.IgnitionOn && edge) VehicleIgnitionChannel.Request(ignitionVehicle, true);
        }
        else { startIntentOwner = null; previousStartIntent = false; }
        pressed &= 47;
        if (pressed == 0) return;

        byte seat;
        if ((pressed & 8) != 0) { seat = Core.VehicleSeats.Exit; }
        else if ((pressed & 1) != 0) { seat = 0; }
        else if ((pressed & 2) != 0) { seat = 1; }
        else if ((pressed & 4) != 0) { seat = 2; }
        else { seat = Core.VehicleSeats.Stations; }

        Item vehicle = null;
        if (seat == Core.VehicleSeats.Exit && !VehicleBoardingService.TryGetVehicle(character, out vehicle))
            VehicleApproachService.TryGetVehicle(character, out vehicle);
        if (VostokVehicleRiderComponent.TryGetSeat(character, out Item seatedVehicle, out int currentRole))
        {
            vehicle = seatedVehicle;
            if ((pressed & 47) == 32) seat = C4310Passage.IsTruck(vehicle) && currentRole < 2
                ? (byte)(1 - currentRole) : NextCrewSeat(seatedVehicle, currentRole);
            if (seat == currentRole || seat == Core.VehicleSeats.Max) { return; }
        }

        if (vehicle == null && seat == Core.VehicleSeats.Exit && VehicleSeatChannel.CancelPendingTruck(character)) return;
        if (vehicle == null && (Inventory.IsMouseOnInventory || character.SelectedCharacter != null)) return;
        if (vehicle == null)
        {
            Item selected = character.SelectedItem;
            if (selected != null && selected.HasTag(Plugin.VehicleTagId))
            {
                vehicle = selected;
            }
        }

        if (vehicle == null && seat != Core.VehicleSeats.Exit)
        {
            float nearest = BoardingRadiusSquared;
            for (int i = 0, count = Plugin.VehicleSlotCount; i < count; i++)
            {
                Item candidate = Plugin.VehicleAt(i);
                if (candidate is not { Removed: false } || candidate.body is not { Enabled: true }) { continue; }
                bool truck = C4310Passage.IsTruck(candidate);
                Vector2 target = truck ? VehicleBoardingService.Hatch(candidate, seat < 2 ? seat : (byte)2) : candidate.WorldPosition;
                float distance = Vector2.DistanceSquared(character.WorldPosition, target);
                if (truck && (character.SelectedItem != null || character.FocusedCharacter != null ||
                    character.FocusedItem != null && character.FocusedItem != candidate || distance > 310f * 310f ||
                    !VehicleAccessGeometry.CanReach(character, candidate, out _))) continue;
                if (distance >= nearest) { continue; }
                vehicle = candidate;
                nearest = distance;
            }
        }
        if (vehicle == null) { return; }
        if (seat >= Core.VehicleSeats.Stations && seat < Core.VehicleSeats.Max && !VostokVehicleRiderComponent.TryGetSeat(character, out _, out _))
            seat = NextCrewSeat(vehicle, -1);
        if (seat == Core.VehicleSeats.Max) return;

        if (GameMain.NetworkMember == null)
        {
            Plugin.AcceptLocalSeatCommand(character, vehicle.ID, seat);
        }
        else
        {
            VehicleSeatChannel.Send(vehicle.ID, seat);
        }
    }
}
