using System;
using Vostok.Core;
using Vostok.Vehicles.Physics;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Vehicles;

internal readonly record struct WheelSnowSample(float Depth, float Compact, float Load, float Coating, float Rim,
    float Ground, float Slip, float Plow, float Shear, float Bearing, float DryShear)
{
    internal static WheelSnowSample Read(int axle, bool loaded, ulong snow, ulong tread, float rim, float ground,
        in WheelContact contact, bool local, float dt)
    {
        WheeledSnow.Unpack(snow, axle, out float depth, out float compact, out float load);
        if (!WheeledSnow.UnpackTread(tread, axle, out float ratio, out float coating))
            ratio = WheeledSnow.SlipRatio(rim, ground);
        float slip = ratio * MathF.Max(.45f, MathF.Max(MathF.Abs(rim), MathF.Abs(ground)));
        // Remote work is not on the wire. Estimate from the received material,
        // axle loading and slip; never advertise this as an observed work sample.
        float bearing = loaded ? load : 0;
        float dryShear = Math.Clamp(MathF.Abs(ratio), 0, 1);
        float plow = depth > 0 ? depth / (.09f + depth) * (.55f + .45f * compact) : 0;
        float shear = dryShear;
        if (local)
        {
            loaded &= contact.Load > 0;
            bearing = loaded ? contact.LoadLimit > 0 ? Math.Clamp(contact.Load / contact.LoadLimit, 0, 1) : load : 0;
            depth = float.IsFinite(contact.SnowSinkage) ? Math.Clamp(contact.SnowSinkage, 0f, WheeledSnow.MaximumDepth) : 0f;
            compact = contact.SnowCompaction;
            ground = contact.GroundSpeed;
            slip = contact.SlipSpeed;
            load = bearing * Math.Clamp(contact.SnowForce / MathF.Max(1f, contact.Load), 0, 1);
            dryShear = Work(contact.ContactSlipWork - contact.ShearWork,
                .09f * MathF.Max(0, contact.Load - contact.SnowForce) * MathF.Abs(slip) * dt);
            plow = Work(contact.PlowWork, .008f * contact.SnowForce * MathF.Abs(contact.Travel));
            shear = Work(contact.ShearWork, .09f * contact.SnowForce * MathF.Abs(slip) * dt);
        }
        if (!loaded || !(load > 0)) depth = 0;
        return new(depth, compact, loaded ? load : 0, coating, rim, ground, slip, plow, shear, bearing, dryShear);
    }

    private static float Work(float joules, float scale) => joules > 0 ? joules / (joules + scale) : 0;
}

internal struct WheelSnowFx
{
    private float grains, powder, fine, peel, previous;
    private uint sequence;

    private static Vec2 Exit(SnowField field, int support, Vec2 hub, Vec2 side, Vec2 normal, float radius)
    {
        ref readonly var ch = ref field.Topology.Chains[field.Topology.Nodes[support].ChainId];
        float lo = 0, hi = 1.48f;
        for (int k = 0; k < 7; k++)
        {
            float angle = (lo + hi) * .5f;
            (float sin, float cos) = MathF.SinCos(angle);
            Vec2 point = hub + (side * sin - normal * cos) * radius;
            int i = ch.NodeStart + field.Topology.BinarySearchChainX(in ch, point.X);
            if (!field.Supported(i) || point.Y >= field.TopAt(i, point.X, true)) hi = angle;
            else lo = angle;
        }
        var (s, c) = MathF.SinCos(hi);
        return hub + (side * s - normal * c) * radius;
    }

    private static int Take(ref float phase, float amount)
    {
        phase += amount;
        int n = (int)phase;
        phase -= n;
        return n;
    }

    internal void Emit(SnowParticles pool, SnowField field, uint key, Vec2 hub, Vec2 velocity, float radius,
        Vec2 tangent, Vec2 normal, in WheelSnowSample s, float seconds)
    {
        if (!SnowTuning.EnableContactParticles || field == null || !(seconds > 0 && radius > 0) ||
            !field.Grid.Bounds.Contains(hub.X, hub.Y) || !float.IsFinite(s.Rim + s.Ground + s.Slip + radius + seconds))
        {
            this = default;
            return;
        }
        float loss = MathF.Max(0, previous - s.Coating);
        previous = s.Coating;
        float roll = MathF.Min(12, MathF.Abs(s.Ground));
        float skid = MathF.Min(12, MathF.Abs(s.Slip));
        float spin = MathF.Min(14, MathF.Abs(s.Rim));
        if (!(s.Load > 0 && s.Depth > SnowField.MinRenderDepth) || MathF.Max(roll, skid) < .035f) return;
        Vec2 bottom = hub - normal * radius;
        int support = field.FindCover(bottom, .35f, includePrediction: true);
        if (support < 0 || !field.Supported(support))
            support = field.FindCover(bottom + normal * .18f, .35f, includePrediction: true);
        if (support < 0 || !field.Supported(support)) return;
        float minBurial = MathF.Min(MathF.Max(0f, s.Depth * 0.5f), radius);
        float burial = Math.Clamp((field.TopAt(support, bottom.X, true) - bottom.Y) * normal.Y, minBurial, radius);
        if (!(burial > SnowField.MinRenderDepth)) return;

        float engaged = WeatherNoise.Smooth((burial - SnowField.MinRenderDepth) / .085f);
        float rolling = roll * (.52f + .48f * s.Plow);
        float sliding = skid * MathF.Max(s.Shear, 0.35f);
        float fresh = Math.Clamp(s.Depth / MathF.Max(burial, .015f), 0, 1);
        float supply = engaged * MathF.Sqrt(Math.Clamp(4.5f * s.Load, 0, 1)) *
            (.60f + .40f * (1 - s.Compact)) * (.72f + .28f * fresh);
        float swept = supply * (rolling * 1.35f + 2.45f * sliding);
        if (skid > .10f && supply > 0)
        {
            float ratio = Math.Clamp(s.Slip / MathF.Max(.45f, MathF.Max(spin, roll)), -1, 1);
            pool.Wake.Emit(field, hub, radius, tangent, normal, burial, s.Compact, ratio, s.Rim, s.Ground,
                s.Load, seconds * MathF.Max(s.Shear, 0.35f * MathF.Abs(ratio)), ref fine);
        }
        int crystals = Take(ref grains, seconds * MathF.Min(420, 108 * swept));
        int clouds = Take(ref powder, seconds * MathF.Min(48, 14 * swept * (1 - .22f * s.Compact)));
        int shed = spin > .20f ? Take(ref peel, MathF.Min(6, loss * 34 + sliding * seconds * 9f)) : 0;
        int count = crystals + clouds + shed;
        if (count == 0) return;

        float drive = MathF.Abs(s.Slip) > .25f * roll ? s.Slip : s.Ground;
        Vec2 aft = tangent * -MathF.Sign(drive);
        Vec2 release = Exit(field, support, hub, aft, normal, radius);
        Vec2 bow = Exit(field, support, hub, -aft, normal, radius);
        ref readonly var ch = ref field.Topology.Chains[field.Topology.Nodes[support].ChainId];
        float launch = MathF.Min(11.5f, .65f + .55f * roll + 1.25f * sliding);
        for (int k = 0; k < count && pool.Count < SnowParticles.Capacity; k++)
        {
            uint bits = WeatherNoise.Hash(unchecked(++sequence + key * 2654435761u));
            float a = (bits & 255) / 255f, b = ((bits >> 8) & 255) / 255f;
            float c = ((bits >> 16) & 255) / 255f, d = (bits >> 24) / 255f;
            bool mist = k < clouds;
            bool tread = k >= clouds + crystals;
            bool leading = !tread && roll > 0 && a < .20f * rolling / (rolling + sliding + .001f);
            bool clod = !mist && (tread || c < .14f + .24f * s.Compact);
            Vec2 side = leading ? -aft : aft;
            float r = mist ? .026f + .028f * b : clod ? .018f + .020f * b : .010f + .014f * b;
            Vec2 at = (leading ? bow : release) + side * (.010f + .075f * d);
            int i = ch.NodeStart + field.Topology.BinarySearchChainX(in ch, at.X);
            if (!field.Supported(i) || MathF.Abs(field.Topology.Nodes[i].X - at.X) > field.Topology.Nodes[i].Width * 1.5f) continue;
            float top = field.TopAt(i, at.X, true);
            Vec2 pos = new(at.X, MathF.Max(at.Y, top) + r * (.55f + .65f * a));
            float speed = launch * (.62f + .78f * c);
            Vec2 flight = velocity * (leading ? .55f : .16f) +
                side * (speed * (.58f + .76f * b)) + normal * (speed * (.34f + .52f * d));
            if (mist) flight *= .65f;
            pool.SpawnWheelGrain(new SnowParticles.Item {
                Position = pos, Velocity = flight, Radius = r, Length = r * (mist ? 1.25f : 1.15f + .65f * d),
                Angle = a * MathF.Tau, Spin = (b - .5f) * 28, Lifetime = (mist ? .38f : .38f) + .34f * d,
                Opacity = mist ? .26f + .16f * c : .86f + .14f * b, Solidity = mist ? .18f : clod ? .92f : .62f,
                Drag = mist ? 3.4f : clod ? .68f : 1.35f, GravityScale = mist ? .18f : clod ? 1f : .72f,
                ArchKey = key, ArchCeiling = hub.Y - radius * 0.22f, Seed = c * 97,
                Kind = mist ? SnowParticles.Kind.Mist : clod ? SnowParticles.Kind.Clod : SnowParticles.Kind.Spray,
                ShattersLeft = clod ? (byte)1 : (byte)0
            });
        }
    }
}
