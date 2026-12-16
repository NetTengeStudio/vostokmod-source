using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Input;

internal static class VehicleCrewStateChannel
{
    private const string NetworkId = "vostok.vehicles.crew.v2";
    private struct Crew
    {
        internal ushort Item;
        internal uint Revision;
        internal VehicleCrewRoster Roster;
    }
    private static Crew[] States = new Crew[VehicleStore.InitialCapacity];
    private static bool active;
#if SERVER
    private static uint[] Published = new uint[VehicleStore.InitialCapacity];
    private static ushort[] PublishedItem = new ushort[VehicleStore.InitialCapacity];
    private static readonly Client[] BaselineClients = new Client[64];
    private static uint revisionCounter;
#else
    private static Item[] SeenItems = new Item[VehicleStore.InitialCapacity];
#endif

    private static void Ensure(int count)
    {
        VehicleStorage.Ensure(ref States, count);
#if SERVER
        VehicleStorage.Ensure(ref Published, count); VehicleStorage.Ensure(ref PublishedItem, count);
#else
        VehicleStorage.Ensure(ref SeenItems, count);
#endif
    }

    internal static void Initialize()
    {
        active = true; ResetRound();
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, Ignore);
#else
        VostokNet.ReceiveFrame(NetworkId, Receive);
#endif
    }
    internal static void ResetRound()
    {
        Array.Clear(States, 0, States.Length);
#if SERVER
        Array.Clear(Published, 0, Published.Length);
        Array.Clear(PublishedItem, 0, PublishedItem.Length);
        Array.Clear(BaselineClients, 0, BaselineClients.Length);
#else
        Array.Clear(SeenItems, 0, SeenItems.Length);
#endif
    }
    internal static void Dispose() { active = false; ResetRound(); }
    internal static void RemoveItem(ushort itemId)
    {
        for (int i = 0; i < States.Length; i++)
        {
            if (States[i].Item != itemId) continue;
            States[i] = default;
#if SERVER
            Published[i] = 0; PublishedItem[i] = 0;
#else
            SeenItems[i] = null;
#endif
        }
    }

#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }
    private static ushort Alive(Character user) => user is { Removed: false, IsDead: false } ? user.ID : (ushort)0;
    private static void CaptureSlot(int index, Item item)
    {
        Ensure(index + 1);
        ref Crew state = ref States[index];
        if (item is not { Removed: false }) { state = default; return; }
        if (state.Item != item.ID) state = new Crew { Item = item.ID };
        VehicleCrewRoster previous = state.Roster;
        VehicleCrewRoster next = default;
        next.Count = (byte)VehicleGeometry.For(item).SeatCount;
        for (int seat = 0; seat < next.Count; seat++) next[seat] = Alive(VostokVehicleRiderComponent.Occupant(item, seat));
        state.Roster = next;
        if (state.Revision != 0 && previous.Equals(next)) return;
        state.Revision = ++revisionCounter;
        if (state.Revision == 0) state.Revision = ++revisionCounter;
    }
    internal static bool Capture(VehicleFleet fleet, ushort itemId, out uint revision, out VehicleCrewRoster roster)
    {
        revision = 0; roster = default;
        if (!active || fleet == null) return false;
        for (int i = 0; i < fleet.SlotCount; i++)
        {
            if (!fleet.IsActive(i) || fleet.ItemIdAt(i) != itemId) continue;
            CaptureSlot(i, fleet.ItemAt(i));
            ref Crew state = ref States[i];
            revision = state.Revision; roster = state.Roster;
            return revision != 0;
        }
        return false;
    }
    internal static void SendFleet(VehicleFleet fleet, bool forceFull)
    {
        if (!active || GameMain.Server == null) return;
        Ensure(fleet.SlotCount);
        for (int i = 0; i < fleet.SlotCount; i++)
        {
            if (!fleet.IsActive(i)) { States[i] = default; continue; }
            CaptureSlot(i, fleet.ItemAt(i));
        }
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < BaselineClients.Length; i++)
        {
            if (BaselineClients[i] == null) continue;
            bool connected = false;
            for (int c = 0; c < clients.Count; c++)
                if (ReferenceEquals(clients[c], BaselineClients[i])) { connected = true; break; }
            if (!connected) BaselineClients[i] = null;
        }
        for (int c = 0; c < clients.Count; c++)
        {
            Client client = clients[c];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            bool baseline = false; int empty = -1;
            for (int i = 0; i < BaselineClients.Length; i++)
            {
                if (ReferenceEquals(BaselineClients[i], client)) { baseline = true; break; }
                if (empty < 0 && BaselineClients[i] == null) empty = i;
            }
            bool full = forceFull || !baseline;
            for (int first = 0; first < fleet.SlotCount; first += 8)
            {
                int end = Math.Min(first + 8, fleet.SlotCount), count = 0;
                for (int i = first; i < end; i++) if (ShouldSend(i, full)) count++;
                if (count == 0) continue;
                IWriteMessage message = VostokNet.StartFrame();
                message.WriteByte((byte)count);
                for (int i = first; i < end; i++)
                {
                    if (!ShouldSend(i, full)) continue;
                    ref Crew state = ref States[i];
                    message.WriteUInt16(state.Item); message.WriteUInt32(state.Revision);
                    VehicleCrewRosterWire.Write(in state.Roster, message);
                }
                VostokNet.SendFrame(NetworkId, message, client.Connection);
            }
            if (!baseline && empty >= 0) BaselineClients[empty] = client;
        }
        for (int i = 0; i < States.Length; i++)
        { Published[i] = States[i].Revision; PublishedItem[i] = States[i].Item; }
    }
    private static bool ShouldSend(int index, bool full) => States[index].Item != 0 &&
        (full || Published[index] != States[index].Revision || PublishedItem[index] != States[index].Item);
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition < 8) return;
        int count = message.ReadByte();
        if (count == 0 || count > 8) return;
        for (int entry = 0; entry < count; entry++)
        {
            if (message.LengthBits - message.BitPosition < 48) return;
            ushort item = message.ReadUInt16(); uint revision = message.ReadUInt32();
            if (!VehicleCrewRosterWire.TryRead(message, out VehicleCrewRoster roster)) return;
            AcceptSnapshot(item, revision, in roster);
        }
    }
    internal static bool AcceptSnapshot(ushort item, uint revision, in VehicleCrewRoster roster)
    {
        if (!active || item == 0 || revision == 0 || !roster.Valid()) return false;
        int slot = Find(item);
        if (slot < 0 || States[slot].Revision != 0 && unchecked((int)(revision - States[slot].Revision)) < 0) return false;
        if (States[slot].Revision == revision && !States[slot].Roster.Equals(roster)) return false;
        States[slot] = new Crew { Item = item, Revision = revision, Roster = roster };
        Apply(slot);
        return true;
    }
    internal static bool NewerSnapshotConfirmsSeat(ushort item, uint revision, ushort character, byte seat)
    {
        for (int i = 0; i < States.Length; i++)
        {
            ref Crew state = ref States[i];
            if (state.Item != item || unchecked((int)(state.Revision - revision)) <= 0) continue;
            return seat < state.Roster.Count ? state.Roster[seat] == character : !state.Roster.Contains(character);
        }
        return false;
    }
    private static int Find(ushort id)
    {
        int empty = -1;
        for (int i = 0; i < States.Length; i++)
        {
            if (SeenItems[i] is { Removed: true }) { States[i] = default; SeenItems[i] = null; }
            if (States[i].Item == id) return i;
            if (empty < 0 && States[i].Item == 0) empty = i;
        }
        if (empty < 0) { empty = States.Length; Ensure(empty + 1); }
        if (empty >= 0) States[empty] = new Crew { Item = id };
        return empty;
    }
    private static void Apply(int index)
    {
        ref Crew state = ref States[index];
        if (SeenItems[index] is { Removed: true }) { state = default; SeenItems[index] = null; return; }
        if (state.Item == 0 || Entity.FindEntityByID(state.Item) is not Item { Removed: false } item ||
            !item.HasTag(Plugin.VehicleTagId)) return;
        SeenItems[index] = item;
        for (int seat = 0; seat < state.Roster.Count; seat++)
        {
            Controller controller = VostokVehicleRiderComponent.ControllerForSeat(item, seat);
            if (controller == null) continue;
            ushort id = state.Roster[seat];
            Character occupant = id == 0 ? null : Entity.FindEntityByID(id) as Character;
            if (id != 0 && occupant == null) continue;
            if (occupant is { Removed: true } || occupant is { IsDead: true }) occupant = null;
            if (controller.User != occupant)
            {
                if (controller.User != null) controller.CancelUsing(controller.User);
                controller.User = occupant;
            }
            controller.IsActive = occupant != null;
        }
    }
    internal static void ApplyPending()
    {
        if (!active || GameMain.NetworkMember == null || !VehicleConfigChannel.IsReady) return;
        for (int i = 0; i < States.Length; i++) Apply(i);
    }
#endif
}
