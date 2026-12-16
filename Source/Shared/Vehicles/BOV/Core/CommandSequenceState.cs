using System.Runtime.CompilerServices;

namespace Vostok.Vehicles.Core;

internal struct CommandSequenceState
{
    internal const byte LaneCapacity = 8;
    [InlineArray(LaneCapacity)]
    private struct Sequences { private uint value; }

    private object authority;
    private Sequences sequences;
    private byte received;
    internal bool Accept(object sender, uint sequence, byte lane)
    {
        if (lane >= LaneCapacity) return false;
        if (!ReferenceEquals(authority, sender)) { authority = sender; received = 0; }
        byte bit = (byte)(1 << lane);
        ref uint previous = ref sequences[lane];
        if ((received & bit) != 0 && unchecked((int)(sequence - previous)) <= 0) return false;
        previous = sequence; received |= bit; return true;
    }
}
