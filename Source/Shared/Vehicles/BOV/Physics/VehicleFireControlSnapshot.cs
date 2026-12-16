using System;

namespace Vostok.Vehicles.Physics;

internal enum VehicleRangeCommand : byte { Pulse = 1, ManualUp, ManualDown, Clear, Charge, Trajectory, Last = Trajectory }
internal enum VehicleRangeStatus : byte { Standby, Measuring, Tracking, Manual, NoReturn, NoSolution, NoPower, Overheated, Damaged, Mission }

internal readonly struct VehicleFireControlSnapshot
{
    internal readonly VehicleRangeStatus Status;
    internal readonly float RangeMetres, Elevation, FlightSeconds, EnergyFraction, TemperatureC;
    internal readonly bool HasSolution, HighAngle;
    internal readonly byte Charge;

    internal VehicleFireControlSnapshot(VehicleRangeStatus status, float range, float elevation, float seconds,
        float energy, float temperature, bool solution, byte charge = 0, bool highAngle = false)
    { Status = status; RangeMetres = range; Elevation = elevation; FlightSeconds = seconds;
        EnergyFraction = energy; TemperatureC = temperature; HasSolution = solution; Charge = charge; HighAngle = highAngle; }

    private const float RangeUnitsPerMetre = 4, ElevationUnitsPerRadian = 20000, FlightUnitsPerSecond = 500;
    private const int MaximumRange = 65535, MaximumElevation = 60000, MaximumFlight = 32767, MaximumCharge = 7;

    internal uint PackHeader(ushort id, byte sequence) => id | (uint)sequence << 16 | (uint)Status << 24 |
        (HasSolution ? 1u << 28 : 0) | (uint)Math.Min((int)Charge, MaximumCharge) << 29;
    internal uint PackRange() => (uint)Math.Clamp((int)MathF.Round(RangeMetres * RangeUnitsPerMetre), 0, MaximumRange) |
        (uint)Math.Clamp((int)MathF.Round(EnergyFraction * 255), 0, 255) << 16 |
        (uint)Math.Clamp((int)MathF.Round(TemperatureC), 0, 255) << 24;
    internal uint PackSolution() => (uint)Math.Clamp((int)MathF.Round((Elevation + 1) * ElevationUnitsPerRadian), 0, MaximumElevation) |
        (uint)Math.Clamp((int)MathF.Round(FlightSeconds * FlightUnitsPerSecond), 0, MaximumFlight) << 16 | (HighAngle ? 1u << 31 : 0);

    internal static bool TryUnpack(uint header, uint range, uint solution, out VehicleFireControlSnapshot result)
    {
        result = default;
        byte status = (byte)(header >> 24 & 15);
        if ((ushort)header == 0 || status > (byte)VehicleRangeStatus.Mission || (solution & 65535) > MaximumElevation) return false;
        float elevation = (solution & 65535) / ElevationUnitsPerRadian - 1;
        bool valid = (header & 1u << 28) != 0;
        if (valid && status != (byte)VehicleRangeStatus.Tracking && status != (byte)VehicleRangeStatus.Manual && status != (byte)VehicleRangeStatus.Mission) return false;
        result = new((VehicleRangeStatus)status, (range & 65535) / RangeUnitsPerMetre, elevation, (solution >> 16 & MaximumFlight) / FlightUnitsPerSecond,
            (range >> 16 & 255) / 255f, range >> 24, valid, (byte)(header >> 29), (solution & 1u << 31) != 0);
        return true;
    }
}
