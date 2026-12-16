using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal static class VehicleSeatPose
{
    internal const float Recline = .3f;
    private const float FootReach = .5f, FootDrop = .42f, ArmExtension = .85f, StickDrop = .55f, LeverDrop = 1.15f, HeadLevel = .7f;

    internal const float HeadClearance = .04f;

    internal static void Seated(HumanoidSkeleton skeleton, Vector2 hip, Vector2 up, float rotation, float facing, Vector2 ceiling, ref HumanoidPose pose, bool controls = true)
    {
        Vector2 forward = new Vector2(up.Y, -up.X) * facing;
        pose = default;
        pose.Direction = facing;
        pose.TorsoAngle = pose.WaistAngle = rotation + facing * Recline;
        pose.HeadAngle = rotation + facing * Recline * (1 - HeadLevel);
        Vector2 waistAnchor = skeleton.Has(HumanoidBone.Waist) ? skeleton.AnchorOnParent(HumanoidBone.Waist) : new Vector2(0, -.27f);
        pose.Torso = hip - HumanoidPoseSolver.Rotate(waistAnchor, pose.TorsoAngle);
        float excess = Vector2.Dot(HeadTop(skeleton, in pose, up) - ceiling, up) + HeadClearance;
        if (excess > 0f) { hip -= up * excess; pose.Torso -= up * excess; }
        pose.LeftArmAngle = pose.RightArmAngle = rotation;
        pose.LeftThighAngle = pose.RightThighAngle = rotation - facing * .8f;
        pose.LeftFoot = pose.RightFoot = HumanoidEffector.At(hip + forward * FootReach - up * FootDrop, rotation);
        pose.RightHand = HumanoidEffector.At(Reach(skeleton, pose, HumanoidBone.RightArm, HumanoidBone.RightForearm, HumanoidBone.RightHand, forward, up, controls ? StickDrop : LeverDrop));
        pose.LeftHand = HumanoidEffector.At(Reach(skeleton, pose, HumanoidBone.LeftArm, HumanoidBone.LeftForearm, HumanoidBone.LeftHand, forward, up, LeverDrop));
        pose.Collider = hip;
        pose.ColliderAngle = rotation;
        pose.ColliderMode = HumanoidColliderMode.Disabled;
    }

    internal static Vector2 HeadTop(HumanoidSkeleton skeleton, in HumanoidPose pose, Vector2 up)
    {
        if (!skeleton.Has(HumanoidBone.Head)) return pose.Torso;
        Vector2 neck = pose.Torso + HumanoidPoseSolver.Rotate(skeleton.AnchorOnParent(HumanoidBone.Head), pose.TorsoAngle);
        Vector2 anchor = skeleton.AnchorOnChild(HumanoidBone.Head);
        return neck - HumanoidPoseSolver.Rotate(anchor, pose.HeadAngle) + up * anchor.Length();
    }

    private static Vector2 Reach(HumanoidSkeleton skeleton, in HumanoidPose pose, HumanoidBone arm, HumanoidBone forearm, HumanoidBone hand, Vector2 forward, Vector2 up, float drop)
    {
        Vector2 shoulder = pose.Torso + HumanoidPoseSolver.Rotate(skeleton.AnchorOnParent(arm), pose.TorsoAngle);
        float length = (skeleton.AnchorOnChild(arm) - skeleton.AnchorOnParent(forearm)).Length() + (skeleton.AnchorOnChild(forearm) - skeleton.AnchorOnParent(hand)).Length();
        return shoulder + (forward * MathF.Cos(drop) - up * MathF.Sin(drop)) * length * ArmExtension;
    }
}
