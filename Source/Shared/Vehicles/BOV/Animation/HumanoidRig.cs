using System;
using Barotrauma;

namespace Vostok.Vehicles.Animation;

internal sealed class HumanoidRig
{
    private const int Count = (int)HumanoidBone.Count;
    private static readonly LimbType[] Types =
    [
        LimbType.Torso, LimbType.Head, LimbType.Waist,
        LimbType.LeftArm, LimbType.LeftForearm, LimbType.LeftHand,
        LimbType.RightArm, LimbType.RightForearm, LimbType.RightHand,
        LimbType.LeftThigh, LimbType.LeftLeg, LimbType.LeftFoot,
        LimbType.RightThigh, LimbType.RightLeg, LimbType.RightFoot
    ];

    private readonly Limb[] bones = new Limb[Count];
    private readonly LimbJoint[] joints = new LimbJoint[Count];
    private readonly bool[] parentIsA = new bool[Count];
    private Limb[] boundLimbs;
    private LimbJoint[] boundJoints;
    private ulong severedSignature;
    private struct HipLease
    {
        internal LimbJoint Joint;
        internal HumanoidHipRange Limits;
    }
    private HipLease leftHip, rightHip;

    internal readonly HumanoidSkeleton Skeleton = new();
    internal bool SetHipFlexion(Ragdoll ragdoll, bool enabled)
    {
        bool changed = Hip(ref leftHip, joints[(int)HumanoidBone.LeftThigh], enabled, ragdoll.IsFlipped, ragdoll.Dir, parentIsA[(int)HumanoidBone.LeftThigh]);
        return Hip(ref rightHip, joints[(int)HumanoidBone.RightThigh], enabled, ragdoll.IsFlipped, ragdoll.Dir, parentIsA[(int)HumanoidBone.RightThigh]) || changed;
    }
    internal void ReleaseHipFlexion(bool flipped)
    {
        RestoreHip(ref leftHip, flipped); RestoreHip(ref rightHip, flipped);
    }
    private static bool Hip(ref HipLease lease, LimbJoint joint, bool enabled, bool flipped, float facing, bool childIsB)
    {
        bool changed = false;
        if (lease.Joint != null && (!enabled || lease.Joint != joint)) { RestoreHip(ref lease, flipped); changed = true; }
        if (!enabled || joint?.revoluteJoint is not { LimitEnabled: true } revolute) return changed;
        if (lease.Joint == null) lease = new HipLease { Joint = joint, Limits = new HumanoidHipRange(revolute.LowerLimit, revolute.UpperLimit, flipped) };
        lease.Limits.Resolve(flipped, true, facing, childIsB, out float lower, out float upper);
        if (revolute.LowerLimit != lower) { revolute.LowerLimit = lower; changed = true; }
        if (revolute.UpperLimit != upper) { revolute.UpperLimit = upper; changed = true; }
        return changed;
    }
    private static void RestoreHip(ref HipLease lease, bool flipped)
    {
        if (lease.Joint?.revoluteJoint is { } joint)
        {
            lease.Limits.Resolve(flipped, false, 0, false, out float lower, out float upper);
            joint.LowerLimit = lower;
            joint.UpperLimit = upper;
        }
        lease = default;
    }

    internal static bool TryMap(LimbType type, out HumanoidBone bone)
    {
        for (int i = 0; i < Types.Length; i++)
            if (Types[i] == type) { bone = (HumanoidBone)i; return true; }
        bone = HumanoidBone.Count;
        return false;
    }

    internal bool Bind(Ragdoll ragdoll)
    {
        Limb[] limbs = ragdoll?.Limbs;
        LimbJoint[] limbJoints = ragdoll?.LimbJoints;
        if (limbs == null || limbJoints == null) return false;
        ulong signature = Signature(limbs, limbJoints);
        if (!ReferenceEquals(limbs, boundLimbs) || !ReferenceEquals(limbJoints, boundJoints) || signature != severedSignature)
        {
            boundLimbs = limbs; boundJoints = limbJoints; severedSignature = signature;
            Resolve(limbs, limbJoints);
        }
        if (bones[(int)HumanoidBone.Torso] == null) return false;
        Capture();
        return true;
    }

    private void Resolve(Limb[] limbs, LimbJoint[] limbJoints)
    {
        Array.Clear(bones); Array.Clear(joints);
        foreach (Limb limb in limbs)
            if (limb is { Removed: false, IsSevered: false, body: not null } && TryMap(limb.type, out HumanoidBone bone))
                bones[(int)bone] ??= limb;
        for (int i = 1; i < Count; i++)
        {
            HumanoidBone parentBone = HumanoidBones.Parent((HumanoidBone)i);
            if (parentBone == HumanoidBone.Waist && bones[(int)HumanoidBone.Waist] == null) parentBone = HumanoidBone.Torso;
            Limb child = bones[i], parent = bones[(int)parentBone];
            if (child == null || parent == null) { bones[i] = null; continue; }
            foreach (LimbJoint joint in limbJoints)
            {
                if (joint == null || joint.IsSevered) continue;
                if (joint.LimbA == parent && joint.LimbB == child) { joints[i] = joint; parentIsA[i] = true; break; }
                if (joint.LimbB == parent && joint.LimbA == child) { joints[i] = joint; parentIsA[i] = false; break; }
            }
            if (joints[i] == null) bones[i] = null;
        }
    }

    private void Capture()
    {
        Skeleton.Clear();
        Skeleton.SetRoot();
        for (int i = 1; i < Count; i++)
        {
            LimbJoint joint = joints[i];
            if (bones[i] == null || joint == null) continue;
            bool a = parentIsA[i];
            if (joint.revoluteJoint is { } revolute)
                Skeleton.SetJoint((HumanoidBone)i, a ? joint.LocalAnchorA : joint.LocalAnchorB, a ? joint.LocalAnchorB : joint.LocalAnchorA,
                    a, revolute.LimitEnabled, revolute.LowerLimit, revolute.UpperLimit, revolute.ReferenceAngle);
            else
                Skeleton.SetJoint((HumanoidBone)i, a ? joint.LocalAnchorA : joint.LocalAnchorB, a ? joint.LocalAnchorB : joint.LocalAnchorA, a);
            if ((HumanoidBone)i is HumanoidBone.Head or HumanoidBone.LeftFoot or HumanoidBone.RightFoot)
                Skeleton.SetContactShape((HumanoidBone)i, bones[i].body.Width * .5f, bones[i].body.Height * .5f, bones[i].body.Radius);
        }
        Skeleton.Commit();
    }

    private static ulong Signature(Limb[] limbs, LimbJoint[] joints)
    {
        ulong signature = 0;
        for (int i = 0; i < limbs.Length && i < 64; i++)
            if (limbs[i] is not { IsSevered: false, Removed: false }) signature |= 1ul << i;
        for (int i = 0; i < joints.Length; i++)
            if (joints[i] is { IsSevered: true }) signature = (signature ^ (ulong)(i + 1)) * 1099511628211ul;
        return signature;
    }
}
