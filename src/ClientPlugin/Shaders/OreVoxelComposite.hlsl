// SeXray — composite of the reduced-resolution raymarch overlay.
//
// The sharp layer is anti-aliased with FXAA, mixed with the blurred layer by
// the hit distance stored in the overlay alpha, and the blurred layer is added
// again as a soft bloom halo. Drawn over the backbuffer with additive blending.

struct PostprocessVertex
{
    float4 position : SV_Position;
    float2 uv       : TEXCOORD0;
};

Texture2D SharpOverlay : register(t0);
Texture2D BlurredOverlay : register(t1);
Texture2D<uint2> StencilMask : register(t2);
SamplerState LinearSampler : register(s0);

cbuffer OreCompositeConstants : register(b8)
{
    float4 TexelAndMaskSize; // xy = 1 / sharp overlay size, zw = stencil size
    float4 MaskFlags;        // x = 1 when the terrain mask is active
};

float Luma(float3 color)
{
    return dot(color, float3(0.299, 0.587, 0.114));
}

float3 SampleSharp(float2 uv)
{
    return SharpOverlay.Sample(LinearSampler, uv).rgb;
}

// Compact FXAA: smooths the voxel staircase without blurring the structure.
float3 Fxaa(float2 uv)
{
    float3 rgbM = SampleSharp(uv);
    float3 rgbNW = SampleSharp(uv + float2(-1.0, -1.0) * TexelAndMaskSize.xy);
    float3 rgbNE = SampleSharp(uv + float2(1.0, -1.0) * TexelAndMaskSize.xy);
    float3 rgbSW = SampleSharp(uv + float2(-1.0, 1.0) * TexelAndMaskSize.xy);
    float3 rgbSE = SampleSharp(uv + float2(1.0, 1.0) * TexelAndMaskSize.xy);

    float lumaM = Luma(rgbM);
    float lumaNW = Luma(rgbNW);
    float lumaNE = Luma(rgbNE);
    float lumaSW = Luma(rgbSW);
    float lumaSE = Luma(rgbSE);

    float lumaMin = min(lumaM, min(min(lumaNW, lumaNE), min(lumaSW, lumaSE)));
    float lumaMax = max(lumaM, max(max(lumaNW, lumaNE), max(lumaSW, lumaSE)));

    if ((lumaMax - lumaMin) < max(0.03, lumaMax * 0.125))
        return rgbM;

    float2 dir;
    dir.x = -((lumaNW + lumaNE) - (lumaSW + lumaSE));
    dir.y = ((lumaNW + lumaSW) - (lumaNE + lumaSE));

    float dirReduce = max((lumaNW + lumaNE + lumaSW + lumaSE) * 0.25 * 0.125, 1.0 / 128.0);
    float rcpDirMin = 1.0 / (min(abs(dir.x), abs(dir.y)) + dirReduce);
    dir = clamp(dir * rcpDirMin, -8.0, 8.0) * TexelAndMaskSize.xy;

    float3 rgbA = 0.5 * (
        SampleSharp(uv + dir * (1.0 / 3.0 - 0.5)) +
        SampleSharp(uv + dir * (2.0 / 3.0 - 0.5)));
    float3 rgbB = rgbA * 0.5 + 0.25 * (
        SampleSharp(uv + dir * -0.5) +
        SampleSharp(uv + dir * 0.5));

    float lumaB = Luma(rgbB);
    if (lumaB < lumaMin || lumaB > lumaMax)
        return rgbA;

    return rgbB;
}

float4 __pixel_shader(PostprocessVertex input) : SV_Target0
{
    // Same first-surface test as the ray march, applied at full resolution so
    // the bloom halo cannot bleed onto grids, the held tool or the sky.
    if (MaskFlags.x > 0.5)
    {
        uint2 maskSize = (uint2)TexelAndMaskSize.zw;
        uint2 maskCoord = min((uint2)(input.uv * TexelAndMaskSize.zw), maskSize - 1);
        uint terrainStencil = StencilMask.Load(int3(maskCoord, 0)).g;
        if ((terrainStencil & 0x20u) == 0u)
        {
            return float4(0, 0, 0, 0);
        }
    }

    float4 sharp = SharpOverlay.Sample(LinearSampler, input.uv);
    float4 blurred = BlurredOverlay.Sample(LinearSampler, input.uv);

    float3 sharpColor = Fxaa(input.uv);

    // Near ore stays crisp, far ore is softened.
    float blur = lerp(0.15, 0.85, saturate(sharp.a));
    float3 color = lerp(sharpColor, blurred.rgb, blur);

    // Soft halo around the bright cores.
    color += blurred.rgb * 0.6;

    // Slightly more transparent overall.
    color *= 0.85;

    return float4(color, 1.0);
}
