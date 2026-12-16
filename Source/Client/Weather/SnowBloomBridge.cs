using System;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;

namespace Vostok.Weather;

/// <summary>
/// Native Vostok HDR/Bloom snow diffuse isolation hook.
/// </summary>
internal static class SnowBloomBridge
{
    private static bool failed;

    internal static void Attach(Harmony harmony) { }

    internal static void ReconsiderPrimaryBloom() { }

    internal static void Reset() => failed = false;

    internal static RenderTarget2D FilterBloomSource(RenderTarget2D source)
    {
        if (failed || !WeatherService.Active || !VisualSettings.SnowBloomFilter || source == null) return source;
        try { return WeatherClient.BloomSource(source); }
        catch (Exception error)
        {
            failed = true;
            ModLog.Error("Snow diffuse material cannot be separated from bloom: " + error);
            return source;
        }
    }
}
