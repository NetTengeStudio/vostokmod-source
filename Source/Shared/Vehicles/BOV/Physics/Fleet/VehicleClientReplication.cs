using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Input;
#if SERVER
using Barotrauma.Networking;
#endif
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Damage;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

#if CLIENT
internal sealed class VehicleClientReplication
{
    private const float LocalBeltSnapError = 2f, LocalBeltCorrection = 0.35f;
    private readonly VehicleFleetStore store;
    private readonly VehicleBodySystem bodies;

    internal VehicleClientReplication(VehicleFleetStore store, VehicleBodySystem bodies) { this.store = store; this.bodies = bodies; }

    internal void StepMultiplayerClient(int index, ref HotVehicleStepState hot, Item vehicle, Controller controller,
        ushort driverId, in VehicleDamageState damage, float fixedDeltaTime)
    {
        sbyte localThrottle = 0;
        byte localBrake = 0;
        sbyte localSteering = 0;
        bool localDriver = controller?.User == Character.Controlled &&
            VehicleInputSampler.TrySample(vehicle, controller, out localThrottle, out localBrake, out localSteering);
        store.Refs[index].InputSender.Update(vehicle, controller, fixedDeltaTime, localDriver, localThrottle, localBrake, localSteering);
        ref ColdVehicleBindingState binding = ref store.Cold[index];
        bool remoteBody = !localDriver && VehicleMotionChannel.HasAuthority(vehicle);
        if (binding.RemoteBody != remoteBody)
        {
            Body body = vehicle.body.FarseerBody;
            body.BodyType = remoteBody ? BodyType.Kinematic : binding.SavedBodyType;
            if (!remoteBody && body.BodyType == BodyType.Dynamic) VehicleBodySystem.RestoreMassProperties(in hot, body);
            binding.RemoteBody = remoteBody;
            hot.Drive.DepthSpeed = hot.Drive.CorneringForce = 0;
            hot.Drive.BogieArticulation = hot.Drive.BogieRate = 0;
            hot.Drive.LowRange = false;
            for (int axle = 0; axle < WheelDriveline.Axles; ++axle) hot.Drive.Wheels[axle].Deflection = 0;
            body.Awake = true;
        }
        bool hasAuthoritative = VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState authoritative);
        if (!hasAuthoritative)
        {
            store.PresentationMask.Remove(index);
            hot.LastPresentationSequence = 0;
        }
        bool freshAuthoritative = hasAuthoritative && IsNewPresentation(index, ref hot, authoritative.Sequence);

        StepGunPresentation(index, ref hot, vehicle, hasAuthoritative, in authoritative, fixedDeltaTime);

        if (localDriver)
        {
            VehicleMotionChannel.RecordPrediction(vehicle);
            store.Vehicles.SetInput(store.Vehicles.HandleAt(index), localThrottle, localBrake * (1f / 255f), localSteering);
            if ((localThrottle != 0 || localBrake != 0 || localSteering != 0) && vehicle.body?.FarseerBody is { Awake: false } farseer)
            {
                farseer.Awake = true;
            }
            if (freshAuthoritative) { ReconcileLocalDriveState(ref hot.Drive, in authoritative, hot.Spec.Drivetrain.ShiftTime); }
            float drive = hasAuthoritative && authoritative.FuelPercent == 0
                ? 0f
                : store.Vehicles.GetThrottle(index);
            float stop = store.Vehicles.GetBrake(index);
            VehicleSteeringState steering = store.Refs[index].Tracked.Steering;
            bool engineRunning = store.Refs[index].Tracked.Ignition.State == VehicleIgnitionState.Running && damage.EngineOutput > 0 &&
                (hasAuthoritative ? authoritative.FuelPercent > 0 : store.Refs[index].Fuel is not { HasFuel: false });
            float turn = localSteering;
            steering.ResolveControls(ref turn, ref drive, ref stop, damage.EngineOutput * damage.TransmissionEfficiency,
                driverId != 0, engineRunning, in hot.Telemetry, hot.Spec.Wheeled != null);
            store.Refs[index].Tracked.Interaction.HoldForTraversal(ref drive, ref turn, ref stop, 1);
            if (turn == 0) steering.ReleaseInput();
            if (!engineRunning) drive = 0;
#if VOSTOK_DIAG
            Diagnostics.InEngineDiagHost.SampledVehicle = vehicle.ID;
            Diagnostics.InEngineDiagHost.AppliedDrive = drive;
            Diagnostics.InEngineDiagHost.AppliedBrake = stop;
#endif
            WheeledDynamics.Step(vehicle, in hot.Spec, in damage, store.GroundProbe, drive, stop,
                fixedDeltaTime, ref hot.Drive, out hot.Telemetry, engineRunning, steering.Projection);
            // Match the server ordering. The motion channel only reconciles
            // heading; it must never advance a second steering simulation.
            steering.Step(vehicle, turn, drive, stop, engineRunning, in damage, in hot.Spec.Drivetrain,
                ref hot.Drive, in hot.Telemetry, fixedDeltaTime);
            VehicleBodySystem.EnsureCollisionGeometry(vehicle, ref hot, ref binding);
            VehicleBodySystem.EnsureMassProperties(ref hot, vehicle.body.FarseerBody);
            hot.Telemetry.FuelPercent = hasAuthoritative ? authoritative.FuelPercent : byte.MaxValue;
            VehicleFleet.AdvanceTrackPhase(ref hot, vehicle, fixedDeltaTime);
            return;
        }

        store.Vehicles.ClearDirectInput(index);
        if (freshAuthoritative) { ApplyAuthoritativeDriveState(ref hot.Drive, in authoritative, hot.Spec.Drivetrain.ShiftTime); }

        float beltSpeed;
        float brake;
        if (hasAuthoritative)
        {
            beltSpeed = authoritative.BeltSpeed;
            brake = authoritative.Brake ? damage.BrakeCapacity : 0f;
        }
        else
        {
            float rotation = vehicle.body.Rotation;
            Vector2 forward = new(-MathF.Cos(rotation) * vehicle.body.Dir, -MathF.Sin(rotation) * vehicle.body.Dir);
            beltSpeed = Vector2.Dot(vehicle.body.LinearVelocity, forward);
            brake = driverId == 0 ? damage.BrakeCapacity : 0f;
        }

        WheeledDynamics.SampleReplica(vehicle, beltSpeed, brake, ref hot.Drive, out hot.Telemetry);
        hot.Telemetry.FuelPercent = hasAuthoritative ? authoritative.FuelPercent : byte.MaxValue;
        VehicleFleet.AdvanceTrackPhase(ref hot, vehicle, fixedDeltaTime);
    }

    private void StepGunPresentation(int index, ref HotVehicleStepState hot, Item vehicle, bool hasAuthoritative,
        in VehiclePresentationState authoritative, float fixedDeltaTime)
    {
        Controller gunner = store.Refs[index].Gunner;
        if (gunner?.User == Character.Controlled && VehicleTurretAim.TrySample(vehicle, gunner, out sbyte localAim)) hot.TurretTarget = localAim;
        else if (hasAuthoritative) hot.TurretTarget = authoritative.TurretAim;
        if (store.Refs[index].Tracked.Interaction.HasTraversal) hot.TurretVelocity = 0;
        else hot.Spec.Geometry.Gun.AdvanceElevationServo(ref hot.TurretPitch, ref hot.TurretVelocity,
            VehicleFireControlChannel.TryGet(vehicle.ID, out VehicleFireControlSnapshot fireControl) && fireControl.HasSolution
                ? fireControl.Elevation : hot.Spec.Geometry.Gun.ElevationFromAim(hot.TurretTarget), fixedDeltaTime);
    }

    private const float InputInterval = .05f;
    private float inputTimer;
    private PilotInput lastSent;

    internal void StepRotorcraftClient(int index, ref HotVehicleStepState hot, Item vehicle, Controller controller, float fixedDeltaTime)
    {
        ref VehicleSlotRefs refs = ref store.Refs[index];
        RotorcraftRuntime runtime = refs.Tracked.Rotor;
        bool local = RotorcraftInputSampler.TrySample(vehicle, runtime, out PilotInput input);
        ref ColdVehicleBindingState binding = ref store.Cold[index];
        bool remoteBody = !local && VehicleMotionChannel.HasAuthority(vehicle);
        Body body = vehicle.body.FarseerBody;
        if (binding.RemoteBody != remoteBody)
        {
            body.BodyType = remoteBody ? BodyType.Kinematic : binding.SavedBodyType;
            if (!remoteBody && body.BodyType == BodyType.Dynamic) VehicleBodySystem.RestoreMassProperties(in hot, body);
            binding.RemoteBody = remoteBody;
            body.Awake = true;
        }
        bool hasAuthoritative = VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState authoritative);
        StepGunPresentation(index, ref hot, vehicle, hasAuthoritative, in authoritative, fixedDeltaTime);
        if (!local)
        {
            runtime.FollowRemote(body.Rotation, refs.Tracked.Steering.Heading, fixedDeltaTime);
            runtime.AdvanceRotorPhase(fixedDeltaTime);
            RotorcraftDynamics.UpdateRemoteWash(vehicle, runtime, store.GroundProbe);
            hot.Telemetry.FuelPercent = hasAuthoritative ? authoritative.FuelPercent : byte.MaxValue;
            return;
        }
        uint sequence = RotorcraftInputSampler.NextSequence();
        runtime.Accept(Character.Controlled.ID, sequence, in input);
        VehicleMotionChannel.RecordPrediction(vehicle);
        RotorcraftDynamics.Step(vehicle, refs.Tracked, store.Modules[index] ?? refs.Tracked.Modules, refs.Fuel, store.GroundProbe, store.Cold[index].RotorHull, ref hot, fixedDeltaTime);
        inputTimer -= fixedDeltaTime;
        bool changed = input.Hover != lastSent.Hover || input.GearDown != lastSent.GearDown || input.TurnAround != lastSent.TurnAround ||
            input.Unaugmented != lastSent.Unaugmented || input.Brake != lastSent.Brake || input.Rockets != lastSent.Rockets ||
            input.Cannon != lastSent.Cannon || input.Salvo != lastSent.Salvo;
        if (inputTimer > 0f && !changed) return;
        VehicleRotorChannel.SendInput(vehicle, in input, runtime.Control.Lever, sequence, changed);
        lastSent = input;
        inputTimer = InputInterval;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsNewPresentation(int index, ref HotVehicleStepState hot, byte sequence)
    {
        if (store.PresentationMask.Contains(index) && !Sequence8.IsNewer(sequence, hot.LastPresentationSequence))
        {
            return false;
        }
        hot.LastPresentationSequence = sequence;
        store.PresentationMask.Add(index);
        return true;
    }

    private static void ReconcileLocalDriveState(ref TrackedDriveState state, in VehiclePresentationState authoritative, float shiftTime)
    {
        if (!state.WheelsInitialized)
        {
            ApplyAuthoritativeDriveState(ref state, in authoritative, shiftTime);
            return;
        }
        float beltError = authoritative.BeltSpeed - state.BeltSpeed;
        state.BeltSpeed = MathF.Abs(beltError) > LocalBeltSnapError
            ? authoritative.BeltSpeed
            : state.BeltSpeed + beltError * LocalBeltCorrection;
        for (int i = 0; i < WheelDriveline.Axles; i++)
        {
            ref WheelDriveState wheel = ref state.Wheels[i];
            float target = WheelDriveline.Speed(authoritative.WheelSpeeds, i);
            float error = target - wheel.Speed;
            wheel.Speed = MathF.Abs(error) > LocalBeltSnapError ? target : wheel.Speed + error * LocalBeltCorrection;
        }
        state.EngineRpm += (authoritative.EngineRpm - state.EngineRpm) * LocalBeltCorrection;
        state.Clutch += (authoritative.Clutch - state.Clutch) * LocalBeltCorrection;
        state.Gear = authoritative.Gear;
        state.PendingGear = authoritative.PendingGear;
        state.ShiftTimer = authoritative.ShiftFraction * shiftTime;
        state.GearHoldTime = authoritative.GearHoldFraction * .8f;
    }

    private static void ApplyAuthoritativeDriveState(ref TrackedDriveState state, in VehiclePresentationState authoritative, float shiftTime)
    {
        state.BeltSpeed = authoritative.BeltSpeed;
        for (int i = 0; i < WheelDriveline.Axles; i++) state.Wheels[i].Speed = WheelDriveline.Speed(authoritative.WheelSpeeds, i);
        state.WheelsInitialized = true;
        state.WheeledInitialized = true;
        state.EngineRpm = authoritative.EngineRpm;
        state.Clutch = authoritative.Clutch;
        state.Gear = authoritative.Gear;
        state.PendingGear = authoritative.PendingGear;
        state.ShiftTimer = authoritative.ShiftFraction * shiftTime;
        state.GearHoldTime = authoritative.GearHoldFraction * .8f;
        state.LastTraction = 0f;
    }
}
#endif
