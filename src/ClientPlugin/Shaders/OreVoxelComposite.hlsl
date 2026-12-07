// SeXray — composite of the reduced-resolution raymarch overlay.
//
// Sharp and blurred versions of the overlay are mixed by the hit distance
// stored in the overlay alpha, then the blurred layer is added again as a
// soft bloom halo. Drawn over the backbuffer with additive blending.

struct PostprocessVertex
{
    float4 position : SV_Position;
    float2 uv       : TEXCOORD0;
};

Texture2D SharpOverlay : register(t0);
Texture2D BlurredOverlay : register(t1);
SamplerState LinearSampler : register(s0);

float4 __pixel_shader(PostprocessVertex input) : SV_Target0
{
    float4 sharp = SharpOverlay.Sample(LinearSampler, input.uv);
    float4 blurred = BlurredOverlay.Sample(LinearSampler, input.uv);

    // Near ore stays crisp, far ore is softened.
    float blur = lerp(0.15, 0.85, saturate(sharp.a));
    float3 color = lerp(sharp.rgb, blurred.rgb, blur);

    // Soft halo around the bright cores.
    color += blurred.rgb * 0.6;

    return float4(color, 1.0);
}
