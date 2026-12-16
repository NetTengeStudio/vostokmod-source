using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal enum VehicleAmmunitionType : byte
{
    Safe = 0,
    Apfsds = 1,
    HighExplosive = 2,
    Heat = 3
}

internal enum VehicleRodMaterial : byte { Default = 0, TungstenAlloy = 1, DepletedUranium = 2, Steel = 3 }

internal enum VehicleImpactOutcome : byte
{
    Invalid = 0,
    Ricochet = 1,
    Stopped = 2,
    Penetrated = 3,
    Detonated = 4
}

internal readonly struct VehicleProjectileSpec
{
    internal readonly VehicleAmmunitionType Type;
    internal readonly float MassKg;
    internal readonly float CaliberMeters;
    internal readonly float MuzzleVelocityMetersPerSecond;
    internal readonly float ReferenceMuzzleVelocityMetersPerSecond;
    internal readonly float NominalMuzzleVelocityMetersPerSecond;
    internal readonly float ReferenceMach;
    internal readonly float VelocitySigma;
    internal readonly float ArmingDistanceMetres;
    internal readonly VehicleRodMaterial Rod;
    internal readonly float SpeedScale;
    internal readonly float BallisticCoefficient;
    internal readonly float GravityScale;
    internal readonly float ReferencePenetrationMm;
    internal readonly float RicochetStartDegrees;
    internal readonly float RicochetCertainDegrees;
    internal readonly float NormalizationDegrees;
    internal readonly float RicochetEnergyRetention;
    internal readonly float ExplosiveMassKg, BlastMassKg;
    internal readonly float ExplosionRadiusDisplay;
    internal readonly float ShapedChargeEnergyFraction;
    internal readonly float LifetimeSeconds;
    internal readonly float MaximumRangeMetres;
    internal readonly float DispersionRadians;
    internal readonly VehicleBlastSpec Blast;

    internal VehicleProjectileSpec(VehicleAmmunitionType type, float massKg, float caliberMeters,
        float muzzleVelocityMetersPerSecond, float ballisticCoefficient, float gravityScale,
        float referencePenetrationMm, float ricochetStartDegrees, float ricochetCertainDegrees,
        float normalizationDegrees, float ricochetEnergyRetention, float explosiveMassKg,
        float explosionRadiusDisplay, float shapedChargeEnergyFraction = .35f, float lifetimeSeconds = 5f,
        VehicleBlastSpec blast = default, float worldScale = 1f, float maximumRangeMetres = float.PositiveInfinity,
        float dispersionMilliradians = 0f, float velocitySigma = -1f, float armingDistanceMetres = -1f,
        VehicleRodMaterial rod = VehicleRodMaterial.Default)
    {
        float scale = float.IsFinite(worldScale) && worldScale > 0 ? worldScale : 1f;
        Type = type;
        MassKg = massKg;
        CaliberMeters = caliberMeters;
        ReferenceMuzzleVelocityMetersPerSecond = muzzleVelocityMetersPerSecond;
        NominalMuzzleVelocityMetersPerSecond = muzzleVelocityMetersPerSecond;
        ReferenceMach = ProjectileAerodynamics.ReferenceMach(muzzleVelocityMetersPerSecond);
        SpeedScale = MathF.Sqrt(scale);
        VelocitySigma = velocitySigma >= 0f ? velocitySigma : type == VehicleAmmunitionType.Apfsds ? .0025f : .0035f;
        ArmingDistanceMetres = armingDistanceMetres >= 0f ? armingDistanceMetres : type == VehicleAmmunitionType.HighExplosive ? 30f : 0f;
        Rod = rod == VehicleRodMaterial.Default ? VehicleRodMaterial.TungstenAlloy : rod;
        MuzzleVelocityMetersPerSecond = muzzleVelocityMetersPerSecond * SpeedScale;
        BallisticCoefficient = ballisticCoefficient * scale;
        GravityScale = gravityScale;
        ReferencePenetrationMm = referencePenetrationMm;
        RicochetStartDegrees = ricochetStartDegrees;
        RicochetCertainDegrees = ricochetCertainDegrees;
        NormalizationDegrees = normalizationDegrees;
        RicochetEnergyRetention = ricochetEnergyRetention;
        ExplosiveMassKg = explosiveMassKg;
        BlastMassKg = explosiveMassKg * (type == VehicleAmmunitionType.Heat ? 1f - Math.Clamp(shapedChargeEnergyFraction, 0f, 1f) : 1f);
        ExplosionRadiusDisplay = MathF.Max(explosionRadiusDisplay, VehicleBlastMath.MinimumDamageRadiusDisplay(BlastMassKg));
        ShapedChargeEnergyFraction = shapedChargeEnergyFraction;
        LifetimeSeconds = lifetimeSeconds;
        MaximumRangeMetres = maximumRangeMetres * scale;
        DispersionRadians = dispersionMilliradians * .001f / scale;
        Blast = blast.Specified ? blast : VehicleBlastSpec.For(type);
    }

    private VehicleProjectileSpec(in VehicleProjectileSpec source, float velocityFactor)
    {
        this = source;
        MuzzleVelocityMetersPerSecond = source.MuzzleVelocityMetersPerSecond * velocityFactor;
        ReferenceMuzzleVelocityMetersPerSecond = source.ReferenceMuzzleVelocityMetersPerSecond * velocityFactor;
    }

    internal VehicleProjectileSpec Charged(float velocityFactor) =>
        velocityFactor >= 1 || !float.IsFinite(velocityFactor) || velocityFactor <= 0 ? this : new VehicleProjectileSpec(in this, velocityFactor);

    internal VehicleProjectileSpec WithVelocityFactor(float velocityFactor) =>
        !float.IsFinite(velocityFactor) || velocityFactor <= 0 || velocityFactor == 1 ? this : new VehicleProjectileSpec(in this, velocityFactor);

    internal float RealDistance(float scaledMetres) => scaledMetres / (SpeedScale * SpeedScale);

    internal float PenetrationAt(float flightSpeed)
    {
        float real = flightSpeed / SpeedScale;
        return Type switch
        {
            VehicleAmmunitionType.Heat => ReferencePenetrationMm,
            VehicleAmmunitionType.Apfsds => ReferencePenetrationMm * Damage.RodPenetration.Scale(Rod, NominalMuzzleVelocityMetersPerSecond, real),
            _ => ReferencePenetrationMm * MathF.Pow(MathF.Max(0f, real / MathF.Max(1f, NominalMuzzleVelocityMetersPerSecond)), 1.43f)
        };
    }

    internal float RealEnergy(float flightEnergy)
    {
        float ratio = ReferenceMuzzleVelocityMetersPerSecond / MathF.Max(.001f, MuzzleVelocityMetersPerSecond);
        return flightEnergy * ratio * ratio;
    }
}

internal readonly struct VehicleImpactSolution
{
    internal readonly VehicleImpactOutcome Outcome;
    internal readonly float EncounterAngleDegrees;
    internal readonly float EffectiveArmorMm;
    internal readonly float AvailablePenetrationMm;
    internal readonly float ResidualEnergyJoules;
    internal readonly float RicochetProbability;
    internal readonly Vector2 ExitVelocity;

    internal VehicleImpactSolution(VehicleImpactOutcome outcome, float encounterAngleDegrees,
        float effectiveArmorMm, float availablePenetrationMm, float residualEnergyJoules,
        float ricochetProbability, Vector2 exitVelocity)
    {
        Outcome = outcome;
        EncounterAngleDegrees = encounterAngleDegrees;
        EffectiveArmorMm = effectiveArmorMm;
        AvailablePenetrationMm = availablePenetrationMm;
        ResidualEnergyJoules = residualEnergyJoules;
        RicochetProbability = ricochetProbability;
        ExitVelocity = exitVelocity;
    }
}

internal static class VehicleBallistics
{
    internal static float ImpulseFromEnergy(float energyJoules, float contactSpeed, float effectiveInverseMass)
    {
        if (!float.IsFinite(energyJoules) || energyJoules <= 0 || !float.IsFinite(contactSpeed) ||
            !float.IsFinite(effectiveInverseMass) || effectiveInverseMass <= 0) return 0;
        double root = Math.Sqrt((double)contactSpeed * contactSpeed + 2d * effectiveInverseMass * energyJoules);

        return (float)(contactSpeed > 0 ? 2d * energyJoules / (root + contactSpeed) :
            Math.Sqrt(2d * energyJoules / effectiveInverseMass));
    }
    internal const float FixedStepSeconds = 1f / 120f;
    internal const float MaximumFlightSeconds = 120f;
    internal const float GravityMetersPerSecondSquared = 9.82f;

    internal static VehicleImpactSolution ResolveImpact(in VehicleProjectileSpec projectile,
        Vector2 velocityMetersPerSecond, Vector2 outwardNormal, float nominalArmorMm,
        float deterministicUnit, float penetrationScale = 1f)
    {
        if (projectile.Type == VehicleAmmunitionType.Safe) return default;
        Damage.Penetrator penetrator = Damage.Penetrator.Shell(in projectile, velocityMetersPerSecond.Length());
        return Damage.ArmorSolver.Impact(in penetrator, velocityMetersPerSecond, outwardNormal, nominalArmorMm, deterministicUnit, penetrationScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void IntegrateFixed(ref Vector2 positionMeters, ref Vector2 velocityMetersPerSecond,
        in VehicleProjectileSpec projectile, in VehicleAir air, float stepSeconds,
        out Vector2 sweptFrom, out Vector2 sweptTo)
    {
        sweptFrom = positionMeters;
        if (!float.IsFinite(stepSeconds) || stepSeconds <= 0f || stepSeconds > 0.1f ||
            !Finite(positionMeters) || !Finite(velocityMetersPerSecond))
        {
            sweptTo = positionMeters;
            return;
        }

        float halfGravity = GravityMetersPerSecondSquared * projectile.GravityScale * stepSeconds * .5f;
        Vector2 midpointVelocity = velocityMetersPerSecond;
        midpointVelocity.Y -= halfGravity;
        Vector2 wind = Finite(air.Wind) ? air.Wind : Vector2.Zero;
        Vector2 relative = midpointVelocity - wind;
        float speedSquared = relative.LengthSquared();
        float displacementSeconds = stepSeconds;
        float retainedVelocity = 1f;
        if (speedSquared > 0.000001f)
        {
            float speed = MathF.Sqrt(speedSquared);
            float density = float.IsFinite(air.Density) ? Math.Clamp(air.Density, 0f, 1200f) : 0f;
            float shape = air.Liquid || !(air.SoundSpeed > 1f) ? 1f : ProjectileAerodynamics.Shape(air.Mach(speed, projectile.SpeedScale), projectile.ReferenceMach);
            float area = MathF.PI * projectile.CaliberMeters * projectile.CaliberMeters * 0.25f;
            float rate = .5f * density * area * speed * shape /
                (MathF.Max(.05f, projectile.BallisticCoefficient) * MathF.Max(.01f, projectile.MassKg));
            float dragStep = rate * stepSeconds;
            retainedVelocity = 1f / (1f + dragStep);
            displacementSeconds *= dragStep > .0001f ? MathF.Log(1f + dragStep) / dragStep :
                1f - dragStep * .5f + dragStep * dragStep / 3f;
        }
        positionMeters += wind * stepSeconds + relative * displacementSeconds;
        velocityMetersPerSecond = wind + relative * retainedVelocity;
        velocityMetersPerSecond.Y -= halfGravity;
        sweptTo = positionMeters;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float ExplosionFalloff(float distance, float radius)
    {
        if (!float.IsFinite(distance) || !float.IsFinite(radius) || radius <= 0f || distance >= radius) { return 0f; }
        float t = 1f - Math.Clamp(distance / radius, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);
}
