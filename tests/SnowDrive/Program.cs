using System;
using System.IO;
using System.Reflection;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Vehicles;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Weather;
using Vostok.Weather.Snow;
internal static partial class SnowDrive
{
    const float G = 9.81f, dt = 1f/60, R = .596f, Width = .72f, Mass = 9600;
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern SuspensionSpec Suspension(float probeTravel, float restLength, float frequencyHz, float compressionDampingRatio, float reboundDampingRatio, float bumpStopLength, float bumpStopMultiplier, float maxLoadFactor, float grip);
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern VehicleSpec Vehicle(in ChassisSpec chassis, in SuspensionSpec suspension, in DrivetrainSpec drivetrain, VehicleGeometry geometry, WheeledSpec wheeled);
    static readonly VehicleDamageState Damage = new(1,1,1,1,1);
    static readonly float[] Stations = [-2.60f,1.10f,2.45f];
    internal static VehicleSpec Spec()
    {
        var g = (VehicleGeometry)RuntimeHelpers.GetUninitializedObject(typeof(VehicleGeometry));
        void Set(string name,object value) => typeof(VehicleGeometry).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance).SetValue(g,value);
        Set("TrackGaugeMetres",2f); Set("LinkPitch",.3f); Set("NominalScale",1f); Set("WidthMetres",2.5f); Set("WheelRadius",R*100);
        Set("LeftWheels",Array.ConvertAll(Stations, x=>new Vector2(x*100,(R-1.45f)*100)));
        Set("Mobility",new VehicleMobilitySpec(XElement.Parse("<Mobility type='wheeled' turnRadius='9' softRolling='1' softGrip='1' hardRolling='1'/>")));
        var d = DrivetrainSpec.FromXml(XElement.Parse("<Truck maxdriveforce='62000' maxbrakeforce='85000' gear1='7.8' gear2='4.4' gear3='2.5' gear4='1.5' gear5='1' finaldrive='7.2' peaktorque='740' trackequivalentmass='720' engineinertia='2.8' maximumpowerwatts='180000' enginedrag='70' rollingcoefficient='.016'/>"),R);
        var w = new WheeledSpec(XElement.Parse("<Wheeled contactWidthMetres='0.72' solverIterations='24' />"));
        return Vehicle(ChassisSpec.Tank,Suspension(.8f,.52f,1.55f,.6f,.78f,.17f,3.5f,4f,.75f),d,g,w);
    }
    static SnowField Field(float depth,float density)
    {
        var grid = new WeatherGrid(new WeatherRect(-55,-5,55,5),.125f,160000);
        grid.PaintConvex([new Vec2(-50,-1),new Vec2(50,-1),new Vec2(50,0),new Vec2(-50,0)],snowSurfaceId:1); grid.Seal();
        var field = new SnowField(SnowTopology.Build(grid),null);
        field.Initialize(depth,density);
        WeatherService.Grid = grid;
        return SnowRoundHarness.Publish(field);
    }
    static double picked;
    static float startX = 0;
    static bool gravity = false;
    static readonly WeatherState cold = new(){Temperature=-18, Pressure=890, Visibility=200, Humidity=.45f};
    static void Load(Vector2 p,in WheelSnowLoad load,out SnowPayload pickup)
    {
        SnowContacts.RollVehicleWheel(SnowRuntime.Field,WeatherMap.Local(p), in load, false,out pickup);
        picked += pickup.Mass;
    }
    static float StaticHeight(SnowField f,float x,float force)
    {
        Span<TyreColumn> cols=stackalloc TyreColumn[TyreColumn.Capacity];
        int n=f.ReadTyre(new Vec2(x,0),R,false,cols);
        float lo=0, hi=SnowTyreMaterial.Envelope(cols[..n]);
        for(int i=0;i<24;i++) { float m=(lo+hi)*.5f; if(SnowTyreMaterial.Reaction(cols[..n],Width,m)>force) lo=m; else hi=m; }
        return hi;
    }
    static double Ledger(SnowField f)
    {
        double m=0; for(int i=0;i<f.Count;i++)m+=f.Mass(i);
        return m+picked+f.Flights.Mass;
    }
    static (float,float) Profile(SnowField f,float depth)
    {
        double tread=0,back=0; int n=0;
        for(int i=0;i<f.Count;i++) if(f.Topology.Nodes[i].X is >= -8f and < -3f)
        {
            tread+=depth-f.HTread[i]; back+=depth-f.HBack[i]; n++;
        }
        if(n<124) throw new Exception($"bad profile {n}");
        return ((float)(tread/n),(float)(back/n));
    }
    static void Drive(SnowField f,in VehicleSpec spec,float depth,float density,float cargo,int pass, StreamWriter samples, StreamWriter summary, string mode="gas",float towN=0,float brake=0)
    {
        var world = new World(new Vector2(0,-G));
        var ground = new Body { BodyType=BodyType.Static };
        world.Add(ground,false);
        var edge = new EdgeShape(new Vector2(50,0),new Vector2(-50,0)); edge.Radius=0;
        ground.CreateFixture(edge,Category.Cat1,Category.All);
        var b = new Body {BodyType=BodyType.Dynamic};
        world.Add(b,false);
        var load=new PlanarMass(Mass,Vector2.Zero,48000);
        load.Add(cargo,new Vector2(1.7f,.75f));
        if(!load.Resolve(out float kg,out var center,out float inertia))throw new Exception("mass");
        b.Mass=kg; b.LocalCenter=center; b.Inertia=inertia;
        float sag = G/MathF.Pow(MathF.Tau*spec.Suspension.FrequencyHz,2);
        float StaticLift(int i)
        {
            float mass=kg*WheelSupportSolver.AxleShare(Stations,center.X,i), dry=Mass*WheelSupportSolver.AxleShare(Stations,0,i);
            return StaticHeight(f,Stations[i]+startX,mass*G)-sag*(mass/dry-1);
        }
        float hFront=StaticLift(0), hRear=.5f*(StaticLift(1)+StaticLift(2));
        float angle=MathF.Atan2(hRear-hFront,.5f*(Stations[1]+Stations[2])-Stations[0]);
        b.Rotation=angle;
        b.Position=new Vector2(startX,1.45f+hFront-Stations[0]*MathF.Sin(angle));
        var drive = new TrackedDriveState(); drive.Reset(); drive.WheelContacts=new WheelContact[3]; drive.WheeledEmptyMass=Mass;
        var probe = new GroundProbe();
        double beginLedger=Ledger(f); double beginPicking=picked;
        float x0=0,soil=0,plow=0,shear=0,slip=0,maxSlip=0,meanSlip3=0,first01=0,v1=0,v3=0,v5=0,x5=0;
        float frontStatic=0,overlap=0,wire=0,cut=0,back=0,frontGroundHeight=0,peakRimDelta=0;
        int nIdle=360;
        float soil12=0,plow12=0,shear12=0,when12=0;
        float firstLoadedX = float.NaN, lastLoadedX = float.NaN;
        int allAxles = 0;
        int length = mode=="gas" ? 420 : 180;
        for(int i=1-nIdle;i<=length;i++)
        {
            bool idle=i<=0;
            if(gravity)f.StepGravity(cold,dt);
            SnowContacts.BeginNativeStep(); f.BeginContactStep(false);
            WheeledDynamics.Step(b,1,1,false,world,in spec,in Damage,probe,!idle&&mode=="gas"?1:0,idle?1:brake,dt,ref drive,out var tel,mode=="gas",1);
            if(!idle && towN>0) b.ApplyLinearImpulse(new Vector2(-towN*dt,0),b.WorldCenter);
            world.Step(dt);
            picked += f.CommitContactStep().Mass;
            if(!float.IsFinite(b.Position.X+b.Position.Y+b.Rotation+drive.BeltSpeed))throw new Exception("not finite");
            if(i<0)continue;
            ref readonly WheelContact c = ref drive.WheelContacts[0];
            if (i > 0 && mode == "wheel-section" && c.SnowForce > 0 && c.SnowSinkage > 0)
            {
                if (float.IsNaN(firstLoadedX)) firstLoadedX = c.Ground.X;
                lastLoadedX = c.Ground.X;
                if ((tel.ContactMask & 7) == 7) allAxles++;
            }
            float speed=-b.LinearVelocity.X, weighted=0;
            foreach(ref readonly var wheel in drive.WheelContacts.AsSpan())
            {
                if(i>0)
                {
                    soil+=MathF.Max(0,-wheel.ResistanceImpulse*wheel.Travel/dt)*.001f;
                    plow+=wheel.PlowWork*.001f; shear+=wheel.ShearWork*.001f;
                }
                weighted+=MathF.Abs(wheel.SlipRatio)*wheel.Load/MathF.Max(1f,tel.TotalLoad);
            }
            WheeledSnow.Unpack(tel.WheelSnow,0,out float depthWire,out _,out _);
            if(i==0)
            {
                x0=b.Position.X; frontStatic=c.Load; overlap=c.SnowSinkage; wire=depthWire; frontGroundHeight=c.Point.Y;
            }
            float distance=x0-b.Position.X;
            if(i>0 && i<=180)
            {
                slip+=weighted;
                maxSlip=MathF.Max(maxSlip,weighted);
                peakRimDelta=MathF.Max(peakRimDelta,MathF.Abs(tel.DriveSlip));
            }
            if(first01==0 && speed>=.1f)first01=i*dt;
            if(i==60)v1=speed;
            if(i==180){v3=speed; meanSlip3=slip/180;}
            if(i==300){v5=speed; x5=distance;}
            if(i>0 && distance>=12 && when12==0)
            {
                (cut,back)=Profile(f,depth);
                when12=i*dt;soil12=soil;plow12=plow;shear12=shear;
            }
            samples.WriteLine($"{mode},{kg:F1},{density:F0},{pass},{i},{i*dt:F6},{distance:F6},{speed:F6},{b.Position.Y:F6},{b.Rotation:F6},{tel.EngineRpm:F2},{tel.Gear},{drive.PendingGear},{tel.BeltSpeed:F6},{tel.DriveSlip:F6},{weighted:F6},{tel.TotalTraction:F2},{tel.TotalLoad:F2},{c.Load:F2},{c.SnowForce:F2},{c.SnowSinkage:F6},{depthWire:F6},{c.Point.Y:F6},{c.SlipRatio:F6},{c.SoilResistance:F3},{soil:F6},{plow:F6},{shear:F6},{picked-beginPicking:F6},{brake:F3}");
        }
        double error=Ledger(f)-beginLedger;
        if(Math.Abs(error)>1e-5)throw new Exception($"mass budget: {error} kg/m");
        if (mode == "wheel-section")
        {
            float left = MathF.Min(firstLoadedX, lastLoadedX), right = MathF.Max(firstLoadedX, lastLoadedX);
            if (!(right - left > 2f) || allAxles < 60) throw new Exception("insufficient measured loaded axle travel");
            int marked = 0;
            for (int j = 0; j < f.Count; ++j)
            {
                ref readonly var node = ref f.Topology.Nodes[j];
                if (node.X < left + .12f || node.X > right - .12f || MathF.Abs(node.GroundY) > .02f) continue;
                if (!(f.HTread[j] < depth - .005f)) throw new Exception($"gap under actual moving wheel at {node.X:F3}");
                marked++;
            }
            if (marked < 40) throw new Exception("insufficient terrain columns");
            Console.WriteLine($"PASS actual Farseer axle section: {right-left:F3}m, {marked} consecutive marked cells, {allAxles}/{length} ticks on 3 axles, mass error {error:E1}");
            return;
        }
        if(mode=="gas"&&when12==0) throw new Exception("12m not crossed");
        string Optional(float x)=>mode=="gas"?x.ToString("F6"):"";
        summary.WriteLine($"{mode},{kg:F1},{density:F0},{pass},{brake:F3},{towN:F0},{frontStatic:F1},{overlap:F6},{wire:F6},{frontGroundHeight:F6},{Optional(first01)},{v1:F6},{v3:F6},{Optional(v5)},{Optional(x5)},{meanSlip3:F6},{maxSlip:F6},{peakRimDelta:F6},{Optional(when12)},{Optional(soil12)},{Optional(plow12)},{Optional(shear12)},{Optional(cut)},{Optional(back)},{error:G6},{x0-b.Position.X:F6},{startX:F6},{gravity}");
        if(mode=="pull") Console.WriteLine($"pull {kg:F0} rho={density:F0} brake={brake:F1} dist={x0-b.Position.X:F3}m v3={v3:F3}m/s");
        else Console.WriteLine($"{mode} {kg:F0} rho={density:F0} pass={pass} brake={brake:F1} static y={frontGroundHeight:F4}, overlap={overlap:F4}/{wire:F4}, delay={first01:F3}, v1/3/5={v1:F3}/{v3:F3}/{v5:F3}, s5={x5:F3}, slip(avg/peak)={meanSlip3:P1}/{maxSlip:P1},12m at {when12:F3} soil={soil12:F2}kj (plow={plow12:F2}) shear={shear12:F2} cut={cut:F4} back={back:F4} error={error:G3} dist={x0-b.Position.X:F3}");
    }
    static void Flip(in VehicleSpec spec)
    {
        Field(0,0);
        using var r=new StreamWriter("turn.csv");
        r.WriteLine("heading_deg,dir,axle,probe_x_m,projected_centreline_x_m");
        foreach(float yaw in new float[]{0f,60f,89.9f,90.1f,120f,180f})
        {
            var world = new World(new Vector2(0,-G));
            var ground = new Body { BodyType=BodyType.Static };
            world.Add(ground,false);
            var edge = new EdgeShape(new Vector2(50,0),new Vector2(-50,0)); edge.Radius=0;
            ground.CreateFixture(edge,Category.Cat1,Category.All);
            var b = new Body {BodyType=BodyType.Dynamic};
            world.Add(b,false);
            b.Mass=Mass; b.Inertia=48000; b.Position = new Vector2(0,1.45f);
            var drive = new TrackedDriveState(); drive.Reset(); drive.WheelContacts=new WheelContact[3]; drive.WheeledEmptyMass=Mass;
            var probe = new GroundProbe();
            float h=MathF.PI*yaw/180, dir=MathF.Sign(MathF.Cos(h));
            WheeledDynamics.Step(b,dir,1,false,world,in spec,in Damage,probe,0,1,dt,ref drive,out var tel,true,MathF.Abs(MathF.Cos(h)));
            if(tel.ContactCount!=3)throw new Exception("turn probe missed");
            for(int i=0;i<3;i++)
            {
                Vector3 p=Vector3.Transform(new Vector3(Stations[i],0,0),Matrix.CreateRotationY(h));
                if (MathF.Abs(drive.WheelContacts[i].Ground.X-p.X)>1e-4f)throw new Exception("axle projection");
                r.WriteLine($"{yaw:F1},{dir:F0},{i},{drive.WheelContacts[i].Ground.X:F6},{p.X:F6}");
            }
        }
    }
    static void ConstantAxle()
    {
        using var r=new StreamWriter("platen.csv");
        r.WriteLine("hz,density_kg_m3,slip_m_s,pass,nominal_speed_m_s,Fz_N,rolling_kj,plow_kj,soil_kj,mean_track_loss_m,mass_error_kg_m,plastic_proxy_kj,rolling_4to8_kj,plow_4to8_kj,plastic_proxy_4to8_kj");
        var storage = new TyreColumn[TyreColumn.Capacity];
        var spring = new WheelSpring[1]; var result = new WheelSupport[1]; var response = new float[1];
        const float load=31392, speed=4, depth=.4f;
        double work60=0;
        foreach(int hz in new int[]{30,60,120,240})
        foreach(float rho in new float[]{160,390})
        foreach(float slip in new float[]{0,.45f})
        {
            float dt=1f/hz;
            picked=0;
            var f=Field(depth,rho);
            double virgin=0;
            for(int pass=1;pass<=2;pass++)
            {
                double before=Ledger(f); double rolling=0,plow=0,proxy=0,centreRoll=0,centrePlow=0,centreProxy=0;
                for(int i=0;i<3*hz;i++)
                {
                    f.StepGravity(cold,dt);
                    var bed=new Vec2(-i*speed*dt,0);
                    int n=f.ReadTyre(bed,R,false,storage);
                    spring[0]=new WheelSpring{Rest=.52f,Length=.1f,MaxTravel=.65f,Rate=1e6f,Maximum=load,Support=1,Width=Width,TravelX=-speed,ColumnCount=n};
                    WheelSupportSolver.Solve(spring,response,storage,result,dt);
                    var c=result[0];
                    if(MathF.Abs(c.Load-load)>1)throw new Exception("force outside platen tolerance");
                    bool interior = i>=hz && i<2*hz;
                    foreach(ref readonly var col in storage.AsSpan(0,n))
                    {
                        float dz=SnowTyreMaterial.PermanentStroke(col.Depth,col.Stroke(c.Height));
                        double plastic=Width*col.Length*dz*.5*(col.Yield+col.Pressure(c.Height))*.001;
                        proxy+=plastic;
                        if(interior)centreProxy+=plastic;
                    }
                    rolling+=c.Rolling*speed*dt*.001; plow+=c.Plowing*speed*dt*.001;
                    if(interior)
                    {
                        centreRoll+=c.Rolling*speed*dt*.001;
                        centrePlow+=c.Plowing*speed*dt*.001;
                    }
                    var patch = new WheelSnowLoad(c.HalfLength,Width,c.SnowLoad,dt,c.Sinkage,slip,c.Traction*slip*dt,speed*dt,c.Plowing*speed*dt,new Vec2(0,1),-1,ResolvedTyre:true,TyreRadius:R);
                    SnowContacts.RollVehicleWheel(f,bed,in patch,false,out SnowPayload pickup);
                    picked+=pickup.Mass;
                }
                double error=Ledger(f)-before;
                if(Math.Abs(error)>1e-5)throw new Exception("platen mass ledger");
                if(pass==1)virgin=rolling+plow;
                else if(!(rolling+plow < virgin))throw new Exception("repeat costs more than virgin lane");
                if(pass==1 && rho==160 && slip==0) {
                    if(hz==60)work60=rolling;
                    if(hz>60 && Math.Abs(rolling/work60-1)>.05)throw new Exception($"crush work did not converge: hz={hz} rho={rho} slip={slip} pass={pass} rolling={rolling:R} work60={work60:R} error={100*(rolling/work60-1):F3}% limit=5%");
                }
                r.WriteLine($"{hz},{rho:F0},{slip:F2},{pass},{speed:F2},{load:F0},{rolling:F5},{plow:F5},{rolling+plow:F5},{Profile(f,depth).Item1:F6},{error:G6},{proxy:F5},{centreRoll:F5},{centrePlow:F5},{centreProxy:F5}");
            }
        }
    }
    static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        ConvertUnits.SetDisplayUnitToSimUnitRatio(100);
        SnowRoundHarness.Start(27);
        var spec = Spec();
        var owner = new object();
        WeatherBridge.PublishSnow(owner, p=>default);
        WeatherBridge.PublishWheelLoad(owner, Load);
        Console.WriteLine($"engine {typeof(World).Assembly.GetName().Version}, unit {ConvertUnits.ToDisplayUnits(1f)}, authority {WeatherService.Authority.ToString().ToLowerInvariant()}; no wind, no re-deposition from tyres, gravity option {(Array.IndexOf(args,"--gravity")>=0).ToString().ToLowerInvariant()}");
        if (Array.IndexOf(args,"--wheel-section") >= 0)
        {
            using var sink = new StreamWriter(Stream.Null);
            var f=Field(.4f,160f);
            Drive(f,in spec,.4f,160f,0,1,sink,sink,"wheel-section",35000f);
            return;
        }
        Flip(in spec);
        ConstantAxle();
        gravity=Array.IndexOf(args,"--gravity")>=0;
        bool offsets=Array.IndexOf(args,"--offsets")>=0;
        string stem=gravity?"gravity-":"";
        stem += offsets?"offset-":"";
        using var s=new StreamWriter(offsets?Stream.Null:File.Create(stem+"trajectory.csv")); using var a=new StreamWriter(stem+"summary.csv");
        s.WriteLine("mode,mass_kg,density_kg_m3,pass,tick,time_s,distance_m,speed_m_s,body_y_m,pitch_rad,rpm,gear,pending_gear,rim_m_s,delta_m_s,abs_slip_load_weighted,traction_N,total_load_N,front_N,front_snow_N,front_overlap_m,front_wire_m,front_y_m,front_slip,front_soil_res_N,soil_work_kj,plow_work_kj,shear_work_kj,picked_kg_m,brake");
        a.WriteLine("mode,mass_kg,density_kg_m3,pass,brake,pull_N,static_front_N,static_overlap_m,static_wire_m,static_y_front_m,first_0p1m_s_s,v1_m_s,v3_m_s,v5_m_s,d5_m,mean_abs_slip_0to3s,max_abs_slip_0to3s,max_delta_m_s_0to3s,first_12m_s,soil12_kj,plow12_kj,shear12_kj,mean_track_loss12_m,mean_back_loss12_m,mass_error_kg_m,total_distance_m,start_x_m,snow_gravity");
        for(int origin=0; origin<(offsets?8:1);origin++)
        foreach(float cargo in new float[]{0,5400})
        foreach(float rho in new float[]{0,160,390})
        {
            if(offsets && rho==0)continue;
            startX=.005f*origin;
            float depth=rho==0?0:.4f;
            picked=0; var f=Field(depth,rho);
            Drive(f,in spec,depth,rho,cargo,1,s,a);
            if(rho>0)Drive(f,in spec,depth,rho,cargo,2,s,a);
        }
        foreach(float rho in new float[]{0,160,390})
        foreach(float brake in new float[]{0,1})
        {
            if(offsets)continue;
            float depth=rho==0?0:.4f; picked=0;
            Drive(Field(depth,rho),in spec,depth,rho,0,1,s,a,"pull",20000,brake);
        }
        Console.WriteLine("pass all runs, mass ledger within 1e-5 kg/m");
    }
}
