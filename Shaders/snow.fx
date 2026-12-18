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
    float2 qWarp = q + float2(fold, grain - .5) * .30;
    float edge = max(dot(abs(qWarp),float2(.866,.5)), abs(qWarp.y));
    float d = dot(x,x) + .55 * fold;
    float veil = saturate(1 - dot(x,x)) * exp2(-max(d,0) * 2.4) * (.38 + 1.36 * grain);
    float ice = (1 - smoothstep(.36, .92, edge + .18*fold)) * (.50 + .68*grain);
    float density = lerp(veil, ice, shard) * p.Material.z;
    float alpha = 1 - exp2(-density * (1.55 + 1.85 * shard));
    float lit = saturate(.46 + .28*x.y + .34*grain + .30*fold*p.Relief.w);
    float3 color = lerp(float3(.71,.79,.87), float3(.97,.98,1), lit);
    color *= lerp(1, saturate(Sky.rgb+.38), .12);
    color *= lerp(1, float3(.56,.12,.18), saturate(p.Detail.z));
    return Material(color,alpha);
}

technique Powder {
    pass P0 { VertexShader = compile VS_PROFILE PowderTransform(); PixelShader = compile PS_PROFILE Grains(); }
}

float3 LocalColor(float2 uv) {
    return max(0, min(65504, tex2Dlod(EmitterSampler,float4(uv,0,0)).rgb));
}

float LocalPower(float2 uv) {
    return dot(LocalColor(uv), float3(.2126,.7152,.0722));
}

struct SnowLighting {
    float3 direction;
    float contrast;
    float lamp;
    float3 lampTint;
};

SnowLighting ReadSnowLighting(float2 uv, float exposure) {
    float3 sky = float3(exposure, exposure, 0);
    float2 beam = 0;
    float lamp = 0;
    float3 lampTint = float3(1.0, .94, .82);
    if (SnowLightWindow.x > 0) {
        sky = tex2Dlod(SkyVisibilitySampler,float4(uv,0,0)).rgb;
        float3 col = LocalColor(uv);
        float centre = dot(col, float3(.2126,.7152,.0722));
        float2 x = LightMapParams.xy * .075;
        float2 y = LightMapParams.zw * .075;
        float2 g = float2(LocalPower(uv+x)-LocalPower(uv-x), LocalPower(uv+y)-LocalPower(uv-y));
        lamp = centre / (.052 + centre);
        float peak = max(.001, max(col.r, max(col.g, col.b)));
        lampTint = lerp(float3(1.0, .94, .82), saturate(col / peak), saturate(lamp * 1.4));
        beam = g * (.48 * lamp * rsqrt(.000004 + .0064 * centre + dot(g,g)));
    }
    float solar = sky.g * Sun.z;
    float lunar = sky.b * Moon.z;
    beam += Sun.xy * solar + Moon.xy * lunar;
    SnowLighting result;
    result.direction = normalize(float3(beam.x, beam.y + .055, .15));
    result.contrast = saturate(3.2 * (solar + lunar) + lamp * .95);
    result.lamp = lamp;
    result.lampTint = lampTint;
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
    float2 Slab : TEXCOORD7;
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
        .008, rcp(max(.005, FrontSkirtParams.z-FrontSkirtParams.y)));
    o.Slab = float2(v.EaveP.w, 0);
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

    float stateGradient = abs(ddx(state.x));
    float2 diff = c.xy-b.xy;
    float4 span = float4(b.xy-a.xy,d.xy-c.xy);
    float4 centre = diff.xyxy;
    // One shared monotone tangent per knot. Clamping Catmull independently
    // against each interval gave different normals on either side of a knot.
    float4 m = step(1e-8,span*centre) * (step(0,centre)*2-1)
             * min(1.5*min(abs(span),abs(centre)), .5*(abs(span)+abs(centre)));
    float2 cubic = m.xy + m.zw - 2*diff;
    float2 quad = diff - m.xy - cubic;
    float2 h = b.xy + f*(m.xy + f*(quad + f*cubic));
    float2 slopes = (m.xy + f*(2*quad + 3*f*cubic)) * v.Profile.w;

    // PassLayer >= 1.5: seamless ground-foundation snow slab covering the concrete base
    // strictly beneath outdoor snow chains with exact non-overlapping seams (zero double-blend).
    [branch] if (PassLayer > 1.5) {
        float slabDepth = v.Slab.x;
        clip((float4)(slabDepth - .05));
        // Foundation belongs to the supported floor, including wind-scoured
        // spots. Never use a moving cell maximum as a whole-column opacity.
        clip((float4)(min(y + slabDepth, .026 - y)));
        clip((float4)(min(v.Section.x, v.Section.y - v.Section.x)));
        // The small overlap hides the native deck seam only inside snow.
        // On exposed concrete it used to paint a white 2.5 cm line into air.
        float topBlend = 1 - smoothstep(0, min(.025, max(PixelMetres, h.x)), y);
        float botEdge = saturate((y + slabDepth) * min(40.0, v.Slope.w));
        float slabAlpha = saturate(topBlend * botEdge);
        clip((float4)(slabAlpha - .015));
        float3 slabCol = 0;
        [branch] if (MaterialPass < .5) {
            float depth = max(0, h.x - y);
            SnowLighting light = ReadSnowLighting(v.LightUv, state.z);
            float2 micro = ((grain.gb - .5) + (pores.gb - .5) * v.Slope.z) * .22;
            float3 N = normalize(float3(micro, 1.0));
            float incidence = saturate(dot(N, light.direction));
            float diffused = .15 * (incidence - .52);
            float scatter = exp2(-depth * 6.5);
            float deepFirn = saturate((depth - .18) * 1.35);
            float strata = (sin(y * 17.5 + fold * 4.2 + grain.r * 1.9) * .5 + .5) - .5;
            float grit = (grain.r - .5) + (pores.r - .5) * v.Slope.z;
            float deepShade = saturate(-y / max(.10, slabDepth)) * .035;
            float3 bulkCol = lerp(float3(.760, .834, .908), float3(.650, .748, .848), deepFirn);
            slabCol = lerp(bulkCol, float3(.954, .974, .998), scatter);
            slabCol *= 1 + light.contrast * diffused + grit * .068 + strata * .036 - deepShade;
            slabCol = SnowReflectance(slabCol);
        }
        return float4(slabCol, slabAlpha);
    }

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
    float radius = (1-wall) * min(v.Slope.y,.42*surface);
    float curl = saturate(y/(.42*surface));
    float reach = (1-wall) * min(.055,surface*(.055+.045*state.x)) * curl * (2-curl);
    float2 bevel = max(0,float2(radius-edge-reach,y-surface+radius));
    float facet = bevel.x * rsqrt(max(1e-8,dot(bevel,bevel)));
    float slope = v.Slope.x + lerp(slopes.x,slopes.y,v.Lip.y);
    float inv = rsqrt(1+slope*slope);
    float sd = lerp((y-surface)*inv, length(bevel)-radius, smoothstep(0.0, 0.025, bevel.x));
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
    // Integrate over a pixel footprint on diagonal edges. The rear surface
    // already owns the silhouette when the two profiles coincide.
    float aa = max(1.3*PixelMetres, PixelMetres*(1+abs(slope))*inv);
    float inset = PassLayer * max(0, aa - opening*inv);
    float cover = saturate(.5-(sd+inset)/max(.0007,aa));
    float botAA = saturate((y+.016-.004*fold)*min(90.91, v.Slope.w)+.25);
    alpha *= cover*cover*(3-2*cover) * botAA;
    clip((float4)(alpha-.015));
    float3 color = 0;
    [branch] if (MaterialPass < .5) {
        float depth = max(0, h.x - y);
        float rimDepth = max(0, surface - y);
        float belowRut = max(0, belowFront);
        // Strict imprint depth attenuation: ALL cavity/rut/compaction/horizon
        // effects decay cleanly to zero within ~18 cm below the imprint floor,
        // preventing vertical dark columns from ever reaching bedrock/concrete.
        float imprintFade = exp2(-belowRut * 28.0);
        float frontPass = step(0.5, PassLayer);
        float cavity = smoothstep(.001, .042, opening);
        float skinWeight = lerp(1.0, 1.0 - 0.78 * cavity, frontPass);
        float skin = exp2(-rimDepth * (17.0 + 9.0 * pack)) * skinWeight;
        float bottom = (1.0 - frontPass) * cavity * exp2(-abs(belowFront) / max(.012, min(.042, opening * .34))) * imprintFade;
        float wallDepth = saturate(depth / (opening + .004));
        float wallMask = (1.0 - frontPass) * cavity * wallDepth * imprintFade;
        float compact = saturate(max(bottom * .92, wallMask * .55) * pack + skin * pack * (1.0 - cavity));
        float fracture = saturate(stateGradient * min(8.0, .08 / max(.001, PixelMetres)) + state.x * cavity * abs(slopes.x - slopes.y)) * max(skin, imprintFade) * (1.0 - frontPass * 0.65);
        float bank = saturate(abs(slopes.x - slopes.y) * 1.15) * skin * (1.0 - compact);
        float relief = max(skin, max(wallMask, bottom));

        SnowLighting light = ReadSnowLighting(v.LightUv, lerp(1.0, state.z, relief));
        float2 adjacent = lerp(float2(a.x, c.x), float2(b.x, d.x), f);
        float2 horizon = max(0, (adjacent - h.x) * v.Profile.w);
        horizon *= rsqrt(1.0 + horizon * horizon);
        float shelter = lerp(horizon.x, horizon.y, saturate(.5 + .5 * light.direction.x)) * relief;

        float roughness = saturate(.24 + .64 * loose + .46 * fracture + .26 * bank - .24 * compact);
        float2 micro = ((grain.gb - .5) + (pores.gb - .5) * v.Slope.z) * (.14 + .52 * roughness);
        float2 running = normalize(float2(-slopes.y - v.Slope.x, 1.0));
        float2 normal = lerp(n, running, saturate(bottom + wallMask * .42));
        float3 N = normalize(float3(normal * relief + micro, 1.0 - .40 * skin + .34 * wallMask));
        float incidence = saturate(dot(N, light.direction));
        float diffused = (.15 + .34 * skin + .22 * wallMask) * (incidence - .52);
        float shadow = shelter * (.18 + .26 * light.contrast);

        // Blend bulk cross-section depth smoothly across print walls below the rut floor
        // so undisturbed firn stratigraphy stays horizontally continuous down to bedrock.
        float smoothTop = lerp(h.x, max(h.x, max(adjacent.x, adjacent.y)), cavity * (1.0 - imprintFade));
        float bulkDepth = max(0, smoothTop - y);
        float scatter = exp2(-bulkDepth * 6.5);
        float deepFirn = saturate((bulkDepth - .18) * 1.35);
        float strata = (sin(y * 17.5 + fold * 4.2 + grain.r * 1.9) * .5 + .5) - .5;
        float strataMask = (1.0 - skin * .85) * saturate(bulkDepth * 4.0);
        float baseContact = 1.0 - step(.05, v.Slab.x);
        float baseShadow = .11 * (1.0 - saturate(y * 16.0)) * (1.0 - skin) * baseContact;
        float grit = (grain.r - .5) + (pores.r - .5) * v.Slope.z;

        // Multi-layered polar snowpack palette: bright top crust -> cool polar firn -> deep glacial blue
        float3 bulkCol = lerp(float3(.760, .834, .908), float3(.650, .748, .848), deepFirn);
        color = lerp(bulkCol, float3(.956, .976, 1.000), scatter);
        color *= 1.0 + light.contrast * diffused + grit * (.052 + .11 * roughness) + strata * .038 * strataMask - baseShadow - shadow;

        // Polar subsurface scattering (cool cyan internal glow in shadows, warm pearl/headlight wrap on lit edges)
        float sssMask = saturate(skin * (.48 + .52 * loose) + bank * .45);
        color += float3(.020, .048, .082) * sssMask * (1.0 - incidence * .65);
        color += (float3(.058, .050, .038) * light.contrast + light.lampTint * (light.lamp * .13)) * sssMask * (.32 + .68 * incidence);

        // 2.5D footprint & wheel-rut cavity shading (strictly inside imprintFade: cool polar cobalt AO + crisp rim lip)
        float3 cavityTint = float3(1.16, .98, .76);
        color *= 1.0 - cavityTint * ((.095 + .115 * pack) * wallMask + .075 * bottom);
        color += float3(.062, .066, .072) * bank * (.45 + .55 * incidence);
        color *= 1.0 - float3(.155, .100, .052) * compact;

        // Delicate crystalline micro-sparkle (glint) on sunlit & headlight-lit crust/rims, band-limited by PixelMetres
        float crystal = saturate(pores.a * grain.a * 1.48 - .36);
        float glint = pow(crystal, 5.0) * saturate(incidence * 1.25 - .22) * (light.contrast * .72 + light.lamp * 1.15);
        color += lerp(float3(.92, .97, 1.0), light.lampTint, light.lamp * .65) * glint * max(skin, bottom * .65) * v.Slope.z * .52;

        // Surface-only wet film, crust fracture lines, and blood stain (strictly zero below relief)
        color *= 1.0 - float3(.36, .31, .26) * state.w * relief;
        color *= 1.0 - fracture * skin * skin * (.042 + .15 * pores.a);
        color *= 1.0 - float3(.44, .94, .96) * saturate(1.34 * material.y * relief);
        color = lerp(SnowReflectance(color), float3(.08, 1.0, .18), PassLayer * FrontSkirtParams.w);
    }
    return float4(color,alpha);
}

technique ChainCover {
    pass P0 { VertexShader = compile VS_PROFILE ChainCoverVS(); PixelShader = compile PS_PROFILE ChainCoverPS(); }
}
