using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal static class SensorWire
{
    internal const int Version = 4, PublicBytes = 13, CrewBytes = 44 + RadarState.Capacity * 18 + WarningState.Capacity * 7;
    private const int AngleBits = 16, ZoomBits = 10, RateBits = 14, RangeBits = 18, QualityBits = 8, AgeBits = 8;
    private const float MaximumSightRate = MathF.PI, MaximumRange = 65535f, MaximumAge = 10f, MaximumZoom = 128f, MaximumTrackSpeed = 2000f;

    internal static int WritePublic(Span<byte> bytes, SensorSuite suite)
    {
        bytes.Clear();
        var writer = new BitWriter(bytes[..^2]);
        writer.Write(Version, 4);
        writer.WriteQuantized(suite.Sight.Yaw, -MathF.PI, MathF.PI, AngleBits);
        writer.WriteQuantized(suite.Sight.Elevation, -MathF.PI, MathF.PI, AngleBits);
        writer.WriteQuantized(MathHelper.WrapAngle(suite.Radar.Antenna), -MathF.PI, MathF.PI, AngleBits);
        writer.Write((uint)suite.Emitting, 8);
        writer.Write(suite.Radar.Direction > 0f);
        writer.Write(suite.Powered);
        writer.Flush();
        if (writer.Overflow) throw new InvalidOperationException("Public sensor state exceeds its wire budget");
        BitPacking.WriteCrc16(bytes[..PublicBytes]);
        return PublicBytes;
    }

    internal static bool ReadPublic(ReadOnlySpan<byte> bytes, SensorSuite suite)
    {
        if (bytes.Length != PublicBytes || !BitPacking.Crc16Matches(bytes)) return false;
        var reader = new BitReader(bytes[..^2]);
        if (reader.Read(4) != Version) return false;
        float yaw = reader.ReadQuantized(-MathF.PI, MathF.PI, AngleBits), elevation = reader.ReadQuantized(-MathF.PI, MathF.PI, AngleBits);
        float antenna = reader.ReadQuantized(-MathF.PI, MathF.PI, AngleBits);
        uint emitting = reader.Read(8);
        bool forward = reader.ReadBool(), powered = reader.ReadBool();
        if (reader.Overrun || emitting > 127) return false;
        suite.Sight.Yaw = yaw; suite.Sight.Elevation = elevation;
        suite.Radar.Antenna = antenna; suite.Radar.Direction = forward ? 1f : -1f;
        suite.Emitting = (EmitterFlags)emitting; suite.Powered = powered;
        return true;
    }

    internal static bool AcceptPublic(ReadOnlySpan<byte> bytes, SensorSuite suite, ref SnapshotClock clock, uint tick)
    {
        if (!clock.CanAccept(tick) || !ReadPublic(bytes, suite)) return false;
        return clock.Accept(tick);
    }

    internal static bool AcceptCrew(ReadOnlySpan<byte> bytes, SensorSuite suite, ref SnapshotClock clock, uint tick)
    {
        if (!clock.CanAccept(tick) || !ReadCrew(bytes, suite)) return false;
        return clock.Accept(tick);
    }

    internal static int WriteCrew(Span<byte> bytes, SensorSuite suite)
    {
        bytes.Clear();
        var writer = new BitWriter(bytes[..^2]);
        writer.Write(Version, 4);
        ref readonly SightState sight = ref suite.Sight;
        writer.WriteQuantized(sight.Command, -MathF.PI, MathF.PI, AngleBits);
        writer.WriteQuantized(Math.Clamp(sight.Zoom, 1f, MaximumZoom), 1f, MaximumZoom, ZoomBits);
        writer.Write(sight.Commanded);
        writer.Write(suite.CuedTrack, 16);
        ref readonly TrackState track = ref suite.Track;
        writer.Write((uint)track.Phase, 3);
        writer.Write((uint)track.Loss, 4);
        writer.Write(track.TargetId, 16);
        writer.Write(track.ObservedDestroyed);
        writer.WriteQuantized(track.Angle, -MathF.PI, MathF.PI, AngleBits);
        writer.WriteQuantized(Math.Clamp(track.Rate, -MaximumSightRate, MaximumSightRate), -MaximumSightRate, MaximumSightRate, RateBits);
        writer.WriteQuantized(Math.Clamp(track.Range, 0f, MaximumRange), 0f, MaximumRange, RangeBits);
        writer.WriteQuantized(Math.Clamp(track.Quality, 0f, 1f), 0f, 1f, QualityBits);
        writer.WriteQuantized(Math.Clamp(track.LockAge, 0f, MaximumAge), 0f, MaximumAge, AgeBits);
        writer.WriteQuantized(Math.Clamp(track.CoastAge, 0f, MaximumAge), 0f, MaximumAge, AgeBits);
        Float(ref writer, track.Position.X); Float(ref writer, track.Position.Y);
        Float(ref writer, track.Velocity.X); Float(ref writer, track.Velocity.Y);
        RadarState radar = suite.Radar;
        writer.Write((uint)radar.Count, 5);
        for (int i = 0; i < radar.Count; i++)
        {
            ref readonly RadarTrack t = ref radar.Tracks[i];
            writer.Write(t.Id, 16);
            writer.Write((uint)t.Status, 2);
            writer.Write((uint)t.Kind, 4);
            Float(ref writer, t.Position.X); Float(ref writer, t.Position.Y);
            writer.WriteQuantized(Math.Clamp(t.Velocity.X, -MaximumTrackSpeed, MaximumTrackSpeed), -MaximumTrackSpeed, MaximumTrackSpeed, 16);
            writer.WriteQuantized(Math.Clamp(t.Velocity.Y, -MaximumTrackSpeed, MaximumTrackSpeed), -MaximumTrackSpeed, MaximumTrackSpeed, 16);
            writer.Write(t.Hits, 8);
        }
        WarningState warnings = suite.Warnings;
        writer.Write((uint)warnings.Count, 5);
        for (int i = 0; i < warnings.Count; i++)
        {
            ref readonly Threat threat = ref warnings.Threats[i];
            writer.Write((uint)threat.Kind, 3);
            writer.WriteQuantized(threat.Bearing, -MathF.PI, MathF.PI, 12);
            writer.WriteQuantized(Math.Clamp(threat.Strength, 0f, 1f), 0f, 1f, 6);
            writer.WriteQuantized(float.IsFinite(threat.TimeToGo) ? Math.Clamp(threat.TimeToGo, 0f, 60f) : 60f, 0f, 60f, 10);
            writer.Write(threat.Source, 32);
        }
        writer.Write((uint)suite.Emitting, 8);
        writer.Write(suite.EmitterTarget, 32);
        int length = writer.Flush();
        if (writer.Overflow) throw new InvalidOperationException("Sensor state exceeds its wire budget");
        BitPacking.WriteCrc16(bytes[..(length + 2)]);
        return length + 2;
    }

    internal static bool ReadCrew(ReadOnlySpan<byte> bytes, SensorSuite suite)
    {
        if (bytes.Length < 3 || bytes.Length > CrewBytes || !BitPacking.Crc16Matches(bytes)) return false;
        var reader = new BitReader(bytes[..^2]);
        if (reader.Read(4) != Version) return false;
        SightState sight = suite.Sight;
        sight.Command = reader.ReadQuantized(-MathF.PI, MathF.PI, AngleBits);
        sight.Zoom = reader.ReadQuantized(1f, MaximumZoom, ZoomBits);
        sight.Commanded = reader.ReadBool();
        ushort cuedTrack = (ushort)reader.Read(16);
        TrackState track = default;
        uint phase = reader.Read(3), loss = reader.Read(4);
        if (phase > (uint)TrackPhase.Lost || loss > (uint)TrackLoss.Released) return false;
        track.Phase = (TrackPhase)phase; track.Loss = (TrackLoss)loss;
        track.TargetId = (ushort)reader.Read(16);
        track.ObservedDestroyed = reader.ReadBool();
        track.Angle = reader.ReadQuantized(-MathF.PI, MathF.PI, AngleBits);
        track.Rate = reader.ReadQuantized(-MaximumSightRate, MaximumSightRate, RateBits);
        track.Range = reader.ReadQuantized(0f, MaximumRange, RangeBits);
        track.Quality = reader.ReadQuantized(0f, 1f, QualityBits);
        track.LockAge = reader.ReadQuantized(0f, MaximumAge, AgeBits);
        track.CoastAge = reader.ReadQuantized(0f, MaximumAge, AgeBits);
        track.Position = new Vector2(Float(ref reader), Float(ref reader));
        track.Velocity = new Vector2(Float(ref reader), Float(ref reader));
        int count = (int)reader.Read(5);
        if (count > RadarState.Capacity) return false;
        Span<RadarTrack> tracks = stackalloc RadarTrack[count];
        for (int i = 0; i < count; i++)
        {
            ref RadarTrack t = ref tracks[i];
            t.Id = (ushort)reader.Read(16);
            uint status = reader.Read(2), kind = reader.Read(4);
            if (t.Id == 0 || status > (uint)RadarTrackStatus.Coasting || kind > (uint)SignatureKind.Structure) return false;
            for (int j = 0; j < i; j++) if (tracks[j].Id == t.Id) return false;
            t.Status = (RadarTrackStatus)status; t.Kind = (SignatureKind)kind;
            t.Position = new Vector2(Float(ref reader), Float(ref reader));
            t.Velocity = new Vector2(reader.ReadQuantized(-MaximumTrackSpeed, MaximumTrackSpeed, 16), reader.ReadQuantized(-MaximumTrackSpeed, MaximumTrackSpeed, 16));
            t.Hits = (byte)reader.Read(8);
        }
        int threats = (int)reader.Read(5);
        if (threats > WarningState.Capacity) return false;
        Span<Threat> received = stackalloc Threat[threats];
        for (int i = 0; i < threats; i++)
        {
            ref Threat t = ref received[i];
            uint kind = reader.Read(3);
            t.Kind = (ThreatKind)kind;
            t.Bearing = reader.ReadQuantized(-MathF.PI, MathF.PI, 12);
            t.Strength = reader.ReadQuantized(0f, 1f, 6);
            t.TimeToGo = reader.ReadQuantized(0f, 60f, 10);
            t.Source = reader.Read(32);
        }
        uint emitting = reader.Read(8), emitterTarget = reader.Read(32);
        if (reader.Overrun || emitting > 127 || !Finite(track.Position) || !Finite(track.Velocity)) return false;
        for (int i = 0; i < count; i++) if (!Finite(tracks[i].Position)) return false;
        suite.Sight.Command = sight.Command; suite.Sight.Zoom = sight.Zoom; suite.Sight.Commanded = sight.Commanded;
        suite.Track = track;
        suite.CuedTrack = cuedTrack;
        tracks.CopyTo(suite.Radar.Tracks); suite.Radar.Count = count;
        received.CopyTo(suite.Warnings.Threats); suite.Warnings.Count = threats;
        suite.Emitting = (EmitterFlags)emitting; suite.EmitterTarget = emitterTarget;
        return true;
    }

    private static void Float(ref BitWriter writer, float value) => writer.Write((uint)BitConverter.SingleToInt32Bits(float.IsFinite(value) ? value : 0f), 32);

    private static float Float(ref BitReader reader) => BitConverter.Int32BitsToSingle((int)reader.Read(32));

    private static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);
}
