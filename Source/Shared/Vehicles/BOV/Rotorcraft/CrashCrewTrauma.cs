using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class CrashCrewTrauma
{
    internal static Vector2 VelocityChange(float impulse, float mass, float inertia, Vector2 contactArm, Vector2 normal, Vector2 seatArm)
    {
        if (!(impulse > 0f) || !(mass > 0f) || !(inertia > 0f) || !float.IsFinite(impulse) || !float.IsFinite(mass) ||
            !float.IsFinite(inertia) || !float.IsFinite(contactArm.X) || !float.IsFinite(contactArm.Y) ||
            !float.IsFinite(seatArm.X) || !float.IsFinite(seatArm.Y) || !float.IsFinite(normal.X) || !float.IsFinite(normal.Y)) return default;
        float length = normal.LengthSquared();
        if (!(length > 0f) || !float.IsFinite(length)) return default;
        normal /= MathF.Sqrt(length);
        float angular = impulse * (contactArm.X * normal.Y - contactArm.Y * normal.X) / inertia;
        return normal * (impulse / mass) + new Vector2(-seatArm.Y, seatArm.X) * angular;
    }

    internal static float Damage(Vector2 velocityChange, float occupantMass, float safeSpeed, float crushStroke,
        float seatStroke, bool restrained, float joulesPerDamage, float maximumDamage)
    {
        float speedSquared = velocityChange.LengthSquared();
        if (!float.IsFinite(speedSquared) || !(occupantMass > 0f) || !float.IsFinite(occupantMass) ||
            !(crushStroke > 0f) || !float.IsFinite(crushStroke) || !(seatStroke >= 0f) || !float.IsFinite(seatStroke) ||
            !(safeSpeed >= 0f) || !float.IsFinite(safeSpeed) || !(joulesPerDamage > 0f) || !float.IsFinite(joulesPerDamage) ||
            !(maximumDamage > 0f) || !float.IsFinite(maximumDamage)) return 0f;
        float energy = .5f * occupantMass * MathF.Max(0f, speedSquared - safeSpeed * safeSpeed);
        float transmitted = restrained ? crushStroke / (crushStroke + seatStroke) : 1f;
        return MathF.Min(maximumDamage, energy * transmitted / joulesPerDamage);
    }
}
