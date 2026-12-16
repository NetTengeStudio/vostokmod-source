using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal enum BodyLimb : byte { LeftHand, RightHand, LeftFoot, RightFoot }

internal enum BodySupport : byte { Seat, Feet, Hang }

internal struct BodyAnchor
{
    internal Vector2 Point, Normal;
    internal bool Ground;

    internal static BodyAnchor At(Vector2 point, Vector2 normal, bool ground = false) => new() { Point = point, Normal = normal, Ground = ground };
}

internal struct BodyMove
{
    internal BodyLimb Limb;
    internal BodyAnchor To;
    internal bool Release, Dangle;
    internal float Lift, Delay;

    internal static BodyMove Reach(BodyLimb limb, BodyAnchor to, float delay = 0) => new() { Limb = limb, To = to, Delay = delay };
    internal static BodyMove Step(BodyLimb limb, BodyAnchor to, float lift, float delay = 0) => new() { Limb = limb, To = to, Lift = lift, Delay = delay };
    internal static BodyMove Hang(BodyLimb limb, BodyAnchor to, float lift, float delay = 0) => new() { Limb = limb, To = to, Lift = lift, Delay = delay, Dangle = true };
    internal static BodyMove Let(BodyLimb limb, float delay = 0) => new() { Limb = limb, Release = true, Delay = delay };
}

internal sealed class BodyBeat
{
    internal VehicleDoorAction Action;
    internal BodyMove[] Moves = Array.Empty<BodyMove>();
    internal BodySupport Support = BodySupport.Feet;
    internal float Load = .5f, Crouch, Lean, Hang, Hold, Overlap = 1, Lead, Stiffness = 1, Flex;
    internal float Gaze = float.NaN;
    internal Vector2? LookAt;
    internal BodyLimb? Stance;
    internal float Facing;
    internal bool Settle, ClearsDoor, EndsInterior, EndsApproach;
    internal float SwingGain = 1;
}

internal struct BodyFrame
{
    internal Vector2 Hip, LeftHand, RightHand, LeftFoot, RightFoot, LeftNormal, RightNormal;
    internal float Lean, Pelvis, Gaze, Facing;
    internal float LeftHandContact, RightHandContact, LeftFootContact, RightFootContact;
    internal float Seated, Suspended, Load;
    internal float BodyGround, LeftHandGround, RightHandGround, LeftFootGround, RightFootGround;
    internal VehicleDoorAction Action;
}

internal readonly struct BodyProportions
{
    internal readonly float Height, HipStand, ArmReach, ShoulderRise, HeadTop, MetresPerUnit;

    internal BodyProportions(float height, float hipStand, float armReach, float shoulderRise, float headTop, float metresPerUnit)
    {
        Height = height; HipStand = hipStand; ArmReach = armReach; ShoulderRise = shoulderRise; HeadTop = headTop; MetresPerUnit = metresPerUnit;
    }

    internal static BodyProportions Nominal(float height, float metresPerUnit) =>
        new(height, height * .74f, height * .44f, height * .43f, height * .77f, metresPerUnit);

    internal float GravityUnits => 9.81f / MetresPerUnit;
    internal float Metres(float units) => units * MetresPerUnit;
}
