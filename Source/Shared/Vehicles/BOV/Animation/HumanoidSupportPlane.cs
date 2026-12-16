using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal static class HumanoidSupportPlane
{
    internal static bool Project(HumanoidSkeleton rig, HumanoidBone upper, HumanoidBone lower, HumanoidBone end,
        Vector2 hip, float parentAngle, ref HumanoidEffector foot)
    {
        Vector2 u = rig.AnchorOnParent(lower) - rig.AnchorOnChild(upper), l = rig.AnchorOnParent(end) - rig.AnchorOnChild(lower);
        Vector2 normal = foot.SurfaceNormal;
        if (normal.LengthSquared() < .9f || !float.IsFinite(foot.Angle)) return false;
        Vector2 offset = rig.SurfaceOffset(end, foot.Angle, normal) + HumanoidPoseSolver.Rotate(rig.AnchorOnChild(end), foot.Angle);
        Vector2 ankle = foot.Target + offset;
        float best = float.PositiveInfinity;
        Vector2 result = foot.Target;
        float distance = Vector2.Distance(hip, ankle), a = u.Length(), b = l.Length();
        if (distance > 1e-6f && distance <= a + b && distance >= MathF.Abs(a - b))
        {
            float heading = MathF.Atan2(ankle.Y - hip.Y, ankle.X - hip.X);
            float spread = MathF.Acos(Math.Clamp((a * a + distance * distance - b * b) / (2 * a * distance), -1, 1));
            for (int side = -1; side <= 1; side += 2)
            {
                float ua = heading + side * spread - MathF.Atan2(u.Y, u.X);
                Vector2 delta = ankle - hip - HumanoidPoseSolver.Rotate(u, ua);
                float la = MathF.Atan2(delta.Y, delta.X) - MathF.Atan2(l.Y, l.X);
                Candidate(rig, upper, lower, end, hip, parentAngle, in foot, u, l, offset, ua, la, ref best, ref result);
            }
            if (best < 1e-10f) return true;
        }
        for (int kind = 0; kind < 3; kind++)
        {
            HumanoidBone joint = kind == 0 ? upper : kind == 1 ? lower : end;
            if (!rig.Limits(joint, out float minimum, out float maximum, out float reference, out bool childB)) continue;
            for (int boundary = 0; boundary < 2; boundary++)
            {
                float relative = (childB ? 1 : -1) * ((boundary == 0 ? minimum : maximum) + reference);
                float ua = 0, la = 0;
                Vector2 origin, vector;
                if (kind == 0) { ua = parentAngle + relative; origin = hip + HumanoidPoseSolver.Rotate(u, ua); vector = l; }
                else if (kind == 1) { origin = hip; vector = u + HumanoidPoseSolver.Rotate(l, relative); }
                else { la = foot.Angle - relative; origin = hip + HumanoidPoseSolver.Rotate(l, la); vector = u; }
                float radius = vector.Length();
                if (radius < 1e-6f) continue;
                float cosine = Vector2.Dot(ankle - origin, normal) / radius;
                if (cosine < -1 || cosine > 1) continue;
                float center = MathF.Atan2(normal.Y, normal.X) - MathF.Atan2(vector.Y, vector.X), arc = MathF.Acos(cosine);
                for (int side = -1; side <= 1; side += 2)
                {
                    float angle = center + side * arc;
                    if (kind == 0) la = angle;
                    else { ua = angle; if (kind == 1) la = ua + relative; }
                    Candidate(rig, upper, lower, end, hip, parentAngle, in foot, u, l, offset, ua, la, ref best, ref result);
                }
            }
        }
        if (!float.IsFinite(best)) return false;
        foot.Target = result;
        return true;
    }

    private static void Candidate(HumanoidSkeleton rig, HumanoidBone upper, HumanoidBone lower, HumanoidBone end,
        Vector2 hip, float parent, in HumanoidEffector foot, Vector2 u, Vector2 l, Vector2 offset, float ua, float la, ref float best, ref Vector2 result)
    {
        if (MathF.Abs(MathHelper.WrapAngle(rig.ClampRelativeAngle(upper, parent, ua) - ua)) > 1e-4f ||
            MathF.Abs(MathHelper.WrapAngle(rig.ClampRelativeAngle(lower, ua, la) - la)) > 1e-4f ||
            MathF.Abs(MathHelper.WrapAngle(rig.ClampRelativeAngle(end, la, foot.Angle) - foot.Angle)) > 1e-4f) return;
        Vector2 point = hip + HumanoidPoseSolver.Rotate(u, ua) + HumanoidPoseSolver.Rotate(l, la) - offset;
        float score = Vector2.DistanceSquared(point, foot.Target);
        if (score >= best) return;
        best = score; result = point;
    }
}
