using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleSteeringState
{
    internal float Heading, YawRate;
    private float target;
    private bool initialized, turning, latched;
    private bool automatic, commandHeld, completing, remotePose;
    internal float Projection => initialized ? MathF.Abs(MathF.Cos(Heading)) : 1;
    internal float DrawProjection => Projection + .502f * MathF.Abs(MathF.Sin(Heading));
    internal bool Aligned => !initialized || MathF.Abs(MathF.Sin(Heading)) < .015f;
    internal bool Preparing => !turning && !latched;
    internal bool Manoeuvring => turning || !latched;

    internal void Restore(float heading)
    {
        if (!float.IsFinite(heading)) return;
        Heading = MathHelper.WrapAngle(heading); YawRate = 0; initialized = true;
        turning = !Aligned;
        target = MathF.Round(Heading / MathF.PI) * MathF.PI;
        latched = false;
        remotePose = false;
        CancelAutomatic();
    }

    internal void Remote(float heading, float rate, Item item)
    {
        if (!float.IsFinite(heading) || !float.IsFinite(rate)) return;
        bool wasTurning = turning;
        remotePose = true;
        Heading = MathHelper.WrapAngle(heading); YawRate = rate; initialized = true;
        turning = !Aligned;
        if (wasTurning && !turning) automatic = false;
        if (turning || wasTurning) latched = true;
        if (item?.body != null) item.body.Dir = MathF.Cos(Heading) < 0 ? -1 : 1;
    }

    // A seat takeover can start halfway through a manoeuvre. Pick the next
    // aligned heading IN the measured direction, including across +/- pi.
    internal static float TurnTarget(float heading, float rate)
    {
        float turns = heading / MathF.PI;
        return MathF.PI * (rate > 0 ? MathF.Ceiling(turns) : rate < 0 ? MathF.Floor(turns) : MathF.Round(turns));
    }

    // Networking supplies an absolute sample, not another yaw integration.
    // Keep an active local command and its target through ordinary samples;
    // remote occupants and aircraft still use Remote with no local steering.
    internal void ReconcileWheeled(float heading, float rate, float seconds, bool relocated)
    {
        if (!float.IsFinite(heading + rate + seconds) || seconds <= 0f) return;
        bool reset = !initialized || relocated;
        float gain = reset ? 1f : 1f - MathF.Exp(-8f * MathF.Min(seconds, .1f));
        Heading += MathHelper.WrapAngle(heading - Heading) * gain;
        YawRate += (rate - YawRate) * gain;
        initialized = true;
        if (reset || remotePose || (!turning && !Aligned && MathF.Abs(rate) > 0f))
        {
            Heading = MathHelper.WrapAngle(Heading);
            turning = !Aligned;
            target = TurnTarget(Heading, rate);
            latched = turning;
            if (relocated || remotePose) CancelAutomatic();
        }
        remotePose = false;
    }

    internal static float AvailableTurnRate(float speed, float turnRadius, float lateralAcceleration)
    {
        float magnitude = MathF.Abs(speed);
        if (!(turnRadius > 0f && lateralAcceleration > 0f)) return 0f;
        return MathF.Min(MathF.Min(magnitude, WheeledTurnSpeed) / turnRadius,
            lateralAcceleration / MathF.Max(.01f, magnitude));
    }

    internal void ReleaseInput() => latched = false;
    internal void CancelAutomatic() { automatic = false; commandHeld = false; completing = false; }
    internal void ObserveRequest(float steering, bool allowed)
    {
        bool pressed = steering == 2;
        if (pressed && !commandHeld && allowed && !completing) automatic = true;
        commandHeld = pressed;
    }
    internal void ResolveControls(ref float steering, ref float throttle, ref float brake,
        float availablePower, bool hasDriver, bool engineRunning, in VehicleTelemetry previous)
    {
        bool pressed = steering == 2;
        float speed = MathF.Abs(previous.AverageGroundSpeed);
        bool enabled = hasDriver && engineRunning && availablePower > 0 && brake < .2f &&
            MathF.Abs(throttle) <= .01f && (pressed || steering == 0);
        bool allowed = enabled && previous.ContactCount >= 2 && (turning || speed <= WheeledEntrySpeed);
        ObserveRequest(steering, allowed);
        if (!allowed) automatic = false;
        if (!enabled || speed < .1f && MathF.Abs(previous.BeltSpeed) < .1f) completing = false;
        if (pressed) steering = 0;
        if (completing) { brake = 1; return; }
        if (!automatic) return;
        steering = turning ? MathF.Sign(target - Heading) : 1;
        throttle = .65f * availablePower * Math.Clamp((WheeledTurnSpeed - speed) / 1.5f, 0, 1);
    }

    internal void Step(Item item, float steering, float throttle, float brake, bool engineRunning,
        in VehicleDamageState damage, in DrivetrainSpec spec, ref TrackedDriveState drive,
        in VehicleTelemetry support, float dt)
    {
        if (item?.body == null || !float.IsFinite(dt) || dt <= 0) return;
        if (!initialized) { Heading = item.body.Dir < 0 ? MathF.PI : 0; initialized = true; }
        VehicleMobilitySpec mobility = VehicleGeometry.For(item).Mobility;
        if (mobility.Kind == VehicleMobilityKind.Wheeled) { StepWheeled(item, steering, brake, engineRunning, mobility, in drive, in support, dt); return; }
        if (steering == 0) { latched = false; BrakeYaw(item, damage.BrakeCapacity, in support, dt); return; }
        if (!turning && !latched)
        {
            if (MathF.Abs(support.AverageGroundSpeed) > .5f || drive.Gear != 1 || drive.PendingGear != 0) return;
            target = Heading + MathF.CopySign(MathF.PI, steering);
            turning = true; latched = true;
        }
        if (!turning) { YawRate = 0; return; }
        VehicleGeometry geometry = VehicleGeometry.For(item);
        float Gauge = geometry.TrackGaugeMetres;
        float mass = item.body.FarseerBody.Mass;
        bool powered = engineRunning && throttle > .05f && brake < .2f && drive.Gear == 1 &&
            drive.PendingGear == 0 && drive.Clutch > .15f && support.ContactCount >= 3 &&
            support.TotalLoad > mass * 9.81f * .3f && damage.TrackGrip > .2f &&
            damage.TransmissionEfficiency > .15f && MathF.Abs(item.body.Rotation) < .30f;
        if (!powered) { BrakeYaw(item, damage.BrakeCapacity, in support, dt); return; }

        float leadingSpeed = drive.EngineRpm * (MathF.PI / 30f) * spec.SprocketRadius /
            (spec.Gear1 * spec.FinalDrive) * drive.Clutch * throttle;
        float rateLimit = MathF.Min(.65f, 2 * leadingSpeed / Gauge);

        float force = MathF.Min(spec.MaxDriveForce, spec.PeakTorque * spec.Gear1 * spec.FinalDrive *
            spec.Efficiency / spec.SprocketRadius) * throttle;
        float surfaceGrip = 0; int supported = 0;
        for (int wheel = 0; wheel < geometry.RoadWheelCount; wheel++)
            if ((support.ContactMask & (1 << wheel)) != 0)
            { surfaceGrip += drive.SurfaceGrip?[wheel] ?? 1; supported++; }
        surfaceGrip = supported == 0 ? 0 : surfaceGrip / supported;
        float gripForce = support.TotalLoad * damage.TrackGrip * .7f * surfaceGrip;
        float torque = MathF.Max(0, MathF.Min(force, gripForce) * Gauge * .5f - support.TotalLoad * Gauge * .08f);
        float yawInertia = mass * (geometry.LengthMetres * geometry.LengthMetres + geometry.WidthMetres * geometry.WidthMetres) / 12f;
        float remaining = target - Heading;
        float direction = MathF.Sign(remaining);
        if (MathF.Sign(steering) != direction) target = MathF.Round(Heading / MathF.PI) * MathF.PI;
        remaining = target - Heading; direction = MathF.Sign(remaining);
        float acceleration = torque / MathF.Max(1, yawInertia);
        float stoppingRate = MathF.Sqrt(2f * acceleration * MathF.Abs(remaining));
        float desired = direction * MathF.Min(rateLimit, stoppingRate);
        YawRate += Math.Clamp(desired - YawRate, -acceleration * dt, acceleration * dt);
        float travel = YawRate * dt;
        if (MathF.Abs(travel) >= MathF.Abs(remaining) || MathF.Abs(remaining) < .001f)
        { Heading = target; YawRate = 0; turning = false; completing = automatic; automatic = false; }
        else Heading += travel;
        if (!turning) Heading = MathHelper.WrapAngle(Heading);
        item.body.Dir = MathF.Cos(Heading) < 0 ? -1 : 1;
    }

    private const float WheeledEntrySpeed = 9.5f, WheeledTurnSpeed = 4.5f, AfloatSteering = .45f;

    private void StepWheeled(Item item, float steering, float brake, bool engineRunning, VehicleMobilitySpec mobility,
        in TrackedDriveState drive, in VehicleTelemetry support, float dt)
    {
        float speed = MathF.Abs(support.AverageGroundSpeed);
        if (!engineRunning || brake >= .2f) steering = 0;
        if (!automatic && support.AverageGroundSpeed < 0) steering = -steering;
        if (steering == 0)
        {
            latched = false;
            if (turning) target = MathF.Round(Heading / MathF.PI) * MathF.PI;
        }
        else if (!turning && !latched)
        {
            if (speed > WheeledEntrySpeed || speed < .01f && !automatic) return;
            target = TurnTarget(Heading, steering);
            if (MathF.Abs(target - Heading) < .002f) target += MathF.CopySign(MathF.PI, steering);
            turning = true; latched = true;
        }
        if (!turning) { YawRate = 0; return; }
        if (steering != 0 && MathF.Sign(steering) != MathF.Sign(target - Heading))
            target = TurnTarget(Heading, steering);
        float remaining = target - Heading;
        bool afloat = mobility.Amphibious && item.InWater && support.ContactCount < 2;
        float lateralAcceleration = afloat ? AfloatSteering * 9.81f :
            support.ContactCount >= 2 ? drive.CorneringForce / MathF.Max(1, item.body.FarseerBody.Mass) : 0f;
        float limit = AvailableTurnRate(speed, mobility.TurnRadius, lateralAcceleration);
        float desiredYaw = MathF.Sign(remaining) * limit;
        float response = 1f - MathF.Exp(-dt * 8f);
        YawRate = Math.Clamp(YawRate + (desiredYaw - YawRate) * response, -limit, limit);
        float travel = YawRate * dt;
        if (travel * remaining > 0 && MathF.Abs(travel) >= MathF.Abs(remaining) || MathF.Abs(remaining) < .002f)
        { Heading = MathHelper.WrapAngle(target); YawRate = 0; turning = false; completing = automatic; automatic = false; }
        else Heading += travel;
        item.body.Dir = MathF.Cos(Heading) < 0 ? -1 : 1;
    }

    private void BrakeYaw(Item item, float brakeCapacity, in VehicleTelemetry support, float dt)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        float Gauge = geometry.TrackGaugeMetres;
        float inertia = item.body.FarseerBody.Mass * (geometry.LengthMetres * geometry.LengthMetres + geometry.WidthMetres * geometry.WidthMetres) / 12f;
        float resistance = MathF.Max(0, support.TotalLoad) * Gauge * (.08f + .12f * brakeCapacity);
        float nextRate = MathF.CopySign(MathF.Max(0, MathF.Abs(YawRate) - resistance / MathF.Max(1, inertia) * dt), YawRate);
        float travel = (YawRate + nextRate) * .5f * dt;
        if (turning && MathF.Sign(travel) == MathF.Sign(target - Heading) && MathF.Abs(travel) >= MathF.Abs(target - Heading))
        { Heading = MathHelper.WrapAngle(target); YawRate = 0; turning = false; }
        else { Heading += travel; YawRate = nextRate; }
        item.body.Dir = MathF.Cos(Heading) < 0 ? -1 : 1;
    }
}
