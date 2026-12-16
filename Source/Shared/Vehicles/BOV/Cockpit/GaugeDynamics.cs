using System;
using System.Runtime.CompilerServices;

namespace Vostok.Vehicles.Cockpit;

internal enum GaugeDrive : byte { Electric, SelfPowered }

internal readonly struct GaugeSpec
{
    internal readonly float Frequency, Damping, RateLimit, Minimum, Maximum, Rest, Vibration;
    internal readonly GaugeDrive Drive;

    internal GaugeSpec(float frequencyHz, float damping, float minimum, float maximum, float rest = float.NaN, float rateLimit = 0f,
        float vibration = 0f, GaugeDrive drive = GaugeDrive.Electric)
    {
        if (!(frequencyHz > 0f) || !(damping > 0f) || !(maximum > minimum)) throw new ArgumentOutOfRangeException(nameof(frequencyHz));
        Frequency = frequencyHz; Damping = damping; Minimum = minimum; Maximum = maximum;
        Rest = float.IsNaN(rest) ? minimum : Math.Clamp(rest, minimum, maximum);
        RateLimit = MathF.Max(0f, rateLimit); Vibration = MathF.Max(0f, vibration); Drive = drive;
    }

    internal float Omega => MathF.Tau * Frequency;
    internal float Overshoot => Damping >= 1f ? 0f : MathF.Exp(-MathF.PI * Damping / MathF.Sqrt(1f - Damping * Damping));
}

internal static class SecondOrder
{
    private const float CriticalBand = 1e-4f;

    internal static void Step(ref float value, ref float velocity, float target, float omega, float damping, float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(target)) return;
        float e0 = value - target, v0 = velocity;
        float sigma = damping * omega;
        if (damping < 1f - CriticalBand)
        {
            float wd = omega * MathF.Sqrt(1f - damping * damping);
            float decay = MathF.Exp(-sigma * dt);
            (float s, float c) = MathF.SinCos(wd * dt);
            float b = (v0 + sigma * e0) / wd;
            value = target + decay * (e0 * c + b * s);
            velocity = decay * (v0 * c - (sigma * v0 + omega * omega * e0) / wd * s);
        }
        else if (damping <= 1f + CriticalBand)
        {
            float decay = MathF.Exp(-omega * dt);
            float k = v0 + omega * e0;
            value = target + (e0 + k * dt) * decay;
            velocity = (v0 - omega * k * dt) * decay;
        }
        else
        {
            float root = omega * MathF.Sqrt(damping * damping - 1f);
            float r1 = -sigma + root, r2 = -sigma - root;
            float c1 = (v0 - r2 * e0) / (r1 - r2), c2 = e0 - c1;
            float a = MathF.Exp(r1 * dt), b = MathF.Exp(r2 * dt);
            value = target + c1 * a + c2 * b;
            velocity = c1 * r1 * a + c2 * r2 * b;
        }
        if (!float.IsFinite(value) || !float.IsFinite(velocity)) { value = target; velocity = 0f; }
    }
}

internal sealed class GaugeBank
{
    private readonly GaugeSpec[] specs;
    private readonly float[] value, velocity, drive, target;
    private ulong valid, seen;

    internal readonly int Count;

    internal GaugeBank(ReadOnlySpan<GaugeSpec> gauges)
    {
        if (gauges.Length is 0 or > 64) throw new ArgumentOutOfRangeException(nameof(gauges));
        Count = gauges.Length;
        specs = gauges.ToArray();
        value = new float[Count]; velocity = new float[Count]; drive = new float[Count]; target = new float[Count];
        for (int i = 0; i < Count; i++) value[i] = drive[i] = target[i] = specs[i].Rest;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Set(int gauge, float measured)
    {
        ulong bit = 1ul << gauge;
        if (float.IsFinite(measured))
        {
            ref readonly GaugeSpec spec = ref specs[gauge];
            target[gauge] = Math.Clamp(measured, spec.Minimum, spec.Maximum);
            valid |= bit;
            if ((seen & bit) == 0) { seen |= bit; value[gauge] = drive[gauge] = target[gauge]; velocity[gauge] = 0f; }
        }
        else valid &= ~bit;
    }

    internal void Step(float dt, bool powered)
    {
        if (!(dt > 0f) || !float.IsFinite(dt)) return;
        for (int i = 0; i < Count; i++)
        {
            ref readonly GaugeSpec spec = ref specs[i];
            bool driven = (valid >> i & 1) != 0 && (powered || spec.Drive == GaugeDrive.SelfPowered);
            float goal = driven ? target[i] : spec.Rest;
            float current = drive[i];
            if (spec.RateLimit > 0f)
            {
                float limit = spec.RateLimit * dt;
                current += Math.Clamp(goal - current, -limit, limit);
            }
            else current = goal;
            drive[i] = current;
            float x = value[i], v = velocity[i];
            SecondOrder.Step(ref x, ref v, current, spec.Omega, spec.Damping, dt);
            if (x <= spec.Minimum) { x = spec.Minimum; if (v < 0f) v = 0f; }
            else if (x >= spec.Maximum) { x = spec.Maximum; if (v > 0f) v = 0f; }
            value[i] = x; velocity[i] = v;
        }
    }

    internal void Snap()
    {
        for (int i = 0; i < Count; i++)
        {
            float goal = (valid >> i & 1) != 0 ? target[i] : specs[i].Rest;
            value[i] = drive[i] = goal; velocity[i] = 0f;
        }
    }

    internal void Forget() { valid = seen = 0; Snap(); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Value(int gauge) => value[gauge];

    internal float Shaken(int gauge, float vibration, float phase)
    {
        ref readonly GaugeSpec spec = ref specs[gauge];
        if (spec.Vibration <= 0f || !(vibration > 0f)) return value[gauge];
        return Math.Clamp(value[gauge] + spec.Vibration * vibration * (spec.Maximum - spec.Minimum) * MathF.Sin(phase + gauge * 1.7f), spec.Minimum, spec.Maximum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Velocity(int gauge) => velocity[gauge];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Valid(int gauge) => (valid >> gauge & 1) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Fraction(int gauge)
    {
        ref readonly GaugeSpec spec = ref specs[gauge];
        return (value[gauge] - spec.Minimum) / (spec.Maximum - spec.Minimum);
    }

    internal ref readonly GaugeSpec Spec(int gauge) => ref specs[gauge];
}
