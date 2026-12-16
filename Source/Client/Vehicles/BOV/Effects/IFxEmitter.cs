using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal interface IFxEmitter
{
    int Quality { get; }
    float Random();
    void Emit(FxEffect effect, Vector2 position, Vector2 velocity, float angle = 0, float scale = 1, float intensity = 1,
        float delay = 0, Vector2 groundNormal = default);
}
