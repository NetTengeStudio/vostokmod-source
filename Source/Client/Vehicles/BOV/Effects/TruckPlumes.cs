using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Weather;
using Vostok.Vehicles.Physics;
using Vostok.Core;

namespace Vostok.Vehicles.Effects;

internal static class TruckPlumes
{
    internal enum Medium : byte { Exhaust, Snow, Dust }
    private const int Streams = 64, History = 112;
    internal const int Budget = Streams * (History - 1);

    private struct Knot
    {
        internal Vector2 Last, P, V;
        internal float Age, Mass, Soot, Phase;
        internal bool Cut;
    }

    private struct Trail
    {
        internal uint Id;
        internal int Start, Count;
        internal Medium Kind;
        internal Vector2 Offset, DrawHead;
        internal bool Anchored;
    }

    private static readonly Trail[] trails = new Trail[Streams];
    private static readonly Knot[] knots = new Knot[Streams * History];
    private static float step;
    internal static int Count { get; private set; }

    internal static void Clear()
    {
        Array.Clear(trails);
        Count = 0;
        step = 0;
    }

    internal static void Dust(uint key, VehicleSurfaceKind surface, Vector2 hub, float radius, Vec2 tangent,
        Vec2 normal, in WheelSnowSample sample, float quality)
    {
        float speed = MathF.Min(12, MathF.Abs(sample.Ground)), slip = MathF.Min(10, MathF.Abs(sample.Slip));
        float loose = surface switch { VehicleSurfaceKind.Sand => 1, VehicleSurfaceKind.Dirt => .76f, _ => .12f };
        // A spinning, hanging or barely touching axle cannot throw a loaded
        // tyre's mineral plume. Sliding is driven by dissipated contact work,
        // not absolute chassis speed or an input key.
        float bearing = Math.Clamp(4 * sample.Bearing, 0, 1);
        float flux = loose * quality * bearing * (.062f * speed + .095f * slip * sample.DryShear);
        if (!(flux > .01f)) return;
        Vector2 up = new(normal.X, normal.Y);
        Vector2 along = new Vector2(tangent.X, tangent.Y) * -MathF.Sign(slip > .2f * speed ? sample.Slip : sample.Ground);
        Vector2 source = hub + (along * .35f - up * .89f) * (radius * WeatherService.UnitsPerMetre);
        Vector2 jet = along * (22 + 15 * speed + 32 * slip) + up * (35 + 8 * speed + 12 * slip);
        Feed(key, Medium.Dust, source, jet, flux, offset: source - hub);
    }

    internal static bool Combustion(float rack, ref float flux, ref float soot)
    {
        if (!(rack > 0) || !float.IsFinite(rack)) { flux = soot = 0; return false; }
        float burn = MathF.Sqrt(MathF.Min(1, rack));
        flux *= .25f + .75f * burn;
        soot *= .40f + .60f * burn;
        return flux > .01f;
    }

    internal static void Anchor(uint key, Vector2 drawHub)
    {
        if (Count == 0) return;
        for (int i = 0; i < Streams; ++i)
        {
            ref Trail t = ref trails[i];
            if (t.Id != key || t.Count == 0) continue;
            ref Knot last = ref knots[i * History + (t.Start + t.Count - 1) % History];
            t.DrawHead = drawHub + t.Offset;
            t.Anchored = last.Age <= step + .001f && Vector2.DistanceSquared(last.P, t.DrawHead) < 160 * 160;
        }
    }

    internal static void Feed(uint id, Medium kind, Vector2 p, Vector2 v, float mass, float soot = 0, Vector2 offset = default)
    {
        if (!(mass > .01f) || !float.IsFinite(p.X + p.Y + v.X + v.Y + mass + soot)) return;
        // The existing exhaust producer supplies solved engine power / RPM,
        // authored emitter position, the point velocity and exhaust jet. The
        // fuel rack distinguishes actual combustion from an unfuelled spinning
        // shaft, which can retain substantial RPM after switch-off.
        if (kind == Medium.Exhaust && GameMain.GameSession != null && (id & 3u) == 3u &&
            Entity.FindEntityByID((ushort)(id >> 2)) is Item { Removed: false } truck &&
            truck.Prefab.Identifier == "bovc4310" && truck.GetComponent<VostokVehicleVisualComponent>() is { } visual)
        {
            float fuel = WheelDriveline.Fuel(visual.MeshMotion.Powertrain);
            if (!Combustion(fuel, ref mass, ref soot)) return;
        }
        int slot = -1;
        for (int i = 0; i < Streams; i++)
        {
            ref Trail t = ref trails[i];
            if (t.Count == 0) { if (slot < 0) slot = i; }
            else if (t.Id == id && t.Kind == kind) { slot = i; break; }
        }
        if (slot < 0) return;
        ref Trail trail = ref trails[slot];
        if (trail.Count == 0) trail = new Trail { Id = id, Kind = kind };
        bool reversed = Vector2.DistanceSquared(trail.Offset, offset) > 35 * 35;
        trail.Offset = offset;
        trail.Anchored = false;
        int next = (trail.Start + trail.Count) % History;
        int latest = slot * History + (next + History - 1) % History;
        if (!reversed && trail.Count > 1 && !knots[latest].Cut && Vector2.DistanceSquared(knots[latest].P, p) < 160 * 160 &&
            knots[slot * History + (next + History - 2) % History].Age < step + .0166f)
        {
            next = (next + History - 1) % History;
            trail.Count--;
            Count--;
        }
        ref Knot prev = ref knots[slot * History + (next + History - 1) % History];
        bool cut = reversed || trail.Count == 0 || prev.Age > .075f || Vector2.DistanceSquared(prev.P, p) > 160 * 160;
        float phase = cut ? (id * 13u % 193) : prev.Phase + prev.Age * 2.8f + MathF.Min(.4f, Vector2.Distance(prev.P, p) * .009f);
        knots[slot * History + next] = new Knot {
            P = p, Last = p, V = v, Mass = MathF.Min(1, mass), Soot = soot, Phase = phase, Cut = cut
        };
        if (trail.Count == History) trail.Start = (trail.Start + 1) % History;
        else { trail.Count++; Count++; }
    }

    internal static void Step(float dt, Vector2 wind, WeatherGrid grid)
    {
        if (Count == 0 || !(dt > 0) || !float.IsFinite(dt)) return;
        if (!float.IsFinite(wind.X + wind.Y)) wind = default;
        step = MathF.Min(dt, .2f);
        for (int i = 0; i < Streams; i++)
        {
            ref Trail trail = ref trails[i];
            if (trail.Count == 0) continue;
            trail.Anchored = false;
            bool smoke = trail.Kind == Medium.Exhaust;
            float life = smoke ? 1.8f : .89f;
            float tau = smoke ? .31f : .18f;
            float drag = MathF.Exp(-step / tau);
            var history = knots.AsSpan(i * History, History);
            for (int j = 0; j < trail.Count; j++)
            {
                ref Knot k = ref history[(trail.Start + j) % History];
                k.Age += step;
                if (k.Age >= life || k.Mass <= 0) continue;
                float air = grid == null ? 1 : WeatherService.SkyAt(k.P);
                Vector2 target = wind * air + Vector2.UnitY * (smoke ? 48 + 28 * k.Soot : -15);
                Vector2 drift = k.V - target;
                k.Last = k.P;
                k.P += target * step + drift * (tau * (1 - drag));
                k.V = target + drift * drag;
                if (grid != null && !grid.SegmentClear(WeatherMap.Local(k.Last), WeatherMap.Local(k.P))) k.Mass = 0;
            }
            while (trail.Count > 0 && history[trail.Start].Age >= life)
            {
                trail.Start = (trail.Start + 1) % History;
                trail.Count--;
                Count--;
            }
        }
    }

    internal static int Build(Span<VertexPositionColorTexture> output, Matrix camera, int width, int height, float alpha)
    {
        if (Count == 0) return 0;
        int n = 0;
        float scale = MathF.Sqrt(camera.M11 * camera.M11 + camera.M12 * camera.M12);
        for (int i = 0; i < Streams; i++)
        {
            ref Trail t = ref trails[i];
            if (t.Count < 2) continue;
            var history = knots.AsSpan(i * History, History);
            bool smoke = t.Kind == Medium.Exhaust;
            VertexPositionColorTexture left = default, right = default;
            Vector2 previous = default, side = default;
            bool visible = false, connect = false;
            for (int j = 0; j < t.Count; j++)
            {
                ref Knot k = ref history[(t.Start + j) % History];
                if (k.Mass <= 0) { connect = false; continue; }
                connect &= !k.Cut;
                ref Knot after = ref history[(t.Start + j + 1) % History];
                bool more = j + 1 < t.Count && !after.Cut && after.Mass > 0;
                Vector2 p = t.Anchored && j + 1 == t.Count ? t.DrawHead : Vector2.Lerp(k.Last, k.P, alpha);
                Vector2 next = !more ? p : t.Anchored && j + 2 == t.Count ? t.DrawHead : Vector2.Lerp(after.Last, after.P, alpha);
                Vector2 tangent = next - (connect ? previous : p);
                if (tangent.LengthSquared() > .001f)
                {
                    Vector2 normal = Vector2.Normalize(new Vector2(tangent.Y, tangent.X));
                    if (connect && Vector2.Dot(normal, side) < 0) normal = -normal;
                    side = normal;
                }
                float age = MathF.Max(0, k.Age - step * (1 - alpha));
                float a = Math.Clamp(age / (smoke ? 1.8f : .89f), 0, 1);
                float radius = smoke ? 4 + age * (37 + 13 * k.Soot) : 6 + age * 68;
                float fade = (1 - a) * (1 - a);
                if (!connect || !more) fade = 0;
                Color density = new(k.Mass * fade, k.Soot, a, .5f * (byte)t.Kind);
                Vector2 at = new(p.X, -p.Y);
                Vector2 screen = Vector2.Transform(at, camera);
                float margin = (radius + 80) * scale;
                bool inView = screen.X >= -margin && screen.Y >= -margin && screen.X <= width + margin && screen.Y <= height + margin;
                VertexPositionColorTexture l = new(new Vector3(at - side * radius, radius * .0025f), density, new(-radius * .01f, k.Phase));
                VertexPositionColorTexture r = new(new Vector3(at + side * radius, radius * .0025f), density, new(radius * .01f, k.Phase));
                if (connect && (visible || inView))
                {
                    if (n > output.Length - 4) return n / 4;
                    output[n++] = left; output[n++] = right; output[n++] = r; output[n++] = l;
                }
                previous = p; connect = true; visible = inView;
                left = l; right = r;
            }
        }
        return n / 4;
    }
}
