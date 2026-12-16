using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehiclePoseSockets
{
    internal static Vector3 Transform(Item vehicle, Vector3 local, bool turret)
    {
        VostokVehicleComponent tracked = vehicle.GetComponent<VostokVehicleComponent>();
        if (tracked == null) return local;
        VehicleGeometry geometry = tracked.Spec.Geometry;
        if (turret)
        {
            Vector3 pivot = geometry.Gun.Mount;
            local = Vector3.Transform(local - pivot, Matrix.CreateRotationY(tracked.Tactical.TurretYaw)) + pivot;
        }
        return tracked.Rotor!=null ? local : Vector3.Transform(local, Matrix.CreateRotationY(tracked.Steering.Heading));
    }
    internal static Vector3 Hatch(Item vehicle, int seat, float rise = 0)
    {
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        if ((uint)seat >= (uint)geometry.SeatCount) seat = 0;
        VehicleSeatSpec spec = geometry.Seats[seat];
        return Transform(vehicle, spec.Hatch + new Vector3(0, rise, 0), spec.Turret);
    }
    internal static Vector2 World(Item vehicle, Vector3 projected)
    {
        if (vehicle.GetComponent<VostokVehicleComponent>() is { Rotor: { } rotor } && vehicle.body?.FarseerBody is { } body)
            return Airframe(vehicle, rotor, body, VehicleGeometry.For(vehicle).ModelMetres(projected));
        return vehicle.WorldPosition + Vector2.Transform(new Vector2(projected.X, projected.Y) * vehicle.Scale,
            Matrix.CreateRotationZ(vehicle.body.Rotation));
    }
    internal static Vector2 Airframe(Item vehicle, RotorcraftRuntime rotor, Body body, Vector3 metres)
    {
        Vector3 offset = rotor.State.Attitude.ToWorld(metres) * rotor.WorldScale;
        Vector2 submarineFrame = vehicle.Submarine?.SimPosition ?? Vector2.Zero;
        return ConvertUnits.ToDisplayUnits(body.Position + submarineFrame + new Vector2(offset.X, offset.Y));
    }
    internal static float Nearness(Item vehicle, Vector3 local) =>
        vehicle.GetComponent<VostokVehicleComponent>() is { Rotor: { } rotor } ? -rotor.WorldModelOffset(VehicleGeometry.For(vehicle).ModelMetres(local)).Z : 0f;
    internal static Vector2 Up(Item vehicle)
    {
        if (vehicle.GetComponent<VostokVehicleComponent>() is { Rotor: { } rotor })
        {
            Vector2 up = new(rotor.State.Attitude.Up.X, rotor.State.Attitude.Up.Y);
            if (up.LengthSquared() > .01f) return Vector2.Normalize(up);
        }
        float rotation = vehicle.body?.Rotation ?? 0f;
        return new Vector2(-MathF.Sin(rotation), MathF.Cos(rotation));
    }
    internal static Vector2 HatchWorld(Item vehicle, int seat, float rise = 0) => World(vehicle, Hatch(vehicle, seat, rise));
    internal static bool TryCabinPlane(Item vehicle, float depth, out Matrix transform)
    {
        transform = Matrix.Identity;
        if (vehicle.GetComponent<VostokVehicleComponent>()?.Rotor is not { } rotor) return false;
        float units = VehicleGeometry.For(vehicle).NominalScale / 100f * rotor.WorldScale;
        Vector2 origin = ConvertUnits.ToSimUnits(World(vehicle, new Vector3(0, 0, depth)));
        return Animation.VehicleDoorFrame.TryProjectedPlane(origin, rotor.State.Attitude.Forward, rotor.State.Attitude.Up, units, out transform);
    }

    internal static Vector2 MachineGunWorld(Item vehicle) => World(vehicle, Transform(vehicle, VehicleGeometry.For(vehicle).Tactical.MachineGunTrunnion, true));
}
