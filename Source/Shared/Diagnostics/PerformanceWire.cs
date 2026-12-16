using System;
using Vostok.Net;

namespace Vostok.Diagnostics;

internal readonly struct PerformanceProcessSample
{
    public readonly long End, Duration, Allocated, Frames;
    public readonly double CpuMilliseconds;
    public PerformanceProcessSample(long end, long duration, double cpuMilliseconds, long allocated, long frames)
    { End = end; Duration = duration; CpuMilliseconds = cpuMilliseconds; Allocated = allocated; Frames = frames; }
    internal double Seconds(long frequency) => Duration / (double)frequency;
}

internal struct PerformanceRemoteSample
{
    public byte Status;
    public uint Request, Process;
    public ulong Echo, Machine;
    public float Seconds, CpuMilliseconds, AllocatedMegabytes, FramesPerSecond, P95, P99, TickSelfMilliseconds, SnowMilliseconds;
    public uint Pending, Gen0, Gen1, Gen2;
    internal const int MaximumBytes = 128;
    internal void Write(WireWriter writer)
    {
        writer.U8(1); writer.U8(Status); writer.U32(Request); writer.U64(Echo); writer.U64(Machine); writer.U32(Process);
        writer.F32(Seconds); writer.F32(CpuMilliseconds); writer.F32(AllocatedMegabytes); writer.F32(FramesPerSecond); writer.F32(P95); writer.F32(P99);
        writer.F32(TickSelfMilliseconds); writer.F32(SnowMilliseconds); writer.U32(Pending); writer.U32(Gen0); writer.U32(Gen1); writer.U32(Gen2);
    }
    internal static bool TryRead(ReadOnlySpan<byte> payload, out PerformanceRemoteSample sample)
    {
        sample = default; var reader = new WireReader(payload);
        if (reader.U8() != 1) return false;
        sample.Status = reader.U8(); sample.Request = reader.U32(); sample.Echo = reader.U64(); sample.Machine = reader.U64(); sample.Process = reader.U32();
        sample.Seconds = reader.F32(); sample.CpuMilliseconds = reader.F32(); sample.AllocatedMegabytes = reader.F32(); sample.FramesPerSecond = reader.F32(); sample.P95 = reader.F32(); sample.P99 = reader.F32();
        sample.TickSelfMilliseconds = reader.F32(); sample.SnowMilliseconds = reader.F32(); sample.Pending = reader.U32(); sample.Gen0 = reader.U32(); sample.Gen1 = reader.U32(); sample.Gen2 = reader.U32();
        return !reader.Failed && reader.End && sample.Status <= 3 && sample.Seconds >= 0 && sample.Seconds <= 300 && sample.CpuMilliseconds >= 0 && sample.AllocatedMegabytes >= 0 &&
            sample.FramesPerSecond >= 0 && sample.P95 >= 0 && sample.P99 >= sample.P95 && sample.TickSelfMilliseconds >= 0 && sample.SnowMilliseconds >= 0 &&
            float.IsFinite(sample.Seconds + sample.CpuMilliseconds + sample.AllocatedMegabytes + sample.FramesPerSecond + sample.P95 + sample.P99 + sample.TickSelfMilliseconds + sample.SnowMilliseconds);
    }
}
