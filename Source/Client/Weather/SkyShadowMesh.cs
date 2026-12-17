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
        private int staticCaps, staticShadowEnd, staticTotal;

        // Tiny dynamic buffer strictly for O(D) moving door/hatch leaves (0 scan of static walls!)
        private DynamicVertexBuffer dynamicBuffer;
        private VertexPositionTexture[] staging = Array.Empty<VertexPositionTexture>();
        private int dynCaps, dynShadowEnd;

        private WeatherGeometry boundStatic;
        internal float Reach { get; private set; }
        internal long GpuBytes =>
            (staticBuffer != null ? (long)staticBuffer.VertexCount * VertexPositionTexture.VertexDeclaration.VertexStride : 0) +
            (dynamicBuffer != null ? (long)dynamicBuffer.VertexCount * VertexPositionTexture.VertexDeclaration.VertexStride : 0);

        internal SkyShadowMesh(GraphicsDevice device) { this.device = device; }

        internal void Upload(WeatherGrid grid) {
            WeatherGeometry geometry = grid.LightGeometry;
            bool rebuildStatic = !ReferenceEquals(boundStatic, geometry) || staticBuffer == null || staticBuffer.IsDisposed;
            if (rebuildStatic) {
                UploadStatic(grid);
                boundStatic = geometry;
            }
            UploadDynamicGates(geometry);
        }

        private void UploadStatic(WeatherGrid grid) {
            WeatherGeometry geometry = grid.LightGeometry;
            WeatherRect bounds = grid.Bounds;
            ReadOnlySpan<WeatherRect> rooms = grid.SnowHulls;
            int needed = checked(rooms.Length * 6);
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
                // A pressure hull can describe a strip of outdoor air or an open porch
                // underneath an elevated building. Classify with resting architecture
                // (all doors closed), independent of live door state.
                int open = 0;
                for (int k = 0; k < 7; k++) {
                    float x = MathHelper.Lerp(room.Left, room.Right, (k + .5f) / 7f);
                    var p = new Vec2(x, room.Top - .08f);
                    if (geometry.SegmentClear(p, new Vec2(x, bounds.Top), includeGates: false)) open++;
                }
                if (open >= 5) continue;
                bool hasInterior = false, hasOpenCell = false;
                for (int ky = 0; ky < 3 && !hasInterior; ky++) {
                    float y = MathHelper.Lerp(room.Bottom, room.Top, (ky + .5f) / 3f);
                    for (int kx = 0; kx < 5 && !hasInterior; kx++) {
                        float x = MathHelper.Lerp(room.Left, room.Right, (kx + .5f) / 5f);
                        int at = grid.Index(x, y);
                        if (at < 0 || grid.IsSolid(at)) continue;
                        hasOpenCell = true;
                        if (grid.IsInterior(at)) hasInterior = true;
                    }
                }
                if (hasOpenCell && !hasInterior) continue;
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
            staticCaps = staticShadowEnd = staticTotal = dynCaps = dynShadowEnd = 0;
        }
    }
}
