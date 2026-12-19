using System;
using System.Runtime.CompilerServices;
using Vostok.Core;
using Vostok.Vehicles.Core;

namespace Vostok.Weather.Snow;

// Per vehicle and axle; never a source of snow mass, height or network truth.
[InlineArray(WheelDriveline.Axles)]
internal struct TyreTrailBuffer
{
    private TyreTrail first;
}

internal readonly struct TyreTrail
{
    internal readonly object Binding;
    internal readonly uint Step;
    internal readonly int Center;
    internal readonly Vec2 Bed;
    internal readonly float Height, TravelX;
    internal TyreTrail(object binding, uint step, int center, Vec2 bed, float height, float travelX)
    {
        Binding = binding; Step = step; Center = center; Bed = bed; Height = height; TravelX = travelX;
    }
    internal const int MaxSamples = 16;

    internal readonly int Samples(object binding, uint step, Vec2 end, float travelX, float halfLength, float cell)
    {
        if (!ReferenceEquals(Binding, binding) || unchecked(step - Step) != 1u) return 1;
        float delta = end.X - Bed.X, dx = MathF.Abs(delta);
        // Translation of the *observed* contact is required. Wheelspin is not
        // travel; a relocation with no matching tangential motion is not a rut.
        float maxTravel = MathF.Max(MathF.Abs(TravelX), MathF.Abs(travelX));
        // A network/physics correction against the direction of both measured
        // travel intervals is a new endpoint, even at plausible absolute speed.
        if (dx > 2f * cell && delta * TravelX < 0 && delta * travelX < 0) return 1;
        float allowance = 2f * cell + 1.5f * maxTravel;
        float spacing = Math.Clamp(halfLength * .85f, cell, 4f * cell);
        if (!float.IsFinite(dx + allowance) || dx > allowance || dx > MaxSamples * spacing) return 1;
        return Math.Max(1, (int)MathF.Ceiling(dx / spacing));
    }
}
