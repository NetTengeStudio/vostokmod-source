using System;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Combat;

internal enum DecoyKind : byte { Flare, Chaff }

internal readonly struct DecoySpec
{
    internal readonly DecoyKind Kind;
    internal readonly float PeakIntensity, RiseSeconds, BurnSeconds, DragSeconds, EjectSpeed, ColourRatio, PeakCrossSection, BloomSeconds, LifeSeconds, FallSpeed;

    internal DecoySpec(DecoyKind kind, float peakIntensity, float riseSeconds, float burnSeconds, float dragSeconds, float ejectSpeed, float colourRatio,
        float peakCrossSection, float bloomSeconds, float lifeSeconds, float fallSpeed)
    {
        Kind = kind; PeakIntensity = peakIntensity; RiseSeconds = riseSeconds; BurnSeconds = burnSeconds; DragSeconds = dragSeconds; EjectSpeed = ejectSpeed;
        ColourRatio = colourRatio; PeakCrossSection = peakCrossSection; BloomSeconds = bloomSeconds; LifeSeconds = lifeSeconds; FallSpeed = fallSpeed;
    }

    internal static readonly DecoySpec Flare26 = new(DecoyKind.Flare, 12000f, .12f, 4.5f, .45f, 30f, 2.6f, 0f, 0f, 4.5f, 0f);
    internal static readonly DecoySpec Chaff26 = new(DecoyKind.Chaff, 0f, 0f, 0f, .25f, 25f, 0f, 60f, .35f, 40f, 1.2f);

    internal float Effectiveness(float age) => Kind == DecoyKind.Flare
        ? Intensity(age) / PeakIntensity : CrossSection(age) / PeakCrossSection;

    internal float Intensity(float age)
    {
        if (Kind != DecoyKind.Flare || age < 0f || age > BurnSeconds) return 0f;
        float rise = Math.Clamp(age / MathF.Max(1e-3f, RiseSeconds), 0f, 1f);
        float tail = Math.Clamp((BurnSeconds - age) / (.35f * BurnSeconds), 0f, 1f);
        return PeakIntensity * rise * MathF.Sqrt(tail);
    }

    internal float CrossSection(float age)
    {
        if (Kind != DecoyKind.Chaff || age < 0f || age > LifeSeconds) return 0f;
        float bloom = 1f - MathF.Exp(-age / MathF.Max(1e-3f, BloomSeconds));
        float disperse = MathF.Exp(-age / (.5f * LifeSeconds));
        return PeakCrossSection * bloom * disperse;
    }
}

internal struct Decoy
{
    internal uint Id;
    internal ushort Owner;
    internal DecoyKind Kind;
    internal Vector2 Position, Velocity;
    internal float Age;
    internal bool Active;
}

internal sealed class DecoyField
{
    internal const int InitialCapacity = 256;
    private Decoy[] decoys = new Decoy[InitialCapacity];
    private int count;
    private uint sequence;
    private readonly System.Collections.Generic.Dictionary<uint, int> identities = new();
    private readonly System.Collections.Generic.HashSet<uint> incoming = new();

    internal ReadOnlySpan<Decoy> All => decoys.AsSpan(0, count);

    internal static DecoySpec Spec(DecoyKind kind) => kind == DecoyKind.Flare ? DecoySpec.Flare26 : DecoySpec.Chaff26;

    internal uint Launch(DecoyKind kind, ushort owner, Vector2 position, Vector2 velocity, float age = 0f, uint id = 0)
    {
        if (kind is not (DecoyKind.Flare or DecoyKind.Chaff)) return 0;
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y)) return 0;
        if (!float.IsFinite(age) || age < 0f || age >= MathF.Max(Spec(kind).BurnSeconds, Spec(kind).LifeSeconds)) return 0;
        if (id != 0 && identities.TryGetValue(id, out int existing)) return decoys[existing].Id;
        if (id == 0)
        {
            do { id = unchecked(++sequence); } while (id == 0 || identities.ContainsKey(id));
        }
        else if (unchecked((int)(id - sequence)) > 0) sequence = id;
        if (count == decoys.Length) Array.Resize(ref decoys, checked(decoys.Length * 2));
        int slot = count++;
        identities.Add(id, slot);
        decoys[slot] = new Decoy { Id = id, Owner = owner, Kind = kind, Position = position, Velocity = velocity, Active = true };
        if (age > 0f) Advance(ref decoys[slot], age, Vector2.Zero);
        return id;
    }

    internal void Step(float dt, Vector2 wind)
    {
        if (!(dt > 0f) || !float.IsFinite(dt) || !float.IsFinite(wind.X) || !float.IsFinite(wind.Y)) return;
        for (int i = count - 1; i >= 0; i--)
        {
            Advance(ref decoys[i], dt, wind);
            if (decoys[i].Active) continue;
            identities.Remove(decoys[i].Id);
            int last = --count;
            if (i != last) { decoys[i] = decoys[last]; identities[decoys[i].Id] = i; }
            decoys[last] = default;
        }
    }

    private static void Advance(ref Decoy decoy, float dt, Vector2 wind)
    {
        DecoySpec spec = Spec(decoy.Kind);
        decoy.Age += dt;
        if (decoy.Age >= MathF.Max(spec.BurnSeconds, spec.LifeSeconds)) { decoy.Active = false; return; }
        double ratio = dt / (double)spec.DragSeconds;
        double follow = ratio < .001 ? ratio * (1 - ratio * (.5 - ratio / 6)) : 1 - Math.Exp(-ratio);
        double integral = spec.DragSeconds * follow;
        Vector2 air = decoy.Kind == DecoyKind.Chaff ? wind - new Vector2(0f, VehicleWorldScale.FlightSpeed(spec.FallSpeed)) : wind;
        Vector2 acceleration = decoy.Kind == DecoyKind.Flare ? new Vector2(0f, -9.81f) : Vector2.Zero;
        Vector2 relative = decoy.Velocity - air;
        decoy.Position += air * dt + relative * (float)integral + acceleration * (float)(spec.DragSeconds * (dt - integral));
        decoy.Velocity += (air - decoy.Velocity + acceleration * spec.DragSeconds) * (float)follow;
    }

    internal bool Replace(ReadOnlySpan<Decoy> snapshot, float elapsed, Vector2 wind)
    {
        if (!float.IsFinite(elapsed) || elapsed < 0f || !float.IsFinite(wind.X) || !float.IsFinite(wind.Y)) return false;
        incoming.Clear();
        for (int i = 0; i < snapshot.Length; i++)
        {
            ref readonly Decoy d = ref snapshot[i];
            if (!d.Active || d.Id == 0 || d.Kind is not (DecoyKind.Flare or DecoyKind.Chaff) || !incoming.Add(d.Id) ||
                !float.IsFinite(d.Position.X) || !float.IsFinite(d.Position.Y) || !float.IsFinite(d.Velocity.X) || !float.IsFinite(d.Velocity.Y) ||
                !float.IsFinite(d.Age) || d.Age < 0f || d.Age >= Spec(d.Kind).LifeSeconds) return false;
        }
        Clear();
        if (snapshot.Length > decoys.Length) Array.Resize(ref decoys, Math.Max(snapshot.Length, checked(decoys.Length * 2)));
        snapshot.CopyTo(decoys); count = snapshot.Length;
        for (int i = 0; i < count; i++) identities.Add(decoys[i].Id, i);
        Step(elapsed, wind);
        return true;
    }

    internal void Clear() { Array.Clear(decoys, 0, count); identities.Clear(); incoming.Clear(); count = 0; }

    internal int ActiveCount => count;
}
