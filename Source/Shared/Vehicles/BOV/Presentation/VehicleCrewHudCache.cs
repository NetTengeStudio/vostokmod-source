using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Vostok.Vehicles;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct VehicleCrewHudTelemetryKey : IEquatable<VehicleCrewHudTelemetryKey>
{
    internal readonly ushort SpeedKmh;
    internal readonly ushort RpmStep;
    internal readonly byte FuelPercent;
    internal readonly sbyte Gear;
    internal readonly byte Mode;
    internal readonly byte Rounds1;
    internal readonly byte Rounds2;
    internal readonly byte CooldownStep;

    internal VehicleCrewHudTelemetryKey(
        int speedKmh,
        int rpmStep,
        int fuelPercent,
        sbyte gear,
        byte mode,
        byte rounds1,
        byte rounds2,
        byte cooldownStep)
    {
        SpeedKmh = (ushort)Math.Clamp(speedKmh, 0, 360);
        RpmStep = (ushort)Math.Clamp(rpmStep, 0, 1100);
        FuelPercent = (byte)Math.Clamp(fuelPercent, 0, 100);
        Gear = gear;
        Mode = mode;
        Rounds1 = rounds1;
        Rounds2 = rounds2;
        CooldownStep = cooldownStep;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(VehicleCrewHudTelemetryKey other)
        => SpeedKmh == other.SpeedKmh &&
           RpmStep == other.RpmStep &&
           FuelPercent == other.FuelPercent &&
           Gear == other.Gear &&
           Mode == other.Mode &&
           Rounds1 == other.Rounds1 &&
           Rounds2 == other.Rounds2 &&
           CooldownStep == other.CooldownStep;

    public override bool Equals(object obj) => obj is VehicleCrewHudTelemetryKey other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(SpeedKmh, RpmStep, FuelPercent, Gear, Mode, Rounds1, Rounds2, CooldownStep);
}

internal static class VehicleCrewHudCache
{
    private static readonly string[] SpeedStrings = CreateSpeedStrings();
    private static readonly string[] FuelStrings = CreateFuelStrings();
    private static readonly string[] CountStrings = CreateCountStrings();
    private static readonly string[] RpmStrings = CreateRpmStrings();
    private static readonly string[] GearStrings = { "R", "N", "1", "2", "3", "4", "5", "6", "7", "8" };
    private static readonly string[] ReverseGearStrings = { "N", "R", "R2", "R3", "R4", "R5", "R6", "R7" };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string FormatSpeedKmh(float speedKmh)
    {
        int index = float.IsFinite(speedKmh)
            ? Math.Clamp((int)MathF.Round(MathF.Abs(speedKmh)), 0, SpeedStrings.Length - 1)
            : 0;
        return SpeedStrings[index];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string FormatFuelPercent(float fraction)
    {
        int index = float.IsFinite(fraction)
            ? Math.Clamp((int)MathF.Round(fraction * 100f), 0, FuelStrings.Length - 1)
            : 0;
        return FuelStrings[index];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string FormatCount(byte count) => CountStrings[count];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string FormatRpm(float rpm)
    {
        int step = float.IsFinite(rpm)
            ? Math.Clamp((int)MathF.Round(rpm * 0.1f), 0, RpmStrings.Length - 1)
            : 0;
        return RpmStrings[step];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string FormatGear(sbyte gear)
    {
        if (gear < 0) return ReverseGearStrings[Math.Clamp(-(int)gear, 1, ReverseGearStrings.Length - 1)];
        int index = Math.Clamp(gear + 1, 0, GearStrings.Length - 1);
        return GearStrings[index];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string FitNameCached(
        string name,
        int maxChars,
        ref string cachedRawName,
        ref int cachedMaxChars,
        ref string cachedResult)
    {
        if (string.IsNullOrEmpty(name)) { return "CREW"; }
        if (ReferenceEquals(name, cachedRawName) && maxChars == cachedMaxChars && cachedResult != null)
        {
            return cachedResult;
        }

        cachedRawName = name;
        cachedMaxChars = maxChars;
        if (maxChars <= 1)
        {
            cachedResult = "…";
            return cachedResult;
        }
        if (name.Length <= maxChars)
        {
            cachedResult = name;
            return cachedResult;
        }

        cachedResult = string.Create(maxChars, name, static (dst, src) =>
        {
            src.AsSpan(0, dst.Length - 1).CopyTo(dst);
            dst[^1] = '…';
        });
        return cachedResult;
    }

    private static readonly string[] TemperatureStrings = CreateTemperatureStrings();

    internal static string Temperature(float celsius) =>
        TemperatureStrings[float.IsFinite(celsius) ? Math.Clamp((int)MathF.Round(celsius), -100, 1000) + 100 : 110];

    private static string[] CreateTemperatureStrings()
    {
        string[] table = new string[1101];
        for (int i = 0; i < table.Length; i++) table[i] = (i - 100).ToString(CultureInfo.InvariantCulture) + " °C";
        return table;
    }

    private static string[] CreateSpeedStrings()
    {
        string[] table = new string[361];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = i.ToString(CultureInfo.InvariantCulture) + " km/h";
        }
        return table;
    }

    private static string[] CreateFuelStrings()
    {
        string[] table = new string[101];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = i.ToString(CultureInfo.InvariantCulture) + "%";
        }
        return table;
    }

    private static string[] CreateCountStrings()
    {
        string[] table = new string[256];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = i.ToString(CultureInfo.InvariantCulture);
        }
        return table;
    }

    private static string[] CreateRpmStrings()
    {
        string[] table = new string[1101];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = (i * 10).ToString(CultureInfo.InvariantCulture) + " RPM";
        }
        return table;
    }
}
