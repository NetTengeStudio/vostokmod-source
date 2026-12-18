#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

// =============================================================================
// Vostok Arctic Atmosphere — 3-Plane Depth-Sliced Radiative Transfer Pipeline
//   Slice 1 (FarColumnOver + PreLightFlakes L1): Far facades / masts / horizon
//           attenuation behind actors, vehicles, and front trusses.
//   Slice 2 (MidSpindrift + PreLightFlakes L0/L2/L4-6): Wind-aligned ground
//           saltation streams & mid snow behind front trusses, pre-LightMap.
//   Slice 3 (ColumnOver + ApertureFlakes L3): Thin foreground volumetric air,
//           warm-window chroma preservation + local Mie scatter, structured
//           moving headlight suspension beams (K-4310), and near hero flakes.
// =============================================================================

float4x4 MatrixTransform;
float4 FogColor;        // Near foreground scatter tint (rgb)
float4 FarAlbedo;       // Far pre-light atmospheric albedo (rgb)
float4 DriftAlbedo;     // Mid pre-light ground spindrift albedo (rgb)
float4 FarOptics;       // x=farExt, y=farMaxAlpha, z=farCurtains, w=farAerialLift
float4 MidOptics;       // x=driftGain, y=fineSuspension, z=midStreamers, w=canopyInflow
float4 NearOptics;      // x=nearExt, y=nearMaxAlpha, z=beamDensity, w=beamCap
float4 PaletteControl;  // x=warmWindowPreserve, y=nightFactor, z=stormIntensity, w=twilightFactor
float4 LayerOptics;     // x=extinction, y=frontSlabM, z=actionSlabM, w=sunViewCosine
float4 WindSettings;    // xy=wind m/s, z=gustiness, w=pixelMetres
float4 CameraSettings;  // xy=screenOffset, z=coarseHz, w=fineHz
float4 CameraBasis, MaskBounds, GustBounds;
float4 ZoneWindow, FieldExtent, FlakeProfile, MinimumPixels;
float4 SnowSettings;    // x=snowfall, y=drifting, z=clearSky, w=haloBloom
float4 Crystals;        // x=diamondDust, yz=sunDir, w=sunVisibility
float4 WeatherPhase;    // xy=coarsePhase, zw=finePhase
float2 WeatherCycle;    // x=phaseRad, y=unused
float MaterialPass;     // >0.5 => bloom exclusion mask pass
float4 ParticleTint;    // rgb=flake tint, w=hasLocalAirSource
float4 DebrisPhase;
float4 LightScreen;     // xy=screenScale, z=lightMapGain(2), w=hasResolvedSkyLight

texture Texture;
texture GustTexture;
texture FlakeAtlas;
texture SceneLighting;
texture AirSource;
texture WindTile;

sampler TextureSampler : register(s0) = sampler_state {
    Texture = <Texture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE;
    AddressU = CLAMP; AddressV = CLAMP;
};
sampler GustSampler : register(s1) = sampler_state {
    Texture = <GustTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE;
    AddressU = CLAMP; AddressV = CLAMP;
};
sampler SceneSampler : register(s2) = sampler_state {
    Texture = <SceneLighting>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE;
    AddressU = CLAMP; AddressV = CLAMP;
};
sampler FlakeSampler : register(s3) = sampler_state {
    Texture = <FlakeAtlas>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE;
    AddressU = CLAMP; AddressV = CLAMP;
};
sampler AirSampler : register(s4) = sampler_state {
    Texture = <AirSource>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE;
    AddressU = CLAMP; AddressV = CLAMP;
};
sampler WindSampler : register(s5) = sampler_state {
    Texture = <WindTile>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE;
    AddressU = WRAP; AddressV = WRAP;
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

float2 MapUV(float2 p, float4 bounds, float2 active, float halfTexel) {
    return clamp((p - bounds.xy) * bounds.zw, halfTexel, active - halfTexel);
}

float ReceiverAir(float2 uv, float filtered) {
    float pitch = 2.0 * FlakeProfile.z;
    float2 centre = (floor(uv / pitch) + 0.5) * pitch;
    return min(filtered, tex2Dlod(TextureSampler, float4(centre, 0, 0)).r);
}

// Smooth C2 quintic tile lookup with footprint anti-aliasing (no shimmering at zoom out).
float4 Potential(float2 p, float footprint) {
    float keep = 1.0 - smoothstep(0.30, 1.25, footprint);
    float2 f = frac(p);
    float2 s = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    return lerp(0.5, tex2D(WindSampler, (floor(p) + s + 0.5) * (1.0 / 256.0)), keep);
}

// Decode two-tier shelter space from ResolvedLight.a + WeatherViewField open-door airflow:
//   outside  : 0 inside sealed warm rooms/walls/bedrock, 1 under exterior canopies & open spans
//   skyOpen  : 0 inside rooms & deep under solid canopy roofs, 1 in open-sky spans
//   doorLeak : local airflow plume entering an opened exterior doorway (from WeatherViewField mask.r)
void DecodeShelter(float2 screenUV, float2 maskUV, float maskR, float maskFeather,
                   out float outside, out float skyOpen, out float doorLeak, out float4 incident) {
    incident = tex2D(SceneSampler, screenUV);
    float fieldAir = ReceiverAir(maskUV, maskR) * maskFeather;
    if (LightScreen.w > 0.5) {
        float a = saturate(incident.a);
        // skylight.fx encodes: 0 = room/wall/bedrock, 0.28..0.55 = canopy, 0.55..1.0 = open sky
        float outsideSdf = smoothstep(0.03, 0.22, a);
        float skySdf = smoothstep(0.29, 0.90, a);
        // Open exterior doorway admits a bounded, smoothly decaying draft into the threshold.
        doorLeak = (1.0 - outsideSdf) * smoothstep(0.08, 0.45, fieldAir);
        outside = max(outsideSdf, doorLeak * 0.72);
        skyOpen = max(skySdf, doorLeak * 0.35);
    } else {
        outside = smoothstep(0.04, 0.26, fieldAir);
        skyOpen = smoothstep(0.18, 0.75, fieldAir);
        doorLeak = 0.0;
    }
}

void WindBasis(out float2 along, out float2 perp, out float speed) {
    speed = length(WindSettings.xy);
    along = speed > 0.05 ? (WindSettings.xy / speed) : float2(1.0, 0.0);
    perp = float2(-along.y, along.x);
}

float MaskWeight(float2 p, out float2 maskUV) {
    float2 rawMaskUv = (p - MaskBounds.xy) * MaskBounds.zw;
    float2 normMask = rawMaskUv / max(FieldExtent.xy, float2(1e-4, 1e-4));
    maskUV = MapUV(p, MaskBounds, FieldExtent.xy, FlakeProfile.z);
    return smoothstep(0.0, 0.06, normMask.x) * smoothstep(0.0, 0.06, 1.0 - normMask.x) *
           smoothstep(0.0, 0.06, normMask.y) * smoothstep(0.0, 0.06, 1.0 - normMask.y);
}

// =============================================================================
// SLICE 1: FAR BACKDROP ATMOSPHERE (Pre-Light, Behind Actors / K-4310 / Trusses)
// Optically smooth Beer-Lambert distance extinction (zero scrolling noise sheets!).
// =============================================================================
float4 FarPS(Output input) : COLOR0 {
    if (FarOptics.x <= 1e-5) return float4(0, 0, 0, 0);
    float2 p = CameraBasis.xy * (input.Uv.x - 0.5) + CameraBasis.zw * (input.Uv.y - 0.5);
    float2 screenUV = CameraSettings.xy + input.Uv * LightScreen.xy;
    float2 maskUV;
    float maskFeather = MaskWeight(p, maskUV);
    float4 mask = tex2D(TextureSampler, maskUV);

    float outside, skyOpen, doorLeak;
    float4 incident;
    DecodeShelter(screenUV, maskUV, mask.r, maskFeather, outside, skyOpen, doorLeak, incident);
    // Keep interior warm room walls 100% crisp; exterior canopies get a subtle reduced far veil.
    float farGate = lerp(outside * 0.42, outside, skyOpen);
    if (farGate <= 0.002) return float4(0, 0, 0, 0);

    float tauFar = min(FarOptics.y, FarOptics.x * farGate);
    float alpha = saturate(1.0 - exp(-tauFar));
    if (alpha <= 0.001) return float4(0, 0, 0, 0);

    // Clean pre-light atmospheric albedo (shaded once by LightMap * 2); wind is owned by real particles.
    return float4(FarAlbedo.rgb * alpha, alpha);
}

// =============================================================================
// SLICE 2: MID-PLANE PHYSICAL GROUND SPINDRIFT HAZE
// Pre-Light, in front of ground snow / actors / K-4310 wheels, BEHIND front trusses!
// Strictly smooth physical saltation density (mask.b/g) — ZERO scrolling wavy bands!
// =============================================================================
float4 MidPS(Output input) : COLOR0 {
    float2 p = CameraBasis.xy * (input.Uv.x - 0.5) + CameraBasis.zw * (input.Uv.y - 0.5);
    float2 screenUV = CameraSettings.xy + input.Uv * LightScreen.xy;
    float2 maskUV;
    float maskFeather = MaskWeight(p, maskUV);
    float4 mask = tex2D(TextureSampler, maskUV);
    float groundMask = maskFeather * (mask.b * MidOptics.x * 0.52 + mask.g * MidOptics.y * 0.28);
    if (groundMask <= 0.002) return float4(0, 0, 0, 0);

    float outside, skyOpen, doorLeak;
    float4 incident;
    DecodeShelter(screenUV, maskUV, mask.r, maskFeather, outside, skyOpen, doorLeak, incident);
    if (outside <= 0.002) return float4(0, 0, 0, 0);

    float gust = lerp(0.5, tex2D(GustSampler, MapUV(p, GustBounds, FieldExtent.zw, FlakeProfile.w)).r, maskFeather);
    float canopyDriftGate = outside * lerp(MidOptics.w + 0.30, 1.0, skyOpen);
    float tauMid = min(0.55, groundMask * canopyDriftGate * (0.72 + 0.42 * gust));
    float alpha = saturate(1.0 - exp(-tauMid));
    if (alpha <= 0.002) return float4(0, 0, 0, 0);

    return float4(DriftAlbedo.rgb * alpha, alpha);
}

// =============================================================================
// SLICE 3: FOREGROUND VOLUMETRIC AIR, WARM WINDOW SCATTER & HEADLIGHT BEAMS
// Post-Light, in front of front trusses & stairs, BEFORE native LOS.
// Optically smooth Beer-Lambert volume (zero scrolling noise sheets!); real wind is
// conveyed exclusively by physical snow particles.
// =============================================================================
float4 PS(Output input) : COLOR0 {
    float2 p = CameraBasis.xy * (input.Uv.x - 0.5) + CameraBasis.zw * (input.Uv.y - 0.5);
    float resolved = LightScreen.w;
    float2 screenUV = CameraSettings.xy + input.Uv * LightScreen.xy;
    float2 maskUV;
    float maskFeather = MaskWeight(p, maskUV);
    float4 mask = tex2D(TextureSampler, maskUV);
    float gust = lerp(0.5, tex2D(GustSampler, MapUV(p, GustBounds, FieldExtent.zw, FlakeProfile.w)).r, maskFeather);

    float outside, skyOpen, doorLeak;
    float4 incident;
    DecodeShelter(screenUV, maskUV, mask.r, maskFeather, outside, skyOpen, doorLeak, incident);
    if (outside <= 0.002) return float4(0, 0, 0, 0);

    float4 local = min(65504.0, tex2D(AirSampler, screenUV)) * (resolved * ParticleTint.w);

    // 1. Exact optically smooth Beer-Lambert foreground Z slab (disjoint from FarPS; strictly 0 in empty clear air!)
    float nearGate = outside * lerp(MidOptics.w * 0.35, 1.0, skyOpen);
    float storm = PaletteControl.z;

    // 2. Analyze incident scene light to protect warm windows & prevent double-counting local emitters
    float3 rawField = max(0.0, incident.rgb * LightScreen.z);
    float fieldLuma = dot(rawField, float3(0.2126, 0.7152, 0.0722));
    // Warm chromaticity detector (orange/amber incandescent windows & lamps vs cold arctic blue)
    float warmth = saturate((rawField.r - rawField.b) * 2.4) * smoothstep(0.14, 0.55, fieldLuma);
    float warmPreserve = warmth * PaletteControl.x;
    float tauNear = min(NearOptics.y, NearOptics.x * nearGate * (0.90 + 0.18 * gust) * (1.0 - 0.60 * warmPreserve));
    float alpha = saturate(1.0 - exp(-tauNear));

    // Bloom mask pass: exclude only cold foreground veil (never blank out warm windows or headlight beams!)
    if (MaterialPass > 0.5) return float4(0, 0, 0, alpha);

    // Dual-lobe Henyey-Greenstein solar phase on foreground veil
    float mu = 0.42 * LayerOptics.w;
    float hg = 0.6636 / pow(max(0.24, 1.3364 - 1.16 * mu), 1.5);
    float3 veilColor = FogColor.rgb * (0.93 + (0.04 + 0.08 * SnowSettings.z) * hg);

    // Exact orthogonal decomposition of skylight.fx ResolveIncrement (R^2 = N^2 + Q)
    // in the SAME LightMap*LightScreen.z amplitude scale:
    //   E_total = R * LightScreen.z   (total irradiance lighting the scene in 07b)
    //   E_amb   = N * LightScreen.z   (sky + ambient irradiance, 100% preserved)
    //   E_local = (R - N) * LightScreen.z (exact local emitter/headlight amplitude,
    //             so E_amb + E_local == E_total with zero double-counting and zero light loss)
    float3 resAmp = max(0.0, incident.rgb);
    float3 ambAmp = sqrt(max(0.0, resAmp * resAmp - max(0.0, local.rgb)));
    float3 ambientField = ambAmp * LightScreen.z;
    float3 localAmp = max(0.0, resAmp - ambAmp) * LightScreen.z;
    // Linear-below-knee luminance response (no dark-smoke crush in daytime blizzards, no whiteout clip).
    float ambPeak = max(ambientField.r, max(ambientField.g, ambientField.b));
    float3 softField = ambPeak > 0.86
        ? ambientField * ((0.86 + 0.14 * (1.0 - exp(-(ambPeak - 0.86) / 0.14))) / ambPeak)
        : ambientField;
    float3 veilLit = veilColor * softField * alpha;

    // 3. Local warm Mie halo around warm windows & exterior lamps in blowing snow (strictly 0 in empty air!)
    float3 warmTint = rawField / max(0.001, max(rawField.r, max(rawField.g, rawField.b)));
    float warmAir = outside * saturate(SnowSettings.x + SnowSettings.y + storm) * (0.75 + 0.25 * gust);
    float3 warmScatter = warmTint * (warmPreserve * fieldLuma * warmAir * 0.16 * SnowSettings.w);
    warmScatter = warmScatter / (1.0 + 2.5 * warmScatter);

    // 4. Single-Owner Clean Volumetric Headlight / Lamp Scatter (Beer-Lambert energy-balanced):
    //    Uses the same amplitude scale (localAmp = E_total - E_amb) and foreground opacity (alpha)
    //    as scene attenuation (1 - alpha). Strictly 0 in clear air (NearOptics.z == 0 or alpha == 0)!
    float directness = local.a / (1.0 + local.a);
    float beamGate = step(1e-4, NearOptics.z) * saturate(NearOptics.z / 0.18);
    float localPowerPeak = max(local.r, max(local.g, local.b));
    float3 localHue = localPowerPeak > 1e-4 ? (local.rgb / localPowerPeak) : float3(1.0, 1.0, 1.0);
    float localAmpPeak = max(localAmp.r, max(localAmp.g, localAmp.b));
    float3 beamIrrad = lerp(localAmp, localHue * localAmpPeak, 0.35 * directness);
    float3 rawBeam = veilColor * beamIrrad * (alpha * beamGate * (1.08 + 0.26 * directness));
    float beamPeak = max(rawBeam.r, max(rawBeam.g, rawBeam.b));
    float beamCap = max(0.38, NearOptics.w * 2.5);
    float3 beamScatter = beamPeak > 1e-4
        ? rawBeam * (beamCap * (1.0 - exp(-beamPeak / beamCap)) / beamPeak)
        : float3(0, 0, 0);

    float3 outRgb = saturate(veilLit + beamScatter + warmScatter * (1.0 - 0.25 * alpha));
    return float4(outRgb, alpha);
}

// =============================================================================
// SNOWFLAKE / DRIFT GRAIN VERTEX SHADER (Shared across Far, Mid, Near strata)
// =============================================================================
struct Grain {
    float4 Motion : POSITION0; // centre.xy, projected shutter vector.zw
    float Diameter : TEXCOORD0;
    float4 Sample : COLOR0;    // corner, variant, stratum, coverage
};
struct Projected {
    float4 Position : SV_POSITION;
    float4 Color : COLOR0;
    float2 Uv : TEXCOORD0;
    float4 Field : TEXCOORD1;
    float4 Strata : TEXCOORD2; // x=isNearHero, y=isFar, z=isGroundDriftOrWake, w=unused
};

Projected FlakeVS(Grain input) {
    Projected output;
    float3 id = floor(input.Sample.rgb * 255.0 + 0.5);
    float2 corner = float2(frac(0.5 * id.x) * 2.0, floor(0.5 * id.x));
    // Layer 0 = mid action snow, Layer 1 = far blizzard snow, Layer 2 = ground drift, Layer 3 = near hero flakes
    float4 layers = 1.0 - step(0.5, abs(id.z - float4(0, 1, 2, 3)));
    float wake = step(3.5, id.z);
    float debris = step(4.5, id.z);
    float dust = step(5.5, id.z);
    float pixel = WindSettings.w;

    float maxPx = 4.0 * layers.x + 2.4 * layers.y + 3.0 * layers.z + 6.8 * layers.w + 6.8 * wake;
    float diameter = clamp(input.Diameter,
        pixel * (dot(layers, MinimumPixels) + 1.85 * wake),
        pixel * max(2.4, maxPx));
    float coverage = saturate(input.Diameter / max(0.000001, diameter));
    float opacity = pow(max(0.36 - 0.10 * layers.y, coverage), 0.36 + 0.20 * layers.y);

    float2 origin = input.Motion.xy + input.Motion.zw * (debris * DebrisPhase.x);
    float curved = debris * step(1e-10, dot(input.Motion.zw, input.Motion.zw));
    origin.y += curved * DebrisPhase.y * lerp(1.0, DebrisPhase.w, dust);
    float2 shutter = input.Motion.zw * lerp(1.0, DebrisPhase.z, debris);
    float speed = length(shutter);
    float2 axis = speed > 0.00001 ? shutter / max(0.00001, speed) : float2(1, 0);

    // Crisp velocity streak proportional to wind speed; ground drift streaks slightly longer along wind
    float windStreak = 0.90 * smoothstep(0.022, 0.16, speed);
    float aspect = min(FlakeProfile.y, 1.35) + windStreak * (0.72 * layers.x + 0.95 * layers.y + 0.38 * layers.w)
                 + 1.05 * layers.z + 2.25 * wake;
    float stretch = min(speed * (1.40 + 0.65 * layers.y + 0.35 * layers.z), diameter * aspect);
    float ratio = diameter / max(0.000001, diameter + stretch);
    float2 s = (corner - 0.5) * (FlakeProfile.x * (1.0 + 0.12 * layers.w));
    float2 position = origin + s.x * (diameter + stretch) * axis
        + s.y * diameter * (0.86 + 0.14 * ratio) * float2(-axis.y, axis.x);

    output.Position = mul(float4(position, 0, 1), MatrixTransform);
    output.Field = float4(position, output.Position.xy * float2(0.5, -0.5) + 0.5);
    float2 tile = float2(frac(id.y * 0.25) * 4.0, floor(id.y * 0.25));
    output.Uv = (tile * 64.0 + 0.5 + corner * 63.0) * float2(1.0 / 256.0, 1.0 / 128.0);

    float3 albedo = lerp(float3(0.96, 0.98, 1.0), ParticleTint.rgb, 0.18 + 0.24 * layers.y + 0.20 * wake);
    albedo *= 1.0 - 0.10 * layers.y - 0.04 * layers.z - 0.05 * wake;
    albedo *= 1.0 - (debris - dust) * float3(0.133, 0.096, 0.045);
    float layerAlpha = lerp(1.0, 0.78, layers.w) * lerp(1.0, 0.84, layers.y);
    output.Color = float4(albedo, saturate(input.Sample.a * opacity * layerAlpha * (0.72 + 0.28 * sqrt(ratio))));
    output.Strata = float4(layers.w, layers.y, saturate(layers.z + wake), 0.0);
    return output;
}

// =============================================================================
// PRE-LIGHT FLAKES (Slice 1 Far L1 & Slice 2 Mid L0 / Drift L2 / Wake L4-6)
// Outputs straight albedo; automatically lit by native + Vostok LightMap * 2!
// Under canopies: falling snow (L0/L1) is blocked by roofs while ground drift (L2) flows past!
// =============================================================================
float4 PreLightFlakePS(Projected input) : COLOR0 {
    float4 texel = tex2D(FlakeSampler, input.Uv);
    float2 maskUV = MapUV(input.Field.xy, MaskBounds, FieldExtent.xy, FlakeProfile.z);
    float maskR = tex2D(TextureSampler, maskUV).r;

    float outside, skyOpen, doorLeak;
    float4 incident;
    DecodeShelter(input.Field.zw, maskUV, maskR, 1.0, outside, skyOpen, doorLeak, incident);

    // Falling snow respects roof canopies (with slight wind blow-in); ground drift/wake lives everywhere outside
    float fallingGate = outside * lerp(MidOptics.w * 0.35, 1.0, skyOpen);
    float gate = lerp(fallingGate, outside, input.Strata.z);

    float sharpCore = smoothstep(0.06, 0.88, texel.a);
    // In clear twilight air (no active snowfall/drift), suppress dark pre-light flecks silhouetted against bright sunset sky.
    float clearTwilightSuppress = (1.0 - smoothstep(0.01, 0.08, SnowSettings.x + SnowSettings.y)) * PaletteControl.w;
    float alpha = saturate(sharpCore * input.Color.a * gate * (1.0 - 0.92 * clearTwilightSuppress));
    if (MaterialPass > 0.5) return float4(0, 0, 0, alpha);

    // Slight cool atmospheric fade on far Layer 1 snowflakes so they blend into FarColumnOver depth
    float3 albedo = lerp(input.Color.rgb, FarAlbedo.rgb, input.Strata.y * (0.20 + 0.35 * PaletteControl.z));
    return float4(saturate(texel.rgb * albedo), alpha);
}

// =============================================================================
// POST-LIGHT HERO FLAKES (Slice 3 Foreground L3, In Front of Front Trusses)
// Lit by SceneLighting + warm Mie forward-scattering from K-4310 headlights & windows.
// =============================================================================
float4 FlakePS(Projected input) : COLOR0 {
    float4 texel = tex2D(FlakeSampler, input.Uv);
    float2 maskUV = MapUV(input.Field.xy, MaskBounds, FieldExtent.xy, FlakeProfile.z);
    float maskR = tex2D(TextureSampler, maskUV).r;

    float outside, skyOpen, doorLeak;
    float4 incident;
    DecodeShelter(input.Field.zw, maskUV, maskR, 1.0, outside, skyOpen, doorLeak, incident);

    float fallingGate = outside * lerp(MidOptics.w * 0.30, 1.0, skyOpen);
    float gate = lerp(fallingGate, outside, input.Strata.z);

    float sharpCore = smoothstep(0.06, 0.88, texel.a);
    float alpha = saturate(sharpCore * input.Color.a * gate);
    if (MaterialPass > 0.5) return float4(0, 0, 0, alpha);

    // True scene irradiance (LightMap * 2x) + warm twilight backlit sparkle + local Mie flare inside headlight cones!
    float3 fieldLight = max(0.0, incident.rgb * LightScreen.z);
    float4 local = min(65504.0, tex2D(AirSampler, input.Field.zw)) * (LightScreen.w * ParticleTint.w);
    float beamBoost = 1.05 + 0.65 * local.a / (1.0 + local.a);
    float3 twilightGlint = float3(0.72, 0.54, 0.46) * (PaletteControl.w * gate * 0.65);
    float3 crystalLight = max(fieldLight * 1.04, twilightGlint) + float3(0.018, 0.024, 0.036) * gate * (1.0 - 0.65 * PaletteControl.y)
                        + local.rgb * beamBoost;

    // Hue-preserving soft-knee ceiling (never clips snowflakes to harsh 255,255,255 blocks)
    float peak = max(crystalLight.r, max(crystalLight.g, crystalLight.b));
    float3 lit = peak > 0.78
        ? crystalLight * ((0.78 + 0.16 * (1.0 - exp(-(peak - 0.78) * 2.4))) / peak)
        : crystalLight;
    float3 color = saturate(texel.rgb * input.Color.rgb * lit);
    return float4(color, alpha);
}

technique FarColumnOver {
    pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE FarPS(); }
}
technique MidSpindrift {
    pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE MidPS(); }
}
technique ColumnOver {
    pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE PS(); }
}
technique PreLightFlakes {
    pass P0 { VertexShader = compile VS_PROFILE FlakeVS(); PixelShader = compile PS_PROFILE PreLightFlakePS(); }
}
technique ApertureFlakes {
    pass P0 { VertexShader = compile VS_PROFILE FlakeVS(); PixelShader = compile PS_PROFILE FlakePS(); }
}
