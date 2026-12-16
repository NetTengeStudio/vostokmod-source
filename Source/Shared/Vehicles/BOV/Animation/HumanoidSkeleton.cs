using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal readonly struct HumanoidHipRange(float lower, float upper, bool flipped)
{
    internal void Resolve(bool currentFlip, bool extended, float facing, bool childIsB, out float minimum, out float maximum)
    {
        minimum = currentFlip == flipped ? lower : -upper;
        maximum = currentFlip == flipped ? upper : -lower;
        if (extended) HumanoidSkeleton.ExtendHipFlexion(ref minimum, ref maximum, facing, childIsB);
    }
}

internal sealed class HumanoidSkeleton
{
    private const int Count = (int)HumanoidBone.Count;
    private readonly Vector2[] parentAnchors = new Vector2[Count], childAnchors = new Vector2[Count];
    private readonly Vector3[] contactShapes = new Vector3[Count];
    private readonly float[] relaxedArmReach = new float[Count];
    private readonly float[] lowerLimits = new float[Count], upperLimits = new float[Count], references = new float[Count];
    private readonly bool[] limited = new bool[Count], childIsB = new bool[Count];
    private uint present, captured;
    private bool changed;

    internal int Version { get; private set; }

    internal void Clear()
    {
        captured = present;
        present = 0;
    }

    internal void Commit()
    {
        bool rebuild = changed || present != captured;
        if (rebuild) Version++;
        changed = false;
        if (!rebuild) return;
        for (int i = 0; i < Count; i++)
            if ((present & (1u << i)) == 0) limited[i] = false;
        CacheRelaxedArmReach(HumanoidBone.LeftArm, HumanoidBone.LeftForearm, HumanoidBone.LeftHand);
        CacheRelaxedArmReach(HumanoidBone.RightArm, HumanoidBone.RightForearm, HumanoidBone.RightHand);
    }

    internal void CopyFrom(HumanoidSkeleton source)
    {
        Array.Copy(source.parentAnchors, parentAnchors, Count);
        Array.Copy(source.childAnchors, childAnchors, Count);
        Array.Copy(source.lowerLimits, lowerLimits, Count);
        Array.Copy(source.upperLimits, upperLimits, Count);
        Array.Copy(source.references, references, Count);
        Array.Copy(source.contactShapes, contactShapes, Count);
        Array.Copy(source.relaxedArmReach, relaxedArmReach, Count);
        Array.Copy(source.limited, limited, Count);
        Array.Copy(source.childIsB, childIsB, Count);
        present = source.present;
        captured = source.captured;
        changed = false;
        Version = source.Version;
    }

    internal void SetRoot() => present |= HumanoidBones.Bit(HumanoidBone.Torso);
    internal static void ExtendHipFlexion(ref float lower, ref float upper, float facing, bool childIsB)
    {
        const float flexion = 1.7453293f;
        if ((facing >= 0) == childIsB) upper = MathF.Max(upper, flexion);
        else lower = MathF.Min(lower, -flexion);
    }

    internal void SetJoint(HumanoidBone bone, Vector2 anchorOnParent, Vector2 anchorOnChild, bool childIsB,
        bool hasLimits = false, float lower = 0, float upper = 0, float reference = 0)
    {
        int i = (int)bone;
        if (hasLimits && bone is HumanoidBone.LeftForearm or HumanoidBone.RightForearm)
        {
            const float elbowFold = 2.617994f;
            if (lower >= 0 && lower < elbowFold) upper = MathF.Min(upper, elbowFold);
            else if (upper <= 0 && upper > -elbowFold) lower = MathF.Max(lower, -elbowFold);
        }
        changed |= (captured & HumanoidBones.Bit(bone)) == 0 || parentAnchors[i] != anchorOnParent || childAnchors[i] != anchorOnChild ||
            this.childIsB[i] != childIsB || limited[i] != hasLimits || lowerLimits[i] != lower || upperLimits[i] != upper || references[i] != reference;
        parentAnchors[i] = anchorOnParent;
        childAnchors[i] = anchorOnChild;
        this.childIsB[i] = childIsB;
        limited[i] = hasLimits;
        lowerLimits[i] = lower;
        upperLimits[i] = upper;
        references[i] = reference;
        present |= HumanoidBones.Bit(bone);
    }

    internal bool Has(HumanoidBone bone) => (present & HumanoidBones.Bit(bone)) != 0;

    internal HumanoidBone ParentOf(HumanoidBone bone)
    {
        HumanoidBone parent = HumanoidBones.Parent(bone);
        return parent == HumanoidBone.Waist && !Has(HumanoidBone.Waist) ? HumanoidBone.Torso : parent;
    }

    internal Vector2 AnchorOnParent(HumanoidBone bone) => parentAnchors[(int)bone];

    internal Vector2 AnchorOnChild(HumanoidBone bone) => childAnchors[(int)bone];

    internal float RelaxedArmReach(HumanoidBone forearm) => relaxedArmReach[(int)forearm];

    private void CacheRelaxedArmReach(HumanoidBone upper, HumanoidBone lower, HumanoidBone end)
    {
        Vector2 upperBone = parentAnchors[(int)lower] - childAnchors[(int)upper];
        Vector2 lowerBone = parentAnchors[(int)end] - childAnchors[(int)lower];
        float a = upperBone.Length(), b = lowerBone.Length();
        if (a <= 1e-6f || b <= 1e-6f)
        {
            relaxedArmReach[(int)lower] = (a + b) * .94f;
            return;
        }
        float relative = MathF.Atan2(lowerBone.Y, lowerBone.X) - MathF.Atan2(upperBone.Y, upperBone.X);
        BendRange(lower, out float leastBend, out float mostBend, relative);
        relaxedArmReach[(int)lower] = HumanoidPoseSolver.ChainLength(a, b, (leastBend + mostBend) * .5f);
    }

    internal void SetContactShape(HumanoidBone bone, float halfWidth, float halfHeight, float radius)
    {
        Vector3 shape = new(halfWidth, halfHeight, radius);
        changed |= contactShapes[(int)bone] != shape;
        contactShapes[(int)bone] = shape;
    }
    internal Vector3 ContactShape(HumanoidBone bone) => contactShapes[(int)bone];
    internal Vector2 SurfaceOffset(HumanoidBone bone, float angle, Vector2 normal)
    {
        if (normal == Vector2.Zero) return Vector2.Zero;
        Vector3 shape = contactShapes[(int)bone];
        Vector2 local = HumanoidPoseSolver.Rotate(normal, -angle);
        return normal * (MathF.Abs(local.X) * shape.X + MathF.Abs(local.Y) * shape.Y + shape.Z);
    }
    internal bool Limits(HumanoidBone bone, out float lower, out float upper, out float reference, out bool childB)
    {
        int i = (int)bone;
        lower = lowerLimits[i]; upper = upperLimits[i]; reference = references[i]; childB = childIsB[i];
        return limited[i];
    }

    internal void BendRange(HumanoidBone bone, out float minimum, out float maximum, float geometryOffset = 0)
    {
        int i = (int)bone;
        if (!limited[i]) { minimum = 0; maximum = MathF.PI; return; }
        float lower = lowerLimits[i] + references[i], upper = upperLimits[i] + references[i];
        if (!childIsB[i]) (lower, upper) = (-upper, -lower);
        lower += geometryOffset; upper += geometryOffset;
        maximum = MathF.Min(MathF.PI, MathF.Max(MathF.Abs(lower), MathF.Abs(upper)));
        minimum = lower > 0 || upper < 0 ? MathF.Min(MathF.Abs(lower), MathF.Abs(upper)) : 0;
    }

    internal bool AllowsRelativeAngle(HumanoidBone bone, float parentAngle, float childAngle)
    {
        int i = (int)bone;
        if (!limited[i]) return true;
        float relative = childIsB[i] ? childAngle - parentAngle : parentAngle - childAngle;
        relative = MathHelper.WrapAngle(relative - references[i]);
        return relative >= lowerLimits[i] - .02f && relative <= upperLimits[i] + .02f;
    }

    internal bool BendsAnatomically(HumanoidBone bone, float parentAngle, float childAngle)
    {
        int i = (int)bone;
        if (!limited[i]) return true;
        float relative = childIsB[i] ? childAngle - parentAngle : parentAngle - childAngle;
        relative = MathHelper.WrapAngle(relative - references[i]);
        float middle = (lowerLimits[i] + upperLimits[i]) * .5f;
        return MathF.Sign(relative) == MathF.Sign(middle) || MathF.Abs(middle) < 1e-3f;
    }

    internal float ClampRelativeAngle(HumanoidBone bone, float parentAngle, float childAngle)
    {
        int i = (int)bone;
        if (!limited[i]) return childAngle;
        float sign = childIsB[i] ? 1 : -1;
        float relative = MathHelper.WrapAngle(sign * (childAngle - parentAngle) - references[i]);
        if (relative < lowerLimits[i] || relative > upperLimits[i])
        {
            float fromLower = MathF.Abs(MathHelper.WrapAngle(relative - lowerLimits[i]));
            float fromUpper = MathF.Abs(MathHelper.WrapAngle(relative - upperLimits[i]));
            relative = fromLower <= fromUpper ? lowerLimits[i] : upperLimits[i];
        }
        return parentAngle + sign * (relative + references[i]);
    }
}
