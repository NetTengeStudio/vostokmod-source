using System;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

public struct SnowBloodDrop { public Vec2 Position, Previous, Velocity; public float Age; }
public enum SnowBloodContact : byte { Airborne, Hit, Ended }

public static class SnowBlood
{
    public const int Capacity = 256;
    public const float Lifetime = 5f, Radius = .0125f, StepSeconds = 1f / 60f;

    public static SnowBloodContact Advance(SnowField snow, ref SnowBloodDrop drop, float dt)
    {
        if (!float.IsFinite(dt) || dt < 0f) throw new ArgumentOutOfRangeException(nameof(dt));
        Vec2 from = drop.Position;
        drop.Previous = from;
        drop.Position += drop.Velocity * dt - new Vec2(0f, .5f * SnowPhysics.Gravity * dt * dt);
        drop.Velocity -= new Vec2(0f, SnowPhysics.Gravity * dt);
        drop.Age += dt;
        if (Intersect(snow, from, drop.Position, out Vec2 hit, out _)) { drop.Position = hit; return SnowBloodContact.Hit; }
        return drop.Age >= Lifetime || !snow.Grid.Geometry.SegmentClear(from, drop.Position) ? SnowBloodContact.Ended : SnowBloodContact.Airborne;
    }

    public static bool Intersect(SnowField snow, Vec2 from, Vec2 to, out Vec2 hit, out int slot)
    {
        hit = default; slot = -1;
        if (snow == null) return false;
        Vec2 delta = to - from;
        if (delta.Y >= 0f || !float.IsFinite(delta.X + delta.Y)) return false;
        int steps = Math.Clamp((int)MathF.Ceiling(delta.Length() * (1f / .03f)), 1, 128);
        float invSteps = 1f / steps, before = 0f;
        for (int k = 1; k <= steps; k++)
        {
            float after = k * invSteps;
            int inside = snow.FindCover(from + delta * after, 0f, includePrediction: false);
            if (inside < 0) { before = after; continue; }
            for (int it = 0; it < 10; it++)
            {
                float mid = (before + after) * .5f;
                if (snow.FindCover(from + delta * mid, 0f, includePrediction: false) >= 0) after = mid; else before = mid;
            }
            Vec2 at = from + delta * after;
            if (!snow.Grid.Geometry.SegmentClear(from, at)) return false;
            hit = at; slot = inside; return true;
        }
        return false;
    }

    public static void Deposit(SnowField snow, Vec2 hit, float quantity)
    {
        if (snow == null || !float.IsFinite(quantity) || quantity <= 0f) return;
        snow.AddStain(hit, 0.14f, Math.Clamp(quantity * 2.5f, 0.12f, 0.45f));
    }
}
