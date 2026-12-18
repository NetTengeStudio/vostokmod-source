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
    private float scale, sag, rest, travel, spinScale, turnScale;
    private float turn, turnStep, shownTurn, previousHeading, previousSteer, elapsed, remaining;
    private bool local, remote, initialized;
    private byte lastSequence;
    internal float Heading { get; private set; }
    internal float DrawHeading { get; private set; }
    internal float SteerAngle { get; private set; }
    internal float DrawSteerAngle { get; private set; }
    internal ReadOnlySpan<float> Offsets => offsets;
    internal float DrawOffset(int axle) => shownOffsets[axle];
    internal float Angle(int axle, bool positiveZ) => shownAngles[axle] + (positiveZ ? shownTurn : -shownTurn);

    private float Offset(int i, ReadOnlySpan<WheelContact> solved, ulong packed)
    {
        if (i < solved.Length && solved[i].Axle.Valid)
            return (solved[i].Axle.Sag - solved[i].Compression) * scale;
        return (sag - TruckAxleFrame.Stroke(packed, i, rest, travel)) * scale;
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
        previousSteer = SteerAngle;
        Heading = DrawHeading = steering?.Heading ?? 0;
        SteerAngle = DrawSteerAngle = steering?.SteerAngle ?? 0;
        if (reset) { previousHeading = Heading; previousSteer = SteerAngle; }
        scale = ConvertUnits.ToDisplayUnits(1f) / item.Scale;
        sag = TruckAxleFrame.StaticSag((GameMain.World?.Gravity.Length() ?? 9.80665f) *
            MathF.Abs(item.body.FarseerBody.GravityScale), spec.Suspension.FrequencyHz);
        rest = spec.Suspension.RestLength;
        travel = spec.Suspension.ProbeTravel;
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
            float target = sampled ? Offset(i, solved, packed) : 0f;
            previousOffsets[i] = reset ? target : offsets[i];
            offsets[i] = shownOffsets[i] = MathHelper.Lerp(previousOffsets[i], target, blend);
            increments[i] = i < solved.Length && solved[i].Axle.Valid && solved[i].RadiusMetres > 0
                ? -dt * solved[i].RimSpeed / solved[i].RadiusMetres : motion.WheelSpeed(i) * spinScale;
            angles[i] = shownAngles[i] = MathHelper.WrapAngle(angles[i] + increments[i]);
        }
    }

    internal void Prepare(Item item)
    {
        float alpha = (float)Timing.Alpha;
        if (local && Plugin.TryGetVehicleTelemetry(item.ID, out VehicleTelemetry latest))
        {
            float now = item.GetComponent<VostokVehicleComponent>()?.Steering.Heading ?? Heading;
            float nowSteer = item.GetComponent<VostokVehicleComponent>()?.Steering.SteerAngle ?? SteerAngle;
            float delta = MathHelper.WrapAngle(now - Heading);
            DrawHeading = Heading + alpha * delta;
            DrawSteerAngle = SteerAngle + alpha * (nowSteer - SteerAngle);
            shownTurn = turn + alpha * delta * turnScale;
            ReadOnlySpan<WheelContact> solved = Plugin.TruckContacts(item.ID);
            // VehicleMeshRenderer already called body.UpdateDrawPosition(). Use
            // that transform (including vanilla position/rotation smoothing).
            Vector2 drawOrigin = ConvertUnits.ToSimUnits(item.body.DrawPosition -
                (item.body.Submarine?.DrawPosition ?? Vector2.Zero));
            (float s, float c) = MathF.SinCos(item.body.DrawRotation);
            Vector2 drawUp = new(-s, c);
            float projection = MathF.Cos(DrawHeading);
            for (int i = 0; i < WheelDriveline.Axles; ++i)
            {
                shownOffsets[i] = Offset(i, solved, latest.PackedCompressions);
                float nominalSpeed = i < solved.Length && solved[i].Axle.Valid && solved[i].RadiusRatio > 0
                    ? solved[i].RimSpeed / solved[i].RadiusRatio : WheelDriveline.Speed(latest.WheelSpeeds, i);
                shownAngles[i] = angles[i] + alpha * nominalSpeed * spinScale;
                if (i >= solved.Length) continue;
                ref readonly WheelContact contact = ref solved[i];
                if (!contact.Axle.Valid || contact.Normal.LengthSquared() < 0.5f) continue;
                if ((latest.ContactMask & (1 << i)) == 0 && contact.Compression <= contact.Axle.FreeCompression + 1e-4f) continue;
                float compression = contact.Axle.DrawCompression(contact.Compression, contact.Normal,
                    contact.SurfaceVelocity, drawOrigin, drawUp, projection, alpha);
                shownOffsets[i] = (contact.Axle.Sag - compression) * scale;
            }
            return;
        }

        DrawHeading = previousHeading + MathHelper.WrapAngle(Heading - previousHeading) * alpha;
        DrawSteerAngle = MathHelper.Lerp(previousSteer, SteerAngle, alpha);
        shownTurn = turn + (alpha - 1f) * turnStep;
        for (int i = 0; i < WheelDriveline.Axles; ++i)
        {
            shownOffsets[i] = MathHelper.Lerp(previousOffsets[i], offsets[i], alpha);
            shownAngles[i] = angles[i] + (alpha - 1f) * increments[i];
        }
    }
}
