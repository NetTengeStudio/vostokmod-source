// Memory-only transport, NOT MonoGame/GPU timing. Executes the UNEDITED shipping Upload/Draw
// and records exact vertices + index order. Uses actual game-reference XNA Color/Vector4.
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
namespace Microsoft.Xna.Framework.Graphics {
    enum VertexElementFormat { Vector4, Single, Color } enum VertexElementUsage { Position, TextureCoordinate,Color }
    readonly record struct VertexElement(int Offset, VertexElementFormat Format,VertexElementUsage Usage,int Index);
    sealed class VertexDeclaration { public VertexDeclaration(params VertexElement[] e) { VertexStride=e.Max(t=>t.Offset+(t.Format==VertexElementFormat.Vector4?16:4)); } public int VertexStride{get;} }
    interface IVertexType { VertexDeclaration VertexDeclaration {get;} }
    enum BufferUsage{WriteOnly} enum SetDataOptions{Discard} enum IndexElementSize{ThirtyTwoBits} enum PrimitiveType{TriangleList}
    sealed class DynamicVertexBuffer : IDisposable {
        internal byte[] Data; public DynamicVertexBuffer(GraphicsDevice d,VertexDeclaration decl,int n,BufferUsage u){if(decl.VertexStride!=24)throw new Exception("flake vertex ABI");}
        public void SetData<T>(T[] a,int start,int n,SetDataOptions o) where T:struct => Data=MemoryMarshal.AsBytes(a.AsSpan(start,n)).ToArray(); public void Dispose(){}
    }
    sealed class IndexBuffer : IDisposable{
        internal int[] Elements; public IndexBuffer(GraphicsDevice d,IndexElementSize s,int n,BufferUsage u){}
        public void SetData(int[] a)=>Elements=(int[])a.Clone();public void Dispose(){}
    }
    sealed class GraphicsDevice {
        public event EventHandler DeviceResetting; public void Reset()=>DeviceResetting?.Invoke(this,EventArgs.Empty);
        public IndexBuffer Indices{get;set;} private DynamicVertexBuffer vb;
        public void SetVertexBuffer(DynamicVertexBuffer b)=>vb=b;
        internal byte[] Triangles;
        public void DrawIndexedPrimitives(PrimitiveType p,int start,int baseIndex,int n) {
            using var mem=new MemoryStream();foreach(int ix in Indices.Elements.Take(3*n))mem.Write(vb.Data,ix*24,24);Triangles=mem.ToArray();
        }
    }
}
namespace Vostok.Weather {
    // Fixture DTO contains only the input data read by shipping Upload, not any renderer math.
    internal struct SnowParticle { public Microsoft.Xna.Framework.Vector2 Relative,ShutterVector; public float Size,Alpha; public byte Layer,Variant; }
}
