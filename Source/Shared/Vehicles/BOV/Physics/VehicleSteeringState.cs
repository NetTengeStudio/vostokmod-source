using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleSteeringState
{
    internal const float MaxSteerAngle = 0.5934f; // ~34 deg centerline lock (KamAZ-4310)
    internal float Heading, YawRate, SteerAngle;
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
        Heading = MathHelper.WrapAngle(heading); YawRate = 0; SteerAngle = 0; initialized = true;
        turning = !Aligned;
        target = MathF.Round(Heading / MathF.PI) * MathF.PI;
        latched = false;
        remotePose = false;
        CancelAutomatic();
    }

    internal void Remote(float heading, float rate, Item item, float steerAngle = 0f)
    {
        if (!float.IsFinite(heading) || !float.IsFinite(rate)) return;
        bool wasTurning = turning;
        remotePose = true;
        Heading = MathHelper.WrapAngle(heading); YawRate = rate;
        SteerAngle = float.IsFinite(steerAngle) ? Math.Clamp(steerAngle, -MaxSteerAngle, MaxSteerAngle) : 0f;
        initialized = true;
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
    internal void ReconcileWheeled(float heading, float rate, float steerAngle, float seconds, bool relocated)
    {
        if (!float.IsFinite(heading + rate + steerAngle + seconds) || seconds <= 0f) return;
        bool reset = !initialized || relocated;
        float gain = reset ? 1f : 1f - MathF.Exp(-8f * MathF.Min(seconds, .1f));
        Heading = MathHelper.WrapAngle(Heading + MathHelper.WrapAngle(heading - Heading) * gain);
        YawRate += (rate - YawRate) * gain;
        float clampedSteer = Math.Clamp(steerAngle, -MaxSteerAngle, MaxSteerAngle);
        SteerAngle += (clampedSteer - SteerAngle) * (reset ? 1f : 1f - MathF.Exp(-14f * MathF.Min(seconds, .1f)));
        initialized = true;
        turning = !Aligned;
        latched = false;
        if (reset || remotePose) CancelAutomatic();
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
        float availablePower, bool hasDriver, bool engineRunning, in VehicleTelemetry previous, bool wheeled = false)
    {
        if (wheeled)
        {
            // Wheeled vehicles use real Ackermann steering (no tank pivot auto-spin).
            automatic = false;
            completing = false;
            commandHeld = false;
            return;
        }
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
        // Real Ackermann steering for 6x6 wheeled trucks:
        // - Steering input turns the front kingpins even at 0 speed (NO tank spin in place).
        // - Yaw rate integrates ONLY from rolling speed: omega = (v / L) * tan(delta),
        //   limited by tire lateral grip and front-axle snow slip.
        // - Reverse motion naturally flips yaw sign for authentic 2-3 point turns.
        float signedSpeed = support.AverageGroundSpeed;
        float absSpeed = MathF.Abs(signedSpeed);

        // 1. Hydraulic power-steering actuator (works at standstill; engine off = heavier manual effort).
        float steerRate = engineRunning ? 1.65f : 0.60f;
        if (absSpeed < 0.25f) steerRate *= 0.80f; // tire scrub resistance at standstill

        if (steering == 2f)
        {
            // Quick-center steering wheel (T key) — straightens wheels without spinning chassis.
            float step = MathF.Max(steerRate * 1.4f, 2.2f) * dt;
            if (MathF.Abs(SteerAngle) <= step) SteerAngle = 0f;
            else SteerAngle -= MathF.CopySign(step, SteerAngle);
        }
        else if (MathF.Abs(steering) > 0.01f)
        {
            // A (steering = -1) turns driver's left (+SteerAngle -> +Z when facing -X);
            // D (steering = +1) turns driver's right (-SteerAngle -> -Z when facing -X).
            float targetSteer = Math.Clamp(-steering, -1f, 1f) * MaxSteerAngle;
            float delta = targetSteer - SteerAngle;
            float maxStep = steerRate * dt;
            SteerAngle = Math.Clamp(SteerAngle + Math.Clamp(delta, -maxStep, maxStep), -MaxSteerAngle, MaxSteerAngle);
        }
        else if (absSpeed > 0.06f && support.ContactCount >= 1)
        {
            // Caster / pneumatic-trail self-centering scales with rolling speed;
            // wheels hold their turned angle when parked at zero speed.
            float selfCenter = Math.Clamp(absSpeed * 0.55f, 0f, 2.2f) * dt;
            if (MathF.Abs(SteerAngle) <= selfCenter) SteerAngle = 0f;
            else SteerAngle -= MathF.CopySign(selfCenter, SteerAngle);
        }

        // 2. Chassis yaw rate from Ackermann rolling kinematics (ZERO rotation at standstill).
        bool afloat = mobility.Amphibious && item.InWater && support.ContactCount < 2;
        if (absSpeed < 0.025f || (!afloat && support.ContactCount < 1))
        {
            YawRate *= MathF.Exp(-24f * dt);
            if (MathF.Abs(YawRate) < 1e-4f) YawRate = 0f;
            turning = !Aligned;
            item.body.Dir = MathF.Cos(Heading) < 0 ? -1 : 1;
            return;
        }

        VehicleGeometry geometry = VehicleGeometry.For(item);
        float wheelbase = MathF.Max(2.2f, geometry.LengthMetres * 0.512f); // ~3.97 m on K-4310
        float desiredYaw = (signedSpeed / wheelbase) * MathF.Tan(SteerAngle);

        // Front-axle snow/tire slip understeer: heavy spin reduces cornering authority,
        // while 6x6 driven front axle still pulls the nose through deep snow.
        float frontSlip = MathF.Abs(drive.Wheels[0].Speed - signedSpeed);
        float slipGrip = Math.Clamp(1f / (1f + 0.14f * frontSlip), 0.42f, 1f);
        if (brake >= 0.5f && absSpeed > 0.5f) slipGrip *= 0.65f; // heavy braking reduces front steering authority
        desiredYaw *= slipGrip;

        float mass = MathF.Max(1f, item.body.FarseerBody.Mass);
        float lateralAcc = afloat
            ? AfloatSteering * 9.81f
            : MathF.Max(1.9f, drive.CorneringForce / mass);
        float maxRate = lateralAcc / MathF.Max(0.45f, absSpeed);
        desiredYaw = Math.Clamp(desiredYaw, -maxRate, maxRate);

        // Subtle lane-straightening assist ONLY when wheels are centered, rolling, and within +-8 deg of 0/180.
        if (MathF.Abs(SteerAngle) < 0.035f && absSpeed > 0.35f)
        {
            float nearest = MathF.Round(Heading / MathF.PI) * MathF.PI;
            float err = MathHelper.WrapAngle(nearest - Heading);
            if (MathF.Abs(err) < 0.14f)
            {
                desiredYaw += Math.Clamp(err * 3.2f, -0.35f, 0.35f);
            }
        }

        float response = 1f - MathF.Exp(-dt * 8.5f);
        YawRate += (desiredYaw - YawRate) * response;
        Heading = MathHelper.WrapAngle(Heading + YawRate * dt);
        turning = !Aligned;
        latched = false;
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
