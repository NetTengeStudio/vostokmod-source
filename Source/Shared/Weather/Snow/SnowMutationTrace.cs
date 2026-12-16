#if SNOW_RD
using System;
using System.Runtime.CompilerServices;

namespace Vostok.Weather.Snow;

public enum SnowMutationSource : byte
{
    Foot,
    Tyre,
    Body,
    Shovel,
    Deposit,
    Yield,
    Repose,
    Snowfall,
    WindRefill,
    Saltation,
    Adopt,
    PredDecay,
    Gate
}

public readonly struct SnowMutationEntry
{
    public readonly uint Tick;
    public readonly int Node;
    public readonly SnowMutationSource Source;
    public readonly float OldBack;
    public readonly float NewBack;
    public readonly float OldTread;
    public readonly float NewTread;
    public readonly double DeltaMass;

    public SnowMutationEntry(
        uint tick, int node, SnowMutationSource source,
        float oldBack, float newBack, float oldTread, float newTread, double deltaMass)
    {
        Tick = tick;
        Node = node;
        Source = source;
        OldBack = oldBack;
        NewBack = newBack;
        OldTread = oldTread;
        NewTread = newTread;
        DeltaMass = deltaMass;
    }
}

public static class SnowMutationTrace
{
    public const int Capacity = 16384;
    private static readonly SnowMutationEntry[] ring = new SnowMutationEntry[Capacity];
    private static int head;
    private static int count;
    public static bool Enabled;
    public static uint CurrentTick;

    public static int Count => count;

    public static void Clear()
    {
        head = 0;
        count = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Record(
        int node, SnowMutationSource source,
        float oldBack, float newBack, float oldTread, float newTread, double deltaMass)
    {
        if (!Enabled) return;
        ring[head] = new SnowMutationEntry(CurrentTick, node, source, oldBack, newBack, oldTread, newTread, deltaMass);
        head = (head + 1) & (Capacity - 1);
        if (count < Capacity) count++;
    }

    public static int CopyRecent(Span<SnowMutationEntry> destination)
    {
        int n = Math.Min(count, destination.Length);
        int start = (head - n) & (Capacity - 1);
        for (int i = 0; i < n; i++)
            destination[i] = ring[(start + i) & (Capacity - 1)];
        return n;
    }
}
#endif
