using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal sealed class TruckVisualPose
{
    [InlineArray(WheelDriveline.Axles)]
    private struct Axles { private float first; }

    private Axles offsets, previousOffsets, shownOffsets, angles, increments, shownAngles;
    private Vector2 origin;
    private float rotation, seconds, scale, sag, rest, spinScale, turnScale;
    private float turn, turnStep, shownTurn, previousHeading, elapsed, remaining;
    private bool local, remote, initialized;
    private byte lastSequence;
    internal float Heading { get; private set; }
    internal float DrawHeading { get; private set; }
    internal ReadOnlySpan<float> Offsets => offsets;
    internal float DrawOffset(int axle) => shownOffsets[axle];
    internal float Angle(int axle, bool positiveZ) => shownAngles[axle] + (positiveZ ? shownTurn : -shownTurn);

    private float Offset(int i, ReadOnlySpan<WheelContact> solved, byte mask, ulong packed)
    {
        float compression = i < solved.Length && (mask & 1 << i) != 0 && solved[i].Load > 0 && float.IsFinite(solved[i].Compression)
            ? solved[i].Compression : (byte)(packed >> (8 * i)) * (rest / 255f);
        return (sag - compression) * scale;
    }

    internal void Update(Item item, in VehicleSpec spec, in TrackVisualMotion motion, ulong packed, bool sampled, byte sequence, float dt)
    {
        var steering = item.GetComponent<VostokVehicleComponent>()?.Steering;
        bool replica = sampled && !motion.UsesLocalContacts;
        bool reset = !initialized || local != motion.UsesLocalContacts || replica != remote;
        local = motion.UsesLocalContacts;
        remote = replica;
        initialized = true;
        previousHeading = Heading;
        Heading = DrawHeading = steering?.Heading ?? 0;
        if (reset) previousHeading = Heading;
        origin = item.body.SimPosition;
        rotation = item.body.Rotation;
        seconds = dt;
        scale = ConvertUnits.ToDisplayUnits(1f) / item.Scale;
        float omega = MathF.Tau * spec.Suspension.FrequencyHz;
        sag = (GameMain.World?.Gravity.Length() ?? 9.80665f) * MathF.Abs(item.body.FarseerBody.GravityScale) / (omega * omega);
        rest = spec.Suspension.RestLength;
        spinScale = -scale * dt / spec.Geometry.WheelRadius;
        turnScale = spec.Geometry.TrackGaugeMetres * .5f / (spec.Geometry.WheelRadius * spec.Geometry.NominalScale * .01f);
        float yaw = MathHelper.WrapAngle(Heading - previousHeading);
        turnStep = (yaw != 0f && MathF.Abs(yaw) < MathHelper.PiOver2 ? yaw : (steering?.YawRate ?? 0) * dt) * turnScale;
        turn = shownTurn = MathHelper.WrapAngle(turn + turnStep);
        if (reset || !remote) elapsed = remaining = 0;
        else if (sequence != lastSequence) { remaining = MathF.Min(.1f, elapsed); elapsed = 0; }
        elapsed += dt;
        lastSequence = sequence;
        float blend = remaining > dt ? dt / remaining : 1f;
        remaining = MathF.Max(0, remaining - dt);
        ReadOnlySpan<WheelContact> solved = local ? Plugin.TruckContacts(item.ID) : default;
        for (int i = 0; i < WheelDriveline.Axles; ++i)
        {
            float target = sampled ? Offset(i, solved, motion.ContactMask, packed) : 0f;
            previousOffsets[i] = reset ? target : offsets[i];
            offsets[i] = shownOffsets[i] = MathHelper.Lerp(previousOffsets[i], target, blend);
            increments[i] = motion.WheelSpeed(i) * spinScale;
            angles[i] = shownAngles[i] = MathHelper.WrapAngle(angles[i] + increments[i]);
        }
    }

    internal void Prepare(Item item)
    {
        float alpha = (float)Timing.Alpha;
        if (local && Plugin.TryGetVehicleTelemetry(item.ID, out VehicleTelemetry latest))
        {
            float now = item.GetComponent<VostokVehicleComponent>()?.Steering.Heading ?? Heading;
            float delta = MathHelper.WrapAngle(now - Heading);
            DrawHeading = Heading + alpha * delta;
            shownTurn = turn + alpha * delta * turnScale;
            ReadOnlySpan<WheelContact> solved = Plugin.TruckContacts(item.ID);
            Vector2 translation = (item.body.SimPosition - origin) * alpha;
            float tilt = Timing.InterpolateRotation(rotation, item.body.Rotation);
            (float s, float c) = MathF.SinCos(tilt - rotation);
            Vector2 up = new(-MathF.Sin(tilt), MathF.Cos(tilt));
            for (int i = 0; i < WheelDriveline.Axles; ++i)
            {
                shownOffsets[i] = Offset(i, solved, latest.ContactMask, latest.PackedCompressions);
                shownAngles[i] = angles[i] + alpha * WheelDriveline.Speed(latest.WheelSpeeds, i) * spinScale;
                if (i >= solved.Length || (latest.ContactMask & 1 << i) == 0 || !(solved[i].Load > 0)) continue;
                ref readonly WheelContact contact = ref solved[i];
                float support = Vector2.Dot(up, contact.Normal);
                if (!(support > .2f)) continue;
                Vector2 arm = contact.Hub - origin;
                Vector2 arc = new((c - 1f) * arm.X - s * arm.Y, s * arm.X + (c - 1f) * arm.Y);
                Vector2 shift = translation + arc - contact.SurfaceVelocity * (seconds * alpha);
                float excess = Vector2.Dot(shift, contact.Normal) / support;
                if (MathF.Abs(excess) < rest) shownOffsets[i] += excess * scale;
            }
            return;
        }

        DrawHeading = previousHeading + MathHelper.WrapAngle(Heading - previousHeading) * alpha;
        shownTurn = turn + (alpha - 1f) * turnStep;
        for (int i = 0; i < WheelDriveline.Axles; ++i)
        {
            shownOffsets[i] = MathHelper.Lerp(previousOffsets[i], offsets[i], alpha);
            shownAngles[i] = angles[i] + (alpha - 1f) * increments[i];
        }
    }
}
