using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal struct WheelContact
{
    internal Vector2 Ground, Point, Arm, Normal, Tangent, SurfaceVelocity;
    // Per-step, non-wire support Jacobian (1/kg) and velocity changes (m/s).
    // Do not store Body references here: contact scratch is stack allocated.
    internal Vector3 SupportTangentRow;
    internal Vector2 SurfaceFreeDelta;
    internal float SupportNormalDelta;
    internal float RadiusMetres, RimSpeed, LoadLimit, ContactSlipWork;
#if CLIENT && SNOW_RD
    // First row only; same absolute frame origin, COM and mass as the solve.
    internal Vector2 InspectionFrame, InspectionCenter;
    internal float InspectionMass;
#endif
    internal TruckAxleFrame Axle;
    internal readonly Vector2 Hub => Axle.Hub(Compression);
    internal float Load, Grip, Rolling, Compression, SurfaceInverseMass, Impulse, RadiusRatio;
    internal float SnowDepth, SnowCompaction, SnowSinkage, SnowDensity, SnowCohesion;
    internal float SlipRatio, SlipSpeed, GroundSpeed, ShearWork, Travel, PlowWork;
    internal float SoilResistance, PlowResistance, ResistanceImpulse, TractionForce;
    internal float SnowForce, HalfPatch;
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
        internal float InverseWheel, Softness, Radius, Limit, Stiffness, Drive, BrakeLimit, BrakeImpulse;
        internal float InitialSlip, InitialSide, ResistanceInverse, Arm, Memory;
        internal float Long, Side, Mixed, InvDet, HoldInvDet, LongImpulse, SideImpulse;
    }

    private static float InitialTangent(in WheelContact c, Vector2 velocity, float spin) =>
        Vector2.Dot(velocity + new Vector2(-c.Arm.Y, c.Arm.X) * spin - c.SurfaceVelocity, c.Tangent);

    // Chassis velocity/spin supplied here already include chassis-side impulses.
    // Trial impulses are accumulated in the rows; include the diagonal once
    // (not once here and again via SurfaceInverseMass). Static and kinematic
    // supports retain their measured point velocity without a solver response.
    internal static float RelativeTangent(ReadOnlySpan<WheelContact> rows, int i, Vector2 chassisVelocity, float chassisSpin)
    {
        ref readonly WheelContact c = ref rows[i];
        float relative = InitialTangent(in c, chassisVelocity, chassisSpin);
        if (!(c.SurfaceInverseMass > 0)) return relative;
        relative += c.SupportNormalDelta - Vector2.Dot(c.SurfaceFreeDelta, c.Tangent);
        for (int j = 0; j < rows.Length; ++j)
        {
            float s = j == 0 ? c.SupportTangentRow.X : j == 1 ? c.SupportTangentRow.Y : c.SupportTangentRow.Z;
            relative += s * (rows[j].Impulse + rows[j].ResistanceImpulse);
        }
        return relative;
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
            for (int i = 0; i < WheelDriveline.Axles; i++) state.Wheels[i].Speed = state.BeltSpeed != 0 ? state.BeltSpeed : groundSpeed;
            state.WheelsInitialized = true;
        }
        if (running && !state.WheeledInitialized) state.EngineRpm = MathF.Max(state.EngineRpm, drivetrain.IdleRpm);
        state.WheeledInitialized = running;
        throttle = float.IsFinite(throttle) ? Math.Clamp(throttle, -1, 1) : 0;
        brake = float.IsFinite(brake) ? Math.Clamp(brake, 0, 1) : 1;
        if (!running) Neutral(ref state);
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
            contact.Impulse = contact.ResistanceImpulse = contact.ContactSlipWork = contact.ShearWork = contact.SlipSpeed = contact.Travel = contact.PlowWork = 0;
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
        // A driver requesting the opposite GEAR must brake before reversing.
        // But an already selected uphill gear can legitimately be turning
        // backwards until clutch torque exceeds gravity. Re-neutralizing it
        // on the first centimetres of rollback prevents a hill start forever.
        bool neutral = state.Gear == 0 && state.PendingGear == 0;
        bool reversing = direction != 0 && (direction * state.Gear < 0 || direction * state.PendingGear < 0 ||
            neutral && (direction * groundSpeed < -.06f ||
                direction * state.BeltSpeed < -.25f && MathF.Abs(groundSpeed) < .45f));
        if (reversing)
        {
            brake = MathF.Max(brake, request);
            Neutral(ref state);
        }
        else if (brake >= .8f && MathF.Abs(groundSpeed) < .15f)
            Neutral(ref state);
        state.GearHoldTime = MathF.Max(0, state.GearHoldTime - dt);
        if (state.PendingGear != 0)
        {
            state.ShiftTimer = MathF.Max(0, state.ShiftTimer - dt);
            if (state.ShiftTimer <= drivetrain.ShiftTime * .5f) state.Gear = state.PendingGear;
            if (state.ShiftTimer == 0) { state.PendingGear = 0; state.GearHoldTime = spec.ShiftHoldSeconds; }
        }
        if (running && !reversing && brake < .8f && state.PendingGear == 0)
        {
            if (direction != 0 && state.Gear == 0 && MathF.Abs(groundSpeed) < .45f && MathF.Abs(state.BeltSpeed) < .75f)
            {
                state.Gear = (sbyte)direction;
                state.GearHoldTime = spec.ShiftHoldSeconds;
                state.Clutch = 0;
            }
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
            else if (state.Gear != 0 && state.GearHoldTime == 0)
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
                if (!state.LowRange && state.EngineRpm > drivetrain.ShiftUpRpm && gear < count && state.Clutch > .80f && state.FuelDemand > .2f &&
                    contactMask != 0 && slip <= slipCeiling && synchronized && transmissionHealth > 0 && rpmSafe &&
                    nextTorque * nextRatio * drivetrain.Efficiency > MathF.Max(0, opposition) * reserveFactor)
                    Shift(ref state, (sbyte)(state.Gear + Math.Sign(state.Gear)), drivetrain.ShiftTime * .75f);
                else if (gear > 1 && (coupledOmega < drivetrain.IdleRpm * RadiansPerRpm ||
                    (state.EngineRpm < drivetrain.ShiftDownRpm || coupledOmega < drivetrain.ShiftDownRpm * RadiansPerRpm) &&
                    (request == 0 || currentForce <= MathF.Max(0, opposition))) &&
                    MathF.Abs(state.BeltSpeed) / drivetrain.SprocketRadius * drivetrain.GearRatio(gear - 1) * drivetrain.FinalDrive < drivetrain.RedlineRpm * RadiansPerRpm)
                    Shift(ref state, (sbyte)(state.Gear - Math.Sign(state.Gear)), drivetrain.ShiftTime * .75f);
            }
        }
        // Automatic reduction in first or reverse. Engage only at crawl
        // speed on loaded snow. The same shaft ratio sets torque, clutch
        // slip, reflected inertia and top speed. Keep it through a short
        // loss of contact, then return to high when there is reserve.
        if (Math.Abs(state.Gear) != 1 || state.PendingGear != 0 || !running || spec.LowRangeRatio <= 1f)
            state.LowRange = false;
        else if (contactMask != 0 && request > 0f)
        {
            float high = drivetrain.GearRatio(state.Gear) * drivetrain.FinalDrive / drivetrain.SprocketRadius;
            float peakForce = MathF.Min(drivetrain.PeakTorque * engineOutput, spec.ClutchTorque * transmissionHealth)
                * high * drivetrain.Efficiency;
            float lowRpm = MathF.Max(MathF.Abs(groundSpeed), MathF.Abs(state.BeltSpeed))
                * high * spec.LowRangeRatio / RadiansPerRpm;
            bool engage = snowContact && opposition > .55f * peakForce && lowRpm < drivetrain.PeakTorqueRpm;
            // Wheelspin is not road speed. Never open the clutch just
            // because a spinning axle reached the shift point in a rut.
            float roadRpm = MathF.Max(0, groundSpeed * direction) * high * spec.LowRangeRatio / RadiansPerRpm;
            bool release = roadRpm > drivetrain.ShiftUpRpm && opposition < .80f * peakForce ||
                roadRpm > spec.LaunchRpm && (!snowContact || opposition < .32f * peakForce);
            if (state.LowRange ? release : engage)
            {
                state.LowRange = !state.LowRange;
                state.Clutch = 0f;
                state.GearHoldTime = spec.ShiftHoldSeconds;
            }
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
        float ratio = state.Gear == 0 ? 0 : drivetrain.GearRatio(state.Gear) * drivetrain.FinalDrive /
            drivetrain.SprocketRadius * Math.Sign(state.Gear) * (state.LowRange ? spec.LowRangeRatio : 1f);
        float targetOmega = idle, launchOmega = idle, loadTorque = 0;
        bool launching = demand > 0 && supportLoad > 0 && Math.Abs(state.Gear) == 1;
        if (launching)
        {
            float launchRpm = MathF.Max(drivetrain.IdleRpm, spec.LaunchRpm);
            float launchForce = TorqueAtRpm(launchRpm, in drivetrain) * engineOutput * MathF.Abs(ratio) * drivetrain.Efficiency;
            float reserve = Math.Clamp(opposition / MathF.Max(1f, launchForce), 0, 1);
            launchOmega = (launchRpm + reserve * MathF.Max(0, drivetrain.PeakTorqueRpm - launchRpm)) * RadiansPerRpm;
            targetOmega = MathHelper.Lerp(idle, launchOmega, state.FuelDemand);
            loadTorque = MathF.Max(0, state.ClutchTorque) * demand;
        }
        if (state.PendingGear != 0 && MathF.Abs(state.BeltSpeed) > .3f)
        {
            float pendingRatio = drivetrain.GearRatio(state.PendingGear) * drivetrain.FinalDrive / drivetrain.SprocketRadius;
            targetOmega = Math.Clamp(MathF.Abs(state.BeltSpeed) * pendingRatio, idle, drivetrain.RatedRpm * RadiansPerRpm);
        }
        float idleFuel = combustionCapacity > 0 ? (lossTorque + loadTorque +
            (targetOmega - omega) * drivetrain.EngineInertia / spec.GovernorSeconds) / combustionCapacity : 0;
        float fuel = running ? Math.Clamp(MathF.Max(state.FuelDemand, idleFuel), 0, governor) : 0;
        state.FuelRack = fuel;
        float combustionTorque = combustionCapacity * fuel;
        omega = MathF.Max(0, (omega + (combustionTorque - dragBase) * dt / drivetrain.EngineInertia) /
            (1 + dragRate * dt / drivetrain.EngineInertia));
        float clutchTarget = running && state.Gear != 0 && state.PendingGear == 0 && brake < .8f
            ? Math.Clamp((state.EngineRpm - drivetrain.IdleRpm * .65f) / MathF.Max(1, spec.LaunchRpm - drivetrain.IdleRpm * .65f), 0, 1) : 0;
        if (MathF.Abs(groundSpeed) > 1.5f && clutchTarget > 0) clutchTarget = 1;
        if (request == 0 && MathF.Abs(groundSpeed) < .35f) clutchTarget = 0;
        float clutchRate = clutchTarget > state.Clutch ? drivetrain.ClutchEngageRate : drivetrain.ClutchReleaseRate;
        state.Clutch += Math.Clamp(clutchTarget - state.Clutch, -clutchRate * dt, clutchRate * dt);
        float capacity = spec.ClutchTorque * state.Clutch * Math.Clamp(transmissionHealth, 0, 1);
        float minimumOmega = idle * .60f;
        if (launching)
        {
            float target = MathHelper.Lerp(idle * .65f, launchOmega, state.FuelDemand);
            float previous = state.EngineRpm * RadiansPerRpm;
            minimumOmega = MathF.Max(minimumOmega, previous + (target - previous) * dt / (spec.GovernorSeconds + dt));
        }
        float torqueHeadroom = MathF.Max(0, omega - minimumOmega) * drivetrain.EngineInertia / dt;
        float positiveCapacity = MathF.Min(capacity, torqueHeadroom);
        if (ratio != 0)
        {
            float limit = ratio > 0 ? drivetrain.MaxSpeed : drivetrain.MaxReverseSpeed;
            float governorMargin = Math.Clamp((limit - groundSpeed * MathF.Sign(ratio)) / .3f, 0, 1);
            positiveCapacity = governorMargin * MathF.Min(positiveCapacity, drivetrain.MaxDriveForce / (MathF.Abs(ratio) * drivetrain.Efficiency));
        }
        state.AppliedBrake = brake * (float.IsFinite(brakeCapacity) ? Math.Clamp(brakeCapacity, 0, 1) : 0);
        Span<WheelConstraint> constraints = stackalloc WheelConstraint[WheelDriveline.Axles];
        constraints.Clear();
        float clutchImpulse = 0, deliveredImpulse = 0, shaftInverse = 0;
        float rearBogieImpulse = 0f, centerDiffImpulse = 0f;

        // The extra coordinate exists only during a 2.5D turn. It stores
        // momentum acquired through tyre impulses; a spinning shaft cannot
        // set it. Farseer owns the visible component of translation and pitch.
        float along = Math.Clamp(tractionProjection, 0, 1);
        float across = MathF.Sqrt(MathF.Max(0, 1f - along * along));
        float depthSpeed = state.DepthSpeed;
        float inverseDepth = 1f / mass;
        for (int i = 0; i < constraints.Length; i++)
        {
            ref readonly WheelContact c = ref contacts[i];
            ref WheelConstraint q = ref constraints[i];
            q.InverseWheel = 1 / (drivetrain.TrackEquivalentMass * spec.InertiaShare[i]);
            q.Drive = ratio * spec.DriveShare[i];
            shaftInverse += q.Drive * q.Drive * q.InverseWheel;
            q.Radius = c.RadiusRatio > 0 ? c.RadiusRatio : 1;
            q.BrakeLimit = drivetrain.MaxBrakeForce * state.AppliedBrake * spec.BrakeShare[i] * dt;
            if ((contactMask & (1 << i)) == 0) continue;
            // Carcass losses are a hub torque. Plastic work and ploughing
            // oppose chassis translation below, and are not charged twice.
            q.BrakeLimit += c.Load * c.Rolling * q.Radius * dt;
            q.Arm = Cross(c.Arm, c.Tangent);
            q.ResistanceInverse = 1 / mass + q.Arm * q.Arm / inertia + c.SurfaceInverseMass;
            q.Limit = c.Grip * c.Load * dt;
            if (!(q.Limit > 0)) { state.Wheels[i].Deflection = 0; continue; }

            float x = InitialTangent(in c, velocity, spin);
            float longitudinal = along * x + across * depthSpeed;
            q.InitialSlip = state.Wheels[i].Speed * q.Radius - longitudinal;
            q.InitialSide = -across * x + along * depthSpeed;
            // Rubber and snow shear in series. The grain shear length is
            // the field's loose/packed Janosi displacement scale in metres.
            float snowFraction = Math.Clamp(c.SnowForce / c.Load, 0, 1);
            float shearLength = (.038f + .056f * (1f - c.SnowCompaction)) * snowFraction;
            float shearTravel = spec.TireRelaxation / drivetrain.SlipGain + shearLength;
            q.Stiffness = c.Grip * c.Load / shearTravel;
            float renewal = spec.TireRelaxation + c.HalfPatch * snowFraction;
            float refresh = 1 + MathF.Abs(longitudinal) * dt / renewal;
            q.Memory = state.AppliedBrake > 0 && MathF.Abs(longitudinal) < .45f ? 0 : 1;
            q.Softness = refresh * q.Memory / (q.Stiffness * dt * dt);
            // Coupled 2x2 inverse effective mass of longitudinal and lateral
            // contact. Only the longitudinal row sees the rotating wheel.
            q.Long = along * along * q.ResistanceInverse + across * across * inverseDepth +
                q.InverseWheel * q.Radius * q.Radius + q.Softness;
            q.Side = across * across * q.ResistanceInverse + along * along * inverseDepth;
            q.Mixed = along * across * (inverseDepth - q.ResistanceInverse);
            q.InvDet = 1f / (q.Long * q.Side - q.Mixed * q.Mixed);
            if (ratio == 0 && q.Memory == 0) q.HoldInvDet = mass / q.ResistanceInverse;
        }

        for (int iteration = 0; iteration < spec.SolverIterations; iteration++)
        {
            if (ratio != 0 && capacity > 0)
            {
                float shaft = 0;
                for (int i = 0; i < constraints.Length; i++) shaft += constraints[i].Drive * state.Wheels[i].Speed;
                // Remove the previous trial before choosing the efficiency
                // branch. Reversing a solver correction is not engine braking.
                float freeSlip = omega - shaft + clutchImpulse * inverseEngine + deliveredImpulse * shaftInverse;
                float efficiency = freeSlip >= 0 ? drivetrain.Efficiency : 1 / drivetrain.Efficiency;
                float next = Math.Clamp(freeSlip / (inverseEngine + shaftInverse * efficiency),
                    -capacity * dt, positiveCapacity * dt);
                omega -= (next - clutchImpulse) * inverseEngine;
                float delivery = next * efficiency;
                for (int i = 0; i < constraints.Length; i++)
                    state.Wheels[i].Speed += (delivery - deliveredImpulse) * constraints[i].Drive * constraints[i].InverseWheel;
                clutchImpulse = next;
                deliveredImpulse = delivery;
            }
            for (int k = 0; k < contacts.Length; k++)
            {
                int i = (iteration & 1) == 0 ? k : contacts.Length - k - 1;
                if ((contactMask & (1 << i)) == 0) continue;
                ref WheelContact c = ref contacts[i];
                ref WheelConstraint q = ref constraints[i];
                ref WheelDriveState wheel = ref state.Wheels[i];
                if (q.Limit > 0)
                {
                    float x = RelativeTangent(contacts, i, predicted, predictedSpin);
                    float slip = wheel.Speed * q.Radius - (along * x + across * depthSpeed);
                    float side = -across * x + along * depthSpeed;
                    float residual = slip + q.Memory * wheel.Deflection / dt - q.LongImpulse * q.Softness;
                    float row = q.Long, invDet = q.InvDet;
                    if (q.HoldInvDet > 0)
                    {
                        float lockedSlip = -(along * x + across * depthSpeed);
                        float delta = (q.Side * lockedSlip + q.Mixed * side) * q.HoldInvDet;
                        float hold = q.BrakeImpulse - wheel.Speed / q.InverseWheel + delta * q.Radius;
                        if (MathF.Abs(hold) <= q.BrakeLimit)
                        {
                            row -= q.InverseWheel * q.Radius * q.Radius;
                            invDet = q.HoldInvDet;
                            residual = lockedSlip;
                        }
                    }
                    float nextLong = q.LongImpulse + (q.Side * residual + q.Mixed * side) * invDet;
                    float nextSide = q.SideImpulse - (row * side + q.Mixed * residual) * invDet;
                    float squared = nextLong * nextLong + nextSide * nextSide;
                    if (squared > q.Limit * q.Limit)
                    {
                        float scale = q.Limit / MathF.Sqrt(squared);
                        nextLong *= scale;
                        nextSide *= scale;
                    }
                    float dLong = nextLong - q.LongImpulse, dSide = nextSide - q.SideImpulse;
                    q.LongImpulse = nextLong;
                    q.SideImpulse = nextSide;
                    float dx = along * dLong - across * dSide;
                    c.Impulse += dx;
                    wheel.Speed -= dLong * q.Radius * q.InverseWheel;
                    predicted += c.Tangent * (dx / mass);
                    predictedSpin += q.Arm * dx / inertia;
                    depthSpeed += (across * dLong + along * dSide) * inverseDepth;
                }
                if (c.SoilResistance > 0)
                {
                    float x = RelativeTangent(contacts, i, predicted, predictedSpin);
                    float limit = c.SoilResistance * dt;
                    float next = Math.Clamp(c.ResistanceImpulse - x / q.ResistanceInverse, -limit, limit);
                    float dx = next - c.ResistanceImpulse;
                    c.ResistanceImpulse = next;
                    predicted += c.Tangent * (dx / mass);
                    predictedSpin += q.Arm * dx / inertia;
                }
            }
            for (int i = 0; i < constraints.Length; i++)
            {
                ref WheelConstraint q = ref constraints[i];
                ref float speed = ref state.Wheels[i].Speed;
                float nextBrake = Math.Clamp(q.BrakeImpulse - speed / q.InverseWheel, -q.BrakeLimit, q.BrakeLimit);
                speed += (nextBrake - q.BrakeImpulse) * q.InverseWheel;
                q.BrakeImpulse = nextBrake;
            }
            if (ratio != 0f && transmissionHealth > 0f)
            {
                // Both locks exchange equal and opposite angular impulses.
                // Their torque budget comes from the actual gearbox and the
                // configured axle shares, not a special first-gear multiplier.
                float budget = capacity * MathF.Abs(ratio) * drivetrain.Efficiency * dt;
                float inv0 = constraints[0].InverseWheel, inv1 = constraints[1].InverseWheel, inv2 = constraints[2].InverseWheel;
                float rearLimit = budget * MathF.Min(spec.DriveShare[1], spec.DriveShare[2]);
                float rear = (state.Wheels[2].Speed - state.Wheels[1].Speed) / (inv1 + inv2);
                float nextRear = Math.Clamp(rearBogieImpulse + rear, -rearLimit, rearLimit);
                state.Wheels[1].Speed += (nextRear - rearBogieImpulse) * inv1;
                state.Wheels[2].Speed -= (nextRear - rearBogieImpulse) * inv2;
                rearBogieImpulse = nextRear;

                float centerLimit = budget * MathF.Min(spec.DriveShare[0], spec.DriveShare[1] + spec.DriveShare[2]);
                float rearMean = (state.Wheels[1].Speed + state.Wheels[2].Speed) * .5f;
                float front = (rearMean - state.Wheels[0].Speed) / (inv0 + .25f * (inv1 + inv2));
                float nextFront = Math.Clamp(centerDiffImpulse + front, -centerLimit, centerLimit);
                state.Wheels[0].Speed += (nextFront - centerDiffImpulse) * inv0;
                state.Wheels[1].Speed -= .5f * (nextFront - centerDiffImpulse) * inv1;
                state.Wheels[2].Speed -= .5f * (nextFront - centerDiffImpulse) * inv2;
                centerDiffImpulse = nextFront;
            }
        }

        state.LastTraction = state.BeltSpeed = state.CorneringForce = 0;
        for (int i = 0; i < contacts.Length; i++)
        {
            state.BeltSpeed += state.Wheels[i].Speed * spec.DriveShare[i];
            if ((contactMask & (1 << i)) == 0) continue;
            ref WheelContact c = ref contacts[i];
            ref readonly WheelConstraint q = ref constraints[i];
            float oldX = InitialTangent(in c, velocity, spin);
            float newX = RelativeTangent(contacts, i, predicted, predictedSpin);
            float longitudinal = along * newX + across * depthSpeed;
            float meanX = .5f * (oldX + newX);
            c.GroundSpeed = along * meanX + across * .5f * (state.DepthSpeed + depthSpeed);
            c.Travel = meanX * dt;
            c.SlipRatio = WheeledSnow.SlipRatio(state.Wheels[i].Speed * q.Radius, longitudinal);
            c.SlipSpeed = .5f * (q.InitialSlip + state.Wheels[i].Speed * q.Radius - longitudinal);
            if (c.SoilResistance > 0)
                c.PlowWork = MathF.Max(0, -c.ResistanceImpulse * meanX) * (c.PlowResistance / c.SoilResistance);
            if (!(q.Limit > 0)) continue;
            float deflection = q.Memory * q.LongImpulse / (dt * q.Stiffness);
            float elasticChange = .5f * q.Stiffness * (deflection * deflection - state.Wheels[i].Deflection * state.Wheels[i].Deflection);
            float meanSide = .5f * (q.InitialSide - across * newX + along * depthSpeed);
            float loss = MathF.Max(0, q.LongImpulse * c.SlipSpeed - q.SideImpulse * meanSide - elasticChange);
            c.ContactSlipWork = loss; // J at all materials; only snow's fraction deforms snow
            c.ShearWork = loss * Math.Clamp(c.SnowForce / c.Load, 0, 1);
            c.TractionForce = c.Impulse / dt;
            state.Wheels[i].Deflection = deflection;
            state.LastTraction += c.TractionForce;
            state.CorneringForce += MathF.Sqrt(MathF.Max(0, q.Limit * q.Limit - q.LongImpulse * q.LongImpulse)) / dt;
        }
        state.DepthSpeed = depthSpeed;
        state.EngineRpm = MathF.Max(0, omega) / RadiansPerRpm;
        state.EngineTorque = running ? combustionTorque - dragBase - dragRate * omega : 0;
        state.ClutchTorque = clutchImpulse / dt;
        state.EnginePowerFraction = Math.Clamp(state.EngineTorque * omega / drivetrain.MaximumPowerWatts, 0, 1);
        state.SurfaceContactMask = contactMask;
    }

    internal static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    internal static void Neutral(ref TrackedDriveState state)
    {
        state.LowRange = false;
        state.Gear = state.PendingGear = 0;
        state.ShiftTimer = state.GearHoldTime = state.Clutch = state.FuelDemand = 0;
    }

    private static void Shift(ref TrackedDriveState state, sbyte gear, float seconds)
    {
        state.PendingGear = gear;
        state.ShiftTimer = seconds;
        state.Clutch = 0;
    }
}
