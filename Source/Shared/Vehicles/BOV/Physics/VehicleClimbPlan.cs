using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Animation;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleClimbPlan
{
    internal const float HatchLoweringStart = VehicleClimbMotion.HatchLoweringStart;
    private const float DeckSkin = 10f;
    internal readonly Vector2 Start, Grip, Step, Landing, Hatch;
    internal readonly float StandingHeight, Side;
    internal readonly bool OnDeck, DeckOnly, Door;
    internal readonly VehicleDoorFrame Frame;
    internal readonly bool GroundAnchored;
    private readonly float planeZ;
    private readonly Vector2 groundGrip, groundA, groundB;
    private readonly VehicleClimbMotion motion;
    internal readonly C4310Transit Transit;
    private readonly float headRadius;
    internal readonly float Heading;
    private bool Truck => Transit.Active;
    internal static bool IsCab(VehicleGeometry g, int seat) =>
        (uint)seat < 2 && g is { Name: "c4310", VehiclePrefab: "bovc4310", NominalScale: .5f, SeatCount: >= 2 } &&
        g.Seats[seat] is { Entry: VehicleEntryKind.Door, Hinge: HatchHinge.Leaf };
    internal static bool Anchored(VehicleGeometry geometry, int seat) => geometry.DoorGeometry != null || IsCab(geometry, seat) || C4310Passage.IsRear(geometry, seat);
    internal VehicleClimbPlan(Item vehicle, Character worker, Vector2 start, byte seat, bool onDeck, float authoritativeHeight = 0, VehicleDoorFrame? frame = null, Vector2 profile = default, float? heading = null)
    {
        Start = start; OnDeck = onDeck; DeckOnly = seat == VehicleSeats.Deck;
        Side = start.X < 0 ? -1 : 1;
        Grip = Side < 0 ? VehicleGeometry.For(vehicle).FrontGrip : VehicleGeometry.For(vehicle).RearGrip;
        Step = Side < 0 ? VehicleGeometry.For(vehicle).FrontStep : VehicleGeometry.For(vehicle).RearStep;
        float height = MeasureHeight(vehicle, worker);
        if (authoritativeHeight > 0) height = Math.Clamp(authoritativeHeight, 80, 400);
        StandingHeight = height;
        float headExtent = 20 / vehicle.Scale;
        if (worker.AnimController?.GetLimb(LimbType.Head)?.body is { } headBody)
            headExtent = ConvertUnits.ToDisplayUnits(headBody.Height * .5f + headBody.Radius) / vehicle.Scale;

        float entryDepth = height * .28f + headExtent + 12 / vehicle.Scale;
        float x = VehicleAccessGeometry.LandingX(vehicle, start);
        Landing = new(x, VehicleAccessGeometry.Deck(vehicle, x) + height + DeckSkin / vehicle.Scale);
        Hatch = VehicleAccessGeometry.HatchLocal(vehicle, seat);
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        Frame = frame ?? new VehicleDoorFrame(vehicle.WorldPosition, vehicle.body.Rotation, vehicle.body.Dir);
        Door = seat < geometry.SeatCount && geometry.Seats[seat].Entry == VehicleEntryKind.Door;
        planeZ = Door ? geometry.Seats[seat].Hatch.Z : 0f;
        GroundAnchored = Door && Anchored(geometry, seat);
        if (IsCab(geometry, seat) || C4310Passage.IsRear(geometry, seat))
        {
            Heading = heading ?? Yaw(vehicle);
            Transit = new(seat, start, VostokVehicleRiderComponent.SeatLocal(vehicle, seat), height, vehicle.Scale / 100f,
                geometry.Seats[seat].SeatDepth, profile, Heading);
            headRadius = headExtent * vehicle.Scale / 100f;
            return;
        }
        groundGrip = GroundAnchored ? (planeZ < 0 ? geometry.DoorGeometry.Negative : geometry.DoorGeometry.Positive).LowerGrip : Vector2.Zero;
        if (GroundAnchored)
        {
            float feet = height * vehicle.Scale;
            groundA = VehicleAccessGeometry.DoorWorld(vehicle, start, planeZ) - Vector2.UnitY * feet;
            groundB = new Vector2(VehicleAccessGeometry.DoorWorld(vehicle, groundGrip, planeZ).X, groundA.Y);
        }
        float ground = GroundAnchored ? start.Y - height / MathF.Cos(Frame.Rotation) : Door ? FloorLocal(vehicle, worker, Hatch.X, height) : GroundLocal(vehicle);
        if (Door)
        {
            Vector2 target = VehicleDoorMotion.SeatTarget(Hatch, VostokVehicleRiderComponent.SeatLocal(vehicle, seat), geometry.CrewVisibleSeated);
            motion = new VehicleClimbMotion(new VehicleDoorMotion(start, Hatch, target, ground, height,
                MathF.Sign(geometry.FrontExtent), vehicle.Scale / 100f, geometry.DoorGeometry, geometry.Seats[seat].Hatch.Z, geometry.Seats[seat].Headroom, Frame.GroundSlope,
                geometry.Seats[seat].Role is VehicleSeatRole.Driver or VehicleSeatRole.Gunner, headExtent));
            return;
        }
        float[] deck = new float[25];
        for (int i = 0; i < deck.Length; i++)
            deck[i] = VehicleAccessGeometry.Deck(vehicle, MathHelper.Lerp(start.X, Hatch.X, i / (float)(deck.Length - 1))) + DeckSkin / vehicle.Scale;
        motion = new VehicleClimbMotion(Start, Grip, Step, Landing, Hatch, height, entryDepth, onDeck, deck);
    }
    internal static float GroundLocal(Item vehicle) => -VehicleGeometry.For(vehicle).GroundY;

    internal static bool CaptureDoorGround(Item vehicle, Character worker, byte seat, Vector2 candidate, out Vector2 captured, float held = 0)
    {
        captured = candidate;
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        if (geometry.DoorGeometry == null) return true;
        var frame = new VehicleDoorFrame(vehicle.WorldPosition, vehicle.body.Rotation, vehicle.body.Dir);
        if (!frame.Valid) return Refuse("door frame is invalid", vehicle, worker, seat);
        if (seat >= geometry.SeatCount) return Refuse("seat " + seat + " is outside the seat table of " + geometry.SeatCount, vehicle, worker, seat);
        if (!DoorProjectionSupported(vehicle, seat)) return Refuse("door projection disagrees with the pose sockets: " + DoorProjectionDetail(vehicle, seat), vehicle, worker, seat);
        float height = MeasureHeight(vehicle, worker) * vehicle.Scale;
        float planeZ = geometry.Seats[seat].Hatch.Z;
        Vector2 world = VehicleAccessGeometry.DoorWorld(vehicle, candidate, planeZ);
        var clearance = new VehicleWorldClearance(worker, vehicle);
        Vector2 reference = world - Vector2.UnitY * height;
        if (!SampleGround(clearance, reference, height, out Vector2 floor)) return Refuse("no floor under the door at " + Fmt(reference) + " within reach " + height.ToString("0.0"), vehicle, worker, seat);
        var route = geometry.Seats[seat].Hatch.Z < 0 ? geometry.DoorGeometry.Negative : geometry.DoorGeometry.Positive;
        Vector2 low = VehicleAccessGeometry.DoorWorld(vehicle, route.LowerStep, planeZ);

        Vector2 stepReference = low - Vector2.UnitY * height;
        if (!SampleGround(clearance, stepReference, height, out Vector2 stepFloor)) return Refuse("no floor under the lower step at " + Fmt(stepReference) + " within reach " + height.ToString("0.0"), vehicle, worker, seat);
        float drop = ConvertUnits.ToSimUnits(low.Y - stepFloor.Y), allowed = (worker.AnimController?.ImpactTolerance ?? 0f) / 2f;
        if (drop < 0 || drop > allowed) return Refuse("lower step is " + drop.ToString("0.00") + " m above the floor under it, allowed 0.00.." + allowed.ToString("0.00") + " m (step " + Fmt(low) + ", floor " + Fmt(stepFloor) + ")", vehicle, worker, seat);
        Vector2 step = VehicleAccessGeometry.DoorWorld(vehicle, route.LowerGrip, planeZ);
        int samples = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(step.X - floor.X) / (height * .25f)));
        for (int i = 0; i <= samples; i++)
        {
            Vector2 expected = new(MathHelper.Lerp(floor.X, step.X, i / (float)samples), floor.Y);
            if (!SampleGround(clearance, expected, height, out Vector2 support)) return Refuse("walkway has no floor at " + Fmt(expected), vehicle, worker, seat);
            if (MathF.Abs(support.Y - floor.Y) > 28f) return Refuse("walkway floor steps " + (support.Y - floor.Y).ToString("0.0") + " at " + Fmt(expected) + ", allowed 28.0", vehicle, worker, seat);
        }
        captured = VehicleAccessGeometry.DoorLocal(vehicle, floor + Vector2.UnitY * height, planeZ);
        return true;
    }

    private bool Stationary(Item vehicle, in VehicleDoorFrame anchor)
    {
        var current = new VehicleDoorFrame(vehicle.WorldPosition, vehicle.body.Rotation, vehicle.body.Dir);
        return MathF.Abs(MathHelper.WrapAngle(Yaw(vehicle) - Heading)) <= .025f &&
            C4310CabMotion.Stable(in anchor, in current, vehicle.body.LinearVelocity, vehicle.body.AngularVelocity);
    }

    internal bool CabStationary(Item vehicle) => !Truck || Stationary(vehicle, in Frame);
    internal bool SweepClear(Item vehicle, VehicleWorldClearance clearance, float previousT, float nextT, bool exiting, float held = 0) =>
        !Truck || held == 1 || !Transit.Moving(previousT, nextT, exiting) || C4310Passage.Panel(vehicle, Transit.Index, clearance);

    private static readonly ConditionalWeakTable<Character, string> lastRefusal = new();

    internal static string TakeRefusal(Character worker)
    {
        if (worker == null || !lastRefusal.TryGetValue(worker, out string reason)) return "";
        lastRefusal.Remove(worker);
        return reason;
    }

    private static bool Refuse(string reason, Item vehicle, Character worker, byte seat)
    {
        lastRefusal.AddOrUpdate(worker, reason);
        Vostok.Core.ModLog.Message("BOV_EXIT door refused: character #" + worker.ID + " seat " + seat + " vehicle #" + vehicle.ID + " at " + Fmt(vehicle.WorldPosition) + " rotation " + vehicle.body.Rotation.ToString("0.000") + ": " + reason, Color.Orange);
        return false;
    }

    private static string Fmt(Vector2 point) => "(" + point.X.ToString("0.0") + "," + point.Y.ToString("0.0") + ")";

    internal static string DoorProjectionDetail(Item vehicle, byte seat)
    {
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        if (seat >= geometry.SeatCount) return "seat outside table";
        VehicleSeatSpec station = geometry.Seats[seat];
        var route = station.Hatch.Z < 0 ? geometry.DoorGeometry.Negative : geometry.DoorGeometry.Positive;
        return "seating " + Gap(vehicle, station.Seating) + ", hatch " + Gap(vehicle, station.Hatch) + ", upperGrip " + Gap(vehicle, new Vector3(route.UpperGrip, station.Hatch.Z)) +
            ", lowerStep " + Gap(vehicle, new Vector3(route.LowerStep, station.Hatch.Z)) + " (limit 2.0)";
    }

    private static string Gap(Item vehicle, Vector3 point) => MathF.Sqrt(Vector2.DistanceSquared(VehiclePoseSockets.World(vehicle, point),
        VehicleAccessGeometry.DoorWorld(vehicle, new Vector2(point.X, point.Y), point.Z))).ToString("0.00");

    internal static bool DoorProjectionSupported(Item vehicle, byte seat)
    {
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        if (geometry.DoorGeometry == null) return true;
        if (seat >= geometry.SeatCount) return false;
        VehicleSeatSpec station = geometry.Seats[seat];
        var route = station.Hatch.Z < 0 ? geometry.DoorGeometry.Negative : geometry.DoorGeometry.Positive;
        return ProjectionMatches(vehicle, station.Seating) && ProjectionMatches(vehicle, station.Hatch) && ProjectionMatches(vehicle, new Vector3(route.UpperGrip, station.Hatch.Z)) &&
            ProjectionMatches(vehicle, new Vector3(route.LowerStep, station.Hatch.Z));
    }
    private static bool ProjectionMatches(Item vehicle, Vector3 point)
    {
        Vector2 local = new(point.X, point.Y);
        Vector2 door = VehicleAccessGeometry.DoorWorld(vehicle, local, point.Z);
        return Vector2.DistanceSquared(VehiclePoseSockets.World(vehicle, point), door) <= 4f &&
            Vector2.DistanceSquared(VehicleAccessGeometry.DoorLocal(vehicle, door, point.Z), local) <= 4f;
    }

    private static bool SampleGround(VehicleWorldClearance clearance, Vector2 reference, float reach, out Vector2 floor)
    {
        Vector2 top = reference + Vector2.UnitY * reach, bottom = reference - Vector2.UnitY * reach;
        if (!clearance.Floor(top, bottom, Vector2.UnitY, out float fraction)) { floor = default; return false; }
        floor = Vector2.Lerp(top, bottom, fraction);
        return true;
    }

    internal bool HasGround(VehicleWorldClearance clearance, float scale)
    {
        if (!GroundAnchored) return true;
        float reach = StandingHeight * scale;
        return SampleGround(clearance, groundA, reach, out Vector2 floor) && MathF.Abs(floor.Y - groundA.Y) <= 28f &&
            SampleGround(clearance, groundB, reach, out floor) && MathF.Abs(floor.Y - groundA.Y) <= 28f;
    }

    internal string GroundReport(VehicleWorldClearance clearance, float scale)
    {
        float reach = StandingHeight * scale;
        string One(Vector2 point) => SampleGround(clearance, point, reach, out Vector2 floor)
            ? "floor " + (floor.Y - point.Y).ToString("0.0") + " from the anchor " + Fmt(point) : "no floor within " + reach.ToString("0.0") + " of " + Fmt(point);
        return "under the door: " + One(groundA) + "; under the lower grip: " + One(groundB);
    }

    internal static float FloorLocal(Item vehicle, Character worker, float x, float height)
    {
        float ground = GroundLocal(vehicle);
        Vector2 top = new(x, ground + height), bottom = new(x, ground - height);
        Vector2 up = VehicleCrewPoses.Up(vehicle.body.Rotation);
        return new VehicleWorldClearance(worker, vehicle).Floor(VehicleAccessGeometry.World(vehicle, top), VehicleAccessGeometry.World(vehicle, bottom), up, out float fraction)
            ? MathHelper.Lerp(top.Y, bottom.Y, fraction) : ground;
    }

    internal static float MeasureHeight(Item vehicle, Character worker)
    {
        if (worker.AnimController?.Collider is not { } collider) return 112 / vehicle.Scale;
        if (C4310Passage.IsTruck(vehicle) && worker.AnimController.collider is { Count: > 0 } shapes) collider = shapes[0];
        return Math.Clamp(ConvertUnits.ToDisplayUnits(collider.Height * .5f + collider.Radius +
            worker.AnimController.ColliderHeightFromFloor) / vehicle.Scale, 80, 400);
    }

    internal static float Yaw(Item vehicle) =>
        vehicle.GetComponent<VostokVehicleComponent>()?.Steering.Heading ?? (vehicle.body.Dir < 0 ? MathF.PI : 0f);

    internal void Evaluate(Item vehicle, float t, out Vector2 body, Span<Vector2> points, bool exiting = false, float held = 0)
    {
        if (!Truck)
        {
            motion.Evaluate(t, out body, points, exiting, GroundAnchored ? Relative(vehicle) : null);
            return;
        }
        float s = Transit.Seconds(t, exiting);
        var sample = Transit.Evaluate(s, exiting, Relative(vehicle), Heading, MathF.Max(held, C4310Transit.Opening(s, exiting)), held == 1);
        body = sample.Root * C4310CabMotion.Units;
        points[0] = sample.Hand * C4310CabMotion.Units;
        points[1] = sample.Support * C4310CabMotion.Units;
        points[2] = sample.Boot * C4310CabMotion.Units;
        points[3] = sample.Trail * C4310CabMotion.Units;
        points[4] = body;
        points[6] = sample.Hip * C4310CabMotion.Units;
        points[5] = points[6] + new Vector2(-MathF.Sin(sample.Lean), MathF.Cos(sample.Lean)) * (StandingHeight * .62f);
    }
    private Matrix Relative(Item vehicle)
    {
        var current = new VehicleDoorFrame(vehicle.WorldPosition, vehicle.body.Rotation, vehicle.body.Dir);
        return Frame.RelativeTo(in current, vehicle.Scale);
    }

    internal bool TryLeafOpening(float t, bool exiting, out float fraction)
    {
        fraction = Truck ? C4310Transit.Opening(Transit.Seconds(t, exiting), exiting) : 0f;
        return Truck;
    }
    internal float Duration(bool exiting = false) => Truck ? Transit.TotalDuration(exiting) : Door ? exiting ? motion.DoorMotion.ExitDuration : motion.DoorMotion.Duration : 0;
    internal float ApproachSeconds => Truck ? Transit.Approach : Door ? motion.DoorMotion.WalkShare * motion.DoorMotion.Duration : 0;
    internal float ExitDoorClearSeconds => Truck ? C4310CabMotion.ExitCross : Door ? motion.DoorMotion.ExitDoorClearSeconds : 0;
    internal int ColliderIndex(float t, bool exiting = false) => Truck ? C4310CabMotion.Collider(Transit.Seconds(t, exiting), exiting) : OnDeck && !DeckOnly && !Door && t >= .34f ? 1 : 0;
    internal float Facing(Item vehicle) => Truck ? -vehicle.body.Dir :
        MathF.Sign((OnDeck ? Hatch.X : Landing.X) - Start.X + .001f) * vehicle.body.Dir;
    internal void Pose(Item vehicle, Character worker, HumanoidSkeleton skeleton, float t, bool clipped, bool compact, ref HumanoidPose pose, bool exiting = false, float held = 0)
    {
        if (Truck)
        {
            float s = Transit.Seconds(t, exiting), support = C4310Transit.GroundWeight(s, exiting);
            float opening = MathF.Max(held, C4310Transit.Opening(s, exiting));
            Transit.Pose(skeleton, s, exiting, Relative(vehicle), Heading, opening,
                vehicle.body.Dir, vehicle.body.Rotation, ConvertUnits.ToSimUnits(vehicle.WorldPosition), headRadius, ref pose, held == 1,
                vehicle.GetComponent<VostokVehicleComponent>().Steering.SteerAngle / VehicleSteeringState.MaxSteerAngle);
            if (Transit.Index < 2 && pose.BehindVehicle)
            {
#if CLIENT
                vehicle.body.UpdateDrawPosition();
                float clipRot = vehicle.body.DrawRotation;
                Vector2 clipAnchor = vehicle.body.DrawPosition;
#else
                float clipRot = vehicle.body.Rotation;
                Vector2 clipAnchor = vehicle.WorldPosition;
#endif
                Vector2 cabUp = VehicleCrewPoses.Up(clipRot);
                pose.Clipped = true;
                pose.ClipNormal = cabUp;
                float clipMetres = MathHelper.Lerp(1.48f, C4310CabMotion.Sill.Y, Math.Clamp(opening * 1.4f, 0f, 1f));
                pose.ClipOrigin = clipAnchor + cabUp * (clipMetres * C4310CabMotion.Units * vehicle.Scale);
            }
            pose.Velocity = Vector2.Lerp(VehicleCrewPoses.PointVelocity(vehicle, ConvertUnits.ToDisplayUnits(pose.Collider), worker),
                -(worker.Submarine?.Velocity ?? Vector2.Zero), support);
            pose.AngularVelocity = vehicle.body.AngularVelocity * (1f - support);
            return;
        }
        Matrix cabinTransform = default;
        bool cabinPlane = Door && VehiclePoseSockets.TryCabinPlane(vehicle, planeZ, out cabinTransform);
        Vector2 up = cabinPlane ? VehiclePoseSockets.Up(vehicle) : VehicleCrewPoses.Up(vehicle.body.Rotation);
        float rotation = cabinPlane ? MathF.Atan2(-up.X, up.Y) : vehicle.body.Rotation;
        motion.Pose(skeleton, t, ConvertUnits.ToSimUnits(vehicle.Scale), vehicle.body.Dir, rotation,
            ConvertUnits.ToSimUnits(vehicle.WorldPosition), ref pose, exiting, GroundAnchored ? Relative(vehicle) : null,
            cabinPlane ? cabinTransform : null);
        Vector2 colliderWorld = ConvertUnits.ToDisplayUnits(pose.Collider);
        pose.ColliderIndex = compact && !Door ? 1 : 0;
        pose.Velocity = VehicleCrewPoses.PointVelocity(vehicle, colliderWorld, worker);
        if (GroundAnchored) pose.Velocity = Vector2.Lerp(pose.Velocity, -(worker.Submarine?.Velocity ?? Vector2.Zero), motion.DoorMotion.GroundWeight(t, exiting, 16));
        pose.AngularVelocity = vehicle.body.AngularVelocity;
        if (GroundAnchored) pose.AngularVelocity *= 1f - motion.DoorMotion.GroundWeight(t, exiting, 16);
        pose.VisibleBones = HumanoidBones.All;
        pose.CollidingBones = HumanoidBones.All;
        // Depth changes at the authored sill crossing, in the same time
        // domain as the door occupancy and the exit animation.
        bool inside = Door && (exiting ? t < motion.DoorMotion.ExitSillTime : t >= motion.DoorMotion.EnterTime);
        if (Door && !VehicleGeometry.For(vehicle).CrewVisibleSeated) { pose.BehindVehicle = inside; return; }
        if (Door ? !inside : !clipped) return;
        pose.Clipped = true;
        pose.ClipOrigin = VehicleAccessGeometry.World(vehicle, Hatch);
        pose.ClipNormal = up;
    }

}
