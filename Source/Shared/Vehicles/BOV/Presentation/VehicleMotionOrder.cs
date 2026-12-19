using System;
using System.Buffers.Binary;

namespace Vostok.Vehicles;

// All ordering data below is generated on the server. Local arrival time
// schedules interpolation, expiry and retries, never ownership or freshness.
internal struct VehicleMotionOrder
{
    private uint handle, tick;
    private double sent;
    private float nativeStamp;
    private bool afterNative;

    internal readonly bool NeedsSharedClock => afterNative;

    internal void FenceNative(float serverStamp)
    {
        if (!afterNative || serverStamp > nativeStamp) nativeStamp = serverStamp;
        afterNative = true;
    }

    internal bool TryAdvance(uint nextHandle, uint nextTick, double nextSent, bool sharedClock, out bool cutHistory)
    {
        cutHistory = false;
        if ((ushort)nextHandle == 0 || (nextHandle >> 16) == 0 || !double.IsFinite(nextSent) || nextSent < 0) return false;
        if (handle != 0)
        {
            // Tick and send time span ALL fleet slots for a given round. Check them
            // before a relocation, changed handle or owner can empty the interpolation buffer.
            if (unchecked((int)(nextTick - tick)) <= 0 || nextSent <= sent) return false;
            if (handle != nextHandle && (ushort)handle == (ushort)nextHandle &&
                unchecked((short)((nextHandle >> 16) - (handle >> 16))) <= 0) return false;
        }
        // Native samples/markers have float precision. If both round to the same
        // bucket, provenance is ambiguous: wait for the next strictly newer stamp.
        // Old servers use game time for motion: different clocks cannot be compared.
        if (afterNative && (!sharedClock || (float)nextSent <= nativeStamp)) return false;
        cutHistory = afterNative || (handle != 0 && handle != nextHandle);
        handle = nextHandle; tick = nextTick; sent = nextSent;
        afterNative = false;
        return true;
    }
}

// Optional probe on v1: entity 0 is never a vehicle, and the known signature is
// only interpreted in that reserved entity slot. A legacy server simply rejects it. Real vehicle requests
// always echo all 64 ticket bits, including the high bit, on either server.
internal struct VehicleClockProof
{
    internal const uint Signature = 0x314B4C43; // CLK1, little-endian
    internal static bool IsProbe(ushort id, uint signature) => id == 0 && signature == Signature;
    internal static void WriteProbe(Span<byte> request, ulong id)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(request, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(request[2..], Signature);
        BinaryPrimitives.WriteUInt64LittleEndian(request[6..], id);
    }
    internal static void WriteReply(ReadOnlySpan<byte> request, Span<byte> reply, uint session, float stamp)
    {
        request.CopyTo(reply);
        BinaryPrimitives.WriteUInt32LittleEndian(reply[14..], session);
        BinaryPrimitives.WriteSingleLittleEndian(reply[18..], stamp);
    }

    internal static ulong Next(ref ulong counter)
    {
        counter = unchecked(counter + 1);
        if (counter == 0) counter = 1;
        return counter;
    }

    private object peer;
    private ulong round, ticket;
    private uint session;
    private double retryAt;
    private bool confirmed;
    internal readonly bool Current(object connection, ulong generation) =>
        peer != null && ReferenceEquals(peer, connection) && round == generation;
    internal readonly bool Confirmed(object connection, ulong generation) => confirmed && Current(connection, generation);
    internal readonly bool ShouldProbe(object connection, ulong generation, double now) =>
        !Current(connection, generation) || (!confirmed && now >= retryAt);
    internal void Start(object connection, ulong generation, ulong id, uint nonce, double now)
    {
        peer = connection; round = generation; ticket = id; session = nonce; confirmed = false; retryAt = now + 2.0;
    }
    internal bool Accept(object connection, ulong generation, ulong id, uint nonce)
    {
        if (id == 0 || nonce == 0 || ticket != id || session != nonce || !Current(connection, generation)) return false;
        return confirmed = true;
    }
}
