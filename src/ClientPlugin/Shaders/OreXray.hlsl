// SeXray — crude ore-volume pass (M4).
//
// Self-contained on purpose: no game includes, so the file can be handed straight to the
// game's shader registry (entry point __pixel_shader, profile ps_5_0). Drawn as a
// fullscreen quad by MyScreenPass in the transparent stage with additive blending and no
// depth test, which makes the volumes visible through terrain.

struct PostprocessVertex
{
    float4 position : SV_Position;
    float2 uv       : TEXCOORD0;
};

struct OreVolume
{
    float4 PosRadius;   // xyz = camera-relative center (meters), w = radius
    float4 ColorSeed;   // rgb = ore color, w = stable per-deposit seed
};

// Slot b8: the game owns b0-b7 (MyCommon), so this pass lives above them.
cbuffer OreXrayConstants : register(b8)
{
    float4    ProjParams;   // 1/m11, 1/m22, m31/m11, m32/m22
    float4x4  InvView;      // camera (view) to world
    float4    CameraParams; // x = intensity, y = time, zw unused
    float4    CountParams;  // x = volume count
    OreVolume Volumes[64];
};

float Hash13(float3 p)
{
    p = frac(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return frac((p.x + p.y) * p.z);
}

float3 ComputeRay(float2 uv)
{
    float3 offset = float3(ProjParams.z, ProjParams.w, 0);
    float2 extent = float2(ProjParams.x, ProjParams.y);
    return offset + float3(
        lerp(-extent.x, extent.x, uv.x),
        -lerp(-extent.y, extent.y, uv.y),
        -1.0
    );
}

void __pixel_shader(PostprocessVertex input, out float4 output : SV_Target0)
{
    int count = (int)CountParams.x;
    if (count <= 0)
        discard;

    float3 ray = ComputeRay(input.uv);
    float3 dir = normalize(mul(ray, (float3x3)InvView));

    float3 accum = 0;

    [loop]
    for (int i = 0; i < count; i++)
    {
        OreVolume volume = Volumes[i];
        float3 center = volume.PosRadius.xyz;
        float radius = volume.PosRadius.w;

        // Camera is the origin. Reject volumes behind the camera: without this test the
        // infinite line through the pixel also hits spheres behind the player, drawing
        // mirrored ghosts of them in the opposite part of the screen.
        float tClosest = dot(center, dir);
        if (tClosest <= 0.0)
            continue;

        // Squared distance from the sphere center to the ray line.
        float dist2 = dot(center, center) - tClosest * tClosest;
        float radius2 = radius * radius;
        if (dist2 >= radius2)
            continue;

        float radial = saturate(1.0 - dist2 / radius2);
        float glow = radial * radial;

        // Stable blocky modulation per deposit; the seed prevents flicker between frames.
        float seed = volume.ColorSeed.w;
        float noise = 0.55 + 0.45 * Hash13(center * 0.15 + seed * 31.7);

        accum += volume.ColorSeed.rgb * glow * noise;
    }

    output = float4(accum * CameraParams.x, 1.0);
}
