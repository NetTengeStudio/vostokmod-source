using System;
using Barotrauma;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Input;

internal static class C4310HatchChannel
{
    private const string Id = "vostok.vehicles.c4310.cabin.v2";
    private static bool active;
#if SERVER
    private struct Request
    {
        internal Client Client;
        internal ushort Actor, Sequence;
        internal double At;
    }
    private static readonly Request[] Requests = new Request[64];
    private static uint revision;
#else
    private static ushort sequence;
    private static double nextAt;
#endif

    internal static void Initialize()
    {
        active = true;
        Reset();
        VostokNet.ReceiveFrame(Id, Receive);
    }

    internal static void Dispose()
    {
        active = false;
        VostokNet.ReceiveFrame(Id, null);
        Reset();
    }

    internal static void Reset()
    {
#if SERVER
        Array.Clear(Requests);
        revision = 0;
#else
        sequence = 0;
        nextAt = 0;
        for (int i = 0; i < Plugin.VehicleSlotCount; i++) C4310Hatches.For(Plugin.VehicleAt(i))?.ResetReplica();
#endif
    }

    private static C4310Hatches ReadVehicle(IReadMessage message, int bits)
    {
        if (!active || message.LengthBits - message.BitPosition != bits || !VostokNetProtocol.HasBits(message, bits)) return null;
        ushort id = message.ReadUInt16();
        uint epoch = message.ReadUInt32();
        return id != 0 && epoch != 0 && epoch == Plugin.VehicleGeneration(id) &&
            Entity.FindEntityByID(id) is Item { Removed: false } vehicle ? C4310Hatches.For(vehicle) : null;
    }

#if SERVER
    private static bool Accept(Client client, Character actor, ushort incoming)
    {
        int free = -1;
        for (int i = 0; i < Requests.Length; i++)
        {
            ref Request last = ref Requests[i];
            if (last.Client == client)
            {
                if (Timing.TotalTime < last.At + .025 || last.Actor == actor.ID && !VehicleSeatChannel.IsNewer(incoming, last.Sequence)) return false;
                free = i;
                break;
            }
            if (free < 0 && (last.Client == null || !VehicleCharacterOwnership.StillControls(last.Client, last.Client.Character))) free = i;
        }
        if (free < 0) return false;
        Requests[free] = new Request { Client = client, Actor = actor.ID, Sequence = incoming, At = Timing.TotalTime };
        return true;
    }

    private static void Receive(IReadMessage message, Client client)
    {
        if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client) ||
            client.Character is not { IsDead: false, Removed: false } worker || ReadVehicle(message, 152) is not { } doors) return;
        ushort actor = message.ReadUInt16(), incoming = message.ReadUInt16();
        byte flags = message.ReadByte();
        Vector2 cursor = new(message.ReadSingle(), message.ReadSingle());
        if (actor == 0 || worker.ID != actor || incoming == 0 || flags >= 24 || !float.IsFinite(cursor.X) || !float.IsFinite(cursor.Y) ||
            Vector2.DistanceSquared(worker.WorldPosition, doors.Vehicle.WorldPosition) > 950 * 950 ||
            !VehicleCharacterOwnership.StillControls(client, worker) || !Accept(client, worker, incoming)) return;
        if (flags >= 16) doors.Switch(worker, (C4310Switch)(flags & 3), (flags & 4) != 0);
        else doors.Command(worker, flags & 3, (flags & 4) != 0, (flags & 8) != 0, cursor);
        Publish(doors, client, incoming);
    }

    internal static void Publish(C4310Hatches doors, Client requester = null, ushort acknowledgement = 0, bool reliable = false)
    {
        if (!active || GameMain.Server == null) return;
        Item item = doors.Vehicle;
        uint epoch = Plugin.VehicleGeneration(item.ID);
        if (epoch == 0) return;
        if (++revision == 0) ++revision;
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++)
        {
            Client client = clients[i];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client) ||
                (requester != null ? requester != client : VehicleViewChannel.InterestDistanceSquared(client, item.WorldPosition) > 5000 * 5000)) continue;
            var message = VostokNet.StartFrame();
            message.WriteUInt16(item.ID); message.WriteUInt32(epoch); message.WriteUInt32(revision);
            message.WriteUInt16(acknowledgement);
            for (int j = 0; j < C4310Leaf.Count; j++) message.WriteUInt16(doors.Packed(j));
            message.WriteByte(doors.Cabin.Flags);
            message.WriteUInt16(VehicleThermalModel.Pack(doors.Cabin.Temperature));
            VostokNet.SendFrame(Id, message, client.Connection, requester != null || reliable ? DeliveryMethod.Reliable : DeliveryMethod.Unreliable);
        }
    }
#else
    internal static bool Request(Character worker, C4310Hatches doors, int leaf, bool inside, Vector2 cursor)
    {
        if ((uint)leaf >= C4310Leaf.Count) return false;
        bool open = doors.NextOpen(leaf);
        if (GameMain.NetworkMember == null) return doors.Command(worker, leaf, inside, open, cursor);
        return Send(worker, doors, (byte)(leaf | (inside ? 4 : 0) | (open ? 8 : 0)), cursor);
    }

    internal static bool Switch(Character worker, C4310Hatches doors, C4310Switch control, bool enabled)
    {
        if (GameMain.NetworkMember == null) return doors.Switch(worker, control, enabled);
        return Send(worker, doors, (byte)(16 | (int)control | (enabled ? 4 : 0)), default);
    }

    private static bool Send(Character worker, C4310Hatches doors, byte flags, Vector2 cursor)
    {
        if (!active || Timing.TotalTime < nextAt || !VehicleConfigChannel.IsReady || !VostokNet.IsClientConnected) return false;
        uint epoch = Plugin.VehicleGeneration(doors.Vehicle.ID);
        if (++sequence == 0) ++sequence;
        if (epoch == 0 || flags < 16 && !doors.Predict(worker, flags & 3, (flags & 4) != 0, (flags & 8) != 0, cursor, sequence)) return false;
        nextAt = Timing.TotalTime + .04;
        var message = VostokNet.StartFrame();
        message.WriteUInt16(doors.Vehicle.ID); message.WriteUInt32(epoch);
        message.WriteUInt16(worker.ID); message.WriteUInt16(sequence);
        message.WriteByte(flags);
        message.WriteSingle(cursor.X); message.WriteSingle(cursor.Y);
        VostokNet.SendFrame(Id, message);
        return true;
    }

    private static void Receive(IReadMessage message)
    {
        if (!VehicleConfigChannel.IsReady || ReadVehicle(message, 184) is not { } doors) return;
        uint incoming = message.ReadUInt32();
        ushort acknowledged = message.ReadUInt16();
        Span<ushort> states = stackalloc ushort[C4310Leaf.Count];
        for (int i = 0; i < states.Length; i++) states[i] = message.ReadUInt16();
        byte flags = message.ReadByte();
        ushort temperature = message.ReadUInt16();
        if (flags >= 64 || temperature > 2000) return;
        doors.Receive(incoming, states, acknowledged, VehicleNetworkTiming.OneWayDelay, flags, VehicleThermalModel.Unpack(temperature));
    }
#endif
}
