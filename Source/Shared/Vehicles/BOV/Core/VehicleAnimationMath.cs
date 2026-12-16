using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal enum VehicleMotionTiming : byte
{
    Quintic,
    Smooth,
    EaseIn,
    EaseOut,
    Linear
}

internal static class VehicleAnimationMath
{
    internal static void Spring(ref float value, ref float velocity, float target, float omega, float dt)
    {
        if (!float.IsFinite(target) || !float.IsFinite(dt) || dt <= 0) return;
        float offset = value - target, joint = velocity + omega * offset;
        float decay = MathF.Exp(-omega * dt);
        value = target + (offset + joint * dt) * decay;
        velocity = (velocity - joint * omega * dt) * decay;
    }
    internal static void Spring(ref Vector2 value, ref Vector2 velocity, Vector2 target, float omega, float dt)
    {
        Spring(ref value.X, ref velocity.X, target.X, omega, dt);
        Spring(ref value.Y, ref velocity.Y, target.Y, omega, dt);
    }
    internal static float Ease(float t)
    { t = Math.Clamp(t, 0, 1); return t * t * t * (t * (t * 6 - 15) + 10); }

    internal static float Time(float t, VehicleMotionTiming timing)
    {
        t = Math.Clamp(t, 0, 1);
        return timing switch
        {
            VehicleMotionTiming.Smooth => t * t * (3 - 2 * t),
            VehicleMotionTiming.EaseIn => t * t * t,
            VehicleMotionTiming.EaseOut => 1 - (1 - t) * (1 - t) * (1 - t),
            VehicleMotionTiming.Linear => t,
            _ => Ease(t)
        };
    }
}
