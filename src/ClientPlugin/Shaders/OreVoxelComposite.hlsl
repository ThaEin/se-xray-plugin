// SeXray — composite of the reduced-resolution raymarch overlay.
//
// The raymarch renders premultiplied color into a half-resolution sRGB target;
// this pass resamples it over the final backbuffer with premultiplied-alpha
// blending. Compiled by the game's shader registry as ps_5_0.

struct PostprocessVertex
{
    float4 position : SV_Position;
    float2 uv       : TEXCOORD0;
};

Texture2D Overlay : register(t0);
SamplerState OverlaySampler : register(s0);

float4 __pixel_shader(PostprocessVertex input) : SV_Target0
{
    return Overlay.Sample(OverlaySampler, input.uv);
}
