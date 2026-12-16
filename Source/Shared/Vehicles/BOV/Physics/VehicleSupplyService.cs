using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

using Vostok.Vehicles.Service;

namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleSupplyComponent : ItemComponent
{
    internal readonly VehicleSupplyKind Kind;
    internal readonly int Units;
    internal readonly float Duration;
    public VostokVehicleSupplyComponent(Item item, ContentXElement element) : base(item, element)
    {
        name = "VehicleSupplyComponent";
        Kind = VehicleSupplyRules.Parse(element.GetAttributeString("kind", null), element.GetAttributeBool("smoke", false));
        Units = Math.Clamp(element.GetAttributeInt("units", 1), 1, 1500);
        float duration = element.GetAttributeFloat("seconds", 12);
        Duration = float.IsFinite(duration) ? Math.Clamp(duration, 1, 60) : 12;
    }
}

internal enum VehicleSupplyStatus : byte { Working, Complete, Full, Moving, TooFar, Cancelled, Unavailable, Busy }
internal readonly struct VehicleSupplySnapshot
{
    internal readonly ushort Vehicle, Worker;
    internal readonly uint Sequence;
    internal readonly VehicleSupplyStatus Status;
    internal readonly float Progress;
    internal readonly VehicleSupplyKind Kind;
    internal VehicleSupplySnapshot(ushort vehicle, ushort worker, uint sequence, VehicleSupplyStatus status, float progress, VehicleSupplyKind kind)
    { Vehicle = vehicle; Worker = worker; Sequence = sequence; Status = status; Progress = progress; Kind = kind; }
}

internal static class VehicleSupplyService
{
    private struct Session
    {
        internal Item Vehicle, Supply;
        internal Character Worker;
        internal VehicleWorldClearance Clearance;
        internal uint Sequence;
        internal float Elapsed;
        internal double NextSend;
        internal VehicleSupplyStatus Status;
        internal VehicleSupplyKind Kind;
    }
    private static Session[] Sessions = new Session[32];
    internal static Item InHand(Character worker)
    {
        Item left = worker?.Inventory?.GetItemInLimbSlot(InvSlotType.LeftHand);
        if (left?.GetComponent<VostokVehicleSupplyComponent>() != null) return left;
        Item right = worker?.Inventory?.GetItemInLimbSlot(InvSlotType.RightHand);
        return right?.GetComponent<VostokVehicleSupplyComponent>() != null ? right : null;
    }
    internal static void Begin(Character worker, Item vehicle, Item supply, uint sequence)
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        if (worker == null || vehicle?.GetComponent<VostokVehicleComponent>() == null ||
            supply?.GetComponent<VostokVehicleSupplyComponent>() is not { } spec || InHand(worker) != supply)
        { VehicleServiceTrace.Denied(worker, "SUPPLY", "unavailable", null); return; }
        int slot = -1, empty = -1;
        for (int i = 0; i < Sessions.Length; i++)
        {
            if (Sessions[i].Worker == worker) { slot = i; break; }
            if (empty < 0 && (Sessions[i].Worker == null || Sessions[i].Worker.Removed || Sessions[i].Worker.IsDead)) empty = i;
        }
        if (slot < 0) slot = empty;
        if (slot < 0) { slot = Sessions.Length; VehicleStorage.Ensure(ref Sessions, slot + 1); }
        ref Session session = ref Sessions[slot];
        if (session.Worker == worker && unchecked((int)(sequence - session.Sequence)) <= 0) return;
        session = new Session { Worker = worker, Vehicle = vehicle, Supply = supply, Sequence = sequence,
            Clearance = new VehicleWorldClearance(worker, vehicle), Kind = spec.Kind, Status = VehicleSupplyStatus.Working, NextSend = Timing.TotalTime };
        Evaluate(ref session, 0); VehicleSupplyChannel.Publish(Snapshot(in session));
        if (session.Status != VehicleSupplyStatus.Working) VehicleServiceTrace.Denied(worker, "SUPPLY", session.Status.ToString(), null);
        if (session.Status == VehicleSupplyStatus.Working) worker.SelectedItem = vehicle;
    }
    internal static void Step(float dt)
    {
        if (GameMain.NetworkMember?.IsClient == true || !float.IsFinite(dt) || dt <= 0) return;
        for (int i = 0; i < Sessions.Length; i++)
        {
            ref Session session = ref Sessions[i];
            if (session.Worker == null) continue;
            if (session.Worker.Removed || session.Worker.IsDead || session.Vehicle is not { Removed: false })
            { session = default; continue; }
            if (session.Status != VehicleSupplyStatus.Working) continue;
            VehicleSupplyStatus previous = session.Status;
            Evaluate(ref session, MathF.Min(dt, .1f));
            if (previous != session.Status && session.Status != VehicleSupplyStatus.Complete) VehicleServiceTrace.Denied(session.Worker, "SUPPLY", session.Status.ToString(), null);
            if (previous != session.Status || Timing.TotalTime >= session.NextSend)
            { session.NextSend = Timing.TotalTime + .25; VehicleSupplyChannel.Publish(Snapshot(in session)); }
        }
    }
    private static void Evaluate(ref Session session, float dt)
    {
        Character worker = session.Worker; Item vehicle = session.Vehicle, supply = session.Supply;
        if (worker is not { Removed: false, IsDead: false, IsIncapacitated: false, CanInteract: true, AllowInput: true } ||
            VostokVehicleRiderComponent.IsSeated(worker) || VehicleBoardingService.IsBoarding(worker) || InHand(worker) != supply ||
            supply is not { Removed: false, Condition: > 0 } || vehicle is not { Removed: false, Condition: > 0, body: { Enabled: true } } ||
            vehicle.GetComponent<VostokVehicleComponent>() is not { } tracked ||
            tracked.Burning && !VehicleSupplyRules.AllowedWhileBurning(session.Kind))
        { session.Status = VehicleSupplyStatus.Unavailable; return; }
        if (dt > 0 && worker.SelectedItem != vehicle) { session.Status = VehicleSupplyStatus.Cancelled; return; }
#if SERVER
        if (VehicleCharacterOwnership.OwnerFor(worker) is not { } owner || !VehicleCharacterOwnership.StillControls(owner, worker))
        { session.Status = VehicleSupplyStatus.Cancelled; return; }
#endif
        if (vehicle.body.LinearVelocity.LengthSquared() > .09f || MathF.Abs(vehicle.body.AngularVelocity) > .1f)
        { session.Status = VehicleSupplyStatus.Moving; return; }
        Vector2 servicePoint = VehicleSupplyRules.ServicePoint(session.Kind, vehicle, worker.WorldPosition);
        if (!worker.CanInteractWith(vehicle) || !VehicleSupplyRules.InRange(session.Kind, vehicle, worker.WorldPosition) ||
            !session.Clearance.HasLineOfSight(worker.WorldPosition, servicePoint))
        { session.Status = VehicleSupplyStatus.TooFar; return; }
        int missing = VehicleSupplyRules.Missing(session.Kind, vehicle, tracked);
        if (missing <= 0) { session.Status = VehicleSupplyStatus.Full; return; }
        if (VehicleSupplyRules.Busy(session.Kind, tracked)) { session.Status = VehicleSupplyStatus.Busy; return; }
        for (int i = 0; i < Sessions.Length; i++)
            if (Sessions[i].Worker != worker && Sessions[i].Vehicle == vehicle && Sessions[i].Kind == session.Kind && Sessions[i].Status == VehicleSupplyStatus.Working)
            { session.Status = VehicleSupplyStatus.Busy; return; }
        VostokVehicleSupplyComponent spec = supply.GetComponent<VostokVehicleSupplyComponent>();
        int available = (int)MathF.Floor(spec.Units * supply.Condition / MathF.Max(supply.MaxCondition, 1) + .001f);
        if (available <= 0) { session.Status = VehicleSupplyStatus.Unavailable; return; }
        worker.AnimController.UpdateUseItem(false, servicePoint, Vector2.Zero);
        session.Elapsed += dt;
        if (session.Elapsed < spec.Duration) return;
        int transfer = Math.Min(missing, available);
        VehicleSupplyRules.Apply(session.Kind, vehicle, tracked, transfer);
        supply.Condition = MathF.Max(0, supply.Condition - transfer * supply.MaxCondition / spec.Units);
        session.Status = VehicleSupplyStatus.Complete;
    }
    private static VehicleSupplySnapshot Snapshot(in Session session) => new(session.Vehicle?.ID ?? 0, session.Worker?.ID ?? 0, session.Sequence,
        session.Status, Math.Clamp(session.Elapsed / (session.Supply?.GetComponent<VostokVehicleSupplyComponent>()?.Duration ?? 12), 0, 1), session.Kind);
    internal static bool TryRead(Character worker, out VehicleSupplySnapshot snapshot)
    {
        foreach (Session session in Sessions) if (session.Worker == worker &&
            (session.Status == VehicleSupplyStatus.Working || Timing.TotalTime - session.NextSend < 4))
        { snapshot = Snapshot(in session); return true; }
        snapshot = default; return false;
    }
    internal static void Reset() => Array.Clear(Sessions);
    internal static void RemoveItem(ushort id)
    { for (int i = 0; i < Sessions.Length; i++) if (Sessions[i].Vehicle?.ID == id || Sessions[i].Supply?.ID == id) Sessions[i] = default; }
}
