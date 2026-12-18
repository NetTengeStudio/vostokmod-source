using System;
using System.IO;
using System.Globalization;
using System.Runtime.Loader;
using System.Linq;
using Vostok.Weather;
using Vostok.Weather.Snow;
using Vostok.Core;
using SharpDX;
using System.Xml.Linq;
using FarseerPhysics.Dynamics;
using FarseerPhysics;
using Xna = Microsoft.Xna.Framework;
using Vostok.Net;
using System.Text.Json;
using System.Collections.Generic;
using Vostok.Vehicles.Physics;

namespace VostokSnowVerify;

internal static class SceneChecks
{
    static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        AssemblyLoadContext.Default.Resolving += (ctx, name) => {
            var path = Path.Combine(Environment.GetEnvironmentVariable("GamePath") ?? @"C:\Steam\steamapps\common\Barotrauma", name.Name + ".dll");
            return File.Exists(path) ? ctx.LoadFromAssemblyPath(path) : null;
        };
        return Run(args);
    }

    static WeatherConfig cfg;
    static Dx11VostokRenderer gpu;
    static string path;
    static int failures;
    const float dt = SnowJournal.Dt;
    const string archive = "captures/final_audit/";

    static void Check(bool ok, string detail)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + detail);
        if (!ok) failures++;
    }

    static int Run(string[] args)
    {
        cfg = WeatherConfig.Load("Content/Weather/weather.xml", "Content/Weather/weather.xsd");
        Directory.CreateDirectory(path = args[0]);
        using var renderer = new Dx11VostokRenderer("Shaders/snow_dx11.mgfxo", "Content/Weather/SnowSurfaceTex.png");
        gpu = renderer;
        Console.WriteLine($"D3D11 {gpu.AdapterName} MVID={typeof(SnowField).Module.ModuleVersionId}");
        using var json = JsonDocument.Parse(File.ReadAllText(archive + "geometry.json"));
        var topology = SnowTopology.Build(MapFixtureReplay.ReadGrid(json.RootElement, cfg));
        Console.WriteLine($"V10 fixtures={topology.Grid.Geometry.Count} nodes={topology.Nodes.Length} hash={topology.LayoutHash}");
        Human(topology);
        Truck(topology);
        Deposit(topology);
        Slabs();
        return failures;
    }

    static SnowField Field(SnowTopology topology)
    {
        var f = new SnowField(topology, cfg);
        f.SeedEquilibrium(cfg.InitialDepth, -1.3483973f, cfg.InitialDensity);
        return f;
    }

    static byte[] Render(SnowField f,string name,float x,float y,float ppm,int width=960,int height=330,
        bool dark=false, float[] passes=null,float[][][] solids=null,bool lamp=false)
    {
        using var atlas=new SnowProfileAtlas(null);
        using var mesh=new SnowChainMesh(null);
        atlas.Bind(f.Topology);
        atlas.SyncFromField(f);
        mesh.Build(f.Topology,atlas,f);
        float w=width/(2*ppm), h=height/(2*ppm);
        var m=gpu.MakeWorldOrtho(x-w,x+w,y-h,y+h);
        gpu.BeginTarget(width,height,new Color4(.22f,.26f,.31f,0));
        var ambient=new Color3(.12f,.18f,.31f);
        var pos=new Vector2(x-w*.76f,y+.43f);
        var dir=Vector2.Normalize(new Vector2(1,-.28f));
        var tint=new Color3(1,.75f,.42f);
        var lm=dark ? gpu.PrepareLightMapTexture(width,height,x-w,x+w,y-h,y+h,ambient,1,pos,dir,4,.86f,1,tint,.95f,lamp) : null;
        foreach(float pass in passes ?? new float[]{0,1,2})
        {
            if(pass==2 && solids!=null)
            {
                foreach(var q in solids)
                {
                    Vector2 Pt(int i)=>new(q[i][0],q[i][1]);
                    gpu.AddPoly4(Pt(0),Pt(1),Pt(2),Pt(3),new Color4(.18f,.20f,.24f,1));
                }
                gpu.FlushFlat(m);
            }
            gpu.DrawChainCoverPass(atlas,mesh,m,new Vector2(-.6f,.8f),dark?0:.8f,dark?.12f:1,Vector3.One,
                new Vector2(x,y),1/ppm,pass,lm);
        }
        if(dark) gpu.ApplyLightMapComposite(x-w,x+w,y-h,y+h,ambient,1,pos,dir,4,.86f,1,tint,.95f,lamp);
        byte[] image=gpu.ReadPixels();
        if(name!=null) gpu.SavePng(Path.Combine(path,name+".png"));
        return image;
    }

    static void Human(SnowTopology topology)
    {
        var world=new World();
        var xml=XElement.Load(Path.Combine(Environment.GetEnvironmentVariable("GamePath") ??
            @"C:\Steam\steamapps\common\Barotrauma","Content/Characters/Human/Ragdolls/HumanDefaultRagdoll.xml"));
        float mass=0;
        Body foot=null;
        foreach(var limb in xml.Elements("limb"))
        {
            float Value(string attr) => float.Parse(limb.Attributes().FirstOrDefault(a=>a.Name.LocalName.Equals(attr,StringComparison.OrdinalIgnoreCase))?.Value ?? "0");
            float scale=Value("Scale")*float.Parse(xml.Attribute("LimbScale").Value);
            float w=ConvertUnits.ToSimUnits(Value("Width"))*scale, h=ConvertUnits.ToSimUnits(Value("Height"))*scale;
            float radius=ConvertUnits.ToSimUnits(Value("Radius"))*scale, density=Value("Density");
            const BodyType dynamicBody=BodyType.Dynamic;
            var body=radius==0 ? world.CreateRectangle(w,h,density,bodyType:dynamicBody) :
                w>0 ? world.CreateCapsuleHorizontal(w,radius,density,bodyType:dynamicBody) :
                h>0 ? world.CreateCapsule(h,radius,density,bodyType:dynamicBody) :
                world.CreateCircle(radius,density,bodyType:dynamicBody);
            mass+=body.Mass;
            if(limb.Attribute("Type").Value=="LeftFoot") foot=body;
        }
        var f=Field(topology);
        var rows=File.ReadLines(archive+"01_walk_run_latency_cohesion/walk/telemetry.csv").Skip(1).Select(line=>line.Split(',')).ToArray();
        float x=float.Parse(rows[0][8]);
        int i=f.FindGround(new Vec2(x,914.7f),.2f,.2f);
        float y=topology.Nodes[i].GroundAt(x)+f.TreadDepth(i);
        var frame=new Xna.Vector2(x*100-50,y*100-94);
        foot.Position=ConvertUnits.ToSimUnits(new Xna.Vector2(x*100,y*100+6)-frame);
        if(!SnowContacts.ReadBodySole(foot,frame,100,out var sole,out _,out _,out float span)) throw new InvalidDataException();
        int col=f.ContactColumn(sole,.16f,false);
        float pressure=SnowLocomotion.Load(mass,1,0,0)/(.88f*span*span*.44f);
        var layer=f.Strata(col);
        float yield=SnowMaterial.YieldPressure(layer.LaneDensity,layer.Bond);
        float cut=f.StampFootContinuous(sole,sole,new Vec2(x-span*.5f,y-.005f),new Vec2(x+span*.5f,y-.005f),
            pressure/SnowLocomotion.ReferencePressure,0,0,dt,false);
        Console.WriteLine($"HumanDefaultRagdoll mass={mass:F4} sole={sole.X:F3},{sole.Y:F3} span={span:F4} node={col} single={pressure:F0}Pa yield={yield:F0}Pa cut={cut:F5}");
        Check(cut==0 && pressure<yield && col==i && MathF.Abs(mass-10.7582f)<.01f,"unconverted control below yield");
        Walk(topology,rows,foot,frame,col,SnowContacts.SnowMassKg(mass,0));
    }

    static byte[] Deliver(SnowLink tx,SnowLink rx,uint tick,byte[] page)
    {
        if(!tx.Enqueue(SnowMessage.Log,tick,page)) throw new InvalidDataException("queue");
        for(int k=0;k<200;k++)
        {
            tx.Refill();
            double now=(tick+k)*dt;
            byte[] data=tx.Poll(now,150,SnowLink.ServerCap);
            if(data==null) continue;
            var r=new WireReader(data);
            var kind=(SnowMessage)r.U8();
            if(kind!=SnowMessage.Log || r.U32()!=rx.Epoch || r.U32()!=rx.Generation || r.U32()!=tick) throw new InvalidDataException("header");
            uint seq=r.U32();
            byte[] payload=rx.Receive(kind,tick,seq,ref r);
            tx.Ack(seq,now+.15,150);
            if(payload!=null) return payload;
        }
        throw new TimeoutException();
    }

    static uint Ping(SnowLink link,uint tick,uint seq)
    {
        var reader=new WireReader(link.Header(SnowMessage.OpPing,tick,seq).Span);
        if((SnowMessage)reader.U8()!=SnowMessage.OpPing || reader.U32()!=link.Epoch ||
           reader.U32()!=link.Generation || reader.U32()!=tick) throw new InvalidDataException("ping");
        uint id=reader.U32();
        return reader.End ? id : throw new InvalidDataException("trailing bytes");
    }

    static void Walk(SnowTopology topology,string[][] rows,Body foot,Xna.Vector2 frame,int col,float kg)
    {
        var server=Field(topology);
        var client=Field(topology);
        var peer=Field(topology);
        var weather=new WeatherDirector(cfg,190);
        var replicaWeather=new WeatherDirector(cfg,190);
        using var journal=new SnowJournal(server);
        var tx=new SnowLink(101,1);
        var rx=new SnowLink(101,1);
        float[] initial=server.HTread.ToArray();
        float x=float.Parse(rows[0][8]), y=topology.Nodes[col].GroundAt(x)+initial[col];
        byte[] before=Render(client,"walk-before",x+.5f,y,215);
        uint pending=0, confirm=0, ack=0;
        float minDrop=100, maxDrop=0, maxError=0, maxPressure=0, firstPred=0;
        // Re-anchor recorded sole offsets to today's equilibrium (the archived weather
        // seed differs). Sample the real fixture, using the same body in both poses.
        void Apply(SnowField field,bool predicted,int tick)
        {
            if(tick>=84) return;
            int k=Math.Min(tick/4,rows.Length-1);
            float Read(int index)=>float.Parse(rows[k][index]);
            Span<SnowContacts.LimbPatch> feet=stackalloc SnowContacts.LimbPatch[2];
            float area=0;
            for(int j=0;j<2;j++)
            {
                int offset=8+j*9;
                bool stopped=tick>=40;
                float px=stopped ? float.Parse(rows[^1][17])+(j==0?.23f:0) : Read(offset);
                int i=field.FindGround(new Vec2(px,914.7f),.25f,.25f);
                ref readonly var n=ref topology.Nodes[i];
                float tread=predicted ? field.VisualTread(i) : field.HTread[i];
                float py=n.GroundAt(px)+(tread+(stopped?0:Read(offset+4)))*n.InvNormalY;
                foot.Position=ConvertUnits.ToSimUnits(new Xna.Vector2(px*100,py*100+6)-frame);
                ref var patch=ref feet[j];
                patch=default;
                if(!SnowContacts.ReadBodySole(foot,frame,100,out patch.Sole,out patch.Heel,out patch.Toe,out patch.Length))
                    throw new InvalidDataException("sole");
                patch.Node=field.ContactColumn(patch.Sole,.16f,predicted);
                patch.Boot=true;
                patch.Area=.88f*patch.Length*Math.Clamp(.44f*patch.Length,.08f,.145f)*n.InvNormalY;
                patch.Clearance=(patch.Sole.Y-n.GroundAt(px))*n.NormalY-tread;
                if(k>0 && !stopped)
                {
                    patch.NormalSpeed=(Read(offset+1)-float.Parse(rows[k-1][offset+1]))/(dt*4);
                    patch.Slip=(px-float.Parse(rows[k-1][offset]))/(dt*4);
                }
                if(tick==0 && SnowContacts.WeighPatch(ref patch,false,false,false,0)) throw new Exception("airborne boot");
                SnowContacts.WeighPatch(ref patch,false,false,Read(5)>0,stopped?0:Read(29));
                area+=patch.Area*patch.Weight;
            }
            if(area<=0) return;
            SnowContacts.BalanceFeet(feet,tick>=40?Read(17)+.115f:Read(3),area);
            foreach(ref readonly var p in feet)
            {
                if(p.Weight<=0) continue;
                float pressure=SnowLocomotion.Load(kg,topology.Nodes[p.Node].NormalY,0,1)*p.Weight/area;
                maxPressure=MathF.Max(maxPressure,pressure);
                SnowContacts.StampBoot(field,in p,pressure,MathF.Max(0,-p.NormalSpeed),dt,predicted,dt);
            }
        }
        for(int tick=0;tick<240;tick++)
        {
            journal.Atmosphere(tick*(double)dt,false);
            var input=SnowJournal.Sample(weather,journal.TickTime);
            server.StepWeather(input,dt);
            server.StepGravity(input,dt);
            journal.Gravity();
            client.BeginContactStep(true);
            Apply(server,false,tick);
            Apply(client,true,tick);
            server.CommitContactStep();
            client.CommitContactStep();
            if(tick==10) firstPred=initial[col]-client.DisplayHeight(col,true);
            byte[] page=journal.Finish();
            if(page!=null)
            {
                uint end=journal.Tick;
                var payload=Deliver(tx,rx,end,page);
                var cursor=new SnowJournal.Cursor();
                if(SnowJournal.Replay(peer,replicaWeather,payload,null,ref cursor,5) ||
                    !SnowJournal.Replay(peer,replicaWeather,payload,null,ref cursor,7)) throw new InvalidDataException("partial replay");
                if(pending!=0 && end>=confirm) { ack=Ping(tx,confirm,pending); pending=0; }
                if(pending==0 && client.LatestClientOpSeq!=ack)
                {
                    pending=Ping(rx,end,client.LatestClientOpSeq);
                    confirm=SnowLink.ConfirmationTick(end);
                    if(confirm<=end) throw new Exception("premature ack");
                }
                client.Adopt(peer,true,end,0,ack==0?null:ack);
                for(int i=col-12;i<=col+45;i++)
                    maxError=MathF.Max(maxError,MathF.Max(MathF.Abs(server.HTread[i]-peer.HTread[i]),MathF.Abs(server.HBack[i]-peer.HBack[i])));
            }
            client.AdvanceDisplay(dt);
            float drop=initial[col]-client.DisplayHeight(col,true);
            if(tick>=11) minDrop=MathF.Min(minDrop,drop);
            maxDrop=MathF.Max(maxDrop,drop);
            if(tick==83) Render(client,"walk-stop",x+.5f,y,215);
        }
        byte[] after=Render(client,"walk-replay",x+.5f,y,215);
        Render(client,"walk-dusk",x+.5f,y,215,dark:true);
        Render(client,"walk-headlamp",x+.5f,y,215,dark:true,lamp:true);
        // Pixel check below both sole cuts. Dark vertical seams in the bulk
        // matter even when the height or mass error is exactly zero.
        double stripe=0;
        for(int i=296;i<710;i++)
        {
            double diff=0;
            for(int j=211;j<253;j++)
            {
                int k=(j*960+i)*4+1;
                diff+=after[k]-after[k-4];
            }
            stripe=Math.Max(stripe,Math.Abs(diff)/42);
        }
        float tip=0;
        for(int i=col-11;i<=col+43;i++)
            tip=MathF.Max(tip,server.HBack[i]-MathF.Max(server.HBack[i-1],server.HBack[i+1]));
        Check(stripe<5 && tip<.018f,$"boot imprint peak prominence={tip:F5}m vertical stripe={stripe:F3}/255");
        int pixels=0;
        for(int j=125;j<210;j++) for(int i=315;i<430;i++)
            if(Math.Abs(after[(j*960+i)*4+1]-before[(j*960+i)*4+1])>9) pixels++;
        float rim=Enumerable.Range(col-11,23).Max(i=>server.HBack[i]-initial[i]);
        float rest=initial[col]-client.DisplayHeight(col,true);
        Check(firstPred>.008f && minDrop>.006f && rest>.012f && rim>.0001f && rim<.055f && pixels>40,
            $"walk {kg:F2}kg peakPressure={maxPressure:F0}Pa predicted={firstPred:F4} min={minDrop:F4} max={maxDrop:F4} after240={rest:F4} rim={rim:F4} changedPixels={pixels}");
        Check(ack==83 && ack==client.LatestClientOpSeq && maxError<.0002f && MathF.Abs(rest-(initial[col]-server.HTread[col]))<.001f,
            $"SnowLink log pages={journal.Tick/12} OpPing={ack}/{client.LatestClientOpSeq} maxReplayError={maxError:F6}");
    }

    static void Truck(SnowTopology topology)
    {
        var f=Field(topology);
        var remote=Field(topology);
        using var journal=new SnowJournal(f);
        var data=File.ReadLines(archive+"03_vehicle_bovc4310/telemetry.csv").Skip(1).Select(line=>line.Split(',')).ToArray();
        float start=float.Parse(data[0][40]);
        Console.WriteLine("truck origin="+start);
        var footprint=new TruckBellyFootprint(-2.33f,2.33f,.92f,1);
        float pitch=footprint.Span/16;
        int id=f.FindGround(new Vec2(start,914.86f),.25f,.25f);
        float bed=f.Topology.Nodes[id].GroundAt(start);
        float baseDepth=f.HBack[id];
        double worstPitch=0, worstNyquist=0, worstServer=0, overcut=0, pinch=0, notch=0;
        double frontError=0,rearError=0;
        for(int tick=0;tick<120;tick++)
        {
            float x=start+tick*dt*1.65f;
            journal.Atmosphere(tick*dt,false);
            f.StepGravity(default,dt);
            journal.Gravity();
            foreach(float axle in new[]{-2.33f, .98f,2.33f})
            {
                float u=x+axle;
                f.StampWheel(new Vec2(u,bed),.31f,.64f,32000,1.65f,.4f,.135f,dt,false,false,out _,23,50,true);
            }
            for(int j=0;j<16;j++)
            {
                float u=x+footprint.Start+(j+.5f)*pitch;
                float y=bed+baseDepth-.24f;
                if(f.ReadBelly(new Vec2(u,y),false,out _))
                    f.StampSkid(new Vec2(u,y),pitch*.5f,y,1.65f,dt,false);
            }
            f.CommitContactStep();
            foreach(var op in journal.Hot)
            {
                var w=new WireWriter();
                var tile=new Vec2(1280,1024);
                op.WriteNear(w,tile);
                var r=new WireReader(w.Span);
                remote.Present(SnowImpulse.ReadNear(ref r,tile,op.Frame),journal.Tick);
            }
            var sample=Enumerable.Range(id-100,300).Where(i=>topology.Nodes[i].X>x-1.6f && topology.Nodes[i].X<x+.38f).ToArray();
            // Project detrended interior heights onto the skid frequency and odd/even mode.
            double Mode(Func<int,float> read,bool alternating)
            {
                double re=0,im=0;
                for(int j=0;j<sample.Length;j++)
                {
                    double phase=alternating?j*Math.PI:(topology.Nodes[sample[j]].X-x)*2*Math.PI/pitch;
                    double h=read(sample[j])-read(sample[0])-(read(sample[^1])-read(sample[0]))*j/(sample.Length-1);
                    re+=h*Math.Cos(phase);
                    im+=h*Math.Sin(phase);
                }
                return 2*Math.Sqrt(re*re+im*im)/sample.Length;
            }
            worstPitch=Math.Max(worstPitch,Mode(i=>remote.DisplayHeight(i,false),false));
            worstNyquist=Math.Max(worstNyquist,Mode(i=>remote.DisplayHeight(i,false),true));
            worstServer=Math.Max(worstServer,Math.Max(Mode(i=>f.HBack[i],true),Mode(i=>f.HBack[i],false)));
            foreach(int i in Enumerable.Range(id-93,290).Where(i=>Math.Abs(topology.Nodes[i].X-x)<2.33))
            {
                float h=remote.DisplayHeight(i,false);
                double extra=f.HBack[i]-h;
                overcut=Math.Max(overcut,extra);
                if(topology.Nodes[i].X-x>1.45f) frontError=Math.Max(frontError,extra);
                if(topology.Nodes[i].X-x< -1.45f) rearError=Math.Max(rearError,extra);
                notch=Math.Max(notch,MathF.Min(remote.DisplayHeight(i-1,false),remote.DisplayHeight(i+1,false))-h);
                pinch=Math.Max(pinch,h-MathF.Max(remote.DisplayHeight(i-1,false),remote.DisplayHeight(i+1,false)));
            }
            if(tick==0 || tick==119)
            {
                float Range(Func<int,float> read)=>sample.Max(read)-sample.Min(read);
                float server=Range(i=>f.HBack[i]), hot=Range(i=>remote.DisplayHeight(i,false));
                Check(hot<.045f && server<.055f,$"truck tick={tick} pitch={pitch:F3}m serverRange={server:F4} HOTRange={hot:F4} HOT={journal.Hot.Count}");
                Render(remote,"truck-hot-"+tick,x,bed+.33f,173,1260);
                Render(f,"truck-server-"+tick,x,bed+.33f,173,1260);
            }
            if(journal.Finish()!=null) remote.Adopt(f,true,journal.Tick);
            remote.AdvanceDisplay(dt);
        }
        Check(frontError<.045 && rearError<.045,$"axle-zone overcut front={frontError:F5} rear={rearError:F5}m");
        Check(overcut<.06 && pinch<.022 && notch<.022,$"full chassis HOT below authority={overcut:F5} isolated crest={pinch:F5} notch={notch:F5}");
        Check(worstPitch<.012 && worstNyquist<.005 && worstServer<.005,
            $"120 ticks worst modes HOT pitch={worstPitch:F5} Nyquist={worstNyquist:F5} server={worstServer:F5}");
    }

    static void Deposit(SnowTopology topology)
    {
        var f=Field(topology);
        float x=1180;
        int i=f.FindGround(new Vec2(x,914.8f),.25f,.25f);
        float bed=topology.Nodes[i].GroundY;
        float[] initial=f.HBack.ToArray();
        double total=f.TotalMass;
        for(int k=0;k<12;k++)
        {
            float at=x+(k%2==0?-.56f:.56f);
            var p=new SnowPayload{Mass=3.1,Volume=.018};
            f.DepositPayload(new Vec2(at,bed),.21f,ref p);
            total+=3.1-p.Mass;
            f.StepGravity(default,dt);
        }
        Render(f,"peaks-load",x,bed+.47f,146);
        for(int k=0;k<180;k++) f.StepGravity(default,dt);
        Render(f,"peaks-rest",x,bed+.47f,146);
        float peak=Enumerable.Range(i-36,73).Max(j=>f.HBack[j]-initial[j]);
        float grade=Enumerable.Range(i-36,73).Max(j=>MathF.Abs(f.HBack[j]-f.HBack[j-1])/.04f);
        Check(peak<.31f && grade<.82f && Math.Abs(total-f.TotalMass)<.001,$"heap peak={peak:F4} grade={grade:F3} massDelta={total-f.TotalMass:F6}");
    }

    static void Slabs()
    {
        // Archived CC_CW_H4 fixtures from 20261208-212425-8298847-18936/geometry.json.
        var source=JsonSerializer.Deserialize<Dictionary<int,float[][]>>(File.ReadAllText("tests/Vostok.SnowScene/slabs.json"));
        bool closePorch=false;
        SnowField Build(params int[] ids)
        {
            var points=ids.SelectMany(i=>source[i]).ToArray();
            var grid=new WeatherGrid(new WeatherRect(points.Min(p=>p[0])-2,points.Min(p=>p[1])-3,
                points.Max(p=>p[0])+2,points.Max(p=>p[1])+6),cfg.CellMetres,cfg.MaximumCells);
            // Local hull slices in weather metres from the same capture as the floors.
            if(ids.Contains(98) && ids.Contains(221)) grid.Paint(new WeatherRect(983.97f,485.12f,989.73f,487.68f),false,true);
            foreach(int id in ids)
            {
                int shape=grid.Geometry.Count;
                grid.PaintConvex(source[id].Select(p=>new Vec2(p[0],p[1])).ToArray(),true,true,
                    (1UL<<63)|((ulong)id<<32),true,-id);
                grid.Geometry.MarkSnowFoundation(shape,"CC_CW_H4");
            }
            if (closePorch)
            {
                // Negative control. Close the other end with a matching pillar.
                grid.Paint(new WeatherRect(983.76f,485.20f,984.24f,487.76f),true,false);
            }
            grid.Seal();
            return Field(SnowTopology.Build(grid));
        }
        var slope=Build(1040,1041,1042,1043);
        var under=Build(1059,1060,1061,1062,1063,1137,1986,1987);
        var wall=Build(98,118,221);
        var exposed=Build(98,118);
        closePorch=true;
        var enclosed=Build(98,118,221);
        Check(enclosed.Grid.OpticalRooms.Length>0 && wall.Grid.OpticalRooms.Length==0 &&
            !enclosed.Topology.Nodes.Any(n=>n.X>985 && n.X<989 && n.GroundY<486),
            $"open pressure hull vs closed room, optical spans={wall.Grid.OpticalRooms.Length}/{enclosed.Grid.OpticalRooms.Length}");
        foreach(var f in new[]{slope,under,wall})
            foreach(var ch in f.Topology.Chains)
                Console.WriteLine($"chain {ch.Id} {ch.Bounds.Left:F2}..{ch.Bounds.Right:F2} bottom={ch.Bounds.Bottom:F2} {ch.LeftEnd}/{ch.RightEnd}");
        static int Alpha(byte[] p,int width,int x,int y)=>p[4*(y*width+x)+3];
        byte[] joint=Render(slope,"joint",846.34f,477.39f,148);
        int[] edge=Enumerable.Range(380,200).Select(x=>Enumerable.Range(0,200).First(y=>Alpha(joint,960,x,y)>127)).ToArray();
        int maxStep=Enumerable.Range(1,edge.Length-1).Max(i=>Math.Abs(edge[i]-edge[i-1]));
        int aa=Enumerable.Range(380,200).Count(x=>Enumerable.Range(0,200).Any(y=>Alpha(joint,960,x,y) is >10 and <245));
        Check(maxStep<=2 && aa>50,$"V seam max silhouette jump={maxStep}px AA columns={aa}/200");
        // Scour a V to bare concrete. A moving four-sample cover mask left
        // full-height stripes here even on a single, correctly welded chain.
        for(int i=0;i<slope.Count;i++)
        {
            float d=Math.Clamp((MathF.Abs(slope.Topology.Nodes[i].X-846.34f)-.15f)*.34f,0,.49f);
            slope.SeedColumn(i,d,d,155);
        }
        Render(slope,"joint-scoured",846.34f,477.39f,148);
        byte[] seam=Render(slope,null,846.34f,477.39f,148,passes:new float[]{2});
        int min=Enumerable.Range(412,136).Min(x=>Alpha(seam,960,x,210));
        Check(min==255,$"scoured V 136px minimum slab alpha={min}");
        var bridge=Render(under,"truss",333.6f,487.35f,107,1160);
        var trussSolids=new[]{1059,1060,1061,1062,1063,1137,1986,1987}.Select(i=>source[i]).ToArray();
        Render(under,"truss-fixtures",333.6f,487.93f,107,1160,485,solids:trussSolids);
        Render(exposed,"wall-fixtures",989.05f,485.83f,155,solids:new[]{source[98],source[118]});
        int span=Enumerable.Range(232,676).Min(x=>Alpha(bridge,1160,x,187));
        int support=Enumerable.Range(180,42).Max(x=>Alpha(bridge,1160,x,187));
        Check(span==255 && support==0,$"truss deck min={span} solid post snow max={support}");
        Render(exposed,"wall-exposed",989.05f,485.83f,155);
        // Keep the roof as a separate case. Its real sky occlusion must not
        // erase the floor or create any translucent columns below it.
        var end=Render(wall,"wall",989.05f,485.83f,155);
        int last=Enumerable.Range(0,960).Where(x=>Alpha(end,960,x,260)>0).DefaultIfEmpty(-1).Last();
        int partial=Enumerable.Range(0,960).Count(x=>Alpha(end,960,x,260) is >0 and <255);
        int sky=Enumerable.Range(50,150).Max(y=>Enumerable.Range(410,125).Max(x=>Alpha(end,960,x,y)));
        Check(Math.Abs(last-537)<=1 && partial==0 && sky==0,$"wall last={last} partial columns={partial} air max snow alpha={sky}");
        // Independent layers expose any second AA contribution and actual coverage holes.
        var rear=Render(exposed,null,989.05f,485.83f,155,passes:new float[]{0});
        var both=Render(exposed,null,989.05f,485.83f,155,passes:new float[]{0,1});
        int twice=Enumerable.Range(0,520*200).Count(i=>{
            int k=4*(i/520*960+i%520)+3;
            return rear[k] is >0 and <255 && both[k]>rear[k]+1;
        });
        Check(twice==0 && rear.Any(b=>b==255),$"uncut silhouette double-AA pixels={twice}");
        // Do not infer the original frame's illumination, damage or fog from a PNG.
        // This is a pass-isolation experiment with known inputs.
        var skyInput=new byte[end.Length];
        var light=Enumerable.Repeat((byte)255,end.Length).ToArray();
        var mask=new byte[end.Length];
        int roomPixels=0;
        for(int y=0;y<330;y++) for(int x=0;x<960;x++)
        {
            int k=4*(y*960+x);
            skyInput[k]=(byte)(155-y/5); skyInput[k+1]=(byte)(171-y/5); skyInput[k+2]=(byte)(195-y/5); skyInput[k+3]=255;
            float wx=989.05f+(x+.5f-480)/155, wy=485.83f-(y+.5f-165)/155;
            foreach(var rect in wall.Grid.OpticalRooms)
                if(wx>=rect.Left && wx<rect.Right && wy>=rect.Bottom && wy<rect.Top)
                { mask[k+1]=255; roomPixels++; break; }
        }
        var underlay=gpu.Underlay(960,330,end,mask,light,skyInput);
        gpu.SavePng(Path.Combine(path,"wall-sky-isolation.png"));
        int jumps=0;
        for(int y=40;y<210;y++) for(int x=340;x<535;x++)
        {
            int k=4*(y*960+x);
            if(Math.Abs(underlay[k+1]-skyInput[k+1])>1 && mask[k+1]==0 && end[k+3]==0) jumps++;
        }
        Array.Clear(mask);
        for(int y=0;y<330;y++) for(int x=0;x<960;x++)
            foreach(var rect in enclosed.Grid.OpticalRooms)
                if(rect.Contains(989.05f+(x+.5f-480)/155,485.83f-(y+.5f-165)/155))
                { mask[(y*960+x)*4+1]=255; break; }
        var indoor=gpu.Underlay(960,330,end,mask,light,skyInput);
        gpu.SavePng(Path.Combine(path,"wall-room-control.png"));
        Check(indoor[(140*960+340)*4+1]==0 && underlay[(140*960+340)*4+1]>100,
              "closed-hull control black vs open porch sky");
        Check(jumps==0 && underlay[1]>0,$"SceneAlpha + BackdropUnderlay, flat illumination, optical room pixels={roomPixels}, changed clear pixels={jumps}");
    }
}
