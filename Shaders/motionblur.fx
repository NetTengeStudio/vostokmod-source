#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif
#ifndef MOTION_SAMPLES
#error MOTION_SAMPLES must match MotionShutter.MaxSamples
#endif

float4 xSampleX[MOTION_SAMPLES];
float4 xSampleY[MOTION_SAMPLES];
float4 xSource;
float2 xTextureSize;
float4 xTint;
float4 xShadow;
int xCount;
texture xImage;
sampler ImageSampler = sampler_state {
    Texture = <xImage>;
    MinFilter = POINT;
    MagFilter = POINT;
    MipFilter = NONE;
    AddressU = CLAMP;
    AddressV = CLAMP;
};
struct Input { float3 Position : POSITION0; float2 Pixel : TEXCOORD0; };
struct Output { float4 Position : SV_POSITION; float2 Pixel : TEXCOORD0; };
Output MotionVS(Input input) { Output output; output.Position = float4(input.Position, 1); output.Pixel = input.Pixel; return output; }
float3 Decode(float3 value) { return lerp(value / 12.92, pow(max((value + .055) / 1.055, 0), 2.4), step(.04045, value)); }
float3 Encode(float3 value) { return lerp(value * 12.92, 1.055 * pow(max(value, 0), 1.0 / 2.4) - .055, step(.0031308, value)); }
float4 ReadTexel(float2 pixel) {
    float2 low = xSource.xy * xTextureSize, high = xSource.zw * xTextureSize - 1;
    float valid = step(low.x, pixel.x) * step(low.y, pixel.y) * step(pixel.x, high.x) * step(pixel.y, high.y);
    float2 uv = (clamp(pixel, low, high) + .5) / xTextureSize;
    float4 texel = tex2Dlod(ImageSampler, float4(uv, 0, 0));
    texel.a *= valid;
    return float4(Decode(texel.rgb) * texel.a, texel.a);
}
float4 Read(float2 local) {
    float2 pixel = lerp(xSource.xy, xSource.zw, local) * xTextureSize - .5;
    float2 base = floor(pixel), fraction = pixel - base;
    float4 a = lerp(ReadTexel(base), ReadTexel(base + float2(1, 0)), fraction.x);
    float4 b = lerp(ReadTexel(base + float2(0, 1)), ReadTexel(base + float2(1, 1)), fraction.x);
    return lerp(a, b, fraction.y);
}
float4 MotionPS(Output input) : COLOR0 {
    float4 sum = 0;
    [loop]
    for (int i = 0; i < xCount; i++) {
        float4 rowX = xSampleX[i], rowY = xSampleY[i];
        float2 local = float2(dot(float3(input.Pixel, 1), rowX.xyz), dot(float3(input.Pixel, 1), rowY.xyz));
        float4 texel = Read(local);
        float alpha = texel.a * rowY.w * xTint.a;
        float coverage = alpha;
        if (xShadow.z > 0) {
            float2 shift = float2(dot(xShadow.xy, rowX.xy), dot(xShadow.xy, rowY.xy));
            coverage += (1 - alpha) * Read(local - shift).a * rowY.w * xShadow.z;
        }
        sum += float4(texel.rgb * xTint.rgb * rowY.w * xTint.a, coverage) * rowX.w;
    }
    if (sum.a <= .000001) { return 0; }
    float alpha = saturate(sum.a);
    return float4(Encode(sum.rgb / sum.a) * alpha, alpha);
}
technique MotionExposure {
    pass P0 { VertexShader = compile VS_PROFILE MotionVS(); PixelShader = compile PS_PROFILE MotionPS(); }
}
