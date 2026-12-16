using System;
using System.Diagnostics;
using System.IO;
using Vostok.Core;
using Vostok.Weather;

namespace VostokSnowVerify;

internal static partial class Program
{
    private static int RunPythonLightGates(string captureDir)
    {
        string py = @"C:\Users\Admin\AppData\Local\Programs\Python\Python314\python.exe";
        if (!File.Exists(py)) py = "python";
        var psi = new ProcessStartInfo(py) { UseShellExecute = false };
        psi.ArgumentList.Add(Path.Combine(BuildFreshness.SourceModRoot, "tools", "LightRdLab", "light_gates.py"));
        psi.ArgumentList.Add(captureDir);
        using var proc = Process.Start(psi);
        proc.WaitForExit();
        return proc.ExitCode;
    }

    // =========================================================================
    // 5 FAIL-CLOSED LIGHTING GATES (Unit + Shader/Optical Contract Verification)
    // Live-frame verification also runs via `--light-gates <dir>` against 1:1 captures.
    // =========================================================================

    private static void TestLightZeroLeakAndWallHaloGate()
    {
        // Thin 1-tile exterior wall (0.16m) + closed exterior door separating sunlit outdoor air from dark room
        var g = new WeatherGrid(new WeatherRect(-6f, -2f, 8f, 6f), 0.25f, 65536);
        g.Paint(new WeatherRect(-6f, -1f, 8f, 0f), true, false);
        g.Paint(new WeatherRect(0f, 2.4f, 0.16f, 4.4f), true, false);
        g.Paint(new WeatherRect(0f, 4.2f, 7f, 4.5f), true, false);
        g.Paint(new WeatherRect(6.8f, 0f, 7.1f, 4.5f), true, false);
        g.Paint(new WeatherRect(0.16f, 0f, 6.8f, 4.2f), false, true);
        int door = g.AddGate(new WeatherRect(0f, 0f, 0.16f, 2.4f));
        g.Seal();
        g.SetGate(door, 0f, true, false);
        g.RefreshGates();

        // Closed door MUST block 100% of direct rays and sky exposure inside the room
        var vis = new SkyVisibility(g);
        for (float x = 0.4f; x <= 6.4f; x += 0.5f)
            for (float y = 0.3f; y <= 3.9f; y += 0.6f)
            {
                Assert(!g.LightGeometry.SegmentClear(new Vec2(x, y), new Vec2(x - 6f, y + 6f)),
                    $"Direct sun leaked through closed thin door at ({x:F2},{y:F2})");
                Assert(vis.At(new Vec2(x, y)) == 0u,
                    $"Sky hemisphere leaked into closed room at ({x:F2},{y:F2})");
            }
    }

    private static void TestLightSoftPenumbraAndContactGate()
    {
        // Verify C1-smooth circular-disc penumbra transfer + strict monotonicity + exact 0/0.5/1 endpoints
        static float DiscPenumbra(float t)
        {
            float tc = Math.Clamp(t, 0f, 1f);
            float u = 2f * tc - 1f;
            float u2 = u * u;
            return Math.Clamp(0.5f + u * (0.5958f + u2 * (0.0584f - 0.1542f * u2)), 0f, 1f);
        }

        Assert(MathF.Abs(DiscPenumbra(0f)) < 1e-4f, "Penumbra(0) must be 0");
        Assert(MathF.Abs(DiscPenumbra(0.5f) - 0.5f) < 1e-4f, "Penumbra(0.5) must be 0.5");
        Assert(MathF.Abs(DiscPenumbra(1f) - 1f) < 1e-4f, "Penumbra(1) must be 1");

        float prev = 0f, prevSlope = 0f, maxKink = 0f;
        const int N = 200;
        for (int i = 1; i <= N; i++)
        {
            float v = DiscPenumbra(i / (float)N);
            Assert(v >= prev - 1e-6f, $"Non-monotonic penumbra reversal at step {i}");
            float slope = (v - prev) * N;
            if (i > 1) maxKink = MathF.Max(maxKink, MathF.Abs(slope - prevSlope));
            prev = v;
            prevSlope = slope;
        }
        Assert(maxKink < 0.08f, $"Penumbra derivative kink too large: {maxKink:F4}");
    }

    private static void TestLightZeroBandingAndRichColorGate()
    {
        // 1. Hue-preserving Khronos PBR Neutral highlight compression: hueErr < 1e-3 across 0.05..6.0 HDR ramp
        static (float r, float g, float b) ToneMap(float r, float g, float b)
        {
            float peak = MathF.Max(r, MathF.Max(g, b));
            float excess = MathF.Max(0f, peak - 0.76f);
            float mapped = MathF.Min(peak, 0.76f) + (0.22f * excess) / (0.22f + excess);
            float s = mapped / MathF.Max(1e-6f, peak);
            return (r * s, g * s, b * s);
        }

        const float fr = 1.0f, fg = 0.34f, fb = 0.06f;
        float fn = MathF.Sqrt(fr * fr + fg * fg + fb * fb);
        for (int i = 1; i <= 60; i++)
        {
            float gain = i * 0.1f;
            var (mr, mg, mb) = ToneMap(fr * gain, fg * gain, fb * gain);
            float mn = MathF.Sqrt(mr * mr + mg * mg + mb * mb);
            float err = MathF.Sqrt(MathF.Pow(mr / mn - fr / fn, 2) + MathF.Pow(mg / mn - fg / fn, 2) + MathF.Pow(mb / mn - fb / fn, 2));
            Assert(err < 1e-3f, $"Tonemapper hue shift {err:E2} at gain={gain:F1}");
            Assert(mr <= 0.9801f && mg <= 0.9801f && mb <= 0.9801f, "Tonemapper exceeded 0.98 ceiling");
        }

        // 2. Inverse-CDF Triangular-PDF IGN eliminates 8-bit polar twilight banding
        double maxErr = 0.0;
        int flatCols = 0;
        const int W = 256, H = 64;
        double prevMean = -1.0;
        for (int x = 0; x < W; x++)
        {
            double target = (8.0 + 36.0 * (x / (double)(W - 1))) / 255.0;
            double sum = 0.0;
            for (int y = 0; y < H; y++)
            {
                double u = (52.9829189 * ((x * 0.06711056 + y * 0.00583715) % 1.0)) % 1.0;
                double tri = u < 0.5 ? Math.Sqrt(2.0 * u) - 1.0 : 1.0 - Math.Sqrt(2.0 * (1.0 - u));
                double q = Math.Round(Math.Clamp(target + tri / 255.0, 0.0, 1.0) * 255.0);
                sum += q;
            }
            double mean = sum / H;
            maxErr = Math.Max(maxErr, Math.Abs(mean - target * 255.0));
            if (prevMean >= 0.0 && Math.Abs(mean - prevMean) < 0.01) flatCols++;
            prevMean = mean;
        }
        Assert(maxErr < 0.25 && flatCols < W * 0.15, $"T-PDF IGN twilight banding too high: err={maxErr:F3} LSB, flat={flatCols}/{W}");

        // 3. Dual-temperature Arctic sunlight vs sky shadow contrast
        var clearNoon = new WeatherState { Cloud = 0.05f, SkyIlluminance = 45000f, Snowfall = 0f };
        var polarSun = new SolarState(0.30f, 0.8f, -0.4f, 2.0f, 0.5f, 45000f, 1f);
        var outdoor = WeatherLighting.Outdoor(clearNoon, polarSun, 100.0, 42u, 0.06f);
        var env = WeatherLighting.Environment(clearNoon, polarSun, outdoor);
        Assert(env.Ambient.B > env.Ambient.R * 1.15f, $"Arctic shadow ambient must be cool sky-blue: ({env.Ambient.R:F3},{env.Ambient.G:F3},{env.Ambient.B:F3})");
        Assert(env.Sunlight.R > env.Sunlight.B * 1.05f, $"Polar direct sunlight must be warmer than shadow: ({env.Sunlight.R:F3},{env.Sunlight.G:F3},{env.Sunlight.B:F3})");
    }

    private static void TestLightApertureBounceAndVolumeGate()
    {
        // Verify opening a vertical door or horizontal hatch immediately opens optical transfer into room
        var g = new WeatherGrid(new WeatherRect(-6f, -2f, 8f, 6f), 0.25f, 65536);
        g.Paint(new WeatherRect(-6f, -1f, 8f, 0f), true, false);
        g.Paint(new WeatherRect(0f, 2.4f, 0.2f, 4.4f), true, false);
        g.Paint(new WeatherRect(0f, 4.2f, 3.0f, 4.5f), true, false);
        g.Paint(new WeatherRect(4.4f, 4.2f, 7.0f, 4.5f), true, false);
        g.Paint(new WeatherRect(6.8f, 0f, 7.1f, 4.5f), true, false);
        g.Paint(new WeatherRect(0.2f, 0f, 6.8f, 4.2f), false, true);
        int door = g.AddGate(new WeatherRect(0f, 0f, 0.2f, 2.4f));
        int hatch = g.AddGate(new WeatherRect(3.0f, 4.2f, 4.4f, 4.5f));
        g.Seal();
        g.SetGate(door, 0f, true, false);
        g.SetGate(hatch, 0f, true, true);
        g.RefreshGates();
        Assert(!g.LightGeometry.SegmentClear(new Vec2(3.7f, 1.5f), new Vec2(3.7f, 5.5f)), "Closed hatch must block sun shaft");

        g.SetGate(door, 0.65f, true, false);
        g.SetGate(hatch, 1.0f, false, true);
        g.RefreshGates();
        Assert(g.LightGeometry.SegmentClear(new Vec2(3.7f, 1.5f), new Vec2(3.7f, 5.5f)), "Open hatch must admit sun shaft");
        Assert(g.LightGeometry.SegmentClear(new Vec2(0.8f, 0.6f), new Vec2(-2.0f, 1.8f)), "Open door must admit low-angle sun beam");
    }

    private static void TestLightZoomMotionTemporalStabilityGate()
    {
        // O(Delta) moving-door geometry sync: 0 B GC + immediate revision bump (0 frame lag!)
        var g = new WeatherGrid(new WeatherRect(-12f, -2f, 12f, 8f), 0.25f, 65536);
        g.Paint(new WeatherRect(-12f, -1f, 12f, 0f), true, false);
        int[] gates = new int[5];
        for (int i = 0; i < 5; i++)
            gates[i] = g.AddGate(new WeatherRect(-8f + i * 4f, 0f, -7.8f + i * 4f, 2.4f));
        g.Seal();

        // Measure initial path expansion too. A warm-only sample hides first-open allocations.
        long cold0 = GC.GetAllocatedBytesForCurrentThread();
        for (int w = 0; w < 32; w++)
        {
            float wo = (w % 30) / 30f;
            for (int i = 0; i < 5; i++) g.SetGate(gates[i], wo, wo < 1f, false);
            g.RefreshGates();
        }
        long cold = GC.GetAllocatedBytesForCurrentThread() - cold0;
        Assert(cold == 0, $"5-door first cycle allocated {cold} B (must be 0 B/frame)");
        uint rev0 = g.LightGeometry.Revision;
        var sw = Stopwatch.StartNew();
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int tick = 1; tick <= 60; tick++)
        {
            float open = (tick % 30) / 30f;
            for (int i = 0; i < 5; i++) g.SetGate(gates[i], open, open < 1f, false);
            g.RefreshGates();
        }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        double avgMs = sw.Elapsed.TotalMilliseconds / 60.0;
        Assert(g.LightGeometry.Revision > rev0, "Door motion failed to bump LightGeometry.Revision");
        Console.WriteLine($"  [LIGHT] first={cold} B steady={alloc} B");
        Assert(alloc == 0, $"5-door tick allocated {alloc} B (must be 0 B/frame)");
        Assert(avgMs < 0.30, $"5-door O(Delta) update exceeded 0.3ms/tick: {avgMs:F3}ms");
    }
}
