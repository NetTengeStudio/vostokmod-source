using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;

namespace Vostok.Vehicles.Physics;

internal sealed class C4310Hatches
{
    private struct Leaf
    {
        internal C4310Latch State;
        internal Character Worker;
        internal bool Inside;
        internal float StartedAt;
#if SERVER
        internal Barotrauma.Networking.Client Owner;
#else
        internal C4310Latch Display;
        internal ushort Pending;
        internal double Deadline;
#endif
    }

    private readonly Leaf[] leaves = new Leaf[C4310Leaf.Count];
    private readonly VehicleWorldClearance front, rear;
    private readonly VostokVehicleComponent component;
    internal readonly Item Vehicle;
    private readonly float units;
#if SERVER
    private double refreshAt;
    private byte lastFlags;
#else
    private uint revision;
#endif

    internal C4310Hatches(Item vehicle, VostokVehicleComponent tracked)
    {
        Vehicle = vehicle;
        component = tracked;
        for (int i = 0; i < leaves.Length; i++)
            if ((Cabin.SavedDoors & 1 << i) != 0) leaves[i].State.Stop(1);
        units = 100f / tracked.Spec.Geometry.NominalScale;
        front = new(null, vehicle);
        rear = new(null, vehicle);
    }

    internal static C4310Hatches For(Item vehicle) => vehicle is { Removed: false, body: not null }
        ? vehicle.GetComponent<VostokVehicleComponent>()?.Interaction?.Hatches : null;

    internal C4310Cabin Cabin => component.Interaction.Cabin;
    internal VehicleWorldClearance Sight => front;
    internal int OpenMask
    {
        get
        {
            int mask = 0;
            for (int i = 0; i < leaves.Length; i++)
                if (leaves[i].State.Fraction >= .5f) mask |= 1 << i;
            return mask;
        }
    }
    internal bool Switch(Character worker, C4310Switch control, bool enabled) => Cabin.Command(component, worker, control, enabled);
    private int Near(int seat) => C4310Leaf.Side(seat, Vehicle.body.Dir < 0);
    internal int InsideLeaf(int seat) => C4310Leaf.Side(seat, component.Spec.Geometry.Seats[seat].Hatch.Z < 0);
    private ulong Traversals(int leaf) => leaf == Near(leaf) && component.Interaction.HasTraversal
        ? VehicleBoardingService.ActiveSeatMask(Vehicle) & C4310Leaf.Seats(leaf) : 0;

    internal static bool CanTraverse(Item vehicle, int seat)
    {
        if ((uint)seat >= 10 || For(vehicle) is not { } doors) return true;
        int leaf = doors.Near(seat);
        return doors.leaves[leaf].State.Settled && doors.Traversals(leaf) == 0;
    }

    internal static float Held(Item vehicle, int seat) =>
        (uint)seat < 10 && For(vehicle) is { } doors ? doors.leaves[doors.Near(seat)].State.Fraction : 0;

    internal static void Interrupted(Item vehicle, int seat, float opening)
    {
        if ((uint)seat >= 10 || !float.IsFinite(opening) || opening <= 0 || vehicle?.body == null ||
            For(vehicle) is not { } doors || !VehicleFleetStore.IsAuthoritative) return;
        ref Leaf leaf = ref doors.leaves[doors.Near(seat)];
        if (leaf.State.Moving || leaf.State.Fraction >= opening) return;
        leaf.State.Stop(opening);
        leaf.State.Start(false);
        leaf.Worker = null;
#if SERVER
        doors.refreshAt = 0;
#endif
    }

    internal float Opening(int leaf)
    {
        ulong mask = Traversals(leaf);
        ref Leaf data = ref leaves[leaf];
        if (mask != 0)
            return MathF.Max(data.State.Fraction, VehicleBoardingService.HatchOpening(Vehicle, System.Numerics.BitOperations.TrailingZeroCount(mask)));
#if CLIENT
        if (!VehicleFleetStore.IsAuthoritative) return data.Display.Fraction;
#endif
        return data.State.Fraction;
    }

    internal Vector2 Contact(int leaf, float opening)
    {
        Vector3 point = C4310Leaf.At(leaf).Position(opening) * units;
        return VehiclePoseSockets.World(Vehicle, Vector3.Transform(point, Matrix.CreateRotationY(component.Steering.Heading)));
    }

    private bool Pointed(int leaf, Vector2 cursor) =>
        leaf == Near(leaf) && Vector2.DistanceSquared(Contact(leaf, Opening(leaf)), cursor) <= 18f * 18f;

    internal bool Pick(Vector2 cursor, out int leaf)
    {
        leaf = Near(0);
        if (Pointed(leaf, cursor)) return true;
        leaf = Near(2);
        return Pointed(leaf, cursor);
    }

    private bool Available(Character worker, int leaf, bool inside, float startedAt)
    {
        if (worker is not { Removed: false, IsDead: false, IsIncapacitated: false, AnimController: HumanoidAnimController { Collider: not null } anim, Stun: <= 0, CanInteract: true } ||
            Vehicle is not { Removed: false, IsHidden: false, ParentInventory: null, Condition: > 0, body: { Enabled: true } body } ||
            !C4310Passage.Stationary(Vehicle) ||
            component.Modules.Health(VehicleModuleId.Hatch) <= .1f || Traversals(leaf) != 0 ||
            VehicleBoardingService.IsBoarding(worker) || VehicleApproachService.IsApproaching(worker) ||
            anim.GetLimb(LimbType.LeftHand) is not { Removed: false, IsSevered: false } &&
            anim.GetLimb(LimbType.RightHand) is not { Removed: false, IsSevered: false }) return false;
        bool seated = VostokVehicleRiderComponent.TryGetSeat(worker, out Item ride, out int seat);
        if (inside) return seated && ride == Vehicle && (uint)seat < 10 && InsideLeaf(seat) == leaf;
        if (seated || worker.SelectedItem != null || leaf != Near(leaf) || worker.Inventory?.GetItemInLimbSlot(InvSlotType.LeftHand) != null ||
            worker.Inventory?.GetItemInLimbSlot(InvSlotType.RightHand) != null) return false;
        Vector2 contact = Contact(leaf, startedAt);
        return Vector2.DistanceSquared(worker.WorldPosition, contact) <= VehicleEntryReach.DoorReach * VehicleEntryReach.DoorReach &&
            (leaf < 2 ? front : rear).HasLineOfSight(worker.WorldPosition, contact);
    }

    private bool Clear(int index)
    {
        C4310Leaf leaf = C4310Leaf.At(index);
        Vector2 local = leaf.Centre * units;
        float heading = component.Steering.Heading;
        local.X = local.X * MathF.Abs(MathF.Cos(heading)) + units * MathF.Sin(heading) * leaf.Shape.Pivot.Z * Vehicle.body.Dir;
        Vector2 centre = VehicleAccessGeometry.World(Vehicle, local);
        return (index < 2 ? front : rear).FitsPanel(centre, Vehicle.body.Rotation, leaf.HalfSweep * (units * .01f * Vehicle.Scale));
    }

    internal bool NextOpen(int leaf)
    {
#if CLIENT
        if (!VehicleFleetStore.IsAuthoritative) return leaves[leaf].Display.NextOpen;
#endif
        return leaves[leaf].State.NextOpen;
    }

    internal bool Command(Character worker, int index, bool inside, bool open, Vector2 cursor)
    {
        if (!VehicleFleetStore.IsAuthoritative || (uint)index >= C4310Leaf.Count || Vehicle.body == null) return false;
        ref Leaf leaf = ref leaves[index];
        if (leaf.State.NextOpen != open || leaf.Worker != null && leaf.Worker != worker ||
            !inside && !Pointed(index, cursor) || !Available(worker, index, inside, leaf.State.Fraction) || !Clear(index)) return false;
        leaf.Inside = inside;
        leaf.StartedAt = leaf.State.Fraction;
        leaf.State.Start(open);
        leaf.Worker = leaf.State.Moving ? worker : null;
#if SERVER
        leaf.Owner = leaf.State.Moving ? VehicleCharacterOwnership.OwnerFor(worker) : null;
        refreshAt = 0;
#endif
        return true;
    }

    internal void Step(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0) return;
#if SERVER
        bool moving = false;
#else
        if (!VehicleFleetStore.IsAuthoritative) Cabin.Follow(dt);
#endif
        for (int i = 0; i < leaves.Length; i++)
        {
            ref Leaf leaf = ref leaves[i];
#if CLIENT
            if (!VehicleFleetStore.IsAuthoritative)
            {
                Follow(ref leaf, dt, i >= 2);
                continue;
            }
#endif
            if (!leaf.State.Moving)
            {
                if (leaf.State.Settled || Traversals(i) != 0 || !C4310Passage.Stationary(Vehicle) || !Clear(i)) continue;
                leaf.State.Start(false);
            }
            bool allowed = (leaf.Worker == null ? C4310Passage.Stationary(Vehicle)
                : Available(leaf.Worker, i, leaf.Inside, leaf.StartedAt)) && Clear(i);
#if SERVER
            allowed &= leaf.Owner == null || VehicleCharacterOwnership.StillControls(leaf.Owner, leaf.Worker);
#endif
            if (allowed) leaf.State.Advance(dt, i >= 2);
            else leaf.State.Stop(leaf.State.Fraction);
            if (!leaf.State.Moving)
            {
                leaf.Worker = null;
#if SERVER
                leaf.Owner = null;
                refreshAt = 0;
#endif
            }
#if SERVER
            moving |= leaf.State.Moving;
#endif
        }
#if SERVER
        if (lastFlags != Cabin.Flags) { lastFlags = Cabin.Flags; refreshAt = 0; }
        if (Cabin.Ready && Timing.TotalTime >= refreshAt)
        {
            C4310HatchChannel.Publish(this, reliable: refreshAt == 0);
            refreshAt = Timing.TotalTime + (moving ? .1 : .5);
        }
#endif
    }

#if SERVER
    internal ushort Packed(int index) => leaves[index].State.Pack();
#else
    internal void ResetReplica()
    {
        revision = 0;
        Array.Clear(leaves);
    }

    internal bool Predict(Character worker, int index, bool inside, bool open, Vector2 cursor, ushort sequence)
    {
        if ((uint)index >= leaves.Length || sequence == 0 || Vehicle.body == null || !inside && !Pointed(index, cursor)) return false;
        ref Leaf leaf = ref leaves[index];
        if (leaf.Pending != 0 || !Available(worker, index, inside, leaf.Display.Fraction) || !Clear(index)) return false;
        leaf.Pending = sequence;
        leaf.Deadline = Timing.TotalTime + .8;
        leaf.Display.Start(open);
        return true;
    }

    internal void Receive(uint incoming, ReadOnlySpan<ushort> states, ushort acknowledgement, float age, byte flags, float temperature)
    {
        if (states.Length != leaves.Length || incoming == 0) return;
        bool newer = revision == 0 || unchecked((int)(incoming - revision)) > 0;
        for (int i = 0; i < leaves.Length; i++)
        {
            ref Leaf leaf = ref leaves[i];
            if (acknowledgement == leaf.Pending) leaf.Pending = 0;
            if (!newer) continue;
            leaf.State = C4310Latch.Unpack(states[i]);
            leaf.State.Advance(age, i >= 2);
            if (revision == 0 && leaf.Pending == 0 && acknowledgement == 0) leaf.Display = leaf.State;
        }
        if (newer) { revision = incoming; Cabin.Receive(flags, temperature); }
    }

    private static void Follow(ref Leaf leaf, float dt, bool rear)
    {
        leaf.State.Advance(dt, rear);
        leaf.Display.Advance(dt, rear);
        if (leaf.Pending != 0 && Timing.TotalTime < leaf.Deadline) return;
        leaf.Pending = 0;
        float error = leaf.State.Fraction - leaf.Display.Fraction;
        float limit = MathF.Min(dt, .1f) * 2;
        if (MathF.Abs(error) <= limit) leaf.Display = leaf.State;
        else
        {
            leaf.Display.Stop(leaf.Display.Fraction + MathF.CopySign(limit, error));
            if (leaf.State.Moving) leaf.Display.Start(leaf.State.Opening);
        }
    }
#endif
}
