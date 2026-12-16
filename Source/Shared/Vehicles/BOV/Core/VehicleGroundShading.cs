using System;

namespace Vostok.Vehicles.Core;

internal static class VehicleGroundShading
{
    private const float OcclusionShare = .55f, MinimumOcclusion = .05f;

    internal static float Height(float sweepLowerDisplay, float nominalScale) => sweepLowerDisplay * nominalScale / 100f;

    internal static float Occlusion(float hullHeightDisplay, float nominalScale) => MathF.Max(MinimumOcclusion, hullHeightDisplay * nominalScale / 100f * OcclusionShare);
}
