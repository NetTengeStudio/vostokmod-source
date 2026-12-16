using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleMassProperties
{
    internal static bool Turret(in VehicleBodyDefinition definition, float scale,
        out float mass, out Vector2 center, out float originInertia)
    {
        mass = definition.MassKg * definition.TurretMassShare;
        return Calculate(definition.Fixtures, mass, scale, 1, out center, out originInertia, onlyRole: VehicleFixtureRole.Turret);
    }

    internal static bool Calculate(ReadOnlySpan<VehicleBodyFixtureSpec> fixtures, float mass,
        float displayToMeters, float direction, out Vector2 center, out float originInertia, bool excludeTurret = false,
        VehicleFixtureRole? onlyRole = null)
    {
        center = default; originInertia = 0;
        if (fixtures.Length == 0 || !float.IsFinite(mass) || mass <= 0 ||
            !float.IsFinite(displayToMeters) || displayToMeters <= 0) return false;
        double weightSum = 0, xSum = 0, ySum = 0, momentSum = 0;
        for (int i = 0; i < fixtures.Length; i++)
        {
            ref readonly VehicleBodyFixtureSpec fixture = ref fixtures[i];
            if (excludeTurret && fixture.Role == VehicleFixtureRole.Turret) continue;
            if (onlyRole.HasValue && fixture.Role != onlyRole.Value) continue;
            double area2 = 0, cx6 = 0, cy6 = 0, polar12 = 0;
            int count = fixture.VerticesDisplay?.Length ?? 4;
            for (int v = 0; v < count; v++)
            {
                Vector2 a = Point(in fixture, v), b = Point(in fixture, (v + 1) % count);
                double cross = (double)a.X * b.Y - (double)b.X * a.Y;
                area2 += cross;
                cx6 += (a.X + b.X) * cross; cy6 += (a.Y + b.Y) * cross;
                polar12 += cross * ((double)a.X * a.X + (double)a.X * b.X + (double)b.X * b.X +
                    (double)a.Y * a.Y + (double)a.Y * b.Y + (double)b.Y * b.Y);
            }
            if (!double.IsFinite(area2) || area2 <= 0) return false;
            double weight = fixture.MassShare > 0 ? fixture.MassShare : area2 * .5;
            weightSum += weight;
            xSum += weight * cx6 / (3 * area2);
            ySum += weight * cy6 / (3 * area2);
            momentSum += weight * polar12 / (6 * area2);
        }
        if (weightSum <= 0 || !double.IsFinite(weightSum)) return false;
        float s = displayToMeters;
        center = new Vector2((float)(xSum / weightSum) * s * (direction < 0 ? -1 : 1),
            (float)(ySum / weightSum) * s);
        originInertia = (float)(mass * momentSum / weightSum * s * s);
        return float.IsFinite(originInertia) && originInertia > mass * center.LengthSquared();
    }

    private static Vector2 Point(in VehicleBodyFixtureSpec fixture, int index)
    {
        if (fixture.VerticesDisplay != null) return fixture.VerticesDisplay[index];
        return new Vector2(fixture.XDisplay + (index is 0 or 3 ? -.5f : .5f) * fixture.WidthDisplay,
            fixture.YDisplay + (index < 2 ? -.5f : .5f) * fixture.HeightDisplay);
    }
}
