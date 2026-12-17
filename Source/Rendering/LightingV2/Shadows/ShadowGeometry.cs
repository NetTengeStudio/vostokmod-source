#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Lights;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Weather;
using Vostok.Weather.Snow;

namespace Vostok.Rendering.LightingV2;

internal readonly record struct ShadowMaterial(FaceClass Class,float Rough,Texture2D Map,Vector3 N,Vector3 T,float Hand)
{
    internal static ShadowMaterial Flat(FaceClass c,float rough) => new(c,rough,null,Vector3.UnitZ,Vector3.UnitX,1);
    internal int Priority => Class switch { FaceClass.CabinAir=>0,FaceClass.Glass=>1,FaceClass.Rock=>2,FaceClass.Steel=>3,FaceClass.Ice=>4,FaceClass.Snow=>5,_=>-1 };
    internal Vector4 Mask => Class==FaceClass.CabinAir ? new(0,1,0,1) : Class==FaceClass.Glass ? new(0,0,1,1) : new(1,0,0,1);
}

// Fixed capacity. Excess geometry fails staging, never publishes an incomplete obstacle set.
// Offscreen casters in ANY accepted source footprint are gathered independently of the camera.
internal sealed class ShadowGeometry
{
    internal const int MaxTriangles=49152, MaxEdges=98304, MaxFaces=4096, MaxBatches=128;
    internal struct Batch { internal ShadowMaterial Mat; internal int First, Last, StartVertex, Count; }
    private struct Tri { internal VertexPositionTexture A,B,C; internal int Next; }
    private readonly record struct EdgeKey(Vector2 A,Vector2 B,int Portal=0)
    {
        internal static EdgeKey Ordered(Vector2 a,Vector2 b,int p=0) =>
            a.X<b.X || (a.X==b.X && a.Y<=b.Y) ? new(a,b,p) : new(b,a,p);
    }
    private readonly Tri[] triangles=new Tri[MaxTriangles];
    internal readonly VertexPositionTexture[] Vertices=new VertexPositionTexture[3*MaxTriangles];
    internal readonly ShadowEdge[] Edges=new ShadowEdge[MaxEdges];
    internal readonly Batch[] Batches=new Batch[MaxBatches];
    internal readonly bool[] InSolid=new bool[16];
    private readonly Dictionary<EdgeKey,int> edgeIds=new(MaxEdges);
    private readonly Dictionary<EdgeKey,int> panes=new(3*MaxFaces);
    private readonly int[] parent=new int[MaxFaces], query=new int[32768];
    internal int EdgeCount { get; private set; }
    internal int TriangleCount { get; private set; }
    internal int BatchCount { get; private set; }
    private WeatherRect bounds,screen;
    private static readonly ShadowMaterial Room=ShadowMaterial.Flat(FaceClass.CabinAir,.98f),
        Rock=ShadowMaterial.Flat(FaceClass.Rock,.89f), Metal=ShadowMaterial.Flat(FaceClass.Steel,.62f),
        Cover=ShadowMaterial.Flat(FaceClass.Snow,.82f);

    internal static bool Project(in LightView v,out Matrix clip)
    {
        clip=Matrix.Identity;
        double det=(double)v.UvDu.X*v.UvDv.Y-(double)v.UvDu.Y*v.UvDv.X;
        if (!double.IsFinite(det)||Math.Abs(det)<1e-10||v.Width<1||v.Height<1||!ShadowPolar.Finite(v.Uv00)) return false;
        // Exact inverse of the three station-local camera anchors. Row-vector, Z=0.
        double ux=v.UvDv.Y/det, uy=-v.UvDv.X/det, vx=-v.UvDu.Y/det, vy=v.UvDu.X/det;
        clip.M11=(float)(2*ux); clip.M21=(float)(2*uy);
        clip.M12=(float)(-2*vx); clip.M22=(float)(-2*vy);
        clip.M41=(float)(-1-2*(ux*v.Uv00.X+uy*v.Uv00.Y));
        clip.M42=(float)(1+2*(vx*v.Uv00.X+vy*v.Uv00.Y));
        return float.IsFinite(clip.M11+clip.M12+clip.M21+clip.M22+clip.M41+clip.M42);
    }
    private static WeatherRect Box(Vector2 a,Vector2 b,Vector2 c,Vector2 d,float pad=0)
    {
        Vector2 lo=Vector2.Min(Vector2.Min(a,b),Vector2.Min(c,d)),hi=Vector2.Max(Vector2.Max(a,b),Vector2.Max(c,d));
        return new(lo.X-pad,lo.Y-pad,hi.X+pad,hi.Y+pad);
    }
    private static bool Positive(in WeatherRect r)=>r.Right>r.Left && r.Top>r.Bottom;
    private static double Cross(Vector2 a,Vector2 b,Vector2 c) =>
        ((double)b.X-a.X)*(c.Y-a.Y)-((double)b.Y-a.Y)*(c.X-a.X);
    private static bool InTriangle(Vector2 p,Vector2 a,Vector2 b,Vector2 c)
    {
        double x=Cross(a,b,p),y=Cross(b,c,p),z=Cross(c,a,p);
        return (x>=0 && y>=0 && z>=0)||(x<=0 && y<=0 && z<=0);
    }
    private int Material(in ShadowMaterial m)
    {
        for (int i=0;i<BatchCount;i++) if (Batches[i].Mat==m) return i;
        if (BatchCount>=MaxBatches) return -1;
        Batches[BatchCount]=new Batch{Mat=m,First=-1,Last=-1}; return BatchCount++;
    }
    private static VertexPositionTexture Vertex(Vector2 p,Vector2 uv)=>new(new Vector3(p,0),uv);
    private bool Triangle(int group,Vector2 a,Vector2 b,Vector2 c,Vector2 ua,Vector2 ub,Vector2 uc,ReadOnlySpan<LightEmitter> lamps)
    {
        if (group<0) return false;
        if (Math.Abs(Cross(a,b,c))<1e-12) return true;
        ref var batch=ref Batches[group];
        if (batch.Mat.Priority>=2)
        {
            for (int k=0;k<lamps.Length;k++) if (!InSolid[k] && InTriangle(lamps[k].Position,a,b,c)) InSolid[k]=true;
        }
        if (!Box(a,b,c,a,1e-5f).Overlaps(screen)) return true;
        if (TriangleCount>=MaxTriangles) return false;
        int n=TriangleCount++;
        triangles[n]=new Tri{A=Vertex(a,ua),B=Vertex(b,ub),C=Vertex(c,uc),Next=-1};
        if (batch.Last<0) batch.First=n; else triangles[batch.Last].Next=n;
        batch.Last=n; batch.Count++; return true;
    }
    private bool Edge(Vector2 a,Vector2 b,int portal=0,float through=0)
    {
        if (a==b) return true;
        var key=EdgeKey.Ordered(a,b,portal);
        if (edgeIds.TryGetValue(key,out int at))
        {
            if (portal!=0 && Edges[at].Through!=through) return false;
            return true;
        }
        if (EdgeCount>=MaxEdges) return false;
        Edges[EdgeCount]=new(a,b,portal,through); edgeIds.Add(key,EdgeCount++); return true;
    }
    private bool Polygon(ReadOnlySpan<Vector2> p,in ShadowMaterial m,ReadOnlySpan<LightEmitter> lamps)
    {
        if (p.Length<3) return true;
        Vector2 lo=p[0],hi=p[0];
        for (int i=0;i<p.Length;i++) { if (!ShadowPolar.Finite(p[i])) return false; lo=Vector2.Min(lo,p[i]);hi=Vector2.Max(hi,p[i]); }
        if (!bounds.Overlaps(new(lo.X,lo.Y,hi.X,hi.Y))) return true;
        if (m.Class!=FaceClass.CabinAir) for (int i=0;i<p.Length;i++) if (!Edge(p[i],p[(i+1)%p.Length])) return false;
        int group=Material(m);
        for (int i=1;i<p.Length-1;i++) if (!Triangle(group,p[0],p[i],p[i+1],default,default,default,lamps)) return false;
        return true;
    }
    private bool Rect(in WeatherRect r,in ShadowMaterial m,ReadOnlySpan<LightEmitter> lamps)
    {
        if (!Positive(r)) return true;
        Span<Vector2> p=stackalloc Vector2[4] {new(r.Left,r.Bottom),new(r.Right,r.Bottom),new(r.Right,r.Top),new(r.Left,r.Top)};
        return Polygon(p,m,lamps);
    }
    private static Vector2 Local(Vector2 raw,Vector2 sub,double ox,double oy)
    {
        // Match native ConvexHull.RefreshWorldPositions: authored local .Pos PLUS exactly
        // one interpolated submarine.DrawPosition. No stale physics/world-position cache.
        double u=WeatherService.UnitsPerMetre;
        return new((float)(((double)raw.X+sub.X)/u-ox),(float)(((double)raw.Y+sub.Y)/u-oy));
    }
    private bool Native(in LightView view,ReadOnlySpan<LightEmitter> lamps)
    {
        Span<Vector2> p=stackalloc Vector2[4];
        var lists=ConvexHull.HullLists;
        for (int i=0;i<lists.Count;i++)
        {
            var list=lists[i];
            if (list==null || list.Submarine is {Removed:true}) continue;
            for (int j=0;j<list.List.Count;j++)
            {
                var h=list.List[j]; if (h==null || !h.Enabled || h.ParentEntity is not {Removed:false,IsDisabled:false} owner) continue;
                if (h.IsInvalid || h.vertices==null || h.vertices.Length!=4 || owner.Submarine!=list.Submarine) return false;
                Vector2 offset=owner.Submarine?.DrawPosition??Vector2.Zero;
                for (int k=0;k<4;k++) p[k]=Local(h.vertices[k].Pos,offset,view.OriginX,view.OriginY);
                // No BoundingBox replacement, merged LOS segment, IsHidden(player)
                // predicate or mutation of the native hull/visibility caches.
                if (!Polygon(p,Metal,lamps)) return false;
            }
        }
        // The station's eligible indoor air is supplied by WeatherGrid below. Other
        // actual submarine hulls can pass through the optical volume between rebuilds.
        foreach (var hull in Hull.HullList)
        {
            if (hull==null || hull.Removed || hull.IsDisabled || hull.Submarine==null || hull.Submarine==Submarine.MainSub || hull.Submarine.Removed) continue;
            var r=hull.Rect;
            var a=Local(new(r.X,r.Y-r.Height),hull.Submarine.DrawPosition,view.OriginX,view.OriginY);
            var b=Local(new(r.Right,r.Y),hull.Submarine.DrawPosition,view.OriginX,view.OriginY);
            if (!ShadowPolar.Finite(a)||!ShadowPolar.Finite(b)||!Rect(new(a.X,a.Y,b.X,b.Y),Room,lamps)) return false;
        }
        return true;
    }
    private bool Terrain(WeatherGrid grid,ReadOnlySpan<LightEmitter> lamps)
    {
        var g=grid.LightGeometry;
        if (g.Count>query.Length) return false;
        foreach (var room in grid.SnowHulls) if (bounds.Overlaps(room) && grid.HasRoomAir(room) && !Rect(room,Room,lamps)) return false;
        int count=g.Overlapping(bounds,query);
        Span<Vector2> p=stackalloc Vector2[128];
        for (int i=0;i<count;i++)
        {
            int id=query[i];
            var poly=g.PolygonVertices(id,out bool front);
            if (poly.Length>p.Length) return false;
            for (int j=0;j<poly.Length;j++) p[j]=new(poly[j].X,poly[j].Y);
            if (!Polygon(p[..poly.Length],front||g.IsGate(id)?Metal:Rock,lamps)) return false;
        }
        // Optical interfaces of actually open station doors, NOT additional solid
        // rectangles nor a declaration that ordinary wall art is transparent glass.
        var physical=grid.Geometry;
        foreach (int id in physical.GatePolygonIndices)
        {
            if (physical.GateOpenFraction(id)<=0) continue;
            var r=physical.Aperture(id);
            if (!Positive(r)||!bounds.Overlaps(r)) continue;
            float x=(r.Left+r.Right)*.5f,y=(r.Bottom+r.Top)*.5f;
            Vector2 a,b;
            if (physical.IsHorizontalGate(id)) { a=new(r.Left,y); b=new(r.Right,y); }
            else { a=new(x,r.Bottom); b=new(x,r.Top); }
            if (!Edge(a,b,MaxFaces+1+id,1)) return false;
        }
        // No trusted terrain beyond the published grid. Seal that observational
        // boundary in TRANSPORT only, never paint four invented walls in the camera.
        var z=grid.Bounds;
        Vector2 bl=new(z.Left,z.Bottom),br=new(z.Right,z.Bottom),tr=new(z.Right,z.Top),tl=new(z.Left,z.Top);
        return Edge(bl,br)&&Edge(br,tr)&&Edge(tr,tl)&&Edge(tl,bl);
    }
    private bool Snow(SnowField f,ReadOnlySpan<LightEmitter> lamps)
    {
        var topo=f.Topology;
        if (topo.Chains.Length>query.Length) return false;
        int count=topo.QueryChainsX(bounds.Left,bounds.Right,query);
        Span<Vector2> p=stackalloc Vector2[4];
        for (int ci=0;ci<count;ci++)
        {
            ref readonly var ch=ref topo.Chains[query[ci]];
            if (ch.Bounds.Top+f.MaximumDepth*2.5f<bounds.Bottom || ch.Bounds.Bottom>bounds.Top || ch.NodeCount==0) continue;
            int lo=Math.Max(0,topo.BinarySearchChainX(in ch,bounds.Left)-1);
            int hi=Math.Min(ch.NodeCount-1,topo.BinarySearchChainX(in ch,bounds.Right)+1);
            for (int k=lo;k<=hi;k++)
            {
                int i=ch.NodeStart+k;
                ref readonly var nd=ref topo.Nodes[i];
                float l=Math.Max(nd.LeftX,ch.LeftPoint.X),r=Math.Min(nd.RightX,ch.RightPoint.X);
                if (nd.IsGate)
                {
                    if (!f.Grid.Geometry.SupportsSnow(nd.Shape) || !f.Grid.Geometry.IsHorizontalGate(nd.Shape)) continue;
                    var opening=f.Grid.Geometry.Aperture(nd.Shape);
                    if (opening.Right>opening.Left)
                    {
                        if (opening.Left<=l) l=Math.Max(l,opening.Right);
                        else if (opening.Right>=r) r=Math.Min(r,opening.Left);
                        else return false; // one column would need two independently visible fragments
                    }
                }
                else if (!f.Supported(i)) continue;
                if (r<=l || f.VisualBack(i)<SnowField.MinRenderDepth) continue;
                float gl=nd.GroundAt(l),gr=nd.GroundAt(r);
                // Piecewise-linear reconstructed back support at adjoining column
                // centres; measured current/predicted cover only (not GPU micro-noise).
                float depth=f.VisualBack(i)*nd.InvNormalY;
                float dl=depth,dr=depth;
                if (k>0 && f.Supported(i-1)) {
                    ref readonly var prev=ref topo.Nodes[i-1];
                    float w=Math.Clamp((nd.X-l)/Math.Max(nd.X-prev.X,1e-6f),0,1);
                    dl=depth+(f.VisualBack(i-1)*prev.InvNormalY-depth)*w;
                }
                if (k+1<ch.NodeCount && f.Supported(i+1)) {
                    ref readonly var next=ref topo.Nodes[i+1];
                    float w=Math.Clamp((r-nd.X)/Math.Max(next.X-nd.X,1e-6f),0,1);
                    dr=depth+(f.VisualBack(i+1)*next.InvNormalY-depth)*w;
                }
                p[0]=new(l,gl);p[1]=new(r,gr);p[2]=new(r,gr+dr);p[3]=new(l,gl+dl);
                if (!Polygon(p,Cover,lamps)) return false;
            }
        }
        return true;
    }
    private int Root(int n) { while(parent[n]!=n) { parent[n]=parent[parent[n]]; n=parent[n]; } return n; }
    private void Join(Vector2 a,Vector2 b,int face)
    {
        var key=EdgeKey.Ordered(a,b);
        if (panes.TryGetValue(key,out int other)) { int i=Root(face),j=Root(other); if(i!=j) parent[Math.Max(i,j)]=Math.Min(i,j); }
        else panes.Add(key,face);
    }
    private bool Authored(GraphicsDevice device,ReadOnlySpan<LightFace> faces,ReadOnlySpan<LightEmitter> lamps)
    {
        if (faces.Length>MaxFaces) return false;
        panes.Clear();
        for (int i=0;i<faces.Length;i++)
        {
            parent[i]=i;
            ref readonly var f=ref faces[i];
            if (!ShadowPolar.Finite(f.A)||!ShadowPolar.Finite(f.B)||!ShadowPolar.Finite(f.C)||
                !float.IsFinite(f.Roughness)||f.Roughness<0||f.Roughness>1||Cross(f.A,f.B,f.C)<=1e-10||
                !float.IsFinite(f.Transmission)||f.Transmission<0||f.Transmission>1) return false;
            if (f.Material==FaceClass.Glass) { if(f.Transmission<=0) return false; Join(f.A,f.B,i);Join(f.B,f.C,i);Join(f.C,f.A,i); }
        }
        for (int i=0;i<faces.Length;i++)
        {
            ref readonly var f=ref faces[i];
            if (!bounds.Overlaps(Box(f.A,f.B,f.C,f.A,1e-5f))) continue;
            var mat=ShadowMaterial.Flat(f.Material,f.Roughness);
            if (mat.Priority<0) return false;
            if (f.NormalMap!=null)
            {
                if (f.NormalMap.IsDisposed || f.NormalMap.GraphicsDevice!=device || f.NormalMap.Format!=SurfaceFormat.Color ||
                    !ShadowPolar.Finite(f.Normal)||!ShadowPolar.Finite(f.Tangent)||!ShadowPolar.Finite(f.UvA)||
                    !ShadowPolar.Finite(f.UvB)||!ShadowPolar.Finite(f.UvC)||f.Normal.LengthSquared()<1e-8f || f.Normal.Z<=0) return false;
                Vector3 n=Vector3.Normalize(f.Normal),t=f.Tangent-n*Vector3.Dot(n,f.Tangent);
                double det=Cross(f.UvA,f.UvB,f.UvC);
                if (Math.Abs(det)<1e-10 || t.LengthSquared()<1e-8f) return false;
                t.Normalize();
                // Use chart derivatives (authored V, never an OS-based Y flip). These
                // are 2.5D projected faces; supplied T and simulated +V define sign.
                Vector2 e1=f.B-f.A,e2=f.C-f.A;
                Vector2 bv=((f.UvB.X-f.UvA.X)*e2-(f.UvC.X-f.UvA.X)*e1)/(float)det;
                float sign=Vector3.Dot(Vector3.Cross(n,t),new Vector3(bv,0));
                if (!float.IsFinite(sign)||Math.Abs(sign)<1e-7f) return false;
                mat=new(f.Material,f.Roughness,f.NormalMap,n,t,MathF.Sign(sign));
            }
            int group=Material(mat);
            if (!Triangle(group,f.A,f.B,f.C,f.UvA,f.UvB,f.UvC,lamps)) return false;
            if (f.Material==FaceClass.CabinAir) continue;
            int id=f.Material==FaceClass.Glass ? Root(i)+1 : 0;
            float t0=id==0 ? 0 : f.Transmission;
            if (!Edge(f.A,f.B,id,t0)||!Edge(f.B,f.C,id,t0)||!Edge(f.C,f.A,id,t0)) return false;
        }
        return true;
    }
    internal bool Gather(GraphicsDevice device,in LightView view,ReadOnlySpan<LightEmitter> lamps,ReadOnlySpan<LightFace> faces)
    {
        Array.Clear(InSolid);Array.Clear(Batches,0,BatchCount);edgeIds.Clear();BatchCount=0;EdgeCount=0;TriangleCount=0;
        var grid=view.Grid;
        if (grid==null || WeatherMap.IsDirty || !ReferenceEquals(WeatherService.Grid,grid)||!SnowRuntime.RenderReady ||
            SnowRuntime.Field==null || !ReferenceEquals(SnowRuntime.Field.Grid,grid)) return false;
        var a=view.Uv00; var b=a+view.UvDu;var c=a+view.UvDv;var d=b+view.UvDv;
        float px=Math.Max(view.UvDu.Length()/view.Width,view.UvDv.Length()/view.Height);
        screen=Box(a,b,c,d,2*px);
        bounds=screen;
        foreach (var l in lamps)
            bounds=new(Math.Min(bounds.Left,l.Position.X-l.Range),Math.Min(bounds.Bottom,l.Position.Y-l.Range),
                       Math.Max(bounds.Right,l.Position.X+l.Range),Math.Max(bounds.Top,l.Position.Y+l.Range));
        if (!Terrain(grid,lamps)||!Native(in view,lamps)||!Snow(SnowRuntime.Field,lamps)||!Authored(device,faces,lamps)) return false;
        for (int i=0;i<lamps.Length;i++) if (!grid.Bounds.Contains(lamps[i].Position.X,lamps[i].Position.Y)) InSolid[i]=true;
        int v=0;
        for (int priority=0;priority<=5;priority++)
            for (int i=0;i<BatchCount;i++)
            {
                ref var batch=ref Batches[i]; if (batch.Mat.Priority!=priority) continue;
                batch.StartVertex=v;
                for (int n=batch.First;n>=0;n=triangles[n].Next) { Vertices[v++]=triangles[n].A;Vertices[v++]=triangles[n].B;Vertices[v++]=triangles[n].C; }
            }
        return v==3*TriangleCount;
    }
}
#endif
