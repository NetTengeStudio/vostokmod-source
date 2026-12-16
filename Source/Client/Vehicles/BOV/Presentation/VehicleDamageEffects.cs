using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Vostok.Vehicles.Effects;
using Microsoft.Xna.Framework;
namespace Vostok.Vehicles;
internal struct VehicleDamageEffects
{
    private VostokVehicleComponent tracked;
    private float faultTimer;
    private VehicleFirePlume fire;
    private VehicleDestructionEffects.WreckFire wreck;
    internal void UpdateWreck(Item item, VostokVehicleComponent component, float dt)
        => wreck.Update(item, component, dt);
    private float[] holeClock;
    private float engineClock, trackClock, turretClock;
    private void EmitDamageSmoke(Item item, VostokVehicleComponent tracked, VehicleModuleState modules, float dt)
    {
        if (item.InWater || VehicleFx.Particles == null) return;
        float quality = VehicleFx.Quality == 0 ? .4f : VehicleFx.Quality == 1 ? .7f : 1f;
        Vector2 inherited = item.body != null ? ConvertUnits.ToDisplayUnits(item.body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero)) : Vector2.Zero;
        Vector2 up = VehiclePoseSockets.Up(item);

        ReadOnlySpan<VehicleDamageMark> marks = tracked.Decals.Marks;
        holeClock ??= new float[32];
        for (int i = 0; i < marks.Length && i < holeClock.Length; i++)
        {
            ref readonly VehicleDamageMark mark = ref marks[i];
            if (!mark.Penetration || tracked.TurretDetached && VehicleCrewModules.TurretMounted(tracked.Spec.Geometry, mark.Module)) continue;
            float age = (float)(Timing.TotalTime - mark.Created);
            if (age < 0 || age > 45f) continue;
            float weight = (1 - age / 45f) * (.4f + .6f * (1 - modules.Health(mark.Module)));
            holeClock[i] += dt * (.9f + 3.2f * weight) * quality;
            if (holeClock[i] < 1) continue;
            holeClock[i] = 0;
            if (!VehicleDamageVisual.TryMarkWorld(item, tracked, in mark, out Vector2 world)) continue;
            VehicleFx.Spawn(FxEffect.FireSmoke, world + up * 6, inherited + up * (36 + 30 * VehicleFx.Random()), VehicleFx.Random() * MathHelper.TwoPi, .22f + .32f * weight, .8f);
            if (age < 6f && VehicleFx.Quality > 0 && VehicleFx.Random() < .5f)
                VehicleFx.Spawn(FxEffect.Ember, world, inherited + up * (90 + 120 * VehicleFx.Random()) + new Vector2(VehicleFx.Random() - .5f, 0) * 120, 0, .7f, .9f);
        }

        float engine = modules.Health(VehicleModuleId.Engine);
        if (engine < .6f)
        {
            engineClock += dt * (1 + (1 - engine) * 7) * quality;
            if (engineClock >= 1)
            {
                engineClock = 0;
                Vector2 point = tracked.ModuleWorldCenter(VehicleModuleId.Engine, new Vector2(325, 160));
                VehicleFx.Spawn(engine < .4f ? FxEffect.SootSmoke : FxEffect.FireSmoke, point + up * 20, inherited + up * (55 + 60 * VehicleFx.Random()),
                    VehicleFx.Random() * MathHelper.TwoPi, engine < .4f ? .3f + .35f * (.4f - engine) / .4f : .45f);
                if (engine < .2f && VehicleMotionChannel.IsBurning(item))
                    for (int tongue = 0; tongue < 3; tongue++)
                        VehicleFx.Spawn(FxEffect.ModuleFlame, point + up * 10 + new Vector2(up.Y, -up.X) * ((tongue - 1) * 16), inherited + up * (180 + 170 * VehicleFx.Random()),
                            MathF.Atan2(up.Y, up.X), 1.1f - engine, 1);
            }
        }
        float track = MathF.Min(modules.Health(VehicleModuleId.LeftTrack), modules.Health(VehicleModuleId.RightTrack));
        float speed = item.body != null ? item.body.LinearVelocity.Length() : 0;
        if (track < .3f && speed > .5f)
        {
            trackClock += dt * (3 + speed) * quality;
            if (trackClock >= 1)
            {
                trackClock = 0;
                bool left = modules.Health(VehicleModuleId.LeftTrack) <= modules.Health(VehicleModuleId.RightTrack);
                Vector2 point = tracked.ModuleWorldCenter(left ? VehicleModuleId.LeftTrack : VehicleModuleId.RightTrack, new Vector2(0, -20));
                for (int i = 0; i < 3; i++)
                    VehicleFx.Spawn(FxEffect.ImpactSpark, point, inherited + new Vector2(VehicleFx.Random() - .5f, VehicleFx.Random() * .7f) * 420, 0, .8f, .9f);
                VehicleFx.Spawn(FxEffect.TrackDust, point, inherited * .5f + up * 30, 0, 1.1f);
            }
        }
        float turret = modules.Health(VehicleModuleId.Turret);
        if (turret < .35f && !tracked.TurretDetached)
        {
            turretClock += dt * (1 + (1 - turret) * 3) * quality;
            if (turretClock >= 1)
            {
                turretClock = 0;
                Vector2 point = tracked.ModuleWorldCenter(VehicleModuleId.Turret, new Vector2(-100, 280));
                VehicleFx.Spawn(FxEffect.FireSmoke, point + up * 20, inherited + up * 45, VehicleFx.Random() * MathHelper.TwoPi, .4f, .8f);
                if (VehicleFx.Random() < .3f)
                    VehicleFx.Spawn(FxEffect.ImpactSpark, point, inherited + new Vector2(VehicleFx.Random() - .5f, VehicleFx.Random()) * 260, 0, .7f, .9f);
            }
        }
    }

    internal void Update(Item item, float deltaTime)
    {
        if (item?.body is not { Enabled: true } body || !float.IsFinite(deltaTime) || deltaTime <= 0) return;
        float dt = MathF.Min(deltaTime, .2f);
        VehicleModuleState modules = VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote)
            ? remote : null;
        if (modules == null && GameMain.NetworkMember == null) Plugin.TryGetVehicleModules(item.ID, out modules);
        tracked ??= item.GetComponent<VostokVehicleComponent>();
        if (tracked != null) wreck.Update(item, tracked, dt);
        if (modules == null) return;
        if (tracked != null && item.Condition > 0) EmitDamageSmoke(item, tracked, modules, dt);
        faultTimer += dt;
        if (faultTimer >= .35f)
        {
            faultTimer %= .35f;
            Vector2 rearFault = new(MathF.Cos(body.Rotation) * body.Dir, MathF.Sin(body.Rotation) * body.Dir);
            Vector2 upFault = new(-MathF.Sin(body.Rotation), MathF.Cos(body.Rotation));
            Vector2 faultPosition = item.WorldPosition + rearFault * (240f * item.Scale * (tracked?.Steering.Projection ?? 1)) + upFault * (90f * item.Scale);
            if (modules.Health(VehicleModuleId.Electrical) < .35f)
            {
                Vector2 fault = tracked?.ModuleWorldCenter(VehicleModuleId.Electrical, new Vector2(240, 90)) ?? faultPosition;
                if (item.InWater) VehicleFx.Native("bovexhauststeam", fault, upFault * 40f);
                else VehicleFx.Spawn(FxEffect.ImpactSpark, fault, upFault * 160f + new Vector2(VehicleFx.Random() - .5f, 0) * 120, 0, .5f, .7f);
            }
            if (modules.ResolvePerformance().FuelLeak && item.GetComponent<VostokVehicleFuelComponent>() is { HasFuel: true })
                VehicleFx.Native("bovfuelspill",
                    tracked?.ModuleWorldCenter(VehicleModuleId.FuelTank, new Vector2(240, 10)) ?? faultPosition - upFault * (80f * item.Scale), -upFault * 20f);
        }
        if (!VehicleMotionChannel.IsBurning(item)) return;
        Vector2 upDirection = VehiclePoseSockets.Up(item);
        bool rackFire = modules.Health(VehicleModuleId.AmmunitionRack) < .30f;
        Vector2 mount = tracked?.EngineDamageEmitter ?? new Vector2(325, 160);
        Vector2 source = tracked?.ModuleWorldCenter(rackFire ? VehicleModuleId.AmmunitionRack : VehicleModuleId.Engine,
            rackFire ? new Vector2(0, 90) : mount) ?? item.WorldPosition;
        fire.Update(item, source, ConvertUnits.ToDisplayUnits(body.FarseerBody.GetLinearVelocityFromWorldPoint(
                ConvertUnits.ToSimUnits(source) - (item.Submarine?.SimPosition ?? Vector2.Zero)) +
                (item.Submarine?.Velocity ?? Vector2.Zero)), upDirection, rackFire, dt,
                .8f + .5f * (1 - modules.Health(rackFire ? VehicleModuleId.AmmunitionRack : VehicleModuleId.Engine)));
    }
}
