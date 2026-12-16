#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 MatrixTransform;
float4 Sun;            // xy = sun dir, z = direct sun visibility, w = light level
float4 Moon;           // xy direction, z contrast, w ambient luma
float4 Sky;            // rgb = sky tint
float3 CameraWorld;
float PixelMetres;
float MaterialPass;       // >0.5 => bloom alpha occlusion mask
float PassLayer;          // 0 = Pass 0 back snow + 2.5D cavity, 1 = Pass 1 unconditional foreground skirt
float SnowQuality;        // 2 = High, 1 = Medium, 0 = Low (iGPU ALU-saver keeping full AO + 4 phases)
float4 FrontSkirtParams;  // x = FrontLipRatio (0.48), y = FrontSkirtOpaque (0.50), z = FrontSkirtFadeEnd (0.65), w = DebugPass1Highlight (0/1)
float4 AtlasInfo;         // x = 1/AtlasWidth, y = 1/AtlasHeight, z = PadTexels (3), w = NodeSpacing (0.04)
float4 LightMapParams;    // world X and Y unit vectors in light-map UV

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
// Visibility-filtered FP16 power: local RGB, directional luminance A, never the lit scene.
texture LightMapTex;
sampler EmitterSampler = sampler_state {
    Texture = <LightMapTex>;
    MinFilter = Linear;
    MagFilter = Linear;
    MipFilter = Point;
    AddressU = Clamp;
    AddressV = Clamp;
};

// -------------------------------------------------------------------------
// Noise & Filmic Tone Helpers
// -------------------------------------------------------------------------

float Hash(float2 cell) {
    float3 q = frac(float3(cell.x, cell.y, cell.x) * 0.1031);
    q += dot(q, q.yzx + 33.33);
    return frac((q.x + q.y) * q.z);
}

float Hash21(float2 p) {
    p = frac(p * float2(127.1, 311.7));
    p += dot(p, p + 34.53);
    return frac(p.x * p.y);
}

float Noise(float2 p) {
    float2 base = floor(p), f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float near = lerp(Hash(base), Hash(base + float2(1.0, 0.0)), u.x);
    float far = lerp(Hash(base + float2(0.0, 1.0)), Hash(base + 1.0), u.x);
    return lerp(near, far, u.y);
}

float Fbm3(float2 p) {
    float v = 0.0;
    v += 0.54 * Noise(p);
    v += 0.30 * Noise(p * 2.13 + float2(13.7, 7.1));
    v += 0.16 * Noise(p * 4.41 + float2(29.3, 19.4));
    return v;
}

float3 NoiseGrad(float2 p) {
    float2 i = floor(p), f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float2 du = 6.0 * f * (1.0 - f);
    float a = Hash(i), b = Hash(i + float2(1.0, 0.0)), c = Hash(i + float2(0.0, 1.0)), d = Hash(i + 1.0);
    float k0 = b - a, k1 = c - a, k2 = a - b - c + d;
    return float3(a + k0 * u.x + k1 * u.y + k2 * u.x * u.y, du * float2(k0 + k2 * u.y, k1 + k2 * u.x));
}

// Material reflectance is bounded once, before the native light pass.
// Do not independently tone-map RGB or encode the scene exposure here.
float3 SnowReflectance(float3 c) {
    float3 x = max(0.0, c);
    float peak = max(x.r, max(x.g, x.b));
    float excess = max(peak - .855, 0.0);
    float bounded = min(peak, .855) + .105 * excess / (.105 + excess);
    return x * (bounded / max(peak, .00001));
}

// -------------------------------------------------------------------------
// Technique 0: Powder (preserved 1:1 for Mi-8 Rotor Outwash)
// -------------------------------------------------------------------------

struct Vertex {
    float4 Position : POSITION0;
    float4 Material : TEXCOORD0;
    float4 Detail   : TEXCOORD1;
    float4 Relief   : TEXCOORD2;
    float4 Shadow   : TEXCOORD3;
};

struct Pixel {
    float4 Position : SV_POSITION;
    float4 Material : TEXCOORD0;
    float4 Detail   : TEXCOORD1;
    float4 Relief   : TEXCOORD2;
    float4 Shadow   : TEXCOORD3;
    float2 World    : TEXCOORD4;
};

Pixel PowderTransform(Vertex vertex) {
    Pixel pixel;
    pixel.Position = mul(vertex.Position, MatrixTransform);
    pixel.Material = vertex.Material;
    pixel.Detail = vertex.Detail;
    pixel.Relief = vertex.Relief;
    pixel.Shadow = vertex.Shadow;
    pixel.World = float2(vertex.Position.x, -vertex.Position.y);
    return pixel;
}

float4 Grains(Pixel pixel) : COLOR0 {
    float2 axis = pixel.Material.xy;
    float seed = pixel.Material.w;
    float form = pixel.Relief.x;

    [branch] if (form < -4.5) {
        float2 p = float2(axis.x, axis.y * 2.0 - 1.0);
        float ang = Hash(float2(seed, 3.1)) * 6.2831853;
        float ca = cos(ang), sa = sin(ang);
        float2 rp = float2(p.x * ca - p.y * sa, p.x * sa + p.y * ca);
        float facet = max(abs(rp.x) * 0.866 + abs(rp.y) * 0.5, abs(rp.y));
        float dist = lerp(length(p), facet, 0.58);
        float core = exp(-dist * dist * 5.2) * (1.0 - smoothstep(0.40, 1.0, dist));
        float opacity = saturate(core * pixel.Material.z * 1.50);
        if (opacity < 0.015) return float4(0, 0, 0, 0);
        [branch] if (MaterialPass > 0.5) return float4(0, 0, 0, opacity);
        float flash = 0.88 + 0.42 * pow(saturate(core), 2.2) * saturate(Sun.z + 0.40);
        float3 col = lerp(float3(0.88, 0.93, 0.98), float3(1.0, 1.0, 1.0), saturate(core * 1.2)) * flash;
        col *= lerp(1.0, saturate(Sky.rgb + 0.38), 0.14);
        return float4(SnowReflectance(col * Sun.w), opacity);
    }

    float splash = step(1.5, form);
    float age = saturate(form - 2.0);
    float binding = saturate(form) * (1.0 - splash);
    float isMist = (1.0 - splash) * (1.0 - step(0.35, form));
    float solid = pixel.Detail.w;
    float lateral = axis.x + (Noise(float2(seed * 1.7, axis.y * 2.9)) - 0.5) * lerp(0.30, 0.10, solid) * saturate(axis.y * 3.5);
    float radius = max(0.006, pixel.Detail.x);
    float lengthMetres = pixel.Detail.y;
    float coreRadius = radius * (0.82 + 0.18 * solid);
    float axial = (axis.y - 1.0) * lengthMetres + coreRadius;
    float trailWidth = lengthMetres - coreRadius;
    float2 plumeUv = float2(lateral, axial / coreRadius);

    float3 wGrad = NoiseGrad(float2(lateral, axis.y) * lerp(4.6, 3.0, isMist) + float2(seed, seed * 0.61));
    float warp = (wGrad.x - 0.5) * lerp(0.58, 0.96, isMist);
    float core = 1.0 - smoothstep(0.06, 0.92, length(plumeUv) + warp);
    float trail = (1.0 - smoothstep(0.02, 0.74, abs(lateral) + warp * 1.15)) * smoothstep(-trailWidth, -0.06 * coreRadius, axial);
    trail *= 1.0 - smoothstep(-0.26 * coreRadius, 0.22 * coreRadius, axial);
    float flightEnv = max(core * (0.68 + 0.32 * solid), trail * min(0.82, max(0.0, trailWidth / coreRadius - 0.75) * 0.54));
    float splashRadial = length(float2(lateral / (0.54 + 0.48 * axis.y), (axis.y - 0.26) * 1.42));
    float splashEnv = (1.0 - smoothstep(0.10, 0.94, splashRadial + warp * 0.72)) * pow(saturate(1.0 - axis.y), 1.24) * smoothstep(0.0, 0.09, axis.y);
    float envelope = lerp(flightEnv, splashEnv, splash);
    envelope = lerp(envelope, pow(saturate(envelope), 1.42), isMist);

    float2 advect = float2(lateral, axis.y) * max(pixel.Detail.xy, float2(0.02, 0.02)) * lerp(float2(30, 42), float2(38, 52), splash) + float2(seed, seed * 0.743 - age * 2.4);
    float3 bGrad = NoiseGrad(advect * 0.48 + float2(wGrad.y, wGrad.z) * 0.78);
    float3 dGrad = NoiseGrad(advect * 1.42 + float2(bGrad.y, bGrad.z) * 0.68 + 9.1);
    float wisp = smoothstep(0.22, 0.88, bGrad.x * 0.54 + dGrad.x * 0.46);
    float billow = saturate(wisp * lerp(0.82, 0.70, isMist) + 0.08 * splash);

    float2 grainCoord = advect * 2.65 + float2(bGrad.x * 1.9, dGrad.x * 1.4 - age * 1.8);
    float2 gId = floor(grainCoord);
    float2 gOff = 0.18 + float2(Hash(gId + 19.3), Hash(gId + 47.1)) * 0.64;
    float gDist = length(frac(grainCoord) - gOff);
    float grainSize = 0.08 + 0.15 * Hash(gId + 7.4);
    float irregularGrain = (1.0 - smoothstep(grainSize * 0.44, grainSize * 1.18, gDist)) * step(0.24, Hash(gId + 3.1));

    float coverage = lerp(billow * (0.52 + 0.42 * binding) + irregularGrain * lerp(0.62, 0.22, isMist), saturate(billow * 0.78 + irregularGrain * 0.72), 0.58 + 0.42 * splash);
    float volume = smoothstep(0.18, 0.82, core) * (0.24 + 0.76 * solid) * (0.44 + 0.56 * wisp) * (1.0 - splash * 0.55) * (1.0 - isMist * 0.52);
    float cloud = volume * (0.86 + billow * 0.88);
    float opticalDepth = (coverage * 0.82 + cloud) * envelope * pixel.Material.z;
    float opacity = 1.0 - exp2(-opticalDepth * lerp(1.42, 1.24, splash));
    if (opacity < 0.008) return float4(0, 0, 0, 0);
    [branch] if (MaterialPass > 0.5) return float4(0, 0, 0, opacity);

    float3 cloudN = normalize(float3(bGrad.y * 0.45 + dGrad.y * 0.32 + wGrad.y * 0.22, bGrad.z * 0.45 + dGrad.z * 0.32 + plumeUv.y * 0.38, 0.68));
    float cloudLit = saturate((dot(cloudN, float3(Sun.xy, 0.42)) + 0.38) / 1.38) * Sun.z;
    float scatter = saturate(0.50 + 0.30 * cloudLit + 0.22 * bGrad.x - 0.16 * plumeUv.y);
    float3 shadowCol = float3(0.76, 0.83, 0.91);
    float3 lightCol = lerp(float3(0.93, 0.96, 0.99), float3(1.00, 1.00, 1.00), scatter);
    float3 colour = lerp(shadowCol, lightCol, saturate(0.40 + 0.60 * scatter));
    colour *= lerp(1.0, saturate(Sky.rgb + 0.38), 0.14);
    colour *= lerp(1.0, float3(0.56, 0.12, 0.18), saturate(pixel.Detail.z));
    return float4(SnowReflectance(colour * Sun.w), opacity);
}

technique Powder {
    pass P0 { VertexShader = compile VS_PROFILE PowderTransform(); PixelShader = compile PS_PROFILE Grains(); }
}

// -------------------------------------------------------------------------
// Technique 1 & 2: AirPowder (Wispy Mist, Spindrift & Spray) & AirClods (Angular Crust Shards / Clods)
// -------------------------------------------------------------------------

struct SnowVertexIn {
    float4 Position : POSITION0;
    float4 Material : TEXCOORD0;
    float4 Detail   : TEXCOORD1;
    float4 Relief   : TEXCOORD2;
};

struct SnowVertexOut {
    float4 Position : SV_POSITION;
    float2 WorldPos : TEXCOORD0;
    float4 Material : TEXCOORD1;
    float4 Detail   : TEXCOORD2;
    float4 Relief   : TEXCOORD3;
    float2 LightUv  : TEXCOORD4;
};

SnowVertexOut AirVS(SnowVertexIn input) {
    SnowVertexOut o;
    o.Position = mul(float4(input.Position.xy, 0.0, 1.0), MatrixTransform);
    o.WorldPos = float2(input.Position.x, -input.Position.y);
    o.Material = input.Material;
    o.Detail = input.Detail;
    o.Relief = input.Relief;
    o.LightUv = o.Position.xy * float2(.5,-.5) + .5;
    return o;
}



// Reduce to luminance AFTER filtering the linear emitter buffer. Keeping
// a linear central difference preserves aim under overlapping bright beams.
float LocalPower(float2 uv) {
    return max(0, dot(tex2Dlod(EmitterSampler,float4(uv,0,0)).rgb,float3(.2126,.7152,.0722)));
}
float LampResponse(float power) { return sqrt(power / (1 + power)); }

// Contact particles and shovel payloads are drawn before the engine multiply.
float3 GrainKey(float2 uv) {
    if (SnowLightWindow.x <= 0) return float3(Sun.xy, Sun.z);
    float3 v = tex2Dlod(SkyVisibilitySampler, float4(uv, 0, 0)).rgb;
    float2 d = Sun.xy * (Sun.z * v.g) + Moon.xy * (Moon.z * v.b);
    float amount = LampResponse(LocalPower(uv));
    d.y += .035 + amount * .42;
    return float3(d * rsqrt(.0001 + dot(d,d)), saturate(length(d) * 2.8 + amount));
}

float4 AirPowderPS(SnowVertexOut input) : COLOR0 {
    float2 uv = float2(input.Material.x, input.Material.y * 2.0 - 1.0);
    float conc = saturate(input.Material.z);
    float seed = input.Material.w;
    float stain = saturate(input.Detail.z);
    float solidity = saturate(input.Detail.w);
    float form = input.Relief.x;

    // Hoist the dependent fetch before divergent branches for ps_3_0.
    float2 grainUv = input.WorldPos * 3.8 + float2(seed * 0.137, seed * 0.271);
    float4 grainTex = tex2D(CoverSampler, grainUv);

    float r = length(uv);
    clip(1.0 - r);

    float sunVis = GrainKey(input.LightUv).z;
    float lightLevel = saturate(Sun.w);
    // Match ChainCoverPS sky tint so particles receive honest LightMap shading (zero self-luminous white in darkness!)
    float3 skyNeutral = lerp(float3(1.0, 1.0, 1.0), saturate(Sky.rgb + 0.25), 0.10);

    // 1. Crisp cold polar ice-crystal sparkle burst (Kind.Sparkle: solidity > 0.90 && form > 0.70)
    if (solidity > 0.90 && form > 0.70) {
        float star = max(exp(-abs(uv.x) * 10.5 - abs(uv.y) * 3.2), exp(-abs(uv.y) * 10.5 - abs(uv.x) * 3.2));
        float core = exp(-r * r * 12.0);
        float glintAlpha = saturate((core * 0.92 + star * 0.48) * conc * (0.25 + 0.75 * sunVis));
        clip(glintAlpha - 0.02);
        if (MaterialPass > 0.5) return float4(0, 0, 0, glintAlpha);
        float3 glintCol = lerp(float3(0.90, 0.95, 0.99), float3(1.0, 1.0, 1.0), core) * (0.88 + 0.14 * sunVis) * lightLevel * skyNeutral;
        return float4(SnowReflectance(glintCol), glintAlpha);
    }

    // Subpixel coverage of a small broken crystal. The mesh sets its screen-space size.
    if (form > 0.55) {
        float facet = max(abs(uv.x + uv.y * 0.18), abs(uv.y - uv.x * 0.24));
        float edge = max(facet, abs(uv.x - uv.y) * 0.72);
        float alpha = conc * (1.0 - smoothstep(0.42, 0.94, edge + (grainTex.r - 0.5) * 0.18));
        clip(alpha - 0.012);
        if (MaterialPass > 0.5) return float4(0, 0, 0, alpha);

        float2 sunDir2 = GrainKey(input.LightUv).xy;
        float2 facetNormal = float2(uv.x * .5, uv.y + .42);
        float dirLit = saturate(.55 + .45 * dot(facetNormal, sunDir2) * rsqrt(.0001 + dot(facetNormal, facetNormal)));
        float3 shadowCol = float3(0.74, 0.83, 0.93);
        float3 litCol = float3(0.95, 0.97, 0.99);
        float3 albedo = lerp(shadowCol, litCol, dirLit * (0.76 + 0.24 * grainTex.r));
        albedo = lerp(albedo, float3(0.48, 0.08, 0.09), stain * 0.85);
        float3 color = SnowReflectance(albedo * (0.90 + 0.10 * sunVis) * lightLevel * skyNeutral);
        return float4(saturate(color), alpha);
    }

    // Fine snow tears into sheared strands. Sample in material coordinates
    // so the holes travel with the parcel, independent of camera movement.
    float2 nCoord = uv * float2(2.4, 3.9) + float2(seed * 0.71, seed * 1.13);
    float warpN = Noise(nCoord * .74 + float2(5.2, 1.7)) - .5;
    float wisp = Fbm3(nCoord + float2(1.05, 2.45) * warpN);
    float feather = 1 - smoothstep(.60, .98, r);
    float across = abs(uv.y + .32 * warpN + .17 * uv.x);
    float sheet = 1 - smoothstep(.06, .72, across);
    float pores = smoothstep(.34, .68, wisp + .16 * warpN);
    float density = conc * feather * sheet * (.09 + 1.18 * pores);
    if (form > .44 && form <= .55)
        density = min(.58, conc * feather * (.34 + .68 * pores));
    clip(density - 0.008);

    float shadeTop = saturate(0.45 + 0.55 * uv.y);
    float3 mistShadow = float3(0.74, 0.825, 0.925);
    float3 mistBright = float3(0.95, 0.97, 0.99);
    float3 baseCol = lerp(mistShadow, mistBright, saturate(shadeTop * 0.56 + wisp * 0.44));
    baseCol = lerp(baseCol, float3(0.52, 0.10, 0.11), stain * 0.82);
    float3 color = SnowReflectance(baseCol * (0.90 + 0.10 * sunVis) * lightLevel * skyNeutral);

    if (MaterialPass > 0.5) return float4(0, 0, 0, saturate(density));
    return float4(saturate(color), saturate(density));
}

float4 AirClodsPS(SnowVertexOut input) : COLOR0 {
    float2 uv = float2(input.Material.x, input.Material.y * 2.0 - 1.0);
    float comp = saturate(input.Material.z);
    float seed = input.Material.w;
    float stain = saturate(input.Detail.z);
    float form = input.Relief.x;

    // Sample real tileable SnowSurfaceTex grain at dual frequencies for sculpted 3D snow chunks
    float2 texUv = uv * 0.65 + float2(frac(seed * 0.193), frac(seed * 0.317));
    float4 mat = tex2D(CoverSampler, texUv);

    float r = length(uv);
    clip(1.0 - r);

    // Distinguish MLS-MPM small granular kick-up crumbs (form 1.05 / 1.85) from real avalanche/shovel slabs (form 1.0 / 2.0)
    float isGranularLoose = (form > 1.02 && form < 1.40) ? 1.0 : 0.0;
    float isGranularCrust = (form >= 1.40 && form < 1.92) ? 1.0 : 0.0;
    float isGranular = max(isGranularLoose, isGranularCrust);

    // Cohesive rounded snow clump / crust chunk SDF (granular crumbs shrink & erode into soft irregular powder tufts -> ZERO floating pebble beads!)
    float flatAspect = form > 1.5 ? (1.14 + 0.14 * frac(seed * 0.73)) : (1.02 + 0.10 * frac(seed * 0.41));
    float granScale = lerp(1.0, 1.32, isGranularLoose) * lerp(1.0, 1.18, isGranularCrust);
    float2 p = float2(uv.x, uv.y * flatAspect) * granScale;
    float baseAng = frac(seed * 0.371) * 6.2831853;
    float dPoly = -1.0;
    [unroll] for (int fi = 0; fi < 5; fi++) {
        float a = baseAng + fi * 1.256637 + sin(seed * 2.1 + fi * 3.7) * 0.16;
        float2 nF = float2(cos(a), sin(a));
        float planeDist = 0.66 + 0.10 * frac(seed * (0.19 + fi * 0.17));
        dPoly = max(dPoly, dot(p, nF) - planeDist);
    }
    // Blend smoothly toward rounded cohesive lump with organic fractal erosion on small granular spray
    float erodeAmp = lerp(0.085, 0.24, isGranular);
    float sd = lerp(dPoly, length(p) - 0.74, 0.48) - (mat.r - 0.5) * erodeAmp;
    // Scale-aware smooth antialiasing -> crisp chunks for avalanches, soft powder-feathered wisps for boot crumbs!
    float aaBase = clamp(0.14 + PixelMetres * 14.0, 0.14, 0.36);
    float aaGran = clamp(0.32 + PixelMetres * 18.0, 0.32, 0.56);
    float aaClod = lerp(aaBase, aaGran, isGranular);
    float alpha = smoothstep(aaClod, -aaClod * 0.65, sd);
    alpha *= lerp(1.0, 0.46, isGranularLoose) * lerp(1.0, 0.62, isGranularCrust);
    clip(alpha - 0.04);

    float2 sunDir2 = GrainKey(input.LightUv).xy;
    float sunVis = GrainKey(input.LightUv).z;
    float lightLevel = saturate(Sun.w);
    float3 skyNeutral = lerp(float3(1.0, 1.0, 1.0), saturate(Sky.rgb + 0.25), 0.10);

    // Rich 3D fractured-chunk lighting: bright sunlit upper facets vs crisp arctic-blue underside shadow + SSS edge
    float2 microN = (mat.gb * 2.0 - 1.0) * 0.75;
    float nz = sqrt(saturate(1.0 - dot(p * 0.90, p * 0.90)));
    float3 N = normalize(float3(p.x * 0.92 + microN.x, p.y * 0.96 + microN.y, nz + 0.22));
    float3 L = normalize(float3(sunDir2, .62));
    float ndl = saturate(dot(N, L) * 0.58 + 0.44);
    float underShade = smoothstep(0.35, -0.70, N.y);
    float topSss = smoothstep(0.25, 0.95, N.y) * smoothstep(-0.24, 0.0, sd) * 0.075;
    float fractureBevel = saturate(mat.a * 0.70 + (mat.r - 0.5) * 0.65) * 0.09;

    float3 shadowCol = lerp(float3(0.62, 0.73, 0.865), float3(0.55, 0.675, 0.83), comp * 0.45 + underShade * 0.40);
    float3 brightCol = lerp(float3(0.955, 0.972, 0.992), float3(0.92, 0.95, 0.985), comp * 0.22);
    float grainVar = (mat.r - 0.5) * 0.16;
    float3 albedo = lerp(shadowCol, brightCol, smoothstep(.15,.88,lerp(.54,ndl,.40 + .60 * sunVis))) * (1.0 + grainVar) + topSss + fractureBevel * ndl;
    albedo = lerp(albedo, float3(0.46, 0.07, 0.08), stain * 0.88);

    float3 color = SnowReflectance(albedo * (0.92 + 0.08 * sunVis) * lightLevel * skyNeutral);

    if (MaterialPass > 0.5) return float4(0, 0, 0, alpha);
    return float4(saturate(color), alpha);
}

technique AirPowder {
    pass P0 { VertexShader = compile VS_PROFILE AirVS(); PixelShader = compile PS_PROFILE AirPowderPS(); }
}

technique AirClods {
    pass P0 { VertexShader = compile VS_PROFILE AirVS(); PixelShader = compile PS_PROFILE AirClodsPS(); }
}

// -------------------------------------------------------------------------
// Technique 3: ChainCover (Reconstructed Unified Polar Snow Pipeline)
// - Paired 2-row HalfVector4 SnowProfileAtlas:
//     Row 2*r   : (hBack, hTread, compaction, stain)       [4-tap C2 Cubic B-Spline + exact derivatives]
//     Row 2*r+1 : (crust, signed contact, tread signature, skyExp) [2-tap linear lookup]
// - Dual-scale crystal-albedo.png (CoverAlbedo) physical snow grain + subtle firn stratigraphy
// - Gravity-biased FreeEave analytical SDF snow pillows & cornice overhangs
// - Beer-Lambert glacial-slate recessed footprint/rut cavity shading strictly in [hTread .. hBack] (Pass 0)
// - Selective feathered Pass 1 foreground collar ONLY over active depressions / live contacts
// - Neutral-ice view-dependent frost micro-glints driven by sun & LightMapTex (zero rainbow artifacts)
// - Compatible with DX11 (vs_4_0/ps_4_0) and OpenGL (vs_3_0/ps_3_0)
// -------------------------------------------------------------------------

struct ChainVertexIn {
    float2 Position : POSITION0;
    float4 SegOT    : TEXCOORD0; // (A.x, A.y, T.x, T.y) in station-local Y-UP metres
    float4 SegRA    : TEXCOORD1; // (segArcLen, chunkNodeOrigin, invNodeStep, atlasPrimaryRowV)
    float4 EaveP    : TEXCOORD2; // (arcDistLeft, arcDistRight, leftIsFreeEave, rightIsFreeEave)
};

struct ChainVertexOut {
    float4 Position : SV_POSITION;
    float2 WorldPos : TEXCOORD0; // station-local Y-UP metres
    float4 SegOT    : TEXCOORD1;
    float4 SegRA    : TEXCOORD2;
    float4 EaveP    : TEXCOORD3;
    float4 ClipPos  : TEXCOORD4;
};

ChainVertexOut ChainCoverVS(ChainVertexIn input) {
    ChainVertexOut o;
    o.Position = mul(float4(input.Position.xy, 0.0, 1.0), MatrixTransform);
    o.WorldPos = float2(input.Position.x, -input.Position.y);
    // Subtract the origin at vertices, before interpolating over a long
    // roof. This preserves fractional column positions far from (0,0).
    o.SegOT = float4(o.WorldPos - input.SegOT.xy, input.SegOT.zw);
    o.SegRA = input.SegRA;
    o.EaveP = input.EaveP;
    o.ClipPos = o.Position;
    return o;
}

// Irradiance is multiplied once by GameScreen, after both cover passes.
// Only relative direction and contrast belong in the material response.
struct SnowLighting {
    float3 direction;
    float contrast;
    float sparkle;
    float lamp;
};

SnowLighting ReadSnowLighting(float4 clipPos, float exposure) {
    float2 uv = saturate(clipPos.xy / max(abs(clipPos.w), .00001) * float2(.5, -.5) + .5);
    float3 sky = float3(exposure, exposure, 0);
    float lamp = 0;
    float2 gradient = 0;
    if (SnowLightWindow.x > 0) {
        sky = tex2Dlod(SkyVisibilitySampler, float4(uv,0,0)).rgb;
        // A 15 cm world-space baseline independent of resolution, zoom
        // and roll. The centre value gates relief but never adds albedo.
        float2 x = LightMapParams.xy * .075;
        float2 y = LightMapParams.zw * .075;
        float centre = LocalPower(uv);
        gradient.x = LocalPower(uv+x) - LocalPower(uv-x);
        gradient.y = LocalPower(uv+y) - LocalPower(uv-y);
        gradient *= rsqrt(.0025 + 4*centre);
        lamp = smoothstep(.015,.245,LampResponse(centre));
    }
    float solar = sky.g * Sun.z;
    float lunar = sky.b * Moon.z;
    float2 beam = Sun.xy * solar + Moon.xy * lunar;
    beam += lamp * gradient * rsqrt(.0016 + dot(gradient, gradient)) * .24;
    SnowLighting result;
    result.direction = normalize(float3(beam.x, beam.y + .055, .125));
    result.lamp = lamp;
    result.contrast = saturate(3.2 * (solar + lunar) + lamp * .72);
    result.sparkle = saturate(3.8 * solar + 1.8 * lunar + lamp);
    return result;
}

// The cut face follows deposition depth. Broad strata stay visible when
// the crystal texture reaches its coarsest mip level.
float3 Firn(float2 wp, float depth, float height, float packing, float warp, float grain) {
    float level = wp.y - .24 * height;
    float fold = Noise(float2(.72 * wp.x, level * 2.8)) - .5;
    float bed = level + .048 * fold + .012 * warp;
    float veil = Noise(float2(wp.x * .50, bed * 7.5));
    float seam = Noise(float2(wp.x * 1.3, bed * 27.0 + veil));
    float buried = smoothstep(.025, .20, depth);
    float crustLine = smoothstep(.60, .94, seam) * smoothstep(.2,.8,veil);
    float strata = buried * ((veil - .5) * .115 + (seam - .5) * .046 - crustLine * .054);
    float3 attenuation = exp(-depth * float3(4.65, 3.74, 2.65));
    float3 base = lerp(float3(.565,.672,.789), float3(.939,.961,.99), attenuation);
    return base * (1.0 + strata + grain * lerp(1.0,.62,buried)) *
           (1.0 - packing * float3(.146,.096,.052));
}

float4 ChainCoverPS(ChainVertexOut input) : COLOR0 {
    float2 offset = input.SegOT.xy;
    float2 T = input.SegOT.zw;
    float segLen = max(input.SegRA.x, 1e-4);

    float2 wp = input.WorldPos;
    float txSafe = max(T.x, 0.002);
    float spanX = max(segLen * T.x, 1e-4);
    float segSlope = T.y / txSafe;
    float dxFromA = offset.x;
    float uRaw = dxFromA / txSafe;
    float uClamped = clamp(uRaw, 0.0, segLen);
    float hPerp = offset.y - clamp(dxFromA, 0.0, spanX) * segSlope;

    // Smooth vertex-averaged seam tangent slope (bit-identical across every vertical seam!)
    float smoothSlope = input.EaveP.z;

    // Hoist all texture fetches BEFORE dynamic clips/branches for OpenGL ps_3_0 compliance!
    // SnowSurfaceTex.png baked RGBA Polar Material Map:
    //   R = granular height [0..1]
    //   G,B = tileable Sobel micro-normals * 0.5 + 0.5
    //   A = crystalline facet / fracture sparkle mask [0..1]
    float detailFade = 1.0 - smoothstep(0.014, 0.048, PixelMetres);
    float2 texUvMacro = float2(wp.x * 0.52 + wp.y * 0.06, -wp.x * 0.04 + wp.y * 0.58);
    float2 texUvCrisp = float2(wp.x * 1.95 + wp.y * 0.18, -wp.x * 0.14 + wp.y * 2.05) + float2(0.31, 0.17);
    float4 matLo = tex2D(CoverSampler, texUvMacro);
    float4 matHi = tex2D(CoverSampler, texUvCrisp);
    // Subtle wind-packed horizontal sastrugi beds strictly in world space (never coupled to 1D height steps!)
    float2 bedUv = float2(wp.x * 0.38, wp.y * 2.25 - wp.x * 0.07 + (matLo.r - 0.5) * 0.16);
    float4 matBed = tex2D(CoverSampler, bedUv);

    // Reject well below bottom skirt (matches SnowChainMesh.BottomSkirtMetres = 0.055)


    // Shape-preserving C1 Monotone Cubic Hermite (PCHIP minmod) across p0..p3:
    // Passes EXACTLY through p1 and p2 (zero depth loss on narrow 2-4 node footprints!),
    // strictly monotone (ZERO overshoot/ringing), division-free for OpenGL ps_3_0!
    float sNode = input.SegRA.y + uClamped * input.SegRA.z;
    float iBase = floor(sNode);
    float f = sNode - iBase;
    float f2 = f * f;
    float f3 = f2 * f;

    float h00 = 2.0 * f3 - 3.0 * f2 + 1.0;
    float h10 = f3 - 2.0 * f2 + f;
    float h01 = -2.0 * f3 + 3.0 * f2;
    float h11 = f3 - f2;

    float dh00 = 6.0 * f2 - 6.0 * f;
    float dh10 = 3.0 * f2 - 4.0 * f + 1.0;
    float dh01 = -6.0 * f2 + 6.0 * f;
    float dh11 = 3.0 * f2 - 2.0 * f;

    float invW = AtlasInfo.x;
    float invH = AtlasInfo.y;
    float pad = AtlasInfo.z;
    float rowV = input.SegRA.w;
    float rowV2 = rowV + invH;
    float u0 = (pad + iBase - 0.5) * invW;

    float4 p0 = tex2D(ProfileSampler, float2(u0, rowV));
    float4 p1 = tex2D(ProfileSampler, float2(u0 + invW, rowV));
    float4 p2 = tex2D(ProfileSampler, float2(u0 + invW * 2.0, rowV));
    float4 p3 = tex2D(ProfileSampler, float2(u0 + invW * 3.0, rowV));

    // Row 2*r+1: 2-tap linear secondary state (crust, frontMask, skyExposure, meltFilm)
    float4 s1 = tex2D(ProfileSampler, float2(u0 + invW, rowV2));
    float4 s2 = tex2D(ProfileSampler, float2(u0 + invW * 2.0, rowV2));
    float4 sec = lerp(s1, s2, f);
    float crust = saturate(sec.x);
    float frontMask = saturate(sec.y);
    float skyExp = saturate(sec.z);

    float4 d0 = p1 - p0;
    float4 d1 = p2 - p1;
    float4 d2 = p3 - p2;
    float4 a0 = abs(d0);
    float4 a1 = abs(d1);
    float4 a2 = abs(d2);
    float4 sgn1 = step(0.0, d1) * 2.0 - 1.0;
    float4 m1 = step(1e-8, d0 * d1) * sgn1 * min(min(a0, a1) * 1.5, 0.5 * (a0 + a1));
    float4 m2 = step(1e-8, d1 * d2) * sgn1 * min(min(a1, a2) * 1.5, 0.5 * (a1 + a2));

    float4 prof = h00 * p1 + h10 * m1 + h01 * p2 + h11 * m2;
    float hBack = max(prof.x, 0.0);
    float hTread = clamp(prof.y, 0.0, hBack);
    float comp = saturate(prof.z);
    float stain = saturate(prof.w);

    clip(min(hPerp + .055, hBack - .008));

    float invStep = input.SegRA.z;
    float dhBack_du = (dh00 * p1.x + dh10 * m1.x + dh01 * p2.x + dh11 * m2.x) * invStep;
    float dhTread_du = (dh00 * p1.y + dh10 * m1.y + dh01 * p2.y + dh11 * m2.y) * invStep;

    float troughDepth = max(0.0, hBack - hTread);
    float isFrontPass = PassLayer > 0.5 ? 1.0 : 0.0;

    // Pass 1: Unconditional 2.5D foreground snow skirt along HFront = HTread + (HBack - HTread) * FrontLipRatio.
    // Opaque across the top FrontSkirtOpaque (0.50m), dissolving smoothly into Pass 0 across [0.50m .. 0.65m]
    // so boots & ankles stay buried even in deep drifts while lower decks, alcoves, open doors, and stairs stay clear.
    float frontLipRatio = FrontSkirtParams.x > 0.01 ? FrontSkirtParams.x : 0.48;
    float skirtOpaque = FrontSkirtParams.y > 0.01 ? FrontSkirtParams.y : 0.50;
    float skirtFadeEnd = FrontSkirtParams.z > skirtOpaque + 0.01 ? FrontSkirtParams.z : 0.65;

    float hFront = hTread + troughDepth * frontLipRatio;
    float dhFront_du = dhTread_du + (dhBack_du - dhTread_du) * frontLipRatio;
    float belowFront = hFront - hPerp;
    float skirtMask = 1.0 - smoothstep(skirtOpaque, skirtFadeEnd, belowFront);

    if (isFrontPass > 0.5) {
        clip(hFront - 0.030);
        clip(frontMask - 0.015);
        clip(skirtFadeEnd - belowFront);
    }

    float H = isFrontPass > 0.5 ? hFront : hBack;
    // A shared tangent through the shoulder avoids a second rim highlight.
    float sharedGradient = .5 * (dhFront_du + dhBack_du);
    float dH_du = lerp(sharedGradient, isFrontPass > .5 ? dhFront_du : dhBack_du,
        smoothstep(.025, .14, troughDepth));
    clip(H - 0.006);

    // Wall ends encode 50000 + wallDist so analytical FreeEave SDF runs ONLY on genuine unsupported eaves!
    float isLeftWall = input.EaveP.x > 25000.0 ? 1.0 : 0.0;
    float isRightWall = input.EaveP.y > 25000.0 ? 1.0 : 0.0;
    float rawDistL = (isLeftWall > 0.5 ? (input.EaveP.x - 50000.0) : input.EaveP.x) + uRaw;
    float rawDistR = (isRightWall > 0.5 ? (input.EaveP.y - 50000.0) : input.EaveP.y) + (segLen - uRaw);
    float dLeft = isLeftWall > 0.5 ? 50000.0 : rawDistL;
    float dRight = isRightWall > 0.5 ? 50000.0 : rawDistR;
    float leftCloser = dLeft < dRight ? 1.0 : 0.0;
    float dEave = leftCloser > 0.5 ? dLeft : dRight;
    float eaveSign = leftCloser > 0.5 ? -1.0 : 1.0;

    float totalSpan = rawDistL + rawDistR;
    float R = min(0.030 + H * 0.34, totalSpan * 0.24);
    float overhang = clamp(H * (0.04 + 0.06 * crust), 0.006, 0.055);
    float cy = clamp(H * 0.42, 0.006, max(0.008, H - 0.010));
    float rx = R + overhang;
    float ryTop = max(H - cy, 0.012);
    float ryBot = max(cy, 0.012);

    float totalSlope = smoothSlope + dH_du / txSafe;
    float invSlopeNorm = rsqrt(1.0 + totalSlope * totalSlope);
    float sd = (hPerp - H) * invSlopeNorm;
    float2 localN = float2(-totalSlope, 1.0) * invSlopeNorm;

    if (dEave < R) {
        // Unified C1-continuous FreeEave SDF (proven side_join_jump=0.00105, top_join_jump=0.00058)
        float vBot = saturate(hPerp / ryBot);
        float tuck = vBot * vBot * (3.0 - 2.0 * vBot);
        float xEdge = R + overhang * tuck;
        float xRel = R - dEave;
        float qx = max(0.0, xRel - (xEdge - rx));
        float qy = max(0.0, hPerp - cy);
        if (qx > 0.0 && qy > 0.0) {
            float ex = qx / rx;
            float ey = qy / ryTop;
            float el = sqrt(ex * ex + ey * ey);
            float2 g = float2(ex / rx, ey / ryTop);
            float gLen = max(length(g), 1e-4);
            sd = (el - 1.0) * (el / gLen);
            localN = float2(eaveSign * g.x, g.y) / gLen;
        } else if (hPerp < 0.0 && dEave < 0.0) {
            sd = length(float2(-dEave, -hPerp));
            localN = float2(eaveSign * 0.7071, -0.7071);
        } else {
            float dxSide = xRel - xEdge;
            float dyTop = hPerp - H;
            if (dxSide > dyTop) {
                float slopeWall = overhang * (6.0 * vBot * (1.0 - vBot)) / ryBot;
                float invW = rsqrt(1.0 + slopeWall * slopeWall);
                sd = dxSide * invW;
                localN = float2(eaveSign, -slopeWall) * invW;
            } else {
                sd = dyTop;
                localN = float2(0.0, 1.0);
            }
        }
    } else {
        // Soft organic bevel at Wall ends so ladder/hatch jambs never look like a 90-degree CAD knife-cut
        float dWall = min(isLeftWall > 0.5 ? rawDistL : 50000.0, isRightWall > 0.5 ? rawDistR : 50000.0);
        float wallBevel = min(0.16, min(H * 0.44, totalSpan * 0.26));
        if (dWall < wallBevel && hPerp > H - wallBevel) {
            float wx = max(wallBevel - dWall, 0.0);
            float wy = max(hPerp - (H - wallBevel), 0.0);
            float sdWall = length(float2(wx, wy)) - wallBevel;
            sd = max(sd, sdWall);
        }
    }

    // World-space relief shared by the back face and the foreground lip.
    float macroH = matLo.r - .5;
    float fineH = (matHi.r - .5) * detailFade;
    float2 microN = (matLo.gb * 2.0 - 1.0) * .24 + (matHi.gb * 2.0 - 1.0) * (.27 * detailFade);
    float powder = (1.0 - comp) * (1.0 - .65 * crust);
    float2 driftUv = float2(wp.x * 3.7, wp.y * 11.0);
    float3 fold = NoiseGrad(driftUv);
    float windFold = fold.x - .5;
    float clump = Noise(driftUv * float2(3.2, 2.6) + fold.x) - .5;
    // World-space silhouette relief is strictly zoom-invariant (keep zoom-faded fineH for shading/normals only).
    // Analytic coverage of a unit-normal edge. A mip change or a
    // neighbouring clipped pixel must never change the silhouette.
    float relief = (windFold * .020 + clump * .006) *
                   smoothstep(.012,.065,H) * (.32 + .68 * powder);
    float sdEdge = sd - relief;
    float aa = max(.00035, .62 * PixelMetres);
    float alpha = 1.0 - smoothstep(-aa, aa, sdEdge);
    float baseCut = -.009 + .005 * windFold;
    alpha *= smoothstep(baseCut - 0.008, baseCut + 0.004, hPerp);
    alpha *= lerp(1.0, frontMask * skirtMask, isFrontPass);
    clip(alpha - 0.015);

    if (MaterialPass > 0.5) {
        return float4(0.0, 0.0, 0.0, alpha);
    }

    // Diagnostic-only Pass 1 bright-green false-color mask (FrontSkirtParams.w == 0 in all normal play)
    if (isFrontPass > 0.5 && FrontSkirtParams.w > 0.5) {
        return float4(0.08, 1.0, 0.18, alpha);
    }

    // -------------------------------------------------------------------------
    // Physically Grounded Polar Snow Optics (shared world-space shading between Pass 0 and Pass 1)
    // -------------------------------------------------------------------------
    SnowLighting lighting = ReadSnowLighting(input.ClipPos, skyExp);
    float depth = max(0.0, -sdEdge);
    float burial = max(0.0, hBack - hPerp);
    float skin = exp(-depth / .065);
    float ridge = exp(-depth / .018);
    float tread = exp(-abs(hTread - hPerp) / .05);
    // The newly exposed packed tread also shows along the loaded lip.
    float packed = comp * max(tread, skin * lerp(.48,.92,isFrontPass));
    float ice = crust * skin;
    float loose = powder * skin;
    float3 view = normalize(float3((CameraWorld.xy - wp) * .009, 1.0));
    float2 grainNormal = microN * (.38 + .85 * loose + .28 * ice);
    grainNormal -= fold.yz * float2(.11,.18) * skin;
    float3 normal = normalize(float3(lerp(float2(0,.27), localN, skin) + grainNormal, .89 - .30 * skin));
    float incidence = saturate(dot(normal, lighting.direction));
    float reliefLight = (incidence - .65) * lighting.contrast * (.13 + .22 * skin);

    float granular = (.155 * macroH + .145 * fineH + .075 * (matBed.r - .5));
    float grain = (granular + clump * .072 + microN.y * .064) * (1.0 - .60 * packed);
    float3 color = Firn(wp, depth, hBack, packed, windFold, grain);
    // A soft surface roll, followed by a cooler, porous cross-section.
    float terrace = smoothstep(.025,.11,depth + .022 * windFold);
    float transition = terrace * (1.0 - smoothstep(.11,.27,depth));
    color *= 1.0 + reliefLight - float3(.065,.046,.023) * transition;
    color *= 1.0 - ice * float3(.105,.068,.034);
    // Cold cut faces and small ridges respond to the same light gradient.
    float cut = (1.0 - abs(localN.y)) * skin;
    color *= 1.0 - float3(.19,.132,.068) * cut * (1.0 - incidence);
    color += float3(.062,.066,.070) * loose * incidence * lighting.contrast;
    // Ambient occlusion from the actual back wall and the loaded front rim.
    float opening = max(0.0, hBack - hFront);
    float cavity = smoothstep(.004, .052, opening);
    float wallDepth = saturate(burial / max(.004, opening));
    float lip = smoothstep(.14, .8, localN.y);
    float facing = saturate(.5 + .5 * localN.x * lighting.direction.x);
    float horizon = opening * rsqrt(opening * opening + .0016);
    float shade = cavity * smoothstep(.06,1.0,wallDepth) * (.25 + .29 * horizon) * .55;
    // Opposing banks of the same cut have different sky view factors.
    float flank = saturate(abs(dhTread_du - dhBack_du) * .52);
    float slopeShadow = flank * (.25 + .75 * (1 - facing)) * lighting.contrast;
    shade += .09 * cavity * slopeShadow * smoothstep(.02,.12,burial);
    float roll = exp(-depth / .112);
    float bank = (roll - ridge) * cavity * (.96 + .24 * clump);
    float occlusion = lerp(shade, bank * (.30 + .16 * slopeShadow), isFrontPass);
    color *= 1.0 - occlusion * float3(.93,.81,.65);
    color += float3(.074,.077,.080) * ridge * lip * (.45 + .55 * facing) *
             (1.0 + isFrontPass * cavity) * (.07 + .93 * lighting.contrast);
    float ground = 1.0 - smoothstep(-.004, .048 + macroH * .014, hPerp);
    float side = 1.0 - smoothstep(0,.16,min(rawDistL,rawDistR));
    color *= 1.0 - (1.0 - skin) * (.16 * ground + .085 * side + .13 * saturate(-localN.y));

    float wet = smoothstep(.02,.87,sec.w) * max(skin, tread);
    color *= 1.0 - wet * float3(.51,.46,.39);
    float stainOnSkin = stain * max(skin, tread) * smoothstep(.005, .025, hPerp);
    color *= lerp(1.0, float3(.78,.24,.22) * exp(-float3(.62,7.92,9.24) * stainOnSkin),
                  smoothstep(.02,.82,stainOnSkin));

    // No camera-phase noise. Crystals are attached to the material and
    // become a broad lobe as their footprint shrinks below one pixel.
    float3 halfVector = lighting.direction + view;
    float ndh = saturate(dot(normal, halfVector) * rsqrt(max(.00001, dot(halfVector, halfVector))));
    float facet = smoothstep(.38, .82, matHi.a) * smoothstep(.42,.87,matHi.r);
    float resolved = (1.0 - smoothstep(.004,.016,PixelMetres)) * saturate(SnowQuality);
    float specular = pow(ndh, 18.0) * (.04 * packed + .10 * ice + .15 * wet);
    specular += pow(ndh, 8.0) * loose * lerp(.008, .22 * facet, resolved);
    color += lighting.sparkle * (1.0 - stainOnSkin) * specular;
    // The engine applies its 2x LightMap multiply after this pass. A narrow
    // local beam scatters out of the porous cut face with increasing depth.
    // Leave diffuse sky light and the lit crown alone.
    float transmission = exp2(-depth * lerp(6.5, 9.0, packed));
    color *= 1.0 - lighting.lamp * (1.0 - transmission) * float3(.43,.39,.33);
    return float4(saturate(SnowReflectance(color)), alpha);
}

technique ChainCover {
    pass P0 { VertexShader = compile VS_PROFILE ChainCoverVS(); PixelShader = compile PS_PROFILE ChainCoverPS(); }
}
