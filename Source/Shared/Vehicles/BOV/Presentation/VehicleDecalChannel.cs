using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static class VehicleDecalChannel
{
    private const string NetworkId = "vostok.vehicles.decals.v2";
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
#if SERVER
    private static void Ignore(IReadMessage msg, Client client) { }
    private const int Recipients = 64;
    private static readonly Client[] Known = new Client[Recipients];
    private static readonly Core.SlotMask[] KnownSlots = new Core.SlotMask[Recipients];
    private static uint[] SentRevision = new uint[Core.VehicleStore.InitialCapacity];
    private static ushort[] SentItem = new ushort[Core.VehicleStore.InitialCapacity];

    private static int Recipient(Client client)
    {
        int empty = -1;
        for (int r = 0; r < Recipients; r++)
        {
            if (ReferenceEquals(Known[r], client)) return r;
            if (empty < 0 && (Known[r] == null || !Connected(Known[r]))) empty = r;
        }
        if (empty < 0) return -1;
        Known[empty] = client; KnownSlots[empty] = new Core.SlotMask();
        return empty;
    }

    private static bool Connected(Client client)
    {
        var clients = GameMain.Server.ConnectedClients;
        for (int i = 0; i < clients.Count; i++) if (ReferenceEquals(clients[i], client)) return true;
        return false;
    }

    internal static void SendBaseline(VehicleFleet fleet)
    {
        if (!active || GameMain.Server == null) return;
        Core.VehicleStorage.Ensure(ref SentRevision, fleet.SlotCount); Core.VehicleStorage.Ensure(ref SentItem, fleet.SlotCount);
        for (int i = 0; i < fleet.SlotCount; i++)
        {
            Item item = fleet.ItemAt(i);
            if (item is not { Removed: false } || item.GetComponent<VostokVehicleComponent>() is not { } tracked) continue;
            bool changed = SentItem[i] != item.ID || SentRevision[i] != tracked.Decals.Revision;
            if (changed) { SentItem[i] = item.ID; SentRevision[i] = tracked.Decals.Revision; for (int r = 0; r < Recipients; r++) KnownSlots[r]?.Remove(i); }
            ulong watermark = VehicleImpactChannel.EventClock;
            byte[] state = null;
            var clients = GameMain.Server.ConnectedClients;
            for (int c = 0; c < clients.Count; c++)
            {
                Client client = clients[c];
                if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client) ||
                    Input.VehicleViewChannel.InterestDistanceSquared(client, item.WorldPosition) > 196000000) continue;
                int recipient = Recipient(client);
                if (recipient >= 0 && KnownSlots[recipient].Contains(i)) continue;
                if (recipient >= 0) KnownSlots[recipient].Add(i);
                state ??= Convert.FromHexString(tracked.Decals.Save()[3..]);
                IWriteMessage msg = VostokNet.StartFrame();
                msg.WriteUInt16(item.ID); msg.WriteUInt64(watermark); msg.WriteUInt16((ushort)state.Length);
                msg.WriteBytes(state, 0, state.Length);
                VostokNet.SendFrame(NetworkId, msg, client.Connection);
            }
        }
    }
#else
    private static void Receive(IReadMessage msg)
    {
        if (!active || !VehicleConfigChannel.IsReady || msg.BitPosition < 0 ||
            msg.LengthBits - msg.BitPosition < 96 ||
            msg.LengthBits - msg.BitPosition > 96 + VehicleDamageDecalState.MaximumRecordBytes * 8) return;
        ushort id = msg.ReadUInt16();
        ulong watermark = msg.ReadUInt64(); int length = msg.ReadUInt16();
        if (length > VehicleDamageDecalState.MaximumRecordBytes || length % VehicleDamageDecalState.RecordBytes != 0 ||
            msg.LengthBits - msg.BitPosition != length * 8 ||
            Entity.FindEntityByID(id) is not Item item || item.Removed || !item.HasTag(Plugin.VehicleTagId)) return;
        byte[] saved = new byte[length];
        for (int i = 0; i < length; i++) saved[i] = msg.ReadByte();
        item.GetComponent<VostokVehicleComponent>()?.Decals.RestoreAuthoritative("v3:" + Convert.ToHexString(saved), watermark);
    }
#endif
}
