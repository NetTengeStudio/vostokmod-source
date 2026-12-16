using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleBulletBallistics
{
    internal const float MaximumStep = 1f / 60f;

    internal static void Step(ref Vector2 position, ref Vector2 velocity, float dragPerMetre, float referenceMach, float dt, in VehicleAir air)
    {
        if (!float.IsFinite(dt) || dt <= 0) return;
        velocity.Y -= VehicleBallistics.GravityMetersPerSecondSquared * dt;
        Vector2 relative = velocity - air.Wind;
        float speed = relative.Length();
        float shape = air.Liquid || !(air.SoundSpeed > 1f) ? 1f : ProjectileAerodynamics.Shape(air.Mach(speed, VehicleWorldScale.Speed), referenceMach);
        relative /= 1 + MathF.Max(0, dragPerMetre) * air.DensityRatio * shape * speed * dt;
        velocity = relative + air.Wind;
        position += velocity * dt;
    }

    internal static void Advance(ref Vector2 position, ref Vector2 velocity, float dragPerMetre, float referenceMach, float seconds, in VehicleAir air)
    {
        while (seconds > 1e-6f)
        {
            float step = MathF.Min(MaximumStep, seconds);
            Step(ref position, ref velocity, dragPerMetre, referenceMach, step, in air);
            seconds -= step;
        }
    }

    internal const float MuzzleVelocitySigma = .006f;

    internal static float MuzzleSpeed(float realVelocity, float powderFactor, ushort sequence, byte station)
    {
        uint seed = (uint)sequence * 2654435761u ^ (uint)station * 0x9e3779b9u;
        seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
        float a = (seed & 0xffff) * (1f / 65535f), b = (seed >> 16) * (1f / 65535f);
        float scatter = (a + b - 1f) * MuzzleVelocitySigma * 2.449f;
        return VehicleWorldScale.FlightSpeed(realVelocity) * (float.IsFinite(powderFactor) && powderFactor > 0 ? powderFactor : 1f) * (1f + scatter);
    }
}
