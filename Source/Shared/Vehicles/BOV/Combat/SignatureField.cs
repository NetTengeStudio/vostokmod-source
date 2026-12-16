using System;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal enum SignatureKind : byte { GroundVehicle, Rotorcraft, Infantry, Missile, Rocket, Flare, Chaff, LaserSpot, Structure, Emitter }

[Flags]
internal enum EmitterFlags : byte { None = 0, RadarSearch = 1, RadarTrack = 2, RadarGuidance = 4, LaserRange = 8, LaserDesignate = 16, LaserBeam = 32, Motor = 64 }

internal struct TargetSignature
{
    internal uint Handle, EmitterTarget;
    internal ulong Generation;
    internal ushort Entity;
    internal ushort LaserCode;
    internal SignatureKind Kind;
    internal byte Side;
    internal EmitterFlags Emitters;
    internal Vector2 Position, Velocity;
    internal float SizeMetres, Contrast, Ultraviolet, CrossSection, EmitterBearing, EmitterBeam, EmitterReach;
}

internal sealed class SignatureField
{
    internal const float CellMetres = 40f;
    private const int Buckets = 1024;
    private TargetSignature[] items = new TargetSignature[64];
    private int[] next = new int[64];
    private readonly int[] heads = new int[Buckets];
    private int count;
    private int[] candidates = Array.Empty<int>();
    private readonly Dictionary<uint, int> handles = new();

    internal int Count => count;
    internal float MaximumEmitterReach { get; private set; }
    internal float MaximumVehicleSize { get; private set; }
    internal ref readonly TargetSignature this[int index]
    {
        get
        {
            if ((uint)index >= (uint)count) throw new ArgumentOutOfRangeException(nameof(index));
            return ref items[index];
        }
    }

    internal void Clear()
    {
        count = 0;
        MaximumEmitterReach = 0f;
        MaximumVehicleSize = 0f;
        handles.Clear();
        Array.Fill(heads, -1);
    }

    internal SignatureField() => Clear();

    internal int Add(in TargetSignature signature)
    {
        if (!float.IsFinite(signature.Position.X) || !float.IsFinite(signature.Position.Y)) return -1;
        if (count == items.Length)
        {
            Array.Resize(ref items, items.Length * 2);
            Array.Resize(ref next, next.Length * 2);
        }
        if (signature.Handle != 0 && handles.ContainsKey(signature.Handle)) return -1;
        int index = count++;
        if (signature.Handle != 0) handles.Add(signature.Handle, index);
        items[index] = signature;
        if (signature.Kind is SignatureKind.GroundVehicle or SignatureKind.Rotorcraft && signature.SizeMetres > MaximumVehicleSize) MaximumVehicleSize = signature.SizeMetres;
        if (signature.Emitters != EmitterFlags.None && signature.EmitterReach > MaximumEmitterReach) MaximumEmitterReach = signature.EmitterReach;
        int bucket = Bucket(Cell(signature.Position.X), Cell(signature.Position.Y));
        next[index] = heads[bucket];
        heads[bucket] = index;
        return index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Cell(float metres) => (int)MathF.Floor(metres / CellMetres);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Bucket(int x, int y) => (int)((uint)(x * 73856093 ^ y * 19349663) & (Buckets - 1));

    internal ReadOnlySpan<int> Query(Vector2 centre, float radius)
    {
        if (!float.IsFinite(centre.X) || !float.IsFinite(centre.Y) || !float.IsFinite(radius) || radius < 0f) return default;
        if (candidates.Length < count) Array.Resize(ref candidates, items.Length);
        int written = WriteQuery(centre, radius, candidates);
        return candidates.AsSpan(0, written);
    }

    private int WriteQuery(Vector2 centre, float radius, Span<int> found)
    {
        int written = 0;
        double left = Math.Floor(((double)centre.X - radius) / CellMetres), right = Math.Floor(((double)centre.X + radius) / CellMetres);
        double bottom = Math.Floor(((double)centre.Y - radius) / CellMetres), top = Math.Floor(((double)centre.Y + radius) / CellMetres);
        if ((right - left + 1) * (top - bottom + 1) > Buckets || left <= int.MinValue || right >= int.MaxValue || bottom <= int.MinValue || top >= int.MaxValue)
            return QueryAll(centre, radius, found);
        int x0 = (int)left, x1 = (int)right, y0 = (int)bottom, y1 = (int)top;
        float r2 = radius * radius;
        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        {
            for (int i = heads[Bucket(x, y)]; i >= 0; i = next[i])
            {
                ref readonly TargetSignature s = ref items[i];
                if (Cell(s.Position.X) != x || Cell(s.Position.Y) != y || Vector2.DistanceSquared(s.Position, centre) > r2) continue;
                found[written++] = i;
            }
        }
        return written;
    }

    private int QueryAll(Vector2 centre, float radius, Span<int> found)
    {
        int written = 0;
        double r2 = (double)radius * radius;
        for (int i = 0; i < count; i++)
        {
            double x = (double)items[i].Position.X - centre.X, y = (double)items[i].Position.Y - centre.Y;
            if (x * x + y * y <= r2) found[written++] = i;
        }
        return written;
    }

    internal int Find(uint handle) => handles.TryGetValue(handle, out int index) ? index : -1;
}
