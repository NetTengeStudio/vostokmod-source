#define VOSTOK_POLAR_FUNCTIONS_ONLY
#include "ShadowMask2D.fx"
#undef VOSTOK_POLAR_FUNCTIONS_ONLY
#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif
float2 Uv00, UvDu, UvDv;
float4 LampPosRange, LampAxisCone, LampPowerSide, AtlasRow;
texture AlbedoTex, NormalTex, RegionTex, PolarTex;
sampler Albedo : register(s0) = sampler_state { Texture=<AlbedoTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler NormalMat : register(s1) = sampler_state { Texture=<NormalTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler Region : register(s2) = sampler_state { Texture=<RegionTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler Polar : register(s3) = sampler_state { Texture=<PolarTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=WRAP; AddressV=CLAMP; };
struct Vertex { float3 p:POSITION0; float2 uv:TEXCOORD0; };
struct Varying { float4 p:SV_POSITION; float2 uv:TEXCOORD0; };
Varying ScreenVS(Vertex v) { Varying o; o.p=float4(v.p,1); o.uv=v.uv; return o; }
float FromSrgb(float c) { return c<=0.04045 ? c/12.92 : pow((c+0.055)/1.055,2.4); }
// Small deterministic facets pinned to station metres, not screen pixels or frame time.
// No added emissive term: both dielectric and microfacet shares spend the same incident light.
float Facet(float2 p, float3 H, float material) {
    if (material!=3.0 && material!=4.0) return 0.0;
    float2 cell=floor(p*9.0);
    float2 n=frac(cell*float2(0.1031,0.11369));
    n+=dot(n,n.yx+19.19);
    float seed=frac(n.x*n.y*0.973);
    float2 tilt=(frac(float2(13.71,7.91)*seed)-0.5)*1.1;
    float3 facetN=normalize(float3(tilt,1));
    return step(0.965,seed)*pow(saturate(dot(facetN,H)),64.0);
}
float4 LightPS(Varying i):COLOR0 {
    float4 mask=tex2D(Region,i.uv);
    float2 p=Uv00+i.uv.x*UvDu+i.uv.y*UvDv;
    float2 delta=p-LampPosRange.xy;
    float d2=dot(delta,delta)+LampPosRange.z*LampPosRange.z;
    float R=LampPosRange.w;
    if (R<=0.0 || d2>=R*R || mask.a<=0.0) return 0;
    float r0=max(0.04,AtlasRow.z);
    float rr=d2/(R*R), w=max(0.0,1.0-rr*rr);
    float attenuation=(w*w)/(d2+r0*r0);
    float aim=dot(delta,LampAxisCone.xy)*rsqrt(max(dot(delta,delta),1e-10));
    float cone=1.0;
    if (LampAxisCone.w>-0.99999 && dot(delta,delta)>1e-10) {
        float width=LampAxisCone.z-LampAxisCone.w;
        cone=width>1e-5 ? smoothstep(LampAxisCone.w,LampAxisCone.z,aim) : step(LampAxisCone.w,aim);
    }
    float vis=V2Visibility(Polar,delta,R,AtlasRow,mask.rgb,LampPowerSide.w);
    float4 nm=tex2D(NormalMat,i.uv);
    float2 xy=nm.rg*255.0-128.0; xy/=lerp(128.0,127.0,step(0.0,xy));
    float3 N=normalize(float3(xy,sqrt(saturate(1.0-dot(xy,xy)))));
    float3 L=d2>1e-10 ? float3(-delta,LampPosRange.z)*rsqrt(max(d2,1e-10)) : float3(0,0,1);
    float3 H=normalize(L+float3(0,0,1));
    float ndl=saturate(dot(N,L)), rough=clamp(nm.b,0.045,1.0), mat=floor(nm.a*255.0+0.5);
    float baseF=mat==1.0 ? 0.12 : (mat==4.0 || mat==2.0 ? 0.035 : 0.025);
    float fres=baseF+(1.0-baseF)*pow(1.0-saturate(dot(L,H)),5.0);
    // Flat untagged/air pixels can contain actual sprites in SceneAlbedo; they receive
    // diffuse light but have neither an invented specular normal nor sky/air microglints.
    if (mat==0.0 || mat==6.0) fres=0.0;
    float spec=pow(saturate(dot(N,H)),lerp(80.0,3.0,rough*rough));
    float reflect=saturate(spec+(1.0-spec)*Facet(p,H,mat));
    float3 s=tex2D(Albedo,i.uv).rgb;
    float3 rho=float3(FromSrgb(s.r),FromSrgb(s.g),FromSrgb(s.b));
    float3 outgoing=LampPowerSide.rgb*(attenuation*cone*vis*mask.a*ndl)*
                    (rho*(1.0-fres)+fres*reflect)*0.31830988618;
    // Scale all channels together, keep LED hue at the storage guard even on an
    // extreme input. 16*1024 leaves finite half-float headroom for optical composition.
    return float4(outgoing*(1024.0/max(1024.0,max(outgoing.r,max(outgoing.g,outgoing.b)))),0);
}
technique Light { pass P0 { VertexShader=compile VS_PROFILE ScreenVS(); PixelShader=compile PS_PROFILE LightPS(); } }
