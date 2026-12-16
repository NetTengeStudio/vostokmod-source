using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal static class LaserDesignation
{
    internal const uint SpotTag = 0x10000u;
    private const float FloatRoundoff = 1.1920929e-7f;

    internal static bool Illuminate(ushort entity, ulong generation, ushort code, in GuidanceBeam beam,
        float range, Vector2 hit, Vector2 velocity, ReadOnlySpan<SmokeCloud> smoke, in Weather weather,
        float minimumTransmission, float unitsPerMetre, out TargetSignature spot)
    {
        spot = default;
        if (entity == 0 || generation == 0 || code == 0 || !beam.Valid || !(range > 0) || !float.IsFinite(range) ||
            !(unitsPerMetre > 0) || !float.IsFinite(unitsPerMetre) || !(minimumTransmission > 0 && minimumTransmission <= 1) ||
            !float.IsFinite(hit.X) || !float.IsFinite(hit.Y) || !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y)) return false;
        Vector2 line = hit - beam.Origin;
        float distance = line.Length();
        float along = Vector2.Dot(line, beam.Direction);
        float lateral = line.X * beam.Direction.Y - line.Y * beam.Direction.X;
        Vector2 error = new(MathF.Abs(hit.X) + MathF.Abs(beam.Origin.X), MathF.Abs(hit.Y) + MathF.Abs(beam.Origin.Y));
        float rangeError = 4 * FloatRoundoff * error.Length();
        float lateralError = 4 * FloatRoundoff * (error.X * MathF.Abs(beam.Direction.Y) + error.Y * MathF.Abs(beam.Direction.X));
        if (!float.IsFinite(distance) || distance > range + rangeError || along < -rangeError ||
            MathF.Abs(lateral) > .001f * unitsPerMetre + lateralError) return false;
        float transmission = CombatPhysics.Transmission(SensorBand.Laser, distance / unitsPerMetre,
            Seekers.SmokeChord(beam.Origin, hit, smoke) / unitsPerMetre, weather);
        if (!float.IsFinite(transmission) || transmission < minimumTransmission) return false;
        spot = new TargetSignature
        {
            Handle = SpotTag | entity, Entity = entity, Generation = generation, Kind = SignatureKind.LaserSpot,
            LaserCode = code, Position = hit, Velocity = velocity, Contrast = transmission
        };
        return true;
    }
}
