using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal struct BoneTransform
{
    internal Vector2 Position;
    internal float Angle;
    internal bool Valid;
}

internal static class HumanoidPoseSolver
{
    internal const float ArmBackLimit = -1.0471976f, ArmUpLimit = 2.95f;
    internal static float ContactError(HumanoidSkeleton skeleton, in HumanoidPose pose, ReadOnlySpan<BoneTransform> bones) =>
        MathF.Max(MathF.Max(Error(skeleton, HumanoidBone.LeftHand, in pose.LeftHand, bones[(int)HumanoidBone.LeftHand]), Error(skeleton, HumanoidBone.RightHand, in pose.RightHand, bones[(int)HumanoidBone.RightHand])),
            MathF.Max(Error(skeleton, HumanoidBone.LeftFoot, in pose.LeftFoot, bones[(int)HumanoidBone.LeftFoot]), Error(skeleton, HumanoidBone.RightFoot, in pose.RightFoot, bones[(int)HumanoidBone.RightFoot])));
    private static float Error(HumanoidSkeleton skeleton, HumanoidBone id, in HumanoidEffector effector, BoneTransform bone)
    {
        if (!effector.Active || effector.Contact < .99f) return 0;
        if (!bone.Valid) return float.PositiveInfinity;
        float error = Vector2.Distance(effector.Target, bone.Position - skeleton.SurfaceOffset(id, bone.Angle, effector.SurfaceNormal));
        return float.IsFinite(error) ? error : float.PositiveInfinity;
    }
    internal static bool CeilingClear(in HumanoidPose pose, ReadOnlySpan<BoneTransform> bones) =>
        !pose.LimitHead || bones[(int)HumanoidBone.Head].Valid && Vector2.Dot(bones[(int)HumanoidBone.Head].Position, pose.CeilingNormal) <= pose.CeilingOffset + .0001f;
    internal static bool AllowsArmSwing(float parent, float child, float facing)
    {
        float angle = MathHelper.WrapAngle((child - parent) * (facing < 0 ? -1 : 1));
        return angle >= ArmBackLimit - .02f && angle <= ArmUpLimit + .02f;
    }

    private static float BoundUpper(HumanoidSkeleton skeleton, HumanoidBone bone, float parent, float child, float facing, float previous)
    {
        child = skeleton.ClampRelativeAngle(bone, parent, child);
        if (bone is HumanoidBone.LeftArm or HumanoidBone.RightArm)
        {
            float direction = facing < 0 ? -1 : 1;
            float relative = MathHelper.WrapAngle((child - parent) * direction);
            if (relative < ArmBackLimit || relative > ArmUpLimit)
            {
                float reference = float.IsFinite(previous) ? MathHelper.WrapAngle((previous - parent) * direction) : relative;
                float back = MathF.Abs(MathHelper.WrapAngle(reference - ArmBackLimit));
                float up = MathF.Abs(MathHelper.WrapAngle(reference - ArmUpLimit));
                relative = back < up ? ArmBackLimit : ArmUpLimit;
            }
            child = skeleton.ClampRelativeAngle(bone, parent, parent + direction * relative);
        }
        return child;
    }

    internal static void Solve(HumanoidSkeleton skeleton, in HumanoidPose pose, Span<BoneTransform> bones) =>
        Solve(skeleton, in pose, bones, ReadOnlySpan<BoneTransform>.Empty, float.PositiveInfinity);

    internal static void SolveInput(HumanoidSkeleton skeleton, in HumanoidPose pose, Span<BoneTransform> bones) =>
        SolveBones(skeleton, in pose, bones, ReadOnlySpan<BoneTransform>.Empty, float.PositiveInfinity);

    internal static void Solve(HumanoidSkeleton skeleton, in HumanoidPose pose, Span<BoneTransform> bones, ReadOnlySpan<BoneTransform> previous,
        float freeLimbStep) => SolveMeasured(skeleton, in pose, bones, previous, freeLimbStep, out _);

    internal static void SolveMeasured(HumanoidSkeleton skeleton, in HumanoidPose pose, Span<BoneTransform> bones, ReadOnlySpan<BoneTransform> previous,
        float freeLimbStep, out int supportIterations)
    {
        supportIterations = 0;
        HumanoidPose supported = pose;
        Vector2 displacement = Vector2.Zero;
        for (int iteration = 0; iteration < 10; iteration++)
        {
            supportIterations++;
            SolveBones(skeleton, in supported, bones, ReadOnlySpan<BoneTransform>.Empty, float.PositiveInfinity);
            Vector2 correction = Vector2.Zero;
            float weight = 0;
            Contact(skeleton, bones, HumanoidBone.LeftHand, in pose.LeftHand, ref correction, ref weight);
            Contact(skeleton, bones, HumanoidBone.RightHand, in pose.RightHand, ref correction, ref weight);
            Contact(skeleton, bones, HumanoidBone.LeftFoot, in pose.LeftFoot, ref correction, ref weight);
            Contact(skeleton, bones, HumanoidBone.RightFoot, in pose.RightFoot, ref correction, ref weight);
            if (weight == 0 && !pose.LimitHead) break;
            correction = (correction - displacement * MathF.Max(0, 1 - weight)) / MathF.Max(1, weight);
            if (correction.LengthSquared() < 1e-8f && !pose.LimitHead) break;
            Vector2 next = displacement + correction * .85f;
            if (pose.LimitHead && bones[(int)HumanoidBone.Head].Valid)
            {
                float excess = Vector2.Dot(bones[(int)HumanoidBone.Head].Position + next - displacement, pose.CeilingNormal) - pose.CeilingOffset;
                if (excess > 0) next -= pose.CeilingNormal * excess;
            }
            float length = next.Length();
            if (length > .24f) next *= .24f / length;
            if (Vector2.DistanceSquared(next, displacement) < 1e-8f) break;
            displacement = next;
            supported.Torso = pose.Torso + displacement;
        }
        SolveBones(skeleton, in supported, bones, previous, freeLimbStep);
    }

    private static void Contact(HumanoidSkeleton skeleton, Span<BoneTransform> bones, HumanoidBone bone, in HumanoidEffector effector, ref Vector2 correction, ref float weight)
    {
        if (!effector.Active || effector.Contact <= 0 || !bones[(int)bone].Valid) return;
        // Quadratic contact weight ensures smooth C1 ramp-in/out of torso support pull without 2-frame jumps.
        float support = effector.Contact * effector.Contact;
        correction += (effector.Target - bones[(int)bone].Position + skeleton.SurfaceOffset(bone, bones[(int)bone].Angle, effector.SurfaceNormal)) * support;
        weight += support;
    }

    private static void SolveBones(HumanoidSkeleton skeleton, in HumanoidPose pose, Span<BoneTransform> bones, ReadOnlySpan<BoneTransform> previous,
        float freeLimbStep)
    {
        bones.Clear();
        Set(bones, HumanoidBone.Torso, pose.Torso, pose.TorsoAngle);
        Attach(skeleton, bones, HumanoidBone.Head, pose.HeadAngle);
        Attach(skeleton, bones, HumanoidBone.Waist, pose.WaistAngle);
        float down = pose.TorsoAngle - MathF.PI * .5f, forward = pose.WaistAngle + (pose.Direction >= 0 ? 0 : MathF.PI);
        Limb(skeleton, bones, HumanoidBone.LeftArm, HumanoidBone.LeftForearm, HumanoidBone.LeftHand, in pose.LeftHand, pose.LeftArmAngle, down, pose.Direction, Previous(previous, HumanoidBone.LeftArm), Previous(previous, HumanoidBone.LeftForearm), freeLimbStep);
        Limb(skeleton, bones, HumanoidBone.RightArm, HumanoidBone.RightForearm, HumanoidBone.RightHand, in pose.RightHand, pose.RightArmAngle, down, pose.Direction, Previous(previous, HumanoidBone.RightArm), Previous(previous, HumanoidBone.RightForearm), freeLimbStep);
        Limb(skeleton, bones, HumanoidBone.LeftThigh, HumanoidBone.LeftLeg, HumanoidBone.LeftFoot, in pose.LeftFoot, pose.LeftThighAngle, forward, pose.Direction, Previous(previous, HumanoidBone.LeftThigh), Previous(previous, HumanoidBone.LeftLeg), freeLimbStep);
        Limb(skeleton, bones, HumanoidBone.RightThigh, HumanoidBone.RightLeg, HumanoidBone.RightFoot, in pose.RightFoot, pose.RightThighAngle, forward, pose.Direction, Previous(previous, HumanoidBone.RightThigh), Previous(previous, HumanoidBone.RightLeg), freeLimbStep);
    }

    private static float Previous(ReadOnlySpan<BoneTransform> previous, HumanoidBone bone) =>
        (int)bone < previous.Length && previous[(int)bone].Valid ? previous[(int)bone].Angle : float.NaN;

    internal static Vector2 Rotate(Vector2 v, float angle)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    private static void Set(Span<BoneTransform> bones, HumanoidBone bone, Vector2 position, float angle) =>
        bones[(int)bone] = new BoneTransform { Position = position, Angle = angle, Valid = true };

    private static Vector2 JointWorld(HumanoidSkeleton skeleton, Span<BoneTransform> bones, HumanoidBone child)
    {
        ref BoneTransform parent = ref bones[(int)skeleton.ParentOf(child)];
        return parent.Position + Rotate(skeleton.AnchorOnParent(child), parent.Angle);
    }

    private static void Attach(HumanoidSkeleton skeleton, Span<BoneTransform> bones, HumanoidBone bone, float angle)
    {
        if (!skeleton.Has(bone) || !bones[(int)skeleton.ParentOf(bone)].Valid) return;
        angle = skeleton.ClampRelativeAngle(bone, bones[(int)skeleton.ParentOf(bone)].Angle, angle);
        Set(bones, bone, JointWorld(skeleton, bones, bone) - Rotate(skeleton.AnchorOnChild(bone), angle), angle);
    }

    private static void Limb(HumanoidSkeleton skeleton, Span<BoneTransform> bones, HumanoidBone upper, HumanoidBone lower, HumanoidBone end,
        in HumanoidEffector effector, float restAngle, float pole, float facing, float previousUpper, float previousLower, float freeLimbStep)
    {
        if (!skeleton.Has(upper) || !bones[(int)skeleton.ParentOf(upper)].Valid) return;
        if (!effector.Active || !skeleton.Has(lower) || !skeleton.Has(end))
        {
            Attach(skeleton, bones, upper, restAngle);
            Attach(skeleton, bones, lower, restAngle);
            Attach(skeleton, bones, end, restAngle);
            return;
        }
        Vector2 root = JointWorld(skeleton, bones, upper);
        Vector2 upperBone = skeleton.AnchorOnParent(lower) - skeleton.AnchorOnChild(upper);
        Vector2 lowerBone = skeleton.AnchorOnParent(end) - skeleton.AnchorOnChild(lower);
        float upperLength = upperBone.Length(), lowerLength = lowerBone.Length();
        if (upperLength < 1e-4f || lowerLength < 1e-4f)
        { Attach(skeleton, bones, upper, restAngle); Attach(skeleton, bones, lower, restAngle); Attach(skeleton, bones, end, restAngle); return; }
        bool fixedAngle = float.IsFinite(effector.Angle);
        float handAngle = fixedAngle ? effector.Angle : restAngle;
        float upperAngle = 0, lowerAngle = 0;
        Vector2 mid = root, reached = root;
        for (int pass = 0; pass < 6; pass++)
        {
            Vector2 wrist = effector.Target + skeleton.SurfaceOffset(end, handAngle, effector.SurfaceNormal) + Rotate(skeleton.AnchorOnChild(end), handAngle);
            Solve(skeleton, bones, upper, lower, root, wrist, upperBone, lowerBone, upperLength, lowerLength, effector.Bend, pole, facing,
                previousUpper, out upperAngle, out lowerAngle, out mid, out reached);
            float nextAngle = skeleton.ClampRelativeAngle(end, lowerAngle, fixedAngle ? effector.Angle : lowerAngle);
            if (MathF.Abs(MathHelper.WrapAngle(nextAngle - handAngle)) < 1e-4f) break;
            handAngle = nextAngle;
        }
        if (float.IsFinite(freeLimbStep) && float.IsFinite(previousUpper) && float.IsFinite(previousLower))
        {
            // Rate-limit free limbs strongly, and still cap pinned limbs against sudden 1-frame branch flips.
            float stepCap = effector.Contact < .5f ? freeLimbStep : freeLimbStep * 2.2f;
            float steppedUpper = Approach(skeleton, upper, bones[(int)skeleton.ParentOf(upper)].Angle, previousUpper, upperAngle, facing, stepCap);
            float steppedLower = Approach(skeleton, lower, steppedUpper, previousLower, lowerAngle, facing, stepCap);
            if (MathF.Abs(MathHelper.WrapAngle(steppedUpper - upperAngle)) > 1e-5f || MathF.Abs(MathHelper.WrapAngle(steppedLower - lowerAngle)) > 1e-5f)
            {
                upperAngle = steppedUpper;
                lowerAngle = steppedLower;
                mid = root + Rotate(upperBone, upperAngle);
                reached = mid + Rotate(lowerBone, lowerAngle);
                handAngle = skeleton.ClampRelativeAngle(end, lowerAngle, fixedAngle ? effector.Angle : lowerAngle);
            }
        }
        Set(bones, upper, root - Rotate(skeleton.AnchorOnChild(upper), upperAngle), upperAngle);
        Set(bones, lower, mid - Rotate(skeleton.AnchorOnChild(lower), lowerAngle), lowerAngle);
        Set(bones, end, reached - Rotate(skeleton.AnchorOnChild(end), handAngle), handAngle);
    }

    internal static void TrackTruck(HumanoidSkeleton rig, Span<BoneTransform> bones,
        ReadOnlySpan<BoneTransform> previous, Span<float> velocities, float dt, in HumanoidPose pose)
    {
        float h = Math.Clamp(dt, .001f, .15f);
        for (int i = (int)HumanoidBone.LeftArm; i < bones.Length; i++)
        {
            if (!bones[i].Valid || !previous[i].Valid) continue;
            HumanoidBone bone = (HumanoidBone)i;
            float parent = bones[(int)rig.ParentOf(bone)].Angle;
            // Bound the destination before integrating. Clamping the integrated
            // angle to a newly mirrored joint range would snap it on the first tick.
            float goal = BoundUpper(rig, bone, parent, bones[i].Angle, pose.Direction, previous[i].Angle);
            float error = MathHelper.WrapAngle(goal - previous[i].Angle);
            const float acceleration = 75f;
            float braking = MathF.Sqrt(2f * acceleration * MathF.Abs(error));
            float speed = MathF.Min(9f, braking);
            float desired = Math.Clamp(error / h, -speed, speed);
            velocities[i] += Math.Clamp(desired - velocities[i], -acceleration * h, acceleration * h);
            float angle = previous[i].Angle + velocities[i] * h;
            Set(bones, bone, JointWorld(rig, bones, bone) - Rotate(rig.AnchorOnChild(bone), angle), angle);
        }
        if (pose.LimitHead && bones[(int)HumanoidBone.Head].Valid)
        {
            float excess = Vector2.Dot(bones[(int)HumanoidBone.Head].Position, pose.CeilingNormal) - pose.CeilingOffset;
            if (excess > 0)
                for (int i = 0; i < bones.Length; i++) bones[i].Position -= pose.CeilingNormal * excess;
        }
    }

    private static float Approach(HumanoidSkeleton rig, HumanoidBone bone, float parent, float previous, float target, float facing, float step)
    {
        float sign = 1, reference = 0, minimum = -MathF.PI, maximum = MathF.PI;
        bool bounded = rig.Limits(bone, out float lower, out float upper, out float offset, out bool childB);
        if (bounded) { minimum = lower; maximum = upper; reference = offset; sign = childB ? 1 : -1; }
        else if (bone is HumanoidBone.LeftArm or HumanoidBone.RightArm)
        { bounded = true; minimum = ArmBackLimit; maximum = ArmUpLimit; sign = facing < 0 ? -1 : 1; }
        if (!bounded) return previous + Math.Clamp(MathHelper.WrapAngle(target - previous), -step, step);
        float from = ProjectArc((previous - parent) * sign - reference, minimum, maximum);
        float to = ProjectArc((target - parent) * sign - reference, minimum, maximum);
        return parent + sign * (from + Math.Clamp(to - from, -step, step) + reference);
    }

    private static float ProjectArc(float angle, float minimum, float maximum)
    {
        angle = MathHelper.WrapAngle(angle);
        if (angle >= minimum && angle <= maximum) return angle;
        return MathF.Abs(MathHelper.WrapAngle(angle - minimum)) <= MathF.Abs(MathHelper.WrapAngle(angle - maximum)) ? minimum : maximum;
    }

    private static void Solve(HumanoidSkeleton skeleton, Span<BoneTransform> bones, HumanoidBone upper, HumanoidBone lower,
        Vector2 root, Vector2 target, Vector2 upperBone, Vector2 lowerBone, float upperLength, float lowerLength,
        float bend, float pole, float facing, float previousUpper, out float upperAngle, out float lowerAngle, out Vector2 mid, out Vector2 reached)
    {
        Vector2 delta = target - root;
        float distance = delta.Length();
        float upperLocal = MathF.Atan2(upperBone.Y, upperBone.X), lowerLocal = MathF.Atan2(lowerBone.Y, lowerBone.X);
        skeleton.BendRange(lower, out float leastBend, out float mostBend, lowerLocal - upperLocal);
        float minimum = MathF.Max(ChainLength(upperLength, lowerLength, mostBend), MathF.Abs(upperLength - lowerLength)) + 1e-4f;
        float maximum = MathF.Max(minimum, ChainLength(upperLength, lowerLength, leastBend + .01f) - 1e-4f);
        float clamped = Math.Clamp(distance, minimum, maximum);
        float heading = distance > 1e-5f ? MathF.Atan2(delta.Y, delta.X) : pole;
        if (distance < minimum) heading = pole + MathHelper.WrapAngle(heading - pole) * Math.Clamp(distance / minimum, 0, 1);
        reached = root + new Vector2(MathF.Cos(heading), MathF.Sin(heading)) * clamped;
        float cosine = (upperLength * upperLength + clamped * clamped - lowerLength * lowerLength) / (2 * upperLength * clamped);
        float spread = MathF.Acos(Math.Clamp(cosine, -1, 1));
        float parentAngle = bones[(int)skeleton.ParentOf(upper)].Angle;
        Span<float> candidates = stackalloc float[4];
        float bestError = float.PositiveInfinity, bestScore = float.NegativeInfinity;
        bool bestAnatomical = false;
        for (int side = 0; side < 2; side++)
        {
            float direction = heading + (side == 0 ? spread : -spread);
            Vector2 joint = root + new Vector2(MathF.Cos(direction), MathF.Sin(direction)) * upperLength;
            Vector2 forearm = reached - joint;
            float candidateUpper = direction - upperLocal;
            float candidateLower = MathF.Atan2(forearm.Y, forearm.X) - lowerLocal;
            float bounded = BoundUpper(skeleton, upper, parentAngle, candidateUpper, facing, float.NaN);
            if (MathF.Abs(MathHelper.WrapAngle(bounded - candidateUpper)) > 1e-5f)
            {
                candidateUpper = bounded;
                joint = root + Rotate(upperBone, candidateUpper);
                Vector2 remaining = target - joint;
                candidateLower = MathF.Atan2(remaining.Y, remaining.X) - lowerLocal;
            }
            candidateLower = skeleton.ClampRelativeAngle(lower, candidateUpper, candidateLower);
            float error = Vector2.DistanceSquared(target, joint + Rotate(lowerBone, candidateLower));
            bool anatomical = skeleton.BendsAnatomically(lower, candidateUpper, candidateLower);
            float preferred = bend != 0 ? bend : 1;
            Vector2 poleDirection = new(MathF.Cos(pole), MathF.Sin(pole));
            Vector2 bias = joint - (root + reached) * .5f + poleDirection * 1e-4f;
            float poleScore = bias.LengthSquared() > 1e-10f ? Vector2.Dot(Vector2.Normalize(bias), poleDirection) * preferred : 0f;
            float continuity = float.IsFinite(previousUpper) ? MathF.Cos(MathHelper.WrapAngle(candidateUpper - previousUpper)) : 0f;
            // Pole direction dominates so elbows naturally hang down/back and knees bend forward,
            // while continuity prevents flicker near straight-limb singularities.
            float score = poleScore * 0.72f + continuity * 0.28f;

            bool better;
            if (side == 0) better = true;
            else if (anatomical != bestAnatomical && MathF.Abs(error - bestError) <= 0.0025f)
                better = anatomical;
            else if (MathF.Abs(error - bestError) <= BendTolerance)
                better = score > bestScore;
            else
                better = error < bestError;

            if (!better) continue;
            bestError = error; bestScore = score; bestAnatomical = anatomical;
            candidates[0] = candidateUpper; candidates[1] = candidateLower;
            candidates[2] = joint.X; candidates[3] = joint.Y;
        }
        upperAngle = candidates[0];
        lowerAngle = candidates[1];
        mid = new Vector2(candidates[2], candidates[3]);
        reached = mid + Rotate(lowerBone, lowerAngle);
    }

    private const float BendTolerance = 0.0004f;

    internal static float ChainLength(float upper, float lower, float bend) =>
        MathF.Sqrt(MathF.Max(0, upper * upper + lower * lower + 2 * upper * lower * MathF.Cos(bend)));
}
