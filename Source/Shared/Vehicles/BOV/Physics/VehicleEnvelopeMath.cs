using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleEnvelopeMath
{
    internal static Vector2 HalfExtent(float width, float height, float radius, float skin) =>
        new(MathF.Max(.01f, width * .5f + radius + .02f - skin), MathF.Max(.01f, height * .5f + radius + .02f - skin));

    internal static Vector2 RotatedBounds(Vector2 halfExtent, float rotation)
    {
        float c = MathF.Abs(MathF.Cos(rotation)), s = MathF.Abs(MathF.Sin(rotation));
        return new(halfExtent.X * c + halfExtent.Y * s, halfExtent.X * s + halfExtent.Y * c);
    }
}
