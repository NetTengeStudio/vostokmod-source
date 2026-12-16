using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class ContactDissipation
{
    internal static float Scale(Vector2 velocity, Vector3 angularVelocity, float mass, in Attitude attitude, in InertiaSolver inertia,
        Vector2 force, Vector3 moment, float dt)
    {
        if (!(mass > 0f) || !(dt > 0f)) return 0f;
        double work = (double)velocity.X * force.X + (double)velocity.Y * force.Y +
            (double)angularVelocity.X * moment.X + (double)angularVelocity.Y * moment.Y + (double)angularVelocity.Z * moment.Z;
        Vector3 rate = inertia.WorldRate(in attitude, moment);
        double curvature = ((double)force.X * force.X + (double)force.Y * force.Y) / mass +
            (double)moment.X * rate.X + (double)moment.Y * rate.Y + (double)moment.Z * rate.Z;
        return curvature > 0d ? (float)Math.Clamp(-work / (dt * curvature), 0d, 1d) : 1f;
    }
}
