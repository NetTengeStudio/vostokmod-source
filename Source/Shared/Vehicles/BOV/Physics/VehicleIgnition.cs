using System;
using Barotrauma;

namespace Vostok.Vehicles.Physics;

internal enum VehicleIgnitionState : byte { Off, Starting, Running }

internal sealed class VehicleIgnition
{
    private float startSeconds = 1.8f;
    private double remaining, retryUntil, remoteUntil;
    private bool movementIntent, miss;
    private uint attempt;
    private Character starter;
    internal bool Manual { get; private set; }
    internal bool Expired => remoteUntil > 0 && Timing.TotalTime >= remoteUntil;
    internal bool Retry => State == VehicleIgnitionState.Off && Timing.TotalTime < retryUntil;
    internal void Configure(float seconds, bool manual = false)
    {
        startSeconds = seconds;
        Manual = manual;
        if (State == VehicleIgnitionState.Starting) remaining = seconds;
    }
    internal bool MovementIntent(bool held)
    { bool edge = held && !movementIntent; movementIntent = held; return edge && !Manual; }
    internal VehicleIgnitionState State { get; private set; }
    internal bool Requested
    {
        get => State != VehicleIgnitionState.Off;
        set
        {
            if (value == Requested) return;
            State = value ? VehicleIgnitionState.Starting : VehicleIgnitionState.Off;
            remaining = value ? startSeconds : 0;
            starter = null;
            miss = false;
            retryUntil = remoteUntil = 0;
#if SERVER
            if (Manual) VehicleIgnitionChannel.Changed();
#endif
        }
    }
    internal void Remote(VehicleIgnitionState state)
    {
        if (state == State && !Expired) return;
        remoteUntil = Manual && state == VehicleIgnitionState.Starting ? Timing.TotalTime + startSeconds * 1.5 + .5 : 0;
        retryUntil = Manual && State == VehicleIgnitionState.Starting && state == VehicleIgnitionState.Off ? Timing.TotalTime + 12 : 0;
        State = state; remaining = 0; starter = null; miss = false;
    }

    private void Crank(Character driver, Item vehicle, VostokVehicleComponent truck)
    {
        float block = truck.EngineTemperatureC;
        float air = WeatherBridge.TryRead(out var weather) ? weather.TemperatureC : truck.ThermalSpec.Ambient;
        float cold = Math.Clamp(-MathF.Min(block, air) / 35f, 0, 1) * Math.Clamp((25f - block) / 20f, 0, 1);
        float health = MathF.Min(truck.Modules.Health(VehicleModuleId.Engine), truck.Modules.Health(VehicleModuleId.Electrical));
        float risk = Retry ? 0 : cold * (.20f + .22f * (1 - health));
        uint seed = Weather.WeatherNoise.Seed(Level.Loaded?.Seed) ^ (uint)vehicle.ID * 2654435761u;
        Requested = true;
        starter = driver;
        miss = Weather.WeatherNoise.Unit(seed ^ ++attempt * 0x9e3779b9u) < risk;
        remaining *= .70 + .55 * cold + .15 * (1 - health);
    }

    internal bool Advance(VostokVehicleComponent component, bool hasFuel, float engineOutput, float dt)
    {
        if (!Requested) return false;
        if (!hasFuel || !(engineOutput > 0) || component.Burning ||
            State == VehicleIgnitionState.Starting && (component.Modules.Health(VehicleModuleId.Electrical) <= .08f ||
            starter != null && (!Driver(starter, component.Item) || component.Modules.Health(VehicleModuleId.Engine) <= .08f)))
        { Requested = false; return false; }
        if (State == VehicleIgnitionState.Starting && float.IsFinite(dt) && dt > 0 && (remaining -= dt) <= 1e-6)
        {
            if (miss) { Requested = false; retryUntil = Timing.TotalTime + 12; return false; }
            starter = null;
            State = VehicleIgnitionState.Running;
#if SERVER
            if (Manual) VehicleIgnitionChannel.Changed();
#endif
        }
        return State == VehicleIgnitionState.Running;
    }

    private static bool Driver(Character driver, Item vehicle) =>
        driver is { Removed: false, IsDead: false, IsIncapacitated: false, CanInteract: true } &&
        vehicle is { Removed: false, Condition: > 0 } && VostokVehicleRiderComponent.Occupant(vehicle, 0) == driver;

    internal static bool Command(Character driver, Item vehicle, bool start)
    {
        if (GameMain.NetworkMember?.IsClient == true || !Driver(driver, vehicle) ||
            vehicle.GetComponent<VostokVehicleComponent>() is not { } component) return false;
        if (start && (vehicle.GetComponent<VostokVehicleFuelComponent>() is { HasFuel: false } || component.Burning ||
            component.Modules.Health(VehicleModuleId.Engine) <= .08f ||
            component.Modules.Health(VehicleModuleId.Electrical) <= .08f)) return false;
        if (start && component.Ignition.Manual && !component.Ignition.Requested) component.Ignition.Crank(driver, vehicle, component);
        else component.IgnitionOn = start;
        return true;
    }
}
