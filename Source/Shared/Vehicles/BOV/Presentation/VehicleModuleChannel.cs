using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Input;

namespace Vostok.Vehicles;

internal static class VehicleModuleChannel
{
    private const string NetworkId = "vostok.vehicles.modules.v5";
    private static bool active;
#if SERVER
    private static uint[] LastSentRevision = new uint[VehicleStore.InitialCapacity];
    private static ushort[] LastSentItem = new ushort[VehicleStore.InitialCapacity];
    private static readonly Client[] BaselineClients = new Client[64];
    private static double nextFullResync;
#else
    private static ushort[] ItemIds = new ushort[VehicleStore.InitialCapacity];
    private static VehicleModuleState[] States = new VehicleModuleState[VehicleStore.InitialCapacity];
    private static uint[] Revisions = new uint[VehicleStore.InitialCapacity];
    private static uint[] Generations = new uint[VehicleStore.InitialCapacity];
    private static bool[] HasRevision = new bool[VehicleStore.InitialCapacity];
    private static Item[] SeenItems = new Item[VehicleStore.InitialCapacity];
    private static double[] PendingUntil = new double[VehicleStore.InitialCapacity];
#endif

    private static void Ensure(int count)
    {
#if SERVER
        VehicleStorage.Ensure(ref LastSentRevision, count); VehicleStorage.Ensure(ref LastSentItem, count);
#else
        VehicleStorage.Ensure(ref ItemIds, count); VehicleStorage.Ensure(ref States, count);
        VehicleStorage.Ensure(ref Revisions, count); VehicleStorage.Ensure(ref HasRevision, count);
        VehicleStorage.Ensure(ref Generations, count);
        VehicleStorage.Ensure(ref SeenItems, count); VehicleStorage.Ensure(ref PendingUntil, count);
#endif
    }

    internal static void Initialize()
    {
        active = true;
        ResetRound();
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, ReceiveDummy);
#else
        VostokNet.ReceiveFrame(NetworkId, Receive);
#endif
    }

    internal static void ResetRound()
    {
#if SERVER
        Array.Clear(LastSentRevision, 0, LastSentRevision.Length);
        Array.Clear(LastSentItem, 0, LastSentItem.Length);
        Array.Clear(BaselineClients, 0, BaselineClients.Length);
        nextFullResync = 0;
#else
        Array.Clear(ItemIds, 0, ItemIds.Length);
        Array.Clear(States, 0, States.Length);
        Array.Clear(Revisions, 0, Revisions.Length);
        Array.Clear(Generations, 0, Generations.Length);
        Array.Clear(HasRevision, 0, HasRevision.Length);
        Array.Clear(SeenItems, 0, SeenItems.Length);
        Array.Clear(PendingUntil, 0, PendingUntil.Length);
#endif
    }

    internal static void Dispose()
    {
        active = false;
        ResetRound();
    }

    internal static void RemoveItem(ushort itemId)
    {
        if (itemId == 0) return;
#if SERVER
        for (int i = 0; i < LastSentItem.Length; i++)
        {
            if (LastSentItem[i] != itemId) continue;
            LastSentItem[i] = 0;
            LastSentRevision[i] = 0;
        }
#else
        for (int i = 0; i < ItemIds.Length; i++)
        {
            if (ItemIds[i] != itemId) continue;
            ItemIds[i] = 0;
            States[i] = null;
            Revisions[i] = 0;
            Generations[i] = 0;
            HasRevision[i] = false;
            SeenItems[i] = null;
            PendingUntil[i] = 0;
        }
#endif
    }

#if SERVER
    private static void ReceiveDummy(IReadMessage message, Client client) { }

    internal static void SendFleet(VehicleFleet fleet, bool forceFull)
    {
        if (!active || GameMain.Server == null || fleet == null) { return; }

        Ensure(fleet.SlotCount);
        Span<byte> payload = stackalloc byte[ModuleSnapshotWire.Bytes];
        bool periodicFull = Timing.TotalTime >= nextFullResync;
        if (periodicFull) nextFullResync = Timing.TotalTime + 5;
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < BaselineClients.Length; i++)
        {
            if (BaselineClients[i] == null) continue;
            bool connected = false;
            for (int c = 0; c < clients.Count; c++)
                if (ReferenceEquals(BaselineClients[i], clients[c])) { connected = true; break; }
            if (!connected) BaselineClients[i] = null;
        }
        for (int clientIndex = 0; clientIndex < clients.Count; clientIndex++)
        {
            Client client = clients[clientIndex];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client)) { continue; }
            bool hasBaseline = false;
            int empty = -1;
            for (int i = 0; i < BaselineClients.Length; i++)
            {
                if (ReferenceEquals(BaselineClients[i], client)) { hasBaseline = true; break; }
                if (empty < 0 && BaselineClients[i] == null) empty = i;
            }
            bool full = forceFull || periodicFull || !hasBaseline;
            for (int first = 0; first < fleet.SlotCount; first += 16)
            {
                int end = Math.Min(first + 16, fleet.SlotCount);
                int count = 0;
                for (int i = first; i < end; i++)
                    if (ShouldSend(fleet, i, full)) count++;
                if (count == 0) continue;
                IWriteMessage message = VostokNet.StartFrame();
                message.WriteByte((byte)count);
                for (int i = first; i < end; i++)
                {
                    if (!ShouldSend(fleet, i, full)) continue;
                    VehicleModuleState state = fleet.ModulesAt(i);
                    ModuleSnapshot snapshot = new() { ItemId = fleet.ItemIdAt(i), Generation = fleet.Generation(fleet.ItemIdAt(i)),
                        Revision = state.Revision, AddOnLost = state.AddOnLost, AddOnDamaged = state.AddOnDamaged };
                    ReadOnlySpan<ushort> values = state.ExactHealth;
                    for (int module = 0; module < values.Length; module++) snapshot.Health[module] = values[module];
                    if (!ModuleSnapshotWire.Write(payload, in snapshot)) throw new InvalidOperationException("Invalid module snapshot identity");
                    for (int b = 0; b < payload.Length; b++) message.WriteByte(payload[b]);
                }
                VostokNet.SendFrame(NetworkId, message, client.Connection);
            }
            if (!hasBaseline && empty >= 0) BaselineClients[empty] = client;
        }
        for (int i = 0; i < fleet.SlotCount; i++)
        {
            VehicleModuleState state = fleet.IsActive(i) ? fleet.ModulesAt(i) : null;
            if (state != null && ShouldSend(fleet, i, forceFull))
            {
                LastSentRevision[i] = state.Revision;
                LastSentItem[i] = fleet.ItemIdAt(i);
            }
        }
    }

    private static bool ShouldSend(VehicleFleet fleet, int slot, bool full)
    {
        if (!fleet.IsActive(slot)) return false;
        VehicleModuleState state = fleet.ModulesAt(slot);
        return state != null && (full || LastSentRevision[slot] != state.Revision ||
            LastSentItem[slot] != fleet.ItemIdAt(slot));
    }
#else
    private static VehicleModuleState Bind(Item item, VehicleModuleState buffered)
    {
        if (item?.GetComponent<VostokVehicleComponent>() is not { } tracked) return buffered ?? new VehicleModuleState();
        VehicleModuleState canonical = tracked.Modules;
        if (buffered != null) canonical.CopySnapshotFrom(buffered);
        return canonical;
    }

    internal static bool TryGet(ushort itemId, out VehicleModuleState state)
    {
        for (int i = 0; i < ItemIds.Length; i++)
        {
            if (ItemIds[i] == itemId)
            {
                if (SeenItems[i] == null && PendingUntil[i] >= Timing.TotalTime &&
                    Entity.FindEntityByID(itemId) is Item { Removed: false } pending && pending.HasTag(Plugin.VehicleTagId) &&
                    pending.GetComponent<VostokVehicleComponent>()?.Tactical is { HasSnapshot: true } tactical && tactical.Epoch == Generations[i])
                {
                    SeenItems[i] = pending; PendingUntil[i] = 0;
                    States[i] = Bind(pending, States[i]);
                    pending.GetComponent<VostokVehicleComponent>()?.Decals.ObserveHealth(States[i]);
                }
                state = SeenItems[i] is { Removed: false } ? States[i] : null;
                return state != null;
            }
        }
        state = null;
        return false;
    }

    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 ||
            message.LengthBits - message.BitPosition < 8) { return; }
        int count = message.ReadByte();
        if (count <= 0 || count > 16 || message.LengthBits - message.BitPosition != count * ModuleSnapshotWire.Bytes * 8)
        {
            return;
        }
        Span<ModuleSnapshot> entries = stackalloc ModuleSnapshot[16];
        Span<byte> payload = stackalloc byte[ModuleSnapshotWire.Bytes];
        for (int entry = 0; entry < count; entry++)
        {
            for (int b = 0; b < payload.Length; b++) payload[b] = message.ReadByte();
            if (!ModuleSnapshotWire.Read(payload, out entries[entry])) return;
            for (int prior = 0; prior < entry; prior++) if (entries[prior].ItemId == entries[entry].ItemId) return;
        }

        for (int entry = 0; entry < count; entry++)
        {
            ref readonly ModuleSnapshot received = ref entries[entry];
            Item item = Entity.FindEntityByID(received.ItemId) as Item;
            if (item != null && (item.Removed || !item.HasTag(Plugin.VehicleTagId))) continue;
            VehicleTacticalState tactical = item?.GetComponent<VostokVehicleComponent>()?.Tactical;
            if (tactical is { HasSnapshot: true } && tactical.Epoch != received.Generation) continue;
            int slot = FindOrAllocate(received.ItemId);
            if (slot < 0) { continue; }
            if (Generations[slot] != received.Generation || SeenItems[slot] != null && !ReferenceEquals(SeenItems[slot], item))
            { States[slot] = null; HasRevision[slot] = false; }
            if (HasRevision[slot] && unchecked((int)(received.Revision - Revisions[slot])) <= 0) continue;
            bool bound = tactical is { HasSnapshot: true };
            SeenItems[slot] = bound ? item : null;
            PendingUntil[slot] = bound ? 0 : Timing.TotalTime + 10;
            Generations[slot] = received.Generation;
            VehicleModuleState state = States[slot] = Bind(bound ? item : null, States[slot]);
            state.SetAddOns(received.AddOnLost, received.AddOnDamaged);
            if (!state.ApplySnapshot(received.Health))
            {
                ItemIds[slot] = 0;
                States[slot] = null;
                HasRevision[slot] = false;
            }
            else
            {
                Revisions[slot] = received.Revision; HasRevision[slot] = true;
                item?.GetComponent<VostokVehicleComponent>()?.Decals.ObserveHealth(state);
            }
        }
    }

    private static int FindOrAllocate(ushort itemId)
    {
        for (int i = 0; i < ItemIds.Length; i++)
            if (SeenItems[i] == null && PendingUntil[i] > 0 && PendingUntil[i] < Timing.TotalTime)
            { ItemIds[i] = 0; States[i] = null; HasRevision[i] = false; PendingUntil[i] = 0; }
        int empty = FindSlot(ItemIds, SeenItems, itemId);
        if (empty < 0) { empty = ItemIds.Length; Ensure(empty + 1); }
        if (empty >= 0 && ItemIds[empty] != itemId)
        {
            ItemIds[empty] = itemId;
            States[empty] = null;
            HasRevision[empty] = false;
            SeenItems[empty] = null;
            PendingUntil[empty] = 0;
        }
        return empty;
    }

    internal static int FindSlot(ushort[] itemIds, Item[] seenItems, ushort itemId)
    {
        int zeroSlot = -1;
        int deadSlot = -1;
        for (int i = 0; i < itemIds.Length; i++)
        {
            if (itemIds[i] == itemId) { return i; }
            if (itemIds[i] == 0)
            {
                if (zeroSlot < 0) { zeroSlot = i; }
            }
            else if (deadSlot < 0 && (seenItems[i]?.Removed == true || (Entity.FindEntityByID(itemIds[i]) is Item item && item.Removed)))
            {
                deadSlot = i;
            }
        }
        return zeroSlot >= 0 ? zeroSlot : deadSlot;
    }
#endif
}
