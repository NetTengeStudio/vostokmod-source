using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;
using Vostok.Vehicles.Physics;

internal static class TruckFieldChecks
{
    private const float Radius = .596f, Width = .72f, Dt = 1f / 60;
    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    private static SnowField Field(float grade, float depth, WeatherConfig config = null)
    {
        float rise = MathF.Tan(grade * MathF.PI / 180) * 12;
        var grid = new WeatherGrid(new WeatherRect(-15, -12, 15, 13), .125f, 160000);
        grid.PaintConvex([new Vec2(-12, -rise - 1), new Vec2(12, rise - 1),
            new Vec2(12, rise), new Vec2(-12, -rise)], snowSurfaceId: 1);
        grid.Seal();
        var field = new SnowField(SnowTopology.Build(grid), config);
        field.Initialize(depth, 160);
        Check(field.Count > 200 && Mass(field) > 0, "test terrain missing");
        return field;
    }

    private static double Mass(SnowField field)
    {
        double mass = 0;
        for (int i = 0; i < field.Count; ++i)
        {
            mass += field.Mass(i);
            Check(field.Mass(i) >= 0 && field.HBack[i] >= field.HTread[i] && field.HTread[i] >= 0, "invalid field column");
        }
        return mass;
    }

    private static WheelSupport Stamp(SnowField field, float x, float grade, float speed, float slip, float force,
        bool predicted, out SnowPayload pickup)
    {
        float angle = grade * (MathF.PI / 180);
        Vec2 bed = new(x, x * MathF.Tan(angle));
        var normal = new Vec2(-MathF.Sin(angle), MathF.Cos(angle));
        Span<TyreColumn> columns = stackalloc TyreColumn[TyreColumn.Capacity];
        int n = field.ReadTyre(bed, Radius, predicted, columns);
        Check(n > 0, "no tyre profile");
        Span<WheelSpring> springs = stackalloc WheelSpring[1];
        springs[0] = new WheelSpring { Rest = .52f, Length = .1f, MaxTravel = .65f, Rate = 1e6f, Maximum = force,
            Support = 1, Width = Width, TravelX = speed, ColumnStart = 0, ColumnCount = n };
        Span<WheelSupport> result = stackalloc WheelSupport[1];
        WheelSupportSolver.Solve(springs, [0f], columns, result, Dt);
        WheelSupport contact = result[0];
        var load = new WheelSnowLoad(contact.HalfLength, Width, contact.SnowLoad, Dt, contact.Sinkage, slip,
            MathF.Abs(contact.Traction * slip) * Dt, speed * Dt, MathF.Abs(contact.Plowing * speed) * Dt,
            normal, normal.Y, ResolvedTyre: true, TyreRadius: Radius);
        SnowContacts.RollVehicleWheel(field, bed, in load, predicted, out pickup);
        return contact;
    }

    // The checkout has no weather XML/XSD assets. Construct synthetic test
    // weather directly through the validated production parameter reader.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern WeatherConfig Config(XElement root);

    private static WeatherConfig SyntheticWeather()
    {
        XElement settings = XElement.Parse("""
            <Weather map="*" blendSeconds="10" warningSeconds="15">
              <Cycle latitude="-75" dayOfYear="120" minutesPerDay="60" startHour="15" season="Equinox"/>
              <Snow cellMetres=".125" marginMetres="12" depositionMetresPerSecond=".00005" initialDepth=".4"
                    maximumDepth="3" transportPerSecond=".1" windThreshold="5" carryDepth=".02" reposeSlope=".55"/>
              <Gameplay indoorTemperature="10" flightWindLimit="25" flightVisibility="100" blockedDoorDepth=".3" deepSnowDepth=".5"/>
              <Quality particles="250" maskWidth="64" maximumCells="160000"/>
              <Audio wind="Content/Weather/wind" gust="Content/Weather/gust" siren="Content/Weather/siren"
                     whistle="Content/Weather/whistle" windGain=".45" gustGain=".5" sirenGain=".2" whistleGain=".25"
                     indoorTransmission=".35" muffleBelowExposure=".3"/>
              <Schedule/>
            </Weather>
            """);
        var regimes = Enum.GetNames<WeatherRegime>();
        for (int i = 0; i < regimes.Length; ++i)
            settings.Add(XElement.Parse($"""
                <Profile id="{regimes[i]}" temperature="-23" wind="7" direction="70" gustiness=".3"
                         snowfall=".65" drifting=".3" visibility="70" cloud=".8" humidity=".5" frost=".5"
                         pressure="890" minimum="120" maximum="200">
                    <To regime="{regimes[(i+1) % regimes.Length]}" weight="1"/>
                </Profile>
                """));
        return Config(settings);
    }

    private static void Journal(bool swept = false)
    {
        const float grade = 16.7f;
        WeatherConfig config = SyntheticWeather();
        var authority = Field(grade, .4f, config);
        var replica = Field(grade, .4f, config);
        var weather = new WeatherDirector(config, 1207);
        using var journal = new SnowJournal(authority);
        byte[] packet = null;
        var trails = new TyreTrail[3];
        Span<TyreColumn> window = stackalloc TyreColumn[TyreColumn.Capacity];
        for (int tick = 0; tick < SnowJournal.Interval; ++tick)
        {
            journal.Atmosphere(tick * (double)Dt, false);
            var atmosphere = SnowJournal.Sample(weather, journal.TickTime);
            authority.StepWeather(atmosphere, Dt, null);
            journal.Gravity();
            authority.StepGravity(atmosphere, Dt);
            for (int axle = 0; axle < 3; ++axle)
            {
                float x = 1f + tick / 15f - (axle == 0 ? 0f : axle == 1 ? 3.7f : 5.05f);
                if (!swept) Stamp(authority, x, grade, 4, .45f, axle == 0 ? 38000 : 28100, false, out _);
                else
                {
                    x = -.5f + tick * .38f - (axle == 0 ? 0f : axle == 1 ? 3.7f : 5.05f);
                    float angle = grade * (MathF.PI / 180);
                    var bed = new Vec2(x, x * MathF.Tan(angle));
                    int n = authority.ReadTyre(bed, Radius, false, window, out int center);
                    var load = new WheelSnowLoad(.14f, Width, axle == 0 ? 38000f : 28100f, Dt, .05f, .45f,
                        3f, .38f / MathF.Cos(angle), 7f, new(-MathF.Sin(angle), MathF.Cos(angle)), MathF.Cos(angle),
                        true, Radius);
                    authority.SweepSupportedTyre(bed, center, window[..n], .32f, in load, ref trails[axle], (uint)tick);
                }
            }
            packet = journal.Finish();
        }
        Check(packet != null && packet.Length > 10, "wheel journal missing");
        var cursor = new SnowJournal.Cursor();
        var reader = new WeatherDirector(config, 1207);
        Check(!SnowJournal.Replay(replica, reader, packet, null, ref cursor, 5), "journal budget");
        Check(SnowJournal.Replay(replica, reader, packet, null, ref cursor, 7), "journal completion");
        Check(authority.HTread.AsSpan().SequenceEqual(replica.HTread) &&
            authority.HBack.AsSpan().SequenceEqual(replica.HBack) &&
            authority.Density.AsSpan().SequenceEqual(replica.Density) &&
            authority.Crust.AsSpan().SequenceEqual(replica.Crust), "journal geometry, density or crust mismatch");
        for (int i = 0; i < authority.Count; ++i) Check(authority.Mass(i) == replica.Mass(i), "journal mass mismatch");
        Console.WriteLine($"SnowJournal ({(swept ? "swept" : "legacy")}): {packet.Length} bytes, 12 ticks, split replay 5+7, {authority.Count} columns exactly equal");
    }

    private static void Underbody()
    {
        float maxError = 0f;
        foreach (float grade in new float[] { 0f, 16.7f, -28.3f })
        {
            var field = Field(grade, .4f);
            var replica = Field(grade, .4f);
            var point = new Vec2(0, .27f);
            int center = field.FindGround(new Vec2(0, 0), .04f, .04f);
            // A crust over an existing shallow tread tests both nonzero bond
            // and the difference between running depth and displaced volume.
            field.SeedColumn(center, .4f, .36f, 160);
            replica.SeedColumn(center, .4f, .36f, 160);
            field.Crust[center] = replica.Crust[center] = .45f;
            double initial = Mass(field);
            float old = field.HBack[center];
            Check(!field.ReadBelly(new Vec2(0, .75f), false, out _), "false contact above snow");
            Check(field.ReadBelly(point, false, out var sample), "missing underbody contact");
            float reaction = sample.Reaction(1.2f, -.2f, 1f / 9600, Dt);
            Check(reaction > 0 && reaction <= 1.2f * sample.Yield && sample.Reaction(1.2f, 12, 1f / 9600, Dt) == 0,
                "underbody normal force outside yield or tensile on separation");
            float cut = replica.StampBelly(point, .35f, point.Y, 0f, Dt, true);
            Check(cut > 0 && replica.HBack[center] == old && Mass(replica) == initial &&
                replica.VisualBack(center) < old && replica.Crust[center] == .45f,
                "prediction mutated the real underbody contact");
            float prediction = replica.VisualBack(center);
            field.StampBelly(point, .35f, point.Y, 0f, Dt, false);
            Check(MathF.Abs(field.HBack[center] - prediction) < 1e-5f && Math.Abs(Mass(field) - initial) < 1e-6,
                "stationary underbody imprint or mass mismatch");
            bool actual = field.ReadBelly(point, false, out var actualSample);
            bool predicted = replica.ReadBelly(point, true, out var predictedSample);
            Check(actual && predicted, "lost underbody contact after compaction");
            float actualSupport = actualSample.Reaction(1.2f, 0f, 1f / 9600, Dt);
            float predictedSupport = predictedSample.Reaction(1.2f, 0f, 1f / 9600, Dt);
            float error = MathF.Abs(actualSupport - predictedSupport);
            maxError = MathF.Max(maxError, error);
            Check(error < 1f && MathF.Abs(actualSample.Density - predictedSample.Density) < .001f &&
                MathF.Abs(actualSample.Cohesion - predictedSample.Cohesion) < .001f,
                $"stationary underbody support after compaction differs: {actualSupport:F3} vs {predictedSupport:F3} N");
            var forward = new Vec2(.8f, .15f + .8f * MathF.Tan(grade * MathF.PI / 180));
            Check(field.StampBelly(forward, .35f, forward.Y, 4f, Dt, false) > 0 &&
                Math.Abs(Mass(field) - initial) < 1e-6, "moving underbody lost mass");
        }
        Console.WriteLine($"Underbody: 3 grades, yield, lift-off, moving mass ledger, post-compaction prediction error {maxError:G5} N");
    }

    private static void Steering()
    {
        var state = new VehicleSteeringState();
        state.ReconcileWheeled(MathF.PI - .04f, .20f, 0f, Dt, false);
        float previous = state.Heading;
        state.ReconcileWheeled(-MathF.PI + .04f, .22f, 0f, Dt, false);
        Check(state.Heading > previous && state.Heading - previous < .02f, "shortest correction across pi");
        state.ReconcileWheeled(-1.2f, -.3f, 0f, Dt, true);
        Check(MathF.Abs(state.Heading + 1.2f) < 1e-5f && state.YawRate < 0, "relocation resets local turn");
        Check(VehicleSteeringState.TurnTarget(-1.2f, -.25f) == -MathF.PI &&
            VehicleSteeringState.TurnTarget(-1.2f, .25f) == 0, "mid-turn seat change");
        Check(VehicleSteeringState.AvailableTurnRate(0, 9, 3) == 0 &&
            VehicleSteeringState.AvailableTurnRate(3, 9, 0) == 0 &&
            VehicleSteeringState.AvailableTurnRate(3, 9, .3f) <= .1001f, "steering requires travel and lateral grip");
    }

    private static void SweptSection()
    {
        const float h = .35f;
        var field = Field(0, .4f);
        TyreTrail trail = default;
        double start = field.TotalMass, carried = 0;
        void Hit(float x, uint tick, float travel)
        {
            var bed = new Vec2(x, 0);
            Span<TyreColumn> window = stackalloc TyreColumn[TyreColumn.Capacity];
            int n = field.ReadTyre(bed, Radius, false, window, out int center);
            const float force = 38000f;
            var load = new WheelSnowLoad(.14f, Width, force, Dt, .05f, 0, 0, travel, 0,
                Vec2.UnitY, 1, true, Radius);
            field.BeginContactStep(false);
            field.SweepSupportedTyre(bed, center, window[..n], h, in load, ref trail, tick);
            int queued = field.PendingStrips;
            field.SweepSupportedTyre(bed, center, window[..n], h, in load, ref trail, tick);
            Check(field.PendingStrips == queued, "same axle/native tick duplicated a load");
            carried += field.CommitContactStep().Mass;
        }
        float Depth(float x) => field.HTread[field.FindGround(new(x, 0), .1f, .1f)];
        // With isolated endpoint stamps the centre 40 cm of this section stays virgin.
        Hit(-.60f, 1, 1.20f);
        Check(Depth(0) > .399f, "initial endpoint already overlaps middle of section");
        Hit(.60f, 2, 1.20f);
        int traversed = 0;
        for (int i = 0; i < field.Count; ++i)
            if (field.Topology.Nodes[i].X is >= -.58f and <= .58f && MathF.Abs(field.Topology.Nodes[i].GroundY) < .02f)
            {
                Check(field.HTread[i] < .388f, $"unmarked column {i} on traversed section");
                ++traversed;
            }
        Check(traversed >= 28, "too few traversed columns");
        Hit(3.2f, 3, 0); // relocation: bounded section must not be joined
        Check(Depth(1.9f) > .399f, "teleport carved a connecting strip");
        Hit(4.4f, 5, 1.2f); // native tick 4 had no loaded contact
        Check(Depth(3.8f) > .399f, "airborne interval carved a connecting strip");
        float untouched = Depth(5.4f);
        for (uint t = 6; t < 26; t++) Hit(4.4f, t, 0);
        Check(Depth(5.4f) == untouched, "stationary contact advanced the trail");
        Check(Math.Abs(field.TotalMass + carried - start) < 1e-6, "swept load mass ledger");
        Console.WriteLine($"PASS authority swept tyre: {traversed} consecutive columns, teleport/lift/idle/duplicate excluded, mass error {field.TotalMass+carried-start:E1}");
    }

    private static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        SweptSection();
        if (Array.IndexOf(args, "--sweep") >= 0) return;
        foreach (float grade in new float[] { 0, 16.7f, -28.3f })
        {
            SnowField field = Field(grade, .4f);
            SnowField prediction = Field(grade, .4f);
            double initial = Mass(field), carried = 0;
            int center = field.FindGround(new Vec2(0, 0), .04f, .04f);
            float old = field.HTread[center];
            WheelSupport first = Stamp(prediction, 0, grade, 0, 0, 31392, true, out var pickup);
            Check(pickup.Mass == 0 && Mass(prediction) == initial && prediction.HTread[center] == old &&
                prediction.VisualTread(center) < old, "prediction must only alter the visual surface");
            first = Stamp(field, 0, grade, 0, 0, 31392, false, out pickup);
            carried += pickup.Mass;
            float compacted = field.HTread[center];
            Check(compacted < old && compacted > 0, "parked load must leave a physical imprint");
            float parity = 0;
            for (int tick = 0; tick < 120; ++tick)
            {
                var server = Stamp(field, 0, grade, 0, 0, 31392, false, out pickup);
                var client = Stamp(prediction, 0, grade, 0, 0, 31392, true, out _);
                carried += pickup.Mass;
                parity = MathF.Max(parity, MathF.Abs(server.Height - client.Height));
            }
            Check(parity < .001f && Mass(prediction) == initial, "predicted-vs-authoritative parked axle");
            float drift = MathF.Abs(field.HTread[center] - compacted);
            Check(drift < .001f, "unstable stationary rut");
            for (int tick = 0; tick < 90; ++tick)
            {
                float offset = -5f + tick / 15f;
                for (int axle = 0; axle < 3; ++axle)
                {
                    float x = offset - (axle == 0 ? 0f : axle == 1 ? 3.7f : 5.05f);
                    Stamp(field, x, grade, 4, .45f, axle == 0 ? 38000 : 28100, false, out pickup);
                    carried += pickup.Mass;
                }
            }
            double error = Mass(field) + carried - initial;
            Console.WriteLine($"grade={grade:F1}°, strips={field.Count}: parked sink={first.Sinkage:F5}m, drift={drift:G4}m, prediction={parity:G5}m, carried={carried:F4} kg/m, mass error={error:G5} kg/m");
            Check(carried > 0 && Math.Abs(error) < 1e-6, "tyre + bank mass ledger");
        }
        Underbody();
        Steering();
        Journal();
        Journal(swept: true);
        Console.WriteLine("PASS field");
    }
}
