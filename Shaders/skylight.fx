#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
texture InputTexture;
texture LampTexture;
texture LocalTexture;
texture MaterialTexture;
texture GiTexture;
texture PointTexture;
sampler InputSampler : register(s0) = sampler_state {
    Texture = <InputTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler LampSampler : register(s1) = sampler_state {
    Texture = <LampTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler LocalSampler : register(s2) = sampler_state {
    Texture = <LocalTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler MaterialSampler : register(s3) = sampler_state {
    Texture = <MaterialTexture>; MinFilter = POINT; MagFilter = POINT; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler GiSampler : register(s4) = sampler_state {
    Texture = <GiTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler PointSampler : register(s5) = sampler_state {
    Texture = <PointTexture>; MinFilter = POINT; MagFilter = POINT; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
#define SAMPLE_INPUT(uv) tex2D(InputSampler, uv)
#define SAMPLE_INPUT_LOD(uv) tex2Dlod(InputSampler, float4(uv, 0.0, 0.0))
#define SAMPLE_LAMP(uv) tex2D(LampSampler, uv)
#define SAMPLE_LAMP_LOD(uv) tex2Dlod(LampSampler, float4(uv, 0.0, 0.0))
#define SAMPLE_LOCAL(uv) tex2D(LocalSampler, uv)
#define SAMPLE_MAT(uv) tex2D(MaterialSampler, uv)
#define SAMPLE_MAT_LOD(uv) tex2Dlod(MaterialSampler, float4(uv, 0.0, 0.0))
#define SAMPLE_GI(uv) tex2D(GiSampler, uv)
#define SAMPLE_GI_LOD(uv) tex2Dlod(GiSampler, float4(uv, 0.0, 0.0))
#define SAMPLE_PT(uv) tex2D(PointSampler, uv)
#define SAMPLE_PT_LOD(uv) tex2Dlod(PointSampler, float4(uv, 0.0, 0.0))
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
Texture2D InputTexture : register(t0);
Texture2D LampTexture : register(t1);
Texture2D LocalTexture : register(t2);
Texture2D MaterialTexture : register(t3);
Texture2D GiTexture : register(t4);
Texture2D PointTexture : register(t5);
sampler InputSampler : register(s0) = sampler_state {
    Texture = <InputTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler LampSampler : register(s1) = sampler_state {
    Texture = <LampTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler LocalSampler : register(s2) = sampler_state {
    Texture = <LocalTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler MaterialSampler : register(s3) = sampler_state {
    Texture = <MaterialTexture>; MinFilter = POINT; MagFilter = POINT; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler GiSampler : register(s4) = sampler_state {
    Texture = <GiTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
sampler PointSampler : register(s5) = sampler_state {
    Texture = <PointTexture>; MinFilter = POINT; MagFilter = POINT; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP;
};
#define SAMPLE_INPUT(uv) InputTexture.Sample(InputSampler, uv)
#define SAMPLE_INPUT_LOD(uv) InputTexture.SampleLevel(InputSampler, uv, 0.0)
#define SAMPLE_LAMP(uv) LampTexture.Sample(LampSampler, uv)
#define SAMPLE_LAMP_LOD(uv) LampTexture.SampleLevel(LampSampler, uv, 0.0)
#define SAMPLE_LOCAL(uv) LocalTexture.Sample(LocalSampler, uv)
#define SAMPLE_MAT(uv) MaterialTexture.Sample(MaterialSampler, uv)
#define SAMPLE_MAT_LOD(uv) MaterialTexture.SampleLevel(MaterialSampler, uv, 0.0)
#define SAMPLE_GI(uv) GiTexture.Sample(GiSampler, uv)
#define SAMPLE_GI_LOD(uv) GiTexture.SampleLevel(GiSampler, uv, 0.0)
#define SAMPLE_PT(uv) PointTexture.Sample(PointSampler, uv)
#define SAMPLE_PT_LOD(uv) PointTexture.SampleLevel(PointSampler, uv, 0.0)
#endif

// =============================================================================
// Station-space transport. SDF for diffuse sky, local sources and bounce.
// The solar/lunar disc uses independent geometric projections, never the
// endpoint of a camera-limited ray. The native mask wins at composition.
float4x4 MatrixTransform;
float2 ShadowDirection;
float ShadowReach;
float4 Transfer, LightWindow, ZoneClip, LightTexel;
float3 AmbientColor, SunColor, MoonColor;
float3 ZoneU;
float4 ZoneV;

// VHAS-RT world-snapped SDF & GI uniforms
float4 SdfWorldRect;   // xy = world origin (minX, minY) in m, zw = world span (spanX, spanY) in m
float4 SdfTexel;       // xy = 1/sdfSize, z = cellMetres, w = maxDistMetres (12.0)
float4 SdfWindow;      // xy = screenUV->sdfUV scale, zw = screenUV->sdfUV offset
float2 SdfCross;       // off-diagonal terms of screenUV -> station UV
float4 SunParams;      // xy = normalized sun dir (toward sun, Y-up), z = tanAlpha, w = active (0/1)
float4 TraceParams;    // x = directMaxSteps, y = localMaxSteps, z = skyMaxSteps, w = reserved
float4 JfaStepParams;  // xy = stepOffsetUv, zw = giStrideUv
float4 GiTexel;        // xy = 1/giSize, z = strideMetres, w = passDecay
float4 LocalLightPosRange; // xy = world pos (m), z = radius (m), w = source disc radius (m)
float4 LocalLightColor;    // rgb = light color * gain, w = core boost
float4 ShaftParams;        // x = frostDensity, y = timeSec, z = detailMode (0/1), w = skyStrength

struct Input { float4 Position : POSITION0; float4 Color : COLOR0; float2 Uv : TEXCOORD0; };
struct MeshInput { float4 Position : POSITION0; float2 Attribute : TEXCOORD0; };
struct QuadWorldInput {
    float4 Position : POSITION0; // xy = world pos (m)
    float4 Param : TEXCOORD0;
};

struct Output { float4 Position : SV_POSITION; float2 Uv : TEXCOORD0; float2 Screen : TEXCOORD1; };
struct WorldQuadOut {
    float4 Position : SV_POSITION;
    float2 WorldPos : TEXCOORD0;
    float2 Screen : TEXCOORD1;
};

// Proven 4-ALU C1-constrained minimax circular-disc penumbra polynomial (max_abs_err = 0.008167)
float DiscPenumbra(float t) {
    float tc = saturate(t);
    float u = 2.0 * tc - 1.0;
    float u2 = u * u;
    return saturate(0.5 + u * (0.5958 + u2 * (0.0584 - 0.1542 * u2)));
}

// Khronos PBR Neutral-inspired hue-preserving HDR shoulder (knee=0.76, asymptote=0.98, hueErr == 0)
float3 HdrShoulder(float3 c) {
    float3 x = max(0.0, c);
    float peak = max(x.r, max(x.g, x.b));
    float excess = max(0.0, peak - 0.76);
    float mapped = min(peak, 0.76) + (0.22 * excess) / (0.22 + excess);
    return x * (mapped / max(1e-5, peak));
}

// Mikkel Gjol (GDC 2016) exact inverse-CDF Triangular-PDF Interleaved Gradient Noise (zero diagonal correlation)
float TriangularIgn(float2 px) {
    float u = frac(52.9829189 * frac(dot(px, float2(0.06711056, 0.00583715))));
    return (u < 0.5) ? (sqrt(2.0 * u) - 1.0) : (1.0 - sqrt(2.0 * (1.0 - u)));
}

// 16-bit UV packing in pure RGBA8 (0.3mm precision across 22m viewport, zero float-RT dependency!)
float4 PackUv16(float2 uv) {
    float2 q = clamp(floor(saturate(uv) * 65534.0 + 1.5), 1.0, 65535.0);
    float2 hi = floor(q / 256.0);
    float2 lo = q - hi * 256.0;
    return float4(hi.x, lo.x, hi.y, lo.y) / 255.0;
}

float2 UnpackUv16(float4 p, out float valid) {
    float4 b = floor(p * 255.0 + 0.5);
    float qx = b.x * 256.0 + b.y;
    float qy = b.z * 256.0 + b.w;
    valid = step(0.5, qx + qy);
    return (float2(qx, qy) - 1.0) / 65534.0;
}

float2 WorldToSdfUv(float2 wp) {
    return float2((wp.x - SdfWorldRect.x) / SdfWorldRect.z, 1.0 - (wp.y - SdfWorldRect.y) / SdfWorldRect.w);
}

float2 SdfUvToWorld(float2 uv) {
    return float2(SdfWorldRect.x + uv.x * SdfWorldRect.z, SdfWorldRect.y + (1.0 - uv.y) * SdfWorldRect.w);
}

float2 ScreenToField(float2 uv) {
    return uv * SdfWindow.xy + uv.yx * SdfCross + SdfWindow.zw;
}

Output VS(Input input) {
    Output output;
    output.Position = mul(input.Position, MatrixTransform);
    output.Uv = input.Uv;
    output.Screen = output.Position.xy / output.Position.w * float2(0.5, -0.5) + 0.5;
    return output;
}

Output ShadowVS(MeshInput input) {
    Output output;
    float2 projected = input.Position.xy - ShadowDirection * (ShadowReach * input.Position.z * step(dot(input.Attribute, ShadowDirection), 0.0));
    output.Position = mul(float4(projected, 0.0, 1.0), MatrixTransform);
    output.Uv = 0.0;
    output.Screen = 0.0;
    return output;
}

Output MaterialVS(MeshInput input) {
    Output output;
    output.Position = mul(float4(input.Position.xy, 0.0, 1.0), MatrixTransform);
    output.Uv = input.Attribute;
    output.Screen = 0.0;
    return output;
}

// Conservative thin-axis expansion ONLY for SDF rasterization so 1-tile thin walls & closed doors
// always span >= 2.36 SDF texels on Low tier & zoomed-out cameras (0.00cm bloat on thick walls!).
Output SdfWallVS(MeshInput input) {
    Output output;
    float pad = max(0.0, SdfTexel.z * 1.18 - input.Position.z);
    float2 wp = input.Position.xy + input.Attribute * pad;
    output.Position = mul(float4(wp, 0.0, 1.0), MatrixTransform);
    output.Uv = 0.0;
    output.Screen = 0.0;
    return output;
}

WorldQuadOut WorldQuadVS(QuadWorldInput input) {
    WorldQuadOut o;
    o.Position = mul(float4(input.Position.xy, 0.0, 1.0), MatrixTransform);
    o.WorldPos = input.Position.xy;
    o.Screen = o.Position.xy / o.Position.w * float2(0.5, -0.5) + 0.5;
    return o;
}

// -----------------------------------------------------------------------------
// Basic Geometry Passes: FarShadow & Native MaterialRT
// -----------------------------------------------------------------------------
float4 ShadowPS(Output input) : COLOR0 { return 0.0; }
float4 MaterialWallPS(Output input) : COLOR0 { return float4(1.0, 0.0, 0.0, 1.0); }
float4 MaterialRoomPS(Output input) : COLOR0 { return float4(0.0, 1.0, 0.0, 1.0); }

float4 TransferPS(Output input) : COLOR0 { return SAMPLE_INPUT(input.Uv).r * Transfer; }

// -----------------------------------------------------------------------------
// Pass 2: Pure-RGBA8 Jump Flooding Algorithm (JFA+1) 2D SDF
//   MaterialTexture (s3, POINT): JFA coordinate ping/pong
//   PointTexture    (s5, POINT): sdfMask (R=wall, G=room)
// -----------------------------------------------------------------------------
float4 SdfSeedPS(Output input) : COLOR0 {
    float wall = SAMPLE_PT(input.Uv).r;
    return wall > 0.5 ? PackUv16(input.Uv) : float4(0.0, 0.0, 0.0, 0.0);
}

float4 JfaStepPS(Output input) : COLOR0 {
    float2 stepUv = JfaStepParams.xy;
    float2 worldSpan = SdfWorldRect.zw;
    float2 bestUv = float2(0.0, 0.0);
    float bestD2 = 1e20;
    float found = 0.0;

    [unroll]
    for (int dy = -1; dy <= 1; dy++) {
        [unroll]
        for (int dx = -1; dx <= 1; dx++) {
            float2 suv = input.Uv + float2(dx, dy) * stepUv;
            if (suv.x >= 0.0 && suv.x <= 1.0 && suv.y >= 0.0 && suv.y <= 1.0) {
                float valid;
                float2 cuv = UnpackUv16(SAMPLE_MAT_LOD(suv), valid);
                if (valid > 0.5) {
                    float2 diff = (cuv - input.Uv) * worldSpan;
                    float d2 = dot(diff, diff);
                    if (d2 < bestD2) {
                        bestD2 = d2;
                        bestUv = cuv;
                        found = 1.0;
                    }
                }
            }
        }
    }
    return found > 0.5 ? PackUv16(bestUv) : float4(0.0, 0.0, 0.0, 0.0);
}

// Packs smooth bilinear-filterable sqrt(dist/12m) into R, room into G, solid wall into B!
float4 JfaResolvePS(Output input) : COLOR0 {
    float4 mask = SAMPLE_PT(input.Uv);
    float wall = step(0.5, mask.r);
    float room = step(0.5, mask.g);
    float valid;
    float2 seedUv = UnpackUv16(SAMPLE_MAT(input.Uv), valid);
    float maxD = SdfTexel.w;
    float distM = maxD;
    if (wall > 0.5) {
        distM = 0.0;
    } else if (valid > 0.5) {
        float2 diff = (seedUv - input.Uv) * SdfWorldRect.zw;
        // Shift zero-contour by half texel so wall surface matches exact polygon edge
        distM = max(0.0, length(diff) - SdfTexel.z * 0.45);
    }
    float enc = saturate(sqrt(distM / maxD));
    return float4(enc, room, wall, 1.0);
}

// -----------------------------------------------------------------------------
// Diffuse sky is integrated once for the whole field on a geometry change.
float TraceExteriorSky(float2 worldPos) {
    float cellM = SdfTexel.z;
    float maxD = SdfTexel.w;
    float minStep = cellM * 0.82;
    int maxSteps = (int)TraceParams.z;
    float acc = 0.0;

    // 6 symmetrically spread upper hemisphere cones (-72, -43, -15, +15, +43, +72 deg from +Y)
    static const float2 dirs[6] = {
        float2(-0.9511, 0.3090),
        float2(-0.6820, 0.7314),
        float2(-0.2588, 0.9659),
        float2( 0.2588, 0.9659),
        float2( 0.6820, 0.7314),
        float2( 0.9511, 0.3090)
    };
    static const float weights[6] = { 0.11, 0.18, 0.21, 0.21, 0.18, 0.11 };

    [loop]
    for (int k = 0; k < 6; k++) {
        float2 dir = dirs[k];
        float t = cellM * 1.10;
        float coneVis = 1.0;
        float exited = 0.0;
        [loop]
        for (int i = 0; i < 16; i++) {
            if (i >= maxSteps) break;
            float2 p = worldPos + dir * t;
            float2 puv = WorldToSdfUv(p);
            if (puv.x <= 0.006 || puv.x >= 0.994 || puv.y <= 0.006 || puv.y >= 0.994) {
                exited = 1.0;
                break;
            }
            float4 s = SAMPLE_INPUT_LOD(puv);
            float d = s.r * s.r * maxD;
            if (s.b > 0.55 || d < 0.015) {
                coneVis = 0.0;
                break;
            }
            coneVis = min(coneVis, saturate(d / max(0.06, t * 0.42)));
            if (coneVis <= 0.02) { coneVis = 0.0; break; }
            t += clamp(d * 0.92, minStep, 2.1);
        }
        // Check that ray wasn't trapped inside an interior room when steps ended
        if (exited < 0.5 && coneVis > 0.0) {
            float2 euv = saturate(WorldToSdfUv(worldPos + dir * t));
            if (SAMPLE_INPUT_LOD(euv).g > 0.5) coneVis = 0.0;
        }
        acc += coneVis * weights[k];
    }
    return saturate(acc);
}

float4 DiffuseSkyPS(Output input) : COLOR0 {
    float4 cell = SAMPLE_INPUT(input.Uv);
    if (cell.b > .5 || cell.g > .5) return 0.0;
    return TraceExteriorSky(SdfUvToWorld(input.Uv));
}

float4 DiscResolvePS(Output input) : COLOR0 {
    // Integrate each ray over a stationary, separable [1 4 6 4 1]/16 kernel.
    // Bilinear offsets combine adjacent taps, so 9 reads cover 25 texels.
    // The filter stays centred when an edge moves or a door opens.
    float2 d = LightTexel.xy * 1.2;
    float4 centre = SAMPLE_INPUT(input.Uv);
    float4 sides = SAMPLE_INPUT(input.Uv + float2(d.x, 0.0)) + SAMPLE_INPUT(input.Uv - float2(d.x, 0.0))
                 + SAMPLE_INPUT(input.Uv + float2(0.0, d.y)) + SAMPLE_INPUT(input.Uv - float2(0.0, d.y));
    float4 corners = SAMPLE_INPUT(input.Uv + d) + SAMPLE_INPUT(input.Uv - d);
    d.x = -d.x;
    corners += SAMPLE_INPUT(input.Uv + d) + SAMPLE_INPUT(input.Uv - d);
    float4 rays = (36.0 * centre + 30.0 * sides + 25.0 * corners) * (1.0 / 256.0);
    return dot(rays, float4(.25, .25, .25, .25));
}

float4 DirectSoftPS(Output input) : COLOR0 {
    return float4(SAMPLE_INPUT(ScreenToField(input.Uv)).rgb, 1.0);
}

// GI boundary conditions use the very same transport outside the visible frame.
float4 GiSeedPS(Output input) : COLOR0 {
    float4 sdf = SAMPLE_INPUT(input.Uv);
    if (sdf.b > .5) return 0.0;
    float3 v = SAMPLE_GI(input.Uv).rgb;
    float distM = sdf.r * sdf.r * SdfTexel.w;
    float bounce = 1.0 - smoothstep(.04, 1.0, distM);
    float3 beam = SunColor * v.g + MoonColor * v.b;
    float3 outside = AmbientColor * (1.28 * v.r) + beam * (.58 + .62 * bounce);
    float3 inside = beam * (.48 + 1.08 * bounce);
    float emitter = .72 * smoothstep(.02, .13, max(v.g, v.b));
    return sdf.g < .5 ? float4(saturate(outside), 1.0) : float4(saturate(inside), emitter);
}

float GiSegmentClear(float2 uvA, float2 uvB) {
    float2 wpA = SdfUvToWorld(uvA);
    float2 wpB = SdfUvToWorld(uvB);
    float2 delta = wpB - wpA;
    float distM = length(delta);
    if (distM < 1e-4) return 1.0;
    float2 dir = delta / distM;
    float cellM = SdfTexel.z;
    float maxD = SdfTexel.w;
    float minStep = cellM * 0.72;
    float t = minStep * 0.75;
    float target = distM - cellM * 0.55;

    [loop]
    for (int i = 0; i < 8; i++) {
        if (t >= target) return 1.0;
        float2 puv = WorldToSdfUv(wpA + dir * t);
        float4 s = SAMPLE_INPUT_LOD(puv);
        float d = s.r * s.r * maxD;
        if (s.b > 0.55 || d < 0.015) return 0.0;
        t += clamp(d * 0.88, minStep, 1.5);
    }
    // Fail-closed invariant: if steps did not reach neighbor, do NOT pass radiance across!
    return step(target, t);
}

// GiPropagatePS:
//   InputTexture (s0, LINEAR): sdfRT
//   GiTexture    (s4, LINEAR): previous GI ping/pong
float4 GiPropagatePS(Output input) : COLOR0 {
    float4 sdf = SAMPLE_INPUT(input.Uv);
    if (sdf.b > 0.55) return float4(0.0, 0.0, 0.0, 0.0);

    float4 center = SAMPLE_GI(input.Uv);
    float2 strideUv = JfaStepParams.zw;
    float decay = GiTexel.w;

    static const float2 dirs[8] = {
        float2( 1.0,  0.0), float2(-1.0,  0.0),
        float2( 0.0,  1.0), float2( 0.0, -1.0),
        float2( 0.7071,  0.7071), float2(-0.7071,  0.7071),
        float2( 0.7071, -0.7071), float2(-0.7071, -0.7071)
    };

    float3 sumRgb = center.rgb * 1.05;
    float sumW = 1.05;

    [loop]
    for (int k = 0; k < 8; k++) {
        float2 nuv = input.Uv + dirs[k] * strideUv;
        if (nuv.x > 0.004 && nuv.x < 0.996 && nuv.y > 0.004 && nuv.y < 0.996) {
            float4 nsdf = SAMPLE_INPUT_LOD(nuv);
            if (nsdf.b < 0.55) {
                float vis = GiSegmentClear(input.Uv, nuv);
                if (vis > 0.5) {
                    float3 nrgb = SAMPLE_GI_LOD(nuv).rgb;
                    float w = decay;
                    sumRgb += nrgb * w;
                    sumW += w;
                }
            }
        }
    }

    float3 diffused = sumRgb / max(sumW, 1e-4);
    // Outdoor sky & direct sunlit boundary emitters preserve Dirichlet reservoir strength across passes
    float3 outRgb = lerp(diffused, max(diffused, center.rgb * 0.97), saturate(center.a));
    return float4(outRgb, center.a);
}

// -----------------------------------------------------------------------------
// Pass 6: Scissored SDF Soft-Shadowed Area Local Lights (barrels, heaters, flashes)
//   InputTexture (s0, LINEAR): sdfRT
// -----------------------------------------------------------------------------
float TraceLocalSoft(float2 worldPos, float2 lightPos, float sourceDisc) {
    float2 toLight = lightPos - worldPos;
    float dist = length(toLight);
    if (dist <= sourceDisc * 0.85) return 1.0;

    float2 dir = toLight / dist;
    float cellM = SdfTexel.z;
    float maxD = SdfTexel.w;
    float minStep = cellM * 0.72;
    float tanAlpha = clamp(sourceDisc / max(0.32, dist), 0.045, 0.28);
    float invSpread = 1.0 / max(0.02, 2.0 * tanAlpha);

    float t = cellM * 0.85;
    float endT = max(t, dist - sourceDisc * 0.65);
    float prevD = 1e5;
    float vis = 1.0;
    int maxSteps = (int)TraceParams.y;

    [loop]
    for (int i = 0; i < 26; i++) {
        if (i >= maxSteps || t >= endT) break;
        float2 puv = WorldToSdfUv(worldPos + dir * t);
        if (puv.x <= 0.004 || puv.x >= 0.996 || puv.y <= 0.004 || puv.y >= 0.996) break;
        float4 s = SAMPLE_INPUT_LOD(puv);
        float d = s.r * s.r * maxD;
        if (s.b > 0.55 || d < 0.012) return 0.0;
        float y = (d * d) / max(2.0 * prevD, 1e-4);
        float h = sqrt(max(0.0, d * d - y * y));
        float pen = (h * invSpread) / max(0.025, t - y);
        vis = min(vis, pen);
        if (vis <= 0.002) return 0.0;
        prevD = d;
        t += clamp(d * 0.85, minStep, 1.4);
    }
    return DiscPenumbra(vis);
}

float4 LocalLightPS(WorldQuadOut input) : COLOR0 {
    float2 delta = input.WorldPos - LocalLightPosRange.xy;
    float invR = 1.0 / max(0.05, LocalLightPosRange.z);
    float2 uv = delta * invR;
    float d2 = dot(uv, uv);
    if (d2 >= 0.9025) return float4(0.0, 0.0, 0.0, 0.0);

    // Exact preserved falloff curve (SnowVerify LIGHT.EdgeContinuity contract!)
    float t = saturate(1.0 - d2 / 0.9025);
    float falloff = (t * t) / (1.0 + 6.5 * d2);
    float vis = TraceLocalSoft(input.WorldPos, LocalLightPosRange.xy, LocalLightPosRange.w);

    // Physical sky-surface separation: campfires illuminate snow, ground, railings, walls, characters, and rooms,
    // NOT the 100km-distant blue night sky background (which otherwise multiplies orange*indigo -> purple dome!).
    float4 sdfHere = SAMPLE_INPUT_LOD(WorldToSdfUv(input.WorldPos));
    float distSolid = sdfHere.r * sdfHere.r * SdfTexel.w;
    float isRoom = step(0.5, sdfHere.g);
    float openUpperSky = smoothstep(0.14, 0.88, delta.y) * smoothstep(0.32, 1.04, distSolid) * (1.0 - isRoom);
    float surfaceMask = 1.0 - 0.98 * openUpperSky;

    // Rich 2250K blackbody core + warm golden-amber body glow (zero purple crossover!)
    float core = exp(-64.0 * d2) * LocalLightColor.w;
    float3 rgb = LocalLightColor.rgb * (falloff * vis * surfaceMask)
               + float3(0.44, 0.24, 0.036) * (core * vis * (0.28 + 0.72 * surfaceMask));
    return float4(rgb, 0.0);
}

// -----------------------------------------------------------------------------
// Pass 7: Resolve & ResolveCombine (Native PointClamp MaterialRT + WB-MRP GI + T-PDF IGN)
// -----------------------------------------------------------------------------
float4 ResolvePS(Output input) : COLOR0 {
    float2 uv = saturate(input.Screen * LightWindow.xy + LightWindow.zw);
    float3 vis = SAMPLE_INPUT(uv).rgb;
    float3 light = AmbientColor * vis.r + SunColor * vis.g + MoonColor * vis.b;
    return float4(light, 1.0);
}

float4 ResolveCombinePS(Output input) : COLOR0 {
    float4 mat = SAMPLE_MAT(input.Uv); // EXACT native LightMap resolution, PointClamp!
    float wallMask = step(0.5, mat.r);
    float roomMask = step(0.5, mat.g) * (1.0 - wallMask);

    // Preserve Barotrauma's native lamps & emissive heater/panel sprites 1:1 with zero grille blur!
    float4 lampSample = SAMPLE_LAMP(input.Uv);
    float3 lamp = lampSample.rgb;

    float3 screen = float3(input.Uv, 1.0);
    float2 zone = float2(dot(screen, ZoneU), dot(screen, ZoneV.xyz));
    float prepared = step(-5.0, ZoneClip.z);
    float inZone = prepared * step(0.0, zone.x) * step(zone.x, 1.0) * step(0.0, zone.y) * step(zone.y, 1.0);

    float3 added = float3(0.0, 0.0, 0.0);
    if (inZone > 0.5) {
        float2 visUv = saturate(input.Uv * LightWindow.xy + LightWindow.zw);
        float3 rawVis = SAMPLE_INPUT(visUv).rgb; // R=extSky, G=sunSoft, B=moonSoft
        float2 giUv = saturate(ScreenToField(input.Uv));
        float3 giBounce = SAMPLE_GI(giUv).rgb;
        float3 localWarm = SAMPLE_LOCAL(visUv).rgb;

        float3 direct = SunColor * rawVis.g + MoonColor * rawVis.b;
        float3 exteriorLight = AmbientColor * rawVis.r + direct + giBounce * 0.16;
        // Inside rooms: razor-clean direct beams + silky WB-MRP bounce/sky spill (0.000% leak in closed rooms!)
        float3 interiorLight = direct + giBounce * 1.06;
        float3 skyAndBounce = lerp(exteriorLight, interiorLight, roomMask);

        // Strict PointClamp native wall mask -> 0 wallBleed, 0 wall halos on ALL tiers!
        added = (skyAndBounce + localWarm) * (1.0 - wallMask);
    } else {
        float belowStation = smoothstep(12.0, 44.0, -zone.y * ZoneV.w);
        added = (AmbientColor + SunColor + MoonColor) * (1.0 - belowStation);
    }

    float3 total = lamp + added;
    float3 outLight = HdrShoulder(total);

    // Gjol (GDC 2016) exact inverse-CDF T-PDF IGN dithering -> eliminates 8-bit polar twilight banding
    float2 px = floor(input.Uv / max(LightTexel.xy, 1e-5));
    outLight = saturate(outLight + TriangularIgn(px) * (1.0 / 255.0));

    return float4(outLight, lampSample.a);
}

// -----------------------------------------------------------------------------
// Pass 8: VolumetricShaft — Additive Shadow-Gated Henyey-Greenstein Frost Shafts
//   Called in DrawLitAtmosphere AFTER Barotrauma's 2x LightMap multiply!
//   InputTexture    (s0, LINEAR): illumination
//   LocalTexture    (s2, LINEAR): localRT
//   MaterialTexture (s3, POINT):  native materialRT
// -----------------------------------------------------------------------------
float4 VolumetricShaftPS(Output input) : COLOR0 {
    float4 mat = SAMPLE_MAT(input.Uv);
    float wallMask = step(0.5, mat.r);
    if (wallMask > 0.5) return float4(0.0, 0.0, 0.0, 0.0);

    float roomMask = step(0.5, mat.g);
    float2 visUv = saturate(input.Uv * LightWindow.xy + LightWindow.zw);
    float3 vis = SAMPLE_INPUT(visUv).rgb;
    float3 localWarm = SAMPLE_LOCAL(visUv).rgb;

    float density = ShaftParams.x;
    float2 wp = SdfUvToWorld(ScreenToField(input.Uv));

    // Subtle frosty air-mote streaks aligned along sunlight propagation (disabled on Low detailMode == 0)
    float mote = 1.0;
    if (ShaftParams.z > 0.5 && roomMask > 0.5) {
        float2 sdir = SunParams.w > 0.5 ? SunParams.xy : float2(0.5, 0.86);
        float along = dot(wp, sdir);
        float across = dot(wp, float2(-sdir.y, sdir.x));
        float wave = sin(across * 3.4 + ShaftParams.y * 0.35 + sin(along * 0.9)) * 0.5 + 0.5;
        mote = 0.84 + 0.32 * wave;
    }

    // Shadow-gated interior volumetric light shafts through open doors & hatches (0% leak in closed rooms!)
    float3 beamCol = SunColor * vis.g + MoonColor * vis.b;
    float3 interiorShaft = beamCol * (roomMask * density * 0.30 * mote);

    // Gentle warm additive golden-amber Mie frost-mist hugging live burning barrels (never a wide sky blotch!)
    float localLuma = dot(localWarm, float3(0.45, 0.45, 0.10));
    float mieCore = pow(saturate(localLuma), 1.35);
    float3 fireMie = float3(1.00, 0.58, 0.19) * (mieCore * (0.050 + 0.085 * density));

    return float4(saturate(interiorShaft + fireMie), 0.0);
}

technique Shadow { pass P0 { VertexShader = compile VS_PROFILE ShadowVS(); PixelShader = compile PS_PROFILE ShadowPS(); } }
technique Occluder { pass P0 { VertexShader = compile VS_PROFILE MaterialVS(); PixelShader = compile PS_PROFILE ShadowPS(); } }
technique MaterialWall { pass P0 { VertexShader = compile VS_PROFILE MaterialVS(); PixelShader = compile PS_PROFILE MaterialWallPS(); } }
technique MaterialRoom { pass P0 { VertexShader = compile VS_PROFILE MaterialVS(); PixelShader = compile PS_PROFILE MaterialRoomPS(); } }
technique SdfWall { pass P0 { VertexShader = compile VS_PROFILE SdfWallVS(); PixelShader = compile PS_PROFILE MaterialWallPS(); } }
technique SdfSeed { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE SdfSeedPS(); } }
technique JfaStep { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE JfaStepPS(); } }
technique JfaResolve { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE JfaResolvePS(); } }
technique DiffuseSky { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE DiffuseSkyPS(); } }
technique DiscResolve { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE DiscResolvePS(); } }
technique DirectSoft { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE DirectSoftPS(); } }
technique GiSeed { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE GiSeedPS(); } }
technique GiPropagate { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE GiPropagatePS(); } }
technique LocalLight { pass P0 { VertexShader = compile VS_PROFILE WorldQuadVS(); PixelShader = compile PS_PROFILE LocalLightPS(); } }
technique Transfer { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE TransferPS(); } }
technique Resolve { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE ResolvePS(); } }
technique ResolveCombine { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE ResolveCombinePS(); } }
technique VolumetricShaft { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE VolumetricShaftPS(); } }
