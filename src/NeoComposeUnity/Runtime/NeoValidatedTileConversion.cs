// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// A geometry-preserving direct tile placement conversion proven by the
    /// shared placement validator. The lookup cache can update this placement
    /// without rebuilding its layer.
    /// </summary>
    internal sealed class NeoValidatedTileConversion
    {
        internal NeoValidatedTileConversion(
            string gridValueId,
            string layerId,
            string placementValueId,
            string nextClassId,
            string nextCellValueId,
            double nextUpdatedAtMs)
        {
            GridValueId = gridValueId;
            LayerId = layerId;
            PlacementValueId = placementValueId;
            NextClassId = nextClassId;
            NextCellValueId = nextCellValueId;
            NextUpdatedAtMs = nextUpdatedAtMs;
        }

        internal string GridValueId
        {
            get;
        }
        internal string LayerId
        {
            get;
        }
        internal string PlacementValueId
        {
            get;
        }
        internal string NextClassId
        {
            get;
        }
        internal string NextCellValueId
        {
            get;
        }
        internal double NextUpdatedAtMs
        {
            get;
        }
    }

    public partial class NeoClient
    {
        private bool TryValidateDirectTileConversions(NeoWritePlan plan, WriteValidationScratch scratch, NeoTileRecolor? ranges = null)
        {
            if (plan.Bindings.Count != 0 || plan.Rows.Count == 0)
                return false;

            // Most writes convert no tile, so nothing is allocated until one does.
            List<(
                (NeoValueOwnership ownership, string id) key,
                ObjectMemberValue next,
                string nextCellValueId)>? conversions = null;
            foreach (var pair in plan.Rows)
            {
                if (pair.Value is not ObjectMemberValue next
                    || next.IsRemoved
                    || !TryGetCommittedOverlaidValue(
                        pair.Key.ownership,
                        next.id,
                        out ObjectMemberValue? previous)
                    || previous.IsRemoved
                    || previous.classId == next.classId
                    || string.IsNullOrEmpty(previous.classId)
                    || string.IsNullOrEmpty(next.classId)
                    || !HasWorldKind(previous.classId, "tile")
                    || !HasWorldKind(next.classId, "tile"))
                {
                    continue;
                }
                if (!plan.TryGetOwnership(next.id, out NeoValueOwnership effectiveOwnership)
                    || effectiveOwnership != pair.Key.ownership
                    || !ReferenceEquals(plan.Resolve(next.id), next)
                    || next.value is not { Count: 1 }
                    || !next.value.TryGetValue("Cell", out string? nextCellValueId)
                    || string.IsNullOrEmpty(nextCellValueId)
                    || previous.value is not { Count: 1 }
                    || !previous.value.TryGetValue("Cell", out string? previousCellValueId)
                    || previousCellValueId != nextCellValueId
                    || next.hasInstanceConstructorId
                    || next.constructorArgs is not null
                    || next.instanceVariantId is not null
                    || next.instanceVariantRowValueId is not null
                    || next.hasInstanceAppliedVariant
                    || next.genericBindings is not null
                    || next.mark is not null
                    || next.containerId != previous.containerId
                    || next.mapKey != previous.mapKey
                    || next.sourceValueId != previous.sourceValueId
                    || !next.createdAt.Equals(previous.createdAt)
                    || plan.Resolve(pair.Key.ownership, nextCellValueId!)
                        is not Vector2MemberValue { value: not null } nextCell
                    || nextCell.id != nextCellValueId
                    || !TryResolveCommittedTileCellRow(
                        pair.Key.ownership,
                        previous,
                        out Vector2MemberValue? previousCell)
                    || !SameCellExceptPartition(previousCell!, nextCell)
                    || !NeoNumbers.IsWhole(nextCell.value.x)
                    || !NeoNumbers.IsWhole(nextCell.value.y)
                    || nextCell.value.x < int.MinValue
                    || nextCell.value.x > int.MaxValue
                    || nextCell.value.y < int.MinValue
                    || nextCell.value.y > int.MaxValue)
                {
                    return false;
                }
                (conversions ??= new()).Add((pair.Key, next, nextCellValueId!));
            }
            if (conversions is null)
                return false;
            var conversionRootIds = new HashSet<string>();
            var conversionRootKeys = new HashSet<(NeoValueOwnership ownership, string id)>();
            var allowedCells = new HashSet<(NeoValueOwnership ownership, string id)>();
            foreach (var conversion in conversions)
            {
                conversionRootIds.Add(conversion.next.id);
                conversionRootKeys.Add(conversion.key);
                allowedCells.Add((conversion.key.ownership, conversion.nextCellValueId));
            }
            foreach (var pair in plan.Rows)
            {
                if (conversionRootKeys.Contains(pair.Key) || ranges?.Rows.ContainsKey(pair.Key.id) == true)
                    continue;
                if (!allowedCells.Contains(pair.Key)
                    || pair.Value is not Vector2MemberValue { value: not null })
                {
                    return false;
                }
            }
            if (candidateReplay is not null)
            {
                foreach (string id in candidateReplay.AffectedRoots)
                {
                    if (!conversionRootIds.Contains(id))
                        return false;
                }
            }

            var validated = new List<NeoValidatedTileConversion>(conversions.Count);
            Dictionary<string, HashSet<string>>? membership = null;
            foreach (var conversion in conversions)
            {
                if (!TryResolveDirectTileRoute(
                        plan,
                        conversion.next,
                        scratch,
                        ranges,
                        ref membership,
                        out string? gridValueId,
                        out NeoGridLayerLinkModel? link))
                {
                    return false;
                }
                if (ranges != null && (ranges.GridId != gridValueId || ranges.LayerId != link!.LayerId))
                    return false;
                ValidateTileRow(conversion.next.id);
                if (ResolveValueRow(gridValueId!)
                    is not ObjectMemberValue { classId: not null } grid)
                {
                    return false;
                }
                ValidateLayerClass(conversion.next.classId!, link!.LayerId, grid.classId!, tile: true);
                validated.Add(new NeoValidatedTileConversion(
                    gridValueId!,
                    link.LayerId,
                    conversion.next.id,
                    conversion.next.classId!,
                    conversion.nextCellValueId,
                    conversion.next.tilePlacedAt ?? conversion.next.updatedAt.EpochMilliseconds));
            }
            (plan.ValidatedTileConversions ??= new()).AddRange(validated);
            return true;
        }

        private bool TryResolveCommittedTileCellRow(
            NeoValueOwnership ownership,
            ObjectMemberValue tile,
            out Vector2MemberValue? cell)
        {
            cell = null;
            if (tile.value is null || !tile.value.TryGetValue("Cell", out var cellId))
                return false;
            if (!TryGetCommittedOverlaidValue(
                    ownership,
                    cellId,
                    out Vector2MemberValue? stored))
                return false;
            cell = stored;
            return stored.value is not null;
        }

        private bool TryResolveDirectTileRoute(
            NeoWritePlan plan,
            ObjectMemberValue placement,
            WriteValidationScratch scratch,
            NeoTileRecolor? ranges,
            ref Dictionary<string, HashSet<string>>? membership,
            out string? gridValueId,
            out NeoGridLayerLinkModel? link)
        {
            var pending = new Queue<string>();
            pending.Enqueue(placement.id);
            if (!string.IsNullOrEmpty(placement.containerId))
                pending.Enqueue(placement.containerId!);
            var visited = new HashSet<string>();
            var grids = new HashSet<string>();
            var links = new HashSet<string>();
            List<string> parents = scratch.parents;
            while (pending.Count != 0)
            {
                string id = pending.Dequeue();
                if (!visited.Add(id))
                    continue;
                MemberValue? row = plan.Resolve(id);
                if (row is ObjectMemberValue { classId: not null } objectRow)
                {
                    if (HasWorldKind(objectRow.classId, "tileGrid"))
                        grids.Add(id);
                    if (HasWorldKind(objectRow.classId, "tileLayerLink"))
                        links.Add(id);
                }
                string? containerId = row?.containerId;
                if (!string.IsNullOrEmpty(containerId))
                    pending.Enqueue(containerId!);
                // Containment only, as the validator walks: a row that
                // references the grid does not place this tile. The
                // container is queued already, so its edge needs no test.
                parents.Clear();
                CollectPlacementParents(id, parents);
                plan.CollectParentCandidates(id, parents);
                foreach (string parent in parents)
                    if (parent != containerId && IsPlacementEdge(plan, scratch, parent, id))
                        pending.Enqueue(parent);
            }
            gridValueId = grids.Count == 1 ? NeoCollections.Only(grids) : null;
            string? linkValueId = links.Count == 1 ? NeoCollections.Only(links) : null;
            NeoReadOnlyTileGridPrimitive? primitive = gridValueId is not null && scratch.primitives.TryGetValue(gridValueId, out var found)
                ? found
                : null;
            link = null;
            if (primitive == null || linkValueId == null)
                return false;
            link = primitive.ResolveGridLink(linkValueId);
            if (link is { IsTileLink: true } && link.ListValueId == placement.containerId)
                return true;
            if (ranges == null)
                return false;

            // A carried tile's link is nested under an object. For a mixed
            // recolor, verify its unique route and membership in the candidate
            // graph, including rows which have only a forward containment edge.
            if (!primitive.PlacementGraph.Nodes.TryGetValue(linkValueId, out var node) || !node.Enabled ||
                node.Link is not { IsTileLink: true, ListValueId: { } listId } candidate ||
                (placement.containerId != null && placement.containerId != listId))
                return false;
            if (placement.containerId == null)
            {
                membership ??= new();
                if (!membership.TryGetValue(listId, out var entries))
                {
                    if (plan.Resolve(listId) is not ArrayMemberValue { value: { } ids })
                        return false;
                    membership[listId] = entries = new HashSet<string>(ids, StringComparer.Ordinal);
                }
                if (!entries.Contains(placement.id))
                    return false;
            }
            link = candidate;
            return true;
        }

        private static bool SameCellExceptPartition(
            Vector2MemberValue previous,
            Vector2MemberValue next)
        {
            if (ReferenceEquals(previous, next))
                return true;
            var previousJson = JObject.FromObject(previous);
            var nextJson = JObject.FromObject(next);
            return JToken.DeepEquals(previousJson, nextJson);
        }
    }
}
