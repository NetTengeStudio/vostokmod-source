#if CLIENT && SNOW_RD
using System;
using System.Globalization;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Graphics.PackedVector;
using Vostok.Contracts;

namespace Vostok.Diagnostics;

internal static class InspectorMetrics
{
    // This is a display-code statistic, not physical luminance or recovered radiance.
    internal static double Luma(byte r, byte g, byte b) => (.2126 * r + .7152 * g + .0722 * b) / 255.0;
    internal static bool White(byte r, byte g, byte b) => r >= 250 && g >= 250 && b >= 250;
    internal static bool AnyHigh(byte r, byte g, byte b) => r >= 250 || g >= 250 || b >= 250;

    internal static bool Clipped(byte r, byte g, byte b) => r == 255 || g == 255 || b == 255;

    internal static int CellCentre(int cell, int count, int size) =>
        (int)(((2L * cell + 1) * size) / (2L * count));
}

internal sealed class InspectorSampler
{
    // Rendering never depends on readback. Both sides use one frame and cursor:
    // at most four one-row rectangles plus a cursor per texture per period. No target switches, full-frame arrays,
    // implicit fallback conversions or masquerading old samples as current values.
    internal const int MaxWidth = 8192, Columns = 8, Rows = 4;
    internal const double Period = .75;
    private readonly Color[] strip = new Color[MaxWidth];
    private readonly HalfVector4[] power = new HalfVector4[1];
    private readonly Sample[] samples = new Sample[(int)InspectPass.PostBloomScene + 1];
    private readonly record struct Sample(int Width, int Height, SurfaceFormat Format, string Pixel, string Spatial);
    private double next;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    internal void Clear() { Array.Clear(samples); next = 0; }

    internal void Update(long frame, double now, InspectPass a, Texture2D left, InspectPass b, Texture2D rhs, float u, float v)
    {
        if (now < next) return;
        next = now + Period;
        if (left != null) Probe(frame, a, left, u, v);
        if (rhs == null) return;
        // An explicitly published native passthrough can legitimately alias its
        // resolved result. Do not incur a second synchronous read for the same data.
        if (ReferenceEquals(left, rhs) && a != InspectPass.LocalPower && b != InspectPass.LocalPower) samples[(int)b] = samples[(int)a];
        else Probe(frame, b, rhs, u, v);
    }

    private void Probe(long frame, InspectPass pass, Texture2D t, float u, float v)
    {
        int x = Math.Clamp((int)(u * t.Width), 0, t.Width - 1);
        int y = Math.Clamp((int)(v * t.Height), 0, t.Height - 1);
        string pixel, spatial;
        try {
            if (pass == InspectPass.LocalPower && t.Format == SurfaceFormat.HalfVector4) {
                t.GetData(0, new Rectangle(x, y, 1, 1), power, 0, 1);
                Vector4 p = power[0].ToVector4();
                pixel = string.Create(Inv, $"#{frame} ({x},{y}) P=({p.X:G3},{p.Y:G3},{p.Z:G3}) dir={p.W:G3}");
                spatial = "Linear power: display Y'/white/any N/A.";
            } else if (pass != InspectPass.LocalPower && t.Format == SurfaceFormat.Color && t.Width <= MaxWidth) {
                t.GetData(0, new Rectangle(x, y, 1, 1), strip, 0, 1);
                Color c = strip[0];
                pixel = string.Create(Inv, $"#{frame} ({x},{y}) {c.R}/{c.G}/{c.B}  Y'={InspectorMetrics.Luma(c.R,c.G,c.B):F3}");
                int cols = Math.Min(Columns, t.Width), rows = Math.Min(Rows, t.Height);
                int whites = 0, any = 0, clip = 0, n = cols * rows;
                for (int j = 0; j < rows; j++) {
                    var r = new Rectangle(0, InspectorMetrics.CellCentre(j, rows, t.Height), t.Width, 1);
                    t.GetData(0, r, strip, 0, r.Width);
                    for (int i = 0; i < cols; i++) {
                        Color s = strip[InspectorMetrics.CellCentre(i, cols, t.Width)];
                        if (InspectorMetrics.White(s.R, s.G, s.B)) whites++;
                        if (InspectorMetrics.AnyHigh(s.R, s.G, s.B)) any++;
                        if (InspectorMetrics.Clipped(s.R, s.G, s.B)) clip++;
                    }
                }
                spatial = string.Create(Inv, $"n={n}  white {100.0*whites/n:F1}%   any>=250 {100.0*any/n:F1}%   clip255 {100.0*clip/n:F1}%");
            } else {
                pixel = $"#{frame}: pixel N/A (unsupported format/size)";
                spatial = "Spatial sample N/A.";
            }
        } catch (Exception e) {
            pixel = $"#{frame}: readback N/A ({e.GetType().Name})";
            spatial = "Spatial sample N/A.";
        }
        samples[(int)pass] = new(t.Width, t.Height, t.Format, pixel, spatial);
    }

    internal void Read(InspectPass pass, Texture2D t, out string pixel, out string spatial)
    {
        if (t == null) { pixel = "Pass N/A this frame"; spatial = "Sample N/A"; return; }
        Sample s = samples[(int)pass];
        if (s.Pixel == null || s.Width != t.Width || s.Height != t.Height || s.Format != t.Format) {
            pixel = "Pixel N/A (waiting for probe)"; spatial = "Spatial sample N/A"; return;
        }
        pixel = s.Pixel; spatial = s.Spatial;
    }
}
#endif
