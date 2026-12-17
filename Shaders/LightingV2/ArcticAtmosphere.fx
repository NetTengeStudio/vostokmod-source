// Safe background only, behind the engine's playable geometry. Never read or replace native LOS.
#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif
float2 Uv00,UvDu,UvDv;
float4 ZoneLbrt,SkyState,WindPhase,SkyAir;
texture SkyTex;
sampler SkySampler : register(s0) = sampler_state { Texture=<SkyTex>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP; };
struct QuadIn { float3 Position : POSITION0; float2 Uv : TEXCOORD0; };
struct QuadOut { float4 Position : SV_POSITION; float2 Uv : TEXCOORD0; };
QuadOut QuadVS(QuadIn i) { QuadOut o; o.Position=float4(i.Position,1); o.Uv=i.Uv; return o; }
float EncodeSky(float x) { x=saturate(x); return x<=.0031308?12.92*x:1.055*pow(x,1.0/2.4)-.055; }
// Smooth periodic water/ice columns. All harmonics are integer in each advected
// angle, so reducing the two double wind coordinates modulo tau never makes a seam.
float CloudColumn(float2 phase) {
    float2 w=phase+float2(.75*sin(phase.y)+.27*sin(phase.x-phase.y),.56*sin(phase.x));
    float low=.50+.19*sin(w.x+.63*sin(w.y))+.16*cos(w.y-.72*cos(w.x))+.09*sin(w.x-w.y);
    float mid=.5+.5*sin(2*w.x+w.y+.68*cos(2*w.y-w.x));
    float ice=.5+.5*cos(3*w.x-2*w.y+1.18*sin(w.x+w.y));
    return saturate(.72*low+.18*mid+.10*ice);
}
float4 SkyPS(QuadOut i) : COLOR0 {
    float2 p=Uv00+i.Uv.x*UvDu+i.Uv.y*UvDv;
    float2 edge=min(p-ZoneLbrt.xy,ZoneLbrt.zw-p);
    float zone=smoothstep(0,.35,min(edge.x,edge.y));
    // Physical height above the measured station skyline, not normalized screen Y.
    // This angular panorama is for SAFE SKY ONLY. Horizon is tied to the measured skyline;
    // a camera roll rotates it, whereas zoom does not turn the sky into a flat screen gradient.
    float eyeY=(Uv00+.5*(UvDu+UvDv)).y, vfov=.76;
    float elevation=.17+atan((eyeY-SkyAir.x)/250)+atan((p.y-eyeY)*2*tan(.5*vfov)/max(.001,length(UvDv)));
    // Relative tangent path through a spherical 8 km air shell on a 6371 km planet, using
    // the stable conjugate form. Low elevation accumulates a much longer scattering column.
    float sinElev=max(0,sin(elevation)), h2=.002512;
    float airMass=(1+sqrt(1+h2))/(sqrt(sinElev*sinElev+h2)+sinElev);
    float skyTau=.115+.18*saturate(SkyState.z)+min(.14,max(0,SkyAir.z)*1.8);
    float zenith=exp(-max(0,airMass-1)*skyTau);
    float day=smoothstep(-.075,.24,SkyState.x), tw=saturate(SkyState.y);
    float cloud=saturate(SkyState.z), snow=saturate(WindPhase.w), drift=saturate(WindPhase.z);
    float3 night=lerp(float3(.018,.026,.051),float3(.002,.006,.020),zenith);
    float3 twilight=lerp(float3(.57,.231,.120),float3(.033,.065,.154),zenith);
    float3 clearDay=lerp(float3(.62,.75,.84),float3(.113,.318,.57),zenith);
    float3 clear=lerp(lerp(night,twilight,tw),clearDay,day);
    float az=.022*p.x+SkyAir.y;
    float oval=.24+.075*sin(az+.2*sin(2*az)+.28*SkyState.w);
    float curtains=exp(-abs(elevation-oval)*13)*smoothstep(.42,.93,.5+.5*sin(7*az+.45*sin(13*az)));
    float arc=exp(-abs(elevation-oval-.095-.04*sin(3*az))*22)*(.35+.65*pow(.5+.5*sin(11*az),3));
    clear+=(float3(.043,.195,.139)*curtains+float3(.046,.015,.086)*arc)*
        saturate(SkyState.w)*(1-tw)*(1-cloud)*(1-cloud);
    float2 advected=float2(.095*p.x+WindPhase.x,.13*p.y+WindPhase.y);
    float low=CloudColumn(advected), high=CloudColumn(float2(advected.x+advected.y,-advected.x+advected.y)+float2(2.31,.84));
    float path=min(5,airMass); // finite distant sheet: no divergence on the horizon
    float cloudTau=cloud*(.07+1.6*cloud)*(.28+1.3*low+.34*high)*(.65+.26*path);
    float Tcloud=exp(-cloudTau);
    // Diffuse overcast sky is brighter toward the zenith, unlike forward horizon haze;
    // a thicker lower stratus absorbs high-deck incident light. These are angular source
    // terms, not another multiplication of the camera's native light, or foreground fog.
    float overcast=(1+2*sinElev)/3;
    float3 stratus=lerp(float3(.006,.010,.020),float3(.52,.58,.64),.25*tw+.75*day)*
        overcast*(.77+.39*high)*(.98-.16*low);
    float3 skyBehindSnow=Tcloud*clear+(1-Tcloud)*stratus;
    float tauSnow=min(24,max(0,SkyAir.z)*(.48*drift+.52*snow)*(.40+.60*low)*
        (8+5*path));
    float Tsnow=exp(-tauSnow);
    float3 snowSky=lerp(float3(.007,.012,.021),float3(.43,.48,.54),.25*tw+.75*day)*
        (.36+.64*overcast)*(.90+.10*high);
    float3 sceneRadiance=max(0,Tsnow*skyBehindSnow+(1-Tsnow)*snowSky)*max(0,SkyAir.w);
    float3 encoded=float3(EncodeSky(sceneRadiance.r),EncodeSky(sceneRadiance.g),EncodeSky(sceneRadiance.b));
    return float4(encoded*zone,zone);
}
float4 PresentSkyPS(QuadOut i) : COLOR0 { return tex2D(SkySampler,i.Uv); }
technique Sky { pass P0 { VertexShader=compile VS_PROFILE QuadVS(); PixelShader=compile PS_PROFILE SkyPS(); } }
technique PresentSky { pass P0 { VertexShader=compile VS_PROFILE QuadVS(); PixelShader=compile PS_PROFILE PresentSkyPS(); } }
