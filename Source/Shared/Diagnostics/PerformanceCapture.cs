using System;
using System.Diagnostics;
using System.Threading;

namespace Vostok.Diagnostics;

internal enum PerformanceZone
{
    EngineUpdate, EngineDraw, Screen, DrawPacing, Present, Physics, Entities, Power, Events, Network,
    Gui, Lighting, Weather, Map, Climate, Contacts, Gravity, Support, SnowNetwork, SnowMesh,
    Drift, Airflow, Particles, ParticleWorker, Field, Exposure, Ground, Gusts, SnowUpload, SnowDraw,
    Atmosphere, Sky, Skylight, Motion, Offscreen, Computer, Tooltip, Diagnostics, WorkerWait,
    Vehicles, VehicleRender, Thermal, Flakes, PostProcess, Count
}

internal enum PerformanceCounter
{
    SnowCells, MaterialWrites, ProfileKnots, MeshSections, MeshSlices, VertexBytes, SupportChunks,
    ParticleSteps, PressureCells, PressureIterations, FieldPixels, FieldColumns,
    ExposurePixels, GroundQueries, GustSamples, TextureBytes, SnapshotBlocks, SentBytes, ReceivedBytes,
    Retries, PendingBlocks, ActiveFlights, WorkerRanges, Errors, SkyUpdates, AtmosphereUpdates, SettlingVisits, SettlingTransfers, RestingDeposits, Count
}

internal struct PerformanceEvent
{
    public long Start, Duration, Self, Allocated, OwnAllocated, Frame;
    public int Zone, Depth, Thread, Fault, Site;
}

internal struct PerformanceFrame
{
    public long Id, End, Duration, Allocated;
    public int Gen0, Gen1, Gen2;
    public double GpuMilliseconds;
}

internal readonly struct PerformanceScope : IDisposable
{
    internal readonly PerformanceCapture Capture;
    internal readonly PerformanceCapture.Lane Lane;
    internal readonly long Start, Allocated, Frame;
    internal readonly int Zone, Depth, Site;
    internal PerformanceScope(PerformanceCapture capture, PerformanceCapture.Lane lane, int zone, int depth, long start, long allocated, long frame, int site)
    { Capture = capture; Lane = lane; Zone = zone; Depth = depth; Start = start; Allocated = allocated; Frame = frame; Site = site; }
    public void Dispose() => Capture?.End(this, Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());
    internal void Finish(Exception error) => Capture?.End(this, Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread(), error != null);
}

internal sealed class PerformanceCapture
{
    internal const int Zones = (int)PerformanceZone.Count, Counters = (int)PerformanceCounter.Count, MaximumLanes = 8, MaximumDepth = 48;
    internal sealed class Lane
    {
        internal readonly long[] Total = new long[Zones], Self = new long[Zones], Allocated = new long[Zones], Calls = new long[Zones], Work = new long[Counters];
        internal readonly long[] Children = new long[MaximumDepth];
        internal readonly long[] ChildAllocated = new long[MaximumDepth];
        internal readonly int[] Active = new int[Zones];
        internal readonly PerformanceEvent[] Events;
        internal readonly long[] Published;
        internal int Thread, Depth;
        internal long Written, Dropped;
        internal Lane(int capacity) { Events = new PerformanceEvent[capacity]; Published = new long[capacity]; Array.Fill(Published, -1L); }
        internal void Add(long[] values, int key, long amount, int mainThread)
        { if (Thread == mainThread) values[key] += amount; else Interlocked.Add(ref values[key], amount); }
        internal void Event(in PerformanceEvent value)
        {
            long sequence = Written;
            int slot = (int)(sequence % Events.Length);
            Volatile.Write(ref Published[slot], -1);
            Events[slot] = value;
            Volatile.Write(ref Published[slot], sequence);
            Volatile.Write(ref Written, sequence + 1);
        }
    }

    [ThreadStatic] private static PerformanceCapture localCapture;
    [ThreadStatic] private static Lane localLane;
    private readonly Lane[] lanes = new Lane[MaximumLanes];
    private int laneCount;
    private readonly PerformanceFrame[] frames;
    private readonly long[,] total, self, allocated, calls, work;
    private int head, count;
    private long nextFrame = 1, lastEnd, lastAllocated;
    private int gen0, gen1, gen2;
    private volatile bool baseline;
    private volatile bool running = true;
    internal readonly int MainThread;
    internal readonly long Frequency;
    internal long LostLanes, InvalidScopes;
    internal bool Running => running;
    internal int Count => count;
    internal int Window => frames.Length;
    internal long NextFrame => baseline ? Volatile.Read(ref nextFrame) : 0;
    internal long LastFrame => nextFrame - 1;
    internal long OldestFrame => nextFrame - count;
    internal long OverwrittenEvents
    {
        get { long value = 0; for (int i = 0; i < Math.Min(laneCount, MaximumLanes); i++) value += Math.Max(0, lanes[i].Written - lanes[i].Events.Length); return value; }
    }

    internal PerformanceCapture(int window = 600, int eventCapacity = 8192, long frequency = 0)
    {
        if (window < 4 || window > 4096 || eventCapacity < 16 || eventCapacity > 32768) throw new ArgumentOutOfRangeException();
        Frequency = frequency > 0 ? frequency : Stopwatch.Frequency; MainThread = Environment.CurrentManagedThreadId;
        frames = new PerformanceFrame[window];
        total = new long[Zones, window]; self = new long[Zones, window]; allocated = new long[Zones, window]; calls = new long[Zones, window]; work = new long[Counters, window];
        for (int i = 0; i < lanes.Length; i++) lanes[i] = new Lane(eventCapacity);
        GetLane();
    }

    private Lane GetLane()
    {
        if (ReferenceEquals(localCapture, this)) return localLane;
        int index = Interlocked.Increment(ref laneCount) - 1;
        localCapture = this;
        if (index >= MaximumLanes) { Interlocked.Increment(ref LostLanes); localLane = null; return null; }
        Lane lane = lanes[index]; lane.Thread = Environment.CurrentManagedThreadId; localLane = lane; return lane;
    }

    internal PerformanceScope Begin(PerformanceZone zone, int site = -1) => Begin(zone, Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread(), site);
    internal PerformanceScope Begin(PerformanceZone zone, long now, long bytes, int site = -1)
    {
        if (!running || (uint)zone >= Zones) return default;
        Lane lane = GetLane();
        if (lane == null) return default;
        if (lane.Depth >= MaximumDepth) { lane.Dropped++; return default; }
        int depth = lane.Depth++;
        lane.Children[depth] = lane.ChildAllocated[depth] = 0; lane.Active[(int)zone]++;
        return new PerformanceScope(this, lane, (int)zone, depth, now, bytes, NextFrame, site);
    }

    internal void End(in PerformanceScope scope, long now, long bytes, bool fault = false)
    {
        Lane lane = scope.Lane;
        if (lane == null || !ReferenceEquals(scope.Capture, this)) return;
        if (lane.Thread != Environment.CurrentManagedThreadId || lane.Depth != scope.Depth + 1)
        { Interlocked.Increment(ref InvalidScopes); return; }
        lane.Depth--;
        long duration = Math.Max(0, now - scope.Start), own = Math.Max(0, duration - lane.Children[scope.Depth]);
        long allocation = Math.Max(0, bytes - scope.Allocated), ownAllocation = Math.Max(0, allocation - lane.ChildAllocated[scope.Depth]);
        if (scope.Depth > 0) { lane.Children[scope.Depth - 1] += duration; lane.ChildAllocated[scope.Depth - 1] += allocation; }
        int active = --lane.Active[scope.Zone];
        if (!running) return;
        if (active == 0) lane.Add(lane.Total, scope.Zone, duration, MainThread);
        lane.Add(lane.Self, scope.Zone, own, MainThread);
        lane.Add(lane.Allocated, scope.Zone, ownAllocation, MainThread);
        lane.Add(lane.Calls, scope.Zone, 1, MainThread);
        if (fault) lane.Add(lane.Work, (int)PerformanceCounter.Errors, 1, MainThread);
        lane.Event(new PerformanceEvent { Start = scope.Start, Duration = duration, Self = own, Allocated = allocation, OwnAllocated = ownAllocation,
            Zone = scope.Zone, Depth = scope.Depth, Thread = lane.Thread, Frame = scope.Frame, Fault = fault ? 1 : 0, Site = scope.Site });
    }

    internal void Interval(PerformanceZone zone, long start, long end)
    {
        if (!running || end < start) return;
        Lane lane = GetLane(); if (lane == null) return;
        long duration = end - start;
        if (lane.Depth > 0) lane.Children[lane.Depth - 1] += duration;
        lane.Add(lane.Total, (int)zone, duration, MainThread); lane.Add(lane.Self, (int)zone, duration, MainThread); lane.Add(lane.Calls, (int)zone, 1, MainThread);
        lane.Event(new PerformanceEvent { Start = start, Duration = duration, Self = duration, Zone = (int)zone, Depth = lane.Depth, Thread = lane.Thread, Frame = NextFrame, Site = -1 });
    }

    internal void Add(PerformanceCounter counter, long amount)
    {
        if (!running || amount == 0 || (uint)counter >= Counters) return;
        Lane lane = GetLane(); if (lane != null) lane.Add(lane.Work, (int)counter, amount, MainThread);
    }

    internal bool Complete(long now, long bytes, int collected0, int collected1, int collected2)
    {
        if (!running || Environment.CurrentManagedThreadId != MainThread) return false;
        bool record = baseline && now > lastEnd;
        if (record)
        {
            frames[head] = new PerformanceFrame { Id = nextFrame, End = now, Duration = now - lastEnd, Allocated = Math.Max(0, bytes - lastAllocated),
                Gen0 = Math.Max(0, collected0 - gen0), Gen1 = Math.Max(0, collected1 - gen1), Gen2 = Math.Max(0, collected2 - gen2), GpuMilliseconds = double.NaN };
            for (int zone = 0; zone < Zones; zone++) { total[zone, head] = self[zone, head] = allocated[zone, head] = calls[zone, head] = 0; }
            for (int counter = 0; counter < Counters; counter++) work[counter, head] = 0;
        }
        for (int i = 0; i < Math.Min(Volatile.Read(ref laneCount), MaximumLanes); i++)
        {
            Lane lane = lanes[i];
            for (int zone = 0; zone < Zones; zone++)
            {
                long t = Interlocked.Exchange(ref lane.Total[zone], 0), s = Interlocked.Exchange(ref lane.Self[zone], 0);
                long a = Interlocked.Exchange(ref lane.Allocated[zone], 0), c = Interlocked.Exchange(ref lane.Calls[zone], 0);
                if (record) { total[zone, head] += t; self[zone, head] += s; allocated[zone, head] += a; calls[zone, head] += c; }
            }
            for (int counter = 0; counter < Counters; counter++)
            { long value = Interlocked.Exchange(ref lane.Work[counter], 0); if (record) work[counter, head] += value; }
        }
        lastEnd = now; lastAllocated = bytes; gen0 = collected0; gen1 = collected1; gen2 = collected2; baseline = true;
        if (!record) return false;
        head = (head + 1) % frames.Length; count = Math.Min(count + 1, frames.Length); nextFrame++;
        return true;
    }

    internal PerformanceFrame Frame(long id)
    { int slot = Slot(id); return slot < 0 ? default : frames[slot]; }
    internal long Time(long id, PerformanceZone zone, bool exclusive = false)
    { int slot = Slot(id); return slot < 0 ? 0 : exclusive ? self[(int)zone, slot] : total[(int)zone, slot]; }
    internal long Bytes(long id, PerformanceZone zone) { int slot = Slot(id); return slot < 0 ? 0 : allocated[(int)zone, slot]; }
    internal long Calls(long id, PerformanceZone zone) { int slot = Slot(id); return slot < 0 ? 0 : calls[(int)zone, slot]; }
    internal long Work(long id, PerformanceCounter counter) { int slot = Slot(id); return slot < 0 ? 0 : work[(int)counter, slot]; }
    private int Slot(long id)
    { if (id < OldestFrame || id >= nextFrame) return -1; int slot = (head - (int)(nextFrame - id) + frames.Length) % frames.Length; return frames[slot].Id == id ? slot : -1; }
    internal void Gpu(long frame, double milliseconds)
    { int slot = Slot(frame); if (slot >= 0 && double.IsFinite(milliseconds) && milliseconds >= 0) frames[slot].GpuMilliseconds = milliseconds; }
    internal void Stop() { running = false; if (ReferenceEquals(localCapture, this)) { localCapture = null; localLane = null; } }

    internal PerformanceEvent[] CopyEvents()
    {
        int laneLimit = Math.Min(Volatile.Read(ref laneCount), MaximumLanes);
        Span<long> ends = stackalloc long[MaximumLanes];
        int capacity = 0;
        for (int i = 0; i < laneLimit; i++)
        {
            Lane lane = lanes[i]; long end = Volatile.Read(ref lane.Written);
            ends[i] = end; capacity += (int)Math.Min(end, lane.Events.Length);
        }
        var result = new PerformanceEvent[capacity]; int at = 0;
        for (int i = 0; i < laneLimit; i++)
        {
            Lane lane = lanes[i]; long end = ends[i];
            for (long sequence = Math.Max(0, end - lane.Events.Length); sequence < end; sequence++)
            {
                int slot = (int)(sequence % lane.Events.Length);
                if (Volatile.Read(ref lane.Published[slot]) != sequence) continue;
                PerformanceEvent value = lane.Events[slot];
                if (Volatile.Read(ref lane.Published[slot]) == sequence) result[at++] = value;
            }
        }
        if (at != result.Length) Array.Resize(ref result, at);
        return result;
    }
}

internal static class Performance
{
    private static volatile PerformanceCapture current;
    internal static PerformanceCapture Current => current;
    internal static void Set(PerformanceCapture capture) => current = capture;
    internal static PerformanceScope Measure(PerformanceZone zone, int site = -1) { PerformanceCapture capture = current; return capture?.Running == true ? capture.Begin(zone, site) : default; }
    internal static void Count(PerformanceCounter counter, long amount) => current?.Add(counter, amount);
}
