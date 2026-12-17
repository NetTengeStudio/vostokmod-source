#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 MatrixTransform;
float4 Sun;
float4 Moon;
float4 Sky;
float PixelMetres;
float MaterialPass;
float PassLayer;
float SnowQuality;
float4 FrontSkirtParams;
float4 AtlasInfo;
float4 LightMapParams;

texture SnowProfile;
sampler ProfileSampler = sampler_state {
    Texture = <SnowProfile>;
    MinFilter = Point;
    MagFilter = Point;
    MipFilter = Point;
    AddressU = Clamp;
    AddressV = Clamp;
};

texture CoverAlbedo;
sampler CoverSampler = sampler_state {
    Texture = <CoverAlbedo>;
    MinFilter = Linear;
    MagFilter = Linear;
    MipFilter = Linear;
    AddressU = Wrap;
    AddressV = Wrap;
};

texture SkyVisibilityTex;
float4 SnowLightWindow;
sampler SkyVisibilitySampler = sampler_state {
    Texture = <SkyVisibilityTex>;
    MinFilter = Linear; MagFilter = Linear; MipFilter = Point;
    AddressU = Clamp; AddressV = Clamp;
};
texture LightMapTex;
sampler EmitterSampler = sampler_state {
    Texture = <LightMapTex>;
    MinFilter = Linear;
    MagFilter = Linear;
    MipFilter = Point;
    AddressU = Clamp;
    AddressV = Clamp;
};

float3 SnowReflectance(float3 color) {
    float peak = max(color.r, max(color.g, color.b));
    float t = max(0, peak - .85);
    return max(0, color * (1 - t*t / (.085 + t*(.85 + .10 + t))));
}

float4 Material(float3 color, float alpha) {
    clip((float4)(alpha - .008));
    return float4(SnowReflectance(color) * (1 - MaterialPass), alpha);
}

struct Vertex {
    float4 Position : POSITION0;
    float4 Material : TEXCOORD0;
    float4 Detail : TEXCOORD1;
    float4 Relief : TEXCOORD2;
    float4 Shadow : TEXCOORD3;
};

struct Pixel {
    float4 Position : SV_POSITION;
    float4 Material : TEXCOORD0;
    float4 Detail : TEXCOORD1;
    float4 Relief : TEXCOORD2;
};

Pixel PowderTransform(Vertex v) {
    Pixel p;
    p.Position = mul(v.Position, MatrixTransform);
    p.Material = v.Material;
    p.Detail = v.Detail;
    float angle = 6.283185 * frac(v.Material.w * .371);
    p.Relief = float4(v.Relief.x, sin(angle), cos(angle), saturate(Sun.z));
    return p;
}

float Dust(float2 p) {
    float2 s = frac(p);
    s *= s * (3 - 2*s);
    float h = dot(floor(p), float2(.1031,.4217));
    float4 q = frac(h + float4(0,.1031,.4217,.5248));
    q = frac(q * (13.7 + q * 23.45));
    float2 row = lerp(q.xz, q.yw, s.x);
    return lerp(row.x,row.y,s.y);
}

float4 Grains(Pixel p) : COLOR0 {
    float2 x = p.Material.xy * float2(1,2) - float2(0,1);
    float seed = p.Material.w;
    float2 q = x * p.Relief.z + float2(-x.y,x.x) * p.Relief.y;
    float2 uv = x * float2(2.8, 4.2) + float2(seed, seed*.51);
    float fold = Dust(uv) - .5;
    float grain = Dust(2.7 * uv + 1.15 * fold);
    float shard = step(p.Relief.x,-4.5);
    float edge = max(dot(abs(q),float2(.866,.5)), abs(q.y));
    float d = dot(x,x) + .55 * fold;
    float veil = saturate(1 - dot(x,x)) * exp2(-max(d,0) * 2.4) * (.38 + 1.36 * grain);
    float ice = (1 - smoothstep(.47, .98, edge + .12*fold)) * (.45 + .62*grain);
    float density = lerp(veil, ice, shard) * p.Material.z;
    float alpha = 1 - exp2(-density * (1.55 + 1.7 * shard));
    float lit = saturate(.49 + .19*x.y + .32*grain + .31*fold*p.Relief.w);
    float3 color = lerp(float3(.71,.79,.87), float3(.97,.98,1), lit);
    color *= lerp(1, saturate(Sky.rgb+.38), .12);
    color *= lerp(1, float3(.56,.12,.18), saturate(p.Detail.z));
    return Material(color,alpha);
}

technique Powder {
    pass P0 { VertexShader = compile VS_PROFILE PowderTransform(); PixelShader = compile PS_PROFILE Grains(); }
}

float LocalPower(float2 uv) {
    float3 power = min(65504, tex2Dlod(EmitterSampler,float4(uv,0,0)).rgb);
    return max(0, dot(power, float3(.2126,.7152,.0722)));
}

struct SnowLighting {
    float3 direction;
    float contrast;
    float lamp;
};

SnowLighting ReadSnowLighting(float2 uv, float exposure) {
    float3 sky = float3(exposure, exposure, 0);
    float2 beam = 0;
    float lamp = 0;
    if (SnowLightWindow.x > 0) {
        sky = tex2Dlod(SkyVisibilitySampler,float4(uv,0,0)).rgb;
        float centre = LocalPower(uv);
        float2 x = LightMapParams.xy * .075;
        float2 y = LightMapParams.zw * .075;
        float2 g = float2(LocalPower(uv+x)-LocalPower(uv-x), LocalPower(uv+y)-LocalPower(uv-y));
        lamp = centre / (.052 + centre);
        beam = g * (.48 * lamp * rsqrt(.000004 + .0064 * centre + dot(g,g)));
    }
    float solar = sky.g * Sun.z;
    float lunar = sky.b * Moon.z;
    beam += Sun.xy * solar + Moon.xy * lunar;
    SnowLighting result;
    result.direction = normalize(float3(beam.x, beam.y + .055, .15));
    result.contrast = saturate(3.2 * (solar + lunar) + lamp * .85);
    result.lamp = lamp;
    return result;
}

struct SnowVertexIn {
    float4 Position : POSITION0;
    float4 Material : TEXCOORD0;
    float4 Detail : TEXCOORD1;
    float4 Relief : TEXCOORD2;
};

struct SnowVertexOut {
    float4 Position : SV_POSITION;
    float4 Parcel : TEXCOORD0;
    float4 Detail : TEXCOORD1;
    float4 Shape : TEXCOORD2;
    float2 LightUv : TEXCOORD3;
};

SnowVertexOut AirVS(SnowVertexIn v) {
    SnowVertexOut o;
    o.Position = mul(v.Position, MatrixTransform);
    float2 uv = v.Material.xy * float2(1,2) - float2(0,1);
    o.Parcel = float4(uv,v.Material.zw);
    o.Detail = v.Detail;
    float angle = 6.283185 * frac(v.Material.w * .371);
    o.Shape = float4(v.Relief.x, sin(angle), cos(angle), frac(v.Material.w * .27));
    o.LightUv = o.Position.xy * float2(.5,-.5) + .5;
    return o;
}

float3 ParcelColor(float3 normal, float stain, float3 base, SnowLighting light) {
    float slope = dot(normal, light.direction) - .5;
    float3 color = base * (1 + slope * light.contrast * .29);
    color *= lerp(1, saturate(Sky.rgb+.28), .10);
    return color * lerp(1, float3(.56,.09,.13), saturate(stain));
}

float4 AirPowderPS(SnowVertexOut v) : COLOR0 {
    float2 uv = v.Parcel.xy;
    float2 origin = frac(v.Parcel.w * float2(.137,.271));
    float4 mat = tex2D(CoverSampler, .14*uv + origin);
    float4 fine = tex2D(CoverSampler, uv * .45 + origin.yx + .067 * mat.gb);
    float2 warp = mat.gb - .5;
    float r = length(uv);
    float body = 1 - smoothstep(.61,.99,r);
    float pores = smoothstep(.26,.73,.60*mat.r + .40*fine.r);
    float strand = abs(uv.y + .43*warp.y + .18*uv.x);
    float sheet = 1 - smoothstep(.11,.77,strand);
    float mist = body * lerp(sheet, .58, step(.44,v.Shape.x)) * (.12 + 1.28*pores);
    float2 facet = uv + float2(.18,-.24)*uv.yx;
    float d = max(max(abs(facet.x),abs(facet.y)),abs(uv.x-uv.y)*.72);
    float spray = 1 - smoothstep(.38,.95,d + (fine.r-.5)*.24);
    float shard = step(.55,v.Shape.x);
    float glint = shard * step(.9, v.Detail.w);
    float fleck = exp2(-dot(uv,uv)*12) + .29 * exp2(-16*min(abs(uv.x),abs(uv.y)));
    float opacity = lerp(lerp(mist,spray,shard),fleck*body,glint);
    float alpha = saturate(opacity * v.Parcel.z);
    clip((float4)(alpha - .008));
    SnowLighting light = ReadSnowLighting(v.LightUv, 1);
    float3 normal = normalize(float3(uv * float2(.38,.65) + warp + float2(0,.32), .84));
    float3 color = lerp(float3(.78,.84,.91),float3(.95,.97,.99),pores);
    color += glint * (.07 + light.contrast * .12);
    return Material(ParcelColor(normal,v.Detail.z,color,light),alpha);
}

float4 AirClodsPS(SnowVertexOut v) : COLOR0 {
    float2 uv = v.Parcel.xy;
    float4 mat = tex2D(CoverSampler, uv*.44 + frac(v.Parcel.w*float2(.193,.317)));
    float form = v.Shape.x;
    float loose = step(1.02,form) - step(1.4,form);
    float chips = step(1.4,form) - step(1.92,form);
    float granule = loose + chips;
    float2 p = uv * (1 + .32*loose + .18*chips);
    p.y *= 1.02 + .12 * step(1.5,form) + .11*v.Shape.w;
    float2 q = v.Shape.z * p + v.Shape.y * float2(-p.y,p.x);
    float edge = max(q.x, max(.309017*q.x+.951057*abs(q.y), -.809017*q.x+.587785*abs(q.y)));
    float sd = lerp(edge-.69, length(p)-.74, .44) - (mat.r-.5)*(.11 + .16*granule);
    float aa = .13 + .18*granule + min(.22,PixelMetres*15);
    float alpha = (1 - smoothstep(-.65*aa,aa,sd)) * (1-.54*loose-.38*chips);
    clip((float4)(alpha-.035));
    SnowLighting light = ReadSnowLighting(v.LightUv,1);
    float3 normal = normalize(float3(p + .92*(mat.gb-.5), .21 + sqrt(saturate(1-.81*dot(p,p)))));
    float facing = saturate(.5 + .39 * normal.y + .24 * (mat.r-.5));
    float3 color = lerp(float3(.61,.70,.81),float3(.95,.97,.99),facing);
    color *= 1 - saturate(v.Parcel.z)*float3(.095,.064,.043);
    return Material(ParcelColor(normal,v.Detail.z,color,light),alpha);
}

technique AirPowder {
    pass P0 { VertexShader = compile VS_PROFILE AirVS(); PixelShader = compile PS_PROFILE AirPowderPS(); }
}
technique AirClods {
    pass P0 { VertexShader = compile VS_PROFILE AirVS(); PixelShader = compile PS_PROFILE AirClodsPS(); }
}

struct ChainVertexIn {
    float2 Position : POSITION0;
    float4 SegOT : TEXCOORD0;
    float4 SegRA : TEXCOORD1;
    float4 EaveP : TEXCOORD2;
};

struct ChainVertexOut {
    float4 Position : SV_POSITION;
    float2 LightUv : TEXCOORD0;
    float4 Section : TEXCOORD1;
    float4 Profile : TEXCOORD2;
    float4 Ends : TEXCOORD3;
    float4 Slope : TEXCOORD4;
    float4 GrainUv : TEXCOORD5;
    float4 Lip : TEXCOORD6;
};

ChainVertexOut ChainCoverVS(ChainVertexIn v) {
    ChainVertexOut o;
    o.Position = mul(float4(v.Position,0,1),MatrixTransform);
    float2 localPos = v.Position * float2(1,-1);
    float2 delta = localPos - v.SegOT.xy;
    float invTx = rcp(max(.002,v.SegOT.z));
    float u = delta.x * invTx;
    float2 wall = step(25000,v.EaveP.xy);
    float2 dist = v.EaveP.xy - wall * 50000 + float2(u,v.SegRA.x-u);
    o.Ends = float4(dist,wall);
    o.Lip = float4(1-FrontSkirtParams.x,PassLayer*(1-FrontSkirtParams.x),
        .008 + .022*PassLayer, rcp(max(.005, FrontSkirtParams.z-FrontSkirtParams.y)));
    o.LightUv = o.Position.xy * float2(.5,-.5)+.5;
    o.Section = float4(u,v.SegRA.x,delta.y,v.SegOT.w);
    o.Profile = float4(v.SegRA.y,v.SegRA.z,v.SegRA.w,v.SegRA.z*invTx);
    o.Slope = float4(v.EaveP.z, min(.16,.24*(dist.x+dist.y)), (.25+.75*saturate(SnowQuality*.5))*saturate(1.45-33*PixelMetres), .5 / max(.00035,.65*PixelMetres));
    o.GrainUv = float4(localPos.x*.50 + localPos.y*.12,localPos.y*.54 - localPos.x*.13,
                        localPos.x*1.63 - localPos.y*.82, localPos.y*1.75 + localPos.x*.76);
    return o;
}

float4 ChainCoverPS(ChainVertexOut v) : COLOR0 {
    float u = clamp(v.Section.x, 0, v.Section.y);
    float y = v.Section.z - u*v.Section.w;
    float node = v.Profile.x + u * v.Profile.y;
    float f = frac(node);
    float2 dx = float2(AtlasInfo.x,0);
    float2 at = float2((floor(node)+AtlasInfo.z+.5)*AtlasInfo.x,v.Profile.z);
    float4 a = tex2D(ProfileSampler,at-dx);
    float4 b = tex2D(ProfileSampler,at);
    float4 c = tex2D(ProfileSampler,at+dx);
    float4 d = tex2D(ProfileSampler,at+2*dx);
    at.y += AtlasInfo.y;
    float4 sb = tex2D(ProfileSampler,at);
    float4 sc = tex2D(ProfileSampler,at+dx);
    float4 state = saturate(lerp(sb,sc,f));
    float2 material = saturate(lerp(b.zw,c.zw,f));
    float4 grain = tex2D(CoverSampler,v.GrainUv.xy);
    float4 pores = tex2D(CoverSampler,v.GrainUv.zw);
    float fold = tex2Dlod(CoverSampler,float4(v.GrainUv.xy,3,3)).r - .5;

    float2 diff = c.xy-b.xy;
    float4 span = float4(b.xy-a.xy,d.xy-c.xy);
    float4 centre = diff.xyxy;
    float4 m = step(1e-8,span*centre) * (step(0,centre)*2-1)
             * min(1.5*min(abs(span),abs(centre)), .5*(abs(span)+abs(centre)));
    float2 cubic = m.xy + m.zw - 2*diff;
    float2 quad = diff - m.xy - cubic;
    float2 h = b.xy + f*(m.xy + f*(quad + f*cubic));
    float2 slopes = (m.xy + f*(2*quad + 3*f*cubic)) * v.Profile.w;
    float trough = max(0,h.x-h.y);
    float opening = v.Lip.x*trough;
    float surface = h.x - PassLayer*opening;
    float belowFront = h.x-opening-y;
    float fade = saturate((FrontSkirtParams.z-belowFront)*v.Lip.w);
    float skirt = state.y*fade*fade*(3-2*fade);
    float alpha = lerp(1,skirt,PassLayer);
    clip((float4)(min(y+.055,surface-v.Lip.z)));

    float2 dist = v.Ends.xy;
    float left = step(dist.x,dist.y);
    float wall = lerp(v.Ends.w,v.Ends.z,left);
    float edge = min(dist.x,dist.y);
    float radius = min(v.Slope.y,.42*surface);
    float curl = saturate(y/(.42*surface));
    float reach = (1-wall) * min(.055,surface*(.055+.045*state.x)) * curl * (2-curl);
    float2 bevel = max(0,float2(radius-edge-reach,y-surface+radius));
    float facet = bevel.x * rsqrt(max(1e-8,dot(bevel,bevel)));
    float slope = v.Slope.x + lerp(slopes.x,slopes.y,v.Lip.y);
    float inv = rsqrt(1+slope*slope);
    float sd = lerp((y-surface)*inv, length(bevel)-radius, saturate(bevel.x*256));
    float2 n = float2((1-2*left)*facet-slope*inv*(1-facet),inv*(1-facet));
    float pack = material.x;
    float loose = (1-pack)*(1-.67*state.x);
    // Band-limit centimetre-scale folds as their footprint shrinks below a pixel.
    float edgeNoise = fold * (.005 + .013*loose) * saturate(17*surface) * saturate(.012 / max(.001,PixelMetres));
    // edgeNoise is measured vertically in metres. sd is normal distance:
    // applying it unscaled amplified the outline by sqrt(1+slope^2) at a rut.
    sd -= edgeNoise * inv;
    // Keep pixel AA and bevels, but never render a finger of material above
    // the sampled profile just because the neighbouring column is steep.
    clip(surface + abs(edgeNoise) + max(.001, PixelMetres) - y);
    float cover = saturate(.5-sd*v.Slope.w);
    alpha *= cover*cover*(3-2*cover) * saturate((y+.016-.004*fold)*90.91);
    clip((float4)(alpha-.015));
    float3 color = 0;
    [branch] if (MaterialPass < .5) {
        // The two draws describe a single snow cross section. Use one
        // bulk depth to avoid painting a full-height stripe below every rut.
        float depth = max(0,h.x-y);
        float skin = exp2(14*min(0,sd));
        // Tread data describes the top layer. Below it, phase out the
        // per-column material and normals without moving either contact plane.
        float imprint = exp2(-28 * max(0,belowFront));
        SnowLighting light = ReadSnowLighting(v.LightUv,lerp(1,state.z,imprint));
        float burial = max(0,h.x-y);
        float cavity = smoothstep(.002,.047,opening);
        float inside = saturate(burial/(opening+.003));
        // Fade footprint cavity shading below the depressed tread floor so deep snow beneath a rut
        // never develops a dark vertical column down to the foundation slab.
        float cavityWall = inside * inside * imprint;
        float bed = cavity * lerp(cavityWall, skin * imprint, PassLayer);
        float2 horizons = saturate((float2(a.y,d.y)-h.y)*v.Profile.y*.56);
        float horizon = lerp(horizons.x,horizons.y,.5+.5*light.direction.x);
        float broken = saturate(abs(sb.x-sc.x)*2.8 + state.x*cavity*abs(slopes.x-slopes.y));
        float fine = v.Slope.z;
        float grit = (grain.r-.5) + (pores.r-.5)*fine;
        float rough = lerp(.55,saturate(.20 + .72*loose + .58*broken - .34*bed),imprint);
        float2 micro = ((grain.gb-.5) + (pores.gb-.5)*fine) * (.22+.38*rough);
        float2 normal = lerp(n,float2(-slopes.y-v.Slope.x,1),bed*.62);
        float3 N = normalize(float3(normal*skin + micro,1-.38*skin));
        float incidence = saturate(dot(N,light.direction));
        float relief = light.contrast * (incidence-.59) * (.12+.29*skin);
        float occlusion = bed * (.12 + .10*horizon + .07*pack);
        occlusion += .13 * horizon * light.contrast * skin * cavity;
        occlusion += .16 * (1-saturate(y*17)) * (1-skin);
        float packed = saturate(pack*(.46*imprint+.54*skin) + .37*bed);
        color = lerp(float3(.689,.764,.832),float3(.938,.958,.984),exp2(-11*depth));
        color *= 1 + relief + grit*(.051+.095*rough) - occlusion;
        color *= 1 - float3(.147,.104,.062)*packed;
        color *= 1 - float3(.40,.35,.29)*state.w*max(skin,bed);
        color *= 1 - light.lamp*(1-exp2(-depth*(7+4*packed)))*float3(.36,.34,.30);
        color *= 1 - broken*skin*(.052+.25*pores.a);
        color *= 1 - float3(.44,.94,.96)*saturate(1.34*material.y*max(skin,bed));
        color = lerp(SnowReflectance(color),float3(.08,1,.18),PassLayer*FrontSkirtParams.w);
    }
    return float4(color,alpha);
}

technique ChainCover {
    pass P0 { VertexShader = compile VS_PROFILE ChainCoverVS(); PixelShader = compile PS_PROFILE ChainCoverPS(); }
}
