
#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 MatrixTransform;
float Opacity;

texture xTexture;
sampler TextureSampler = sampler_state {
    Texture = <xTexture>;
};

struct VSOutput {
    float4 Position : SV_POSITION;
    float4 Color : COLOR0;
    float2 TexCoord : TEXCOORD0;
};

VSOutput SpriteVertexShader(float4 Position : POSITION0, float4 Color : COLOR0, float2 TexCoord : TEXCOORD0) {
    VSOutput output;
    output.Position = mul(Position, MatrixTransform);
    output.Color = Color;
    output.TexCoord = TexCoord;
    return output;
}

float4 SpritePixelShader(VSOutput input) : COLOR0 {
    float4 color = tex2D(TextureSampler, input.TexCoord) * input.Color;
    color.a *= saturate(Opacity);
    return color;
}

technique SpriteBatch {
    pass Pass1 {
        VertexShader = compile VS_PROFILE SpriteVertexShader();
        PixelShader = compile PS_PROFILE SpritePixelShader();
    }
}
