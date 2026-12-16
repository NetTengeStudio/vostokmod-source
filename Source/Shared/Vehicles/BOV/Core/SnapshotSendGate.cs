using System;

namespace Vostok.Vehicles.Core;

internal sealed class SnapshotSendGate
{
    private readonly byte[] previous;
    private uint epoch, changedAt, sentAt;
    private bool known;
    internal uint SeenAt { get; set; }

    internal SnapshotSendGate(int bytes) => previous = new byte[bytes];

    internal bool ShouldSend(uint generation, uint tick, ReadOnlySpan<byte> state, uint repeatTicks, uint heartbeatTicks)
    {
        if (state.Length != previous.Length || generation == 0 || heartbeatTicks == 0) throw new ArgumentException("Invalid snapshot contract");
        bool changed = !known || epoch != generation || !state.SequenceEqual(previous);
        if (changed)
        {
            state.CopyTo(previous); epoch = generation; known = true; changedAt = tick;
        }
        bool send = changed || tick - changedAt < repeatTicks || tick - sentAt >= heartbeatTicks;
        if (send) sentAt = tick;
        return send;
    }
}
