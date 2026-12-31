// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // The layer owns placement. Removing an authored object lets that
        // invocation place its row again without upgrading its read-only view.
        private NeoValueOwnership PlacementStore(NeoGeneratedClassValue value, string id)
        {
            if (!value.IsReadOnly && value.ValueOwnership != NeoValueOwnership.Asset)
                return value.ValueOwnership;
            if (ActiveScriptContext?.allocationTracker.DetachedStore(id) is { } store
                && TryGetWritableValue(store, id, out ObjectMemberValue? row)
                && !row.IsRemoved && string.IsNullOrEmpty(row.containerId) && row.classId == value.classId)
                return store;
            throw new InvalidOperationException("Spawn requires a writable object or an object just removed from a writable layer.");
        }

        // A Session transfer can reuse this ownership check until the next write.
        internal (NeoValueOwnership store, long? transferRevision) CheckPlacementOwnership(
            NeoValueOwnership targetOwnership, NeoPlacementEntry value)
        {
            if (!ReferenceEquals(value.Client, this))
                throw new ArgumentException("Constructed object belongs to another client.", nameof(value));
            string valueId = value.ValueId ?? throw new InvalidOperationException("Constructed object has no backing row.");
            NeoValueOwnership sourceOwnership = value.View is { } view ? PlacementStore(view, valueId) : NeoValueOwnership.Session;
            bool owned = TryFindOwnedParent(sourceOwnership, valueId, out string? parentId);
            if (owned)
                throw new InvalidOperationException(OwnershipError(valueId, parentId!, null));
            if (sourceOwnership == targetOwnership)
                return (sourceOwnership, null);
            if (sourceOwnership != NeoValueOwnership.Session || targetOwnership != NeoValueOwnership.Save)
                throw new InvalidOperationException($"Cannot adopt object '{valueId}' from {sourceOwnership} into {targetOwnership}.");
            // A freshly constructed graph usually has no incoming edge at all.
            // Prove that from its indexed parents before walking the whole
            // Session graph; the proof is conservative and falls back to the
            // full walk whenever any root or edge is possible.
            bool bound = !CanProveUnreachable(sourceOwnership, new[] { valueId })
                && BuildReachableWritableValueIds(sourceOwnership).Contains(valueId);
            if (bound)
                throw new InvalidOperationException($"Object '{valueId}' is a bound Session value and cannot be moved into Save. Clone it explicitly before spawning it.");
            // Destination ids are checked as the plan stages the move.
            // The live stores are untouched until every row has passed.
            return (sourceOwnership, WriteRevision);
        }

        internal void ConvertTile(NeoValueOwnership ownership, string valueId, string targetClassId)
        {
            var plan = new NeoWritePlan(this);
            if (StageTileConversion(plan, ownership, valueId, targetClassId, single: true))
                plan.Commit();
        }

        internal int ConvertTiles(NeoValueOwnership ownership, IEnumerable<string> winners,
            string from, string to, string layerId, NeoReadOnlyTileGridPrimitive grid, bool whole = false, UnityEngine.Vector2Int center = default, UnityEngine.Vector2Int[]? offsets = null, string? sourceLinkId = null)
        {
            if (!IsTileClass(from))
                throw new ArgumentException($"ConvertAll source '{from}' is not a NeoTile class.", nameof(from));
            var target = RequireTileConversionTarget(to);
            if (target.requiredConstructorId is string constructorId)
            {
                if (!TryGetConstructor(constructorId, out var constructor))
                    throw new ArgumentException($"ConvertAll target '{target.name}' has no exported constructor '{constructorId}'.");
                if (Array.Exists(constructor.argumentTypes, parameter => parameter.defaultValue is null))
                    throw new ArgumentException($"ConvertAll target '{target.name}' has required constructor arguments.");
            }
            foreach (var (entry, member) in NeoGeneratedTypesSupport.ResolveRuntimeClassPlan(this, to).stored)
                if (entry.schemaKey != "Cell" && NeoGeneratedTypesSupport.RequiresRuntimeConstructorArgument(member))
                    throw new ArgumentException($"ConvertAll cannot supply required member '{entry.schemaKey}'.");
            if (ResolveValueRow(grid.GridValueId) is not ObjectMemberValue gridRow
                || NeoGeneratedTypesSupport.ResolveClassValueClassId(this, grid.GridValueId, gridRow) is not string gridClassId)
                throw new InvalidOperationException($"Cannot resolve the class of grid '{grid.GridValueId}'.");
            if (!InternalRecordRelations.HasTarget(InternalRecordRelationKinds.WorldGridTileImport, gridClassId, to))
                throw new ArgumentException($"Grid '{gridClassId}' does not import tile '{target.name}'.");
            if (!InternalRecordRelations.HasTarget(InternalRecordRelationKinds.WorldTileCompatibleLayer, to, layerId))
                throw new ArgumentException($"Tile '{target.name}' is incompatible with layer '{layerId}'.");

            // A hook may inspect the live grid. Snapshot candidates before invoking it,
            // skip individual validation rejections, then publish one accepted batch.
            var plan = new NeoWritePlan(this);
            var callbacks = grid.LookupCache.Lifecycle is null ? null : new List<string>();
            int count = 0;
            if ((whole || offsets != null) && callbacks == null && grid.LookupCache.TileRanges(layerId) is { UniqueRows: true } ranges && ownership != NeoValueOwnership.Asset)
                return RecolorTiles(plan, ownership, grid, layerId, ranges, from, to, center, offsets, sourceLinkId);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in winners)
            {
                if (!seen.Add(id) || !Matches(id) || grid.LookupCache.TileRecord(layerId, id) is not { } candidate ||
                    !CanConvertPlacement(candidate, ownership, sourceLinkId))
                    continue;
                if (callbacks != null)
                    callbacks.Add(id);
                else if (StageTileConversion(plan, ownership, id, to))
                    count++;
            }
            if (callbacks is { Count: > 0 })
            {
                var writable = grid.ForTileLifecycle(ownership);
                foreach (string id in callbacks)
                {
                    var record = writable.LookupCache.TileRecord(layerId, id);
                    if (record is null || !Matches(id) || !CanConvertPlacement(record, ownership, sourceLinkId))
                        continue;
                    try
                    {
                        var generated = writable.ResolveGeneratedClassDefault(to)
                            ?? throw new InvalidOperationException($"Cannot resolve tile defaults for '{target.name}'.");
                        writable.BeforeTileConversion(record, layerId, generated, to);
                    }
                    catch (NeoPlacementValidationException)
                    {
                        continue;
                    }
                    if (StageTileConversion(plan, ownership, id, to))
                        count++;
                }
            }
            if (count != 0)
                plan.Commit();
            return count;

            bool Matches(string id)
            {
                string? type;
                if (TryTileAddress(id, out var location))
                {
                    var range = location.range;
                    var p = location.cell - range.Anchor.Cell;
                    type = WritableTileSource(ownership, range)?.Read(p.x, p.y, range.Width);
                }
                else
                    type = TryGetWritableShadowSource(ownership, id, out ObjectMemberValue? row) ? row.classId : null;
                return type is { Length: > 0 } && CanConvertTileClass(type, from, to, ownership);
            }
        }

        // Resolve visibility before testing the write. An immutable winner must
        // never expose a writable tile underneath it to a layer-wide conversion.
        private bool CanConvertPlacement(NeoTilePlacementRecord record, NeoValueOwnership store, string? linkId)
        {
            if (linkId != null && record.SourceTileLayerLinkId != linkId)
                return false;
            var owner = record.Ownership;
            if (owner == null && ResolveValueRow(record.SourceTileLayerLinkId) is ObjectMemberValue { classId: { } type }
                && TryResolveSchemaClassAllowedOwnership(type, out var declared))
                owner = declared;
            return CanWriteTileStore(owner, store);
        }

        private static bool CanWriteTileStore(NeoValueOwnership? owner, NeoValueOwnership store) =>
            owner is null or NeoValueOwnership.Save || (owner == NeoValueOwnership.Session && store == NeoValueOwnership.Session);

        private bool CanConvertTileClass(string type, string from, string to, NeoValueOwnership store)
        {
            return type != to && ClassChainContains(type, from) &&
                (!TryResolveSchemaClassAllowedOwnership(type, out var owner) || CanWriteTileStore(owner, store));
        }

        private NeoSchemaClass RequireTileConversionTarget(string targetClassId)
        {
            if (!TryGetClass(targetClassId, out NeoSchemaClass? target))
                throw new ArgumentException($"Tile conversion target class '{targetClassId}' does not exist.", nameof(targetClassId));
            if (!IsTileClass(targetClassId))
                throw new ArgumentException($"Tile conversion target '{target.name}' is not a NeoTile class.", nameof(targetClassId));
            if (target.IsAbstract)
                throw new ArgumentException($"Tile conversion target '{target.name}' is abstract.", nameof(targetClassId));
            if (target.genericParams is { Count: > 0 })
                throw new ArgumentException($"Tile conversion target '{target.name}' has unbound generic parameters.", nameof(targetClassId));
            return target;
        }

        // A newly constructed tile may own a physical Cell row even when the
        // caller supplied no fields. Only discard that vector together with
        // its sole parent. Shared rows and other effects require validation.
        private bool ConsumesTemporaryTile(NeoWritePlan plan, string? tile)
        {
            const NeoValueOwnership session = NeoValueOwnership.Session;
            bool Removed(string id) => plan.Rows.TryGetValue((session, id), out var removed)
                && removed == null && !HasGridInput(id) && !IsSharedValue(id);

            if (tile == null || !Removed(tile) || !TryGetWritableValue(session, tile, out ObjectMemberValue? root))
                return false;
            if (root.StoredFieldId("Cell", expand: false) is not { } cell)
                return plan.Rows.Count == 2;
            return plan.Rows.Count == 3 && Removed(cell) && TryGetWritableValue(session, cell, out Vector2MemberValue? _);
        }

        // A class change on one indexed cell preserves the placement graph. Use the
        // same validated delta as ConvertAll when there is a single, current route.
        private void PreparePointRecolor(NeoWritePlan plan, NeoValueOwnership ownership, NeoTileRange range,
            UnityEngine.Vector2Int cell, string targetClassId, string? consumed = null)
        {
            string id = range.Row.id;
            if (plan.Rows.Count != 1 && !ConsumesTemporaryTile(plan, consumed))
                return;
            if (ReadersOf(id) is not { Next: null, Layers: 1 } input ||
                input.Grid.Primitive.CachedPlacementGraph?.Nodes.GetValueOrDefault(range.Anchor.SourceTileLayerLinkId)?.Link
                    is not { IsTileLink: true } link ||
                input.Grid.TileRanges(link.LayerId) is not { UniqueRows: true } index ||
                !ReferenceEquals(index.ById.GetValueOrDefault(id), range) ||
                !range.Contains(cell) ||
                !plan.Rows.TryGetValue((ownership, id), out var staged) ||
                staged is not ObjectMemberValue { tileState: not null } next)
                return;
            string prior = range.TypeAt(cell);
            // A new placement stamp can change the winner of a contested cell.
            // Refilling a hole there also needs the full overlap check.
            if ((prior.Length == 0 || prior == targetClassId) && index.Contested(cell))
                return;
            string gridId = input.Grid.Primitive.GridValueId;
            if (ResolveValueRow(gridId) is not ObjectMemberValue grid ||
                NeoGeneratedTypesSupport.ResolveClassValueClassId(this, gridId, grid) is not string gridClass)
                return;
            ValidateLayerClass(targetClassId, link.LayerId, gridClass, true);
            plan.Recolor = new NeoTileRecolor(gridId, link.LayerId)
            {
                Version = plan.Version,
                ConsumedRows = plan.Rows.Count - 1,
                MembershipChanged = prior.Length == 0,
                Rows = { { id, next } },
            };
            if (prior != targetClassId)
                plan.Recolor.Cells.Add(cell);
        }

        private bool StageTileConversion(NeoWritePlan plan, NeoValueOwnership ownership, string valueId, string targetClassId, bool single = false)
        {
            if (IsReplayingVirtualInstance)
                throw new InvalidOperationException("Stored constructor replay cannot convert a placed tile.");
            if (ownership == NeoValueOwnership.Asset)
                throw new InvalidOperationException("Cannot convert an immutable asset tile.");
            if (TryTileAddress(valueId, out var address))
            {
                RequireTileConversionTarget(targetClassId);
                var (range, point) = address;
                var local = point - range.Anchor.Cell;
                if (WritableTileSource(ownership, range) is not { } writable || writable.Read(local.x, local.y, range.Width) == targetClassId)
                    return false;
                StageTileCell(plan, ownership, range, point, targetClassId);
                if (single)
                    PreparePointRecolor(plan, ownership, range, point, targetClassId);
                return true;
            }
            if (!TryGetWritableShadowSource(ownership, valueId, out ObjectMemberValue? source))
                throw new InvalidOperationException($"Tile conversion receiver '{valueId}' has no class row.");
            if (string.IsNullOrEmpty(source.classId) || !IsTileClass(source.classId!))
                throw new InvalidOperationException($"Value '{valueId}' is not a NeoTile instance.");
            RequireTileConversionTarget(targetClassId);
            if (source.classId == targetClassId)
                return false;
            MemberValue? effectiveCell = ResolveClassChildRow(source, "Cell", ownership);
            bool hasInstanceCell = effectiveCell is not null;
            if (effectiveCell is null)
            {
                // Sparse rows can inherit Cell from the declaration. Resolve
                // through the normal member reader before discarding the recipe.
                var receiverMember = new ClassMember
                {
                    id = "__neo_tile_conversion_receiver",
                    name = "TileConversionReceiver",
                    kind = MemberKind.Class,
                    DeclaredClassId = source.classId,
                };
                using var receiver = new NeoMemberClass(this, receiverMember, source.id, ownership);
                effectiveCell = receiver.Get<NeoMemberVector2Int>("Cell").value;
            }
            if (effectiveCell is not Vector2MemberValue { value: not null })
                throw new InvalidOperationException($"Tile conversion receiver '{valueId}' has no valid Cell value.");
            string? linkedCellId = null;
            bool keepPhysicalCell = source.value?.TryGetValue("Cell", out linkedCellId) == true
                && linkedCellId == effectiveCell.id && effectiveCell.mapKey == source.mapKey
                && (GetWritableStore(ownership).values.TryGetValue(linkedCellId, out MemberValue? physicalCell)
                    || data.values.TryGetValue(linkedCellId, out physicalCell))
                && ReferenceEquals(physicalCell, effectiveCell);
            MemberValue cell = keepPhysicalCell ? effectiveCell : CloneRowForWrite(effectiveCell);
            // A declaration default is shared. Give the placed child its own
            // identity; concrete and virtual instance child ids stay stable.
            if (!hasInstanceCell)
                cell.id = Guid.NewGuid().ToString();
            if (!keepPhysicalCell)
                cell.mapKey = source.mapKey;
            string cellValueId = cell.id;

            // A class swap has no constructor invocation. Keep the placement
            // envelope and its Cell, and read the new class's declaration defaults.
            var converted = new ObjectMemberValue
            {
                id = source.id,
                createdAt = source.createdAt,
                tilePlacedAt = source.tilePlacedAt ?? source.updatedAt.EpochMilliseconds,
                updatedAt = NeoTimestamp.Now(),
                classId = targetClassId,
                // An authored tile's conversion overrides its class, not membership.
                // Only an independent placement owns a list entry in the save.
                containerId = ownership == NeoValueOwnership.Save && source.containerId == authoredContainerByRow.GetValueOrDefault(source.id)
                    ? null : source.containerId,
                mapKey = source.mapKey,
                sourceValueId = source.sourceValueId,
                value = new Dictionary<string, string> { ["Cell"] = cellValueId },
            };
            if (!keepPhysicalCell)
                plan.Set(ownership, cell);
            plan.Set(ownership, converted);
            return true;
        }

        private bool IsTileClass(string classId)
        {
            foreach (NeoSchemaClass schemaClass in ResolveClassInheritanceChain(classId))
            {
                if (schemaClass.system?["worldKind"]?.ToString() == "tile")
                    return true;
            }
            return false;
        }
    }
}
