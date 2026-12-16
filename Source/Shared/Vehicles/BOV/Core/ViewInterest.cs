using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class ViewInterest
{
    internal const float MaximumViewRadius = 20000f;

    internal static float DistanceSquared(Vector2? character, bool hasView, Vector2 viewCentre, float viewRadius, Vector2 target)
    {
        float best = character is { } eye ? Vector2.DistanceSquared(eye, target) : 0f;
        if (!hasView) return best;
        float beyond = MathF.Max(0f, Vector2.Distance(viewCentre, target) - Math.Clamp(viewRadius, 0f, MaximumViewRadius));
        return MathF.Min(best, beyond * beyond);
    }
}
