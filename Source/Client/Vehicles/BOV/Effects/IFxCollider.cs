using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal interface IFxCollider
{
    bool Ready { get; }
    float CellSize { get; }
    bool Solid(Vector2 point);
    Vector2 Normal(Vector2 point);
}
