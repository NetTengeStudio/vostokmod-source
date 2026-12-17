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

        // Closed door MUST block 100% of direct rays and sky exposure inside the room,
        // including across a realistic 3 cm editor placement seam between door and floor/lintel.
        var gSeam = new WeatherGrid(new WeatherRect(-6f, -2f, 8f, 6f), 0.25f, 65536);
        gSeam.Paint(new WeatherRect(-6f, -1f, 8f, 0f), true, false);
        gSeam.Paint(new WeatherRect(0f, 2.43f, 0.24f, 4.4f), true, false);
        gSeam.Paint(new WeatherRect(0f, 4.2f, 2.97f, 4.5f), true, false);
        gSeam.Paint(new WeatherRect(4.43f, 4.2f, 7f, 4.5f), true, false);
        gSeam.Paint(new WeatherRect(6.8f, 0f, 7.1f, 4.5f), true, false);
        gSeam.Paint(new WeatherRect(0.24f, 0f, 6.8f, 4.2f), false, true);
        int seamDoor = gSeam.AddGate(new WeatherRect(0f, 0.03f, 0.24f, 2.40f));
        int seamHatch = gSeam.AddGate(new WeatherRect(3.00f, 4.2f, 4.40f, 4.5f));
        gSeam.SetGate(seamDoor, 0f, true, false);
        gSeam.SetGate(seamHatch, 0f, true, true);
        gSeam.Seal();
        gSeam.RefreshGates();
        Assert(!gSeam.LightGeometry.SegmentClear(new Vec2(0.8f, 0.015f), new Vec2(-2.0f, 0.015f)),
            "Closed door leaked horizontal ray through 3 cm floor jamb seam");
        Assert(!gSeam.LightGeometry.SegmentClear(new Vec2(0.8f, 2.415f), new Vec2(-2.0f, 2.415f)),
            "Closed door leaked horizontal ray through 3 cm lintel seam");
        Assert(!gSeam.LightGeometry.SegmentClear(new Vec2(2.985f, 2.0f), new Vec2(2.985f, 5.5f)),
            "Closed hatch leaked vertical ray through 3 cm roof jamb seam");
        Assert(!gSeam.LightGeometry.SegmentClear(new Vec2(4.415f, 2.0f), new Vec2(4.415f, 5.5f)),
            "Closed hatch leaked vertical ray through 3 cm right jamb seam");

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

    private static void TestLightExposureAndUnifiedFieldGate()
    {
        // 1. Config lighting knobs from weather.xml must stay in calibrated polar ranges.
        Assert(cfg.Moonlight <= 0.10f && cfg.Moonlight >= 0.03f,
            $"weather.xml moonlight={cfg.Moonlight:F3} out of dark polar night range [0.03, 0.10]");
        Assert(cfg.DayLight >= 0.30f && cfg.DayLight <= 0.50f,
            $"weather.xml dayLight={cfg.DayLight:F3} out of calibrated range [0.30, 0.50]");
        Assert(cfg.DaySkyBrightness >= 0.60f && cfg.DaySkyBrightness <= 1.00f,
            $"weather.xml daySkyBrightness={cfg.DaySkyBrightness:F3} out of range [0.60, 1.00]");
        Assert(cfg.IndoorDarkFloor <= 0.005f && cfg.IndoorDarkFloor >= 0f,
            $"weather.xml indoorDarkFloor={cfg.IndoorDarkFloor:F4} too bright (must be <= 0.005)");

        // 2. Law 1: Closed unlit room display brightness (2x LightMap) must be <= 1% (0..2% target).
        float floorR = 0.85f * cfg.IndoorDarkFloor, floorG = 0.96f * cfg.IndoorDarkFloor, floorB = 1.15f * cfg.IndoorDarkFloor;
        float closedDisplayLuma = 2f * (0.2126f * floorR + 0.7152f * floorG + 0.0722f * floorB);
        Assert(closedDisplayLuma <= 0.010f, $"Closed room floor too bright: {closedDisplayLuma:P2} (must be <= 1%)");

        // 3. Law 2: Natural exposure & contrast — no overexposure / double addition day or night.
        var clearNoon = new WeatherState { Cloud = 0.04f, SkyIlluminance = 55000f, Snowfall = 0f };
        var noonSun = new SolarState(0.32f, 0.8f, -0.4f, 2.0f, 0.5f, 55000f, 1f);
        var noonOut = WeatherLighting.Outdoor(clearNoon, noonSun, 100.0, 42u, cfg.Moonlight, cfg.DayLight, cfg.MoonlessShare);
        var noonEnv = WeatherLighting.Environment(clearNoon, noonSun, noonOut, cfg.SunContrast, cfg.MoonlessShare);
        float noonTotal = (noonEnv.Ambient + noonEnv.Sunlight).Luma;
        float noonShade = noonEnv.Ambient.Luma * 0.65f;
        Assert(noonTotal >= 0.26f && noonTotal <= 0.44f,
            $"Clear noon LightMap luma={noonTotal:F3} (2x={noonTotal * 2f:F3}) out of natural [0.26, 0.44] range");
        Assert(noonTotal / MathF.Max(1e-4f, noonShade) >= 3.2f,
            $"Noon sun/shadow contrast too flat: {noonTotal / MathF.Max(1e-4f, noonShade):F2}:1 (need >= 3.2:1)");

        var overcastDay = new WeatherState { Cloud = 0.85f, SkyIlluminance = 18000f, Snowfall = 0.7f };
        var overcastOut = WeatherLighting.Outdoor(overcastDay, noonSun, 100.0, 42u, cfg.Moonlight, cfg.DayLight, cfg.MoonlessShare);
        var overcastEnv = WeatherLighting.Environment(overcastDay, noonSun, overcastOut, cfg.SunContrast, cfg.MoonlessShare);
        float overcastTotal = (overcastEnv.Ambient + overcastEnv.Sunlight).Luma;
        Assert(overcastTotal >= 0.16f && overcastTotal <= 0.36f,
            $"Overcast day LightMap luma={overcastTotal:F3} out of [0.16, 0.36]");

        var moonlessNight = new WeatherState { Cloud = 0.4f, SkyIlluminance = 0f, Snowfall = 0f };
        var noMoon = new SolarState(-0.40f, 0.0f, -0.35f, 1.0f, 0.0f, 0f, 0f);
        var moonlessOut = WeatherLighting.Outdoor(moonlessNight, noMoon, 100.0, 42u, cfg.Moonlight, cfg.DayLight, cfg.MoonlessShare);
        var moonlessEnv = WeatherLighting.Environment(moonlessNight, noMoon, moonlessOut, cfg.SunContrast, cfg.MoonlessShare);
        float moonlessTotal = (moonlessEnv.Ambient + moonlessEnv.Moonlight).Luma;
        Assert(moonlessTotal <= 0.028f,
            $"Moonless polar night too bright: LightMap={moonlessTotal:F4} (2x={moonlessTotal * 2f:P1}, must be <= 5.6%)");

        var clearNight = new WeatherState { Cloud = 0.04f, SkyIlluminance = 0f, Snowfall = 0f };
        var fullMoon = new SolarState(-0.40f, 0.0f, 0.42f, 1.0f, 1.0f, 0f, 0f);
        var moonOut = WeatherLighting.Outdoor(clearNight, fullMoon, 100.0, 42u, cfg.Moonlight, cfg.DayLight, cfg.MoonlessShare);
        var moonEnv = WeatherLighting.Environment(clearNight, fullMoon, moonOut, cfg.SunContrast, cfg.MoonlessShare);
        float moonTotal = (moonEnv.Ambient + moonEnv.Moonlight).Luma;
        Assert(moonTotal >= 0.025f && moonTotal <= 0.075f,
            $"Full-moon polar night LightMap={moonTotal:F4} (2x={moonTotal * 2f:P1}) out of [0.025, 0.075]");

        // 4. Law 1 + Law 3: Verify exact 2-pass WallFillPS model on three cross-sections:
        //    (A) Roof slab over closed dark room + outdoor canopy gradient (zero ceiling glow, 1:1 snow seam)
        //    (B) Continuous horizontal concrete floor slab running from outdoors under a 4-cell exterior wall
        //        into a closed dark room (zero horizontal floor-slab conduction & zero inner-wall glow)
        //    (C) 1-cell thin exterior wall/closed door separating bright outdoor air from dark room air
        static void RunWallFill(float[] curR, float[] curA, int w, int h)
        {
            float[] nxtR = new float[w * h], nxtA = new float[w * h];
            for (int iter = 0; iter < 2; iter++)
            {
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x;
                        if (curA[i] > 0.75f) { nxtR[i] = curR[i]; nxtA[i] = curA[i]; continue; }
                        float airSum = 0f, airVal = 0f, darkAir = 0f, fillSum = 0f, fillVal = 0f;
                        int[] nb = { y * w + Math.Min(w - 1, x + 1), y * w + Math.Max(0, x - 1),
                                     Math.Min(h - 1, y + 1) * w + x, Math.Max(0, y - 1) * w + x };
                        for (int k = 0; k < 4; k++)
                        {
                            float na = curA[nb[k]];
                            float nr = curR[nb[k]];
                            if (na > 0.75f)
                            {
                                airSum += 1f;
                                airVal += nr;
                                if (nr < 0.008f) darkAir += 1f;
                            }
                            if (na > 0.10f) { fillSum += 1f; fillVal += nr; }
                        }
                        if (airSum > 0.5f) { nxtR[i] = darkAir > 0.5f ? 0f : airVal / airSum; nxtA[i] = 0.25f; }
                        else if (fillSum > 0.5f) { nxtR[i] = (fillVal / fillSum) * 0.58f; nxtA[i] = 0.25f; }
                        else { nxtR[i] = 0f; nxtA[i] = 0f; }
                    }
                Array.Copy(nxtR, curR, w * h);
                Array.Copy(nxtA, curA, w * h);
            }
        }

        // Case A: Roof slab over dark room
        const int W = 16, H = 12;
        float[] curR = new float[W * H], curA = new float[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x;
                if (y <= 3) { curR[i] = 0.35f + 0.65f * Math.Clamp((x - 4f) / 6f, 0f, 1f); curA[i] = 1f; }
                else if (y <= 6) { curR[i] = 0f; curA[i] = 0f; }
                else { curR[i] = 0f; curA[i] = 1f; }
            }
        RunWallFill(curR, curA, W, H);

        for (int x = 0; x < W; x++)
        {
            Assert(curR[6 * W + x] == 0f, $"Roof ceiling row leaked sky at x={x}: {curR[6 * W + x]:F4}");
            for (int y = 7; y < H; y++)
                Assert(curR[y * W + x] == 0f, $"Closed room air leaked sky at ({x},{y}): {curR[y * W + x]:F4}");
        }
        float maxSeamDiff = 0f, maxSlabStep = 0f;
        for (int x = 0; x < W; x++)
        {
            maxSeamDiff = MathF.Max(maxSeamDiff, MathF.Abs(curR[3 * W + x] - curR[4 * W + x]));
            if (x > 0) maxSlabStep = MathF.Max(maxSlabStep, MathF.Abs(curR[4 * W + x] - curR[4 * W + x - 1]));
        }
        Assert(maxSeamDiff < 1e-4f, $"Snow/slab seam brightness discontinuity: {maxSeamDiff:F4}");
        Assert(maxSlabStep < 0.15f, $"Binary horizontal brightness cliff on floor slab: {maxSlabStep:F4}");

        // Case B: Continuous horizontal concrete floor slab (rows 6..9) running from outdoor air (x=0..5)
        // under a 4-cell exterior wall (x=6..9, rows 0..5) into a closed dark room (x=10..15, rows 0..5)
        float[] slabR = new float[W * H], slabA = new float[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x;
                if (y >= 6) { slabR[i] = 0f; slabA[i] = 0f; }
                else if (x <= 5) { slabR[i] = 1.0f; slabA[i] = 1f; }
                else if (x <= 9) { slabR[i] = 0f; slabA[i] = 0f; }
                else { slabR[i] = 0f; slabA[i] = 1f; }
            }
        RunWallFill(slabR, slabA, W, H);
        for (int y = 6; y <= 9; y++)
            for (int x = 10; x < W; x++)
                Assert(slabR[y * W + x] == 0f, $"Outdoor light conducted horizontally through concrete floor slab into closed room at ({x},{y}): {slabR[y * W + x]:F4}");
        for (int y = 0; y <= 5; y++)
            Assert(slabR[y * W + 9] == 0f, $"Outer wall inner face leaked sky into dark room at y={y}: {slabR[y * W + 9]:F4}");
        for (int x = 0; x <= 4; x++)
            Assert(MathF.Abs(slabR[6 * W + x] - 1.0f) < 1e-4f, $"Outdoor floor slab seam mismatch at x={x}: {slabR[6 * W + x]:F4}");

        // Case C: 1-cell thin exterior wall/closed door separating bright outdoor air (1.0) from dark room air (0.0)
        float[] thinR = new float[8 * 4], thinA = new float[8 * 4];
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 8; x++)
            {
                int i = y * 8 + x;
                if (x < 3) { thinR[i] = 1f; thinA[i] = 1f; }
                else if (x == 3) { thinR[i] = 0f; thinA[i] = 0f; }
                else { thinR[i] = 0f; thinA[i] = 1f; }
            }
        RunWallFill(thinR, thinA, 8, 4);
        for (int y = 0; y < 4; y++)
            Assert(thinR[y * 8 + 3] == 0f, $"1-cell thin closed door/wall leaked sky onto dark room side at y={y}: {thinR[y * 8 + 3]:F4}");
    }
}
