using System;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Animation;

/// <summary>
/// Live secondary-motion layer for seated vehicle crew (K-4310 driver, front passenger,
/// rear troop bay, and cockpit/commander seats). Driven solely from read-only physics,
/// steering, telemetry, and cabin temperature data via pole-matched Second-Order Dynamics.
/// </summary>
internal static class LivingCrewMotion
{
    private static readonly SecondOrderParams SwayParams     = new(1.6f, 0.88f, 0.10f);
    private static readonly SecondOrderParams PitchParams    = new(1.5f, 0.88f, 0.08f);
    private static readonly SecondOrderParams HeadLagParams  = new(1.9f, 0.86f, 0.05f);
    private static readonly SecondOrderParams GazeParams     = new(2.2f, 0.92f, 0.15f);
    private static readonly SecondOrderParams SteerParams    = new(3.4f, 0.90f, 0.25f);
    private static readonly SecondOrderParams PostureParams  = new(0.9f, 0.95f, 0.00f);

    private sealed class CrewState
    {
        internal Item Vehicle;
        internal Vector2 SmoothVelocity;
        internal float SmoothAngularVel;
        internal float PrevSteer;
        internal sbyte PrevGear;
        internal bool PrevParking;
        internal bool Initialized;

        internal float Clock;
        internal float PhaseSeed;
        internal float ShiftTimer;
        internal float ShiftDuration;
        internal bool ShiftToParking;
        internal float HornTimer;

        internal SecondOrderVector2 SeatJolt;
        internal SecondOrderScalar TorsoInertia;
        internal SecondOrderScalar HeadInertia;
        internal SecondOrderScalar GazeSmooth;
        internal SecondOrderScalar SteerSmooth;
        internal SecondOrderScalar ColdSmooth;
    }

    private static readonly Core.OwnerStateStore<Character, CrewState> States = new();

    internal static void Release(Character character)
    {
        if (character == null) return;
        int idx = States.Index(character);
        if (idx >= 0) States.RemoveAt(idx);
    }

    internal static void Reset() => States.Clear();

    /// <summary>
    /// Applies living G-force inertia, suspension jolt, breathing, active gaze,
    /// cold-cabin shivering vs. warm relaxation, and driver steering/gear-shift motion
    /// onto a seated K-4310 pose while preserving cab bounds and door occlusion.
    /// </summary>
    internal static void ApplyTruckCrew(Character character, Item vehicle, int seatIndex, float dt,
        Vector2 cabUp, float facing, ref HumanoidPose pose)
    {
        if (character == null || vehicle?.body == null || !float.IsFinite(dt) || dt <= 0f) return;

        float safeDt = Math.Clamp(dt, 0.004f, 0.1f);
        CrewState st = GetOrCreate(character, vehicle);
        st.Clock += safeDt;

        Vector2 forward = new Vector2(cabUp.Y, -cabUp.X) * facing;
        Vector2 vel = vehicle.body.LinearVelocity;
        float angVel = vehicle.body.AngularVelocity;

        var tracked = vehicle.GetComponent<VostokVehicleComponent>();
        float rawSteer = tracked != null ? tracked.Steering.SteerAngle / VehicleSteeringState.MaxSteerAngle : 0f;
        rawSteer = float.IsFinite(rawSteer) ? Math.Clamp(rawSteer, -1f, 1f) : 0f;
        var cabin = tracked?.Interaction.Cabin;

        bool hasTelemetry = Plugin.TryGetVehicleTelemetry(vehicle.ID, out VehicleTelemetry telemetry);
        sbyte gear = hasTelemetry ? telemetry.Gear : (sbyte)0;
        float engineRpm = hasTelemetry ? telemetry.EngineRpm : 0f;
        float groundSpeed = hasTelemetry ? MathF.Abs(telemetry.AverageGroundSpeed) : vel.Length();
        bool parking = cabin?.Parking ?? false;
        bool honking = cabin?.Honking ?? false;

        if (!st.Initialized)
        {
            st.Initialized = true;
            st.SmoothVelocity = vel;
            st.SmoothAngularVel = angVel;
            st.PrevSteer = rawSteer;
            st.PrevGear = gear;
            st.PrevParking = parking;
            st.SeatJolt.Reset(Vector2.Zero);
            st.TorsoInertia.Reset(0f);
            st.HeadInertia.Reset(0f);
            st.GazeSmooth.Reset(0f);
            st.SteerSmooth.Reset(rawSteer);
            st.ColdSmooth.Reset(0f);
        }

        // 1. Low-pass filtered chassis G-force & suspension inertia (rejects 20 Hz MP velocity steps).
        float velAlpha = 1f - MathF.Exp(-7f * safeDt);
        Vector2 nextSmoothVel = Vector2.Lerp(st.SmoothVelocity, vel, velAlpha);
        float nextSmoothAngVel = MathHelper.Lerp(st.SmoothAngularVel, angVel, velAlpha);
        Vector2 rawAcc = (nextSmoothVel - st.SmoothVelocity) / safeDt;
        if (!float.IsFinite(rawAcc.X + rawAcc.Y) || rawAcc.LengthSquared() > 2500f) rawAcc = Vector2.Zero;
        float forwardAcc = Math.Clamp(Vector2.Dot(rawAcc, forward), -8f, 8f);
        float verticalAcc = Math.Clamp(Vector2.Dot(rawAcc, cabUp), -8f, 8f);
        float angularAcc = Math.Clamp((nextSmoothAngVel - st.SmoothAngularVel) / safeDt, -6f, 6f);

        st.SmoothVelocity = nextSmoothVel;
        st.SmoothAngularVel = nextSmoothAngVel;

        // Gentle low-frequency suspension swell (no high-frequency MP buzz/jitter).
        float speedFactor = Math.Clamp(groundSpeed / 8f, 0f, 1f);
        float roadBounce = speedFactor * 0.0030f * MathF.Sin(st.Clock * 3.8f + st.PhaseSeed);
        float engineBuzz = 0f;

        // Inertial displacement targets in seat space (meters in sim units, scaled gently to stay inside cab).
        float scale = vehicle.Scale;
        float targetShiftFwd = Math.Clamp(-forwardAcc * 0.0055f, -0.040f, 0.040f) * scale;
        float targetShiftUp = Math.Clamp(-verticalAcc * 0.0050f, -0.036f, 0.032f) * scale + roadBounce * scale;
        Vector2 jolt = st.SeatJolt.Step(new Vector2(targetShiftFwd, targetShiftUp), safeDt, in SwayParams, maxTargetSpeed: 1.5f);

        // Positive lean = lean forward; accelerating forward leans back (-), braking pitches forward (+).
        float targetLeanG = Math.Clamp(-forwardAcc * 0.018f - angularAcc * 0.010f * facing, -0.18f, 0.20f);
        float leanG = st.TorsoInertia.Step(targetLeanG, safeDt, in PitchParams, maxTargetSpeed: 3f);

        // Head lags behind torso accelerations for natural neck inertia.
        float targetHeadG = Math.Clamp(-forwardAcc * 0.022f + verticalAcc * 0.010f, -0.20f, 0.22f);
        float headG = st.HeadInertia.Step(targetHeadG, safeDt, in HeadLagParams, maxTargetSpeed: 3.5f);

        // 2. Cabin thermal posture: cold shiver vs. warm relaxed recline.
        float coldTarget = 0f;
        float warmTarget = 0f;
        if (cabin is { Ready: true })
        {
            float temp = cabin.Temperature;
            float doorOpen = C4310Hatches.For(vehicle) is { } doors ? MathF.Max(doors.Opening(0), doors.Opening(1)) : 0f;
            float effectiveTemp = temp - (cabin.Fan ? 0f : 2.5f) - doorOpen * 6f;
            coldTarget = Math.Clamp((7f - effectiveTemp) / 24f, 0f, 1f);
            warmTarget = Math.Clamp((temp - 12f) / 14f, 0f, 1f) * (1f - Math.Clamp(doorOpen, 0f, 1f));
        }
        else if (seatIndex >= 2)
        {
            // Rear canvas troop bay feels cooler than a heated cab.
            coldTarget = 0.25f;
        }
        float cold = st.ColdSmooth.Step(coldTarget, safeDt, in PostureParams, maxTargetSpeed: 1.5f);

        // Keep cold posture huddle without high-frequency shiver jitter.
        float shiverAngle = 0f;
        float shiverShift = 0f;

        // 3. Asymmetric breathing cycle (faster inhale, slower relaxed exhale).
        float breathFreq = MathHelper.Lerp(0.23f, 0.34f, cold);
        float breathPhase = (st.Clock * breathFreq + st.PhaseSeed * 0.37f) % 1f;
        float breathWave = breathPhase < 0.38f
            ? ProceduralCurves.Organic(breathPhase / 0.38f)
            : 1f - ProceduralCurves.HeavySettle((breathPhase - 0.38f) / 0.62f);
        float breathCentered = breathWave - 0.45f;
        float breathRise = breathCentered * (0.0085f + 0.003f * cold) * scale;
        float breathLean = breathCentered * 0.018f;

        // 4. Steering tracking + gear-shift / parking-brake / horn interaction (Driver index == 0).
        float steer = st.SteerSmooth.Step(rawSteer, safeDt, in SteerParams, maxTargetSpeed: 6f);
        float steerRate = Math.Clamp((steer - st.PrevSteer) / safeDt, -4f, 4f);
        st.PrevSteer = steer;

        if (seatIndex == 0)
        {
            if (hasTelemetry && gear != st.PrevGear)
            {
                st.ShiftTimer = 0f;
                st.ShiftDuration = 0.50f;
                st.ShiftToParking = false;
                st.PrevGear = gear;
            }
            else if (parking != st.PrevParking)
            {
                st.ShiftTimer = 0f;
                st.ShiftDuration = 0.46f;
                st.ShiftToParking = true;
                st.PrevParking = parking;
            }
            if (st.ShiftDuration > 0f)
            {
                st.ShiftTimer += safeDt;
                if (st.ShiftTimer >= st.ShiftDuration) { st.ShiftTimer = 0f; st.ShiftDuration = 0f; }
            }
            if (honking) st.HornTimer = MathF.Min(0.32f, st.HornTimer + safeDt * 2.5f);
            else st.HornTimer = MathF.Max(0f, st.HornTimer - safeDt * 3.5f);
        }

        // 5. Active head-look (driver tracks road/turn/cursor; passengers gently look around).
        float targetLook = 0f;
        if (seatIndex == 0)
        {
            // Subtle cursor look within comfortable cab windshield bounds + slight turn/shift glance.
            Vector2 cursorSim = ConvertUnits.ToSimUnits(character.CursorPosition);
            Vector2 toCursor = cursorSim - pose.Torso;
            float along = Vector2.Dot(toCursor, forward);
            float vert = Vector2.Dot(toCursor, cabUp);
            if (along > 0.15f && float.IsFinite(along + vert))
                targetLook = Math.Clamp(-MathF.Atan2(vert, MathF.Max(0.6f, along)) * 0.34f, -0.20f, 0.24f);
            targetLook += Math.Clamp(steerRate * 0.045f, -0.09f, 0.09f);
            if (st.ShiftDuration > 0f)
            {
                float shiftLook = ProceduralCurves.Impulse(st.ShiftTimer, 0f, st.ShiftDuration * 0.8f);
                targetLook += 0.16f * shiftLook;
            }
        }
        else
        {
            // Calm passenger ambient glance + subtle look toward bumps or open door.
            float glance = MathF.Sin(st.Clock * 0.42f + st.PhaseSeed) * 0.11f +
                           MathF.Sin(st.Clock * 0.19f + st.PhaseSeed * 2.7f) * 0.08f;
            targetLook = glance;
        }
        float gazeOffset = st.GazeSmooth.Step(targetLook, safeDt, in GazeParams, maxTargetSpeed: 4f);

        // 6. Compose final living deltas onto the seated pose.
        float postureLean = cold * 0.078f - warmTarget * 0.042f;
        float turnEffortLean = seatIndex == 0 ? Math.Clamp(MathF.Abs(steer) * 0.045f + MathF.Abs(steerRate) * 0.025f, 0f, 0.09f) : 0f;
        float shiftLean = seatIndex == 0 && st.ShiftDuration > 0f
            ? 0.085f * ProceduralCurves.Impulse(st.ShiftTimer, 0f, st.ShiftDuration) : 0f;

        float totalTorsoLean = leanG + breathLean + postureLean + turnEffortLean + shiftLean + shiverAngle;
        float totalWaistLean = leanG * 0.42f + postureLean * 0.35f;
        float totalHeadGaze = headG + gazeOffset + cold * 0.065f - warmTarget * 0.025f + shiverAngle * 1.25f;

        Vector2 torsoDelta = forward * (jolt.X + shiverShift) + cabUp * (jolt.Y + breathRise - cold * 0.014f * scale);
        pose.Torso += torsoDelta;
        pose.TorsoAngle -= facing * totalTorsoLean;
        pose.WaistAngle -= facing * totalWaistLean;
        pose.HeadAngle -= facing * totalHeadGaze;

        // Subtle shoulder / arm life.
        if (seatIndex == 0 && tracked != null)
        {
            // Smooth 3D rim grip driven by filtered steering angle (no raw snap), plus horn / gear-shift reach!
            float yaw = tracked.Steering.Heading;
            float wheelRad = C4310SteeringWheel.Rotation(steer);
            float sweep = 0.78f * MathF.Sin(wheelRad);
            float ratio = C4310CabMotion.Units * scale / 100f;
            Matrix localToSim = Matrix.CreateScale(ratio * vehicle.body.Dir, ratio, 1f) * Matrix.CreateRotationZ(vehicle.body.Rotation);
            Vector2 originSim = ConvertUnits.ToSimUnits(vehicle.WorldPosition);

            Vector2 ModelToSim(Vector2 modelPt) => originSim + Vector2.TransformNormal(modelPt, localToSim);

            // Subtle steering hand push-pull offset along the rim + tiny engine vibration.
            Vector2 leftRim = C4310SteeringWheel.Grip(0.68f - sweep, yaw);
            Vector2 rightRim = C4310SteeringWheel.Grip(MathF.PI - 0.10f - sweep, yaw);

            // Shift both rim grips slightly with suspension jolt so wrists don't hyperextend on bumps.
            Vector2 rimBounce = cabUp * (jolt.Y * 0.25f + engineBuzz * 0.45f * scale);
            pose.LeftHand.Target = ModelToSim(leftRim) + rimBounce;
            pose.RightHand.Target = ModelToSim(rightRim) + rimBounce;
            pose.LeftHand.Contact = 0.75f;
            pose.RightHand.Contact = 0.75f;

            // Horn press: right hand moves cleanly to steering wheel center pad.
            if (st.HornTimer > 0.01f && st.ShiftDuration <= 0f)
            {
                float hBlend = ProceduralCurves.CrispReach(Math.Clamp(st.HornTimer / 0.25f, 0f, 1f));
                Vector2 wheelCenter = ModelToSim(new Vector2(C4310SteeringWheel.Centre.X, C4310SteeringWheel.Centre.Y));
                pose.RightHand.Target = ProceduralCurves.HandReachArc(pose.RightHand.Target, wheelCenter, hBlend, lift: 0.015f * scale);
                pose.RightHand.Contact = MathHelper.Lerp(0.75f, 0.35f, hBlend);
            }

            // Gear-shift / parking-brake reach: crisp curved arc down-forward to cab floor shifter, pause, return!
            if (st.ShiftDuration > 0f)
            {
                float u = Math.Clamp(st.ShiftTimer / st.ShiftDuration, 0f, 1f);
                // Shifter knob sits inside the cab below the dash, forward-inward of the driver's hip (strictly inside door plane).
                Vector2 shifterModel = st.ShiftToParking
                    ? new Vector2(-2.96f, 1.18f)
                    : new Vector2(-3.04f, 1.14f);
                Vector2 shifterSim = ModelToSim(shifterModel);
                float reach;
                if (u < 0.36f) reach = ProceduralCurves.CrispReach(u / 0.36f);
                else if (u < 0.62f) reach = 1f;
                else reach = 1f - ProceduralCurves.Organic((u - 0.62f) / 0.38f);

                // Tiny brisk flick during the middle shift notch.
                float notch = u is >= 0.36f and <= 0.62f
                    ? MathF.Sin((u - 0.36f) / 0.26f * MathF.PI) * 0.025f * scale : 0f;
                Vector2 shifted = ProceduralCurves.HandReachArc(pose.RightHand.Target, shifterSim + forward * notch, reach, lift: 0.03f * scale);
                pose.RightHand.Target = shifted;
                pose.RightHand.Contact = MathHelper.Lerp(0.75f, 0.15f, reach);
            }
        }
        else
        {
            // Passengers: hands react to chassis sway, breathing, and pull slightly inward when freezing!
            Vector2 handLife = torsoDelta * 0.85f - forward * (cold * 0.045f * scale) + cabUp * (cold * 0.035f * scale);
            pose.LeftHand.Target += handLife + cabUp * (shiverShift * 1.4f);
            pose.RightHand.Target += handLife - cabUp * (shiverShift * 1.1f);
        }

        // Keep feet grounded firmly on the cab floor/pedals with tiny ankle jolt only.
        Vector2 footMicro = cabUp * (jolt.Y * 0.15f);
        pose.LeftFoot.Target += footMicro;
        pose.RightFoot.Target += footMicro;
    }

    /// <summary>
    /// Lightweight living secondary motion for non-truck seated crew (rotorcraft cockpit, tank commander).
    /// </summary>
    internal static void ApplyGenericCrew(Character character, Item vehicle, float dt, Vector2 up, float facing, ref HumanoidPose pose)
    {
        if (character == null || vehicle?.body == null || !float.IsFinite(dt) || dt <= 0f) return;
        float safeDt = Math.Clamp(dt, 0.004f, 0.1f);
        CrewState st = GetOrCreate(character, vehicle);
        st.Clock += safeDt;

        Vector2 forward = new Vector2(up.Y, -up.X) * facing;
        Vector2 vel = vehicle.body.LinearVelocity;
        if (!st.Initialized)
        {
            st.Initialized = true;
            st.SmoothVelocity = vel;
            st.SeatJolt.Reset(Vector2.Zero);
            st.TorsoInertia.Reset(0f);
            st.HeadInertia.Reset(0f);
        }
        float velAlpha = 1f - MathF.Exp(-7f * safeDt);
        Vector2 nextVel = Vector2.Lerp(st.SmoothVelocity, vel, velAlpha);
        Vector2 rawAcc = (nextVel - st.SmoothVelocity) / safeDt;
        if (!float.IsFinite(rawAcc.X + rawAcc.Y) || rawAcc.LengthSquared() > 2500f) rawAcc = Vector2.Zero;
        st.SmoothVelocity = nextVel;

        float fwdAcc = Math.Clamp(Vector2.Dot(rawAcc, forward), -8f, 8f);
        float upAcc = Math.Clamp(Vector2.Dot(rawAcc, up), -8f, 8f);
        Vector2 jolt = st.SeatJolt.Step(new Vector2(Math.Clamp(-fwdAcc * 0.004f, -0.028f, 0.028f), Math.Clamp(-upAcc * 0.004f, -0.028f, 0.028f)),
            safeDt, in SwayParams, maxTargetSpeed: 1.5f);
        float leanG = st.TorsoInertia.Step(Math.Clamp(-fwdAcc * 0.014f, -0.12f, 0.12f), safeDt, in PitchParams, maxTargetSpeed: 3f);
        float headG = st.HeadInertia.Step(Math.Clamp(-fwdAcc * 0.016f + upAcc * 0.008f, -0.15f, 0.15f), safeDt, in HeadLagParams, maxTargetSpeed: 3.5f);

        float breath = MathF.Sin(st.Clock * 1.55f + st.PhaseSeed) * 0.006f;
        pose.Torso += forward * jolt.X + up * (jolt.Y + breath);
        pose.TorsoAngle -= facing * (leanG + breath * 1.8f);
        pose.HeadAngle -= facing * headG;
    }

    private static CrewState GetOrCreate(Character character, Item vehicle)
    {
        ref CrewState state = ref States.GetOrAdd(character);
        if (state == null || !ReferenceEquals(state.Vehicle, vehicle))
        {
            state = new CrewState
            {
                Vehicle = vehicle,
                PhaseSeed = (character.ID * 1.6180339f) % MathF.Tau
            };
        }
        return state;
    }
}
