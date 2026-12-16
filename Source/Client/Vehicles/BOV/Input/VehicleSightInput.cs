using System;
using Barotrauma;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleSightInput
{
    private const double SendInterval = .05, ZoomInterval = .15;
    private const float DeadZone = .04f, Expo = 1.6f, StickRadiusShare = .35f;
    private static ushort owner;
    private static double nextSend, nextZoom;
    private static float sentCommand = float.NaN, sentZoom = float.NaN;

    internal static void Reset()
    {
        owner = 0; nextSend = nextZoom = 0; sentCommand = sentZoom = float.NaN;
    }

    internal static float Deflection(Vector2 offset, float radius)
    {
        if (!(radius > 0f)) return 0f;
        float magnitude = offset.Length() / radius;
        if (magnitude <= DeadZone) return 0f;
        float shaped = MathF.Pow(Math.Clamp((magnitude - DeadZone) / (1f - DeadZone), 0f, 1f), Expo);
        return shaped;
    }

    internal static void Update(Item vehicle, float zoom, float dt)
    {
        if (vehicle?.GetComponent<VostokVehicleComponent>() is not { } tracked || tracked.Sensors.Spec.Sight is not { } spec) { Reset(); return; }
        SensorSuite suite = tracked.Sensors;
        if (owner != vehicle.ID) { Reset(); owner = vehicle.ID; }
        double now = Timing.TotalTime;
        if (!VehicleUiInput.KeyboardBlocked)
        {
            if (VehicleClientSettings.TargetLock.IsHit()) ToggleTrack(vehicle);
            if (VehicleClientSettings.RadarPower.IsHit() && suite.Spec.Radar != null)
                VehicleTacticalChannel.Send(vehicle, VehicleTacticalCommand.Radar, suite.RadarEnabled ? 0f : 1f);
        }
        if (MathF.Abs(zoom - sentZoom) > .05f && now >= nextZoom)
        {
            nextZoom = now + ZoomInterval; sentZoom = zoom;
            suite.Sight.Zoom = Math.Clamp(zoom, 1f, spec.MaximumZoom);
            VehicleTacticalChannel.Send(vehicle, VehicleTacticalCommand.SensorZoom, SightZoom.Encode(zoom));
        }
        if (suite.Track.Active || suite.CuedTrack != 0 || suite.SightHealth < .25f || VehicleUiInput.PointerBlocked || !(dt > 0f)) return;
        Vector2 centre = new(GameMain.GraphicsWidth * .5f, GameMain.GraphicsHeight * .5f);
        Vector2 offset = PlayerInput.MousePosition - centre;
        float deflection = Deflection(offset, MathF.Min(centre.X, centre.Y) * 2f * StickRadiusShare);
        float rate = 0f;
        if (deflection > 0f)
        {
            Vector2 screen = Vector2.Normalize(offset);
            Rotorcraft.Attitude attitude = VehicleSensorFrames.Mounted(vehicle, tracked, suite.Spec.SightMount);
            float los = suite.Sight.WorldAngle(in attitude);
            Vector2 across = new(-MathF.Sin(los), MathF.Cos(los));
            float lateral = Vector2.Dot(new Vector2(screen.X, -screen.Y), across);
            rate = MathF.Sign(lateral) * deflection * spec.ManualRate / MathF.Max(1f, zoom) * MathF.Min(1f, MathF.Abs(lateral) * 1.5f);
            StabilizedSight.Command(ref suite.Sight, suite.Sight.Command + rate * dt, rate);
        }
        if (now < nextSend || !suite.Sight.Commanded) return;
        if (deflection <= 0f && MathF.Abs(MathHelper.WrapAngle(suite.Sight.Command - sentCommand)) < 1e-4f) return;
        nextSend = now + SendInterval; sentCommand = suite.Sight.Command;
        VehicleTacticalChannel.Send(vehicle, VehicleTacticalCommand.SensorAim, suite.Sight.Command);
    }

    internal static void ToggleTrack(Item vehicle)
    {
        if (vehicle?.GetComponent<VostokVehicleComponent>() is not { } tracked || tracked.Sensors.Spec.Tracker == null) return;
        VehicleTacticalChannel.Send(vehicle, tracked.Sensors.Track.Active || tracked.Sensors.CuedTrack != 0 ? VehicleTacticalCommand.TargetRelease : VehicleTacticalCommand.TargetLock);
    }
}
