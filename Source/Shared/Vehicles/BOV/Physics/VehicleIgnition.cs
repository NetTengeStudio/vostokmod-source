using System;
using Barotrauma;

namespace Vostok.Vehicles.Physics;

internal enum VehicleIgnitionState : byte { Off, Starting, Running }

internal sealed class VehicleIgnition
{
    private float StartSeconds = 1.8f;
    private float remaining;
    private bool movementIntent;
    internal void Configure(float seconds)
    {
        StartSeconds = seconds;
        if (State == VehicleIgnitionState.Starting) remaining = seconds;
    }
    internal bool MovementIntent(bool held)
    { bool edge = held && !movementIntent; movementIntent = held; return edge; }
    internal VehicleIgnitionState State { get; private set; }
    internal bool Requested
    {
        get => State != VehicleIgnitionState.Off;
        set
        {
            if (value == Requested) return;
            State = value ? VehicleIgnitionState.Starting : VehicleIgnitionState.Off;
            remaining = value ? StartSeconds : 0;
        }
    }
    internal void Remote(VehicleIgnitionState state) { State = state; remaining = 0; }
    internal bool Advance(VostokVehicleComponent component, bool hasFuel, float engineOutput, float dt)
    {
        if (!Requested) return false;
        if (!hasFuel || engineOutput <= 0 || component.Burning ||
            State == VehicleIgnitionState.Starting && component.Modules.Health(VehicleModuleId.Electrical) <= .08f)
        { Requested = false; return false; }
        if (State == VehicleIgnitionState.Starting && float.IsFinite(dt) && dt > 0)
        {
            remaining = MathF.Max(0, remaining - dt);
            if (remaining == 0) State = VehicleIgnitionState.Running;
        }
        return State == VehicleIgnitionState.Running;
    }
    internal static bool Command(Character driver, Item vehicle, bool start)
    {
        if (GameMain.NetworkMember?.IsClient == true ||
            driver is not { Removed: false, IsDead: false, IsIncapacitated: false, CanInteract: true } ||
            vehicle is not { Removed: false, Condition: > 0 } || VostokVehicleRiderComponent.Occupant(vehicle, 0) != driver ||
            vehicle.GetComponent<VostokVehicleComponent>() is not { } component) return false;
        if (start && (vehicle.GetComponent<VostokVehicleFuelComponent>() is { HasFuel: false } || component.Burning ||
            component.Modules.Health(VehicleModuleId.Engine) <= .08f ||
            component.Modules.Health(VehicleModuleId.Electrical) <= .08f)) return false;
        component.IgnitionOn = start;
        return true;
    }
}
