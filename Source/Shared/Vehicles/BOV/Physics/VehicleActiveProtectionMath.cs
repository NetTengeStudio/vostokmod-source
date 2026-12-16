using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal enum ActiveProtectionSector : sbyte { Blind = -1, Front = 0, Rear = 1 }

internal enum ActiveProtectionVerdict : byte { Ignore, Track, Fire }

internal readonly struct ActiveProtectionSpec
{
    internal readonly float DetectionMetres, EngageMetres, MinimumSpeed, MaximumSpeed;
    internal readonly float TopBlindRadians, RearBlindRadians;
    internal readonly float ReactionSeconds, RearmSeconds, CounterFlightSeconds;
    internal readonly int FrontCharges, RearCharges;
    internal readonly float CertainKillSpeed, KillAtMaximum, SurvivorPenetration;

    internal ActiveProtectionSpec(float detection, float engage, float minimumSpeed, float maximumSpeed, float topBlind, float rearBlind,
        float reaction, float rearm, float counterFlight, int front, int rear, float certainKillSpeed, float killAtMaximum, float survivorPenetration)
    {
        DetectionMetres = detection; EngageMetres = engage; MinimumSpeed = minimumSpeed; MaximumSpeed = maximumSpeed;
        TopBlindRadians = topBlind; RearBlindRadians = rearBlind; ReactionSeconds = reaction; RearmSeconds = rearm;
        CounterFlightSeconds = counterFlight; FrontCharges = front; RearCharges = rear;
        CertainKillSpeed = certainKillSpeed; KillAtMaximum = killAtMaximum; SurvivorPenetration = survivorPenetration;
    }

    internal int Charges => FrontCharges + RearCharges;
    internal int ChargesIn(ActiveProtectionSector sector) => sector == ActiveProtectionSector.Rear ? RearCharges : FrontCharges;

    internal static readonly ActiveProtectionSpec Arena = new(50f, 7f, 70f, 700f, 1.05f, .55f, .07f, .2f, .015f, 16, 6, 300f, .6f, .35f);
}

internal static class VehicleActiveProtectionMath
{
    internal static ActiveProtectionSector Sector(in ActiveProtectionSpec spec, Vector2 from, Vector2 rearDirection)
    {
        if (MathF.Asin(Math.Clamp(from.Y, -1f, 1f)) > spec.TopBlindRadians) return ActiveProtectionSector.Blind;
        float rear = Vector2.Dot(from, rearDirection);
        if (rear > MathF.Cos(spec.RearBlindRadians)) return ActiveProtectionSector.Blind;
        return rear > 0f ? ActiveProtectionSector.Rear : ActiveProtectionSector.Front;
    }

    internal static ActiveProtectionVerdict Assess(in ActiveProtectionSpec spec, Vector2 offset, Vector2 velocity, float radius, Vector2 rearDirection,
        float trackedSeconds, out ActiveProtectionSector sector)
    {
        sector = ActiveProtectionSector.Blind;
        float speed = velocity.Length();
        if (!(speed >= spec.MinimumSpeed) || speed > spec.MaximumSpeed) return ActiveProtectionVerdict.Ignore;
        float distance = offset.Length();
        if (distance > spec.DetectionMetres || distance < .5f) return ActiveProtectionVerdict.Ignore;
        Vector2 heading = velocity / speed;
        float closing = -Vector2.Dot(offset, heading);
        if (closing <= 0f) return ActiveProtectionVerdict.Ignore;
        float miss = MathF.Abs(offset.X * heading.Y - offset.Y * heading.X);
        if (miss > radius) return ActiveProtectionVerdict.Ignore;
        sector = Sector(in spec, -heading, rearDirection);
        if (sector == ActiveProtectionSector.Blind) return ActiveProtectionVerdict.Ignore;
        if (trackedSeconds < spec.ReactionSeconds) return ActiveProtectionVerdict.Track;
        float meet = closing - speed * spec.CounterFlightSeconds - radius;
        return meet <= spec.EngageMetres ? ActiveProtectionVerdict.Fire : ActiveProtectionVerdict.Track;
    }

    internal static float KillProbability(in ActiveProtectionSpec spec, float speed)
    {
        if (speed <= spec.CertainKillSpeed) return 1f;
        float t = Math.Clamp((speed - spec.CertainKillSpeed) / MathF.Max(1f, spec.MaximumSpeed - spec.CertainKillSpeed), 0f, 1f);
        return 1f + (spec.KillAtMaximum - 1f) * t;
    }

    internal static Vector2 InterceptPoint(Vector2 offset, Vector2 velocity, in ActiveProtectionSpec spec) => offset + velocity * spec.CounterFlightSeconds;
}
