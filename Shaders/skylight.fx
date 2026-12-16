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
float2 DisplayRange;
float3 RoomAmbient;
float Reach;
float3 Sky, Sun, Moon;

texture InputTexture, Lamps, Emitters, Materials, VisibilityMap, RadialDepth;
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
    Texture=<Materials>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
sampler Visible : register(s4) = sampler_state {
    Texture=<VisibilityMap>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
sampler Horizon : register(s5) = sampler_state {
    Texture=<RadialDepth>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=WRAP; AddressV=CLAMP;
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
Varying EdgeVS(Vertex v) {
    v.p.xy -= Direction * (Reach * v.p.z * step(dot(v.uv, Direction), 0));
    return WorldVS(v);
}
Varying BarrierVS(Vertex v) {
    v.p.xy += v.uv * max(0, .78 * Cell.z - v.p.z);
    return WorldVS(v);
}
float4 Black(Varying i) : COLOR0 { return 0; }
float4 White(Varying i) : COLOR0 { return 1; }
float4 CopyPS(Varying i) : COLOR0 { return tex2D(Image, i.uv); }

float4 IntegratePS(Varying i) : COLOR0 {
    float q = dot(tex2D(Image, i.uv), .0625);
    return float4(q, q, 0, .25);
}
float4 ScatterPS(Varying i) : COLOR0 {
    float2 dx = float2(Cell.x, 0), dy = float2(0, Cell.y);
    float4 c = tex2D(Image, i.uv);
    float4 tR = tex2D(Image, i.uv + dx), tL = tex2D(Image, i.uv - dx);
    float4 tD = tex2D(Image, i.uv + dy), tU = tex2D(Image, i.uv - dy);
    float4 taps = float4(tR.g, tL.g, tD.g, tU.g);
    float openW = max(tR.a + tL.a + tD.a + tU.a, 1.0);
    float openAvg = dot(taps, 1.0) / openW;
    float transported = lerp(dot(taps, .25), max(max(taps.x,taps.y), max(taps.z,taps.w)), .66);
    // Retain the measured sky fraction, diffuse only between open neighbours.
    return float4(c.r, max(c.r, transported * Cell.w) * c.a, openAvg * c.a, c.a);
}
float4 VisibilityPS(Varying i) : COLOR0 {
    float2 uv = i.uv * Window.xy + Window.zw + i.uv.yx * CrossTerms;
    // C1-smooth Hermite reconstruction over the exact 2x2 cell quad.
    // Support stays within 1 cell so thin walls never leak sky into closed rooms.
    float2 cellPos = uv / Cell.xy - .5;
    float2 base = floor(cellPos);
    float2 f = cellPos - base;
    float2 s = f * f * (3.0 - 2.0 * f);
    float2 uv00 = (base + .5) * Cell.xy;
    float4 c00 = tex2D(Image, uv00);
    float4 c10 = tex2D(Image, uv00 + float2(Cell.x, 0));
    float4 c01 = tex2D(Image, uv00 + float2(0, Cell.y));
    float4 c11 = tex2D(Image, uv00 + Cell.xy);
    float2 o = 1.0 - s;
    float4 w = float4(o.x * o.y, s.x * o.y, o.x * s.y, s.x * s.y);
    // Open-air samples exclude solid wall cells (a == 0) to eliminate dark
    // floor/wall halos while keeping closed interiors strictly sealed.
    float4 aw = w * float4(c00.a, c10.a, c01.a, c11.a);
    float aSum = aw.x + aw.y + aw.z + aw.w;
    float3 air = (c00.rgb * aw.x + c10.rgb * aw.y + c01.rgb * aw.z + c11.rgb * aw.w) / max(aSum, 1e-4);
    air *= step(1e-4, aSum);
    float wallSky = c00.r * w.x + c10.r * w.y + c01.r * w.z + c11.r * w.w;
    float isWall = tex2D(Surface, i.uv).r;
    float dome = .38 * air.r + .24 * air.g + .38 * air.b;
    return float4(lerp(dome, wallSky, isWall), 0, 0, lerp(air.g, wallSky, isWall));
}
float4 DiscPS(Varying i) : COLOR0 {
    float2 d = Pixel * .78;
    float4 rays = .4 * tex2D(Image, i.uv);
    rays += .15 * (tex2D(Image, i.uv + d) + tex2D(Image, i.uv - d)
                 + tex2D(Image, i.uv + float2(d.x,-d.y)) + tex2D(Image, i.uv + float2(-d.x,d.y)));
    return dot(rays, float4(.185,.315,.315,.185));
}

float Occlusion(float u, float r) {
    float depth = tex2Dlod(Horizon, float4(u, Source.w, 0, 0)).r;
    return 1 - smoothstep(depth, depth + .033, r);
}
float4 EmitterPS(Varying i) : COLOR0 {
    float d2 = dot(i.uv, i.uv);
    float d = sqrt(max(d2, 1e-10));
    float metres = d * Source.z;
    float2 ray = i.uv / d;
    // Filter visibility after the depth comparison. Blending distances
    // across a silhouette would invent blockers in the open sector.
    float rayIndex = atan2(ray.y, ray.x + (d2 < 1e-10 ? .0001 : 0)) * (1024 * .159154943);
    float f = frac(rayIndex);
    float u = (floor(rayIndex) + .5) / 1024;
    float4 taps = float4(Occlusion(u - 1.0/1024, metres), Occlusion(u, metres),
                          Occlusion(u + 1.0/1024, metres), Occlusion(u + 2.0/1024, metres));
    float g = 1 - f;
    float4 weights = float4(g*g*g, 4 - 6*f*f + 3*f*f*f, 4 - 6*g*g + 3*g*g*g, f*f*f) / 6;
    float visibility = dot(taps, weights);
    // Power, not display RGB, adds in the FP16 emitter buffer. Softened
    // inverse square times a finite window, continuous at the source radius.
    // Visibility is fractional area and is applied once, not squared.
    float window = saturate(1 - d2);
    float cutoff = window * window;
    float radial = cutoff / (1 + 9 * d2);
    float forward = saturate(dot(ray, Axis));
    float cone = .78 * pow(forward, 26) + .22 * pow(forward, 6);
    float spill = .04 * exp(-metres * 2.4);
    float spot = cutoff * (cone + spill) / (1 + 5 * d2);
    float3 energy = Flux.rgb * Flux.rgb * visibility * lerp(radial, spot, Flux.w);
    return float4(energy, dot(energy, float3(.213,.715,.072)) * Flux.w);
}

// Bounded *response* only: 8-bit snow gradients and scattering weights.
// The final world multiplier below never decodes or re-adds this buffer.
float4 ResponsePS(Varying i) : COLOR0 {
    float4 energy = max(0, tex2D(Image, i.uv));
    return sqrt(energy / (1 + energy));
}

float4 ContactPS(Varying i) : COLOR0 {
    // Approximate the solid angle covered by the body above each
    // contact point. Average columns so the snow cannot reflect a
    // second, squashed copy of the wheels and cab.
    float a = 0;
    [unroll] for (int j = 0; j < 6; j++) {
        float2 tap = float2(i.uv.x, .24 + j * .104);
        float2 dx = float2(.011 + .0021 * j, 0);
        a += tex2D(Image,tap).a * 2 + tex2D(Image,tap + dx).a + tex2D(Image,tap - dx).a;
    }
    float coverage = smoothstep(.05,.70,a / 24);
    return coverage * smoothstep(.10,.74,i.uv.y) * (1 - smoothstep(.83,1,i.uv.y));
}

// The target is UNorm8. Reserve highlight headroom BEFORE DrawMap's
// 2 * albedo * LightMap. A scalar C1 shoulder preserves chromatic ratios;
// the post effect cannot recover channels that clipped at this boundary.
float3 EncodeLightMap(float3 power) {
    float3 amplitude = sqrt(max(0, power));
    float peak = max(amplitude.r, max(amplitude.g, amplitude.b));
    float width = DisplayRange.y - DisplayRange.x;
    float excess = max(peak - DisplayRange.x, 0);
    float mapped = min(peak, DisplayRange.x) + width * excess / (width + excess);
    return amplitude * (mapped / max(peak, 1e-6));
}

float4 ResolvePS(Varying i) : COLOR0 {
    float4 m = tex2D(Surface, i.uv);
    float4 v = saturate(tex2D(Image, i.uv));
    float wall = m.r, room = m.g, zenith = m.b;
    float3 native = tex2D(Native, i.uv).rgb;
    float3 localPower = tex2D(Local, i.uv).rgb;

    // Green is the room *identity*, never a function of sky visibility.
    // An open hatch admits direct light but does not turn the room into
    // outside. Closed walls already interrupted the 4-neighbour transport.
    float transfer = saturate(v.a - v.r);
    float3 diffuse = Sky * v.r + (Sky + .45 * (Sun + Moon)) * (.54 * transfer);
    float3 direct = Sun * v.g + Moon * v.b;
    float aperture = saturate(zenith + .65 * v.r);
    float3 sky = diffuse * lerp(1, .34 + .66 * aperture, room) + direct;
    sky = lerp(sky, Sky * (.74 * v.r) + direct * .48, wall);

    float2 tangent = GroundAxis;
    float contact = m.a * .36 + .22 * (tex2D(Surface,i.uv+tangent).a + tex2D(Surface,i.uv-tangent).a)
                   + .10 * (tex2D(Surface,i.uv+2*tangent).a + tex2D(Surface,i.uv-2*tangent).a);
    sky *= 1 - .38 * contact;

    // Native sprites, hull colours and background lights have already
    // been resolved together by LightManager. A dark floor is a lower
    // bound on ambient, never another light stacked on an authored room.
    float3 indoors = clamp(.34 * RoomAmbient, .012, .048);
    float3 floorLight = lerp(float3(.025,.037,.057), indoors, room);
    float3 basePower = max(floorLight * floorLight, sky * sky + native * native);

    // Air is an optical path mask, not scene coverage and not LOS.
    float exterior = max(zenith, smoothstep(.012,.43,v.r));
    float roomAir = saturate(.18 * v.r + .08 * transfer + .10 * zenith);
    float air = lerp(exterior, roomAir, room) * (1 - wall);
    return float4(EncodeLightMap(basePower + localPower), air);
}

float4 BackgroundPS(Varying i) : COLOR0 {
    float3 p = float3(i.uv, 1);
    float2 uv = float2(dot(p, SkyU.xyz), dot(p, SkyV.xyz));
    float3 sky = tex2D(Image, uv).rgb;
    float4 m = tex2D(Surface, i.uv);
    float4 v = tex2D(Visible, i.uv);
    float horizon = max(m.b, smoothstep(.002, .060, v.a));
    float3 rock = float3(.029,.049,.078);
    return float4(lerp(rock, sky, horizon * (1 - m.r) * (1 - m.g)), 1);
}

technique Response { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ResponsePS(); } }
technique Shadow { pass P0 { VertexShader = compile VS_PROFILE EdgeVS(); PixelShader = compile PS_PROFILE Black(); } }
technique Barrier { pass P0 { VertexShader = compile VS_PROFILE BarrierVS(); PixelShader = compile PS_PROFILE Black(); } }
technique Solid { pass P0 { VertexShader = compile VS_PROFILE WorldVS(); PixelShader = compile PS_PROFILE White(); } }
technique Contact { pass P0 { VertexShader = compile VS_PROFILE WorldVS(); PixelShader = compile PS_PROFILE ContactPS(); } }
technique Emitter { pass P0 { VertexShader = compile VS_PROFILE WorldVS(); PixelShader = compile PS_PROFILE EmitterPS(); } }
technique Integrate { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE IntegratePS(); } }
technique Scatter { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ScatterPS(); } }
technique Disc { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE DiscPS(); } }
technique Visibility { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE VisibilityPS(); } }
technique Resolve { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ResolvePS(); } }
technique Copy { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE CopyPS(); } }
technique Background { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE BackgroundPS(); } }
