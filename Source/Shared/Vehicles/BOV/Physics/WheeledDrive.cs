using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal struct WheelContact
{
    internal Vector2 Ground, Point, Hub, Arm, Normal, Tangent, SurfaceVelocity;
    internal float Load, Grip, Rolling, Compression, SurfaceInverseMass, Impulse, RadiusRatio;
    internal float SnowDepth, SnowCompaction, SnowSinkage, SnowDensity, SnowCohesion;
    internal float SlipRatio, SlipSpeed, GroundSpeed, ShearWork, Travel, PlowWork;
    internal float SoilResistance, PlowResistance, ResistanceImpulse;
    internal byte Surface;
}

internal static class WheeledDrive
{
    private static float TorqueAtRpm(float rpm, in DrivetrainSpec spec)
    {
        if (rpm >= spec.RedlineRpm * 1.08f) { return 0f; }
        float factor;
        if (rpm <= spec.PeakTorqueRpm)
        {
            float range = MathF.Max(spec.PeakTorqueRpm - spec.IdleRpm, 1f);
            float t = Smooth01(Math.Clamp((rpm - spec.IdleRpm) / range, 0f, 1f));
            factor = 0.72f + 0.28f * t;
        }
        else
        {
            float ratedRpm = Math.Clamp(spec.RatedRpm, spec.PeakTorqueRpm + 1, spec.RedlineRpm);
            float ratedTorque = spec.MaximumPowerWatts / (ratedRpm * (MathF.PI / 30f));
            float range = MathF.Max(ratedRpm - spec.PeakTorqueRpm, 1f);
            float t = Smooth01(Math.Clamp((rpm - spec.PeakTorqueRpm) / range, 0f, 1f));
            factor = 1f - MathF.Max(0, 1f - ratedTorque / spec.PeakTorque) * t;
        }
        return MathF.Min(spec.PeakTorque * MathF.Max(factor, 0f),
            spec.MaximumPowerWatts / MathF.Max(1, rpm * (MathF.PI / 30f)));
    }

    private static float Smooth01(float value) => value * value * (3 - 2 * value);

    private const float RadiansPerRpm = MathF.PI / 30f;

    private struct WheelConstraint
    {
        internal float InverseWheel, Softness, InverseContact, Radius, Limit, Stiffness, Drive, BrakeLimit, BrakeImpulse, InitialSlip, ResistanceInverse;
    }

    internal static float AxleShare(ReadOnlySpan<float> axles, float center, int axle)
    {
        if (axles.Length < 2 || (uint)axle >= (uint)axles.Length) return 0;
        float rear = 0;
        for (int i = 1; i < axles.Length; i++) rear += axles[i];
        rear /= axles.Length - 1;
        float front = Math.Clamp((rear - center) / (rear - axles[0]), 0, 1);
        return axle == 0 ? front : (1 - front) / (axles.Length - 1);
    }

    internal static float SuspensionForce(float compression, float length, float normalVelocity,
        float normalGravity, float spring, float damper, float bumpLength, float bumpRate,
        float inverseMass, float support, float dt)
    {
        if (!(support > .2f) || !(dt > 0)) return 0;
        float penetration = MathF.Max(0, bumpLength - length);
        float stiffness = spring + (penetration > 0 ? bumpRate : 0);
        float bumpDamper = penetration > 0 ? damper * 1.45f : damper;
        float force = (spring * compression + bumpRate * penetration) * support -
            bumpDamper * (normalVelocity + normalGravity * dt);
        return MathF.Max(0, force / (1 + (bumpDamper + stiffness * support * dt) * dt * inverseMass));
    }

    internal static void Step(ref TrackedDriveState state, in DrivetrainSpec drivetrain, WheeledSpec spec,
        Span<WheelContact> contacts, byte contactMask, float throttle, float brake, bool running,
        float engineHealth, float transmissionHealth, float tractionProjection, float mass, float inertia,
        Vector2 velocity, float spin, Vector2 gravity, float groundSpeed, float dt, float brakeCapacity = 1)
    {
        if (!(dt > 0) || !float.IsFinite(dt) || !(mass > 0) || !float.IsFinite(mass) || !(inertia > 0) || !float.IsFinite(inertia)) return;
        if (contacts.Length != WheelDriveline.Axles) throw new ArgumentException("A wheeled step requires one contact slot per axle.");
        if (!state.WheelsInitialized)
        {
            for (int i = 0; i < WheelDriveline.Axles; i++) state.Wheels[i].Speed = state.BeltSpeed;
            state.WheelsInitialized = true;
        }
        if (!state.WheeledInitialized)
        {
            state.EngineRpm = running ? drivetrain.IdleRpm : 0;
            state.WheeledInitialized = true;
        }
        throttle = float.IsFinite(throttle) ? Math.Clamp(throttle, -1, 1) : 0;
        brake = float.IsFinite(brake) ? Math.Clamp(brake, 0, 1) : 1;
        if (!running) { state.Clutch = 0; state.Gear = state.PendingGear = 0; state.ShiftTimer = 0; }
        int direction = throttle > 0 ? 1 : throttle < 0 ? -1 : 0;
        float request = MathF.Abs(throttle);
        float engineOutput = Math.Clamp(engineHealth, 0, 1);
        float available = TorqueAtRpm(state.EngineRpm, in drivetrain) * engineOutput;
        float inverseEngine = 1 / drivetrain.EngineInertia;
        Vector2 predicted = velocity + gravity * dt;
        float predictedSpin = spin;
        float rolling = 0, supportLoad = 0, gradeLoad = 0;
        bool snowContact = false;
        for (int i = 0; i < contacts.Length; i++)
        {
            ref WheelContact contact = ref contacts[i];
            contact.Impulse = contact.ResistanceImpulse = contact.ShearWork = contact.SlipSpeed = contact.Travel = contact.PlowWork = 0;
            if ((contactMask & (1 << i)) == 0) { state.Wheels[i].Deflection = 0; continue; }
            Vector2 impulse = contact.Normal * (contact.Load * dt);
            predicted += impulse / mass;
            predictedSpin += Cross(contact.Arm, impulse) / inertia;
            rolling += contact.Load * contact.Rolling + contact.SoilResistance;
            snowContact |= contact.SnowDepth > 0;
            supportLoad += contact.Load;
            gradeLoad += contact.Load * Vector2.Dot(gravity, contact.Tangent);
        }
        float opposition = rolling - (supportLoad > 0 ? direction * mass * gradeLoad / supportLoad : 0);
        state.GearHoldTime = MathF.Max(0, state.GearHoldTime - dt);
        if (state.PendingGear != 0)
        {
            state.ShiftTimer = MathF.Max(0, state.ShiftTimer - dt);
            if (state.ShiftTimer <= drivetrain.ShiftTime * .5f) state.Gear = state.PendingGear;
            if (state.ShiftTimer == 0) { state.PendingGear = 0; state.GearHoldTime = spec.ShiftHoldSeconds; }
        }
        bool reversing = direction != 0 && state.Gear != 0 && direction != Math.Sign(state.Gear);
        if (reversing) brake = MathF.Max(brake, request);
        if (running && state.PendingGear == 0)
        {
            if (direction != 0 && (state.Gear == 0 || reversing) && MathF.Abs(groundSpeed) < .45f && MathF.Abs(state.BeltSpeed) < .75f)
                Shift(ref state, (sbyte)direction, drivetrain.ShiftTime * .60f);
            else if (state.Gear == 0 && groundSpeed * direction >= .35f && state.BeltSpeed * direction >= -.2f)
            {
                float coupledSpeed = MathF.Max(MathF.Abs(groundSpeed), MathF.Abs(state.BeltSpeed)) * drivetrain.FinalDrive / drivetrain.SprocketRadius;
                int gears = direction > 0 ? drivetrain.ForwardGears : drivetrain.ReverseGears;
                for (int gear = 1; gear <= gears; gear++)
                {
                    if (coupledSpeed * drivetrain.GearRatio(gear * direction) >= drivetrain.RedlineRpm * RadiansPerRpm * .9f) continue;
                    Shift(ref state, (sbyte)(gear * direction), drivetrain.ShiftTime * .60f);
                    break;
                }
            }
            else if (state.Gear != 0 && state.GearHoldTime == 0 && !reversing)
            {
                int gear = Math.Abs(state.Gear);
                int count = state.Gear > 0 ? drivetrain.ForwardGears : drivetrain.ReverseGears;
                float slip = MathF.Abs(state.BeltSpeed - groundSpeed) / MathF.Max(.5f, MathF.Abs(state.BeltSpeed));
                float coupledOmega = MathF.Abs(state.BeltSpeed) / drivetrain.SprocketRadius *
                    drivetrain.GearRatio(state.Gear) * drivetrain.FinalDrive;
                bool synchronized = MathF.Abs(state.EngineRpm * RadiansPerRpm - coupledOmega) <=
                    MathF.Max(24f, drivetrain.PeakTorque / drivetrain.EngineInertia * dt * 3f);
                float nextRatio = gear < count ? drivetrain.GearRatio(gear + 1) * drivetrain.FinalDrive /
                    drivetrain.SprocketRadius : 0;
                float nextRpm = gear < count ? MathF.Abs(state.BeltSpeed) * nextRatio / RadiansPerRpm : 0;
                float nextTorque = gear < count && state.EngineRpm > drivetrain.ShiftUpRpm ? MathF.Min(
                    TorqueAtRpm(nextRpm, in drivetrain) * engineOutput,
                    spec.ClutchTorque * Math.Clamp(transmissionHealth, 0, 1)) : 0;
                float currentTorque = MathF.Min(available, spec.ClutchTorque * Math.Clamp(transmissionHealth, 0, 1));
                float currentForce = currentTorque * drivetrain.GearRatio(state.Gear) * drivetrain.FinalDrive /
                    drivetrain.SprocketRadius * drivetrain.Efficiency;
                float slipCeiling = snowContact ? .28f : 1 / drivetrain.SlipGain;
                float reserveFactor = snowContact ? 1.32f : 1.15f;
                bool rpmSafe = nextRpm >= drivetrain.ShiftDownRpm * .82f || (gear == 1 && state.EngineRpm >= drivetrain.ShiftUpRpm * 1.02f);
                if (state.EngineRpm > drivetrain.ShiftUpRpm && gear < count && state.Clutch > .80f && state.FuelDemand > .2f &&
                    contactMask != 0 && slip <= slipCeiling && synchronized && transmissionHealth > 0 && rpmSafe &&
                    nextTorque * nextRatio * drivetrain.Efficiency > MathF.Max(0, opposition) * reserveFactor)
                    Shift(ref state, (sbyte)(state.Gear + Math.Sign(state.Gear)), drivetrain.ShiftTime * .75f);
                else if (gear > 1 && (coupledOmega < drivetrain.IdleRpm * RadiansPerRpm ||
                    (state.EngineRpm < drivetrain.ShiftDownRpm || coupledOmega < drivetrain.ShiftDownRpm * RadiansPerRpm) &&
                    (request == 0 || currentForce <= MathF.Max(0, opposition))) &&
                    MathF.Abs(state.BeltSpeed) / drivetrain.SprocketRadius * drivetrain.GearRatio(gear - 1) * drivetrain.FinalDrive < drivetrain.RedlineRpm * RadiansPerRpm)
                    Shift(ref state, (sbyte)(state.Gear - Math.Sign(state.Gear)), drivetrain.ShiftTime * .75f);
            }
            if (brake > .8f && request == 0 && MathF.Abs(groundSpeed) < .15f) state.Gear = 0;
        }
        float demand = running && !reversing && brake < .8f && state.PendingGear == 0 ? request : 0;
        float rate = demand > state.FuelDemand ? spec.ThrottleRise : spec.ThrottleFall;
        state.FuelDemand += Math.Clamp(demand - state.FuelDemand, -rate * dt, rate * dt);
        float omega = MathF.Max(0, state.EngineRpm) * RadiansPerRpm;
        float idle = drivetrain.IdleRpm * RadiansPerRpm;
        float dragBase = drivetrain.EngineDrag * .35f;
        float dragRate = drivetrain.EngineDrag * .65f / MathF.Max(1, idle);
        float lossTorque = dragBase + dragRate * omega;
        float combustionCapacity = available + lossTorque;
        float governor = Math.Clamp((drivetrain.RedlineRpm - state.EngineRpm) / MathF.Max(1, drivetrain.RedlineRpm - drivetrain.RatedRpm), 0, 1);
        float targetOmega = idle;
        if (state.PendingGear != 0 && MathF.Abs(state.BeltSpeed) > .3f)
        {
            float pendingRatio = drivetrain.GearRatio(state.PendingGear) * drivetrain.FinalDrive / drivetrain.SprocketRadius;
            targetOmega = Math.Clamp(MathF.Abs(state.BeltSpeed) * pendingRatio, idle, drivetrain.RatedRpm * RadiansPerRpm);
        }
        float idleFuel = combustionCapacity > 0 ? (lossTorque +
            (targetOmega - omega) * drivetrain.EngineInertia / spec.GovernorSeconds) / combustionCapacity : 0;
        float fuel = running ? Math.Clamp(MathF.Max(state.FuelDemand, idleFuel), 0, governor) : 0;
        state.FuelRack = fuel;
        float combustionTorque = combustionCapacity * fuel;
        omega = MathF.Max(0, (omega + (combustionTorque - dragBase) * dt / drivetrain.EngineInertia) /
            (1 + dragRate * dt / drivetrain.EngineInertia));
        float clutchTarget = running && state.Gear != 0 && state.PendingGear == 0 && (!reversing || request == 0)
            ? Math.Clamp((state.EngineRpm - drivetrain.IdleRpm * .65f) / MathF.Max(1, spec.LaunchRpm - drivetrain.IdleRpm * .65f), 0, 1) : 0;
        if (MathF.Abs(groundSpeed) > 1.5f && clutchTarget > 0) clutchTarget = 1;
        if (request == 0 && MathF.Abs(groundSpeed) < .35f) clutchTarget = 0;
        float clutchRate = clutchTarget > state.Clutch ? drivetrain.ClutchEngageRate : drivetrain.ClutchReleaseRate;
        state.Clutch += Math.Clamp(clutchTarget - state.Clutch, -clutchRate * dt, clutchRate * dt);
        float ratio = state.Gear == 0 ? 0 : drivetrain.GearRatio(state.Gear) * drivetrain.FinalDrive /
            drivetrain.SprocketRadius * Math.Sign(state.Gear);
        float capacity = spec.ClutchTorque * state.Clutch * Math.Clamp(transmissionHealth, 0, 1);
        float launch = MathF.Max(idle * .72f, spec.LaunchRpm * RadiansPerRpm * state.FuelDemand);
        if (ratio != 0 && supportLoad > 0 && direction != 0)
        {
            float lowRpmTorque = TorqueAtRpm(launch / RadiansPerRpm, in drivetrain) *
                engineOutput * state.FuelDemand - (dragBase + dragRate * launch) * (1 - state.FuelDemand);
            if (opposition > MathF.Max(0, lowRpmTorque) * MathF.Abs(ratio) * drivetrain.Efficiency)
                launch = MathF.Max(launch, MathF.Min(drivetrain.PeakTorqueRpm * RadiansPerRpm, spec.LaunchRpm * RadiansPerRpm * 1.18f));
        }
        float minimumOmega = MathF.Abs(groundSpeed * ratio) < launch ? idle * .65f : idle * .60f;
        float torqueHeadroom = MathF.Max(0, omega - minimumOmega) * drivetrain.EngineInertia / dt;
        float positiveCapacity = request > .02f
            ? MathF.Min(capacity, MathF.Max(capacity * .45f * Math.Clamp((omega - idle * .5f) / MathF.Max(1f, launch - idle * .5f), .25f, 1f), torqueHeadroom))
            : MathF.Min(capacity, torqueHeadroom);
        float tyreBrake = brake;
        if (running && direction != 0 && !reversing && supportLoad > 0 && groundSpeed * direction < -.04f && (state.Clutch < .88f || request < .15f))
        {
            float rollback = MathF.Max(0, -.04f - groundSpeed * direction);
            float holdForce = mass * (MathF.Max(0, -direction * gradeLoad / supportLoad) + rollback / .24f);
            float driveForce = positiveCapacity * MathF.Abs(ratio) * drivetrain.Efficiency;
            tyreBrake = MathF.Max(tyreBrake, Math.Clamp((holdForce - driveForce) / drivetrain.MaxBrakeForce, 0, 1));
        }
        state.AppliedBrake = tyreBrake * (float.IsFinite(brakeCapacity) ? Math.Clamp(brakeCapacity, 0, 1) : 0);
        Span<WheelConstraint> constraints = stackalloc WheelConstraint[WheelDriveline.Axles];
        Span<float> zImpulses = stackalloc float[WheelDriveline.Axles];
        Span<float> zLimits = stackalloc float[WheelDriveline.Axles];
        Span<float> zInvContacts = stackalloc float[WheelDriveline.Axles];
        constraints.Clear();
        zImpulses.Clear();
        zLimits.Clear();
        float proj = Math.Clamp(tractionProjection, 0, 1);
        float zProj = MathF.Sqrt(MathF.Max(0f, 1f - proj * proj));
        float zSpeed = zProj > .01f ? Math.Clamp(state.BeltSpeed * zProj, -4.5f, 4.5f) : 0f;
        float zInvMass = 1f / mass;
        float clutchImpulse = 0, shaftInverse = 0;
        float rearBogieImpulse = 0f, centerDiffImpulse = 0f;
        for (int i = 0; i < constraints.Length; i++)
        {
            ref readonly WheelContact contact = ref contacts[i];
            ref WheelConstraint constraint = ref constraints[i];
            constraint.InverseWheel = 1 / (drivetrain.TrackEquivalentMass * spec.InertiaShare[i]);
            constraint.Drive = ratio * spec.DriveShare[i];
            shaftInverse += constraint.Drive * constraint.Drive * constraint.InverseWheel;
            float baseRadius = contact.RadiusRatio > 0 ? contact.RadiusRatio : 1;
            constraint.Radius = baseRadius * proj;
            constraint.BrakeLimit = drivetrain.MaxBrakeForce * state.AppliedBrake * spec.BrakeShare[i] * dt;
            if ((contactMask & (1 << i)) == 0) continue;
            float zResist = (contact.Load * contact.Rolling + contact.SoilResistance) * baseRadius * zProj;
            // Ploughing acts at the chassis, only slip dissipates further
            // work at the shaft. Do not charge the whole rolling loss twice.
            float snowChurnResist = (contact.SoilResistance - contact.PlowResistance) *
                MathF.Abs(WheeledSnow.SlipRatio(state.Wheels[i].Speed * constraint.Radius, contact.GroundSpeed)) * constraint.Radius;
            constraint.BrakeLimit += (contact.Load * contact.Rolling * constraint.Radius + snowChurnResist + zResist) * dt;
            if (zProj > .01f && contact.Grip * contact.Load > 0f)
            {
                float zR = baseRadius * zProj;
                zLimits[i] = contact.Grip * contact.Load * zProj * dt;
                float zSoft = 1f / MathF.Max(1f, contact.Grip * contact.Load * drivetrain.SlipGain / spec.TireRelaxation * dt * dt);
                zInvContacts[i] = zInvMass + constraint.InverseWheel * zR * zR + zSoft;
            }
            float arm = Cross(contact.Arm, contact.Tangent);
            constraint.ResistanceInverse = 1 / mass + arm * arm / inertia + contact.SurfaceInverseMass;
            constraint.Limit = contact.Grip * contact.Load * dt;
            if (!(constraint.Limit > 0)) continue;
            constraint.Stiffness = contact.Grip * contact.Load * drivetrain.SlipGain / spec.TireRelaxation;
            float localSpeed = Vector2.Dot(predicted + new Vector2(-contact.Arm.Y, contact.Arm.X) * predictedSpin - contact.SurfaceVelocity, contact.Tangent);
            constraint.InitialSlip = state.Wheels[i].Speed * constraint.Radius - localSpeed;
            constraint.Softness = (1 + MathF.Abs(localSpeed) * dt / spec.TireRelaxation) / (constraint.Stiffness * dt * dt);
            constraint.InverseContact = constraint.ResistanceInverse +
                constraint.InverseWheel * constraint.Radius * constraint.Radius + constraint.Softness;
        }
        if (zProj > .01f)
        {
            float zDrag = 0f;
            for (int i = 0; i < contacts.Length; i++)
                if ((contactMask & (1 << i)) != 0) zDrag += (contacts[i].Load * contacts[i].Rolling + contacts[i].SoilResistance) * zProj;
            zSpeed -= MathF.Sign(zSpeed) * MathF.Min(MathF.Abs(zSpeed), zDrag * zInvMass * dt);
        }
        for (int iteration = 0; iteration < spec.SolverIterations; iteration++)
        {
            if (ratio != 0 && capacity > 0)
            {
                float shaft = 0;
                for (int i = 0; i < constraints.Length; i++) shaft += constraints[i].Drive * state.Wheels[i].Speed;
                float slip = omega - shaft;
                float efficiency = slip * omega >= 0 ? drivetrain.Efficiency : 1 / drivetrain.Efficiency;
                float delta = slip / (inverseEngine + shaftInverse * efficiency);
                float next = Math.Clamp(clutchImpulse + delta, -capacity * dt, positiveCapacity * dt);
                delta = next - clutchImpulse;
                clutchImpulse = next;
                omega -= delta * inverseEngine;
                for (int i = 0; i < constraints.Length; i++)
                    state.Wheels[i].Speed += delta * constraints[i].Drive * efficiency * constraints[i].InverseWheel;
            }
            for (int i = 0; i < contacts.Length; i++)
            {
                if ((contactMask & (1 << i)) == 0) continue;
                ref WheelContact contact = ref contacts[i];
                ref readonly WheelConstraint constraint = ref constraints[i];
                if (constraint.Limit > 0)
                {
                    ref WheelDriveState wheel = ref state.Wheels[i];
                    float localSpeed = Vector2.Dot(predicted + new Vector2(-contact.Arm.Y, contact.Arm.X) * predictedSpin -
                        contact.SurfaceVelocity, contact.Tangent) + (contact.Impulse + contact.ResistanceImpulse) * contact.SurfaceInverseMass;
                    float arm = Cross(contact.Arm, contact.Tangent);
                    float delta = (wheel.Speed * constraint.Radius - localSpeed + wheel.Deflection / dt - contact.Impulse * constraint.Softness) /
                        constraint.InverseContact;
                    float next = Math.Clamp(contact.Impulse + delta, -constraint.Limit, constraint.Limit);
                    delta = next - contact.Impulse;
                    contact.Impulse = next;
                    wheel.Speed -= delta * constraint.Radius * constraint.InverseWheel;
                    predicted += contact.Tangent * (delta / mass);
                    predictedSpin += arm * delta / inertia;
                }
                if (zLimits[i] > 0f)
                {
                    float zR = (contact.RadiusRatio > 0 ? contact.RadiusRatio : 1) * zProj;
                    float dZ = (state.Wheels[i].Speed * zR - zSpeed) / zInvContacts[i];
                    float nextZ = Math.Clamp(zImpulses[i] + dZ, -zLimits[i], zLimits[i]);
                    float jZ = nextZ - zImpulses[i];
                    zImpulses[i] = nextZ;
                    state.Wheels[i].Speed -= jZ * zR * constraint.InverseWheel;
                    zSpeed += jZ * zInvMass;
                }
            }
            for (int i = 0; i < contacts.Length; i++)
            {
                if ((contactMask & (1 << i)) == 0) continue;
                ref WheelContact contact = ref contacts[i];
                if (!(contact.SoilResistance > 0)) continue;
                float localSpeed = Vector2.Dot(predicted + new Vector2(-contact.Arm.Y, contact.Arm.X) * predictedSpin - contact.SurfaceVelocity,
                    contact.Tangent) + (contact.Impulse + contact.ResistanceImpulse) * contact.SurfaceInverseMass;
                float limit = contact.SoilResistance * dt;
                float next = Math.Clamp(contact.ResistanceImpulse - localSpeed / constraints[i].ResistanceInverse, -limit, limit);
                float delta = next - contact.ResistanceImpulse;
                contact.ResistanceImpulse = next;
                predicted += contact.Tangent * (delta / mass);
                predictedSpin += Cross(contact.Arm, contact.Tangent) * delta / inertia;
            }
            for (int i = 0; i < constraints.Length; i++)
            {
                ref WheelConstraint constraint = ref constraints[i];
                ref float speed = ref state.Wheels[i].Speed;
                float nextBrake = Math.Clamp(constraint.BrakeImpulse - speed / constraint.InverseWheel, -constraint.BrakeLimit, constraint.BrakeLimit);
                speed += (nextBrake - constraint.BrakeImpulse) * constraint.InverseWheel;
                constraint.BrakeImpulse = nextBrake;
            }
            if (ratio != 0f && transmissionHealth > 0f)
            {
                float ratioScale = MathF.Abs(ratio);
                // Low-range 1st/Reverse gear engages Ural pneumatic transfer-case diff-lock bias for deep snow climbing
                float lockBoost = Math.Abs(state.Gear) == 1 ? 2.4f : 1f;
                float basePreload = spec.ClutchTorque * .06f * lockBoost * ratioScale * dt;
                float torsenBias = .35f * lockBoost * MathF.Abs(clutchImpulse) * ratioScale;
                if (spec.DriveShare[1] > 0f && spec.DriveShare[2] > 0f)
                {
                    float inv1 = constraints[1].InverseWheel, inv2 = constraints[2].InverseWheel;
                    float bogieLimit = (basePreload + torsenBias) * .55f;
                    float dBogie = (state.Wheels[2].Speed - state.Wheels[1].Speed) / (inv1 + inv2);
                    float nextBogie = Math.Clamp(rearBogieImpulse + dBogie, -bogieLimit, bogieLimit);
                    float jBogie = nextBogie - rearBogieImpulse;
                    rearBogieImpulse = nextBogie;
                    state.Wheels[1].Speed += jBogie * inv1;
                    state.Wheels[2].Speed -= jBogie * inv2;
                }
                if (spec.DriveShare[0] > 0f && (spec.DriveShare[1] > 0f || spec.DriveShare[2] > 0f))
                {
                    float inv0 = constraints[0].InverseWheel, inv1 = constraints[1].InverseWheel, inv2 = constraints[2].InverseWheel;
                    float bogieMean = (state.Wheels[1].Speed + state.Wheels[2].Speed) * .5f;
                    float centerInv = inv0 + .25f * (inv1 + inv2);
                    float centerLimit = basePreload + torsenBias * .85f;
                    float dCenter = (bogieMean - state.Wheels[0].Speed) / centerInv;
                    float nextCenter = Math.Clamp(centerDiffImpulse + dCenter, -centerLimit, centerLimit);
                    float jCenter = nextCenter - centerDiffImpulse;
                    centerDiffImpulse = nextCenter;
                    state.Wheels[0].Speed += jCenter * inv0;
                    state.Wheels[1].Speed -= .5f * jCenter * inv1;
                    state.Wheels[2].Speed -= .5f * jCenter * inv2;
                }
            }
        }
        state.LastTraction = state.BeltSpeed = 0;
        for (int i = 0; i < contacts.Length; i++)
        {
            ref WheelContact contact = ref contacts[i];
            state.BeltSpeed += state.Wheels[i].Speed * spec.DriveShare[i];
            if ((contactMask & (1 << i)) == 0 || contact.Grip * contact.Load <= 0) { state.Wheels[i].Deflection = 0; continue; }
            ref readonly WheelConstraint constraint = ref constraints[i];
            float deflection = contact.Impulse / (dt * constraint.Stiffness);
            float localSpeed = Vector2.Dot(predicted + new Vector2(-contact.Arm.Y, contact.Arm.X) * predictedSpin - contact.SurfaceVelocity, contact.Tangent) + (contact.Impulse + contact.ResistanceImpulse) * contact.SurfaceInverseMass;
            contact.SlipSpeed = state.Wheels[i].Speed * constraint.Radius - localSpeed;
            float slip = .5f * (constraint.InitialSlip + contact.SlipSpeed);
            float elasticChange = .5f * constraint.Stiffness * (deflection * deflection - state.Wheels[i].Deflection * state.Wheels[i].Deflection);
            contact.ShearWork = MathF.Max(0, contact.Impulse * slip - elasticChange);
            if (contact.SnowDepth > 0)
            {
                float oldSpeed = Vector2.Dot(velocity + new Vector2(-contact.Arm.Y, contact.Arm.X) * spin - contact.SurfaceVelocity, contact.Tangent);
                float meanSpeed = .5f * (oldSpeed + localSpeed);
                contact.GroundSpeed = meanSpeed;
                contact.Travel = meanSpeed * dt;
                contact.SlipSpeed = slip;
                contact.SlipRatio = WheeledSnow.SlipRatio(state.Wheels[i].Speed * constraint.Radius, localSpeed);
                if (contact.SoilResistance > 0)
                    contact.PlowWork = MathF.Max(0, -contact.ResistanceImpulse * meanSpeed) * (contact.PlowResistance / contact.SoilResistance);
            }
            state.Wheels[i].Deflection = deflection;
            state.LastTraction += contact.Impulse / dt;
        }
        state.EngineRpm = MathF.Max(0, omega) / RadiansPerRpm;
        state.EngineTorque = running ? combustionTorque - dragBase - dragRate * omega : 0;
        state.ClutchTorque = clutchImpulse / dt;
        state.EnginePowerFraction = Math.Clamp(state.EngineTorque * omega / drivetrain.MaximumPowerWatts, 0, 1);
        state.SurfaceContactMask = contactMask;
    }

    internal static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static void Shift(ref TrackedDriveState state, sbyte gear, float seconds)
    {
        state.PendingGear = gear;
        state.ShiftTimer = seconds;
        state.Clutch = 0;
    }
}
