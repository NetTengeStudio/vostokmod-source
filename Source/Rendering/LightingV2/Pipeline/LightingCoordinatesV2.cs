#if CLIENT
using System;
using Microsoft.Xna.Framework;

namespace Vostok.Rendering.LightingV2;

internal static class LightingCoordinatesV2
{
    // uv=(0,0) is top-left pixel EDGE; no cover margin, WorldView approximation, second rotation or second half-texel shift.
    internal static bool TryBasis(in Matrix m,Vector2 o,int width,int height,double units,out Vector2 uv0,out Vector2 du,out Vector2 dv)
    {
        uv0=du=dv=default;
        double det=(double)m.M11*m.M22-(double)m.M12*m.M21;
        if(!double.IsFinite(det)||Math.Abs(det)<1e-10||m.M14!=0||m.M24!=0||m.M44!=1)return false;
        // Exact inverse of the actual 2D affine receiver. Cancel native translation
        // and station origin in DOUBLE before narrowing local metres, incl camera roll.
        if(width<1||height<1||!double.IsFinite(units)||units<=0)return false;
        double xx=m.M22/det,xy=-m.M12/det,yx=-m.M21/det,yy=m.M11/det;
        uv0=new((float)((-m.M41*xx-m.M42*yx-o.X)/units),(float)((m.M41*xy+m.M42*yy-o.Y)/units));
        du=new((float)(width*xx/units),(float)(-width*xy/units));
        dv=new((float)(height*yx/units),(float)(-height*yy/units));
        static bool V(Vector2 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y);
        return V(uv0)&&V(du)&&V(dv)&&V(o)&&double.IsFinite((double)du.X*dv.Y-(double)du.Y*dv.X);
    }
}
#endif
