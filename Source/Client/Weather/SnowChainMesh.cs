using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

/// <summary>
/// Static 56-byte vertex for the 1D-profile SDF snow chain envelope ribbon.
/// All segment & atlas descriptors are CONSTANT across all 4 vertices of each quad,
/// eliminating projective/affine diagonal artifacts on mitered slopes and domes.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SnowChainVertex : IVertexType
{
    public Vector2 Position;            // (x, -y) station-local metres (Y-DOWN display coordinates)
    public Vector4 SegOriginAndTangent; // (A.X, A.Y, T.X, T.Y) in station-local metres (Y-UP)
    public Vector4 SegRangeAndAtlas;    // (segArcLen, chunkNodeOrigin, invNodeStep, atlasPrimaryRowV)
    public Vector4 EaveParams;          // (left/right encoded eave distances, bed slope, foundation depth)

    public static readonly VertexDeclaration Declaration = new(
        new VertexElement(0, VertexElementFormat.Vector2, VertexElementUsage.Position, 0),
        new VertexElement(8, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 0),
        new VertexElement(24, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 1),
        new VertexElement(40, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 2));

    VertexDeclaration IVertexType.VertexDeclaration => Declaration;
}

/// <summary>
/// Static lightweight envelope ribbon mesh for an entire SnowTopology (~350-600 quads for a 1.7 km map).
/// Dynamically sizes each chain's envelope height from SnowField so deep wall drifts & shoveled mounds
/// up to MaximumDepth are never clipped, with zero per-frame vertex uploads during steady-state play.
/// </summary>
public sealed class SnowChainMesh : IDisposable
{
    public const float DefaultEnvelopeHeightMetres = 1.15f;
    public const float BottomSkirtMetres = 0.055f;
    public const float GroundSlabSkirtMetres = 0.50f;
    public const float FreeEaveOverhangMargin = 0.14f;
    private const float WallEncodeBase = 50000.0f;

    public readonly struct ChainDrawSpan
    {
        public readonly int ChainId;
        public readonly int IndexStart;
        public readonly int PrimitiveCount;
        public readonly WeatherRect Bounds;

        public ChainDrawSpan(int chainId, int indexStart, int primitiveCount, in WeatherRect bounds)
        {
            ChainId = chainId;
            IndexStart = indexStart;
            PrimitiveCount = primitiveCount;
            Bounds = bounds;
        }
    }

    private readonly GraphicsDevice device;
    private VertexBuffer vertexBuffer;
    private IndexBuffer indexBuffer;
    private SnowChainVertex[] cpuVertices = Array.Empty<SnowChainVertex>();
    private int[] cpuIndices = Array.Empty<int>();
    private ChainDrawSpan[] chainSpans = Array.Empty<ChainDrawSpan>();
    private float[] builtChainEnv = Array.Empty<float>();
    private SnowTopology topology;
    private int builtAtlasHeight;

    public int VertexCount => cpuVertices.Length;
    public int IndexCount => cpuIndices.Length;
    public int QuadCount => cpuVertices.Length / 4;
    public SnowChainVertex[] CpuVertices => cpuVertices;
    public int[] CpuIndices => cpuIndices;
    public ReadOnlySpan<ChainDrawSpan> ChainSpans => chainSpans;
    public VertexBuffer VertexBuffer => vertexBuffer;
    public IndexBuffer IndexBuffer => indexBuffer;

    public SnowChainMesh(GraphicsDevice device)
    {
        this.device = device; // Null allowed for offline DX11 harness
    }

    private int DrawSpanIndex(int chain)
    {
        int lo = 0, hi = chainSpans.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int current = chainSpans[mid].ChainId;
            if (current < chain) lo = mid + 1;
            else if (current > chain) hi = mid - 1;
            else return mid;
        }
        return -1;
    }

    internal bool DrawSpanOverlaps(int chain, in WeatherRect view)
    {
        int index = DrawSpanIndex(chain);
        return index >= 0 && chainSpans[index].Bounds.Overlaps(view);
    }

    internal bool TrySamplePackedProfile(SnowProfileAtlas atlas, SnowField field, int chain, float x,
        float frontLipRatio, out PackedSnowCover sample)
    {
        sample = default;
        if (field == null || atlas == null || !ReferenceEquals(topology, field.Topology) ||
            builtAtlasHeight != atlas.Height || !float.IsFinite(x)) return false;
        int index = DrawSpanIndex(chain);
        if (index < 0) return false;
        ref readonly ChainDrawSpan span = ref chainSpans[index];

        // Each emitted quad owns one actual shader mapping. At a shared
        // x use the right quad, or the last quad at the chain endpoint.
        int count = span.PrimitiveCount / 2;
        int lo = 0, hi = count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int idx = span.IndexStart + mid * 6;
            ref readonly SnowChainVertex left = ref cpuVertices[cpuIndices[idx]];
            float rightX = cpuVertices[cpuIndices[idx + 2]].Position.X;
            if (x < left.Position.X) { hi = mid - 1; continue; }
            if (x > rightX || (x == rightX && mid + 1 < count)) { lo = mid + 1; continue; }
            int row = (int)MathF.Floor(left.SegRangeAndAtlas.W * atlas.Height);
            if (!atlas.TryReadPackedRows(field, chain, row, out var heights, out var state)) return false;
            sample = PackedSnowCover.Sample(x, in left, heights, state, frontLipRatio);
            return true;
        }
        return false;
    }

    public void Build(SnowTopology newTopology, SnowProfileAtlas atlas, SnowField field = null)
    {
        if (newTopology == null || atlas == null)
        {
            topology = null;
            cpuVertices = Array.Empty<SnowChainVertex>();
            cpuIndices = Array.Empty<int>();
            chainSpans = Array.Empty<ChainDrawSpan>();
            builtChainEnv = Array.Empty<float>();
            ResetGpu();
            return;
        }

        bool needsRebuild = !ReferenceEquals(topology, newTopology) || builtAtlasHeight != atlas.Height ||
            (device != null && (vertexBuffer is not { IsDisposed: false } || indexBuffer is not { IsDisposed: false }));

        if (!needsRebuild && field != null && builtChainEnv.Length == newTopology.Chains.Length)
        {
            for (int c = 0; c < newTopology.Chains.Length; c++)
            {
                if (field.ChainMaxEnvelopeHeight(c) > builtChainEnv[c] + 0.02f)
                {
                    needsRebuild = true;
                    break;
                }
            }
        }
        if (!needsRebuild) return;

        topology = newTopology;
        builtAtlasHeight = atlas.Height;
        builtChainEnv = new float[topology.Chains.Length];

        var verts = new List<SnowChainVertex>(Math.Max(64, topology.Segments.Length * 4 + 64));
        var indices = new List<int>(Math.Max(96, topology.Segments.Length * 6 + 96));
        var spans = new List<ChainDrawSpan>(topology.Chains.Length);

        float invAtlasH = 1f / Math.Max(SnowProfileAtlas.RowsPerChunk, atlas.Height);
        var splitScratch = new List<SubSeg>(32);

        for (int c = 0; c < topology.Chains.Length; c++)
        {
            ref readonly SnowChain ch = ref topology.Chains[c];
            float envH = field != null
                ? Math.Clamp(field.ChainMaxEnvelopeHeight(c) + 0.16f, DefaultEnvelopeHeightMetres, SnowField.MaxWireDepth + 0.30f)
                : DefaultEnvelopeHeightMetres;
            builtChainEnv[c] = envH;

            if (ch.SegmentCount <= 0 || ch.NodeCount < 2) continue;

            splitScratch.Clear();
            BuildChunkSplitSegments(in ch, atlas, invAtlasH, field?.Grid, splitScratch);
            if (splitScratch.Count == 0) continue;

            int spanIndexStart = indices.Count;
            int m = splitScratch.Count;

            var vBot = new Vec2[m + 1];
            var vTop = new Vec2[m + 1];
            var vSlope = new float[m + 1];
            var vSlab = new float[m + 1];

            // Compute C1-continuous vertex-averaged seam slopes and smooth slab depth at shared vertices.
            for (int v = 0; v <= m; v++)
            {
                Vec2 pt;
                float secant;
                if (v == 0)
                {
                    SubSeg first = splitScratch[0];
                    float s0 = first.T.Y / MathF.Max(0.002f, first.T.X);
                    vSlope[0] = s0;
                    secant = 1f / MathF.Max(0.55f, first.T.X);
                    pt = first.LeftIsFreeEave ? first.A - first.T * FreeEaveOverhangMargin : first.A;
                }
                else if (v == m)
                {
                    SubSeg last = splitScratch[m - 1];
                    float sLast = last.T.Y / MathF.Max(0.002f, last.T.X);
                    vSlope[m] = sLast;
                    secant = 1f / MathF.Max(0.55f, last.T.X);
                    pt = last.RightIsFreeEave ? last.B + last.T * FreeEaveOverhangMargin : last.B;
                }
                else
                {
                    SubSeg prev = splitScratch[v - 1];
                    SubSeg next = splitScratch[v];
                    pt = next.A;
                    float sPrev = prev.T.Y / MathF.Max(0.002f, prev.T.X);
                    float sNext = next.T.Y / MathF.Max(0.002f, next.T.X);
                    vSlope[v] = 0.5f * (sPrev + sNext);
                    secant = 1f / MathF.Max(0.55f, MathF.Min(prev.T.X, next.T.X));
                }

                // Bound the quad by the deeper side. Slab ownership stays constant per
                // physical section, so an excluded neighbour cannot taper a whole floor.
                float slabDepth = v == 0
                    ? splitScratch[0].GroundSlabDepth
                    : v == m
                        ? splitScratch[m - 1].GroundSlabDepth
                        : MathF.Max(splitScratch[v - 1].GroundSlabDepth, splitScratch[v].GroundSlabDepth);
                vSlab[v] = slabDepth;
                float slabDown = MathF.Max(BottomSkirtMetres, slabDepth);

                vBot[v] = new Vec2(pt.X, pt.Y - slabDown * secant);
                vTop[v] = new Vec2(pt.X, pt.Y + envH * secant);
            }

            float maxChainSlab = BottomSkirtMetres;
            for (int s = 0; s < m; s++)
            {
                SubSeg cur = splitScratch[s];
                maxChainSlab = MathF.Max(maxChainSlab, MathF.Max(vSlab[s], vSlab[s + 1]));
                Vec2 botL = vBot[s];
                Vec2 topL = vTop[s];
                Vec2 botR = vBot[s + 1];
                Vec2 topR = vTop[s + 1];

                var segOT = new Vector4(cur.A.X, cur.A.Y, cur.T.X, cur.T.Y);
                var segRA = new Vector4(cur.ArcLen, cur.ChunkNodeOrigin, cur.InvNodeStep, cur.AtlasRowV);
                var eaveL = new Vector4(cur.ArcDistLeft, cur.ArcDistRight, vSlope[s], cur.GroundSlabDepth);
                var eaveR = new Vector4(cur.ArcDistLeft, cur.ArcDistRight, vSlope[s + 1], cur.GroundSlabDepth);

                int vBase = verts.Count;
                verts.Add(new SnowChainVertex { Position = new Vector2(botL.X, -botL.Y), SegOriginAndTangent = segOT, SegRangeAndAtlas = segRA, EaveParams = eaveL });
                verts.Add(new SnowChainVertex { Position = new Vector2(topL.X, -topL.Y), SegOriginAndTangent = segOT, SegRangeAndAtlas = segRA, EaveParams = eaveL });
                verts.Add(new SnowChainVertex { Position = new Vector2(botR.X, -botR.Y), SegOriginAndTangent = segOT, SegRangeAndAtlas = segRA, EaveParams = eaveR });
                verts.Add(new SnowChainVertex { Position = new Vector2(topR.X, -topR.Y), SegOriginAndTangent = segOT, SegRangeAndAtlas = segRA, EaveParams = eaveR });

                indices.Add(vBase + 0);
                indices.Add(vBase + 1);
                indices.Add(vBase + 2);
                indices.Add(vBase + 2);
                indices.Add(vBase + 1);
                indices.Add(vBase + 3);
            }

            int primCount = (indices.Count - spanIndexStart) / 3;
            var paddedBounds = new WeatherRect(
                ch.Bounds.Left - FreeEaveOverhangMargin - 0.15f,
                ch.Bounds.Bottom - maxChainSlab * 2.4f - 0.1f,
                ch.Bounds.Right + FreeEaveOverhangMargin + 0.15f,
                ch.Bounds.Top + envH * 2.4f + 0.1f);
            spans.Add(new ChainDrawSpan(c, spanIndexStart, primCount, in paddedBounds));
        }

        cpuVertices = verts.ToArray();
        cpuIndices = indices.ToArray();
        chainSpans = spans.ToArray();
        UploadGpu();
    }

    private struct SubSeg
    {
        public Vec2 A, B, T;
        public float ArcLen, ChunkNodeOrigin, InvNodeStep, AtlasRowV;
        public float ArcDistLeft, ArcDistRight;
        public float GroundSlabDepth;
        public bool LeftIsFreeEave, RightIsFreeEave;
    }

    private static bool IsGroundFoundationSlab(WeatherGrid grid, in SnowChainSegment seg, Vec2 a, Vec2 b)
    {
        // A scoured foundation remains covered. Only the map's concrete deck
        // has this skin. Terrain, other props and arbitrary dry floors do not.
        if (grid == null || grid.Width <= 0 || !grid.Geometry.IsSnowFoundation(seg.Shape)) return false;
        const SnowNodeFlags NonGround = SnowNodeFlags.Platform | SnowNodeFlags.Stairs | SnowNodeFlags.Gate |
            SnowNodeFlags.IndoorReceiver;
        if ((seg.Flags & NonGround) != 0) return false;
        // A welded profile may cross a tiny rotated butt joint. Keep the
        // foundation only when a physical floor actually backs that joint.
        if ((seg.Flags & SnowNodeFlags.Bridge) != 0)
        {
            if (seg.LengthX > SnowTopology.NodeSpacing) return false;
            Vec2 mid = (a + b) * .5f;
            if (grid.Geometry.SnowSegmentClear(mid + new Vec2(0, .03f), mid - new Vec2(0, .18f))) return false;
        }
        ReadOnlySpan<WeatherRect> rooms = grid.OpticalRooms;
        float ox = grid.Origin.X, invCell = 1f / grid.Cell;
        // Verify at 3 interior sample points that this sub-segment is the lowest outdoor ground slab
        // (never a roof above a room, never an elevated overpass/balcony, never an indoor room floor).
        for (int k = 1; k <= 3; k++)
        {
            float t = k * 0.25f;
            float sx = a.X + (b.X - a.X) * t;
            float sy = a.Y + (b.Y - a.Y) * t;
            for (int r = 0; r < rooms.Length; r++)
            {
                ref readonly WeatherRect rm = ref rooms[r];
                if (sx >= rm.Left - 0.05f && sx <= rm.Right + 0.05f)
                {
                    if ((sy + 0.18f >= rm.Bottom && sy + 0.18f <= rm.Top) ||
                        (sy - 0.35f >= rm.Bottom && sy - 0.35f <= rm.Top) ||
                        (sy - 0.90f >= rm.Bottom && sy - 0.90f <= rm.Top))
                        return false;
                }
            }
            int col = Math.Clamp((int)MathF.Floor((sx - ox) * invCell), 0, grid.Width - 1);
            int start = grid.ColumnStart(col), end = grid.ColumnStart(col + 1);
            if (start >= end) return false;
            float lowestTopY = grid.SurfaceY(grid.ColumnSlot(start));
            if (!float.IsFinite(lowestTopY) || MathF.Abs(sy - lowestTopY) > 0.28f)
                return false;
        }
        return true;
    }

    private void BuildChunkSplitSegments(in SnowChain ch, SnowProfileAtlas atlas, float invAtlasH, WeatherGrid grid, List<SubSeg> output)
    {
        int chunkBase = atlas.ChainChunkStart(ch.Id);
        int chunkTotal = atlas.ChainChunkCount(ch.Id);
        ReadOnlySpan<SnowAtlasChunk> allChunks = atlas.Chunks;

        bool leftFree = ch.LeftEnd == SnowEndKind.FreeEave;
        bool rightFree = ch.RightEnd == SnowEndKind.FreeEave;
        float totalArc = ch.ArcLength;

        int segCount = ch.SegmentCount;
        int runningNodes = 0;
        float runningArc = 0f;

        for (int s = 0; s < segCount; s++)
        {
            SnowChainSegment seg = topology.Segments[ch.SegmentStart + s];
            float spanX = seg.B.X - seg.A.X;
            if (spanX <= 0.0005f) continue;

            int segNodes = SnowTopology.SegmentColumns(spanX, segCount);
            float segArc = seg.ArcLength;
            Vec2 tVec = new(seg.Normal.Y, -seg.Normal.X);

            int segNodeStart = runningNodes;
            int segNodeEnd = segNodeStart + segNodes;
            float invStep = segNodes / MathF.Max(1e-5f, segArc);

            int cursorNode = segNodeStart;
            while (cursorNode < segNodeEnd)
            {
                int chunkIdx = Math.Min(chunkTotal - 1, cursorNode / SnowProfileAtlas.MaxNodesPerRow);
                SnowAtlasChunk chunk = allChunks[chunkBase + chunkIdx];
                int chunkEndNode = chunk.NodeOffset + chunk.NodeCount;
                int subEndNode = Math.Min(segNodeEnd, chunkEndNode);
                if (subEndNode <= cursorNode) break;

                float f0 = (cursorNode - segNodeStart) / (float)segNodes;
                float f1 = (subEndNode - segNodeStart) / (float)segNodes;
                Vec2 subA = seg.A + (seg.B - seg.A) * f0;
                Vec2 subB = seg.A + (seg.B - seg.A) * f1;
                float subArc = segArc * (f1 - f0);
                float arcAtSubA = runningArc + segArc * f0;
                float arcAtSubB = runningArc + segArc * f1;

                float chunkNodeOrigin = (cursorNode - chunk.NodeOffset) - 0.5f;
                // Paired 2-row atlas: primary row is (chunk.RowIndex * 2), secondary row is primary + AtlasInfo.y
                float rowV = (chunk.RowIndex * SnowProfileAtlas.RowsPerChunk + 0.5f) * invAtlasH;

                output.Add(new SubSeg
                {
                    A = subA,
                    B = subB,
                    T = tVec,
                    ArcLen = subArc,
                    ChunkNodeOrigin = chunkNodeOrigin,
                    InvNodeStep = invStep,
                    AtlasRowV = rowV,
                    ArcDistLeft = leftFree ? arcAtSubA : (WallEncodeBase + arcAtSubA),
                    ArcDistRight = rightFree ? MathF.Max(0f, totalArc - arcAtSubB) : (WallEncodeBase + MathF.Max(0f, totalArc - arcAtSubB)),
                    GroundSlabDepth = IsGroundFoundationSlab(grid, in seg, subA, subB) ? GroundSlabSkirtMetres : 0f,
                    LeftIsFreeEave = leftFree && s == 0 && cursorNode == segNodeStart,
                    RightIsFreeEave = rightFree && s == segCount - 1 && subEndNode == segNodeEnd
                });

                cursorNode = subEndNode;
            }

            runningNodes = segNodeEnd;
            runningArc += segArc;
        }
    }

    public void ResetGpu()
    {
        vertexBuffer?.Dispose();
        vertexBuffer = null;
        indexBuffer?.Dispose();
        indexBuffer = null;
    }

    private void UploadGpu()
    {
        if (device == null || cpuVertices.Length == 0 || cpuIndices.Length == 0)
        {
            ResetGpu();
            return;
        }
        ResetGpu();
        vertexBuffer = new VertexBuffer(device, SnowChainVertex.Declaration, cpuVertices.Length, BufferUsage.WriteOnly);
        vertexBuffer.SetData(cpuVertices);

        if (cpuVertices.Length <= ushort.MaxValue)
        {
            var idx16 = new ushort[cpuIndices.Length];
            for (int i = 0; i < cpuIndices.Length; i++) idx16[i] = (ushort)cpuIndices[i];
            indexBuffer = new IndexBuffer(device, IndexElementSize.SixteenBits, idx16.Length, BufferUsage.WriteOnly);
            indexBuffer.SetData(idx16);
        }
        else
        {
            indexBuffer = new IndexBuffer(device, IndexElementSize.ThirtyTwoBits, cpuIndices.Length, BufferUsage.WriteOnly);
            indexBuffer.SetData(cpuIndices);
        }
    }

    public int DrawVisible(in WeatherRect view)
    {
        if (device == null || vertexBuffer == null || indexBuffer == null || chainSpans.Length == 0) return 0;
        device.SetVertexBuffer(vertexBuffer);
        device.Indices = indexBuffer;

        int drawCalls = 0;
        int batchStart = -1;
        int batchPrims = 0;

        for (int i = 0; i < chainSpans.Length; i++)
        {
            ref readonly ChainDrawSpan sp = ref chainSpans[i];
            if (!sp.Bounds.Overlaps(view))
            {
                if (batchPrims > 0)
                {
                    device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, batchStart, batchPrims);
                    drawCalls++;
                    batchStart = -1;
                    batchPrims = 0;
                }
                continue;
            }

            if (batchPrims == 0)
            {
                batchStart = sp.IndexStart;
                batchPrims = sp.PrimitiveCount;
            }
            else if (sp.IndexStart == batchStart + batchPrims * 3)
            {
                batchPrims += sp.PrimitiveCount;
            }
            else
            {
                device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, batchStart, batchPrims);
                drawCalls++;
                batchStart = sp.IndexStart;
                batchPrims = sp.PrimitiveCount;
            }
        }

        if (batchPrims > 0)
        {
            device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, batchStart, batchPrims);
            drawCalls++;
        }

        return drawCalls;
    }

    public void Dispose() => ResetGpu();
}
