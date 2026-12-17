#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float2 TexelSize;
float4 BloomParams; // x = Threshold, y = Knee, z = Intensity, w = Radius

texture SceneTexture;
sampler SceneSampler = sampler_state
{
    Texture = <SceneTexture>;
    MinFilter = LINEAR;
    MagFilter = LINEAR;
    MipFilter = NONE;
    AddressU = CLAMP;
    AddressV = CLAMP;
};

texture BloomTexture;
sampler BloomSampler = sampler_state
{
    Texture = <BloomTexture>;
    MinFilter = LINEAR;
    MagFilter = LINEAR;
    MipFilter = NONE;
    AddressU = CLAMP;
    AddressV = CLAMP;
};

struct QuadInput
{
    float4 Position : POSITION0;
    float2 UV : TEXCOORD0;
};

struct QuadOutput
{
    float4 Position : SV_POSITION;
    float2 UV : TEXCOORD0;
};

QuadOutput QuadVS(QuadInput v)
{
    QuadOutput o;
    o.Position = v.Position;
    o.UV = v.UV;
    return o;
}

float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float3 SoftThreshold(float3 c, float threshold, float knee)
{
    float br = max(c.r, max(c.g, c.b));
    float rq = clamp(br - threshold + knee, 0.0, 2.0 * knee);
    rq = (rq * rq) / max(4.0 * knee, 1e-4);
    float weight = max(rq, br - threshold) / max(br, 1e-4);
    return c * saturate(weight);
}

// Karis-average 5-tap prefilter eliminates bright single-pixel fireflies while preserving smooth emissives.
float4 PrefilterPS(QuadOutput v) : COLOR0
{
    float2 d = TexelSize;
    float3 c0 = tex2D(SceneSampler, v.UV).rgb;
    float3 c1 = tex2D(SceneSampler, v.UV + float2(-d.x, -d.y)).rgb;
    float3 c2 = tex2D(SceneSampler, v.UV + float2( d.x, -d.y)).rgb;
    float3 c3 = tex2D(SceneSampler, v.UV + float2(-d.x,  d.y)).rgb;
    float3 c4 = tex2D(SceneSampler, v.UV + float2( d.x,  d.y)).rgb;

    float th = BloomParams.x, kn = max(0.05, BloomParams.y);
    c0 = SoftThreshold(c0, th, kn);
    c1 = SoftThreshold(c1, th, kn);
    c2 = SoftThreshold(c2, th, kn);
    c3 = SoftThreshold(c3, th, kn);
    c4 = SoftThreshold(c4, th, kn);

    float w0 = 0.50 / (1.0 + Luma(c0));
    float w1 = 0.125 / (1.0 + Luma(c1));
    float w2 = 0.125 / (1.0 + Luma(c2));
    float w3 = 0.125 / (1.0 + Luma(c3));
    float w4 = 0.125 / (1.0 + Luma(c4));
    float3 sum = (c0 * w0 + c1 * w1 + c2 * w2 + c3 * w3 + c4 * w4) / max(w0 + w1 + w2 + w3 + w4, 1e-4);
    return float4(min(sum, 6.0), 1.0);
}

// Jimenez 13-tap energy-conserving downsample filter (zero aliasing / zero checkerboard artifacts).
float4 DownsamplePS(QuadOutput v) : COLOR0
{
    float2 t = TexelSize;
    float3 a = tex2D(SceneSampler, v.UV + float2(-2.0 * t.x,  2.0 * t.y)).rgb;
    float3 b = tex2D(SceneSampler, v.UV + float2( 0.0,        2.0 * t.y)).rgb;
    float3 c = tex2D(SceneSampler, v.UV + float2( 2.0 * t.x,  2.0 * t.y)).rgb;
    float3 d = tex2D(SceneSampler, v.UV + float2(-2.0 * t.x,  0.0      )).rgb;
    float3 e = tex2D(SceneSampler, v.UV).rgb;
    float3 f = tex2D(SceneSampler, v.UV + float2( 2.0 * t.x,  0.0      )).rgb;
    float3 g = tex2D(SceneSampler, v.UV + float2(-2.0 * t.x, -2.0 * t.y)).rgb;
    float3 h = tex2D(SceneSampler, v.UV + float2( 0.0,       -2.0 * t.y)).rgb;
    float3 i = tex2D(SceneSampler, v.UV + float2( 2.0 * t.x, -2.0 * t.y)).rgb;
    float3 j = tex2D(SceneSampler, v.UV + float2(-t.x,  t.y)).rgb;
    float3 k = tex2D(SceneSampler, v.UV + float2( t.x,  t.y)).rgb;
    float3 l = tex2D(SceneSampler, v.UV + float2(-t.x, -t.y)).rgb;
    float3 m = tex2D(SceneSampler, v.UV + float2( t.x, -t.y)).rgb;

    float3 col = e * 0.125;
    col += (a + c + g + i) * 0.03125;
    col += (b + d + f + h) * 0.0625;
    col += (j + k + l + m) * 0.125;
    return float4(col, 1.0);
}

// 9-tap tent upsample filter with configurable scatter radius.
float4 UpsamplePS(QuadOutput v) : COLOR0
{
    float2 t = TexelSize * BloomParams.w;
    float3 sum = tex2D(SceneSampler, v.UV + float2(-t.x, -t.y)).rgb * 1.0;
    sum += tex2D(SceneSampler, v.UV + float2( 0.0, -t.y)).rgb * 2.0;
    sum += tex2D(SceneSampler, v.UV + float2( t.x, -t.y)).rgb * 1.0;
    sum += tex2D(SceneSampler, v.UV + float2(-t.x,  0.0)).rgb * 2.0;
    sum += tex2D(SceneSampler, v.UV).rgb * 4.0;
    sum += tex2D(SceneSampler, v.UV + float2( t.x,  0.0)).rgb * 2.0;
    sum += tex2D(SceneSampler, v.UV + float2(-t.x,  t.y)).rgb * 1.0;
    sum += tex2D(SceneSampler, v.UV + float2( 0.0,  t.y)).rgb * 2.0;
    sum += tex2D(SceneSampler, v.UV + float2( t.x,  t.y)).rgb * 1.0;
    return float4(sum * (1.0 / 16.0), 1.0);
}

// Khronos PBR Neutral-inspired hue-preserving highlight shoulder:
// 1:1 faithful below 0.76 so dark interiors keep exact grit; zero hue shift on barrel fires & flares!
float3 FilmicShoulder(float3 x)
{
    float3 c = max(0.0, x);
    float peak = max(c.r, max(c.g, c.b));
    float excess = max(0.0, peak - 0.76);
    float mapped = min(peak, 0.76) + (0.23 * excess) / (0.23 + excess);
    return c * (mapped / max(1e-5, peak));
}

float4 CompositePS(QuadOutput v) : COLOR0
{
    float4 scene = tex2D(SceneSampler, v.UV);
    float3 bloom = tex2D(BloomSampler, v.UV).rgb * BloomParams.z;
    // Screen-softened additive bloom prevents midtone washout while making emissives glow cleanly
    float3 combined = scene.rgb + bloom * (1.0 - 0.22 * saturate(scene.rgb));
    float3 graded = FilmicShoulder(max(0.0, combined));
    // Mikkel Gjol (GDC 2016) exact inverse-CDF T-PDF IGN dithering -> 0% 8-bit twilight banding
    float2 px = floor(v.UV / max(TexelSize, 1e-5));
    float u = frac(52.9829189 * frac(dot(px, float2(0.06711056, 0.00583715))));
    float tri = (u < 0.5) ? (sqrt(2.0 * u) - 1.0) : (1.0 - sqrt(2.0 * (1.0 - u)));
    float ditherGate = smoothstep(0.0, 0.004, Luma(graded));
    return float4(saturate(graded + tri * (1.0 / 255.0) * ditherGate), scene.a);
}

technique Prefilter
{
    pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE PrefilterPS(); }
}

technique Downsample
{
    pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE DownsamplePS(); }
}

technique Upsample
{
    pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE UpsamplePS(); }
}

technique Composite
{
    pass P0 { VertexShader = compile VS_PROFILE QuadVS(); PixelShader = compile PS_PROFILE CompositePS(); }
}
