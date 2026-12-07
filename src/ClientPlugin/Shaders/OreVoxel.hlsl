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
    float4 Origin;      // xyz = camera-relative world position of the cell voxel (0,0,0)
    float4 BasisX;      // xyz = world direction of one +1 voxel step, w = 1 / |BasisX|^2
    float4 BasisY;      // w = 1 / |BasisY|^2
    float4 BasisZ;      // w = 1 / |BasisZ|^2
    float4 LocalOrigin; // xyz = ray origin already transformed into cell-local voxels
};

cbuffer OreVoxelConstants : register(b8)
{
    float4   ProjParams;
    float4x4 InvView;    // transposed the same way as the game matrices
    float4   Params;     // x = cell count, y = version, z = time, w = alpha
    float4   ScreenRect; // min uv, max uv covered by the detector cells
    // Two screen tiles per element: (cells 0..31 of tile 0, cells 32..63 of
    // tile 0, cells 0..31 of tile 1, cells 32..63 of tile 1). uint4 elements
    // keep the constant-buffer packing at 16 bytes and match the C# layout.
    uint4    TileMasks[512];
    float4   Spheres[64]; // xyz = camera-relative cell center, w = bounding radius
    OreCell  Cells[64];
    float4   Palette[256];
};

Texture3D<uint> Voxels : register(t0);

static const int CellSize = 32;
static const int MaxSteps = 64;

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

struct HitState
{
    float nearest;
    uint material;
    float3 local;
    int3 normal;
    int3 voxel;
    int cell;
};

void ConsiderCell(int index, float3 direction, inout HitState hit)
{
    // The tile mask is conservative, so keep the sphere test for cells that
    // were marked across whole blocks of screen (near-plane straddlers).
    float4 sphere = Spheres[index];
    float along = dot(sphere.xyz, direction);
    float distance2 = dot(sphere.xyz, sphere.xyz) - along * along;
    if (along < -sphere.w || distance2 > sphere.w * sphere.w)
        return;

    // If even the closest point of this cell's sphere is beyond the nearest
    // voxel already found, the whole cell can be skipped without marching.
    if (along - sphere.w > hit.nearest)
        return;

    OreCell cell = Cells[index];

    float3 localOrigin = cell.LocalOrigin.xyz;
    float3 localDirection = float3(
        dot(direction, cell.BasisX.xyz) * cell.BasisX.w,
        dot(direction, cell.BasisY.xyz) * cell.BasisY.w,
        dot(direction, cell.BasisZ.xyz) * cell.BasisZ.w
    );

    float t;
    uint cellMaterial;
    int3 cellVoxel;
    int3 cellNormal;
    if (TraceCell(
            index,
            localOrigin,
            localDirection,
            hit.nearest,
            t,
            cellMaterial,
            cellVoxel,
            cellNormal))
    {
        hit.nearest = t;
        hit.material = cellMaterial;
        hit.local = localOrigin + localDirection * t;
        hit.normal = cellNormal;
        hit.voxel = cellVoxel;
        hit.cell = index;
    }
}

float4 __pixel_shader(PostprocessVertex input) : SV_Target0
{
    // Each 32x32 screen tile carries a bitmask of the cells whose screen
    // bounds touch it. Tiles with no cells reject the pixel immediately, so
    // most of the screen costs two constant-buffer reads.
    int2 tile = clamp((int2)(input.uv * 32.0), int2(0, 0), int2(31, 31));
    int tileIndex = tile.y * 32 + tile.x;
    uint4 group = TileMasks[tileIndex >> 1];
    uint low;
    uint high;
    if ((tileIndex & 1) == 0)
    {
        low = group.x;
        high = group.y;
    }
    else
    {
        low = group.z;
        high = group.w;
    }

    if ((low | high) == 0)
    {
        return float4(0, 0, 0, 0);
    }

    float3 ray = ComputeRay(input.uv);
    float3 direction = normalize(mul(ray, (float3x3)InvView));

    HitState hit;
    hit.nearest = 1e30;
    hit.material = 0;
    hit.local = float3(0, 0, 0);
    hit.normal = int3(0, 0, 0);
    hit.voxel = int3(0, 0, 0);
    hit.cell = -1;

    uint bits = low;
    while (bits != 0)
    {
        uint bit = firstbitlow(bits);
        bits &= bits - 1;
        ConsiderCell((int)bit, direction, hit);
    }

    bits = high;
    while (bits != 0)
    {
        uint bit = firstbitlow(bits);
        bits &= bits - 1;
        ConsiderCell(32 + (int)bit, direction, hit);
    }

    if (hit.cell < 0)
    {
        return float4(0, 0, 0, 0);
    }

    int hitCell = hit.cell;
    uint material = hit.material;
    float3 hitLocal = hit.local;
    int3 hitNormal = hit.normal;
    int3 hitVoxel = hit.voxel;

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
    float variation = 0.7 + 0.6 * Hash(seed);

    float3 fraction = hitLocal - floor(hitLocal);
    float edgeX = hitNormal.x == 0 ? min(fraction.x, 1.0 - fraction.x) : 1.0;
    float edgeY = hitNormal.y == 0 ? min(fraction.y, 1.0 - fraction.y) : 1.0;
    float edgeZ = hitNormal.z == 0 ? min(fraction.z, 1.0 - fraction.z) : 1.0;
    float edge = smoothstep(0.0, 0.04, min(min(edgeX, edgeY), edgeZ));
    float edgeShade = lerp(0.7, 1.0, edge);

    // Ore-block texture: a stable 4x4 speckle pattern on the hit face, like
    // ore blocks in the reference. At long range it fades to the average tone
    // to avoid shimmering.
    uint faceIndex = hitNormal.x != 0
        ? (hitNormal.x > 0 ? 1u : 0u)
        : (hitNormal.y != 0 ? (hitNormal.y > 0 ? 3u : 2u) : (hitNormal.z > 0 ? 5u : 4u));

    float2 faceUv = hitNormal.x != 0
        ? fraction.yz
        : (hitNormal.y != 0 ? fraction.xz : fraction.xy);
    uint2 texel = (uint2)floor(faceUv * 4.0);
    uint speckleHash = seed
        ^ (faceIndex * 2246822519u)
        ^ (texel.x * 3266489917u)
        ^ (texel.y * 668265263u);
    float speckle = Hash(speckleHash);
    float detail = saturate(1.0 - hit.nearest / 120.0);
    float pattern = lerp(0.55, step(0.4, speckle), detail);

    float3 srgb = Palette[material].rgb;
    float3 base = pow(max(srgb, 0.0), 2.2);

    // Mute the palette a little so the overlay sits closer to the game's
    // desaturated look instead of reading as pure neon.
    // Keep the palette saturated for the neon look; only a touch of luma
    // mixing keeps it from reading as flat primary colors.
    float luma = dot(base, float3(0.2126, 0.7152, 0.0722));
    base = lerp(base, luma.xxx, 0.05);

    float3 tone = lerp(base * 0.3, base * 1.5, pattern);
    float3 color = tone * shade * variation * edgeShade;

    // Premultiplied alpha: the overlay is rendered at reduced resolution and
    // then resampled over the backbuffer.
    float alpha = Params.w;
    return float4(color * alpha, alpha);
}
