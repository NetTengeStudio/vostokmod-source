using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleTextureMips
{
    internal readonly struct PreparedTexture
    {
        internal readonly int Width, Height;
        internal readonly Color[][] Mips;
        internal PreparedTexture(int width, int height, Color[][] mips) { Width = width; Height = height; Mips = mips; }
    }

    // Off-thread CPU decode + mip-pyramid generation: eliminates main-thread PNG decode & GPU GetData stalls!
    internal static PreparedTexture DecodeCpu(byte[] fileBytes)
    {
        using MemoryStream ms = new(fileBytes, false);
        byte[] rgba = Texture2D.TextureDataFromStream(ms, out int width, out int height, out _);
        Color[] level0 = new Color[width * height];
        MemoryMarshal.Cast<byte, Color>(rgba.AsSpan(0, width * height * 4)).CopyTo(level0);
        if (width < 4 || height < 4)
            return new PreparedTexture(width, height, new[] { level0 });

        var levels = new List<Color[]>(12) { level0 };
        Color[] level = level0;
        int w = width, h = height;
        while (w > 1 || h > 1)
        {
            int nextWidth = Math.Max(1, w / 2), nextHeight = Math.Max(1, h / 2);
            Color[] next = new Color[nextWidth * nextHeight];
            for (int y = 0; y < nextHeight; y++)
            {
                int y0 = Math.Min(y * 2, h - 1), y1 = Math.Min(y0 + 1, h - 1);
                int row0 = y0 * w, row1 = y1 * w, dstRow = y * nextWidth;
                for (int x = 0; x < nextWidth; x++)
                {
                    int x0 = Math.Min(x * 2, w - 1), x1 = Math.Min(x0 + 1, w - 1);
                    next[dstRow + x] = Downsample(level[row0 + x0], level[row0 + x1], level[row1 + x0], level[row1 + x1]);
                }
            }
            levels.Add(next);
            level = next; w = nextWidth; h = nextHeight;
        }
        return new PreparedTexture(width, height, levels.ToArray());
    }

    internal static Texture2D Upload(GraphicsDevice graphics, in PreparedTexture prepared)
    {
        bool mipMap = prepared.Mips.Length > 1;
        Texture2D result = new(graphics, prepared.Width, prepared.Height, mipMap, SurfaceFormat.Color);
        int levels = Math.Min(result.LevelCount, prepared.Mips.Length);
        for (int i = 0; i < levels; i++)
            SetLevel(result, i, prepared.Mips[i]);
        return result;
    }

    internal static Texture2D Build(GraphicsDevice graphics, Texture2D source)
    {
        int width = source.Width, height = source.Height;
        if (width < 4 || height < 4 || source.LevelCount > 1) return source;
        Color[] level = new Color[width * height];
        source.GetData(level);
        Texture2D result = new(graphics, width, height, true, SurfaceFormat.Color);
        SetLevel(result, 0, level);
        for (int index = 1; width > 1 || height > 1; index++)
        {
            int nextWidth = Math.Max(1, width / 2), nextHeight = Math.Max(1, height / 2);
            Color[] next = new Color[nextWidth * nextHeight];
            for (int y = 0; y < nextHeight; y++)
                for (int x = 0; x < nextWidth; x++)
                {
                    int x0 = Math.Min(x * 2, width - 1), x1 = Math.Min(x0 + 1, width - 1);
                    int y0 = Math.Min(y * 2, height - 1), y1 = Math.Min(y0 + 1, height - 1);
                    next[y * nextWidth + x] = Downsample(level[y0 * width + x0], level[y0 * width + x1],
                        level[y1 * width + x0], level[y1 * width + x1]);
                }
            SetLevel(result, index, next);
            level = next; width = nextWidth; height = nextHeight;
        }
        source.Dispose();
        return result;
    }

    private static void SetLevel(Texture2D texture, int level, Color[] pixels)
    {
        Rectangle area = new(0, 0, Math.Max(1, texture.Width >> level), Math.Max(1, texture.Height >> level));
        texture.SetData(level, area, pixels, 0, pixels.Length);
    }

    private static Color Downsample(Color a, Color b, Color c, Color d)
    {
        int weight = a.A + b.A + c.A + d.A;
        int coverage = Math.Max(Math.Max(a.A, b.A), Math.Max(c.A, d.A));
        if (weight == 0) return new Color((a.R + b.R + c.R + d.R + 2) >> 2, (a.G + b.G + c.G + d.G + 2) >> 2, (a.B + b.B + c.B + d.B + 2) >> 2, 0);
        int half = weight >> 1;
        return new Color(
            (a.R * a.A + b.R * b.A + c.R * c.A + d.R * d.A + half) / weight,
            (a.G * a.A + b.G * b.A + c.G * c.A + d.G * d.A + half) / weight,
            (a.B * a.A + b.B * b.A + c.B * c.A + d.B * d.A + half) / weight,
            coverage);
    }
}
