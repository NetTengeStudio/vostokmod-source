using System;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleBurstSignature
{
    private const float SizeScale = 22f;
    internal const float ReferenceKilograms = 7.65f;

    internal static byte Encode(in VehicleProjectileSpec shell)
    {
        VehicleBurstProfile profile = shell.Type == VehicleAmmunitionType.Heat ? VehicleBurstProfile.Shaped :
            shell.ExplosiveMassKg < 1.2f ? VehicleBurstProfile.MultiPurpose : VehicleBurstProfile.Fragmentation;
        int size = Math.Clamp((int)MathF.Round(MathF.Sqrt(MathF.Max(0, shell.BlastMassKg)) * SizeScale), 1, 63);
        return (byte)((byte)profile << 6 | size);
    }

    internal static VehicleBurstProfile Profile(byte intensity) => (intensity >> 6) switch
    {
        1 => VehicleBurstProfile.Shaped, 2 => VehicleBurstProfile.MultiPurpose, _ => VehicleBurstProfile.Fragmentation
    };

    internal static float Kilograms(byte intensity)
    {
        float root = (intensity & 63) / SizeScale;
        return root * root;
    }

    internal static float Size(byte intensity) => Math.Clamp(MathF.Cbrt(MathF.Max(.05f, Kilograms(intensity)) / ReferenceKilograms), .35f, 1.2f);

    internal static float Strength(byte intensity) => Math.Clamp(.3f + .7f * MathF.Sqrt(Kilograms(intensity) / ReferenceKilograms), .3f, 1f);

    internal static byte PackDirection(Vector2 direction, VehicleBurstSurface surface)
    {
        int angle = 0;
        if (float.IsFinite(direction.X) && float.IsFinite(direction.Y) && direction.LengthSquared() > .0001f)
            angle = Math.Clamp((int)MathF.Round((MathF.Atan2(direction.Y, direction.X) + MathF.PI) * (31f / MathF.Tau)), 0, 31);
        return (byte)(((int)surface & 7) << 5 | angle);
    }

    internal static VehicleBurstSurface Surface(byte packed)
    {
        int surface = packed >> 5;
        return surface <= (int)VehicleBurstSurface.Water ? (VehicleBurstSurface)surface : VehicleBurstSurface.Air;
    }

    internal static Vector2 Direction(byte packed)
    {
        float angle = (packed & 31) * (MathF.Tau / 31f) - MathF.PI;
        return packed == 0 ? -Vector2.UnitY : new Vector2(MathF.Cos(angle), MathF.Sin(angle));
    }
}
