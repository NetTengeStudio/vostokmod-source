using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework.Input;

namespace Vostok.Vehicles;

internal static class VehicleInputSampler
{
    internal static bool TrySample(Item item, Controller controller, out sbyte throttle, out byte brake)
        => TrySample(item, controller, out throttle, out brake, out _);

    internal static bool TrySample(Item item, Controller controller, out sbyte throttle, out byte brake, out sbyte steering)
    {
        steering = 0;
        throttle = 0;
        brake = 0;
        Character controlled = Character.Controlled;
        if (controlled is not { IsDead: false, Removed: false } || item is not { Removed: false } || controller?.User != controlled)
        {
            return false;
        }
        if (VehicleUiInput.KeyboardBlocked) { brake = byte.MaxValue; return true; }
        if (controlled.SelectedItem != item)
        {
            controlled.SelectedItem = item;
        }
        if (Vostok.Diagnostics.InEngineDiagHost.TryGetVehicleDriveOverride(item.ID, out sbyte diagThrottle, out byte diagBrake, out sbyte diagSteering))
        {
            throttle = diagThrottle;
            brake = diagBrake;
            steering = diagSteering;
            return true;
        }

        sbyte dirSign = item.body?.Dir < 0f ? (sbyte)-1 : (sbyte)1;
        int rawThrottle = 0;
        bool forward = PlayerInput.KeyDown(InputType.Up) || VehicleClientSettings.Forward.IsDown();
        bool reverse = PlayerInput.KeyDown(InputType.Down) || VehicleClientSettings.Reverse.IsDown();
        bool left = PlayerInput.KeyDown(InputType.Left), right = PlayerInput.KeyDown(InputType.Right);
        if (!VehicleClientSettings.SimulationControls && (left || right))
        { rawThrottle = (left ? dirSign : 0) - (right ? dirSign : 0); }
        else if (forward)
        { rawThrottle = reverse ? 0 : 1; }
        else
        {
            if (left) rawThrottle += dirSign;
            if (right) rawThrottle -= dirSign;
            if (reverse) rawThrottle -= 1;
        }

        if (VehicleClientSettings.SimulationControls && item.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled != null)
        {
            rawThrottle = (forward ? 1 : 0) - (reverse ? 1 : 0);
            steering = (sbyte)((right ? 1 : 0) - (left ? 1 : 0));
        }
        throttle = (sbyte)Math.Clamp(rawThrottle, -1, 1);

        if (VehicleClientSettings.TurnAround.IsDown()) { steering = 2; throttle = 0; }
        if (VehicleClientSettings.Brake.IsDown()) { brake = byte.MaxValue; }
        return true;
    }
}
