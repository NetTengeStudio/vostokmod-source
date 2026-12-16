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
    private bool automatic, commandHeld, completing;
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
        CancelAutomatic();
    }

    internal void Remote(float heading, float rate, Item item)
    {
        if (!float.IsFinite(heading) || !float.IsFinite(rate)) return;
        bool wasTurning = turning;
        Heading = MathHelper.WrapAngle(heading); YawRate = rate; initialized = true;
        turning = !Aligned;
        if (wasTurning && !turning) automatic = false;
        if (turning || wasTurning) latched = true;
        if (item?.body != null) item.body.Dir = MathF.Cos(Heading) < 0 ? -1 : 1;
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
        float availablePower, bool hasDriver, bool engineRunning, bool stopped)
    {
        bool pressed = steering == 2;
        ObserveRequest(steering, hasDriver && engineRunning && brake < .2f);
        if (completing && stopped) completing = false;
        if (!hasDriver || !engineRunning || brake >= .2f || MathF.Abs(throttle) > .01f)
        { automatic = false; completing = false; }
        if (pressed) steering = 0;
        if (completing) { steering = 0; throttle = 0; brake = MathF.Max(brake, .65f); return; }
        if (!automatic) return;
        steering = turning ? MathF.Sign(target - Heading) : 1;
        throttle = .65f * availablePower;

    }

    internal void Step(Item item, float steering, float throttle, float brake, bool engineRunning,
        in VehicleDamageState damage, in DrivetrainSpec spec, ref TrackedDriveState drive,
        in VehicleTelemetry support, float dt)
    {
        if (item?.body == null || !float.IsFinite(dt) || dt <= 0) return;
        if (!initialized) { Heading = item.body.Dir < 0 ? MathF.PI : 0; initialized = true; }
        VehicleMobilitySpec mobility = VehicleGeometry.For(item).Mobility;
        if (mobility.Kind == VehicleMobilityKind.Wheeled) { StepWheeled(item, steering, throttle, brake, engineRunning, mobility, in damage, in drive, in support, dt); return; }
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

    private void StepWheeled(Item item, float steering, float throttle, float brake, bool engineRunning, VehicleMobilitySpec mobility,
        in VehicleDamageState damage, in TrackedDriveState drive, in VehicleTelemetry support, float dt)
    {
        if (steering == 0) latched = false;
        if (steering != 0 && !turning && !latched)
        {
            if (MathF.Abs(support.AverageGroundSpeed) > WheeledEntrySpeed || !engineRunning || brake >= .2f) return;
            target = Heading + MathF.CopySign(MathF.PI, steering);
            turning = true; latched = true;
        }
        if (!turning) { YawRate = 0; return; }
        float remaining = target - Heading;
        if (steering != 0 && MathF.Sign(steering) != MathF.Sign(remaining))
        {
            target = MathF.Round(Heading / MathF.PI) * MathF.PI;
            remaining = target - Heading;
        }
        float grip = support.ContactCount >= 2 ? Math.Clamp(damage.TrackGrip, 0, 1) : mobility.Amphibious && item.InWater ? AfloatSteering : 0;
        float wheelSpeed = MathF.Min(MathF.Abs(drive.BeltSpeed), WheeledTurnSpeed) * grip;
        int snowy = 0;
        float snowCompaction = 0f;
        for (int axle = 0; axle < WheeledSnow.Axles; axle++)
        {
            if ((support.ContactMask & (1 << axle)) == 0) continue;
            WheeledSnow.Unpack(support.WheelSnow, axle, out float depth, out float compaction, out _);
            if (depth > 0) { snowy++; snowCompaction += compaction; }
        }
        if (snowy > 0)
            wheelSpeed = MathHelper.Lerp(wheelSpeed, WheeledSnow.SteeringSpeed(wheelSpeed, snowCompaction / snowy),
                (float)snowy / support.ContactCount);
        float desiredYaw = MathF.Sign(remaining) * wheelSpeed / mobility.TurnRadius;
        YawRate += (desiredYaw - YawRate) * (1f - MathF.Exp(-dt * 8f));
        float travel = YawRate * dt;
        if (MathF.Abs(travel) >= MathF.Abs(remaining) || MathF.Abs(remaining) < .002f)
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
