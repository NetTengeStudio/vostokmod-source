using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct Accelerometer
{
    internal const float Tau = .05f, MinimumLoad = -3f, MaximumLoad = 6f;
    internal float LoadFactor;
    private Vector2 previous;
    private bool primed;

    internal void Sample(Vector2 velocity, Vector3 up, float gravity, float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt) || !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) || !(gravity > 0f)) return;
        if (!primed) { previous = velocity; primed = true; LoadFactor = up.Y; return; }
        Vector2 acceleration = (velocity - previous) / dt;
        previous = velocity;
        float specific = (acceleration.X * up.X + (acceleration.Y + gravity) * up.Y) / gravity;
        if (!float.IsFinite(specific)) return;
        specific = Math.Clamp(specific, MinimumLoad, MaximumLoad);
        LoadFactor += (specific - LoadFactor) * (1f - MathF.Exp(-dt / Tau));
    }

    internal void Observe(float load)
    {
        if (!float.IsFinite(load)) return;
        LoadFactor = Math.Clamp(load, MinimumLoad, MaximumLoad);
    }

    internal void Reset() { primed = false; previous = Vector2.Zero; }
}
