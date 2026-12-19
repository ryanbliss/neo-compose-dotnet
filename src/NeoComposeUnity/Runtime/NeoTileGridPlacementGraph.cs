// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public partial class NeoReadOnlyTileGridPrimitive
    {
        private GridPlacementGraph? placementGraph;

        internal GridPlacementGraph? CachedPlacementGraph => placementGraph;

        // These leaves never leave the placement graph. Queries and change
        // events hold separate records so their snapshots survive removal.
        private readonly Stack<PlacementNode> freeLeaves = new();

        internal PlacementNode NewLeaf(ObjectMemberValue row, PlacementNode parent, string layerId, (double x, double y) offset)
        {
            var node = freeLeaves.Count == 0 ? new PlacementNode(row) : freeLeaves.Pop();
            node.Row = row;
            node.Parent = parent;
            node.PlacementLayerId = layerId;
            node.SourceLinkId = parent.Row.id;
            node.Ownership = NeoValueOwnership.Save;
            node.RootObjectId = row.id;
            node.IsRootPlacement = true;
            node.Enabled = true;
            node.Position = node.Offset = offset;
            return node;
        }

        internal void RemovePlacementGraphObject(string objectId)
        {
            if (placementGraph is not { } graph || !graph.Nodes.Remove(objectId, out var node))
                return;
            if (node.Parent is { } parent)
            {
                var siblings = parent.Children;
                int slot = node.Row.containerId is null ? -1 : SortedSlot(siblings, objectId);
                if (slot >= 0 && slot < siblings.Count && ReferenceEquals(siblings[slot], node))
                    siblings.RemoveAt(slot);
                else
                    siblings.Remove(node);
            }
            graph.InvalidateOrder();
            if (!node.Published && node.Link == null && node.Children.Count == 0 && freeLeaves.Count < 256)
            {
                node.Parent = null;
                node.Row = null!;
                node.PlacementLayerId = node.SourceLinkId = node.RootObjectId = node.ParentObjectId = null;
                node.PositionRowId = node.EnabledRowId = null;
                node.CarriesTiles = node.CompleteMembership = false;
                freeLeaves.Push(node);
            }
        }

        internal NeoPlacementGraphRetention PlacementGraphRetention;
        internal GridPlacementGraph PlacementGraph => PlacementGraphRetention switch
        {
            NeoPlacementGraphRetention.Scoped => placementGraph ??= BuildPlacementGraph(),
            NeoPlacementGraphRetention.Committed => placementGraph ??= BuildCommittedPlacementGraph(),
            _ => BuildPlacementGraph(),
        };

        private GridPlacementGraph BuildCommittedPlacementGraph()
        {
            using (client.ReadCommitted())
                return BuildPlacementGraph();
        }

        internal void ForgetPlacementGraph() => placementGraph = null;

        // The validated insertion path admits one new object without carried
        // occupants. Its subtree can contain empty object links.
        internal void InsertPlacementGraphObject(string listId, string instanceId, int slot)
        {
            var graph = placementGraph;
            if (graph is null)
                return;
            var parent = ObjectLinkNode(graph, listId);
            if (parent?.Link is not { } parentLink || slot > parent.Children.Count || graph.Nodes.ContainsKey(instanceId))
            {
                ForgetPlacementGraph();
                return;
            }
            var visiting = client.RentIdSet();
            try
            {
                visiting.Add(parent.Row.id);
                var added = CollectPlacementNode(graph, instanceId, parent,
                    visiting, 1,
                    parentLink.LayerId, parentLink.LinkValueId, ResolveCollectionOwnership(parentLink));
                if (added is null)
                {
                    ForgetPlacementGraph();
                    return;
                }
                parent.Children.Insert(slot, added);
                graph.InvalidateOrder();
            }
            catch
            {
                ForgetPlacementGraph();
                throw;
            }
            finally
            {
                client.ReturnIdSet(visiting);
            }
        }

        /// <summary>
        /// The rank a new entry of an object link's list takes among a layer's
        /// records, which follow this graph's order and include members of
        /// nested links. Exact only while the graph holds every other entry, in
        /// order, and the records match the graph.
        /// </summary>
        internal bool TryRankObjectInsertion(string listId, string instanceId, bool singleAdd,
            IReadOnlyList<NeoObjectPlacementRecord> records, out int rank, out int slot)
        {
            rank = -1;
            slot = -1;
            if (placementGraph is not { } graph || graph.Nodes.ContainsKey(instanceId)
                || ObjectLinkNode(graph, listId) is not { } parent)
                return false;
            // Each direct child contributes a layer record. Equal counts
            // prove there are no records from nested or sibling links.
            int count = parent.Children.Count;
            if (singleAdd && parent.CompleteMembership && parent.Parent is null
                && count > 0 && count == records.Count)
            {
                slot = rank = SortedSlot(parent.Children, instanceId);
                return true;
            }
            var entries = ResolveListEntryIds(listId, null);
            if (count != entries.Count - 1)
                return false;
            int child = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i] == instanceId)
                    slot = i;
                else if (child >= parent.Children.Count || parent.Children[child++].Row.id != entries[i])
                    return false;
            }
            if (slot < 0)
                return false;
            // A nested link's other siblings can contribute records on this
            // layer. Count those through the preceding sibling's whole subtree.
            var preceding = slot == 0 ? parent : parent.Children[slot - 1];
            if (slot > 0)
                while (preceding.Children.Count > 0)
                    preceding = preceding.Children[preceding.Children.Count - 1];
            int matched = 0;
            foreach (var node in graph.Ordered)
            {
                if (matched < records.Count && records[matched].InstanceId == node.Row.id)
                    matched++;
                if (ReferenceEquals(node, preceding))
                    rank = matched;
            }
            return matched == records.Count && rank >= 0;
        }

        internal static int SortedSlot(List<PlacementNode> children, string id)
        {
            int lo = 0;
            int hi = children.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (string.CompareOrdinal(children[mid].Row.id, id) < 0)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        private static PlacementNode? ObjectLinkNode(GridPlacementGraph graph, string listId)
        {
            if (graph.RootObjectLinks.TryGetValue(listId, out var root))
                return root;
            foreach (var node in graph.Ordered)
                if (node.Link is { IsTileLink: false } link && link.ListValueId == listId)
                    return node;
            return null;
        }

        // Validation proved this root has no carried placements and keeps its
        // position/footprint. Refresh its row and dependencies without rereading
        // every other object on the grid.
        internal void RefreshPlacementGraphObject(NeoValidatedObjectRefresh refresh)
        {
            if (placementGraph is not { } graph || !graph.Nodes.TryGetValue(refresh.ObjectId, out var node))
                return;
            if (client.ResolveValueRow(refresh.ObjectId) is not ObjectMemberValue row)
            {
                ForgetPlacementGraph();
                return;
            }
            node.Row = row;
            graph.Dependencies.UnionWith(refresh.PlacementDependencyIds);
            graph.Dependencies.UnionWith(refresh.CarriedDependencyIds);
            ReadTransform(node);
            graph.TrackTransform(node);
        }

        private void ReadTransform(PlacementNode node)
        {
            var row = node.Row;
            var position = FindSchemaKey(row.classId!, PositionKeyCandidates) is string positionKey
                ? client.ResolveClassChildRow(row, positionKey) : null;
            node.PositionRowId = position?.id;
            node.Position = position is null ? (0, 0) : ReadVector(position) ?? (0, 0);
            node.Offset = ((node.Parent?.Offset.x ?? 0) + node.Position.x, (node.Parent?.Offset.y ?? 0) + node.Position.y);
            var enabled = FindSchemaKey(row.classId!, EnabledKeyCandidates) is string enabledKey
                ? client.ResolveClassChildRow(row, enabledKey) as BoolMemberValue : null;
            node.EnabledRowId = enabled?.id;
            node.Enabled = (node.Parent?.Enabled ?? true) && enabled?.value != false;
        }

        internal bool PlacementGraphDependsOn(HashSet<string> ids) => placementGraph?.Dependencies.Overlaps(ids) != false;

        // One node per placement or ancestor leading to placements. Pure visual
        // subtrees contribute structural dependencies but occupy no graph nodes.
        internal sealed class PlacementNode
        {
            // An earlier preorder snapshot may outlive this node's membership.
            internal bool Published;
            internal ObjectMemberValue Row;
            internal readonly List<PlacementNode> Children = new();
            internal PlacementNode? Parent;
            internal NeoGridLayerLinkModel? Link;
            internal string? PlacementLayerId;
            internal string? SourceLinkId;
            internal string? RootObjectId;
            internal string? ParentObjectId;
            internal NeoValueOwnership? Ownership;
            internal (double x, double y) Position;
            internal (double x, double y) Offset;
            internal bool Enabled;
            internal bool IsRootPlacement;
            internal bool CompleteMembership;
            internal bool CarriesTiles;
            internal string? PositionRowId;
            internal string? EnabledRowId;

            internal PlacementNode(ObjectMemberValue row) => Row = row;

            internal Vector2Int Cell => RoundedPlacementCell(Offset.x, Offset.y);
        }

        internal sealed class GridPlacementGraph
        {
            internal readonly Dictionary<string, PlacementNode> Nodes = new(StringComparer.Ordinal);
            internal readonly List<PlacementNode> Roots = new();
            private List<PlacementNode>? ordered;

            // Keep edits local to their link. Only cross-layer reads need
            // the whole tree in preorder, and they can share one snapshot.
            internal List<PlacementNode> Ordered
            {
                get
                {
                    if (ordered is null)
                    {
                        ordered = new List<PlacementNode>(Nodes.Count);
                        foreach (var root in Roots)
                            Append(root, ordered);
                    }
                    return ordered;
                }
            }

            internal void InvalidateOrder() => ordered = null;

            private static void Append(PlacementNode node, List<PlacementNode> order)
            {
                node.Published = true;
                order.Add(node);
                foreach (var child in node.Children)
                    Append(child, order);
            }

            internal readonly Dictionary<(string layer, bool tile), List<NeoGridLayerLinkModel>> DirectLinks = new();
            internal readonly Dictionary<string, PlacementNode> RootObjectLinks = new(StringComparer.Ordinal);
            internal readonly HashSet<string> Dependencies = new(StringComparer.Ordinal);
            internal readonly HashSet<string> EnabledDependencies = new(StringComparer.Ordinal);
            // Only carried tile links consume Enabled. Track it after the
            // subtree is known so unrelated variant edits keep the graph.
            internal void TrackTransform(PlacementNode node)
            {
                if (node.PositionRowId is string position)
                    Dependencies.Add(position);
                if (node.CarriesTiles && node.EnabledRowId is string enabled)
                {
                    Dependencies.Add(enabled);
                    EnabledDependencies.Add(enabled);
                }
            }

            internal readonly List<string> TileLayerIds = new();
            internal readonly List<string> ObjectLayerIds = new();

            // Direct links are ordered first. Empty nested links can be
            // inserted anywhere if they repeat a prefix of the remaining
            // layer order. Otherwise their first occurrence could move.
            internal bool PreservesLayerOrder(GridPlacementGraph added)
            {
                int next = 0;
                foreach (string layer in added.ObjectLayerIds)
                {
                    if (DirectLinks.ContainsKey((layer, false)))
                        continue;
                    while (next < ObjectLayerIds.Count && DirectLinks.ContainsKey((ObjectLayerIds[next], false)))
                        next++;
                    if (next == ObjectLayerIds.Count || ObjectLayerIds[next++] != layer)
                        return false;
                }
                return true;
            }
        }

        internal GridPlacementGraph BuildDetachedPlacementGraph(ObjectMemberValue root, int depth = 0)
        {
            var graph = new GridPlacementGraph();
            var visiting = new HashSet<string>(StringComparer.Ordinal);
            if (ResolveLinkModel(root.id, graph.Dependencies) is { } link)
            {
                var node = new PlacementNode(root) { Link = link, Enabled = true };
                AddPlacementNode(graph, node);
                visiting.Add(root.id);
                if (!link.IsTileLink)
                    CollectPlacementMembers(graph, node, visiting, 0);
            }
            else
            {
                var parent = new PlacementNode(root) { RootObjectId = root.id, Enabled = true };
                if (CollectPlacementNode(graph, root.id, parent, visiting, depth) is { } node)
                    graph.Roots.Add(node);
            }
            return graph;
        }

        private GridPlacementGraph BuildPlacementGraph()
        {
            var graph = new GridPlacementGraph();
            var visiting = new HashSet<string>(StringComparer.Ordinal);
            var links = ResolveGridLinks(graph.Dependencies);
            // Root layer order governs cross-layer queries even when an earlier
            // object contributes a nested link to a later layer.
            foreach (var link in links)
            {
                var key = (link.LayerId, link.IsTileLink);
                if (!graph.DirectLinks.TryGetValue(key, out var direct))
                {
                    graph.DirectLinks.Add(key, direct = new());
                    var ids = link.IsTileLink ? graph.TileLayerIds : graph.ObjectLayerIds;
                    ids.Add(link.LayerId);
                }
                direct.Add(link);
            }
            foreach (var link in links)
            {
                if (client.ResolveValueRow(link.LinkValueId) is not ObjectMemberValue row)
                    continue;
                var node = new PlacementNode(row)
                {
                    Link = link,
                    CarriesTiles = link.IsTileLink,
                };
                ReadTransform(node);
                AddPlacementNode(graph, node);
                visiting.Add(row.id);
                if (!link.IsTileLink)
                {
                    graph.RootObjectLinks.TryAdd(link.ListValueId, node);
                    CollectPlacementMembers(graph, node, visiting, 0);
                }
                node.CarriesTiles |= node.Children.Exists(child => child.CarriesTiles);
                graph.TrackTransform(node);
                visiting.Remove(row.id);
            }
            return graph;
        }

        private static void AddPlacementNode(GridPlacementGraph graph, PlacementNode node)
        {
            if (!graph.Nodes.TryAdd(node.Row.id, node))
                throw new NeoPlacementValidationException("placement-owner-ambiguous", $"World object '{node.Row.id}' has multiple owners.");
            graph.Roots.Add(node);
            if (node.Link is { } link)
            {
                var ids = link.IsTileLink ? graph.TileLayerIds : graph.ObjectLayerIds;
                if (!ids.Contains(link.LayerId))
                    ids.Add(link.LayerId);
            }
        }

        private void CollectPlacementMembers(GridPlacementGraph graph, PlacementNode link,
            HashSet<string> visiting, int depth)
        {
            var ownership = ResolveCollectionOwnership(link.Link!);
            var entries = ResolveListEntryIds(link.Link!.ListValueId, graph.Dependencies);
            link.CompleteMembership = true;
            foreach (string id in entries)
            {
                var node = CollectPlacementNode(graph, id, link, visiting, depth + 1,
                    link.Link.LayerId, link.Link.LinkValueId, ownership);
                if (node is not null)
                    link.Children.Add(node);
                else
                    link.CompleteMembership = false;
            }
        }

        private PlacementNode? CollectPlacementNode(GridPlacementGraph graph, string id, PlacementNode parent,
            HashSet<string> visiting, int depth, string? layerId = null, string? sourceLinkId = null,
            NeoValueOwnership? ownership = null)
        {
            graph.Dependencies.Add(id);
            if (client.ResolveValueRow(id) is not ObjectMemberValue { classId: { } linkClassId } row || row.IsRemoved)
                return null;
            if (depth > MaxCompositionDepth || !visiting.Add(id))
                throw new NeoPlacementValidationException("placement-containment-cycle", $"World composition at '{id}' is cyclic or exceeds {MaxCompositionDepth} levels.");
            var node = new PlacementNode(row)
            {
                Parent = parent,
                PlacementLayerId = layerId,
                SourceLinkId = sourceLinkId,
                Ownership = ownership,
                RootObjectId = parent.RootObjectId,
                ParentObjectId = parent.PlacementLayerId is null ? parent.ParentObjectId : parent.Row.id,
            };
            if (layerId is not null && node.RootObjectId is null)
            {
                node.IsRootPlacement = true;
                node.RootObjectId = id;
            }

            bool tileLink = client.HasWorldKind(linkClassId, "tileLayerLink");
            bool objectLink = client.HasWorldKind(linkClassId, "objectLayerLink");
            if (tileLink || objectLink)
            {
                string key = tileLink ? "Tiles" : "Objects";
                if (client.ResolveClassChildRow(row, key) is ArrayMemberValue list)
                {
                    graph.Dependencies.Add(list.id);
                    string target = NeoWorldLayerLinkResolver.ResolveTargetLayerClassId(client, id, linkClassId, tileLink);
                    node.Link = new NeoGridLayerLinkModel(id, linkClassId, target, null, list.id, tileLink);
                }
            }

            ReadTransform(node);

            if (node.Link is { IsTileLink: false })
                CollectPlacementMembers(graph, node, visiting, depth);
            if (client.ResolveClassChildRow(row, "Children") is ArrayMemberValue children)
            {
                foreach (string childId in ResolveListEntryIds(children.id, graph.Dependencies))
                {
                    var child = CollectPlacementNode(graph, childId, node, visiting, depth + 1);
                    if (child is not null)
                        node.Children.Add(child);
                }
            }
            visiting.Remove(id);
            if (node.Link is null && layerId is null && node.Children.Count == 0)
                return null;
            if (!graph.Nodes.TryAdd(id, node))
                throw new NeoPlacementValidationException("placement-owner-ambiguous", $"World object '{id}' has multiple owners.");
            node.CarriesTiles = node.Link is { IsTileLink: true } || node.Children.Exists(child => child.CarriesTiles);
            graph.TrackTransform(node);
            if (node.Link is { } retainedLink)
            {
                var ids = retainedLink.IsTileLink ? graph.TileLayerIds : graph.ObjectLayerIds;
                if (!ids.Contains(retainedLink.LayerId))
                    ids.Add(retainedLink.LayerId);
            }
            return node;
        }
    }

    /// <summary>Whether a primitive keeps the placement graph it builds, and from which rows.</summary>
    internal enum NeoPlacementGraphRetention
    {
        /// <summary>Rebuilt on every read.</summary>
        None,
        /// <summary>Kept as first read, in whatever candidate scope is open: one validation's graph.</summary>
        Scoped,
        /// <summary>Kept and always built from committed rows: a lookup cache's graph, which commits patch.</summary>
        Committed,
    }
}
