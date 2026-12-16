using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal struct SurfaceFingerprint
{
    private const ulong Basis = 14695981039346656037UL;
    private ulong surface, shadow;

    public SurfaceFingerprint() { surface = shadow = Basis; }

    internal void Add(ulong identity, in Matrix world, float fade, bool casts, ReadOnlySpan<Vector4> poses)
    {
        ulong geometry = Mix(Basis, identity);
        geometry = Mix(geometry, Bits(world.M11, world.M12)); geometry = Mix(geometry, Bits(world.M21, world.M22));
        geometry = Mix(geometry, Bits(world.M31, world.M32)); geometry = Mix(geometry, Bits(world.M41, world.M42));
        geometry = Mix(geometry, Bits(world.M43, world.M13)); geometry = Mix(geometry, Bits(world.M23, world.M33));
        for (int i = 0; i < poses.Length; i++)
        {
            geometry = Mix(geometry, Bits(poses[i].X, poses[i].Y));
            geometry = Mix(geometry, Bits(poses[i].Z, poses[i].W));
        }
        surface = Mix(Mix(surface, geometry), BitConverter.SingleToUInt32Bits(fade));
        if (casts) shadow = Mix(shadow, geometry);
    }

    internal ulong Finish(Vector3 lightDirection, int quality, ulong decalRevision, ulong moduleRevision, out ulong shape)
    {
        ulong value = Mix(shadow, Bits(lightDirection.X, lightDirection.Y));
        value = Mix(value, Bits(lightDirection.Z, quality));
        value = Mix(Mix(value, decalRevision), moduleRevision);
        shape = value == 0 ? 1 : value;
        value = Mix(surface, shape);
        return value == 0 ? 1 : value;
    }

    private static ulong Bits(float a, float b) => (ulong)BitConverter.SingleToUInt32Bits(a) << 32 | BitConverter.SingleToUInt32Bits(b);
    private static ulong Mix(ulong h, ulong value) => (h ^ value) * 1099511628211UL;
}
