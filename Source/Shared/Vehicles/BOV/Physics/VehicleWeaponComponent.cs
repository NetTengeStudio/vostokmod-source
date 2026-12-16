using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleWeaponComponent : ItemComponent
{
    internal const int Slots = VehicleBodyDefinition.AmmunitionSlots;
    internal const float ReserveFeedSeconds = 30f;
    private float reloadRemaining, gunElevation, fireControlEnergy = 1, fireControlTemperature = 10, reserveFeedRemaining;
    private readonly int[] stowed = new int[Slots], ready = new int[Slots];
    private readonly byte[] capacity = new byte[Slots];
    private int stowedLimit;
    private bool constructed, resolved;

    public VostokVehicleWeaponComponent(Item item, ContentXElement element) : base(item, element)
    { name = "VehicleWeaponComponent"; constructed = true; NormalizeMagazine(); }

    private int ReadyLimit => VehicleGeometry.For(item).MagazineCapacity;
    internal int StowedLimit { get { Resolve(); return stowedLimit; } }
    internal int TotalCount => stowed[0] + stowed[1] + stowed[2];
    internal int ReadyCount { get { NormalizeMagazine(); return ready[0] + ready[1] + ready[2]; } }
    internal bool ReserveFeeding => ReserveFeedMode != 0;
    internal byte CurrentMode => Mode is >= 0 and <= Slots ? (byte)Mode : (byte)0;
    internal bool HasAmmunition => TotalCount > 0;
    internal ushort PackedMagazine => (ushort)(Math.Min(ReadyCount, VehiclePresentationCodec.MagazineCountMask) |
        (ReserveFeeding ? VehiclePresentationCodec.MagazineFeedingBit : 0) | (ReadyFor(CurrentMode) > 0 ? VehiclePresentationCodec.MagazineReadyBit : 0) |
        CycleStamp << VehiclePresentationCodec.MagazineCycleShift);

    internal byte CycleStamp { get; private set; }

    internal void BeginCycle(WeaponCycleKind kind) => CycleStamp = WeaponCycleStamp.Next(CycleStamp, kind);

    [Serialize(1, IsPropertySaveable.Yes, alwaysUseInstanceValues: true), Editable(MinValueInt = 0, MaxValueInt = 3)]
    public int Mode { get; set; }

    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true), Editable(MinValueInt = 0, MaxValueInt = 255)]
    public int Slot1Rounds { get => stowed[0]; set => SetStowed(0, value); }
    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true), Editable(MinValueInt = 0, MaxValueInt = 255)]
    public int Slot2Rounds { get => stowed[1]; set => SetStowed(1, value); }
    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true), Editable(MinValueInt = 0, MaxValueInt = 255)]
    public int Slot3Rounds { get => stowed[2]; set => SetStowed(2, value); }
    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int Slot1Ready { get => ready[0]; set => SetReady(0, value); }
    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int Slot2Ready { get => ready[1]; set => SetReady(1, value); }
    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int Slot3Ready { get => ready[2]; set => SetReady(2, value); }

    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int ReserveFeedMode { get; set; }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float ReserveFeedRemaining
    { get => reserveFeedRemaining; set { if (float.IsFinite(value)) reserveFeedRemaining = Math.Clamp(value, 0, ReserveFeedSeconds); } }

    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float ReloadRemaining
    {
        get => reloadRemaining;
        set { if (float.IsFinite(value)) reloadRemaining = Math.Clamp(value, 0f, VehicleWeaponLimits.MaximumReloadSeconds); }
    }

    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float GunElevation
    {
        get => gunElevation;
        set { if (float.IsFinite(value)) gunElevation = VehicleGeometry.For(item).Gun.ClampElevation(value); }
    }

    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int Charge { get; set; }

    [Serialize(false, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public bool HighAngle { get; set; }

    [Serialize(1f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float FireControlEnergyFraction
    { get => fireControlEnergy; set { if (float.IsFinite(value)) fireControlEnergy = Math.Clamp(value, 0, 1); } }

    [Serialize(10f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float FireControlTemperatureC
    { get => fireControlTemperature; set { if (float.IsFinite(value)) fireControlTemperature = Math.Clamp(value, -100, 1000); } }

    internal int ChargeIndex => VehicleGeometry.For(item).Artillery is { } artillery ? Math.Clamp(Charge, 0, artillery.ChargeVelocity.Length - 1) : 0;
    internal float ChargeVelocityFactor => VehicleGeometry.For(item).Artillery is { } artillery ? artillery.ChargeVelocity[ChargeIndex] : 1;

    internal byte Count(byte mode) => mode is >= 1 and <= Slots ? (byte)Math.Clamp(stowed[mode - 1], 0, byte.MaxValue) : (byte)0;
    internal int CapacityFor(byte mode) { Resolve(); return mode is >= 1 and <= Slots ? capacity[mode - 1] : 0; }

    internal int ReadyFor(byte mode)
    { NormalizeMagazine(); return mode is >= 1 and <= Slots ? ready[mode - 1] : 0; }

    internal byte FirstLoadedMode()
    {
        for (byte mode = 1; mode <= Slots; mode++) if (stowed[mode - 1] > 0) return mode;
        return 0;
    }

    internal void Select(byte mode) { if (mode <= Slots) Mode = mode; }

    internal bool BeginReserveFeed(byte mode)
    {
        NormalizeMagazine();
        if (mode is < 1 or > Slots || ReserveFeeding || ReadyCount >= ReadyLimit || stowed[mode - 1] <= ready[mode - 1]) return false;
        ReserveFeedMode = mode; reserveFeedRemaining = ReserveFeedSeconds;
        BeginCycle(WeaponCycleKind.ReserveFeed);
        return true;
    }

    internal bool AdvanceReserveFeed(float dt, bool canWork)
    {
        NormalizeMagazine();
        if (!ReserveFeeding || !canWork || !float.IsFinite(dt) || dt <= 0) return false;
        reserveFeedRemaining = MathF.Max(0, reserveFeedRemaining - dt);
        if (reserveFeedRemaining > 0) return false;
        int before = ReadyCount, free = ReadyLimit - before;
        for (int i = 0; i < Slots && free > 0; i++)
        {
            int slot = (ReserveFeedMode - 1 + i) % Slots;
            int count = Math.Min(free, stowed[slot] - ready[slot]);
            ready[slot] += count; free -= count;
        }
        ReserveFeedMode = 0;
        return ReadyCount > before;
    }

    internal bool AddRound(byte mode)
    {
        if (mode is < 1 or > Slots || TotalCount >= StowedLimit || stowed[mode - 1] >= CapacityFor(mode)) return false;
        bool intoMagazine = ReadyCount < ReadyLimit;
        stowed[mode - 1]++;
        if (intoMagazine) ready[mode - 1]++;
        return true;
    }

    internal bool TakeStowed(byte mode)
    {
        if (mode is < 1 or > Slots || stowed[mode - 1] <= 0) return false;
        stowed[mode - 1]--;
        if (ready[mode - 1] > stowed[mode - 1]) ready[mode - 1] = stowed[mode - 1];
        return true;
    }

    internal bool TryConsume(byte mode)
    {
        if (ReserveFeeding || ReadyFor(mode) == 0) return false;
        stowed[mode - 1]--; ready[mode - 1]--;
        return true;
    }

    internal int LoseReadyRounds()
    {
        NormalizeMagazine();
        int lost = 0;
        for (int slot = 0; slot < Slots; slot++) { stowed[slot] -= ready[slot]; lost += ready[slot]; ready[slot] = 0; }
        ReserveFeedMode = 0; reserveFeedRemaining = 0;
        return lost;
    }

    private void SetStowed(int slot, int value)
    {
        stowed[slot] = Math.Clamp(value, 0, byte.MaxValue);
        if (constructed) NormalizeMagazine();
    }

    private void SetReady(int slot, int value)
    {
        ready[slot] = Math.Clamp(value, 0, VehicleWeaponLimits.MaximumReady);
        if (constructed) NormalizeMagazine();
    }

    private void Resolve()
    {
        if (resolved) return;
        stowedLimit = VehicleWeaponLimits.MaximumStowed;
        for (int slot = 0; slot < Slots; slot++) capacity[slot] = byte.MaxValue;
        if (!VehicleProjectileCatalog.TryGetVehicle(item.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return;
        resolved = true;
        stowedLimit = definition.StowedRounds;
        for (byte mode = 1; mode <= Slots; mode++) capacity[mode - 1] = (byte)Math.Clamp(definition.Capacity(mode), 0, byte.MaxValue);
    }

    private void NormalizeMagazine()
    {
        int free = ReadyLimit;
        int total = 0;
        for (int slot = 0; slot < Slots; slot++)
        {
            stowed[slot] = Math.Clamp(stowed[slot], 0, Math.Min(CapacityFor((byte)(slot + 1)), StowedLimit - total));
            total += stowed[slot];
            ready[slot] = Math.Clamp(ready[slot], 0, Math.Min(stowed[slot], free));
            free -= ready[slot];
        }
        if (ReserveFeedMode is < 0 or > Slots || TotalCount == 0) { ReserveFeedMode = 0; reserveFeedRemaining = 0; }
    }
}
