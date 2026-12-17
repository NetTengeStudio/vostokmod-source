#if CLIENT
using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;

namespace Vostok.Rendering.LightingV2;

internal static class LightingComposeV2
{
    internal static float Adapt(float current,float expected,float dt,bool auto,float fixedEv)
    {
        if(!float.IsFinite(fixedEv))fixedEv=0;
        if(!auto)return Math.Clamp(fixedEv,-4,4);
        if(!float.IsFinite(current))current=0;
        if(!float.IsFinite(dt)||dt<=0||!float.IsFinite(expected)||expected<0)return current;
        // Meter only expected *owned* linear lamp flux, never scene/actor pixels. Bounded slow dawn return.
        float target=Math.Clamp(-.35f*MathF.Log2(1+expected),-2.5f,.5f);
        return current+(target-current)*(1-MathF.Exp(-Math.Min(dt,.25f)/(target<current?1.8f:4.5f)));
    }
    static Vector2 Size(Texture2D t)=>new(t.Width,t.Height);
    static Vector2 Pitch(Texture2D t)=>new(1f/t.Width,1f/t.Height);
    internal static void Draw(LightingGpuV2 gpu,in LightView v,in VisualSettings.LightingRequest cfg,float ev,bool bloom,float threshold,float beta)
    {
        const FxV2 id=FxV2.TonemapBloom;
        var p=gpu.Fx(id).Parameters;
        gpu.Bind(BufV2.OwnedHdr);
        p["InputTex"].SetValue(gpu.Target(BufV2.DirectLight));
        p["AirTex"].SetValue(cfg.Medium?gpu.Target(BufV2.FogFull):gpu.Black);
        gpu.Full(id,"ComposeHdr",BlendState.Opaque);
        int n=v.Limits.BloomLevels;
        Texture2D spread=gpu.Black, bright=gpu.Black,guard=gpu.Black;Vector2 scale=Vector2.One;
        if(bloom && n>0){
            Texture2D last=gpu.Target(BufV2.CabMask);
            for(int i=0;i<n;i++){
                var d=gpu.Targets.Cert(i);gpu.BindExact(d);
                p["SrcSize"].SetValue(Size(last));p["DstSize"].SetValue(Size(d));p[i==0?"MaskTex":"GuardTex"].SetValue(last);
                if(i==0)p["MaterialTex"].SetValue(gpu.Target(BufV2.NormalMaterial));
                gpu.Full(id,i==0?"DomainSeed":"DomainDown",BlendState.Opaque);last=d;
            }
            gpu.BindExact(gpu.Targets.Scratch); p["GuardTex"].SetValue(last);p["StepUv"].SetValue(new Vector2(1f/last.Width,0));
            gpu.Full(id,"DomainErode",BlendState.Opaque);
            gpu.BindExact(gpu.Targets.Guard);p["GuardTex"].SetValue(gpu.Targets.Scratch);p["StepUv"].SetValue(new Vector2(0,1f/last.Height));
            gpu.Full(id,"DomainErode",BlendState.Opaque);
            guard=gpu.Targets.Guard;scale=new Vector2((float)v.Width/((1<<n)*guard.Width),(float)v.Height/((1<<n)*guard.Height));

            bright=gpu.Target(BufV2.Bright);gpu.Bind(BufV2.Bright);p["InputTex"].SetValue(gpu.Target(BufV2.OwnedHdr));
            p["GuardTex"].SetValue(guard);p["GuardScale"].SetValue(scale);
            p["ThresholdKnee"].SetValue(new Vector2(threshold,threshold*.4f));gpu.Full(id,"Bright",BlendState.Opaque);
            last=bright;
            for(int i=0;i<n;i++){
                gpu.Bind(BufV2.Down,i);p["InputTex"].SetValue(last);p["Texel"].SetValue(Pitch(last));
                gpu.Full(id,"Down",BlendState.Opaque);last=gpu.Target(BufV2.Down,i);
            }
            // Independent Up targets. A convex running average of progressively wider kernels; K(1)=1.
            gpu.Copy(last,gpu.Target(BufV2.Up,n-1));last=gpu.Target(BufV2.Up,n-1);
            for(int i=n-2;i>=0;i--){
                gpu.Bind(BufV2.Up,i);p["InputTex"].SetValue(last);p["OtherTex"].SetValue(gpu.Target(BufV2.Down,i));
                p["Texel"].SetValue(Pitch(last));p["LevelWeight"].SetValue((float)(n-1-i)/(n-i));
                gpu.Full(id,"Up",BlendState.Opaque);last=gpu.Target(BufV2.Up,i);
            }spread=last;
        }
        gpu.Bind(BufV2.Display);
        p["InputTex"].SetValue(gpu.Target(BufV2.OwnedHdr)); p["OtherTex"].SetValue(spread);p["BrightTex"].SetValue(bright);
        p["NativeTex"].SetValue(gpu.Target(BufV2.NativeLit));p["MaskTex"].SetValue(gpu.Target(BufV2.CabMask));
        p["GuardTex"].SetValue(guard);p["GuardScale"].SetValue(scale);p["OutputSize"].SetValue(new Vector2(v.Width,v.Height));
        p["EvBloom"].SetValue(new Vector2(ev,bloom?beta:0));
        p["DitherSeed"].SetValue(0f); // Frame-invariant, including pause and paired captures.
        gpu.Full(id,"Finish",BlendState.Opaque);
    }
}
#endif
