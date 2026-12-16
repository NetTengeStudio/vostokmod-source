using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Menu;

internal static class MenuMotionEffects
{
    internal static void DrawRail(MenuCanvas canvas, SpriteBatch batch, Texture2D white,
        Vector2 anchor, Vector2 bar, Color rail, MenuPose pose, bool reduced)
    {
        Vector2 origin = anchor - bar * .5f;
        if (!reduced)
        {
            float t = Math.Clamp(1f - pose.Travel, 0f, 1f);
            float inset = MathF.Min(24f, bar.Y * .875f) * (t * t * (3f - 2f * t));
            origin.X += inset;
            bar.X -= inset;
        }
        canvas.Quad(batch, white, origin, bar, new Vector4(0, 0, 1, 1), rail, rail);
    }
}
