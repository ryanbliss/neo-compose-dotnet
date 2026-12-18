// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // Another instance can still depend on a shared default or nested root.
        internal void ForgetPlacementDependencies(NeoTileGridLookupCache cache, string id, string? position, HashSet<string>? known = null)
        {
            if (!IsSharedValue(id))
                cache.ForgetPlacementDependency(id);
            if (position is not null && !IsSharedValue(position) && !values.ContainsKey(position))
                cache.ForgetPlacementDependency(position);
            if (known != null)
            {
                foreach (var child in known)
                    if (child != id && child != position && rowIndex.GetValueOrDefault(child).root == id && !IsSharedValue(child))
                        cache.ForgetPlacementDependency(child);
                return;
            }
            if (virtualFootprintByRoot.TryGetValue(id, out var footprint))
                foreach (var child in footprint)
                    if (child != id && child != position && !IsSharedValue(child)
                        && rowIndex.GetValueOrDefault(child).root == id)
                        cache.ForgetPlacementDependency(child);
        }

        private static bool Detaches(NeoWritePlan plan, string id, MemberValue? row) =>
            row is not null && plan.DetachedObjects?.TryGetValue(id, out var detached) == true
                && ReferenceEquals(row, detached);

        private static bool LeavesLayer(NeoWritePlan plan, string id, MemberValue? row) =>
            Detaches(plan, id, row) || row is not { IsRemoved: false } && plan.Resolve(id) is not { IsRemoved: false };

        // A pure removal can prove safety without first walking every removed
        // child's ancestors. New rows must be complete clone graphs; arbitrary
        // new values still go through shape and placement validation.
        private bool TryValidateCachedObjectRemoval(NeoWritePlan plan)
        {
            if (plan.Bindings.Count != 0)
                return false;
            HashSet<string>? grids = null;
            foreach (var write in plan.Rows)
            {
                if (!LeavesLayer(plan, write.Key.id, write.Value)
                    || !TryGetCommittedValue(write.Key.id, out MemberValue? previous)
                    || previous is not ObjectMemberValue { classId: not null }
                    || !HasWorldKind(previous.classId, "object"))
                    continue;
                foreach (var cache in gridLookupCaches)
                    if (cache.Value.TryGetIndexedObject(write.Key.id, out _, out _))
                        (grids ??= new()).Add(cache.Key);
            }
            if (grids is not { Count: 1 }
                || plan.PlacementGridId is string grid && !grids.Contains(grid))
                return false;
            var copies = CurrentCloneIds(plan);
            foreach (var write in plan.Rows)
            {
                if (write.Value is null || TryGetCommittedValue(write.Key.id, out MemberValue? _))
                    continue;
                if (copies?.Contains(write.Key.id) != true)
                    return false;
            }
            return TryValidateObjectRemoval(plan, grids);
        }

        // Removing an ordinary object cannot introduce a placement collision.
        // Prove that this plan only removes its owned rows and creates detached
        // Session aliases before retaining the unrelated grid records.
        private bool TryValidateObjectRemoval(NeoWritePlan plan, HashSet<string> grids)
        {
            if (grids.Count != 1 || plan.Bindings.Count != 0)
                return false;
            string gridId = NeoCollections.Only(grids);
            if (!gridLookupCaches.TryGetValue(gridId, out var cache))
                return false;
            var removed = new Dictionary<string, (string layer, NeoObjectPlacementRecord record)>();
            foreach (var write in plan.Rows)
            {
                if (!LeavesLayer(plan, write.Key.id, write.Value)
                    || !cache.TryGetIndexedObject(write.Key.id, out var layer, out var record))
                    continue;
                // Layer indexes can outlive the graph. Rebuild from committed
                // rows once, before dropping the first indexed object.
                if (!cache.Primitive.PlacementGraph.Nodes.TryGetValue(write.Key.id, out var node)
                    || node.Children.Count != 0 || cache.CarriesTiles(write.Key.id))
                    return false;
                removed[write.Key.id] = (layer!, record!.Value);
            }
            if (removed.Count == 0)
                return false;
            var proven = new HashSet<string>(removed.Keys);
            var visiting = new HashSet<string>();
            bool HasCommittedParent(string id)
            {
                using var parents = new PlacementParents(this, id);
                foreach (var parent in parents.Ids)
                    if (!plan.Rows.ContainsKey((NeoValueOwnership.Session, parent)) || TryGetCommittedValue(parent, out MemberValue? _))
                        return true;
                return false;
            }
            foreach (var write in plan.Rows)
            {
                if (!TryGetCommittedValue(write.Key.id, out MemberValue? previous))
                {
                    // Detached copies preserve script aliases after removal.
                    if (write.Value is null)
                        continue;
                    if (write.Key.ownership != NeoValueOwnership.Session
                        || cache.Primitive.PlacementGraph.Dependencies.Contains(write.Key.id) || cache.DependsOn(write.Key.id)
                        || HasCommittedParent(write.Key.id)
                        || write.Value.containerId is string container &&
                            (!plan.Rows.ContainsKey((NeoValueOwnership.Session, container))
                                || TryGetCommittedValue(container, out MemberValue? _)))
                        return false;
                    continue;
                }
                if (removed.ContainsKey(write.Key.id) && Detaches(plan, write.Key.id, write.Value))
                    continue;
                if (NeoSemanticJson.MemberRowsEqual(previous, write.Value))
                {
                    if (!TryGetCommittedValue(write.Key.ownership, write.Key.id, out MemberValue? _))
                        return false;
                    continue;
                }
                if (write.Value is { IsRemoved: false } || !BelongsToRemoved(write.Key.id))
                    return false;
            }
            if (candidateReplay is not null)
                foreach (string root in candidateReplay.AffectedRoots)
                    if (!BelongsToRemoved(root))
                        return false;
            plan.ValidatedObjectRemovalGrid = gridId;
            var removals = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string id in removed.Keys)
            {
                if (!TryGetCommittedValue(id, out MemberValue? row) || row.containerId is not string listId)
                    continue;
                if (!removals.TryGetValue(listId, out var ids))
                    removals.Add(listId, ids = new());
                ids.Add(id);
            }
            foreach (var ids in removals.Values)
                ids.Sort(StringComparer.Ordinal);
            plan.RemovedObjectEntries = removals;
            cache.PrepareObjectRemoval(plan, removed);
            return true;

            bool BelongsToRemoved(string id)
            {
                if (proven.Contains(id))
                    return true;
                if (!visiting.Add(id))
                    return false;
                using var parents = new PlacementParents(this, id);
                if (TryCommittedPlacement(id, out var placement))
                    parents.Ids.Add(placement.parentValueId);
                if (TryGetCommittedValue(id, out MemberValue? row) && row.containerId is string container)
                    parents.Ids.Add(container);
                bool belongs = parents.Ids.Count != 0;
                foreach (var parent in parents.Ids)
                    if (!BelongsToRemoved(parent))
                    {
                        belongs = false;
                        break;
                    }
                visiting.Remove(id);
                if (belongs)
                    proven.Add(id);
                return belongs;
            }
        }
    }

    internal sealed partial class NeoTileGridLookupCache
    {
        // Later writes to a detached object must not rebuild the grid it left.
        internal void ForgetPlacementDependency(string rowId)
        {
            if (primitive.CachedPlacementGraph is { } graph)
            {
                if (graph.Dependencies.Remove(rowId) && graph.EnabledDependencies.Count != 0)
                    graph.EnabledDependencies.Remove(rowId);
            }
            additions.Remove(rowId);
            if (LoadedInputs.Remove(rowId))
            {
                foreach (var index in objectLayers.Values)
                    index.DependencyIds.Remove(rowId);
                foreach (var index in tileLayers.Values)
                    index.DependencyIds.Remove(rowId);
            }
        }

        private static int FindInstance(List<NeoObjectPlacementRecord> records, string id)
        {
            for (int i = 0; i < records.Count; i++)
                if (records[i].InstanceId == id)
                    return i;
            return -1;
        }

        private static void RemoveFromIndex(ObjectLayerIndex index, NeoObjectPlacementRecord record, HashSet<Vector2Int>? cells)
        {
            index.ById.Remove(record.InstanceId);
            for (int i = 0; i < record.Footprint.Count; i++)
            {
                var cell = record.Footprint[i];
                cells?.Add(cell);
                // A script may be iterating this very bucket.
                var bucket = index.CandidatesByCell[cell];
                if (bucket.Count == 1)
                    index.CandidatesByCell.Remove(cell);
                else
                {
                    var survivors = new List<NeoObjectPlacementRecord>(bucket);
                    survivors.RemoveAt(FindInstance(survivors, record.InstanceId));
                    index.CandidatesByCell[cell] = survivors;
                }
            }
        }

        internal bool DetachOne(NeoWritePlan plan, string id, string list, out SingleRemoval removal)
        {
            removal = default;
            if (!TryGetIndexedObject(id, out var layer, out var record) || primitive.CachedPlacementGraph is not { } graph ||
               !graph.Nodes.TryGetValue(id, out var node) || node.Children.Count != 0 || node.CarriesTiles || CarriesTiles(id)
               || node.Parent?.Link?.ListValueId != list || Lifecycle != null)
                return false;
            plan.ValidatedObjectRemovalGrid = primitive.GridValueId;
            plan.RecordSingleRemoval(list, id);
            removal = new SingleRemoval(this, layer!, node.PositionRowId, record!.Value);
            return true;
        }

        // A validated immediate edit publishes as soon as the row is installed.
        // Keep the edit on the caller's stack, including across notification.
        internal readonly struct SingleRemoval
        {
            private readonly NeoTileGridLookupCache cache;
            private readonly string layer;
            private readonly string? position;
            private readonly NeoObjectPlacementRecord record;

            internal SingleRemoval(NeoTileGridLookupCache cache, string layer, string? position, NeoObjectPlacementRecord record)
            {
                this.cache = cache;
                this.layer = layer;
                this.position = position;
                this.record = record;
            }

            internal void Publish(NeoWritePlan plan) => cache?.PublishRemoval(plan, layer, position, record);
        }

        private void PublishRemoval(NeoWritePlan plan, string layer, string? position, NeoObjectPlacementRecord record)
        {
            string id = record.InstanceId;
            primitive.Client.ForgetPlacementDependencies(this, id, position, record.placementDependencies);
            primitive.RemovePlacementGraphObject(id);
            RemoveFromIndex(objectLayers[layer], record, null);
            // This is an indexed leaf removal. The other grid memberships
            // are still known and existing bindings to this instance expire.
            primitive.Client.ForgetPlacedObject(id);
            ObjectLayersVersion++;
            if (CanCoalesce)
                primitive.Client.ScriptGridQueries.Advance();
            else
                NotifyRemoval(plan, layer, id, record);
        }

        private void NotifyRemoval(NeoWritePlan plan, string layer, string id, NeoObjectPlacementRecord record)
        {
            var removed = new NeoObjectLayerChangedArgs(layer, new NeoObjectInstanceId[] { id },
                Array.Empty<NeoObjectInstanceId>(), record.Footprint, NeoTileGridChangeSourceKind.Direct, null);
            var change = new NeoTileGridChangedArgs(primitive.GridValueId, objectLayers: new[] { removed },
                source: primitive.Client.CurrentChangeSource);
            primitive.Client.ScriptGridQueries.NotifyChanged(change);
            plan.AfterNotifications(() => Changed?.Invoke(change));
        }

        internal void PrepareObjectRemoval(NeoWritePlan plan,
            Dictionary<string, (string layer, NeoObjectPlacementRecord record)> removed)
        {
            plan.AfterCommit(() =>
            {
                var changes = new List<NeoObjectLayerChangedArgs>();
                var layers = new Dictionary<string, List<string>>();
                var order = new List<string>();
                foreach (var pair in removed)
                {
                    string layer = pair.Value.layer;
                    if (!layers.TryGetValue(layer, out var group))
                    {
                        layers.Add(layer, group = new());
                        order.Add(layer);
                    }
                    group.Add(pair.Key);
                }
                foreach (var layer in order)
                {
                    var index = objectLayers[layer];
                    var group = layers[layer];
                    var removedIds = new NeoObjectInstanceId[group.Count];
                    var cells = new HashSet<Vector2Int>();
                    for (int i = 0; i < group.Count; i++)
                    {
                        string id = group[i];
                        if (primitive.CachedPlacementGraph is { } graph && graph.Nodes.TryGetValue(id, out var node))
                            primitive.Client.ForgetPlacementDependencies(this, id, node.PositionRowId);
                        primitive.RemovePlacementGraphObject(id);
                        RemoveFromIndex(index, index.ById[id], cells);
                        primitive.Client.ForgetPlacedObject(id);
                        removedIds[i] = new NeoObjectInstanceId(id);
                    }
                    changes.Add(new NeoObjectLayerChangedArgs(layer,
                        removedIds,
                        Array.Empty<NeoObjectInstanceId>(), new List<Vector2Int>(cells),
                        NeoTileGridChangeSourceKind.Direct, null));
                }
                ObjectLayersVersion++;
                var change = new NeoTileGridChangedArgs(primitive.GridValueId, objectLayers: changes,
                    source: primitive.Client.CurrentChangeSource);
                primitive.Client.ScriptGridQueries.NotifyChanged(change);
                plan.AfterNotifications(() => Changed?.Invoke(change));
            });
        }
    }
}
