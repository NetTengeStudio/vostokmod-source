using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal enum AddOnKind : byte { Explosive, Screen, Plate, Stowage }

internal enum AddOnChange : byte { None, Damaged, Lost }

internal readonly struct AddOnSection
{
    internal const int Capacity = 64;
    internal const float InitiationLethality = .06f;
    internal readonly Rectangle Bounds;
    internal readonly float KineticFactor, ChemicalFactor, ToughnessJoules;
    internal readonly byte Facings;
    internal readonly AddOnKind Kind;

    internal AddOnSection(Rectangle bounds, float kineticFactor, float chemicalFactor, byte facings, AddOnKind kind = AddOnKind.Explosive,
        float toughnessJoules = 0f)
    {
        Bounds = bounds; KineticFactor = kineticFactor; ChemicalFactor = chemicalFactor; Facings = facings; Kind = kind;
        ToughnessJoules = toughnessJoules > 0f ? toughnessJoules : DefaultToughness(kind);
    }

    internal static float DefaultToughness(AddOnKind kind) => kind switch
    {
        AddOnKind.Screen => 60_000f,
        AddOnKind.Plate => 400_000f,
        AddOnKind.Stowage => 30_000f,
        _ => 90_000f
    };

    internal const byte FacingsEnds = 5, FacingsSides = 7, FacingsAll = 15;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Covers(Vector2 local, int facing, float margin) =>
        (Facings & (1 << facing)) != 0 &&
        local.X >= Bounds.Left - margin && local.X <= Bounds.Right + margin &&
        local.Y >= Bounds.Top - margin && local.Y <= Bounds.Bottom + margin;

    internal float Factor(PenetratorKind kind) => kind switch
    {
        PenetratorKind.ShapedCharge => ChemicalFactor,
        PenetratorKind.Kinetic => KineticFactor,
        _ => 1f
    };
}

internal static class AddOnSections
{
    private const float ContactMargin = 18f;

    internal static int Find(ReadOnlySpan<AddOnSection> sections, ulong lost, Vector2 local, Vector2 incomingLocal)
    {
        int facing = ArmorProfile.Facing(incomingLocal);
        for (int i = 0; i < sections.Length; i++)
            if ((lost & (1ul << i)) == 0 && sections[i].Covers(local, facing, ContactMargin)) return i;
        return -1;
    }

    internal static ulong InRadius(ReadOnlySpan<AddOnSection> sections, ulong lost, Vector2 local, float radius)
    {
        ulong hits = 0;
        float radiusSquared = radius * radius;
        for (int i = 0; i < sections.Length; i++)
        {
            if ((lost & (1ul << i)) != 0) continue;
            Rectangle b = sections[i].Bounds;
            float dx = MathF.Max(MathF.Max(b.Left - local.X, 0), local.X - b.Right);
            float dy = MathF.Max(MathF.Max(b.Top - local.Y, 0), local.Y - b.Bottom);
            if (dx * dx + dy * dy <= radiusSquared) hits |= 1ul << i;
        }
        return hits;
    }

    internal static ulong Mask(int count) => count >= 64 ? ulong.MaxValue : (1ul << count) - 1ul;
}
