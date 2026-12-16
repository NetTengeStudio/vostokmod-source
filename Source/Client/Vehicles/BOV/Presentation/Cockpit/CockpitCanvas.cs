using System;
using Vostok.Vehicles.Cockpit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal enum TextAlign : byte { Left, Centre, Right }

internal readonly struct DialBand
{
    internal readonly float From, To;
    internal readonly CockpitInk Ink;
    internal DialBand(float from, float to, CockpitInk ink) { From = from; To = to; Ink = ink; }
}

internal readonly struct CockpitCanvas
{
    private const int CircleSegments = 72;
    private static readonly Vector2[] Unit = BuildCircle();
    private readonly SpriteBatch batch;
    private readonly Texture2D white;
    private readonly IVehicleDisplayFont font;
    private readonly float fontHeight;
    internal readonly CockpitLight Light;
    internal readonly float U, Alpha;
    internal readonly Vector2 Offset;

    internal CockpitCanvas(SpriteBatch batch, Texture2D white, IVehicleDisplayFont font, CockpitLight light, float unit, float alpha = 1f, Vector2 offset = default)
    {
        this.batch = batch; this.white = white; this.font = font; Light = light; U = unit; Alpha = Math.Clamp(alpha, 0f, 1f); Offset = offset;
        float measured = font.Measure("0", 1f).Y;
        fontHeight = measured > 0f ? measured : 16f;
    }

    internal CockpitCanvas With(float alpha, Vector2 offset) => new(batch, white, font, Light, U, alpha, offset);

    internal Color Ink(CockpitInk ink, float alpha = 1f)
    {
        uint packed = CockpitTokens.Packed(Light, ink);
        var color = new Color(packed);
        return color * (Alpha * Math.Clamp(alpha, 0f, 1f));
    }

    internal void Fill(in CockpitRect r, CockpitInk ink, float alpha = 1f) => Fill(in r, Ink(ink, alpha));

    internal void Fill(in CockpitRect r, Color color)
    {
        if (r.Empty) return;
        batch.Draw(white, new Vector2(r.X + Offset.X, r.Y + Offset.Y), null, color, 0f, Vector2.Zero, new Vector2(r.Width, r.Height), SpriteEffects.None, 0f);
    }

    internal void Frame(in CockpitRect r, CockpitInk ink, float width = CockpitTokens.Hairline, float alpha = 1f)
    {
        float w = MathF.Max(1f, width * U);
        Color c = Ink(ink, alpha);
        Fill(new CockpitRect(r.X, r.Y, r.Width, w), c);
        Fill(new CockpitRect(r.X, r.Bottom - w, r.Width, w), c);
        Fill(new CockpitRect(r.X, r.Y + w, w, r.Height - 2f * w), c);
        Fill(new CockpitRect(r.Right - w, r.Y + w, w, r.Height - 2f * w), c);
    }

    internal void Line(Vector2 a, Vector2 b, CockpitInk ink, float width = CockpitTokens.Stroke, float alpha = 1f) => Line(a, b, Ink(ink, alpha), width);

    internal void Line(Vector2 a, Vector2 b, Color color, float width)
    {
        Vector2 d = b - a;
        float length = d.Length();
        if (length < .01f) return;
        float w = MathF.Max(1f, width * U);
        batch.Draw(white, a + Offset, null, color, MathF.Atan2(d.Y, d.X), new Vector2(0f, .5f), new Vector2(length, w), SpriteEffects.None, 0f);
    }

    internal void Dashed(Vector2 a, Vector2 b, CockpitInk ink, float dash, float width = CockpitTokens.Stroke, float alpha = 1f)
    {
        Vector2 d = b - a;
        float length = d.Length();
        if (length < .01f) return;
        Vector2 step = d / length;
        float on = MathF.Max(1f, dash * U);
        Color c = Ink(ink, alpha);
        for (float t = 0f; t < length; t += 2f * on) Line(a + step * t, a + step * MathF.Min(length, t + on), c, width);
    }

    internal void Circle(Vector2 centre, float radius, CockpitInk ink, float width = CockpitTokens.Stroke, float alpha = 1f)
    {
        Color c = Ink(ink, alpha);
        for (int i = 0; i < CircleSegments; i++) Line(centre + Unit[i] * radius, centre + Unit[i + 1] * radius, c, width);
    }

    internal void Arc(Vector2 centre, float radius, float from, float to, CockpitInk ink, float width = CockpitTokens.Stroke, float alpha = 1f) =>
        Arc(centre, radius, from, to, Ink(ink, alpha), width);

    internal void Arc(Vector2 centre, float radius, float from, float to, Color color, float width)
    {
        float span = to - from;
        if (MathF.Abs(span) < 1e-4f) return;
        int segments = Math.Max(2, (int)MathF.Ceiling(MathF.Abs(span) / MathF.Tau * CircleSegments));
        Vector2 previous = centre + Polar(from) * radius;
        for (int i = 1; i <= segments; i++)
        {
            Vector2 next = centre + Polar(from + span * i / segments) * radius;
            Line(previous, next, color, width);
            previous = next;
        }
    }

    internal void Disc(Vector2 centre, float radius, CockpitInk ink, float alpha = 1f)
    {
        Color c = Ink(ink, alpha);
        int rows = Math.Max(2, (int)MathF.Ceiling(radius * .5f));
        float step = radius / rows;
        for (int i = -rows; i < rows; i++)
        {
            float y = (i + .5f) * step;
            float half = MathF.Sqrt(MathF.Max(0f, radius * radius - y * y));
            Fill(new CockpitRect(centre.X - half, centre.Y + i * step, half * 2f, step + .5f), c);
        }
    }

    internal static Vector2 Polar(float angle)
    {
        (float s, float c) = MathF.SinCos(angle);
        return new Vector2(c, s);
    }

    internal float Scale(CockpitType type) => CockpitTokens.Size(type) * U / fontHeight;

    internal Vector2 Measure(string text, CockpitType type) => string.IsNullOrEmpty(text) ? Vector2.Zero : font.Measure(text, Scale(type));

    internal float Text(string text, Vector2 at, CockpitType type, CockpitInk ink, TextAlign align = TextAlign.Left, float alpha = 1f, bool middle = false)
        => Text(text, at, type, Ink(ink, alpha), align, middle);

    internal float Text(string text, Vector2 at, CockpitType type, Color color, TextAlign align = TextAlign.Left, bool middle = false)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        float scale = Scale(type);
        Vector2 size = font.Measure(text, scale);
        if (align == TextAlign.Centre) at.X -= size.X * .5f;
        else if (align == TextAlign.Right) at.X -= size.X;
        if (middle) at.Y -= size.Y * .5f;
        at += Offset;
        font.Draw(batch, text, new Vector2(MathF.Round(at.X), MathF.Round(at.Y)), color, scale);
        return size.X;
    }

    internal void Fitted(string text, in CockpitRect box, CockpitType type, CockpitInk ink, TextAlign align = TextAlign.Centre, float alpha = 1f)
    {
        if (string.IsNullOrEmpty(text)) return;
        float scale = Scale(type);
        Vector2 size = font.Measure(text, scale);
        if (size.X > box.Width && size.X > 0f) scale *= box.Width / size.X;
        size = font.Measure(text, scale);
        float x = align switch { TextAlign.Centre => box.Centre.X - size.X * .5f, TextAlign.Right => box.Right - size.X, _ => box.X };
        font.Draw(batch, text, new Vector2(MathF.Round(x + Offset.X), MathF.Round(box.Centre.Y - size.Y * .5f + Offset.Y)), Ink(ink, alpha), scale);
    }

    internal void Panel(in CockpitRect r, string title = null)
    {
        Fill(in r, CockpitInk.Panel);
        Frame(in r, CockpitInk.PanelEdge, CockpitTokens.Hairline);
        float s = 3f * U;
        Fill(new CockpitRect(r.X + s, r.Y + s, 2f * U, 2f * U), CockpitInk.Faint);
        Fill(new CockpitRect(r.Right - s - 2f * U, r.Y + s, 2f * U, 2f * U), CockpitInk.Faint);
        Fill(new CockpitRect(r.X + s, r.Bottom - s - 2f * U, 2f * U, 2f * U), CockpitInk.Faint);
        Fill(new CockpitRect(r.Right - s - 2f * U, r.Bottom - s - 2f * U, 2f * U, 2f * U), CockpitInk.Faint);
        if (title != null) Text(title, new Vector2(r.X + CockpitTokens.Gutter * U, r.Y + 3f * U), CockpitType.Caption, CockpitInk.Dim);
    }

    internal void Dial(Vector2 centre, float radius, float value, float minimum, float maximum, ReadOnlySpan<DialBand> bands, int majors, string label, string readout,
        bool alive, float warmth, CockpitInk needle = CockpitInk.Needle, float startDegrees = 135f, float sweepDegrees = 270f, string[] scale = null)
    {
        float a0 = MathHelper.ToRadians(startDegrees), sweep = MathHelper.ToRadians(sweepDegrees);
        Disc(centre, radius, CockpitInk.Face);
        Circle(centre, radius, CockpitInk.PanelEdge, CockpitTokens.Stroke);
        float span = maximum - minimum;
        if (span > 0f)
        {
            foreach (DialBand band in bands)
            {
                float f0 = Math.Clamp((band.From - minimum) / span, 0f, 1f), f1 = Math.Clamp((band.To - minimum) / span, 0f, 1f);
                if (f1 > f0) Arc(centre, radius * .86f, a0 + sweep * f0, a0 + sweep * f1, band.Ink, 3f, .9f);
            }
            int minors = majors * 2;
            for (int t = 0; t <= minors; t++)
            {
                Vector2 dir = Polar(a0 + sweep * t / minors);
                bool major = t % 2 == 0;
                Line(centre + dir * radius * (major ? .7f : .78f), centre + dir * radius * .92f, major ? CockpitInk.Ink : CockpitInk.Dim, major ? CockpitTokens.Stroke : CockpitTokens.Hairline);
                if (major && scale != null && t / 2 < scale.Length)
                    Text(scale[t / 2], centre + dir * radius * .55f, CockpitType.Caption, CockpitInk.Dim, TextAlign.Centre, 1f, true);
            }
        }
        if (label != null) Text(label, centre + new Vector2(0f, -radius * .32f), CockpitType.Caption, CockpitInk.Dim, TextAlign.Centre, 1f, true);
        if (readout != null) Text(readout, centre + new Vector2(0f, radius * .72f), CockpitType.Label, alive ? CockpitInk.Ink : CockpitInk.Faint, TextAlign.Centre, warmth, true);
        float fraction = span > 0f ? Math.Clamp((value - minimum) / span, 0f, 1f) : 0f;
        Vector2 pointer = Polar(a0 + sweep * fraction);
        Line(centre - pointer * radius * .14f, centre + pointer * radius * .84f, needle, CockpitTokens.Bold);
        Disc(centre, radius * .09f, CockpitInk.Bezel);
        if (!alive) Flag(centre + new Vector2(-radius * .6f, radius * .05f), radius * .5f);
    }

    internal void Flag(Vector2 at, float width)
    {
        var box = new CockpitRect(at.X, at.Y, width, width * .38f);
        Fill(in box, CockpitInk.Warning, .92f);
        for (float x = 0f; x < box.Width; x += width * .25f) Line(new Vector2(box.X + x, box.Bottom), new Vector2(MathF.Min(box.Right, box.X + x + box.Height), box.Y), CockpitInk.Face, CockpitTokens.Hairline, .55f);
        Fitted("OFF", box, CockpitType.Caption, CockpitInk.Ink);
    }

    internal void Bar(in CockpitRect r, float fraction, CockpitInk ink, bool vertical = false, float alpha = 1f)
    {
        Fill(in r, CockpitInk.Face, alpha);
        float f = float.IsFinite(fraction) ? Math.Clamp(fraction, 0f, 1f) : 0f;
        CockpitRect filled = vertical ? new CockpitRect(r.X, r.Bottom - r.Height * f, r.Width, r.Height * f) : new CockpitRect(r.X, r.Y, r.Width * f, r.Height);
        Fill(in filled, ink, alpha);
        Frame(in r, CockpitInk.PanelEdge, CockpitTokens.Hairline, alpha);
    }

    internal void Tile(in CockpitRect r, string text, AlertLevel level, bool lit, bool flash, float alpha = 1f)
    {
        CockpitInk ink = level switch { AlertLevel.Warning => CockpitInk.Warning, AlertLevel.Caution => CockpitInk.Caution, _ => CockpitInk.Normal };
        Fill(in r, CockpitInk.Bezel, alpha);
        if (lit && flash) Fill(r.Inset(1.5f * U), ink, .9f * alpha);
        else if (lit) Fill(r.Inset(1.5f * U), ink, .28f * alpha);
        Frame(in r, lit ? ink : CockpitInk.PanelEdge, CockpitTokens.Hairline, alpha);
        Fitted(text, r.Inset(2f * U), CockpitType.Caption, lit ? (flash ? CockpitInk.Face : ink) : CockpitInk.Faint, TextAlign.Centre, alpha);
    }

    internal void Key(in CockpitRect r, bool lit, bool hover, float glow)
    {
        Fill(in r, hover ? CockpitInk.KeyLit : CockpitInk.Key);
        if (glow > 0f) Fill(r.Inset(1f * U), CockpitInk.Selected, .5f * glow);
        Frame(in r, lit ? CockpitInk.Selected : CockpitInk.PanelEdge, CockpitTokens.Hairline);
    }

    internal void Clip(in CockpitRect clip, Vector2 a, Vector2 b, CockpitInk ink, float width, float alpha = 1f)
    {
        if (!ClipSegment(in clip, ref a, ref b)) return;
        Line(a, b, ink, width, alpha);
    }

    internal static bool ClipSegment(in CockpitRect r, ref Vector2 a, ref Vector2 b)
    {
        float t0 = 0f, t1 = 1f;
        Vector2 d = b - a;
        if (!Edge(-d.X, a.X - r.X, ref t0, ref t1) || !Edge(d.X, r.Right - a.X, ref t0, ref t1) ||
            !Edge(-d.Y, a.Y - r.Y, ref t0, ref t1) || !Edge(d.Y, r.Bottom - a.Y, ref t0, ref t1)) return false;
        Vector2 start = a + d * t0;
        b = a + d * t1;
        a = start;
        return true;
    }

    private static bool Edge(float p, float q, ref float t0, ref float t1)
    {
        if (MathF.Abs(p) < 1e-9f) return q >= 0f;
        float t = q / p;
        if (p < 0f) { if (t > t1) return false; if (t > t0) t0 = t; }
        else { if (t < t0) return false; if (t < t1) t1 = t; }
        return true;
    }

    private static Vector2[] BuildCircle()
    {
        var points = new Vector2[CircleSegments + 1];
        for (int i = 0; i <= CircleSegments; i++) points[i] = Polar(i * MathF.Tau / CircleSegments);
        return points;
    }
}
