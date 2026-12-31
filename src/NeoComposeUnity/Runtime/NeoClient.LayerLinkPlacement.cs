// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using NeoCompose.Runtime.NeoScript;
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        internal NeoPlacementOutcome TrySpawnChild(NeoGeneratedClassValue parent, Vector2Int cell, NeoGeneratedClassValue child, NeoScript.NSGetterEvaluator.Context? aliasContext = null)
        {
            if (!ReferenceEquals(parent.Client, this) || !ReferenceEquals(child.Client, this))
                throw new ArgumentException("Parent and child must belong to the same client.");
            if (!HasWorldKind(parent.classId, "object") || !HasWorldKind(child.classId, "objectBase"))
                return NeoPlacementOutcome.Error("placement-class-invalid", "TrySpawn requires a NeoObject parent and a NeoObjectBase child.");
            try
            {
                var collection = parent.WritableBackingNode
                    .Get<NeoMemberList>("Children");
                if (collection is not NeoMemberListWritable list || list.ownership == NeoValueOwnership.Asset)
                    throw new InvalidOperationException("Cannot spawn into immutable Children.");
                var placement = CheckPlacementOwnership(list.ownership, child);
                var (gridId, offset) = WorldPlacementOffset(parent.valueId!);
                var origin = NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(offset.x, offset.y);
                long x = (long)cell.x - origin.x;
                long y = (long)cell.y - origin.y;
                if (x < int.MinValue || x > int.MaxValue || y < int.MinValue || y > int.MaxValue)
                    return NeoPlacementOutcome.Error("object-position-invalid", "Child position exceeds the integer cell range.");
                using var immediate = new NeoWritePlan.Immediate(this);
                var plan = immediate.Plan;
                plan.PlacementGridId = gridId;
                PrepareConstructedPlacement(plan, list, child, (cell.x - offset.x, cell.y - offset.y), tile: false, placement);
                using (ReadCandidate(plan))
                {
                    var root = (ObjectMemberValue)ResolveValueRow(parent.valueId!)!;
                    ValidateCompositionChildren(root);
                    if (gridId is null)
                        ValidateDetachedWorldContent(root);
                }
                RetargetPlacementAliases(plan, aliasContext);
                plan.Commit();
                return NeoPlacementOutcome.Success();
            }
            catch (NeoPlacementValidationException error)
            {
                return NeoPlacementOutcome.Error(error.ErrorCode, error.Message);
            }
        }

        internal bool TryMoveRecent(NeoScriptObject temp, (double x, double y, double z) v)
        {
            if (worldDepth == 0 || !temp.HasCurrentPlacement(this) ||
                hasListenerSources || OnSaveValueChanged != null || temp.privatePlacement is not { Position: not null } stored ||
                !Finite(v.x) || !Finite(v.y) || !Finite(v.z) || temp.attachedId == null ||
                !stored.Grid!.MoveRecent(temp.attachedId, (v.x, v.y)))
                return false;
            stored.Position = v;
            stored.positionUpdated = PersistedData.updatedAt = NeoTimestamp.Now();
            foreignWriteRevision = ++WriteRevision;
            NodeRevision++;
            if (loader is NeoSaveSynchronizer)
                RaiseSaveValueChanged(temp.attachedId);
            return true;
        }
        private bool CanDeferMembershipChange(NeoMemberList list) =>
            list.CanDeferMembershipChange && list.value?.id is { } id
            && (!writableValueSubscriptions.TryGetValue(id, out var watchers) || ReferenceEquals(watchers, list));

        internal bool PlaceInline(NeoTileGridLookupCache cache, string layer, NeoMemberListWritable list, ArrayMemberValue links, NeoScriptObject local, Vector2Int cell, NSGetterEvaluator.Context ctx)
        {
            if (worldDepth == 0 || !CommitsLeavesDirectly || OnSaveValueChanged != null || !CanReadPrivatePlacement ||
                hasListenerSources || containerNotificationSuspensions != 0 || !cache.CanCoalesce ||
                list.EntryMember.extendsMemberId != null || list.EntryMember.storageKey != null || !CanDeferMembershipChange(list) ||
                !cache.Primitive.PlacementGraph.LinksByList.TryGetValue(links.id, out var parent) || parent.Parent != null || parent.Link is not { IsTileLink: false } ||
                !parent.CompleteMembership || parent.Offset != (0d, 0d) || !cache.DirectChildrenOnly(layer, parent))
                return false;
            if (!NeoGeneratedTypesSupport.CreatePacked(local, ctx, links.id, NormalizeMapKey(links.mapKey), cell, out var root))
                return false;
            string id = root.id;
            saveData.values.Add(id, root);
            pendingFields.Add(id, root);
            root.inlineFields!.Place(root, local);
            local.FinishPlacement();
            if (root.StoredCount != 0)
                IndexPlacementParent(NeoValueOwnership.Save, root);
            AddMembership(saveEntriesByContainer, saveContainerByRow, id, root.containerId!);
            if (loader is NeoSaveSynchronizer)
                RaiseSaveValueChanged(id);
            NodeRevision++;
            foreignWriteRevision = ++WriteRevision;
            PersistedData.updatedAt = root.updatedAt;
            InvalidateGetterMemoForRow(root.containerId!, containerChange: true);
            RefreshSharedEvaluationRow(NeoValueOwnership.Save, root.containerId!);
            list.DeferMembershipChange();
            cache.AppendEmpty(parent, root, cell, layer);
            local.PlacementRow = root;
            root.inlineFields.Revision = NodeRevision;
            return true;
        }

        internal NeoPlacementOutcome TryPlaceLayerEntry(
            NeoGeneratedClassValue link, Vector2Int cell, NeoPlacementEntry entry, bool tile,
            NeoValueOwnership? tileOverlayOwnership = null, NeoWritePlan? preparedPlan = null,
            NeoScript.NSGetterEvaluator.Context? aliasContext = null)
        {
            if (!ReferenceEquals(link.Client, this) || !ReferenceEquals(entry.Client, this))
                throw new ArgumentException("The layer link and placement must belong to the same client.");
            string linkId = link.valueId ?? throw new InvalidOperationException("Layer link has no backing row.");
            if (!HasWorldKind(link.classId, tile ? "tileLayerLink" : "objectLayerLink"))
                throw new ArgumentException("Placement receiver has the wrong layer link kind.", nameof(link));
            if (!HasWorldKind(entry.ClassId, tile ? "tile" : "object"))
                return NeoPlacementOutcome.Error("placement-class-invalid", tile ? "TrySet requires a NeoTile." : "TrySpawn requires a placeable NeoObject.");
            try
            {
                string layerId = NeoWorldLayerLinkResolver.ResolveTargetLayerClassId(this, linkId, link.classId!, tile);
                string relation = tile ? InternalRecordRelationKinds.WorldTileCompatibleLayer : InternalRecordRelationKinds.WorldObjectCompatibleLayer;
                if (!InternalRecordRelations.HasTarget(relation, entry.ClassId!, layerId))
                    return NeoPlacementOutcome.Error("placement-layer-incompatible", $"Class '{entry.ClassId}' is not compatible with layer '{layerId}'.");
                string collectionKey = tile ? "Tiles" : "Objects";
                var collection = link.WritableBackingNode
                    .Get<NeoMemberList>(collectionKey);
                if (tile && LayerLinkPlacementOrigin(link).gridId is { } world)
                {
                    var store = collection.ownership == NeoValueOwnership.Asset ? tileOverlayOwnership : collection.ownership;
                    if (store is NeoValueOwnership.Session or NeoValueOwnership.Save)
                    {
                        var owner = store == NeoValueOwnership.Session ? NeoTileGridPrimitive.ResolveForSession(this, world) : NeoTileGridPrimitive.ResolveForSave(this, world);
                        if (owner.LookupCache.TileRanges(layerId)?.At(cell) is { } ranges)
                        {
                            foreach (var range in ranges)
                            {
                                var d = cell - range.Anchor.Cell;
                                if (range.Anchor.SourceTileLayerLinkId != linkId || (uint)d.x >= (uint)range.Width || (uint)d.y >= (uint)range.Height)
                                    continue;
                                // TrySet(cell, new Tile()) has no alias to rebind. On a
                                // range the coordinate replaces its only stored field.
                                if (entry.Local is { } temporaryTile && owner.Lifecycle == null && preparedPlan == null)
                                {
                                    var direct = new NeoWritePlan(this);
                                    StageTileCell(direct, store.Value, range, cell, temporaryTile.plan.classId, placed: true);
                                    PreparePointRecolor(direct, store.Value, range, cell, temporaryTile.plan.classId);
                                    direct.Commit();
                                    temporaryTile.FinishPlacement();
                                    return NeoPlacementOutcome.Success();
                                }
                                if (entry.Local is { } observed)
                                    entry = NeoLayerLinkRuntime.View(observed, aliasContext!);
                                if (entry.ValueId is not string entryIdForRange || ResolveValueRow(entryIdForRange) is not ObjectMemberValue incoming)
                                    return NeoPlacementOutcome.Error("tile-instance-invalid", "Expected a constructed tile.");
                                if (incoming.value != null)
                                    foreach (var field in incoming.value.Keys)
                                        if (field != "Cell")
                                            return NeoPlacementOutcome.Error("tile-instance-member", "Only Cell can be stored on a tile.");
                                var transfer = CheckPlacementOwnership(store.Value, entry);
                                var write = preparedPlan ?? new NeoWritePlan(this);
                                StageTileCell(write, store.Value, range, cell, entry.ClassId!, placed: true);
                                if (entryIdForRange != range.Id(cell))
                                    StageTileRemoval(write, transfer.store, incoming, collection.EntryMember);
                                AttachTileAfterCommit(write, entry, collection, transfer.store, store.Value, range, cell, aliasContext);
                                if (owner.Lifecycle != null || preparedPlan != null)
                                    ValidatePlacementCandidate(write);
                                else
                                    PreparePointRecolor(write, store.Value, range, cell, entry.ClassId!, entryIdForRange);
                                if (owner.Lifecycle != null)
                                    owner.BeforeLinkPlacement(linkId, layerId, cell, entry.RequireView(), true);
                                if (preparedPlan == null)
                                    write.Commit();
                                return NeoPlacementOutcome.Success();
                            }
                        }
                    }
                }
                if (tile && entry.Local is { } standalone)
                    entry = NeoLayerLinkRuntime.View(standalone, aliasContext!);
                if (collection.ownership == NeoValueOwnership.Asset && tile && tileOverlayOwnership is NeoValueOwnership.Save or NeoValueOwnership.Session)
                    return TryPlaceConstructedTileOverlay(link, collection, entry.RequireView(), cell, layerId, tileOverlayOwnership.Value, aliasContext);
                if (collection.ownership == NeoValueOwnership.Asset)
                    throw new InvalidOperationException($"Cannot place content into immutable layer-link collection '{collectionKey}'.");
                if (collection is not NeoMemberListWritable list)
                    throw new InvalidOperationException($"Layer-link collection '{collectionKey}' has no writable storage view.");
                var (gridId, offset) = WorldPlacementOffset(linkId);
                var origin = NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(offset.x, offset.y);
                long localX = (long)cell.x - origin.x;
                long localY = (long)cell.y - origin.y;
                if (localX < int.MinValue || localX > int.MaxValue || localY < int.MinValue || localY > int.MaxValue)
                    return NeoPlacementOutcome.Error("tile-cell-invalid", "Placement cell exceeds the supported integer range.");
                // Tiles occupy integral cells. Objects preserve the fractional
                // offset of their parent, including a carried layer link.
                (double x, double y) localCell = tile ? (localX, localY) : (cell.x - offset.x, cell.y - offset.y);
                NeoTileGridPrimitive? grid = gridId is null ? null
                    : list.ownership == NeoValueOwnership.Session
                        ? NeoTileGridPrimitive.ResolveForSession(this, gridId)
                        : NeoTileGridPrimitive.ResolveForSave(this, gridId);
                // A hook can observe the original object before commit.
                // Keep attachment and its Session identity in that case.
                if (entry.Local is { } local && (grid is null || grid.Lifecycle is not null
                    || preparedPlan is not null || !list.IsUnordered || list.value?.value is not { Length: 0 }
                    || list.ownership != NeoValueOwnership.Save
                    || ChildOwnership(list.EntryMember, list.ownership) != NeoValueOwnership.Save))
                    entry = NeoLayerLinkRuntime.View(local, aliasContext!);
                var placement = entry.Local is null ? CheckPlacementOwnership(list.ownership, entry) : default;
                if (!tile && grid is not null)
                {
                    NeoPlacementOutcome? conflict = grid.ObjectPlacementConflict(layerId, cell, entry.ClassId!, entry.ValueId);
                    if (conflict is not null)
                        return conflict;
                    // The validated insertion ranks the new object in the
                    // committed graph, which a candidate read must not build.
                    _ = grid.LookupCache.Primitive.PlacementGraph;
                }
                if (grid?.Lifecycle is not null && entry.View is null)
                    entry = entry.RequireView();
                using var immediate = preparedPlan is null ? new NeoWritePlan.Immediate(this) : default;
                var plan = preparedPlan ?? immediate.Plan;
                plan.PlacementGridId = gridId;
                if (tile && preparedPlan is null && grid is not null && list.value?.id is string listId
                    && grid.LookupCache.CoversTileLink(layerId, linkId, listId, origin))
                {
                    foreach (var previous in grid.LookupCache.TilesForReplacement(layerId, linkId, cell))
                        list.PrepareRemoveUnorderedEntry(plan, previous.PlacementValueId);
                }
                else if (tile)
                {
                    var tileCell = new Vector2Int((int)localX, (int)localY);
                    foreach (string id in list.ResolveEntryValueIds())
                        if (ResolveValueRow(id) is ObjectMemberValue existing && PlacementCell(existing) == tileCell)
                            list.PrepareRemoveUnorderedEntry(plan, id);
                }
                string? entryId = entry.ValueId;
                if (entry.Local is { } fresh)
                {
                    entryId = NeoGeneratedTypesSupport.StageLocalPlacement(fresh, plan, list, localCell, aliasContext!);
                }
                else
                    PrepareConstructedPlacement(plan, list, entry, localCell, tile, placement, preparedPlan is not null);
                if (entry.Local is not null && gridId is not null && !tile && plan.FreshPlacementVersion == plan.Version)
                    plan.ObjectInsertion = (gridId, layerId, list.value!.id, entryId!);
                else if (!tile && gridId is not null)
                {
                    using (ReadCandidate(plan))
                    {
                        var owner = (ObjectMemberValue)ResolveValueRow(linkId)!;
                        var candidateList = (ArrayMemberValue)ResolveClassChildRow(owner, "Objects")!;
                        plan.ObjectInsertion = (gridId, layerId, candidateList.id, entryId!);
                    }
                }
                if (gridId is null)
                    using (ReadCandidate(plan))
                        ValidateDetachedLayerLink(linkId, tile);
                if (grid?.Lifecycle is not null || preparedPlan is not null)
                    ValidatePlacementCandidate(plan);
                if (grid?.Lifecycle is not null)
                    grid.BeforeLinkPlacement(linkId, layerId, cell, entry.View!, tile);
                if (entry.Local is null)
                    RetargetPlacementAliases(plan, aliasContext);
                if (tile && grid != null)
                    AttachNewTile(plan, entry, list, list.ownership, linkId, cell, new Vector2Int((int)localX, (int)localY), aliasContext);
                if (preparedPlan is null)
                    plan.Commit();
                return NeoPlacementOutcome.Success();
            }
            catch (NeoPlacementValidationException error)
            {
                return NeoPlacementOutcome.Error(error.ErrorCode, error.Message);
            }
        }

        // Lifecycle hooks must see a valid placement. Commit validates the final
        // plan again, so only that pass can publish index changes.
        internal void ValidatePlacementCandidate(NeoWritePlan plan)
        {
            var validation = plan.Open();
            try
            {
                using (ReadCandidate(plan))
                    ValidateWritePlan(plan);
            }
            finally
            {
                plan.Rollback(validation);
                plan.DiscardValidation();
            }
        }

        // The grid and link entry points stage the position and adoption in one
        // plan, so a rejected placement does not move or consume its argument.
        internal void PrepareConstructedPlacement(
            NeoWritePlan plan, NeoMemberListWritable list, NeoPlacementEntry entry,
            (double x, double y) cell, bool tile, (NeoValueOwnership store, long? transferRevision) placement, bool prepared = false)
        {
            string id = PreparePlacementCoordinate(plan, entry, cell, tile, placement, prepared);
            list.PrepareAddSerialized(plan, NeoValueWritePayload.FromValueReference(id, entry.View));
        }

        private string PreparePlacementCoordinate(NeoWritePlan plan, NeoPlacementEntry entry, (double x, double y) cell, bool tile, (NeoValueOwnership store, long? transferRevision) placement, bool prepared = false)
        {
            string id = entry.ValueId ?? throw new InvalidOperationException("Placement has no backing row.");
            // Earlier removals, staged transfers and nested writes can change
            // who owns an entry. Only a clean plan keeps the check.
            if (!prepared && plan.Version == 0 && placement.transferRevision == plan.BaseRevision)
                plan.CheckedSessionMove = (id, plan.BaseRevision);
            else if (placement.transferRevision is not null
                && OwnedValueGraphCollidesWithOwnership(NeoValueOwnership.Session, PersistedOwnership,
                    id, entry.View?.BackingNode.member, new()))
                throw PlacementOwnershipConflict(id);
            SetPlacementCoordinate(plan, id, cell, tile, placement.store);
            return id;
        }

        private void SetPlacementCoordinate(NeoWritePlan plan, string id, (double x, double y) cell, bool tile, NeoValueOwnership ownership)
        {
            if (!TryGetValue(ownership, id, out ObjectMemberValue? source))
                throw new InvalidOperationException($"Constructed placement '{id}' has no class row.");
            string key = tile ? "Cell" : "Position";
            MemberValue? prior = ResolveClassChildRow(source, key, ownership);
            MemberValue coordinate;
            if (tile)
            {
                var next = prior is Vector2MemberValue vector
                    ? (Vector2MemberValue)CloneRowForWrite(vector)
                    : new Vector2MemberValue { createdAt = NeoTimestamp.Now() };
                next.value = new NeoVector2Value { x = cell.x, y = cell.y };
                coordinate = next;
            }
            else
            {
                var next = prior is Vector3MemberValue vector
                    ? (Vector3MemberValue)CloneRowForWrite(vector)
                    : new Vector3MemberValue { createdAt = NeoTimestamp.Now() };
                next.value = new NeoVector3Value { x = cell.x, y = cell.y, z = (prior as Vector3MemberValue)?.value?.z ?? 0 };
                coordinate = next;
            }
            if (prior is null || source.StoredFieldId(key) != prior.id)
            {
                coordinate.id = Guid.NewGuid().ToString();
                var row = (ObjectMemberValue)CloneRowForWrite(source);
                (row.value ??= new Dictionary<string, string>())[key] = coordinate.id;
                plan.Set(ownership, row);
            }
            coordinate.updatedAt = NeoTimestamp.Now();
            coordinate.mapKey = source.mapKey;
            plan.Set(ownership, coordinate);
        }

        private NeoPlacementOutcome TryPlaceConstructedTileOverlay(
            NeoGeneratedClassValue link, NeoMemberList collection, NeoGeneratedClassValue entry,
            Vector2Int cell, string layerId, NeoValueOwnership ownership, NeoScript.NSGetterEvaluator.Context? aliasContext)
        {
            var placement = CheckPlacementOwnership(ownership, entry);
            var (gridId, origin) = LayerLinkPlacementOrigin(link);
            if (gridId is null)
                throw new InvalidOperationException("Tile overlays require an owning grid.");
            var grid = ownership == NeoValueOwnership.Session
                ? NeoTileGridPrimitive.ResolveForSession(this, gridId)
                : NeoTileGridPrimitive.ResolveForSave(this, gridId);
            long localX = (long)cell.x - origin.x, localY = (long)cell.y - origin.y;
            if (localX < int.MinValue || localX > int.MaxValue || localY < int.MinValue || localY > int.MaxValue)
                return NeoPlacementOutcome.Error("tile-cell-invalid", "Placement cell exceeds the supported integer range.");
            var local = new Vector2Int((int)localX, (int)localY);
            using var immediate = new NeoWritePlan.Immediate(this);
            var plan = immediate.Plan;
            plan.PlacementGridId = gridId;
            foreach (var existing in grid.LookupCache.TilesForReplacement(layerId, link.valueId!, cell))
            {
                string existingId = existing.PlacementValueId;
                StageOwnedRemoval(plan, ownership, existingId, collection.EntryMember,
                    values.ContainsKey(existingId) || !plan.TryGetWritable(ownership, existingId, out _));
            }
            string id = PreparePlacementCoordinate(plan, entry, (local.x, local.y), true, placement);
            string importedId = collection.ImportUnorderedEntry(plan, ownership, collection.value!, id, out bool moved);
            if (moved)
            {
                var payload = NeoValueWritePayload.FromValueReference(id, entry);
                plan.AfterCommit(() => payload.RetargetMovedReference(this, collection.EntryMember, importedId, ownership));
            }
            ValidatePlacementCandidate(plan);
            grid.BeforeLinkPlacement(link.valueId!, layerId, cell, entry, true);
            RetargetPlacementAliases(plan, aliasContext);
            AttachNewTile(plan, entry, collection, ownership, link.valueId!, cell, local, aliasContext);
            plan.Commit();
            return NeoPlacementOutcome.Success();
        }

        private void AttachNewTile(NeoWritePlan plan, NeoPlacementEntry entry, NeoMemberList list, NeoValueOwnership ownership, string linkId, Vector2Int cell, Vector2Int local, NeoScript.NSGetterEvaluator.Context? context)
        {
            var id = entry.ValueId!;
            if (!plan.TryGetWritable(ownership, id, out var writable) || writable is not ObjectMemberValue row)
                return;
            var next = (ObjectMemberValue)CloneRowForWrite(row);
            next.tileSize = new[] { 1, 1 };
            plan.Set(ownership, next);
            var anchor = new NeoTilePlacementRecord(id, id, cell, next.classId!, ownership, 0, linkId, null, next.updatedAt.EpochMilliseconds, next.StoredFieldId("Cell"));
            AttachTileAfterCommit(plan, entry, list, ownership, ownership, new NeoTileRange(anchor, next, local), cell, context);
        }

        private void StageTileRemoval(NeoWritePlan plan, NeoValueOwnership store, ObjectMemberValue tile, Member member)
        {
            if (tile.StoredFieldId("Cell", expand: false) is { } cell)
            {
                using var parents = new PlacementParents(this, cell);
                foreach (string parent in parents.Ids)
                {
                    if (parent == tile.id)
                        continue;
                    // Removing the temporary tile cannot retire a coordinate
                    // that another row still references.
                    StageOwnedRemoval(plan, store, tile.id, member, false, new HashSet<string> { cell }, null);
                    return;
                }
            }
            StageOwnedRemoval(plan, store, tile.id, member);
        }

        private void AttachTileAfterCommit(NeoWritePlan plan, NeoPlacementEntry entry, NeoMemberList list, NeoValueOwnership source, NeoValueOwnership target, NeoTileRange range, Vector2Int cell, NeoScript.NSGetterEvaluator.Context? context)
        {
            string id = entry.ValueId!;
            plan.AfterCommit(() =>
            {
                if (ResolveValueRow(range.Row.id) is not ObjectMemberValue { tileSize: not null } row || row.IsRemoved)
                    return;
                var current = new NeoTileRange(range.Anchor, row, range.Local);
                var view = TileView(current, cell);
                if (view.AssetClassId.Length == 0)
                    return;
                if (context != null)
                    NeoScript.NSGetterEvaluator.RetargetCachedRowAfterShadow(context, entry.View, source, id, target, view.PlacementValueId);
                NeoValueWritePayload.RetargetMovedView(this, entry.View, list.EntryMember, view.PlacementValueId, target);
            });
        }

        // The caller can hold a private or retired evaluation cache. Shared
        // aliases move during publication; this context must follow too.
        private void RetargetPlacementAliases(NeoWritePlan plan, NeoScript.NSGetterEvaluator.Context? context)
        {
            if (context is null)
                return;
            plan.AfterCommit(() => NeoScript.NSGetterEvaluator.RetargetCachedRowsAfterMove(
                context, NeoValueOwnership.Session, PersistedOwnership,
                plan.DetachedMoveVersion == plan.Version && plan.PromotedRows is { } moved ? moved : PromotedIds()));

            IEnumerable<string> PromotedIds()
            {
                foreach (var row in plan.Rows)
                    if (row.Key.ownership == NeoValueOwnership.Session && row.Value is null
                        && plan.Rows.TryGetValue((PersistedOwnership, row.Key.id), out var target)
                        && target is { IsRemoved: false })
                        yield return row.Key.id;
            }
        }

        // Direct grid links already store grid cells. Carried links project
        // through their owning object's rounded cell and composition offsets.
        internal (string? gridId, Vector2Int origin) LayerLinkPlacementOrigin(NeoGeneratedClassValue link)
            => WorldPlacementOrigin(link.valueId!);

        internal (string? gridId, Vector2Int origin) WorldPlacementOrigin(string valueId)
        {
            var (gridId, offset) = WorldPlacementOffset(valueId);
            return (gridId, NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(offset.x, offset.y));
        }

        internal (string? gridId, (double x, double y) offset) WorldPlacementOffset(string valueId) =>
            LocateGrid(TryTileAddress(valueId, out var tile) ? tile.range.Row.id : valueId, geometry: true);

        internal string? OwningGrid(string valueId) => LocateGrid(TryTileAddress(valueId, out var tile) ? tile.range.Row.id : valueId, geometry: false).gridId;

        // Spatial reads subscribe to the resolved placement and cell. The
        // search for its grid is not itself a read of the owning fields.
        internal void CommitPlacementReads(string id)
        {
            // The current grid is a safe hint for an indexed receiver. A
            // transfer touches its old grid too. Unknown origins must settle
            // ownership before following their links.
            if (HasPendingGridWrites)
                CommitScriptWritesForGrid(PlacementGrid(id)?.Primitive.GridValueId);
        }

        internal string? PlacementGridId(string id)
        {
            if (CanUsePlacementGraph && PlacementGrid(id) is { } cache)
                return cache.Primitive.GridValueId;
            return ResolveGridPath(id, geometry: false, observe: false).gridId;
        }

        internal bool CanReadPrivatePlacement => ReadsUnobserved
            ? gridChangesPending == 0
            : ReadsWithoutCapture && CanUsePlacementGraph;

        private bool CanUsePlacementGraph => gridChangesPending == 0 && CanMemoizeGetters
            && departedReads == DepartedReads.None && replayDefaultGraph == null
            && (scriptWriteBatch == null || !scriptWriteBatch.ChangesOwnership && !scriptWriteBatch.AffectsGrid);

        // The placement graph covers world nodes. Fields, inventory entries
        // and cold links can also have an area. Keep their resolved path in
        // the same reverse read index as a getter, so moving any edge drops
        // just its dependents. An area never depends on a position.
        private (string? gridId, (double x, double y) offset) LocateGrid(string valueId, bool geometry)
        {
            if (IndexedGridOf(valueId, out var offset) is string grid)
                return (grid, offset);
            if (!CanUsePlacementGraph)
                return ResolveGridPath(valueId, geometry);

            // A built placement carries its final offset. Subscribe to
            // transforms and placements once, never to sibling lists.
            if (geometry && !CapturesValueReads && PlacementGrid(valueId) is { } cache
                && cache.Primitive.CachedPlacementGraph is { } graph
                && graph.Nodes.TryGetValue(valueId, out var node))
            {
                for (var n = node; n != null; n = n.Parent)
                {
                    NoteRowRead(n.Row.id);
                    if (n.PositionRowId != null)
                        NoteRowRead(n.PositionRowId);
                }
                NoteRowRead(cache.Primitive.GridValueId);
                return (cache.Primitive.GridValueId, node.Offset);
            }

            var key = new GetterMemoKey(NeoValueOwnership.Asset, valueId,
                geometry ? "\0placement" : "\0area", NeoValueOwnership.Asset);
            if (FindMemoizedGetter(key) is { } found)
            {
                ReplayGetterReads(found);
                return ((string, (double, double)))found.scalar!;
            }
            var prior = BeginGetterReadCapture(edges: false);
            (string? gridId, (double x, double y) offset) result = default;
            try
            {
                result = ResolveGridPath(valueId, geometry);
                return result;
            }
            finally
            {
                var reads = EndGetterReadCapture(prior);
                if (result.gridId != null)
                    MemoizeGetter(key, result, null, reads);
                else
                    RecycleGetterCapture(reads);
            }
        }

        private (string? gridId, (double x, double y) offset) ResolveGridPath(string valueId, bool geometry, bool observe = true)
        {
            string current = valueId;
            bool stamped = false;
            (double x, double y) offset = default;
            // Placement validation rejects ambiguous ownership. Area queries
            // also follow pending transfers and non-placement containment.
            var seen = geometry ? RentIdSet() : null;
            try
            {
                for (int depth = 0; seen?.Add(current) ?? depth < 256; depth++)
                {
                    // The child's stamp owns this edge. Observing the list
                    // here would subscribe the query to every sibling edit.
                    MemberValue? row = null;
                    if (!stamped)
                    {
                        if (geometry)
                            row = ResolveValueRow(current);
                        else if (!TryGetValue(current, out row))
                            return default;
                        if (observe && (!geometry || row is ObjectMemberValue))
                            NoteRowRead(current);
                        if (row is ObjectMemberValue owner)
                        {
                            string? classId = owner.classId;
                            if (classId == null && TryInferMemberForValueId(current, out Member? member)
                                && member is ClassMember placing && placing.TryGetDeclaredClassId(out string declared))
                                classId = declared;
                            if (HasWorldKind(classId, "tileGrid"))
                                return (current, offset);
                            if (geometry)
                            {
                                var position = PlacementPosition(owner);
                                offset = (offset.x + position.x, offset.y + position.y);
                            }
                        }
                    }
                    if (geometry)
                    {
                        if (PlacementParent(current, row) is not string parent)
                            return default;
                        current = parent;
                    }
                    else if (TryGetGridQueryParent(current, out string? parentId, out stamped))
                        current = parentId;
                    else
                        return default;
                }
                if (geometry)
                    throw PlacementError("placement-containment-cycle", $"World value '{valueId}' has cyclic ownership.");
                return default;
            }
            finally
            {
                if (seen != null)
                    ReturnIdSet(seen);
            }
        }

        private string? PlacementParent(string id, MemberValue? child)
        {
            if (EffectiveContainer(child) is { Length: > 0 } container)
                return container;
            if (TryResolveVirtualPlacement(id, out var virtualPlacement))
                return virtualPlacement.parentValueId;
            string? found = null;
            using var parents = new PlacementParents(this, id);
            foreach (string candidate in parents.Ids)
            {
                MemberValue? parent = ResolveValueRow(candidate);
                bool owns = parent is ObjectMemberValue record && record.StoresChild(id)
                    || parent is ArrayMemberValue array && ArrayHolds(array, id);
                if (!owns)
                    continue;
                if (found is not null && found != candidate)
                    throw PlacementError("placement-owner-ambiguous", $"Placement '{id}' has multiple owning parents.");
                found = candidate;
            }
            return found;
        }

        private (double x, double y) PlacementPosition(ObjectMemberValue row)
        {
            if (ResolveClassChildRow(row, "Position") is not Vector3MemberValue { value: not null } position)
                return (0, 0);
            NoteRowRead(position.id);
            return (position.value.x, position.value.y);
        }

        private Vector2Int PlacementCell(ObjectMemberValue row) =>
            ResolveClassChildRow(row, "Cell") is Vector2MemberValue { value: not null } cell
                ? NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(cell.value.x, cell.value.y) : Vector2Int.zero;

        private void ValidateDetachedLayerLink(string linkId, bool tile)
        {
            ObjectMemberValue link = RequirePlacementClass(linkId, tile ? "tileLayerLink" : "objectLayerLink");
            ValidateDetachedWorldContent(link);
        }

        private void ValidateDetachedWorldContent(ObjectMemberValue root)
        {
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(this, root.id);
            var graph = primitive.BuildDetachedPlacementGraph(root);
            var occupied = new Dictionary<(string layer, Vector2Int cell), string>();
            foreach (var node in graph.Ordered)
            {
                if (node.PlacementLayerId is string layer)
                {
                    RequirePlacementClass(node.Row.id, "object");
                    ValidateObjectPosition(node.Row);
                    ValidateObjectFootprint(node.Row);
                    RequireCompatible(node.Row, layer, false);
                    foreach (var cell in primitive.ReadObjectFootprint(node.Row, node.Cell, null))
                    {
                        var key = (layer, cell);
                        if (occupied.TryGetValue(key, out var previous) && previous != node.Row.id)
                            throw PlacementError("tile-grid-object-cell-occupied", $"Detached content has objects '{previous}' and '{node.Row.id}' at {cell} in layer '{layer}'.");
                        occupied[key] = node.Row.id;
                    }
                }
                if (node.Link is not { IsTileLink: true } tileLink)
                    continue;
                var tiles = new HashSet<Vector2Int>();
                foreach (string id in PlacementListEntries(tileLink.ListValueId))
                {
                    var tile = RequirePlacementClass(id, "tile");
                    ValidateTileRow(id);
                    RequireCompatible(tile, tileLink.LayerId, true);
                    var cell = NeoReadOnlyTileGridPrimitive.CheckedPlacementCell(node.Cell, PlacementCell(tile));
                    if (!tiles.Add(cell))
                        throw PlacementError("tile-cell-occupied", $"Tile link '{tileLink.LinkValueId}' has duplicate cells at {cell}.");
                }
            }

            void RequireCompatible(ObjectMemberValue row, string layer, bool tile)
            {
                string relation = tile ? InternalRecordRelationKinds.WorldTileCompatibleLayer : InternalRecordRelationKinds.WorldObjectCompatibleLayer;
                if (!InternalRecordRelations.HasTarget(relation, row.classId!, layer))
                    throw PlacementError("placement-layer-incompatible", $"Class '{row.classId}' is not compatible with layer '{layer}'.");
            }
        }
    }
}
