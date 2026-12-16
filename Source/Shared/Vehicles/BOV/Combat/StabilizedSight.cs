using System;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal sealed class SightSpec
{
    internal readonly string Name;
    internal readonly Vector3 Mount;
    internal readonly float Azimuth, Elevation, Depression, SlewRate, SlewAcceleration, Bandwidth, Stabilization;
    internal readonly float FieldOfView, OpticalZoom, MaximumZoom, Range, ManualRate, LaserRange, BeamRange, Visibility;
    internal readonly int Width, Height;
    internal readonly bool Thermal, Beam;
    internal readonly float DesignatorRange;
    internal readonly ushort LaserCode;

    internal SightSpec(XElement e)
    {
        Name = (string)e.Attribute("name") ?? "";
        Mount = new Vector3(VehicleModelData.Number(e, "x", -20f, 20f), VehicleModelData.Number(e, "y", -10f, 10f), VehicleModelData.Number(e, "z", -10f, 10f));
        Azimuth = Radians(e, "azimuthDegrees", 5f, 180f);
        Elevation = Radians(e, "elevationDegrees", 0f, 90f);
        Depression = Radians(e, "depressionDegrees", 0f, 90f);
        SlewRate = Radians(e, "slewDegreesPerSecond", 1f, 360f);
        SlewAcceleration = Radians(e, "slewAccelerationDegrees", 10f, 3600f);
        Bandwidth = VehicleModelData.Number(e, "bandwidthHz", .5f, 40f);
        Stabilization = VehicleModelData.Number(e, "stabilizationResidual", 0f, 1f);
        FieldOfView = Radians(e, "fieldOfViewDegrees", .2f, 90f);
        OpticalZoom = VehicleModelData.Number(e, "opticalZoom", 1f, 64f);
        MaximumZoom = VehicleModelData.Number(e, "maximumZoom", OpticalZoom, 128f);
        Range = VehicleModelData.Number(e, "rangeMetres", 100f, 40000f);
        ManualRate = Radians(e, "manualDegreesPerSecond", .1f, 120f);
        LaserRange = VehicleModelData.Number(e, "laserRangeMetres", 0f, 40000f);
        BeamRange = VehicleModelData.Number(e, "beamRangeMetres", 0f, 40000f);
        DesignatorRange = e.Attribute("designatorRangeMetres") == null ? 0 : VehicleModelData.Number(e,"designatorRangeMetres",0f,40000f);
        LaserCode = DesignatorRange > 0 ? (ushort)VehicleModelData.Integer(e,"laserCode",1,ushort.MaxValue) : (ushort)0;
        Visibility = VehicleModelData.Number(e, "visibilityMetres", 500f, 100000f);
        Width = VehicleModelData.Integer(e, "width", 64, 4096);
        Height = VehicleModelData.Integer(e, "height", 64, 4096);
        Thermal = (bool?)e.Attribute("thermal") ?? false;
        Beam = BeamRange > 0f;
    }

    internal SightSpec(Vector3 mount, float azimuth, float elevation, float depression, float slewRate, float slewAcceleration, float bandwidth,
        float stabilization, float fieldOfView, float opticalZoom, float maximumZoom, float range, float manualRate, int width, int height,
        float laserRange = 0f, float beamRange = 0f, float visibility = 20000f, bool thermal = true, string name = "")
    {
        Name = name; Mount = mount; Azimuth = azimuth; Elevation = elevation; Depression = depression; SlewRate = slewRate;
        SlewAcceleration = slewAcceleration; Bandwidth = bandwidth; Stabilization = stabilization; FieldOfView = fieldOfView;
        OpticalZoom = opticalZoom; MaximumZoom = maximumZoom; Range = range; ManualRate = manualRate; Width = width; Height = height;
        LaserRange = laserRange; BeamRange = beamRange; Beam = beamRange > 0f; Visibility = visibility; Thermal = thermal;
    }

    internal float PixelAngle(float zoom) => FieldOfView / MathF.Max(1f, zoom) / Width;

    private static float Radians(XElement e, string name, float min, float max) => VehicleModelData.Number(e, name, min, max) * MathF.PI / 180f;
}

internal struct SightState
{
    internal float Yaw, Elevation, Line, Slew;
    internal float Command, CommandRate, Zoom, LineRate;
    internal bool Commanded, LineKnown;

    internal readonly Vector3 Direction(in Attitude attitude)
    {
        float c = MathF.Cos(Elevation);
        return attitude.ToWorld(new Vector3(c * MathF.Cos(Yaw), MathF.Sin(Elevation), -c * MathF.Sin(Yaw)));
    }

    internal readonly float WorldAngle(in Attitude attitude)
    {
        Vector3 d = Direction(in attitude);
        return MathF.Atan2(d.Y, d.X);
    }

    internal readonly bool InPlane(in Attitude attitude)
    {
        Vector3 d = Direction(in attitude);
        return d.X * d.X + d.Y * d.Y >= StabilizedSight.MinimumInPlane * StabilizedSight.MinimumInPlane;
    }
}

internal static class SightZoom
{
    internal const float Range = 64f;
    internal static float Encode(float zoom) => Math.Clamp(zoom, 1f, Range) / Range * MathF.PI;
    internal static float Decode(float angle) => Math.Clamp(angle, 0f, MathF.PI) / MathF.PI * Range;
}

internal static class StabilizedSight
{
    internal const float MinimumInPlane = .7f;

    internal static bool Command(ref SightState state, float worldAngle, float worldRate = 0f)
    {
        if (!float.IsFinite(worldAngle) || !float.IsFinite(worldRate)) return false;
        state.Command = MathHelper.WrapAngle(worldAngle);
        state.CommandRate = worldRate;
        state.Commanded = true;
        return true;
    }

    internal static void Gimbal(SightSpec spec, in Attitude attitude, float worldAngle, out float yaw, out float elevation)
    {
        Vector3 target = attitude.ToBody(new Vector3(MathF.Cos(worldAngle), MathF.Sin(worldAngle), 0f));
        yaw = Math.Clamp(MathF.Atan2(-target.Z, target.X), -spec.Azimuth, spec.Azimuth);
        elevation = Math.Clamp(MathF.Atan2(target.Y, MathF.Sqrt(target.X * target.X + target.Z * target.Z)), -spec.Depression, spec.Elevation);
    }

    internal static void Step(SightSpec spec, ref SightState state, in Attitude attitude, Vector3 airframeRate, float health, float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt) || !attitude.IsFinite) return;
        float drive = float.IsFinite(health) ? Math.Clamp(health, 0f, 1f) : 0f;
        if (!state.Commanded) Command(ref state, MathF.Atan2(attitude.Forward.Y, attitude.Forward.X));
        if (!state.LineKnown) { state.Line = state.WorldAngle(in attitude); state.LineKnown = true; }
        float residual = spec.Stabilization + (1f - drive) * (1f - spec.Stabilization);
        float before = state.Line;
        float gain = MathHelper.TwoPi * spec.Bandwidth, maximum = spec.SlewRate * drive, acceleration = spec.SlewAcceleration * drive;
        float desired = Math.Clamp(state.CommandRate + gain * MathHelper.WrapAngle(state.Command - state.Line), -maximum, maximum);
        state.Slew += Math.Clamp(desired - state.Slew, -acceleration * dt, acceleration * dt);
        float leak = float.IsFinite(airframeRate.Z) ? airframeRate.Z * residual : 0f;
        state.Line = MathHelper.WrapAngle(state.Line + (state.Slew + leak) * dt);
        Gimbal(spec, in attitude, state.Line, out state.Yaw, out state.Elevation);
        float held = state.WorldAngle(in attitude);
        if (MathF.Abs(MathHelper.WrapAngle(held - state.Line)) > 1e-4f) { state.Line = held; state.Slew = 0f; }
        state.Zoom = Math.Clamp(state.Zoom <= 0f ? spec.OpticalZoom : state.Zoom, 1f, spec.MaximumZoom);
        float measured = MathHelper.WrapAngle(state.Line - before) / dt;
        state.LineRate += (measured - state.LineRate) * (1f - MathF.Exp(-dt * 20f));
    }
}
