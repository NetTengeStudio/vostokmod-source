using System;
using Barotrauma;
using Vostok.Vehicles.Cockpit;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal struct RotorcraftEffects
{
    private const float GroundRange = 40f, OutwashRate = 30f, ExhaustRate = 14f, LeakRate = 10f, MaximumParticleSpeed = 1800f;
    private GroundProbe probe;
    private const float BrakeSmokeHeat = 250f, BrakeSmokeRate = 6f, RollDustSpeed = 3f, RollDustRate = 8f;
    private float outwashClock, exhaustClock, leakClock, debrisClock, brakeClock, rollClock;
    private VehicleSurfaceKind groundKind;
    private bool groundKnown;
    private GearEventTracker gearEvents;
    private TurboshaftMode mode0, mode1;
    private float canopyWash;
    private CanopyFilm canopyFilm;
    private const float VaporRate = 30f, ClashRadiusShare = .95f, ClashFling = .6f;
    private float vaporClock;
    private uint seenClashes;
    private bool clashesKnown;

    internal void Update(Item item, VostokVehicleComponent tracked, RotorcraftRuntime runtime, float dt)
    {
        if (item.body?.FarseerBody is not { } body || !(dt > 0f) || VehicleFx.Particles == null) return;
        dt = MathF.Min(dt, .1f);
        Attitude attitude = runtime.State.Attitude;
        Vector2 inherited = ConvertUnits.ToDisplayUnits(body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero));
        canopyWash = 0f; canopyFilm = CanopyFilm.None;
        Outwash(item, body, runtime, Display(item, body, runtime, runtime.Spec.Rotor.Hub), dt);
        tracked.CanopyWash.Publish(canopyWash, canopyFilm, Timing.TotalTime);
        Exhaust(item, body, runtime, attitude, inherited, Modules(item, tracked), dt);
        Damage(item, tracked, runtime, inherited, Modules(item, tracked), dt);
        Gear(item, body, runtime, inherited, dt);
        Vapor(item, body, runtime, attitude, dt);
        Clash(item, body, runtime, attitude, inherited);
    }

    private void Vapor(Item item, Body body, RotorcraftRuntime runtime, Attitude attitude, float dt)
    {
        RotorSpec rotor = runtime.Spec.Rotor;
        float omega = runtime.State.Power.RotorSpeed;
        if (!(omega > rotor.NominalSpeed * .3f) || VehicleFx.Quality == 0) { vaporClock = 0f; return; }
        VehicleMeteoState air = VehicleFireSupport.Air;
        float thrust = runtime.State.Flow.Thrust;
        if (!(thrust > 0f)) thrust = runtime.Mass.Mass * RotorcraftFlightModel.Gravity * MathF.Max(0f, runtime.Report.LoadFactor);
        float intensity = RotorTipVapor.Intensity(thrust, rotor.BladePassagesPerRevolution, omega, rotor.Radius, rotor.Chord, air.AirDensity,
            air.PressureHectopascal * 100f, air.TemperatureC, air.DewPointC);
        if (!(intensity > 0f)) { vaporClock = 0f; return; }
        vaporClock += dt * MathF.Min(VaporRate, rotor.Blades * omega / MathHelper.TwoPi) * intensity;
        if (vaporClock < 1f) return;
        vaporClock -= MathF.Floor(vaporClock);
        Vector3 up = attitude.Up;
        Vector2 wake = ConvertUnits.ToDisplayUnits(new Vector2(-up.X, -up.Y) * (MathF.Max(1f, 2f * runtime.State.Flow.InducedVelocity) * runtime.WorldScale));
        for (int r = 0; r < rotor.Rotors; r++)
        {
            float lift = rotor.Rotors > 1 ? (r == 0 ? .5f : -.5f) * rotor.Separation : 0f;
            for (int side = -1; side <= 1; side += 2)
            {
                Vector3 tip = rotor.Hub + new Vector3(side * rotor.Radius, lift, 0f);
                FxSpectacle.TipVapor(VehicleFx.Emitter, Display(item, body, runtime, tip), wake, intensity);
            }
        }
    }

    private void Clash(Item item, Body body, RotorcraftRuntime runtime, Attitude attitude, Vector2 inherited)
    {
        uint clashes = runtime.BladeClashes;
        if (clashes == seenClashes) return;
        bool first = !clashesKnown;
        seenClashes = clashes; clashesKnown = true;
        if (first) return;
        RotorSpec rotor = runtime.Spec.Rotor;
        float side = (clashes & 1) == 0 ? 1f : -1f;
        Vector2 at = Display(item, body, runtime, rotor.Hub + new Vector3(side * rotor.Radius * ClashRadiusShare, 0f, 0f));
        Vector3 forward = attitude.ToWorld(new Vector3(side * ClashFling, 0f, side));
        Vector2 tipVelocity = ConvertUnits.ToDisplayUnits(new Vector2(forward.X, forward.Y) * runtime.State.Power.RotorSpeed * rotor.Radius * .25f * runtime.WorldScale);
        float severity = Math.Clamp(-runtime.Report.Coaxial.Clearance / MathF.Max(.05f, rotor.Chord), .2f, 1f);
        FxSpectacle.BladeClash(VehicleFx.Emitter, at, tipVelocity, inherited, severity);
    }

    private void Gear(Item item, Body body, RotorcraftRuntime runtime, Vector2 inherited, float dt)
    {
        GearLeg[] legs = runtime.Spec.Gear;
        GearObservation events = gearEvents.Observe(legs, in runtime.State.Gear);
        float sink = MathF.Max(0f, -body.LinearVelocity.Y / runtime.WorldScale), speed = MathF.Abs(body.LinearVelocity.X / runtime.WorldScale);
        bool water = item.InWater || groundKnown && groundKind is VehicleSurfaceKind.ShallowWater or VehicleSurfaceKind.DeepWater;
        bool hard = groundKnown && groundKind is VehicleSurfaceKind.Metal or VehicleSurfaceKind.Concrete or VehicleSurfaceKind.Rock;
        bool snow = groundKnown && groundKind is VehicleSurfaceKind.Snow or VehicleSurfaceKind.Ice;
        brakeClock += dt * BrakeSmokeRate;
        rollClock += dt * RollDustRate * Math.Clamp((speed - RollDustSpeed) / 10f, 0f, 1f);
        bool brakeTick = brakeClock >= 1f, rollTick = rollClock >= 1f;
        if (brakeTick) brakeClock -= MathF.Floor(brakeClock);
        if (rollTick) rollClock -= MathF.Floor(rollClock);
        for (int i = 0; i < legs.Length; i++)
        {
            ref readonly GearLegState leg = ref runtime.State.Gear.Legs[i];
            byte bit = (byte)(1 << i);
            bool loaded = leg.Load > 0f, smoke = brakeTick && leg.BrakeHeat > BrakeSmokeHeat, roll = rollTick && loaded && !hard;
            if (((events.Touchdown | events.Burst | events.Broken) & bit) == 0 && !smoke && !roll) continue;
            Vector2 at = Display(item, body, runtime, GearEventTracker.WheelBody(legs[i], leg));
            if ((events.Touchdown & bit) != 0 && sink > .3f)
            {
                float size = Math.Clamp(sink / 3f, .25f, 1.2f) * (legs[i].Tyre.Radius / .3f);
                FxEffect puff = water ? FxEffect.SprayMist : snow ? FxEffect.SnowCloud : FxEffect.DustCloud;
                VehicleFx.Spawn(puff, at, inherited * .2f + new Vector2(-90f, 30f), VehicleFx.Random() * MathHelper.TwoPi, size, .8f);
                VehicleFx.Spawn(puff, at, inherited * .2f + new Vector2(90f, 30f), VehicleFx.Random() * MathHelper.TwoPi, size, .8f);
                if (water) VehicleFx.Spawn(FxEffect.WaterDrop, at, inherited * .3f + new Vector2(0f, 220f), 0f, size, 1f);
                else if (hard && sink > 2f) VehicleFx.Spawn(FxEffect.ImpactSpark, at, inherited * .2f + new Vector2(0f, 60f), 0f, .6f, .8f);
            }
            if ((events.Burst & bit) != 0)
            {
                VehicleFx.Spawn(FxEffect.Debris, at, inherited + new Vector2(0f, 160f), VehicleFx.Random() * MathHelper.TwoPi, .35f);
                VehicleFx.Spawn(FxEffect.DustCloud, at, inherited * .3f, 0f, .6f, .9f);
            }
            if ((events.Broken & bit) != 0)
            {
                for (int k = 0; k < 4; k++)
                    VehicleFx.Spawn(FxEffect.ImpactSpark, at, inherited + new Vector2(VehicleFx.Random() * 300f - 150f, 80f + 120f * VehicleFx.Random()), 0f, .8f, 1f);
                VehicleFx.Spawn(FxEffect.Debris, at, inherited + new Vector2(0f, 200f), VehicleFx.Random() * MathHelper.TwoPi, .5f);
            }
            if (smoke)
                VehicleFx.Spawn(FxEffect.BurnSmoke, at + new Vector2(0f, 10f), inherited * .2f + new Vector2(0f, 40f), VehicleFx.Random() * MathHelper.TwoPi,
                    .25f + .5f * Math.Clamp((leg.BrakeHeat - BrakeSmokeHeat) / 300f, 0f, 1f), .7f);
            if (roll)
                VehicleFx.Spawn(water ? FxEffect.SprayMist : snow ? FxEffect.SnowCloud : FxEffect.TrackDust, at, inherited * .1f + new Vector2(0f, 20f), 0f,
                    .3f + .02f * speed, .6f);
        }
    }

    private static Vector2 Display(Item item, Body body, RotorcraftRuntime runtime, Vector3 point) => Physics.VehiclePoseSockets.Airframe(item, runtime, body, point);

    private static VehicleModuleState Modules(Item item, VostokVehicleComponent tracked) =>
        GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote) ? remote : tracked.Modules;

    private void Outwash(Item item, Body body, RotorcraftRuntime runtime, Vector2 hub, float dt)
    {
        RotorFlow flow = runtime.State.Flow;
        float radius = runtime.Spec.Rotor.Radius;
        Vector2 hubSim = ConvertUnits.ToSimUnits(hub - (item.Submarine?.Position ?? Vector2.Zero));
        probe ??= new GroundProbe();
        groundKnown = false;
        if (GameMain.World == null || !probe.Cast(GameMain.World, body, hubSim, hubSim - new Vector2(0f, GroundRange * runtime.WorldScale), Vector2.UnitY,
            out _, out Fixture fixture, out Vector2 point, out Vector2 normal)) return;
        float height = (hubSim.Y - point.Y) / runtime.WorldScale;
        float rpmShare = Math.Clamp((runtime.State.Power.RotorSpeed / MathF.Max(0.1f, runtime.Spec.Rotor.NominalSpeed) - 0.22f) / 0.65f, 0f, 1f);
        // Spinning Mi-8 rotor generates continuous ground downwash even at flight-idle during disembark; scales strictly with RPM and AGL.
        float effInduced = MathF.Max(flow.InducedVelocity, rpmShare * 7.8f);
        float wake = RotorDownwash.GroundWake(effInduced, height, radius);
        VehicleSurfaceDefinition surface = VehicleProjectileCatalog.ResolveSurface(fixture, probe.SurfacePoint, item.InWater);
        groundKind = surface.Kind; groundKnown = true;
        Vector2 surfaceWorld = ConvertUnits.ToDisplayUnits(point + (item.Submarine?.SimPosition ?? Vector2.Zero));
        Vostok.Vehicles.Core.DeformableSurface snowSurface = WeatherBridge.SurfaceAt(surfaceWorld + normal * 20f, GroundRange * runtime.WorldScale);
        bool snowCover = snowSurface.Present;
        if (snowCover) groundKind = VehicleSurfaceKind.Snow;
        float threshold = groundKind switch
        {
            VehicleSurfaceKind.Snow or VehicleSurfaceKind.Ice => RotorDownwash.SnowThreshold * (snowCover ? .72f + .55f * snowSurface.Compaction : 1f),
            VehicleSurfaceKind.ShallowWater or VehicleSurfaceKind.DeepWater => RotorDownwash.WaterThreshold,
            _ => RotorDownwash.SandThreshold
        };
        // Hub sits ~4.2m above deck on touchdown; attenuate wash by wheel AGL so touchdown, disembark, takeoff & low flare show full wash.
        float wheelAgl = MathF.Max(0f, height - 4.2f);
        float aglAtten = Math.Clamp(1f - wheelAgl / 14.5f, 0f, 1f);
        float reach = RotorDownwash.Reach(wake, radius, threshold) * MathF.Sqrt(rpmShare * aglAtten);
        if (reach <= 0.25f || rpmShare <= 0.02f || aglAtten <= 0.02f) return;
        float lift = Math.Clamp(RotorDownwash.Lift(RotorDownwash.Outwash(wake, radius, radius * RotorDownwash.OutwashPeakRadii), threshold) * (0.40f + 0.60f * rpmShare) * aglAtten, 0f, 1f);
        bool hard = groundKind is VehicleSurfaceKind.Metal or VehicleSurfaceKind.Concrete or VehicleSurfaceKind.Rock;
        if (hard) lift *= .3f;
        canopyWash = hard ? 0f : lift * CabinImmersion.Brownout(height, radius, body.LinearVelocity.X);
        canopyFilm = groundKind switch
        {
            VehicleSurfaceKind.Snow or VehicleSurfaceKind.Ice => CanopyFilm.Snow,
            VehicleSurfaceKind.ShallowWater or VehicleSurfaceKind.DeepWater => CanopyFilm.Water,
            _ => CanopyFilm.Dust
        };
        if (normal.LengthSquared() < .01f) normal = Vector2.UnitY;
        Vector2 tangent = new(normal.Y, -normal.X);
        float along = Vector2.Dot(body.LinearVelocity, tangent) / runtime.WorldScale;
        // Clamp impingement shift so rotor wash remains centered and symmetric left/right beneath the rotor axis
        float impShift = Math.Clamp(RotorDownwash.Impingement(height, effInduced, along), -1.8f, 1.8f);
        Vector2 ground = ConvertUnits.ToDisplayUnits(point - tangent * (impShift * runtime.WorldScale)) + (item.Submarine?.Position ?? Vector2.Zero);
        float outwashMetres = RotorDownwash.Outwash(wake, radius, radius * RotorDownwash.OutwashPeakRadii);
        float reachMetres = ConvertUnits.ToDisplayUnits(reach * runtime.WorldScale) / Vostok.Weather.WeatherService.UnitsPerMetre;
        Vector2 wakeSource = ground + normal * 6f;
        if (snowCover && Vostok.Weather.WeatherService.Active && Vostok.Weather.SnowRuntime.Ready && VehicleClientSettings.EffectsQuality > 0)
        {
            float scale = (VehicleClientSettings.EffectsQuality == 1 ? .65f : 1f) * dt;
            Vostok.Weather.WeatherClient.Particles.EmitRotorOutwash(Vostok.Weather.WeatherMap.Local(ground),
                new Vostok.Core.Vec2(tangent.X, tangent.Y), new Vostok.Core.Vec2(normal.X, normal.Y),
                reachMetres, outwashMetres, lift, snowSurface.Compaction, scale);
            return;
        }
        outwashClock += dt * OutwashRate * lift;
        if (outwashClock < 1f) return;
        outwashClock -= MathF.Floor(outwashClock);
        float speed = MathF.Min(MaximumParticleSpeed, ConvertUnits.ToDisplayUnits(outwashMetres * runtime.WorldScale));
        (FxEffect sheet, FxEffect cloud, FxEffect chunk) = groundKind switch
        {
            VehicleSurfaceKind.Snow or VehicleSurfaceKind.Ice => (FxEffect.SnowCloud, FxEffect.SnowCloud, FxEffect.Count),
            VehicleSurfaceKind.ShallowWater or VehicleSurfaceKind.DeepWater => (FxEffect.SprayMist, FxEffect.SprayMist, FxEffect.WaterDrop),
            VehicleSurfaceKind.Mud => (FxEffect.DustSheet, FxEffect.DustCloud, FxEffect.Clod),
            _ when hard => (FxEffect.DustSheet, FxEffect.DustSheet, FxEffect.Debris),
            _ => (FxEffect.DustSheet, FxEffect.DustCloud, FxEffect.Clod)
        };
        using var washScope = VehicleFx.Event(((ulong)item.ID << 32) | VehicleFx.Particles.NextSeed(), wakeSource);
        FxSpectacle.RotorOutwash(VehicleFx.Emitter, ground, tangent, normal, ConvertUnits.ToDisplayUnits(reach * runtime.WorldScale), speed, lift, sheet, cloud, chunk);
    }

    private void Exhaust(Item item, Body body, RotorcraftRuntime runtime, Attitude attitude, Vector2 inherited, VehicleModuleState modules, float dt)
    {
        ref readonly RotorcraftPowertrain power = ref runtime.State.Power;
        bool lightOff0 = power.Engine0.Mode == TurboshaftMode.LightOff && mode0 != TurboshaftMode.LightOff;
        bool lightOff1 = power.Engine1.Mode == TurboshaftMode.LightOff && mode1 != TurboshaftMode.LightOff;
        mode0 = power.Engine0.Mode; mode1 = power.Engine1.Mode;
        exhaustClock += dt * ExhaustRate;
        if (exhaustClock < 1f && !lightOff0 && !lightOff1) return;
        exhaustClock -= MathF.Floor(exhaustClock);
        Nozzle[] nozzles = runtime.Spec.Exhausts;
        float idle = runtime.Spec.Engines.IdleGasGenerator;
        for (int i = 0; i < nozzles.Length; i++)
        {
            ref readonly TurboshaftState engine = ref i == 0 ? ref power.Engine0 : ref power.Engine1;
            if (engine.Mode is TurboshaftMode.Off or TurboshaftMode.Failed && engine.GasGenerator < .05f) continue;
            float output = Math.Clamp((engine.GasGenerator - idle * .5f) / (1f - idle * .5f), 0f, 1f);
            Vector3 direction3 = attitude.ToWorld(nozzles[i].Direction);
            Vector2 direction = new(direction3.X, direction3.Y);
            if (direction.LengthSquared() < .01f) direction = Vector2.UnitY; else direction.Normalize();
            float health = modules.Health(i == 0 ? VehicleModuleId.Engine : VehicleModuleId.SecondEngine);
            FxSpectacle.TurbineExhaust(VehicleFx.Emitter, Display(item, body, runtime, nozzles[i].Exit), direction, inherited, output,
                i == 0 ? lightOff0 : lightOff1, Math.Clamp((.6f - health) / .6f, 0f, 1f));
        }
    }

    private void Damage(Item item, VostokVehicleComponent tracked, RotorcraftRuntime runtime, Vector2 inherited, VehicleModuleState modules, float dt)
    {
        float fuel = modules.ResolvePerformance().FuelLeak ? 1f - modules.Health(VehicleModuleId.FuelTank) : 0f;
        float hydraulics = MathF.Max(0f, .7f - modules.Health(VehicleModuleId.Hydraulics)) / .7f;
        float gearbox = MathF.Max(0f, .5f - modules.Health(VehicleModuleId.Transmission)) / .5f;
        leakClock += dt * LeakRate * MathF.Max(fuel, MathF.Max(hydraulics, gearbox));
        if (leakClock >= 1f)
        {
            leakClock -= MathF.Floor(leakClock);
            if (fuel > 0f) FxSpectacle.Leak(VehicleFx.Emitter, FxEffect.FuelSpray, tracked.ModuleWorldCenter(VehicleModuleId.FuelTank, Vector2.Zero), inherited, fuel);
            if (hydraulics > 0f) FxSpectacle.Leak(VehicleFx.Emitter, FxEffect.HydraulicSpray, tracked.ModuleWorldCenter(VehicleModuleId.Hydraulics, Vector2.Zero), inherited, hydraulics);
            if (gearbox > 0f)
                VehicleFx.Spawn(gearbox > .6f ? FxEffect.SootSmoke : FxEffect.FireSmoke, tracked.ModuleWorldCenter(VehicleModuleId.Transmission, Vector2.Zero),
                    inherited * .3f + Vector2.UnitY * 50f, VehicleFx.Random() * MathHelper.TwoPi, .3f + .3f * gearbox, .8f);
        }
        float rotor = 1f - MathF.Min(modules.Health(VehicleModuleId.UpperRotor), modules.Health(VehicleModuleId.LowerRotor));
        float spin = runtime.State.Power.RotorSpeed / runtime.Spec.Rotor.NominalSpeed;
        debrisClock += dt * 4f * MathF.Max(0f, rotor - .4f) * spin;
        if (debrisClock < 1f) return;
        debrisClock -= MathF.Floor(debrisClock);
        float side = VehicleFx.Random() < .5f ? -1f : 1f;
        Vector3 tip = runtime.Spec.Rotor.Hub + new Vector3(side * runtime.Spec.Rotor.Radius * (.6f + .4f * VehicleFx.Random()), 0f, 0f);
        Vector2 at = Display(item, item.body.FarseerBody, runtime, tip);
        float tipSpeed = ConvertUnits.ToDisplayUnits(runtime.State.Power.RotorSpeed * runtime.Spec.Rotor.Radius * runtime.WorldScale) * .25f;
        VehicleFx.Spawn(FxEffect.Debris, at, inherited + new Vector2(-side * tipSpeed, 200f * VehicleFx.Random()), VehicleFx.Random() * MathHelper.TwoPi, .4f + .4f * VehicleFx.Random());
        VehicleFx.Spawn(FxEffect.ImpactSpark, at, inherited + new Vector2(-side * tipSpeed * .5f, 120f), 0, .8f, .9f);
    }
}
