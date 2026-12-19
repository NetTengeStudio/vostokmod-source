using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Vehicles;

public static class WeatherBridge
{
    public const int Version = 3;
    public delegate bool SurfaceSampler(Vector2 world, float reach, float travelX, float radius, out Vector4 geometry, out Vector4 strength, out Vector4 state);
    internal delegate void WheelLoader(Vector2 ground, in WheelSnowLoad contact, out SnowPayload pickup);
    internal delegate void WheelReleaser(Vector2 worldPos, Vector2 worldVel, float spin, ref SnowPayload load);
    public static bool IsActive => Plugin.CinematicAvailable;
    private static object snowSupport;
    private static object owner;
    private static double updated = double.NegativeInfinity;
    private static Physics.VehicleMeteoState state;
    private static Func<Vector2, Vector2> snowSampler;
    private static Action<Vector2, float, float> snowDisturb;
    private static SurfaceSampler surfaceSampler;
    private static Action<Vector2, Vector4, Vector4, ushort> surfaceLoad;
    private static WheelLoader wheelLoad;
    private static WheelReleaser wheelRelease;
    private static float precipitation;
    internal static bool HasWheelLoad => wheelLoad != null;
    private static Func<Vector2, ushort, Vector2> windSampler;
    public static void Publish(object source, Vector4 atmosphere, Vector2 wind)
    {
        if (source == null || owner != null && !ReferenceEquals(owner, source)) throw new InvalidOperationException("Atmosphere already has an owner");
        if (!float.IsFinite(atmosphere.X) || atmosphere.X < -100 || atmosphere.X > 60 || !float.IsFinite(atmosphere.Y) || atmosphere.Y < 100 || atmosphere.Y > 1200 ||
            !float.IsFinite(atmosphere.Z) || atmosphere.Z < 0 || atmosphere.Z > 1 || !float.IsFinite(wind.X) || !float.IsFinite(wind.Y)) throw new ArgumentException("Invalid atmosphere");
        float vis = float.IsFinite(atmosphere.W) && atmosphere.W > 0 ? atmosphere.W : 2000f;
        owner = source; state = new Physics.VehicleMeteoState(atmosphere.X, atmosphere.Y, wind, atmosphere.Z, vis, precipitation); updated = Timing.TotalTime;
    }
    public static void PublishPrecipitation(object source, float value)
    {
        if (source == null || owner != null && !ReferenceEquals(owner, source)) throw new InvalidOperationException("Precipitation already has an owner");
        precipitation = float.IsFinite(value) ? Math.Max(0f, value) : 0f;
        state = new Physics.VehicleMeteoState(state.TemperatureC, state.PressureHectopascal, state.Wind, state.RelativeHumidity, state.VisibilityMetres, precipitation);
    }
    public static void PublishSnow(object source, Func<Vector2, Vector2> sampler)
    {
        if (source == null || sampler == null || owner != null && !ReferenceEquals(owner, source)) throw new InvalidOperationException("Snow already has an owner");
        owner = source; snowSampler = sampler;
    }
    public static void PublishSnowDisturb(object source, Action<Vector2, float, float> disturb)
    {
        if (source == null || disturb == null || !ReferenceEquals(owner, source)) throw new InvalidOperationException("Snow disturbance needs the snow owner");
        snowDisturb = disturb;
    }
    public static void PublishSnowSupport(object source, object marker)
    {
        if (source == null || marker == null || !ReferenceEquals(owner, source)) throw new InvalidOperationException("Snow support needs the snow owner");
        snowSupport = marker;
    }

    public static void PublishSurface(object source, SurfaceSampler sample, Action<Vector2, Vector4, Vector4, ushort> contact)
    {
        if (source == null || sample == null || contact == null || !ReferenceEquals(owner, source)) throw new InvalidOperationException("Surface material needs the weather owner");
        surfaceSampler = sample; surfaceLoad = contact;
    }
    internal static void PublishWheelLoad(object source, WheelLoader load)
    {
        if (load == null || source == null || !ReferenceEquals(owner, source)) throw new InvalidOperationException("Wheel loads need the weather owner");
        wheelLoad = load;
    }
    internal static void PublishWheelRelease(object source, WheelReleaser release)
    {
        if (release == null || source == null || !ReferenceEquals(owner, source)) throw new InvalidOperationException("Wheel release needs the weather owner");
        wheelRelease = release;
    }
    public static void PublishWind(object source, Func<Vector2, ushort, Vector2> sampler)
    {
        if (source == null || sampler == null || !ReferenceEquals(owner, source)) throw new InvalidOperationException("Wind field needs the weather owner");
        windSampler = sampler;
    }
    public static Vector2 RotorAirflowAt(Vector2 world, ushort excluded) => Physics.RotorWashField.Sample(world, excluded);
    internal static Vector2 WindAt(Vector2 world, ushort excluded, Vector2 fallback) => windSampler != null ? windSampler(world, excluded) : fallback;
    internal static Core.DeformableSurface SurfaceAt(Vector2 world, float reach, float travelX = 0f, float radius = 0f)
    {
        if (surfaceSampler == null || !surfaceSampler(world, reach, travelX, radius, out Vector4 geometry, out Vector4 strength, out Vector4 state)) return default;
        return new Core.DeformableSurface(geometry.X / 100, geometry.Y / 100, geometry.Z, geometry.W,
            strength.X, strength.Y, state.X, strength.Z, strength.W, state.Z, state.Y, state.W);
    }
    internal static int ReadTyre(Vector2 bed, float radius, Span<TyreColumn> strips, out int center)
    {
        center = -1;
        if (wheelLoad == null || SnowRuntime.PublishedField is not { } field) return 0;
        return field.ReadTyre(WeatherMap.Local(bed), radius, false, strips, out center);
    }

    internal static void LoadSupportedTyre(Vector2 bed, int center, ReadOnlySpan<TyreColumn> strips,
        float solvedHeight, in WheelSnowLoad load, ref TyreTrail previous)
    {
        if (wheelLoad != null && WeatherService.Authority && SnowRuntime.Field is { } field)
            field.SweepSupportedTyre(WeatherMap.Local(bed), center, strips, solvedHeight, in load, ref previous, SnowContacts.NativeStep);
    }

    internal static void LoadSurface(Vector2 world, Vector4 patch, Vector4 motion, ushort predictor) => surfaceLoad?.Invoke(world, patch, motion, predictor);
    internal static void LoadWheel(Vector2 ground, in WheelSnowLoad patch, ushort predictor)
    {
        LoadWheel(ground, in patch, predictor, out SnowPayload pickup);
        if (pickup.Mass > 0) ReleaseWheelSnow(ground, default, 0f, ref pickup);
    }
    internal static void LoadWheel(Vector2 ground, in WheelSnowLoad patch, ushort predictor, out SnowPayload pickup)
    {
        pickup = default;
        if (wheelLoad != null) wheelLoad(ground, in patch, out pickup);
        else LoadSurface(ground, new Vector4(patch.HalfLength, patch.Width, patch.Force, patch.Seconds),
            new Vector4(patch.Slip, patch.Sinkage, patch.ShearWork, 0), predictor);
    }
    internal static void ReleaseWheelSnow(Vector2 worldPos, Vector2 worldVel, float spin, ref SnowPayload payload)
    {
        if (payload.Mass <= 0) return;
        wheelRelease?.Invoke(worldPos, worldVel, spin, ref payload);
    }
    internal static bool ReadBelly(Vector2 point, out BellySample sample, out int center)
    {
        sample = default;
        center = -1;
        return wheelLoad != null && SnowRuntime.PublishedField is { } field &&
            field.ReadBelly(WeatherMap.Local(point), false, out sample, out center);
    }

    internal static void LoadBelly(Vector2 point, int center, float half, float width, float slope,
        float velX, float dt, float normalForce, float plowWork)
    {
        if (wheelLoad != null && WeatherService.Authority && SnowRuntime.Field is { } field)
            field.StampLoadedSkid(WeatherMap.Local(point), center, half, width, slope, velX, dt, normalForce, plowWork);
    }
    internal static bool IsSnowSupport(object marker) => snowSupport != null && ReferenceEquals(snowSupport, marker);
    internal static Vector2 SnowAt(Vector2 world) => snowSampler == null ? Vector2.Zero : snowSampler(world);
    internal static void DisturbSnow(Vector2 world, float radiusMetres, float depthMetres) => snowDisturb?.Invoke(world, radiusMetres, depthMetres);
    public static void Release(object source) { if (ReferenceEquals(owner, source)) { owner = null; snowSupport = null; snowSampler = null; snowDisturb = null; surfaceSampler = null; surfaceLoad = null; wheelLoad = null; wheelRelease = null; windSampler = null; updated = double.NegativeInfinity; } }
    internal static bool TryRead(out Physics.VehicleMeteoState atmosphere)
    {
        atmosphere = state;
        return owner != null && Timing.TotalTime - updated < 2;
    }
#if CLIENT
    public static float EnvironmentGain(out bool muffled) => VehicleCabinAcoustics.Gain(in Core.SoundOrigin.Open, out muffled);
#endif
}
