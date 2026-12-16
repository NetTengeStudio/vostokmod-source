using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class RigidMotion2D
{
    internal static Vector2 AtPoint(Vector2 centerVelocity, float angularVelocity, Vector2 arm) =>
        centerVelocity + new Vector2(-arm.Y, arm.X) * angularVelocity;
}
