// SeXray — separable Gaussian blur for the overlay bloom.
//
// Run twice: once horizontally on the raymarch target, then vertically on the
// result. The step is supplied through the same b8 constant buffer that the
// raymarch uses, but with a tiny 16-byte layout.

struct PostprocessVertex
{
    float4 position : SV_Position;
    float2 uv       : TEXCOORD0;
};

Texture2D Source : register(t0);
SamplerState LinearSampler : register(s0);

cbuffer OreBlurConstants : register(b8)
{
    float2 Step;
    float2 Padding;
};

float4 __pixel_shader(PostprocessVertex input) : SV_Target0
{
    float2 uv = input.uv;

    float4 result = Source.Sample(LinearSampler, uv) * 0.2270270270;
    result += Source.Sample(LinearSampler, uv + Step * 1.3846153846) * 0.3162162162;
    result += Source.Sample(LinearSampler, uv - Step * 1.3846153846) * 0.3162162162;
    result += Source.Sample(LinearSampler, uv + Step * 3.2307692308) * 0.0702702703;
    result += Source.Sample(LinearSampler, uv - Step * 3.2307692308) * 0.0702702703;
    return result;
}
