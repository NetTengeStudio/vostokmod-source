using System;
using System.Collections.Generic;
using System.Globalization;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics.Joints;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Collision.Shapes;
using Microsoft.Xna.Framework;
using Vostok.Vehicles;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Animation;
using Rider = Vostok.Vehicles.Physics.VostokVehicleRiderComponent;
using Barotrauma.Networking;
using Controller = Barotrauma.Items.Components.Controller;

internal static class OccupancyChecks
{
    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static FieldInfo Field(object o, string f)
    {
        for (var type = o as Type ?? o.GetType(); type != null; type = type.BaseType)
            if (type.GetField(f, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) is { } member) return member;
        throw new MissingFieldException(o.GetType().Name, f);
    }
    static void Set(object o, string f, object v) => Field(o, f).SetValue(o is Type ? null : o, v);
    static void Needs(bool ok, string msg) { if (!ok) throw new InvalidDataException(msg); }
    static PhysicsBody Capsule(float height, float radius)
    {
        var b = new Body { BodyType = BodyType.Kinematic }; GameMain.World.Add(b, false);
        var pb = new PhysicsBody(b); Set(pb, "<Radius>k__BackingField", radius); Set(pb, "<Height>k__BackingField", height); return pb;
    }
    static Body Box(Vector2 pos, Vector2 h)
    {
        var b = new Body { BodyType = BodyType.Static, Position = pos };
        GameMain.World.Add(b, false);
        var shape = new PolygonShape(new Vertices(4) { new(-h.X, -h.Y), new(h.X, -h.Y), new(h.X, h.Y), new(-h.X, h.Y) }, 0);
        b.CreateFixture(shape, Barotrauma.Physics.CollisionWall, Category.All);
        return b;
    }
    static readonly Controller[] controllers = new Controller[10];
    static readonly VostokVehicleRiderComponent[] roles = new VostokVehicleRiderComponent[10];
    static XElement cargoXml;
    static VehicleBodyDefinition definition;
    static Item Truck(VehicleGeometry g, string folder)
    {
        var item = Blank<Item>(); var prefab = Blank<ItemPrefab>();
        var truck = Blank<VostokVehicleComponent>();
        Set(item, "ID", (ushort)4310); Set(prefab, "Identifier", "bovc4310".ToIdentifier()); Set(item, "Prefab", prefab);
        Set(typeof(VehicleModelCatalog), "prefabs", new Dictionary<Identifier, VehicleGeometry> { { prefab.Identifier, g } });
        Set(typeof(VehicleModelCatalog), "models", new Dictionary<string, VehicleGeometry> { { "c4310", g } });
        Set(truck, "item", item); Set(truck, "Steering", new VehicleSteeringState());
        var xml = XDocument.Load(System.IO.Path.Combine(folder, "Data/VehicleDefinitions.xml")).Descendants("Vehicle").Single(x => (string)x.Attribute("prefab") == "bovc4310");
        var prefabXml = XDocument.Load(System.IO.Path.Combine(folder, "Items/C4310.xml")).Descendants("Item").Single();
        var spec = VehicleSpec.FromXml(new ContentXElement(null, xml));
        Needs(VehicleProjectileCatalog.TryParseVehicle(xml, out definition), "parse truck");
        Set(typeof(VehicleProjectileCatalog), "vehicles", new Dictionary<string, VehicleBodyDefinition> { { "bovc4310", definition } });
        cargoXml = prefabXml.Element("VostokVehicleCargoComponent");
        Needs((int)cargoXml.Attribute("capacity") == 36, "owner cargo 36");
        Needs(prefabXml.Elements("Controller").Count() == 10, "owner controllers");
        Set(truck, "Spec", spec);
        Set(truck, "Interaction", new VehicleInteractionState());
        Set(item, "condition", (float)prefabXml.Attribute("health")); Set(prefab, "<InteractDistance>k__BackingField", (float)prefabXml.Attribute("interactdistance"));
        Set(truck, "Ignition", new VehicleIgnition());
        Set(item, "tags", new HashSet<Identifier> { Plugin.VehicleTagId });
        var components = new List<ItemComponent> { truck };
        for (int i = 0; i < 10; i++)
        {
            var rider = roles[i] = Blank<VostokVehicleRiderComponent>(); Set(rider, "item", item); Set(rider, "controllerIndex", i);
            var row = prefabXml.Elements("VostokVehicleRiderComponent").Single(e => (int)e.Attribute("seatindex") == i);
            var position = new Vector2((float)row.Attribute("seatx"), (float)row.Attribute("seaty"));
            Needs(position == new Vector2(g.Seats[i].Seating.X, g.Seats[i].Seating.Y), "owner seat maps");
            Set(rider, "seatOffset", position);
            Set(rider, "opticOffset", new Vector2((float)row.Attribute("opticx"), (float)row.Attribute("opticy")));
            var station = controllers[i] = Blank<Controller>(); Set(station, "item", item);
            Set(station, "limbPositions", new List<LimbPos>()); Set(station, "<HideHUD>k__BackingField", true);
            components.Add(station); components.Add(rider);
        }
        Set(item, "components", components); Set(item, "scale", g.NominalScale);
        Set(item, "componentsByType", new Dictionary<Type, List<ItemComponent>> { [typeof(VostokVehicleComponent)] = [truck] });
        item.body = Capsule(.1f, .1f); item.body.Dir = 1;
        item.body.UserData = item;
        var hull = item.body.FarseerBody;
        hull.BodyType = BodyType.Kinematic;
        Face(item, 1);
        truck.Interaction.Hatches = new C4310Hatches(item, truck);
        var plugin = Blank<Plugin>();
        var fleet = new VehicleFleet();
        Set(plugin, "fleet", fleet);
        Set(typeof(Plugin), "activeInstance", plugin);
        var store = (VehicleFleetStore)Field(fleet, "store").GetValue(fleet);
        store.Vehicles.Add(item.ID); store.Refs[0].Item = item; store.Refs[0].Tracked = truck; store.Refs[0].Driver = controllers[0];
        return item;
    }
    static Character Worker(ushort id = 1125)
    {
        Character c = Blank<Character>(); Set(c, "ID", id);
        var ac = Blank<HumanoidAnimController>();
        Set(c, "AnimController", ac);
        Set(c, "AttachedProjectiles", new HashSet<Barotrauma.Items.Components.Projectile>());
        foreach (string field in new[] { "memState", "memLocalState", "memInput", "characterTalents", "itemSelectedDurations", "Latchers" })
        {
            var f = Field(c, field);
            Set(c, field, Activator.CreateInstance(f.FieldType));
        }
        Set(ac, "dir", Direction.Right);
        Set(ac, "_humanSwimSlowParams", Blank<HumanSwimSlowParams>());
        Set(ac, "_humanSwimFastParams", Blank<HumanSwimFastParams>());
        Set(ac, "_humanWalkParams", Blank<HumanWalkParams>());
        Set(ac, "_humanRunParams", Blank<HumanRunParams>());
        Set(c, "initialized", true); Set(c, "enabled", true); Set(ac, "character", c);
        var rp = Blank<HumanRagdollParams>(); Set(ac, "_ragdollParams", rp);
        Set(rp, "<MainLimb>k__BackingField", LimbType.Torso); Set(rp, "jointScale", 1f); Set(rp, "<ColliderHeightFromFloor>k__BackingField", 25f);
        Set(ac, "collider", new List<PhysicsBody> { Capsule(1.34f, .2f), Capsule(.51f, .2f) });
        var collider = ac.Collider;
        var body = collider.FarseerBody;
        body.FixedRotation = true;
        float h = collider.Radius + collider.Height * .5f;
        var shape = new PolygonShape(new Vertices(4) { new(-.2f, -h), new(.2f, -h), new(.2f, h), new(-.2f, h) }, 1);
        body.CreateFixture(shape, Barotrauma.Physics.CollisionCharacter, Barotrauma.Physics.CollisionWall);
        collider.CollisionCategories = Barotrauma.Physics.CollisionCharacter;
        collider.CollidesWith = Barotrauma.Physics.CollisionWall;
        Set(ac, "limbs", Array.Empty<Limb>()); Set(ac, "limbDictionary", new Dictionary<LimbType, Limb>());
        var health = Blank<CharacterHealth>(); var stun = Blank<Affliction>();
        Set(health, "Character", c); Set(health, "vitality", 100f); Set(health, "<MaxVitality>k__BackingField", 100f); Set(health, "stunAffliction", stun);
        Set(c, "<CharacterHealth>k__BackingField", health);
        var cp = Blank<CharacterParams>(); Set(cp, "<CanInteract>k__BackingField", true); Set(c, "Params", cp);
        return c;
    }
    static HumanoidSkeleton Mount(Character worker)
    {
        var source = Rig.Test(1f);
        var ac = worker.AnimController;
        var mapped = new Dictionary<LimbType, Limb>();
        var limbs = new Limb[(int)HumanoidBone.Count];
        var joints = new LimbJoint[limbs.Length - 1];
        for (int i = 0; i < limbs.Length; i++)
        {
            var id = (HumanoidBone)i;
            var limb = limbs[i] = Blank<Limb>();
            var type = Enum.Parse<LimbType>(id.ToString());
            mapped[type] = limb;
            var body = id == HumanoidBone.Head ? Capsule(.08f, .115f) : id is HumanoidBone.LeftFoot or HumanoidBone.RightFoot ? Capsule(.016f, .046f) : Capsule(.02f, .06f);
            if (id is HumanoidBone.LeftFoot or HumanoidBone.RightFoot) Set(body, "<Width>k__BackingField", .144f);
#if CLIENT
            Set(limb,"<ConditionalSprites>k__BackingField",new List<ConditionalSprite>());
            Set(limb,"limbLights",Activator.CreateInstance(Field(limb,"limbLights").FieldType));
#endif
            Set(limb, "Params", Blank<RagdollParams.LimbParams>());
            Set(limb, "pullJoint", new FixedMouseJoint(body.FarseerBody, Vector2.Zero)); Set(limb, "character", worker); Set(limb, "type", type); Set(limb, "body", body);
            if (i == 0) continue;
            var parent = limbs[(int)source.ParentOf(id)];
            var joint = joints[i - 1] = Blank<LimbJoint>();
            Set(joint, "LimbA", parent); Set(joint, "LimbB", limb);
            var rv = new RevoluteJoint(parent.body.FarseerBody, body.FarseerBody, source.AnchorOnParent(id), source.AnchorOnChild(id), false);
            if (source.Limits(id, out var low, out var high, out _, out _)) { rv.LowerLimit = low; rv.UpperLimit = high; rv.LimitEnabled = true; }
            Set(joint, "revoluteJoint", rv);
        }
        Set(ac, "limbs", limbs); Set(ac, "limbDictionary", mapped); Set(ac, "LimbJoints", joints);
        var rig = new HumanoidRig();
        Needs(rig.Bind(ac) && rig.Skeleton.Has(HumanoidBone.LeftFoot) && rig.Skeleton.Has(HumanoidBone.Head), "mounted rig");
        return rig.Skeleton;
    }

    static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length != 1) throw new ArgumentException("provide the local owner content root");
        string folder = args[0];
        var model = XDocument.Load(System.IO.Path.Combine(folder, "Data/VehicleModels.xml")).Root.Elements("Model").Single(x => (string)x.Attribute("id") == "c4310");
        var g = new VehicleGeometry(model, folder);
        Console.WriteLine($"geometry {g.Name} {g.VehiclePrefab} {g.Seats[0].Hinge} {g.NominalScale}");
        var item = Truck(g, folder);
        var actor = Worker(); Mount(actor);
        var floor = Box(new(0, -.646f), new(10, .05f));
        GameMain.World.Step(Dt);
        for (int dir = 1; dir >= -1; dir -= 2)
        {
            Face(item, dir);
            for (byte r = 0; r < 10; r++)
            {
                Align(actor, item, r);
                var start = VehicleAccessGeometry.Local(item, actor.WorldPosition);
                var plan = new VehicleClimbPlan(item, actor, start, r, true);
                Vector2[] points = new Vector2[7];
                plan.Evaluate(item, 1f, out var actual, points);
                plan.Evaluate(item, 0f, out var outgoing, points, true);
                var expected = Rider.SeatLocal(item, r);
                Needs(Vector2.Distance(expected, actual) * item.Scale < .01f && Vector2.Distance(expected, outgoing) * item.Scale < .01f, $"seat {r} mismatch");
                bool began = Plugin.BeginBoarding(actor, item.ID, r);
                if (!began || !VehicleBoardingService.IsBoarding(actor))
                    Console.WriteLine($"fail dir={item.body.Dir} start={start} actor={actor.WorldPosition} can={actor.CanInteract} held={C4310Hatches.Held(item, r)} traverse={C4310Hatches.CanTraverse(item, r)} stationary={C4310Passage.Stationary(item)} floor={VehicleClimbPlan.CaptureDoorGround(item, actor, r, start, out _)} approach={VehicleApproachService.IsApproaching(actor)}");
                Needs(began && VehicleBoardingService.IsBoarding(actor), $"begin {r}");
                var enter = Loop(actor, item);
                Needs(Rider.TryGetSeat(actor, out _, out int seat) && seat == r && Rider.IsSeated(actor) && Rider.Occupant(item, r) == actor, $"mount {r} {VehicleBoardingService.LastEnding(actor)}");
                Needs(Vector2.Distance(VehicleAccessGeometry.World(item, expected), actor.WorldPosition) < .01f, $"pose {r} {actor.WorldPosition}");
                Needs(Plugin.Eject(actor, item.ID) && VehicleBoardingService.IsEmerging(actor), $"exit {r}");
                var exit = Loop(actor, item);
                Needs(!Rider.IsSeated(actor) && !Rider.TryGetSeat(actor, out _, out _) && !VehicleBoardingService.IsBoarding(actor) && actor.SelectedItem == null
                    && C4310Passage.SafeLanding(item, actor, actor.WorldPosition) && VehicleBoardingService.ActiveSeatMask(item) == 0, $"clear {r} {actor.WorldPosition}");
                Needs(r != 2 || exit.ticks == 756, "seat two duration");
                Needs(enter.step < 4.2f && exit.step < 4.2f, "root continuity");
                Console.WriteLine($"dir {dir} seat {r} enter {enter.ticks} max {enter.step:F3}cm exit {exit.ticks} max {exit.step:F3}cm to {actor.WorldPosition}");
            }
        }
        Face(item, 1);
        Extra(actor, item);
    }
    const float Dt = 1f / 60;
    static void Align(Character actor, Item item, int seat)
    {
        float height = VehicleClimbPlan.MeasureHeight(item, actor);
        Vector2 start = new(seat < 2 ? -880 : 880, height - VehicleGeometry.For(item).GroundY);
        actor.AnimController.Collider.SetTransformIgnoreContacts(VehicleAccessGeometry.World(item, start) * .01f, 0, false);
        actor.AnimController.Collider.LinearVelocity = Vector2.Zero;
    }
    static void Tick()
    {
        Timing.TotalTime += Dt;
        VehicleBoardingService.Step(Dt);
        HumanoidPoseDriver.Apply(Dt);
        GameMain.World.Step(Dt);
    }
    static (int ticks, float step) Loop(Character actor, Item item)
    {
        int i = 0;
        float max = 0;
        for (; i < 1000 && VehicleBoardingService.IsBoarding(actor); i++)
        {
            var pos = actor.WorldPosition;
            Needs(!Rider.IsSeated(actor) && !Rider.TryGetSeat(actor, out _, out _) && actor.SelectedItem != item, "no simultaneous ownership");
            Tick();
            float step = Vector2.Distance(pos, actor.WorldPosition);
            max = MathF.Max(max, step);
        }
        Needs(i > 0 && i < 1000, "ticks");
        return (i, max);
    }
    static readonly BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    static T Get<T>(object instance, string field) => (T)Field(instance, field).GetValue(instance is Type ? null : instance);
    static VehicleFleet Fleet => Get<VehicleFleet>(Get<Plugin>(typeof(Plugin), "activeInstance"), "fleet");
    static VehicleFleetStore Store => Get<VehicleFleetStore>(Fleet, "store");
    static void Extra(Character actor, Item item)
    {
        var second = Worker(1126); Mount(second);
        var third = Worker(1127); Mount(third);
        Ownership(actor, second, item);
        Snapshots(actor, second, third, item);
#if CLIENT
        Follower(actor,item);
#endif
        Cargo(actor, item);
        Interrupts(actor, second, item);
        Scenario(actor, second, third, item);
    }

    static void Confirm(Character actor, Item item, int seat)
    {
        bool expected = seat >= 0;
        Needs(Rider.TryGetSeat(actor, out var vehicle, out int at) == expected && Rider.IsSeated(actor) == expected &&
            at == seat && vehicle == (expected ? item : null) && controllers.Count(c => c.User == actor) == (expected ? 1 : 0) &&
            (!expected || Rider.Occupant(item, seat) == actor && actor.SelectedItem == item && controllers[seat].IsActive), "owner " + seat);
#if CLIENT
        void Check(Type type,string method)
        {
            object[] args={actor,null,-1};
            bool known=(bool)type.GetMethod(method,StaticFlags).Invoke(null,args);
            Needs(known==expected&&(int)args[2]==seat&&args[1]==vehicle,method+" "+seat);
        }
        Check(typeof(VehicleOptics),"TryResolveSeat");
        Check(typeof(VehicleCrewHud),"TryGetVehicle");
#endif
    }

    static void Clear(Item item)
    {
        Rider.ResetAll();
        VehicleBoardingService.Reset();
        Needs(!item.GetComponent<VostokVehicleComponent>().Interaction.HasTraversal && controllers.All(c => c.User == null && !c.IsActive), "reset slots");
    }

    static void Face(Item item, int dir)
    {
        item.body.Dir = dir;
        var truck = item.GetComponent<VostokVehicleComponent>();
        truck.Steering.Restore(dir > 0 ? 0 : MathF.PI);
        var body = item.body.FarseerBody;
        while (body.FixtureList.Count > 0) body.Remove(body.FixtureList[0]);
        object[] args = { body, definition, new HotVehicleStepState { Spec = truck.Spec }, item.Scale * .01f, (float)dir, false, false, (short)0, null };
        var hull = (Fixture[])typeof(VehicleBodySystem).GetMethod("BuildHullFixtures", StaticFlags).Invoke(null, args);
        Needs(hull.Length >= 2, "native hull");
    }

    static void Interrupts(Character actor, Character second, Item item)
    {
        foreach (int dir in new[] { 1, -1 })
            foreach (byte seat in new byte[] { 0, 2 })
            {
                Face(item, dir);
                var truck = item.GetComponent<VostokVehicleComponent>();
                var doors = truck.Interaction.Hatches = new C4310Hatches(item, truck);
                int leaf = C4310Leaf.Side(seat, dir < 0);
                foreach (int cut in new[] { 18, 174, 402 })
                {
                    Align(actor, item, seat);
                    Needs(Plugin.BeginBoarding(actor, item.ID, seat), "early begin");
                    for (int i = 0; i < cut; i++) Tick();
                    Vector2 before = actor.WorldPosition;
                    float fraction = doors.Opening(leaf);
                    Needs(Plugin.Eject(actor, item.ID) && VehicleBoardingService.IsEmerging(actor), "reverse");
                    Needs(!Plugin.Eject(actor, item.ID) && Vector2.Distance(before, actor.WorldPosition) < .01f && MathF.Abs(fraction - doors.Opening(leaf)) < .001f, "same phase");
                    var exit = Loop(actor, item);
                    Needs(exit.step < 4.2f && C4310Passage.SafeLanding(item, actor, actor.WorldPosition) && !truck.Interaction.HasTraversal, "return to start");
                    Confirm(actor, item, -1);
                }
                Align(actor, item, seat);
                var ob = Box(new Vector2((seat < 2 ? -3.66f : 3.38f) * dir, 1.94f), new(.02f, .02f));
                GameMain.World.Step(Dt);
                Needs(!Plugin.BeginBoarding(actor, item.ID, seat) && !truck.Interaction.HasTraversal, "wall before");
                ob.Enabled = false;
                Needs(Plugin.BeginBoarding(actor, item.ID, seat), "wall clear");
                Loop(actor, item);
                Confirm(actor, item, seat);
                ob.Enabled = true;
                GameMain.World.Step(Dt);
                Needs(!Plugin.Eject(actor, item.ID) && !truck.Interaction.HasTraversal, "blocked exit stays");
                Confirm(actor, item, seat);
                ob.Enabled = false;
                Needs(Plugin.Eject(actor, item.ID), "interrupt exit");
                for (int i = 0; i < 10; i++) Tick();
                item.body.LinearVelocity = new(.8f, 0); Tick(); item.body.LinearVelocity = Vector2.Zero;
                Needs(!VehicleBoardingService.IsBoarding(actor) && !truck.Interaction.HasTraversal, "interrupted release");
                Confirm(actor, item, seat);
                Clear(item);
                doors = truck.Interaction.Hatches = new C4310Hatches(item, truck);
                Align(actor, item, seat);
                Needs(Plugin.BeginBoarding(actor, item.ID, seat), "interrupt entry");
                for (int i = 0; i < 255; i++) Tick();
                item.body.LinearVelocity = new(.8f, 0); Tick(); item.body.LinearVelocity = Vector2.Zero;
                Confirm(actor, item, -1);
                Needs(!truck.Interaction.HasTraversal && C4310Passage.SafeLanding(item, actor, actor.WorldPosition), "recover outside");
                doors = truck.Interaction.Hatches = new C4310Hatches(item, truck);
                int chosen = Enumerable.Range(seat, seat == 0 ? 2 : 8).First(id => doors.InsideLeaf(id) == leaf);
                Align(actor, item, chosen);
                Needs(Plugin.BeginBoarding(actor, item.ID, (byte)chosen), "manual start");
                Loop(actor, item);
                Needs(doors.Command(actor, leaf, true, true, default), "open");
                for (int i = 0; i < 15; i++) doors.Step(Dt);
                Needs(!Plugin.Eject(actor, item.ID) && doors.Opening(leaf) > 0 && doors.Opening(leaf) < 1, "wait leaf");
                Confirm(actor, item, chosen);
                for (int i = 0; i < 100; i++) doors.Step(Dt);
                Needs(doors.Opening(leaf) == 1 && Plugin.Eject(actor, item.ID), "open exit");
                Align(second, item, seat);
                Needs(!Plugin.BeginBoarding(second, item.ID, seat), "shared leaf busy");
                while (VehicleBoardingService.IsBoarding(actor)) { Needs(doors.Opening(leaf) == 1, "held throughout"); Tick(); }
                Needs(doors.Opening(leaf) == 1 && C4310Passage.SafeLanding(item, actor, actor.WorldPosition) && !truck.Interaction.HasTraversal, "held after release");
                Console.WriteLine($"interruptions {dir} seat {seat}: reverse, obstacle, recovery, held door");
                Clear(item);
            }
        Face(item, 1);
        item.GetComponent<VostokVehicleComponent>().Interaction.Hatches = new C4310Hatches(item, item.GetComponent<VostokVehicleComponent>());
    }

    static void Scenario(Character driver, Character passenger, Character other, Item item)
    {
        Face(item, -1);
        var doors = C4310Hatches.For(item);
        item.body.SetTransformIgnoreContacts(Vector2.Zero, 0, false);
        Align(driver, item, 0); Align(passenger, item, 2);
        driver.AnimController.Collider.FarseerBody.BodyType = BodyType.Kinematic;
        passenger.AnimController.Collider.FarseerBody.BodyType = BodyType.Kinematic;
        int enterD = -1, enterP = -1, exitD = -1, exitP = -1;
        int dCount = 0, pCount = 0, acceptedD = 0, acceptedP = 0;
        bool oldD = false, oldP = false;
        byte rear = 2;
        for (int tick = 0; tick < 4500; tick++)
        {
            if (tick == 120)
            {
                driver.AnimController.Collider.FarseerBody.BodyType = BodyType.Dynamic;
                Needs(Plugin.BeginBoarding(driver, item.ID, 0), "board d");
            }
            if (tick == 420)
            {
                passenger.AnimController.Collider.FarseerBody.BodyType = BodyType.Dynamic;
#if CLIENT
                rear=(byte)typeof(VehicleSeatInputSender).GetMethod("NextCrewSeat",StaticFlags).Invoke(null,new object[]{item,-1});
#endif
                Needs(rear == 2 && Plugin.BeginBoarding(passenger, item.ID, rear), "board p");
            }
            if (tick == 3240 || tick == 3360)
                Needs(doors.Command(driver, doors.InsideLeaf(0), true, tick == 3240, default), "manual h");
            if (tick == 3600) Needs(Plugin.Eject(passenger, item.ID), "exit p");
            if (tick == 3900) Needs(Plugin.Eject(driver, item.ID), "exit d");
            doors.Step(Dt);
            Tick();
            bool d = Rider.IsSeated(driver), p = Rider.IsSeated(passenger);
            if (!oldD && d) { enterD = tick; acceptedD++; }
            if (!oldP && p) { enterP = tick; acceptedP++; }
            if (oldD && !d) { Needs(tick == 3900, "release d on x"); dCount++; }
            if (oldP && !p) { Needs(tick == 3600, "release p on x"); pCount++; }
            if (tick >= 3900 && !VehicleBoardingService.IsBoarding(driver) && exitD < 0) exitD = tick;
            if (tick >= 3600 && !VehicleBoardingService.IsBoarding(passenger) && exitP < 0) exitP = tick;
            oldD = d; oldP = p;
            if (tick is 119 or 150 or 240 or 419 or 450 or 719 or 721 or 839 or 961 or 1032 or 1259 or 1261 or 1380 or 1559 or 1566 or 1799 or 1801 or 1980 or 2160 or 2340 or 2519 or 2759 or 2880 or 2999 or 3012 or 3239 or 3270 or 3359 or 3390 or 3479 or 3599 or 3660 or 3899 or 3960 or 4199)
            {
                Confirm(driver, item, d ? 0 : -1); Confirm(passenger, item, p ? rear : -1); Confirm(other, item, -1);
            }
            if (tick == 4199) Console.WriteLine($"c4310.one.1 t=4199 driver={VehicleBoardingService.IsEmerging(driver)} passenger={VehicleBoardingService.IsEmerging(passenger)} emerging");
        }
        Needs(exitP == 4355 && exitD == 4366, "measured exit durations");
        Needs(acceptedD == 1 && acceptedP == 1 && dCount == 1 && pCount == 1, "one handoff each");
        Needs(exitD >= 3900 && exitP >= 3600 && !item.GetComponent<VostokVehicleComponent>().Interaction.HasTraversal, "finish");
        foreach (var worker in new[] { driver, passenger })
        {
            var c = worker.AnimController.Collider;
            float expected = (-.596f + c.Height * .5f + c.Radius) * 100;
            Needs(C4310Passage.Outside(item, worker, worker.WorldPosition) && MathF.Abs(worker.WorldPosition.Y - expected) < 3 && MathF.Abs(c.LinearVelocity.Y) < .05f, $"passive floor {worker.WorldPosition} vs {expected:F2}");
            Needs(c.FarseerBody.FixtureList[0].CollisionGroup == 0, "restored collision group");
        }
        Confirm(driver, item, -1); Confirm(passenger, item, -1);
        Console.WriteLine($"c4310.one.1 occupancy harness only: d commit {enterD} freed 3900 landed {exitD}; p seat {rear} commit {enterP} freed 3600 landed {exitP}");
        Clear(item);
        Face(item, 1);
    }

    static void Ownership(Character actor, Character second, Item item)
    {
        Align(actor, item, 0); Align(second, item, 1);
        Needs(Plugin.BeginBoarding(actor, item.ID, 0), "reserve driver");
        Needs(!C4310Hatches.CanTraverse(item, 1) && C4310Hatches.CanTraverse(item, 2), "cab exclusion only");
        Needs(!Plugin.BeginBoarding(second, item.ID, 0) && !Plugin.BeginBoarding(second, item.ID, 1), "contender waits");
        Loop(actor, item);
        Confirm(actor, item, 0);
        uint handle = Store.Vehicles.HandleAt(0);
        Needs(Store.Vehicles.SetInput(handle, .7f, 0, 1), "seed drive");
        Needs(Plugin.BeginBoarding(actor, item.ID, 1), "cab swap");
        Confirm(actor, item, 1);
        Needs(Store.Vehicles.GetThrottle(0) == 0 && Store.Vehicles.GetSteering(0) == 0 && Store.Vehicles.GetBrake(0) == 1, "neutral input");
        foreach (var role in roles) role.Update(Dt, null);
        Confirm(actor, item, 1);
        Needs(!Plugin.BeginBoarding(actor, item.ID, 2), "no bulkhead jump");
        Needs(Plugin.BeginBoarding(actor, item.ID, 0), "cab return");
        Needs(!Plugin.BeginBoarding(second, item.ID, 0), "no two drivers");
        Needs(Store.Vehicles.SetNetworkInput(handle, 12, 63, false, 20, -1), "seed remote");
        controllers[0].User = null; controllers[0].IsActive = false;
        controllers[1].User = actor; controllers[1].IsActive = true;
        Rider.CommitSeat(item, actor);
        Confirm(actor, item, 1);
        Needs(Store.Vehicles.GetThrottle(0) == 0 && Store.Vehicles.GetSteering(0) == 0 && Store.Vehicles.GetBrake(0) == 1 && Store.Vehicles.InputAck(0) == 0, "neutral remote");
        foreach (var role in roles) role.Update(Dt, null);
        Confirm(actor, item, 1);
        item.body.LinearVelocity = new(.8f, 0);
        Needs(!Plugin.BeginBoarding(actor, item.ID, 0) && !Plugin.Eject(actor, item.ID), "stationary only");
        item.body.LinearVelocity = Vector2.Zero;
        Confirm(actor, item, 1);
        Clear(item); Confirm(actor, item, -1);
        Needs(actor.SelectedItem == null && !HumanoidPoseDriver.IsDriven(actor), "reset owner");
        Console.WriteLine("ownership immediate, update, controller transfer, reset, drive clear");
    }

    static void Snapshots(Character actor, Character second, Character third, Item item)
    {
        Set(typeof(VehicleCrewStateChannel), "active", true);
        VehicleCrewStateChannel.ResetRound();
#if CLIENT
        var entities=Get<Dictionary<ushort,Entity>>(typeof(Entity),"dictionary");
        entities[item.ID]=item; entities[actor.ID]=actor; entities[second.ID]=second;
        VehicleCrewRoster roster=default; roster.Count=10; roster[0]=actor.ID; roster[2]=second.ID;
        Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,1,in roster),"first");
        Confirm(actor,item,0); Confirm(second,item,2);
        roster[0]=third.ID; roster[1]=actor.ID;
        Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,2,in roster),"pending");
        Confirm(actor,item,1); Confirm(second,item,2); Confirm(third,item,-1);
        Needs(controllers[0].User==null&&Rider.Occupant(item,0)==null,"no phantom driver");
        entities[third.ID]=third;
        Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,2,in roster),"replay");
        Confirm(third,item,0); Confirm(actor,item,1);
        roster[1]=third.ID; roster[0]=actor.ID;
        Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,3,in roster),"swap");
        Confirm(third,item,1); Confirm(actor,item,0);
        roster[1]=0; roster[0]=0; roster[2]=0;
        Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,4,in roster),"clear");
        Confirm(third,item,-1); Confirm(actor,item,-1); Confirm(second,item,-1);
        Console.WriteLine("snapshot [a,-,b] -> [-,a,b] -> [c,a,b] -> [a,c,b] -> [-,-,-]");
#else
        var server = Blank<GameServer>(); var clients = new List<Client>(); Set(server, "connectedClients", clients);
        Client Remote(Character actor)
        {
            var client = Blank<Client>(); clients.Add(client);
            Set(client, "<Connection>k__BackingField", new PipeConnection(Option.None));
            Set(client, "character", actor); Set(client, "CharacterID", actor.ID); return client;
        }
        var a = Remote(actor); var b = Remote(second); var c = Remote(third);
        Get<List<Item>>(typeof(Item), "ItemList").Add(item);
        Get<Dictionary<ushort, Entity>>(typeof(Entity), "dictionary")[item.ID] = item;
        Set(server, "entityEventManager", new ServerEntityEventManager(server));
        Set(typeof(GameMain), "GameSession", Blank<GameSession>());
        typeof(NetworkMember).GetProperty("ServerSettings").SetValue(server, Blank<ServerSettings>());
        Set(typeof(GameMain), "Server", server);
        try
        {
            Needs(Rider.TryMount(item, actor, controllers[0]) && Rider.TryMount(item, second, controllers[2]), "two seats");
            Needs(VehicleCrewStateChannel.Capture(Fleet, item.ID, out var rev, out var roster) && roster[0] == actor.ID && roster[2] == second.ID && roster.Valid(), "server roster");
            Needs(VehicleCrewStateChannel.Capture(Fleet, item.ID, out var next, out _) && rev == next, "stable");
            bool Send(Client owner, byte seq) => Fleet.AcceptInput(owner, new VehicleInputPacket(item.ID, seq, 63, false));
            Needs(Send(a, 1) && !Send(b, 2) && !Send(c, 2), "only driver");
            clients.Remove(a); Needs(!Send(a, 2) && Store.Vehicles.GetThrottle(0) == 0 && Store.Vehicles.GetBrake(0) == 1, "disconnect fail safe"); roles[0].Update(Dt, null);
            Needs(!Send(a, 2) && Store.Vehicles.GetThrottle(0) == 0 && Store.Vehicles.GetBrake(0) == 1 && Rider.Occupant(item, 0) == null, "disconnect");
            Needs(VehicleCrewStateChannel.Capture(Fleet, item.ID, out next, out roster) && next != rev && roster[0] == 0 && roster[2] == second.ID, "public release");
            Console.WriteLine("server roster and transfer; driver only; disconnect neutral");
        }
        finally { Set(typeof(GameMain), "Server", null); Set(typeof(GameMain), "GameSession", null); }
#endif
        Clear(item);
        VehicleCrewStateChannel.Dispose();
    }

#if CLIENT
    static void Follower(Character actor,Item item)
    {
        Set(typeof(GameMain),"Client",Blank<GameClient>());Set(typeof(VehicleCrewStateChannel),"active",true);
        uint revision=6;
        try
        {
            foreach(byte seat in new byte[]{0,2})
            {
                Align(actor,item,seat);
                Vector2 start=VehicleAccessGeometry.Local(item,actor.WorldPosition);
                var plan=new VehicleClimbPlan(item,actor,start,seat,true);
                VehicleDoorFrame? frame=plan.GroundAnchored?plan.Frame:null;
                VehicleCrewRoster roster=default; roster.Count=10; roster[seat]=actor.ID;
                void Receive(byte phase,float elapsed,bool reverse=false)
                {
                    VehicleBoardingService.Receive(item,actor,seat,phase,elapsed,++revision,start,true,plan.StandingHeight,reverse,false,frame);
                }
                Receive(0,plan.Duration()-.15f);
                Needs(VehicleBoardingService.IsBoarding(actor),"client climb");
                if(seat==0) Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,++revision,in roster),"roster first");
                for(int i=0;i<5;i++)Tick();
                Confirm(actor,item,-1);
                Receive(1,plan.Duration());
                if(seat==2)
                {
                    for(int i=0;i<8;i++)Tick();
                    Confirm(actor,item,-1);
                    Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,++revision,in roster),"complete first");
                }
                for(int i=0;i<15;i++)Tick();
                Confirm(actor,item,seat);
                Needs(!VehicleBoardingService.IsBoarding(actor)&&HumanoidPoseDriver.IsDriven(actor),"seat handoff");
                Receive(0,0,true);
                Confirm(actor,item,-1);
                Needs(VehicleBoardingService.IsEmerging(actor),"exit handoff");
                Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,++revision,in roster),"delayed seat roster");
                Confirm(actor,item,-1);
                uint delayed=revision;
                for(int i=1;i*Dt<plan.Duration(true)-.03f;i++)
                {
                    if(i%6==0)Receive(0,i*Dt,true);
                    Tick();
                }
                Receive(1,plan.Duration(true),true);
                for(int i=0;i<65;i++)Tick();
                Needs(!VehicleBoardingService.IsBoarding(actor)&&!HumanoidPoseDriver.IsDriven(actor),"exit done");
                Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,delayed,in roster),"repeat during delayed release");
                Confirm(actor,item,-1);
                roster[seat]=0;
                Needs(VehicleCrewStateChannel.AcceptSnapshot(item.ID,++revision,in roster),"exit roster");
                Confirm(actor,item,-1);
            }
            Console.WriteLine("client follower: roster before and after completion; delayed seat during exit");
        }
        finally {Set(typeof(GameMain),"Client",null);VehicleCrewStateChannel.Dispose();Clear(item);}
    }
#endif

    static void Cargo(Character actor, Item item)
    {
        var cargo = Blank<VostokVehicleCargoComponent>();
        Set(cargo, "item", item); Set(cargo, "canBeSelected", true);
        typeof(ItemContainer).GetProperty("AllowAccess").SetValue(cargo, true);
#if CLIENT
        Set(typeof(Inventory),"DraggableIndicator",Blank<Sprite>());
#endif
        var inventory = new ItemInventory(item, cargo, (int)cargoXml.Attribute("capacity"), (int)cargoXml.Attribute("slotsperrow"));
        Set(cargo, "capacity", inventory.Capacity);
        Set(cargo, "<AllowAccessWhenDropped>k__BackingField", true);
        var accepted = RelatedItem.Load(new ContentXElement(null, cargoXml.Element("Containable")), false, "bovc4310");
        var restrictions = Enumerable.Range(0, inventory.Capacity).Select(_ => new ItemContainer.SlotRestrictions(1, new() { accepted }, false)).ToImmutableArray();
        Set(cargo, "slotRestrictions", restrictions);
        Set(cargo, "<ContainableItems>k__BackingField", new List<RelatedItem> { accepted });
        Set(cargo, "Inventory", inventory);
        Set(cargo, "OnContainedItemsChanged", new NamedEvent<ItemContainer>());
        Set(item, "OwnInventories", ImmutableArray.Create(inventory));
        Set(cargo, "activeContainedItems", new List<ItemContainer.ActiveContainedItem>());
        Set(cargo, "containedItems", new List<ItemContainer.ContainedItem>());
        void Allowed(bool expected, string name)
        {
            object[] args = { actor, inventory, true };
            bool gate = (bool)typeof(VehicleCrewInteraction).GetMethod("Cargo", StaticFlags).Invoke(null, args);
            Needs(expected == gate && expected == (bool)args[2] && expected == cargo.Select(actor), name);
        }
        Align(actor, item, 0); Allowed(false, "not at rear");
        Align(actor, item, 2); Allowed(true, "stationary rear");
        actor.SelectedItem = item;
        Item Payload(string tag)
        {
            var stored = Blank<Item>();
            var prefab = Blank<ItemPrefab>(); Set(prefab, "Identifier", ("fixture" + tag).ToIdentifier());
            Set(stored, "Prefab", prefab); Field(typeof(MapEntity), "Prefab").SetValue(stored, prefab); Set(prefab, "tags", ImmutableHashSet<Identifier>.Empty); Set(stored, "tags", new HashSet<Identifier> { tag.ToIdentifier() });
#if CLIENT
            Set(prefab,"<ContainedSprites>k__BackingField",ImmutableArray<ContainedItemSprite>.Empty);
            Set(prefab,"<BrokenSprites>k__BackingField",ImmutableArray<BrokenItemSprite>.Empty);
            Set(prefab,"<DecorativeSprites>k__BackingField",ImmutableArray<DecorativeSprite>.Empty);
            Set(prefab,"<DecorativeSpriteGroups>k__BackingField",ImmutableDictionary<int,ImmutableArray<DecorativeSprite>>.Empty);
#endif
            Set(stored, "OwnInventories", ImmutableArray<ItemInventory>.Empty);
            Set(stored, "components", new List<ItemComponent>());
            Set(stored, "componentsByType", new Dictionary<Type, List<ItemComponent>>());
            Set(stored, "condition", 100f);
            return stored;
        }
        var small = Payload("smallitem"); var medium = Payload("mediumitem"); var large = Payload("largeitem");
        for (int i = 0; i < 36; i++) Needs(inventory.CanBePutInSlot(small, i) && inventory.CanBePutInSlot(medium, i) && !inventory.CanBePutInSlot(large, i), "cargo slots " + i);
        Needs(!inventory.CanBePutInSlot(small, 36), "slot boundary");
        Needs(inventory.TryPutItem(small, 35, allowSwapping: false, allowCombine: false, user: actor, createNetworkEvent: false), "native insert");
        Needs(inventory.FindIndex(small) == 35 && small.ParentInventory == inventory, "native hold");
        Console.WriteLine("all 36 native cargo slots filter correctly");
        item.body.LinearVelocity = new(.8f, 0); Allowed(false, "moving");
        item.body.LinearVelocity = Vector2.Zero;
        Needs(Plugin.BeginBoarding(actor, item.ID, 2) && actor.SelectedItem == null, "close cargo on boarding");
        Allowed(false, "busy");
        Loop(actor, item); Allowed(false, "seated");
        Needs(Plugin.Eject(actor, item.ID), "rear exit"); Loop(actor, item);
        Allowed(true, "cargo again");
        Needs(inventory.FindIndex(small) == 35, "cargo persisted");
        inventory.RemoveItem(small);
        Needs(inventory.FindIndex(small) < 0 && small.ParentInventory == null, "native remove");
        Console.WriteLine("native cargo select, inventory gate and slot 35 load, retain, unload");
        Clear(item);
    }
}
