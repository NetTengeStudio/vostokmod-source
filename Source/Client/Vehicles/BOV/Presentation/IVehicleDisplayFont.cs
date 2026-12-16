using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal interface IVehicleDisplayFont
{
    Vector2 Measure(string text, float scale);
    void Draw(SpriteBatch batch, string text, Vector2 position, Color color, float scale);
}
