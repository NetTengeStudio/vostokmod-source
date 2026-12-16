using System;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static class VehicleShotSignature
{
    private const byte Base = 200, MaximumClass = 13;

    internal static byte Encode(in VehicleProjectileSpec shell)
    {
        float megajoules = .5f * shell.MassKg * shell.ReferenceMuzzleVelocityMetersPerSecond * shell.ReferenceMuzzleVelocityMetersPerSecond / 1e6f;
        int energyClass = Math.Clamp((int)MathF.Round(megajoules), 0, MaximumClass);
        return (byte)(Base + (energyClass << 2) + (byte)shell.Type);
    }

    internal static VehicleAmmunitionType Type(byte intensity)
    {
        VehicleAmmunitionType type = intensity < Base ? VehicleAmmunitionType.HighExplosive : (VehicleAmmunitionType)((intensity - Base) & 3);
        return type == VehicleAmmunitionType.Safe ? VehicleAmmunitionType.HighExplosive : type;
    }

    internal static float Scale(byte intensity) => intensity < Base ? 1 : MathF.Sqrt(MathF.Max(1, (intensity - Base) >> 2) / 7f);
}
