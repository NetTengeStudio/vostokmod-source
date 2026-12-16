using Vostok.Core;
using Barotrauma;
using Barotrauma.Networking;

namespace Vostok.Vehicles.Input;

internal interface IVehicleInputSink
{
#if SERVER
    bool AcceptInput(Client client, in VehicleInputPacket packet);
#endif
}

internal static class VehicleInputChannel
{
    private const string NetworkId = "vostok.vehicles.input.v4";
    private static bool active;
#if SERVER
    private static IVehicleInputSink sink;
#endif

    internal static void Initialize(IVehicleInputSink inputSink)
    {
        active = true;
#if SERVER
        sink = inputSink;
        VostokNet.ReceiveFrame(NetworkId, Receive);
#else
        VostokNet.ReceiveFrame(NetworkId, ReceiveDummy);
#endif
    }

    internal static void Dispose()
    {
        active = false;
#if SERVER
        sink = null;
#endif
    }

#if SERVER
    private static void Receive(IReadMessage message, Client client)
    {
        if (active && sink != null && VehicleConfigChannel.IsVerified(client) && VehicleInputPacket.TryRead(message, out VehicleInputPacket packet))
        {
            sink.AcceptInput(client, in packet);
        }
    }
#else
    private static void ReceiveDummy(IReadMessage message) { }

    internal static bool Send(in VehicleInputPacket packet, bool reliable = false)
    {
        if (!active || !VehicleConfigChannel.IsReady || !VostokNet.IsClientConnected) { return false; }
        IWriteMessage message = VostokNet.StartFrame();
        packet.Write(message);
        VostokNet.SendFrame(NetworkId, message, reliable ? DeliveryMethod.Reliable : DeliveryMethod.Unreliable);
        return true;
    }
#endif
}
