using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class GroundAerodynamics
{
    internal static Vector2 Force(Vector2 airVelocity, float density, float dragArea)
    {
        float speed = airVelocity.Length();
        return density > 0f && dragArea > 0f && float.IsFinite(speed)
            ? airVelocity * (-.5f * density * dragArea * speed) : Vector2.Zero;
    }
}
