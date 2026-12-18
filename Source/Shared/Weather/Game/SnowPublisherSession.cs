using System;
using System.Collections.Generic;
using Vostok.Weather.Snow;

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
        float? depthOverride = null)
    {
        Field = field ?? throw new ArgumentNullException(nameof(field));
        if (field.Config == null)
            throw new ArgumentException("SnowPublisherSession requires a non-null SnowField.Config for deterministic InitialSnapshot generation.", nameof(field));
        WeatherEpoch = weatherEpoch;
        TopologyEpoch = topologyEpoch;
        LayoutHash = field.Topology.LayoutHash;

        Journal = new SnowJournal(field);
        Journal.InitWeatherRevision(weatherRevision);
        Audit = new SnowAudit(field);
        Blocks = new SnowFieldReplication(field, publish: true);
        InitialSnapshot = Audit.Initial(weatherSeed, initialWindX, depthOverride);
    }

    internal bool Matches(SnowField activeField, uint weatherEpoch, uint topologyEpoch) =>
        !disposed &&
        WeatherEpoch == weatherEpoch &&
        TopologyEpoch == topologyEpoch &&
        ReferenceEquals(Field, activeField) &&
        LayoutHash == activeField.Topology.LayoutHash &&
        ReferenceEquals(activeField.Journal, Journal);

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
        byte[] built = forceFull
            ? SnowAudit.Snapshot(Field, weatherSeed)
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
        Blocks.Dispose();
        Audit.Dispose();
        Journal.Dispose();
    }
}
