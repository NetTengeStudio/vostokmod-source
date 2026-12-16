#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif
struct VertexShaderInput
{
    float4 Position : POSITION0;
    float2 TexCoords : TEXCOORD0;
};

struct VertexShaderOutput
{
    float4 Position : SV_POSITION;
    float2 TexCoords : TEXCOORD0;
};

float4x4 MatrixTransform;
float2 opticCenter = float2(.5, .5);

VertexShaderOutput mainVS(in VertexShaderInput input)
{
    VertexShaderOutput output = (VertexShaderOutput)0;
    output.Position = mul(input.Position, MatrixTransform);
    output.TexCoords = input.TexCoords;
    return output;
}

#if OPENGL
texture xTexture;
texture xHeatTexture;
sampler TextureSampler : register(s0) = sampler_state
{
    Texture = <xTexture>;
    MagFilter = LINEAR;
    MinFilter = LINEAR;
    MipFilter = LINEAR;
    AddressU = CLAMP;
    AddressV = CLAMP;
};
sampler HeatSampler : register(s1) = sampler_state
{
    Texture = <xHeatTexture>;
    MagFilter = LINEAR;
    MinFilter = LINEAR;
    MipFilter = LINEAR;
    AddressU = CLAMP;
    AddressV = CLAMP;
};
#define SAMPLE_SCENE(uv) tex2D(TextureSampler, uv)
#define SAMPLE_HEAT(uv) tex2D(HeatSampler, uv)
#else
Texture2D xTexture : register(t0);
Texture2D xHeatTexture : register(t1);
sampler TextureSampler : register(s0) = sampler_state
{
    Texture = <xTexture>;
    MagFilter = LINEAR;
    MinFilter = LINEAR;
    MipFilter = LINEAR;
    AddressU = CLAMP;
    AddressV = CLAMP;
};
sampler HeatSampler : register(s1) = sampler_state
{
    Texture = <xHeatTexture>;
    MagFilter = LINEAR;
    MinFilter = LINEAR;
    MipFilter = LINEAR;
    AddressU = CLAMP;
    AddressV = CLAMP;
};
#define SAMPLE_SCENE(uv) xTexture.Sample(TextureSampler, uv)
#define SAMPLE_HEAT(uv) xHeatTexture.Sample(HeatSampler, uv)
#endif

float time;
float viewMode;
float thermalMode;
float aspectRatio;
float opticStrength;
float2 thermalExposure;
float2 sensorTexel;
float sensorQuality = 1;
float digitalZoom = 1;
float rotorSensor = 0;

float3 ThermalPalette(float luminance)
{
    float3 cold = float3(0.012, 0.018, 0.060);
    float3 low = float3(0.080, 0.020, 0.220);
    float3 mid = float3(0.680, 0.035, 0.025);
    float3 hot = float3(1.000, 0.380, 0.045);
    float3 peak = float3(1.000, 0.930, 0.680);
    float3 value = lerp(cold, low, saturate(luminance * 2.2));
    value = lerp(value, mid, saturate((luminance - 0.22) * 2.1));
    value = lerp(value, hot, saturate((luminance - 0.48) * 2.0));
    return lerp(value, peak, saturate((luminance - 0.78) * 4.0));
}

float RoundedBox(float2 position, float2 halfSize, float radius)
{
    float2 q = abs(position) - halfSize + radius;
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - radius;
}

float4 mainPS(VertexShaderOutput input) : COLOR0
{
    float2 uv = input.TexCoords;
    float2 centered = uv - opticCenter;
    float2 optical = float2(centered.x * aspectRatio, centered.y);
    float radius = length(optical);
    float normRadius = length(centered);

    float isDriver = 1.0 - step(0.5, viewMode);
    float isCommander = step(1.5, viewMode);

    float driverDistance = RoundedBox(centered - float2(0.0, -0.075), float2(0.42, 0.12), 0.025);
    float driverView = 1.0 - smoothstep(0.0, 0.004, driverDistance);
    float gunnerView = 1.0 - smoothstep(0.445, 0.460, radius);
    float commanderDistance = RoundedBox(centered, float2(0.478, 0.468), 0.065);
    float commanderView = 1.0 - smoothstep(0.002, 0.024, commanderDistance);
    float mask = lerp(gunnerView, driverView, isDriver);
    mask = lerp(mask, commanderView, max(isCommander, rotorSensor));

    float r2 = dot(centered, centered);
    float bodycamWarp = 0.945 + r2 * 0.165 + r2 * r2 * 0.085;
    float opticWarp = 1.0 + r2 * (isDriver > 0.5 ? 0.015 : 0.025);
    float warp = lerp(1.0, lerp(opticWarp, bodycamWarp, isCommander), opticStrength);
    warp = lerp(warp, 1.0, rotorSensor);
    float2 sampleUv = opticCenter + centered * warp / max(1.0, digitalZoom);
    float quality = saturate(sensorQuality);
    float2 detectorStep = max(sensorTexel, float2(0.00001, 0.00001)) * (1.0 + (1.0 - quality) * 3.0);
    float2 sensorUv = (floor(sampleUv / detectorStep) + 0.5) * detectorStep;
    sampleUv = lerp(sampleUv, sensorUv, saturate(rotorSensor + 1.0 - quality));

    float aberration = isCommander > 0.5
        ? (0.0014 + 0.0038 * r2)
        : (isDriver > 0.5 ? 0.00045 : 0.00085) * radius;
    float2 chromaDir = normalize(centered + float2(0.0001, 0.0001)) * aberration * (1.0 - step(0.5, thermalMode));
    chromaDir *= opticStrength * (1.0 - rotorSensor);
    float3 color;
    color.r = SAMPLE_SCENE(sampleUv + chromaDir).r;
    color.g = SAMPLE_SCENE(sampleUv).g;
    color.b = SAMPLE_SCENE(sampleUv - chromaDir).b;
    float luminance = dot(color, float3(0.299, 0.587, 0.114));

    float3 driverColor = lerp(color, float3(luminance, luminance, luminance), 0.18);
    driverColor *= float3(0.95, 0.98, 0.93);

    float3 bodycamColor = lerp(color, float3(luminance, luminance, luminance), 0.38);
    bodycamColor = pow(saturate(bodycamColor * 1.12), 0.92);
    bodycamColor *= float3(0.90, 0.96, 0.88);
    float highlightClip = smoothstep(0.75, 1.0, luminance);
    bodycamColor = lerp(bodycamColor, float3(0.96, 0.99, 0.94), highlightClip * 0.28);

    float3 gunnerDayColor = lerp(color, float3(luminance, luminance, luminance), 0.24);
    gunnerDayColor *= float3(0.94, 0.97, 0.92);

    float3 activeDayColor = lerp(gunnerDayColor, bodycamColor, isCommander);
    float isThermal = step(0.5, thermalMode) * (1.0 - step(2.5, thermalMode));
    float isBlackHot = step(1.5, thermalMode) * isThermal;
    float isNight = step(2.5, thermalMode);
    float2 detectorUv = (floor(sampleUv / detectorStep) + 0.5) * detectorStep;
    float4 detector = SAMPLE_HEAT(detectorUv) * 0.40;
    detector += SAMPLE_HEAT(detectorUv + float2(detectorStep.x, 0)) * 0.15;
    detector += SAMPLE_HEAT(detectorUv - float2(detectorStep.x, 0)) * 0.15;
    detector += SAMPLE_HEAT(detectorUv + float2(0, detectorStep.y)) * 0.15;
    detector += SAMPLE_HEAT(detectorUv - float2(0, detectorStep.y)) * 0.15;
    float sceneDetail = saturate(luminance) * 0.045;
    float heat = saturate((detector.r - thermalExposure.x) * thermalExposure.y);
    heat = saturate(heat + sceneDetail * (1.0 - detector.a));
    heat = smoothstep(0.0, 1.0, heat);
    float thermalValue = lerp(heat, 1.0 - heat, isBlackHot);
    float3 thermalColor = float3(thermalValue, thermalValue, thermalValue);
    float nightSignal = pow(saturate(luminance * 3.1), 0.68);
    float3 nightColor = nightSignal * float3(0.42, 1.0, 0.48);
    float3 opticColor = lerp(driverColor, activeDayColor, step(0.5, viewMode));
    opticColor = lerp(opticColor, thermalColor, isThermal);
    opticColor = lerp(opticColor, nightColor, isNight);

    float edgeVignette = isDriver > 0.5
        ? (1.0 - smoothstep(0.36, 0.49, abs(centered.y)) * 0.35)
        : (isCommander > 0.5
            ? (1.0 - smoothstep(0.28, 0.68, normRadius) * 0.55)
            : (1.0 - smoothstep(0.34, 0.64, normRadius) * 0.42));
    opticColor *= lerp(1.0, edgeVignette, opticStrength);

    float2 noiseCell = floor(sampleUv / detectorStep);
    float noise = frac(sin(dot(noiseCell, float2(12.9898, 78.233)) + floor(time * 30.0)) * 43758.5453);
    float fixedPattern = frac(sin(noiseCell.x * 73.156) * 917.713) - 0.5;
    float sensorNoise = (isThermal > 0.5 ? 0.006 : (isNight > 0.5 ? 0.014 : 0.0)) + max(0.0, 0.75 - quality) * 0.08;
    opticColor += ((noise - 0.5) * sensorNoise + fixedPattern * isThermal * 0.002) * opticStrength;

    float glassGlint = pow(saturate(1.0 - abs(centered.x * 0.72 + centered.y * 0.42 + 0.19)), 22.0);
    opticColor += glassGlint * (isCommander > 0.5 ? 0.018 : 0.010) * opticStrength * (1.0 - isThermal);

    opticColor *= step(0.0001, quality);
    float3 finalColor = lerp(float3(0.008, 0.010, 0.012), opticColor, mask);
    return float4(finalColor, 1.0);
}

technique VehicleOptic
{
    pass P0
    {
        VertexShader = compile VS_PROFILE mainVS();
        PixelShader = compile PS_PROFILE mainPS();
    }
}
