using System;
using Barotrauma;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleTacticalInput
{
    private static double nextShot;
    private static double nextAim, nextCoaxial, nextWinchPulse;
    private static ushort owner;
    private static sbyte lastWinchDrive;
    internal static void Update()
    {
        if (!VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item item, out int seat)) { VehicleCockpitInput.Follow(null, -1); lastWinchDrive = 0; return; }
        VehicleCockpitInput.Follow(item, seat);
        RotorcraftCockpitView.Update(item, seat);
        if (VehicleUiInput.KeyboardBlocked) return;
        if (owner != item.ID) { owner = item.ID; nextShot = nextCoaxial = nextWinchPulse = 0; lastWinchDrive = 0; }
        if (VehicleClientSettings.RadioMode.IsHit()) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.RadioMode);
        if (VehicleClientSettings.RadioChannel.IsHit()) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.RadioChannel);
        if (C4310Passage.IsTruck(item))
        {
            if (seat == 0)
            {
                // Built-in K-4310 hydraulic winch:
                // G = attach/detach toward cursor (or nearest solid anchor), R = reel in, V = pay out slack.
                if (VehicleClientSettings.Smoke.IsHit() && Screen.Selected?.Cam != null)
                {
                    Vector2 aimWorld = Screen.Selected.Cam.ScreenToWorld(PlayerInput.MousePosition);
                    VehicleTowChannel.SendWinchToggle(item, aimWorld);
                }
                sbyte drive = (sbyte)((VehicleClientSettings.Rangefinder.IsDown() ? 1 : 0) - (VehicleClientSettings.Trajectory.IsDown() ? 1 : 0));
                if (VehicleTowService.HasBuiltInWinch(item))
                {
                    if (drive != lastWinchDrive || (drive != 0 && Timing.TotalTime >= nextWinchPulse))
                    {
                        VehicleTowChannel.SendWinchDrive(item, drive);
                        lastWinchDrive = drive;
                        nextWinchPulse = Timing.TotalTime + 0.12;
                    }
                }
                else if (lastWinchDrive != 0)
                {
                    lastWinchDrive = 0;
                }
            }
            return;
        }
        if (VehicleClientSettings.Smoke.IsHit() && Core.VehicleGeometry.For(item).SmokeLaunchers) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Smoke);
        var vehicleTracked = item.GetComponent<VostokVehicleComponent>();
        if (seat == 1 && vehicleTracked?.Rotor == null && !VehicleUiInput.PointerBlocked && Screen.Selected?.Cam != null && Timing.TotalTime >= nextAim)
        {
            nextAim = Timing.TotalTime + .1;
            var tracked = vehicleTracked;
            Vector2 point = Screen.Selected.Cam.ScreenToWorld(VehicleOptics.LocalVehicleId == item.ID ? VehicleOptics.AimCenter : PlayerInput.MousePosition);
            Vector2 local = Vector2.Transform(point - Core.VehicleGeometry.For(item).Gun.WorldMountPivot(item), Matrix.CreateRotationZ(-item.body.Rotation));
            int manual = (VehicleClientSettings.TurretRight.IsDown() ? 1 : 0) - (VehicleClientSettings.TurretLeft.IsDown() ? 1 : 0);
            bool followingSight = Core.VehicleGeometry.For(item).Launcher is { } launcher && VehicleMissileLauncher.FollowsSight(tracked, launcher);
            if (!followingSight && (manual != 0 || VehicleFireSupport.Book.ForVehicle(item.ID) is not { AutoLay: true }))
            {
                float yaw = manual != 0 ? tracked.Tactical.TurretYaw + manual * .25f :
                    (local.X <= 0 ? 0 : MathF.PI) - tracked.Steering.Heading;
                VehicleTacticalChannel.Send(item, VehicleTacticalCommand.TurretYaw, yaw);
            }
        }
        if (seat == 1 && Core.VehicleGeometry.For(item).Automatic[(int)Core.VehicleAutomaticStation.Coaxial] is { } coaxial &&
            !VehicleUiInput.PointerBlocked && VehicleClientSettings.CoaxialFire.IsDown() && Timing.TotalTime >= nextCoaxial)
        {
            nextCoaxial = Timing.TotalTime + VehicleTacticalState.TriggerLease * .4;
            VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Coaxial);
        }
        if (vehicleTracked?.Rotor != null && seat < Core.VehicleSeats.MinimumCrew && RotorcraftInputSampler.EjectRequested((float)Timing.Step))
            VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Eject);
        if (vehicleTracked?.Rotor != null)
        {
            if (VehicleClientSettings.Flares.IsHit()) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Flare);
            if (VehicleClientSettings.Chaff.IsHit()) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Chaff);
        }
        bool missiles = Core.VehicleGeometry.For(item).Launcher != null || vehicleTracked?.Rotor?.Spec.Stores.Has(Rotorcraft.StoreKind.Missiles) == true;
        if (seat == VostokVehicleRiderComponent.WeaponStation(item) && missiles && (vehicleTracked?.Rotor == null || seat == 0) && VehicleClientSettings.Launcher.IsHit())
            VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Launcher);
        if (seat != 2 || !Core.VehicleGeometry.For(item).Tactical.CommanderGun) return;
        if (VehicleClientSettings.Hatch.IsHit()) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Hatch);
        if (VehicleClientSettings.MachineGunReload.IsHit()) VehicleTacticalChannel.Send(item, VehicleTacticalCommand.ReloadMachineGun);
        if (VehicleUiInput.PointerBlocked || Screen.Selected?.Cam == null) return;
        Vector2 target = Screen.Selected.Cam.ScreenToWorld(PlayerInput.MousePosition);
        Vector2 from = VehiclePoseSockets.MachineGunWorld(item);
        Vector2 direction = target - from;
        if (direction.LengthSquared() < 1) return;
        float aim = MathF.Atan2(direction.Y, direction.X);
        if (Timing.TotalTime >= nextAim) { nextAim = Timing.TotalTime + .05; VehicleTacticalChannel.Send(item, VehicleTacticalCommand.CommanderAim, aim); }
        if (!VehicleClientSettings.MachineGunFire.IsDown() || Timing.TotalTime < nextShot) return;
        nextShot = Timing.TotalTime + Core.VehicleGeometry.For(item).Tactical.GunInterval;
        VehicleTacticalChannel.Send(item, VehicleTacticalCommand.MachineGun, aim);
    }
}
