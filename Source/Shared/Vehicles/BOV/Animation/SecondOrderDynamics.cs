using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

/// <summary>
/// Pole-matched continuous Second-Order Dynamics parameters:
///   y + k1 * y' + k2 * y'' = x + k3 * x'
/// where:
///   f    = natural frequency (Hz)
///   zeta = damping ratio (0..1 underdamped overshoot, 1 critical, >1 overdamped)
///   r    = initial response (<0 anticipation, 0 smooth follow, 1 crisp tracking, >1 reactive overshoot)
/// </summary>
internal readonly struct SecondOrderParams
{
    internal readonly float K1, K2, K3;

    internal SecondOrderParams(float frequencyHz, float dampingRatio, float response)
    {
        float f = MathF.Max(0.05f, float.IsFinite(frequencyHz) ? frequencyHz : 4f);
        float z = MathF.Max(0.05f, float.IsFinite(dampingRatio) ? dampingRatio : 0.75f);
        float r = float.IsFinite(response) ? Math.Clamp(response, -2f, 3f) : 0f;
        float w = MathF.Tau * f;
        K1 = z / (MathF.PI * f);
        K2 = 1f / (w * w);
        K3 = r * z / w;
    }
}

internal struct SecondOrderScalar
{
    private const float MaxFrameDt = 0.15f;
    private const float MaxSubstep = 1f / 120f;
    private const int MaxSubsteps = 18;

    internal float Value;
    internal float Velocity;
    private float previousTarget;
    private bool initialized;

    internal readonly bool Initialized => initialized;

    internal void Reset(float value, float velocity = 0f)
    {
        Value = float.IsFinite(value) ? value : 0f;
        Velocity = float.IsFinite(velocity) ? velocity : 0f;
        previousTarget = Value;
        initialized = true;
    }

    internal void Shift(float delta)
    {
        if (!initialized || !float.IsFinite(delta)) return;
        Value += delta;
        previousTarget += delta;
    }

    internal float Step(float target, float dt, in SecondOrderParams p, float maxTargetSpeed = 30f)
    {
        if (!float.IsFinite(target)) return Value;
        if (!initialized)
        {
            Reset(target);
            return Value;
        }
        if (!float.IsFinite(dt) || dt <= 1e-6f) return Value;

        float totalDt = Math.Clamp(dt, 0f, MaxFrameDt);
        float rawVel = (target - previousTarget) / MathF.Max(totalDt, 1e-4f);
        float limit = MathF.Max(0.1f, maxTargetSpeed);
        float xd = Math.Clamp(rawVel, -limit, limit);

        int steps = Math.Clamp((int)MathF.Ceiling(totalDt / MaxSubstep), 1, MaxSubsteps);
        float h = totalDt / steps;
        float k2Stable = MathF.Max(p.K2, MathF.Max(h * h * 0.5f + h * p.K1 * 0.5f, h * p.K1));
        float invK2 = 1f / MathF.Max(k2Stable, 1e-6f);

        float startTarget = previousTarget;
        for (int i = 1; i <= steps; i++)
        {
            float frac = i / (float)steps;
            float xSub = startTarget + (target - startTarget) * frac;
            Value += h * Velocity;
            Velocity += h * (xSub + p.K3 * xd - Value - p.K1 * Velocity) * invK2;
        }

        previousTarget = target;
        if (!float.IsFinite(Value) || !float.IsFinite(Velocity))
            Reset(target);
        return Value;
    }
}

internal struct SecondOrderVector2
{
    private SecondOrderScalar x, y;

    internal readonly Vector2 Value => new(x.Value, y.Value);
    internal readonly Vector2 Velocity => new(x.Velocity, y.Velocity);
    internal readonly bool Initialized => x.Initialized && y.Initialized;

    internal void Reset(Vector2 value, Vector2 velocity = default)
    {
        x.Reset(value.X, velocity.X);
        y.Reset(value.Y, velocity.Y);
    }

    internal void Shift(Vector2 delta)
    {
        x.Shift(delta.X);
        y.Shift(delta.Y);
    }

    internal Vector2 Step(Vector2 target, float dt, in SecondOrderParams p, float maxTargetSpeed = 24f) =>
        new(x.Step(target.X, dt, in p, maxTargetSpeed), y.Step(target.Y, dt, in p, maxTargetSpeed));
}

internal struct SecondOrderAngle
{
    private const float MaxFrameDt = 0.15f;
    private const float MaxSubstep = 1f / 120f;
    private const int MaxSubsteps = 18;

    internal float Value;
    internal float Velocity;
    private float previousTarget;
    private bool initialized;

    internal readonly bool Initialized => initialized;

    internal void Reset(float angle, float angularVelocity = 0f)
    {
        Value = float.IsFinite(angle) ? MathHelper.WrapAngle(angle) : 0f;
        Velocity = float.IsFinite(angularVelocity) ? angularVelocity : 0f;
        previousTarget = Value;
        initialized = true;
    }

    internal void Shift(float deltaAngle)
    {
        if (!initialized || !float.IsFinite(deltaAngle)) return;
        Value = MathHelper.WrapAngle(Value + deltaAngle);
        previousTarget = MathHelper.WrapAngle(previousTarget + deltaAngle);
    }

    internal float Step(float target, float dt, in SecondOrderParams p, float maxTargetSpeed = 22f)
    {
        if (!float.IsFinite(target)) return Value;
        if (!initialized)
        {
            Reset(target);
            return Value;
        }
        if (!float.IsFinite(dt) || dt <= 1e-6f) return Value;

        float totalDt = Math.Clamp(dt, 0f, MaxFrameDt);
        float targetDelta = MathHelper.WrapAngle(target - previousTarget);
        float limit = MathF.Max(0.1f, maxTargetSpeed);
        float xd = Math.Clamp(targetDelta / MathF.Max(totalDt, 1e-4f), -limit, limit);

        // Unwrap relative to current Value so the spring always takes the shortest arc.
        float unwrappedStart = Value + MathHelper.WrapAngle(previousTarget - Value);
        float unwrappedEnd = unwrappedStart + targetDelta;
        float y = Value;
        float yd = Velocity;

        int steps = Math.Clamp((int)MathF.Ceiling(totalDt / MaxSubstep), 1, MaxSubsteps);
        float h = totalDt / steps;
        float k2Stable = MathF.Max(p.K2, MathF.Max(h * h * 0.5f + h * p.K1 * 0.5f, h * p.K1));
        float invK2 = 1f / MathF.Max(k2Stable, 1e-6f);

        for (int i = 1; i <= steps; i++)
        {
            float frac = i / (float)steps;
            float xSub = unwrappedStart + (unwrappedEnd - unwrappedStart) * frac;
            y += h * yd;
            yd += h * (xSub + p.K3 * xd - y - p.K1 * yd) * invK2;
        }

        previousTarget = MathHelper.WrapAngle(target);
        if (!float.IsFinite(y) || !float.IsFinite(yd))
        {
            Reset(target);
            return Value;
        }
        Value = MathHelper.WrapAngle(y);
        Velocity = Math.Clamp(yd, -40f, 40f);
        return Value;
    }
}
