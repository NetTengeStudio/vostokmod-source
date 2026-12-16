using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal static class ArmorStrike
{
    internal const byte ScreenIntensity = 96;
    internal const byte BentIntensity = 48;

    internal static ArmorTarget Target(VostokVehicleComponent tracked, VehicleModuleState modules) =>
        new(tracked.ActiveDamageZones, tracked.AddOns, modules, tracked.ArmorWear, in tracked.Rules, tracked.TurretDetached);

    internal static StrikeReport Strike(Item vehicle, VostokVehicleComponent tracked, VehicleModuleState modules, in Penetrator penetrator,
        Vector2 impactWorld, Vector2 relativeVelocity, Vector2 collisionNormal, bool gunHit, uint seed, Character attacker)
    {
        ArmorTarget target = Target(tracked, modules);
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        float hull = VehicleAspect.FlankChance(geometry.LengthMetres, geometry.WidthMetres, VehicleAspect.Yaw(tracked.Steering.Heading));
        float turret = VehicleAspect.FlankChance(geometry.LengthMetres, geometry.WidthMetres, VehicleAspect.Yaw(tracked.Tactical.WorldTurretYaw));
        StrikeReport report = ArmorSolver.Strike(in target, in penetrator, DamageSpace.Point(vehicle, impactWorld),
            DamageSpace.Direction(vehicle, relativeVelocity), relativeVelocity, collisionNormal, gunHit, seed, null, hull, turret);
        if (tracked.Rotor is { } rotor && report.Outcome == VehicleImpactOutcome.Penetrated &&
            report.Zone is VehicleModuleId.FuelTank or VehicleModuleId.Engine or VehicleModuleId.SecondEngine)
        {
            float residual = Math.Clamp(report.ResidualMm / MathF.Max(1f, report.ResidualMm + report.EffectiveArmorMm), 0f, 1f);
            Rotorcraft.RotorcraftWreck.ObserveHeat(rotor.Spec.Wreck, ref rotor.Wreck, penetrator.StrikeJoules * residual);
        }
        Apply(vehicle, tracked, in report, impactWorld, Outward(collisionNormal, relativeVelocity), attacker);
        return report;
    }

    internal static void Blast(Item vehicle, VostokVehicleComponent tracked, VehicleModuleState modules, in VehicleProjectileSpec spec,
        Vector2 worldPoint, Vector2 worldIncoming, float falloff, bool gunHit)
    {
        ArmorTarget target = Target(tracked, modules);
        float stripRadius = spec.ExplosionRadiusDisplay * .3f * falloff / MathF.Max(.001f, vehicle.Scale);
        StrikeReport report = ArmorSolver.Blast(in target, spec.Blast.FragmentPenetrationMm, DamageSpace.Point(vehicle, worldPoint),
            DamageSpace.Direction(vehicle, worldIncoming), falloff, stripRadius, gunHit);
        Apply(vehicle, tracked, in report, worldPoint, -worldIncoming, null);
    }

    internal static void Foreign(Item vehicle, VostokVehicleComponent tracked, VehicleModuleState modules, float penetrationMm,
        float weight, Vector2 impactWorld, Vector2 worldDirection, uint seed, Character attacker)
    {
        Penetrator penetrator = Penetrator.Foreign(penetrationMm, weight, 0f);
        Strike(vehicle, tracked, modules, in penetrator, impactWorld, worldDirection, -worldDirection, false, seed, attacker);
    }

    private static Vector2 Outward(Vector2 normal, Vector2 velocity) => Vector2.Dot(normal, velocity) > 0 ? -normal : normal;

    private static void Apply(Item vehicle, VostokVehicleComponent tracked, in StrikeReport report, Vector2 impactWorld, Vector2 outward,
        Character attacker)
    {
        ulong changed = report.AddOnsLost | report.AddOnsDamaged;
        if (changed != 0)
        {
            byte kind = report.AddOnInitiated ? byte.MaxValue : report.AddOnsLost != 0 ? ScreenIntensity : BentIntensity;
            VehicleImpactChannel.Emit(vehicle.ID, impactWorld, VehicleCosmeticEventKind.AddOn, VehicleImpactChannel.PackAngle(outward), kind);
        }
        CrewWounds.Apply(vehicle, in report.Crew, impactWorld, in tracked.Rules, attacker);
        if (report.Concussion > 0f) Concuss(vehicle, tracked, impactWorld, report.Concussion);
        float before = vehicle.Condition;
        if (report.HullDamage > 0f && float.IsFinite(report.HullDamage)) vehicle.Condition = MathF.Max(0f, vehicle.Condition - report.HullDamage);
        if (report.TurretBlownOff && !tracked.TurretDetached)
        {
            VehicleCookoff.Blow(vehicle, tracked, vehicle.GetComponent<VostokVehicleWeaponComponent>()?.TotalCount ?? 1);
        }
        Plugin.AccountVehicleCondition(vehicle, before);
    }

    private static void Concuss(Item vehicle, VostokVehicleComponent tracked, Vector2 impactWorld, float severity)
    {
        for (int seat = 0; seat < tracked.Spec.Geometry.SeatCount; seat++)
        {
            if (VostokVehicleRiderComponent.Occupant(vehicle, seat) is not { } crew) continue;
            float metres = Vector2.Distance(impactWorld, crew.WorldPosition) / 100f;
            tracked.Tactical.Concuss(seat, Math.Clamp(severity / (1f + metres), 0f, 1f));
        }
    }
}
