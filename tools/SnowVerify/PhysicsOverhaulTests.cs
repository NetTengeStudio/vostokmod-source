using System;
using System.Linq;
using System.Collections.Generic;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Collision.Shapes;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Net;
using Vostok.Weather;
using Vostok.Weather.Snow;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Core;

namespace VostokSnowVerify;

internal static partial class Program
{
    private static void TestBootSupport()
    {
        SnowContacts.BootSupport contact = default;
        Assert(!contact.Sample(0, .01f, 0, -.7f, false, true, false, true, false), "Airborne impact");
        Assert(!contact.Sample(0, .09f, 0, -.7f, true, true, false, true, false), "Impact above bearing");
        Assert(contact.Sample(.1f, .02f, .3f, -.4f, true, true, false, false, false), "First plant");
        for (int i = 0; i < 20; i++)
        {
            Assert(contact.Sample(.1f + i * .004f, .042f, .25f, .02f, true, true, false, false, false), "Stance chatter");
            Assert(contact.AnchorX == .1f, "Sliding print");
        }
        Assert(!contact.Sample(.19f, .02f, .1f, .4f, true, true, false, false, false), "Lift");
        Assert(!contact.Sample(.20f, .01f, .1f, -.1f, true, true, false, false, false), "Double print");
        Assert(!contact.Sample(.32f, .1f, 3f, .2f, true, true, true, false, false), "Swing");
        Assert(contact.Sample(.62f, .01f, .2f, -.2f, true, true, false, false, false) && contact.AnchorX == .62f, "Next plant");
    }

    private static void TestFootRearm()
    {
        foreach (int hz in new[] {30,60,120})
        {
            SnowContacts.BootSupport foot=default;
            bool Tick(float x, float y=.02f, bool floor=true, float vy=0)
            {
                foot.Sample(x,y,.16f,vy,floor,y<.07f,y>.09f,false,false,1f/hz);
                return foot.Stamp;
            }
            Assert(Tick(0) && foot.Phase==SnowContacts.BootPhase.Touchdown,"Missing touchdown");
            for (int i=0;i<hz;i++)
                Assert(!Tick(.01f*i/hz) && foot.Phase==SnowContacts.BootPhase.Planted,"Repeated stance");
            Assert(!Tick(.08f,.02f,false) && foot.Phase==SnowContacts.BootPhase.LiftOff,"No lift");
            for(int i=0;i<8;i++) Assert(!Tick(.5f),"Changing support rearmed a sliding boot");
            Assert(!Tick(.1f,.12f) && foot.Phase==SnowContacts.BootPhase.Airborne,"No swing");
            Assert(!Tick(.15f),"Minimum stride");
            Tick(.3f,.11f);
            Assert(Tick(.75f),"Full step suppressed");
            Tick(1.05f,.12f);
            Assert(!Tick(1.45f),"Cooldown ignored");
            for(int i=0;i<hz/2;i++) Tick(.75f,.2f,false,-1.8f);
            Assert(Tick(.75f) && foot.Prints==3 && foot.ImpactSpeed>=1.8f,"Vertical jump lost");
        }
    }

    private static void TestBootBursts()
    {
        var deck=BuildFlatField(-3,3,.50f,140);
        var weather=CalmCold();
        var particles=new SnowParticles();
        int Burst(float speed,float crust,byte type,out int dust)
        {
            particles.Clear();
            Vec2 centre=new(0,.5f);
            particles.EmitBootBurst(new SnowDepressionEvent(centre,Vec2.UnitY,.046f,speed,crust,crust,0,type));
            dust=0;
            foreach (int i in particles.Active)
            {
                ref readonly var particle=ref particles.At(i);
                Assert(Vec2.DistanceSquared(particle.Position,centre)<.0004f && particle.Velocity.Y>0,"Emission away from sole");
                if(particle.Kind==SnowParticles.Kind.BootDust) dust++;
                else Assert(particle.Radius is >=.010f and <=.025f,"Invalid grain radius");
            }
            int count=particles.BootParticles;
            for(int i=0;i<60;i++) particles.Step(1/60f,in weather,deck);
            Assert(particles.BootParticles==0,"Unsettled boot grains");
            return count;
        }
        int walk=Burst(.95f,0,0,out int powder);
        int run=Burst(3.9f,1,0,out int chips);
        int landing=Burst(0,0,1,out _);
        Assert(walk is >0 and <=5 && run>walk && landing>run && powder>0 && chips==0,"Impact response");
    }

    private static SnowPayload SweepTestBlade(SnowField field,double work,double room)
    {
        Vec2 target=new(0,.50f);
        int support=field.FindCover(target,.60f,false);
        return field.CutBlade(support,new(-.23f,.31f),new(.23f,.31f),target,.21f,.54f,room,ref work,out _);
    }

    private static void TestBladeLedger()
    {
        var field=BuildFlatField(-6,8,.50f,140);
        var weather=CalmCold();
        double start=field.TotalMass;
        var load=SweepTestBlade(field,200,VostokSnowShovel.MaxMassPerSpan);
        double removed=start-field.TotalMass;
        Assert(removed>1 && Math.Abs(removed-load.Mass)<.0001,"Removed mass differs from load");
        Assert(SweepTestBlade(field,200,30).Mass<.0001,"Repeated sweep excavated below the blade");
        double maxError=0;
        void Check()
        {
            double error=Math.Abs(field.TotalMass+load.Mass+field.Flights.Mass-start);
            maxError=Math.Max(maxError,error);
            Assert(error<.0005 && field.Flights.Exported==0,$"Mass mismatch {error:R} kg/m");
        }
        for(int i=0;i<16;i++)
        {
            Assert(ShovelExcavator.ReleasePortion(field.Flights,new(0,1.15f),Vec2.Normalize(new(1,.48f)),
                3.45f,77,i,16-i,ref load),"Release refused");
            Check();
        }
        Assert(load.Mass==0 && field.Flights.Count>0,"Blade still full");
        for(int i=0;i<180;i++) { field.StepGravity(in weather,1f/60f); Check(); }
        Assert(field.Flights.Count==0 && field.HBack.Max()>.51f,"Missing deposit");
        Console.WriteLine($"  [BLADE] removed={removed:F6} kg/m maxError={maxError:F9} kg/m");
    }

    private static void TestPreviewHandoff()
    {
        var visible = new SnowFlights();
        var authority = new SnowFlights();
        SnowPayload load = new() { Mass=4, Volume=.014 }, preview = load;
        var origin = new Vec2(.1f, 1.4f);
        var dir = Vec2.Normalize(new(1,.5f));
        var clean = new WireWriter();
        visible.SaveExact(clean);
        Assert(ShovelExcavator.ReleasePortion(visible,origin,dir,4,7,0,1,ref preview,preview:true), "No local fragment");
        Assert(visible.Count == 1 && visible.Mass == 0 && preview.Mass == 0, "Preview took ownership");
        var during = new WireWriter();
        visible.SaveExact(during);
        Assert(clean.Span.SequenceEqual(during.Span), "Preview leaked to checkpoint");
        visible.AdoptFrom(authority,true,0);
        Assert(visible.Count == 1, "Earlier empty replica cancelled throw");
        Assert(ShovelExcavator.ReleasePortion(authority,origin,dir,4,7,0,1,ref load), "Launch failed");
        visible.AdoptFrom(authority,true,.04f);
        Assert(visible.Count == 1 && visible.Mass == 4, "Duplicate or missing replica");
        Assert((visible.Position(visible.Active[0])-origin).LengthSquared()<1e-8f, "Jump on adoption");
        visible.AdoptFrom(authority,true,.04f);
        Assert(visible.Count == 1 && visible.Mass == 4, "Duplicate after replay");
        visible.AdoptFrom(new SnowFlights(),true,0);
        Assert(visible.Count == 0, "Fragment survived deposit");
    }

    private static void TestBladeLimits()
    {
        var powder=BuildFlatField(-3,3,.5f,125);
        var packed=BuildFlatField(-3,3,.5f,380);
        Array.Fill(packed.Crust,.94f);
        var chip=SweepTestBlade(packed,28,34);
        var load=SweepTestBlade(powder,28,34);
        Assert(chip.Volume>0 && chip.Volume<load.Volume,"Crust did not resist blade");
        var limited=SweepTestBlade(BuildFlatField(-3,3,.5f,125),200,.17);
        Assert(limited.Mass is >.169 and <=.17,"Capacity exceeded");
        for(int i=0;i<SnowFlights.Capacity;i++)
        {
            var filler=new SnowPayload {Mass=.18,Volume=.001};
            Assert(powder.Flights.LaunchClod(new(0,1),Vec2.UnitY,0,1,ref filler),"Failed to fill flight pool");
        }
        double retained=load.Mass;
        Assert(!ShovelExcavator.ReleasePortion(powder.Flights,new(0,1),Vec2.UnitY,3,111,0,1,ref load)
            && load.Mass==retained,"Saturated pool ate payload");
    }

    private static void TestLightLimits()
    {
        float previous=1;
        for(int i=0;i<=1500;i++)
        {
            float radius=i*.001f;
            float flux=WeatherLightHalos.Falloff(radius*radius);
            Assert(flux>=0 && flux<=previous && (radius<.95f || flux==0),"Light edge seam");
            previous=flux;
        }
        Assert(WeatherLightHalos.Falloff(0)==1 && WeatherLightHalos.Falloff(.94f*.94f)<1f/255,"Emitter boundary");
    }

    private static void TestBadSnowPacket()
    {
        var f = BuildFlatField(-4, 4, .48f, 155);
        using var rx = new SnowFieldReplication(f, publish:false);
        ulong before = f.ComputeWireChecksum();
        byte[] broken = { 0,0,0,0, 2,0,0,0, 1,0,0,0, 1, 3,0, 255,255,255 };
        Assert(rx.ReadBlock(broken, out _, out _) == SnowFieldReplication.Outcome.Invalid
            && rx.BlockRevision(0) == 0 && before == f.ComputeWireChecksum(), "Malformed block changed the field");
    }

    private static void TestRotorCloudSource()
    {
        var particles = new SnowParticles();
        particles.EmitRotorOutwash(Vec2.Zero, Vec2.UnitX, Vec2.UnitY, 6f, 10f, 0.85f, 0.2f, 0.05f);
        Assert(particles.HasRotorParticles && particles.Count >= 2, $"Expected symmetric rotor outwash particles, got {particles.Count}");
        int left = 0, right = 0;
        foreach (int id in particles.Active)
        {
            ref readonly var p = ref particles.At(id);
            if (p.Velocity.X < 0f) left++;
            else if (p.Velocity.X > 0f) right++;
        }
        Assert(left > 0 && right > 0, $"Rotor outwash must be symmetric left/right: left={left}, right={right}");
        var field = BuildFlatField(-20, 20, .38f, 140);
        var cold = CalmCold();
        particles.Step(.05f, in cold, field);
        Console.WriteLine($"  [ROTOR OUTWASH] count={particles.Count}, left={left}, right={right}");
    }

    private static void TestRotorEntrainment()
    {
        const float radius = 4f;
        var calm = CalmCold();
        calm.Wind = default;
        calm.WindSpeed = 0;
        var wakes = new List<WeatherRect>();
        void SetRotor(float height)
        {
            var source = new RotorWashField.Source { Id = 7, Position = Vector2.Zero, Radius = ConvertUnits.ToSimUnits(100 * radius),
                Height = ConvertUnits.ToSimUnits(100 * height), Wake = 24 };
            wakes.Clear();
            RotorWashField.CopyWakeBounds(new[] {source}, wakes, Vector2.Zero, 100);
        }
        SetRotor(12);
        Assert(wakes.Count == 0, "A high rotor still enables surface scouring at 12 m AGL");
        SetRotor(5);
        Assert(wakes.Count == 1 && wakes[0].Right >= radius && wakes[0].Right <= 1.8f * radius, "Wake footprint exceeds the perimeter vortex");
        var field = BuildFlatField(-13, 13, .18f, 125, leftWall: true);
        field.ExternalWind = static p => new(MathF.CopySign(29, p.X), -4);
        for (int i = 0; i < field.Count; i++)
            field.Crust[i] = MathF.Abs(field.Topology.Nodes[i].X) < .5f ? .92f : 0;
        int inner = field.FindGround(new(2, .1f), .5f, 1), ice = field.FindGround(new(0, .1f), .5f, 1);
        double initial = field.TotalMass;
        for (int tick = 0; tick < 1200; tick++) field.StepWeather(in calm, .05f, wakes);
        float exposed = field.HBack[inner], crust = field.HBack[ice], bank = 0;
        int spikes = 0;
        for (int i = 1; i < field.Count - 1; i++)
        {
            if (MathF.Abs(field.Topology.Nodes[i].X) >= radius) bank = MathF.Max(bank, field.HBack[i] - .18f);
            if (field.HBack[i] - Math.Max(field.HBack[i-1],field.HBack[i+1]) > .02f &&
                field.HBack[i] - .5f * (field.HBack[i-1]+field.HBack[i+1]) > .035f) spikes++;
        }
        double drift = field.TotalMass + field.Flights.Mass + field.Flights.Exported - initial;
        Console.WriteLine($"  [ROTOR] loose remaining {exposed:F4} m, crust {crust:F4} m, berm {bank:F4} m, mass delta {drift:F5} kg, spikes={spikes}");
        Assert(exposed < .025f && crust >= .175f && bank > .025f && Math.Abs(drift) < .001 && spikes == 0, "Scour did not expose the deck while preserving crust, perimeter and mass");

        var wallField = BuildFlatField(-2.7f, 13f, .18f, 125f, leftWall: true);
        wallField.ExternalWind = field.ExternalWind;
        double wallMass = wallField.TotalMass;
        for (int tick = 0; tick < 1200; tick++) wallField.StepWeather(in calm, .05f, wakes);
        double wallDrift = wallField.TotalMass + wallField.Flights.Mass + wallField.Flights.Exported - wallMass;
        int wallSpikes = 0;
        foreach (var chain in wallField.Topology.Chains)
            for (int k = 1; k + 1 < chain.NodeCount; k++)
            {
                int idx = chain.NodeStart + k;
                float y = wallField.Topology.Nodes[idx].GroundY + wallField.Depth(idx);
                float left = wallField.Topology.Nodes[idx-1].GroundY + wallField.Depth(idx-1);
                float right = wallField.Topology.Nodes[idx+1].GroundY + wallField.Depth(idx+1);
                if (y - Math.Max(left,right) > .04f && y - .5f*(left+right) > .055f) wallSpikes++;
            }
        Console.WriteLine($"  [ROTOR WALL] delta={wallDrift:F5}kg spikes={wallSpikes}");
        Assert(Math.Abs(wallDrift) < .001 && wallSpikes == 0, "Wake intersects retaining wall: mass or crest failure");
    }

    private static void TestTransport()
    {
        var f=BuildFlatField(-9,9,.42f,136); var calm=CalmCold(); calm.Wind=default; calm.WindSpeed=0;
        var wakes=new[]{new WeatherRect(-4,-1,4,3)};
        f.ExternalWind=static p=>new(MathF.CopySign(24,p.X),-4);
        for(int i=0;i<f.Count;i++){ f.Stain[i]=.26f; if(MathF.Abs(f.Topology.Nodes[i].X)<.8f)f.HTread[i]-=.10f; }
        double start=f.TotalMass;
        float left=0,right=0,rise=0; int spikes=0; float[] prev=new float[f.Count];
        for(int i=0;i<f.Count;i++)prev[i]=SnowBearingProfile.RawBearingThickness(f.Depth(i),f.TreadDepth(i),f.ActiveCompaction[i]);
        for(int t=0;t<120;t++)
        {
            f.StepWeather(in calm,.05f,wakes);
            for(int i=1;i<f.Count-1;i++)
            {
                float y=f.Depth(i),a=f.Depth(i-1),b=f.Depth(i+1),x=f.Topology.Nodes[i].X;
                if(y-Math.Max(a,b)>.02f && y-(a+b)*.5f>.035f)spikes++;
                float bearing=SnowBearingProfile.RawBearingThickness(y,f.TreadDepth(i),f.ActiveCompaction[i]);
                rise=MathF.Max(rise,bearing-prev[i]); prev[i]=bearing;
                if(x < -4) left=MathF.Max(left,y-.42f); if(x>4) right=MathF.Max(right,y-.42f);
            }
        }
        double drift=f.TotalMass+f.Flights.Mass+f.Flights.Exported-start;
        Assert(left>.02f && right>.02f && spikes==0 && rise<=.002001f && Math.Abs(drift)<.003 && f.TotalSnowfallMass==0,
            $"Wake banks={left:F4}/{right:F4} mass={drift:F5} spikes={spikes} bearing rise={rise:F6}");
        f.StepWeather(in calm,.05f); Assert(f.Airborne.All(a=>a==0),"Stale powder in calm");
        var full=BuildFlatField(-9,9,3f,136); full.ExternalWind=static p=>new(24,0);
        var spot=new[]{new WeatherRect(0,-1,.08f,4)}; var snapshot=(float[])full.HBack.Clone();
        for(int t=0;t<40;t++)full.StepWeather(in calm,.05f,spot);
        Assert(full.TotalErodedMass==0 && full.HBack.SequenceEqual(snapshot),"Full receiver debited donor");
        Console.WriteLine($"  [MATERIAL] dry mass delta={drift:F6}kg; banks={left*100:F2}/{right*100:F2}cm; snow_spike_count={spikes}; BearingDeltaAtSameX={rise*1000:F3}mm");
    }

    private static void TestWeatherSlice()
    {
        var field = BuildFlatField(0, 600, .42f, 130);
        var wind = CalmCold();
        wind.Wind = new Vec2(20, 0);
        wind.WindSpeed = 20;
        field.StepWeather(in wind, 1f / 60);
        int first = field.Airborne.Count(v => v > 0);
        Assert(first > 0 && first <= 600, $"First weather slice touched {first} of {field.Count} nodes");
        for (int k = 0; k < 120; k++)
        {
            wind.Wind = new Vec2(k % 2 == 0 ? -20 : 20, 0);
            field.StepWeather(in wind, 1f / 60);
        }
        Assert(field.Airborne[field.Count * 9 / 10] > 0, "Changing wind starved the far deck");
        Console.WriteLine($"  [SLICE] first active columns {first}/{field.Count}, far deck visited");
    }

    private static void TestMaterialRest()
    {
        float powder = SnowField.CohesiveWallSlope(105, 0, .04f, .55f, .4f);
        float packed = SnowField.CohesiveWallSlope(180, 0, .07f, .55f, 1.1f);
        float crust = SnowField.CohesiveWallSlope(105, .6f, .07f, .55f, 1.1f);
        Assert(powder >= .85f && powder <= 1.05f && packed >= 1.73f && crust >= 1.73f,
            $"Material yield tangents powder={powder:F3} packed={packed:F3} crust={crust:F3}");
        var f=BuildFlatField(-3,3,.44f,125); var cold=CalmCold();
        var load=new SnowPayload{Mass=22,Volume=22.0/125}; double before=f.TotalMass;
        f.DepositPayload(new(0,.45f),.55f,ref load);
        float peak=f.HBack.Max(); for(int t=0;t<240;t++)f.StepGravity(in cold,1f/60);
        float settled=f.HBack.Max(); long transfers=f.SlumpTransfers;
        for(int t=0;t<180;t++)f.StepGravity(in cold,1f/60);
        Assert(peak>settled+.0006f && transfers==f.SlumpTransfers && Math.Abs(f.TotalMass+load.Mass-before-22)<.002,"Loose mound failed to settle and arrest");
        var dense=BuildFlatField(-3,3,.44f,315); Array.Fill(dense.Crust,.8f);
        int center=dense.FindCover(new(0,.39f),.4f);
        float virgin=SnowContacts.TrailSpeedScale(dense.TreadDepth(center),dense.CompactionAt(center));
        dense.StampProne(new(0,.38f),.33f,1800,800,0,1f/60,false);
        float print=dense.TreadDepth(center),rim=dense.HBack.Max();
        for(int t=0;t<181;t++)dense.StepGravity(in cold,1f/60);
        float trail=SnowContacts.TrailSpeedScale(dense.TreadDepth(center),dense.CompactionAt(center));
        Assert(print<.435f && rim>.44f && MathF.Abs(dense.TreadDepth(center)-print)<.001f && MathF.Abs(dense.HBack.Max()-rim)<.001f && trail>virgin,"Dense/crust footprint or shoulder lost / trail did not help");
        Console.WriteLine($"  [MATERIAL] loose crest {peak:F4}->{settled:F4}m then 180 ticks at rest; compact trail {virgin:F3}->{trail:F3}; rim={(rim-.44f)*1000:F2}mm");
    }
    private static void TestMovingFixture()
    {
        var world = new World(new Vector2(0, -9.81f));
        var bed = world.CreateBody(Vector2.Zero, 0, BodyType.Static);
        Vec2[] pts = [new(0,.4f),new(1,.4f),new(2,.4f)];
        Vec2[] prev = [new(-1,.4f)], next = [new(3,.4f)];
        int[] starts = [0], counts = [3]; bool[] oneWay = [false];
        var fixtures = new List<Fixture>();
        SnowContacts.BuildBearingFixtures(bed, pts, starts, counts, oneWay, prev, next, 1, null, 100, fixtures);
        var fix = fixtures.Single(); var chain = (ChainShape)fix.Shape;
        float scale = ConvertUnits.ToSimUnits(100f);
        var foot = world.CreateBody(new Vector2(.6f,.65f)*scale,0,BodyType.Dynamic);
        foot.CreateFixture(new CircleShape(.13f*scale, 1), Barotrauma.Physics.CollisionCharacter, Barotrauma.Physics.CollisionWall);
        for(int i=0;i<100;i++) world.Step(1f/60);
        var original = foot.ContactList?.Contact;
        Assert(original?.IsTouching == true, "Control capsule failed to land");
        var history = new SnowBearingHistory();
        var applied = new Vec2[pts.Length]; float[] ground = [0f,0f,0f], visible = [1f,1f,1f];
        history.Remember(pts,ground,starts,counts);
        bool Update(out bool pending)
        {
            pts.CopyTo(applied,0);
            pending = history.Limit(applied,ground,starts,counts,1,visible);
            Vec2[] pg=[new(prev[0].X,applied[0].Y)], ng=[new(next[0].X,applied[^1].Y)];
            bool ok = SnowContacts.TryUpdateAppliedFixtures(bed,fixtures,applied,starts,counts,oneWay,pg,ng,1,100,Vector2.Zero,false);
            if(ok) history.Remember(applied,ground,starts,counts);
            return ok;
        }
        float Ray()
        {
            float hit = float.NaN;
            world.RayCast((f,p,n,frac) => {if(f!=fix)return -1;hit=p.Y/scale;return frac;},new Vector2(.6f,1)*scale,new Vector2(.6f,0)*scale,Barotrauma.Physics.CollisionWall);
            return hit;
        }
        foreach(float target in new[]{.411f,.391f})
        {
            for (int i=0;i<pts.Length;i++) pts[i]=new(i,target);
            prev[0]=new(-1,target); next[0]=new(3,target);
            bool pending; int steps=0;
            do {
                float old=Ray(); Assert(Update(out pending), "Compatible partition rejected");
                float y=Ray(); Assert(MathF.Abs(y - Math.Clamp(target,old-SnowBearingHistory.MaxDrop,old+SnowBearingHistory.MaxRise))<.00002f,"Raycast stale or displacement not bounded");
                Assert(MathF.Abs(chain.PrevVertex.Y/scale-y)<.00002f && MathF.Abs(chain.NextVertex.Y/scale-y)<.00002f,"Ghost step does not join the neighbor");
                world.Step(1f/60); Assert(foot.ContactList?.Contact==original && bed.FixtureList[0]==fix,"Fixture/contact replaced on height change");
                Assert(++steps<16,"Bounded surface failed to converge");
            } while(pending);
            Assert(MathF.Abs(Ray()-target)<.00045f,"Bearing failed to reach new surface");
        }
        oneWay[0]=true; Assert(!Update(out _),"One-way change reused old fixture metadata"); oneWay[0]=false;
        counts[0]=2; Assert(!Update(out _),"Partition changed without rebuilding"); counts[0]=3;
        pts[1]=new(1.04f,.391f); Assert(!Update(out _),"Shifted child indices reused");
    }
    private static void TestVisibleSeam()
    {
        var field=BuildFlatField(0,190,.40f);
        using var atlas=new SnowProfileAtlas(null); atlas.Bind(field.Topology); atlas.SyncFromField(field);
        var ch=field.Topology.Chains.Single(); int n=ch.NodeStart+SnowProfileAtlas.MaxNodesPerRow;
        float x=field.Topology.Nodes[n].X; var near=new WeatherRect(x-4,-1,x+4,3);
        ulong far=field.SurfaceStamp(140,150); long packed=atlas.PackedColumns;
        field.StampProne(new(x,.34f),.31f,1500,600,0,1f/60,true);
        float pred=field.VisualTread(n);
        Assert(pred < .39f && field.SurfaceStamp(140,150)==far,"Prediction dirtied an unrelated support chunk");
        atlas.SyncFromField(field,near);
        int col0=SnowProfileAtlas.PadTexels+SnowProfileAtlas.MaxNodesPerRow, col1=2*SnowProfileAtlas.AtlasWidth+SnowProfileAtlas.PadTexels;
        Assert(MathF.Abs(atlas.CpuAtlasData[col0].ToVector4().Y-pred)<.0003f && atlas.CpuAtlasData[col0].PackedValue==atlas.CpuAtlasData[col1].PackedValue,"First visible frame missing seam neighbor");
        long delta=atlas.PackedColumns-packed;
        Assert(delta<160,"Contact repacked whole rows: "+delta);
        ushort Q(float v)=>(ushort)MathF.Round(v*65535/SnowField.MaxWireDepth);
        field.ApplyAuthoritativeNode6(n,Q(.4f),Q(.4f),0,0);
        field.ApplyAuthoritativeNode6(n,Q(.4f),Q((pred+.4f)*.5f),16,0);
        Assert(MathF.Abs(field.VisualTread(n)-pred)<.0002f && field.HTread[n]>pred+.004f,"Late or partial reply popped prediction");
        field.ApplyAuthoritativeNode6(n,Q(.4f),Q(pred),38,0);
        Assert(MathF.Abs(field.PredDeltaTread[n])<.00015f,"Matching reply retained prediction");
        long allocated=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<180;i++){field.StepClientPredictionDecay(1f/60); atlas.SyncFromField(field,near);}
        allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;
        Assert(allocated==0,"Steady profile allocated "+allocated); Console.WriteLine($"  [LOCAL] changed columns={delta}, delay=0 draw frames, managed={allocated}B");
    }
    private static void TestProne()
    {
        const float dt = 1f / 60, depth = .4f, mass = 76f, area = .55f;
        Vec2 torso = new(0f, .34f);
        SnowField body = BuildFlatField(-3, 3, depth), boot = BuildFlatField(-3, 3, depth);
        int i = body.FindCover(torso, .35f);
        float back = body.HBack[i], pressure = mass * SnowMaterial.Gravity / area;
        double initial = body.TotalMass;
        float Stamp(float x, float impulse, bool prediction = false) => body.StampProne(new(x, torso.Y), .31f, pressure, mass * impulse / area, 0f, dt, prediction);
        for (int t = 0; t < 180; t++)
        {
            Stamp(0f, 0f);
            boot.StampFootContinuous(torso, torso, new(-.12f, torso.Y), new(.12f, torso.Y), 1f, 0f, 0f, dt, false);
        }
        float rest = body.HTread[i], foot = boot.HTread[i];
        Assert(rest < back - .001f && rest > foot + .005f && body.HBack[i] == back && body.FrontMask[i] == 1f, $"Rest HBack={back:F4}, tread={rest:F4}, boot={foot:F4}");
        Assert(body.DrainDepressions().Length == 0, "Static load emitted impact powder");
        float j = Stamp(0f, 4f);
        Assert(j > .005f && body.HTread[i] < rest && body.HBack[i] == back, "Landing did not selectively deepen the tread");
        var particles = new SnowParticles(); var calm = CalmCold(); particles.ConsumeFieldDepressions(body, in calm);
        bool left = false, right = false;
        foreach (int id in particles.Active) { var p = particles.At(id); if (p.Kind != SnowParticles.Kind.Mist && p.Kind != SnowParticles.Kind.Spray) continue; left |= p.Velocity.X < -.1f; right |= p.Velocity.X > .1f; }
        Assert(left && right, "Landing cloud is not bilateral");
        float landed = body.HTread[i];
        for (int t = 0; t < 180; t++) Stamp(0, 0);
        Assert(MathF.Abs(body.HTread[i] - landed) < .001f && body.DrainDepressions().Length == 0, "Impact repeated at rest");
        Assert(body.HBack.Max() > back && body.HBack.Max() <= back + SnowTuning.FootRimMaxHeight + .001f, "Missing or over-tall impact shoulder");
        float edge = body.Topology.Nodes[0].X;
        for (int t = 0; t < 180; t++) Stamp(edge * MathF.Sin(t * .04f), t == 40 ? 3f : 0f);
        Stamp(edge, 4f);
        Assert(Math.Abs(body.TotalMass - initial) < .0002 && body.HBack.All(h => h >= back - .00001f) && body.FrontMask.All(m => m == 1f), $"Edge/roll lost mass or background: {initial:R}->{body.TotalMass:R}");
        body = BuildFlatField(-3, 3, depth);
        Stamp(0f, 4f, true);
        Assert(body.HBack[i] == back && body.HTread[i] == back && body.VisualBack(i) == back && body.VisualTread(i) < back && body.TotalMass == initial, "Predicted body altered authority or failed to indent");
        var entry = new SnowContacts.ProneLanding();
        Assert(entry.Sample(true, 0f, 4f, 0f, dt) == 4f, "First fall lost");
        for (int t = 0; t < 180; t++)
        {
            bool rolling = t % 3 == 0;
            Assert(entry.Sample(!rolling, rolling ? .08f : 0f, 1.4f, 2f, dt) == 0f, "Roll rearmed the landing impulse");
        }
        for (int t = 0; t < 20; t++) entry.Sample(false, .25f, t * .2f, 0f, dt);
        Assert(MathF.Abs(entry.Sample(true, 0, 0, 0, dt) - 3.8f) < .001f, "Second genuine fall did not rearm");
        var authority = BuildFlatField(-3, 3, depth);
        var predicted = BuildFlatField(-3, 3, depth);
        const float landingVelocity = 4f;
        authority.StampProne(torso, .31f, pressure, mass * landingVelocity / area, 0, dt, false);
        predicted.StampProne(torso, .31f, pressure, mass * landingVelocity / area, 0, dt, true);
        float profileError = 0f;
        for (int node = 0; node < authority.Count; node++)
        {
            profileError = MathF.Max(profileError, MathF.Abs(authority.HBack[node] - predicted.VisualBack(node)));
            profileError = MathF.Max(profileError, MathF.Abs(authority.HTread[node] - predicted.VisualTread(node)));
        }
        Assert(profileError <= .00015f, $"Landing prediction differs at shoulder or tread by {profileError * 1000:F3} mm");
        Console.WriteLine($"  [PRONE] maximum predicted profile error {profileError * 1000:F3} mm");
        Console.WriteLine($"  [PRONE] p={pressure:F0} Pa; static {(back-rest)*100:F2}cm, boot {(back-foot)*100:F2}cm, impact {(back-landed)*100:F2}cm; 180 ticks at rest");
    }

    private static void TestRoofPlacement()
    {
        var g = new WeatherGrid(new WeatherRect(-28,-3,44,22), .25f, 65536);
        g.Paint(new WeatherRect(-26,-2,40,20), false, true); // outdoor atmosphere wrapping a nested room and the street
        g.Geometry.Add(new WeatherRect(0,-.5f,22,0));
        AddSlopedBeam(g, new(3,8), new(8,9), .24f);
        g.Paint(new WeatherRect(10,-.1f,13,3), false, true);
        g.AddGate(new WeatherRect(15,-.2f,15.22f,2));
        int stairs = g.Geometry.Count; AddSlopedBeam(g,new(16,0),new(18,1.2f),.24f); g.Geometry.MarkSnowStairs(stairs);
        g.Geometry.Add(new WeatherRect(23,0,23.22f,.5f));
        g.Seal(); var topo = SnowTopology.Build(g); var field = new SnowField(topo,cfg); field.SeedEquilibrium(.5f,10f,140f);
        Assert(topo.Nodes.Any(n => n.X > 4 && n.X < 7 && n.GroundY > 7) && topo.Nodes.Any(n => n.X > 18.5f && n.X < 20 && n.GroundY < .1f), "Open roof/deck control missing");
        foreach (var n in topo.Nodes)
        {
            Assert(!(n.GroundY < .1f && ((n.X > 3 && n.X < 8) || (n.X > 10 && n.X < 13) || (n.X > 15 && n.X < 15.22f))), $"Snow in sheltered interval: {n.X:F3},{n.GroundY:F3}");
            Assert(!n.IsGate && !n.IsStairs && n.X < 23, "Door head, stairs or narrow beam retained");
        }
        WeatherState storm = HeavyBlizzard(); for (int t = 0; t < 120; t++) field.StepWeather(in storm,.15f);
        Assert(!field.TopUnder(5,1,1.1f,out _,out _) && !field.TopUnder(11,1,1.1f,out _,out _), "Weather spawned snow/bearing under shelter");
    }

    private static void TestThreeAxles()
    {
        var f = BuildFlatField(-4, 8, .44f, 140f);
        const float dt = 1f / 60f, radius = .57f, width = .38f;
        int i = f.FindCover(new(1f,.3f), .6f);
        var spring = new WheelSpring(.12f,.39f,0,9.81f,115000f,14000f,.08f,160000f,.0004f,1f,42000f);
        float initialRho = f.Density[i];
        for (int axle = 0; axle < 3; axle++)
        {
            Assert(f.SampleVehicleSurface(new(1f,.05f), 1f, out var s), "No wheel surface");
            var soil = new DeformableSurface(s.Bottom,s.Top,s.Density,SnowMaterial.MaxDensity,s.Crush,3f,s.Modulus,s.Cohesion,s.Friction,.04f,s.Compaction);
            var contact = WheeledSnow.Support(in spring,radius,width,in soil,s.Top - s.Bottom,dt,out float height,out float load,.10f);
            float bottom = s.Bottom + height;
            var patch = new WheelSnowLoad(DeformableSurface.HalfPatch(radius,contact.Sinkage), width,load,dt,contact.Sinkage,.35f,6f,.055f,12f,Vec2.UnitY,1f,true);
            float before = f.Density[i]; SnowContacts.RollVehicleWheel(f, new(1f,bottom),in patch,false,out _);
            float cover = f.Topology.Nodes[i].GroundY + f.FrontDepth(i,false) - bottom;
            Console.WriteLine($"  [TYRE] axle={axle+1} bottom={bottom:F4}m cover={cover*100:F2}cm density={before:F1}->{f.Density[i]:F1}kg/m3");
            Assert(cover >= .06f && cover <= .10f && f.FrontMask[i] >= .99f, $"Axle {axle+1}: tyre cover {cover:F3}m");
            Assert(f.Density[i] > before + .05f, $"Axle {axle+1} failed to compact rut");
        }
        Assert(f.Density[i] > initialRho && f.HTread[i] < .40f, "No material track after tandem");

        var moving = BuildFlatField(-8, 18, .44f, 140f);
        const float speed = 3f, wheelRadius = .596f;
        float[] offsets = { 0f, -3.32f, -4.64f };
        float minCover = float.PositiveInfinity, maxCover = float.NegativeInfinity;
        int failed = 0;
        for (int tick = 0; tick < 240; tick++)
        {
            for (int axle = 0; axle < offsets.Length; axle++)
            {
                float x = tick * dt * speed + offsets[axle];
                Assert(moving.SampleVehicleSurface(new(x, .02f), 1f, out var surface, speed), "Lost tyre support on the test deck");
                var soil = new DeformableSurface(surface.Bottom, surface.Top, surface.Density, SnowMaterial.MaxDensity,
                    surface.Crush, 3f, surface.Modulus, surface.Cohesion, surface.Friction, .04f, surface.Compaction);
                var contact = WheeledSnow.Support(in spring, wheelRadius, width, in soil, surface.Top - surface.Bottom,
                    dt, out float height, out float load, .10f);
                float bottom = surface.Bottom + height;
                var patch = new WheelSnowLoad(DeformableSurface.HalfPatch(wheelRadius, contact.Sinkage), width, load, dt,
                    contact.Sinkage, .35f, 6f, speed * dt, 12f, Vec2.UnitY, 1f, true);
                float availableBack = moving.HBack[surface.Support];
                float availableTread = moving.HTread[surface.Support];
                SnowContacts.RollVehicleWheel(moving, new(x, bottom), in patch, false, out _);
                int node = moving.FindCover(new(x, bottom), .6f);
                Assert(node >= 0, $"Missing foreground at tick {tick}, axle {axle}");
                float overlap = moving.FrontHeightAtX(node, x, false) - bottom;
                float physical = moving.FrontDepth(surface.Support, false) + surface.Bottom - bottom;
                Assert(physical >= .06f && physical <= .10f, $"Axle {axle} at {x:F3}: physical column cover {physical:F4}m");
                minCover = Math.Min(minCover, overlap);
                maxCover = Math.Max(maxCover, overlap);
                if (overlap < .06f || overlap > .10f)
                {
                    if (failed < 8)
                        Console.WriteLine($"  [TYRE SAMPLE] tick={tick} axle={axle} x={x:F3}, underside={bottom:F4}, before={availableBack:F4}/{availableTread:F4}, after={moving.HBack[surface.Support]:F4}/{moving.HTread[surface.Support]:F4}, support={surface.Support}, coverNode={node}, coverage={overlap:F4}");
                    failed++;
                }
            }
        }
        Console.WriteLine($"  [MOVING TYRES] 720 contacts, outside={failed}, range={100*minCover:F2}..{100*maxCover:F2} cm");
        Assert(failed == 0, $"Under loaded moving tyres {failed}/720 foreground heights were outside 6..10 cm");
    }

    private static void TestStackedHatches()
    {
        var g = new WeatherGrid(new WeatherRect(-6,-1,6,9), .125f, 65536);
        g.Paint(new WeatherRect(-4,0,4,5.7f),false,true);
        g.Paint(new WeatherRect(-4.3f,-.3f,4.3f,0),true,false);
        g.Paint(new WeatherRect(-4.3f,0,-4,6),true,false);
        g.Paint(new WeatherRect(4,0,4.3f,6),true,false);
        int Deck(float y)
        {
            g.Paint(new WeatherRect(-4,y-.3f,-1,y),true,false);
            g.Paint(new WeatherRect(1,y-.3f,4,y),true,false);
            return g.AddGate(new WeatherRect(-1,y-.3f,1,y));
        }
        int upper = Deck(6), lower = Deck(3);
        g.Seal();
        var field = new SnowField(SnowTopology.Build(g), cfg);
        field.Initialize(0, 325);
        for (int i = 0; i < field.Count; i++)
            if (field.Topology.Nodes[i].IsGate && field.Topology.Nodes[i].GroundY > 5)
            {
                field.SeedColumn(i, .21f, .21f, 325);
                field.Crust[i] = .85f;
            }
        double initial = field.TotalMass;
        Assert(initial > 20, "Missing upper hatch");
        double MassBelow(float y)
        {
            double total = 0;
            for (int i = 0; i < field.Count; i++)
                if (field.Topology.Nodes[i].GroundY < y) total += field.NodeMass(i);
            return total;
        }
        WeatherState calm = CalmCold();
        bool hit = false, crumbs = false;
        field.CharacterFallHit = (a,b) =>
        {
            if (a.Y < 4.5f || b.Y >= 4.5f) return default;
            hit = true;
            return (true, new Vec2(b.X,4.5f), Vec2.UnitY);
        };
        g.SetGate(upper, true);
        for (int i = 0; i < 180; i++)
        {
            field.StepGravity(in calm, 1f/60f);
            if (!field.Flights.Impacts.IsEmpty) crumbs = true;
        }
        Assert(hit && crumbs && MassBelow(2) == 0 && Math.Abs(MassBelow(4)-initial) < .001, $"Closed lower hatch: {initial} / {MassBelow(4)} / {MassBelow(2)}");
        g.SetGate(lower, true);
        for (int i = 0; i < 240; i++) field.StepGravity(in calm, 1f/60f);
        Assert(MassBelow(2) > initial * .5 && Math.Abs(field.TotalMass-initial)<.001 && field.Flights.Count==0, "Opening lower hatch failed");
        Console.WriteLine($"  [STACK] closed deck retained {initial:F3} kg, after opening bottom={MassBelow(2):F3} kg");
    }

    private static void TestSnowThresholdAndEave()
    {
        WeatherState calm = CalmCold();
        var g = new WeatherGrid(new WeatherRect(-8, -3, 8, 8), .125f, 65536);
        g.Paint(new WeatherRect(.1f, 0, 5, 2.4f), false, true);
        g.Paint(new WeatherRect(-6, -.35f, 6, 0), true, false);
        g.Paint(new WeatherRect(.1f, 2.4f, 5, 2.7f), true, false);
        g.Paint(new WeatherRect(5, 0, 5.25f, 2.7f), true, false);
        var box = new WeatherRect(-.1f, 0, .1f, 2.4f);
        int door = g.AddGate(box);
        g.Seal();
        var field = new SnowField(SnowTopology.Build(g), cfg);
        field.Initialize(.48f, 130);
        double initial = field.TotalMass;
        Assert(g.Geometry.SnowImpact(new(-.2f,.12f), new(.2f,.12f), out _, out _), "Closed door leaks");
        for (int i = 1; i <= 30; i++)
        {
            float open = i / 30f;
            g.SetGate(door, open, i < 30, false);
            g.RefreshGates();
            field.SpillThroughVerticalDoor(box, 1f/30f, open);
            field.StepGravity(in calm, 1f/60f);
        }
        // Verify vertical door chain ends are FreeEave (zero 90-degree cliff cut at doorframes)
        bool anyDoorWall = false;
        foreach (var ch in field.Topology.Chains)
        {
            if (MathF.Abs(ch.RightPoint.X - box.Left) < 0.25f && ch.RightEnd == SnowEndKind.Wall) anyDoorWall = true;
            if (MathF.Abs(ch.LeftPoint.X - box.Right) < 0.25f && ch.LeftEnd == SnowEndKind.Wall) anyDoorWall = true;
        }
        Assert(!anyDoorWall, "Doorframe chain end must be FreeEave, not a 90-degree Wall cliff");
        for (int i = 0; i < 60; i++)
        {
            field.SlumpOpenVerticalDoor(box, 1f, false, 1f / 60f);
            field.StepGravity(in calm, 1f / 60f);
        }
        for (int i = 0; i < 150; i++) field.StepGravity(in calm, 1f / 60f);
        double indoors = 0;
        for (int i = 0; i < field.Count; i++)
            if (field.Topology.Nodes[i].IsIndoorReceiver) indoors += field.NodeMass(i);
        Console.WriteLine($"  [DOOR] inside={indoors:F5} kg, in flight={field.Flights.Mass:F5}, error={field.TotalMass-initial:F7}");
        Assert(indoors > 1 && field.Flights.Count == 0 && Math.Abs(field.TotalMass-initial) < .001, "Threshold transfer");

        var edge = new WeatherGrid(new WeatherRect(-8, -3, 8, 8), .125f, 65536);
        edge.Paint(new WeatherRect(-5, 2.75f, 0, 3), true, false);
        edge.Paint(new WeatherRect(0, -.35f, 6, 0), true, false);
        edge.Seal();
        var bank = new SnowField(SnowTopology.Build(edge), cfg);
        var load = new SnowPayload { Volume = .16, Mass = 20 };
        bank.DepositPayload(new(-.12f,3), .42f, ref load);
        int peak = 0;
        for (int i = 0; i < 240; i++)
        {
            bank.StepGravity(in calm, 1f/60f);
            peak = Math.Max(peak, bank.Flights.Count);
        }
        double below = 0;
        for (int i = 0; i < bank.Count; i++)
            if (bank.Topology.Nodes[i].GroundY < 1) below += bank.NodeMass(i);
        Console.WriteLine($"  [EAVE] below={below:F5} kg, peak={peak}, flight={bank.Flights.Mass:F5}, error={bank.TotalMass+load.Mass-20:F7}");
        Assert(peak > 0 && below > .1 && bank.Flights.Count == 0 && Math.Abs(bank.TotalMass+load.Mass-20)<.001, "Eave transfer");
    }

    private static void TestDynamicHatchMassConservation()
    {
        var g = new WeatherGrid(new WeatherRect(-10, -2, 10, 12), 0.25f, 65536);
        // Indoor compartment below upper deck
        g.Paint(new WeatherRect(-5.6f, 0f, 5.6f, 3.6f), false, true);
        // Lower deck floor & side walls (paint both grid solid cells and geometry, matching WeatherMap)
        g.Paint(new WeatherRect(-6f, -0.5f, 6f, 0f), true, false);
        g.Paint(new WeatherRect(-6f, 0f, -5.6f, 3.8f), true, false);
        g.Paint(new WeatherRect(5.6f, 0f, 6f, 3.8f), true, false);
        // Upper deck left & right slabs with a 2.4m horizontal hatch in the center
        g.Paint(new WeatherRect(-6f, 3.6f, -1.2f, 4.0f), true, false);
        g.Paint(new WeatherRect(1.2f, 3.6f, 6f, 4.0f), true, false);
        // Real map fixture: platform -62 crosses the aperture of hatch 236.
        int walkway = g.Geometry.Add(new WeatherRect(-1.2f, 3.70f, 1.36f, 3.90f));
        g.Geometry.MarkSnowPlatform(walkway);
        int hatch = g.AddGate(new WeatherRect(-1.2f, 3.6f, 1.2f, 4.0f));
        g.SetGate(hatch, 0f, supportsSnow: true, isHorizontal: true);
        g.Seal();

        var topo = SnowTopology.Build(g);
        var field = new SnowField(topo, cfg);
        field.SeedEquilibrium(0.45f, 2f, 140f);

        int gateNodes = 0, indoorNodes = 0;
        double MassOnDeck(bool indoor)
        {
            double m = 0.0;
            for (int i = 0; i < topo.Nodes.Length; i++)
            {
                if (topo.Nodes[i].IsIndoorReceiver != indoor) continue;
                m += field.Mass(i);
            }
            return m;
        }

        for (int i = 0; i < topo.Nodes.Length; i++)
        {
            if (topo.Nodes[i].IsGate) gateNodes++;
            if (topo.Nodes[i].IsIndoorReceiver) indoorNodes++;
        }
        Assert(gateNodes >= 20, $"Expected horizontal hatch nodes, got {gateNodes}");
        Assert(indoorNodes >= 20, $"Expected indoor receiver floor nodes below hatch, got {indoorNodes}");

        double massTopBefore = MassOnDeck(indoor: false);
        double massBottomBefore = MassOnDeck(indoor: true);
        Assert(massTopBefore > 100.0, $"Expected seeded upper-deck snow mass, got {massTopBefore:F2}");
        Assert(massBottomBefore == 0.0, $"Indoor receiver floor must start clean (0 kg), got {massBottomBefore:F4}");

        WeatherState calm = CalmCold();
        bool sawPartialSupport = false;
        double maxRelError = 0.0;
        int peak = 0;
        var times = new double[200];
        long bytes = 0;
        var predicted = new SnowField(topo, cfg);
        using var publish = new SnowFieldReplication(field);
        using var receive = new SnowFieldReplication(predicted, publish: false);
        var stream = new WireWriter(WeatherWire.MaximumPacket);
        double worstKg = 0;
        void Step(int i)
        {
            long alloc = GC.GetAllocatedBytesForCurrentThread();
            long clock = System.Diagnostics.Stopwatch.GetTimestamp();
            field.StepGravity(in calm, 1f / 30f);
            times[i] = System.Diagnostics.Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
            bytes += GC.GetAllocatedBytesForCurrentThread() - alloc;
            peak = Math.Max(peak, field.Flights.Count);
            publish.Refresh();
            foreach (int block in publish.Updated)
                Assert(receive.ReadBlock(publish.WireBlock(block), out _, out _) == SnowFieldReplication.Outcome.Applied,
                    "Rejected hatch material block");
            stream.Clear();
            field.Flights.WriteStream(stream, (uint)(i + 1));
            var reader = new WireReader(stream.Span);
            Assert(predicted.Flights.ReadStream(ref reader, .025f) && reader.End, "Incomplete flight snapshot");
            var duplicate = new WireReader(stream.Span);
            Assert(!predicted.Flights.ReadStream(ref duplicate, 0), "Replayed hatch snapshot");
            predicted.Flights.StepClient(predicted, in calm, 1f / 30f);
            double diff = Math.Abs(field.Flights.Mass - predicted.Flights.Mass);
            for (int j = 0; j < field.Count; ++j)
                diff += Math.Abs(field.Mass(j) - predicted.Mass(j));
            worstKg = Math.Max(worstKg, diff);
            Assert(diff < 1e-8, $"Hatch mass parity failed at tick {i}, absolute difference {diff:G8} kg");
        }

        // Progressively open the hatch over 20 frames (0.0 -> 1.0)
        for (int step = 1; step <= 20; step++)
        {
            float openFrac = step / 20f;
            g.SetGate(hatch, openFrac, supportsSnow: openFrac < 1f, isHorizontal: true);
            g.RefreshGates();
            Step(step - 1);
            if (step == 1) Assert(field.Flights.Mass > 0 && MassOnDeck(false) < massTopBefore,
                "Hatch did not release mass on the opening tick");

            if (step == 9)
            {
                bool anySupported = false, anyUnsupported = false;
                for (int i = 0; i < topo.Nodes.Length; i++)
                {
                    if (!topo.Nodes[i].IsGate) continue;
                    Assert(field.Supported(i) == (topo.Nodes[i].X <= .12f), "Open edge differs from the moving leaf");
                    if (field.Supported(i)) anySupported = true;
                    else anyUnsupported = true;
                }
                sawPartialSupport = anySupported && anyUnsupported;
            }

            double curTop = MassOnDeck(indoor: false);
            double curFlight = field.Flights.Mass;
            double curBot = MassOnDeck(indoor: true);
            double curTotal = curTop + curFlight + curBot;
            double relErr = Math.Abs(massTopBefore - curTotal) / Math.Max(1.0, massTopBefore);
            if (relErr > maxRelError) maxRelError = relErr;
        }
        Assert(sawPartialSupport, "Hatch must lose support progressively along the moving leaf");

        // The first returned packet must reach a receiver on that same step.
        double inFlightBefore = field.Flights.Mass;
        double depositedBefore = MassOnDeck(true);
        bool pairedImpact = false;
        // Let falling stream and edge slumping settle onto the lower indoor floor
        for (int t = 0; t < 180; t++)
        {
            Step(20 + t);
            if (field.Flights.Mass < inFlightBefore - .0001 && MassOnDeck(true) > depositedBefore)
                pairedImpact = true;
            inFlightBefore = field.Flights.Mass;
            depositedBefore = MassOnDeck(true);
            double curTop = MassOnDeck(indoor: false);
            double curFlight = field.Flights.Mass;
            double curBot = MassOnDeck(indoor: true);
            double curTotal = curTop + curFlight + curBot;
            double relErr = Math.Abs(massTopBefore - curTotal) / Math.Max(1.0, massTopBefore);
            if (relErr > maxRelError) maxRelError = relErr;
        }

        double massTopAfter = MassOnDeck(indoor: false);
        double massInFlight = field.Flights.Mass;
        double massBottomDeposited = MassOnDeck(indoor: true);
        float maxBottomDepth = 0f;
        for (int i = 0; i < topo.Nodes.Length; i++)
            if (topo.Nodes[i].IsIndoorReceiver && field.HBack[i] > maxBottomDepth) maxBottomDepth = field.HBack[i];

        Console.WriteLine($"  [HATCH MASS] before={massTopBefore:F2}kg -> top={massTopAfter:F2}kg + flight={massInFlight:F2}kg + bottom={massBottomDeposited:F2}kg (exported={field.Flights.Exported:F4}kg, maxErr={maxRelError * 100:F3}%, botPeak={maxBottomDepth * 100:F1}cm)");
        Array.Sort(times);
        Console.WriteLine($"  [HATCH PERF] peak={peak} alloc={bytes} B AvgMs={times.Average():F4} P95Ms={times[189]:F4} MaxMs={times[199]:F4} maxError={maxRelError*massTopBefore:F8} kg");
        Console.WriteLine($"  [HATCH WIRE] 200 snapshots, peak={peak}, worst sum of absolute errors={worstKg:G8} kg");
        Assert(pairedImpact, "No same-tick flight to deck handoff");
        Assert(bytes == 0, $"Hatch gravity allocated {bytes} B");
        Assert(field.Flights.Exported == 0, $"Snow should stay inside bounds, exported={field.Flights.Exported:F4}");
        Assert(massBottomDeposited > 25.0, $"Expected substantial indoor drift under hatch, got {massBottomDeposited:F2}kg");
        Assert(maxBottomDepth > 0.12f, $"Expected visible cone drift (>12cm) under hatch, got {maxBottomDepth * 100:F1}cm");
        Assert(maxRelError * massTopBefore < .001, $"Hatch mass imbalance {maxRelError * massTopBefore:F8} kg");
        Assert(massInFlight == 0 && peak >= 40, $"Unsettled mass {massInFlight:F6} or too few trajectories {peak}");
        using var tx = new SnowFieldReplication(field);
        var replica = new SnowField(SnowTopology.Build(g), cfg);
        Assert(replica.Topology.LayoutHash == topo.LayoutHash, "Open hatch changed late join layout");
        using var rx = new SnowFieldReplication(replica, publish: false);
        tx.Refresh();
        for (int i = 0; i < tx.BlockCount; i++)
            Assert(rx.ReadBlock(tx.WireBlock(i), out _, out _, forceReplace:true) == SnowFieldReplication.Outcome.Applied, "Failed hatch replication");
        for (int i = 0; i < field.Count; i++)
            Assert(MathF.Abs(replica.HBack[i] - field.HBack[i]) < .002f && MathF.Abs(replica.HTread[i] - field.HTread[i]) < .002f, $"Hatch replica mismatch at {i}");

        Assert(Math.Abs(replica.TotalMass - field.TotalMass) < 1e-8, "Late join mass drift");
        int peakId = Array.FindIndex(field.HBack, (v) => v == maxBottomDepth);
        float px = topo.Nodes[peakId].X;
        Vec2 sole = new(px, .05f);
        for (int i = 0; i < 10; i++)
            field.StampFootContinuous(sole, sole, new(px-.12f,.05f), new(px+.12f,.05f), 1f, 1.6f, .8f, 1f/60f, false);
        Assert(field.HTread[peakId] < maxBottomDepth - .001f, "Indoor tread ignored boot");
        var shovel = field.Excavate(new(px, .15f), .48f, .25f, 15, maxBottomDepth);
        Assert(shovel.Mass > .1, "Indoor shovel failed");
        tx.Refresh();
        foreach (int block in tx.Updated)
        {
            var bytesOnWire = tx.WireBlock(block);
            Assert(rx.ReadBlock(bytesOnWire, out _, out _) == SnowFieldReplication.Outcome.Applied, "Missing tread delta");
            Assert(rx.ReadBlock(bytesOnWire, out _, out _) == SnowFieldReplication.Outcome.Stale, "Stale delta accepted");
        }
        Assert(Math.Abs(replica.HTread[peakId] - field.HTread[peakId]) < .002, "Remote tread mismatch");
        Console.WriteLine($"  [HATCH CONTACT] boot + shovel {shovel.Mass:F3} kg, late join + delta + stale OK");
        g.SetGate(hatch, .5f, true, true, flipped:true);
        Assert(!g.Geometry.SnowImpact(new(-.5f,5), new(-.5f,3), out _, out _) &&
            g.Geometry.SnowImpact(new(.5f,5), new(.5f,3), out _, out _), "Mirrored hatch sweep");
        Assert(g.Geometry.SnowImpact(new(-.5f,3.8f), new(.5f,3.8f), out float hit, out _) &&
            Math.Abs(hit-.5f) < .001f, "Side impact on moving leaf");
    }

#if !SNOW_ONLY
    private static void TestIntroDirectorTimelineCameraAndWire()
    {
        // 1. Wire protocol roundtrip (compact snapshot including DoorOpen + Takeoff/Departure/Cleanup states + ping + skip)
        var w = new Vostok.Net.WireWriter(Vostok.Intro.IntroWire.MaximumPacket);
        var snapIn = new Vostok.Intro.IntroSnapshot
        {
            Epoch = 42, Sequence = 7, State = Vostok.Intro.IntroState.Takeoff, Seed = 0xDEADBEEFu,
            HeliItemId = 1337, PadX = 120.5f, PadY = -14.25f,
            PhaseStart = 28.0f, FlightStart = 10.0f, X = 120.5f, Y = -8.0f, Vx = -0.5f, Vy = 2.1f,
            Skipped = false, DoorOpen = true,
            ElapsedSec = 31.35f, ServerTime = 1234.567, ClientEchoTime = 1234.512, DisembarkedMask = 0x05u
        };
        Vostok.Intro.IntroWire.WriteSnapshot(w, in snapIn);
        Assert(w.Length <= Vostok.Intro.IntroWire.MaximumPacket, $"IntroSnapshot too large: {w.Length}B");
        Assert(Vostok.Intro.IntroWire.ReadSnapshot(w.Span, out var snapOut), "Failed to read IntroSnapshot");
        Assert(snapOut.Epoch == snapIn.Epoch && snapOut.State == snapIn.State && snapOut.Seed == snapIn.Seed &&
               snapOut.HeliItemId == snapIn.HeliItemId && snapOut.DisembarkedMask == snapIn.DisembarkedMask &&
               snapOut.DoorOpen == snapIn.DoorOpen && snapOut.Skipped == snapIn.Skipped &&
               MathF.Abs(snapOut.ElapsedSec - snapIn.ElapsedSec) < 1e-5f, "IntroSnapshot roundtrip mismatch");

        Vostok.Intro.IntroWire.WriteClientPing(w, 42, 99.125);
        Assert(Vostok.Intro.IntroWire.ReadClientPing(w.Span, out uint pEpoch, out double pTime) && pEpoch == 42 && Math.Abs(pTime - 99.125) < 1e-9, "ClientPing roundtrip mismatch");

        // 2. Second-Order Spring-Damper cinematic camera rig (flyby wake impulse, zoom breath, touchdown nod, cubic-in-out handoff)
        var anchor = new Vostok.Intro.IntroAnchor(new Vec2(100f, 0f), 0f);
        var rig = new Vostok.Intro.IntroCameraRig();
        Vector2 pad = new(anchor.PadCenterMetres.X, anchor.PadGroundYMetres);
        Vector2 playerTarget = new(109.5f, 1.4f);
        const float dt = 1f / 60f;
        Vector2 prevCamPos = default;
        float maxCamStep = 0f;
        float zoomBeforeFlyby = 0f, minZoomAfterFlyby = 10f;
        float camYBeforeTouchdown = 0f, minCamYAfterTouchdown = 100f;

        // Simulate SlowDrift (0..5s) -> FlybyPass (5..6.5s) -> ApproachFlare (6.5..12s) -> Touchdown (12..14s) -> Disembark (14..16s) -> Handoff (16..18.2s)
        float totalSim = 16f + Vostok.Intro.IntroTimeline.HandoffDuration + 0.1f;
        for (int f = 0; f <= (int)(totalSim * 60f); f++)
        {
            float t = f * dt;
            Vostok.Intro.IntroState st = t < 5f ? Vostok.Intro.IntroState.SlowDrift
                : t < 6.5f ? Vostok.Intro.IntroState.FlybyPass
                : t < 12f ? Vostok.Intro.IntroState.ApproachFlare
                : t < 14f ? Vostok.Intro.IntroState.Touchdown
                : t < 16f ? Vostok.Intro.IntroState.Disembark
                : Vostok.Intro.IntroState.Handoff;
            float phaseStart = st switch
            {
                Vostok.Intro.IntroState.SlowDrift => 0f,
                Vostok.Intro.IntroState.FlybyPass => 5f,
                Vostok.Intro.IntroState.ApproachFlare => 6.5f,
                Vostok.Intro.IntroState.Touchdown => 12f,
                Vostok.Intro.IntroState.Disembark => 14f,
                _ => 16f
            };
            float age = t - phaseStart;
            float prog = Math.Clamp(t / 12f, 0f, 1f);
            Vector2 heliPos = new(pad.X - 110f * (1f - prog), pad.Y + 12f * (1f - prog));
            Vector2 heliVel = prog < 1f ? new Vector2(110f / 12f, -12f / 12f) : Vector2.Zero;

            rig.Step(dt, age, t, st, pad, heliPos, heliVel, playerTarget, 1.0f, 1.0f, 0x12345678u, reduced: false,
                out Vector2 camPos, out float camZoom, out float camRoll);
            Assert(float.IsFinite(camPos.X + camPos.Y + camZoom + camRoll), "Non-finite camera sample");
            Assert(MathF.Abs(camRoll) <= 0.023f, $"Excessive camera roll: {camRoll}");

            if (f > 0)
            {
                float cStep = (camPos - prevCamPos).Length();
                if (cStep > maxCamStep) maxCamStep = cStep;
            }
            if (MathF.Abs(t - 4.95f) < dt) zoomBeforeFlyby = camZoom;
            if (t >= 5.0f && t <= 5.8f) minZoomAfterFlyby = MathF.Min(minZoomAfterFlyby, camZoom);
            if (MathF.Abs(t - 11.95f) < dt) camYBeforeTouchdown = camPos.Y;
            if (t >= 12.0f && t <= 12.6f) minCamYAfterTouchdown = MathF.Min(minCamYAfterTouchdown, camPos.Y);

            prevCamPos = camPos;
        }
        Assert(rig.HandoffCompleted, "Camera rig did not complete handoff");
        Assert((prevCamPos - playerTarget).Length() < 0.02f, $"Handoff missed player target: {prevCamPos} vs {playerTarget}");
        Assert(maxCamStep < 0.65f, $"Camera spring jump detected: {maxCamStep:F3}m/frame");
        Assert(minZoomAfterFlyby < zoomBeforeFlyby * 0.965f, $"Expected flyby lens breath zoom dip ({zoomBeforeFlyby:F3} -> {minZoomAfterFlyby:F3})");
        Assert(minCamYAfterTouchdown < camYBeforeTouchdown - 0.05f, $"Expected touchdown downward camera nod ({camYBeforeTouchdown:F3} -> {minCamYAfterTouchdown:F3})");

        // 3. Organic staggered disembarkation outside rotor disc & within helipad rails
        var plan = Vostok.Intro.IntroTimeline.BuildDisembarkPlan(0x9A7B5C3Du, 8, in anchor);
        int leftCount = 0, rightCount = 0;
        for (int i = 0; i < plan.Length; i++)
        {
            if (i > 0)
            {
                float gap = plan[i].ExitDelaySec - plan[i - 1].ExitDelaySec;
                Assert(gap >= 0.35f && gap <= 1.25f, $"Exit gap out of organic range [0.35..1.25s]: {gap:F3}s");
            }
            float relX = plan[i].ScatterTargetMetres.X - anchor.PadCenterMetres.X;
            Assert(MathF.Abs(relX) >= 6.8f && relX >= -12.0f && relX <= 17.5f, $"Scatter target unsafe or under rotor hub: relX={relX:F2}m");
            if (relX < -6.8f) leftCount++;
            if (relX > 6.8f) rightCount++;
        }
        Assert(leftCount >= 3 && rightCount >= 3, $"Crew must scatter organically on both sides (left={leftCount}, right={rightCount})");
        Console.WriteLine($"  [INTRO] wire={w.Length}B, maxCamStep={maxCamStep:F3}m/f, flybyZoom={zoomBeforeFlyby:F3}->{minZoomAfterFlyby:F3}, tdNod={(camYBeforeTouchdown - minCamYAfterTouchdown) * 100:F1}cm, scatter L={leftCount}/R={rightCount}");
    }
#endif
}
