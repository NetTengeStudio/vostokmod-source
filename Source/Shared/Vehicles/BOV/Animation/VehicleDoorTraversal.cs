using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal sealed class VehicleDoorTraversal
{
    private sealed class Baked
    {
        internal BodyScript Exit, Enter;
    }

    private readonly DoorScene scene;
    private readonly VehicleDoorGeometry geometry;
    private readonly VehicleDoorGeometry.Route route;
    private readonly Vector2 seat;
    private readonly float height, forward, ceiling, headExtent;
    private readonly bool controls;
    private readonly Baked baked;
    internal float Duration => baked.Enter.Duration;
    internal float ExitDuration => baked.Exit.Duration;
    internal float EnterClearSeconds => baked.Enter.ClearSeconds;
    internal float ExitClearSeconds => baked.Exit.ClearSeconds;
    internal float ExitInteriorSeconds => baked.Exit.InteriorSeconds;
    internal float EnterApproachSeconds => baked.Enter.ApproachSeconds;

    internal VehicleDoorTraversal(Vector2 destination, Vector2 sill, Vector2 seat, float ground, float height,
        float forward, float metresPerUnit, VehicleDoorGeometry geometry, float side, float ceiling, float groundSlope, bool controls, float headExtent)
    {
        this.height = height; this.seat = seat; this.forward = forward; this.ceiling = ceiling; this.controls = controls;
        this.geometry = geometry; this.headExtent = headExtent;
        route = side < 0 ? geometry.Negative : geometry.Positive;
        scene = new DoorScene(destination, sill, seat, ground, height, forward, groundSlope, geometry, route, controls, ceiling);
        baked = Bake(BodyProportions.Nominal(height, metresPerUnit));
    }

    private Baked Bake(in BodyProportions body)
    {
        BodyBeat[] exit = DoorChoreography.Exit(in scene, out BodySetup exitSetup);
        BodyBeat[] enter = DoorChoreography.Enter(in scene, out BodySetup enterSetup);
        return new Baked { Exit = BodySimulator.Bake(in body, in exitSetup, exit), Enter = BodySimulator.Bake(in body, in enterSetup, enter) };
    }

    private BodyScript Script(bool exiting) => exiting ? baked.Exit : baked.Enter;

    private BodyFrame Frame(float t, bool exiting)
    {
        BodyScript script = Script(exiting);
        return script.Sample(Math.Clamp(t, 0, 1) * script.Duration, out _, out _);
    }

    internal float Facing(float t, bool exiting) => Frame(t, exiting).Facing;
    internal VehicleDoorAction Action(float t, bool exiting) => Frame(t, exiting).Action;

    private static Vector2 Space(Vector2 value, float ground, in Matrix transform) =>
        ground <= 0 ? value : Vector2.Lerp(value, Vector2.Transform(value, transform), ground);

    internal void Evaluate(float t, bool exiting, out Vector2 root, Span<Vector2> points, out float lean, in Matrix exteriorToVehicle)
    {
        BodyFrame f = Frame(t, exiting);
        Vector2 hip = Space(f.Hip, f.BodyGround, in exteriorToVehicle);
        root = hip + new Vector2(0, height * .3f);
        points[0] = Space(f.LeftHand, f.LeftHandGround, in exteriorToVehicle);
        points[1] = Space(f.RightHand, f.RightHandGround, in exteriorToVehicle);
        points[2] = Space(f.LeftFoot, f.LeftFootGround, in exteriorToVehicle);
        points[3] = Space(f.RightFoot, f.RightFootGround, in exteriorToVehicle);
        lean = -f.Facing * f.Lean;
        points[4] = root;
        points[6] = hip;
        points[5] = hip + new Vector2(-MathF.Sin(lean), MathF.Cos(lean)) * height * .62f;
    }

    internal float GroundWeight(float t, bool exiting, byte bit)
    {
        BodyFrame f = Frame(t, exiting);
        return bit switch { 1 => f.LeftHandGround, 2 => f.RightHandGround, 4 => f.LeftFootGround, 8 => f.RightFootGround, _ => f.BodyGround };
    }

    internal Vector2 FootNormal(float t, bool exiting, bool left, in Matrix exteriorToVehicle)
    {
        BodyFrame f = Frame(t, exiting);
        Vector2 normal = left ? f.LeftNormal : f.RightNormal;
        float ground = left ? f.LeftFootGround : f.RightFootGround;
        if (ground > 0) normal = Vector2.Lerp(normal, Vector2.TransformNormal(normal, exteriorToVehicle), ground);
        return normal.LengthSquared() > 1e-8f ? Vector2.Normalize(normal) : Vector2.UnitY;
    }

    internal void Contacts(float t, bool exiting, out float lh, out float rh, out float lf, out float rf)
    {
        BodyFrame f = Frame(t, exiting);
        lh = f.LeftHandContact; rh = f.RightHandContact; lf = f.LeftFootContact; rf = f.RightFootContact;
    }

    internal void AuthorPose(HumanoidSkeleton skeleton, float t, bool exiting, in Matrix transform, float direction, float rotation, Matrix? exteriorToVehicle, ref HumanoidPose pose)
    {
        BodyFrame f = Frame(t, exiting);
        Matrix exterior = exteriorToVehicle ?? Matrix.Identity;
        Vector2 cabinUp = new(-MathF.Sin(rotation), MathF.Cos(rotation));
        Vector2 up = Vector2.Normalize(Vector2.Lerp(cabinUp, Vector2.UnitY, f.BodyGround));
        Vector2 right = new(up.Y, -up.X);
        float basis = MathF.Atan2(-up.X, up.Y), facing = pose.Direction;
        pose.TorsoAngle = basis - facing * f.Lean;
        pose.WaistAngle = basis - facing * f.Pelvis;
        pose.HeadAngle = basis - facing * f.Gaze;
        Vector2 waist = Vector2.Transform(Space(f.Hip, f.BodyGround, in exterior), transform);

        float seated = f.Seated;
        HumanoidPose native = default;
        if (seated > 0)
        {
            VehicleSeatPose.Seated(skeleton, Vector2.Transform(seat, transform), cabinUp, rotation, forward * direction,
                Vector2.Transform(new Vector2(seat.X, ceiling), transform), ref native, controls);
            native.Rejected |= !geometry.TrySeatedFeet(skeleton, in transform, ref native);
            pose.Rejected |= native.Rejected;
            float blend = 1 - Smooth(seated);
            pose.TorsoAngle = Angle(native.TorsoAngle, pose.TorsoAngle, blend);
            pose.WaistAngle = Angle(native.WaistAngle, pose.WaistAngle, blend);
            pose.HeadAngle = Angle(native.HeadAngle, pose.HeadAngle, blend);
            Blend(ref pose.LeftHand, in native.LeftHand, blend); Blend(ref pose.RightHand, in native.RightHand, blend);
        }

        float x = Vector2.Dot(waist, right), y = Vector2.Dot(waist, up);
        y = BoundHeight(skeleton, HumanoidBone.LeftThigh, HumanoidBone.LeftLeg, HumanoidBone.LeftFoot, in pose.LeftFoot, x, y, pose.WaistAngle, right, up, f.LeftFootContact);
        y = BoundHeight(skeleton, HumanoidBone.RightThigh, HumanoidBone.RightLeg, HumanoidBone.RightFoot, in pose.RightFoot, x, y, pose.WaistAngle, right, up, f.RightFootContact);
        waist = right * x + up * y;
        if (seated < 1)
        {
            for (int pass = 0; pass < 2 && (pose.LeftHand.Contact > 0 || pose.RightHand.Contact > 0); pass++)
            {
                SeparateGrip(skeleton, in pose, in pose.LeftHand, HumanoidBone.LeftArm, HumanoidBone.LeftForearm, HumanoidBone.LeftHand, right, up, ref waist);
                SeparateGrip(skeleton, in pose, in pose.RightHand, HumanoidBone.RightArm, HumanoidBone.RightForearm, HumanoidBone.RightHand, right, up, ref waist);
                float lateral = Vector2.Dot(waist, right), vertical = Vector2.Dot(waist, up);
                vertical = BoundHeight(skeleton, HumanoidBone.LeftThigh, HumanoidBone.LeftLeg, HumanoidBone.LeftFoot, in pose.LeftFoot, lateral, vertical, pose.WaistAngle, right, up, f.LeftFootContact);
                vertical = BoundHeight(skeleton, HumanoidBone.RightThigh, HumanoidBone.RightLeg, HumanoidBone.RightFoot, in pose.RightFoot, lateral, vertical, pose.WaistAngle, right, up, f.RightFootContact);
                waist = right * lateral + up * vertical;
            }
        }
        pose.Torso = waist + HumanoidPoseSolver.Rotate(skeleton.AnchorOnChild(HumanoidBone.Waist), pose.WaistAngle) -
            HumanoidPoseSolver.Rotate(skeleton.AnchorOnParent(HumanoidBone.Waist), pose.TorsoAngle);
    }

    private static float Smooth(float t) { t = Math.Clamp(t, 0, 1); return t * t * t * (t * (t * 6 - 15) + 10); }

    private static void SeparateGrip(HumanoidSkeleton rig, in HumanoidPose pose, in HumanoidEffector grip, HumanoidBone upper, HumanoidBone lower, HumanoidBone end,
        Vector2 right, Vector2 up, ref Vector2 waist)
    {
        if (grip.Contact <= 0) return;
        Vector2 a = rig.AnchorOnParent(lower) - rig.AnchorOnChild(upper), b = rig.AnchorOnParent(end) - rig.AnchorOnChild(lower);
        rig.BendRange(lower, out _, out float maximum, MathF.Atan2(b.Y, b.X) - MathF.Atan2(a.Y, a.X));
        float minimum = HumanoidPoseSolver.ChainLength(a.Length(), b.Length(), maximum) + rig.AnchorOnChild(end).Length();
        Vector2 shoulder = waist + HumanoidPoseSolver.Rotate(rig.AnchorOnChild(HumanoidBone.Waist), pose.WaistAngle) -
            HumanoidPoseSolver.Rotate(rig.AnchorOnParent(HumanoidBone.Waist), pose.TorsoAngle) + HumanoidPoseSolver.Rotate(rig.AnchorOnParent(upper), pose.TorsoAngle);
        Vector2 distance = shoulder - grip.Target;
        float vertical = Vector2.Dot(distance, up), away = -pose.Direction, lateral = Vector2.Dot(distance, right) * away;
        float desired = MathF.Sqrt(MathF.Max(0, minimum * minimum - vertical * vertical));
        if (desired > lateral && MathF.Abs(vertical) < minimum) waist += right * (away * (desired - lateral) * grip.Contact);
    }

    private static float WaistHeight(HumanoidSkeleton rig, HumanoidBone upper, HumanoidBone lower, HumanoidBone end,
        in HumanoidEffector foot, float x, float knee, float angle, Vector2 right, Vector2 up)
    {
        float a = (rig.AnchorOnParent(lower) - rig.AnchorOnChild(upper)).Length(), b = (rig.AnchorOnParent(end) - rig.AnchorOnChild(lower)).Length();
        Vector2 ankle = foot.Target + rig.SurfaceOffset(end, foot.Angle, foot.SurfaceNormal) + HumanoidPoseSolver.Rotate(rig.AnchorOnChild(end), foot.Angle);
        Vector2 hip = HumanoidPoseSolver.Rotate(rig.AnchorOnParent(upper), angle);
        float dx = x + Vector2.Dot(hip - ankle, right), reach2 = a * a + b * b + 2 * a * b * MathF.Cos(knee);
        return Vector2.Dot(ankle - hip, up) + MathF.Sqrt(MathF.Max(0, reach2 - dx * dx));
    }

    private static float BoundHeight(HumanoidSkeleton rig, HumanoidBone upper, HumanoidBone lower, HumanoidBone end,
        in HumanoidEffector foot, float x, float y, float angle, Vector2 right, Vector2 up, float contact)
    {
        float weight = Smooth((contact - .35f) / .65f);
        if (weight <= 0) return y;
        float limit = WaistHeight(rig, upper, lower, end, in foot, x, .15f, angle, right, up);
        return MathHelper.Lerp(y, MathF.Min(y, limit), weight);
    }

    private static float Angle(float a, float b, float t) => a + MathHelper.WrapAngle(b - a) * t;

    private static void Blend(ref HumanoidEffector target, in HumanoidEffector native, float t)
    {
        target.Target = Vector2.Lerp(native.Target, target.Target, t);
        if (float.IsFinite(native.Angle) && float.IsFinite(target.Angle)) target.Angle = Angle(native.Angle, target.Angle, t);
        Vector2 normal = Vector2.Lerp(native.SurfaceNormal, target.SurfaceNormal, t);
        target.SurfaceNormal = normal.LengthSquared() > 0 ? Vector2.Normalize(normal) : Vector2.Zero;
        target.Contact *= t;
    }

    internal void HeadClearance(float rootX, float scale, float rotation, in Matrix transform, ref HumanoidPose pose)
    {
        float margin = scene.CeilingMargin + headExtent;
        if (headExtent <= 0 || rootX < route.DoorMinX - margin || rootX > route.DoorMaxX + margin) return;
        pose.LimitHead = true;
        pose.CeilingNormal = new Vector2(-MathF.Sin(rotation), MathF.Cos(rotation));
        pose.CeilingOffset = Vector2.Dot(Vector2.Transform(new Vector2(0, scene.CeilingAt(rootX)), transform), pose.CeilingNormal) - headExtent * scale;
    }
}
