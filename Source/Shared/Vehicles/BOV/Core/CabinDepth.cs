using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class CabinDepth
{
    private const float MergeTolerance = .24f, QuantStep = .02f, InvQuantStep = 50f;
    private const int MaxPlanes = 3;

    internal static int Plan(ReadOnlySpan<Vector3> seats, in Matrix orientation, Span<float> planes, Span<byte> bands, bool traversingTruck = false)
    {
        if (seats.Length > VehicleSeats.Max || planes.Length < seats.Length || bands.Length < seats.Length) throw new ArgumentException("Cabin depth buffers do not cover the seats");
        if (seats.Length == 0) return 0;
        // A moving door must not inherit a neighbouring seat's depth up to
        // 24 cm before crossing it. Keep the existing budget for static crews.
        float mergeTolerance = traversingTruck ? .001f : MergeTolerance;
        Span<float> depths = stackalloc float[seats.Length];
        int count = 0;
        for (int seat = 0; seat < seats.Length; seat++)
        {
            float raw = Vector3.Transform(seats[seat], orientation).Z;
            if (!float.IsFinite(raw)) throw new ArgumentException("Invalid cabin seat transform");
            float depth = traversingTruck ? raw : MathF.Round(raw * InvQuantStep) * QuantStep;
            depths[seat] = depth;
            int at = 0;
            while (at < count && planes[at] < depth) at++;
            if (at < count && MathF.Abs(planes[at] - depth) <= mergeTolerance) continue;
            if (at > 0 && MathF.Abs(planes[at - 1] - depth) <= mergeTolerance) continue;
            for (int i = count; i > at; i--) planes[i] = planes[i - 1];
            planes[at] = depth; count++;
        }
        while (count > MaxPlanes)
        {
            int merge = 0;
            float bestGap = planes[1] - planes[0];
            for (int i = 1; i < count - 1; i++)
            {
                float gap = planes[i + 1] - planes[i];
                if (gap < bestGap) { bestGap = gap; merge = i; }
            }
            planes[merge] = MathF.Round((planes[merge] + planes[merge + 1]) * .5f * InvQuantStep) * QuantStep;
            for (int i = merge + 1; i < count - 1; i++) planes[i] = planes[i + 1];
            count--;
        }
        for (int seat = 0; seat < seats.Length; seat++)
        {
            float depth = depths[seat];
            int best = 0;
            float bestDist = MathF.Abs(planes[0] - depth);
            for (int i = 1; i < count; i++)
            {
                float dist = MathF.Abs(planes[i] - depth);
                if (dist < bestDist) { bestDist = dist; best = i; }
            }
            bands[seat] = (byte)best;
        }
        return count;
    }

    internal static Vector2 Slice(ReadOnlySpan<float> planes, int count, int layer)
    {
        if ((uint)count > (uint)planes.Length || (uint)layer > (uint)count) throw new ArgumentOutOfRangeException(nameof(layer));
        return new Vector2(layer == 0 ? -10000f : planes[layer - 1], layer == count ? 10000f : planes[layer]);
    }
}
