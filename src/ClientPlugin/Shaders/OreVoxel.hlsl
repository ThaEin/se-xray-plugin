// SeXray — voxel ore overlay (fullscreen raymarch).
//
// Compiled by the game's shader registry as ps_5_0 (entry __pixel_shader) and
// drawn with MyScreenPass.DrawFullscreenQuad, so it reuses the game's proven
// fullscreen vertex shader and needs no varyings of its own.
//
// Stage 2: validate ray reconstruction and cell intersection by tinting every
// pixel whose camera ray touches a detector cell. The voxel DDA comes next.

struct PostprocessVertex
{
    float4 position : SV_Position;
    float2 uv       : TEXCOORD0;
};

struct OreCell
{
    float4 Origin;  // xyz = camera-relative world position of the cell voxel (0,0,0)
    float4 BasisX;  // world direction of one +1 voxel step
    float4 BasisY;
    float4 BasisZ;
};

cbuffer OreVoxelConstants : register(b8)
{
    float4   ProjParams;
    float4x4 InvView;    // transposed the same way as the game matrices
    float4   Params;     // x = cell count, y = version, z = time, w = alpha
    OreCell  Cells[64];
    float4   Palette[256];
};

Texture3D<uint> Voxels : register(t0);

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

bool IntersectCellBox(float3 origin, float3 direction, out float tEnter, out float tExit)
{
    float3 inverse = 1.0 / direction;
    float3 near = (0.0 - origin) * inverse;
    float3 far = (32.0 - origin) * inverse;
    float3 minimum = min(near, far);
    float3 maximum = max(near, far);

    tEnter = max(max(minimum.x, minimum.y), minimum.z);
    tExit = min(min(maximum.x, maximum.y), maximum.z);
    return tExit > max(tEnter, 0.0);
}

float4 __pixel_shader(PostprocessVertex input) : SV_Target0
{
    float3 ray = ComputeRay(input.uv);
    float3 direction = normalize(mul(ray, (float3x3)InvView));

    int count = (int)Params.x;
    float nearest = 1e30;

    [loop]
    for (int i = 0; i < count; i++)
    {
        OreCell cell = Cells[i];

        float3 basisX = cell.BasisX.xyz;
        float3 basisY = cell.BasisY.xyz;
        float3 basisZ = cell.BasisZ.xyz;

        float scaleX = dot(basisX, basisX);
        float scaleY = dot(basisY, basisY);
        float scaleZ = dot(basisZ, basisZ);

        float3 localOrigin = float3(
            dot(-cell.Origin.xyz, basisX) / scaleX,
            dot(-cell.Origin.xyz, basisY) / scaleY,
            dot(-cell.Origin.xyz, basisZ) / scaleZ
        );
        float3 localDirection = float3(
            dot(direction, basisX) / scaleX,
            dot(direction, basisY) / scaleY,
            dot(direction, basisZ) / scaleZ
        );

        float tEnter;
        float tExit;
        if (IntersectCellBox(localOrigin, localDirection, tEnter, tExit))
        {
            float t = max(tEnter, 0.0);
            nearest = min(nearest, t);
        }
    }

    if (nearest < 1e29)
        return float4(0.8, 0.15, 0.1, Params.w);

    discard;
    return float4(0, 0, 0, 0);
}
