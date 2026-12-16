using System;
using Vostok.Vehicles.Cockpit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class CabinImmersionRenderer
{
    private const int RadialSize = 128, FilmSize = 256;
    private const float FilmTile = 380f, FilmHaze = .12f, FilmSpeck = .18f, CrackAlpha = .5f, CrackShadow = .35f;
    private const float VeilCeiling = .82f, VeilGain = .55f, HotSpotReach = .32f, AfterimageAlpha = .4f;
    private const float TunnelOpen = 2.4f, TunnelClosed = .55f, GreyHaze = .7f, RedTint = .55f;
    private static readonly Color Dust = new(150, 128, 96), Water = new(196, 210, 222), Snow = new(236, 241, 246);
    private static readonly Color Grey = new(14, 14, 16), Red = new(150, 18, 16), Glare = new(255, 246, 228), Ghost = new(96, 54, 150);
    private static Texture2D vignette, bloom, film;

    internal static void Canopy(SpriteBatch batch, in CockpitCanvas c, CabinImmersion cabin, in CockpitViewport viewport, float canopyBottom)
    {
        Ensure(batch.GraphicsDevice);
        Vector2 shift = c.Offset;
        float bottom = MathF.Min(viewport.Height, MathF.Max(0f, canopyBottom));
        if (cabin.Film > .01f && cabin.FilmKind != CanopyFilm.None)
        {
            Color tint = cabin.FilmKind switch { CanopyFilm.Water => Water, CanopyFilm.Snow => Snow, _ => Dust };
            float a = Math.Clamp(cabin.Film, 0f, 1f);
            c.Fill(new CockpitRect(0f, 0f, viewport.Width, bottom), tint * (FilmHaze * a));
            float tile = FilmTile * c.U;
            Color speck = tint * (FilmSpeck * a);
            for (float y = -tile + Wrap(shift.Y, tile); y < bottom; y += tile)
                for (float x = -tile + Wrap(shift.X, tile); x < viewport.Width; x += tile)
                {
                    float h = MathF.Min(tile, bottom - y);
                    if (h <= 0f) continue;
                    batch.Draw(film, new Rectangle((int)x, (int)y, (int)MathF.Ceiling(tile), (int)MathF.Ceiling(h)),
                        new Rectangle(0, 0, FilmSize, (int)MathF.Ceiling(FilmSize * h / tile)), speck);
                }
        }
        if (cabin.CrackCount <= 0) return;
        float scale = viewport.Height;
        Color line = Color.White * CrackAlpha, shadow = Color.Black * CrackShadow;
        for (int k = 0; k < cabin.CrackCount; k++)
        {
            ref readonly CanopyCrack crack = ref cabin.Cracks[k];
            Vector2 centre = new Vector2(crack.Centre.X * viewport.Width, crack.Centre.Y * bottom);
            float size = crack.Size * scale;
            for (int s = 0; s < crack.Count; s++)
            {
                Vector2 a = centre + cabin.CrackSegments[crack.First + s * 2] * size, b = centre + cabin.CrackSegments[crack.First + s * 2 + 1] * size;
                if (a.Y > bottom && b.Y > bottom) continue;
                c.Line(a + new Vector2(1f, 1f), b + new Vector2(1f, 1f), shadow, CockpitTokens.Hairline);
                c.Line(a, b, line, CockpitTokens.Hairline);
            }
            c.Disc(centre, 3f * c.U, CockpitInk.Face, .5f);
        }
    }

    internal static void Eye(SpriteBatch batch, in CockpitCanvas c, CabinImmersion cabin, in CockpitViewport viewport, float strength)
    {
        if (!(strength > 0f)) return;
        Ensure(batch.GraphicsDevice);
        float w = viewport.Width, h = viewport.Height;
        var centre = new Vector2(w * .5f, h * .5f);
        if (cabin.Veil > .005f)
        {
            float veil = MathF.Min(VeilCeiling, cabin.Veil * VeilGain) * strength;
            Vector2 spot = centre + new Vector2(cabin.GlareDirection.X, -cabin.GlareDirection.Y) * (h * HotSpotReach);
            float radius = h * (.45f + .5f * MathF.Min(2f, cabin.Veil));
            Radial(batch, bloom, spot, radius, Glare * MathF.Min(1f, veil * 1.4f));
            c.Fill(new CockpitRect(-c.Offset.X, -c.Offset.Y, w, h), Glare * (veil * .55f));
        }
        if (cabin.Afterimage > .01f)
        {
            Vector2 spot = centre + new Vector2(cabin.GlareDirection.X, -cabin.GlareDirection.Y) * (h * HotSpotReach);
            Radial(batch, bloom, spot, h * .18f, Ghost * (AfterimageAlpha * cabin.Afterimage * strength));
        }
        if (cabin.Greyout > .01f) Tunnel(batch, in c, centre, w, h, cabin.Greyout * strength, Grey, GreyHaze);
        if (cabin.Redout > .01f) Tunnel(batch, in c, centre, w, h, cabin.Redout * strength, Red, RedTint);
    }

    private static void Tunnel(SpriteBatch batch, in CockpitCanvas c, Vector2 centre, float w, float h, float amount, Color tint, float haze)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        tint *= MathF.Min(1f, amount * 3f);
        float span = MathF.Max(w, h) * (TunnelOpen + (TunnelClosed - TunnelOpen) * amount);
        Radial(batch, vignette, centre, span * .5f, tint);
        float half = span * .5f;
        float left = centre.X - half, right = centre.X + half, top = centre.Y - half, low = centre.Y + half;
        if (top > 0f) batch.Draw(vignette, new Rectangle(0, 0, (int)MathF.Ceiling(w), (int)MathF.Ceiling(top)), new Rectangle(0, 0, 1, 1), tint);
        if (low < h) batch.Draw(vignette, new Rectangle(0, (int)low, (int)MathF.Ceiling(w), (int)MathF.Ceiling(h - low)), new Rectangle(0, 0, 1, 1), tint);
        if (left > 0f) batch.Draw(vignette, new Rectangle(0, (int)MathF.Max(0f, top), (int)MathF.Ceiling(left), (int)MathF.Ceiling(MathF.Min(h, low) - MathF.Max(0f, top))), new Rectangle(0, 0, 1, 1), tint);
        if (right < w) batch.Draw(vignette, new Rectangle((int)right, (int)MathF.Max(0f, top), (int)MathF.Ceiling(w - right), (int)MathF.Ceiling(MathF.Min(h, low) - MathF.Max(0f, top))), new Rectangle(0, 0, 1, 1), tint);
        float wash = MathF.Max(0f, amount - .55f) / .45f;
        if (wash > 0f) c.Fill(new CockpitRect(-c.Offset.X, -c.Offset.Y, w, h), tint * (haze * wash));
    }

    private static void Radial(SpriteBatch batch, Texture2D texture, Vector2 centre, float radius, Color color)
    {
        int r = (int)MathF.Ceiling(radius);
        batch.Draw(texture, new Rectangle((int)(centre.X - r), (int)(centre.Y - r), 2 * r, 2 * r), color);
    }

    internal static float CanopyBottom(in CockpitLayout layout)
    {
        float bottom = layout.Viewport.Height;
        for (int r = (int)CockpitRegion.LeftPanel; r <= (int)CockpitRegion.RightDisplay; r++)
        {
            CockpitRect rect = layout[(CockpitRegion)r];
            if (!rect.Empty) bottom = MathF.Min(bottom, rect.Y);
        }
        return bottom;
    }

    private static float Wrap(float value, float period)
    {
        float m = value % period;
        return m < 0f ? m + period : m;
    }

    private static void Ensure(GraphicsDevice device)
    {
        if (vignette is { IsDisposed: false } && vignette.GraphicsDevice == device) return;
        Dispose();
        Span<byte> alpha = new byte[FilmSize * FilmSize];
        vignette = Build(device, RadialSize, alpha[..(RadialSize * RadialSize)], CabinTextures.Vignette);
        bloom = Build(device, RadialSize, alpha[..(RadialSize * RadialSize)], CabinTextures.Bloom);
        CabinTextures.Film(alpha, FilmSize, 0xC0FFEEu);
        film = Upload(device, FilmSize, alpha);
    }

    private delegate void Painter(Span<byte> alpha, int size);

    private static Texture2D Build(GraphicsDevice device, int size, Span<byte> alpha, Painter paint)
    {
        paint(alpha, size);
        return Upload(device, size, alpha);
    }

    private static Texture2D Upload(GraphicsDevice device, int size, ReadOnlySpan<byte> alpha)
    {
        var pixels = new Color[size * size];
        for (int i = 0; i < pixels.Length; i++) { byte a = alpha[i]; pixels[i] = new Color((byte)255, (byte)255, (byte)255, a); }
        var texture = new Texture2D(device, size, size);
        texture.SetData(pixels);
        return texture;
    }

    internal static void Dispose()
    {
        vignette?.Dispose(); bloom?.Dispose(); film?.Dispose();
        vignette = bloom = film = null;
    }
}
