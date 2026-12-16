using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal sealed class VehicleRideCamera
{
    private uint impactRevision;
    private Item owner;
    private int seat;
    private Vector2 previousVelocity, springVelocity, filteredAcceleration;
    private float filteredSuspension, filteredAngular, previousCompression, previousAngular, angularSpringVelocity, trackPhase, enginePhase, rotorPhase;
    private uint buffetSeed = 1;
    private const float BladeAmplitude = .9f, ImbalanceAmplitude = 3.2f, BuffetAmplitude = 2.4f;
    internal Vector2 Offset { get; private set; }
    internal float Tilt { get; private set; }

    internal void Reset() { owner = null; impactRevision = 0; Offset = springVelocity = Vector2.Zero; Tilt = angularSpringVelocity = trackPhase = enginePhase = rotorPhase = 0; Vibration = filteredAcceleration = Vector2.Zero; filteredSuspension = filteredAngular = 0; }

    internal void Step(Item vehicle, int role, float dt)
    {
        if (vehicle?.body == null || !float.IsFinite(dt) || dt <= 0) return;
        dt = MathF.Min(dt, .25f);
        ulong packed = 0; float belt = 0, rpm = 0; int contacts = 0;
        if (GameMain.NetworkMember != null && VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState remote))
        { packed = remote.PackedCompressions; belt = remote.BeltSpeed; rpm = remote.EngineRpm; contacts = remote.ContactCount; }
        else if (Plugin.TryGetVehicleTelemetry(vehicle.ID, out VehicleTelemetry local))
        { packed = local.PackedCompressions; belt = local.BeltSpeed; rpm = local.EngineRpm; contacts = local.ContactCount; }
        float compression = SuspensionTravel.Mean(packed, VehicleGeometry.For(vehicle).RoadWheelCount);
        Vector2 velocity = vehicle.body.LinearVelocity;
        float angular = vehicle.body.AngularVelocity;
        if (owner != vehicle || seat != role)
        {
            Reset(); owner = vehicle; seat = role; previousVelocity = velocity;
            previousAngular = angular; previousCompression = compression;
            if (VehicleCrewFeedback.Read(vehicle, out _, out uint existing, out _)) impactRevision = existing;
        }
        if (VehicleCrewFeedback.Read(vehicle, out Vector2 kick, out uint signal, out _) && signal != impactRevision)
        {
            impactRevision = signal;
            springVelocity += kick * (role == 1 ? 900 : 560);
            angularSpringVelocity += kick.X * (role == 1 ? 1.9f : 1.15f);
        }
        Vector2 acceleration = (velocity - previousVelocity) / dt;
        if (acceleration.LengthSquared() > 400) acceleration = Vector2.Normalize(acceleration) * 20;
        float suspensionRate = Math.Clamp((compression - previousCompression) / dt, -4, 4);
        float angularAcceleration = Math.Clamp((angular - previousAngular) / dt, -8, 8);
        previousVelocity = velocity; previousCompression = compression; previousAngular = angular;
        float filter = 1 - MathF.Exp(-dt * 14);
        filteredAcceleration += (acceleration - filteredAcceleration) * filter;
        filteredSuspension += (suspensionRate - filteredSuspension) * filter;
        filteredAngular += (angularAcceleration - filteredAngular) * filter;

        float frequency = role == 1 ? 3.4f : role == 0 ? 2.6f : 3.3f;
        float omega = frequency * MathHelper.TwoPi;
        Vector2 target = -filteredAcceleration * (role == 1 ? 2.15f : 1.5f) + Vector2.UnitY * (filteredSuspension * (role == 1 ? 3.65f : 2.9f));
        float decay = MathF.Exp(-omega * dt);
        Vector2 displacement = Offset - target;
        Vector2 joint = springVelocity + displacement * omega;
        Offset = target + (displacement + joint * dt) * decay;
        springVelocity = (springVelocity - joint * (omega * dt)) * decay;
        Offset = new Vector2(Math.Clamp(Offset.X, -28, 28), Math.Clamp(Offset.Y, -23, 23));
        float targetTilt = Math.Clamp(-filteredAngular * .005f - angular * .02f, -.045f, .045f);
        float angleDisplacement = Tilt - targetTilt, angleJoint = angularSpringVelocity + angleDisplacement * omega;
        Tilt = Math.Clamp(targetTilt + (angleDisplacement + angleJoint * dt) * decay, -.085f, .085f);
        angularSpringVelocity = (angularSpringVelocity - angleJoint * omega * dt) * decay;
        if (vehicle.GetComponent<VostokVehicleComponent>()?.Rotor is { } rotor) { RotorVibration(rotor, role, dt); return; }
        WheeledSpec wheels = vehicle.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled;
        bool wheeled = wheels != null;
        float trackAdvance = wheeled ? 0 : MathF.Abs(belt) * dt / MathF.Max(.01f, Core.VehicleGeometry.For(vehicle).LinkPitch * vehicle.Scale / 100f) * MathHelper.TwoPi;
        trackPhase = (trackPhase + trackAdvance) % MathHelper.TwoPi;
        float trackVibration = !wheeled && contacts > 0 ? Math.Clamp(MathF.Abs(belt) / 8, 0, 1) * (role == 1 ? 1.3f : 1f) : 0;
        float engineAdvance = dt * rpm * (wheeled ? wheels.Cylinders / 120f : 6f / 60) * MathHelper.TwoPi;
        enginePhase = (enginePhase + engineAdvance) % MathHelper.TwoPi;
        float engineVibration = rpm > 0 ? .22f : 0;
        Vibration = new Vector2(0, FrameAverage(trackPhase, trackAdvance) * trackVibration +
            FrameAverage(enginePhase, engineAdvance) * engineVibration);
    }

    private void RotorVibration(Rotorcraft.RotorcraftRuntime rotor, int role, float dt)
    {
        Vector3 level = rotor.Report.Vibration;
        float advance = rotor.State.Power.RotorSpeed * dt;
        rotorPhase = (rotorPhase + advance) % (MathHelper.TwoPi * rotor.Spec.Rotor.BladePassagesPerRevolution);
        int passages = rotor.Spec.Rotor.BladePassagesPerRevolution;
        buffetSeed ^= buffetSeed << 13; buffetSeed ^= buffetSeed >> 17; buffetSeed ^= buffetSeed << 5;
        float noise = (buffetSeed & 0xffff) / 32767.5f - 1f;
        float seat = role == 1 ? 1.15f : 1f;
        Vibration = new Vector2(FrameAverage(rotorPhase + 1.3f, advance) * level.Y * ImbalanceAmplitude * .6f,
            (FrameAverage(rotorPhase * passages, advance * passages) * level.X * BladeAmplitude + FrameAverage(rotorPhase, advance) * level.Y * ImbalanceAmplitude +
             noise * level.Z * BuffetAmplitude) * seat);
    }

    private static float FrameAverage(float phase, float advance)
    {
        float half = advance * .5f;
        return MathF.Sin(phase - half) * (MathF.Abs(half) < .0001f ? 1 : MathF.Sin(half) / half);
    }

    internal Vector2 Vibration { get; private set; }
}
