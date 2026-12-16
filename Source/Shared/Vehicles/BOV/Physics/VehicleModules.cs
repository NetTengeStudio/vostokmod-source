using System;
using System.Runtime.CompilerServices;
using Vostok.Vehicles.Damage;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal enum VehicleModuleId : byte
{
    HullFront,
    HullSide,
    HullRear,
    Turret,
    GunMantlet,
    GunBarrel,
    LeftTrack,
    RightTrack,
    RoadWheels,
    Engine,
    Transmission,
    FuelTank,
    AmmunitionRack,
    Driver,
    Gunner,
    Commander,
    Optics,
    Electrical,
    Radio,
    Hatch,
    Loader,
    Troops,
    SecondEngine,
    UpperRotor,
    LowerRotor,
    Hydraulics,
    Stores,
    LandingGear,
    Radar,
    LauncherDrive,
    WarningReceiver,
    PowerUnit,
    Count
}

internal enum VehicleModuleCondition : byte
{
    Operational = 0,
    Damaged = 1,
    Disabled = 2,
    Destroyed = 3
}

internal readonly struct VehicleHitZone
{
    internal readonly VehicleModuleId Module;
    internal readonly Rectangle Bounds;
    internal readonly byte Priority;
    internal readonly ArmorProfile Armor;

    internal VehicleHitZone(VehicleModuleId module, Rectangle bounds, byte priority, in ArmorProfile armor)
    {
        Module = module;
        Bounds = bounds;
        Priority = priority;
        Armor = armor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Contains(Vector2 local) => local.X >= Bounds.Left && local.X <= Bounds.Right &&
                                              local.Y >= Bounds.Top && local.Y <= Bounds.Bottom;
}

internal readonly struct VehicleModulePerformance
{
    internal readonly float EngineOutput;
    internal readonly float TransmissionEfficiency;
    internal readonly float LeftTrackGrip;
    internal readonly float RightTrackGrip;
    internal readonly float TurretRate;
    internal readonly float GunAccuracy;
    internal readonly bool FuelLeak;
    internal readonly bool Fire;
    internal readonly bool AmmunitionDetonation;

    internal VehicleModulePerformance(float engineOutput, float transmissionEfficiency,
        float leftTrackGrip, float rightTrackGrip, float turretRate, float gunAccuracy,
        bool fuelLeak, bool fire, bool ammunitionDetonation)
    {
        EngineOutput = engineOutput;
        TransmissionEfficiency = transmissionEfficiency;
        LeftTrackGrip = leftTrackGrip;
        RightTrackGrip = rightTrackGrip;
        TurretRate = turretRate;
        GunAccuracy = gunAccuracy;
        FuelLeak = fuelLeak;
        Fire = fire;
        AmmunitionDetonation = ammunitionDetonation;
    }
}

internal sealed class VehicleModuleState
{
    internal const int ModuleCount = (int)VehicleModuleId.Count;
    private const int CrewDeadBand = ushort.MaxValue / 200;
    private readonly ushort[] health = new ushort[ModuleCount];
    private ulong conditionBits, addOnLost, addOnDamaged;
    private readonly float[] addOnLoad = new float[Damage.AddOnSection.Capacity];
    private uint revision;
    internal uint Detachable;
    internal Vector2 GearHitLocal;
    internal bool GearHitKnown;

    internal void MarkHit(VehicleModuleId module, Vector2 local)
    {
        if (module != VehicleModuleId.LandingGear) return;
        GearHitLocal = local; GearHitKnown = true;
    }

    internal uint Revision => revision;

    internal ulong AddOnLost => addOnLost;
    internal ulong AddOnDamaged => addOnDamaged & ~addOnLost;

    internal bool StripAddOns(ulong sections)
    {
        ulong next = addOnLost | sections;
        if (next == addOnLost) return false;
        addOnLost = next;
        revision++;
        return true;
    }

    internal Damage.AddOnChange LoadAddOn(int section, float joules, float toughness)
    {
        if ((uint)section >= (uint)addOnLoad.Length || (addOnLost & (1ul << section)) != 0 || !float.IsFinite(joules) || joules <= 0f)
            return Damage.AddOnChange.None;
        float load = addOnLoad[section] += joules;
        if (load >= toughness) { StripAddOns(1ul << section); return Damage.AddOnChange.Lost; }
        if (load < toughness * .5f || (addOnDamaged & (1ul << section)) != 0) return Damage.AddOnChange.None;
        addOnDamaged |= 1ul << section;
        revision++;
        return Damage.AddOnChange.Damaged;
    }

    internal int RestoreAddOns(int maximumSections)
    {
        int restored = 0;
        ulong missing = addOnLost | addOnDamaged;
        while (missing != 0 && restored < maximumSections)
        {
            int section = System.Numerics.BitOperations.TrailingZeroCount(missing);
            ulong bit = 1ul << section;
            missing &= ~bit; addOnLost &= ~bit; addOnDamaged &= ~bit; addOnLoad[section] = 0f;
            restored++;
        }
        if (restored > 0) revision++;
        return restored;
    }

    internal void SetAddOns(ulong lost, ulong damaged)
    {
        if (addOnLost == lost && addOnDamaged == damaged) return;
        addOnLost = lost; addOnDamaged = damaged;
        revision++;
    }

    private const int LegacyModuleCount = 20;

    internal string SaveHealth()
    {
        const string hex = "0123456789ABCDEF";
        char[] text = new char[5 + ModuleCount * 4 + 16];
        text[0] = 'v'; text[1] = '3'; text[2] = ':';
        text[3] = hex[ModuleCount >> 4]; text[4] = hex[ModuleCount & 15];
        for (int i = 0; i < ModuleCount; i++)
            for (int digit = 0; digit < 4; digit++)
                text[5 + i * 4 + digit] = hex[(health[i] >> ((3 - digit) * 4)) & 15];
        for (int digit = 0; digit < 16; digit++)
            text[5 + ModuleCount * 4 + digit] = hex[(int)(addOnLost >> ((15 - digit) * 4)) & 15];
        return new string(text);
    }

    internal bool RestoreHealth(string text)
    {
        if (string.IsNullOrEmpty(text)) return true;
        int count, start;
        bool armorPresent;
        if (text.StartsWith("v3:", StringComparison.Ordinal) && text.Length > 5 && TryHex(text.AsSpan(3, 2), out ulong saved))
        { count = (int)saved; start = 5; armorPresent = true; }
        else if (text.StartsWith("v2:", StringComparison.Ordinal)) { count = LegacyModuleCount; start = 3; armorPresent = true; }
        else if (text.StartsWith("v1:", StringComparison.Ordinal)) { count = LegacyModuleCount; start = 3; armorPresent = false; }
        else return false;
        if (count < 1 || count > ModuleCount || text.Length != start + count * 4 + (armorPresent ? 16 : 0)) return false;
        Span<ushort> restored = stackalloc ushort[ModuleCount];
        restored.Fill(ushort.MaxValue);
        for (int i = 0; i < count; i++)
        {
            if (!TryHex(text.AsSpan(start + i * 4, 4), out ulong value)) return false;
            restored[i] = (ushort)value;
        }
        ulong armor = 0;
        if (armorPresent && !TryHex(text.AsSpan(start + count * 4, 16), out armor)) return false;
        conditionBits = 0;
        for (int i = 0; i < ModuleCount; i++)
        { health[i] = restored[i]; SetCondition(i, Classify(restored[i])); }
        addOnLost = armor; addOnDamaged = 0; Array.Clear(addOnLoad);
        revision++;
        return true;
    }

    private static bool TryHex(ReadOnlySpan<char> digits, out ulong value)
    {
        value = 0;
        foreach (char c in digits)
        {
            int nibble = c is >= '0' and <= '9' ? c - '0' : c is >= 'A' and <= 'F' ? c - 'A' + 10 :
                c is >= 'a' and <= 'f' ? c - 'a' + 10 : -1;
            if (nibble < 0) return false;
            value = value << 4 | (uint)nibble;
        }
        return true;
    }

    internal static bool IsCrew(VehicleModuleId module) => module is VehicleModuleId.Driver or VehicleModuleId.Gunner or
        VehicleModuleId.Commander or VehicleModuleId.Loader or VehicleModuleId.Troops;

    internal static bool IsRotorcraftOnly(VehicleModuleId module) => module is VehicleModuleId.SecondEngine or VehicleModuleId.UpperRotor or
        VehicleModuleId.LowerRotor or VehicleModuleId.Hydraulics or VehicleModuleId.Stores or VehicleModuleId.LandingGear;

    internal static bool IsGroundOnly(VehicleModuleId module) => module is VehicleModuleId.Turret or VehicleModuleId.LeftTrack or
        VehicleModuleId.RightTrack or VehicleModuleId.RoadWheels;

    internal static bool IsEquipment(VehicleModuleId module) => module is VehicleModuleId.Radar or VehicleModuleId.LauncherDrive or
        VehicleModuleId.WarningReceiver or VehicleModuleId.PowerUnit;

    internal void ReplaceCrew(VehicleModuleId module, float vitalityFraction)
    {
        if (!IsCrew(module) || !float.IsFinite(vitalityFraction)) return;
        ushort value = (ushort)Math.Clamp((int)MathF.Round(Math.Clamp(vitalityFraction, 0, 1) * ushort.MaxValue), 0, ushort.MaxValue);
        if (Math.Abs(health[(int)module] - value) < CrewDeadBand && value != 0 && value != ushort.MaxValue) return;
        if (health[(int)module] == value) return;
        health[(int)module] = value;
        SetCondition((int)module, Classify(value));
        revision++;
    }

    internal VehicleModuleState() => Reset();

    internal void Reset()
    {
        Array.Fill(health, ushort.MaxValue);
        conditionBits = 0;
        addOnLost = addOnDamaged = 0;
        Array.Clear(addOnLoad);
        revision++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Health(VehicleModuleId module) => health[(int)module] * (1f / ushort.MaxValue);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal VehicleModuleCondition Condition(VehicleModuleId module)
        => (VehicleModuleCondition)((conditionBits >> ((int)module * 2)) & 3ul);

    internal float ApplyDamage(VehicleModuleId module, float normalizedDamage)
    {
        int index = (int)module;
        if ((uint)index >= ModuleCount || !float.IsFinite(normalizedDamage) || normalizedDamage <= 0f) { return 0f; }
        ushort before = health[index];
        int amount = Math.Max(1, (int)MathF.Round(Math.Clamp(normalizedDamage, 0f, 4f) * ushort.MaxValue));
        ushort after = (ushort)Math.Max(0, before - amount);
        if (after == before) { return 0f; }
        health[index] = after;
        SetCondition(index, Classify(after));
        revision++;
        return (before - after) * (1f / ushort.MaxValue);
    }

    internal float Repair(VehicleModuleId module, float normalizedAmount)
    {
        int index = (int)module;
        if ((uint)index >= ModuleCount || !float.IsFinite(normalizedAmount) || normalizedAmount <= 0f) { return 0f; }
        int amount = (int)MathF.Floor(Math.Clamp(normalizedAmount, 0f, 1f) * ushort.MaxValue);
        return RepairUnits(module, amount);
    }

    internal int MissingHealthUnits(VehicleModuleId module) => ushort.MaxValue - health[(int)module];
    internal float RepairUnits(VehicleModuleId module, int amount)
    {
        int index = (int)module;
        if ((uint)index >= ModuleCount) return 0;
        ushort before = health[index];
        if (amount <= 0 || before == 0 && (Detachable >> index & 1) != 0) return 0f;
        amount = Math.Min(amount, ushort.MaxValue);
        ushort after = (ushort)Math.Min(ushort.MaxValue, before + amount);
        if (after == before) { return 0f; }
        health[index] = after;
        SetCondition(index, Classify(after));
        revision++;
        return (after - before) * (1f / ushort.MaxValue);
    }

    internal bool TryGetWorstPhysical(out VehicleModuleId damaged, out float fraction)
        => TryGetWorstPhysical(uint.MaxValue, out damaged, out fraction);

    internal bool TryGetWorstPhysical(uint allowedModules, out VehicleModuleId damaged, out float fraction)
    {
        damaged = VehicleModuleId.HullSide;
        fraction = 1f;
        int bestIndex = -1;
        ushort lowest = ushort.MaxValue;
        for (int i = 0; i < ModuleCount; i++)
        {
            VehicleModuleId module = (VehicleModuleId)i;
            if ((allowedModules & (1u << i)) == 0) continue;
            if (IsCrew(module)) { continue; }
            if (health[i] < lowest)
            {
                lowest = health[i];
                bestIndex = i;
            }
        }
        if (bestIndex < 0 || lowest == ushort.MaxValue) { return false; }
        damaged = (VehicleModuleId)bestIndex;
        fraction = lowest * (1f / ushort.MaxValue);
        return true;
    }

    internal VehicleModulePerformance ResolvePerformance()
    {
        float engine = Curve(Health(VehicleModuleId.Engine), 0.08f, 0.35f);
        float transmission = Curve(Health(VehicleModuleId.Transmission), 0.12f, 0.42f);
        float leftTrack = Curve(Health(VehicleModuleId.LeftTrack), 0.03f, 0.3f);
        float rightTrack = Curve(Health(VehicleModuleId.RightTrack), 0.03f, 0.3f);
        float turret = Curve(Health(VehicleModuleId.Turret), 0.08f, 0.4f);
        float accuracy = MathF.Min(Curve(Health(VehicleModuleId.GunBarrel), 0.1f, 0.5f),
            Curve(Health(VehicleModuleId.GunMantlet), 0.1f, 0.45f));
        float fuel = Health(VehicleModuleId.FuelTank);
        float ammo = Health(VehicleModuleId.AmmunitionRack);
        bool fire = fuel < 0.35f || Health(VehicleModuleId.Engine) < 0.2f;
        return new VehicleModulePerformance(engine, transmission, leftTrack, rightTrack,
            turret, accuracy, fuel < 0.65f, fire, ammo <= 0.001f);
    }

    internal ReadOnlySpan<ushort> ExactHealth => health;
    internal void CopySnapshotFrom(VehicleModuleState source)
    {
        if (ReferenceEquals(this, source)) return;
        ApplySnapshot(source.ExactHealth);
        SetAddOns(source.AddOnLost, source.AddOnDamaged);
    }

    internal bool ApplySnapshot(ReadOnlySpan<ushort> values)
    {
        if (values.Length != ModuleCount) return false;
        conditionBits = 0;
        for (int i = 0; i < ModuleCount; i++)
        { health[i] = values[i]; SetCondition(i, Classify(values[i])); }
        revision++;
        return true;
    }

    private void SetCondition(int index, VehicleModuleCondition condition)
    {
        int shift = index * 2;
        conditionBits = (conditionBits & ~(3ul << shift)) | ((ulong)condition << shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static VehicleModuleCondition Classify(ushort value)
        => value == 0 ? VehicleModuleCondition.Destroyed
            : value < 16384 ? VehicleModuleCondition.Disabled
            : value < 49152 ? VehicleModuleCondition.Damaged
            : VehicleModuleCondition.Operational;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Curve(float healthFraction, float disabledFloor, float damagedFloor)
    {
        if (healthFraction <= 0f) { return 0f; }
        if (healthFraction < 0.25f) { return disabledFloor * (healthFraction * 4f); }
        if (healthFraction < 0.75f)
        {
            return healthFraction < 0.5f
                ? disabledFloor + (healthFraction - 0.25f) * (damagedFloor - disabledFloor) * 4f
                : damagedFloor + (healthFraction - 0.5f) * (1f - damagedFloor) * 4f;
        }
        return 1f;
    }

}

internal static class VehicleZoneMap
{
    private static readonly ArmorProfile FallbackFront = new(480, 90, 60, 620, 90, 60);
    private static readonly ArmorProfile FallbackSide = new(400, 80, 50, 520, 80, 50);
    private static readonly ArmorProfile FallbackRear = new(300, 60, 40, 380, 60, 40);

    internal static bool TurretMounted(VehicleModuleId module) => module is VehicleModuleId.Turret or
        VehicleModuleId.GunBarrel or VehicleModuleId.GunMantlet or VehicleModuleId.Hatch or VehicleModuleId.Optics;

    internal static void ApplyStoppedHit(VehicleModuleState state, VehicleModuleId module, float damage)
    {
        VehicleModuleId target = module switch
        {
            VehicleModuleId.Driver => VehicleModuleId.HullFront,
            VehicleModuleId.Engine => VehicleModuleId.HullRear,
            VehicleModuleId.Transmission or VehicleModuleId.FuelTank or
            VehicleModuleId.AmmunitionRack or VehicleModuleId.Electrical or
            VehicleModuleId.Radio => VehicleModuleId.HullSide,
            VehicleModuleId.Gunner or VehicleModuleId.Commander or VehicleModuleId.Loader => VehicleModuleId.Turret,
            VehicleModuleId.Troops => VehicleModuleId.HullSide,
            _ => module
        };
        if (target is VehicleModuleId.LeftTrack or VehicleModuleId.RightTrack)
        {
            state.ApplyDamage(VehicleModuleId.LeftTrack, damage * .5f);
            state.ApplyDamage(VehicleModuleId.RightTrack, damage * .5f);
        }
        else state.ApplyDamage(target, damage);
    }

    internal static VehicleHitZone Resolve(ReadOnlySpan<VehicleHitZone> zones, Vector2 localPoint)
    {
        VehicleHitZone best = default;
        byte bestPriority = 0;
        for (int i = 0; i < zones.Length; i++)
        {
            ref readonly VehicleHitZone zone = ref zones[i];
            if (!BehindArmor.IsInterior(zone.Module) && zone.Priority > bestPriority && zone.Contains(localPoint))
            {
                best = zone;
                bestPriority = zone.Priority;
            }
        }
        if (bestPriority != 0) return best;
        return localPoint.X > 260f ? new VehicleHitZone(VehicleModuleId.HullFront, Rectangle.Empty, 1, in FallbackFront)
            : localPoint.X < -260f ? new VehicleHitZone(VehicleModuleId.HullRear, Rectangle.Empty, 1, in FallbackRear)
            : new VehicleHitZone(VehicleModuleId.HullSide, Rectangle.Empty, 1, in FallbackSide);
    }

    internal static VehicleHitZone ResolveModule(ReadOnlySpan<VehicleHitZone> zones, VehicleModuleId module, in VehicleHitZone fallback)
    {
        for (int i = 0; i < zones.Length; i++)
            if (zones[i].Module == module) return zones[i];
        return fallback;
    }
}
