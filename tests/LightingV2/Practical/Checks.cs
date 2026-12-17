using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Vostok.Rendering.LightingV2;
using Vostok.Vehicles;
using Vostok.Vehicles.Physics;
using Vostok.Weather;

internal static class PracticalChecks
{
    static int checks;static void Check(bool v,string label){checks++;if(!v)throw new Exception(label);}
    static C4310Inputs on=new(C4310Key.Run,1,true,.2f,false,false,true,false,false);
    static WeatherGrid Grid()=>new(new WeatherRect(-100,-100,100,100),1,100000);
    static LightView View(WeatherGrid g,ulong f=1,LightQuality q=LightQuality.Ultra)=>new(f,321,199,0,0,new(-80,50),new(160,0),new(0,-100),
        new(-100,-100,100,100),f/60d,1f/60,q,LightPath.LinearHalf,default,default,g);
    static C4310DrawPose Pose(float x=0,float y=0,float pitch=0,float yaw=0,float scale=.5f,double ox=0,double oy=0)
    {
        if(!C4310DrawPose.TryMake(new(x,y),100,ox,oy,scale,pitch,Matrix.CreateRotationY(yaw),out var pose))throw new Exception("pose fixture");
        return pose;
    }
    static string Txt(Vector3 p)=>FormattableString.Invariant($"{p.X} {p.Y} {p.Z}");
    static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    sealed class Scene : IC4310Scene
    {
        public int Reads;internal C4310Observation[] Trucks=Array.Empty<C4310Observation>();
        public int Read(in LightView v,in C4310Domain d,C4310PortProfile p,Span<C4310Observation> output,ref C4310Coverage c)
        {
            Reads++;c.Trucks=Trucks.Length; if(Trucks.Length>output.Length)return -1;
            Trucks.AsSpan().CopyTo(output); return Trucks.Length;
        }
    }
    static XElement Fixture(string src,string root)
    {
        // Deliberately synthetic: these are NOT assets, coordinates or measured optical geometry of a truck.
        var doc=XElement.Load(src); int i=0;
        var ids=new[]{"dipped","dipped","warning","cabin","gauges","red-tail","red-tail","red-stop","red-stop","backing","hot-pipe"};
        foreach(var m in doc.Elements("Mount")) {
            m.SetAttributeValue("origin","authored"); m.SetAttributeValue("xyz",Txt(i is 3 or 4 ? new Vector3(i==3 ? -.25f:.25f,0,0):new Vector3(-8+i*2,4,0)));m.SetAttributeValue("optic",ids[i]);
            m.SetAttributeValue("nativeOwnerTag","test.port."+i); if(i==2)m.SetAttributeValue("turnsPerSecond","1");i++;
        }
        var rig=new XElement("Rig",new XAttribute("topology","authored-complete-closed"),new XAttribute("front","model+z"),
          new XAttribute("nominalScale",".5"),new XAttribute("referenceYawDeg","0"),new XAttribute("yawToleranceDeg","30"));
        foreach(var (key,name) in new[]{("prefab","test-prefab.bin"),("mesh","test-mesh.bin"),("lod","test-lod.bin")}) {
            File.WriteAllText(Path.Combine(root,name),"SYNTHETIC-"+key); rig.SetAttributeValue(key+"File",name);rig.SetAttributeValue(key+"Sha256",Hash(Path.Combine(root,name)));
        }
        float[] p={-3,-1,1,3};
        for(int y=0;y<3;y++)for(int x=0;x<3;x++) {
            Vector3 a=new(p[x],p[y],0),b=new(p[x+1],p[y],0),c=new(p[x+1],p[y+1],0),d=new(p[x],p[y+1],0);
            string mat=x==1&&y==1 ? "cab-air":x==1&&y==2?"glass":"steel";
            void Face(Vector3 A,Vector3 B,Vector3 C){var f=new XElement("Face", new XAttribute("class",mat),new XAttribute("a",Txt(A)),
                new XAttribute("b",Txt(B)),new XAttribute("c",Txt(C)),new XAttribute("roughness",".4"));if(mat=="glass")f.SetAttributeValue("transmission",".62");rig.Add(f);}
            Face(a,b,c);Face(a,c,d);
        }
        doc.Add(rig);return doc;
    }
    static void Invalid(Action a,string name){try{a();}catch(InvalidDataException){Check(true,name);return;}throw new Exception("mutation accepted: "+name);}
    static C4310Observation Obs(object id,ushort number,C4310DrawPose pose,C4310Inputs? input=null,int native=0,C4310Block block=C4310Block.None)=>
        new(id,number,pose,block,native,true,input??on);
    static void Profiles(string repo,string root,WeatherGrid grid,out C4310PortProfile full)
    {
        string config=Path.Combine("Content","Vehicles","LightingV2","C4310Lights.xml");
        string path=Path.Combine(repo,config);var p=C4310PortProfile.Load(repo); var miss=C4310PortProfile.Load(Path.Combine(root,"absent"));
        Check(p.Status==C4310ProfileStatus.HistoricalOnly && p.Mounts.Length==2 && p.Faces.Length==0 && p.Present==0,"shipping no invented mounts or geometry");
        Check(miss.Status==C4310ProfileStatus.Missing,"missing");
        Check(!p.Mounts[0].Verified && p.Mounts[0].Local==new Vector3(-784,68,-174) && !p.Mounts[1].Verified,"historical provenance");
        foreach(var profile in new[]{miss,p}) {
            var sc=new Scene();using var obj=new C4310Practicals(profile,sc);IPracticalV2 api=obj;
            var none=api.Collect(View(grid),Span<LightEmitter>.Empty,Span<LightFace>.Empty);Check(!none.Overflow && none.Emitters==0 && none.Faces==0,"no truck may not block station");
            sc.Trucks=new[]{Obs(new(),12,Pose())};
            var blocked=api.Collect(View(grid,2),Span<LightEmitter>.Empty,Span<LightFace>.Empty);
            Check(blocked.Overflow && blocked.Emitters==0 && blocked.Faces==0 && obj.Coverage.Block==C4310Block.MissingGeometry && obj.Coverage.MissingGeometry==1,"unknown cab fails whole frame");
        }
        var x=Fixture(path,root);var file=Path.Combine(root,config);Directory.CreateDirectory(Path.GetDirectoryName(file));x.Save(file);
        full=C4310PortProfile.Load(root);Check(full.Status==C4310ProfileStatus.Pinned && full.Faces.Length==18 && full.Verified==2047,"pinned synthetic profile");
        Check(full.Accepts(full.PrefabFile,full.PrefabFile,full.MeshFile,.5f,Matrix.Identity),"active files and pose");
        Check(!full.Accepts(full.PrefabFile+"x",full.PrefabFile,full.MeshFile,.5f,Matrix.Identity),"foreign prefab");
        Check(!full.Accepts(full.PrefabFile,full.PrefabFile,full.MeshFile,.75f,Matrix.Identity),"foreign scale");
        Check(!full.Accepts(full.PrefabFile,full.PrefabFile,full.MeshFile,.5f,Matrix.CreateRotationY(.8f)),"unsupported yaw");
        Check(full.Accepts(full.PrefabFile,full.PrefabFile,full.LodFile,.5f,Matrix.CreateRotationY(.35f)),"real selected LOD pin");
        void Reject(Action<XElement> change,string label){var y=new XElement(x);change(y);Invalid(()=>C4310PortProfile.Parse(y,root),label);}
        Reject(y=>y.Element("Rig").SetAttributeValue("meshSha256",new string('F',64)),"pin mismatch");
        Reject(y=>y.Element("Rig").SetAttributeValue("meshFile","../bogus"),"escaping asset");
        Reject(y=>y.Element("Rig").Elements("Face").First(f=>(string)f.Attribute("class")=="glass").Remove(),"open cabin seam");
        Reject(y=>y.Element("Rig").Add(new XElement(y.Element("Rig").Element("Face"))),"duplicate face");
        Reject(y=>y.Element("Rig").Element("Face").SetAttributeValue("a","4 2 .3"),"nonplanar fake aperture");
        Reject(y=>y.Elements("Mount").Skip(1).First().SetAttributeValue("xyz",(string)y.Element("Mount").Attribute("xyz")),"same physical port twice");
        Reject(y=>y.Element("Optic").SetAttributeValue("linearPower","1 NaN 0"),"invalid flux");
        Reject(y=>y.Element("Controls").SetAttributeValue("highBeam","linked-toggle"),"unbound switch");
        File.AppendAllText(full.MeshFile,"changed");Check(C4310PortProfile.Load(root).Status==C4310ProfileStatus.Invalid,"invalid optical bundle withheld");File.WriteAllText(full.MeshFile,"SYNTHETIC-mesh");
        Console.WriteLine("profile gates: released XML = 2 historical heads disabled, no rig; fixture=3 pinned artificial files/18 triangles/11 ports; invalid mutations rejected");
    }
    static void Circuit(C4310PortProfile p)
    {
        var c=new C4310LampCircuit();var crank=on with {Key=C4310Key.Crank};
        for(ulong f=1;f<=120;f++)c.Step(f,1f/60,crank,2047);
        float cr=c.Voltage;Check(cr>.55f && cr<.70f,"crank sag");
        for(ulong f=121;f<=360;f++)c.Step(f,1f/60,on,2047);
        float v=c.Voltage,hot=c.Heat(C4310Port.HeadLeft);Check(v>.94f && hot>.88f,"running");
        var demand=on with {EngineLoad=1,ElectricalHealth=.54f,Brake=true,Reverse=true};
        for(ulong f=361;f<=600;f++)c.Step(f,1f/60,demand,2047);
        float dmg=c.Voltage;Check(dmg>.45f && dmg<.52f && c.Heat(C4310Port.BrakeLeft)>.08f,"damped load and damage");
        float heat=c.Heat(C4310Port.BrakeLeft);c.Step(600,.1f,default,2047);Check(c.Heat(C4310Port.BrakeLeft)==heat,"same frame id");
        c.Step(601,0,default,2047);Check(c.Heat(C4310Port.BrakeLeft)==heat,"pause");
        c.Step(602,float.NaN,default,2047);Check(c.Heat(C4310Port.BrakeLeft)==heat,"invalid dt");
        var c1=c;var c2=c;c1.Step(603,9,default,2047);c2.Step(603,.1f,default,2047);Check(c1.Voltage==c2.Voltage,"dt cap");
        for(ulong f=604;f<=1200;f++)c.Step(f,1f/60,default,2047);
        Check(c.Voltage<1e-8 && c.Heat(C4310Port.HeadLeft)<1e-8 && c.Heat(C4310Port.Exhaust)<1e-8,"disabled never recharges");
        float Pick(int hz){var t=new C4310LampCircuit();for(ulong f=1;f<=(ulong)hz;f++)t.Step(f,1f/hz,on,2047);return t.Heat(C4310Port.HeadLeft);}
        float h30=Pick(30),h60=Pick(60),h144=Pick(144);Check(Math.Abs(h144-h30)<.003,"filament rate consistency");
        Check(!C4310DrawPose.TryMake(default,100,0,0,.5f,0,default,out _),"singular vehicle pose");
        Check(!C4310DrawPose.TryMake(default,100,0,0,.5f,0,Matrix.CreateScale(1,1,-1),out _),"reflected 3D matrix is not vehicle yaw");
        var mount=p.Mounts.First(m=>m.Port==C4310Port.HeadLeft);
        var pose=Pose(1000100,2000200,.23f,.25f,.5f,10000,20000);
        var other=Pose(100,200,.23f,.25f,.5f); Check(Vector2.Distance(pose.Point(mount.Local),other.Point(mount.Local))<1e-6f,"double origin once");
        var expected3=Vector3.Transform(mount.Local,Matrix.CreateRotationY(.25f));var expected=new Vector2(1,2)+Vector2.TransformNormal(new(expected3.X*.005f,expected3.Y*.005f),Matrix.CreateRotationZ(.23f));
        Check(Vector2.Distance(pose.Point(mount.Local),expected)<1e-6f,"rotated + scaled point");
        var lowPose=Pose(pitch:.30f);Check(C4310Photometry.Describe(5,mount,on,lowPose,0,1,out var l),"low");
        Check(C4310Photometry.Describe(5,mount,on with {HighBeam=true},lowPose,0,1,out var h) && l.Id==h.Id && h.Kind==PracticalKind.HighBeam && h.Range>l.Range && h.InnerCos>l.InnerCos,"one switched head");
        Check(!C4310Photometry.Describe(5,mount,on,Pose(yaw:MathF.PI/2),0,1,out _),"no end-on down cone");
        Check(C4310Photometry.Describe(5,mount,on,Pose(yaw:MathF.PI),0,1,out var opposite) && opposite.Aim.X>.9,"handedness");
        var beacon=p.Mounts.First(m=>m.Port==C4310Port.Beacon);int accepted=0,denied=0;
        Vector2 a=default,b=default;
        for(int i=0;i<200;i++){if(C4310Photometry.Describe(17,beacon,on,Pose(),1e9+i*.005,1,out var be)){accepted++;if(be.Aim.X<0)a=be.Aim;else b=be.Aim;}else denied++;}
        Check(accepted>0 && denied>0 && a.X<-.9 && b.X>.9,"physical rotor enters/exits both sides");
        double t=C4310Photometry.Turns(1e9,.85,65);Check(t>=0 && t<1 && t!=C4310Photometry.Turns(1e9+.01,.85,65),"long double time");
        foreach(float radius in new[]{.04f,.05f,.1f,.5f}){var rgb=C4310Photometry.BoundPower(new(31,18,4),radius);
            Check(rgb.X/(radius*radius)<=769 && Math.Abs(rgb.X/rgb.Y-31f/18)<.00001,"finite HDR bound conserves hue");}
        Console.WriteLine(FormattableString.Invariant($"circuit: crank={cr:F6} running={v:F6} load+health54%={dmg:F6}; heat(30/60/144Hz)={h30:F6}/{h60:F6}/{h144:F6}; beacon accepted={accepted}/200, clipped out-of-section={denied}"));
    }
    static void Inventory(C4310PortProfile p,WeatherGrid g)
    {
        var a=new object();var b=new object();
        C4310Observation sa=Obs(a,18,Pose(-1800),on with{Brake=true,Reverse=true,EngineLoad=.92f,BeaconOn=true});
        C4310Observation sb=Obs(b,6,Pose(1800),on with{Brake=true,Reverse=true,EngineLoad=.92f,BeaconOn=true});
        var s1=new Scene{Trucks=new[]{sa,sb}};var s2=new Scene{Trucks=new[]{sb,sa}};
        using var v1=new C4310Practicals(p,s1);using var v2=new C4310Practicals(p,s2);
        IPracticalV2 prod=v1; var x=new LightEmitter[16];var y=new LightEmitter[16];var faces=new LightFace[512];var reversed=new LightFace[512];
        ulong f=0;LightInventory last=default;foreach(LightQuality q in Enum.GetValues<LightQuality>()){
          for(int k=0;k<60;k++){var view=View(g,++f,q);last=prod.Collect(view,x,faces);var rar=v2.Collect(view,y,reversed);
            Check(!last.Overflow && rar==last && last.Faces==36 && last.Emitters==view.Limits.Lamps,"actual ABI camera and quality");
            Check(x.AsSpan(0,last.Emitters).SequenceEqual(y.AsSpan(0,rar.Emitters)) && faces.AsSpan(0,36).SequenceEqual(reversed.AsSpan(0,36)),"order-independent identity");
            foreach(var face in faces.AsSpan(0,36)) {var ab=face.B-face.A;var ac=face.C-face.A;Check(ab.X*ac.Y-ab.Y*ac.X>0,"CCW");}
          }
        }
        Check(v1.Coverage.VerifiedEmitted==16 && v1.Coverage.BudgetCulled>0 && last.Available.HasFlag(LightFeatures.VehicleSockets),"counters");
        var same=View(g,f);int reads=s1.Reads;var cached=prod.Collect(same,y,faces);Check(cached==last && reads==s1.Reads && x.AsSpan().SequenceEqual(y),"lease cache and no double step");
        var changed=same with {Width=667};Check(prod.Collect(changed,x,faces).Overflow && v1.Coverage.Block==C4310Block.InvalidFrame,"same serial mismatch");
        s1.Trucks=new[]{sa with{NativePorts=2047}};var r=prod.Collect(View(g,++f),x,faces);Check(!r.Overflow && r.Emitters==0 && r.Faces==18 && v1.Coverage.NativePorts==11,"native owns while cab protected");
        s1.Trucks=new[]{sa with{NativePorts=1}};r=prod.Collect(View(g,++f),x,faces);Check(!r.Overflow && !x.AsSpan(0,r.Emitters).ToArray().Any(z=>z.Id==((long)18<<8)),"per-port veto");
        s1.Trucks=new[]{sa with{Inputs=sa.Inputs with{HasDrive=false}}};r=prod.Collect(View(g,++f),x,faces);Check(!x.AsSpan(0,r.Emitters).ToArray().Any(z=>z.Kind is PracticalKind.Brake or PracticalKind.Reverse or PracticalKind.ExhaustGlow),"unknown replication never invents brake/reverse/load");
        s1.Trucks=new[]{sa with{Inputs=sa.Inputs with{ElectricalHealth=float.NaN}}};r=prod.Collect(View(g,++f),x,faces);Check(r.Emitters==0 && r.Faces==18,"unknown damage suppresses immediately");
        s1.Trucks=new[]{sa with{AllowEmission=false}};r=prod.Collect(View(g,++f),x,faces);Check(r.Emitters==0 && r.Faces==18,"dry/wreck power off still closed");
        foreach(var why in new[]{C4310Block.MissingGeometry,C4310Block.StalePose,C4310Block.MovingHatch}){s1.Trucks=new[]{sa,sb with{Block=why}};r=prod.Collect(View(g,++f),x,faces);Check(r.Overflow && r.Emitters==0 && r.Faces==0 && v1.Coverage.Block==why,"all-or-none no open truck");}
        s1.Trucks=new[]{sa,sb with{Pose=sa.Pose}};Check(prod.Collect(View(g,++f),x,faces).Overflow && v1.Coverage.Block==C4310Block.AmbiguousOverlap,"overlapping cabs");
        s1.Trucks=new[]{sa,sa};Check(prod.Collect(View(g,++f),x,faces).Overflow && v1.Coverage.Block==C4310Block.DuplicateEntity,"duplicate entity");
        s1.Trucks=new[]{sa};Check(prod.Collect(View(g,++f),x,faces.AsSpan(0,17)).Overflow,"insufficient output capacity");
        for(int i=0;i<120;i++)prod.Collect(View(g,++f),x,faces);
        long bytes=GC.GetAllocatedBytesForCurrentThread();for(int i=0;i<5000;i++){var v=View(g,++f);prod.Collect(v,x,faces);prod.Collect(v,x,faces);}bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
        Check(bytes==0,"warm core allocations: "+bytes);
        prod.Dispose();prod.Dispose();Check(prod.Collect(View(g,++f),x,faces).Overflow,"disposed can't leak old frame");
        Console.WriteLine($"inventory: 4/6/10/16 lamps, 2 artificial rigs, 240 reordered frames, 36 validated faces/frame; 5000 staged + 5000 repeated core calls: {bytes} B (injected scene, not whole game)");
    }
    static void Signals(WeatherGrid g)
    {
        var s=new Scene();using var a=new C4310Practicals(new(),s);using var b=new C4310Practicals(new(),s);
        var room=View(g,1);var lx=new LightEmitter[16];var ly=new LightEmitter[16];
        C4310WorkPulse P(uint id)=>new(id,id,1,0,1,2,.07f,.42f,new(.5f,.2f,.02f));
        for(uint i=1;i<=29;i++)a.Signals.TryPublish(g,0,P(i));
        for(uint i=29;i>0;i--)b.Signals.TryPublish(g,0,P(i));
        var ax=a.Collect(room,lx,Span<LightFace>.Empty);var bx=b.Collect(room,ly,Span<LightFace>.Empty);
        Check(ax.Emitters==16 && bx==ax && lx.AsSpan().SequenceEqual(ly) && a.Signals.Dropped==13 && b.Signals.Dropped==13,"bounded signal selection independent of feed order");
        Check(a.Signals.TryPublish(g,.2,P(1)),"signal idempotent");
        var bad=P(1) with{Range=3};Check(!a.Signals.TryPublish(g,.2,bad),"conflicting signal");
        Check(a.Collect(View(g,13),lx,Span<LightFace>.Empty).Emitters==15,"conflicting physical ID dark");
        var rebase=View(g,14) with{OriginX=10};var r=a.Collect(rebase,lx,Span<LightFace>.Empty);
        Check(r.Emitters==15 && lx[0].Position.X==-8,"work marker W, not screen/station-fixed");
        Check(a.Collect(View(g,65),lx,Span<LightFace>.Empty).Emitters==0,"TTL");
        Check(!a.Signals.TryPublish(g,2,P(5) with{Start=2,Lifetime=500}),"invalid lifetime");
        a.Dispose();Check(!a.Signals.TryPublish(g,2,P(5) with{Start=2}),"disposed publisher blocks");
        Console.WriteLine("opt-in marker: 29 offers, 16 stable IDs retained in both orders, 13 budget drops, conflicts rejected, TTL enforced");
    }
    static void Fields(object o,string field,object value)
    {for(var t=o.GetType();t!=null;t=t.BaseType){var f=t.GetField(field,BindingFlags.DeclaredOnly|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);if(f!=null){f.SetValue(o,value);return;}}throw new Exception(field);}
    static void Native(C4310PortProfile p)
    {
        Item Empty(){var it=(Item)RuntimeHelpers.GetUninitializedObject(typeof(Item));Fields(it,"components",new List<ItemComponent>());Fields(it,"linkedTo",new List<MapEntity>());Fields(it,"tags",new HashSet<Identifier>());Fields(it,"condition",100f);
            var prefab=(ItemPrefab)RuntimeHelpers.GetUninitializedObject(typeof(ItemPrefab));Fields(prefab,"tags",System.Collections.Immutable.ImmutableHashSet<Identifier>.Empty);
            Fields(it,"Prefab",prefab);return it;}
        var bare=Empty();Check(C4310GameScene.NativePorts(bare,p)==0,"unowned real component list");
        var native=Empty();Fields(native,"components",new List<ItemComponent>{(LightComponent)RuntimeHelpers.GetUninitializedObject(typeof(LightComponent))});
        Check(C4310GameScene.NativePorts(native,p)==2047,"real unlit/unregistered LightComponent still owns ports");
        Fields(bare,"linkedTo",new List<MapEntity>{native});Check(C4310GameScene.NativePorts(bare,p)==2047,"ambiguous linked native refuses all");
        Fields(native,"tags",new HashSet<Identifier>{"test.port.8".ToIdentifier()});Check(C4310GameScene.NativePorts(bare,p)==256,"mapped linked native only one");
        var toggle=Empty();var component=(Controller)RuntimeHelpers.GetUninitializedObject(typeof(Controller));Fields(component,"<IsToggle>k__BackingField",true);Fields(component,"state",true);
        Fields(toggle,"components",new List<ItemComponent>{component});var tag="test.dip".ToIdentifier();Fields(toggle,"tags",new HashSet<Identifier>{tag});
        Fields(bare,"linkedTo",new List<MapEntity>{toggle});var cov=default(C4310Coverage);
        Check(C4310GameScene.ReadSwitch(bare,C4310Switch.Toggle,tag,ref cov),"existing linked toggle drives real bit");
        Fields(component,"state",false);Check(!C4310GameScene.ReadSwitch(bare,C4310Switch.Toggle,tag,ref cov),"toggle off");
        Fields(component,"<IsToggle>k__BackingField",true);Fields(component,"state",true);Fields(toggle,"condition",0f);Check(!C4310GameScene.ReadSwitch(bare,C4310Switch.Toggle,tag,ref cov),"broken toggle");
        Fields(toggle,"condition",100f);Fields(bare,"linkedTo",new List<MapEntity>{toggle,toggle});Check(!C4310GameScene.ReadSwitch(bare,C4310Switch.Toggle,tag,ref cov),"ambiguous toggle off");
        // Real bound network cache type, HEADLESS fixture populates the arrays. The production peek only READS them.
        var health=new VehicleModuleState();var packed=health.ExactHealth.ToArray();packed[(int)VehicleModuleId.Electrical]=29491;health.ApplySnapshot(packed);
        int id=bare.ID;var chan=typeof(VehicleModuleChannel);var bf=BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public;
        var ids=new ushort[]{(ushort)id};var owners=new Item[]{bare};var ss=new[]{health};var ok=new[]{true};
        chan.GetField("ItemIds",bf).SetValue(null,ids);chan.GetField("SeenItems",bf).SetValue(null,owners);chan.GetField("States",bf).SetValue(null,ss);chan.GetField("HasRevision",bf).SetValue(null,ok);
        var peek=new C4310BoundHealth();var rev=health.Revision;
        Check(peek.TryRead(bare,out float observed) && Math.Abs(observed-.45f)<.0001 && health.Revision==rev,"applied actual snapshot");
        owners[0]=null;Check(!peek.TryRead(bare,out _) && owners[0]==null,"pending snapshot not bound by draw");
        owners[0]=native;Check(!peek.TryRead(bare,out _) && owners[0]==native,"reused entity ID rejected");
        owners[0]=bare;ok[0]=false;Check(!peek.TryRead(bare,out _) && health.Revision==rev,"unapplied snapshot remains untouched");
        Console.WriteLine($"native gate: Barotrauma {typeof(Item).Assembly.GetName().Version}, MVID {typeof(Item).Module.ModuleVersionId}; real Item/LightComponent/Controller and bound module cache, headless field fixtures; native ownership, link/toggle, pending vs bound health");
    }
    static void Factory(WeatherGrid grid)
    {
        var scene=View(grid); using var adapter=LightingParts.Practical();
        var outL=new LightEmitter[16];var outF=new LightFace[512];
        Check(adapter is C4310Practicals,"real factory contributor");
        var inv=adapter.Collect(scene,outL,outF);
        Check(!inv.Overflow && inv.Faces==0 && inv.Emitters==0,"REAL GameScene empty item list + no profile station unaffected");
        var pulse=new C4310WorkPulse(73,15,12,scene.Seconds,.25,2,.07f,.4f,new(.5f,.2f,.02f));
        Check(!LightingParts.PublishWorkSignal(Grid(),scene.Seconds,pulse),"unrelated scene denied");
        Check(LightingParts.PublishWorkSignal(grid,scene.Seconds,pulse),"authorized current work marker");
        inv=adapter.Collect(View(grid,2),outL,outF);Check(inv.Emitters==1 && outL[0].Kind==PracticalKind.SignalLight,"concrete factory marker reaches frozen IPracticalV2");
        adapter.Dispose();Check(!LightingParts.PublishWorkSignal(grid,scene.Seconds,pulse),"stale static host cleared");
    }
    static void Export(C4310PortProfile p,string file)
    {
        var rows=new List<object>();
        void Add(string label,C4310Port port,C4310Inputs input,float pitch) {
            var c=new C4310LampCircuit();for(ulong f=1;f<=240;f++)c.Step(f,1/60f,input,2047);
            var m=p.Mounts.First(m=>m.Port==port);var pose=Pose(pitch:pitch);
            if(!C4310Photometry.Describe(5,m,input,pose,4,c.Heat(port),out var l))throw new Exception("descriptor "+label);
            rows.Add(new{label,id=l.Id,kind=l.Kind.ToString(),side=(int)l.Side,position=new[]{l.Position.X,l.Position.Y},
                axis=new[]{l.Aim.X,l.Aim.Y},height=l.Height,range=l.Range,radius=l.Radius,cone=new[]{l.InnerCos,l.OuterCos},
                power=new[]{l.Power.X,l.Power.Y,l.Power.Z},circuitVoltage=c.Voltage});
        }
        Add("dipped",C4310Port.HeadLeft,on,0);Add("high",C4310Port.HeadLeft,on with{HighBeam=true},0);
        Add("pitch",C4310Port.HeadLeft,on,.30f);Add("degraded",C4310Port.HeadLeft,on with{ElectricalHealth=.45f,EngineLoad=.92f},0);
        Add("brake",C4310Port.BrakeLeft,on with{Brake=true},0);Add("reverse",C4310Port.Reverse,on with{Reverse=true},0);
        Add("cabin",C4310Port.Cab,on,0);Add("panel",C4310Port.Panel,on,0);
        File.WriteAllText(file,System.Text.Json.JsonSerializer.Serialize(rows,new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
    }
    static int Main(string[] args)
    {
        string repo=Path.GetFullPath(args[0]); string fixtures=Path.GetFullPath(args[1]);Directory.CreateDirectory(fixtures);
        var g=Grid();Profiles(repo,fixtures,g,out var full);Circuit(full);Inventory(full,g);Signals(g);Native(full);Factory(g);Export(full,Path.Combine(fixtures,"practicals.json"));
        Console.WriteLine($"L5 PASS ({checks} assertions); no gameplay render, actual vehicle art, MGFX, GPU or network session claimed."); return 0;
    }
}
