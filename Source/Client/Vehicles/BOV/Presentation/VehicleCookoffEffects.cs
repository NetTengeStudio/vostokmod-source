using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal struct VehicleCookoffEffects
{
    private const float ColumnSeconds = 40f, LateTransition = .6f;
    private float age, reported, emission;
    private bool observing;

    internal void Update(Item item, VostokVehicleComponent tracked, float dt, bool visible)
    {
        VehicleTacticalState state = tracked.Tactical;
        if (state.CookoffAge < 0 || item.body is not { } body) { observing = false; state.PresentedCookoffStage = 0; return; }
        VehicleTacticalSpec spec = tracked.Spec.Geometry.Tactical;
        if (!observing)
        {
            observing = true; age = reported = state.CookoffAge; emission = 0;
            if (age - VehicleCookoff.StageSeconds(spec, state.CookoffStage) > LateTransition)
                state.PresentedCookoffStage = Math.Max(state.PresentedCookoffStage, state.CookoffStage);
        }
        if (state.CookoffAge != reported) age = reported = state.CookoffAge;
        else age = MathF.Min(60, age + dt);

        if (!visible)
        {
            state.PresentedCookoffStage = Math.Max(state.PresentedCookoffStage, state.CookoffStage);
            emission = 0;
            return;
        }
        Present(item, tracked, state.CookoffStage, age, false);
        Vector2 ring = ExplosionEffect.Ring(item, item.WorldPosition, out Vector2 up, out Vector2 along);
        float charge = Math.Clamp(MathF.Cbrt(Math.Max(1, state.CookoffRounds)) / 3.5f, .3f, 1.3f);
        bool submerged = item.InWater;
        int stage = state.CookoffStage;

        Vector2 inherited = ConvertUnits.ToDisplayUnits(body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero));
        float rate, strength = 1;
        if (stage == 0) rate = 10 + 14 * charge;
        else if (stage == 1) rate = 26 + 30 * charge;
        else
        {
            strength = 1 - Math.Clamp((age - spec.CookoffTurretSeconds) / ColumnSeconds, 0, 1);
            if (strength <= 0) return;
            rate = (6 + 9 * charge) * strength;
        }
        rate *= VehicleFx.Quality == 0 ? .4f : VehicleFx.Quality == 1 ? .7f : 1;
        emission += rate * MathF.Min(dt, .1f);
        for (; emission >= 1; emission--)
        {
            if (submerged) { VehicleFx.Native("bovexhauststeam", ring, inherited + up * 60); continue; }
            if (stage == 0) ExplosionEffect.Smoulder(item, ring, up, along, inherited, Math.Clamp(age / MathF.Max(.05f, spec.CookoffVentSeconds), 0, 1));
            else if (stage == 1) ExplosionEffect.Torch(item, ring, up, along, inherited, charge);
            else ExplosionEffect.Column(item, ring, up, along, inherited, strength);
        }
        if (stage >= 2 && strength > .3f) VehicleVfx.SustainFireLight(item, ring + up * 30, strength * (1 + charge * .5f));
    }

    internal static bool Present(Item item, VostokVehicleComponent tracked, int reached, float age, bool announced)
    {
        VehicleTacticalState state = tracked.Tactical;
        if (reached <= state.PresentedCookoffStage || item.body == null) return false;
        VehicleTacticalSpec spec = tracked.Spec.Geometry.Tactical;
        Vector2 ring = ExplosionEffect.Ring(item, item.WorldPosition, out Vector2 up, out Vector2 along);
        bool detonated = false;
        for (int stage = state.PresentedCookoffStage + 1; stage <= reached; stage++)
        {
            if (!announced && age - VehicleCookoff.StageSeconds(spec, stage) > LateTransition) continue;
            if (stage == 1) ExplosionEffect.Vent(ring, up);
            else if (stage == 2) { ExplosionEffect.Detonation(item, ring, up, along, item.InWater); detonated = true; }
            else if (state.CookoffRounds > 1) ExplosionEffect.Secondary(item, ring, up, along);
        }
        state.PresentedCookoffStage = reached;
        return detonated;
    }
}
