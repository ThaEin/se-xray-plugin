using System;
using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.Game.Entities;
using Sandbox.Game.Gui;
using Sandbox.Game.World;
using SeXray.Input;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Utils;
using VRage.Voxels;
using VRageMath;

namespace SeXray.Data;

/// <summary>
/// Maintains a cache of extracted 32 m cells and publishes an immutable
/// <see cref="OreVoxelScene"/> for the render thread. Runs on the simulation
/// thread; voxels are read only inside cells already reported by a detector and
/// only for the materials reported for those cells.
/// </summary>
public static class OreVoxelPublisher
{
    private const int MaxCells = OreVoxelScene.MaxCells;
    private const int UpdateIntervalMs = 100;
    private const int ExtractionBudgetMs = 8;

    private static readonly Stopwatch Timer = Stopwatch.StartNew();
    private static readonly Dictionary<CellKey, Group> Groups = new();
    private static readonly Dictionary<CellKey, CachedCell> Cache = new();
    private static readonly List<Group> Candidates = new(MaxCells);
    private static readonly List<Group> Selected = new(MaxCells);
    private static readonly List<CachedCell> Included = new(MaxCells);
    private static readonly List<CellKey> ToRemove = new(16);
    private static readonly List<long> ToRemoveMaps = new(16);
    private static readonly Dictionary<long, MyVoxelBase> SubscribedMaps = new();
    private static readonly HashSet<long> DirtyMaps = new();
    private static readonly HashSet<long> DetectorIds = new();
    private static readonly object DirtyLock = new();

    private static readonly Vector4[] PaletteColors = new Vector4[256];
    private static readonly bool[] PaletteKnown = new bool[256];
    private static Vector4[] s_palette = OreVoxelScene.DefaultPalette;
    private static bool s_paletteDirty;

    private static CachedCell[] s_lastSequence = Array.Empty<CachedCell>();
    private static byte[] s_lastVoxels = Array.Empty<byte>();
    private static int s_version;
    private static long s_lastUpdateMs = -1000;
    private static string s_lastLog;

    private static volatile OreVoxelScene s_scene = OreVoxelScene.Empty;

    public static OreVoxelScene Current => s_scene;

    public static void Update()
    {
        long now = Timer.ElapsedMilliseconds;
        if (now - s_lastUpdateMs < UpdateIntervalMs)
            return;
        s_lastUpdateMs = now;

        if (!ToggleInput.Enabled)
        {
            s_scene = OreVoxelScene.Empty;
            return;
        }

        var markers = MyHud.OreMarkers;
        if (markers == null || !markers.Visible)
        {
            s_scene = OreVoxelScene.Empty;
            return;
        }

        PruneSubscribedMaps();
        InvalidateDirtyMaps();
        CollectGroups(markers);
        SelectNearestCells();
        PruneCache();
        ExtractSelected();
        PublishScene();
    }

    public static void Clear()
    {
        s_scene = OreVoxelScene.Empty;
        Cache.Clear();
        Groups.Clear();
        s_lastSequence = Array.Empty<CachedCell>();
        s_lastVoxels = Array.Empty<byte>();
        s_version = 0;
        s_lastLog = null;
        s_lastUpdateMs = -1000;

        foreach (var map in SubscribedMaps.Values)
            map.RangeChanged -= OnRangeChanged;
        SubscribedMaps.Clear();

        lock (DirtyLock)
            DirtyMaps.Clear();
    }

    private static void CollectGroups(MyHudOreMarkers markers)
    {
        foreach (var group in Groups.Values)
        {
            group.Seen = false;
            Array.Clear(group.Materials, 0, group.Materials.Length);
        }

        DetectorIds.Clear();

        foreach (var marker in markers)
        {
            if (marker?.VoxelMap == null || marker.VoxelMap.Closed || marker.VoxelMap.MarkedForClose)
                continue;

            if (marker.DetectorId != 0 && DetectorIds.Count < OreVoxelScene.MaxDetectors)
                DetectorIds.Add(marker.DetectorId);

            var key = new CellKey(marker.VoxelMap.EntityId, marker.CellCoord);
            if (!Groups.TryGetValue(key, out var group) || !ReferenceEquals(group.Map, marker.VoxelMap))
            {
                // Loading a save in the same process restores entity ids but
                // creates new voxel map objects, so a group kept from the
                // previous session would still point at a closed map and never
                // see its terrain changes. Rebuild it from the current object.
                Groups.Remove(key);
                Cache.Remove(key);
                group = new Group(key, marker.VoxelMap);
                Groups.Add(key, group);
                EnsureSubscribed(marker.VoxelMap);
            }

            group.Seen = true;

            foreach (var data in marker.Materials)
            {
                if (data.Material == null)
                    continue;

                int material = data.Material.Index;
                if (material < 0 || material >= 256)
                    continue;

                if (!group.Materials[material])
                {
                    group.Materials[material] = true;
                    data.ComputeWorldPosition(marker.VoxelMap, out Vector3D worldPosition);
                    group.MarkerPositions[material] = worldPosition;

                    if (!group.HasRepresentative)
                    {
                        group.Representative = worldPosition;
                        group.HasRepresentative = true;
                    }

                    RegisterPalette(data.Material);
                }
            }
        }

        ToRemove.Clear();
        foreach (var pair in Groups)
        {
            if (!pair.Value.Seen)
                ToRemove.Add(pair.Key);
        }

        foreach (var key in ToRemove)
            Groups.Remove(key);
    }

    private static void SelectNearestCells()
    {
        Vector3D reference = GetReferencePosition();
        Candidates.Clear();

        foreach (var group in Groups.Values)
        {
            if (!group.Seen)
                continue;

            Vector3D point = group.HasRepresentative
                ? group.Representative
                : group.Map.PositionComp.GetPosition();
            Vector3D delta = point - reference;
            group.DistanceSq = delta.LengthSquared();
            Candidates.Add(group);
        }

        Candidates.Sort(static (a, b) => a.DistanceSq.CompareTo(b.DistanceSq));

        Selected.Clear();
        int count = Math.Min(Candidates.Count, MaxCells);
        for (int i = 0; i < count; i++)
            Selected.Add(Candidates[i]);

        // Stable order across frames: voxel grids are rebuilt only when this
        // sequence of cached cells changes, not when the player moves.
        Selected.Sort(static (a, b) => a.Key.CompareTo(b.Key));
    }

    private static void PruneCache()
    {
        ToRemove.Clear();
        foreach (var key in Cache.Keys)
        {
            bool selected = false;
            for (int i = 0; i < Selected.Count; i++)
            {
                if (Selected[i].Key.Equals(key))
                {
                    selected = true;
                    break;
                }
            }

            if (!selected)
                ToRemove.Add(key);
        }

        foreach (var key in ToRemove)
            Cache.Remove(key);
    }

    private static void ExtractSelected()
    {
        long start = Timer.ElapsedMilliseconds;

        for (int i = 0; i < Selected.Count; i++)
        {
            var group = Selected[i];

            if (Cache.TryGetValue(group.Key, out var cached) && cached.Matches(group))
                continue;

            if (Timer.ElapsedMilliseconds - start >= ExtractionBudgetMs)
                break;

            byte[] voxels;
            int voxelCount;
            bool failed = false;

            try
            {
                if (!OreVoxelExtractor.TryExtract(
                        group.Map,
                        group.Key.Cell,
                        group.Materials,
                        group.MarkerPositions,
                        out _,
                        out voxels,
                        out voxelCount,
                        out _
                    ))
                {
                    voxels = Array.Empty<byte>();
                    voxelCount = 0;
                    failed = true;
                }
            }
            catch (Exception e)
            {
                // Keep the plugin alive; an unreadable cell is simply not drawn.
                voxels = Array.Empty<byte>();
                voxelCount = 0;
                failed = true;
                MyLog.Default.Error(
                    $"{Plugin.Name}: failed to extract voxel cell {group.Key.Cell}: {e.Message}"
                );
            }

            Cache[group.Key] = new CachedCell(
                group.Key,
                group.Map,
                group.Materials,
                voxels,
                voxelCount,
                failed,
                Timer.ElapsedMilliseconds + 2_000
            );
        }
    }

    private static void PublishScene()
    {
        Included.Clear();
        int totalVoxels = 0;

        for (int i = 0; i < Selected.Count; i++)
        {
            if (!Cache.TryGetValue(Selected[i].Key, out var cached))
                continue;
            if (cached.Voxels.Length == 0 || cached.VoxelCount == 0)
                continue;

            Included.Add(cached);
            totalVoxels += cached.VoxelCount;
        }

        if (Included.Count == 0)
        {
            s_scene = OreVoxelScene.Empty;
            s_lastSequence = Array.Empty<CachedCell>();
            s_lastVoxels = Array.Empty<byte>();
            return;
        }

        if (s_paletteDirty)
        {
            var palette = new Vector4[OreVoxelScene.PaletteSize];
            Array.Copy(s_palette, palette, palette.Length);
            for (int i = 0; i < PaletteColors.Length; i++)
            {
                if (PaletteKnown[i])
                    palette[i] = PaletteColors[i];
            }

            s_palette = palette;
            s_paletteDirty = false;
        }

        var cells = new OreVoxelCell[Included.Count];
        for (int i = 0; i < Included.Count; i++)
            OreVoxelExtractor.GetCellView(Included[i].Map, Included[i].Key.Cell, out cells[i]);

        bool sameSequence = SameSequence(Included);
        byte[] voxels;
        if (sameSequence)
        {
            voxels = s_lastVoxels;
        }
        else
        {
            voxels = BuildVoxels(Included);
            s_lastVoxels = voxels;
            s_lastSequence = Included.ToArray();
            s_version++;
        }

        var detectors = new Vector3D[DetectorIds.Count];
        int detectorCount = 0;
        foreach (long detectorId in DetectorIds)
        {
            if (MyEntities.TryGetEntityById(detectorId, out MyEntity detector) &&
                detector?.PositionComp != null)
            {
                detectors[detectorCount++] = detector.PositionComp.GetPosition();
            }
        }

        if (detectorCount != detectors.Length)
            Array.Resize(ref detectors, detectorCount);

        s_scene = new OreVoxelScene(cells, voxels, detectors, s_palette, s_version, totalVoxels);

        string summary = $"voxel scene {cells.Length} cells, {totalVoxels} voxels";
        if (summary != s_lastLog)
        {
            s_lastLog = summary;
            MyLog.Default.WriteLine($"{Plugin.Name}: {summary}");
        }
    }

    private static bool SameSequence(List<CachedCell> included)
    {
        if (included.Count != s_lastSequence.Length)
            return false;

        for (int i = 0; i < included.Count; i++)
        {
            if (!ReferenceEquals(included[i], s_lastSequence[i]))
                return false;
        }

        return true;
    }

    private static byte[] BuildVoxels(List<CachedCell> included)
    {
        var voxels = new byte[included.Count * OreVoxelScene.VoxelsPerCell];
        int offset = 0;

        for (int i = 0; i < included.Count; i++)
        {
            Array.Copy(included[i].Voxels, 0, voxels, offset, OreVoxelScene.VoxelsPerCell);
            offset += OreVoxelScene.VoxelsPerCell;
        }

        return voxels;
    }

    private static Vector3D GetReferencePosition()
    {
        var session = MySession.Static;
        var character = session?.LocalCharacter;
        if (character != null)
            return character.PositionComp.GetPosition();

        return Vector3D.Zero;
    }

    private static void RegisterPalette(MyVoxelMaterialDefinition definition)
    {
        int index = definition.Index;
        if (index < 0 || index >= 256 || PaletteKnown[index])
            return;

        PaletteKnown[index] = true;
        PaletteColors[index] = OreColors.For(definition);
        s_paletteDirty = true;
    }

    private static void EnsureSubscribed(MyVoxelBase map)
    {
        if (SubscribedMaps.TryGetValue(map.EntityId, out var subscribed))
        {
            if (ReferenceEquals(subscribed, map))
                return;

            // Entity ids come from the save, so after a world reload the
            // dictionary may still hold the previous session's object. Its
            // events were dropped together with that session, so the new
            // object has to be subscribed instead.
            if (subscribed != null)
                subscribed.RangeChanged -= OnRangeChanged;
            SubscribedMaps.Remove(map.EntityId);
        }

        SubscribedMaps.Add(map.EntityId, map);
        map.RangeChanged += OnRangeChanged;
    }

    // Closed maps keep their storages alive through the dictionary otherwise;
    // they are also the entries that block re-subscription after a world reload.
    private static void PruneSubscribedMaps()
    {
        if (SubscribedMaps.Count == 0)
            return;

        ToRemoveMaps.Clear();
        foreach (var pair in SubscribedMaps)
        {
            var map = pair.Value;
            if (map == null || map.Closed || map.MarkedForClose)
                ToRemoveMaps.Add(pair.Key);
        }

        foreach (long id in ToRemoveMaps)
        {
            if (SubscribedMaps.TryGetValue(id, out var map) && map != null)
                map.RangeChanged -= OnRangeChanged;
            SubscribedMaps.Remove(id);
        }
    }

    private static void OnRangeChanged(
        MyVoxelBase map,
        Vector3I min,
        Vector3I max,
        MyStorageDataTypeFlags changedData
    )
    {
        lock (DirtyLock)
            DirtyMaps.Add(map.EntityId);
    }

    private static void InvalidateDirtyMaps()
    {
        if (DirtyMaps.Count == 0)
            return;

        var dirty = new List<long>();
        lock (DirtyLock)
        {
            dirty.AddRange(DirtyMaps);
            DirtyMaps.Clear();
        }

        if (dirty.Count == 0)
            return;

        ToRemove.Clear();
        foreach (var key in Cache.Keys)
        {
            if (dirty.Contains(key.VoxelId))
                ToRemove.Add(key);
        }

        foreach (var key in ToRemove)
            Cache.Remove(key);
    }

    private readonly struct CellKey : IEquatable<CellKey>, IComparable<CellKey>
    {
        public readonly long VoxelId;
        public readonly Vector3I Cell;

        public CellKey(long voxelId, Vector3I cell)
        {
            VoxelId = voxelId;
            Cell = cell;
        }

        public bool Equals(CellKey other) => VoxelId == other.VoxelId && Cell == other.Cell;

        public override bool Equals(object obj) => obj is CellKey other && Equals(other);

        public override int GetHashCode() =>
            unchecked((int)(VoxelId ^ (VoxelId >> 32)) * 397 ^ Cell.GetHashCode());

        public int CompareTo(CellKey other)
        {
            int result = VoxelId.CompareTo(other.VoxelId);
            if (result != 0)
                return result;
            result = Cell.X.CompareTo(other.Cell.X);
            if (result != 0)
                return result;
            result = Cell.Y.CompareTo(other.Cell.Y);
            return result != 0 ? result : Cell.Z.CompareTo(other.Cell.Z);
        }
    }

    private sealed class Group
    {
        public readonly CellKey Key;
        public readonly MyVoxelBase Map;
        public readonly bool[] Materials = new bool[256];
        public readonly Vector3D[] MarkerPositions = new Vector3D[256];
        public bool Seen;
        public bool HasRepresentative;
        public Vector3D Representative;
        public double DistanceSq;

        public Group(CellKey key, MyVoxelBase map)
        {
            Key = key;
            Map = map;
        }
    }

    private sealed class CachedCell
    {
        public readonly MyVoxelBase Map;
        public readonly CellKey Key;
        public readonly bool[] Materials;
        public readonly byte[] Voxels;
        public readonly int VoxelCount;
        public readonly bool Failed;
        public readonly long RetryAtMs;

        public CachedCell(
            CellKey key,
            MyVoxelBase map,
            bool[] materials,
            byte[] voxels,
            int voxelCount,
            bool failed,
            long retryAtMs
        )
        {
            Key = key;
            Map = map;
            Materials = (bool[])materials.Clone();
            Voxels = voxels;
            VoxelCount = voxelCount;
            Failed = failed;
            RetryAtMs = retryAtMs;
        }

        public bool Matches(Group group)
        {
            if (!ReferenceEquals(Map, group.Map))
                return false;

            for (int i = 0; i < Materials.Length; i++)
            {
                if (Materials[i] != group.Materials[i])
                    return false;
            }

            // A transient storage failure is retried after a short delay.
            if (Failed && Timer.ElapsedMilliseconds < RetryAtMs)
                return true;

            return !Failed;
        }
    }
}
