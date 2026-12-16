using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal enum AttackProfile : byte { Direct, Top }

internal readonly struct HomingSpec
{
    internal readonly float TurnRate, Lead, TopHeight, TopDive;

    internal HomingSpec(float turnRate, float lead = 1f, float topHeight = 0f, float topDive = .8f)
    {
        TurnRate = MathF.Max(0f, turnRate); Lead = Math.Clamp(lead, 0f, 1f); TopHeight = MathF.Max(0f, topHeight); TopDive = Math.Clamp(topDive, .1f, 1.5f);
    }
}

internal struct HomingState
{
    internal AttackProfile Profile;
    internal bool Diving;
}

internal static class Homing
{
    internal static Vector2 AimPoint(in HomingSpec spec, ref HomingState state, Vector2 position, Vector2 velocity, Vector2 aim, Vector2 aimVelocity)
    {
        float speed = velocity.Length();
        float timeToGo = speed > 1e-3f ? Vector2.Distance(position, aim) / speed : 0f;
        Vector2 lead = aim + aimVelocity * (timeToGo * spec.Lead);
        if (state.Profile != AttackProfile.Top || state.Diving || spec.TopHeight <= 0f) return lead;
        Vector2 line = lead - position;
        if (MathF.Atan2(-line.Y, MathF.Abs(line.X)) >= spec.TopDive) { state.Diving = true; return lead; }
        return new Vector2(lead.X, MathF.Max(position.Y, lead.Y + spec.TopHeight));
    }

    internal static void Turn(ref Vector2 velocity, Vector2 position, Vector2 point, float turnRate, float dt)
    {
        float speed = velocity.Length();
        Vector2 line = point - position;
        if (!(speed > 1e-3f) || !(line.LengthSquared() > 1e-6f) || !(dt > 0f)) return;
        float heading = MathF.Atan2(velocity.Y, velocity.X);
        float error = MathHelper.WrapAngle(MathF.Atan2(line.Y, line.X) - heading);
        float limit = turnRate * dt;
        heading += Math.Clamp(error, -limit, limit);
        velocity = new Vector2(MathF.Cos(heading), MathF.Sin(heading)) * speed;
    }
}
