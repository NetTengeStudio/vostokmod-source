#if CLIENT
using System;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Rendering.LightingV2;

internal readonly record struct LightTargetSpec(BufV2 Kind,int Level,int Width,int Height,SurfaceFormat Format,int Private)
{
    internal long Bytes=>(long)Width*Height*(Format==SurfaceFormat.Color?4:8);
}
// Pure size/ownership plan shared with tests. Ceil reductions deliberately do not drop odd edge pixels.
internal static class LightingTargetPlan
{
    internal const long Budget=512L*1024*1024;
    internal static LightTargetSpec[] Make(int w,int h,LightQuality quality,SurfaceFormat f)
    {
        if(w<1||h<1||w>8192||h>8192||f is not(SurfaceFormat.HalfVector4 or SurfaceFormat.HdrBlendable))
            throw new NotSupportedException("V2 dimensions/storage");
        int levels=LightLimits.For(quality).BloomLevels;
        var a=new LightTargetSpec[12+3*levels+(levels>0?2:0)];
        long bytes=0;int n=0;
        void Add(BufV2 b,int l,int x,int y,SurfaceFormat fmt,int priv=0){var s=new LightTargetSpec(b,l,x,y,fmt,priv);bytes=checked(bytes+s.Bytes);a[n++]=s;}
        int mw=(w+1)/2,mh=(h+1)/2;
        foreach(var b in new[]{BufV2.SceneAlbedo,BufV2.NativeLit,BufV2.CabMask,BufV2.NormalMaterial,BufV2.ShadowView,BufV2.Sky,BufV2.Display})
            Add(b,0,w,h,SurfaceFormat.Color);
        foreach(var b in new[]{BufV2.DirectLight,BufV2.FogFull,BufV2.OwnedHdr,BufV2.Bright})Add(b,0,w,h,f);
        Add(BufV2.FogHalf,0,mw,mh,f);
        for(int i=0;i<levels;i++){
            Add(BufV2.Down,i,mw,mh,f); Add(BufV2.Up,i,mw,mh,f);
            Add(default,i,mw,mh,SurfaceFormat.Color,1);
            if(i==levels-1){ Add(default,0,mw,mh,SurfaceFormat.Color,2);Add(default,0,mw,mh,SurfaceFormat.Color,3); }
            mw=(mw+1)/2;mh=(mh+1)/2;
        }
        // Polar texture is L3-owned, not disposed here; include it in the reservation and leave headroom for other data.
        var q=LightLimits.For(quality); if(bytes+16L*q.Lamps*q.AngularBins+4>Budget)throw new NotSupportedException("V2 private target budget");
        return a;
    }
}
// The generic owner is also exercised with a faulting allocator; it does not pretend that a fake handle probes hardware.
internal sealed class TargetGeneration<T> : IDisposable where T:class,IDisposable
{
    readonly T[] resources;
    internal TargetGeneration(LightTargetSpec[] specs,Func<LightTargetSpec,T> alloc)
    {
        resources=new T[specs.Length];
        try { for(int i=0;i<specs.Length;i++)resources[i]=alloc(specs[i])??throw new InvalidOperationException("V2 incomplete allocation"); }
        catch {Dispose();throw;}
    }
    internal T this[int i]=>resources[i];
    public void Dispose(){for(int i=resources.Length-1;i>=0;i--){var t=resources[i];resources[i]=null;t?.Dispose();}}
}
internal sealed class LightingTargetsV2 : IDisposable
{
    readonly RenderTarget2D[] singles=new RenderTarget2D[14],down=new RenderTarget2D[4],up=new RenderTarget2D[4],certs=new RenderTarget2D[4];
    readonly TargetGeneration<RenderTarget2D> owner;
    internal RenderTarget2D Scratch,Guard;
    internal long Bytes{get;}
    internal static RenderTarget2D New(GraphicsDevice g,int w,int h,SurfaceFormat f)
    {
        var t=new RenderTarget2D(g,w,h,false,f,DepthFormat.None,0,RenderTargetUsage.DiscardContents);
        if(t.Width==w&&t.Height==h&&t.Format==f&&t.DepthStencilFormat==DepthFormat.None&&t.MultiSampleCount==0&&t.LevelCount==1&&!t.IsContentLost)return t;
        t.Dispose();throw new NotSupportedException("V2 actual target mismatch "+f);
    }
    internal LightingTargetsV2(GraphicsDevice device,int w,int h,LightQuality q,SurfaceFormat format)
    {
        var plan=LightingTargetPlan.Make(w,h,q,format);
        owner=new(plan,s=>New(device,s.Width,s.Height,s.Format));
        for(int i=0;i<plan.Length;i++){var s=plan[i];Bytes+=s.Bytes;
            switch(s.Private){
                case 1:certs[s.Level]=owner[i];break;case 2:Scratch=owner[i];break;case 3:Guard=owner[i];break;
                default:if(s.Kind==BufV2.Down)down[s.Level]=owner[i];else if(s.Kind==BufV2.Up)up[s.Level]=owner[i];else singles[(int)s.Kind]=owner[i];break;
            }
        }
    }
    internal RenderTarget2D Cert(int l)=>certs[l];
    internal RenderTarget2D Get(BufV2 b,int l=0)=>b switch { BufV2.Down=>down[l], BufV2.Up=>up[l],_ when l==0=>singles[(int)b],_=>null };
    internal bool Owns(Texture2D t){if(t==null)return false;if(t==Scratch||t==Guard)return true;
        for(int i=0;i<singles.Length;i++)if(t==singles[i])return true;
        for(int i=0;i<4;i++)if(t==up[i]||t==down[i]||t==certs[i])return true;return false;}
    internal bool Valid(){
        foreach(var t in singles)if(t!=null && (t.IsDisposed||t.IsContentLost))return false;
        for(int i=0;i<4;i++)if(down[i]!=null && (down[i].IsDisposed||down[i].IsContentLost||up[i].IsDisposed||up[i].IsContentLost||
            certs[i].IsDisposed||certs[i].IsContentLost))return false;
        return Guard==null || (!Guard.IsDisposed&&!Guard.IsContentLost&&!Scratch.IsDisposed&&!Scratch.IsContentLost);
    }
    public void Dispose(){owner.Dispose(); Array.Clear(singles);Array.Clear(down);Array.Clear(up);Array.Clear(certs);Scratch=Guard=null;}
}
#endif
