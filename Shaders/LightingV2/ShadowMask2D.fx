// Polar coordinates are receiver minus emitter in station metres, +Y up. The angular
// atlas contains sectors, NOT interpolable depth. Shared by surface, diagnostic and air.
#ifndef VOSTOK_POLAR_FUNCTIONS
#define VOSTOK_POLAR_FUNCTIONS
float4 V2Sector(sampler2D atlas, float turn, float4 row) {
    float centre = (floor(frac(turn) / row.y) + 0.5) * row.y;
    return tex2Dlod(atlas, float4(centre, row.x, 0, 0));
}
float V2Crossing(float4 sector, float nr) {
    return (sector.g < 1.0 && nr >= sector.g) ? saturate(sector.b) : 0.0;
}
float V2Visibility(sampler2D atlas, float2 delta, float range, float4 row, float3 maskRGB, float lampSide) {
    float d = length(delta);
    if (range <= 0.0 || d >= range || row.y <= 0.0 || row.w < 1.0) return 0.0;
    float nr = d / range;
    float turn = d > 1e-6 ? atan2(delta.y,delta.x) * 0.15915494309 : 0.0;
    float4 mid = V2Sector(atlas,turn,row);
    if (mid.a < 0.5) return 0.0;
    // At a mixed edge the subpixels retain independent domains; never interpolate
    // IDs or allow an exterior-side tap to masquerade as proof of a cab aperture.
    float cab = saturate(maskRGB.g);
    float exterior = saturate(1.0 - maskRGB.r - cab - maskRGB.b);
    float crossShare = lampSide > 0.5 ? exterior : cab;
    float airSame = lampSide > 0.5 ? cab : exterior;
    float centreOpen = (mid.r > nr) ? 1.0 : 0.0;
    // A neighbouring free ray never turns the interior of a known opaque
    // polygon into a lit surface. Only the directly incident boundary can reflect.
    float sameShare = airSame + saturate(maskRGB.r + maskRGB.b) * centreOpen;
    float proof = centreOpen * V2Crossing(mid,nr);
    // A small blocker search is separate from the 2/3/5/7 visibility taps. Estimate
    // the actual receiving-side penumbra width in metres, not a constant screen blur.
    float search = min(0.25, atan2(row.z,max(0.04,0.25*d))*0.15915494309);
    float leftR = V2Sector(atlas,turn-search,row).r;
    float rightR = V2Sector(atlas,turn+search,row).r;
    float blocker = min(mid.r,min(leftR,rightR))*range;
    float penumbra = max(row.z,0.0)*max(d-blocker,0.0)/max(blocker,0.04);
    float angular = atan2(penumbra,max(d,0.00001))*0.15915494309;
    float accum = 0.0;
    float n = clamp(row.w,1.0,7.0);
    [loop] for (int k=0;k<7;++k) {
        if (k >= n) break;
        float offset = (2.0*(k+0.5)/n-1.0)*angular;
        float4 hit = V2Sector(atlas,turn+offset,row);
        float free = (hit.a > 0.5 && nr < hit.r) ? 1.0 : 0.0;
        float through = V2Crossing(hit,nr);
        float same = hit.g < 1.0 && nr >= hit.g ? through : 1.0;
        accum += free*(sameShare*same + crossShare*min(proof,through));
    }
    return saturate(accum/n);
}
#endif
#ifndef VOSTOK_POLAR_FUNCTIONS_ONLY
#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif
float4x4 WorldToClip;
float2 Uv00, UvDu, UvDv;
float4 ZoneLbrt, Payload, LampPosRange, AtlasRow;
float3 FaceN, Tangent;
float DebugSide;
texture SampleLoTex, SampleHiTex, NormalTex, RegionTex, PolarTex;
sampler SampleLo : register(s0) = sampler_state { Texture=<SampleLoTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler SampleHi : register(s1) = sampler_state { Texture=<SampleHiTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler NM : register(s0) = sampler_state { Texture=<NormalTex>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler Region : register(s1) = sampler_state { Texture=<RegionTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler Polar : register(s2) = sampler_state { Texture=<PolarTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=WRAP; AddressV=CLAMP; };

struct Vertex { float3 p:POSITION0; float2 uv:TEXCOORD0; };
struct Varying { float4 p:SV_POSITION; float2 uv:TEXCOORD0; };
Varying ScreenVS(Vertex v) { Varying o; o.p=float4(v.p,1); o.uv=v.uv; return o; }
Varying WorldVS(Vertex v) { Varying o; o.p=mul(float4(v.p,1),WorldToClip); o.uv=v.uv; return o; }

float4 MaskPS(Varying i):COLOR0 {
    // One subpixel, last material wins (air, cab, glass, opaque priority). Bound colour
    // write mask selects a single channel. Alpha here is SAMPLE 4/8, not ownership yet.
    float code=dot(Payload.rgb,float3(1,2,3))*saturate(Payload.w)/3.0;
    return float4(code,code,code,code);
}
float CountCode(float4 a,float4 b,float code) {
    return dot(1.0-step(0.5,abs(a-code)),float4(1,1,1,1))+dot(1.0-step(0.5,abs(b-code)),float4(1,1,1,1));
}
float4 ZonePS(Varying i):COLOR0 {
    float2 p=Uv00+i.uv.x*UvDu+i.uv.y*UvDv;
    float2 edge=min(p-ZoneLbrt.xy,ZoneLbrt.zw-p);
    float owner=smoothstep(0.0,0.35,min(edge.x,edge.y));
    float4 a=floor(tex2D(SampleLo,i.uv)*3.0+0.5), b=floor(tex2D(SampleHi,i.uv)*3.0+0.5);
    return float4(float3(CountCode(a,b,1.0),CountCode(a,b,2.0),CountCode(a,b,3.0))*0.125,owner);
}
float2 EncodeXY(float2 n) { return (128.0+n*lerp(128.0,127.0,step(0.0,n)))/255.0; }
float4 NormalPS(Varying i):COLOR0 {
    float3 face=normalize(FaceN);
    float3 t=normalize(Tangent-dot(Tangent,face)*face);
    float3 b=cross(face,t)*Payload.w;
    float3 sampleN=tex2D(NM,i.uv).xyz;
    float2 xy=sampleN.xy*255.0-128.0;
    xy/=lerp(128.0,127.0,step(0.0,xy));
    float3 mapped=t*xy.x+b*xy.y+face*(2.0*sampleN.z-1.0);
    // The exported XY format stores the positive hemisphere. A bad normal texel
    // becomes the flat receiver; no-map surfaces are exactly (128,128) in Color.
    mapped.z=max(0.0,mapped.z);
    mapped=dot(mapped,mapped)>1e-8 ? normalize(mapped) : float3(0,0,1);
    float3 n=Payload.z>0.5 ? mapped : float3(0,0,1);
    return float4(EncodeXY(n.xy),saturate(Payload.y),Payload.x);
}
float4 DebugPS(Varying i):COLOR0 {
    float4 mask=tex2D(Region,i.uv);
    float2 d=Uv00+i.uv.x*UvDu+i.uv.y*UvDv-LampPosRange.xy;
    float vis=V2Visibility(Polar,d,LampPosRange.w,AtlasRow,mask.rgb,DebugSide);
    vis*=step(length(float3(d,LampPosRange.z)),LampPosRange.w);
    return float4(vis*mask.a,mask.gba);
}
technique Zone { pass P0 { VertexShader=compile VS_PROFILE ScreenVS(); PixelShader=compile PS_PROFILE ZonePS(); } }
technique MaskGeometry { pass P0 { VertexShader=compile VS_PROFILE WorldVS(); PixelShader=compile PS_PROFILE MaskPS(); } }
technique NormalGeometry { pass P0 { VertexShader=compile VS_PROFILE WorldVS(); PixelShader=compile PS_PROFILE NormalPS(); } }
technique ShadowDebug { pass P0 { VertexShader=compile VS_PROFILE ScreenVS(); PixelShader=compile PS_PROFILE DebugPS(); } }
#endif
