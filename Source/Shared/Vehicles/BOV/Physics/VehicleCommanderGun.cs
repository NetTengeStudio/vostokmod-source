using System;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCommanderGun
{
    internal static Vector2 Muzzle(Item vehicle, VehicleTacticalState s) =>
        Point(vehicle, s, new Vector2(-VehicleGeometry.For(vehicle).Tactical.MachineGunBarrelLength, 0));

    internal static Vector2 Point(Item vehicle, VehicleTacticalState s, Vector2 gunMetres)
    {
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        float toDisplay = 100 / geometry.NominalScale;
        Matrix pose = MeshArticulation.MachineGun(false, geometry.Tactical.MachineGunTrunnion, geometry.Tactical.MachineGunAxis, s.MachineGunPitch, s.MachineGunYaw, 0);
        Vector3 local = Vector3.Transform(new Vector3(gunMetres * toDisplay, 0) + geometry.Tactical.MachineGunTrunnion, pose);
        return VehiclePoseSockets.World(vehicle, VehiclePoseSockets.Transform(vehicle, local, true));
    }
    internal static bool Fire(Item vehicle, Character commander, float angle, bool updateAim)
    {
        if (!VehicleFleetStore.IsAuthoritative || commander is not { Removed: false, IsDead: false, AllowInput: true } ||
            vehicle?.GetComponent<VostokVehicleComponent>() is not { } tracked ||
            VostokVehicleRiderComponent.Occupant(vehicle, 2) != commander || !float.IsFinite(angle)) return false;
        VehicleTacticalState s = tracked.Tactical;
        VehicleTacticalSpec spec = VehicleGeometry.For(vehicle).Tactical;
        if (!s.MachineGunEnabled || !spec.RemoteMount && (!s.HatchOpen || s.HatchFraction < .95f) || s.MachineGunRounds == 0 || s.MachineGunReload > 0 ||
            s.MachineGunCooldown > 0 || s.MachineGunHeat >= 1) return false;
        if (updateAim) s.CommanderAim = MathHelper.WrapAngle(angle);
        s.MachineGunTarget(angle, out float yaw, out float pitch);
        if (MathF.Abs(MathHelper.WrapAngle(yaw - s.MachineGunYaw)) > .035f || MathF.Abs(pitch - s.MachineGunPitch) > .035f ||
            MathF.Abs(MathF.Sin(s.WorldMachineGunYaw)) > .04f) return false;
        float projection = MathF.Cos(s.WorldMachineGunYaw);
        Vector2 direction = Vector2.TransformNormal(new Vector2(-MathF.Cos(s.MachineGunPitch) * projection, MathF.Sin(s.MachineGunPitch)),
            Matrix.CreateRotationZ(vehicle.body.Rotation));
        direction.Normalize();
        ushort shot = unchecked(++s.MachineGunShotSequence);
        uint seed = (uint)(shot * 747796405u + vehicle.ID * 2891336453u);
        float spread = ((seed ^ (seed >> 16)) & 65535) / 32767.5f - 1;
        float hullSpeed = vehicle.body.LinearVelocity.Length();
        float actualAngle = MathF.Atan2(direction.Y, direction.X) + spread * VehicleWorldScale.FlightAngle(spec.MachineGunSpread) *
            VehicleBulletDispersion.Factor(s.MachineGunBloom, s.MachineGunHeat, hullSpeed);
        actualAngle += (direction.X >= 0 ? 1f : -1f) * s.MachineGunClimb;
        direction = new Vector2(MathF.Cos(actualAngle), MathF.Sin(actualAngle));
        Vector2 origin = Muzzle(vehicle, s);
        if (!VehicleMachineGunFlight.Launch(vehicle, commander, origin, direction, shot, spec.CommanderBullet, VehicleMachineGunFlight.CommanderStation)) return false;
        s.MachineGunRounds--; s.MachineGunHeat = MathF.Min(1, s.MachineGunHeat + spec.GunHeat);
        s.MachineGunCooldown = spec.GunInterval; s.KickMachineGun(1); s.Revision++;
        Vector2 pivot = VehiclePoseSockets.MachineGunWorld(vehicle);
        vehicle.body.FarseerBody.ApplyLinearImpulse(-direction * (spec.MachineGunBulletMass * spec.MachineGunVelocity),
            ConvertUnits.ToSimUnits(pivot) - (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
        VehicleMachineGunChannel.Shot(vehicle, origin, actualAngle, shot, VehicleMachineGunFlight.CommanderStation);
        return true;
    }
}
