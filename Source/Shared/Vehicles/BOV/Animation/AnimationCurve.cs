using System;

namespace Vostok.Vehicles.Animation;

internal sealed class AnimationCurve
{
    private readonly float[] times, values, tangents;

    private AnimationCurve(float[] times, float[] values, float[] tangents)
    {
        this.times = times; this.values = values; this.tangents = tangents;
    }

    internal static AnimationCurve Monotone(params (float Time, float Value)[] keys)
    {
        int count = keys.Length;
        if (count < 2) throw new ArgumentException("A curve needs at least two keys", nameof(keys));
        var times = new float[count];
        var values = new float[count];
        for (int i = 0; i < count; i++)
        {
            times[i] = keys[i].Time; values[i] = keys[i].Value;
            if (i > 0 && times[i] <= times[i - 1]) throw new ArgumentException("Key times must increase", nameof(keys));
        }
        Span<float> slopes = stackalloc float[count - 1];
        for (int i = 0; i < count - 1; i++) slopes[i] = (values[i + 1] - values[i]) / (times[i + 1] - times[i]);
        var tangents = new float[count];
        tangents[0] = slopes[0];
        tangents[count - 1] = slopes[count - 2];
        for (int i = 1; i < count - 1; i++)
            tangents[i] = slopes[i - 1] * slopes[i] <= 0 ? 0 : (slopes[i - 1] + slopes[i]) * .5f;
        for (int i = 0; i < count - 1; i++)
        {
            if (slopes[i] == 0) { tangents[i] = tangents[i + 1] = 0; continue; }
            float a = tangents[i] / slopes[i], b = tangents[i + 1] / slopes[i];
            float magnitude = a * a + b * b;
            if (magnitude <= 9) continue;
            float scale = 3 / MathF.Sqrt(magnitude);
            tangents[i] = scale * a * slopes[i];
            tangents[i + 1] = scale * b * slopes[i];
        }
        return new AnimationCurve(times, values, tangents);
    }

    internal float Evaluate(float t)
    {
        if (t <= times[0]) return values[0];
        int last = times.Length - 1;
        if (t >= times[last]) return values[last];
        int i = 0;
        while (t > times[i + 1]) i++;
        float span = times[i + 1] - times[i];
        float u = (t - times[i]) / span, u2 = u * u, u3 = u2 * u;
        return (2 * u3 - 3 * u2 + 1) * values[i] + (u3 - 2 * u2 + u) * span * tangents[i] +
               (-2 * u3 + 3 * u2) * values[i + 1] + (u3 - u2) * span * tangents[i + 1];
    }
}
