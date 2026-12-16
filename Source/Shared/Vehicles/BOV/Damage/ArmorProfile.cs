using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal enum PenetratorKind : byte
{
    Kinetic,
    ShapedCharge,
    Fragment
}

internal readonly struct ArmorProfile
{
    internal readonly float KineticFront, KineticSide, KineticRear, KineticTop;
    internal readonly float ChemicalFront, ChemicalSide, ChemicalRear, ChemicalTop;

    internal ArmorProfile(float kineticFront, float kineticSide, float kineticRear, float kineticTop,
        float chemicalFront, float chemicalSide, float chemicalRear, float chemicalTop)
    {
        KineticFront = kineticFront; KineticSide = kineticSide; KineticRear = kineticRear; KineticTop = kineticTop;
        ChemicalFront = chemicalFront; ChemicalSide = chemicalSide; ChemicalRear = chemicalRear; ChemicalTop = chemicalTop;
    }

    internal ArmorProfile(float kineticFront, float kineticSide, float kineticRear, float chemicalFront, float chemicalSide, float chemicalRear)
        : this(kineticFront, kineticSide, kineticRear, kineticSide, chemicalFront, chemicalSide, chemicalRear, chemicalSide) { }

    internal ArmorProfile(float front, float side, float rear) : this(front, side, rear, front, side, rear) { }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Against(Vector2 incomingLocal, PenetratorKind kind)
    {
        int facing = Facing(incomingLocal);
        return kind == PenetratorKind.ShapedCharge
            ? facing == FacingFront ? ChemicalFront : facing == FacingSide ? ChemicalSide : facing == FacingRear ? ChemicalRear : ChemicalTop
            : facing == FacingFront ? KineticFront : facing == FacingSide ? KineticSide : facing == FacingRear ? KineticRear : KineticTop;
    }

    internal const int FacingFront = 0, FacingSide = 1, FacingRear = 2, FacingTop = 3;

    internal float Against(Vector2 incomingLocal, PenetratorKind kind, bool flank)
    {
        int facing = Facing(incomingLocal);
        if (!flank || facing == FacingSide || facing == FacingTop) return Against(incomingLocal, kind);
        return kind == PenetratorKind.ShapedCharge ? ChemicalSide : KineticSide;
    }

    internal static bool Flank(uint seed, float chance)
    {
        seed ^= seed >> 16; seed *= 0x85ebca6bu; seed ^= seed >> 13; seed *= 0xc2b2ae35u; seed ^= seed >> 16;
        return (seed >> 8) * (1f / 16777216f) < chance;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Facing(Vector2 incomingLocal)
    {
        if (MathF.Abs(incomingLocal.X) <= MathF.Abs(incomingLocal.Y) * .55f) return incomingLocal.Y > 0f ? FacingTop : FacingSide;
        return incomingLocal.X < 0f ? FacingFront : FacingRear;
    }
}

internal static class VehiclePenetrator
{
    internal static PenetratorKind For(Physics.VehicleAmmunitionType type) => type switch
    {
        Physics.VehicleAmmunitionType.Heat => PenetratorKind.ShapedCharge,
        Physics.VehicleAmmunitionType.HighExplosive => PenetratorKind.Fragment,
        _ => PenetratorKind.Kinetic
    };
}
