using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Menu;

internal sealed class MenuCanvas
{
    private readonly VertexPositionColorTexture[] vertices = new VertexPositionColorTexture[4];

    internal void Background(SpriteBatch batch, Texture2D texture, Rectangle source, int width, int height)
    {
        if (width <= 0 || height <= 0 || source.Width <= 0 || source.Height <= 0) return;
        double scale = Math.Max((double)width / source.Width, (double)height / source.Height);
        Span<Vector2> x = stackalloc Vector2[4], y = stackalloc Vector2[4];
        int nx = CoverAxis(x, width, source.Left, source.Width, texture.Width, scale);
        int ny = CoverAxis(y, height, source.Top, source.Height, texture.Height, scale);
        Color tone = new(77, 77, 77);
        for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
                Blit(batch, texture, new Vector2(x[i].X, y[j].X), new Vector2(x[i + 1].X, y[j + 1].X),
                    new Vector4(x[i].Y, y[j].Y, x[i + 1].Y, y[j + 1].Y), tone, tone);
    }

    private static int CoverAxis(Span<Vector2> stops, int viewport, int start, int size, int texture, double scale)
    {
        double crop = Math.Max(0, (size - viewport / scale) * .5);
        double border = (.5 - crop) * scale;
        bool clamp = size > 1 && border > .5;
        double inset = clamp || size == 1 ? .5 : crop;
        float first = (float)((start + inset) / texture);
        float last = (float)((start + size - inset) / texture);
        stops[0] = new(0, first);
        if (!clamp)
        {
            stops[1] = new(viewport, last);
            return 1;
        }
        stops[1] = new((float)border, first);
        stops[2] = new((float)(viewport - border), last);
        stops[3] = new(viewport, last);
        return 3;
    }

    internal Rectangle Image(SpriteBatch batch, Texture2D texture, MenuBox area, float alpha, float scale = 1)
    {
        float fit = MathF.Min(area.Width / texture.Width, area.Height / texture.Height) * scale;
        Vector2 size = new(texture.Width * fit, texture.Height * fit);
        Vector2 origin = area.Center - size * .5f;
        Color tint = new(255, 255, 255, (int)(alpha * 255));
        Quad(batch, texture, origin, size, new Vector4(0, 0, 1, 1), tint, tint);
        return tint.A > 0 ? new MenuBox(area.Center, size).MouseRect : Rectangle.Empty;
    }

    internal void Quad(SpriteBatch batch, Texture2D texture, Vector2 origin, Vector2 size, Vector4 uv, Color top, Color bottom)
        => Blit(batch, texture, origin, origin + size, uv, top, bottom);

    private void Blit(SpriteBatch batch, Texture2D texture, Vector2 origin, Vector2 end, Vector4 uv, Color top, Color bottom)
    {
        Set(0, origin.X, origin.Y, top, uv.X, uv.Y);
        Set(1, end.X, origin.Y, top, uv.Z, uv.Y);
        Set(2, origin.X, end.Y, bottom, uv.X, uv.W);
        Set(3, end.X, end.Y, bottom, uv.Z, uv.W);
        batch.Draw(texture, vertices, 0);
    }

    private void Set(int index, float x, float y, Color color, float u, float v)
    {
        ref var vertex = ref vertices[index];
        vertex.Position = new Vector3(x, y, 0);
        vertex.TextureCoordinate = new Vector2(u, v);
        vertex.Color = color;
    }
}

internal sealed class MenuLabel : IDisposable
{
    private readonly record struct Glyph(Texture2D Atlas, Vector2 Offset, Vector2 Size, Vector4 UV, int Start);
    private readonly Glyph[] glyphs;
    private readonly int count;
    private readonly Vector2 center, extent;
    internal readonly string Text;
    private Texture2D glow;
    private Vector2 glowSize;

    internal MenuLabel(ScalableFont font, string text)
    {
        Text = text;
        glyphs = new Glyph[text.Length];
        font.MeasureString(text);
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        float pen = 0;
        foreach (char c in text)
        {
            var (glyph, atlas) = font.GetGlyphDataAndTextureForChar(c);
            if (atlas == null && !char.IsWhiteSpace(c)) return;
            if (atlas != null)
            {
                Rectangle src = glyph.TexCoords;
                Vector2 pos = glyph.DrawOffset + new Vector2(pen, 0);
                Vector2 size = new(src.Width, src.Height);
                glyphs[count++] = new(atlas, pos, size, new Vector4(
                    (float)src.Left / atlas.Width, (float)src.Top / atlas.Height,
                    (float)src.Right / atlas.Width, (float)src.Bottom / atlas.Height), src.Top * atlas.Width + src.Left);
                min = Vector2.Min(min, pos);
                max = Vector2.Max(max, pos + size);
            }
            pen += glyph.Advance;
        }
        center = (min + max) * .5f;
        extent = max - min;
    }

    public void Dispose()
    {
        glow?.Dispose();
        glow = null;
    }

    internal void BakeBloom(Dictionary<Texture2D, uint[]> pages)
    {
        if (glow != null || !Ready) return;
        const int cap = 32, pad = 23;
        float density = cap / extent.Y;
        int w = (int)MathF.Ceiling(extent.X * density) + 2 * pad, h = cap + 2 * pad;
        if (w <= 0 || w > 2048) return;
        var mask = new float[w * h];
        for (int i = 0; i < count; i++)
        {
            ref readonly Glyph g = ref glyphs[i];
            var tex = g.Atlas;
            if (!pages.TryGetValue(tex, out uint[] pixels))
            {
                pixels = new uint[tex.Width * tex.Height];
                tex.GetData(pixels);
                pages.Add(tex, pixels);
            }
            int start = g.Start;
            Vector2 origin = (g.Offset - center + new Vector2(.5f)) * density + new Vector2(w, h) * .5f;
            for (int y = 0; y < (int)g.Size.Y; y++)
            {
                int row = (int)(origin.Y + y * density) * w;
                for (int x = 0; x < (int)g.Size.X; x++)
                    mask[row + (int)(origin.X + x * density)] += (pixels[start + x] >> 24) * (density * density / 255);
                start += tex.Width;
            }
        }
        glowSize = new Vector2(w, h) / density;
        glow = MenuMotionEffects.BuildBloom(glyphs[0].Atlas.GraphicsDevice, mask, w, h);
    }

    internal bool Ready
    {
        get
        {
            if (count == 0 || extent.X <= 0 || extent.Y <= 0) return false;
            for (int i = 0; i < count; i++) if (glyphs[i].Atlas.IsDisposed) return false;
            return true;
        }
    }

    internal Rectangle Draw(MenuCanvas canvas, SpriteBatch batch, Texture2D white, MenuBox box,
        MenuPose pose, bool quit, bool enabled, bool reduced = false, bool bloom = true)
    {
        float fit = MathF.Min(box.Height * .54f / extent.Y, box.Width * .84f / extent.X);
        float scale = fit * pose.Scale;
        Vector2 anchor = box.Center + new Vector2(0, .035f * pose.Press * box.Height);
        float alpha = pose.Opacity * (enabled ? 1 : .45f);
        float light = pose.Light;
        Color ink = quit ? new Color(243, 109, 109) : Color.White;
        float tone = quit ? light : reduced ? 0 : pose.Sweep;
        Color rail = Color.Lerp(new Color(41, 41, 41), quit ? new Color(112, 52, 50) : new Color(70, 87, 97), tone);
        rail.A = (byte)(alpha * 255);
        // Shrinking the hit area on press would cancel edge clicks.
        float railScale = fit * (pose with { Press = 0 }).Scale;
        float padding = box.Height * (reduced ? .72f : .72f + .22f * light);
        Vector2 bar = new(extent.X * railScale + padding, box.Height * .28f);
        MenuMotionEffects.DrawRail(canvas, batch, white, anchor, bar, rail, pose, reduced);
        int strength = (int)(MenuMotionEffects.BloomLimit * alpha * pose.Hover);
        if (bloom && !reduced && enabled && strength > 0 && glow is { IsDisposed: false })
        {
            Vector2 size = glowSize * scale;
            Color tint = new(ink.R, ink.G, ink.B, (byte)strength);
            canvas.Quad(batch, glow, anchor - size * .5f, size, new Vector4(0, 0, 1, 1), tint, tint);
        }
        Color shadow = new(0, 0, 0, (int)(alpha * 184));
        Color top = new(ink.R, ink.G, ink.B, (byte)(alpha * 255));
        float shade = (quit ? .60f : .40f) * (1 - light);
        Color bottom = new((int)(ink.R * (1 - shade)), (int)(ink.G * (1 - shade)), (int)(ink.B * (1 - shade)), top.A);
        Vector2 drop = new(0, MathF.Max(1, box.Height * .045f));
        for (int i = 0; i < count; i++)
        {
            ref readonly Glyph glyph = ref glyphs[i];
            Vector2 offset = glyph.Offset - center;
            Vector2 pos = anchor + offset * scale;
            Vector2 size = glyph.Size * scale;
            canvas.Quad(batch, glyph.Atlas, pos + drop, size, glyph.UV, shadow, shadow);
            canvas.Quad(batch, glyph.Atlas, pos, size, glyph.UV,
                Color.Lerp(top, bottom, .5f + offset.Y / extent.Y),
                Color.Lerp(top, bottom, .5f + (offset.Y + glyph.Size.Y) / extent.Y));
        }
        return enabled && rail.A > 0 ? new MenuBox(box.Center, new Vector2(bar.X, box.Height)).MouseRect : Rectangle.Empty;
    }
}
