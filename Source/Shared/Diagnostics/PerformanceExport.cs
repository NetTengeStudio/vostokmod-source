using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Vostok.Diagnostics;

internal sealed class PerformanceExport
{
    private static readonly string[] zoneNames = Enum.GetNames<PerformanceZone>();
    private static readonly string[] counterNames = Enum.GetNames<PerformanceCounter>();
    private readonly PerformanceFrame[] frames;
    private readonly PerformanceEvent[] events;
    private readonly PerformanceProcessSample[] windows;
    private readonly long[,] total, self, allocated, calls, work;
    private readonly long frequency, overwritten, invalid, lost;
    private readonly string environment;
    private readonly int process, mainThread;
    internal PerformanceExport(PerformanceCapture capture, string environment, int process, PerformanceProcessSample[] windows = null)
    {
        capture.Stop(); this.environment = environment; this.process = process; this.windows = windows;
        mainThread = capture.MainThread;
        frequency = capture.Frequency; overwritten = capture.OverwrittenEvents; invalid = capture.InvalidScopes; lost = capture.LostLanes;
        frames = new PerformanceFrame[capture.Count]; events = capture.CopyEvents();
        total = new long[PerformanceCapture.Zones, frames.Length]; self = new long[PerformanceCapture.Zones, frames.Length];
        allocated = new long[PerformanceCapture.Zones, frames.Length]; calls = new long[PerformanceCapture.Zones, frames.Length]; work = new long[PerformanceCapture.Counters, frames.Length];
        for (int i = 0; i < frames.Length; i++)
        {
            long id = capture.OldestFrame + i; frames[i] = capture.Frame(id);
            for (int zone = 0; zone < PerformanceCapture.Zones; zone++)
            {
                total[zone, i] = capture.Time(id, (PerformanceZone)zone); self[zone, i] = capture.Time(id, (PerformanceZone)zone, true);
                allocated[zone, i] = capture.Bytes(id, (PerformanceZone)zone); calls[zone, i] = capture.Calls(id, (PerformanceZone)zone);
            }
            for (int counter = 0; counter < PerformanceCapture.Counters; counter++) work[counter, i] = capture.Work(id, (PerformanceCounter)counter);
        }
    }

    internal void Write(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "environment.json"), environment, new UTF8Encoding(false));
        using (var output = new StreamWriter(Path.Combine(folder, "frames.csv"), false, new UTF8Encoding(false)))
        {
            output.Write("frame,endTicks,fullIntervalMs,allocatedProcessBytes,gen0,gen1,gen2,gpuMs");
            for (int i = 0; i < PerformanceCapture.Zones; i++) output.Write("," + zoneNames[i] + "TotalMs," + zoneNames[i] + "SelfMs," + zoneNames[i] + "Calls," + zoneNames[i] + "ExclusiveAllocated");
            for (int i = 0; i < PerformanceCapture.Counters; i++) output.Write("," + counterNames[i]);
            output.WriteLine();
            for (int i = 0; i < frames.Length; i++)
            {
                PerformanceFrame frame = frames[i];
                output.Write(FormattableString.Invariant($"{frame.Id},{frame.End},{frame.Duration * 1000d / frequency:R},{frame.Allocated},{frame.Gen0},{frame.Gen1},{frame.Gen2},"));
                if (double.IsFinite(frame.GpuMilliseconds)) output.Write(frame.GpuMilliseconds.ToString("R", CultureInfo.InvariantCulture));
                for (int zone = 0; zone < PerformanceCapture.Zones; zone++) output.Write(FormattableString.Invariant($",{total[zone, i] * 1000d / frequency:R},{self[zone, i] * 1000d / frequency:R},{calls[zone, i]},{allocated[zone, i]}"));
                for (int counter = 0; counter < PerformanceCapture.Counters; counter++) output.Write("," + work[counter, i].ToString(CultureInfo.InvariantCulture));
                output.WriteLine();
            }
        }
        using (var output = new StreamWriter(Path.Combine(folder, "process-windows.csv"), false, new UTF8Encoding(false)))
        {
            output.WriteLine("endTicks,durationTicks,cpuMs,allocatedProcessBytes,frames");
            if (windows != null) foreach (PerformanceProcessSample value in windows)
                output.WriteLine(FormattableString.Invariant($"{value.End},{value.Duration},{value.CpuMilliseconds:R},{value.Allocated},{value.Frames}"));
        }
        using FileStream stream = File.Create(Path.Combine(folder, "trace.json"));
        using var json = new Utf8JsonWriter(stream);
        json.WriteStartObject(); json.WriteNumber("frequency", frequency); json.WriteNumber("overwrittenEvents", overwritten); json.WriteNumber("invalidScopes", invalid); json.WriteNumber("excludedThreads", lost);
        json.WriteString("limits", "Draw-to-Draw intervals include scheduling and waits. Call spans are wall time. Worker spans can overlap the main thread. Inclusive allocation and parent times must not be summed. GPU timestamps are delayed and exclude present; missing GPU samples remain unavailable.");
        long origin = events.Length > 0 ? events[0].Start : 0;
        for (int i = 1; i < events.Length; i++) origin = Math.Min(origin, events[i].Start);
        json.WriteNumber("originTicks", origin); json.WriteNumber("mainThread", mainThread);
        json.WriteStartArray("traceEvents");
        for (int i = 0; i < events.Length; i++)
        {
            PerformanceEvent value = events[i];
            json.WriteStartObject(); json.WriteString("name", zoneNames[value.Zone]); json.WriteString("ph", "X");
            json.WriteNumber("pid", process); json.WriteNumber("tid", value.Thread); json.WriteNumber("ts", (value.Start - origin) * 1000000d / frequency); json.WriteNumber("dur", value.Duration * 1000000d / frequency);
            json.WriteStartObject("args"); json.WriteNumber("frame", value.Frame); json.WriteNumber("selfUs", value.Self * 1000000d / frequency); json.WriteNumber("inclusiveAllocatedBytes", value.Allocated); json.WriteNumber("exclusiveAllocatedBytes", value.OwnAllocated); json.WriteNumber("site", value.Site); json.WriteNumber("depth", value.Depth); json.WriteBoolean("fault", value.Fault != 0); json.WriteEndObject(); json.WriteEndObject();
        }
        json.WriteEndArray(); json.WriteEndObject();
    }
}
