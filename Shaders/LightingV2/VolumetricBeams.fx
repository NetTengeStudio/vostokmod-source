// Lighting V2: camera-parallel participating medium in LOCAL metres. No native light/LOS input.
#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif
#define VOSTOK_POLAR_FUNCTIONS_ONLY
#include "ShadowMask2D.fx"
#undef VOSTOK_POLAR_FUNCTIONS_ONLY

float2 Uv00, UvDu, UvDv, HalfTexel;
float4 WeatherMap, GustMap, WeatherWindow, GustWindow, MediumOptics, WindPhase;
float4 LampPosRange, LampAxisCone, LampPowerSide, AtlasRow, March;
float3 SkyRgb;
texture RegionTex, PolarTex, WeatherTex, GustTex, HalfTex;
sampler RegionSampler : register(s0) = sampler_state { Texture=<RegionTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler PolarSampler : register(s1) = sampler_state { Texture=<PolarTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=WRAP; AddressV=CLAMP; };
sampler WeatherSampler : register(s2) = sampler_state { Texture=<WeatherTex>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler GustSampler : register(s3) = sampler_state { Texture=<GustTex>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
sampler HalfSampler : register(s4) = sampler_state { Texture=<HalfTex>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
struct QuadIn { float3 Position : POSITION0; float2 Uv : TEXCOORD0; };
struct QuadOut { float4 Position : SV_POSITION; float2 Uv : TEXCOORD0; };
QuadOut QuadVS(QuadIn i) { QuadOut o; o.Position=float4(i.Position,1); o.Uv=i.Uv; return o; }
float2 World(float2 uv) { return Uv00+uv.x*UvDu+uv.y*UvDv; }
float Cross2(float2 a,float2 b) { return a.x*b.y-a.y*b.x; }
float2 ScreenDelta(float2 d) {
    float det=Cross2(UvDu,UvDv);
    // Host rejects singular views; guard very small legal scales without changing the handedness.
    return float2(Cross2(d,UvDv),Cross2(UvDu,d))/(abs(det)>1e-12?det:(det<0?-1e-12:1e-12));
}
float4 Region(float2 uv) { return tex2Dlod(RegionSampler,float4(uv,0,0)); }
// R,G,B are exclusive subpixel fractions. A verified pane can transmit a view of outside air;
// a room/cab itself is not a measured interior aerosol volume. Never flood steel or cab air.
float Exterior(float4 m) { return saturate(1-m.r-m.g); }
float IsAir(float4 m) { return step(.5/255.0,min(Exterior(m),m.a)); }
float SameSide(float4 a,float4 b) {
    float2 sideA=step(.5,a.gb), sideB=step(.5,b.gb);
    return IsAir(b)*(1-saturate(dot(abs(sideA-sideB),float2(1,1))));
}
float Support(float2 dstUv,float4 dst,float2 deltaWorld) {
    float2 u=dstUv+ScreenDelta(deltaWorld);
    // Outside the observed screen we have no geometry certificate for this field sample.
    float inside=step(0,min(min(u.x,u.y),min(1-u.x,1-u.y)));
    return inside*SameSide(dst,Region(u))*SameSide(dst,Region((dstUv+u)*.5));
}
// Hardware LC is deliberate; explicitly read its texel CENTRES, then normalize the remaining
// four continuous samples after testing each projected side. No floor(min) of a density.
float3 SideField(sampler2D field,float2 p,float2 screen,float4 dst,float4 map,float4 window,float3 none) {
    float2 q=p*map.xy+map.zw, halfPitch=.5*window.xy;
    if (min(min(q.x,q.y),min(window.z-q.x,window.w-q.y))<0) return none;
    float2 uv=clamp(q,halfPitch,window.zw-halfPitch), t=uv/window.xy-.5;
    float2 first=(floor(t)+.5)*window.xy, f=frac(t);
    float3 accum=0; float total=0;
    [unroll] for (int j=0;j<4;j++) {
        float2 offset=float2(j-2*(j/2),j/2);
        float2 tap=clamp(first+offset*window.xy,halfPitch,window.zw-halfPitch);
        float2 w=lerp(1-f,f,offset);
        float support=w.x*w.y*Support(screen,dst,(tap-q)/map.xy);
        accum+=tex2Dlod(field,float4(tap,0,0)).rgb*support; total+=support;
    }
    return total>1e-6?accum/max(total,1e-6):none;
}
// First 1/4 of H (nominally 1.5 m) is the foreground veil; last 3/4 the action slab.
// A wind-transported depth partition shifts drifting/fine mass BETWEEN the two slabs, not
// between screen pixels in a uniform column. Gust = clamp(0.5 * local/reference speed,0,1).
float2 Densities(float2 p,float2 uv,float4 m) {
    float3 w=saturate(SideField(WeatherSampler,p,uv,m,WeatherMap,WeatherWindow,float3(0,0,0)));
    float gust=saturate(SideField(GustSampler,p,uv,m,GustMap,GustWindow,float3(.5,0,0)).r);
    float drift=saturate(WindPhase.z), fall=saturate(WindPhase.w);
    float sigma=max(0,MediumOptics.x)*w.r*(.75+.50*gust)*
        (1+.20*fall+.32*drift+.70*w.g+1.25*w.b);
    float ribbon=sin(.095*p.x+WindPhase.x+.42*sin(.13*p.y+WindPhase.y));
    float transfer=(.58*w.b+.22*w.g+.15*drift)*(.65+.35*ribbon);
    return sigma*float2(1+transfer,1-transfer/3);
}
float Hg(float g,float mu) {
    g=clamp(g,-.85,.85); float d=max(.0225,1+g*g-2*g*clamp(mu,-1,1));
    return .07957747155*(1-g*g)/(d*sqrt(d));
}
float4 MediumPS(QuadOut i) : COLOR0 {
    float4 m=Region(i.Uv); if (IsAir(m)<.5) return 0;
    float2 p=World(i.Uv), s=Densities(p,i.Uv,m);
    float tau=max(0,MediumOptics.w)*dot(s,float2(.25,.75));
    float alpha=1-exp(-min(40,tau));
    // A broad sky hemisphere, plus a small forward lobe; incident radiance is linear.
    float dome=.84+.16*12.56637061*Hg(MediumOptics.z,.25);
    float3 scatter=max(0,SkyRgb)*(saturate(MediumOptics.y)*dome*alpha);
    return float4(scatter,alpha);
}
float Ign(float2 cell) { return frac(52.9829189*frac(dot(cell,float2(.06711056,.00583715)) + March.y)); }
float4 BeamPS(QuadOut i) : COLOR0 {
    // All fragments compute the physical pixel footprint before control flow. This is coverage AA,
    // not a texture lookup with derivatives in a divergent loop.
    float2 p=World(i.Uv), dpdx=ddx(p), dpdy=ddy(p);
    float4 m=Region(i.Uv); if (IsAir(m)<.5) return 0;
    float2 delta=p-LampPosRange.xy;
    float range=LampPosRange.w, H=MediumOptics.w;
    float nearZ=clamp(March.z,0,max(0,H)), farZ=clamp(March.w,nearZ,max(0,H));
    float n=clamp(floor(March.x+.5),0,12);
    if (range<=0 || farZ<=nearZ || n<1 || dot(delta,delta)>=range*range) return 0;
    // Parallel sight rays keep XY fixed. All Z substeps hit the SAME 2-D extruded polar
    // blockers/windows. Hoist this invariant; 3D distance, cone and HG still vary per sample.
    float vis=V2Visibility(PolarSampler,delta,range,AtlasRow,m.rgb,LampPowerSide.w);
    if (vis<=0) return 0;
    float2 s=Densities(p,i.Uv,m);
    float ds=(farZ-nearZ)/n, cut=.25*H;
    // Stable station-local interleaved gradient noise; no frame index or render-call time.
    float2 lattice=p*4, cell=floor(lattice), f=frac(lattice);
    f=f*f*(3-2*f);
    float jitter=lerp(lerp(Ign(cell),Ign(cell+float2(1,0)),f.x),
                      lerp(Ign(cell+float2(0,1)),Ign(cell+1),f.x),f.y);
    float T=exp(-min(40,min(nearZ,cut)*s.x+max(0,nearZ-cut)*s.y)), sum=0;
    float radius=max(.04,AtlasRow.z), g=clamp(MediumOptics.z,-.85,.85);
    [loop] for (int k=0;k<12;k++) {
        if (k>=n) break;
        float za=nearZ+k*ds, zb=za+ds, front=clamp(cut-za,0,ds);
        float stepT=exp(-min(40,s.x*front+s.y*(ds-front)));
        float z=lerp(za,zb,jitter), dz=z-LampPosRange.z;
        float r2=dot(delta,delta)+dz*dz, r=sqrt(max(0,r2));
        float3 incident=float3(delta,dz)/max(.0001,r);
        float edge=max(0,1-pow(min(1,r/range),4));
        float radiance=edge*edge/(r2+radius*radius);
        float cosine=dot(incident.xy,LampAxisCone.xy);
        float2 angularGradient=(LampAxisCone.xy-incident.xy*cosine)/max(radius,r);
        float angularFootprint=.5*(abs(dot(angularGradient,dpdx))+abs(dot(angularGradient,dpdy)));
        float outer=LampAxisCone.w-angularFootprint, inner=LampAxisCone.z+angularFootprint;
        float cone=LampAxisCone.w<=-.9999?1:(inner-outer>1e-5?smoothstep(outer,inner,cosine):step(outer,cosine));
        // Camera lies at near Z, so the scattered ray points towards -Z.
        sum+=T*(1-stepT)*radiance*cone*Hg(g,-incident.z);
        T*=stepT;
    }
    float3 result=max(0,LampPowerSide.rgb)*(sum*vis*saturate(MediumOptics.y));
    // Equal scalar only; cap the per-emitter FP16 scatter without recolouring it. Alpha is untouched.
    return float4(result*min(1,2048/max(.001,max(result.r,max(result.g,result.b)))),0);
}
float4 ReconstructPS(QuadOut i) : COLOR0 {
    float4 centre=Region(i.Uv); float coverage=Exterior(centre)*centre.a;
    if (coverage<=0) return 0;
    float2 h=i.Uv/HalfTexel-.5, f=frac(h), first=(floor(h)+.5)*HalfTexel;
    float4 accum=0; float total=0;
    [unroll] for(int j=0;j<4;j++) {
        float2 offset=float2(j-2*(j/2),j/2);
        float2 tap=clamp(first+offset*HalfTexel,.5*HalfTexel,1-.5*HalfTexel);
        float2 w=lerp(1-f,f,offset);
        float4 side=Region(tap);
        float support=w.x*w.y*SameSide(centre,side)*SameSide(centre,Region((i.Uv+tap)*.5));
        // Continuously reduce support near changing fractional glass/steel coverage, separately
        // from the hard class veto above. A constant field stays constant on the same side.
        support/=1+4*abs(Exterior(centre)-Exterior(side))+4*abs(centre.b-side.b);
        accum+=support*tex2Dlod(HalfSampler,float4(tap,0,0)); total+=support;
    }
    // No certified neighbour (including a sub-half-pixel hole) = no exterior infusion.
    return total>1e-6?accum*(coverage/max(1e-6,total)):0;
}
technique Medium { pass P0 { VertexShader=compile VS_PROFILE QuadVS(); PixelShader=compile PS_PROFILE MediumPS(); } }
technique Beam { pass P0 { VertexShader=compile VS_PROFILE QuadVS(); PixelShader=compile PS_PROFILE BeamPS(); } }
technique Reconstruct { pass P0 { VertexShader=compile VS_PROFILE QuadVS(); PixelShader=compile PS_PROFILE ReconstructPS(); } }
