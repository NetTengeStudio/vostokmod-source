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
float4 LayerOptics; // extinction per metre, front slab m, action slab m, sun dot parallel view ray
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
// Optional extension on the REAL particle material: 0=legacy; 1=geometry shelter with legacy
// colour; 2=geometry + locally backlit ice, SceneLighting@2 now reads a *verified actor-free*
// safe background. Nothing in this path takes the unlit playable image or the native LOS.
float V2FlakeMode;
texture V2CabTexture;
sampler V2CabSampler : register(s6) = sampler_state {
    Texture=<V2CabTexture>; MinFilter=POINT; MagFilter=POINT; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
float4 DebrisPhase;
texture Texture;
texture GustTexture;
texture FlakeAtlas;
texture SceneLighting;
texture AirSource;
sampler AirSampler : register(s4) = sampler_state {
    Texture=<AirSource>; MinFilter=LINEAR; MagFilter=LINEAR; MipFilter=NONE; AddressU=CLAMP; AddressV=CLAMP;
};
float4 LightScreen;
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
// Preserve the distinction between fractional exposure in open air and
// zero permeability in a closed receiver. Filtering can borrow density
// from a neighbour, but may not turn a solid/sheltered texel into fog.
float ReceiverAir(float2 uv, float filtered) {
    float pitch = 2 * FlakeProfile.z;
    float2 centre = (floor(uv / pitch) + .5) * pitch;
    return min(filtered, tex2Dlod(TextureSampler, float4(centre, 0, 0)).r);
}
float ZoneWeight(float2 p) {
    float2 d = min(p - ZoneWindow.xy, ZoneWindow.zw - p);
    return smoothstep(0, .35, min(d.x, d.y));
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

float FlakeDecode(float x) { return x<=.04045?x/12.92:pow((x+.055)/1.055,2.4); }
float FlakeEncode(float x) { return x<=.0031308?12.92*x:1.055*pow(max(0,x),1.0/2.4)-.055; }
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
    // Keep the original crystal width and opacity in the falling layers.
    // Only drift, rotor wash and debris need a long exposure.
    float airborne = saturate(layers.x + layers.y + layers.w);
    float stretch = min(speed, diameter * lerp(aspect,FlakeProfile.y,airborne));
    float ratio = diameter / max(.000001, diameter + stretch);
    float2 s = (corner - .5) * FlakeProfile.x;
    float2 position = origin + s.x * (diameter + stretch) * axis
        + s.y * diameter * lerp(.77 + .23 * ratio,1,airborne) * float2(-axis.y, axis.x);
    output.Position = mul(float4(position, 0, 1), MatrixTransform);
    output.Field = float4(position, output.Position.xy * float2(.5, -.5) + .5);
    float2 tile = float2(frac(id.y * .25) * 4, floor(id.y * .25));
    output.Uv = (tile * 64 + .5 + corner * 63) * float2(1.0 / 256, 1.0 / 128);
    float3 albedo = lerp(float3(.995, .998, 1), ParticleTint.rgb, .16 + .28 * layers.y + .28 * wake);
    albedo *= 1 - .06 * layers.y - .04 * layers.z - .05 * wake;
    albedo *= 1 - (debris-dust)*float3(.133,.096,.045);
    output.Color = float4(albedo, input.Sample.a * opacity * lerp(sqrt(ratio),1,airborne));
    return output;
}
float4 FlakePS(Projected input) : COLOR0 {
    float4 texel = tex2D(FlakeSampler, input.Uv);
    float weight = ZoneWeight(input.Field.xy);
    float2 maskUV = MapUV(input.Field.xy, MaskBounds, FieldExtent.xy, FlakeProfile.z);
    float filtered=tex2D(TextureSampler,maskUV).r;
    if (V2FlakeMode>.5) {
        float4 receiver=tex2D(V2CabSampler,input.Field.zw);
        // Precipitation particles have no proof of being in front of this steel/cab/pane.
        // Never paint a white grain over it. Fractional volume density was already integrated
        // at the real particle centre; only a shelter veto is required at the fragment.
        float outdoor=saturate(1-receiver.r-receiver.g-receiver.b);
        float gate=weight*step(.5/255.0,min(filtered,receiver.a))*outdoor;
        // A missing sky certificate does not substitute a generic dark material or sky
        // colour. Restore the authentic V1 aperture and scene-alpha path; the ONLY further
        // restriction on an otherwise live V2 receiver is its certified geometric shelter.
        if (V2FlakeMode<1.5) {
            float oldOpen=ReceiverAir(maskUV,filtered);
            float oldPath=tex2Dlod(SceneSampler,float4(input.Field.zw,0,0)).a;
            gate=weight*saturate(16*min(oldOpen,lerp(1,saturate(oldPath),LightScreen.w)))*
                 step(.5/255.0,receiver.a)*outdoor;
        }
        float3 grain=texel.rgb*input.Color.rgb;
        if (V2FlakeMode>1.5) {
            // Mode 2: just the co-registered private ArcticAtmosphere.Sky, never native
            // background, playable scene, LightMap or LOS. Measures the incident sky ray,
            // not the colour of an arbitrary white wall or another foreground object.
            float4 skyRay=tex2Dlod(SceneSampler,float4(input.Field.zw,0,0));
            float rayY=dot(float3(FlakeDecode(skyRay.r),FlakeDecode(skyRay.g),FlakeDecode(skyRay.b)),
                           float3(.2126,.7152,.0722));
            // Broad white ice can return ~0.62..0.84 of the relative diffuse-light anchor.
            // Only a brighter, certified incoming background ray makes the shadowed side
            // observable. Unknown and ordinary grey/dark incident sky retains V1 albedo.
            float backlit=step(.999,skyRay.a)*smoothstep(.62,.84,rayY);
            float2 tile=floor(input.Uv*float2(4,2)), local=2*frac(input.Uv*float2(4,2))-1;
            // Recover the crystal's true world-space long axis from the submitted quad:
            // this follows its interpolated shutter vector, not screen Y or cam roll.
            float2 ux=ddx(input.Uv),uy=ddy(input.Uv);
            float2 axis=(ddx(input.Field.xy)*uy.y-ddy(input.Field.xy)*ux.y)*
                         sign(ux.x*uy.y-ux.y*uy.x);
            float axisY=axis.y*rsqrt(max(1e-14,dot(axis,axis)));
            float tilt=.23+.69*abs(sin(.79*(tile.x+4*tile.y)+.31+.56*axisY));
            float fres=.018+.982*pow(1-tilt,5); // air/ice Fresnel within a finite rough aggregate
            float3 ice=lerp((.33+.22*tilt)*ParticleTint.rgb,float3(.64,.74,.85),fres);
            float rim=smoothstep(.32,.96,dot(local,local));
            float3 underside=texel.rgb*float3(FlakeEncode(ice.r),FlakeEncode(ice.g),FlakeEncode(ice.b))*
                             input.Color.rgb*(1-.12*rim);
            grain=lerp(grain,underside,backlit);
        }
        // Unchanged projected alpha, never a denser outline or an extra layer of particles.
        return float4(grain*(1-MaterialPass),saturate(texel.a*input.Color.a*gate));
    }
    float open = ReceiverAir(maskUV, filtered);
    // The CPU already integrated fractional exposure at the centre. This
    // per-fragment aperture gate just trims the quad at solid walls.
    float path = tex2D(SceneSampler, input.Field.zw).a;
    float air = lerp(1, saturate(path), LightScreen.w);
    float gate = weight * saturate(16 * min(open, air));
    float alpha = saturate(texel.a * input.Color.a * gate);
    // Straight albedo + independent coverage. The native LightMap multiplication
    // is still ahead of us. Its RGB must not be sampled in this material.
    return float4(texel.rgb * input.Color.rgb * (1 - MaterialPass), alpha);
}

// One bilinear read of a periodic C2-interpolated potential. Integer octave
// transforms preserve the seam even when a CPU-reduced phase wraps at 256.
float4 Potential(float2 p, float footprint) {
    // Smooth band limitation in lattice cells per *target pixel*, including
    // rolled/asymmetric/reduced targets and the finer ribbon octaves. Never
    // use derivatives of wrapped UV, which jump at each lattice seam.
    float keep = 1 - smoothstep(.30, 1.25, footprint);
    float2 f = frac(p);
    float2 s = f * f * f * (f * (f * 6 - 15) + 10);
    return lerp(.5, tex2D(WindSampler, (floor(p) + s + .5) * (1.0 / 256)), keep);
}

float4 PS(Output input) : COLOR0 {
    float2 p = CameraBasis.xy * (input.Uv.x - .5) + CameraBasis.zw * (input.Uv.y - .5);
    float zone = ZoneWeight(p);
    // Match the native/custom crossfade in skylight.fx ResolvePS.
    float resolved = LightScreen.w * zone;
    float2 screenUV = CameraSettings.xy + input.Uv * LightScreen.xy;
    float4 incident = tex2D(SceneSampler, screenUV);
    float4 local = min(65504, tex2D(AirSampler, screenUV)) * (resolved * ParticleTint.w);
    float2 maskUV = MapUV(p, MaskBounds, FieldExtent.xy, FlakeProfile.z);
    float4 mask = tex2D(TextureSampler, maskUV);
    // The resolved per-pixel aperture below owns walls and closed rooms.
    // Quantizing the atmospheric density to a second, coarser tile creates
    // rectangular fog steps along sloped terrain and roof edges.
    if (LightScreen.w < .5) mask.r = ReceiverAir(maskUV, mask.r);
    float gust = tex2D(GustSampler, MapUV(p, GustBounds, FieldExtent.zw, FlakeProfile.w)).r;
    gust = lerp(.5, gust, zone);
    // Native alpha outside the custom solve is not an air mask.
    // Do not interpolate a closed room towards open sky in the feather.
    // Unknown/outside is the identity operator: no scatter, T == 1.
    float exposure = zone * min(mask.r, lerp(1, saturate(incident.a), LightScreen.w));

    float windLen = length(WindSettings.xy);
    float2 axis = WindSettings.xy / max(.01, windLen);
    float2 coarse = WeatherPhase.xy + p * CameraSettings.z;
    float2 fine = WeatherPhase.zw + p * CameraSettings.w;
    float2 pixelSpan = abs(ddx(p)) + abs(ddy(p));
    float pixel = max(pixelSpan.x, pixelSpan.y);
    float coarseSpan = pixel * CameraSettings.z, fineSpan = pixel * CameraSettings.w;
    float4 front = Potential(coarse, coarseSpan);
    float4 eddy = Potential(fine, fineSpan);
    float2 warp = (eddy.gb - .5) * (.54 + WindSettings.z) + (front.zy - .5) * .68;
    float2 ribbon = float2(fine.x, fine.y * 3) + warp;
    float2 along = axis * float2(.37, 1.11);
    float stream = .5 * (Potential(ribbon - along, 3 * fineSpan).a + Potential(ribbon + along, 3 * fineSpan).a);
    float fibres = Potential(float2(2 * fine.x + fine.y, 6 * fine.y) + 1.6 * warp, 6 * fineSpan).g;
    stream = lerp(stream, fibres, .33);
    float drift = (mask.b * .86 + mask.g * .74) *
        (.28 + .96 * smoothstep(.21, .83, stream)) * (.56 + .82 * gust);

    // Two quadrature slabs *along Z*. The near turbulent veil and the
    // wider action volume end in front of the composed world geometry.
    // Each samples its own slice of the same advected station-space field;
    // no XY ray from screen centre, guessed sprite depth or camera parallax.
    // The sky shader owns only the additional, distant background column.
    float farSheet = Potential(coarse + float2(37, 91), coarseSpan).r;
    float storm = saturate(.72 * SnowSettings.x + .68 * SnowSettings.y) * saturate((windLen - 4) / 14);
    float curtain = smoothstep(.16, .86, front.r * .6 + eddy.b * .4);
    float nearDensity = (.68 + .64 * eddy.b) * (1 + .68 * storm * (curtain - .5));
    float actionDensity = .72 + .56 * farSheet;
    float column = max(0, LayerOptics.x) * (.76 + .48 * gust) *
        (LayerOptics.y * nearDensity + LayerOptics.z * actionDensity);
    float ground = drift * (.32 + .39 * front.g);
    float depth = min(8, exposure * (column + ground + .055 * Crystals.x));
    float transmittance = exp(-depth);
    float alpha = 1 - transmittance;
    [branch] if (MaterialPass > .5) return float4(0, 0, 0, alpha);

    // Visibility-filtered linear power only steers the phase and hue of
    // existing scatter. Never add LocalTarget on top of resolved incident
    // light, or let a lamp change transmittance through otherwise clear air.
    float mu = .42 * LayerOptics.w;
    float phase = .6636 / pow(max(.24, 1.3364 - 1.16 * mu), 1.5);
    float3 cloud = FogColor.rgb * (.79 + .10 * front.g + (.08 + .11 * SnowSettings.z) * phase);
    float3 albedo = lerp(cloud, ParticleTint.rgb, .36 * ground / max(.0001, column + ground));
    float peak = max(local.r, max(local.g, local.b));
    float3 hue = local.rgb / max(.0001, peak);
    // Local alpha is directed light energy, not its 3-D direction.
    // No outward/inward screen taps or artificial screen-centred phase.
    float direct = local.a / (1 + local.a);
    float scatter = saturate((.29 * peak / (1 + peak) + .65 * direct) * SnowSettings.w);
    float3 field = incident.rgb * LightScreen.z;
    float3 radiance = lerp(field, hue * max(field.r, max(field.g, field.b)), scatter);

    float glint = pow(saturate(sin(WeatherCycle.x * 91 + eddy.a * 27)), 20);
    glint *= Crystals.x * smoothstep(.94, 1, eddy.r) * (.35 * Crystals.w + direct);
    albedo = lerp(albedo, ParticleTint.rgb, saturate(.52 * scatter + glint));
    // Premultiplied over. Nothing can bypass the open-air path or the
    // subsequent native LOS. The corresponding bloom mask is black above.
    return float4(saturate(albedo * radiance) * alpha, alpha);
}

technique ColumnOver {
    pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE PS(); }
}
technique ApertureFlakes {
    pass P0 { VertexShader = compile VS_PROFILE FlakeVS(); PixelShader = compile PS_PROFILE FlakePS(); }
}
