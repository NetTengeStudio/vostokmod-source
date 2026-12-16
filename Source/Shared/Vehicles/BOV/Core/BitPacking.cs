using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Vostok.Vehicles.Core;

internal ref struct BitWriter
{
    private readonly Span<byte> buffer;
    private ulong accumulator;
    private int pending, written;
    private bool overflow;

    internal BitWriter(Span<byte> buffer) { this.buffer = buffer; accumulator = 0; pending = 0; written = 0; overflow = false; }

    internal readonly int BitsWritten => written * 8 + pending;
    internal readonly bool Overflow => overflow;
    internal readonly int BytesRequired => written + (pending + 7 >> 3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Write(uint value, int bits)
    {
        if ((uint)bits > 32u) { overflow = true; return; }
        if (bits == 0) return;
        accumulator |= (ulong)(value & (uint)((1UL << bits) - 1)) << pending;
        pending += bits;
        while (pending >= 8)
        {
            if (written >= buffer.Length) { overflow = true; pending = 0; accumulator = 0; return; }
            buffer[written++] = (byte)accumulator;
            accumulator >>= 8;
            pending -= 8;
        }
    }

    internal void Write(bool value) => Write(value ? 1u : 0u, 1);

    internal void WriteSigned(int value, int bits) => Write(BitPacking.ZigZag(value), bits);

    internal void WriteQuantized(float value, float minimum, float maximum, int bits) => Write(BitPacking.Quantize(value, minimum, maximum, bits), bits);

    internal void WriteVarUInt(uint value)
    {
        do
        {
            uint group = value & 0x7f;
            value >>= 7;
            Write(group | (value != 0 ? 0x80u : 0u), 8);
        }
        while (value != 0);
    }

    internal int Flush()
    {
        if (pending > 0)
        {
            if (written >= buffer.Length) overflow = true;
            else buffer[written++] = (byte)accumulator;
            accumulator = 0; pending = 0;
        }
        return overflow ? -1 : written;
    }
}

internal ref struct BitReader
{
    private readonly ReadOnlySpan<byte> buffer;
    private ulong accumulator;
    private int available, consumed;
    private bool overrun;

    internal BitReader(ReadOnlySpan<byte> buffer) { this.buffer = buffer; accumulator = 0; available = 0; consumed = 0; overrun = false; }

    internal readonly bool Overrun => overrun;
    internal readonly int BitsRemaining => (buffer.Length - consumed) * 8 + available;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint Read(int bits)
    {
        if ((uint)bits > 32u) { overrun = true; return 0; }
        if (bits == 0) return 0;
        while (available < bits)
        {
            if (consumed >= buffer.Length) { overrun = true; return 0; }
            accumulator |= (ulong)buffer[consumed++] << available;
            available += 8;
        }
        uint value = (uint)(accumulator & ((1UL << bits) - 1));
        accumulator >>= bits;
        available -= bits;
        return value;
    }

    internal bool ReadBool() => Read(1) != 0;

    internal int ReadSigned(int bits) => BitPacking.UnZigZag(Read(bits));

    internal float ReadQuantized(float minimum, float maximum, int bits) => BitPacking.Dequantize(Read(bits), minimum, maximum, bits);

    internal uint ReadVarUInt()
    {
        uint value = 0;
        for (int shift = 0; shift < 35; shift += 7)
        {
            uint group = Read(8);
            if (overrun) return 0;
            if (shift == 28 && (group & 0x70) != 0) { overrun = true; return 0; }
            value |= (group & 0x7f) << shift;
            if ((group & 0x80) == 0) return value;
        }
        overrun = true;
        return 0;
    }

    internal readonly bool PaddingClear => available < 8 && (accumulator & ((1UL << available) - 1)) == 0 && consumed == buffer.Length;
}

internal static class BitPacking
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int UnZigZag(uint value) => (int)(value >> 1) ^ -(int)(value & 1);

    internal static uint Quantize(float value, float minimum, float maximum, int bits)
    {
        uint top = bits >= 32 ? uint.MaxValue : (1u << bits) - 1u;
        if (!float.IsFinite(value) || !(maximum > minimum)) return 0;
        float share = (value - minimum) / (maximum - minimum);
        if (share <= 0f) return 0;
        if (share >= 1f) return top;
        return (uint)MathF.Round(share * top);
    }

    internal static float Dequantize(uint code, float minimum, float maximum, int bits)
    {
        uint top = bits >= 32 ? uint.MaxValue : (1u << bits) - 1u;
        return minimum + (maximum - minimum) * (Math.Min(code, top) / (float)top);
    }

    internal static float Step(float minimum, float maximum, int bits) => (maximum - minimum) / ((1u << bits) - 1u);

    internal static int BitsFor(uint maximum) => maximum == 0 ? 0 : 32 - BitOperations.LeadingZeroCount(maximum);

    internal static uint Fnv1a(ReadOnlySpan<byte> bytes)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < bytes.Length; i++) hash = (hash ^ bytes[i]) * 16777619u;
        return hash;
    }

    internal static byte Check8(ReadOnlySpan<byte> bytes)
    {
        uint hash = Fnv1a(bytes);
        return (byte)(hash ^ hash >> 8 ^ hash >> 16 ^ hash >> 24);
    }

    internal static void WriteCheck(Span<byte> bytes) =>
        bytes[^1] = Check8(bytes[..^1]);

    internal static bool CheckMatches(ReadOnlySpan<byte> bytes) => bytes.Length > 0 && bytes[^1] == Check8(bytes[..^1]);

    internal static ushort Crc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0xffff;
        for (int i = 0; i < bytes.Length; i++)
        {
            crc ^= (ushort)(bytes[i] << 8);
            for (int b = 0; b < 8; b++) crc = (ushort)((crc & 0x8000) != 0 ? crc << 1 ^ 0x1021 : crc << 1);
        }
        return crc;
    }

    internal static void WriteCrc16(Span<byte> bytes) => BinaryPrimitives.WriteUInt16LittleEndian(bytes[^2..], Crc16(bytes[..^2]));

    internal static bool Crc16Matches(ReadOnlySpan<byte> bytes) => bytes.Length >= 2 && BinaryPrimitives.ReadUInt16LittleEndian(bytes[^2..]) == Crc16(bytes[..^2]);
}
