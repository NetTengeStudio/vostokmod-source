#if CLIENT
using System;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Rendering.LightingV2;

// A guard per graphics-thread owner. GraphicsPass saves fixed function state, PS SRVs,
// samplers, viewport, scissor, indices and (optionally) targets; this adds actual IA
// streams incl offsets/instancing, shaders and CBs. No arrays allocated in Save/Dispose.
internal sealed class LightingStateV2 : IDisposable
{
    readonly VertexBufferBinding[][] streams = new VertexBufferBinding[17][];
    readonly object[] vb = new object[16], pb = new object[16];
    GraphicsPass guard;
    GraphicsDevice active;
    object vertex,pixel,vcs,pcs;
    int count;
    internal LightingStateV2() { for(int i=0;i<streams.Length;i++) streams[i]=new VertexBufferBinding[i]; }
    internal LightingStateV2 Save(GraphicsDevice device, bool restoreTargets=false)
    {
        if(active!=null || device is not { IsDisposed:false }) throw new InvalidOperationException("V2 nested/unavailable GPU state.");
        var streamsNow=LightingNativeState.Streams(device);
        count=LightingNativeState.StreamCount(streamsNow);
        if((uint)count>=streams.Length) throw new NotSupportedException("V2 IA slot capacity.");
        for(int i=0;i<count;i++) streams[count][i]=LightingNativeState.Stream(streamsNow,i);
        vertex=LightingNativeState.VS(device);pixel=LightingNativeState.PS(device);
        vcs=LightingNativeState.VertexCB(device);pcs=LightingNativeState.PixelCB(device);
        for(int i=0;i<16;i++){ vb[i]=LightingNativeState.CBuffer(vcs,i);pb[i]=LightingNativeState.CBuffer(pcs,i); }
        // The shader ABI forbids vertex texture reads; Bind rejects aliasing with any actual VS SRV.
        guard=restoreTargets?GraphicsPass.Capture(device,16):GraphicsPass.CaptureInPlace(device,16);
        active=device;
        return this;
    }
    public void Dispose()
    {
        var g=active; if(g==null)return;
        try {
            guard.Dispose();
            if(g.IsDisposed)return;
            g.SetVertexBuffers(streams[count]);
            LightingNativeState.SetVS(g,vertex);LightingNativeState.SetPS(g,pixel);
            for(int i=0;i<16;i++){LightingNativeState.SetCBuffer(vcs,i,vb[i]);LightingNativeState.SetCBuffer(pcs,i,pb[i]);}
        } finally {
            Array.Clear(streams[count]); Array.Clear(vb); Array.Clear(pb);
            vertex=pixel=vcs=pcs=null; active=null;
        }
    }
}
#endif
