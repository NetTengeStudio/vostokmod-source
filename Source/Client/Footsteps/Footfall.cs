using System;
using System.Collections.Generic;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Footsteps {
    /// <summary>
    /// Hysteretic stanceWeight-synchronized snow footstep trigger gate (zero false triggers in air or while standing).
    /// Public for direct offline invariant testing in VostokSnowVerify.
    /// </summary>
    public struct SnowFootstepGate {
        public const float PlantStanceThreshold = 0.45f;
        public const float UnplantStanceThreshold = 0.22f;
        public const float MinWalkSpeed = 0.22f;
        public const float MinStrideDelta = 0.26f;
        public const float LandingDownSpeed = 0.70f;
        public const float MinLimbInterval = 0.42f;
        public const float MinCharInterval = 0.24f;
        public const float MinUnplantDuration = 0.10f;

        public bool Initialized;
        public bool Planted;
        public float LastStepTime;
        public float LastStepX;
        public float UnplantSince;

        public bool Update(
            float now, float soleX, float stanceWeight, float colliderVx, float targetMoveX, float downSpeed,
            bool onGround, bool onSnow, bool landedNow, ref float lastCharStepTime, out bool isLanding) {
            isLanding = false;
            if (!Initialized) {
                Initialized = true;
                Planted = onSnow && onGround && stanceWeight >= PlantStanceThreshold;
                LastStepX = soleX;
                LastStepTime = -10f;
                UnplantSince = float.NaN;
                return false;
            }

            // Re-arm only after sustained unplant (debounces 1-2 tick Farseer OnGround / stanceWeight jitter).
            bool wantsUnplant = !onGround || !onSnow || stanceWeight < UnplantStanceThreshold;
            if (wantsUnplant) {
                if (Planted) {
                    if (float.IsNaN(UnplantSince) || now < UnplantSince) { UnplantSince = now; }
                    if (now - UnplantSince >= MinUnplantDuration) {
                        Planted = false;
                        UnplantSince = float.NaN;
                    }
                }
                if (!onSnow || !onGround) { return false; }
            }
            else {
                UnplantSince = float.NaN;
            }

            if (Planted || !onSnow) { return false; }

            bool landing = landedNow && stanceWeight >= PlantStanceThreshold;
            bool moving = MathF.Abs(colliderVx) >= MinWalkSpeed || MathF.Abs(targetMoveX) >= 0.10f;
            bool movedEnough = MathF.Abs(soleX - LastStepX) >= MinStrideDelta;
            bool walkPlant = onGround && stanceWeight >= PlantStanceThreshold && moving && movedEnough;

            if (!landing && !walkPlant) { return false; }

            Planted = true;
            UnplantSince = float.NaN;
            LastStepX = soleX;
            isLanding = landing;

            float limbElapsed = now - LastStepTime;
            float charElapsed = now - lastCharStepTime;
            if ((limbElapsed >= 0f && limbElapsed < MinLimbInterval) ||
                (charElapsed >= 0f && charElapsed < MinCharInterval)) {
                return false;
            }

            LastStepTime = now;
            lastCharStepTime = now;
            return true;
        }

        public void ResetUnplanted() {
            Planted = false;
            UnplantSince = float.NaN;
        }
    }

    internal readonly struct DeferredFootstepEvent {
        internal readonly FootstepMaterial Material;
        internal readonly bool Running;
        internal readonly Vector2 WorldPosition;
        internal readonly Hull Hull;
        internal readonly float Depth;
        internal readonly float Compaction;
        internal readonly float Sinkage;

        internal DeferredFootstepEvent(
            FootstepMaterial material, bool running, Vector2 worldPosition, Hull hull,
            float depth, float compaction, float sinkage) {
            Material = material;
            Running = running;
            WorldPosition = worldPosition;
            Hull = hull;
            Depth = depth;
            Compaction = compaction;
            Sinkage = sinkage;
        }
    }

    public static class Footfall {
        private const float FloodedMargin = 5.0f, MinLimbInterval = .13f;
        internal const int PendingAudioCapacity = 64;
        private const int PendingAudioMask = PendingAudioCapacity - 1;

        private sealed class CharacterFootAudio {
            public SnowFootstepGate Left;
            public SnowFootstepGate Right;
            public float LastAnyStepTime = -10f;
            public int LastSeenTick;

            public void Reset() {
                Left = default;
                Right = default;
                LastAnyStepTime = -10f;
                LastSeenTick = 0;
            }
        }

        private static readonly Dictionary<Character, CharacterFootAudio> audioStates = new(64);
        private static readonly Stack<CharacterFootAudio> audioPool = new(64);
        private static readonly List<Character> pruneBuffer = new(32);
        private static readonly DeferredFootstepEvent[] pendingAudio = new DeferredFootstepEvent[PendingAudioCapacity];
        private static int pendingHead;
        private static int pendingTail;
        private static int pendingCount;
        private static int tickCounter;

        internal static int PendingAudioCount => pendingCount;
        internal static long EnqueuedAudioCount { get; private set; }
        internal static long DrainedAudioCount { get; private set; }
        internal static long DroppedAudioCount { get; private set; }

        static Footfall() {
            for (int i = 0; i < 32; i++) { audioPool.Push(new CharacterFootAudio()); }
        }

        private static CharacterFootAudio RentAudioState() =>
            audioPool.Count > 0 ? audioPool.Pop() : new CharacterFootAudio();

        private static void ReturnAudioState(CharacterFootAudio state) {
            if (state == null) { return; }
            state.Reset();
            if (audioPool.Count < 64) { audioPool.Push(state); }
        }

        internal static bool EnqueueAudio(in DeferredFootstepEvent ev) {
            if (pendingCount >= PendingAudioCapacity) {
                pendingHead = (pendingHead + 1) & PendingAudioMask;
                pendingCount--;
                DroppedAudioCount++;
            }
            pendingAudio[pendingTail] = ev;
            pendingTail = (pendingTail + 1) & PendingAudioMask;
            pendingCount++;
            EnqueuedAudioCount++;
            return true;
        }

        internal static bool TryDequeueAudio(out DeferredFootstepEvent ev) {
            if (pendingCount <= 0) {
                ev = default;
                return false;
            }
            ev = pendingAudio[pendingHead];
            pendingAudio[pendingHead] = default;
            pendingHead = (pendingHead + 1) & PendingAudioMask;
            pendingCount--;
            DrainedAudioCount++;
            return true;
        }

        internal static int DrainDeferredAudio() {
            int drained = 0;
            while (TryDequeueAudio(out DeferredFootstepEvent ev)) {
                if (ev.Hull is { Removed: true }) { continue; }
                if (FootstepAudio.Audible(ev.WorldPosition)) {
                    FootstepAudio.Play(
                        ev.Material,
                        ev.Running,
                        ev.WorldPosition,
                        ev.Hull,
                        ev.Depth,
                        ev.Compaction,
                        ev.Sinkage);
                }
                drained++;
            }
            return drained;
        }

        internal static void ClearDeferredAudio() {
            Array.Clear(pendingAudio);
            pendingHead = 0;
            pendingTail = 0;
            pendingCount = 0;
        }

        internal static void ResetAudioCounters() {
            EnqueuedAudioCount = 0;
            DrainedAudioCount = 0;
            DroppedAudioCount = 0;
        }

        public static void Reset() {
            foreach (CharacterFootAudio track in audioStates.Values) { ReturnAudioState(track); }
            audioStates.Clear();
            pruneBuffer.Clear();
            ClearDeferredAudio();
            tickCounter = 0;
        }

        internal static void OnSnowFootTick(
            Character character, Limb foot, Vec2 sole, float stanceWeight,
            float depth, float compaction, float sinkage,
            float colliderVx, float downSpeed, bool inSnowBand, bool landedNow) {
            if (character == null || foot == null || foot.Removed || foot.IsSevered) { return; }
            if (!character.IsHumanoid || !PlayView.Active(character)) { return; }
            bool isLeft = foot.type == LimbType.LeftFoot;
            if (!isLeft && foot.type != LimbType.RightFoot) { return; }

            if (!audioStates.TryGetValue(character, out CharacterFootAudio track)) {
                track = RentAudioState();
                audioStates.Add(character, track);
            }
            track.LastSeenTick = ++tickCounter;
            if ((tickCounter & 255) == 0 && audioStates.Count > 16) { PruneStale(); }

            ref SnowFootstepGate gate = ref (isLeft ? ref track.Left : ref track.Right);
            AnimController anim = character.AnimController;
            if (anim == null || character.IsKnockedDownOrRagdolled || !character.CanMove || Submerged(character, foot)) {
                gate.ResetUnplanted();
                return;
            }

            Vector2 sampleWorld = new Vector2(sole.X * WeatherService.UnitsPerMetre, sole.Y * WeatherService.UnitsPerMetre) + WeatherMap.Frame;
            SnowFooting footing = (inSnowBand && depth >= SnowContactModel.DustingDepth)
                ? new SnowFooting(depth, compaction, depth * (1f - compaction), sinkage)
                : SnowFooting.Bare;
            bool indoor = WeatherService.IndoorAt(sampleWorld + new Vector2(0, 30));
            FootstepMaterial material = FootstepMaterials.Of(
                FootstepFloor.Tag(character),
                FootstepFloor.Under(character),
                footing.Contact,
                indoor);
            bool onSnow = inSnowBand && (material is FootstepMaterial.Snow or FootstepMaterial.DeepSnow);

            float now = (float)Timing.TotalTime;
            bool fired = gate.Update(
                now, sole.X, stanceWeight, colliderVx, anim.TargetMovement.X, downSpeed,
                anim.OnGround, onSnow, landedNow, ref track.LastAnyStepTime, out bool isLanding);
            if (!fired) { return; }

            // Defer vanilla SoundChannel allocation out of Contacts/SnowAudio hot path; drained in WeatherClient.Step.
            EnqueueAudio(new DeferredFootstepEvent(
                material,
                isLanding || anim.IsMovingFast,
                sampleWorld,
                character.CurrentHull,
                footing.Depth,
                footing.Compaction,
                footing.Sinkage));
            foot.LastImpactSoundTime = now;
            if (Vostok.Diagnostics.SnowLiveTrace.Active) {
                Vostok.Diagnostics.SnowLiveTrace.Write("footstep.audio",
                    $"actor={character.ID} limb={foot.type} material={material} sw={stanceWeight:F2} depth={footing.Depth:F3} compaction={footing.Compaction:F3} sink={footing.Sinkage:F3} land={isLanding}");
            }
        }

        private static void PruneStale() {
            pruneBuffer.Clear();
            foreach (var kv in audioStates) {
                if (kv.Key.Removed || !kv.Key.Enabled || kv.Key.IsDead || tickCounter - kv.Value.LastSeenTick > 600) {
                    pruneBuffer.Add(kv.Key);
                }
            }
            for (int i = 0; i < pruneBuffer.Count; i++) {
                if (audioStates.Remove(pruneBuffer[i], out CharacterFootAudio removed)) {
                    ReturnAudioState(removed);
                }
            }
        }

        public static bool Intercept(Limb limb) {
            if (limb == null || limb.Removed || limb.IsSevered) { return false; }
            Character character = limb.character;
            if (character == null || !character.IsHumanoid || !PlayView.Active(character)) { return false; }
            bool isFoot = limb.type is LimbType.LeftFoot or LimbType.RightFoot;
            bool snowActive = WeatherService.Active && SnowRuntime.Ready;
            bool standingOnSnowSupport = snowActive &&
                character.AnimController != null && SnowContacts.OwnsSupportBody(character.AnimController.floorFixture?.Body);
            if (!isFoot) {
                if (!character.IsKnockedDownOrRagdolled &&
                    limb.type is LimbType.LeftLeg or LimbType.RightLeg or LimbType.LeftThigh or LimbType.RightThigh or LimbType.Waist or LimbType.Torso &&
                    (standingOnSnowSupport || (snowActive &&
                        ResolveFooting(character, limb, standingOnSnowSupport, out _).Contact != SnowContact.None))) {
                    return true;
                }
                return false;
            }
            if (Submerged(character, limb)) { return false; }

            // When snow contact tracking owns this character, suppress vanilla PlayImpactSound on snow decks & drifts
            // so footsteps trigger exclusively from synchronized stanceWeight touchdown (zero vanilla duplication, zero
            // mid-air false triggers, zero metal clanks on snow drifts).
            if (snowActive && !character.IsKnockedDownOrRagdolled && character.CanMove &&
                !SnowContacts.ExemptCharacter(character, character.AnimController) &&
                WeatherService.InZone(character.WorldPosition)) {
                if (standingOnSnowSupport) {
                    return true;
                }
                if (SnowContacts.TryFootStage1Telemetry(character, limb.type, out FootStage1Telemetry tel) &&
                    tel.HBack >= SnowContactModel.DustingDepth) {
                    Vector2 telWorld = new Vector2(tel.Sole.X * WeatherService.UnitsPerMetre, tel.Sole.Y * WeatherService.UnitsPerMetre) + WeatherMap.Frame;
                    if (!WeatherService.IndoorAt(telWorld + new Vector2(0, 30)) &&
                        (!tel.OnGround || tel.Sole.Y <= tel.GroundY + tel.HBack + 0.14f)) {
                        return true;
                    }
                }
            }

            if (!FootstepAudio.Audible(limb.WorldPosition)) { return true; }
            float now = (float)Timing.TotalTime;
            float elapsed = now - limb.LastImpactSoundTime;
            if (elapsed >= 0f && elapsed < MinLimbInterval) { return true; }

            SnowFooting footing = ResolveFooting(character, limb, standingOnSnowSupport, out Vector2 sampleWorld);
            FootstepMaterial material = FootstepMaterials.Of(
                FootstepFloor.Tag(character),
                FootstepFloor.Under(character),
                footing.Contact,
                WeatherService.IndoorAt(sampleWorld + new Vector2(0, 30)));
            bool onSnow = material is FootstepMaterial.Snow or FootstepMaterial.DeepSnow;
            if (onSnow) {
                // Suppress airborne/unregistered vanilla snow impact if character is in the air;
                // otherwise fall back only for exempt/non-tracked actors.
                if (character.AnimController != null && !character.AnimController.OnGround) { return true; }
                if (snowActive && !character.IsKnockedDownOrRagdolled && character.CanMove &&
                    !SnowContacts.ExemptCharacter(character, character.AnimController) &&
                    WeatherService.InZone(character.WorldPosition)) {
                    return true;
                }
            }
            if (!onSnow && FootstepGear.Suppresses(limb)) {
                limb.LastImpactSoundTime = now;
                return false;
            }

            FootstepAudio.Play(
                material,
                character.AnimController.IsMovingFast,
                sampleWorld,
                character.CurrentHull,
                footing.Depth,
                footing.Compaction, footing.Sinkage);
            if (!onSnow) { FootstepGear.PlayWorn(limb); }
            limb.LastImpactSoundTime = now;
            return true;
        }

        private static SnowFooting ResolveFooting(Character character, Limb limb, bool standingOnSnowSupport, out Vector2 sampleWorld) {
            sampleWorld = limb.WorldPosition;
            if (!WeatherService.Active || !SnowRuntime.Ready) { return SnowFooting.Bare; }
            if (SnowContacts.TryFootStage1Telemetry(character, limb.type, out FootStage1Telemetry tel) &&
                tel.HBack >= SnowContactModel.DustingDepth &&
                tel.Sole.Y <= tel.GroundY + tel.HBack + 0.04f &&
                tel.Sole.Y >= tel.GroundY - 0.18f) {
                sampleWorld = new Vector2(tel.Sole.X * WeatherService.UnitsPerMetre, tel.Sole.Y * WeatherService.UnitsPerMetre) + WeatherMap.Frame;
                if (SnowContacts.TryFootState(character, limb.type, out _, out SnowFooting cached) && cached.Contact != SnowContact.None) {
                    return cached;
                }
            }
            Vec2 probe = WeatherMap.Local(sampleWorld);
            if (limb.body?.FarseerBody is { Enabled: true } body) {
                Vector2 offset = (character.Submarine?.Position ?? Vector2.Zero) - WeatherMap.Frame;
                if (SnowContacts.ReadBodySole(body, offset, WeatherService.UnitsPerMetre, out Vec2 sole, out _, out _, out _)) {
                    probe = sole;
                    sampleWorld = new Vector2(sole.X * WeatherService.UnitsPerMetre, sole.Y * WeatherService.UnitsPerMetre) + WeatherMap.Frame;
                }
            }
            SnowFooting direct = SnowRuntime.Footing(probe, .14f, character);
            if (direct.Contact != SnowContact.None) { return direct; }
            if (standingOnSnowSupport) {
                SnowFooting lower = SnowRuntime.Footing(new Vec2(probe.X, probe.Y - .10f), .14f);
                if (lower.Contact != SnowContact.None) { return lower; }
            }
            return SnowFooting.Bare;
        }

        private static bool Submerged(Character character, Limb limb) {
            if (limb.InWater) { return true; }
            Hull hull = character.CurrentHull;
            if (hull == null) { return false; }
            float floor = hull.Rect.Y - hull.Rect.Height;
            return hull.Surface > floor + FloodedMargin &&
                limb.SimPosition.Y < ConvertUnits.ToSimUnits(floor) + limb.body.GetMaxExtent();
        }
    }
}
