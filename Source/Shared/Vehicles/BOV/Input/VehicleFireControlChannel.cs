using Vostok.Core;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Input;

internal static class VehicleFireControlChannel
{
    private const string RequestId = "vostok.vehicles.range.request.v2";
    private const string StateId = "vostok.vehicles.range.state.v2";
    private static bool active;
#if !SERVER
    private static readonly EntityStateStore<Item, SnapshotValue<VehicleFireControlSnapshot>> snapshots = new();
#endif

    internal static void Initialize()
    {
        active = true; ResetRound();
#if SERVER
        VostokNet.ReceiveFrame(RequestId, ReceiveRequest);
#else
        VostokNet.ReceiveFrame(StateId, ReceiveState);
#endif
    }

    internal static void Dispose() { active = false; ResetRound(); }
    internal static void ResetRound()
    {
#if !SERVER
        snapshots.Clear();
#endif
    }
    internal static void RemoveItem(ushort itemId)
    {
#if !SERVER
        int index = snapshots.Slot(itemId);
        if (index >= 0) snapshots.RemoveAt(index);
#endif
    }

#if SERVER
    private static void ReceiveRequest(IReadMessage message, Client client)
    {
        if (!active || !VehicleConfigChannel.IsVerified(client) || message.BitPosition < 0 ||
            message.LengthBits - message.BitPosition != 64) return;
        uint packed = message.ReadUInt32(), epoch = message.ReadUInt32();
        if (epoch == 0 || epoch != Plugin.VehicleGeneration((ushort)packed)) return;
        Plugin.AcceptRangeCommand(client.Character, (ushort)packed, (byte)(packed >> 16), (VehicleRangeCommand)(packed >> 24));
    }

    internal static void SendFleet(VehicleFleet fleet, uint tick)
    {
        if (!active || GameMain.Server == null) return;
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++)
        {
            Client client = clients[i];
            if (!VehicleConfigChannel.IsVerified(client) || client.Connection == null ||
                !VostokVehicleRiderComponent.TryGetSeat(client.Character, out Item vehicle, out int seat) || seat != VostokVehicleRiderComponent.WeaponStation(vehicle) ||
                !fleet.TryGetFireControl(vehicle.ID, out VehicleFireControlSnapshot state)) continue;
            uint epoch = fleet.Generation(vehicle.ID);
            if (epoch == 0) continue;
            IWriteMessage message = VostokNet.StartFrame();
            message.WriteUInt32(state.PackHeader(vehicle.ID, 0));
            message.WriteUInt32(epoch); message.WriteUInt32(tick);
            message.WriteUInt32(state.PackRange()); message.WriteUInt32(state.PackSolution());
            VostokNet.SendFrame(StateId, message, client.Connection);
        }
    }
#else
    internal static void Send(ushort itemId, byte sequence, VehicleRangeCommand command)
    {
        uint epoch = Plugin.VehicleGeneration(itemId);
        if (!active || epoch == 0 || !VehicleConfigChannel.IsReady || !VostokNet.IsClientConnected) return;
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt32(itemId | (uint)sequence << 16 | (uint)command << 24); message.WriteUInt32(epoch);
        VostokNet.SendFrame(RequestId, message);
    }

    private static void ReceiveState(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 ||
            message.LengthBits - message.BitPosition != 160) return;
        uint header = message.ReadUInt32(), epoch = message.ReadUInt32(), tick = message.ReadUInt32();
        uint range = message.ReadUInt32(), solution = message.ReadUInt32();
        if (!VehicleFireControlSnapshot.TryUnpack(header, range, solution, out VehicleFireControlSnapshot state)) return;
        ushort id = (ushort)header;
        if (epoch == 0 || epoch != Plugin.VehicleGeneration(id) ||
            !VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item vehicle, out int seat) || vehicle.ID != id || seat != VostokVehicleRiderComponent.WeaponStation(vehicle)) return;
        VehicleGunGeometry gun = VehicleGeometry.For(vehicle).Gun;
        if (state.HasSolution && (state.Elevation < -gun.DepressionLimit - .00004f ||
            state.Elevation > gun.ElevationLimit + .00004f)) return;
        snapshots.Upsert(id, vehicle).TryAccept(Plugin.VehicleGeneration(id), epoch, tick, Timing.TotalTime, in state);
    }

    internal static bool TryGet(ushort itemId, out VehicleFireControlSnapshot state)
    {
        state = default;
        if (GameMain.NetworkMember == null) return Plugin.TryGetFireControl(itemId, out state);
        if (Entity.FindEntityByID(itemId) is not Item { Removed: false } vehicle) return false;
        int index = snapshots.Index(itemId, vehicle);
        return index >= 0 && snapshots.At(index).TryGet(Plugin.VehicleGeneration(itemId), Timing.TotalTime, 1, out state);
    }
#endif
}
