using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Vector2 = Microsoft.Xna.Framework.Vector2;
using VehiclesSurface = Vostok.Vehicles.Core.DeformableSurface;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;
using Vostok.Vehicles.Physics;

namespace VostokSnowVerify;

internal static partial class Program
{
    private static void TestTyreTransfer()
    {
        Assert(WheeledSnow.SlipRatio(3, 3) == 0 && WheeledSnow.SlipRatio(3, 0) == 1 &&
            WheeledSnow.SlipRatio(-3, 0) == -1 && WheeledSnow.SlipRatio(0, 0) == 0, "Slip sign or static singularity");
        ulong packet = 0x514239;
        for (int a = 0; a < 3; a++) packet = WheeledSnow.PackTread(packet, a, a - 1, a * .43f);
        Assert((packet & 0xffffffUL) == 0x514239, "Suspension overwritten");
        for (int a = 0; a < 3; a++)
            Assert(WheeledSnow.UnpackTread(packet, a, out float slip, out float load) && slip == a - 1 &&
                Math.Abs(load - a * .43f) < .004f, "Wheel state roundtrip");
        foreach (float sign in new float[] { -1, 1 })
        {
            var field = BuildFlatField(-5, 5, .48f, 135);
            double start = field.TotalMass;
            int center = field.FindCover(new(0, .18f), .6f);
            var replica = BuildFlatField(-5, 5, .48f, 135);
            using var tx = new SnowFieldReplication(field,true);
            using var rx = new SnowFieldReplication(replica,false);
            var cells = new TreadCell[TreadSnow.Cells];
            var releases = new TreadRelease[24];
            const float dt = 1f / 60f, radius = .596f;
            double returned = 0;
            float phase = 0, peak = 0, initial = 0;
            for (int k = 0; k < 360; ++k)
            {
                bool dig = k < 90;
                float speed = sign * (dig ? 3 : 6);
                SnowPayload take = default;
                if (dig)
                {
                    float bottom = MathF.Min(.18f, field.HTread[center]);
                    field.StampWheel(new(0,bottom), .32f,.38f,41000,0,speed,.21f,dt,false,false,out take,0,95,true);
                    if (k == 0) initial = field.HTread[center];
                    if (k % 6 == 5)
                    {
                        tx.Refresh(false);
                        foreach (int block in tx.Updated)
                            Assert(rx.ReadBlock(tx.WireBlock(block),out _,out _,true,false)==SnowFieldReplication.Outcome.Applied,
                                "Wheelspin delta rejected");
                        Assert(field.ComputeWireChecksum()==replica.ComputeWireChecksum(),"Dig or bank diverged from authority");
                    }
                }
                TreadSnow.Step(cells, releases, out int count, in take, out var overflow, phase, -speed*dt/radius,
                    dig ? .17f : 0, 135, 95, .35f, speed, speed, dig ? 0 : speed, radius, 1, dt);
                phase -= speed * dt / radius;
                returned += overflow.Mass;
                for (int j = 0; j < count; j++) returned += releases[j].Payload.Mass;
                peak = Math.Max(peak, TreadSnow.Load(cells, radius));
            }
            double onWheel = 0;
            foreach (var cell in cells) onWheel += cell.Mass;
            double delta = field.TotalMass + onWheel + returned - start;
            int behind = field.FindCover(new(-sign * .96f,.4f), .6f);
            float rut = field.HTread[center];
            Assert(field.SampleVehicleSurface(new(0,.01f),1,out var bed,sign), "No support after wheelspin");
            var snow = new VehiclesSurface(bed.Bottom,bed.Top,bed.Density,SnowMaterial.MaxDensity,bed.Crush,3,
                bed.Modulus,bed.Cohesion,bed.Friction,.04f,bed.Compaction,bed.AheadDepth);
            var spring = new WheelSpring(.14f,.38f,0,9.81f,160000f,16000f,.08f,160000f,.0003f,1,42000f);
            var escape = WheeledSnow.Support(in spring,radius,.38f,in snow,rut,dt,out _,out _,.8f);
            Assert(escape.Traction > escape.Rolling,"Lugs cannot regain traction at the bottom of a spin pit");
            Console.WriteLine($"  [SPIN] dir={sign} massDelta={delta:F6} kg/m rut={rut:F3} bank={field.HBack[behind]:F3} load={peak:F4}->{TreadSnow.Load(cells,radius):F4}");
            Assert(Math.Abs(delta) < .003, "Tyre lost dry mass");
            Assert(rut < initial - .025f && rut >= SnowTuning.MinResidualPad - .0001f && field.HBack[behind] > .49f,
                "Stalled wheel did not dig a bounded hole with a trailing bank");
            Assert(peak > .02f && TreadSnow.Load(cells,radius) < .01f, "No pickup or clean-deck shedding");
        }
    }

    private static void TestTyreResistanceAndReplication()
    {
        var server = BuildFlatField(-8, 16, .52f, 128);
        var client = BuildFlatField(-8, 16, .52f, 128);
        var spring = new WheelSpring(.12f,.39f,0,9.81f,115000f,14000f,.08f,160000f,.0004f,1,42000);
        using var tx = new SnowFieldReplication(server,true);
        using var rx = new SnowFieldReplication(client,false);
        double initial = server.TotalMass, carried = 0;
        float leading = 0, trailing = 0;
        float minCover = float.MaxValue, maxCover = 0;
        float[] lane = new float[3];
        const float dt = 1f/60f, r = .596f, width = .38f;
        float[] offsets = { 0, -3.32f, -4.64f };
        for (int tick=0; tick<270; ++tick)
        {
            for (int a=0; a<3; ++a)
            {
                float x = tick * dt * 3 + offsets[a];
                Assert(server.SampleVehicleSurface(new(x,.01f), 1, out var s, 3), "Missing snow");
                var soil = new VehiclesSurface(s.Bottom,s.Top,s.Density,SnowMaterial.MaxDensity,s.Crush,3,
                    s.Modulus,s.Cohesion,s.Friction,.04f,s.Compaction,s.AheadDepth);
                var contact = WheeledSnow.Support(in spring,r,width,in soil,soil.Depth,dt,out float height,out float load,.05f);
                if (tick>120)
                {
                    if (a==0) leading+=contact.Rolling;
                    if (a==2) trailing+=contact.Rolling;
                }
                float penetration=MathF.Max(.012f,contact.Sinkage);
                var stamp=new WheelSnowLoad(VehiclesSurface.HalfPatch(r,penetration),width,load,dt,penetration,.15f,4,
                    3*dt,contact.Plowing*3*dt,Vec2.UnitY,1,true);
                SnowContacts.RollVehicleWheel(server,new(x,height),in stamp,false,out var intake);
                carried+=intake.Mass;
                float cover = server.FrontHeightAtX(s.Support,x,false) - height;
                minCover = Math.Min(cover,minCover);
                maxCover = Math.Max(cover,maxCover);
                Assert(server.FrontMask[s.Support] > .5f && server.HTread[s.Support] >= .089f &&
                    server.HBack[s.Support] > server.HTread[s.Support], "Missing bearing pad or front mask");
                if (tick > 120) lane[a] += server.HTread[s.Support];
            }
        }
        double delta=server.TotalMass+carried-initial;
        Console.WriteLine($"  [ROLL] front={leading/149:F1} N rear={trailing/149:F1} N massDelta={delta:F6} kg/m");
        Console.WriteLine($"  [PASS1] 810 contacts, overlap={100*minCover:F2}..{100*maxCover:F2} cm, pad={lane[0]/149:F4}/{lane[1]/149:F4}/{lane[2]/149:F4} m");
        Assert(minCover >= .06f && maxCover <= .10f, "Foreground outside 6..10 cm");
        Assert(lane[0] > lane[1] && lane[1] > lane[2], "No progressive densification");
        Assert(leading > 1.5f*trailing && trailing>=0,"Leading resistance must exceed repeated rolling");
        Assert(Math.Abs(delta)<.01, "Lost mass in repeated axle passes");
        tx.Refresh(false);
        foreach(int block in tx.Updated)
            Assert(rx.ReadBlock(tx.WireBlock(block),out _,out _,true,false)==SnowFieldReplication.Outcome.Applied,"Rut block rejected");
        Assert(server.ComputeWireChecksum()==client.ComputeWireChecksum(), "Replicated rut differs");
        for(int i=1;i<server.Count-1;i++)
        {
            float peak=server.HBack[i];
            Assert(!(peak-server.HBack[i-1]>.04f && peak-server.HBack[i+1]>.04f &&
                peak-.5f*(server.HBack[i-1]+server.HBack[i+1])>.055f),"Isolated peak in wheel bank");
        }
    }

    // One longitudinal degree of freedom. Rotate gravity into road coordinates
    // and share the normal load equally so that only grade and snow vary.
    private static void TestTruckLaunch(string modRoot)
    {
        var truck = XDocument.Load(Path.Combine(modRoot, "Content", "Vehicles", "Data", "VehicleDefinitions.xml"))
            .Descendants("Vehicle").Single(x => (string)x.Attribute("prefab") == "bovc4310");
        var drive = DrivetrainSpec.FromXml(truck);
        var spec = new WheeledSpec(truck.Element("Wheeled"));
        float mass = (float)truck.Attribute("massKg");
        float r = drive.SprocketRadius, width = spec.ContactWidthMetres;
        const float dt = 1f / 60f;
        (float speed, float spin) RunLaunch(float depth, float density, float grade)
        {
            var field = BuildFlatField(-10, 25, depth, density);
            Vector2 gravity = Vector2.Normalize(new Vector2(-grade, -1)) * 9.81f;
            float normal = -gravity.Y * mass / 3;
            var spring = new WheelSpring(.16f, .29f, 0, -gravity.Y, 260000, 16000, .08f, 160000, 3 / mass, 1, normal);
            var state = new TrackedDriveState();
            Span<WheelContact> axles = stackalloc WheelContact[3];
            float speed = 0, travel = 0, spin = 0;
            for (int tick = 0; tick < 180; tick++)
            {
                for (int i = 0; i < axles.Length; ++i)
                {
                    float x = travel - (i == 0 ? 0 : i == 1 ? 3.32f : 4.64f);
                    Assert(field.SampleVehicleSurface(new(x, .01f), 1, out var s, 1), "No launch surface");
                    var soil = new VehiclesSurface(s.Bottom, s.Top, s.Density, SnowMaterial.MaxDensity, s.Crush, 3,
                        s.Modulus, s.Cohesion, s.Friction, .04f, s.Compaction, s.AheadDepth);
                    float ratio = MathF.Abs(WheeledSnow.SlipRatio(state.Wheels[i].Speed, speed));
                    var bed = WheeledSnow.Support(in spring, r, width, in soil, soil.Depth, dt, out float h, out float load, ratio);
                    axles[i] = new WheelContact { Point = new(x, h), Tangent = Vector2.UnitX, Normal = Vector2.UnitY,
                        Load = load, Grip = bed.Traction / load, GroundSpeed = speed, RadiusRatio = 1,
                        SnowDepth = soil.Depth, SnowSinkage = MathF.Max(.012f, bed.Sinkage),
                        SoilResistance = bed.Rolling, PlowResistance = bed.Plowing };
                }
                WheeledDrive.Step(ref state, in drive, spec, axles, 7, 1, 0, true, 1, 1, 1, mass, mass * 4,
                    new(speed, 0), 0, gravity, speed, dt);
                speed += gravity.X * dt;
                foreach (ref readonly var a in axles)
                {
                    speed += (a.Impulse + a.ResistanceImpulse) / mass;
                    spin = MathF.Max(spin, a.SlipRatio);
                    var stamp = new WheelSnowLoad(VehiclesSurface.HalfPatch(r, a.SnowSinkage), width, a.Load, dt,
                        a.SnowSinkage, a.SlipSpeed, a.ShearWork, a.Travel, a.PlowWork, Vec2.UnitY, 1, true);
                    SnowContacts.RollVehicleWheel(field, new(a.Point.X, a.Point.Y), in stamp, false, out _);
                }
                travel += speed * dt;
            }
            Console.WriteLine($"  [LAUNCH] H={depth:F2} m grade={grade:P0} vx(3s)={speed:F3} m/s peakSlip={spin:F3}");
            return (speed, spin);
        }
        var hard = RunLaunch(.10f, 510, 0);
        var loose = RunLaunch(.54f, 125, 0);
        var climb = RunLaunch(.54f, 125, .08f);
        Assert(hard.speed > loose.speed && loose.speed > climb.speed && climb.speed > 0, "No acceleration penalty in deep snow or uphill");
        Assert(hard.spin < loose.spin && loose.spin > .6f && climb.spin > .6f, "No rim overspeed on launch");
    }

    private static void TestWheelEmitter()
    {
        var pool = new SnowParticles();
        float residue = 0;
        WeatherState quiet = default;
        void Tick(float speed, float ratio)
        {
            pool.EmitWheel(new(0,1),.596f,new(1,0),new(0,1),.18f,.12f,ratio,speed,0,.4f,.35f,1f/60,1,ref residue);
            pool.Step(1f/60, in quiet, null);
        }
        for (int i=0; i<120; ++i) Tick(.5f,0);
        int slow = pool.Count;
        pool.Clear();
        for (int i=0; i<120; ++i) Tick(5,0);
        int fast = pool.Count;
        Assert(fast > slow*3 && fast>10, "No rolling powder at speed");
        foreach (int i in pool.Active)
            Assert(pool.At(i).Velocity.X < 0 && pool.At(i).Position.X < 0,"Forward discharge direction");
        pool.Clear();
        Tick(-4,-1);
        foreach (int i in pool.Active)
        {
            ref readonly var part = ref pool.At(i);
            Assert(part.Position.X > 0 && part.Velocity.X > 0 && part.Velocity.Y > 0,"Reverse discharge direction");
        }
        for (int i=0; i<200; ++i) Tick(4,1);
        Console.WriteLine($"  [SPRAY] slow={slow} fast={fast} spin={pool.Count}");
        Assert(pool.Count > fast && slow < 5, "No slip response");
        foreach (int i in pool.Active)
            Assert(pool.At(i).Radius <= .022f && pool.At(i).Kind != SnowParticles.Kind.Mist, "Oversized wheel particle");
        void Frame(int i)
        {
            for (int j=0; j<3; ++j)
            {
                uint key = (uint)(1 + (i % 40)*4 + j);
                pool.RegisterArch(key, new(0,1), .7f, default);
                pool.EmitWheel(new(0,1),.596f,new(1,0),new(0,1),.18f,.12f,1,4,0,.4f,.35f,1f/60,key,ref residue);
            }
            pool.Step(1f/60, in quiet, null);
        }
        for (int i=0;i<1200;i++) Frame(i);
        var ticks = new long[2400];
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i=0; i<ticks.Length; ++i)
        {
            long start = Stopwatch.GetTimestamp();
            Frame(i);
            ticks[i] = Stopwatch.GetTimestamp()-start;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread()-before;
        Array.Sort(ticks);
        double ms = 1000d / Stopwatch.Frequency;
        double sum=0; foreach(long time in ticks) sum+=time*ms;
        Console.WriteLine($"  [WHEEL POOL] N={ticks.Length} bytes={allocated} AvgMs={sum/ticks.Length:F5} P95Ms={ticks[2280]*ms:F5} MaxMs={ticks[^1]*ms:F5}");
        Assert(allocated == 0, "Wheel particle pool allocated during soak");
    }
}
