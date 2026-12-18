// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Client-owned spatial index shared by all views of a grid.
    /// First access reads the layer's containment membership once; occupied
    /// cells are sorted lazily for deterministic enumeration. Point queries are O(1)
    /// dictionary hits. Invalidation is value-change-event
    /// driven: every value id the build consulted (grid row, Children list,
    /// link rows, containment list values, placement rows and their Cell
    /// children, object rows, ...) is recorded as a dependency, and a write
    /// to any of them — including the membership-change notification a
    /// containerId-carrying row raises for its container — drops the layer
    /// index for a lazy rebuild. An object's Position write goes through the
    /// placement API instead, which patches only the moved footprint and its
    /// projected tiles (see <see cref="ObjectMove.Prepare"/>). A leaf write
    /// to an Enabled or nested Position a carried link flattens through
    /// re-flattens its layers through <see cref="InvalidateLeaf"/>.
    /// </summary>
    internal sealed partial class NeoTileGridLookupCache : IDisposable
    {
        private static readonly IReadOnlyList<NeoTilePlacementRecord> EmptyTileRecords =
            Array.Empty<NeoTilePlacementRecord>();
        private static readonly IReadOnlyList<NeoObjectPlacementRecord> EmptyObjectRecords =
            Array.Empty<NeoObjectPlacementRecord>();

        internal NeoTileGridLifecycle? Lifecycle;
        private readonly NeoReadOnlyTileGridPrimitive primitive;
        private readonly Dictionary<string, TileLayerIndex> tileLayers = new();
        // The tile layers recent cell queries resolved, matched by id
        // reference: a query probes every layer once per cell, and hashing a
        // layer id costs more than the probe. Cleared whenever an index drops.
        private const int RecentTileLayerCount = 8;
        private readonly string?[] recentTileLayerIds = new string?[RecentTileLayerCount];
        private readonly TileLayerIndex?[] recentTileLayers = new TileLayerIndex?[RecentTileLayerCount];
        private int nextRecentTileLayer;
        private readonly Dictionary<string, ObjectLayerIndex> objectLayers = new();
        private readonly Dictionary<string, TileLayerIndex> changedTileLayers = new();
        private readonly Dictionary<string, ObjectLayerIndex> changedObjectLayers = new();
        private readonly HashSet<string> knownTileLayers = new();
        private readonly HashSet<string> knownObjectLayers = new();
        private readonly Dictionary<string, HashSet<Vector2Int>> convertedTileCells = new();
        private event Action<NeoTileGridChangedArgs>? Changed;
        // Layer ids follow the grid's link rows, which only a structural write
        // or a partition change can alter. Resolving them walks every link row,
        // so a per-frame object move must not repeat that walk.
        private IReadOnlyList<string>? objectLayerIds;
        private IReadOnlyList<string>? tileLayerIds;

        internal NeoReadOnlyTileGridPrimitive Primitive => primitive;

        /// <summary>Changes whenever an object layer's index may be dropped, so a holder of indexes refetches them.</summary>
        internal int ObjectLayersVersion
        {
            get; private set;
        }

        // Any index that may be dropped may also be rebuilt with other
        // objects, so the client forgets which objects are placed. A plan
        // commit drops this way even when no object layer read its rows: the
        // layer list itself may have changed. The next write per object
        // reprobes, a few dictionary lookups.
        private void DropObjectLayers()
        {
            ObjectLayersVersion++;
            primitive.Client.ForgetObjectPlacements();
        }
        internal IReadOnlyList<string> ObjectLayerIds => objectLayerIds ??= primitive.ResolveObjectLayerIds();
        internal IReadOnlyList<string> TileLayerIds => tileLayerIds ??= primitive.ResolveTileLayerIds();

        public NeoTileGridLookupCache(NeoClient client, string gridValueId)
        {
            primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, gridValueId);
            primitive.PlacementGraphRetention = NeoPlacementGraphRetention.Committed;
            client.OnWritableValuesPublished += InvalidatePublishedValues;
            client.OnWritableValuesChanged += NotifyPublishedValues;
            client.OnValuePartitionChanged += HandleValuePartitionChanged;
        }

        public IDisposable Subscribe(Action<NeoTileGridChangedArgs> handler)
        {
            Changed += handler;
            return new NeoDisposableSubscription(() => Changed -= handler);
        }

        public void NotifyChanged(NeoTileGridChangedArgs args)
        {
            primitive.Client.ScriptGridQueries.NotifyChanged(args);
            Changed?.Invoke(args);
        }

        public void Dispose()
        {
            primitive.Client.OnWritableValuesPublished -= InvalidatePublishedValues;
            primitive.Client.OnWritableValuesChanged -= NotifyPublishedValues;
            primitive.Client.OnValuePartitionChanged -= HandleValuePartitionChanged;
            Changed = null;
            additions.Clear();
            loadedInputs.Clear();
            tileLayers.Clear();
            ForgetRecentTileLayers();
            objectLayers.Clear();
            DropObjectLayers();
            changedTileLayers.Clear();
            changedObjectLayers.Clear();
            knownTileLayers.Clear();
            knownObjectLayers.Clear();
            convertedTileCells.Clear();
            refreshedObjects?.Clear();
            primitive.ForgetPlacementGraph();
            objectLayerIds = null;
            tileLayerIds = null;
        }

        // ------------------------------------------------------------------
        // Tile layer access.
        // ------------------------------------------------------------------

        public IReadOnlyList<NeoTilePlacementRecord> TileRecords(string layerId) =>
            GetTileLayerIndex(layerId).Records;

        internal NeoTilePlacementRecord? TileRecord(string layerId, string placementValueId)
        {
            var index = GetTileLayerIndex(layerId);
            if (!index.FirstRecordIndexByPlacementId.TryGetValue(placementValueId, out int slot))
                return null;
            if (index.AdditionalRecordIndicesByPlacementId.ContainsKey(placementValueId))
                throw new NeoScript.NSGetterRuntimeError($"Placed tile '{placementValueId}' has ambiguous grid ownership.");
            return index.Records[slot];
        }

        internal NeoTilePlacementRecord? TileInstanceRecord(string layerId, string instanceId) =>
            ExactTileInstanceRecord(layerId, instanceId) ?? TileRecord(layerId, instanceId);

        internal NeoTilePlacementRecord? ExactTileInstanceRecord(string layerId, string instanceId)
        {
            var index = GetTileLayerIndex(layerId);
            return index.RecordIndicesByInstanceId.TryGetValue(instanceId, out int slot)
                ? index.Records[slot] : null;
        }

        public IReadOnlyList<List<NeoTilePlacementRecord>> TileCandidatesInCellOrder(
            string layerId) =>
            GetTileLayerIndex(layerId).CandidatesInCellOrder;

        // The visible cell index covers replacement only for an enabled,
        // fully indexed link. Avoid building a layer just to edit one tile.
        internal bool CoversTileLink(string layerId, string linkId, string listId, Vector2Int origin) =>
            tileLayers.TryGetValue(layerId, out var layer) && !layer.SkippedEntries
            && primitive.Client.UnobservedPlacementGraph(primitive.GridValueId) is { } graph
            && graph.Nodes.TryGetValue(linkId, out var node) && node.Enabled && node.Cell == origin
            && node.Link is { IsTileLink: true } link && link.LayerId == layerId && link.ListValueId == listId;

        // Reads sort by drawing priority. Replacement follows placement
        // order and only removes tiles belonging to the selected link.
        internal IReadOnlyList<NeoTilePlacementRecord> TilesForReplacement(string layerId, string linkId, Vector2Int cell)
        {
            var entries = TileCandidatesAt(layerId, cell);
            if (entries.Count == 0 || entries.Count == 1 && entries[0].SourceTileLayerLinkId == linkId)
                return entries;
            List<NeoTilePlacementRecord>? matches = null;
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].SourceTileLayerLinkId == linkId)
                    (matches ??= new()).Add(entries[i]);
            if (matches is null)
                return EmptyTileRecords;
            matches.Sort(static (x, y) => x.Order.CompareTo(y.Order));
            return matches;
        }

        public IReadOnlyList<NeoTilePlacementRecord> TileCandidatesAt(
            string layerId,
            Vector2Int cell)
        {
            return GetTileLayerIndex(layerId).CandidatesByCell.TryGetValue(cell, out var records)
                ? records
                : EmptyTileRecords;
        }

        // ------------------------------------------------------------------
        // Object layer access.
        // ------------------------------------------------------------------

        public IReadOnlyList<NeoObjectPlacementRecord> ObjectRecords(string layerId) =>
            GetObjectLayerIndex(layerId).Records;

        // A synchronous reader keeps the old list only if an edit interrupts
        // the read. Once the last reader exits, edits can reuse the capacity.
        internal readonly struct LayerRead : IDisposable
        {
            private readonly ObjectLayerIndex index;
            internal readonly List<NeoObjectPlacementRecord> Items;

            internal LayerRead(NeoTileGridLookupCache cache, string layerId)
            {
                index = cache.GetObjectLayerIndex(layerId);
                Items = index.LiveRecords;
                index.Readers++;
            }

            public void Dispose() => index.Readers--;
        }

        internal LayerRead ReadObjects(string layerId) => new(this, layerId);

        internal int ObjectIndex(string layerId, string id) =>
            RankedObjects(layerId).ById.TryGetValue(id, out var record) ? record.Order : -1;

        public NeoObjectPlacementRecord? ObjectRecord(string layerId, string instanceId) =>
            RankedObjects(layerId).ById.TryGetValue(instanceId, out var record) ? record : null;

        // Cell and identity queries on the script path never consume the rank.
        internal NeoObjectPlacementRecord? ObjectPlacement(string layerId, string instanceId) =>
            GetObjectLayerIndex(layerId).ById.TryGetValue(instanceId, out var record) ? record : null;

        internal int ObjectCount(string layerId) => GetObjectLayerIndex(layerId).ById.Count;

        private ObjectLayerIndex RankedObjects(string layerId)
        {
            var index = GetObjectLayerIndex(layerId);
            index.EnsureRanks();
            return index;
        }

        public IReadOnlyList<NeoObjectPlacementRecord> ObjectCandidatesAt(
            string layerId,
            Vector2Int cell)
        {
            return RankedObjects(layerId).CandidatesByCell.TryGetValue(cell, out var records)
                ? records
                : EmptyObjectRecords;
        }

        internal IReadOnlyList<NeoObjectPlacementRecord> PlacementsAt(string layerId, Vector2Int cell)
        {
            return GetObjectLayerIndex(layerId).CandidatesByCell.TryGetValue(cell, out var records)
                ? records
                : EmptyObjectRecords;
        }

        /// <summary>The layer's placements by occupied cell, for a query that probes many cells.</summary>
        internal Dictionary<Vector2Int, List<NeoObjectPlacementRecord>> ObjectCandidatesByCell(string layerId) =>
            RankedObjects(layerId).CandidatesByCell;

        public bool TryGetObjectCandidateAtAny(
            string layerId,
            IReadOnlyList<Vector2Int> cells,
            out NeoObjectPlacementRecord? record,
            out Vector2Int occupiedCell)
        {
            var candidatesByCell = GetObjectLayerIndex(layerId).CandidatesByCell;
            foreach (Vector2Int cell in cells)
            {
                if (!candidatesByCell.TryGetValue(cell, out var candidates)
                    || candidates.Count == 0)
                {
                    continue;
                }
                record = ObjectRecord(layerId, candidates[candidates.Count - 1].InstanceId);
                occupiedCell = cell;
                return true;
            }
            record = null;
            occupiedCell = default;
            return false;
        }

        // ------------------------------------------------------------------
        // Invalidation.
        // ------------------------------------------------------------------

        /// <summary>Grid-level change notifications (mutations, link renderer
        /// projections) invalidate the named layers directly. A dropped layer
        /// diffs no later write, so getters that read this grid re-read it.</summary>
        public void Apply(NeoTileGridChangedArgs args)
        {
            primitive.Client.InvalidateGetterMemoForGrid(primitive.GridValueId);
            PublishInputs();
            var dropped = false;
            foreach (var change in args.TileLayers)
            {
                dropped |= tileLayers.Remove(change.LayerId);
            }
            if (args.TileLayers.Count != 0)
                ForgetRecentTileLayers();
            foreach (var change in args.ObjectLayers)
            {
                dropped |= objectLayers.Remove(change.LayerId);
                DropObjectLayers();
            }
            if (dropped)
                ForgetLoadedInputs();
        }

        // A transaction can retire many virtual defaults together. Keep one
        // larger buffer apart from small queries so they stay cheap to clear.
        private HashSet<string>? bulkChanges;

        private HashSet<string> RentChanges(int count)
        {
            if (count <= 64)
                return primitive.Client.RentIdSet();
            var ids = bulkChanges;
            bulkChanges = null;
            return ids ?? new HashSet<string>(count, StringComparer.Ordinal);
        }

        private void ReturnChanges(HashSet<string> ids, int count)
        {
            if (count <= 64)
                primitive.Client.ReturnIdSet(ids);
            else if (count <= 2048 && bulkChanges is null)
            {
                ids.Clear();
                bulkChanges = ids;
            }
        }

        private void InvalidatePublishedValues(
            IReadOnlyCollection<(NeoValueOwnership ownership, string valueId)> changed,
            NeoWritePlan plan)
        {
            // Bulk removal and deferred retirement both bypass invalidation.
            // Release the removed fields as well as the root in both cases.
            if (plan.RetiredOutsideGrid || plan.ValidatedObjectRemovalGrid == primitive.GridValueId)
            {
                foreach (var row in changed)
                    if (!primitive.Client.IsSharedValue(row.valueId) && (plan.RetiredOutsideGrid
                        || !primitive.Client.HoldsRow(row.valueId)))
                        ForgetPlacementDependency(row.valueId);
                return;
            }
            if (plan.ValidatedObjectSlot is int slot && plan.ObjectInsertion is { } insertion
                && insertion.gridId == primitive.GridValueId)
            {
                primitive.InsertPlacementGraphObject(insertion.listId, insertion.instanceId, slot);
                return;
            }
            if (plan.ValidatedTileConversions is { Count: not 0 } conversions)
            {
                ApplyTileConversions(conversions);
                return;
            }
            HashSet<string> ids = RentChanges(changed.Count);
            try
            {
                foreach (var value in changed)
                    if (plan.UnchangedValueIds?.Contains(value.valueId) != true)
                        ids.Add(value.valueId);
                InvalidateLayers(plan, ids);
            }
            finally
            {
                ReturnChanges(ids, changed.Count);
            }
        }

        private void InvalidateLayers(NeoWritePlan plan, HashSet<string> ids)
        {
            ExcludeRefreshedObjects(plan, ids);
            bool graphChanged = primitive.PlacementGraphDependsOn(ids);
            if (graphChanged)
            {
                primitive.ForgetPlacementGraph();
                objectLayerIds = null;
                tileLayerIds = null;
            }
            if (plan.ValidatedObjectRefreshes is { } refreshes)
                foreach (var refresh in refreshes)
                    if (refresh.GridValueId == primitive.GridValueId)
                        primitive.RefreshPlacementGraphObject(refresh);
            int tileCount = tileLayers.Count;
            int objectCount = objectLayers.Count;
            if (additions.Count != 0)
                foreach (var id in ids)
                    if (additions.ContainsKey(id))
                    {
                        PublishInputs();
                        break;
                    }
            InvalidateDependents(tileLayers, changedTileLayers, ids);
            if (tileCount != tileLayers.Count)
                ForgetRecentTileLayers();
            InvalidateDependents(objectLayers, changedObjectLayers, ids);
            if (graphChanged || objectCount != objectLayers.Count)
                DropObjectLayers();
            KeepRefreshedObjects(plan);
            foreach (string layerId in changedTileLayers.Keys)
                if (plan.PreparedTileLayers is { } preparedTiles
                    && preparedTiles.TryGetValue((primitive.GridValueId, layerId), out var prepared))
                    tileLayers[layerId] = BuildTileLayerIndex(prepared);
            foreach (string layerId in changedObjectLayers.Keys)
                if (plan.PreparedObjectLayers is { } preparedObjects
                    && preparedObjects.TryGetValue((primitive.GridValueId, layerId), out var prepared))
                    objectLayers[layerId] = BuildObjectLayerIndex(prepared.Records, prepared.DependencyIds);
        }

        private void ApplyTileConversions(IReadOnlyList<NeoValidatedTileConversion> conversions)
        {
            foreach (var conversion in conversions)
            {
                if (conversion.GridValueId != primitive.GridValueId
                    || !tileLayers.TryGetValue(conversion.LayerId, out var layer)
                    || !layer.FirstRecordIndexByPlacementId.TryGetValue(conversion.PlacementValueId, out int firstIndex))
                    continue;
                if (!convertedTileCells.TryGetValue(conversion.LayerId, out var cells))
                    convertedTileCells[conversion.LayerId] = cells = new HashSet<Vector2Int>();
                PatchRecord(firstIndex);
                if (layer.AdditionalRecordIndicesByPlacementId.TryGetValue(conversion.PlacementValueId, out var additional))
                    foreach (int index in additional)
                        PatchRecord(index);
                // Old Cell dependencies can remain: a conversion can materialize
                // a default once, but repeated conversions retain that child ID.
                layer.DependencyIds.Add(conversion.NextCellValueId);
                loadedInputs.Add(conversion.NextCellValueId);

                void PatchRecord(int index)
                {
                    var before = layer.Records[index];
                    var after = new NeoTilePlacementRecord(
                        before.InstanceId, before.PlacementValueId, before.Cell,
                        conversion.NextClassId, before.Ownership, before.Order,
                        before.SourceTileLayerLinkId, before.SourceObjectInstanceId,
                        conversion.NextUpdatedAtMs, conversion.NextCellValueId);
                    layer.Records[index] = after;
                    var candidates = layer.CandidatesByCell[before.Cell];
                    candidates[candidates.IndexOf(before)] = after;
                    cells.Add(before.Cell);
                }
            }
            foreach (var pair in convertedTileCells)
                foreach (Vector2Int cell in pair.Value)
                    tileLayers[pair.Key].CandidatesByCell[cell].Sort(CompareLoserToWinner);
        }

        /// <summary>Only this grid's partition can change its owned placements.
        /// Rebuild subscribed baselines on load so a subsequent write still
        /// emits a diff even when no caller has queried the reloaded grid.</summary>
        private void HandleValuePartitionChanged(string mapKey)
        {
            string? gridClassId = primitive.Client.ResolveValueRow(primitive.GridValueId)?.classId;
            if (gridClassId is null || mapKey != NeoClient.MakeWorldPartitionKey(gridClassId))
                return;
            // The getters were all forgotten with the partition; an effect
            // that queried the grid reads its placements again.
            primitive.Client.InvalidateGetterMemoForGrid(primitive.GridValueId);
            primitive.ForgetPlacementGraph();
            objectLayerIds = null;
            tileLayerIds = null;
            additions.Clear();
            loadedInputs.Clear();
            tileLayers.Clear();
            ForgetRecentTileLayers();
            objectLayers.Clear();
            DropObjectLayers();
            changedTileLayers.Clear();
            changedObjectLayers.Clear();
            convertedTileCells.Clear();
            refreshedObjects?.Clear();
            if (Changed is null || !primitive.Client.IsValuePartitionLoaded(mapKey))
                return;
            foreach (string layerId in knownTileLayers)
                GetTileLayerIndex(layerId);
            foreach (string layerId in knownObjectLayers)
                GetObjectLayerIndex(layerId);
        }

        /// <summary>
        /// Whether an object layer's committed index holds
        /// <paramref name="objectId"/>, building each index not yet built, as
        /// <see cref="ObjectMove.Prepare"/> does.
        /// </summary>
        internal bool IndexesObject(string objectId)
        {
            return primitive.PlacementGraph.Nodes.ContainsKey(objectId);
        }

        /// <summary>Whether a built layer index read row <paramref name="valueId"/>.</summary>
        /// <summary>
        /// Whether a committed plan that writes row <paramref name="valueId"/>
        /// forgets the placement graph or what was resolved from it. With no
        /// graph built, every plan drops the layer ids and object layers.
        /// </summary>
        internal bool PlacementGraphReads(string valueId) =>
            primitive.CachedPlacementGraph is { } graph
                ? graph.Dependencies.Contains(valueId)
                : objectLayerIds is not null || tileLayerIds is not null || objectLayers.Count != 0;

        // New placements usually affect one object layer and all current tile
        // layers. Keep that subscription once until layers change. A placement
        // removed before then pays a single removal regardless of layer count.
        private readonly Dictionary<string, (ObjectLayerIndex? objects, bool tiles)> additions = new(StringComparer.Ordinal);
        private readonly HashSet<string> loadedInputs = new(StringComparer.Ordinal);
        private bool rebuildInputs;

        // Layers can share an input. Drop their union with the old indexes
        // and reconstruct it once when a membership check needs it.
        private void ForgetLoadedInputs()
        {
            loadedInputs.Clear();
            rebuildInputs = true;
        }

        private HashSet<string> LoadedInputs
        {
            get
            {
                if (rebuildInputs)
                {
                    foreach (var layer in tileLayers.Values)
                        loadedInputs.UnionWith(layer.DependencyIds);
                    foreach (var layer in objectLayers.Values)
                        loadedInputs.UnionWith(layer.DependencyIds);
                    rebuildInputs = false;
                }
                return loadedInputs;
            }
        }

        private void TrackObjectInput(ObjectLayerIndex index, string id)
        {
            var state = additions.GetValueOrDefault(id);
            if (state.objects == null)
                additions[id] = (index, state.tiles);
            else if (state.objects != index)
            {
                index.DependencyIds.Add(id);
                loadedInputs.Add(id);
            }
        }
        private void TrackTileInput(string id)
        {
            if (tileLayers.Count != 0)
                additions[id] = (additions.GetValueOrDefault(id).objects, true);
        }
        private void TrackTileInputs(HashSet<string> ids)
        {
            if (tileLayers.Count != 0)
                foreach (var id in ids)
                    TrackTileInput(id);
        }

        private void PublishInputs()
        {
            foreach (var entry in additions)
            {
                loadedInputs.Add(entry.Key);
                entry.Value.objects?.DependencyIds.Add(entry.Key);
                if (entry.Value.tiles)
                    foreach (var index in tileLayers.Values)
                        index.DependencyIds.Add(entry.Key);
            }
            additions.Clear();
        }

        internal bool DependsOn(string valueId)
        {
            if (additions.ContainsKey(valueId))
                return true;
            if (!LoadedInputs.Contains(valueId))
                return false;
            foreach (TileLayerIndex layer in tileLayers.Values)
                if (layer.DependencyIds.Contains(valueId))
                    return true;
            foreach (ObjectLayerIndex layer in objectLayers.Values)
                if (layer.DependencyIds.Contains(valueId))
                    return true;
            return false;
        }

        // HashSet.Overlaps takes IEnumerable and boxes an enumerator per layer.
        private static bool Overlaps(HashSet<string> dependencies, HashSet<string> changed)
        {
            foreach (var id in changed)
                if (dependencies.Contains(id))
                    return true;
            return false;
        }

        private void InvalidateDependents<TIndex>(
            Dictionary<string, TIndex> indexes,
            Dictionary<string, TIndex> changedIndexes,
            HashSet<string> valueIds)
            where TIndex : class, ILayerIndex
        {
            List<string>? stale = null;
            foreach (var pair in indexes)
            {
                if (!Overlaps(pair.Value.DependencyIds, valueIds))
                    continue;
                if (stale == null)
                    PublishInputs();
                stale ??= new List<string>();
                stale.Add(pair.Key);
                changedIndexes.TryAdd(pair.Key, pair.Value);
            }
            if (stale is null)
                return;
            foreach (var layerId in stale)
            {
                indexes.Remove(layerId);
            }
            ForgetLoadedInputs();
        }

        /// <summary>
        /// Drops the tile layers whose carried links read a row a runtime
        /// leaf write just replaced: an Enabled, or a Position below the
        /// placed object. A placed object's own Position moves through
        /// <see cref="ObjectMove"/> instead. <see cref="PublishLeaf"/> reports
        /// the re-flattened cells once value notifications have run, the
        /// order a plan commit uses.
        /// </summary>
        internal bool InvalidateLeaf(string valueId)
        {
            foreach (var layer in tileLayers.Values)
            {
                if (!layer.LeafDependencyIds.Contains(valueId))
                    continue;
                primitive.ForgetPlacementGraph();
                PublishInputs();
                InvalidateDependents(tileLayers, changedTileLayers, new HashSet<string> { valueId });
                ForgetRecentTileLayers();
                return true;
            }
            return false;
        }

        internal void PublishLeaf(NeoValueOwnership ownership, string valueId) =>
            NotifyPublishedValues(new[] { (ownership, valueId) });

        /// <summary>
        /// The layer a link on this grid flattens into: a grid link's own
        /// layer, or the tile layer an object-carried link targets.
        /// </summary>
        internal bool TryGetLinkLayer(string linkValueId, out string layerId, out bool isTileLayer)
        {
            if (primitive.ResolveGridLink(linkValueId) is { } link)
            {
                layerId = link.LayerId;
                isTileLayer = link.IsTileLink;
                return true;
            }
            foreach (string tileLayerId in TileLayerIds)
            {
                if (!GetTileLayerIndex(tileLayerId).CarriedLinkIds.Contains(linkValueId))
                    continue;
                layerId = tileLayerId;
                isTileLayer = true;
                return true;
            }
            layerId = "";
            isTileLayer = false;
            return false;
        }

        private void NotifyPublishedValues(
            IReadOnlyCollection<(NeoValueOwnership ownership, string valueId)> changed)
        {
            if (changedTileLayers.Count == 0 && changedObjectLayers.Count == 0 && convertedTileCells.Count == 0
                && refreshedObjects is not { Count: not 0 })
                return;
            HashSet<string> changedIds = RentChanges(changed.Count);
            try
            {
                foreach (var value in changed)
                    changedIds.Add(value.valueId);
                NotifyChangedLayers(changedIds);
            }
            finally
            {
                ReturnChanges(changedIds, changed.Count);
            }
        }

        private void NotifyChangedLayers(HashSet<string> changedIds)
        {
            var tiles = new List<NeoTileLayerChangedArgs>();
            var objects = new List<NeoObjectLayerChangedArgs>();
            foreach (var pair in convertedTileCells)
                tiles.Add(new NeoTileLayerChangedArgs(pair.Key, Array.Empty<Vector2Int>(),
                    new List<Vector2Int>(pair.Value), NeoTileGridChangeSourceKind.Direct, null));
            foreach (var pair in changedTileLayers)
            {
                var next = GetTileLayerIndex(pair.Key);
                var clear = new List<Vector2Int>();
                foreach (var cell in pair.Value.CandidatesByCell.Keys)
                    if (!next.CandidatesByCell.ContainsKey(cell))
                        clear.Add(cell);
                var refresh = new List<Vector2Int>();
                foreach (var cell in next.CandidatesByCell)
                    if (!pair.Value.CandidatesByCell.TryGetValue(cell.Key, out var previous)
                        || TileCandidatesChanged(previous, cell.Value, changedIds))
                        refresh.Add(cell.Key);
                if (clear.Count == 0 && refresh.Count == 0)
                    continue;
                tiles.Add(new NeoTileLayerChangedArgs(pair.Key, clear, refresh,
                    NeoTileGridChangeSourceKind.Direct, null));
            }
            foreach (var pair in changedObjectLayers)
            {
                var next = GetObjectLayerIndex(pair.Key);
                var removed = new List<NeoObjectInstanceId>();
                var cells = new HashSet<Vector2Int>();
                foreach (var previous in pair.Value.ById)
                    if (!next.ById.ContainsKey(previous.Key))
                    {
                        removed.Add(previous.Key);
                        cells.UnionWith(previous.Value.Footprint);
                    }
                var updated = new List<NeoObjectInstanceId>();
                foreach (var current in next.ById)
                {
                    bool existed = pair.Value.ById.TryGetValue(current.Key, out var previous);
                    if (existed
                        && !ObjectChanged(previous, current.Value, changedIds))
                        continue;
                    updated.Add(current.Key);
                    if (existed)
                        cells.UnionWith(previous.Footprint);
                    cells.UnionWith(current.Value.Footprint);
                }
                if (removed.Count == 0 && updated.Count == 0 && cells.Count == 0)
                    continue;
                objects.Add(new NeoObjectLayerChangedArgs(pair.Key, removed, updated,
                    new List<Vector2Int>(cells), NeoTileGridChangeSourceKind.Direct, null));
            }
            AddRefreshedObjectChanges(objects);
            changedTileLayers.Clear();
            changedObjectLayers.Clear();
            convertedTileCells.Clear();
            if (tiles.Count != 0 || objects.Count != 0)
                NotifyChanged(new NeoTileGridChangedArgs(
                    primitive.GridValueId, tiles, objects, primitive.Client.CurrentChangeSource));
        }

        private static bool TileCandidatesChanged(
            IReadOnlyList<NeoTilePlacementRecord> previous,
            IReadOnlyList<NeoTilePlacementRecord> current,
            HashSet<string> changedIds)
        {
            if (previous.Count != current.Count)
                return true;
            for (int i = 0; i < current.Count; i++)
            {
                var before = previous[i];
                var after = current[i];
                if (before.InstanceId != after.InstanceId
                    || before.AssetClassId != after.AssetClassId
                    || before.Ownership != after.Ownership
                    || changedIds.Contains(after.PlacementValueId)
                    || (after.CellValueId is not null && changedIds.Contains(after.CellValueId)))
                    return true;
            }
            return false;
        }

        private static bool ObjectChanged(
            NeoObjectPlacementRecord before,
            NeoObjectPlacementRecord after,
            HashSet<string> changedIds)
        {
            if (changedIds.Contains(after.InstanceId)
                || before.Cell != after.Cell
                || before.AssetClassId != after.AssetClassId
                || before.AssetValueId != after.AssetValueId
                || before.Ownership != after.Ownership
                || before.Footprint.Count != after.Footprint.Count)
                return true;
            for (int i = 0; i < after.Footprint.Count; i++)
                if (before.Footprint[i] != after.Footprint[i])
                    return true;
            return false;
        }

        // ------------------------------------------------------------------
        // Index construction.
        // ------------------------------------------------------------------

#if NEO_COMPOSE_PROFILING
        private static readonly Unity.Profiling.ProfilerMarker BuildTileLayerMarker = new("NeoCompose.Grid.BuildTileLayer");
        private static readonly Unity.Profiling.ProfilerMarker BuildObjectLayerMarker = new("NeoCompose.Grid.BuildObjectLayer");
#endif
        private TileLayerIndex GetTileLayerIndex(string layerId)
        {
            for (int i = 0; i < RecentTileLayerCount; i++)
            {
                if (ReferenceEquals(recentTileLayerIds[i], layerId))
                    return recentTileLayers[i]!;
            }
            // Every indexed layer is already known; only a build registers one.
            if (!tileLayers.TryGetValue(layerId, out var index))
            {
#if NEO_COMPOSE_PROFILING
                using var sample = BuildTileLayerMarker.Auto();
#endif
                knownTileLayers.Add(layerId);
                using (primitive.Client.ReadCommitted())
                    index = BuildTileLayerIndex(primitive.BuildTileLayerRecords(layerId));
                tileLayers[layerId] = index;
            }
            recentTileLayerIds[nextRecentTileLayer] = layerId;
            recentTileLayers[nextRecentTileLayer] = index;
            nextRecentTileLayer = (nextRecentTileLayer + 1) % RecentTileLayerCount;
            return index;
        }

        private void ForgetRecentTileLayers()
        {
            Array.Clear(recentTileLayerIds, 0, RecentTileLayerCount);
            Array.Clear(recentTileLayers, 0, RecentTileLayerCount);
        }

        private TileLayerIndex BuildTileLayerIndex(NeoTileLayerBuild build)
        {
            PublishInputs();
            loadedInputs.UnionWith(build.DependencyIds);
            var byCell = new Dictionary<Vector2Int, List<NeoTilePlacementRecord>>();
            foreach (var record in build.Records)
            {
                if (!byCell.TryGetValue(record.Cell, out var cellRecords))
                {
                    cellRecords = new List<NeoTilePlacementRecord>();
                    byCell[record.Cell] = cellRecords;
                }
                cellRecords.Add(record);
            }
            foreach (var cellRecords in byCell.Values)
            {
                if (cellRecords.Count < 2)
                    continue;
                // Loser→winner: the conflict tiebreak is (updatedAt desc,
                // id asc), and readers take the LAST resolvable candidate.
                cellRecords.Sort(CompareLoserToWinner);
            }
            return new TileLayerIndex(build, byCell);
        }

        private static int CompareLoserToWinner(
            NeoTilePlacementRecord left,
            NeoTilePlacementRecord right)
        {
            int updated = left.UpdatedAtMs.CompareTo(right.UpdatedAtMs);
            if (updated != 0)
                return updated;
            // Ties break id ASC for the winner; winner sits last, so sort
            // descending by instance id.
            return string.CompareOrdinal(right.InstanceId, left.InstanceId);
        }

        private ObjectLayerIndex GetObjectLayerIndex(string layerId)
        {
            // Every indexed layer is already known; only a build registers one.
            if (objectLayers.TryGetValue(layerId, out var index))
                return index;
#if NEO_COMPOSE_PROFILING
            using var sample = BuildObjectLayerMarker.Auto();
#endif
            knownObjectLayers.Add(layerId);
            var dependencyIds = new HashSet<string>();
            // Commits patch this index, so it holds committed rows even when a
            // candidate scope is open at its first read.
            List<NeoObjectPlacementRecord> records;
            using (primitive.Client.ReadCommitted())
                records = primitive.BuildObjectLayerRecords(layerId, dependencyIds);
            index = BuildObjectLayerIndex(records, dependencyIds);
            objectLayers[layerId] = index;
            return index;
        }

        private ObjectLayerIndex BuildObjectLayerIndex(
            List<NeoObjectPlacementRecord> records, HashSet<string> dependencyIds)
        {
            var byCell = new Dictionary<Vector2Int, List<NeoObjectPlacementRecord>>();
            foreach (var record in records)
            {
                foreach (var cell in record.Footprint)
                {
                    if (!byCell.TryGetValue(cell, out var cellRecords))
                    {
                        cellRecords = new List<NeoObjectPlacementRecord>();
                        byCell[cell] = cellRecords;
                    }
                    cellRecords.Add(record);
                }
            }
            loadedInputs.UnionWith(dependencyIds);
            return new ObjectLayerIndex(records, byCell, dependencyIds);
        }

        private interface ILayerIndex
        {
            HashSet<string> DependencyIds
            {
                get;
            }
        }

        private sealed class TileLayerIndex : ILayerIndex
        {
            internal readonly bool SkippedEntries;

            public TileLayerIndex(
                NeoTileLayerBuild build,
                Dictionary<Vector2Int, List<NeoTilePlacementRecord>> candidatesByCell)
            {
                SkippedEntries = build.SkippedEntries;
                var records = build.Records;
                Records = records;
                FirstRecordIndexByPlacementId = new Dictionary<string, int>(records.Count);
                for (int i = 0; i < records.Count; i++)
                {
                    RecordIndicesByInstanceId.Add(records[i].InstanceId, i);
                    string link = records[i].SourceTileLayerLinkId;
                    if (!RecordIndicesByLink.TryGetValue(link, out var linkSlots))
                        RecordIndicesByLink[link] = linkSlots = new List<int>();
                    linkSlots.Add(i);
                    string id = records[i].PlacementValueId;
                    if (FirstRecordIndexByPlacementId.TryAdd(id, i))
                        continue;
                    if (!AdditionalRecordIndicesByPlacementId.TryGetValue(id, out var indices))
                        AdditionalRecordIndicesByPlacementId[id] = indices = new List<int>();
                    indices.Add(i);
                }
                CandidatesByCell = candidatesByCell;
                DependencyIds = build.DependencyIds;
                LeafDependencyIds = build.LeafDependencyIds;
                CarriedLinkIds = build.CarriedLinkIds;
                for (int i = 0; i < records.Count; i++)
                    if (records[i].SourceObjectInstanceId is string objectId)
                    {
                        if (!RecordIndicesByObject.TryGetValue(objectId, out var indices))
                            RecordIndicesByObject[objectId] = indices = new List<int>();
                        indices.Add(i);
                    }
            }

            internal readonly Dictionary<string, int> RecordIndicesByInstanceId = new();
            internal readonly Dictionary<string, List<int>> RecordIndicesByLink = new();
            public Dictionary<string, List<int>> RecordIndicesByObject { get; } = new();
            private IReadOnlyList<List<NeoTilePlacementRecord>>? candidatesInCellOrder;
            internal void InvalidateCellOrder() => candidatesInCellOrder = null;
            public IReadOnlyList<List<NeoTilePlacementRecord>> CandidatesInCellOrder =>
                candidatesInCellOrder ??= SortCells();

            private IReadOnlyList<List<NeoTilePlacementRecord>> SortCells()
            {
                var ordered = new List<List<NeoTilePlacementRecord>>(CandidatesByCell.Values);
                ordered.Sort((left, right) =>
                {
                    int y = left[0].Cell.y.CompareTo(right[0].Cell.y);
                    return y != 0 ? y : left[0].Cell.x.CompareTo(right[0].Cell.x);
                });
                return ordered;
            }

            public List<NeoTilePlacementRecord> Records
            {
                get;
            }
            public Dictionary<string, int> FirstRecordIndexByPlacementId
            {
                get;
            }
            public Dictionary<string, List<int>> AdditionalRecordIndicesByPlacementId { get; } = new();
            public Dictionary<Vector2Int, List<NeoTilePlacementRecord>> CandidatesByCell
            {
                get;
            }
            public HashSet<string> DependencyIds
            {
                get;
            }
            public HashSet<string> LeafDependencyIds
            {
                get;
            }
            public HashSet<string> CarriedLinkIds
            {
                get;
            }
        }

        private sealed class ObjectLayerIndex : ILayerIndex
        {
            public ObjectLayerIndex(
                List<NeoObjectPlacementRecord> records,
                Dictionary<Vector2Int, List<NeoObjectPlacementRecord>> candidatesByCell,
                HashSet<string> dependencyIds)
            {
                this.records = records;
                ById = new Dictionary<string, NeoObjectPlacementRecord>(records.Count);
                for (int i = 0; i < records.Count; i++)
                {
                    ById.Add(records[i].InstanceId, records[i]);
                }
                CandidatesByCell = candidatesByCell;
                DependencyIds = dependencyIds;
            }

            public Dictionary<string, NeoObjectPlacementRecord> ById
            {
                get;
            }
            private List<NeoObjectPlacementRecord> records;
            private int firstShifted = int.MaxValue;

            // The list stays in graph order. A middle insertion changes the
            // absolute positions of later records, never their relative order.
            internal List<NeoObjectPlacementRecord> InsertionOrder
            {
                get
                {
                    if (records.Count != ById.Count)
                        EnsureRanks();
                    return records;
                }
            }

            // A new placement knows its actual slot even if a later suffix still needs ranking.
            private bool HasCurrentSlot(NeoObjectPlacementRecord row) =>
                (uint)row.Order < (uint)records.Count && records[row.Order].InstanceId == row.InstanceId;

            internal NeoObjectPlacementRecord ForMove(string id)
            {
                var row = ById[id];
                if (row.Footprint.Count == 0 && records.Count == ById.Count && HasCurrentSlot(row))
                    return row;
                EnsureRanks();
                return ById[id];
            }

            internal void Replace(NeoObjectPlacementRecord row) =>
                ById[row.InstanceId] = records[row.Order] = row;

            internal bool TryMoveEmpty(NeoObjectPlacementRecord old, Vector2Int cell)
            {
                if (!HasCurrentSlot(old))
                    return false;
                var moved = new NeoObjectPlacementRecord(old.InstanceId, cell, old.Footprint, old.Order,
                    old.AssetClassId, old.AssetValueId, old.Ownership, old.SourceLayerLinkId, old.ParentObjectId);
                Replace(moved);
                return true;
            }

            internal void Insert(int slot, NeoObjectPlacementRecord added)
            {
                if (slot != records.Count)
                    firstShifted = Math.Min(firstShifted, slot + 1);
                records.Insert(slot, added);
                ById.Add(added.InstanceId, added);
                foreach (var cell in added.Footprint)
                    Add(CandidatesByCell, cell, added);
            }

            internal int Readers;
            private bool published;
            internal List<NeoObjectPlacementRecord> LiveRecords
            {
                get
                {
                    EnsureRanks();
                    return records;
                }
            }
            public List<NeoObjectPlacementRecord> Records
            {
                get
                {
                    var current = LiveRecords;
                    published = true;
                    return current;
                }
            }

            // Removing a batch updates membership and occupied cells immediately.
            // Compact removals into a new list on the first ordered read so
            // a cursor opened before removal can finish the previous list.
            internal void EnsureRanks()
            {
                if (records.Count != ById.Count)
                {
                    if (published || Readers != 0)
                    {
                        records = new List<NeoObjectPlacementRecord>(records);
                        published = false;
                    }
                    int count = 0;
                    if (ById.Count != 0)
                        for (int i = 0; i < records.Count; i++)
                        {
                            var record = records[i];
                            if (!ById.ContainsKey(record.InstanceId))
                                continue;
                            if (i != count)
                            {
                                firstShifted = Math.Min(firstShifted, count);
                                records[count] = record;
                            }
                            count++;
                        }
                    records.RemoveRange(count, records.Count - count);
                }
                // Insertions keep the published list. Only refresh the suffix
                // that moved since the last ordered read.
                for (int i = firstShifted; i < records.Count; i++)
                {
                    var before = records[i];
                    if (before.Order == i)
                        continue;
                    var after = WithOrder(before, i);
                    ById[after.InstanceId] = after;
                    foreach (var cell in after.Footprint)
                    {
                        var candidates = CandidatesByCell[cell];
                        int slot = FindInstance(candidates, before.InstanceId);
                        if (slot >= 0)
                        {
                            var replacement = new List<NeoObjectPlacementRecord>(candidates);
                            replacement[slot] = after;
                            CandidatesByCell[cell] = replacement;
                        }
                    }
                    records[i] = after;
                }
                firstShifted = int.MaxValue;
            }
            public Dictionary<Vector2Int, List<NeoObjectPlacementRecord>> CandidatesByCell
            {
                get;
            }
            public HashSet<string> DependencyIds
            {
                get;
            }
        }
    }

    public partial class NeoClient
    {
        private readonly Dictionary<string, NeoTileGridLookupCache> gridLookupCaches = new();
        // The caches in creation order, for the per-write walks: a typed
        // array skips Mono's shared generic dictionary enumerator.
        private NeoTileGridLookupCache[] gridLookupCacheList = System.Array.Empty<NeoTileGridLookupCache>();

        // Consecutive operations usually address one grid. Reuse its live
        // index without scanning every loaded grid or caching a stale node.
        private NeoTileGridLookupCache? lastGrid;

        internal string? IndexedGridOf(string id, out (double x, double y) offset)
        {
            offset = default;
            if (gridChangesPending != 0 || !ReadsUnobserved || lastGrid is not { } cache
                || cache.Primitive.CachedPlacementGraph is not { } graph
                || !graph.Nodes.TryGetValue(id, out var node))
                return null;
            offset = node.Offset;
            return cache.Primitive.GridValueId;
        }

        internal NeoReadOnlyTileGridPrimitive.GridPlacementGraph? UnobservedPlacementGraph(string gridValueId) =>
            !ReadsUnobserved ? null :
            lastGrid is { } recent && recent.Primitive.GridValueId == gridValueId ? recent.Primitive.CachedPlacementGraph :
            gridLookupCaches.TryGetValue(gridValueId, out var cache) ? cache.Primitive.CachedPlacementGraph : null;

        internal NeoTileGridLookupCache GetGridLookupCache(string gridValueId)
        {
            if (!gridLookupCaches.TryGetValue(gridValueId, out var cache))
            {
                gridLookupCaches[gridValueId] = cache = new NeoTileGridLookupCache(this, gridValueId);
                int count = gridLookupCacheList.Length;
                System.Array.Resize(ref gridLookupCacheList, count + 1);
                gridLookupCacheList[count] = cache;
                ForgetObjectPlacements();
            }
            lastGrid = cache;
            return cache;
        }

        private void DisposeGridLookupCaches()
        {
            foreach (NeoTileGridLookupCache cache in gridLookupCacheList)
                cache.Dispose();
            lastGrid = null;
            gridLookupCaches.Clear();
            gridLookupCacheList = System.Array.Empty<NeoTileGridLookupCache>();
        }
    }
}
