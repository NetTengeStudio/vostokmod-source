using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework.Input;
using Vostok.Vehicles;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;

static class DriveInput {
    internal static T Blank<T>() => (T) RuntimeHelpers.GetUninitializedObject(typeof(T));
    internal static void Set(object obj,string name,object value) {
        var t=obj as Type??obj.GetType();
        var fld=AccessTools.Field(t,name)??AccessTools.Field(t,"<"+name+">k__BackingField")??throw new Exception(t+" "+name);
        fld.SetValue(obj is Type?null:obj,value);
    }
    static VehicleGeometry geometry;
    static bool Geometry(ref VehicleGeometry __result){__result=geometry;return false;}
    static bool SkipPresentation()=>false;
    static bool Focus(ref bool __result){__result=true;return false;}
    internal static void Check(bool success,string msg) {if(!success)throw new InvalidOperationException(msg);}
    internal static void KeysDown(params Keys[] keys) {
        PlayerInput.oldKeyboardState=PlayerInput.keyboardState;
        PlayerInput.keyboardState=new KeyboardState(keys);
    }
    static void Map(Keys chat) {
        object config=default(GameSettings.Config);
        object keys=default(GameSettings.Config.KeyMapping);
        var map=GameSettings.Config.KeyMapping.DefaultsQwerty.SetItem(InputType.ActiveChat,new KeyOrMouse(chat));
        Set(keys,"Bindings",map); Set(config,"KeyMap",keys); Set(typeof(GameSettings),"currentConfig",config);
    }
    static void Main(string[] args){
        System.Globalization.CultureInfo.CurrentCulture=System.Globalization.CultureInfo.InvariantCulture;
        var harmony=new Harmony("vostok.test.driveinput");
        harmony.Patch(AccessTools.PropertyGetter(typeof(GameMain),"WindowActive"),prefix:new HarmonyMethod(typeof(DriveInput),nameof(Focus)));
        Map(GameSettings.Config.KeyMapping.DefaultsQwerty[InputType.ActiveChat].Key);
        PlayerInput.allowInput=true;
        KeysDown(Keys.T);
        Check(ChatBox.ChatKeyStates.GetChatKeyStates().ActiveChatKeyHit,"missing native t binding");
        var driver=Blank<Character>(); var health=Blank<CharacterHealth>();
        Set(health,"vitality",100f); Set(health,"Character",driver); Set(health,"stunAffliction",Blank<Affliction>());
        Set(driver,"CharacterHealth",health); Set(typeof(Character),"controlled",driver);
        Set(driver,"ID",(ushort)11);
        var item=Blank<Item>(); var controller=Blank<Controller>();var tracked=Blank<VostokVehicleComponent>();
        Set(item,"ID",(ushort)1); Set(item,"scale",1f); Set(item,"condition",100f);
        Set(tracked,"item",item);
        Set(tracked,"Interaction",new VehicleInteractionState());
        Set(tracked,"Ignition",new VehicleIgnition()); tracked.Ignition.Remote(VehicleIgnitionState.Running);
        Set(tracked,"Spec",SnowDrive.Configure(args));
        Set(item,"componentsByType",new Dictionary<Type,List<ItemComponent>>{{typeof(VostokVehicleComponent),[tracked]}});
        Set(driver,"_selectedItem",item); Set(controller,"user",driver);
        var seat=Blank<VostokVehicleRiderComponent>();
        Set(seat,"item",item);
        var seated=(Dictionary<Character,VostokVehicleRiderComponent>)AccessTools.Field(typeof(VostokVehicleRiderComponent),"seatOwner").GetValue(null);
        seated[driver]=seat;
        Set(seat,"rider",driver);
        Set(seat,"controller",controller);
        Set(controller,"item",item);
        Set(item,"components",new List<ItemComponent>{tracked,seat,controller});
        var body=new FarseerPhysics.Dynamics.Body { BodyType=FarseerPhysics.BodyType.Kinematic };
        GameMain.World.Add(body,false);
        item.body=new PhysicsBody(body);
        item.body.UserData=item;
        Set(typeof(GUI),"KeyboardDispatcher",Blank<EventInput.KeyboardDispatcher>());
        Set(typeof(Screen),"Selected",Blank<GameScreen>());
        Set(typeof(GameMain),"GameScreen",Screen.Selected);
        geometry=tracked.Spec.Geometry;
        harmony.Patch(AccessTools.Method(typeof(VehicleGeometry),"For"),prefix:new HarmonyMethod(typeof(DriveInput),nameof(Geometry)));
        harmony.Patch(AccessTools.Method(typeof(VehicleClientReplication),"StepGunPresentation"),prefix:new HarmonyMethod(typeof(DriveInput),nameof(SkipPresentation)));
        VehicleInputOwnership.Install(harmony);
        try {
            void Key(Keys key,bool chat,int gas,int brake,int turn) {
                KeysDown(); KeysDown(key);
                Check(VehicleInputSampler.TrySample(item,controller,out var g,out var b,out var t),"no input");
                bool hit=ChatBox.ChatKeyStates.GetChatKeyStates().ActiveChatKeyHit;
                Console.WriteLine($"key {key.ToString().ToLowerInvariant()} chat={hit.ToString().ToLowerInvariant()} gas={g} brake={b} turn={t}");
                Check(chat==hit && gas==g && brake==b && turn==t,"wrong input");
            }
            Key(Keys.T,false,0,0,2);
            Key(Keys.W,false,1,0,0); Key(Keys.S,false,-1,0,0);
            Key(Keys.A,false,0,0,-1); Key(Keys.D,false,0,0,1); Key(Keys.Space,false,0,255,0);
            Map(Keys.F10); Key(Keys.F10,true,0,0,0); Key(Keys.T,false,0,0,2); Map(Keys.T);
            Set(seat,"controllerIndex",1);
            KeysDown();KeysDown(Keys.T);Check(ChatBox.ChatKeyStates.GetChatKeyStates().ActiveChatKeyHit,"passenger chat");
            Set(seat,"controllerIndex",0);
            seated.Remove(driver); Set(driver,"_selectedItem",null);
            Check(ChatBox.ChatKeyStates.GetChatKeyStates().ActiveChatKeyHit,"on foot chat");
            seated[driver]=seat; Set(driver,"_selectedItem",item);
            Set(GUI.KeyboardDispatcher,"_subscriber",Blank<GUITextBox>());
            Key(Keys.T,true,0,255,0);
            Set(GUI.KeyboardDispatcher,"_subscriber",null);
            Console.WriteLine("pass keyboard, driver, passenger, on foot, focus and rebind");
            SnowDrive.Controls(item,controller,tracked);
        } finally { harmony.UnpatchSelf(); }
    }
}
