using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;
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
    private Vector3 axleAngles;
    private bool wheeled;
    internal readonly float EngineRpm => engineRpm;
    internal readonly sbyte Gear => gear;
    internal readonly float BeltSpeed => beltSpeed;
    internal readonly ReadOnlySpan<float> WheelOffsets => wheelOffsets == null ? ReadOnlySpan<float>.Empty : wheelOffsets;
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
    private Vector3 suspensionVelocity, suspensionPosition;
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
        wheeled = spec.Wheeled != null;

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

        // Even the predicting driver consumes the server's load and slip.
        TreadState = wheeled && hasAuthoritative ? authoritative.PackedCompressions : compressions;
        if (wheeled && hasAuthoritative) WheelSnow = authoritative.WheelSnow;

        float speedError = MathF.Abs(beltSpeed - speed);
        float targetTension = MathHelper.Clamp(speedError * 0.35f, 0f, 1f);
        float tensionBlend = 1f - MathF.Exp(-5f * dt);
        TrackTension += (targetTension - TrackTension) * tensionBlend;

        UpdateWheelOffsets(item, in spec, compressions, hasSuspensionSample, dt);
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
        if (wheeled)
        {
            float angleScale = -ConvertUnits.ToDisplayUnits(dt) / (item.Scale * spec.Geometry.WheelRadius);
            axleAngles.X = Wrap(axleAngles.X + WheelSpeed(0) * angleScale, MathHelper.TwoPi);
            axleAngles.Y = Wrap(axleAngles.Y + WheelSpeed(1) * angleScale, MathHelper.TwoPi);
            axleAngles.Z = Wrap(axleAngles.Z + WheelSpeed(2) * angleScale, MathHelper.TwoPi);
        }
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
    internal readonly float WheelAngleAt(int axle, bool right) => (wheeled ? axle switch { 0 => axleAngles.X, 1 => axleAngles.Y, 2 => axleAngles.Z, _ => WheelAngle } : WheelAngle) +
        (right ? differentialWheelAngle : -differentialWheelAngle);
    internal readonly float WheelSpeed(int axle) => wheeled && (uint)axle < WheelDriveline.Axles ? WheelDriveline.Speed(WheelSpeeds, axle) : BeltSpeed;

    internal void RefreshContactPose(Item item, in VehicleSpec spec, Controller driver)
    {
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

    // Body interpolation can lag the contact patch even in single player.
    // Match only the remaining suspension travel of a loaded tyre to the
    // same visual profile the snow atlas samples. Leave physics and snow untouched.
    internal readonly void RegisterSnowContacts(Item item, in VehicleSpec spec)
    {
        if (SnowRuntime.Field is not { } field || wheelOffsets == null) return;
        ulong snow = WheelSnow;
        if (GameMain.NetworkMember != null && VehiclePresentationChannel.TryGet(item.ID, out var remote))
            snow = remote.WheelSnow;
        if (snow == 0) return;
        (float sin, float cos) = MathF.SinCos(item.body.DrawRotation);
        float scale = item.Scale / WeatherService.UnitsPerMetre;
        if (cos < .8f || scale <= 0f) return;
        Vector2 origin = (item.body.DrawPosition - WeatherMap.DrawFrame) / WeatherService.UnitsPerMetre;
        float radius = spec.Geometry.WheelRadius * scale;
        for (int i = 0; i < Math.Min(WheeledSnow.Axles, wheelOffsets.Length); i++)
        {
            WheeledSnow.Unpack(snow, i, out float depth, out _, out float load);
            if (depth <= 0 || load <= 0) continue;
            var wheel = spec.Geometry.Wheel(i, false);
            float dx = wheel.X * item.body.Dir * scale;
            float dy = (wheel.Y - wheelOffsets[i]) * scale;
            float x = origin.X + dx * cos - dy * sin;
            float bottom = origin.Y + dx * sin + dy * cos - radius;
            int k = field.FindCover(new(x, bottom), .30f, includePrediction: true);
            if (k < 0 || field.FrontMask[k] < .5f) continue;
            float support = field.TreadYAt(k, x, includePrediction: true);
            float crest = field.FrontHeightAtX(k, x, includePrediction: true);
            float lip = crest - support;
            if (lip < .06f || lip > .115f) continue;
            // The outside radius follows the lug tips. Opaque rubber
            // between two lugs sits a few millimetres inside that circle.
            const float lugInset = .004f;
            float target = MathF.Max(support, crest - SnowTuning.TyreCoverMetres - lugInset);
            float delta = target - bottom;
            if (MathF.Abs(delta) <= .075f) wheelOffsets[i] -= delta / (cos * scale);
        }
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

            if (spec.Wheeled != null && i < 3)
            {
                // Critically damp the quantized network samples. Keep the
                // interpolator separate from draw-time tyre contact correction.
                ref float pos = ref (i == 0 ? ref suspensionPosition.X : ref i == 1 ? ref suspensionPosition.Y : ref suspensionPosition.Z);
                ref float vel = ref (i == 0 ? ref suspensionVelocity.X : ref i == 1 ? ref suspensionVelocity.Y : ref suspensionVelocity.Z);
                if (firstPose) { pos = target; vel = 0; }
                float omega = 2 * MathF.PI * MathF.Max(4, spec.Suspension.FrequencyHz * 2);
                float e = MathF.Exp(-omega * dt), d = pos - target, b = vel + omega * d;
                pos = target + (d + b * dt) * e;
                vel = (vel - omega * b * dt) * e;
                wheelOffsets[i] = pos;
            }
            else if (firstPose || hasSuspensionSample) wheelOffsets[i] = target;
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
