using System;
using System.Collections.Generic;
using System.Globalization;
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
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Animation;
using Controller = Barotrauma.Items.Components.Controller;

internal static partial class CabChecks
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
    static Item Truck(VehicleGeometry g)
    {
        var item = Blank<Item>(); var prefab = Blank<ItemPrefab>();
        var truck = Blank<VostokVehicleComponent>();
        Set(item, "ID", (ushort)4310); Set(prefab, "Identifier", "bovc4310".ToIdentifier()); Set(item, "Prefab", prefab);
        Set(typeof(VehicleModelCatalog), "prefabs", new Dictionary<Identifier, VehicleGeometry> { { prefab.Identifier, g } });
        Set(typeof(VehicleModelCatalog), "models", new Dictionary<string, VehicleGeometry> { { "c4310", g } });
        Set(truck, "item", item); Set(truck, "Steering", new VehicleSteeringState());
        var components = new List<ItemComponent> { truck };
        for (int i = 0; i < 10; i++)
        {
            var rider = roles[i] = Blank<VostokVehicleRiderComponent>(); Set(rider, "item", item); Set(rider, "controllerIndex", i);
            Set(rider, "seatOffset", new Vector2(g.Seats[i].Seating.X, g.Seats[i].Seating.Y));
            var station = controllers[i] = Blank<Controller>(); Set(station, "item", item);
            components.Add(station); components.Add(rider);
        }
        Set(item, "components", components); Set(item, "scale", g.NominalScale);
        Set(item, "componentsByType", new Dictionary<Type, List<ItemComponent>> { [typeof(VostokVehicleComponent)] = [truck] });
        item.body = Capsule(.1f, .1f); item.body.Dir = 1;
        return item;
    }
    static Character Worker()
    {
        Character c = Blank<Character>(); Set(c, "ID", (ushort)1125);
        var ac = Blank<HumanoidAnimController>();
        Set(c, "AnimController", ac); Set(ac, "character", c);
        var rp = Blank<HumanRagdollParams>(); Set(ac, "_ragdollParams", rp);
        Set(rp, "jointScale", 1f); Set(rp, "<ColliderHeightFromFloor>k__BackingField", 25f);
        Set(ac, "collider", new List<PhysicsBody> { Capsule(1.34f, .2f), Capsule(.51f, .2f) });
        Set(ac, "limbs", Array.Empty<Limb>()); Set(ac, "limbDictionary", new Dictionary<LimbType, Limb>());
        return c;
    }
    static void Seat(Character worker, int seat)
    {
        var owners = (Dictionary<Character, VostokVehicleRiderComponent>)Field(typeof(VostokVehicleRiderComponent), "seatOwner").GetValue(null);
        owners[worker] = roles[seat];
        for (int i = 0; i < controllers.Length; i++)
        {
            Set(controllers[i], "user", i == seat ? worker : null);
            Set(roles[i], "controller", controllers[i]);
            Set(roles[i], "rider", i == seat ? worker : null);
        }
    }
    static void Input(Character worker)
    {
#if CLIENT
        var check = typeof(VostokVehicleAccessComponent).GetMethod("IsPlayerRequest", BindingFlags.NonPublic|BindingFlags.Static)
            .CreateDelegate<Func<Character,bool>>();
        var keys = new Key[Enum.GetValues<InputType>().Length];
        var key = keys[(int)InputType.Select] = Blank<Key>();
        Set(typeof(Character),"controlled",worker); Set(worker,"keys",keys);
        int accepted = 0;
        for (int tick = 0; tick < 240; tick++)
        {
            Set(key,"held",tick!=120);
            Set(key,"hit",tick is 0 or 121);
            if(check(worker)) accepted++;
        }
        Needs(accepted==2,"selection hold repeated");
        Set(typeof(Character),"controlled",null);
        Console.WriteLine("select: 240 ticks with one release and a second hit produced two player requests");
#endif
    }

    static HumanoidSkeleton Mount(Character worker)
    {
        var source = Rig.Test(-1f);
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
            Set(limb, "character", worker); Set(limb, "type", type); Set(limb, "body", body);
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
        if (args.Length != 1) throw new InvalidDataException("supply the private package directory containing data and items");
        Console.WriteLine("headless simulation, synthetic limb dimensions, no live character assets");
        string folder = args[0];
        var model = XDocument.Load(System.IO.Path.Combine(folder, "Data/VehicleModels.xml")).Root.Elements("Model").Single(x => (string)x.Attribute("id") == "c4310");
        var g = new VehicleGeometry(model, folder);
        Needs(g.Name == "c4310" && g.VehiclePrefab == "bovc4310" && g.SeatCount == 10 && !g.CrewVisibleSeated, "model");
        foreach (var station in XDocument.Load(g.PrefabFile).Descendants("VostokVehicleRiderComponent"))
        {
            int seat = (int)station.Attribute("seatindex");
            Needs((float)station.Attribute("seatx") == g.Seats[seat].Seating.X && (float)station.Attribute("seaty") == g.Seats[seat].Seating.Y, "rider seat");
            Needs(VehicleClimbPlan.Anchored(g, seat) == (seat < 2) && VehicleClimbPlan.IsCab(g, seat) == (seat < 2), "door selection");
        }
        CheckMotion(g);
        var item = Truck(g); var actor = Worker(); Input(actor); var mounted = Mount(actor);
        var floor = Box(new(-3, -.646f), new(4, .05f));
        GameMain.World.Step(.01666667f);
        float h = VehicleClimbPlan.MeasureHeight(item, actor);
        Console.WriteLine($"workspace {item.WorldPosition} scale {item.Scale} worker height {h} ground {g.GroundY}");
        Vector2 start = new(-880, h - g.GroundY);
        var check = new VehicleWorldClearance(actor, item, VehicleBoardingService.Skin);
        Console.WriteLine($"ground found {check.Floor(new(-440, 50), new(-440, -170), Vector2.UnitY, out float fraction)} {fraction}");
        Needs(VehicleClimbPlan.CaptureDoorGround(item, actor, 0, start, out Vector2 captured), "capture");
        Needs(Vector2.DistanceSquared(captured, start) < .00001f, "height");
        Needs(VehicleClimbPlan.CabExit(item, actor, 0, out Vector2 exit), "exit");
        Needs(!VehicleClimbPlan.CabExit(item, actor, 2, out _), "rear exclusion");
        Console.WriteLine($"captured {captured} exit {exit}");
        var plan = new VehicleClimbPlan(item, actor, captured, 0, true);
        Needs(plan.Cab && plan.CabStationary(item) && plan.GroundAnchored && plan.HasGround(check, item.Scale), "anchored plan");
        float duration = plan.Duration(), a = (plan.ApproachSeconds + .56f) / duration, b = (plan.ApproachSeconds + .64f) / duration;
        Needs(plan.SweepClear(item, check, a, b, false), "clear");
        var obstacle = Box(new(-3.283f, 1.69f), new(.025f, .03f));
        GameMain.World.Step(.01666667f);
        Needs(!plan.SweepClear(item, check, a, b, false), "blocked");
        Needs(!plan.SweepClear(item, check, 1 - b, 1 - a, true), "blocked return");
        Needs(plan.SweepClear(item, check, a, b, false, 1), "already open");
        Needs(!VehicleClimbPlan.CaptureDoorGround(item, actor, 0, start, out _, .5f), "partial leaf");
        Needs(VehicleClimbPlan.CaptureDoorGround(item, actor, 0, start, out _, 1), "held open");
        var panel = new VehicleWorldClearance(null, item);
        Needs(!panel.FitsPanel(new(-290f, 152f), .39f, new(.62f, .34f)), "rotated blocker");
        Needs(!VehicleClimbPlan.CabExit(item, actor, 0, out _), "unsafe exit");
        Needs(!VehicleClimbPlan.CaptureDoorGround(item, actor, 0, start, out _), "unsafe boarding");
        Needs(!check.FitsPanel(new(float.NaN, 0), 0, new(1, 1)), "invalid panel");
        obstacle.Enabled = false;
        Needs(plan.SweepClear(item, check, a, b, false), "recovery");
        var walkway = Box(new(-2f, 1.15f), new(.025f, .03f));
        GameMain.World.Step(.01666667f);
        Needs(plan.SweepClear(item, check, a, b, false) && !VehicleClimbPlan.CabExit(item, actor, 0, out _), "walkway blocker");
        walkway.Enabled = false;
        Needs(VehicleClimbPlan.CabExit(item, actor, 1, out _), "passenger recovery");
        var rig = mounted; HumanoidPose pose = default, seatPose = default;
        Seat(actor, 0);
        Needs(VostokVehicleRiderComponent.TryGetSeat(actor, out var vehicle, out int role) && role == 0 && item == vehicle, "seat");
        plan.Pose(item, actor, rig, 1f, true, true, ref pose);
        VehicleCrewPoses.Seated(rig, actor, item, pose.Collider * 100, -1, ref seatPose);
        Needs(Vector2.DistanceSquared(pose.Torso, seatPose.Torso) < 1e-10f && pose.Collider == seatPose.Collider && pose.RightHand.Target == seatPose.RightHand.Target && pose.RightFoot.Target == seatPose.RightFoot.Target, "transition");
        Console.WriteLine($"seat {pose.Collider} torso {pose.Torso} match");
        for (int seat = 0; seat < 10; seat++)
        {
            Seat(actor, seat); VehicleCrewPoses.Seated(rig, actor, item, new(-100, 55), -1f, ref seatPose);
            Needs((seat < 2) == seatPose.AuthoredTrajectory, "isolation");
        }
        Vector2 last = default; Span<Vector2> points = stackalloc Vector2[7];
        Span<BoneTransform> bones = stackalloc BoneTransform[(int)HumanoidBone.Count];
        int n = (int)MathF.Ceiling(duration * 60);
        float maxError = 0;
        for (int i = 0; i <= n; i++)
        {
            float t = (float)i / n; plan.Evaluate(item, t, out Vector2 root, points);
            Vector2 world = VehicleAccessGeometry.World(item, root);
            if (i != 0) Needs(check.CanMove(last, world, 0, plan.ColliderIndex(t)), "path clearance");
            plan.Pose(item, actor, rig, t, false, false, ref pose);
            if (pose.Direction < 0)
            {
                HumanoidPoseSolver.Solve(rig, in pose, bones);
                maxError = MathF.Max(maxError, HumanoidPoseSolver.ContactError(rig, in pose, bones));
                for (int j = 0; j < bones.Length; j++) actor.AnimController.Limbs[j].body.SetTransformIgnoreContacts(bones[j].Position, bones[j].Angle, setPrevTransform: false);
                GameMain.World.Step(1f / 60);
                for (int j = 0; j < bones.Length; j++) Needs(Vector2.DistanceSquared(actor.AnimController.Limbs[j].body.SimPosition, bones[j].Position) < .000001f, "post-step");
            }
            last = world;
        }
        Needs(maxError < .002f, "native contact");
        Console.WriteLine($"mounted kinematic step: {maxError * 1000:f4} mm");
        Seat(actor, 0);
        for (int j = 0; j < 2; j++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                Needs(plan.SweepClear(item, check, a, b, false) && plan.HasGround(check, item.Scale) && check.Fits(last, 0, 1), "hot");
                plan.Evaluate(item, i * .001f, out _, points);
                plan.Pose(item, actor, rig, i * .001f, false, false, ref pose);
                VehicleCrewPoses.Seated(rig, actor, item, pose.Collider * 100, -1, ref seatPose);
            }
            long cost = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (j == 1) Needs(cost == 0, "hot allocation");
            Console.WriteLine($"1000 sweep & floor & fits & evaluate & pose & seat {cost} bytes");
        }
        item.body.LinearVelocity = new(.21f, 0); Needs(!plan.CabStationary(item), "speed");
        item.body.LinearVelocity = Vector2.Zero; floor.Enabled = false; Needs(!plan.HasGround(check, item.Scale), "no floor");
        Console.WriteLine("native fixture complete");
    }
}
