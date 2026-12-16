using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal readonly struct EffectAnchor
{
    internal readonly Vector2 Origin, Up, Along;
    internal readonly bool Submerged;

    internal EffectAnchor(Vector2 origin, Vector2 up, Vector2 along, bool submerged)
    { Origin = origin; Up = up; Along = along; Submerged = submerged; }

    internal Vector2 Point(Vector2 offset) => Origin + Along * offset.X + Up * offset.Y;
}
