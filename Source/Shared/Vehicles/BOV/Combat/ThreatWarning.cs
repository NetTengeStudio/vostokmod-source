using System;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal sealed class WarningSpec
{
    internal readonly string Name;
    internal readonly bool Radar, Laser, Missile;
    internal readonly float RadarSensitivity, LaserRange, MissileRange, MissileWarningSeconds, HoldSeconds;

    internal WarningSpec(XElement e)
    {
        Name = (string)e.Attribute("name") ?? "";
        Radar = (bool?)e.Attribute("radar") ?? false;
        Laser = (bool?)e.Attribute("laser") ?? false;
        Missile = (bool?)e.Attribute("missile") ?? false;
        RadarSensitivity = VehicleModelData.Number(e, "radarSensitivity", .1f, 10f);
        LaserRange = VehicleModelData.Number(e, "laserRangeMetres", 0f, 30000f);
        MissileRange = VehicleModelData.Number(e, "missileRangeMetres", 0f, 30000f);
        MissileWarningSeconds = VehicleModelData.Number(e, "missileWarningSeconds", .5f, 30f);
        HoldSeconds = VehicleModelData.Number(e, "holdSeconds", .1f, 10f);
    }

    internal WarningSpec(bool radar, bool laser, bool missile, float radarSensitivity, float laserRange, float missileRange, float missileWarningSeconds, float holdSeconds)
    {
        Name = ""; Radar = radar; Laser = laser; Missile = missile; RadarSensitivity = radarSensitivity; LaserRange = laserRange;
        MissileRange = missileRange; MissileWarningSeconds = missileWarningSeconds; HoldSeconds = holdSeconds;
    }
}

internal enum ThreatKind : byte { RadarSearch, RadarTrack, RadarGuidance, LaserRange, LaserDesignate, LaserBeam, MissileLaunch, MissileApproach }

internal struct Threat
{
    internal uint Source;
    internal ulong Generation;
    internal ThreatKind Kind;
    internal float Bearing, Strength, Age, TimeToGo;
}

internal sealed class WarningState
{
    internal const int Capacity = 16;
    internal readonly Threat[] Threats = new Threat[Capacity];
    internal int Count;
    internal uint Revision;
    internal int Cursor;

    internal void Clear()
    {
        Cursor = 0;
        if (Count == 0) return;
        Count = 0; Revision++;
    }

    internal bool Has(ThreatKind kind)
    {
        for (int i = 0; i < Count; i++) if (Threats[i].Kind == kind) return true;
        return false;
    }
}

internal static class ThreatWarning
{
    internal static void Step(WarningSpec spec, WarningState state, uint self, Vector2 position, Vector2 velocity, SignatureField field,
        float health, bool powered, float scale, float dt, IRadarHorizon horizon = null, ReadOnlySpan<SmokeCloud> smoke = default, Weather weather = default)
    {
        if (!(dt > 0f) || !float.IsFinite(dt) || !(scale > 0f) || !float.IsFinite(scale)) return;
        for (int i = state.Count - 1; i >= 0; i--)
        {
            state.Threats[i].Age += dt;
            if (state.Threats[i].Age <= spec.HoldSeconds) continue;
            state.Threats[i] = state.Threats[--state.Count];
            state.Revision++;
        }
        float quality = powered ? Math.Clamp((health - .25f) / .75f, 0f, 1f) : 0f;
        if (!(quality > 0f)) { state.Clear(); return; }
        float reach = MathF.Max(field.MaximumEmitterReach * spec.RadarSensitivity, MathF.Max(spec.LaserRange, spec.MissileRange)) * scale;
        int cursor = state.Cursor;
        for (int pass = 0; pass < (cursor > 0 ? 2 : 1); pass++)
        foreach (int index in field.Query(position, reach))
        {
            if (pass == 0 ? index < cursor : index >= cursor) continue;
            ref readonly TargetSignature s = ref field[index];
            if (s.Handle == self || s.Entity != 0 && s.Entity == (ushort)self) continue;
            Vector2 line = s.Position - position;
            float range = line.Length() / scale;
            if (!(range > 1f)) continue;
            bool radar = spec.Radar && (s.Emitters & (EmitterFlags.RadarSearch | EmitterFlags.RadarTrack | EmitterFlags.RadarGuidance)) != 0 && range <= s.EmitterReach * spec.RadarSensitivity * quality;
            bool laser = spec.Laser && (s.Emitters & (EmitterFlags.LaserRange | EmitterFlags.LaserDesignate | EmitterFlags.LaserBeam)) != 0 && range <= spec.LaserRange * quality;
            bool missile = spec.Missile && s.Kind == SignatureKind.Missile && s.Ultraviolet > 0f && range <= spec.MissileRange * quality;
            if (!radar && !laser && !missile) continue;
            float bearing = MathF.Atan2(line.Y, line.X);
            if (horizon != null)
            {
                RadarVisibility visibility = horizon.Visibility(position, in s);
                if (visibility == RadarVisibility.Deferred) { state.Cursor = index; return; }
                if (visibility != RadarVisibility.Clear) continue;
            }
            if (radar) Radars(spec, state, in s, self, bearing, range, quality);
            float chord = Seekers.SmokeChord(position, s.Position, smoke) / scale;
            if (laser && CombatPhysics.Transmission(SensorBand.Laser, range, chord, weather) >= .05f) Lasers(spec, state, in s, self, bearing, range, quality);
            if (missile)
            {
                if (CombatPhysics.Transmission(SensorBand.Ultraviolet, range, chord, weather) < .05f) continue;
                float timeToGo = CombatPhysics.TimeToGo(line, s.Velocity - velocity) / MathF.Sqrt(scale);
                Vector2 relative = s.Velocity - velocity;
                float miss = relative.LengthSquared() > 1e-8f ? MathF.Abs(line.X * relative.Y - line.Y * relative.X) / relative.Length() / scale : range;
                bool approach = timeToGo <= spec.MissileWarningSeconds && miss <= MathF.Max(30f, range * .1f);
                Raise(state, s.Handle, s.Generation, approach ? ThreatKind.MissileApproach : ThreatKind.MissileLaunch, bearing, s.Ultraviolet / (1f + range * .001f), timeToGo);
            }
        }
        state.Cursor = 0;
    }

    private static void Radars(WarningSpec spec, WarningState state, in TargetSignature s, uint self, float bearing, float range, float quality)
    {
        if ((s.Emitters & (EmitterFlags.RadarSearch | EmitterFlags.RadarTrack | EmitterFlags.RadarGuidance)) == 0) return;
        if (range > s.EmitterReach * spec.RadarSensitivity * quality) return;
        float back = MathHelper.WrapAngle(bearing + MathF.PI);
        bool illuminated = CombatPhysics.InSector(back, s.EmitterBearing, MathF.Max(s.EmitterBeam, .01f));
        if (!illuminated) return;
        ThreatKind kind;
        if ((s.Emitters & EmitterFlags.RadarGuidance) != 0 && s.EmitterTarget == self) kind = ThreatKind.RadarGuidance;
        else if ((s.Emitters & EmitterFlags.RadarTrack) != 0 && s.EmitterTarget == self) kind = ThreatKind.RadarTrack;
        else if ((s.Emitters & EmitterFlags.RadarSearch) != 0 && illuminated) kind = ThreatKind.RadarSearch;
        else return;
        Raise(state, s.Handle, s.Generation, kind, bearing, 1f - range / MathF.Max(1f, s.EmitterReach * spec.RadarSensitivity), 0f);
    }

    private static void Lasers(WarningSpec spec, WarningState state, in TargetSignature s, uint self, float bearing, float range, float quality)
    {
        if ((s.Emitters & (EmitterFlags.LaserRange | EmitterFlags.LaserDesignate | EmitterFlags.LaserBeam)) == 0 || range > spec.LaserRange * quality) return;
        float back = MathHelper.WrapAngle(bearing + MathF.PI);
        if (!CombatPhysics.InSector(back, s.EmitterBearing, MathF.Max(s.EmitterBeam, .002f))) return;
        ThreatKind kind = (s.Emitters & EmitterFlags.LaserBeam) != 0 ? ThreatKind.LaserBeam :
            (s.Emitters & EmitterFlags.LaserDesignate) != 0 ? ThreatKind.LaserDesignate : ThreatKind.LaserRange;
        Raise(state, s.Handle, s.Generation, kind, bearing, 1f, 0f);
    }

    private static void Raise(WarningState state, uint source, ulong generation, ThreatKind kind, float bearing, float strength, float timeToGo)
    {
        for (int i = 0; i < state.Count; i++)
        {
            ref Threat t = ref state.Threats[i];
            if (t.Source != source) continue;
            if (t.Generation != generation)
            {
                t = state.Threats[--state.Count]; state.Revision++; i--; continue;
            }
            if (Group(t.Kind) != Group(kind)) continue;
            if (t.Kind != kind) { t.Kind = kind; state.Revision++; }
            t.Bearing = bearing; t.Strength = Math.Clamp(strength, 0f, 1f); t.Age = 0f; t.TimeToGo = timeToGo;
            return;
        }
        int slot = state.Count;
        if (slot >= WarningState.Capacity)
        {
            slot = 0;
            for (int i = 1; i < state.Count; i++) if (state.Threats[i].Strength < state.Threats[slot].Strength) slot = i;
            if (state.Threats[slot].Strength > strength) return;
        }
        else state.Count++;
        state.Threats[slot] = new Threat { Source = source, Generation = generation, Kind = kind, Bearing = bearing, Strength = Math.Clamp(strength, 0f, 1f), TimeToGo = timeToGo };
        state.Revision++;
    }

    private static int Group(ThreatKind kind) => kind switch
    {
        ThreatKind.RadarSearch or ThreatKind.RadarTrack or ThreatKind.RadarGuidance => 0,
        ThreatKind.LaserRange or ThreatKind.LaserDesignate or ThreatKind.LaserBeam => 1,
        _ => 2
    };
}
