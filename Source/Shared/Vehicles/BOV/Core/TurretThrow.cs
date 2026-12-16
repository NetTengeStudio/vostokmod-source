using System;

namespace Vostok.Vehicles.Core;

internal static class TurretThrow
{
    internal const float TntPerRoundKg = 2.4f, MaximumTntKg = 70f;
    internal const float KineticShare = .01f, VentedTntKg = 5f, ClearanceMetres = 1f;
    private const float TntJoulesPerKg = 4.184e6f, Gravity = 9.82f;

    internal static float LiftOffSpeed => MathF.Sqrt(2f * Gravity * ClearanceMetres);

    internal static float ChargeKg(int rounds) => MathF.Min(MaximumTntKg, TntPerRoundKg * Math.Max(1, rounds));

    internal static float Speed(float chargeKg, float turretMassKg)
    {
        float confined = chargeKg - VentedTntKg;
        if (!(confined > 0f) || !(turretMassKg > 0f)) return 0f;
        return MathF.Sqrt(2f * KineticShare * confined * TntJoulesPerKg / turretMassKg);
    }

    internal static bool Detaches(float realSpeed) => realSpeed >= LiftOffSpeed;
}
