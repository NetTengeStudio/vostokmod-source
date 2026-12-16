using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static class VehicleMaintenanceChannel
{
    private const string Id = "vostok.vehicles.maintenance.v2";
    private static bool active;
#if SERVER
    private static readonly Client[] Owners = new Client[64];
    private static readonly ushort[] Sequences = new ushort[64], Characters = new ushort[64];
    private static readonly double[] RequestAt = new double[64];
#else
    private static ushort sequence;
    private static VehicleRepairSnapshot state;
    private static double receivedAt;
#endif
    internal static void Initialize()
    {
        active = true; Reset();
#if SERVER
        VostokNet.ReceiveFrame(Id, Receive);
#else
        VostokNet.ReceiveFrame(Id, Receive);
#endif
    }
    internal static void Reset()
    {
#if SERVER
        Array.Clear(Owners); Array.Clear(Sequences); Array.Clear(Characters); Array.Clear(RequestAt);
#else
        state = default; receivedAt = 0; sequence = 0;
#endif
        VehicleRepairService.Reset();
    }
    internal static void Dispose() { active = false; Reset(); }
    internal static void Publish(in VehicleRepairSnapshot snapshot)
    {
#if SERVER
        if (!active || GameMain.Server == null) return;
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++)
        {
            Client client = clients[i];
            if (client?.Connection == null || client.Character?.ID != snapshot.Worker || !VehicleConfigChannel.IsVerified(client)) continue;
            IWriteMessage message = VostokNet.StartFrame();
            message.WriteUInt16(snapshot.Vehicle); message.WriteUInt16(snapshot.Worker);
            message.WriteUInt16(snapshot.RequestSequence);
            message.WriteByte(snapshot.Module); message.WriteByte((byte)snapshot.Status); message.WriteSingle(snapshot.Health);
            VostokNet.SendFrame(Id, message, client.Connection);
        }
#endif
    }
#if SERVER
    private static void Receive(IReadMessage message, Client client)
    {
        if (!active || client?.Connection == null || !VehicleConfigChannel.IsVerified(client) ||
            message.BitPosition < 0 || message.LengthBits - message.BitPosition != 64) return;
        ushort vehicleId = message.ReadUInt16(), characterId = message.ReadUInt16(), incoming = message.ReadUInt16();
        byte module = message.ReadByte(), action = message.ReadByte();
        if (client.Character is not { Removed: false, IsDead: false } worker || worker.ID != characterId ||
            action > 2 || module > (byte)VehicleModuleId.Count && module != 255 ||
            Entity.FindEntityByID(vehicleId) is not Item { Removed: false } vehicle || !vehicle.HasTag(Plugin.VehicleTagId)) return;
        int slot = -1, empty = -1;
        for (int i = 0; i < Owners.Length; i++)
        {
            if (ReferenceEquals(Owners[i], client)) { slot = i; break; }
            bool connected = false;
            var clients = GameMain.Server.ConnectedClients;
            for (int c = 0; c < clients.Count; c++) if (ReferenceEquals(Owners[i], clients[c])) { connected = true; break; }
            if (empty < 0 && (Owners[i] == null || !connected)) empty = i;
        }
        if (slot < 0) { slot = empty; if (slot < 0) return; Owners[slot] = client; Characters[slot] = 0; }
        if (Timing.TotalTime < RequestAt[slot] || Characters[slot] == characterId && !VehicleSeatChannel.IsNewer(incoming, Sequences[slot])) return;
        RequestAt[slot] = Timing.TotalTime + .05; Characters[slot] = characterId; Sequences[slot] = incoming;
        VehicleRepairService.Request(worker, vehicle, module, action, incoming);
    }
#else
    internal static void Request(Item vehicle, byte module, byte action)
    {
        Character worker = Character.Controlled;
        if (worker == null || vehicle == null) return;
        if (GameMain.NetworkMember == null) { VehicleRepairService.Request(worker, vehicle, module, action); return; }
        if (!active || !VehicleConfigChannel.IsReady || !VostokNet.IsClientConnected) return;
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(vehicle.ID); message.WriteUInt16(worker.ID); message.WriteUInt16(++sequence);
        message.WriteByte(module); message.WriteByte(action);
        VostokNet.SendFrame(Id, message);
    }
    internal static bool TryRead(Item vehicle, out VehicleRepairSnapshot snapshot)
    {
        if (GameMain.NetworkMember == null) return VehicleRepairService.TryRead(Character.Controlled, out snapshot);
        snapshot = state;
        return vehicle != null && state.Vehicle == vehicle.ID && Character.Controlled?.ID == state.Worker &&
            state.RequestSequence == sequence && Timing.TotalTime - receivedAt <= 1;
    }
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition != 96) return;
        ushort vehicle = message.ReadUInt16(), worker = message.ReadUInt16();
        ushort replySequence = message.ReadUInt16();
        byte module = message.ReadByte(), status = message.ReadByte(); float health = message.ReadSingle();
        if (worker != Character.Controlled?.ID || replySequence != sequence || status > (byte)VehicleRepairStatus.EngineRunning ||
            module > (byte)VehicleModuleId.Count && module != 255 || !float.IsFinite(health) || health < 0 || health > 1) return;
        state = new VehicleRepairSnapshot(vehicle, worker, module, (VehicleRepairStatus)status, health, replySequence); receivedAt = Timing.TotalTime;
    }
#endif
}
