using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal sealed class FireComputerResources : IDisposable
{
    internal Texture2D White, Vignette, Paper, Steel, Disc, Glow;

    internal FireComputerResources(GraphicsDevice device)
    {
        White = new Texture2D(device, 1, 1); White.SetData(new[] { Color.White });
        const int v = 256;
        var vignette = new Color[v * v];
        for (int y = 0; y < v; y++)
            for (int x = 0; x < v; x++)
            {
                float dx = (x + .5f) / v * 2 - 1, dy = (y + .5f) / v * 2 - 1;
                float r = MathF.Sqrt(dx * dx * .8f + dy * dy);
                float edge = Math.Clamp((r - .5f) / .85f, 0, 1);
                vignette[y * v + x] = new Color(10, 7, 4) * (edge * edge * .72f);
            }
        Vignette = new Texture2D(device, v, v); Vignette.SetData(vignette);
        const int p = 256;
        var paper = new Color[p * p];
        uint seed = 0x2468ACE1u;
        float Next() { seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5; return (seed & 0xffff) / 65535f; }
        for (int y = 0; y < p; y++)
            for (int x = 0; x < p; x++)
            {
                float fibre = (Next() - .5f) * .5f;
                float cloud = MathF.Sin(x * .045f + MathF.Sin(y * .031f) * 2.1f) * MathF.Cos(y * .052f + MathF.Sin(x * .027f) * 1.7f) * .35f;
                float speck = Next() > .996f ? -.8f : 0;
                float value = Math.Clamp(.5f + fibre + cloud + speck, 0, 1);
                byte b = (byte)(value * 255);
                paper[y * p + x] = new Color(b, b, b, b);
            }
        Paper = new Texture2D(device, p, p); Paper.SetData(paper);
        var steel = new Color[p * p];
        var streak = new float[p];
        for (int y = 0; y < p; y++) streak[y] = Next();
        for (int y = 0; y < p; y++)
            for (int x = 0; x < p; x++)
            {
                float value = Math.Clamp(.5f + (streak[y] - .5f) * .55f + (Next() - .5f) * .25f, 0, 1);
                byte b = (byte)(value * 255);
                steel[y * p + x] = new Color(b, b, b, b);
            }
        Steel = new Texture2D(device, p, p); Steel.SetData(steel);
        const int d = 64;
        var disc = new Color[d * d];
        for (int y = 0; y < d; y++)
            for (int x = 0; x < d; x++)
            {
                float r = MathF.Sqrt((x + .5f - d / 2f) * (x + .5f - d / 2f) + (y + .5f - d / 2f) * (y + .5f - d / 2f)) / (d / 2f);
                disc[y * d + x] = Color.White * Math.Clamp((1 - r) * (d / 2f), 0, 1);
            }
        Disc = new Texture2D(device, d, d); Disc.SetData(disc);
        const int s = 64;
        var glow = new Color[s * s];
        for (int y = 0; y < s; y++)
            for (int x = 0; x < s; x++)
            {
                float dx = (x + .5f) / s * 2 - 1, dy = (y + .5f) / s * 2 - 1;
                float a = Math.Clamp(1 - MathF.Sqrt(dx * dx + dy * dy), 0, 1);
                glow[y * s + x] = Color.White * (a * a);
            }
        Glow = new Texture2D(device, s, s); Glow.SetData(glow);
    }

    public void Dispose()
    {
        White?.Dispose(); Vignette?.Dispose(); Paper?.Dispose(); Steel?.Dispose(); Disc?.Dispose(); Glow?.Dispose();
        White = Vignette = Paper = Steel = Disc = Glow = null;
    }
}

internal readonly struct ComputerLayout
{
    internal readonly Rectangle Header, Left, Map, Right, Footer;
    internal readonly float Unit;
    internal ComputerLayout(Rectangle header, Rectangle left, Rectangle map, Rectangle right, Rectangle footer, float unit)
    { Header = header; Left = left; Map = map; Right = right; Footer = footer; Unit = unit; }
}

internal static class FireComputerRenderer
{
    private static Color P(int r, int g, int b, int a) => new(r * a / 255, g * a / 255, b * a / 255, a);

    private static readonly Color
        Steel = new(58, 64, 46), SteelDark = new(34, 39, 28), SteelLight = new(92, 101, 72), Backdrop = new(16, 14, 11),
        Cream = new(226, 218, 190), CreamDim = new(168, 160, 134), Bakelite = new(32, 30, 27), BakeliteLight = new(74, 70, 62),
        Paper = new(228, 216, 186), PaperDark = new(196, 182, 148), PaperLine = new(150, 134, 104),
        Ink = new(26, 24, 20), Pencil = new(70, 68, 62), Red = new(178, 48, 36), Blue = new(44, 80, 148),
        Lamp = new(255, 182, 54), LampGreen = new(104, 218, 98), Brass = new(176, 140, 70), BrassDark = new(104, 82, 40);

    private static bool Russian;
    private static string T(string english, string russian) => Russian ? russian : english;

    internal static ComputerLayout Layout(int width, int height, ComputerModel m)
    {
        float u = Math.Clamp(Math.Min(width / 1920f, height / 1080f), .62f, 1.6f);
        int margin = (int)(14 * u), headerHeight = (int)(52 * u), footerHeight = (int)(104 * u), leftWidth = (int)(372 * u), rightWidth = (int)(392 * u);
        var header = new Rectangle(0, 0, width, headerHeight);
        var footer = new Rectangle(margin, height - footerHeight - margin, width - margin * 2, footerHeight);
        int top = headerHeight + margin, bottom = footer.Top - margin;
        var left = new Rectangle(margin, top, leftWidth, bottom - top);
        var right = new Rectangle(width - margin - rightWidth, top, rightWidth, bottom - top);
        var map = new Rectangle(left.Right + margin, top, right.Left - margin - (left.Right + margin), bottom - top);
        var layout = new ComputerLayout(header, left, map, right, footer, u);
        LayoutButtons(layout, m);
        return layout;
    }

    private static void Place(ComputerModel m, ComputerButtonId id, Rectangle rect) { m.ButtonRect[(int)id] = rect; m.ButtonVisible[(int)id] = true; }

    private static void LayoutButtons(in ComputerLayout l, ComputerModel m)
    {
        Array.Clear(m.ButtonVisible);
        float u = l.Unit;
        int pad = (int)(12 * u), gap = (int)(6 * u), h = (int)(36 * u);
        Rectangle L = l.Left;
        int inner = L.Width - pad * 2, y = L.Bottom - pad - h;
        int two = (inner - gap) / 2, three = (inner - gap * 2) / 3, six = (inner - gap * 5) / 6;
        Place(m, ComputerButtonId.ApplySplash, new Rectangle(L.X + pad, y, inner, h)); y -= h + gap;
        ComputerButtonId[] corrections = { ComputerButtonId.CorrectLeft20, ComputerButtonId.CorrectLeft5, ComputerButtonId.CorrectLeft1,
            ComputerButtonId.CorrectRight1, ComputerButtonId.CorrectRight5, ComputerButtonId.CorrectRight20 };
        for (int i = 0; i < 6; i++) Place(m, corrections[i], new Rectangle(L.X + pad + i * (six + gap), y, six, h));
        int fireHeight = (int)(h * 1.25f);
        y -= (int)(26 * u) + gap + fireHeight;
        Place(m, ComputerButtonId.Fire, new Rectangle(L.X + pad, y, inner, fireHeight)); y -= gap + h;
        Place(m, ComputerButtonId.AutoLay, new Rectangle(L.X + pad, y, two, h));
        Place(m, ComputerButtonId.AutoFire, new Rectangle(L.X + pad + two + gap, y, two, h)); y -= gap + h;
        int roundsLabel = (int)(inner * .5f), step = (inner - roundsLabel - gap * 2) / 2;
        Place(m, ComputerButtonId.RoundsMinus, new Rectangle(L.X + pad + roundsLabel + gap, y, step, h));
        Place(m, ComputerButtonId.RoundsPlus, new Rectangle(L.X + pad + roundsLabel + gap * 2 + step, y, step, h)); y -= h + gap;
        Place(m, ComputerButtonId.Accept, new Rectangle(L.X + pad, y, three, h));
        Place(m, ComputerButtonId.Release, new Rectangle(L.X + pad + three + gap, y, three, h));
        Place(m, ComputerButtonId.Cancel, new Rectangle(L.X + pad + (three + gap) * 2, y, three, h));
        Rectangle R = l.Right;
        int rInner = R.Width - pad * 2, rTwo = (rInner - gap) / 2, ry = R.Bottom - pad - h;
        Place(m, ComputerButtonId.Met, new Rectangle(R.X + pad, ry, rInner, h)); ry -= h + gap;
        Place(m, ComputerButtonId.Charge, new Rectangle(R.X + pad, ry, rTwo, h));
        Place(m, ComputerButtonId.Trajectory, new Rectangle(R.X + pad + rTwo + gap, ry, rTwo, h)); ry -= h + gap;
        Place(m, ComputerButtonId.Ammunition, new Rectangle(R.X + pad, ry, rInner, h));
        Rectangle M = l.Map;
        int tool = (int)(34 * u), wide = (int)(124 * u), tx = M.X + pad;
        Place(m, ComputerButtonId.CallFire, new Rectangle(tx, M.Y + pad, wide, tool)); tx += wide + gap;
        Place(m, ComputerButtonId.CenterSelf, new Rectangle(tx, M.Y + pad, wide, tool)); tx += wide + gap;
        Place(m, ComputerButtonId.CenterTarget, new Rectangle(tx, M.Y + pad, wide, tool)); tx += wide + gap;
        Place(m, ComputerButtonId.ZoomIn, new Rectangle(tx, M.Y + pad, tool, tool)); tx += tool + gap;
        Place(m, ComputerButtonId.ZoomOut, new Rectangle(tx, M.Y + pad, tool, tool));
        Place(m, ComputerButtonId.Close, new Rectangle(l.Header.Right - pad - (int)(150 * u), (int)(9 * u), (int)(150 * u), l.Header.Height - (int)(18 * u)));
    }

    internal static ComputerButtonId ButtonAt(ComputerModel m, Point point)
    {
        for (int i = 1; i < ComputerModel.ButtonCount; i++)
            if (m.ButtonVisible[i] && m.ButtonRect[i].Contains(point)) return (ComputerButtonId)i;
        return ComputerButtonId.None;
    }

    internal static Vector2 WorldToScreen(ComputerModel m, Rectangle map, Vector2 world) =>
        new(map.Center.X + (world.X - m.ViewCenter.X) * m.PixelsPerUnit, map.Center.Y - (world.Y - m.ViewCenter.Y) * m.PixelsPerUnit);

    internal static Vector2 ScreenToWorld(ComputerModel m, Rectangle map, Vector2 screen) =>
        new(m.ViewCenter.X + (screen.X - map.Center.X) / m.PixelsPerUnit, m.ViewCenter.Y - (screen.Y - map.Center.Y) / m.PixelsPerUnit);

    private sealed class Canvas
    {
        internal SpriteBatch Batch; internal FireComputerResources Resources; internal IVehicleDisplayFont Font; internal float Unit;
        internal Texture2D White => Resources.White;

        internal void Rect(Rectangle r, Color c) => Batch.Draw(White, r, c);
        internal void Frame(Rectangle r, Color c, int t = 1)
        {
            Batch.Draw(White, new Rectangle(r.X, r.Y, r.Width, t), c); Batch.Draw(White, new Rectangle(r.X, r.Bottom - t, r.Width, t), c);
            Batch.Draw(White, new Rectangle(r.X, r.Y, t, r.Height), c); Batch.Draw(White, new Rectangle(r.Right - t, r.Y, t, r.Height), c);
        }
        internal void Line(Vector2 a, Vector2 b, Color c, float t = 1f)
        {
            Vector2 d = b - a; float length = d.Length();
            if (length < .01f) return;
            Batch.Draw(White, a, null, c, MathF.Atan2(d.Y, d.X), new Vector2(0, .5f), new Vector2(length, t), SpriteEffects.None, 0);
        }
        internal void ClippedLine(Rectangle clip, Vector2 a, Vector2 b, Color c, float t = 1f) { if (Clip(clip, ref a, ref b)) Line(a, b, c, t); }
        internal void Dashed(Rectangle clip, Vector2 a, Vector2 b, Color c, float dash, float t = 1f)
        {
            Vector2 d = b - a; float length = d.Length(); if (length < 1) return;
            Vector2 n = d / length;
            for (float s = 0; s < length; s += dash * 2) ClippedLine(clip, a + n * s, a + n * MathF.Min(length, s + dash), c, t);
        }
        internal void Ring(Rectangle clip, Vector2 center, float radius, Color c, float t = 1f, int segments = 40, bool dashed = false)
        {
            Vector2 previous = center + new Vector2(radius, 0);
            for (int i = 1; i <= segments; i++)
            {
                float a = i * MathF.Tau / segments;
                Vector2 next = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius;
                if (!dashed || (i & 1) == 0) ClippedLine(clip, previous, next, c, t);
                previous = next;
            }
        }
        internal void Dot(Vector2 centre, float radius, Color c) =>
            Batch.Draw(Resources.Disc, centre, null, c, 0, new Vector2(32), radius * 2 / 64f, SpriteEffects.None, 0);
        internal void Glow(Vector2 centre, float radius, Color c) =>
            Batch.Draw(Resources.Glow, centre, null, c, 0, new Vector2(32), radius / 32f, SpriteEffects.None, 0);
        internal void Surface(Texture2D texture, Rectangle r, Color tint)
        {
            int size = texture.Width;
            for (int y = r.Y; y < r.Bottom; y += size)
                for (int x = r.X; x < r.Right; x += size)
                {
                    int w = Math.Min(size, r.Right - x), h = Math.Min(size, r.Bottom - y);
                    Batch.Draw(texture, new Rectangle(x, y, w, h), new Rectangle(0, 0, w, h), tint);
                }
        }
        internal void Text(string text, Vector2 at, Color c, float scale = 1f, int align = 0)
        {
            if (string.IsNullOrEmpty(text)) return;
            scale *= Unit;
            Vector2 size = Font.Measure(text, scale);
            at.X -= align == 1 ? size.X * .5f : align == 2 ? size.X : 0;
            Font.Draw(Batch, text, at, c, scale);
        }
        internal float LineHeight(float scale = 1f) => Font.Measure("Ag", scale * Unit).Y * 1.05f;
    }

    private static bool Clip(Rectangle r, ref Vector2 a, ref Vector2 b)
    {
        float t0 = 0, t1 = 1, dx = b.X - a.X, dy = b.Y - a.Y;
        bool Edge(float p, float q)
        {
            if (p == 0) return q >= 0;
            float t = q / p;
            if (p < 0) { if (t > t1) return false; if (t > t0) t0 = t; }
            else { if (t < t0) return false; if (t < t1) t1 = t; }
            return true;
        }
        if (!Edge(-dx, a.X - r.Left) || !Edge(dx, r.Right - a.X) || !Edge(-dy, a.Y - r.Top) || !Edge(dy, r.Bottom - a.Y)) return false;
        Vector2 start = a;
        a = new Vector2(start.X + t0 * dx, start.Y + t0 * dy); b = new Vector2(start.X + t1 * dx, start.Y + t1 * dy);
        return true;
    }

    internal static void Draw(SpriteBatch batch, FireComputerResources resources, IVehicleDisplayFont font, ComputerModel m, in ComputerLayout l)
    {
        Russian = m.Russian;
        var c = new Canvas { Batch = batch, Resources = resources, Font = font, Unit = l.Unit };
        var screen = new Rectangle(0, 0, l.Header.Width, l.Footer.Bottom + (int)(20 * l.Unit));
        c.Rect(screen, Backdrop);
        DrawMap(c, m, l.Map);
        DrawHeader(c, m, l);
        DrawLeft(c, m, l);
        DrawRight(c, m, l);
        DrawFooter(c, m, l);
        DrawButtons(c, m);
        batch.Draw(resources.Vignette, screen, Color.White);
    }

    private static void Plate(Canvas c, Rectangle r, string title)
    {
        float u = c.Unit;
        c.Rect(new Rectangle(r.X - 2, r.Y - 2, r.Width + 4, r.Height + 5), P(0, 0, 0, 110));
        c.Rect(r, Steel);
        c.Surface(c.Resources.Steel, r, P(255, 255, 255, 30));
        c.Rect(new Rectangle(r.X, r.Y, r.Width, 2), SteelLight); c.Rect(new Rectangle(r.X, r.Y, 2, r.Height), SteelLight);
        c.Rect(new Rectangle(r.X, r.Bottom - 2, r.Width, 2), SteelDark); c.Rect(new Rectangle(r.Right - 2, r.Y, 2, r.Height), SteelDark);
        float rivet = 3.2f * u;
        foreach (Vector2 p in new[] { new Vector2(r.X + 9 * u, r.Y + 9 * u), new Vector2(r.Right - 9 * u, r.Y + 9 * u), new Vector2(r.X + 9 * u, r.Bottom - 9 * u), new Vector2(r.Right - 9 * u, r.Bottom - 9 * u) })
        {
            c.Dot(p + new Vector2(1, 1.5f), rivet, P(0, 0, 0, 140)); c.Dot(p, rivet, SteelLight); c.Dot(p - new Vector2(.8f, .8f), rivet * .5f, P(255, 255, 240, 140));
        }
        if (title == null) return;
        Vector2 size = c.Font.Measure(title, .86f * u);
        var plate = new Rectangle((int)(r.X + 24 * u), (int)(r.Y + 7 * u), (int)(size.X + 22 * u), (int)(size.Y + 7 * u));
        c.Rect(plate, Bakelite); c.Frame(plate, BrassDark);
        c.Text(title, new Vector2(plate.X + 11 * u, plate.Y + 3.5f * u), Cream, .86f);
    }

    private static void Sheet(Canvas c, Rectangle r, bool aged = false)
    {
        c.Rect(new Rectangle(r.X + 2, r.Y + 3, r.Width, r.Height), P(0, 0, 0, 120));
        c.Rect(r, aged ? PaperDark : Paper);
        c.Surface(c.Resources.Paper, r, P(120, 100, 70, 62));
        c.Frame(r, PaperLine);
    }

    private static void LampAt(Canvas c, Vector2 centre, float radius, Color colour, bool lit)
    {
        c.Dot(centre + new Vector2(0, 1), radius * 1.35f, P(0, 0, 0, 170));
        c.Dot(centre, radius * 1.22f, BrassDark);
        c.Dot(centre, radius, lit ? colour : new Color((byte)(colour.R / 5), (byte)(colour.G / 5), (byte)(colour.B / 5)));
        if (lit) { c.Glow(centre, radius * 3.2f, P(colour.R, colour.G, colour.B, 70)); c.Dot(centre - new Vector2(radius * .25f, radius * .3f), radius * .38f, P(255, 255, 235, 190)); }
        else c.Dot(centre - new Vector2(radius * .25f, radius * .3f), radius * .3f, P(255, 255, 255, 50));
    }

    private static void Drum(Canvas c, Vector2 at, float cellWidth, float cellHeight, string digits, Color ink)
    {
        for (int i = 0; i < digits.Length; i++)
        {
            var cell = new Rectangle((int)(at.X + i * (cellWidth + 2)), (int)at.Y, (int)cellWidth, (int)cellHeight);
            c.Rect(new Rectangle(cell.X - 1, cell.Y - 1, cell.Width + 2, cell.Height + 2), P(0, 0, 0, 220));
            c.Rect(cell, new Color(22, 21, 19));
            c.Rect(new Rectangle(cell.X, cell.Y, cell.Width, cell.Height / 4), P(0, 0, 0, 140));
            c.Rect(new Rectangle(cell.X, cell.Bottom - cell.Height / 4, cell.Width, cell.Height / 4), P(0, 0, 0, 140));
            c.Rect(new Rectangle(cell.X, cell.Y + cell.Height / 2 - 1, cell.Width, 1), P(255, 255, 255, 18));
            string s = digits[i].ToString();
            Vector2 size = c.Font.Measure(s, 1.5f * c.Unit);
            c.Text(s, new Vector2(cell.Center.X, cell.Y + (cell.Height - size.Y) * .5f), ink, 1.5f, 1);
        }
    }

    private static string Pad(float value, int width, bool available)
    {
        if (!available) return new string('-', width);
        string s = ((int)MathF.Round(Math.Max(0, value))).ToString();
        return s.Length >= width ? s[^width..] : s.PadLeft(width, '0');
    }

    private static void Gauge(Canvas c, Vector2 centre, float radius, float fraction, string legend, bool live)
    {
        float u = c.Unit;
        c.Dot(centre + new Vector2(0, 2), radius + 3 * u, P(0, 0, 0, 160));
        c.Dot(centre, radius + 2.5f * u, Brass);
        c.Dot(centre, radius, new Color(24, 23, 20));
        float a0 = MathHelper.ToRadians(150), a1 = MathHelper.ToRadians(390);
        for (int i = 0; i <= 10; i++)
        {
            float a = MathHelper.Lerp(a0, a1, i / 10f);
            Vector2 n = new(MathF.Cos(a), MathF.Sin(a));
            c.Line(centre + n * radius * (i % 5 == 0 ? .66f : .76f), centre + n * radius * .88f, Cream, i % 5 == 0 ? 2f : 1f);
        }
        c.Text(legend, centre + new Vector2(0, radius * .32f), CreamDim, .7f, 1);
        float needle = MathHelper.Lerp(a0, a1, Math.Clamp(live ? fraction : 0, 0, 1));
        Vector2 dir = new(MathF.Cos(needle), MathF.Sin(needle));
        c.Line(centre - dir * radius * .16f, centre + dir * radius * .8f, live ? new Color(236, 90, 56) : CreamDim, 2.2f);
        c.Dot(centre, 3.2f * u, Brass);
        c.Dot(centre - new Vector2(radius * .28f, radius * .34f), radius * .18f, P(255, 255, 255, 22));
    }

    private static void DrawHeader(Canvas c, ComputerModel m, in ComputerLayout l)
    {
        float u = c.Unit;
        Rectangle r = l.Header;
        c.Rect(r, SteelDark);
        c.Surface(c.Resources.Steel, r, P(255, 255, 255, 26));
        c.Rect(new Rectangle(0, r.Bottom - 3, r.Width, 3), Backdrop);
        c.Rect(new Rectangle(0, r.Bottom - 5, r.Width, 2), SteelLight);
        Vector2 size = c.Font.Measure(m.HeaderLeft, 1.1f * u);
        var plate = new Rectangle((int)(18 * u), (int)(8 * u), (int)(size.X + 30 * u), r.Height - (int)(20 * u));
        c.Rect(plate, Brass); c.Frame(plate, BrassDark, 2);
        c.Text(m.HeaderLeft, new Vector2(plate.X + 15 * u, plate.Y + (plate.Height - size.Y) * .5f), Ink, 1.1f);
        c.Text(m.Title, new Vector2(r.Width * .5f, r.Height * .5f - c.LineHeight(1.05f) * .5f - 2 * u), Cream, 1.05f, 1);
        float y = r.Height * .5f - 2 * u;
        Vector2 link = new(r.Right - 190 * u - c.Font.Measure(m.HeaderRight, u).X - 26 * u, y);
        c.Text(m.HeaderRight, new Vector2(r.Right - 190 * u, y - c.LineHeight() * .5f), CreamDim, 1f, 2);
        LampAt(c, link, 7 * u, LampGreen, true);
        LampAt(c, link - new Vector2(26 * u, 0), 7 * u, m.MetColor, m.HasMet || ((int)(m.Time * 2) & 1) == 0);
    }

    private static void DrawFooter(Canvas c, ComputerModel m, in ComputerLayout l)
    {
        float u = c.Unit;
        Plate(c, l.Footer, null);
        var tape = new Rectangle(l.Footer.X + (int)(16 * u), l.Footer.Y + (int)(10 * u), (int)(l.Footer.Width * .62f), l.Footer.Height - (int)(20 * u));
        Sheet(c, tape);
        for (float x = tape.X + 6 * u; x < tape.Right - 6 * u; x += 11 * u) c.Dot(new Vector2(x, tape.Y + 5 * u), 1.7f * u, SteelDark);
        float lh = c.LineHeight(.9f);
        int start = Math.Max(0, m.Log.Count - 3);
        float y = tape.Y + 12 * u;
        for (int i = start; i < m.Log.Count; i++)
        {
            bool newest = i == m.Log.Count - 1;
            c.Text(m.Log[i], new Vector2(tape.X + 14 * u, y), newest ? Ink : Pencil, .9f);
            y += lh;
        }
        var legend = new Rectangle(tape.Right + (int)(16 * u), tape.Y, l.Footer.Right - (int)(16 * u) - (tape.Right + (int)(16 * u)), tape.Height);
        c.Rect(legend, Bakelite); c.Frame(legend, BrassDark);
        string[] hints = m.KeyHint.Split("   ", StringSplitOptions.RemoveEmptyEntries);
        float hy = legend.Y + 7 * u, hx = legend.X + 10 * u, widthLimit = legend.Right - 10 * u;
        foreach (string hint in hints)
        {
            Vector2 size = c.Font.Measure(hint, .8f * u);
            if (hx + size.X > widthLimit) { hx = legend.X + 10 * u; hy += c.LineHeight(.8f) + 2 * u; }
            c.Text(hint, new Vector2(hx, hy), CreamDim, .8f);
            hx += size.X + 14 * u;
        }
        if (m.ToastAge < 5)
        {
            float a = Math.Clamp((5 - m.ToastAge) * 1.2f, 0, 1);
            Vector2 size = c.Font.Measure(m.Toast, 1.2f * u);
            var box = new Rectangle((int)(l.Map.Center.X - size.X * .5f - 24 * u), (int)(l.Map.Y + 64 * u), (int)(size.X + 48 * u), (int)(size.Y + 22 * u));
            c.Rect(box, P(236, 224, 196, 235) * a);
            c.Frame(box, Red * a, 3); c.Frame(new Rectangle(box.X + 6, box.Y + 6, box.Width - 12, box.Height - 12), Red * a, 1);
            c.Text(m.Toast, new Vector2(box.Center.X, box.Y + 11 * u), Red * a, 1.2f, 1);
        }
    }

    private static Color StateColor(int state) => state switch { 0 => new Color(190, 120, 20), 1 => Blue, 2 => new Color(40, 120, 52), _ => Pencil };

    private static void DrawLeft(Canvas c, ComputerModel m, in ComputerLayout l)
    {
        Rectangle r = l.Left;
        float u = c.Unit, rowHeight = 64 * u;
        Plate(c, r, T("CALLS FOR FIRE", "ВЫЗОВЫ ОГНЯ"));
        float listTop = r.Y + 40 * u;
        Rectangle acceptRow = m.ButtonRect[(int)ComputerButtonId.Accept];
        float listBottom = acceptRow.Y - 12 * u;
        int visible = Math.Max(1, (int)((listBottom - listTop) / rowHeight));
        if (m.Missions.Count == 0)
        {
            var empty = new Rectangle(r.X + (int)(10 * u), (int)listTop, r.Width - (int)(20 * u), (int)(rowHeight * 1.9f));
            Sheet(c, empty, true);
            c.Text(T("NO CALLS", "ВЫЗОВОВ НЕТ"), new Vector2(empty.Center.X, empty.Y + 12 * u), Ink, 1.05f, 1);
            c.Text(T("Observer: lase a target or throw a flare.", "Наблюдатель: лазером или ракетой."), new Vector2(empty.Center.X, empty.Y + 42 * u), Pencil, .8f, 1);
            c.Text(T("Or click the map and press CALL FIRE.", "Или щёлкните по карте и нажмите ВЫЗОВ."), new Vector2(empty.Center.X, empty.Y + 64 * u), Pencil, .8f, 1);
        }
        for (int i = 0; i < Math.Min(visible, m.Missions.Count); i++)
        {
            ComputerMissionRow row = m.Missions[i];
            var rect = new Rectangle(r.X + (int)(8 * u), (int)(listTop + i * rowHeight), r.Width - (int)(16 * u), (int)(rowHeight - 5 * u));
            Sheet(c, rect, !row.Selected);
            Color stateColor = StateColor(row.State);
            c.Rect(new Rectangle(rect.X, rect.Y, (int)(6 * u), rect.Height), stateColor);
            if (row.Selected) { c.Frame(rect, Red, 3); c.Rect(new Rectangle(rect.Right - (int)(26 * u), rect.Y - 4, (int)(10 * u), (int)(26 * u)), Brass); }
            c.Text(row.Title, new Vector2(rect.X + 16 * u, rect.Y + 6 * u), row.Mine ? Blue : Ink, .95f);
            c.Text(row.Status, new Vector2(rect.Right - 12 * u, rect.Y + 6 * u), stateColor, .88f, 2);
            c.Text(row.Detail, new Vector2(rect.X + 16 * u, rect.Y + 29 * u), Pencil, .82f);
            for (int n = 0; n < row.Rounds; n++)
            {
                float x = rect.Right - 18 * u - (row.Rounds - n) * 12 * u;
                float top = rect.Bottom - 17 * u;
                c.Line(new Vector2(x, top), new Vector2(x, top + 11 * u), n < row.Fired ? Red : Pencil, 2f);
                if (n < row.Fired) c.Line(new Vector2(x - 5 * u, top + 9 * u), new Vector2(x + 5 * u, top + 2 * u), Red, 1.5f);
            }
        }
        if (m.Missions.Count > visible) c.Text($"+{m.Missions.Count - visible}", new Vector2(r.Center.X, listBottom - 14 * u), CreamDim, .85f, 1);
        Rectangle minus = m.ButtonRect[(int)ComputerButtonId.RoundsMinus];
        Drum(c, new Vector2(r.X + 14 * u, minus.Y + 2 * u), 22 * u, minus.Height - 4 * u, Math.Min(99, m.RoundsFired).ToString("00"), Cream);
        c.Text("/", new Vector2(r.X + 14 * u + 2 * (22 * u + 2) + 5 * u, minus.Y + minus.Height * .5f - c.LineHeight(1.1f) * .5f), CreamDim, 1.1f);
        Drum(c, new Vector2(r.X + 14 * u + 2 * (22 * u + 2) + 18 * u, minus.Y + 2 * u), 22 * u, minus.Height - 4 * u, Math.Min(99, m.RoundsCalled).ToString("00"), Lamp);
        Rectangle left20 = m.ButtonRect[(int)ComputerButtonId.CorrectLeft20];
        c.Text(T("OBSERVER CORRECTION, m", "ПОПРАВКА НАБЛЮДАТЕЛЯ, м"), new Vector2(r.X + 14 * u, left20.Y - 22 * u), CreamDim, .85f);
        c.Text(m.HasMiss ? m.MissText : "", new Vector2(r.Right - 14 * u, left20.Y - 22 * u), m.LastMissMetres == 0 ? LampGreen : Lamp, .85f, 2);
    }

    private static void Leader(Canvas c, Rectangle card, ref float y, string label, string value, Color valueColor, float lh)
    {
        float u = c.Unit;
        c.Text(label, new Vector2(card.X + 10 * u, y), Pencil, .82f);
        Vector2 labelSize = c.Font.Measure(label, .82f * u), valueSize = c.Font.Measure(value, .92f * u);
        for (float x = card.X + 10 * u + labelSize.X + 6 * u; x < card.Right - 10 * u - valueSize.X - 6 * u; x += 5 * u) c.Dot(new Vector2(x, y + lh * .62f), .9f * u, P(90, 80, 60, 120));
        c.Text(value, new Vector2(card.Right - 10 * u, y), valueColor, .92f, 2);
        y += lh;
    }

    private static void DrawRight(Canvas c, ComputerModel m, in ComputerLayout l)
    {
        Rectangle r = l.Right;
        float u = c.Unit, lh = c.LineHeight(.92f) + 2 * u, y = r.Y + 42 * u;
        Plate(c, r, T("FIRING DATA", "ДАННЫЕ ДЛЯ СТРЕЛЬБЫ"));
        var status = new Rectangle((int)(r.X + 12 * u), (int)y, (int)(r.Width - 24 * u), (int)(30 * u));
        c.Rect(status, Bakelite); c.Frame(status, BrassDark);
        LampAt(c, new Vector2(status.X + 18 * u, status.Center.Y), 7 * u, m.SolutionColor, m.HasMission);
        c.Text(m.SolutionStatus, new Vector2(status.X + 36 * u, status.Center.Y - c.LineHeight(1.05f) * .5f), m.SolutionColor, 1.05f);
        y = status.Bottom + 4 * u;
        c.Text(m.SolutionDetail, new Vector2(r.X + 14 * u, y), CreamDim, .8f);
        y += c.LineHeight(.8f) + 6 * u;

        float drumHeight = 40 * u, cell = 25 * u;
        c.Text(T("ELEVATION  mil", "УГОЛ  мил"), new Vector2(r.X + 14 * u, y), CreamDim, .72f);
        c.Text(T("RANGE  m", "ДАЛЬНОСТЬ  м"), new Vector2(r.X + 14 * u + 4 * (cell + 2) + 22 * u, y), CreamDim, .72f);
        y += c.LineHeight(.72f);
        Drum(c, new Vector2(r.X + 14 * u, y), cell, drumHeight, Pad(m.ElevationDegrees * 17.7778f, 4, m.HasSolution), m.HasSolution ? Lamp : CreamDim);
        Drum(c, new Vector2(r.X + 14 * u + 4 * (cell + 2) + 22 * u, y), cell, drumHeight, Pad(m.RangeMetres, 5, m.HasMission), m.HasMission ? Cream : CreamDim);
        y += drumHeight + 6 * u;
        c.Text(T("TIME OF FLIGHT  s", "ВРЕМЯ ПОЛЁТА  с"), new Vector2(r.X + 14 * u, y + 2 * u), CreamDim, .72f);
        float flightTenths = m.HasSolution ? m.FlightSeconds * 10 : 0;
        Drum(c, new Vector2(r.X + 14 * u + 4 * (cell + 2) + 22 * u, y), cell, 28 * u, Pad(flightTenths, 3, m.HasSolution), Cream);
        float reach = m.MaxRangeMetres > 0 ? Math.Clamp((m.HasSolution ? m.RangeMetres : 0) / m.MaxRangeMetres, 0, 1) : 0;
        Gauge(c, new Vector2(r.Right - 44 * u, y - drumHeight * .1f - 6 * u), 31 * u, reach, T("REACH", "ДОСТ"), m.HasSolution);
        y += 36 * u;

        var card = new Rectangle((int)(r.X + 10 * u), (int)y, (int)(r.Width - 20 * u), (int)(lh * 8 + 14 * u));
        Sheet(c, card);
        float ty = card.Y + 7 * u;
        string none = "—";
        Leader(c, card, ref ty, T("ROUND", "СНАРЯД"), m.Ammunition, Ink, lh);
        Leader(c, card, ref ty, T("CHARGE", "ЗАРЯД"), m.Charge, Ink, lh);
        Leader(c, card, ref ty, T("TRAJECTORY", "ТРАЕКТОРИЯ"), m.Trajectory, Ink, lh);
        Leader(c, card, ref ty, T("LAY", "НАВОДКА"), m.HasSolution ? m.Side : none, Ink, lh);
        Leader(c, card, ref ty, T("APEX", "ВЕРШИНА"), m.HasSolution ? Dist(m.ApexMetres) : none, Ink, lh);
        Leader(c, card, ref ty, T("IMPACT", "ПАДЕНИЕ"), m.HasSolution ? $"{m.ImpactAngleDegrees:0}°  {m.ImpactSpeed:0} m/s" : none, Ink, lh);
        Leader(c, card, ref ty, T("SCATTER PE/CEP", "РАССЕИВАНИЕ"), m.HasSolution ? $"{m.ProbableRangeMetres:0.0} / {m.CircularErrorMetres:0.0} m" : none, m.HasSolution && m.CircularErrorMetres > 12 ? Red : Ink, lh);
        Leader(c, card, ref ty, T("REACH min/max", "ДОСТУП мин/макс"), m.MaxRangeMetres > 0 ? $"{Dist(m.MinRangeMetres)} / {Dist(m.MaxRangeMetres)}" : none, Ink, lh);
        y = card.Bottom + 8 * u;

        LampAt(c, new Vector2(r.X + 22 * u, y + 8 * u), 6 * u, m.Laid ? LampGreen : Lamp, m.GunnerSeat);
        string gun = m.GunnerSeat ? (m.Laid ? T("LAID", "НАВЕДЕНО") : T("LAYING", "НАВОДКА")) : T("NO GUNNER", "НЕТ НАВОДЧИКА");
        c.Text(gun + (m.RoundsReady >= 0 ? $"   {T("READY", "ГОТОВО")} {m.RoundsReady}" : ""), new Vector2(r.X + 36 * u, y), Cream, .9f);
        var bar = new Rectangle((int)(r.X + 36 * u), (int)(y + 20 * u), (int)(r.Width - 50 * u), (int)(8 * u));
        c.Rect(bar, new Color(14, 13, 11)); c.Frame(bar, BrassDark);
        c.Rect(new Rectangle(bar.X + 1, bar.Y + 1, (int)((bar.Width - 2) * Math.Clamp(m.ReloadFraction, 0, 1)), bar.Height - 2), m.Laid && m.ReloadFraction >= 1 ? LampGreen : Lamp);
        y += 38 * u;

        Rectangle charge = m.ButtonRect[(int)ComputerButtonId.Ammunition];
        var met = new Rectangle((int)(r.X + 10 * u), (int)y, (int)(r.Width - 20 * u), (int)(lh * 4 + 28 * u));
        Sheet(c, met, true);
        c.Text(T("METEO MESSAGE", "МЕТЕО-ТЕЛЕГРАММА"), new Vector2(met.X + 10 * u, met.Y + 5 * u), Ink, .82f);
        c.Text(m.MetAge, new Vector2(met.Right - 10 * u, met.Y + 5 * u), m.HasMet ? Ink : Red, .82f, 2);
        float my = met.Y + 8 * u + lh;
        Leader(c, met, ref my, T("AIR", "ВОЗДУХ"), m.HasMet ? $"{m.TemperatureC:0.0} °C  {m.PressureHpa:0} hPa" : T("STANDARD 15 °C 1013", "СТАНДАРТ 15 °C 1013"), m.HasMet ? Ink : Red, lh);
        Leader(c, met, ref my, T("WIND", "ВЕТЕР"), m.HasMet ? m.WindText : T("NOT MEASURED", "НЕ ИЗМЕРЕН"), m.HasMet ? Ink : Red, lh);
        Leader(c, met, ref my, T("DENSITY / MV", "ПЛОТНОСТЬ / V0"), $"{m.DensityPercent:0}%  {m.VelocityCorrectionPercent:+0.0;-0.0;0.0}%", Ink, lh);
        Leader(c, met, ref my, T("CORR w/a/p", "ПОПРАВКА в/п/з"), m.HasMet && m.HasSolution ? $"{m.CorrectionWindMil:+0;-0;0}/{m.CorrectionAirMil:+0;-0;0}/{m.CorrectionPowderMil:+0;-0;0} mil" : none, Ink, lh);
        y = met.Bottom + 8 * u;

        int plotHeight = (int)Math.Max(54 * u, charge.Y - 10 * u - y);
        var plot = new Rectangle((int)(r.X + 10 * u), (int)y, (int)(r.Width - 20 * u - 66 * u), plotHeight);
        DrawProfile(c, m, plot);
        DrawWindDial(c, m, new Vector2(r.Right - 46 * u, plot.Y + 30 * u), 24 * u);
        if (m.HasMet) c.Text($"{m.WindWorld.Length():0.0} m/s", new Vector2(r.Right - 46 * u, plot.Y + 60 * u), CreamDim, .76f, 1);
    }

    private static void DrawProfile(Canvas c, ComputerModel m, Rectangle plot)
    {
        float u = c.Unit;
        Sheet(c, plot);
        for (float x = plot.X + 12 * u; x < plot.Right; x += 12 * u) c.Rect(new Rectangle((int)x, plot.Y + 1, 1, plot.Height - 2), P(80, 110, 160, 46));
        for (float y = plot.Y + 12 * u; y < plot.Bottom; y += 12 * u) c.Rect(new Rectangle(plot.X + 1, (int)y, plot.Width - 2, 1), P(80, 110, 160, 46));
        if (m.Arc.Length < 2) { c.Text(T("NO TRAJECTORY", "НЕТ ТРАЕКТОРИИ"), new Vector2(plot.Center.X, plot.Center.Y - 8 * u), Pencil, .8f, 1); return; }
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        foreach (Vector2 point in m.Arc) { minX = Math.Min(minX, point.X); maxX = Math.Max(maxX, point.X); minY = Math.Min(minY, point.Y); maxY = Math.Max(maxY, point.Y); }
        float spanX = Math.Max(1000f, maxX - minX), spanY = Math.Max(spanX * .18f, maxY - minY);
        Rectangle inner = new(plot.X + (int)(8 * u), plot.Y + (int)(10 * u), plot.Width - (int)(16 * u), plot.Height - (int)(24 * u));
        float scale = Math.Min(inner.Width / spanX, inner.Height / spanY);
        Vector2 At(Vector2 w) => new(inner.X + (w.X - minX) * scale, inner.Bottom - (w.Y - minY) * scale);
        c.Dashed(plot, At(new Vector2(minX, m.Arc[^1].Y)), At(new Vector2(maxX, m.Arc[^1].Y)), P(60, 70, 50, 150), 6 * u, 1);
        for (int i = 1; i < m.Arc.Length; i++) c.ClippedLine(plot, At(m.Arc[i - 1]), At(m.Arc[i]), Red, 2f);
        int apex = 0;
        for (int i = 1; i < m.Arc.Length; i++) if (m.Arc[i].Y > m.Arc[apex].Y) apex = i;
        Vector2 top = At(m.Arc[apex]);
        c.Ring(plot, top, 3.5f * u, Ink, 1.5f, 12);
        c.Text(Dist((m.Arc[apex].Y - m.Arc[0].Y) / m.UnitsPerMetre), top + new Vector2(6 * u, -16 * u), Ink, .72f);
        Vector2 end = At(m.Arc[^1]), prev = At(m.Arc[^2]);
        c.Line(end - Vector2.Normalize(end - prev) * 14 * u, end, Blue, 2.2f);
        c.Text(Dist(m.RangeMetres), new Vector2(inner.Center.X, plot.Bottom - 18 * u), Pencil, .74f, 1);
    }

    private static void DrawWindDial(Canvas c, ComputerModel m, Vector2 centre, float radius)
    {
        float u = c.Unit;
        c.Dot(centre + new Vector2(0, 2), radius + 3 * u, P(0, 0, 0, 150)); c.Dot(centre, radius + 2.5f * u, Brass); c.Dot(centre, radius, new Color(24, 23, 20));
        c.Line(centre - new Vector2(radius * .85f, 0), centre + new Vector2(radius * .85f, 0), P(226, 218, 190, 60), 1);
        c.Line(centre - new Vector2(0, radius * .85f), centre + new Vector2(0, radius * .85f), P(226, 218, 190, 60), 1);
        float speed = m.WindWorld.Length();
        if (!m.HasMet || speed < .05f) return;
        Vector2 direction = new Vector2(m.WindWorld.X, -m.WindWorld.Y) / speed;
        float length = Math.Min(radius * .85f, radius * (.3f + speed / 14f));
        Vector2 tip = centre + direction * length, tail = centre - direction * length * .3f;
        c.Line(tail, tip, Cream, 2.4f);
        Vector2 side = new(-direction.Y, direction.X);
        c.Line(tip, tip - direction * 7 * u + side * 4.5f * u, Cream, 2.4f); c.Line(tip, tip - direction * 7 * u - side * 4.5f * u, Cream, 2.4f);
    }

    internal static string Dist(float metres) => Math.Abs(metres) >= 1000f ? $"{metres / 1000f:0.##} km" : $"{metres:0} m";

    private static float NiceStep(float minimumWorldUnits, float unitsPerMetre)
    {
        float need = minimumWorldUnits / Math.Max(.001f, unitsPerMetre);
        foreach (float metres in new[] { 10f, 20f, 50f, 100f, 200f, 500f, 1000f, 2000f, 5000f, 10000f, 20000f, 50000f })
            if (metres >= need) return metres * unitsPerMetre;
        return 100000f * unitsPerMetre;
    }

    private static void DrawMap(Canvas c, ComputerModel m, Rectangle map)
    {
        float u = c.Unit;
        var frame = new Rectangle(map.X - (int)(6 * u), map.Y - (int)(6 * u), map.Width + (int)(12 * u), map.Height + (int)(12 * u));
        c.Rect(frame, new Color(52, 38, 24)); c.Surface(c.Resources.Steel, frame, P(255, 220, 170, 24));
        c.Frame(frame, new Color(24, 17, 10), 2);
        c.Rect(map, Paper);
        SpriteBatch b = c.Batch;
        if (m.MapProgress >= 1)
        {
            if (m.Map != null)
            {
            Vector2 worldTopLeft = ScreenToWorld(m, map, new Vector2(map.Left, map.Top)), worldBottomRight = ScreenToWorld(m, map, new Vector2(map.Right, map.Bottom));
            float x0 = Math.Max(worldTopLeft.X, m.WorldMin.X), x1 = Math.Min(worldBottomRight.X, m.WorldMin.X + m.WorldSize.X);
            float y0 = Math.Max(worldBottomRight.Y, m.WorldMin.Y), y1 = Math.Min(worldTopLeft.Y, m.WorldMin.Y + m.WorldSize.Y);
            if (x1 > x0 && y1 > y0)
            {
                Vector2 a = WorldToScreen(m, map, new Vector2(x0, y1)), z = WorldToScreen(m, map, new Vector2(x1, y0));
                var destination = new Rectangle((int)MathF.Round(a.X), (int)MathF.Round(a.Y), Math.Max(1, (int)MathF.Round(z.X - a.X)), Math.Max(1, (int)MathF.Round(z.Y - a.Y)));
                int sx = (int)((x0 - m.WorldMin.X) / m.WorldSize.X * m.Map.Width), sy = (int)((1 - (y1 - m.WorldMin.Y) / m.WorldSize.Y) * m.Map.Height);
                int sw = Math.Max(1, (int)((x1 - x0) / m.WorldSize.X * m.Map.Width)), sh = Math.Max(1, (int)((y1 - y0) / m.WorldSize.Y * m.Map.Height));
                b.Draw(m.Map, destination, new Rectangle(sx, sy, sw, sh), Color.White);
            }
            }
            c.Surface(c.Resources.Paper, map, P(110, 90, 60, 52));
            if (m.NoTerrain) c.Text(T("NO TERRAIN DATA", "НЕТ ДАННЫХ О МЕСТНОСТИ"), new Vector2(map.Center.X, map.Bottom - 70 * u), Pencil, .95f, 1);
        }
        else
        {
            DrawSync(c, m, map);
            return;
        }
        DrawGrid(c, m, map);
        DrawReach(c, m, map);
        DrawRings(c, m, map);
        DrawArc(c, m, map);
        DrawLineOfFire(c, m, map);
        DrawMarkers(c, m, map);
        DrawMapReadouts(c, m, map);
        DrawChargeLadder(c, m, map);
        DrawMinimap(c, m, map);
        b.Draw(c.Resources.Vignette, map, P(255, 255, 255, 150));
        c.Frame(map, new Color(40, 30, 20), 2);
    }

    private static void DrawSync(Canvas c, ComputerModel m, Rectangle map)
    {
        float u = c.Unit;
        c.Text(T("DRAWING THE MAP...", "ЧЕРТИМ ПЛАНШЕТ..."), new Vector2(map.Center.X, map.Center.Y - 26 * u), Ink, 1.3f, 1);
        var bar = new Rectangle((int)(map.Center.X - 160 * u), (int)(map.Center.Y + 6 * u), (int)(320 * u), (int)(14 * u));
        c.Rect(bar, PaperDark); c.Frame(bar, Ink);
        c.Rect(new Rectangle(bar.X + 2, bar.Y + 2, (int)((bar.Width - 4) * Math.Clamp(m.MapProgress, 0, 1)), bar.Height - 4), Pencil);
        c.Text($"{m.MapProgress * 100:0}%", new Vector2(map.Center.X, bar.Bottom + 8 * u), Pencil, .95f, 1);
    }

    private static void DrawGrid(Canvas c, ComputerModel m, Rectangle map)
    {
        float u = c.Unit;
        float step = NiceStep(96 * u / m.PixelsPerUnit, m.UnitsPerMetre);
        Vector2 min = ScreenToWorld(m, map, new Vector2(map.Left, map.Bottom)), max = ScreenToWorld(m, map, new Vector2(map.Right, map.Top));
        for (float x = MathF.Floor(min.X / step) * step; x <= max.X; x += step)
        {
            Vector2 a = WorldToScreen(m, map, new Vector2(x, min.Y)), z = WorldToScreen(m, map, new Vector2(x, max.Y));
            bool thick = Math.Abs(MathF.Round(x / step)) % 5 == 0;
            c.ClippedLine(map, a, z, P(44, 80, 148, thick ? 110 : 56), thick ? 1.4f : 1);
            if (a.X > map.Left + 40 * u && a.X < map.Right - 40 * u) c.Text(Dist(x / m.UnitsPerMetre), new Vector2(a.X + 4 * u, map.Bottom - 22 * u), Blue, .74f);
        }
        for (float y = MathF.Floor(min.Y / step) * step; y <= max.Y; y += step)
        {
            Vector2 a = WorldToScreen(m, map, new Vector2(min.X, y)), z = WorldToScreen(m, map, new Vector2(max.X, y));
            bool thick = Math.Abs(MathF.Round(y / step)) % 5 == 0;
            c.ClippedLine(map, a, z, P(44, 80, 148, thick ? 110 : 56), thick ? 1.4f : 1);
            if (a.Y > map.Top + 60 * u && a.Y < map.Bottom - 40 * u) c.Text(Dist(y / m.UnitsPerMetre), new Vector2(map.Right - 8 * u, a.Y - 14 * u), Blue, .74f, 2);
        }
    }

    private static void DrawReach(Canvas c, ComputerModel m, Rectangle map)
    {
        if (!m.HasRanges) return;
        float u = c.Unit;
        foreach (int side in new[] { -1, 1 })
        {
            float near = m.Pivot.X + side * m.MinRange, far = m.Pivot.X + side * m.MaxRange;
            Vector2 a = WorldToScreen(m, map, new Vector2(near, m.ViewCenter.Y)), z = WorldToScreen(m, map, new Vector2(far, m.ViewCenter.Y));
            float x0 = Math.Max(map.Left, Math.Min(a.X, z.X)), x1 = Math.Min(map.Right, Math.Max(a.X, z.X));
            if (x1 > x0)
            {
                c.Rect(new Rectangle((int)x0, map.Top, (int)(x1 - x0), map.Height), P(60, 100, 150, 26));
                for (float hx = x0; hx < x1; hx += 9 * u) c.ClippedLine(map, new Vector2(hx, map.Bottom), new Vector2(hx + map.Height * .5f, map.Top + map.Height * .5f), P(60, 100, 150, 22), 1);
            }
            foreach (float edge in new[] { near, far })
            {
                Vector2 top = WorldToScreen(m, map, new Vector2(edge, m.ViewCenter.Y + 1e6f)), bottom = WorldToScreen(m, map, new Vector2(edge, m.ViewCenter.Y - 1e6f));
                c.Dashed(map, top, bottom, edge == far ? Red : Pencil, 9 * u, 1.6f);
            }
            Vector2 label = WorldToScreen(m, map, new Vector2(far, m.ViewCenter.Y));
            if (label.X > map.Left + 60 * u && label.X < map.Right - 10 * u) c.Text($"{T("MAX", "МАКС")} {Dist(m.MaxRangeMetres)}", new Vector2(label.X - 6 * u, map.Bottom - 64 * u), Red, .78f, 2);
        }
    }

    private static void DrawRings(Canvas c, ComputerModel m, Rectangle map)
    {
        float u = c.Unit;
        float step = NiceStep(140 * u / m.PixelsPerUnit, m.UnitsPerMetre);
        Vector2 centre = WorldToScreen(m, map, m.Pivot);
        for (int i = 1; i <= 40; i++)
        {
            float radius = i * step * m.PixelsPerUnit;
            if (radius > map.Width * 1.2f + Math.Abs(centre.X - map.Center.X)) break;
            c.Ring(map, centre, radius, P(60, 100, 150, i % 5 == 0 ? 120 : 70), 1.2f, 96, true);
            Vector2 label = centre + new Vector2(radius * .7071f, -radius * .7071f);
            if (map.Contains(label.ToPoint()) && label.Y > map.Top + 60 * u) c.Text(Dist(i * step / m.UnitsPerMetre), label + new Vector2(3 * u, -8 * u), Blue, .7f);
        }
    }

    private static void DrawLineOfFire(Canvas c, ComputerModel m, Rectangle map)
    {
        if (!m.HasAim) return;
        float u = c.Unit;
        Vector2 a = WorldToScreen(m, map, m.Pivot), z = WorldToScreen(m, map, m.AimPoint);
        c.Dashed(map, a, z, P(178, 48, 36, 200), 10 * u, 1.6f);
        Vector2 mid = (a + z) * .5f;
        if (!map.Contains(mid.ToPoint())) return;
        string text = $"{(m.AimPoint.X < m.Pivot.X ? "◄ " : "")}{Dist(m.RangeMetres)}  Δh {m.DeltaHeightMetres:+0;-0;0} m{(m.AimPoint.X >= m.Pivot.X ? " ►" : "")}";
        Vector2 size = c.Font.Measure(text, .76f * u);
        var box = new Rectangle((int)(mid.X - size.X * .5f - 6 * u), (int)(mid.Y - size.Y - 10 * u), (int)(size.X + 12 * u), (int)(size.Y + 6 * u));
        Sheet(c, box);
        c.Text(text, new Vector2(box.Center.X, box.Y + 3 * u), Red, .76f, 1);
    }

    private static void DrawChargeLadder(Canvas c, ComputerModel m, Rectangle map)
    {
        if (m.Charges.Count == 0) return;
        float u = c.Unit;
        float rowHeight = 13 * u, labelWidth = 74 * u, width = Math.Min(map.Width * .46f, 420 * u);
        var box = new Rectangle((int)(map.X + 12 * u), (int)(map.Y + 58 * u), (int)width, (int)(rowHeight * m.Charges.Count + 36 * u));
        Sheet(c, box);
        float maxRange = 1000f;
        foreach (ChargeBand band in m.Charges) maxRange = Math.Max(maxRange, Math.Max(band.LowMax, band.HighMax));
        float scale = (box.Width - labelWidth - 16 * u) / maxRange, x0 = box.X + labelWidth + 6 * u;
        c.Text(T("CHARGES: reach by arc", "ЗАРЯДЫ: дальность по траекториям"), new Vector2(box.X + 8 * u, box.Y + 4 * u), Ink, .72f);
        float y = box.Y + 22 * u;
        for (int i = 0; i < m.Charges.Count; i++)
        {
            ChargeBand band = m.Charges[i];
            bool current = i == m.CurrentCharge, recommended = i == m.RecommendedCharge;
            if (current) c.Rect(new Rectangle(box.X + 3, (int)y - 1, box.Width - 6, (int)rowHeight), P(255, 182, 54, 70));
            c.Text($"{(recommended ? "✓ " : "")}{band.Name}", new Vector2(box.X + 8 * u, y - 1), recommended ? LampGreen : Ink, .62f);
            c.Rect(new Rectangle((int)(x0 + band.LowMin * scale), (int)(y + 2 * u), Math.Max(2, (int)((band.LowMax - band.LowMin) * scale)), (int)(3 * u)), Blue);
            if (band.HighMax > band.HighMin)
                c.Rect(new Rectangle((int)(x0 + band.HighMin * scale), (int)(y + 6 * u), Math.Max(2, (int)((band.HighMax - band.HighMin) * scale)), (int)(3 * u)), Red);
            y += rowHeight;
        }
        if (m.HasMission && m.RangeMetres > 0 && m.RangeMetres <= maxRange)
            c.Line(new Vector2(x0 + m.RangeMetres * scale, box.Y + 20 * u), new Vector2(x0 + m.RangeMetres * scale, box.Bottom - 6 * u), Ink, 1.4f);
        c.Text(Dist(maxRange), new Vector2(box.Right - 8 * u, box.Y + 4 * u), Pencil, .66f, 2);
    }

    internal static Rectangle MinimapRect(ComputerModel m, Rectangle map, float unit)
    {
        float width = Math.Min(map.Width * .22f, 230 * unit), aspect = m.WorldSize.Y / Math.Max(1f, m.WorldSize.X);
        float height = Math.Clamp(width * aspect, 40 * unit, 150 * unit);
        return new Rectangle((int)(map.Right - width - 12 * unit), (int)(map.Y + 34 * unit), (int)width, (int)height);
    }

    private static void DrawMinimap(Canvas c, ComputerModel m, Rectangle map)
    {
        if (m.WorldSize.X <= 1f || m.WorldSize.Y <= 1f) return;
        float u = c.Unit;
        Rectangle r = MinimapRect(m, map, u);
        c.Rect(new Rectangle(r.X - 3, r.Y - 3, r.Width + 6, r.Height + 6), P(40, 30, 20, 220));
        c.Rect(r, Paper);
        if (m.Map != null) c.Batch.Draw(m.Map, r, Color.White);
        Vector2 ToMini(Vector2 w) => new(r.X + (w.X - m.WorldMin.X) / m.WorldSize.X * r.Width, r.Bottom - (w.Y - m.WorldMin.Y) / m.WorldSize.Y * r.Height);
        Vector2 a = ScreenToWorld(m, map, new Vector2(map.Left, map.Top)), z = ScreenToWorld(m, map, new Vector2(map.Right, map.Bottom));
        Vector2 p0 = ToMini(new Vector2(a.X, a.Y)), p1 = ToMini(new Vector2(z.X, z.Y));
        var view = new Rectangle((int)Math.Max(r.Left, Math.Min(p0.X, p1.X)), (int)Math.Max(r.Top, Math.Min(p0.Y, p1.Y)),
            (int)Math.Max(2, Math.Min(r.Right, Math.Max(p0.X, p1.X)) - Math.Max(r.Left, Math.Min(p0.X, p1.X))),
            (int)Math.Max(2, Math.Min(r.Bottom, Math.Max(p0.Y, p1.Y)) - Math.Max(r.Top, Math.Min(p0.Y, p1.Y))));
        c.Frame(view, Red, 1);
        foreach (ComputerMarker marker in m.Markers)
        {
            Vector2 p = ToMini(marker.World);
            if (!r.Contains(p.ToPoint())) continue;
            c.Dot(p, marker.Kind == ComputerMarkerKind.Own ? 3 * u : 2.2f * u, marker.Kind is ComputerMarkerKind.Target or ComputerMarkerKind.Impact ? Red : Blue);
        }
        c.Frame(r, Ink, 1);
    }

    private static void DrawArc(Canvas c, ComputerModel m, Rectangle map)
    {
        if (m.Arc.Length < 2) return;
        float u = c.Unit;
        for (int i = 1; i < m.Arc.Length; i++)
            c.ClippedLine(map, WorldToScreen(m, map, m.Arc[i - 1]), WorldToScreen(m, map, m.Arc[i]), Red, 2.4f * u);
        int apex = 0;
        for (int i = 1; i < m.Arc.Length; i++) if (m.Arc[i].Y > m.Arc[apex].Y) apex = i;
        Vector2 top = WorldToScreen(m, map, m.Arc[apex]);
        if (map.Contains(top.ToPoint())) { c.Ring(map, top, 5 * u, Red, 1.6f, 16); c.Text(T("APEX", "ВЕРШ."), top + new Vector2(8 * u, -16 * u), Red, .74f); }
    }

    private static void DrawMarkers(Canvas c, ComputerModel m, Rectangle map)
    {
        float u = c.Unit;
        if (m.HasAim && m.ScatterHalfWidth > 0)
        {
            Vector2 centre = WorldToScreen(m, map, m.AimPoint);
            float half = m.ScatterHalfWidth * m.PixelsPerUnit;
            c.Rect(new Rectangle((int)Math.Max(map.Left, centre.X - half), (int)(centre.Y - 5 * u), (int)Math.Max(1, Math.Min(map.Right, centre.X + half) - Math.Max(map.Left, centre.X - half)), (int)(10 * u)), P(178, 48, 36, 70));
        }
        if (m.HasAim && m.DangerRadius > 0)
            c.Ring(map, WorldToScreen(m, map, m.AimPoint), m.DangerRadius * m.PixelsPerUnit, m.DangerClose ? Red : P(178, 48, 36, 140), m.DangerClose ? 3f : 1.4f, 48, true);
        foreach (ComputerMarker marker in m.Markers)
        {
            Vector2 p = WorldToScreen(m, map, marker.World);
            if (p.X < map.Left - 40 || p.X > map.Right + 40 || p.Y < map.Top - 40 || p.Y > map.Bottom + 40) continue;
            Color color = marker.Kind switch
            {
                ComputerMarkerKind.Own or ComputerMarkerKind.Vehicle or ComputerMarkerKind.Friendly or ComputerMarkerKind.Observer => Blue,
                ComputerMarkerKind.Target => marker.State >= 3 ? Pencil : Red, ComputerMarkerKind.Impact => Red,
                ComputerMarkerKind.Flare => new Color(200, 90, 20), _ => Ink
            };
            if (marker.Selected) c.Ring(map, p, 21 * u, Ink, 2f, 28, true);
            float s = 9 * u;
            switch (marker.Kind)
            {
                case ComputerMarkerKind.Own:
                    c.Line(p + new Vector2(0, -s * 1.3f), p + new Vector2(s * 1.1f, s), color, 3f); c.Line(p + new Vector2(s * 1.1f, s), p + new Vector2(-s * 1.1f, s), color, 3f);
                    c.Line(p + new Vector2(-s * 1.1f, s), p + new Vector2(0, -s * 1.3f), color, 3f); c.Ring(map, p, s * 2.2f, color * .6f, 1.2f, 28);
                    break;
                case ComputerMarkerKind.Vehicle:
                    c.Frame(new Rectangle((int)(p.X - s * .7f), (int)(p.Y - s * .7f), (int)(s * 1.4f), (int)(s * 1.4f)), color, 2);
                    break;
                case ComputerMarkerKind.Friendly:
                case ComputerMarkerKind.Observer:
                    c.Ring(map, p, s * .7f, color, 2.2f, 16); c.Line(p + new Vector2(0, -s * 1.4f), p + new Vector2(0, -s * .7f), color, 2.2f);
                    if (marker.Kind == ComputerMarkerKind.Observer) c.Dot(p, s * .28f, color);
                    break;
                case ComputerMarkerKind.Target:
                    if (marker.Uncertainty > 0) c.Ring(map, p, Math.Max(s * 1.6f, marker.Uncertainty * m.PixelsPerUnit), color * .7f, 1.3f, 40, true);
                    c.Line(p + new Vector2(0, -s * 1.4f), p + new Vector2(s * 1.4f, 0), color, 2.8f); c.Line(p + new Vector2(s * 1.4f, 0), p + new Vector2(0, s * 1.4f), color, 2.8f);
                    c.Line(p + new Vector2(0, s * 1.4f), p + new Vector2(-s * 1.4f, 0), color, 2.8f); c.Line(p + new Vector2(-s * 1.4f, 0), p + new Vector2(0, -s * 1.4f), color, 2.8f);
                    c.Line(p + new Vector2(-s * 2.2f, 0), p + new Vector2(-s * 1.7f, 0), color, 1.6f); c.Line(p + new Vector2(s * 1.7f, 0), p + new Vector2(s * 2.2f, 0), color, 1.6f);
                    break;
                case ComputerMarkerKind.Impact:
                    c.Line(p + new Vector2(-s, -s), p + new Vector2(s, s), color, 3f); c.Line(p + new Vector2(-s, s), p + new Vector2(s, -s), color, 3f);
                    c.Ring(map, p, s * 1.7f, color * .75f, 1.3f, 24);
                    break;
                case ComputerMarkerKind.Flare:
                    for (int k = 0; k < 4; k++) { float a = k * MathF.PI / 4; c.Line(p - new Vector2(MathF.Cos(a), MathF.Sin(a)) * s * 1.3f, p + new Vector2(MathF.Cos(a), MathF.Sin(a)) * s * 1.3f, color, 2f); }
                    break;
            }
            if (!string.IsNullOrEmpty(marker.Label)) c.Text(marker.Label, p + new Vector2(s * 1.6f, -s * 1.9f), color, .82f);
        }
    }

    private static void DrawMapReadouts(Canvas c, ComputerModel m, Rectangle map)
    {
        float u = c.Unit;
        c.Text(T("PLOTTING BOARD", "ПЛАНШЕТ ОГНЕВОЙ"), new Vector2(map.Right - 14 * u, map.Y + 14 * u), Pencil, .85f, 2);
        float step = NiceStep(120 * u / m.PixelsPerUnit, m.UnitsPerMetre);
        float pixels = step * m.PixelsPerUnit;
        Vector2 a = new(map.X + 24 * u, map.Bottom - 38 * u);
        for (int i = 0; i < 4; i++)
            c.Rect(new Rectangle((int)(a.X + pixels / 4 * i), (int)a.Y, (int)(pixels / 4) + 1, (int)(5 * u)), (i & 1) == 0 ? Ink : Paper);
        c.Frame(new Rectangle((int)a.X, (int)a.Y, (int)pixels, (int)(5 * u)), Ink, 1);
        c.Text(Dist(step / m.UnitsPerMetre), new Vector2(a.X + pixels * .5f, a.Y - 22 * u), Ink, .8f, 1);
        if (m.CursorOnMap)
        {
            Vector2 p = m.Cursor.ToVector2();
            Color cross = m.Designating ? Red : Ink;
            c.Line(new Vector2(map.Left, p.Y), new Vector2(p.X - 14 * u, p.Y), cross * .5f, 1); c.Line(new Vector2(p.X + 14 * u, p.Y), new Vector2(map.Right, p.Y), cross * .5f, 1);
            c.Line(new Vector2(p.X, map.Top), new Vector2(p.X, p.Y - 14 * u), cross * .5f, 1); c.Line(new Vector2(p.X, p.Y + 14 * u), new Vector2(p.X, map.Bottom), cross * .5f, 1);
            c.Ring(map, p, 11 * u, cross, 1.6f, 24);
            Vector2 size = c.Font.Measure(m.CursorText, .85f * c.Unit);
            var box = new Rectangle((int)(map.Right - size.X - 30 * u), (int)(map.Bottom - size.Y - 22 * u), (int)(size.X + 18 * u), (int)(size.Y + 10 * u));
            Sheet(c, box);
            c.Text(m.CursorText, new Vector2(box.X + 9 * u, box.Y + 5 * u), Ink, .85f);
        }
        if (m.Designating && !string.IsNullOrEmpty(m.DesignateHint))
            c.Text(m.DesignateHint, new Vector2(map.Center.X, map.Y + 18 * u), Red, 1.0f, 1);
    }

    private static void DrawButtons(Canvas c, ComputerModel m)
    {
        float u = c.Unit;
        for (int i = 1; i < ComputerModel.ButtonCount; i++)
        {
            if (!m.ButtonVisible[i]) continue;
            Rectangle r = m.ButtonRect[i];
            bool enabled = m.ButtonEnabled[i], active = m.ButtonActive[i], hover = m.Hover == (ComputerButtonId)i && enabled;
            var id = (ComputerButtonId)i;
            bool fire = id == ComputerButtonId.Fire;
            Color body = fire ? (enabled ? new Color(122, 24, 20) : new Color(54, 24, 22)) : active ? new Color(24, 23, 21) : hover ? new Color(46, 44, 40) : Bakelite;
            Rectangle face = active ? new Rectangle(r.X + 1, r.Y + 2, r.Width - 1, r.Height - 2) : r;
            c.Rect(new Rectangle(r.X, r.Y + 2, r.Width + 2, r.Height), P(0, 0, 0, 150));
            c.Rect(face, body);
            if (enabled) c.Surface(c.Resources.Steel, face, P(255, 255, 255, 14));
            Color light = active ? new Color(40, 38, 34) : fire ? new Color(190, 60, 50) : BakeliteLight, dark = new Color(10, 10, 9);
            c.Rect(new Rectangle(face.X, face.Y, face.Width, 2), light); c.Rect(new Rectangle(face.X, face.Y, 2, face.Height), light);
            c.Rect(new Rectangle(face.X, face.Bottom - 2, face.Width, 2), dark); c.Rect(new Rectangle(face.Right - 2, face.Y, 2, face.Height), dark);
            if (fire)
            {
                c.Frame(new Rectangle(r.X - 3, r.Y - 3, r.Width + 6, r.Height + 6), enabled ? new Color(220, 168, 30) : new Color(90, 76, 28), 3);
                for (float x = r.X - 3; x < r.Right + 3; x += 16 * u) c.Rect(new Rectangle((int)x, r.Y - 3, (int)(8 * u), 3), Ink);
            }
            if (active) { c.Dot(new Vector2(face.Right - 10 * u, face.Y + 10 * u), 3.4f * u, LampGreen); c.Glow(new Vector2(face.Right - 10 * u, face.Y + 10 * u), 9 * u, P(104, 218, 98, 90)); }
            else if (hover) c.Dot(new Vector2(face.Right - 10 * u, face.Y + 10 * u), 3f * u, Lamp);
            string label = m.ButtonLabel[i] ?? id.ToString();
            Color text = !enabled ? new Color(88, 84, 74) : fire ? Cream : hover ? Lamp : Cream;
            float scale = id == ComputerButtonId.Close || fire ? 1.0f : .84f;
            Vector2 size = c.Font.Measure(label, scale * u);
            c.Text(label, new Vector2(face.Center.X, face.Center.Y - size.Y * .5f), text, scale, 1);
        }
    }
}
