using System;
using Microsoft.Xna.Framework;

namespace Vostok.Intro;

/// <summary>
/// Second-order Spring-Damper cinematic camera rig with band-limited 1D micro-noise (zero Random jitter).
/// Directs: calm drift right -> Mi-8 flyby wake impulse + zoom breath (1.2-1.8s decay) ->
/// landing tracking with look-ahead & touchdown nod -> cubic-in-out handoff to player.
/// </summary>
internal sealed class IntroCameraRig
{
    private Vector2 center, velocity;
    private Vector2 wakePos, wakeVel;
    private float wakeZoom, wakeZoomVel;
    private float touchPos, touchVel;
    private float lens, noiseClock;
    private bool initialized, flybyFired, touchdownFired;
    private Vector2 handoffStartPos, handoffStartVel;
    private float handoffStartZoom, handoffStartRoll;
    private bool handoffCaptured;

    internal Vector2 Velocity => velocity;
    internal bool HandoffCompleted { get; private set; }

    internal void Reset()
    {
        initialized = flybyFired = touchdownFired = handoffCaptured = HandoffCompleted = false;
        center = velocity = wakePos = wakeVel = handoffStartPos = handoffStartVel = default;
        wakeZoom = wakeZoomVel = touchPos = touchVel = noiseClock = handoffStartZoom = handoffStartRoll = 0f;
        lens = 0.315f;
    }

    // Exact C2-continuous Quintic Hermite interpolation matching p(0)=p0, p'(0)=v0, p''(0)=0 and p(1)=p1, p'(1)=0, p''(1)=0.
    internal static Vector2 QuinticHermite(Vector2 p0, Vector2 v0, Vector2 p1, float u, float duration)
    {
        u = Math.Clamp(u, 0f, 1f);
        float u2 = u * u, u3 = u2 * u, u4 = u3 * u, u5 = u4 * u;
        float h00 = 1f - 10f * u3 + 15f * u4 - 6f * u5;
        float h10 = u - 6f * u3 + 8f * u4 - 3f * u5;
        float h01 = 10f * u3 - 15f * u4 + 6f * u5;
        return p0 * h00 + v0 * (duration * h10) + p1 * h01;
    }

    private static float Smooth(float u)
    {
        u = Math.Clamp(u, 0f, 1f);
        return u * u * u * (10f + u * (-15f + 6f * u));
    }

    internal static float CubicInOut(float u)
    {
        u = Math.Clamp(u, 0f, 1f);
        return u < 0.5f ? 4f * u * u * u : 1f - MathF.Pow(-2f * u + 2f, 3f) * 0.5f;
    }

    private static float SoftNoise1D(float t, float phase)
    {
        return 0.54f * MathF.Sin(t * 1.73f + phase)
             + 0.30f * MathF.Sin(t * 3.11f + phase * 1.9f + 1.2f)
             + 0.16f * MathF.Sin(t * 4.87f + phase * 0.6f + 2.7f);
    }

    internal void Step(
        float dt, float age, float flight, IntroState phase,
        Vector2 pad, Vector2 subject, Vector2 subjectVel,
        Vector2 player, float zoom, float resolutionScale, uint seed, bool reduced,
        out Vector2 frame, out float scale, out float roll)
    {
        float flyTime = phase == IntroState.FlybyPass ? age : phase > IntroState.FlybyPass ? 2f : 0f;
        float follow = Smooth((flyTime - 0.10f) / 1.15f);
        float descend = Smooth(1f - (pad.X - subject.X) / 55f);
        float rise = Smooth((flight - 2.8f) / 6.2f);

        // 1. Calm rightward drift -> Mi-8 tracking with velocity look-ahead -> landing & disembark frame
        Vector2 opening = pad + new Vector2(IntroTimeline.FlybyX + 0.52f * (flight - 10f), 2.5f + 8.8f * rise);
        Vector2 lookAhead = new(Math.Clamp(subjectVel.X * 0.34f, -4.5f, 5.5f), Math.Clamp(subjectVel.Y * 0.22f, -1.5f, 1.5f));
        Vector2 tracking = new(subject.X + 3.2f * (1f - descend) + lookAhead.X * (1f - 0.55f * descend), subject.Y - 0.55f + lookAhead.Y * 0.5f);
        Vector2 approach = new(subject.X - 1.10f + lookAhead.X * 0.35f, pad.Y + MathF.Max(3.2f, (subject.Y - pad.Y) * 0.64f + 1.45f));
        Vector2 target = Vector2.Lerp(opening, Vector2.Lerp(tracking, approach, descend), follow);
        float targetLens = 0.315f + 0.068f * rise - 0.062f * follow + 0.042f * descend;

        if (phase >= IntroState.Disembark)
        {
            targetLens = 0.385f;
            target = pad + new Vector2(1.2f, 3.10f);
        }

        if (!initialized)
        {
            initialized = true;
            center = target;
            lens = targetLens;
        }

        // One-shot directional wake impulse when Mi-8 passes camera (1.2-1.8s organic spring-damper decay + micro zoom breath)
        if (!reduced && !flybyFired && phase == IntroState.FlybyPass)
        {
            flybyFired = true;
            float dirSign = MathF.Abs(subjectVel.X) > 0.5f ? MathF.Sign(subjectVel.X) : 1f;
            wakeVel += new Vector2(dirSign * 2.55f, -3.20f);
            wakeZoomVel -= 0.54f;
        }

        // Soft vertical touchdown nod when landing gear meets the helipad
        if (!reduced && !touchdownFired && phase == IntroState.Touchdown)
        {
            touchdownFired = true;
            touchVel -= 1.85f;
        }

        // Second-order Spring-Damper sub-stepping (stable at any FPS)
        float clampedDt = Math.Clamp(dt, 0f, 0.25f);
        for (float left = clampedDt; left > 0f; left -= 1f / 120f)
        {
            float step = MathF.Min(left, 1f / 120f);
            noiseClock += step;

            // Main camera tracking spring (near-critically damped, omega=4.6, zeta=0.96)
            const float camW = 4.6f, camZ = 0.96f;
            velocity += ((target - center) * (camW * camW) - velocity * (2f * camZ * camW)) * step;
            center += velocity * step;

            // Flyby wake spring-damper (underdamped weight, settles naturally in ~1.45s: 1/(zeta*omega) ~ 0.39s)
            const float wakeW = 4.4f, wakeZ = 0.58f;
            wakeVel += (-wakePos * (wakeW * wakeW) - wakeVel * (2f * wakeZ * wakeW)) * step;
            wakePos += wakeVel * step;

            // Micro zoom breath spring-damper
            const float zoomW = 4.1f, zoomZ = 0.62f;
            wakeZoomVel += (-wakeZoom * (zoomW * zoomW) - wakeZoomVel * (2f * zoomZ * zoomW)) * step;
            wakeZoom += wakeZoomVel * step;

            // Touchdown vertical nod spring-damper
            const float touchW = 5.4f, touchZ = 0.72f;
            touchVel += (-touchPos * (touchW * touchW) - touchVel * (2f * touchZ * touchW)) * step;
            touchPos += touchVel * step;

            lens += (targetLens - lens) * (1f - MathF.Exp(-3.0f * step));
        }

        // Gentle deterministic 1D camera-operator micro-breath with exponential decay in Disembark (zero discontinuity at Handoff)
        Vector2 microNoise = Vector2.Zero;
        if (!reduced && phase < IntroState.Handoff)
        {
            float seedPhase = (seed & 1023u) * 0.017f;
            float wakeAmp = Math.Clamp(wakePos.Length() * 0.45f, 0f, 0.14f);
            float baseAmp = phase == IntroState.SlowDrift ? 0.032f : 0.048f + wakeAmp;
            if (phase == IntroState.Disembark)
                baseAmp *= MathF.Exp(-MathF.Max(0f, age) * 1.8f);
            microNoise = new Vector2(
                SoftNoise1D(noiseClock, seedPhase) * baseAmp,
                SoftNoise1D(noiseClock * 0.83f + 5.1f, seedPhase + 1.7f) * (baseAmp * 0.65f));
        }

        Vector2 livePos = center + wakePos + new Vector2(0f, touchPos) + microNoise;
        float zoomBreath = Math.Clamp(1f + wakeZoom, 0.90f, 1.06f);
        float liveZoom = lens * resolutionScale * zoomBreath * (1f - Math.Clamp(touchPos * 0.055f, -0.025f, 0.025f));
        float liveRoll = reduced ? 0f : Math.Clamp(wakePos.X * 0.022f - touchPos * 0.009f, -0.020f, 0.020f);

        if (phase >= IntroState.Handoff)
        {
            if (!handoffCaptured)
            {
                handoffCaptured = true;
                handoffStartPos = livePos;
                handoffStartVel = velocity + wakeVel + new Vector2(0f, touchVel);
                handoffStartZoom = liveZoom;
                handoffStartRoll = liveRoll;
            }
            float u = phase == IntroState.Handoff ? Math.Clamp(age / IntroTimeline.HandoffDuration, 0f, 1f) : 1f;
            float hand = Smooth(u); // C2 quintic smoothstep for scalar zoom/roll
            if (u >= 0.999f) HandoffCompleted = true;
            frame = QuinticHermite(handoffStartPos, handoffStartVel, player, u, IntroTimeline.HandoffDuration);
            scale = MathF.Exp(MathHelper.Lerp(MathF.Log(MathF.Max(0.05f, handoffStartZoom)), MathF.Log(MathF.Max(0.05f, zoom)), hand));
            roll = MathHelper.Lerp(handoffStartRoll, 0f, hand);
            return;
        }

        handoffCaptured = false;
        HandoffCompleted = false;
        frame = livePos;
        scale = liveZoom;
        roll = liveRoll;
    }
}
