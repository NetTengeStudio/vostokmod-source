using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class FxNoise
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Hash(uint value)
    {
        unchecked
        {
            value ^= value >> 16; value *= 0x7feb352d;
            value ^= value >> 15; value *= 0x846ca68b;
            return value ^ value >> 16;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Unit(uint seed) => (Hash(seed) & 0xffffff) * (1f / 16777215f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Signed(uint seed) => Unit(seed) * 2 - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Lattice(int x, int y) => Unit(unchecked((uint)x * 0x8da6b343u ^ (uint)y * 0xd8163841u));

    internal static float Value(float x, float y)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
        float fx = x - ix, fy = y - iy;
        float u = fx * fx * (3 - 2 * fx), v = fy * fy * (3 - 2 * fy);
        float a = Lattice(ix, iy), b = Lattice(ix + 1, iy), c = Lattice(ix, iy + 1), d = Lattice(ix + 1, iy + 1);
        return a + (b - a) * u + (c - a) * v + (a - b - c + d) * u * v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector2 Curl(float x, float y)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
        float fx = x - ix, fy = y - iy;
        float u = fx * fx * (3 - 2 * fx), v = fy * fy * (3 - 2 * fy);
        float du = 6 * fx * (1 - fx), dv = 6 * fy * (1 - fy);
        float a = Lattice(ix, iy), b = Lattice(ix + 1, iy), c = Lattice(ix, iy + 1), d = Lattice(ix + 1, iy + 1);
        float k = a - b - c + d;
        return new Vector2(dv * (c - a + k * u), -du * (b - a + k * v));
    }
}
