using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct RotorcraftImpact
{
    internal float Energy, Impulse;
    internal Vector2 Point, Normal;

    internal void Observe(float energy, Vector2 point, Vector2 normal, float impulse = 0f)
    {
        if (!float.IsFinite(energy) || energy <= Energy) return;
        Energy = energy; Point = point; Normal = normal; Impulse = float.IsFinite(impulse) ? MathF.Max(0f, impulse) : 0f;
    }
}

internal readonly struct RotorContactResponse(float impulse, float rotorSpeed, float dissipatedEnergy)
{
    internal readonly float Impulse = impulse, RotorSpeed = rotorSpeed, DissipatedEnergy = dissipatedEnergy;
}

internal static class RotorcraftImpactMath
{
    internal const float ClashRotorShare = .3f;

    internal static float InverseContactMass(float mass, float centroidalInertia, Vector2 arm, Vector2 normal)
    {
        if (!(mass > 0f) || !(centroidalInertia > 0f)) return 0f;
        float lever = arm.X * normal.Y - arm.Y * normal.X;
        return 1f / mass + lever * lever / centroidalInertia;
    }

    internal static float Energy(float closing, float inverseMass)
        => closing > 0f && inverseMass > 0f && float.IsFinite(closing) && float.IsFinite(inverseMass) ? .5f * closing * closing / inverseMass : 0f;

    internal static float HullDamage(float energy, float mass, float safeSpeed, float loadFactor, float crushStroke)
    {
        float safe = .5f * mass * safeSpeed * safeSpeed;
        float capacity = mass * RotorcraftFlightModel.Gravity * loadFactor * crushStroke;
        if (!(capacity > safe) || !float.IsFinite(energy)) return 0f;
        return Math.Clamp((energy - safe) / (capacity - safe), 0f, 1f);
    }

    internal static RotorContactResponse BladeResponse(float closing, float inverseBodyAndPeerMass, float rotorLever, float rotorInertia, float rotorSpeed)
    {
        if (!(closing > 0f) || !(inverseBodyAndPeerMass > 0f) || !(rotorInertia > 0f) || rotorSpeed < 0f ||
            !float.IsFinite(closing) || !float.IsFinite(inverseBodyAndPeerMass) || !float.IsFinite(rotorLever) || !float.IsFinite(rotorInertia) || !float.IsFinite(rotorSpeed)) return default;
        float inverse = inverseBodyAndPeerMass + rotorLever * rotorLever / rotorInertia;
        float impulse = closing / inverse;
        if (rotorLever > 0f) impulse = MathF.Min(impulse, rotorSpeed * rotorInertia / rotorLever);
        float speed = MathF.Max(0f, rotorSpeed - impulse * rotorLever / rotorInertia);
        float dissipated = impulse * (closing - .5f * impulse * inverse);
        if (speed == 0f && rotorLever > 0f)
        {
            float remaining = MathF.Max(0f, closing - impulse * inverse);
            float lockedImpulse = remaining / inverseBodyAndPeerMass;
            dissipated += .5f * remaining * lockedImpulse;
            impulse += lockedImpulse;
        }
        return new RotorContactResponse(impulse, speed, MathF.Max(0f, dissipated));
    }

    internal static float BladeMass(RotorSpec rotor) => 3f * rotor.Inertia / (rotor.Rotors * rotor.Blades * rotor.Radius * rotor.Radius);

    internal static int SweepSteps(float angle, float radius, float chord)
    {
        float maximum = 2f * MathF.Acos(Math.Clamp(1f - chord / (4f * radius), -1f, 1f));
        return Math.Clamp((int)MathF.Ceiling(MathF.Abs(angle) / maximum), 1, 64);
    }

    internal static Vector3 BladeVector(Attitude attitude, float angle, float radius) =>
        attitude.ToWorld(new Vector3(MathF.Cos(angle) * radius, 0f, MathF.Sin(angle) * radius));

    internal static Vector2 ProjectedExtent(Attitude attitude, float radius) => new(
        radius * MathF.Sqrt(attitude.Forward.X * attitude.Forward.X + attitude.Left.X * attitude.Left.X),
        radius * MathF.Sqrt(attitude.Forward.Y * attitude.Forward.Y + attitude.Left.Y * attitude.Left.Y));

    internal static float RotorAfterImpact(float speed, float inertia, float absorbedEnergy)
        => MathF.Sqrt(MathF.Max(0f, speed * speed - 2f * MathF.Max(0f, absorbedEnergy) / inertia));
}
