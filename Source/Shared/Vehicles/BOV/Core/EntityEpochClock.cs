namespace Vostok.Vehicles.Core;

internal struct EntityEpochClock(ulong epoch)
{
    internal readonly ulong Epoch = epoch;
    private ulong clock;

    internal bool Accept(ulong incomingEpoch, ulong incomingClock)
    {
        if (Epoch == 0 || incomingEpoch != Epoch || incomingClock <= clock) return false;
        clock = incomingClock;
        return true;
    }
}
