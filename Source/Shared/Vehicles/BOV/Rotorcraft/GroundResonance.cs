using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct GroundResonanceState
{
    internal float X, XRate, Y, YRate, Phase;
    internal Vector2 Lag0, LagRate0, Lag1, LagRate1;
    internal float PreviousPitchMoment, PreviousRollMoment;

    internal readonly float Amplitude => MathF.Sqrt(X * X + Y * Y);
    internal readonly float Lag => MathF.Sqrt(Lag0.LengthSquared() + Lag1.LengthSquared());
    internal readonly bool IsFinite => float.IsFinite(X + XRate + Y + YRate + Phase + Lag0.X + Lag0.Y + LagRate0.X + LagRate0.Y + Lag1.X + Lag1.Y + LagRate1.X + LagRate1.Y);
}

internal struct GroundResonanceInput
{
    internal float MassX, StiffnessX, DampingX, LimitX;
    internal float MassY, StiffnessY, DampingY, LimitY;
    internal float RotorSpeed, Blades, BladeInertia, BladeFirstMoment, LagFrequencyShare, LagDamping0, LagDamping1;
    internal Vector2 Excitation;
    internal int RotorCount;
}

internal static class GroundResonance
{
    internal const float MaximumSubstep = .0025f;

    internal static float Step(ref GroundResonanceState state, in GroundResonanceInput input, float dt, out Vector2 hubForce)
    {
        hubForce = Vector2.Zero;
        if (!(dt > 0f) || !(input.MassX > 0f) || !(input.MassY > 0f) || !(input.BladeInertia > 0f) || input.RotorSpeed == 0f)
        {
            state = new GroundResonanceState { PreviousPitchMoment = state.PreviousPitchMoment, PreviousRollMoment = state.PreviousRollMoment, Phase = state.Phase };
            return 0f;
        }
        int steps = Math.Max(1, (int)MathF.Ceiling(dt / MaximumSubstep));
        float h = dt / steps;
        int rotors = input.RotorCount == 0 ? 2 : input.RotorCount;
        if (rotors is < 1 or > 2) return 0;
        float s = input.BladeFirstMoment / input.BladeInertia, coupling = .5f * input.Blades * input.BladeFirstMoment;
        float massX = input.MassX - rotors * coupling * s, massY = input.MassY - rotors * coupling * s;
        if (!(massX > 0f) || !(massY > 0f)) return 0f;
        float omega = input.RotorSpeed, natural = input.LagFrequencyShare * MathF.Abs(omega);
        float stiffness = natural * natural, damping0 = 2f * input.LagDamping0 * natural, damping1 = 2f * input.LagDamping1 * natural;
        Vector2 kick = new(input.Excitation.X / massX * dt, input.Excitation.Y / massY * dt);
        Vector2 phase0 = new(MathF.Cos(state.Phase), MathF.Sin(state.Phase));
        state.LagRate0 -= s * Multiply(new Vector2(0f, 1f), Multiply(Conjugate(phase0), kick));
        if (rotors == 2) state.LagRate1 += s * Multiply(new Vector2(0f, 1f), Multiply(phase0, kick));
        else { state.Lag1 = Vector2.Zero; state.LagRate1 = Vector2.Zero; }
        float damage = 0f;
        Vector2 force = Vector2.Zero;
        for (int k = 0; k < steps; k++)
        {
            Vector2 rotation0 = new(MathF.Cos(state.Phase), MathF.Sin(state.Phase)), rotation1 = new(rotation0.X, -rotation0.Y);
            Vector2 restoring0 = -damping0 * state.LagRate0 - stiffness * state.Lag0, restoring1 = -damping1 * state.LagRate1 - stiffness * state.Lag1;
            Vector2 drive0 = Multiply(rotation0, restoring0 + Multiply(new Vector2(0f, 2f * omega), state.LagRate0) - omega * omega * state.Lag0);
            Vector2 drive1 = rotors == 2 ? Multiply(rotation1, restoring1 + Multiply(new Vector2(0f, -2f * omega), state.LagRate1) - omega * omega * state.Lag1) : Vector2.Zero;
            Vector2 rotor = coupling * Multiply(new Vector2(0f, 1f), drive0 - drive1);
            float ax = (rotor.X - input.DampingX * state.XRate - input.StiffnessX * state.X) / massX;
            float ay = (rotor.Y - input.DampingY * state.YRate - input.StiffnessY * state.Y) / massY;
            Vector2 hub = new(ax, ay);
            Vector2 lagAcceleration0 = restoring0 - s * Multiply(new Vector2(0f, 1f), Multiply(Conjugate(rotation0), hub));
            Vector2 lagAcceleration1 = rotors == 2 ? restoring1 + s * Multiply(new Vector2(0f, 1f), Multiply(Conjugate(rotation1), hub)) : Vector2.Zero;
            Vector2 total0 = Multiply(rotation0, lagAcceleration0 + Multiply(new Vector2(0f, 2f * omega), state.LagRate0) - omega * omega * state.Lag0);
            Vector2 total1 = rotors == 2 ? Multiply(rotation1, lagAcceleration1 + Multiply(new Vector2(0f, -2f * omega), state.LagRate1) - omega * omega * state.Lag1) : Vector2.Zero;
            force += coupling * Multiply(new Vector2(0f, 1f), total0 - total1);
            state.XRate += ax * h; state.YRate += ay * h;
            state.LagRate0 += lagAcceleration0 * h; state.LagRate1 += lagAcceleration1 * h;
            state.X += state.XRate * h; state.Y += state.YRate * h;
            state.Lag0 += state.LagRate0 * h; state.Lag1 += state.LagRate1 * h;
            state.Phase = MathHelper.WrapAngle(state.Phase + omega * h);
            damage += Bound(ref state.X, ref state.XRate, input.LimitX, input.StiffnessX);
            damage += Bound(ref state.Y, ref state.YRate, input.LimitY, input.StiffnessY);
        }
        if (!state.IsFinite) { state = default; return 0f; }
        hubForce = force / steps;
        return damage;
    }

    private static Vector2 Multiply(Vector2 a, Vector2 b) => new(a.X * b.X - a.Y * b.Y, a.X * b.Y + a.Y * b.X);
    private static Vector2 Conjugate(Vector2 a) => new(a.X, -a.Y);

    private static float Bound(ref float position, ref float rate, float limit, float stiffness)
    {
        if (!(limit > 0f) || MathF.Abs(position) <= limit) return 0f;
        float excess = MathF.Abs(position) - limit;
        position = MathF.CopySign(limit, position);
        if (rate * position > 0f) rate = 0f;
        return .5f * stiffness * (excess * excess + 2f * limit * excess);
    }

    internal static float GrowthRate(in GroundResonanceInput input, float seconds, float dt)
    {
        GroundResonanceState state = new() { YRate = 1e-3f, XRate = 1e-3f };
        GroundResonanceInput free = input;
        free.LimitX = free.LimitY = 0f;
        free.Excitation = Vector2.Zero;
        int steps = Math.Max(4, (int)(seconds / dt)), window = steps / 4;
        float early = 0f, late = 0f;
        for (int i = 0; i < steps; i++)
        {
            Step(ref state, in free, dt, out _);
            float amplitude = MathF.Max(MathF.Abs(state.X) * MathF.Sqrt(free.StiffnessX * free.MassX), MathF.Abs(state.Y) * MathF.Sqrt(free.StiffnessY * free.MassY)) +
                state.Lag * free.BladeInertia * MathF.Max(1f, MathF.Abs(free.RotorSpeed));
            if (i < window) early = MathF.Max(early, amplitude);
            else if (i >= steps - window) late = MathF.Max(late, amplitude);
        }
        return early > 0f && late > 0f ? MathF.Log(late / early) / ((steps - window) * dt) : float.NaN;
    }
}
