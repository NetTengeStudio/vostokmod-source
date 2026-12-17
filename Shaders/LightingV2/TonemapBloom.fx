#include "CommonColor.fxh"
#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

struct InV { float3 Position:POSITION0; float2 UV:TEXCOORD0; };
struct Pixel { float4 Position:SV_POSITION; float2 UV:TEXCOORD0; };
Pixel QuadVS(InV i) { Pixel o; o.Position=float4(i.Position,1); o.UV=i.UV; return o; }

texture InputTex;
sampler InputS : register(s0) = sampler_state { Texture=<InputTex>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; AddressW=CLAMP; };
texture OtherTex;
sampler OtherS : register(s1) = sampler_state { Texture=<OtherTex>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; AddressW=CLAMP; };
texture BrightTex;
sampler BrightS : register(s2) = sampler_state { Texture=<BrightTex>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; AddressW=CLAMP; };
texture AirTex;
sampler AirS : register(s3) = sampler_state { Texture=<AirTex>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; AddressW=CLAMP; };
texture NativeTex;
sampler NativeS : register(s4) = sampler_state { Texture=<NativeTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; AddressW=CLAMP; };
texture MaskTex;
sampler MaskS : register(s5) = sampler_state { Texture=<MaskTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; AddressW=CLAMP; };
texture GuardTex;
sampler GuardS : register(s6) = sampler_state { Texture=<GuardTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; AddressW=CLAMP; };

texture MaterialTex;
sampler MaterialS : register(s7) = sampler_state { Texture=<MaterialTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; AddressW=CLAMP; };

float2 ThresholdKnee,Texel,EvBloom,GuardScale,OutputSize,SrcSize,DstSize,StepUv;
float LevelWeight,DitherSeed;

float4 CopyPS(Pixel i):COLOR0 { return tex2D(InputS,i.UV); }
float4 ComposePS(Pixel i):COLOR0 {
    float4 air=tex2D(AirS,i.UV); float t=1-saturate(air.a);
    return float4(min(64000,max(0,tex2D(InputS,i.UV).rgb)*t+max(0,air.rgb)),t);
}
// Conservative clearance certificates, independent of luminance. Every full-resolution
// texel in an odd-sized tile is included. Closed interior, partial ownership, windows
// and uncertain edges veto bloom; actual scattering/direct through glass remain intact.
float2 ClearDomain(float2 uv) {
    float4 m=tex2D(MaskS,uv);
    float material=floor(255*tex2D(MaterialS,uv).a+.5);
    float permitted=(m.g==0 && m.b==0 && m.a==1)?1:0;
    return permitted*float2(m.r==0&&material==0, m.r==1 && (material==3 || material==4));
}
float4 DomainSeedPS(Pixel i):COLOR0 {
    float2 uv=(2*floor(i.UV*DstSize)+.5)/SrcSize, e=1/SrcSize;
    float2 ok=min(min(ClearDomain(uv),ClearDomain(uv+float2(e.x,0))),
                  min(ClearDomain(uv+float2(0,e.y)),ClearDomain(uv+e)));
    return float4(ok,0,0);
}
float4 DomainDownPS(Pixel i):COLOR0 {
    float2 uv=(2*floor(i.UV*DstSize)+.5)/SrcSize,e=1/SrcSize;
    float2 ok=min(min(tex2D(GuardS,uv).rg,tex2D(GuardS,uv+float2(e.x,0)).rg),
                  min(tex2D(GuardS,uv+float2(0,e.y)).rg,tex2D(GuardS,uv+e).rg));
    return float4(ok,0,0);
}
float4 DomainErodePS(Pixel i):COLOR0 {
    float2 ok=tex2D(GuardS,i.UV).rg;
    // 6 terminal tile radii in each dimension conservatively cover all filter
    // supports: <4*2^levels + ceil/normalized-grid slop (<2 more tiles).
    [unroll] for(int j=1;j<=6;++j) ok=min(ok,min(tex2D(GuardS,i.UV+StepUv*j).rg,tex2D(GuardS,i.UV-StepUv*j).rg));
    return float4(ok,0,0);
}
float Guard(float2 uv) { float2 g=tex2D(GuardS,uv*GuardScale).rg;return max(g.r,g.g); }
float4 BrightPS(Pixel i):COLOR0 {
    float3 q=max(0,tex2D(InputS,i.UV).rgb); float y=V2Luma(q);
    float k=max(1e-5,ThresholdKnee.y), s=clamp(y-ThresholdKnee.x+k,0,2*k);
    float e=saturate(max(y-ThresholdKnee.x,s*s/(4*k))/max(1e-8,y));
    return float4(q*e*Guard(i.UV),0);
}
float4 DownPS(Pixel i):COLOR0 {
    float2 h=.5*Texel;
    float3 sum=tex2D(InputS,i.UV+float2(-h.x,-h.y)).rgb+tex2D(InputS,i.UV+float2(h.x,-h.y)).rgb
              +tex2D(InputS,i.UV+float2(-h.x,h.y)).rgb+tex2D(InputS,i.UV+h).rgb;
    return float4(sum*.25,0);
}
float4 UpPS(Pixel i):COLOR0 {
    float2 t=Texel*.5;
    float3 sum=tex2D(InputS,i.UV-float2(t.x,0)).rgb+tex2D(InputS,i.UV+float2(t.x,0)).rgb
              +tex2D(InputS,i.UV-float2(0,t.y)).rgb+tex2D(InputS,i.UV+float2(0,t.y)).rgb;
    return float4(lerp(tex2D(OtherS,i.UV).rgb,.25*sum,saturate(LevelWeight)),0);
}
float4 FinishPS(Pixel i):COLOR0 {
    float4 n=tex2D(NativeS,i.UV), q=tex2D(InputS,i.UV);
    if (tex2D(MaskS,i.UV).a==0) return n;
    float beta=saturate(EvBloom.y)*Guard(i.UV);
    float3 d=max(0,q.rgb+beta*(tex2D(OtherS,i.UV).rgb-tex2D(BrightS,i.UV).rgb));
    float t=saturate(q.a); if (t==1 && max(d.r,max(d.g,d.b))==0) return n;
    float3 b=V2Decode(n.rgb)*t, outLinear=V2AddLight(b,exp2(clamp(EvBloom.x,-4,4))*d);
    float3 c=V2Encode(outLinear);
    // Pair-opposite blue-ish noise, locked to native pixel/seed. An unpaired last
    // column gets 0. No perturbation of n's original bytes where optics did nothing.
    float2 xy=floor(i.UV*OutputSize);
    float hash=frac(52.9829189*frac(dot(float2(floor(xy.x*.5),xy.y)+DitherSeed,float2(.06711056,.00583715))));
    float noise=(.49/255.0)*(2*hash-1)*(1-2*fmod(xy.x,2));
    if (xy.x+1==OutputSize.x && fmod(OutputSize.x,2)>0) noise=0;
    c+=noise*float3(outLinear.r!=b.r || t!=1,outLinear.g!=b.g || t!=1,outLinear.b!=b.b || t!=1);
    if (t==1) c=float3(outLinear.r==b.r?n.r:c.r,outLinear.g==b.g?n.g:c.g,outLinear.b==b.b?n.b:c.b);
    return float4(saturate(c),n.a);
}
technique Copy { pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE CopyPS(); } }
technique ComposeHdr { pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE ComposePS(); } }
technique Bright { pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE BrightPS(); } }
technique Down { pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE DownPS(); } }
technique Up { pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE UpPS(); } }
technique Finish { pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE FinishPS(); } }
technique DomainSeed { pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE DomainSeedPS(); } }
technique DomainDown { pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE DomainDownPS(); } }
technique DomainErode { pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE DomainErodePS(); } }
