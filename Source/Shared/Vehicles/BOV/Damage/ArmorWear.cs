using System;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Damage;

internal sealed class ArmorWear
{
    internal const float JoulesPerSquareMillimetre = 1875f;
    internal const float MaximumLoss = .8f;

    private readonly float[] wear = new float[VehicleModuleState.ModuleCount];

    internal float Wear(VehicleModuleId module) => (uint)module < (uint)wear.Length ? wear[(int)module] : 0f;

    internal float Factor(VehicleModuleId module) => 1f - MaximumLoss * Wear(module);

    internal void Add(VehicleModuleId module, float joules, float nominalMm)
    {
        if ((uint)module >= (uint)wear.Length || !float.IsFinite(joules) || joules <= 0 || !float.IsFinite(nominalMm) || nominalMm <= 0) return;
        float gain = joules / (JoulesPerSquareMillimetre * MathF.Max(nominalMm, 4f) * MathF.Max(nominalMm, 4f));
        wear[(int)module] = MathF.Min(1f, wear[(int)module] + gain);
    }

    internal void Restore(VehicleModuleId module, float fraction)
    {
        if ((uint)module >= (uint)wear.Length || !float.IsFinite(fraction) || fraction <= 0) return;
        wear[(int)module] = MathF.Max(0f, wear[(int)module] - fraction * 1.5f);
    }

    internal void RestoreAll(float fraction)
    {
        for (int i = 0; i < wear.Length; i++) Restore((VehicleModuleId)i, fraction);
    }

    internal void Clear() => Array.Clear(wear);
}
