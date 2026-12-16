using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal enum RotorcraftPhase : byte { Alive, Critical, Destroyed, AirborneWreck, Impact, Settling, Sleeping }

internal struct RotorcraftLifecycleInput
{
    internal bool Destroyed, Critical, Touching;
    internal float SpecificEnergy, ImpactSpeed;
    internal bool RestObserved;
    internal float RestEnergy;
}

internal struct QuietClock
{
    internal const float QuietEnergy = .01f, WakeEnergy = .08f, QuietSeconds = .75f, AverageSeconds = .25f;
    internal float Seconds, Average;
    private bool primed;

    internal bool Step(float specificEnergy, float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt)) return false;
        float energy = float.IsFinite(specificEnergy) ? MathF.Max(0f, specificEnergy) : float.MaxValue;
        if (!primed) { Average = energy; primed = true; }
        else Average += (energy - Average) * (1f - MathF.Exp(-dt / AverageSeconds));
        Seconds = Average < QuietEnergy ? Seconds + dt : 0f;
        return Seconds >= QuietSeconds;
    }

    internal static bool Disturbed(float specificEnergy) => !(specificEnergy <= WakeEnergy);
}

internal struct RotorcraftLifecycle
{
    internal const float ImpactSeconds = .6f, ImpactSpeed = 2f;
    internal RotorcraftPhase Phase;
    internal float Age;
    internal QuietClock Quiet;

    internal readonly bool Wrecked => Phase >= RotorcraftPhase.Destroyed;
    internal readonly bool Controllable => Phase <= RotorcraftPhase.Critical;
    internal readonly bool Asleep => Phase == RotorcraftPhase.Sleeping;

    internal static float SpecificEnergy(Vector2 velocity, Vector3 worldAngularVelocity, in Attitude attitude, in InertiaTensor inertia, float mass)
    {
        if (!(mass > 0f)) return 0f;
        Vector3 omega = attitude.ToBody(worldAngularVelocity);
        float rotational = .5f * Vector3.Dot(omega, inertia.Multiply(omega)) / mass;
        float energy = .5f * velocity.LengthSquared() + (float.IsFinite(rotational) ? MathF.Max(0f, rotational) : 0f);
        return float.IsFinite(energy) ? energy : float.MaxValue;
    }

    internal RotorcraftPhase Step(in RotorcraftLifecycleInput input, float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt)) return Phase;
        RotorcraftPhase next = Next(in input, dt);
        if (next != Phase) { Phase = next; Age = 0f; Quiet = default; }
        else Age += dt;
        return Phase;
    }

    private RotorcraftPhase Next(in RotorcraftLifecycleInput input, float dt)
    {
        if (!input.Destroyed) return input.Critical ? RotorcraftPhase.Critical : RotorcraftPhase.Alive;
        switch (Phase)
        {
            case RotorcraftPhase.Alive or RotorcraftPhase.Critical:
                return RotorcraftPhase.Destroyed;
            case RotorcraftPhase.Destroyed:
                return input.Touching ? RotorcraftPhase.Settling : RotorcraftPhase.AirborneWreck;
            case RotorcraftPhase.AirborneWreck:
                if (!input.Touching) return Phase;
                return input.ImpactSpeed >= ImpactSpeed ? RotorcraftPhase.Impact : RotorcraftPhase.Settling;
            case RotorcraftPhase.Impact:
                return Age + dt >= ImpactSeconds ? RotorcraftPhase.Settling : Phase;
            case RotorcraftPhase.Settling:
                if (!input.Touching) return QuietClock.Disturbed(input.SpecificEnergy) ? RotorcraftPhase.AirborneWreck : Phase;
                return Quiet.Step(input.RestObserved ? input.RestEnergy : input.SpecificEnergy, dt) ? RotorcraftPhase.Sleeping : Phase;
            case RotorcraftPhase.Sleeping:
                return QuietClock.Disturbed(input.SpecificEnergy) ? (input.Touching ? RotorcraftPhase.Settling : RotorcraftPhase.AirborneWreck) : Phase;
            default:
                return Phase;
        }
    }
}
