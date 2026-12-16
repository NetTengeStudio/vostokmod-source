using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleMissileBody
{
    internal const int Width = 256, Height = 32, BodyRows = 12;
    private const float NoseShare = .18f, FinShare = .14f, NozzleShare = .015f;
    private static Texture2D texture;

    internal static Texture2D Get(GraphicsDevice graphics)
    {
        if (texture is { IsDisposed: false } && ReferenceEquals(texture.GraphicsDevice, graphics)) return texture;
        Dispose();
        texture = Build(graphics);
        return texture;
    }

    internal static void Dispose() { texture?.Dispose(); texture = null; }

    private static Texture2D Build(GraphicsDevice graphics)
    {
        var pixels = new Color[Width * Height];
        float radius = BodyRows * .5f, half = Height * .5f;
        for (int x = 0; x < Width; x++)
        {
            float u = (x + .5f) / Width;
            float r = u > 1f - NoseShare ? radius * MathF.Sqrt(MathF.Max(0f, 1f - MathF.Pow((u - (1f - NoseShare)) / NoseShare, 2f))) : radius;
            float fin = u < FinShare ? radius + (half - radius) * (1f - u / FinShare) : 0f;
            for (int y = 0; y < Height; y++)
            {
                float dy = y + .5f - half, a = MathF.Abs(dy);
                Color pixel = Color.Transparent;
                if (a <= r)
                {
                    float shade = .55f + .4f * MathF.Sqrt(MathF.Max(0f, 1f - dy * dy / (radius * radius))) - .12f * dy / radius;
                    if (u < NozzleShare) shade *= .35f;
                    byte v = (byte)Math.Clamp((int)(shade * 255f), 0, 255);
                    pixel = new Color(v, v, v, (byte)255);
                }
                else if (a <= fin && a > radius * .4f)
                {
                    byte v = (byte)(dy < 0 ? 150 : 110);
                    pixel = new Color(v, v, v, (byte)255);
                }
                pixels[y * Width + x] = pixel;
            }
        }
        pixels[0] = Color.White;
        var result = new Texture2D(graphics, Width, Height);
        try { result.SetData(pixels); return result; }
        catch { result.Dispose(); throw; }
    }
}
