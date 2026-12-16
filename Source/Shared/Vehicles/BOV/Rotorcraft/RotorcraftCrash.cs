using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal enum CrashSeverity : byte { None, Damaging, Destroying, BreakingUp }

internal readonly struct CrashOutcome(CrashSeverity severity, float hullDamage, float overload, uint sectionsLost, bool ignites)
{
    internal readonly CrashSeverity Severity = severity;
    internal readonly float HullDamage = hullDamage, Overload = overload;
    internal readonly uint SectionsLost = sectionsLost;
    internal readonly bool Ignites = ignites;
}

internal static class RotorcraftCrash
{
    internal const float InvertedShare = .5f;

    internal static float Overload(float energy, float mass, RotorcraftImpactSpec spec, float loadFactor)
    {
        float safe = .5f * mass * spec.SafeHullSpeed * spec.SafeHullSpeed;
        float capacity = mass * RotorcraftFlightModel.Gravity * loadFactor * spec.CrushStroke;
        if (!(capacity > safe) || !float.IsFinite(energy) || !(energy > safe)) return 0f;
        return (energy - safe) / (capacity - safe);
    }

    internal static CrashOutcome Assess(float energy, float mass, RotorcraftImpactSpec spec, float loadFactor, AirframeSection[] sections,
        Vector3 airframePoint, float upY)
    {
        float overload = Overload(energy, mass, spec, loadFactor);
        if (!(overload > 0f)) return default;
        float damage = MathF.Min(1f, overload);
        float breakup = spec.BreakupFactor * (upY < 0f ? InvertedShare : 1f);
        uint lost = 0u;
        for (int i = 0; i < sections.Length && i < AirframeSections.Maximum; i++)
        {
            float threshold = AirframeSections.Aft(sections[i], airframePoint) ? 1f : breakup;
            if (overload >= threshold) lost |= 1u << i;
        }
        CrashSeverity severity = lost != 0u || overload >= breakup ? CrashSeverity.BreakingUp
            : overload >= 1f ? CrashSeverity.Destroying : CrashSeverity.Damaging;
        return new CrashOutcome(severity, damage, overload, lost, overload >= 1f);
    }
}
