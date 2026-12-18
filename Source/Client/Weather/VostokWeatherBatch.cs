using System;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Weather;

// One resident IB and one streamed VB. The vertex shader expands a point
// and its same-image shutter vector, so a scaled bloom mask reuses the draw
// without resampling the simulation or uploading a second set of vertices.
internal sealed class VostokWeatherBatch : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex : IVertexType
    {
        internal Vector4 Motion;
        internal float Diameter;
        internal Color Sample;
        internal static readonly VertexDeclaration Declaration = new(
            new VertexElement(0, VertexElementFormat.Vector4, VertexElementUsage.Position, 0),
            new VertexElement(16, VertexElementFormat.Single, VertexElementUsage.TextureCoordinate, 0),
            new VertexElement(20, VertexElementFormat.Color, VertexElementUsage.Color, 0));
        VertexDeclaration IVertexType.VertexDeclaration => Declaration;
    }

    private readonly GraphicsDevice device;
    private readonly Vertex[] vertices;
    private readonly int[] indices;
    private readonly int[] bucketStart = new int[7];
    private readonly DynamicVertexBuffer stream;
    private readonly IndexBuffer elements;
    private bool dirty;
    internal int Count { get; private set; }
    internal long UploadedBytes { get; private set; }
    internal long DrawCalls { get; private set; }

    internal VostokWeatherBatch(GraphicsDevice device, int capacity)
    {
        this.device = device;
        vertices = new Vertex[checked(capacity * 4)];
        indices = new int[checked(capacity * 6)];
        for (int i = 0; i < capacity; i++)
        {
            int v = 4 * i, index = 6 * i;
            indices[index] = v; indices[index + 1] = v + 1; indices[index + 2] = v + 2;
            indices[index + 3] = v + 2; indices[index + 4] = v + 1; indices[index + 5] = v + 3;
        }
        try
        {
            stream = new DynamicVertexBuffer(device, Vertex.Declaration, vertices.Length, BufferUsage.WriteOnly);
            elements = new IndexBuffer(device, IndexElementSize.ThirtyTwoBits, indices.Length, BufferUsage.WriteOnly);
            elements.SetData(indices);
            device.DeviceResetting += Reset;
        }
        catch { Dispose(); throw; }
    }

    private void Reset(object sender, EventArgs args) { dirty = true; Count = 0; Array.Clear(bucketStart); }
    internal void BeginFrame() { Count = 0; Array.Clear(bucketStart); }

    // Alpha blending requires far/open/mist/wheel/near order. Counting
    // scatter is stable, allocation-free and linear regardless of population.
    private static int Depth(byte layer) => layer switch { 1 => 0, 0 => 1, 2 => 2, 4 => 3, 5 or 6 => 4, _ => 5 };

    internal void Upload(ReadOnlySpan<SnowParticle> particles)
    {
        Count = 0;
        Array.Clear(bucketStart);
        if (particles.IsEmpty) return;
        if (particles.Length > vertices.Length / 4) throw new ArgumentOutOfRangeException(nameof(particles));
        if (dirty)
        {
            elements.SetData(indices);
            dirty = false;
        }
        Span<int> offsets = stackalloc int[6];
        offsets.Clear();
        foreach (ref readonly SnowParticle p in particles) offsets[Depth(p.Layer)]++;
        int next = 0;
        int particleOffset = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            int length = offsets[i];
            bucketStart[i] = particleOffset;
            particleOffset += length;
            offsets[i] = next;
            next += length * 4;
        }
        bucketStart[6] = particleOffset;
        foreach (ref readonly SnowParticle p in particles)
        {
            int depth = Depth(p.Layer), start = offsets[depth];
            offsets[depth] += 4;
            Vector4 motion = new(p.Relative.X, p.Relative.Y, p.ShutterVector.X, p.ShutterVector.Y);
            byte alpha = (byte)Math.Clamp((int)(255 * p.Alpha + .5f), 0, 255);
            for (byte corner = 0; corner < 4; corner++)
            {
                ref Vertex v = ref vertices[start + corner];
                v.Motion = motion;
                v.Diameter = p.Size;
                v.Sample = new Color(corner, p.Variant, p.Layer, alpha);
            }
        }
        stream.SetData(vertices, 0, next, SetDataOptions.Discard);
        UploadedBytes += next * (long)Vertex.Declaration.VertexStride;
        Count = particles.Length;
    }

    internal void Draw() => DrawRange(0, 6);

    internal void DrawRange(int firstBucket, int bucketCount)
    {
        if (Count == 0 || bucketCount <= 0) return;
        int start = bucketStart[Math.Clamp(firstBucket, 0, 6)];
        int end = bucketStart[Math.Clamp(firstBucket + bucketCount, 0, 6)];
        int drawCount = end - start;
        if (drawCount <= 0) return;
        device.SetVertexBuffer(stream);
        device.Indices = elements;
        try
        {
            device.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, start * 6, drawCount * 2);
            DrawCalls++;
        }
        finally
        {
            device.SetVertexBuffer(null);
            device.Indices = null;
        }
    }

    public void Dispose()
    {
        device.DeviceResetting -= Reset;
        stream?.Dispose();
        elements?.Dispose();
    }
}
