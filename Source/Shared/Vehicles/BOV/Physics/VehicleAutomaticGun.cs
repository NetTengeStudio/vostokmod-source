using System;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;

namespace Vostok.Vehicles.Physics;

internal static class VehicleAutomaticGun
{
    internal static Vector2 Muzzle(Item vehicle, VehicleAutomaticSpec spec, float elevation)
    {
        return VehicleGeometry.For(vehicle).Gun.AutomaticMuzzle(vehicle,spec,elevation);
    }

    internal static bool Fire(Item vehicle, Character gunner, VostokVehicleComponent tracked, VehicleAutomaticStation station)
    {
        VehicleTacticalState s = tracked.Tactical;
        if (s.Automatic(station) is not { } mount || !mount.CanFire || !s.GunAligned || tracked.Interaction.HasTraversal ||
            !Operable(vehicle, tracked.Modules, station) || VostokVehicleRiderComponent.WeaponOperator(vehicle) != gunner) return false;
        float elevation = Plugin.GetLocalGunElevation(vehicle.ID);
        Vector2 direction = VehicleGeometry.For(vehicle).Gun.BarrelDirection(vehicle, elevation);
        ushort shot = unchecked((ushort)(mount.ShotSequence + 1));
        uint seed = (uint)(shot * 747796405u + vehicle.ID * 2891336453u + (uint)station * 277803737u);
        float spread = ((seed ^ (seed >> 16)) & 65535) / 32767.5f - 1;
        float angle = MathF.Atan2(direction.Y, direction.X) + spread * VehicleWorldScale.FlightAngle(mount.Spec.Spread) *
            VehicleBulletDispersion.Factor(s.AutomaticBloom, mount.Heat, vehicle.body.LinearVelocity.Length());
        s.AutomaticBloom = VehicleBulletDispersion.Grow(s.AutomaticBloom);
        direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        Vector2 origin = VehicleGeometry.For(vehicle).Gun.AutomaticMuzzle(vehicle,mount.Spec,elevation,shot);
        byte channelStation = VehicleMachineGunFlight.StationOf(station);
        VehicleBulletSpec bullet = mount.Bullet;
        if (!VehicleMachineGunFlight.Launch(vehicle, gunner, origin, direction, shot, bullet, channelStation)) return false;
        mount.Consume();
        s.Revision++;
        vehicle.body.FarseerBody.ApplyLinearImpulse(-direction * (bullet.Mass * bullet.Velocity),
            ConvertUnits.ToSimUnits(VehicleGeometry.For(vehicle).Gun.WorldMountPivot(vehicle, submarineLocal: true)));
        VehicleMachineGunChannel.Shot(vehicle, origin, angle, shot, channelStation);
        if (vehicle.AiTarget is { } target) target.SoundRange = target.MaxSoundRange;
        return true;
    }

    internal static void FireHeld(Item vehicle, Character gunner, VostokVehicleComponent tracked)
    {
        VehicleTacticalState s = tracked.Tactical;
        if (gunner is not { Removed: false, IsDead: false, AllowInput: true } || tracked.TurretDetached) return;
        for (int station = 0; station < VehicleAutomaticStations.Count; station++)
            if (s.TriggerHeld[station] > 0f)
                for (int shot = 0; shot < 21; shot++)
                    if (!Fire(vehicle, gunner, tracked, (VehicleAutomaticStation)station)) break;
    }

    internal static bool Operable(Item vehicle, VehicleModuleState modules, VehicleAutomaticStation station) =>
        VostokVehicleRiderComponent.WeaponOperator(vehicle) != null &&
        modules.Condition(station == VehicleAutomaticStation.Main ? VehicleModuleId.GunBarrel : VehicleModuleId.GunMantlet) < VehicleModuleCondition.Disabled;
}
