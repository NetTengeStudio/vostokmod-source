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
    public Vector4 EaveParams;          // (arcDistToLeftEave, arcDistToRightEave, leftIsFreeEave, rightIsFreeEave)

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
            BuildChunkSplitSegments(in ch, atlas, invAtlasH, splitScratch);
            if (splitScratch.Count == 0) continue;

            int spanIndexStart = indices.Count;
            int m = splitScratch.Count;

            var vBot = new Vec2[m + 1];
            var vTop = new Vec2[m + 1];
            var vSlope = new float[m + 1];

            // Compute C1-continuous vertex-averaged seam slopes and STRICTLY VERTICAL interior column seams.
            // Because snow.fx evaluates a vertical heightfield Y(x) = groundY(x) + H(x), keeping every interior
            // joint on the exact vertical line X = pt.X guarantees bit-identical evaluation on both sides of
            // every flat-deck -> snowdrift / roof-ridge joint (ZERO diagonal cracks, ZERO /\ | /\ clamping spikes!).
            for (int v = 0; v <= m; v++)
            {
                Vec2 pt;
                float secant;
                if (v == 0)
                {
                    SubSeg first = splitScratch[0];
                    float s0 = first.T.Y / MathF.Max(0.002f, first.T.X);
                    vSlope[0] = s0;
                    secant = 1f / MathF.Max(0.42f, first.T.X);
                    pt = first.LeftIsFreeEave ? first.A - first.T * FreeEaveOverhangMargin : first.A;
                }
                else if (v == m)
                {
                    SubSeg last = splitScratch[m - 1];
                    float sLast = last.T.Y / MathF.Max(0.002f, last.T.X);
                    vSlope[m] = sLast;
                    secant = 1f / MathF.Max(0.42f, last.T.X);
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
                    secant = 1f / MathF.Max(0.42f, MathF.Min(prev.T.X, next.T.X));
                }

                vBot[v] = new Vec2(pt.X, pt.Y - BottomSkirtMetres * secant);
                vTop[v] = new Vec2(pt.X, pt.Y + envH * secant);
            }

            for (int s = 0; s < m; s++)
            {
                SubSeg cur = splitScratch[s];
                Vec2 botL = vBot[s];
                Vec2 topL = vTop[s];
                Vec2 botR = vBot[s + 1];
                Vec2 topR = vTop[s + 1];

                var segOT = new Vector4(cur.A.X, cur.A.Y, cur.T.X, cur.T.Y);
                var segRA = new Vector4(cur.ArcLen, cur.ChunkNodeOrigin, cur.InvNodeStep, cur.AtlasRowV);
                // EaveParams:
                //   x = left distance (or WallEncodeBase + wallDist if Wall end)
                //   y = right distance (or WallEncodeBase + wallDist if Wall end)
                //   z = vertex-averaged smooth ground slope (interpolated smoothly across quad -> C1 joints!)
                //   w = reserved (0)
                var eaveL = new Vector4(cur.ArcDistLeft, cur.ArcDistRight, vSlope[s], 0f);
                var eaveR = new Vector4(cur.ArcDistLeft, cur.ArcDistRight, vSlope[s + 1], 0f);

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
                ch.Bounds.Bottom - BottomSkirtMetres * 2.4f - 0.1f,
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
        public bool LeftIsFreeEave, RightIsFreeEave;
    }

    private void BuildChunkSplitSegments(in SnowChain ch, SnowProfileAtlas atlas, float invAtlasH, List<SubSeg> output)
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

            int minSteps = segCount == 1 ? 2 : 1;
            int segNodes = Math.Max(minSteps, (int)MathF.Round(spanX / SnowTopology.NodeSpacing));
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
