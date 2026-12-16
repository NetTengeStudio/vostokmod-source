using System;

namespace Vostok.Vehicles.Animation;

internal struct VehicleClimbClock
{
    internal float Elapsed { get; private set; }
    internal float BlockedSeconds { get; private set; }

    internal readonly float Next(float dt, float duration) =>
        MathF.Min(Elapsed + Math.Clamp(dt, 0, .1f), duration);

    internal bool Advance(float dt, float duration, bool clear)
    {
        if (!float.IsFinite(dt) || dt <= 0 || !float.IsFinite(duration) || duration <= 0) return false;
        if (!clear) { BlockedSeconds += dt; return false; }
        Elapsed = Next(dt, duration);
        BlockedSeconds = 0;
        return true;
    }

    internal void Synchronize(float elapsed)
    {
        if (!float.IsFinite(elapsed) || elapsed < 0) return;
        Elapsed = elapsed;
        BlockedSeconds = 0;
    }
}
