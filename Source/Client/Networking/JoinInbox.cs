using System;
using System.Buffers;
using System.Diagnostics;
using Barotrauma.Networking;

namespace Vostok.Core;

internal sealed class JoinInbox
{
    internal const int PacketLimit = 128;
    internal const int ByteLimit = 4 * VostokNetProtocol.MaxPayloadBytes;
    internal static readonly long Lifetime = 30 * Stopwatch.Frequency;

    internal readonly struct Packet : IDisposable
    {
        private readonly ChannelRouter.RouteSnapshot routes;
        private readonly VostokNetHeader kind;
        private readonly ushort channel;
        private readonly byte[] data;
        private readonly int firstBit, endBit;
        internal readonly long Stamp;
        internal readonly int Round;
        internal readonly bool RequiresRound;
        internal int Capacity => data.Length;

        internal Packet(ChannelRouter.RouteSnapshot routes, VostokNetHeader kind, ushort channel, byte[] data,
            int firstBit, int endBit, long stamp, int round, bool requiresRound)
        {
            this.routes = routes;
            this.kind = kind;
            this.channel = channel;
            this.data = data;
            this.firstBit = firstBit;
            this.endBit = endBit;
            Stamp = stamp;
            Round = round;
            RequiresRound = requiresRound;
        }

        internal bool Matches(ChannelRouter.RouteSnapshot current)
        {
            if (ReferenceEquals(routes, current)) return true;
            return kind switch
            {
                VostokNetHeader.ModWord => routes.TryGetWord(channel, out var a) && current.TryGetWord(channel, out var b) && a == b,
                VostokNetHeader.ModServerBytes => routes.TryGetPayload(channel, out var a) && current.TryGetPayload(channel, out var b) && a == b,
                VostokNetHeader.BitFrame => routes.TryGetFrame(channel, out var a) && current.TryGetFrame(channel, out var b) && a == b,
                _ => false
            };
        }

        internal void Open(BoundedReadMessage reader, NetworkConnection sender)
        {
            reader.Reset(data, endBit, sender);
            reader.BitPosition = firstBit;
        }

        public void Dispose()
        {
            data.AsSpan(0, (endBit + 7) >> 3).Clear();
            ArrayPool<byte>.Shared.Return(data);
        }
    }

    private readonly Packet[] slots = new Packet[PacketLimit];
    private int head, count, bytes;
    internal int Count => count;
    internal int Bytes => bytes;
    internal long Dropped { get; private set; }

    internal void Hold(IReadMessage message, int start, int payloadBytes, ChannelRouter.RouteSnapshot routes,
        VostokNetHeader kind, ushort channel, int round, bool requiresRound)
    {
        long end = message.BitPosition + 8L * payloadBytes;
        if (count == PacketLimit || start < 0 || end <= start || end > VostokNetProtocol.GetEffectiveBitLimit(message) ||
            message.Buffer is not { } backing)
        {
            Dropped++;
            return;
        }

        int offset = start >> 3;
        int bits = checked((int)(end - 8L * offset));
        int length = (bits + 7) >> 3;
        if (length > ByteLimit - bytes) { Dropped++; return; }
        byte[] copy = ArrayPool<byte>.Shared.Rent(length);
        if (copy.Length > ByteLimit - bytes)
        {
            ArrayPool<byte>.Shared.Return(copy);
            Dropped++;
            return;
        }

        backing.AsSpan(offset, length).CopyTo(copy);
        copy[0] &= (byte)(0xFF << (start & 7));
        if ((bits & 7) != 0) copy[length - 1] &= (byte)((1 << (bits & 7)) - 1);
        slots[(head + count) % PacketLimit] = new Packet(routes, kind, channel, copy, start & 7, bits,
            Stopwatch.GetTimestamp(), round, requiresRound);
        bytes += copy.Length;
        count++;
        message.BitPosition = (int)end;
    }

    internal Packet Take()
    {
        if (count == 0) throw new InvalidOperationException("Empty Vostok join inbox.");
        var packet = slots[head];
        slots[head] = default;
        head = (head + 1) % PacketLimit;
        count--;
        bytes -= packet.Capacity;
        return packet;
    }

    internal void Expire(long now, int round)
    {
        while (count != 0 && (now - slots[head].Stamp >= Lifetime || slots[head].Round != round))
        {
            Take().Dispose();
            Dropped++;
        }
    }

    internal void Clear()
    {
        Dropped += count;
        while (count != 0) Take().Dispose();
    }
}
