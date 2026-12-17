using System;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

internal sealed class VostokFootDebris
{
    internal const int Capacity = 768;
    private const byte Chip = 5, Dust = 6;
    private const float DustGravity = .48f;
    private struct Grain
    {
        internal double FromX, FromY, X, Y;
        internal uint Id;
        internal Vec2 Velocity;
        internal float Age, Duration, Size, Opacity, Drag;
        internal byte Layer, Variant;
    }

    private readonly Grain[] grains = new Grain[Capacity];
    private SnowField owner;
    private uint sequence;
    internal int Count { get; private set; }
    internal float Interval { get; private set; }

    internal void Clear()
    {
        Count = 0;
        sequence = 0;
        owner = null;
        SnowFootVisuals.Clear();
    }

    private void Drain(SnowField field)
    {
        if (!SnowTuning.EnableContactParticles || field == null)
        {
            Clear();
            return;
        }
        owner = field;
        var (ox, oy) = WeatherClient.AbsoluteMetres(WeatherMap.Frame);
        while (SnowFootVisuals.TryDequeue(out var hit))
        {
            if (!(hit.Strength > 0) || !float.IsFinite(hit.X + hit.Y + hit.NormalX + hit.NormalY +
                hit.Strength + hit.Crust + hit.Compaction + hit.Slip + hit.Impulse)) continue;
            bool body = hit.Kind == 1;
            Vec2 point = new(hit.X,hit.Y);
            Vec2 normal = new(hit.NormalX,hit.NormalY);
            if (normal.LengthSquared() < .001f || !field.Grid.Bounds.Contains(point.X,point.Y)) continue;
            normal = Vec2.Normalize(normal);
            Vec2 tangent = new(normal.Y,-normal.X);
            float strength = Math.Clamp(hit.Strength,0,1);
            float impulse = Math.Clamp(hit.Impulse / (body ? 150f : 38f),0,1);
            float shear = MathF.Min(3.8f,MathF.Abs(hit.Slip));
            float hardness = Math.Clamp(MathF.Max(hit.Crust,hit.Compaction),0,1);
            float lift = .43f + .94f*strength + .58f*impulse;
            int pieces = (body ? 9 : 3) + (int)(strength*(body ? 18 : 8) + shear);
            for (int k = 0; k < pieces; k++)
            {
                uint h = WeatherNoise.Hash(++sequence);
                float a = (h & 255) * (1f/255f), b = ((h>>8) & 255) * (1f/255f);
                float c = ((h>>16) & 255) * (1f/255f), d = (h>>24) * (1f/255f);
                bool mist = d < .51f*(1-hardness);
                float side = body || shear < .13f ? ((k & 1) == 0 ? 1 : -1) :
                    MathF.Sign(hit.Slip) * (a < .18f ? -.58f : 1f);
                Vec2 start = point + normal*(.012f+.017f*c) + tangent*(side*b*(body ? .116f : .03f));
                if (!field.Grid.SegmentClear(point,start)) continue;
                if (Count >= Capacity) break; // don't recycle a live visible fragment
                ref Grain grain = ref grains[Count++];
                grain.Id = sequence;
                grain.Layer = mist ? Dust : Chip;
                grain.Variant = (byte)(mist ? 6 + (h & 1) : 4 + (h & 1));
                grain.FromX = grain.X = ox + start.X; grain.FromY = grain.Y = oy + start.Y;
                grain.Velocity = normal * (lift*(.63f+.57f*b)) +
                    tangent*(side*(.21f+.72f*strength+.39f*shear)*(.5f+.77f*c));
                grain.Age = 0;
                grain.Duration = (mist ? .17f : .27f) + .21f*strength + .09f*a;
                grain.Size = (mist ? .018f : .009f) + c*(mist ? .014f : .014f+.009f*hardness);
                grain.Opacity = (mist ? .32f : .88f)*(.64f+.36f*b);
                grain.Drag = mist ? 6.4f : 1.65f-.84f*hardness;
            }
        }
    }

    internal void Step(float dt, in WeatherState weather, SnowField field, WeatherAirflow flow)
    {
        Interval = dt;
        if (Count != 0 && field != null && SnowTuning.EnableContactParticles)
        {
            var (ox, oy) = WeatherClient.AbsoluteMetres(WeatherMap.Frame);
            for (int i = Count-1; i >= 0; i--)
            {
                ref Grain p = ref grains[i];
                p.Age += dt;
                Vec2 start = new((float)(p.X-ox),(float)(p.Y-oy));
                Vec2 wind = flow is { Placed: true } ? flow.Sample(start) :
                    weather.Wind * field.Grid.ExposureAt(start.X,start.Y);
                wind *= .09f + .23f*WeatherNoise.Smooth(p.Age*4);
                float gravity = SnowMaterial.Gravity * (p.Layer == Dust ? DustGravity : 1);
                Vec2 terminal = wind - Vec2.UnitY * (gravity/p.Drag);
                Vec2 relative = p.Velocity - terminal;
                float decay = MathF.Exp(-dt*p.Drag);
                Vec2 motion = terminal*dt + relative*((1-decay)/p.Drag);
                Vec2 end = start + motion;
                if (p.Age >= p.Duration || !field.Grid.SegmentClear(start,end) ||
                    (field.TopUnder(end.X,start.Y+.08f,.50f,out _,out int node) &&
                     end.Y <= field.Topology.Nodes[node].GroundAt(end.X) + field.FrontDepth(node)))
                {
                    grains[i] = grains[--Count];
                    continue;
                }
                p.FromX = p.X; p.FromY = p.Y;
                p.X += motion.X; p.Y += motion.Y;
                p.Velocity = terminal + relative*decay;
            }
        }
        Drain(field);
    }

    internal int Collect(in WeatherRect view, SnowField field, float fraction, Span<SnowParticle> output, double drawX, double drawY)
    {
        // Do not drain input or spawn particles while drawing, even when a
        // bloom replay/capture asks for a second sample of this same frame.
        if (field == null || !ReferenceEquals(owner, field) || !SnowTuning.EnableContactParticles) return 0;
        Vec2 centre = new(view.Left+.5f*(view.Right-view.Left), view.Bottom+.5f*(view.Top-view.Bottom));
        int written = 0;
        for (int i = 0; i < Count && written < output.Length; i++)
        {
            ref readonly Grain grain = ref grains[i];
            double dx = grain.X - grain.FromX, dy = grain.Y - grain.FromY;
            double g = dx*dx+dy*dy < 1e-10 ? 0 : SnowMaterial.Gravity * (grain.Layer == Dust ? DustGravity : 1);
            // Same short ballistic interpolation as FlakeVS, for physical
            // sampling and aperture tests rather than the chord's endpoint.
            double curve = .5*g*Interval*Interval*fraction*(1-fraction);
            double wx = grain.FromX + fraction*dx, wy = grain.FromY + fraction*dy + curve;
            Vec2 point = new((float)(wx-drawX), (float)(wy-drawY));
            Vec2 from = new((float)(grain.FromX-drawX), (float)(grain.FromY-drawY));
            if (!view.Contains(point.X,point.Y)) continue;
            float life = (grain.Age-Interval*(1-fraction))/grain.Duration;
            float alpha = grain.Opacity * (1-WeatherNoise.Smooth(life));
            if (alpha < .008f) continue;
            output[written++] = new SnowParticle
            {
                Slot = WeatherParticles.DrawBudget + VostokWeatherWake.Capacity + i,
                StableId = unchecked((long)(0xc000000000000000UL | grain.Id)),
                WorldX = wx, WorldY = wy, WorldVx = grain.Velocity.X, WorldVy = grain.Velocity.Y,
                Position = point, Previous = from, Relative = from-centre,
                ShutterVector = new Vec2((float)dx, (float)dy), Layer = grain.Layer, Variant = grain.Variant,
                Size = grain.Size * (grain.Layer == Dust ? 1+1.6f*MathF.Max(0,life) : 1),
                Alpha = alpha
            };
        }
        return written;
    }
}
