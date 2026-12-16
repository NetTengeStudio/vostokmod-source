#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif
texture Picture;
sampler PictureSampler : register(s0) = sampler_state
{
    Texture = <Picture>;
    MinFilter = POINT; MagFilter = POINT; MipFilter = NONE;
    AddressU = CLAMP; AddressV = CLAMP;
};
struct Vertex { float4 Position : POSITION0; float2 Uv : TEXCOORD0; };
struct Pixel { float4 Position : SV_POSITION; float2 Uv : TEXCOORD0; };
Pixel VS(Vertex v)
{
    Pixel o; o.Position = v.Position; o.Uv = v.Uv; return o;
}
float4 PS(Pixel v) : COLOR0
{
    float4 p = tex2D(PictureSampler, v.Uv);
    return p.a >= (1.0 / 255.0) ? float4(saturate(p.rgb / p.a), p.a) : 0;
}
technique StraightPicture { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE PS(); } }
