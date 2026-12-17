using System;
using Vostok.Core;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Effects;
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
            depth = contact.SnowSinkage;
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
    private float grains, fine, peel, previous;
    private uint sequence;

    internal void Emit(SnowParticles pool, SnowField field, uint key, Vec2 hub, Vec2 velocity, float radius,
        Vec2 tangent, Vec2 normal, in WheelSnowSample s, float seconds)
    {
        if (!SnowTuning.EnableContactParticles || field == null || !(seconds > 0 && radius > 0) ||
            !field.Grid.Bounds.Contains(hub.X, hub.Y) || !float.IsFinite(s.Rim + s.Ground + s.Slip + radius + seconds))
        {
            this = default;
            return;
        }

        float roll = MathF.Min(9, MathF.Abs(s.Ground));
        float skid = MathF.Min(9, MathF.Abs(s.Slip));
        float available = WeatherNoise.Smooth((s.Depth - SnowField.MinRenderDepth) / .115f);
        float supply = available * Math.Clamp(4 * s.Load, 0, 1) * (1 - .58f * s.Compact);
        float shear = skid * s.Shear;
        float rate = supply * (roll * (12 + 15 * s.Plow) + 35 * shear);
        if (skid > .16f && supply > 0)
        {
            float ratio = Math.Clamp(s.Slip / MathF.Max(.45f, MathF.Max(MathF.Abs(s.Rim), MathF.Abs(s.Ground))), -1, 1);
            pool.Wake.Emit(field, hub, radius, tangent, normal, s.Depth, s.Compact, ratio, s.Rim, s.Ground,
                s.Load, seconds * available * s.Shear, ref fine);
        }

        float lip = MathF.Acos(Math.Clamp(1 - s.Depth / radius, .42f, 1));
        if (rate > 4)
        {
            Vec2 along = tangent * -MathF.Sign(shear > .2f * roll ? s.Slip : s.Ground);
            (float sin, float cos) = MathF.SinCos(lip + .12f);
            Vec2 origin = hub + (along * sin - normal * cos) * (radius + .02f);
            Vec2 drift = along * (.45f * shear + .09f * roll) + normal * (.42f + .18f * shear + .12f * roll);
            if (field.Grid.SegmentClear(hub, origin))
                TruckPlumes.Feed(key, TruckPlumes.Medium.Snow, WeatherMap.World(origin),
                    new Microsoft.Xna.Framework.Vector2(drift.X, drift.Y) * WeatherService.UnitsPerMetre, rate / (rate + 146),
                    offset: WeatherMap.World(origin) - WeatherMap.World(hub));
        }
        grains += seconds * MathF.Min(275, rate);
        int contact = (int)grains;
        grains -= contact;
        if (MathF.Abs(s.Rim) > .25f) peel += MathF.Max(0, previous - s.Coating) * 24f;
        previous = s.Coating;
        int shed = Math.Min((int)peel, 3);
        peel -= shed;
        if (contact + shed == 0) return;

        float sliding = WeatherNoise.Smooth((skid - .10f) / (.30f + .38f * roll));
        for (int i = 0; i < contact + shed && pool.Count < SnowParticles.Capacity; ++i)
        {
            uint h = WeatherNoise.Hash(unchecked(++sequence + key * 2654435761u));
            float a = (h & 255) / 255f, b = ((h >> 8) & 255) / 255f;
            float c = ((h >> 16) & 255) / 255f, d = (h >> 24) / 255f;
            bool tread = i >= contact;
            bool slide = !tread && (a < sliding || s.Rim == 0);
            float sign = -MathF.Sign(slide ? s.Slip : s.Rim);
            bool clod = !tread && c < .035f + .17f * s.Compact;
            float r = clod ? .010f + .009f * b : .003f + .005f * b;
            float angle = tread ? .64f + .62f * a : lip + .04f + .24f * b;
            (float sin, float cos) = MathF.SinCos(angle);
            Vec2 radial = tangent * (sin * sign) - normal * cos;
            Vec2 exit = tangent * (cos * sign) + normal * sin;
            Vec2 pos = hub + radial * (radius + r);
            if (!field.Grid.SegmentClear(hub, pos)) continue;
            float speed = MathF.Min(14, MathF.Abs(s.Rim));
            Vec2 flight = tread ? velocity + (exit + radial * .16f) * speed
                : slide ? tangent * (.35f * s.Ground) + exit * (skid * (.54f + .44f * d))
                : velocity + exit * (speed * (.53f + .37f * d));
            pool.SpawnWheelGrain(new SnowParticles.Item {
                Position = pos, Velocity = flight, Radius = r, Length = r * (1 + .35f * d),
                Angle = a * MathF.Tau, Spin = (b - .5f) * 28, Lifetime = .23f + .26f * d,
                Opacity = .56f + .30f * b, Solidity = clod ? .84f : .5f,
                Drag = clod ? .82f : 1.8f, GravityScale = clod ? 1f : .78f,
                ArchKey = key, ArchCeiling = hub.Y + radius * 1.15f, Seed = c * 97,
                Kind = clod ? SnowParticles.Kind.Clod : SnowParticles.Kind.Spray,
                ShattersLeft = clod ? (byte)1 : (byte)0
            });
        }
    }
}
