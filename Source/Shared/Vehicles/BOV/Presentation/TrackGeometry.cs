using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal struct TrackSegment
{
    internal Vector2 Start;
    internal Vector2 End;
    internal Vector2 Center;
    internal float Radius;
    internal float StartAngle;
    internal float Rotation;
    internal float Length;
    internal byte Kind;
}

internal static class TrackGeometry
{
    internal const int MaxSegmentCount = 64;
    private struct TrackCircle
    {
        internal Vector2 Center;
        internal float Radius;

        internal TrackCircle(float x, float y, float radius)
        {
            Center = new Vector2(x, y);
            Radius = radius;
        }
    }

    internal static int Build(VehicleGeometry geometry, ReadOnlySpan<float> wheelOffsets, ReadOnlySpan<float> interWheelOffsets,
        float topSag, Span<TrackSegment> segments, out float length, bool rightSide = false)
    {
        if (segments.Length < MaxSegmentCount) { throw new ArgumentException(nameof(segments)); }

        float RoadRadius = geometry.BeltRadius;
        float MaxUpwardDisplacementDisplay = RoadRadius * .75f;
        int wheels = geometry.RoadWheelCount;
        bool hasInterWheel = interWheelOffsets.Length == wheels - 1;
        int maxCircles = hasInterWheel ? wheels * 2 + 1 : wheels + 2;

        Span<TrackCircle> circles = stackalloc TrackCircle[maxCircles];
        Span<int> envelope = stackalloc int[maxCircles];
        int circleCount = 0;
        circles[circleCount++] = new TrackCircle(geometry.Sprocket.X, geometry.Sprocket.Y, geometry.EndWheelRadius + 3f);

        for (int i = 0; i < wheels; i++)
        {
            int wheel = wheels - 1 - i;
            float offset = wheelOffsets.Length == wheels && float.IsFinite(wheelOffsets[wheel])
                ? MathHelper.Clamp(wheelOffsets[wheel], -MaxUpwardDisplacementDisplay, MaxUpwardDisplacementDisplay)
                : 0f;
            float wheelX = geometry.Wheel(wheel,rightSide).X;
            circles[circleCount++] = new TrackCircle(wheelX, geometry.Wheel(wheel,rightSide).Y + offset, RoadRadius);

            if (hasInterWheel && wheel > 0)
            {
                float terrainDelta = interWheelOffsets[wheel - 1];
                if (float.IsFinite(terrainDelta) && MathF.Abs(terrainDelta) > 0.25f)
                {
                    float nextOffset = wheelOffsets.Length == wheels && float.IsFinite(wheelOffsets[wheel - 1])
                        ? MathHelper.Clamp(wheelOffsets[wheel - 1], -MaxUpwardDisplacementDisplay, MaxUpwardDisplacementDisplay)
                        : 0f;
                    float midX = 0.5f * (wheelX + geometry.Wheel(wheel-1,rightSide).X);
                    float RoadY = (geometry.Wheel(wheel,rightSide).Y + geometry.Wheel(wheel-1,rightSide).Y) * .5f;
                    float baseMidY = RoadY + 0.5f * (offset + nextOffset);
                    float clampedDelta = MathHelper.Clamp(terrainDelta, -MaxUpwardDisplacementDisplay * 0.6f, MaxUpwardDisplacementDisplay * 0.4f);
                    float midY = MathHelper.Clamp(baseMidY + clampedDelta, RoadY - MaxUpwardDisplacementDisplay, RoadY + MaxUpwardDisplacementDisplay);
                    circles[circleCount++] = new TrackCircle(midX, midY, RoadRadius);
                }
            }
        }
        circles[circleCount++] = new TrackCircle(geometry.Idler.X, geometry.Idler.Y, geometry.IdlerRadius + 3f);

        int envelopeCount = 0;
        for (int i = 0; i < circleCount; i++)
        {
            while (envelopeCount >= 2 &&
                TangentNormalAngle(in circles[envelope[envelopeCount - 2]], in circles[envelope[envelopeCount - 1]]) >=
                TangentNormalAngle(in circles[envelope[envelopeCount - 1]], in circles[i]) - 0.00001f)
            {
                envelopeCount--;
            }
            envelope[envelopeCount++] = i;
        }

        int segmentCount = 0;
        length = 0f;
        AddSupportedTop(geometry, topSag, segments, ref segmentCount, ref length, out float topStart, out float topEnd, rightSide);

        float firstAngle = TangentNormalAngle(in circles[envelope[0]], in circles[envelope[1]]);
        AddArc(in circles[envelope[0]], topEnd - MathHelper.TwoPi, firstAngle,
            segments, ref segmentCount, ref length);
        for (int i = 0; i < envelopeCount - 1; i++)
        {
            TrackCircle from = circles[envelope[i]];
            TrackCircle to = circles[envelope[i + 1]];
            float angle = TangentNormalAngle(in from, in to);
            Vector2 normal = new(MathF.Cos(angle), MathF.Sin(angle));
            AddLine(from.Center + normal * from.Radius, to.Center + normal * to.Radius,
                segments, ref segmentCount, ref length);
            float nextAngle = i + 2 < envelopeCount
                ? TangentNormalAngle(in to, in circles[envelope[i + 2]])
                : topStart;
            AddArc(in to, angle, nextAngle, segments, ref segmentCount, ref length);
        }
        return segmentCount;
    }

    private static void AddSupportedTop(VehicleGeometry geometry, float sag, Span<TrackSegment> segments, ref int count,
        ref float length, out float firstAngle, out float lastAngle, bool rightSide)
    {
        Vector2[] rollers = rightSide ? geometry.RightRollers : geometry.LeftRollers;
        int lastSupport = rollers.Length + 1;
        Span<TrackCircle> supports = stackalloc TrackCircle[lastSupport + 1];
        supports[0] = new(geometry.Idler.X, geometry.Idler.Y, geometry.IdlerRadius + 3f);
        for (int i = 0; i < rollers.Length; i++)
            supports[i + 1] = new(rollers[i].X,rollers[i].Y,geometry.ReturnRadius);
        supports[lastSupport] = new(geometry.Sprocket.X, geometry.Sprocket.Y, geometry.EndWheelRadius + 3f);
        firstAngle = TangentNormalAngle(in supports[0], in supports[1]);
        lastAngle = TangentNormalAngle(in supports[lastSupport-1], in supports[lastSupport]);
        for (int i = 0; i < lastSupport; i++)
        {
            float angle = TangentNormalAngle(in supports[i], in supports[i + 1]);
            Vector2 normal = new(MathF.Cos(angle), MathF.Sin(angle));
            Vector2 start = supports[i].Center + normal * supports[i].Radius;
            Vector2 end = supports[i + 1].Center + normal * supports[i + 1].Radius;
            Vector2 mid = (start + end) * .5f + new Vector2(0, Math.Clamp(sag, 0, 8));
            AddLine(start, mid, segments, ref count, ref length);
            AddLine(mid, end, segments, ref count, ref length);
            if (i < lastSupport-1)
            {
                float next = TangentNormalAngle(in supports[i + 1], in supports[i + 2]);
                AddArc(in supports[i + 1], angle, next, segments, ref count, ref length);
            }
        }
    }

    internal static void Evaluate(ReadOnlySpan<TrackSegment> segments, int count, float length, float distance,
        out Vector2 position, out float rotation)
    {
        if (count <= 0 || length <= 0f || !float.IsFinite(distance))
        {
            position = default;
            rotation = 0f;
            return;
        }
        distance %= length;
        if (distance < 0f) { distance += length; }
        for (int i = 0; i < count; i++)
        {
            TrackSegment segment = segments[i];
            if (distance >= segment.Length && i < count - 1)
            {
                distance -= segment.Length;
                continue;
            }
            if (segment.Kind == 1)
            {
                float angle = segment.StartAngle + distance / segment.Radius;
                position = segment.Center + segment.Radius * new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                rotation = angle + MathHelper.PiOver2;
            }
            else
            {
                position = Vector2.Lerp(segment.Start, segment.End, distance / segment.Length);
                rotation = segment.Rotation;
            }
            return;
        }
        position = segments[count - 1].End;
        rotation = 0f;
    }

    private static float TangentNormalAngle(in TrackCircle from, in TrackCircle to)
    {
        Vector2 delta = to.Center - from.Center;
        float distance = delta.Length();
        float ratio = MathHelper.Clamp((from.Radius - to.Radius) / distance, -1f, 1f);
        float angle = MathF.Atan2(delta.Y, delta.X) - MathF.Acos(ratio);
        return angle < 0f ? angle + MathHelper.TwoPi : angle;
    }

    private static void AddLine(Vector2 start, Vector2 end, Span<TrackSegment> segments,
        ref int count, ref float totalLength)
    {
        if (count >= segments.Length) { return; }
        float segmentLength = Vector2.Distance(start, end);
        if (segmentLength <= 0.00001f) { return; }
        segments[count++] = new TrackSegment
        {
            Start = start,
            End = end,
            Length = segmentLength,
            Rotation = MathF.Atan2(end.Y - start.Y, end.X - start.X)
        };
        totalLength += segmentLength;
    }

    private static void AddArc(in TrackCircle circle, float startAngle, float endAngle,
        Span<TrackSegment> segments, ref int count, ref float totalLength)
    {
        if (count >= segments.Length) { return; }
        float segmentLength = circle.Radius * (endAngle - startAngle);
        if (segmentLength <= 0.00001f) { return; }
        segments[count++] = new TrackSegment
        {
            Center = circle.Center,
            Radius = circle.Radius,
            StartAngle = startAngle,
            Length = segmentLength,
            Kind = 1
        };
        totalLength += segmentLength;
    }

}
