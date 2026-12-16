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
        internal readonly float[] Velocity = new float[16];
        internal int ColliderIndex;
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

    private static readonly Core.OwnerStateStore<Character, Binding> Bindings = new();

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateAnim", new[] { typeof(float) }),
            prefix: new HarmonyMethod(typeof(HumanoidPoseDriver), nameof(NativeAnimation)));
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
            if (binding.Source != source) { binding.Source = source; binding.BlendAge = 0; Array.Clear(binding.Velocity); binding.HasSolved = false; }
            return;
        }
        // Capture the active rig. Off-screen simple physics disables the limb bodies,
        // and PhysEnabled returns the effective state, not the underlying flag.
        if (anim.SimplePhysicsEnabled) anim.SimplePhysicsEnabled = false;
        binding = new Binding { Character = character, Controller = anim, Source = source, ColliderIndex = anim.ColliderIndex };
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
        if (!binding.HasPose) binding.Pose = Seed(anim, in target);
        binding.BlendAge += deltaTime;
        HumanoidPose pose = commit ? target : Blend(binding, in target, deltaTime);
        binding.Pose = pose;
        binding.HasPose = true;
        anim.TargetDir = anim.Direction;
        anim.TargetMovement = Vector2.Zero;
        if (binding.SkeletonVersion != binding.Rig.Skeleton.Version) { binding.SkeletonVersion = binding.Rig.Skeleton.Version; binding.HasSolved = false; }
        HumanoidPoseSolver.Solve(binding.Rig.Skeleton, in pose, bones,
            binding.HasSolved ? binding.Solved : ReadOnlySpan<BoneTransform>.Empty,
            (pose.FreeLimbAngularSpeed > 0 ? pose.FreeLimbAngularSpeed : FreeLimbAngularSpeed) * deltaTime);
        if (pose.ContactTolerance > 0 && binding.BlendAge >= BlendInSeconds &&
            (HumanoidPoseSolver.ContactError(binding.Rig.Skeleton, in pose, bones) > pose.ContactTolerance || !HumanoidPoseSolver.CeilingClear(in pose, bones))) return false;
        bones.CopyTo(binding.Solved);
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

    private const float Stiffness = 16f;
    private const float FreeLimbAngularSpeed = 16f;

    private static HumanoidPose Seed(HumanoidAnimController anim, in HumanoidPose target)
    {
        HumanoidPose seed = target;
        Vector2 frame = anim.Character.Submarine?.SimPosition ?? Vector2.Zero;
        if (anim.GetLimb(LimbType.Torso) is { body: { } torso }) { seed.Torso = torso.SimPosition + frame; seed.TorsoAngle = seed.WaistAngle = torso.Rotation; }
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

    private static HumanoidPose Blend(Binding binding, in HumanoidPose target, float dt)
    {
        HumanoidPose pose = target;
        HumanoidPose previous = binding.Pose;
        Vector2 carried = target.Velocity * dt;
        previous.Torso += carried;
        previous.LeftHand.Target += carried; previous.RightHand.Target += carried;
        previous.LeftFoot.Target += carried; previous.RightFoot.Target += carried;
        previous.TorsoAngle += target.AngularVelocity * dt; previous.WaistAngle += target.AngularVelocity * dt; previous.HeadAngle += target.AngularVelocity * dt;
        if (target.AuthoredTrajectory && binding.BlendAge >= BlendInSeconds) return target;
        bool blending = binding.BlendAge < BlendInSeconds;
        float[] v = binding.Velocity;
        pose.Torso = Spring(previous.Torso, target.Torso, v, 0, dt);
        pose.TorsoAngle = Angle(previous.TorsoAngle, target.TorsoAngle, v, 2, dt);
        pose.WaistAngle = Angle(previous.WaistAngle, target.WaistAngle, v, 3, dt);
        pose.HeadAngle = Angle(previous.HeadAngle, target.HeadAngle, v, 4, dt);
        pose.LeftHand.Target = Effector(in previous.LeftHand, in target.LeftHand, v, 5, dt, blending);
        pose.RightHand.Target = Effector(in previous.RightHand, in target.RightHand, v, 7, dt, blending);
        pose.LeftFoot.Target = Effector(in previous.LeftFoot, in target.LeftFoot, v, 9, dt, blending);
        pose.RightFoot.Target = Effector(in previous.RightFoot, in target.RightFoot, v, 11, dt, blending);
        if (!target.AuthoredTrajectory || !blending) return pose;
        float fade = Core.VehicleAnimationMath.Ease(binding.BlendAge / BlendInSeconds);
        pose.Torso = Vector2.Lerp(pose.Torso, target.Torso, fade);
        pose.TorsoAngle += MathHelper.WrapAngle(target.TorsoAngle - pose.TorsoAngle) * fade;
        pose.WaistAngle += MathHelper.WrapAngle(target.WaistAngle - pose.WaistAngle) * fade;
        pose.HeadAngle += MathHelper.WrapAngle(target.HeadAngle - pose.HeadAngle) * fade;
        pose.LeftHand.Target = Vector2.Lerp(pose.LeftHand.Target, target.LeftHand.Target, fade);
        pose.RightHand.Target = Vector2.Lerp(pose.RightHand.Target, target.RightHand.Target, fade);
        pose.LeftFoot.Target = Vector2.Lerp(pose.LeftFoot.Target, target.LeftFoot.Target, fade);
        pose.RightFoot.Target = Vector2.Lerp(pose.RightFoot.Target, target.RightFoot.Target, fade);
        return pose;
    }

    private const float BlendInSeconds = .35f;

    private static Vector2 Effector(in HumanoidEffector previous, in HumanoidEffector target, float[] v, int slot, float dt, bool blending)
    {
        if (!target.Active || !previous.Active || target.Contact >= 1 && !blending)
        { v[slot] = v[slot + 1] = 0; return target.Target; }
        return Vector2.Lerp(Spring(previous.Target, target.Target, v, slot, dt), target.Target, Math.Clamp(target.Contact, 0, 1));
    }

    private static Vector2 Spring(Vector2 value, Vector2 target, float[] v, int slot, float dt)
    {
        if (Vector2.DistanceSquared(value, target) > 4f) { v[slot] = v[slot + 1] = 0; return target; }
        Core.VehicleAnimationMath.Spring(ref value.X, ref v[slot], target.X, Stiffness, dt);
        Core.VehicleAnimationMath.Spring(ref value.Y, ref v[slot + 1], target.Y, Stiffness, dt);
        return value;
    }

    private static float Angle(float value, float target, float[] v, int slot, float dt)
    {
        target = value + MathHelper.WrapAngle(target - value);
        Core.VehicleAnimationMath.Spring(ref value, ref v[slot], target, Stiffness, dt);
        return value;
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
        for (int i = 0; i < binding.Limbs.Length; i++)
            if (!binding.ReleasedLimbs[i] && binding.Limbs[i] is { Removed: false, body: { } body })
            {
                float wrapped = torsoRotation + MathHelper.WrapAngle(body.Rotation - torsoRotation);
                if (MathF.Abs(wrapped - body.Rotation) > 1e-4f)
                    body.SetTransformIgnoreContacts(body.SimPosition, wrapped, setPrevTransform: false);
                bool severed = binding.Limbs[i].IsSevered;
                Restore(body, in binding.LimbStates[i], binding.LimbStates[i].Enabled || severed || character.IsDead,
                    binding.LimbStates[i].PhysicalEnabled || severed || character.IsDead, velocity);
            }

        anim.ResetPullJoints();
        if (ReferenceEquals(anim, character.AnimController)) CharacterControlKernel.ResumeMovement(character, true);
        character.DisableImpactDamageTimer = MathF.Max(character.DisableImpactDamageTimer, .3f);
    }

    private static void Restore(PhysicsBody body, in BodyState state, bool enabled, bool physical, Vector2 velocity)
    {
        if (body?.FarseerBody == null) return;
        body.FarseerBody.BodyType = state.Type;
        if (body.CollidesWith != state.Mask) body.CollidesWith = state.Mask;
        if (body.CollisionCategories != state.Categories) body.CollisionCategories = state.Categories;
        body.FarseerBody.IsBullet = state.Bullet;
        body.PhysEnabled = physical;
        body.Enabled = enabled;
        if (state.Type == BodyType.Dynamic) { body.LinearVelocity = velocity; body.AngularVelocity = 0; }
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
