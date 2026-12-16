using System;

namespace Vostok.Vehicles.Core;

internal enum VehicleBulletClass : byte { Rifle, Heavy, Autocannon }

internal static class VehicleBulletClasses
{
    private const float HeavyMass = .02f, AutocannonMass = .15f;

    internal static VehicleBulletClass Of(float massKg) =>
        massKg >= AutocannonMass ? VehicleBulletClass.Autocannon : massKg >= HeavyMass ? VehicleBulletClass.Heavy : VehicleBulletClass.Rifle;

    internal static float Scale(VehicleBulletClass kind) => kind switch { VehicleBulletClass.Autocannon => 2.9f, VehicleBulletClass.Heavy => 1.7f, _ => 1f };

    internal static float CaseLength(VehicleBulletClass kind) => kind switch { VehicleBulletClass.Autocannon => 16.5f, VehicleBulletClass.Heavy => 10.8f, _ => 5.4f };
}
