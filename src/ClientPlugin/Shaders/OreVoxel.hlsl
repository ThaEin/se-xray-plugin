// SeXray — voxel ore overlay (fullscreen raymarch), stage 3.
//
// One fullscreen pixel shader. For every pixel it reconstructs the camera ray,
// transforms it into each detector cell's local 32x32x32 voxel space, walks the
// cell with a DDA and shades the nearest marked voxel. No custom vertex shader,
// no per-face varyings: the game's own fullscreen quad is used.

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

static const int CellSize = 32;
static const int MaxSteps = 96;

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

float Hash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return (x & 0xFFFFFFu) / 16777215.0;
}

bool IntersectCellBox(
    float3 origin,
    float3 direction,
    out float tEnter,
    out float tExit,
    out int entryAxis)
{
    float3 inverse = 1.0 / direction;
    float3 near = (0.0 - origin) * inverse;
    float3 far = (float(CellSize) - origin) * inverse;
    float3 minimum = min(near, far);
    float3 maximum = max(near, far);

    tEnter = max(max(minimum.x, minimum.y), minimum.z);
    tExit = min(min(maximum.x, maximum.y), maximum.z);

    entryAxis = (tEnter == minimum.x) ? 0 : ((tEnter == minimum.y) ? 1 : 2);
    return tExit > max(tEnter, 0.0);
}

bool TraceCell(
    int cellIndex,
    float3 localOrigin,
    float3 localDirection,
    float maxT,
    out float hitT,
    out uint hitMaterial,
    out int3 hitVoxel,
    out int3 hitNormal)
{
    hitT = 0.0;
    hitMaterial = 0;
    hitVoxel = int3(0, 0, 0);
    hitNormal = int3(0, 0, 0);

    float tEnter;
    float tExit;
    int entryAxis;
    if (!IntersectCellBox(localOrigin, localDirection, tEnter, tExit, entryAxis))
        return false;

    tEnter = max(tEnter, 0.0);
    if (tEnter >= maxT)
        return false;

    float t = tEnter + 1e-3;
    float3 position = localOrigin + localDirection * t;
    int3 voxel = clamp((int3)floor(position), int3(0, 0, 0), int3(CellSize - 1, CellSize - 1, CellSize - 1));

    int3 stepDirection;
    stepDirection.x = localDirection.x >= 0.0 ? 1 : -1;
    stepDirection.y = localDirection.y >= 0.0 ? 1 : -1;
    stepDirection.z = localDirection.z >= 0.0 ? 1 : -1;

    float3 absoluteDirection = max(abs(localDirection), 1e-6);
    float3 tDelta = 1.0 / absoluteDirection;

    float3 nextBoundary;
    nextBoundary.x = stepDirection.x > 0 ? (voxel.x + 1 - position.x) : (position.x - voxel.x);
    nextBoundary.y = stepDirection.y > 0 ? (voxel.y + 1 - position.y) : (position.y - voxel.y);
    nextBoundary.z = stepDirection.z > 0 ? (voxel.z + 1 - position.z) : (position.z - voxel.z);
    float3 tMax = t + nextBoundary / absoluteDirection;

    int3 normal = int3(0, 0, 0);
    if (entryAxis == 0)
        normal.x = localDirection.x >= 0.0 ? -1 : 1;
    else if (entryAxis == 1)
        normal.y = localDirection.y >= 0.0 ? -1 : 1;
    else
        normal.z = localDirection.z >= 0.0 ? -1 : 1;

    int layer = cellIndex * CellSize;

    // unrolled dynamically by the driver
    bool found = false;
    for (int i = 0; i < MaxSteps; i++)
    {
        uint value = Voxels.Load(int4(voxel.x, voxel.y, layer + voxel.z, 0));
        if (value != 0)
        {
            hitT = t;
            hitMaterial = value - 1;
            hitVoxel = voxel;
            hitNormal = normal;
            found = true;
            break;
        }

        if (tMax.x < tMax.y && tMax.x < tMax.z)
        {
            voxel.x += stepDirection.x;
            t = tMax.x;
            tMax.x += tDelta.x;
            normal = int3(-stepDirection.x, 0, 0);
        }
        else if (tMax.y < tMax.z)
        {
            voxel.y += stepDirection.y;
            t = tMax.y;
            tMax.y += tDelta.y;
            normal = int3(0, -stepDirection.y, 0);
        }
        else
        {
            voxel.z += stepDirection.z;
            t = tMax.z;
            tMax.z += tDelta.z;
            normal = int3(0, 0, -stepDirection.z);
        }

        if (t > tExit || t > maxT)
            break;

        if (any(voxel < 0) || any(voxel >= CellSize))
            break;
    }

    return found;
}

float4 __pixel_shader(PostprocessVertex input) : SV_Target0
{
    float3 ray = ComputeRay(input.uv);
    float3 direction = normalize(mul(ray, (float3x3)InvView));

    int count = (int)Params.x;

    float nearest = 1e30;
    uint material = 0;
    float3 hitLocal = float3(0, 0, 0);
    int3 hitNormal = int3(0, 0, 0);
    int3 hitVoxel = int3(0, 0, 0);
    int hitCell = -1;
    float hitFade = 1.0;

    // unrolled dynamically by the driver
    for (int i = 0; i < count; i++)
    {
        OreCell cell = Cells[i];

        // Origin.w carries the distance fade set by the publisher; cells at the
        // edge of the selected set fade out instead of popping.
        float cellFade = cell.Origin.w;
        if (cellFade <= 0.02)
            continue;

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

        float t;
        uint cellMaterial;
        int3 cellVoxel;
        int3 cellNormal;
        if (TraceCell(
                i,
                localOrigin,
                localDirection,
                nearest,
                t,
                cellMaterial,
                cellVoxel,
                cellNormal))
        {
            nearest = t;
            material = cellMaterial;
            hitLocal = localOrigin + localDirection * t;
            hitNormal = cellNormal;
            hitVoxel = cellVoxel;
            hitCell = i;
            hitFade = cellFade;
        }
    }

    if (hitCell < 0)
    {
        discard;
        return float4(0, 0, 0, 0);
    }

    OreCell cell = Cells[hitCell];
    float3 worldNormal = normalize(
        hitNormal.x * cell.BasisX.xyz +
        hitNormal.y * cell.BasisY.xyz +
        hitNormal.z * cell.BasisZ.xyz
    );

    float up = saturate(dot(worldNormal, float3(0, 1, 0)) * 0.5 + 0.5);
    float shade = 0.55 + 0.45 * up;

    uint seed =
        uint(hitCell) * 73856093u ^
        uint(hitVoxel.x) * 19349663u ^
        uint(hitVoxel.y) * 83492791u ^
        uint(hitVoxel.z) * 2654435761u;
    float variation = 0.92 + 0.16 * Hash(seed);

    float3 fraction = hitLocal - floor(hitLocal);
    float edgeX = hitNormal.x == 0 ? min(fraction.x, 1.0 - fraction.x) : 1.0;
    float edgeY = hitNormal.y == 0 ? min(fraction.y, 1.0 - fraction.y) : 1.0;
    float edgeZ = hitNormal.z == 0 ? min(fraction.z, 1.0 - fraction.z) : 1.0;
    float edge = smoothstep(0.0, 0.08, min(min(edgeX, edgeY), edgeZ));
    float edgeShade = lerp(0.55, 1.0, edge);

    float3 srgb = Palette[material].rgb;
    float3 color = pow(max(srgb, 0.0), 2.2) * shade * variation * edgeShade;

    return float4(color, Params.w * hitFade);
}
