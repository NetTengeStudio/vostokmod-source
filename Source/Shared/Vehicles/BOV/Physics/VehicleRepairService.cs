using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal enum VehicleRepairStatus : byte
{
    Inspecting, Working, Complete, WrongTool, MissingParts, Moving, Seated,
    TooFar, Incapacitated, Busy, NotRepairable, Burning, EngineRunning
}

internal readonly struct VehicleRepairSnapshot
{
    internal readonly ushort Vehicle, Worker, RequestSequence;
    internal readonly byte Module;
    internal readonly VehicleRepairStatus Status;
    internal readonly float Health;
    internal VehicleRepairSnapshot(ushort vehicle, ushort worker, byte module, VehicleRepairStatus status, float health, ushort requestSequence = 0)
    { Vehicle = vehicle; Worker = worker; Module = module; Status = status; Health = health; RequestSequence = requestSequence; }
}

internal static class VehicleRepairService
{
    private struct Session
    {
        internal Item Vehicle;
        internal Character Worker;
        internal byte Module;
        internal bool Work;
        internal double PublishAt;
        internal VehicleRepairStatus Status;
        internal VehicleWorldClearance Clearance;
        internal float FractionalWork, EffectClock;
        internal ushort RequestSequence;
#if SERVER
        internal Barotrauma.Networking.Client Owner;
#endif
    }
    private const int MaximumHelpers = 2;
    private static readonly Identifier WrenchId = "wrench".ToIdentifier();
    private static readonly Identifier WrenchTag = "wrenchitem".ToIdentifier();
    private static readonly Identifier MechanicalSkillId = "mechanical".ToIdentifier();
    private static readonly Identifier RepairPartsTag = "bovrepairparts".ToIdentifier();
    private static Session[] Sessions = new Session[64];
    private static Inventory[] InventoryQueue = new Inventory[64];
    private static bool Wrench(Item tool) => tool is { Removed: false, Condition: > 0 } &&
        (tool.Prefab.Identifier == WrenchId || tool.HasTag(WrenchTag));
    internal static bool HasWrench(Character character) =>
        Wrench(character?.Inventory?.GetItemInLimbSlot(InvSlotType.LeftHand)) ||
        Wrench(character?.Inventory?.GetItemInLimbSlot(InvSlotType.RightHand));

    internal static void Request(Character worker, Item vehicle, byte module, byte action, ushort? requestSequence = null)
    {
        if (GameMain.NetworkMember?.IsClient == true || worker == null || vehicle is not { Removed: false } ||
            !vehicle.HasTag(Plugin.VehicleTagId) || action > 2 || module > (byte)VehicleModuleId.Count && module != 255) return;
        int slot = -1, empty = -1;
        for (int i = 0; i < Sessions.Length; i++)
        {
            if (Sessions[i].Worker == worker) { slot = i; break; }
            if (empty < 0 && (Sessions[i].Worker == null || Sessions[i].Worker.Removed || Sessions[i].Worker.IsDead)) empty = i;
        }
        if (slot < 0) slot = empty;
        if (slot < 0) { slot = Sessions.Length; VehicleStorage.Ensure(ref Sessions, slot + 1); }
        ref Session session = ref Sessions[slot];
        VehicleWorldClearance clearance = session.Worker == worker && session.Vehicle == vehicle ? session.Clearance : new VehicleWorldClearance(worker, vehicle);
        session = new Session { Worker = worker, Vehicle = vehicle, Module = module, Work = action == 1, Clearance = clearance,
            RequestSequence = requestSequence ?? (session.Worker == worker ? session.RequestSequence : (ushort)0)
#if SERVER
            , Owner = VehicleCharacterOwnership.OwnerFor(worker)
#endif
        };
        Evaluate(ref session, 0);
        if (session.Status is not (VehicleRepairStatus.Seated or VehicleRepairStatus.TooFar or VehicleRepairStatus.Incapacitated))
            worker.SelectedItem = vehicle;
        VehicleMaintenanceChannel.Publish(Snapshot(in session));
    }

    internal static bool TryRead(Character worker, out VehicleRepairSnapshot snapshot)
    {
        for (int i = 0; i < Sessions.Length; i++)
            if (Sessions[i].Worker == worker) { snapshot = Snapshot(in Sessions[i]); return true; }
        snapshot = default; return false;
    }
    private static float Health(in Session session)
    {
        Item vehicle = session.Vehicle;
        if (vehicle is not { Removed: false }) return 0;
        if (session.Module == (byte)VehicleModuleId.Count)
            return vehicle.MaxCondition > 0 ? Math.Clamp(vehicle.Condition / vehicle.MaxCondition, 0, 1) : 0;
        return session.Module < (byte)VehicleModuleId.Count && Plugin.TryGetVehicleModules(vehicle.ID, out VehicleModuleState modules)
            ? modules.Health((VehicleModuleId)session.Module) : 1;
    }
    private static VehicleRepairSnapshot Snapshot(in Session session) => new(session.Vehicle?.ID ?? 0,
        session.Worker?.ID ?? 0, session.Module, session.Status, Health(in session), session.RequestSequence);

    internal static void Step(float dt)
    {
        if (GameMain.NetworkMember?.IsClient == true || !float.IsFinite(dt) || dt <= 0) return;
        for (int i = 0; i < Sessions.Length; i++)
        {
            ref Session session = ref Sessions[i];
            if (session.Worker == null) continue;
#if SERVER
            if (session.Owner != null && !VehicleCharacterOwnership.StillControls(session.Owner, session.Worker))
            { Sessions[i] = default; continue; }
#endif
            if (session.Worker.Removed || session.Worker.IsDead || session.Vehicle is not { Removed: false } ||
                session.Worker.SelectedItem != session.Vehicle)
            { Sessions[i] = default; continue; }
            VehicleRepairStatus previous = session.Status;
            Evaluate(ref session, MathF.Min(dt, .1f));
            if (session.Status != previous || Timing.TotalTime >= session.PublishAt)
            { session.PublishAt = Timing.TotalTime + .25; VehicleMaintenanceChannel.Publish(Snapshot(in session)); }
        }
    }

    private static void Evaluate(ref Session session, float dt)
    {
        Character worker = session.Worker; Item vehicle = session.Vehicle;
        if (worker is not { Removed: false, IsDead: false, IsIncapacitated: false, CanInteract: true })
        { session.Status = VehicleRepairStatus.Incapacitated; session.Work = false; return; }
        if (VostokVehicleRiderComponent.IsSeated(worker) || VehicleBoardingService.IsBoarding(worker))
        { session.Status = VehicleRepairStatus.Seated; session.Work = false; return; }
        if (!HasWrench(worker)) { session.Status = VehicleRepairStatus.WrongTool; session.Work = false; return; }
        if (!VehicleAccessGeometry.CanReach(worker, vehicle, out _, session.Clearance))
        { session.Status = VehicleRepairStatus.TooFar; session.Work = false; return; }
        if (!Plugin.TryGetVehicleModules(vehicle.ID, out VehicleModuleState modules))
        { session.Status = VehicleRepairStatus.NotRepairable; return; }
        VostokVehicleComponent tracked = vehicle.GetComponent<VostokVehicleComponent>();
        if (session.Module == 255)
        {
            if (!vehicle.IsFullCondition && FindParts(worker, VehicleModuleId.Count) != null) session.Module = (byte)VehicleModuleId.Count;
            else if (SelectAvailable(worker, modules, tracked?.TurretDetached == true, out VehicleModuleId available)) session.Module = (byte)available;
            else if (!vehicle.IsFullCondition) session.Module = (byte)VehicleModuleId.Count;
            else if (modules.TryGetWorstPhysical(out VehicleModuleId damaged, out _)) session.Module = (byte)damaged;
            else { session.Status = VehicleRepairStatus.Complete; session.Work = false; return; }
        }
        VehicleModuleId module = (VehicleModuleId)session.Module;
        if (VehicleCrewModules.IsCrew(module))
        { session.Status = VehicleRepairStatus.NotRepairable; session.Work = false; return; }
        if (Health(in session) >= .99999f) { session.Status = VehicleRepairStatus.Complete; session.Work = false; return; }
        if (!session.Work) { session.Status = VehicleRepairStatus.Inspecting; return; }
        if (vehicle.body.LinearVelocity.LengthSquared() > .09f || MathF.Abs(vehicle.body.AngularVelocity) > .1f)
        { session.Status = VehicleRepairStatus.Moving; return; }
        if (tracked?.TurretDetached == true && VehicleZoneMap.TurretMounted(module))
        { session.Status = VehicleRepairStatus.NotRepairable; session.Work = false; return; }
        if (tracked?.Burning == true) { session.Status = VehicleRepairStatus.Burning; return; }
        if (module is VehicleModuleId.Engine or VehicleModuleId.Transmission or VehicleModuleId.FuelTank &&
            (tracked?.IgnitionOn == true || Plugin.TryGetVehicleTelemetry(vehicle.ID, out VehicleTelemetry telemetry) && telemetry.EngineRpm > 50))
        { session.Status = VehicleRepairStatus.EngineRunning; return; }
        int helpers = 0;
        for (int i = 0; i < Sessions.Length; i++)
            if (Sessions[i].Worker != worker && Sessions[i].Vehicle == vehicle && Sessions[i].Module == session.Module &&
                Sessions[i].Work && Sessions[i].Status == VehicleRepairStatus.Working) helpers++;
        if (helpers >= MaximumHelpers) { session.Status = VehicleRepairStatus.Busy; return; }
        Item parts = FindParts(worker, module);
        if (parts == null) { session.Status = VehicleRepairStatus.MissingParts; return; }
        session.Status = VehicleRepairStatus.Working;
        Vector2 point = module == VehicleModuleId.Count ? vehicle.WorldPosition : tracked.ModuleWorldCenter(module, Vector2.Zero);
        worker.AnimController.UpdateUseItem(false, point, Vector2.Zero);
        if (dt <= 0) return;
        VostokVehicleRepairPartsComponent config = parts.GetComponent<VostokVehicleRepairPartsComponent>();
        float cost = config?.PartsPerFullRepair ?? 25;
        float skill = Math.Clamp(worker.GetSkillLevel(MechanicalSkillId), 0, 100);
        float duration = module is VehicleModuleId.Engine or VehicleModuleId.Transmission or VehicleModuleId.Turret ? 90 :
            module is VehicleModuleId.LeftTrack or VehicleModuleId.RightTrack ? 75 : 55;
        float bonus = MathF.Max(-.8f, worker.GetStatValue(StatTypes.RepairSpeed) + worker.GetStatValue(StatTypes.MechanicalRepairSpeed));
        float rate = (config?.RateMultiplier ?? 1) * (1 + bonus) * MathHelper.Lerp(.5f, 1.5f, skill / 100) / duration;
        if (tracked?.EngineTemperatureC > 120 && module is VehicleModuleId.Engine or VehicleModuleId.Transmission) rate *= .35f;
        rate *= 1f / (1f + .35f * helpers);
        float work = MathF.Min(MathF.Min(dt * rate, parts.Condition / cost), 1 - Health(in session));
        if (!float.IsFinite(work) || work <= 0) return;
        float actual;
        if (module == VehicleModuleId.Count)
        { float before = vehicle.Condition; vehicle.Condition += work * vehicle.MaxCondition; actual = (vehicle.Condition - before) / vehicle.MaxCondition; }
        else
        {
            float desired = dt * rate + session.FractionalWork;
            int budget = (int)MathF.Floor(parts.Condition / cost * ushort.MaxValue + .001f);
            int units = Math.Min(modules.MissingHealthUnits(module), Math.Min(budget, (int)MathF.Floor(desired * ushort.MaxValue)));
            actual = modules.RepairUnits(module, units);
            session.FractionalWork = Math.Clamp(desired - actual, 0, 1f / ushort.MaxValue);
        }
        session.EffectClock += dt;
        if (session.EffectClock >= .5f)
        {
            session.EffectClock = 0;
            VehicleImpactChannel.Emit(vehicle.ID, point, VehicleCosmeticEventKind.Repair, 0, (byte)module);
        }
        parts.Condition = MathF.Max(0, parts.Condition - actual * cost);
        if (tracked != null) { if (module == VehicleModuleId.Count) tracked.ArmorWear.RestoreAll(actual * .5f); else tracked.ArmorWear.Restore(module, actual); }
        if (Health(in session) >= .99999f)
        {
            session.Status = VehicleRepairStatus.Complete; session.Work = false;
            worker.Info?.ApplySkillGain(MechanicalSkillId, SkillSettings.Current.SkillIncreasePerRepair);
        }
    }

    private static void Enqueue(Inventory inventory, ref int count)
    {
        if (inventory == null) return;
        for (int i = 0; i < count; i++) if (ReferenceEquals(InventoryQueue[i], inventory)) return;
        VehicleStorage.Ensure(ref InventoryQueue, count + 1);
        InventoryQueue[count++] = inventory;
    }
    private static Item FindParts(Character worker, VehicleModuleId module)
    {
        int count = 0;
        Enqueue(worker.Inventory, ref count);
        try
        {
            for (int at = 0; at < count; at++)
            {
                Inventory inventory = InventoryQueue[at];
                for (int i = 0; i < inventory.Capacity; i++)
                {
                    Item parts = inventory.GetItemAt(i);
                    if (parts is not { Removed: false }) continue;
                    Enqueue(parts.OwnInventory, ref count);
                    if (!parts.HasTag(RepairPartsTag) || parts.Condition <
                        (parts.GetComponent<VostokVehicleRepairPartsComponent>()?.PartsPerFullRepair ?? 25) / ushort.MaxValue) continue;
                    if (module == VehicleModuleId.Count ? VehicleRepairPolicy.RepairsHull(parts) :
                        (VehicleRepairPolicy.ModulesFor(parts) & (1u << (int)module)) != 0) return parts;
                }
            }
            return null;
        }
        finally { Array.Clear(InventoryQueue, 0, count); }
    }
    private static bool SelectAvailable(Character worker, VehicleModuleState modules, bool turretDetached, out VehicleModuleId selected)
    {
        selected = VehicleModuleId.Count;
        uint mask = 0;
        int count = 0;
        Enqueue(worker.Inventory, ref count);
        try
        {
            for (int at = 0; at < count; at++)
            {
                Inventory inventory = InventoryQueue[at];
                for (int i = 0; i < inventory.Capacity; i++)
                {
                    Item parts = inventory.GetItemAt(i);
                    if (parts is not { Removed: false }) continue;
                    Enqueue(parts.OwnInventory, ref count);
                    if (!parts.HasTag(RepairPartsTag) || parts.Condition <
                        (parts.GetComponent<VostokVehicleRepairPartsComponent>()?.PartsPerFullRepair ?? 25) / ushort.MaxValue) continue;
                    mask |= VehicleRepairPolicy.ModulesFor(parts);
                    int preferred = parts.GetComponent<VostokVehicleRepairPartsComponent>()?.PreferredModule ?? -1;
                    if (preferred >= 0 && preferred < (int)VehicleModuleId.Count &&
                        (!turretDetached || !VehicleZoneMap.TurretMounted((VehicleModuleId)preferred)) && modules.Health((VehicleModuleId)preferred) < 1)
                    { selected = (VehicleModuleId)preferred; return true; }
                }
            }
            if (turretDetached)
                for (int i = 0; i < VehicleModuleState.ModuleCount; i++)
                    if (VehicleZoneMap.TurretMounted((VehicleModuleId)i)) mask &= ~(1u << i);
            return modules.TryGetWorstPhysical(mask, out selected, out _);
        }
        finally { Array.Clear(InventoryQueue, 0, count); }
    }
    internal static void Reset() => Array.Clear(Sessions);
    internal static void RemoveItem(ushort id)
    { for (int i = 0; i < Sessions.Length; i++) if (Sessions[i].Vehicle?.ID == id) Sessions[i] = default; }
}
