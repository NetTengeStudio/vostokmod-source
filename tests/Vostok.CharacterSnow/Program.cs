using System;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

internal static class CharacterSnowChecks
{
    private const float Dt = SnowJournal.Dt;
    private static int assertions;

    private static void Check(bool test, string reason)
    {
        ++assertions;
        if (!test) throw new InvalidOperationException(reason);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern WeatherConfig Config(XElement root);

    private static WeatherConfig Climate()
    {
        var root = XElement.Parse("""
            <Weather map="*" blendSeconds="10" warningSeconds="15">
              <Cycle latitude="-75" dayOfYear="120" minutesPerDay="60" startHour="15" season="Equinox"/>
              <Snow cellMetres=".125" marginMetres="12" depositionMetresPerSecond=".002" initialDepth=".4"
                    maximumDepth="3" transportPerSecond="2" windThreshold="5" carryDepth=".02" reposeSlope=".55"/>
              <Gameplay indoorTemperature="10" flightWindLimit="25" flightVisibility="100" blockedDoorDepth=".3" deepSnowDepth=".5"/>
              <Quality particles="250" maskWidth="64" maximumCells="160000"/>
              <Audio wind="Content/Weather/wind" gust="Content/Weather/gust" siren="Content/Weather/siren"
                     whistle="Content/Weather/whistle" windGain=".45" gustGain=".5" sirenGain=".2" whistleGain=".25"
                     indoorTransmission=".35" muffleBelowExposure=".3"/>
              <Schedule/>
            </Weather>
            """);
        var names = Enum.GetNames<WeatherRegime>();
        for (int i = 0; i < names.Length; ++i)
            root.Add(XElement.Parse($"""
                <Profile id="{names[i]}" temperature="-23" wind="12" direction="70" gustiness=".3"
                         snowfall=".65" drifting=".3" visibility="70" cloud=".8" humidity=".5" frost=".5"
                         pressure="890" minimum="120" maximum="200">
                    <To regime="{names[(i+1) % names.Length]}" weight="1"/>
                </Profile>
                """));
        return Config(root);
    }

    private static SnowField Build(float angle = 0, float depth = .4f, float density = 160, WeatherConfig climate = null)
    {
        float rise = MathF.Tan(angle * MathF.PI / 180) * 12;
        var grid = new WeatherGrid(new WeatherRect(-15, -12, 15, 13), .125f, 160000);
        grid.PaintConvex([new Vec2(-12, -rise - 1), new Vec2(12, rise - 1),
            new Vec2(12, rise), new Vec2(-12, -rise)], snowSurfaceId: 1);
        grid.Seal();
        var field = new SnowField(SnowTopology.Build(grid), climate);
        field.Initialize(depth, density);
        return field;
    }

    private static double Budget(SnowField f) => f.TotalMass + f.Flights.Mass + f.Flights.Exported - f.TotalSnowfallMass;

    private static int Center(SnowField f, float x = 0, float angle = 0) =>
        f.FindGround(new Vec2(x, x * MathF.Tan(angle * MathF.PI / 180)), .04f, .04f);

    private static void Compare(SnowField a, SnowField b)
    {
        Check(a.Pages == b.Pages, "page count");
        for (int p = 0; p < a.Pages; ++p)
            Check(a.CapturePage(p).AsSpan().SequenceEqual(b.CapturePage(p)), "authoritative page mismatch");
    }

    private static void Valid(SnowField f)
    {
        for (int i = 0; i < f.Count; ++i)
        {
            var layer = f.Strata(i);
            Check(f.HBack[i] >= f.HTread[i] && f.HTread[i] >= 0 && f.HBack[i] <= SnowField.MaxWireDepth &&
                layer.PowderMass >= 0 && layer.CrustMass >= 0 && layer.BaseMass >= 0 &&
                layer.Powder >= 0 && layer.Shell >= 0 && layer.Base >= 0 &&
                Math.Abs(layer.PowderMass + layer.CrustMass + layer.BaseMass - f.Mass(i)) < 1e-10 &&
                MathF.Abs(layer.Powder + layer.Shell + layer.Base - f.EffectivePerpDepth(i)) < .000001f &&
                f.Crust[i] >= 0 && f.Crust[i] <= 1, "bad strata");
        }
    }

    private static float Step(SnowField f, int i, float force, float slip = 0, bool predicted = false, float width = .11f)
    {
        ref readonly var n = ref f.Topology.Nodes[i];
        Vec2 p = new(n.X, n.GroundY + f.BearingDepth(i));
        Vec2 axis = new(.125f * n.NormalY, -.125f * n.NormalX);
        return f.StampFoot(p - axis, p + axis, width, force, new Vec2(slip, 0), Dt, predicted);
    }

    private static float Stand(float kg, float density, float width)
    {
        var field = Build(density: density);
        int i = Center(field);
        double start = Budget(field);
        float force = SnowLocomotion.Load(kg, 1, 0, 0) * .5f;
        for (int tick = 0; tick < 120; tick++) Step(field, i, force, width: width);
        float z = .4f - field.HTread[i];
        float spring = field.TreadDepth(i) - field.BearingDepth(i);
        for (int tick = 0; tick < 180; tick++) Step(field, i, force, width: width);
        Check(MathF.Abs(.4f - z - field.HTread[i]) < .002f, "static creep");
        for (int k = 0; k < 60; ++k) field.RecoverElastic(Dt);
        Check(spring > 0 && field.BearingDepth(i) == field.TreadDepth(i), "elastic recovery");
        Check(Math.Abs(Budget(field) - start) < 1e-8, "standing mass drift");
        Valid(field);
        return z;
    }

    private static void Material()
    {
        float light = Stand(65, 160, .11f), heavy = Stand(110, 160, .11f);
        float dense = Stand(110, 390, .11f), large = Stand(110, 160, .16f);
        Console.WriteLine($"Standing residual at 40 cm: 65 kg {light*100:F2} cm; 110 kg {heavy*100:F2} cm; packed {dense*100:F2} cm; wide {large*100:F2} cm");
        Check(heavy > light && light > dense && heavy > large, "load/area/density ordering");
        var f = Build();
        int i = Center(f);
        f.Crust[i] = 1;
        double start = Budget(f);
        var ice = f.Strata(i);
        Check(ice.Base > 0 && ice.Powder > 0 && ice.Shell > 0, "missing layer");
        var rest = new SnowIndentation(in ice, .4f, .11f, 24000, 0, Dt);
        var skid = new SnowIndentation(in ice, .4f, .11f, 24000, .18f, Dt);
        Check(rest.Shear == 0 && skid.Shear > 0 && skid.NextBond < rest.NextBond, "shear fracture");
        Check(skid.Shear <= 24000 * SnowMaterial.SurfaceFriction(ice.LaneDensity), "shear limit");
        for (int k = -60; k <= 60; ++k)
        {
            float v = k / 10f, jt = SnowLocomotion.Resist(1.7f, v, 2100, Dt);
            Check(v * jt <= 0 && MathF.Abs(jt) <= 1.7f * MathF.Abs(v), "positive work or reversal");
        }
        Check(ice.Extraction(.25f,.11f,.15f) > ice.Extraction(.25f,.11f,.03f), "extraction monotonicity");
        for (int k = 0; k < 15; ++k) Step(f, i, 940, 1.55f);
        float rim = 0;
        for (int k = i - 12; k <= i + 12; ++k) rim = MathF.Max(rim, f.HBack[k] - .4f);
        Check(f.Crust[i] < .05f && rim > .001f && Math.Abs(Budget(f) - start) < 1e-8, "broken crust or rim");
        var trail = f.Strata(i);
        var virgin = f.Strata(i + 30);
        float first = SnowLocomotion.Mobility(in virgin, .4f, .11f, 85, 2, false);
        float repeat = SnowLocomotion.Mobility(in trail, f.HTread[i], .11f, 85, 2, false);
        float crouch = SnowLocomotion.Mobility(in virgin, .4f, .11f, 85, 2, true);
        Check(first < repeat && crouch < first, "trail or crouch work");
        Console.WriteLine($"Rim {rim*1000:F1} mm; mobility fresh {first:F3}, trail {repeat:F3}, crouch {crouch:F3}");
        Valid(f);
    }

    private static void Phases()
    {
        SnowContacts.BootSupport b = default;
        Check(b.Sample(true, 0, .1f, Dt), "touchdown");
        for (int k = 0; k < 240; ++k)
            Check(!b.Sample(k % 5 != 3, 0, 2.5f, Dt), "seam / slip duplicate");
        b.Sample(false, .12f, 1, Dt);
        Check(b.Sample(true, -.01f, -.6f, Dt) && b.Contacts == 2, "swing");
        SnowContacts.LandingPulse landing = default;
        for (int k = 0; k < 30; ++k) landing.Sample(false, k / 6f, Dt, out _);
        int touchdowns = 0;
        float integral = 0;
        for (int k = 0; k < 120; ++k)
        {
            integral += Dt * landing.Sample(true, 5, Dt, out bool arrived) / SnowLocomotion.ArrestTime;
            if (arrived) ++touchdowns;
        }
        Check(touchdowns == 1 && MathF.Abs(integral - 5) < .00001f, "impact integral");
        var prone = Build();
        var fall = Build();
        int i = Center(prone);
        double initial = Budget(fall);
        for (int k = 0; k < 6; ++k)
        {
            prone.StampProne(new Vec2(0, prone.BearingDepth(i)), .24f, 3300, 0, .05f, Dt, false);
            fall.StampProne(new Vec2(0, fall.BearingDepth(i)), .24f, 3300, 1500, .05f, Dt, false);
        }
        Check(fall.HTread[i] < prone.HTread[i] && Math.Abs(Budget(fall) - initial) < 1e-8, "fall arrest");
        Check(Step(fall, i, 0) == 0 &&
            fall.StampFoot(new Vec2(0, 1.4f), new Vec2(.25f, 1.4f), .11f, 900, Vec2.Zero, Dt, false) == 0, "airborne imprint");
        Console.WriteLine($"Landing {touchdowns} pulse, integrated {integral:F3} m/s; torso drop {(.4f-fall.HTread[i])*100:F2} cm");
        Valid(fall);
    }

    private static void Slopes()
    {
        foreach (float grade in new float[] { -28.3f, -16.7f, 0, 16.7f, 28.3f })
        {
            var f = Build(grade);
            float slope = MathF.Tan(grade * MathF.PI / 180);
            double initial = Budget(f);
            float worst = 0;
            for (float x = -8.25f; x < 8.3f; x += .04f)
            {
                Check(SnowBearingProfile.TrySampleBearingAt(f, x, x * slope + .4f, out float y, out float ground, out float h), "missing bearing");
                worst = MathF.Max(worst, MathF.Abs(y - x * slope - .4f));
                Check(h >= .395f && MathF.Abs(ground - x * slope) < .003f, "slope support lost");
            }
            Check(worst < .003f, "unloaded lift");
            for (int t = 0; t < 180; ++t)
            {
                float x = -5 + .055f * t;
                int id = Center(f, x, grade);
                Step(f, id, 680, 1.1f);
                f.StepReposeSlumping();
                f.RecoverElastic(Dt);
            }
            Valid(f);
            Console.WriteLine($"Grade {grade:F1}° support max error {worst*1000:F4} mm; Δm={Budget(f) - initial:E2} kg/m");
            Check(Math.Abs(Budget(f) - initial) < 1e-7, "slope budget");
        }
    }

    private static void ClimateBudget()
    {
        foreach (int kind in new int[] { 0, 1, 2 })
        {
            var f = Build(climate: Climate());
            int i = Center(f);
            for (int k=0; k<10; ++k) Step(f, i, 690);
            float gap = f.HBack[i] - f.HTread[i];
            double start = Budget(f);
            var weather = new WeatherState { Temperature = -22, Wind = kind == 2 ? new Vec2(24,0) : default,
                Drifting = kind == 2 ? 1 : 0, Snowfall = kind == 1 ? 1 : 0 };
            for (int k = 0; k < 600; ++k)
            {
                f.StepWeather(weather, Dt);
                f.StepGravity(weather, Dt);
            }
            float next = f.HBack[i] - f.HTread[i];
            Console.WriteLine($"Weather {kind}: gap {gap*100:F2} -> {next*100:F2} cm; input {f.TotalSnowfallMass:F3}, Δm={Budget(f) - start:E2}");
            Check(kind == 0 ? MathF.Abs(gap - next) < .003f : next < gap - .002f, "infill vs persistence");
            Check(kind == 1 || f.TotalSnowfallMass == 0, "wind manufactured snow");
            Check(Math.Abs(Budget(f) - start) < 1e-6, "weather budget");
            Valid(f);
        }
    }

    private static void Storm()
    {
        foreach (float grade in new float[] { -28.3f, 28.3f })
        {
            var f = Build(grade);
            double start = Budget(f), worst = 0;
            float slope = MathF.Tan(grade * MathF.PI / 180);
            for (int tick = 0; tick < 360; ++tick)
            {
                var storm = new WeatherState { Temperature = -19, Wind = new Vec2(tick < 180 ? -20 : 20, 0), WindSpeed = 20,
                    Drifting = 1.15f, Snowfall = 1.35f, Humidity = .6f, Pressure = 980, Visibility = 100 };
                f.StepWeather(storm, Dt);
                f.StepGravity(storm, Dt);
                if (tick < 165 && tick % 21 < 16) Step(f, Center(f, -4 + tick * .045f, grade), 930, .5f);
                if (tick >= 165 && tick <= 210)
                {
                    float x = 3.45f - (tick - 165) * .04f;
                    f.StampProne(new Vec2(x, .17f + x * slope), .34f, 4100, tick == 165 ? 680 : 0, -1.7f, Dt, false);
                }
                worst = Math.Max(worst, Math.Abs(Budget(f) - start));
            }
            Console.WriteLine($"Storm {grade:F1}° ±20 m/s; max Δm={worst:E2}; exported={f.Flights.Exported:F3} kg/m");
            Check(worst < 1e-6 && f.TotalErodedMass > 0 && f.TotalSnowfallMass > 0, "blizzard budget");
            Valid(f);
        }
    }

    private static void Prediction()
    {
        var authority = Build();
        var client = new SnowField(authority.Topology);
        client.Initialize(.4f, 160);
        var clean = Build();
        int i = Center(authority);
        float max = 0;
        for (int k = 0; k < 12; ++k)
        {
            Step(authority, i + k / 2, 510, .85f);
            Step(client, i + k / 2, 510, .85f, true);
            for (int j = i-14; j <= i+14; ++j)
                max = MathF.Max(max, MathF.Abs(authority.HTread[j] - client.VisualTread(j)));
        }
        Compare(client, clean);
        Check(client.HasActivePrediction && max < .0001f, "local overlay divergence");
        client.Adopt(authority, true, 12);
        Compare(authority, client);
        Check(MathF.Abs(client.VisualTread(i) - authority.HTread[i]) < .0005f, "prediction doubled");
        Console.WriteLine($"Prediction worst tread error {max * 1000:F6} mm; checkpoint purity OK");
    }

    private static SnowField Dynamic(int hz)
    {
        const float grade = 16.7f;
        var f = Build(grade);
        double start = Budget(f);
        int tick = 0, phase = 0;
        for (int frame = 0; frame < 4 * hz; ++frame)
        {
            phase += 60;
            while (phase >= hz)
            {
                phase -= hz;
                float x = -4 + .032f * tick;
                int i = Center(f, x, grade);
                f.StepGravity(default, Dt);
                if (tick % 23 < 12) Step(f, i, 830, tick % 8 == 0 ? 1.4f : .45f);
                if (tick >= 150 && tick <= 158)
                    f.StampProne(new Vec2(x, f.GroundAt(i, x) + f.TreadDepth(i)), .24f, 4800, 1400, 1.8f, Dt, false);
                ++tick;
            }
        }
        Check(tick == 240 && Math.Abs(Budget(f) - start) < 1e-7, "tick count or drift");
        return f;
    }

    private static void Replay()
    {
        var baseline = Dynamic(60);
        foreach (int hz in new int[] { 30, 120, 144 }) Compare(baseline, Dynamic(hz));
        var config = Climate();
        var server = Build(16.7f, climate: config);
        var peer = Build(16.7f, climate: config);
        var weather = new WeatherDirector(config, 190);
        using var journal = new SnowJournal(server);
        ReadOnlySpan<byte> packet = default;
        for (int tick = 0; tick < SnowJournal.Interval; ++tick)
        {
            journal.Atmosphere(tick * (double)Dt, false);
            var input = SnowJournal.Sample(weather, journal.TickTime);
            server.StepWeather(input, Dt);
            journal.Gravity();
            server.StepGravity(input, Dt);
            float x = -.5f + tick * .055f;
            int id = Center(server, x, 16.7f);
            Step(server, id, 810, .6f);
            var sole = new Vec2(x, server.GroundAt(id, x) + server.TreadDepth(id));
            if (tick == 6) server.StampProne(sole, .24f, 4200, 1200, .4f, Dt, false);
            if (tick == 10)
            {
                SnowPayload payload = default;
                server.SweepFootCarry(sole - new Vec2(.04f, 0), sole - new Vec2(0, .04f), new Vec2(2.4f, -.3f), Dt, ref payload, false);
            }
            packet = journal.FinishView();
        }
        Check(packet.Length > 10, "missing journal");
        var cursor = new SnowJournal.Cursor();
        var reader = new WeatherDirector(config, 190);
        Check(!SnowJournal.Replay(peer, reader, packet, null, ref cursor, 5), "journal cursor");
        Check(SnowJournal.Replay(peer, reader, packet, null, ref cursor, 7), "journal split");
        Compare(server, peer);
        Console.WriteLine($"30/60/120/144 Hz fixed-tick schedules equal; 5+7 replay {packet.Length} bytes exactly equal");
    }

    private static void JournalBytes()
    {
        var f = Build();
        using var j = new SnowJournal(f);
        var expected = Convert.FromHexString("00000000000029400204020100000000CDCCCC3E000000BECDCCCC3E0000003ECDCCCC3E0000C03F0000803F0000403F8988883C000000000000003E");
        for (int tick = 0; tick < SnowJournal.Interval; ++tick)
        {
            j.Atmosphere(12.5 + tick * (double)Dt, tick is 1 or 10);
            j.Gravity();
            if (tick == 0)
            {
                Vec2 p = new(0, .4f);
                f.StampFootContinuous(p, p, new Vec2(-.125f, .4f), new Vec2(.125f, .4f),
                    1.5f, 1, .75f, Dt, false, 0, .125f);
            }
            var packet = j.FinishView();
            Check(tick < SnowJournal.Interval - 1 ? packet.IsEmpty : packet.SequenceEqual(expected), "journal wire bytes");
        }
        byte[] retained = null;
        for (int tick = 0; tick < SnowJournal.Interval; ++tick)
        {
            j.Atmosphere(3.5 + tick * (double)Dt, false);
            retained = j.Finish();
        }
        j.SyncPenetration(.47f);
        Check(retained.AsSpan().SequenceEqual(Convert.FromHexString("0000000000000C400000")), "retained packet");
    }

    private static void Hot()
    {
        var f = Build();
        int i = Center(f);
        long zero = GC.GetAllocatedBytesForCurrentThread();
        Step(f, i, 710, .35f);
        long first = GC.GetAllocatedBytesForCurrentThread() - zero;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 4096; ++k)
        {
            Step(f, i + k % 140 - 70, 800, .65f);
            f.StepReposeSlumping();
            f.RecoverElastic(Dt);
        }
        long steady = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"Contact allocations transition={first}, steady={steady} B / 4096");
        Check(first == 0 && steady == 0, "contact allocation");
        var tracked = Build();
        using var journal = new SnowJournal(tracked);
        int bytes = 0;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 120; ++k)
        {
            journal.Atmosphere(k * (double)Dt, false);
            journal.Gravity();
            Step(tracked, i + k % 80 - 40, 740, .85f);
            bytes += journal.FinishView().Length;
        }
        long recorded = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"Contact journal {bytes} bytes, 10 batches allocated {recorded} B");
        Check(recorded == 0 && bytes > 100, "contact journal allocation");
#if CLIENT
        SnowFootVisuals.Clear();
        for (int k = 0; k < 420; ++k) SnowFootVisuals.Emit(new SnowFootVisualEvent(new Vec2(k, 0), Vec2.UnitY, 1, 1, .3f, .2f, 1, 0));
        int seen = 0;
        while (SnowFootVisuals.TryDequeue(out var e)) { Check(e.X == 164 + seen, "ring order"); ++seen; }
        Check(seen == 256, "ring capacity");
#endif
    }

    private static void Main()
    {
        Material();
        Phases();
        Slopes();
        ClimateBudget();
        Storm();
        Prediction();
        Replay();
        JournalBytes();
        Hot();
        Console.WriteLine($"PASS {assertions} offline assertions");
    }
}
