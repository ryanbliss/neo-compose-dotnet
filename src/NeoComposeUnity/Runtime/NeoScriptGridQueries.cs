// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public sealed class NeoScriptGridQueries
    {
        internal void Advance() => changeEpoch++;
        private readonly NeoClient client;
        private readonly Dictionary<string, INeoTileGridContent> contentByGrid = new();
        private readonly Dictionary<string, Dictionary<(string layer, NeoValueOwnership ownership), object>> layerViews = new();
        // A class, so a lookup hands back one reference: copying a tuple of
        // references out of the table costs a GC write barrier per field.
        private sealed class PlacementBinding
        {
            internal readonly string grid;
            internal readonly string layer;
            internal readonly string instance;
            // The placement last resolved, held while the grid's content and
            // its lookup cache's object layer indexes stay the same and no
            // grid change has moved an object.
            internal INeoTileGridContent? content;
            internal NeoTileGridLookupCache? cache;
            internal Vector2Int? cell;
            internal int layersVersion;
            internal int changeEpoch;

            internal PlacementBinding(string grid, string layer, string instance)
            {
                this.grid = grid;
                this.layer = layer;
                this.instance = instance;
            }
        }

        // Enumerating a layer binds each result, but only a subsequent grid
        // query on that object needs a resolved placement and its cache.
        private readonly Dictionary<string, (string grid, string layer, string instance, PlacementBinding? cached)> placements = new();

        private PlacementBinding? BoundPlacement(string receiver)
        {
            if (!placements.TryGetValue(receiver, out var entry))
                return null;
            if (entry.cached == null)
            {
                entry.cached = new PlacementBinding(entry.grid, entry.layer, entry.instance);
                placements[receiver] = entry;
            }
            return entry.cached;
        }

        private readonly Dictionary<string, PlacementBinding> departedPlacements = new();

        internal void CaptureDeparture(string receiverId)
        {
            using var liveRows = client.ReadLiveRows();
            if (TryResolve(receiverId) is not { } binding)
                return;
            // Capture the cell before the live binding moves.
            departedPlacements[receiverId] = new PlacementBinding(binding.grid, binding.layer, binding.instance)
            {
                content = binding.content,
                cell = binding.cell,
            };
        }

        internal void ReleaseDepartures()
        {
            foreach (string id in departedPlacements.Keys)
                placements.Remove(id);
            departedPlacements.Clear();
            lastReceiverId = null;
            lastBinding = null;
        }
        // The last receiver's binding: a NeoScript caller usually queries
        // around one receiver several times in a row. Any write to
        // placements clears it.
        private string? lastReceiverId;
        private PlacementBinding? lastBinding;
        private IReadOnlyDictionary<string, Func<NeoClient, string, INeoTileGridContent>> factories =
            new Dictionary<string, Func<NeoClient, string, INeoTileGridContent>>();

        // Moves with every grid change and content registration, so a binding's held placement is current.
        private int changeEpoch;

        internal NeoScriptGridQueries(NeoClient client) => this.client = client;

        /// <summary>
        /// A grid change, once its indexes are current: moves the held
        /// placements on and forgets the getters that read what it names.
        /// </summary>
        internal void NotifyChanged(NeoTileGridChangedArgs change)
        {
            changeEpoch++;
            client.InvalidateGetterMemoForGridChange(change);
        }

        public void RegisterFactories(IReadOnlyDictionary<string, Func<NeoClient, string, INeoTileGridContent>> factories) => this.factories = factories;
        public void RegisterContent(INeoTileGridContent content) => RegisterContent(content, content.Primitive.GridValueId);
        internal void RegisterContent(INeoTileGridContent content, string gridId)
        {
            // Generated content registers itself in its constructor. A factory
            // may then hand the same content back to ResolveContent.
            if (contentByGrid.TryGetValue(gridId, out var current) && ReferenceEquals(current, content))
                return;
            contentByGrid[gridId] = content;
            // Index the views once so looking up a placement never walks layers.
            var views = new Dictionary<(string, NeoValueOwnership), object>();
            foreach (var tile in content.TileLayersInOrder)
                if (tile is NeoGeneratedClassValue)
                    views[(tile.LayerId, NeoValueOwnership.Asset)] = tile;
            foreach (var objects in content.ObjectLayersInOrder)
                if (objects is NeoGeneratedClassValue)
                    views[(objects.LayerId, NeoValueOwnership.Asset)] = objects;
            layerViews[gridId] = views;
            boundLayer = previousLayer = default;
            changeEpoch++;
        }
        // A class declares its layer relation once. Keep the generated view
        // until the grid content or the loaded schema changes.
        private (object schema, string grid, string type, string layer, NeoGeneratedClassValue view) boundLayer, previousLayer;
        internal NeoGeneratedClassValue? BoundLayer(string grid, string type, string layer) =>
            ReferenceEquals(boundLayer.schema, client.SchemaResolution) && boundLayer.grid == grid
                && boundLayer.type == type && boundLayer.layer == layer ? boundLayer.view :
            ReferenceEquals(previousLayer.schema, client.SchemaResolution) && previousLayer.grid == grid && previousLayer.type == type
                && previousLayer.layer == layer ? previousLayer.view : null;

        internal void BindLayer(string grid, string type, string layer, NeoGeneratedClassValue view)
        {
            previousLayer = boundLayer;
            boundLayer = (client.SchemaResolution, grid, type, layer, view);
        }

        internal void Unbind(string id)
        {
            placements.Remove(id);
            if (lastReceiverId == id)
            {
                lastReceiverId = null;
                lastBinding = null;
            }
        }

        internal void Bind(string receiverId, string gridId, string layerId, string instanceId)
        {
            // Queries rebind the same placements every call; only a change writes.
            if (placements.TryGetValue(receiverId, out var bound)
                && ReferenceEquals(bound.grid, gridId)
                && ReferenceEquals(bound.layer, layerId)
                && ReferenceEquals(bound.instance, instanceId))
            {
                return;
            }
            placements[receiverId] = (gridId, layerId, instanceId, null);
            lastReceiverId = null;
        }

        /// <summary>The receiver's binding, holding its current content and placement.</summary>
        private PlacementBinding Resolve(string receiverId)
        {
            if (client.ReadsDepartedRows(receiverId) && departedPlacements.TryGetValue(receiverId, out var departed))
                return departed;
            return TryResolve(receiverId)
                ?? throw new NSGetterRuntimeError("Grid queries require an actual placed NeoObject in an owning grid.");
        }

        private PlacementBinding? TryResolve(string receiverId)
        {
            INeoTileGridContent? content;
            PlacementBinding? binding = ReferenceEquals(lastReceiverId, receiverId) ? lastBinding : BoundPlacement(receiverId);
            if (binding is not null)
            {
                if (binding.cell is not null && binding.changeEpoch == changeEpoch)
                {
                    // Read on every query: the getter re-ensures an unloaded world partition.
                    NeoTileGridLookupCache cache = binding.content!.Primitive.LookupCache;
                    if (ReferenceEquals(cache, binding.cache) && cache.ObjectLayersVersion == binding.layersVersion)
                        return Remember(receiverId, binding);
                }
                if (contentByGrid.TryGetValue(binding.grid, out content) && HoldPlacement(binding, content))
                    return Remember(receiverId, binding);
                placements.Remove(receiverId);
                lastReceiverId = null;
            }
            if (client.PlacementGridId(receiverId) is not { } gridId)
                return null;
            if (!contentByGrid.TryGetValue(gridId, out content))
            {
                if (client.ResolveValueRow(gridId)?.classId is not { } classId || !factories.TryGetValue(classId, out var factory))
                    return null;
                content = factory(client, gridId);
                RegisterContent(content);
            }
            var lookup = content.Primitive.LookupCache;
            if (!lookup.TryResolveObject(receiverId, out var layerId, out var record))
                return null;
            Bind(receiverId, gridId, layerId!, record!.Value.InstanceId);
            var resolved = BoundPlacement(receiverId)!;
            if (HoldPlacement(resolved, content))
                return Remember(receiverId, resolved);
            placements.Remove(receiverId);
            return null;
        }

        // Compared first: rewriting the same references pays their write barriers.
        private PlacementBinding Remember(string receiverId, PlacementBinding binding)
        {
            if (!ReferenceEquals(lastReceiverId, receiverId))
                lastReceiverId = receiverId;
            if (!ReferenceEquals(lastBinding, binding))
                lastBinding = binding;
            return binding;
        }

        private bool HoldPlacement(PlacementBinding binding, INeoTileGridContent content)
        {
            NeoTileGridLookupCache cache = content.Primitive.LookupCache;
            binding.cell = cache.ObjectPlacement(binding.layer, binding.instance)?.Cell;
            if (binding.cell is null)
                return false;
            binding.content = content;
            binding.cache = cache;
            binding.layersVersion = cache.ObjectLayersVersion;
            binding.changeEpoch = changeEpoch;
            return true;
        }

        public TLayer Layer<TLayer>(INeoValueReference link, string layerId) where TLayer : class
        {
            string id = link.valueId ?? throw new NSGetterRuntimeError("Layer link has no identity.");
            string gridId = client.WorldPlacementOrigin(id).gridId
                ?? throw new NSGetterRuntimeError("A detached layer link has no owning grid Layer.");
            var content = ResolveContent(gridId);
            var ownership = (link as NeoGeneratedClassValue)?.StorageOwnership ?? NeoValueOwnership.Asset;
            var key = (layerId, ownership);
            var views = layerViews[gridId];
            if (ownership != NeoValueOwnership.Asset && views.TryGetValue(key, out var cached))
                return (TLayer)cached;
            var layer = GeneratedLayer(gridId, layerId);
            if (layer is TLayer typed)
            {
                if (ownership == NeoValueOwnership.Asset)
                    return typed;
                TLayer result = layer switch
                {
                    NeoGeneratedTileLayerValue tile => content.Primitive.BindReadOnlyTileLayer<TLayer>(
                        layerId, tile.ImportedClassIds, ownership),
                    NeoGeneratedObjectLayerValue objects => content.Primitive.BindReadOnlyObjectLayer<TLayer>(
                        layerId, objects.ImportedClassIds, ownership),
                    _ => throw new NSGetterRuntimeError($"Grid has no generated layer '{layerId}'.")
                };
                views[key] = result;
                return result;
            }
            throw new NSGetterRuntimeError($"Grid has no generated layer '{layerId}'.");
        }

        // The content owns the original generated views. Script and C# reads
        // share them until RegisterContent replaces the grid.
        internal NeoGeneratedClassValue? GeneratedLayer(string gridId, string layerId) =>
            layerViews[gridId].TryGetValue((layerId, NeoValueOwnership.Asset), out var view)
                ? (NeoGeneratedClassValue)view : null;

        private const string ObjectGridCellId = "system_a7c3197e-e672-5f58-a82e-39db2d864a78";
        private const string TileGridCellId = "system_223292cc-c600-57b6-a927-69bee647d82a";
        private const string GetCellId = "system_df1c2d06-eeec-5340-addc-740f3668c9e4";
        private const string GetObjectsId = "system_f5ca386c-990c-54a1-8473-2d49d2cd887d";
        private const string GetObjectsOffsetsId = "system_18b9916a-9f55-45b2-a7e1-10e0b702698e";
        private const string GetTileId = "system_593e6208-e2ca-505e-9933-04b17102b6d2";
        private const string GetTilesId = "system_5a41d36a-bcd9-4867-9e46-d743f6e09582";
        private const string TileGetObjectsId = "system_bf87a1b7-b1ff-48dc-bbf0-286bd2739a9b";
        private const string TileGetObjectsOffsetsId = "system_ea5dab1e-aa7d-4ced-98b0-9345e96c393b";
        private const string TileGetTileId = "system_2c92a799-5733-418c-af70-31d7fe22956f";
        private const string TileGetTilesId = "system_7aac6739-41ad-4d7f-88d0-15b5f0416e67";
        private const string NeoObjectClassId = "system_f671535d-0eb6-4139-9caf-5c5276febd31";
        private const string NeoTileClassId = "system_d7fa161b-b269-4bf1-9ec9-3aebec67e6e0";
        private const string GetObjectLayerId = "system_0f2e17b1-1265-4926-8169-55ff639bd5c8";
        private const string GetObjectLayerLinkId = "system_1a70392c-3654-498c-8ae4-f1dea25d4705";
        private const string GetObjectAreaId = "system_7ad477e2-be5b-4892-b9ba-2a2f2476988d";
        private const string GetTileLayerId = "system_1de3996b-bd59-46e4-8e99-17c2c12a2b9e";
        private const string GetTileLayerLinkId = "system_75782bf1-fbb9-4b3b-af45-2617f7d5a593";
        private const string GetTileAreaId = "system_a92b0911-8e7e-48ef-a12e-f3c55c33f64b";
        private const string NeoTileGridClassId = "system_b78f7f1d-f63c-4abb-ae65-852e69246534";
        /// <summary>Whether <paramref name="memberId"/> is a grid query this class answers.</summary>
        internal static bool Handles(string memberId) => memberId is
            ObjectGridCellId or TileGridCellId or GetCellId or GetObjectsId or GetObjectsOffsetsId or GetTileId or GetTilesId or GetObjectAreaId or GetTileAreaId
            or GetObjectLayerId or GetObjectLayerLinkId or GetTileLayerId or GetTileLayerLinkId
            or TileGetObjectsId or TileGetObjectsOffsetsId or TileGetTileId or TileGetTilesId;

        /// <summary>
        /// P110 §6. The class a generic query keeps, or null to keep every
        /// winner: the declared base keeps today's scan.
        /// </summary>
        private static string? FilterClassId(TypeInfo[]? typeArguments)
        {
            if (typeArguments is null || typeArguments.Length == 0)
                return null;
            if (typeArguments[0] is not ClassTypeInfo classType)
            {
                throw new NSGetterRuntimeError(
                    $"Grid query type argument must be a class, not member kind {typeArguments[0].type}.");
            }
            return classType.classId is NeoObjectClassId or NeoTileClassId or NeoTileGridClassId ? null : classType.classId;
        }

        internal static bool ReturnsFreshList(string? memberId) => false;

        // A query consumes only offsets. A literal System pattern can be
        // shared across receivers without retaining a script object, a
        // receiver or a query result. Always evaluate dynamic arguments.
        internal static object? PatternArgument(NSGetterEvaluator.CallSiteTarget target, Pointer expression, NeoScriptScope scope, NSGetterEvaluator.Context ctx)
        {
            if (target.constantPattern is { } snapshot)
                return snapshot;
            var value = NSGetterEvaluator.EvaluatePointer(expression, scope, ctx);
            if (target.memberId is GetObjectsId or GetTileId or GetTilesId or TileGetObjectsId or TileGetTileId or TileGetTilesId &&
                NeoCellPatternRuntime.IsLiteralPattern(expression))
            {
                var offsets = NeoCellPatternOffsets.Read(value, ctx);
                if (offsets.Length <= 4096)
                    return target.constantPattern = NeoCellPatternOffsets.ForQuery(offsets);
            }
            return value;
        }

        internal bool TryInvoke(
            string memberId,
            object? receiver,
            object?[] args,
            TypeInfo[]? typeArguments,
            NSGetterEvaluator.Context ctx,
            out object? result)
        {
            result = null;
            if (!Handles(memberId))
                return false;
            string? receiverId = NSGetterEvaluator.FindRowIdByReference(receiver, ctx)
                ?? (receiver as INeoValueReference)?.valueId;
            if (memberId is GetObjectAreaId or GetTileAreaId)
                result = Area(receiverId, typeArguments, ctx);
            else if (memberId is GetObjectLayerId or GetObjectLayerLinkId or GetTileLayerId or GetTileLayerLinkId)
                result = PlacementOwner(receiverId, memberId is GetTileLayerId or GetTileLayerLinkId,
                    memberId is GetTileLayerLinkId or GetObjectLayerLinkId, typeArguments, ctx);
            else if (receiverId is null)
                throw new NSGetterRuntimeError("Grid query receiver has no placement identity.");
            else if (memberId == GetCellId)
                result = NeoVectorValues.FromVector2Int(LocalCell(receiverId));
            else if (memberId is ObjectGridCellId or TileGridCellId)
            {
                if (GridCell(receiverId, memberId == TileGridCellId) is { } cell)
                    result = NeoVectorValues.FromVector2Int(cell);
            }
            else
            {
                bool tile = memberId is TileGetObjectsId or TileGetObjectsOffsetsId or TileGetTileId or TileGetTilesId;
                var query = memberId switch
                {
                    GetObjectsOffsetsId or TileGetObjectsOffsetsId => Query.ObjectOffsets,
                    GetTileId or TileGetTileId => Query.Tile,
                    GetTilesId or TileGetTilesId => Query.Tiles,
                    _ => Query.Objects,
                };
                Vector2Int offset = args.Length > 1 && args[1] is { } shift
                    ? NeoGeneratedTypesSupport.ReadVector2IntValue(shift)
                        ?? throw new NSGetterRuntimeError("Grid query offset must be a Vector2Int.")
                    : default;
                result = Nearby(receiverId, tile, query, args[0], offset, typeArguments, ctx);
            }
            return true;
        }

        public NeoLayerQuery LayerOperations(NeoGeneratedClassValue receiver, bool tile, bool link)
        {
            return new NeoLayerQuery(client, receiver, tile, link, null);
        }

        public object TrySpawn(NeoGeneratedClassValue receiver, Vector2Int cell, INeoValueReference obj) =>
            NeoLayerLinkRuntime.SpawnChild(receiver, cell, obj, client.CreateGetterContext(receiver.StorageOwnership));

        private static string ReceiverId(INeoValueReference receiver) => receiver.valueId
            ?? throw new NSGetterRuntimeError("Grid query receiver has no placement identity.");

        public Vector2Int GetCell(INeoValueReference receiver) => LocalCell(ReceiverId(receiver));

        private Vector2Int LocalCell(string receiverId)
        {
            var row = client.ResolveValueRow(receiverId) as ObjectMemberValue
                ?? throw new NSGetterRuntimeError("Cell requires a world object.");
            client.NoteRowRead(row.id);
            var positionRow = client.ResolveClassChildRow(row, "Position") as Vector3MemberValue;
            if (positionRow is not null)
                client.NoteRowRead(positionRow.id);
            var position = positionRow?.value;
            return NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(position?.x ?? 0, position?.y ?? 0);
        }

        public Vector2Int? GetGridCell(INeoValueReference receiver, bool tile) => GridCell(ReceiverId(receiver), tile);

        internal bool TryReadCellOperand(string operation, string receiverId, out Vector2Int cell)
        {
            if (operation is ObjectGridCellId or TileGridCellId && GridCell(receiverId, operation == TileGridCellId) is { } placed)
            {
                cell = placed;
                return true;
            }
            cell = default;
            return false;
        }

        private Vector2Int? GridCell(string receiverId, bool tile)
        {
            var (gridId, origin) = client.WorldPlacementOrigin(receiverId);
            if (gridId is null)
                return null;
            if (tile && client.ResolveValueRow(receiverId) is ObjectMemberValue row
                && client.ResolveClassChildRow(row, "Cell") is Vector2MemberValue { value: not null } local)
            {
                client.NoteRowRead(local.id);
                origin = Cell(origin, NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(local.value.x, local.value.y));
            }
            return origin;
        }

        public object? GetArea(INeoValueReference receiver, TypeInfo[] types) =>
            receiver.valueId is string id ? Area(id, types, QueryContext(id)) : null;

        private NeoValueNode? areaNode;

        internal static bool IsAreaQuery(string id) => id is GetObjectAreaId or GetTileAreaId;
        internal object? Area(string? receiverId, TypeInfo[]? types, NSGetterEvaluator.Context ctx)
        {
            if (receiverId is null || client.OwningGrid(receiverId) is not string areaId)
                return null;
            if (!ReferenceEquals(areaId, areaNode?.id))
                areaNode = null;
            var area = RuntimeValue(areaId, ref areaNode, ctx);
            return FilterClassId(types) is string filter && !NSGetterEvaluator.RuntimeClassExtends(area, filter, ctx) ? null : area;
        }

        public object? GetLayer(INeoValueReference receiver, bool tile, TypeInfo[] types) =>
            receiver.valueId is string id ? PlacementOwner(id, tile, false, types, QueryContext(id)) : null;

        public object? GetLayerLink(INeoValueReference receiver, bool tile, TypeInfo[] types) =>
            receiver.valueId is string id ? PlacementOwner(id, tile, true, types, QueryContext(id)) : null;

        private object? PlacementOwner(string? id, bool tile, bool link, TypeInfo[]? types, NSGetterEvaluator.Context ctx)
        {
            if (id is null)
                return null;
            client.CommitPlacementReads(id);
            // The ownership read tracks moves, including a transfer between links on one layer.
            // A field or composition child can have an area without being a layer entry.
            if (client.OwningGrid(id) is not string gridId || !client.TryGetGridQueryParent(id, out var listId, out _))
                return null;
            var graph = client.GetGridLookupCache(gridId).Primitive.PlacementGraph;
            if (!graph.LinksByList.TryGetValue(listId, out var node) || node.Link is not { } owner || owner.IsTileLink != tile)
                return null;
            string classId = link ? owner.LinkClassId : owner.LayerId;
            if (FilterClassId(types) is string filter && !client.ClassChainContains(classId, filter))
                return null;
            return link ? RuntimeValue(owner.LinkValueId, ctx) : NeoWorldLayerRuntime.ResolveGridLayer(gridId, owner.LayerId, ctx);
        }

        private NSGetterEvaluator.Context QueryContext(string id) =>
            client.CreateGetterContext(client.TryGetValueOwnership(id, out var ownership) ? ownership : NeoValueOwnership.Asset);

        private enum Query
        {
            Objects, ObjectOffsets, Tile, Tiles
        }

        public object? GetObjects(INeoValueReference receiver, bool tile, INeoCellPattern pattern, Vector2Int? offset, TypeInfo[] types) =>
            Nearby(ReceiverId(receiver), tile, Query.Objects, pattern, offset.GetValueOrDefault(), types, null);

        private static readonly PrimitiveTypeInfo OffsetType = new() { type = MemberKind.Vector2Int, required = true };

        public object? GetObjects(INeoValueReference receiver, bool tile, IEnumerable<Vector2Int> offsets, Vector2Int? offset, TypeInfo[] types) =>
            Nearby(ReceiverId(receiver), tile, Query.ObjectOffsets,
                NeoSequences.WriteEnumerable(client, offsets, OffsetType, static cell => NeoVectorValues.FromVector2Int(cell)),
                offset.GetValueOrDefault(), types, null);

        public object? GetTile(INeoValueReference receiver, bool tile, INeoCellPattern pattern, Vector2Int? offset, TypeInfo[] types) =>
            Nearby(ReceiverId(receiver), tile, Query.Tile, pattern, offset.GetValueOrDefault(), types, null);

        public object? GetTiles(INeoValueReference receiver, bool tile, INeoCellPattern pattern, Vector2Int? offset, TypeInfo[] types) =>
            Nearby(ReceiverId(receiver), tile, Query.Tiles, pattern, offset.GetValueOrDefault(), types, null);

        private object? Nearby(string receiverId, bool tileReceiver, Query query, object? source,
            Vector2Int offset, TypeInfo[]? typeArguments, NSGetterEvaluator.Context? ctx)
        {
            bool getTile = query == Query.Tile;
            bool getTiles = query == Query.Tiles;
            client.CommitPlacementReads(receiverId);
            PlacementBinding? binding = null;
            INeoTileGridContent content;
            Vector2Int receiverCell;
            string placementId;
            if (tileReceiver)
            {
                (content, receiverCell, placementId) = ResolveTile(receiverId);
            }
            else
            {
                binding = client.ReadsDepartedRows(receiverId) && departedPlacements.ContainsKey(receiverId)
                    ? Resolve(receiverId) : TryResolve(receiverId);
                if (binding is not null)
                {
                    content = binding.content!;
                    receiverCell = binding.cell!.Value;
                    placementId = binding.instance;
                }
                else
                {
                    var (gridId, worldOrigin) = client.WorldPlacementOrigin(receiverId);
                    content = ResolveContent(gridId ?? throw new NSGetterRuntimeError("Grid queries require an owning tile grid."));
                    receiverCell = worldOrigin;
                    placementId = receiverId;
                }
            }
            Vector2Int[]? pattern = null;
            if (query != Query.ObjectOffsets)
            {
                pattern = source is NeoCellPatternOffsets fixedPattern ? fixedPattern.Values : source is NeoGeneratedCellPatternValue view ? view.Offsets
                    : NeoCellPatternOffsets.Read(source, ctx ??= QueryContext(receiverId));
            }

            // Only the origin is historical. Index rebuilds and target values must
            // read the surviving rows, even inside a departure hook.
            using var liveRows = client.ReadLiveRows();
            if (binding is not null && departedPlacements.TryGetValue(receiverId, out var departed)
                && ReferenceEquals(binding, departed)
                && (client.IsDeparted(binding.grid) || client.ResolveValueRow(binding.grid) is null || client.IsWorldPartitionUnloaded(binding.grid)))
            {
                // Accessing the primitive here could reload an unloaded partition
                // or resolve a replacement grid with the same id.
                if (!getTile)
                {
                    return new NeoWorldQuerySequence(client,
                        new ClassTypeInfo { type = MemberKind.Class, required = true, classId = getTiles ? NeoTileClassId : NeoObjectClassId },
                        null, Array.Empty<string>());
                }
                return null;
            }
            client.NoteGridRead(content, placementId, null, false);
            Vector2Int origin = Cell(receiverCell, offset);
            if (!getTile && !getTiles)
            {
                var element = typeArguments is { Length: > 0 } ? typeArguments[0]
                    : new ClassTypeInfo { type = MemberKind.Class, required = true, classId = NeoObjectClassId };
                return new ObjectQuery(client, element, content, placementId, origin, pattern, source);
            }
            var ids = TileRows(content, placementId, origin, pattern!);
            if (getTiles)
            {
                var element = typeArguments is { Length: > 0 } ? typeArguments[0]
                    : new ClassTypeInfo { type = MemberKind.Class, required = true, classId = NeoTileClassId };
                return new NeoWorldQuerySequence(client, element, content.Primitive.GridValueId, ids);
            }
            string? filterClassId = FilterClassId(typeArguments);
            foreach (string id in ids)
            {
                ctx ??= QueryContext(receiverId);
                object? tile = RuntimeValue(id, ctx);
                if (filterClassId is null || NSGetterEvaluator.RuntimeClassExtends(tile, filterClassId, ctx))
                    return tile;
            }
            return null;
        }

        private IEnumerable<string> TileRows(INeoTileGridContent content, string receiverId,
            Vector2Int origin, Vector2Int[] pattern)
        {
            foreach (var offset in pattern)
            {
                var cell = Cell(origin, offset);
                client.NoteGridRead(content, receiverId, cell, true);
                // Script cursors read the row directly. Do not create a generated
                // C# wrapper only to discard it after reading its id.
                var layers = content.TileLayersInOrder;
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    var layer = layers[i];
                    if (layer is NeoGeneratedTileLayerValue generated &&
                       generated.BoundPrimitive.LookupCache.TileRanges(layer.LayerId) is { } ranges && !ranges.Contested(cell))
                    {
                        if (ranges.SingleAt(cell, out _) is { } range)
                        {
                            yield return client.TileView(range, cell).PlacementValueId;
                            break;
                        }
                        if (ranges.Standalone == null)
                            continue;
                    }
                    if (layer.GetTile(cell) is not { } tile)
                        continue;
                    if (tile.valueId is string tileId)
                        yield return tileId;
                    break;
                }
            }
        }

        // Keep a single cell traversal for both pattern snapshots and lazy offsets.
        // Authored offsets run in the consuming context, outside the live grid read.
        private sealed class ObjectQuery : NSGetterEvaluator.ScriptSequence
        {
            private readonly INeoTileGridContent content;
            private readonly string receiverId;
            private readonly Vector2Int origin;
            private readonly Vector2Int[]? pattern;
            private readonly object? source;

            internal ObjectQuery(NeoClient client, TypeInfo element, INeoTileGridContent content, string receiverId,
                Vector2Int origin, Vector2Int[]? pattern, object? source) : base(client, element)
            {
                this.content = content;
                this.receiverId = receiverId;
                this.origin = origin;
                this.pattern = pattern;
                this.source = pattern is null ? source : null;
            }

            protected override NSGetterEvaluator.ScriptCursor CreateCursor(NSGetterEvaluator.Context ctx) => new Cursor(this);

            private sealed class Cursor : NSGetterEvaluator.ScriptCursor
            {
                private ObjectQuery query;
                private object? offsets;
                private int index;
                private Vector2Int cell;
                private int layer;
                private IReadOnlyList<NeoObjectPlacementRecord>? placements;
                private int row;

                internal Cursor(ObjectQuery query) : base(query.Owner, query.ElementType) => this.query = query;

                protected override bool Advance(NSGetterEvaluator.Context ctx, out object? value)
                {
                    try
                    {
                        Owner.CommitScriptWritesForGrid(query.content.Primitive.GridValueId);
                        if (placements is not null && NextObject(ctx, out value))
                            return true;
                        while (true)
                        {
                            Vector2Int offset;
                            if (query.pattern is { } pattern)
                            {
                                if (index == pattern.Length)
                                    break;
                                offset = pattern[index++];
                            }
                            else
                            {
                                offsets ??= NSGetterEvaluator.AcquireSequenceCursor(query.source, OffsetType, ctx);
                                if (!NSGetterEvaluator.AdvanceSequenceCursor(offsets, ctx))
                                    break;
                                offset = NeoGeneratedTypesSupport.ReadVector2IntValue(NSGetterEvaluator.ReadSequenceCurrent(offsets, ctx))
                                    ?? throw new NSGetterRuntimeError("Grid query offsets must be Vector2Int values.");
                                Owner.CommitScriptWritesForGrid(query.content.Primitive.GridValueId);
                            }
                            cell = Cell(query.origin, offset);
                            layer = 0;
                            placements = null;
                            Owner.NoteGridRead(query.content, query.receiverId, cell, false);
                            if (NextObject(ctx, out value))
                                return true;
                        }
                        Close(ctx);
                        value = null;
                        return false;
                    }
                    catch (Exception error) when (NeoScriptErrorClassification.IsAuthoredCatchable(error))
                    {
                        Close(ctx);
                        throw;
                    }
                }

                private bool NextObject(NSGetterEvaluator.Context ctx, out object? value)
                {
                    using var liveRows = Owner.ReadLiveRows();
                    var layers = query.content.ObjectLayersInOrder;
                    while (true)
                    {
                        while (placements is not null && row < placements.Count)
                        {
                            if (NeoWorldQuerySequence.TryRead(Owner, placements[row++].InstanceId, ElementType, ctx, out value))
                                return true;
                        }
                        if (layer >= layers.Count)
                        {
                            value = null;
                            return false;
                        }
                        placements = query.content.Primitive.LookupCache.PlacementsAt(layers[layer++].LayerId, cell);
                        row = 0;
                    }
                }

                protected override void Close(NSGetterEvaluator.Context ctx)
                {
                    object? closing = offsets;
                    offsets = null;
                    if (closing is not null)
                        NSGetterEvaluator.DisposeSequenceCursor(closing, ctx);
                }

                protected override void Release()
                {
                    (offsets as NSGetterEvaluator.ScriptCursor)?.Abandon();
                    offsets = null;
                    placements = null;
                    query = null!;
                }
            }
        }

        private (INeoTileGridContent content, Vector2Int cell, string placementId) ResolveTile(string receiverId)
        {
            var (gridId, origin) = client.WorldPlacementOrigin(receiverId);
            if (gridId == null)
                throw new NSGetterRuntimeError("Grid queries require a NeoTile in an owning grid.");
            var content = ResolveContent(gridId);
            if (client.ResolveValueRow(receiverId) is not ObjectMemberValue tile
                || !client.HasWorldKind(tile.classId, "tile"))
                throw new NSGetterRuntimeError($"Value '{receiverId}' is not a tile.");
            if (client.ResolveClassChildRow(tile, "Cell") is not Vector2MemberValue { value: not null } local)
                throw new NSGetterRuntimeError($"Tile '{receiverId}' has no local Cell.");
            client.NoteRowRead(local.id);
            var cell = Cell(origin, NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(local.value.x, local.value.y));
            client.NoteGridRead(content, receiverId, cell, true);
            return (content, cell, receiverId);
        }

        internal INeoTileGridContent ResolveContent(string gridId)
        {
            if (!contentByGrid.TryGetValue(gridId, out var content))
            {
                MemberValue grid = client.ResolveValueRow(gridId)
                    ?? throw new NSGetterRuntimeError($"Grid '{gridId}' has no stored value.");
                string classId = ClassIdOf(gridId, grid)
                    ?? throw new NSGetterRuntimeError($"Grid '{gridId}' has no class.");
                if (!factories.TryGetValue(classId, out var factory))
                    throw new NSGetterRuntimeError($"Grid '{gridId}' has no registered content factory.");
                content = factory(client, gridId);
                RegisterContent(content);
            }
            return content;
        }

        /// <summary>A row's class: its stamp, else its placing member's (P75 virtual rows).</summary>
        private string? ClassIdOf(string id, MemberValue row) =>
            row.classId ?? (client.TryInferMemberForValueId(id, out Member? member)
                && member is ClassMember placing
                && placing.TryGetDeclaredClassId(out string declaredClassId)
                ? declaredClassId
                : null);

        private static Vector2Int Cell(Vector2Int origin, Vector2Int offset)
        {
            long x = (long)origin.x + offset.x;
            long y = (long)origin.y + offset.y;
            if (x < int.MinValue || x > int.MaxValue || y < int.MinValue || y > int.MaxValue)
                throw new NSGetterRuntimeError("World cell coordinates must fit a signed 32-bit integer.");
            return new Vector2Int((int)x, (int)y);
        }

        private static object? RuntimeValue(INeoValueReference reference, NSGetterEvaluator.Context ctx)
        {
            if (reference.valueId is not string id)
                throw new NSGetterRuntimeError("Grid query result has no stored value.");
            return RuntimeValue(id, ctx);
        }

        private static object? RuntimeValue(string id, NSGetterEvaluator.Context ctx)
        {
            NeoValueNode? node = null;
            return RuntimeValue(id, ref node, ctx);
        }

        private static object? RuntimeValue(string id, ref NeoValueNode? node, NSGetterEvaluator.Context ctx)
        {
            if (ctx.client.ReadValue(id, ref node) is not { } row)
                throw new NSGetterRuntimeError("Grid query result has no stored value.");
            var ownership = ctx.client.TryGetValueOwnership(id, ref node, out NeoValueOwnership found) ? found : NeoValueOwnership.Asset;
            return NSGetterEvaluator.UnwrapRow(row, ctx, ownership, node);
        }
    }
}
