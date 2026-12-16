#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 MatrixTransform;
float2 Direction, Pixel, CrossTerms, Axis, Sight, GroundAxis;
float4 Cell, Window, Source, Flux, SkyU, SkyV;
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
    v.p.xy += v.uv * max(0, .72 * Cell.z - v.p.z);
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
    float4 taps = float4(tex2D(Image, i.uv + dx).g, tex2D(Image, i.uv - dx).g,
                         tex2D(Image, i.uv + dy).g, tex2D(Image, i.uv - dy).g);
    float transported = lerp(dot(taps, .25), max(max(taps.x,taps.y), max(taps.z,taps.w)), .66);
    // Retain the measured sky fraction, diffuse only between open neighbours.
    return float4(c.r, max(c.r, transported * Cell.w) * c.a, dot(taps, .25) * c.a, c.a);
}
float4 VisibilityPS(Varying i) : COLOR0 {
    float2 uv = i.uv * Window.xy + Window.zw + i.uv.yx * CrossTerms;
    float4 h = tex2D(Image, uv);
    float dome = .38 * h.r + .24 * h.g + .38 * h.b;
    return float4(dome, 0, 0, h.g);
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
    float u = atan2(ray.y, ray.x + (d2 < 1e-10 ? .0001 : 0)) * .159154943 + .5 / 1024;
    float centre = Occlusion(u, metres);
    float spread = (1 + saturate(metres * .4)) / 1024;
    float visibility = .50 * centre + .25 * (Occlusion(u + spread, metres) + Occlusion(u - spread, metres));
    float t = saturate(1 - d2 / .9025);
    float radial = t * t / (1 + 4.2 * d2);
    float forward = dot(ray, Axis);
    float angle = max(0, 1 - forward);
    float cone = .74 * exp(-angle * 28) + .26 * exp(-angle * 6.8);
    float spot = (1.13 * cone + .19 * exp(-metres * 1.65)) * t * t / (1 + 2.4 * d2);
    float3 energy = Flux.rgb * visibility * lerp(radial, spot, Flux.w);
    return float4(energy, dot(energy, float3(.213,.715,.072)) * Flux.w);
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

float3 Compress(float3 light) {
    // The engine applies 2*LightMap in display space. Keep midtones linear
    // and reserve headroom for emissive surfaces without changing hue.
    float peak = max(light.r, max(light.g, light.b));
    float excess = max(0, peak - .42);
    float mapped = min(peak, .42) + .32 * excess / (.32 + excess);
    return light * (mapped / max(.00001, peak));
}

float4 ResolvePS(Varying i) : COLOR0 {
    float4 m = tex2D(Surface, i.uv);
    float4 v = tex2D(Image, i.uv);
    float4 lamps = tex2D(Local, i.uv);
    float3 native = tex2D(Native, i.uv).rgb;
    float3 direct = Sun * v.g + Moon * v.b;
    float3 shade = float3(.056,.076,.109);
    float3 reflected = (Sky + .45 * (Sun + Moon)) * saturate(v.a - v.r) * .54;
    float3 incident = Sky * v.r + direct + reflected;
    // Solid cross-sections receive indirect light on their visible face.
    // They never conduct direct illumination to the opposite side.
    float3 facade = Sky * (.36 + .34 * m.b) + (Sun + Moon) * (.10 + .18 * m.b);
    incident = lerp(incident, facade, m.r);
    // Integrate a finite contact penumbra parallel to the snow surface.
    float2 tangent = GroundAxis;
    float contact = m.a * .36 + .22 * (tex2D(Surface,i.uv+tangent).a + tex2D(Surface,i.uv-tangent).a)
                   + .10 * (tex2D(Surface,i.uv+2*tangent).a + tex2D(Surface,i.uv-2*tangent).a);
    float3 irradiance = sqrt(shade * shade + incident * incident) * (1 - .38 * contact);
    float3 total = irradiance + native + lamps.rgb;
    // Optical path in the camera-facing slice. Interior aerosol only enters
    // with transported sky. A wall face is a receiver, never an air cell.
    float exterior = max(m.b, smoothstep(.012,.43,v.r));
    float air = lerp(exterior, .24 * v.r, m.g) * (1 - m.r);
    return float4(Compress(total), air);
}

float4 BackgroundPS(Varying i) : COLOR0 {
    float3 p = float3(i.uv, 1);
    float2 uv = float2(dot(p, SkyU.xyz), dot(p, SkyV.xyz));
    float3 sky = tex2D(Image, uv).rgb;
    float4 m = tex2D(Surface, i.uv);
    float4 v = tex2D(Visible, i.uv);
    float horizon = max(m.b, smoothstep(.002, .060, v.a));
    float3 rock = float3(.029,.049,.078);
    return float4(lerp(rock, sky, horizon * (1 - m.g) * (1 - m.r)), 1);
}

// Match the native visibility taps. Hidden surfaces are reconstructed from
// the static background only. No sample of the live foreground is needed.
float Hidden(float2 uv) {
    float2 d = float2(.005,.005);
    float v = tex2D(Native, uv+d).r + tex2D(Native, uv-d).r
            + tex2D(Native, uv+float2(d.x,-d.y)).r + tex2D(Native, uv+float2(-d.x,d.y)).r;
    return saturate((1 - v * .25) * Sight.x);
}
float4 ObscurePS(Varying i) : COLOR0 { return Hidden(i.uv); }
float4 BackdropPS(Varying i) : COLOR0 {
    float4 bg = tex2D(Image, i.uv);
    float4 lamp = tex2D(Local, i.uv);
    float4 m = tex2D(Surface, i.uv);
    float3 skylight = Sky * (.24 + .58 * m.b) * (1 - m.g);
    float3 reflected = .32 * lamp.rgb * (1 - saturate(lamp.a * 4));
    float3 fill = float3(.081,.108,.156) + skylight + reflected;
    fill = lerp(fill, float3(.26,.044,.052), Sight.y);
    return float4(bg.rgb * fill, bg.a) * Hidden(i.uv);
}
technique Obscure { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ObscurePS(); } }
technique Backdrop { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE BackdropPS(); } }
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
