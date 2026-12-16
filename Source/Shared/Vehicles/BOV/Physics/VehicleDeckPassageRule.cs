using System;

namespace Vostok.Vehicles.Physics;

internal static class VehicleDeckPassageRule
{
    internal const float OpenSpeed = 1.2f, OpenTurnRate = .25f;

    internal static bool Opens(bool crouching, bool held, bool supported, float speed, float turnRate)
    {
        if (held) return true;
        return crouching && !supported && float.IsFinite(speed) && float.IsFinite(turnRate) &&
            speed <= OpenSpeed && MathF.Abs(turnRate) <= OpenTurnRate;
    }
}
