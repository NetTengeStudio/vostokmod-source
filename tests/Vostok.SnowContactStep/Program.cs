using System;
using System.Diagnostics;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

internal static class SnowStepChecks
{
    private const float Dt = SnowJournal.Dt;
    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static SnowField Build()
    {
        var grid = new WeatherGrid(new WeatherRect(-18, -6, 18, 12), .125f, 160000);
        grid.PaintConvex([new Vec2(-16, -1), new Vec2(16, -1), new Vec2(16, 0), new Vec2(-16, 0)], snowSurfaceId: 1, snowOwner: -1);
        grid.PaintConvex([new Vec2(4, 2.0f), new Vec2(11, 2.0f), new Vec2(11, 3), new Vec2(4, 3)], snowSurfaceId: 2, snowOwner: 23);
        grid.Seal();
        var field = new SnowField(SnowTopology.Build(grid));
        field.Initialize(.4f, 160);
        for (int i = 0; i < field.Count; i++)
        {
            ref readonly var n = ref field.Topology.Nodes[i];
            if (n.GroundY < .01f && n.X > 4 && n.X < 11) field.SeedColumn(i, .27f, .27f, 245);
        }
        return field;
    }

    private static float Boot(SnowField f, float x, float y, float load) =>
        f.StampFoot(new Vec2(x - .125f, y), new Vec2(x + .125f, y), .11f, load, new Vec2(.12f, 0), Dt, false);

    private static double Run(SnowField f, bool reverse)
    {
        f.BeginContactStep(false);
        for (int k = 0; k < 4; k++)
        {
            switch (reverse ? 3 - k : k)
            {
                case 0: Boot(f, 7.97f, 3.399f, 730); break;
                case 1: Boot(f, 8.04f, 3.399f, 880); break;
                case 2: f.StampWheel(new Vec2(8, 3), .31f, .8f, 31600, 2, 1, .17f, Dt, false, false, out _, 23, 50, true); break;
                case 3: f.StampBelly(new Vec2(8.24f, 3.27f), .19f, 3.27f, 2, Dt, false); break;
            }
        }
        return f.CommitContactStep().Mass;
    }

    private static void Skid()
    {
        var f = Build();
        float Roof(float x) => f.HBack[f.FindGround(new Vec2(x, 3), .05f, .05f)];
        double before = f.TotalMass;
        f.BeginContactStep(false);
        f.StampSkid(new Vec2(8, 3.36f), .38f, 3.48f, -2, Dt, false);
        f.CommitContactStep();
        Check(Roof(7.76f) < .33f && Roof(8.24f) == .4f && Math.Abs(f.TotalMass - before) < 1e-8, "inclined contact");
        var clear = Build();
        clear.BeginContactStep(false);
        clear.StampSkid(new Vec2(8, 3.42f), .38f, 3.42f, -2, Dt, false);
        clear.StampWheel(new Vec2(8, 3.54f), .31f, .8f, 31600, 2, 1, .17f, Dt, false, false, out _, 23, 50, true);
        Check(clear.CommitContactStep().Mass == 0 && clear.TotalMass == before &&
            clear.HTread[clear.FindGround(new Vec2(8, 3), .05f, .05f)] == .4f, "airborne vehicle");
    }

    private static void Traffic()
    {
        var f = Build();
        double initial = f.TotalMass, carried = 0;
        var pickup = new SnowPayload[9];
        long[] times = new long[2048];
        long startBytes = 0;
        for (int tick = -512; tick < times.Length; tick++)
        {
            if (tick == 0) startBytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            f.BeginContactStep(false);
            for (int k = 0; k < 16; k++)
            {
                float x = -13 + k * 1.65f + .46f * MathF.Sin(.023f * tick + k);
                for (int leg = -1; leg <= 1; leg += 2)
                {
                    float foot = x + leg * .12f;
                    int i = f.FindGround(new Vec2(foot, 0), .05f, .05f);
                    Boot(f, foot, f.BearingDepth(i) - .002f, 420);
                }
            }
            for (int k = 0; k < 9; ++k)
            {
                float pos = -12 + k / 3 * 8 + k % 3 * 1.2f + 2.8f * MathF.Sin(tick * .02f);
                f.StampWheel(new Vec2(pos, 0), .31f, .64f, 32000, 2, .5f, .065f, Dt,
                    false, false, out _, 23, 50, true, .596f, pickup, k);
            }
            Check(f.CommitContactStep().Mass == 0, "unbound transfer");
            if (tick >= 0) times[tick] = Stopwatch.GetTimestamp() - start;
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - startBytes;
        foreach (var load in pickup) carried += load.Mass;
        double error = f.TotalMass + carried - initial;
        Check(carried > 0 && Math.Abs(error) < 1e-7, "lost tyre mass");
        Array.Sort(times);
        double Ms(int n) => 1000d * times[n] / Stopwatch.Frequency;
        Console.WriteLine($"ticks={times.Length} p50={Ms(1023):F4}ms p95={Ms(1945):F4}ms p99={Ms(2027):F4}ms bytes={bytes} carried={carried:F4}kg/m residual={error:E2}kg/m");
        Check(bytes == 0, "steady allocations");
    }

    private static void Main()
    {
        Skid();
        var a = Build();
        var b = Build();
        int deck = a.FindGround(new Vec2(8, 3), .04f, .04f), lower = a.FindGround(new Vec2(8, 0), .04f, .04f);
        Console.WriteLine($"deck={deck}, lower={lower}, n={a.Count}");
        Check(deck >= 0 && lower >= 0 && deck != lower, "missing stacked deck");
        float ground = a.HTread[lower];
        var hover = Build();
        float early = Boot(hover, 8, 3.41f, 780);
        double initial = a.TotalMass;
        double carried = Run(a, false), other = Run(b, true);
        Check(ground > .26f && carried == other && Math.Abs(a.TotalMass + carried - initial) < 1e-8, "mixed mass");
        float worst = 0;
        for (int i = 0; i < a.Count; i++) worst = MathF.Max(worst, MathF.Abs(a.HTread[i] - b.HTread[i]));
        Console.WriteLine($"hover10mm={early*1000:F4}mm permutation={worst*1000:F4}mm deck={a.HTread[deck]:F5} lower={a.HTread[lower]:F5}");
        Check(early == 0 && a.HTread[lower] == ground && a.HTread[deck] < .35f && worst == 0, "contact causality");
        for (int i = 0; i < a.Pages; i++) Check(a.CapturePage(i).AsSpan().SequenceEqual(b.CapturePage(i)), "contact order");
        Traffic();
    }
}
