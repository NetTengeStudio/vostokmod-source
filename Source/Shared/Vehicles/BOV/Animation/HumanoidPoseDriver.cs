using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Vehicles.Animation;

internal static class HumanoidPoseDriver
{
    private static int conflicts, snaps;
    internal static string Diagnostics => $"conflicts={conflicts} snaps={snaps}";

    private struct BodyState
    {
        internal BodyType Type;
        internal bool Enabled, PhysicalEnabled;
        internal Category Mask;
        internal Category Categories;
        internal bool Bullet;
    }

    private struct HeldEquipment { internal Item Item; internal Holdable Grip; }

    private sealed class Binding
    {
        internal Character Character;
        internal HumanoidAnimController Controller;
        internal IHumanoidPoseSource Source;
        internal readonly HumanoidRig Rig = new();
        internal HumanoidPose Pose, Target;
        internal bool HasPose;
        internal float BlendAge;
        internal bool Truck;
        internal SecondOrderVector2 RootDyn, SupportDyn;
        internal readonly float[] JointVelocity = new float[(int)HumanoidBone.Count];
        internal SecondOrderVector2 TorsoDyn, LeftHandDyn, RightHandDyn, LeftFootDyn, RightFootDyn;
        internal SecondOrderAngle TorsoAngleDyn, WaistAngleDyn, HeadAngleDyn;
        internal PhysicsBody SimFrame;
        internal Vector2 PrevSimFramePos;
        internal float PrevSimFrameRot;
        internal readonly BoneTransform[] PreviousSolved = new BoneTransform[(int)HumanoidBone.Count];
        internal float LastStepDt;
        internal int ColliderIndex;
        internal bool WasSimple, WasLevitating;
        internal BodyState[] Colliders = Array.Empty<BodyState>();
        internal Limb[] Limbs = Array.Empty<Limb>();
        internal BodyState[] LimbStates = Array.Empty<BodyState>();
        internal bool[] ReleasedLimbs = Array.Empty<bool>();
        internal readonly BoneTransform[] Solved = new BoneTransform[(int)HumanoidBone.Count];
        internal HeldEquipment RightEquipment, LeftEquipment;
        internal readonly Vector2[] ItemHandles = new Vector2[2];
        internal bool HasSolved;
        internal int SkeletonVersion;
#if CLIENT
        internal PhysicsBody DrawFrame;
        internal Vector2 FramePosition;
        internal float FrameRotation;
        internal RotorcraftRuntime CabinRotor;
        internal Vector3 CabinSeat;
        internal readonly BoneTransform[] DrawFrom = new BoneTransform[(int)HumanoidBone.Count];
        internal readonly BoneTransform[] DrawTo = new BoneTransform[(int)HumanoidBone.Count];
        internal PhysicsBody RightItemBody, LeftItemBody;
        internal BoneTransform RightItemFrom, RightItemTo, LeftItemFrom, LeftItemTo;
#endif
    }

#if CLIENT
    private struct DrivenBodyRef
    {
        internal Binding Binding;
        internal int BoneIndex;
        internal byte ItemSlot;
    }
    private static readonly Dictionary<PhysicsBody, DrivenBodyRef> DrivenBodies = new(128);
#endif

    private sealed class HandoverState
    {
        internal HumanoidAnimController Controller;
        internal float Age;
        internal float Duration;
        internal readonly float[] RelativeAngles = new float[(int)HumanoidBone.Count];
        internal readonly bool[] Valid = new bool[(int)HumanoidBone.Count];
    }

    private static readonly Core.OwnerStateStore<Character, Binding> Bindings = new();
    private static readonly Core.OwnerStateStore<Character, HandoverState> Handovers = new();

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateAnim", new[] { typeof(float) }),
            prefix: new HarmonyMethod(typeof(HumanoidPoseDriver), nameof(NativeAnimation)),
            postfix: new HarmonyMethod(typeof(HumanoidPoseDriver), nameof(HandoverAnimationPostfix)));
        foreach (string method in new[] { "CheckDistFromCollider", "UpdateCollisionCategories", "CheckBodyInRest" })
            harmony.Patch(AccessTools.Method(typeof(Ragdoll), method) ?? throw new MissingMethodException(typeof(Ragdoll).FullName, method),
                prefix: new HarmonyMethod(typeof(HumanoidPoseDriver), nameof(NativeRagdollMovement)));
        harmony.Patch(AccessTools.Method(typeof(Ragdoll), "UpdateNetPlayerPosition") ??
                throw new MissingMethodException(typeof(Ragdoll).FullName, "UpdateNetPlayerPosition"),
            prefix: new HarmonyMethod(typeof(HumanoidPoseDriver), nameof(NativeNetworkCorrection)));
#if CLIENT
        harmony.Patch(AccessTools.Method(typeof(Limb), nameof(Limb.Draw), new[] {
            typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch), typeof(Camera), typeof(Color?), typeof(bool) }),
            prefix: new HarmonyMethod(typeof(HumanoidPoseDriver), nameof(DrawLimb)));
        harmony.Patch(AccessTools.Method(typeof(PhysicsBody), nameof(PhysicsBody.UpdateDrawPosition), new[] { typeof(bool) }),
            prefix: new HarmonyMethod(typeof(HumanoidPoseDriver), nameof(BeforeBodyUpdateDrawPosition)));
#endif
    }

    private static bool NativeAnimation(HumanoidAnimController __instance) => NativeRagdollMovement(__instance);

    private static void HandoverAnimationPostfix(HumanoidAnimController __instance, float __0)
    {
        Character character = __instance?.Character;
        if (character == null || Handovers.Count == 0) return;
        int idx = Handovers.Index(character);
        if (idx < 0) return;
        HandoverState state = Handovers.At(idx);
        if (Find(character) != null)
        {
            conflicts++;
            Handovers.RemoveAt(idx);
            return;
        }
        if (!ReferenceEquals(state.Controller, __instance) || character.Removed || character.IsDead || character.IsRagdolled || character.Stun > 0f ||
            !float.IsFinite(__0) || __0 <= 0f
#if CLIENT
            || (GameMain.Client != null && !ReferenceEquals(character, Character.Controlled))
#endif
            )
        {
            Handovers.RemoveAt(idx);
            return;
        }
        state.Age += MathF.Min(__0, 0.05f);
        if (state.Age >= state.Duration)
        {
            Handovers.RemoveAt(idx);
            return;
        }
        float remaining = 1f - state.Age / state.Duration;
        float weight = remaining * remaining;
        Limb torso = __instance.GetLimb(LimbType.Torso) ?? __instance.MainLimb;
        if (torso?.body == null) return;
        float torsoRot = torso.body.Rotation;
        Limb[] limbs = __instance.Limbs;
        if (limbs == null) return;
        for (int i = 0; i < limbs.Length; i++)
        {
            Limb limb = limbs[i];
            if (limb is not { Removed: false, IsSevered: false, body: { } body } || !HumanoidRig.TryMap(limb.type, out HumanoidBone bone)) continue;
            int b = (int)bone;
            if (!state.Valid[b] || bone == HumanoidBone.Torso) continue;
            float desired = torsoRot + state.RelativeAngles[b];
            body.SmoothRotate(desired, 6f * weight * MathF.Max(0.25f, limb.Mass), wrapAngle: true);
        }
    }
    private static bool NativeRagdollMovement(Ragdoll __instance) => __instance.Character.IsDead ||
        Find(__instance.Character) is not { } binding || !ReferenceEquals(binding.Controller, __instance);

    private static bool NativeNetworkCorrection(Ragdoll __instance)
    {
        Character character = __instance.Character;
        if (NativeRagdollMovement(__instance)) return true;
        DrainNetworkHistory(character);
        return false;
    }

    private static void DrainNetworkHistory(Character character)
    {
#if CLIENT
        if (character == null || GameMain.Client == null) return;
        if (character == GameMain.Client.Character)
        {
            character.MemLocalState.Clear();
            character.MemState.Clear();
        }
        else if (character.MemState.Count > 1) character.MemState.RemoveRange(0, character.MemState.Count - 1);
#endif
    }

#if CLIENT
    private static bool BeforeBodyUpdateDrawPosition(PhysicsBody __instance, bool __0)
    {
        if (DrivenBodies.Count == 0 || !DrivenBodies.TryGetValue(__instance, out DrivenBodyRef driven)) return true;
        Binding binding = driven.Binding;
        if (binding.DrawFrame is not { Removed: false } frame || !binding.HasPose) return true;
        BoneTransform from, to;
        if (driven.ItemSlot == 1) { from = binding.RightItemFrom; to = binding.RightItemTo; }
        else if (driven.ItemSlot == 2) { from = binding.LeftItemFrom; to = binding.LeftItemTo; }
        else { from = binding.DrawFrom[driven.BoneIndex]; to = binding.DrawTo[driven.BoneIndex]; }
        if (!to.Valid) return true;
        RenderFrame(binding, frame, out Vector2 origin, out float rotation);
        float blend = __0 && from.Valid ? (float)Timing.Alpha : 1f;
        Vector2 relative = Vector2.Lerp(from.Position, to.Position, blend);
        (float sine, float cosine) = MathF.SinCos(rotation);
        Vector2 local = ConvertUnits.ToDisplayUnits(new Vector2(relative.X * cosine - relative.Y * sine, relative.X * sine + relative.Y * cosine));
        __instance.drawPosition = origin + local - (__instance.Submarine?.DrawPosition ?? Vector2.Zero);
        __instance.drawRotation = rotation + from.Angle + MathHelper.WrapAngle(to.Angle - from.Angle) * blend;
        return false;
    }

    private static void RegisterLimbBodies(Binding binding)
    {
        for (int i = 0; i < binding.Limbs.Length; i++)
        {
            Limb limb = binding.Limbs[i];
            if (limb is not { Removed: false, IsSevered: false, body: { } body }) continue;
            int bone = HumanoidRig.TryMap(limb.type, out HumanoidBone mapped) ? (int)mapped : (int)HumanoidBone.Torso;
            DrivenBodies[body] = new DrivenBodyRef { Binding = binding, BoneIndex = bone, ItemSlot = 0 };
        }
    }

    private static void UnregisterBodies(Binding binding)
    {
        if (binding.RightItemBody != null) { RemoveIfOwned(binding.RightItemBody, binding); binding.RightItemBody = null; }
        if (binding.LeftItemBody != null) { RemoveIfOwned(binding.LeftItemBody, binding); binding.LeftItemBody = null; }
        for (int i = 0; i < binding.Limbs.Length; i++)
            if (binding.Limbs[i]?.body is { } body) RemoveIfOwned(body, binding);
    }

    private static void RemoveIfOwned(PhysicsBody body, Binding binding)
    {
        if (DrivenBodies.TryGetValue(body, out DrivenBodyRef existing) && ReferenceEquals(existing.Binding, binding))
            DrivenBodies.Remove(body);
    }

    private static void UpdateHeldItemDrawRef(Binding binding, byte slot, ref PhysicsBody trackedBody, ref BoneTransform from, ref BoneTransform to,
        Item held, bool keepPrevious, Vector2 framePosition, float frameRotation, Matrix inverse)
    {
        PhysicsBody body = held is { Removed: false, body: { Removed: false } b } ? b : null;
        if (!ReferenceEquals(trackedBody, body))
        {
            if (trackedBody != null) RemoveIfOwned(trackedBody, binding);
            trackedBody = body;
            from = to = default;
            if (body != null) DrivenBodies[body] = new DrivenBodyRef { Binding = binding, BoneIndex = 0, ItemSlot = slot };
        }
        if (body == null || binding.DrawFrame == null) return;
        Vector2 worldSim = body.SimPosition + (body.Submarine?.SimPosition ?? Vector2.Zero);
        BoneTransform previous = to;
        to = new BoneTransform {
            Position = Vector2.Transform(worldSim - framePosition, inverse),
            Angle = MathHelper.WrapAngle(body.Rotation - frameRotation),
            Valid = true
        };
        from = keepPrevious && previous.Valid ? previous : to;
    }

    private static void RenderFrame(Binding binding, PhysicsBody frame, out Vector2 origin, out float rotation)
    {
        frame.UpdateDrawPosition();
        origin = frame.DrawPosition;
        rotation = frame.DrawRotation;
        if (binding.CabinRotor is not { } rotor) return;
        Attitude attitude = rotor.PresentationAttitude((float)Timing.Alpha);
        Vector3 seat = attitude.ToWorld(binding.CabinSeat) * rotor.WorldScale;
        origin += ConvertUnits.ToDisplayUnits(new Vector2(seat.X, seat.Y));
        rotation = attitude.ScreenTilt;
    }

    private static bool DrawLimb(Limb __instance) =>
        Find(__instance.character) is not { HasPose: true } binding || IsVisible(binding, __instance);

#endif

    internal static bool IsDriven(Character character) => Find(character) != null;

    internal static bool DrawsBehindVehicle(Character character) => Find(character) is { HasPose: true, Pose.BehindVehicle: true };

    internal static bool TryGetClipPlane(Character character, out Vector2 origin, out Vector2 normal)
    {
        if (Find(character) is { HasPose: true, Pose.Clipped: true } binding)
        {
            origin = binding.Pose.ClipOrigin;
            normal = binding.Pose.ClipNormal;
#if CLIENT
            if (binding.DrawFrame is { Removed: false } frame)
            {
                RenderFrame(binding, frame, out Vector2 renderOrigin, out float renderRotation);
                Matrix rotation = Matrix.CreateRotationZ(renderRotation - binding.FrameRotation);
                origin = renderOrigin + Vector2.Transform(origin - ConvertUnits.ToDisplayUnits(binding.FramePosition), rotation);
                normal = Vector2.TransformNormal(normal, rotation);
            }
#endif
            return true;
        }
        origin = normal = default;
        return false;
    }

    internal static void Acquire(Character character, IHumanoidPoseSource source)
    {
        if (character?.AnimController is not HumanoidAnimController anim || source == null || character.Removed) return;
        Binding binding = Find(character);
        if (binding != null)
        {
            if (binding.Source != source)
            {
                // Seamless handoff between pose sources (e.g. boarding -> seated): preserve solved IK
                // continuity and spring states so there is ZERO 1-frame snap or render pop.
                binding.Source = source;
                if (!binding.Truck) binding.BlendAge = binding.HasPose ? BlendInSeconds * 0.55f : 0f;
            }
            return;
        }
        int handoverIdx = Handovers.Index(character);
        if (handoverIdx >= 0) Handovers.RemoveAt(handoverIdx);
        // Capture the active rig. Off-screen simple physics disables the limb bodies,
        // and PhysEnabled returns the effective state, not the underlying flag.
        binding = new Binding { Character = character, Controller = anim, Source = source, ColliderIndex = anim.ColliderIndex,
            Truck = C4310Passage.IsTruck(source.Frame(character)),
            WasSimple = anim.SimplePhysicsEnabled, WasLevitating = anim.levitatingCollider };
        if (binding.WasSimple) anim.SimplePhysicsEnabled = false;
        anim.levitatingCollider = false;
        List<PhysicsBody> colliders = anim.collider;
        binding.Colliders = new BodyState[colliders?.Count ?? 0];
        for (int i = 0; i < binding.Colliders.Length; i++) binding.Colliders[i] = Capture(colliders[i]);
        binding.Limbs = anim.Limbs;
        binding.LimbStates = new BodyState[binding.Limbs.Length];
        binding.ReleasedLimbs = new bool[binding.Limbs.Length];
        for (int i = 0; i < binding.Limbs.Length; i++) binding.LimbStates[i] = Capture(binding.Limbs[i]?.body);
        Bindings.GetOrAdd(character) = binding;
#if CLIENT
        RegisterLimbBodies(binding);
#endif
        anim.ResetPullJoints();
        character.DisableImpactDamageTimer = MathF.Max(character.DisableImpactDamageTimer, .3f);
    }

    internal static void Release(Character character, IHumanoidPoseSource source)
    {
        int index = Bindings.Index(character);
        if (index < 0 || Bindings.At(index).Source != source) return;
        Binding binding = Bindings.At(index);
        Bindings.RemoveAt(index);
        Restore(binding);
    }

    internal static void ReleaseAll()
    {
        for (int i = Bindings.Count - 1; i >= 0; i--)
        {
            Binding binding = Bindings.At(i);
            Bindings.RemoveAt(i);
            Restore(binding);
        }
        Handovers.Clear();
        LivingCrewMotion.Reset();
        conflicts = snaps = 0;
#if CLIENT
        DrivenBodies.Clear();
#endif
    }

    internal static void Apply(float deltaTime)
    {
        if (!float.IsFinite(deltaTime) || deltaTime <= 0) return;
        Span<BoneTransform> bones = stackalloc BoneTransform[(int)HumanoidBone.Count];
        for (int i = Bindings.Count - 1; i >= 0; i--)
        {
            if (i >= Bindings.Count) continue;
            Binding binding = Bindings.At(i);
            if (ApplyBinding(binding, deltaTime, bones, false)) continue;
            int index = Bindings.Index(binding.Character);
            if (index < 0 || !ReferenceEquals(Bindings.At(index), binding)) continue;
            Bindings.RemoveAt(index); Restore(binding);
        }
    }

    internal static bool Commit(Character character, IHumanoidPoseSource source, float deltaTime)
    {
        Binding binding = Find(character);
        if (binding == null || binding.Source != source || !(deltaTime > 0f) || !float.IsFinite(deltaTime)) return false;
        Span<BoneTransform> bones = stackalloc BoneTransform[(int)HumanoidBone.Count];
        return ApplyBinding(binding, deltaTime, bones, true);
    }

    private static bool ApplyBinding(Binding binding, float deltaTime, Span<BoneTransform> bones, bool commit)
    {
        Character character = binding.Character;
        if (character is not { Removed: false, IsDead: false, AnimController: HumanoidAnimController anim } || anim.Collider == null ||
            !ReferenceEquals(anim.Limbs, binding.Limbs) || !binding.Rig.Bind(anim))
        { return false; }
        HumanoidPose target = binding.Target;
        if (!binding.Source.Evaluate(character, binding.Rig.Skeleton, deltaTime, ref target))
        { return false; }
        // Flip mirrors the native arm and leg bodies immediately. Read their
        // transforms and velocities while they still match the last drawn pose.
        if (binding.Truck && !binding.HasPose)
        {
            binding.Pose = Seed(anim, in target);
            SeedDynamics(binding, anim, in binding.Pose);
        }
        if (target.Direction != 0 && MathF.Sign(target.Direction) != MathF.Sign(anim.Dir))
        {
            anim.Flip();
            binding.Rig.Bind(anim);
            binding.HasSolved = false;
            if (!binding.Source.Evaluate(character, binding.Rig.Skeleton, deltaTime, ref target))
            { return false; }
        }
        if (character.DisabledByEvent) return false;
        if (binding.Rig.SetHipFlexion(anim, target.ExtendedHipFlexion))
        {
            binding.Rig.Bind(anim);
            binding.HasSolved = false;
            if (!binding.Source.Evaluate(character, binding.Rig.Skeleton, deltaTime, ref target)) return false;
        }
        if (target.Rejected) return false;
        if (!character.Enabled) character.Enabled = true;
        if (anim.SimplePhysicsEnabled) anim.SimplePhysicsEnabled = false;
        binding.Target = target;
        if (!binding.Truck && !binding.HasPose)
        {
            binding.Pose = Seed(anim, in target);
            SeedDynamics(binding, anim, in binding.Pose);
        }
        binding.BlendAge += deltaTime;
        HumanoidPose pose = commit && !binding.Truck ? target : Blend(binding, in target, deltaTime);
        if (binding.Truck && commit) pose.Collider = target.Collider;
        binding.Pose = pose;
        binding.HasPose = true;
        anim.TargetDir = anim.Direction;
        anim.TargetMovement = Vector2.Zero;
        if (binding.SkeletonVersion != binding.Rig.Skeleton.Version) { binding.SkeletonVersion = binding.Rig.Skeleton.Version; binding.HasSolved = false; }
        HumanoidPoseSolver.Solve(binding.Rig.Skeleton, in pose, bones,
            binding.HasSolved ? binding.Solved : ReadOnlySpan<BoneTransform>.Empty,
            (pose.FreeLimbAngularSpeed > 0 ? pose.FreeLimbAngularSpeed : FreeLimbAngularSpeed) * deltaTime);
        if (binding.Truck)
        {
            // The solver can change IK branch at full extension. Constrain rotations
            // in joint order and reconstruct centres from anchors to preserve bone lengths.
            // Contact IK solves an offset from the authored torso. When support
            // changes hands or feet, the unconstrained optimum can move by 24 cm
            // in one tick. Filter only this offset, leaving vehicle motion intact.
            Vector2 correction = bones[(int)HumanoidBone.Torso].Position - pose.Torso;
            Vector2 residual = binding.SupportDyn.Step(correction, deltaTime, in ClimbFootPos, 3f) - correction;
            for (int j = 0; j < bones.Length; j++) bones[j].Position += residual;
            HumanoidPoseSolver.TrackTruck(binding.Rig.Skeleton, bones, binding.Solved,
                binding.JointVelocity, deltaTime, in pose);
            if (binding.HasSolved && Vector2.DistanceSquared(binding.Solved[0].Position, bones[0].Position) > .25f)
                snaps++;
        }
        if (!binding.Truck && binding.BlendAge >= BlendInSeconds &&
            (pose.ContactTolerance > 0 && HumanoidPoseSolver.ContactError(binding.Rig.Skeleton, in pose, bones) > pose.ContactTolerance ||
             pose.LimitHead && (pose.ContactTolerance > 0 || pose.AuthoredTrajectory) && !HumanoidPoseSolver.CeilingClear(in pose, bones))) return false;
        if (binding.HasSolved) binding.Solved.CopyTo(binding.PreviousSolved, 0);
        else bones.CopyTo(binding.PreviousSolved);
        bones.CopyTo(binding.Solved);
        binding.LastStepDt = deltaTime;
        binding.HasSolved = true;
#if CLIENT
        bool keepPreviousFrame = false;
        Vector2 trackedFramePos = default;
        float trackedFrameRot = 0f;
        Matrix trackedFrameInverse = Matrix.Identity;
        Item frameItem = binding.Source.Frame(character);
        PhysicsBody drawFrame = frameItem?.body;
        if (drawFrame != null)
        {
            Vector2 framePosition = drawFrame.SimPosition + (drawFrame.Submarine?.SimPosition ?? Vector2.Zero);
            float frameRotation = drawFrame.Rotation;
            RotorcraftRuntime rotor = pose.Clipped && binding.Source is VostokVehicleRiderComponent ? frameItem.GetComponent<VostokVehicleComponent>()?.Rotor : null;
            bool keepPrevious = ReferenceEquals(drawFrame, binding.DrawFrame) && ReferenceEquals(binding.CabinRotor, rotor);
            keepPreviousFrame = keepPrevious;
            binding.CabinRotor = rotor;
            if (rotor != null && binding.Source is VostokVehicleRiderComponent rider)
            {
                binding.CabinSeat = rider.CabinSeatMetres();
                Vector3 seat = rotor.State.Attitude.ToWorld(binding.CabinSeat) * rotor.WorldScale;
                framePosition += new Vector2(seat.X, seat.Y);
                frameRotation = rotor.State.Attitude.ScreenTilt;
            }
            Matrix inverse = Matrix.CreateRotationZ(-frameRotation);
            trackedFramePos = framePosition; trackedFrameRot = frameRotation; trackedFrameInverse = inverse;
            for (int i = 0; i < bones.Length; i++)
            {
                ref readonly BoneTransform transform = ref bones[i];
                ref BoneTransform sample = ref binding.DrawTo[i];
                BoneTransform previous = sample;
                sample = transform;
                sample.Position = Vector2.Transform(transform.Position - framePosition, inverse);
                sample.Angle = MathHelper.WrapAngle(transform.Angle - frameRotation);
                binding.DrawFrom[i] = keepPrevious && previous.Valid ? previous : sample;
            }
            binding.FramePosition = framePosition;
            binding.FrameRotation = frameRotation;
        }
        binding.DrawFrame = drawFrame;
#endif
        anim.FindHull(ConvertUnits.ToDisplayUnits(pose.Collider), setSubmarine: true);
        Vector2 frame = character.Submarine?.SimPosition ?? Vector2.Zero;
        PlaceCollider(anim, in pose, frame);
        for (int n = 0; n < binding.Limbs.Length; n++)
        {
            Limb limb = binding.Limbs[n];
            if (limb is { Removed: false, IsSevered: true, body: { } severed })
            {
                if (!binding.ReleasedLimbs[n]) {
#if CLIENT
                    RemoveIfOwned(severed, binding);
#endif
                    Restore(severed, in binding.LimbStates[n], true, true, pose.Velocity);
                }
                binding.ReleasedLimbs[n] = true;
                continue;
            }
            if (limb is not { Removed: false, IsSevered: false, body: { } body }) continue;
            bool mapped = HumanoidRig.TryMap(limb.type, out HumanoidBone bone) && bones[(int)bone].Valid;
            ref BoneTransform transform = ref bones[mapped ? (int)bone : (int)HumanoidBone.Torso];
            bool collides = mapped && (pose.CollidingBones & HumanoidBones.Bit(bone)) != 0;
            body.FarseerBody.BodyType = BodyType.Kinematic;
            if (body.PhysEnabled != collides) body.PhysEnabled = collides;
            if (collides && body.CollidesWith != Barotrauma.Physics.CollisionProjectile) body.CollidesWith = Barotrauma.Physics.CollisionProjectile;
            body.SetTransformIgnoreContacts(transform.Position - frame, transform.Angle, setPrevTransform: false);
            body.LinearVelocity = pose.Velocity;
            body.AngularVelocity = pose.AngularVelocity;
        }
        FollowEquipment(binding, deltaTime);
#if CLIENT
        UpdateHeldItemDrawRef(binding, 1, ref binding.RightItemBody, ref binding.RightItemFrom, ref binding.RightItemTo,
            binding.RightEquipment.Item, keepPreviousFrame, trackedFramePos, trackedFrameRot, trackedFrameInverse);
        UpdateHeldItemDrawRef(binding, 2, ref binding.LeftItemBody, ref binding.LeftItemFrom, ref binding.LeftItemTo,
            binding.LeftEquipment.Item, keepPreviousFrame, trackedFramePos, trackedFrameRot, trackedFrameInverse);
#endif
        return true;
    }

    private static void FollowEquipment(Binding binding, float dt)
    {
        Character character = binding.Character;
        if (character.Removed || character.IsDead || character.Inventory == null) return;
        Item right = character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand);
        Item left = character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand);
        FollowEquipment(binding, ref binding.RightEquipment, right, dt);
        if (left != right) FollowEquipment(binding, ref binding.LeftEquipment, left, dt);
        else binding.LeftEquipment = default;
    }

    private static void FollowEquipment(Binding binding, ref HeldEquipment cached, Item held, float dt)
    {
        if (!ReferenceEquals(cached.Item, held)) cached = new HeldEquipment { Item = held, Grip = held?.GetComponent<Holdable>() };
        if (held is not { Removed: false, body: { } body } || cached.Grip is not { } grip) return;
        Character character = binding.Character;
        bool rightHand = character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) == held &&
            binding.Controller.GetLimb(LimbType.RightHand) is { Removed: false, IsSevered: false, body: not null };
        bool leftHand = character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == held &&
            binding.Controller.GetLimb(LimbType.LeftHand) is { Removed: false, IsSevered: false, body: not null };
        if (!rightHand && !leftHand) return;
        Vector2[] handles = grip.handlePos;
        if (handles is not { Length: >= 2 }) return;
        binding.ItemHandles[0] = handles[0] * held.Scale;
        binding.ItemHandles[1] = handles[1] * held.Scale;
        if (body.Dir != binding.Controller.Dir) held.FlipX(relativeToSub: false);
        held.Submarine = binding.Character.Submarine;
        binding.Controller.queuedHoldParams.Remove(held);
        binding.Controller.DoHoldItem(dt, held, binding.ItemHandles, Vector2.Zero, false, MathHelper.ToRadians(grip.HoldAngle));
    }

    private const float FreeLimbAngularSpeed = 11f;
    private const float BlendInSeconds = 0.28f;
    private const float HandoverSeconds = 0.14f;

    // Silky critically-damped Second-Order Dynamics (zero overshoot, zero derivative kick).
    private static readonly SecondOrderParams ClimbTorsoPos = new(4.6f, 0.96f, 0.00f);
    private static readonly SecondOrderParams ClimbTorsoRot = new(4.2f, 0.96f, 0.00f);
    private static readonly SecondOrderParams ClimbWaistRot = new(4.4f, 0.96f, 0.00f);
    private static readonly SecondOrderParams ClimbHeadRot  = new(4.6f, 0.94f, 0.05f);
    private static readonly SecondOrderParams ClimbHandPos  = new(5.6f, 0.96f, 0.05f);
    private static readonly SecondOrderParams ClimbFootPos  = new(5.8f, 0.96f, 0.05f);

    private static readonly SecondOrderParams LiveTorsoPos = new(3.6f, 0.96f, 0.00f);
    private static readonly SecondOrderParams LiveTorsoRot = new(3.4f, 0.96f, 0.00f);
    private static readonly SecondOrderParams LiveWaistRot = new(3.6f, 0.96f, 0.00f);
    private static readonly SecondOrderParams LiveHeadRot  = new(3.8f, 0.94f, 0.05f);
    private static readonly SecondOrderParams LiveHandPos  = new(4.8f, 0.96f, 0.05f);
    private static readonly SecondOrderParams LiveFootPos  = new(5.0f, 0.96f, 0.05f);

    private static void SeedDynamics(Binding binding, HumanoidAnimController anim, in HumanoidPose seed)
    {
        Vector2 torsoVel = anim?.GetLimb(LimbType.Torso)?.body?.LinearVelocity ?? Vector2.Zero;
        float torsoAngVel = anim?.GetLimb(LimbType.Torso)?.body?.AngularVelocity ?? 0f;
        float headAngVel = anim?.GetLimb(LimbType.Head)?.body?.AngularVelocity ?? torsoAngVel;
        Vector2 lhVel = anim?.GetLimb(LimbType.LeftHand)?.body?.LinearVelocity ?? torsoVel;
        Vector2 rhVel = anim?.GetLimb(LimbType.RightHand)?.body?.LinearVelocity ?? torsoVel;
        Vector2 lfVel = anim?.GetLimb(LimbType.LeftFoot)?.body?.LinearVelocity ?? torsoVel;
        Vector2 rfVel = anim?.GetLimb(LimbType.RightFoot)?.body?.LinearVelocity ?? torsoVel;

        if (binding.Truck)
        {
            binding.RootDyn.Reset(seed.Collider, ClampVel(anim.Collider.LinearVelocity));
            binding.SupportDyn.Reset(Vector2.Zero);
            foreach (Limb limb in binding.Limbs)
            {
                if (limb?.body is not { } body || !HumanoidRig.TryMap(limb.type, out HumanoidBone bone)) continue;
                binding.Solved[(int)bone] = new BoneTransform { Valid = true, Angle = body.Rotation,
                    Position = body.SimPosition + (anim.Character.Submarine?.SimPosition ?? Vector2.Zero) };
                binding.JointVelocity[(int)bone] = Math.Clamp(body.AngularVelocity, -6f, 6f);
            }
        }
        binding.TorsoDyn.Reset(seed.Torso, ClampVel(torsoVel));
        binding.TorsoAngleDyn.Reset(seed.TorsoAngle, Math.Clamp(torsoAngVel, -8f, 8f));
        binding.WaistAngleDyn.Reset(seed.WaistAngle, Math.Clamp(torsoAngVel, -8f, 8f));
        binding.HeadAngleDyn.Reset(seed.HeadAngle, Math.Clamp(headAngVel, -10f, 10f));
        binding.LeftHandDyn.Reset(seed.LeftHand.Target, ClampVel(lhVel));
        binding.RightHandDyn.Reset(seed.RightHand.Target, ClampVel(rhVel));
        binding.LeftFootDyn.Reset(seed.LeftFoot.Target, ClampVel(lfVel));
        binding.RightFootDyn.Reset(seed.RightFoot.Target, ClampVel(rfVel));
    }

    private static Vector2 ClampVel(Vector2 v)
    {
        if (!float.IsFinite(v.X + v.Y)) return Vector2.Zero;
        float lenSq = v.LengthSquared();
        return lenSq > 36f ? v * (6f / MathF.Sqrt(lenSq)) : v;
    }

    private static HumanoidPose Seed(HumanoidAnimController anim, in HumanoidPose target)
    {
        HumanoidPose seed = target;
        Vector2 frame = anim.Character.Submarine?.SimPosition ?? Vector2.Zero;
        seed.Collider = anim.Collider.SimPosition + frame;
        if (anim.GetLimb(LimbType.Torso) is { body: { } torso }) { seed.Torso = torso.SimPosition + frame; seed.TorsoAngle = seed.WaistAngle = torso.Rotation; }
        if (anim.GetLimb(LimbType.Waist)?.body is { } waist) seed.WaistAngle = waist.Rotation;
        if (anim.GetLimb(LimbType.Head) is { body: { } head }) seed.HeadAngle = head.Rotation;
        Start(ref seed.LeftHand, anim, LimbType.LeftHand, frame);
        Start(ref seed.RightHand, anim, LimbType.RightHand, frame);
        Start(ref seed.LeftFoot, anim, LimbType.LeftFoot, frame);
        Start(ref seed.RightFoot, anim, LimbType.RightFoot, frame);
        return seed;
    }

    private static void Start(ref HumanoidEffector effector, HumanoidAnimController anim, LimbType type, Vector2 frame)
    {
        if (effector.Active && anim.GetLimb(type) is { body: { } body }) effector.Target = body.SimPosition + frame;
    }

    private static void CarryPoint(ref SecondOrderVector2 dyn, Vector2 pivot, Vector2 dPos, float dRot)
    {
        if (MathF.Abs(dRot) > 1e-5f)
        {
            Vector2 rel = dyn.Value - pivot;
            Vector2 rotated = HumanoidPoseSolver.Rotate(rel, dRot);
            dyn.Shift(dPos + (rotated - rel));
        }
        else if (dPos != Vector2.Zero)
        {
            dyn.Shift(dPos);
        }
    }

    private static HumanoidPose Blend(Binding binding, in HumanoidPose target, float dt)
    {
        HumanoidPose pose = target;
        HumanoidPose previous = binding.Pose;

        // Track the actual vehicle frame transform delta (including 20 Hz MP SetTransform corrections
        // and rotational lever arms) so spring states ride rigidly with the chassis with zero lag or kick.
        PhysicsBody frameBody = binding.Source.Frame(binding.Character)?.body;
        if (frameBody is { Removed: false })
        {
            Vector2 curPos = frameBody.SimPosition + (frameBody.Submarine?.SimPosition ?? Vector2.Zero);
            float curRot = frameBody.Rotation;
            if (ReferenceEquals(binding.SimFrame, frameBody))
            {
                Vector2 dPos = curPos - binding.PrevSimFramePos;
                float dRot = MathHelper.WrapAngle(curRot - binding.PrevSimFrameRot);
                if (binding.Truck) CarryPoint(ref binding.RootDyn, binding.PrevSimFramePos, dPos, dRot);
                CarryPoint(ref binding.TorsoDyn, binding.PrevSimFramePos, dPos, dRot);
                CarryPoint(ref binding.LeftHandDyn, binding.PrevSimFramePos, dPos, dRot);
                CarryPoint(ref binding.RightHandDyn, binding.PrevSimFramePos, dPos, dRot);
                CarryPoint(ref binding.LeftFootDyn, binding.PrevSimFramePos, dPos, dRot);
                CarryPoint(ref binding.RightFootDyn, binding.PrevSimFramePos, dPos, dRot);
                binding.TorsoAngleDyn.Shift(dRot);
                binding.WaistAngleDyn.Shift(dRot);
                binding.HeadAngleDyn.Shift(dRot);
            }
            binding.SimFrame = frameBody;
            binding.PrevSimFramePos = curPos;
            binding.PrevSimFrameRot = curRot;
        }
        else
        {
            binding.SimFrame = null;
            Vector2 carried = target.Velocity * dt;
            float angularCarried = target.AngularVelocity * dt;
            binding.TorsoDyn.Shift(carried);
            binding.LeftHandDyn.Shift(carried);
            binding.RightHandDyn.Shift(carried);
            binding.LeftFootDyn.Shift(carried);
            binding.RightFootDyn.Shift(carried);
            binding.TorsoAngleDyn.Shift(angularCarried);
            binding.WaistAngleDyn.Shift(angularCarried);
            binding.HeadAngleDyn.Shift(angularCarried);
        }

        bool authored = target.AuthoredTrajectory;
        bool blending = binding.BlendAge < BlendInSeconds;

        // Guard against teleports / huge discontinuities (> 2.2 m).
        if (Vector2.DistanceSquared(binding.TorsoDyn.Value, target.Torso) > 4.84f)
        {
            if (binding.Truck) snaps++;
            binding.TorsoDyn.Reset(target.Torso);
        }

        ref readonly SecondOrderParams torsoP = ref (authored && !blending ? ref ClimbTorsoPos : ref LiveTorsoPos);
        ref readonly SecondOrderParams torsoRotP = ref (authored && !blending ? ref ClimbTorsoRot : ref LiveTorsoRot);
        ref readonly SecondOrderParams waistRotP = ref (authored && !blending ? ref ClimbWaistRot : ref LiveWaistRot);
        ref readonly SecondOrderParams headRotP = ref (authored && !blending ? ref ClimbHeadRot : ref LiveHeadRot);
        ref readonly SecondOrderParams handP = ref (authored && !blending ? ref ClimbHandPos : ref LiveHandPos);
        ref readonly SecondOrderParams footP = ref (authored && !blending ? ref ClimbFootPos : ref LiveFootPos);

        Vector2 filteredTorso = binding.TorsoDyn.Step(target.Torso, dt, in torsoP, maxTargetSpeed: 14f);
        float filteredTorsoRot = binding.TorsoAngleDyn.Step(target.TorsoAngle, dt, in torsoRotP, maxTargetSpeed: 12f);
        float filteredWaistRot = binding.WaistAngleDyn.Step(target.WaistAngle, dt, in waistRotP, maxTargetSpeed: 12f);
        float filteredHeadRot = binding.HeadAngleDyn.Step(target.HeadAngle, dt, in headRotP, maxTargetSpeed: 16f);

        // When ContactTolerance is tight (e.g. rotorcraft door traversal), respect exact authored torso closely
        // while keeping head/lean/free-limbs alive. On truck/living poses, let full Second-Order Dynamics breathe.
        float grip = binding.Truck ? ProceduralCurves.MinimumJerk(binding.BlendAge / BlendInSeconds) : blending ? .65f : 1f;
        if (binding.Truck)
        {
            Vector2 root = binding.RootDyn.Step(Vector2.Lerp(binding.RootDyn.Value, target.Collider, grip), dt, in torsoP, 9f);
            pose.Collider = Vector2.Lerp(root, target.Collider, grip);
            pose.LeftHand.Contact *= grip;
            pose.RightHand.Contact *= grip;
            pose.LeftFoot.Contact *= grip;
            pose.RightFoot.Contact *= grip;
        }
        float torsoBlend = authored && target.ContactTolerance > 0f && !blending ? 0.55f : 0f;
        pose.Torso = torsoBlend > 0f ? Vector2.Lerp(filteredTorso, target.Torso, torsoBlend) : filteredTorso;
        pose.TorsoAngle = filteredTorsoRot;
        pose.WaistAngle = filteredWaistRot;
        pose.HeadAngle = filteredHeadRot;

        pose.LeftHand.Target = StepEffector(ref binding.LeftHandDyn, in previous.LeftHand, in target.LeftHand, dt, in handP, grip);
        pose.RightHand.Target = StepEffector(ref binding.RightHandDyn, in previous.RightHand, in target.RightHand, dt, in handP, grip);
        pose.LeftFoot.Target = StepEffector(ref binding.LeftFootDyn, in previous.LeftFoot, in target.LeftFoot, dt, in footP, grip);
        pose.RightFoot.Target = StepEffector(ref binding.RightFootDyn, in previous.RightFoot, in target.RightFoot, dt, in footP, grip);

        if (blending)
        {
            // Smooth cubic blend-in from initial ragdoll pose during the first 0.22s.
            float blendIn = ProceduralCurves.Organic(binding.BlendAge / BlendInSeconds);
            if (target.ContactTolerance > 0f)
            {
                pose.Torso = Vector2.Lerp(pose.Torso, target.Torso, blendIn * 0.45f);
            }
        }
        return pose;
    }

    private static Vector2 StepEffector(ref SecondOrderVector2 dyn, in HumanoidEffector previous, in HumanoidEffector target,
        float dt, in SecondOrderParams p, float grip)
    {
        if (!target.Active)
        {
            dyn.Reset(target.Target);
            return target.Target;
        }
        if (!previous.Active || Vector2.DistanceSquared(dyn.Value, target.Target) > 4f)
        {
            dyn.Reset(target.Target);
            return target.Target;
        }
        Vector2 smoothed = dyn.Step(target.Target, dt, in p, maxTargetSpeed: 18f);
        float pin = Math.Clamp(target.Contact, 0f, 1f) * grip;
        return pin <= 0f ? smoothed : Vector2.Lerp(smoothed, target.Target, pin * pin);
    }

    private static void PlaceCollider(HumanoidAnimController anim, in HumanoidPose pose, Vector2 frame)
    {
        anim.levitatingCollider = false;
        List<PhysicsBody> colliders = anim.collider;
        int index = Math.Clamp(pose.ColliderIndex, 0, colliders.Count - 1);
        anim.colliderIndex = index;
        for (int i = 0; i < colliders.Count; i++)
            if (i != index && colliders[i].PhysEnabled) colliders[i].PhysEnabled = false;
        PhysicsBody collider = anim.Collider;
        bool follow = pose.ColliderMode == HumanoidColliderMode.Follow;
        collider.FarseerBody.BodyType = BodyType.Kinematic;
        if (collider.PhysEnabled != follow) collider.PhysEnabled = follow;
        collider.SetTransformIgnoreContacts(pose.Collider - frame, pose.ColliderAngle, setPrevTransform: false);
        collider.LinearVelocity = pose.Velocity;
        collider.AngularVelocity = 0;
    }

    private static void Restore(Binding binding)
    {
#if CLIENT
        UnregisterBodies(binding);
#endif
        binding.Rig.ReleaseHipFlexion(binding.Controller?.IsFlipped ?? false);
        Character character = binding.Character;
        if (character is not { Removed: false } || binding.Controller is not { } anim) return;
        DrainNetworkHistory(character);
        anim.levitatingCollider = false;
        List<PhysicsBody> colliders = anim.collider;
        Vector2 velocity = binding.HasPose ? binding.Pose.Velocity : Vector2.Zero;
        if (colliders is { Count: > 0 } && anim.Collider != null)
        {
            Vector2 position = anim.Collider.SimPosition;
            float rotation = anim.Collider.Rotation;
            anim.colliderIndex = Math.Clamp(binding.ColliderIndex, 0, colliders.Count - 1);
            for (int i = 0; i < colliders.Count && i < binding.Colliders.Length; i++)
            {
                if (i == anim.ColliderIndex) colliders[i].SetTransformIgnoreContacts(position, rotation, setPrevTransform: false);
                Restore(colliders[i], in binding.Colliders[i], binding.Colliders[i].Enabled && !character.IsDead, binding.Colliders[i].PhysicalEnabled, velocity);
            }
        }
        if (!ReferenceEquals(anim.Limbs, binding.Limbs)) return;
        float torsoRotation = (anim.GetLimb(LimbType.Torso) ?? anim.MainLimb)?.Rotation ?? 0f;
        bool hasBlendOut = binding.HasSolved && !character.IsDead && !character.IsRagdolled && character.Stun <= 0f;
        float invDt = binding.LastStepDt > 1e-4f ? 1f / MathF.Max(binding.LastStepDt, 0.008f) : 0f;
        HandoverState handover = hasBlendOut && !binding.Truck ? new HandoverState { Controller = anim, Duration = HandoverSeconds } : null;
        for (int i = 0; i < binding.Limbs.Length; i++)
            if (!binding.ReleasedLimbs[i] && binding.Limbs[i] is { Removed: false, body: { } body })
            {
                float wrapped = torsoRotation + MathHelper.WrapAngle(body.Rotation - torsoRotation);
                if (MathF.Abs(wrapped - body.Rotation) > 1e-4f)
                    body.SetTransformIgnoreContacts(body.SimPosition, wrapped, setPrevTransform: false);
                bool severed = binding.Limbs[i].IsSevered;
                Vector2 limbVel = velocity;
                float limbAngVel = 0f;
                if (hasBlendOut && !severed && HumanoidRig.TryMap(binding.Limbs[i].type, out HumanoidBone bone))
                {
                    int b = (int)bone;
                    if (binding.Solved[b].Valid)
                    {
                        if (handover != null)
                        {
                            handover.RelativeAngles[b] = MathHelper.WrapAngle(binding.Solved[b].Angle - torsoRotation);
                            handover.Valid[b] = true;
                        }
                        if (invDt > 0f && binding.PreviousSolved[b].Valid)
                        {
                            Vector2 delta = (binding.Solved[b].Position - binding.PreviousSolved[b].Position) * invDt;
                            float deltaLenSq = delta.LengthSquared();
                            if (float.IsFinite(deltaLenSq) && deltaLenSq < 25f)
                                limbVel = Vector2.Lerp(velocity, delta - (binding.Truck ? character.Submarine?.Velocity ?? Vector2.Zero : Vector2.Zero), binding.Truck ? .9f : .45f);
                            float angDelta = MathHelper.WrapAngle(binding.Solved[b].Angle - binding.PreviousSolved[b].Angle) * invDt;
                            if (float.IsFinite(angDelta))
                                limbAngVel = Math.Clamp(angDelta * (binding.Truck ? .85f : .35f), -3.5f, 3.5f);
                        }
                    }
                }
                Restore(body, in binding.LimbStates[i], binding.LimbStates[i].Enabled || severed || character.IsDead,
                    binding.LimbStates[i].PhysicalEnabled || severed || character.IsDead, limbVel, limbAngVel);
            }

        // Truck limbs leave with measured velocities. From here the native controller
        // is the only torque source, locally and for observers.
        if (handover != null) Handovers.GetOrAdd(character) = handover;
        LivingCrewMotion.Release(character);

        anim.ResetPullJoints();
        if (ReferenceEquals(anim, character.AnimController))
        {
            CharacterControlKernel.ResumeMovement(character, true);
            anim.levitatingCollider = binding.WasLevitating && character.AllowInput && !character.IsRagdolled;
            if (binding.WasSimple && !character.IsDead && !character.IsRagdolled && !character.IsPlayer)
                anim.SimplePhysicsEnabled = true;
        }
        character.DisableImpactDamageTimer = MathF.Max(character.DisableImpactDamageTimer, .3f);
    }

    private static void Restore(PhysicsBody body, in BodyState state, bool enabled, bool physical, Vector2 velocity, float angularVelocity = 0f)
    {
        if (body?.FarseerBody == null) return;
        body.FarseerBody.BodyType = state.Type;
        if (body.CollidesWith != state.Mask) body.CollidesWith = state.Mask;
        if (body.CollisionCategories != state.Categories) body.CollisionCategories = state.Categories;
        body.FarseerBody.IsBullet = state.Bullet;
        body.PhysEnabled = physical;
        body.Enabled = enabled;
        if (state.Type == BodyType.Dynamic) { body.LinearVelocity = velocity; body.AngularVelocity = angularVelocity; }
    }

    private static BodyState Capture(PhysicsBody body) => body?.FarseerBody == null ? default :
        new BodyState { Type = body.FarseerBody.BodyType, Enabled = body.Enabled, PhysicalEnabled = body.PhysEnabled, Mask = body.CollidesWith,
            Categories = body.CollisionCategories, Bullet = body.FarseerBody.IsBullet };

    private static bool IsVisible(Binding binding, Limb limb) =>
        limb.IsSevered || HumanoidRig.TryMap(limb.type, out HumanoidBone bone) && binding.Rig.Skeleton.Has(bone) &&
        (binding.Pose.VisibleBones & HumanoidBones.Bit(bone)) != 0;

    private static Binding Find(Character character)
    {
        int index = Bindings.Index(character);
        return index < 0 ? null : Bindings.At(index);
    }
}
