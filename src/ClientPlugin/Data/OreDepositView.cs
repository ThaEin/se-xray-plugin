using VRageMath;

namespace SeXray.Data;

/// <summary>
/// One drawable ore volume. Positions are world-space; the renderer converts them to
/// camera-relative coordinates when filling the constant buffer.
/// </summary>
public readonly struct OreDepositView
{
    public readonly Vector3D WorldPosition;
    public readonly Vector4 Color;
    public readonly float Radius;
    public readonly float Seed;
    public readonly int MaterialIndex;
    public readonly long VoxelId;
    public readonly Vector3I Cell;
    public readonly long DetectorId;

    public OreDepositView(
        Vector3D worldPosition,
        Vector4 color,
        float radius,
        float seed,
        int materialIndex,
        long voxelId,
        Vector3I cell,
        long detectorId
    )
    {
        WorldPosition = worldPosition;
        Color = color;
        Radius = radius;
        Seed = seed;
        MaterialIndex = materialIndex;
        VoxelId = voxelId;
        Cell = cell;
        DetectorId = detectorId;
    }
}
