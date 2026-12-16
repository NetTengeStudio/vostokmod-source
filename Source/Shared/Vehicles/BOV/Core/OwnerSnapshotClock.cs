namespace Vostok.Vehicles.Core;

internal struct OwnerSnapshotClock
{
    private uint epoch;
    private SnapshotClock clock;

    internal readonly uint Epoch => epoch;
    internal readonly bool Initialized => epoch != 0;

    internal bool Accept(uint incomingEpoch, uint sequence)
    {
        if (incomingEpoch == 0 || epoch != 0 && incomingEpoch != epoch || !clock.Accept(sequence)) return false;
        epoch = incomingEpoch;
        return true;
    }
}
