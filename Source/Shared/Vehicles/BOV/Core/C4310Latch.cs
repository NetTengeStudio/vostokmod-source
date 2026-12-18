using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal struct C4310Latch
{
    internal float Fraction { get; private set; }
    internal bool Opening { get; private set; }
    internal bool Moving { get; private set; }
    internal readonly bool Settled => !Moving && Fraction is 0 or 1;
    internal readonly bool NextOpen => Moving ? !Opening : Fraction == 0 || Fraction < 1 && !Opening;

    internal void Start(bool open)
    {
        Opening = open;
        Moving = open ? Fraction < 1 : Fraction > 0;
    }

    internal void Stop(float fraction)
    {
        Fraction = Math.Clamp(fraction, 0, 1);
        Moving = false;
    }

    internal void Advance(float dt, bool rear)
    {
        if (!Moving || !float.IsFinite(dt) || dt <= 0) return;
        float seconds = rear ? Opening ? 1.08f : 0.92f : Opening ? 0.92f : 0.78f;
        float change = MathF.Min(dt, .1f) / seconds;
        Fraction = Opening ? MathF.Min(1, Fraction + change) : MathF.Max(0, Fraction - change);
        Moving = Fraction is > 0 and < 1;
    }

    internal readonly ushort Pack() => (ushort)((int)MathF.Round(Fraction * 16383) | (Opening ? 16384 : 0) | (Moving ? 32768 : 0));

    internal static C4310Latch Unpack(ushort bits) => new()
    {
        Fraction = (bits & 16383) / 16383f,
        Opening = (bits & 16384) != 0,
        Moving = (bits & 32768) != 0
    };
}

internal readonly struct C4310Leaf
{
    internal const int Count = 4;
    internal readonly Vector3 Contact;
    internal readonly MeshArticulation.PartShape Shape;
    internal readonly Vector2 HalfSweep, Centre;

    private C4310Leaf(int index, Vector3 pivot, Vector3 contact, float width, Vector2 centre, Vector2 halfSweep)
    {
        Contact = contact;
        Shape = new((int)VehicleMeshPartKind.Hatch, index, pivot, pivot, pivot + Vector3.UnitX * width);
        Centre = centre;
        HalfSweep = halfSweep;
    }

    internal static C4310Leaf At(int index)
    {
        int side = (index & 1) == 0 ? 1 : -1;
        if (index < 2)
            return new(index, new(-3.4123945f, 1.31055f, side * 1.1297f), new(-2.368f, 1.222f, side * 1.14859f),
                1.0886f, new(-3.02f, 1.31f), new(.88f, .78f));
        float z = side > 0 ? 1.1481099f : -1.1445055f;
        Vector3 grip = side > 0 ? new(3.245f, 1.08f, 1.16517f) : new(3.336f, 1.63f, -1.20392f);
        return new(index, new(2.15f, 1.5f, z), grip, 1.2f, new(2.55f, 1.475f), new(.97f, .66f));
    }

    internal Vector3 Position(float fraction)
    {
        float side = MathF.Sign(Shape.Pivot.Z);
        Vector3 inside = Shape.Wheel < 2 ? new(-2.55f, 1.2f, side * .97562f) : new(2.35f, 1.16f, Shape.Pivot.Z - side * .06f);
        return Vector3.Transform(MeshArticulation.HatchSwing(fraction) > 5f / 6f ? inside : Contact,
            MeshArticulation.Hatch(in Shape, fraction, HatchHinge.Leaf));
    }
    internal static int Side(int seat, bool negative) => (seat < 2 ? 0 : 2) + (negative ? 1 : 0);
    internal static ulong Seats(int index) => index < 2 ? 3UL : 0x3fcUL;
}
