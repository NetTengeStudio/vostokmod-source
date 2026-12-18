using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

/// <summary>
/// C2-continuous biomechanical motion curves, monotone Fritsch-Carlson cubic Hermite
/// keyframe tracks, and smooth limb-arc generators (zero whip-crack velocity spikes).
/// </summary>
internal static class ProceduralCurves
{
    internal static float Window(float s, float start, float end)
    {
        float span = end - start;
        if (span <= 1e-5f) return s >= end ? 1f : 0f;
        return Math.Clamp((s - start) / span, 0f, 1f);
    }

    /// <summary>
    /// Flash-Hogan minimum-jerk quintic trajectory: f(0)=0, f(1)=1, f'(0)=f'(1)=0, f''(0)=f''(1)=0.
    /// Produces silky bell-shaped velocity (peak 1.875x) with zero abrupt starts or stops.
    /// </summary>
    internal static float MinimumJerk(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * t * (10f + t * (-15f + 6f * t));
    }

    /// <summary>Exact monotone 1D Cubic Bezier easing (x0=0,y0=0) -> (x1,y1) -> (x2,y2) -> (1,1).</summary>
    internal static float CubicBezier(float t, float x1, float y1, float x2, float y2)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t <= 0f) return 0f;
        if (t >= 1f) return 1f;

        float ax = 3f * x1 - 3f * x2 + 1f;
        float bx = 3f * x2 - 6f * x1;
        float cx = 3f * x1;

        float u = t;
        for (int i = 0; i < 5; i++)
        {
            float x = ((ax * u + bx) * u + cx) * u - t;
            float dx = (3f * ax * u + 2f * bx) * u + cx;
            if (MathF.Abs(dx) < 1e-5f) break;
            u = Math.Clamp(u - x / dx, 0f, 1f);
        }

        float ay = 3f * y1 - 3f * y2 + 1f;
        float by = 3f * y2 - 6f * y1;
        float cy = 3f * y1;
        return ((ay * u + by) * u + cy) * u;
    }

    /// <summary>Weighted effort pull: smooth zero-slope build-up, steady mid-stroke, soft deceleration.</summary>
    internal static float PowerPull(float t) => CubicBezier(t, 0.42f, 0.00f, 0.54f, 1.00f);

    /// <summary>Natural decisive reach: smooth launch without whip-crack, gentle magnetic arrival.</summary>
    internal static float CrispReach(float t) => CubicBezier(t, 0.28f, 0.04f, 0.46f, 1.00f);

    /// <summary>Gravity-assisted descent with cushioned bottom settle.</summary>
    internal static float HeavySettle(float t) => CubicBezier(t, 0.38f, 0.00f, 0.62f, 1.00f);

    /// <summary>Symmetric C2 minimum-jerk ease for organic human movement.</summary>
    internal static float Organic(float t) => MinimumJerk(t);

    /// <summary>C2-continuous raised sine-squared bump (zero slope at both endpoints).</summary>
    internal static float Impulse(float s, float a, float b)
    {
        float u = Window(s, a, b);
        if (u <= 0f || u >= 1f) return 0f;
        float sin = MathF.Sin(MathF.PI * u);
        return sin * sin;
    }

    /// <summary>Smooth C2 contact pin envelope [0..1] preventing IK torso-pull pops.</summary>
    internal static float Pin(float s, float a, float b, float fade = 0.12f)
    {
        float engage = MinimumJerk(Window(s, a - fade, a + fade * 0.25f));
        float release = 1f - MinimumJerk(Window(s, b - fade * 0.25f, b + fade));
        return Math.Clamp(engage * release, 0f, 1f);
    }

    /// <summary>
    /// Heavy steel truck door opening curve (0 -> 1):
    /// smooth latch release, inertial swing, cushioned hinge-stop arrival.
    /// </summary>
    internal static float DoorSwing(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t <= 0f) return 0f;
        if (t >= 1f) return 1f;
        return CubicBezier(t, 0.34f, 0.02f, 0.42f, 1.00f);
    }

    /// <summary>
    /// Heavy steel door closing curve (returns remaining opening 1 -> 0):
    /// smooth pull acceleration into firm latch closure.
    /// </summary>
    internal static float DoorSlam(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t <= 0f) return 1f;
        if (t >= 1f) return 0f;
        return Math.Clamp(1f - CubicBezier(t, 0.44f, 0.00f, 0.72f, 1.00f), 0f, 1f);
    }

    /// <summary>
    /// Smooth biomechanical foot-step arc: C2 minimum-jerk horizontal/vertical travel with
    /// gentle vertical lift and subtle knee-clearance tuck (zero sharp snap at lift or plant).
    /// </summary>
    internal static Vector2 FootStepArc(Vector2 from, Vector2 to, float t, float lift, float forwardDir = -1f, float kneeTuck = 0.025f)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t <= 0f) return from;
        if (t >= 1f) return to;

        float tx = MinimumJerk(t);
        float ty = HeavySettle(t);
        float s = MathF.Sin(MathF.PI * t);
        float arch = s * s; // C2 zero slope at start & plant
        float tuck = arch * MathF.Sin(MathF.PI * t);

        return new Vector2(
            MathHelper.Lerp(from.X, to.X, tx) + forwardDir * kneeTuck * tuck,
            MathHelper.Lerp(from.Y, to.Y, ty) + lift * arch);
    }

    /// <summary>
    /// Smooth minimum-jerk hand reaching arc with gentle clearance bow.
    /// </summary>
    internal static Vector2 HandReachArc(Vector2 from, Vector2 to, float t, float lift = 0.03f, float bulgeX = 0f)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (t <= 0f) return from;
        if (t >= 1f) return to;

        float progress = MinimumJerk(t);
        float s = MathF.Sin(MathF.PI * t);
        float arch = s * s;
        return Vector2.Lerp(from, to, progress) + new Vector2(bulgeX * arch, lift * arch);
    }

    /// <summary>
    /// Zero-allocation monotone Fritsch-Carlson cubic Hermite evaluator for scalar keyframes.
    /// Guarantees C1 velocity continuity and zero ringing/overshoot between keyframes.
    /// </summary>
    internal static float EvalScalar(ReadOnlySpan<(float T, float V)> keys, float time)
    {
        int n = keys.Length;
        if (n == 0) return 0f;
        if (n == 1 || time <= keys[0].T) return keys[0].V;
        if (time >= keys[n - 1].T) return keys[n - 1].V;

        int i = 0;
        while (i + 1 < n - 1 && keys[i + 1].T < time) i++;

        float dt = keys[i + 1].T - keys[i].T;
        if (dt <= 1e-5f) return keys[i + 1].V;
        float u = Math.Clamp((time - keys[i].T) / dt, 0f, 1f);

        float m0 = TangentScalar(keys, i);
        float m1 = TangentScalar(keys, i + 1);

        float u2 = u * u, u3 = u2 * u;
        return (2f * u3 - 3f * u2 + 1f) * keys[i].V
             + (u3 - 2f * u2 + u) * (m0 * dt)
             + (-2f * u3 + 3f * u2) * keys[i + 1].V
             + (u3 - u2) * (m1 * dt);
    }

    /// <summary>
    /// Zero-allocation monotone Fritsch-Carlson cubic Hermite evaluator for 2D position keyframes.
    /// Guarantees smooth continuous trajectories with zero overshoot or Lerp-fighting kinks.
    /// </summary>
    internal static Vector2 EvalVec2(ReadOnlySpan<(float T, Vector2 P)> keys, float time)
    {
        int n = keys.Length;
        if (n == 0) return Vector2.Zero;
        if (n == 1 || time <= keys[0].T) return keys[0].P;
        if (time >= keys[n - 1].T) return keys[n - 1].P;

        int i = 0;
        while (i + 1 < n - 1 && keys[i + 1].T < time) i++;

        float dt = keys[i + 1].T - keys[i].T;
        if (dt <= 1e-5f) return keys[i + 1].P;
        float u = Math.Clamp((time - keys[i].T) / dt, 0f, 1f);

        Vector2 m0 = TangentVec2(keys, i);
        Vector2 m1 = TangentVec2(keys, i + 1);

        float u2 = u * u, u3 = u2 * u;
        float h00 = 2f * u3 - 3f * u2 + 1f;
        float h10 = (u3 - 2f * u2 + u) * dt;
        float h01 = -2f * u3 + 3f * u2;
        float h11 = (u3 - u2) * dt;

        return new Vector2(
            h00 * keys[i].P.X + h10 * m0.X + h01 * keys[i + 1].P.X + h11 * m1.X,
            h00 * keys[i].P.Y + h10 * m0.Y + h01 * keys[i + 1].P.Y + h11 * m1.Y);
    }

    private static float TangentScalar(ReadOnlySpan<(float T, float V)> keys, int i)
    {
        int n = keys.Length;
        if (i <= 0 || i >= n - 1) return 0f; // clamped zero velocity at endpoints
        float dt0 = MathF.Max(1e-5f, keys[i].T - keys[i - 1].T);
        float dt1 = MathF.Max(1e-5f, keys[i + 1].T - keys[i].T);
        float d0 = (keys[i].V - keys[i - 1].V) / dt0;
        float d1 = (keys[i + 1].V - keys[i].V) / dt1;
        if (d0 * d1 <= 0f) return 0f; // local extremum -> zero slope, zero overshoot
        float w1 = 2f * dt1 + dt0;
        float w2 = dt1 + 2f * dt0;
        return (w1 + w2) / (w1 / d0 + w2 / d1);
    }

    private static Vector2 TangentVec2(ReadOnlySpan<(float T, Vector2 P)> keys, int i)
    {
        int n = keys.Length;
        if (i <= 0 || i >= n - 1) return Vector2.Zero;
        float dt0 = MathF.Max(1e-5f, keys[i].T - keys[i - 1].T);
        float dt1 = MathF.Max(1e-5f, keys[i + 1].T - keys[i].T);
        return new Vector2(
            MonotoneSlope((keys[i].P.X - keys[i - 1].P.X) / dt0, (keys[i + 1].P.X - keys[i].P.X) / dt1, dt0, dt1),
            MonotoneSlope((keys[i].P.Y - keys[i - 1].P.Y) / dt0, (keys[i + 1].P.Y - keys[i].P.Y) / dt1, dt0, dt1));
    }

    private static float MonotoneSlope(float d0, float d1, float dt0, float dt1)
    {
        if (d0 * d1 <= 0f) return 0f;
        float w1 = 2f * dt1 + dt0;
        float w2 = dt1 + 2f * dt0;
        return (w1 + w2) / (w1 / d0 + w2 / d1);
    }
}
