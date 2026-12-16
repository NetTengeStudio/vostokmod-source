using Vostok.Core;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleRepairSelectionChannel
{
    private const string NetworkId = "vostok.vehicles.repairselection.v1";
    private static readonly Identifier RepairPartsTag = "bovrepairparts".ToIdentifier();
    private static bool active;
    internal static void Initialize()
    {
        active = true;
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, Ignore);
#else
        VostokNet.ReceiveFrame(NetworkId, Receive);
#endif
    }
    internal static void Dispose() => active = false;
    internal static void Publish(Item kit, Character worker)
    {
#if SERVER
        if (!active || GameMain.Server == null || kit?.GetComponent<VostokVehicleRepairPartsComponent>() is not { } parts ||
            worker is not { Removed: false, IsDead: false }) return;
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++)
        {
            Client client = clients[i];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client) ||
                Input.VehicleViewChannel.InterestDistanceSquared(client, worker.WorldPosition) > 9000000) continue;
            IWriteMessage message = VostokNet.StartFrame();
            message.WriteUInt16(kit.ID);
            message.WriteByte(parts.PreferredModule < 0 ? byte.MaxValue : (byte)parts.PreferredModule);
            VostokNet.SendFrame(NetworkId, message, client.Connection);
        }
#endif
    }
#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }
#else
    private static void Receive(IReadMessage message)
    {
        if (!active || !VehicleConfigChannel.IsReady || message.BitPosition < 0 ||
            message.LengthBits - message.BitPosition != 24) return;
        ushort id = message.ReadUInt16(); byte module = message.ReadByte();
        if (module != byte.MaxValue && module >= (byte)VehicleModuleId.Count ||
            Entity.FindEntityByID(id) is not Item kit || kit.Removed || !kit.HasTag(RepairPartsTag)) return;
        if (kit.GetComponent<VostokVehicleRepairPartsComponent>() is { } parts)
            parts.PreferredModule = module == byte.MaxValue ? -1 : module;
    }
#endif
}
