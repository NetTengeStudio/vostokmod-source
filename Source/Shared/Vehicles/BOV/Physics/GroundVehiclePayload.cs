using System;
using System.Collections.Generic;
using Barotrauma;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class GroundVehiclePayload
{
    private readonly VehicleBodyDefinition definition;
    private readonly HashSet<Item> visited = new(64);
    private readonly List<Inventory> inventories = new(16);
    private readonly VostokVehicleCargoComponent cargo;
    private readonly VostokVehicleFuelComponent fuel;
    private float scale, direction, emptyInertia;
    private Vector2 emptyCenter;
    internal float EmptyMass => definition.MassKg;
    internal Vector2 EmptyCenter => emptyCenter;

    internal GroundVehiclePayload(Item item, VehicleBodyDefinition definition)
    {
        this.definition = definition;
        cargo = item.GetComponent<VostokVehicleCargoComponent>(); fuel = item.GetComponent<VostokVehicleFuelComponent>();
    }

    internal void Update(Item vehicle, ref HotVehicleStepState hot)
    {
        float currentScale = ConvertUnits.ToSimUnits(vehicle.Scale), currentDirection = vehicle.body.Dir < 0 ? -1 : 1;
        if (scale != currentScale || direction != currentDirection)
        {
            scale = currentScale; direction = currentDirection;
            if (!VehicleMassProperties.Calculate(definition.Fixtures, definition.MassKg, scale, direction, out emptyCenter, out emptyInertia))
                throw new InvalidOperationException("Invalid ground vehicle mass geometry.");
        }
        PlanarMass mass = new(definition.MassKg, emptyCenter, emptyInertia);
        visited.Clear();
        Vector2 cargoPoint = hot.Spec.Geometry.CargoCenter;
        cargoPoint *= new Vector2(scale * direction, scale);
        if (cargo?.Inventory != null) AddInventory(cargo.Inventory, cargoPoint, ref mass);
        VehicleGeometry geometry = hot.Spec.Geometry;
        for (int seat = 0; seat < geometry.SeatCount; seat++)
        {
            Character occupant = VostokVehicleRiderComponent.Occupant(vehicle, seat);
            if (occupant is not { Removed: false }) continue;
            Vector3 seating = geometry.Seats[seat].Seating;
            Vector2 point = new(seating.X * scale * direction, seating.Y * scale);
            mass.Add(occupant.Mass, point);
            if (occupant.Inventory != null) AddInventory(occupant.Inventory, point, ref mass);
        }
        if (fuel != null)
        {
            Vector2 point = default;
            for (int i = 0; i < definition.Zones.Length; i++)
                if (definition.Zones[i].Module == VehicleModuleId.FuelTank)
                { point = -new Vector2(definition.Zones[i].Bounds.Center.X * scale * direction, definition.Zones[i].Bounds.Center.Y * scale); break; }
            float capacity = float.IsFinite(fuel.Capacity) ? MathF.Max(1, fuel.Capacity) : 1;
            float remaining = float.IsFinite(fuel.Fuel) ? Math.Clamp(fuel.Fuel, 0, capacity) : 0;
            mass.Add((remaining - capacity) * hot.Spec.Wheeled.FuelDensity, point);
        }
        if (!mass.Resolve(out float kilograms, out Vector2 center, out float inertia))
            throw new InvalidOperationException("Invalid ground vehicle payload mass properties.");
        hot.OriginalMass = kilograms; hot.OriginalLocalCenter = center; hot.OriginalInertia = inertia;
        hot.Drive.WheeledEmptyMass = definition.MassKg;
        hot.Drive.WheeledEmptyCenter = emptyCenter;
    }

    private void AddInventory(Inventory inventory, Vector2 point, ref PlanarMass mass)
    {
        inventories.Clear(); inventories.Add(inventory);
        for (int cursor = 0; cursor < inventories.Count; cursor++)
        {
            Inventory current = inventories[cursor];
            for (int slot = 0; slot < current.Capacity; slot++)
            {
                if (current.GetItemsAt(slot) is not IReadOnlyList<Item> stack)
                    throw new InvalidOperationException("Inventory.GetItemsAt no longer exposes the installed engine's slot list.");
                for (int i = 0; i < stack.Count; i++)
                {
                    Item item = stack[i];
                    if (item is not { Removed: false } || !visited.Add(item)) continue;
                    if (item.body?.Mass is > 0 and var kilograms) mass.Add(kilograms, point);
                    foreach (Inventory child in item.OwnInventories) inventories.Add(child);
                }
            }
        }
    }
}
