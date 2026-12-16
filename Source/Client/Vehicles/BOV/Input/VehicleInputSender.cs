using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;

namespace Vostok.Vehicles;

internal struct VehicleInputSender
{
    private OwnedSequence8 sequence;
    private sbyte lastThrottle, lastSteering;
    private byte lastBrake;
    private float sendTimer;
    private bool wasDriving;

    internal void Update(Item item, Controller controller, float deltaTime, bool driving, sbyte throttle, byte brake, sbyte steering = 0)
    {
        if (GameMain.NetworkMember == null) { return; }
        if (!driving)
        {
            if (wasDriving && item != null)
            {
                VehicleInputPacket release = new(item.ID, sequence.Next(item.ID, controller?.User?.ID ?? 0), 0, true, 0);
                VehicleInputChannel.Send(in release, true);
            }
            wasDriving = false; sendTimer = 0; lastThrottle = 0; lastBrake = 1; lastSteering = 0;
            return;
        }
        sendTimer -= deltaTime;
        bool begin = !wasDriving;
        bool transition = begin || throttle != lastThrottle || brake != lastBrake || steering != lastSteering;
        if (sendTimer > 0f && !transition) { return; }
        VehicleInputPacket packet = new(item.ID, sequence.Next(item.ID, controller?.User?.ID ?? 0),
            (sbyte)(throttle * 63), brake != 0, steering);
        if (!VehicleInputChannel.Send(in packet, transition)) return;
        sendTimer = 1f / 30f;
        lastThrottle = throttle; lastSteering = steering;
        lastBrake = brake;
        wasDriving = driving;
    }
}
