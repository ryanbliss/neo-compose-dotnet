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
    internal static class NeoWorldLayerRuntime
    {
        private static readonly Dictionary<string, (bool tile, bool link, string operation)> Methods = new()
        {
            ["system_b29e46b0-e951-400b-abc5-1070b4295d1c"] = (true, false, "ConvertAll"),
            ["system_28c5ce21-be25-4de6-8243-0cf7d86e62cb"] = (true, false, "ConvertAllPattern"),
            ["system_e1453818-2e4d-5ec3-b7ee-a2994507e539"] = (true, false, "TrySet"),
            ["system_4087fd9c-ceb1-5616-8779-6c4d7f379bfc"] = (true, false, "GetCount"),
            ["system_7afcfb2d-dccb-5398-b431-865c1457eaba"] = (true, false, "Contains"),
            ["system_e30a8a13-9a4a-5d1a-bbd8-988cf42eb3ae"] = (true, false, "IndexOf"),
            ["system_c9a358ad-96ee-5c93-8321-73d5a546e0fe"] = (true, false, "Remove"),
            ["system_3ecba6cc-9e6c-5b5d-aa5a-1de26eedaa6e"] = (true, false, "RemoveAt"),
            ["system_f77c4cbb-2df3-5350-b0bc-9bf99ade5082"] = (true, false, "Clear"),
            ["system_47765255-929f-5bc3-bb80-c02d4d7470bd"] = (true, false, "GetEnumerator"),
            ["system_d9d97231-c764-5824-b9b0-3c449743180e"] = (true, false, "GetTileCell"),
            ["system_92bac216-5060-5043-90fa-6666cc37f868"] = (true, false, "GetTileId"),
            ["system_0e919dfb-35f1-5620-a170-c8a341c7c4ff"] = (true, false, "GetTilesPattern"),
            ["system_e466139b-c531-47c5-98ff-a109900835c1"] = (true, true, "ConvertAll"),
            ["system_d420d2b5-74c7-4642-970d-eb04d0e896d0"] = (true, true, "ConvertAllPattern"),
            ["system_e61d3dc8-d4d9-437a-b7a6-2f409e4aee62"] = (true, true, "GetCount"),
            ["system_cd844400-5942-53d4-9cc4-dc428532cbd1"] = (true, true, "Contains"),
            ["system_96db0020-5d58-572d-a5f4-97d33fd73dee"] = (true, true, "IndexOf"),
            ["system_56704561-a4d9-5c0e-b1c9-ae5413f057c7"] = (true, true, "Remove"),
            ["system_0fee15ff-d775-5740-a1ea-feda8a4836db"] = (true, true, "RemoveAt"),
            ["system_a71f3e71-0cab-587d-9c57-32e69cf8cd48"] = (true, true, "Clear"),
            ["system_700e8f5a-5634-53ec-90e4-d4e75335e61c"] = (true, true, "GetEnumerator"),
            ["system_d8484b9c-4463-504e-a9e6-f20a0ebcd9d0"] = (true, true, "GetTileCell"),
            ["system_ed52c435-3d4a-555c-bc63-9db796f471fe"] = (true, true, "GetTileId"),
            ["system_87bc5708-4c9f-5263-91c2-c83cb76f9357"] = (true, true, "GetTilesPattern"),
            ["system_a147a969-b23e-58a8-b351-bdbde968ac00"] = (false, false, "TrySpawn"),
            ["system_e2575ec5-04b2-5f6b-8c8e-0ce04387308c"] = (false, false, "GetCount"),
            ["system_cd0cbb0e-8baf-5c93-884f-6921b1e5be23"] = (false, false, "Contains"),
            ["system_1be7077b-1cb3-51c3-8a76-b77fd3c5cc7c"] = (false, false, "IndexOf"),
            ["system_6d61ff59-58dc-5c14-9a0d-e36aa8d1885a"] = (false, false, "Remove"),
            ["system_529499bf-265c-5e98-b474-bee69567a1f3"] = (false, false, "RemoveAt"),
            ["system_0a1422c9-62b4-59d9-aafc-dadabfc710d3"] = (false, false, "Clear"),
            ["system_3c9d3213-1ded-5ade-9e86-a8a698fadbaa"] = (false, false, "GetEnumerator"),
            ["system_1362a56e-3d3d-56e6-b115-24a78f216b1b"] = (false, false, "GetObjectCell"),
            ["system_d0cba2de-82ee-56b9-8b47-61ebc1e6153e"] = (false, false, "GetObjectId"),
            ["system_2efd48d3-ab2e-52e6-a6ed-8a67513ea63d"] = (false, false, "GetObjectsCell"),
            ["system_0b9f7ba6-987a-597d-8fd3-f7604b91ff36"] = (false, false, "GetObjectsPattern"),
            ["system_855ebeef-50d6-563a-9518-56472de73ce4"] = (false, true, "GetObjectCell"),
            ["system_536e03f8-d177-5fbb-8391-112706dc761e"] = (false, true, "GetObjectId"),
            ["system_cce85e15-bede-5e77-8463-63805445eeeb"] = (false, true, "GetObjectsCell"),
            ["system_a2a601b0-7811-514c-896c-472db86fe38e"] = (false, true, "GetObjectsPattern"),
        };

        internal sealed class LayerView : NeoGeneratedClassValue
        {
            internal readonly NeoReadOnlyTileGridPrimitive Grid;
            internal readonly string LayerId;
            internal LayerView(NeoReadOnlyTileGridPrimitive grid, string layerId)
                : base(grid.Client, new NeoMemberClass(grid.Client,
                    NeoReadOnlyTileGridPrimitive.CreateClassDefaultMember(layerId, $"__world_layer:{grid.GridValueId}:{layerId}"), null), layerId)
            {
                Grid = grid;
                LayerId = layerId;
                MarkClassDefaultReference();
            }
        }

        internal static object ResolveLayer(object? receiver, string layerId, string source, NSGetterEvaluator.Context ctx)
        {
            string gridId;
            if (source == "link")
            {
                if (receiver is INeoValueReference { valueId: { } linkId })
                    ctx.client.CommitPlacementReads(linkId);
                else
                    ctx.client.CommitScriptWritesForGrid();
                var value = NeoLayerLinkRuntime.View(receiver, ctx);
                bool tile = ctx.client.HasWorldKind(value.classId, "tileLayerLink");
                string target = NeoWorldLayerLinkResolver.ResolveTargetLayerClassId(ctx.client, value.valueId!, value.classId!, tile);
                if (target != layerId)
                    throw new NSGetterRuntimeError("Layer access does not match the link's declared relation.");
                gridId = ctx.client.WorldPlacementOrigin(value.valueId!).gridId
                    ?? throw new NSGetterRuntimeError("A detached layer link has no owning grid Layer.");
            }
            else if (source == "grid")
            {
                // Layer access needs only the grid identity and its stored class.
                gridId = NSGetterEvaluator.FindRowIdByReference(receiver, ctx)
                    ?? (receiver as INeoValueReference)?.valueId
                    ?? NeoLayerLinkRuntime.View(receiver, ctx).valueId!;
            }
            else
                throw new NSGetterRuntimeError("Content requires a NeoTileGrid receiver.");
            return ResolveGridLayer(gridId, layerId, ctx);
        }

        internal static object ResolveGridLayer(string gridId, string layerId, NSGetterEvaluator.Context ctx)
        {
            if (ctx.client.ResolveValueRow(gridId) is not ObjectMemberValue gridRow)
                throw new NSGetterRuntimeError($"Grid '{gridId}' has no stored object value.");
            string gridClass = NeoGeneratedTypesSupport.ResolveClassValueClassId(ctx.client, gridId, gridRow)
                ?? throw new NSGetterRuntimeError($"Grid '{gridId}' has no class.");
            var queries = ctx.client.ScriptGridQueries;
            if (queries.BoundLayer(gridId, gridClass, layerId) is { } bound)
                return bound;
            bool tileLayer = ctx.client.HasWorldKind(layerId, "tileLayer");
            string relation = tileLayer ? InternalRecordRelationKinds.WorldGridTileLayer : InternalRecordRelationKinds.WorldGridObjectLayer;
            if (!ctx.client.HasWorldKind(gridClass, "tileGrid"))
                throw new NSGetterRuntimeError("Content requires a NeoTileGrid receiver.");
            if (!ctx.client.InternalRecordRelations.HasTarget(relation, gridClass, layerId))
                throw new NSGetterRuntimeError($"Grid '{gridClass}' has no declared layer '{layerId}'.");
            var content = ctx.client.ScriptGridQueries.ResolveContent(gridId);
            var view = queries.GeneratedLayer(gridId, layerId);
            if (view is null)
                return new LayerView(content.Primitive, layerId);
            queries.BindLayer(gridId, gridClass, layerId, view);
            return view;
        }

        internal static bool Handles(string memberId) => Methods.ContainsKey(memberId);

        internal static (bool tile, bool link, string operation) Resolve(string memberId) =>
            Methods.GetValueOrDefault(memberId);

        internal static bool TryInvoke(string memberId, object? receiver, object?[] args, TypeInfo[]? types,
            NSGetterEvaluator.Context ctx, out object? result,
            NeoScriptScope? caller = null, CallFunctionPointer? site = null)
        {
            if (Methods.TryGetValue(memberId, out var method))
            {
                result = Invoke(method, receiver, args, types, ctx, caller, site);
                return true;
            }
            result = null;
            return false;
        }

        internal static object Spawn(object? receiver, object? position, object? item,
            NSGetterEvaluator.Context ctx, NeoScriptScope caller, CallFunctionPointer site)
        {
            return Place(new NeoLayerQuery(ctx.client, receiver, false, false, ctx), false, position, item, ctx, caller, site);
        }

        private static object Place(NeoLayerQuery scope, bool tile, object? position, object? item,
            NSGetterEvaluator.Context ctx, NeoScriptScope? caller, CallFunctionPointer? site)
        {
            var cell = Cell(position);
            NSGetterEvaluator.TrackPlacementAlias(item, ctx);
            var entry = NeoPlacementEntry.FromScript(item, tile, ctx);
            var grid = scope.Grid!;
            return NeoLayerLinkRuntime.ConstructResult(grid.TryPlaceConstructedLayerEntry(scope.LayerId, cell, entry, tile,
                ctx.valueOwnership == NeoValueOwnership.Session ? NeoValueOwnership.Session : NeoValueOwnership.Save, ctx), ctx, caller, site);
        }

        internal static object? Invoke((bool tile, bool link, string operation) method, object? receiver,
            object?[] args, TypeInfo[]? types, NSGetterEvaluator.Context ctx,
            NeoScriptScope? caller, CallFunctionPointer? site)
        {
            object? result = null;
            var scope = new NeoLayerQuery(ctx.client, method.link ? NeoLayerLinkRuntime.View(receiver, ctx) : receiver, method.tile, method.link, ctx);
            string op = method.operation;
            if (op is "TrySpawn" or "TrySet")
            {
                return Place(scope, method.tile, args[0], args[1], ctx, caller, site);
            }
            if (op == "ConvertAll")
                return (long)scope.ConvertAll(types!);
            if (op == "ConvertAllPattern")
                return (long)scope.ConvertPattern(args[0], Cell(args[1]), types!);
            if (op == "GetCount")
                result = (long)scope.GetCount();
            else if (op is "Contains" or "IndexOf" or "Remove")
            {
                string? id = NSGetterEvaluator.FindRowIdByReference(args[0], ctx) ?? (args[0] as INeoValueReference)?.valueId;
                if (op == "IndexOf")
                    result = (long)scope.IndexOfId(id);
                else
                    result = scope.ContainsId(id, remove: op == "Remove");
            }
            else if (op == "RemoveAt")
                scope.RemoveAt(checked(Convert.ToInt32(args[0])));
            else if (op == "Clear")
                scope.Clear();
            else
            {
                TypeInfo element = scope.Element(types);

                if (op == "GetEnumerator")
                    result = scope.Enumerator(element);
                else if (op.EndsWith("Pattern", StringComparison.Ordinal))
                    result = scope.InPattern(args[0], Cell(args[1]), element);
                else if (op == "GetObjectsCell")
                    result = scope.AllAt(Cell(args[0]), element);
                else if (op.EndsWith("Cell", StringComparison.Ordinal))
                    result = scope.FirstAt(Cell(args[0]), element);
                else
                    result = scope.FirstById(args[0] as string, element);
            }
            return result;
        }

        private static Vector2Int Cell(object? value) => NeoGeneratedTypesSupport.ReadVector2IntValue(value)
            ?? throw new NSGetterRuntimeError("A layer cell must be a Vector2Int.");
    }

    /// <summary>One generated layer operation, bound after pending grid writes are visible.</summary>
    public readonly struct NeoLayerQuery
    {
        private readonly NeoClient client;
        private readonly bool tile;
        private readonly NeoGeneratedClassValue? link;
        internal readonly NeoReadOnlyTileGridPrimitive? Grid;
        internal readonly string LayerId;

        private readonly NSGetterEvaluator.Context? context;
        private readonly NeoValueOwnership ownership;
        private readonly bool readOnlyLayer;
        private NSGetterEvaluator.Context Context => context ?? client.CreateGetterContext(ownership);

        internal NeoLayerQuery(NeoClient client, object? receiver, bool tile, bool directLink, NSGetterEvaluator.Context? ctx)
        {
            this.client = client;
            readOnlyLayer = receiver is NeoGeneratedTileLayerValue { IsReadOnly: true };
            context = ctx;
            ownership = (receiver as NeoGeneratedClassValue)?.StorageOwnership ?? NeoValueOwnership.Asset;
            link = null;
            this.tile = tile;
            if (directLink)
            {
                link = (NeoGeneratedClassValue)receiver!;
                client.CommitPlacementReads(link.valueId!);
                LayerId = NeoWorldLayerLinkResolver.ResolveTargetLayerClassId(client, link.valueId!, link.classId!, tile);
                var placement = client.WorldPlacementOrigin(link.valueId!);
                Grid = placement.gridId is null ? null : NeoReadOnlyTileGridPrimitive.Resolve(client, placement.gridId);
            }
            else if (receiver is NeoWorldLayerRuntime.LayerView view)
            {
                Grid = view.Grid;
                LayerId = view.LayerId;
            }
            else if (receiver is NeoGeneratedTileLayerValue tiles)
            {
                Grid = tiles.BoundPrimitive;
                LayerId = tiles.LayerId;
            }
            else if (receiver is NeoGeneratedObjectLayerValue objects)
            {
                Grid = objects.BoundPrimitive;
                LayerId = objects.LayerId;
            }
            else
                throw new NSGetterRuntimeError("Layer APIs require a layer bound to a grid.");
            if (!directLink)
                client.CommitScriptWritesForGrid(Grid!.GridValueId);
        }

        public int GetCount()
        {
            if (tile && Grid != null && Grid.LookupCache.TileRanges(LayerId) is { Exclusive: true } ranges)
            {
                NoteMembership();
                int occupied = 0;
                foreach (var range in ranges.Items)
                    if (link == null || range.Anchor.SourceTileLayerLinkId == link.valueId)
                        occupied = checked(occupied + range.State.Count(range.Width, range.Height));
                return occupied;
            }
            if (link != null && (!tile || Grid?.LookupCache.TileRanges(LayerId) == null))
                return LinkEntries().Count;
            if (!tile)
            {
                NoteMembership();
                return Grid!.LookupCache.ObjectCount(LayerId);
            }
            int count = 0;
            foreach (string _ in All())
                count = checked(count + 1);
            return count;
        }

        public bool Contains(INeoValueReference? entry) => ContainsId(entry?.valueId, remove: false);
        public bool Remove(INeoValueReference? entry) => ContainsId(entry?.valueId, remove: true);
        public int IndexOf(INeoValueReference? entry) => IndexOfId(entry?.valueId);

        internal bool ContainsId(string? id, bool remove)
        {
            if (!tile && link is null)
            {
                NoteMembership();
                if (id is null || Grid!.LookupCache.ObjectPlacement(LayerId, id) is not { } placement)
                    return false;
                if (remove)
                    Remove(id, Context, placement.SourceLayerLinkId);
                return true;
            }
            else if (IndexOfId(id) < 0)
                return false;
            if (remove)
                Remove(id!, Context, link?.valueId);
            return true;
        }

        internal int IndexOfId(string? id)
        {
            if (!tile && link is null)
            {
                NoteMembership();
                return id is null ? -1 : Grid!.LookupCache.ObjectIndex(LayerId, id);
            }
            int index = 0;
            foreach (string candidate in All())
            {
                if (candidate == id)
                    return index;
                index++;
            }
            return -1;
        }

        public void RemoveAt(int index)
        {
            if (index < 0)
                throw new NSGetterRuntimeError("Layer index must be nonnegative.");
            string? target = null;
            if (!tile && link is null)
            {
                NoteMembership();
                var records = Grid!.LookupCache.ObjectRecords(LayerId);
                if (index < records.Count)
                    target = records[index].InstanceId;
            }
            else
            {
                foreach (var id in All())
                {
                    if (index-- != 0)
                        continue;
                    target = id;
                    break;
                }
            }
            if (target is null)
                throw new NSGetterRuntimeError("Layer index is out of range.");
            Remove(target, Context);
        }

        internal TypeInfo Element(TypeInfo[]? types) => types is { Length: > 0 } ? types[0] : tile ? TileType : ObjectType;
        public object GetEnumerator() => Enumerator(Element(null));
        private static readonly ClassTypeInfo TileType = new() { type = MemberKind.Class, required = true, classId = "system_d7fa161b-b269-4bf1-9ec9-3aebec67e6e0" };
        private static readonly ClassTypeInfo ObjectType = new() { type = MemberKind.Class, required = true, classId = "system_61b30a92-90dc-4bf8-8503-ee4f6414effc" };

        internal object Enumerator(TypeInfo element) => new NeoWorldQuerySequence(client, element, Grid?.GridValueId, All()).GetEnumerator(Context);
        public object? FirstAt(Vector2Int cell, TypeInfo[] types) => FirstAt(cell, types[0]);
        public object? FirstById(string id, TypeInfo[] types) => FirstById(id, types[0]);
        public object AllAt(Vector2Int cell, TypeInfo[] types) => AllAt(cell, types[0]);
        public object InPattern(INeoCellPattern pattern, Vector2Int cell, TypeInfo[] types) => InPattern(pattern, cell, types[0]);

        public int ConvertAll(TypeInfo[] types) => ConvertTiles(All(), types, true);
        public int ConvertAll(INeoCellPattern pattern, Vector2Int cell, TypeInfo[] types) =>
            ConvertPattern(pattern, cell, types);

        internal int ConvertPattern(object? pattern, Vector2Int cell, TypeInfo[] types) =>
            ConvertOffsets(cell, pattern is NeoGeneratedCellPatternValue view
                ? view.Offsets : NeoCellPatternOffsets.Read(pattern, Context), types);

        private int ConvertOffsets(Vector2Int cell, Vector2Int[] offsets, TypeInfo[] types) =>
            ConvertTiles(Pattern(cell, offsets), types, false, cell, offsets);

        private int ConvertTiles(IEnumerable<string> winners, TypeInfo[] types, bool whole = false, Vector2Int cell = default, Vector2Int[]? offsets = null)
        {
            if (!tile || Grid is null)
                throw new InvalidOperationException("ConvertAll requires an attached tile layer or link.");
            // Script factories may supply read-only views before the renderer binds
            // content. Gameplay writes use the executing store in that case.
            NeoValueOwnership store;
            if (link != null)
            {
                // Like TrySet, write through Tiles even on a read-only link wrapper.
                store = link.WritableBackingNode.Get<NeoMemberList>("Tiles").ownership;
                if (store is not (NeoValueOwnership.Save or NeoValueOwnership.Session))
                    return 0;
            }
            else if (context?.valueOwnership is NeoValueOwnership.Save or NeoValueOwnership.Session)
                store = context.valueOwnership;
            else if (!readOnlyLayer && Grid is NeoTileGridPrimitive writable)
                store = writable.WriteOwnership;
            else
                throw new InvalidOperationException("ConvertAll requires a writable tile layer.");
            if (types is not { Length: 2 } || types[0] is not ClassTypeInfo { classId: { } from }
                || types[1] is not ClassTypeInfo { classId: { } to })
                throw new ArgumentException("ConvertAll requires two tile classes.");
            return client.ConvertTiles(store, winners, from, to, LayerId, Grid, whole, cell, offsets, link?.valueId);
        }

        internal object? FirstAt(Vector2Int cell, TypeInfo element) => First(At(cell), element);
        internal object? FirstById(string? id, TypeInfo element) => First(ById(id), element);
        internal object AllAt(Vector2Int cell, TypeInfo element) => new NeoWorldQuerySequence(client, element, Grid?.GridValueId, At(cell));
        internal object InPattern(object? pattern, Vector2Int cell, TypeInfo element) =>
            new NeoWorldQuerySequence(client, element, Grid?.GridValueId, Pattern(cell, pattern is NeoGeneratedCellPatternValue view
                ? view.Offsets : NeoCellPatternOffsets.Read(pattern, Context)));

        private object? First(IEnumerable<string> rows, TypeInfo element)
        {
            var ctx = Context;
            using var liveRows = client.ReadLiveRows();
            foreach (string id in rows)
                if (NeoWorldQuerySequence.TryRead(client, id, element, ctx, out var result))
                    return result;
            return null;
        }

        private IReadOnlyList<string> LinkEntries()
        {
            var list = link!.BackingNode.Get<NeoMemberList>(tile ? "Tiles" : "Objects");
            client.NoteRowRead(link.valueId!);
            if (list.value is { } listRow)
                client.NoteRowRead(listRow.id);
            return list.ResolveEntryValueIds();
        }

        private IEnumerable<string> All()
        {
            if (link is not null)
            {
                var ranges = tile ? Grid?.LookupCache.TileRanges(LayerId) : null;
                foreach (string id in LinkEntries())
                {
                    if (ranges != null && ranges.ById.TryGetValue(id, out var range))
                    {
                        foreach (var cell in range.Cells())
                            yield return client.TileView(range, cell).PlacementValueId;
                    }
                    else
                        yield return id;
                }
            }
            else if (tile)
            {
                NoteMembership();
                foreach (var candidates in Grid!.LookupCache.TileCandidatesInCellOrder(LayerId))
                    if (candidates.Count != 0)
                        yield return candidates[candidates.Count - 1].PlacementValueId;
            }
            else
            {
                NoteMembership();
                using var read = Grid!.LookupCache.ReadObjects(LayerId);
                foreach (var row in read.Items)
                    yield return row.InstanceId;
            }
        }

        private void NoteMembership()
        {
            client.NoteGridLayerRead(client.ScriptGridQueries.ResolveContent(Grid!.GridValueId), LayerId, tile);
        }

        private IEnumerable<string> At(Vector2Int cell)
        {
            if (Grid is not null)
            {
                client.NoteGridRead(client.ScriptGridQueries.ResolveContent(Grid.GridValueId), link?.valueId ?? Grid.GridValueId, cell, tile);
                if (tile)
                {
                    var candidates = Grid.LookupCache.TileCandidatesAt(LayerId, cell);
                    for (int i = candidates.Count - 1; i >= 0; i--)
                        if (link is null || candidates[i].SourceTileLayerLinkId == link.valueId)
                        {
                            yield return candidates[i].PlacementValueId;
                            break;
                        }
                }
                else
                    foreach (var row in Grid.LookupCache.PlacementsAt(LayerId, cell))
                        if (link is null || row.SourceLayerLinkId == link.valueId)
                            yield return row.InstanceId;
                yield break;
            }
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, link!.valueId!);
            foreach (string id in All())
            {
                if (client.ResolveValueRow(id) is not ObjectMemberValue row)
                    continue;
                client.NoteRowRead(id);
                if (tile)
                {
                    if (client.ResolveClassChildRow(row, "Cell") is Vector2MemberValue { value: not null } local)
                    {
                        client.NoteRowRead(local.id);
                        if (NeoReadOnlyTileGridPrimitive.RoundedPlacementCell(local.value.x, local.value.y) == cell)
                            yield return id;
                    }
                }
                else
                {
                    var dependencies = new HashSet<string>();
                    bool found = NeoCollections.Includes(primitive.ReadObjectFootprint(row, primitive.ReadObjectOrigin(row, dependencies), dependencies), cell);
                    foreach (string dependency in dependencies)
                        client.NoteRowRead(dependency);
                    if (found)
                        yield return id;
                }
            }
        }

        private IEnumerable<string> Pattern(Vector2Int cell, Vector2Int[] offsets)
        {
            foreach (var offset in offsets)
                foreach (string id in At(NeoReadOnlyTileGridPrimitive.CheckedPlacementCell(cell, offset)))
                    yield return id;
        }

        private IEnumerable<string> ById(string? instanceId)
        {
            if (instanceId is null)
                yield break;
            if (tile && Grid is not null)
            {
                NoteMembership();
                var record = Grid.LookupCache.TileInstanceRecord(LayerId, instanceId);
                if (record is not null && (link is null || record.SourceTileLayerLinkId == link.valueId))
                    yield return record.PlacementValueId;
                yield break;
            }
            if (!tile && Grid is not null)
            {
                NoteMembership();
                var record = Grid.LookupCache.ObjectPlacement(LayerId, instanceId);
                if (record is not null && (link is null || record.Value.SourceLayerLinkId == link.valueId))
                    yield return record.Value.InstanceId;
                yield break;
            }
            foreach (string id in All())
                if (id == instanceId)
                {
                    yield return id;
                    yield break;
                }
        }

        private IEnumerable<string> Stored()
        {
            if (link is not null || !tile)
            {
                foreach (string id in link != null && tile ? LinkEntries() : All())
                    yield return id;
                yield break;
            }
            NoteMembership();
            if (Grid!.LookupCache.TileRanges(LayerId) is { } ranges)
                foreach (var range in ranges.Items)
                    yield return range.Row.id;
            foreach (var record in Grid!.LookupCache.TileRecords(LayerId))
                yield return record.PlacementValueId;
        }

        public void Clear()
        {
            var context = Context;
            using var immediate = new NeoWritePlan.Immediate(client);
            var plan = immediate.Plan;
            var ranges = tile ? Grid?.LookupCache.TileRanges(LayerId) : null;
            var store = context.valueOwnership == NeoValueOwnership.Session ? NeoValueOwnership.Session : NeoValueOwnership.Save;
            if (context.valueOwnership == NeoValueOwnership.Asset && Grid is NeoTileGridPrimitive writable)
                store = writable.WriteOwnership;
            foreach (string id in Stored())
            {
                if (ranges != null && ranges.ById.TryGetValue(id, out var range) && client.StageClearRange(plan, store, range))
                    continue;
                PrepareRemove(plan, id, context, link?.valueId);
            }
            plan.Commit();
        }

        private void Remove(string id, NSGetterEvaluator.Context context, string? owner = null)
        {
            using var immediate = new NeoWritePlan.Immediate(client);
            var plan = immediate.Plan;
            if (!tile && owner != null && client.UnobservedPlacementGraph(Grid!.GridValueId) is { } graph &&
                graph.Nodes.TryGetValue(owner, out var parent) && parent.Link?.CurrentObjects is { } list &&
                client.TryDetachLive(plan, Grid.LookupCache, list, id, context))
                return;
            PrepareRemove(plan, id, context, owner);
            plan.Commit();
        }

        private void PrepareRemove(NeoWritePlan plan, string id, NSGetterEvaluator.Context context, string? knownOwner = null)
        {
            if (tile && client.StageTileCell(plan, context.valueOwnership == NeoValueOwnership.Session ? NeoValueOwnership.Session : NeoValueOwnership.Save, id, string.Empty))
                return;
            if (plan.Resolve(id) is not { IsRemoved: false } row)
                return;
            string? sourceLink = knownOwner ?? (tile
                ? Grid?.LookupCache.TileRanges(LayerId)?.ById.GetValueOrDefault(id)?.Anchor.SourceTileLayerLinkId ?? Grid?.LookupCache.TileRecord(LayerId, id)?.SourceTileLayerLinkId
                : Grid!.LookupCache.ObjectPlacement(LayerId, id)?.SourceLayerLinkId);
            if (sourceLink is null)
                throw new NSGetterRuntimeError("Layer entry has no owning link.");
            // Insertion and removal share the link's live list. Read captures
            // and overlays still resolve the full receiver and its ownership.
            var model = !tile && client.UnobservedPlacementGraph(Grid!.GridValueId) is { } graph
                && graph.Nodes.TryGetValue(sourceLink, out var parent) ? parent.Link : null;
            NeoMemberList list;
            if (model?.CurrentObjects is { } current)
                list = current;
            else
            {
                row = null;
                NeoValueNode? linkNode = null;
                var owner = NeoLayerLinkRuntime.View(NSGetterEvaluator.ReadReference(sourceLink, false, ref linkNode, context), context);
                list = owner.WritableBackingNode.Get<NeoMemberList>(tile ? "Tiles" : "Objects");
                if (model != null)
                    model.PlacedObjects = list as NeoMemberListWritable;
            }
            if (tile && list.ownership == NeoValueOwnership.Asset)
            {
                var ownership = context.valueOwnership == NeoValueOwnership.Session ? NeoValueOwnership.Session : NeoValueOwnership.Save;
                if (context.valueOwnership == NeoValueOwnership.Asset && Grid is NeoTileGridPrimitive mutable)
                    ownership = mutable.WriteOwnership;
                bool tombstone = client.values.ContainsKey(id) || !plan.TryGetWritable(ownership, id, out _);
                client.StageOwnedRemoval(plan, ownership, id, list.EntryMember, tombstone);
                return;
            }
            if (list is not NeoMemberListWritable writable || list.ownership == NeoValueOwnership.Asset)
                throw new NSGetterRuntimeError("Layer content is immutable.");
            plan.RemovingLayerEntries = true;
            writable.PrepareRemoveUnorderedEntry(plan, id, row);
        }
    }
}
