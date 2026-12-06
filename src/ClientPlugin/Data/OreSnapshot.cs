using System;
using System.Collections.Generic;
using System.Diagnostics;
using SeXray.Input;
using VRage.Game;
using VRage.Utils;
using VRageMath;

namespace SeXray.Data;

/// <summary>
/// Immutable snapshot of the ore deposits currently registered by the vanilla HUD.
/// Built on the simulation thread from MyHud.OreMarkers only: the plugin never queries
/// voxels itself, so it cannot reveal anything the player's detectors did not scan.
/// </summary>
public sealed class OreSnapshot
{
    public static readonly OreSnapshot Empty = new(Array.Empty<OreDepositView>(), 0, 0);

    public readonly OreDepositView[] Deposits;
    public readonly int RawMaterialCount;
    public readonly int DuplicateCount;

    public int Count => Deposits.Length;

    private OreSnapshot(OreDepositView[] deposits, int rawMaterialCount, int duplicateCount)
    {
        Deposits = deposits;
        RawMaterialCount = rawMaterialCount;
        DuplicateCount = duplicateCount;
    }

    public static OreSnapshot Capture()
    {
        if (!ToggleInput.Enabled)
            return Empty;

        var markers = Sandbox.Game.Gui.MyHud.OreMarkers;
        if (markers == null || !markers.Visible)
            return Empty;

        var deposits = new List<OreDepositView>(64);
        var seen = new HashSet<DepositKey>();
        int rawCount = 0;
        int duplicates = 0;

        foreach (var marker in markers)
        {
            if (marker?.VoxelMap == null)
                continue;

            long voxelId = marker.VoxelMap.EntityId;

            foreach (var material in marker.Materials)
            {
                if (material.Material == null)
                    continue;

                rawCount++;

                var key = new DepositKey(voxelId, marker.CellCoord, material.Material.Index);
                if (!seen.Add(key))
                {
                    duplicates++;
                    continue;
                }

                material.ComputeWorldPosition(marker.VoxelMap, out Vector3D worldPosition);
                deposits.Add(
                    new OreDepositView(
                        worldPosition,
                        OreColors.For(material.Material),
                        OreXraySettings.CellRadius,
                        DepositKey.Hash(key),
                        material.Material.Index,
                        voxelId,
                        marker.CellCoord,
                        marker.DetectorId
                    )
                );
            }
        }

        if (deposits.Count > OreXraySettings.MaxDeposits)
        {
            MyLog.Default.Warning(
                $"{Plugin.Name}: {deposits.Count} deposits found, keeping the first "
                    + $"{OreXraySettings.MaxDeposits}"
            );
            deposits.RemoveRange(
                OreXraySettings.MaxDeposits,
                deposits.Count - OreXraySettings.MaxDeposits
            );
        }

        return new OreSnapshot(deposits.ToArray(), rawCount, duplicates);
    }

    private readonly struct DepositKey : IEquatable<DepositKey>
    {
        private readonly long m_voxelId;
        private readonly Vector3I m_cell;
        private readonly int m_materialIndex;

        public DepositKey(long voxelId, Vector3I cell, int materialIndex)
        {
            m_voxelId = voxelId;
            m_cell = cell;
            m_materialIndex = materialIndex;
        }

        public bool Equals(DepositKey other) =>
            m_voxelId == other.m_voxelId
            && m_cell == other.m_cell
            && m_materialIndex == other.m_materialIndex;

        public override bool Equals(object obj) => obj is DepositKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)(m_voxelId ^ (m_voxelId >> 32));
                hash = hash * 397 ^ m_cell.GetHashCode();
                hash = hash * 397 ^ m_materialIndex;
                return hash;
            }
        }

        /// <summary>Stable per-deposit seed, so a cloud does not reshuffle every frame.</summary>
        public static float Hash(DepositKey key)
        {
            unchecked
            {
                uint hash = 2166136261u;
                hash = (hash ^ (uint)key.m_voxelId) * 16777619u;
                hash = (hash ^ (uint)(key.m_voxelId >> 32)) * 16777619u;
                hash = (hash ^ (uint)key.m_cell.X) * 16777619u;
                hash = (hash ^ (uint)key.m_cell.Y) * 16777619u;
                hash = (hash ^ (uint)key.m_cell.Z) * 16777619u;
                hash = (hash ^ (uint)key.m_materialIndex) * 16777619u;
                return (hash & 0xFFFFFF) / 16777216f;
            }
        }
    }
}

/// <summary>Publishes the latest snapshot to the render thread.</summary>
public static class OreSnapshotPublisher
{
    private static readonly Stopwatch Timer = Stopwatch.StartNew();

    private static volatile OreSnapshot s_current = OreSnapshot.Empty;
    private static long s_lastCaptureMs = -1000;
    private static int s_lastCount = -1;
    private static int s_lastRawCount = -1;

    public static OreSnapshot Current => s_current;

    public static void Update()
    {
        long now = Timer.ElapsedMilliseconds;
        if (now - s_lastCaptureMs < OreXraySettings.SnapshotIntervalMs)
            return;

        s_lastCaptureMs = now;

        var snapshot = OreSnapshot.Capture();

        if (snapshot.Count != s_lastCount || snapshot.RawMaterialCount != s_lastRawCount)
        {
            s_lastCount = snapshot.Count;
            s_lastRawCount = snapshot.RawMaterialCount;
            MyLog.Default.WriteLine(
                $"{Plugin.Name}: snapshot {snapshot.Count} volumes from "
                    + $"{snapshot.RawMaterialCount} markers ({snapshot.DuplicateCount} duplicates)"
            );
        }

        s_current = snapshot;
    }

    public static void Clear()
    {
        s_current = OreSnapshot.Empty;
        s_lastCount = -1;
        s_lastRawCount = -1;
    }
}

internal static class OreXraySettings
{
    /// <summary>
    /// The vanilla cell is 32 m, but its ore rarely fills the whole cell. A smaller volume
    /// keeps neighbouring deposits from merging into one screen-filling blanket.
    /// </summary>
    public const float CellRadius = 12f;

    public const int MaxDeposits = 512;

    public const int SnapshotIntervalMs = 100;
}

internal static class OreColors
{
    private static readonly Vector4 Fallback = Parse("#888888");

    private static readonly Dictionary<string, Vector4> ByOre = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Iron"] = Parse("#C0703C"),
        ["Cobalt"] = Parse("#2D5BD0"),
        ["Nickel"] = Parse("#9BBF4A"),
        ["Silicon"] = Parse("#B9C2C9"),
        ["Gold"] = Parse("#D4AF37"),
        ["Silver"] = Parse("#C8C8C8"),
        ["Platinum"] = Parse("#B9A7C9"),
        ["Uranium"] = Parse("#3FBF5F"),
        ["Magnesium"] = Parse("#D0D0D0"),
        ["Ice"] = Parse("#9FD8F0"),
        ["Stone"] = Parse("#888888"),
    };

    public static Vector4 For(MyVoxelMaterialDefinition material)
    {
        if (material == null)
            return Fallback;

        if (ByOre.TryGetValue(material.MinedOre ?? string.Empty, out var color))
            return color;

        if (ByOre.TryGetValue(material.MaterialTypeName ?? string.Empty, out color))
            return color;

        return Fallback;
    }

    private static Vector4 Parse(string hex)
    {
        int rgb = int.Parse(hex.Substring(1), System.Globalization.NumberStyles.HexNumber);
        return new Vector4(
            ((rgb >> 16) & 0xFF) / 255f,
            ((rgb >> 8) & 0xFF) / 255f,
            (rgb & 0xFF) / 255f,
            1f
        );
    }
}
