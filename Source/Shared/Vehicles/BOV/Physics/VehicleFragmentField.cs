using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal interface IVehicleFragmentProbe
{
    int LimbCount { get; }
    bool TryGetPoint(int limb, out Vector2 position);
    float Transmission(Vector2 source, Vector2 target);
    void Hit(int limb, Vector2 direction, float strength);
}

internal static class VehicleFragmentField
{
    internal const int MaximumTrials = 14;

    internal static int Trace<TProbe>(Vector2 source, float distanceMetres, float pieces, float concentration,
        uint seed, uint targetId, ref TProbe probe) where TProbe : struct, IVehicleFragmentProbe
    {
        if (!float.IsFinite(source.X) || !float.IsFinite(source.Y) || !float.IsFinite(distanceMetres) || distanceMetres < 0f ||
            !float.IsFinite(pieces) || pieces <= 0f || !float.IsFinite(concentration) || concentration <= 0f || probe.LimbCount <= 0) return 0;
        float expected = VehicleBlastMath.ExpectedHits(pieces, distanceMetres, concentration);
        if (!(expected >= .04f)) return 0;
        expected = MathF.Min(expected, MaximumTrials);
        uint random = (seed ^ targetId * 2654435761u) | 1u;
        Next(ref random);
        int trials = (int)expected;
        if ((random & 0xffff) * (1f / 65536f) < expected - trials) trials++;
        int landed = 0, limbCount = probe.LimbCount;
        for (int i = 0; i < trials; i++)
        {
            Next(ref random);
            int limb = (int)(random % (uint)limbCount);
            if (!probe.TryGetPoint(limb, out Vector2 target) || !float.IsFinite(target.X) || !float.IsFinite(target.Y)) continue;
            float transmission = probe.Transmission(source, target);
            if (!float.IsFinite(transmission) || transmission < VehicleBlastMath.FragmentCover) continue;
            Vector2 separation = target - source;
            float distance = separation.Length() * .01f;
            if (!float.IsFinite(distance)) continue;
            float speed = MathF.Exp(-MathF.Max(VehicleBlastMath.MinimumDistance, distance) / (VehicleBlastMath.FragmentRange * 2f));
            float jitter = .7f + ((random >> 8) & 255) * (.6f / 255f);
            Vector2 direction = distance > 0f ? separation / (distance * 100f) : Vector2.UnitY;
            probe.Hit(limb, direction, (22f + 48f * speed * speed) * jitter);
            landed++;
        }
        return landed;
    }

    private static void Next(ref uint value)
    { value ^= value << 13; value ^= value >> 17; value ^= value << 5; }
}
