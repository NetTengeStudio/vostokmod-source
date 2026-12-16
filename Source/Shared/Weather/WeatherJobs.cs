using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Vostok.Weather;

internal sealed class WeatherJobs : IDisposable
{
    internal delegate void Range(int begin, int end);
    private const int SpinCount = 1500, RetireMilliseconds = 1000;
    private sealed class Helper
    {
        internal readonly ManualResetEventSlim Start = new(false, SpinCount);
        internal int Alive, Index;
        internal Thread Worker;
    }
    private readonly Helper[] helpers;
    private readonly ManualResetEventSlim done = new(false, SpinCount);
    private Range body; private int count, tasks, pending; private Exception failure;
    private int disposed;
    internal WeatherJobs(int count)
    {
        helpers = new Helper[Math.Max(0, count)];
        for (int i = 0; i < helpers.Length; i++) helpers[i] = new Helper { Index = i + 1 };
    }
    internal static int DefaultHelpers => Math.Clamp(Environment.ProcessorCount - 1, 0, 7);
    internal int Helpers => helpers.Length;
    private void Loop(object state)
    {
        Helper helper = (Helper)state;
        while (true)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            if (!helper.Start.Wait(RetireMilliseconds))
            {
                Volatile.Write(ref helper.Alive, 0);
                if (!helper.Start.IsSet || Interlocked.CompareExchange(ref helper.Alive, 1, 0) != 0) return;
            }
            if (Volatile.Read(ref disposed) != 0) return;
            helper.Start.Reset();
            try { body(count * helper.Index / tasks, count * (helper.Index + 1) / tasks); }
            catch (Exception exception) { Interlocked.CompareExchange(ref failure, exception, null); }
            if (Interlocked.Decrement(ref pending) == 0) done.Set();
        }
    }
    private void Wake(Helper helper)
    {
        helper.Start.Set();
        if (Volatile.Read(ref helper.Alive) == 0 && Interlocked.CompareExchange(ref helper.Alive, 1, 0) == 0)
        {
            helper.Worker = new Thread(Loop) { IsBackground = true, Name = "Weather particle helper" };
            helper.Worker.Start(helper);
        }
    }
    internal void Run(int total, int grain, Range range)
    {
        if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(WeatherJobs));
        int share = Math.Min(helpers.Length + 1, total / Math.Max(1, grain));
        if (share <= 1) { range(0, total); return; }
        body = range; count = total; tasks = share; failure = null; pending = share - 1;
        for (int i = 1; i < share; i++) Wake(helpers[i - 1]);
        try { range(0, total / share); }
        finally { Join(); }
        if (failure != null) { Exception thrown = failure; failure = null; throw new InvalidOperationException("Weather particle range failed", thrown); }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Join() { done.Wait(); done.Reset(); body = null; }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        for (int i = 0; i < helpers.Length; i++) helpers[i].Start.Set();
        for (int i = 0; i < helpers.Length; i++) helpers[i].Worker?.Join();
        for (int i = 0; i < helpers.Length; i++) helpers[i].Start.Dispose();
        done.Dispose();
    }
}
