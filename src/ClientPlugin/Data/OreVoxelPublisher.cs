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

    // Terrain edits are reported by voxel coordinate; anything beyond this is
    // clamped so a bogus range cannot make the dirty test walk a huge box.
    private const int MaxDirtyCellCoord = 1 << 20;

    private static readonly Stopwatch Timer = Stopwatch.StartNew();
    private static readonly Dictionary<CellKey, Group> Groups = new();
    private static readonly Dictionary<CellKey, CachedCell> Cache = new();
    private static readonly List<Group> Candidates = new(MaxCells);
    private static readonly List<Group> Selected = new(MaxCells);
    private static readonly List<Group> Pending = new(MaxCells);
    private static readonly List<CachedCell> Included = new(MaxCells);
    private static readonly List<CellKey> ToRemove = new(16);
    private static readonly List<long> ToRemoveMaps = new(16);
    private static readonly Dictionary<long, MyVoxelBase> SubscribedMaps = new();
    private static readonly Dictionary<long, DirtyRange> DirtyRanges = new();
    private static readonly HashSet<long> DetectorIds = new();
    private static readonly object DirtyLock = new();

    private static readonly Vector4[] PaletteColors = new Vector4[256];
    private static readonly bool[] PaletteKnown = new bool[256];
    private static Vector4[] s_palette = OreVoxelScene.DefaultPalette;
    private static bool s_paletteDirty;

    private static CachedCell[] s_lastSequence = Array.Empty<CachedCell>();
    private static int[] s_lastVersions = Array.Empty<int>();
    private static byte[] s_lastVoxels = Array.Empty<byte>();
    private static int s_version;
    private static int s_structureVersion;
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
        ApplyDirtyRanges();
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
        s_lastVersions = Array.Empty<int>();
        s_lastVoxels = Array.Empty<byte>();
        s_version = 0;
        s_structureVersion = 0;
        s_lastLog = null;
        s_lastUpdateMs = -1000;

        foreach (var map in SubscribedMaps.Values)
            map.RangeChanged -= OnRangeChanged;
        SubscribedMaps.Clear();

        lock (DirtyLock)
            DirtyRanges.Clear();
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

                if (group.Materials[material])
                    continue;

                group.Materials[material] = true;

                if (!group.HasRepresentative)
                {
                    data.ComputeWorldPosition(marker.VoxelMap, out Vector3D worldPosition);
                    group.Representative = worldPosition;
                    group.HasRepresentative = true;
                }

                RegisterPalette(data.Material);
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
        Pending.Clear();

        for (int i = 0; i < Selected.Count; i++)
        {
            Group group = Selected[i];
            if (Cache.TryGetValue(group.Key, out CachedCell cached) && cached.Matches(group))
                continue;

            Pending.Add(group);
        }

        if (Pending.Count == 0)
            return;

        // The nearest cells are the ones the player is looking at, so they are
        // refreshed first when an edit invalidates more cells than one update
        // can re-read. Cells missing from the cache come along for the ride.
        Pending.Sort(static (a, b) => a.DistanceSq.CompareTo(b.DistanceSq));

        long start = Timer.ElapsedMilliseconds;

        for (int i = 0; i < Pending.Count; i++)
        {
            if (Timer.ElapsedMilliseconds - start >= ExtractionBudgetMs)
                break;

            Group group = Pending[i];
            byte[] voxels;
            int voxelCount;
            bool failed = false;

            try
            {
                if (!OreVoxelExtractor.TryExtract(
                        group.Map,
                        group.Key.Cell,
                        group.Materials,
                        out _,
                        out voxels,
                        out voxelCount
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

            if (Cache.TryGetValue(group.Key, out CachedCell cached))
            {
                // The cell keeps its previous voxels until the new ones are in,
                // so a terrain edit never blanks a cell that is on screen.
                if (failed)
                    cached.MarkFailed(Timer.ElapsedMilliseconds + 2_000);
                else
                    cached.Apply(group.Materials, voxels, voxelCount);
            }
            else
            {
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
            s_lastVersions = Array.Empty<int>();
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

        byte[] voxels;
        int[] changedIndices;

        if (SameSequence(Included))
        {
            // Same cells in the same order: patch the changed ones in place
            // instead of rebuilding the whole array.
            voxels = s_lastVoxels;
            changedIndices = UpdateChangedCells(Included);

            if (changedIndices.Length > 0)
                s_version++;
        }
        else
        {
            voxels = BuildVoxels(Included);
            s_lastVoxels = voxels;
            s_lastSequence = Included.ToArray();
            s_lastVersions = new int[Included.Count];
            for (int i = 0; i < Included.Count; i++)
                s_lastVersions[i] = Included[i].ContentVersion;

            changedIndices = null;
            s_version++;
            s_structureVersion++;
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

        s_scene = new OreVoxelScene(
            cells,
            voxels,
            detectors,
            s_palette,
            s_version,
            totalVoxels,
            s_structureVersion,
            changedIndices
        );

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

    /// <summary>
    /// Copies the cells whose content changed since the last publish into
    /// <see cref="s_lastVoxels"/> and returns their indices, or an empty array
    /// when nothing changed. Only valid for an unchanged cell sequence.
    /// </summary>
    private static int[] UpdateChangedCells(List<CachedCell> included)
    {
        int changedCount = 0;
        for (int i = 0; i < included.Count; i++)
        {
            if (included[i].ContentVersion != s_lastVersions[i])
                changedCount++;
        }

        if (changedCount == 0)
            return Array.Empty<int>();

        var changed = new int[changedCount];
        int index = 0;

        for (int i = 0; i < included.Count; i++)
        {
            if (included[i].ContentVersion == s_lastVersions[i])
                continue;

            s_lastVersions[i] = included[i].ContentVersion;
            Array.Copy(
                included[i].Voxels,
                0,
                s_lastVoxels,
                i * OreVoxelScene.VoxelsPerCell,
                OreVoxelScene.VoxelsPerCell
            );
            changed[index++] = i;
        }

        return changed;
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
        // Storage voxel coordinates to cell coordinates, with one cell of
        // margin. Only the cells the edit can touch are re-read, so drilling or
        // replicated edits do not throw away the rest of the map.
        Vector3I cellMin = ClampCell((min >> OreVoxelExtractor.CellShift) - Vector3I.One);
        Vector3I cellMax = ClampCell((max >> OreVoxelExtractor.CellShift) + Vector3I.One);

        lock (DirtyLock)
        {
            if (DirtyRanges.TryGetValue(map.EntityId, out DirtyRange range))
            {
                DirtyRanges[map.EntityId] = new DirtyRange(
                    Vector3I.Min(range.Min, cellMin),
                    Vector3I.Max(range.Max, cellMax)
                );
                return;
            }

            DirtyRanges.Add(map.EntityId, new DirtyRange(cellMin, cellMax));
        }
    }

    private static Vector3I ClampCell(Vector3I cell)
    {
        return new Vector3I(
            Math.Clamp(cell.X, -MaxDirtyCellCoord, MaxDirtyCellCoord),
            Math.Clamp(cell.Y, -MaxDirtyCellCoord, MaxDirtyCellCoord),
            Math.Clamp(cell.Z, -MaxDirtyCellCoord, MaxDirtyCellCoord)
        );
    }

    /// <summary>
    /// Marks the cached cells touched by the terrain edits reported since the
    /// last update. The cells keep their contents until they are re-read, so
    /// the overlay does not blink while the player is digging.
    /// </summary>
    private static void ApplyDirtyRanges()
    {
        if (DirtyRanges.Count == 0)
            return;

        List<KeyValuePair<long, DirtyRange>> ranges;
        lock (DirtyLock)
        {
            if (DirtyRanges.Count == 0)
                return;

            ranges = new List<KeyValuePair<long, DirtyRange>>(DirtyRanges);
            DirtyRanges.Clear();
        }

        foreach (KeyValuePair<long, DirtyRange> range in ranges)
        {
            foreach (CachedCell cached in Cache.Values)
            {
                if (cached.Key.VoxelId != range.Key)
                    continue;

                if (!IsCellInside(cached.Key.Cell, range.Value))
                    continue;

                cached.Dirty = true;
            }
        }
    }

    private static bool IsCellInside(Vector3I cell, DirtyRange range)
    {
        return cell.X >= range.Min.X
            && cell.X <= range.Max.X
            && cell.Y >= range.Min.Y
            && cell.Y <= range.Max.Y
            && cell.Z >= range.Min.Z
            && cell.Z <= range.Max.Z;
    }

    private readonly struct DirtyRange
    {
        public readonly Vector3I Min;
        public readonly Vector3I Max;

        public DirtyRange(Vector3I min, Vector3I max)
        {
            Min = min;
            Max = max;
        }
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
        public readonly CellKey Key;
        public readonly MyVoxelBase Map;

        // Contents are replaced only once the new grid has been read, which is
        // what keeps a cell on screen while it is being re-extracted.
        public byte[] Voxels;
        public int VoxelCount;
        public bool[] Materials;
        public bool Dirty;
        public bool Failed;
        public long RetryAtMs;

        // Bumped on every successful extraction, so the publisher can rebuild
        // and upload only the cells that actually changed.
        public int ContentVersion;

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
            ContentVersion = failed ? 0 : 1;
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

            if (Dirty)
                return false;

            if (!Failed)
                return true;

            // A transient storage failure is retried after a short delay.
            return Timer.ElapsedMilliseconds < RetryAtMs;
        }

        public void Apply(bool[] materials, byte[] voxels, int voxelCount)
        {
            Materials = (bool[])materials.Clone();
            Voxels = voxels;
            VoxelCount = voxelCount;
            Dirty = false;
            Failed = false;
            RetryAtMs = 0;
            ContentVersion++;
        }

        public void MarkFailed(long retryAtMs)
        {
            Dirty = false;
            Failed = true;
            RetryAtMs = retryAtMs;
        }
    }
}
