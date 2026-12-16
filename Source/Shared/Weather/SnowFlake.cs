using System;
using System.Runtime.CompilerServices;
using Vostok.Core;

namespace Vostok.Weather;

public static class SnowFlake
{
    public const float PixelCoverage = 1.18f, HumanMetres = 1.8f, MaximumAspect = 0.34f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float MinimumPixels(byte layer) => layer == 0 ? 1.85f : layer == 1 ? 1.15f : layer == 2 ? 1.4f : 2.1f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Streak(float motion, float drawn) => Math.Clamp(motion, 0f, drawn * MaximumAspect);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Footprint(float size, float pixelMetres, byte layer, float alpha, out float drawn, out float drawnAlpha)
    {
        drawn = Math.Clamp(size, MinimumPixels(layer) * pixelMetres, (layer == 0 ? 3.2f : 2.45f) * pixelMetres);
        // Depth-aware coverage attenuation: distant Layer 1 flakes soften naturally at wide zoom instead of turning into static noise
        float ratio = Math.Clamp(size / MathF.Max(drawn, 1e-6f), layer == 1 ? .07f : .18f, 1f);
        float power = layer == 1 ? .80f : .48f;
        drawnAlpha = Math.Clamp(alpha * MathF.Pow(ratio, power), 0f, 1f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ThicknessMetres(float drawn) => drawn * PixelCoverage;
}
