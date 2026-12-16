using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal enum CommandLink : byte { None, Wire, Radio, LaserBeam }

internal readonly struct CommandGuidanceSpec
{
    internal readonly CommandLink Link;
    internal readonly float Frequency, Damping, Autopilot, MaximumAcceleration, AngularNoise, LinearNoise, ControlRange, Gather, Reacquire, Overfly;

    internal CommandGuidanceSpec(CommandLink link, float frequency, float damping, float autopilot, float maximumAcceleration, float angularNoise,
        float linearNoise, float controlRange, float gather, float reacquire, float overfly)
    {
        Link = link; Frequency = MathF.Max(.05f, frequency); Damping = Math.Clamp(damping, .2f, 2f); Autopilot = MathF.Max(.005f, autopilot);
        MaximumAcceleration = MathF.Max(.5f, maximumAcceleration); AngularNoise = MathF.Max(0f, angularNoise); LinearNoise = MathF.Max(0f, linearNoise);
        ControlRange = MathF.Max(1f, controlRange); Gather = MathF.Max(0f, gather); Reacquire = MathF.Max(0f, reacquire); Overfly = MathF.Max(0f, overfly);
    }

    internal bool MeasuresAtLauncher => Link is CommandLink.Wire or CommandLink.Radio;
}

internal readonly struct GuidanceBeam
{
    internal readonly Vector2 Origin, Direction, Velocity;
    internal readonly float Rate;
    internal readonly bool Valid;

    internal GuidanceBeam(Vector2 origin, Vector2 direction, float rate, Vector2 velocity = default)
    {
        float length = direction.Length();
        Valid = length > 1e-5f && float.IsFinite(length) && float.IsFinite(origin.X) && float.IsFinite(origin.Y) && float.IsFinite(rate) &&
            float.IsFinite(velocity.X) && float.IsFinite(velocity.Y);
        Origin = origin; Direction = Valid ? direction / length : Vector2.UnitX; Rate = Valid ? rate : 0f; Velocity = Valid ? velocity : Vector2.Zero;
    }
}

internal enum GuidancePhase : byte { Gathering, Guided, Unlinked, Lost }

internal struct CommandGuidanceState
{
    internal GuidancePhase Phase;
    internal Vector2 Acceleration;
    internal float Offset, OffsetRate, Unlinked;
    internal uint Samples;
    internal bool Primed;
}

internal static class CommandGuidance
{
    internal static void Lose(ref CommandGuidanceState state)
    {
        state.Phase = GuidancePhase.Lost; state.Acceleration = Vector2.Zero; state.Primed = false;
    }

    internal static Vector2 Step(in CommandGuidanceSpec spec, ref CommandGuidanceState state, in GuidanceBeam beam, bool linked,
        Vector2 position, Vector2 velocity, float age, float gravity, float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt) || state.Phase == GuidancePhase.Lost) return Vector2.Zero;
        Vector2 command = Vector2.Zero;
        Vector2 offset = position - beam.Origin;
        float along = beam.Valid ? Vector2.Dot(offset, beam.Direction) : -1f;
        bool reach = beam.Valid && along >= 0f && offset.LengthSquared() <= spec.ControlRange * spec.ControlRange;
        if (!reach) linked = false;
        if (age < spec.Gather) state.Phase = GuidancePhase.Gathering;
        else if (linked) { state.Phase = GuidancePhase.Guided; state.Unlinked = 0f; }
        else
        {
            state.Unlinked += dt;
            state.Phase = state.Unlinked > spec.Reacquire ? GuidancePhase.Lost : GuidancePhase.Unlinked;
            state.Primed = false;
        }
        if (state.Phase == GuidancePhase.Guided)
        {
            Vector2 normal = new(-beam.Direction.Y, beam.Direction.X);
            if (normal.Y < 0f) normal = -normal;
            float range = MathF.Max(0f, along);
            float measured = Vector2.Dot(offset, normal) - spec.Overfly + Noise(in spec, range, state.Samples++);
            float rate;
            if (spec.MeasuresAtLauncher)
                rate = Vector2.Dot(velocity - beam.Velocity, normal) - beam.Rate * range * Vector2.Dot(new Vector2(-beam.Direction.Y, beam.Direction.X), normal);
            else
            {
                float raw = state.Primed ? (measured - state.Offset) / dt : 0f;
                float filter = 1f - MathF.Exp(-dt * spec.Frequency * 4f);
                rate = state.OffsetRate + (raw - state.OffsetRate) * filter;
            }
            state.Primed = true;
            state.Offset = measured; state.OffsetRate = rate;
            float w = spec.Frequency;
            float lateral = -(w * w * measured + 2f * spec.Damping * w * rate);
            if (spec.MeasuresAtLauncher)
            {
                float speed = Vector2.Dot(velocity - beam.Velocity, beam.Direction);
                lateral += 2f * speed * beam.Rate * Vector2.Dot(new Vector2(-beam.Direction.Y, beam.Direction.X), normal);
            }
            command = normal * lateral + new Vector2(0f, gravity);
            float magnitude = command.Length();
            if (magnitude > spec.MaximumAcceleration) command *= spec.MaximumAcceleration / magnitude;
        }
        float response = 1f - MathF.Exp(-dt / spec.Autopilot);
        state.Acceleration += (command - state.Acceleration) * response;
        return state.Acceleration;
    }

    private static float Noise(in CommandGuidanceSpec spec, float range, uint sample)
    {
        float sigma = spec.AngularNoise * range + spec.LinearNoise;
        if (!(sigma > 0f)) return 0f;
        uint x = sample * 0x9E3779B1u ^ 0x632BE5ABu;
        x ^= x >> 16; x *= 0x7FEB352Du; x ^= x >> 15; x *= 0x846CA68Bu; x ^= x >> 16;
        float a = (x & 0xffff) / 65535f, b = (x >> 16) / 65535f;
        return (a + b - 1f) * 2.449f * sigma;
    }
}
