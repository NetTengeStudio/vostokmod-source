using Vostok.Core;
using Barotrauma;
using Barotrauma.Networking;

namespace Vostok.Vehicles.Input;

internal static class VehicleTurretInputChannel
{
    private const string NetworkId = "vostok.vehicles.turret.v1";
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
        if (!active || !VehicleConfigChannel.IsVerified(client) || message.BitPosition < 0 || message.LengthBits - message.BitPosition != 32) { return; }
        uint packed = message.ReadUInt32();
        ushort itemId = (ushort)packed;
        byte sequence = (byte)(packed >> 16);
        sbyte aim = unchecked((sbyte)(packed >> 24));
        if (itemId == 0 || aim == sbyte.MinValue) { return; }
        Plugin.AcceptTurretAim(client, itemId, sequence, aim);
    }
#else
    private static void ReceiveDummy(IReadMessage message) { }

    internal static void Send(ushort itemId, byte sequence, sbyte aim)
    {
        if (!active || !VehicleConfigChannel.IsReady || itemId == 0 || !VostokNet.IsClientConnected) { return; }
        uint packed = itemId | ((uint)sequence << 16) | ((uint)(byte)aim << 24);
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt32(packed);
        VostokNet.SendFrame(NetworkId, message, DeliveryMethod.Unreliable);
    }
#endif
}
