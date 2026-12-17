using Microsoft.Xna.Framework;
using Vostok.Vehicles.Animation;
using System;
using static Vostok.Vehicles.Animation.HumanoidBone;

internal static class Rig
{
    internal static HumanoidSkeleton Test(float facing, float factor = 1)
    {
        HumanoidSkeleton rig = new();
        rig.SetRoot();
        void Joint(HumanoidBone child, float x, float y, float a, float b, float lo = -3.14f, float hi = 3.14f)
        {
            rig.SetJoint(child, new Vector2(x * facing, y) * factor, new Vector2(a * facing, b) * factor, true, true,
                facing > 0 ? lo : -hi, facing > 0 ? hi : -lo);
        }
        Joint(Head, 0, .24f, 0, -.116f, -.95f, 1.1f);
        Joint(Waist, 0, -.205f, 0, .085f, -1.2f, 1.2f);
        rig.SetContactShape(Head, .012f * factor, .04f * factor, .115f * factor);
        foreach (var side in new[] { -1f, 1f })
        {
            HumanoidBone arm = side < 0 ? LeftArm : RightArm, leg = side < 0 ? LeftThigh : RightThigh;
            Joint(arm, .017f * side, .17f, 0, .136f);
            Joint(arm + 1, 0, -.153f, 0, .126f, 0f, 2.60f);
            Joint(arm + 2, 0, -.124f, 0, .069f, -1.08f, 1.08f);
            Joint(leg, .021f * side, -.036f, 0, .175f, -1.02f, 1.7453293f);
            Joint(leg + 1, 0, -.206f, 0, .185f, -2.59f, 0);
            Joint(leg + 2, 0, -.19f, -.04f, .04f, -.78f, 1.04f);
            rig.SetContactShape(leg + 2, .072f * factor, .008f * factor, .046f * factor);
        }
        rig.Commit();
        return rig;
    }
}
