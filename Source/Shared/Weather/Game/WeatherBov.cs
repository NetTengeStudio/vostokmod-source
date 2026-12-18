using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Vehicles;
using Vostok.Vehicles.Physics;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

/// <summary>
/// Direct strongly-typed weather/snow integration with Vostok.Vehicles (zero reflection).
/// </summary>
internal static class WeatherBov
{
    private static readonly object owner = new();
    private const float WheelReach = 1f;
    private static readonly Identifier vehicleTag = "vostok_vehicle".ToIdentifier();

    internal static bool ExternalRotor { get; private set; }
    internal static bool RotorWindConcurrent => true;

#if CLIENT
    internal static float EnvironmentGain(out bool muffled)
    {
        muffled = false;
        return WeatherBridge.IsActive ? WeatherBridge.EnvironmentGain(out muffled) : 1f;
    }
#endif

    internal static void Connect()
    {
        if (!WeatherBridge.IsActive) return;
        WeatherBridge.PublishSnow(owner, SnowSample);
        WeatherBridge.PublishSnowDisturb(owner, DisturbSnow);
        WeatherBridge.PublishSnowSupport(owner, SnowContacts.SupportMarker);
        WeatherBridge.PublishSurface(owner, SampleSurface, LoadSurface);
        WeatherBridge.PublishWheelLoad(owner, LoadWheel);
        WeatherBridge.PublishWheelRelease(owner, ReleaseWheel);
        WeatherBridge.PublishBellyLoad(owner, LoadBelly);
        WeatherBridge.PublishWind(owner, LocalWind);
    }

    internal static Vec2 RotorWind(Vec2 point)
    {
        if (!ExternalRotor) return default;
        Vector2 wind = WeatherBridge.RotorAirflowAt(WeatherMap.World(point), 0);
        return new Vec2(wind.X, wind.Y);
    }

    private static Vector2 LocalWind(Vector2 world, ushort excluded)
    {
        Vec2 point = WeatherMap.Local(world);
        float exposure = WeatherService.Grid?.ExposureAt(point.X, point.Y) ?? 1f;
        Vec2 wind = WeatherService.Current.Wind * exposure;
        Vector2 wake = ExternalRotor ? WeatherBridge.RotorAirflowAt(world, excluded) : default;
        return new Vector2(wind.X, wind.Y) + wake;
    }

    internal static bool FillWakeBounds(List<WeatherRect> bounds)
    {
        bounds.Clear();
        if (!ExternalRotor) return false;
        RotorWashField.CopyWakeBounds(RotorWashField.Active, bounds, WeatherMap.Frame, WeatherService.UnitsPerMetre);
        return bounds.Count > 0;
    }

    private static bool SampleSurface(Vector2 world, float reach, float travelX, float radius, out Vector4 geometry, out Vector4 strength, out Vector4 state)
    {
        geometry = strength = state = default;
        if (SnowRuntime.Field is not { } snow || !snow.SampleVehicleSurface(WeatherMap.Local(world), reach, out SnowVehicleSurface sample, travelX, radius))
            return false;
        geometry = new Vector4(sample.Bottom * WeatherService.UnitsPerMetre + WeatherMap.Frame.Y, sample.Top * WeatherService.UnitsPerMetre + WeatherMap.Frame.Y, sample.Density, SnowMaterial.MaxDensity);
        strength = new Vector4(sample.Crush, 3f, sample.Cohesion, sample.Friction);
        state = new Vector4(sample.Modulus, sample.Compaction, SnowTopology.NodeSpacing, sample.AheadDepth);
        return true;
    }

    private static void LoadSurface(Vector2 world, Vector4 patch, Vector4 motion, ushort predictor)
    {
        if (SnowRuntime.Field is not { } snow) return;
        if (WeatherService.Authority)
            SnowContacts.LoadVehicleSurface(snow, WeatherMap.Local(world), patch.X, patch.Y, patch.Z, patch.W, motion.X, motion.Y);
#if CLIENT
        else
            SnowContacts.PredictClientVehicle(snow, WeatherMap.Local(world), patch.X, patch.Y, motion.Y, motion.X, patch.Z, patch.W);
#endif
    }

    private static void LoadWheel(Vector2 ground, in WheelSnowLoad load, out SnowPayload pickup)
    {
        pickup = default;
        if (SnowRuntime.Field is not { } snow) return;
        SnowContacts.RollVehicleWheel(snow, WeatherMap.Local(ground), in load, !WeatherService.Authority, out pickup);
    }

    private static void ReleaseWheel(Vector2 worldPos, Vector2 worldVel, float spin, ref SnowPayload payload)
    {
        if (!WeatherService.Authority || SnowRuntime.Field is not { } snow) return;
        SnowContacts.ReleaseTireChunk(snow, WeatherMap.Local(worldPos), new Vec2(worldVel.X, worldVel.Y), spin, ref payload);
    }

    private static void LoadBelly(Vector2 bellyCenterWorld, float halfSpanMetres, float velX, float dt, float slope)
    {
        if (SnowRuntime.Field is not { } snow) return;
        Vec2 local = WeatherMap.Local(bellyCenterWorld);
        snow.StampSkid(local, halfSpanMetres, local.Y + halfSpanMetres * slope, velX, dt, !WeatherService.Authority);
    }

    internal static void RebindSnow()
    {
        if (SnowRuntime.Field != null) SnowRuntime.Field.ExternalWind = RotorWind;
    }

    private static Vector2 SnowSample(Vector2 world)
    {
        WeatherService.Underfoot(world, WheelReach, out float depth, out float compaction);
        return new Vector2(depth, compaction);
    }

    internal static bool IsVehicle(Item item) => item != null && item.HasTag(vehicleTag);

    internal static bool IsSeated(Character character)
    {
        Item vehicle = character?.SelectedItem;
        if (vehicle is not { Removed: false } || !IsVehicle(vehicle)) return false;
        List<ItemComponent> components = vehicle.Components;
        for (int i = 0; i < components.Count; i++)
            if (components[i] is Controller controller && ReferenceEquals(controller.User, character)) return true;
        return false;
    }

    internal static void Update(in WeatherState s)
    {
        ExternalRotor = WeatherBridge.IsActive && RotorWashField.HasWake;
        if (ExternalRotor) WeatherService.Grid?.Geometry.Seal();
        if (WeatherBridge.IsActive)
        {
            WeatherBridge.Publish(owner, new Vector4(s.Temperature, s.Pressure, s.Humidity, s.Visibility), new Vector2(s.Wind.X, s.Wind.Y));
            WeatherBridge.PublishPrecipitation(owner, s.Snowfall + s.Drifting * 0.45f);
        }
    }

    private static void DisturbSnow(Vector2 world, float radiusMetres, float depthMetres)
    {
        if (!WeatherService.Authority || SnowRuntime.Field == null) return;
        SnowRuntime.Field.PressInto(WeatherMap.Local(world), radiusMetres, depthMetres);
    }

    internal static void Release()
    {
        WeatherBridge.Release(owner);
        ExternalRotor = false;
        if (SnowRuntime.Field != null) SnowRuntime.Field.ExternalWind = null;
    }
}
