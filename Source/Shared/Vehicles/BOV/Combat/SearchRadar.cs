using System;
using System.Collections.Generic;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;
using Vector2 = Microsoft.Xna.Framework.Vector2;
using Vector3 = Microsoft.Xna.Framework.Vector3;

namespace Vostok.Vehicles.Combat;

internal sealed class RadarSpec
{
    internal readonly string Name;
    internal readonly Vector3 Mount;
    internal readonly float Range, ReferenceCrossSection, ScanSeconds, Sector, Beam, MinimumRadialSpeed, ClutterAltitude, RangeNoise, AngleNoise, Ceiling;
    internal readonly int Confirm, Window, Drop, MaximumTracks;
    internal readonly bool Rotating, AirOnly, Active;

    internal RadarSpec(XElement e)
    {
        Name = (string)e.Attribute("name") ?? "";
        Mount = new Vector3(VehicleModelData.Number(e, "x", -20f, 20f), VehicleModelData.Number(e, "y", -10f, 10f), VehicleModelData.Number(e, "z", -10f, 10f));
        Range = VehicleModelData.Number(e, "rangeMetres", 500f, 100000f);
        ReferenceCrossSection = VehicleModelData.Number(e, "referenceCrossSection", .01f, 100f);
        ScanSeconds = VehicleModelData.Number(e, "scanSeconds", .1f, 30f);
        Sector = VehicleModelData.Number(e, "sectorDegrees", 5f, 180f) * MathF.PI / 180f;
        Beam = VehicleModelData.Number(e, "beamDegrees", .2f, 30f) * MathF.PI / 180f;
        MinimumRadialSpeed = VehicleModelData.Number(e, "minimumRadialSpeed", 0f, 50f);
        ClutterAltitude = VehicleModelData.Number(e, "clutterAltitudeMetres", 0f, 500f);
        RangeNoise = VehicleModelData.Number(e, "rangeNoiseMetres", 0f, 200f);
        AngleNoise = VehicleModelData.Number(e, "angleNoiseMilliradians", 0f, 50f) * .001f;
        Ceiling = VehicleModelData.Number(e, "ceilingMetres", 50f, 30000f);
        Confirm = VehicleModelData.Integer(e, "confirm", 1, 8);
        Window = VehicleModelData.Integer(e, "window", Confirm, 12);
        Drop = VehicleModelData.Integer(e, "drop", 1, 12);
        MaximumTracks = VehicleModelData.Integer(e, "maximumTracks", 1, RadarState.Capacity);
        Rotating = (bool?)e.Attribute("rotating") ?? false;
        AirOnly = (bool?)e.Attribute("airOnly") ?? false;
        Active = (bool?)e.Attribute("active") ?? false;
    }

    internal RadarSpec(float range, float referenceCrossSection, float scanSeconds, float sector, float beam, float minimumRadialSpeed, float clutterAltitude,
        int confirm, int window, int drop, int maximumTracks, bool rotating, bool airOnly = false, float rangeNoise = 5f, float angleNoise = .002f, float ceiling = 10000f)
    {
        Name = ""; Range = range; ReferenceCrossSection = referenceCrossSection; ScanSeconds = scanSeconds; Sector = sector; Beam = beam;
        MinimumRadialSpeed = minimumRadialSpeed; ClutterAltitude = clutterAltitude; Confirm = confirm; Window = window; Drop = drop;
        MaximumTracks = Math.Min(maximumTracks, RadarState.Capacity); Rotating = rotating; AirOnly = airOnly; Active = true; RangeNoise = rangeNoise; AngleNoise = angleNoise; Ceiling = ceiling;
    }

    internal float ScanRate => (Sector >= MathF.PI ? MathHelper.TwoPi : 2f * Sector) / ScanSeconds;
}

internal enum RadarTrackStatus : byte { Tentative, Confirmed, Coasting }

internal struct RadarTrack
{
    internal ushort Id;
    internal uint Target;
    internal ulong Generation;
    internal SignatureKind Kind;
    internal RadarTrackStatus Status;
    internal Vector2 Position, Velocity;
    internal float Since;
    internal double MeasuredAt;
    internal uint Scan;
    internal uint Samples;
    internal ushort History;
    internal byte Hits, Looks, Misses;
}

internal interface IRadarHorizon
{
    RadarVisibility Visibility(Vector2 from, in TargetSignature target);
    float Altitude(Vector2 point);
}

internal enum RadarVisibility : byte { Blocked, Clear, Deferred }

internal readonly struct RadarObservation(TargetSignature signature, Vector2 origin, uint scan, double time)
{
    internal readonly TargetSignature Signature = signature;
    internal readonly Vector2 Origin = origin;
    internal readonly uint Scan = scan;
    internal readonly double Time = time;
}

internal sealed class RadarState
{
    internal const int Capacity = 24;
    internal readonly RadarTrack[] Tracks = new RadarTrack[Capacity];
    internal int Count;
    internal float Antenna, Direction = 1f;
    internal bool Emitting;
    internal ushort NextId = 1;
    internal uint Scans, Revision;
    internal double Time;
    internal readonly DenseBuffer<RadarObservation> Pending = new(Capacity);
    internal readonly Dictionary<uint, int> PendingSlots = new();

    internal void Clear()
    {
        Count = 0; Emitting = false; Pending.Clear(); PendingSlots.Clear(); Revision++;
    }

    internal int Find(ushort id)
    {
        for (int i = 0; i < Count; i++) if (Tracks[i].Id == id) return i;
        return -1;
    }
}

internal static class SearchRadar
{
    internal static float DetectionProbability(RadarSpec spec, float range, float crossSection, float health)
    {
        if (!(range > 0f) || !(crossSection > 0f) || !(health > 0f)) return 0f;
        float ratio = spec.Range / range;
        float snr = ratio * ratio * ratio * ratio * (crossSection / spec.ReferenceCrossSection) * Math.Clamp(health, 0f, 1f);
        return 1f - MathF.Exp(-snr * .693f);
    }

    internal static void Step(RadarSpec spec, RadarState state, Vector2 origin, float boresight, SignatureField field, IRadarHorizon horizon,
        ushort self, float health, bool powered, float scale, float dt, Vector2 velocity = default)
    {
        if (!(dt > 0f) || !float.IsFinite(dt)) return;
        if (!(scale > 0f) || !float.IsFinite(scale)) return;
        bool emitting = powered && health > .25f;
        if (state.Emitting != emitting) { state.Emitting = emitting; state.Revision++; }
        state.Time += dt;
        for (int i = 0; i < state.Count; i++) { ref RadarTrack t = ref state.Tracks[i]; t.Position += t.Velocity * dt; t.Since += dt; }
        if (!emitting) { if (state.Count > 0 || state.Pending.Count > 0) state.Clear(); return; }
        float remaining = dt;
        while (remaining > 0f)
        {
            float step = MathF.Min(remaining, MathF.Min(spec.Beam * .5f, .25f) / spec.ScanRate);
            float from = state.Antenna;
            uint scan = state.Scans;
            float untilEdge = spec.Sector >= MathF.PI ? (MathF.PI - from) / spec.ScanRate : (spec.Sector - from * state.Direction) / spec.ScanRate;
            step = MathF.Min(step, MathF.Max(untilEdge, 1e-6f));
            Sweep(spec, state, step);
            foreach (int index in field.Query(origin, spec.Range * scale))
            {
                ref readonly TargetSignature s = ref field[index];
                if (s.Entity == self || s.Handle == 0 || s.Kind is SignatureKind.LaserSpot or SignatureKind.Flare || !(s.CrossSection > 0f)) continue;
                Vector2 line = s.Position - origin;
                float range = line.Length();
                if (!(range > 1e-5f)) continue;
                float relative = MathHelper.WrapAngle(MathF.Atan2(line.Y, line.X) - boresight);
                if (!Swept(spec, from, state.Antenna, relative)) continue;
                Capture(spec, state, in s, origin, line, velocity, range / scale, MathF.Sqrt(scale), horizon, health, scan);
            }
            remaining -= step;
        }
        Resolve(spec, state, field, origin, scale, horizon);
        Age(spec, state);
    }

    private static void Sweep(RadarSpec spec, RadarState state, float dt)
    {
        float step = spec.ScanRate * dt;
        if (spec.Sector >= MathF.PI)
        {
            state.Antenna += step;
            if (state.Antenna >= MathF.PI) { state.Antenna -= MathHelper.TwoPi; state.Scans++; }
            return;
        }
        state.Antenna += step * state.Direction;
        if (state.Antenna >= spec.Sector) { state.Antenna = 2f * spec.Sector - state.Antenna; state.Direction = -1f; state.Scans++; }
        else if (state.Antenna <= -spec.Sector) { state.Antenna = -2f * spec.Sector - state.Antenna; state.Direction = 1f; state.Scans++; }
    }

    internal static bool Swept(RadarSpec spec, float from, float to, float relative)
    {
        float half = spec.Beam * .5f;
        if (spec.Sector < MathF.PI && MathF.Abs(relative) > spec.Sector + half) return false;
        float span = MathHelper.WrapAngle(to - from);
        float offset = MathHelper.WrapAngle(relative - from);
        if (span >= 0f) return offset >= -half && offset <= span + half;
        return offset <= half && offset >= span - half;
    }

    private static void Capture(RadarSpec spec, RadarState state, in TargetSignature s, Vector2 origin, Vector2 line, Vector2 velocity, float range, float speedScale,
        IRadarHorizon horizon, float health, uint scan)
    {
        bool airborne = s.Kind is SignatureKind.Rotorcraft or SignatureKind.Missile or SignatureKind.Rocket;
        if (spec.AirOnly && !airborne) return;
        float altitude = horizon.Altitude(s.Position);
        if (altitude > spec.Ceiling) return;
        float radial = Vector2.Dot(s.Velocity - velocity, Vector2.Normalize(line)) / speedScale;
        if (spec.MinimumRadialSpeed > 0f && MathF.Abs(radial) < spec.MinimumRadialSpeed && altitude < spec.ClutterAltitude) return;
        float chance = DetectionProbability(spec, range, s.CrossSection, health);
        if (Roll(s.Handle, scan) >= chance) return;
        int track = Associate(state, s.Handle);
        if (track >= 0 && state.Tracks[track].Generation == s.Generation && state.Tracks[track].Samples > 0 && state.Tracks[track].Scan == scan) return;
        if (state.PendingSlots.ContainsKey(s.Handle)) return;
        state.PendingSlots.Add(s.Handle, state.Pending.Count);
        state.Pending.Add(new RadarObservation(s, origin, scan, state.Time));
    }

    private static void Resolve(RadarSpec spec, RadarState state, SignatureField field, Vector2 origin, float scale, IRadarHorizon horizon)
    {
        while (state.Pending.Count > 0)
        {
            RadarObservation observation = state.Pending.At(0);
            ref readonly TargetSignature s = ref observation.Signature;
            int current = field.Find(s.Handle);
            RadarVisibility visibility = current < 0 || field[current].Generation != s.Generation || state.Time - observation.Time > Revisit(spec)
                ? RadarVisibility.Blocked : horizon.Visibility(origin, in field[current]);
            if (visibility == RadarVisibility.Deferred) return;
            state.PendingSlots.Remove(s.Handle);
            state.Pending.RemoveAt(0);
            if (state.Pending.Count > 0) state.PendingSlots[state.Pending.At(0).Signature.Handle] = 0;
            if (visibility == RadarVisibility.Clear) Look(spec, state, in observation, scale);
        }
    }

    private static void Look(RadarSpec spec, RadarState state, in RadarObservation observation, float scale)
    {
        ref readonly TargetSignature s = ref observation.Signature;
        Vector2 origin = observation.Origin;
        Vector2 line = s.Position - origin;
        float range = line.Length() / scale;
        float angle = MathF.Atan2(line.Y, line.X) + Gauss(s.Handle, observation.Scan, 1u) * spec.AngleNoise;
        float measured = MathF.Max(0f, range + Gauss(s.Handle, observation.Scan, 2u) * spec.RangeNoise) * scale;
        Vector2 position = origin + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * measured;
        int slot = Associate(state, s.Handle);
        if (slot >= 0 && state.Tracks[slot].Generation != s.Generation)
        {
            state.Tracks[slot] = state.Tracks[--state.Count];
            state.Revision++; slot = -1;
        }
        if (slot < 0)
        {
            if (state.Count >= spec.MaximumTracks) return;
            slot = state.Count++;
            state.Tracks[slot] = new RadarTrack { Id = state.NextId++, Target = s.Handle, Generation = s.Generation, Kind = s.Kind, Position = position, Velocity = Vector2.Zero, Status = RadarTrackStatus.Tentative };
            if (state.NextId == 0) state.NextId = 1;
        }
        ref RadarTrack t = ref state.Tracks[slot];
        if (t.Samples > 0 && t.Scan == observation.Scan) return;
        float elapsed = MathF.Max((float)(observation.Time - t.MeasuredAt), 1e-3f);
        float delay = (float)(state.Time - observation.Time);
        Vector2 innovation = position - (t.Position - t.Velocity * delay);
        if (t.Samples > 0) t.Velocity += innovation * (.35f / elapsed);
        t.Position += t.Samples > 0 ? innovation * .6f : Vector2.Zero;
        t.Since = delay; t.Misses = 0; t.Kind = s.Kind; t.Scan = observation.Scan; t.MeasuredAt = observation.Time;
        t.Samples++;
        Record(ref t, true, spec.Window);
        if (t.Status != RadarTrackStatus.Confirmed && t.Hits >= spec.Confirm) { t.Status = RadarTrackStatus.Confirmed; state.Revision++; }
        else if (t.Status == RadarTrackStatus.Coasting) { t.Status = RadarTrackStatus.Confirmed; state.Revision++; }
    }

    internal static void Record(ref RadarTrack track, bool detected, int window)
    {
        track.History = (ushort)((track.History << 1 | (detected ? 1 : 0)) & ((1u << window) - 1));
        track.Looks = (byte)Math.Min(window, track.Looks + 1);
        track.Hits = (byte)System.Numerics.BitOperations.PopCount(track.History);
    }

    private static int Associate(RadarState state, uint target)
    {
        for (int i = 0; i < state.Count; i++) if (state.Tracks[i].Target == target) return i;
        return -1;
    }

    private static void Age(RadarSpec spec, RadarState state)
    {
        for (int i = state.Count - 1; i >= 0; i--)
        {
            ref RadarTrack t = ref state.Tracks[i];
            if (t.Since <= 0f) continue;
            if (t.Since < Revisit(spec)) continue;
            int misses = (int)(t.Since / Revisit(spec));
            if (misses > t.Misses)
            {
                int added = Math.Min(spec.Window, misses - t.Misses);
                for (int missed = 0; missed < added; missed++) Record(ref t, false, spec.Window);
                t.Misses = (byte)Math.Min(255, misses);
            }
            bool expired = t.Status == RadarTrackStatus.Tentative ? t.Misses >= spec.Window : t.Misses >= spec.Drop;
            if (t.Status == RadarTrackStatus.Confirmed && t.Misses > 0) { t.Status = RadarTrackStatus.Coasting; state.Revision++; }
            if (!expired) continue;
            state.Tracks[i] = state.Tracks[--state.Count];
            state.Revision++;
        }
    }

    internal static float Revisit(RadarSpec spec) => spec.ScanSeconds * (spec.Sector >= MathF.PI ? 1.05f : 2.1f);

    private static float Roll(uint handle, uint scan)
    {
        uint x = handle * 0x9E3779B1u ^ scan * 0x85EBCA77u;
        x ^= x >> 16; x *= 0x7FEB352Du; x ^= x >> 15; x *= 0x846CA68Bu; x ^= x >> 16;
        return (x >> 8) * (1f / 16777216f);
    }

    private static float Gauss(uint handle, uint scan, uint channel)
    {
        float a = Roll(handle ^ channel * 0x27D4EB2Du, scan), b = Roll(handle ^ channel * 0x165667B1u, scan + 0x9E37u);
        return (a + b - 1f) * 2.449f;
    }
}
