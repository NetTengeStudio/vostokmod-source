using System;

namespace Vostok.Vehicles.Rotorcraft;

internal struct StopPlan
{
    internal float Speed, Acceleration;
    internal bool Known;

    internal readonly bool Settled => Known && Speed == 0f && Acceleration == 0f;

    internal void Begin(float speed, float acceleration)
    {
        Speed = speed; Acceleration = acceleration; Known = true;
    }

    internal void Step(ref float position, float accelerationLimit, float jerk, float settleJerk, float dt)
    {
        if (!(dt > 0f) || !(accelerationLimit > 0f) || !(jerk > 0f) || !(settleJerk > 0f) || Speed == 0f) { Speed = Acceleration = 0f; return; }
        float desired = -MathF.Sign(Speed) * MathF.Min(accelerationLimit, MathF.Sqrt(2f * settleJerk * MathF.Abs(Speed)));
        Acceleration += Math.Clamp(desired - Acceleration, -jerk * dt, jerk * dt);
        float next = Speed + Acceleration * dt;
        if (MathF.Sign(next) != MathF.Sign(Speed) || MathF.Abs(next) <= jerk * dt * dt)
        {
            position += .5f * Speed * dt * MathF.Abs(Speed / (Speed - next));
            Speed = Acceleration = 0f;
            return;
        }
        position += .5f * (Speed + next) * dt;
        Speed = next;
    }
}
