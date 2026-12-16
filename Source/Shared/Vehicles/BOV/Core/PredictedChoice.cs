namespace Vostok.Vehicles.Core;

internal struct PredictedChoice
{
    private byte authority, requested;
    private ushort owner, confirmedOwner;
    private uint requestedSequence, confirmedSequence, confirmedEpoch;
    private bool pending;

    internal readonly byte Authority => authority;
    internal readonly bool Pending => pending;
    internal readonly byte Value => pending ? requested : authority;
    internal readonly uint Sequence => pending ? requestedSequence : confirmedSequence;

    internal void Request(byte value, uint sequence, ushort requester)
    {
        requested = value;
        requestedSequence = sequence;
        owner = requester;
        pending = true;
    }

    internal bool Observe(byte value, uint sequence, ushort requester, uint epoch = 0)
    {
        int generation = unchecked((int)(epoch - confirmedEpoch));
        if (generation < 0 || generation == 0 && requester == confirmedOwner && unchecked((int)(sequence - confirmedSequence)) < 0) return false;
        authority = value;
        confirmedEpoch = epoch;
        confirmedOwner = requester;
        confirmedSequence = sequence;
        if (pending && (generation > 0 || owner == requester && unchecked((int)(sequence - requestedSequence)) >= 0)) pending = false;
        return true;
    }

    internal void Reset(byte value)
    {
        authority = requested = value;
        owner = confirmedOwner = 0;
        requestedSequence = confirmedSequence = confirmedEpoch = 0;
        pending = false;
    }

    internal void Cancel() => pending = false;
}
