using System;
using System.Collections.Generic;
using Vostok.Weather.Snow;
using Vostok.Net;

namespace Vostok.Weather;

/// <summary>
/// Single atomic owner of server-side snow replication state for one topology epoch.
/// Eliminates split static fields (journal/audit/initial/blocksField/fieldBlocks) that could diverge or go null independently.
/// </summary>
internal sealed class SnowPublisherSession : IDisposable
{
    private readonly struct SnapshotCacheKey : IEquatable<SnapshotCacheKey>
    {
        internal readonly uint Tick;
        internal readonly bool Full;

        internal SnapshotCacheKey(uint tick, bool full)
        {
            Tick = tick;
            Full = full;
        }

        public bool Equals(SnapshotCacheKey other) => Tick == other.Tick && Full == other.Full;
        public override bool Equals(object obj) => obj is SnapshotCacheKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Tick, Full);
    }

    internal const ushort CommitSchema = 2;
    internal const int MaxHistoryBytes = 256 * 1024;
    internal const uint MaxHistoryTick = 7200;

    internal readonly SnowField Field;
    internal readonly SnowJournal Journal;
    internal readonly SnowAudit Audit;
    internal readonly SnowFieldReplication Blocks;
    internal readonly uint TopologyEpoch;
    internal readonly ulong LayoutHash;
    internal readonly uint WeatherEpoch;

    internal byte[] InitialSnapshot { get; private set; }
    internal readonly List<byte[]> History = new();
    internal int HistoryBytes { get; private set; }

    private readonly Dictionary<SnapshotCacheKey, byte[]> snapshotCache = new(4);
    private uint lastCacheTick;
    private bool disposed;
    private readonly WireWriter pageScratch = new(2560), deltaScratch = new(4096);
    private readonly List<int> changedPages = new(64);
    private byte[][] commitPages;
    private uint commitTick;

    internal bool IsDisposed => disposed;
    internal bool HasInitialHistory => InitialSnapshot != null;
    internal int CacheEntries => snapshotCache.Count;

    internal SnowPublisherSession(
        SnowField field,
        uint weatherEpoch,
        uint topologyEpoch,
        uint weatherSeed,
        uint weatherRevision,
        float initialWindX,
        float? depthOverride = null,
        bool committedTransport = false)
    {
        Field = field ?? throw new ArgumentNullException(nameof(field));
        if (field.Config == null)
            throw new ArgumentException("SnowPublisherSession requires a non-null SnowField.Config for deterministic InitialSnapshot generation.", nameof(field));
        WeatherEpoch = weatherEpoch;
        TopologyEpoch = topologyEpoch;
        LayoutHash = field.Topology.LayoutHash;

        Journal = new SnowJournal(field, runtimeOwnsContactBoundary: committedTransport);
        Journal.InitWeatherRevision(weatherRevision);
        if (!committedTransport) Audit = new SnowAudit(field);
        Blocks = new SnowFieldReplication(field, publish: true);
        // Seeded mode is kept for historical, local replay fixtures only.
        if (!committedTransport) InitialSnapshot = Audit.Initial(weatherSeed, initialWindX, depthOverride);
    }

    internal bool Matches(SnowField activeField, uint weatherEpoch, uint topologyEpoch) =>
        !disposed &&
        WeatherEpoch == weatherEpoch &&
        TopologyEpoch == topologyEpoch &&
        ReferenceEquals(Field, activeField) &&
        LayoutHash == activeField.Topology.LayoutHash &&
        ReferenceEquals(activeField.Journal, Journal);

    // Captures actual material once per closed interval, shared by every subscriber.
    // Compare exact committed bytes: NodeChanged alone does not cover every retained column.
    // Reuse scratch and unchanged pages; no full field clone or replay in the client.
    internal byte[] CaptureCommitted(uint tick, double seconds, bool needDelta)
    {
        if (disposed) throw new ObjectDisposedException(nameof(SnowPublisherSession));
        bool canDelta = commitPages != null && tick == unchecked(commitTick + SnowJournal.Interval);
        commitPages ??= new byte[Field.Pages][];
        changedPages.Clear();
        for (int i = 0; i < commitPages.Length; ++i)
        {
            Field.CapturePage(i, pageScratch, committedFormat: true);
            if (i != 0 && pageScratch.Span.SequenceEqual(commitPages[i])) continue;
            commitPages[i] = pageScratch.Span.ToArray();
            changedPages.Add(i);
        }
        uint previous = commitTick;
        commitTick = tick;
        if (!needDelta || !canDelta) return null;
        deltaScratch.Clear();
        deltaScratch.U16(CommitSchema);
        deltaScratch.U32(previous);
        WeatherWire.Double(deltaScratch, seconds);
        deltaScratch.Var((uint)changedPages.Count);
        foreach (int i in changedPages)
        {
            deltaScratch.Var((uint)i);
            deltaScratch.Bytes(commitPages[i]);
        }
        return SnowCheckpoint.Pack(deltaScratch.Span);
    }

    internal void AppendHistory(uint tick, byte[] payload)
    {
        if (disposed || InitialSnapshot == null) return;
        HistoryBytes += payload.Length;
        if (HistoryBytes > MaxHistoryBytes || tick > MaxHistoryTick)
        {
            InitialSnapshot = null;
            History.Clear();
            HistoryBytes = 0;
            return;
        }
        History.Add(payload);
    }

    /// <summary>
    /// Returns a snapshot cached strictly by (tick, forceFull), preventing cross-mode buffer reuse
    /// when a full-resync peer and a delta-resync peer join in the same tick.
    /// </summary>
    internal byte[] GetOrBuildSnapshot(uint tick, uint weatherSeed, bool forceFull)
    {
        if (disposed) throw new ObjectDisposedException(nameof(SnowPublisherSession));
        if (tick != lastCacheTick)
        {
            snapshotCache.Clear();
            lastCacheTick = tick;
        }
        var key = new SnapshotCacheKey(tick, forceFull);
        if (snapshotCache.TryGetValue(key, out byte[] cached))
            return cached;
        byte[] built = forceFull || Audit == null
            ? SnowAudit.Snapshot(Field, weatherSeed, pages: Audit == null
                ? (tick == commitTick ? commitPages : null) ?? SnowCheckpoint.Capture(Field, committedFormat: true)
                : null)
            : Audit.SnapshotLatest(weatherSeed, tick);
        snapshotCache[key] = built;
        return built;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        snapshotCache.Clear();
        History.Clear();
        HistoryBytes = 0;
        InitialSnapshot = null;
        commitPages = null;
        Blocks.Dispose();
        Audit?.Dispose();
        Journal.Dispose();
    }
}
