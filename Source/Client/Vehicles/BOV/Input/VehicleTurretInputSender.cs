using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;

namespace Vostok.Vehicles;

internal struct VehicleTurretInputSender
{
    private OwnedSequence8 sequence;
    private sbyte previousAim;
    private float timer;
    private bool wasAiming;

    internal void Update(Item item, Controller controller, float deltaTime)
    {
        bool aiming = VehicleTurretAim.TrySample(item, controller, out sbyte aim);
        if (!aiming)
        {
            wasAiming = false;
            timer = 0f;
            return;
        }

        if (GameMain.NetworkMember == null)
        {
            wasAiming   = aiming;
            previousAim = aim;
            Plugin.AcceptLocalTurretAim(item, aim);
            return;
        }

        timer -= deltaTime;
        if (timer > 0f && aim == previousAim && aiming == wasAiming) { return; }
        timer       = 0.1f;
        previousAim = aim;
        wasAiming   = aiming;
        byte nextSequence = sequence.Next(item.ID, controller?.User?.ID ?? 0);
        VehicleTurretInputChannel.Send(item.ID, nextSequence, aim);
    }
}
