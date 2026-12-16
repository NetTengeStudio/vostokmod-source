using System;

namespace Vostok.Vehicles.Core;

internal static class TraverseServo
{
    internal const float SubStep = 1f / 60f;

    internal static bool DriveEnabled(bool requiresPower, bool powered, float health) =>
        (!requiresPower || powered) && health > .25f && float.IsFinite(health);

    internal static float Wrap(float angle)
    {
        angle = MathF.IEEERemainder(angle, MathF.Tau);
        return angle >= MathF.PI ? angle - MathF.Tau : angle;
    }

    internal static void Step(ref float yaw, ref float rate, float target, float speed, float acceleration, float dt, bool enabled)
    {
        float error = Wrap(target - yaw);
        float desired = enabled ? MathF.Sign(error) * MathF.Min(speed, MathF.Sqrt(2 * acceleration * MathF.Abs(error))) : 0;
        rate += Math.Clamp(desired - rate, -acceleration * dt, acceleration * dt);
        float step = rate * dt;
        if (enabled && MathF.Abs(step) >= MathF.Abs(error)) { yaw = Wrap(target); rate = 0; }
        else yaw = Wrap(yaw + step);
    }

    internal static void Advance(ref float yaw, ref float rate, float target, float speed, float acceleration, float span, bool enabled)
    {
        if (!(span > 0)) return;
        int steps = Math.Min(64, (int)MathF.Ceiling(span / SubStep));
        float dt = span / steps;
        for (int i = 0; i < steps; i++) Step(ref yaw, ref rate, target, speed, acceleration, dt, enabled);
    }

    internal static void Reconcile(ref float yaw, ref float rate, ref float target, ref Correction correction,
        float sampleYaw, float sampleRate, float sampleTarget, float age, bool ownTarget, float speed, float acceleration, bool enabled)
    {
        Advance(ref sampleYaw, ref sampleRate, sampleTarget, speed, acceleration, age, enabled);
        if (!ownTarget) target = sampleTarget;
        bool snapped = correction.Observe(ref yaw, sampleYaw, ownTarget ? (MathF.Abs(rate) + MathF.Abs(sampleRate)) * age : 0);
        if (snapped) rate = sampleRate;
    }

    internal struct Correction
    {
        internal const float SnapError = .35f;
        internal const float TimeConstant = .2f;

        internal float Pending;

        internal bool Observe(ref float predicted, float authority, float deadBand = 0, bool angular = true)
        {
            float error = angular ? Wrap(authority - predicted) : authority - predicted;
            if (!float.IsFinite(error)) { Pending = 0; return false; }
            if (MathF.Abs(error) > SnapError) { predicted = authority; Pending = 0; return true; }
            float magnitude = MathF.Max(0, MathF.Abs(error) - deadBand);
            Pending = MathF.CopySign(magnitude, error);
            return false;
        }

        internal float Take(float dt)
        {
            if (Pending == 0 || !(dt > 0)) return 0;
            float share = Pending * (1 - MathF.Exp(-dt / TimeConstant));
            Pending -= share;
            if (MathF.Abs(Pending) < 1e-5f) { share += Pending; Pending = 0; }
            return share;
        }
    }
}
