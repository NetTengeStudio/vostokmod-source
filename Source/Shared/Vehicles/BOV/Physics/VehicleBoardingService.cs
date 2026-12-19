using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Service;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal enum VehicleAccessFailure : byte { Unavailable, Incapacitated, Moving, Occupied, HatchDamaged, TooFar, Obstructed, ClimbBlocked }

internal static class VehicleBoardingService
{
    internal const float Duration = VehicleClimbMotion.HatchSeconds;
    internal const float DeckClimbDuration = VehicleClimbMotion.DeckSeconds, EmergeDuration = VehicleClimbMotion.EmergeSeconds, Skin = .06f;
    private const float HatchOpenSeconds = .4f, HatchCloseSeconds = .5f;
    private struct Climb
    {
        internal Item Vehicle;
        internal Character Worker;
        internal Vector2 Start;
        internal VehicleClimbPlan Plan;
        internal byte Seat;
        internal VehicleClimbClock Clock;
        internal VehicleClimbFollower Follower;
        internal readonly float Elapsed => Following ? Follower.Elapsed : Clock.Elapsed;
        internal float FinishWait, StunnedSeconds, Held;
        internal bool ReturningSeat, Truck;
        internal Vector2 Recovery;
        internal uint Revision, Route;
        internal float Tempo, TurnAge, PreviousTime;
        internal readonly bool Rewind => Truck && Reverse && !ReturningSeat;
        internal readonly bool ExitPath => Reverse && !Rewind;
        internal readonly float Path(float t) => Rewind ? 1f - t : t;
        internal double PublishAt;
        internal double SupportAt, Deadline;
        internal C4310Phase Phase;
        internal bool Active, OnDeck, Reverse, Following, Completing;
        internal VehicleWorldClearance Clearance;
        internal IDisposable Traversal;
        internal (Fixture Fixture, short Group)[] Decoupled;
#if SERVER
        internal Barotrauma.Networking.Client Owner;
#endif
    }
    private static (Fixture, short)[] Decouple(Character worker, Item vehicle)
    {
        short group = 0;
        if (vehicle.body?.FarseerBody is { } hull)
            foreach (Fixture fixture in hull.FixtureList) if (fixture.CollisionGroup < group) group = fixture.CollisionGroup;
        if (group == 0 || worker.AnimController == null) return null;
        var anim = worker.AnimController;
        int count = 0;
        foreach (var collider in anim.collider) count += collider?.FarseerBody?.FixtureList.Count ?? 0;
        foreach (var limb in anim.Limbs)
            if (limb is { Removed: false, IsSevered: false }) count += limb.body?.FarseerBody?.FixtureList.Count ?? 0;
        if (count == 0) return null;
        var saved = new (Fixture, short)[count];
        int index = 0;
        void Take(Body body)
        {
            if (body == null) return;
            foreach (Fixture fixture in body.FixtureList)
            {
                saved[index++] = (fixture, fixture.CollisionGroup);
                fixture.CollisionGroup = group;
            }
        }
        foreach (var collider in anim.collider) Take(collider?.FarseerBody);
        foreach (Limb limb in anim.Limbs)
            if (limb is { Removed: false, IsSevered: false }) Take(limb.body?.FarseerBody);
        return saved;
    }
    private static void Recouple(ref Climb climb)
    {
        if (climb.Decoupled == null) return;
        foreach (var (fixture, group) in climb.Decoupled) if (fixture?.Body != null) fixture.CollisionGroup = group;
        climb.Decoupled = null;
    }
    internal static float Tempo = 1f;

    private static float TravelStep(ref Climb climb, float dt)
    {
        if (!climb.Rewind || climb.TurnAge >= .18f) return dt;
        // Integral of smoothstep. Ease into backwards travel without resetting
        // the velocities stored in the limb springs.
        static float Travel(float seconds)
        {
            float u = Math.Clamp(seconds / .18f, 0f, 1f);
            return .18f * u * u * u * (1f - .5f * u) + MathF.Max(0f, seconds - .18f);
        }
        float old = climb.TurnAge;
        climb.TurnAge += dt;
        return Travel(climb.TurnAge) - Travel(old);
    }

    private static float PresentationTime(in Climb climb)
    {
#if CLIENT
        if (climb.Truck) return MathHelper.Lerp(climb.PreviousTime, climb.Elapsed, (float)Timing.Alpha);
#endif
        return climb.Elapsed;
    }

    internal static bool TruckPath(Character worker, out float seconds, out bool exit)
    {
        int i = Find(worker);
        seconds = 0;
        exit = false;
        if (i < 0 || !Climbs.At(i).Active || !Climbs.At(i).Truck) return false;
        ref readonly Climb climb = ref Climbs.At(i);
        exit = climb.ExitPath;
        seconds = climb.Plan.Transit.Seconds(climb.Path(PresentationTime(in climb) / DurationOf(in climb)), exit);
        return true;
    }

    internal static void Diagnostics()
    {
        int count = 0;
        for (int i = 0; i < Climbs.Count; i++)
        {
            ref readonly Climb climb = ref Climbs.At(i);
            if (!TruckPath(climb.Worker, out float seconds, out bool exit)) continue;
            float duration = DurationOf(in climb);
            string driver = HumanoidPoseDriver.IsDriven(climb.Worker) ? "HumanoidPoseDriver" : "native";
            Vostok.Core.ModLog.Message($"K4310 id={climb.Worker.ID} driver={driver} phase={C4310Transit.Phase(seconds, exit)} " +
                $"t={climb.Path(climb.Elapsed / duration):F3} duration={duration / climb.Tempo:F2}s speed={climb.Tempo:F2} " +
                $"rewind={climb.Rewind} remote={climb.Following} blocked={climb.Clock.BlockedSeconds:F2}s");
            count++;
        }
        Vostok.Core.ModLog.Message($"K4310 traversals={count} default={Tempo:F2} {HumanoidPoseDriver.Diagnostics}");
    }

    private static float DurationOf(in Climb climb) => climb.Plan.Door ? climb.Plan.Duration(climb.ExitPath) : climb.Reverse ? EmergeDuration : climb.Seat == VehicleSeats.Deck ? DeckClimbDuration : Duration;
    private static double traceUntil;
    private static void Trace(string message)
    {
        if (Timing.TotalTime < traceUntil) return;
        traceUntil = Timing.TotalTime + .5;
        Vostok.Core.ModLog.Message("BOV_BOARD " + message, Color.Orange);
    }
    private static readonly EntityStateStore<Character, Climb> Climbs = new();
    private static uint revision;
    private static readonly ClimbPoseSource PoseSource = new();

    private static int Find(Character worker) => worker == null ? -1 : Climbs.Index(worker.ID, worker);

    private static ref Climb Record(Character worker)
    {
        int stale = Climbs.Slot(worker.ID);
        if (stale >= 0 && !ReferenceEquals(Climbs.OwnerAt(stale), worker)) { Release(ref Climbs.At(stale)); Climbs.RemoveAt(stale); }
        return ref Climbs.Upsert(worker.ID, worker);
    }

    private static int SeatClimb(Item vehicle, int seat)
    {
        for (int i = 0; i < Climbs.Count; i++)
            if (Climbs.At(i).Active && Climbs.At(i).Vehicle == vehicle && Climbs.At(i).Seat == seat) return i;
        return -1;
    }

    private sealed class ClimbPoseSource : IHumanoidPoseSource
    {
        public Item Frame(Character character) => TryGetVehicle(character, out Item vehicle) ? vehicle : null;
        public bool Evaluate(Character character, HumanoidSkeleton skeleton, float deltaTime, ref HumanoidPose pose)
        {
            int index = Find(character);
            if (index < 0) return false;
            ref Climb climb = ref Climbs.At(index);
            if (!climb.Active || climb.Vehicle?.body == null) return false;
            character.DisableImpactDamageTimer = MathF.Max(character.DisableImpactDamageTimer, .3f);
            float t = Math.Clamp(climb.Elapsed / DurationOf(in climb), 0, 1);
            HumanoidPose next = default;
            bool entering = climb.OnDeck && climb.Seat < VehicleSeats.Max;
            climb.Plan.Pose(climb.Vehicle, character, skeleton, climb.Path(t), entering && t >= .4f, entering && t >= .34f, ref next, climb.ExitPath, climb.Held);
            pose = next;
            return true;
        }
    }
#if CLIENT
    private static double feedbackUntil;
    private static VehicleAccessFailure feedback;
    internal static bool Failure(out VehicleAccessFailure reason) { reason = feedback; return Timing.TotalTime < feedbackUntil; }
#endif
    internal static bool Deny(Character worker, Item vehicle, byte seat, VehicleAccessFailure reason)
    {
        Trace($"denied: {reason} seat={seat}");
#if SERVER
        VehicleBoardingChannel.Publish(vehicle, worker, seat, 3, 0, ++revision, new Vector2((byte)reason, 0), false);
#else
        if (worker == Character.Controlled) { feedback = reason; feedbackUntil = Timing.TotalTime + 4; }
#endif
        return false;
    }

    private struct DoorHoldEntry { internal Item Vehicle; internal bool TargetOpen; internal float Fraction; }
    private static readonly DoorHoldEntry[] DoorHolds = new DoorHoldEntry[4];

    internal static void SetDoorHold(Item vehicle, bool open)
    {
        if (vehicle == null || vehicle.Removed) return;
        int free = -1;
        for (int i = 0; i < DoorHolds.Length; i++)
        {
            if (ReferenceEquals(DoorHolds[i].Vehicle, vehicle)) { DoorHolds[i].TargetOpen = open; return; }
            if (free < 0 && (DoorHolds[i].Vehicle == null || DoorHolds[i].Vehicle.Removed || (!DoorHolds[i].TargetOpen && DoorHolds[i].Fraction <= 0.001f)))
                free = i;
        }
        if (open && free >= 0) DoorHolds[free] = new DoorHoldEntry { Vehicle = vehicle, TargetOpen = true, Fraction = 0f };
    }

    internal static void ClearDoorHolds() => Array.Clear(DoorHolds);

    private static void StepDoorHolds(float dt)
    {
        for (int i = 0; i < DoorHolds.Length; i++)
        {
            ref DoorHoldEntry e = ref DoorHolds[i];
            if (e.Vehicle == null || e.Vehicle.Removed) { e = default; continue; }
            float rate = e.TargetOpen ? (1f / MathF.Max(0.15f, HatchOpenSeconds)) : (1f / MathF.Max(0.15f, HatchCloseSeconds));
            e.Fraction = e.TargetOpen ? MathF.Min(1f, e.Fraction + dt * rate) : MathF.Max(0f, e.Fraction - dt * rate);
            if (!e.TargetOpen && e.Fraction <= 0.001f) e = default;
        }
    }

    internal static float DoorHoldFraction(Item vehicle)
    {
        if (vehicle == null) return 0f;
        for (int i = 0; i < DoorHolds.Length; i++)
            if (ReferenceEquals(DoorHolds[i].Vehicle, vehicle)) return DoorHolds[i].Fraction;
        return 0f;
    }

    internal static float HatchOpening(Item vehicle, int seat)
    {
        float held = DoorHoldFraction(vehicle);
        int index = SeatClimb(vehicle, seat);
        if (index < 0) return held;
        ref readonly Climb climb = ref Climbs.At(index);
        float duration = DurationOf(in climb), approach = climb.Plan.ApproachSeconds;
        if (climb.Plan.TryLeafOpening(climb.Path(PresentationTime(in climb) / duration), climb.ExitPath, out float fraction))
            return MathF.Max(climb.Held, fraction);
        float begin = climb.Reverse ? 0f : approach;
        float end = climb.Reverse ? duration - approach : duration;
        float climbOpen = Math.Clamp(MathF.Min((climb.Elapsed - begin) / HatchOpenSeconds, (end - climb.Elapsed) / HatchCloseSeconds), 0, 1);
        return MathF.Max(held, climbOpen);
    }
    internal static bool AvailableTo(Item vehicle, int seat, Character character)
    {
        if (C4310Passage.IsTruck(vehicle) && VehicleApproachService.Reserved(vehicle, seat, character)) return false;
        int index = SeatClimb(vehicle, seat);
        if (index < 0) return true;
        ref readonly Climb climb = ref Climbs.At(index);
        return climb.Worker == character && !climb.Reverse && climb.Elapsed >= DurationOf(in climb);
    }

    internal static bool RequestExit(Character worker, Item vehicle)
    {
        int index = Find(worker);
        if (!VehicleFleetStore.IsAuthoritative || index < 0) return false;
        ref Climb climb = ref Climbs.At(index);
        if (!climb.Active || climb.Vehicle != vehicle || climb.Reverse) return false;
        if (climb.Truck)
        {
            // Keep the original route, floor samples, pose binding and grip. X only
            // changes the direction of its clock, including inside the silhouette.
            float duration = climb.Plan.Duration();
            climb.Reverse = true;
            climb.Clock.Synchronize(Math.Clamp(duration - climb.Elapsed, 0, duration));
            climb.PreviousTime = climb.Elapsed;
            climb.TurnAge = 0;
            climb.Deadline = Timing.TotalTime + (duration - climb.Elapsed) / climb.Tempo + 3;
            Publish(in climb, 0, true);
        }
        else Cancel(worker);
        if (worker.SelectedItem == vehicle) worker.SelectedItem = null;
        return true;
    }

    internal static bool IsEmerging(Character character)
    {
        int index = Find(character);
        return index >= 0 && Climbs.At(index).Active && Climbs.At(index).Reverse;
    }
    internal static bool IsBoarding(Character character)
    {
        int index = Find(character);
        return index >= 0 && Climbs.At(index).Active;
    }
    internal static bool TryGetVehicle(Character character, out Item vehicle)
    {
        int index = Find(character);
        vehicle = index >= 0 && Climbs.At(index).Active ? Climbs.At(index).Vehicle : null;
        return vehicle != null;
    }
    internal static bool TryGetSeat(Character character, out int seat)
    {
        int index = Find(character);
        seat = index >= 0 && Climbs.At(index).Active ? Climbs.At(index).Seat : -1;
        return (uint)seat < VehicleSeats.Max;
    }
    internal static Character Traversing(Item vehicle, int seat)
    {
        int i = SeatClimb(vehicle, seat);
        return i < 0 ? null : Climbs.At(i).Worker;
    }

    internal static ulong ActiveSeatMask(Item vehicle)
    {
        ulong mask = 0UL;
        for (int i = 0; i < Climbs.Count; i++)
        {
            ref readonly Climb climb = ref Climbs.At(i);
            if (climb.Active && climb.Vehicle == vehicle && climb.Seat < 64) mask |= 1UL << climb.Seat;
        }
        return mask;
    }
    // A parked rotorcraft may weathervane slightly as the rotor winds down.
    // The projected door, landing gear and angular speed determine access.
    internal static bool ExitAligned(Item item, VostokVehicleComponent tracked, byte seat)
    {
        if (tracked.Interaction.Cabin != null) return C4310Passage.Stationary(item);
        if (tracked.Rotor == null || VehicleGeometry.For(item).DoorGeometry == null) return tracked.Steering.Aligned;
        return tracked.Rotor.Report.WeightOnWheels && MathF.Abs(tracked.Steering.YawRate) < .1f &&
            tracked.Steering.Projection >= MathF.Cos(MathF.PI/18) && VehicleClimbPlan.DoorProjectionSupported(item, seat);
    }

    internal static bool DoorOccupied(Character worker)
    {
        int index = Find(worker);
        if (index < 0) return false;
        ref readonly Climb climb = ref Climbs.At(index);
        return climb.Active && (!climb.Plan.Door || climb.Elapsed < climb.Plan.ExitDoorClearSeconds);
    }

    internal static bool TraversingOwnHull(Character character, Item vehicle)
    {
        int index = Find(character);
        if (index < 0) return false;
        ref readonly Climb climb = ref Climbs.At(index);
        if (!climb.Active || !climb.OnDeck || climb.Seat >= VehicleSeats.Max || !climb.Reverse && climb.Elapsed < Duration * .4f ||
            climb.Vehicle != vehicle || character.AnimController is not HumanoidAnimController) return false;
        Vector2 local = Local(vehicle, character.WorldPosition);
        Vector2 hatch = climb.Plan.Hatch;
        float height = climb.Plan.StandingHeight;
        return MathF.Abs(local.X - hatch.X) * vehicle.Scale <= 70 && local.Y >= hatch.Y - height * 1.6f && local.Y <= hatch.Y + height + 40;
    }
    internal static Vector2 Hatch(Item vehicle, byte seat)
    {
        Vector2 point = VehicleAccessGeometry.HatchLocal(vehicle, seat);
        if (seat < 10 && C4310Passage.IsTruck(vehicle)) point.X += C4310Transit.DoorOffset(seat, VehicleClimbPlan.Yaw(vehicle));
        return VehicleAccessGeometry.World(vehicle, point);
    }
    internal const float EntryAbove = 35f, EntryReach = 125f, EntryStandoff = (EntryAbove + EntryReach) * .5f;
    internal static bool CanEnter(Character worker, Item vehicle, byte seat)
    {
        int index = Find(worker);
        if (index >= 0)
        {
            ref readonly Climb climb = ref Climbs.At(index);
            if (climb.Active && climb.Vehicle == vehicle && climb.Seat == seat) return climb.Elapsed >= DurationOf(in climb);
        }
        if (seat == VehicleSeats.Deck) return false;
        Vector2 local = Local(vehicle, worker.WorldPosition);
        Vector2 hatch = VehicleAccessGeometry.HatchLocal(vehicle, seat);
        return local.Y >= hatch.Y + EntryAbove && Vector2.DistanceSquared(local, hatch) < EntryReach * EntryReach &&
            ClearanceFor(worker, vehicle).HasLineOfSight(worker.WorldPosition, Hatch(vehicle, seat));
    }
    private static VehicleWorldClearance ClearanceFor(Character worker, Item vehicle)
    {
        int index = Find(worker);
        return index >= 0 && Climbs.At(index).Active && Climbs.At(index).Vehicle == vehicle
            ? Climbs.At(index).Clearance : new VehicleWorldClearance(worker, vehicle, Skin);
    }
    internal static Vector2 Local(Item vehicle, Vector2 world) => VehicleAccessGeometry.Local(vehicle, world);
    internal static bool Begin(Character worker, Item vehicle, byte seat, bool approach = true)
    {
        if (GameMain.NetworkMember?.IsClient == true || seat >= VehicleGeometry.For(vehicle).SeatCount && seat != VehicleSeats.Deck ||
            worker is not { Removed: false, IsDead: false, IsIncapacitated: false, CanInteract: true, AnimController: HumanoidAnimController } ||
            vehicle is not { Removed: false, Condition: > 0, body: { Enabled: true } } ||
            VostokVehicleRiderComponent.IsSeated(worker) || vehicle.GetComponent<VostokVehicleComponent>() is not { } component)
            return Deny(worker, vehicle, seat, VehicleAccessFailure.Unavailable);
        if (worker.AnimController.Collider == null || worker.AnimController.Limbs == null)
            return Deny(worker, vehicle, seat, VehicleAccessFailure.Unavailable);
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        bool crewSeat = seat < geometry.SeatCount;
        bool door = crewSeat && geometry.Seats[seat].Entry == VehicleEntryKind.Door;
        bool truck = door && C4310Passage.IsTruck(vehicle);
        if (truck && (worker.IsRagdolled || worker.Stun > 0 || !Intact(worker)))
            return Deny(worker, vehicle, seat, VehicleAccessFailure.Incapacitated);
        if (truck ? !C4310Passage.Stationary(vehicle) :
            vehicle.body.LinearVelocity.LengthSquared() > VehicleCollisionPolicy.StationarySpeedSquared ||
            MathF.Abs(vehicle.body.AngularVelocity) > .2f || !component.Steering.Aligned)
            return Deny(worker, vehicle, seat, VehicleAccessFailure.Moving);
        if (IsBoarding(worker) || crewSeat && (VostokVehicleRiderComponent.Occupant(vehicle, seat) != null ||
            !AvailableTo(vehicle, seat, worker) || !C4310Hatches.CanTraverse(vehicle, seat)))
            return Deny(worker, vehicle, seat, VehicleAccessFailure.Occupied);
        if (crewSeat && component.Modules.Health(VehicleModuleId.Hatch) <= .1f) return Deny(worker, vehicle, seat, VehicleAccessFailure.HatchDamaged);
        if (component.TurretDetached && crewSeat && geometry.Seats[seat].Turret) return Deny(worker, vehicle, seat, VehicleAccessFailure.Unavailable);
        Vector2 start = Local(vehicle, worker.WorldPosition);
        bool onDeck = VehicleAccessGeometry.OnDeck(worker, vehicle);
        if (onDeck && seat == VehicleSeats.Deck) return false;
        if (seat == VehicleSeats.Deck && geometry.IsRotorcraft) return Deny(worker, vehicle, seat, VehicleAccessFailure.Unavailable);
        VehicleEntryFrame frame = new(geometry.FrontExtent, geometry.RearExtent, geometry.RearClimb, vehicle.Scale, geometry.FrontClimb);
        VehicleEntryVerdict verdict;
        float approachX = 0f;
        if (door)
        {
            Vector2 sill = VehicleAccessGeometry.HatchLocal(vehicle, seat);
            verdict = onDeck ? VehicleEntryVerdict.TooFar : truck ? C4310Passage.Reach(vehicle, start, seat, out approachX) : VehicleEntryReach.Door(in frame, start.X, start.Y, sill.X, sill.Y, out approachX);
        }
        else if (crewSeat)
        {
            approachX = start.X;
            verdict = onDeck ? VehicleEntryReach.Hatch(in frame, start.X, VehicleAccessGeometry.HatchLocal(vehicle, seat).X,
                geometry.Seats[seat].Role == VehicleSeatRole.Driver, out approachX) : VehicleEntryVerdict.TooFar;
        }
        else verdict = VehicleEntryReach.Ground(in frame, start.X, start.Y, out approachX);
        if (verdict == VehicleEntryVerdict.Approach && approach && VehicleApproachService.Begin(worker, vehicle, seat, approachX)) return true;
        if (verdict != VehicleEntryVerdict.InReach) return Deny(worker, vehicle, seat, VehicleAccessFailure.TooFar);
        Vector2 grab = VehicleAccessGeometry.World(vehicle, start.X < 0 ? geometry.FrontGrip : geometry.RearGrip);
        Vector2 targetPoint = seat == VehicleSeats.Deck
            ? grab
            : (onDeck || door ? Hatch(vehicle, seat) : grab);
        var clearance = new VehicleWorldClearance(worker, vehicle, Skin);
        if (!clearance.HasLineOfSight(worker.WorldPosition, targetPoint))
            return Deny(worker, vehicle, seat, VehicleAccessFailure.Obstructed);
        float held = C4310Hatches.Held(vehicle, seat);
        Vector2 profile = default;
        if (door && !(truck ? C4310Passage.Capture(vehicle, worker, seat, start, held, clearance, out start, out profile)
            : VehicleClimbPlan.CaptureDoorGround(vehicle, worker, seat, start, out start, held)))
            return Deny(worker, vehicle, seat, VehicleAccessFailure.ClimbBlocked);
        if (truck && worker.SelectedItem == vehicle) worker.SelectedItem = null;
        endings.Remove(worker);
        ref Climb created = ref Record(worker);
        created = new Climb { Vehicle = vehicle, Worker = worker, Seat = seat, Start = start,
            Active = true, Revision = ++revision, OnDeck = onDeck || door,
            Clearance = clearance, Recovery = worker.WorldPosition, Held = held, Truck = truck,
            Traversal = component.Interaction.AcquireTraversal(),
            Plan = new VehicleClimbPlan(vehicle, worker, start, seat, onDeck || door, profile: profile)
#if SERVER
            , Owner = VehicleCharacterOwnership.OwnerFor(worker)
#endif
        };
        created.Route = created.Revision;
        created.Tempo = truck ? Tempo : 1f;
        created.Deadline = Timing.TotalTime + DurationOf(in created) / created.Tempo + 3;
        created.Decoupled = Decouple(worker, vehicle);
        HumanoidPoseDriver.Acquire(worker, PoseSource);
        Publish(in created, 0, reliable: true);
        return true;
    }
    internal static bool BeginEmerge(Character worker, Item vehicle, byte seat, Vector2 destination)
    {
        if (GameMain.NetworkMember?.IsClient == true || vehicle is not { Removed: false, body: { Enabled: true } } ||
            seat >= VehicleGeometry.For(vehicle).SeatCount ||
            !float.IsFinite(destination.X) || !float.IsFinite(destination.Y) ||
            worker is not { Removed: false, IsDead: false, AnimController: HumanoidAnimController } ||
            vehicle.GetComponent<VostokVehicleComponent>() is not { } component ||
            worker.AnimController.Collider == null || worker.AnimController.Limbs == null) return false;
        Vector2 start = VehicleGeometry.For(vehicle).DoorGeometry != null
            ? VehicleAccessGeometry.DoorLocal(vehicle, destination, VehicleGeometry.For(vehicle).Seats[seat].Hatch.Z)
            : Local(vehicle, destination);
        float held = C4310Hatches.Held(vehicle, seat);
        bool truck = C4310Passage.IsTruck(vehicle);
        var clearance = new VehicleWorldClearance(worker, vehicle, Skin);
        Vector2 profile = default;
        if (IsBoarding(worker) || SeatClimb(vehicle, seat) >= 0 || !C4310Hatches.CanTraverse(vehicle, seat) ||
            !(truck ? Intact(worker) && C4310Passage.Outside(vehicle, worker, destination) &&
                C4310Passage.Capture(vehicle, worker, seat, start, held, clearance, out start, out profile)
                : VehicleClimbPlan.CaptureDoorGround(vehicle, worker, seat, start, out start, held))) return false;
        endings.Remove(worker);
        var plan = new VehicleClimbPlan(vehicle, worker, start, seat, true, profile: profile);
        ref Climb created = ref Record(worker);
        created = new Climb { Vehicle = vehicle, Worker = worker, Seat = seat, Start = start, Active = true, Reverse = true,
            Revision = ++revision, OnDeck = true, Clearance = clearance,
            Recovery = destination, ReturningSeat = truck, Truck = truck, Held = held,
            Traversal = component.Interaction.AcquireTraversal(), Plan = plan
#if SERVER
            , Owner = VehicleCharacterOwnership.OwnerFor(worker)
#endif
        };
        created.Route = created.Revision;
        created.Tempo = truck ? Tempo : 1f;
        created.Deadline = Timing.TotalTime + DurationOf(in created) / created.Tempo + 3;
        created.Decoupled = Decouple(worker, vehicle);
        HumanoidPoseDriver.Acquire(worker, PoseSource);
        Publish(in created, 0, reliable: true);
        return true;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Character, string> endings = new();
    internal static void Ended(Character worker, string reason) { if (worker != null) endings.AddOrUpdate(worker, reason); }
    internal static string LastEnding(Character worker) => worker != null && endings.TryGetValue(worker, out string reason) ? reason : "";
    internal static void Cancel(Character worker, bool recover = true)
    {
        int index = Find(worker);
        if (index < 0 || !Climbs.At(index).Active) return;
        ref Climb climb = ref Climbs.At(index);
        Publish(in climb, 2); Release(ref climb, recover || climb.Truck);
    }
    private const float MaximumStunHold = 1.5f;
    private const double ClientSilenceLimit = 6;

    private const int CrouchCollider = 1;

    private static void Recover(Character worker, VehicleWorldClearance clearance, Vector2 recovery)
    {
        if (worker is not { Removed: false } || clearance == null || clearance.Fits(worker.WorldPosition)) return;
        if (worker.AnimController is HumanoidAnimController anim && clearance.Fits(worker.WorldPosition, 0f, CrouchCollider))
        {
            anim.Crouching = true;
            return;
        }
        if (clearance.Fits(recovery)) worker.TeleportTo(recovery);
    }
    private static void PublishProgress(ref Climb climb)
    {
        if (Timing.TotalTime < climb.PublishAt) return;
        climb.PublishAt = Timing.TotalTime + (climb.Truck ? .22 : .1);
        Publish(in climb, 0);
    }
    private static void Release(ref Climb climb, bool recover = false)
    {
        Character worker = climb.Worker;
        VehicleWorldClearance clearance = climb.Clearance;
        Vector2 recovery = climb.Recovery;
        bool active = climb.Active;
        bool anchored = climb.Plan.GroundAnchored;
        Item vehicle = climb.Vehicle;
        int seat = climb.Seat;
        bool truck = climb.Truck;
        bool interrupted = active && truck && recover && VehicleFleetStore.IsAuthoritative;
        if (interrupted)
        {
            C4310Hatches.Interrupted(vehicle, seat, HatchOpening(vehicle, seat));
            if (climb.ReturningSeat && worker is { Removed: false, IsDead: false, IsIncapacitated: false, IsRagdolled: false, Stun: <= 0 } && vehicle is { Removed: false, Condition: > 0, body.Enabled: true } &&
                !C4310Passage.SafeLanding(vehicle, worker, worker.WorldPosition) &&
#if SERVER
                (climb.Owner == null || VehicleCharacterOwnership.StillControls(climb.Owner, worker)) &&
#endif
                VostokVehicleRiderComponent.RestoreSeat(vehicle, worker, seat)) recover = false;
        }
        try
        {
            if (climb.Active) HumanoidPoseDriver.Release(climb.Worker, PoseSource);
        }
        finally
        {
            climb.Traversal?.Dispose();
            Recouple(ref climb);
        }
        Character previous = climb.Worker; uint previousRevision = climb.Revision;
        VehicleClimbFollower follower = climb.Follower;
        follower.Release();
        climb = new Climb { Worker = previous, Revision = previousRevision, Follower = follower };
        if (!recover || !active) return;
        if (interrupted) C4310Passage.Recover(vehicle, worker, seat, recovery);
        else if (!truck) Recover(worker, anchored ? new VehicleWorldClearance(worker) : clearance, recovery);
    }
    internal static void Reset()
    {
        for (int i = 0; i < Climbs.Count; i++) Release(ref Climbs.At(i));
        Climbs.Clear();
        ClearDoorHolds();
        revision = 0;
#if CLIENT
        feedbackUntil = 0;
#endif
    }
    internal static void RemoveItem(ushort id)
    {
        for (int i = 0; i < Climbs.Count; i++) if (Climbs.At(i).Vehicle?.ID == id) Release(ref Climbs.At(i), Climbs.At(i).Truck);
        for (int i = 0; i < DoorHolds.Length; i++) if (DoorHolds[i].Vehicle?.ID == id) DoorHolds[i] = default;
    }

    internal static void Step(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0) return;
        StepDoorHolds(dt);
        bool authoritative = GameMain.NetworkMember?.IsClient != true;
        Span<Vector2> points = stackalloc Vector2[7];
        for (int i = Climbs.Count - 1; i >= 0; i--)
        {
            ref Climb climb = ref Climbs.At(i);
            if (!climb.Active)
            {
                if (Climbs.OwnerAt(i).Removed) Climbs.RemoveAt(i);
                continue;
            }
            climb.PreviousTime = climb.Elapsed;
            if (climb.Truck && authoritative && (Timing.TotalTime > climb.Deadline || climb.Worker.Removed || climb.Worker.IsRagdolled ||
                climb.Worker.DisabledByEvent || climb.Worker.IsIncapacitated))
            {
                Ended(climb.Worker, "truck traversal interrupted");
                Publish(in climb, 2);
                Release(ref climb, true);
                continue;
            }
            if (climb.Plan.GroundAnchored && !HumanoidPoseDriver.IsDriven(climb.Worker))
            { Ended(climb.Worker, "climb cancelled: pose driver released"); if (authoritative) Publish(in climb, 2); Release(ref climb, true); continue; }
#if SERVER
            if (climb.Owner != null && !VehicleCharacterOwnership.StillControls(climb.Owner, climb.Worker))
            { Publish(in climb, 2); Release(ref climb, true); continue; }
#endif
            if (climb.Worker is { Removed: false, IsDead: false })
                climb.Worker.DisableImpactDamageTimer = MathF.Max(climb.Worker.DisableImpactDamageTimer, .3f);
            if (!authoritative)
            {
                if (climb.Worker is not { Removed: false, IsDead: false } || climb.Vehicle is not { Removed: false } ||
                    Timing.TotalTime - climb.Follower.ReceivedAt > ClientSilenceLimit)
                { Release(ref climb); continue; }
                float duration = DurationOf(in climb);
                climb.Follower.Advance(TravelStep(ref climb, dt), duration, Timing.TotalTime);
                if (climb.Completing && climb.Elapsed >= MathF.Min(duration, climb.Follower.Authoritative))
                {
                    Item vehicle = climb.Vehicle; Character worker = climb.Worker; byte seat = climb.Seat;
                    bool seated = false;
#if CLIENT
                    if (climb.Reverse && climb.Truck)
                        Input.VehicleCrewStateChannel.Landed(vehicle.ID, worker.ID, seat);
                    if (!climb.Reverse && seat < VehicleSeats.Max)
                    {
                        if (Input.VehicleCrewStateChannel.ConfirmsSeat(vehicle.ID, worker.ID, seat))
                            seated = VostokVehicleRiderComponent.RestoreSeat(vehicle, worker, seat);
                        else if (Timing.TotalTime - climb.Follower.ReceivedAt < .65) continue;
                    }
#endif
                    if (!seated) HumanoidPoseDriver.Commit(worker, PoseSource, dt);
                    Release(ref climb);
                }
                continue;
            }
            if (climb.Worker is { Removed: false, IsDead: false, IsIncapacitated: false, Stun: > 0 } stunned && stunned.Stun < MaximumStunHold)
            {
                climb.StunnedSeconds += dt;
                if (climb.StunnedSeconds < MaximumStunHold) { PublishProgress(ref climb); continue; }
                if (climb.Truck) { Publish(in climb, 2); Release(ref climb, true); continue; }
            }
            else climb.StunnedSeconds = 0;
            if (climb.Worker is not { Removed: false, IsDead: false, IsIncapacitated: false, CanInteract: true } ||
                climb.Vehicle is not { Removed: false, Condition: > 0, body: { Enabled: true } } ||
                !climb.Truck && (climb.Vehicle.body.LinearVelocity.LengthSquared() > VehicleCollisionPolicy.StationarySpeedSquared ||
                MathF.Abs(climb.Vehicle.body.AngularVelocity) > .2f ||
                !(climb.Reverse ? ExitAligned(climb.Vehicle, climb.Vehicle.GetComponent<VostokVehicleComponent>(),climb.Seat)
                    : climb.Vehicle.GetComponent<VostokVehicleComponent>().Steering.Aligned)) ||
                climb.Truck && (!C4310Passage.Stationary(climb.Vehicle) || !climb.Plan.CabStationary(climb.Vehicle) ||
                    climb.Plan.Frame.Direction != (climb.Vehicle.body.Dir < 0 ? -1 : 1)) ||
                climb.Plan.GroundAnchored && (climb.Vehicle.GetComponent<VostokVehicleComponent>().Modules.Health(VehicleModuleId.Hatch) <= .1f || !Intact(climb.Worker)) ||
                VostokVehicleRiderComponent.IsSeated(climb.Worker))
            {
                Ended(climb.Worker, $"climb cancelled: speed={climb.Vehicle?.body?.LinearVelocity.Length():0.00} m/s spin={climb.Vehicle?.body?.AngularVelocity:0.00} aligned={climb.Vehicle?.GetComponent<VostokVehicleComponent>()?.Steering.Aligned} canInteract={climb.Worker?.CanInteract} stun={climb.Worker?.Stun:0.00} incapacitated={climb.Worker?.IsIncapacitated} hatch={climb.Vehicle?.GetComponent<VostokVehicleComponent>()?.Modules.Health(VehicleModuleId.Hatch):0.00}");
                VehicleServiceTrace.Log("BOARD", $"cancelled:moving={climb.Vehicle?.body?.LinearVelocity.Length():0.00}/{climb.Vehicle?.body?.AngularVelocity:0.00} aligned={climb.Vehicle?.GetComponent<VostokVehicleComponent>()?.Steering.Aligned} canInteract={climb.Worker?.CanInteract} stun={climb.Worker?.Stun:0.00} incapacitated={climb.Worker?.IsIncapacitated} seated={VostokVehicleRiderComponent.IsSeated(climb.Worker)}");
                Publish(in climb, 2); Release(ref climb, true); continue;
            }
            float targetDuration = DurationOf(in climb);
            if (climb.Plan.GroundAnchored && Timing.TotalTime >= climb.SupportAt)
            {
                climb.SupportAt = Timing.TotalTime + .1;
                bool facing = (climb.Vehicle.body.Dir < 0f ? -1f : 1f) == climb.Plan.Frame.Direction;
                bool projection = VehicleClimbPlan.DoorProjectionSupported(climb.Vehicle, climb.Seat);
                bool ground = facing && projection && (climb.Truck
                    ? C4310Passage.Supported(climb.Vehicle, climb.Clearance, climb.Seat, climb.Start, climb.Plan.StandingHeight, climb.Plan.Transit.Profile)
                    : climb.Plan.HasGround(climb.Clearance, climb.Vehicle.Scale));
                if (!ground)
                {
                    string why = !facing ? $"the aircraft changed facing (dir {climb.Vehicle.body.Dir:0.0}, planned {climb.Plan.Frame.Direction:0.0})"
                        : !projection ? "door projection unsupported: " + VehicleClimbPlan.DoorProjectionDetail(climb.Vehicle, climb.Seat)
                        : climb.Truck ? "truck footing changed" : "no ground " + climb.Plan.GroundReport(climb.Clearance, climb.Vehicle.Scale);
                    Ended(climb.Worker, "climb cancelled: no ground or unsupported door projection under the exit (" + why + ")");
                    Publish(in climb, 2); Release(ref climb, true); continue;
                }
            }
            float travel = TravelStep(ref climb, dt) * climb.Tempo;
            float nextT = climb.Path(climb.Clock.Next(travel, targetDuration) / targetDuration);
            {
                float previousT = climb.Path(climb.Elapsed / targetDuration);
                climb.Plan.Evaluate(climb.Vehicle, previousT, out Vector2 previousLocal, points, climb.ExitPath, climb.Held);
                climb.Plan.Evaluate(climb.Vehicle, nextT, out Vector2 nextLocal, points, climb.ExitPath, climb.Held);
                Vector2 from = VehicleAccessGeometry.World(climb.Vehicle, previousLocal);
                Vector2 to = VehicleAccessGeometry.World(climb.Vehicle, nextLocal);
                float collisionT = climb.Reverse && !climb.Plan.Door ? 1f - nextT : nextT;
                if (!climb.Plan.SweepClear(climb.Vehicle, climb.Clearance, previousT, nextT, climb.ExitPath, climb.Held) ||
                    !climb.Clearance.CanMove(from, to, climb.Vehicle.body.Rotation, climb.Plan.ColliderIndex(collisionT, climb.ExitPath)))
                {
                    climb.Clock.Advance(dt, targetDuration, false);
                    PublishProgress(ref climb);
                    if (climb.Clock.BlockedSeconds >= .6f)
                    {
                        Ended(climb.Worker, $"climb cancelled: blocked by {climb.Clearance.Blocker}");
                        Trace($"blocked by {climb.Clearance.Blocker} at t={nextT:0.00}: {Local(climb.Vehicle, from)} -> {Local(climb.Vehicle, to)} seat={climb.Seat}");
                        Deny(climb.Worker, climb.Vehicle, climb.Seat, VehicleAccessFailure.ClimbBlocked);
                        Publish(in climb, 2); Release(ref climb, true);
                    }
                    continue;
                }
            }
            climb.Clock.Advance(travel, targetDuration, true);
            if (climb.Truck)
            {
                var phase = C4310Transit.Phase(climb.Plan.Transit.Seconds(nextT, climb.ExitPath), climb.ExitPath);
                if (phase != climb.Phase)
                {
                    climb.Phase = phase;
                    Publish(in climb, 0, true);
                    climb.PublishAt = Timing.TotalTime + (climb.Truck ? .22 : .1);
                }
            }
            PublishProgress(ref climb);
            if (climb.Elapsed < targetDuration) continue;
            if (climb.Reverse)
            {
                bool committed = (!climb.Truck || (climb.Rewind
                    ? climb.Clearance.Fits(VehicleAccessGeometry.World(climb.Vehicle, climb.Start), 0, 0)
                    : C4310Passage.SafeLanding(climb.Vehicle, climb.Worker, climb.Recovery))) &&
                    HumanoidPoseDriver.Commit(climb.Worker, PoseSource, dt);
                Ended(climb.Worker, committed ? "exited" : "exit pose failed");
                Publish(in climb, committed ? (byte)1 : (byte)2);
                Release(ref climb, !committed); continue;
            }
            climb.FinishWait += dt;
            bool reached = CanEnter(climb.Worker, climb.Vehicle, climb.Seat);
            if (reached)
            {
                Item vehicle = climb.Vehicle; Character worker = climb.Worker; byte seat = climb.Seat;
                bool poseReady = seat != VehicleSeats.Deck || HumanoidPoseDriver.Commit(worker, PoseSource, dt);
                bool accepted = poseReady && Plugin.CompleteBoarding(worker, vehicle.ID, seat);
                int after = Find(worker);
                if (after < 0) continue;
                ref Climb finished = ref Climbs.At(after);
                Publish(in finished, accepted ? (byte)1 : (byte)2);
                Release(ref finished, !accepted);
            }
            else if (climb.FinishWait > 1.5f)
            { VehicleServiceTrace.Log("BOARD", $"blocked at end:worker={Local(climb.Vehicle, climb.Worker.WorldPosition)} seat={climb.Seat} onDeck={climb.OnDeck}"); Deny(climb.Worker, climb.Vehicle, climb.Seat, VehicleAccessFailure.ClimbBlocked); Publish(in climb, 2); Release(ref climb, true); }
        }
    }
    internal static bool Intact(Character worker) =>
        worker.AnimController?.GetLimb(LimbType.LeftHand) is { Removed: false, IsSevered: false } &&
        worker.AnimController.GetLimb(LimbType.RightHand) is { Removed: false, IsSevered: false } &&
        worker.AnimController.GetLimb(LimbType.LeftFoot) is { Removed: false, IsSevered: false } &&
        worker.AnimController.GetLimb(LimbType.RightFoot) is { Removed: false, IsSevered: false };
    private static void Publish(in Climb climb, byte phase, bool reliable = false)
    {
        VehicleBoardingChannel.Publish(climb.Vehicle, climb.Worker, climb.Seat, phase, climb.Elapsed, ++revision, climb.Start, climb.OnDeck,
            climb.Plan.StandingHeight, climb.Reverse, phase == 0 && (climb.Clock.BlockedSeconds > 0 || climb.StunnedSeconds > 0), reliable || phase != 0,
            climb.Plan.GroundAnchored ? climb.Plan.Frame : null, climb.Plan.Transit.Profile, climb.Held, climb.Plan.Heading, climb.Tempo, climb.Rewind, climb.Route);
    }

    internal static void Receive(Item vehicle, Character worker, byte seat, byte phase, float elapsed, uint incoming,
        Vector2 start, bool onDeck, float standingHeight, bool reverse = false, bool paused = false, VehicleDoorFrame? frame = null, Vector2 profile = default, float held = 0, float heading = 0, float tempo = 1, float sent = 0, bool rewind = false, uint route = 0)
    {
        if (phase == 3)
        {
#if CLIENT
            if (worker == Character.Controlled && start.X >= 0 && start.X <= (byte)VehicleAccessFailure.ClimbBlocked && start.X == MathF.Truncate(start.X))
            { feedback = (VehicleAccessFailure)(byte)start.X; feedbackUntil = Timing.TotalTime + 4; }
#endif
            return;
        }
        if (worker == null || vehicle == null || phase == 0 && !reverse && VostokVehicleRiderComponent.IsSeated(worker)) return;
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        if (seat >= geometry.SeatCount && seat != VehicleSeats.Deck || VehicleClimbPlan.Anchored(geometry, seat) != frame.HasValue) return;
        int index = Find(worker);
        bool known = index >= 0;
        ref Climb record = ref known ? ref Climbs.At(index) : ref Record(worker);
        if (known && !VehicleClimbFollower.IsNewer(incoming, record.Follower.Revision)) return;
        bool wasActive = record.Active;
        int identity = HashCode.Combine(VehicleClimbFollower.IdentityOf(vehicle.ID, seat, onDeck, reverse, start.X, start.Y), standingHeight,
            frame.GetValueOrDefault().Origin, frame.GetValueOrDefault().Rotation, frame.GetValueOrDefault().Direction, route);
        bool continuing = wasActive && record.Follower.Identity == identity && record.Plan.StandingHeight == standingHeight;
        VehicleClimbPlan plan = continuing ? record.Plan : new VehicleClimbPlan(vehicle, worker, start, seat, onDeck, standingHeight, frame, profile, heading);
        float duration = plan.Door ? plan.Duration(reverse && !rewind) : reverse ? EmergeDuration : seat == VehicleSeats.Deck ? DeckClimbDuration : Duration;
        if (!float.IsFinite(elapsed) || elapsed < 0 || elapsed > duration + .001f) return;
        bool turning = wasActive && rewind && !record.Reverse && record.Vehicle == vehicle && record.Seat == seat && record.Route == route;
        float turnTime = turning ? Math.Clamp(duration - record.Elapsed, 0, duration) : 0;
        VehicleClimbUpdate update = record.Follower.Receive(incoming, phase, elapsed, paused, identity, Timing.TotalTime, known, tempo, sent);
        if (turning)
        {
            record.Follower.Turn(turnTime);
            record.PreviousTime = turnTime;
            record.TurnAge = 0;
            record.Reverse = true;
        }
        record.Worker = worker;
        record.Revision = record.Follower.Revision;
        switch (update)
        {
            case VehicleClimbUpdate.Ignored:
                if (phase == 1 && seat == VehicleSeats.Deck && worker == Character.Controlled && worker.SelectedItem == vehicle) worker.SelectedItem = null;
                return;
            case VehicleClimbUpdate.Completed:
                if (seat == VehicleSeats.Deck && worker == Character.Controlled && worker.SelectedItem == vehicle) worker.SelectedItem = null;
                if (record.Follower.Identity != identity) record.Plan = plan;
                record.Reverse = reverse;
                record.Completing = true;
                return;
            case VehicleClimbUpdate.Cancelled:
                Release(ref record, true);
                return;
            case VehicleClimbUpdate.Continued:
                record.Held = held;
                return;
        }
        VehicleClimbFollower started = record.Follower;
        if (turning) return;
        if (wasActive) Release(ref record);
        record = new Climb { Vehicle = vehicle, Worker = worker, Seat = seat, Start = start, Follower = started, Following = true,
            Revision = started.Revision, Active = true, OnDeck = onDeck, Reverse = reverse,
            Route = route, Tempo = tempo, ReturningSeat = reverse && !rewind, PreviousTime = started.Elapsed,
            Recovery = VehicleAccessGeometry.World(vehicle, start), Held = held,
            Truck = C4310Passage.IsTruck(vehicle),
            Clearance = new VehicleWorldClearance(worker, vehicle, Skin),
            Traversal = vehicle.GetComponent<VostokVehicleComponent>()?.Interaction.AcquireTraversal(),
            Plan = plan };
        record.Decoupled = Decouple(worker, vehicle);
        HumanoidPoseDriver.Acquire(worker, PoseSource);
        if (reverse) VostokVehicleRiderComponent.DetachForTraversal(worker, vehicle);
    }
    internal static bool Progress(Character worker, out float progress, out byte seat)
    {
        int index = Find(worker);
        if (index < 0 || !Climbs.At(index).Active) { progress = 0; seat = 0; return false; }
        ref readonly Climb climb = ref Climbs.At(index);
        seat = climb.Seat;
        progress = Math.Clamp(climb.Elapsed / DurationOf(in climb), 0, 1);
        return true;
    }
    internal static bool Progress(Character worker, out float progress) => Progress(worker, out progress, out _);
}
