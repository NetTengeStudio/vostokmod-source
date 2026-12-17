using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Input;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Vostok.Vehicles;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Rider = Vostok.Vehicles.Physics.VostokVehicleRiderComponent;
using Controller = Barotrauma.Items.Components.Controller;
#if CLIENT
using Barotrauma.Sounds;
using HarmonyLib;
using System.Collections.Immutable;
using Microsoft.Xna.Framework.Input;
#endif

internal static class Native
{
    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static FieldInfo Field(object o,string f)
    {
        for(var type = o as Type ?? o.GetType(); type != null; type=type.BaseType)
            if(type.GetField(f,BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic) is { } member) return member;
        throw new MissingFieldException(o.GetType().Name,f);
    }
    static void Set(object o,string f,object v) => Field(o,f).SetValue(o is Type ? null : o,v);
    static void Needs(bool ok,string msg) { if(!ok) throw new InvalidDataException(msg); }
    static readonly Item item=Blank<Item>();
    static readonly Controller station=Blank<Controller>();
    static readonly Rider rider=Blank<Rider>();
    static readonly VostokVehicleComponent truck=Blank<VostokVehicleComponent>();
    static readonly VostokVehicleFuelComponent tank=Blank<VostokVehicleFuelComponent>();
    static VehicleIgnition key=>truck.Ignition;
    static Character Worker(ushort id)
    {
        var c=Blank<Character>();Set(c,"ID",id);
        var ac=Blank<HumanoidAnimController>();
        Set(c,"AnimController",ac);Set(ac,"character",c);
        Set(ac,"limbs",Array.Empty<Limb>());Set(ac,"limbDictionary",new Dictionary<LimbType,Limb>());
        var health=Blank<CharacterHealth>();var stun=Blank<Affliction>();
        Set(health,"Character",c);Set(health,"vitality",100f); Set(health,"stunAffliction",stun);
        Set(c,"<CharacterHealth>k__BackingField",health);
        var cp=Blank<CharacterParams>();Set(cp,"<CanInteract>k__BackingField",true);Set(c,"Params",cp);
        return c;
    }
    static void Seat(Character driver)
    {
        var owners=(Dictionary<Character,Rider>)Field(typeof(Rider),"seatOwner").GetValue(null);
        owners.Clear(); if(driver!=null)owners.Add(driver,rider);
        Set(station,"user",driver); Set(rider,"rider",driver);
    }
    static void Setup(VehicleGeometry g)
    {
        var prefab=Blank<ItemPrefab>();
        Set(item,"ID",(ushort)4310);Set(prefab,"Identifier","bovc4310".ToIdentifier());Set(item,"Prefab",prefab);
        Set(typeof(VehicleModelCatalog),"prefabs",new Dictionary<Identifier,VehicleGeometry>{{prefab.Identifier,g}});
        Set(typeof(VehicleModelCatalog),"models",new Dictionary<string,VehicleGeometry>{{"c4310",g}});
        foreach (var component in new ItemComponent[]{truck,tank,station,rider}) Set(component,"item",item);
        object spec=default(VehicleSpec);Set(spec,"Geometry",g);Set(truck,"Spec",spec);
        Set(truck,"Ignition",new VehicleIgnition());key.Configure(g.StartSeconds,g.Name=="c4310");
        Set(truck,"Steering",new VehicleSteeringState());Set(rider,"controller",station);
        var body=new FarseerPhysics.Dynamics.Body { BodyType=FarseerPhysics.BodyType.Kinematic };
        GameMain.World.Add(body,false);item.body=new PhysicsBody(body);item.body.UserData=item;
        tank.Fuel=tank.Capacity=250f;
        Set(item,"components",new List<ItemComponent>{truck,tank,station,rider});
        Set(item,"scale",g.NominalScale); Set(item,"condition",100f);
        Set(item,"tags",new HashSet<Identifier>{Plugin.VehicleTagId});
        Set(item,"componentsByType",new Dictionary<Type,List<ItemComponent>>{[typeof(VostokVehicleComponent)]=[truck],[typeof(VostokVehicleFuelComponent)]=[tank]});
    }
    static bool Advance(float dt=1f/60) => key.Advance(truck,tank.HasFuel,1,dt);
    static bool Focus(ref bool __result){__result=true;return false;}
    static void Network(Character actor)
    {
        key.Remote(VehicleIgnitionState.Off);
        Seat(actor);truck.EngineTemperatureC=70;
        ((Dictionary<ushort,Entity>)Field(typeof(Entity),"dictionary").GetValue(null))[item.ID]=item;
        VehicleIgnitionChannel.Initialize();
        var receive=typeof(VehicleIgnitionChannel).GetMethod("Receive",BindingFlags.Static|BindingFlags.NonPublic);
#if SERVER
        var server=Blank<GameServer>();var owner=Blank<Client>();var conn=Blank<LidgrenConnection>();
        Set(typeof(GameMain),"Server",server);
        Set(owner,"<Connection>k__BackingField",conn);
        Set(owner,"character",actor);Set(owner,"CharacterID",actor.ID);
        Set(server,"connectedClients",new List<Client>{owner});
        Set(typeof(VehicleConfigChannel),"active",true);
        ((Client[])Field(typeof(VehicleConfigChannel),"Clients").GetValue(null))[0]=owner;
        ((bool[])Field(typeof(VehicleConfigChannel),"Verified").GetValue(null))[0]=true;
        var dispatch=receive.CreateDelegate<Action<IReadMessage,Client>>();
        void Request(ushort sequence,bool on)
        {
            var bytes=new WriteOnlyMessage();
            bytes.WriteUInt16(item.ID);bytes.WriteUInt16(actor.ID);bytes.WriteUInt16(sequence);bytes.WriteByte(on?(byte)1:(byte)0);
            Needs(bytes.LengthBits==56,"request width");
            var frame=new ReadOnlyMessage(bytes.Buffer,false,0,7,conn);
            dispatch(frame,owner); Timing.TotalTime+=.25;
        }
        Request(1,true);Needs(key.State==VehicleIgnitionState.Starting,"server command");
        for(int i=0;i<101;i++)Advance();
        Needs(key.State==VehicleIgnitionState.Running,"server running");
        Request(2,false);Needs(!key.Requested,"server stop");
        Request(3,true);Seat(null);Advance();Needs(!key.Requested,"disconnect");
        Seat(actor);Request(4,true);Needs(key.Requested,"return");
        Set(typeof(GameMain),"Server",null);
        Console.WriteLine("server 56-bit command, run, stop, departure, return passed");
#else
        var client=Blank<GameClient>(); var peer=Blank<LidgrenClientPeer>();
        Set(client,"connected",true);Set(client,"<ClientPeer>k__BackingField",peer);
        Set(peer,"isActive",true);Set(peer,"<ServerConnection>k__BackingField",Blank<LidgrenConnection>());
        Set(typeof(GameMain),"Client",client);
        Set(typeof(Character),"controlled",actor);
        Set(typeof(VehicleConfigChannel),"<IsReady>k__BackingField",true);
        var dispatch=receive.CreateDelegate<Action<IReadMessage>>();
        void State(VehicleIgnitionState state)
        {
            var bytes=new WriteOnlyMessage();
            bytes.WriteUInt16(item.ID);bytes.WriteByte((byte)state);
            Needs(bytes.LengthBits==24,"state width");
            dispatch(new ReadOnlyMessage(bytes.Buffer,false,0,3,null));
            Needs(key.State==state,"snapshot");
        }
        VehicleIgnitionChannel.Request(item,true);
        Needs(!key.Requested && VehicleIgnitionChannel.Presentation(item,key)==VehicleIgnitionState.Starting,"local preview");
        State(VehicleIgnitionState.Starting); State(VehicleIgnitionState.Off);
        Needs(key.Retry,"remote failure");
        State(VehicleIgnitionState.Starting); State(VehicleIgnitionState.Running);
        VehicleIgnitionChannel.Reset();State(VehicleIgnitionState.Running);
        State(VehicleIgnitionState.Off);State(VehicleIgnitionState.Starting);
        Timing.TotalTime+=6;
        Needs(VehicleIgnitionChannel.Presentation(item,key)==VehicleIgnitionState.Off,"stale starter");
        Set(typeof(GameMain),"Client",null);
        Console.WriteLine("preview without torque, 24-bit snapshots, retry, reset, stale audio passed");
#endif
        VehicleIgnitionChannel.Dispose();key.Remote(VehicleIgnitionState.Off);
    }
    static void Scenarios(Character actor)
    {
        bool Command(bool run) => VehicleIgnition.Command(actor,item,run);
        int Finish()
        {
            int ticks=0;
            while(key.State==VehicleIgnitionState.Starting)
            {
                Needs(++ticks<=240,"starter stuck");
                Needs(Advance()==(key.State==VehicleIgnitionState.Running),"drive permission");
            }
            return ticks;
        }
        var normal=new VehicleIgnition();
        Needs(normal.MovementIntent(true) && !normal.MovementIntent(true) && !key.MovementIntent(true),"throttle policy");
        Needs(!VehicleIgnition.Command(Worker(1513),item,true),"non-driver");
        tank.Fuel=0; Needs(!Command(true),"no fuel"); tank.Fuel=250;
        foreach(var fault in new[]{VehicleModuleId.Electrical,VehicleModuleId.Engine})
        {
            truck.Modules.ApplyDamage(fault,1);
            Needs(!Command(true),"fault");truck.Modules.Reset();
        }
        Set(truck,"<Burning>k__BackingField",true);Needs(!Command(true),"fire");Set(truck,"<Burning>k__BackingField",false);
        truck.EngineTemperatureC=70;
        Needs(Command(true) && !Advance(float.NaN) && !Advance(0),"starting");
        for(int i=0;i<20;i++)Needs(!Advance(),"early drive");
        Needs(Command(true) && Finish()==81 && key.State==VehicleIgnitionState.Running,"warm start");
        Seat(null);Needs(Advance(),"driver departure at idle");Seat(actor);Needs(Command(false) && !Advance(),"stop");
        Needs(Command(true),"departure start"); Seat(null); Needs(!Advance() && !key.Requested,"cancel on departure");
        Seat(actor);Needs(Command(true),"interrupted");tank.Fuel=0;Needs(!Advance() && !key.Requested,"fuel emptied");tank.Fuel=250;
        var weather=new object();
        truck.EngineTemperatureC=-30;
        int failed=0;
        for(int i=0;i<1000;i++)
        {
            Timing.TotalTime+=15;
            WeatherBridge.Publish(weather,new Vector4(-35,1013,.5f,100),Vector2.Zero);
            Needs(Command(true) && Finish()==180,"cold duration");
            if(key.State==VehicleIgnitionState.Off)
            {
                failed++;
                Needs(key.Retry && !Advance() && !key.MovementIntent(true) && !key.Requested,"failed retry state");
                Needs(Command(true) && !key.Retry && Finish()==180,"retry");
            }
            Needs(key.State==VehicleIgnitionState.Running && Command(false),"cold completion");
        }
        Needs(failed is > 100 and < 300,"cold distribution");
        truck.EngineTemperatureC=70;
        for(int i=0;i<100;i++)
            Needs(Command(true) && Finish()==101 && Advance() && Command(false),"warm restart in cold air");
        Needs(Command(true),"allocation test");
        for(int i=0;i<2000;i++)Advance(.00001f);
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<8000;i++)Advance(.00001f);
        bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
        Needs(key.State==VehicleIgnitionState.Starting && Command(false),"steady crank");
        Console.WriteLine($"warm 101 ticks, cold 180 ticks at 60 Hz; cold misses {failed}/1000, recovered {failed}/{failed}; hot restarts 100/100; crank updates {bytes} B / 8000");
        Needs(bytes==0,"cranking allocation");
        Console.WriteLine("driver only, manual start, generic throttle, fuel, ignition power, engine, fire, leave at idle, cancel on departure passed");
    }
#if CLIENT
#if LINUX
    static void Keyboard(Character actor)
    {
        Needs(!DebugConsole.IsOpen,"unexpected console");
        var harness=new Harmony("vostok.test.ignition");
        harness.Patch(AccessTools.PropertyGetter(typeof(GameMain),"WindowActive"),prefix:new HarmonyMethod(typeof(Native),nameof(Focus)));
        Seat(actor);Set(typeof(Character),"controlled",actor);
        Set(typeof(PlayerInput),"allowInput",true);
        Set(typeof(GUI),"<KeyboardDispatcher>k__BackingField",Blank<EventInput.KeyboardDispatcher>());
        GameMain.GameScreen=Blank<GameScreen>();
        Set(typeof(Screen),"<Selected>k__BackingField",GameMain.GameScreen);
        var mapping=GameSettings.CurrentConfig; mapping.KeyMap.Bindings=ImmutableDictionary<InputType,KeyOrMouse>.Empty.Add(InputType.Up,new KeyOrMouse(Keys.W)).Add(InputType.Down,new KeyOrMouse(Keys.S));
        Set(typeof(GameSettings),"currentConfig",mapping);
        void Key(params Keys[] keys)
        {
            Set(typeof(PlayerInput),"keyboardState",new KeyboardState(keys));
            VehicleSeatInputSender.Update();
        }
        Set(GUI.KeyboardDispatcher,"_subscriber",Blank<GUITextBox>());
        Key(Keys.J);Needs(!key.Requested,"text entry");
        Set(GUI.KeyboardDispatcher,"_subscriber",null);
        Key(Keys.J);Needs(!key.Requested,"held after text entry");Key();
        Key(Keys.I,Keys.W);Key();Needs(!key.Requested,"throttle started truck");
        Key(Keys.J);Needs(key.State==VehicleIgnitionState.Starting,"key did not start");
        for(int i=0;i<70;i++){Key(Keys.J);Advance();}
        Needs(key.State==VehicleIgnitionState.Starting,"held start repeated");Key();Key(Keys.J);
        Needs(!key.Requested,"stop during crank");Key();
        Console.WriteLine("keyboard J, text entry, hold, throttle suppression, cancel passed");
        harness.UnpatchSelf();
        Set(typeof(Character),"controlled",null);
    }
#endif
    static void Audio(XElement model,string folder,Character actor)
    {
        var dev=OpenAL.Alc.GetStringList(IntPtr.Zero,4115).FirstOrDefault() ?? OpenAL.Alc.GetString(IntPtr.Zero,OpenAL.Alc.DefaultDeviceSpecifier);
        var config=GameSettings.CurrentConfig; config.Audio.AudioOutputDevice=dev;
        Set(typeof(GameSettings),"currentConfig",config);
        GameMain.SoundManager=new SoundManager();
        Needs(!GameMain.SoundManager.Disabled,"OpenAL unavailable");
        var settings = new XElement("Audio",model.Element("Audio").Attribute("startExterior"),
            Enumerable.Range(0,10).Select(i=>new XElement("Loop",new XAttribute("slot",i),new XAttribute("file",""))));
        var profile=new VehicleAudioProfile(settings,folder);
        TruckStarterSound.Load(profile.StartExterior+".missing",out var a,out var b);
        Needs(a==null && b==null,"unexpected fallback");
        using(var bank = new VehicleEngineSoundBank(profile,true))
        {
            Needs(bank.Crank?.DurationSeconds==.48 && bank.StartExterior?.DurationSeconds==.53,"original recording");
            Seat(actor);
            var audio = new VehicleEngineAudio();
            void Sync()=>audio.UpdateIgnition(item,key,bank,Vector2.Zero,false,SoundOrigin.Open);
            SoundChannel Voices(int motor,int caught)
            {
                int spinning=0, fired=0;
                SoundChannel current=null;
                for(int i=0;i<SoundManager.SourceCount;i++)
                {
                    if(GameMain.SoundManager.GetSoundChannelFromIndex(SoundManager.SourcePoolIndex.Default,i) is not {IsPlaying:true} voice)continue;
                    if(ReferenceEquals(voice.Sound,bank.Crank)) {spinning++;Needs(voice.Looping,"crank without looping");current=voice;}
                    if(ReferenceEquals(voice.Sound,bank.StartExterior)){fired++;Needs(!voice.Looping,"catch looping");current=voice;}
                }
                Needs(spinning==motor && fired==caught,$"expected {motor}/{caught}, got {spinning}/{fired}");
                return current;
            }
            key.Remote(VehicleIgnitionState.Off);Sync();Voices(0,0);
            key.Remote(VehicleIgnitionState.Starting);
            long start=GC.GetAllocatedBytesForCurrentThread();
            Sync();start=GC.GetAllocatedBytesForCurrentThread()-start;
            var channel=Voices(1,0);
            for(int i=0;i<60;i++){key.Remote(VehicleIgnitionState.Starting);Sync();Needs(Voices(1,0)==channel,"replayed starter");}
            System.Threading.Thread.Sleep(555);
            Needs(channel.IsPlaying && channel.CurrentAmplitude>0,"loop or waveform missing");
            long bytes=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<8000;i++)Sync();
            bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
            Console.WriteLine($"native {dev}, real take 480 + 530 ms; first voice {start} B, sustained {bytes} B / 8000");
            Needs(bytes==0,"voice allocation");
            key.Remote(VehicleIgnitionState.Off);Sync();Voices(0,0);
            key.Remote(VehicleIgnitionState.Starting);Sync();Voices(1,0);
            key.Remote(VehicleIgnitionState.Running);Sync();channel=Voices(0,1);
            for(int i=0;i<60;i++){key.Remote(VehicleIgnitionState.Running);Sync();Needs(Voices(0,1)==channel,"duplicate catch");}
            audio.Stop();Sync();Voices(0,0);
            key.Remote(VehicleIgnitionState.Off);Sync();Voices(0,0);
            Needs(VehicleIgnition.Command(actor,item,true),"audio coupling");
            Sync();Voices(1,0);
            for(int i=0;i<100;i++){Needs(!Advance(),"early catch");Sync();Voices(1,0);}
            Needs(Advance(),"warm catch");Sync();Voices(0,1);
            Needs(VehicleIgnition.Command(actor,item,false),"audio stop");Sync();Voices(0,0);
            audio.Stop();VehicleVoicePool.Reset();
        }
        Needs(GameMain.SoundManager.LoadedSoundCount==0,"resource leak");
        GameMain.SoundManager.Dispose();GameMain.SoundManager=null;
        Needs(!DebugConsole.IsOpen,"unexpected console");
        Console.WriteLine("starter, miss, retry, single catch, reattach, missing file, coupled warm run, cleanup passed");
    }
#endif
    static void Main(string[] args)
    {
        var model=XDocument.Load(Path.Combine(args[0],"Data/VehicleModels.xml")).Root.Elements("Model").Single(x=>(string)x.Attribute("id")=="c4310");
        var folder=args.Length>1?args[1]:args[0];
        var g=new VehicleGeometry(model,folder);
        Setup(g);var actor=Worker(1512);Seat(actor);
        Needs(g.Name=="c4310" && g.StartSeconds==2.4f && actor.CanInteract,"owner profile");
        Scenarios(actor);Network(actor);
#if CLIENT
#if LINUX
        Keyboard(actor);
#endif
        Audio(model,folder,actor);
#endif
    }
}
