using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
#if CLIENT
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace Vostok.Vehicles;

public sealed partial class VostokVehicleVisualComponent : ItemComponent
#if CLIENT
    , IDrawableComponent
#endif
{
    public VostokVehicleVisualComponent(Item item, ContentXElement element) : base(item, element)
    {
        name = "VehicleVisualComponent";
#if CLIENT
        string root = VehicleModelCatalog.PackageRoot(element.ContentPackage.Dir);
        TrackedVisualAssets.Initialize(item, root);
        Effects.VehicleFx.Initialize(root);
        if (GameMain.Instance?.GraphicsDevice is { } graphics) VehicleDamageVisual.Initialize(graphics);
        VehicleEngineAudio.Initialize(item, root);
        VehicleImpactAudio.Initialize(root);
        VehicleBulletAudio.Initialize(root);
        VehicleShellVoices.Initialize(root);
        VehicleAuxiliaryAudio.Initialize();
        VehicleCrewBarks.Initialize(root);
        VehicleOptics.Initialize(root);
        VehicleCrewHud.Initialize(root);
        IsActive = true;
#endif
    }

#if CLIENT
    private static readonly VehicleSpec FallbackTankSpec = VehicleSpec.Tank;
    internal bool Removed { get; private set; }
    private TrackVisualMotion motion;
    internal ref readonly TrackVisualMotion MeshMotion => ref motion;
    internal WheelSnowVisuals WheelSnow { get; private set; }
    private float bodySnowCoverage, bodySnowWind, bodySnowMelt, bodySnowCrust;
    private bool bodySnowInitialized;
    private TruckSnowCoat truckCoat;
    internal float TruckRime => truckCoat.Rime;
    internal Vector4 BodySnow => truckCoat.Ready ? truckCoat.Material : new(bodySnowCoverage, bodySnowWind, bodySnowMelt, bodySnowCrust);
    private VehicleEngineAudio engineAudio;
    private RotorcraftAudio rotorAudio;
    private float cinematicGain = 1f;
    private double cinematicGainUntil;
    internal float CinematicGain
    {
        get => Timing.TotalTime <= cinematicGainUntil ? cinematicGain : 1f;
        set { cinematicGain = value; cinematicGainUntil = Timing.TotalTime + .5; }
    }
    private VehicleMechanismAudio mechanismAudio;
    private VehicleHatchAudio hatchAudio;
    private VehicleEffectController effects;
    private VehicleDamageVisual damageVisual;

    private VehicleTurretInputSender turretInputSender;
    private VostokVehicleComponent vehicleComponent;
    private Controller controller;
    private Controller gunnerController;
    private Controller commanderController;
    public Vector2 DrawSize => new Vector2(VehicleMeshRenderer.DrawRadius(item) * item.Scale * 2);

    internal void StopPresentation() { engineAudio.Stop(); mechanismAudio.Stop(); rotorAudio.Stop(); }

    public override void Update(float deltaTime, Camera cam)
    {
        if (Screen.Selected is not GameScreen || GameMain.GameSession?.GameMode?.Paused == true)
        { engineAudio.Stop(); rotorAudio.Stop(); return; }
        vehicleComponent ??= item.GetComponent<VostokVehicleComponent>();
        controller ??= VostokVehicleRiderComponent.ControllerForSeat(item, 0);
        gunnerController ??= VostokVehicleRiderComponent.ControllerForSeat(item, 1);
        commanderController ??= VostokVehicleRiderComponent.ControllerForSeat(item, 2);
        turretInputSender.Update(item, VostokVehicleRiderComponent.ControllerForSeat(item, VostokVehicleRiderComponent.WeaponStation(item)), deltaTime);
        ref readonly VehicleSpec spec = ref (vehicleComponent != null ? ref vehicleComponent.Spec : ref FallbackTankSpec);
        motion.Update(item, in spec, controller, gunnerController, deltaTime);
        if (spec.Wheeled != null) { WheelSnow ??= new WheelSnowVisuals(); WheelSnow.Update(item, in motion, in spec, deltaTime); }
        UpdateBodySnow(item, deltaTime);
        if (vehicleComponent?.Rotor is { } rotor)
        {
            VehicleModuleState modules = GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote) ? remote : vehicleComponent.Modules;
            rotorAudio.Update(item, rotor, modules, deltaTime, CinematicGain);
        }
        else
        {
            bool anyCrewOccupied = controller?.User != null || gunnerController?.User != null || commanderController?.User != null;
            engineAudio.Update(item, in motion, anyCrewOccupied, deltaTime);
            mechanismAudio.Update(item, vehicleComponent, in motion);
        }
        hatchAudio.Update(item);
        effects.Update(item, in motion, deltaTime);
    }

    private void UpdateBodySnow(Item item, float deltaTime)
    {
        if (!(deltaTime > 0f) || !float.IsFinite(deltaTime) || !Vostok.Weather.WeatherService.Active) return;
        float dt = MathF.Min(deltaTime, .1f);
        float exposure = Vostok.Weather.WeatherService.SkyAt(item.WorldPosition);
        var meteo = Physics.VehicleFireSupport.Air;
        var ws = Vostok.Weather.WeatherService.Current;
        if (item.Prefab.Identifier == "bovc4310")
        {
            Vector2 velocity = item.body?.LinearVelocity ?? Vector2.Zero;
            truckCoat.Update(dt, velocity.Length(), (meteo.Wind.X - velocity.X) * (item.body?.Dir ?? 1f),
                exposure, ws.Snowfall, ws.Drifting, ws.Frost, meteo.TemperatureC, ws.Humidity);
            return;
        }
        float rotorRatio = vehicleComponent?.Rotor is { } rotor ? Math.Clamp(rotor.State.Power.RotorSpeed / MathF.Max(1f, rotor.Spec.Rotor.NominalSpeed), 0f, 1.3f) : 0f;
        float rotorWash = MathF.Max(0f, rotorRatio - .28f);
        if (!bodySnowInitialized)
        {
            bodySnowInitialized = true;
            bool activeAircraft = vehicleComponent?.Rotor is { } initRotor && (rotorRatio > .32f || initRotor.Cinematic.Active);
            if (!activeAircraft && meteo.TemperatureC <= 1.5f && exposure > .15f)
            {
                bodySnowCoverage = Math.Clamp(exposure * (.22f + .32f * MathF.Max(ws.Snowfall, ws.Frost)), 0f, .56f);
                bodySnowCrust = Math.Clamp(bodySnowCoverage * (.48f + .36f * ws.Frost), 0f, 1f);
            }
        }
        float precip = Math.Clamp(ws.Snowfall + ws.Drifting * .45f, 0f, 1.5f) * exposure * MathF.Max(0f, 1f - rotorWash * 1.45f);
        if (meteo.TemperatureC <= 1.0f && precip > .01f)
        {
            bodySnowCoverage = MathF.Min(.76f, bodySnowCoverage + precip * .038f * dt * MathF.Max(0f, .76f - bodySnowCoverage));
            bodySnowCrust = MathF.Min(1f, bodySnowCrust + (ws.Frost * .025f + MathF.Abs(ws.Wind.X) * .004f) * dt);
        }
        if (meteo.TemperatureC > 1.0f)
        {
            float warmRate = Math.Clamp((meteo.TemperatureC - 1.0f) * .045f, 0f, 1f);
            bodySnowMelt = MathHelper.Lerp(bodySnowMelt, warmRate, 1f - MathF.Exp(-dt * 1.5f));
            bodySnowCoverage = MathF.Max(0f, bodySnowCoverage - (meteo.TemperatureC - 1.0f) * .018f * dt);
        }
        else
        {
            bodySnowMelt = MathF.Max(0f, bodySnowMelt - dt * .15f);
            if (exposure < .08f) bodySnowCoverage = MathF.Max(0f, bodySnowCoverage - .004f * dt);
        }
        float speed = item.body != null ? item.body.LinearVelocity.Length() : 0f;
        float shedRate = MathF.Max(0f, speed - 3.0f) * .018f + rotorWash * rotorWash * .64f;
        if (shedRate > 0f) bodySnowCoverage = MathF.Max(0f, bodySnowCoverage - shedRate * dt);
        float relWind = item.body != null ? ((meteo.Wind.X - item.body.LinearVelocity.X) * item.body.Dir) / 14f : 0f;
        bodySnowWind = MathHelper.Lerp(bodySnowWind, Math.Clamp(relWind, -1f, 1f), 1f - MathF.Exp(-dt * 2f));
        bodySnowCrust = Math.Clamp(MathF.Min(bodySnowCrust, bodySnowCoverage * 1.15f), 0f, 1f);
    }

    public override void UpdateBroken(float deltaTime, Camera cam)
    {
        engineAudio.Stop();
        mechanismAudio.Stop();
        if (item.Prefab.Identifier == "bovc4310" && Screen.Selected is GameScreen &&
            GameMain.GameSession?.GameMode?.Paused != true)
            effects.UpdateWreck(item, deltaTime);
        if (vehicleComponent?.Rotor is { } rotor && Screen.Selected is GameScreen && GameMain.GameSession?.GameMode?.Paused != true)
        {
            VehicleModuleState modules = GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote) ? remote : vehicleComponent.Modules;
            rotorAudio.Update(item, rotor, modules, deltaTime, CinematicGain);
        }
        else rotorAudio.Stop();
    }

    public void Draw(SpriteBatch spriteBatch, bool editing, float itemDepth = -1f, Color? overrideColor = null)
    {
        if (item.Removed || item.body is not { Enabled: true }) { return; }
        vehicleComponent ??= item.GetComponent<VostokVehicleComponent>();
        controller ??= VostokVehicleRiderComponent.ControllerForSeat(item, 0);
        ref readonly VehicleSpec spec = ref (vehicleComponent != null ? ref vehicleComponent.Spec : ref FallbackTankSpec);
        if (!spec.Geometry.IsRotorcraft) motion.RefreshContactPose(item, in spec, controller);
        TrackedVisualAssets.Draw(spriteBatch, item, in motion, itemDepth, overrideColor ?? Color.White);
        if (!editing) VehicleTacticalVisuals.Draw(spriteBatch, item, itemDepth < 0 ? item.GetDrawDepth() : itemDepth);
        // The truck has no mesh-space damage decal path. Do not stamp sprites on its hull.
        if (!editing && item.Prefab.Identifier != "bovc4310")
            damageVisual.Draw(spriteBatch, item, itemDepth < 0 ? item.GetDrawDepth() : itemDepth);
#if SNOW_RD
        if (!editing) Physics.WheeledDiagnostics.Draw(spriteBatch, item);
#endif
    }

    internal void DrawHeatMask(SpriteBatch spriteBatch, float engineTemperature, float barrelTemperature)
        => TrackedVisualAssets.DrawHeatMask(spriteBatch, item, in motion, engineTemperature, barrelTemperature);

    protected override void RemoveComponentSpecific()
    {
        Removed = true;
        WheelSnow?.Dispose();
        WheelSnow = null;
        engineAudio.Stop();
        rotorAudio.Stop();
        mechanismAudio.Stop();
        base.RemoveComponentSpecific();
    }
#endif
}
