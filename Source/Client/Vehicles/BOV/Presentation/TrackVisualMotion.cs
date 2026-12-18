using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal struct TrackVisualMotion
{
    internal float Phase;
    internal float WheelAngle;
    internal float SprocketAngle;
    internal float Lean;
    internal float GunElevation;
    internal float GroundSpeed;
    internal float TrackTension;
    internal float EngineLoad;
    internal byte ContactCount;
    internal byte ContactMask;
    internal uint PackedSurfaces;
    internal ulong WheelSnow, TreadState;
    internal ulong WheelSpeeds;
    internal bool UsesLocalContacts;
    internal ushort Powertrain;
    private TruckVisualPose truck;
    private bool hasWheelSample;
    internal readonly float EngineRpm => engineRpm;
    internal readonly sbyte Gear => gear;
    internal readonly float BeltSpeed => beltSpeed;
    internal readonly ReadOnlySpan<float> WheelOffsets => truck != null ? truck.Offsets : wheelOffsets;
    internal readonly ReadOnlySpan<float> InterWheelOffsets => interWheelOffsets == null ? ReadOnlySpan<float>.Empty : interWheelOffsets;
    private float engineRpm;
    private float beltSpeed;
    private float gunElevationVelocity;
    private sbyte gear;
    private bool phaseInitialized;
    private float phaseError;
    private const float NeutralTurnSpeed = .2f;
    private float differentialPhase, differentialWheelAngle;
    private byte lastPhaseSequence;
    private float[] wheelOffsets;
    private float[] interWheelOffsets;

    internal void Update(Item item, Controller controller, Controller gunnerController, float deltaTime)
    {
        VostokVehicleComponent component = item?.GetComponent<VostokVehicleComponent>();
        if (component != null)
        {
            Update(item, in component.Spec, controller, gunnerController, deltaTime);
            return;
        }
        VehicleSpec fallback = VehicleSpec.Tank;
        Update(item, in fallback, controller, gunnerController, deltaTime);
    }

    internal void Update(Item item, in VehicleSpec spec, Controller controller, Controller gunnerController, float deltaTime)
    {
        UsesLocalContacts = false;
        PhysicsBody body = item?.body;
        if (body == null || !body.Enabled || !float.IsFinite(deltaTime) || deltaTime <= 0f || item.Scale <= 0f) { return; }
        float dt = MathF.Min(deltaTime, 0.1f);
        UpdateGun(item, in spec, gunnerController, dt);
        if (spec.Geometry.IsRotorcraft) return;
        float rotation = body.Rotation;
        Vector2 forward = new(-MathF.Cos(rotation) * body.Dir, -MathF.Sin(rotation) * body.Dir);
        float speed = Vector2.Dot(body.LinearVelocity, forward);
        if (!float.IsFinite(speed)) { return; }
        GroundSpeed = speed;
        Lean = 0f;
        bool wheeled = spec.Wheeled != null;
        if (wheeled && spec.Geometry.RoadWheelCount == WheelDriveline.Axles) truck ??= new TruckVisualPose();
        else truck = null;

        bool hasAuthoritative = VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState authoritative);
        bool offline = GameMain.NetworkMember == null;
        bool locallyDriven = controller?.User != null && controller.User == Character.Controlled;
        VehicleTelemetry local = default;
        bool localAvailable = Plugin.TryGetVehicleTelemetry(item.ID, out local);
        bool hasLocal = (offline || locallyDriven) && localAvailable;

        ulong compressions;
        bool hasSuspensionSample;
        if (hasLocal)
        {
            UsesLocalContacts = wheeled;
            beltSpeed = local.BeltSpeed;
            engineRpm = local.EngineRpm;
            gear = local.Gear;
            EngineLoad = local.EngineLoad;
            ContactCount = local.ContactCount;
            ContactMask = local.ContactMask;
            PackedSurfaces = local.PackedSurfaces;
            WheelSnow = local.WheelSnow;
            WheelSpeeds = local.WheelSpeeds;
            Powertrain = local.Powertrain;
            compressions = local.PackedCompressions;
            hasSuspensionSample = true;
        }
        else if (hasAuthoritative)
        {
            beltSpeed = authoritative.BeltSpeed;
            engineRpm = authoritative.EngineRpm;
            gear = authoritative.Gear;
            EngineLoad = authoritative.EngineLoad;
            ContactCount = authoritative.ContactCount;
            ContactMask = authoritative.ContactMask;
            PackedSurfaces = authoritative.PackedSurfaces;
            WheelSnow = authoritative.WheelSnow;
            WheelSpeeds = authoritative.WheelSpeeds;
            Powertrain = authoritative.Powertrain;
            compressions = authoritative.PackedCompressions;
            hasSuspensionSample = true;
        }
        else
        {
            beltSpeed = speed;
            engineRpm = 0;
            gear = speed < -0.1f ? (sbyte)-1 : (sbyte)1;
            EngineLoad = 0f;
            ContactCount = 0;
            ContactMask = 0;
            PackedSurfaces = 0;
            WheelSnow = 0;
            WheelSpeeds = 0;
            Powertrain = 0;
            compressions = 0ul;
            hasSuspensionSample = false;
        }

        // Authoritative tread coating is transported snow, not support. The
        // locally predicted contact already owns load, sinkage and current slip.
        TreadState = wheeled && hasAuthoritative ? authoritative.PackedCompressions : compressions;

        float speedError = MathF.Abs(beltSpeed - speed);
        float targetTension = MathHelper.Clamp(speedError * 0.35f, 0f, 1f);
        float tensionBlend = 1f - MathF.Exp(-5f * dt);
        TrackTension += (targetTension - TrackTension) * tensionBlend;

        hasWheelSample = hasSuspensionSample;
        if (truck != null) truck.Update(item, in spec, in this, compressions, hasWheelSample, authoritative.Sequence, dt);
        else UpdateWheelOffsets(item, in spec, compressions, hasSuspensionSample, dt);
        float yawRate = item.GetComponent<VostokVehicleComponent>()?.Steering.YawRate ?? 0;
        bool neutralTurn = MathF.Abs(yawRate) > .0001f && MathF.Abs(beltSpeed) < NeutralTurnSpeed;
        float differentialTravel = ConvertUnits.ToDisplayUnits(yawRate * spec.Geometry.TrackGaugeMetres * .5f) * dt / item.Scale;
        differentialPhase = Wrap(differentialPhase - differentialTravel, spec.Geometry.LinkPitch);
        differentialWheelAngle = Wrap(differentialWheelAngle - differentialTravel / spec.Geometry.WheelRadius, MathHelper.TwoPi);
        float travel = ConvertUnits.ToDisplayUnits(neutralTurn ? 0 : beltSpeed) * dt / item.Scale;
        Phase = Wrap(Phase - travel, spec.Geometry.LinkPitch);
        if (hasAuthoritative && (!phaseInitialized || Sequence8.IsNewer(authoritative.Sequence, lastPhaseSequence)))
        {
            float pitch = spec.Geometry.LinkPitch;
            VehiclePresentationChannel.TryGetAge(item.ID, out float age);
            float projected = Wrap(authoritative.TrackPhase * spec.Geometry.LinkPitch -
                ConvertUnits.ToDisplayUnits(neutralTurn ? 0 : authoritative.BeltSpeed) * age / item.Scale, pitch);
            float error = Wrap(projected - Phase + pitch * 0.5f, pitch) - pitch * 0.5f;
            if (!phaseInitialized) { Phase = projected; phaseError = 0; }
            else phaseError = error;
            lastPhaseSequence = authoritative.Sequence;
            phaseInitialized = true;
        }
        float correction = phaseError * (1 - MathF.Exp(-12f * dt));
        phaseError -= correction;
        Phase = Wrap(Phase + correction, spec.Geometry.LinkPitch);
        WheelAngle = Wrap(WheelAngle + (correction - travel) / spec.Geometry.WheelRadius, MathHelper.TwoPi);
        SprocketAngle = Wrap(SprocketAngle + (correction - travel) / spec.Geometry.EndWheelRadius, MathHelper.TwoPi);
    }

    private void UpdateGun(Item item, in VehicleSpec spec, Controller gunnerController, float dt)
    {
        bool hasAuthoritative = VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState authoritative);
        bool offline = GameMain.NetworkMember == null;
        bool localAvailable = Plugin.TryGetVehicleTelemetry(item.ID, out _);
        bool locallyAimed = gunnerController?.User != null && gunnerController.User == Character.Controlled;
        if (localAvailable && (offline || locallyAimed))
        {
            GunElevation = Plugin.GetLocalGunElevation(item.ID);
            gunElevationVelocity = 0f;
        }
        else if (hasAuthoritative)
        {
            float authoritativeElevation = spec.Geometry.Gun.ElevationFromAim(authoritative.TurretAim);
            float blend = 1f - MathF.Exp(-18f * dt);
            GunElevation += (authoritativeElevation - GunElevation) * blend;
            GunElevation = spec.Geometry.Gun.ClampElevation(GunElevation);
            gunElevationVelocity = 0f;
        }
        else
        {
            spec.Geometry.Gun.AdvanceElevationServo(ref GunElevation, ref gunElevationVelocity, 0f, dt);
        }

        if (item.GetComponent<VostokVehicleComponent>() is { TurretDetached: false } turretOwner)
            GunElevation = MathF.Max(GunElevation, VehicleGunClearance.MinimumElevation(item, turretOwner.Tactical.WorldTurretYaw));

    }

    internal readonly float PhaseForSide(bool right, VehicleGeometry geometry) =>
        Wrap(Phase + (right ? differentialPhase : -differentialPhase), geometry.LinkPitch);
    internal readonly float WheelAngleForSide(bool right) => WheelAngle + (right ? differentialWheelAngle : -differentialWheelAngle);
    internal readonly float WheelAngleAt(int axle, bool right) => truck != null && (uint)axle < WheelDriveline.Axles
        ? truck.Angle(axle, right) : WheelAngleForSide(right);
    internal readonly float WheelSpeed(int axle) => truck != null && hasWheelSample && (uint)axle < WheelDriveline.Axles
        ? WheelDriveline.Speed(WheelSpeeds, axle) : BeltSpeed;
    internal readonly float TruckHeading(bool draw, float fallback) => truck == null ? fallback : draw ? truck.DrawHeading : truck.Heading;
    internal readonly float TruckSteerAngle(bool draw, float fallback) => truck == null ? fallback : draw ? truck.DrawSteerAngle : truck.SteerAngle;
    internal readonly float WheelOffset(int axle, bool draw) => (uint)axle >= (uint)WheelOffsets.Length ? 0f :
        draw && truck != null ? truck.DrawOffset(axle) : WheelOffsets[axle];

    internal void RefreshContactPose(Item item, in VehicleSpec spec, Controller driver)
    {
        if (truck != null) return;
        if (Plugin.TryGetVehicleTelemetry(item.ID, out VehicleTelemetry local) &&
            (GameMain.NetworkMember == null || driver?.User != null && driver.User == Character.Controlled))
        {
            UpdateWheelOffsets(item, in spec, local.PackedCompressions, true, 0f);
        }
        else if (VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState remote))
        {
            UpdateWheelOffsets(item, in spec, remote.PackedCompressions, true, 0f);
        }
    }

    internal readonly void RegisterSnowContacts(Item item, in VehicleSpec spec)
    {
        truck?.Prepare(item);
        WheelSnowVisuals.RegisterDrawTyres(item, in this, in spec);
    }

    private void UpdateWheelOffsets(Item item, in VehicleSpec spec, ulong compressions,
        bool hasSuspensionSample, float dt)
    {
        bool firstPose = wheelOffsets == null;
        int wheels = spec.Geometry.RoadWheelCount;
        if (wheelOffsets?.Length != wheels) { wheelOffsets = new float[wheels]; interWheelOffsets = new float[Math.Max(wheels - 1, 0)]; firstPose = true; }
        if (wheels == 0) return;
        float gravity = (GameMain.World?.Gravity.Length() ?? 9.80665f) * MathF.Abs(item.body.FarseerBody.GravityScale);
        float pixelsPerMeter = ConvertUnits.ToDisplayUnits(1f);
        float maximum = spec.Geometry.BeltRadius * 0.75f;
        float blend = 1f - MathF.Exp(-12f * dt);
        int fallbackCompression = TrackSuspensionPresentation.StaticCompressionQuantized(
            in spec.Suspension, gravity);

        for (int i = 0; i < wheels; i++)
        {
            int quantized = hasSuspensionSample
                ? (int)((compressions >> (i * 8)) & 0xfful)
                : fallbackCompression;
            float target = spec.Wheeled != null
                ? (gravity / MathF.Pow(2 * MathF.PI * spec.Suspension.FrequencyHz, 2) -
                    quantized * spec.Suspension.RestLength / 255) * pixelsPerMeter / item.Scale
                : TrackSuspensionPresentation.WheelOffsetDisplay(quantized, in spec.Suspension,
                    in spec.Chassis, pixelsPerMeter, item.Scale, spec.Geometry);

            if (firstPose || hasSuspensionSample) wheelOffsets[i] = target;
            else wheelOffsets[i] += (target - wheelOffsets[i]) * blend;
        }

        for (int i = 0; i < wheels - 1; i++)
        {
            float left = wheelOffsets[i];
            float right = wheelOffsets[i + 1];
            float curvature = 0f;
            if (i > 0 && i + 2 < wheels)
            {
                float outerMean = 0.5f * (wheelOffsets[i - 1] + wheelOffsets[i + 2]);
                float innerMean = 0.5f * (left + right);
                curvature = MathHelper.Clamp((innerMean - outerMean) * 0.35f, -maximum * 0.4f, maximum * 0.25f);
            }
            if (firstPose || hasSuspensionSample) interWheelOffsets[i] = curvature;
            else interWheelOffsets[i] += (curvature - interWheelOffsets[i]) * blend;
        }
    }

    private static float Wrap(float value, float length)
    {
        value %= length;
        return value < 0f ? value + length : value;
    }
}
