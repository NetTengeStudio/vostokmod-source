using System;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Damage;

internal readonly struct Penetrator
{
    internal const float ReferenceMassKg = 4.5f;
    internal const float ReferenceChargeKg = 1.6f;
    internal const float MaximumLethality = 1.25f, MinimumLethality = .004f;

    internal readonly PenetratorKind Kind;
    internal readonly float PenetrationMm;
    internal readonly float MassKg;
    internal readonly float ExplosiveKg;
    internal readonly float Lethality;
    internal readonly float CrewWoundVitality;
    internal readonly float StrikeJoules;
    internal readonly float JetJoules;
    internal readonly float RicochetStartDegrees, RicochetCertainDegrees, NormalizationDegrees, RicochetRetention;
    internal readonly bool DetonatesOnContact;

    internal Penetrator(PenetratorKind kind, float penetrationMm, float massKg, float explosiveKg, float lethality, float crewWoundVitality,
        float strikeJoules, float jetJoules, float ricochetStartDegrees, float ricochetCertainDegrees, float normalizationDegrees,
        float ricochetRetention, bool detonatesOnContact)
    {
        Kind = kind; PenetrationMm = Finite(penetrationMm); MassKg = Finite(massKg); ExplosiveKg = Finite(explosiveKg);
        Lethality = Math.Clamp(Finite(lethality), 0f, MaximumLethality); CrewWoundVitality = Finite(crewWoundVitality);
        StrikeJoules = Finite(strikeJoules); JetJoules = Finite(jetJoules);
        RicochetStartDegrees = ricochetStartDegrees; RicochetCertainDegrees = ricochetCertainDegrees;
        NormalizationDegrees = normalizationDegrees; RicochetRetention = ricochetRetention; DetonatesOnContact = detonatesOnContact;
    }

    internal Penetrator Scaled(float factor)
    {
        float f = Math.Clamp(Finite(factor), 0f, 1f);
        return f >= 1f ? this : new Penetrator(Kind, PenetrationMm * f, MassKg, ExplosiveKg, Lethality * f, CrewWoundVitality, StrikeJoules, JetJoules * f * f,
            RicochetStartDegrees, RicochetCertainDegrees, NormalizationDegrees, RicochetRetention, DetonatesOnContact);
    }

    internal static float MassLethality(float massKg) =>
        Math.Clamp(MathF.Pow(MathF.Max(0f, massKg) / ReferenceMassKg, 2f / 3f), MinimumLethality, MaximumLethality);

    internal static Penetrator Shell(in VehicleProjectileSpec spec, float speed, bool armed = true)
    {
        PenetratorKind kind = VehiclePenetrator.For(spec.Type);
        bool jet = spec.Type == VehicleAmmunitionType.Heat;
        float penetration = spec.PenetrationAt(speed);
        float lethality = jet ? Math.Clamp(MathF.Pow(spec.ExplosiveMassKg / ReferenceChargeKg, 2f / 3f), MinimumLethality, MaximumLethality)
            : MassLethality(spec.MassKg);
        return new Penetrator(kind, penetration, spec.MassKg, spec.ExplosiveMassKg, lethality, 0f,
            jet ? 0f : spec.RealEnergy(.5f * spec.MassKg * speed * speed),
            jet ? spec.ExplosiveMassKg * 4_184_000f * spec.ShapedChargeEnergyFraction : 0f,
            spec.RicochetStartDegrees, spec.RicochetCertainDegrees, spec.NormalizationDegrees, spec.RicochetEnergyRetention,
            spec.Type == VehicleAmmunitionType.HighExplosive && armed);
    }

    internal static Penetrator Bullet(float massKg, float muzzleSpeed, float penetrationMm, float damage, float energyFraction)
    {
        float e = Math.Clamp(energyFraction, 0f, 1f);
        return new Penetrator(PenetratorKind.Kinetic, penetrationMm * MathF.Pow(e, .7f), massKg, 0f, MassLethality(massKg), damage * e,
            .5f * massKg * muzzleSpeed * muzzleSpeed * e, 0f, 60f, 84f, 5f, .45f, false);
    }

    internal static Penetrator Foreign(float penetrationMm, float weight, float joules)
    {
        float w = Math.Clamp(weight, 0f, 1f);
        float lethality = Math.Clamp(penetrationMm / 500f, .01f, 1f) * w;
        return new Penetrator(PenetratorKind.Kinetic, penetrationMm, 0f, 0f, lethality, 0f, joules * w, 0f, 90f, 90f, 0f, 0f, false);
    }

    private static float Finite(float value) => float.IsFinite(value) ? value : 0f;
}
