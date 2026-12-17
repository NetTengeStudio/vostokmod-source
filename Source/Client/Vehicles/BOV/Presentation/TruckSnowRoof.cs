using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal sealed class TruckSnowRoof
{
    const int Width = 384, Depth = 160;
    private readonly float[] height = new float[Width * Depth];
    private readonly float originX, originZ, scaleX, scaleZ;

    internal TruckSnowRoof(Vector3 min, Vector3 max)
    {
        originX = min.X; originZ = min.Z;
        scaleX = (Width - 1) / MathF.Max(max.X - originX, .01f);
        scaleZ = (Depth - 1) / MathF.Max(max.Z - originZ, .01f);
        Array.Fill(height, float.NegativeInfinity);
    }

    private Vector3 Grid(Vector3 p) => new((p.X - originX) * scaleX, p.Y, (p.Z - originZ) * scaleZ);

    internal void Cover(Vector3 p, Vector3 q, Vector3 r)
    {
        Vector3 a = Grid(p), b = Grid(q), c = Grid(r);
        Vector3 u = b - a, v = c - a;
        float area = u.X * v.Z - u.Z * v.X;
        if (MathF.Abs(area) < 1e-5f) return;
        int x0 = Math.Max(0, (int)MathF.Ceiling(MathF.Min(a.X, MathF.Min(b.X, c.X))));
        int z0 = Math.Max(0, (int)MathF.Ceiling(MathF.Min(a.Z, MathF.Min(b.Z, c.Z))));
        int x1 = Math.Min(Width - 1, (int)MathF.Max(a.X, MathF.Max(b.X, c.X)));
        int z1 = Math.Min(Depth - 1, (int)MathF.Max(a.Z, MathF.Max(b.Z, c.Z)));
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                float s = ((x - a.X) * v.Z - (z - a.Z) * v.X) / area;
                float t = ((z - a.Z) * u.X - (x - a.X) * u.Z) / area;
                if (s < -.0001f || t < -.0001f || s + t > 1.0001f) continue;
                int at = z * Width + x;
                height[at] = MathF.Max(height[at], a.Y + u.Y * s + v.Y * t);
            }
    }

    internal static bool Receives(string texture, float alpha) =>
        alpha >= .99f && texture is "trucks_c4310__d.png" or "trucks_kraz_utility__d.png";

    private static float Open(float h, float y)
    {
        float gap = h - y;
        return gap < -.04f ? 0 : Math.Clamp((.065f - gap) / .046f, 0f, 1f);
    }

    private float EdgeDrop(int x, int z, float y, int dx, int dz, float tolerance)
    {
        if (x < dx || x >= Width - dx || z < dz || z >= Depth - dz) return 1f;
        int i = z * Width + x;
        int row = dz * Width;
        float bed = MathF.Min(MathF.Min(height[i - dx], height[i + dx]), MathF.Min(height[i - row], height[i + row]));
        return Math.Clamp((y - bed - tolerance) * 12f, 0f, 1f);
    }

    internal float Encode(Vector3 vertex)
    {
        Vector3 p = Grid(vertex);
        int x = Math.Clamp((int)p.X, 0, Width - 2), z = Math.Clamp((int)p.Z, 0, Depth - 2);
        int i = z * Width + x;
        float a = Open(height[i], p.Y), b = Open(height[i + 1], p.Y);
        float c = Open(height[i + Width], p.Y), d = Open(height[i + Width + 1], p.Y);
        float u = Math.Clamp(p.X - x, 0f, 1f), v = Math.Clamp(p.Z - z, 0f, 1f);
        float coverage = MathHelper.Lerp(MathHelper.Lerp(a, b, u), MathHelper.Lerp(c, d, u), v);
        if (coverage <= 0f) return -1f;
        int cx = (int)MathF.Round(p.X), cz = (int)MathF.Round(p.Z);
        float falloff = .46f * EdgeDrop(cx, cz, p.Y, 3, 3, .11f) + .36f * EdgeDrop(cx, cz, p.Y, 6, 7, .19f);
        return -1f - Math.Clamp(coverage * 1.7f, 0f, 1f) * (1f - falloff);
    }
}
