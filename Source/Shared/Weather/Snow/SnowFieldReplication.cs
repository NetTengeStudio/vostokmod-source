using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Vostok.Net;

namespace Vostok.Weather.Snow;

/// <summary>
/// Each block has a legacy geometry stream and an optional absolute material stream.
/// Guarantees zero phantom cavities, full late-join synchronization, and contact-prioritized delta delivery.
/// </summary>
public sealed class SnowFieldReplication : IDisposable
{
    public const int BlockSize = 32;  // 32 * 4cm = 1.28m per block
    public const int NodeBytes = 6;   // ushort HBackQ + ushort HTreadQ + byte CompactionQ + byte StainQ
    private const byte Material = 2;
    private const int MaterialBytes = 11; // kg (binary64), packed fraction, crust, surface water
    private const int SampleBytes = NodeBytes + MaterialBytes;
    public const int MaximumBlocks = 65536;

    public enum Outcome : byte { Invalid, Stale, Applied }

    private struct BlockMeta
    {
        public uint Revision;
        public float CenterX;
        public bool Dirty;
        public bool ContactDirty;
        public bool LastContact;
        public ulong WireHash;
        public int CachedLength;
    }

    private readonly SnowField field;
    private readonly bool publish;
    private readonly BlockMeta[] blocks;
    private readonly List<int> updatedBlocks = new(128);
    private const int Stride = 13 + BlockSize * SampleBytes;
    private readonly byte[] legacy = new byte[13 + BlockSize * NodeBytes];
    private readonly byte[] wireCache;
    private readonly MemoryStream decompressStream = new(512);
    private readonly byte[] rawScratch = new byte[BlockSize * SampleBytes];
    private readonly byte[] decompScratch = new byte[BlockSize * NodeBytes];
    private readonly WireWriter blockWriter = new(Stride);
    private uint revisionClock = 1;

    public int BlockCount => blocks.Length;
    public IReadOnlyList<int> Updated => updatedBlocks;
    public bool ContactPending { get; private set; }

    public static int CountFor(int nodeCount) => (nodeCount + BlockSize - 1) / BlockSize;

    public SnowFieldReplication(SnowField field, bool publish = true)
    {
        this.field = field ?? throw new ArgumentNullException(nameof(field));
        this.publish = publish;
        int count = CountFor(field.Count);
        blocks = new BlockMeta[count];
        wireCache = new byte[checked(count * Stride)];
        updatedBlocks.EnsureCapacity(count);
        for (int b = 0; b < count; b++)
        {
            int start = b * BlockSize;
            int end = Math.Min(field.Count, start + BlockSize);
            float cx = end > start ? 0.5f * (field.Topology.Nodes[start].X + field.Topology.Nodes[end - 1].X) : 0f;
            blocks[b] = new BlockMeta { Revision = publish ? 1u : 0u, CenterX = cx, Dirty = publish };
        }
        if (publish) field.NodeChanged += OnNodeChanged;
    }

    public void InvalidateAll()
    {
        if (!publish) return;
        for (int b = 0; b < blocks.Length; b++)
        {
            blocks[b].Dirty = true;
            blocks[b].CachedLength = 0;
            blocks[b].WireHash = 0;
        }
    }

    private void OnNodeChanged(int nodeIdx, bool isContact)
    {
        int b = nodeIdx / BlockSize;
        if ((uint)b >= (uint)blocks.Length) return;
        blocks[b].Dirty = true;
        if (isContact)
        {
            blocks[b].ContactDirty = true;
            ContactPending = true;
        }
    }

    public uint BlockRevision(int blockId) => (uint)blockId < (uint)blocks.Length ? blocks[blockId].Revision : 0u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float BlockCenterX(int blockId) => (uint)blockId < (uint)blocks.Length ? blocks[blockId].CenterX : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsContactDirty(int blockId) => (uint)blockId < (uint)blocks.Length && blocks[blockId].ContactDirty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool WasLastContact(int blockId) => (uint)blockId < (uint)blocks.Length && blocks[blockId].LastContact;

    public void Refresh(bool contactsOnly = false)
    {
        updatedBlocks.Clear();
        bool anyContact = false;
        for (int b = 0; b < blocks.Length; b++)
        {
            ref BlockMeta m = ref blocks[b];
            if (!m.Dirty) continue;
            if (contactsOnly && !m.ContactDirty) continue;
            bool wasContact = m.ContactDirty;
            m.Dirty = false;
            m.ContactDirty = false;
            if (!TryEncodeBlock(b, ref m, forceEncode: false)) continue;
            m.LastContact = wasContact;
            updatedBlocks.Add(b);
        }
        if (!contactsOnly) ContactPending = false;
        else
        {
            for (int b = 0; b < blocks.Length; b++)
                if (blocks[b].ContactDirty) { anyContact = true; break; }
            ContactPending = anyContact;
        }
    }

    public ReadOnlySpan<byte> WireBlock(int blockId, bool material = true)
    {
        if ((uint)blockId >= (uint)blocks.Length) return ReadOnlySpan<byte>.Empty;
        ref BlockMeta m = ref blocks[blockId];
        if (m.CachedLength <= 0) TryEncodeBlock(blockId, ref m, forceEncode: true);
        var current = wireCache.AsSpan(blockId * Stride, m.CachedLength);
        if (material) return current;
        int n = (m.CachedLength - 13) / SampleBytes;
        current[..13].CopyTo(legacy);
        legacy[12] = 0;
        for (int i = 0; i < n; ++i)
            current.Slice(13 + i * SampleBytes, NodeBytes).CopyTo(legacy.AsSpan(13 + i * NodeBytes));
        return legacy.AsSpan(0, 13 + n * NodeBytes);
    }

    public Outcome ReadBlock(ReadOnlySpan<byte> payload, out int blockId, out uint revision, bool forceReplace = false, bool emitRemoteVfx = true)
    {
        var reader = new WireReader(payload);
        blockId = (int)reader.U32();
        revision = reader.U32();
        uint nonEmptyMask = reader.U32();
        byte flags = reader.U8();
        if (reader.Failed || (uint)blockId >= (uint)blocks.Length) return Outcome.Invalid;

        bool compressed = (flags & 1) != 0;
        int start = blockId * BlockSize;
        int count = Math.Min(BlockSize, field.Count - start);
        bool material = flags == Material;
        if (flags > Material || revision == 0 || (compressed && nonEmptyMask == 0)) return Outcome.Invalid;
        if (count < 32 && (nonEmptyMask >> count) != 0) return Outcome.Invalid;

        if (!forceReplace && blocks[blockId].Revision != 0 && unchecked((int)(revision - blocks[blockId].Revision)) <= 0)
            return Outcome.Stale;

        ReadOnlySpan<byte> data = ReadOnlySpan<byte>.Empty;
        if (nonEmptyMask != 0)
        {
            int nonEmptyCount = System.Numerics.BitOperations.PopCount(nonEmptyMask);
            int expected = nonEmptyCount * (material ? SampleBytes : NodeBytes);
            if (compressed)
            {
                int compLen = reader.U16();
                ReadOnlySpan<byte> comp = reader.Raw(compLen);
                if (reader.Failed || compLen == 0 || !Decompress(comp, decompScratch.AsSpan(0, expected)))
                    return Outcome.Invalid;
                data = decompScratch.AsSpan(0, expected);
            }
            else
            {
                data = reader.Raw(expected);
                if (reader.Failed) return Outcome.Invalid;
            }
        }
        if (!reader.End) return Outcome.Invalid;

        // Reject corrupt samples before mutating any column in the block.
        if (material)
        {
            for (int p = 0; p < data.Length; p += SampleBytes)
            {
                double kg = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(p + NodeBytes));
                if (!double.IsFinite(kg) || kg < 0 || kg > 1e6) return Outcome.Invalid;
            }
        }
        var nr = new WireReader(data);
        float maxRemoteDrop = 0f;
        float maxRemoteCrust = 0f;
        int bestRemoteIdx = -1;
        for (int k = 0; k < count; k++)
        {
            int idx = start + k;
            if (((nonEmptyMask >> k) & 1u) == 0)
            {
                field.ApplyAuthoritativeNode6(idx, 0, 0, 0, 0, emitRemoteVfx: false);
            }
            else
            {
                ushort bq = nr.U16();
                ushort tq = nr.U16();
                byte cq = nr.U8();
                byte sq = nr.U8();
                float prevCrust = field.Crust[idx];
                float drop = material
                    ? field.ApplyAuthoritativeNode6(idx, bq, tq, cq, sq, false, WeatherWire.Double(ref nr), nr.U8(), nr.U8(), nr.U8())
                    : field.ApplyAuthoritativeNode6(idx, bq, tq, cq, sq, false);
                if (drop > maxRemoteDrop)
                {
                    maxRemoteDrop = drop;
                    maxRemoteCrust = MathF.Max(0f, prevCrust - field.Crust[idx]);
                    bestRemoteIdx = idx;
                }
            }
        }
        if (emitRemoteVfx && bestRemoteIdx >= 0 && maxRemoteDrop >= 0.015f)
            field.EmitRemoteDepression(bestRemoteIdx, maxRemoteDrop, maxRemoteCrust);

        blocks[blockId].Revision = revision;
        return Outcome.Applied;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashWire(uint mask, ReadOnlySpan<byte> raw)
    {
        ulong h = 14695981039346656037UL ^ mask;
        h *= 1099511628211UL;
        for (int i = 0; i < raw.Length; i++)
        {
            h ^= raw[i];
            h *= 1099511628211UL;
        }
        return h == 0UL ? 1UL : h;
    }

    private bool TryEncodeBlock(int blockId, ref BlockMeta meta, bool forceEncode)
    {
        int start = blockId * BlockSize;
        int count = Math.Min(BlockSize, field.Count - start);
        uint mask = 0;
        int rawLen = 0;

        for (int k = 0; k < count; k++)
        {
            field.ReadWireNode6(start + k, out ushort bq, out ushort tq, out byte cq, out byte sq);
            int idx = start + k;
            double kg = field.Mass(idx);
            if (kg == 0 && bq == 0 && tq == 0 && sq == 0) continue;
            mask |= 1u << k;
            rawScratch[rawLen++] = (byte)bq;
            rawScratch[rawLen++] = (byte)(bq >> 8);
            rawScratch[rawLen++] = (byte)tq;
            rawScratch[rawLen++] = (byte)(tq >> 8);
            rawScratch[rawLen++] = cq;
            rawScratch[rawLen++] = sq;
            BinaryPrimitives.WriteDoubleLittleEndian(rawScratch.AsSpan(rawLen), kg);
            rawLen += sizeof(double);
            rawScratch[rawLen++] = kg > 0 ? (byte)Math.Round(255 * field.CompactedMass[idx] / kg) : (byte)0;
            rawScratch[rawLen++] = (byte)MathF.Round(255 * Math.Clamp(field.Crust[idx], 0, 1));
            rawScratch[rawLen++] = (byte)MathF.Round(255 * Math.Clamp(field.MeltFilm[idx], 0, 1));
        }

        ulong wireHash = HashWire(mask, rawScratch.AsSpan(0, rawLen));
        if (!forceEncode && meta.CachedLength > 0 && meta.WireHash == wireHash)
            return false;

        if (!forceEncode)
        {
            if (++revisionClock == 0) revisionClock = 1;
            meta.Revision = revisionClock;
        }
        meta.WireHash = wireHash;

        blockWriter.Clear();
        blockWriter.U32((uint)blockId);
        blockWriter.U32(meta.Revision);
        blockWriter.U32(mask);

        blockWriter.U8(Material);
        blockWriter.Raw(rawScratch.AsSpan(0, rawLen));
        int wireLen = blockWriter.Length;
        blockWriter.Span.CopyTo(wireCache.AsSpan(blockId * Stride, wireLen));
        meta.CachedLength = wireLen;
        return true;
    }

    private bool Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        decompressStream.SetLength(0);
        decompressStream.Position = 0;
        decompressStream.Write(src);
        decompressStream.Position = 0;
        try
        {
            using var df = new DeflateStream(decompressStream, CompressionMode.Decompress, leaveOpen: true);
            return df.ReadAtLeast(dst, dst.Length, throwOnEndOfStream: false) == dst.Length && df.ReadByte() < 0;
        }
        catch (InvalidDataException) { return false; }
    }

    public void Dispose()
    {
        if (publish) field.NodeChanged -= OnNodeChanged;
        decompressStream.Dispose();
    }
}
