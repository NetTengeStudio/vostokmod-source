using System;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;

namespace Vostok.Weather;

/// <summary>
/// Optional exclusion from the post-LOS bloom prefilter, never a scene or lightmap replacement.
/// </summary>
internal static class SnowBloomBridge
{
    private static bool failed;

    internal static void Reset() => failed = false;

    internal static RenderTarget2D FilterBloomSource(RenderTarget2D source)
    {
        if (failed || !WeatherService.Active || !VisualSettings.SnowBloomFilter ||
            source is not { IsDisposed: false, IsContentLost: false, Format: SurfaceFormat.Color } ||
            source.GraphicsDevice.RenderTargetCount != 0) return source;
        try { return WeatherClient.BloomSource(source); }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            failed = true;
            ModLog.Warning("Snow bloom exclusion unavailable; using the completed scene as the prefilter source: " + error.Message);
            return source;
        }
    }
}
