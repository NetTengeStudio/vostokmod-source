using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct CompactPresentationSlot
{
    internal ushort Powertrain;
    internal ulong PackedState;
    internal ulong PackedCompressions;
    internal ulong WheelSnow;
    internal ulong WheelSpeeds;
    internal byte EngineLoad;
    internal uint PackedSurfaces;
    internal double ReceivedAt;
    internal byte Phase;
    internal sbyte TurretAim;
    internal byte FuelPercent;
    internal byte PackedWeaponModeAndCooldown;
    internal byte Rounds1;
    internal byte Rounds2;
    internal byte Rounds3;
    internal byte ContactMask, Soot;
    internal ushort Magazine;
    internal ushort EngineTemperature, BarrelTemperature, Transmission;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct VehiclePresentationState
{
    internal readonly ushort Powertrain;
    internal readonly ulong PackedCompressions;
    internal readonly ulong WheelSnow;
    internal readonly ulong WheelSpeeds;
    internal readonly uint PackedSurfaces;
    internal readonly byte ContactMask, Soot;
    internal readonly float EngineTemperatureC, BarrelTemperatureC;
    internal readonly float BeltSpeed;
    internal readonly float EngineRpm;
    internal readonly float Clutch;
    internal readonly ushort Transmission;
    internal sbyte PendingGear => TransmissionGear.Unpack(Transmission & 15, true);
    internal float ShiftFraction => ((Transmission >> 4) & 63) / 63f;
    internal float GearHoldFraction => (Transmission >> 10) / 63f;
    internal readonly float TrackPhase;
    internal readonly float EngineLoad;
    internal readonly sbyte Gear;
    internal readonly byte ContactCount;
    internal readonly byte Sequence;
    internal readonly bool Brake;
    internal readonly sbyte TurretAim;
    internal readonly byte FuelPercent;
    internal readonly byte WeaponMode;
    internal readonly byte Rounds1;
    internal readonly byte Rounds2;
    internal readonly byte Rounds3;
    internal readonly byte CooldownQuantized;
    internal readonly ushort Magazine;
    internal byte ReadyCount => (byte)(Magazine & VehiclePresentationCodec.MagazineCountMask);
    internal bool ReserveFeeding => (Magazine & VehiclePresentationCodec.MagazineFeedingBit) != 0;
    internal bool HasReadyRound => (Magazine & VehiclePresentationCodec.MagazineReadyBit) != 0;
    internal byte CycleStamp => (byte)(Magazine >> VehiclePresentationCodec.MagazineCycleShift);

    internal float CooldownProgress => 1f - CooldownQuantized * (1f / 63f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal VehiclePresentationState(float beltSpeed, float engineRpm, float clutch, sbyte gear,
        byte contactCount, byte sequence, bool brake, float trackPhase = 0f,
        ulong packedCompressions = 0ul, sbyte turretAim = 0, float engineLoad = 0f,
        byte fuelPercent = byte.MaxValue, byte weaponMode = 0, byte rounds1 = 0, byte rounds2 = 0, byte rounds3 = 0,
        byte cooldownQuantized = 0, uint packedSurfaces = 0, byte contactMask = 0,
        float engineTemperatureC = 10f, float barrelTemperatureC = 10f, ushort transmission = 0, ushort magazine = 0, byte soot = 0, ulong wheelSnow = 0, ulong wheelSpeeds = 0, ushort powertrain = 0)
    {
        Powertrain = powertrain;
        PackedCompressions = packedCompressions;
        WheelSnow = wheelSnow;
        WheelSpeeds = wheelSpeeds;
        PackedSurfaces = packedSurfaces;
        ContactMask = contactMask; Soot = soot;
        EngineTemperatureC = engineTemperatureC;
        BarrelTemperatureC = barrelTemperatureC;
        BeltSpeed = beltSpeed;
        EngineRpm = engineRpm;
        Clutch = clutch;
        Transmission = transmission; Magazine = magazine;
        TrackPhase = trackPhase;
        EngineLoad = engineLoad;
        Gear = gear;
        ContactCount = contactCount;
        Sequence = sequence;
        Brake = brake;
        TurretAim = turretAim;
        FuelPercent = fuelPercent;
        WeaponMode = weaponMode;
        Rounds1 = rounds1;
        Rounds2 = rounds2;
        Rounds3 = rounds3;
        CooldownQuantized = cooldownQuantized;
    }

}

internal static class VehiclePresentationCodec
{
    private const float RpmQuantization = .5f;
    internal static bool ValidSurfaces(uint packed)
    {
        for (int i = 0; i < TrackedLayout.MaxRoadWheels; i++)
            if (((packed >> (i * 4)) & 15u) > (uint)VehicleSurfaceKind.DeepWater) return false;
        return true;
    }
    internal static ushort PackTransmission(in TrackedDriveState drive, float shiftTime)
    {
        int gear = TransmissionGear.Pack(drive.PendingGear, true);
        int remaining = (int)MathF.Round(Math.Clamp(drive.ShiftTimer / MathF.Max(.001f, shiftTime), 0, 1) * 63);
        int hold = (int)MathF.Round(Math.Clamp(drive.GearHoldTime / .8f, 0, 1) * 63);
        return (ushort)(gear | (remaining << 4) | (hold << 10));
    }
    internal const float BeltQuantization = 64f;
    internal const ushort MagazineCountMask = 127, MagazineFeedingBit = 128, MagazineReadyBit = 256;
    internal const int MagazineCycleShift = 9;
    internal static bool ValidMagazine(ushort magazine, int rounds) =>
        Core.WeaponCycleStamp.Valid((byte)(magazine >> MagazineCycleShift)) &&
        (magazine & MagazineCountMask) <= Math.Min(VehicleWeaponLimits.MaximumReady, rounds);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte PackTrackPhase(float phase)
    {
        if (!float.IsFinite(phase)) { return 0; }
        float pitch = 1;
        phase %= pitch;
        if (phase < 0f) { phase += pitch; }
        return (byte)Clamp((int)MathF.Round(phase * 255f / pitch), 0, 255);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float UnpackTrackPhase(byte phase)
        => phase * (1f / 255f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte PackWeaponModeAndCooldown(byte mode, float cooldownRemaining, float cooldownTotal)
    {
        byte sanitizedMode = mode <= 3 ? mode : (byte)0;
        if (!float.IsFinite(cooldownRemaining) || cooldownRemaining <= 0f || cooldownTotal <= 0f)
        {
            return sanitizedMode;
        }
        int quantized = Clamp((int)MathF.Ceiling(cooldownRemaining / cooldownTotal * 63f), 1, 63);
        return (byte)(sanitizedMode | (quantized << 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UnpackWeaponModeAndCooldown(byte packed, out byte mode, out byte cooldownQuantized)
    {
        mode = (byte)(packed & 0x03);
        cooldownQuantized = (byte)((packed >> 2) & 0x3F);
    }

    internal static ulong Pack(ushort itemId, byte sequence, in VehicleTelemetry state)
    {
        int belt = Clamp((int)MathF.Round(state.BeltSpeed * BeltQuantization), -2048, 2047);
        int rpm = Clamp((int)MathF.Round(state.EngineRpm * RpmQuantization), 0, 8191);
        int clutch = Clamp((int)MathF.Round(state.Clutch * 127f), 0, 127);
        int gear = TransmissionGear.Pack(state.Gear);
        int contacts = Clamp(state.ContactCount, 0, 7);
        ulong brake = state.Brake > 0.5f ? 1ul : 0ul;

        return itemId |
               ((ulong)sequence << 16) |
               ((ulong)(belt & 0x0fff) << 24) |
               ((ulong)rpm << 36) |
               ((ulong)gear << 49) |
               ((ulong)clutch << 53) |
               (brake << 60) |
               ((ulong)contacts << 61);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryUnpack(ulong packed, out ushort itemId, out VehiclePresentationState state)
    {
        itemId = (ushort)packed;
        state = default;
        if (itemId == 0) { return false; }

        int gearCode = (int)((packed >> 49) & 0x0f);

        byte sequence = (byte)(packed >> 16);
        int belt = ((int)(packed >> 4)) >> 20;
        float rpm = ((packed >> 36) & 0x1fff) * (1f / RpmQuantization);
        int clutch = (int)((packed >> 53) & 0x7f);
        bool brake = ((packed >> 60) & 1ul) != 0;
        byte contacts = (byte)((packed >> 61) & 0x07);
        sbyte gear = TransmissionGear.Unpack(gearCode);

        state = new VehiclePresentationState(
            belt * (1f / BeltQuantization),
            rpm,
            clutch * (1f / 127f),
            gear,
            contacts,
            sequence,
            brake);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryUnpackSlot(in CompactPresentationSlot slot, out VehiclePresentationState state)
    {
        ulong packed = slot.PackedState;
        ushort itemId = (ushort)packed;
        if (itemId == 0 || !ValidSurfaces(slot.PackedSurfaces) ||
            slot.Soot > 12 || slot.EngineTemperature > 11000 || slot.BarrelTemperature > 11000 ||
            !ValidMagazine(slot.Magazine, slot.Rounds1 + slot.Rounds2 + slot.Rounds3))
        {
            state = default;
            return false;
        }

        int gearCode = (int)((packed >> 49) & 0x0f);

        byte sequence = (byte)(packed >> 16);
        int belt = ((int)(packed >> 4)) >> 20;
        float rpm = ((packed >> 36) & 0x1fff) * (1f / RpmQuantization);
        int clutch = (int)((packed >> 53) & 0x7f);
        bool brake = ((packed >> 60) & 1ul) != 0;
        byte contacts = (byte)System.Numerics.BitOperations.PopCount((uint)slot.ContactMask);
        sbyte gear = TransmissionGear.Unpack(gearCode);
        ulong compressions = slot.PackedCompressions;
        float engineLoad = slot.EngineLoad * (1f / byte.MaxValue);
        UnpackWeaponModeAndCooldown(slot.PackedWeaponModeAndCooldown, out byte weaponMode, out byte cooldownQuantized);

        state = new VehiclePresentationState(
            belt * (1f / BeltQuantization),
            rpm,
            clutch * (1f / 127f),
            gear,
            contacts,
            sequence,
            brake,
            UnpackTrackPhase(slot.Phase),
            compressions,
            slot.TurretAim,
            engineLoad,
            slot.FuelPercent,
            weaponMode,
            slot.Rounds1,
            slot.Rounds2,
            slot.Rounds3,
            cooldownQuantized, slot.PackedSurfaces, slot.ContactMask,
            VehicleThermalModel.Unpack(slot.EngineTemperature), VehicleThermalModel.Unpack(slot.BarrelTemperature), slot.Transmission, slot.Magazine, slot.Soot, slot.WheelSnow, slot.WheelSpeeds, slot.Powertrain);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clamp(int value, int minimum, int maximum)
        => value < minimum ? minimum : value > maximum ? maximum : value;
}
