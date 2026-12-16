using System;

namespace Vostok.Vehicles.Core;

internal static class CharacterDrawDepth
{
    internal const float Base = .1f, CharacterStep = .001f, Lead = 1e-4f, FineSpan = 3e-4f;
    internal const float Scale = .15f, Slot = 5e-5f;

    internal static float Offset(float layer, int slots)
    {
        if (!float.IsFinite(layer) || slots < 1) return 0;
        float coarse = MathF.Floor((layer - Base + Lead) / CharacterStep);
        int slot = Math.Clamp((int)coarse, 0, slots - 1);
        float fine = Math.Clamp(layer - (Base + coarse * CharacterStep) + Lead, 0f, FineSpan);
        return slot * Slot + fine * Scale;
    }
}
