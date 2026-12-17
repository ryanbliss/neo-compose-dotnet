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
                if (write.Value is { IsRemoved: false } || plan.Resolve(write.Key.id) is { IsRemoved: false }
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
            HashSet<string>? copies = null;
            foreach (var write in plan.Rows)
            {
                if (write.Value is null || TryGetCommittedValue(write.Key.id, out MemberValue? _))
                    continue;
                if (copies is null)
                {
                    copies = new();
                    if (plan.ClonedGraphs is not null)
                        foreach (var clone in plan.ClonedGraphs)
                            if (clone.IsCurrent(plan))
                                copies.UnionWith(clone.Rows.Keys);
                }
                if (!copies.Contains(write.Key.id))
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
            if (!gridLookupCaches.TryGetValue(gridId, out var cache)
                || cache.Primitive.CachedPlacementGraph is not { } graph)
                return false;
            var removed = new Dictionary<string, (string layer, NeoObjectPlacementRecord record)>();
            foreach (var write in plan.Rows)
            {
                if (plan.Resolve(write.Key.id) is { IsRemoved: false }
                    || !cache.TryGetIndexedObject(write.Key.id, out var layer, out var record))
                    continue;
                if (!graph.Nodes.TryGetValue(write.Key.id, out var node)
                    || node.Children.Count != 0 || cache.CarriesTiles(write.Key.id))
                    return false;
                removed[write.Key.id] = (layer!, record!);
            }
            if (removed.Count == 0)
                return false;
            var proven = new HashSet<string>(removed.Keys);
            var visiting = new HashSet<string>();
            bool HasCommittedParent(string id)
            {
                foreach (var parent in PlacementParents(id))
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
                        || graph.Dependencies.Contains(write.Key.id) || cache.DependsOn(write.Key.id)
                        || HasCommittedParent(write.Key.id)
                        || write.Value.containerId is string container &&
                            (!plan.Rows.ContainsKey((NeoValueOwnership.Session, container))
                                || TryGetCommittedValue(container, out MemberValue? _)))
                        return false;
                    continue;
                }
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
                var parents = new HashSet<string>(PlacementParents(id));
                if (virtualClassPlacementByChildId.TryGetValue(id, out var placement))
                    parents.Add(placement.parentValueId);
                if (TryGetCommittedValue(id, out MemberValue? row) && row.containerId is string container)
                    parents.Add(container);
                bool belongs = parents.Count != 0;
                foreach (var parent in parents)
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
                        primitive.RemovePlacementGraphObject(id);
                        var record = index.ById[id];
                        index.ById.Remove(id);
                        index.RecordIndices.Remove(id);
                        foreach (var cell in record.Footprint)
                        {
                            cells.Add(cell);
                            // A script may be iterating this very bucket.
                            var bucket = index.CandidatesByCell[cell];
                            if (bucket.Count == 1)
                                index.CandidatesByCell.Remove(cell);
                            else
                            {
                                var survivors = new List<NeoObjectPlacementRecord>(bucket);
                                survivors.Remove(record);
                                index.CandidatesByCell[cell] = survivors;
                            }
                        }
                        removedIds[i] = new NeoObjectInstanceId(id);
                    }
                    changes.Add(new NeoObjectLayerChangedArgs(layer,
                        removedIds,
                        Array.Empty<NeoObjectInstanceId>(), new List<Vector2Int>(cells),
                        NeoTileGridChangeSourceKind.Direct, null));
                }
                DropObjectLayers();
                var change = new NeoTileGridChangedArgs(primitive.GridValueId, objectLayers: changes,
                    source: primitive.Client.CurrentChangeSource);
                primitive.Client.ScriptGridQueries.NotifyChanged(change);
                plan.AfterNotifications(() => Changed?.Invoke(change));
            });
        }
    }
}
