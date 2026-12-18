using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal enum HumanoidColliderMode : byte { Follow, Disabled }

internal struct HumanoidEffector
{
    internal Vector2 Target;
    internal float Angle;
    internal float Bend;
    internal float Contact;
    internal bool Active;
    internal Vector2 SurfaceNormal;

    internal static HumanoidEffector At(Vector2 target, float angle = float.NaN, float bend = 0, float contact = 0) =>
        new() { Target = target, Angle = angle, Bend = bend, Contact = contact, Active = true };
}

internal struct HumanoidPose
{
    internal Vector2 Torso;
    internal float TorsoAngle, WaistAngle, HeadAngle;
    internal float Direction;
    internal HumanoidEffector LeftHand, RightHand, LeftFoot, RightFoot;
    internal float LeftArmAngle, RightArmAngle, LeftThighAngle, RightThighAngle;
    internal Vector2 Collider;
    internal float ColliderAngle;
    internal HumanoidColliderMode ColliderMode;
    internal int ColliderIndex;
    internal Vector2 Velocity;
    internal float AngularVelocity;
    internal uint VisibleBones, CollidingBones;
    internal bool Clipped, BehindVehicle;
    internal Vector2 ClipOrigin, ClipNormal;
    internal bool AuthoredTrajectory;
    internal float ContactTolerance;
    internal bool LimitHead;
    internal Vector2 CeilingNormal;
    internal float CeilingOffset;
    internal bool ExtendedHipFlexion;
    internal float FreeLimbAngularSpeed;
    internal float DynamicsSoftness;
    internal bool Rejected;
}
