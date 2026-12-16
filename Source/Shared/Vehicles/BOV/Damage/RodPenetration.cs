using System;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Damage;

internal static class RodPenetration
{
    internal const float TargetDensity = 7850f;
    internal const float TargetResistance = 4.5e9f;

    internal readonly record struct Material(float Density, float Strength);

    internal static Material Of(VehicleRodMaterial material) => material switch
    {
        VehicleRodMaterial.DepletedUranium => new(18600f, 1.8e9f),
        VehicleRodMaterial.Steel => new(7850f, 1.3e9f),
        _ => new(17600f, 1.5e9f)
    };

    internal static float ThresholdSpeed(VehicleRodMaterial material)
    {
        Material m = Of(material);
        return MathF.Sqrt(2f * MathF.Max(0f, TargetResistance - m.Strength) / m.Density);
    }

    internal static float Efficiency(VehicleRodMaterial material, float speed)
    {
        Material m = Of(material);
        if (!float.IsFinite(speed) || speed <= ThresholdSpeed(material)) return 0f;
        double a = .5 * m.Density, b = .5 * TargetDensity, r = TargetResistance - m.Strength, v = speed;
        double u = Math.Abs(a - b) < 1e-3 * a ? (a * v * v - r) / (2 * a * v)
            : (a * v - Math.Sqrt(a * b * v * v + (a - b) * r)) / (a - b);
        double eroded = v - u;
        return u <= 0 || eroded <= 0 ? 0f : (float)(u / eroded);
    }

    internal static float Scale(VehicleRodMaterial material, float nominalSpeed, float speed)
    {
        float nominal = Efficiency(material, nominalSpeed);
        return nominal <= 0f ? 0f : Efficiency(material, speed) / nominal;
    }
}
