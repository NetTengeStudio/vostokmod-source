using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal static class GearSurfaceContact
{
    internal static void Sample(ref GearSample sample, in DeformableSurface material, float groundWorldY, float worldScale)
    {
        if (!material.Present || !(worldScale > 0) || !(material.Top > groundWorldY)) return;
        sample.Material = material; sample.MaterialScale = worldScale;
        sample.Point += sample.Normal * ((material.Top - groundWorldY) / (MathF.Max(.2f, sample.Normal.Y) * worldScale));
    }

    internal static float StaticSinkage(in GearLeg leg, in GearSample sample)
    {
        float scale = sample.MaterialScale;
        return sample.Material.Present && scale > 0
            ? sample.Material.Sinkage(leg.Tyre.Radius * scale, leg.Tyre.Width * scale, leg.StaticLoad * scale, out _) / scale : 0;
    }
}
