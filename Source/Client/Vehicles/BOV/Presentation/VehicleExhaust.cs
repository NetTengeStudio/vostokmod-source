using FarseerPhysics;
using System;
using Barotrauma;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal struct VehicleExhaust
{
    private float spawnTimer, previousLoad, accelerationBurst, damageTimer;
    private bool running;
    internal void Update(Item item, in TrackVisualMotion motion, float deltaTime)
    {
        if (item?.body is not { Enabled: true } body || !float.IsFinite(deltaTime) || deltaTime <= 0 || !VehicleFx.Visible(item.WorldPosition)) return;
        float dt = MathF.Min(deltaTime, .1f);
        float rpm = motion.EngineRpm, load = motion.EngineLoad;
        bool started = !running && float.IsFinite(rpm) && rpm >= 150;
        running = float.IsFinite(rpm) && rpm >= 150;
        float normalizedLoad = float.IsFinite(load) ? Math.Clamp(load, 0, 1) : 0;
        accelerationBurst = MathF.Max(started ? 1.15f : (normalizedLoad - previousLoad > .10f ? .75f : accelerationBurst - dt), 0);
        previousLoad = normalizedLoad;
        float rotation = body.Rotation;
        Vector2 up = new(-MathF.Sin(rotation), MathF.Cos(rotation));
        VostokVehicleComponent tracked = item.GetComponent<VostokVehicleComponent>();
        bool truck = tracked?.Spec.Wheeled != null;
        float projection = truck ? MathF.Cos(motion.TruckHeading(false, tracked.Steering.Heading))
            : body.Dir * (tracked?.Steering.Projection ?? 1);
        Vector2 rear = new(up.Y, -up.X);
        Vector2 mount = tracked?.ExhaustEmitter ?? new Vector2(425, 142);
        Vector2 emitter;
        bool exhaustBehind = false;
        if (truck && VehicleMeshRenderer.TryProjectTruck3D(item, new Vector3(mount.X, mount.Y, -190f), false, out Vector2 exWorld, out float exZ))
        {
            emitter = exWorld;
            exhaustBehind = exZ < 0f;
        }
        else
        {
            emitter = item.WorldPosition + (rear * (mount.X * projection) + up * mount.Y) * item.Scale;
        }
        Vector2 inherited = PointVelocity(item, emitter);
        if (running && truck && !item.InWater)
        {
            float burst = Math.Clamp(accelerationBurst / .75f, 0f, 1.4f);
            float soot = Math.Clamp(.14f + .56f * normalizedLoad + .30f * burst, 0, 1);
            float quality = VehicleFx.Quality switch { 0 => .4f, 1 => .72f, _ => 1 };
            float flux = quality * (.44f + .52f * normalizedLoad + .34f * burst) * Math.Clamp(rpm / 900, .72f, 1.35f);
            Vector2 jet = rear * ((36 + normalizedLoad * 82) * projection) + up * (38 + normalizedLoad * 52 + burst * 28);
            TruckPlumes.Feed(((uint)item.ID << 3) | 6u, TruckPlumes.Medium.Exhaust, emitter, inherited + jet, flux, soot, behind: exhaustBehind);
            spawnTimer = 0;
        }
        else if (running)
        {
            float quality = VehicleFx.Quality == 0 ? .3f : VehicleFx.Quality == 1 ? .6f : 1f;
            float rate = (4 + normalizedLoad * 14) * Math.Clamp(rpm / 1000, .5f, 2) * quality;
            spawnTimer += dt * rate + (started ? 2 : 0);
            int count = Math.Min(4, (int)spawnTimer);
            spawnTimer = MathF.Min(1, spawnTimer - count);
            Vector2 velocity = inherited + rear * ((28 + normalizedLoad * 65) * projection) + up * (8 + normalizedLoad * 18);
            FxEffect plume = normalizedLoad >= .55f || accelerationBurst > 0 ? FxEffect.ExhaustLoaded : FxEffect.Exhaust;
            for (int i = 0; i < count; i++)
            {
                Vector2 origin = emitter - inherited * (dt * i / Math.Max(1, count));
                if (item.InWater) VehicleFx.Native("bovexhauststeam", origin, velocity, rotation, .5f);
                else VehicleFx.Spawn(plume, origin, velocity, VehicleFx.Random() * MathHelper.TwoPi, 1, .6f + normalizedLoad * .6f);
            }
            if (!item.InWater && VehicleFx.Quality > 0 && count > 0)
                VehicleFx.Spawn(FxEffect.HeatHaze, emitter + up * 20, inherited + up * 30, 0, .55f + normalizedLoad * .35f, .6f);
        }
        else spawnTimer = 0;

        damageTimer += dt;
        if (damageTimer < .22f) return;
        damageTimer %= .22f;
        VehicleModuleState modules = VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote) ? remote : null;
        if (modules == null && GameMain.NetworkMember == null) Plugin.TryGetVehicleModules(item.ID, out modules);
        float temperature = tracked?.EngineTemperatureC ?? 10;
        if (VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState state)) temperature = state.EngineTemperatureC;
        if (temperature <= 105 && (modules == null || modules.Health(VehicleModuleId.Engine) >= .50f)) return;
        if (!running && temperature < 70 && !VehicleMotionChannel.IsBurning(item)) return;
        mount = tracked?.EngineDamageEmitter ?? new Vector2(325, 160);
        emitter = item.WorldPosition + (rear * (mount.X * projection) + up * mount.Y) * item.Scale;
        inherited = PointVelocity(item, emitter);
        if (temperature > 105 || item.InWater) VehicleFx.Native("bovexhauststeam", emitter, inherited + up * 35, rotation, .5f);
        else VehicleFx.Spawn(FxEffect.FireSmoke, emitter, inherited + up * 35, VehicleFx.Random() * MathHelper.TwoPi, .7f);
    }

    private static Vector2 PointVelocity(Item item, Vector2 world)
        => ConvertUnits.ToDisplayUnits(item.body.FarseerBody.GetLinearVelocityFromWorldPoint(
            ConvertUnits.ToSimUnits(world) - (item.Submarine?.SimPosition ?? Vector2.Zero)) +
            (item.Submarine?.Velocity ?? Vector2.Zero));
}
