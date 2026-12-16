using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class BodyInertia
{
    internal static float AboutOrigin(float centroidal, float mass, Vector2 localCenter) => centroidal + mass * localCenter.LengthSquared();
    internal static float Centroidal(float originInertia, float mass, Vector2 localCenter) => originInertia - mass * localCenter.LengthSquared();
}
