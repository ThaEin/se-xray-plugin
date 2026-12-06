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

// Trilinear value noise; cheap enough to evaluate once per volume and pixel.
float ValueNoise(float3 p)
{
    float3 cell = floor(p);
    float3 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);

    float n000 = Hash13(cell + float3(0, 0, 0));
    float n100 = Hash13(cell + float3(1, 0, 0));
    float n010 = Hash13(cell + float3(0, 1, 0));
    float n110 = Hash13(cell + float3(1, 1, 0));
    float n001 = Hash13(cell + float3(0, 0, 1));
    float n101 = Hash13(cell + float3(1, 0, 1));
    float n011 = Hash13(cell + float3(0, 1, 1));
    float n111 = Hash13(cell + float3(1, 1, 1));

    float nx00 = lerp(n000, n100, f.x);
    float nx10 = lerp(n010, n110, f.x);
    float nx01 = lerp(n001, n101, f.x);
    float nx11 = lerp(n011, n111, f.x);
    float nxy0 = lerp(nx00, nx10, f.y);
    float nxy1 = lerp(nx01, nx11, f.y);
    return lerp(nxy0, nxy1, f.z);
}

float Fbm(float3 p)
{
    return ValueNoise(p) * 0.65 + ValueNoise(p * 2.07 + 19.3) * 0.35;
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

    // Front-to-back premultiplied compositing; the volumes arrive sorted near to far.
    float3 accum = 0;
    float transmittance = 1.0;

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
        float seed = volume.ColorSeed.w;

        // Position relative to the deposit center, so the pattern stays anchored to the
        // ore instead of swimming through it as the camera moves.
        float3 local = dir * tClosest - center;

        float coarse = Fbm(local * 0.35 + seed * 41.0);
        float fine = ValueNoise(local * 1.10 + seed * 13.0);

        // Clumpy body: the coarse layer breaks the sphere into rock-like chunks, the fine
        // layer adds granular ore texture. No wide halo: it turned the whole scanned area
        // into a dirty film instead of discrete veins.
        float clumps = smoothstep(0.35, 0.70, coarse);
        float body = radial * radial * (0.06 + 1.35 * clumps) * (0.70 + 0.40 * fine);

        float distance = length(center);
        float attenuation = 1.0 / (1.0 + distance * distance * 0.000012);

        // Fade out when the camera is basically touching the vein: up close the overlay
        // would otherwise cover the whole screen and hide the ore blocks themselves.
        float surfaceDistance = distance - radius;
        float nearFade = smoothstep(0.0, 10.0, surfaceDistance);

        // The pass runs before tonemapping, so a lit snow pixel is well above 1.0 in the
        // HDR buffer. A half-transparent tint would still be swamped by it; the clump
        // cores therefore go almost opaque, which reads as colored rock in daylight and
        // still glows at night.
        float alpha = saturate(body * 1.20 * nearFade * attenuation);
        float3 color = volume.ColorSeed.rgb * (0.85 + 0.15 * coarse);

        accum += color * alpha * transmittance;
        transmittance *= 1.0 - alpha;

        if (transmittance < 0.02)
            break;
    }

    float totalAlpha = 1.0 - transmittance;
    const float maxAlpha = 0.98;
    if (totalAlpha > maxAlpha)
    {
        accum *= maxAlpha / totalAlpha;
        totalAlpha = maxAlpha;
    }

    output = float4(accum, totalAlpha);
}
