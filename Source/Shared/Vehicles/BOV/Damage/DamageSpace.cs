using Barotrauma;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal static class DamageSpace
{
    internal static Vector2 Point(Item vehicle, Vector2 world) => -VehicleAccessGeometry.Local(vehicle, world);

    internal static Vector2 Direction(Item vehicle, Vector2 worldDirection)
    {
        float rotation = vehicle.body?.Rotation ?? 0f;
        float cosine = System.MathF.Cos(rotation), sine = System.MathF.Sin(rotation);
        float facing = vehicle.body?.Dir < 0f ? -1f : 1f;
        return new Vector2(-(worldDirection.X * cosine + worldDirection.Y * sine) * facing,
            -(-worldDirection.X * sine + worldDirection.Y * cosine));
    }
}
