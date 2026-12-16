using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Rotorcraft;

internal sealed class RotorcraftWreckSpec
{
    internal readonly float FuelBurnKgPerSecond, FlameTemperature, CookoffTemperature, StoreHeatingSeconds, CookoffInterval, FireRadius, AutoIgnitionTemperature, IgnitionEnergy;

    internal RotorcraftWreckSpec(XElement e)
    {
        AutoIgnitionTemperature = VehicleModelData.Number(e, "autoIgnitionTemperatureC", 100f, 800f);
        IgnitionEnergy = VehicleModelData.Number(e, "ignitionEnergyJoules", 1f, 1000000f);
        FuelBurnKgPerSecond = VehicleModelData.Number(e, "fuelBurnKgPerSecond", .01f, 100f);
        FireRadius = VehicleModelData.Number(e, "fireRadiusMetres", .1f, 20f);
        FlameTemperature = VehicleModelData.Number(e, "flameTemperatureC", 200f, 1600f);
        CookoffTemperature = VehicleModelData.Number(e, "cookoffTemperatureC", 80f, 500f);
        StoreHeatingSeconds = VehicleModelData.Number(e, "storeHeatingSeconds", .1f, 300f);
        CookoffInterval = VehicleModelData.Number(e, "cookoffIntervalSeconds", .05f, 30f);
        if (FlameTemperature <= CookoffTemperature) throw new InvalidDataException("A store fire must be hotter than its cookoff threshold");
    }
}

[InlineArray(AircraftStores.MaximumStations)]
internal struct StoreHeat { private float value; }

internal struct RotorcraftWreckState
{
    internal StoreHeat Temperature, Timer;
    internal bool FuelBurning, Initialized, IgnitionPending;

}

internal readonly struct RotorcraftWreckReport(float fuelKg, int detonations, bool burning)
{
    internal readonly float FuelUsedKg = fuelKg;
    internal readonly int Detonations = detonations;
    internal readonly bool Burning = burning;
}

internal static class RotorcraftWreck
{
    internal static void ObserveHeat(RotorcraftWreckSpec spec, ref RotorcraftWreckState state, float joules)
    {
        if (float.IsFinite(joules) && joules >= spec.IgnitionEnergy) state.IgnitionPending = true;
    }
    internal static RotorcraftWreckReport Step(RotorcraftWreckSpec spec, ref RotorcraftWreckState state, StoresSpec stores,
        AircraftStoresState ammunition, float fuelKg, bool ignition, bool allowed, float ambient, float dt, Span<int> detonated)
    {
        if (!(dt > 0f) || !float.IsFinite(dt) || !float.IsFinite(fuelKg) || !float.IsFinite(ambient)) return default;
        if (!state.Initialized)
        {
            for (int i = 0; i < AircraftStores.MaximumStations; i++) state.Temperature[i] = ambient;
            state.Initialized = true;
        }
        state.FuelBurning = allowed && fuelKg > 0f && (state.FuelBurning || ignition || state.IgnitionPending);
        state.IgnitionPending = false;
        float consumed = state.FuelBurning ? MathF.Min(fuelKg, spec.FuelBurnKgPerSecond * dt) : 0f;
        float target = state.FuelBurning ? spec.FlameTemperature : ambient;
        float follow = 1f - MathF.Exp(-dt / spec.StoreHeatingSeconds);
        int count = 0;
        for (int i = 0; i < stores.Stations.Length; i++)
        {
            ref readonly StoreStation station = ref stores.Stations[i];
            if (!station.Loaded) continue;
            float distance = station.Centre.Length();
            float local = ambient + (target - ambient) / (1f + distance * distance / (spec.FireRadius * spec.FireRadius));
            state.Temperature[i] += (local - state.Temperature[i]) * follow;
            state.Timer[i] -= dt;
            if (ammunition.Rounds[i] == 0 || state.Temperature[i] < spec.CookoffTemperature)
            { state.Timer[i] = MathF.Max(0f, state.Timer[i]); continue; }
            if (state.Timer[i] > 0f || count == detonated.Length) continue;
            ammunition.Rounds[i]--;
            detonated[count++] = i;
            state.Timer[i] += spec.CookoffInterval;
        }
        if (consumed >= fuelKg) state.FuelBurning = false;
        return new RotorcraftWreckReport(consumed, count, consumed > 0f);
    }
}
