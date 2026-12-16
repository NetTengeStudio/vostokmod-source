using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal readonly struct ImpactFrame
{
    internal readonly Vector2 Carried, Travel;

    internal ImpactFrame(Vector2 carried, Vector2 travel)
    {
        Carried = carried;
        float square = travel.LengthSquared();
        Travel = square > .0001f && float.IsFinite(square) ? travel / MathF.Sqrt(square) : travel;
    }

    internal bool Valid => float.IsFinite(Carried.X) && float.IsFinite(Carried.Y) && Carried.LengthSquared() <= 1e12f &&
        float.IsFinite(Travel.X) && float.IsFinite(Travel.Y) && Travel.LengthSquared() <= 1.0001f;

    internal byte PackedTravel => Travel.LengthSquared() > .0001f ? Pack(Travel) : byte.MaxValue;

    internal static byte Pack(Vector2 direction) => (byte)Math.Clamp((int)MathF.Round(
        (MathF.Atan2(direction.Y, direction.X) + MathF.PI) * (254f / MathF.Tau)), 0, 254);

    internal static ImpactFrame Read(Vector2 carried, byte travel) => new(carried, travel == byte.MaxValue ? Vector2.Zero :
        new Vector2(MathF.Cos(travel * (MathF.Tau / 254f) - MathF.PI), MathF.Sin(travel * (MathF.Tau / 254f) - MathF.PI)));
}
