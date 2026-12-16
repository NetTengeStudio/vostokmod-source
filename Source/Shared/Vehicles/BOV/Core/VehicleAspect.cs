using System;

namespace Vostok.Vehicles.Core;

internal static class VehicleAspect
{
    internal const float SpreadDegrees = 12f;

    internal static float FlankChance(float lengthMetres, float widthMetres) => FlankChance(lengthMetres, widthMetres, 0f);

    internal static float Yaw(float heading) => MathF.Asin(Math.Clamp(MathF.Abs(MathF.Sin(heading)), 0f, 1f));

    internal static float FlankChance(float lengthMetres, float widthMetres, float meanYaw)
    {
        if (!(lengthMetres > 0f) || !(widthMetres > 0f) || !float.IsFinite(lengthMetres) || !float.IsFinite(widthMetres)) return 0f;
        double mean = float.IsFinite(meanYaw) ? Math.Clamp(meanYaw, 0f, MathF.PI / 2) : 0;
        double weightSum = 0, share = 0, sigma = SpreadDegrees * Math.PI / 180.0;
        for (double phi = .25 * Math.PI / 180.0; phi < Math.PI / 2; phi += .5 * Math.PI / 180.0)
        {
            double below = phi - mean, above = phi + mean, mirrored = Math.PI - phi - mean;
            double weight = Math.Exp(-.5 * below * below / (sigma * sigma)) + Math.Exp(-.5 * above * above / (sigma * sigma)) +
                Math.Exp(-.5 * mirrored * mirrored / (sigma * sigma));
            double side = lengthMetres * Math.Sin(phi), end = widthMetres * Math.Cos(phi);
            weightSum += weight; share += weight * side / (side + end);
        }
        return weightSum > 0 ? (float)(share / weightSum) : 0f;
    }
}
