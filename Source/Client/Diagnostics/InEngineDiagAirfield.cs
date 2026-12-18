#if VOSTOK_DIAG
using System;
using System.Text.Json;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Vehicles;
using Vostok.Vehicles.Physics;
using Vostok.Weather;

namespace Vostok.Diagnostics;

internal static partial class InEngineDiagHost
{
    private const ulong FlightLease = 0x564F53544F4B;
    private static Item flightItem;
    private static Vector2 flightVelocity;
    private static bool flightPower, parkedTest;

    private static object LandingSite()
    {
        foreach (var marker in Vostok.Cinematics.VostokCineMarker.All)
            if (marker is Vostok.Cinematics.VostokCineWaypoint wp &&
                (Vostok.Cinematics.CinematicWaypointKind)wp.Mode == Vostok.Cinematics.CinematicWaypointKind.Land &&
                wp.Owner?.Submarine == Submarine.MainSub)
            {
                var p = wp.Owner.WorldPosition;
                return new { x = p.X, y = p.Y };
            }
        return null;
    }

    private static void FlyAirfield()
    {
        if (flightItem is not { Removed:false } || GameMain.NetworkMember != null) { flightItem=null; return; }
        if (parkedTest) return;
        CinematicBridge.Command(flightItem, FlightLease, flightVelocity, Vector2.Zero, 0, flightPower ? 10u : 8u);
    }

    private static Item PlaceAirfieldItem(Character actor, Inventory inventory, string prefabName)
    {
        if (inventory == null) throw new InvalidOperationException($"Missing inventory for {prefabName}");
        var identifier = prefabName.ToIdentifier();
        var existing = inventory.FindItemByIdentifier(identifier, recursive: false);
        if (existing != null) return existing;
        var item = new Item(ItemPrefab.Prefabs[identifier], actor.Position, actor.Submarine);
        if (inventory.TryPutItem(item, actor, item.AllowedSlots, createNetworkEvent: false)) return item;
        item.Remove();
        throw new InvalidOperationException($"Could not put {prefabName} in the airfield inventory");
    }

    private static (int,string) Airfield(JsonElement root,string action)
    {
        if (GameMain.NetworkMember != null || !WeatherService.Authority || !SnowRuntime.Ready)
            return (409,"{\"error\":\"Single-player snow round required\"}");
        Vector2 world=new(GetFloat(root,"x",0),GetFloat(root,"y",0));
        if (action=="airfield_actor")
        {
#if SNOW_RD
            float depth = GetFloat(root,"testSnow",0);
            if (depth > 0)
            {
                SnowRuntime.Field.Initialize(depth);
                if (GetBool(root,"testCrust",false)) Array.Fill(SnowRuntime.Field.Crust,.65f);
            }
            GpuPipelineProbe.ReferenceMass(SnowRuntime.Field);
#endif
            Character actor=Character.Controlled;
            if (actor == null || actor.Removed)
                Character.Controlled=actor=Character.Create(CharacterPrefab.HumanSpeciesName,world,"snow-airfield");
            actor.GodMode = true;
            actor.TeleportTo(world);
            if (GetBool(root, "workwear", false))
            {
                int slot = actor.Inventory.FindLimbSlot(InvSlotType.InnerClothes);
                if (slot >= 0 && actor.Inventory.GetItemAt(slot) == null)
                {
                    var suit = PlaceAirfieldItem(actor, actor.Inventory, "assistantclothes");
                    actor.Inventory.TryPutItem(suit, slot, allowSwapping: false, allowCombine: false, user: actor, createNetworkEvent: false);
                }
            }
            var lamp = PlaceAirfieldItem(actor, actor.Inventory, "flashlight");
            PlaceAirfieldItem(actor, lamp.OwnInventory, "batterycell");
            PlaceAirfieldItem(actor, actor.Inventory, "flare");
            return (200,JsonSerializer.Serialize(new {ok=true,id=actor.ID},JsonOpts));
        }
        if (action=="airfield_gear")
        {
            Character actor = Character.Controlled;
            var inv = actor.Inventory;
            string mode = GetStr(root,"mode","inspect");
            const string tool = "vostok_snow_shovel";
            if (mode=="stow")
            {
                foreach (var id in new[] { "flashlight", tool })
                {
                    var held = inv.FindItemByIdentifier(id.ToIdentifier(), recursive:false);
                    if (held != null && actor.HasEquippedItem(held))
                        inv.TryPutItem(held, actor, new System.Collections.Generic.List<InvSlotType> {InvSlotType.Any}, createNetworkEvent:false);
                }
            }
            var shovel=inv.FindItemByIdentifier(tool.ToIdentifier(),recursive:false);
            if (mode=="dig")
            {
                shovel ??= PlaceAirfieldItem(actor,inv,tool);
                inv.TryPutItem(shovel,actor,new System.Collections.Generic.List<InvSlotType> {InvSlotType.RightHand | InvSlotType.LeftHand},createNetworkEvent:false);
            }
            var torch=inv.FindItemByIdentifier("flashlight".ToIdentifier(),recursive:false);
            return (200,JsonSerializer.Serialize(new {
                equipped=shovel!=null && actor.HasEquippedItem(shovel),
                lampHeld=torch!=null && actor.HasEquippedItem(torch),
                carriedKg=shovel?.GetComponent<VostokSnowShovel>()?.CarriedMassKg ?? 0,
                actor=actor.WorldPosition },JsonOpts));
        }
        if (action=="airfield_spawn")
        {
            if (flightItem is {Removed:false}) return (409,"{\"error\":\"Aircraft already present\"}");
            flightItem=new Item(ItemPrefab.Prefabs["bovmi8amtshvn".ToIdentifier()],world,null);
            parkedTest = GetBool(root,"parked",false);
            if (parkedTest)
                return (200,JsonSerializer.Serialize(new {ok=true,id=flightItem.ID},JsonOpts));
            if (!CinematicBridge.Acquire(flightItem,FlightLease) || !CinematicBridge.WarmStart(flightItem,FlightLease,new Vector2(-1,0)))
                throw new InvalidOperationException("The live flight controller could not acquire the Mi-8");
            flightVelocity=new Vector2(-1,0); flightPower=true;
            return (200,JsonSerializer.Serialize(new {ok=true,id=flightItem.ID},JsonOpts));
        }
        if (action=="airfield_passenger")
        {
            var passenger = Character.Controlled;
            int seat = GetInt(root,"seat",3);
            bool placed = parkedTest && flightItem is {Removed:false} && passenger != null &&
                CinematicBridge.Actor(flightItem, passenger, seat, 4);
            return (200,JsonSerializer.Serialize(new { placed, seat },JsonOpts));
        }
        if (action=="airfield_fly")
        {
            if (flightItem == null || flightItem.Removed) return (409,"{\"error\":\"Missing aircraft\"}");
            flightVelocity=new Vector2(GetFloat(root,"vx",0),GetFloat(root,"vy",0));
            flightPower=GetBool(root,"master",true);
            FlyAirfield();
        }
        var vehicle=flightItem?.GetComponent<VostokVehicleComponent>();
        var rotor=vehicle?.Rotor;
        float agl=-1;
        if (rotor != null && flightItem.body?.FarseerBody is { } body)
        {
            Vec2 hub=WeatherMap.Local(VehiclePoseSockets.Airframe(flightItem,rotor,body,rotor.Spec.Rotor.Hub));
            var field=SnowRuntime.Field;
            int ground=field.FindGround(hub,0,40);
            if (ground>=0) agl=hub.Y-field.GroundAt(ground,hub.X)-field.Depth(ground);
        }
        int cloud=0,near=0,lights=0,contactParticles=0;
        if (flightItem != null && GameMain.LightManager != null)
            foreach (var light in GameMain.LightManager.Lights)
                if (light.Enabled && light.CurrentBrightness > .01f &&
                    ReferenceEquals(light.ParentBody?.UserData, flightItem)) lights++;
        foreach(int id in WeatherClient.Particles.Active)
        {
            ref readonly var particle=ref WeatherClient.Particles.At(id);
            if(particle.LegacyRotor) {cloud++; near++;}
            else contactParticles++;
        }
        int seatIndex = -1;
        bool seated = flightItem != null && Character.Controlled != null && VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item seatVehicle, out seatIndex) && seatVehicle == flightItem;
        bool boarding = Character.Controlled != null && VehicleBoardingService.IsBoarding(Character.Controlled);
        string failure = VehicleBoardingService.Failure(out var reason) ? reason.ToString() : null;
        return (200,JsonSerializer.Serialize(new {ok=true, seated, seatIndex, boarding, failure,
            grounded=rotor?.Report.WeightOnWheels, time=Timing.TotalTimeUnpaused, paused=GameMain.Instance.Paused, loading=GameMain.Instance.LoadingScreenOpen, agl, rpm=rotor==null?0:rotor.State.Power.RotorSpeed/rotor.Spec.Rotor.NominalSpeed,
            revision=SnowRuntime.Field.Revision, actor=Character.Controlled?.WorldPosition,
            vx=flightItem?.body?.LinearVelocity.X??0,vy=flightItem?.body?.LinearVelocity.Y??0,cloud,near,contactParticles,lights,
            drawMs=WeatherClient.DrawMilliseconds,exceptions=WeatherService.PumpExceptions,simClock=WeatherClient.Particles.Clock},JsonOpts));
    }
}
#endif
