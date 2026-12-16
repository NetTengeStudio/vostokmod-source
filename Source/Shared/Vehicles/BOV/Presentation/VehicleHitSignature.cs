using System;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static class VehicleHitSignature
{
    internal static byte Encode(byte intensity, VehicleAmmunitionType type) =>
        (byte)((intensity & 0xFC) | (int)(type switch
        {
            VehicleAmmunitionType.Heat => VehicleHitKind.ShapedCharge,
            VehicleAmmunitionType.HighExplosive => VehicleHitKind.Fragment,
            _ => VehicleHitKind.Kinetic
        }));

    internal static VehicleHitKind Kind(byte intensity) => (VehicleHitKind)(intensity & 3);

    internal static float Strength(byte intensity) => Math.Clamp((intensity & 0xFC) / 252f, .05f, 1f);
}

internal static class VehicleDestructionSignature
{
    internal static byte Encode(float massKg, float propellantFraction, bool ammunitionWent)
    {
        float size = Math.Clamp(MathF.Cbrt(Math.Max(1000f, massKg) / 46000f), .45f, 1.4f);
        int units = Math.Clamp((int)MathF.Round(size * 60f + Math.Clamp(propellantFraction, 0, 1) * 20f), 1, 127);
        return (byte)(units | (ammunitionWent ? 128 : 0));
    }

    internal static float Size(byte intensity) => Math.Clamp((intensity & 127) / 80f, .4f, 1.4f);
}
