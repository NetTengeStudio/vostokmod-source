using System;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Animation;

internal readonly struct C4310CabMotion
{
    internal const float Units = 200f, StanceX = -2.035f, LaunchX = -2.86f, StepX = -3.17f;
    internal const float Pull = .46f, Stop = 1.46f, Shut = 3.91f, Latch = 4.77f, Finish = 5.19f, Cross = 3.68f;
    internal static readonly Vector3 Pivot = new(-3.4123945f, 1.31055f, 1.1297f);
    internal static readonly Vector3 Handle = new(-2.368f, 1.222f, 1.14859f);
    internal static readonly Vector3 Palm = new(-2.55f, 1.20f, .97562f);
    internal static readonly Vector3 BackPost = new(-2.30f, 1.18f, 1.1067f);
    internal static readonly Vector3 TopPost = new(-3.418f, 1.110f, 1.1168f);
    internal static readonly Vector3 LowPost = new(-3.418f, .965f, 1.1139f);
    internal static readonly Vector3 Sill = new(-3.06f, .601365f, 1.035f);
    internal static readonly Vector3 FrontRest = new(-3.27f, .7875f, .66f), RearRest = new(-3.15f, .7608f, .54f);
    internal static Vector3 Step(bool mirrored) => new(StepX, mirrored ? .306225f : .31039f, 1.058f);
    private static readonly MeshArticulation.PartShape Leaf = new(6, 0, Pivot, new(-3.4123945f, .579875f, 1.014f), new(-2.323794f, 2.0413f, 1.1297f));
    private readonly Vector2 start, seat;
    private readonly float height, scale, walk;
    private readonly int strides;
    internal readonly float Duration, Approach;
    internal bool Active => Duration > 0;
    internal float Clear => Finish - Cross;

    internal C4310CabMotion(Vector2 localStart, Vector2 localSeat, float standingHeight, float metresPerUnit)
    {
        start = localStart / Units;
        seat = localSeat / Units;
        height = standingHeight / Units;
        scale = Units * metresPerUnit;
        float distance = MathF.Abs(start.X - StanceX);
        strides = Math.Max(1, (int)MathF.Ceiling(distance / (height * .54f)));
        walk = distance < .001f ? 0f : MathF.Max(strides * .59f, distance * scale / VehicleDoorMotion.WalkMetresPerSecond);
        Approach = walk + .23f;
        Duration = Approach + Finish;
    }

    internal float Seconds(float t, bool exiting) => Math.Clamp(exiting ? 1f - t : t, 0f, 1f) * Duration - Approach;
    internal static int Collider(float s) => s >= 1.97f ? 1 : 0;
    internal static bool Stable(in VehicleDoorFrame anchor, in VehicleDoorFrame current, Vector2 velocity, float angular) =>
        anchor.Valid && current.Valid && anchor.Direction == current.Direction &&
        velocity.LengthSquared() <= .04f && MathF.Abs(angular) <= .12f &&
        Vector2.DistanceSquared(anchor.Origin, current.Origin) <= 12f * 12f && MathF.Abs(current.Rotation - anchor.Rotation) <= .035f;
    internal bool Moving(float from, float to, bool exiting)
    {
        float a = Seconds(from, exiting), b = Seconds(to, exiting);
        return a != b && (MathF.Min(a, b) < Stop && MathF.Max(a, b) > Pull || MathF.Min(a, b) < Latch && MathF.Max(a, b) > Shut);
    }
    private static float Phase(float s, float a, float b) => VehicleAnimationMath.Ease((s - a) / (b - a));
    private static float Pin(float s, float a, float b) => Phase(s, a - .06f, a) * (1f - Phase(s, b, b + .06f));
    private static Vector2 Move(Vector2 a, Vector2 b, float t, float lift = 0f) =>
        Vector2.Lerp(a, b, t) + new Vector2(0, 16f * t * t * (1f - t) * (1f - t) * lift);
    internal static float Opening(float s) => Math.Clamp(MathF.Min((s - Pull) / (Stop - Pull), (Latch - s) / (Latch - Shut)), 0f, 1f);
    internal static Vector3 OnLeaf(Vector3 p, float opening) =>
        Vector3.Transform(p, MeshArticulation.Hatch(in Leaf, opening, HatchHinge.Leaf));
    internal static float GroundWeight(float s) => 1f - Phase(s, 1.62f, 2.39f);

    private Vector2 Walk(float cycle, bool first, float spread, out float plant)
    {
        float n = MathF.Min(strides - 1, MathF.Floor(cycle)), phase = cycle - n - (first ? .02f : .52f);
        float step = Phase(phase, 0, .45f);
        float distance = (StanceX - start.X) / strides;
        plant = 1 - Phase(phase, -.02f, 0) * (1 - Phase(phase, .45f, .48f));
        return new(start.X + spread + (n + step) * distance, start.Y - height + MathF.Abs(distance) * .54f * step * (1 - step));
    }

    private static Vector2 Ground(Vector2 point, in Matrix relative) => Vector2.Transform(point * Units, relative) / Units;

    internal struct Sample
    {
        internal Vector2 Hip, Root, Hand, Support, Boot, Trail, Normal, TrailNormal;
        internal float Grip, Brace, Plant, Rest, Lean, Pelvis, Gaze, Direction, Tip, Push;
    }

    internal Sample Evaluate(float s, bool exiting, in Matrix relative, float yaw, float opening, bool held = false)
    {
        float heading = MathF.Cos(yaw), c = MathF.Abs(heading), z = MathF.Sin(yaw);
        Vector2 Project(Vector3 p) => new(p.X * c + p.Z * z, p.Y);
        Vector2 seated = new(seat.X * c, seat.Y);
        float floor = start.Y - height, spread = .11f * height;
        float stride = walk <= 0 ? 1 : Math.Clamp(1f + (s + .23f) / walk, 0, 1);
        float cycle = stride * strides, gait = MathF.Sin(cycle * MathF.Tau);
        float toDoor = start.X < StanceX ? 1 : -1;
        float direction = s < -.1f ? (exiting ? -toDoor : toDoor) : -1;
        float transfer = Phase(s, .88f, 1.43f), align = Phase(s, 1.36f, 1.94f);
        float pull = Phase(s, 1.76f, 2.20f), rise = Phase(s, 2.085f, 2.73f), over = Phase(s, 3.02f, 3.47f);
        float tuck = Phase(s, 3.32f, 3.91f), relax = Phase(s, 4.36f, 5.15f);
        float reach = held ? 0f : Phase(s, -.115f, .37f) * (1f - Phase(s, .85f, 1.28f));
        float grounded = GroundWeight(s);
        float stretch = Math.Clamp((1.13f - height) * 12.2f, .12f, .965f);
        float tip = stretch * reach;
        Vector2 walkHip = new(MathHelper.Lerp(start.X, StanceX, stride) + (1.13f * z - .015f) * reach - .012f * tip,
            floor + height * (.754f + .018f * gait * gait + .018f * reach) + tip * .074f);
        Vector2 hip = Vector2.Lerp(walkHip, new(-2.334f, floor + height * .695f), transfer);
        hip = Vector2.Lerp(hip, new(-2.793f, floor + height * .743f), align);
        hip = Vector2.Lerp(hip, new(-2.967f, floor + height * .758f), pull);
        hip = Vector2.Lerp(hip, new(-2.918f, .986f), rise);
        hip = Vector2.Lerp(hip, new(-2.826f, 1.117f), over);
        hip = Vector2.Lerp(hip, seated + new Vector2(.024f, .294f), tuck);
        hip = Vector2.Lerp(hip, seated + new Vector2(.134f, .294f), relax);
        float draw = Phase(s, 3.06f, 3.63f) * (1 - Phase(s, 4.12f, 4.55f));
        hip -= new Vector2(.109f, .052f) * draw;
        hip = Vector2.Lerp(hip, Ground(hip, in relative), grounded);
        float lean = .115f * reach + .051f * tip + .29f * align + .145f * pull - .176f * rise + .125f * tuck - .242f * relax;
        float pelvis = -.23f * pull - .15f * over + .094f * relax - .14f * Phase(s, 2.12f, 2.36f) * (1f - Phase(s, 2.43f, 2.74f));
        float gaze = -.749f * reach - .08f * tip + .24f * transfer - .78f * pull + .79f * rise + .15f * tuck - .35f * relax;
        Vector2 root = hip + new Vector2(0, height * .246f);
        root = Vector2.Lerp(root, seated, tuck);

        Vector2 a = Walk(cycle, toDoor > 0, -spread + .085f * stretch, out float plant);
        Vector2 b = Walk(cycle, toDoor < 0, spread - .11f * stretch, out float rest);
        a = Ground(Move(a, new(-2.614f, floor), Phase(s, .90f, 1.225f), .076f), in relative);
        b = Ground(Move(b, new(LaunchX, floor), Phase(s, 1.355f, 1.795f), .108f), in relative);
        float step = Phase(s, 1.935f, 2.32f), follow = Phase(s, 2.29f, 3.13f), inside = Phase(s, 3.33f, 3.90f);
        bool mirrored = heading < 0;
        Vector2 foothold = Project(Step(mirrored));
        Vector2 sill = Project(Sill);
        a.X = MathHelper.Lerp(MathHelper.Lerp(a.X, -2.760f, Phase(s, 1.92f, 2.24f)), foothold.X, Phase(s, 2.407f, 2.587f));
        a.Y = MathHelper.Lerp(a.Y, hip.Y - .438f * height, step);
        a.Y = MathHelper.Lerp(a.Y, foothold.Y + .052f, Phase(s, 2.392f, 2.507f)) - .052f * Phase(s, 2.513f, 2.587f);
        a = Move(a, Project(FrontRest), inside, .122f);
        float bypass = MathHelper.Lerp(b.X, -2.773f, Phase(s, 2.29f, 2.615f));
        b = Move(b, sill + new Vector2(0, .014f), follow, .073f);
        b.X = MathHelper.Lerp(bypass, sill.X, Phase(s, 2.735f, 3.045f));
        b.Y -= .014f * Phase(s, 3.13f, 3.21f);
        b = Move(b, Project(RearRest), Phase(s, 3.91f, 4.35f), .055f);
        plant *= (1 - Pin(s, .90f, 1.225f)) * (1 - Phase(s, 1.86f, 1.92f));
        plant += Phase(s, 2.587f, 2.615f) * (1f - Phase(s, 3.27f, 3.33f));
        rest *= (1 - Pin(s, 1.355f, 1.795f)) * (1 - Phase(s, 2.245f, 2.29f));
        rest += Pin(s, 3.27f, 3.85f);
        float settle = Phase(s, 4.84f, 4.96f);
        plant += settle;
        rest += settle;
        Vector2 normal = Vector2.Normalize(Vector2.TransformNormal(Vector2.UnitY, relative));
        Vector2 stepNormal = Vector2.Normalize(new Vector2(mirrored ? .1028f : .091f, 1));
        Vector2 footwell = Vector2.Normalize(new(.2215f, 1));
        Vector2 firstNormal = Vector2.Lerp(Vector2.Lerp(normal, stepNormal, step), footwell, inside);
        Vector2 secondNormal = Vector2.Lerp(Vector2.Lerp(normal, new(.10051f, .99451f), follow), footwell, Phase(s, 3.91f, 4.35f));

        Vector2 latch = Project(OnLeaf(Handle, MathF.Min(opening, Opening(.81f)))), panel = Project(OnLeaf(Palm, opening));
        float swing = gait * .106f;
        float arm = MathHelper.Lerp(exiting ? -toDoor : toDoor, -1f, Phase(s, -.32f, .085f));
        Vector2 left = hip + new Vector2(arm * (.11f + swing), -.075f);
        Vector2 right = hip + new Vector2(arm * (.064f - swing), -.093f);
        if (!held)
        {
            float lift = Phase(s, -.16f, .34f);
            left = Move(left, latch, lift, .058f);
            left.X -= .47f * lift * (1f - lift);
        }
        left = Move(left, hip + new Vector2(-.258f, .14f), Phase(s, .81f, 1.33f), .038f);
        left = Move(left, Project(TopPost), Phase(s, 1.59f, 2.105f), .082f);
        left = Move(left, seated + new Vector2(-.287f, .433f), Phase(s, 3.20f, 3.8f), .035f);
        float extend = Phase(s, .155f, .72f);
        right = Move(right, Project(BackPost), extend, .046f);
        right.X -= .62f * extend * (1 - extend);
        right = Move(right, hip + new Vector2(-.368f, .315f), Phase(s, .966f, 1.36f), .10f);
        right = Move(right, Project(LowPost), Phase(s, 1.37f, 1.936f), .072f);
        right = Move(right, panel, Phase(s, 2.695f, 3.6f), .035f);
        right = Move(right, seated + new Vector2(-.241f, .538f), held ? Phase(s, 3.94f, 4.46f) : Phase(s, 4.84f, 5.17f));
        float grip = (held ? 0f : Pin(s, .4f, .73f)) + Pin(s, 2.165f, 3.14f);
        float brace = Pin(s, .78f, .91f) + Pin(s, 1.996f, 2.635f) + Pin(s, 3.66f, held ? 3.88f : 4.78f);
        return new Sample { Hip = hip, Root = root, Hand = left, Support = right, Boot = a, Trail = b, Normal = firstNormal,
            TrailNormal = secondNormal, Grip = grip, Brace = brace, Plant = plant, Rest = rest, Lean = lean, Pelvis = pelvis,
            Gaze = gaze, Direction = direction, Tip = tip, Push = .84f * Phase(s, 2.02f, 2.24f) * (1f - Phase(s, 2.29f, 2.49f)) };
    }

    private static HumanoidEffector Boot(Vector2 target, Vector2 normal, float weight) =>
        new() { Active = true, Target = target, SurfaceNormal = normal, Angle = MathF.Atan2(-normal.X, normal.Y), Contact = weight };

    internal static void Compose(HumanoidSkeleton rig, in Sample sample, float ratio, float direction, float rotation, Vector2 origin, ref HumanoidPose pose)
    {
        Matrix m = Matrix.CreateScale(ratio * direction, ratio, 1) * Matrix.CreateRotationZ(rotation);
        Vector2 Point(Vector2 p) => origin + Vector2.TransformNormal(p, m);
        Vector2 Normal(Vector2 n) => Vector2.Normalize(Vector2.TransformNormal(n, m));
        float facing = sample.Direction * direction;
        pose = default;
        pose.Direction = facing;
        pose.Collider = Point(sample.Root);
        pose.ColliderAngle = rotation;
        pose.ColliderMode = HumanoidColliderMode.Disabled;
        pose.TorsoAngle = rotation - facing * sample.Lean;
        pose.WaistAngle = rotation - facing * sample.Pelvis;
        pose.HeadAngle = rotation - facing * sample.Gaze;
        pose.Torso = Point(sample.Hip) + HumanoidPoseSolver.Rotate(rig.AnchorOnChild(HumanoidBone.Waist), pose.WaistAngle)
            - HumanoidPoseSolver.Rotate(rig.AnchorOnParent(HumanoidBone.Waist), pose.TorsoAngle);
        pose.LeftHand = HumanoidEffector.At(Point(sample.Hand), contact: sample.Grip);
        pose.RightHand = HumanoidEffector.At(Point(sample.Support), contact: sample.Brace);
        pose.LeftFoot = Boot(Point(sample.Boot), Normal(sample.Normal), sample.Plant);
        pose.RightFoot = Boot(Point(sample.Trail), Normal(sample.TrailNormal), sample.Rest);
        pose.LeftFoot.Angle -= facing * sample.Tip;
        pose.RightFoot.Angle -= facing * (sample.Tip + sample.Push);
        pose.LeftArmAngle = pose.RightArmAngle = pose.LeftThighAngle = pose.RightThighAngle = rotation;
        pose.AuthoredTrajectory = pose.ExtendedHipFlexion = true;
        pose.FreeLimbAngularSpeed = 16f;
        pose.ContactTolerance = .056f;
    }

    internal void Pose(HumanoidSkeleton rig, float s, bool exiting, in Matrix relative, float yaw, float opening, float direction,
        float rotation, Vector2 origin, float headRadius, ref HumanoidPose pose, bool held = false)
    {
        Sample sample = Evaluate(s, exiting, in relative, yaw, opening, held);
        Compose(rig, in sample, scale, direction, rotation, origin, ref pose);
        pose.BehindVehicle = s >= Cross;
        pose.ColliderIndex = Collider(s);
        if (s < 2.76f) return;
        pose.LimitHead = true;
        pose.CeilingNormal = new(-MathF.Sin(rotation), MathF.Cos(rotation));
        pose.CeilingOffset = Vector2.Dot(origin, pose.CeilingNormal) + 2.028f * scale - headRadius;
    }
}
