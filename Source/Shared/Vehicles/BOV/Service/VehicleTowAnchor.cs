using System;

namespace Vostok.Vehicles.Service;

internal static class VehicleTowAnchor
{
    internal const float Inset = 15f;
    internal static float Sag(float distance, float lengthMetres) =>
        MathF.Min(180, MathF.Sqrt(MathF.Max(0, lengthMetres * 100 - distance) * MathF.Max(distance, 1)) * .22f);

    internal static float EndX(float front, float rear, float referenceX) =>
        referenceX < (front + rear) * .5f ? front + Inset : rear - Inset;
}
