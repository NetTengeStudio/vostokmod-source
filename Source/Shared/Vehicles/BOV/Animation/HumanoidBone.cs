namespace Vostok.Vehicles.Animation;

internal enum HumanoidBone : byte
{
    Torso, Head, Waist,
    LeftArm, LeftForearm, LeftHand,
    RightArm, RightForearm, RightHand,
    LeftThigh, LeftLeg, LeftFoot,
    RightThigh, RightLeg, RightFoot,
    Count
}

internal static class HumanoidBones
{
    internal const uint All = (1u << (int)HumanoidBone.Count) - 1;
    internal const uint UpperBody = 1u << (int)HumanoidBone.Torso | 1u << (int)HumanoidBone.Head |
        1u << (int)HumanoidBone.LeftArm | 1u << (int)HumanoidBone.LeftForearm | 1u << (int)HumanoidBone.LeftHand |
        1u << (int)HumanoidBone.RightArm | 1u << (int)HumanoidBone.RightForearm | 1u << (int)HumanoidBone.RightHand;

    private static readonly HumanoidBone[] Parents =
    [
        HumanoidBone.Torso, HumanoidBone.Torso, HumanoidBone.Torso,
        HumanoidBone.Torso, HumanoidBone.LeftArm, HumanoidBone.LeftForearm,
        HumanoidBone.Torso, HumanoidBone.RightArm, HumanoidBone.RightForearm,
        HumanoidBone.Waist, HumanoidBone.LeftThigh, HumanoidBone.LeftLeg,
        HumanoidBone.Waist, HumanoidBone.RightThigh, HumanoidBone.RightLeg
    ];

    internal static uint Bit(HumanoidBone bone) => 1u << (int)bone;
    internal static HumanoidBone Parent(HumanoidBone bone) => Parents[(int)bone];
}
