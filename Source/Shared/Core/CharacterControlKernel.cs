using System;
using Barotrauma;
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Blink;
using Vostok.Cinematics;
using Vostok.Stamina;
#if SERVER
using Barotrauma.Networking;
#endif

namespace Vostok.Core {
    public sealed class CharacterControlModule : IModule {
        public void Attach(Harmony harmony) => CharacterControlKernel.Attach(harmony);

        public void RoundStart() {}

        public void Release() => CharacterControlKernel.Release();
    }

    public static class CharacterControlKernel {
        private const uint StaminaBit = 1u << 0, BlinkBit = 1u << 1, CinematicBit = 1u << 2;
        private static uint features;
        public static bool Available { get; private set; }

        internal static void Attach(Harmony harmony) {
            Type character = typeof(Character), kernel = typeof(CharacterControlKernel);
            harmony.Patch(AccessTools.Method(character, nameof(Character.Revive), new[] { typeof(bool), typeof(bool) }),
                prefix: ModuleHost.Bind(kernel, nameof(Reviving)), postfix: ModuleHost.Bind(kernel, nameof(Revived)));
            harmony.Patch(AccessTools.Method(character, nameof(Character.Kill), new[] { typeof(CauseOfDeathType), typeof(Affliction), typeof(bool), typeof(bool) }),
                prefix: ModuleHost.Bind(kernel, nameof(Reviving)), postfix: ModuleHost.Bind(kernel, nameof(Killed)));
#if CLIENT
            harmony.Patch(AccessTools.PropertySetter(character, nameof(Character.Controlled)),
                prefix: ModuleHost.Bind(kernel, nameof(ChangingLocalOwner)), postfix: ModuleHost.Bind(kernel, nameof(LocalOwnerChanged)));
#else
            harmony.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.SetClientCharacter)),
                prefix: ModuleHost.Bind(kernel, nameof(ChangingRemoteOwner)), postfix: ModuleHost.Bind(kernel, nameof(RemoteOwnerChanged)));
#endif
            harmony.Patch(AccessTools.Method(character, nameof(Character.Control), new[] { typeof(float), typeof(Camera) }),
                prefix: ModuleHost.Bind(kernel, nameof(BeforeControl)), postfix: ModuleHost.Bind(kernel, nameof(AfterControl)));
            Available = true;
        }

        internal static void Release() { features = 0; Available = false; }
        public static void EnableStamina() => features |= StaminaBit;
        public static void DisableStamina() => features &= ~StaminaBit;
        public static void EnableBlink() => features |= BlinkBit;
        public static void DisableBlink() => features &= ~BlinkBit;
        internal static void EnableCinematics() => features |= CinematicBit;
        internal static void DisableCinematics() => features &= ~CinematicBit;

        internal static void ResetInput(Character character) {
            if (character is not { Removed: false }) return;
            if (character.Keys is { } keys) {
                for (int i = 0; i < keys.Length; i++) {
                    if (keys[i] is not { } key) continue;
                    key.Reset();
                    key.DequeueHit();
                    key.DequeueHeld();
                }
            }
            character.dequeuedInput = character.prevDequeuedInput = default;
            character.ToggleRun = false;
            character.OverrideMovement = null;
            character.ForceRun = false;
            if (character.AnimController is { } anim) {
                anim.overrideTargetMovement = null;
                anim.TargetMovement = Vector2.Zero;
            }
        }

        internal static void ResumeMovement(Character character, bool clearHistory = false) {
            if (character is not { Removed: false }) return;
            ResetInput(character);
            if (clearHistory) {
                ushort received = character.LastNetworkUpdateID, processed = character.LastProcessedID;
                character.ResetNetState();
                character.LastNetworkUpdateID = received;
                character.LastProcessedID = processed;
            }
            if (character is not { IsDead: false, AnimController: { Invalid: false, Collider: { Removed: false } } anim } ||
                HumanoidPoseDriver.IsDriven(character)) return;
            character.Enabled = true;
            anim.overrideTargetMovement = null;
            anim.Frozen = false;
            anim.SimplePhysicsEnabled = false;
            anim.BodyInRest = false;
            if (character.IsForceRagdolled || anim.IsHangingWithRope || character.IsAttachedToController()) return;
            character.IsRagdolled = false;
            character.ragdollingLockTimer = 0;
            character.lockHandsTimer = 0;
            if (!anim.Collider.Enabled) anim.Collider.Enabled = true;
            if (!anim.Collider.PhysEnabled) anim.Collider.PhysEnabled = true;
            if (anim.Collider.BodyType != BodyType.Dynamic) anim.Collider.BodyType = BodyType.Dynamic;
            anim.IgnorePlatforms = false;
            anim.Stairs = null;
            if (anim.Anim != AnimController.Animation.Climbing && anim.Anim != AnimController.Animation.UsingItemWhileClimbing)
                anim.Anim = AnimController.Animation.None;
            anim.ResetPullJoints();
            anim.ForceRefreshFloorY();
            if (anim is HumanoidAnimController human) {
                human.ForceSelectAnimationType = AnimationType.NotDefined;
                human.Crouching = false;
            }
#if CLIENT
            if (ReferenceEquals(character, Character.Controlled)) {
                if (GameMain.GameScreen?.Cam is { Freeze: true } cam && !Inv.InvUi.Active && !CinematicClient.BlocksInput)
                    cam.Freeze = false;
            }
#endif
        }

        private static void Transfer(Character previous, Character next) {
            if (ReferenceEquals(previous, next)) {
                if (next is { Removed: false, IsDead: false, AnimController: { Invalid: false } sameAnim } && !HumanoidPoseDriver.IsDriven(next)) {
                    sameAnim.overrideTargetMovement = null;
                    next.OverrideMovement = null;
                    sameAnim.SimplePhysicsEnabled = false;
                    sameAnim.BodyInRest = false;
                    sameAnim.Frozen = false;
                }
                return;
            }
            if (previous is { Removed: false }) {
                VehicleApproachService.Cancel(previous);
                ResetInput(previous);
            }
            if (next is { Removed: false }) {
                VehicleApproachService.Cancel(next);
                ResumeMovement(next, true);
            }
        }

        private static void Reviving(Character __instance, out bool __state) => __state = __instance.IsDead;
        private static void Killed(Character __instance, bool __state) {
            if (__state || !__instance.IsDead || __instance.Removed) return;
            VehicleApproachService.Cancel(__instance);
            VehicleBoardingService.Cancel(__instance, false);
            VostokVehicleRiderComponent.ReleaseUnavailable(__instance);
            CinematicActors.Invalidate(__instance);
            ResumeMovement(__instance, true);
        }
        private static void Revived(Character __instance, bool __state) {
            if (__instance.Removed || __instance.IsDead) return;
            VehicleApproachService.Cancel(__instance);
            VehicleBoardingService.Cancel(__instance, false);
            VostokVehicleRiderComponent.ReleaseUnavailable(__instance);
            ResumeMovement(__instance, true);
#if CLIENT
            if (Character.Controlled == null && ReferenceEquals(GameMain.Client?.Character, __instance)) Character.Controlled = __instance;
#endif
        }

#if CLIENT
        private static void ChangingLocalOwner(out Character __state) => __state = Character.Controlled;
        private static void LocalOwnerChanged(Character __state) => Transfer(__state, Character.Controlled);
#else
        private static void ChangingRemoteOwner(Client __0, out Character __state) => __state = __0?.Character;
        private static void RemoteOwnerChanged(Client __0, Character __state) => Transfer(__state, __0?.Character);
#endif

        private static void BeforeControl(Character __instance, out uint __state) {
            uint active = features;
            __state = 0;
            if ((active & CinematicBit) != 0) CinematicActors.BeforeControl(__instance);
#if CLIENT
            if (!ReferenceEquals(__instance, Character.Controlled)) return;
            if (!__instance.IsDead && __instance.AnimController is { Invalid: false } controlledAnim && !HumanoidPoseDriver.IsDriven(__instance)) {
                if (controlledAnim.overrideTargetMovement.HasValue) controlledAnim.overrideTargetMovement = null;
                if (controlledAnim.SimplePhysicsEnabled) controlledAnim.SimplePhysicsEnabled = false;
                if (controlledAnim.Collider is { Removed: false, Enabled: false }) controlledAnim.Collider.Enabled = true;
            }
#else
            if (!__instance.IsDead && __instance.AnimController is { Invalid: false } serverAnim && !HumanoidPoseDriver.IsDriven(__instance) &&
                !__instance.IsBot && serverAnim.overrideTargetMovement.HasValue) {
                serverAnim.overrideTargetMovement = null;
            }
#endif
            if ((active & StaminaBit) != 0 && StaminaSim.Eligible(__instance)) __state |= StaminaBit;
            if ((active & BlinkBit) != 0 && BlinkSim.Eligible(__instance)) __state |= BlinkBit;
#if CLIENT
            if ((__state & StaminaBit) != 0) StaminaModule.ControlPrefixKernel(__instance);
#else
            if (__state == 0) return;
            int slot = CharacterRuntime.Slots.SlotFor(__instance, out _);
            if (slot < 0) { __state = 0; return; }
            __state |= ((uint)slot + 1) << 2;
            if ((__state & StaminaBit) != 0) StaminaModule.ControlPrefixKernel(__instance, slot, CharacterRuntime.Slots.Generation(slot));
#endif
        }

        private static void AfterControl(Character __instance, float __0, uint __state) {
            if ((features & CinematicBit) != 0) CinematicActors.AfterControl(__instance);
            if (__state == 0 || __0 <= 0) return;
#if CLIENT
            if ((__state & StaminaBit) != 0) StaminaModule.ControlPostfixKernel(__instance, __0);
            if ((__state & BlinkBit) != 0) BlinkModule.ControlPostfixKernel(__instance, __0);
#else
            int slot = (int)(__state >> 2) - 1;
            uint generation = CharacterRuntime.Slots.Generation(slot);
            NetworkConnection owner = OwnerConnection.Of(__instance, slot, generation);
            if ((__state & StaminaBit) != 0) StaminaModule.ControlPostfixKernel(__instance, __0, slot, generation, owner);
            if ((__state & BlinkBit) != 0) BlinkModule.ControlPostfixKernel(__instance, __0, slot, generation, owner);
#endif
        }
    }
}
