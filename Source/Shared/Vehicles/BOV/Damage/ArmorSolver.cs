using System;
using System.Runtime.CompilerServices;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal readonly ref struct ArmorTarget
{
    internal readonly ReadOnlySpan<VehicleHitZone> Zones;
    internal readonly ReadOnlySpan<AddOnSection> AddOns;
    internal readonly VehicleModuleState Modules;
    internal readonly ArmorWear Wear;
    internal readonly DamageRules Rules;
    internal readonly bool TurretDetached;

    internal ArmorTarget(ReadOnlySpan<VehicleHitZone> zones, ReadOnlySpan<AddOnSection> addOns, VehicleModuleState modules, ArmorWear wear,
        in DamageRules rules, bool turretDetached)
    {
        Zones = zones; AddOns = turretDetached ? ReadOnlySpan<AddOnSection>.Empty : addOns; Modules = modules; Wear = wear; Rules = rules;
        TurretDetached = turretDetached;
    }

    internal float WearFactor(VehicleModuleId module) => Wear?.Factor(module) ?? 1f;
}

internal struct StrikeReport
{
    internal VehicleImpactOutcome Outcome;
    internal VehicleModuleId Zone;
    internal Vector2 ExitVelocity;
    internal float HullDamage, Concussion, EffectiveArmorMm, ResidualMm;
    internal CrewHits Crew;
    internal int AddOn;
    internal ulong AddOnsLost, AddOnsDamaged;
    internal bool AddOnInitiated, TurretBlownOff;
    internal BreachKind Breach;
    internal bool Flank;
}

internal static class ArmorSolver
{
    private const float MinimumExitPenetrationMm = 40f;
    private const float BackFaceRatio = .85f;
    private const float TurretBlowOffExplosiveKg = 5f;
    private const float DegreesPerRadian = 180f / MathF.PI;

    internal static VehicleImpactSolution Impact(in Penetrator p, Vector2 velocity, Vector2 outwardNormal, float nominalArmorMm,
        float deterministicUnit, float penetrationScale = 1f)
    {
        float speedSquared = velocity.LengthSquared();
        float normalSquared = outwardNormal.LengthSquared();
        if (!float.IsFinite(speedSquared) || speedSquared <= .0001f || !float.IsFinite(normalSquared) || normalSquared <= .0001f ||
            !float.IsFinite(nominalArmorMm) || nominalArmorMm <= 0f) return default;
        float speed = MathF.Sqrt(speedSquared);
        Vector2 direction = velocity * (1f / speed);
        Vector2 normal = outwardNormal * (1f / MathF.Sqrt(normalSquared));
        if (Vector2.Dot(direction, normal) > 0f) normal = -normal;
        float cosine = Math.Clamp(-Vector2.Dot(direction, normal), 0f, 1f);
        float rawAngle = MathF.Acos(cosine) * DegreesPerRadian;
        float normalizedAngle = MathF.Max(0f, rawAngle - p.NormalizationDegrees);
        float normalizedCosine = MathF.Max(.08715574f, MathF.Cos(normalizedAngle / DegreesPerRadian));
        float effectiveArmor = nominalArmorMm / normalizedCosine;
        float penetration = penetrationScale * p.PenetrationMm;
        float ricochet = RicochetProbability(rawAngle, p.RicochetStartDegrees, p.RicochetCertainDegrees) *
            Math.Clamp(effectiveArmor / MathF.Max(1f, penetration), 0f, 1f);
        float random = float.IsFinite(deterministicUnit) ? Math.Clamp(deterministicUnit, 0f, .99999994f) : .5f;
        if (random < ricochet)
        {
            float retention = p.RicochetRetention * (1f - ricochet * .25f);
            return new VehicleImpactSolution(VehicleImpactOutcome.Ricochet, rawAngle, effectiveArmor, penetration,
                .5f * p.MassKg * speedSquared * retention, ricochet, Vector2.Reflect(direction, normal) * (speed * MathF.Sqrt(retention)));
        }
        if (p.DetonatesOnContact)
            return new VehicleImpactSolution(VehicleImpactOutcome.Detonated, rawAngle, effectiveArmor, penetration, 0f, ricochet, Vector2.Zero);
        if (penetration <= effectiveArmor)
            return new VehicleImpactSolution(VehicleImpactOutcome.Stopped, rawAngle, effectiveArmor, penetration, 0f, ricochet, Vector2.Zero);
        float initialEnergy = p.JetJoules > 0f ? p.JetJoules : .5f * p.MassKg * speedSquared;
        float residualRatio = Math.Clamp(1f - effectiveArmor / penetration, 0f, 1f);
        float residualEnergy = initialEnergy * residualRatio * residualRatio;
        float exitSpeed = p.MassKg > 0f ? MathF.Sqrt(2f * residualEnergy / p.MassKg) : 0f;
        return new VehicleImpactSolution(VehicleImpactOutcome.Penetrated, rawAngle, effectiveArmor, penetration, residualEnergy, ricochet,
            direction * exitSpeed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float RicochetProbability(float angleDegrees, float start, float certain)
    {
        if (angleDegrees <= start) return 0f;
        if (angleDegrees >= certain) return 1f;
        float t = (angleDegrees - start) / MathF.Max(.001f, certain - start);
        return t * t * (3f - 2f * t);
    }

    internal static StrikeReport Strike(in ArmorTarget t, in Penetrator p, Vector2 localPoint, Vector2 localDirection, Vector2 velocity,
        Vector2 normal, bool gunHit, uint seed, bool? flank = null, float flankChance = 0f, float turretFlankChance = -1f)
    {
        StrikeReport report = new() { AddOn = -1 };
        VehicleHitZone zone = HitZone(t.Zones, localPoint, gunHit);
        t.Modules.MarkHit(zone.Module, localPoint);
        report.Zone = zone.Module;
        float chance = turretFlankChance >= 0f && VehicleZoneMap.TurretMounted(zone.Module) ? turretFlankChance : flankChance;
        bool side = !gunHit && (flank ?? ArmorProfile.Flank(seed, chance));
        report.Flank = side;
        float nominal = zone.Armor.Against(localDirection, p.Kind, side);
        float armor = nominal * t.WearFactor(zone.Module);
        float scale = 1f;
        int section = gunHit ? -1 : AddOnSections.Find(t.AddOns, t.Modules.AddOnLost, localPoint, localDirection);
        if (section >= 0)
        {
            ref readonly AddOnSection element = ref t.AddOns[section];
            report.AddOn = section;
            bool heavy = p.Lethality >= AddOnSection.InitiationLethality || p.Kind == PenetratorKind.ShapedCharge;
            AddOnChange change = heavy
                ? t.Modules.StripAddOns(1ul << section) ? AddOnChange.Lost : AddOnChange.None
                : t.Modules.LoadAddOn(section, p.StrikeJoules, element.ToughnessJoules);
            if (change == AddOnChange.Lost) report.AddOnsLost |= 1ul << section;
            else if (change == AddOnChange.Damaged) report.AddOnsDamaged |= 1ul << section;
            report.AddOnInitiated = heavy && element.Kind == AddOnKind.Explosive;
            if (!heavy && element.Kind is AddOnKind.Explosive or AddOnKind.Plate)
            {
                report.Outcome = VehicleImpactOutcome.Stopped;
                report.Concussion = .05f * Severity(in p);
                return report;
            }
            scale = element.Factor(p.Kind);
        }
        float random = (seed & 0x00ffffffu) * (1f / 16777216f);
        VehicleImpactSolution solution = Impact(in p, velocity, normal, armor, random, scale);
        report.EffectiveArmorMm = solution.EffectiveArmorMm;
        if (p.StrikeJoules > 0f && solution.Outcome != VehicleImpactOutcome.Ricochet) t.Wear?.Add(zone.Module, p.StrikeJoules, nominal);
        ref readonly DamageRules rules = ref t.Rules;
        if (ArmorLayers.IsExterior(zone.Module) && solution.Outcome == VehicleImpactOutcome.Penetrated)
        {
            float available = MathF.Max(1f, solution.AvailablePenetrationMm);
            float residual = available - solution.EffectiveArmorMm;
            VehicleZoneMap.ApplyStoppedHit(t.Modules, zone.Module, rules.CoreModuleDamage * Math.Clamp(residual / 120f, .35f, 1f) * p.Lethality);
            if (p.Kind == PenetratorKind.ShapedCharge) residual *= ArmorLayers.JetDisruption;
            if (!ArmorLayers.TryBacking(t.Zones, localPoint, localDirection, out VehicleHitZone backing, out Vector2 backingPoint))
            {
                report.Outcome = VehicleImpactOutcome.Penetrated;
                report.ResidualMm = residual;
                if (p.Kind == PenetratorKind.Kinetic && p.MassKg > 0f && residual >= MinimumExitPenetrationMm)
                    report.ExitVelocity = solution.ExitVelocity * MathF.Sqrt(Math.Clamp(residual / available, 0f, 1f));
                return report;
            }
            uint backingSeed = seed * 747796405u + 2891336453u;
            float backingArmor = backing.Armor.Against(localDirection, p.Kind, side) * t.WearFactor(backing.Module);
            VehicleImpactSolution behind = Impact(in p, velocity, normal, backingArmor, (backingSeed >> 8) * (1f / 16777216f),
                scale * residual / available);
            if (behind.Outcome == VehicleImpactOutcome.Ricochet)
                behind = new VehicleImpactSolution(VehicleImpactOutcome.Stopped, behind.EncounterAngleDegrees, behind.EffectiveArmorMm,
                    behind.AvailablePenetrationMm, 0f, behind.RicochetProbability, Vector2.Zero);
            report.Zone = backing.Module;
            Resolve(in t, in p, backing, backingPoint, localDirection, in behind, backingArmor, seed, ref report);
            return report;
        }
        Resolve(in t, in p, zone, localPoint, localDirection, in solution, armor, seed, ref report);
        return report;
    }

    private static void Resolve(in ArmorTarget t, in Penetrator p, VehicleHitZone zone, Vector2 localPoint, Vector2 localDirection,
        in VehicleImpactSolution solution, float plateMm, uint seed, ref StrikeReport report)
    {
        ref readonly DamageRules rules = ref t.Rules;
        report.Outcome = solution.Outcome;
        report.EffectiveArmorMm = solution.EffectiveArmorMm;
        float severity = Severity(in p);
        switch (solution.Outcome)
        {
            case VehicleImpactOutcome.Ricochet:
                report.ExitVelocity = solution.ExitVelocity;
                report.Concussion = .12f * severity;
                return;
            case VehicleImpactOutcome.Penetrated:
            {
                float residual = solution.AvailablePenetrationMm - solution.EffectiveArmorMm;
                report.ResidualMm = residual;
                float exitMm = BehindArmor.Penetrate(t.Zones, t.Modules, in rules, zone.Module, localPoint, localDirection, in p, residual, seed,
                    ref report.Crew);
                report.Concussion = .55f * severity;
                ContactBlast(in t, in p, zone, localDirection, 1.5f, ref report);
                report.HullDamage += rules.HullDamagePerPenetration * (.5f + .5f * Math.Clamp(residual / 200f, 0f, 1f)) * p.Lethality;
                if (p.Kind == PenetratorKind.Kinetic && p.MassKg > 0f && exitMm >= MinimumExitPenetrationMm)
                    report.ExitVelocity = solution.ExitVelocity * MathF.Sqrt(Math.Clamp(exitMm / MathF.Max(1f, solution.AvailablePenetrationMm), 0f, 1f));
                return;
            }
            case VehicleImpactOutcome.Stopped:
            {
                float ratio = Math.Clamp(solution.AvailablePenetrationMm / MathF.Max(1f, solution.EffectiveArmorMm), 0f, 1f);
                VehicleZoneMap.ApplyStoppedHit(t.Modules, zone.Module, rules.StoppedModuleDamage * ratio * ratio * p.Lethality);
                bool exterior = ArmorLayers.IsExterior(zone.Module);
                if (!exterior && p.Kind == PenetratorKind.Kinetic && ratio > BackFaceRatio)
                    BehindArmor.BackFace(t.Zones, t.Modules, in rules, zone.Module, localPoint, localDirection, in p,
                        (ratio - BackFaceRatio) / (1f - BackFaceRatio), seed, ref report.Crew);
                ContactBlast(in t, in p, zone, localDirection, 1f, ref report);
                report.Concussion = (.25f + .35f * ratio) * severity;
                if (!exterior) report.HullDamage += rules.HullDamagePerStop * ratio * p.Lethality;
                return;
            }
            case VehicleImpactOutcome.Detonated:
                ContactBlast(in t, in p, zone, localDirection, 1.25f, ref report);
                report.Concussion = .3f * severity;
                Breach(in t, in p, zone, localPoint, localDirection, plateMm, seed, severity, ref report);
                return;
        }
    }

    private static void Breach(in ArmorTarget t, in Penetrator p, VehicleHitZone zone, Vector2 localPoint, Vector2 localDirection, float plateMm,
        uint seed, float severity, ref StrikeReport report)
    {
        if (p.Kind != PenetratorKind.Fragment || p.ExplosiveKg <= 0f || t.TurretDetached && VehicleZoneMap.TurretMounted(zone.Module) ||
            ArmorLayers.IsExterior(zone.Module)) return;
        BreachKind kind = ContactBreach.Evaluate(p.ExplosiveKg, plateMm, out float breach);
        report.Breach = kind;
        if (kind == BreachKind.None) return;
        ref readonly DamageRules rules = ref t.Rules;
        if (kind == BreachKind.Perforation)
        {
            BehindArmor.Penetrate(t.Zones, t.Modules, in rules, zone.Module, localPoint, localDirection, in p, 60f + 200f * breach, seed ^ 0x3c6ef372u,
                ref report.Crew);
            BehindArmor.Scab(t.Zones, t.Modules, in rules, zone.Module, localPoint, localDirection, in p, 1f, seed ^ 0x1b873593u, ref report.Crew);
            report.HullDamage += rules.HullDamagePerPenetration * (.5f + .5f * breach) * MathF.Min(1f, p.Lethality);
            report.Concussion = MathF.Max(report.Concussion, .55f * severity);
            return;
        }
        BehindArmor.Scab(t.Zones, t.Modules, in rules, zone.Module, localPoint, localDirection, in p, breach, seed ^ 0x3c6ef372u, ref report.Crew);
        report.HullDamage += rules.HullDamagePerStop * (1f + 2f * breach) * MathF.Min(1f, p.Lethality);
        report.Concussion = MathF.Max(report.Concussion, (.3f + .25f * breach) * severity);
    }

    internal static StrikeReport Blast(in ArmorTarget t, float fragmentPenetrationMm, Vector2 localPoint, Vector2 localIncoming,
        float falloff, float stripRadius, bool gunHit)
    {
        StrikeReport report = new() { AddOn = -1, Outcome = VehicleImpactOutcome.Detonated };
        VehicleHitZone zone = HitZone(t.Zones, localPoint, gunHit);
        t.Modules.MarkHit(zone.Module, localPoint);
        report.Zone = zone.Module;
        ref readonly DamageRules rules = ref t.Rules;
        ulong lost = AddOnSections.InRadius(t.AddOns, t.Modules.AddOnLost, localPoint, stripRadius);
        if (lost != 0 && t.Modules.StripAddOns(lost)) report.AddOnsLost = lost;
        ulong bent = AddOnSections.InRadius(t.AddOns, t.Modules.AddOnLost, localPoint, stripRadius * 2f);
        for (ulong mask = bent; mask != 0; mask &= mask - 1)
        {
            int section = System.Numerics.BitOperations.TrailingZeroCount(mask);
            AddOnChange change = t.Modules.LoadAddOn(section, t.AddOns[section].ToughnessJoules * .55f * falloff, t.AddOns[section].ToughnessJoules);
            if (change == AddOnChange.Lost) report.AddOnsLost |= 1ul << section;
            else if (change == AddOnChange.Damaged) report.AddOnsDamaged |= 1ul << section;
        }
        report.AddOnInitiated = (report.AddOnsLost & ExplosiveMask(t.AddOns)) != 0;
        float armor = zone.Armor.Against(localIncoming, PenetratorKind.Fragment) * t.WearFactor(zone.Module);
        float penetration = fragmentPenetrationMm * falloff;
        float damage = penetration >= armor
            ? rules.FragmentModuleDamage * 4f * falloff
            : rules.StoppedModuleDamage * falloff * Math.Clamp(penetration / MathF.Max(armor, .001f), 0f, 1f);
        if (!BehindArmor.IsInterior(zone.Module)) VehicleZoneMap.ApplyStoppedHit(t.Modules, zone.Module, damage);
        ExposedFittings(in t, fragmentPenetrationMm, localPoint, localIncoming, falloff, stripRadius * 2f, zone.Module);
        report.Concussion = .45f * falloff;
        report.HullDamage = rules.HullDamagePerStop * falloff;
        return report;
    }

    private static void ExposedFittings(in ArmorTarget t, float fragmentPenetrationMm, Vector2 localPoint, Vector2 localIncoming, float falloff,
        float reach, VehicleModuleId struck)
    {
        if (!(reach > 0f) || !(falloff > 0f)) return;
        ref readonly DamageRules rules = ref t.Rules;
        uint visited = 1u << (int)struck;
        for (int i = 0; i < t.Zones.Length; i++)
        {
            ref readonly VehicleHitZone zone = ref t.Zones[i];
            uint bit = 1u << (int)zone.Module;
            if ((visited & bit) != 0 || !Exposed(zone.Module) || t.TurretDetached && VehicleZoneMap.TurretMounted(zone.Module)) continue;
            float distance = Distance(zone.Bounds, localPoint);
            if (distance >= reach) continue;
            visited |= bit;
            float local = falloff * (1f - distance / reach);
            local *= local;
            float armor = zone.Armor.Against(localIncoming, PenetratorKind.Fragment) * t.WearFactor(zone.Module);
            float penetration = fragmentPenetrationMm * local;
            float damage = penetration >= armor
                ? rules.FragmentModuleDamage * 4f * local
                : rules.StoppedModuleDamage * local * Math.Clamp(penetration / MathF.Max(armor, .001f), 0f, 1f);
            VehicleZoneMap.ApplyStoppedHit(t.Modules, zone.Module, damage);
        }
    }

    private static bool Exposed(VehicleModuleId module) => ArmorLayers.IsExterior(module) || module == VehicleModuleId.Hatch;

    private static float Distance(Rectangle bounds, Vector2 point)
    {
        float dx = MathF.Max(MathF.Max(bounds.Left - point.X, 0f), point.X - bounds.Right);
        float dy = MathF.Max(MathF.Max(bounds.Top - point.Y, 0f), point.Y - bounds.Bottom);
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static float Severity(in Penetrator p) => MathF.Min(1f, MathF.Sqrt(p.Lethality));

    private static void ContactBlast(in ArmorTarget t, in Penetrator p, VehicleHitZone zone, Vector2 localDirection, float confinement,
        ref StrikeReport report)
    {
        if (p.Kind != PenetratorKind.Fragment || t.TurretDetached || p.ExplosiveKg <= 0f) return;
        float armor = zone.Armor.Against(localDirection, p.Kind);
        VehicleZoneMap.ApplyStoppedHit(t.Modules, zone.Module, t.Rules.ShockModuleDamagePerKg * p.ExplosiveKg * confinement / (1f + armor / 600f));
        report.TurretBlownOff = p.ExplosiveKg >= TurretBlowOffExplosiveKg && VehicleZoneMap.TurretMounted(zone.Module) &&
            t.Modules.Health(VehicleModuleId.Turret) <= .001f;
    }

    private static ulong ExplosiveMask(ReadOnlySpan<AddOnSection> sections)
    {
        ulong mask = 0;
        for (int i = 0; i < sections.Length; i++) if (sections[i].Kind == AddOnKind.Explosive) mask |= 1ul << i;
        return mask;
    }

    private static VehicleHitZone HitZone(ReadOnlySpan<VehicleHitZone> zones, Vector2 localPoint, bool gunHit)
    {
        VehicleHitZone zone = VehicleZoneMap.Resolve(zones, localPoint);
        return gunHit ? VehicleZoneMap.ResolveModule(zones, VehicleModuleId.GunBarrel, in zone) : zone;
    }
}
