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
    public float Fuel { get; set; }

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
        Fuel = VehicleFuelModel.Advance(Fuel, Capacity, engineRunning, throttle, leakUnitsPerSecond,
            deltaTime, geometry.FullLoadFuelUse, geometry.IdleFuelUse);
    }

    internal void Burn(float litresPerSecond, float leakLitresPerSecond, float deltaTime)
    {
        if (!(deltaTime > 0f) || !float.IsFinite(litresPerSecond) || !float.IsFinite(leakLitresPerSecond)) return;
        Fuel = Math.Clamp(Fuel - (MathF.Max(0f, litresPerSecond) + MathF.Max(0f, leakLitresPerSecond)) * deltaTime, 0f, MathF.Max(1f, Capacity));
    }
}
