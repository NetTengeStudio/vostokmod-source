using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Collision.Shapes;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework;
using Vostok.Vehicles;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using System;
using System.IO;
using System.Collections.Generic;
using static DriveInput;

internal static partial class SnowDrive{
    static float mass = Mass, inertia = 48000, height = 1.45f, scale = 1;
    static Vector2 center;
    internal static VehicleSpec Configure(string[] args) {
        if(args.Length==0 || args[0]!="--vehicle")return Spec();
        string root=Path.GetFullPath(args[1]);
        var entry=XDocument.Load(Path.Combine(root,"Data","VehicleModels.xml")).Root.Elements("Model").Single(x=>(string)x.Attribute("id")=="c4310");
        var model=new VehicleGeometry(entry,root);
        Set(typeof(VehicleModelCatalog),"models",new Dictionary<string,VehicleGeometry>{{"c4310",model}});
        var xml=XDocument.Load(args[2]).Descendants("Vehicle").Single(x=>(string)x.Attribute("geometry")=="c4310");
        var spec=VehicleSpec.FromXml(new ContentXElement(null,xml));
        mass=(float)xml.Attribute("massKg");
        scale=model.NominalScale;
        height=(model.WheelRadius-model.Wheel(0,false).Y)*scale/100;
        var fixtures=xml.Elements("BodyFixture").Select(f=>new VehicleBodyFixtureSpec(
            (float)f.Attribute("xDisplay"),(float)f.Attribute("yDisplay"),(float)f.Attribute("widthDisplay"),(float)f.Attribute("heightDisplay"),default,
            f.Elements("Vertex").Select(v=>new Vector2((float)v.Attribute("xDisplay"),(float)v.Attribute("yDisplay"))).ToArray(),
            (float)f.Attribute("massShare"))).ToArray();
        Check(VehicleMassProperties.Calculate(fixtures,mass,scale/100,1,out center,out inertia),"mass properties");
        Console.WriteLine($"c4310 mass={mass} inertia={inertia} center={center.X},{center.Y} scale={scale} height={height} gauge={model.TrackGaugeMetres}");
        return spec;
    }
    static World Ground(float angle=0) {
        var world=new World(new Vector2(0,-G));
        Set(typeof(GameMain),"world",world);
        var ground = new Body { BodyType=BodyType.Static };
        world.Add(ground,false);
        var lane=200f*new Vector2(MathF.Cos(angle),MathF.Sin(angle));
        var edge = new EdgeShape(lane,-lane); edge.Radius=0;
        ground.CreateFixture(edge,Category.Cat1,Category.All);
        return world;
    }
    static Body BodyFor(World world,Item item,float x,float angle=0,float speed=0) {
        var b = new Body { BodyType=BodyType.Dynamic };
        world.Add(b,false);
        Set(item,"scale",scale); b.Mass=mass; b.LocalCenter=center; b.Inertia=inertia;
        b.Position=new Vector2(x,height); b.Rotation=angle;
        b.LinearVelocity = b.GetWorldVector(-Vector2.UnitX)*speed;
        var physics=Blank<PhysicsBody>(); Set(physics,"FarseerBody",b); Set(physics,"isEnabled",true);
        physics.Dir=1;
        Set(item,"body",physics);return b;
    }
    static TrackedDriveState Resting(){
        var q = new TrackedDriveState();
        q.Reset(); q.WheeledEmptyMass=mass; q.WheeledEmptyCenter=center; q.WheelContacts=new WheelContact[3];
        return q;
    }
    static void Tow(Item cab,Controller controller,VehicleSpec spec) {
        var world=Ground();
        var trailer=Blank<Item>();
        Set(trailer,"scale",1f);Set(trailer,"ID",(ushort)2); Set(trailer,"condition",100f);
        var a=BodyFor(world,cab,0); var b=BodyFor(world,trailer,17.8f);
        var cable=Blank<Item>();Set(cable,"condition",100f); Set(cable,"ID",(ushort)3);
        var specLine=Blank<VostokVehicleTowCableComponent>();
        Set(specLine,"item",cable); Set(specLine,"Stiffness",160000f); Set(specLine,"Damping",40000f); Set(specLine,"BreakingForce",500000f);
        Set(cable,"componentsByType",new Dictionary<Type,List<ItemComponent>>{{typeof(VostokVehicleTowCableComponent),[specLine]}});
        Set(cable,"linkedTo",new List<MapEntity>());
        var plugin=Blank<Vostok.Vehicles.Plugin>(); var fleet=Blank<VehicleFleet>();var store=new VehicleFleetStore();
        Set(plugin,"fleet",fleet);Set(fleet,"store",store);Set(typeof(Vostok.Vehicles.Plugin),"activeInstance",plugin);
        var ha=store.Vehicles.Add(cab.ID); var hb=store.Vehicles.Add(trailer.ID);
        var rope=new VehicleTowService.Tether{A=cab,B=trailer,Cable=cable,Length=12,GenerationA=ha,GenerationB=hb,
            AnchorA=new Vector2(320,-50)/scale, AnchorB=new Vector2(-320,-50)/scale};
        VehicleTowService.Tethers[0]=rope;
        var drive=Resting(); var idle=Resting();
        var probe=store.GroundProbe;
        float peak=0; int first=-1;
        using var r=new StreamWriter("tow.csv");
        r.WriteLine("tick,brake,lead_x,trail_x,lead_v,trail_v,tension_n");
        for (int i=1;i<=480;i++){
            if(i==241) Set(cable,"condition",0f);
            float stop=VehicleTowService.UnoccupiedBrake(trailer,ref idle);
            if(stop==0 && first<0)first=i;
            WheeledDynamics.Step(cab,in spec,in Damage,probe,1,0,dt,ref drive,out _,true,1);
            WheeledDynamics.Step(trailer,in spec,in Damage,probe,0,stop,dt,ref idle,out _,false,1);
            VehicleTowService.Step(dt);
            world.Step(dt);
            float tension=VehicleTowService.Tethers[0].Tension*500000f;
            peak=Math.Max(peak,tension);
            if(i==1)Check(stop==1 && tension==0,"slack cable");
            if(i==240) {
                Check(first>1 && peak>1000 && peak<500000 && stop==0 && 17.8f-b.Position.X>5,"tow did not roll");
                Set(controller,"user",null);
                Check(VehicleTowService.UnoccupiedBrake(trailer,ref idle)==1,"driverless lead");
                Set(controller,"user",Character.Controlled);
                VehicleTowService.Tethers[0].GenerationB++;
                Check(VehicleTowService.UnoccupiedBrake(trailer,ref idle)==1,"stale cable");
                VehicleTowService.Tethers[0].GenerationB=hb;
                VehicleTowService.Remove(cable.ID);
                Check(VehicleTowService.UnoccupiedBrake(trailer,ref idle)==1,"detached brake");
                VehicleTowService.Tethers[0]=rope;
            }
            if(i>=241)Check(stop==1 && VehicleTowService.Tethers[0].Cable==null,"broken cable");
            if(i==480)Check(MathF.Abs(b.LinearVelocity.X)<.001f,"stop after cable loss");
            if(i==240 || i==241 || i==480)Console.WriteLine($"tow tick={i} first={first} peak={peak:F2} x={17.8f-b.Position.X:F4} v={-b.LinearVelocity.X:F3} stop={stop}");
            r.WriteLine($"{i},{stop},{a.Position.X},{b.Position.X},{-a.LinearVelocity.X},{-b.LinearVelocity.X},{tension}");
        }
    }
    static void Grade(Item item,VehicleSpec spec) {
        foreach(float degrees in new float[]{0,16.7f,28.3f,-16.7f,-28.3f}) {
            float angle=degrees*MathF.PI/180;
            var world=Ground(angle);var b=BodyFor(world,item,0,angle);
            var n=new Vector2(-MathF.Sin(angle),MathF.Cos(angle));
            var lane=new Vector2(n.Y,-n.X);
            b.Position=n*height;
            var drive=Resting();var probe=new GroundProbe();
            float x0=0;
            for(int i=1;i<=720;i++) {
                float stop=VehicleTowService.UnoccupiedBrake(item,ref drive);
                WheeledDynamics.Step(item,in spec,in Damage,probe,0,stop,dt,ref drive,out _,false,1);
                world.Step(dt);
                if(i==120)x0=Vector2.Dot(b.Position,lane);
            }
            Console.WriteLine($"grade={degrees} gap={Vector2.Dot(b.Position,lane)-x0:F6} v={Vector2.Dot(b.LinearVelocity,lane):F6} angle={b.Rotation:F4}");
            Check(MathF.Abs(Vector2.Dot(b.Position,lane)-x0)<.001f && b.LinearVelocity.Length()<.001f,"parking creep");
        }
    }
    readonly record struct Sample(Vector2 Position,Vector2 Velocity,float Pitch,float Yaw,float GroundSpeed,float Rim,float Rpm,float Brake,sbyte Gear);
    internal static void Controls(Item item,Controller controller,VostokVehicleComponent tracked) {
        ConvertUnits.SetDisplayUnitToSimUnitRatio(100);
        Grade(item,tracked.Spec);
        Tow(item,controller,tracked.Spec);
        var owner = new object();
        WeatherBridge.PublishSnow(owner, p=>default);
        WeatherBridge.PublishWheelLoad(owner, Load);
        using var rows=new StreamWriter("controls.csv");
        rows.WriteLine("case,tick,throttle,brake,steer,x,y,vx,vy,pitch,yaw,rpm,rim,gear,ground,contact,depth");
        foreach(string name in new[]{"drive","fast","auto","tap","cancel","reverse","brake","coast","initial","restart","loose"}) {
            bool rolling=name is "fast" or "reverse" or "brake" or "coast";
            int first=name=="fast"?0:rolling || name=="initial" ? 1 : -359, last=name=="auto" ? 900:name=="cancel" ? 720:name=="brake" ? 360:240;
            var samples=new Sample[last-first+1];
            for(int path=0;path<2;path++){
                bool prediction=path==1;
                var field=Field(name=="loose"?.4f:0,160);
                var world=Ground();
                var b=BodyFor(world,item,0,speed:name=="fast"?11:rolling?8:0);
                var fleet=new VehicleFleetStore(); var h=fleet.Vehicles.Add(item.ID);
                ref var hot=ref fleet.Hot[0]; hot.Spec=tracked.Spec; hot.ResetHotRuntime(); hot.Drive=Resting();
                var steering=new VehicleSteeringState(); Set(tracked,"Steering",steering);
                fleet.Refs[0].Item=item; fleet.Refs[0].Driver=controller; fleet.Refs[0].Tracked=tracked;
                var client=new VehicleClientReplication(fleet,new VehicleBodySystem(fleet));
                int delay=-1,stopAt=-1,reverseAt=-1;
                float peak=0,maxPitch=0,stoppedAt=0,x0=0;
                for(int i=first;i<=last;i++){
                    Keys key=name switch {
                        "fast" when i==0 => Keys.None,
                        _ when i<=0 => Keys.Space,
                        "fast" or "auto" or "initial" or "cancel" when i==1 => Keys.T,
                        "cancel" when i>80 && i<=150 => Keys.Space,
                        "fast" or "auto" or "initial" or "cancel" or "coast" => Keys.None,
                        "reverse" => Keys.S, "brake" => Keys.Space,
                        "tap" when i==151 => Keys.D, "tap" when i>151 => Keys.None,
                        _ => Keys.W};
                    if(i==1 && name=="fast")Check(hot.Telemetry.ContactCount>=2 && hot.Telemetry.AverageGroundSpeed>9.5f,"fast telemetry");
                    KeysDown(key);
                    if(name=="loose")field.StepGravity(cold,dt);
                    bool run=name!="restart" || i>0;
                    tracked.Ignition.Remote(run ? VehicleIgnitionState.Running : VehicleIgnitionState.Off);
                    float gas=0,brake=0,turn=0;
                    if(prediction)client.StepMultiplayerClient(0,ref hot,item,controller,11,in Damage,dt);
                    else {
                        Check(VehicleInputSampler.TrySample(item,controller,out var g,out var s,out var t),"no driver");
                        Check(fleet.Vehicles.SetInput(h,g,s*(1f/255),t),"store");
                        gas=run ? fleet.Vehicles.GetThrottle(0):0; brake=fleet.Vehicles.GetBrake(0);turn=fleet.Vehicles.GetSteering(0);
                        steering.ResolveControls(ref turn,ref gas,ref brake,1,true,run,in hot.Telemetry);
                        tracked.Interaction.HoldForTraversal(ref gas,ref turn,ref brake,1);
                        WheeledDynamics.Step(item,in hot.Spec,in Damage,fleet.GroundProbe,gas,brake,dt,ref hot.Drive,out hot.Telemetry,run,steering.Projection);
                        steering.Step(item,turn,gas,brake,run,in Damage,in hot.Spec.Drivetrain,ref hot.Drive,in hot.Telemetry,dt);
                    }
                    if(b.LocalCenter.X!=item.body.Dir*center.X) {
                        hot.Drive.WheeledEmptyCenter=new Vector2(item.body.Dir*center.X,center.Y);
                        b.LocalCenter=hot.Drive.WheeledEmptyCenter; b.Inertia=inertia;
                    }
                    world.Step(dt);
                    var sample=new Sample(b.Position,b.LinearVelocity,b.Rotation,steering.Heading,hot.Telemetry.AverageGroundSpeed,hot.Drive.BeltSpeed,hot.Drive.EngineRpm,hot.Telemetry.Brake,hot.Drive.Gear);
                    Check(float.IsFinite(sample.Position.X+sample.Position.Y+sample.Rim+sample.Pitch+sample.Yaw),"nonfinite state");
                    if(prediction) {
                        if(sample!=samples[i-first])throw new Exception($"prediction mismatch: {name} tick {i}");
                        continue;
                    }
                    samples[i-first]=sample;
                    float v=-b.LinearVelocity.X;
                    if(i==0)x0=b.Position.X;
                    if(i<=0)continue;
                    if(name is "fast" or "initial")Check(gas==0 && turn==0,"unavailable auto turn");
                    if(name=="cancel" && i>80)Check(gas==0,"auto turn resumed after brake");
                    if(name=="reverse" && i==1)Check(sample.Brake==1 && sample.Gear==0,"reverse must brake first");
                    if(name=="reverse" && sample.Gear<0)Check(sample.GroundSpeed<.06f,"premature reverse");
                    if(delay<0 && v>=.05f)delay=i;
                    if((name is "drive" or "restart" or "loose") && delay>0)Check(v>=.05f,"stalled launch");
                    if(stopAt<0 && v<.05f){stopAt=i;stoppedAt=x0-b.Position.X;}
                    if(reverseAt<0 && sample.Gear<0 && sample.GroundSpeed<-.1f)reverseAt=i;
                    peak=Math.Max(peak,MathF.Abs(sample.Yaw));maxPitch=Math.Max(maxPitch,MathF.Abs(b.Rotation));
                    rows.WriteLine($"{name},{i},{gas},{brake},{turn},{b.Position.X},{b.Position.Y},{b.LinearVelocity.X},{b.LinearVelocity.Y},{b.Rotation},{sample.Yaw},{sample.Rpm},{sample.Rim},{sample.Gear},{sample.GroundSpeed},{hot.Telemetry.ContactCount},{hot.Drive.DepthSpeed}");
                }
                if(prediction)continue;
                switch(name){
                    case "drive": case "restart": Check(delay is >0 and <=6,"slow response"); break;
                    case "loose": Check(delay is >0 and <=20 && -b.Position.X>3 && -b.LinearVelocity.X>1,"loose snow"); break;
                    case "auto": Check(peak>3.14f && MathF.Abs(b.LinearVelocity.X)<.01f && maxPitch<.08f,"auto turn"); break;
                    case "tap": Check(peak is >0 and <.02f && MathF.Abs(steering.Heading)<.001f,"latched turn"); break;
                    case "reverse": Check(stopAt>0 && reverseAt>stopAt && b.LinearVelocity.X>1,"reverse"); break;
                    case "brake": Check(stopAt>0 && stoppedAt>3 && stoppedAt<8 && MathF.Abs(b.LinearVelocity.X)<.001f,"brake"); break;
                    case "coast": Check(-b.LinearVelocity.X is >6 and <8,"coast"); break;
                    case "fast": case "initial": Check(peak==0,"forbidden turn"); break;
                }
                Console.WriteLine($"{name} first 0.05={delay} stop={stopAt} reverse={reverseAt} peak={peak:F4} max pitch={maxPitch:F5} heading={steering.Heading:F4} stop distance={stoppedAt:F2} speed={-b.LinearVelocity.X:F3}");
            }
            Console.WriteLine($"pass {name} prediction parity {samples.Length} ticks");
        }
    }
}
