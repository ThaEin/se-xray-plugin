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

#define MaxCells 256
#define TileCount 1024
#define CellsPerWord 32
// One uint4 holds four mask words, and each word covers 32 cells.
#define MaskGroups 2

cbuffer OreVoxelConstants : register(b8)
{
    float4   ProjParams;
    float4x4 InvView;    // transposed the same way as the game matrices
    float4   Params;     // x = cell count, y = version, z = time, w = alpha
    float4   CameraPosition; // absolute camera position for world-locked effects
    float4   ScreenRect; // min uv, max uv covered by the detector cells
    float4   WaveParams; // x = source count, y = period, z = speed, w = width
    float4   Sources[16]; // absolute detector positions
    // MaskGroups uint4 elements per 32x32 screen tile, i.e. eight words or one
    // bit per cell. uint4 elements keep the constant-buffer packing at 16
    // bytes and match the C# layout.
    uint4    TileMasks[TileCount * MaskGroups];
    float4   Spheres[MaxCells]; // xyz = camera-relative center, w = bounding radius
    OreCell  Cells[MaxCells];
    float4   Palette[256];
    float4   MaskSize;   // xy = stencil size, z = 1 when the terrain mask is active
};

// Flat voxel storage: four 8-bit voxels packed into one uint element. The
// layout matches the upload buffer: cell, then z, then y, then x.
Buffer<uint> Voxels : register(t0);
// Stencil of the main depth buffer. Bit 5 is set where the first visible
// opaque surface is voxel terrain and cleared by every other opaque draw.
Texture2D<uint2> StencilMask : register(t1);

static const int CellSize = 32;

// A ray crossing one 32-voxel cell steps once per voxel boundary it passes,
// which is 32 * (|dx| + |dy| + |dz|) / max(|dx|, |dy|, |dz|): up to 96 when the
// ray runs along the cell diagonal. A lower cap (64) made such rays give up
// before reaching the ore and left thin radial gaps in the overlay, which
// shifted with the viewing angle. The loop already stops at the cell exit, so
// this is the exact bound, not a safety margin.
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
    out int3 hitNormal,
    out float hitThickness)
{
    hitT = 0.0;
    hitMaterial = 0;
    hitVoxel = int3(0, 0, 0);
    hitNormal = int3(0, 0, 0);
    hitThickness = 0.0;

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

    uint layer = (uint)cellIndex * CellSize;

    // unrolled dynamically by the driver
    bool found = false;
    bool measuring = false;
    int solidSteps = 0;
    for (int i = 0; i < MaxSteps; i++)
    {
        uint index = ((layer + (uint)voxel.z) << 10)
                   + ((uint)voxel.y << 5)
                   + (uint)voxel.x;
        uint word = Voxels.Load((int)(index >> 2));
        uint value = (word >> ((index & 3u) * 8u)) & 255u;

        if (!found)
        {
            if (value != 0)
            {
                hitT = t;
                hitMaterial = value - 1;
                hitVoxel = voxel;
                hitNormal = normal;
                found = true;
                measuring = true;
                solidSteps = 1;
            }
        }
        else if (measuring)
        {
            if (value != 0)
                solidSteps++;
            else
                measuring = false;
        }

        // Stop once the ore thickness along this ray is known.
        if (found && !measuring)
            break;
        if (solidSteps >= 12)
            break;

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

    hitThickness = (float)solidSteps;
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
    float thickness;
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
    float cellThickness;
    if (TraceCell(
            index,
            localOrigin,
            localDirection,
            hit.nearest,
            t,
            cellMaterial,
            cellVoxel,
            cellNormal,
            cellThickness))
    {
        hit.nearest = t;
        hit.material = cellMaterial;
        hit.local = localOrigin + localDirection * t;
        hit.normal = cellNormal;
        hit.voxel = cellVoxel;
        hit.cell = index;
        hit.thickness = cellThickness;
    }
}

// Walk one 32-cell word of the tile mask; each set bit is a cell to test.
void ConsiderWord(uint bits, int baseIndex, float3 direction, inout HitState hit)
{
    while (bits != 0)
    {
        uint bit = firstbitlow(bits);
        bits &= bits - 1;
        ConsiderCell(baseIndex + (int)bit, direction, hit);
    }
}

// Walk the four words packed into one mask element.
void ConsiderGroup(uint4 group, int baseIndex, float3 direction, inout HitState hit)
{
    ConsiderWord(group.x, baseIndex, direction, hit);
    ConsiderWord(group.y, baseIndex + CellsPerWord, direction, hit);
    ConsiderWord(group.z, baseIndex + 2 * CellsPerWord, direction, hit);
    ConsiderWord(group.w, baseIndex + 3 * CellsPerWord, direction, hit);
}

float HashPosition(float3 p)
{
    uint h =
        asuint(p.x) * 73856093u ^
        asuint(p.y) * 19349663u ^
        asuint(p.z) * 83492791u;
    return Hash(h);
}

float ValueNoise(float3 p)
{
    float3 cell = floor(p);
    float3 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);

    float n000 = HashPosition(cell + float3(0.0, 0.0, 0.0));
    float n100 = HashPosition(cell + float3(1.0, 0.0, 0.0));
    float n010 = HashPosition(cell + float3(0.0, 1.0, 0.0));
    float n110 = HashPosition(cell + float3(1.0, 1.0, 0.0));
    float n001 = HashPosition(cell + float3(0.0, 0.0, 1.0));
    float n101 = HashPosition(cell + float3(1.0, 0.0, 1.0));
    float n011 = HashPosition(cell + float3(0.0, 1.0, 1.0));
    float n111 = HashPosition(cell + float3(1.0, 1.0, 1.0));

    float nx00 = lerp(n000, n100, f.x);
    float nx10 = lerp(n010, n110, f.x);
    float nx01 = lerp(n001, n101, f.x);
    float nx11 = lerp(n011, n111, f.x);
    float nxy0 = lerp(nx00, nx10, f.y);
    float nxy1 = lerp(nx01, nx11, f.y);
    return lerp(nxy0, nxy1, f.z);
}

float3 RgbToHsv(float3 c)
{
    float4 K = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
    float4 p = lerp(float4(c.bg, K.wz), float4(c.gb, K.xy), step(c.b, c.g));
    float4 q = lerp(float4(p.xyw, c.r), float4(c.r, p.yzx), step(p.x, c.r));
    float d = q.x - min(q.w, q.y);
    float e = 1.0e-10;
    return float3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x);
}

float3 HsvToRgb(float3 c)
{
    float4 K = float4(1.0, 2.0 / 3.0, 1.0 / 3.0, 3.0);
    float3 p = abs(frac(c.xxx + K.xyz) * 6.0 - K.www);
    return c.z * lerp(K.xxx, saturate(p - K.xxx), c.y);
}

float4 __pixel_shader(PostprocessVertex input) : SV_Target0
{
    // Each 32x32 screen tile carries a bitmask of the cells whose screen
    // bounds touch it. Tiles with no cells reject the pixel immediately, so
    // most of the screen costs two constant-buffer reads.
    int2 tile = clamp((int2)(input.uv * 32.0), int2(0, 0), int2(31, 31));
    int tileIndex = tile.y * 32 + tile.x;
    int maskBase = tileIndex * MaskGroups;
    uint4 group0 = TileMasks[maskBase];
    uint4 group1 = TileMasks[maskBase + 1];

    if ((group0.x | group0.y | group0.z | group0.w |
         group1.x | group1.y | group1.z | group1.w) == 0)
    {
        return float4(0, 0, 0, 0);
    }

    // X-ray only through the ground: skip pixels whose first visible surface
    // is not voxel terrain (grids, tools, foliage, sky). Keeping this before
    // the ray march also saves the trace on most of the screen.
    if (MaskSize.z > 0.5)
    {
        uint2 maskSize = (uint2)MaskSize.xy;
        uint2 maskCoord = min((uint2)(input.uv * MaskSize.xy), maskSize - 1);
        uint terrainStencil = StencilMask.Load(int3(maskCoord, 0)).g;
        if ((terrainStencil & 0x20u) == 0u)
        {
            return float4(0, 0, 0, 0);
        }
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
    hit.thickness = 0.0;

    ConsiderGroup(group0, 0, direction, hit);
    ConsiderGroup(group1, 4 * CellsPerWord, direction, hit);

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
    float variation = 0.9 + 0.2 * Hash(seed);

    float3 fraction = hitLocal - floor(hitLocal);
    float edgeX = hitNormal.x == 0 ? min(fraction.x, 1.0 - fraction.x) : 1.0;
    float edgeY = hitNormal.y == 0 ? min(fraction.y, 1.0 - fraction.y) : 1.0;
    float edgeZ = hitNormal.z == 0 ? min(fraction.z, 1.0 - fraction.z) : 1.0;
    float edge = smoothstep(0.0, 0.04, min(min(edgeX, edgeY), edgeZ));
    float edgeShade = lerp(0.7, 1.0, edge);

    // Hard voxel seams alias at range; fade them out with distance.
    float edgeFade = saturate(1.0 - hit.nearest / 80.0);
    edgeShade = lerp(1.0, edgeShade, edgeFade);

    // World-space point of the hit, used for the 3D grain.
    float3 hitWorld = cell.Origin.xyz
        + cell.BasisX.xyz * hitLocal.x
        + cell.BasisY.xyz * hitLocal.y
        + cell.BasisZ.xyz * hitLocal.z;

    // The cell origin is camera-relative; add the camera back so the noise
    // pattern stays anchored to the ore instead of following the player.
    float3 absoluteWorld = hitWorld + CameraPosition.xyz;

    float grain = ValueNoise(absoluteWorld * 0.32 + float3(11.0, 3.0, 7.0));
    float grainFine = ValueNoise(absoluteWorld * 1.15 + float3(5.0, 9.0, 2.0));
    float grainValue = saturate(0.6 * grain + 0.4 * grainFine);

    float thickness = saturate(hit.thickness / 8.0);
    float fade = saturate(1.0 - hit.nearest / 260.0);
    float fadeSmooth = fade * fade;

    float3 srgb = Palette[material].rgb;
    float3 base = pow(max(srgb, 0.0), 2.2);

    // Low-frequency hue/saturation variation: neighbouring voxels drift
    // smoothly between tones instead of every cube being identical.
    float hueShift = (ValueNoise(absoluteWorld * 0.075 + float3(3.1, 7.7, 1.3)) - 0.5) * 0.12;
    float satScale = 0.75 + 0.5 * ValueNoise(absoluteWorld * 0.11 + float3(9.2, 1.4, 5.6));
    float valScale = 0.8 + 0.4 * ValueNoise(absoluteWorld * 0.06 + float3(2.5, 8.1, 4.9));

    // Very light temporal iridescence. The scanner-wave effect planned later
    // can build on the same time uniform.
    float time = Params.z;
    float flowA = sin(
        time * 0.9 + dot(absoluteWorld, float3(0.07, 0.045, 0.06)) + grainValue * 6.28318
    );
    float flowB = sin(
        time * 0.6 - dot(absoluteWorld, float3(0.05, 0.08, 0.04)) + 1.7
    );
    hueShift += 0.025 * flowA;
    satScale *= 1.0 + 0.075 * flowB;
    valScale *= 1.0 + 0.06 * flowA;

    float3 hsv = RgbToHsv(base);
    hsv.x = frac(hsv.x + hueShift + 1.0);
    hsv.y = saturate(hsv.y * satScale);
    hsv.z = saturate(hsv.z * valScale);
    base = HsvToRgb(hsv);

    // Far ore loses saturation and brightness; near ore stays vivid.
    float luma = dot(base, float3(0.2126, 0.7152, 0.0722));
    base = lerp(luma.xxx, base, lerp(0.35, 1.0, fade));

    // Scanner wave: the ore rests at 35% brightness; a wave travelling out
    // from every active detector restores it. Each point receives a pulse
    // every `period` seconds, delayed by its distance to the detector, so the
    // tail is never cut by a global phase wrap: the previous pulse finishes
    // on its own while the next one is already on its way.
    float sourceCount = WaveParams.x;
    float period = max(WaveParams.y, 0.5);
    float speed = max(WaveParams.z, 1.0);
    float trail = max(WaveParams.w, 1.0);
    float frontSoftness = 16.0;
    float softTime = frontSoftness / speed;
    float trailTime = trail / speed;

    float wave = 0.0;
    if (sourceCount > 0.5)
    {
        int count = (int)sourceCount;
        for (int i = 0; i < count; i++)
        {
            float age = time - distance(absoluteWorld, Sources[i].xyz) / speed;
            float local = fmod(age, period);
            float rise = smoothstep(0.0, 2.0 * softTime, local);
            float tail = 1.0 - smoothstep(0.0, trailTime, local);
            wave = max(wave, rise * tail);
        }
    }
    else
    {
        float age = time - distance(absoluteWorld, CameraPosition.xyz) / speed;
        float local = fmod(age, period);
        float rise = smoothstep(0.0, 2.0 * softTime, local);
        float tail = 1.0 - smoothstep(0.0, trailTime, local);
        wave = rise * tail;
    }

    float3 tone = base * (0.45 + 0.9 * grainValue) * (0.55 + 0.75 * thickness);
    tone *= lerp(0.3, 1.0, fadeSmooth);
    tone *= 0.35 + wave;
    float3 color = tone * shade * variation * edgeShade;

    // Alpha carries the normalized hit distance: the composite uses it to
    // blend between the sharp and blurred overlay.
    float distanceFactor = saturate(hit.nearest / 300.0);
    return float4(color, distanceFactor);
}
