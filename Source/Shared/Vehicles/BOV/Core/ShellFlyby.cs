using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal sealed class ShellFlightHistory
{
    internal const int Capacity = 96;
    internal const double SampleSeconds = 1.0 / 30.0;
    private readonly double[] time = new double[Capacity];
    private readonly Vector2[] position = new Vector2[Capacity], velocity = new Vector2[Capacity];
    private int head, count;
    private double sampleTime;

    internal double Ended { get; private set; } = double.PositiveInfinity;
    internal float MaximumSpeed { get; private set; }
    internal int Count => count;
    internal double Newest => count == 0 ? double.NegativeInfinity : time[Index(count - 1)];
    internal double Oldest => count == 0 ? double.PositiveInfinity : time[Index(0)];

    private int Index(int i) => (head + i) % Capacity;

    internal void Clear() { head = count = 0; sampleTime = 0; Ended = double.PositiveInfinity; MaximumSpeed = 0; }

    internal void Add(double t, Vector2 p, Vector2 v)
    {
        if (!double.IsFinite(t) || !float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(v.X) || !float.IsFinite(v.Y) || t > Ended) return;
        if (count > 0 && t < Newest) return;
        MaximumSpeed = MathF.Max(MaximumSpeed, v.Length());
        if (count > 0 && t == Newest || count > 1 && t - sampleTime < SampleSeconds)
        {
            int last = Index(count - 1);
            time[last] = t; position[last] = p; velocity[last] = v;
            return;
        }
        if (count == 0 || t - sampleTime >= SampleSeconds) sampleTime = t;
        if (count == Capacity) { head = (head + 1) % Capacity; count--; }
        int slot = Index(count++);
        time[slot] = t; position[slot] = p; velocity[slot] = v;
    }

    internal void End(double t) { if (double.IsFinite(t) && t < Ended) Ended = t; }

    internal bool Expired(double now, float reach, float soundSpeed) => count == 0 || !double.IsFinite(now) ||
        !float.IsFinite(reach) || !float.IsFinite(soundSpeed) || !(soundSpeed > 0f) ||
        now - Math.Min(Ended, Newest) > Math.Max(0f, reach) / soundSpeed;

    internal bool At(double t, out Vector2 p, out Vector2 v)
    {
        p = v = default;
        if (count == 0 || t < Oldest || t > Newest) return false;
        int lo = 0, hi = count - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (time[Index(mid)] <= t) lo = mid; else hi = mid;
        }
        int a = Index(lo), b = Index(hi);
        double span = time[b] - time[a];
        if (span <= 1e-9) { p = position[a]; v = velocity[a]; return true; }
        float h = (float)span, s = (float)((t - time[a]) / span), s2 = s * s, s3 = s2 * s;
        p = (2 * s3 - 3 * s2 + 1) * position[a] + (s3 - 2 * s2 + s) * h * velocity[a] + (-2 * s3 + 3 * s2) * position[b] + (s3 - s2) * h * velocity[b];
        v = ((6 * s2 - 6 * s) * position[a] + (3 * s2 - 4 * s + 1) * h * velocity[a] + (-6 * s2 + 6 * s) * position[b] + (3 * s2 - 2 * s) * h * velocity[b]) / h;
        return true;
    }
}

internal static class ShellFlyby
{
    internal readonly struct Hearing
    {
        internal readonly float Distance, Pitch, Mach;
        internal readonly Vector2 Position, Velocity;
        internal Hearing(float distance, float pitch, float mach, Vector2 position, Vector2 velocity)
        { Distance = distance; Pitch = pitch; Mach = mach; Position = position; Velocity = velocity; }
    }

    private const int Bisect = 16;

    internal static bool Hear(ShellFlightHistory history, Vector2 listener, double now, float soundSpeed, float reach, out Hearing hearing)
    {
        hearing = default;
        if (history.Count < 2 || soundSpeed <= 0) return false;
        double hi = Math.Min(now, Math.Min(history.Newest, history.Ended)), lo = Math.Max(history.Oldest, now - reach / soundSpeed);
        if (hi <= lo) return false;
        double g = Lag(history, listener, now, soundSpeed, hi);
        if (g > 0) return false;
        double rate = 1 + history.MaximumSpeed / soundSpeed, minimum = (hi - lo) / 512, upper = hi, lower = hi;
        bool found = false;
        for (int i = 0; i < 160 && !found; i++)
        {
            lower = Math.Max(lo, upper - Math.Max(-g / rate, minimum));
            double next = Lag(history, listener, now, soundSpeed, lower);
            if (next >= 0) found = true;
            else if (lower <= lo) break;
            else { upper = lower; g = next; }
        }
        if (!found) return false;
        for (int i = 0; i < Bisect; i++)
        {
            double mid = (lower + upper) * .5;
            if (Lag(history, listener, now, soundSpeed, mid) >= 0) lower = mid; else upper = mid;
        }
        history.At(upper, out Vector2 p, out Vector2 v);
        Vector2 toListener = listener - p;
        float distance = toListener.Length();
        float toward = distance > 1e-3f ? Vector2.Dot(v, toListener) / distance : 0f;
        hearing = new Hearing(distance, Doppler(toward, soundSpeed), v.Length() / soundSpeed, p, v);
        return true;
    }

    internal static float Doppler(float toward, float soundSpeed) => Math.Clamp(1f / MathF.Max(.3f, 1f - toward / soundSpeed), .45f, 2.4f);

    private static double Lag(ShellFlightHistory history, Vector2 listener, double now, float soundSpeed, double tau)
    {
        history.At(tau, out Vector2 p, out _);
        return now - tau - Vector2.Distance(listener, p) / soundSpeed;
    }
}
