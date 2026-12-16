using System;

namespace Vostok.Vehicles.Rotorcraft;

internal static class RotorDownwash
{
    internal const float WakeContraction = 2f, ImpingementDiameters = 1.5f, OutwashPeakRadii = 1.6f, MaximumWakeSkew = 1.4f;
    internal const float SandThreshold = 6f, SnowThreshold = 4.5f, WaterThreshold = 8f;

    internal static float GroundWake(float induced, float height, float radius)
    {
        if (!(induced > 0f) || !(radius > 0f)) return 0f;
        float h = MathF.Max(0f, height) / (2f * radius);
        return WakeContraction * induced * (h <= ImpingementDiameters ? 1f : ImpingementDiameters / h);
    }

    internal static float Impingement(float height, float induced, float airspeed) =>
        MathF.Max(0f, height) * MathF.Tan(MathF.Min(MathF.Atan2(MathF.Abs(airspeed), MathF.Max(.1f, WakeContraction * induced)), MaximumWakeSkew)) * MathF.Sign(airspeed);

    internal static float Outwash(float groundWake, float radius, float distance)
    {
        if (!(groundWake > 0f) || !(radius > 0f)) return 0f;
        float r = MathF.Abs(distance) / radius;
        if (r <= OutwashPeakRadii) return groundWake * MathF.Max(.35f, r / OutwashPeakRadii);
        return groundWake * OutwashPeakRadii / r;
    }

    internal static float Reach(float groundWake, float radius, float threshold) =>
        groundWake <= threshold ? 0f : radius * OutwashPeakRadii * groundWake / threshold;

    internal const float PushSpeed = 3f, PushDrag = 1.1f, PushLift = .15f, MaximumPushAcceleration = 25f;

    internal static float Pressure(float density, float speed) => .5f * density * speed * speed;

    internal static Microsoft.Xna.Framework.Vector2 Push(float density, float outwash, float area, float mass, float direction)
    {
        if (!(outwash > PushSpeed) || !(area > 0f) || !(mass > 0f)) return Microsoft.Xna.Framework.Vector2.Zero;
        float force = MathF.Min(Pressure(density, outwash) * PushDrag * area, mass * MaximumPushAcceleration);
        return new Microsoft.Xna.Framework.Vector2(MathF.Sign(direction) * force, PushLift * force);
    }

    internal static float Lift(float outwash, float threshold) =>
        outwash <= threshold ? 0f : Math.Clamp((outwash - threshold) / threshold, 0f, 1f);
}
