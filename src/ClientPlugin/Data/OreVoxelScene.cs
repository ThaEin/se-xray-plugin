using System;
using VRageMath;

namespace SeXray.Data;

/// <summary>
/// One 32 m marker cell, expressed in world space. Basis vectors are the world
/// directions of one +1 voxel step along each storage axis (rotation and
/// VoxelSize of the voxel map are already applied).
/// </summary>
public readonly struct OreVoxelCell
{
    public readonly Vector3D WorldOrigin;
    public readonly Vector3 BasisX;
    public readonly Vector3 BasisY;
    public readonly Vector3 BasisZ;

    public OreVoxelCell(Vector3D worldOrigin, Vector3 basisX, Vector3 basisY, Vector3 basisZ)
    {
        WorldOrigin = worldOrigin;
        BasisX = basisX;
        BasisY = basisY;
        BasisZ = basisZ;
    }
}

/// <summary>
/// Immutable frame published from the simulation thread to the render thread.
/// Voxels hold one 32x32x32 grid per cell, laid out cell by cell in x + 32 * (y + 32 * z)
/// order. A byte is zero for "not drawn" and material + 1 otherwise.
/// </summary>
public sealed class OreVoxelScene
{
    public const int MaxCells = 256;
    public const int MaxDetectors = 16;
    public const int PaletteSize = 256;
    public const int CellSizeVoxels = 32;
    public const int VoxelsPerCell = CellSizeVoxels * CellSizeVoxels * CellSizeVoxels;

    public static readonly Vector4[] DefaultPalette = CreateDefaultPalette();
    public static readonly OreVoxelScene Empty = new(
        Array.Empty<OreVoxelCell>(),
        Array.Empty<byte>(),
        Array.Empty<Vector3D>(),
        DefaultPalette,
        0,
        0,
        0,
        null
    );

    public readonly OreVoxelCell[] Cells;
    public readonly byte[] Voxels;
    public readonly Vector3D[] Detectors;
    public readonly Vector4[] Palette;
    public readonly int Version;
    public readonly int TotalVoxels;

    /// <summary>
    /// Bumped when the set or the order of the cells changes. A partial upload
    /// is only valid against a version the renderer has seen, because a scene
    /// can be superseded before it is drawn.
    /// </summary>
    public readonly int StructureVersion;

    /// <summary>
    /// Indices of the cells whose contents changed since the previous version,
    /// or null when the whole buffer was rebuilt and has to be uploaded again.
    /// </summary>
    public readonly int[] ChangedIndices;

    public OreVoxelScene(
        OreVoxelCell[] cells,
        byte[] voxels,
        Vector3D[] detectors,
        Vector4[] palette,
        int version,
        int totalVoxels,
        int structureVersion,
        int[] changedIndices
    )
    {
        Cells = cells;
        Voxels = voxels;
        Detectors = detectors;
        Palette = palette;
        Version = version;
        TotalVoxels = totalVoxels;
        StructureVersion = structureVersion;
        ChangedIndices = changedIndices;
    }

    public bool IsEmpty => Cells.Length == 0 || TotalVoxels == 0;

    private static Vector4[] CreateDefaultPalette()
    {
        var palette = new Vector4[PaletteSize];
        for (int i = 0; i < palette.Length; i++)
            palette[i] = OreColors.Fallback;
        return palette;
    }
}
