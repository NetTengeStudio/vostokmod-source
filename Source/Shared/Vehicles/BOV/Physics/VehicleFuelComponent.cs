using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleFuelComponent : ItemComponent
{
    public VostokVehicleFuelComponent(Item item, ContentXElement element) : base(item, element) { name = "VehicleFuelComponent"; }

    [Serialize(705f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true),
     Editable(MinValueFloat = 0f, MaxValueFloat = 5000f)]
    public float Fuel { get => (float)litres; set => litres = float.IsFinite(value) ? Math.Max(0, value) : 0; }
    private double litres;

    [Serialize(705f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true),
     Editable(MinValueFloat = 1f, MaxValueFloat = 5000f)]
    public float Capacity { get; set; }

    internal float Fraction
    {
        get
        {
            float capacity = float.IsFinite(Capacity) ? MathF.Max(Capacity, 1f) : 1f;
            float fuel = float.IsFinite(Fuel) ? Math.Clamp(Fuel, 0f, capacity) : 0f;
            return fuel / capacity;
        }
    }

    internal bool HasFuel => float.IsFinite(Fuel) && Fuel > 0f;

    internal void Advance(bool engineRunning, float throttle, float leakUnitsPerSecond, float deltaTime)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        litres = VehicleFuelModel.AdvanceLitres(litres, Capacity, engineRunning, throttle, leakUnitsPerSecond,
            deltaTime, geometry.FullLoadFuelUse, geometry.IdleFuelUse);
    }

    internal void Burn(float litresPerSecond, float leakLitresPerSecond, float deltaTime)
    {
        if (!(deltaTime > 0f) || !float.IsFinite(deltaTime) || !float.IsFinite(litresPerSecond) || !float.IsFinite(leakLitresPerSecond)) return;
        double capacity = float.IsFinite(Capacity) ? Math.Max(1, Capacity) : 1;
        litres = Math.Max(0, Math.Min(litres, capacity) - (MathF.Max(0f, litresPerSecond) + MathF.Max(0f, leakLitresPerSecond)) * (double)deltaTime);
    }
}
