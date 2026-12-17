using System;
using System.Globalization;
using System.Xml.Linq;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Weather.Snow;

internal static partial class Program
{
    private const float Step = 1f / 60, G = 9.81f, Radius = .596f, Width = .72f;
    private static int checks;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        ++checks;
    }

    private static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Snow();
        Driving();
        TruckPose();
        Console.WriteLine($"PASS {checks} checks. Farseer assembly: {typeof(World).Assembly.GetName().Version}");
    }

    private static void Fill(Span<TyreColumn> columns, float depth, float density)
    {
        float length = 2 * Radius / columns.Length;
        for (int i = 0; i < columns.Length; ++i)
            columns[i] = new TyreColumn(i, (i + .5f) * length - Radius, length, depth, 0, Radius, density, 0, 0);
    }

    // Load-controlled platen with the actual circular tyre and column laws.
    private static WheelSupport Bearing(ReadOnlySpan<TyreColumn> columns, float force)
    {
        Span<WheelSpring> spring = stackalloc WheelSpring[1];
        spring[0] = new WheelSpring { Length = .1f, Rest = .5f, MaxTravel = .65f, BumpLength = .05f,
            Rate = 1e6f, Support = 1, Width = Width, TravelX = 1, Maximum = force,
            ColumnStart = 0, ColumnCount = columns.Length };
        Span<WheelSupport> result = stackalloc WheelSupport[1];
        WheelSupportSolver.Solve(spring, [0f], columns, result, Step);
        return result[0];
    }

    private static void Snow()
    {
        Span<TyreColumn> columns = stackalloc TyreColumn[31];
        const float axle = 9600 * G / 3;
        Fill(columns, .4f, 160);
        WheelSupport loose = Bearing(columns, axle);
        WheelSupport heavy = Bearing(columns, axle * 1.8f);
        Check(loose.Sinkage > 0 && loose.Sinkage < .4f && heavy.Sinkage > loose.Sinkage, "load increases sinkage");
        Check(MathF.Abs(SnowTyreMaterial.Reaction(columns, Width, loose.Height) - axle) < 1f, "pressure integral");
        double initial = 0, retained = 0, exported = 0;
        float permanent = 0;
        for (int i = 0; i < columns.Length; ++i)
        {
            TyreColumn c = columns[i];
            double mass = c.Depth * c.Length * c.Density;
            double outflow = SnowTyreMaterial.Cut(in c, c.Depth, loose.Height, Width, axle, 0, 0, 0,
                .024f, loose.HalfLength, mass, out float back, out float tread);
            Check(outflow >= 0 && outflow <= mass && tread >= 0 && back >= tread && back <= c.Depth, "bounded static compaction");
            float density = (float)((mass - outflow) / (.5f * (back + tread) * c.Length));
            float laneDensity = SnowTyreMaterial.LaneDensity(back, tread, density, tread);
            initial += mass;
            retained += .5 * (back + tread) * density * c.Length;
            exported += outflow;
            columns[i] = new TyreColumn(i, c.Offset, c.Length, tread, 0, Radius, laneDensity, 0, 0);
            permanent = MathF.Max(permanent, c.Depth - tread);
        }
        Check(Math.Abs(initial - retained - exported) < 1e-4, "cross-section mass budget");
        Check(permanent > 0 && permanent < loose.Sinkage, "elastic recovery leaves permanent rut");
        WheelSupport repeat = Bearing(columns, axle);
        Check(MathF.Abs(repeat.Height - loose.Height) < .001f, "stationary truck neither creeps nor lifts itself");
        Check(repeat.Rolling < loose.Rolling, "less permanent work on repeat pass");
        Fill(columns, .4f, 390f);
        WheelSupport dense = Bearing(columns, axle);
        Check(dense.Sinkage < loose.Sinkage, "dense snow is stronger");
        Fill(columns, .05f, 160);
        WheelSupport dust = Bearing(columns, axle);
        Check(dust.Sinkage > .001f && dust.Sinkage <= .05f, "no fixed 9 cm pad");
        Fill(columns, .004f, 160);
        WheelSupport bottom = Bearing(columns, axle);
        Check(bottom.Height == 0 && bottom.RoadLoad > 0 && bottom.SnowLoad > 0 &&
            MathF.Abs(bottom.Load - axle) < .01f, "hard bottom carries only residual load");
        WheelSupport airborne = Bearing(columns, 0);
        Check(airborne.Load == 0 && airborne.Sinkage == 0, "unloaded wheel");
        Fill(columns, .4f, 160);
        TyreColumn center = columns[columns.Length / 2];
        double centreMass = center.Length * center.Density * center.Depth;
        double churn = SnowTyreMaterial.Cut(in center, center.Depth, loose.Height, Width, axle, 1200, 140,
            .08f, .024f, loose.HalfLength, centreMass, out float churnBack, out float churnTread);
        Check(churn > 0 && churn < centreMass && churnBack >= churnTread &&
            churnTread < center.Depth - permanent, "slip work ejects material");
        Console.WriteLine($"snow m: 40cm rho160={loose.Sinkage:F5}, 1.8x load={heavy.Sinkage:F5}, rho390={dense.Sinkage:F5}, residual={permanent:F5}, 5cm={dust.Sinkage:F5}");
        Console.WriteLine($"4mm N: snow={bottom.SnowLoad:F1}, bed={bottom.RoadLoad:F1}; crush N: first={loose.Rolling:F2}, repeat={repeat.Rolling:F2}; mass error={initial-retained-exported:G5} kg/m");
    }

    private static readonly WheeledSpec Wheel = new(XElement.Parse(
        "<Wheeled contactWidthMetres='0.72' solverIterations='24' />"));
    private static readonly DrivetrainSpec Drive = DrivetrainSpec.FromXml(XElement.Parse(
        "<Truck maxdriveforce='62000' maxbrakeforce='85000' gear1='7.8' gear2='4.4' gear3='2.5' gear4='1.5' gear5='1' finaldrive='7.2' peaktorque='740' trackequivalentmass='720' engineinertia='2.8' maximumpowerwatts='180000' enginedrag='70'/>"), Radius);

    private sealed class Rig
    {
        private const float EmptyMass = 9600, EmptyInertia = 48000, Rest = .52f, Frequency = 1.55f;
        private static readonly float[] Stations = [-2.6f, 1.1f, 2.45f];
        private readonly World world = new(new Vector2(0, -G));
        private readonly Body body = new() { BodyType = BodyType.Dynamic };
        private readonly WheelSpring[] springs = new WheelSpring[3];
        private readonly WheelSupport[] support = new WheelSupport[3];
        private readonly float[] response = new float[9];
        private readonly Vector2 lane, normal;
        private readonly float friction;
        private TrackedDriveState state;
        internal float Speed => -Vector2.Dot(body.LinearVelocity, lane);
        internal float Height => Vector2.Dot(body.Position, normal);
        internal float Spin => body.AngularVelocity;
        internal float Front => support[0].Load;
        internal float Rear => support[1].Load + support[2].Load;
        internal float Weight => body.Mass * G;
        internal float WheelSpeed => state.BeltSpeed;
        internal float Com => body.LocalCenter.X;
        internal float Inertia => BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter);
        internal float DepthSpeed => state.DepthSpeed;
        internal int ContactCount { get; private set; }

        internal Rig(float payload = 0, float grade = 0, float grip = .75f, float speed = 0, float lift = 0)
        {
            friction = grip;
            float theta = grade * MathF.PI / 180;
            lane = new Vector2(MathF.Cos(theta), MathF.Sin(theta));
            normal = new Vector2(-lane.Y, lane.X);
            world.Add(body, false);
            var mass = new PlanarMass(EmptyMass, Vector2.Zero, EmptyInertia);
            mass.Add(payload, new Vector2(1.7f, .75f));
            Check(mass.Resolve(out float kg, out var center, out float inertia), "payload");
            body.Mass = kg; body.LocalCenter = center; body.Inertia = inertia;
            body.Position = normal * (1.45f + lift);
            body.Rotation = theta;
            body.LinearVelocity = -lane * speed;
            state.Reset();
            state.WheeledEmptyMass = EmptyMass;
            state.WheeledEmptyCenter = Vector2.Zero;
            state.WheelContacts = new WheelContact[3];
        }

        internal void Tick(float throttle = 0, float brake = 0, float projection = 1, float obstacle = 0)
        {
            const float omega = MathF.Tau * Frequency;
            const float sag = G / (omega * omega);
            Vector2 up = body.GetWorldVector(Vector2.UnitY);
            Span<WheelContact> contacts = state.WheelContacts;
            contacts.Clear();
            for (int i = 0; i < 3; ++i)
            {
                ref WheelSpring q = ref springs[i];
                float bias = i == 1 ? 1 : i == 2 ? -1 : 0;
                q = new WheelSpring { Rest = Rest + bias * state.BogieArticulation, MaxTravel = .8f,
                    BumpLength = .17f + bias * state.BogieArticulation, Width = Width };
                WheelSupportSolver.SetRates(ref q, state.WheeledEmptyMass * WheelSupportSolver.AxleShare(Stations, state.WheeledEmptyCenter.X, i),
                    body.Mass * WheelSupportSolver.AxleShare(Stations, body.LocalCenter.X, i), Frequency, 1, .6f, .78f, 3.5f, G, 4);
                var pose = new TruckAxleFrame(body.Position, up, new Vector2(Stations[i], Radius - 1.45f), projection,
                    Rest, sag, TruckAxleFrame.RockerOffset(i, state.BogieArticulation), Step);
                contacts[i].Axle = pose;
                contacts[i].Compression = pose.FreeCompression;
                Vector2 anchor = pose.Anchor;
                Vector2 p = default, n = default;
                float length = float.PositiveInfinity;
                Vector2 bump = i == 0 ? obstacle * normal : Vector2.Zero;
                if (!WheelSweep.Segment(anchor, up, Radius, 1, lane * 500 + bump, -lane * 500 + bump, ref length, ref p, ref n)) continue;
                q.Length = length; q.Support = Vector2.Dot(n, up);
                q.FreeVelocity = Vector2.Dot(body.GetLinearVelocityFromWorldPoint(p) + world.Gravity * Step, n) -
                    bias * state.BogieRate * q.Support;
                contacts[i] = new WheelContact { Axle = pose, Ground = p, Point = p, Arm = p - body.WorldCenter,
                    Normal = n, Tangent = -lane, RadiusRatio = 1, SurfaceVelocity = Vector2.Zero, SurfaceInverseMass = 0,
                    Compression = Rest - length, Grip = friction, Rolling = .016f, Surface = 0,
                    HalfPatch = 0, SnowDepth = 0, SnowCompaction = 0, SnowDensity = 0, SnowCohesion = 0,
                    SnowSinkage = 0, SnowForce = 0, SoilResistance = 0, PlowResistance = 0 };
            }
            for (int i = 0; i < 3; ++i)
            for (int j = 0; j < 3; ++j)
                response[i * 3 + j] = 1f / body.Mass + WheeledDrive.Cross(contacts[i].Arm, normal) *
                    WheeledDrive.Cross(contacts[j].Arm, normal) / Inertia;
            WheelSupportSolver.Solve(springs, response, default, support, Step);
            WheelSupportSolver.AdvanceRocker(support[1].Load * springs[1].Support, support[2].Load * springs[2].Support,
                Drive.TrackEquivalentMass * 2f / 3, springs[1].CompressionDamper + springs[2].CompressionDamper, .16f,
                Step, ref state.BogieArticulation, ref state.BogieRate);
            byte mask = 0;
            ContactCount = 0;
            for (int i = 0; i < 3; ++i)
                if ((contacts[i].Load = support[i].Load) > 0) { mask |= (byte)(1 << i); ++ContactCount; }
            WheeledDrive.Step(ref state, in Drive, Wheel, contacts, mask, throttle, brake, true, 1, 1,
                projection, body.Mass, Inertia, body.LinearVelocity, body.AngularVelocity, world.Gravity, Speed, Step);
            for (int i = 0; i < 3; ++i)
            {
                ref readonly WheelContact c = ref contacts[i];
                if (MathF.Abs(c.Impulse) > friction * c.Load * Step + .01f) throw new InvalidOperationException("friction bound");
                if (c.Load > 0)
                    body.ApplyForce(c.Normal * c.Load + c.Tangent * ((c.Impulse + c.ResistanceImpulse) / Step), c.Point);
            }
            world.Step(Step);
            if (!float.IsFinite(body.Rotation + body.Position.Y + Speed + WheelSpeed)) throw new InvalidOperationException("nonfinite");
        }

        internal void Run(int steps, float throttle = 0, float brake = 0)
        {
            for (int i = 0; i < steps; ++i) Tick(throttle, brake);
        }
    }

    private static void Driving()
    {
        var empty = new Rig();
        var loaded = new Rig(5400);
        empty.Run(360, brake: 1); loaded.Run(360, brake: 1);
        Console.WriteLine($"height m empty={empty.Height:F5}, loaded={loaded.Height:F5}, rear N empty={empty.Rear:F1}, loaded={loaded.Rear:F1}, loaded COM={loaded.Com:F3}m");
        Check(loaded.Com > empty.Com && loaded.Inertia > empty.Inertia, "mass centre and inertia move");
        Check(loaded.Height < empty.Height - .01f && loaded.Rear > empty.Rear, "cargo changes ride height and rear load");
        Check(MathF.Abs(loaded.Front + loaded.Rear - loaded.Weight) < .002f * loaded.Weight, "static load balance");
        float staticFront = empty.Front;
        // Average over the complete acceleration including both shifts;
        // the clutch is open during the last part of this interval.
        float accelLoad = 0;
        for (int i = 0; i < 180; ++i) { empty.Tick(1); accelLoad += empty.Front / 180; }
        loaded.Run(180, 1);
        float speed = empty.Speed, payloadSpeed = loaded.Speed;
        empty.Run(15, brake: 1);
        Console.WriteLine($"3s m/s empty={speed:F3}, loaded={payloadSpeed:F3}; front N rest={staticFront:F1} accel={accelLoad:F1} braking={empty.Front:F1}");
        Check(speed > 1 && payloadSpeed > 0 && payloadSpeed < speed, "engine and inertia");
        Check(accelLoad < .98f * staticFront && empty.Front > 1.1f * staticFront, "accel/brake load transfer");
        empty.Run(300, brake: 1);
        Check(MathF.Abs(empty.Speed) < .01f, "braking rest");
        var highGrip = new Rig(grip: .8f, speed: 8);
        var ice = new Rig(grip: .12f, speed: 8);
        highGrip.Run(60, brake: 1); ice.Run(60, brake: 1);
        Check(ice.Speed > highGrip.Speed + 2 && ice.Speed > MathF.Abs(ice.WheelSpeed), "locked tyre sliding on ice");
        var hill = new Rig(grade: 16.7f);
        hill.Run(360, brake: 1);
        Check(MathF.Abs(hill.Speed) < .02f, "parking on grade");
        var slide = new Rig(grade: 28.3f, grip: .15f);
        slide.Run(90, brake: 1);
        Check(slide.Speed > 1, "low adhesion cannot hold steep grade");
        var jump = new Rig(lift: 1);
        for (int i = 0; i < 12; ++i) jump.Tick(1, projection: .3f);
        Check(jump.ContactCount == 0 && jump.DepthSpeed == 0, "airborne no thrust");
        jump.Run(360, brake: 1);
        Check(jump.ContactCount == 3 && MathF.Abs(jump.Spin) < .005f, "landing settles");
        var bump = new Rig(speed: 4);
        for (int i = 0; i < 30; ++i) bump.Tick(obstacle: .13f * MathF.Sin(i * MathF.PI / 30));
        float peak = MathF.Abs(bump.Spin);
        bump.Run(360, brake: 1);
        Check(peak > .01f && MathF.Abs(bump.Spin) < .005f, "suspension absorbs bump");
        float AtRenderRate(int hz)
        {
            var r = new Rig();
            int accumulator = 0;
            for (int frame = 0; frame < 4 * hz; ++frame)
            {
                accumulator += 60;
                while (accumulator >= hz) { accumulator -= hz; r.Tick(1); }
            }
            return r.Speed;
        }
        float at30 = AtRenderRate(30), at60 = AtRenderRate(60), at144 = AtRenderRate(144);
        Check(at30 == at60 && at60 == at144, "identical fixed steps at 30/60/144 presentation Hz");
        var allocated = new Rig();
        allocated.Run(240, throttle: 1);
        long before = GC.GetAllocatedBytesForCurrentThread();
        allocated.Run(600, throttle: 1);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"m/s 30/60/144={at30:F4}/{at60:F4}/{at144:F4}; braking 8m/s after 1s hard={highGrip.Speed:F3} ice={ice.Speed:F3}; hills={hill.Speed:F4}/{slide.Speed:F4}; 600 warmed steps GC={bytes} B");
        Check(bytes == 0, "warmed Farseer dynamics loop allocates");
    }
}
