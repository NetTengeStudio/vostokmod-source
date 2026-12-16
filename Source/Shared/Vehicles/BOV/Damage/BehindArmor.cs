using System;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal struct CrewHits
{
    internal const int Groups = 5;
    private float driver, gunner, commander, loader, troops;
    internal byte CoreMask;

    internal static int Group(VehicleModuleId module) => module switch
    {
        VehicleModuleId.Driver => 0, VehicleModuleId.Gunner => 1, VehicleModuleId.Commander => 2,
        VehicleModuleId.Loader => 3, VehicleModuleId.Troops => 4, _ => -1
    };

    internal static VehicleModuleId Module(int group) => group switch
    {
        0 => VehicleModuleId.Driver, 1 => VehicleModuleId.Gunner, 2 => VehicleModuleId.Commander,
        3 => VehicleModuleId.Loader, _ => VehicleModuleId.Troops
    };

    internal void Add(int group, float damage, bool core)
    {
        switch (group)
        {
            case 0: driver += damage; break;
            case 1: gunner += damage; break;
            case 2: commander += damage; break;
            case 3: loader += damage; break;
            default: troops += damage; break;
        }
        if (core) CoreMask |= (byte)(1 << group);
    }

    internal readonly float For(int group) => group switch { 0 => driver, 1 => gunner, 2 => commander, 3 => loader, _ => troops };
    internal readonly bool Any => driver > 0 || gunner > 0 || commander > 0 || loader > 0 || troops > 0;
}

internal static class BehindArmor
{
    private struct Contact { internal VehicleModuleId Module; internal float Distance; internal byte Priority; }

    internal static float Penetrate(ReadOnlySpan<VehicleHitZone> zones, VehicleModuleState state, in DamageRules rules,
        VehicleModuleId primary, Vector2 entry, Vector2 direction, in Penetrator penetrator, float residualMm, uint seed,
        ref CrewHits crew)
    {
        if (state == null || residualMm <= 0 || !float.IsFinite(residualMm) || direction.LengthSquared() < .0001f) return 0;
        direction = Vector2.Normalize(direction);
        if (!IsInterior(primary)) Damage(state, primary, rules.CoreModuleDamage * .5f * penetrator.Lethality, ref crew, false);
        float remaining = DriveCore(zones, state, in rules, entry, direction, in penetrator, residualMm, seed, ref crew);
        Spall(zones, state, in rules, primary, entry, direction, penetrator.Kind, residualMm, penetrator.Lethality, seed, ref crew);
        return remaining;
    }

    internal static void BackFace(ReadOnlySpan<VehicleHitZone> zones, VehicleModuleState state, in DamageRules rules, VehicleModuleId primary,
        Vector2 entry, Vector2 direction, in Penetrator penetrator, float closeness, uint seed, ref CrewHits crew)
    {
        if (state == null || direction.LengthSquared() < .0001f || !(closeness > 0f)) return;
        Spall(zones, state, in rules, primary, entry, Vector2.Normalize(direction), PenetratorKind.Kinetic, 60f * Math.Clamp(closeness, 0f, 1f),
            penetrator.Lethality * .5f, seed ^ 0x6a09e667u, ref crew);
    }

    internal static void Scab(ReadOnlySpan<VehicleHitZone> zones, VehicleModuleState state, in DamageRules rules, VehicleModuleId primary,
        Vector2 entry, Vector2 direction, in Penetrator penetrator, float severity, uint seed, ref CrewHits crew)
    {
        if (state == null || direction.LengthSquared() < .0001f || !(severity > 0f)) return;
        Spall(zones, state, in rules, primary, entry, Vector2.Normalize(direction), PenetratorKind.Fragment, 80f + 120f * Math.Clamp(severity, 0f, 1f),
            MathF.Min(1f, penetrator.Lethality), seed ^ 0x6a09e667u, ref crew);
    }

    internal static float PropellantIgnition(PenetratorKind kind, float remainingMm) => kind switch
    {
        PenetratorKind.ShapedCharge => Math.Clamp((remainingMm - 10f) / 90f, 0f, .9f),
        PenetratorKind.Kinetic => Math.Clamp((remainingMm - 20f) / 160f, 0f, .75f),
        _ => 0f
    };

    internal const float FragmentIgnition = .06f;

    private static float DriveCore(ReadOnlySpan<VehicleHitZone> zones, VehicleModuleState state, in DamageRules rules,
        Vector2 entry, Vector2 direction, in Penetrator penetrator, float residualMm, uint seed, ref CrewHits crew)
    {
        PenetratorKind kind = penetrator.Kind;
        float crewCore = penetrator.CrewWoundVitality > 0f ? penetrator.CrewWoundVitality / MathF.Max(1f, rules.CrewVitality) : rules.CoreCrewDamage;
        uint random = Next(seed ^ 0x2545f491u);
        float reach = kind == PenetratorKind.ShapedCharge ? rules.JetReachDisplay : float.MaxValue;
        Span<Contact> contacts = stackalloc Contact[(int)VehicleModuleId.Count];
        int count = CollectSorted(zones, entry, direction, reach, contacts);
        float remaining = residualMm;
        for (int i = 0; i < count && remaining > 0; i++)
        {
            VehicleModuleId module = contacts[i].Module;
            float strength = Math.Clamp(remaining / 120f, .35f, 1f);
            if (module == VehicleModuleId.AmmunitionRack)
            {
                random = Next(random);
                if ((random & 0xffffffu) * (1f / 16777216f) < PropellantIgnition(kind, remaining))
                    state.ApplyDamage(VehicleModuleId.AmmunitionRack, 4f);
            }
            Damage(state, module, IsCrew(module) ? crewCore * strength : rules.CoreModuleDamage * strength * penetrator.Lethality, ref crew, true);
            remaining -= Thickness(module, kind);
        }
        return MathF.Max(0, remaining);
    }

    private static void Spall(ReadOnlySpan<VehicleHitZone> zones, VehicleModuleState state, in DamageRules rules,
        VehicleModuleId primary, Vector2 entry, Vector2 direction, PenetratorKind kind, float residualMm, float lethality, uint seed,
        ref CrewHits crew)
    {
        float severity = Math.Clamp(residualMm / 150f, .15f, 1f);
        float baseCount = kind == PenetratorKind.ShapedCharge ? rules.ChemicalFragments : rules.KineticFragments;
        uint random = seed == 0 ? 0x9e3779b9u : seed;
        float expected = baseCount * severity * MathF.Min(1f, lethality);
        random = Next(random);
        int fragments = (int)(expected + (random & 0xffffu) * (1f / 65536f));
        float cone = kind == PenetratorKind.ShapedCharge ? rules.ChemicalConeRadians : rules.KineticConeRadians;
        for (int i = 0; i < fragments; i++)
        {
            random = Next(random);
            float angle = ((random & 0xffffu) * (1f / 32767.5f) - 1f) * cone;
            float sine = MathF.Sin(angle), cosine = MathF.Cos(angle);
            Vector2 ray = new(direction.X * cosine - direction.Y * sine, direction.X * sine + direction.Y * cosine);
            VehicleModuleId hit = FirstInterior(zones, entry + ray * 2f, ray, rules.FragmentReachDisplay, primary);
            if (hit == VehicleModuleId.Count) continue;
            float roll = .6f + ((random >> 16) & 255u) * (.4f / 255f);
            if (hit == VehicleModuleId.AmmunitionRack && (random >> 24) * (1f / 256f) < FragmentIgnition)
                state.ApplyDamage(VehicleModuleId.AmmunitionRack, 4f);
            Damage(state, hit, (IsCrew(hit) ? rules.FragmentCrewDamage : rules.FragmentModuleDamage) * roll, ref crew, false);
        }
    }

    private static void Damage(VehicleModuleState state, VehicleModuleId module, float amount, ref CrewHits crew, bool core)
    {
        int group = CrewHits.Group(module);
        if (group >= 0) { crew.Add(group, amount, core); return; }
        if (module is VehicleModuleId.LeftTrack or VehicleModuleId.RightTrack)
        {
            state.ApplyDamage(VehicleModuleId.LeftTrack, amount * .5f);
            state.ApplyDamage(VehicleModuleId.RightTrack, amount * .5f);
            return;
        }
        state.ApplyDamage(module, amount);
    }

    private static bool IsCrew(VehicleModuleId module) => CrewHits.Group(module) >= 0;

    private static float Thickness(VehicleModuleId module, PenetratorKind kind) => module switch
    {
        VehicleModuleId.Engine => 320f,
        VehicleModuleId.Transmission => 220f,
        VehicleModuleId.AmmunitionRack => 130f,
        VehicleModuleId.FuelTank => kind == PenetratorKind.ShapedCharge ? 200f : 90f,
        VehicleModuleId.Electrical => 70f,
        VehicleModuleId.Radio => 50f,
        VehicleModuleId.Driver or VehicleModuleId.Gunner or VehicleModuleId.Commander or VehicleModuleId.Loader or VehicleModuleId.Troops => 110f,
        _ => 60f
    };

    internal static bool IsInterior(VehicleModuleId module)
        => module is VehicleModuleId.AmmunitionRack or VehicleModuleId.Driver or VehicleModuleId.Loader or VehicleModuleId.Troops or
            VehicleModuleId.Gunner or VehicleModuleId.Commander or VehicleModuleId.FuelTank or
            VehicleModuleId.Engine or VehicleModuleId.Transmission or VehicleModuleId.Electrical or
            VehicleModuleId.Radio;

    private static int CollectSorted(ReadOnlySpan<VehicleHitZone> zones, Vector2 origin, Vector2 direction, float reach,
        Span<Contact> contacts)
    {
        Span<bool> present = stackalloc bool[(int)VehicleModuleId.Count];
        present.Clear();
        for (int z = 0; z < zones.Length; z++)
        {
            ref readonly VehicleHitZone zone = ref zones[z];
            if (!IsInterior(zone.Module) || !RayIntersects(origin, direction, zone.Bounds, out float distance) || distance > reach) continue;
            int module = (int)zone.Module;
            ref Contact nearest = ref contacts[module];
            if (present[module] && (distance > nearest.Distance || distance == nearest.Distance && zone.Priority <= nearest.Priority)) continue;
            nearest = new Contact { Module = zone.Module, Distance = distance, Priority = zone.Priority };
            present[module] = true;
        }
        int count = 0;
        for (int module = 0; module < present.Length; module++)
        {
            if (!present[module]) continue;
            Contact contact = contacts[module];
            int at = count++;
            while (at > 0 && (contacts[at - 1].Distance > contact.Distance ||
                contacts[at - 1].Distance == contact.Distance && contacts[at - 1].Priority < contact.Priority))
            { contacts[at] = contacts[at - 1]; at--; }
            contacts[at] = contact;
        }
        return count;
    }

    private static VehicleModuleId FirstInterior(ReadOnlySpan<VehicleHitZone> zones, Vector2 origin, Vector2 ray,
        float reach, VehicleModuleId excluded)
    {
        VehicleModuleId result = VehicleModuleId.Count;
        float nearest = reach;
        byte bestPriority = 0;
        for (int i = 0; i < zones.Length; i++)
        {
            ref readonly VehicleHitZone zone = ref zones[i];
            if (zone.Module == excluded || !IsInterior(zone.Module) ||
                !RayIntersects(origin, ray, zone.Bounds, out float distance) || distance > nearest + .001f) continue;
            if (distance < nearest - .001f || zone.Priority > bestPriority)
            { nearest = distance; bestPriority = zone.Priority; result = zone.Module; }
        }
        return result;
    }

    internal static bool RayIntersects(Vector2 origin, Vector2 direction, Rectangle bounds, out float distance)
    {
        float enter = 0f, leave = 10000f;
        bool hit = ClipAxis(origin.X, direction.X, bounds.Left, bounds.Right, ref enter, ref leave) &&
                   ClipAxis(origin.Y, direction.Y, bounds.Top, bounds.Bottom, ref enter, ref leave);
        distance = hit ? enter : 0f;
        return hit && leave >= enter;
    }

    private static bool ClipAxis(float origin, float direction, float min, float max, ref float enter, ref float leave)
    {
        if (MathF.Abs(direction) < .000001f) return origin >= min && origin <= max;
        float a = (min - origin) / direction, b = (max - origin) / direction;
        if (a > b) (a, b) = (b, a);
        enter = MathF.Max(enter, a);
        leave = MathF.Min(leave, b);
        return leave >= enter;
    }

    private static uint Next(uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        return state ^ (state << 5);
    }
}
