using System;

namespace Vostok.Vehicles.Core;

internal struct SnapshotValue<T>
{
    private uint epoch;
    private SnapshotClock clock;
    private double received;
    private T value;

    internal bool TryAccept(uint currentEpoch, uint incomingEpoch, uint tick, double time, in T incoming)
    {
        if (currentEpoch == 0 || incomingEpoch != currentEpoch || !double.IsFinite(time)) return false;
        if (epoch != incomingEpoch) { epoch = incomingEpoch; clock = default; }
        if (!clock.Accept(tick)) return false;
        received = time; value = incoming;
        return true;
    }

    internal readonly bool TryGet(uint currentEpoch, double time, double lifetime, out T snapshot)
    {
        snapshot = default;
        if (currentEpoch == 0 || epoch != currentEpoch || !double.IsFinite(time) || !(lifetime >= 0) ||
            time < received || time - received > lifetime) return false;
        snapshot = value; return true;
    }
}
