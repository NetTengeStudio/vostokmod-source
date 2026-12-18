using System;
using System.Runtime.CompilerServices;
using Vostok.Core;

namespace Vostok.Weather;

public static class SnowFlake
{
    public const float PixelCoverage = 1.24f, HumanMetres = 1.8f, MaximumAspect = 0.65f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float MinimumPixels(byte layer) => layer == 0 ? 2.25f : layer == 1 ? 1.45f : layer == 2 ? 1.65f : 3.2f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Streak(float motion, float drawn) => Math.Clamp(motion, 0f, drawn * MaximumAspect);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Footprint(float size, float pixelMetres, byte layer, float alpha, out float drawn, out float drawnAlpha)
    {
        float maxPx = layer == 0 ? 4.6f : layer == 1 ? 2.8f : layer == 2 ? 3.4f : 8.2f;
        drawn = Math.Clamp(size, MinimumPixels(layer) * pixelMetres, maxPx * pixelMetres);
        float ratio = Math.Clamp(size / MathF.Max(drawn, 1e-6f), layer == 1 ? .14f : .26f, 1f);
        float power = layer == 1 ? .60f : .36f;
        drawnAlpha = Math.Clamp(alpha * MathF.Pow(ratio, power), 0f, 1f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ThicknessMetres(float drawn) => drawn * PixelCoverage;
}
