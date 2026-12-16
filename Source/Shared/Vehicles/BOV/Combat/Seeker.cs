using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal enum SeekerCue : byte { None, Heat, Laser, Radar }

internal enum LockPhase : byte { Searching, Locking, Locked, Lost }

internal interface ISeekerVisibility
{
    bool Visible(uint handle,ulong generation,Vector2 from,Vector2 point);
}

internal readonly struct SmokeCloud
{
    internal readonly Vector2 Centre;
    internal readonly float Radius;
    internal SmokeCloud(Vector2 centre, float radius) { Centre = centre; Radius = radius; }
}

internal readonly struct SeekerSpec
{
    internal readonly SeekerCue Cue;
    internal readonly ushort LaserCode;
    internal readonly float ConeRadians, RangeMetres, LockSeconds, HoldSeconds, DecoyChance, DecoyRadius, SmokeTolerance;

    internal SeekerSpec(SeekerCue cue, float coneRadians, float rangeMetres, float lockSeconds, float holdSeconds, float decoyChance, float decoyRadius, float smokeTolerance, ushort laserCode = 0)
    {
        Cue = cue; ConeRadians = MathF.Max(.01f, coneRadians); RangeMetres = MathF.Max(1f, rangeMetres); LockSeconds = MathF.Max(0f, lockSeconds);
        HoldSeconds = MathF.Max(0f, holdSeconds); DecoyChance = Math.Clamp(decoyChance, 0f, 1f); DecoyRadius = MathF.Max(0f, decoyRadius);
        SmokeTolerance = MathF.Max(0f, smokeTolerance);
        LaserCode = laserCode;
    }

    internal DecoyKind Distraction => Cue == SeekerCue.Radar ? DecoyKind.Chaff : DecoyKind.Flare;
    internal bool Distractible => Cue is SeekerCue.Heat or SeekerCue.Radar;
}

internal struct SeekerState
{
    internal LockPhase Phase;
    internal float Progress, Unseen;
    internal uint Target, Seed;
    internal ushort Exclude;
    internal ulong TargetGeneration;
    internal bool OnDecoy;
    internal Vector2 Aim, AimVelocity;

    internal static SeekerState Cued(uint target, Vector2 aim, uint seed, ulong generation = 0, ushort exclude = 0) =>
        new() { Target = target, Aim = aim, Seed = seed, TargetGeneration = generation, Exclude = exclude };
}

internal static class Seekers
{
    internal static float SmokeChord(Vector2 from, Vector2 to, ReadOnlySpan<SmokeCloud> clouds)
    {
        float chord = 0f;
        for (int i = 0; i < clouds.Length; i++) chord += CombatPhysics.CircleChord(from, to, clouds[i].Centre, clouds[i].Radius);
        return chord;
    }

    internal static float Roll(uint seed, uint id)
    {
        uint x = seed * 0x9E3779B1u ^ id * 0x85EBCA77u;
        x ^= x >> 16; x *= 0x7FEB352Du; x ^= x >> 15; x *= 0x846CA68Bu; x ^= x >> 16;
        return (x >> 8) * (1f / 16777216f);
    }

    internal static bool Visible(in SeekerSpec spec, Vector2 seeker, Vector2 heading, Vector2 point, ReadOnlySpan<SmokeCloud> clouds)
    {
        Vector2 line = point - seeker;
        float range = line.Length();
        if (!(range > 1e-3f) || range > spec.RangeMetres) return false;
        if (heading.LengthSquared() > 1e-6f && Vector2.Dot(line / range, Vector2.Normalize(heading)) < MathF.Cos(spec.ConeRadians)) return false;
        return SmokeChord(seeker, point, clouds) <= spec.SmokeTolerance;
    }

    private static bool Matches(in SeekerSpec spec, in TargetSignature s) => spec.Cue switch
    {
        SeekerCue.Laser => spec.LaserCode != 0 && s.Kind == SignatureKind.LaserSpot && s.LaserCode == spec.LaserCode,
        SeekerCue.None => false,
        _ => TargetAcquisition.Targetable(s.Kind)
    };

    internal static int Acquire(in SeekerSpec spec, SignatureField field, Vector2 seeker, Vector2 heading,
        ReadOnlySpan<SmokeCloud> clouds, ushort exclude, ISeekerVisibility visibility = null)
    {
        ReadOnlySpan<int> candidates = field.Query(seeker, spec.RangeMetres);
        int best = -1;
        float distance = float.PositiveInfinity;
        for (int i = 0; i < candidates.Length; i++)
        {
            ref readonly TargetSignature candidate = ref field[candidates[i]];
            if (candidate.Handle == 0 || spec.Cue != SeekerCue.Laser && exclude != 0 && candidate.Entity == exclude ||
                !Matches(in spec, in candidate) || !Visible(in spec, seeker, heading, candidate.Position, clouds) ||
                visibility != null && !visibility.Visible(candidate.Handle, candidate.Generation, seeker, candidate.Position)) continue;
            float next = Vector2.DistanceSquared(seeker, candidate.Position);
            if (next < distance || next == distance && best >= 0 && candidate.Handle < field[best].Handle)
            { best = candidates[i]; distance = next; }
        }
        return best;
    }

    internal static void Update(in SeekerSpec spec, ref SeekerState state, Vector2 seeker, Vector2 heading, SignatureField field, ReadOnlySpan<Decoy> decoys,
        ReadOnlySpan<SmokeCloud> clouds, float dt, ISeekerVisibility visibility = null)
    {
        if (spec.Cue == SeekerCue.None || !(dt > 0f) || !float.IsFinite(dt)) return;
        if(state.Target==0 || state.Phase==LockPhase.Lost)
        {
            int best = Acquire(in spec, field, seeker, heading, clouds, state.Exclude, visibility);
            if(best>=0)
            {
                ref readonly TargetSignature target=ref field[best];
                state.Target=target.Handle;state.TargetGeneration=target.Generation;state.Aim=target.Position;state.AimVelocity=target.Velocity;
                state.Phase=LockPhase.Searching;state.Progress=state.Unseen=0;state.OnDecoy=false;
            }
        }
        bool seen = false;
        if (state.OnDecoy)
        {
            for (int i = 0; i < decoys.Length; i++)
            {
                if (!decoys[i].Active || decoys[i].Id != state.Target) continue;
                state.Aim = decoys[i].Position; state.AimVelocity = decoys[i].Velocity;
                seen = DecoyField.Spec(decoys[i].Kind).Effectiveness(decoys[i].Age) > 0f && Visible(in spec, seeker, heading, state.Aim, clouds) &&
                    (visibility==null || visibility.Visible(state.Target,0,seeker,state.Aim));
                break;
            }
        }
        else
        {
            int index = state.Target != 0 ? field.Find(state.Target) : -1;
            if (index >= 0 && Matches(in spec, in field[index]))
            {
                ref readonly TargetSignature s = ref field[index];
                if (state.TargetGeneration == 0) state.TargetGeneration = s.Generation;
                if (state.TargetGeneration == s.Generation && Visible(in spec, seeker, heading, s.Position, clouds) &&
                    (visibility==null || visibility.Visible(s.Handle,s.Generation,seeker,s.Position)))
                { seen = true; state.Aim = s.Position; state.AimVelocity = s.Velocity; }
            }
        }
        if (seen && !state.OnDecoy && spec.Distractible) Distract(in spec, ref state, seeker, heading, decoys, clouds,visibility);
        if (seen)
        {
            state.Unseen = 0f;
            if (state.Phase is LockPhase.Searching or LockPhase.Lost) state.Phase = LockPhase.Locking;
            state.Progress = spec.LockSeconds > 0f ? MathF.Min(1f, state.Progress + dt / spec.LockSeconds) : 1f;
            if (state.Progress >= 1f) state.Phase = LockPhase.Locked;
            return;
        }
        state.Unseen += dt;
        state.Aim += state.AimVelocity * dt;
        if (state.Phase == LockPhase.Locking) { state.Progress = 0f; state.Phase = LockPhase.Searching; }
        else if (state.Phase == LockPhase.Locked && state.Unseen > spec.HoldSeconds) { state.Phase = LockPhase.Lost; state.Progress = 0f; }
    }

    private static void Distract(in SeekerSpec spec, ref SeekerState state, Vector2 seeker, Vector2 heading, ReadOnlySpan<Decoy> decoys, ReadOnlySpan<SmokeCloud> clouds,ISeekerVisibility visibility)
    {
        float radius2 = spec.DecoyRadius * spec.DecoyRadius;
        int best = -1;
        float bestDistance = float.PositiveInfinity;
        for (int i = 0; i < decoys.Length; i++)
        {
            ref readonly Decoy d = ref decoys[i];
            if (!d.Active || d.Id == 0 || d.Kind != spec.Distraction) continue;
            float distance = Vector2.DistanceSquared(d.Position, state.Aim);
            if (distance > radius2 || !Visible(in spec, seeker, heading, d.Position, clouds) ||
                visibility!=null && !visibility.Visible(d.Id,0,seeker,d.Position)) continue;
            float chance = spec.DecoyChance * DecoyField.Spec(d.Kind).Effectiveness(d.Age);
            if (Roll(state.Seed, d.Id) >= chance) continue;
            if (distance > bestDistance || distance == bestDistance && best >= 0 && d.Id >= decoys[best].Id) continue;
            best = i; bestDistance = distance;
        }
        if (best >= 0)
        {
            ref readonly Decoy d = ref decoys[best];
            state.Target = d.Id; state.OnDecoy = true; state.Aim = d.Position; state.AimVelocity = d.Velocity;
        }
    }
}
