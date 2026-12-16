using System;

namespace Vostok.Diagnostics;

internal struct PerformanceZoneSummary
{
    internal double TotalMilliseconds, SelfMilliseconds, P99Self, MaximumSelf;
    internal long Allocated, Calls;
}

internal sealed class PerformanceSummary
{
    internal readonly PerformanceZoneSummary[] Zones = new PerformanceZoneSummary[PerformanceCapture.Zones];
    internal readonly long[] Counters = new long[PerformanceCapture.Counters];
    private readonly double[] scratch = new double[4096];
    internal int Frames, GpuSamples, Gen0, Gen1, Gen2, OverBudget;
    internal long LastFrame, WorstFrame, LastSpike, Allocated;
    internal double Seconds, Fps, P50, P95, P99, Maximum, GpuP50, GpuP99, UnmeasuredMilliseconds;
    internal double Budget = 1000.0 / 60;

    internal void Refresh(PerformanceCapture capture)
    {
        Frames = capture.Count; LastFrame = capture.LastFrame; WorstFrame = LastSpike = 0;
        Gen0 = Gen1 = Gen2 = OverBudget = 0; Allocated = 0; Seconds = 0;
        Array.Clear(Zones); Array.Clear(Counters);
        for (int i = 0; i < Frames; i++)
        {
            long id = capture.OldestFrame + i; PerformanceFrame frame = capture.Frame(id);
            double ms = frame.Duration * 1000d / capture.Frequency;
            scratch[i] = ms; Seconds += frame.Duration / (double)capture.Frequency;
            Allocated += frame.Allocated; Gen0 += frame.Gen0; Gen1 += frame.Gen1; Gen2 += frame.Gen2;
            if (WorstFrame == 0 || frame.Duration > capture.Frame(WorstFrame).Duration) WorstFrame = id;
            if (ms > Budget) { OverBudget++; LastSpike = id; }
            for (int counter = 0; counter < Counters.Length; counter++) Counters[counter] += capture.Work(id, (PerformanceCounter)counter);
        }
        Array.Sort(scratch, 0, Frames);
        P50 = Percentile(scratch, Frames, .5); P95 = Percentile(scratch, Frames, .95); P99 = Percentile(scratch, Frames, .99);
        Maximum = Percentile(scratch, Frames, 1); Fps = Seconds > 0 ? Frames / Seconds : 0;
        for (int zone = 0; zone < Zones.Length; zone++)
        {
            ref PerformanceZoneSummary summary = ref Zones[zone];
            for (int i = 0; i < Frames; i++)
            {
                long id = capture.OldestFrame + i;
                double own = capture.Time(id, (PerformanceZone)zone, true) * 1000d / capture.Frequency;
                scratch[i] = own; summary.MaximumSelf = Math.Max(summary.MaximumSelf, own); summary.SelfMilliseconds += own;
                summary.TotalMilliseconds += capture.Time(id, (PerformanceZone)zone) * 1000d / capture.Frequency;
                summary.Allocated += capture.Bytes(id, (PerformanceZone)zone); summary.Calls += capture.Calls(id, (PerformanceZone)zone);
            }
            if (summary.Calls != 0) { Array.Sort(scratch, 0, Frames); summary.P99Self = Percentile(scratch, Frames, .99); }
        }
        GpuSamples = 0;
        for (long id = capture.OldestFrame; id <= capture.LastFrame; id++)
        { double value = capture.Frame(id).GpuMilliseconds; if (double.IsFinite(value)) scratch[GpuSamples++] = value; }
        Array.Sort(scratch, 0, GpuSamples); GpuP50 = Percentile(scratch, GpuSamples, .5); GpuP99 = Percentile(scratch, GpuSamples, .99);
        UnmeasuredMilliseconds = Math.Max(0, Seconds * 1000 - Zones[(int)PerformanceZone.EngineUpdate].TotalMilliseconds - Zones[(int)PerformanceZone.EngineDraw].TotalMilliseconds - Zones[(int)PerformanceZone.Present].TotalMilliseconds);
    }

    internal static double Percentile(double[] sorted, int count, double fraction)
    { if (count == 0) return 0; int index = Math.Clamp((int)Math.Ceiling(fraction * count) - 1, 0, count - 1); return sorted[index]; }
    internal PerformanceZone Dominant(PerformanceCapture capture, long frame)
    {
        PerformanceZone chosen = PerformanceZone.EngineUpdate; long maximum = -1;
        for (int i = 0; i < PerformanceCapture.Zones; i++)
        { long own = capture.Time(frame, (PerformanceZone)i, true); if (own > maximum) { maximum = own; chosen = (PerformanceZone)i; } }
        return chosen;
    }
}
