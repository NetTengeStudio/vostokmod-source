using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal struct SmokeVolume
{
    internal uint Id;
    internal Vector2 Center;
    internal double Created;
    internal float Radius, Duration;
    internal ushort Owner;
    internal bool Active;
}

internal sealed class SmokeVolumeField
{
    private SmokeVolume[] clouds = new SmokeVolume[64];
    private int count;
    private uint sequence;
    private readonly HashSet<uint> identities = new();
    internal ulong Revision { get; private set; }
    internal ReadOnlySpan<SmokeVolume> All => clouds.AsSpan(0, count);

    internal bool Add(in SmokeVolume cloud)
    {
        if (!cloud.Active || !double.IsFinite(cloud.Created) || !float.IsFinite(cloud.Center.X) || !float.IsFinite(cloud.Center.Y) ||
            !float.IsFinite(cloud.Radius) || cloud.Radius <= 0f || !float.IsFinite(cloud.Duration) || cloud.Duration <= 0f) return false;
        SmokeVolume value = cloud;
        if (value.Id != 0)
        {
            if (!identities.Add(value.Id)) return false;
            if (unchecked((int)(value.Id - sequence)) > 0) sequence = value.Id;
        }
        else
        {
            do { value.Id = unchecked(++sequence); } while (value.Id == 0 || !identities.Add(value.Id));
        }
        if (count == clouds.Length) Array.Resize(ref clouds, checked(clouds.Length * 2));
        clouds[count++] = value; Revision++;
        return true;
    }

    internal void Prune(double now)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            if (clouds[i].Active && now - clouds[i].Created < clouds[i].Duration) continue;
            identities.Remove(clouds[i].Id);
            clouds[i] = clouds[--count];
            clouds[count] = default; Revision++;
        }
    }

    internal void Replace(ReadOnlySpan<SmokeVolume> snapshot, double timeOrigin = 0)
    {
        if (snapshot.Length > clouds.Length) Array.Resize(ref clouds, Math.Max(snapshot.Length, checked(clouds.Length * 2)));
        identities.Clear();
        for (int i = 0; i < snapshot.Length; i++) identities.Add(snapshot[i].Id);
        snapshot.CopyTo(clouds);
        for (int i = 0; i < snapshot.Length; i++) clouds[i].Created += timeOrigin;
        if (snapshot.Length < count) Array.Clear(clouds, snapshot.Length, count - snapshot.Length);
        count = snapshot.Length; Revision++;
    }

    internal void Clear() { if (count == 0) return; Array.Clear(clouds, 0, count); count = 0; identities.Clear(); Revision++; }
}
