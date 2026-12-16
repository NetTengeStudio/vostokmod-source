using System;
using Barotrauma;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleTacticalActions
{
    internal static bool Execute(Character character, Item item, VehicleTacticalCommand command, uint sequence, float aim, object authority = null,
        byte storeChoice = byte.MaxValue, uint selectionSequence = 0, uint selectionEpoch = 0)
    {
        if (GameMain.NetworkMember?.IsClient == true || character is not { Removed: false, IsDead: false, AllowInput: true } ||
            item is not { Removed: false, Condition: > 0, body: { Enabled: true } } || !float.IsFinite(aim) ||
            !VostokVehicleRiderComponent.TryGetSeat(character, out Item occupied, out int seat) || occupied != item ||
            item.GetComponent<VostokVehicleComponent>() is not { TurretDetached: false } tracked) return false;
        VehicleTacticalState s = tracked.Tactical;
        VehicleTacticalSpec spec = VehicleGeometry.For(item).Tactical;
        if ((command is VehicleTacticalCommand.Hatch or VehicleTacticalCommand.MachineGun or VehicleTacticalCommand.ReloadMachineGun) && seat != 2) return false;
        if (command == VehicleTacticalCommand.TurretYaw && (seat != 1 || tracked.Rotor != null) || command == VehicleTacticalCommand.CommanderAim && seat != 2) return false;
        if (command is VehicleTacticalCommand.Automatic or VehicleTacticalCommand.Coaxial or VehicleTacticalCommand.SelectBelt && seat != VostokVehicleRiderComponent.WeaponStation(item)) return false;
        if (command == VehicleTacticalCommand.Launcher && seat != VostokVehicleRiderComponent.WeaponStation(item)) return false;
        if (command is VehicleTacticalCommand.SelectStore or VehicleTacticalCommand.StoreTrigger && (tracked.Rotor == null || seat != VostokVehicleRiderComponent.WeaponStation(item))) return false;
        if ((command is VehicleTacticalCommand.MachineGun or VehicleTacticalCommand.ReloadMachineGun or VehicleTacticalCommand.CommanderAim) && !spec.CommanderGun) return false;
        if (command is VehicleTacticalCommand.SensorAim or VehicleTacticalCommand.TargetLock or VehicleTacticalCommand.TargetRelease or VehicleTacticalCommand.SensorZoom &&
            (tracked.Sensors.Spec.Sight == null || seat != VostokVehicleRiderComponent.WeaponStation(item))) return false;
        if (command == VehicleTacticalCommand.Radar && (tracked.Sensors.Spec.Radar == null || seat != VostokVehicleRiderComponent.WeaponStation(item))) return false;
        if (command is VehicleTacticalCommand.Flare or VehicleTacticalCommand.Chaff &&
            (tracked.Rotor == null || VehicleGeometry.For(item).Seats[seat].Role is not (VehicleSeatRole.Driver or VehicleSeatRole.Gunner))) return false;
        if (command == VehicleTacticalCommand.Eject && (tracked.Rotor == null || seat >= VehicleSeats.MinimumCrew)) return false;
        uint? expectedSelectionEpoch = authority == null ? null : selectionEpoch;
        if (command == VehicleTacticalCommand.SelectStore)
            return AircraftStoreLauncher.Select(tracked, (byte)Math.Clamp((int)MathF.Round(aim), 0, byte.MaxValue), character, sequence, expectedSelectionEpoch);
        if (tracked.Rotor is { } rotor)
        {
            if (VehicleTacticalCommands.SelectionBound(command))
            {
                tracked.AcceptStoreOwner(character);
                if (expectedSelectionEpoch.HasValue && expectedSelectionEpoch.Value != rotor.Stores.SelectionEpoch) return false;
            }
            if (command is VehicleTacticalCommand.Automatic or VehicleTacticalCommand.Launcher or VehicleTacticalCommand.StoreTrigger && storeChoice != byte.MaxValue)
            {
                AircraftStoreLauncher.Select(tracked, storeChoice, character, selectionSequence, expectedSelectionEpoch);
                if (!AircraftStores.Authorizes(rotor.Stores, storeChoice, character.ID, selectionSequence, expectedSelectionEpoch)) return false;
            }
            if (!AircraftStoreLauncher.Permits(rotor, command)) return false;
        }
        if ((byte)command > (byte)VehicleTacticalCommand.Last || !s.AcceptSequence(character, sequence, command, authority, out bool updateAim)) return false;
        switch (command)
        {
            case VehicleTacticalCommand.Hatch:
                if (tracked.Modules.Health(VehicleModuleId.Hatch) <= .1f || s.HatchCooldown > 0) return false;
                s.HatchCooldown = spec.HatchSeconds; s.HatchOpen = !s.HatchOpen; break;
            case VehicleTacticalCommand.ReloadMachineGun:
                if (s.MachineGunRounds >= spec.GunCapacity || s.MachineGunReserve == 0 || s.MachineGunReload > 0) return false;
                s.MachineGunReload = spec.ReloadSeconds; break;
            case VehicleTacticalCommand.MachineGun: return VehicleCommanderGun.Fire(item, character, aim, updateAim);
            case VehicleTacticalCommand.Automatic: s.TriggerHeld[(int)VehicleAutomaticStation.Main] = VehicleTacticalState.TriggerLease; return VehicleAutomaticGun.Fire(item, character, tracked, VehicleAutomaticStation.Main);
            case VehicleTacticalCommand.Coaxial: s.TriggerHeld[(int)VehicleAutomaticStation.Coaxial] = VehicleTacticalState.TriggerLease; return VehicleAutomaticGun.Fire(item, character, tracked, VehicleAutomaticStation.Coaxial);
            case VehicleTacticalCommand.SelectBelt:
                if (s.Automatic(VehicleAutomaticStation.Main)?.BeginSwitch() != true) return false;
                break;
            case VehicleTacticalCommand.Launcher:
                return tracked.Rotor != null ? AircraftStoreLauncher.Command(item, character, tracked) : VehicleMissileLauncher.Command(item, character, tracked);
            case VehicleTacticalCommand.Eject: return AircraftEjection.Command(item, tracked);
            case VehicleTacticalCommand.StoreTrigger: return AircraftStoreLauncher.Trigger(tracked);
            case VehicleTacticalCommand.Flare: return VehicleCountermeasures.Deploy(item, tracked, Combat.DecoyKind.Flare);
            case VehicleTacticalCommand.Chaff: return VehicleCountermeasures.Deploy(item, tracked, Combat.DecoyKind.Chaff);
            case VehicleTacticalCommand.Smoke:
                if (!VehicleGeometry.For(item).SmokeLaunchers || s.SmokeRounds == 0 || s.SmokeCooldown > 0) return false;
                s.SmokeCooldown = spec.SmokeInterval; s.SmokeRounds--; VehicleSmokeSystem.Deploy(item); break;
            case VehicleTacticalCommand.TurretYaw: s.TurretTarget = MathHelper.WrapAngle(aim); break;
            case VehicleTacticalCommand.TargetLock:
            {
                VehicleOpticalTracking optical = tracked.OpticalTracking ??= new VehicleOpticalTracking(item);
                return optical.Cue(tracked, character) || optical.Engage(tracked, character);
            }
            case VehicleTacticalCommand.TargetRelease:
                if (!tracked.Sensors.Track.Active && tracked.Sensors.CuedTrack == 0) return false;
                (tracked.OpticalTracking ??= new VehicleOpticalTracking(item)).Release(tracked, Combat.TrackLoss.Released);
                return true;
            case VehicleTacticalCommand.SensorAim:
                if (tracked.Sensors.SightHealth < .25f || tracked.Sensors.Track.Active || tracked.Sensors.CuedTrack != 0) return false;
                return Combat.StabilizedSight.Command(ref tracked.Sensors.Sight, aim);
            case VehicleTacticalCommand.SensorZoom:
                tracked.Sensors.Sight.Zoom = Math.Clamp(Combat.SightZoom.Decode(aim), 1f, tracked.Sensors.Spec.Sight.MaximumZoom);
                tracked.Sensors.Revision++;
                return true;
            case VehicleTacticalCommand.Radar:
                if (tracked.Sensors.RadarEnabled == aim > 0f) return false;
                tracked.Sensors.RadarEnabled = aim > 0f; tracked.Sensors.Revision++;
                return true;
            case VehicleTacticalCommand.CommanderAim: s.CommanderAim = MathHelper.WrapAngle(aim); break;
            case VehicleTacticalCommand.RadioMode:
                if (s.RadioCooldown > 0) return false;
                s.RadioCooldown = .2f; s.RadioMode ^= 1; break;
            case VehicleTacticalCommand.RadioChannel:
                if (s.RadioCooldown > 0) return false;
                s.RadioCooldown = .2f; s.RadioChannel = (byte)(s.RadioChannel % 16 + 1); break;
            default: return false;
        }
        s.Revision++; return true;
    }
}
