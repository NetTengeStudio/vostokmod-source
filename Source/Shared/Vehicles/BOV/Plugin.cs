using System;
using System.Globalization;
using Barotrauma;
using Barotrauma.Items.Components;
#if SERVER
using Barotrauma.Networking;
#endif
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Vehicles;

internal sealed class Plugin : IVehicleInputSink
{
    internal const string VehicleTag = "vostok_vehicle";
    internal static readonly Identifier VehicleTagId = VehicleTag.ToIdentifier();
    private const float FastSyncLinearSpeedSquared = 0.05f * 0.05f;
    private const float FastSyncAngularSpeed = 0.01f;
    private const float NativeHeartbeatSeconds = .5f;

    private static Plugin activeInstance;
    internal static bool CinematicAvailable => activeInstance != null;
    private readonly Harmony harmony = new("vostok.vehicles.physics");
    private readonly VehicleFleet fleet = new();
    private readonly VehicleProjectileFlight projectileFlight = new();
    internal static bool TeleportVehicle(Item vehicle, Vector2 targetWorld) => activeInstance?.fleet.Teleport(vehicle, targetWorld) == true;
    internal static bool CanSpawnVehicleProjectile => activeInstance?.projectileFlight.HasCapacity == true;
    internal static bool RegisterVehicleProjectile(Projectile projectile, in VehicleProjectileSpec spec)
        => activeInstance?.projectileFlight.Register(projectile, in spec) == true;
    internal static float VehicleProjectileIntegrity(Projectile projectile)
        => activeInstance?.projectileFlight.Integrity(projectile) ?? 1f;
    internal static bool OwnsVehicleProjectileFlight(Projectile projectile)
        => activeInstance?.projectileFlight.Owns(projectile) == true;

    internal static bool IsVehicleProjectileArmed(Projectile projectile, in VehicleProjectileSpec spec)
    {
        if (spec.ArmingDistanceMetres <= 0f) return true;
        float travelled = activeInstance?.projectileFlight.Travelled(projectile) ?? -1f;
        return travelled < 0f || spec.RealDistance(travelled) >= spec.ArmingDistanceMetres;
    }
    private VehicleGmCommands gmCommands;
    private PluginRoundStartedDelegate onRoundStartHook;
    private PluginRoundEndedDelegate onRoundEndHook;
#if CLIENT
    private PluginMidRoundSyncReceiveCompletedDelegate onMidRoundSyncHook;
#endif

    internal static bool TryGetVehicleTelemetry(ushort itemId, out VehicleTelemetry state)
    {
        state = default;
        return activeInstance?.fleet.TryGetItemState(itemId, out state) == true;
    }

    internal static string DescribeTruck(ushort itemId) => activeInstance?.fleet.DescribeTruck(itemId);
    internal static ReadOnlySpan<WheelContact> TruckContacts(ushort itemId) => activeInstance == null ? default : activeInstance.fleet.TruckContacts(itemId);

    internal static float GetLocalWeaponCooldownProgress(ushort itemId)
        => activeInstance?.fleet.GetLocalCooldownProgress(itemId) ?? 1f;

    internal static float GetLocalGunElevation(ushort itemId)
        => activeInstance?.fleet.GetLocalGunElevation(itemId) ?? 0f;

    internal static bool TryGetFireControl(ushort itemId, out VehicleFireControlSnapshot snapshot)
    {
        snapshot = default;
        return activeInstance?.fleet.TryGetFireControl(itemId, out snapshot) == true;
    }

    internal static bool AcceptRangeCommand(Character character, ushort itemId, byte sequence, VehicleRangeCommand command)
        => activeInstance?.fleet.Guns.AcceptRangeCommand(character, itemId, sequence, command) == true;
#if SERVER
    internal static bool CaptureCrew(ushort itemId, out uint revision, out VehicleCrewRoster roster)
        => VehicleCrewStateChannel.Capture(activeInstance?.fleet, itemId, out revision, out roster);
#endif

    internal static bool TryGetVehicleModules(ushort itemId, out VehicleModuleState state)
    {
        state = null;
        return activeInstance?.fleet.TryGetModuleState(itemId, out state) == true;
    }

    internal static void RegisterVehicle(Item item)
    {
        if (item != null && activeInstance != null)
        {
            activeInstance.fleet.Register(item);
#if CLIENT
            if (GameMain.NetworkMember?.IsClient == true) VehicleModuleChannel.TryGet(item.ID, out _);
#endif
        }
    }

    internal static void SetMissionTarget(ushort itemId, Vector2? worldTarget, in VehicleMeteoState air) => activeInstance?.fleet.SetMissionTarget(itemId, worldTarget, in air);
    internal static bool TryGetMissionStatus(ushort itemId, out VehicleMissionStatus status)
    {
        status = default;
        return activeInstance?.fleet.TryGetMissionStatus(itemId, out status) == true;
    }
    internal static bool TryFireMission(ushort itemId) => activeInstance?.fleet.TryFireMission(itemId) == true;
    internal static int VehicleSlotCount => activeInstance?.fleet.SlotCount ?? 0;
    internal static uint VehicleGeneration(ushort id) => activeInstance?.fleet.Generation(id) ?? 0;
    internal static void AccountVehicleCondition(Item vehicle, float before) => activeInstance?.fleet.AccountConditionLoss(vehicle, before);

    internal static Item VehicleAt(int index)
    {
        VehicleFleet currentFleet = activeInstance?.fleet;
        return currentFleet != null && index >= 0 && index < currentFleet.SlotCount && currentFleet.IsActive(index)
            ? currentFleet.ItemAt(index)
            : null;
    }

    internal void PreInitPatching()
    {
        activeInstance = this;
        harmony.UnpatchSelf();
        VehiclePlatformMotion.Install(harmony);
        VehicleProjectileContactPolicy.Install(harmony);
        HumanoidPoseDriver.Install(harmony);
        VehicleCrewInteraction.Install(harmony);
        VehiclePostureCollision.Install(harmony);
        VehicleInteractionGeometry.Install(harmony);
        VehicleCrewProtection.Install(harmony);
        Damage.ForeignHits.Install(harmony);
        VehicleRadio.Install(harmony);
        VehicleSmokeSystem.Install(harmony);
        var step = AccessTools.Method(typeof(World), nameof(World.Step), new[] { typeof(float) });
        if (step == null)
        {
            throw new MissingMethodException(typeof(World).FullName, "Step(float)");
        }
        harmony.Patch(step,
            prefix: new HarmonyMethod(typeof(Plugin), nameof(WorldStepPrefix)),
            postfix: new HarmonyMethod(typeof(Plugin), nameof(WorldStepPostfix)));
        var itemRemove = AccessTools.Method(typeof(Item), nameof(Item.Remove), Type.EmptyTypes);
        if (itemRemove != null)
            harmony.Patch(itemRemove, postfix: new HarmonyMethod(typeof(Plugin), nameof(ItemRemovedPostfix)));
        var crewInteraction = AccessTools.Method(typeof(Character), nameof(Character.CanInteractWith),
            new[] { typeof(Item), typeof(float).MakeByRefType(), typeof(bool), typeof(bool) });
        if (crewInteraction == null) throw new MissingMethodException("Character.CanInteractWith(Item,out float,bool,bool)");
        harmony.Patch(crewInteraction, prefix: new HarmonyMethod(typeof(Plugin), nameof(CrewInteractionPrefix)));
        var controllerUpdate = AccessTools.Method(typeof(Controller), nameof(Controller.Update), new[] { typeof(float), typeof(Camera) });
        if (controllerUpdate == null) throw new MissingMethodException("Controller.Update(float,Camera)");
        harmony.Patch(controllerUpdate, prefix: new HarmonyMethod(typeof(Plugin), nameof(CrewControllerUpdatePrefix)));
        var isKeyDown = AccessTools.Method(typeof(Character), nameof(Character.IsKeyDown), new[] { typeof(InputType) });
        if (isKeyDown != null)
        {
            harmony.Patch(isKeyDown, prefix: new HarmonyMethod(typeof(Plugin), nameof(CrewRagdollPrefix)));
        }
        var isKeyHit = AccessTools.Method(typeof(Character), nameof(Character.IsKeyHit), new[] { typeof(InputType) });
        if (isKeyHit != null)
        {
            harmony.Patch(isKeyHit, prefix: new HarmonyMethod(typeof(Plugin), nameof(CrewKeyHitPrefix)));
        }
        var projectileImpact = AccessTools.Method(typeof(Projectile), "HandleProjectileCollision",
            new[] { typeof(Fixture), typeof(Vector2), typeof(Vector2) });
        if (projectileImpact != null)
        {
            harmony.Patch(projectileImpact,
                prefix: new HarmonyMethod(typeof(Plugin), nameof(ProjectileImpactPrefix)),
                postfix: new HarmonyMethod(typeof(Plugin), nameof(ProjectileImpactPostfix)));
        }
        var projectileLaunch = AccessTools.Method(typeof(Projectile), "DoLaunch", new[] { typeof(Vector2) });
        if (projectileLaunch == null) throw new MissingMethodException("Projectile.DoLaunch(Vector2)");
        harmony.Patch(projectileLaunch, postfix: new HarmonyMethod(typeof(Plugin), nameof(ProjectileLaunchPostfix)));
#if SERVER
        var positionInterval = AccessTools.Method(typeof(Item), nameof(Item.GetPositionUpdateInterval), new[] { typeof(Client) });
        if (positionInterval != null)
        {
            harmony.Patch(positionInterval, postfix: new HarmonyMethod(typeof(Plugin), nameof(ItemPositionIntervalPostfix)));
        }
#else
        var gameScreenUpdate = AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Update), new[] { typeof(double) });
        if (gameScreenUpdate != null)
        {
            harmony.Patch(gameScreenUpdate, postfix: new HarmonyMethod(typeof(VehicleOptics), nameof(VehicleOptics.UpdateInput)));
        }
        var guiUpdateList = AccessTools.Method(typeof(GameScreen), nameof(GameScreen.AddToGUIUpdateList), Type.EmptyTypes);
        if (guiUpdateList != null)
        {
            harmony.Patch(guiUpdateList, prefix: new HarmonyMethod(typeof(VehicleCrewHud), nameof(VehicleCrewHud.AddToGUIUpdateList)));
        }
        var shouldDrawInventory = AccessTools.Method(typeof(CharacterHUD), nameof(CharacterHUD.ShouldDrawInventory), new[] { typeof(Character) });
        if (shouldDrawInventory != null)
        {
            harmony.Patch(shouldDrawInventory, prefix: new HarmonyMethod(typeof(Plugin), nameof(ShouldDrawInventoryPrefix)));
        }
        VehicleOptics.Install(harmony);
        VehicleMeshRenderer.Install(harmony);
        Effects.FxRenderer.Install(harmony);
        VehicleScenePostProcess.Install(harmony);
        VehicleTacticalVisuals.Install(harmony);
        VehicleCrewScreen.Install(harmony);
        VehicleInputOwnership.Install(harmony);
        VehicleBoardingOcclusion.Install(harmony);
        VehicleThermalMask.Install(harmony);
        VehicleHoverFit.Install(harmony);
        VehicleCabinAcoustics.Install(harmony);
        VehicleRadioAudio.Install(harmony);
        VehicleCabinVoice.Install(harmony);
        var updateNetPosition = AccessTools.Method(typeof(Item), "UpdateNetPosition", new[] { typeof(float) });
        if (updateNetPosition == null) throw new MissingMethodException("Item.UpdateNetPosition(float)");
        harmony.Patch(updateNetPosition, prefix: new HarmonyMethod(typeof(Plugin), nameof(VehiclePositionPrefix)));
        var impactSound = AccessTools.Method(typeof(Ragdoll), "ImpactProjSpecific", new[] { typeof(float), typeof(Body) });
        if (impactSound == null) throw new MissingMethodException("Ragdoll.ImpactProjSpecific(float,Body)");
        harmony.Patch(impactSound, prefix: new HarmonyMethod(typeof(VehicleContactAudio), nameof(VehicleContactAudio.RagdollImpactPrefix)));
#endif
    }

    private static void WorldStepPrefix(World __instance, float __0)
    {
        if (!ReferenceEquals(__instance, GameMain.World)) { return; }
        Plugin instance = activeInstance;
        if (instance == null) { return; }
        RotorWashField.PruneExpired();
        VehicleConfigChannel.Update();
        VehicleApproachService.Step(__0);
        VehicleBoardingService.Step(__0);
        AircraftEjection.Step(__0);
        VehicleRepairService.Step(__0);
        VehicleSupplyService.Step(__0);
        VehicleFireSupport.Step(__0);
        VehicleFireSupportChannel.Update();
#if CLIENT
        VehicleViewChannel.Update();
        VehicleCrewStateChannel.ApplyPending();
        if (Screen.Selected is GameScreen && GameMain.GameSession?.GameMode?.Paused != true) VehicleVfx.Update(__0);
        if (Screen.Selected is GameScreen && GameMain.GameSession?.GameMode?.Paused != true) VehicleThermalMask.Update(__0);
#endif
        instance.fleet.Step(__0);
        VehicleTowService.Step(__0);
        VehicleTowChannel.Update();
        VehicleDebrisChannel.Update();
        VehicleTacticalChannel.Update();
        VehicleSmokeChannel.Update();
        VehicleDecoyChannel.Update();
        VehicleCombatWorld.Rebuild(__0, instance.projectileFlight);
        VehicleSensorSystem.StepAll(__0);
        instance.projectileFlight.Step(__0);
        VehicleMachineGunFlight.Step(__0);
        HumanoidPoseDriver.Apply(__0);
    }

    private static void WorldStepPostfix(World __instance, float __0)
    {
        if (!ReferenceEquals(__instance, GameMain.World)) return;
        activeInstance?.fleet.Bodies.AfterPhysics(__0);
    }

    private static bool CrewRagdollPrefix(Character __instance, InputType inputType, ref bool __result)
    {
        if ((inputType == InputType.Ragdoll || inputType == InputType.Deselect ||
             inputType == InputType.Health || inputType == InputType.Select) &&
            __instance != null && VostokVehicleRiderComponent.IsSeated(__instance))
        {
            __result = false;
            return false;
        }
        return true;
    }

    private static void ItemRemovedPostfix(Item __instance) => activeInstance?.OnItemRemoved(__instance);

    private static bool CrewInteractionPrefix(Character __instance, Item item, ref float distanceToItem, ref bool __result)
    {
        if (__instance is not { IsDead: false, Removed: false } || item is not { Removed: false } ||
            !item.HasTag(VehicleTagId)) return true;

        for (int seat = 0; seat < Core.VehicleGeometry.For(item).SeatCount; seat++)
        {
            if (VostokVehicleRiderComponent.ControllerForSeat(item, seat)?.User != __instance) continue;
            distanceToItem = 0f;
            __result = true;
            return false;
        }
        __result = VehicleAccessGeometry.CanReach(__instance, item, out distanceToItem);
        return false;
    }

    private static void CrewControllerUpdatePrefix(Controller __instance)
    {
        if (__instance.Item is not { Removed: false } vehicle || !vehicle.HasTag(VehicleTagId) ||
            __instance.User is not { IsDead: false, Removed: false } character) return;

        if (character.SelectedItem != vehicle) character.SelectedItem = vehicle;
    }

    private static bool CrewKeyHitPrefix(Character __instance, InputType inputType, ref bool __result)
    {
        if ((inputType == InputType.Ragdoll || inputType == InputType.Deselect ||
             inputType == InputType.Health || inputType == InputType.Select) &&
            __instance != null && VostokVehicleRiderComponent.IsSeated(__instance))
        {
            __result = false;
            return false;
        }
        return true;
    }

    private static bool ProjectileImpactPrefix(Projectile __instance, Fixture __0, Vector2 __1, Vector2 __2,
        ref bool __result)
    {
#if CLIENT
        if (GameMain.NetworkMember != null) { return true; }
#endif
        Plugin instance = activeInstance;
        if (instance == null || !instance.fleet.Strikes.TryHandleProjectileImpact(__instance, __0, __1, __2,
            out bool result)) { return true; }
        __result = result;
        return false;
    }

    private static void ProjectileLaunchPostfix(Projectile __instance)
    {
        if (__instance?.Item is not { Removed: false } shell ||
            !VehicleProjectileCatalog.TryGetForPrefab(shell.Prefab.Identifier.ToString(), out VehicleProjectileSpec spec)) return;
        if (!RegisterVehicleProjectile(__instance, in spec) &&
            (GameMain.NetworkMember == null || GameMain.NetworkMember.IsServer)) Entity.Spawner?.AddItemToRemoveQueue(shell);
    }

    private static void ProjectileImpactPostfix(Projectile __instance, Fixture __0, bool __result)
    {
        if (!__result || GameMain.NetworkMember?.IsClient == true || __instance?.Item == null ||
            !VehicleProjectileCatalog.TryGetForPrefab(__instance.Item.Prefab.Identifier.ToString(), out VehicleProjectileSpec spec)) return;
        if (spec.ExplosiveMassKg > 0 && !IsVehicleProjectileArmed(__instance, in spec))
            VehicleImpactChannel.Emit(__instance.Launcher?.ID ?? 0, __instance.Item.WorldPosition, VehicleCosmeticEventKind.ArmorStop, 0, 120);
        else if (spec.ExplosiveMassKg > 0) activeInstance?.fleet.Strikes.ApplyProjectileBlast(__instance, in spec, __0);
        else if (__0?.Body?.UserData is not Item target || !target.HasTag(VehicleTagId))
            VehicleImpactChannel.Emit(__instance.Launcher?.ID ?? 0, __instance.Item.WorldPosition,
                __0?.Body?.UserData is Limb ? VehicleCosmeticEventKind.Penetration : VehicleCosmeticEventKind.ArmorStop,
                0, 200);
    }

    internal static bool DetonateVehicleProjectile(Projectile projectile, in VehicleProjectileSpec spec)
    {
        if (GameMain.NetworkMember?.IsClient == true || activeInstance == null || projectile?.Item is not { Removed: false, HiddenInGame: false, body: not null } item ||
            !(spec.ExplosiveMassKg > 0f)) return false;
        item.HiddenInGame = true;
        activeInstance.fleet.Strikes.ApplyProjectileBlast(projectile, in spec);
        item.body.FarseerBody.Enabled = false;
        Entity.Spawner?.AddItemToRemoveQueue(item);
        return true;
    }

#if SERVER
    private static void ItemPositionIntervalPostfix(Item __instance, Client recipient, ref float __result)
    {
        Plugin instance = activeInstance;
        if (instance == null || __instance == null || __instance.Removed || __instance.ParentInventory != null ||
            __instance.body is not { Enabled: true } body || !instance.fleet.Contains(__instance.ID) ||
            recipient?.Character == null || !float.IsFinite(__result))
        {
            return;
        }
        if (VehicleConfigChannel.IsVerified(recipient))
        {
            __result = MathF.Max(__result, NativeHeartbeatSeconds);
            return;
        }
        if (body.LinearVelocity.LengthSquared() <= FastSyncLinearSpeedSquared &&
            MathF.Abs(body.AngularVelocity) <= FastSyncAngularSpeed)
        {
            return;
        }

        float distanceSquared = Vector2.DistanceSquared(recipient.Character.WorldPosition, __instance.WorldPosition);
        if (distanceSquared <= 2500f * 2500f)
        {
            __result = MathF.Min(__result, 0.05f);
        }
        else if (distanceSquared <= 6000f * 6000f)
        {
            __result = MathF.Min(__result, 0.1f);
        }
    }
#else
    private static bool ShouldDrawInventoryPrefix(Character character, ref bool __result)
    {
        if (character != null && VostokVehicleRiderComponent.IsSeated(character) && (Screen.Selected == null || !Screen.Selected.IsEditor))
        {
            __result = false;
            return false;
        }
        return true;
    }

    private static bool VehiclePositionPrefix(Item __instance, float __0)
        => !VehicleMotionChannel.UpdatePosition(__instance, __0);

#endif

    internal void Initialize()
    {
        gmCommands = new VehicleGmCommands();
        activeInstance = this;
        VehicleConfigChannel.Initialize();
        VehicleInputChannel.Initialize(this);
        VehicleTurretInputChannel.Initialize();
        VehicleViewChannel.Initialize();
        VehicleWeaponChannel.Initialize();
        VehicleTacticalChannel.Initialize();
        VehicleMachineGunChannel.Initialize();
        VehicleDebrisChannel.Initialize();
        VehicleSmokeChannel.Initialize();
        VehicleDecoyChannel.Initialize();
        VehicleFireSupportChannel.Initialize();
        VehicleTowChannel.Initialize();
        VehicleFireControlChannel.Initialize();
        VehicleSeatChannel.Initialize();
        VehicleCrewStateChannel.Initialize();
        VehiclePresentationChannel.Initialize();
        VehicleMotionChannel.Initialize();
        VehicleRotorChannel.Initialize();
        VehicleSensorChannel.Initialize();
        VehicleImpactChannel.Initialize();
        VehicleDecalChannel.Initialize();
        VehicleRepairSelectionChannel.Initialize();
        VehicleMaintenanceChannel.Initialize();
        VehicleSupplyChannel.Initialize();
        VehicleBoardingChannel.Initialize();
        VehicleApproachService.Initialize();
        VehicleIgnitionChannel.Initialize();
        VehicleModuleChannel.Initialize();
        VehicleProjectileChannel.Initialize();
        if (VostokServices.Hooks is { } hooks)
        {
            onRoundStartHook = _ => OnRoundStart();
            onRoundEndHook = _ => OnRoundEnd();
            hooks.RegisterHook(onRoundStartHook);
            hooks.RegisterHook(onRoundEndHook);
#if CLIENT
            onMidRoundSyncHook = OnServerConnected;
            hooks.RegisterHook(onMidRoundSyncHook);
#endif
        }
    }

    private static void ResetModules()
    {
        VehicleSmokeChannel.ResetConnection(); VehicleDecoyChannel.ResetConnection();
        VehicleTowChannel.ResetConnection();
        VehicleCombatWorld.Reset();
        VehicleDebrisChannel.Reset();
        VehicleBoardingService.Reset();
        VehicleApproachService.Reset();
        AircraftEjection.Reset();
        VehicleDeckPassage.Reset();
        VehicleMaintenanceChannel.Reset();
        VehicleSupplyChannel.Reset();
        VehicleIgnitionChannel.Reset();
        VehicleSeatChannel.ResetRound();
        VehicleCrewStateChannel.ResetRound();
        VostokVehicleRiderComponent.ResetAll();
        HumanoidPoseDriver.ReleaseAll();
        VehiclePresentationChannel.ResetRound();
        VehicleMotionChannel.Reset();
        VehicleModuleChannel.ResetRound();
        VehicleProjectileChannel.Reset();
        VehicleFireControlChannel.ResetRound();
        VehicleSensorChannel.ResetRound();
        VehicleFireSupport.ResetRound();
#if CLIENT
        VehicleFireComputer.ResetRound();
#endif
#if CLIENT
        VehicleOptics.ResetRound();
        VehicleProjectileTrails.Reset();
        VehicleThermalMask.ResetRound();
        VehicleMeshRenderer.ResetFrames();
#endif
    }

    internal void OnLoadCompleted() => VehicleProjectileCatalog.InitializeEnabledPackages();

    public void OnRoundStart()
    {
        ResetModules();
        VehicleSmokeSystem.Reset();
        VehicleTowService.Reset();
        VehicleProjectileCatalog.InitializeEnabledPackages();
#if CLIENT
        VehicleTacticalVisuals.Reset(); VehicleMachineGunEffects.Reset();
        VehicleCrewBarks.Reset(); VehicleTacticalHud.Reset(); VehicleAuxiliaryAudio.Reset(); VehicleRadioAudio.Reset(); VehicleCabinVoice.Reset();
        VehicleVfx.ResetRound();
        VehicleImpactAudio.ResetRound(); VehicleBulletAudio.ResetRound(); VehicleContactAudio.Reset();
#endif
        projectileFlight.Clear();
        VehicleCombatWorld.Reset();
        VehicleMachineGunFlight.Reset();
        fleet.Clear();
        fleet.Scan();
        VehicleTowService.RestoreConnections();
    }

    public void OnRoundEnd()
    {
        gmCommands?.Reset();
        ResetModules();
        VehicleSmokeSystem.Reset();
        VehicleTowService.Reset();
#if CLIENT
        VehicleTacticalVisuals.Reset(); VehicleMachineGunEffects.Reset();
        VehicleCrewBarks.Reset(); VehicleTacticalHud.Reset(); VehicleAuxiliaryAudio.Reset(); VehicleRadioAudio.Reset(); VehicleCabinVoice.Reset();
        VehicleVfx.ResetRound();
        VehicleImpactAudio.ResetRound(); VehicleBulletAudio.ResetRound();
#endif
        projectileFlight.Clear();
        VehicleMachineGunFlight.Reset();
        fleet.Clear();
    }

    public void OnItemRemoved(Item item)
    {
        if (item == null) { return; }
        VehicleProjectileChannel.Remove(item);
        projectileFlight.Retire(item);
        VehicleBoardingService.RemoveItem(item.ID);
        VehicleTowService.Remove(item.ID);
        VehicleRepairService.RemoveItem(item.ID);
        VehicleSupplyService.RemoveItem(item.ID);
        VehiclePresentationChannel.RemoveItem(item.ID);
        VehicleModuleChannel.RemoveItem(item.ID);
        VehicleCrewStateChannel.RemoveItem(item.ID);
        VehicleFireControlChannel.RemoveItem(item.ID);
        VehicleSensorChannel.RemoveItem(item.ID);
        VehicleSeatChannel.RemoveItem(item.ID);
        fleet.Remove(item);
    }

    internal static bool BeginBoarding(Character character, ushort itemId, byte seat)
        => activeInstance?.SelectSeat(character, itemId, seat) == true;
    internal static bool Eject(Character character, ushort itemId)
    {
        bool accepted = activeInstance?.SelectSeat(character, itemId, Core.VehicleSeats.Exit) == true;
#if SERVER
        if (activeInstance != null) VehicleCrewStateChannel.SendFleet(activeInstance.fleet, true);
#endif
        return accepted;
    }

    internal static bool PlaceInSeat(Character character, Item vehicle, byte seat)
    {
        if (activeInstance is not { } instance || character is not { IsDead: false, Removed: false, IsIncapacitated: false, LockHands: false, AnimController: HumanoidAnimController } ||
            vehicle is not { Removed: false, body.Enabled: true } || seat >= VehicleGeometry.For(vehicle).SeatCount ||
            VostokVehicleRiderComponent.IsSeated(character) || VostokVehicleRiderComponent.ControllerForSeat(vehicle, seat) is not { } target ||
            target.User is { Removed: false } || VehicleBoardingService.IsBoarding(character)) return false;
        VehicleApproachService.Cancel(character);
        instance.MountSeat(character, vehicle, target, null);
#if SERVER
        VehicleCrewStateChannel.SendFleet(instance.fleet, true);
#endif
        return true;
    }

    internal static bool RollbackCinematicSeat(Character character, Item vehicle)
    {
        if (!VostokVehicleRiderComponent.RollbackSeat(vehicle, character)) return false;
#if SERVER
        if (activeInstance is { } instance) VehicleCrewStateChannel.SendFleet(instance.fleet, true);
#endif
        return true;
    }

    internal static bool CompleteBoarding(Character character, ushort itemId, byte seat)
    {
        bool accepted = activeInstance?.SelectSeat(character, itemId, seat, true) == true;
#if SERVER
        if (activeInstance != null) VehicleCrewStateChannel.SendFleet(activeInstance.fleet, true);
#endif
        return accepted;
    }

    private bool SelectSeat(Character character, ushort itemId, byte seat, bool completedBoarding = false)
    {
        if (character is not { IsDead: false, Removed: false } ||
            seat >= Core.VehicleSeats.Max && seat != Core.VehicleSeats.Exit && seat != Core.VehicleSeats.Deck)
        {
            return false;
        }
        if (!fleet.TryGetItem(itemId, out Item vehicle) || vehicle.body is not { Enabled: true })
        {
            if (Entity.FindEntityByID(itemId) is Item found && found.HasTag(VehicleTagId) && found.body is { Enabled: true })
            {
                fleet.Register(found);
                vehicle = found;
            }
            else
            {
                return false;
            }
        }
        if (seat < Core.VehicleSeats.Max && seat >= Core.VehicleGeometry.For(vehicle).SeatCount) return false;
        Controller current = null;
        for (int i = 0; i < Core.VehicleGeometry.For(vehicle).SeatCount; i++)
        {
            Controller candidate = VostokVehicleRiderComponent.ControllerForSeat(vehicle, i);
            if (candidate?.User == character) { current = candidate; break; }
        }
        bool alreadyInside = current != null;
        if (VehicleApproachService.IsApproaching(character))
        {
            VehicleApproachService.Cancel(character);
            if (seat == Core.VehicleSeats.Exit) return true;
        }
        if (seat == Core.VehicleSeats.Exit && VehicleBoardingService.IsBoarding(character))
        { VehicleBoardingService.Cancel(character); if (character.SelectedItem == vehicle) character.SelectedItem = null; return true; }
        if (!alreadyInside && VostokVehicleRiderComponent.TryGetSeat(character, out Item otherVehicle, out _) &&
            otherVehicle != vehicle) return false;
        if (!alreadyInside && !character.CanInteract) return false;
        if (!alreadyInside &&
            Vector2.DistanceSquared(character.WorldPosition, vehicle.WorldPosition) > 950f * 950f)
        {
            return false;
        }
        bool onVehicle = VehiclePlatformMotion.IsStandingOn(character, vehicle);
        if (!alreadyInside && !onVehicle)
        {
            Vector2 hatch = vehicle.WorldPosition + new Vector2(0f, 50f * vehicle.Scale);
            bool los = new VehicleWorldClearance(character, vehicle).HasLineOfSight(character.WorldPosition, hatch) ||
                       new VehicleWorldClearance(character, vehicle).HasLineOfSight(character.WorldPosition, vehicle.WorldPosition);
            if (!los) return VehicleBoardingService.Deny(character, vehicle, seat, VehicleAccessFailure.Obstructed);
        }
        if (seat == Core.VehicleSeats.Exit)
        {
            if (current == null) ModLog.Message("BOV_EXIT no seat controller for character #" + character.ID + " on vehicle #" + vehicle.ID + ", exit is not started", Microsoft.Xna.Framework.Color.Orange);
            if (current != null && !VostokVehicleRiderComponent.PrepareExit(vehicle, character)) { ModLog.Message("BOV_EXIT no clear exit position for character #" + character.ID + " on vehicle #" + vehicle.ID + " (door or line of sight)", Microsoft.Xna.Framework.Color.Orange); return false; }
            if (current != null)
            {
                current.CancelUsing(character);
                current.User = null;
                current.IsActive = false;
                VostokVehicleRiderComponent.CompleteExit(vehicle, character);
            }
            if (character.SelectedItem == vehicle) { character.SelectedItem = null; }
            return true;
        }
        if (seat == Core.VehicleSeats.Deck)
        {
            if (!completedBoarding) return VehicleBoardingService.Begin(character, vehicle, Core.VehicleSeats.Deck);
            Vector2 vehicleVelocity = vehicle.body?.LinearVelocity ?? Vector2.Zero;
            if (vehicle.body?.FarseerBody?.World != null)
                vehicleVelocity = vehicle.body.FarseerBody.GetLinearVelocityFromWorldPoint(
                    FarseerPhysics.ConvertUnits.ToSimUnits(character.WorldPosition) - (vehicle.Submarine?.SimPosition ?? Vector2.Zero)) +
                    (vehicle.Submarine?.Velocity ?? Vector2.Zero);
            if (character.AnimController?.Collider != null)
                character.AnimController.Collider.LinearVelocity = vehicleVelocity - (character.Submarine?.Velocity ?? Vector2.Zero);
            if (character.SelectedItem == vehicle) character.SelectedItem = null;
            return true;
        }
        Controller target = VostokVehicleRiderComponent.ControllerForSeat(vehicle, seat);
        if (target == null || (target.User is { Removed: false } other && other != character))
            return VehicleBoardingService.Deny(character, vehicle, seat, VehicleAccessFailure.Occupied);
        if (current == target)
        {
            character.SelectedItem = vehicle;
            return true;
        }
        if (!alreadyInside && !completedBoarding) return VehicleBoardingService.Begin(character, vehicle, seat);
        if (!alreadyInside && !VehicleBoardingService.CanEnter(character, vehicle, seat)) return false;
        MountSeat(character, vehicle, target, current);
        return true;
    }

    private void MountSeat(Character character, Item vehicle, Controller target, Controller current)
    {
        if (current != null)
        {
            current.CancelUsing(character);
            current.User = null;
            current.IsActive = false;
        }
        target.User = character;
        target.IsActive = true;
        VostokVehicleRiderComponent.CommitSeat(vehicle, character);
        if (vehicle.body?.FarseerBody is { Awake: false } seatedBody)
        {
            seatedBody.Awake = true;
        }

        if (TryGetVehicleModules(vehicle.ID, out VehicleModuleState modules)) VehicleCrewModules.Refresh(vehicle, modules);
        character.SelectedItem = vehicle;
    }

#if SERVER
    internal static bool AcceptSeatCommand(Client client, ushort itemId, byte seat)
    {
        bool accepted = activeInstance?.SelectSeat(client?.Character, itemId, seat) == true;
        if (activeInstance != null) VehicleCrewStateChannel.SendFleet(activeInstance.fleet, false);
        return accepted;
    }
#else
    internal static bool AcceptLocalSeatCommand(Character character, ushort itemId, byte seat)
        => activeInstance?.SelectSeat(character, itemId, seat) == true;
#endif

#if CLIENT
    public void OnServerConnected()
    {
        VehicleTowChannel.ResetConnection();
        VehicleSmokeChannel.ResetConnection(); VehicleDecoyChannel.ResetConnection();
        VehicleFireSupportChannel.ResetConnection();
        ResetModules();
        foreach (Item item in Item.ItemList) item.GetComponent<VostokVehicleComponent>()?.Tactical.ResetSnapshot();
        VehicleConfigChannel.ResetConnection();
        VehicleVfx.ResetRound();
        VehicleImpactAudio.ResetRound(); VehicleBulletAudio.ResetRound();
    }
#endif

#if SERVER
    bool IVehicleInputSink.AcceptInput(Client client, in VehicleInputPacket packet) => fleet.AcceptInput(client, in packet);

    internal static bool AcceptTurretAim(Client client, ushort itemId, byte sequence, sbyte aim)
        => activeInstance?.fleet.Guns.AcceptTurretAim(client, itemId, sequence, aim) == true;

    internal static bool AcceptWeaponCommand(Client client, in VehicleWeaponPacket packet)
        => activeInstance?.fleet.Guns.AcceptWeaponCommand(client, in packet) == true;

#endif

#if CLIENT
    internal static void AcceptLocalTurretAim(Item item, sbyte aim)
    {
        if (GameMain.NetworkMember != null || item == null || activeInstance == null) { return; }
        activeInstance.fleet.Guns.AcceptLocalTurretAim(item.ID, aim);
    }
#endif

#if CLIENT
    internal static bool AcceptLocalWeaponCommand(Character character, ushort itemId, byte mode, bool fire, sbyte aim)
        => GameMain.NetworkMember == null &&
           activeInstance?.fleet.Guns.AcceptWeaponCommand(character, itemId, mode, fire, aim) == true;
#endif

    public void Dispose()
    {
        ResetModules();
        gmCommands?.Dispose(); gmCommands = null;
        harmony.UnpatchSelf();
        projectileFlight.Clear();
        VehicleMachineGunFlight.Reset();
        fleet.Clear();
        VehicleConfigChannel.Dispose();
        VehicleInputChannel.Dispose();
        VehicleTurretInputChannel.Dispose();
        VehicleViewChannel.Dispose();
        VehicleWeaponChannel.Dispose();
        VehicleTacticalChannel.Dispose();
        VehicleMachineGunChannel.Dispose();
        VehicleDebrisChannel.Dispose();
        VehicleSmokeChannel.Dispose();
        VehicleDecoyChannel.Dispose();
        VehicleFireSupportChannel.Dispose();
        VehicleTowChannel.Dispose();
        VehicleSmokeSystem.Reset();
        VehicleFireControlChannel.Dispose();
        VehicleSeatChannel.Dispose();
        VehicleCrewStateChannel.Dispose();
        VehiclePresentationChannel.Dispose();
        VehicleMotionChannel.Dispose();
        VehicleRotorChannel.Dispose();
        VehicleSensorChannel.Dispose();
        VehicleImpactChannel.Dispose();
        VehicleDecalChannel.Dispose();
        VehicleRepairSelectionChannel.Dispose();
        VehicleMaintenanceChannel.Dispose();
        VehicleSupplyChannel.Dispose();
        VehicleBoardingChannel.Dispose();
        VehicleApproachService.Dispose();
        VehicleIgnitionChannel.Dispose();
        VehicleModuleChannel.Dispose();
        VehicleProjectileChannel.Dispose();
        if (VostokServices.Hooks is { } hooks)
        {
            if (onRoundStartHook != null) hooks.DeregisterHook(onRoundStartHook);
            if (onRoundEndHook != null) hooks.DeregisterHook(onRoundEndHook);
#if CLIENT
            if (onMidRoundSyncHook != null) hooks.DeregisterHook(onMidRoundSyncHook);
#endif
        }
        onRoundStartHook = null;
        onRoundEndHook = null;
#if CLIENT
        onMidRoundSyncHook = null;
#endif
#if CLIENT
        Vostok.Rendering.VostokPostProcess.Dispose();
        VehicleOptics.Dispose();
        VehicleCrewHud.Dispose();
        VehicleClientSettings.Dispose();
        VehicleTacticalVisuals.Dispose();
        VehicleCrewBarks.Dispose(); VehicleAuxiliaryAudio.Dispose();
        TrackedVisualAssets.Dispose();
        VehicleEngineAudio.Dispose();
        RotorcraftAudio.Dispose();
        VehicleImpactAudio.Dispose(); VehicleBulletAudio.Dispose(); VehicleShellVoices.Dispose();
        VehicleVfx.Dispose();
        VehicleProjectileTrails.Dispose();
#endif
        VehicleProjectileCatalog.Reset();
        if (ReferenceEquals(activeInstance, this)) { activeInstance = null; }
    }
}

