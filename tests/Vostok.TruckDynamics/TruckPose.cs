using System;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

internal static partial class Program
{
    // Geometry and dry-ground checks through the production pose, sweep and
    // wheel support functions; synthetic axle stations, not a loaded prefab.
    private static void TruckPose()
    {
        const float rest = .52f, gravityScale = .6f, rocker = .14f;
        float sag = TruckAxleFrame.StaticSag(G * gravityScale, 1.55f);
        Check(MathF.Abs(sag - G * gravityScale / MathF.Pow(MathF.Tau * 1.55f, 2)) < 1e-6f, "gravity scale");
        float maxHubError = 0, maxAreaError = 0, maxDrawError = 0;
        foreach (float degrees in new[] { 0f, 45f, 90f, 135f, 180f })
        {
            float heading = degrees * MathF.PI / 180f, signed = MathF.Cos(heading);
            float projection = MathF.Abs(signed), direction = signed < 0f ? -1f : 1f;
            float first = -2.6f * direction, last = 2.45f * direction;
            const float width = 1.7f;
            var footprint = new TruckBellyFootprint(first, last, width, projection);
            float pitch = footprint.Span / 8;
            float area = 0;
            for (int j = 0; j < 8; ++j)
            {
                float strip = footprint.StripWidth(j, 8);
                Check(strip > 0 && MathF.Abs(strip - footprint.StripWidth(7 - j, 8)) < 3e-6f, "strip symmetry");
                area += strip * pitch;
            }
            float center = footprint.Start + .5f * footprint.Span;
            footprint.SourceRange(center, out float low, out float high);
            float midX = (first + last) * .5f;
            float halfLong = width * MathF.Abs(MathF.Sin(heading)) * .5f / MathF.Max(projection, 1e-7f);
            Check(MathF.Abs(low - MathF.Max(MathF.Min(first, last), midX - halfLong)) < 2e-6f &&
                MathF.Abs(high - MathF.Min(MathF.Max(first, last), midX + halfLong)) < 2e-6f, "slice mapped back to fixture domain");
            float bottom = float.PositiveInfinity;
            TruckBellyFootprint.ClipEdge(new(-10, -2), new(10, 2), low, high, ref bottom);
            Check(MathF.Abs(bottom - .2f * low) < 1e-6f, "ramp silhouette within the projected slice");
            float error = MathF.Abs(area - width * MathF.Abs(last - first));
            maxAreaError = MathF.Max(error, maxAreaError);
            Check(error < 6e-6f, "projected area does not grow or vanish");
            Check(MathF.Abs(footprint.Start - (MathF.Min(first, last) * projection - .5f * width * MathF.Abs(MathF.Sin(heading)))) < 1e-5f,
                "belly follows both projected axes");
            Vector2 origin = new(.35f, 1.3f), station = new(-2.6f, -1.3f + Radius);
            var axle = new TruckAxleFrame(origin, Vector2.UnitY, station, signed, rest, sag, 0, Step);
            float nearest = float.PositiveInfinity;
            Vector2 point = default, normal = default;
            Check(WheelSweep.Segment(axle.Anchor, axle.Up, Radius, .85f, new Vector2(50, 0), new Vector2(-50, 0),
                ref nearest, ref point, ref normal), "dry plane");
            float compression = rest - nearest;
            float hubError = Vector2.Distance(axle.Hub(compression), point + Radius * normal);
            maxHubError = MathF.Max(hubError, maxHubError);
            Check(hubError < 2e-6f, "dry projected hub matches swept radius");

            // Next pose is pitched, yawed and translated, contact on moving
            // diagonal face. Verify distance to the *advected* contact plane.
            nearest = float.PositiveInfinity;
            Vector2 tangent = Vector2.Normalize(new Vector2(1, .2f));
            Vector2 bump = new(axle.Anchor.X, .04f);
            Check(WheelSweep.Segment(axle.Anchor, axle.Up, Radius, .85f, bump + tangent * 50,
                bump - tangent * 50, ref nearest, ref point, ref normal), "diagonal bump");
            compression = rest - nearest;
            Vector2 velocity = new(.4f, -.3f);
            const float alpha = .6f, tilt = .009f;
            Vector2 drawUp = new(-MathF.Sin(tilt), MathF.Cos(tilt)), drawOrigin = origin + new Vector2(.005f, -.004f);
            float drawProjection = MathF.Cos(heading + .01f);
            float predicted = axle.DrawCompression(compression, normal, velocity, drawOrigin, drawUp, drawProjection, alpha);
            Vector2 right = new(drawUp.Y, -drawUp.X);
            Vector2 drawHub = drawOrigin + right * station.X * drawProjection + drawUp * (station.Y + predicted - sag);
            float drawError = MathF.Abs(Vector2.Dot(drawHub - point - velocity * (alpha * Step), normal) - Radius);
            maxDrawError = MathF.Max(maxDrawError, drawError);
            Check(drawError < 6e-6f, "draw hub remains one tyre radius off moving face");
        }

        // Tilted rocker: the middle axle can carry load even when the
        // chassis-relative stroke is negative; at zero load it droops further.
        var middle = new TruckAxleFrame(Vector2.Zero, Vector2.UnitY, new Vector2(1.1f, 0), 1, rest, sag,
            TruckAxleFrame.RockerOffset(1, rocker), Step);
        var rear = new TruckAxleFrame(Vector2.Zero, Vector2.UnitY, new Vector2(2.45f, 0), 1, rest, sag,
            TruckAxleFrame.RockerOffset(2, rocker), Step);
        var spring = new WheelSpring { Length = rest + .08f, Rest = rest - middle.FreeCompression, MaxTravel = .85f,
            Rate = 1e5f, Support = 1, Maximum = 4e4f };
        float stroke = rest - spring.Length;
        Check(spring.Load(0, 0, 1f / 3200, Step) > 0 && stroke < 0, "positive load with negative chassis stroke");
        Check(TruckAxleFrame.LegacyByte(stroke, rest) == 0 &&
            MathF.Abs(middle.Hub(stroke).Y - middle.Hub(0).Y - stroke) < 1e-6f, "local signed pose not clipped to wire zero");
        float droop = middle.DrawCompression(stroke, Vector2.UnitY, Vector2.Zero, new Vector2(0, 2),
            Vector2.UnitY, 1f, 1f);
        Check(droop == middle.FreeCompression && droop == -rocker && rear.FreeCompression == rocker,
            "departing axle reaches rocker droop; opposite unloaded axle is raised");
        ulong packed = 0xDEADBEEF00000000ul | ((ulong)TruckAxleFrame.LegacyByte(rear.FreeCompression, rest) << 16);
        Check(MathF.Abs(TruckAxleFrame.LegacyCompression(packed, 2, rest) - rocker) <= rest / 510f &&
            TruckAxleFrame.LegacyCompression(packed, 1, rest) == 0f, "legacy positive travel roundtrip, tread ignored");
        Console.WriteLine($"truck pose 0/45/90/135/180: max hub error={maxHubError:G3}m, moving-face draw error={maxDrawError:G3}m, plan area error={maxAreaError:G3}m2; signed={stroke:F3}m wire=0, unloaded pair={middle.FreeCompression:F3}/{rear.FreeCompression:F3}m");
    }
}
