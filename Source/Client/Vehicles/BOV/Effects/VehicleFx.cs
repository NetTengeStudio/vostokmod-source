using System;
using System.IO;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class VehicleFx
{
    private const float CullDistance = 10000f;
    private static double nativeFrame = -1;
    private static int nativeThisFrame;

    private sealed class GameEmitter : IFxEmitter
    {
        public int Quality => VehicleFx.Quality;
        public float Random() => VehicleFx.Random();
        public void Emit(FxEffect effect, Vector2 position, Vector2 velocity, float angle = 0, float scale = 1, float intensity = 1,
            float delay = 0, Vector2 groundNormal = default)
        {
            velocity = FxWalls.Shape(effect, position, velocity);
            if (delay > 0) FxTimeline.Schedule(effect, position, velocity, delay, scale, intensity, groundNormal, angle);
            else Spawn(effect, position, velocity, angle, scale, intensity, groundNormal);
        }
    }

    internal static readonly IFxEmitter Emitter = new GameEmitter();
    internal static FxParticleSystem Particles { get; private set; }
    internal static readonly FxSolidGrid Solids = new();
    internal static string Directory { get; private set; }
    internal static int Quality => VehicleClientSettings.EffectsQuality;

    internal readonly struct EventScope : IDisposable
    {
        private readonly (uint, Vector2) previous;
        internal EventScope(ulong id, Vector2 origin) => previous = Particles?.BeginEvent(id, origin) ?? (0, new Vector2(float.NaN));
        public void Dispose() => Particles?.EndEvent(previous);
    }

    internal static void Initialize(string directory)
    {
        if (Directory != null) return;
        FxCatalog.Load(Path.Combine(directory, "Data", "FxPresets.xml"));
        Particles = new FxParticleSystem(2048) { Collider = Solids };
        TruckPlumes.Clear();
        Directory = directory;
    }

    internal static EventScope Event(ulong id, Vector2 origin) => new(id, origin);

    internal static float Random() => Particles == null ? .5f : FxNoise.Unit(Particles.NextSeed());

    internal static bool Visible(Vector2 position)
    {
        Vector2 listener = GameMain.SoundManager?.ListenerPosition is { } p ? new(p.X, p.Y) : position;
        return Vector2.DistanceSquared(listener, position) <= CullDistance * CullDistance;
    }

    internal static bool Spawn(FxEffect effect, Vector2 position, Vector2 velocity, float angle = 0, float scale = 1, float intensity = 1,
        Vector2 groundNormal = default)
    {
        if (Particles == null) return false;
        Vector2 viewer = GameMain.GameScreen?.Cam?.WorldViewCenter ?? position;
        int detail = FxParticleSystem.Detail(effect, Vector2.DistanceSquared(viewer, position));
        if (detail == 0 || detail > 1 && (Particles.NextSeed() & (uint)(detail - 1)) != 0) return false;
        return Particles.Spawn(effect, position, velocity, angle, scale, intensity, groundNormal);
    }

    internal static void Native(string prefab, Vector2 position, Vector2 velocity, float rotation = 0, float collisionIgnoreTimer = 0)
    {
        if (GameMain.ParticleManager == null || !float.IsFinite(position.X) || !float.IsFinite(position.Y) ||
            !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) || !float.IsFinite(rotation) || !Visible(position)) return;
        if (nativeFrame != Timing.TotalTime) { nativeFrame = Timing.TotalTime; nativeThisFrame = 0; }
        if (nativeThisFrame++ >= (Quality == 0 ? 40 : Quality == 1 ? 90 : 160)) return;
        GameMain.ParticleManager.CreateParticle(prefab, position, velocity, rotation, Hull.FindHull(position), collisionIgnoreTimer: collisionIgnoreTimer);
    }

    internal static void Update(float deltaTime)
    {
        if (Particles == null) return;
        Particles.Configure(Quality == 0 ? 512 : Quality == 1 ? 1024 : 2048, Quality == 0 ? 96 : Quality == 1 ? 192 : 384);
        if (GameMain.GameScreen?.Cam is { } cam) Solids.Update(cam.WorldViewCenter);
        Particles.Focus = GameMain.GameScreen?.Cam?.WorldViewCenter ?? new Vector2(float.NaN);
        Particles.Update(deltaTime, (float)(Timing.TotalTime % 4096));
        FxTimeline.Update(deltaTime);
        if (TruckPlumes.Count > 0)
        {
            var wind = Weather.WeatherService.Current.Wind;
            TruckPlumes.Step(deltaTime, new Vector2(wind.X, wind.Y) * Weather.WeatherService.UnitsPerMetre, Weather.WeatherService.Grid);
        }
    }

    internal static void Reset()
    {
        Particles?.Clear();
        TruckPlumes.Clear();
        Solids.Reset();
        FxTimeline.Reset();
        FxRenderer.Reset();
        nativeFrame = -1;
    }

    internal static void Dispose()
    {
        Reset();
        FxRenderer.Dispose();
        Particles = null;
        Directory = null;
    }
}
