#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 MatrixTransform;
float2 Direction, Pixel, CrossTerms, Axis, GroundAxis;
float4 Cell, Window, Source, Flux, SkyU, SkyV;
float4 FieldRect, FieldInv; // FieldRect: (originX, originY, width, height); FieldInv: (1/width, 1/height, pitch, batch)
float4 SunDir, MoonDir;     // (dir.x, dir.y, activePower, penumbraK)
float2 DisplayRange;        // Knee and ceiling in native LightMap amplitude [0..1] (0.5 = 1.0x albedo).
float ExposureEV;
float3 RoomAmbient;
float4 StationX, StationY, ZoneBounds;
float Extinction;
float Reach;
float3 Sky, Sun, Moon;

texture InputTexture, Lamps, Emitters, Materials, RadialDepth, SdfInput, SdfField;
sampler Image : register(s0) = sampler_state {
    Texture=<InputTexture>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
sampler Native : register(s1) = sampler_state {
    Texture=<Lamps>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
sampler Local : register(s2) = sampler_state {
    Texture=<Emitters>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
sampler Surface : register(s3) = sampler_state {
    Texture=<Materials>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
sampler SdfPoint : register(s4) = sampler_state {
    Texture=<SdfInput>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
sampler Horizon : register(s5) = sampler_state {
    Texture=<RadialDepth>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=WRAP; AddressV=CLAMP;
};
sampler SdfLinear : register(s6) = sampler_state {
    Texture=<SdfField>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};

struct Vertex { float4 p : POSITION0; float2 uv : TEXCOORD0; };
struct Varying { float4 p : SV_POSITION; float2 uv : TEXCOORD0; };

Varying ScreenVS(Vertex v) {
    Varying o;
    o.p = float4(v.p.xy, 0, 1);
    o.uv = v.uv;
    return o;
}
Varying WorldVS(Vertex v) {
    Varying o;
    o.p = mul(float4(v.p.xy, 0, 1), MatrixTransform);
    o.uv = v.uv;
    return o;
}
Varying BarrierVS(Vertex v) {
    v.p.xy += v.uv * max(0, .72 * Cell.z - v.p.z);
    Varying o = WorldVS(v);
    o.uv = o.p.xy * float2(.5, -.5) + .5;
    return o;
}
float4 Black(Varying i) : COLOR0 { return 0; }
float4 White(Varying i) : COLOR0 { return 1; }
float4 CopyPS(Varying i) : COLOR0 { return tex2D(Image, i.uv); }

// -----------------------------------------------------------------------------
// Stage 1: World-space Jump Flooding Algorithm (JFA) -> Continuous Metric SDF
// -----------------------------------------------------------------------------
float4 SdfSeedPS(Varying i) : COLOR0 {
    return float4(i.uv, 1.0, 1.0);
}

float4 JfaStepPS(Varying i) : COLOR0 {
    float4 centre = tex2Dlod(SdfPoint, float4(i.uv, 0, 0));
    float2 bestUv = centre.xy;
    float hasSeed = step(0.5, centre.a);
    float bestD2 = 1e20;
    if (hasSeed > 0.5) {
        float2 d0 = (bestUv - i.uv) * GroundAxis;
        bestD2 = dot(d0, d0);
    }
    [unroll] for (int oy = -1; oy <= 1; oy++) {
        [unroll] for (int ox = -1; ox <= 1; ox++) {
            if (ox == 0 && oy == 0) continue;
            float2 tapUv = i.uv + float2(ox, oy) * Direction;
            if (tapUv.x < 0.0 || tapUv.x > 1.0 || tapUv.y < 0.0 || tapUv.y > 1.0) continue;
            float4 s = tex2Dlod(SdfPoint, float4(tapUv, 0, 0));
            if (s.a > 0.5) {
                float2 dm = (s.xy - i.uv) * GroundAxis;
                float d2 = dot(dm, dm);
                if (d2 < bestD2) {
                    bestD2 = d2;
                    bestUv = s.xy;
                    hasSeed = 1.0;
                }
            }
        }
    }
    return float4(bestUv, centre.b, hasSeed);
}

float4 SdfDistancePS(Varying i) : COLOR0 {
    float4 s = tex2Dlod(SdfPoint, float4(i.uv, 0, 0));
    float isWall = step(0.5, s.b);
    float dist = (isWall > 0.5) ? 0.0 : (s.a > 0.5 ? length((s.xy - i.uv) * GroundAxis) : 64.0);
    return float4(dist, isWall, 1.0 - isWall, 1.0);
}

// -----------------------------------------------------------------------------
// Stage 2: Continuous Wide-Cone SDF Upper Hemisphere + Crevice AO (0 fan bands)
// -----------------------------------------------------------------------------
float2 WorldToSdfUv(float2 p) {
    return float2((p.x - FieldRect.x) * FieldInv.x, (FieldRect.y + FieldRect.w - p.y) * FieldInv.y);
}

float2 SdfGradient(float2 uv) {
    float2 e = Cell.xy;
    float rx = tex2Dlod(SdfLinear, float4(uv + float2(e.x, 0), 0, 0)).r;
    float lx = tex2Dlod(SdfLinear, float4(uv - float2(e.x, 0), 0, 0)).r;
    float uy = tex2Dlod(SdfLinear, float4(uv - float2(0, e.y), 0, 0)).r;
    float dy = tex2Dlod(SdfLinear, float4(uv + float2(0, e.y), 0, 0)).r;
    float2 g = float2(rx - lx, uy - dy);
    float l2 = dot(g, g);
    return l2 > 1e-8 ? g * rsqrt(l2) : float2(0, 1);
}

float4 SdfHemispherePS(Varying i) : COLOR0 {
    float4 sdf0 = tex2Dlod(SdfLinear, float4(i.uv, 0, 0));
    float isWall = step(0.5, sdf0.g);
    if (isWall > 0.5) {
        // Wall pixels start dark here and receive smooth exterior-only skin lighting in WallSkinPS
        // (eliminates hollow black cores inside thick concrete walls while keeping indoor air 100% sealed!).
        return float4(0.0, 0.0, 0.5, 0.0);
    }
    float2 worldPos = float2(FieldRect.x + i.uv.x * FieldRect.z, FieldRect.y + (1.0 - i.uv.y) * FieldRect.w);
    float pitch = FieldInv.z;
    float batch = FieldInv.w; // 0.0 or 1.0 -> 2 batches x 8 wide cones = 16 cones across [-84, +84] deg

    float skySum = 0.0;
    float weightSum = 0.0;
    const float halfSpan = 1.55334303; // 89 degrees in radians (captures grazing open-air light under bridges & awnings)
    // 8 batches x 8 cones = 64 overlapping wide cones across [-89, +89] deg (spacing = 2.78 deg = 0.0485 rad).
    // Unclamped coneR = max(0.06, t * coneSlope) with coneSlope = 0.165 (> 3.4x angular spacing) =>
    // mathematically ZERO diagonal fan spokes under wide overhangs/watchtowers!
    const float coneSlope = 0.165;
    float minStep = min(0.45 * pitch, 0.075);

    [loop] for (int k = 0; k < 8; k++) {
        float idx = k * 8.0 + batch;
        float fracA = (idx + 0.5) / 64.0;
        float angle = (fracA - 0.5) * (2.0 * halfSpan);
        float sa = sin(angle);
        float ca = cos(angle);
        float2 dir = float2(sa, ca);
        // Balanced polar dome + horizontal snow-albedo weighting.
        float w = 0.42 + 0.58 * ca;
        weightSum += w;

        float vis = 1.0;
        float t = max(0.06, 0.65 * pitch);
        [loop] for (int s = 0; s < 26; s++) {
            float2 p = worldPos + dir * t;
            float2 q = WorldToSdfUv(p);
            if (q.y <= 0.004 || q.x <= 0.004 || q.x >= 0.996) break;
            if (q.y >= 0.996) { vis = 0.0; break; }
            float4 samp = tex2Dlod(SdfLinear, float4(q, 0, 0));
            float d = samp.r;
            if (samp.g > 0.45 || d <= 0.015) { vis = 0.0; break; }
            float coneR = max(0.06, t * coneSlope);
            float stepVis = smoothstep(0.0, coneR, d);
            vis = min(vis, stepVis);
            if (vis < 0.008) { vis = 0.0; break; }
            t += max(d * 0.85, minStep);
        }
        skySum += vis * w;
    }

    // Eight additive batches sum to exact normalized sky hemisphere [0..1].
    float skyShare = 0.125 * (skySum / max(weightSum, 1e-4));

    // Smooth multi-elevation polar snow-albedo horizontal bounce (strictly blocked by solid walls/closed doors,
    // zero single-ray diagonal bands or hard vertical cutoffs under watchtower overhangs!).
    float snowBounce = 0.0;
    if (batch < 2.5) {
        float elev = (batch - 0.5) * 0.095; // -0.048, +0.048, +0.142 rad across batches 0..2
        [unroll] for (int side = -1; side <= 1; side += 2) {
            float2 hdir = normalize(float2((float)side, elev));
            float ht = max(0.08, 0.8 * pitch);
            float hCone = 1.0;
            float hvis = 0.0;
            [loop] for (int hs = 0; hs < 24; hs++) {
                float2 hp = worldPos + hdir * ht;
                float2 hq = WorldToSdfUv(hp);
                if (hq.x <= 0.004 || hq.x >= 0.996 || hq.y <= 0.004) {
                    hvis = hCone * exp(-ht * 0.075);
                    break;
                }
                if (hq.y >= 0.996) { hvis = 0.0; break; }
                float4 hsamp = tex2Dlod(SdfLinear, float4(hq, 0, 0));
                if (hsamp.g > 0.45 || hsamp.r <= 0.015) { hvis = 0.0; break; }
                hCone = min(hCone, smoothstep(0.0, max(0.10, ht * 0.22), hsamp.r));
                if (hCone < 0.008) { hvis = 0.0; break; }
                float openFactor = smoothstep(1.4, 3.0, hsamp.r);
                hvis = max(hvis, hCone * openFactor * exp(-ht * 0.075));
                if (openFactor > 0.99) break;
                ht += max(hsamp.r * 0.80, minStep);
                if (ht > 18.0) break;
            }
            snowBounce += hvis;
        }
        snowBounce *= 0.055;
    }

    return float4(skyShare, skyShare + snowBounce, 0.125, 0.125);
}

// Normalized 8-connected isotropic harmonic solver inside solid walls (channel A stays 0):
// - Outdoor air (a > 0.5, r > 0.03): Dirichlet owner g = 1.0, weight b = 1.0, sky = r.
// - Sealed indoor room air (a > 0.5, r <= 0.03): Dirichlet owner g = 0.0, weight b = 1.0.
// - Solid walls & bedrock (a == 0): start at b = 0.0 (free Neumann boundary — bedrock never pulls
//   the outdoor ground slab dark!).
// Result:
//   1. Outdoor half of walls/roofs & full 48 cm outdoor ground snow slab keep exact sky irradiance
//      with C-inf smooth 45-deg roof contours (zero staircase).
//   2. Inner half of exterior walls bordering a dark room & entire indoor floor slab have g < 0.48
//      -> wallOuter = 0.000 (zero glowing outer walls inside dark rooms!).
float4 WallSkinPS(Varying i) : COLOR0 {
    float4 c = tex2D(Image, i.uv);
    if (c.a > 0.5) return c;
    float2 dx = float2(Cell.x, 0), dy = float2(0, Cell.y);
    float4 n0 = tex2D(Image, i.uv - dx);
    float4 n1 = tex2D(Image, i.uv + dx);
    float4 n2 = tex2D(Image, i.uv - dy);
    float4 n3 = tex2D(Image, i.uv + dy);
    float4 n4 = tex2D(Image, i.uv - dx - dy);
    float4 n5 = tex2D(Image, i.uv + dx - dy);
    float4 n6 = tex2D(Image, i.uv - dx + dy);
    float4 n7 = tex2D(Image, i.uv + dx + dy);

    float wSum = 0.0;
    float gSum = 0.0;
    float outWSum = 0.0;
    float rSum = 0.0;

    float4 ns[8] = { n0, n1, n2, n3, n4, n5, n6, n7 };
    float ks[8] = { 1.0 / 6.0, 1.0 / 6.0, 1.0 / 6.0, 1.0 / 6.0, 1.0 / 12.0, 1.0 / 12.0, 1.0 / 12.0, 1.0 / 12.0 };
    [unroll] for (int idx = 0; idx < 8; idx++) {
        float4 nb = ns[idx];
        float isAir = step(0.5, nb.a);
        float owner = lerp(nb.g, step(0.03, nb.r), isAir);
        float wt = lerp(nb.b, 1.0, isAir) * ks[idx];
        wSum += wt;
        gSum += wt * owner;
        float ow = wt * owner;
        outWSum += ow;
        rSum += ow * nb.r;
    }
    float nextG = (wSum > 1e-4) ? (gSum / wSum) : 0.0;
    float nextR = (outWSum > 1e-4) ? (rSum / outWSum) : 0.0;
    float nextB = saturate(wSum * 1.25);
    return float4(nextR, nextG, nextB, 0.0);
}

// 4-connected radiosity bounce diffusion (strictly sealed by solid walls where a == 0).
float FluxStep(float4 centre, float4 west, float4 east, float4 south, float4 north) {
    float2 sum = west.ga + east.ga + south.ga + north.ga;
    float incoming = .25 * Cell.w * (sum.x + .42 * (4.0 - sum.y) * centre.g);
    return max(centre.r, incoming) * centre.a;
}

float4 ScatterPS(Varying i) : COLOR0 {
    float2 dx = float2(Cell.x, 0), dy = float2(0, Cell.y);
    float4 c = tex2D(Image, i.uv);
    float4 r = tex2D(Image, i.uv + dx), l = tex2D(Image, i.uv - dx);
    float4 d = tex2D(Image, i.uv + dy), u = tex2D(Image, i.uv - dy);
    float4 ru = tex2D(Image, i.uv + dx - dy), rd = tex2D(Image, i.uv + dx + dy);
    float4 lu = tex2D(Image, i.uv - dx - dy), ld = tex2D(Image, i.uv - dx + dy);
    float mid = FluxStep(c, r, l, d, u);
    float4 next;
    next.x = FluxStep(r, c, tex2D(Image, i.uv + 2.0 * dx), rd, ru);
    next.y = FluxStep(d, c, tex2D(Image, i.uv + 2.0 * dy), rd, ld);
    next.z = FluxStep(l, c, tex2D(Image, i.uv - 2.0 * dx), ld, lu);
    next.w = FluxStep(u, c, tex2D(Image, i.uv - 2.0 * dy), ru, lu);
    next = lerp(mid, next, step(Cell.xyxy, float4(1.0 - i.uv, i.uv)));
    float blocked = 4.0 - (r.a + l.a + d.a + u.a);
    float incoming = .25 * Cell.w * (dot(next, 1.0) + .42 * blocked * mid) * c.a;
    return float4(c.r, max(c.r * c.a, incoming), c.b, c.a);
}

// -----------------------------------------------------------------------------
// Stage 3: Per-Frame IQ-Improved SDF Soft Sun/Moon Penumbra + Smooth Sky Gather
// -----------------------------------------------------------------------------
float SoftShadowSDF(float2 origin, float2 dir, float kSoft, float maxDist) {
    float res = 1.0;
    float t = 0.08;
    float ph = 1e10;
    float minStep = min(0.45 * FieldInv.z, 0.065);
    [loop] for (int s = 0; s < 32; s++) {
        float2 pos = origin + dir * t;
        float2 q = WorldToSdfUv(pos);
        if (q.y <= 0.004 || q.x <= 0.004 || q.x >= 0.996) break;
        if (q.y >= 0.996) { res = 0.0; break; }
        float4 samp = tex2Dlod(SdfLinear, float4(q, 0, 0));
        float h = samp.r;
        if (samp.g > 0.45 || h < 0.015) { res = 0.0; break; }
        float y = h * h / (2.0 * ph);
        float d = sqrt(max(0.0, h * h - y * y));
        res = min(res, kSoft * d / max(0.001, t - y));
        ph = h;
        t += max(h * 0.85, minStep);
        if (t > maxDist || res < 0.004) break;
    }
    res = saturate(res);
    return res * res * (3.0 - 2.0 * res);
}

float4 SdfDirectPS(Varying i) : COLOR0 {
    float3 sp = float3(i.uv, 1.0);
    float2 worldPos = float2(dot(sp, StationX.xyz), dot(sp, StationY.xyz));
    float2 uv = WorldToSdfUv(worldPos);
    float3 receiver = tex2D(Surface, i.uv).rgb;
    float isWall = step(0.5, receiver.r);
    float isRoom = step(0.5, receiver.g);
    float isBedrock = step(0.5, receiver.b);

    // Underground bedrock is strictly sealed: zero skylight, zero sunlight, zero bounce.
    if (isBedrock > 0.5) return float4(0.0, 0.0, 0.0, 0.0);

    // Outside the SDF cache above or beside the station = open unobstructed sky!
    // Never create a dark rectangular boundary at the cache edge.
    float skyVis = 1.0;
    float bounceVis = 1.0;
    if (uv.x > 0.003 && uv.x < 0.997 && uv.y > 0.003 && uv.y < 0.997) {
        float2 cellPos = uv / Cell.xy - 0.5;
        float2 base = floor(cellPos);
        float2 f = cellPos - base;
        float2 s = f * f * (3.0 - 2.0 * f);
        float2 uv00 = (base + 0.5) * Cell.xy;
        float4 c00 = tex2Dlod(Image, float4(uv00, 0, 0));
        float4 c10 = tex2Dlod(Image, float4(uv00 + float2(Cell.x, 0), 0, 0));
        float4 c01 = tex2Dlod(Image, float4(uv00 + float2(0, Cell.y), 0, 0));
        float4 c11 = tex2Dlod(Image, float4(uv00 + Cell.xy, 0, 0));
        float2 o = 1.0 - s;
        float4 w = float4(o.x * o.y, s.x * o.y, o.x * s.y, s.x * s.y);

        float4 aw = w * float4(c00.a, c10.a, c01.a, c11.a);
        float aSum = aw.x + aw.y + aw.z + aw.w;
        float2 air = (c00.rg * aw.x + c10.rg * aw.y + c01.rg * aw.z + c11.rg * aw.w) / max(aSum, 1e-4);
        air *= step(1e-4, aSum);
        // Reconstruct wallSky (R) and outdoorOwner (G) strictly from solid wall cells (a == 0).
        float4 ww = w * (1.0 - float4(c00.a, c10.a, c01.a, c11.a));
        float wSum = ww.x + ww.y + ww.z + ww.w;
        float wallSkyRaw = (wSum > 1e-4)
            ? (c00.r * ww.x + c10.r * ww.y + c01.r * ww.z + c11.r * ww.w) / wSum
            : (c00.r * w.x + c10.r * w.y + c01.r * w.z + c11.r * w.w);
        float wallOwner = (wSum > 1e-4)
            ? (c00.g * ww.x + c10.g * ww.y + c01.g * ww.z + c11.g * ww.w) / wSum
            : step(0.03, wallSkyRaw);
        float wallOuter = smoothstep(0.48, 0.65, wallOwner);
        float wallSky = wallSkyRaw * wallOuter;
        // Only exterior air may fall back to wallSky when BarrierVS covers all 4 neighbors;
        // sealed interior rooms must never inherit exterior wallSkin brightness.
        float conf = smoothstep(0.0, 0.30, aSum);
        float2 airFallback = lerp(float2(wallSky, wallSky), float2(0.0, 0.0), isRoom);
        air.rg = lerp(airFallback, air.rg, conf);
        skyVis = lerp(air.r, wallSky, isWall);
        bounceVis = lerp(air.g, wallSky, isWall);
    } else if (uv.y >= 0.997) {
        skyVis = 0.0;
        bounceVis = 0.0;
    }

    float maxTrace = max(FieldRect.z, FieldRect.w);
    float sunVis = 0.0;
    float moonVis = 0.0;
    if (isWall > 0.5) {
        // Gate strictly on exterior-owned wall skin (skyVis > 0.005 after wallOuter cutoff) so
        // inner halves of closed room walls and indoor floors stay completely dark while outer
        // roofs, shaded overhang walls, and outdoor ground snow slabs receive crisp direct light.
        float skinGate = saturate(skyVis * 6.0);
        if (skinGate > 0.001 && SunDir.z > 0.0005 && SunDir.y > 0.005) {
            float2 probePos = worldPos + SunDir.xy * 0.56;
            bool exited = false;
            [unroll] for (int k = 1; k <= 4; k++) {
                float2 cand = worldPos + SunDir.xy * (0.14 * (float)k);
                float2 cq = WorldToSdfUv(cand);
                if (cq.y <= 0.004 || cq.x <= 0.004 || cq.x >= 0.996) { probePos = cand; exited = true; break; }
                float4 cs = tex2Dlod(SdfLinear, float4(cq, 0, 0));
                if (cs.g < 0.45 && cs.r > 0.02) { probePos = cand; exited = true; break; }
            }
            if (!exited) {
                float2 upCand = worldPos + float2(0.0, 0.58);
                float2 uq = WorldToSdfUv(upCand);
                float4 us = tex2Dlod(SdfLinear, float4(uq, 0, 0));
                if (uq.y <= 0.004 || (us.g < 0.45 && us.r > 0.02)) probePos = upCand;
            }
            float sunProbe = SoftShadowSDF(probePos, SunDir.xy, SunDir.w, maxTrace);
            sunVis = max(sunProbe, skyVis * 0.45) * skinGate;
        }
        if (skinGate > 0.001 && MoonDir.z > 0.0005 && MoonDir.y > 0.005) {
            float2 probePos = worldPos + MoonDir.xy * 0.56;
            bool exited = false;
            [unroll] for (int k = 1; k <= 4; k++) {
                float2 cand = worldPos + MoonDir.xy * (0.14 * (float)k);
                float2 cq = WorldToSdfUv(cand);
                if (cq.y <= 0.004 || cq.x <= 0.004 || cq.x >= 0.996) { probePos = cand; exited = true; break; }
                float4 cs = tex2Dlod(SdfLinear, float4(cq, 0, 0));
                if (cs.g < 0.45 && cs.r > 0.02) { probePos = cand; exited = true; break; }
            }
            if (!exited) {
                float2 upCand = worldPos + float2(0.0, 0.58);
                float2 uq = WorldToSdfUv(upCand);
                float4 us = tex2Dlod(SdfLinear, float4(uq, 0, 0));
                if (uq.y <= 0.004 || (us.g < 0.45 && us.r > 0.02)) probePos = upCand;
            }
            float moonProbe = SoftShadowSDF(probePos, MoonDir.xy, MoonDir.w, maxTrace);
            moonVis = max(moonProbe, skyVis * 0.45) * skinGate;
        }
    } else {
        sunVis = (SunDir.z > 0.0005 && SunDir.y > 0.005)
            ? SoftShadowSDF(worldPos, SunDir.xy, SunDir.w, maxTrace) : 0.0;
        moonVis = (MoonDir.z > 0.0005 && MoonDir.y > 0.005)
            ? SoftShadowSDF(worldPos, MoonDir.xy, MoonDir.w, maxTrace) : 0.0;
    }

    return float4(saturate(skyVis), saturate(sunVis), saturate(moonVis), saturate(bounceVis));
}

// -----------------------------------------------------------------------------
// Stage 4: Local Emitters (Headlights, Barrel Fire, Heaters, Flashes)
// -----------------------------------------------------------------------------
float DepthAt(float ray, float row) {
    return tex2Dlod(Horizon, float4((ray + .5) / 1024, row, 0, 0)).r;
}

float AngularVisibility(float index, float row, float receiver, float aperture) {
    float k = floor(index), f = index - k;
    float4 dl = float4(DepthAt(k-3,row),DepthAt(k-2,row),DepthAt(k-1,row),DepthAt(k,row));
    float4 dr = float4(DepthAt(k+1,row),DepthAt(k+2,row),DepthAt(k+3,row),DepthAt(k+4,row));
    float4 xl = float4(-3,-2,-1,0) - f;
    float4 xr = float4(1,2,3,4) - f;
    float4 searchL = saturate(1 - xl * xl * .0625);
    float4 searchR = saturate(1 - xr * xr * .0625);
    float4 bl = smoothstep(.0,.012,receiver - dl);
    float4 br = smoothstep(.0,.012,receiver - dr);
    float4 wl = bl * searchL * searchL, wr = br * searchR * searchR;
    float weight = dot(wl+wr,1);
    float invBlocker = (dot(wl,rcp(max(dl,.02))) + dot(wr,rcp(max(dr,.02)))) / max(.05,weight);
    float spread = (1024 * .159154943) * aperture * max(0,invBlocker - rcp(max(.02,receiver)));
    float radius = min(4, sqrt(1.44 + spread * spread));
    float4 pl = saturate(1 - xl*xl / (radius*radius));
    float4 pr = saturate(1 - xr*xr / (radius*radius));
    pl *= pl; pr *= pr;
    return saturate(1 - (dot(bl,pl) + dot(br,pr)) / max(.0001,dot(pl+pr,1)));
}

float4 EmitterEnergy(float2 uv, float2 sizeRow, float4 flux, float2 axis, float airFraction) {
    float d2 = dot(uv, uv);
    float4 result = 0;
    [branch] if (d2 < 1) {
        float d = sqrt(max(d2, 1e-10));
        float metres = d * sizeRow.x;
        float2 ray = uv / d;
        float rayIndex = atan2(ray.y, ray.x + (d2 < 1e-10 ? .0001 : 0)) * (1024 * .159154943);
        float aperture = lerp(.085, clamp(sizeRow.x * .004, .022, .070), flux.w);
        float visibility = AngularVisibility(rayIndex, sizeRow.y, metres, aperture);
        float window = saturate(1 - d2);
        float cutoff = window * window;
        float radial = cutoff / (1 + 9 * d2);
        float forward = saturate(dot(ray, axis));
        float cone = .78 * pow(forward, 26) + .22 * pow(forward, 6);
        float spill = .04 * exp(-metres * 2.4);
        float spot = cutoff * (cone + spill) / (1 + 5 * d2);
        float transmittance = exp(-metres * max(0, Extinction) * airFraction);
        float3 energy = flux.rgb * flux.rgb * (visibility * transmittance * lerp(radial, spot, flux.w));
        result = float4(energy, dot(energy, float3(.2126,.7152,.0722)) * flux.w);
    }
    return result;
}

float4 EmitterPS(Varying i) : COLOR0 {
    return EmitterEnergy(i.uv, Source.zw, Flux, Axis, 1);
}

struct LampVertex {
    float4 position : POSITION0;
    float4 uvSizeRow : TEXCOORD0;
    float4 flux : TEXCOORD1;
    float3 axisExterior : TEXCOORD2;
};
struct LampVarying {
    float4 position : SV_POSITION;
    float4 uvSizeRow : TEXCOORD0;
    float4 flux : TEXCOORD1;
    float3 axisExterior : TEXCOORD2;
    float2 screen : TEXCOORD3;
};
LampVarying LampVS(LampVertex v) {
    LampVarying o;
    o.position = mul(float4(v.position.xy, 0, 1), MatrixTransform);
    o.uvSizeRow = v.uvSizeRow;
    o.flux = v.flux;
    o.axisExterior = v.axisExterior;
    o.screen = o.position.xy * float2(.5,-.5) + .5;
    return o;
}
float4 LampPS(LampVarying i) : COLOR0 {
    return EmitterEnergy(i.uvSizeRow.xy, i.uvSizeRow.zw, i.flux, i.axisExterior.xy, i.axisExterior.z);
}

float4 ResponsePS(Varying i) : COLOR0 {
    float4 energy = max(0, tex2D(Image, i.uv));
    return sqrt(energy / (1 + energy));
}

// Vehicle ground contact occlusion (unchanged contract for VehicleMeshRenderer.ProjectContact).
float4 ContactPS(Varying i) : COLOR0 {
    float a = 0;
    [unroll] for (int j = 0; j < 6; j++) {
        float2 tap = float2(i.uv.x, .24 + j * .104);
        float2 dx = float2(.011 + .0021 * j, 0);
        a += tex2D(Image,tap).a * 2 + tex2D(Image,tap + dx).a + tex2D(Image,tap - dx).a;
    }
    float coverage = smoothstep(.05,.70,a / 24);
    return coverage * (1 - smoothstep(0,1,i.uv.y));
}

// Analytical soft elliptical contact shadow for characters & outdoor props (grounds them into light/snow!).
struct ContactVertex { float4 p : POSITION0; float2 uv : TEXCOORD0; float4 c : COLOR0; };
struct ContactVarying { float4 p : SV_POSITION; float2 uv : TEXCOORD0; float strength : TEXCOORD1; };
ContactVarying SoftContactVS(ContactVertex v) {
    ContactVarying o;
    o.p = mul(float4(v.p.xy, 0, 1), MatrixTransform);
    o.uv = v.uv; // [-1..1] elliptical local coords
    o.strength = v.c.a;
    return o;
}
float4 SoftContactPS(ContactVarying i) : COLOR0 {
    float r2 = i.uv.x * i.uv.x * 1.15 + i.uv.y * i.uv.y * 1.55;
    float falloff = exp(-r2 * 2.8) * saturate(1.0 - r2);
    return falloff * i.strength;
}

// -----------------------------------------------------------------------------
// Stage 5: Unified Cohesive Lighting Resolve (Zero Rectangular Box Cutoffs!)
// -----------------------------------------------------------------------------
float3 ResolveIncrement(float3 native, float3 power, float zone) {
    float h = max(0, DisplayRange.y - max(native.r, max(native.g, native.b)));
    if (zone <= 0 || h <= 0) return native;
    float3 Q = exp2(clamp(ExposureEV, -4.0, 4.0)) * max(power, 0);
    float3 denom = sqrt(native * native + Q) + native;
    float3 d = Q / (denom + (1 - sign(denom)));
    float p = max(d.r, max(d.g, d.b));
    if (p <= 0) return native;
    float k = h * (DisplayRange.x / DisplayRange.y);
    if (p <= k) return native + zone * d;
    float width = max(1e-5, h - k), t = (p - k) / width;
    float mapped = k + width * (1 - rcp(1 + t + t * t));
    return native + (d / p) * (zone * mapped);
}

float4 ResolvePS(Varying i) : COLOR0 {
    float3 sp = float3(i.uv, 1.0);
    float2 worldPos = float2(dot(sp, StationX.xyz), dot(sp, StationY.xyz));
    float4 m = tex2D(Surface, i.uv);
    float4 v = saturate(tex2D(Image, i.uv));
    float wall = m.r;
    float roomMask = m.g;
    float bedrock = m.b;
    float4 original = tex2D(Native, i.uv);
    float3 localPower = max(0, tex2D(Local, i.uv).rgb);

    // Strictly pitch-black underground bedrock massif: zero light, zero fog, zero grey strip!
    float aboveEarth = 1.0 - saturate(bedrock);
    if (aboveEarth <= 0.005) return float4(0.0, 0.0, 0.0, 0.0);

    // Geometric SDF concavity crevice AO: ZERO dark halo along flat exterior walls,
    // real physical occlusion strictly inside concave corners, overhangs, and alcoves!
    float creviceAO = 1.0;
    float2 sdfUv = WorldToSdfUv(worldPos);
    if (sdfUv.x > 0.004 && sdfUv.x < 0.996 && sdfUv.y > 0.004 && sdfUv.y < 0.996) {
        float distM = tex2Dlod(SdfLinear, float4(sdfUv, 0, 0)).r;
        if (distM > 0.001 && distM < 0.85) {
            float2 grad = SdfGradient(sdfUv);
            float probeStep = 0.60;
            float2 probeUv = WorldToSdfUv(worldPos + grad * probeStep);
            float dAway = (probeUv.x > 0.004 && probeUv.x < 0.996 && probeUv.y > 0.004 && probeUv.y < 0.996)
                ? tex2Dlod(SdfLinear, float4(probeUv, 0, 0)).r : (distM + probeStep);
            float deficit = saturate(((distM + probeStep) - dAway - 0.08) / 0.42);
            float nearWall = 1.0 - smoothstep(0.05, 0.80, distM);
            creviceAO = 1.0 - 0.34 * deficit * nearWall;
        }
    }

    // Continuous physical lighting from real geometry ONLY (zero binary Hull boxes!).
    float transfer = saturate(v.a - v.r);
    float3 dome = Sky * Sky;
    float3 solar = Sun * Sun, lunar = Moon * Moon;
    float3 direct = solar * v.g + lunar * v.b;
    float3 diffuseSky = dome * v.r + transfer * (.58 * dome + .12 * (solar + lunar));
    float3 sky = diffuseSky + direct;

    // Harmonized solid exterior wall reflectance: v.r/v.g/v.b are already gated by the
    // normalized harmonic wallOuter mask in SdfDirectPS (1.0 on outdoor wall halves & outdoor
    // ground snow slabs, 0.0 on inner halves bordering closed dark rooms & indoor floors).
    float3 skyWall = dome * (0.98 * v.r + 0.14 * transfer) + direct * 0.96;
    sky = lerp(sky, skyWall, wall);
    sky *= lerp(creviceAO, 1.0, wall * 0.85);

    // Smooth grounded contact shadow (vehicles + characters + outdoor props).
    float2 tangent = GroundAxis;
    float contact = m.a * .40 + .20 * (tex2D(Surface, i.uv + tangent).a + tex2D(Surface, i.uv - tangent).a)
                  + .10 * (tex2D(Surface, i.uv + 2.0 * tangent).a + tex2D(Surface, i.uv - 2.0 * tangent).a);
    sky *= 1.0 - 0.58 * saturate(contact);

    // Closed rooms without light sources remain genuinely dark (zero fake room fill).
    float3 indoors = clamp(.34 * RoomAmbient, 0, .048) * (1.0 - wall);
    // Keep indoor local emitters from bleeding heavily into thick exterior wall cores.
    float3 emitterTerm = localPower * (1.0 - wall * 0.55);
    float3 power = (max(indoors * indoors, sky) + emitterTerm) * aboveEarth;

    // Two-tier weather shelter encoding in alpha (lighting RGB stays 100% continuous SDF with zero Hull seams!):
    //   0.00       = sealed interior room, solid wall, or underground bedrock
    //   0.28..0.55 = exterior canopy / overhang (vertical snowfall blocked, lateral spindrift & beams live)
    //   0.55..1.00 = fully open sky span (full precipitation, full aerial extinction)
    float openSky = smoothstep(0.06, 0.44, v.r);
    float outsideRoom = (1.0 - saturate(roomMask)) * (1.0 - wall) * aboveEarth;
    float air = lerp(0.28, 1.0, openSky) * outsideRoom;

    float3 resolvedRgb = ResolveIncrement(original.rgb * aboveEarth, power, 1.0);
    // Gjol (GDC 2016) T-PDF triangular dithering prevents 8-bit shadow banding in dark polar twilight/night!
    float2 px = floor(i.uv / max(Pixel, float2(1e-5, 1e-5)));
    float dU = frac(52.9829189 * frac(dot(px, float2(0.06711056, 0.00583715))));
    float dTri = (dU < 0.5) ? (sqrt(2.0 * dU) - 1.0) : (1.0 - sqrt(2.0 * (1.0 - dU)));
    resolvedRgb = saturate(resolvedRgb + dTri * (1.0 / 255.0) * step(0.002, max(resolvedRgb.r, max(resolvedRgb.g, resolvedRgb.b))));
    return float4(resolvedRgb, air);
}

float4 BackdropPS(Varying i) : COLOR0 {
    float3 p = float3(i.uv, 1);
    float2 uv = float2(dot(p, SkyU.xyz), dot(p, SkyV.xyz));
    // Alpha = 0 marks pure sky pixels in renderTargetBackground: native LosShader ignores
    // xTexture.a, while renderTarget's NonPremultiplied copy keeps pure sky transparent (0,0,0,0)
    // so the emissive sky can be composited cleanly AFTER LightMap * 2 without 8-bit clipping.
    return float4(tex2D(Image, uv).rgb, 0);
}

float4 SceneAlphaPS(Varying i) : COLOR0 {
    return float4(0, 0, 0, saturate(tex2D(Image, i.uv).a + tex2D(Native, i.uv).a));
}

float4 BackdropUnderlayPS(Varying i) : COLOR0 {
    float3 p = float3(i.uv, 1);
    float2 uv = float2(dot(p, SkyU.xyz), dot(p, SkyV.xyz));
    float4 m = tex2D(Surface, i.uv);
    float aboveEarth = 1.0 - saturate(m.b);
    float4 illum = saturate(tex2D(Native, i.uv));
    // Keep open unobstructed sky at 100% emissive radiance (real Bloom), while overhangs,
    // watchtowers, and archways cast smooth SDF shadow onto the backdrop air behind trusses.
    float skyOcc = saturate(illum.r * 0.72 + illum.a * 0.28);
    float shadowMask = lerp(0.14, 1.0, smoothstep(0.02, 0.88, skyOcc)) * (1.0 - saturate(m.g));
    return float4(tex2D(Image, uv).rgb * aboveEarth * shadowMask, 1.0);
}

technique SdfSeed { pass P0 { VertexShader = compile VS_PROFILE BarrierVS(); PixelShader = compile PS_PROFILE SdfSeedPS(); } }
technique JfaStep { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE JfaStepPS(); } }
technique SdfDistance { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE SdfDistancePS(); } }
technique SdfHemisphere { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE SdfHemispherePS(); } }
technique WallSkin { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE WallSkinPS(); } }
technique SdfDirect { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE SdfDirectPS(); } }
technique SoftContact { pass P0 { VertexShader = compile VS_PROFILE SoftContactVS(); PixelShader = compile PS_PROFILE SoftContactPS(); } }
technique Response { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ResponsePS(); } }
technique Barrier { pass P0 { VertexShader = compile VS_PROFILE BarrierVS(); PixelShader = compile PS_PROFILE Black(); } }
technique Solid { pass P0 { VertexShader = compile VS_PROFILE WorldVS(); PixelShader = compile PS_PROFILE White(); } }
technique Contact { pass P0 { VertexShader = compile VS_PROFILE WorldVS(); PixelShader = compile PS_PROFILE ContactPS(); } }
technique LampBatch { pass P0 { VertexShader = compile VS_PROFILE LampVS(); PixelShader = compile PS_PROFILE LampPS(); } }
technique Emitter { pass P0 { VertexShader = compile VS_PROFILE WorldVS(); PixelShader = compile PS_PROFILE EmitterPS(); } }
technique Scatter { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ScatterPS(); } }
technique Resolve { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ResolvePS(); } }
technique Copy { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE CopyPS(); } }
technique BackdropRadiance { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE BackdropPS(); } }
technique SceneAlpha { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE SceneAlphaPS(); } }
technique BackdropUnderlay { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE BackdropUnderlayPS(); } }
