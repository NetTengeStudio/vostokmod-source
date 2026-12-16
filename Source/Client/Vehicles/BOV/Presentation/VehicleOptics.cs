using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using FarseerPhysics;
using Barotrauma.Items.Components;
using Barotrauma.Lights;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace Vostok.Vehicles;

internal static class VehicleOptics
{
    private static readonly SightReticleData ReticleData = SightReticleBlkParser.CreateDefaultTpdk1();
    private static readonly string[] RangeLabels = { "10", "20", "30", "40" };
    private const string StadiaBaseLabel = "2,7";
    private const string DayLabel = "DAY";
    private const string ThermalLabel = "THERMAL";

    private static string modDirectory;
    private static bool reticleLoaded;
    private static Effect effect;
    private static GraphicsDevice opticDevice;
    private static SpriteBatch opticSpriteBatch;
    private static RenderTarget2D opticScene;
    private static string rangeLabel = "";
    private static int cachedRangeTenths = -1;
    private static VehicleRangeStatus cachedRangeStatus;
    private static LanguageIdentifier rangeLanguage;
    private static bool effectAttempted;
    private static EffectParameter paramMatrixTransform;
    private static EffectParameter paramTexture;
    private static EffectParameter paramTime;
    private static EffectParameter paramViewMode;
    private static EffectParameter paramThermalMode;
    private static EffectParameter paramAspectRatio;
    private static EffectParameter paramHeatTexture;
    private static EffectParameter paramOpticStrength;
    private static EffectParameter paramThermalExposure, paramSensorTexel;
    private static EffectParameter paramOpticCenter, paramSensorQuality, paramDigitalZoom, paramRotorSensor;
    private static int sensorZoomTenths = -1, sensorRangeMetres = -1, sensorMode = -1;
    private static bool sensorRussian, sensorDigital;
    private static string sensorZoomLabel, sensorRangeLabel, sensorModeLabel;

    private static Item activeVehicle;
    private static ushort vehicleId;
    private static int seatIndex = -1;
    private static int opticMode;
    private static Combat.SightSpec Sight => activeVehicle?.GetComponent<VostokVehicleComponent>()?.Sensors.Spec.Sight;
    private static bool RotorSensor => LocalView == VehicleCrewView.GunnerSight && Sight != null;
    private static int ShaderOpticMode => RotorSensor ? Math.Max(0, opticMode - 1) : opticMode;
    private static bool thermalEnabled => ShaderOpticMode is 1 or 2 && LocalView is VehicleCrewView.GunnerSight or VehicleCrewView.CommanderSight;
    private static float OpticalZoom => RotorSensor && Sight is { } sight ? MathF.Min(opticZoomFactor, sight.OpticalZoom) : opticZoomFactor;
    private static float DigitalZoom => RotorSensor ? opticZoomFactor / OpticalZoom : 1f;
    private static bool previousNKeyDown;
    private static float opticZoomFactor = 1f;
    private static float bodycamRecoilImpulse;
    private static double recoilStarted = -100;
    private static float recoilPhase;
    private static Vector2 pointerOffset;
    private static int cachedDepthMeters = -1;
    private static string cachedDepthLabel = "DEPTH 000M";
    private static double lastRicochetTime;
    private static ushort lastRicochetVehicleId;

    internal static void NotifyRicochet(ushort vId)
    {
        lastRicochetTime = Timing.TotalTime;
        lastRicochetVehicleId = vId;
    }

    internal static void NotifyShot(ushort itemId)
    {
        if (!TryResolveSeat(Character.Controlled, out Item vehicle, out int role) || vehicle.ID != itemId) return;
        recoilStarted = Timing.TotalTime;
        recoilPhase = 0;
        bodycamRecoilImpulse = 1;
        if (opticCamera != null)
            opticCamera.Shake = MathF.Max(opticCamera.Shake, (role == 1 ? 42f : 30f) * VehicleClientSettings.ShakeStrength);
    }

    private static Camera opticCamera;
    private static Character cameraOwner;
    private static Item cameraVehicle;
    private static readonly RenderTargetSnapshot ComposeTargets = new();
    private static Entity previousLightTarget;
    private static Entity opticLightTarget;
    private static float previousDefaultZoom;
    private static float previousZoom;
    private static float previousRotation;
    private static readonly VehicleRideCamera RideCamera = new();
    private static bool previousFreeze;
    private static float previousMoveSmoothness;
    private static float previousOffsetAmount;
    private static bool cameraStateSaved;

    internal static ushort LocalVehicleId => vehicleId;
    internal static Vector2 AppliedShake { get; private set; }
    internal static Vector2 AimCenter
    {
        get
        {
            float width = GameMain.GraphicsWidth;
            float height = GameMain.GraphicsHeight;
            Vector2 center = new(width * 0.5f, height * 0.5f);
            if (RotorSensor) return center;
            Vector2 aim = center + pointerOffset;
            Vector2 offset = aim - center;
            float maxRadius = MathF.Min(width, height) * 0.44f;
            if (offset.LengthSquared() > maxRadius * maxRadius)
            {
                offset.Normalize();
                aim = center + offset * maxRadius;
            }
            return aim;
        }
    }
    internal static bool ThermalEnabled => thermalEnabled;
    internal static int OpticMode => opticMode;
    internal static float ZoomFactor => opticZoomFactor;
    private static bool opticCycleRequested;
    internal static void RequestOpticCycle() => opticCycleRequested = true;

    internal static Vector2 ScreenToWorld(Camera camera, Vector2 screen)
    {
        if (RotorSensor)
        {
            Vector2 center = new(GameMain.GraphicsWidth * .5f, GameMain.GraphicsHeight * .5f);
            screen = center + (screen - center) / DigitalZoom;
        }
        return camera.ScreenToWorld(screen);
    }

    internal static void Initialize(string directory)
    {
        if (string.Equals(modDirectory, directory, StringComparison.OrdinalIgnoreCase)) return;
        modDirectory = directory;
        reticleLoaded = false;
        EnsureSightReticle();
    }

    internal static void Install(Harmony harmony)
    {
        var moveCamera = AccessTools.Method(typeof(Camera), nameof(Camera.MoveCamera));
        if (moveCamera != null)
        {
            harmony.Patch(moveCamera,
                prefix: new HarmonyMethod(typeof(VehicleOptics), nameof(MoveCameraPrefix)),
                postfix: new HarmonyMethod(typeof(VehicleOptics), nameof(MoveCameraPostfix)));
        }
    }

    internal static void ResetRound()
    {
        shockOffset = shockVelocity = default;
        shockCamera = null;
        VehicleCrewScreen.Reset();
        RestoreCamera();
        vehicleId = 0;
        activeVehicle = null;
        AppliedShake = Vector2.Zero;
        seatIndex = -1;
        opticMode = 0;
        previousNKeyDown = false;
        opticCycleRequested = false;
        pointerOffset = Vector2.Zero;
        opticZoomFactor = 1f;
        bodycamRecoilImpulse = 0f;
        recoilStarted = -100;
        VehicleWeaponInputSender.Reset();
        VehicleSightInput.Reset();
        VehicleRangeInputSender.Reset();
        VehicleFireControlChannel.ResetRound();
    }

    private static Vector2 shockOffset, shockVelocity;
    private static Camera shockCamera;
    internal static void Shock(Vector2 source)
    {
        if (GameMain.GameScreen?.Cam is not { } camera) return;
        Vector2 delta = camera.WorldViewCenter - source;
        float range = delta.Length();
        if (!float.IsFinite(range) || range >= 4200) return;
        shockVelocity += (delta / MathF.Max(1, range) + Vector2.UnitY * .35f)
            * (590 * VehicleClientSettings.ShakeStrength * (1 - range / 4200));
    }

    private static void MoveCameraPrefix(Camera __instance, float deltaTime, ref bool allowZoom)
    {
        if (shockCamera == __instance && __instance != null)
        {
            __instance.Position -= shockOffset;
            shockCamera = null;
        }
        if (__instance == null || Cinematics.CinematicClient.BlocksInput || !TryGetActiveSeat(out Item vehicle, out int role) ||
            role != seatIndex || !ReferenceEquals(vehicle, activeVehicle))
        {
            RestoreCamera();
            return;
        }

        if (!cameraStateSaved || opticCamera != __instance || !ReferenceEquals(cameraVehicle, vehicle) ||
            !ReferenceEquals(cameraOwner, Character.Controlled))
        {
            RestoreCamera();
            opticCamera = __instance;
            cameraOwner = Character.Controlled;
            cameraVehicle = vehicle;
            previousDefaultZoom = __instance.DefaultZoom;
            previousZoom = __instance.Zoom;
            previousRotation = __instance.Rotation;
            previousFreeze = __instance.Freeze;
            previousMoveSmoothness = __instance.MoveSmoothness;
            previousOffsetAmount = __instance.OffsetAmount;
            previousLightTarget = LightManager.ViewTarget;
            opticLightTarget = vehicle;
            cameraStateSaved = true;
        }

        VostokVehicleRiderComponent.GetZoomLimits(vehicle, role, out float minZoom, out float maxZoom);
        if (RotorSensor && Sight is { } sightSpec) maxZoom = sightSpec.MaximumZoom;
        if (!VehicleUiInput.PointerBlocked && MathF.Abs(PlayerInput.ScrollWheelSpeed) > 0.01f)
        {
            opticZoomFactor = Math.Clamp(
                opticZoomFactor + PlayerInput.ScrollWheelSpeed * 0.00065f,
                minZoom,
                maxZoom);
        }

        allowZoom = false;
        VehicleCrewView view = ViewFor(vehicle, role);
        __instance.DefaultZoom = TargetZoom(view) * OpticalZoom;
        __instance.MoveSmoothness = view is VehicleCrewView.CommanderSight or VehicleCrewView.CommanderExposed ? 2.6f : 3.4f;
        __instance.OffsetAmount = 0f;
        __instance.Freeze = false;
        LightManager.ViewTarget = vehicle;

        recoilPhase = MathF.Max(0, (float)(Timing.TotalTime - recoilStarted));
        bodycamRecoilImpulse = recoilPhase < .8f ? MathF.Exp(-recoilPhase * 7f) : 0;

        Vector2 screenCenter = new(GameMain.GraphicsWidth * 0.5f, GameMain.GraphicsHeight * 0.5f);
        if (!VehicleUiInput.PointerBlocked) pointerOffset = PlayerInput.MousePosition - screenCenter;
        Vector2 screenOffset = pointerOffset;
        float halfW = MathF.Max(1f, screenCenter.X);
        float halfH = MathF.Max(1f, screenCenter.Y);
        float nx = Math.Clamp(screenOffset.X / halfW, -1f, 1f);
        float ny = Math.Clamp(-screenOffset.Y / halfH, -1f, 1f);
        float radial = MathF.Min(1f, MathF.Sqrt(nx * nx + ny * ny));
        float gain = radial * (0.35f + 0.65f * radial);

        float reach = SightReach(view, opticZoomFactor);
        float panX = nx * gain * PanRangeX(view) * reach;
        float panY = ny * gain * PanRangeY(view) * reach;

        bool commanderRepeater = view == VehicleCrewView.CommanderSight && thermalEnabled;
        if (commanderRepeater)
        {
            float elevation = VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState sightState)
                ? Core.VehicleGeometry.For(vehicle).Gun.ElevationFromAim(sightState.TurretAim) : Plugin.GetLocalGunElevation(vehicle.ID);
            Vector2 sightDirection = Core.VehicleGeometry.For(vehicle).Gun.BarrelDirection(vehicle, elevation);
            float repeaterReach = PanRangeX(VehicleCrewView.GunnerSight) * reach;
            panX = sightDirection.X * repeaterReach;
            panY = sightDirection.Y * repeaterReach;
            pointerOffset = Vector2.Zero;
        }

        Vector2 baseAnchor = view == VehicleCrewView.CommanderExposed
            ? VehiclePoseSockets.MachineGunWorld(vehicle)
            : VostokVehicleRiderComponent.OpticWorldPosition(vehicle, commanderRepeater ? 1 : role);
        if (vehicle.body != null)
        {
            RideCamera.Step(vehicle, role, deltaTime);
            float recoilMagnitude = role == 1 ? 30f : role == 2 ? 22f : 16f;
            Vector2 recoilMotion = bodycamRecoilImpulse * recoilMagnitude *
                new Vector2(MathF.Sin(recoilPhase * 38f), MathF.Cos(recoilPhase * 32f) * .65f);
            AppliedShake = (RideCamera.Offset + RideCamera.Vibration + recoilMotion) * VehicleClientSettings.ShakeStrength;
            baseAnchor += AppliedShake;
        }
        else AppliedShake = Vector2.Zero;

        if (RotorSensor && vehicle.GetComponent<VostokVehicleComponent>() is { } stabilized)
        {
            Combat.SensorSuite suite = stabilized.Sensors;
            Rotorcraft.Attitude attitude = VehicleSensorFrames.Mounted(vehicle, stabilized, suite.Spec.SightMount);
            Vector3 direction = suite.Sight.Direction(in attitude);
            baseAnchor = VehicleSensorFrames.Display(vehicle, stabilized, suite.Spec.Sight.Mount, suite.Spec.SightMount);
            float distance = PanRangeX(VehicleCrewView.GunnerSight) * reach;
            panX = direction.X * distance; panY = direction.Y * distance;
        }
        __instance.TargetPos = baseAnchor + new Vector2(panX, panY);
    }

    private static void MoveCameraPostfix(Camera __instance, float deltaTime)
    {
        if (__instance == GameMain.GameScreen?.Cam && deltaTime > 0 && !Cinematics.CinematicClient.BlocksInput &&
            shockOffset.LengthSquared() + shockVelocity.LengthSquared() > .0001f)
        {
            const float omega = 19;
            Vector2 impulse = shockVelocity + omega * shockOffset;
            float decay = MathF.Exp(-omega * deltaTime);
            shockOffset = (shockOffset + deltaTime * impulse) * decay;
            shockVelocity = (shockVelocity - omega * deltaTime * impulse) * decay;
            __instance.Position += shockOffset;
            shockCamera = __instance;
        }
        if (Cinematics.CinematicClient.BlocksInput || !cameraStateSaved || opticCamera != __instance || seatIndex < 0) { return; }
        float dt = Math.Clamp(deltaTime, 0f, 0.1f);
        VehicleCrewView view = LocalView;
        float targetZoom = TargetZoom(view) * OpticalZoom;
        __instance.Zoom = MathHelper.Lerp(__instance.Zoom, targetZoom, 1 - MathF.Exp(-dt * 4.2f));

        if (activeVehicle?.body != null)
        {
            float stabilization = RotorSensor ? 0f : Stabilization(view);
            float recoilTilt = bodycamRecoilImpulse * MathF.Sin(recoilPhase * 34f) * (seatIndex == 1 ? .055f : .04f);
            float targetRotation = Math.Clamp(-activeVehicle.body.Rotation * stabilization +
                (RideCamera.Tilt + recoilTilt) * VehicleClientSettings.ShakeStrength, -.14f, .14f);
            __instance.Rotation = MathHelper.Lerp(__instance.Rotation, targetRotation, 1 - MathF.Exp(-dt * 9));
        }
        else __instance.Rotation = MathHelper.Lerp(__instance.Rotation, 0, 1 - MathF.Exp(-dt * 10));
    }

    internal static void UpdateInput()
    {
        VehicleCrewScreen.UpdateOwner();
        VehicleSeatInputSender.Update();
        if (!TryGetActiveSeat(out Item vehicle, out int role))
        {
            ResetRound();
            return;
        }

        activeVehicle = vehicle;
        if (!ReferenceEquals(cameraVehicle, vehicle) || !ReferenceEquals(cameraOwner, Character.Controlled) ||
            vehicle.ID != vehicleId || role != seatIndex)
        {
            vehicleId = vehicle.ID;
            seatIndex = role;
            opticMode = 0;
            opticZoomFactor = 1f;
            bodycamRecoilImpulse = 0f;
            recoilStarted = -100;
            pointerOffset = Vector2.Zero;
        }

        bool nDown = VehicleClientSettings.OpticMode.IsDown();
        if (!VehicleUiInput.KeyboardBlocked && nDown && !previousNKeyDown || opticCycleRequested)
        {
            opticCycleRequested = false;
            opticMode = vehicle.GetComponent<VostokVehicleComponent>()?.Rotor != null && role == 1 ? (opticMode + 1) % 5 : role == 0 ? 0 : role == 2 ? opticMode switch { 0 => 3, 3 => 1, 1 => 2, _ => 0 } : (opticMode + 1) % 3;
        }
        previousNKeyDown = nDown;
        if (RotorSensor && role == VostokVehicleRiderComponent.WeaponStation(vehicle)) VehicleSightInput.Update(vehicle, opticZoomFactor, (float)Timing.Step);
        else VehicleSightInput.Reset();

        if (role == VostokVehicleRiderComponent.WeaponStation(vehicle))
        {
            VehicleWeaponInputSender.Update(vehicle, VostokVehicleRiderComponent.WeaponController(vehicle));
            VehicleRangeInputSender.Update(vehicle, VostokVehicleRiderComponent.WeaponController(vehicle));
        }
        else
        {
            VehicleWeaponInputSender.Reset();
            VehicleRangeInputSender.Reset();
        }
    }

    private static readonly Vector2[] CollimatorRing = BuildRing(32);
    private static Vector2[] BuildRing(int segments)
    {
        var ring = new Vector2[segments];
        for (int i = 0; i < segments; i++) ring[i] = new Vector2(MathF.Cos(i * MathF.Tau / segments), MathF.Sin(i * MathF.Tau / segments));
        return ring;
    }

    private static void DrawCollimator(SpriteBatch sb, Vector2 center, float scale)
    {
        Color ink = opticMode == 2 ? new Color(215, 235, 217, 235) : new Color(110, 235, 140, 235);
        float radius = .022f * scale, gap = .004f * scale, span = .034f * scale;
        for (int i = 0; i < CollimatorRing.Length; i++)
            VehicleHudPrimitives.Line(sb, center + CollimatorRing[i] * radius, center + CollimatorRing[(i + 1) % CollimatorRing.Length] * radius, ink, 1.4f);
        VehicleHudPrimitives.Line(sb, center + new Vector2(-span, 0), center + new Vector2(-gap, 0), ink, 1.4f);
        VehicleHudPrimitives.Line(sb, center + new Vector2(gap, 0), center + new Vector2(span, 0), ink, 1.4f);
        VehicleHudPrimitives.Line(sb, center + new Vector2(0, gap), center + new Vector2(0, span), ink, 1.4f);
    }

    private static float SensorQuality(Item vehicle) =>
        vehicle?.GetComponent<VostokVehicleComponent>()?.Sensors is { Spec.Sight: not null } suite ? Math.Clamp((suite.SightHealth - .25f) / .75f, 0f, 1f) : 1f;

    private static void DrawRotorSensor(SpriteBatch batch, Item vehicle, Vector2 centre)
    {
        if (vehicle.GetComponent<VostokVehicleComponent>() is not { Rotor: { } runtime } tracked) return;
        bool ru = VehicleClientSettings.Russian;
        VehicleModuleState modules = tracked.Modules;
        if (VehicleModuleChannel.TryGet(vehicle.ID, out VehicleModuleState remote)) modules = remote;
        float quality = SensorQuality(vehicle);
        Color ink = quality <= 0f ? Color.OrangeRed : thermalEnabled ? Color.White : new Color(145, 235, 170);
        const float gap = 8f, span = 24f;
        if (quality > 0f)
        {
            VehicleHudPrimitives.Line(batch, centre - new Vector2(span, 0f), centre - new Vector2(gap, 0f), ink, 1.5f);
            VehicleHudPrimitives.Line(batch, centre + new Vector2(gap, 0f), centre + new Vector2(span, 0f), ink, 1.5f);
            VehicleHudPrimitives.Line(batch, centre - new Vector2(0f, span), centre - new Vector2(0f, gap), ink, 1.5f);
            VehicleHudPrimitives.Line(batch, centre + new Vector2(0f, gap), centre + new Vector2(0f, span), ink, 1.5f);
        }
        bool changedLanguage = sensorRussian != ru;
        sensorRussian = ru;
        if (changedLanguage || sensorMode != ShaderOpticMode || sensorModeLabel == null)
        {
            sensorMode = ShaderOpticMode;
            sensorModeLabel = sensorMode switch { 1 => "GOES-451  IR WH", 2 => "GOES-451  IR BH", 3 => "GOES-451  LLTV", _ => "GOES-451  TV" };
        }
        GUI.DrawString(batch, new Vector2(30f, 105f), quality <= 0f ? ru ? "ОТКАЗ ОЭС" : "SENSOR FAILURE" : sensorModeLabel,
            ink, font: GUIStyle.SmallFont);
        int tenths = (int)MathF.Round(opticZoomFactor * 10f);
        bool digital = DigitalZoom > 1f;
        if (changedLanguage || sensorZoomTenths != tenths || sensorDigital != digital || sensorZoomLabel == null)
        {
            sensorZoomTenths = tenths; sensorDigital = digital;
            sensorZoomLabel = (tenths / 10f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "x" +
                (digital ? ru ? "  ЦИФР" : "  DIGITAL" : ru ? "  ОПТ" : "  OPTICAL");
        }
        GUI.DrawString(batch, new Vector2(30f, 130f), sensorZoomLabel, ink, font: GUIStyle.SmallFont);
        if (quality > 0f && VehicleFireControlChannel.TryGet(vehicle.ID, out VehicleFireControlSnapshot range))
        {
            int metres = Math.Max(0, (int)range.RangeMetres);
            if (sensorRangeMetres != metres || sensorRangeLabel == null)
            {
                sensorRangeMetres = metres;
                sensorRangeLabel = metres > 0 ? metres.ToString(System.Globalization.CultureInfo.InvariantCulture) + " m" : "LRF ---";
            }
            GUI.DrawString(batch, centre + new Vector2(35f, 24f), sensorRangeLabel, ink, font: GUIStyle.SmallFont);
        }
    }

    private static void DrawThermalSight(SpriteBatch sb, Item vehicle, Vector2 center, float scale, bool repeater)
    {
        Color ink = opticMode == 2 ? new Color(215, 235, 217, 235) : new Color(25, 46, 32, 235);
        float span = .038f * scale, gap = .002f * scale;
        VehicleHudPrimitives.Line(sb, center + new Vector2(-span, 0), center + new Vector2(-gap, 0), ink, 1.4f);
        VehicleHudPrimitives.Line(sb, center + new Vector2(gap, 0), center + new Vector2(span, 0), ink, 1.4f);
        VehicleHudPrimitives.Line(sb, center + new Vector2(0, -span), center + new Vector2(0, -gap), ink, 1.4f);
        VehicleHudPrimitives.Line(sb, center + new Vector2(0, gap), center + new Vector2(0, span), ink, 1.4f);
        for (int i = -3; i <= 3; i++)
        {
            if (i == 0) continue;
            float offset = i * .008f * scale;
            VehicleHudPrimitives.Line(sb, center + new Vector2(offset, -4), center + new Vector2(offset, 4), ink, 1);
            VehicleHudPrimitives.Line(sb, center + new Vector2(-4, offset), center + new Vector2(4, offset), ink, 1);
        }
        bool ru = VehicleClientSettings.Russian;
        Core.VehicleGeometry geometry = Core.VehicleGeometry.For(vehicle);
        string sight = ru ? geometry.NightSightRu : geometry.NightSight;
        GUI.DrawString(sb, center + new Vector2(-span, span + 18), repeater ? sight + (ru ? " • ПОВТОРИТЕЛЬ НАВОДЧИКА" : " • GUNNER REPEATER") : sight,
            ink, font: GUIStyle.SmallFont);
    }

    private static void DrawMachineGunSight(SpriteBatch sb, Item vehicle, Vector2 aim)
    {
        if (vehicle.GetComponent<VostokVehicleComponent>() is not { } tracked) return;
        VehicleTacticalState state = tracked.Tactical;
        bool dry = state.MachineGunRounds <= 0 || state.MachineGunReload > 0;
        Color metal = new(20, 22, 20, 235), post = dry ? new Color(20, 22, 20, 110) : new Color(236, 232, 214, 235);
        const float ring = 22f;
        VehicleHudPrimitives.Ring(sb, aim, ring, metal, 2.2f);
        VehicleHudPrimitives.Line(sb, aim + new Vector2(-ring - 10, 0), aim + new Vector2(-ring, 0), metal, 2.2f);
        VehicleHudPrimitives.Line(sb, aim + new Vector2(ring, 0), aim + new Vector2(ring + 10, 0), metal, 2.2f);
        VehicleHudPrimitives.Line(sb, aim + new Vector2(0, -ring - 10), aim + new Vector2(0, -ring), metal, 2.2f);
        VehicleHudPrimitives.Line(sb, aim + new Vector2(0, 5), aim + new Vector2(0, 14), post, 2f);
        VehicleHudPrimitives.Line(sb, aim + new Vector2(-1.5f, 0), aim + new Vector2(1.5f, 0), post, 3f);
    }

    internal static Texture2D Compose(GraphicsDevice graphics, GameScreen screen, Texture2D sceneTexture)
    {
        if (Cinematics.CinematicClient.BlocksInput || seatIndex < 0 || sceneTexture == null ||
            !TryGetActiveSeat(out Item vehicle, out int role) ||
            !ReferenceEquals(vehicle, activeVehicle) || role != seatIndex)
        {
            RestoreCamera();
            return sceneTexture;
        }

        if (!VehicleCrewScreen.OwnsWorld || !VehicleCrewViews.Sighted(LocalView)) return sceneTexture;
        EnsureEffect(graphics);
        if (effect == null) return sceneTexture;
        if (opticScene == null || opticScene.IsDisposed || opticScene.Width != sceneTexture.Width || opticScene.Height != sceneTexture.Height)
        {
            opticScene?.Dispose();
            opticScene = new RenderTarget2D(graphics, sceneTexture.Width, sceneTexture.Height, false,
                SurfaceFormat.Color, DepthFormat.None);
        }

        BlendState blend = graphics.BlendState;
        SamplerState sampler0 = graphics.SamplerStates[0], sampler1 = graphics.SamplerStates[1];
        DepthStencilState depth = graphics.DepthStencilState;
        RasterizerState rasterizer = graphics.RasterizerState;
        Viewport viewport = graphics.Viewport;
        Rectangle scissor = graphics.ScissorRectangle;
        Texture texture0 = graphics.Textures[0], texture1 = graphics.Textures[1];
        ComposeTargets.Capture(graphics);
        try
        {
            Texture2D heatTexture = thermalEnabled ? VehicleThermalMask.Render(graphics, screen.Cam, vehicle, role == 2 ? 1 : role) : sceneTexture;
            graphics.SetRenderTarget(opticScene);
            graphics.BlendState = BlendState.Opaque;
            graphics.SamplerStates[0] = SamplerState.LinearClamp;
            graphics.SamplerStates[1] = SamplerState.LinearClamp;
            graphics.DepthStencilState = DepthStencilState.None;
            graphics.RasterizerState = RasterizerState.CullNone;

            paramMatrixTransform?.SetValue(Matrix.Identity);
            paramTexture?.SetValue(sceneTexture);
            paramTime?.SetValue((float)Timing.TotalTime);
            paramViewMode?.SetValue(VehicleCrewViews.ShaderMode(LocalView));
            paramThermalMode?.SetValue((float)ShaderOpticMode);
            VehicleModuleState modules = vehicle.GetComponent<VostokVehicleComponent>()?.Modules;
            if (VehicleModuleChannel.TryGet(vehicle.ID, out VehicleModuleState remoteModules)) modules = remoteModules;
            paramSensorQuality?.SetValue(SensorQuality(vehicle));
            paramDigitalZoom?.SetValue(DigitalZoom);
            paramRotorSensor?.SetValue(RotorSensor ? 1f : 0f);
            paramHeatTexture?.SetValue(heatTexture);
            paramOpticStrength?.SetValue(VehicleClientSettings.OpticStrength);
            paramThermalExposure?.SetValue(VehicleThermalMask.Exposure);
            paramSensorTexel?.SetValue(RotorSensor && Sight is { } detector
                ? new Vector2(1f / detector.Width, 1f / detector.Height) : VehicleThermalMask.SensorTexel);
            Vector2 lens = role == 1 ? AimCenter : new Vector2(GameMain.GraphicsWidth * .5f, GameMain.GraphicsHeight * .5f);
            paramOpticCenter?.SetValue(new Vector2(lens.X / Math.Max(1, GameMain.GraphicsWidth), lens.Y / Math.Max(1, GameMain.GraphicsHeight)));
            paramAspectRatio?.SetValue((float)GameMain.GraphicsWidth / Math.Max(1, GameMain.GraphicsHeight));

            effect.CurrentTechnique.Passes[0].Apply();
            GraphicsQuad.Render();
            graphics.Textures[0] = null;
            graphics.Textures[1] = null;
            VehicleProjectileTrails.Draw(graphics, screen.Cam);
        }
        finally
        {
            graphics.Textures[0] = null; graphics.Textures[1] = null;
            ComposeTargets.Restore(graphics);
            graphics.Viewport = viewport;
            graphics.ScissorRectangle = scissor;
            graphics.BlendState = blend;
            graphics.SamplerStates[0] = sampler0; graphics.SamplerStates[1] = sampler1;
            graphics.DepthStencilState = depth; graphics.RasterizerState = rasterizer;
            graphics.Textures[0] = texture0; graphics.Textures[1] = texture1;
        }
        return opticScene;
    }

    internal static void DrawOpticalMarkings(GraphicsDevice graphics)
    {
        if (seatIndex < 1) return;
        if (VehicleHudPrimitives.Initialize(graphics) is { } primitiveFailure) Vostok.Core.ModLog.Error(primitiveFailure);
        EnsureGraphicsDevice(graphics);
        if (opticSpriteBatch == null || opticSpriteBatch.IsDisposed) opticSpriteBatch = new SpriteBatch(graphics);
        opticSpriteBatch.Begin(SpriteSortMode.Deferred, Microsoft.Xna.Framework.Graphics.BlendState.NonPremultiplied, SamplerState.LinearClamp,
            DepthStencilState.None, RasterizerState.CullNone);
        DrawReticleOverlay(opticSpriteBatch);
        opticSpriteBatch.End();
    }

    internal static void DrawReticleOverlay(SpriteBatch spriteBatch)
    {
        if (spriteBatch == null || Screen.Selected != GameMain.GameScreen || GUI.DisableHUD ||
            seatIndex < 1 || !TryGetActiveSeat(out Item vehicle, out int role) ||
            vehicle.ID != vehicleId || role != seatIndex)
        {
            return;
        }
        if (LocalView == VehicleCrewView.RoadCabin) return;

        EnsureSightReticle();
        float screenW = GameMain.GraphicsWidth;
        float screenH = GameMain.GraphicsHeight;

        float scale = MathF.Min(screenW, screenH) * 7.0f;
        Vector2 aimCenter = AimCenter;

        if (LocalView == VehicleCrewView.CommanderExposed)
        {
            if (Core.VehicleGeometry.For(vehicle).Tactical.CommanderGun) DrawMachineGunSight(spriteBatch, vehicle, aimCenter);
        }
        else if (RotorSensor)
        {
            DrawRotorSensor(spriteBatch, vehicle, aimCenter);
        }
        else if (thermalEnabled)
        {
            DrawThermalSight(spriteBatch, vehicle, aimCenter, scale, role == 2);
        }
        else if (LocalView == VehicleCrewView.Cockpit)
        {
            DrawCollimator(spriteBatch, aimCenter, scale);
        }
        else if (role == 1)
        {
            DrawGunnerSightTpdk1(spriteBatch, vehicle, aimCenter, scale);
        }
        else if (role == 2)
        {
            DrawCommanderSightTkn3(spriteBatch, vehicle, aimCenter, scale);
        }
    }

    private static void DrawGunnerSightTpdk1(
        SpriteBatch spriteBatch,
        Item vehicle,
        Vector2 aimCenter,
        float scale)
    {
        byte mode = 1;
        float gunElevation = 0f;
        if (VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState pres))
        {
            mode = pres.WeaponMode;
            gunElevation = Core.VehicleGeometry.For(vehicle).Gun.ElevationFromAim(pres.TurretAim);
        }
        else
        {
            VostokVehicleWeaponComponent weapon = vehicle.GetComponent<VostokVehicleWeaponComponent>();
            if (weapon != null) { mode = weapon.CurrentMode; }
            gunElevation = Plugin.GetLocalGunElevation(vehicle.ID);
        }

        Color primaryColor = thermalEnabled
            ? new Color(135, 255, 155, 230)
            : new Color(235, 188, 74, 225);
        Color secondaryColor = thermalEnabled
            ? new Color(96, 200, 118, 165)
            : new Color(196, 158, 82, 180);

        float ballisticScale = 1f;
        SightLine[] lines = ReticleData.Lines;
        int lineCount = ReticleData.LineCount;
        for (int i = 0; i < lineCount; i++)
        {
            ref readonly SightLine line = ref lines[i];
            float yMul = line.IsMoving ? ballisticScale : 1f;
            Vector2 p1 = new(aimCenter.X + line.X1 * scale, aimCenter.Y + line.Y1 * scale * yMul);
            Vector2 p2 = new(aimCenter.X + line.X2 * scale, aimCenter.Y + line.Y2 * scale * yMul);
            VehicleHudPrimitives.Line(spriteBatch, p1, p2, line.IsMoving ? secondaryColor : primaryColor, width: 1.5f);
        }

        SightCircle[] circles = ReticleData.Circles;
        int circleCount = ReticleData.CircleCount;
        for (int i = 0; i < circleCount; i++)
        {
            ref readonly SightCircle circle = ref circles[i];
            Vector2 center = new(aimCenter.X + circle.PosX * scale, aimCenter.Y + circle.PosY * scale);
            float radius = circle.Diameter * scale * 0.5f;
            DrawArc(spriteBatch, center, radius, circle.SegmentMin, circle.SegmentMax,
                circle.IsMoving ? secondaryColor : primaryColor, MathF.Max(1f, circle.Size));
        }

        for (int i = 0; i < RangeLabels.Length; i++)
        {
            float dropY = (0.010f + i * 0.008f) * scale * ballisticScale;
            GUI.DrawString(spriteBatch, new Vector2(aimCenter.X - 30f, aimCenter.Y + dropY - 7f),
                RangeLabels[i], secondaryColor, font: GUIStyle.SmallFont, forceUpperCase: ForceUpperCase.No);
        }

        GUI.DrawString(spriteBatch,
            new Vector2(aimCenter.X + 0.043f * scale, aimCenter.Y + 0.028f * scale - 8f),
            StadiaBaseLabel, secondaryColor, font: GUIStyle.SmallFont, forceUpperCase: ForceUpperCase.No);

        if (vehicle.body != null && Screen.Selected?.Cam is { } cam)
        {
            float dir = vehicle.body.Dir < 0f ? -1f : 1f;
            Vector2 pivot = Core.VehicleGeometry.For(vehicle).Gun.WorldMountPivot(vehicle);
            Vector2 barrelDir = Core.VehicleGeometry.For(vehicle).Gun.BarrelDirection(vehicle, gunElevation);
            Vector2 targetWorld = ScreenToWorld(cam, aimCenter);
            float dist = Math.Clamp(Vector2.Distance(pivot, targetWorld), 450f, 4500f);
            Vector2 boreWorld = pivot + barrelDir * dist;
            Vector2 boreScreen = cam.WorldToScreen(boreWorld);
            Color boreColor = new(96, 236, 132, 210);
            DrawArc(spriteBatch, boreScreen, 7f, 0f, 360f, boreColor, 1.5f);
            VehicleHudPrimitives.Line(spriteBatch, new Vector2(boreScreen.X - 12f, boreScreen.Y), new Vector2(boreScreen.X - 4f, boreScreen.Y), boreColor, width: 1.4f);
            VehicleHudPrimitives.Line(spriteBatch, new Vector2(boreScreen.X + 4f, boreScreen.Y), new Vector2(boreScreen.X + 12f, boreScreen.Y), boreColor, width: 1.4f);
            if (VehicleFireControlChannel.TryGet(vehicle.ID, out VehicleFireControlSnapshot control))
            {
                int tenths = (int)MathF.Round(control.RangeMetres / VehicleWorldScale.Range * 10);
                LanguageIdentifier current = GameSettings.CurrentConfig.Language;
                if (tenths != cachedRangeTenths || control.Status != cachedRangeStatus || current != rangeLanguage)
                {
                    cachedRangeTenths = tenths; cachedRangeStatus = control.Status; rangeLanguage = current;
                    string key = "bov.optics.range." + control.Status.ToString().ToLowerInvariant();
                    LocalizedString localized = TextManager.Get(key);
                    string label = localized.Loaded ? localized.Value : control.Status.ToString();
                    rangeLabel = control.RangeMetres > 0 ? label + " " + (control.RangeMetres / VehicleWorldScale.Range).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " m" : label;
                }
                Color rangeColor = control.HasSolution ? boreColor : secondaryColor;
                VehicleHudLabel.Anchored(spriteBatch, aimCenter, new Vector2(32, 38), rangeLabel, rangeColor, padding: 0);
                if (control.HasSolution)
                {
                    Vector2 solutionDirection = Core.VehicleGeometry.For(vehicle).Gun.BarrelDirection(vehicle, control.Elevation);
                    Vector2 solutionScreen = cam.WorldToScreen(pivot + solutionDirection * MathF.Max(450, control.RangeMetres * 100));
                    VehicleHudPrimitives.Line(spriteBatch, solutionScreen + new Vector2(-5, -5), solutionScreen + new Vector2(5, 5), rangeColor, 1.4f);
                    VehicleHudPrimitives.Line(spriteBatch, solutionScreen + new Vector2(-5, 5), solutionScreen + new Vector2(5, -5), rangeColor, 1.4f);
                }
            }
        }

        double ricochetElapsed = Timing.TotalTime - lastRicochetTime;
        if (ricochetElapsed < 2.5 && (lastRicochetVehicleId == 0 || lastRicochetVehicleId == vehicle.ID))
        {
            float flash = MathF.Sin((float)ricochetElapsed * 14f) * 0.5f + 0.5f;
            float alpha = (float)Math.Clamp((2.5 - ricochetElapsed) / 0.5, 0.0, 1.0);
            Color alertColor = Color.Lerp(new Color(255, 70, 40), new Color(255, 230, 80), flash) * alpha;

            LocalizedString loc = TextManager.Get("bov.optics.ricochet");
            string text = loc.Loaded ? loc.Value : "РИКОШЕТ";

            Vector2 textSize = GUIStyle.SubHeadingFont.MeasureString(text);
            Vector2 textPos = new(aimCenter.X - textSize.X * 0.5f, aimCenter.Y + 0.048f * scale);
            Rectangle bgRect = new((int)(textPos.X - 10), (int)(textPos.Y - 4), (int)(textSize.X + 20), (int)(textSize.Y + 8));

            GUI.DrawRectangle(spriteBatch, bgRect, new Color(0, 0, 0, (int)(180 * alpha)), isFilled: true);
            GUI.DrawRectangle(spriteBatch, bgRect, alertColor * 0.8f, isFilled: false);
            GUI.DrawString(spriteBatch, textPos, text, alertColor, font: GUIStyle.SubHeadingFont, forceUpperCase: ForceUpperCase.Yes);
        }
    }

    private static void DrawCommanderSightTkn3(
        SpriteBatch spriteBatch,
        Item vehicle,
        Vector2 aimCenter,
        float scale)
    {
        Color color = thermalEnabled
            ? new Color(145, 248, 165, 210)
            : new Color(224, 182, 88, 210);

        float span = 0.036f * scale;
        float gap = 0.0045f * scale;
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(aimCenter.X - span, aimCenter.Y),
            new Vector2(aimCenter.X - gap, aimCenter.Y), color, width: 1.5f);
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(aimCenter.X + gap, aimCenter.Y),
            new Vector2(aimCenter.X + span, aimCenter.Y), color, width: 1.5f);
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(aimCenter.X, aimCenter.Y + gap),
            new Vector2(aimCenter.X, aimCenter.Y + span * 0.85f), color, width: 1.5f);

        for (int mil = 1; mil <= 6; mil++)
        {
            float dx = mil * 0.0055f * scale;
            float tick = (mil & 1) == 0 ? 6f : 3.5f;
            VehicleHudPrimitives.Line(spriteBatch, new Vector2(aimCenter.X - dx, aimCenter.Y - tick),
                new Vector2(aimCenter.X - dx, aimCenter.Y + tick), color, width: 1.2f);
            VehicleHudPrimitives.Line(spriteBatch, new Vector2(aimCenter.X + dx, aimCenter.Y - tick),
                new Vector2(aimCenter.X + dx, aimCenter.Y + tick), color, width: 1.2f);
        }

        float t = (float)Timing.TotalTime;
        float speed = vehicle?.body != null ? vehicle.body.LinearVelocity.Length() : 0f;
        float speedNorm = Math.Clamp(speed * 0.15f, 0f, 1f);
        float swayX = MathF.Sin(t * 1.45f) * (3.4f + speedNorm * 4.5f)
            + MathF.Sin(t * 5.8f) * (1.2f + speedNorm * 3.2f)
            + bodycamRecoilImpulse * MathF.Sin(recoilPhase * 38f) * 22f;
        float swayY = MathF.Cos(t * 1.18f) * (2.8f + speedNorm * 3.8f)
            + MathF.Cos(t * 4.9f) * (1.0f + speedNorm * 2.8f)
            + bodycamRecoilImpulse * MathF.Cos(recoilPhase * 32f) * 19f;

        float vW = GameMain.GraphicsWidth;
        float vH = GameMain.GraphicsHeight;
        Color frameColor = new(215, 225, 215, 115);
        float marginX = 34f + swayX;
        float marginR = vW - 34f + swayX;
        float marginTop = 26f + swayY;
        float marginBot = vH - 26f + swayY;
        float cornerLen = 28f;

        VehicleHudPrimitives.Line(spriteBatch, new Vector2(marginX, marginTop), new Vector2(marginX + cornerLen, marginTop), frameColor, width: 1.8f);
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(marginX, marginTop), new Vector2(marginX, marginTop + cornerLen), frameColor, width: 1.8f);
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(marginR - cornerLen, marginTop), new Vector2(marginR, marginTop), frameColor, width: 1.8f);
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(marginR, marginTop), new Vector2(marginR, marginTop + cornerLen), frameColor, width: 1.8f);
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(marginX, marginBot), new Vector2(marginX + cornerLen, marginBot), frameColor, width: 1.8f);
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(marginX, marginBot - cornerLen), new Vector2(marginX, marginBot), frameColor, width: 1.8f);
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(marginR - cornerLen, marginBot), new Vector2(marginR, marginBot), frameColor, width: 1.8f);
        VehicleHudPrimitives.Line(spriteBatch, new Vector2(marginR, marginBot - cornerLen), new Vector2(marginR, marginBot), frameColor, width: 1.8f);

        GUI.DrawString(spriteBatch,
            new Vector2(48f + swayX, vH - 48f + swayY),
            thermalEnabled ? ThermalLabel : DayLabel,
            new Color(205, 215, 205, 195),
            font: GUIStyle.SmallFont, forceUpperCase: ForceUpperCase.No);

        if (vehicle != null)
        {
            int depth = Math.Max(0, (int)(vehicle.WorldPosition.Y * -0.01f));
            if (depth != cachedDepthMeters)
            {
                cachedDepthMeters = depth;
                cachedDepthLabel = $"DEPTH {depth:000}M";
            }
            GUI.DrawString(spriteBatch,
                new Vector2(vW - 134f + swayX, vH - 48f + swayY),
                cachedDepthLabel,
                new Color(205, 215, 205, 195),
                font: GUIStyle.SmallFont, forceUpperCase: ForceUpperCase.No);
        }
    }

    private static void DrawArc(
        SpriteBatch spriteBatch,
        Vector2 center,
        float radius,
        float startDeg,
        float endDeg,
        Color color,
        float thickness)
    {
        if (radius <= 0.5f || endDeg <= startDeg) { return; }
        float spanDeg = MathF.Min(360f, endDeg - startDeg);
        if (spanDeg >= 359.9f)
        {
            VehicleHudPrimitives.Ring(spriteBatch, center, radius, color, thickness);
            return;
        }
        int segments = Math.Clamp((int)MathF.Ceiling(radius * MathHelper.ToRadians(spanDeg) / 3f), 8, 160);
        float stepRad = MathHelper.ToRadians(spanDeg / segments);
        float angle = MathHelper.ToRadians(startDeg - 90f);
        Vector2 prev = new(center.X + MathF.Cos(angle) * radius, center.Y + MathF.Sin(angle) * radius);
        for (int i = 1; i <= segments; i++)
        {
            angle += stepRad;
            Vector2 next = new(center.X + MathF.Cos(angle) * radius, center.Y + MathF.Sin(angle) * radius);
            VehicleHudPrimitives.Line(spriteBatch, prev, next, color, width: thickness);
            prev = next;
        }
    }

    private static void ReleaseGraphics()
    {
        effect?.Dispose();
        effect = null;
        opticSpriteBatch?.Dispose(); opticSpriteBatch = null;
        opticScene?.Dispose(); opticScene = null;
        effectAttempted = false;
        paramMatrixTransform = null;
        paramTexture = null;
        paramTime = null;
        paramViewMode = null;
        paramThermalMode = null;
        paramAspectRatio = null;
        paramHeatTexture = null; paramThermalExposure = paramSensorTexel = null;
        paramOpticStrength = null;
        paramSensorQuality = paramDigitalZoom = paramRotorSensor = null;
        VehicleThermalMask.ReleaseGraphics();
        paramOpticCenter = null;
        opticDevice = null;
    }

    internal static void Dispose()
    {
        ResetRound();
        ReleaseGraphics();
        VehicleThermalMask.ResetRound();
        modDirectory = null;
        reticleLoaded = false;
    }

    private static void EnsureGraphicsDevice(GraphicsDevice graphics)
    {
        if (ReferenceEquals(opticDevice, graphics) && effect?.IsDisposed != true) return;
        ReleaseGraphics();
        opticDevice = graphics;
    }

    private static VehicleCrewView ViewFor(Item vehicle, int role) => vehicle.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled != null
        ? VehicleCrewView.RoadCabin : VehicleCrewViews.For(Core.VehicleGeometry.For(vehicle).IsRotorcraft, role,
            VostokVehicleRiderComponent.Exposed(Character.Controlled), opticMode);

    internal static VehicleCrewView LocalView => seatIndex < 0 || activeVehicle == null ? VehicleCrewView.None : ViewFor(activeVehicle, seatIndex);

    private static float Stabilization(VehicleCrewView view) => view switch
    {
        VehicleCrewView.Driver => .55f,
        VehicleCrewView.GunnerSight => .30f,
        VehicleCrewView.Cockpit => 0f,
        VehicleCrewView.RoadCabin => .35f,
        _ => .35f
    };

    private static float TargetZoom(VehicleCrewView view) => view switch
    {
        VehicleCrewView.Driver => 0.88f,
        VehicleCrewView.GunnerSight => 0.76f,
        VehicleCrewView.CommanderExposed => 0.8f,
        VehicleCrewView.Cockpit => 0.5f,
        VehicleCrewView.RoadCabin => .75f,
        _ => 0.68f
    };

    private static float SightReach(VehicleCrewView view, float magnification) =>
        view is VehicleCrewView.GunnerSight or VehicleCrewView.CommanderSight ? 1f + (magnification - 1f) * .5f : 1f;

    private static float PanRangeX(VehicleCrewView view) => view switch
    {
        VehicleCrewView.Driver => 1600f,
        VehicleCrewView.GunnerSight => 3600f,
        VehicleCrewView.CommanderExposed => 1500f,
        VehicleCrewView.Cockpit => 2600f,
        VehicleCrewView.RoadCabin => 900f,
        _ => 1900f
    };

    private static float PanRangeY(VehicleCrewView view) => view switch
    {
        VehicleCrewView.Driver => 650f,
        VehicleCrewView.GunnerSight => 950f,
        VehicleCrewView.CommanderExposed => 600f,
        VehicleCrewView.Cockpit => 1500f,
        VehicleCrewView.RoadCabin => 420f,
        _ => 800f
    };

    private static void RestoreCamera()
    {
        if (!cameraStateSaved) { return; }
        if (opticCamera != null)
        {
            opticCamera.DefaultZoom = previousDefaultZoom;
            opticCamera.MoveSmoothness = previousMoveSmoothness;
            opticCamera.OffsetAmount = previousOffsetAmount;
            opticCamera.Zoom = previousZoom;
            opticCamera.Rotation = previousRotation;
            opticCamera.Freeze = previousFreeze;
        }
        if (ReferenceEquals(LightManager.ViewTarget, opticLightTarget))
        {
            LightManager.ViewTarget = ReferenceEquals(cameraOwner, Character.Controlled) &&
                previousLightTarget is { Removed: false } && !ReferenceEquals(previousLightTarget, cameraVehicle)
                ? previousLightTarget : Character.Controlled;
        }
        opticLightTarget = null;
        opticCamera = null;
        cameraOwner = null;
        cameraVehicle = null;
        previousLightTarget = null;
        cameraStateSaved = false; RideCamera.Reset();
    }

    private static void EnsureSightReticle()
    {
        if (reticleLoaded) { return; }
        reticleLoaded = true;
        if (string.IsNullOrEmpty(modDirectory))
        {
            SightReticleBlkParser.PopulateDefaultTpdk1(ReticleData);
            return;
        }
        string blkPath = Path.Combine(modDirectory, "Sights", "t72_tpdk1.blk");
        if (!File.Exists(blkPath))
        {
            SightReticleBlkParser.PopulateDefaultTpdk1(ReticleData);
            return;
        }
        try
        {
            string content = File.ReadAllText(blkPath);
            if (!SightReticleBlkParser.Parse(content.AsSpan(), ReticleData))
            {
                SightReticleBlkParser.PopulateDefaultTpdk1(ReticleData);
            }
        }
        catch
        {
            SightReticleBlkParser.PopulateDefaultTpdk1(ReticleData);
        }
    }

    private static void EnsureEffect(GraphicsDevice graphics)
    {
        EnsureGraphicsDevice(graphics);
        if (effectAttempted || string.IsNullOrEmpty(modDirectory)) { return; }
        effectAttempted = true;
        string fileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "vehicle_optic_dx11.mgfxo"
            : "vehicle_optic_opengl.mgfxo";
        string path = Path.Combine(modDirectory, "Shaders", fileName);
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length > 6 && BitConverter.ToInt32(bytes, 0) == 0x5846474D && bytes[4] == 8)
            {
                effect = new Effect(graphics, bytes);
                paramMatrixTransform = effect.Parameters["MatrixTransform"];
                paramTexture = effect.Parameters["xTexture"];
                paramTime = effect.Parameters["time"];
                paramViewMode = effect.Parameters["viewMode"];
                paramThermalMode = effect.Parameters["thermalMode"];
                paramAspectRatio = effect.Parameters["aspectRatio"];
                paramHeatTexture = effect.Parameters["xHeatTexture"];
                paramOpticStrength = effect.Parameters["opticStrength"];
                paramThermalExposure = effect.Parameters["thermalExposure"];
                paramSensorTexel = effect.Parameters["sensorTexel"];
                paramOpticCenter = effect.Parameters["opticCenter"];
                paramSensorQuality = effect.Parameters["sensorQuality"];
                paramDigitalZoom = effect.Parameters["digitalZoom"];
                paramRotorSensor = effect.Parameters["rotorSensor"];
                if (paramHeatTexture == null || paramOpticStrength == null || paramThermalExposure == null || paramSensorTexel == null || paramOpticCenter == null || paramSensorQuality == null || paramDigitalZoom == null || paramRotorSensor == null)
                    throw new InvalidDataException("Optic shader is missing the temperature field or reticle center");
            }
            else throw new InvalidDataException("Unsupported MGFX shader header: " + fileName);
        }
        catch (Exception error)
        {
            effect?.Dispose();
            effect = null;
            paramMatrixTransform = null;
            paramTexture = null;
            paramTime = null;
            paramViewMode = null;
            paramThermalMode = null;
            paramAspectRatio = null;
            paramHeatTexture = null; paramThermalExposure = paramSensorTexel = null;
            paramOpticStrength = paramOpticCenter = null;
            paramSensorQuality = paramDigitalZoom = paramRotorSensor = null;
            Vostok.Core.ModLog.Error("BOV: optic shader could not be loaded; retry on plugin reload. " + error.Message);
        }
    }

    private static bool TryResolveSeat(Character character, out Item vehicle, out int role)
    {
        vehicle = null;
        role = -1;
        if (character is not { IsDead: false, Removed: false }) { return false; }
        if (VostokVehicleRiderComponent.TryGetSeat(character, out vehicle, out role))
        {
            return true;
        }
        if (activeVehicle is { Removed: false } current && current.body is { Enabled: true })
        {
            for (int seat = 0; seat < Core.VehicleGeometry.For(current).SeatCount; seat++)
            {
                if (!ReferenceEquals(VostokVehicleRiderComponent.Occupant(current, seat), character)) { continue; }
                vehicle = current;
                role = seat;
                return true;
            }
        }
        for (int i = 0, count = Plugin.VehicleSlotCount; i < count; i++)
        {
            Item candidate = Plugin.VehicleAt(i);
            if (candidate == null || candidate.Removed || !candidate.HasTag(Plugin.VehicleTagId) ||
                candidate.body is not { Enabled: true })
            {
                continue;
            }

            for (int seat = 0; seat < Core.VehicleGeometry.For(candidate).SeatCount; seat++)
            {
                if (!ReferenceEquals(VostokVehicleRiderComponent.Occupant(candidate, seat), character)) { continue; }
                vehicle = candidate;
                role = seat;
                return true;
            }
        }
        return false;
    }

    private static bool TryGetActiveSeat(out Item vehicle, out int role)
    {
        vehicle = null;
        role = -1;
        if (Character.Controlled is not { IsDead: false, Removed: false } character) return false;
        if (!TryResolveSeat(character, out Item seated, out int seat) ||
            seated is not { Removed: false, Condition: > 0f, body: { Enabled: true } }) return false;
        vehicle = seated;
        role = seat;
        return true;
    }
}
