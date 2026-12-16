using System;
using Barotrauma;
using Vostok.Vehicles.Rotorcraft;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class RotorcraftWreckSystem
{
    private const float FuelDensity = .8f;

    internal static bool Step(Item vehicle, VostokVehicleComponent tracked, VehicleModuleState modules, VostokVehicleFuelComponent fuel, float dt)
    {
        RotorcraftRuntime runtime = tracked.Rotor;
        Span<int> detonated = stackalloc int[AircraftStores.MaximumStations];
        bool ruptured = modules.ResolvePerformance().Fire || modules.Health(VehicleModuleId.SecondEngine) < .2f;
        bool ignition = ruptured && tracked.EngineTemperatureC >= runtime.Spec.Wreck.AutoIgnitionTemperature;
        bool allowed = !tracked.FireSuppressed && !vehicle.InWater;
        float fuelKg = fuel?.HasFuel == true ? fuel.Fuel * FuelDensity : 0f;
        RotorcraftWreckReport report = RotorcraftWreck.Step(runtime.Spec.Wreck, ref runtime.Wreck, runtime.Spec.Stores, runtime.Stores,
            fuelKg, ignition, allowed, tracked.ThermalSpec.Ambient, dt, detonated);
        if (report.FuelUsedKg > 0f) fuel.Fuel = MathF.Max(0f, fuel.Fuel - report.FuelUsedKg / FuelDensity);
        if (report.Burning && vehicle.Condition > 0f) vehicle.Condition = MathF.Max(0f, vehicle.Condition - vehicle.MaxCondition * .0025f * dt);
        for (int i = 0; i < report.Detonations; i++)
        {
            ref readonly StoreStation station = ref runtime.Spec.Stores.Stations[detonated[i]];
            if (!VehicleProjectileCatalog.TryGetForPrefab(station.Type.Ammunition, out VehicleProjectileSpec ammunition))
                throw new InvalidOperationException("A destroyed store has no ammunition definition: " + station.Type.Ammunition);
            Vector3 r = runtime.WorldOffset(station.Centre);
            Vector2 world = FarseerPhysics.ConvertUnits.ToDisplayUnits(vehicle.body.FarseerBody.WorldCenter + new Vector2(r.X, r.Y) +
                (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
            VehicleBlastField.Burst(world, ammunition.BlastMassKg, MathF.Max(0f, ammunition.MassKg - ammunition.ExplosiveMassKg),
                false, null, (uint)vehicle.ID * 2654435761u ^ (uint)(detonated[i] * 31 + runtime.Stores.Rounds[detonated[i]]) | 1u);
            VehicleBlastStun.Apply(world, ammunition.ExplosionRadiusDisplay * 4f, .5f);
            VehicleImpactChannel.Emit(vehicle.ID, world, VehicleCosmeticEventKind.AmmunitionDetonation, 0,
                (byte)Math.Clamp((int)(ammunition.ExplosiveMassKg * 20f), 1, 255));
            modules.ApplyDamage(VehicleModuleId.Stores, .1f);
            runtime.Revision++;
        }
        return report.Burning;
    }
}
