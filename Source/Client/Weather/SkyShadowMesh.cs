using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;

namespace Vostok.Weather {
    /// <summary>
    /// Station-space triangle streams for caps, extruded edges and interior coverage.
    /// Wall cap vertices encode thin-axis half-thickness in Position.z and outward thin-axis unit
    /// vector in TextureCoordinate for conservative coverage on the diffuse lattice
    /// while the direct pass uses the original outlines.
    /// </summary>
    internal sealed class SkyShadowMesh : IDisposable {
        private readonly GraphicsDevice device;

        // Immutable static buffers (uploaded ONCE per round when geometry topology changes!)
        private VertexBuffer staticBuffer;
        private int staticWallCaps, staticCaps, staticShadowEnd, staticTotal;

        // Tiny dynamic buffer strictly for O(D) moving door/hatch leaves (0 scan of static walls!)
        private DynamicVertexBuffer dynamicBuffer;
        private VertexPositionTexture[] staging = Array.Empty<VertexPositionTexture>();
        private int dynCaps, dynShadowEnd;

        private WeatherGeometry boundStatic;
        private uint staticRevision, gateRevision;
        internal float Reach { get; private set; }
        internal long GpuBytes =>
            (staticBuffer != null ? (long)staticBuffer.VertexCount * VertexPositionTexture.VertexDeclaration.VertexStride : 0) +
            (dynamicBuffer != null ? (long)dynamicBuffer.VertexCount * VertexPositionTexture.VertexDeclaration.VertexStride : 0);

        internal SkyShadowMesh(GraphicsDevice device) { this.device = device; }

        internal void Upload(WeatherGrid grid) {
            WeatherGeometry geometry = grid.LightGeometry;
            // Opening a leaf does not invalidate the static vertex stream.
            // A non-gate edit to the SAME geometry object must invalidate it.
            bool rebuildStatic = !ReferenceEquals(boundStatic, geometry) || staticBuffer?.IsDisposed == true ||
                unchecked(geometry.Revision - staticRevision) != unchecked(geometry.GateRevision - gateRevision);
            if (rebuildStatic) {
                UploadStatic(grid);
                boundStatic = geometry;
            }
            UploadDynamicGates(geometry);
            staticRevision = geometry.Revision;
            gateRevision = geometry.GateRevision;
        }

        private void UploadStatic(WeatherGrid grid) {
            WeatherGeometry geometry = grid.LightGeometry;
            WeatherRect bounds = grid.Bounds;
            ReadOnlySpan<WeatherRect> rooms = grid.OpticalRooms;
            int needed = checked(rooms.Length * 6 + (grid.Width + 4) * 6);
            float left = bounds.Left, right = bounds.Right, bottom = bounds.Bottom, top = bounds.Top;
            for (int i = 0; i < geometry.Count; i++) {
                if (geometry.IsGate(i)) continue;
                ReadOnlySpan<Vec2> points = geometry.PolygonVertices(i, out _);
                if (points.Length < 3) continue;
                needed = checked(needed + (points.Length - 2) * 3 + points.Length * 6);
                for (int j = 0; j < points.Length; j++) {
                    Vec2 p = points[j];
                    left = MathF.Min(left, p.X); right = MathF.Max(right, p.X);
                    bottom = MathF.Min(bottom, p.Y); top = MathF.Max(top, p.Y);
                }
            }
            double width = (double)right - left, height = (double)top - bottom;
            Reach = (float)Math.Sqrt(width * width + height * height);
            if (!float.IsFinite(Reach)) throw new InvalidOperationException("Shadow geometry exceeds the supported coordinate range");

            EnsureStaging(needed);
            int count = 0;
            // 1. Static wall caps with thin-axis metadata
            for (int i = 0; i < geometry.Count; i++) {
                if (geometry.IsGate(i)) continue;
                ReadOnlySpan<Vec2> points = geometry.PolygonVertices(i, out _);
                EmitWallCap(ref count, points);
            }
            staticWallCaps = count;
            // 1b. Continuous solid underground bedrock massif below the lowest terrain/foundation slabs.
            // Seals sloped-slab joints and extends smoothly beneath & beyond the hangar (zero light/fog teeth, zero 90-deg box!).
            EmitUndergroundMassif(grid, ref count);
            staticCaps = count;

            // 2. Shadow extrusion quads
            for (int i = 0; i < geometry.Count; i++) {
                if (geometry.IsGate(i)) continue;
                ReadOnlySpan<Vec2> points = geometry.PolygonVertices(i, out _);
                if (points.Length < 3) continue;
                for (int j = 0; j < points.Length; j++) {
                    Vec2 a = points[j], b = points[(j + 1) % points.Length], delta = b - a;
                    Vector2 normal = new(delta.Y, -delta.X);
                    Emit(ref count, a, 0f, normal); Emit(ref count, b, 0f, normal); Emit(ref count, a, 1f, normal);
                    Emit(ref count, a, 1f, normal); Emit(ref count, b, 0f, normal); Emit(ref count, b, 1f, normal);
                }
            }
            staticShadowEnd = count;

            // 3. Room interior hulls (written independently to Green channel)
            foreach (var room in rooms) {
                Vec2 a = new(room.Left, room.Top), b = new(room.Right, room.Top);
                Vec2 c = new(room.Right, room.Bottom), d = new(room.Left, room.Bottom);
                Emit(ref count, a, 99f, Vector2.Zero); Emit(ref count, b, 99f, Vector2.Zero); Emit(ref count, c, 99f, Vector2.Zero);
                Emit(ref count, a, 99f, Vector2.Zero); Emit(ref count, c, 99f, Vector2.Zero); Emit(ref count, d, 99f, Vector2.Zero);
            }
            staticTotal = count;

            staticBuffer?.Dispose();
            staticBuffer = null;
            if (staticTotal > 0) {
                staticBuffer = new VertexBuffer(device, typeof(VertexPositionTexture), staticTotal, BufferUsage.WriteOnly);
                staticBuffer.SetData(staging, 0, staticTotal);
            }
        }

        private void UploadDynamicGates(WeatherGeometry geometry) {
            ReadOnlySpan<int> gates = geometry.GatePolygonIndices;
            int needed = gates.Length * (6 + 24);
            if (needed == 0) { dynCaps = dynShadowEnd = 0; return; }
            EnsureStaging(needed);

            int count = 0;
            for (int g = 0; g < gates.Length; g++) {
                ReadOnlySpan<Vec2> points = geometry.PolygonVertices(gates[g], out _);
                EmitWallCap(ref count, points);
            }
            dynCaps = count;

            for (int g = 0; g < gates.Length; g++) {
                ReadOnlySpan<Vec2> points = geometry.PolygonVertices(gates[g], out _);
                if (points.Length < 3) continue;
                for (int j = 0; j < points.Length; j++) {
                    Vec2 a = points[j], b = points[(j + 1) % points.Length], delta = b - a;
                    Vector2 normal = new(delta.Y, -delta.X);
                    Emit(ref count, a, 0f, normal); Emit(ref count, b, 0f, normal); Emit(ref count, a, 1f, normal);
                    Emit(ref count, a, 1f, normal); Emit(ref count, b, 0f, normal); Emit(ref count, b, 1f, normal);
                }
            }
            dynShadowEnd = count;

            if (dynamicBuffer == null || dynamicBuffer.IsDisposed || dynamicBuffer.VertexCount < needed) {
                dynamicBuffer?.Dispose();
                dynamicBuffer = new DynamicVertexBuffer(device, typeof(VertexPositionTexture), Math.Max(256, needed), BufferUsage.WriteOnly);
            }
            if (dynShadowEnd > 0) {
                dynamicBuffer.SetData(staging, 0, dynShadowEnd, SetDataOptions.Discard);
            }
        }

        private void EmitUndergroundMassif(WeatherGrid grid, ref int count) {
            int cols = grid.Width;
            if (cols <= 0) return;
            float cell = grid.Cell, ox = grid.Origin.X;
            var groundY = new float[cols];
            var ceilingY = new float[cols];
            var hasGround = new bool[cols];
            int firstValid = -1, lastValid = -1;
            float minGround = float.PositiveInfinity;

            for (int x = 0; x < cols; x++) {
                int start = grid.ColumnStart(x), end = grid.ColumnStart(x + 1);
                if (start >= end) continue;
                int lowestSlot = grid.ColumnSlot(start);
                float topY = grid.SurfaceY(lowestSlot);
                float botY = grid.SolidBottom(lowestSlot);
                if (!float.IsFinite(topY)) continue;
                // Use sub-cell exact SurfaceY to follow sloped terrain/foundation slabs smoothly (zero grid-cell staircase steps!).
                // Only drop toward botY when the lowest solid is a tall vertical wall (thickness > 1.35 m).
                float thickness = float.IsFinite(botY) ? (topY - botY) : 0.4f;
                float y = thickness > 1.35f ? (botY + 0.16f) : (topY - 0.18f);
                groundY[x] = y;
                ceilingY[x] = topY - 0.10f;
                hasGround[x] = true;
                if (firstValid < 0) firstValid = x;
                lastValid = x;
                if (y < minGround) minGround = y;
            }
            if (firstValid < 0) return;

            // Bridge gaps/cracks between rotated sloped foundation slabs seamlessly.
            int prev = firstValid;
            for (int x = firstValid + 1; x <= lastValid; x++) {
                if (!hasGround[x]) continue;
                if (x - prev > 1) {
                    float y0 = groundY[prev], y1 = groundY[x];
                    float c0 = ceilingY[prev], c1 = ceilingY[x];
                    float invSpan = 1f / (x - prev);
                    for (int k = prev + 1; k < x; k++) {
                        float t = (k - prev) * invSpan;
                        groundY[k] = y0 + (y1 - y0) * t;
                        ceilingY[k] = c0 + (c1 - c0) * t;
                        hasGround[k] = true;
                    }
                }
                prev = x;
            }
            for (int x = 0; x < firstValid; x++) { groundY[x] = groundY[firstValid]; ceilingY[x] = ceilingY[firstValid]; }
            for (int x = lastValid + 1; x < cols; x++) { groundY[x] = groundY[lastValid]; ceilingY[x] = ceilingY[lastValid]; }

            // Slope-limited lower envelope (<= 48 deg) prevents isolated elevated overhangs from pulling earth upward.
            float maxStep = cell * 1.15f;
            for (int x = 1; x < cols; x++) groundY[x] = MathF.Min(groundY[x], groundY[x - 1] + maxStep);
            for (int x = cols - 2; x >= 0; x--) groundY[x] = MathF.Min(groundY[x], groundY[x + 1] + maxStep);

            // Light 4-pass horizontal smoothing (clamped below ceilingY) yields a silky continuous terrain contour.
            var smooth = new float[cols];
            for (int pass = 0; pass < 4; pass++) {
                smooth[0] = groundY[0];
                smooth[cols - 1] = groundY[cols - 1];
                for (int x = 1; x < cols - 1; x++) {
                    float avg = 0.25f * groundY[x - 1] + 0.50f * groundY[x] + 0.25f * groundY[x + 1];
                    smooth[x] = MathF.Min(avg, ceilingY[x]);
                }
                Array.Copy(smooth, groundY, cols);
            }

            float deepBottom = MathF.Min(minGround, grid.Bounds.Bottom) - 240f;
            float leftWingX = ox - 240f;
            float rightWingX = ox + cols * cell + 240f;

            void EmitBedQuad(ref int idx, float x0, float y0, float x1, float y1) {
                Vec2 a = new(x0, y0), b = new(x1, y1), c = new(x1, deepBottom), d = new(x0, deepBottom);
                Emit(ref idx, a, 99f, Vector2.Zero); Emit(ref idx, b, 99f, Vector2.Zero); Emit(ref idx, c, 99f, Vector2.Zero);
                Emit(ref idx, a, 99f, Vector2.Zero); Emit(ref idx, c, 99f, Vector2.Zero); Emit(ref idx, d, 99f, Vector2.Zero);
            }

            EmitBedQuad(ref count, leftWingX, groundY[0], ox + 0.5f * cell, groundY[0]);
            for (int x = 0; x < cols - 1; x++) {
                float x0 = ox + (x + 0.5f) * cell;
                EmitBedQuad(ref count, x0, groundY[x], x0 + cell, groundY[x + 1]);
            }
            EmitBedQuad(ref count, ox + (cols - 0.5f) * cell, groundY[cols - 1], rightWingX, groundY[cols - 1]);
        }

        private void EmitWallCap(ref int count, ReadOnlySpan<Vec2> points) {
            if (points.Length < 3) return;
            float bestWidth = float.PositiveInfinity;
            float bestMid = 0f;
            Vector2 bestAxis = Vector2.Zero;

            for (int i = 0; i < points.Length; i++) {
                Vec2 a = points[i], b = points[(i + 1) % points.Length];
                float ex = b.X - a.X, ey = b.Y - a.Y;
                float lenSq = ex * ex + ey * ey;
                if (lenSq < 1e-8f) continue;
                float invLen = 1f / MathF.Sqrt(lenSq);
                float nx = ey * invLen, ny = -ex * invLen;

                float minP = float.PositiveInfinity, maxP = float.NegativeInfinity;
                for (int j = 0; j < points.Length; j++) {
                    float proj = points[j].X * nx + points[j].Y * ny;
                    if (proj < minP) minP = proj;
                    if (proj > maxP) maxP = proj;
                }
                float span = maxP - minP;
                if (span < bestWidth) {
                    bestWidth = span;
                    bestMid = 0.5f * (minP + maxP);
                    bestAxis = new Vector2(nx, ny);
                }
            }

            const float ThinThreshold = 1.25f;
            bool isThin = bestWidth < ThinThreshold && bestAxis != Vector2.Zero;
            float thinHalf = isThin ? 0.5f * bestWidth : 99f;

            Vector2 DirFor(Vec2 p) {
                if (!isThin) return Vector2.Zero;
                float proj = p.X * bestAxis.X + p.Y * bestAxis.Y;
                return proj < bestMid ? -bestAxis : bestAxis;
            }

            Vector2 d0 = DirFor(points[0]);
            for (int j = 1; j < points.Length - 1; j++) {
                Emit(ref count, points[0], thinHalf, d0);
                Emit(ref count, points[j], thinHalf, DirFor(points[j]));
                Emit(ref count, points[j + 1], thinHalf, DirFor(points[j + 1]));
            }
        }

        private void EnsureStaging(int needed) {
            if (staging.Length < needed) staging = new VertexPositionTexture[Math.Max(needed, staging.Length * 2)];
        }

        private void Emit(ref int count, Vec2 p, float z, Vector2 attribute) =>
            staging[count++] = new VertexPositionTexture(new Vector3(p.X, p.Y, z), attribute);

        // Caps store half-thickness in Z. Only the edge stream has extrusion weights.
        internal void DrawShadowEdges() {
            if (staticShadowEnd > staticCaps) {
                device.SetVertexBuffer(staticBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, staticCaps, (staticShadowEnd - staticCaps) / 3);
            }
            if (dynShadowEnd > dynCaps) {
                device.SetVertexBuffer(dynamicBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, dynCaps, (dynShadowEnd - dynCaps) / 3);
            }
        }

        internal void DrawWallCaps() {
            if (staticBuffer != null && staticCaps > 0) {
                device.SetVertexBuffer(staticBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, 0, staticCaps / 3);
            }
            if (dynamicBuffer != null && dynCaps > 0) {
                device.SetVertexBuffer(dynamicBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, 0, dynCaps / 3);
            }
        }

        internal void DrawStructureWallCaps() {
            if (staticBuffer != null && staticWallCaps > 0) {
                device.SetVertexBuffer(staticBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, 0, staticWallCaps / 3);
            }
            if (dynamicBuffer != null && dynCaps > 0) {
                device.SetVertexBuffer(dynamicBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, 0, dynCaps / 3);
            }
        }

        internal void DrawBedrock() {
            if (staticBuffer != null && staticCaps > staticWallCaps) {
                device.SetVertexBuffer(staticBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, staticWallCaps, (staticCaps - staticWallCaps) / 3);
            }
        }

        internal void DrawRoomHulls() {
            if (staticBuffer != null && staticTotal > staticShadowEnd) {
                device.SetVertexBuffer(staticBuffer);
                device.DrawPrimitives(PrimitiveType.TriangleList, staticShadowEnd, (staticTotal - staticShadowEnd) / 3);
            }
        }

        public void Dispose() {
            staticBuffer?.Dispose(); staticBuffer = null;
            dynamicBuffer?.Dispose(); dynamicBuffer = null;
            staging = Array.Empty<VertexPositionTexture>();
            boundStatic = null;
            staticWallCaps = staticCaps = staticShadowEnd = staticTotal = dynCaps = dynShadowEnd = 0;
        }
    }
}
