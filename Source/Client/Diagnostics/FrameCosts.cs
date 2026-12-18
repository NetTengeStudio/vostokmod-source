using System;
using System.Diagnostics;

namespace Vostok.Diagnostics;

// Collect only while the diagnostic host is active. Each channel has one
// game-thread writer. Allocate and sort a copy only on a status request.
internal static class FrameCosts
{
    internal sealed class Window
    {
        private readonly long[] ticks = new long[2048];
        private int head, count;
#if SNOW_RD
        internal long bytes;
        internal long peak;
#endif
        internal void Clear() { head=count=0;
#if SNOW_RD
            bytes=peak=0;
#endif
        }
        internal void Push(long value)
        {
            ticks[head] = value;
            head = (head + 1) & (ticks.Length - 1);
            count = Math.Min(count + 1, ticks.Length);
        }
        internal object Read()
        {
            int n = count;
            if (n == 0) return null;
            var sorted = ticks.AsSpan(0, n).ToArray();
            Array.Sort(sorted);
            double sum = 0;
            foreach (long value in sorted) sum += value;
            double Ms(double value) => Math.Round(value * 1000 / Stopwatch.Frequency, 5);
            return new {
#if SNOW_RD
                AllocatedBytes=bytes,PeakBytes=peak,
#endif
                Samples = n, AvgMs = Ms(sum / n), P95Ms = Ms(sorted[(95 * n - 1) / 100]), MaxMs = Ms(sorted[n-1]) };
        }
        internal Scope Measure() =>
#if VOSTOK_DIAG
            InEngineDiagHost.Running ? new(this) : default;
#else
            default;
#endif
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly Window owner;
        private readonly long start;
#if SNOW_RD
        private readonly long initial;
#endif
        internal Scope(Window window)
        {
            owner=window;
#if SNOW_RD
            initial=GC.GetAllocatedBytesForCurrentThread();
#endif
            start=Stopwatch.GetTimestamp();
        }
        public void Dispose()
        {
            owner?.Push(Stopwatch.GetTimestamp()-start);
#if SNOW_RD
            if (owner==null) return;
            long delta=GC.GetAllocatedBytesForCurrentThread()-initial;
            owner.bytes+=delta; owner.peak=Math.Max(owner.peak,delta);
#endif
        }
    }

    internal static readonly Window Snow = new(), Contacts = new(), Truck = new(), Helicopter = new();
#if SNOW_RD
    internal static readonly Window LightCollect = new(), LightResolve = new(), LightPresent = new();
    internal static readonly Window SnowDraw = new(), SnowLoads = new(), SnowAudio = new();
#endif
    internal static void Clear() { Snow.Clear(); Contacts.Clear(); Truck.Clear(); Helicopter.Clear();
#if SNOW_RD
        LightCollect.Clear(); LightResolve.Clear(); LightPresent.Clear();
        SnowDraw.Clear(); SnowLoads.Clear(); SnowAudio.Clear();
#endif
    }
    internal static object Snapshot() => new { SnowTick = Snow.Read(), Contacts = Contacts.Read(),
#if SNOW_RD
        LightCollect=LightCollect.Read(), LightResolve=LightResolve.Read(), LightPresent=LightPresent.Read(),
        SnowDraw=SnowDraw.Read(), SnowLoads=SnowLoads.Read(), SnowAudio=SnowAudio.Read(),
#endif
        TruckRender = Truck.Read(), Mi8Render = Helicopter.Read() };
}
