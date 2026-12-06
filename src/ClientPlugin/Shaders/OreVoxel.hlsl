// SeXray — voxel ore overlay.
//
// Compiled twice by the game's shader registry: once as vs_5_0
// (__vertex_shader) and once as ps_5_0 (__pixel_shader). Each instance is one
// exposed face of one ore voxel; the vertex shader expands it into a quad.
//
// The structured buffer stores uint2 per face:
//   .x = packed face: cell(6) | x(5) | y(5) | z(5) | dir(3) | material(8)
//   .y = sRGB color packed as 0x00RRGGBB, prepared on the CPU from the palette
// dir: 0 -X, 1 +X, 2 -Y, 3 +Y, 4 -Z, 5 +Z.

struct OreCell
{
    float4 Origin;  // xyz = camera-relative world position of the cell voxel (0,0,0)
    float4 BasisX;  // world direction of one +1 voxel step
    float4 BasisY;
    float4 BasisZ;
};

cbuffer OreVoxelConstants : register(b8)
{
    float4x4 ViewProj;   // already transposed the same way as the game matrices
    float4 Params;       // x = cell count, y = face count
    OreCell Cells[64];
};

StructuredBuffer<uint2> Faces : register(t0);

struct VSOutput
{
    float4 position : SV_Position;
    float3 color    : TEXCOORD1;
    float2 uv       : TEXCOORD0;
};

struct PSInput
{
    float3 color : TEXCOORD1;
    float2 uv    : TEXCOORD0;
};

float3 SrgbToLinear(float3 c)
{
    return pow(max(c, 0.0), 2.2);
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

void __vertex_shader(
    float3 dummyPosition : POSITION,
    uint vertexId : SV_VertexID,
    uint instanceId : SV_InstanceID,
    out VSOutput output)
{
    uint2 face = Faces[instanceId];
    uint word = face.x;
    uint rgb = face.y;

    uint cellIndex = word & 63u;
    uint x = (word >> 6) & 31u;
    uint y = (word >> 11) & 31u;
    uint z = (word >> 16) & 31u;
    uint dir = (word >> 21) & 7u;

    uint axis = dir >> 1u;
    bool positive = (dir & 1u) != 0u;

    float3 axisVector = (axis == 0u)
        ? float3(1, 0, 0)
        : ((axis == 1u) ? float3(0, 1, 0) : float3(0, 0, 1));
    float3 normal = positive ? axisVector : -axisVector;
    float3 basePosition = float3(x, y, z) + max(normal, 0.0);

    float3 tangentA = (axis == 0u)
        ? float3(0, 1, 0)
        : ((axis == 1u) ? float3(0, 0, 1) : float3(1, 0, 0));
    float3 tangentB = (axis == 0u)
        ? float3(0, 0, 1)
        : ((axis == 1u) ? float3(1, 0, 0) : float3(0, 1, 0));

    float2 uv;
    if (vertexId < 3u)
    {
        uv = (vertexId == 1u) ? float2(1, 0)
            : ((vertexId == 2u) ? float2(1, 1) : float2(0, 0));
    }
    else
    {
        uint i = vertexId - 3u;
        uv = (i == 1u) ? float2(1, 1)
            : ((i == 2u) ? float2(0, 1) : float2(0, 0));
    }

    float3 local = basePosition + tangentA * uv.x + tangentB * uv.y;

    OreCell cell = Cells[cellIndex];
    float3 relative = cell.Origin.xyz
        + cell.BasisX.xyz * local.x
        + cell.BasisY.xyz * local.y
        + cell.BasisZ.xyz * local.z;

    output.position = mul(float4(relative, 1.0), ViewProj);
    output.uv = uv;

    float3 srgb = float3(
        (rgb >> 16) & 255u,
        (rgb >> 8) & 255u,
        rgb & 255u
    ) / 255.0;

    float shade;
    if (axis == 1u)
        shade = positive ? 1.0 : 0.55;
    else if (axis == 0u)
        shade = 0.82;
    else
        shade = 0.70;

    float variation = 0.88 + 0.24 * Hash(word ^ 0x9e3779b9u);
    output.color = SrgbToLinear(srgb) * shade * variation;
}

float4 __pixel_shader(PSInput input) : SV_Target0
{
    float2 width = fwidth(input.uv);
    float2 edge = min(input.uv, 1.0 - input.uv);
    float distanceToEdge = min(
        edge.x / max(width.x, 1e-5),
        edge.y / max(width.y, 1e-5)
    );

    float border = saturate(distanceToEdge * 0.5);
    float3 color = input.color * lerp(0.55, 1.0, border);

    // DIAG: encode whether the vertex color reached the pixel shader in alpha
    // (0.5 = zero, 1.0 = non-zero). Alpha is invisible in the final image.
    float luminance = saturate(input.color.r + input.color.g + input.color.b);
    return float4(color, 0.5 + 0.5 * step(1e-4, luminance));
}
