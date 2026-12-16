using System;
using Barotrauma;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleThermalSpec
{
    internal readonly float Ambient, EngineCapacity, BarrelCapacity, EngineHeatWatts, FireHeatWatts;
    internal readonly float EngineCooling, BarrelCooling, WaterCoolingMultiplier, ShotHeatFraction;
    internal VehicleThermalSpec(ContentXElement source)
    {
        Ambient = Read(source, "ambienttemperaturec", 10f, -50f, 60f);
        EngineCapacity = Read(source, "engineheatcapacity", 500000f, 1000f, 10000000f);
        BarrelCapacity = Read(source, "barrelheatcapacity", 100000f, 1000f, 10000000f);
        EngineHeatWatts = Read(source, "engineheatwatts", 120000f, 0f, 5000000f);
        FireHeatWatts = Read(source, "fireheatwatts", 250000f, 0f, 5000000f);
        EngineCooling = Read(source, "enginecoolingwattsperkelvin", 1200f, 1f, 100000f);
        BarrelCooling = Read(source, "barrelcoolingwattsperkelvin", 150f, 1f, 100000f);
        WaterCoolingMultiplier = Read(source, "watercoolingmultiplier", 6f, 1f, 100f);
        ShotHeatFraction = Read(source, "shotheatfraction", .025f, 0f, .5f);
    }
    private static float Read(ContentXElement source, string name, float fallback, float low, float high)
    {
        float value = source.GetAttributeFloat(name, fallback);
        return float.IsFinite(value) && value >= low && value <= high ? value : fallback;
    }
}

internal static class VehicleThermalModel
{
    internal static float Advance(float temperatureC, float ambientC, float heatWatts,
        float capacityJoulesPerKelvin, float coolingWattsPerKelvin, float deltaTime) =>
        Core.HeatBalance.Advance(temperatureC, ambientC, heatWatts, capacityJoulesPerKelvin, coolingWattsPerKelvin, deltaTime);

    internal static ushort Pack(float temperatureC)
        => (ushort)Math.Clamp((int)MathF.Round((float.IsFinite(temperatureC) ? temperatureC + 100f : 110f) * 10f), 0, 11000);
    internal static float Unpack(ushort packed) => packed * .1f - 100f;
}
