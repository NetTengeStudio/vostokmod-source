using System;
using System.Runtime.InteropServices;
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
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct LampVertex : IVertexType
    {
        internal Vector2 Position;
        internal Vector4 UvSizeRow, Flux;
        internal Vector3 AxisExterior;
        internal static readonly VertexDeclaration Declaration = new(
            new VertexElement(0, VertexElementFormat.Vector2, VertexElementUsage.Position, 0),
            new VertexElement(8, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 0),
            new VertexElement(24, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 1),
            new VertexElement(40, VertexElementFormat.Vector3, VertexElementUsage.TextureCoordinate, 2));
        VertexDeclaration IVertexType.VertexDeclaration => Declaration;
    }

    private readonly LampVertex[] vertices = new LampVertex[Capacity * 4];
    private readonly short[] indices = new short[Capacity * 6];
    private readonly Vector4[] circles = new Vector4[Capacity], colours = new Vector4[Capacity];
    private readonly Vector3[] beams = new Vector3[Capacity];
    private readonly uint[] revisions = new uint[Capacity];
    private readonly bool[] changed = new bool[Capacity];
    private readonly LightSource[] lamps = new LightSource[32];
    private readonly Texture2D depths;
    private int[] hits = Array.Empty<int>();
    private WeatherGrid grid;
    private WeatherGeometry geometry;
    internal bool Ready => !depths.IsDisposed && vertexBuffer is { IsDisposed: false } && indexBuffer is { IsDisposed: false };
    internal long GpuBytes => (long)Rays * Capacity * sizeof(float) +
        (long)vertices.Length * LampVertex.Declaration.VertexStride + (long)indices.Length * sizeof(short);
    private DynamicVertexBuffer vertexBuffer;
    private IndexBuffer indexBuffer;
    private WeatherRect visible;
    private int count, uploaded;

    internal StationLights(GraphicsDevice device)
    {
        for (int i = 0; i < Capacity; i++) {
            int k = i * 6;
            short a = (short)(4 * i);
            indices[k] = a; indices[k + 1] = indices[k + 3] = (short)(a + 1);
            indices[k + 2] = indices[k + 4] = (short)(a + 2); indices[k + 5] = (short)(a + 3);
        }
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
        try {
            depths = new Texture2D(device, Rays, Capacity, false, SurfaceFormat.Single);
            vertexBuffer = new DynamicVertexBuffer(device, LampVertex.Declaration, vertices.Length, BufferUsage.WriteOnly);
            indexBuffer = new IndexBuffer(device, IndexElementSize.SixteenBits, indices.Length, BufferUsage.WriteOnly);
            indexBuffer.SetData(indices);
        } catch { Dispose(); throw; }
    }

    internal void BeginFrame(WeatherGrid field, WeatherRect view)
    {
        grid = field;
        if (!ReferenceEquals(geometry, field.LightGeometry)) {
            geometry = field.LightGeometry;
            Array.Clear(circles);
        }
        visible = view;
        count = 0;
        if (hits.Length < geometry.Count) Reserve(geometry.Count);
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
                Collect(lamp, native: false);
            }
        }
    }

    private void Reserve(int size) => hits = new int[size];

    internal bool Collect(LightSource light, bool native = true)
    {
        if (WeatherLightHalos.IsBurner(light)) return true;
        if (light.Range < 1 || light.Color.A == 0 || count == Capacity) return false;
        Vector2 world = light.Position + (light.ParentSub?.DrawPosition ?? Vector2.Zero);
        Vector2 p = (world - WeatherMap.DrawFrame) / WeatherService.UnitsPerMetre;
        float range = MathF.Max(light.TextureRange, light.Range) / WeatherService.UnitsPerMetre;
        // A non-station sub has its own moving blockers. Likewise, only the
        // engine can shade a footprint that crosses our lighting boundary.
        // Leave those sources untouched, even if the camera is fully inside.
        if (native && ((light.ParentSub != null && light.ParentSub != Submarine.MainSub) ||
            !CanReplace(p.X, p.Y, range) || (light.OverrideLightTexture != null && !light.LightSourceParams.Directional))) return false;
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
        return Emit(new Vec2(p.X, p.Y), range, light.Color.ToVector3() * gain, beam);
    }

    internal bool CanReplace(float x, float y, float radius)
    {
        const float feather = .35f;
        float reach = radius + feather;
        return grid.Bounds.Contains(x - reach, y - reach) && grid.Bounds.Contains(x + reach, y + reach);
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

    internal bool Emit(Vec2 centre, float radius, Vector3 colour, Vector2 beam = default)
    {
        if (count >= Capacity || radius <= .02f || colour.LengthSquared() < .000001f ||
            !float.IsFinite(centre.X + centre.Y + radius + colour.LengthSquared() + beam.X + beam.Y) ||
            centre.X + radius < visible.Left || centre.X - radius > visible.Right ||
            centre.Y + radius < visible.Bottom || centre.Y - radius > visible.Top) return false;
        // A wall-mounted lamp can be slightly inset into its housing.
        var wall = geometry.Sample(centre, .05f);
        if (wall.Distance < .012f) centre += wall.Normal * (.012f - wall.Distance);
        Vector2 origin = new(centre.X, centre.Y);
        int slot = count++, row = slot * Rays;
        var bounds = new WeatherRect(centre.X - radius, centre.Y - radius, centre.X + radius, centre.Y + radius);
        Vector4 previous = circles[slot];
        circles[slot] = new Vector4(origin, radius, (slot + .5f) / Capacity);
        // Keep the entire batch finite under 256-way FP16 additive overlap,
        // including the near-field cone spill (1.04). No per-channel clipping.
        float peak = MathF.Max(colour.X, MathF.Max(colour.Y, colour.Z));
        if (peak > 15) colour *= 15 / peak;
        colours[slot] = new Vector4(colour, beam == Vector2.Zero ? 0f : 1f);
        beams[slot] = new Vector3(beam, grid.IsInterior(grid.Index(centre.X, centre.Y)) ? 0 : 1);

        // A depth row depends on the origin/range and nearby geometry only.
        // Colour, aim, brightness and camera motion never invalidate depth.
        // Reordered lights safely miss the cache unless the footprint agrees.
        if (previous != circles[slot] || geometry.ChangedIn(revisions[slot], bounds)) {
            RasterRow(row, origin, radius, bounds);
            changed[slot] = true;
        }
        revisions[slot] = geometry.Revision;
        if (beam == Vector2.Zero) return true;
        // A single diffuse secondary source just in front of the first hit.
        // Its own visibility trace confines reflected light to the incident side.
        float hit = distances[row + (Bearing(beam) & (Rays - 1))];
        if (hit < radius * .85f) {
            // Reserve a fraction of the primary's incident power for a
            // single diffuse return. The shader accumulates squared amplitudes.
            float share = .0729f / (1 + hit * hit * .16f);
            Vec2 reflected = centre + new Vec2(beam.X, beam.Y) * MathF.Max(0, hit - .052f);
            // Quantised central ray and the true cone axis can disagree
            // near a jamb. Never move a bounce behind a closed leaf.
            if (geometry.SegmentClear(centre, reflected) &&
                Emit(reflected, MathF.Min(2.4f, 1.15f + hit * .5f), colour * MathF.Sqrt(share)))
                colours[slot] = new Vector4(colour * MathF.Sqrt(1f - share), 1f);
        }
        return true;
    }

    private void RasterRow(int row, Vector2 origin, float radius, in WeatherRect bounds)
    {
        Array.Fill(distances, radius + 1, row, Rays);
        int found = geometry.Overlapping(bounds, hits);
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
    }

    internal void Draw(GraphicsDevice device, Effect effect)
    {
        if (count == 0) return;
        // A SetData call on the game's GL fork creates a managed dispatch.
        // Bound this to one contiguous update even for alternating dirty
        // slots. A static frame uploads neither depths nor vertex records.
        int first = 0, last = count - 1;
        while (first <= last && !changed[first]) first++;
        while (last >= first && !changed[last]) last--;
        if (first <= last) {
            int rows = last - first + 1;
            depths.SetData(0, new Rectangle(0, first, Rays, rows), distances, first * Rays, rows * Rays);
            Array.Clear(changed, first, rows);
        }
        bool upload = false;
        for (int i = 0; i < count; i++) {
            Vector4 c = circles[i];
            ref readonly LampVertex prior = ref vertices[i * 4];
            if (prior.Position == new Vector2(c.X - c.Z, c.Y - c.Z) &&
                prior.UvSizeRow.Z == c.Z && prior.Flux == colours[i] && prior.AxisExterior == beams[i]) continue;
            upload = true;
            for (int k = 0; k < 4; k++) {
                Vector2 uv = new((k & 1) * 2 - 1, (k >> 1) * 2 - 1);
                vertices[i * 4 + k] = new LampVertex {
                    Position = new Vector2(c.X + uv.X * c.Z, c.Y + uv.Y * c.Z),
                    UvSizeRow = new Vector4(uv, c.Z, c.W), Flux = colours[i], AxisExterior = beams[i]
                };
            }
        }
        // Discard invalidates all trailing slots. Re-upload on growth even
        // if the old CPU records at those offsets still compare equal.
        if (upload || count > uploaded) {
            vertexBuffer.SetData(vertices, 0, count * 4, SetDataOptions.Discard);
            uploaded = count;
        }
        effect.Parameters["RadialDepth"].SetValue(depths);
        try {
            effect.CurrentTechnique = effect.Techniques["LampBatch"];
            effect.CurrentTechnique.Passes[0].Apply();
            device.Indices = indexBuffer;
            device.SetVertexBuffer(vertexBuffer);
            device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, count * 2);
        } finally {
            device.SetVertexBuffer(null);
            device.Indices = null;
            effect.Parameters["RadialDepth"].SetValue((Texture2D)null);
        }
    }

    public void Dispose()
    {
        depths?.Dispose();
        vertexBuffer?.Dispose();
        indexBuffer?.Dispose();
        foreach (LightSource lamp in lamps) lamp?.Reset();
    }
}
