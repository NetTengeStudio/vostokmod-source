using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleHudPrimitives
{
    private static Texture2D stroke;
    private static readonly Texture2D[] rings = new Texture2D[32];
    private static bool attempted;

    internal static string Initialize(GraphicsDevice device)
    {
        if (stroke != null || attempted || device == null) return null;
        attempted = true;
        try { Build(device); return null; }
        catch (Exception exception)
        {
            Dispose(); attempted = true;
            return "BOV_HUD primitive resources: " + exception.Message;
        }
    }

    private static void Build(GraphicsDevice device)
    {
        const int w = 64, h = 16;
        Color[] pixels = new Color[w * h];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            float dx = MathF.Max(6f - (x + .5f), MathF.Max(x + .5f - 58f, 0f));
            float dy = y + .5f - 8f;
            float coverage = Math.Clamp(6.5f - MathF.Sqrt(dx * dx + dy * dy), 0f, 1f);
            byte alpha = (byte)MathF.Round(coverage * 255f);
            pixels[y * w + x] = new Color(alpha, alpha, alpha, alpha);
        }
        stroke = new Texture2D(device, w, h);
        stroke.SetData(pixels);
        for (int variant = 0; variant < rings.Length; variant++)
        {
            const int size = 128;
            Color[] ringPixels = new Color[size * size];
            float thickness = 32f * (.025f + variant / 16f);
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = x + .5f - 64f, dy = y + .5f - 64f;
                float radius = MathF.Sqrt(dx * dx + dy * dy);
                float edge = MathF.Abs(radius - 32f) - thickness * .5f;
                byte alpha = (byte)MathF.Round(Math.Clamp(.5f - edge, 0f, 1f) * 255f);
                ringPixels[y * size + x] = new Color(alpha, alpha, alpha, alpha);
            }
            Texture2D texture = new(device, size, size, true, SurfaceFormat.Color);
            rings[variant] = texture;
            int level = 0, side = size;
            while (true)
            {
                texture.SetData(level++, null, ringPixels, 0, ringPixels.Length);
                if (side == 1) break;
                int nextSide = side / 2;
                Color[] reduced = new Color[nextSide * nextSide];
                for (int y = 0; y < nextSide; y++)
                for (int x = 0; x < nextSide; x++)
                {
                    int i = y * 2 * side + x * 2;
                    byte alpha = (byte)((ringPixels[i].A + ringPixels[i + 1].A +
                        ringPixels[i + side].A + ringPixels[i + side + 1].A + 2) / 4);
                    reduced[y * nextSide + x] = new Color(alpha, alpha, alpha, alpha);
                }
                ringPixels = reduced; side = nextSide;
            }
        }
    }

    internal static void Line(SpriteBatch sb, Vector2 from, Vector2 to, Color color, float width)
    {
        if (stroke == null || width <= 0f) return;
        Vector2 delta = to - from;
        float length = delta.Length();
        if (length <= .001f) return;
        sb.Draw(stroke, from, null, color, MathF.Atan2(delta.Y, delta.X), new Vector2(6, 8),
            new Vector2(length / 52f, width / 12f), SpriteEffects.None, 0f);
    }

    internal static void Ring(SpriteBatch sb, Vector2 center, float radius, Color color, float width)
    {
        if (radius <= 0f) return;
        int variant = Math.Clamp((int)MathF.Round((width / radius - .025f) * 16f), 0, rings.Length - 1);
        if (rings[variant] == null) return;
        sb.Draw(rings[variant], center, null, color, 0f, new Vector2(64), radius / 32f, SpriteEffects.None, 0f);
    }

    internal static void Dispose()
    {
        attempted = false;
        stroke?.Dispose(); stroke = null;
        for (int i = 0; i < rings.Length; i++) { rings[i]?.Dispose(); rings[i] = null; }
    }
}
