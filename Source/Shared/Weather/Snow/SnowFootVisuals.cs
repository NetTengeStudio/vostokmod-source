using System;
using Vostok.Core;

namespace Vostok.Weather.Snow;

internal readonly struct SnowFootVisualEvent
{
    internal readonly float X, Y, NormalX, NormalY, Slip, Strength, Crust, Compaction, Impulse;
    internal readonly byte Kind;

    internal SnowFootVisualEvent(Vec2 point, Vec2 normal, float slip, float strength,
        float crust, float compaction, float impulse, byte kind)
    {
        X = point.X;
        Y = point.Y;
        NormalX = normal.X;
        NormalY = normal.Y;
        Slip = slip;
        Strength = Math.Clamp(strength, 0, 1);
        Crust = crust;
        Compaction = compaction;
        Impulse = impulse;
        Kind = kind;
    }
}

internal static class SnowFootVisuals
{
#if CLIENT
    private const int Capacity = 256;
    private static readonly SnowFootVisualEvent[] events = new SnowFootVisualEvent[Capacity];
    private static uint read, write;

    internal static void Clear() => read = write = 0;

    internal static void Emit(in SnowFootVisualEvent impact)
    {
        if (write - read == Capacity) read++;
        events[write++ & (Capacity - 1)] = impact;
    }

    internal static bool TryDequeue(out SnowFootVisualEvent impact)
    {
        if (read == write)
        {
            impact = default;
            return false;
        }
        impact = events[read++ & (Capacity - 1)];
        return true;
    }
#endif
}
