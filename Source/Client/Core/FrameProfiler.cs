using System;
using HarmonyLib;
using Vostok.Diagnostics;

namespace Vostok.Core;

public enum ProfileSection { Motion, Offscreen, Computer, Weather, Tooltip, Count }

public static class FrameProfiler
{
    public const int Window = 600;
    public const double BudgetMilliseconds = 1000.0 / 60;
    public static int Frames => EngineDiagnostics.Capture?.Count ?? 0;
    public static long Spikes => EngineDiagnostics.Summary.OverBudget;
    public readonly struct Span : IDisposable
    {
        private readonly PerformanceScope scope;
        internal Span(ProfileSection section)
        {
            PerformanceZone zone = section switch { ProfileSection.Motion => PerformanceZone.Motion, ProfileSection.Offscreen => PerformanceZone.Offscreen,
                ProfileSection.Computer => PerformanceZone.Computer, ProfileSection.Weather => PerformanceZone.Sky, ProfileSection.Tooltip => PerformanceZone.Tooltip,
                _ => throw new ArgumentOutOfRangeException(nameof(section)) };
            scope = Performance.Measure(zone);
        }
        public void Dispose() => scope.Dispose();
    }
    public static Span Section(ProfileSection section) => new(section);
    public static void Attach(Harmony harmony) => ModCommands.Register("vostok_frameprof", "report the current or last full-frame capture; vostok_perf on enables recording", _ => EngineDiagnostics.PrintReport());
    public static double Percentile(double[] samples, int length, double fraction)
    { if (length == 0) return 0; Array.Sort(samples, 0, length); return PerformanceSummary.Percentile(samples, length, fraction); }
}
