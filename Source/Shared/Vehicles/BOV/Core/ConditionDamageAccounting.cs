using System;

namespace Vostok.Vehicles.Core;

internal static class ConditionDamageAccounting
{
    internal static float ExcludeHandledLoss(float observed, float before, float after) =>
        MathF.Max(0f, observed - MathF.Max(0f, before - after));
}
