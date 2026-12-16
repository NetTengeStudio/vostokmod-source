using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class RotorAirflow
{
    internal static float InfluenceRadius(float radius, float wake, float minimumSpeed)
    {
        if (wake <= minimumSpeed || !(radius > 0) || !(minimumSpeed > 0)) return 0;
        float ratio = wake / minimumSpeed;
        return RotorDownwash.OutwashPeakRadii * radius * (ratio + MathF.Sqrt(ratio * ratio - 1));
    }

    // Glauert radial wall-jet profile: boundary-layer peak near ground (z_peak ~ 0.14*h) with
    // smooth radial decay beyond the impingement ring (paired with DDA wall occlusion in RotorWashField).
    internal static Vector2 Sample(Vector2 offset, float radius, float height, float wake)
    {
        if (!(radius > 0) || !(height > 0) || !(wake > 0) || offset.Y < 0) return Vector2.Zero;
        float length = RotorDownwash.OutwashPeakRadii * radius;
        float x = offset.X / length, absX = MathF.Abs(x), denominator = 1f + x * x;
        float radial = 2f * wake * x / denominator;
        float gradient = 2f * wake * (1f - x * x) / (length * denominator * denominator);
        float z = offset.Y / height;
        // Wall-jet vertical profile peaks in the near-ground sheet and decays smoothly upward
        float wallJet = (1f + 0.35f * MathF.Exp(-MathF.Pow((z - 0.14f) / 0.22f, 2f))) * MathF.Exp(-z);
        float farAtten = absX > 1f ? MathF.Pow(absX, -0.10f) : 1f;
        return new Vector2(radial * (1f - MathF.Min(0.85f, z * 0.85f)) * wallJet * farAtten, -offset.Y * gradient * MathF.Exp(-z));
    }
}
