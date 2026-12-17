#if CLIENT
using System;
using Microsoft.Xna.Framework;

namespace Vostok.Rendering.LightingV2;

// Portal=0: opaque. Positive IDs join only edges belonging to one proven physical pane
// (or one actual open door). A second distinct crossing cannot be encoded in RGBA, so
// closes the ray instead of transmitting using the first pane's coefficient twice.
internal readonly record struct ShadowEdge(Vector2 A, Vector2 B, int Portal=0, float Through=0);
internal sealed class ShadowPolar
{
    private readonly double[] dx,dy;
    private readonly int[] ids;
    private readonly float[] partial;
    internal readonly int Bins;
    internal ShadowPolar(int bins)
    {
        if (bins < 8 || bins > 2048 || (bins & (bins-1))!=0) throw new ArgumentOutOfRangeException(nameof(bins));
        Bins=bins; dx=new double[bins+1]; dy=new double[bins+1]; ids=new int[bins]; partial=new float[bins];
        for (int i=0;i<bins;i++) (dy[i],dx[i])=Math.SinCos(i*(2*Math.PI/bins));
        dx[bins]=dx[0]; dy[bins]=dy[0];
    }
    // Culls by angular extent then clips the WHOLE finite segment to both half planes
    // of each bin. A thin blocker between bin-centre rays still has an intersected sector.
    // For opaque use its minimum distance in that sector. For a portal require the entire
    // angular interval and use its farthest entry, preventing an early opening on a slope.
    internal bool Build(Vector2 lamp,float range,ReadOnlySpan<ShadowEdge> edges,Span<Vector4> row)
    {
        if (row.Length!=Bins) return false;
        row.Clear();
        if (!float.IsFinite(lamp.X)||!float.IsFinite(lamp.Y)||!float.IsFinite(range)||range<=0||range>10000) return false;
        row.Fill(new Vector4(1,1,0,1)); Array.Clear(ids); Array.Fill(partial,1f);
        for (int k=0;k<edges.Length;k++)
        {
            ref readonly var e=ref edges[k];
            if (!Finite(e.A)||!Finite(e.B)||!float.IsFinite(e.Through)||e.Portal<0||e.Through<0||e.Through>1) { row.Clear(); return false; }
            double ax=(double)e.A.X-lamp.X, ay=(double)e.A.Y-lamp.Y;
            double bx=(double)e.B.X-lamp.X, by=(double)e.B.Y-lamp.Y;
            double vx=bx-ax, vy=by-ay, vv=vx*vx+vy*vy;
            if (vv<1e-18) continue;
            double nearT=Math.Clamp(-(ax*vx+ay*vy)/vv,0.0,1.0);
            double nx=ax+vx*nearT, ny=ay+vy*nearT;
            double near2=nx*nx+ny*ny;
            if (near2>=(double)range*range) continue;
            if (near2<1e-12) { row.Clear(); return false; } // source in/on an undefined optical interface
            double a0=Math.Atan2(ay,ax), a1=Math.Atan2(by,bx);
            double arc=Math.IEEERemainder(a1-a0,Math.Tau);
            double low=Math.Min(a0,a0+arc)*Bins/Math.Tau, high=Math.Max(a0,a0+arc)*Bins/Math.Tau;
            int first=(int)Math.Floor(low-1e-11), last=(int)Math.Floor(high+1e-11);
            for (int j=first;j<=last;j++)
            {
                int i=j & (Bins-1);
                double l0=dx[i]*ay-dy[i]*ax, lv=dx[i]*vy-dy[i]*vx;
                double r0=dy[i+1]*ax-dx[i+1]*ay, rv=dy[i+1]*vx-dx[i+1]*vy;
                double ta=0,tb=1;
                if (!Clip(l0,lv,ref ta,ref tb)||!Clip(r0,rv,ref ta,ref tb)) continue;
                double t=Math.Clamp(nearT,ta,tb);
                double x=ax+vx*t,y=ay+vy*t;
                float near=(float)(Math.Sqrt(x*x+y*y)/range);
                if (near>=1) continue;
                ref Vector4 hit=ref row[i];
                if (e.Portal==0) { hit.X=Math.Min(hit.X,near); continue; }
                double xa=ax+vx*ta, ya=ay+vy*ta, xb=ax+vx*tb, yb=ay+vy*tb;
                float far=(float)(Math.Sqrt(Math.Max(xa*xa+ya*ya,xb*xb+yb*yb))/range);
                bool entire=j>=low-1e-9 && j+1<=high+1e-9 && far<1;
                // Keep earliest occurrence even for a partial pane. Another distinct pane
                // anywhere in the same sector closes at the later of their two near depths.
                if (ids[i]!=0 && ids[i]!=e.Portal)
                {
                    hit.X=Math.Min(hit.X,Math.Max(partial[i],near));
                    if (near<partial[i]) { ids[i]=e.Portal; partial[i]=near; hit.Y=1; hit.Z=0; }
                    else continue;
                }
                else { ids[i]=e.Portal; partial[i]=Math.Min(partial[i],near); }
                if (entire && far<hit.Y) { hit.Y=far; hit.Z=e.Through; }
                else if (entire && far==hit.Y) hit.Z=Math.Min(hit.Z,e.Through);
            }
        }
        for (int i=0;i<Bins;i++) if (row[i].Y>=row[i].X) { row[i].Y=1; row[i].Z=0; }
        return true;
    }
    private static bool Clip(double c,double d,ref double a,ref double b)
    {
        if (Math.Abs(d)<1e-15) return c>=-1e-13;
        double t=-c/d;
        if (d>0) a=Math.Max(a,t); else b=Math.Min(b,t);
        return a<=b;
    }
    internal static bool Finite(Vector2 p)=>float.IsFinite(p.X)&&float.IsFinite(p.Y);
    internal static bool Finite(Vector3 p)=>float.IsFinite(p.X)&&float.IsFinite(p.Y)&&float.IsFinite(p.Z);
}
#endif
