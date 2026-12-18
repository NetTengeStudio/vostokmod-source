// K-4310 cab only. BOV3 colour carries signed Mikk tangent + parity.
// The vinyl, louvres and ducts share the cab probe. They use node 41's UV.x material index.
// UV.y was flipped during export, the tangent frame retains Blender's +Y normal map.
#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 World, ViewProjection;
float4 Cabin;       // daylight, dial feed, heater, ivory paint illumination
float4 Bulb;        // incandescent spectrum and filament heat
float3 Pivot;       // bind centre in XY, glass aperture radius in Z during DialPass
float4 Filaments[12]; // lens centres in the panel frame, intensity in z
float2 PixelSize;    // final HUD texel size
texture Occluders;
texture Radiance;
texture Glow;
sampler DepthSampler : register(s3) = sampler_state { Texture = <Occluders>; MinFilter = POINT; MagFilter = POINT; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP; };
sampler SceneSampler : register(s0) = sampler_state { Texture = <Radiance>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP; };
sampler GlowSampler : register(s1) = sampler_state { Texture = <Glow>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP; };
float3 EyePosition;
texture CabMap;
texture FinishMap;
sampler CabSampler : register(s4) = sampler_state { Texture = <CabMap>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP; };
sampler FinishSampler : register(s5) = sampler_state { Texture = <FinishMap>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = WRAP; AddressV = WRAP; };
texture Paint;
texture Surface;
texture TangentMap;
sampler PaintSampler : register(s0) = sampler_state { Texture = <Paint>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = LINEAR; AddressU = CLAMP; AddressV = CLAMP; };
sampler SurfaceSampler : register(s1) = sampler_state { Texture = <Surface>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = LINEAR; AddressU = CLAMP; AddressV = CLAMP; };
sampler NormalSampler : register(s2) = sampler_state { Texture = <TangentMap>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = LINEAR; AddressU = CLAMP; AddressV = CLAMP; };

struct Input { float4 Pos:POSITION0; float3 N:NORMAL0; float2 UV:TEXCOORD0; float4 T:COLOR0; };
struct Varying {
    float4 Pos:SV_POSITION;
    float3 P:TEXCOORD0;
    float3 N:TEXCOORD1;
    float4 T:TEXCOORD2;
    float2 UV:TEXCOORD3;
    float3 Model:TEXCOORD4;
};
Varying Vertex(Input v) {
    Varying o;
    float4 p=mul(v.Pos,World);
    o.Pos=mul(p,ViewProjection);
    o.P=p.xyz;
    o.N=mul(v.N,(float3x3)World);
    o.T=float4(mul(v.T.xyz*2-1,(float3x3)World),v.T.w*2-1);
    o.UV=v.UV;
    o.Model=v.Pos.xyz;
    return o;
}


// Sheared orthographic light volume, calibrated in metres about the instrument plane.
// Keep the same world pose for the shadow caster and for the visible pass.
static const float3 Window = float3(-.72,.87,1);
float3 lightCoord(float3 p) {
    return float3((p.xy-Window.xy*p.z)*float2(.94,2.1),.5-3*p.z);
}
struct Projected { float4 Pos:SV_POSITION; float Depth:TEXCOORD0; };
Projected Cast(Input v) {
    Projected o;
    float3 q=lightCoord(mul(v.Pos,World).xyz);
    o.Pos=float4(q,1);
    o.Depth=q.z;
    return o;
}
float4 StoreDepth(Projected i):COLOR0 { return i.Depth.xxxx; }
float compareDepth(float2 uv,float depth) {
    return saturate(.5+(tex2D(DepthSampler,uv).r-depth)*390);
}
float visibilityAt(float3 p,float nl) {
    float3 q=lightCoord(p);
    float2 uv=.5+float2(.5,-.5)*q.xy;
    float z=q.z-.0024-.004*(1-nl);
    // Expand the penumbra away from the contact. Needle-to-dial gaps are only a few mm.
    float gap=max(0,z-tex2D(DepthSampler,uv).r);
    float2 d=float2(1.0/1536,1.0/768)*(.96+min(2.6,22*gap));
    float a=compareDepth(uv+d*float2(-.88,-.36),z)+compareDepth(uv+d*float2(.88,.36),z);
    float b=compareDepth(uv+d*float2(-.36,.88),z)+compareDepth(uv+d*float2(.36,-.88),z);
    float c=compareDepth(uv+d*float2(.32,.33),z)+compareDepth(uv-d*float2(.32,.33),z);
    return (a+b+c)/6;
}

float3 heatSource(float3 p) {
    float2 delta=p.xy-float2(.35,-.28);
    return float3(1,.46,.17)*(.1+Cabin.z)/(1+dot(delta,delta)*11);
}
// The closed K-4310 cab is baked from its actual BOV hull and doors with the
// probe at (-3.265,1.575,.49). Project onto the cabin bounds before sampling.
// Two exposures side by side, with a prefiltered copy in the lower half.
float3 cabReflection(float3 r,float3 p,float rough) {
    float3 origin=p*float3(.74,.74,.74);
    float3 plane=float3(.49,-.13,.49)+(step(0,r)*2-1)*float3(1.04,.68,.73);
    float3 ray=(plane-origin)*(step(0,r)*2-1)/max(.0001,abs(r));
    float3 d=normalize(origin+r*min(ray.x,min(ray.y,ray.z)));
    float2 uv=float2(.5-atan2(d.x,d.z)*.15915494,.5-asin(clamp(d.y,-.99999,.99999))*.31830989);
    uv=clamp(uv,float2(.001,.002),float2(.999,.998))*.5;
    float3 day=tex2D(CabSampler,uv).rgb;
    float3 night=tex2D(CabSampler,uv+float2(.5,0)).rgb;
    float3 broad=tex2D(CabSampler,uv+float2(0,.5)).rgb;
    float3 dim=tex2D(CabSampler,uv+.5).rgb;
    float blur=smoothstep(.04,.44,rough);
    float3 a=day*day*(1-blur)+broad*broad*blur;
    float3 b=night*night*(1-blur)+dim*dim*blur;
    return 12*(a*Cabin.x+b*(1-Cabin.x));
}
float3 finishDetail(float3 pos) {
    float2 uv=.5+pos.xy*float2(.78125,-1.5625);
    // Filter subpixel paint structure at small HUD sizes before it perturbs GGX.
    float2 d=min(float2(.001,.002),.25*(abs(ddx(uv))+abs(ddy(uv))));
    float2 e=float2(d.x,-d.y);
    return .25*(tex2D(FinishSampler,uv-d).rgb+tex2D(FinishSampler,uv+d).rgb+
                tex2D(FinishSampler,uv-e).rgb+tex2D(FinishSampler,uv+e).rgb);
}
float3 cabEye(float3 p) { return normalize(EyePosition-p*float3(.74,.74,1)); }
float3 specLobe(float3 n,float3 v,float3 l,float rough,float3 f0) {
    float3 h=normalize(l+v);
    float nv=saturate(dot(n,v)),nl=saturate(dot(n,l)),nh=saturate(dot(n,h));
    float a=rough*rough, a2=a*a, d=nh*nh*(a2-1)+1;
    float distribution=a2/(3.14159*d*d+.00001);
    float k=(rough+1)*(rough+1)*.125;
    float vis=.25/max(.001,(nv*(1-k)+k)*(nl*(1-k)+k));
    float3 f=f0+(1-f0)*pow(1-saturate(dot(v,h)),5);
    return f*distribution*vis*nl;
}
float3 reflectedBulbs(float3 p) {
    // 12 actual thermal states illuminate the surrounding pressed metal.
    float3 c=0;
    [unroll] for (int j=0;j<12;j++) {
        float2 offset=(p.xy-Filaments[j].xy)*37;
        float falloff=saturate(1-dot(offset,offset)*.22);
        float3 tint=(j==1 || j==2) ? float3(.28,.65,.17) : (j<=6 ? float3(1,.34,.06) : float3(.88,.09,.014));
        c+=tint*Filaments[j].z*(falloff*falloff*falloff);
    }
    return c;
}
float4 Enamel(Varying i):COLOR0 {
    float3 pigment=tex2D(PaintSampler,i.UV).rgb;
    float3 orm=tex2D(SurfaceSampler,i.UV).rgb;
    float3 bump=tex2D(NormalSampler,i.UV).xyz*2-1;
    float3 base=pigment*pigment;
    float3 n=normalize(i.N);
    float3 t=normalize(i.T.xyz-n*dot(n,i.T.xyz));
    n=normalize(n*max(.18,bump.z)+.68*(t*bump.x+cross(n,t)*i.T.w*bump.y));
    // Raised paint and bare steel are attached to the part, including moving grips.
    float3 f=finishDetail(i.Model);
    float enamel=(1-smoothstep(.35,.74,orm.b))*smoothstep(.07,.20,orm.b)*(1-step(.001,Cabin.w));
    float exposureMask=saturate((f.b-.50)*2.1)*enamel;
    float oxidation=saturate((f.b-.38)*4)*enamel*(1-exposureMask);
    float flake=min(f.b,.48)-.24;
    base*=1+enamel*flake*.82;
    base=base*(1-oxidation)+float3(.113,.066,.032)*oxidation;
    base=base*(1-exposureMask)+float3(.334,.307,.245)*exposureMask;
    orm.g=clamp(orm.g-enamel*(flake*.31+.051)-exposureMask*.14,.25,.89);
    orm.b=max(orm.b,exposureMask*.89);
    float3 flakes=mul(float3(f.rg-.5,0),(float3x3)World);
    n=normalize(n+flakes*(.052+.40*enamel)*saturate(i.N.z));
    float3 v=cabEye(i.P),l=normalize(Window);
    float nv=saturate(dot(n,v)),nl=saturate(dot(n,l));
    // Fold unresolved variation of the geometric normal into the reflection lobe.
    float3 nx=ddx(n),ny=ddy(n);
    float variance=min(.075,.105*(dot(nx,nx)+dot(ny,ny)));
    float rough=clamp(sqrt(orm.g*orm.g+variance),.265,.92),metal=orm.b,ao=.31+.69*orm.r;
    float3 f0=.039*(1-metal)+metal*base;
    float shadow=visibilityAt(i.P,nl);
    float2 aperture=(i.P.xy-float2(-.34,.31))*float2(1.4,1.95);
    float visor=1-.46*smoothstep(.103,.202,i.Model.y)*step(i.Model.z,.003);
    float exposure=visor*(.28+1.23/(1+dot(aperture,aperture)*1.62));
    // Broad falloff across the driver's side pane, with a soft shadow from the pillar.
    float windowBand=i.P.y-.27*i.P.x;
    float skylight=.28+1.12*smoothstep(-.19,.18,windowBand);
    float pillar=1-.52*(1-smoothstep(.013,.146,abs(i.P.x-.36*i.P.y-.095)));
    float3 key=float3(.79,.923,1)*(.56+Cabin.x*4.86)*exposure*skylight*pillar*(.07+.93*shadow);
    float3 rlight=normalize(float3(.82,-.51,.56));
    float3 bounce=heatSource(i.P)*4.65+float3(1,.73,.46)*(.12+.37*Cabin.x);
    float2 side=i.P.xy-float2(.59,-.14);
    float softbox=1/(1+dot(side,side)*19);
    bounce+=float3(1,.76,.49)*softbox*(.66+1.73*Cabin.x);
    float2 pool=(i.P.xy-float2(.08,-.05))*float2(2.7,4.7);
    float dome=Cabin.y/(1+dot(pool,pool));
    float3 fill=float3(.39,.515,.69)*(.37+.48*Cabin.x)+float3(1,.62,.27)*dome*.39;
    float3 bulbLight=float3(1,.61,.33)*dome*.79;
    float3 diffuse=base*(1-metal*.83)*(fill+key*nl*.318+bounce*saturate(dot(rlight,n))*.318);
    float3 spec=key*specLobe(n,v,l,rough,f0)+bounce*specLobe(n,v,rlight,rough+.07,f0);
    spec+=bulbLight*specLobe(n,v,normalize(float3(-.2,.35,.92)),max(.48,rough),f0);
    // Cool return from the side pane, warmer from the heater outlet behind the switch bank.
    float3 sideLight=normalize(float3(.93,.38,.24));
    float3 amber=normalize(float3(.61,-.3,.77));
    spec+=specLobe(n,v,sideLight,max(.34,rough),f0)*float3(.69,.85,1)*(.67+Cabin.x*2.35);
    spec+=specLobe(n,v,amber,max(.31,rough),f0)*float3(1,.54,.245)*(.47+1.93*Cabin.z);
    float3 env=cabReflection(reflect(-v,n),i.P,rough);
    float3 strip=normalize(float3(-.25-i.P.x*.69,.42-i.P.y,.95));
    spec+=specLobe(n,v,strip,max(.36,rough),f0)*float3(.67,.84,1)*(.29+1.06*Cabin.x)*shadow;
    float3 fresnel=f0+(1-rough-f0)*pow(1-nv,5);
    spec+=env*max(fresnel,.014)*(1-.77*rough)*(.26+.55*shadow);
    // Fill the vertical paddle with the reflected sky. The enamel stays diffuse.
    float3 sill=float3(.78,.89,1)*(.15+Cabin.x)*smoothstep(.012,.065,i.Model.z);
    spec+=sill*(.022+.38*pow(saturate(dot(n,normalize(float3(-.62,.36,.78)))),12));
    float3 ivory=float3(1,.73,.38)*(Cabin.w+.17*step(.028,i.Model.z))*smoothstep(.47,.79,pigment.r);
    float grip=smoothstep(.011,.043,i.Model.z)*(1-step(.001,Cabin.w));
    float edge=pow(saturate(1-dot(n,v)),2);
    spec+=grip*(.018+.25*edge)*((.41+Cabin.x)*float3(.56,.76,1)+Cabin.y*float3(.96,.54,.24));
    // Warm light catches the inner sections of the rolled instrument lips.
    float bevel=smoothstep(.003,.008,i.Model.z)*(1-smoothstep(.014,.019,i.Model.z));
    spec+=bevel*metal*Cabin.y*float3(.049,.023,.006)*(.16+.84*abs(n.y));
    float3 spill=reflectedBulbs(i.Model);
    float3 ambientReflection=spill*(.029+.072*metal+.048*abs(n.y))*(1-.46*Cabin.x);
    return float4(max(0,(diffuse+spec)*ao+ivory+ambientReflection),1);
}
float4 Scale(Varying i):COLOR0 {
    float3 ink=tex2D(PaintSampler,i.UV).rgb;
    float2 p=(i.Model.xy-Pivot.xy)/Pivot.z;
    float edge=length(p);
    float hood=1-.49*smoothstep(.82,1,edge);
    float shadow=visibilityAt(i.P,.68);
    float3 flood=Cabin.y*float3(1,.699,.337)*(.98+.41*edge);
    float3 lit=ink*ink*(float3(.97,.98,1)*Cabin.x*1.48+flood+.12);
    // Incandescent rim light grazing the printed edge and the inner barrel.
    lit+=Cabin.y*float3(.104,.048,.011)*pow(saturate(edge),5)*(.65+.35*p.y);
    return float4(lit*hood*(.48+.52*shadow),1);
}
float4 Lens(Varying i):COLOR0 {
    float2 p=(i.Model.xy-Pivot.xy)*1000;
    float3 n=normalize(i.N);
    float flute=.80+.20*cos(p.x*2.0943951);
    float filament=Bulb.w*flute/(1+.012*dot(p,p));
    float3 hot=Bulb.rgb*float3(1,.77+.23*Bulb.w,.65+.35*Bulb.w);
    float shine=pow(saturate(dot(n,normalize(float3(-.31,.45,.89)))),20);
    float3 lit=hot*(.082*(Cabin.x+.21)*flute+2.25*filament)+(.14*shine+.013*flute)*(.18+Cabin.x);
    return float4(lit,1);
}
float4 Binnacle(Varying i):COLOR0 {
    // Moulded vinyl brow, gasket, recessed air ducts and thin pressed louvres.
    float3 f=finishDetail(i.Model);
    float vinyl=1-step(.16,i.UV.x);
    float inset=1-step(.14,abs(i.UV.x-.66667));
    float3 n=normalize(i.N+float3(f.rg-.5,0)*(.23+.52*vinyl));
    float3 v=cabEye(i.P),l=normalize(Window);
    float3 base=float3(.035,.043,.051)*(1-.32*vinyl)*(1-.85*inset)*(.69+min(.52,f.b));
    float3 key=float3(.68,.84,1)*(.52+Cabin.x*4.25);
    float nl=saturate(dot(n,l));
    float cast=visibilityAt(i.P,nl);
    float3 a=base*(.35+heatSource(i.P)*.7+nl*key*(.052+.33*cast));
    float rough=.39+.22*vinyl+.14*inset;
    float3 sun=specLobe(n,v,l,rough,.04)*key*cast;
    float3 warm=specLobe(n,v,normalize(float3(.64,-.26,1)),rough,.04)*heatSource(i.P)*2;
    float3 outside=cabReflection(reflect(-v,n),i.P,rough);
    float3 c=a+(sun+warm+outside*(.005+.012*abs(n.y)))*(1-.86*inset);
    float3 rim=normalize(float3(.06,.98,-.19));
    c+=specLobe(n,v,rim,max(rough,.47),.04)*float3(.54,.77,1)*(.6+2.2*Cabin.x);
    return float4(c*(.51+.49*smoothstep(-.28,.19,i.Model.y)),1);
}
float4 Glass(Varying i):COLOR0 {
    float3 n=normalize(i.N);
    clip(n.z-.12);
    float3 v=cabEye(i.P);
    // The glass is seated on the tilted instrument carrier. Account for the
    // slant into the cab and the optical curvature of the outer crown.
    float3 optical=normalize(n+float3(n.xy*1.14,0)+float3(-.028,.116,0));
    float3 r=reflect(-v,optical);
    float fresnel=.04+.96*pow(1-saturate(dot(n,v)),5);
    float3 reflected=cabReflection(r,i.P,.075);
    float high=smoothstep(-.07,.08,n.y);
    float3 heat=heatSource(i.P)*(.073+.31*(1-high));
    float3 glassDust=finishDetail(i.Model);
    float edgeLight=smoothstep(.04,.11,length(i.N.xy));
    reflected*=.69+.51*edgeLight+glassDust.b*.37;
    reflected+=float3(.82,.92,1)*(.024+.14*edgeLight)*(.33+Cabin.x);
    return float4(fresnel*(reflected*(1.04-.74*Cabin.x)+heat),.014+fresnel);
}

// All scene passes write linear HDR. Downsample highlights independently so a
// hot filament can scatter onto the surround without washing out dial markings.
struct Quad { float4 Pos:POSITION0; float2 UV:TEXCOORD0; };
struct Screen { float4 Pos:SV_POSITION; float2 UV:TEXCOORD0; };
Screen Fullscreen(Quad v) {
    Screen o;
    o.Pos=v.Pos;
    o.UV=v.UV;
    return o;
}
float3 bright(float2 uv) {
    float3 c=tex2D(SceneSampler,uv).rgb;
    float l=max(c.r,max(c.g,c.b));
    return c*smoothstep(.49,1.28,l);
}
float4 Extract(Screen i):COLOR0 {
    float2 u=i.UV, h=PixelSize*.65;
    float3 c=bright(u-h)+bright(u+h)+bright(u+float2(h.x,-h.y))+bright(u+float2(-h.x,h.y));
    return float4(c*.25,1);
}
float4 Resolve(Screen i):COLOR0 {
    float2 u=i.UV;
    float2 h=PixelSize*.25;
    // 2x2 subpixels averaged in linear light after hardware coverage resolve.
    float4 centre=(tex2D(SceneSampler,u-h)+tex2D(SceneSampler,u+h)
        +tex2D(SceneSampler,u+float2(h.x,-h.y))+tex2D(SceneSampler,u+float2(-h.x,h.y)))*.25;
    float2 dx=float2(PixelSize.x,0),dy=float2(0,PixelSize.y);
    float3 crossMean=(tex2D(SceneSampler,u-dx).rgb+tex2D(SceneSampler,u+dx).rgb+
        tex2D(SceneSampler,u-dy).rgb+tex2D(SceneSampler,u+dy).rgb)*.25;
    float3 color=centre.rgb/max(.001,centre.a);
    // Constrain the local contrast correction around chrome edges and thin numerals.
    color+=clamp((color-crossMean)*.115,-color*.1,.057)*step(.999,centre.a);
    float2 b=PixelSize*3.2;
    float3 halo=tex2D(GlowSampler,u).rgb*4;
    halo+=2*(tex2D(GlowSampler,u-3.1*dx).rgb+tex2D(GlowSampler,u+3.1*dx).rgb+
             tex2D(GlowSampler,u-3.1*dy).rgb+tex2D(GlowSampler,u+3.1*dy).rgb);
    halo+=tex2D(GlowSampler,u-b).rgb+tex2D(GlowSampler,u+b).rgb+
          tex2D(GlowSampler,u+float2(b.x,-b.y)).rgb+tex2D(GlowSampler,u+float2(-b.x,b.y)).rgb;
    color+=halo*(.0105-.0089*Cabin.x);
    // Gentle toe and highlight rolloff. Barotrauma's GUI uses straight alpha.
    color=max(0,color-.0026);
    float3 film=color*(1+.135*color)/(1+.54*color);
    return float4(sqrt(saturate(film))*step(.001,centre.a),centre.a);
}
technique DepthPass { pass P { VertexShader=compile VS_PROFILE Cast(); PixelShader=compile PS_PROFILE StoreDepth(); } }
technique MetalPass { pass P { VertexShader=compile VS_PROFILE Vertex(); PixelShader=compile PS_PROFILE Enamel(); } }
technique DialPass { pass P { VertexShader=compile VS_PROFILE Vertex(); PixelShader=compile PS_PROFILE Scale(); } }
technique BulbPass { pass P { VertexShader=compile VS_PROFILE Vertex(); PixelShader=compile PS_PROFILE Lens(); } }
technique MountPass { pass P { VertexShader=compile VS_PROFILE Vertex(); PixelShader=compile PS_PROFILE Binnacle(); } }
technique GlassPass { pass P { VertexShader=compile VS_PROFILE Vertex(); PixelShader=compile PS_PROFILE Glass(); } }
technique ScatterPass { pass P { VertexShader=compile VS_PROFILE Fullscreen(); PixelShader=compile PS_PROFILE Extract(); } }
technique ResolvePass { pass P { VertexShader=compile VS_PROFILE Fullscreen(); PixelShader=compile PS_PROFILE Resolve(); } }
