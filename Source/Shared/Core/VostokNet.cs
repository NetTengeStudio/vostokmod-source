using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using HarmonyLib;
using Vostok.Net;

namespace Vostok.Core;

internal enum VostokNetHeader : byte
{
    ModWord = 0,
    ModClientBytes = 1,
    ModServerBytes = 2,
    BitFrame = 3
}

internal static class VostokNetProtocol
{
    internal const int MinHeader = (int)VostokNetHeader.ModWord;
    internal const int MaxHeader = (int)VostokNetHeader.BitFrame;
    internal const int EnvelopeHeaderBits = 18;
    internal const int MaxPayloadBytes = 524_288;
    internal const uint MaxPayloadBits = MaxPayloadBytes * 8u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ValidWordBits(int bits) => bits is VostokNet.ByteWord or VostokNet.ShortWord or VostokNet.LongWord;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint WordMask(int bits) => bits == VostokNet.ByteWord ? 0xFFu : bits == VostokNet.ShortWord ? 0xFFFFu : 0xFFFFFFFFu;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ushort HashChannel(string id)
    {
        if (string.IsNullOrEmpty(id)) return 0;
        uint h = 2166136261u;
        for (int i = 0; i < id.Length; i++) h = (h ^ id[i]) * 16777619u;
        ushort folded = (ushort)((h ^ (h >> 16)) & 0xFFFFu);
        return folded == 0 ? (ushort)1 : folded;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long GetEffectiveBitLimit(IReadMessage msg)
    {
        long msgBits = msg.LengthBits;
        if (msgBits <= 0) return 0;
        byte[] backing = msg.Buffer;
        return backing == null ? msgBits : Math.Min(msgBits, (long)backing.Length * 8L);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasBits(IReadMessage msg, long requiredBits)
    {
        int pos = msg.BitPosition;
        return requiredBits >= 0 && pos >= 0 && requiredBits <= GetEffectiveBitLimit(msg) - pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryMatchPluginHash(IReadMessage inc, uint expectedHash)
    {
        int bitPos = inc.BitPosition;
        if (bitPos < 0 || (long)bitPos + 32L > GetEffectiveBitLimit(inc)) return false;
        if (inc.Buffer is { } backing)
        {
            if (ReadUInt32Unchecked(backing, bitPos) != expectedHash) return false;
            inc.BitPosition = bitPos + 32;
            return true;
        }
        if (inc.ReadUInt32() == expectedHash) return true;
        inc.BitPosition = bitPos;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadEnvelopeHeader(IReadMessage inc, out int opcode, out ushort channel)
    {
        int bitPos = inc.BitPosition;
        if (bitPos < 0 || (long)bitPos + EnvelopeHeaderBits > GetEffectiveBitLimit(inc)) { opcode = 0; channel = 0; return false; }
        if (inc.Buffer is { } backing)
        {
            int off = bitPos >> 3, shift = bitPos & 7;
            uint raw = (uint)backing[off] | ((uint)backing[off + 1] << 8) | ((uint)backing[off + 2] << 16);
            if (shift > 6) raw |= (uint)backing[off + 3] << 24;
            raw >>= shift;
            opcode = (int)(raw & 3u);
            channel = (ushort)((raw >> 2) & 0xFFFFu);
            inc.BitPosition = bitPos + EnvelopeHeaderBits;
            return true;
        }
        opcode = inc.ReadRangedInteger(MinHeader, MaxHeader);
        channel = inc.ReadUInt16();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadUInt32(IReadMessage inc, out uint value)
    {
        int bitPos = inc.BitPosition;
        if (bitPos < 0 || (long)bitPos + 32L > GetEffectiveBitLimit(inc)) { value = 0; return false; }
        if (inc.Buffer is { } backing) { value = ReadUInt32Unchecked(backing, bitPos); inc.BitPosition = bitPos + 32; return true; }
        value = inc.ReadUInt32();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadUInt32Pair(IReadMessage inc, out uint first, out uint second)
    {
        int bitPos = inc.BitPosition;
        if (bitPos < 0 || (long)bitPos + 64L > GetEffectiveBitLimit(inc)) { first = 0; second = 0; return false; }
        if (inc.Buffer is { } backing)
        {
            first = ReadUInt32Unchecked(backing, bitPos);
            second = ReadUInt32Unchecked(backing, bitPos + 32);
            inc.BitPosition = bitPos + 64;
            return true;
        }
        first = inc.ReadUInt32();
        second = inc.ReadUInt32();
        return true;
    }

    internal static bool TryReadVariableUInt32(IReadMessage inc, out uint value)
    {
        value = 0;
        int bitPos = inc.BitPosition;
        long maxBits = GetEffectiveBitLimit(inc);
        if (bitPos < 0 || (long)bitPos + 8L > maxBits) return false;

        if (inc.Buffer is { } backing)
        {
            int maxBytes = (int)Math.Min(5L, (maxBits - bitPos) >> 3);
            int off = bitPos >> 3, shift = bitPos & 7, inv = 8 - shift;
            for (int i = 0, s = 0; i < maxBytes; i++, s += 7)
            {
                byte b = shift == 0
                    ? backing[off + i]
                    : (byte)((backing[off + i] >> shift) | (backing[off + i + 1] << inv));
                if (s == 28)
                {
                    if ((b & 0xF0) != 0) return false;
                    value |= (uint)b << 28;
                    inc.BitPosition = bitPos + ((i + 1) << 3);
                    return true;
                }
                value |= (uint)(b & 0x7F) << s;
                if ((b & 0x80) == 0) { inc.BitPosition = bitPos + ((i + 1) << 3); return true; }
            }
            return false;
        }

        for (int s = 0; ; s += 7)
        {
            if ((long)bitPos + 8L > maxBits) return false;
            byte b = inc.ReadByte();
            bitPos += 8;
            if (s == 28) { if ((b & 0xF0) != 0) return false; value |= (uint)b << 28; return true; }
            value |= (uint)(b & 0x7F) << s;
            if ((b & 0x80) == 0) return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadAlignedSpan(IReadMessage inc, int byteLength, out ReadOnlySpan<byte> span)
    {
        int bitPos = inc.BitPosition;
        if (byteLength >= 0 && bitPos >= 0 && (bitPos & 7) == 0 && inc.Buffer is { } backing)
        {
            long endBits = (long)bitPos + (long)byteLength * 8L;
            int offset = bitPos >> 3;
            if (endBits <= GetEffectiveBitLimit(inc) && (long)offset + byteLength <= backing.Length)
            {
                inc.BitPosition = (int)endBits;
                span = new ReadOnlySpan<byte>(backing, offset, byteLength);
                return true;
            }
        }
        span = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CopyBitsToBuffer(IReadMessage inc, int byteLength, byte[] dst)
    {
        if (byteLength <= 0) return;
        if (dst == null || dst.Length < byteLength) throw new ArgumentException("destination buffer too small", nameof(dst));
        if (inc.Buffer is not { } backing) { Buffer.BlockCopy(inc.ReadBytes(byteLength), 0, dst, 0, byteLength); return; }
        int bitPos = inc.BitPosition;
        if ((bitPos & 7) == 0) Buffer.BlockCopy(backing, bitPos >> 3, dst, 0, byteLength);
        else CopyUnalignedBytes(backing, bitPos, dst.AsSpan(0, byteLength));
        inc.BitPosition = bitPos + (byteLength << 3);
    }

    internal static byte[] ReadExactBytes(IReadMessage inc, int byteLength)
    {
        if (byteLength <= 0) return Array.Empty<byte>();
        if (inc.Buffer is not { } backing) return inc.ReadBytes(byteLength);
        int bitPos = inc.BitPosition;
        byte[] copy = GC.AllocateUninitializedArray<byte>(byteLength);
        if ((bitPos & 7) == 0) Buffer.BlockCopy(backing, bitPos >> 3, copy, 0, byteLength);
        else CopyUnalignedBytes(backing, bitPos, copy);
        inc.BitPosition = bitPos + (byteLength << 3);
        return copy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ReadUInt32Unchecked(byte[] backing, int bitPos)
    {
        int off = bitPos >> 3, shift = bitPos & 7;
        uint lo = BinaryPrimitives.ReadUInt32LittleEndian(backing.AsSpan(off, 4));
        return shift == 0 ? lo : (lo >> shift) | ((uint)backing[off + 4] << (32 - shift));
    }

    internal static void CopyUnalignedBytes(ReadOnlySpan<byte> src, int bitPos, Span<byte> dst)
    {
        int count = dst.Length;
        if (count <= 0) return;
        int off = bitPos >> 3, shift = bitPos & 7;
        if (shift == 0) { src.Slice(off, count).CopyTo(dst); return; }

        int i = 0;
        if (BitConverter.IsLittleEndian && count >= 8)
        {
            int inv64 = 64 - shift, limit = count - 8;
            ref byte srcBase = ref Unsafe.Add(ref MemoryMarshal.GetReference(src), off);
            ref byte dstBase = ref MemoryMarshal.GetReference(dst);
            for (; i <= limit; i += 8)
            {
                ulong lo = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcBase, i));
                ulong hi = Unsafe.Add(ref srcBase, i + 8);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBase, i), (lo >> shift) | (hi << inv64));
            }
        }
        if (i < count)
        {
            int inv8 = 8 - shift, s = off + i;
            byte prev = src[s];
            for (; i < count; i++)
            {
                byte next = src[++s];
                dst[i] = (byte)((prev >> shift) | (next << inv8));
                prev = next;
            }
        }
    }
}

    internal sealed class ChannelRouter
    {
        private sealed class ScopeState
        {
            internal readonly object Owner;
            internal bool DirtyWords, DirtyPayloads, DirtyFrames;
            internal ScopeState(object owner) { Owner = owner; }
        }
#if CLIENT
        internal readonly record struct WordEntry(string Id, uint Mask, int Bytes, Action<uint> Handler);
        internal readonly record struct PayloadEntry(string Id, int MaxBytes, VostokNet.SpanReceived SpanHandler, Action<byte[]> BytesHandler) { internal bool IsSpan => SpanHandler != null; }
        internal readonly record struct FrameEntry(string Id, Action<IReadMessage> Handler);
#else
        internal readonly record struct WordEntry(string Id, uint Mask, int Bytes, Action<Client, uint> Handler);
        internal readonly record struct PayloadEntry(string Id, int MaxBytes, VostokNet.SpanReceived SpanHandler, VostokNet.BytesReceived BytesHandler) { internal bool IsSpan => SpanHandler != null; }
        internal readonly record struct FrameEntry(string Id, Action<IReadMessage, Client> Handler);
#endif

    internal struct Slot<TValue> { internal ushort Key; internal TValue Value; }

    internal sealed class RouteSnapshot
    {
        internal static readonly RouteSnapshot Empty = new(null, null, null, 0);
        internal readonly Slot<WordEntry>[] Words;
        internal readonly Slot<PayloadEntry>[] Payloads;
        internal readonly Slot<FrameEntry>[] Frames;
        internal readonly int ChannelCount;

        internal RouteSnapshot(Slot<WordEntry>[] words, Slot<PayloadEntry>[] payloads, Slot<FrameEntry>[] frames, int channelCount)
        {
            Words = words; Payloads = payloads; Frames = frames; ChannelCount = channelCount;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal bool TryGetWord(ushort key, out WordEntry value) => TryLookup(Words, key, out value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal bool TryGetPayload(ushort key, out PayloadEntry value) => TryLookup(Payloads, key, out value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal bool TryGetFrame(ushort key, out FrameEntry value) => TryLookup(Frames, key, out value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryLookup<TValue>(Slot<TValue>[] slots, ushort key, out TValue value)
        {
            if (slots == null || key == 0) { value = default; return false; }
            int mask = slots.Length - 1;
            ref Slot<TValue> first = ref MemoryMarshal.GetArrayDataReference(slots);
            for (int idx = key & mask; ; idx = (idx + 1) & mask)
            {
                ref readonly Slot<TValue> slot = ref Unsafe.Add(ref first, idx);
                if (slot.Key == key) { value = slot.Value; return true; }
                if (slot.Key == 0) { value = default; return false; }
            }
        }
    }

    private readonly object writeGate = new();
    private readonly Dictionary<ushort, (string Id, object Owner)> idOwners = new();
    private readonly List<ScopeState> scopes = new();
    private readonly Dictionary<ushort, WordEntry> words = new();
    private readonly Dictionary<ushort, PayloadEntry> payloads = new();
    private readonly Dictionary<ushort, FrameEntry> frames = new();
    private volatile RouteSnapshot current = RouteSnapshot.Empty;

    internal RouteSnapshot Current { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => current; }
    internal int RegisteredChannelCount => current.ChannelCount;

    internal void RegisterWord(string id, in WordEntry entry)
    {
        lock (writeGate)
        {
            words[ClaimLocked(id)] = entry;
            MarkOrPublishLocked(true, false, false);
        }
    }

    internal void RegisterPayload(string id, in PayloadEntry entry)
    {
        lock (writeGate)
        {
            payloads[ClaimLocked(id)] = entry;
            MarkOrPublishLocked(false, true, false);
        }
    }

    internal void RegisterFrame(string id, in FrameEntry entry, bool remove)
    {
        lock (writeGate)
        {
            if (remove)
            {
                ushort key = VostokNetProtocol.HashChannel(id);
                if (key == 0 || !idOwners.TryGetValue(key, out var existing) || !string.Equals(existing.Id, id, StringComparison.Ordinal)
                    || !ReferenceEquals(existing.Owner, ModuleHost.Registration)) return;
                if (!frames.Remove(key)) return;
                if (!words.ContainsKey(key) && !payloads.ContainsKey(key)) idOwners.Remove(key);
                MarkOrPublishLocked(false, false, true);
                return;
            }
            frames[ClaimLocked(id)] = entry;
            MarkOrPublishLocked(false, false, true);
        }
    }

    internal void Commit(object owner)
    {
        lock (writeGate)
        {
            if (owner == null) return;
            int idx = FindScopeLocked(owner);
            if (idx < 0) return;
            ScopeState done = scopes[idx];
            scopes.RemoveAt(idx);
            if (scopes.Count == 0)
                PublishLocked(done.DirtyWords, done.DirtyPayloads, done.DirtyFrames);
            else
            {
                ScopeState parent = scopes[^1];
                parent.DirtyWords |= done.DirtyWords;
                parent.DirtyPayloads |= done.DirtyPayloads;
                parent.DirtyFrames |= done.DirtyFrames;
            }
        }
    }

    internal void Remove(object owner)
    {
        if (owner == null) return;
        lock (writeGate)
        {
            bool changed = false;
            var toRemove = new List<ushort>();
            foreach (var (key, claim) in idOwners)
            {
                if (ReferenceEquals(claim.Owner, owner)) toRemove.Add(key);
            }
            for (int i = 0; i < toRemove.Count; i++)
            {
                ushort key = toRemove[i];
                words.Remove(key);
                payloads.Remove(key);
                frames.Remove(key);
                idOwners.Remove(key);
                changed = true;
            }
            int idx = FindScopeLocked(owner);
            if (idx >= 0) scopes.RemoveAt(idx);
            if (changed) PublishLocked(true, true, true);
        }
    }

    internal void Clear()
    {
        lock (writeGate) { scopes.Clear(); idOwners.Clear(); words.Clear(); payloads.Clear(); frames.Clear(); current = RouteSnapshot.Empty; }
    }

    private int FindScopeLocked(object owner)
    {
        for (int i = scopes.Count - 1; i >= 0; i--)
            if (ReferenceEquals(scopes[i].Owner, owner)) return i;
        return -1;
    }

    private ushort ClaimLocked(string id)
    {
        ushort key = VostokNetProtocol.HashChannel(id);
        object owner = ModuleHost.Registration;
        if (idOwners.TryGetValue(key, out var existing))
        {
            if (!string.Equals(existing.Id, id, StringComparison.Ordinal))
                throw new InvalidOperationException($"channel hash collision {existing.Id} and {id} {key}");
            if (!ReferenceEquals(existing.Owner, owner))
                throw new InvalidOperationException("channel already owned: " + id);
        }
        idOwners[key] = (id, owner);
        if (owner != null && FindScopeLocked(owner) < 0)
            scopes.Add(new ScopeState(owner));
        return key;
    }

    private void MarkOrPublishLocked(bool rebuildWords, bool rebuildPayloads, bool rebuildFrames)
    {
        object owner = ModuleHost.Registration;
        if (owner != null && FindScopeLocked(owner) is int idx and >= 0)
        {
            ScopeState s = scopes[idx];
            s.DirtyWords |= rebuildWords;
            s.DirtyPayloads |= rebuildPayloads;
            s.DirtyFrames |= rebuildFrames;
            return;
        }
        if (scopes.Count > 0)
        {
            ScopeState top = scopes[^1];
            top.DirtyWords |= rebuildWords;
            top.DirtyPayloads |= rebuildPayloads;
            top.DirtyFrames |= rebuildFrames;
            return;
        }
        PublishLocked(rebuildWords, rebuildPayloads, rebuildFrames);
    }

    private void PublishLocked(bool rebuildWords, bool rebuildPayloads, bool rebuildFrames)
    {
        RouteSnapshot prev = current;
        current = new RouteSnapshot(
            rebuildWords ? BuildTable(words) : prev.Words,
            rebuildPayloads ? BuildTable(payloads) : prev.Payloads,
            rebuildFrames ? BuildTable(frames) : prev.Frames,
            idOwners.Count);
    }

    private static Slot<TValue>[] BuildTable<TValue>(Dictionary<ushort, TValue> source)
    {
        if (source.Count == 0) return null;
        uint minCap = (uint)source.Count << 1;
        int capacity = minCap <= 16u ? 16 : (int)BitOperations.RoundUpToPowerOf2(minCap);
        var slots = new Slot<TValue>[capacity];
        int mask = capacity - 1;
        foreach (var kvp in source)
        {
            int idx = kvp.Key & mask;
            while (slots[idx].Key != 0) idx = (idx + 1) & mask;
            slots[idx] = new Slot<TValue> { Key = kvp.Key, Value = kvp.Value };
        }
        return slots;
    }
}

internal sealed class BoundedReadMessage : IReadMessage
{
    private const int StackStringBufferLimit = 512;
    private byte[] buf = Array.Empty<byte>();
    private int seekPos, lengthBits, frameBitLimit;
    private NetworkConnection sender;

    internal void Reset(byte[] buffer, int bits, NetworkConnection source)
    {
        buf = buffer ?? Array.Empty<byte>();
        if (bits < 0 || bits > (long)buf.Length * 8L) throw new ArgumentOutOfRangeException(nameof(bits));
        seekPos = 0; lengthBits = bits; frameBitLimit = bits; sender = source;
    }

    internal void Clear() { buf = Array.Empty<byte>(); seekPos = 0; lengthBits = 0; frameBitLimit = 0; sender = null; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private long PaddedBitLimit() => ((long)lengthBits + 7L) & ~7L;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private void EnsureBits(long bits) { if (bits < 0 || (long)seekPos + bits > lengthBits) ThrowEndOfFrame(); }
    [MethodImpl(MethodImplOptions.NoInlining)] private static void ThrowEndOfFrame() => throw new InvalidOperationException("frame read past end");

    public int BitPosition
    {
        get => seekPos;
        set { if (value < 0 || value > PaddedBitLimit()) throw new ArgumentOutOfRangeException(nameof(value)); seekPos = value; }
    }

    public int BytePosition => seekPos >> 3;
    public byte[] Buffer => buf;
    public int LengthBytes => (int)(((long)lengthBits + 7L) >> 3);
    public NetworkConnection Sender => sender;
    public int BitLength => lengthBits;

    public int LengthBits
    {
        get => lengthBits;
        set { if (value < 0 || value > frameBitLimit) throw new ArgumentOutOfRangeException(nameof(value)); lengthBits = value; }
    }

    public bool ReadBoolean() { EnsureBits(1); return MsgReader.ReadBoolean(buf, ref seekPos); }
    public byte ReadByte() { EnsureBits(8); return MsgReader.ReadByte(buf, ref seekPos); }
    public byte PeekByte() { EnsureBits(8); return MsgReader.PeekByte(buf, ref seekPos); }
    public ushort ReadUInt16() { EnsureBits(16); return MsgReader.ReadUInt16(buf, ref seekPos); }
    public short ReadInt16() { EnsureBits(16); return MsgReader.ReadInt16(buf, ref seekPos); }
    public uint ReadUInt32() { EnsureBits(32); return MsgReader.ReadUInt32(buf, ref seekPos); }
    public int ReadInt32() { EnsureBits(32); return MsgReader.ReadInt32(buf, ref seekPos); }
    public ulong ReadUInt64() { EnsureBits(64); return MsgReader.ReadUInt64(buf, ref seekPos); }
    public long ReadInt64() { EnsureBits(64); return MsgReader.ReadInt64(buf, ref seekPos); }
    public float ReadSingle() { EnsureBits(32); return MsgReader.ReadSingle(buf, ref seekPos); }
    public double ReadDouble() { EnsureBits(64); return MsgReader.ReadDouble(buf, ref seekPos); }
    public Identifier ReadIdentifier() => ReadString().ToIdentifier();
    public Microsoft.Xna.Framework.Color ReadColorR8G8B8() { EnsureBits(24); return MsgReader.ReadColorR8G8B8(buf, ref seekPos); }
    public Microsoft.Xna.Framework.Color ReadColorR8G8B8A8() { EnsureBits(32); return MsgReader.ReadColorR8G8B8A8(buf, ref seekPos); }

    public void ReadPadBits()
    {
        int rem = seekPos & 7;
        if (rem == 0) return;
        long next = (long)seekPos + (8 - rem);
        if (next > PaddedBitLimit()) ThrowEndOfFrame();
        seekPos = (int)next;
    }

    public uint ReadVariableUInt32()
    {
        int saved = seekPos;
        uint result = 0;
        for (int shift = 0; ; shift += 7)
        {
            if ((long)seekPos + 8L > lengthBits) { seekPos = saved; ThrowEndOfFrame(); }
            byte b = MsgReader.ReadByte(buf, ref seekPos);
            if (shift == 28)
            {
                if ((b & 0xF0) != 0) { seekPos = saved; throw new InvalidOperationException("varint overflow"); }
                return result | ((uint)b << 28);
            }
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
        }
    }

    public string ReadString()
    {
        int saved = seekPos;
        uint byteLen = ReadVariableUInt32();
        if (byteLen == 0) return string.Empty;
        if (byteLen > int.MaxValue || (long)seekPos + (long)byteLen * 8L > lengthBits) { seekPos = saved; ThrowEndOfFrame(); }

        int len = (int)byteLen;
        if ((seekPos & 7) == 0) { string s = Encoding.UTF8.GetString(buf, seekPos >> 3, len); seekPos += len << 3; return s; }
        if (len <= StackStringBufferLimit)
        {
            Span<byte> scratch = stackalloc byte[len];
            VostokNetProtocol.CopyUnalignedBytes(buf, seekPos, scratch);
            seekPos += len << 3;
            return Encoding.UTF8.GetString(scratch);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(len);
        try { VostokNetProtocol.CopyUnalignedBytes(buf, seekPos, rented.AsSpan(0, len)); seekPos += len << 3; return Encoding.UTF8.GetString(rented, 0, len); }
        finally { rented.AsSpan(0, len).Clear(); ArrayPool<byte>.Shared.Return(rented, clearArray: false); }
    }

    public int ReadRangedInteger(int min, int max)
    {
        if (min > max) throw new ArgumentOutOfRangeException(nameof(min));
        uint range = unchecked((uint)((long)max - min));
        EnsureBits(range == 0 ? 1 : 32 - BitOperations.LeadingZeroCount(range));
        int saved = seekPos;
        int value = MsgReader.ReadRangedInteger(buf, ref seekPos, min, max);
        if (seekPos > lengthBits) { seekPos = saved; ThrowEndOfFrame(); }
        return value;
    }

    public float ReadRangedSingle(float min, float max, int bitCount)
    {
        if ((uint)bitCount > 32u) throw new ArgumentOutOfRangeException(nameof(bitCount));
        EnsureBits(bitCount);
        return MsgReader.ReadRangedSingle(buf, ref seekPos, min, max, bitCount);
    }

    public byte[] ReadBytes(int numberOfBytes)
    {
        if (numberOfBytes < 0) throw new ArgumentOutOfRangeException(nameof(numberOfBytes));
        if (numberOfBytes == 0) return Array.Empty<byte>();
        EnsureBits((long)numberOfBytes * 8L);
        byte[] result = GC.AllocateUninitializedArray<byte>(numberOfBytes);
        if ((seekPos & 7) == 0) System.Buffer.BlockCopy(buf, seekPos >> 3, result, 0, numberOfBytes);
        else VostokNetProtocol.CopyUnalignedBytes(buf, seekPos, result);
        seekPos += numberOfBytes << 3;
        return result;
    }
}

internal static class ThreadLocalScratchPool
{
    private const int ScratchPoolDepth = 4;
    private const int InitialScratchSize = 4096;
    private const int MaxRetainedScratchSize = 16_384;

    internal sealed class ReadSlot
    {
        internal byte[] Buffer;
        internal BoundedReadMessage Reader;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal BoundedReadMessage GetReader() => Reader ??= new BoundedReadMessage();
    }

    internal sealed class ThreadState
    {
        internal readonly ReadSlot[] ReadSlots = new ReadSlot[ScratchPoolDepth];
        internal int ReadDepth;
        internal byte[] SendScratch;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal ReadSlot GetSlot(int index) => ReadSlots[index] ??= new ReadSlot();
    }

    [ThreadStatic] private static ThreadState tlsState;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static ThreadState GetState() => tlsState ??= new ThreadState();

    internal ref struct ReadLease
    {
        private ThreadState state;
        private byte[] buffer;
        private BoundedReadMessage reader;
        private int usedBytes;
        private bool holdsSlot, holdsPooled;

        internal byte[] Buffer => buffer;
        internal BoundedReadMessage Reader => reader;

        internal ReadLease(ThreadState state, byte[] buffer, BoundedReadMessage reader, int usedBytes, bool holdsSlot, bool holdsPooled)
        {
            this.state = state; this.buffer = buffer; this.reader = reader;
            this.usedBytes = usedBytes; this.holdsSlot = holdsSlot; this.holdsPooled = holdsPooled;
        }

        public void Dispose()
        {
            reader?.Clear();
            if (usedBytes > 0 && buffer != null && buffer.Length >= usedBytes) buffer.AsSpan(0, usedBytes).Clear();
            if (holdsSlot) state.ReadDepth--;
            if (holdsPooled && buffer is { Length: > 0 }) ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
            this = default;
        }
    }

    internal static ReadLease AcquireRead(int byteLength, bool needReader)
    {
        ThreadState state = GetState();
        bool hasSlot = state.ReadDepth < ScratchPoolDepth;

        if (byteLength <= 0)
        {
            if (!needReader) return new ReadLease(null, Array.Empty<byte>(), null, 0, false, false);
            if (!hasSlot) return new ReadLease(null, Array.Empty<byte>(), new BoundedReadMessage(), 0, false, false);
            BoundedReadMessage r = state.GetSlot(state.ReadDepth).GetReader();
            state.ReadDepth++;
            return new ReadLease(state, Array.Empty<byte>(), r, 0, true, false);
        }

        if (hasSlot && byteLength <= MaxRetainedScratchSize)
        {
            ReadSlot slot = state.GetSlot(state.ReadDepth);
            EnsureCapacity(ref slot.Buffer, byteLength);
            BoundedReadMessage r = needReader ? slot.GetReader() : null;
            state.ReadDepth++;
            return new ReadLease(state, slot.Buffer, r, byteLength, true, false);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(byteLength);
        try
        {
            if (needReader && hasSlot)
            {
                BoundedReadMessage r = state.GetSlot(state.ReadDepth).GetReader();
                state.ReadDepth++;
                return new ReadLease(state, rented, r, byteLength, true, true);
            }
            return new ReadLease(null, rented, needReader ? new BoundedReadMessage() : null, byteLength, false, true);
        }
        catch { ArrayPool<byte>.Shared.Return(rented, clearArray: false); throw; }
    }

    internal static void WriteSpan(IWriteMessage msg, ReadOnlySpan<byte> payload)
    {
        int len = payload.Length;
        if (len <= 0) return;

        if (len <= MaxRetainedScratchSize)
        {
            ThreadState state = GetState();
            EnsureCapacity(ref state.SendScratch, len);
            byte[] scratch = state.SendScratch;
            payload.CopyTo(scratch);
            try { msg.WriteBytes(scratch, 0, len); }
            finally { scratch.AsSpan(0, len).Clear(); }
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(len);
        try { payload.CopyTo(rented); msg.WriteBytes(rented, 0, len); }
        finally { rented.AsSpan(0, len).Clear(); ArrayPool<byte>.Shared.Return(rented, clearArray: false); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureCapacity(ref byte[] buffer, int needed)
    {
        if (buffer != null && buffer.Length >= needed) return;
        int size = needed <= InitialScratchSize ? InitialScratchSize : (int)BitOperations.RoundUpToPowerOf2((uint)needed);
        buffer = new byte[Math.Max(Math.Min(size, MaxRetainedScratchSize), needed)];
    }
}

internal static class TransportMetrics
{
    internal sealed class ChannelStats
    {
        internal long TxPackets, TxBytes, RxPackets, RxBytes, Drops, Errors;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct CounterStorage
    {
        [FieldOffset(0)] internal long TxPackets;
        [FieldOffset(8)] internal long TxBytes;
        [FieldOffset(64)] internal long RxPackets;
        [FieldOffset(72)] internal long RxBytes;
        [FieldOffset(128)] internal long Malformed;
        [FieldOffset(136)] internal long Oversized;
        [FieldOffset(144)] internal long RateLimited;
        [FieldOffset(152)] internal long Unregistered;
        [FieldOffset(160)] internal long HandlerErrors;
        [FieldOffset(168)] internal long OffThreadQueued;
        [FieldOffset(176)] internal long OffThreadDropped;
        [FieldOffset(184)] internal long SendRejected;
        [FieldOffset(192)] internal long HandshakeTx;
        [FieldOffset(200)] internal long HandshakeRx;
        [FieldOffset(208)] internal long HandshakeRejected;
    }

    private static CounterStorage counters;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ChannelStats> perChannel = new(StringComparer.Ordinal);
    private static long startedAt = Stopwatch.GetTimestamp();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ChannelStats StatsFor(string id) =>
        string.IsNullOrEmpty(id) ? null : perChannel.GetOrAdd(id, static _ => new ChannelStats());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordSent(int bytes, string channel = null)
    {
        Interlocked.Increment(ref counters.TxPackets);
        if (bytes > 0) Interlocked.Add(ref counters.TxBytes, bytes);
        if (StatsFor(channel) is { } st) { Interlocked.Increment(ref st.TxPackets); if (bytes > 0) Interlocked.Add(ref st.TxBytes, bytes); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordReceived(int bytes, string channel = null)
    {
        Interlocked.Increment(ref counters.RxPackets);
        if (bytes > 0) Interlocked.Add(ref counters.RxBytes, bytes);
        if (StatsFor(channel) is { } st) { Interlocked.Increment(ref st.RxPackets); if (bytes > 0) Interlocked.Add(ref st.RxBytes, bytes); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordMalformed() => Interlocked.Increment(ref counters.Malformed);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordOversized(string channel = null) { Interlocked.Increment(ref counters.Oversized); if (StatsFor(channel) is { } st) Interlocked.Increment(ref st.Drops); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordRateLimited() => Interlocked.Increment(ref counters.RateLimited);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordUnregistered() => Interlocked.Increment(ref counters.Unregistered);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordHandlerException(string channel = null) { Interlocked.Increment(ref counters.HandlerErrors); if (StatsFor(channel) is { } st) Interlocked.Increment(ref st.Errors); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordOffThreadQueued() => Interlocked.Increment(ref counters.OffThreadQueued);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordOffThreadDropped() => Interlocked.Increment(ref counters.OffThreadDropped);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordSendRejected(string channel = null) { Interlocked.Increment(ref counters.SendRejected); if (StatsFor(channel) is { } st) Interlocked.Increment(ref st.Drops); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordHandshakeTx() => Interlocked.Increment(ref counters.HandshakeTx);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordHandshakeRx() => Interlocked.Increment(ref counters.HandshakeRx);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RecordHandshakeRejected() => Interlocked.Increment(ref counters.HandshakeRejected);

    internal static void Reset()
    {
        Interlocked.Exchange(ref counters.TxPackets, 0); Interlocked.Exchange(ref counters.TxBytes, 0);
        Interlocked.Exchange(ref counters.RxPackets, 0); Interlocked.Exchange(ref counters.RxBytes, 0);
        Interlocked.Exchange(ref counters.Malformed, 0); Interlocked.Exchange(ref counters.Oversized, 0);
        Interlocked.Exchange(ref counters.RateLimited, 0); Interlocked.Exchange(ref counters.Unregistered, 0);
        Interlocked.Exchange(ref counters.HandlerErrors, 0);
        Interlocked.Exchange(ref counters.OffThreadQueued, 0); Interlocked.Exchange(ref counters.OffThreadDropped, 0);
        Interlocked.Exchange(ref counters.SendRejected, 0);
        Interlocked.Exchange(ref counters.HandshakeTx, 0); Interlocked.Exchange(ref counters.HandshakeRx, 0);
        Interlocked.Exchange(ref counters.HandshakeRejected, 0);
        perChannel.Clear();
        Interlocked.Exchange(ref startedAt, Stopwatch.GetTimestamp());
    }

    internal static string FormatSummary(int channels) =>
        $"net stats ch {channels} tx {Volatile.Read(ref counters.TxPackets)} {Volatile.Read(ref counters.TxBytes)}b " +
        $"rx {Volatile.Read(ref counters.RxPackets)} {Volatile.Read(ref counters.RxBytes)}b " +
        $"drop bad {Volatile.Read(ref counters.Malformed)} big {Volatile.Read(ref counters.Oversized)} " +
        $"limit {Volatile.Read(ref counters.RateLimited)} unreg {Volatile.Read(ref counters.Unregistered)} err {Volatile.Read(ref counters.HandlerErrors)} " +
        $"offQ {Volatile.Read(ref counters.OffThreadQueued)} offDrop {Volatile.Read(ref counters.OffThreadDropped)} txRej {Volatile.Read(ref counters.SendRejected)} " +
        $"hs tx {Volatile.Read(ref counters.HandshakeTx)} rx {Volatile.Read(ref counters.HandshakeRx)} rej {Volatile.Read(ref counters.HandshakeRejected)}";

    internal static string FormatChannels()
    {
        double elapsed = Math.Max(0.001, (Stopwatch.GetTimestamp() - Volatile.Read(ref startedAt)) / (double)Stopwatch.Frequency);
        var sb = new StringBuilder(512);
        sb.Append($"net channels ({perChannel.Count}) over {elapsed:F1}s:");
        foreach (var kv in perChannel)
        {
            long txP = Volatile.Read(ref kv.Value.TxPackets), txB = Volatile.Read(ref kv.Value.TxBytes);
            long rxP = Volatile.Read(ref kv.Value.RxPackets), rxB = Volatile.Read(ref kv.Value.RxBytes);
            long drp = Volatile.Read(ref kv.Value.Drops), err = Volatile.Read(ref kv.Value.Errors);
            sb.Append($"\n  {kv.Key}: tx={txP} ({txB / elapsed:F0}B/s) rx={rxP} ({rxB / elapsed:F0}B/s) drop={drp} err={err}");
        }
        return sb.ToString();
    }
}

#if !CLIENT
internal sealed class ClientIngressGuard
{
    private const double PacketsPerSecond = 512.0;
    private const double PacketBurst = 1024.0;
    private const double BytesPerSecond = 512.0 * 1024.0;
    private const double ByteBurst = 1024.0 * 1024.0;
    private const int MalformedStrikeLimit = 32;
    private const double MalformedWindowSeconds = 10.0;
    private static readonly double InvFreq = 1.0 / Stopwatch.Frequency;
    private static readonly long CooldownTicks = (long)(5.0 * Stopwatch.Frequency);
    private static readonly ConditionalWeakTable<NetworkConnection, ClientBudget>.CreateValueCallback BudgetFactory = static _ => new ClientBudget();

    internal sealed class ClientBudget
    {
        internal long LastTick, MalformedWindowStart, CooldownUntil;
        internal double PacketTokens = PacketBurst, ByteTokens = ByteBurst;
        internal int MalformedStrikes;

        internal ClientBudget()
        {
            long now = Stopwatch.GetTimestamp();
            LastTick = MalformedWindowStart = CooldownUntil = now;
        }
    }

    private readonly ConditionalWeakTable<NetworkConnection, ClientBudget> budgets = new();

    internal bool TryConsumePacket(NetworkConnection conn, out ClientBudget budget)
    {
        if (conn == null) { budget = null; return false; }
        budget = budgets.TryGetValue(conn, out ClientBudget existing) ? existing : budgets.GetValue(conn, BudgetFactory);
        long now = Stopwatch.GetTimestamp();
        lock (budget)
        {
            if (budget.CooldownUntil - now > 0) return false;
            budget.CooldownUntil = now;
            RefillLocked(budget, now);
            if (budget.PacketTokens < 1.0) return false;
            budget.PacketTokens -= 1.0;
            return true;
        }
    }

    internal bool TryConsumeBytes(ClientBudget budget, int bytes)
    {
        if (bytes < 0 || budget == null) return false;
        if (bytes == 0) return true;
        long now = Stopwatch.GetTimestamp();
        lock (budget)
        {
            if (budget.CooldownUntil - now > 0) return false;
            budget.CooldownUntil = now;
            RefillLocked(budget, now);
            if (budget.ByteTokens < bytes) return false;
            budget.ByteTokens -= bytes;
            return true;
        }
    }

    internal bool RecordMalformed(ClientBudget budget)
    {
        if (budget == null) return false;
        long now = Stopwatch.GetTimestamp();
        lock (budget)
        {
            if ((now - budget.MalformedWindowStart) * InvFreq >= MalformedWindowSeconds) { budget.MalformedWindowStart = now; budget.MalformedStrikes = 0; }
            if (++budget.MalformedStrikes < MalformedStrikeLimit) return false;
            long until = now + CooldownTicks;
            budget.CooldownUntil = budget.MalformedWindowStart = until;
            budget.MalformedStrikes = 0;
            return true;
        }
    }

    internal void Clear() => budgets.Clear();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RefillLocked(ClientBudget b, long now)
    {
        long dt = now - b.LastTick;
        if (dt <= 0) return;
        b.LastTick = now;
        double sec = Math.Min(10.0, dt * InvFreq);
        b.PacketTokens = Math.Min(PacketBurst, b.PacketTokens + sec * PacketsPerSecond);
        b.ByteTokens = Math.Min(ByteBurst, b.ByteTokens + sec * BytesPerSecond);
    }
}
#endif

public static partial class VostokNet
{
    public const int ByteWord = 8;
    public const int ShortWord = 16;
    public const int LongWord = 32;

    private sealed class MountedContext
    {
        internal readonly uint PluginHash;
        internal readonly Harmony Harmony;
#if CLIENT
        internal readonly ClientJoin Join = new();
#endif
        internal MountedContext(uint pluginHash, Harmony harmony) { PluginHash = pluginHash; Harmony = harmony; }
    }

    private static readonly object lifecycleLock = new();
    private static readonly ChannelRouter router = new();
    internal static void CommitRoutes(object owner) => router.Commit(owner);
    internal static void RemoveRoutes(object owner) => router.Remove(owner);
    internal static void CloseRoutes() => router.Clear();
    private static volatile MountedContext activeContext;
    private static long mountGeneration;
    private static bool commandRegistered;

#if CLIENT
    public delegate void SpanReceived(ReadOnlySpan<byte> payload);
    public static bool IsClientConnected => GameMain.Client is { connected: true, ClientPeer: { IsActive: true, ServerConnection: not null } };

    private static uint GenerateNonce()
    {
        Span<byte> bytes = stackalloc byte[4];
        uint value;
        do { RandomNumberGenerator.Fill(bytes); value = Unsafe.ReadUnaligned<uint>(ref bytes[0]); } while (value == 0);
        return value;
    }
#else
    public delegate void SpanReceived(Client sender, uint nonce, uint seq, ReadOnlySpan<byte> payload);
    public delegate void BytesReceived(Client sender, uint nonce, uint seq, byte[] payload);
    private static readonly ClientIngressGuard ingressGuard = new();
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ushort HashChannel(string id) => VostokNetProtocol.HashChannel(id);

    public static IWriteMessage StartFrame() => new WriteOnlyMessage();

    internal static bool EvaluateHandshake(uint clientVersion, ulong clientHash, uint serverVersion, ulong serverHash, out string reason)
    {
        if (clientVersion != serverVersion)
        {
            reason = $"protocol version mismatch (client={clientVersion}, server={serverVersion})";
            return false;
        }
        if (clientHash != serverHash)
        {
            reason = $"ChannelRegistry manifest hash mismatch (client={clientHash:X16}, server={serverHash:X16})";
            return false;
        }
        reason = null;
        return true;
    }

    private const byte HandshakeHello = 1, HandshakeAccept = 2, HandshakeReject = 3;
    private static readonly ushort HandshakeChannelKey = VostokNetProtocol.HashChannel(ChannelRegistry.HandshakeChannel);

#if CLIENT
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesSessionSender(NetworkConnection sender, JoinedPeer session) =>
        ReferenceEquals(sender, session.Connection) || (sender == null && session.Peer is P2PClientPeer);

    internal static void SendClientHandshake(JoinedPeer joined = null)
    {
        MountedContext ctx = activeContext;
        if (ctx == null || ctx.PluginHash == 0 || ctx.Join.Closing) return;
        joined ??= ctx.Join.Observe(GameMain.Client);
        if (joined == null) return;
        Span<byte> buf = stackalloc byte[13];
        buf[0] = HandshakeHello;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(1, 4), ChannelRegistry.ProtocolVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(5, 8), ChannelRegistry.ManifestHash);
        try
        {
            IWriteMessage msg = BeginPacket(ctx.PluginHash, VostokNetHeader.ModClientBytes, HandshakeChannelKey);
            msg.WriteUInt32(joined.Nonce);
            msg.WriteUInt32(joined.Next(ChannelRegistry.HandshakeChannel));
            msg.WriteVariableUInt32((uint)buf.Length);
            ThreadLocalScratchPool.WriteSpan(msg, buf);
            joined.Peer.Send(msg, DeliveryMethod.Reliable, compressPastThreshold: false);
            TransportMetrics.RecordHandshakeTx();
        }
        catch (Exception ex) { ModLog.RateLimited("net.handshake.tx", $"failed to send client handshake: {ex.Message}"); }
    }

    private static void ReceiveHandshakeClient(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 13) return;
        byte op = payload[0];
        uint serverVer = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4));
        ulong serverHash = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(5, 8));
        if (activeContext?.Join.Current is not { } peer) return;
        TransportMetrics.RecordHandshakeRx();
        if (op == HandshakeAccept && EvaluateHandshake(ChannelRegistry.ProtocolVersion, ChannelRegistry.ManifestHash, serverVer, serverHash, out _))
        {
            peer.Handshake = HandshakeStatus.Matched;
            return;
        }
        if (op == HandshakeReject || op == HandshakeAccept)
        {
            peer.Handshake = HandshakeStatus.Mismatch;
            TransportMetrics.RecordHandshakeRejected();
            ModLog.Error($"VostokMod protocol mismatch with server: client=v{ChannelRegistry.ProtocolVersion}/{ChannelRegistry.ManifestHash:X16}, server=v{serverVer}/{serverHash:X16}. Gameplay channels disabled.");
        }
    }
#else
    internal sealed class PeerHandshakeState
    {
        internal byte Status;
        internal long FirstGameplaySeenTick;
    }

    private static readonly long LegacyHandshakeGraceTicks = (long)(5.0 * Stopwatch.Frequency);
    private static readonly ConditionalWeakTable<NetworkConnection, PeerHandshakeState> peerHandshakes = new();

    internal static bool IsPeerProtocolRejected(NetworkConnection conn) =>
        conn != null && peerHandshakes.TryGetValue(conn, out var state) && state.Status == HandshakeReject;

    private static void SendHandshakeReply(NetworkConnection conn, byte op)
    {
        MountedContext ctx = activeContext;
        if (ctx == null || ctx.PluginHash == 0 || conn == null || GameMain.Server?.ServerPeer is not { } peer) return;
        Span<byte> reply = stackalloc byte[13];
        reply[0] = op;
        BinaryPrimitives.WriteUInt32LittleEndian(reply.Slice(1, 4), ChannelRegistry.ProtocolVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(reply.Slice(5, 8), ChannelRegistry.ManifestHash);
        try
        {
            IWriteMessage msg = BeginPacket(ctx.PluginHash, VostokNetHeader.ModServerBytes, HandshakeChannelKey);
            msg.WriteVariableUInt32((uint)reply.Length);
            ThreadLocalScratchPool.WriteSpan(msg, reply);
            peer.Send(msg, conn, DeliveryMethod.Reliable, compressPastThreshold: false);
            TransportMetrics.RecordHandshakeTx();
        }
        catch (Exception ex) { ModLog.RateLimited("net.handshake.reply", $"failed to send handshake reply: {ex.Message}"); }
    }

    private static void RejectAndKickPeer(Client sender, PeerHandshakeState state, string reason)
    {
        state.Status = HandshakeReject;
        TransportMetrics.RecordHandshakeRejected();
        if (sender?.Connection != null) SendHandshakeReply(sender.Connection, HandshakeReject);
        ModLog.RateLimited("net.handshake.reject", $"Rejected client {sender?.Name ?? "?"}: {reason}", error: true);
        if (sender != null && GameMain.Server is { ServerPeer: not null } srv &&
            !ReferenceEquals(sender.Connection, srv.OwnerConnection))
        {
            try { srv.KickClient(sender, $"VostokMod protocol mismatch: {reason}. Install matching VostokMod Client/Server version."); }
            catch (Exception ex) { ModLog.RateLimited("net.handshake.kick", $"failed to kick incompatible client: {ex.Message}"); }
        }
    }

    internal static bool CheckPeerHandshakeOnGameplay(Client sender, NetworkConnection conn, long nowTicks)
    {
        if (conn == null) return false;
        var state = peerHandshakes.GetOrCreateValue(conn);
        if (state.Status == HandshakeAccept) return true;
        if (state.Status == HandshakeReject) return false;
        if (GameMain.Server != null && ReferenceEquals(conn, GameMain.Server.OwnerConnection)) return true;
        if (state.FirstGameplaySeenTick == 0)
        {
            Interlocked.CompareExchange(ref state.FirstGameplaySeenTick, nowTicks, 0);
            return true;
        }
        if (nowTicks - Volatile.Read(ref state.FirstGameplaySeenTick) >= LegacyHandshakeGraceTicks)
        {
            RejectAndKickPeer(sender, state, $"missing protocol handshake (expected v{ChannelRegistry.ProtocolVersion}/{ChannelRegistry.ManifestHash:X16})");
            return false;
        }
        return true;
    }

    private static void ReceiveHandshakeServer(Client sender, uint nonce, uint seq, ReadOnlySpan<byte> payload)
    {
        if (sender?.Connection == null || payload.Length < 13 || payload[0] != HandshakeHello) return;
        TransportMetrics.RecordHandshakeRx();
        uint clientVer = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4));
        ulong clientHash = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(5, 8));
        bool ok = EvaluateHandshake(clientVer, clientHash, ChannelRegistry.ProtocolVersion, ChannelRegistry.ManifestHash, out string reason);
        var state = peerHandshakes.GetOrCreateValue(sender.Connection);
        if (ok)
        {
            state.Status = HandshakeAccept;
            SendHandshakeReply(sender.Connection, HandshakeAccept);
        }
        else
        {
            RejectAndKickPeer(sender, state, reason);
        }
    }
#endif

    internal static void Mount()
    {
        lock (lifecycleLock)
        {
            if (activeContext != null) return;
            ChannelRegistry.Validate();

            uint hash = 0;
            Harmony harmony = null;
            if (VostokServices.Network is { } net)
            {
                hash = PluginLoader.TryFindMetadataForAssembly(typeof(VostokNet).Assembly).TryUnwrap(out PluginMetadata meta) ? meta.IdentifierHash : 0u;
                net.RegisterNetworkHeaders<VostokNetHeader>();
                if (hash != 0)
                {
#if CLIENT
                    MethodInfo readMethod = AccessTools.Method(typeof(PluginData), nameof(PluginData.ClientRead), new[] { typeof(IReadMessage) });
                    string prefixName = nameof(FastClientReadPrefix);
#else
                    MethodInfo readMethod = AccessTools.Method(typeof(PluginData), nameof(PluginData.ServerRead), new[] { typeof(IReadMessage), typeof(Client) });
                    string prefixName = nameof(FastServerReadPrefix);
#endif
                    if (readMethod == null) ModLog.Once("failed to find plugin read method");
                    else
                    {
                        harmony = new Harmony($"vostok.net.fastdispatch.{Interlocked.Increment(ref mountGeneration)}");
                        try
                        {
                            harmony.Patch(readMethod, prefix: new HarmonyMethod(typeof(VostokNet), prefixName) { priority = Priority.First });
#if CLIENT
                            InstallJoinHooks(harmony);
#endif
                        }
                        catch (Exception ex) { try { harmony.UnpatchSelf(); } catch (Exception unpatchEx) { ModLog.RateLimited("net.unpatch.rollback", $"failed to rollback net harmony: {unpatchEx.Message}"); } ModLog.RateLimited("net.patch.dispatch", $"failed to patch net dispatch {ex.Message}", error: true); throw; }
                    }
                }
            }

            activeContext = new MountedContext(hash, harmony);
            if (!commandRegistered)
            {
                commandRegistered = true;
                ModCommands.Register("vostok_net_trace", "on off dump stats or channels for net trace", args =>
                {
                    if (args is not { Length: 1 }) { ModLog.Message("use vostok_net_trace on off dump stats or channels"); return; }
                    switch (args[0])
                    {
                        case "on": NetTrace.Enable(true); break;
                        case "off": NetTrace.Enable(false); break;
                        case "dump": NetTrace.Dump(ModLog.Message); break;
                        case "stats": ModLog.Message(TransportMetrics.FormatSummary(router.RegisteredChannelCount)); break;
                        case "channels": ModLog.Message(TransportMetrics.FormatChannels()); break;
                        default: ModLog.Message("use vostok_net_trace on off dump stats or channels"); break;
                    }
                });
            }
        }
    }

    internal static void Release()
    {
        MountedContext previous;
        lock (lifecycleLock)
        {
            previous = activeContext;
            activeContext = null;
            router.Clear();
#if CLIENT
            previous?.Join.Close();
#else
            ingressGuard.Clear();
            peerHandshakes.Clear();
#endif
            commandRegistered = false;
            TransportMetrics.Reset();
            NetTrace.Reset();
        }
        if (previous?.Harmony != null)
        {
            try { previous.Harmony.UnpatchSelf(); }
            catch (Exception ex) { ModLog.Once($"failed to unpatch net {ex.Message}"); }
        }
    }

    private static bool ValidateFrame(IWriteMessage frame, out int lenBits, out int lenBytes)
    {
        lenBits = frame.LengthBits;
        if (lenBits < 0 || (uint)lenBits > (uint)ChannelRegistry.MaxSingleWirePayloadBytes * 8u) { TransportMetrics.RecordOversized(); lenBytes = 0; return false; }
        lenBytes = (int)(((uint)lenBits + 7u) >> 3);
        if (lenBytes > 0 && (frame.Buffer == null || lenBytes > frame.Buffer.Length)) { TransportMetrics.RecordMalformed(); return false; }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteFramePayload(IWriteMessage dst, IWriteMessage frame, int lenBits, int lenBytes)
    {
        if (lenBytes <= 0) return;
        int tail = lenBits & 7;
        if (tail == 0) { dst.WriteBytes(frame.Buffer, 0, lenBytes); return; }
        int fullBytes = lenBytes - 1;
        if (fullBytes > 0) dst.WriteBytes(frame.Buffer, 0, fullBytes);
        dst.WriteByte((byte)(frame.Buffer[fullBytes] & ((1 << tail) - 1)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyFramePayload(IReadMessage inc, int lenBits, int lenBytes, byte[] dst)
    {
        if (lenBytes <= 0) return;
        VostokNetProtocol.CopyBitsToBuffer(inc, lenBytes, dst);
        int tail = lenBits & 7;
        if (tail != 0) dst[lenBytes - 1] &= (byte)((1 << tail) - 1);
    }

#if CLIENT
    public static void Receive(string id, int bits, Action<uint> onWord)
    {
        if (!VostokNetProtocol.ValidWordBits(bits)) { ModLog.Once($"bad word bits on {id}"); return; }
        if (activeContext != null && onWord != null && !string.IsNullOrEmpty(id))
        {
            ChannelRegistry.ValidateRegistration(id, ChannelKind.Word, bits >> 3, isClient: true);
            router.RegisterWord(id, new(id, VostokNetProtocol.WordMask(bits), bits >> 3, onWord));
        }
    }

    public static void ReceiveSpan(string id, int maxBytes, SpanReceived onPayload)
    {
        if (activeContext != null && !string.IsNullOrEmpty(id) && onPayload != null && maxBytes > 0)
        {
            ChannelRegistry.ValidateRegistration(id, ChannelKind.Bytes, Math.Min(maxBytes, VostokNetProtocol.MaxPayloadBytes), isClient: true);
            router.RegisterPayload(id, new(id, ChannelRegistry.ClampMaxBytes(id, maxBytes, isClient: true), onPayload, null));
        }
    }

    public static void ReceiveBytes(string id, int maxBytes, Action<byte[]> onPayload)
    {
        if (activeContext != null && !string.IsNullOrEmpty(id) && onPayload != null && maxBytes >= 0)
        {
            ChannelRegistry.ValidateRegistration(id, ChannelKind.Bytes, Math.Min(maxBytes, VostokNetProtocol.MaxPayloadBytes), isClient: true);
            router.RegisterPayload(id, new(id, ChannelRegistry.ClampMaxBytes(id, maxBytes, isClient: true), null, onPayload));
        }
    }

    public static void ReceiveFrame(string id, Action<IReadMessage> handler)
    {
        if (!string.IsNullOrEmpty(id)) router.RegisterFrame(id, new(id, handler), handler == null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IWriteMessage BeginPacket(uint pluginHash, VostokNetHeader header, ushort channel)
    {
        IWriteMessage msg = new WriteOnlyMessage().WithHeader(ClientPacketHeader.PLUGIN_CUSTOM);
        msg.WriteUInt32(pluginHash);
        msg.WriteRangedInteger((int)header, VostokNetProtocol.MinHeader, VostokNetProtocol.MaxHeader);
        msg.WriteUInt16(channel);
        return msg;
    }

    private static SendResult ResolveClientSendPeer(string id, out MountedContext ctx, out JoinedPeer joined)
    {
        ctx = activeContext;
        joined = null;
        if (ctx == null || ctx.PluginHash == 0) return SendResult.Offline;
        if (ctx.Join.Closing) return SendResult.Closing;
        if (string.IsNullOrEmpty(id)) return SendResult.Invalid;
        joined = ctx.Join.Observe(GameMain.Client);
        if (joined == null) return SendResult.NotReady;
        if (joined.Handshake == HandshakeStatus.Mismatch && !string.Equals(id, ChannelRegistry.HandshakeChannel, StringComparison.Ordinal))
            return SendResult.ProtocolMismatch;
        return SendResult.Sent;
    }

    internal static SendResult TrySendWordResult(string id, uint word, int bits, DeliveryMethod delivery)
    {
        if (!VostokNetProtocol.ValidWordBits(bits)) { ModLog.RateLimited("net.send.badbits", $"bad send bits {bits} on {id}"); TransportMetrics.RecordSendRejected(); return SendResult.Invalid; }
        SendResult gate = ResolveClientSendPeer(id, out MountedContext ctx, out JoinedPeer joined);
        if (gate != SendResult.Sent) { TransportMetrics.RecordSendRejected(); return gate; }
        try
        {
            var measured = NetTrace.Start();
            IWriteMessage msg = BeginPacket(ctx.PluginHash, VostokNetHeader.ModWord, VostokNetProtocol.HashChannel(id));
            msg.WriteUInt32(word & VostokNetProtocol.WordMask(bits));
            joined.Peer.Send(msg, delivery);
            int bytes = bits >> 3;
            TransportMetrics.RecordSent(bytes, id);
            NetTrace.Finish(measured, id, "send", bytes);
            return SendResult.Sent;
        }
        catch (Exception ex) { TransportMetrics.RecordSendRejected(id); ModLog.RateLimited("net.send.word." + id, $"failed to send {id}: {ex.Message}"); return SendResult.Faulted; }
    }

    public static void Send(string id, uint word, int bits, DeliveryMethod delivery) =>
        TrySendWordResult(id, word, bits, delivery);

    public static void SendBytes(string id, ReadOnlySpan<byte> payload, DeliveryMethod delivery, bool compress = true) =>
        TrySendBytes(id, payload, delivery, out _, out _, compress);

    internal static SendResult TrySendBytesResult(string id, ReadOnlySpan<byte> payload, DeliveryMethod delivery, out uint session, out uint sequence, bool compress = true)
    {
        session = sequence = 0;
        SendResult gate = ResolveClientSendPeer(id, out MountedContext ctx, out JoinedPeer joined);
        if (gate != SendResult.Sent) { TransportMetrics.RecordSendRejected(id); return gate; }
        session = joined.Nonce;
        if (payload.Length > ChannelRegistry.MaxSingleWirePayloadBytes)
        {
            TransportMetrics.RecordOversized(id);
            TransportMetrics.RecordSendRejected(id);
            ModLog.RateLimited("net.send.oversized." + id, $"Refused oversized single packet on {id}: {payload.Length} > {ChannelRegistry.MaxSingleWirePayloadBytes}");
            return SendResult.Oversized;
        }
        try
        {
            var measured = NetTrace.Start();
            sequence = joined.Next(id);
            IWriteMessage msg = BeginPacket(ctx.PluginHash, VostokNetHeader.ModClientBytes, VostokNetProtocol.HashChannel(id));
            msg.WriteUInt32(session);
            msg.WriteUInt32(sequence);
            msg.WriteVariableUInt32((uint)payload.Length);
            ThreadLocalScratchPool.WriteSpan(msg, payload);
            joined.Peer.Send(msg, delivery, compress);
            TransportMetrics.RecordSent(payload.Length, id);
            NetTrace.Finish(measured, id, "send", payload.Length, sequence: sequence);
            return SendResult.Sent;
        }
        catch (Exception ex) { TransportMetrics.RecordSendRejected(id); ModLog.RateLimited("net.send.bytes." + id, $"failed to send {id}: {ex.Message}"); return SendResult.Faulted; }
    }

    public static bool TrySendBytes(string id, ReadOnlySpan<byte> payload, DeliveryMethod delivery, out uint session, out uint sequence, bool compress = true) =>
        TrySendBytesResult(id, payload, delivery, out session, out sequence, compress) == SendResult.Sent;

    internal static SendResult TrySendFrameResult(string id, IWriteMessage frame, DeliveryMethod delivery = DeliveryMethod.Reliable)
    {
        if (frame == null) { TransportMetrics.RecordSendRejected(id); return SendResult.Invalid; }
        SendResult gate = ResolveClientSendPeer(id, out MountedContext ctx, out JoinedPeer joined);
        if (gate != SendResult.Sent) { TransportMetrics.RecordSendRejected(id); return gate; }
        if (!ValidateFrame(frame, out int lenBits, out int lenBytes)) { TransportMetrics.RecordSendRejected(id); return SendResult.Oversized; }
        try
        {
            var measured = NetTrace.Start();
            IWriteMessage msg = BeginPacket(ctx.PluginHash, VostokNetHeader.BitFrame, VostokNetProtocol.HashChannel(id));
            msg.WriteVariableUInt32((uint)lenBits);
            WriteFramePayload(msg, frame, lenBits, lenBytes);
            joined.Peer.Send(msg, delivery);
            TransportMetrics.RecordSent(lenBytes, id);
            NetTrace.Finish(measured, id, "send", lenBytes);
            return SendResult.Sent;
        }
        catch (Exception ex) { TransportMetrics.RecordSendRejected(id); ModLog.RateLimited("net.send.frame." + id, $"failed to send {id}: {ex.Message}"); return SendResult.Faulted; }
    }

    public static void SendFrame(string id, IWriteMessage frame, DeliveryMethod delivery = DeliveryMethod.Reliable) =>
        TrySendFrameResult(id, frame, delivery);

    private static bool FastClientReadPrefix(IReadMessage inc)
    {
        MountedContext ctx = activeContext;
        if (ctx == null || ctx.PluginHash == 0 || inc == null || !VostokNetProtocol.TryMatchPluginHash(inc, ctx.PluginHash)) return true;
        if (ctx.Join.Closing)
        {
            ModLog.RateLimited("net.rx.closing", "client packet received while ingress closing");
            TransportMetrics.RecordSendRejected();
            return false;
        }
        if (Thread.CurrentThread != GameMain.MainThread)
        {
            ctx.Join.EnqueueOffThread(inc);
            return false;
        }
        if (ctx.Join.Observe(GameMain.Client) is not { } session)
        {
            // Defer instead of silently discarding early reliable frames arriving before ContentPackageOrderReceived.
            ctx.Join.EnqueueOffThread(inc);
            return false;
        }
        // On Steam P2P, Barotrauma's P2PClientPeer defragments >1100 B server packets into ReadWriteMessage with Sender == null.
        if (!MatchesSessionSender(inc.Sender, session))
        {
            TransportMetrics.RecordMalformed();
            return false;
        }
        session.SawServerPacket = true;
        if (Screen.Selected is ModDownloadScreen)
        {
            ctx.Join.EnqueueOffThread(inc);
            return false;
        }
        if (ctx.Join.HasOffThreadPending)
        {
            // Strict FIFO: enqueue P2 behind pending off-thread P1 so main-thread arrivals never jump ahead.
            ctx.Join.EnqueueOffThread(inc);
            ctx.Join.DrainOffThread(session);
            return false;
        }
        Remember(ctx.Join, session);
        JoinStage stage = ctx.Join.Stage(session);
        if (stage is JoinStage.Blocked or JoinStage.MissingRoute or JoinStage.ProtocolMismatch or JoinStage.Closing)
        {
            TransportMetrics.RecordRateLimited();
            ModLog.RateLimited("net.rx.stage." + stage, $"client packet dropped in stage={stage}");
            return false;
        }
        var hold = stage == JoinStage.Ready && session.Inbox.Count == 0 && !session.Draining ? null : session;
        DispatchClientPacket(inc, hold, stage == JoinStage.StartingRound || session.Client.RoundStarting, session.Connection);
        return false;
    }

    private static void Hold(JoinedPeer session, IReadMessage inc, int start, int payloadBytes, ChannelRouter.RouteSnapshot routes,
        VostokNetHeader kind, ushort channel, bool requiresRound)
    {
        lock (session.Inbox)
        {
            if (activeContext?.Join is not { Closing: false } join || !ReferenceEquals(session, join.Current) || !session.Current) return;
            RoundScope scope = ChannelRegistry.ScopeOf(channel);
            session.Inbox.Hold(inc, start, payloadBytes, routes, kind, channel, Volatile.Read(ref join.RoundRevision), scope, requiresRound);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DispatchClientPacket(IReadMessage inc, JoinedPeer hold, bool requiresRound, NetworkConnection effectiveSender = null)
    {
        try
        {
            int start = inc.BitPosition;
            if (!VostokNetProtocol.TryReadEnvelopeHeader(inc, out int opcode, out ushort channel)) { TransportMetrics.RecordMalformed(); return; }
            ChannelRouter.RouteSnapshot routes = router.Current;
            switch ((VostokNetHeader)opcode)
            {
                case VostokNetHeader.ModWord:
                {
                    if (!VostokNetProtocol.TryReadUInt32(inc, out uint word)) { TransportMetrics.RecordMalformed(); return; }
                    if (!routes.TryGetWord(channel, out var entry)) { TransportMetrics.RecordUnregistered(); return; }
                    if (hold != null) { Hold(hold, inc, start, 0, routes, VostokNetHeader.ModWord, channel, requiresRound); return; }
                    TransportMetrics.RecordReceived(entry.Bytes, entry.Id);
                    var measured = NetTrace.Start();
                    try { entry.Handler(word & entry.Mask); }
                    catch (Exception ex) { TransportMetrics.RecordHandlerException(entry.Id); ModLog.RateLimited("net.rx.word." + entry.Id, $"failed to handle {entry.Id}: {ex.Message}"); }
                    finally { NetTrace.Finish(measured, entry.Id, "receive", entry.Bytes); }
                    return;
                }
                case VostokNetHeader.ModServerBytes:
                {
                    if (!VostokNetProtocol.TryReadVariableUInt32(inc, out uint rawLen)) { TransportMetrics.RecordMalformed(); return; }
                    if (rawLen > VostokNetProtocol.MaxPayloadBytes) { TransportMetrics.RecordOversized(); return; }
                    int len = (int)rawLen;
                    if (!VostokNetProtocol.HasBits(inc, (long)len * 8L)) { TransportMetrics.RecordMalformed(); return; }
                    // Transport-owned handshake is handled directly before module ChannelRouter so Clear()/Remove() cannot kill it.
                    if (channel == HandshakeChannelKey)
                    {
                        if (len > 128) { TransportMetrics.RecordOversized(); return; }
                        using var hsLease = ThreadLocalScratchPool.AcquireRead(len, needReader: false);
                        VostokNetProtocol.CopyBitsToBuffer(inc, len, hsLease.Buffer);
                        ReceiveHandshakeClient(new ReadOnlySpan<byte>(hsLease.Buffer, 0, len));
                        return;
                    }
                    if (!routes.TryGetPayload(channel, out var entry)) { TransportMetrics.RecordUnregistered(); return; }
                    if (len > entry.MaxBytes) { TransportMetrics.RecordOversized(entry.Id); return; }
                    if (hold != null) { Hold(hold, inc, start, len, routes, VostokNetHeader.ModServerBytes, channel, requiresRound); return; }
                    if (entry.IsSpan) { DispatchClientSpan(inc, len, in entry); return; }

                    byte[] copy = VostokNetProtocol.ReadExactBytes(inc, len);
                    TransportMetrics.RecordReceived(len, entry.Id);
                    var measured = NetTrace.Start();
                    try { entry.BytesHandler(copy); }
                    catch (Exception ex) { TransportMetrics.RecordHandlerException(entry.Id); ModLog.RateLimited("net.rx.bytes." + entry.Id, $"failed to handle {entry.Id}: {ex.Message}"); }
                    finally { NetTrace.Finish(measured, entry.Id, "receive", len); }
                    return;
                }
                case VostokNetHeader.BitFrame:
                {
                    if (!VostokNetProtocol.TryReadVariableUInt32(inc, out uint rawLenBits)) { TransportMetrics.RecordMalformed(); return; }
                    if (rawLenBits > (uint)ChannelRegistry.MaxSingleWirePayloadBytes * 8u) { TransportMetrics.RecordOversized(); return; }
                    int lenBits = (int)rawLenBits, lenBytes = (int)((rawLenBits + 7u) >> 3);
                    if (!VostokNetProtocol.HasBits(inc, (long)lenBytes * 8L)) { TransportMetrics.RecordMalformed(); return; }
                    if (!routes.TryGetFrame(channel, out var frameEntry)) { TransportMetrics.RecordUnregistered(); return; }
                    if (hold != null) { Hold(hold, inc, start, lenBytes, routes, VostokNetHeader.BitFrame, channel, requiresRound); return; }

                    using var lease = ThreadLocalScratchPool.AcquireRead(lenBytes, needReader: true);
                    CopyFramePayload(inc, lenBits, lenBytes, lease.Buffer);
                    lease.Reader.Reset(lease.Buffer, lenBits, inc.Sender ?? effectiveSender);
                    TransportMetrics.RecordReceived(lenBytes, frameEntry.Id);
                    var measured = NetTrace.Start();
                    try { frameEntry.Handler(lease.Reader); }
                    catch (Exception ex) { TransportMetrics.RecordHandlerException(frameEntry.Id); ModLog.RateLimited("net.rx.frame." + frameEntry.Id, $"failed to handle {frameEntry.Id}: {ex.Message}"); }
                    finally { NetTrace.Finish(measured, frameEntry.Id, "receive", lenBytes); }
                    return;
                }
                default:
                    TransportMetrics.RecordMalformed();
                    return;
            }
        }
        catch (Exception ex) { TransportMetrics.RecordMalformed(); ModLog.RateLimited("net.rx.client.err", $"client read error: {ex.Message}"); }
    }

    private static void DispatchClientSpan(IReadMessage inc, int len, in ChannelRouter.PayloadEntry entry)
    {
        if (len == 0) { InvokeClientSpan(ReadOnlySpan<byte>.Empty, in entry); return; }
        if (VostokNetProtocol.TryReadAlignedSpan(inc, len, out var direct)) { InvokeClientSpan(direct, in entry); return; }
        using var lease = ThreadLocalScratchPool.AcquireRead(len, needReader: false);
        VostokNetProtocol.CopyBitsToBuffer(inc, len, lease.Buffer);
        InvokeClientSpan(new ReadOnlySpan<byte>(lease.Buffer, 0, len), in entry);
    }

    private static void InvokeClientSpan(ReadOnlySpan<byte> payload, in ChannelRouter.PayloadEntry entry)
    {
        TransportMetrics.RecordReceived(payload.Length, entry.Id);
        var measured = NetTrace.Start();
        try { entry.SpanHandler(payload); }
        catch (Exception ex) { TransportMetrics.RecordHandlerException(entry.Id); ModLog.RateLimited("net.rx.span." + entry.Id, $"failed to handle {entry.Id}: {ex.Message}"); }
        finally { NetTrace.Finish(measured, entry.Id, "receive", payload.Length); }
    }
#else
    internal static Client ResolveClient(NetworkConnection connection)
    {
        if (connection == null || GameMain.Server?.ConnectedClients is not { } clients) return null;
        for (int i = 0; i < clients.Count; i++)
            if (clients[i] is { } c && ReferenceEquals(c.Connection, connection)) return c;
        return null;
    }

    public static void Receive(string id, int bits, Action<Client, uint> onWord)
    {
        if (!VostokNetProtocol.ValidWordBits(bits)) { ModLog.Once($"bad word bits on {id}"); return; }
        if (activeContext != null && onWord != null && !string.IsNullOrEmpty(id))
        {
            ChannelRegistry.ValidateRegistration(id, ChannelKind.Word, bits >> 3, isClient: false);
            router.RegisterWord(id, new(id, VostokNetProtocol.WordMask(bits), bits >> 3, onWord));
        }
    }

    public static void ReceiveSpan(string id, int maxBytes, SpanReceived onPayload)
    {
        if (activeContext != null && !string.IsNullOrEmpty(id) && onPayload != null && maxBytes > 0)
        {
            ChannelRegistry.ValidateRegistration(id, ChannelKind.Bytes, Math.Min(maxBytes, VostokNetProtocol.MaxPayloadBytes), isClient: false);
            router.RegisterPayload(id, new(id, ChannelRegistry.ClampMaxBytes(id, maxBytes, isClient: false), onPayload, null));
        }
    }

    public static void ReceiveBytes(string id, int maxBytes, BytesReceived onPayload)
    {
        if (activeContext != null && !string.IsNullOrEmpty(id) && onPayload != null && maxBytes >= 0)
        {
            ChannelRegistry.ValidateRegistration(id, ChannelKind.Bytes, Math.Min(maxBytes, VostokNetProtocol.MaxPayloadBytes), isClient: false);
            router.RegisterPayload(id, new(id, ChannelRegistry.ClampMaxBytes(id, maxBytes, isClient: false), null, onPayload));
        }
    }

    public static void ReceiveFrame(string id, Action<IReadMessage, Client> handler)
    {
        if (!string.IsNullOrEmpty(id)) router.RegisterFrame(id, new(id, handler), handler == null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IWriteMessage BeginPacket(uint pluginHash, VostokNetHeader header, ushort channel)
    {
        IWriteMessage msg = new WriteOnlyMessage().WithHeader(ServerPacketHeader.PLUGIN_CUSTOM);
        msg.WriteUInt32(pluginHash);
        msg.WriteRangedInteger((int)header, VostokNetProtocol.MinHeader, VostokNetProtocol.MaxHeader);
        msg.WriteUInt16(channel);
        return msg;
    }

    public static void Send(string id, NetworkConnection connection, uint word, int bits, DeliveryMethod delivery)
    {
        if (!VostokNetProtocol.ValidWordBits(bits)) { ModLog.RateLimited("net.srv.send.badbits", $"bad send bits {bits} on {id}"); TransportMetrics.RecordSendRejected(id); return; }
        MountedContext ctx = activeContext;
        if (ctx == null || ctx.PluginHash == 0 || connection == null || string.IsNullOrEmpty(id) || GameMain.Server?.ServerPeer is not { } peer) return;
        if (IsPeerProtocolRejected(connection)) { TransportMetrics.RecordSendRejected(id); return; }
        try
        {
            var measured = NetTrace.Start();
            IWriteMessage msg = BeginPacket(ctx.PluginHash, VostokNetHeader.ModWord, VostokNetProtocol.HashChannel(id));
            msg.WriteUInt32(word & VostokNetProtocol.WordMask(bits));
            peer.Send(msg, connection, delivery);
            int bytes = bits >> 3;
            TransportMetrics.RecordSent(bytes, id);
            NetTrace.Finish(measured, id, "send", bytes);
        }
        catch (Exception ex) { TransportMetrics.RecordSendRejected(id); ModLog.RateLimited("net.srv.send.word." + id, $"failed to send {id}: {ex.Message}"); }
    }

    public static void SendBytes(string id, NetworkConnection connection, ReadOnlySpan<byte> payload, DeliveryMethod delivery, bool compress = true)
    {
        MountedContext ctx = activeContext;
        if (ctx == null || ctx.PluginHash == 0 || connection == null || string.IsNullOrEmpty(id) || GameMain.Server?.ServerPeer is not { } peer) return;
        if (IsPeerProtocolRejected(connection) && !string.Equals(id, ChannelRegistry.HandshakeChannel, StringComparison.Ordinal))
        {
            TransportMetrics.RecordSendRejected(id);
            return;
        }
        if (payload.Length > ChannelRegistry.MaxSingleWirePayloadBytes)
        {
            TransportMetrics.RecordOversized(id);
            TransportMetrics.RecordSendRejected(id);
            ModLog.RateLimited("net.srv.send.oversized." + id, $"Refused oversized single server packet on {id}: {payload.Length} > {ChannelRegistry.MaxSingleWirePayloadBytes}");
            return;
        }
        try
        {
            var measured = NetTrace.Start();
            IWriteMessage msg = BeginPacket(ctx.PluginHash, VostokNetHeader.ModServerBytes, VostokNetProtocol.HashChannel(id));
            msg.WriteVariableUInt32((uint)payload.Length);
            ThreadLocalScratchPool.WriteSpan(msg, payload);
            peer.Send(msg, connection, delivery, compress);
            TransportMetrics.RecordSent(payload.Length, id);
            NetTrace.Finish(measured, id, "send", payload.Length);
        }
        catch (Exception ex) { TransportMetrics.RecordSendRejected(id); ModLog.RateLimited("net.srv.send.bytes." + id, $"failed to send {id}: {ex.Message}"); }
    }

    public static void SendFrame(string id, IWriteMessage frame, NetworkConnection connection, DeliveryMethod delivery = DeliveryMethod.Reliable)
    {
        MountedContext ctx = activeContext;
        if (ctx == null || ctx.PluginHash == 0 || frame == null || connection == null || string.IsNullOrEmpty(id) || GameMain.Server?.ServerPeer is not { } peer) return;
        if (IsPeerProtocolRejected(connection)) { TransportMetrics.RecordSendRejected(id); return; }
        if (!ValidateFrame(frame, out int lenBits, out int lenBytes)) { TransportMetrics.RecordSendRejected(id); return; }
        try
        {
            var measured = NetTrace.Start();
            IWriteMessage msg = BeginPacket(ctx.PluginHash, VostokNetHeader.BitFrame, VostokNetProtocol.HashChannel(id));
            msg.WriteVariableUInt32((uint)lenBits);
            WriteFramePayload(msg, frame, lenBits, lenBytes);
            peer.Send(msg, connection, delivery);
            TransportMetrics.RecordSent(lenBytes, id);
            NetTrace.Finish(measured, id, "send", lenBytes);
        }
        catch (Exception ex) { TransportMetrics.RecordSendRejected(id); ModLog.RateLimited("net.srv.send.frame." + id, $"failed to send {id}: {ex.Message}"); }
    }

    public static void SendFrame(string id, IWriteMessage frame, Client client, DeliveryMethod delivery = DeliveryMethod.Reliable)
    {
        if (client?.Connection != null) SendFrame(id, frame, client.Connection, delivery);
    }

    private static bool FastServerReadPrefix(IReadMessage inc, Client connectedClient)
    {
        MountedContext ctx = activeContext;
        if (ctx == null || ctx.PluginHash == 0 || inc == null || !VostokNetProtocol.TryMatchPluginHash(inc, ctx.PluginHash)) return true;
        if (connectedClient?.Connection == null) { TransportMetrics.RecordMalformed(); return false; }
        DispatchServerPacket(inc, connectedClient);
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DispatchServerPacket(IReadMessage inc, Client sender)
    {
        NetworkConnection conn = sender.Connection;
        if (!ingressGuard.TryConsumePacket(conn, out ClientIngressGuard.ClientBudget budget)) { TransportMetrics.RecordRateLimited(); return; }

        try
        {
            if (!VostokNetProtocol.TryReadEnvelopeHeader(inc, out int opcode, out ushort channel)) { RecordMalformed(sender, budget, "short header"); return; }
            if (channel != HandshakeChannelKey && !CheckPeerHandshakeOnGameplay(sender, conn, Stopwatch.GetTimestamp()))
            {
                TransportMetrics.RecordSendRejected();
                return;
            }
            ChannelRouter.RouteSnapshot routes = router.Current;
            switch ((VostokNetHeader)opcode)
            {
                case VostokNetHeader.ModWord:
                    {
                        if (!VostokNetProtocol.TryReadUInt32(inc, out uint word)) { RecordMalformed(sender, budget, "short word"); return; }
                        if (!routes.TryGetWord(channel, out var entry)) { TransportMetrics.RecordUnregistered(); return; }
                        TransportMetrics.RecordReceived(entry.Bytes, entry.Id);
                        var measured = NetTrace.Start();
                        try { entry.Handler(sender, word & entry.Mask); }
                        catch (Exception ex) { TransportMetrics.RecordHandlerException(entry.Id); ModLog.RateLimited("net.srv.rx.word." + entry.Id, $"failed to handle {entry.Id}: {ex.Message}"); }
                        finally { NetTrace.Finish(measured, entry.Id, "receive", entry.Bytes, NetTrace.Enabled ? Access.Id(sender) : 0); }
                        return;
                    }
                case VostokNetHeader.ModClientBytes:
                    {
                        if (!VostokNetProtocol.TryReadUInt32Pair(inc, out uint nonce, out uint seq)) { RecordMalformed(sender, budget, "short bytes header"); return; }
                        if (!VostokNetProtocol.TryReadVariableUInt32(inc, out uint rawLen)) { RecordMalformed(sender, budget, "bad varint"); return; }
                        if (rawLen > VostokNetProtocol.MaxPayloadBytes) { TransportMetrics.RecordOversized(); RecordMalformed(sender, budget, "too big"); return; }
                        int len = (int)rawLen;
                        if (!VostokNetProtocol.HasBits(inc, (long)len * 8L)) { RecordMalformed(sender, budget, "short body"); return; }
                        if (!ingressGuard.TryConsumeBytes(budget, len)) { TransportMetrics.RecordRateLimited(); return; }
                        // Transport-owned handshake is handled directly before module ChannelRouter so Clear()/Remove() cannot kill it.
                        if (channel == HandshakeChannelKey)
                        {
                            if (len > 128) { TransportMetrics.RecordOversized(); return; }
                            using var hsLease = ThreadLocalScratchPool.AcquireRead(len, needReader: false);
                            VostokNetProtocol.CopyBitsToBuffer(inc, len, hsLease.Buffer);
                            ReceiveHandshakeServer(sender, nonce, seq, new ReadOnlySpan<byte>(hsLease.Buffer, 0, len));
                            return;
                        }
                        if (!routes.TryGetPayload(channel, out var entry)) { TransportMetrics.RecordUnregistered(); return; }
                        if (len > entry.MaxBytes) { TransportMetrics.RecordOversized(entry.Id); RecordMalformed(sender, budget, $"too big on {entry.Id}"); return; }
                        if (entry.IsSpan) { DispatchServerSpan(inc, sender, nonce, seq, len, in entry); return; }

                        byte[] copy = VostokNetProtocol.ReadExactBytes(inc, len);
                        TransportMetrics.RecordReceived(len, entry.Id);
                        var measured = NetTrace.Start();
                        try { entry.BytesHandler(sender, nonce, seq, copy); }
                        catch (Exception ex) { TransportMetrics.RecordHandlerException(entry.Id); ModLog.RateLimited("net.srv.rx.bytes." + entry.Id, $"failed to handle {entry.Id}: {ex.Message}"); }
                        finally { NetTrace.Finish(measured, entry.Id, "receive", len, NetTrace.Enabled ? Access.Id(sender) : 0, seq); }
                        return;
                    }
                case VostokNetHeader.BitFrame:
                    {
                        if (!VostokNetProtocol.TryReadVariableUInt32(inc, out uint rawLenBits)) { RecordMalformed(sender, budget, "bad frame len"); return; }
                        if (rawLenBits > (uint)ChannelRegistry.MaxSingleWirePayloadBytes * 8u) { TransportMetrics.RecordOversized(); RecordMalformed(sender, budget, "frame too big"); return; }
                        int lenBits = (int)rawLenBits, lenBytes = (int)((rawLenBits + 7u) >> 3);
                        if (!VostokNetProtocol.HasBits(inc, (long)lenBytes * 8L)) { RecordMalformed(sender, budget, "short frame"); return; }
                        if (!ingressGuard.TryConsumeBytes(budget, lenBytes)) { TransportMetrics.RecordRateLimited(); return; }
                        if (!routes.TryGetFrame(channel, out var frameEntry)) { TransportMetrics.RecordUnregistered(); return; }

                        using var lease = ThreadLocalScratchPool.AcquireRead(lenBytes, needReader: true);
                        CopyFramePayload(inc, lenBits, lenBytes, lease.Buffer);
                        lease.Reader.Reset(lease.Buffer, lenBits, conn);
                        TransportMetrics.RecordReceived(lenBytes, frameEntry.Id);
                        var measured = NetTrace.Start();
                        try { frameEntry.Handler(lease.Reader, sender); }
                        catch (Exception ex) { TransportMetrics.RecordHandlerException(frameEntry.Id); ModLog.RateLimited("net.srv.rx.frame." + frameEntry.Id, $"failed to handle {frameEntry.Id}: {ex.Message}"); }
                        finally { NetTrace.Finish(measured, frameEntry.Id, "receive", lenBytes, NetTrace.Enabled ? Access.Id(sender) : 0); }
                        return;
                    }
                default:
                    RecordMalformed(sender, budget, "bad opcode");
                    return;
            }
        }
        catch (Exception ex) { RecordMalformed(sender, budget, ex.Message); ModLog.RateLimited("net.srv.rx.err", $"server read error: {ex.Message}"); }
    }

    private static void RecordMalformed(Client sender, ClientIngressGuard.ClientBudget budget, string reason)
    {
        TransportMetrics.RecordMalformed();
        if (ingressGuard.RecordMalformed(budget)) ModLog.RateLimited("net.srv.throttle." + (sender?.Name ?? "?"), $"throttled {sender?.Name} {reason}");
    }

    private static void DispatchServerSpan(IReadMessage inc, Client sender, uint nonce, uint seq, int len, in ChannelRouter.PayloadEntry entry)
    {
        if (len == 0) { InvokeServerSpan(sender, nonce, seq, ReadOnlySpan<byte>.Empty, in entry); return; }
        if (VostokNetProtocol.TryReadAlignedSpan(inc, len, out var direct)) { InvokeServerSpan(sender, nonce, seq, direct, in entry); return; }
        using var lease = ThreadLocalScratchPool.AcquireRead(len, needReader: false);
        VostokNetProtocol.CopyBitsToBuffer(inc, len, lease.Buffer);
        InvokeServerSpan(sender, nonce, seq, new ReadOnlySpan<byte>(lease.Buffer, 0, len), in entry);
    }

    private static void InvokeServerSpan(Client sender, uint nonce, uint seq, ReadOnlySpan<byte> payload, in ChannelRouter.PayloadEntry entry)
    {
        TransportMetrics.RecordReceived(payload.Length, entry.Id);
        var measured = NetTrace.Start();
        try { entry.SpanHandler(sender, nonce, seq, payload); }
        catch (Exception ex) { TransportMetrics.RecordHandlerException(entry.Id); ModLog.RateLimited("net.srv.rx.span." + entry.Id, $"failed to handle {entry.Id}: {ex.Message}"); }
        finally { NetTrace.Finish(measured, entry.Id, "receive", payload.Length, NetTrace.Enabled ? Access.Id(sender) : 0, seq); }
    }
#endif
}