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
float2 DisplayRange; // Black-native knee and ceiling, in native Color LightMap amplitude.
float ExposureEV;    // Power stops for optional emission only, never a scene/exposure multiplier.
float3 RoomAmbient;
float4 StationX, StationY, ZoneBounds;
float Extinction;
float Reach;
float3 Sky, Sun, Moon;

texture InputTexture, Lamps, Emitters, Materials, RadialDepth;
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
    // Eight RGBA batches integrate 32 evenly spaced directions.
    float q = dot(tex2D(Image, i.uv), .03125);
    return float4(q, q, 0, .125);
}
float FluxStep(float4 centre, float4 west, float4 east, float4 south, float4 north) {
    float2 sum = west.ga + east.ga + south.ga + north.ga;
    float incoming = .25 * Cell.w * (sum.x + .36 * (4 - sum.y) * centre.g);
    return max(centre.r, incoming) * centre.a;
}

float4 ScatterPS(Varying i) : COLOR0 {
    float2 dx = float2(Cell.x, 0), dy = float2(0, Cell.y);
    float4 c = tex2D(Image, i.uv);
    float4 r = tex2D(Image, i.uv + dx), l = tex2D(Image, i.uv - dx);
    float4 d = tex2D(Image, i.uv + dy), u = tex2D(Image, i.uv - dy);
    float4 ru = tex2D(Image,i.uv + dx - dy), rd = tex2D(Image,i.uv + dx + dy);
    float4 lu = tex2D(Image,i.uv - dx - dy), ld = tex2D(Image,i.uv - dx + dy);
    float mid = FluxStep(c,r,l,d,u);
    float4 next;
    next.x = FluxStep(r,c,tex2D(Image,i.uv + 2*dx),rd,ru);
    next.y = FluxStep(d,c,tex2D(Image,i.uv + 2*dy),rd,ld);
    next.z = FluxStep(l,c,tex2D(Image,i.uv - 2*dx),ld,lu);
    next.w = FluxStep(u,c,tex2D(Image,i.uv - 2*dy),ru,lu);
    next = lerp(mid,next,step(Cell.xyxy,float4(1-i.uv,i.uv)));
    float blocked = 4 - (r.a+l.a+d.a+u.a);
    float incoming = .25 * Cell.w * (dot(next,1) + .36 * blocked * mid) * c.a;
    return float4(c.r,max(c.r*c.a,incoming),incoming,c.a);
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
    float3 receiver = tex2D(Surface, i.uv).rgb;
    float isWall = receiver.r;
    // A subcell strip of open air against an oblique wall can have four
    // blocked neighbours. Fade to the continuous cap irradiance there.
    // The full-resolution zenith and room mask prohibit crossing a ceiling.
    float exposed = receiver.b * (1 - receiver.g);
    float confidence = smoothstep(0,.35,aSum);
    float cap = max(wallSky,.5*exposed);
    air.rg = lerp(cap.xx,air.rg,lerp(1,confidence,exposed));
    // Keep ballistic and diffuse paths distinct. In particular spreading a
    // corner's indirect light must not create visibility of the solar disc.
    return float4(lerp(air.r, wallSky, isWall), 0, 0, lerp(air.g, wallSky, isWall));
}

float4 DiscPS(Varying i) : COLOR0 {
    // Limit reconstruction to a single receiver. Filtering the coverage
    // across a door jamb or room edge would brighten a sealed receiver.
    float2 d = Pixel * .66;
    float2 side = float2(d.x, -d.y);
    float4 a = tex2D(Image, i.uv);
    float4 rays = .5 * a + .125 * (tex2D(Image, i.uv+d) + tex2D(Image, i.uv-d)
                 + tex2D(Image, i.uv+side) + tex2D(Image, i.uv-side));
    float2 id = tex2D(Surface, i.uv).rg;
    float2 nearID = tex2D(Surface,i.uv+d).rg + tex2D(Surface,i.uv-d).rg
                  + tex2D(Surface,i.uv+side).rg + tex2D(Surface,i.uv-side).rg;
    float2 edge = abs(nearID - 4*id);
    rays = lerp(rays, a, saturate(edge.x + edge.y));
    return dot(rays, float4(.185,.315,.315,.185));
}

float DepthAt(float ray, float row) {
    return tex2Dlod(Horizon, float4((ray + .5) / 1024, row, 0, 0)).r;
}

float AngularVisibility(float index, float row, float receiver, float aperture) {
    // Sample depth at the exact ray centres, including the wrap at -pi.
    // Only *comparison results* are filtered. A distant opening must
    // never interpolate the nearest wall to halfway across the room.
    float k = floor(index), f = index - k;
    float4 dl = float4(DepthAt(k-3,row),DepthAt(k-2,row),DepthAt(k-1,row),DepthAt(k,row));
    float4 dr = float4(DepthAt(k+1,row),DepthAt(k+2,row),DepthAt(k+3,row),DepthAt(k+4,row));
    float4 xl = float4(-3,-2,-1,0) - f;
    float4 xr = float4(1,2,3,4) - f;
    // 2-D finite emitter: penumbra angle ~= R * (1/zBlocker - 1/zReceiver).
    // Blend the blocker estimate itself across bins to avoid a temporal
    // step as the light rotates. Support fades to zero at +/-4 rays.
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
        // Effective luminous half-width in metres: area fixtures, torch, headlamp.
        float aperture = lerp(.085, clamp(sizeRow.x * .004, .022, .070), flux.w);
        float visibility = AngularVisibility(rayIndex, sizeRow.y, metres, aperture);
        float window = saturate(1 - d2);
        float cutoff = window * window;
        float radial = cutoff / (1 + 9 * d2);
        float forward = saturate(dot(ray, axis));
        float cone = .78 * pow(forward, 26) + .22 * pow(forward, 6);
        float spill = .04 * exp(-metres * 2.4);
        float spot = cutoff * (cone + spill) / (1 + 5 * d2);
        // Constant extinction along the path from the actual source to the
        // receiver. Camera-to-receiver inscattering belongs to weather.fx.
        float transmittance = exp(-metres * max(0, Extinction) * airFraction);
        float3 energy = flux.rgb * flux.rgb * (visibility * transmittance * lerp(radial, spot, flux.w));
        result = float4(energy, dot(energy, float3(.2126,.7152,.0722)) * flux.w);
    }
    return result;
}

// Single source entry point for the optical probes. Runtime uses the
// identical function with a packed stream, one indexed draw for all lamps.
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
    // Endpoint quadrature along the path through a hatch. A sealed room
    // remains free from exterior snowfall extinction, at either end.
    float receiver = 1 - tex2D(Surface, i.screen).g;
    float airFraction = .5 * (receiver + i.axisExterior.z);
    return EmitterEnergy(i.uvSizeRow.xy, i.uvSizeRow.zw, i.flux, i.axisExterior.xy, airFraction);
}

// Bounded inspection view only. Snow and air read the FP16 source directly.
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
    // UV.y measures depth below the actual receiver. The strip ends at
    // the bed, so this attenuation cannot shade a band of empty air.
    return coverage * (1 - smoothstep(0,1,i.uv.y));
}

// This is an SDR compatibility operator, not an inverse camera response.
// The engine already encoded N into a Color target. Don't expose it again,
// infer scene radiance from it, or manufacture highlights it clipped away.
float3 ResolveIncrement(float3 native, float3 power, float zone) {
    float h = max(0, DisplayRange.y - max(native.r, max(native.g, native.b)));
    if (zone <= 0 || h <= 0) return native;
    float3 Q = exp2(clamp(ExposureEV, -4.0, 4.0)) * max(power, 0);
    // Rationalized sqrt(N*N + Q) - N: a dim independent emitter still
    // contributes in first order in POWER above a lit receiver. The zero
    // denominator exists iff that channel has both zero N and zero Q.
    float3 denom = sqrt(native * native + Q) + native;
    float3 d = Q / (denom + (1 - sign(denom)));
    float p = max(d.r, max(d.g, d.b));
    if (p <= 0) return native;
    float k = h * (DisplayRange.x / DisplayRange.y);
    if (p <= k) return native + zone * d;
    float width = h - k, t = (p - k) / width;
    // C2 at the identity knee. One gain on the increment vector preserves
    // its hue, never rotates/recompresses the protected native vector.
    float mapped = k + width * (1 - rcp(1 + t + t*t));
    // Normalize first: the peak channel is exactly 1 before multiplying
    // by the shoulder. Reassociating as d * (mapped/p) can alternate by
    // an ULP in the nearly-flat tail for increasing FP16 inputs.
    return native + (d / p) * (zone * mapped);
}

float ZoneWeight(float2 uv) {
    // A zero-size window means a fully covered view, including offscreen
    // optical probe tools which supply no station transform.
    if (ZoneBounds.z <= ZoneBounds.x) return 1;
    float3 p = float3(uv, 1);
    float2 xy = float2(dot(p,StationX.xyz), dot(p,StationY.xyz));
    float2 edge = min(xy - ZoneBounds.xy, ZoneBounds.zw - xy);
    return smoothstep(0,.35,min(edge.x,edge.y));
}

float4 ResolvePS(Varying i) : COLOR0 {
    float4 m = tex2D(Surface, i.uv);
    float4 v = saturate(tex2D(Image, i.uv));
    float wall = m.r, room = m.g, zenith = m.b;
    float4 original = tex2D(Native, i.uv);
    float3 localPower = max(0, tex2D(Local, i.uv).rgb);

    // Independent emitters add POWER, not the square of a sum of display
    // amplitudes. Disc and aperture fractions are *area*, applied once.
    float transfer = saturate(v.a - v.r);
    float3 dome = Sky * Sky;
    float3 solar = Sun * Sun, lunar = Moon * Moon;
    float3 direct = solar * v.g + lunar * v.b;
    float3 diffuse = dome * v.r + transfer * (.55 * dome + .10 * (solar + lunar));
    float aperture = saturate(zenith + .65 * v.r);
    float3 sky = diffuse * lerp(1, .34 + .66 * aperture, room) + direct;
    sky = lerp(sky, dome * (.55 * v.r) + direct * .23, wall);
    float2 tangent = GroundAxis;
    float contact = m.a * .36 + .22 * (tex2D(Surface,i.uv+tangent).a + tex2D(Surface,i.uv-tangent).a)
                   + .10 * (tex2D(Surface,i.uv+2*tangent).a + tex2D(Surface,i.uv-2*tangent).a);
    sky *= 1 - .62 * contact;

    // Indoor ambient is a lower bound on mod sky transport, not another
    // copy of the native ambient or an emitter added on top of daylight.
    float3 indoors = clamp(.34 * RoomAmbient, 0, .048) * room;
    float3 power = max(indoors * indoors, sky) + localPower;
    // This alpha controls the optical path, NOT the visibility of the
    // player or destination coverage. Fully enclosed receivers have no fog.
    float exterior = max(zenith, smoothstep(.012,.43,v.r));
    float roomAir = max(zenith, saturate(.18 * v.r + .08 * transfer));
    float air = lerp(exterior, roomAir, room) * (1 - wall);
    float weight = ZoneWeight(i.uv);
    // Private packed map: RGB alone inherits native lighting. A is always
    // optical permeability, never the engine's unrelated native alpha.
    return float4(ResolveIncrement(original.rgb, power, weight), lerp(1, air, weight));
}

// A radiance layer, not a coverage mask. Native safe background geometry is drawn
// over it before either the world copy or LosShader.xTexture can see the target.
float4 BackdropPS(Varying i) : COLOR0 {
    float3 p = float3(i.uv, 1);
    float2 uv = float2(dot(p, SkyU.xyz), dot(p, SkyV.xyz));
    return float4(tex2D(Image, uv).rgb, 1);
}

technique Response { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ResponsePS(); } }
technique Shadow { pass P0 { VertexShader = compile VS_PROFILE EdgeVS(); PixelShader = compile PS_PROFILE Black(); } }
technique Barrier { pass P0 { VertexShader = compile VS_PROFILE BarrierVS(); PixelShader = compile PS_PROFILE Black(); } }
technique Solid { pass P0 { VertexShader = compile VS_PROFILE WorldVS(); PixelShader = compile PS_PROFILE White(); } }
technique Contact { pass P0 { VertexShader = compile VS_PROFILE WorldVS(); PixelShader = compile PS_PROFILE ContactPS(); } }
technique LampBatch { pass P0 { VertexShader = compile VS_PROFILE LampVS(); PixelShader = compile PS_PROFILE LampPS(); } }
technique Emitter { pass P0 { VertexShader = compile VS_PROFILE WorldVS(); PixelShader = compile PS_PROFILE EmitterPS(); } }
technique Integrate { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE IntegratePS(); } }
technique Scatter { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ScatterPS(); } }
technique Disc { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE DiscPS(); } }
technique Visibility { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE VisibilityPS(); } }
technique Resolve { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE ResolvePS(); } }
technique Copy { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE CopyPS(); } }
technique BackdropRadiance { pass P0 { VertexShader = compile VS_PROFILE ScreenVS(); PixelShader = compile PS_PROFILE BackdropPS(); } }
