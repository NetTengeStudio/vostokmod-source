using System;

namespace Vostok.Vehicles.Core;

internal readonly struct RecoilSpec
{
    internal readonly float Omega, Zeta, KickVelocity;

    internal RecoilSpec(float omega, float zeta)
    {
        Omega = Math.Clamp(float.IsFinite(omega) ? omega : 12f, .5f, 200f);
        Zeta = Math.Clamp(float.IsFinite(zeta) ? zeta : 1f, .05f, 20f);
        KickVelocity = 1f / MathF.Max(1e-6f, PeakPerUnitVelocity(Omega, Zeta));
    }

    internal static RecoilSpec Cannon(float frequency) => new(frequency, 2.5f);
    internal static RecoilSpec Automatic => new(26f, 1f);
    internal static RecoilSpec Pintle => new(28f, .5f);

    private static float PeakPerUnitVelocity(float omega, float zeta)
    {
        if (zeta < .999f)
        {
            float damped = omega * MathF.Sqrt(1f - zeta * zeta);
            float time = MathF.Atan2(damped, zeta * omega) / damped;
            return MathF.Exp(-zeta * omega * time) * MathF.Sin(damped * time) / damped;
        }
        if (zeta <= 1.001f) return 1f / (omega * MathF.E);
        float root = omega * MathF.Sqrt(zeta * zeta - 1f);
        float fast = -zeta * omega - root, slow = -zeta * omega + root;
        float peak = MathF.Log(fast / slow) / (slow - fast);
        return (MathF.Exp(slow * peak) - MathF.Exp(fast * peak)) / (2f * root);
    }
}

internal struct RecoilChannel
{
    private double time;
    private float position, velocity;

    internal void Kick(double now, in RecoilSpec spec, float impulse)
    {
        Evaluate(now, in spec, out position, out velocity);
        time = now;
        velocity += spec.KickVelocity * Math.Clamp(float.IsFinite(impulse) ? impulse : 0f, 0f, 2f);
    }

    internal void Clear() => this = default;

    internal readonly float Displacement(double now, in RecoilSpec spec)
    {
        if (velocity == 0f && position == 0f) return 0f;
        Evaluate(now, in spec, out float x, out _);
        return Math.Clamp(x, -.35f, 1f);
    }

    private readonly void Evaluate(double now, in RecoilSpec spec, out float x, out float v)
    {
        float t = (float)(now - time);
        if (!(t > 0f) || velocity == 0f && position == 0f) { x = position; v = velocity; return; }
        float w = spec.Omega, z = spec.Zeta;
        if (t * z * w > 20f) { x = 0f; v = 0f; return; }
        float x0 = position, v0 = velocity;
        if (z < .999f)
        {
            float d = w * MathF.Sqrt(1f - z * z), decay = MathF.Exp(-z * w * t);
            float c = MathF.Cos(d * t), s = MathF.Sin(d * t);
            float b = (v0 + z * w * x0) / d;
            x = decay * (x0 * c + b * s);
            v = decay * ((-z * w) * (x0 * c + b * s) + (-x0 * d * s + b * d * c));
            return;
        }
        if (z <= 1.001f)
        {
            float decay = MathF.Exp(-w * t), b = v0 + w * x0;
            x = decay * (x0 + b * t);
            v = decay * (b - w * (x0 + b * t));
            return;
        }
        float root = w * MathF.Sqrt(z * z - 1f);
        float r1 = -z * w + root, r2 = -z * w - root;
        float c2 = (v0 - r1 * x0) / (r2 - r1), c1 = x0 - c2;
        float e1 = MathF.Exp(r1 * t), e2 = MathF.Exp(r2 * t);
        x = c1 * e1 + c2 * e2;
        v = c1 * r1 * e1 + c2 * r2 * e2;
    }
}
