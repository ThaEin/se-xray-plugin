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
/// Faces are packed as: cell(6) | x(5) | y(5) | z(5) | dir(3) | material(8).
/// </summary>
public sealed class OreVoxelScene
{
    public const int MaxCells = 64;
    public const int PaletteSize = 256;

    public static readonly Vector4[] DefaultPalette = CreateDefaultPalette();
    public static readonly OreVoxelScene Empty = new(
        Array.Empty<OreVoxelCell>(),
        Array.Empty<uint>(),
        DefaultPalette,
        0
    );

    public readonly OreVoxelCell[] Cells;
    public readonly uint[] Faces;
    public readonly Vector4[] Palette;
    public readonly int FacesVersion;

    public OreVoxelScene(
        OreVoxelCell[] cells,
        uint[] faces,
        Vector4[] palette,
        int facesVersion
    )
    {
        Cells = cells;
        Faces = faces;
        Palette = palette;
        FacesVersion = facesVersion;
    }

    public bool IsEmpty => Cells.Length == 0 || Faces.Length == 0;

    private static Vector4[] CreateDefaultPalette()
    {
        var palette = new Vector4[PaletteSize];
        for (int i = 0; i < palette.Length; i++)
            palette[i] = OreColors.Fallback;
        return palette;
    }
}
