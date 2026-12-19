using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Graphics.PackedVector;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

/// <summary>
/// Row-pair slice descriptor inside the 2048 x (2 * Chunks) HalfVector4 1D snow profile atlas.
/// Each chunk occupies TWO consecutive rows:
///   - Row (2 * RowIndex)     : (hBack, hTread, compaction, stain) [4-tap limited Hermite for heights]
///   - Row (2 * RowIndex + 1) : (crust, frontMask, skyExposure, meltFilm) [2-tap linear lookup]
/// Both rows have 3 padding texels on each end (clamped at chain ends, neighbor-copied across >81.9m chunk seams).
/// </summary>
public readonly struct SnowAtlasChunk
{
    public readonly int ChainId;
    public readonly int RowIndex;
    public readonly int NodeOffset;
    public readonly int NodeCount;

    public SnowAtlasChunk(int chainId, int rowIndex, int nodeOffset, int nodeCount)
    {
        ChainId = chainId;
        RowIndex = rowIndex;
        NodeOffset = nodeOffset;
        NodeCount = nodeCount;
    }
}

/// <summary>
/// GPU-resident 2048 x (2 * Chunks) SurfaceFormat.HalfVector4 profile atlas synced directly from SnowField
/// with O(dirty chains) row-pair uploads and zero per-frame allocations.
/// </summary>
public sealed class SnowProfileAtlas : IDisposable
{
    public const int AtlasWidth = SnowTopology.AtlasWidth;
    public const int PadTexels = SnowTopology.AtlasPadTexels;
    public const int MaxNodesPerRow = SnowTopology.MaxNodesPerAtlasChunk;
    public const int RowsPerChunk = 2;

    private readonly GraphicsDevice device;
    private Texture2D texture;
    private SnowTopology topology;
    private SnowField boundField;

    private SnowAtlasChunk[] chunks = Array.Empty<SnowAtlasChunk>();
    private int[] chainChunkStart = Array.Empty<int>();
    private int[] chainChunkCount = Array.Empty<int>();
    private ulong[] chunkStamp = Array.Empty<ulong>();

    private HalfVector4[] cpuAtlas = Array.Empty<HalfVector4>();
    private bool fullDirty = true;

    public Texture2D Texture => texture;
    public int Width => AtlasWidth;
    public int Height { get; private set; } = RowsPerChunk;
    public SnowTopology Topology => topology;
    public ReadOnlySpan<SnowAtlasChunk> Chunks => chunks;
    public HalfVector4[] CpuAtlasData => cpuAtlas;
    public long UploadedRows { get; private set; }
    public long UploadedBytes { get; private set; }
    public long PackedColumns { get; private set; }

    public SnowProfileAtlas(GraphicsDevice device)
    {
        this.device = device; // Null allowed for offline DX11 verification harness
    }

    public int ChainChunkStart(int chainId) => chainChunkStart[chainId];
    public int ChainChunkCount(int chainId) => chainChunkCount[chainId];

    // Both rows are the CPU mirror of the exact point-sampled GPU texture.
    // An off-screen dirty chunk may still contain older display-height bytes.
    internal bool TryReadPackedRows(SnowField field, int chain, int primaryRow,
        out ReadOnlySpan<HalfVector4> heights, out ReadOnlySpan<HalfVector4> state)
    {
        heights = default;
        state = default;
        int chunk = primaryRow / RowsPerChunk;
        if (field == null || fullDirty || !ReferenceEquals(boundField, field) || primaryRow < 0 || primaryRow % RowsPerChunk != 0 ||
            (uint)chunk >= (uint)chunks.Length || chunks[chunk].ChainId != chain ||
            chunkStamp[chunk] != field.ChainStamp(chain)) return false;
        int offset = primaryRow * AtlasWidth;
        heights = cpuAtlas.AsSpan(offset, AtlasWidth);
        state = cpuAtlas.AsSpan(offset + AtlasWidth, AtlasWidth);
        return true;
    }

    public void Bind(SnowTopology newTopology)
    {
        if (ReferenceEquals(topology, newTopology) && !IsTextureLost()) return;
        topology = newTopology;
        boundField = null;
        RebuildLayout();
    }

    public void ResetGpu()
    {
        texture?.Dispose();
        texture = null;
        fullDirty = true;
    }

    private bool IsTextureLost() => device != null && (texture == null || texture.IsDisposed);

    private void RebuildLayout()
    {
        if (topology == null || topology.Chains.Length == 0)
        {
            chunks = Array.Empty<SnowAtlasChunk>();
            chainChunkStart = Array.Empty<int>();
            chainChunkCount = Array.Empty<int>();
            chunkStamp = Array.Empty<ulong>();
            Height = RowsPerChunk;
            cpuAtlas = new HalfVector4[AtlasWidth * Height];
            EnsureTexture(Height);
            fullDirty = true;
            return;
        }

        int chainCount = topology.Chains.Length;
        chainChunkStart = new int[chainCount];
        chainChunkCount = new int[chainCount];

        int totalChunks = 0;
        for (int c = 0; c < chainCount; c++)
        {
            ref readonly SnowChain ch = ref topology.Chains[c];
            int count = Math.Max(1, (ch.NodeCount + MaxNodesPerRow - 1) / MaxNodesPerRow);
            chainChunkStart[c] = totalChunks;
            chainChunkCount[c] = count;
            totalChunks += count;
        }

        chunks = new SnowAtlasChunk[totalChunks];
        int chunkRow = 0;
        for (int c = 0; c < chainCount; c++)
        {
            ref readonly SnowChain ch = ref topology.Chains[c];
            int offset = 0;
            while (offset < ch.NodeCount)
            {
                int len = Math.Min(MaxNodesPerRow, ch.NodeCount - offset);
                chunks[chunkRow] = new SnowAtlasChunk(c, chunkRow, offset, len);
                chunkRow++;
                offset += len;
            }
        }

        Height = Math.Max(RowsPerChunk, totalChunks * RowsPerChunk);
        cpuAtlas = new HalfVector4[AtlasWidth * Height];
        chunkStamp = new ulong[totalChunks];
        EnsureTexture(Height);
        fullDirty = true;
    }

    private void EnsureTexture(int rows)
    {
        if (device == null) return;
        if (texture != null && !texture.IsDisposed && texture.Width == AtlasWidth && texture.Height == rows)
            return;
        texture?.Dispose();
        texture = new Texture2D(device, AtlasWidth, rows, false, SurfaceFormat.HalfVector4);
        fullDirty = true;
    }

    /// <summary>
    /// Direct 1:1 O(dirty chains) sync from SnowField into the paired 2048 x (2 * Chunks) HalfVector4 atlas.
    /// </summary>
    public void SyncFromField(SnowField field, WeatherRect? view = null) => SyncFromField(field, view, null);

    internal void SyncFromField(SnowField field, WeatherRect? view, SnowChainMesh drawMesh)
    {
        if (topology == null || topology.Chains.Length == 0 || field == null || !ReferenceEquals(field.Topology, topology))
            return;
        EnsureTexture(Height);

        if (!ReferenceEquals(boundField, field))
        {
            boundField = field;
            fullDirty = true;
        }

        for (int ci = 0; ci < chunks.Length; ci++)
        {
            ref readonly var chunk = ref chunks[ci];
            int c = chunk.ChainId;
            ulong stamp = field.ChainStamp(c), seen = chunkStamp[ci];
            if (!fullDirty && seen == stamp) continue;
            ref readonly var ch = ref topology.Chains[c];
            if (ch.NodeCount <= 0 || chunk.NodeCount <= 0) { chunkStamp[ci] = stamp; continue; }
            int first = ch.NodeStart + chunk.NodeOffset, end = Math.Min(ch.NodeStart + ch.NodeCount - 1, first + chunk.NodeCount - 1);
            if (!fullDirty && view is { } v)
            {
                if (topology.Nodes[end].RightX < v.Left - 1f || topology.Nodes[first].LeftX > v.Right + 1f) continue;
                // Use the very envelope that will submit the color and mask
                // quads. A bare-height vertical cull is not their coverage.
                if (drawMesh != null ? !drawMesh.DrawSpanOverlaps(c, in v) :
                    ch.Bounds.Bottom > v.Top + 1f || ch.Bounds.Top + field.ChainMaxEnvelopeHeight(c) < v.Bottom - 1f) continue;
            }
            int startNode = ch.NodeStart, endNode = startNode + ch.NodeCount - 1;
            int baseNode = first - PadTexels, cols = chunk.NodeCount + 2 * PadTexels;
            int row = ci * RowsPerChunk, pBase = row * AtlasWidth, sBase = pBase + AtlasWidth;
            const int size = SnowField.ProfileBlockSize;
            // Merge adjacent changed blocks. Both chunks inspect the same three seam neighbors.
            int x = 0;
            while (x < cols)
            {
                int lo = x, block = Math.Clamp(baseNode+x,startNode,endNode) / size;
                bool dirty = fullDirty || field.ProfileBlockStamp(c,block) > seen;
                do
                {
                    x = Math.Min(cols, (block+1)*size > endNode ? cols : (block+1)*size-baseNode);
                    block++;
                } while (x < cols && (fullDirty || field.ProfileBlockStamp(c,block) > seen) == dirty);
                if (!dirty) continue;
                for (int j=lo; j<x; j++)
                    PackNode(field, Math.Clamp(baseNode+j,startNode,endNode), out cpuAtlas[pBase+j], out cpuAtlas[sBase+j]);
                PackedColumns += x-lo;
                if (!fullDirty && texture != null)
                {
                    texture.SetData(0,new Rectangle(lo,row,x-lo,1),cpuAtlas,pBase+lo,x-lo);
                    texture.SetData(0,new Rectangle(lo,row+1,x-lo,1),cpuAtlas,sBase+lo,x-lo);
                    UploadedRows += 2; UploadedBytes += (x-lo)*16L;
                }
            }
            chunkStamp[ci] = stamp;
        }
        if (fullDirty && texture != null) { texture.SetData(cpuAtlas); UploadedRows += Height; UploadedBytes += cpuAtlas.Length*8L; }
        fullDirty = false;
    }

    private void PackNode(SnowField field, int idx, out HalfVector4 primary, out HalfVector4 secondary)
    {
        // Pack VERTICAL snow height above groundY (matching ChainCoverPS hPerp = wp.y - groundYAtX).
        // Prevents steep micro-seam weld nodes (small NormalY) from slicing vertical V-cracks through drifts.
        ref readonly SnowTopologyNode nd = ref topology.Nodes[idx];
        float invNy = nd.InvNormalY;
        // An opening leaf releases a column over several ticks. The
        // remaining material stays visible until flight owns the mass.
        // These are the shader's geometry channels, not a cosmetic preview:
        // both back pass and front-lip clipping must enclose the collision tread.
        float tread = field.GeometryTread(idx);
        float hb = field.GeometryBack(idx) * invNy;
        float ht = tread * invNy;
        // A remote unconfirmed stamp may still make loose snow look pressed (or
        // a fresh deposit looser) without carving the floor out from under a peer.
        float preview = (tread - field.DisplayHeight(idx, true)) / MathF.Max(.04f, tread);
        float comp = Math.Clamp(field.Strata(idx, true).Packing + .35f * Math.Clamp(preview, -1f, 1f), 0f, 1f);
        float stain = field.Stain[idx];
        primary = new HalfVector4(hb, ht, comp, stain);

        float crust = field.Crust[idx];
        float frontMask = field.FrontMask[idx];
        float sky = nd.SkyExposure;
        secondary = new HalfVector4(crust, frontMask, sky, field.MeltFilm[idx]);
    }

    public void Dispose()
    {
        ResetGpu();
    }
}
