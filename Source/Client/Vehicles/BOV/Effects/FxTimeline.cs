using System;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class FxTimeline
{
    private struct Entry
    {
        internal FxEffect Effect;
        internal string Native;
        internal Vector2 Position, Velocity, GroundNormal;
        internal float Delay, Scale, Intensity, Angle;
        internal Item Muzzle;
        internal uint Seed;
        internal Vector2 Origin;
        internal byte Priority;
    }

    private static readonly Entry[] Entries = new Entry[768];
    private static int count;

    internal static void Schedule(FxEffect effect, Vector2 position, Vector2 velocity, float delay, float scale = 1, float intensity = 1,
        Vector2 groundNormal = default, float angle = float.NaN, Vector2? origin = null) =>
        Add(new Entry { Effect = effect, Position = position, Velocity = velocity, Delay = delay, Scale = scale, Intensity = intensity,
            GroundNormal = groundNormal, Angle = angle, Priority = FxCatalog.Get(effect).Priority,
            Origin = origin ?? VehicleFx.Particles?.Origin ?? new Vector2(float.NaN) });

    internal static void AtMuzzle(FxEffect effect, Item owner, float along, float speed, float lift, float delay, float scale = 1, float intensity = 1) =>
        Add(new Entry { Effect = effect, Position = new Vector2(along, 0), Velocity = new Vector2(speed, lift), Delay = delay, Scale = scale,
            Intensity = intensity, Muzzle = owner, Angle = float.NaN, Priority = FxCatalog.Get(effect).Priority, Origin = new Vector2(float.NaN) });

    internal static void Native(string prefab, Vector2 position, Vector2 velocity, float delay) =>
        Add(new Entry { Effect = FxEffect.Count, Native = prefab, Position = position, Velocity = velocity, Delay = delay, Origin = new Vector2(float.NaN) });

    private static void Add(in Entry entry)
    {
        if (!float.IsFinite(entry.Delay) || entry.Delay < 0 || entry.Delay > 12 || !float.IsFinite(entry.Position.X) ||
            !float.IsFinite(entry.Position.Y) || !float.IsFinite(entry.Velocity.X) || !float.IsFinite(entry.Velocity.Y)) return;
        int slot = count < Entries.Length ? count++ : -1;
        if (slot < 0)
            for (int i = 0; i < Entries.Length; i++)
                if (Entries[i].Priority < entry.Priority && (slot < 0 || Entries[i].Priority < Entries[slot].Priority)) slot = i;
        if (slot < 0) return;
        Entries[slot] = entry;
        Entries[slot].Seed = VehicleFx.Particles?.NextSeed() ?? 0;
    }

    internal static void Update(float deltaTime)
    {
        if (!float.IsFinite(deltaTime) || deltaTime <= 0) return;
        for (int i = 0; i < count;)
        {
            ref Entry entry = ref Entries[i];
            entry.Delay -= deltaTime;
            if (entry.Delay > 0) { i++; continue; }
            Fire(in entry);
            Entries[i] = Entries[--count];
            Entries[count] = default;
        }
    }

    private static void Fire(in Entry entry)
    {
        if (entry.Muzzle is { Removed: true }) return;
        Vector2 position = entry.Position, velocity = entry.Velocity;
        if (entry.Muzzle != null)
        {
            if (!CannonBlastEffect.MuzzleFrame(entry.Muzzle, out Vector2 muzzle, out Vector2 bore, out Vector2 carried)) return;
            position = muzzle + bore * entry.Position.X;
            velocity = carried + bore * entry.Velocity.X + Vector2.UnitY * entry.Velocity.Y;
        }
        using var scope = VehicleFx.Event(entry.Seed, entry.Muzzle != null ? new Vector2(float.NaN) : entry.Origin);
        if (entry.Effect == FxEffect.Count) VehicleFx.Native(entry.Native, position, velocity, MathF.Atan2(velocity.Y, velocity.X), .4f);
        else VehicleFx.Spawn(entry.Effect, position, velocity, float.IsFinite(entry.Angle) ? entry.Angle : MathF.Atan2(velocity.Y, velocity.X),
            entry.Scale, entry.Intensity, entry.GroundNormal);
    }

    internal static void Reset()
    {
        Array.Clear(Entries, 0, count);
        count = 0;
    }
}
