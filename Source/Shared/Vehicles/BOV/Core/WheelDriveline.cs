using System;
using System.Runtime.CompilerServices;

namespace Vostok.Vehicles.Core;

internal struct WheelDriveState
{
    internal float Speed, Deflection;
}

[InlineArray(WheelDriveline.Axles)]
internal struct WheelDriveBuffer
{
    private WheelDriveState first;
}

internal static class WheelDriveline
{
    internal const int Axles = 3;
    internal const float SpeedStep = .01f;

    internal static ulong Pack(in WheelDriveBuffer wheels)
    {
        ulong packed = 0;
        for (int i = 0; i < Axles; i++)
        {
            float speed = wheels[i].Speed;
            short value = float.IsFinite(speed) ? (short)Math.Clamp(MathF.Round(speed / SpeedStep), short.MinValue, short.MaxValue) : (short)0;
            packed |= (ulong)(ushort)value << (i * 16);
        }
        return packed;
    }

    internal static float Speed(ulong packed, int axle) => (short)(packed >> (axle * 16)) * SpeedStep;

    internal static ushort Powertrain(float fuelRack, float shaftTorque, float referenceTorque)
    {
        int fuel = (int)Math.Clamp(MathF.Round(fuelRack * 255), 0, 255);
        int load = referenceTorque > 0 ? (int)Math.Clamp(MathF.Round(shaftTorque / referenceTorque * 127), -127, 127) : 0;
        return (ushort)(fuel | ((byte)(sbyte)load << 8));
    }
    internal static float Fuel(ushort state) => (byte)state / 255f;
    internal static float Load(ushort state) => (sbyte)(state >> 8) / 127f;

    internal static double Energy(in WheelDriveBuffer wheels, in DrivetrainSpec spec, WheeledSpec wheeled)
    {
        double energy = 0;
        for (int i = 0; i < Axles; i++)
            energy += .5 * spec.TrackEquivalentMass * wheeled.InertiaShare[i] * wheels[i].Speed * wheels[i].Speed;
        return energy;
    }
}
