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
float4 SnowSettings;
float4 Crystals;
float2 BackdropMean;
float4 ParticleGrid, ParticleShape, ParticleMotion, ParticleLayer, ParticleProjection, ParticleViewport;
float4 WeatherPhase;
float2 WeatherCycle;
float MaterialPass;
float4 ParticleTint;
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
float3 incidentAt(float2 uv) {
    return tex2D(SceneSampler, uv).rgb * LightScreen.z;
}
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
sampler FlakeSampler = sampler_state {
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
float hash21(float2 p) {

    float3 q = frac(float3(p.x, p.y, p.x) * 0.1031);
    q += dot(q, q.yzx + 33.33);
    return frac((q.x + q.y) * q.z);
}
float noise(float2 p) {
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(hash21(i), hash21(i + float2(1, 0)), u.x), lerp(hash21(i + float2(0, 1)), hash21(i + float2(1, 1)), u.x), u.y);
}
float2 MaskUV(float2 world) {
    float2 uv = (world - MaskBounds.xy) / MaskBounds.zw;
    return float2(uv.x, 1 - uv.y);
}

float MaskEdge(float2 uv) {
    float2 edge = min(uv, 1 - uv);
    return smoothstep(0, .042, min(edge.x, edge.y));
}

float3 SampleAir(float2 world) {
    float2 uv = MaskUV(world);
    return lerp(float3(1, 0, 0), tex2D(TextureSampler, uv).rgb, MaskEdge(uv));
}

struct ParticleInput { float4 Position : POSITION0; float2 Corner : TEXCOORD0; };
struct ParticleOutput {
    float4 Position : SV_POSITION;
    float4 Shape : TEXCOORD0;
    float4 Mask : TEXCOORD1;
    float Alpha : TEXCOORD2;
    float ShapeSeed : TEXCOORD3;
    float2 LightUv : TEXCOORD4;
};

ParticleOutput ParticleVS(ParticleInput input) {
    ParticleOutput output;
    float ordinal = input.Position.x + ParticleGrid.w;
    float row = floor(ordinal / ParticleGrid.z);
    float2 index = float2(ordinal - row * ParticleGrid.z, row);
    float2 id = ParticleGrid.xy + index;
    id -= floor(id / 8192) * 8192;
    float seed = ParticleLayer.w, cell = ParticleLayer.z;
    float h = hash21(id + seed * 17.31);
    float band = noise(float2(id.x * cell * .085, id.y * cell * .27) + float2(seed * 4.7, seed * 1.7));
    float occupancy = saturate(ParticleMotion.w * lerp(.36, 1.28, smoothstep(.16, .86, band)));
    [branch] if (h > occupancy) {
        output.Position = float4(2, 2, 0, 1);
        output.Shape = 0;
        output.Mask = 0;
        output.Alpha = 0;
        output.ShapeSeed = 0;
        output.LightUv = 0;
        return output;
    }
    float2 offset = float2(hash21(id + 3.7 + seed), hash21(id + 8.1 + seed));
    float phase = h * 31.4159265;
    float cycle = WeatherCycle.x;
    float2 eddy = float2(sin(cycle * floor(14 + 24 * h) + phase), cos(cycle * floor(13 + 19 * h) + phase * 1.45));
    float2 centre = (index + offset) * cell + ParticleLayer.xy + eddy * cell * .26;
    float sizeRnd = hash21(id + 5.5 + seed);
    float radius = ParticleShape.y * (.38 + 1.50 * sizeRnd * sizeRnd);
    float drawn = min(cell * .22, clamp(radius, ParticleShape.z, ParticleShape.z * 1.72));
    float slip = hash21(id + seed * 39.9);
    float halfLength = min(ParticleMotion.z * (.28 + .72 * slip * slip), drawn * (.16 + .26 * sizeRnd));
    float2 local = input.Corner * float2(halfLength + drawn, drawn);
    float jitterAng = (hash21(id + 13.9 + seed) - .5) * .32 + sin(cycle * 9 + phase) * .10;
    float ca = cos(jitterAng), sa = sin(jitterAng);
    float2 baseDir = ParticleMotion.xy;
    float2 dir = float2(baseDir.x * ca - baseDir.y * sa, baseDir.x * sa + baseDir.y * ca);
    float2 p = (centre + dir * local.x + float2(dir.y, -dir.x) * local.y) * ParticleShape.x;
    float2 clipAt = float2(dot(ParticleProjection.xy, p), dot(ParticleProjection.zw, p));
    output.Position = float4(clipAt * ParticleViewport.zw + ParticleViewport.xy, 0, 1);

    float2 worldPos = p + CameraSettings.xy;
    float2 gustUV = GustBounds.z > .001 ? (worldPos - GustBounds.xy) / GustBounds.zw : float2(.5, .5);
    float2 maskUv = MaskBounds.z > .001 ? MaskUV(worldPos) : float2(-1, -1);
    output.Mask = float4(maskUv, gustUV.x, 1 - gustUV.y);
    output.Shape = float4(local, drawn, halfLength);
    float sizeAtten = pow(saturate(radius / max(drawn, .0001)), .35);
    float streakAtten = 1.0 / (1.0 + .26 * halfLength / max(drawn, .0001));
    output.Alpha = saturate(sizeAtten * streakAtten * ParticleShape.w * (.52 + .48 * sizeRnd));
    output.ShapeSeed = slip;
    output.LightUv = output.Position.xy * float2(.5, -.5) + .5;
    return output;
}

float4 ParticlePS(ParticleOutput input) : COLOR0 {
    float radius = max(input.Shape.z, .0001), streak = input.Shape.w;
    float2 grain = float2(sign(input.Shape.x) * max(0, abs(input.Shape.x) - streak), input.Shape.y) / radius;
    grain.y -= grain.x * (input.ShapeSeed - .5) * .45;
    float body = max(abs(grain.y * .96), abs(grain.x) * .73 + abs(grain.y) * .48);
    float side = max(abs(grain.x + .39) * 1.25, abs(grain.y - (input.ShapeSeed - .42) * .72) * 1.55);
    float core = 1 - smoothstep(.29, .96, min(body, .27 + side));
    // True shutter-exposure motion blur along [-streak, +streak] capsule (no round comet/tadpole heads!)
    float flake = core * (.84 + .16 * input.ShapeSeed);
    float inside = MaskBounds.z > .001 ? MaskEdge(input.Mask.xy) : 0.0;
    float exposure = tex2D(SceneSampler, input.LightUv).a;
    float gustMod = MaskBounds.z > .001 ? lerp(1.0, .70 + .55 * tex2D(GustSampler, input.Mask.zw).r, inside) : 1.0;
    float alpha = saturate(flake * input.Alpha * gustMod * exposure);
    [branch] if (MaterialPass > .5) return float4(0, 0, 0, alpha);
    float3 pInc = incidentAt(input.LightUv);
    float pLuma = dot(pInc, float3(0.2126, 0.7152, 0.0722));
    float3 flakeInc = lerp(pLuma.xxx, pInc, .58);
    flakeInc = min(1.0, flakeInc * 1.08);
    return float4(lerp(FogColor.rgb, ParticleTint.rgb, .82 + .18 * flake) * flakeInc, alpha);
}

Output FlakeVS(Input input) {
    Output output;
    output.Position = mul(input.Position, MatrixTransform);
    output.Color = input.Color;
    output.Uv = input.Uv;
    return output;
}
float4 FlakePS(Output input) : COLOR0 {
    float4 tex = tex2D(FlakeSampler, input.Uv);
    float alpha = saturate(tex.a * input.Color.a);
    [branch] if (MaterialPass > .5) return float4(0, 0, 0, alpha);
    return float4(tex.rgb * input.Color.rgb, alpha);
}
float4 PS(Output input) : COLOR0 {
    float2 offset = CameraBasis.xy * (input.Uv.x - .5) + CameraBasis.zw * (input.Uv.y - .5);
    float2 world = offset + CameraSettings.xy;
    float hasMask = step(.001, MaskBounds.z);
    float2 maskUV = hasMask > .5 ? MaskUV(world) : float2(.5, .5);
    float4 mask = hasMask > .5 ? tex2D(TextureSampler, maskUV) : float4(1, 0, 0, 1);
    float inside = hasMask > .5 ? MaskEdge(maskUV) : 0.0;
    float4 incident = tex2D(SceneSampler, input.Uv);
    float4 local = tex2D(AirSampler, input.Uv) * step(1.5, LightScreen.z);
    float exposure = incident.a;
    float2 path = world - FogSettings.yz;
    float distance = sqrt(dot(path,path) + FogSettings.w * FogSettings.w);
    float windLen = length(WindSettings.xy);
    float2 wDir = windLen > .01 ? WindSettings.xy / max(.01, windLen) : float2(1, 0);
    float2 wPerp = float2(-wDir.y, wDir.x);
    float2 flowA = world - WeatherPhase.zw;
    float2 flowB = world - WeatherPhase.xy;
    float2 aligned = float2(dot(flowA, wDir), dot(flowA, wPerp));
    const float2 windBandScale = float2(.085, .23);
    float2 q1 = aligned * windBandScale + float2(18.3, 2.7);
    float2 q2 = float2(aligned.x * .16 + aligned.y * .12, aligned.y * .22 - aligned.x * .11) + float2(11.6, 27.8);
    float n1 = noise(q1);
    float n2 = noise(q2 + float2(n1 - .5, .5 - n1) * 1.45);
    float n3 = noise(aligned * float2(.34, .48) + float2(n2, n1) * 2.1 + float2(4.2, 13.7));
    float macro = .48 * n1 + .34 * n2 + .18 * n3;
    float2 gustUV = GustBounds.z > .001 ? (world - GustBounds.xy) / GustBounds.zw : float2(.5, .5);
    float gust = GustBounds.z > .001 ? tex2Dlod(GustSampler, float4(gustUV.x, 1 - gustUV.y, 0, 0)).r : .5;

    float driftRaw = (mask.b * .82 + mask.g * .85) * inside;
    float drift = 0;
    [branch] if (driftRaw > .001)
    {
        float2 dAligned = float2(dot(flowB, wDir), dot(flowB, wPerp));
        float2 swirl = float2(n2 - .5, n1 - .5) * 1.85 + float2(n3 - .5, .5 - n2) * .75;
        float2 wispUv = dAligned * float2(.26, .62) + swirl;
        float wispA = noise(wispUv + float2(8.6, 3.9));
        float wispB = noise(float2(wispUv.x * 1.85 + wispUv.y * .95, wispUv.y * 2.15 - wispUv.x * .65) + float2(n2 * 1.4, n3 * 1.1));
        float wispC = noise(dAligned * float2(.82, 1.45) + swirl * 1.65 + float2(21.4, 9.2));
        float fineDust = lerp(wispC, .5, smoothstep(.05, .28, WindSettings.w));
        float stream = smoothstep(.18, .88, wispA * .52 + wispB * .32 + fineDust * .16);
        drift = driftRaw * lerp(.55, 1.06, gust) * (.35 + .70 * stream);
    }
    float gustHaze = lerp(.80, 1.24, gust);
    float blizzardDrive = saturate(SnowSettings.x * 0.70 + SnowSettings.y * 0.65) * saturate((windLen - 4.0) / 14.0);
    float2 curtainUv = float2(aligned.x * 0.055 + aligned.y * 0.14, aligned.y * 0.34 - aligned.x * 0.09);
    float curtainWave = smoothstep(0.24, 0.84, noise(curtainUv + float2(n1 * 1.1, n2 * 0.85)));
    float backgroundAir = exposure * lerp(.52, 1.48, smoothstep(.14, .86, n1)) * (1.0 + blizzardDrive * (curtainWave - 0.35) * 0.42);
    // Integrate continuous wind density along the sightline. The coarse
    // snow mask supplies saltation only. Its room bits never clip the air.
    float2 ray = float2(dot(path, wDir), dot(path, wPerp)) * windBandScale;
    float billow = .5 * noise(q1 - .21 * ray) + .5 * noise(q1 - .79 * ray);
    float optical = FogSettings.x * distance * lerp(backgroundAir, exposure * (.61 + .78 * billow), .58);
    float airDepth = min(optical * gustHaze, 1.8 * exposure);
    // Keep near-field contrast in blowing snow. A distant silhouette
    // still integrates the full optical thickness along its path.
    airDepth *= lerp(.62, 1, smoothstep(1.3, 12, distance));
    float driftDepth = exposure * drift * (.25 + .42 * smoothstep(.15,.83,macro));
    float depth = airDepth + driftDepth;
    float fog = 1 - exp(-depth);
    // Use a bounded forward lobe. A point observer in a side view must
    // not project a horizon-sized cone into the sky near the camera.
    float mu = .42 * dot(path / max(12.0, distance), Crystals.yz);
    float phase = .6636 / pow(max(.24, 1.3364 - 1.16 * mu), 1.5);
    float3 cloudLight = FogColor.rgb * (.78 + .08 * macro + (.085 + SnowSettings.z * .11) * min(phase, 3.5));
    float3 groundLight = lerp(cloudLight, ParticleTint.rgb, .12 + .22 * saturate(phase * .28));
    float3 lit = lerp(cloudLight, groundLight, driftDepth / max(depth, .0001));
    float nearSnow = saturate(BackdropMean.y * exposure * .55), farSnow = saturate(BackdropMean.x * exposure * .55);
    float glints = 0;
    if (Crystals.x > 0.002) {
        float2 g = world * 9.0 - float2(WeatherPhase.z, -WeatherCycle.y);
        float2 id = floor(g);
        float2 f = frac(g) - (float2(hash21(id + 4.1), hash21(id + 9.3)) * 0.6 + 0.2);
        float h = hash21(id + 2.7);
        float flash = pow(saturate(sin(WeatherCycle.x * floor((2.0 + 5.0 * h) * 31.83098862) + h * 60.0)), 20.0);
        float spot = 1.0 - smoothstep(0.0, max(0.08, WindSettings.w * 9.0 * 1.25), length(f));
        glints = step(1.0 - Crystals.x * 0.028, h) * flash * spot * (0.35 + 0.78 * Crystals.w) * exposure;
        fog = saturate(fog + Crystals.x * 0.075 * exposure);
    }
    float farAlpha = saturate(farSnow + glints) * (1 - fog);
    float alpha = nearSnow + (farAlpha + fog) * (1 - nearSnow);
    float3 rgb = (lit * fog + lerp(lit, ParticleTint.rgb, .45) * farAlpha) * (1 - nearSnow);
    rgb += lerp(lit, ParticleTint.rgb, .6) * nearSnow;
    [branch] if (MaterialPass > .5) return float4(0, 0, 0, alpha);
    // Single scattering shares the emitter extinction and angular shadow
    // test, including in otherwise clear indoor air.
    float3 field = incident.rgb * LightScreen.z;
    float3 ambient = max(0, field - local.rgb * 1.6);
    float3 fogInc = lerp(ambient, LightScreen.w * float3(.86,.95,1.08), exposure * .18);
    float density = saturate(.11 + (SnowSettings.x * .34 + SnowSettings.y * .32 + FogSettings.x * 5) * exposure);
    float scatterGain = (.12 + .22 * density) * (.72 + .56 * macro);
    float beam = (1 - exp(-1.65 * local.a)) * scatterGain;
    float mist = dot(local.rgb, float3(.213,.715,.072)) * (.022 + density * .09);
    float scatter = saturate((beam + mist) * SnowSettings.w);
    float3 tint = local.rgb / max(.025, max(local.r,max(local.g,local.b)));
    tint = lerp(tint, float3(1,.90,.76), .22 * saturate(local.a));
    float a = alpha + scatter * (1 - alpha);
    return float4((rgb * fogInc + tint * scatter) / max(a, .0001), a);
}

technique Weather {
    pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE PS(); }
}

technique SnowBackdrop {
    pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE ParticlePS(); }
}

technique Flakes {
    pass P0 { VertexShader = compile VS_PROFILE FlakeVS(); PixelShader = compile PS_PROFILE FlakePS(); }
}
