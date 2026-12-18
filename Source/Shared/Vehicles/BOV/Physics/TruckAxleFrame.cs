using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

// One pre-World.Step sample, in the truck body's simulation frame. Spring
// force uses the rocker-shifted rest length; visual stroke is relative to the
// unshifted chassis anchor and is therefore signed, even under positive load.
internal readonly struct TruckAxleFrame
{
    internal readonly Vector2 Station, Up, Anchor;
    internal readonly float Rest, Sag, FreeCompression, Rocker, StepSeconds;
    internal bool Valid => Rest > 0f;

    internal static float StaticSag(float acceleration, float frequencyHz)
    {
        float omega = MathF.Tau * frequencyHz;
        return acceleration / (omega * omega);
    }

    internal static float RockerOffset(int axle, float articulation) =>
        axle == 1 ? articulation : axle == 2 ? -articulation : 0f;

    internal TruckAxleFrame(Vector2 origin, Vector2 up, Vector2 station, float signedProjection,
        float rest, float sag, float rockerOffset, float dt, float travel = 0f)
    {
        Station = station; Up = up; Rest = rest; Sag = sag;
        Rocker = rockerOffset;
        // The beam moves the spring seat. The chassis still limits the axle
        // at full extension. On the raised side the beam also takes up travel.
        float extension = MathF.Max(0, travel - rest);
        FreeCompression = -MathF.Min(extension, extension + rockerOffset);
        if (travel <= 0f) FreeCompression = -rockerOffset;
        StepSeconds = dt;
        Anchor = StationPoint(origin, up, station, signedProjection, rest - sag);
    }

    private static Vector2 StationPoint(Vector2 origin, Vector2 up, Vector2 station, float projection, float lift) =>
        origin + new Vector2(up.Y, -up.X) * (station.X * projection) + up * (station.Y + lift);

    internal Vector2 Hub(float compression) => Anchor - Up * (Rest - compression);

    // Reproject the solved hub to the actual interpolated chassis. Correct
    // along the strut only (no extra forces or geometry queries in Draw).
    internal float DrawCompression(float compression, Vector2 normal, Vector2 surfaceVelocity,
        Vector2 drawOrigin, Vector2 drawUp, float drawProjection, float alpha)
    {
        float support = Vector2.Dot(drawUp, normal);
        if (!(support > .2f)) return compression;
        Vector2 candidate = StationPoint(drawOrigin, drawUp, Station, drawProjection, compression - Sag);
        Vector2 shift = candidate - Hub(compression) - surfaceVelocity * (StepSeconds * alpha);
        float predicted = compression - Vector2.Dot(shift, normal) / support;
        // A departing wheel cannot extend past its free rocker length.
        // Do not discard a real over-compression already present in the solve.
        float lo = MathF.Min(FreeCompression, compression);
        float hi = MathF.Max(lo, MathF.Max(Rest, compression));
        return Math.Clamp(predicted, lo, hi);
    }

    // Encode the whole strut stroke in the existing three low bytes.
    // Upper bits still belong to tread snow. No load or grip is inferred
    // from pose: only ContactMask designates a force-bearing wheel.
    internal static byte StrokeByte(float compression, float rest, float travel) =>
        LegacyByte(compression + MathF.Max(0, travel - rest), MathF.Max(rest, travel));
    internal static float Stroke(ulong packed, int axle, float rest, float travel) =>
        LegacyCompression(packed, axle, MathF.Max(rest, travel)) - MathF.Max(0, travel - rest);

    internal static byte LegacyByte(float compression, float rest) =>
        (byte)Math.Clamp(MathF.Round(compression / rest * 255f), 0f, 255f);
    internal static float LegacyCompression(ulong packed, int axle, float rest) =>
        (byte)(packed >> (8 * axle)) * (rest / 255f);
}
