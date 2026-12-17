using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

// Camera state only. Positions/limits are absolute world metres / metres, the
// input is chassis velocity in m/s (not throttle, yaw or wheel speed). No game
// state, transforms of the truck, wheel contacts or aim are written here.
internal struct TruckRideLead
{
    private bool ready;
    private ushort owner;
    private int station;
    private Vector2 lastTarget, lastVelocity, rate;
    internal Vector2 Offset { get; private set; }
    internal Vector2 Bounds { get; private set; }

    internal void Reset() => this = default;

    // World-aligned box inscribed in the road-view allowance even when the
    // real viewport rolls. This box, not the entire frustum, limits the lead.
    internal static Vector2 ViewBounds(float widthMetres, float heightMetres, float roll)
    {
        if (!(widthMetres > 0 && heightMetres > 0) || !float.IsFinite(widthMetres + heightMetres + roll))
            return default;
        float allowedX = .18f * widthMetres, allowedY = .12f * heightMetres;
        Vector2 box = new(MathF.Min(3.2f, allowedX), MathF.Min(1.05f, allowedY));
        (float s, float c) = MathF.SinCos(roll);
        s = MathF.Abs(s); c = MathF.Abs(c);
        float fit = MathF.Min(1, MathF.Min(allowedX / (c * box.X + s * box.Y), allowedY / (s * box.X + c * box.Y)));
        return box * fit;
    }

    internal Vector2 Advance(ushort id, int seat, Vector2 targetMetres, Vector2 velocityMps,
        Vector2 boundsMetres, float dt)
    {
        if (!float.IsFinite(dt) || dt < 0 || !Finite(targetMetres) || !Finite(velocityMps) ||
            !Finite(boundsMetres) || !(boundsMetres.X > 0 && boundsMetres.Y > 0))
        {
            Reset();
            return default;
        }
        Bounds = Vector2.Min(boundsMetres, new Vector2(3.2f, 1.05f));
        // Preserve the seat's normal target and pan. A discontinuity in that
        // target is a cut, not velocity to track across the map.
        float cut = MathF.Max(3f, 1.6f * Bounds.X);
        Vector2 error = (targetMetres - lastTarget) - .5f * (lastVelocity + velocityMps) * dt;
        bool reset = !ready || id != owner || seat != station || dt > .25f || error.LengthSquared() > cut * cut;
        ready = true; owner = id; station = seat;
        lastTarget = targetMetres; lastVelocity = velocityMps;
        if (reset) { Offset = rate = default; return default; }
        if (dt == 0) return Offset;
        Vector2 target = Vector2.Clamp(new Vector2(.46f * velocityMps.X, .25f * velocityMps.Y), -Bounds, Bounds);
        // Analytic critically damped spring, semi-response ~0.26 s. No
        // acceleration obtained by differentiating network position updates.
        const float omega = 6.4f;
        float decay = MathF.Exp(-omega * dt);
        Vector2 displacement = Offset - target;
        Vector2 joint = rate + omega * displacement;
        Vector2 next = target + (displacement + dt * joint) * decay;
        rate = (rate - omega * dt * joint) * decay;
        Offset = Vector2.Clamp(next, -Bounds, Bounds);
        if (next.X != Offset.X) rate.X = 0;
        if (next.Y != Offset.Y) rate.Y = 0;
        return Offset;
    }

    private static bool Finite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);
}
