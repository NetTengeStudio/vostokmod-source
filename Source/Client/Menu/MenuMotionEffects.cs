using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Menu;

internal static class MenuMotionEffects
{
    internal const int BloomLimit = 60;

    internal static Texture2D BuildBloom(GraphicsDevice device, float[] mask, int width, int height)
    {
        var temp = new float[mask.Length];
        void Blur(int radius)
        {
            for (int i = 0; i < 3; i++)
            {
                Filter(mask, temp, width, height, radius);
                Filter(temp, mask, height, width, radius);
            }
        }
        Blur(2);
        var near = (float[])mask.Clone();
        Blur(5);
        var pixels = new Color[mask.Length];
        for (int i = 0; i < pixels.Length; i++)
        {
            float energy = MathF.Max(0, 1.15f * near[i] + .85f * mask[i]);
            int alpha = (int)MathF.Round(255 * (1 - MathF.Exp(-energy)));
            pixels[i] = new Color(255, 255, 255, alpha);
        }
        var texture = new Texture2D(device, width, height, false, SurfaceFormat.Color);
        try { texture.SetData(pixels); return texture; }
        catch { texture.Dispose(); throw; }
    }

    private static void Filter(float[] src, float[] dst, int width, int height, int radius)
    {
        float weight = 1f / (radius * 2 + 1);
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            float sum = 0;
            for (int x = -radius; x < width; x++)
            {
                if (x + radius < width) sum += src[row + x + radius];
                if (x > radius) sum -= src[row + x - radius - 1];
                if (x >= 0) dst[x * height + y] = sum * weight;
            }
        }
    }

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
