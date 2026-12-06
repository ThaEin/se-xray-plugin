using System;
using Sandbox.Game.Entities;
using VRage.Utils;
using VRage.Voxels;
using VRageMath;

namespace SeXray.Data;

/// <summary>
/// Reads the client-side voxel storage for a single marker cell and builds a
/// 32x32x32 material grid. Only voxels whose material was reported by a detector
/// in that cell are considered, so the plugin never reveals an unmarked ore.
/// </summary>
internal static class OreVoxelExtractor
{
    public const int CellSizeVoxels = OreVoxelScene.CellSizeVoxels;

    // CellCoord = storage LOD0 voxel >> 5 (QUERY_LOD 2 + 3 bits per cell).
    public const int CellShift = 5;

    private const int IsoLevel = 127;

    private static bool s_loggedMaterialOverflow;

    public static void GetCellView(MyVoxelBase map, Vector3I cell, out OreVoxelCell view)
    {
        MatrixD worldMatrix = map.WorldMatrix;
        float voxelSize = map.VoxelSize;
        Vector3I storageMin = map.StorageMin;

        Vector3D localCellMin = new Vector3D(
            (cell.X << CellShift) - storageMin.X,
            (cell.Y << CellShift) - storageMin.Y,
            (cell.Z << CellShift) - storageMin.Z
        );
        localCellMin *= voxelSize;

        Vector3D origin = map.PositionLeftBottomCorner
            + Vector3D.TransformNormal(localCellMin, worldMatrix);

        Vector3 basisX = (Vector3)(
            Vector3D.TransformNormal(Vector3D.UnitX, worldMatrix) * voxelSize
        );
        Vector3 basisY = (Vector3)(
            Vector3D.TransformNormal(Vector3D.UnitY, worldMatrix) * voxelSize
        );
        Vector3 basisZ = (Vector3)(
            Vector3D.TransformNormal(Vector3D.UnitZ, worldMatrix) * voxelSize
        );

        view = new OreVoxelCell(origin, basisX, basisY, basisZ);
    }

    /// <summary>
    /// Extracts the marked voxels of one cell as a 32x32x32 material grid
    /// (0 = empty, material + 1 otherwise). Returns false when the storage is
    /// unavailable; <paramref name="view"/> is still filled in that case.
    /// </summary>
    public static bool TryExtract(
        MyVoxelBase map,
        Vector3I cell,
        bool[] markedMaterials,
        Vector3D[] markerWorldPositions,
        out OreVoxelCell view,
        out byte[] voxels,
        out int voxelCount,
        out double maxCentroidError
    )
    {
        voxels = Array.Empty<byte>();
        voxelCount = 0;
        maxCentroidError = 0;
        GetCellView(map, cell, out view);

        var storage = map.Storage;
        if (storage == null || storage.Closed || storage.MarkedForClose)
            return false;

        Vector3I cellMin = new Vector3I(
            cell.X << CellShift,
            cell.Y << CellShift,
            cell.Z << CellShift
        );
        Vector3I cellMax = cellMin + (CellSizeVoxels - 1);

        Vector3I storageMax = storage.Size - Vector3I.One;
        Vector3I readMin = Vector3I.Max(cellMin, Vector3I.Zero);
        Vector3I readMax = Vector3I.Min(cellMax, storageMax);

        if (
            readMax.X < readMin.X
            || readMax.Y < readMin.Y
            || readMax.Z < readMin.Z
        )
            return false;

        Vector3I readSize = readMax - readMin + Vector3I.One;

        var data = new MyStorageData(MyStorageDataTypeFlags.ContentAndMaterial);
        data.Resize(readSize);

        bool pinned;
        using (var pin = storage.Pin())
        {
            pinned = pin.Valid;
            if (pinned)
            {
                storage.ReadRange(
                    data,
                    MyStorageDataTypeFlags.ContentAndMaterial,
                    0,
                    readMin,
                    readMax
                );
            }
        }

        if (!pinned)
            return false;

        var grid = new byte[OreVoxelScene.VoxelsPerCell];
        var centroidSums = new Vector3D[256];
        var centroidCounts = new int[256];

        int offsetX = cellMin.X - readMin.X;
        int offsetY = cellMin.Y - readMin.Y;
        int offsetZ = cellMin.Z - readMin.Z;

        for (int z = 0; z < CellSizeVoxels; z++)
        {
            int dz = offsetZ + z;
            if (dz < 0 || dz >= readSize.Z)
                continue;

            for (int y = 0; y < CellSizeVoxels; y++)
            {
                int dy = offsetY + y;
                if (dy < 0 || dy >= readSize.Y)
                    continue;

                int row = y * CellSizeVoxels;

                for (int x = 0; x < CellSizeVoxels; x++)
                {
                    int dx = offsetX + x;
                    if (dx < 0 || dx >= readSize.X)
                        continue;

                    if (data.Content(dx, dy, dz) <= IsoLevel)
                        continue;

                    byte material = MaterialAt(data, dx, dy, dz);
                    if (!markedMaterials[material])
                        continue;

                    // 0 means "not drawn", so the stored value is material + 1.
                    // Material 255 would collide with zero after the +1 wrap.
                    if (material == byte.MaxValue)
                    {
                        if (!s_loggedMaterialOverflow)
                        {
                            s_loggedMaterialOverflow = true;
                            MyLog.Default.Error(
                                $"{Plugin.Name}: voxel material 255 cannot be encoded, skipping it"
                            );
                        }
                        continue;
                    }

                    grid[x + row + z * CellSizeVoxels * CellSizeVoxels] = (byte)(material + 1);
                    voxelCount++;

                    if (centroidCounts[material] < int.MaxValue)
                    {
                        centroidSums[material] += new Vector3D(
                            view.WorldOrigin.X + (x + 0.5) * view.BasisX.X
                                + (y + 0.5) * view.BasisY.X + (z + 0.5) * view.BasisZ.X,
                            view.WorldOrigin.Y + (x + 0.5) * view.BasisX.Y
                                + (y + 0.5) * view.BasisY.Y + (z + 0.5) * view.BasisZ.Y,
                            view.WorldOrigin.Z + (x + 0.5) * view.BasisX.Z
                                + (y + 0.5) * view.BasisY.Z + (z + 0.5) * view.BasisZ.Z
                        );
                        centroidCounts[material]++;
                    }
                }
            }
        }

        for (int material = 0; material < 256; material++)
        {
            if (centroidCounts[material] == 0 || !markedMaterials[material])
                continue;

            Vector3D centroid = centroidSums[material] / centroidCounts[material];
            double error = (centroid - markerWorldPositions[material]).Length();
            if (error > maxCentroidError)
                maxCentroidError = error;

            MyLog.Default.WriteLine(
                $"{Plugin.Name}: voxel cell {cell} material {material}: "
                    + $"{centroidCounts[material]} voxels, centroid error {error:F2} m"
            );
        }

        voxels = grid;
        return true;
    }

    private static byte MaterialAt(MyStorageData data, int x, int y, int z)
    {
        var position = new Vector3I(x, y, z);
        return data.Material(data.ComputeLinear(ref position));
    }
}
