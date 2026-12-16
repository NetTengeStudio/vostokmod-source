using System;

namespace Vostok.Vehicles.Core;

internal static class VehicleFuelModel
{
    internal const float IdleUseUnitsPerSecond = 0.004f;

    internal const float FullLoadUseUnitsPerSecond = 1000f * .158f / (.84f * 3600f);
    internal const float MaximumLeakUnitsPerSecond = 0.32f;

    internal static float Advance(float fuel, float capacity, bool engineRunning, float throttle,
        float leakUnitsPerSecond, float deltaTime, float fullLoadUse = FullLoadUseUnitsPerSecond, float idleUse = IdleUseUnitsPerSecond)
    {
        capacity = float.IsFinite(capacity) ? MathF.Max(capacity, 1f) : 1f;
        fuel = float.IsFinite(fuel) ? Math.Clamp(fuel, 0f, capacity) : 0f;
        if (!float.IsFinite(deltaTime) || deltaTime <= 0f) return fuel;
        float load = float.IsFinite(throttle) ? Math.Clamp(MathF.Abs(throttle), 0f, 1f) : 0f;
        idleUse = float.IsFinite(idleUse) ? Math.Clamp(idleUse, 0, 1) : IdleUseUnitsPerSecond;
        fullLoadUse = float.IsFinite(fullLoadUse) ? Math.Clamp(fullLoadUse, idleUse, 2) : FullLoadUseUnitsPerSecond;
        float use = engineRunning ? idleUse + (fullLoadUse - idleUse) * load : 0f;
        float leak = float.IsFinite(leakUnitsPerSecond) ? MathF.Max(0f, leakUnitsPerSecond) : 0f;
        return MathF.Max(0f, fuel - (use + leak) * deltaTime);
    }
}
