using System;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles;

internal static class VehicleDrawLayers
{
    private const float Band = .0002f, BehindOffset = .0004f, CabinFar = .0006f, CabinNear = .0009f, GlassOffset = .0012f;

    private const int BehindSlots = 16, CabinSlots = 4;

    internal static float Behind(float vehicle, float layer) => MathF.Min(1f, vehicle + BehindOffset + CharacterDrawDepth.Offset(layer, BehindSlots));

    internal static float Cabin(float vehicle, int band, float layer) => MathF.Max(0f, vehicle - CabinFar - band * (CabinNear - CabinFar) + CharacterDrawDepth.Offset(layer, CabinSlots));
    internal static float CabinSurface(float vehicle, int layer, int count) => MathF.Max(0f, vehicle - CabinFar - (CabinNear - CabinFar) * (layer == count ? layer : layer - .5f) + (layer == count ? 0f : Band * .5f));

    internal static float Glass(float vehicle) => MathF.Max(0f, vehicle - GlassOffset);
}
