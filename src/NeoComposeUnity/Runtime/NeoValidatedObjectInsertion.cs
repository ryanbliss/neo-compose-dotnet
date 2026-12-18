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
        // Another write or a rollback invalidates the proof made during promotion.
        private bool IsIsolatedPlacement(NeoWritePlan plan, string instanceId) =>
            (plan.FreshPlacementVersion == plan.Version
                || plan.DetachedMoveVersion == plan.Version && plan.CheckedSessionMove?.id == instanceId)
            && plan.BaseRevision == WriteRevision && candidateReplay is null
            && preparedVariant is null && CurrentChangeSource != NeoChangeSource.External
            && !isReplayingVirtualInstance && plan.ClonedGraphs is null && plan.ConstructionBindings is null
            && plan.HeldBy is null;

        // Before replay we need proof that the transfer alone accounts for
        // every write. After replay the affected grids have already been found.
        private bool TryValidateObjectInsertion(NeoWritePlan plan,
            Dictionary<string, NeoReadOnlyTileGridPrimitive>? grids)
        {
            if (plan.ObjectInsertion is not { } insertion || plan.Bindings.Count != 0
                || !gridLookupCaches.TryGetValue(insertion.gridId, out var cache)
                || cache.Primitive.CachedPlacementGraph is not { } graph
                || !graph.RootObjectLinks.TryGetValue(insertion.listId, out var linkNode)
                || linkNode.Link is not { } link || link.LayerId != insertion.layerId
                || plan.Resolve(insertion.instanceId) is not ObjectMemberValue { classId: not null } root
                || root.IsRemoved || root.containerId != insertion.listId)
                return false;
            // Only an isolated transfer can reuse the live link's declaration.
            Member? collection = grids is null ? link.Collection : null;
            if (collection is null)
                TryInferMemberForValueId(insertion.listId, out collection);
            if (collection is not ListMember list || !IsUnorderedList(list))
                return false;
            bool singleAdd = plan.Resolve(insertion.listId) is ArrayMemberValue { value: { Length: 0 } };
            NeoReadOnlyTileGridPrimitive primitive;
            if (grids is null)
            {
                if (plan.PlacementGridId != insertion.gridId || !IsIsolatedPlacement(plan, root.id))
                    return false;
                primitive = NeoReadOnlyTileGridPrimitive.Resolve(this, insertion.gridId);
                primitive.PlacementGraphRetention = NeoPlacementGraphRetention.Scoped;
            }
            else
            {
                if (!grids.TryGetValue(insertion.gridId, out var target))
                    return false;
                primitive = target;
                string? previousList = PreviousReplayRow(root.id)?.containerId;
                if (grids.Count != 1)
                {
                    if (grids.Count != 2 || previousList is null)
                        return false;
                    string? previousGrid = WorldPlacementOrigin(previousList).gridId;
                    if (previousGrid is null || previousGrid == insertion.gridId || !grids.ContainsKey(previousGrid))
                        return false;
                }
                // The operation hint is not proof: adoption and constructor replay
                // may stage other writes. Only a new owned graph and an unchanged
                // unordered membership row qualify for this path.
                var owned = new HashSet<string>();
                var pending = new Stack<(string id, Member? member)>();
                pending.Push((root.id, null));
                while (pending.Count != 0)
                {
                    var next = pending.Pop();
                    if (!owned.Add(next.id) || plan.Resolve(next.id) is not MemberValue row || IsImmutableAsset(row))
                        continue;
                    foreach (var child in EnumerateOwnedChildLinks(row, next.member))
                        pending.Push((child.valueId, child.member));
                }
                foreach (var write in plan.Rows)
                {
                    if (owned.Contains(write.Key.id))
                    {
                        if (write.Key.id != insertion.instanceId && (write.Value?.containerId == insertion.listId
                            || PreviousReplayRow(write.Key.id)?.containerId == insertion.listId))
                            singleAdd = false;
                        continue;
                    }
                    if (write.Key.id != insertion.listId && write.Key.id != PreviousReplayRow(root.id)?.containerId
                        || !TryGetCommittedValue(write.Key.id, out MemberValue? before)
                        || !NeoSemanticJson.MemberRowsEqual(before, write.Value))
                        return false;
                }
                if (candidateReplay is not null)
                    foreach (var id in candidateReplay.AffectedRoots)
                        if (!owned.Contains(id) && !candidateReplay.RetainedRoots.Contains(id))
                            return false;

                // Check this candidate's membership and target without
                // resolving every other layer's lists and overrides.
                if (primitive.ResolveGridLink(link.LinkValueId) is not { IsTileLink: false } current
                    || current.LayerId != insertion.layerId || current.ListValueId != insertion.listId)
                    return false;
            }
            var tileDependencies = new HashSet<string>();
            if (primitive.HasObjectCarriedPlacements(root, tileDependencies))
                return false;
            var dependencies = new HashSet<string> { root.id };
            RequirePlacementClass(root.id, "object");
            ValidateObjectFootprint(root);
            if (ResolveClassChildRow(root, "Position") is not Vector3MemberValue { value: not null } position
                || !Finite(position.value.x) || !Finite(position.value.y) || !Finite(position.value.z))
                throw PlacementError("object-position-invalid", $"Object '{root.id}' requires a finite Position.");
            dependencies.Add(position.id);
            Vector2Int origin = grids is not null ? WorldPlacementOrigin(root.id).origin
                : NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(
                    linkNode.Offset.x + position.value.x, linkNode.Offset.y + position.value.y);
            tileDependencies.UnionWith(dependencies);
            var footprint = primitive.ReadObjectFootprint(root, origin, dependencies);
            if (ResolveValueRow(insertion.gridId) is not ObjectMemberValue { classId: not null } grid)
                return false;
            ValidateLayerClass(root.classId!, insertion.layerId, grid.classId!, tile: false);
            ValidateObjectVariant(root, root.classId!);
            if (!plan.TryGetOwnership(root.id, out var ownership))
                return false;
            return cache.PrepareObjectInsertion(plan, insertion.layerId, insertion.listId, singleAdd,
                new NeoObjectPlacementRecord(root.id, origin, footprint, 0, root.classId!,
                    root.value?.GetValueOrDefault("assetValueId"), ownership, link.LinkValueId), dependencies, tileDependencies);
        }
    }

    internal sealed partial class NeoTileGridLookupCache
    {
        internal bool MoveRecent(string id, (double x, double y) offset)
        {
            if (!CanCoalesce || primitive.CachedPlacementGraph is not { } graph || !graph.Nodes.TryGetValue(id, out var node) ||
                node.Row.inlineFields == null || node.Children.Count != 0 || node.PlacementLayerId is not { } layer ||
                !objectLayers.TryGetValue(layer, out var index) || !index.ById.TryGetValue(id, out var old) || old.Footprint.Count != 0)
                return false;
            var cell = NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(offset.x, offset.y);
            if (old.Cell != cell && !index.TryMoveEmpty(old, cell))
                return false;
            node.Position = node.Offset = offset;
            primitive.Client.ScriptGridQueries.Advance();
            return true;
        }
        internal bool CanCoalesce => Changed == null && !primitive.Client.ReadsGrid(primitive.GridValueId);
        internal bool DirectChildrenOnly(string layer, NeoReadOnlyTileGridPrimitive.PlacementNode parent) =>
            parent.Parent is null && objectLayers.TryGetValue(layer, out var index) && index.InsertionOrder.Count == parent.Children.Count;

        internal void AppendEmpty(NeoReadOnlyTileGridPrimitive.PlacementNode parent, ObjectMemberValue root, Vector3MemberValue pos, string layerId)
        {
            var graph = primitive.PlacementGraph;
            var index = objectLayers[layerId];
            string id = root.id;
            int rank = NeoReadOnlyTileGridPrimitive.SortedSlot(parent.Children, id);
            var offset = (pos.value!.x, pos.value.y);
            var node = new NeoReadOnlyTileGridPrimitive.PlacementNode(root)
            {
                Parent = parent,
                PlacementLayerId = layerId,
                SourceLinkId = parent.Row.id,
                Ownership = NeoValueOwnership.Save,
                RootObjectId = id,
                IsRootPlacement = true,
                Enabled = true,
                PositionRowId = pos.id,
                Position = offset,
                Offset = offset
            };
            graph.Nodes.Add(id, node);
            parent.Children.Insert(rank, node);
            graph.InvalidateOrder();
            root.inlineFields!.Grid = this;
            graph.Dependencies.Add(id);
            graph.TrackTransform(node);
            var added = new NeoObjectPlacementRecord(id, node.Cell, Array.Empty<Vector2Int>(), rank, root.classId!, null, NeoValueOwnership.Save, parent.Row.id);
            index.Insert(rank, added);
            primitive.Client.RememberPlacedObject(id);
            index.DependencyIds.Add(id);
            index.DependencyIds.Add(pos.id);
            foreach (var layer in tileLayers.Values)
            {
                layer.DependencyIds.Add(id);
                layer.DependencyIds.Add(pos.id);
            }
            primitive.Client.ScriptGridQueries.Advance();
        }

        // Layer indexes can survive a graph rebuild. Subscribe them when
        // the field first exists, even during the rebuild itself.
        internal void TrackPlacementField(ObjectMemberValue root, string id, bool children)
        {
            if (!children)
            {
                if (TryGetIndexedObject(root.id, out var layerId, out _))
                    objectLayers[layerId!].DependencyIds.Add(id);
                return;
            }
            primitive.CachedPlacementGraph?.Dependencies.Add(id);
            foreach (var layer in objectLayers.Values)
                layer.DependencyIds.Add(id);
            foreach (var layer in tileLayers.Values)
                layer.DependencyIds.Add(id);
        }

        internal bool PrepareObjectInsertion(NeoWritePlan plan, string layerId, string listId, bool singleAdd,
            NeoObjectPlacementRecord added, HashSet<string> dependencies, HashSet<string> tileDependencies)
        {
            // Never seed an index or graph from speculative rows. TrySpawn
            // warmed both from committed rows before preparing its plan.
            if (!objectLayers.TryGetValue(layerId, out var index) || index.ById.ContainsKey(added.InstanceId))
                return false;
            if (!primitive.TryRankObjectInsertion(listId, added.InstanceId, singleAdd, index.InsertionOrder, out int insertedAt, out int linkSlot))
                return false;
            foreach (var cell in added.Footprint)
                if (index.CandidatesByCell.TryGetValue(cell, out var occupants) && occupants.Count != 0)
                    throw Occupied(layerId, added.InstanceId, occupants[0].InstanceId, cell);

            dependencies.UnionWith(tileDependencies);
            added = WithOrder(added, insertedAt);
            added.placementDependencies = dependencies;
            plan.ValidatedObjectSlot = linkSlot;
            plan.AfterCommit(() =>
            {
                index.Insert(insertedAt, added);
                primitive.Client.RememberPlacedObject(added.InstanceId);
                index.DependencyIds.UnionWith(dependencies);
                // Future changes may add carried tile links to this object.
                foreach (var layer in tileLayers.Values)
                    layer.DependencyIds.UnionWith(tileDependencies);
                var change = new NeoTileGridChangedArgs(primitive.GridValueId,
                    objectLayers: new[] { new NeoObjectLayerChangedArgs(layerId, Array.Empty<NeoObjectInstanceId>(),
                        new NeoObjectInstanceId[] { added.InstanceId }, added.Footprint, NeoTileGridChangeSourceKind.Direct, null) },
                    source: primitive.Client.CurrentChangeSource);
                primitive.Client.ScriptGridQueries.NotifyChanged(change);
                plan.AfterNotifications(() => Changed?.Invoke(change));
            });
            return true;
        }

        private static NeoObjectPlacementRecord WithOrder(NeoObjectPlacementRecord row, int order) =>
            new(row.InstanceId, row.Cell, row.Footprint, order, row.AssetClassId, row.AssetValueId, row.Ownership, row.SourceLayerLinkId, row.ParentObjectId)
            {
                placementDependencies = row.placementDependencies
            };
    }
}
