using Barotrauma;

namespace Vostok.Vehicles.Animation;

internal interface IHumanoidPoseSource
{
    Item Frame(Character character);
    bool Evaluate(Character character, HumanoidSkeleton skeleton, float deltaTime, ref HumanoidPose pose);
}
