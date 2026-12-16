using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal sealed class VehicleReconRaster
{
    private enum Stage : byte { Fill, Distance, Relief, Shade, Done }

    private readonly Vector2[][] polygons;
    private readonly Vector2 origin, size;
    private readonly uint seed;
    private readonly byte[] rock;
    private readonly float[] insideDistance, outsideDistance, height;
    private float[] padded;
    private int paddedWidth;
    private Stage stage;
    private int cursor, pass;
    private Vector2[] points = new Vector2[16];
    private float[] crossings = new float[16];
    private CoarseField massif, crags, hollows, ripples, strata;
    private readonly float scale;

    private const int Pad = 72;

    internal int Width { get; }
    internal int Height { get; }
    internal Color[] Pixels { get; }
    internal bool Done => stage == Stage.Done;
    internal readonly double[] StageSeconds = new double[4];
    internal float Progress => stage switch
    {
        Stage.Fill => .1f * cursor / Math.Max(1, polygons.Length),
        Stage.Distance => .1f + .25f * (pass * Height + cursor) / (2f * Height),
        Stage.Relief => .35f + .25f * cursor / Height,
        Stage.Shade => .6f + .4f * cursor / Height,
        _ => 1f
    };

    internal VehicleReconRaster(Vector2[][] polygons, Vector2 origin, Vector2 size, int width, int height, uint seed)
    {
        this.polygons = polygons; this.origin = origin; this.size = size; this.seed = seed; Width = width; Height = height;
        scale = width / 1024f;
        rock = new byte[width * height];
        insideDistance = new float[width * height]; outsideDistance = new float[width * height];
        this.height = new float[width * height];
        Pixels = new Color[width * height];
    }

    internal bool Step(float budgetMilliseconds)
    {
        if (Done) return true;
        long limit = (long)(budgetMilliseconds * Stopwatch.Frequency / 1000f), start = Stopwatch.GetTimestamp();
        while (!Done && Stopwatch.GetTimestamp() - start < limit)
        {
            Stage before = stage; long tick = Stopwatch.GetTimestamp();
            switch (stage)
            {
                case Stage.Fill: FillPolygon(cursor++); if (cursor >= polygons.Length) { stage = Stage.Distance; cursor = pass = 0; InitialiseDistance(); } break;
                case Stage.Distance: DistanceRow(); break;
                case Stage.Relief:
                    if (cursor == 0) BuildFields();
                    ReliefRow(cursor++);
                    if (cursor >= Height) { PadHeights(); stage = Stage.Shade; cursor = 0; }
                    break;
                case Stage.Shade: ShadeRow(cursor++); if (cursor >= Height) stage = Stage.Done; break;
            }
            if (before < Stage.Done) StageSeconds[(int)before] += (Stopwatch.GetTimestamp() - tick) / (double)Stopwatch.Frequency;
        }
        return Done;
    }

    private Vector2 ToPixel(Vector2 world) => new((world.X - origin.X) / size.X * Width, (1f - (world.Y - origin.Y) / size.Y) * Height);

    private void FillPolygon(int index)
    {
        Vector2[] outline = polygons[index];
        if (outline == null || outline.Length < 3) return;
        if (points.Length < outline.Length) { points = new Vector2[outline.Length]; crossings = new float[outline.Length]; }
        float top = float.MaxValue, bottom = float.MinValue;
        for (int i = 0; i < outline.Length; i++)
        {
            points[i] = ToPixel(outline[i]);
            top = MathF.Min(top, points[i].Y); bottom = MathF.Max(bottom, points[i].Y);
        }
        int first = Math.Max(0, (int)MathF.Floor(top)), last = Math.Min(Height - 1, (int)MathF.Ceiling(bottom));
        if (outline.Length == 4 && IsAxisAlignedBox(points, out float left, out float right))
        {
            int bx0 = Math.Max(0, (int)MathF.Round(left)), bx1 = Math.Min(Width, (int)MathF.Round(right));
            for (int y = first; y <= last; y++)
            {
                float scan = y + .5f;
                if (scan < top || scan > bottom) continue;
                if (bx1 > bx0) Array.Fill(rock, (byte)1, y * Width + bx0, bx1 - bx0);
            }
            return;
        }
        int count = points.Length;
        count = outline.Length;
        for (int y = first; y <= last; y++)
        {
            float scan = y + .5f; int crossingCount = 0;
            for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
            {
                Vector2 a = points[j], b = points[i];
                if (a.Y > scan == b.Y > scan) continue;
                crossings[crossingCount++] = a.X + (scan - a.Y) / (b.Y - a.Y) * (b.X - a.X);
            }
            Array.Sort(crossings, 0, crossingCount);
            for (int c = 0; c + 1 < crossingCount; c += 2)
            {
                int x0 = Math.Max(0, (int)MathF.Round(crossings[c])), x1 = Math.Min(Width, (int)MathF.Round(crossings[c + 1]));
                if (x1 > x0) Array.Fill(rock, (byte)1, y * Width + x0, x1 - x0);
            }
        }
        _ = count;
    }

    private static bool IsAxisAlignedBox(Vector2[] p, out float left, out float right)
    {
        left = MathF.Min(MathF.Min(p[0].X, p[1].X), MathF.Min(p[2].X, p[3].X)); right = MathF.Max(MathF.Max(p[0].X, p[1].X), MathF.Max(p[2].X, p[3].X));
        const float e = .0001f;
        bool a = MathF.Abs(p[0].Y - p[1].Y) < e && MathF.Abs(p[1].X - p[2].X) < e && MathF.Abs(p[2].Y - p[3].Y) < e && MathF.Abs(p[3].X - p[0].X) < e;
        bool b = MathF.Abs(p[0].X - p[1].X) < e && MathF.Abs(p[1].Y - p[2].Y) < e && MathF.Abs(p[2].X - p[3].X) < e && MathF.Abs(p[3].Y - p[0].Y) < e;
        return a || b;
    }

    private const float Infinity = 1e6f, Straight = 1f, Diagonal = 1.4142f;

    private void InitialiseDistance()
    {
        for (int i = 0; i < rock.Length; i++)
        {
            insideDistance[i] = rock[i] == 1 ? Infinity : 0;
            outsideDistance[i] = rock[i] == 1 ? 0 : Infinity;
        }
    }

    private void DistanceRow()
    {
        int y = pass == 0 ? cursor : Height - 1 - cursor;
        int step = pass == 0 ? 1 : -1;
        int from = pass == 0 ? 0 : Width - 1;
        int previousRow = y - step;
        bool hasRow = (uint)previousRow < (uint)Height;
        float[] inside = insideDistance, outside = outsideDistance;
        int rowBase = y * Width, previousBase = previousRow * Width;
        for (int n = 0, x = from; n < Width; n++, x += step)
        {
            int at = rowBase + x;
            float i0 = inside[at], o0 = outside[at];
            int behind = x - step;
            bool hasBehind = (uint)behind < (uint)Width, hasAhead = (uint)(x + step) < (uint)Width;
            if (hasBehind)
            {
                float c = inside[rowBase + behind] + Straight; if (c < i0) i0 = c;
                c = outside[rowBase + behind] + Straight; if (c < o0) o0 = c;
            }
            if (hasRow)
            {
                int above = previousBase + x;
                float c = inside[above] + Straight; if (c < i0) i0 = c;
                c = outside[above] + Straight; if (c < o0) o0 = c;
                if (hasBehind) { c = inside[previousBase + behind] + Diagonal; if (c < i0) i0 = c; c = outside[previousBase + behind] + Diagonal; if (c < o0) o0 = c; }
                if (hasAhead) { c = inside[previousBase + x + step] + Diagonal; if (c < i0) i0 = c; c = outside[previousBase + x + step] + Diagonal; if (c < o0) o0 = c; }
            }
            inside[at] = i0; outside[at] = o0;
        }
        if (++cursor >= Height)
        {
            cursor = 0;
            if (++pass >= 2) { stage = Stage.Relief; cursor = 0; }
        }
    }

    private static uint Hash(uint value)
    {
        value ^= value >> 16; value *= 0x7feb352du; value ^= value >> 15; value *= 0x846ca68bu; value ^= value >> 16;
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float Lattice(int x, int y, uint salt) => (Hash((uint)(x * 73856093) ^ (uint)(y * 19349663) ^ seed ^ salt * 0x9e3779b9u) & 0xffffff) / (float)0x1000000;

    private float Value(float x, float y, uint salt)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
        float fx = x - ix, fy = y - iy;
        fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
        float a = Lattice(ix, iy, salt), b = Lattice(ix + 1, iy, salt), c = Lattice(ix, iy + 1, salt), d = Lattice(ix + 1, iy + 1, salt);
        return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
    }

    private float Fractal(float x, float y, int octaves, uint salt)
    {
        float sum = 0, amplitude = .5f, total = 0;
        for (int o = 0; o < octaves; o++)
        {
            sum += Value(x, y, salt + (uint)o) * amplitude; total += amplitude;
            x *= 2.03f; y *= 2.03f; amplitude *= .5f;
        }
        return sum / total;
    }

    private sealed class CoarseField
    {
        private readonly float[] values;
        private readonly int columns, rows;
        private readonly float step;
        internal CoarseField(VehicleReconRaster owner, int width, int height, float wavelength, int octaves, uint salt, float step)
        {
            this.step = step;
            columns = (int)(width / step) + 3; rows = (int)(height / step) + 3;
            values = new float[columns * rows];
            for (int j = 0; j < rows; j++)
                for (int i = 0; i < columns; i++)
                    values[j * columns + i] = owner.Fractal(i * step / wavelength, j * step / wavelength, octaves, salt);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float At(int x, int y)
        {
            float fx = x / step, fy = y / step;
            int ix = (int)fx, iy = (int)fy;
            fx -= ix; fy -= iy;
            int k = iy * columns + ix;
            float a = values[k], b = values[k + 1], c = values[k + columns], d = values[k + columns + 1];
            return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
        }
    }

    private void BuildFields()
    {
        massif = new CoarseField(this, Width, Height, 90f * scale, 4, 11, MathF.Max(2f, 6f * scale));
        crags = new CoarseField(this, Width, Height, 22f * scale, 3, 23, MathF.Max(2f, 2f * scale));
        hollows = new CoarseField(this, Width, Height, 14f * scale, 3, 31, MathF.Max(2f, 1.5f * scale));
        ripples = new CoarseField(this, Width, Height, 26f * scale, 3, 71, MathF.Max(2f, 2f * scale));
        strata = new CoarseField(this, Width, Height, 160f * scale, 3, 83, MathF.Max(2f, 8f * scale));
    }

    private void ReliefRow(int y)
    {
        for (int x = 0; x < Width; x++)
        {
            int at = y * Width + x;
            float surface;
            if (rock[at] == 1)
            {
                float inside = MathF.Min(insideDistance[at], 40f * scale);
                float plateau = 1 - MathF.Exp(-inside / (12f * scale));
                float hill = massif.At(x, y) - .5f;
                float crag = MathF.Abs(crags.At(x, y) - .5f) * 2;
                surface = .35f + .42f * plateau + .26f * hill * plateau + .12f * (1 - crag) * plateau;
            }
            else
            {
                float outside = MathF.Min(outsideDistance[at], 36f * scale);
                surface = .28f - .20f * outside / (36f * scale) + .018f * (hollows.At(x, y) - .5f);
            }
            height[at] = surface;
        }
    }

    private void PadHeights()
    {
        paddedWidth = Width + Pad * 2;
        padded = new float[paddedWidth * (Height + Pad * 2)];
        for (int y = -Pad; y < Height + Pad; y++)
        {
            int sy = Math.Clamp(y, 0, Height - 1) * Width, row = (y + Pad) * paddedWidth;
            for (int x = -Pad; x < Width + Pad; x++) padded[row + x + Pad] = height[sy + Math.Clamp(x, 0, Width - 1)];
        }
    }

    private static readonly Vector2 Light = Vector2.Normalize(new Vector2(-.78f, -.62f));

    private void ShadeRow(int y)
    {
        Vector2 light = Light;
        float[] h = padded;
        int pw = paddedWidth;
        float farFromRock = 58f * scale;
        for (int x = 0; x < Width; x++)
        {
            int at = y * Width + x;
            int p = (y + Pad) * pw + x + Pad;
            float left = h[p - 1], right = h[p + 1], up = h[p - pw], down = h[p + pw];
            Vector2 gradient = new((right - left) * 9f, (down - up) * 9f);
            float lambert = Math.Clamp(.5f + Vector2.Dot(gradient, -light) * 1.35f, .05f, 1.6f);
            float shadow = 1;
            float here = height[at];
            bool isRock = rock[at] == 1;
            if (isRock || outsideDistance[at] <= farFromRock)
                for (int s = 2; s <= 22; s += 2)
                {
                    float travelled = s * scale;
                    int sx = (int)(x - light.X * travelled), sy = (int)(y - light.Y * travelled);
                    float hs = h[(sy + Pad) * pw + sx + Pad];
                    float excess = hs - (here + travelled * .0105f);
                    if (excess > 0) { shadow = MathF.Min(shadow, 1 - MathF.Min(.78f, excess * 7.5f)); }
                }
            float grain = Fractal(x / (3.2f * scale), y / (3.2f * scale), 2, 47) - .5f;
            float cracks = 1f;
            if (isRock)
            {
                cracks = MathF.Pow(MathF.Abs(Fractal(x / (9f * scale), y / (9f * scale), 3, 61) - .5f) * 2, .6f);
                float rimLight = 1 - Math.Clamp(insideDistance[at] / (2.4f * scale), 0, 1);
                float strataLine = MathF.Sin((y / scale + strata.At(x, y) * 60f) * .55f) * .5f + .5f;
                float creviceDark = 1 - Math.Clamp(insideDistance[at] / (7f * scale), 0, 1);
                float luminance = lambert * (.42f + .58f * shadow) * (.44f + .5f * height[at]) + grain * .22f - .17f * (1 - cracks) - .05f * strataLine + rimLight * .34f - creviceDark * .05f;
                luminance = Math.Clamp(luminance, 0, 1);
                float shade = Math.Clamp(luminance * 1.15f, 0, 1);
                float r = MathHelper.Lerp(112, 214, shade), g = MathHelper.Lerp(84, 184, shade), bl = MathHelper.Lerp(54, 134, shade);
                float levels = height[at] * 26f;
                float slope = new Vector2(h[p + 1] - h[p - 1], h[p + pw] - h[p - pw]).Length() * 13f;
                float distanceToLine = MathF.Abs(levels - MathF.Floor(levels + .5f));
                float contour = 1 - Math.Clamp(distanceToLine / MathF.Max(.06f, slope * .55f), 0, 1);
                bool index = ((int)MathF.Floor(levels + .5f) % 5) == 0;
                float line = contour * (index ? .7f : .38f);
                r = MathHelper.Lerp(r, 84, line); g = MathHelper.Lerp(g, 58, line); bl = MathHelper.Lerp(bl, 34, line);
                float edge = 1 - Math.Clamp(insideDistance[at] / (1.9f * scale), 0, 1);
                r = MathHelper.Lerp(r, 58, edge * .85f); g = MathHelper.Lerp(g, 40, edge * .85f); bl = MathHelper.Lerp(bl, 26, edge * .85f);
                Pixels[at] = new Color((byte)Math.Clamp(r, 0, 255), (byte)Math.Clamp(g, 0, 255), (byte)Math.Clamp(bl, 0, 255), (byte)255);
            }
            else
            {
                float contact = 1 - Math.Clamp(outsideDistance[at] / (14f * scale), 0, 1);
                float tone = 1 + grain * .08f - contact * .13f * (1 - shadow * .4f);
                Pixels[at] = new Color((byte)Math.Clamp(232 * tone, 0, 255), (byte)Math.Clamp(221 * tone, 0, 255), (byte)Math.Clamp(192 * tone, 0, 255), (byte)255);
            }
        }
    }
}
