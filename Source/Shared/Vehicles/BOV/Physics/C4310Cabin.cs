using System;
using Barotrauma;
using Vostok.Thermal;
using Vostok.Weather;

namespace Vostok.Vehicles.Physics;

internal enum C4310Switch : byte { Heater, Parking, Lights, Horn }

// One moving thermal volume per component. The seated roster is the spatial boundary.
// The diesel's thermal balance pays the heat exchanger's actual power draw.
internal sealed class C4310Cabin
{
    private readonly float watts, capacity, target, leakage, doorLoss;
    internal readonly VostokVehicleRiderComponent[] Stations = new VostokVehicleRiderComponent[10];
    internal bool Requested, Parking, Lights = true;
    internal int SavedDoors;
    internal float Temperature = -150f;
    internal bool Fan { get; private set; }
    internal bool Lit { get; private set; }
    internal bool Ready => Temperature >= -100f;
    private double hornUntil;
    private float aperture, outside, ambientTimer;
    private double bodyJoules;
    private bool awaitingWeather;
    internal float DashboardLight => Fan ? .55f + .45f * Math.Clamp((Temperature + 20) / 42, 0, 1) : Lit ? .28f : 0;
    internal bool Honking => Timing.TotalTime < hornUntil;
    internal byte Flags => (byte)((Requested ? 1 : 0) | (Fan ? 2 : 0) | (Parking ? 4 : 0) |
        (Lights ? 8 : 0) | (Lit ? 16 : 0) | (Honking ? 32 : 0));

    internal C4310Cabin(ContentXElement element)
    {
        float Read(string name, float fallback, float low, float high)
        {
            float v = element.GetAttributeFloat(name, fallback);
            return float.IsFinite(v) ? Math.Clamp(v, low, high) : fallback;
        }
        watts = Read("cabheaterwatts", 6500, 100, 12000);
        capacity = Read("cabcapacity", 11000, 4000, 80000);
        target = Read("cabtarget", 24, 15, 30);
        leakage = Read("cabloss", 64, 15, 250);
        doorLoss = Read("cabdoorloss", 620, 250, 1500);
    }

    internal bool Command(VostokVehicleComponent truck, Character actor, C4310Switch control, bool enabled)
    {
        if (!VehicleFleetStore.IsAuthoritative || actor is not { CanInteract: true, IsIncapacitated: false, Stun: <= 0, IsRagdolled: false } ||
            !VostokVehicleRiderComponent.TryGetSeat(actor, out Item item, out int seat) || item != truck.Item || item.Condition <= 0 ||
            seat > (control == C4310Switch.Heater ? 1 : 0)) return false;
        switch (control)
        {
            case C4310Switch.Heater: Requested = enabled; break;
            case C4310Switch.Parking:
                Parking = enabled;
                truck.Steering.CancelAutomatic();
                if (item.body?.FarseerBody is { } body) body.Awake = true;
                break;
            case C4310Switch.Lights: Lights = enabled; break;
            case C4310Switch.Horn:
                if (!enabled || truck.Modules.Health(VehicleModuleId.Electrical) <= .08f ||
                    truck.Burning || item.InWater || truck.Ignition.State != VehicleIgnitionState.Running || Honking) return false;
                hornUntil = Timing.TotalTime + .56;
                break;
            default: return false;
        }
        return true;
    }

    internal float Ambient(VostokVehicleComponent truck)
    {
        if (ambientTimer <= 0)
        {
            ambientTimer = .25f;
            bool synchronized = WeatherService.Active && WeatherService.Synchronized;
            float air = synchronized
                ? ThermalMap.AirAt(truck.Item.WorldPosition) : truck.ThermalSpec.Ambient;
            outside = float.IsFinite(air) ? Math.Clamp(air, -100, 100) : truck.ThermalSpec.Ambient;
            if (!Ready || awaitingWeather && synchronized)
            {
                float initial = truck.ThermalSpec.Ambient;
                awaitingWeather = !synchronized;
                Temperature = Math.Clamp(outside + (Ready ? Temperature - initial : 0), -100, 100);
                if (MathF.Abs(truck.EngineTemperatureC - initial) < .02f) truck.EngineTemperatureC = outside;
            }
        }
        return outside;
    }

    internal float Step(VostokVehicleComponent truck, float air, bool running, bool fire, float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0) return 0;
        ambientTimer -= dt;
        bool power = truck.Item is { Removed: false, Condition: > 0, InWater: false, body.Enabled: true } &&
            !fire && running && truck.Modules.Health(VehicleModuleId.Electrical) > .08f;
        Fan = power && Requested;
        Lit = power && Lights;
        if (!power || Honking && VostokVehicleRiderComponent.Occupant(truck.Item, 0) == null) hornUntil = 0;
        var doors = truck.Interaction.Hatches;
        float opening = doors == null ? 0 : doors.Opening(0) + doors.Opening(1);
        aperture = Math.Clamp(opening + 1f - truck.Modules.Health(VehicleModuleId.Hatch), 0, 2);
        float conductance = leakage + doorLoss * aperture;
        if (truck.Item.InWater || truck.Item.Condition <= 0) conductance += doorLoss * 2;
        float flow = Fan ? Math.Clamp((truck.EngineTemperatureC - Temperature) * 240f, 0, watts) : 0;
        flow *= Math.Clamp((target - Temperature) / 2f, 0, 1);
        Temperature += (float)(bodyJoules / capacity);
        bodyJoules = 0;
        Temperature = Math.Clamp(VehicleThermalModel.Advance(Temperature, air, flow, capacity, conductance, dt), -100, 100);
        return flow;
    }

    internal static C4310Cabin OccupiedBy(Character c) =>
        VostokVehicleRiderComponent.TryGetSeat(c, out Item vehicle, out int seat) && seat < 2 && vehicle.Condition > 0 &&
        vehicle.GetComponent<VostokVehicleComponent>()?.Interaction.Cabin is { Ready: true } cab ? cab : null;

    internal void Apply(ref ThermalEnvironment e)
    {
        float draft = Math.Clamp(aperture * .7f, 0, 1);
        e.Air = Math.Clamp(Temperature, ThermalLimits.MinimumAmbient, ThermalLimits.MaximumAmbient);
        e.Radiant = e.Air;
        e.Wind = Math.Clamp((Fan ? .32f : .07f) + e.Wind * draft, 0, 200);
        e.Humidity = .45f + (e.Humidity - .45f) * draft;
        e.Activity = MathF.Min(1, e.Activity);
        e.Irradiance = default;
    }

    internal void AddBodyHeat(double heat, float seconds)
    {
        if (double.IsFinite(heat)) bodyJoules += Math.Clamp(heat, -600, 600) * seconds;
    }
#if CLIENT
    private float targetTemperature;
    private double expires;
    internal void Receive(byte flags, float temperature)
    {
        Requested = (flags & 1) != 0;
        Fan = (flags & 2) != 0;
        Parking = (flags & 4) != 0;
        Lights = (flags & 8) != 0;
        Lit = (flags & 16) != 0;
        if ((flags & 32) == 0) hornUntil = 0;
        else if (!Honking) hornUntil = Timing.TotalTime + .56;
        targetTemperature = temperature;
        if (!Ready || Timing.TotalTime >= expires) Temperature = temperature;
        expires = Timing.TotalTime + 4;
    }
    internal void Follow(float dt)
    {
        if (Timing.TotalTime >= expires) { Fan = Lit = false; Temperature = -150; return; }
        Temperature += (targetTemperature - Temperature) * (1 - MathF.Exp(-6 * dt));
    }
#endif
}
