using System;
using System.Runtime.CompilerServices;
using Vostok.Core;

namespace Vostok.Weather;

internal enum ShovelStroke : byte { None, Dig, Throw = 3 }

internal static class ShovelMotion
{
    internal const float Entry = .24f, Scoop = .56f, Lift = .76f, Release = .54f;

    private const float BaseRestPitch = .10f;
    private const float LoadRestPitchGain = .08f;

    internal static float Duration(ShovelStroke stroke, float load)
    {
        float clampedLoad = Math.Clamp(load, 0f, 1f);
        return stroke switch
        {
            ShovelStroke.Dig => .94f + .26f * clampedLoad,
            ShovelStroke.Throw => .76f + .22f * clampedLoad,
            _ => .50f
        };
    }

    internal static Vec2 Pose(ShovelStroke stroke, float phase, Vec2 from, Vec2 target, Vec2 rest,
        float facing, float depth, float load, out float pitch, out float lean)
    {
        float p = Math.Clamp(phase, 0f, 1f);
        float dir = facing < 0f ? -1f : 1f;
        float clampedLoad = Math.Clamp(load, 0f, 1f);
        float clampedDepth = Math.Clamp(depth, .02f, .42f);

        MotionSample sample = stroke switch
        {
            ShovelStroke.Dig => DigKinematics.Evaluate(p, from, target, rest, dir, clampedDepth, clampedLoad),
            ShovelStroke.Throw => ThrowKinematics.Evaluate(p, from, target, rest, dir, clampedLoad),
            _ => new MotionSample(rest, CarryPitch(clampedLoad), 0f)
        };

        pitch = sample.Pitch;
        lean = sample.Lean;
        return sample.Position;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Ease(float value)
    {
        float x = Math.Clamp(value, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float CarryPitch(float load) => BaseRestPitch + LoadRestPitchGain * load;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vec2 SafeNormalize(Vec2 v, Vec2 fallback)
    {
        float lenSq = v.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= 1e-8f) return fallback;
        return v / MathF.Sqrt(lenSq);
    }
}

internal readonly struct MotionSample
{
    public readonly Vec2 Position;
    public readonly float Pitch;
    public readonly float Lean;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public MotionSample(Vec2 position, float pitch, float lean)
    {
        Position = position;
        Pitch = pitch;
        Lean = lean;
    }
}

internal static class ClampedSplineC2
{
    public static float Evaluate(ReadOnlySpan<float> knots, ReadOnlySpan<float> values, float t, float startSlope = 0f, float endSlope = 0f)
    {
        int n = knots.Length;
        float clampedT = Math.Clamp(t, knots[0], knots[n - 1]);

        Span<float> slopes = stackalloc float[n];
        slopes[0] = startSlope;
        slopes[n - 1] = endSlope;

        int k = n - 2;
        if (k > 0)
        {
            Span<float> a = stackalloc float[k];
            Span<float> b = stackalloc float[k];
            Span<float> c = stackalloc float[k];
            Span<float> d = stackalloc float[k];

            for (int idx = 0; idx < k; idx++)
            {
                int i = idx + 1;
                float invPrev = 1f / (knots[i] - knots[i - 1]);
                float invNext = 1f / (knots[i + 1] - knots[i]);
                a[idx] = invPrev;
                b[idx] = 2f * (invPrev + invNext);
                c[idx] = invNext;
                float rhs = 3f * ((values[i] - values[i - 1]) * invPrev * invPrev + (values[i + 1] - values[i]) * invNext * invNext);
                if (idx == 0) rhs -= a[idx] * startSlope;
                if (idx == k - 1) rhs -= c[idx] * endSlope;
                d[idx] = rhs;
            }

            for (int idx = 1; idx < k; idx++)
            {
                float w = a[idx] / b[idx - 1];
                b[idx] -= w * c[idx - 1];
                d[idx] -= w * d[idx - 1];
            }

            slopes[n - 2] = d[k - 1] / b[k - 1];
            for (int idx = k - 2; idx >= 0; idx--)
                slopes[idx + 1] = (d[idx] - c[idx] * slopes[idx + 2]) / b[idx];
        }

        int seg = n - 2;
        for (int i = 0; i < n - 1; i++)
        {
            if (clampedT <= knots[i + 1])
            {
                seg = i;
                break;
            }
        }

        float dt = knots[seg + 1] - knots[seg];
        float u = (clampedT - knots[seg]) / dt;
        float v = 1f - u;
        float h01 = u * u * (3f - 2f * u);
        return values[seg] + (values[seg + 1] - values[seg]) * h01 + (slopes[seg] * v - slopes[seg + 1] * u) * (dt * u * v);
    }
}

internal static class DigKinematics
{
    public static MotionSample Evaluate(float phase, Vec2 from, Vec2 target, Vec2 rest,
        float facing, float depth, float load)
    {
        float reachX = Math.Clamp((target.X - rest.X) * facing, -.25f, 1.35f);
        float dropY = Math.Clamp(rest.Y - target.Y, -.25f, 1.25f);

        float startPitch = ShovelMotion.CarryPitch(load);
        float endPitch = ShovelMotion.CarryPitch(MathF.Min(1f, load + .28f));

        float minForwardX = rest.X - facing * .18f;
        float cockX = facing > 0f
            ? MathF.Max(minForwardX, from.X - (.055f + .025f * MathF.Max(0f, reachX)))
            : MathF.Min(minForwardX, from.X + (.055f + .025f * MathF.Max(0f, reachX)));
        float cockY = MathF.Max(from.Y + .07f, target.Y + .20f);

        float entryX = target.X - facing * .20f;
        float entryY = target.Y + .04f;

        float cutY = target.Y - MathF.Max(.035f, depth * .94f);
        float midCutX = target.X - facing * .046f;
        float midCutY = cutY + .005f;

        float scoopX = target.X + facing * .17f;
        float scoopY = cutY + .03f;

        float liftHeight = .27f + .10f * (1f - load);
        float liftX = scoopX - facing * (.10f + .04f * load);
        float liftY = MathF.Max(target.Y + .20f, cutY + liftHeight);

        float plungeDx = MathF.Max(.08f, (entryX - cockX) * facing);
        float plungeAngle = MathF.Atan2(entryY - cockY, plungeDx);
        float stabPitch = Math.Clamp(plungeAngle * .90f, -.80f, -.40f);
        float cockPitch = stabPitch * .46f;
        float midPitch = stabPitch * .18f;
        float scoopPitch = .13f + .06f * load;
        float liftPitch = .24f + .08f * load;

        ReadOnlySpan<float> knots = stackalloc float[] { 0f, .12f, ShovelMotion.Entry, .42f, ShovelMotion.Scoop, ShovelMotion.Lift, 1f };
        ReadOnlySpan<float> xs = stackalloc float[] { from.X, cockX, entryX, midCutX, scoopX, liftX, rest.X };
        ReadOnlySpan<float> ys = stackalloc float[] { from.Y, cockY, entryY, midCutY, scoopY, liftY, rest.Y };
        ReadOnlySpan<float> ps = stackalloc float[] { startPitch, cockPitch, stabPitch, midPitch, scoopPitch, liftPitch, endPitch };

        float x = ClampedSplineC2.Evaluate(knots, xs, phase);
        float y = MathF.Max(ClampedSplineC2.Evaluate(knots, ys, phase), cutY - .02f);
        float pitch = ClampedSplineC2.Evaluate(knots, ps, phase);

        float leanPeak = Math.Clamp(.18f + reachX * .09f + MathF.Max(0f, dropY) * .08f, .16f, .34f);
        ReadOnlySpan<float> leanKnots = stackalloc float[] { 0f, .11f, .28f, .48f, .70f, 1f };
        ReadOnlySpan<float> leanVals = stackalloc float[] { 0f, .08f * leanPeak, leanPeak * .90f, leanPeak, -.05f * (1f + .5f * load), 0f };
        float lean = ClampedSplineC2.Evaluate(leanKnots, leanVals, phase);

        return new MotionSample(new Vec2(x, y), pitch, lean);
    }
}

internal static class ThrowKinematics
{
    public static MotionSample Evaluate(float phase, Vec2 from, Vec2 target, Vec2 rest,
        float facing, float load)
    {
        Vec2 raw = target - rest;
        if (raw.X * facing < .22f) raw = new Vec2(facing * .48f, raw.Y);
        Vec2 dir = ShovelMotion.SafeNormalize(raw, ShovelMotion.SafeNormalize(new Vec2(facing, .28f), new Vec2(facing, 0f)));

        float aimAngle = MathF.Atan2(dir.Y, MathF.Max(.24f, dir.X * facing));
        float startPitch = ShovelMotion.CarryPitch(load);
        float endPitch = ShovelMotion.CarryPitch(0f);

        float windX = rest.X - facing * (.18f + .04f * load);
        float windY = rest.Y - (.09f + .03f * load);

        float midX = rest.X + facing * .04f + dir.X * .05f;
        float midY = rest.Y - (.11f + .03f * load) + dir.Y * .03f;

        float relX = rest.X + dir.X * (.42f - .04f * load) + facing * .07f;
        float relY = rest.Y + dir.Y * (.34f - .03f * load) + .14f;

        float folX = relX + dir.X * .14f + facing * .02f;
        float folY = relY + dir.Y * .09f + .03f;

        float windPitch = Math.Clamp(.18f + .08f * load, .16f, .28f);
        float midPitch = Math.Clamp(.16f + .06f * load, .14f, .26f);
        float relPitch = Math.Clamp(aimAngle * .56f + .06f, -.35f, .46f);
        float folPitch = Math.Clamp(relPitch - .20f, -.50f, .30f);

        ReadOnlySpan<float> knots = stackalloc float[] { 0f, .25f, .41f, ShovelMotion.Release, .69f, 1f };
        ReadOnlySpan<float> xs = stackalloc float[] { from.X, windX, midX, relX, folX, rest.X };
        ReadOnlySpan<float> ys = stackalloc float[] { from.Y, windY, midY, relY, folY, rest.Y };
        ReadOnlySpan<float> ps = stackalloc float[] { startPitch, windPitch, midPitch, relPitch, folPitch, endPitch };

        float x = ClampedSplineC2.Evaluate(knots, xs, phase);
        float y = ClampedSplineC2.Evaluate(knots, ys, phase);
        float pitch = ClampedSplineC2.Evaluate(knots, ps, phase);

        ReadOnlySpan<float> leanKnots = stackalloc float[] { 0f, .21f, .42f, .58f, .78f, 1f };
        ReadOnlySpan<float> leanVals = stackalloc float[] { 0f, -(.14f + .06f * load), .15f + .04f * load, .24f + .07f * load, .06f, 0f };
        float lean = ClampedSplineC2.Evaluate(leanKnots, leanVals, phase);

        return new MotionSample(new Vec2(x, y), pitch, lean);
    }
}