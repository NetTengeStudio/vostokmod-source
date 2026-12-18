using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleAccessGeometry
{
    internal static bool CanReach(Character character, Item vehicle, out float distance, VehicleWorldClearance clearance = null)
    {
        distance = float.PositiveInfinity;
        if (character is not { Removed: false, IsDead: false, CanInteract: true } ||
            vehicle is not { Removed: false, IsHidden: false, ParentInventory: null, body: { Enabled: true } } || vehicle.Scale <= 0) return false;
        Vector2 nearest = NearestHullPoint(vehicle, character.WorldPosition);
        distance = Vector2.Distance(character.WorldPosition, nearest);
        return distance <= vehicle.InteractDistance &&
            (clearance ?? C4310Hatches.For(vehicle)?.Sight ?? new VehicleWorldClearance(character, vehicle)).HasLineOfSight(character.WorldPosition, nearest);
    }
    internal static Vector2 NearestHullPoint(Item vehicle, Vector2 world)
    {
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        Vector2 local = Local(vehicle, world);
        float x = Math.Clamp(local.X, geometry.FrontExtent, geometry.RearExtent);
        return World(vehicle, new Vector2(x, Math.Clamp(local.Y, -geometry.HullHeight * .5f, Deck(vehicle, x))));
    }
    internal static Vector2 Local(Item vehicle, Vector2 world)
    {
        Vector2 point = world - vehicle.WorldPosition;
        float angle = vehicle.body.Rotation, c = MathF.Cos(angle), s = MathF.Sin(angle);
        return new((point.X * c + point.Y * s) * vehicle.body.Dir / vehicle.Scale,
            (-point.X * s + point.Y * c) / vehicle.Scale);
    }
    internal static Vector2 World(Item vehicle, Vector2 local)
    {
        local.X *= vehicle.body.Dir; local *= vehicle.Scale;
        float angle = vehicle.body.Rotation, c = MathF.Cos(angle), s = MathF.Sin(angle);
        return vehicle.WorldPosition + new Vector2(local.X * c - local.Y * s, local.X * s + local.Y * c);
    }

    internal static Vector2 DoorWorld(Item vehicle, Vector2 local, float planeZ)
    {
        if (vehicle.GetComponent<VostokVehicleComponent>()?.Rotor == null) return World(vehicle, local);
        return VehiclePoseSockets.World(vehicle, new Vector3(local.X, local.Y, planeZ));
    }
    internal static Vector2 DoorLocal(Item vehicle, Vector2 world, float planeZ)
    {
        if (vehicle.GetComponent<VostokVehicleComponent>()?.Rotor is not { } rotor || vehicle.body?.FarseerBody is not { } body) return Local(vehicle, world);
        float scale = VehicleGeometry.For(vehicle).NominalScale / 100f * rotor.WorldScale;
        Vector2 offset = ConvertUnits.ToSimUnits(world) - body.Position - (vehicle.Submarine?.SimPosition ?? Vector2.Zero);
        Vector3 forward = rotor.State.Attitude.Forward, up = rotor.State.Attitude.Up, left = rotor.State.Attitude.Left;
        Vector2 rhs = offset / scale - planeZ * new Vector2(left.X, left.Y);
        Vector2 a = -new Vector2(forward.X, forward.Y), b = new(up.X, up.Y);
        float determinant = a.X * b.Y - a.Y * b.X;
        if (MathF.Abs(determinant) < 1e-5f) return Local(vehicle, world);
        return new((rhs.X * b.Y - rhs.Y * b.X) / determinant, (a.X * rhs.Y - a.Y * rhs.X) / determinant);
    }
    internal static float Deck(Item vehicle, float x)
    {
        float top = float.NegativeInfinity;
        if (!VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return 190;
        bool detached = vehicle.GetComponent<VostokVehicleComponent>()?.TurretDetached == true;
        for (int i = 0; i < definition.Fixtures.Length; i++)
        {
            ref readonly VehicleBodyFixtureSpec shape = ref definition.Fixtures[i];
            if (shape.Role == VehicleFixtureRole.Track || detached && shape.Role == VehicleFixtureRole.Turret) continue;
            Vector2[] points = shape.VerticesDisplay;
            if (points == null)
            {
                if (MathF.Abs(x - shape.XDisplay) <= shape.WidthDisplay * .5f)
                    top = MathF.Max(top, shape.YDisplay + shape.HeightDisplay * .5f);
                continue;
            }
            for (int v = 0; v < points.Length; v++)
            {
                Vector2 a = points[v], b = points[(v + 1) % points.Length];
                if (x < MathF.Min(a.X, b.X) || x > MathF.Max(a.X, b.X)) continue;
                float y = MathF.Abs(b.X - a.X) < .001f ? MathF.Max(a.Y, b.Y) : MathHelper.Lerp(a.Y, b.Y, (x - a.X) / (b.X - a.X));
                top = MathF.Max(top, y);
            }
        }
        return float.IsFinite(top) ? top : 190;
    }
    internal static bool OnDeck(Character worker, Item vehicle)
    {
        if (!VehiclePlatformMotion.IsStandingOn(worker, vehicle)) return false;
        Vector2 local = Local(vehicle, worker.WorldPosition);
        return local.X > VehicleGeometry.For(vehicle).FrontExtent && local.X < VehicleGeometry.For(vehicle).RearExtent && local.Y > Deck(vehicle, local.X) + 20;
    }
    internal static Vector2 HatchLocal(Item vehicle, byte seat) => Local(vehicle, VehiclePoseSockets.HatchWorld(vehicle, seat));
    internal static float LandingX(Item vehicle, Vector2 start) => start.X < 0 ? VehicleGeometry.For(vehicle).FrontLanding : VehicleGeometry.For(vehicle).RearLanding;
}
