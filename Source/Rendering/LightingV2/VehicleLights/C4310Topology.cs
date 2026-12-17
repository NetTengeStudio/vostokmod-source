#if CLIENT
using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Vostok.Rendering.LightingV2;

// Validate the declared planar optical partition at load, once (<=128 triangles). Translation, pitch and
// nonsingular yaw projection preserve incidence. Exact shared authored vertices are intentional:
// open seams/T-junctions are not windows. This cannot prove on-model alignment; the asset author still must.
internal static class C4310Topology
{
    private static double Orient(Vector3 a,Vector3 b,Vector3 c) =>
        ((double)b.X-a.X)*((double)c.Y-a.Y)-((double)b.Y-a.Y)*((double)c.X-a.X);
    private static bool Within(float x,float a,float b)=>x>=MathF.Min(a,b) && x<=MathF.Max(a,b);
    private static bool OnInterior(Vector3 p,Vector3 a,Vector3 b)=>p!=a && p!=b && Orient(a,b,p)==0 &&
        Within(p.X,a.X,b.X) && Within(p.Y,a.Y,b.Y);
    private static bool Contained(Vector3 p,in C4310FaceDef t) => Orient(t.A,t.B,p)>0 && Orient(t.B,t.C,p)>0 && Orient(t.C,t.A,p)>0;
    private static Vector3 At(in C4310FaceDef f,int i)=>i==0 ? f.A:i==1 ? f.B:f.C;
    internal static bool Closed(List<C4310FaceDef> faces)
    {
        if(faces.Count<2 || faces.Count>C4310PortProfile.MaxFaces)return false;
        float z=faces[0].A.Z;
        for(int i=0;i<faces.Count;i++) {
            var f=faces[i]; double area=Orient(f.A,f.B,f.C);
            if(f.A.Z!=z || f.B.Z!=z || f.C.Z!=z || !double.IsFinite(area) || Math.Abs(area)<1e-6) return false;
            if(area<0) faces[i]=f with {B=f.C,C=f.B};
        }
        for(int i=0;i<faces.Count;i++) {
            var f=faces[i];
            for(int e=0;e<3;e++) {
                var a=At(f,e); var b=At(f,(e+1)%3); int opposite=0;
                for(int j=0;j<faces.Count;j++) if(i!=j) {
                    var g=faces[j]; if(Contained(a,g))return false;
                    for(int k=0;k<3;k++) {
                        var c=At(g,k);var d=At(g,(k+1)%3);
                        if(a==c && b==d)return false; // coincident interior sides / duplicate triangles
                        if(a==d && b==c) { if(++opposite>1)return false;continue; }
                        if(OnInterior(c,a,b) || OnInterior(a,c,d))return false;
                        if(Math.Sign(Orient(a,b,c))*Math.Sign(Orient(a,b,d))<0 &&
                           Math.Sign(Orient(c,d,a))*Math.Sign(Orient(c,d,b))<0)return false;
                    }
                }
                // A cabin edge may touch another cab cell, a real window or steel, NEVER unobserved exterior.
                if(f.Class==FaceClass.CabinAir && opposite!=1)return false;
            }
        }
        return true;
    }
}
#endif
