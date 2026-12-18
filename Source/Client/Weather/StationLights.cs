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
            if (tracked?.Interaction.Cabin is not { } cab || truck.Condition <= 0 || truck.InWater ||
                truck.body is not { Enabled: true } || !(cab.Lit || cab.Fan)) continue;
            truck.body.UpdateDrawPosition();
            EmitTruckLamp3D(truck, new Vector3(-560f, 265f, 0f), 1.35f,
                new Vector3(.46f, .21f, .06f) * cab.DashboardLight);
            if (!cab.Lit || WeatherLightHalos.NativeOwns(truck, out _)) continue;
            // Exact 3D model.bovmesh coordinates (200 model units = 1 m) using VehicleMeshRenderer's
            // interpolated DrawHeading + 3D body-occlusion check so lamps never detach or shine through wheels on turns.
            if (!Vehicles.VehicleMeshRenderer.TryProjectTruckDir3D(truck, new Vector3(-1f, -0.095f, 0f), true, out Vector2 aim2D, out float aimZ))
                continue;
            float inPlane = aim2D.Length();
            Vector2 beamDir = inPlane > 0.22f
                ? aim2D / inPlane
                : Vector2.Normalize(new Vector2(aim2D.X, MathF.Min(aim2D.Y, -0.18f)));
            float beamAngle = MathF.Atan2(beamDir.Y, beamDir.X);
            float forwardVisibility = Math.Clamp(inPlane, 0.28f, 1f);
            float reachScale = 0.55f + 0.45f * forwardVisibility;
            for (int side = -1; side <= 1; side += 2) {
                // Rear taillights mounted directly on the kung lower rear bar (Part[15]: X=+3.77m, Y=+0.80m, Z=±1.02m).
                Vector3 tailSocket = new(754f, 160f, 204f * side);
                if (!Vehicles.VehicleMeshRenderer.IsC4310PointOccluded(truck, tailSocket, true))
                    EmitTruckLamp3D(truck, tailSocket, .92f, new Vector3(.34f, .024f, .008f));

                // Front bumper headlights (Part[0]: X=-3.92m, Y=+0.35m, Z=±0.86m).
                Vector3 headSocket = new(-784f, 70f, 172f * side);
                bool occluded = Vehicles.VehicleMeshRenderer.IsC4310PointOccluded(truck, headSocket, true);
                if (occluded) continue;
                if (!Vehicles.VehicleMeshRenderer.TryProjectTruck3D(truck, headSocket, true, out Vector2 worldHead, out _)) continue;
                // Wide near-field snow spill right in front of bumper so snowdrifts light up smoothly without narrow SVG triangles.
                Vector2 spillWorld = worldHead + beamDir * (2.6f * WeatherService.UnitsPerMetre * forwardVisibility);
                Vector2 spillLocal = (spillWorld - WeatherMap.DrawFrame) / WeatherService.UnitsPerMetre;
                Emit(new Vec2(spillLocal.X, spillLocal.Y), 4.2f * reachScale, new Vector3(.62f, .52f, .38f) * (0.45f + 0.55f * forwardVisibility));

                if (inPlane > 0.26f) {
                    var lamp = lamps[n++ % lamps.Length];
                    lamp.Position = worldHead;
                    lamp.Range = 2200f * reachScale;
                    lamp.Rotation = beamAngle;
                    lamp.Color = new Color(1f, .88f, .68f, .62f * forwardVisibility);
                    CollectSupplemental(lamp);
                }
            }
        }
    }

    private void EmitTruckLamp3D(Item truck, Vector3 socket, float radius, Vector3 color)
    {
        if (!Vehicles.VehicleMeshRenderer.TryProjectTruck3D(truck, socket, true, out Vector2 world, out _)) return;
        Vector2 local = (world - WeatherMap.DrawFrame) / WeatherService.UnitsPerMetre;
        Emit(new Vec2(local.X, local.Y), radius, color);
    }

    private void Reserve(int size) => hits = new int[size];

    // These are unregistered Vostok emitters only. Vanilla lamp volumes never
    // enter this solver; they retain native scheduling, direction and occlusion.
    private void CollectSupplemental(LightSource light)
    {
        if (light.Range < 1 || light.Color.A == 0 || count == Capacity) return;
        Vector2 world = light.Position + (light.ParentSub?.DrawPosition ?? Vector2.Zero);
        Vector2 p = (world - WeatherMap.DrawFrame) / WeatherService.UnitsPerMetre;
        float range = MathF.Max(light.TextureRange, light.Range) / WeatherService.UnitsPerMetre;
        float angle = light.Rotation - light.LightSourceParams.RotationRad;
        Vector2 beam = new(MathF.Cos(angle), MathF.Sin(angle));
        float gain = light.CurrentBrightness * (light.Color.A / 255f);
        Emit(new Vec2(p.X, p.Y), range, light.Color.ToVector3() * gain, beam);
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
        // Squaring a negative input channel must not manufacture emission.
        colour = Vector3.Max(Vector3.Zero, colour);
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
        // Bound 256-way FP16 accumulation even with the near-field spill (1.04)
        // and a worst-case round up of half a binary16 ULP below 65504 (16).
        // 256 * (15^2 * 1.04 + 16) = 64000. Rescale hue, don't clip channels.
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
