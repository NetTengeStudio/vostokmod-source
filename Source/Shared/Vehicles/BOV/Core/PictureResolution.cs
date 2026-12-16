using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class PictureResolution
{
    private const float SamplesPerPixel = 1.65f;
    private const int MaximumDivisor = 64, Alignment = 16, MinimumExtent = 32;

    internal static int Select(float screenScale, int previous)
    {
        if (!float.IsFinite(screenScale) || screenScale <= 0f) return 1;
        float demand = MathF.Min(1f, screenScale * SamplesPerPixel);
        int divisor = 1;
        while (divisor < MaximumDivisor && demand <= .5f / divisor) divisor *= 2;
        if (previous > 0 && previous <= MaximumDivisor && (previous & (previous - 1)) == 0 &&
            divisor > previous && demand > .25f / previous) return previous;
        return divisor;
    }

    internal static int ShadowExtent(int width, int height, int quality, int previous)
    {
        if (quality <= 0) return 0;
        int maximum = quality == 1 ? 1024 : 2048;
        long demand = Math.Max(256L, 2L * Math.Max(width, height));
        int extent = 128;
        while (extent < maximum && extent < demand) extent *= 2;
        if (previous >= 128 && previous <= maximum && (previous & (previous - 1)) == 0 &&
            extent < previous && demand > previous / 4) return previous;
        return extent;
    }

    internal static void FootprintExtent(float widthMetres, float depthMetres, int quality, out int width, out int height)
    {
        float texel = quality <= 1 ? .10f : .04f;
        width = FootprintAxis(widthMetres, texel, 2048);
        height = FootprintAxis(depthMetres, texel, 1024);
    }

    private static int FootprintAxis(float metres, float texel, int maximum)
    {
        if (!float.IsFinite(metres) || metres <= 0f) return 32;
        int extent = 32;
        while (extent < maximum && extent * texel < metres) extent *= 2;
        return extent;
    }

    internal static int Extent(int native, int divisor) => Math.Min(native,
        Math.Max(MinimumExtent, ((native + divisor - 1) / divisor + Alignment - 1) / Alignment * Alignment));

    internal static Vector2 Origin(int width, int height, float centre, int targetWidth, int targetHeight) =>
        new(targetWidth * .5f, (height * .5f + centre * VehiclePicture.PixelsPerMetre) * targetHeight / height);

    internal static Vector2 Scale(int width, int height, int targetWidth, int targetHeight, float worldScale) =>
        new(worldScale * width / targetWidth, worldScale * height / targetHeight);
}
