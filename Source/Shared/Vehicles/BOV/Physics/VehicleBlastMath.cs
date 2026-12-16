using System;

namespace Vostok.Vehicles.Physics;

internal static class VehicleBlastMath
{
    internal const float TntEquivalence = 1.1f, InjuryPressureKilopascals = 35f;
    private static readonly float InjuryScaledDistance = ScaledDistance(InjuryPressureKilopascals);

    private static float ScaledDistance(float kilopascals)
    {
        float low = .05f, high = 64f;
        for (int i = 0; i < 24; i++)
        {
            float middle = (low + high) * .5f;
            if (Overpressure(middle) > kilopascals) low = middle;
            else high = middle;
        }
        return (low + high) * .5f;
    }

    internal static float MinimumDamageRadiusDisplay(float blastMassKg) => blastMassKg > 0f && float.IsFinite(blastMassKg)
        ? 100f * InjuryScaledDistance * MathF.Cbrt(blastMassKg * TntEquivalence) : 0f;

    internal const float PersonArea = .55f, FragmentRange = 9f, MinimumDistance = .8f;

    internal const float SolidWall = .04f, ClosedDoor = .05f, BreachedWall = .35f, VehicleHull = .12f, Rock = .02f, OtherSolid = .15f;

    internal const float FragmentCover = .5f;

    internal static float Concussion(float kilopascals) => Math.Clamp((kilopascals - 8f) * (10f / 62f), 0f, 10f);

    internal static float Stun(float kilopascals) => Math.Clamp((kilopascals - 12f) / 11f, 0f, 4.5f);

    internal static float Overpressure(float scaledDistance)
    {
        float z = MathF.Max(.05f, scaledDistance);
        float ratio = 808f * (1f + (z / 4.5f) * (z / 4.5f)) /
            (MathF.Sqrt(1f + (z / .048f) * (z / .048f)) * MathF.Sqrt(1f + (z / .32f) * (z / .32f)) * MathF.Sqrt(1f + (z / 1.35f) * (z / 1.35f)));
        return ratio * 101.3f;
    }

    internal static float ExpectedHits(float pieces, float distanceMetres, float concentration)
    {
        float d = MathF.Max(MinimumDistance, distanceMetres);
        return pieces * PersonArea * concentration / (4f * MathF.PI * d * d) * MathF.Exp(-d / FragmentRange);
    }
}
