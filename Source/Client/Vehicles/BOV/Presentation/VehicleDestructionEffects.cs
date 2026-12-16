using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleDestructionEffects
{
    private sealed class Source
    {
        private Item owner;
        private double observedAt = double.NaN;
        internal EffectAnchor Frame;

        internal Source(Item owner, EffectAnchor frame) { this.owner = owner; Frame = frame; }

        internal void Refresh(double time)
        {
            if (observedAt == time) return;
            observedAt = time;
            if (owner is { Removed: false, body: not null })
            {
                Vector2 origin = ExplosionEffect.Ring(owner, Frame.Origin, out Vector2 up, out Vector2 along);
                Frame = new EffectAnchor(origin, up, along, owner.InWater);
            }
            else owner = null;
        }
    }

    private struct Pop { internal Source Source; internal Vector2 Offset; internal float Delay, Scale; }
    private static readonly DenseBuffer<Pop> Pops = new(32);

    internal static DestructionState StateOf(Item vehicle, float size, bool detonation, int load = -1)
    {
        uint seed = vehicle == null ? 1u : vehicle.ID;
        if (load >= 0) return DestructionState.Unpack(size, (byte)load, detonation, seed);
        float fuel = .5f, propellant = .5f;
        if (vehicle != null && VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState state))
        {
            fuel = state.FuelPercent / 255f;
            propellant = (state.Rounds1 + state.Rounds2 + state.Rounds3) / (float)Math.Max(1, StowedRounds(vehicle));
        }
        else if (vehicle?.GetComponent<VostokVehicleWeaponComponent>() is { } weapon)
        {
            propellant = weapon.TotalCount / (float)Math.Max(1, weapon.StowedLimit);
            if (vehicle.GetComponent<VostokVehicleFuelComponent>() is { } tank) fuel = tank.Fraction;
        }
        if (detonation && vehicle?.GetComponent<VostokVehicleComponent>() is { } tracked)
            propellant = MathF.Max(propellant, tracked.Tactical.CookoffRounds / (float)Math.Max(1, StowedRounds(vehicle)));
        return new DestructionState(size, fuel, propellant, detonation, seed);
    }

    private static int StowedRounds(Item vehicle) =>
        VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition) ? definition.StowedRounds : 40;

    internal static float HalfLength(Item vehicle) =>
        vehicle == null ? 300f : (VehicleGeometry.For(vehicle).RearExtent - VehicleGeometry.For(vehicle).FrontExtent) * .5f * vehicle.Scale;

    internal static void Begin(Item vehicle, Vector2 centre, byte signature, byte load)
    {
        if (vehicle?.Prefab.Identifier == "bovc4310" && !vehicle.InWater)
        {
            float fuel = StateOf(vehicle, 1, false, load).Fuel;
            FxSpectacle.DieselFire(VehicleFx.Emitter, centre, fuel);
            VehicleFx.Particles?.Shock(centre, 480, 950);
            VehicleVfx.AddFlash(centre, 1600, new Color(255, 246, 190), .05f);
            VehicleVfx.AddFlash(centre, 950, new Color(255, 138, 46), .44f);
            return;
        }
        Vector2 ring = ExplosionEffect.Ring(vehicle, centre, out Vector2 up, out Vector2 along);
        Vector2 carried = vehicle?.body is { } body ? ConvertUnits.ToDisplayUnits(body.LinearVelocity) : Vector2.Zero;
        FxSpectacle.StructuralLoss(VehicleFx.Emitter, vehicle != null ? ring : centre, up, along, carried, HalfLength(vehicle), vehicle?.InWater == true);
    }

    internal static void Stage(Item vehicle, Vector2 ring, Vector2 up, Vector2 along, in DestructionProfile profile)
    {
        float halfLength = HalfLength(vehicle);
        FxSpectacle.Destruction(VehicleFx.Emitter, ring, up, along, halfLength, in profile);
        VehicleFx.Particles?.Shock(ring, profile.ShockRadius * VehicleWorldScale.Range * 100f * 1.5f, 500f + 60f * MathF.Cbrt(profile.TntKg));
        float light = MathF.Cbrt(profile.TntKg + profile.BurnedKg);
        VehicleVfx.AddFlash(ring, 1300 * light, new Color(255, 200, 110), .25f + .1f * profile.FireballSeconds);
        VehicleVfx.AddFlash(ring + up * 120, 800 * light, new Color(255, 150, 60), .5f + .45f * profile.FireballSeconds);
        Source source = profile.Pops > 0 ? new Source(vehicle, new EffectAnchor(ring, up, along, vehicle?.InWater == true)) : null;
        float time = .2f;
        for (int i = 0; i < profile.Pops; i++)
        {
            time += profile.PopSeconds / Math.Max(1, profile.Pops) * (.4f + 1.2f * VehicleFx.Random()) * (.6f + .8f * i / Math.Max(1, profile.Pops));
            Pops.Add(new Pop { Source = source,
                Offset = new Vector2((VehicleFx.Random() * 2 - 1) * halfLength * .8f, 20 + VehicleFx.Random() * 120),
                Delay = time, Scale = .6f + .6f * VehicleFx.Random() });
        }
    }

    internal static void Update(float dt)
    {
        if (Pops.Count == 0 || !float.IsFinite(dt) || dt <= 0) return;
        for (int i = 0; i < Pops.Count;)
        {
            ref Pop pop = ref Pops.At(i);
            pop.Source.Refresh(Timing.TotalTime);
            pop.Delay -= dt;
            if (pop.Delay > 0) { i++; continue; }
            EffectAnchor frame = pop.Source.Frame;
            Vector2 point = frame.Point(pop.Offset);
            if (!frame.Submerged)
            {
                FxSpectacle.Pop(VehicleFx.Emitter, point, frame.Up, pop.Scale);
                VehicleVfx.AddFlash(point, 2800 * pop.Scale, new Color(255, 175, 80), .22f);
                VehicleImpactAudio.PlayPop(point, .55f + .45f * pop.Scale);
            }
            Pops.RemoveAt(i);
        }
    }

    internal static void Reset() => Pops.Clear();

    internal struct WreckFire
    {
        private FxCompositions.FireState engine, tank, rack;
        private bool known;
        private DestructionProfile profile;
        private float propellant;

        internal void Update(Item item, VostokVehicleComponent tracked, float dt)
        {
            if (item.body is not { } body || item.Condition > 0 || item.InWater || !VehicleMotionChannel.IsBurning(item) || dt <= 0) return;
            float age = tracked.Tactical.WreckAge;
            if (!known)
            {
                DestructionState load = StateOf(item, Math.Clamp(MathF.Cbrt(Math.Max(1000f, ReferenceMass(item)) / 46000f), .45f, 1.4f), false);
                profile = new DestructionProfile(load); propellant = load.Propellant; known = true;
            }
            float intensity = .3f + .7f * (VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState state)
                ? state.FuelPercent / 255f : item.GetComponent<VostokVehicleFuelComponent>()?.Fraction ?? 0f);
            if (intensity <= .02f || tracked.FireSuppressed) return;
            float cook = tracked.Tactical.CookoffAge >= 0 && tracked.Tactical.CookoffStage >= 2 ? .5f : 1f;
            Vector2 up = VehiclePoseSockets.Up(item);
            float size = Math.Clamp(MathF.Cbrt(Math.Max(1000f, ReferenceMass(item)) / 46000f), .5f, 1.3f);
            if (item.Prefab.Identifier == "bovc4310")
            {
                // WreckCenter is the high flash origin. The sustained fire rises
                // from the damage socket inside the deformed body, below the lip.
                Vector2 vent = VehicleAccessGeometry.World(item, tracked.EngineDamageEmitter);
                Vector2 motion = ConvertUnits.ToDisplayUnits(body.FarseerBody.GetLinearVelocityFromWorldPoint(
                    ConvertUnits.ToSimUnits(vent) - (item.Submarine?.SimPosition ?? Vector2.Zero)) +
                    (item.Submarine?.Velocity ?? Vector2.Zero));
                float heat = (.45f + .26f * intensity) * (1f - .6f * Math.Clamp(age / 60f, 0, 1));
                FxCompositions.SectionFire(VehicleFx.Emitter, ref tank, vent, up, motion, heat, .94f, dt, true,
                    span: tracked.Spec.Geometry.HullHeight * item.Scale * .44f);
                VehicleVfx.SustainFireLight(item, vent + up * 24, heat, (byte)((int)VehicleModuleId.FuelTank + 1));
                return;
            }
            float decay = MathF.Max(0, 1 - age / profile.FireSeconds);
            Burn(item, tracked, VehicleModuleId.Engine, ref engine, tracked.EngineDamageEmitter, up, .35f * intensity * decay, size, dt);
            Burn(item, tracked, VehicleModuleId.FuelTank, ref tank, Vector2.Zero, up, intensity * decay, size, dt);
            if (!tracked.TurretDetached || !VehicleCrewModules.TurretMounted(tracked.Spec.Geometry, VehicleModuleId.AmmunitionRack))
                Burn(item, tracked, VehicleModuleId.AmmunitionRack, ref rack, Vector2.Zero, up, propellant * cook * decay, size, dt);
        }

        private static void Burn(Item item, VostokVehicleComponent tracked, VehicleModuleId module, ref FxCompositions.FireState state,
            Vector2 fallback, Vector2 up, float heat, float size, float dt)
        {
            if (!(heat > 0)) return;
            Vector2 source = tracked.ModuleWorldCenter(module, fallback);
            Vector2 inherited = ConvertUnits.ToDisplayUnits(item.body.FarseerBody.GetLinearVelocityFromWorldPoint(
                ConvertUnits.ToSimUnits(source) - (item.Submarine?.SimPosition ?? Vector2.Zero)) + (item.Submarine?.Velocity ?? Vector2.Zero));
            FxCompositions.SectionFire(VehicleFx.Emitter, ref state, source, up, inherited, heat, size, dt, module != VehicleModuleId.AmmunitionRack, FxEffect.FlameTongue);
            VehicleVfx.SustainFireLight(item, source + up * 20 * size, heat * size, (byte)((int)module + 1));
        }

        private static float ReferenceMass(Item item) =>
            VehicleProjectileCatalog.TryGetVehicle(item.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition) ? definition.MassKg : 30000f;
    }
}
