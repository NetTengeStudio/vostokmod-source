using System;

namespace Vostok.Vehicles.Core;

internal static class AcousticReach
{
    internal const float MetresPerCubeRootKilogram = 2600f;
    internal const float NearShare = .06f, FarShare = .16f;
    internal const float ExplosionKilograms = 12f, DestructionKilograms = 30f, MuzzleBlastKilograms = 10f;
    internal const double MaximumDelaySeconds = 9;
    private const float MaximumReachDisplay = 120000f;

    internal static float Reach(float kilograms) =>
        MathF.Min(MaximumReachDisplay, MetresPerCubeRootKilogram * MathF.Cbrt(MathF.Max(.05f, kilograms)) * 100f * VehicleWorldScale.Range);

    internal const float BallisticEfficiency = .3f, PropellantJoulesPerKilogram = 4e6f;

    internal static float PropellantKilograms(float projectileKilograms, float muzzleSpeed) =>
        .5f * MathF.Max(0f, projectileKilograms) * muzzleSpeed * muzzleSpeed / (BallisticEfficiency * PropellantJoulesPerKilogram);

    internal static float NearEnd(float reach) => reach * NearShare;
    internal static float FarStart(float reach) => reach * FarShare;
}
