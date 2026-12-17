#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 MatrixTransform;
float4 FogColor;
float4 FogSettings;
float4 WindSettings;
float4 CameraSettings;
float4 CameraBasis, MaskBounds, GustBounds;
float4 ZoneWindow, FieldExtent, FlakeProfile, MinimumPixels;
texture WindTile;
sampler WindSampler : register(s5) = sampler_state {
    Texture=<WindTile>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=WRAP; AddressV=WRAP;
};
float4 SnowSettings;
float4 Crystals;
float4 WeatherPhase;
float2 WeatherCycle;
float MaterialPass;
float4 ParticleTint;
float4 DebrisPhase;
texture Texture;
texture GustTexture;
texture FlakeAtlas;
texture SceneLighting;
texture AirSource;
sampler AirSampler : register(s4) = sampler_state {
    Texture=<AirSource>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
float4 IncidentScreen;
sampler SceneSampler : register(s2) = sampler_state {
    Texture = <SceneLighting>;
    MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE;
    AddressU = CLAMP; AddressV = CLAMP;
};
sampler TextureSampler : register(s0) = sampler_state {
    Texture = <Texture>;
    MinFilter = LINEAR;
    MagFilter = LINEAR;
    MipFilter = NONE;
    AddressU = CLAMP;
    AddressV = CLAMP;
};
sampler GustSampler : register(s1) = sampler_state {
    Texture = <GustTexture>;
    MinFilter = LINEAR;
    MagFilter = LINEAR;
    MipFilter = NONE;
    AddressU = CLAMP;
    AddressV = CLAMP;
};
sampler FlakeSampler : register(s3) = sampler_state {
    Texture = <FlakeAtlas>;
    MinFilter = LINEAR;
    MagFilter = LINEAR;
    MipFilter = NONE;
    AddressU = CLAMP;
    AddressV = CLAMP;
};
struct Input { float4 Position : POSITION0; float4 Color : COLOR0; float2 Uv : TEXCOORD0; };
struct Output { float4 Position : SV_POSITION; float4 Color : COLOR0; float2 Uv : TEXCOORD0; };
Output VS(Input input) {
    Output output;
    output.Position = mul(input.Position, MatrixTransform);
    output.Color = input.Color;
    output.Uv = input.Uv;
    return output;
}
// Vertex coordinates are metres relative to the submitted camera centre,
// Y up. MaskBounds and GustBounds are top-left and signed reciprocal extent.
float2 MapUV(float2 p, float4 bounds, float2 active, float halfTexel) {
    return clamp((p - bounds.xy) * bounds.zw, halfTexel, active - halfTexel);
}
float ZoneDistance(float2 p) {
    float2 d = min(p - ZoneWindow.xy, ZoneWindow.zw - p);
    return min(d.x, d.y);
}

struct Grain {
    float4 Motion : POSITION0; // centre.xy, projected shutter vector.zw
    float Diameter : TEXCOORD0;
    float4 Sample : COLOR0; // corner, variant, stratum, coverage
};
struct Projected {
    float4 Position : SV_POSITION;
    float4 Color : COLOR0;
    float2 Uv : TEXCOORD0;
    float4 Field : TEXCOORD1;
};

Projected FlakeVS(Grain input) {
    Projected output;
    float3 id = floor(input.Sample.rgb * 255 + .5);
    float2 corner = float2(frac(.5 * id.x) * 2, floor(.5 * id.x));
    float4 layers = 1 - step(.5, abs(id.z - float4(0, 1, 2, 3)));
    float wake = step(3.5, id.z);
    float debris = step(4.5,id.z);
    float dust = step(5.5,id.z);
    float pixel = WindSettings.w;
    float diameter = clamp(input.Diameter,
        pixel * (dot(layers, MinimumPixels) + 1.65 * wake),
        pixel * (2.45 + .75 * layers.x + 5.55 * wake));
    float coverage = saturate(input.Diameter / max(.000001, diameter));
    float opacity = pow(max(.18 - .11 * layers.y, coverage), .48 + .32 * layers.y);

    // Reconstruct a velocity-aligned footprint. A long exposure covers
    // more area but does not acquire a proportionally brighter albedo.
    float2 origin = input.Motion.xy + input.Motion.zw * (debris * DebrisPhase.x);
    float curved = debris * step(1e-10,dot(input.Motion.zw,input.Motion.zw));
    origin.y += curved * DebrisPhase.y * lerp(1,DebrisPhase.w,dust);
    float2 shutter = input.Motion.zw * lerp(1,DebrisPhase.z,debris);
    float speed = length(shutter);
    float2 axis = speed > .00001 ? shutter / max(.00001, speed) : float2(1, 0);
    float aspect = FlakeProfile.y + 1.65 * smoothstep(.015, .18, speed)
                 + .75 * layers.z + 2.45 * wake;
    float stretch = min(speed, diameter * aspect);
    float ratio = diameter / max(.000001, diameter + stretch);
    float2 s = (corner - .5) * FlakeProfile.x;
    float2 position = origin + s.x * (diameter + stretch) * axis
        + s.y * diameter * (.77 + .23 * ratio) * float2(-axis.y, axis.x);
    output.Position = mul(float4(position, 0, 1), MatrixTransform);
    output.Field = float4(position, output.Position.xy * float2(.5, -.5) + .5);
    float2 tile = float2(frac(id.y * .25) * 4, floor(id.y * .25));
    output.Uv = (tile * 64 + .5 + corner * 63) * float2(1.0 / 256, 1.0 / 128);
    float3 albedo = lerp(float3(.995, .998, 1), ParticleTint.rgb, .16 + .28 * layers.y + .28 * wake);
    albedo *= 1 - .06 * layers.y - .04 * layers.z - .05 * wake;
    albedo *= 1 - (debris-dust)*float3(.133,.096,.045);
    output.Color = float4(albedo, input.Sample.a * opacity * sqrt(ratio));
    return output;
}
float4 FlakePS(Projected input) : COLOR0 {
    float4 texel = tex2D(FlakeSampler, input.Uv);
    float edge = ZoneDistance(input.Field.xy);
    float2 maskUV = MapUV(input.Field.xy, MaskBounds, FieldExtent.xy, FlakeProfile.z);
    float open = tex2D(TextureSampler, maskUV).r;
    // The CPU already integrated fractional exposure at the centre. This
    // per-fragment aperture gate just trims the quad at solid walls.
    float path = tex2D(SceneSampler, input.Field.zw).a;
    float air = lerp(1, path, IncidentScreen.w);
    float gate = lerp(1, saturate(16 * min(open, air)), smoothstep(0, .35, edge));
    float alpha = saturate(texel.a * input.Color.a * gate);
    // Straight albedo + independent coverage. The native LightMap multiplication
    // is still ahead of us. Its RGB must not be sampled in this material.
    return float4(texel.rgb * input.Color.rgb * (1 - MaterialPass), alpha);
}

// One bilinear read of a periodic C2-interpolated potential. Integer octave
// transforms preserve the seam even when a CPU-reduced phase wraps at 256.
float4 Potential(float2 p) {
    float2 f = frac(p);
    float2 s = f * f * f * (f * (f * 6 - 15) + 10);
    return tex2D(WindSampler, (floor(p) + s + .5) * (1.0 / 256));
}

float4 PS(Output input) : COLOR0 {
    float2 p = CameraBasis.xy * (input.Uv.x - .5) + CameraBasis.zw * (input.Uv.y - .5);
    float edge = ZoneDistance(p);
    float zone = smoothstep(0, .35, edge);
    // Match the native/custom crossfade in skylight.fx ResolvePS.
    float resolved = IncidentScreen.w * zone;
    float2 screenUV = CameraSettings.xy + input.Uv * IncidentScreen.xy;
    float4 incident = tex2D(SceneSampler, screenUV);
    float4 local = min(65504, tex2D(AirSampler, screenUV)) * (resolved * ParticleTint.w);
    float4 mask = tex2D(TextureSampler, MapUV(p, MaskBounds, FieldExtent.xy, FlakeProfile.z));
    float gust = tex2D(GustSampler, MapUV(p, GustBounds, FieldExtent.zw, FlakeProfile.w)).r;
    gust = lerp(.5, gust, zone);
    // Native alpha outside the custom solve is not an air mask.
    float exposure = zone * min(mask.r, lerp(1, incident.a, IncidentScreen.w));

    float2 path = p - FogSettings.yz;
    float distance = sqrt(dot(path,path) + FogSettings.w * FogSettings.w);
    float windLen = length(WindSettings.xy);
    float2 axis = WindSettings.xy / max(.01, windLen);
    float2 coarse = WeatherPhase.xy + p * CameraSettings.z;
    float2 fine = WeatherPhase.zw + p * CameraSettings.w;
    float4 front = Potential(coarse);
    float4 eddy = Potential(fine);
    float2 warp = (eddy.gb - .5) * (.54 + WindSettings.z) + (front.zy - .5) * .68;
    float2 ribbon = float2(fine.x, fine.y * 3) + warp;
    float2 along = axis * float2(.37, 1.11);
    float stream = .5 * (Potential(ribbon - along).a + Potential(ribbon + along).a);
    float fibres = Potential(float2(2 * fine.x + fine.y, 6 * fine.y) + 1.6 * warp).g;
    stream = lerp(stream, fibres, .33 * (1 - smoothstep(.05, .28, WindSettings.w)));
    float drift = zone * (mask.b * .86 + mask.g * .74) *
        (.28 + .96 * smoothstep(.21, .83, stream)) * (.56 + .82 * gust);

    // Stratified path integration in station metres, not screen-space FBM.
    // Extinction is 3.912023 / visibility. A denser squall narrows contrast
    // progressively rather than flattening every location to the same white.
    float2 ray = path * CameraSettings.z;
    float billow = .5 * (Potential(coarse - .211325 * ray).r + Potential(coarse - .788675 * ray).r);
    float storm = saturate(.72 * SnowSettings.x + .68 * SnowSettings.y) * saturate((windLen - 4) / 14);
    float curtain = smoothstep(.16, .86, front.r * .6 + eddy.b * .4);
    float sigma = max(0, FogSettings.x) * (.64 + .72 * billow) * (.76 + .48 * gust);
    sigma *= 1 + .82 * storm * (curtain - .5);
    float column = sigma * distance * lerp(.66, 1, smoothstep(1.3, 10, distance));
    float ground = drift * (.32 + .39 * front.g);
    float depth = min(8, exposure * (column + ground + .055 * Crystals.x));
    float transmittance = exp(-depth);
    float alpha = 1 - transmittance;
    [branch] if (MaterialPass > .5) return float4(0, 0, 0, alpha);

    // Visibility-filtered linear power only steers the phase and hue of
    // existing scatter. Never add LocalTarget on top of resolved incident
    // light, or let a lamp change transmittance through otherwise clear air.
    float mu = .42 * dot(path / max(12, distance), Crystals.yz);
    float phase = .6636 / pow(max(.24, 1.3364 - 1.16 * mu), 1.5);
    float3 cloud = FogColor.rgb * (.79 + .10 * front.g + (.08 + .11 * SnowSettings.z) * phase);
    float3 albedo = lerp(cloud, ParticleTint.rgb, .36 * ground / max(.0001, column + ground));
    float peak = max(local.r, max(local.g, local.b));
    float3 hue = local.rgb / max(.0001, peak);
    float2 alongView = IncidentScreen.xy * (input.Uv - .5) * (.135 / max(.1,distance));
    float outward = min(65504,tex2Dlod(AirSampler,float4(screenUV+alongView,0,0)).a);
    float inward = min(65504,tex2Dlod(AirSampler,float4(screenUV-alongView,0,0)).a);
    float forward = clamp(4*(outward-inward) / (.01 + outward + inward),-.85,.85);
    float lobe = .7696 * pow(1.2304 - .96*forward, -1.5);
    float beam = local.a * (.56 + .44*lobe);
    float direct = beam / (1 + beam);
    float scatter = saturate((.29 * peak / (1 + peak) + .65 * direct) * SnowSettings.w);
    float3 field = incident.rgb * IncidentScreen.z;
    float3 radiance = lerp(field, hue * max(field.r, max(field.g, field.b)), scatter);

    float glint = pow(saturate(sin(WeatherCycle.x * 91 + eddy.a * 27)), 20);
    glint *= Crystals.x * smoothstep(.94, 1, eddy.r) * (.35 * Crystals.w + direct);
    albedo = lerp(albedo, ParticleTint.rgb, saturate(.52 * scatter + glint));
    // Premultiplied over. Nothing can bypass the open-air path or the
    // subsequent native LOS. The corresponding bloom mask is black above.
    // Bound a bright beam without clipping the channels independently.
    float3 source = max(0, albedo * radiance);
    return float4(source * (alpha / max(1, max(source.r, max(source.g, source.b)))), alpha);
}

technique Weather {
    pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE PS(); }
}
technique Flakes {
    pass P0 { VertexShader = compile VS_PROFILE FlakeVS(); PixelShader = compile PS_PROFILE FlakePS(); }
}
