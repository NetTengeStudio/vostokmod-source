using System;
using Barotrauma;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Core;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleThermalMask
{
    private static readonly OwnerStateStore<Character, CharacterHeatState> characterHeat = new();
    private static readonly OwnerStateStore<Character, byte> visibleCharacters = new();
    private static RenderTarget2D target;
    private static SpriteBatch batch;
    private static VehicleWorldClearance visibility;
    private static Item observer;
    private static double nextCleanup;
    private static bool rendered, collectVisible;
    private static float observedWarmest = 40f;
    private static float exposureLow = VehicleThermalSensor.Radiance(6f), exposureHigh = VehicleThermalSensor.Radiance(40f);
    internal static Vector2 Exposure => new(exposureLow, 1f / MathF.Max(.04f, exposureHigh - exposureLow));
    internal static Vector2 SensorTexel => target == null ? new(1f / 640f, 1f / 360f) : new(1f / target.Width, 1f / target.Height);

    internal static Color HeatColor(float temperatureC, float emissivity = .95f)
    {
        float normalized = VehicleThermalSensor.Radiance(temperatureC, emissivity);
        return new Color(normalized, normalized, normalized, 1f);
    }

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Draw),
            [typeof(double), typeof(GraphicsDevice), typeof(SpriteBatch)]),
            prefix: new HarmonyMethod(typeof(VehicleThermalMask), nameof(BeginVisibilityPass)));
        harmony.Patch(AccessTools.Method(typeof(Character), nameof(Character.DoVisibilityCheck), [typeof(Camera)]),
            postfix: new HarmonyMethod(typeof(VehicleThermalMask), nameof(ObserveVisibility)));
        harmony.Patch(AccessTools.Method(typeof(Character), nameof(Character.Remove), Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(VehicleThermalMask), nameof(RemoveCharacter)));
    }

    private static void BeginVisibilityPass() => collectVisible = VehicleOptics.ThermalEnabled;

    private static void ObserveVisibility(Character __instance)
    {
        if (collectVisible) RecordVisibility(__instance);
    }

    private static void RecordVisibility(Character character)
    {
        if (character.Removed || !character.IsVisible) { RemoveVisible(character); return; }
        visibleCharacters.GetOrAdd(character) = 0;
    }

    private static void RemoveVisible(Character character)
    {
        int index = visibleCharacters.Index(character);
        if (index >= 0) visibleCharacters.RemoveAt(index);
    }

    private static void RemoveCharacter(Character __instance)
    {
        RemoveVisible(__instance);
        int index = characterHeat.Index(__instance);
        if (index >= 0) characterHeat.RemoveAt(index);
    }

    internal static void Update(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0) return;
        if (Timing.TotalTime >= nextCleanup)
        {
            nextCleanup = Timing.TotalTime + 1;
            for (int i = characterHeat.Count - 1; i >= 0; i--) if (characterHeat.OwnerAt(i).Removed) characterHeat.RemoveAt(i);
            if (observer?.Removed == true) { observer = null; visibility = null; }
        }
        for (int i = 0; i < characterHeat.Count; i++)
        {
            Character character = characterHeat.OwnerAt(i);
            if (character.Removed) continue;
            ref CharacterHeatState heat = ref characterHeat.At(i);
            heat.Advance(character.IsHuman, character.IsDead, character.InWater, dt);
        }
        if (!rendered) return;
        rendered = false;
        float adaptation = 1f - MathF.Exp(-MathF.Min(dt, .1f) * .7f);
        exposureHigh += (VehicleThermalSensor.Radiance(observedWarmest) - exposureHigh) * adaptation;
    }

    internal static void EnsureResources(GraphicsDevice graphics, int width, int height)
    {
        if (target == null || target.IsDisposed || !ReferenceEquals(target.GraphicsDevice, graphics) || target.Width != width || target.Height != height)
        {
            target?.Dispose();
            target = new RenderTarget2D(graphics, width, height, false, SurfaceFormat.Color, DepthFormat.None);
        }
        if (batch == null || batch.IsDisposed || !ReferenceEquals(batch.GraphicsDevice, graphics))
        { batch?.Dispose(); batch = new SpriteBatch(graphics); }
    }

    internal static Texture2D Render(GraphicsDevice graphics, Camera camera, Item viewer, int role)
    {
        VostokVehicleComponent viewerVehicle = viewer.GetComponent<VostokVehicleComponent>();
        Combat.SightSpec sight = role == VostokVehicleRiderComponent.WeaponStation(viewer) ? viewerVehicle?.Sensors.Spec.Sight : null;
        int width = sight?.Width ?? 640, height = sight?.Height ?? Math.Clamp((int)(640f * GameMain.GraphicsHeight / Math.Max(1, GameMain.GraphicsWidth)), 240, 512);
        EnsureResources(graphics, width, height);
        rendered = true; observedWarmest = 40f;
        if (observer != viewer)
        { observer = viewer; visibility = new VehicleWorldClearance(null, viewer); }
        Vector2 origin = sight == null ? VostokVehicleRiderComponent.OpticWorldPosition(viewer, role) : VehicleSensorFrames.Display(viewer, viewerVehicle, sight.Mount, viewerVehicle.Sensors.Spec.SightMount);
        float range = viewer.InWater ? 0f : SensorRange(sight);
        Effect solid = GameMain.LightManager.SolidColorEffect;
        EffectTechnique savedTechnique = solid.CurrentTechnique;
        graphics.SetRenderTarget(target);
        Color ambientColor = HeatColor(10f); ambientColor.A = 0;
        graphics.Clear(ambientColor);
        bool begun = false;
        try
        {
            solid.CurrentTechnique = solid.Techniques["SolidVertexColor"];
            batch.Begin(SpriteSortMode.Immediate, Microsoft.Xna.Framework.Graphics.BlendState.NonPremultiplied, SamplerState.LinearClamp,
                DepthStencilState.None, RasterizerState.CullNone, solid, camera.Transform *
                    Matrix.CreateScale((float)width / Math.Max(1, GameMain.GraphicsWidth), (float)height / Math.Max(1, GameMain.GraphicsHeight), 1f));
            begun = true;
            for (int index = 0; index < visibleCharacters.Count; index++)
            {
                Character character = visibleCharacters.OwnerAt(index);
                if (character.Removed || !character.Enabled || !character.IsVisible || character.InWater || character == Character.Controlled ||
                    character.Params.HideInThermalGoggles || VostokVehicleRiderComponent.Enclosed(character) ||
                    Vector2.DistanceSquared(origin, character.WorldPosition) > range * range) continue;
                ref CharacterHeatState heat = ref characterHeat.GetOrAdd(character);
                heat.Initialize(character.IsHuman, character.IsDead);
                foreach (Limb limb in character.AnimController.Limbs)
                {
                    if (limb is not { Removed: false, body: not null } || limb.IsSevered || !visibility.HasLineOfSight(origin, limb.WorldPosition)) continue;
                    float limbTemp = heat.Temperature;
                    if (limb.type is LimbType.Torso or LimbType.Waist) limbTemp -= 3f;
                    if (limb.type is LimbType.LeftFoot or LimbType.RightFoot or LimbType.LeftHand or LimbType.RightHand or LimbType.Tail)
                    {
                        limbTemp -= 4f;
                    }
                    float distance = Vector2.Distance(origin, limb.WorldPosition);
                    limbTemp = 10f + (limbTemp - 10f) * MathF.Exp(-distance * .000055f);
                    limb.Draw(batch, camera, HeatColor(limbTemp, .98f), disableDeformations: true);
                }
            }
            for (int i = 0; i < Plugin.VehicleSlotCount; i++)
            {
                Item vehicle = Plugin.VehicleAt(i);
                if (vehicle == null || vehicle.Removed || vehicle.InWater || vehicle.body is not { Enabled: true } ||
                    Vector2.DistanceSquared(origin, vehicle.WorldPosition) > range * range ||
                    !FrameCulling.ViewportReaches(camera.WorldView, vehicle.WorldPosition, VehicleMeshRenderer.DrawRadius(vehicle) * vehicle.Scale) ||
                    vehicle != viewer && !visibility.HasLineOfSight(origin, vehicle.WorldPosition, vehicle)) continue;
                float engine, barrel;
                if (GameMain.NetworkMember != null)
                {
                    if (!VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState state)) continue;
                    engine = state.EngineTemperatureC; barrel = state.BarrelTemperatureC;
                }
                else
                {
                    VostokVehicleComponent tracked = vehicle.GetComponent<VostokVehicleComponent>();
                    if (tracked == null) continue;
                    engine = tracked.EngineTemperatureC; barrel = tracked.BarrelTemperatureC;
                }
                if (vehicle != viewer) observedWarmest = MathF.Max(observedWarmest, MathF.Min(90f, engine));
                vehicle.GetComponent<VostokVehicleVisualComponent>()?.DrawHeatMask(batch, engine, barrel);
            }
        }
        finally
        {
            if (begun) batch.End();
            solid.CurrentTechnique = savedTechnique;
            graphics.SetRenderTarget(null);
        }
        return target;
    }

    private static float SensorRange(Combat.SightSpec sight) =>
        sight == null ? 6000f : sight.Range * VehicleWorldScale.Range * 100f;

    internal static void ResetRound()
    { characterHeat.Clear(); visibleCharacters.Clear(); visibility = null; observer = null; nextCleanup = 0; rendered = collectVisible = false; observedWarmest = 40f;
        exposureLow = VehicleThermalSensor.Radiance(6f); exposureHigh = VehicleThermalSensor.Radiance(40f); }
    internal static void ReleaseGraphics()
    { target?.Dispose(); target = null; batch?.Dispose(); batch = null; }
    internal static void Dispose() { ResetRound(); ReleaseGraphics(); }
}
