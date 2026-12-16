using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCrashCrew
{
    internal static void ApplyGround(Item vehicle, VostokVehicleComponent tracked, float impulse, Vector2 normal, Vector2 point, Vector2 world)
    {
        if (!VehicleFleetStore.IsAuthoritative || tracked.Spec.Wheeled == null) return;
        var body = vehicle.body.FarseerBody;
        float inertia = BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter);
        for (int seat = 0; seat < tracked.Spec.Geometry.SeatCount; seat++)
        {
            Character crew = VostokVehicleRiderComponent.Occupant(vehicle, seat);
            if (crew is not { Removed: false, IsDead: false, GodMode: false }) continue;
            Vector2 local = VostokVehicleRiderComponent.SeatLocal(vehicle, seat) * (vehicle.Scale / 100);
            local.X *= vehicle.body.Dir;
            Vector2 arm = body.GetWorldPoint(local) - body.WorldCenter;
            Vector2 change = CrashCrewTrauma.VelocityChange(impulse, body.Mass, inertia, point - body.WorldCenter, normal, arm);
            VehicleSeatSpec restraint = tracked.Spec.Geometry.Seats[seat];
            float damage = CrashCrewTrauma.Damage(change, crew.Mass, tracked.ContactDamage.SafeImpactSpeed,
                tracked.Spec.Wheeled.CrewCrushStroke, restraint.CrashStroke, restraint.Restrained,
                tracked.ContactDamage.JoulesPerDamage, tracked.ContactDamage.MaximumImpactDamage);
            if (!(damage > 0)) continue;
            crew.AddDamage(world, new[] { AfflictionPrefab.ImpactDamage.Instantiate(damage), AfflictionPrefab.InternalDamage.Instantiate(damage * .65f) },
                change.Length() >= tracked.ContactDamage.KnockdownSpeed ? Math.Clamp(damage / tracked.ContactDamage.JoulesPerDamage, 0, 2.5f) : 0, true);
        }
        VehicleCrewModules.Refresh(vehicle, tracked.Modules);
    }

    internal static void Apply(Item vehicle, VostokVehicleComponent tracked, in RotorcraftImpact impact, Vector2 contactArm, Vector2 world)
    {
        if (!VehicleFleetStore.IsAuthoritative || tracked.Rotor is not { } runtime || !(impact.Impulse > 0f)) return;
        VehicleGeometry geometry = tracked.Spec.Geometry;
        ref readonly VehicleContactDamageSpec contact = ref tracked.ContactDamage;
        float inertia = runtime.Mass.PlanarInertia(in runtime.State.Attitude);
        for (int seat = 0; seat < geometry.SeatCount; seat++)
        {
            Character crew = VostokVehicleRiderComponent.Occupant(vehicle, seat);
            if (crew is not { Removed: false, IsDead: false, GodMode: false }) continue;
            Vector2 local = VostokVehicleRiderComponent.SeatLocal(vehicle, seat);
            Vector3 modelSeat = geometry.ModelMetres(new Vector3(local, geometry.Seats[seat].SeatDepth));
            Vector3 offset = runtime.WorldModelOffset(modelSeat) / runtime.WorldScale;
            Vector2 change = CrashCrewTrauma.VelocityChange(impact.Impulse, vehicle.body.Mass, inertia, contactArm, impact.Normal, new(offset.X, offset.Y));
            VehicleSeatSpec restraint = geometry.Seats[seat];
            float damage = CrashCrewTrauma.Damage(change, crew.Mass, contact.SafeImpactSpeed, runtime.Spec.Impact.CrushStroke,
                restraint.CrashStroke, restraint.Restrained, contact.JoulesPerDamage, contact.MaximumImpactDamage);
            if (!(damage > 0f)) continue;
            crew.AddDamage(world, new[] { AfflictionPrefab.ImpactDamage.Instantiate(damage), AfflictionPrefab.InternalDamage.Instantiate(damage * .65f),
                AfflictionPrefab.Bleeding.Instantiate(MathF.Min(100f, damage * .45f)) },
                change.Length() >= contact.KnockdownSpeed ? Math.Clamp(damage / contact.JoulesPerDamage, 0f, 2.5f) : 0f, true);
        }
        VehicleCrewModules.Refresh(vehicle, tracked.Modules);
    }
}
