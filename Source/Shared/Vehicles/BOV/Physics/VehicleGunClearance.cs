using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleGunClearance
{
    private const float Margin = 14f;

    internal static float MinimumElevation(Item vehicle, float worldTurretYaw)
    {
        VehicleGunGeometry gun = VehicleGeometry.For(vehicle).Gun;
        float lowest = -gun.DepressionLimit;
        if (vehicle?.body == null || !float.IsFinite(worldTurretYaw) || vehicle.GetComponent<VostokVehicleComponent>() is not { } tracked ||
            !VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.Value, out VehicleBodyDefinition definition)) return lowest;
        float cosine = MathF.Cos(worldTurretYaw), direction = vehicle.body.Dir < 0f ? -1f : 1f;
        ref GunClearanceMemo memo = ref tracked.GunClearance;
        if (memo.TryGet(gun, definition.Fixtures, cosine, direction, out float cached)) return cached;
        float result = Solve(in definition, cosine, direction, gun, lowest);
        memo.Set(gun, definition.Fixtures, cosine, direction, result);
        return result;
    }

    private static float Solve(in VehicleBodyDefinition definition, float cosine, float dir, VehicleGunGeometry gun, float lowest)
    {
        float pivotX = (gun.MountX * dir + (gun.TrunnionX - gun.MountX) * cosine) * dir;
        for (float elevation = lowest; elevation <= gun.ElevationLimit; elevation += .01f)
        {
            bool clear = true;
            float horizontal = -cosine * MathF.Cos(elevation) * dir, vertical = MathF.Sin(elevation);
            for (int s = 1; s <= 8 && clear; s++)
            {
                float distance = gun.MuzzleDistance * (.1f + .9f * s / 8f);
                float x = pivotX + horizontal * distance;
                if (gun.TrunnionHeight + vertical * distance < HullTop(in definition, x) + Margin) clear = false;
            }
            if (clear) return elevation;
        }
        return gun.ElevationLimit;
    }

    private static float HullTop(in VehicleBodyDefinition definition, float x)
    {
        float top = float.NegativeInfinity;
        for (int i = 0; i < definition.Fixtures.Length; i++)
        {
            ref readonly VehicleBodyFixtureSpec shape = ref definition.Fixtures[i];
            if (shape.Role is not (VehicleFixtureRole.Hull or VehicleFixtureRole.Roof)) continue;
            Vector2[] points = shape.VerticesDisplay;
            if (points == null)
            {
                if (MathF.Abs(x - shape.XDisplay) <= shape.WidthDisplay * .5f) top = MathF.Max(top, shape.YDisplay + shape.HeightDisplay * .5f);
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
        return float.IsFinite(top) ? top : float.NegativeInfinity;
    }
}
