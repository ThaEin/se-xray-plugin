using System;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using VRage.Utils;
using VRage.Voxels;
using VRageMath;

namespace SeXray.Data;

/// <summary>
/// Reads the client-side voxel storage for a single marker cell and builds the
/// exposed ore faces. Only voxels whose material was reported by a detector in
/// that cell are considered, so the plugin never reveals an unmarked ore.
/// </summary>
internal static class OreVoxelExtractor
{
    public const int CellSizeVoxels = 32;

    // CellCoord = storage LOD0 voxel >> 5 (QUERY_LOD 2 + 3 bits per cell).
    public const int CellShift = 5;

    private const int IsoLevel = 127;
    private const int MaxFacesPerCell = 150_000;

    private static readonly Vector3I[] NeighborOffsets =
    {
        new(-1, 0, 0),
        new(1, 0, 0),
        new(0, -1, 0),
        new(0, 1, 0),
        new(0, 0, -1),
        new(0, 0, 1),
    };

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
    /// Extracts all marked faces of one cell. Returns false when the storage is
    /// unavailable; <paramref name="view"/> is still filled in that case.
    /// </summary>
    public static bool TryExtract(
        MyVoxelBase map,
        Vector3I cell,
        bool[] markedMaterials,
        Vector3D[] markerWorldPositions,
        out OreVoxelCell view,
        out uint[] faces,
        out int voxelCount,
        out double maxCentroidError
    )
    {
        faces = Array.Empty<uint>();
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
        Vector3I readMin = Vector3I.Max(cellMin - Vector3I.One, Vector3I.Zero);
        Vector3I readMax = Vector3I.Min(cellMax + Vector3I.One, storageMax);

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

        var result = new List<uint>(4096);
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

                    if (result.Count >= MaxFacesPerCell)
                        continue;

                    for (int dir = 0; dir < 6; dir++)
                    {
                        Vector3I offset = NeighborOffsets[dir];
                        int nx = dx + offset.X;
                        int ny = dy + offset.Y;
                        int nz = dz + offset.Z;

                        bool same =
                            nx >= 0
                            && nx < readSize.X
                            && ny >= 0
                            && ny < readSize.Y
                            && nz >= 0
                            && nz < readSize.Z
                            && data.Content(nx, ny, nz) > IsoLevel
                            && MaterialAt(data, nx, ny, nz) == material;

                        if (!same)
                            result.Add(PackFace(x, y, z, dir, material));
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

        faces = result.Count == 0 ? Array.Empty<uint>() : result.ToArray();
        return true;
    }

    private static byte MaterialAt(MyStorageData data, int x, int y, int z)
    {
        var position = new Vector3I(x, y, z);
        return data.Material(data.ComputeLinear(ref position));
    }

    // cell(6) | x(5) | y(5) | z(5) | dir(3) | material(8) — the cell index is
    // OR-ed in by the publisher when the scene is composed.
    private static uint PackFace(int x, int y, int z, int dir, byte material) =>
        ((uint)x << 6)
        | ((uint)y << 11)
        | ((uint)z << 16)
        | ((uint)dir << 21)
        | ((uint)material << 24);
}
