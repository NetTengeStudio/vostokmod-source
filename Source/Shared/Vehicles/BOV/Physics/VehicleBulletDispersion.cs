using System;

namespace Vostok.Vehicles.Physics;

internal static class VehicleBulletDispersion
{
    internal const float BloomPerRound = .075f, BloomRecoveryPerSecond = 1.1f, MaximumBloom = 1f;

    internal static float Factor(float bloom, float heat, float hullSpeedMetresPerSecond)
    {
        float b = Math.Clamp(bloom, 0f, MaximumBloom);
        float h = Math.Clamp(heat, 0f, 1f);
        float v = Math.Clamp(hullSpeedMetresPerSecond, 0f, 12f);
        return 1f + 1.1f * b * b + 1.6f * h + .045f * v;
    }

    internal static float Grow(float bloom) => MathF.Min(MaximumBloom, bloom + BloomPerRound);

    internal static float Recover(float bloom, float seconds) => MathF.Max(0f, bloom - BloomRecoveryPerSecond * seconds);

    internal static float RicochetProbability(float cosineOfIncidence, float energyFraction)
    {
        float c = Math.Clamp(cosineOfIncidence, 0f, 1f);
        float limit = .5f - .12f * Math.Clamp(energyFraction, 0f, 1f);
        float t = Math.Clamp((limit - c) / MathF.Max(.05f, limit - .08f), 0f, 1f);
        return t * t * (3 - 2 * t);
    }
}
