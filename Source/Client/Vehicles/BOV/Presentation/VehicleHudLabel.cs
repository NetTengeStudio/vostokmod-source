using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleHudLabel
{
    internal static void Anchored(SpriteBatch sb, Vector2 anchor, Vector2 offset, string text, Color color, Color? background = null, int padding = 4)
    {
        if (string.IsNullOrEmpty(text)) return;
        Vector2 gap = offset * Math.Max(.75f, Barotrauma.GUI.Scale);
        Vector2 size = Barotrauma.GUIStyle.SmallFont.MeasureString(text) + new Vector2(padding * 2);
        Vector2 at = anchor + gap;
        int width = Barotrauma.GameMain.GraphicsWidth, height = Barotrauma.GameMain.GraphicsHeight;
        if (at.X + size.X > width - 4) at.X = anchor.X - gap.X - size.X;
        if (at.Y + size.Y > height - 4) at.Y = anchor.Y - gap.Y - size.Y;
        at = Vector2.Clamp(at, new Vector2(4), new Vector2(MathF.Max(4, width - size.X - 4), MathF.Max(4, height - size.Y - 4)));
        Barotrauma.GUI.DrawString(sb, at, text, color, background, padding, Barotrauma.GUIStyle.SmallFont, Barotrauma.ForceUpperCase.No);
    }

}
