using System;
using Barotrauma;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleSensorFrames
{
    internal static Attitude Hull(Item vehicle, VostokVehicleComponent tracked)
    {
        if (tracked.Rotor is { } rotor) return rotor.State.Attitude;
        return Attitude.Planar(vehicle.body?.Rotation ?? 0f, tracked.Steering.Heading);
    }

    internal static Attitude Mounted(Item vehicle, VostokVehicleComponent tracked, SensorMount mount)
    {
        if (tracked.Rotor != null || mount == SensorMount.Hull) return Hull(vehicle, tracked);
        return Attitude.Planar(vehicle.body?.Rotation ?? 0f, tracked.Tactical.WorldTurretYaw);
    }

    internal static Vector3 Rate(Item vehicle, VostokVehicleComponent tracked) =>
        tracked.Rotor is { } rotor ? rotor.State.AngularVelocity : new Vector3(0f, 0f, vehicle.body?.AngularVelocity ?? 0f);

    internal static Vector2 Display(Item vehicle, VostokVehicleComponent tracked, Vector3 mount, SensorMount frame)
    {
        if (vehicle.body?.FarseerBody == null) return vehicle.WorldPosition;
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        return VehiclePoseSockets.World(vehicle, VehiclePoseSockets.Transform(vehicle, geometry.ModelDisplay(mount), frame == SensorMount.Turret));
    }

    internal static Vector2 Sim(Item vehicle, VostokVehicleComponent tracked, Vector3 mount, SensorMount frame) =>
        ConvertUnits.ToSimUnits(Display(vehicle, tracked, mount, frame));

    internal static Vector2 Velocity(Item vehicle, VostokVehicleComponent tracked, Vector2 origin, Vector3 mount, SensorMount frame)
    {
        if (vehicle.body?.FarseerBody is not { } body) return Vector2.Zero;
        Vector2 frameVelocity = vehicle.Submarine?.Velocity ?? Vector2.Zero;
        if (tracked.Rotor is { } rotor)
        {
            Vector3 offset = rotor.WorldModelOffset(mount);
            Vector3 rotational = Vector3.Cross(rotor.State.AngularVelocity, offset);
            return body.LinearVelocity + new Vector2(rotational.X, rotational.Y) + frameVelocity;
        }
        Vector2 velocity = body.GetLinearVelocityFromWorldPoint(origin - (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
        if (frame == SensorMount.Turret)
        {
            Vector3 pivot = tracked.Spec.Geometry.ModelMetres(new Vector3(tracked.Spec.Geometry.Gun.MountX, tracked.Spec.Geometry.Gun.MountHeight, 0f));
            Attitude hull = Hull(vehicle, tracked), mounted = Mounted(vehicle, tracked, frame);
            Vector3 offset = mounted.ToWorld(mount - pivot) * VehicleWorldScale.Range;
            Vector3 rotational = Vector3.Cross(hull.Up * -tracked.Tactical.TurretRate, offset);
            velocity += new Vector2(rotational.X, rotational.Y);
        }
        return velocity + frameVelocity;
    }

    internal static bool Beam(Item vehicle, VostokVehicleComponent tracked, out GuidanceBeam beam)
    {
        beam = default;
        SensorSuite suite = tracked.Sensors;
        if (suite.Spec.Sight is not { } spec) return false;
        Attitude attitude = Mounted(vehicle, tracked, suite.Spec.SightMount);
        if (!suite.Sight.InPlane(in attitude)) return false;
        Vector3 direction = suite.Sight.Direction(in attitude);
        Vector2 origin = Sim(vehicle, tracked, spec.Mount, suite.Spec.SightMount);
        beam = new GuidanceBeam(origin, new Vector2(direction.X, direction.Y), suite.Sight.LineRate, Velocity(vehicle, tracked, origin, spec.Mount, suite.Spec.SightMount));
        return beam.Valid;
    }
}
