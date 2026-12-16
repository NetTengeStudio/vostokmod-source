using System;
using Barotrauma;
using Barotrauma.Lights;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Vehicles.Physics;

namespace Vostok.Weather;

// One row of radial depths per emitter. Rasterize the angular interval of
// each facing edge, independent of screen position and light-map resolution.
internal sealed class StationLights : IDisposable
{
    private const int Rays = 1024, Capacity = 256;
    private readonly Vector2[] directions = new Vector2[Rays];
    private readonly float[] distances = new float[Rays * Capacity];
    private readonly VertexPositionColorTexture[] quad = new VertexPositionColorTexture[4];
    private readonly Vector4[] circles = new Vector4[Capacity], colours = new Vector4[Capacity];
    private readonly Vector2[] beams = new Vector2[Capacity];
    private readonly LightSource[] lamps = new LightSource[32];
    private readonly Texture2D depths;
    private int[] hits = Array.Empty<int>();
    private WeatherGeometry geometry;
    private WeatherRect visible;
    private int count;

    internal StationLights(GraphicsDevice device)
    {
        depths = new Texture2D(device, Rays, Capacity, false, SurfaceFormat.Single);
        for (int i = 0; i < Rays; i++) {
            float angle = i * (MathF.Tau / Rays);
            directions[i] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        }
        // Unregistered lights belong to this pass and never consume the
        // engine's visible light quota or enter its second shadow solver.
        for (int i = 0; i < lamps.Length; i++) {
            var lamp = new LightSource(Vector2.Zero, 1650, Color.White, null, addLight: false);
            lamp.LightSourceParams.Directional = true;
            lamp.Update(0);
            lamps[i] = lamp;
        }
    }

    internal void BeginFrame(WeatherGeometry field, WeatherRect view)
    {
        geometry = field;
        visible = view;
        count = 0;
        if (hits.Length < field.Count) Reserve(field.Count);
        WeatherLightHalos.Collect(this);
        int n = 0;
        foreach (Item truck in WeatherLightHalos.Trucks) {
            var tracked = truck.GetComponent<VostokVehicleComponent>();
            if (tracked == null || !tracked.IgnitionOn || truck.Condition <= 0 || truck.InWater) continue;
            float power = Math.Clamp(tracked.Modules.Health(VehicleModuleId.Electrical) * 2f, 0, 1);
            if (power <= 0) continue;
            truck.body.UpdateDrawPosition();
            Matrix tilt = Matrix.CreateRotationZ(truck.body.DrawRotation);
            // Authored coordinates in both C4310 LODs, 200 model units/m.
            // Project the two headlights to the same plane as the cab.
            Vector3 axis = VehiclePoseSockets.Transform(truck, new Vector3(-1, -.105f, 0), false);
            Vector2 aim = Vector2.TransformNormal(new Vector2(axis.X, axis.Y), tilt);
            for (int side = -1; side <= 1; side += 2) {
                Vector3 p = VehiclePoseSockets.Transform(truck, new Vector3(-784, 68, 174 * side), false);
                var lamp = lamps[n++ % lamps.Length];
                lamp.Position = truck.body.DrawPosition + Vector2.TransformNormal(new Vector2(p.X, p.Y) * truck.Scale, tilt);
                lamp.Rotation = MathF.Atan2(aim.Y, aim.X);
                lamp.Color = new Color(1f, .853f, .645f, power * .53f);
                Collect(lamp);
            }
        }
    }

    private void Reserve(int size) => hits = new int[size];

    internal bool Collect(LightSource light)
    {
        if (WeatherLightHalos.IsBurner(light)) return true;
        if (light.Range < 1 || light.Color.A == 0 || count == Capacity) return false;
        Vector2 world = light.Position + (light.ParentSub?.DrawPosition ?? Vector2.Zero);
        Vector2 p = (world - WeatherMap.DrawFrame) / WeatherService.UnitsPerMetre;
        Vector2 beam = Vector2.Zero;
        if (light.LightSourceParams.Directional) {
            float angle = light.Rotation - light.LightSourceParams.RotationRad;
            beam = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            // Holdable in a head slot keeps the item's own physics body.
            // A Wearable light can instead be parented directly to a limb.
            Character wearer = light.ParentBody?.UserData switch {
                Item torch when torch.Prefab.Identifier == "flashlight" &&
                    torch.ParentInventory?.Owner is Character c && c.Inventory.IsInLimbSlot(torch, InvSlotType.Head) => c,
                Limb { type: LimbType.Head } head when
                    head.character.Inventory?.GetItemInLimbSlot(InvSlotType.Head)?.Prefab.Identifier == "flashlight" => head.character,
                _ => null
            };
            if (wearer is { IsDead: false, IsIncapacitated: false }) {
                // Both local pointer and network aim must be in the same
                // interpolated frame as the actual lamp, even in a moving sub.
                Vector2 aimPoint = wearer == Character.Controlled ? wearer.CursorPosition : wearer.SmoothedCursorPosition;
                Vector2 target = aimPoint + (wearer.AnimController?.CurrentHull?.Submarine?.DrawPosition ?? Vector2.Zero);
                Vector2 gaze = target - world;
                float along = Vector2.Dot(beam, gaze);
                float pitch = MathF.Atan2(beam.X * gaze.Y - beam.Y * gaze.X, MathF.Max(22, along));
                pitch = Math.Clamp(pitch, -1.36f, 1.36f) * Math.Clamp((along + 65) / 65, 0, 1);
                beam = Vector2.TransformNormal(beam, Matrix.CreateRotationZ(pitch));
            }
        }
        float gain = light.CurrentBrightness * (light.Color.A / 255f);
        int before = count;
        Emit(new Vec2(p.X, p.Y), MathF.Max(light.TextureRange, light.Range) / WeatherService.UnitsPerMetre,
            light.Color.ToVector3() * gain, beam);
        return count != before;
    }

    private static int Bearing(Vector2 v) => (int)MathF.Round(MathF.Atan2(v.Y, v.X) * (Rays / MathF.Tau));

    private void RasterEdge(int row, Vector2 a, Vector2 b)
    {
        float cross = a.X * b.Y - a.Y * b.X;
        if (cross >= -1e-8f) return; // counterclockwise polygons, front face
        int start = Bearing(b), end = Bearing(a);
        if (end < start) end += Rays;
        if (end - start > Rays / 2) return;
        Vector2 edge = b - a;
        for (int k = start; k <= end; k++) {
            int bin = k & (Rays - 1);
            Vector2 dir = directions[bin];
            float den = dir.X * edge.Y - dir.Y * edge.X;
            if (den >= -1e-8f) continue;
            ref float d = ref distances[row + bin];
            d = MathF.Min(d, cross / den);
        }
    }

    internal void Emit(Vec2 centre, float radius, Vector3 colour, Vector2 beam = default)
    {
        if (count >= Capacity || radius <= .02f || colour.LengthSquared() < .000001f ||
            !float.IsFinite(centre.X + centre.Y + radius + colour.LengthSquared() + beam.X + beam.Y) ||
            centre.X + radius < visible.Left || centre.X - radius > visible.Right ||
            centre.Y + radius < visible.Bottom || centre.Y - radius > visible.Top) return;
        // A wall-mounted lamp can be slightly inset into its housing.
        var wall = geometry.Sample(centre, .05f);
        if (wall.Distance < .012f) centre += wall.Normal * (.012f - wall.Distance);
        Vector2 origin = new(centre.X, centre.Y);
        int slot = count++, row = slot * Rays;
        circles[slot] = new Vector4(origin, radius, (slot + .5f) / Capacity);
        colours[slot] = new Vector4(colour, beam == Vector2.Zero ? 0f : 1f);
        beams[slot] = beam;
        Array.Fill(distances, radius + 1, row, Rays);
        int found = geometry.Overlapping(new WeatherRect(centre.X - radius, centre.Y - radius,
            centre.X + radius, centre.Y + radius), hits);
        for (int i = 0; i < found; i++) {
            var points = geometry.PolygonVertices(hits[i], out _);
            if (points.IsEmpty) continue;
            Vector2 prev = new(points[^1].X - origin.X, points[^1].Y - origin.Y);
            foreach (var point in points) {
                Vector2 next = new(point.X - origin.X, point.Y - origin.Y);
                RasterEdge(row, prev, next);
                prev = next;
            }
        }
        if (beam == Vector2.Zero) return;
        // A single diffuse secondary source just in front of the first hit.
        // Its own visibility trace confines reflected light to the incident side.
        float hit = distances[row + (Bearing(beam) & (Rays - 1))];
        if (hit < radius * .85f) {
            // Reserve a fraction of the primary's incident power for a
            // single diffuse return. The shader accumulates squared amplitudes.
            float share = .0729f / (1 + hit * hit * .16f);
            int before = count;
            Emit(centre + new Vec2(beam.X, beam.Y) * MathF.Max(0, hit - .052f),
                MathF.Min(2.4f, 1.15f + hit * .5f), colour * MathF.Sqrt(share));
            if (count != before)
                colours[slot] = new Vector4(colour * MathF.Sqrt(1f - share), 1f);
        }
    }

    internal void Draw(GraphicsDevice device, Effect effect)
    {
        if (count == 0) return;
        depths.SetData(0, new Rectangle(0, 0, Rays, count), distances, 0, count * Rays);
        effect.Parameters["RadialDepth"].SetValue(depths);
        effect.CurrentTechnique = effect.Techniques["Emitter"];
        for (int i = 0; i < count; i++) {
            Vector4 c = circles[i];
            effect.Parameters["Source"].SetValue(c);
            effect.Parameters["Flux"].SetValue(colours[i]);
            effect.Parameters["Axis"].SetValue(beams[i]);
            for (int k = 0; k < 4; k++) {
                Vector2 uv = new((k & 1) * 2 - 1, (k >> 1) * 2 - 1);
                quad[k] = new VertexPositionColorTexture(new Vector3(c.X + uv.X * c.Z, c.Y + uv.Y * c.Z, 0), Color.White, uv);
            }
            effect.CurrentTechnique.Passes[0].Apply();
            device.DrawUserPrimitives(PrimitiveType.TriangleStrip, quad, 0, 2);
        }
        effect.Parameters["RadialDepth"].SetValue((Texture2D)null);
    }

    public void Dispose() => depths.Dispose();
}
