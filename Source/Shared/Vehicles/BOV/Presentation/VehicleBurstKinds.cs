namespace Vostok.Vehicles;

internal enum VehicleBurstProfile : byte { Fragmentation, Shaped, MultiPurpose }

internal enum VehicleBurstSurface : byte { Air, Earth, Metal, Structure, Flesh, Water }

internal enum VehicleHitKind : byte { Kinetic = 0, ShapedCharge = 1, Fragment = 2, Other = 3 }

internal enum MachineGunImpact : byte
{
    Metal = 1, Flesh = 2, Earth = 3,
    ArmorStopped = 4,
    ArmorPerforated = 5,
    ArmorGlance = 6,
    Last = ArmorGlance
}
