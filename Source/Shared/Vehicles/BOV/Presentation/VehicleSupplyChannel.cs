using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;

using Vostok.Vehicles.Service;
namespace Vostok.Vehicles;

internal static class VehicleSupplyChannel
{
    private const string Id = "vostok.vehicles.supply.v1";
    private static bool active;
#if CLIENT
    private static uint sequence;
    private static VehicleSupplySnapshot received;
    private static double receivedAt;
#endif
    internal static void Initialize()
    {
        active = true; Reset();
        VostokNet.ReceiveFrame(Id, Receive);
    }
    internal static void Reset()
    {
        VehicleSupplyService.Reset();
#if CLIENT
        sequence = 0; received = default; receivedAt = 0;
#endif
    }
    internal static void Dispose() { active = false; Reset(); }
    internal static void Publish(in VehicleSupplySnapshot snapshot)
    {
#if SERVER
        if (!active || GameMain.Server == null) return;
        foreach (Client client in GameMain.Server.ConnectedClients)
        {
            if (client.Connection == null || client.Character?.ID != snapshot.Worker || !VehicleConfigChannel.IsVerified(client)) continue;
            IWriteMessage message = VostokNet.StartFrame();
            message.WriteUInt16(snapshot.Vehicle); message.WriteUInt16(snapshot.Worker); message.WriteUInt32(snapshot.Sequence);
            message.WriteByte((byte)snapshot.Status); message.WriteByte((byte)snapshot.Kind); message.WriteSingle(snapshot.Progress);
            VostokNet.SendFrame(Id, message, client.Connection);
        }
#endif
    }
#if SERVER
    private static void Receive(IReadMessage message, Client client)
    {
        if (!active || !VehicleConfigChannel.IsVerified(client) || message.BitPosition < 0 || message.LengthBits - message.BitPosition != 96) return;
        ushort vehicleId = message.ReadUInt16(), supplyId = message.ReadUInt16(); uint epoch = message.ReadUInt32(), sequence = message.ReadUInt32();
        if (epoch == 0 || epoch != Plugin.VehicleGeneration(vehicleId) || client.Character is not { Removed: false, IsDead: false } worker ||
            Entity.FindEntityByID(vehicleId) is not Item vehicle || Entity.FindEntityByID(supplyId) is not Item supply) return;
        VehicleSupplyService.Begin(worker, vehicle, supply, sequence);
    }
#else
    internal static void Request(Item vehicle, Item supply)
    {
        if (Character.Controlled == null || vehicle == null || supply == null) return;
        uint request = ++sequence;
        if (GameMain.NetworkMember == null) { VehicleSupplyService.Begin(Character.Controlled, vehicle, supply, request); return; }
        if (!active || !VehicleConfigChannel.IsReady || vehicle.GetComponent<VostokVehicleComponent>()?.Tactical is not { HasSnapshot: true } tactical ||
            !VostokNet.IsClientConnected) return;
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(vehicle.ID); message.WriteUInt16(supply.ID); message.WriteUInt32(tactical.Epoch); message.WriteUInt32(request);
        VostokNet.SendFrame(Id, message);
    }
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 || message.LengthBits - message.BitPosition != 112) return;
        ushort vehicle = message.ReadUInt16(), worker = message.ReadUInt16(); uint request = message.ReadUInt32();
        byte status = message.ReadByte(), kind = message.ReadByte(); float progress = message.ReadSingle();
        if (worker != Character.Controlled?.ID || request != sequence || status > (byte)VehicleSupplyStatus.Busy || kind >= (byte)VehicleSupplyKind.Count ||
            !float.IsFinite(progress) || progress is < 0 or > 1) return;
        received = new VehicleSupplySnapshot(vehicle, worker, request, (VehicleSupplyStatus)status, progress, (VehicleSupplyKind)kind); receivedAt = Timing.TotalTime;
    }
    internal static bool TryRead(out VehicleSupplySnapshot snapshot)
    {
        if (GameMain.NetworkMember == null) return VehicleSupplyService.TryRead(Character.Controlled, out snapshot);
        snapshot = received;
        return received.Worker == Character.Controlled?.ID && received.Sequence == sequence && Timing.TotalTime - receivedAt < 2;
    }
#endif
}
