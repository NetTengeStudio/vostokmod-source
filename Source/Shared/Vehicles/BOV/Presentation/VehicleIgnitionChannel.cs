using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static class VehicleIgnitionChannel
{
    private const string Id = "vostok.vehicles.ignition.v1";
    private static bool active;
#if SERVER
    private struct Request { internal Client Owner; internal ushort Character, Sequence; internal double At; }
    private static readonly Request[] Requests = new Request[64];
    private static double nextBaseline, nextRefresh;
    private struct Recipient { internal Client Client; internal uint[] Sent; }
    private static readonly Recipient[] Recipients = new Recipient[64];
#else
    private static ushort sequence, previewVehicle, previewDriver;
    private static double previewUntil;
#endif
    internal static void Initialize()
    {
        active = true; Reset();
        VostokNet.ReceiveFrame(Id, Receive);
    }
    internal static void Reset()
    {
#if SERVER
        Array.Clear(Requests); Array.Clear(Recipients); nextBaseline = nextRefresh = 0;
#else
        sequence = previewVehicle = previewDriver = 0; previewUntil = 0;
#endif
    }
    internal static void Dispose() { active = false; Reset(); }
#if SERVER
    internal static void Changed() => nextBaseline = 0;
    internal static void SendFleet(VehicleFleet fleet)
    {
        if (!active || GameMain.Server == null || Timing.TotalTime < nextBaseline) return;
        nextBaseline = Timing.TotalTime + .5;
        bool refresh = Timing.TotalTime >= nextRefresh;
        if (refresh) nextRefresh = Timing.TotalTime + 5;
        var clients = GameMain.Server.ConnectedClients;
        for (int r = 0; r < Recipients.Length; r++)
            if (Recipients[r].Client != null && !ContainsClient(clients, Recipients[r].Client)) Recipients[r] = default;
        for (int c = 0; c < clients.Count; c++)
        {
            Client client = clients[c];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            int recipient = -1;
            for (int r = 0; r < Recipients.Length; r++) if (Recipients[r].Client == client) { recipient = r; break; }
            if (recipient < 0)
                for (int r = 0; r < Recipients.Length; r++)
                    if (Recipients[r].Client == null) { recipient = r; Recipients[r] = new Recipient { Client = client, Sent = Array.Empty<uint>() }; break; }
            if (recipient >= 0) Core.VehicleStorage.Ensure(ref Recipients[recipient].Sent, fleet.SlotCount);
            uint[] sent = recipient >= 0 ? Recipients[recipient].Sent : null;
            for (int v = 0; v < fleet.SlotCount; v++)
            {
                Item vehicle = fleet.ItemAt(v);
                bool inRange = vehicle is { Removed: false } && Input.VehicleViewChannel.InterestDistanceSquared(client, vehicle.WorldPosition) <= 5000 * 5000;
                if (!inRange || vehicle.GetComponent<VostokVehicleComponent>() is not { } component) { if (sent != null) sent[v] = 0; continue; }
                uint state = (uint)vehicle.ID << 8 | (uint)(component.Ignition.State + 1);
                if (sent != null && sent[v] == state && !refresh) continue;
                if (sent != null) sent[v] = state;
                SendState(client, vehicle.ID, component.Ignition.State);
            }
        }
    }
    private static void SendState(Client client, ushort vehicle, VehicleIgnitionState state)
    {
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(vehicle); message.WriteByte((byte)state);
        VostokNet.SendFrame(Id, message, client.Connection);
    }
    private static void Receive(IReadMessage message, Client client)
    {
        if (!active || client?.Connection == null || !VehicleConfigChannel.IsVerified(client) ||
            message.BitPosition < 0 || message.LengthBits - message.BitPosition != 56) return;
        ushort vehicleId = message.ReadUInt16(), character = message.ReadUInt16(), incoming = message.ReadUInt16();
        byte start = message.ReadByte();
        if (start > 1 || client.Character is not { Removed: false, IsDead: false } worker || worker.ID != character ||
            Entity.FindEntityByID(vehicleId) is not Item { Removed: false } vehicle || !vehicle.HasTag(Plugin.VehicleTagId)) return;
        int slot = -1, empty = -1;
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < Requests.Length; i++)
        {
            if (ReferenceEquals(Requests[i].Owner, client)) { slot = i; break; }
            bool connected = false;
            for (int c = 0; c < clients.Count; c++) if (ReferenceEquals(Requests[i].Owner, clients[c])) { connected = true; break; }
            if (empty < 0 && !connected) empty = i;
        }
        if (slot < 0) { slot = empty; if (slot < 0) return; Requests[slot] = new Request { Owner = client }; }
        ref Request request = ref Requests[slot];
        if (Timing.TotalTime < request.At || request.Character == character && !VehicleSeatChannel.IsNewer(incoming, request.Sequence)) return;
        request.Character = character; request.Sequence = incoming; request.At = Timing.TotalTime + .15;
        if (!VehicleIgnition.Command(worker, vehicle, start != 0) && VostokVehicleRiderComponent.Occupant(vehicle, 0) == worker &&
            vehicle.GetComponent<VostokVehicleComponent>()?.Ignition is { Manual: true } key)
            SendState(client, vehicleId, key.State);
        nextBaseline = 0;
    }
    private static bool ContainsClient(System.Collections.Generic.IReadOnlyList<Client> clients, Client target)
    {
        for (int i = 0; i < clients.Count; i++) if (ReferenceEquals(clients[i], target)) return true;
        return false;
    }
#else
    internal static VehicleIgnitionState Presentation(Item vehicle, VehicleIgnition ignition)
    {
        if (GameMain.NetworkMember == null) return ignition.State;
        if (!active || !VehicleConfigChannel.IsReady || !VostokNet.IsClientConnected || ignition.Expired)
            return VehicleIgnitionState.Off;
        if (!ignition.Requested && previewVehicle == vehicle.ID && Timing.TotalTime < previewUntil &&
            Character.Controlled is { Removed: false, IsDead: false } driver && driver.ID == previewDriver &&
            VostokVehicleRiderComponent.Occupant(vehicle, 0) == driver) return VehicleIgnitionState.Starting;
        return ignition.State;
    }
    internal static void Request(Item vehicle, bool start)
    {
        Character worker = Character.Controlled;
        if (vehicle == null || worker == null) return;
        if (GameMain.NetworkMember == null) { VehicleIgnition.Command(worker, vehicle, start); return; }
        if (!active || !VehicleConfigChannel.IsReady || !VostokNet.IsClientConnected) return;
        if (start && vehicle.GetComponent<VostokVehicleComponent>()?.Ignition is { Manual: true, Requested: false } &&
            VostokVehicleRiderComponent.Occupant(vehicle, 0) == worker && !VehicleMotionChannel.IsBurning(vehicle) &&
            (!VehiclePresentationChannel.TryGet(vehicle.ID, out var power) || power.FuelPercent > 0) &&
            (!VehicleModuleChannel.TryGet(vehicle.ID, out var modules) ||
             modules.Health(VehicleModuleId.Engine) > .08f && modules.Health(VehicleModuleId.Electrical) > .08f))
        {
            if (previewVehicle == vehicle.ID && previewDriver == worker.ID && Timing.TotalTime < previewUntil) return;
            previewVehicle = vehicle.ID; previewDriver = worker.ID; previewUntil = Timing.TotalTime + 1.25;
        }
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(vehicle.ID); message.WriteUInt16(worker.ID); message.WriteUInt16(++sequence); message.WriteByte(start ? (byte)1 : (byte)0);
        VostokNet.SendFrame(Id, message);
    }
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition != 24) return;
        ushort id = message.ReadUInt16(); byte state = message.ReadByte();
        if (state > (byte)VehicleIgnitionState.Running || Entity.FindEntityByID(id) is not Item { Removed: false } vehicle ||
            !vehicle.HasTag(Plugin.VehicleTagId)) return;
        if (id == previewVehicle) previewUntil = 0;
        vehicle.GetComponent<VostokVehicleComponent>()?.Ignition.Remote((VehicleIgnitionState)state);
    }
#endif
}
