using Vostok.Core;
using Barotrauma;
using Barotrauma.Networking;

namespace Vostok.Vehicles.Input;

internal static class VehicleWeaponChannel
{
    private const string NetworkId = "vostok.vehicles.weapon.v2";
    private static bool active;

    internal static void Initialize()
    {
        active = true;
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, Receive);
#else
        VostokNet.ReceiveFrame(NetworkId, ReceiveDummy);
#endif
    }

    internal static void Dispose() => active = false;

#if SERVER
    private static void Receive(IReadMessage message, Client client)
    {
        if (active && VehicleConfigChannel.IsVerified(client) && VehicleWeaponPacket.TryRead(message, out VehicleWeaponPacket packet))
        {
            Plugin.AcceptWeaponCommand(client, in packet);
        }
    }
#else
    private static void ReceiveDummy(IReadMessage message) { }

    internal static void Send(in VehicleWeaponPacket packet)
    {
        if (!active || !VehicleConfigChannel.IsReady || !VostokNet.IsClientConnected) { return; }
        IWriteMessage message = VostokNet.StartFrame();
        packet.Write(message);
        VostokNet.SendFrame(NetworkId, message);
    }
#endif
}
