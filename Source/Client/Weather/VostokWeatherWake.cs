using System;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

// Only the fine, optically thin fraction released by a slipping contact.
// Ballistic clods remain in SnowParticles, ahead of the front object pass.
// No body handles, impulses, tread changes, deposition or journal access.
internal sealed class VostokWeatherWake
{
    internal const int Capacity = 768;
    private readonly double[] fromX = new double[Capacity], fromY = new double[Capacity], x = new double[Capacity], y = new double[Capacity];
    private readonly Vec2[] velocity = new Vec2[Capacity];
    private readonly uint[] generation = new uint[Capacity];
    private readonly float[] age = new float[Capacity], duration = new float[Capacity], size = new float[Capacity], strength = new float[Capacity];
    private int cursor, count;
    private uint sequence;
    private float lastStep;
    private SnowField owner;

    internal void Clear()
    {
        if (count != 0) Array.Clear(duration);
        cursor = count = 0;
        sequence = 0;
        owner = null;
    }

    // The local contact and its networked counterpart use the same signed
    // tangent basis. A locked tyre travelling forward pushes powder forward;
    // a spinning tyre at rest throws it backward. Rim RPM alone cannot tell.
    internal bool Emit(SnowField field, Vec2 hub, float radius, Vec2 tangent, Vec2 normal,
        float depth, float compact, float slip, float rim, float ground, float load, float seconds, ref float fraction)
    {
        if (!SnowTuning.EnableContactParticles || field == null || !(seconds > 0 && radius > 0 && depth > 0 && load > 0))
            return false;
        float speed = MathF.Max(MathF.Abs(rim), MathF.Abs(ground));
        float sliding = MathF.Abs(slip) * speed;
        if (!(sliding > .16f && MathF.Abs(slip) > .09f)) return false;
        float energy = WeatherNoise.Smooth((MathF.Abs(slip) - .09f) / .70f) * Math.Clamp(sliding * .65f, 0, 1);
        float supply = Math.Clamp(depth / .095f, 0, 1) * Math.Clamp(load * 4f, 0, 1) * (1f - .74f * Math.Clamp(compact, 0, 1));
        float density = supply * energy;
        if (!(density > .003f) || !float.IsFinite(density + speed + seconds)) return false;
        owner = field; // an airborne trajectory survives a station rebase
        fraction += seconds * density * (82f + 12f * MathF.Min(7f, speed));
        int emit = Math.Min(18, (int)fraction);
        fraction -= MathF.Floor(fraction);
        Vec2 aft = tangent * -MathF.Sign(slip);
        var (ox, oy) = WeatherClient.AbsoluteMetres(WeatherMap.Frame);
        for (int k = 0; k < emit; k++)
        {
            uint h = WeatherNoise.Hash(++sequence);
            float a = (h & 255) * (1f / 255f), b = ((h >> 8) & 255) * (1f / 255f);
            float c = ((h >> 16) & 255) * (1f / 255f), d = (h >> 24) * (1f / 255f);
            // Emit along the trailing arc, following the *displayed* axial
            // profile (including local prediction), never a flat world Y.
            var (sin, cos) = MathF.SinCos(.50f + .44f * a);
            Vec2 point = hub + (aft * sin - normal * cos) * (radius + .02f);
            if (!field.TopUnder(point.X, hub.Y + radius * .15f, radius * 1.65f, out float top, out int node)
                || field.VisualBack(node) <= SnowField.MinRenderDepth) continue;
            point = new Vec2(point.X, MathF.Max(point.Y, top + .018f + .045f * b));
            if (!field.Grid.SegmentClear(point, point)) continue;
            // Back pressure, not a visible replacement when the pool is full.
            if (count == Capacity) break;
            while (duration[cursor] > 0) cursor = (cursor + 1) % Capacity;
            int slot = cursor;
            cursor = (cursor + 1) % Capacity;
            count++; generation[slot] = sequence;
            fromX[slot] = x[slot] = ox + point.X; fromY[slot] = y[slot] = oy + point.Y;
            float launch = MathF.Min(7.5f, .8f + .66f * sliding) * (.44f + .60f * c);
            velocity[slot] = (aft * cos + normal * sin) * launch + tangent * (.24f * ground);
            size[slot] = .0035f + .0045f * b;
            age[slot] = 0;
            duration[slot] = .34f + .42f * d + .15f * energy;
            strength[slot] = (.23f + .27f * c) * (.42f + .58f * supply);
        }
        return true;
    }

    internal void Step(float seconds, in WeatherState weather, SnowField snow, WeatherAirflow flow)
    {
        if (count == 0) return;
        if (snow == null || !SnowTuning.EnableContactParticles) { Clear(); return; }
        owner = snow;
        var (ox, oy) = WeatherClient.AbsoluteMetres(WeatherMap.Frame);
        lastStep = seconds;
        // Exact exponential drag and air-relative settling. No Euler overshoot
        // or crossing a thin wall on a long frame.
        const float tau = .17f;
        float decay = MathF.Exp(-seconds / tau);
        for (int i = 0; i < Capacity; i++)
        {
            if (duration[i] <= 0) continue;
            age[i] += seconds;
            Vec2 p = new((float)(x[i] - ox), (float)(y[i] - oy));
            Vec2 wind = flow is { Placed: true } ? flow.Sample(p) : weather.Wind * snow.Grid.ExposureAt(p.X, p.Y);
            Vec2 target = wind * (.14f + .68f * WeatherNoise.Smooth(age[i] / .50f)) - Vec2.UnitY * .48f;
            Vec2 delta = velocity[i] - target;
            Vec2 motion = target * seconds + delta * (tau * (1 - decay));
            Vec2 next = p + motion;
            if (age[i] >= duration[i] || !snow.Grid.SegmentClear(p, next) || snow.InSnow(next))
            {
                duration[i] = 0;
                count--;
                continue;
            }
            fromX[i] = x[i]; fromY[i] = y[i];
            x[i] += motion.X; y[i] += motion.Y; velocity[i] = target + delta * decay;
        }
    }

    internal int Collect(in WeatherRect view, SnowField field, float interpolation, Span<SnowParticle> output, double drawX, double drawY)
    {
        if (count == 0 || !ReferenceEquals(field, owner) || !SnowTuning.EnableContactParticles) return 0;
        Vec2 centre = new(view.Left + .5f * (view.Right - view.Left), view.Bottom + .5f * (view.Top - view.Bottom));
        int n = 0;
        for (int i = 0; i < Capacity && n < output.Length; i++)
        {
            if (duration[i] <= 0) continue;
            double wx = fromX[i] + interpolation*(x[i] - fromX[i]), wy = fromY[i] + interpolation*(y[i] - fromY[i]);
            Vec2 point = new((float)(wx - drawX), (float)(wy - drawY));
            if (!view.Contains(point.X, point.Y)) continue;
            float life = Math.Clamp((age[i] - lastStep * (1 - interpolation)) / duration[i], 0, 1);
            float alpha = WeatherParticles.Exposure(field, point) * strength[i] * (1 - WeatherNoise.Smooth(life));
            if (alpha <= .003f) continue;
            Vec2 streak = velocity[i] * (.0012f + .001f * life);
            output[n++] = new SnowParticle {
                StableId = unchecked((long)(0xa000000000000000UL | generation[i])),
                WorldX = wx, WorldY = wy, WorldVx = velocity[i].X, WorldVy = velocity[i].Y,
                Slot = WeatherParticles.DrawBudget + i, Position = point, Previous = point - streak,
                Relative = point - centre, ShutterVector = streak, Size = size[i] * (1 + life * .25f),
                Alpha = alpha, Layer = 4, Variant = (byte)(6 + (i & 1))
            };
        }
        return n;
    }
}
