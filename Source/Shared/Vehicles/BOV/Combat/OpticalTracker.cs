using System;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Combat;

internal enum TrackPhase : byte { Off, Acquiring, Tracking, Coasting, Lost }

internal enum TrackLoss : byte { None, NoContrast, Occluded, OutOfGate, OutOfRange, OutOfArc, TargetRemoved, OperatorLost, Damaged, Released }

internal sealed class TrackerSpec
{
    internal readonly float LockSeconds, CoastSeconds, GatePixels, Noise, MinimumContrast, MaximumRate, Alpha, Beta;

    internal TrackerSpec(XElement e)
    {
        LockSeconds = VehicleModelData.Number(e, "lockSeconds", .05f, 10f);
        CoastSeconds = VehicleModelData.Number(e, "coastSeconds", .05f, 10f);
        GatePixels = VehicleModelData.Number(e, "gatePixels", 2f, 512f);
        Noise = VehicleModelData.Number(e, "noiseMilliradians", 0f, 20f) * .001f;
        MinimumContrast = VehicleModelData.Number(e, "minimumContrast", .01f, 1f);
        MaximumRate = VehicleModelData.Number(e, "maximumRateDegrees", 1f, 180f) * MathF.PI / 180f;
        Alpha = VehicleModelData.Number(e, "alpha", .05f, 1f);
        Beta = VehicleModelData.Number(e, "beta", .001f, 1f);
    }

    internal TrackerSpec(float lockSeconds, float coastSeconds, float gatePixels, float noise, float minimumContrast, float maximumRate, float alpha = .5f, float beta = .15f)
    {
        LockSeconds = lockSeconds; CoastSeconds = coastSeconds; GatePixels = gatePixels; Noise = noise; MinimumContrast = minimumContrast;
        MaximumRate = maximumRate; Alpha = alpha; Beta = beta;
    }
}

internal struct TrackMeasurement
{
    internal bool Valid;
    internal bool ObservedDestroyed;
    internal float Angle, Range, Contrast;
    internal Vector2 Position, Velocity;
    internal TrackLoss Fault;
}

internal struct TrackState
{
    internal TrackPhase Phase;
    internal TrackLoss Loss;
    internal ushort TargetId;
    internal float Angle, Rate, Range, LockAge, CoastAge, Quality;
    internal Vector2 Position, Velocity;
    internal uint Samples;
    internal bool ObservedDestroyed;

    internal readonly bool Active => Phase is TrackPhase.Acquiring or TrackPhase.Tracking or TrackPhase.Coasting;
    internal readonly bool Locked => Phase == TrackPhase.Tracking;
}

internal static class OpticalTracker
{
    internal static float Contrast(float signature, float range, float visibility, float smokeTransmission, float health)
    {
        if (!(range >= 0f) || !(visibility > 0f)) return 0f;
        float quality = Math.Clamp((health - .25f) / .75f, 0f, 1f);
        return Math.Clamp(signature, 0f, 1f) * MathF.Exp(-range / visibility) * Math.Clamp(smokeTransmission, 0f, 1f) * quality;
    }

    internal static float GateRadians(TrackerSpec spec, SightSpec sight, float zoom) => spec.GatePixels * sight.PixelAngle(zoom);

    internal static void Engage(ref TrackState state, in TrackMeasurement measurement, ushort targetId)
    {
        state = new TrackState
        {
            Phase = TrackPhase.Acquiring, TargetId = targetId, Angle = measurement.Angle, Range = measurement.Range,
            Position = measurement.Position, Velocity = measurement.Velocity, Quality = measurement.Contrast, ObservedDestroyed = measurement.ObservedDestroyed
        };
    }

    internal static void Release(ref TrackState state, TrackLoss loss)
    {
        state.Phase = loss == TrackLoss.Released || loss == TrackLoss.None ? TrackPhase.Off : TrackPhase.Lost;
        state.Loss = loss; state.TargetId = 0; state.LockAge = state.CoastAge = 0f; state.Rate = 0f; state.Velocity = Vector2.Zero;
    }

    internal static void Step(TrackerSpec spec, SightSpec sight, ref TrackState state, in TrackMeasurement measurement, float zoom, float dt)
    {
        if (!state.Active || !(dt > 0f) || !float.IsFinite(dt)) return;
        if (measurement.Fault is TrackLoss.TargetRemoved or TrackLoss.OperatorLost or TrackLoss.Damaged or TrackLoss.OutOfRange or TrackLoss.OutOfArc)
        { Release(ref state, measurement.Fault); return; }
        float predicted = MathHelper.WrapAngle(state.Angle + state.Rate * dt);
        state.Position += state.Velocity * dt;
        float gate = GateRadians(spec, sight, zoom);
        bool usable = measurement.Valid && measurement.Contrast >= spec.MinimumContrast && float.IsFinite(measurement.Angle);
        float noise = usable ? Noise(spec, sight, zoom, measurement.Contrast, state.Samples) : 0f;
        float innovation = usable ? MathHelper.WrapAngle(measurement.Angle + noise - predicted) : 0f;
        if (usable && MathF.Abs(innovation) <= gate)
        {
            state.Samples++;
            state.Angle = MathHelper.WrapAngle(predicted + spec.Alpha * innovation);
            state.Rate = Math.Clamp(state.Rate + spec.Beta * innovation / dt, -spec.MaximumRate, spec.MaximumRate);
            state.Range = measurement.Range; state.Quality = measurement.Contrast;
            state.ObservedDestroyed = measurement.ObservedDestroyed;
            state.Position = measurement.Position; state.Velocity = measurement.Velocity;
            state.CoastAge = 0f; state.Loss = TrackLoss.None;
            state.LockAge = MathF.Min(spec.LockSeconds, state.LockAge + dt);
            state.Phase = state.LockAge >= spec.LockSeconds ? TrackPhase.Tracking : TrackPhase.Acquiring;
            return;
        }
        state.Angle = predicted;
        state.Loss = !measurement.Valid ? measurement.Fault == TrackLoss.None ? TrackLoss.Occluded : measurement.Fault
            : measurement.Contrast < spec.MinimumContrast ? TrackLoss.NoContrast : TrackLoss.OutOfGate;
        if (state.Phase == TrackPhase.Acquiring)
        {
            state.LockAge = 0f;
            state.CoastAge += dt;
            if (state.CoastAge >= spec.CoastSeconds) Release(ref state, state.Loss);
            return;
        }
        state.Phase = TrackPhase.Coasting;
        state.CoastAge += dt;
        if (state.CoastAge >= spec.CoastSeconds) Release(ref state, state.Loss);
    }

    private static float Noise(TrackerSpec spec, SightSpec sight, float zoom, float contrast, uint sample)
    {
        uint x = sample * 0x9E3779B1u ^ 0x85EBCA77u;
        x ^= x >> 16; x *= 0x7FEB352Du; x ^= x >> 15; x *= 0x846CA68Bu; x ^= x >> 16;
        float a = (x & 0xffff) / 65535f, b = (x >> 16) / 65535f;
        float sigma = spec.Noise / MathF.Max(.05f, contrast) + .3f * sight.PixelAngle(zoom);
        return (a + b - 1f) * 2.449f * sigma;
    }
}
