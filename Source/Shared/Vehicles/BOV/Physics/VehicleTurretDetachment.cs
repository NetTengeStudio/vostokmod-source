using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleTurretDetachment
{
    internal static void Detach(Item vehicle, VostokVehicleComponent tracked, float launchSpeed)
    {
        if (GameMain.NetworkMember?.IsClient == true || tracked.TurretDetached || vehicle.body == null) return;
        VehicleGeometry geometry = tracked.Spec.Geometry;
        float yaw = tracked.Tactical.WorldTurretYaw;
        float direction = MathF.Cos(yaw) < 0 ? -1 : 1;
        float elevation = vehicle.GetComponent<VostokVehicleWeaponComponent>()?.GunElevation ?? 0;
        string wreckPrefab = direction < 0 ? geometry.WreckLeftPrefab : geometry.WreckPrefab;
        if (!float.IsFinite(launchSpeed) || launchSpeed < 0f || string.IsNullOrEmpty(wreckPrefab) ||
            Entity.Spawner == null || !ItemPrefab.Prefabs.TryGet(wreckPrefab, out ItemPrefab prefab)) return;
        tracked.TurretDetached = true;
        tracked.IgnitionOn = false;
        tracked.WreckFireSeconds = 45;
        VehicleBoardingService.RemoveItem(vehicle.ID);
        tracked.Modules.ApplyDamage(VehicleModuleId.Turret, 1);
        tracked.Modules.ApplyDamage(VehicleModuleId.GunBarrel, 1);
        tracked.Modules.ApplyDamage(VehicleModuleId.GunMantlet, 1);
        tracked.Modules.ApplyDamage(VehicleModuleId.Hatch, 1);
        PhysicsBody body = vehicle.body;
        Vector2 center = tracked.Spec.Geometry.WreckCenter;
        Vector3 pivot = new(geometry.Gun.MountX, geometry.Gun.MountHeight, 0);
        Vector3 socket = Vector3.Transform(new Vector3(center, 0) - pivot, Matrix.CreateRotationY(tracked.Tactical.TurretYaw)) + pivot;
        socket = Vector3.Transform(socket, Matrix.CreateRotationY(tracked.Steering.Heading));
        Vector2 world = vehicle.WorldPosition + Vector2.Transform(new Vector2(socket.X, socket.Y) * vehicle.Scale, Matrix.CreateRotationZ(vehicle.body.Rotation));
        Vector2 position = vehicle.Position + world - vehicle.WorldPosition;
        Vector2 inherited = body.FarseerBody.GetLinearVelocityFromWorldPoint(ConvertUnits.ToSimUnits(position));
        Vector2 up = new(-MathF.Sin(body.Rotation), MathF.Cos(body.Rotation));
        float lean = (Core.DestructionProfile.Unit(vehicle.ID, 2) * 2f - 1f) * .4f;
        Vector2 velocity = inherited + Vector2.Normalize(up + new Vector2(lean, 0f)) * launchSpeed;
        if (VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition))
        {
            tracked.SeparationImpulse = -(velocity - inherited) * definition.MassKg * definition.TurretMassShare;
            tracked.SeparationPoint = ConvertUnits.ToSimUnits(position);
        }
        float spin = body.FarseerBody.AngularVelocity;
        float rotation = body.Rotation;
        Submarine frame = vehicle.Submarine;
        float scale = vehicle.Scale;
        Action<Item> launch = debris =>
        {
            if (debris?.body == null) return;
            debris.Scale = scale;
            if (debris.GetComponent<VostokVehicleTurretWreckComponent>() is { } wreck)
            { wreck.PublishPose(yaw, elevation); wreck.ConfigureCollision(); }
            debris.SetTransform(ConvertUnits.ToSimUnits(position), rotation, findNewHull: false, setPrevTransform: true);
            debris.body.FarseerBody.LinearVelocity = velocity;
            debris.body.FarseerBody.AngularVelocity = spin;
            debris.body.FarseerBody.IsBullet = true;
        };
        Entity.Spawner.AddItemToSpawnQueue(prefab, position, frame, onSpawned: launch);
    }
}
