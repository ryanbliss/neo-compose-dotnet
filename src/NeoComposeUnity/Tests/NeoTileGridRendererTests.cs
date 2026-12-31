// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Tilemaps;
using UnityEngine.TestTools;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Tests
{
    public partial class NeoTileGridRendererTests
    {
        private const string TileClassId = "tile-class";
        private const string ObjectClassId = "object-class";
        private const string SortingGroupClassId = "sorting-group-class";
        private const string PlacementTileClassId = "object-placement-tile-class";
        /// <summary>
        /// The real system enum id (P48 §2.1). Pinned rather than synthesized
        /// because <see cref="NeoPlayDirection"/> pins the option ids, and a
        /// fixture that invented its own would test the fixture.
        /// </summary>
        private const string PlayDirectionEnumId =
            "system_705ccc39-e46e-4c9f-af3e-3ec8fd818709";
        private const string TileLayerLinkClassId = "tile-layer-link-class";
        private const string TileLayerLinkSystemBaseClassId =
            "tile-layer-link-system-base-class";
        private const string ObjectLayerLinkSystemBaseClassId =
            "object-layer-link-system-base-class";
        private const string BaseTileClassId = "base-tile-class";
        private const string SubTileClassId = "sub-tile-class";
        private const string OtherTileClassId = "other-tile-class";
        private const string BackgroundLayerClassId = "background-layer-class";
        private const string ObjectsLayerClassId = "objects-layer-class";

        [Test]
        public void InsertingEarlierObjectPreservesSiblingRootAndSorting()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var sprite = CreateTestSprite("ordered-sibling");
            var factories = BuildClassBackedReadOnlyFactories(sprite);
            factories[ObjectClassId] = (c, n) => new TestComposedSpriteObject(c, n) { Sprite = sprite };
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var go = new GameObject("Object insertion");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                    new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
                Assert.IsTrue(renderer.TryGetObjectRoot("shop-1", out var original));
                var drawn = original.GetComponentInChildren<SpriteRenderer>();
                int order = drawn.sortingOrder;
                NeoTileGridChangedArgs? changed = null;
                using var subscription = primitive.OnChanged(args => changed = args);
                client.SetWritableValue(NeoValueOwnership.Save, new ObjectMemberValue
                {
                    id = "aaa-earlier",
                    classId = ObjectClassId,
                    containerId = "objects-link-objects",
                    value = new Dictionary<string, string>(),
                });
                Assert.IsTrue(renderer.TryGetObjectRoot("shop-1", out var after));
                Assert.AreSame(original, after, "An insertion must not reset sibling gameplay controllers.");
                Assert.AreEqual(order, drawn.sortingOrder, "Membership rank is not draw order.");
                var added = changed!.ObjectLayers.Single();
                Assert.That(added.ChangedInstances, Has.No.Member(new NeoObjectInstanceId("shop-1")), "A shifted rank is not a sibling change.");
                Assert.That(added.ChangedCells, Has.No.Member(new Vector2Int(10, 20)));
                Assert.That(added.AddedOrChangedInstances, Has.Member(new NeoObjectInstanceId("aaa-earlier")));
                client.SetWritableValue(NeoValueOwnership.Save, new ObjectMemberValue
                {
                    id = "aaa-earlier",
                    classId = ObjectClassId,
                    containerId = "objects-link-objects",
                    mark = NeoValueMarks.Removed,
                });
                Assert.IsTrue(renderer.TryGetObjectRoot("shop-1", out after));
                Assert.AreSame(original, after);
                Assert.AreEqual(order, drawn.sortingOrder);
                Assert.That(changed!.ObjectLayers.Single().ChangedCells, Has.No.Member(new Vector2Int(10, 20)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite.texture);
                UnityEngine.Object.DestroyImmediate(sprite);
            }
        }

        [Test]
        public void RenderEnumeration_PreservesPendingTilesWhenAnObjectMovesBetweenYields()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var expected = primitive.GetTileProjections(BackgroundLayerClassId)
                .Select(tile => (tile.InstanceId, tile.Cell)).ToArray();
            using var iterator = primitive.EnumerateTileProjections(BackgroundLayerClassId, out int cellCount).GetEnumerator();
            Assert.AreEqual(expected.Length, cellCount);
            Assert.IsTrue(iterator.MoveNext());
            var actual = new List<(NeoTileInstanceId, Vector2Int)> { (iterator.Current.InstanceId, iterator.Current.Cell) };
            client.SetWritableValue(NeoValueOwnership.Save, new Vector3MemberValue
            {
                id = "shop-1-position",
                value = new NeoVector3Value { x = 30, y = 40 },
            });
            while (iterator.MoveNext())
                actual.Add((iterator.Current.InstanceId, iterator.Current.Cell));
            CollectionAssert.AreEqual(expected, actual);
        }

        [Test]
        public void LookupCacheKeepsLayerIdsAcrossPlacementWrites()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });
            var cache = primitive.LookupCache;
            var objectLayers = cache.ObjectLayerIds;
            var tileLayers = cache.TileLayerIds;
            CollectionAssert.AreEqual(primitive.ResolveObjectLayerIds(), objectLayers);
            CollectionAssert.AreEqual(primitive.ResolveTileLayerIds(), tileLayers);
            CollectionAssert.Contains(objectLayers, ObjectsLayerClassId);
            CollectionAssert.Contains(tileLayers, BackgroundLayerClassId);

            NeoGeneratedTypesSupport.SetPlacementVector3(WritableObject(client, "shop-1"), "Position", new NeoReadOnlyVector3(30, 40, 0));
            Assert.AreSame(objectLayers, cache.ObjectLayerIds, "An object move must not walk the grid's link rows again.");
            Assert.AreSame(tileLayers, cache.TileLayerIds, "An object move must not walk the grid's link rows again.");

            // A new placement is a structural write; the ids are re-resolved
            // and still match the primitive.
            Assert.IsTrue(primitive.TrySet(BackgroundLayerClassId, new Vector2Int(40, 40), TileClassId, new[] { TileClassId }).Ok);
            CollectionAssert.AreEqual(primitive.ResolveObjectLayerIds(), cache.ObjectLayerIds);
            CollectionAssert.AreEqual(primitive.ResolveTileLayerIds(), cache.TileLayerIds);
        }

        [Test]
        public void RangePointWritesInOneTransaction()
        {
            var data = BuildGridGetterProjectData();
            AddPlacementResultSchema(data);
            const string setId = NeoLayerLinkRuntime.TrySetId;
            data.classes[TileLayerLinkSystemBaseClassId].schema["TrySet"] = setId;
            data.members[setId] = new FunctionMember
            {
                id = setId,
                projectId = "project-a",
                name = "TrySet",
                kind = MemberKind.Function,
                argumentTypes = new[]
                {
                    new FunctionArgumentTypeInfo { name = "cell", type = MemberKind.Vector2Int, required = true },
                    new FunctionArgumentTypeInfo { name = "tile", type = MemberKind.Class, classId = TileClassId, required = true },
                },
                returnTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = "system_8244dd57-5f81-569e-96b8-6a4d46dc5e09", required = true },
            };
            data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            ((ObjectMemberValue)data.values["class-backed-placement"]).tileSize = new[] { 100, 100 };
            ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "background-link" };
            // The System Cell default gives a materialized tile a second row.
            // Unrelated ranges make a full index rebuild visible in the allocation budget.
            ((Vector2IntMember)data.members["tile-instance-cell-member"]).defaultValue =
                new Vector2MemberValueBase { value = new NeoVector2Value() };
            var entries = new List<string> { "class-backed-placement" };
            for (int j = 0; j < 160; j++)
            {
                string id = "block" + j;
                entries.Add(id);
                data.values[id] = new ObjectMemberValue
                {
                    id = id,
                    classId = TileClassId,
                    tileSize = new[] { 2, 2 },
                    containerId = "background-link-tiles",
                    value = new Dictionary<string, string> { { "Cell", id + "-cell" } },
                };
                data.values[id + "-cell"] = new Vector2MemberValue
                {
                    id = id + "-cell",
                    value = new NeoVector2Value { x = 200 + 3 * j, y = 10 },
                };
            }
            ((ArrayMemberValue)data.values["background-link-tiles"]).value = entries.ToArray();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var allowed = new[] { TileClassId, OtherTileClassId };
            var cells = (from y in Enumerable.Range(41, 5) from x in Enumerable.Range(37, 7) select new Vector2Int(x, y)).ToArray();
            var center = new[] { Vector2Int.zero };
            const string layer = BackgroundLayerClassId;
            Action Transaction(Func<Vector2Int, bool> write) => () => client.RunTransaction(() =>
            {
                foreach (var cell in cells)
                    if (grid.ResolveTile(layer, cell)!.Tile.classId != TileClassId || !write(cell))
                        Assert.Fail($"Could not change {cell}");
            });
            long Measure(string name, Action use, Action? prepare = null)
            {
                var samples = new double[21];
                long bytes = 0;
                for (int i = -4; i < samples.Length; i++)
                {
                    prepare?.Invoke();
                    var before = grid.LookupCache.TileRanges(layer);
                    long start = GC.GetAllocatedBytesForCurrentThread();
                    long time = System.Diagnostics.Stopwatch.GetTimestamp();
                    use();
                    if (i >= 0)
                    {
                        samples[i] = (System.Diagnostics.Stopwatch.GetTimestamp() - time) * 1000d / System.Diagnostics.Stopwatch.Frequency;
                        bytes += GC.GetAllocatedBytesForCurrentThread() - start;
                    }
                    Assert.AreSame(before, grid.LookupCache.TileRanges(layer), name);
                    Assert.AreEqual(35, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), OtherTileClassId, TileClassId, layer, grid, whole: true));
                }
                Array.Sort(samples);
                Debug.Log($"35 range cells {name} median {samples[10]:F3} ms, mean {bytes / samples.Length} B");
                return bytes / samples.Length;
            }
            var index = grid.LookupCache.TileRanges(layer);
            long set = Measure("TrySet", Transaction(cell => grid.TrySet(layer, cell, OtherTileClassId, allowed).Ok));
            long convert = Measure("TryConvert", Transaction(cell => grid.TryConvertClass(grid.ResolveTile(layer, cell)!.InstanceId, OtherTileClassId, allowed).Ok));
            long single = Measure("ConvertAll", Transaction(cell => client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), TileClassId, OtherTileClassId, layer, grid, center: cell, offsets: center) == 1));
            // A regular script execution owns its change batch, without RunTransaction.
            var type = new ClassTypeInfo { type = MemberKind.Class, classId = TileClassId, required = true };
            var loop = new ForEachInstruction
            {
                type = InstructionKind.ForEach,
                binding = new LoopBinding { id = "tile", typeInfo = type, isReadonly = true, writability = WritabilityKind.ReadOnly },
                collectionPointer = new VariablePointer { type = PointerKind.Variable, variableId = "tiles" },
                collectionTypeInfo = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = type },
                instructions = new Instruction[]
                {
                    new FunctionCallInstruction
                    {
                        type = InstructionKind.FunctionCall,
                        call = new TileConvertPointer
                        {
                            type = PointerKind.TileConvert,
                            receiverPointer = new VariablePointer { type = PointerKind.Variable, variableId = "tile" },
                            callSiteId = "water",
                            targetClassId = OtherTileClassId,
                        },
                    },
                },
            };
            var body = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[] { loop },
            };
            var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            var tiles = new object?[cells.Length];
            var scope = new Dictionary<string, object?> { ["tiles"] = tiles };
            long script = Measure("NeoScript TryConvert", () =>
            {
                for (int i = 0; i < cells.Length; i++)
                {
                    var id = grid.ResolveTile(layer, cells[i])!.InstanceId.Value;
                    tiles[i] = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow(id)!, ctx, NeoValueOwnership.Save);
                }
                NeoScriptExecutor.Execute(client, body, scope, ctx);
            });
            var cellType = new PrimitiveTypeInfo { type = MemberKind.Vector2Int, required = true };
            var create = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true },
                        fields = Array.Empty<FunctionClassConstructorField>(),
                    },
                },
            };
            var put = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                callSiteId = "setTile",
                memberId = setId,
                receiver = CallReceiver.Instance(new VariablePointer { type = PointerKind.Variable, variableId = "link" }),
                args = new Pointer[] { new VariablePointer { type = PointerKind.Variable, variableId = "cell" }, create },
            };
            var placement = new FunctionWithReturnType
            {
                compilerRevision = body.compilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = body.typeInfo,
                instructions = new Instruction[]
                {
                    new ForEachInstruction
                    {
                        type = InstructionKind.ForEach,
                        binding = new LoopBinding { id = "cell", typeInfo = cellType, isReadonly = true, writability = WritabilityKind.ReadOnly },
                        collectionPointer = new VariablePointer { type = PointerKind.Variable, variableId = "cells" },
                        collectionTypeInfo = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = cellType },
                        instructions = new Instruction[] { new FunctionCallInstruction { type = InstructionKind.FunctionCall, call = put } },
                    },
                },
            };
            scope["cells"] = cells.Select(c => (object)new NeoVector2Value { x = c.x, y = c.y }).ToArray();
            scope["link"] = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("background-link")!, ctx, NeoValueOwnership.Save);
            long constructed = Measure("NeoScript TrySet(new)", () => NeoScriptExecutor.Execute(client, placement, scope, ctx));
            Assert.Less(constructed, single * 2);
            Assert.Less(script, single * 3);
            Assert.AreSame(index, grid.LookupCache.TileRanges(layer));
            Assert.Less(set, single * 2);
            Assert.Less(convert, single * 2);

            void Place() => NeoScriptExecutor.Execute(client, placement, scope, ctx);
            long repeated = Measure("repeated placement", Place, Place);
            long refill = Measure("refill", Place, () =>
            {
                var range = grid.LookupCache.TileRanges(layer)!.ById["class-backed-placement"];
                var clear = new NeoWritePlan(client);
                foreach (var cell in cells)
                    client.StageTileCell(clear, NeoValueOwnership.Save, range, cell, string.Empty);
                clear.Commit();
                Assert.IsFalse(grid.LookupCache.RangeCells(layer)!.Contains(cells[0]));
            });
            Assert.IsTrue(grid.LookupCache.RangeCells(layer)!.Contains(cells[0]));
            Assert.Less(repeated, single * 2);
            Assert.Less(refill, single * 2);

            Place();
            var wet = grid.LookupCache.TileRanges(layer)!.ById["class-backed-placement"];
            var offset = cells[0] - wet.Anchor.Cell;
            wet.State.SetStamp(offset.y * wet.Width + offset.x, 1);
            int events = 0;
            using (grid.OnChanged(_ => events++))
                Place();
            Assert.Zero(events);
            Assert.Greater(wet.StampAt(cells[0]), 1d);

            var alias = new VariablePointer { type = PointerKind.Variable, variableId = "held" };
            var newTileType = new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true };
            var held = new FunctionWithReturnType
            {
                compilerRevision = body.compilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = newTileType,
                instructions = new Instruction[]
                {
                    new VariableInstruction
                    {
                        type = InstructionKind.Variable,
                        variable = new Variable { id = "held", typeInfo = newTileType, pointer = create },
                    },
                    new FunctionCallInstruction
                    {
                        type = InstructionKind.FunctionCall,
                        call = new CallFunctionPointer
                        {
                            type = PointerKind.CallFunction,
                            callSiteId = "setHeld",
                            memberId = setId,
                            receiver = put.receiver,
                            args = new Pointer[] { put.args[0], alias },
                        },
                    },
                    new ReturnInstruction { type = InstructionKind.Return, pointer = alias },
                },
            };
            scope["cell"] = new NeoVector2Value { x = cells[0].x, y = cells[0].y };
            var returned = NeoScriptExecutor.Execute(client, held, scope, ctx).ReturnValue;
            var placed = NeoLayerLinkRuntime.View(returned, ctx);
            Assert.AreEqual(OtherTileClassId, placed.classId);
            Assert.AreEqual(NeoTileRange.CellId("background-link", cells[0]), placed.valueId);
            var placedRow = (ObjectMemberValue)client.ResolveValueRow(placed.valueId!)!;
            var actual = (Vector2MemberValue)client.ResolveClassChildRow(placedRow, "Cell")!;
            Assert.AreEqual(cells[0].x, actual.value!.x);
            Assert.AreEqual(cells[0].y, actual.value.y);

            // An observing hook still sees the constructed tile and its prior cell.
            var lifecycle = new RecordingTileSetLifecycle();
            grid.Lifecycle = lifecycle;
            scope["cells"] = new object[] { new NeoVector2Value { x = cells[0].x, y = cells[0].y } };
            NeoScriptExecutor.Execute(client, placement, scope, ctx);
            Assert.IsNotNull(lifecycle.ExistingInstance);
            Assert.AreEqual(OtherTileClassId, grid.ResolveTile(layer, cells[0])!.Tile.classId);

            // Outside a range, TrySet needs a new physical placement.
            grid.Lifecycle = null;
            var empty = new Vector2Int(101, 120);
            scope["cells"] = new object[] { new NeoVector2Value { x = empty.x, y = empty.y } };
            NeoScriptExecutor.Execute(client, placement, scope, ctx);
            Assert.AreEqual(OtherTileClassId, grid.ResolveTile(layer, empty)!.Tile.classId);
        }

        [Test]
        public void RangePointWriteRejectsAnIncompatibleClassWithoutPublishing()
        {
            var data = BuildGridGetterProjectData();
            ((ObjectMemberValue)data.values["class-backed-placement"]).tileSize = new[] { 8, 8 };
            data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var cell = new Vector2Int(5, 6);
            var changes = new List<Vector2Int>();
            using var sub = grid.OnChanged(args => changes.AddRange(args.TileLayers.Single().ChangedCells));
            Assert.IsFalse(grid.TrySet(BackgroundLayerClassId, cell, OtherTileClassId, new[] { OtherTileClassId }).Ok);
            Assert.IsEmpty(changes);
            Assert.AreEqual(TileClassId, grid.ResolveTile(BackgroundLayerClassId, cell)!.Tile.classId);
        }

        [Test]
        public void TileCellsSnapshotRangeTypesWithoutOpeningVirtualValues()
        {
            var data = BuildGridGetterProjectData();
            ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "background-link" };
            ((ObjectMemberValue)data.values["class-backed-placement"]).tileSize = new[] { 4, 3 };
            data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var allowed = new[] { TileClassId, OtherTileClassId };
            var layer = grid.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, allowed);
            var first = new Vector2Int(2, 3);
            var snapshot = layer.GetTileCells();
            Assert.AreEqual(12, snapshot.Count);
            for (int i = 0; i < snapshot.Count; i++)
            {
                var cell = first + new Vector2Int(i % 4, i / 4);
                Assert.AreEqual(cell, snapshot[i].Cell);
                Assert.IsTrue(snapshot[i].Is<TestTile>());
                Assert.IsTrue(layer.GetTileCell(cell)!.Value.Is<NeoGeneratedClassValue>());
                Assert.IsFalse(client.TryTileAddress(NeoTileRange.CellId("background-link", cell), out _));
            }
            Assert.IsNull(layer.GetTileCell(first + Vector2Int.left));
            Assert.IsTrue(grid.TryRemove(NeoTileRange.CellId("background-link", first)).Ok);
            Assert.IsNull(layer.GetTileCell(first));
            Assert.AreEqual(11, layer.GetTileCells().Count);
            Assert.IsTrue(grid.TrySet(BackgroundLayerClassId, first, OtherTileClassId, allowed).Ok);
            Assert.IsTrue(layer.GetTileCell(first)!.Value.Is<TestOtherTile>());
            Assert.IsTrue(layer.GetTileCells()[0].Is<TestOtherTile>());
            Assert.IsTrue(snapshot[0].Is<TestTile>());
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void TileCellsMatchValueWinnersAcrossLinks(bool groundRange, bool carriedRange)
        {
            var data = OverlappingTerrain(2, carriedRange ? 2 : 0);
            if (!groundRange)
                ((ObjectMemberValue)data.values["class-backed-placement"]).tileSize = null;
            ((Vector2MemberValue)data.values["class-backed-placement-cell"]).value = new NeoVector2Value { x = 14, y = 21 };
            ((ObjectMemberValue)data.values["part-tile"]).classId = OtherTileClassId;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var layer = grid.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId, OtherTileClassId });
            var cells = layer.GetTileCells();
            Assert.AreEqual(groundRange ? 4 : 1, cells.Count);
            Assert.AreEqual(new Vector2Int(14, 21), cells[0].Cell);
            Assert.IsTrue(cells[0].Is<TestOtherTile>());
            var tiles = layer.GetTiles();
            Assert.AreEqual(tiles.Count, cells.Count);
            for (int i = 0; i < cells.Count; i++)
            {
                Assert.AreEqual(tiles[i] is TestOtherTile, cells[i].Is<TestOtherTile>());
                Assert.AreEqual(layer.GetTile(cells[i].Cell) is TestOtherTile, layer.GetTileCell(cells[i].Cell)!.Value.Is<TestOtherTile>());
            }
        }

        [Test]
        public void RangeCellsKeepIdentityAcrossRemovalReplacementAndSave()
        {
            var data = BuildGridGetterProjectData();
            data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            var row = (ObjectMemberValue)data.values["class-backed-placement"];
            row.tileSize = new[] { 20, 20 };
            ((Vector2MemberValue)data.values["class-backed-placement-cell"]).value = new NeoVector2Value { x = -10, y = -10 };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            NeoTileGridPrimitive Grid(NeoClient c) => NeoTileGridPrimitive.ResolveForSave(c, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var grid = Grid(client);
            var layer = BackgroundLayerClassId;
            var cell = new Vector2Int(-1, 2);
            var id = NeoClient.VirtualValueId("background-link", "cell:-1:2");
            var allowed = new[] { TileClassId, OtherTileClassId };
            Assert.AreEqual(id, grid.ResolveTile(layer, cell, TileClassId)!.InstanceId.Value);
            var tile = (ObjectMemberValue)client.ResolveValueRow(id)!;
            Assert.IsFalse(tile.HasMaterializedMap);
            Assert.IsTrue(tile.HasField("Cell"));
            var copy = tile.WithContainer("other");
            var vector = (Vector2MemberValue)client.ResolveClassChildRow(copy, "Cell")!;
            Assert.AreSame(vector, client.ResolveClassChildRow(tile, "Cell"));
            Assert.AreEqual(NeoClient.VirtualValueId(id, "Cell"), vector.id);
            Assert.AreEqual(-1, vector.value!.x);
            Assert.AreEqual(2, vector.value.y);
            Assert.IsTrue(grid.TryRemove(id).Ok);
            Assert.IsNull(grid.ResolveTile(layer, cell, TileClassId));
            Assert.IsNotNull(grid.ResolveTile(layer, cell + Vector2Int.right, TileClassId));
            Assert.IsTrue(grid.TrySet(layer, cell, OtherTileClassId, allowed).Ok);
            Assert.AreEqual(id, grid.ResolveTile(layer, cell, TileClassId)!.InstanceId.Value);
            Assert.AreEqual(OtherTileClassId, grid.ResolveTile(layer, cell, TileClassId)!.Tile.classId);
            var save = client.SerializeSaveData();
            Assert.IsFalse(save.Contains(id));
            using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: save);
            var restored = Grid(loaded);
            Assert.AreEqual(OtherTileClassId, restored.LookupCache.TileInstanceRecord(layer, id)!.AssetClassId);
            Assert.IsTrue(restored.TryConvertClass(id, TileClassId, allowed).Ok);
            Assert.AreEqual(TileClassId, restored.ResolveTile(layer, cell, TileClassId)!.Tile.classId);
            Assert.IsNull(restored.ResolveTile(layer, new Vector2Int(10, 9), TileClassId));
        }

        [TestCase(1)]
        [TestCase(7)]
        [TestCase(256)]
        [TestCase(65536)]
        public void MixedTileBlockRoundTripsPaletteIndices(int max)
        {
            var pixels = Enumerable.Range(0, 256).Select(i => i == 255 ? max : (i * 71) % (max + 1)).ToArray();
            var block = new NeoTileState.Block { pixels = pixels };
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(block);
            var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<NeoTileState.Block>(json);
            CollectionAssert.AreEqual(pixels, copy.pixels);
            if (max == 1)
                Assert.Less(json.Length, 100);
        }

        [Test]
        public void TileBlockRejectsUnknownFields()
        {
            Assert.Throws<Newtonsoft.Json.JsonSerializationException>(() =>
                Newtonsoft.Json.JsonConvert.DeserializeObject<NeoTileState.Block>(@"{""color"":0,""unexpected"":1}"));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void RangeBatchUpdatesOnlyTheConvertedSprites(bool includeSingle, bool smart)
        {
            var data = BuildGridGetterProjectData();
            ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "background-link" };
            data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            ((ObjectMemberValue)data.values["class-backed-placement"]).tileSize = new[] { 4, 3 };
            if (includeSingle)
            {
                data.values["solo"] = new ObjectMemberValue { id = "solo", classId = TileClassId, containerId = "background-link-tiles", value = new Dictionary<string, string> { { "Cell", "solo-cell" } } };
                data.values["solo-cell"] = new Vector2MemberValue { id = "solo-cell", value = new NeoVector2Value { x = 9, y = 9 } };
                ((ArrayMemberValue)data.values["background-link-tiles"]).value = new[] { "class-backed-placement", "solo" };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var dry = CreateTestSprite("dry");
            var wet = CreateTestSprite("wet");
            var connected = CreateTestSprite("connected");
            var go = new GameObject("Range renderer");
            try
            {
                var factories = BuildClassBackedReadOnlyFactories();
                factories[TileClassId] = (c, n) => new TestTile(c, n) { Sprite = dry, SmartTile = smart ? SmartTileWithSelfNeighbor(connected, NeoSmartTileOptionIds.ConditionThis) : null };
                factories[OtherTileClassId] = (c, n) => new TestTile(c, n) { Sprite = wet };
                var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, BuildClassBackedWritableFactories());
                var layer = grid.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
                go.AddComponent<NeoTileGridRenderer>().Render(new TestTileGridContent(grid, new[] { layer }));
                var map = go.GetComponentInChildren<UnityEngine.Tilemaps.Tilemap>();
                void Check(Sprite expected)
                {
                    if (includeSingle)
                        Assert.AreSame(expected, map.GetSprite(new Vector3Int(9, 9, 0)));
                    for (int x = 1; x <= 6; x++)
                        for (int y = 2; y <= 6; y++)
                        {
                            var sprite = smart && expected == dry && x < 5 ? connected : expected;
                            Assert.AreSame(x >= 2 && x < 6 && y >= 3 && y < 6 ? sprite : null, map.GetSprite(new Vector3Int(x, y, 0)));
                        }
                }
                Check(dry);
                if (smart)
                {
                    var mask = Enumerable.Range(0, 9).Select(i => new Vector2Int(3 + i % 3, 3 + i / 3)).ToArray();
                    Assert.AreEqual(9, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), TileClassId, OtherTileClassId, BackgroundLayerClassId, grid, offsets: mask));
                    Assert.AreSame(dry, map.GetSprite(new Vector3Int(2, 3, 0)));
                    Assert.AreEqual(9, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), OtherTileClassId, TileClassId, BackgroundLayerClassId, grid, whole: true));
                    Check(dry);
                }
                Assert.AreEqual(includeSingle ? 13 : 12, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), TileClassId, OtherTileClassId, BackgroundLayerClassId, grid, whole: true));
                Check(wet);
                Assert.AreEqual(includeSingle ? 13 : 12, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), OtherTileClassId, TileClassId, BackgroundLayerClassId, grid, whole: true));
                Check(dry);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(dry);
                DestroyTestSprite(wet);
                DestroyTestSprite(connected);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SingletonRangeEditsSurviveMergeAndReload(bool partitioned)
        {
            const string list = "background-link-tiles";
            const string anchor = "class-backed-placement";
            const string retired = "retired";
            ProjectData Terrain()
            {
                var data = BuildGridGetterProjectData();
                ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "background-link" };
                data.classes[OtherTileClassId].extendsClassId = TileClassId;
                data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
                data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
                return data;
            }
            var before = Terrain();
            ((ObjectMemberValue)before.values[anchor]).tileSize = new[] { 1, 1 };
            ((ArrayMemberValue)before.values[list]).value = new[] { anchor, retired };
            before.values[retired] = new ObjectMemberValue
            {
                id = retired,
                tileSize = new[] { 1, 1 },
                classId = TileClassId,
                containerId = list,
                value = new() { ["Cell"] = "retired-cell" },
            };
            before.values["retired-cell"] = new Vector2MemberValue { id = "retired-cell", value = new NeoVector2Value { x = 4, y = 4 } };
            var partition = NeoClient.MakeWorldPartitionKey("town-grid");
            void Partition(ProjectData project)
            {
                if (!partitioned)
                    return;
                var rows = new Dictionary<string, MemberValue>();
                foreach (var id in new[] { list, anchor, "class-backed-placement-cell", retired, "retired-cell" })
                    if (project.values.Remove(id, out var row))
                    {
                        row.mapKey = partition;
                        rows[id] = row;
                    }
                project.valuePartitions = NeoTestExport.Partitions(new Dictionary<string, JToken> { [partition] = JObject.FromObject(rows) });
            }
            Partition(before);
            string save;
            using (var original = NeoTestSaveStack.ClientFromSchema(before))
            {
                if (partitioned)
                    original.LoadValuePartition(partition);
                var grid = NeoTileGridPrimitive.ResolveForSave(original, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
                var tile = grid.ResolveTile(BackgroundLayerClassId, new Vector2Int(2, 3), TileClassId)!;
                Assert.IsTrue(grid.TryConvertClass(tile.InstanceId, OtherTileClassId, new[] { TileClassId, OtherTileClassId }).Ok);
                var other = grid.ResolveTile(BackgroundLayerClassId, new Vector2Int(4, 4), TileClassId)!;
                Assert.IsTrue(grid.TryRemove(other.InstanceId).Ok);
                save = original.SerializeSaveData();
            }
            var after = Terrain();
            // Move the anchor as well as merging the rectangles. The saved
            // conversion belongs at the original local cell, inside the new range.
            ((Vector2MemberValue)after.values[anchor + "-cell"]).value!.x = 1;
            ((ObjectMemberValue)after.values[anchor]).tileSize = new[] { 4, 2 };
            Partition(after);
            void Check(NeoClient client)
            {
                if (partitioned)
                    client.LoadValuePartition(partition);
                var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
                for (int x = 1; x <= 4; x++)
                    for (int y = 3; y <= 4; y++)
                    {
                        var expected = (x, y) switch
                        {
                            (2, 3) => OtherTileClassId,
                            (4, 4) => null,
                            _ => TileClassId,
                        };
                        Assert.AreEqual(expected,
                            grid.ResolveTile(BackgroundLayerClassId, new Vector2Int(x, y), TileClassId)?.Tile.classId, $"Cell {x}, {y}");
                    }
                Assert.IsFalse(client.saveValues.ContainsKey(retired));
            }
            using var loaded = NeoTestSaveStack.ClientFromSchema(after, loadedSaveContent: save);
            Check(loaded);
            using var reloaded = NeoTestSaveStack.ClientFromSchema(after, loadedSaveContent: loaded.SerializeSaveData());
            Check(reloaded);
        }

        private static ProjectData StandaloneTileData()
        {
            var data = BuildGridGetterProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            ((ListMember)data.members["tile-layer-link-tiles-member"]).ListKind = NeoListKind.Unordered;
            // Exports encode membership on the tile alone.
            ((ArrayMemberValue)data.values["background-link-tiles"]).value = Array.Empty<string>();
            return data;
        }

        private static TestTileLayerLink WritableStandaloneLink(NeoClient client, string id) =>
            new(client, (NeoMemberClass)NeoMember.CreateWritable(client,
                new ClassMember { id = "link", kind = MemberKind.Class, DeclaredClassId = TileLayerLinkClassId },
                id, NeoValueOwnership.Save), false);

        [Test]
        public void StandaloneConversionRetainsAuthoredOwner()
        {
            const string id = "class-backed-placement";
            var data = StandaloneTileData();
            ((ObjectMemberValue)data.values[id]).classId = OtherTileClassId;
            using var original = NeoTestSaveStack.ClientFromSchema(data);
            var notifications = new List<string>();
            original.OnWritableValueChanged += (_, changed) => notifications.Add(changed);
            original.ConvertTile(NeoValueOwnership.Save, id, TileClassId);
            CollectionAssert.Contains(notifications, id);
            CollectionAssert.DoesNotContain(notifications, "background-link-tiles");
            using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: original.SerializeSaveData());
            Assert.IsTrue(loaded.TryFindOwnedParent(NeoValueOwnership.Save, id, out var owner));
            Assert.AreEqual("background-link-tiles", owner);
            Assert.IsTrue(loaded.TryInferMemberForValueId(id, out var member));
            Assert.IsInstanceOf<ClassMember>(member);
            Assert.IsTrue(loaded.TryGetGridQueryParent(id, out var parent, out bool stamped));
            Assert.IsTrue(stamped);
            Assert.AreEqual(owner, parent);
            var tile = new TestTile(loaded, WritableTile(loaded, id), false);
            var other = WritableStandaloneLink(loaded, "blocked-path-link");
            var error = Assert.Throws<InvalidOperationException>(() => other.TrySet(new Vector2Int(12, 14), tile));
            StringAssert.Contains("already owned", error!.Message);
        }

        [Test]
        public void DetachedAuthoredEntryStaysRemovedAcrossDeferredCall()
        {
            const string id = "class-backed-placement";
            const string listId = "background-link-tiles";
            var data = StandaloneTileData();
            // The collector only follows placements reachable from a storage root.
            data.members["root-save"] = RootMember("root-save", "background-link", TileLayerLinkClassId);
            var pause = new FunctionMember
            {
                id = "pause",
                name = "Pause",
                kind = MemberKind.Function,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                returnTypeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                Dispatch = NeoFunctionDispatchKind.Asynchronous,
            };
            data.members[pause.id] = pause;
            data.classes[TileLayerLinkClassId].schema[pause.name] = pause.id;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var link = WritableStandaloneLink(client, "background-link");
            var list = link.WritableBackingNode.Get<NeoMemberListWritable>("Tiles");
            var context = client.CreateGetterContext(NeoValueOwnership.Save);
            NeoValueNode? held = null;
            var receiver = NSGetterEvaluator.ReadReference(id, false, ref held, context);
            NeoDeferredFunction<int>? pending = null;
            client.RegisterDeferredNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
            {
                [pause.id] = (_, _, _, _, handle) =>
                {
                    var plan = new NeoWritePlan(client);
                    list.PrepareRemoveUnorderedEntry(plan, id);
                    plan.Commit();
                    Assert.IsNotNull(context.allocationTracker.DetachedStore(id));
                    string clone = client.CloneValueReference("background-link", NeoValueOwnership.Save);
                    var clonedLink = (ObjectMemberValue)client.sessionValues[clone];
                    CollectionAssert.IsEmpty(client.GetUnorderedListEntryIds(clonedLink.value!["Tiles"]));
                    pending = NeoDeferredFunction<int>.From(handle);
                }
            });
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = pause.id,
                callSiteId = "hold-tile",
                receiver = CallReceiver.Instance(new VariablePointer { type = PointerKind.Variable, variableId = "link" }),
                args = Array.Empty<Pointer>(),
            };
            var body = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = pause.returnTypeInfo,
                instructions = new Instruction[] { new ReturnInstruction { type = InstructionKind.Return, pointer = call } },
            };
            var scope = new Dictionary<string, object?> { ["link"] = NSGetterEvaluator.UnwrapRow(data.values["background-link"], context, NeoValueOwnership.Save) };
            var result = NeoScriptExecutor.Execute(client, body, scope, context, NeoScriptExecutionOptions.ForDialogue(client, null));
            Assert.IsTrue(result.IsPaused);
            CollectionAssert.IsEmpty(client.GetUnorderedListEntryIds(listId));
            string pausedSave = client.SerializeSaveData();
            bool completed = false;
            result.WhenDeferredSettled(done => completed = done.Returned, error => throw error);
            pending!.Complete(1);
            GC.KeepAlive(receiver);
            Assert.IsTrue(completed);
            Assert.IsTrue(client.saveValues[id].IsRemoved);
            CollectionAssert.IsEmpty(client.GetUnorderedListEntryIds(listId));
            using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: client.SerializeSaveData());
            Assert.IsTrue(loaded.saveValues[id].IsRemoved);
            CollectionAssert.IsEmpty(loaded.GetUnorderedListEntryIds(listId));

            using var paused = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: pausedSave);
            CollectionAssert.IsEmpty(paused.GetUnorderedListEntryIds(listId));
            paused.RunGarbageCollector();
            CollectionAssert.IsEmpty(paused.GetUnorderedListEntryIds(listId));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StandaloneTileMoveAndEditSurviveReload(bool remove)
        {
            const string id = "class-backed-placement";
            var data = StandaloneTileData();
            using var original = NeoTestSaveStack.ClientFromSchema(data);
            NeoGeneratedTypesSupport.SetPlacementVector2Int(WritableTile(original, id), "Cell", new NeoReadOnlyVector2Int(7, 8));
            if (remove)
                original.WriteRemovalTombstone(NeoValueOwnership.Save, id);
            else
                original.ConvertTile(NeoValueOwnership.Save, id, OtherTileClassId);

            using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: original.SerializeSaveData());
            var grid = NeoTileGridPrimitive.ResolveForSave(loaded, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            Assert.IsNull(grid.ResolveTile(BackgroundLayerClassId, new Vector2Int(2, 3), TileClassId));
            var moved = grid.ResolveTile(BackgroundLayerClassId, new Vector2Int(7, 8), TileClassId);
            Assert.AreEqual(remove ? null : OtherTileClassId, moved?.Tile.classId);
            Assert.AreEqual(remove ? null : id, moved?.InstanceId.Value);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StandaloneConversionCannotPlaceADeletedTile(bool move)
        {
            const string id = "class-backed-placement";
            var before = StandaloneTileData();
            using var original = NeoTestSaveStack.ClientFromSchema(before);
            original.ConvertTile(NeoValueOwnership.Save, id, OtherTileClassId);
            Assert.IsNull(original.saveValues[id].containerId, "A class override must inherit the authored placement.");
            if (move)
                NeoGeneratedTypesSupport.SetPlacementVector2Int(WritableTile(original, id), "Cell", new NeoReadOnlyVector2Int(4, 3));

            var after = StandaloneTileData();
            after.values.Remove(id);
            after.values.Remove(id + "-cell");
            using var loaded = NeoTestSaveStack.ClientFromSchema(after, loadedSaveContent: original.SerializeSaveData());
            var grid = NeoTileGridPrimitive.ResolveForSave(loaded, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var cell = new Vector2Int(4, 3);
            Assert.IsNull(grid.ResolveTile(BackgroundLayerClassId, cell, TileClassId));
            var result = grid.TrySet(BackgroundLayerClassId, cell, TileClassId, new[] { TileClassId });
            Assert.IsTrue(result.Ok, result.Message);
            CollectionAssert.DoesNotContain(loaded.GetUnorderedListEntryIds("background-link-tiles"), id);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SavedConversionFallsAwayWhenAuthoredTileOrLinkIsDeleted(bool deleteLink)
        {
            const string id = "class-backed-placement";
            var before = BuildGridGetterProjectData();
            before.classes[OtherTileClassId].extendsClassId = TileClassId;
            ((ObjectMemberValue)before.values[id]).tileSize = new[] { 1, 1 };
            using var original = NeoTestSaveStack.ClientFromSchema(before);
            var grid = NeoTileGridPrimitive.ResolveForSave(original, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var tile = grid.ResolveTile(BackgroundLayerClassId, new Vector2Int(2, 3), TileClassId)!;
            original.ConvertTile(NeoValueOwnership.Save, tile.InstanceId.Value, OtherTileClassId);
            var save = original.SerializeSaveData();
            var after = BuildGridGetterProjectData();
            after.values.Remove(id);
            after.values.Remove(id + "-cell");
            ((ArrayMemberValue)after.values["background-link-tiles"]).value = Array.Empty<string>();
            if (deleteLink)
            {
                after.values.Remove("background-link");
                after.values.Remove("background-link-tiles");
                ((ArrayMemberValue)after.values["town-grid-children"]).value = Array.Empty<string>();
            }
            using var loaded = NeoTestSaveStack.ClientFromSchema(after, loadedSaveContent: save);
            Assert.IsFalse(loaded.saveValues.ContainsKey(id));
        }

        [Test]
        public void PlayerPlacementSurvivesBesideAuthoredRectangle()
        {
            var data = BuildGridGetterProjectData();
            ((ObjectMemberValue)data.values["class-backed-placement"]).tileSize = new[] { 4, 4 };
            using var original = NeoTestSaveStack.ClientFromSchema(data);
            NeoTileGridPrimitive Grid(NeoClient c) => NeoTileGridPrimitive.ResolveForSave(c, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var cell = new Vector2Int(25, 26);
            Assert.IsTrue(Grid(original).TrySet(BackgroundLayerClassId, cell, TileClassId, new[] { TileClassId }).Ok);
            using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: original.SerializeSaveData());
            Assert.NotNull(Grid(loaded).ResolveTile(BackgroundLayerClassId, cell, TileClassId));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void RangeSaveFollowsLocalCellsAfterSplitAndIgnoresSessionWrites(bool immutableLink)
        {
            var data = BuildGridGetterProjectData();
            ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "background-link" };
            data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            var row = (ObjectMemberValue)data.values["class-backed-placement"];
            row.tileSize = new[] { 4, 1 };
            if (immutableLink)
                data.classes[TileLayerLinkClassId].allowedStorage = NeoMemberStorage.Immutable;
            data.members["tile-layer-link-tiles-member"].DeclaredStorage = null;
            ((Vector2MemberValue)data.values["class-backed-placement-cell"]).value = new NeoVector2Value { x = 0, y = 0 };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            NeoTileGridPrimitive Grid(NeoClient c) => NeoTileGridPrimitive.ResolveForSave(c, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var grid = Grid(client);
            NeoTileProjection At(NeoTileGridPrimitive g, int x) => g.ResolveTile(BackgroundLayerClassId, new Vector2Int(x, 0), TileClassId)!;
            var first = At(grid, 0).InstanceId;
            var last = At(grid, 3).InstanceId;
            client.ConvertTile(NeoValueOwnership.Session, first.Value, OtherTileClassId);
            client.ConvertTile(NeoValueOwnership.Save, last.Value, OtherTileClassId);
            Assert.AreEqual(OtherTileClassId, At(grid, 0).Tile.classId);
            Assert.AreEqual(OtherTileClassId, At(grid, 3).Tile.classId);
            var save = client.SerializeSaveData();
            var session = NeoTileGridPrimitive.ResolveForSession(client, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            Assert.IsTrue(session.TryReset(first).Ok);
            Assert.AreEqual(TileClassId, At(grid, 0).Tile.classId);
            Assert.AreEqual(OtherTileClassId, At(grid, 3).Tile.classId);
            var temp = new Vector2Int(22, 0);
            var temporary = session.TrySet(BackgroundLayerClassId, temp, TileClassId, new[] { TileClassId });
            Assert.IsTrue(temporary.Ok, temporary.Message);
            var tempId = At(grid, 22).InstanceId;
            const string missing = "tile-grid-placement-row-missing";
            Assert.AreEqual(missing, grid.TrySet(BackgroundLayerClassId, temp, OtherTileClassId, new[] { OtherTileClassId }).ErrorCode);
            Assert.AreEqual(missing, grid.TryConvertClass(tempId, OtherTileClassId, new[] { OtherTileClassId }).ErrorCode);
            Assert.AreEqual(missing, grid.TryRemove(tempId).ErrorCode);
            var linkNode = (NeoMemberClass)NeoMember.CreateWritable(client,
                new ClassMember { id = "test-tile-link-member", kind = MemberKind.Class, DeclaredClassId = TileLayerLinkClassId },
                "background-link", NeoValueOwnership.Save);
            var link = new TestTileLayerLink(client, linkNode, false);
            var tileNode = NeoGeneratedTypesSupport.CreateWritableClassValue(client, TileClassId, Array.Empty<NeoGeneratedConstructorValue>());
            Assert.AreEqual(missing, client.TryPlaceLayerEntry(link, temp, new TestTile(client, tileNode, false), true, NeoValueOwnership.Save).ErrorCode);
            // Point edits can create explicit overlays. A sweep must skip immutable sources.
            Assert.AreEqual(immutableLink ? 0 : 3, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), TileClassId, OtherTileClassId, BackgroundLayerClassId, grid, whole: true));
            Assert.AreEqual(TileClassId, At(grid, 22).Tile.classId);
            Assert.AreEqual(0, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), TileClassId, OtherTileClassId, BackgroundLayerClassId, grid, center: temp, offsets: new[] { Vector2Int.zero }));
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(grid,
                new[] { grid.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId }) },
                Array.Empty<IReadOnlyNeoObjectLayerRuntime>()));
            var query = new NeoLayerQuery(client, new NeoWorldLayerRuntime.LayerView(grid, BackgroundLayerClassId), true, false, null);
            query.Clear();
            var cleared = client.SerializeSaveData();
            row.tileSize = new[] { 2, 1 };
            data.values["split"] = new ObjectMemberValue { id = "split", classId = row.classId, containerId = row.containerId, mapKey = row.mapKey, tileSize = new[] { 2, 1 }, value = new() { { "Cell", "split-cell" } } };
            data.values["split-cell"] = new Vector2MemberValue { id = "split-cell", mapKey = row.mapKey, value = new NeoVector2Value { x = 2, y = 0 } };
            using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: save);
            using var empty = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: cleared);
            Assert.IsNull(Grid(empty).ResolveTile(BackgroundLayerClassId, new Vector2Int(3, 0), TileClassId));
            var restored = Grid(loaded);
            Assert.AreEqual(TileClassId, At(restored, 0).Tile.classId);
            Assert.AreEqual(TileClassId, At(restored, 2).Tile.classId);
            Assert.AreEqual(OtherTileClassId, At(restored, 3).Tile.classId);
            Assert.AreEqual(last, At(restored, 3).InstanceId);
            Assert.IsTrue(restored.TryReset(last).Ok);
            Assert.AreEqual(TileClassId, At(restored, 3).Tile.classId);
            var newCell = new Vector2Int(12, 0);
            Assert.IsTrue(restored.TrySet(BackgroundLayerClassId, newCell, TileClassId, new[] { TileClassId }).Ok);
            Assert.IsTrue(restored.TryReset(At(restored, 12).InstanceId).Ok);
            Assert.IsNull(restored.ResolveTile(BackgroundLayerClassId, newCell, TileClassId));
        }

        [Test]
        public void RemovingANewTileClearsTheLookupAndLiveTilemap()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var sprite = CreateTestSprite("removed-tile");
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(sprite), BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });
            var go = new GameObject("Tile removal");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(new TestTileGridContent(primitive, new[] { new TestGeneratedTileLayerRuntime(primitive) }));
                var cell = new Vector2Int(40, 40);
                Assert.IsTrue(primitive.TrySet(BackgroundLayerClassId, cell, TileClassId, new[] { TileClassId }).Ok);
                var tile = primitive.ResolveTile(BackgroundLayerClassId, cell, TileClassId);
                Assert.IsNotNull(tile);
                var map = go.GetComponentInChildren<Tilemap>();
                Assert.IsTrue(map.HasTile(new Vector3Int(40, 40, 0)));
                Assert.IsTrue(primitive.TryRemove(tile!.InstanceId).Ok);
                Assert.IsNull(primitive.ResolveTile(BackgroundLayerClassId, cell, TileClassId));
                Assert.IsFalse(map.HasTile(new Vector3Int(40, 40, 0)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite.texture);
                UnityEngine.Object.DestroyImmediate(sprite);
            }
        }

        [TestCase(0)]
        [TestCase(1000)]
        public void RuntimeMovement_PatchesOnlyMovedObjectAndItsProjectedTiles(int unrelatedTiles)
        {
            var data = BuildClassBackedTileGridProjectData();
            for (int i = 0; i < unrelatedTiles; i++)
            {
                string id = $"unrelated-{i}";
                data.values[id] = new ObjectMemberValue
                {
                    id = id,
                    classId = TileClassId,
                    containerId = "background-link-tiles",
                    value = new Dictionary<string, string> { ["Cell"] = id + "-cell" }
                };
                data.values[id + "-cell"] = new Vector2MemberValue
                {
                    id = id + "-cell",
                    value = new NeoVector2Value { x = i + 100, y = 100 }
                };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var shop = WritableObject(client, "shop-1");
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var notifications = new List<NeoTileGridChangedArgs>();
            var positionNode = new NeoMemberVector3(client, "object-position-member", "shop-1-position", NeoValueOwnership.Save);
            using var subscription = primitive.OnChanged(change =>
            {
                Assert.AreEqual(((Vector3MemberValue)client.saveValues["shop-1-position"]).value!.x,
                    positionNode.value!.value!.x, "Grid observers must see refreshed member nodes.");
                notifications.Add(change);
            });
            // Materialize the writable leaf and warm immutable schema indexes.
            Move(10, 20);
            notifications.Clear();
            var objects = primitive.LookupCache.ObjectRecords(ObjectsLayerClassId);
            var tiles = primitive.LookupCache.TileRecords(BackgroundLayerClassId);
            client.OnWritableValuesPublished += (_, _) => Assert.Fail("A placement write stores in place; it commits no plan.");
            var reads = new HashSet<string>();
            using (client.CaptureValueReads(reads))
                Move(10.1f, 20);
            Assert.IsEmpty(notifications, "Subcell movement must not invalidate grid queries.");
            using (client.CaptureValueReads(reads))
                Move(11, 20);
            Assert.IsFalse(reads.Contains("class-backed-placement"));
            Assert.IsFalse(reads.Any(id => id.StartsWith("unrelated-")));
            Assert.AreSame(objects, primitive.LookupCache.ObjectRecords(ObjectsLayerClassId));
            Assert.AreSame(tiles, primitive.LookupCache.TileRecords(BackgroundLayerClassId));
            Assert.AreEqual(new Vector2Int(11, 20), primitive.LookupCache.ObjectRecord(ObjectsLayerClassId, "shop-1")!.Value.Cell);
            Assert.IsEmpty(primitive.LookupCache.ObjectCandidatesAt(ObjectsLayerClassId, new Vector2Int(10, 20)));
            Assert.AreEqual("shop-1", primitive.LookupCache.ObjectCandidatesAt(ObjectsLayerClassId, new Vector2Int(11, 20))[0].InstanceId);
            Assert.IsEmpty(primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, new Vector2Int(9, 22)));
            Assert.AreEqual("floor-local", primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, new Vector2Int(10, 22))[0].PlacementValueId);
            Assert.AreEqual(1, notifications.Count);
            Assert.IsTrue(notifications[0].ObjectLayers[0].PositionsOnly);
            CollectionAssert.AreEquivalent(new[] { new Vector2Int(10, 20), new Vector2Int(11, 20) },
                notifications[0].ObjectLayers[0].ChangedCells);
            // Sorted enumeration must also reflect a removed bucket and a newly inserted one.
            Assert.IsTrue(primitive.LookupCache.TileCandidatesInCellOrder(BackgroundLayerClassId)
                .Any(bucket => bucket[0].Cell == new Vector2Int(10, 22)));

            void Move(float x, float y) => NeoGeneratedTypesSupport.SetPlacementVector3(shop, "Position", new NeoReadOnlyVector3(x, y, 0));
        }

        private static NeoMemberClassWritable WritableObject(NeoClient client, string id) => new(client,
            new ClassMember { id = "placement-test-member", name = "Object", kind = MemberKind.Class, DeclaredClassId = ObjectClassId }, id, NeoValueOwnership.Save);

        private static NeoMemberClassWritable WritableTile(NeoClient client, string id) => new(client,
            new ClassMember { id = "placement-test-tile-member", name = "Tile", kind = MemberKind.Class, DeclaredClassId = TileClassId }, id, NeoValueOwnership.Save);

        /// <summary>
        /// A clip animating an object's Position applies its frames through
        /// the compiled write, which must route the leaf through the placement
        /// API. Writing it as a plain scalar stores the row and leaves the
        /// lookup-cache indexes, the grid notification and the getter memo
        /// describing the object's old cell.
        /// </summary>
        [Test]
        public void AnimatedPositionWrite_MovesTheIndexedObjectAndRaisesAPositionsOnlyChange()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var shop = WritableObject(client, "shop-1");
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var notifications = new List<NeoTileGridChangedArgs>();
            using var subscription = primitive.OnChanged(notifications.Add);
            // Materialize the writable leaf and warm the immutable schema
            // indexes, exactly as the first frame of a clip does.
            AnimateTo(10, 20);
            notifications.Clear();
            Assert.AreEqual(new Vector2Int(10, 20), primitive.LookupCache.ObjectRecord(ObjectsLayerClassId, "shop-1")!.Value.Cell);
            client.OnWritableValuesPublished += (_, _) => Assert.Fail("An animated placement write stores in place; it commits no plan.");

            AnimateTo(12, 20);

            Assert.AreEqual(new Vector2Int(12, 20), primitive.LookupCache.ObjectRecord(ObjectsLayerClassId, "shop-1")!.Value.Cell);
            Assert.AreEqual("shop-1", primitive.LookupCache.ObjectCandidatesAt(ObjectsLayerClassId, new Vector2Int(12, 20))[0].InstanceId);
            Assert.IsEmpty(primitive.LookupCache.ObjectCandidatesAt(ObjectsLayerClassId, new Vector2Int(10, 20)));
            Assert.AreEqual("floor-local", primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, new Vector2Int(11, 22))[0].PlacementValueId);
            Assert.AreEqual(1, notifications.Count);
            Assert.IsTrue(notifications[0].ObjectLayers[0].PositionsOnly);

            // The entry point NeoAnimationCompiledWrite.Apply uses for every
            // animated leaf, whole or composed from fields.
            void AnimateTo(float x, float y) => NeoAnimationCompiler.WriteMember(client, shop, "Position",
                NeoAnimationCompiler.Payload(new Vector3MemberValue { value = new NeoVector3Value { x = x, y = y } }));
        }

        [Test]
        public void RuntimeMovement_RejectsCollisionAndNonfinitePositionWithoutPublishing()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.values["other-shop"] = new ObjectMemberValue
            {
                id = "other-shop",
                classId = ObjectClassId,
                containerId = "objects-link-objects",
                value = new Dictionary<string, string> { ["Position"] = "other-position" }
            };
            data.values["other-position"] = new Vector3MemberValue
            {
                id = "other-position",
                value = new NeoVector3Value { x = 12, y = 20 }
            };
            SetPlacementTiles(data, "other-shop", Vector2Int.zero);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var shop = WritableObject(client, "shop-1");
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            int notifications = 0;
            using var subscription = primitive.OnChanged(_ => notifications++);
            NeoGeneratedTypesSupport.SetPlacementVector3(shop, "Position", new NeoReadOnlyVector3(10, 20, 0));
            notifications = 0;
            var records = primitive.LookupCache.ObjectRecords(ObjectsLayerClassId);
            long revision = client.WriteRevision;
            foreach (float x in new[] { 12f, float.NaN, float.PositiveInfinity })
            {
                Assert.Throws<NeoPlacementValidationException>(() =>
                    NeoGeneratedTypesSupport.SetPlacementVector3(shop, "Position", new NeoReadOnlyVector3(x, 20, 0)));
                Assert.AreEqual(revision, client.WriteRevision, "A rejected move publishes no write.");
                Assert.AreEqual(10, ((Vector3MemberValue)client.saveValues["shop-1-position"]).value!.x);
                Assert.AreSame(records, primitive.LookupCache.ObjectRecords(ObjectsLayerClassId));
                Assert.AreEqual(new Vector2Int(10, 20), primitive.LookupCache.ObjectRecord(ObjectsLayerClassId, "shop-1")!.Value.Cell);
                Assert.AreEqual(0, notifications);
            }
        }

        [Test]
        public void RuntimeMovement_ObjectsWithoutPlacementTilesShareCells()
        {
            var data = BuildClassBackedTileGridProjectData();
            SetPlacementTiles(data, "shop-1");
            data.values["other-shop"] = new ObjectMemberValue
            {
                id = "other-shop",
                classId = ObjectClassId,
                containerId = "objects-link-objects",
                value = new Dictionary<string, string> { ["Position"] = "other-position" }
            };
            data.values["other-position"] = new Vector3MemberValue
            {
                id = "other-position",
                value = new NeoVector3Value { x = 12, y = 20 }
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var shop = WritableObject(client, "shop-1");
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");

            NeoGeneratedTypesSupport.SetPlacementVector3(shop, "Position", new NeoReadOnlyVector3(12, 20, 0));
            client.SetWritableValue(NeoValueOwnership.Save, new Vector3MemberValue
            {
                id = "other-position",
                value = new NeoVector3Value { x = 12, y = 20 }
            });

            Assert.AreEqual(new Vector2Int(12, 20), primitive.LookupCache.ObjectRecord(ObjectsLayerClassId, "shop-1")!.Value.Cell);
            Assert.AreEqual(new Vector2Int(12, 20), primitive.LookupCache.ObjectRecord(ObjectsLayerClassId, "other-shop")!.Value.Cell);
            Assert.IsEmpty(primitive.LookupCache.ObjectCandidatesAt(ObjectsLayerClassId, new Vector2Int(12, 20)),
                "objects without placement tiles reserve no cells");
        }

        // Raw row writes take the plan, which rebuilds the affected layers.
        // Two positions written in one plan swap atomically.
        [Test]
        public void RuntimeMovement_PlanSwapsObjectsAtomically_AndRejectsOverlappingDestinations()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.values["other-shop"] = new ObjectMemberValue
            {
                id = "other-shop",
                classId = ObjectClassId,
                containerId = "objects-link-objects",
                value = new Dictionary<string, string> { ["Position"] = "other-position" }
            };
            data.values["other-position"] = Position("other-position", 12);
            SetPlacementTiles(data, "other-shop", Vector2Int.zero);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            primitive.LookupCache.ObjectRecords(ObjectsLayerClassId);
            primitive.LookupCache.TileRecords(BackgroundLayerClassId);
            var notifications = new List<NeoTileGridChangedArgs>();
            using var subscription = primitive.OnChanged(notifications.Add);

            client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[]
                { Position("shop-1-position", 12), Position("other-position", 10) });
            Assert.AreEqual(new Vector2Int(12, 20), primitive.LookupCache.ObjectRecord(ObjectsLayerClassId, "shop-1")!.Value.Cell);
            Assert.AreEqual(new Vector2Int(10, 20), primitive.LookupCache.ObjectRecord(ObjectsLayerClassId, "other-shop")!.Value.Cell);
            Assert.AreEqual("floor-local", primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, new Vector2Int(11, 22))[0].PlacementValueId);
            Assert.AreEqual(1, notifications.Count);
            Assert.AreEqual(2, notifications[0].ObjectLayers[0].AddedOrChangedInstances.Count);

            Assert.Throws<NeoPlacementValidationException>(() => client.SetWritableValues(NeoValueOwnership.Save,
                new MemberValue[] { Position("shop-1-position", 13), Position("other-position", 13) }));
            Assert.AreEqual(12, ((Vector3MemberValue)client.saveValues["shop-1-position"]).value!.x);
            Assert.AreEqual(10, ((Vector3MemberValue)client.saveValues["other-position"]).value!.x);
            Assert.AreEqual("shop-1", primitive.LookupCache.ObjectCandidatesAt(ObjectsLayerClassId, new Vector2Int(12, 20))[0].InstanceId);
            Assert.AreEqual("other-shop", primitive.LookupCache.ObjectCandidatesAt(ObjectsLayerClassId, new Vector2Int(10, 20))[0].InstanceId);
            Assert.AreEqual(1, notifications.Count);

            static Vector3MemberValue Position(string id, float x) => new()
            {
                id = id,
                value = new NeoVector3Value { x = x, y = 20 }
            };
        }

        [Test]
        public void PlacementMembers_AreAPlacedObjectsPositionAndATilesCell()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildShopSpriteProjectData());
            // Grids index lazily; a client with no lookup cache has nothing to move.
            _ = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid").LookupCache;
            var placed = client.ResolveValueRow("shop-1");
            // An object no layer lists, like a composition child (P111 §3).
            var unplaced = client.ResolveValueRow("shop-object");
            var nestedSprite = client.ResolveValueRow("shop-arm");
            Assert.IsTrue(client.HasWorldKind(nestedSprite!.classId, "object"));
            Assert.IsFalse(client.IsPlacementMember(nestedSprite, "Position"));
            var tile = new ObjectMemberValue { id = "tile", classId = TileClassId };
            var layer = new ObjectMemberValue { id = "layer", classId = BackgroundLayerClassId };
            Assert.IsTrue(client.IsPlacementMember(placed, "Position"));
            Assert.IsFalse(client.IsPlacementMember(unplaced, "Position"));
            Assert.IsTrue(client.IsPlacementMember(tile, "Cell"));
            Assert.IsFalse(client.IsPlacementMember(placed, "Cell"));
            Assert.IsFalse(client.IsPlacementMember(placed, "Name"));
            Assert.IsFalse(client.IsPlacementMember(tile, "Position"));
            Assert.IsFalse(client.IsPlacementMember(layer, "Position"));
            Assert.IsFalse(client.IsPlacementMember(null, "Position"));
        }

        /// <summary>
        /// Placed-ness is memoized per object, so a spawn must mark an object
        /// placed after it was first asked about.
        /// </summary>
        [Test]
        public void PlacementMembers_RememberAnObjectALayerSpawns()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestComposedObject)] = ObjectClassId });
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client, "shop-object", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories())!;

            string cloneId = client.CloneValueReference(asset.valueId!);
            var clone = (NeoGeneratedClassValue)NeoGeneratedTypesSupport.ResolveClassValue(
                client, cloneId, BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories())!;
            Assert.IsFalse(client.IsPlacementMember(client.ResolveValueRow(cloneId), "Position"));

            var spawned = layer.Spawn(new Vector2Int(6, 7), clone);

            Assert.IsTrue(spawned.Ok, spawned.Message);
            Assert.IsTrue(client.IsPlacementMember(client.ResolveValueRow(cloneId), "Position"));
        }

        [Test]
        public void TileCellPlacementWrite_CommitsThroughThePlanAndRejectsAnOccupiedCell()
        {
            var data = BuildClassBackedTileGridProjectData();
            foreach (var (id, x) in new[] { ("tile-a", 100), ("tile-b", 101) })
            {
                data.values[id] = new ObjectMemberValue
                {
                    id = id,
                    classId = TileClassId,
                    containerId = "background-link-tiles",
                    value = new Dictionary<string, string> { ["Cell"] = id + "-cell" }
                };
                data.values[id + "-cell"] = new Vector2MemberValue { id = id + "-cell", value = new NeoVector2Value { x = x, y = 100 } };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var tile = WritableTile(client, "tile-a");
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            Assert.AreEqual("tile-a", primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, new Vector2Int(100, 100))[0].PlacementValueId);
            int plans = 0;
            client.OnWritableValuesPublished += (_, _) => plans++;
            var error = Assert.Throws<NeoPlacementValidationException>(() =>
                NeoGeneratedTypesSupport.SetPlacementVector2Int(tile, "Cell", new NeoReadOnlyVector2Int(101, 100)));
            Assert.AreEqual("tile-cell-occupied", error!.ErrorCode);
            Assert.AreEqual(0, plans);
            NeoGeneratedTypesSupport.SetPlacementVector2Int(tile, "Cell", new NeoReadOnlyVector2Int(102, 100));
            Assert.AreEqual(1, plans, "A tile's Cell commits through the plan.");
            Assert.IsEmpty(primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, new Vector2Int(100, 100)));
            Assert.AreEqual("tile-a", primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, new Vector2Int(102, 100))[0].PlacementValueId);
        }

        [Test]
        public void NeoScriptObjectQueriesReadIndexedRowsWithoutConstructingGeneratedViews()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildCellPatternTileGridProjectData());
            var factories = BuildClassBackedReadOnlyFactories();
            factories[ObjectClassId] = (_, _) => throw new InvalidOperationException("A native query must not construct a C# object view.");
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_f5ca386c-990c-54a1-8473-2d49d2cd887d", receiver,
                new object?[] { NeoCellPatternRuntimeTests.Construct(client, Vector2Int.zero) }, null, ctx, out object? result));
            Assert.AreSame(receiver, QueryValues(result, ctx).Single());
            Assert.AreEqual(ObjectClassId, NSGetterEvaluator.FindRowClassIdByReference(QueryValues(result, ctx).Single(), ctx));
        }

        [Test]
        public void GetObjects_Offsets_StreamsInOrderAndClosesTheSourceOnEarlyExit()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildCellPatternTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var receiver = TestGridGetterView.Resolve(client, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            int reads = 0;
            int disposals = 0;
            IEnumerable<Vector2Int> Cells()
            {
                try
                {
                    reads++;
                    yield return Vector2Int.left;
                    reads++;
                    yield return Vector2Int.left;
                }
                finally
                {
                    disposals++;
                }
            }

            var hits = (NSGetterEvaluator.ScriptSequence)client.ScriptGridQueries.GetObjects(receiver, false,
                Cells(), Vector2Int.right, Array.Empty<TypeInfo>())!;
            Assert.AreEqual(0, reads);
            var cursor = hits.GetEnumerator(ctx);
            Assert.IsTrue(cursor.MoveNext(ctx));
            Assert.AreEqual("shop-1", NSGetterEvaluator.FindRowIdByReference(cursor.Current(ctx), ctx));
            cursor.Dispose(ctx);
            Assert.AreEqual(1, reads);
            Assert.AreEqual(1, disposals);
            CollectionAssert.AreEqual(new[] { "shop-1", "shop-1" },
                QueryValues(hits, ctx).Select(item => NSGetterEvaluator.FindRowIdByReference(item, ctx)));
            Assert.AreEqual(3, reads);
            Assert.AreEqual(2, disposals);

            const string offsetsId = "system_18b9916a-9f55-45b2-a7e1-10e0b702698e";
            var cells = new object?[] { NeoVectorValues.FromVector2Int(Vector2Int.zero) };
            Assert.IsTrue(client.ScriptGridQueries.TryInvoke(offsetsId, receiver, new object?[] { cells }, null, ctx, out var found));
            Assert.AreEqual(1, QueryValues(found, ctx).Length);
            var filter = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = OtherTileClassId };
            Assert.IsTrue(client.ScriptGridQueries.TryInvoke(offsetsId, receiver, new object?[] { cells }, new[] { filter }, ctx, out var skipped));
            CollectionAssert.IsEmpty(QueryValues(skipped, ctx));
        }

        [Test]
        public void GetObjects_Offsets_DoesNotRevisitThePreviousCellWhenTheSourceChangesItsBucket()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildCellPatternTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var receiver = TestGridGetterView.Resolve(client, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            IEnumerable<Vector2Int> Cells()
            {
                yield return Vector2Int.zero;
                // Simulate a placement added to the live bucket after it was exhausted.
                var bucket = primitive.LookupCache.ObjectCandidatesByCell(ObjectsLayerClassId)[new Vector2Int(10, 20)];
                bucket.Add(bucket[0]);
                yield return new Vector2Int(50, 50);
            }

            var hits = client.ScriptGridQueries.GetObjects(receiver, false, Cells(), null, Array.Empty<TypeInfo>());
            Assert.AreEqual(1, QueryValues(hits, ctx).Length);
        }

        [Test]
        public void NeoScriptGridQuery_ResolvesAuthoredPlacementWithoutPriorContentAccessAndTracksMisses()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildCellPatternTileGridProjectData());
            int created = 0;
            client.ScriptGridQueries.RegisterFactories(new Dictionary<string, Func<NeoClient, string, INeoTileGridContent>>
            {
                [GridClassId] = (c, id) =>
                {
                    created++;
                    var primitive = NeoReadOnlyTileGridPrimitive.Resolve(c, id,
                        BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
                    return new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                        new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) });
                },
            });
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            Assert.IsTrue(client.TryGetValue("shop-1", out ObjectMemberValue? row));
            object? receiver = NSGetterEvaluator.UnwrapRow(row!, ctx, NeoValueOwnership.Asset);
            Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_df1c2d06-eeec-5340-addc-740f3668c9e4", receiver,
                Array.Empty<object?>(), null, ctx, out object? cell));
            Assert.AreEqual(new Vector2Int(10, 20), NeoGeneratedTypesSupport.ReadVector2IntValue(cell));
            Assert.AreEqual(0, created, "Local Cell needs no grid content.");
            // A getter that queried the grid stays memoized until a change
            // reaches a cell or placement it read.
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Asset, "shop-1", "grid-getter", NeoValueOwnership.Asset);
            void MemoizeQuery(Vector2Int offset, bool empty = true)
            {
                NeoClient.GetterCaptureFrame enclosing = client.BeginGetterReadCapture();
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_f5ca386c-990c-54a1-8473-2d49d2cd887d", receiver,
                    new object?[] { NeoCellPatternRuntimeTests.Construct(client, offset) }, null, ctx, out object? queried));
                Assert.AreEqual(empty, QueryValues(queried, ctx).Length == 0);
                client.MemoizeGetter(key, 0, null, client.EndGetterReadCapture(enclosing));
                Assert.IsNotNull(client.FindMemoizedGetter(key));
            }
            MemoizeQuery(new Vector2Int(50, 50));
            void Change(Vector2Int changed) => client.ScriptGridQueries.NotifyChanged(new NeoTileGridChangedArgs("town-grid",
                objectLayers: new[] { new NeoObjectLayerChangedArgs(ObjectsLayerClassId, Array.Empty<NeoObjectInstanceId>(),
                    Array.Empty<NeoObjectInstanceId>(), new[] { changed }, NeoTileGridChangeSourceKind.Direct, null) }));
            Change(new Vector2Int(99, 99));
            Assert.IsNotNull(client.FindMemoizedGetter(key), "A change to a cell the getter never read keeps it.");
            Change(new Vector2Int(60, 70));
            Assert.IsNull(client.FindMemoizedGetter(key), "A change to a queried empty cell drops it.");
            Assert.AreEqual(1, created);

            MemoizeQuery(new Vector2Int(50, 50));
            client.SetWritableValue(NeoValueOwnership.Save, new Vector3MemberValue
            {
                id = "shop-1-position",
                value = new NeoVector3Value { x = 11, y = 20, z = 0 },
            });
            Assert.IsNull(client.FindMemoizedGetter(key), "Moving the queried receiver drops it.");
            Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_df1c2d06-eeec-5340-addc-740f3668c9e4", receiver,
                Array.Empty<object?>(), null, ctx, out cell));
            Assert.AreEqual(new Vector2Int(11, 20), NeoGeneratedTypesSupport.ReadVector2IntValue(cell), "A query after a move reads the moved placement.");

            MemoizeQuery(new Vector2Int(50, 50));
            MemberValue[] Shop(string id, int x, int y) => new MemberValue[]
            {
                new Vector3MemberValue { id = id + "-position", value = new NeoVector3Value { x = x, y = y, z = 0 } },
                new Vector2MemberValue { id = id + "-origin-cell", value = new NeoVector2Value() },
                new ObjectMemberValue { id = id + "-origin", classId = PlacementTileClassId, containerId = id + "-placement-tiles",
                    value = new Dictionary<string, string> { ["Cell"] = id + "-origin-cell" } },
                new ArrayMemberValue { id = id + "-placement-tiles", value = new[] { id + "-origin" } },
                new ObjectMemberValue { id = id, classId = ObjectClassId, containerId = "objects-link-objects",
                    value = new Dictionary<string, string> { ["Position"] = id + "-position", ["PlacementTiles"] = id + "-placement-tiles" } },
            };
            client.SetWritableValues(NeoValueOwnership.Save, Shop("far-shop", 300, 300));
            Assert.IsNotNull(client.FindMemoizedGetter(key), "Placing an object on a cell the getter never read keeps it.");
            client.SetWritableValues(NeoValueOwnership.Save, Shop("new-shop", 61, 70));
            Assert.IsNull(client.FindMemoizedGetter(key), "New containment membership on a queried empty cell drops it.");
            Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_f5ca386c-990c-54a1-8473-2d49d2cd887d", receiver,
                new object?[] { NeoCellPatternRuntimeTests.Construct(client, new Vector2Int(50, 50)) }, null, ctx, out object? inserted));
            Assert.AreEqual("new-shop", NSGetterEvaluator.FindRowIdByReference(QueryValues(inserted, ctx).Single(), ctx),
                "A query after the insertion reads the rebuilt layer index.");

            MemoizeQuery(new Vector2Int(289, 280), empty: false);
            NeoGeneratedTypesSupport.SetPlacementVector3(WritableObject(client, "far-shop"), "Position", new NeoReadOnlyVector3(301, 300, 0));
            Assert.IsNull(client.FindMemoizedGetter(key), "A placement move off a queried cell drops it.");
        }

        [Test]
        public void NeoScriptGridQuery_DropsItsMemoWhenACarriedLinkStartsOrStopsCoveringTheCell()
        {
            var data = BuildCellPatternTileGridProjectData();
            ((ArrayMemberValue)data.values["shop-1-children"]).value = Array.Empty<string>();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive,
                new[] { primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId }) },
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Asset, "shop-1", "grid-getter", NeoValueOwnership.Asset);
            // The link projects its one tile at (9, 22): shop-1's origin (10, 20) plus (-1, 2).
            bool MemoizeTileQuery()
            {
                NeoClient.GetterCaptureFrame enclosing = client.BeginGetterReadCapture();
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_593e6208-e2ca-505e-9933-04b17102b6d2", receiver,
                    new object?[] { NeoCellPatternRuntimeTests.Construct(client, new Vector2Int(-1, 2)) }, null, ctx, out object? tile));
                client.MemoizeGetter(key, 0, null, client.EndGetterReadCapture(enclosing));
                return tile is not null;
            }
            Assert.IsFalse(MemoizeTileQuery(), "No link covers the cell yet.");
            Assert.IsFalse(client.FindMemoizedGetter(key)!.reads?.Contains("shop-1-children") == true,
                "The drop below comes from the grid change, not a row the query read.");
            var published = new List<Vector2Int>();
            using var subscription = primitive.OnChanged(change =>
            {
                foreach (var layer in change.TileLayers)
                    published.AddRange(layer.ChangedCells);
            });

            client.SetWritableValue(NeoValueOwnership.Save, new ArrayMemberValue { id = "shop-1-children", value = new[] { "shop-floor-link" } });
            CollectionAssert.Contains(published, new Vector2Int(9, 22));
            Assert.IsNull(client.FindMemoizedGetter(key), "A carried link that starts covering a queried cell drops it.");
            Assert.IsTrue(MemoizeTileQuery(), "A query after the link is added reads its tile.");

            client.SetWritableValue(NeoValueOwnership.Save, new ArrayMemberValue { id = "shop-1-children", value = Array.Empty<string>() });
            Assert.IsNull(client.FindMemoizedGetter(key), "A carried link that stops covering a queried cell drops it.");
            Assert.IsFalse(MemoizeTileQuery());
        }

        [TestCase("class-backed-placement", 2, 3)]
        [TestCase("floor-local", 9, 22)]
        public void NeoTileQueries_UseGridCellAndSharePatternFiltering(string receiverId, int x, int y)
        {
            ProjectData data = BuildCellPatternTileGridProjectData();
            data.values["town-grid"].classId = null;
            data.members["query-grid"] = RootMember("query-grid", "town-grid", GridClassId);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            client.ScriptGridQueries.RegisterFactories(new Dictionary<string, Func<NeoClient, string, INeoTileGridContent>>
            {
                [GridClassId] = (_, _) => new TestTileGridContent(primitive,
                    new[] { primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId }) },
                    new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) })
            });
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow(receiverId)!, ctx, NeoValueOwnership.Asset);
            object? Query(string memberId, object pattern, Vector2Int? offset = null, string? type = null)
            {
                TypeInfo[]? types = type is null ? null : new TypeInfo[] { new ClassTypeInfo { type = MemberKind.Class, classId = type, required = true } };
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke(memberId, receiver, new object?[] { pattern, offset }, types, ctx, out object? result));
                return result;
            }
            const string objectsId = "system_bf87a1b7-b1ff-48dc-bbf0-286bd2739a9b";
            const string tileId = "system_2c92a799-5733-418c-af70-31d7fe22956f";
            const string tilesId = "system_7aac6739-41ad-4d7f-88d0-15b5f0416e67";
            object center = NeoCellPatternRuntimeTests.Construct(client, Vector2Int.zero);
            Assert.AreEqual(receiverId, NSGetterEvaluator.FindRowIdByReference(Query(tileId, center), ctx));
            object pattern = NeoCellPatternRuntimeTests.Construct(client, new Vector2Int(2 - x, 3 - y), new Vector2Int(100, 100), new Vector2Int(9 - x, 22 - y));
            var tiles = QueryValues(Query(tilesId, pattern), ctx);
            Assert.AreEqual(2, tiles.Length);
            Assert.AreEqual("class-backed-placement", NSGetterEvaluator.FindRowIdByReference(tiles[0], ctx));
            Assert.AreEqual("floor-local", NSGetterEvaluator.FindRowIdByReference(tiles[1], ctx));
            var objects = QueryValues(Query(objectsId, center, new Vector2Int(10 - x, 20 - y), ObjectClassId), ctx);
            Assert.AreEqual("shop-1", NSGetterEvaluator.FindRowIdByReference(objects[0], ctx));
            Assert.IsNull(Query(tileId, center, type: OtherTileClassId));
            CollectionAssert.IsEmpty(QueryValues(Query(tilesId, center, new Vector2Int(100, 100)), ctx));
            Assert.IsFalse(NeoScriptGridQueries.ReturnsFreshList(objectsId));
            Assert.IsFalse(NeoScriptGridQueries.ReturnsFreshList(tilesId));

            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Asset, receiverId, "tile-query", NeoValueOwnership.Asset);
            NeoClient.GetterCaptureFrame enclosing = client.BeginGetterReadCapture();
            Query(objectsId, center, new Vector2Int(100, 100));
            client.MemoizeGetter(key, 0, null, client.EndGetterReadCapture(enclosing));
            Assert.IsNotNull(client.FindMemoizedGetter(key));
            client.SetWritableValue(NeoValueOwnership.Save, new Vector2MemberValue
            {
                id = receiverId + "-cell",
                value = new NeoVector2Value { x = 30, y = 40 }
            });
            Assert.IsNull(client.FindMemoizedGetter(key), "Moving the origin invalidates a query that excludes the center.");
            Assert.AreEqual(receiverId, NSGetterEvaluator.FindRowIdByReference(Query(tileId, center), ctx), "The next query uses the moved tile's grid cell.");
            Assert.IsNull(Query(tileId, center, new Vector2Int(-1, 0)));
        }

        [Test]
        public void NeoScriptGridQuery_ReadsEachOccupiedCellsTileInPatternOrderAndShiftsByTheOffset()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildCellPatternTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive,
                new[] { primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId }) },
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            object?[] Tiles(object pattern, object? offset)
            {
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_5a41d36a-bcd9-4867-9e46-d743f6e09582", receiver,
                    new object?[] { pattern, offset }, null, ctx, out object? tiles));
                return QueryValues(tiles, ctx);
            }
            // shop-1 sits at (10, 20); the background tile at (2, 3) and the
            // carried link's tile at (9, 22). The middle cell is empty.
            object?[] ordered = Tiles(NeoCellPatternRuntimeTests.Construct(client, new Vector2Int(-8, -17), Vector2Int.zero, new Vector2Int(-1, 2)), null);
            Assert.AreEqual(2, ordered.Length, "Empty cells are skipped.");
            Assert.AreEqual("class-backed-placement", NSGetterEvaluator.FindRowIdByReference(ordered[0], ctx));
            Assert.AreEqual("floor-local", NSGetterEvaluator.FindRowIdByReference(ordered[1], ctx));

            object center = NeoCellPatternRuntimeTests.Construct(client, Vector2Int.zero);
            Assert.AreEqual(1, Tiles(center, new Vector2Int(-1, 2)).Length, "The offset shifts the whole pattern.");
            CollectionAssert.IsEmpty(Tiles(center, null));
            Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_593e6208-e2ca-505e-9933-04b17102b6d2", receiver,
                new object?[] { center, new Vector2Int(-8, -17) }, null, ctx, out object? tile));
            Assert.AreEqual("class-backed-placement", NSGetterEvaluator.FindRowIdByReference(tile, ctx));
        }

        [Test]
        public void NeoScriptGridQuery_AStoredPatternFromAFieldOrAReferenceQueriesLikeATemporary()
        {
            // Root.Footprint holds a stored pattern and Root.FootprintRef names it.
            ProjectData data = BuildCellPatternTileGridProjectData();
            Vector2Int[] offsets = { new(-8, -17), Vector2Int.zero, new(-1, 2) };
            NeoCellPatternRuntimeTests.AddStoredPattern(data, "footprint", offsets);
            data.members["footprint-member"] = new ClassMember
            {
                id = "footprint-member",
                projectId = "project-a",
                name = "Footprint",
                kind = MemberKind.Class,
                DeclaredClassId = NeoCellPatternOffsets.ClassId,
            };
            data.members["footprint-ref-member"] = new LookupMember
            {
                id = "footprint-ref-member",
                projectId = "project-a",
                name = "FootprintRef",
                kind = MemberKind.Lookup,
                declaredTypeInfo = NeoCellPatternRuntimeTests.PatternType,
            };
            data.classes["root-class"].schema["Footprint"] = "footprint-member";
            data.classes["root-class"].schema["FootprintRef"] = "footprint-ref-member";
            data.values["footprint-ref"] = new ArrayMemberValue { id = "footprint-ref", value = new[] { "footprint" } };
            var root = (ObjectMemberValue)data.values["root-assets-value"];
            root.value!["Footprint"] = "footprint";
            root.value["FootprintRef"] = "footprint-ref";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            RegisterGridGetterContent(client);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            string?[] Query(string queryId, object? pattern)
            {
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke(queryId, receiver, new[] { pattern }, null, ctx, out object? result));
                object?[] found = QueryValues(result, ctx);
                return found.Select(entry => entry is null ? null : NSGetterEvaluator.FindRowIdByReference(entry, ctx)).ToArray();
            }

            object temporary = NeoCellPatternRuntimeTests.Construct(client, offsets);
            foreach (string key in new[] { "Footprint", "FootprintRef" })
            {
                object? pattern = NSGetterEvaluator.EvaluatePointer(NeoCellPatternRuntimeTests.Field("root-assets-value", key), new NeoScriptScope(0), ctx);
                Assert.AreEqual("footprint", NSGetterEvaluator.FindRowIdByReference(pattern!, ctx), key);
                CollectionAssert.AreEqual(new[] { "shop-1" }, Query(GetObjectsId, pattern), key);
                CollectionAssert.AreEqual(new[] { "class-backed-placement" }, Query(GetTileId, pattern), key);
                CollectionAssert.AreEqual(new[] { "class-backed-placement", "floor-local" }, Query(GetTilesId, pattern), key);
                foreach (string queryId in new[] { GetObjectsId, GetTileId, GetTilesId })
                    CollectionAssert.AreEqual(Query(queryId, temporary), Query(queryId, pattern), $"{key} {queryId}");
            }
        }

        [Test]
        public void NeoScriptGridQuery_GetTilesTakesEachCellsTileByLayerPrecedence()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildCellPatternTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var background = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
            // An upper layer covers the background's tile at (2, 3) with the blocked path's tile.
            Vector2Int covered = new(2, 3);
            Assert.AreEqual("class-backed-placement", background.GetTile(covered)!.valueId);
            var overlay = new TestOverlayTileLayer(background, covered, background.GetTile(new Vector2Int(12, 13))!);
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive,
                new IReadOnlyNeoTileLayerRuntime[] { background, overlay },
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            object? Invoke(string queryId, params Vector2Int[] offsets)
            {
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke(queryId, receiver,
                    new object?[] { NeoCellPatternRuntimeTests.Construct(client, offsets) }, null, ctx, out object? result));
                return result;
            }

            // shop-1 sits at (10, 20): (2, 3) is both layers' cell and (9, 22) only the background's.
            Vector2Int[] cells = { new(-8, -17), new(-1, 2) };
            object?[] tiles = QueryValues(Invoke(GetTilesId, cells), ctx);
            CollectionAssert.AreEqual(new[] { "blocked-path-placement", "floor-local" },
                tiles.Select(tile => NSGetterEvaluator.FindRowIdByReference(tile, ctx)), "One tile per cell, from its top layer.");
            for (int i = 0; i < cells.Length; i++)
            {
                Assert.AreEqual(NSGetterEvaluator.FindRowIdByReference(Invoke(GetTileId, cells[i]), ctx),
                    NSGetterEvaluator.FindRowIdByReference(tiles[i], ctx), $"GetTile agrees at {cells[i]}.");
            }
        }

        /// <summary>
        /// A sprite placed on a layer is an object <c>GetObjects</c> returns;
        /// a sprite nested in a placed object, or one whose
        /// <c>PlacementTiles</c> is empty, occupies no cell (P111 §3).
        /// </summary>
        [Test]
        public void NeoScriptGridQuery_GetObjectsReturnsAPlacedSpriteButNotANestedOne()
        {
            ProjectData data = BuildShopSpriteProjectData(BuildCellPatternTileGridProjectData());
            // shop-1 sits at (10, 20). Its nested shop-arm claims a tile on that
            // cell, so only nesting can keep it out of the result.
            SetPlacementTiles(data, "shop-arm", Vector2Int.zero);
            ((ArrayMemberValue)data.values["objects-link-objects"]).value = new[] { "shop-1", "lamp", "glow" };
            foreach (var (id, x) in new[] { ("lamp", 11), ("glow", 12) })
            {
                data.values[id] = new ObjectMemberValue
                {
                    id = id,
                    classId = SpriteObjectClassId,
                    containerId = "objects-link-objects",
                    value = new Dictionary<string, string> { ["Position"] = id + "-position" },
                };
                data.values[id + "-position"] = new Vector3MemberValue { id = id + "-position", value = new NeoVector3Value { x = x, y = 20 } };
            }
            SetPlacementTiles(data, "lamp", Vector2Int.zero);
            SetPlacementTiles(data, "glow");
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive,
                Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            string?[] GetObjects(int x)
            {
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke(GetObjectsId, receiver,
                    new object?[] { NeoCellPatternRuntimeTests.Construct(client, new Vector2Int(x, 0)) }, null, ctx, out object? result));
                return QueryValues(result, ctx).Select(entry => NSGetterEvaluator.FindRowIdByReference(entry, ctx)).ToArray();
            }

            CollectionAssert.AreEqual(new[] { "shop-1" }, GetObjects(0), "a nested sprite occupies no cell");
            CollectionAssert.AreEqual(new[] { "lamp" }, GetObjects(1), "a placed sprite is an object");
            CollectionAssert.IsEmpty(GetObjects(2), "empty PlacementTiles occupy no cell");
        }

        [Test]
        public void NeoScriptGridQuery_RejectedPlacementStaysObservableWithoutCreatingAnAlias()
        {
            const string id = "class-backed-placement";
            var data = BuildCellPatternTileGridProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            var filter = new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true };
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Asset, "shop-1", "filtered", NeoValueOwnership.Asset);
            var enclosing = client.BeginGetterReadCapture();
            Assert.IsFalse(NeoWorldQuerySequence.TryRead(client, id, filter, ctx, out var rejected));
            Assert.IsNull(rejected);
            client.MemoizeGetter(key, 0, null, client.EndGetterReadCapture(enclosing));
            Assert.IsFalse(ctx.rowUnwrapCache.ContainsKey(new NSGetterEvaluator.RowKey(NeoValueOwnership.Asset, id)));
            Assert.IsTrue(client.FindMemoizedGetter(key)!.reads!.Contains(id));

            var tile = (ObjectMemberValue)data.values[id];
            client.SetWritableValue(NeoValueOwnership.Save, new ObjectMemberValue
            {
                id = id,
                classId = OtherTileClassId,
                containerId = tile.containerId,
                value = tile.value,
            });
            Assert.IsNull(client.FindMemoizedGetter(key));
            Assert.IsTrue(NeoWorldQuerySequence.TryRead(client, id, filter, ctx, out var accepted));
            Assert.AreEqual(id, NSGetterEvaluator.FindRowIdByReference(accepted, ctx));
            Assert.IsTrue(ctx.rowUnwrapCache.ContainsKey(new NSGetterEvaluator.RowKey(NeoValueOwnership.Save, id)));
        }

        [Test]
        public void NeoScriptGridQuery_ATypeArgumentKeepsOrSkipsEachCellsWinner()
        {
            ProjectData data = BuildCellPatternTileGridProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            // The background tile under the blocked path, and the shop's floor, become the subclass.
            ((ObjectMemberValue)data.values["class-backed-placement"]).classId = OtherTileClassId;
            ((ObjectMemberValue)data.values["floor-local"]).classId = OtherTileClassId;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var background = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
            Vector2Int covered = new(2, 3);
            var overlay = new TestOverlayTileLayer(background, covered, background.GetTile(new Vector2Int(12, 13))!);
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive,
                new IReadOnlyNeoTileLayerRuntime[] { background, overlay },
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            string?[] Query(string queryId, string? classId, params Vector2Int[] offsets)
            {
                TypeInfo[]? typeArguments = classId is null
                    ? null
                    : new TypeInfo[] { new ClassTypeInfo { type = MemberKind.Class, classId = classId, required = true } };
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke(queryId, receiver,
                    new object?[] { NeoCellPatternRuntimeTests.Construct(client, offsets) }, typeArguments, ctx, out object? result));
                object?[] found = QueryValues(result, ctx);
                return found.Select(entry => entry is null ? null : NSGetterEvaluator.FindRowIdByReference(entry, ctx)).ToArray();
            }

            // shop-1 sits at (10, 20): (2, 3) holds the blocked path over the background tile; (9, 22) the floor.
            Vector2Int coveredOffset = new(-8, -17);
            Vector2Int floorOffset = new(-1, 2);
            CollectionAssert.AreEqual(new[] { "floor-local" }, Query(GetTilesId, OtherTileClassId, coveredOffset, floorOffset),
                "A rejected winner is skipped, not looked under.");
            CollectionAssert.AreEqual(new string?[] { null }, Query(GetTileId, OtherTileClassId, coveredOffset));
            CollectionAssert.AreEqual(new[] { "floor-local" }, Query(GetTileId, OtherTileClassId, coveredOffset, floorOffset),
                "GetTile takes the first accepted winner in pattern order.");
            CollectionAssert.AreEqual(Query(GetTilesId, null, coveredOffset, floorOffset), Query(GetTilesId, TileClassId, coveredOffset, floorOffset),
                "A type argument every winner extends keeps them all.");
            CollectionAssert.AreEqual(new[] { "shop-1" }, Query(GetObjectsId, ObjectClassId, Vector2Int.zero));
            CollectionAssert.IsEmpty(Query(GetObjectsId, OtherTileClassId, Vector2Int.zero));
        }

        [Test]
        public void NeoScriptGridQuery_AWatchedGetterHearsOnlyTheCellsItQueried()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildGridGetterProjectData());
            RegisterGridGetterContent(client);
            var view = TestGridGetterView.Resolve(client, "shop-1");
            var heard = new List<int>();
            using var watch = view.OnHereChanged((count, _) => heard.Add(count));
            void Change(Vector2Int changed) => client.ScriptGridQueries.NotifyChanged(new NeoTileGridChangedArgs("town-grid",
                objectLayers: new[] { new NeoObjectLayerChangedArgs(ObjectsLayerClassId, Array.Empty<NeoObjectInstanceId>(),
                    Array.Empty<NeoObjectInstanceId>(), new[] { changed }, NeoTileGridChangeSourceKind.Direct, null) }));

            Change(new Vector2Int(99, 99));
            CollectionAssert.IsEmpty(heard, "A change to a cell the getter never queried is not heard.");
            Change(new Vector2Int(10, 20));
            CollectionAssert.AreEqual(new[] { 1 }, heard, "A change to the queried cell is heard, and the handler reads the result.");
            Change(new Vector2Int(10, 20));
            CollectionAssert.AreEqual(new[] { 1, 1 }, heard, "The handler's read arms the watch again.");
        }

        [Test]
        public void NeoScriptGridQuery_AGetTilesGetterHearsAnEmptyQueriedCellGainATile()
        {
            ProjectData data = BuildGridGetterProjectData();
            ((ArrayMemberValue)data.values["shop-1-children"]).value = Array.Empty<string>();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            RegisterGridGetterContent(client);
            var view = TestGridGetterView.Resolve(client, "shop-1");
            var heard = new List<int>();
            // Tiles reads only (9, 22), which no tile covers until the carried link is added.
            using var watch = view.OnTilesChanged((count, _) => heard.Add(count));

            client.SetWritableValue(NeoValueOwnership.Save, new ArrayMemberValue { id = "shop-1-children", value = new[] { "shop-floor-link" } });
            CollectionAssert.AreEqual(new[] { 1 }, heard, "The getter hears the empty cell gain a tile and reads it.");
            client.SetWritableValue(NeoValueOwnership.Save, new ArrayMemberValue { id = "shop-1-children", value = Array.Empty<string>() });
            CollectionAssert.AreEqual(new[] { 1, 0 }, heard, "It hears the tile leave too.");
        }

        [Test]
        public void NeoScriptGridQuery_ATypedGetterHearsAQueriedWinnerConvertIntoItsTypeArgument()
        {
            ProjectData data = BuildGridGetterProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            RegisterGridGetterContent(client);
            var view = TestGridGetterView.Resolve(client, "shop-1");
            var heard = new List<int>();
            // OtherTiles reads only (2, 3), whose Tile winner the filter skips until it converts.
            using var watch = view.OnOtherTilesChanged((count, _) => heard.Add(count));

            client.ConvertTile(NeoValueOwnership.Save, "class-backed-placement", OtherTileClassId);
            CollectionAssert.AreEqual(new[] { 1 }, heard, "The getter hears the winner convert into its type argument.");
            client.ConvertTile(NeoValueOwnership.Save, "class-backed-placement", TileClassId);
            CollectionAssert.AreEqual(new[] { 1, 0 }, heard, "It hears the winner convert back out.");
        }

        [Test]
        public void NeoScriptGridQuery_AnEffectRunsAgainWhenOnlyACellItQueriedChanges()
        {
            // @effect void Notice() { this.Record(this.Here); } with a native Record.
            ProjectData data = BuildGridGetterProjectData();
            var thisPointer = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" };
            var nullType = new PrimitiveTypeInfo { type = MemberKind.Null, required = true };
            data.members["object-record"] = new FunctionMember
            {
                id = "object-record",
                projectId = "project-a",
                name = "Record",
                kind = MemberKind.Function,
                argumentTypes = new[]
                {
                    new FunctionArgumentTypeInfo
                    {
                        name = "here",
                        type = MemberKind.List,
                        required = true,
                        entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = ObjectClassId, required = true },
                    },
                },
                returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                Dispatch = NeoFunctionDispatchKind.Synchronous,
            };
            data.members["object-notice"] = new NSFunctionMember
            {
                id = "object-notice",
                projectId = "project-a",
                name = "Notice",
                kind = MemberKind.NSFunction,
                code = "this.Record(this.Here);",
                returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = NeoFunctionDispatchKind.Synchronous,
                Effect = NeoEffectKind.Auto,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        new Variable { id = "__this__", typeInfo = nullType, pointer = thisPointer },
                        new Variable
                        {
                            id = "__root__",
                            typeInfo = nullType,
                            pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__root__" },
                        },
                    },
                    typeInfo = nullType,
                    instructions = new Instruction[]
                    {
                        new FunctionCallInstruction
                        {
                            type = InstructionKind.FunctionCall,
                            call = new CallFunctionPointer
                            {
                                type = PointerKind.CallFunction,
                                callSiteId = "record",
                                memberId = "object-record",
                                receiver = CallReceiver.Instance(thisPointer),
                                args = new Pointer[]
                                {
                                    new KeyOfPointer
                                    {
                                        type = PointerKind.KeyOf,
                                        keyOf = new KeyOf
                                        {
                                            pointer = thisPointer,
                                            key = new ValuePointer
                                            {
                                                type = PointerKind.Value,
                                                value = new Value
                                                {
                                                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                                                    value = new JValue("Here"),
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            };
            data.classes[ObjectClassId].schema["Notice"] = "object-notice";
            // Every live object runs it, and only placed ones can query.
            data.values.Remove("shop-object");
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            RegisterGridGetterContent(client);
            var heard = new List<int>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["object-record"] = (_, receiver, args, _) =>
                {
                    if (NeoGeneratedTypesSupport.ValueId(receiver) == "shop-1")
                        heard.Add(((object?[])args[0]!).Length);
                    return null;
                },
            });
            void Change(Vector2Int changed) => client.ScriptGridQueries.NotifyChanged(new NeoTileGridChangedArgs("town-grid",
                objectLayers: new[] { new NeoObjectLayerChangedArgs(ObjectsLayerClassId, Array.Empty<NeoObjectInstanceId>(),
                    Array.Empty<NeoObjectInstanceId>(), new[] { changed }, NeoTileGridChangeSourceKind.Direct, null) }));

            client.StartScriptRuntime();
            CollectionAssert.AreEqual(new[] { 1 }, heard, "Starting runs the placed object's effect once.");
            Change(new Vector2Int(99, 99));
            CollectionAssert.AreEqual(new[] { 1 }, heard, "A change to a cell the effect never queried does not run it.");
            Change(new Vector2Int(10, 20));
            CollectionAssert.AreEqual(new[] { 1, 1 }, heard, "A change to the queried cell runs it.");
            Change(new Vector2Int(10, 20));
            CollectionAssert.AreEqual(new[] { 1, 1, 1 }, heard, "The run reads the cell again.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NeoScriptGridQuery_AConstructedGetterSharesEachWatcherRebuild(bool collection)
        {
            ProjectData data = BuildGridGetterProjectData();
            var resultType = new ClassTypeInfo { type = MemberKind.Class, classId = "query-result", required = true };
            data.classes["query-result"] = new NeoSchemaClass
            {
                id = "query-result",
                projectId = "project-a",
                name = "QueryResult",
                schema = new Dictionary<string, string>(),
            };
            var property = (NSPropertyMember)data.members["object-here-getter"];
            var query = (ReturnInstruction)property.getter.instructions[0];
            TypeInfo queryType = property.returnTypeInfo!;
            property.returnTypeInfo = resultType;
            property.getter.typeInfo = resultType;
            property.getter.instructions = new Instruction[]
            {
                new VariableInstruction
                {
                    type = InstructionKind.Variable,
                    variable = new Variable { id = "queried", pointer = query.pointer, typeInfo = queryType },
                },
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new FunctionPointer
                    {
                        type = PointerKind.Function,
                        function = new ClassConstructorFunction
                        {
                            type = FunctionKind.ClassConstructor,
                            info = new FunctionClassConstructorInfo
                            {
                                schemaClassInfo = resultType, fields = Array.Empty<FunctionClassConstructorField>(),
                            },
                        },
                    },
                },
            };
            if (collection)
            {
                var listType = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = resultType };
                property.returnTypeInfo = listType;
                property.getter.typeInfo = listType;
                var returned = (ReturnInstruction)property.getter.instructions[1];
                returned.pointer = new ListLiteralPointer
                {
                    type = PointerKind.ListLiteral,
                    typeInfo = listType,
                    entries = new[] { returned.pointer },
                };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            RegisterGridGetterContent(client);
            var view = TestGridGetterView.Resolve(client, "shop-1");
            NeoMemberNSProperty getter = view.BackingNode.Get<NeoMemberNSProperty>("Here");
            object? Read()
            {
                NSGetterResult result = getter.Compute("shop-1");
                Assert.IsTrue(result.ok, result.error);
                return collection ? ((object?[])result.value!)[0] : result.value;
            }
            object? first = Read();
            Assert.AreSame(first, Read());
            var heard = new List<object?>();
            using var watch = view.WatchAnyChange((_, changed, _) =>
            {
                if (changed.member.id == property.id)
                    heard.Add(Read());
            });
            void Change(Vector2Int changed) => client.ScriptGridQueries.NotifyChanged(new NeoTileGridChangedArgs("town-grid",
                objectLayers: new[] { new NeoObjectLayerChangedArgs(ObjectsLayerClassId, Array.Empty<NeoObjectInstanceId>(),
                    Array.Empty<NeoObjectInstanceId>(), new[] { changed }, NeoTileGridChangeSourceKind.Direct, null) }));
            Change(new Vector2Int(99, 99));
            Assert.AreSame(first, Read());
            Assert.IsEmpty(heard);
            Change(new Vector2Int(10, 20));
            Assert.AreEqual(1, heard.Count);
            Assert.AreNotSame(first, heard[0]);
            Assert.AreSame(heard[0], Read());
            Change(new Vector2Int(10, 20));
            Assert.AreEqual(2, heard.Count);
            Assert.AreSame(heard[1], Read());
        }

        [Test]
        public void NeoScriptGridQuery_AGetterReadAgainUnderAHeldScriptBatchSeesItsPendingWrites()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildGridGetterProjectData());
            // NeoScript mutates only a Save row.
            client.SetWritableValue(NeoValueOwnership.Save, new ArrayMemberValue { id = "shop-1-children", value = new[] { "shop-floor-link" } });
            RegisterGridGetterContent(client);
            var view = TestGridGetterView.Resolve(client, "shop-1");
            Assert.IsNotNull(view.Floor, "The carried link projects a tile onto the queried cell.");
            var stringType = new PrimitiveTypeInfo { type = MemberKind.String, required = true };
            // this.Children.RemoveAt(0), dropping the carried link.
            var removeLink = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[]
                {
                    new CollectionCallInstruction
                    {
                        type = InstructionKind.CollectionCall,
                        target = new WriteTarget
                        {
                            pointer = new KeyOfPointer
                            {
                                type = PointerKind.KeyOf,
                                keyOf = new KeyOf
                                {
                                    pointer = new ReferencePointer { type = PointerKind.Reference, valueId = "shop-1" },
                                    key = new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = stringType, value = new JValue("Children") } },
                                },
                            },
                            typeInfo = new CollectionTypeInfo
                            {
                                type = MemberKind.List,
                                required = true,
                                entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = TileLayerLinkClassId, required = true },
                            },
                            writability = WritabilityKind.Save,
                        },
                        mutation = CollectionMutationKind.RemoveAt,
                        args = new Pointer[]
                        {
                            new ValuePointer
                            {
                                type = PointerKind.Value,
                                value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true }, value = new JValue(0) },
                            },
                        },
                    },
                },
            };

            client.EnterScriptWrites();
            try
            {
                NeoScriptExecutor.Execute(client, removeLink, new Dictionary<string, object?>(), client.CreateGetterContext(NeoValueOwnership.Asset));
                Assert.IsTrue(client.PendingScriptWrites?.HasCollection("shop-1-children"), "The removal is still pending.");
                Assert.IsNull(view.Floor, "A read through the same property node sees the pending removal.");
            }
            finally
            {
                client.ExitScriptWrites();
            }
            Assert.IsNull(view.Floor);
        }

        [Test]
        public void NeoScriptGridQuery_AnOffsetShiftsThePatternExactlyAsTranslateDoes()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildGridGetterProjectData());
            // shop-1 sits at (10, 20) with neighbors on either side; its
            // carried link projects a tile at (9, 22).
            client.SetWritableValues(NeoValueOwnership.Save, PlacedObject("shop-2", 11, 20));
            client.SetWritableValues(NeoValueOwnership.Save, PlacedObject("shop-3", 9, 20));
            RegisterGridGetterContent(client);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            var scope = new NeoScriptScope(3);
            scope["self"] = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            static VariablePointer Variable(string id) => new()
            {
                type = PointerKind.Variable,
                variableId = id
            };
            static CallFunctionPointer Query(string queryId, params Pointer[] args) => new()
            {
                type = PointerKind.CallFunction,
                callSiteId = queryId + args.Length,
                memberId = queryId,
                receiver = CallReceiver.Instance(Variable("self")),
                args = args,
            };
            // GetObjects<T> lowers to GetObjects filtered by an is-check.
            static Pointer OfObjectClass(Pointer queried) => new FunctionPointer
            {
                type = PointerKind.Function,
                function = new WhereFunction
                {
                    type = FunctionKind.Where,
                    info = new FunctionCollectionBoolInfo
                    {
                        collectionPointer = EnumerableQuery(queried),
                        function = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            parameters = new[] { new Variable { id = "entry", pointer = Variable("entry") } },
                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true },
                            instructions = new Instruction[]
                            {
                                new ReturnInstruction
                                {
                                    type = InstructionKind.Return,
                                    pointer = new IsCheckPointer
                                    {
                                        type = PointerKind.IsCheck,
                                        pointer = Variable("entry"),
                                        checkType = new ClassTypeInfo { type = MemberKind.Class, classId = ObjectClassId, required = true },
                                    },
                                },
                            },
                        },
                    },
                },
            };
            var translated = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                callSiteId = "translate",
                memberId = NeoCellPatternRuntime.TranslateId,
                receiver = CallReceiver.Instance(Variable("p")),
                args = new Pointer[] { Variable("v") },
            };
            object? Evaluate(Pointer pointer) => NSGetterEvaluator.EvaluatePointer(pointer, scope, ctx);
            string?[] Ids(Pointer pointer) =>
                QueryValues(Evaluate(pointer), ctx).Select(entry => NSGetterEvaluator.FindRowIdByReference(entry, ctx)).ToArray();
            string? Id(Pointer pointer) => Evaluate(pointer) is { } found ? NSGetterEvaluator.FindRowIdByReference(found, ctx) : null;

            var patterns = new (string name, object pattern)[]
            {
                ("Center", Evaluate(NeoCellPatternRuntimeTests.PresetRead(NeoCellPatternRuntimeTests.CenterId))!),
                ("Box(1)", NeoMemberNSFunction.GetOrCreateStatic(client, NeoCellPatternRuntimeTests.BoxId)
                    .InvokeStatic(1, null, NeoCellPatternRuntimeTests.NoneOptionId)!),
                ("Cross(1, null, Center)", NeoMemberNSFunction.GetOrCreateStatic(client, NeoCellPatternRuntimeTests.CrossId)
                    .InvokeStatic(1, null, NeoCellPatternRuntimeTests.CenterOptionId)!),
                ("hand-built", NeoCellPatternRuntimeTests.Construct(client, new Vector2Int(1, 0), Vector2Int.zero, new Vector2Int(1, 0))),
            };
            var offsets = new[] { Vector2Int.zero, new Vector2Int(1, 0), new Vector2Int(-1, 0), new Vector2Int(0, 1), new Vector2Int(-1, 2) };
            foreach ((string name, object pattern) in patterns)
            {
                foreach (Vector2Int offset in offsets)
                {
                    scope["p"] = pattern;
                    scope["v"] = NeoVectorValues.FromVector2Int(offset);
                    string label = $"{name} shifted by {offset}";
                    CollectionAssert.AreEqual(Ids(Query(GetObjectsId, translated)), Ids(Query(GetObjectsId, Variable("p"), Variable("v"))), label);
                    CollectionAssert.AreEqual(Ids(OfObjectClass(Query(GetObjectsId, translated))),
                        Ids(OfObjectClass(Query(GetObjectsId, Variable("p"), Variable("v")))), label);
                    Assert.AreEqual(Id(Query(GetTileId, translated)), Id(Query(GetTileId, Variable("p"), Variable("v"))), label);
                }
            }

            scope["p"] = patterns[0].pattern;
            scope["v"] = NeoVectorValues.FromVector2Int(new Vector2Int(1, 0));
            CollectionAssert.AreEqual(new[] { "shop-2" }, Ids(Query(GetObjectsId, Variable("p"), Variable("v"))));
            scope["v"] = NeoVectorValues.FromVector2Int(new Vector2Int(-1, 2));
            Assert.IsNotNull(Id(Query(GetTileId, Variable("p"), Variable("v"))), "The offset reaches the carried link's tile.");

            // A null offset is zero, and IR stored before the offset existed passes one argument.
            scope["p"] = patterns[1].pattern;
            Pointer none = new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.Vector2Int }, value = JValue.CreateNull() },
            };
            CollectionAssert.AreEqual(new[] { "shop-1", "shop-3", "shop-2" }, Ids(Query(GetObjectsId, Variable("p"))));
            CollectionAssert.AreEqual(Ids(Query(GetObjectsId, Variable("p"))), Ids(Query(GetObjectsId, Variable("p"), none)));
            Assert.AreEqual(Id(Query(GetTileId, Variable("p"))), Id(Query(GetTileId, Variable("p"), none)));

            scope["v"] = 3;
            Exception error = Assert.Catch(() => Evaluate(Query(GetObjectsId, Variable("p"), Variable("v"))));
            StringAssert.Contains("Grid query offset must be a Vector2Int.", error.Message);
        }

        [Test]
        public void NeoScriptGridQuery_AMoveIntoACellOnlyTheOffsetReachesDropsTheGetter()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildCellPatternTileGridProjectData());
            client.SetWritableValues(NeoValueOwnership.Save, PlacedObject("far-shop", 300, 300));
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            object center = NeoCellPatternRuntimeTests.Construct(client, Vector2Int.zero);
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Asset, "shop-1", "grid-getter", NeoValueOwnership.Asset);
            // GetObjects(Center, (0, 1)) reads only (10, 21).
            string?[] MemoizeQuery()
            {
                NeoClient.GetterCaptureFrame enclosing = client.BeginGetterReadCapture();
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke(GetObjectsId, receiver,
                    new object?[] { center, NeoVectorValues.FromVector2Int(new Vector2Int(0, 1)) }, null, ctx, out object? queried));
                var values = QueryValues(queried, ctx).Select(entry => NSGetterEvaluator.FindRowIdByReference(entry, ctx)).ToArray();
                client.MemoizeGetter(key, 0, null, client.EndGetterReadCapture(enclosing));
                return values;
            }
            void Change(Vector2Int changed) => client.ScriptGridQueries.NotifyChanged(new NeoTileGridChangedArgs("town-grid",
                objectLayers: new[] { new NeoObjectLayerChangedArgs(ObjectsLayerClassId, Array.Empty<NeoObjectInstanceId>(),
                    Array.Empty<NeoObjectInstanceId>(), new[] { changed }, NeoTileGridChangeSourceKind.Direct, null) }));

            CollectionAssert.IsEmpty(MemoizeQuery());
            Change(new Vector2Int(10, 20));
            Assert.IsNotNull(client.FindMemoizedGetter(key), "The unshifted cell was never read.");
            Change(new Vector2Int(10, 21));
            Assert.IsNull(client.FindMemoizedGetter(key), "The cell the offset reaches was read.");

            CollectionAssert.IsEmpty(MemoizeQuery());
            NeoGeneratedTypesSupport.SetPlacementVector3(WritableObject(client, "far-shop"), "Position", new NeoReadOnlyVector3(10, 21, 0));
            Assert.IsNull(client.FindMemoizedGetter(key), "Moving an object into the reached cell drops the getter.");
            CollectionAssert.AreEqual(new[] { "far-shop" }, MemoizeQuery());
        }

        /// <summary>The rows of an object placed at (x, y) in the class-backed grid's object layer.</summary>
        private static MemberValue[] PlacedObject(string id, int x, int y) => new MemberValue[]
        {
            new Vector3MemberValue { id = id + "-position", value = new NeoVector3Value { x = x, y = y, z = 0 } },
            new Vector2MemberValue { id = id + "-origin-cell", value = new NeoVector2Value() },
            new ObjectMemberValue { id = id + "-origin", classId = PlacementTileClassId, containerId = id + "-placement-tiles",
                value = new Dictionary<string, string> { ["Cell"] = id + "-origin-cell" } },
            new ArrayMemberValue { id = id + "-placement-tiles", value = new[] { id + "-origin" } },
            new ObjectMemberValue { id = id, classId = ObjectClassId, containerId = "objects-link-objects",
                value = new Dictionary<string, string> { ["Position"] = id + "-position", ["PlacementTiles"] = id + "-placement-tiles" } },
        };

        private static object?[] QueryValues(object? value, NSGetterEvaluator.Context ctx)
        {
            if (value is not NSGetterEvaluator.ScriptSequence sequence)
                return value as object?[] ?? new[] { value };
            var result = new List<object?>();
            var cursor = sequence.GetEnumerator(ctx);
            try
            {
                while (cursor.MoveNext(ctx))
                    result.Add(cursor.Current(ctx));
            }
            finally { cursor.Dispose(ctx); }
            return result.ToArray();
        }

        private static Pointer CollectQuery(Pointer query, TypeInfo element) => new SequenceConversionPointer
        {
            type = PointerKind.SequenceConversion,
            operation = "collectEnumerable",
            pointer = query,
            elementType = element,
        };

        private static Pointer EnumerableQuery(Pointer query) => new SequenceConversionPointer
        {
            type = PointerKind.SequenceConversion,
            operation = "queryEnumerable",
            pointer = query,
            elementType = new ClassTypeInfo { type = MemberKind.Class, classId = ObjectClassId, required = true },
        };

        private const string GetObjectsId = "system_f5ca386c-990c-54a1-8473-2d49d2cd887d";
        private const string GetTileId = "system_593e6208-e2ca-505e-9933-04b17102b6d2";
        private const string GetTilesId = "system_5a41d36a-bcd9-4867-9e46-d743f6e09582";

        private static ProjectData BuildCellPatternTileGridProjectData()
        {
            ProjectData data = BuildClassBackedTileGridProjectData();
            NeoCellPatternRuntimeTests.AddCellPatternSchema(data);
            return data;
        }

        /// <summary><c>GetObjects</c> or <c>GetTile</c>: a pattern and an optional offset.</summary>
        /// <summary>A grid query declaring <c>&lt;T extends Base = Base&gt;</c>, Base being the class it returns.</summary>
        private static FunctionMember GridQuery(string id, string name, TypeInfo returnType)
        {
            TypeInfo entry = returnType is CollectionTypeInfo list ? list.entryTypeInfo : returnType;
            var baseClass = new ClassTypeInfo { type = MemberKind.Class, classId = ((ClassTypeInfo)entry).classId, required = true };
            return new FunctionMember
            {
                id = id,
                projectId = "project-a",
                name = name,
                kind = MemberKind.Function,
                argumentTypes = new[]
                {
                    new FunctionArgumentTypeInfo { name = "pattern", type = MemberKind.Class, classId = NeoCellPatternOffsets.ClassId, required = true },
                    new FunctionArgumentTypeInfo { name = "offset", type = MemberKind.Vector2Int, required = false },
                },
                returnTypeInfo = returnType is CollectionTypeInfo collection ? new InterfaceTypeInfo { type = MemberKind.Interface, required = true, interfaceId = NeoSequenceContract.Enumerable, typeArguments = new() { [NeoSequenceContract.EnumerableElement] = collection.entryTypeInfo } } : returnType,
                genericParams = new[] { new FunctionGenericParam { name = "T", constraints = new TypeInfo[] { baseClass }, defaultType = baseClass } },
            };
        }

        /// <summary>
        /// The class-backed grid with the NeoCellPattern schema and two
        /// computed members on its objects:
        /// <c>Here => this.GetObjects(NeoCellPattern.Box(0, 0, None))</c> and
        /// <c>Floor => this.GetTile(NeoCellPattern.Box(0, 0, None).Translate((-1, 2)))</c>, and
        /// <c>Tiles => this.GetTiles(NeoCellPattern.Box(0, 0, None), (-1, 2))</c>,
        /// the cell shop-1's carried link projects its tile onto.
        /// </summary>
        private static ProjectData BuildGridGetterProjectData()
        {
            var data = BuildCellPatternTileGridProjectData();
            var objects = new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = ObjectClassId, required = true },
            };
            var tile = new ClassTypeInfo { type = MemberKind.Class, classId = TileClassId, required = false };
            data.members[GetObjectsId] = GridQuery(GetObjectsId, "GetObjects", objects);
            data.members[GetTileId] = GridQuery(GetTileId, "GetTile", tile);
            var tiles = new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = TileClassId, required = true },
            };
            data.members[GetTilesId] = GridQuery(GetTilesId, "GetTiles", tiles);
            data.members["object-here-getter"] = Getter("object-here-getter", "Here", objects, Call("here", GetObjectsId, Box("here-box")));
            data.members["object-floor-getter"] = Getter("object-floor-getter", "Floor", tile, Call("floor", GetTileId, new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                callSiteId = "floor-translate",
                memberId = NeoCellPatternRuntime.TranslateId,
                receiver = CallReceiver.Instance(Box("floor-box")),
                args = new Pointer[]
                {
                    Literal(new PrimitiveTypeInfo { type = MemberKind.Vector2Int, required = true }, JObject.FromObject(new { x = -1, y = 2 })),
                },
            }));
            data.members["object-tiles-getter"] = Getter("object-tiles-getter", "Tiles", tiles, Call("tiles", GetTilesId, Box("tiles-box"),
                Literal(new PrimitiveTypeInfo { type = MemberKind.Vector2Int, required = true }, JObject.FromObject(new
                {
                    x = -1,
                    y = 2
                }))));
            // GetTiles<OtherTile>(Box(0, 0, None).Translate(-8, -17)): the background tile at (2, 3).
            var otherTiles = new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true },
            };
            var typedTiles = (CallFunctionPointer)Call("other-tiles", GetTilesId, new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                callSiteId = "other-tiles-translate",
                memberId = NeoCellPatternRuntime.TranslateId,
                receiver = CallReceiver.Instance(Box("other-tiles-box")),
                args = new Pointer[]
                {
                    Literal(new PrimitiveTypeInfo { type = MemberKind.Vector2Int, required = true }, JObject.FromObject(new { x = -8, y = -17 })),
                },
            });
            typedTiles.typeArguments = new TypeInfo[] { new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true } };
            data.members["object-other-tiles-getter"] = Getter("object-other-tiles-getter", "OtherTiles", otherTiles, typedTiles);
            data.classes[ObjectClassId].schema["Here"] = "object-here-getter";
            data.classes[ObjectClassId].schema["Floor"] = "object-floor-getter";
            data.classes[ObjectClassId].schema["Tiles"] = "object-tiles-getter";
            data.classes[ObjectClassId].schema["OtherTiles"] = "object-other-tiles-getter";
            return data;

            static ValuePointer Literal(TypeInfo typeInfo, JToken value) => new()
            {
                type = PointerKind.Value,
                value = new Value { typeInfo = typeInfo, value = value },
            };
            static Pointer Box(string site) => NeoCellPatternRuntimeTests.StaticCall(site, NeoCellPatternRuntimeTests.BoxId,
                NeoCellPatternRuntimeTests.Int(0),
                NeoCellPatternRuntimeTests.Int(0),
                NeoCellPatternRuntimeTests.Excluding(NeoCellPatternRuntimeTests.NoneOptionId));
            static Pointer Call(string site, string queryId, params Pointer[] args) => new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                callSiteId = site,
                memberId = queryId,
                receiver = CallReceiver.Instance(new VariablePointer { type = PointerKind.Variable, variableId = "__this__" }),
                args = args,
            };
            static NSPropertyMember Getter(string id, string name, TypeInfo type, Pointer result) => new()
            {
                id = id,
                projectId = "project-a",
                name = name,
                kind = MemberKind.NSProperty,
                returnTypeInfo = type,
                getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = type,
                    instructions = new Instruction[] { new ReturnInstruction { type = InstructionKind.Return, pointer = type is CollectionTypeInfo list ? CollectQuery(result, list.entryTypeInfo) : result } },
                },
            };
        }

        private static ProjectData BuildSequenceGridGetterProjectData()
        {
            ProjectData data = BuildGridGetterProjectData();
            var property = (NSPropertyMember)data.members["object-here-getter"];
            TypeInfo element = property.returnTypeInfo;
            Pointer query = ((ReturnInstruction)property.getter!.instructions[0]).pointer!;
            property.returnTypeInfo = new InterfaceTypeInfo
            {
                type = MemberKind.Interface,
                required = true,
                interfaceId = NeoSequenceContract.Enumerable,
                typeArguments = new() { [NeoSequenceContract.EnumerableElement] = element }
            };
            property.getter.typeInfo = property.returnTypeInfo;
            property.getter.generator = new GeneratorBody { kind = "enumerable", elementType = element };
            property.getter.instructions = new Instruction[]
            {
                new YieldReturnInstruction { type = InstructionKind.YieldReturn, yields = true, pointer = query },
                new YieldReturnInstruction { type = InstructionKind.YieldReturn, yields = true, pointer = query },
            };
            return data;
        }

        [TestCase("cell")]
        [TestCase("placement")]
        [TestCase("index")]
        [TestCase("all")]
        public void SequenceGridReadsInvalidateOnlyAfterConsumptionAndNeverRevive(string change)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSequenceGridGetterProjectData());
            RegisterGridGetterContent(client);
            var view = TestGridGetterView.Resolve(client, "shop-1");
            int changes = 0;
            IDisposable watch = view.OnSequenceChanged((_, _) => changes++);
            var context = client.CreateGetterContext(NeoValueOwnership.Asset);
            var cursor = ((NSGetterEvaluator.ScriptSequence)view.Sequence!).GetEnumerator(context);
            void Invalidate()
            {
                if (change == "index")
                    client.InvalidateGetterMemoForGrid("town-grid");
                else if (change == "all")
                    client.InvalidateGetterMemo();
                else
                    client.ScriptGridQueries.NotifyChanged(new NeoTileGridChangedArgs("town-grid",
                    objectLayers: new[] { new NeoObjectLayerChangedArgs(ObjectsLayerClassId,
                        Array.Empty<NeoObjectInstanceId>(),
                        change == "placement" ? new NeoObjectInstanceId[] { "shop-1" } : Array.Empty<NeoObjectInstanceId>(),
                        change == "cell" ? new[] { new Vector2Int(10, 20) } : Array.Empty<Vector2Int>(),
                        NeoTileGridChangeSourceKind.Direct, null) }));
            }
            if (change != "all")
            {
                Invalidate();
                Assert.That(changes, Is.Zero, "Creating a factory does not query the grid.");
            }
            Assert.That(cursor.MoveNext(context), Is.True);
            Invalidate();
            Assert.That(changes, Is.EqualTo(1));
            watch.Dispose();
            watch = view.OnSequenceChanged((_, _) => changes++);
            _ = view.Sequence;
            Assert.That(cursor.MoveNext(context), Is.True);
            if (change != "all")
            {
                Invalidate();
                Assert.That(changes, Is.EqualTo(1), "Resubscribing cannot revive the old cursor.");
            }
            watch.Dispose();
        }

        [Test]
        public void SequenceCreatedDuringPendingGridChangesCannotKeepAnOwner()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSequenceGridGetterProjectData());
            RegisterGridGetterContent(client);
            var view = TestGridGetterView.Resolve(client, "shop-1");
            int changes = 0;
            using var watch = view.OnSequenceChanged((_, _) => changes++);
            client.BeginGridChange();
            NSGetterEvaluator.ScriptSequence sequence;
            try
            {
                sequence = (NSGetterEvaluator.ScriptSequence)view.Sequence!;
            }
            finally
            {
                client.EndGridChange();
            }
            var context = client.CreateGetterContext(NeoValueOwnership.Asset);
            var cursor = sequence.GetEnumerator(context);
            Assert.That(cursor.MoveNext(context), Is.True);
            Assert.That(changes, Is.EqualTo(1), "The next evaluation flushes the queued retirement notification.");
            client.InvalidateGetterMemoForGrid("town-grid");
            Assert.That(changes, Is.EqualTo(1), "The ownerless cursor cannot attach grid dependencies.");
        }

        [Test]
        public void LazyGridReadSharesTheIndexOfItsNestedGetter()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildGridGetterProjectData());
            var grid = RegisterGridGetterContent(client);
            NeoClient.GetterMemoKey Key(string member) =>
                new(NeoValueOwnership.Save, "shop-1", member, NeoValueOwnership.Save);
            var outer = client.BeginGetterReadCapture();
            var inner = client.BeginGetterReadCapture();
            client.NoteGridLayerRead(grid, ObjectsLayerClassId, tile: false);
            client.MemoizeGetter(Key("object-here-getter"), 1, null, client.EndGetterReadCapture(inner));
            var group = client.MemoizeSequenceReads(Key("object-floor-getter"),
                client.EndGetterReadCapture(outer), Array.Empty<Instruction>())!;
            Assert.IsNull(group.Entries.Single().deps);
            client.ActiveSequenceOwners = new[] { group };
            try
            {
                client.NoteGridLayerRead(grid, BackgroundLayerClassId, tile: true);
            }
            finally
            {
                client.ActiveSequenceOwners = null;
            }
            Assert.That(group.Entries.Single().gridReads!.Count, Is.EqualTo(2));
            client.InvalidateGetterMemoForGrid("town-grid");
            Assert.IsFalse(group.Live);
        }

        [Test]
        public void VerifiedGetterStartsRespectingPendingGridChangesWhenAnInputFirstReadsTheGrid()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildGridGetterProjectData());
            var grid = RegisterGridGetterContent(client);
            NeoClient.GetterMemoKey Key(string member) =>
                new(NeoValueOwnership.Save, "shop-1", member, NeoValueOwnership.Save);
            var input = Key("object-here-getter");
            var reader = Key("object-floor-getter");

            void Evaluate(bool readGrid)
            {
                var frame = client.BeginGetterReadCapture();
                client.NoteRowRead("source");
                if (readGrid)
                    client.NoteGridLayerRead(grid, ObjectsLayerClassId, tile: false);
                client.MemoizeGetter(input, 1, null, client.EndGetterReadCapture(frame));
            }

            var outer = client.BeginGetterReadCapture();
            Evaluate(false);
            client.MemoizeGetter(reader, 2, null, client.EndGetterReadCapture(outer));
            client.InvalidateGetterMemoForRow("source");
            Evaluate(true);
            var held = client.FindMemoizedGetter(reader);
            Assert.IsNotNull(held);
            client.BeginGridChange();
            try
            {
                Assert.IsFalse(client.HoldsCurrentReads(held!));
                Assert.IsNull(client.FindMemoizedGetter(reader));
            }
            finally
            {
                client.EndGridChange();
            }
        }

        [Test]
        public void DisposingOneClientReleasesRowMemosWhileTheProjectStaysLive()
        {
            var data = BuildGridGetterProjectData();
            ((ObjectMemberValue)data.values["class-backed-placement"]).tileSize = new[] { 4, 4 };
            using var sibling = NeoTestSaveStack.ClientFromSchema(data);
            const string id = "class-backed-placement-cell";
            static object? Read(NeoClient owner, string key) => NSGetterEvaluator.UnwrapRow(owner.ResolveValueRow(key)!,
                owner.CreateGetterContext(NeoValueOwnership.Asset), NeoValueOwnership.Asset, owner.ValueNode(key));

            // Repeated vector reads memoize the client's row cache on the shared value's node.
            var otherView = Read(sibling, id);
            Assert.AreSame(otherView, Read(sibling, id));
            var closed = WeakLifetime.OnTemporaryStack(() =>
            {
                using var client = NeoTestSaveStack.ClientFromSchema(data);
                var grid = RegisterGridGetterContent(client);
                var tile = grid.GetTile(new Vector2Int(2, 3))!;
                Assert.IsNotNull(Read(client, tile.valueId!));
                Assert.AreSame(Read(client, id), Read(client, id));
                var node = client.ValueNode(id)!;
                Assert.IsNotNull(node.unwrapMemo);
                client.Dispose();
                Assert.IsNull(node.unwrapMemo);
                return new WeakReference(client);
            });
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.IsFalse(closed.IsAlive);
            Assert.IsNotNull(sibling.ValueNode(id)!.unwrapMemo);
            Assert.AreSame(otherView, Read(sibling, id));
        }

        [TestCase(NeoValueOwnership.Save)]
        [TestCase(NeoValueOwnership.Session)]
        public void ScriptConvertAllBeforeRenderingUsesTheGameplayStore(NeoValueOwnership store)
        {
            var data = BuildGridGetterProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            data.internalRecordRelations["wet-import"] = Relation("wet-import",
                InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer",
                InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.ScriptGridQueries.RegisterFactories(new Dictionary<string, Func<NeoClient, string, INeoTileGridContent>>
            {
                [GridClassId] = (c, id) =>
                {
                    var primitive = NeoReadOnlyTileGridPrimitive.Resolve(c, id,
                        BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
                    return new TestTileGridContent(primitive, new[] {
                        primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId, OtherTileClassId })
                    });
                },
            });
            TypeInfo[] types = {
                new ClassTypeInfo { type = MemberKind.Class, classId = TileClassId, required = true },
                new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true },
            };
            object? Convert(NeoValueOwnership scope)
            {
                var ctx = client.CreateGetterContext(scope);
                var layer = NeoWorldLayerRuntime.ResolveGridLayer("town-grid", BackgroundLayerClassId, ctx);
                return NeoWorldLayerRuntime.Invoke((true, false, "ConvertAll"), layer, Array.Empty<object?>(), types, ctx, null, null);
            }
            Assert.Throws<InvalidOperationException>(() => Convert(NeoValueOwnership.Asset));
            Assert.AreEqual(3L, Convert(store));
            Assert.AreEqual(0L, Convert(store));
            Assert.Throws<InvalidOperationException>(() => Convert(NeoValueOwnership.Asset));
            const string id = "class-backed-placement";
            Assert.AreEqual(OtherTileClassId, client.ResolveValueRow(id)?.classId);
            using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: client.SerializeSaveData());
            Assert.AreEqual(store == NeoValueOwnership.Save ? OtherTileClassId : TileClassId, loaded.ResolveValueRow(id)?.classId);
        }

        [TestCase(NeoMemberStorage.Save)]
        [TestCase(NeoMemberStorage.Session)]
        [TestCase(NeoMemberStorage.Immutable)]
        public void LinkConvertAllUsesTilesStorageEvenOnAnImmutableWrapper(NeoMemberStorage storage)
        {
            var data = BuildGridGetterProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            data.classes[TileLayerLinkClassId].allowedStorage = NeoMemberStorage.Immutable;
            data.members["tile-layer-link-tiles-member"].Storage = storage;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            RegisterGridGetterContent(client);
            var node = (NeoMemberClass)NeoMember.Create(client,
                new ClassMember { id = "asset-link-view", kind = MemberKind.Class, DeclaredClassId = TileLayerLinkClassId }, "background-link");
            var link = new TestTileLayerLink(client, node);
            Assert.IsTrue(link.IsReadOnly);
            TypeInfo[] types = {
                new ClassTypeInfo { type = MemberKind.Class, classId = TileClassId, required = true },
                new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true },
            };
            var query = client.ScriptGridQueries.LayerOperations(link, true, true);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            Assert.IsTrue(NeoWorldLayerRuntime.TryInvoke("system_e466139b-c531-47c5-98ff-a109900835c1", link, Array.Empty<object?>(), types, ctx, out var count));
            var expected = storage == NeoMemberStorage.Immutable ? 0 : 1;
            Assert.AreEqual(expected, count);
            const string id = "class-backed-placement";
            Assert.AreEqual(storage == NeoMemberStorage.Save, client.saveValues.ContainsKey(id));
            Assert.AreEqual(expected == 1 ? OtherTileClassId : TileClassId, client.ResolveValueRow(id)!.classId);
            Array.Reverse(types);
            Assert.AreEqual(expected, query.ConvertAll(types));
            Assert.AreEqual(TileClassId, client.ResolveValueRow(id)!.classId);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void ConvertAllOnALinkUsesItsOwnTilesAndSkipsImmutableWinners(bool rectangle, bool pattern)
        {
            var data = BuildGridGetterProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "background-link", "blocked-path-link" };
            var dry = (ObjectMemberValue)data.values["class-backed-placement"];
            var cover = (ObjectMemberValue)data.values["blocked-path-placement"];
            if (rectangle)
                dry.tileSize = new[] { 2, 1 };
            if (rectangle || pattern)
                cover.tileSize = new[] { 1, 2 };
            cover.tilePlacedAt = 500;
            dry.tilePlacedAt = 100;
            ((Vector2MemberValue)data.values["blocked-path-cell"]).value = new NeoVector2Value { x = 2, y = 3 };
            var locked = (ListMember)data.members["tile-layer-link-tiles-member"].ShallowClone();
            locked.id = "locked-tiles";
            locked.Storage = NeoMemberStorage.Immutable;
            data.members[locked.id] = locked;
            data.classes["locked-link"] = new NeoSchemaClass
            {
                id = "locked-link",
                extendsClassId = TileLayerLinkClassId,
                schema = new Dictionary<string, string> { ["Tiles"] = locked.id },
            };
            ((ObjectMemberValue)data.values["blocked-path-link"]).classId = "locked-link";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var content = RegisterGridGetterContent(client);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            var cell = new Vector2Int(2, 3);
            TypeInfo[] types = {
                new ClassTypeInfo { type = MemberKind.Class, classId = TileClassId, required = true },
                new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true },
            };
            var layer = new NeoLayerQuery(client, new NeoWorldLayerRuntime.LayerView(content.Primitive, BackgroundLayerClassId), true, false, ctx);
            TestTileLayerLink Link(string id) => new(client, (NeoMemberClass)NeoMember.CreateWritable(client,
                new ClassMember { id = "link", kind = MemberKind.Class, DeclaredClassId = TileLayerLinkClassId }, id, NeoValueOwnership.Save), false);
            var link = Link("background-link");
            var query = client.ScriptGridQueries.LayerOperations(link, true, true);
            var blocked = client.ScriptGridQueries.LayerOperations(Link("blocked-path-link"), true, true);
            var center = NeoCellPatternRuntimeTests.Construct(client, Vector2Int.zero, Vector2Int.zero);
            Assert.AreEqual(0, blocked.ConvertAll(types));
            Assert.AreEqual(0, layer.ConvertPattern(center, cell, types));
            Assert.AreEqual(rectangle ? 1 : 0, layer.ConvertAll(types));
            Assert.AreEqual(1, pattern ? query.ConvertPattern(center, cell, types) : query.ConvertAll(types));
            Assert.AreEqual(0, query.ConvertAll(types));
            Assert.AreEqual(TileClassId, content.GetTile(cell)!.classId);
            Assert.IsFalse(client.saveValues.ContainsKey(cover.id));
            Array.Reverse(types);
            Assert.IsTrue(NeoWorldLayerRuntime.TryInvoke("system_e466139b-c531-47c5-98ff-a109900835c1", link, Array.Empty<object?>(), types, ctx, out var count));
            Assert.AreEqual(rectangle ? 2L : 1L, count);
        }

        [Test]
        public void ConvertAllPreservesIdentityAndInvalidatesOnlyChangedTileQueries()
        {
            var data = BuildGridGetterProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            data.internalRecordRelations["wet-import"] = Relation("wet-import",
                InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer",
                InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = RegisterGridGetterContent(client);
            var view = TestGridGetterView.Resolve(client, "shop-1");
            var heard = new List<int>();
            var other = new List<int>();
            using var watcher = view.OnOtherTilesChanged((count, _) => heard.Add(count));
            using var unaffected = view.OnTilesChanged((count, _) => other.Add(count));
            var cell = new Vector2Int(2, 3);
            string id = grid.GetTile(cell)!.valueId!;
            var query = new NeoLayerQuery(client, new NeoWorldLayerRuntime.LayerView(grid.Primitive, BackgroundLayerClassId),
                true, false, client.CreateGetterContext(NeoValueOwnership.Save));
            TypeInfo[] types = {
                new ClassTypeInfo { type = MemberKind.Class, classId = TileClassId, required = true },
                new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true },
            };
            object pattern = NeoCellPatternRuntimeTests.Construct(client, new Vector2Int(-1, 2),
                Vector2Int.up, new Vector2Int(-1, 2));
            Assert.AreEqual(1, query.ConvertPattern(pattern, new Vector2Int(3, 1), types));
            Assert.AreEqual(0, query.ConvertPattern(pattern, new Vector2Int(3, 1), types));
            Assert.AreEqual(id, grid.GetTile(cell)!.valueId);
            CollectionAssert.AreEqual(new[] { 1 }, heard);
            Array.Reverse(types);
            Assert.AreEqual(1, query.ConvertAll(types));
            CollectionAssert.AreEqual(new[] { 1, 0 }, heard);
            Assert.IsEmpty(other);
            Array.Reverse(types);
            int notifications = 0;
            using var subscription = grid.Primitive.OnChanged(change =>
            {
                notifications++;
                Assert.AreEqual(3, change.TileLayers.Single().ChangedCells.Distinct().Count());
            });
            Assert.AreEqual(3, query.ConvertAll(types));
            Assert.AreEqual(0, query.ConvertAll(types));
            Assert.AreEqual(1, notifications);
            using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: client.SerializeSaveData());
            Assert.AreEqual(OtherTileClassId, loaded.ResolveValueRow(id)!.classId);
            Assert.AreEqual(id, RegisterGridGetterContent(loaded).GetTile(cell)!.valueId);
        }

        private sealed class CountConversions : NeoTileGridLifecycle
        {
            public int Count;
            public int RejectAt;
            public bool Unexpected;
            public Vector2Int RejectedCell;
            public override void BeforeConvertTile(NeoTileConvertContext context)
            {
                if (++Count != RejectAt)
                    return;
                RejectedCell = context.Cell;
                if (Unexpected)
                    throw new InvalidOperationException("Hook failed");
                throw new NeoPlacementValidationException("blocked", "This tile is blocked.");
            }
        }

        [TestCase(0, false)]
        [TestCase(1, false)]
        [TestCase(2, false)]
        [TestCase(2, true)]
        public void ConvertAllOnGeneratedLayerHonorsPermissionsAndInvokesLifecycleForEachChange(int rejectAt, bool unexpected)
        {
            var data = BuildGridGetterProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            data.internalRecordRelations["wet-import"] = Relation("wet-import",
                InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer",
                InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var allowed = new[] { TileClassId, OtherTileClassId };
            var layer = grid.BindWritableTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, allowed);
            var read = grid.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, allowed);
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(grid, new[] { layer }));
            var hooks = new CountConversions { RejectAt = rejectAt, Unexpected = unexpected };
            grid.Lifecycle = hooks;
            TypeInfo[] types = {
                new ClassTypeInfo { type = MemberKind.Class, classId = TileClassId, required = true },
                new ClassTypeInfo { type = MemberKind.Class, classId = OtherTileClassId, required = true },
            };
            Assert.Throws<InvalidOperationException>(() => client.ScriptGridQueries.LayerOperations(read, true, false).ConvertAll(types));
            var query = client.ScriptGridQueries.LayerOperations(layer, true, false);
            int events = 0;
            var changed = new List<Vector2Int>();
            using var subscription = layer.OnChanged(change =>
            {
                events++;
                changed.AddRange(change.ChangedCells);
            });
            if (unexpected)
            {
                Assert.AreEqual("Hook failed", Assert.Throws<InvalidOperationException>(() => query.ConvertAll(types))!.Message);
                Assert.AreEqual(0, events);
                Assert.AreEqual(3, query.ConvertAll(types));
                return;
            }
            int expected = rejectAt == 0 ? 3 : 2;
            Assert.AreEqual(expected, query.ConvertAll(types));
            Assert.AreEqual(3, hooks.Count);
            Assert.AreEqual(1, events);
            Assert.AreEqual(expected, changed.Distinct().Count());
            if (rejectAt != 0)
            {
                CollectionAssert.DoesNotContain(changed, hooks.RejectedCell);
                Assert.AreEqual(TileClassId, client.ResolveValueRow(layer.GetTile(hooks.RejectedCell)!.valueId!)!.classId);
                Assert.AreEqual(1, query.ConvertAll(types));
            }
            Assert.AreEqual(0, query.ConvertAll(types));
        }

        private static INeoTileGridContent RegisterGridGetterContent(NeoClient client)
        {
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var content = new TestTileGridContent(primitive,
                new[] { primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId }) },
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) });
            client.ScriptGridQueries.RegisterContent(content);
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            return content;
        }

        /// <summary>A generated object view over <see cref="BuildGridGetterProjectData"/>'s computed members.</summary>
        private sealed class TestGridGetterView : NeoGeneratedClassValue
        {
            private static readonly NeoField<int> Here = new("Here");
            private static readonly NeoField<int> Tiles = new("Tiles");
            private static readonly NeoField<int> OtherTiles = new("OtherTiles");

            private TestGridGetterView(NeoClient client, NeoMemberClass node)
                : base(client, node, ObjectClassId)
            {
            }

            internal static TestGridGetterView Resolve(NeoClient client, string valueId) =>
                (TestGridGetterView)NeoGeneratedTypesSupport.ResolveClassValue(client, valueId,
                    new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
                    {
                        [ObjectClassId] = (factoryClient, node) => new TestGridGetterView(factoryClient, node),
                    },
                    new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;

            internal object? Floor => Compute("Floor");
            internal object? Sequence => Compute("Here");
            internal IDisposable OnSequenceChanged(Action<object?, NeoChangeSource> handler) =>
                WatchField(new NeoField<object?>("Here"), handler, () => Sequence);


            internal IDisposable OnHereChanged(Action<int, NeoChangeSource> handler) =>
                WatchField(Here, handler, () => ((object?[])Compute("Here")!).Length);

            internal IDisposable OnTilesChanged(Action<int, NeoChangeSource> handler) =>
                WatchField(Tiles, handler, () => ((object?[])Compute("Tiles")!).Length);

            internal IDisposable OnOtherTilesChanged(Action<int, NeoChangeSource> handler) =>
                WatchField(OtherTiles, handler, () => ((object?[])Compute("OtherTiles")!).Length);

            private object? Compute(string key)
            {
                NSGetterResult result = ComputeProperty(key);
                if (!result.ok)
                    throw new InvalidOperationException(result.error);
                return result.value;
            }
        }

        [Test]
        public void NeoScriptGridQueryLeavesAnUnrelatedPendingListPending()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes["root-class"].schema["Log"] = "log-member";
            data.members["log-member"] = new ListMember { id = "log-member", name = "Log", kind = MemberKind.List, entryMemberId = "log-entry-member" };
            data.members["log-entry-member"] = new StringMember { id = "log-entry-member", name = "Entry", kind = MemberKind.String };
            ((ObjectMemberValue)data.values["root-save-value"]).value["Log"] = "log";
            data.values["log"] = new ArrayMemberValue { id = "log", value = Array.Empty<string>() };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            int logCommits = 0;
            client.OnWritableValuesPublished += (_, plan) =>
            {
                if (plan.Rows.ContainsKey((NeoValueOwnership.Save, "log")))
                    logCommits++;
            };
            var stringType = new PrimitiveTypeInfo { type = MemberKind.String, required = true };
            var add = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[]
                {
                    new CollectionCallInstruction
                    {
                        type = InstructionKind.CollectionCall,
                        target = new WriteTarget
                        {
                            // Save.Log
                            pointer = new KeyOfPointer
                            {
                                type = PointerKind.KeyOf,
                                keyOf = new KeyOf
                                {
                                    pointer = new ReferencePointer { type = PointerKind.Reference, valueId = "root-save-value" },
                                    key = new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = stringType, value = new JValue("Log") } },
                                },
                            },
                            typeInfo = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = stringType },
                            writability = WritabilityKind.Save,
                        },
                        mutation = CollectionMutationKind.Add,
                        args = new Pointer[] { new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = stringType, value = new JValue("x") } } },
                    },
                },
            };

            // One execution that alternates Log.Add with grid queries.
            client.EnterScriptWrites();
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    NeoScriptExecutor.Execute(client, add, new Dictionary<string, object?>(), ctx);
                    Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_df1c2d06-eeec-5340-addc-740f3668c9e4", receiver,
                        Array.Empty<object?>(), null, ctx, out object? cell));
                    Assert.AreEqual(new Vector2Int(10, 20), NeoGeneratedTypesSupport.ReadVector2IntValue(cell));
                }
            }
            finally
            {
                client.ExitScriptWrites();
            }

            Assert.AreEqual(1, logCommits, "A grid query must not store a pending list no layer index reads.");
            Assert.AreEqual(3, ((ArrayMemberValue)client.saveValues["log"]).value!.Length);
        }

        [Test]
        public void NeoScriptGridQuery_ReResolvesAHeldPlacementWhenItsLayerIndexIsDropped()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            client.ScriptGridQueries.RegisterContent(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            Assert.AreEqual(new Vector2Int(10, 20), GetCell());

            // A plan's subscribers run after the lookup cache drops the layer's
            // index and before the grid change reaches the queries.
            Vector2Int? published = null;
            client.OnWritableValuesPublished += (_, _) => published = GetCell();
            client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[]
            {
                new Vector3MemberValue { id = "shop-1-position", value = new NeoVector3Value { x = 11, y = 20 } },
            });
            Assert.AreEqual(new Vector2Int(11, 20), published);

            Vector2Int GetCell()
            {
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_df1c2d06-eeec-5340-addc-740f3668c9e4", receiver,
                    Array.Empty<object?>(), null, ctx, out object? cell));
                return NeoGeneratedTypesSupport.ReadVector2IntValue(cell)!.Value;
            }
        }

        [Test]
        public void NeoScriptGridQuery_ReadsReplacementContentRegisteredForItsGrid()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            client.ScriptGridQueries.RegisterContent(Content(client));
            client.ScriptGridQueries.Bind("shop-1", "town-grid", ObjectsLayerClassId, "shop-1");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object? receiver = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            Assert.AreEqual(new Vector2Int(10, 20), GetCell());

            ProjectData moved = BuildClassBackedTileGridProjectData();
            moved.values["shop-1-position"] = new Vector3MemberValue
            {
                id = "shop-1-position",
                value = new NeoVector3Value { x = 12, y = 20 },
            };
            using var replacement = NeoTestSaveStack.ClientFromSchema(moved);
            client.ScriptGridQueries.RegisterContent(Content(replacement));
            Assert.AreEqual(new Vector2Int(10, 20), GetCell(), "Cell reads this object's local Position, independently of registered content.");

            static TestTileGridContent Content(NeoClient owner)
            {
                var primitive = NeoReadOnlyTileGridPrimitive.Resolve(owner, "town-grid",
                    BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
                return new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                    new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) });
            }

            Vector2Int GetCell()
            {
                Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_df1c2d06-eeec-5340-addc-740f3668c9e4", receiver,
                    Array.Empty<object?>(), null, ctx, out object? cell));
                return NeoGeneratedTypesSupport.ReadVector2IntValue(cell)!.Value;
            }
        }

        [Test]
        public void NeoScriptGridQuery_WhereEnumeratesIndependentQueryResults()
        {
            var data = BuildCellPatternTileGridProjectData();
            data.members[GetObjectsId] = GridQuery(GetObjectsId, "GetObjects", new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = ObjectClassId, required = true },
            });
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.ScriptGridQueries.RegisterFactories(new Dictionary<string, Func<NeoClient, string, INeoTileGridContent>>
            {
                [GridClassId] = (c, id) =>
                {
                    var primitive = NeoReadOnlyTileGridPrimitive.Resolve(c, id,
                        BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
                    return new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                        new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) });
                },
            });
            // One object per cell: shop-1 sits at (10, 20), its neighbors beside it.
            foreach ((string id, int x) in new[] { ("shop-2", 11), ("shop-3", 9) })
            {
                client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[]
                {
                    new Vector3MemberValue { id = id + "-position", value = new NeoVector3Value { x = x, y = 20, z = 0 } },
                    new Vector2MemberValue { id = id + "-origin-cell", value = new NeoVector2Value() },
                    new ObjectMemberValue { id = id + "-origin", classId = PlacementTileClassId, containerId = id + "-placement-tiles",
                        value = new Dictionary<string, string> { ["Cell"] = id + "-origin-cell" } },
                    new ArrayMemberValue { id = id + "-placement-tiles", value = new[] { id + "-origin" } },
                    new ObjectMemberValue { id = id, classId = ObjectClassId, containerId = "objects-link-objects",
                        value = new Dictionary<string, string> { ["Position"] = id + "-position", ["PlacementTiles"] = id + "-placement-tiles" } },
                });
            }
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            var scope = new NeoScriptScope(2);
            scope["self"] = NSGetterEvaluator.UnwrapRow(client.ResolveValueRow("shop-1")!, ctx, NeoValueOwnership.Asset);
            scope["cells"] = NeoMemberNSFunction.GetOrCreateStatic(client, NeoCellPatternRuntimeTests.BoxId)
                .InvokeStatic(1, null, NeoCellPatternRuntimeTests.NoneOptionId);
            static VariablePointer Variable(string id) => new()
            {
                type = PointerKind.Variable,
                variableId = id
            };
            static Pointer Where(string predicate, string other = "self") => new FunctionPointer
            {
                type = PointerKind.Function,
                function = new WhereFunction
                {
                    type = FunctionKind.Where,
                    info = new FunctionCollectionBoolInfo
                    {
                        collectionPointer = EnumerableQuery(new CallFunctionPointer
                        {
                            type = PointerKind.CallFunction,
                            callSiteId = "query-" + predicate + other,
                            memberId = "system_f5ca386c-990c-54a1-8473-2d49d2cd887d",
                            receiver = CallReceiver.Instance(Variable("self")),
                            args = new Pointer[] { Variable("cells") },
                        }),
                        function = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            parameters = new[] { new Variable { id = "entry", pointer = Variable("entry") } },
                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true },
                            instructions = new Instruction[]
                            {
                                new ReturnInstruction
                                {
                                    type = InstructionKind.Return,
                                    pointer = new OperationPointer
                                    {
                                        type = PointerKind.Operation,
                                        operation = new BooleanOperation
                                        {
                                            type = OperationKind.Boolean,
                                            expression = new BooleanExpression
                                            {
                                                condition = new Condition
                                                {
                                                    type = predicate,
                                                    operand1 = Variable("entry"),
                                                    operand2 = Variable(other),
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            };
            string?[] Ids(object? result) =>
                QueryValues(result, ctx).Select(entry => NSGetterEvaluator.FindRowIdByReference(entry, ctx)).ToArray();

            // Filtering consumes the lazy query without changing its other enumerations.
            object? others = NSGetterEvaluator.EvaluatePointer(Where(OperatorKind.DoesNotEqual), scope, ctx);
            CollectionAssert.AreEquivalent(new[] { "shop-2", "shop-3" }, Ids(others));
            object? self = NSGetterEvaluator.EvaluatePointer(Where(OperatorKind.EqualTo), scope, ctx);
            CollectionAssert.AreEqual(new[] { "shop-1" }, Ids(self));
            // Repeating the query produces an independent result.
            object? again = NSGetterEvaluator.EvaluatePointer(Where(OperatorKind.DoesNotEqual), scope, ctx);
            Assert.AreNotSame(others, again);
            CollectionAssert.AreEquivalent(new[] { "shop-2", "shop-3" }, Ids(others));
            CollectionAssert.AreEquivalent(new[] { "shop-2", "shop-3" }, Ids(again));
            CollectionAssert.AreEqual(new[] { "shop-1" }, Ids(self));
            // Keeping every entry returns the query array itself, which is
            // then the result's and never pooled again.
            object? all = NSGetterEvaluator.EvaluatePointer(Where(OperatorKind.EqualTo, "entry"), scope, ctx);
            NSGetterEvaluator.EvaluatePointer(Where(OperatorKind.DoesNotEqual), scope, ctx);
            NSGetterEvaluator.EvaluatePointer(Where(OperatorKind.EqualTo, "entry"), scope, ctx);
            CollectionAssert.AreEquivalent(new[] { "shop-1", "shop-2", "shop-3" }, Ids(all));
        }

        [Test]
        public void NeoScriptGridQuery_ResolvesVirtualAuthoredPlacementBeforeContentAccess()
        {
            var data = BuildClassBackedTileGridProjectData();
            using (var schemaClient = NeoTestSaveStack.ClientFromSchema(data))
            {
                var constructor = ConfigureSparseListConstructor(schemaClient, "virtual-objects-constructor",
                    ObjectLayerLinkClassId, "object-layer-link-objects-member", "Objects", ObjectClassId);
                var objectsMember = (ListMember)schemaClient.members[schemaClient.classes[ObjectLayerLinkClassId].schema["Objects"]];
                objectsMember.defaultValue!.init!.code = "[new Shop()]";
                var body = objectsMember.defaultValue.init.compiled!;
                ((ReturnInstruction)body.instructions[0]).pointer = new ListLiteralPointer
                {
                    type = PointerKind.ListLiteral,
                    typeInfo = (CollectionTypeInfo)body.typeInfo,
                    entries = new Pointer[] { new FunctionPointer
                    {
                        type = PointerKind.Function,
                        function = new ClassConstructorFunction
                        {
                            type = FunctionKind.ClassConstructor,
                            info = new FunctionClassConstructorInfo
                            {
                                schemaClassInfo = new ClassTypeInfo { type = MemberKind.Class, classId = ObjectClassId, required = true },
                                fields = Array.Empty<FunctionClassConstructorField>(),
                            },
                        },
                    } },
                };
                var link = (ObjectMemberValue)data.values["objects-link"];
                link.value!.Remove("Objects");
                link.instanceConstructorId = constructor.id;
                link.constructorArgs = new()
                {
                    [NeoClient.ConstructorParameterId(constructor, 0)] = "objects-link-objects"
                };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var owner = (ObjectMemberValue)client.values["objects-link"];
            var objects = (ArrayMemberValue)client.ResolveClassChildRow(owner, "Objects")!;
            string objectId = client.GetUnorderedListEntryIds(objects.id).Single();
            Assert.IsFalse(client.values.ContainsKey(objectId), "The receiver must be a virtual constructor-derived placement.");
            Assert.IsTrue(client.TryGetValueOwnership(objectId, out var ownership));
            Assert.AreEqual(NeoValueOwnership.Asset, ownership);
            client.ScriptGridQueries.RegisterFactories(new Dictionary<string, Func<NeoClient, string, INeoTileGridContent>>
            {
                [GridClassId] = (c, id) =>
                {
                    var primitive = NeoReadOnlyTileGridPrimitive.Resolve(c, id,
                        BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
                    return new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                        new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) });
                },
            });
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            Assert.IsTrue(client.TryGetValue(objectId, out ObjectMemberValue? row));
            object? receiver = NSGetterEvaluator.UnwrapRow(row!, ctx, NeoValueOwnership.Asset);
            Assert.IsTrue(client.ScriptGridQueries.TryInvoke("system_df1c2d06-eeec-5340-addc-740f3668c9e4", receiver,
                Array.Empty<object?>(), null, ctx, out object? cell));
            Assert.AreEqual(Vector2Int.zero, NeoGeneratedTypesSupport.ReadVector2IntValue(cell));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LayerSettingsUseDeclarationDefaultsBeneathExplicitOverrides(bool writable)
        {
            var data = BuildClassBackedTileGridProjectData();
            foreach (string id in new[] { "background-layer-name-member", "background-layer-description-member" })
            {
                var member = (StringMember)data.members[id];
                member.valueId = id + "-stored";
                data.values[member.valueId] = new StringMemberValue { id = member.valueId, value = "Wrong stored value" };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var layer = writable
                ? primitive.BindWritableTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId })
                : primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
            Assert.That(layer.Name, Is.EqualTo("Override Background"));
            Assert.That(layer.Description, Is.EqualTo("Default layer description"));
            if (writable)
            {
                layer.SetDescription("Saved override");
                Assert.That(layer.Description, Is.EqualTo("Saved override"));
                var rebound = primitive.BindWritableTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
                Assert.That(rebound.Description, Is.EqualTo("Saved override"));
                Assert.That(((StringMemberValue)data.values["background-layer-description-member-stored"]).value,
                    Is.EqualTo("Wrong stored value"));
            }
        }

        [Test]
        public void ClassDefaultIgnoresStoredDeclarationValueWithoutChangingStoredReads()
        {
            var data = BuildClassBackedTileGridProjectData();
            var declaration = new StringMember
            {
                id = "tile-default-name",
                name = "Name",
                kind = MemberKind.String,
                valueId = "stored-tile-name",
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase { value = "Grass" },
            };
            data.members[declaration.id] = declaration;
            data.classes[TileClassId].schema["Name"] = declaration.id;
            data.values[declaration.valueId] = new StringMemberValue
            {
                id = declaration.valueId,
                value = "",
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (owner, node) => new TestDefaultTile(owner, node),
            };
            var tile = (TestDefaultTile)NeoGeneratedTypesSupport.CreateReadOnlyClassDefault(client, TileClassId, factories);
            Assert.That(tile.Name, Is.EqualTo("Grass"));
            Assert.That(NeoGeneratedTypesSupport.CreateReadOnlyClassDefault(client, TileClassId, factories), Is.Not.Null);
            var stored = (NeoMemberString)NeoMember.Create(client, declaration, null);
            Assert.That(stored.Text, Is.EqualTo(""));
            Assert.That(tile.valueId, Is.Null);
            Assert.That(declaration.valueId, Is.EqualTo("stored-tile-name"));
        }

        private sealed class TestDefaultTile : NeoGeneratedClassValue
        {
            public TestDefaultTile(NeoClient client, NeoMemberClass node) : base(client, node, TileClassId) { }
            public string? Name => node.Get<NeoMemberString>("Name").Text;
        }

        private static ProjectData HalfOffsetProject()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[BackgroundLayerClassId].schema["TileOffset"] = "background-offset";
            data.members["background-offset"] = new Vector2Member
            {
                id = "background-offset",
                projectId = "project-a",
                name = "TileOffset",
                kind = MemberKind.Vector2,
                defaultValue = new Vector2MemberValueBase
                {
                    value = new NeoVector2Value { x = 0.5f, y = 0.5f }
                }
            };
            return data;
        }

        [UnityTest]
        public IEnumerator HalfOffsetCornersCoverOnlyOccupiedQuartersAcrossOrdersAndLiveEdits()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(HalfOffsetProject());
            var sprite = Sprite.Create(new Texture2D(16, 16), new Rect(0, 0, 16, 16), new Vector2(.5f, .5f), 16);
            var smart = new TestSmartTile();
            foreach (int order in new[] { 0, 2 })
            {
                var rule = new TestSmartTileRule { SortingOrder = order };
                foreach (var p in new[] { Vector2Int.right, Vector2Int.up, Vector2Int.one })
                    rule.Neighbors.Add(new TestSmartTileNeighbor { Cell = p });
                rule.Sprites.Add(sprite);
                smart.Rules.Add(rule);
            }

            var factories = BuildClassBackedReadOnlyFactories();
            factories[TileClassId] = (c, node) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                c, node, () => new TestTile(c, node) { SmartTile = smart });
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", factories, BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });
            var layer = grid.BindWritableTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
            var content = new TestTileGridContent(grid, new[] { layer });
            var go = new GameObject("Corner coverage");
            var origin = new Vector2Int(2, 3);
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);
                AssertCoverage(1);
                foreach (int mask in Enumerable.Range(0, 16))
                {
                    for (int i = 0; i < 4; i++)
                    {
                        var cell = origin + new Vector2Int(i % 2, i / 2);
                        if ((mask & (1 << i)) != 0)
                            Assert.IsTrue(layer.Place<TestTile>(cell).Ok);
                        else if (layer.GetTileProjection(cell) is { } old)
                            Assert.IsTrue(grid.TryRemove(old.InstanceId).Ok);
                    }
                    AssertCoverage(mask);
                }
                Assert.IsTrue(grid.TryRemove(layer.GetTileProjection(origin)!.InstanceId).Ok);
                var loading = renderer.RenderAsync(content, new NeoTileGridRenderOptions { MaxTilesPerFrame = 1 }).GetAwaiter();
                while (!loading.IsCompleted)
                    yield return null;
                loading.GetResult();
                AssertCoverage(14);
                Assert.IsTrue(renderer.TryClearTile(BackgroundLayerClassId, origin + Vector2Int.one));
                AssertCoverage(6);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(sprite);
            }

            void AssertCoverage(int mask)
            {
                var primary = go.GetComponentInChildren<Tilemap>();
                var maps = go.GetComponentsInChildren<Tilemap>();
                Assert.AreEqual(4, maps.Length);
                foreach (var map in maps)
                {
                    var culling = map.GetComponent<TilemapRenderer>();
                    Assert.AreEqual(TilemapRenderer.DetectChunkCullingBounds.Manual, culling.detectChunkCullingBounds, map.name);
                    Assert.AreEqual(new Vector3(0.5f, 0.5f, 0), culling.chunkCullingBounds, map.name);
                }
                for (int y = -1; y <= 1; y++)
                    for (int x = -1; x <= 1; x++)
                    {
                        int expected = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            int cx = x + i % 2;
                            int cy = y + i / 2;
                            if ((uint)cx < 2 && (uint)cy < 2 && (mask & (1 << (cx + cy * 2))) != 0)
                                expected |= 1 << i;
                        }
                        var anchor = (Vector3Int)(origin + new Vector2Int(x, y));
                        Assert.AreEqual((expected & 1) != 0, primary.HasTile(anchor), $"Logical cell {anchor}, mask {mask}");
                        foreach (int order in new[] { 0, 2 })
                        {
                            int covered = 0;
                            foreach (var map in maps)
                            {
                                if (map.GetComponent<TilemapRenderer>().sortingOrder != order)
                                    continue;
                                var output = map.GetSprite(anchor);
                                if (output == null)
                                    continue;
                                if (map != primary)
                                    Assert.AreEqual(Tile.ColliderType.None, map.GetColliderType(anchor));
                                if (output == sprite)
                                {
                                    covered = 15;
                                    continue;
                                }
                                var vertices = output.vertices;
                                var triangles = output.triangles;
                                for (int t = 0; t < triangles.Length; t += 3)
                                {
                                    var sum = vertices[triangles[t]] + vertices[triangles[t + 1]] + vertices[triangles[t + 2]];
                                    covered |= 1 << ((sum.x > 0 ? 1 : 0) + (sum.y > 0 ? 2 : 0));
                                }
                            }
                            Assert.AreEqual(expected, covered, $"Order {order}, anchor {anchor}, mask {mask}");
                        }
                    }
            }
        }

        [Test]
        public void HalfOffsetMixedLayerRefreshesWestConditionWhenPlainTileChanges()
        {
            var data = HalfOffsetProject();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            data.classes[SubTileClassId].extendsClassId = TileClassId;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var normal = CreateTestSprite("normal");
            var connected = CreateTestSprite("connected");
            var corner = SmartTileWithSelfNeighbor(normal, NeoSmartTileOptionIds.ConditionThis);
            var rule = (TestSmartTileRule)corner.Rules[0];
            rule.Neighbors.Add(new TestSmartTileNeighbor { Cell = Vector2Int.up });
            rule.Neighbors.Add(new TestSmartTileNeighbor { Cell = Vector2Int.one });
            var west = SmartTileWithInheritsClassNeighbor(connected, SubTileClassId);
            ((TestSmartTileNeighbor)west.Rules[0].Neighbors[0]).Cell = Vector2Int.left;
            var factories = BuildClassBackedReadOnlyFactories();
            factories[TileClassId] = (c, n) => new TestTile(c, n) { Sprite = normal, SmartTile = corner };
            factories[OtherTileClassId] = (c, n) => new TestTile(c, n) { Sprite = normal, SmartTile = west };
            factories[SubTileClassId] = (c, n) => new TestTile(c, n) { Sprite = normal };
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", factories, BuildClassBackedWritableFactories());
            var allowed = new[] { TileClassId, OtherTileClassId, SubTileClassId };
            var layer = grid.BindWritableTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, allowed);
            var go = new GameObject("Mixed corner rules");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                var right = grid.TrySet(BackgroundLayerClassId, Vector2Int.right, OtherTileClassId, allowed);
                Assert.IsTrue(right.Ok, right.Message);
                renderer.Render(new TestTileGridContent(grid, new[] { layer }));
                var map = go.GetComponentInChildren<Tilemap>();
                Assert.IsTrue(go.GetComponentsInChildren<Tilemap>().Any(m => m.name == "Smart tile perimeter"));
                Assert.AreSame(normal, map.GetSprite(Vector3Int.right));
                var zero = grid.TrySet(BackgroundLayerClassId, Vector2Int.zero, SubTileClassId, allowed);
                Assert.IsTrue(zero.Ok, zero.Message);
                Assert.AreSame(connected, map.GetSprite(Vector3Int.right));
                Assert.IsTrue(renderer.TryClearTile(BackgroundLayerClassId, Vector2Int.zero));
                Assert.AreSame(normal, map.GetSprite(Vector3Int.right));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(normal);
                DestroyTestSprite(connected);
            }
        }

        // Unity's Auto chunk bounds ignore the tile anchor, so offset layers
        // pad culling by the offset, the provider's padding and sprite overhang.
        [TestCase(null, null, 1f, 1f, 0f, 1f, 1f, true, 0.5f, 0.5f, TestName = "Class default offset pads by the offset")]
        [TestCase(-0.25f, 0.125f, 1f, 1f, 0f, 0.25f, 0.625f, true, 0.25f, 0.125f, TestName = "Signed override pads by its magnitude")]
        [TestCase(0.5f, 0.5f, 2f, 1f, 0f, 1f, 1f, true, 1f, 1f, TestName = "Oversized sprite adds its overhang")]
        [TestCase(0.5f, 0.5f, 1f, 2f, 0f, 1f, 1f, true, 1f, 1f, TestName = "Offset pads in grid cell units")]
        [TestCase(0.5f, -0.5f, 1f, 1f, 0.25f, 1f, 0f, true, 0.75f, 0.75f, TestName = "Provider padding is kept under the offset")]
        [TestCase(0f, 0f, 1f, 1f, 0f, 0.5f, 0.5f, false, 0f, 0f, TestName = "Zero offset keeps automatic culling")]
        public void TileOffsetShiftsOnlyTheAnchorAndPadsChunkCulling(
            float? x,
            float? y,
            float spriteUnits,
            float cellSize,
            float providerPadding,
            float anchorX,
            float anchorY,
            bool manual,
            float paddingX,
            float paddingY)
        {
            var data = HalfOffsetProject();
            if (x is { } ox && y is { } oy)
            {
                ((ObjectMemberValue)data.values["background-layer-override"]).value!["TileOffset"] = "offset";
                data.values["offset"] = new Vector2MemberValue
                {
                    id = "offset",
                    value = new NeoVector2Value { x = ox, y = oy }
                };
            }

            using var client = NeoTestSaveStack.ClientFromSchema(data);
            int pixels = (int)(16 * spriteUnits);
            var sprite = Sprite.Create(new Texture2D(pixels, pixels), new Rect(0, 0, pixels, pixels), new Vector2(.5f, .5f), 16);
            var factories = BuildClassBackedReadOnlyFactories(sprite);
            if (providerPadding > 0)
            {
                factories[BackgroundLayerClassId] = (c, node) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                    c, node, () => new TestPaddedTileLayer(c, node, providerPadding));
            }
            var go = new GameObject("Tile offset");
            try
            {
                var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                    client, "town-grid", factories, BuildClassBackedWritableFactories());
                var layer = primitive.BindReadOnlyTileLayer<NeoGeneratedTileLayerValue>(
                    BackgroundLayerClassId, new[] { TileClassId });
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.CellSize = cellSize;
                renderer.Render(new TestTileGridContent(primitive, new IReadOnlyNeoTileLayerRuntime[] { layer }));
                var map = go.GetComponentInChildren<Tilemap>();
                Assert.AreEqual(new Vector3(anchorX, anchorY, 0), map.tileAnchor);
                Assert.IsTrue(map.HasTile(new Vector3Int(2, 3, 0)));
                Assert.IsNotNull(layer.GetTile(new Vector2Int(2, 3)));
                Assert.AreEqual(Vector3.zero, map.transform.localPosition);
                var tilemapRenderer = map.GetComponent<TilemapRenderer>();
                Assert.AreEqual(
                    manual ? TilemapRenderer.DetectChunkCullingBounds.Manual : TilemapRenderer.DetectChunkCullingBounds.Auto,
                    tilemapRenderer.detectChunkCullingBounds);
                if (manual)
                    Assert.AreEqual(new Vector3(paddingX, paddingY, 0), tilemapRenderer.chunkCullingBounds);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(sprite);
            }
        }

        [Test]
        public void UnityGridWritesItsCellSizeOnlyWhenItDiffers()
        {
            var go = new GameObject("Grid cell size");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.CellSize = 2f;
                var grid = renderer.UnityGrid;
                Assert.IsTrue(grid.cellSize.Equals(new Vector3(2f, 2f, 0f)));

                var writes = UnityEditor.EditorUtility.GetDirtyCount(grid);
                Assert.AreSame(grid, renderer.UnityGrid);
                Assert.AreEqual(writes, UnityEditor.EditorUtility.GetDirtyCount(grid));

                // Vector3's == treats these two sizes as equal.
                renderer.CellSize = 2.000001f;
                Assert.IsTrue(renderer.UnityGrid.cellSize.Equals(new Vector3(2.000001f, 2.000001f, 0f)));
                Assert.Greater(UnityEditor.EditorUtility.GetDirtyCount(grid), writes);

                grid.cellSize = Vector3.one;
                Assert.IsTrue(renderer.UnityGrid.cellSize.Equals(new Vector3(2.000001f, 2.000001f, 0f)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void LiveEditOrderMapSharesOffsetLayerCullingWithSpriteOverhang()
        {
            var data = HalfOffsetProject();
            ((Vector2MemberValueBase)((Vector2Member)data.members["background-offset"]).defaultValue!).value =
                new NeoVector2Value { x = 0.25f, y = 0f };
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var unit = Sprite.Create(new Texture2D(16, 16), new Rect(0, 0, 16, 16), new Vector2(.5f, .5f), 16);
            var tall = Sprite.Create(new Texture2D(16, 48), new Rect(0, 0, 16, 48), new Vector2(.5f, .5f), 16);
            var smart = new TestSmartTile();
            smart.Rules.Add(new TestSmartTileRule { SortingOrder = 0, Sprites = { unit } });
            smart.Rules.Add(new TestSmartTileRule { SortingOrder = 2, Sprites = { tall } });
            // Only the other class is smart, so its order map appears on the live edit.
            var factories = BuildClassBackedReadOnlyFactories(unit);
            factories[OtherTileClassId] = (c, node) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                c, node, () => new TestTile(c, node) { Sprite = unit, SmartTile = smart });
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", factories, BuildClassBackedWritableFactories());
            var allowed = new[] { TileClassId, OtherTileClassId };
            var layer = grid.BindWritableTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, allowed);
            var go = new GameObject("Late order culling");
            try
            {
                go.AddComponent<NeoTileGridRenderer>().Render(new TestTileGridContent(grid, new[] { layer }));
                Assert.AreEqual(1, go.GetComponentsInChildren<Tilemap>().Length);

                Assert.IsTrue(grid.TrySet(BackgroundLayerClassId, new Vector2Int(5, 5), OtherTileClassId, allowed).Ok);
                var maps = go.GetComponentsInChildren<TilemapRenderer>();
                Assert.AreEqual(2, maps.Length);
                foreach (var map in maps)
                {
                    Assert.AreEqual(TilemapRenderer.DetectChunkCullingBounds.Manual, map.detectChunkCullingBounds, map.name);
                    Assert.AreEqual(new Vector3(0.25f, 1f, 0), map.chunkCullingBounds, map.name);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(unit);
                DestroyTestSprite(tall);
            }
        }

        [Test]
        public void SchemaNineClassBackedLayerResolvesClassDefaultTileWithoutDefinitionValue()
        {
            var data = BuildClassBackedTileGridProjectData();
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });

            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });
            var tile = layer.GetTileProjection(new Vector2Int(2, 3));

            Assert.NotNull(tile);
            Assert.IsInstanceOf<TestTile>(tile!.Info);
            Assert.AreEqual("class-backed-placement", tile.Info.valueId);
            Assert.AreEqual(TileClassId, ((TestTile)tile.Info).classId);
            Assert.AreEqual(BackgroundLayerClassId, layer.LayerClassId);
            Assert.AreEqual("background-layer-override", layer.LayerOverrideValueId);
            Assert.AreEqual("Override Background", layer.Name);
            Assert.AreEqual("Default layer description", layer.Description);
            Assert.AreEqual("background-layer-override", layer.valueId);
        }

        [Test]
        public void SchemaNineLayerWithoutOverrideUsesClassDefaults()
        {
            var data = BuildClassBackedTileGridProjectData();
            var backgroundLink = (ObjectMemberValue)data.values["background-link"];
            backgroundLink.value!.Remove("layerOverrideValueId");
            data.values.Remove("background-layer-override");
            data.values.Remove("background-layer-override-name");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });

            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            Assert.IsNull(layer.LayerOverrideValueId);
            Assert.IsNull(layer.valueId);
            Assert.AreEqual("Default Background", layer.Name);
            Assert.AreEqual("Default layer description", layer.Description);
        }

        [Test]
        public void SchemaTenConcreteLayerLinkInheritsTargetRelationWithoutLayerClassIdSidecar()
        {
            const string abstractLinkClassId = "abstract-tile-layer-link-class";
            var data = BuildClassBackedTileGridProjectData();
            data.classes[abstractLinkClassId] = new NeoSchemaClass
            {
                id = abstractLinkClassId,
                projectId = "project-a",
                name = "Abstract Tile Layer Link",
                schema = new Dictionary<string, string>(),
                extendsClassId = TileLayerLinkSystemBaseClassId,
                Modifier = NeoClassModifierKind.Abstract,
            };
            data.classes[TileLayerLinkClassId].extendsClassId = abstractLinkClassId;
            data.internalRecordRelations!["relation-link-target"].sourceRecordId =
                abstractLinkClassId;
            var backgroundLink = (ObjectMemberValue)data.values["background-link"];
            backgroundLink.value!.Remove("layerClassId");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });

            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            Assert.AreEqual(BackgroundLayerClassId, layer.LayerClassId);
            Assert.AreEqual("background-layer-override", layer.LayerOverrideValueId);
            Assert.NotNull(layer.GetTileProjection(new Vector2Int(2, 3)));
        }

        [Test]
        public void SchemaTenTargetLayerInheritsExpectedWorldKind()
        {
            const string tileLayerBaseClassId = "tile-layer-base-class";
            var data = BuildClassBackedTileGridProjectData();
            data.classes[tileLayerBaseClassId] = new NeoSchemaClass
            {
                id = tileLayerBaseClassId,
                projectId = "project-a",
                name = "Tile Layer Base",
                schema = new Dictionary<string, string>(),
                Modifier = NeoClassModifierKind.Abstract,
                system = JObject.FromObject(new { worldKind = "tileLayer" }),
            };
            data.classes[BackgroundLayerClassId].extendsClassId = tileLayerBaseClassId;
            data.classes[BackgroundLayerClassId].system = null;
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            Assert.AreEqual(BackgroundLayerClassId, layer.LayerClassId);
        }

        [Test]
        public void SchemaTenLayerClassIdPayloadKeyDoesNotOverrideTargetRelation()
        {
            var data = BuildClassBackedTileGridProjectData();
            var backgroundLink = (ObjectMemberValue)data.values["background-link"];
            backgroundLink.value!["layerClassId"] = ObjectsLayerClassId;
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            Assert.AreEqual(BackgroundLayerClassId, layer.LayerClassId);
        }

        [Test]
        public void SchemaTenObjectGridLinkUsesRelationWithoutLayerClassIdSidecar()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["objects-link"]).value!
                .Remove("layerClassId");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var layer = primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });

            Assert.AreEqual(ObjectsLayerClassId, layer.LayerClassId);
            Assert.AreEqual(1, layer.GetObjectProjections().Count);
        }

        [Test]
        public void SchemaTenObjectCarriedTileLinkUsesRelationWithoutLayerClassIdSidecar()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["shop-floor-link"]).value!
                .Remove("layerClassId");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            var tile = layer.GetTileProjection(new Vector2Int(9, 22));
            Assert.IsNotNull(tile);
            Assert.AreEqual("shop-floor-link", tile!.SourceTileLayerLinkId);
            Assert.AreEqual(BackgroundLayerClassId, tile.LayerId);
        }

        [Test]
        public void ObjectCarriedTileRequiresCellMember()
        {
            var data = BuildClassBackedTileGridProjectData();
            NeoSchemaClass placementClass = data.classes[BaseTileClassId];
            string positionMemberId = placementClass.schema["Cell"];
            placementClass.schema.Remove("Cell");
            placementClass.schema["Offset"] = positionMemberId;
            var placement = (ObjectMemberValue)data.values["floor-local"];
            string positionValueId = placement.value!["Cell"];
            placement.value.Remove("Cell");
            placement.value["Offset"] = positionValueId;
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            var tile = layer.GetTileProjection(new Vector2Int(9, 22));
            Assert.IsNull(tile);
        }

        [Test]
        public void SchemaTenGridLinkWithoutTargetRelationFailsClearly()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.internalRecordRelations!.Remove("relation-link-target");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var error = Assert.Throws<InvalidOperationException>(() =>
                primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                    BackgroundLayerClassId,
                    new[] { TileClassId }));

            StringAssert.Contains("has no effective", error!.Message);
            StringAssert.Contains(
                InternalRecordRelationKinds.WorldTileLayerLinkTarget,
                error.Message);
        }

        [Test]
        public void DeclaredLayerWithNoLinkBindsToItsClassDefaultsAndRefusesWrites()
        {
            // Every grid is seeded with a default object layer, and an author
            // may declare layers they have not linked yet. Those are empty,
            // not broken: binding one must not throw, or resolving the grid
            // fails before any layer the author does use can be read.
            var data = BuildClassBackedTileGridProjectData();
            // The background tile layer stays declared through
            // `relation-grid-layer`; only the links that gave it content go.
            ((ArrayMemberValue)data.values["town-grid-children"]).value =
                new[] { "objects-link" };
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });

            var layer = primitive.BindWritableTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            Assert.IsNull(layer.LayerOverrideValueId);
            Assert.AreEqual(BackgroundLayerClassId, layer.LayerClassId);

            NeoPlacementOutcome write = primitive.TrySet(
                BackgroundLayerClassId,
                new Vector2Int(2, 3),
                TileClassId,
                new[] { TileClassId });

            Assert.IsFalse(write.Ok);
            Assert.AreEqual("tile-grid-layer-link-missing", write.ErrorCode);
        }

        [Test]
        public void UndeclaredLayerWithNoLinkStillFailsClosed()
        {
            // The other half of the rule above. A declared layer nothing
            // links is empty; a layer the grid never declared is a caller
            // naming a layer this grid does not have, and no link and no
            // relation reach it, so nothing downstream would catch it.
            var data = BuildClassBackedTileGridProjectData();
            ((ArrayMemberValue)data.values["town-grid-children"]).value =
                new[] { "objects-link" };
            data.internalRecordRelations.Remove("relation-grid-layer");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    primitive.BindWritableTileLayer<TestAuthoredTileLayer>(
                        BackgroundLayerClassId,
                        new[] { TileClassId }))!;

            StringAssert.Contains("does not declare layer class", error.Message);
            StringAssert.Contains(BackgroundLayerClassId, error.Message);
        }

        [Test]
        public void SchemaTenGridLinkRejectsAbstractTargetLayer()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[BackgroundLayerClassId].DeclaredModifier = NeoClassModifierKind.Abstract;
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var error = Assert.Throws<InvalidOperationException>(() =>
                primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                    BackgroundLayerClassId,
                    new[] { TileClassId }));

            StringAssert.Contains("targets abstract layer class", error!.Message);
        }

        [Test]
        public void SchemaTenGridLinkRejectsSameDepthTargetAmbiguity()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.internalRecordRelations!["relation-link-target-conflict"] = Relation(
                "relation-link-target-conflict",
                InternalRecordRelationKinds.WorldTileLayerLinkTarget,
                TileLayerLinkClassId,
                ObjectsLayerClassId);
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var error = Assert.Throws<InvalidOperationException>(() =>
                primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                    BackgroundLayerClassId,
                    new[] { TileClassId }));

            StringAssert.Contains("ambiguous nearest declarations", error!.Message);
        }

        [Test]
        public void SchemaTenGridLinkRejectsWrongLayerKind()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[BackgroundLayerClassId].system =
                JObject.FromObject(new
                {
                    worldKind = "objectLayer"
                });
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var error = Assert.Throws<InvalidOperationException>(() =>
                primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                    BackgroundLayerClassId,
                    new[] { TileClassId }));

            StringAssert.Contains("inherited world kind is 'objectLayer'", error!.Message);
            StringAssert.Contains("instead of 'tileLayer'", error.Message);
        }

        [Test]
        public void SchemaTenGridLinkRejectsDirectAbstractSystemBase()
        {
            var data = BuildClassBackedTileGridProjectData();
            var backgroundLink = (ObjectMemberValue)data.values["background-link"];
            backgroundLink.classId = TileLayerLinkSystemBaseClassId;
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var error = Assert.Throws<InvalidOperationException>(() =>
                primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                    BackgroundLayerClassId,
                    new[] { TileClassId }));

            StringAssert.Contains("Tile layer link 'background-link'", error!.Message);
            StringAssert.Contains(
                $"uses abstract link class '{TileLayerLinkSystemBaseClassId}'",
                error.Message);
        }

        [Test]
        public void SchemaTenGridLinkRejectsWrongLinkClassWorldKind()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[TileLayerLinkSystemBaseClassId].system =
                JObject.FromObject(new
                {
                    worldKind = "objectLayerLink"
                });
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var error = Assert.Throws<InvalidOperationException>(() =>
                primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                    BackgroundLayerClassId,
                    new[] { TileClassId }));

            StringAssert.Contains("Tile layer link 'background-link'", error!.Message);
            StringAssert.Contains("inherited world kind is 'objectLayerLink'", error.Message);
            StringAssert.Contains("instead of 'tileLayerLink'", error.Message);
        }

        [Test]
        public void SchemaTenGridLinkRejectsDirectConcreteLinkWorldKind()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[TileLayerLinkClassId].extendsClassId = null;
            data.classes[TileLayerLinkClassId].schema["Tiles"] =
                "tile-layer-link-tiles-member";
            data.classes[TileLayerLinkClassId].system =
                JObject.FromObject(new
                {
                    worldKind = "tileLayerLink"
                });
            data.internalRecordRelations!.Remove("relation-link-target");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var error = Assert.Throws<InvalidOperationException>(() =>
                primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                    BackgroundLayerClassId,
                    new[] { TileClassId }));

            StringAssert.Contains("Tile layer link 'background-link'", error!.Message);
            StringAssert.Contains(
                "must inherit 'tileLayerLink' from an abstract layer-link system base",
                error.Message);
        }

        [Test]
        public void SchemaTenGridLinkRejectsTargetRelationDeclaredOnSystemBase()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.internalRecordRelations!["relation-link-target"].sourceRecordId =
                TileLayerLinkSystemBaseClassId;
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var error = Assert.Throws<InvalidOperationException>(() =>
                primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                    BackgroundLayerClassId,
                    new[] { TileClassId }));

            StringAssert.Contains(
                $"Tile layer-link system base '{TileLayerLinkSystemBaseClassId}' must not declare",
                error!.Message);
            StringAssert.Contains("relation 'relation-link-target'", error.Message);
        }

        [Test]
        public void SchemaNineGenericPlacementWritesClassReferenceAndEnforcesGridImports()
        {
            var data = BuildClassBackedTileGridProjectData();
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string>
                {
                    [typeof(TestTile)] = TileClassId,
                    [typeof(TestOtherTile)] = OtherTileClassId,
                });
            var layer = primitive.BindWritableTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });
            var lifecycle = new RecordingTileSetLifecycle();
            primitive.Lifecycle = lifecycle;

            var placed = layer.Place<TestTile>(new Vector2Int(7, 8));
            var updated = layer.Place<TestTile>(new Vector2Int(7, 8));
            var rejected = layer.Place<TestOtherTile>(new Vector2Int(9, 10));

            Assert.IsTrue(placed.Ok, placed.Message);
            Assert.IsTrue(updated.Ok, updated.Message);
            Assert.IsFalse(rejected.Ok);
            Assert.AreEqual("tile-grid-asset-not-imported", rejected.ErrorCode);
            Assert.IsNotNull(lifecycle.ExistingInstance);
            Assert.AreEqual(
                BackgroundLayerClassId,
                lifecycle.ExistingInstance!["layerClassId"]!.Value<string>());
            Assert.AreNotEqual(
                "background-link",
                lifecycle.ExistingInstance["layerClassId"]!.Value<string>());
            var resolved = layer.GetTileProjection(new Vector2Int(7, 8));
            Assert.NotNull(resolved);
            Assert.IsInstanceOf<TestTile>(resolved!.Info);
            Assert.AreEqual(resolved.InstanceId.Value, resolved.Info.valueId);
        }

        [Test]
        public void GridLookupCache_SharedViewsKeepIndependentSubscriptions()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(
                BuildClassBackedTileGridProjectData());
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var classIdsByType = new Dictionary<Type, string>
            {
                [typeof(TestTile)] = TileClassId,
            };
            var disposedView = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                factories,
                writableFactories,
                classIdsByType);
            var activeView = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                factories,
                writableFactories,
                classIdsByType);
            var writerView = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                factories,
                writableFactories,
                classIdsByType);
            var activeLayer = activeView.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });
            var writerLayer = writerView.BindWritableTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });
            int disposedChanges = 0;
            int activeChanges = 0;
            var disposedSubscription = disposedView.OnChanged(_ => disposedChanges++);
            using var activeSubscription = activeView.OnChanged(_ => activeChanges++);
            disposedSubscription.Dispose();

            NeoPlacementOutcome result = writerLayer.Place<TestTile>(
                new Vector2Int(30, 40));

            Assert.IsTrue(result.Ok, result.Message);
            Assert.AreEqual(0, disposedChanges);
            Assert.AreEqual(1, activeChanges);
            var projection = activeLayer.GetTileProjection(new Vector2Int(30, 40));
            Assert.IsNotNull(projection);
            Assert.IsInstanceOf<TestTile>(projection!.Info);
        }

        [TestCase(NeoMemberStorage.Save, NeoValueOwnership.Save)]
        [TestCase(NeoMemberStorage.Session, NeoValueOwnership.Session)]
        public void AuthoredObjectsInWritableListUseThePlacementStorage(NeoMemberStorage storage, NeoValueOwnership ownership)
        {
            var data = BuildClassBackedTileGridProjectData();
            data.members["object-layer-link-objects-member"].Storage = storage;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var link = (TestObjectLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client, "objects-link", factories, writableFactories)!;
            var placed = link.GetObjects()[0];
            Assert.AreEqual("shop-1", placed.valueId);
            Assert.AreEqual(ownership, placed.ValueOwnership);
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", factories, writableFactories);
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            Assert.AreEqual(ownership, ((NeoGeneratedClassValue)layer.GetObjectProjection(new Vector2Int(10, 20))!.Info).ValueOwnership);
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, true, false)]
        [TestCase(false, false, true)]
        [TestCase(true, true, true)]
        public void ObjectInsertionKeepsExistingIndexesAndUpdatesOnlyItsOccupiedCells(bool session, bool multipleSources, bool withLifecycle)
        {
            var data = BuildClassBackedTileGridProjectData();
            ConfigureObjectPlacementFootprint(data, "shop-object", new Vector2Int(5, 5),
                new Vector2Int(2, 1), new Vector2Int(2, 2));
            if (multipleSources)
            {
                var children = (ArrayMemberValue)data.values["town-grid-children"];
                children.value = children.value!.Concat(new[] { "additional-source" }).ToArray();
                data.values["additional-source"] = new ObjectMemberValue
                {
                    id = "additional-source",
                    classId = ObjectLayerLinkClassId,
                    value = new Dictionary<string, string> { ["ObjectLayer"] = "objects-link-layer", ["Objects"] = "additional-objects" }
                };
                data.values["additional-objects"] = new ArrayMemberValue { id = "additional-objects", value = new[] { "additional-object" } };
                data.values["additional-object"] = new ObjectMemberValue
                {
                    id = "additional-object",
                    classId = ObjectClassId,
                    value = new Dictionary<string, string> { ["Position"] = "additional-position" }
                };
                data.values["additional-position"] = new Vector3MemberValue { id = "additional-position", value = new NeoVector3Value { x = 100, y = 100 } };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writable = BuildClassBackedWritableFactories();
            var types = new Dictionary<Type, string> { [typeof(TestComposedObject)] = ObjectClassId };
            var primitive = session
                ? NeoTileGridPrimitive.ResolveForSession(client, "town-grid", factories, writable, types)
                : NeoTileGridPrimitive.ResolveForSave(client, "town-grid", factories, writable, types);
            var lifecycle = new CountingSpawnLifecycle();
            if (withLifecycle)
                primitive.Lifecycle = lifecycle;
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-object", factories, writable)!;
            var objects = primitive.LookupCache.ObjectRecords(ObjectsLayerClassId);
            var tiles = primitive.LookupCache.TileRecords(BackgroundLayerClassId);
            int insertions = 0;
            client.OnWritableValuesPublished += (_, plan) =>
            {
                if (plan.ObjectInsertion is not { } insertion)
                    return;
                Assert.AreEqual("town-grid", insertion.gridId);
                Assert.That(plan.ValidatedObjectSlot, Is.Not.Null);
                var entries = primitive.ResolveListEntryIds(insertion.listId, null);
                Assert.AreEqual(insertion.instanceId, entries[plan.ValidatedObjectSlot!.Value]);
                Assert.That(plan.PreparedObjectLayers, Is.Null.Or.Empty);
                Assert.That(plan.PreparedTileLayers, Is.Null.Or.Empty);
                insertions++;
            };
            var changes = new List<NeoTileGridChangedArgs>();
            using var subscription = primitive.OnChanged(changes.Add);
            var placed = layer.SpawnClone(new Vector2Int(4, 5), asset);
            Assert.IsTrue(placed.Ok, placed.Message);
            Assert.AreEqual(withLifecycle ? 1 : 0, lifecycle.Spawns);
            Assert.AreEqual(1, insertions);
            Assert.AreSame(objects, primitive.LookupCache.ObjectRecords(ObjectsLayerClassId));
            Assert.AreSame(tiles, primitive.LookupCache.TileRecords(BackgroundLayerClassId));
            CollectionAssert.AreEquivalent(new[] { new Vector2Int(6, 6), new Vector2Int(6, 7) },
                changes.Single().ObjectLayers.Single().ChangedCells);
            var first = layer.GetObjectProjection(new Vector2Int(6, 6));
            Assert.NotNull(first);
            Assert.AreEqual(first!.InstanceId, layer.GetObjectProjection(new Vector2Int(6, 7))!.InstanceId);
            Assert.IsNull(layer.GetObjectProjection(new Vector2Int(4, 5)));
            var rejected = layer.SpawnClone(new Vector2Int(4, 6), asset);
            Assert.IsFalse(rejected.Ok);
            Assert.AreEqual("tile-grid-object-cell-occupied", rejected.ErrorCode);
            Assert.AreEqual(1, insertions);
            Assert.AreSame(objects, primitive.LookupCache.ObjectRecords(ObjectsLayerClassId));
            Assert.AreEqual(multipleSources ? 3 : 2, objects.Count);
            if (multipleSources)
                Assert.AreEqual(2, objects.Single(record => record.InstanceId == "additional-object").Order);
        }

        private sealed class DespawnOrderLifecycle : NeoTileGridLifecycle
        {
            internal readonly List<int> Orders = new();

            public override void BeforeDespawnObject(NeoObjectDespawnContext context)
            {
                Orders.Add((int)context.ExistingInstance!["order"]!);
            }
        }

        [Test]
        public void GridCellGetterTracksItsPlacementIndependentlyOfSiblingMembership()
        {
            var data = BuildClassBackedTileGridProjectData();
            const string listId = "objects-link-objects";
            ((ArrayMemberValue)data.values[listId]).value = Array.Empty<string>();
            data.values["shop-1"].containerId = listId;
            ConfigureObjectPlacementFootprint(data, "shop-object", Vector2Int.one);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writable = BuildClassBackedWritableFactories();
            var types = new Dictionary<Type, string> { [typeof(TestComposedObject)] = ObjectClassId };
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", factories, writable, types);
            var layer = grid.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-object", factories, writable)!;
            var cache = grid.LookupCache;
            var original = cache.ObjectRecord(ObjectsLayerClassId, "shop-1")!.Value;
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "shop-1", "grid-cell", NeoValueOwnership.Save);
            int evaluations = 0;
            Vector2Int ReadCell()
            {
                if (client.FindMemoizedGetter(key) is { } cached)
                    return (Vector2Int)cached.ReadScalar()!;
                evaluations++;
                var capture = client.BeginGetterReadCapture();
                var cell = client.WorldPlacementOrigin("shop-1").origin;
                client.MemoizeGetter(key, cell, null, client.EndGetterReadCapture(capture));
                return cell;
            }

            client.RunTransaction(() =>
            {
                Assert.AreEqual(original.Cell, ReadCell());
                Assert.IsTrue(layer.SpawnClone(new Vector2Int(101, 0), asset).Ok);
                Assert.AreEqual(original.Cell, ReadCell());
                var sibling = cache.ObjectRecords(ObjectsLayerClassId).Single(r => r.InstanceId != "shop-1");
                Assert.IsTrue(grid.TryDespawnObject(sibling.InstanceId).Ok);
                Assert.AreEqual(original.Cell, ReadCell());
                Assert.AreEqual(1, evaluations);
                NeoGeneratedTypesSupport.SetPlacementVector3(WritableObject(client, "shop-1"), "Position", new NeoReadOnlyVector3(103, 0, 0));
                Assert.AreEqual(new Vector2Int(103, 0), ReadCell());
                Assert.AreEqual(2, evaluations);
                Assert.IsTrue(grid.TryDespawnObject("shop-1").Ok);
                Assert.IsNull(client.FindMemoizedGetter(key));
            });
        }

        [Test]
        public void MovingAnEmptyPlacementPreservesPendingRanksAndNotifiesObservers()
        {
            var data = BuildClassBackedTileGridProjectData();
            const string listId = "objects-link-objects";
            ((ArrayMemberValue)data.values[listId]).value = Array.Empty<string>();
            data.values["shop-1"].containerId = listId;
            ConfigureObjectPlacementFootprint(data, "shop-object", Vector2Int.one);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writable = BuildClassBackedWritableFactories();
            var types = new Dictionary<Type, string> { [typeof(TestComposedObject)] = ObjectClassId };
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", factories, writable, types);
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-object", factories, writable)!;
            var cache = primitive.LookupCache;
            var changes = new List<NeoTileGridChangedArgs>();
            using var subscription = primitive.OnChanged(changes.Add);
            var shop = cache.ObjectRecord(ObjectsLayerClassId, "shop-1")!.Value;
            Assert.IsTrue(layer.SpawnClone(new Vector2Int(101, 0), asset).Ok);
            string id = changes.Single().ObjectLayers.Single().AddedOrChangedInstances.Single();
            var placed = cache.ObjectPlacement(ObjectsLayerClassId, id)!.Value;
            Assert.IsEmpty(placed.Footprint);
            changes.Clear();
            NeoGeneratedTypesSupport.SetPlacementVector3(WritableObject(client, id), "Position", new NeoReadOnlyVector3(103, 0, 0));
            Assert.AreEqual(shop, cache.ObjectPlacement(ObjectsLayerClassId, "shop-1"));
            Assert.AreEqual(new Vector2Int(101, 0), placed.Cell);
            Assert.AreEqual(new Vector2Int(103, 0), cache.ObjectPlacement(ObjectsLayerClassId, id)!.Value.Cell);
            var move = changes.Single().ObjectLayers.Single();
            Assert.IsTrue(move.PositionsOnly);
            Assert.IsEmpty(move.ChangedCells);
            Assert.AreEqual(id, move.ChangedInstances.Single().Value);
            Assert.AreEqual(0, cache.ObjectIndex(ObjectsLayerClassId, id));
            Assert.AreEqual(1, cache.ObjectIndex(ObjectsLayerClassId, "shop-1"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RemovingObjectsPreservesSnapshotsAndDensifiesRanksBeforeTheNextOrderedRead(bool hooks)
        {
            var data = BuildClassBackedTileGridProjectData();
            const string listId = "objects-link-objects";
            ((ArrayMemberValue)data.values[listId]).value = Array.Empty<string>();
            data.values["shop-1"].containerId = listId;
            ConfigureObjectPlacementFootprint(data, "shop-object", Vector2Int.one, Vector2Int.zero);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writable = BuildClassBackedWritableFactories();
            var types = new Dictionary<Type, string> { [typeof(TestComposedObject)] = ObjectClassId };
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", factories, writable, types);
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-object", factories, writable)!;
            var cache = primitive.LookupCache;
            // Fresh hexadecimal ids sort before the existing shop from another session.
            var slots = new List<int?>();
            client.OnWritableValuesPublished += (_, plan) =>
            {
                if (plan.ObjectInsertion is not null)
                    slots.Add(plan.ValidatedObjectSlot);
            };
            for (int x = 101; x <= 103; x++)
                Assert.IsTrue(layer.SpawnClone(new Vector2Int(x, 0), asset).Ok);
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, slots);
            var before = cache.ObjectRecords(ObjectsLayerClassId);
            Assert.AreEqual(4, before.Count);
            Assert.AreEqual("shop-1", before[3].InstanceId);
            var originalOrder = cache.Primitive.PlacementGraph.Ordered;
            CollectionAssert.AreEqual(before.Select(record => record.InstanceId),
                originalOrder.Where(node => node.PlacementLayerId == ObjectsLayerClassId).Select(node => node.Row.id));
            for (int i = 0; i < before.Count; i++)
            {
                Assert.AreEqual(i, before[i].Order);
                Assert.AreEqual(i, cache.ObjectIndex(ObjectsLayerClassId, before[i].InstanceId));
            }
            Assert.IsTrue(client.TryInferMemberForValueId(listId, out var member));
            var list = (NeoMemberListWritable)NeoMember.CreateWritable(client, member!, listId, NeoValueOwnership.Save);
            var survivor = list[1];
            using var cursor = list.GetEnumerator();
            Assert.IsTrue(cursor.MoveNext());
            var lifecycle = new DespawnOrderLifecycle();
            if (hooks)
                primitive.Lifecycle = lifecycle;
            foreach (var removed in new[] { before[0], before[2] })
            {
                using var atCell = cache.PlacementsAt(ObjectsLayerClassId, removed.Cell).GetEnumerator();
                Assert.IsTrue(atCell.MoveNext());
                Assert.AreEqual(removed.InstanceId, atCell.Current.InstanceId);
                var outcome = primitive.TryDespawnObject(removed.InstanceId);
                Assert.IsFalse(atCell.MoveNext());
                Assert.IsTrue(outcome.Ok, outcome.Message);
                Assert.IsNull(cache.ObjectPlacement(ObjectsLayerClassId, removed.InstanceId));
            }
            if (hooks)
                CollectionAssert.AreEqual(new[] { 0, 1 }, lifecycle.Orders);
            int remaining = 0;
            while (cursor.MoveNext())
                remaining++;
            Assert.AreEqual(3, remaining);
            Assert.AreEqual(4, before.Count);
            Assert.AreEqual(2, list.Count);
            Assert.AreSame(survivor, list[0]);
            Assert.AreEqual(2, cache.ObjectCount(ObjectsLayerClassId));
            Assert.AreEqual(1, cache.ObjectIndex(ObjectsLayerClassId, before[3].InstanceId));
            var current = cache.ObjectRecords(ObjectsLayerClassId);
            Assert.AreEqual(4, originalOrder.Count(node => node.PlacementLayerId == ObjectsLayerClassId));
            CollectionAssert.AreEqual(current.Select(record => record.InstanceId),
                cache.Primitive.PlacementGraph.Ordered.Where(node => node.PlacementLayerId == ObjectsLayerClassId)
                    .Select(node => node.Row.id));
            for (int i = 0; i < current.Count; i++)
            {
                Assert.AreEqual(before[2 * i + 1].InstanceId, current[i].InstanceId);
                Assert.AreEqual(current[i].InstanceId, list.EntryValueId(list[i]));
                Assert.AreEqual(i, current[i].Order);
                foreach (var cell in current[i].Footprint)
                    CollectionAssert.Contains(cache.ObjectCandidatesAt(ObjectsLayerClassId, cell), current[i]);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NativeReceiverAndGridQueryShareTheSamePlacement(bool unordered)
        {
            var data = BuildClassBackedTileGridProjectData();
            if (unordered)
            {
                const string listId = "objects-link-objects";
                ((ArrayMemberValue)data.values[listId]).value = Array.Empty<string>();
                data.values["shop-1"].containerId = listId;
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var read = BuildClassBackedReadOnlyFactories();
            var write = BuildClassBackedWritableFactories();
            var selection = new NeoLookupSelection("shop-1");
            var queried = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass<TestComposedObject>(
                client, selection, false,
                (owner, node) => (TestComposedObject)read[ObjectClassId](owner, node),
                (owner, node) => (TestComposedObject)write[ObjectClassId](owner, node));
            var receiver = NeoGeneratedTypesSupport.ResolveNativeFunctionReceiver<TestComposedObject>(
                client, selection, read, write, "Hit", "hit");
            Assert.AreSame(queried, receiver, "Function handlers belong to the queried wrapper.");
        }

        [Test]
        public void PlacementRejectsASavedChildCollisionWithoutMovingTheRoot()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestComposedObject)] = ObjectClassId });
            var layer = grid.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            var constructed = NeoGeneratedTypesSupport.CreateWritableClassValue(
                client, ObjectClassId, Array.Empty<NeoGeneratedConstructorValue>());
            var obj = new TestComposedObject(client, constructed, false);
            NeoGeneratedTypesSupport.SetPlacementVector3(constructed, "Position", new NeoVector3(1, 2, 0));
            var root = (ObjectMemberValue)client.sessionValues[obj.valueId!];
            string positionId = root.value!["Position"];
            var original = client.sessionValues[positionId];
            client.SetWritableValue(NeoValueOwnership.Save, new Vector3MemberValue
            {
                id = positionId,
                value = new NeoVector3Value { x = 77 },
            });

            var error = Assert.Throws<InvalidOperationException>(() => layer.Spawn(new Vector2Int(4, 5), obj));
            StringAssert.Contains("already owned by the destination", error!.Message);
            Assert.AreSame(root, client.sessionValues[root.id]);
            Assert.AreSame(original, client.sessionValues[positionId]);
            Assert.IsFalse(client.saveValues.ContainsKey(root.id));
            Assert.AreEqual(77, ((Vector3MemberValue)client.saveValues[positionId]).value!.x);
        }

        [Test]
        public void SessionStaticClaimPreventsObjectPlacementInSave()
        {
            var data = BuildClassBackedTileGridProjectData();
            const string key = "HeldObject";
            data.members[key] = new ClassMember
            {
                id = key,
                name = key,
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Session,
                DeclaredClassId = ObjectClassId,
                Modifier = NeoMemberModifierKind.Static,
            };
            data.classes[ObjectClassId].schema[key] = key;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestComposedObject)] = ObjectClassId });
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            var constructed = NeoGeneratedTypesSupport.CreateWritableClassValue(
                client, ObjectClassId, Array.Empty<NeoGeneratedConstructorValue>());
            var obj = new TestComposedObject(client, constructed, false);
            client.SetStaticBinding(key, NeoValueOwnership.Session, obj.valueId!);
            var error = Assert.Throws<InvalidOperationException>(() => layer.Spawn(new Vector2Int(4, 5), obj));
            StringAssert.Contains("already owned", error!.Message);
            Assert.IsFalse(client.saveValues.ContainsKey(obj.valueId!));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ObjectPlacementAdoptsConstructedValuesInSaveAndSession(bool unusedExtension)
        {
            foreach (bool useSession in new[] { false, true })
            {
                var data = BuildClassBackedTileGridProjectData();
                if (unusedExtension)
                    data.members["unused-extension"] = new NSFunctionMember
                    {
                        id = "unused-extension",
                        name = "Unused",
                        kind = MemberKind.NSFunction,
                        Modifier = NeoMemberModifierKind.Static,
                        code = "return;",
                        returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                        action = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                            parameters = new[]
                            {
                                new Variable
                                {
                                    id = "__this__",
                                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = false },
                                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" },
                                },
                                new Variable
                                {
                                    id = "__root__",
                                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = false },
                                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__root__" },
                                },
                            },
                            instructions = Array.Empty<Instruction>(),
                        },
                        argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                        extension = new ExtensionMemberDescriptor { receiverType = new PrimitiveTypeInfo { type = MemberKind.Int, required = true } },
                    };
                using var client = NeoTestSaveStack.ClientFromSchema(data);
                client.SetWritableValue(NeoValueOwnership.Save, new NumberMemberValue { id = "extension-orphan", value = 1 });
                client.RemoveSaveValueAndDescendantsIfUnlinked("extension-orphan");
                Assert.IsFalse(client.TryGetValue(NeoValueOwnership.Save, "extension-orphan", out NumberMemberValue? orphan));
                var primitive = useSession
                    ? NeoTileGridPrimitive.ResolveForSession(
                        client,
                        "town-grid",
                        BuildClassBackedReadOnlyFactories(),
                        BuildClassBackedWritableFactories(),
                        new Dictionary<Type, string>
                        {
                            [typeof(TestComposedObject)] = ObjectClassId,
                        })
                    : NeoTileGridPrimitive.ResolveForSave(
                        client,
                        "town-grid",
                        BuildClassBackedReadOnlyFactories(),
                        BuildClassBackedWritableFactories(),
                        new Dictionary<Type, string>
                        {
                            [typeof(TestComposedObject)] = ObjectClassId,
                        });
                var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(
                    ObjectsLayerClassId,
                    new[] { ObjectClassId });
                var changed = 0;
                using var subscription = layer.OnChanged(_ => changed++);

                var placed = layer.SpawnConstructed(new Vector2Int(4, 5));

                Assert.IsTrue(placed.Ok, placed.Message);
                Assert.AreEqual(1, changed);
                // A constructed object has no placement tiles, so it reserves no
                // cell to query by; find it by its origin.
                var resolved = layer.GetObjectProjections().Single(p => p.Cell == new Vector2Int(4, 5));
                Assert.IsInstanceOf<TestComposedObject>(resolved.Info);
                Assert.AreEqual(resolved.InstanceId.Value, resolved.Info.valueId);
                var writtenRows = useSession ? client.sessionValues : client.saveValues;
                var placement = (ObjectMemberValue)writtenRows[resolved.InstanceId.Value];
                Assert.AreEqual(ObjectClassId, placement.classId);
                Assert.IsFalse(placement.value!.ContainsKey("assetClassId"));
                Assert.IsFalse(placement.value.ContainsKey("objectValueId"));

                var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                    client,
                    "shop-object",
                    BuildClassBackedReadOnlyFactories(),
                    BuildClassBackedWritableFactories())!;
                var placedAsset = layer.SpawnClone(new Vector2Int(6, 7), asset);

                Assert.IsTrue(placedAsset.Ok, placedAsset.Message);
                Assert.AreEqual(2, changed);
                var resolvedAsset = layer.GetObjectProjection(new Vector2Int(6, 7));
                Assert.NotNull(resolvedAsset);
                Assert.AreEqual(
                    resolvedAsset!.InstanceId.Value,
                    resolvedAsset.Info.valueId);
                var assetPlacement = (ObjectMemberValue)writtenRows[
                    resolvedAsset.InstanceId.Value];
                Assert.AreEqual(ObjectClassId, assetPlacement.classId);
                Assert.IsFalse(assetPlacement.value!.ContainsKey("assetValueId"));
            }
        }

        [TestCase("shop-1", true)]
        [TestCase("shop-object", true)]
        [TestCase("shop-1", false)]
        public void VariantSwapPreservesPlacedCellsButAllowsDetachedFootprintsAndVisualSize(string id, bool moveCell)
        {
            var data = BuildClassBackedTileGridProjectData();
            ConfigureObjectPlacementFootprint(data, id, Vector2Int.one, new Vector2Int(2, 1));
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var member = new ClassMember { id = "variant-target", name = "Target", kind = MemberKind.Class, DeclaredClassId = ObjectClassId };
            var receiver = new NeoMemberClassWritable(client, member, id, NeoValueOwnership.Save);
            var revision = client.WriteRevision;
            void Apply() => client.PrepareVariantApply(receiver, _ =>
            {
                client.SetWritableValue(NeoValueOwnership.Save, new Vector3MemberValue
                {
                    id = id + "-size",
                    value = new NeoVector3Value { x = 5, y = 5, z = 0 },
                });
                if (moveCell)
                    client.SetWritableValue(NeoValueOwnership.Save, new Vector2MemberValue
                    {
                        id = id + "-placement-cell-0",
                        value = new NeoVector2Value { x = 0, y = 0 },
                    });
            });
            if (id == "shop-1" && moveCell)
            {
                var error = Assert.Throws<NeoPlacementValidationException>(Apply);
                Assert.AreEqual("object-variant-footprint-changed", error!.ErrorCode);
                Assert.AreEqual(revision, client.WriteRevision, "Rejected Apply must publish no writes.");
                Assert.AreEqual(1, ((Vector3MemberValue)client.ResolveValueRow(id + "-size")!).value!.x);
                Assert.AreEqual(2, ((Vector2MemberValue)client.ResolveValueRow(id + "-placement-cell-0")!).value!.x);
            }
            else
            {
                Assert.DoesNotThrow(Apply);
                Assert.AreEqual(5, ((Vector3MemberValue)client.ResolveValueRow(id + "-size")!).value!.x);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ObjectPlacementRejectsNonOriginFootprintOverlapWithoutWriting(
            bool useClassDefault)
        {
            var data = BuildClassBackedTileGridProjectData();
            ConfigureObjectPlacementFootprint(
                data,
                "shop-1",
                Vector2Int.one,
                Vector2Int.zero,
                new Vector2Int(1, 1));
            ConfigureObjectPlacementFootprint(
                data,
                "shop-object",
                Vector2Int.one,
                Vector2Int.zero,
                new Vector2Int(3, 1));
            if (useClassDefault)
            {
                ((ObjectMemberValue)data.values["shop-object"]).value!
                    .Remove("PlacementTiles");
                data.members["object-placement-tiles-member"].valueId =
                    "shop-object-placement-tiles";
            }

            var client = NeoTestSaveStack.ClientFromSchema(data);
            var readOnlyFactories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                readOnlyFactories,
                writableFactories,
                new Dictionary<Type, string>
                {
                    [typeof(TestComposedObject)] = ObjectClassId,
                });
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                readOnlyFactories,
                writableFactories)!;

            NeoPlacementOutcome result = useClassDefault
                ? layer.SpawnConstructed(new Vector2Int(8, 20))
                : layer.SpawnClone(new Vector2Int(8, 20), asset);

            Assert.IsFalse(result.Ok);
            Assert.AreEqual("tile-grid-object-cell-occupied", result.ErrorCode);
            StringAssert.Contains("(11, 21)", result.Message);
            Assert.AreEqual(1, layer.GetObjectProjections().Count);
            Assert.AreEqual(0, client.saveValues.Count);
        }

        [Test]
        public void ObjectPlacementsCloneAuthoredChildrenWithExactProvenance()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["shop-object"]).value!["Children"] =
                "shop-authored-children";
            data.values["shop-authored-children"] = new ArrayMemberValue
            {
                id = "shop-authored-children",
                value = new[] { "shop-authored-child" },
            };
            data.values["shop-authored-child"] = new ObjectMemberValue
            {
                id = "shop-authored-child",
                classId = TileLayerLinkClassId,
                value = new Dictionary<string, string>(),
            };
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string>
                {
                    [typeof(TestComposedObject)] = ObjectClassId,
                });
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories())!;

            Assert.IsTrue(layer.SpawnClone(new Vector2Int(4, 5), asset).Ok);
            Assert.IsTrue(layer.SpawnClone(new Vector2Int(6, 7), asset).Ok);
            var first = layer.GetObjectProjection(new Vector2Int(4, 5))!;
            var second = layer.GetObjectProjection(new Vector2Int(6, 7))!;

            var firstRoot = (ObjectMemberValue)client.saveValues[first.InstanceId.Value];
            var secondRoot = (ObjectMemberValue)client.saveValues[second.InstanceId.Value];
            string firstListId = firstRoot.value!["Children"];
            string secondListId = secondRoot.value!["Children"];
            Assert.AreNotEqual(firstListId, secondListId);
            Assert.AreEqual(
                "shop-authored-children",
                client.saveValues[firstListId].sourceValueId);
            Assert.AreEqual(
                "shop-authored-children",
                client.saveValues[secondListId].sourceValueId);

            string firstChildId = ((ArrayMemberValue)client.saveValues[firstListId]).value![0];
            string secondChildId = ((ArrayMemberValue)client.saveValues[secondListId]).value![0];
            Assert.AreNotEqual(firstChildId, secondChildId);
            Assert.AreEqual(
                "shop-authored-child",
                client.saveValues[firstChildId].sourceValueId);
            Assert.AreEqual(
                "shop-authored-child",
                client.saveValues[secondChildId].sourceValueId);
            Assert.AreNotSame(first.Info, second.Info);
        }

        [Test]
        public void ObjectPlacementsCloneConstructorSettledSparseChildrenRecursively()
        {
            var data = BuildClassBackedTileGridProjectData();
            using var schemaClient = NeoTestSaveStack.ClientFromSchema(data);
            ConstructorRecord rootConstructor = ConfigureSparseListConstructor(
                schemaClient,
                "shop-object-constructor",
                ObjectClassId,
                "object-children-member",
                "Children",
                TileLayerLinkClassId);
            ConstructorRecord childConstructor = ConfigureSparseListConstructor(
                schemaClient,
                "shop-child-constructor",
                TileLayerLinkClassId,
                "tile-layer-link-tiles-member",
                "Tiles",
                BaseTileClassId);
            var authored = data.values;
            var assetRow = (ObjectMemberValue)authored["shop-object"];
            assetRow.instanceConstructorId = rootConstructor.id;
            assetRow.constructorArgs = new Dictionary<string, JToken?>
            {
                [NeoClient.ConstructorParameterId(rootConstructor, 0)] =
                    "shop-constructor-children",
            };
            authored["shop-constructor-children"] = new ArrayMemberValue
            {
                id = "shop-constructor-children",
                value = new[] { "shop-constructor-child" },
            };
            authored["shop-constructor-child"] = new ObjectMemberValue
            {
                id = "shop-constructor-child",
                classId = TileLayerLinkClassId,
                value = new Dictionary<string, string>(),
                instanceConstructorId = childConstructor.id,
                constructorArgs = new Dictionary<string, JToken?>
                {
                    [NeoClient.ConstructorParameterId(childConstructor, 0)] =
                        "shop-constructor-child-tiles",
                },
            };
            authored["shop-constructor-child-tiles"] = new ArrayMemberValue
            {
                id = "shop-constructor-child-tiles",
                value = new[] { "shop-constructor-tile" },
            };
            authored["shop-constructor-tile"] = new ObjectMemberValue
            {
                id = "shop-constructor-tile",
                classId = TileClassId,
                value = new Dictionary<string, string>
                {
                    ["Cell"] = "shop-constructor-tile-cell",
                },
            };
            authored["shop-constructor-tile-cell"] = new Vector2MemberValue
            {
                id = "shop-constructor-tile-cell",
                value = new NeoVector2Value { x = 23, y = -17 },
            };

            var client = NeoTestSaveStack.ClientFromSchema(data);
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories())!;
            var primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string>
                {
                    [typeof(TestComposedObject)] = ObjectClassId,
                });
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });

            Assert.IsTrue(layer.SpawnClone(new Vector2Int(4, 5), asset).Ok);
            NeoObjectProjection placed = layer.GetObjectProjection(new Vector2Int(4, 5))!;
            var placedRoot = (ObjectMemberValue)client.saveValues[placed.InstanceId.Value];
            // The placement replays its own lists from the asset's arguments.
            var placedChildren = (ArrayMemberValue)client.ResolveClassChildRow(placedRoot, "Children")!;
            var placedChild = (ObjectMemberValue)client.ResolveValueRow(placedChildren.value!.Single())!;
            var placedTiles = (ArrayMemberValue)client.ResolveClassChildRow(placedChild, "Tiles")!;
            var placedTile = (ObjectMemberValue)client.ResolveValueRow(placedTiles.value!.Single())!;
            var placedCell = (Vector2MemberValue)client.ResolveClassChildRow(placedTile, "Cell")!;

            Assert.AreNotEqual("shop-constructor-children", placedChildren.id);
            Assert.AreNotEqual("shop-constructor-child", placedChild.id);
            Assert.AreNotEqual("shop-constructor-child-tiles", placedTiles.id);
            Assert.AreNotEqual("shop-constructor-tile", placedTile.id);
            Assert.AreEqual(23, placedCell.value!.x);
            Assert.AreEqual(-17, placedCell.value.y);
            Assert.IsTrue(client.TryGetValueOwnership(placedTiles.id, out NeoValueOwnership tilesOwnership));
            Assert.AreEqual(NeoValueOwnership.Save, tilesOwnership,
                "the nested Save member must remain in the placement's Save ownership");
        }

        [Test]
        public void AnimationChildOverrideWritesOnlyTheMatchingPlacedChild()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoTileGridPrimitive primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string>
                {
                    [typeof(TestComposedObject)] = ObjectClassId,
                });
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories())!;
            Assert.IsTrue(layer.SpawnClone(new Vector2Int(4, 5), asset).Ok);
            Assert.IsTrue(layer.SpawnClone(new Vector2Int(6, 7), asset).Ok);
            NeoObjectProjection first = layer.GetObjectProjection(new Vector2Int(4, 5))!;
            NeoObjectProjection second = layer.GetObjectProjection(new Vector2Int(6, 7))!;
            string firstPositionId = PlacedChildPositionId(client, first.InstanceId.Value);
            string secondPositionId = PlacedChildPositionId(client, second.InstanceId.Value);

            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(
                    (TestComposedObject)first.Info,
                    "Animate");
            clip.PlayOnce();

            Assert.AreEqual(
                9,
                ((Vector3MemberValue)client.sessionValues[firstPositionId]).value!.x);
            Assert.AreEqual(
                1,
                ((Vector3MemberValue)client.sessionValues[secondPositionId]).value!.x);
            Assert.AreNotEqual(firstPositionId, secondPositionId);
        }

        [Test]
        public void AnimationChildTrackResamplesAgainstThePlacedChild()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoTileGridPrimitive primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string>
                {
                    [typeof(TestComposedObject)] = ObjectClassId,
                });
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories())!;
            Assert.IsTrue(layer.SpawnClone(new Vector2Int(4, 5), asset).Ok);
            NeoObjectProjection placed = layer.GetObjectProjection(new Vector2Int(4, 5))!;
            string positionId = PlacedChildPositionId(client, placed.InstanceId.Value);

            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(
                    (TestComposedObject)placed.Info,
                    "TrackAnimate");
            clip.PlayOnce();
            Assert.AreEqual(
                1,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x);
            clip.Tick(0.1f);
            Assert.AreEqual(
                7,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x);
        }

        [TestCase("fps", "FPS must be at least 1")]
        [TestCase("duplicate-frame", "duplicate frame index 0")]
        // P48 §2.3 deletes P29's fit error — an overrunning track truncates —
        // and replaces it with the row that can never play at all.
        [TestCase(
            "track-start-frame",
            "StartFrame 1 is at or past the owning clip's Duration 1")]
        [TestCase(
            "track-inverted-crop",
            "crop window [2, 2) is empty or inverted")]
        public void AnimationExportValidation_FailsDuringClientLoad(
            string invalidCase,
            string expectedMessage)
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            switch (invalidCase)
            {
                case "fps":
                    ((NumberMemberValue)data.values["parent-clip-fps"]).value = 0;
                    break;
                case "duplicate-frame":
                    ((ArrayMemberValue)data.values["parent-clip-frames"]).value =
                        new[] { "parent-frame-0", "duplicate-parent-frame" };
                    data.values["duplicate-parent-frame"] = new ObjectMemberValue
                    {
                        id = "duplicate-parent-frame",
                        classId = ((ObjectMemberValue)data.values["parent-frame-0"]).classId,
                        value = new Dictionary<string, string>
                        {
                            ["Index"] = "duplicate-parent-frame-index",
                        },
                    };
                    data.values["duplicate-parent-frame-index"] =
                        new NumberMemberValue
                        {
                            id = "duplicate-parent-frame-index",
                            value = 0,
                        };
                    break;
                case "track-start-frame":
                    ((NumberMemberValue)data.values["track-parent-duration"]).value = 1;
                    break;
                case "track-inverted-crop":
                    ((ObjectMemberValue)data.values["track-parent-child"])
                        .value!["OffsetStartIndex"] = "track-crop-start";
                    ((ObjectMemberValue)data.values["track-parent-child"])
                        .value!["OffsetEndIndex"] = "track-crop-end";
                    data.values["track-crop-start"] =
                        new NumberMemberValue { id = "track-crop-start", value = 2 };
                    data.values["track-crop-end"] =
                        new NumberMemberValue { id = "track-crop-end", value = 2 };
                    break;
                default:
                    Assert.Fail($"Unknown invalid case '{invalidCase}'.");
                    break;
            }

            var error = Assert.Throws<InvalidOperationException>(() =>
                NeoTestSaveStack.ClientFromSchema(data));

            StringAssert.Contains(expectedMessage, error!.Message);
        }

        [Test]
        public void AnimationExportValidation_RejectsActionOutsideTargetMergedSchema()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            data.classes["animation-frame-class"].schema["Actions"] =
                "animation-actions-member";
            data.members["animation-actions-member"] = new ListMember
            {
                id = "animation-actions-member",
                projectId = "project-a",
                name = "Actions",
                kind = MemberKind.List,
                entryMemberId = "animation-action-entry-member",
            };
            data.members["animation-action-entry-member"] = new FunctionRefMember
            {
                id = "animation-action-entry-member",
                projectId = "project-a",
                name = "Action",
                kind = MemberKind.FunctionRef,
            };
            data.members["foreign-action"] = new FunctionMember
            {
                id = "foreign-action",
                projectId = "project-a",
                name = "ForeignAction",
                kind = MemberKind.Function,
                returnTypeInfo = new VoidTypeInfo
                {
                    type = MemberKind.Void,
                    required = true,
                },
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = NeoFunctionDispatchKind.Synchronous,
            };
            ((ObjectMemberValue)data.values["parent-frame-0"]).value!["Actions"] =
                "parent-frame-actions";
            data.values["parent-frame-actions"] = new ArrayMemberValue
            {
                id = "parent-frame-actions",
                value = new[] { "parent-frame-action" },
            };
            data.values["parent-frame-action"] = new ObjectMemberValue
            {
                id = "parent-frame-action",
                value = new Dictionary<string, string>
                {
                    ["functionMemberId"] = "foreign-action",
                },
            };

            var error = Assert.Throws<InvalidOperationException>(() =>
                NeoTestSaveStack.ClientFromSchema(data));

            StringAssert.Contains("outside target class", error!.Message);
            StringAssert.Contains("foreign-action", error.Message);
        }

        [Test]
        public void AnimationExportValidation_ValidatesInheritedClosedGenericClipPlacement()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            const string paramId = "animation-target-param";
            data.classes["generic-animation-owner"] = new NeoSchemaClass
            {
                id = "generic-animation-owner",
                projectId = "project-a",
                name = "GenericAnimationOwner",
                Modifier = NeoClassModifierKind.Abstract,
                schema = new Dictionary<string, string>
                {
                    ["InheritedClip"] = "generic-animation-slot",
                },
                genericParams = new List<GenericParamDeclaration>
                {
                    new() { id = paramId, name = "TClip" },
                },
            };
            data.classes["closed-animation-owner"] = new NeoSchemaClass
            {
                id = "closed-animation-owner",
                projectId = "project-a",
                name = "ClosedAnimationOwner",
                extendsClassId = "generic-animation-owner",
                schema = new Dictionary<string, string>(),
                extendsGenericBindings = new Dictionary<string, TypeBinding>
                {
                    [paramId] = TestTypeBindings.Class("animation-clip-class", required: false),
                },
            };
            data.members["generic-animation-slot"] = new GenericMember
            {
                id = "generic-animation-slot",
                projectId = "project-a",
                name = "InheritedClip",
                kind = MemberKind.Generic,
                genericParamId = paramId,
                valueId = "inherited-invalid-clip",
            };
            data.values["inherited-invalid-clip"] = new ObjectMemberValue
            {
                id = "inherited-invalid-clip",
                classId = "animation-clip-class",
                value = new Dictionary<string, string>
                {
                    ["FPS"] = "inherited-invalid-fps",
                    ["Duration"] = "inherited-invalid-duration",
                    ["Frames"] = "inherited-invalid-frames",
                    ["Tracks"] = "inherited-invalid-tracks",
                },
            };
            data.values["inherited-invalid-fps"] = new NumberMemberValue
            {
                id = "inherited-invalid-fps",
                value = 0,
            };
            data.values["inherited-invalid-duration"] = new NumberMemberValue
            {
                id = "inherited-invalid-duration",
                value = 1,
            };
            data.values["inherited-invalid-frames"] = new ArrayMemberValue
            {
                id = "inherited-invalid-frames",
                value = Array.Empty<string>(),
            };
            data.values["inherited-invalid-tracks"] = new ArrayMemberValue
            {
                id = "inherited-invalid-tracks",
                value = Array.Empty<string>(),
            };

            var error = Assert.Throws<InvalidOperationException>(() =>
                NeoTestSaveStack.ClientFromSchema(data));

            StringAssert.Contains("InheritedClip", error!.Message);
            StringAssert.Contains("FPS must be at least 1", error.Message);
        }

        [Test]
        public void AnimationClipExposesItsAuthoredFPS()
        {
            var data = BuildPlacementAnimationProjectData();
            ((NumberMemberValue)data.values["parent-clip-fps"]).value = 24;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var target = (TestComposedObject)SpawnAnimationTestObject(client).Info;

            Assert.AreEqual(24, NeoGeneratedTypesSupport.GetAnimationClip(target, "Animate").FPS);
        }

        [Test]
        public void VariantApplication_LeavesTheReceiversPlayingClipAlone()
        {
            // P67 §7.2. Applying a variant writes members; it does not end the
            // object's life. The short-lived wrapper the application borrows
            // over the receiver's node must therefore NOT release the backing
            // value's clips when it is disposed — `ReleaseAnimationClips` is
            // keyed on the value identity, not on the wrapper.
            ProjectData data = BuildPlacementAnimationProjectData();
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            var target = (TestComposedObject)placed.Info;
            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(target, "Animate");
            clip.PlayLoop();

            using (var borrowed = new NeoVariantTargetValue(
                       client,
                       target.BackingNode,
                       target.ValueOwnership))
            {
                Assert.IsNotNull(borrowed);
            }

            Assert.IsTrue(clip.IsPlaying);
            Assert.AreSame(
                clip,
                NeoGeneratedTypesSupport.GetAnimationClip(target, "Animate"));
        }

        [Test]
        public void AnimationCacheInvalidation_StopsPlayersAndRebuildsHandles()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            var target = (TestComposedObject)placed.Info;
            NeoAnimationClip<TestComposedObject> first =
                NeoGeneratedTypesSupport.GetAnimationClip(target, "Animate");
            first.PlayLoop();

            NeoClient.InvalidateAllAnimationClips();
            NeoAnimationClip<TestComposedObject> replacement =
                NeoGeneratedTypesSupport.GetAnimationClip(target, "Animate");

            Assert.IsFalse(first.IsPlaying);
            Assert.AreNotSame(first, replacement);
        }

        [Test]
        public void AnimationTargetRelease_AllowsOnStopToMutateClipCache()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            var target = (TestComposedObject)placed.Info;
            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(target, "Animate");
            clip.OnStop += client.InvalidateAnimationClips;
            clip.PlayLoop();

            Assert.DoesNotThrow(target.Dispose);
            Assert.IsFalse(clip.IsPlaying);
        }

        [Test]
        public void AnimationOverride_SaveOwnedLeafWritesOnlyToSaveOverlay()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            data.members["object-position-member"].DeclaredStorage = NeoMemberStorage.Save;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            string positionId = PlacedChildPositionId(client, placed.InstanceId.Value);

            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(
                    (TestComposedObject)placed.Info,
                    "Animate");
            clip.PlayOnce();

            Assert.AreEqual(
                9,
                ((Vector3MemberValue)client.saveValues[positionId]).value!.x);
            Assert.IsFalse(client.sessionValues.ContainsKey(positionId));
        }

        [Test]
        public void AnimationChildTrack_BackwardBoomerangUsesResolvedChildFrames()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            ((NumberMemberValue)data.values["child-clip-duration"]).value = 2;
            ((ArrayMemberValue)data.values["child-clip-frames"]).value =
                new[] { "child-frame-0", "child-frame-1" };
            // Exactly as long as the child, since P48 §2.3 stops a track
            // writing once its window is exhausted rather than clamping it to
            // the child's last frame. A third parent frame would now be a
            // no-write frame, which is a different assertion (see
            // AnimationChildTrack_HoldTailDoesNotRewriteUnchangedChildFrame).
            ((NumberMemberValue)data.values["track-parent-duration"]).value = 2;
            ((NumberMemberValue)data.values["track-parent-child-start"]).value = 0;
            data.values["child-frame-1"] = new ObjectMemberValue
            {
                id = "child-frame-1",
                classId = ((ObjectMemberValue)data.values["child-frame-0"]).classId,
                value = new Dictionary<string, string>
                {
                    ["Index"] = "child-frame-1-index",
                    ["Overrides"] = "child-frame-1-values",
                },
            };
            data.values["child-frame-1-index"] = new NumberMemberValue
            {
                id = "child-frame-1-index",
                value = 1,
            };
            data.values["child-frame-1-values"] = new ObjectMemberValue
            {
                id = "child-frame-1-values",
                classId = ObjectClassId,
                value = new Dictionary<string, string>
                {
                    ["Position"] = "child-frame-1-position",
                },
            };
            data.values["child-frame-1-position"] = new Vector3MemberValue
            {
                id = "child-frame-1-position",
                value = new NeoVector3Value { x = 8, y = 0, z = 0 },
            };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            string positionId = PlacedChildPositionId(client, placed.InstanceId.Value);
            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(
                    (TestComposedObject)placed.Info,
                    "TrackAnimate");

            clip.PlayLoop(
                NeoPlayMode.Boomerang,
                NeoPlayDirection.Reverse);
            Assert.AreEqual(
                8,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x);
            clip.Tick(0.1f);
            Assert.AreEqual(
                7,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x);
            clip.Tick(0.1f);
            Assert.AreEqual(
                8,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x);
            clip.Tick(0.1f);
            Assert.AreEqual(
                7,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x);
        }

        /// <summary>
        /// P48 §2.1 / acceptance 5: a child <b>clip</b> plays reversed inside a
        /// parent, authored entirely on the track row. The reversal is
        /// <c>t → (D − 1) − t</c> over the child's resolved timeline, so the
        /// parent's first frame shows the child's last.
        /// </summary>
        [Test]
        public void AnimationChildTrack_ReversePlaysTheChildTimelineBackwards()
        {
            ProjectData data = TwoFrameChildClipAnimationProjectData();
            ((ObjectMemberValue)data.values["track-parent-child"])
                .value!["Direction"] = "track-direction-reverse";
            data.values["track-direction-reverse"] = new ArrayMemberValue
            {
                id = "track-direction-reverse",
                value = new[] { NeoPlayDirection.Reverse.OptionId() },
            };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            string positionId = PlacedChildPositionId(client, placed.InstanceId.Value);
            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(
                    (TestComposedObject)placed.Info,
                    "TrackAnimate");

            clip.PlayOnce();
            Assert.AreEqual(
                8,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x,
                "a reversed child clip enters at its LAST frame");
            clip.Tick(0.1f);
            Assert.AreEqual(
                7,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x);
        }

        /// <summary>
        /// P48 §2.3 / acceptance 6: the crop window's edges are the two
        /// offsets, applied in the child's own frame space.
        /// </summary>
        [Test]
        public void AnimationChildTrack_CropWindowTrimsTheChildTimeline()
        {
            ProjectData data = TwoFrameChildClipAnimationProjectData();
            ((ObjectMemberValue)data.values["track-parent-child"])
                .value!["OffsetStartIndex"] = "track-crop-start";
            data.values["track-crop-start"] =
                new NumberMemberValue { id = "track-crop-start", value = 1 };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            string positionId = PlacedChildPositionId(client, placed.InstanceId.Value);
            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(
                    (TestComposedObject)placed.Info,
                    "TrackAnimate");

            clip.PlayOnce();
            Assert.AreEqual(
                8,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x,
                "cropping the first frame out starts the lane on the second");
            // Frame 1 is past the one-frame window, so the track writes nothing
            // and the member keeps its last value rather than replaying.
            ((Vector3MemberValue)client.sessionValues[positionId]).value!.x = 42;
            clip.Tick(0.1f);
            Assert.AreEqual(
                42,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x);
        }

        /// <summary>
        /// P48 §2.3 / acceptance 6: P29's fit error is deleted. A child track
        /// whose content runs past the owning clip's end loads, compiles, and
        /// plays — the tail simply truncates.
        /// </summary>
        [Test]
        public void AnimationChildTrack_OverrunTruncatesInsteadOfFailingTheLoad()
        {
            ProjectData data = TwoFrameChildClipAnimationProjectData();
            // Two child frames scheduled from parent frame 1 of a 2-frame
            // parent: the second child frame lands at parent frame 2, past the
            // end. P29 rejected this document outright.
            ((NumberMemberValue)data.values["track-parent-child-start"]).value = 1;

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            string positionId = PlacedChildPositionId(client, placed.InstanceId.Value);
            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(
                    (TestComposedObject)placed.Info,
                    "TrackAnimate");

            clip.PlayOnce();
            Assert.AreEqual(
                1,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x,
                "nothing plays before StartFrame");
            clip.Tick(0.1f);
            Assert.AreEqual(
                7,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x,
                "the first child frame still plays; only the tail truncates");
        }

        /// <summary>
        /// The placement fixture with a two-frame child clip and a parent whose
        /// Duration matches it, so a direction or crop change is the only
        /// variable between the tests above.
        /// </summary>
        private static ProjectData TwoFrameChildClipAnimationProjectData()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            ((NumberMemberValue)data.values["child-clip-duration"]).value = 2;
            ((ArrayMemberValue)data.values["child-clip-frames"]).value =
                new[] { "child-frame-0", "child-frame-1" };
            ((NumberMemberValue)data.values["track-parent-duration"]).value = 2;
            ((NumberMemberValue)data.values["track-parent-child-start"]).value = 0;
            data.values["child-frame-1"] = new ObjectMemberValue
            {
                id = "child-frame-1",
                classId = ((ObjectMemberValue)data.values["child-frame-0"]).classId,
                value = new Dictionary<string, string>
                {
                    ["Index"] = "child-frame-1-index",
                    ["Overrides"] = "child-frame-1-values",
                },
            };
            data.values["child-frame-1-index"] =
                new NumberMemberValue { id = "child-frame-1-index", value = 1 };
            data.values["child-frame-1-values"] = new ObjectMemberValue
            {
                id = "child-frame-1-values",
                classId = ObjectClassId,
                value = new Dictionary<string, string>
                {
                    ["Position"] = "child-frame-1-position",
                },
            };
            data.values["child-frame-1-position"] = new Vector3MemberValue
            {
                id = "child-frame-1-position",
                value = new NeoVector3Value { x = 8, y = 0, z = 0 },
            };
            return data;
        }

        [Test]
        public void AnimationChildTrack_HoldTailDoesNotRewriteUnchangedChildFrame()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            ((NumberMemberValue)data.values["track-parent-duration"]).value = 4;
            ((NumberMemberValue)data.values["track-parent-child-start"]).value = 0;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            string positionId = PlacedChildPositionId(client, placed.InstanceId.Value);
            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(
                    (TestComposedObject)placed.Info,
                    "TrackAnimate");

            clip.PlayOnce();
            Assert.AreEqual(
                7,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x);
            ((Vector3MemberValue)client.sessionValues[positionId]).value!.x = 42;
            clip.Tick(0.1f);
            clip.Tick(0.1f);

            Assert.AreEqual(
                42,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x,
                "the child hold tail must not re-apply the same last frame");
        }

        [Test]
        public void AnimationClipWritesToADisabledObjectJustAsItDoesToAnEnabledOne()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            var target = (TestComposedObject)placed.Info;
            string positionId = PlacedChildPositionId(client, placed.InstanceId.Value);
            // Visibility, not lifecycle: a hidden slot is still a live value.
            target.Enabled = false;

            NeoAnimationClip<TestComposedObject> clip =
                NeoGeneratedTypesSupport.GetAnimationClip(target, "Animate");
            clip.PlayOnce();

            Assert.AreEqual(
                9,
                ((Vector3MemberValue)client.sessionValues[positionId]).value!.x,
                "a visibility flag must never gate value writes");
            Assert.IsFalse(target.Enabled, "playback must not touch Enabled");
        }

        private static DelegateMemberValue AnimationSelectorValue(
            string id,
            string selectedValueId) => new()
            {
                id = id,
                createdAt = "x",
                updatedAt = "x",
                value = new NeoDelegateValue
                {
                    code = $"() => Reference(id: \"{selectedValueId}\", withProvenance: true)",
                    action = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[]
                        {
                            AnimationEnvelopeVariable("__this__"),
                            AnimationEnvelopeVariable("__root__"),
                        },
                        instructions = new Instruction[]
                        {
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = new ReferencePointer
                                {
                                    type = PointerKind.Reference,
                                    valueId = selectedValueId,
                                    withProvenance = true,
                                },
                            },
                        },
                        typeInfo = new ClassTypeInfo
                        {
                            type = MemberKind.Class,
                            required = true,
                            classId = ObjectClassId,
                        },
                    },
                },
            };

        private static Variable AnimationEnvelopeVariable(string id) => new()
        {
            id = id,
            typeInfo = new PrimitiveTypeInfo
            {
                type = MemberKind.Null,
                required = false,
            },
            pointer = new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = false,
                    },
                    value = JValue.CreateNull(),
                },
            },
        };

        private static NeoObjectProjection SpawnAnimationTestObject(NeoClient client, Vector2Int? cell = null)
        {
            NeoTileGridPrimitive primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string>
                {
                    [typeof(TestComposedObject)] = ObjectClassId,
                });
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });
            var asset = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories())!;
            Assert.IsTrue(layer.SpawnClone(cell ?? new Vector2Int(4, 5), asset).Ok);
            return layer.GetObjectProjection(cell ?? new Vector2Int(4, 5))!;
        }

        [Test]
        public void SchemaNineSharedLayerClassCreatesDistinctGridBoundInstances()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.values["winter-grid"] = new ObjectMemberValue
            {
                id = "winter-grid",
                classId = GridClassId,
                value = new Dictionary<string, string>
                {
                    ["Children"] = "winter-grid-children",
                },
            };
            data.values["winter-grid-children"] = new ArrayMemberValue
            {
                id = "winter-grid-children",
                value = new[] { "winter-background-link" },
            };
            data.values["winter-background-link"] = new ObjectMemberValue
            {
                id = "winter-background-link",
                classId = TileLayerLinkClassId,
                value = new Dictionary<string, string>
                {
                    ["layerClassId"] = BackgroundLayerClassId,
                    ["Tiles"] = "winter-background-tiles",
                },
            };
            data.values["winter-background-tiles"] = new ArrayMemberValue
            {
                id = "winter-background-tiles",
                value = Array.Empty<string>(),
            };
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var town = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                writableFactories);
            var winter = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "winter-grid",
                factories,
                writableFactories);

            var townLayer = town.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });
            var winterLayer = winter.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            Assert.AreEqual(townLayer.GetType(), winterLayer.GetType());
            Assert.AreNotSame(townLayer, winterLayer);
            Assert.AreEqual("background-layer-override", townLayer.LayerOverrideValueId);
            Assert.IsNull(winterLayer.LayerOverrideValueId);
        }

        [Test]
        public void SchemaNineLayerLinkRelationRoutesClassBackedTilesAndSubscriptions()
        {
            var client = NeoTestSaveStack.ClientFromSchema(
                BuildClassBackedTileGridProjectData());
            SeedWritableTileLayerLink(client);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var source = (TestTileLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-floor-link",
                factories,
                writableFactories)!;
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                writableFactories);
            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });
            var tile = layer.GetTileProjection(new Vector2Int(9, 22));
            Assert.NotNull(tile);
            Assert.AreEqual(BackgroundLayerClassId, tile!.LayerId);
            Assert.AreEqual("floor-local", tile.Info.valueId);
            var sprite = CreateTestSprite("schema-nine-live-linked");
            ((TestTile)tile.Info).Sprite = sprite;
            var content = new TestTileGridContent(primitive, new[] { layer });
            var go = new GameObject("NeoTileGridRenderer schema-nine source clear test");
            var changed = 0;

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);
                using var subscription = layer.OnChanged(_ => changed++);
                var tilemap = go.GetComponentInChildren<Tilemap>();

                Assert.NotNull(tilemap);
                Assert.NotNull(tilemap!.GetTile(new Vector3Int(9, 22, 0)));

                source.ClearTiles();

                Assert.AreEqual(1, changed);
                Assert.IsNull(layer.GetTileProjection(new Vector2Int(9, 22)));
                Assert.IsNull(tilemap.GetTile(new Vector3Int(9, 22, 0)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite.texture);
                UnityEngine.Object.DestroyImmediate(sprite);
            }
        }

        [Test]
        public void SchemaNineMultipleDirectSourceLinksAggregateAndKeepPrimaryWriteOwner()
        {
            ProjectData data = BuildClassBackedTileGridProjectData();
            var backgroundLink = (ObjectMemberValue)data.values["background-link"];
            backgroundLink.value!.Remove("layerOverrideValueId");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoTileGridPrimitive.ResolveForSave(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });
            var layer = primitive.BindWritableTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            Assert.NotNull(layer.GetTileProjection(new Vector2Int(12, 13)));

            var placed = layer.Place<TestTile>(new Vector2Int(14, 15));

            Assert.IsTrue(placed.Ok, placed.Message);
            var created = layer.GetTileProjection(new Vector2Int(14, 15));
            Assert.NotNull(created);
            Assert.IsTrue(client.TryTileAddress(created!.InstanceId.Value, out var address));
            var placement = (ObjectMemberValue)client.saveValues[address.range.Row.id];
            Assert.AreEqual("background-link-tiles", placement.containerId);
            Assert.AreNotEqual("blocked-path-tiles", placement.containerId);
        }

        [Test]
        public void TilePlacementRetainsSaveOverlayWhenAllSourceLinksAreImmutable()
        {
            ProjectData data = BuildClassBackedTileGridProjectData();
            data.classes[TileLayerLinkClassId].allowedStorage = NeoMemberStorage.Immutable;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });
            var layer = primitive.BindWritableTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
            var result = layer.Place<TestTile>(new Vector2Int(14, 15));
            Assert.IsTrue(result.Ok, result.Message);
            var tile = layer.GetTileProjection(new Vector2Int(14, 15));
            Assert.IsTrue(client.TryTileAddress(tile!.InstanceId.Value, out var address));
            Assert.AreEqual("background-link-tiles", client.saveValues[address.range.Row.id].containerId);
            Assert.IsFalse(data.values.ContainsKey(tile.InstanceId.Value), "Tile overlays must not change authored values.");
        }

        [Test]
        public void DirectPlacementSkipsImmutableSourceLinks()
        {
            ProjectData data = BuildClassBackedTileGridProjectData();
            var original = (ListMember)data.members["tile-layer-link-tiles-member"];
            var immutable = (ListMember)original.ShallowClone();
            immutable.id = "immutable-link-tiles";
            immutable.Storage = NeoMemberStorage.Immutable;
            data.members[immutable.id] = immutable;
            data.classes["immutable-link"] = new NeoSchemaClass
            {
                id = "immutable-link",
                extendsClassId = TileLayerLinkClassId,
                schema = new Dictionary<string, string> { ["Tiles"] = immutable.id },
            };
            ((ObjectMemberValue)data.values["background-link"]).classId = "immutable-link";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });
            var layer = primitive.BindWritableTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
            var result = layer.Place<TestTile>(new Vector2Int(14, 15));
            Assert.IsTrue(result.Ok, result.Message);
            var tile = layer.GetTileProjection(new Vector2Int(14, 15));
            Assert.IsTrue(client.TryTileAddress(tile!.InstanceId.Value, out var address));
            Assert.AreEqual("blocked-path-tiles", client.saveValues[address.range.Row.id].containerId);
        }

        [Test]
        public void TileLayerLinkPayloadsResolveThroughCurrentObjectPosition()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var factories = BuildClassBackedReadOnlyFactories();
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                BuildClassBackedWritableFactories());

            var tiles = primitive.GetTileProjections(BackgroundLayerClassId, TileClassId);
            var candidates = primitive.GetTileCandidates<TestTile>(
                BackgroundLayerClassId,
                new Vector2Int(9, 22),
                TileClassId);

            Assert.AreEqual(3, tiles.Count, "all class-backed sources should aggregate");
            var projected = tiles.Single(tile => tile.SourceTileLayerLinkId == "shop-floor-link");
            Assert.AreEqual(new Vector2Int(9, 22), projected.Cell);
            Assert.AreEqual(NeoTileOutputSourceKind.TileLayerLink, projected.SourceKind);
            Assert.AreEqual("shop-1:shop-floor-link:floor-local", projected.InstanceId.Value);
            Assert.AreEqual("shop-1", projected.SourceObjectInstanceId);
            Assert.IsInstanceOf<TestTile>(projected.Info);
            Assert.AreEqual(1, candidates.Count, "only the projected source occupies (9, 22)");
            Assert.AreEqual(NeoTileOutputSourceKind.TileLayerLink, candidates[0].SourceKind);
        }

        [Test]
        public void CarriedTileLayerLinksFlattenThroughNestedObjectsAtTheirSummedPositions()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildNestedCarriedLinkProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());

            var nested = primitive.GetTileProjections(BackgroundLayerClassId, TileClassId)
                .Single(tile => tile.SourceTileLayerLinkId == "part-link");

            Assert.AreEqual(new Vector2Int(14, 21), nested.Cell, "shop (10, 20) + part (3, 1) + link (1, 0) + cell (0, 0)");
            Assert.AreEqual("shop-1", nested.SourceObjectInstanceId);
        }

        private static ProjectData OverlappingTerrain(int groundSize, int floorSize)
        {
            var data = BuildNestedCarriedLinkProjectData();
            data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
            data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            ((ArrayMemberValue)data.values["shop-1-children"]).value = new[] { "shop-part" };
            ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "background-link", "objects-link" };
            var ground = (ObjectMemberValue)data.values["class-backed-placement"];
            ground.tileSize = new[] { groundSize, groundSize };
            ground.tilePlacedAt = 1;
            var top = (ObjectMemberValue)data.values["part-tile"];
            top.tilePlacedAt = 2;
            if (floorSize > 0)
                top.tileSize = new[] { floorSize, floorSize };
            return data;
        }

        [Test]
        public void RenderedFloorConvertsWithoutChangingTheGroundBelow()
        {
            var data = OverlappingTerrain(20, 20);
            ((Vector2MemberValue)data.values["class-backed-placement-cell"]).value = new NeoVector2Value { x = 14, y = 21 };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writable = BuildClassBackedWritableFactories();
            var dry = CreateTestSprite("ground");
            var wet = CreateTestSprite("floor");
            var go = new GameObject("Floor");
            try
            {
                factories[TileClassId] = (c, n) => new TestTile(c, n) { Sprite = dry };
                factories[OtherTileClassId] = (c, n) => new TestTile(c, n) { Sprite = wet };
                var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, writable);
                var layer = grid.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
                go.AddComponent<NeoTileGridRenderer>().Render(new TestTileGridContent(grid, new[] { layer }));
                var map = go.GetComponentInChildren<UnityEngine.Tilemaps.Tilemap>();
                Assert.AreEqual(400, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), TileClassId, OtherTileClassId, BackgroundLayerClassId, grid, whole: true));
                for (int i = 0; i < 400; i++)
                    Assert.AreSame(wet, map.GetSprite(new Vector3Int(14 + i % 20, 21 + i / 20, 0)));
                var part = NeoGeneratedTypesSupport.AsWritable(((NeoGeneratedClassValue)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-part", factories, writable)!).BackingNode);
                NeoGeneratedTypesSupport.SetValue(part, "Position", NeoValueWritePayload.FromValue(new Vector3(23, 1, 0)));
                for (int i = 0; i < 400; i++)
                {
                    Assert.AreSame(dry, map.GetSprite(new Vector3Int(14 + i % 20, 21 + i / 20, 0)));
                    Assert.AreSame(wet, map.GetSprite(new Vector3Int(34 + i % 20, 21 + i / 20, 0)));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(dry);
                DestroyTestSprite(wet);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConvertingOverlappingTerrainOnlyEditsWinnersAndMovementRevealsTheGround(bool rectangle)
        {
            var data = OverlappingTerrain(32, rectangle ? 2 : 0);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writable = BuildClassBackedWritableFactories();
            var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, writable);
            var layer = grid.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
            var changes = new List<NeoTileLayerChangedArgs>();
            using var sub = layer.OnChanged(changes.Add);
            var cell = new Vector2Int(14, 21);
            var before = layer.GetTile(cell)!.valueId;
            int Rain() => client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), TileClassId, OtherTileClassId, BackgroundLayerClassId, grid, whole: true);
            int Brush(string from, string to) => client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), from, to, BackgroundLayerClassId, grid, center: cell, offsets: new[] { Vector2Int.zero });
            Assert.AreEqual(1, Brush(TileClassId, OtherTileClassId));
            Assert.AreEqual(OtherTileClassId, layer.GetTile(cell)!.classId);
            Assert.AreEqual(1, Brush(OtherTileClassId, TileClassId));
            changes.Clear();
            Assert.AreEqual(1024, Rain());
            Assert.AreEqual(1024, changes.Single().ChangedCells.Distinct().Count());
            Assert.AreEqual(0, Rain());
            // The first edit can create Save shadows. Subsequent class-only
            // edits must reuse the index even with a carried winner.
            var originalIndex = grid.LookupCache.TileRanges(BackgroundLayerClassId);
            Assert.AreEqual(1024, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), OtherTileClassId, TileClassId, BackgroundLayerClassId, grid, whole: true));
            Assert.AreEqual(1024, Rain());
            Assert.AreSame(originalIndex, grid.LookupCache.TileRanges(BackgroundLayerClassId));
            Assert.AreEqual(OtherTileClassId, layer.GetTile(cell)!.classId);
            var part = NeoGeneratedTypesSupport.AsWritable(((NeoGeneratedClassValue)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-part", factories, writable)!).BackingNode);
            NeoGeneratedTypesSupport.SetValue(part, "Position", NeoValueWritePayload.FromValue(new Vector3(5f, 1f, 0f)));
            Assert.IsEmpty(changes.Last().CellsToClear);
            Assert.AreEqual(TileClassId, layer.GetTile(cell)!.classId);
            Assert.AreEqual(before, layer.GetTile(new Vector2Int(16, 21))!.valueId);
            Assert.AreEqual(rectangle ? 4 : 1, Rain());
            Assert.AreEqual(1024, layer.GetTiles().Count());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CarriedTilesFollowEnabledAndNestedPositionWrites(bool range)
        {
            var data = BuildNestedCarriedLinkProjectData();
            if (range)
                ((ObjectMemberValue)data.values["part-tile"]).tileSize = new[] { 1, 1 };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, writableFactories);
            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
            var changes = new List<NeoTileLayerChangedArgs>();
            using var subscription = layer.OnChanged(changes.Add);
            NeoMemberClassWritable Writable(string id) => NeoGeneratedTypesSupport.AsWritable(
                ((NeoGeneratedClassValue)NeoGeneratedTypesSupport.ResolveClassValue(client, id, factories, writableFactories)!).BackingNode);
            Vector2Int? NestedCell() => primitive.GetTileProjections(BackgroundLayerClassId, TileClassId)
                .SingleOrDefault(tile => tile.SourceTileLayerLinkId == "part-link")?.Cell;
            Assert.AreEqual(new Vector2Int(14, 21), NestedCell());

            var part = Writable("shop-part");
            var partEnabled = part.Get<NeoMemberBoolWritable>("Enabled");
            Vector2Int? cellSeenByHandler = new Vector2Int(-1, -1);
            partEnabled.OnChanged += _ => cellSeenByHandler = NestedCell();
            partEnabled.Set(false);
            Assert.IsNull(NestedCell(), "a disabled part carries no tiles");
            Assert.IsNull(cellSeenByHandler, "value handlers already read the re-flattened grid");
            CollectionAssert.AreEqual(new[] { new Vector2Int(14, 21) }, changes.Single().CellsToClear);

            part.Get<NeoMemberBoolWritable>("Enabled").Set(true);
            Assert.AreEqual(new Vector2Int(14, 21), NestedCell());

            NeoGeneratedTypesSupport.SetValue(part, "Position", NeoValueWritePayload.FromValue(new Vector3(5f, 1f, 0f)));
            Assert.AreEqual(new Vector2Int(16, 21), NestedCell(), "a nested Position write moves the carried tiles");
            CollectionAssert.AreEqual(new[] { new Vector2Int(14, 21) }, changes.Last().CellsToClear);
            CollectionAssert.AreEqual(new[] { new Vector2Int(16, 21) }, changes.Last().CellsToSetOrRefresh);

            NeoGeneratedTypesSupport.SetValue(Writable("part-link"), "Enabled", NeoValueWritePayload.FromValue(false));
            Assert.IsNull(NestedCell(), "a disabled link carries no tiles");
            NeoGeneratedTypesSupport.SetValue(Writable("part-link"), "Enabled", NeoValueWritePayload.FromValue(true));

            Writable("shop-1").Get<NeoMemberBoolWritable>("Enabled").Set(false);
            Assert.IsEmpty(primitive.GetTileProjections(BackgroundLayerClassId, TileClassId)
                .Where(tile => tile.SourceObjectInstanceId == "shop-1"), "a disabled placed object carries no tiles");
        }

        [Test]
        public void TileLayerLinkPayloadsStopResolvingWhenSourceTilesAreCleared()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            SeedWritableTileLayerLink(client);
            var readOnlyFactories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var source = (TestTileLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-floor-link",
                readOnlyFactories,
                writableFactories)!;
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                readOnlyFactories,
                writableFactories);

            Assert.AreEqual(
                3,
                primitive.GetTileProjections(BackgroundLayerClassId, TileClassId).Count,
                "fixture should expose direct, projected, and blocked-path tiles before clear");

            source.ClearTiles();

            var remaining = primitive.GetTileProjections(BackgroundLayerClassId, TileClassId);
            Assert.AreEqual(2, remaining.Count);
            Assert.IsFalse(remaining.Any(tile => tile.SourceTileLayerLinkId == "shop-floor-link"));
        }

        [Test]
        public void LayerSubscriptionObservesListWritesBeforeFirstQuery()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            SeedWritableTileLayerLink(client);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, writableFactories);
            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId, new[] { TileClassId });
            int changes = 0;
            using var subscription = layer.OnChanged(change =>
            {
                changes++;
                CollectionAssert.AreEqual(new[] { new Vector2Int(9, 22) }, change.CellsToClear);
                Assert.IsEmpty(change.CellsToSetOrRefresh);
            });
            var source = (TestTileLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client, "shop-floor-link", factories, writableFactories)!;

            source.ClearTiles();

            Assert.AreEqual(1, changes);
        }

        [Test]
        public void Render_RawTileConversionChangesSpriteOnceAndKeepsOtherCells()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var beforeSprite = CreateTestSprite("before-conversion");
            var afterSprite = CreateTestSprite("after-conversion");
            var factories = BuildClassBackedReadOnlyFactories();
            factories[TileClassId] = (c, n) => new TestTile(c, n) { Sprite = beforeSprite };
            factories[OtherTileClassId] = (c, n) => new TestTile(c, n) { Sprite = afterSprite };
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                factories, BuildClassBackedWritableFactories());
            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId, new[] { TileClassId });
            var content = new TestTileGridContent(primitive, new[] { layer });
            var go = new GameObject("Raw tile conversion");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);
                var tilemap = go.GetComponentInChildren<Tilemap>();
                var cell = new Vector3Int(2, 3, 0);
                var otherCell = new Vector3Int(9, 22, 0);
                var originalTile = tilemap.GetTile(cell);
                Assert.AreSame(originalTile, tilemap.GetTile(otherCell), "One tile asset per class.");
                int changes = 0;
                using var subscription = layer.OnChanged(change =>
                {
                    changes++;
                    CollectionAssert.AreEqual(new[] { new Vector2Int(2, 3) }, change.ChangedCells);
                });

                client.ConvertTile(NeoValueOwnership.Save, "class-backed-placement", OtherTileClassId);

                Assert.AreEqual(1, changes);
                Assert.AreSame(afterSprite, tilemap.GetSprite(cell));
                Assert.AreSame(originalTile, tilemap.GetTile(otherCell));
                Assert.AreEqual("class-backed-placement", layer.GetTile(new Vector2Int(2, 3))!.valueId);
                client.ConvertTile(NeoValueOwnership.Save, "class-backed-placement", TileClassId);
                Assert.AreEqual(2, changes);
                Assert.AreSame(originalTile, tilemap.GetTile(cell));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(beforeSprite);
                DestroyTestSprite(afterSprite);
            }
        }

        [TestCase(64)]
        [TestCase(512)]
        public void RepeatedTileConversionsReuseTheIndexAndDoNotReadUnchangedPlacements(int count)
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            var entries = new List<string> { "class-backed-placement" };
            for (int i = 0; i < count; i++)
            {
                string id = $"conversion-{i}";
                entries.Add(id);
                data.values[id] = new ObjectMemberValue
                {
                    id = id,
                    classId = TileClassId,
                    containerId = "background-link-tiles",
                    value = new Dictionary<string, string> { ["Cell"] = id + "-cell" },
                };
                data.values[id + "-cell"] = new Vector2MemberValue
                {
                    id = id + "-cell",
                    value = new NeoVector2Value { x = i + 100, y = 0 },
                };
            }
            ((ArrayMemberValue)data.values["background-link-tiles"]).value = entries.ToArray();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var records = primitive.LookupCache.TileRecords(BackgroundLayerClassId);
            // The first write lazily builds the client's immutable authored
            // inference index. Warm that one-time O(project) initialization
            // before measuring repeated conversions.
            client.ConvertTile(NeoValueOwnership.Save, "class-backed-placement", OtherTileClassId);
            client.ConvertTile(NeoValueOwnership.Save, "class-backed-placement", TileClassId);
            int notifications = 0;
            using var subscription = primitive.OnChanged(change =>
            {
                notifications++;
                Assert.AreEqual(1, change.TileLayers.Count);
                Assert.AreEqual(1, change.TileLayers[0].ChangedCells.Count);
            });
            client.OnWritableValuesPublished += (_, plan) =>
            {
                Assert.That(plan.PreparedTileLayers, Is.Null.Or.Empty, "Conversion must not rebuild full tile layers.");
                Assert.That(plan.PreparedObjectLayers, Is.Null.Or.Empty, "Conversion must not rebuild unrelated object layers.");
            };

            for (int i = 0; i < count; i++)
            {
                var reads = new HashSet<string>();
                using (client.CaptureValueReads(reads))
                    client.ConvertTile(NeoValueOwnership.Save, $"conversion-{i}", OtherTileClassId);
                Assert.IsFalse(reads.Contains("class-backed-placement"), "Each conversion must avoid reading untouched placements.");
                Assert.AreSame(records, primitive.LookupCache.TileRecords(BackgroundLayerClassId));
                Assert.AreEqual(OtherTileClassId,
                    primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, new Vector2Int(i + 100, 0))[0].AssetClassId);
            }
            Assert.AreEqual(count, notifications);
        }

        [Test]
        public void Render_LiveSyncClearsProjectedTilesWhenSourceTilesAreCleared()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            SeedWritableTileLayerLink(client);
            var sprite = CreateTestSprite("live-linked");
            var readOnlyFactories = BuildClassBackedReadOnlyFactories(sprite);
            var writableFactories = BuildClassBackedWritableFactories();
            var source = (TestTileLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-floor-link",
                readOnlyFactories,
                writableFactories)!;
            var tile = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-local",
                readOnlyFactories,
                writableFactories)!;
            tile.Sprite = sprite;
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                readOnlyFactories,
                writableFactories);
            var layer = new ThrowingAfterInitialTileLayerRuntime(primitive);
            var content = new TestTileGridContent(primitive, new[] { layer });
            var go = new GameObject("NeoTileGridRenderer live source clear test");
            var changed = 0;

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);
                using var subscription = layer.OnChanged(_ => changed++);

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap, "renderer should create the layer tilemap");
                Assert.IsTrue(renderer.IsLiveSynced);
                Assert.AreSame(content, renderer.CurrentContent);
                Assert.AreEqual(0, layer.GetTilesCalls);
                Assert.AreEqual(1, layer.GetRenderSnapshotCalls);
                Assert.IsNotNull(
                    tilemap!.GetTile(new Vector3Int(9, 22, 0)),
                    "projected class-default tile should render at the object-relative cell");

                layer.ThrowOnGetTiles = true;
                layer.ThrowOnGetRenderSnapshot = true;
                layer.ThrowOnGetTile = true;
                source.ClearTiles();

                Assert.AreEqual(1, changed);
                Assert.IsNull(tilemap.GetTile(new Vector3Int(9, 22, 0)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite.texture);
                UnityEngine.Object.DestroyImmediate(sprite);
            }
        }

        [UnityTest]
        public IEnumerator RenderAsync_LiveSyncFalseKeepsOneShotRenderedTiles()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            SeedWritableTileLayerLink(client);
            var sprite = CreateTestSprite("one-shot-linked");
            var readOnlyFactories = BuildClassBackedReadOnlyFactories(sprite);
            var writableFactories = BuildClassBackedWritableFactories();
            var source = (TestTileLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-floor-link",
                readOnlyFactories,
                writableFactories)!;
            var tile = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-local",
                readOnlyFactories,
                writableFactories)!;
            tile.Sprite = sprite;
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                readOnlyFactories,
                writableFactories);
            var layer = new TestGeneratedTileLayerRuntime(primitive);
            var content = new TestTileGridContent(primitive, new[] { layer });
            var go = new GameObject("NeoTileGridRenderer one-shot source clear test");
            Exception? error = null;
            var complete = false;

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                Render();

                for (int frame = 0; frame < 120 && !complete; frame += 1)
                {
                    yield return null;
                }

                if (error != null)
                    throw error;
                Assert.IsTrue(complete, "Async tile grid render did not complete.");

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap, "renderer should create the one-shot layer tilemap");
                Assert.IsFalse(renderer.IsLiveSynced);
                Assert.IsNotNull(
                    tilemap!.GetTile(new Vector3Int(9, 22, 0)),
                    "projected class-default tile should be present after one-shot render");

                source.ClearTiles();

                Assert.AreEqual(2, primitive.GetTileProjections(BackgroundLayerClassId, TileClassId).Count);
                Assert.IsNotNull(tilemap.GetTile(new Vector3Int(9, 22, 0)));

                async void Render()
                {
                    try
                    {
                        await renderer.RenderAsync(
                            content,
                            new NeoTileGridRenderOptions
                            {
                                LiveSync = false,
                                YieldBeforeRender = false,
                            });
                    }
                    catch (Exception exception)
                    {
                        error = exception;
                    }
                    finally
                    {
                        complete = true;
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite.texture);
                UnityEngine.Object.DestroyImmediate(sprite);
            }
        }

        [Test]
        public void Render_AppliesAuthoredTileLayerSorting()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var go = new GameObject("NeoTileGridRenderer sorting test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    primitive,
                    new[]
                    {
                        new TestTileLayerRuntime(
                            "background-layer",
                            "Background",
                            TileClassId,
                            "Default",
                            42),
                    });

                var tilemapRenderer = go.GetComponentInChildren<TilemapRenderer>();
                Assert.IsNotNull(tilemapRenderer);
                Assert.AreEqual("Default", tilemapRenderer!.sortingLayerName);
                Assert.AreEqual(42, tilemapRenderer.sortingOrder);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_DefaultTargetProviderHooksBracketInitialPaintingAndLegacyLifecycle()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) => new TestTile(resolvedClient, node),
            };
            var tile = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var sprite = CreateTestSprite("provider-default-target");
            tile.Sprite = sprite;
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var phases = new List<string>();
            var layer = new RecordingProviderTileLayerRuntime(
                "background-layer",
                "Background",
                TileClassId,
                null,
                null,
                new[]
                {
                    new NeoTileProjection(
                        "tile-1",
                        "background-layer",
                        Vector2Int.zero,
                        tile,
                        0),
                },
                phases);
            layer.CreatedCallback = context =>
                Assert.IsNull(context.Target.Tilemap.GetTile(Vector3Int.zero));
            layer.InitiallyRenderedCallback = context =>
                Assert.IsNotNull(context.Target.Tilemap.GetTile(Vector3Int.zero));
            var go = new GameObject("NeoTileGridRenderer default provider target test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Lifecycle = new TileLayerCreatedCallbackLifecycle(
                    () => phases.Add("legacy-created"));

                renderer.Render(primitive, new[] { layer });

                CollectionAssert.AreEqual(
                    new[]
                    {
                        "create",
                        "provider-created",
                        "legacy-created",
                        "initially-rendered",
                    },
                    phases);
                var target = layer.CreatedTargets.Single();
                Assert.AreSame(target.Root, target.Tilemap.gameObject);
                Assert.AreEqual("Tile Layer - Background", target.Root.name);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(sprite);
            }
        }

        [UnityTest]
        public IEnumerator RenderAsync_ProviderAndLegacyLifecycleMatchSynchronousPhaseOrder()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var syncPhases = new List<string>();
            var asyncPhases = new List<string>();
            var syncLayer = new RecordingProviderTileLayerRuntime(
                "sync-layer",
                "Sync",
                TileClassId,
                null,
                null,
                Array.Empty<NeoTileProjection>(),
                syncPhases);
            var asyncLayer = new RecordingProviderTileLayerRuntime(
                "async-layer",
                "Async",
                TileClassId,
                null,
                null,
                Array.Empty<NeoTileProjection>(),
                asyncPhases);
            var syncGo = new GameObject("NeoTileGridRenderer provider sync timing test");
            var asyncGo = new GameObject("NeoTileGridRenderer provider async timing test");
            Exception? error = null;
            var complete = false;

            try
            {
                var syncRenderer = syncGo.AddComponent<NeoTileGridRenderer>();
                syncRenderer.Lifecycle = new TileLayerCreatedCallbackLifecycle(
                    () => syncPhases.Add("legacy-created"));
                syncRenderer.Render(primitive, new[] { syncLayer });

                var asyncRenderer = asyncGo.AddComponent<NeoTileGridRenderer>();
                asyncRenderer.Lifecycle = new TileLayerCreatedCallbackLifecycle(
                    () => asyncPhases.Add("legacy-created"));
                RenderAsync();

                for (int frame = 0; frame < 120 && !complete; frame += 1)
                {
                    yield return null;
                }

                if (error != null)
                    throw error;
                Assert.IsTrue(complete, "Async provider timing render did not complete.");
                CollectionAssert.AreEqual(syncPhases, asyncPhases);
                CollectionAssert.AreEqual(
                    new[]
                    {
                        "create",
                        "provider-created",
                        "legacy-created",
                        "initially-rendered",
                    },
                    asyncPhases);

                async void RenderAsync()
                {
                    try
                    {
                        await asyncRenderer.RenderAsync(
                            primitive,
                            new[] { asyncLayer },
                            options: new NeoTileGridRenderOptions
                            {
                                YieldBeforeRender = false,
                            });
                    }
                    catch (Exception exception)
                    {
                        error = exception;
                    }
                    finally
                    {
                        complete = true;
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(syncGo);
                UnityEngine.Object.DestroyImmediate(asyncGo);
            }
        }

        [Test]
        public void Render_CustomNestedTargetReceivesInitialAndLiveTilesAndSorting()
        {
            var client = NeoTestSaveStack.ClientFromSchema(
                BuildClassBackedTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) => new TestTile(resolvedClient, node),
            };
            var tile = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var sprite = CreateTestSprite("provider-custom-target");
            tile.Sprite = sprite;
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var layer = new RecordingProviderTileLayerRuntime(
                "background-layer",
                "Background",
                TileClassId,
                "Default",
                73,
                new[]
                {
                    new NeoTileProjection(
                        "tile-1",
                        "background-layer",
                        Vector2Int.zero,
                        tile,
                        0),
                });
            layer.TargetFactory = CreateNestedTarget;
            var content = new TestTileGridContent(primitive, new[] { layer });
            var go = new GameObject("NeoTileGridRenderer custom provider target test");
            var changedAfterPainting = false;

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);

                var target = layer.CreatedTargets.Single();
                Assert.AreNotSame(target.Root, target.Tilemap.gameObject);
                Assert.AreSame(target.Root.transform, target.Tilemap.transform.parent);
                Assert.IsNotNull(target.Tilemap.GetTile(Vector3Int.zero));
                var tilemapRenderer = target.Tilemap.GetComponent<TilemapRenderer>();
                Assert.AreEqual("Default", tilemapRenderer.sortingLayerName);
                Assert.AreEqual(73, tilemapRenderer.sortingOrder);

                layer.ChangedCallback = context =>
                {
                    changedAfterPainting =
                        context.Target.Tilemap.GetTile(Vector3Int.zero) == null &&
                        context.Target.Tilemap.GetTile(Vector3Int.right) != null;
                };
                layer.SetTiles(new[]
                {
                    new NeoTileProjection(
                        "tile-2",
                        "background-layer",
                        Vector2Int.right,
                        tile,
                        0),
                });
                primitive.NotifyTileLayerChanged(
                    "background-layer",
                    new[] { Vector2Int.zero },
                    new[] { Vector2Int.right },
                    NeoTileGridChangeSourceKind.Direct,
                    null);

                Assert.IsTrue(changedAfterPainting);
                Assert.AreEqual(1, layer.ChangedContexts.Count);
                Assert.AreSame(target, layer.ChangedContexts[0].Target);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(sprite);
            }
        }

        [Test]
        public void Render_InvalidCustomTargetsHaveDistinctDiagnosticsAndDoNotPoisonRetry()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");

            AssertInvalid(
                context =>
                {
                    var root = new GameObject("Unparented Root");
                    var tilemap = root.AddComponent<Tilemap>();
                    root.AddComponent<TilemapRenderer>();
                    return new NeoTileLayerRenderTarget(root, tilemap);
                },
                "must be parented directly beneath");
            AssertInvalid(
                context =>
                {
                    var root = new GameObject("Missing Renderer Root");
                    root.transform.SetParent(context.Parent, false);
                    var tilemap = root.AddComponent<Tilemap>();
                    return new NeoTileLayerRenderTarget(root, tilemap);
                },
                "must have a TilemapRenderer");
            AssertInvalid(
                context =>
                {
                    var root = new GameObject("Target Root");
                    root.transform.SetParent(context.Parent, false);
                    var outside = new GameObject("Outside Tilemap");
                    outside.transform.SetParent(context.Parent, false);
                    var tilemap = outside.AddComponent<Tilemap>();
                    outside.AddComponent<TilemapRenderer>();
                    return new NeoTileLayerRenderTarget(root, tilemap);
                },
                "must be on the target root or one of its descendants");

            void AssertInvalid(
                Func<NeoTileLayerCreateContext, NeoTileLayerRenderTarget?> factory,
                string expectedCondition)
            {
                var go = new GameObject("NeoTileGridRenderer invalid provider target test");
                try
                {
                    var renderer = go.AddComponent<NeoTileGridRenderer>();
                    var layer = new RecordingProviderTileLayerRuntime(
                        "diagnostic-layer",
                        "Diagnostic",
                        TileClassId);
                    layer.TargetFactory = factory;

                    var error = Assert.Throws<InvalidOperationException>(
                        () => renderer.Render(primitive, new[] { layer }));

                    StringAssert.Contains(nameof(RecordingProviderTileLayerRuntime), error!.Message);
                    StringAssert.Contains("diagnostic-layer", error.Message);
                    StringAssert.Contains(expectedCondition, error.Message);

                    layer.TargetFactory = null;
                    renderer.Render(primitive, new[] { layer });
                    Assert.AreEqual(1, layer.CreatedTargets.Count);
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(go);
                }
            }
        }

        [Test]
        public void Render_ReusedCustomRootReportsOwningLayer()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var go = new GameObject("NeoTileGridRenderer duplicate provider root test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                var first = new RecordingProviderTileLayerRuntime(
                    "first-layer",
                    "First",
                    TileClassId);
                var second = new RecordingProviderTileLayerRuntime(
                    "second-layer",
                    "Second",
                    TileClassId);
                GameObject? sharedRoot = null;
                first.TargetFactory = context =>
                {
                    sharedRoot = new GameObject("Shared Target Root");
                    sharedRoot.transform.SetParent(context.Parent, false);
                    var firstTilemap = NewTilemap("First Tilemap", sharedRoot.transform);
                    return new NeoTileLayerRenderTarget(sharedRoot, firstTilemap);
                };
                second.TargetFactory = _ =>
                {
                    var secondTilemap = NewTilemap("Second Tilemap", sharedRoot!.transform);
                    return new NeoTileLayerRenderTarget(sharedRoot, secondTilemap);
                };

                var error = Assert.Throws<InvalidOperationException>(
                    () => renderer.Render(primitive, new[] { first, second }));

                StringAssert.Contains("second-layer", error!.Message);
                StringAssert.Contains("already registered to tile layer", error.Message);
                StringAssert.Contains("first-layer", error.Message);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }

            static Tilemap NewTilemap(string name, Transform parent)
            {
                var tilemapObject = new GameObject(name);
                tilemapObject.transform.SetParent(parent, false);
                var tilemap = tilemapObject.AddComponent<Tilemap>();
                tilemapObject.AddComponent<TilemapRenderer>();
                return tilemap;
            }
        }

        [Test]
        public void Render_ReusedCustomTilemapReportsOwningLayer()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var go = new GameObject("NeoTileGridRenderer duplicate provider tilemap test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                var first = new RecordingProviderTileLayerRuntime(
                    "first-layer",
                    "First",
                    TileClassId);
                var second = new RecordingProviderTileLayerRuntime(
                    "second-layer",
                    "Second",
                    TileClassId);
                NeoTileLayerRenderTarget? sharedTarget = null;
                first.TargetFactory = context =>
                {
                    sharedTarget = CreateNestedTarget(context);
                    return sharedTarget;
                };
                second.TargetFactory = _ => new NeoTileLayerRenderTarget(
                    sharedTarget!.Root,
                    sharedTarget.Tilemap);

                var error = Assert.Throws<InvalidOperationException>(
                    () => renderer.Render(primitive, new[] { first, second }));

                StringAssert.Contains("second-layer", error!.Message);
                StringAssert.Contains("Render target Tilemap", error.Message);
                StringAssert.Contains("already registered to tile layer", error.Message);
                StringAssert.Contains("first-layer", error.Message);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void RenderTargetDestruction_ReplacementAndClearNotifyExactlyOnce()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var layer = new RecordingProviderTileLayerRuntime(
                "background-layer",
                "Background",
                TileClassId)
            {
                TargetFactory = CreateNestedTarget,
            };
            var go = new GameObject("NeoTileGridRenderer provider replacement test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(primitive, new[] { layer });
                var replacedId = layer.CreatedTargets.Single().Id;

                renderer.Render(primitive, new[] { layer });

                AssertDestroyPair(
                    layer,
                    replacedId,
                    NeoTileLayerRenderTargetDestroyReason.Replaced);
                var clearedId = layer.CreatedTargets.Last().Id;
                Assert.AreNotEqual(replacedId, clearedId);

                renderer.Clear();

                AssertDestroyPair(
                    layer,
                    clearedId,
                    NeoTileLayerRenderTargetDestroyReason.RendererCleared);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void RenderTargetDestruction_ExternalDestroyNotifiesExactlyOnce()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var layer = new RecordingProviderTileLayerRuntime(
                "background-layer",
                "Background",
                TileClassId)
            {
                TargetFactory = CreateNestedTarget,
            };
            var go = new GameObject("NeoTileGridRenderer provider external destroy test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(primitive, new[] { layer });
                var target = layer.CreatedTargets.Single();

                UnityEngine.Object.DestroyImmediate(target.Root);
                renderer.Clear();

                AssertDestroyPair(
                    layer,
                    target.Id,
                    NeoTileLayerRenderTargetDestroyReason.ExternallyDestroyed);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void RenderTargetDestruction_CancelledAsyncRenderNotifiesExactlyOnce()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            using var cancellation = new CancellationTokenSource();
            var layer = new RecordingProviderTileLayerRuntime(
                "background-layer",
                "Background",
                TileClassId)
            {
                TargetFactory = CreateNestedTarget,
                CreatedCallback = _ => cancellation.Cancel(),
            };
            var go = new GameObject("NeoTileGridRenderer provider cancellation test");
            Exception? error = null;
            var complete = false;

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                RenderAsync();

                Assert.IsTrue(complete, "Cancellation after target creation should be observed immediately.");
                Assert.IsInstanceOf<OperationCanceledException>(error);
                var targetId = layer.CreatedTargets.Single().Id;
                AssertDestroyPair(
                    layer,
                    targetId,
                    NeoTileLayerRenderTargetDestroyReason.RenderCancelled);

                async void RenderAsync()
                {
                    try
                    {
                        await renderer.RenderAsync(
                            primitive,
                            new[] { layer },
                            options: new NeoTileGridRenderOptions
                            {
                                CancellationToken = cancellation.Token,
                                YieldBeforeRender = false,
                            });
                    }
                    catch (Exception exception)
                    {
                        error = exception;
                    }
                    finally
                    {
                        complete = true;
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        private static NeoTileLayerRenderTarget CreateNestedTarget(
            NeoTileLayerCreateContext context)
        {
            var root = new GameObject("Custom Target Root");
            root.transform.SetParent(context.Parent, false);
            var tilemapObject = new GameObject("Nested Tilemap");
            tilemapObject.transform.SetParent(root.transform, false);
            var tilemap = tilemapObject.AddComponent<Tilemap>();
            tilemapObject.AddComponent<TilemapRenderer>();
            return new NeoTileLayerRenderTarget(root, tilemap);
        }

        private static void AssertDestroyPair(
            RecordingProviderTileLayerRuntime layer,
            string targetId,
            NeoTileLayerRenderTargetDestroyReason reason)
        {
            Assert.AreEqual(
                1,
                layer.DestroyingContexts.Count(context =>
                    context.Target.Id == targetId && context.Reason == reason));
            Assert.AreEqual(
                1,
                layer.DestroyedContexts.Count(context =>
                    context.Target.Id == targetId && context.Reason == reason));
            Assert.AreEqual(
                1,
                layer.DestroyingContexts.Count(context => context.Target.Id == targetId));
            Assert.AreEqual(
                1,
                layer.DestroyedContexts.Count(context => context.Target.Id == targetId));
        }

        [Test]
        public void TryClearTile_UpdatesExistingTilemapWithoutRebuilding()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) => new TestTile(resolvedClient, node),
            };
            var tile = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var sprite = CreateTestSprite("clearable");
            tile.Sprite = sprite;
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var go = new GameObject("NeoTileGridRenderer incremental clear test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    primitive,
                    new[]
                    {
                        new TestTileLayerRuntime(
                            "background-layer",
                            "Background",
                            TileClassId,
                            null,
                            null,
                            new[]
                            {
                                new NeoTileProjection(
                                    "tile-1",
                                    "background-layer",
                                    Vector2Int.zero,
                                    tile,
                                    0),
                            }),
                    });

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap);
                Assert.IsNotNull(tilemap!.GetTile(Vector3Int.zero));
                var childCount = go.transform.childCount;

                Assert.IsTrue(renderer.TryClearTile("background-layer", Vector2Int.zero));

                Assert.AreEqual(childCount, go.transform.childCount);
                Assert.AreSame(tilemap, go.GetComponentInChildren<Tilemap>());
                Assert.IsNull(tilemap.GetTile(Vector3Int.zero));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite.texture);
                UnityEngine.Object.DestroyImmediate(sprite);
            }
        }

        private static ProjectData AsyncTileGrid(int count, bool alternate = false)
        {
            var data = BuildClassBackedTileGridProjectData();
            if (alternate)
                data.classes[OtherTileClassId].extendsClassId = TileClassId;
            for (int i = 0; i < count; i++)
            {
                string id = "async-tile-" + i;
                data.values[id] = new ObjectMemberValue
                {
                    id = id,
                    classId = alternate && i % 2 == 1 ? OtherTileClassId : TileClassId,
                    containerId = "background-link-tiles",
                    value = new Dictionary<string, string> { ["Cell"] = id + "-cell" },
                };
                data.values[id + "-cell"] = new Vector2MemberValue
                {
                    id = id + "-cell",
                    value = new NeoVector2Value { x = i + 100, y = 100 },
                };
            }
            return data;
        }

        [TestCase("current")]
        [TestCase("mixed")]
        [TestCase("now-smart")]
        [TestCase("old-version")]
        [TestCase("different-sprite")]
        [TestCase("rule")]
        [TestCase("missing")]
        [TestCase("explicit")]
        public void RenderAsync_PlainRangeUsesOnlyMatchingGeneratedSprites(string source)
        {
            var data = BuildGridGetterProjectData();
            ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "background-link" };
            ((ObjectMemberValue)data.values["class-backed-placement"]).tileSize = new[] { 4, 3 };
            data.classes[TileClassId].schema["Sprite"] = "range-sprite";
            data.members["range-sprite"] = new SpriteMember
            {
                id = "range-sprite",
                name = "Sprite",
                kind = MemberKind.Sprite,
                defaultValue = new SpriteMemberValueBase { value = new SpriteValue { fileId = "ground", sliceIndex = 1 } },
            };
            if (source == "mixed")
            {
                data.classes[OtherTileClassId].extendsClassId = TileClassId;
                data.internalRecordRelations["wet-import"] = Relation("wet-import", InternalRecordRelationKinds.WorldGridTileImport, GridClassId, OtherTileClassId);
                data.internalRecordRelations["wet-layer"] = Relation("wet-layer", InternalRecordRelationKinds.WorldTileCompatibleLayer, OtherTileClassId, BackgroundLayerClassId);
                ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "background-link", "blocked-path-link" };
                ((ObjectMemberValue)data.values["class-backed-placement"]).tilePlacedAt = 100;
                var cover = (ObjectMemberValue)data.values["blocked-path-placement"];
                cover.classId = OtherTileClassId;
                cover.tilePlacedAt = 500;
                ((Vector2MemberValue)data.values["blocked-path-cell"]).value = new NeoVector2Value { x = 3, y = 4 };
                data.values["solo"] = new ObjectMemberValue
                {
                    id = "solo",
                    classId = OtherTileClassId,
                    value = new Dictionary<string, string> { ["Cell"] = "solo-cell" },
                };
                data.values["solo-cell"] = new Vector2MemberValue { id = "solo-cell", value = new NeoVector2Value { x = 9, y = 9 } };
                ((ArrayMemberValue)data.values["blocked-path-tiles"]).value = new[] { cover.id, "solo" };
            }
            if (source == "now-smart")
            {
                data.classes[TileClassId].schema["SmartTile"] = "range-rule";
                data.members["range-rule"] = new ClassMember
                {
                    id = "range-rule",
                    name = "SmartTile",
                    kind = MemberKind.Class,
                    DeclaredClassId = OtherTileClassId,
                    defaultValue = new ObjectMemberValueBase { classId = OtherTileClassId, value = new Dictionary<string, string>() },
                };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var database = ScriptableObject.CreateInstance<NeoAssetDatabase>();
            var baked = ScriptableObject.CreateInstance<Tile>();
            var current = CreateTestSprite("current");
            var other = CreateTestSprite("other");
            var go = new GameObject("Plain range");
            try
            {
                client.assetDatabase = database;
                database.SetFile("ground", "ground.png", "Assets/ground.png", "", "", "", null, "", "", new[] { other, current });
                baked.sprite = source == "different-sprite" ? other : current;
                string version = source == "old-version" ? "old" : data.classes[TileClassId].updatedAt.ToString();
                if (source != "missing")
                    database.SetTileClassAsset(TileClassId, "Assets/ground.asset",
                        NeoTileAssetFactory.ContentHash(TileClassId, version, source == "rule"), baked);
                int hydrated = 0;
                var factories = BuildClassBackedReadOnlyFactories();
                factories[TileClassId] = (c, n) =>
                {
                    hydrated++;
                    return new TestTile(c, n) { Sprite = current };
                };
                factories[OtherTileClassId] = (c, n) => new TestTile(c, n) { Sprite = other };
                var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, BuildClassBackedWritableFactories());
                var layer = grid.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId });
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                if (source == "explicit")
                    renderer.AssetDatabase = database;
                var render = renderer.RenderAsync(new TestTileGridContent(grid, new[] { layer }),
                    new NeoTileGridRenderOptions { YieldBeforeRender = false, MaxMillisecondsPerFrame = double.PositiveInfinity }).GetAwaiter();
                Assert.IsTrue(render.IsCompleted);
                render.GetResult();
                Assert.AreEqual(source is "current" or "mixed" ? 0 : 1, hydrated);
                var map = go.GetComponentInChildren<Tilemap>();
                for (int y = 3; y < 6; y++)
                    for (int x = 2; x < 6; x++)
                        Assert.AreSame(source == "mixed" && x == 3 && y == 4 ? other : current, map.GetSprite(new Vector3Int(x, y, 0)));
                if (source == "mixed")
                {
                    Assert.AreSame(other, map.GetSprite(new Vector3Int(9, 9, 0)));
                    var cell = new Vector3Int(4, 4, 0);
                    var mask = new[] { (Vector2Int)cell };
                    void Paint(string from, string to, Sprite expected)
                    {
                        Assert.AreEqual(1, client.ConvertTiles(NeoValueOwnership.Save, Array.Empty<string>(), from, to, BackgroundLayerClassId, grid, offsets: mask));
                        Assert.AreSame(expected, map.GetSprite(cell));
                        Assert.AreEqual(0, hydrated);
                    }
                    Paint(TileClassId, OtherTileClassId, other);
                    Paint(OtherTileClassId, TileClassId, current);
                    Assert.AreSame(other, map.GetSprite(new Vector3Int(3, 4, 0)));
                }
                Assert.AreEqual(source == "explicit", map.GetTile(new Vector3Int(2, 3, 0)) == baked);
                Assert.IsNotNull(layer.GetTile(new Vector2Int(2, 3)));
                Assert.Greater(hydrated, 0);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(database);
                UnityEngine.Object.DestroyImmediate(baked);
                DestroyTestSprite(current);
                DestroyTestSprite(other);
            }
        }

        [UnityTest]
        public IEnumerator RenderAsync_ResamplesTimeBudgetWhileFillingOneLayer()
        {
            yield return new EnterPlayMode();
            using var client = NeoTestSaveStack.ClientFromSchema(AsyncTileGrid(24, alternate: true));
            var options = new NeoTileGridRenderOptions
            {
                MaxMillisecondsPerFrame = 8,
                YieldBeforeRender = false,
                LiveSync = false,
            };
            var sprite = CreateTestSprite("live-budget");
            var alternate = CreateTestSprite("alternate");
            var factories = BuildClassBackedReadOnlyFactories(sprite);
            var factory = factories[TileClassId];
            var frames = new List<int>();
            factories[OtherTileClassId] = factories[TileClassId] = (owner, node) =>
            {
                var tile = (TestTile)factory(owner, node);
                if (node.value?.id.StartsWith("async-tile-", StringComparison.Ordinal) == true)
                {
                    tile.Sprite = node.value.classId == OtherTileClassId ? alternate : sprite;
                    frames.Add(Time.frameCount);
                    if (frames.Count == 3)
                    {
                        // Force a yield with multiple cells buffered. The new
                        // budget then permits only one cell per submission.
                        options.MaxMillisecondsPerFrame = 0.000001;
                        Thread.Sleep(20);
                    }
                    if (frames.Count == 14)
                        options.MaxMillisecondsPerFrame = double.PositiveInfinity;
                }
                return tile;
            };
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, BuildClassBackedWritableFactories());
            var go = new GameObject("Live tile budget");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                var render = renderer.RenderAsync(primitive, new[] { new TestGeneratedTileLayerRuntime(primitive) },
                    options: options).GetAwaiter();
                for (int i = 0; i < 100 && !render.IsCompleted; i++)
                    yield return null;
                Assert.IsTrue(render.IsCompleted);
                render.GetResult();
                Assert.AreEqual(24, frames.Count);
                Assert.AreEqual(5, frames.Skip(8).Take(5).Distinct().Count(), "The lower limit spreads hydration across frames.");
                Assert.Less(frames.Skip(17).Distinct().Count(), 7, "Raising the limit resumes batching.");
                var map = go.GetComponentInChildren<Tilemap>();
                for (int i = 0; i < frames.Count; i++)
                    Assert.AreSame(i % 2 == 0 ? sprite : alternate, map.GetSprite(new Vector3Int(100 + i, 100, 0)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(sprite);
                DestroyTestSprite(alternate);
            }
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator RenderAsync_HydratesGeneratedTilesWithinTheFrameBudget()
        {
            yield return new EnterPlayMode();
            var data = AsyncTileGrid(10);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var sprite = CreateTestSprite("async-hydration");
            var factories = BuildClassBackedReadOnlyFactories(sprite);
            var originalFactory = factories[TileClassId];
            var hydratedByFrame = new Dictionary<int, int>();
            factories[TileClassId] = (resolvedClient, node) =>
            {
                if (node.value?.id.StartsWith("async-tile-", StringComparison.Ordinal) == true)
                    hydratedByFrame[Time.frameCount] = hydratedByFrame.GetValueOrDefault(Time.frameCount) + 1;
                return originalFactory(resolvedClient, node);
            };
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                factories, BuildClassBackedWritableFactories());
            var go = new GameObject("Async generated tile hydration");
            Exception? error = null;
            bool complete = false;
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                Render();
                for (int frame = 0; frame < 120 && !complete; frame++)
                    yield return null;
                if (error is not null)
                    throw error;
                Assert.IsTrue(complete);
                Assert.AreEqual(10, hydratedByFrame.Values.Sum());
                Assert.That(hydratedByFrame.Values.Max(), Is.LessThanOrEqualTo(2),
                    "The one-tile budget permits at most one lookahead, not hydration of the whole layer.");
                var map = go.GetComponentInChildren<Tilemap>();
                for (int i = 0; i < 10; i++)
                    Assert.IsNotNull(map.GetTile(new Vector3Int(i + 100, 100, 0)));

                async void Render()
                {
                    try
                    {
                        await renderer.RenderAsync(primitive, new[] { new TestGeneratedTileLayerRuntime(primitive) },
                            options: new NeoTileGridRenderOptions { MaxTilesPerFrame = 1, LiveSync = false });
                    }
                    catch (Exception exception) { error = exception; }
                    finally
                    {
                        complete = true;
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite.texture);
                UnityEngine.Object.DestroyImmediate(sprite);
            }
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator RenderAsync_LateOrderSharesTileBudgetAndRefreshesEarlierBatches()
        {
            yield return new EnterPlayMode();
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var factories = BuildInheritanceTileFactories();
            var writable = new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>();
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, writable);
            var left = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(client, "floor-tile", factories, writable)!;
            var right = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(client, "sub-tile", factories, writable)!;
            var plain = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(client, "other-tile", factories, writable)!;
            var fallback = CreateTestSprite("fallback");
            var connected = CreateTestSprite("connected");
            var go = new GameObject("Budgeted orders");
            try
            {
                left.Sprite = right.Sprite = plain.Sprite = fallback;
                var primary = SmartTileWithInheritsClassNeighbor(connected, OtherTileClassId);
                ((TestSmartTileNeighbor)primary.Rules[0].Neighbors[0]).Cell = new Vector2Int(2, 0);
                left.SmartTile = primary;
                var extra = SmartTileWithInheritsClassNeighbor(connected, TileClassId);
                var rule = (TestSmartTileRule)extra.Rules[0];
                rule.SortingOrder = 2;
                ((TestSmartTileNeighbor)rule.Neighbors[0]).Cell = Vector2Int.left;
                right.SmartTile = extra;
                var layer = new MutableTestTileLayerRuntime(BackgroundLayerClassId, "Terrain", TileClassId);
                layer.SetTile(new NeoTileProjection("left", layer.LayerId, Vector2Int.zero, left, 0));
                layer.SetTile(new NeoTileProjection("right", layer.LayerId, Vector2Int.right, right, 1));
                layer.SetTile(new NeoTileProjection("plain", layer.LayerId, new Vector2Int(2, 0), plain, 2));

                var renderer = go.AddComponent<NeoTileGridRenderer>();
                int start = Time.frameCount;
                var render = renderer.RenderAsync(primitive, new[] { layer }, options: new NeoTileGridRenderOptions
                {
                    MaxTilesPerFrame = 1,
                    MaxMillisecondsPerFrame = double.PositiveInfinity,
                    YieldBeforeRender = false,
                }).GetAwaiter();
                for (int i = 0; i < 20 && !render.IsCompleted; i++)
                    yield return null;
                Assert.IsTrue(render.IsCompleted);
                render.GetResult();

                Assert.GreaterOrEqual(Time.frameCount - start, 5, "Six tile writes must span six frames.");
                var maps = go.GetComponentsInChildren<Tilemap>();
                Assert.AreEqual(2, maps.Length);
                Assert.AreSame(connected, maps[0].GetSprite(Vector3Int.zero), "A later plain tile refreshes the first batch.");
                Assert.IsTrue(maps[1].HasTile(Vector3Int.zero), "The late order sees the earlier neighbor.");
                Assert.IsNull(maps[1].GetSprite(Vector3Int.zero));
                Assert.AreSame(connected, maps[1].GetSprite(Vector3Int.right));

                Assert.IsTrue(renderer.TryClearTile(layer.LayerId, Vector2Int.zero));
                Assert.IsNull(maps[1].GetSprite(Vector3Int.right), "Live refresh resumes after the initial fill.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(fallback);
                DestroyTestSprite(connected);
            }
            yield return new ExitPlayMode();
        }

        [UnityTest]
        public IEnumerator RenderAsync_RendersTileLayerOverFrames()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) => new TestTile(resolvedClient, node),
            };
            var tile = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var sprite = CreateTestSprite("async-render");
            tile.Sprite = sprite;
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var go = new GameObject("NeoTileGridRenderer async render test");
            Exception? error = null;
            var complete = false;

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                Render();

                for (int frame = 0; frame < 120 && !complete; frame += 1)
                {
                    yield return null;
                }

                if (error != null)
                    throw error;
                Assert.IsTrue(complete, "Async tile grid render did not complete.");
                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap);
                Assert.IsNotNull(tilemap!.GetTile(Vector3Int.zero));

                async void Render()
                {
                    try
                    {
                        await renderer.RenderAsync(
                            primitive,
                            new[]
                            {
                                new TestTileLayerRuntime(
                                    "background-layer",
                                    "Background",
                                    TileClassId,
                                    null,
                                    null,
                                    new[]
                                    {
                                        new NeoTileProjection(
                                            "tile-1",
                                            "background-layer",
                                            Vector2Int.zero,
                                            tile,
                                            0),
                                    }),
                            },
                            options: new NeoTileGridRenderOptions
                            {
                                MaxTilesPerFrame = 1,
                                YieldBeforeRender = true,
                            });
                    }
                    catch (Exception exception)
                    {
                        error = exception;
                    }
                    finally
                    {
                        complete = true;
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite.texture);
                UnityEngine.Object.DestroyImmediate(sprite);
            }
        }

        [Test]
        public void RenderAsync_SupersedesInFlightRender_NewestWins()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var go = new GameObject("NeoTileGridRenderer restart test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                Exception? firstError = null;
                var firstCompleted = false;
                var secondCompleted = false;
                var restarted = false;
                // Kick off a second render from inside the first one — the
                // edit-mode equivalent of a caller restarting mid-flight.
                renderer.Lifecycle = new TileLayerCreatedCallbackLifecycle(() =>
                {
                    if (restarted)
                        return;
                    restarted = true;
                    SecondRender();
                });

                FirstRender();

                Assert.IsTrue(restarted, "The first render never reached its tile layer.");
                Assert.IsTrue(secondCompleted, "The newest render must win.");
                Assert.IsFalse(firstCompleted, "The superseded render must not complete.");
                Assert.IsInstanceOf<OperationCanceledException>(firstError);

                async void FirstRender()
                {
                    try
                    {
                        await renderer.RenderAsync(primitive, new[] { EmptyBackgroundLayer() });
                        firstCompleted = true;
                    }
                    catch (Exception exception)
                    {
                        firstError = exception;
                    }
                }

                async void SecondRender()
                {
                    await renderer.RenderAsync(primitive, new[] { EmptyBackgroundLayer() });
                    secondCompleted = true;
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }

            static TestTileLayerRuntime EmptyBackgroundLayer() => new(
                "background-layer",
                "Background",
                TileClassId,
                null,
                null);
        }

        [Test]
        public void Render_ShouldRenderObjectVetoSkipsMarkers_AndTryGetObjectRootFindsRendered()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [ObjectClassId] = (resolvedClient, node) =>
                    new TestComposedObject(resolvedClient, node),
            };
            var obj = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var vetoedObject = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client, "shop-1", factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var sprite = CreateTestSprite("veto-test");
            obj.Sprite = sprite;
            var go = new GameObject("NeoTileGridRenderer veto test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Lifecycle = new VetoObjectLifecycle("shop-1");
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[]
                    {
                        new TestObjectLayerRuntime(
                            "object-layer",
                            "Objects",
                            ObjectClassId,
                            null,
                            12,
                            new[]
                            {
                                new NeoObjectProjection(
                                    "object-1",
                                    "object-layer",
                                    new Vector2Int(0, 0),
                                    new[] { new Vector2Int(0, 0) },
                                    obj,
                                    0),
                                new NeoObjectProjection(
                                    "object-2",
                                    "object-layer",
                                    new Vector2Int(1, 0),
                                    new[] { new Vector2Int(1, 0) },
                                    vetoedObject,
                                    1),
                            }),
                    });

                var layerRoot = go.transform.Find("Object Layer - Objects");
                Assert.IsNotNull(layerRoot);
                var renderedRoot = layerRoot!.Find("Object - object-1");
                Assert.IsNotNull(renderedRoot, "The non-vetoed object should render.");
                Assert.IsNull(
                    layerRoot.Find("Object - object-2"),
                    "ShouldRenderObject returning false must skip the instance.");

                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var foundRoot));
                Assert.AreSame(renderedRoot!.gameObject, foundRoot);
                Assert.IsFalse(renderer.TryGetObjectRoot("object-2", out _));
                Assert.IsFalse(renderer.TryGetObjectRoot("missing-object", out _));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite.texture);
                UnityEngine.Object.DestroyImmediate(sprite);
            }
        }

        [Test]
        public void Render_PositionChangesReevaluateVisibility_AndPreserveExistingRoot()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [ObjectClassId] = (c, node) => new TestComposedObject(c, node),
            };
            var obj = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-object",
                factories, new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var go = new GameObject("Movement visibility test");
            try
            {
                var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Lifecycle = new PositionObjectLifecycle();
                renderer.Render(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) }));
                Assert.IsFalse(renderer.TryGetObjectRoot("object-1", out _));
                Move(1);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var original));
                Move(2);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var moved));
                Assert.AreSame(original, moved);
                Move(0);
                Assert.IsFalse(renderer.TryGetObjectRoot("object-1", out _));

                void Move(float x)
                {
                    obj.Position = new NeoReadOnlyVector3(x, 0, 0);
                    primitive.NotifyChanged(new NeoTileGridChangedArgs("town-grid", objectLayers: new[]
                    {
                        new NeoObjectLayerChangedArgs("object-layer", Array.Empty<NeoObjectInstanceId>(),
                            new NeoObjectInstanceId[] { "object-1" }, Array.Empty<Vector2Int>(),
                            NeoTileGridChangeSourceKind.Direct, null) { PositionsOnly = true },
                    }));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_ChangedInstanceUpdatesInPlaceUntilItsHierarchyChanges()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [ObjectClassId] = (c, node) => new TestComposedObject(c, node),
            };
            var obj = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-object",
                factories, new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var seed = CreateTestSprite("seed");
            var sprout = CreateTestSprite("sprout");
            var art = new TestSpriteChild { Name = "Art", Sprite = seed };
            obj.Children = new INeoWorldObjectValue[] { art };
            var go = new GameObject("In-place object update test");
            try
            {
                var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) }));
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var original));
                var drawn = original.GetComponentInChildren<SpriteRenderer>();

                // A stage change that swaps art keeps the GameObject it drew.
                art.Sprite = sprout;
                Changed();
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var updated));
                Assert.AreSame(original, updated);
                Assert.AreSame(drawn, updated.GetComponentInChildren<SpriteRenderer>());
                Assert.AreSame(sprout, drawn.sprite);

                // A new part changes what the hierarchy is built from.
                obj.Children = new INeoWorldObjectValue[] { art, new TestSpriteChild { Name = "Hat", Sprite = seed } };
                Changed();
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var rebuilt));
                Assert.AreNotSame(original, rebuilt);
                Assert.AreEqual(2, rebuilt.GetComponentsInChildren<SpriteRenderer>().Length);

                // Resizing changes geometry in place, preserving the hierarchy.
                art.Size = new NeoReadOnlyVector3(new Vector3(2, 2, 0));
                Changed();
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var resized));
                Assert.AreSame(rebuilt, resized);
                Assert.That(resized.GetComponentsInChildren<SpriteRenderer>()[0].bounds.size.x, Is.EqualTo(2f).Within(.001f));

                void Changed() =>
                    primitive.NotifyChanged(new NeoTileGridChangedArgs("town-grid", objectLayers: new[]
                    {
                        new NeoObjectLayerChangedArgs("object-layer", Array.Empty<NeoObjectInstanceId>(),
                            new NeoObjectInstanceId[] { "object-1" }, Array.Empty<Vector2Int>(),
                            NeoTileGridChangeSourceKind.Direct, null),
                    }));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(seed);
                DestroyTestSprite(sprout);
            }
        }

        [Test]
        public void Render_ColliderChangesUpdateInPlace()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [ObjectClassId] = (c, node) => new TestComposedObject(c, node),
            };
            var obj = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-object",
                factories, new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var sprite = CreateTestSprite("art");
            var largerArt = Sprite.Create(sprite.texture, sprite.rect, new Vector2(.5f, .5f), 50f);
            var art = new TestSpriteChild { Name = "Art", Sprite = sprite, Size = new NeoReadOnlyVector3(new Vector3(2, 1, 0)) };
            obj.Children = new INeoWorldObjectValue[] { art };
            var go = new GameObject("Collider update test");
            try
            {
                var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) }));
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var original));
                Assert.IsNull(original.GetComponentInChildren<BoxCollider2D>(true));

                // An attack frame sets a sprite's collider, measured from its corner.
                art.Collider = new TestObjectCollider
                {
                    Size = new NeoReadOnlyVector2(.5f, .25f),
                    Offset = new NeoReadOnlyVector2(.25f, .5f),
                    IsTrigger = true,
                };
                Changed();
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var updated));
                Assert.AreSame(original, updated);
                var drawn = original.GetComponentInChildren<SpriteRenderer>();
                var collider = drawn.GetComponent<BoxCollider2D>();
                Assert.IsTrue(collider.enabled);
                Assert.That((Vector2)Vector3.Scale(collider.size, drawn.transform.localScale), Is.EqualTo(new Vector2(.5f, .25f)));
                Assert.That((Vector2)Vector3.Scale(collider.offset, drawn.transform.localScale), Is.EqualTo(new Vector2(-.75f, 0)));
                Assert.IsTrue(collider.isTrigger);
                Physics2D.SyncTransforms();
                Assert.That(collider.bounds.size.x, Is.EqualTo(.5f).Within(.001f));
                Assert.That(collider.bounds.size.y, Is.EqualTo(.25f).Within(.001f));

                // A resize moves the sprite's center even when its collider spec is unchanged.
                art.Size = new NeoReadOnlyVector3(4, 3, 0);
                Changed();
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out updated));
                Assert.AreSame(original, updated);
                Assert.AreSame(collider, drawn.GetComponent<BoxCollider2D>());
                Assert.That((Vector2)Vector3.Scale(collider.size, drawn.transform.localScale), Is.EqualTo(new Vector2(.5f, .25f)));
                Assert.That((Vector2)Vector3.Scale(collider.offset, drawn.transform.localScale), Is.EqualTo(new Vector2(-1.75f, -1)));
                Assert.AreEqual(new Vector3(2, 1.5f, 0), drawn.transform.localPosition);

                // Art changes its scale even when the collider and cell span stay fixed.
                art.Sprite = largerArt;
                Changed();
                Physics2D.SyncTransforms();
                Assert.That(collider.bounds.size.x, Is.EqualTo(.5f).Within(.001f));
                Assert.That(collider.bounds.size.y, Is.EqualTo(.25f).Within(.001f));
                var localCenter = drawn.transform.parent.InverseTransformPoint(collider.transform.TransformPoint(collider.offset));
                Assert.That(localCenter.x, Is.EqualTo(.25f).Within(.001f));
                Assert.That(localCenter.y, Is.EqualTo(.5f).Within(.001f));

                // Clearing it disables the same component.
                art.Collider = null;
                Changed();
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out updated));
                Assert.AreSame(original, updated);
                Assert.AreSame(collider, drawn.GetComponent<BoxCollider2D>());
                Assert.IsFalse(collider.enabled);

                void Changed() =>
                    primitive.NotifyChanged(new NeoTileGridChangedArgs("town-grid", objectLayers: new[]
                    {
                        new NeoObjectLayerChangedArgs("object-layer", Array.Empty<NeoObjectInstanceId>(),
                            new NeoObjectInstanceId[] { "object-1" }, Array.Empty<Vector2Int>(),
                            NeoTileGridChangeSourceKind.Direct, null),
                    }));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(largerArt);
                DestroyTestSprite(sprite);
            }
        }

        private sealed class PositionObjectLifecycle : NeoTileGridLifecycle
        {
            public override bool ShouldRenderObject(NeoObjectRenderContext context) =>
                ((INeoWorldObjectValue)context.Instance).Position.x > 0;
        }

        private sealed class TileLayerCreatedCallbackLifecycle : NeoTileGridLifecycle
        {
            private readonly Action onTileLayerCreated;

            public TileLayerCreatedCallbackLifecycle(Action onTileLayerCreated)
            {
                this.onTileLayerCreated = onTileLayerCreated;
            }

            public override void OnTileLayerCreated(NeoTileLayerContext context)
            {
                onTileLayerCreated();
            }
        }

        private sealed class VetoObjectLifecycle : NeoTileGridLifecycle
        {
            private readonly string vetoedInstanceId;

            public VetoObjectLifecycle(string vetoedInstanceId)
            {
                this.vetoedInstanceId = vetoedInstanceId;
            }

            public override bool ShouldRenderObject(NeoObjectRenderContext context)
            {
                return context.Instance.valueId != vetoedInstanceId;
            }
        }

        [Test]
        public void TileLayerLinkQueries_ProjectAuthoredTilesFromTheLinkOrigin()
        {
            var data = BuildClassBackedTileGridProjectData();
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var link = (TestTileLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "background-link",
                factories,
                writableFactories)!;

            var tiles = link.GetTiles();
            Assert.AreEqual(1, tiles.Count);
            Assert.AreEqual("class-backed-placement", tiles[0].valueId);

            Assert.IsNotNull(link.GetTile(new Vector2Int(2, 3)));
            Assert.IsNotNull(link.GetTile<TestTile>(new Vector2Int(2, 3)));
            Assert.IsNull(link.GetTile(new Vector2Int(20, 30)));
        }

        [Test]
        public void TileLayerLinkQueries_ResolveClassDefaultsWithoutDefinitionValues()
        {
            var client = NeoTestSaveStack.ClientFromSchema(
                BuildClassBackedTileGridProjectData());
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var link = (TestTileLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "background-link",
                factories,
                writableFactories)!;

            var tile = link.GetTile(new Vector2Int(2, 3));

            Assert.IsNotNull(tile);
            Assert.AreEqual(TileClassId, ((TestTile)tile!).classId);
            Assert.AreEqual("class-backed-placement", tile.valueId);
        }

        [Test]
        public void ObjectLayerLinkQueries_ProjectAuthoredObjectsFromTheLinkOrigin()
        {
            var client = NeoTestSaveStack.ClientFromSchema(
                BuildClassBackedTileGridProjectData());
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var link = (TestObjectLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "objects-link",
                factories,
                writableFactories)!;

            var objects = link.GetObjects();
            Assert.AreEqual(1, objects.Count);
            Assert.AreEqual("shop-1", objects[0].valueId);
            Assert.AreEqual(objects[0].valueId, link.GetObject(new Vector2Int(10, 20))?.valueId);
            Assert.AreEqual(ObjectClassId, objects[0].classId);
            Assert.IsNotNull(link.GetObject(new Vector2Int(10, 20)));
            Assert.IsNotNull(link.GetObject<TestComposedObject>(new Vector2Int(10, 20)));
        }

        [Test]
        public void ObjectLayerQueries_UseAuthoredPlacementTilesInsteadOfVisualSizeRect()
        {
            var data = BuildClassBackedTileGridProjectData();
            ConfigureObjectPlacementFootprint(
                data,
                new Vector2Int(2, 3),
                Vector2Int.zero,
                new Vector2Int(1, 2),
                new Vector2Int(1, 2));
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                writableFactories);
            var layer = primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });

            NeoObjectProjection placed = layer.GetObjectProjections()[0];

            CollectionAssert.AreEqual(
                new[] { new Vector2Int(10, 20), new Vector2Int(11, 22) },
                placed.Footprint);
            Assert.IsNotNull(layer.GetObjectProjection(new Vector2Int(10, 20)));
            Assert.IsNotNull(layer.GetObjectProjection(new Vector2Int(11, 22)));
            Assert.IsNull(
                layer.GetObjectProjection(new Vector2Int(10, 21)),
                "a visual-span cell with no PlacementTile must remain unoccupied");
            Assert.IsNull(
                layer.GetObjectProjection(new Vector2Int(11, 20)),
                "an irregular footprint must not fill its bounding rectangle");
        }

        [Test]
        public void ObjectLayerQueries_ObjectWithoutPlacementTilesReservesNoCellsRegardlessOfVisualSize()
        {
            var data = BuildClassBackedTileGridProjectData();
            // The old Size-based expansion overflows its List capacity for this
            // visual span. Occupancy work must be independent of rendered area.
            ConfigureObjectPlacementFootprint(
                data,
                new Vector2Int(50_000, 50_000));
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                writableFactories);
            var layer = primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });

            NeoObjectProjection placed = layer.GetObjectProjections()[0];

            Assert.AreEqual(new Vector2Int(10, 20), placed.Cell, "the object is still placed");
            CollectionAssert.IsEmpty(placed.Footprint);
            Assert.IsNull(
                layer.GetObjectProjection(new Vector2Int(10, 20)),
                "an object without placement tiles does not occupy its origin");
        }

        [Test]
        public void ObjectLayerQueries_PlacementTileCellWriteInvalidatesFootprintIndex()
        {
            var data = BuildClassBackedTileGridProjectData();
            ConfigureObjectPlacementFootprint(
                data,
                new Vector2Int(1, 3),
                Vector2Int.zero);
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                writableFactories);
            var layer = primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });
            Assert.IsNotNull(layer.GetObjectProjection(new Vector2Int(10, 20)));

            client.SetWritableValue(
                NeoValueOwnership.Save,
                new Vector2MemberValue
                {
                    id = "shop-1-placement-cell-0",
                    value = new NeoVector2Value { x = 2, y = 1 },
                });

            Assert.IsNull(layer.GetObjectProjection(new Vector2Int(10, 20)));
            NeoObjectProjection? moved = layer.GetObjectProjection(new Vector2Int(12, 21));
            Assert.IsNotNull(moved);
            CollectionAssert.AreEqual(
                new[] { new Vector2Int(12, 21) },
                moved!.Footprint);
        }

        [Test]
        public void TileLayerLinkQueries_RequireTargetRelation()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.internalRecordRelations!.Remove("relation-link-target");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var link = (TestTileLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "background-link",
                factories,
                writableFactories)!;

            var error = Assert.Throws<InvalidOperationException>(() => link.GetTiles());

            StringAssert.Contains("has no effective", error!.Message);
            StringAssert.Contains(
                InternalRecordRelationKinds.WorldTileLayerLinkTarget,
                error.Message);
        }

        [Test]
        public void ObjectLayerLinkQueries_UseRelationWithoutLayerClassIdSidecar()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["objects-link"]).value!
                .Remove("layerClassId");
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var link = (TestObjectLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "objects-link",
                factories,
                writableFactories)!;

            Assert.AreEqual("shop-1", link.GetObjects()[0].valueId);
        }

        [Test]
        public void ObjectLayerLinkQueries_IgnoreLayerClassIdPayloadKey()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["objects-link"]).value!["layerClassId"] =
                BackgroundLayerClassId;
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var link = (TestObjectLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "objects-link",
                factories,
                writableFactories)!;

            Assert.AreEqual("shop-1", link.GetObjects()[0].valueId);
        }

        [Test]
        public void ObjectLayerLinkQueries_RejectWrongLayerKind()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[ObjectsLayerClassId].system =
                JObject.FromObject(new
                {
                    worldKind = "tileLayer"
                });
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var link = (TestObjectLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "objects-link",
                factories,
                writableFactories)!;

            var error = Assert.Throws<InvalidOperationException>(() => link.GetObjects());

            StringAssert.Contains("inherited world kind is 'tileLayer'", error!.Message);
            StringAssert.Contains("instead of 'objectLayer'", error.Message);
        }

        [Test]
        public void AssetDatabase_ResolvesGeneratedTileAssets()
        {
            var database = ScriptableObject.CreateInstance<NeoAssetDatabase>();
            var tile = ScriptableObject.CreateInstance<Tile>();
            try
            {
                database.SetTileClassAsset(
                    TileClassId,
                    "Assets/Neo/Generated/Tiles/tile-class.asset",
                    "hash-class",
                    tile);
                Assert.AreSame(tile, database.TryGetTileBaseForClass(TileClassId));
                database.SetTileClassAsset(
                    TileClassId,
                    "Assets/Neo/Generated/Tiles/tile-class.asset",
                    "hash-refreshed",
                    tile);
                Assert.AreEqual(1, database.TileAssets.Count);
                Assert.AreEqual("hash-refreshed", database.TryGetTileEntryForClass(TileClassId)!.ContentHash);
                Assert.AreEqual(
                    1,
                    database.FindMissingTileClassAssets(new HashSet<string>()).Length);
                database.RemoveTileClassAsset(TileClassId);
                Assert.IsNull(database.TryGetTileBaseForClass(TileClassId));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tile);
                UnityEngine.Object.DestroyImmediate(database);
            }
        }

        [Test]
        public void Render_PrefersEditorGeneratedTileAssetFromAssetDatabase()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) => new TestTile(resolvedClient, node),
            };
            var tile = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            tile.Sprite = CreateTestSprite("fallback");
            var generatedTile = ScriptableObject.CreateInstance<Tile>();
            generatedTile.sprite = CreateTestSprite("editor-generated");
            var database = ScriptableObject.CreateInstance<NeoAssetDatabase>();
            database.SetTileClassAsset(
                TileClassId,
                "Assets/Neo/Generated/Tiles/floor-tile.asset",
                "hash-1",
                generatedTile);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var go = new GameObject("NeoTileGridRenderer generated asset test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.AssetDatabase = database;
                renderer.Render(
                    primitive,
                    new[]
                    {
                        new TestTileLayerRuntime(
                            "background-layer",
                            "Background",
                            TileClassId,
                            null,
                            null,
                            new[]
                            {
                                new NeoTileProjection(
                                    "tile-1",
                                    "background-layer",
                                    Vector2Int.zero,
                                    tile,
                                    0),
                            }),
                    });

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap);
                Assert.AreSame(generatedTile, tilemap!.GetTile(Vector3Int.zero));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(generatedTile.sprite.texture);
                UnityEngine.Object.DestroyImmediate(generatedTile.sprite);
                UnityEngine.Object.DestroyImmediate(generatedTile);
                UnityEngine.Object.DestroyImmediate(database);
            }
        }

        [Test]
        public void Render_PrefersEditorGeneratedTileAssetForClassDefaultPlacement()
        {
            var data = BuildClassBackedTileGridProjectData();
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories(),
                new Dictionary<Type, string> { [typeof(TestTile)] = TileClassId });
            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });
            var generatedTile = ScriptableObject.CreateInstance<Tile>();
            var database = ScriptableObject.CreateInstance<NeoAssetDatabase>();
            database.SetTileClassAsset(
                TileClassId,
                "Assets/Neo/Generated/Tiles/tile-class.asset",
                "hash-class",
                generatedTile);
            var go = new GameObject("NeoTileGridRenderer class asset test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.AssetDatabase = database;
                renderer.Render(primitive, new[] { layer });

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap);
                Assert.AreSame(
                    generatedTile,
                    tilemap!.GetTile(new Vector3Int(2, 3, 0)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(generatedTile);
                UnityEngine.Object.DestroyImmediate(database);
            }
        }

        [UnityTest]
        public IEnumerator Render_WhenClientChanges_RebuildsAndDestroysTransientTileBase()
        {
            yield return new EnterPlayMode();
            using NeoClient firstClient = NeoTestSaveStack.ClientFromSchema(
                BuildTileGridProjectData());
            using NeoClient secondClient = NeoTestSaveStack.ClientFromSchema(
                BuildTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (client, node) => new TestTile(client, node),
            };
            var writableFactories =
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>();
            var firstTileValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                firstClient,
                "floor-tile",
                factories,
                writableFactories)!;
            var secondTileValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                secondClient,
                "floor-tile",
                factories,
                writableFactories)!;
            var firstSprite = CreateTestSprite("first-client");
            var secondSprite = CreateTestSprite("second-client");
            firstTileValue.Sprite = firstSprite;
            secondTileValue.Sprite = secondSprite;
            var go = new GameObject("NeoTileGridRenderer client cache test");
            TileBase? firstTileBase = null;
            TileBase? secondTileBase = null;

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.ClearBeforeRender = false;
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(firstClient, "town-grid"),
                    new[]
                    {
                        new TestTileLayerRuntime(
                            "background-layer",
                            "Background",
                            TileClassId,
                            null,
                            null,
                            new[]
                            {
                                new NeoTileProjection(
                                    "tile-1",
                                    "background-layer",
                                    Vector2Int.zero,
                                    firstTileValue,
                                    0),
                            }),
                    });
                firstTileBase = go.GetComponentInChildren<Tilemap>()!
                    .GetTile(Vector3Int.zero);

                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(secondClient, "town-grid"),
                    new[]
                    {
                        new TestTileLayerRuntime(
                            "background-layer",
                            "Background",
                            TileClassId,
                            null,
                            null,
                            new[]
                            {
                                new NeoTileProjection(
                                    "tile-2",
                                    "background-layer",
                                    Vector2Int.zero,
                                    secondTileValue,
                                    0),
                            }),
                    });
                yield return null;
                secondTileBase = go.GetComponentInChildren<Tilemap>()!
                    .GetTile(Vector3Int.zero);
                Assert.IsTrue(firstTileBase == null);
                Assert.IsNotNull(secondTileBase);
                Assert.AreSame(secondSprite, ((Tile)secondTileBase!).sprite);

                UnityEngine.Object.Destroy(go);
                yield return null;
                Assert.IsTrue(secondTileBase == null);
            }
            finally
            {
                if (go != null)
                    UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(firstSprite);
                DestroyTestSprite(secondSprite);
            }
            yield return new ExitPlayMode();
        }

        [Test]
        public void ClearAndDestroy_DoNotDestroyAssetDatabaseTileBase()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) => new TestTile(resolvedClient, node),
            };
            var writableFactories =
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>();
            var tileValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                writableFactories)!;
            var generatedTile = ScriptableObject.CreateInstance<Tile>();
            var database = ScriptableObject.CreateInstance<NeoAssetDatabase>();
            database.SetTileClassAsset(
                TileClassId,
                "Assets/Neo/Generated/Tiles/tile-class.asset",
                "hash-class",
                generatedTile);
            var go = new GameObject("NeoTileGridRenderer owned cache test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.AssetDatabase = database;
                var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
                var layers = new[]
                {
                    new TestTileLayerRuntime(
                        "background-layer",
                        "Background",
                        TileClassId,
                        null,
                        null,
                        new[]
                        {
                            new NeoTileProjection(
                                "tile-1",
                                "background-layer",
                                Vector2Int.zero,
                                tileValue,
                                0),
                        }),
                };

                renderer.Render(primitive, layers);
                renderer.Clear();
                Assert.IsTrue(generatedTile != null);

                renderer.Render(primitive, layers);
                UnityEngine.Object.DestroyImmediate(go);
                Assert.IsTrue(generatedTile != null);
            }
            finally
            {
                if (go != null)
                    UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(generatedTile);
                UnityEngine.Object.DestroyImmediate(database);
            }
        }

        [Test]
        public void Render_UsesSmartTileRuleTileWhenGeneratedTileExposesSmartTile()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) => new TestTile(resolvedClient, node),
            };
            var tile = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var fallbackSprite = CreateTestSprite("fallback");
            tile.Sprite = fallbackSprite;
            var smartTile = new TestSmartTile
            {
                DefaultCollider = NeoSmartTileOptionIds.ColliderNone,
            };
            smartTile.Rules.Add(new TestSmartTileRule
            {
                Collider = NeoSmartTileOptionIds.ColliderSprite,
                Output = NeoSmartTileOptionIds.OutputSingle,
            });
            tile.SmartTile = smartTile;

            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var go = new GameObject("NeoTileGridRenderer smart tile test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    primitive,
                    new[]
                    {
                        new TestTileLayerRuntime(
                            "background-layer",
                            "Background",
                            TileClassId,
                            null,
                            null,
                            new[]
                            {
                                new NeoTileProjection(
                                    "smart-tile-1",
                                    "background-layer",
                                    Vector2Int.zero,
                                    tile,
                                    0),
                            }),
                    });

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap);
                var renderedTile = tilemap!.GetTile(Vector3Int.zero);
                Assert.IsInstanceOf<NeoRuleTile>(renderedTile);
                var ruleTile = (NeoRuleTile)renderedTile;
                Assert.AreSame(fallbackSprite, ruleTile.m_DefaultSprite);
                Assert.AreEqual(Tile.ColliderType.None, ruleTile.m_DefaultColliderType);
                Assert.AreEqual(1, ruleTile.m_TilingRules.Count);
                Assert.AreEqual(
                    Tile.ColliderType.Sprite,
                    ruleTile.m_TilingRules[0].m_ColliderType);

                // A cached rule can still be called after its native tile is gone.
                // DontCare matches even without a live neighbor while attached.
                int rule = ruleTile.RegisterCustomNeighbor(
                    new NeoRuleTileNeighbor(Vector3Int.right, NeoSmartTileNeighborKind.DontCare));
                Assert.IsTrue(ruleTile.RuleMatch(rule, null!));
                renderer.Clear();
                Assert.IsFalse(ruleTile.RuleMatch(rule, null!));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(fallbackSprite.texture);
                UnityEngine.Object.DestroyImmediate(fallbackSprite);
            }
        }

        [TestCase(0)]
        [TestCase(5)]
        [TestCase(-2)]
        public void Render_PaintingNeighborRefreshesSmartTileAndMatchesSubtype(int order)
        {
            var client = NeoTestSaveStack.ClientFromSchema(
                BuildClassBackedTileGridProjectData());
            var factories = BuildInheritanceTileFactories();
            var smartTileValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var neighborValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "sub-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var defaultSprite = CreateTestSprite("smart-default");
            var connectedSprite = CreateTestSprite("smart-connected");
            var neighborSprite = CreateTestSprite("subclass-neighbor");
            smartTileValue.Sprite = defaultSprite;
            neighborValue.Sprite = neighborSprite;
            var smart = SmartTileWithInheritsClassNeighbor(
                connectedSprite,
                BaseTileClassId);
            ((TestSmartTileRule)smart.Rules[0]).SortingOrder = order;
            smartTileValue.SmartTile = smart;

            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var layer = new MutableTestTileLayerRuntime(
                "background-layer",
                "Background",
                TileClassId);
            layer.SetTile(new NeoTileProjection(
                "smart-origin",
                "background-layer",
                Vector2Int.zero,
                smartTileValue,
                0));
            var content = new TestTileGridContent(primitive, new[] { layer });
            var go = new GameObject("NeoTileGridRenderer smart neighbor refresh test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap);
                Assert.IsInstanceOf<NeoRuleTile>(tilemap!.GetTile(Vector3Int.zero));
                Assert.AreSame(defaultSprite, tilemap.GetSprite(Vector3Int.zero));

                var maps = go.GetComponentsInChildren<Tilemap>();
                Assert.AreEqual(order == 0 ? 1 : 2, maps.Length);
                var matchMap = order == 0 ? tilemap : maps[1];
                var group = go.GetComponentInChildren<UnityEngine.Rendering.SortingGroup>();
                Assert.AreEqual(order != 0, group != null);
                Assert.AreEqual(order, matchMap.GetComponent<TilemapRenderer>().sortingOrder);
                if (order != 0)
                    Assert.IsNull(matchMap.GetSprite(Vector3Int.zero));

                layer.SetTile(new NeoTileProjection(
                    "subclass-neighbor",
                    BackgroundLayerClassId,
                    new Vector2Int(1, 0),
                    neighborValue,
                    1));
                primitive.NotifyTileLayerChanged(
                    "background-layer",
                    Array.Empty<Vector2Int>(),
                    new[] { new Vector2Int(1, 0) },
                    NeoTileGridChangeSourceKind.Direct,
                    null);

                Assert.AreSame(neighborSprite, tilemap.GetSprite(new Vector3Int(1, 0, 0)));
                Assert.AreSame(connectedSprite, matchMap.GetSprite(Vector3Int.zero));
                if (order != 0)
                {
                    Assert.AreSame(defaultSprite, tilemap.GetSprite(Vector3Int.zero));
                    Assert.IsNull(matchMap.GetSprite(Vector3Int.right));
                    Assert.AreEqual(Tile.ColliderType.None, matchMap.GetColliderType(Vector3Int.zero));
                    Assert.IsTrue(renderer.TryClearTile("background-layer", Vector2Int.right));
                    Assert.IsNull(matchMap.GetSprite(Vector3Int.zero));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(defaultSprite);
                DestroyTestSprite(connectedSprite);
                DestroyTestSprite(neighborSprite);
            }
        }

        /// <summary>
        /// A smart tile painted beside another refreshes it through Unity's
        /// rule tile refresh, which the renderer does not repeat.
        /// </summary>
        [Test]
        public void Render_PaintingASmartNeighborRefreshesTheSmartTileBesideIt()
        {
            var client = NeoTestSaveStack.ClientFromSchema(
                BuildClassBackedTileGridProjectData());
            var factories = BuildInheritanceTileFactories();
            var smartTileValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var neighborValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "sub-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var defaultSprite = CreateTestSprite("smart-default");
            var connectedSprite = CreateTestSprite("smart-connected");
            var neighborSprite = CreateTestSprite("smart-neighbor-default");
            var neighborConnectedSprite = CreateTestSprite("smart-neighbor-connected");
            smartTileValue.Sprite = defaultSprite;
            neighborValue.Sprite = neighborSprite;
            smartTileValue.SmartTile = SmartTileWithInheritsClassNeighbor(
                connectedSprite,
                BaseTileClassId);
            neighborValue.SmartTile = SmartTileWithInheritsClassNeighbor(
                neighborConnectedSprite,
                BaseTileClassId);

            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var layer = new MutableTestTileLayerRuntime(
                "background-layer",
                "Background",
                TileClassId);
            layer.SetTile(new NeoTileProjection(
                "smart-origin",
                "background-layer",
                Vector2Int.zero,
                smartTileValue,
                0));
            var content = new TestTileGridContent(primitive, new[] { layer });
            var go = new GameObject("NeoTileGridRenderer smart beside smart test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap);
                Assert.AreSame(defaultSprite, tilemap!.GetSprite(Vector3Int.zero));

                layer.SetTile(new NeoTileProjection(
                    "smart-neighbor",
                    BackgroundLayerClassId,
                    new Vector2Int(1, 0),
                    neighborValue,
                    1));
                primitive.NotifyTileLayerChanged(
                    "background-layer",
                    Array.Empty<Vector2Int>(),
                    new[] { new Vector2Int(1, 0) },
                    NeoTileGridChangeSourceKind.Direct,
                    null);

                Assert.IsInstanceOf<NeoRuleTile>(tilemap.GetTile(new Vector3Int(1, 0, 0)));
                Assert.AreSame(neighborSprite, tilemap.GetSprite(new Vector3Int(1, 0, 0)));
                Assert.AreSame(connectedSprite, tilemap.GetSprite(Vector3Int.zero));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(defaultSprite);
                DestroyTestSprite(connectedSprite);
                DestroyTestSprite(neighborSprite);
                DestroyTestSprite(neighborConnectedSprite);
            }
        }

        /// <summary>
        /// Smart tile <c>This</c>/<c>NotThis</c> are DEFINITION identity: the
        /// web's <c>ISmartTileNeighborContext</c> pins the compared identity to
        /// "ALWAYS the concrete tile class id ... never a per-derivation
        /// summary id". Unity's built-in constants compare TileBase REFERENCE
        /// identity instead, and the renderer caches one TileBase per placement
        /// value id, so two placements of one tile class held different
        /// instances and a painted run of that tile never joined up.
        /// </summary>
        /// <param name="neighborValueId">
        /// The neighbor placement: a second value of the SMART TILE'S OWN class
        /// (matches) or a value of an unrelated class (does not).
        /// </param>
        [TestCase(
            NeoSmartTileOptionIds.ConditionThis,
            "base-tile-twin",
            true)]
        [TestCase(
            NeoSmartTileOptionIds.ConditionThis,
            "other-tile",
            false)]
        [TestCase(
            NeoSmartTileOptionIds.ConditionNotThis,
            "base-tile-twin",
            false)]
        [TestCase(
            NeoSmartTileOptionIds.ConditionNotThis,
            "other-tile",
            true)]
        public void Render_ThisNeighborComparesTheTileClassNotThePlacementValue(
            string condition,
            string neighborValueId,
            bool expectMatch)
        {
            var client = NeoTestSaveStack.ClientFromSchema(
                BuildClassBackedTileGridProjectData());
            var factories = BuildInheritanceTileFactories();
            var smartTileValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "base-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var neighborValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                neighborValueId,
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            Assert.AreNotEqual(
                smartTileValue.valueId,
                neighborValue.valueId,
                "the two placements must be distinct values");

            var defaultSprite = CreateTestSprite("smart-default");
            var connectedSprite = CreateTestSprite("smart-connected");
            var neighborSprite = CreateTestSprite("smart-neighbor");
            smartTileValue.Sprite = defaultSprite;
            neighborValue.Sprite = neighborSprite;
            smartTileValue.SmartTile = SmartTileWithSelfNeighbor(
                connectedSprite,
                condition);

            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var layer = new MutableTestTileLayerRuntime(
                "background-layer",
                "Background",
                TileClassId);
            layer.SetTile(new NeoTileProjection(
                "smart-origin",
                "background-layer",
                Vector2Int.zero,
                smartTileValue,
                0));
            var content = new TestTileGridContent(primitive, new[] { layer });
            var go = new GameObject("NeoTileGridRenderer smart This neighbor test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap);
                Assert.IsInstanceOf<NeoRuleTile>(tilemap!.GetTile(Vector3Int.zero));

                layer.SetTile(new NeoTileProjection(
                    "smart-neighbor",
                    "background-layer",
                    new Vector2Int(1, 0),
                    neighborValue,
                    1));
                primitive.NotifyTileLayerChanged(
                    "background-layer",
                    Array.Empty<Vector2Int>(),
                    new[] { new Vector2Int(1, 0) },
                    NeoTileGridChangeSourceKind.Direct,
                    null);

                Assert.AreSame(
                    expectMatch ? connectedSprite : defaultSprite,
                    tilemap.GetSprite(Vector3Int.zero),
                    expectMatch
                        ? $"'{condition}' must be satisfied by neighbor '{neighborValueId}'"
                        : $"'{condition}' must be refused by neighbor '{neighborValueId}'");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(defaultSprite);
                DestroyTestSprite(connectedSprite);
                DestroyTestSprite(neighborSprite);
            }
        }

        [Test]
        public void Render_InheritsFromClassRuleRejectsUnrelatedNeighbor()
        {
            var client = NeoTestSaveStack.ClientFromSchema(
                BuildClassBackedTileGridProjectData());
            var factories = BuildInheritanceTileFactories();
            var smartTileValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var neighborValue = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "other-tile",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var defaultSprite = CreateTestSprite("smart-default");
            var connectedSprite = CreateTestSprite("smart-connected");
            var neighborSprite = CreateTestSprite("unrelated-neighbor");
            smartTileValue.Sprite = defaultSprite;
            neighborValue.Sprite = neighborSprite;
            smartTileValue.SmartTile = SmartTileWithInheritsClassNeighbor(
                connectedSprite,
                TileClassId);

            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
            var layer = new MutableTestTileLayerRuntime(
                "background-layer",
                "Background",
                TileClassId);
            layer.SetTile(new NeoTileProjection(
                "smart-origin",
                "background-layer",
                Vector2Int.zero,
                smartTileValue,
                0));
            var content = new TestTileGridContent(primitive, new[] { layer });
            var go = new GameObject("NeoTileGridRenderer smart unrelated neighbor test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.IsNotNull(tilemap);

                layer.SetTile(new NeoTileProjection(
                    "unrelated-neighbor",
                    "background-layer",
                    new Vector2Int(1, 0),
                    neighborValue,
                    1));
                primitive.NotifyTileLayerChanged(
                    "background-layer",
                    Array.Empty<Vector2Int>(),
                    new[] { new Vector2Int(1, 0) },
                    NeoTileGridChangeSourceKind.Direct,
                    null);

                Assert.AreSame(neighborSprite, tilemap!.GetSprite(new Vector3Int(1, 0, 0)));
                Assert.AreSame(defaultSprite, tilemap.GetSprite(Vector3Int.zero));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(defaultSprite);
                DestroyTestSprite(connectedSprite);
                DestroyTestSprite(neighborSprite);
            }
        }

        [Test]
        public void Render_RendersObjectCompositionChildrenInsteadOfParentSprite()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var tileSprite = CreateTestSprite("child-tile");
            var factories = BuildClassBackedReadOnlyFactories(tileSprite);
            var writableFactories = BuildClassBackedWritableFactories();
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var parentSprite = CreateTestSprite("parent");
            var childSprite = CreateTestSprite("child-object");
            var obj = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                factories,
                writableFactories)!;
            var tile = (TestTile)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "floor-local",
                factories,
                writableFactories)!;
            var tileLayerLink = (TestTileLayerLink)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-floor-link",
                factories,
                writableFactories)!;
            tile.Sprite = tileSprite;
            obj.Sprite = parentSprite;
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestSpriteChild
                {
                    Name = "Sprite Child",
                    Sprite = childSprite,
                    Position = new NeoReadOnlyVector3(0f, 0f, 0f),
                    Size = new NeoReadOnlyVector3(2f, 1f, 0f),
                },
                tileLayerLink,
            };
            var go = new GameObject("NeoTileGridRenderer object composition test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.CellSize = 2f;
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[]
                    {
                        new TestObjectLayerRuntime(
                            "object-layer",
                            "Objects",
                            ObjectClassId,
                            null,
                            12,
                            new[]
                            {
                                new NeoObjectProjection(
                                    "object-1",
                                    "object-layer",
                                    new Vector2Int(3, 4),
                                    new[] { new Vector2Int(3, 4) },
                                    obj,
                                    1),
                            }),
                    });

                var objectRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1");
                Assert.IsNotNull(objectRoot);
                Assert.AreEqual(new Vector3(6f, 8f, 0f), objectRoot!.localPosition);

                var spriteRenderers = objectRoot.GetComponentsInChildren<SpriteRenderer>();
                Assert.AreEqual(1, spriteRenderers.Length, "A tile layer link flattens into its Tilemap, not under the object.");
                Assert.IsFalse(System.Array.Exists(
                    spriteRenderers,
                    spriteRenderer => spriteRenderer.sprite == parentSprite));

                var spriteChild = objectRoot.Find("Sprite Child");
                Assert.IsNotNull(spriteChild);
                var spriteChildRenderer = spriteChild!.GetComponent<SpriteRenderer>();
                Assert.AreEqual(new Vector3(2f, 1f, 0f), spriteChild.localPosition);
                Assert.AreSame(childSprite, spriteChildRenderer.sprite);
                Assert.AreEqual(4f, spriteChildRenderer.bounds.size.x, 0.0001f);
                Assert.AreEqual(2f, spriteChildRenderer.bounds.size.y, 0.0001f);
                Assert.AreEqual(12, spriteChildRenderer.sortingOrder);
                Assert.AreEqual(1, objectRoot.childCount);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(parentSprite.texture);
                UnityEngine.Object.DestroyImmediate(parentSprite);
                UnityEngine.Object.DestroyImmediate(childSprite.texture);
                UnityEngine.Object.DestroyImmediate(childSprite);
                UnityEngine.Object.DestroyImmediate(tileSprite.texture);
                UnityEngine.Object.DestroyImmediate(tileSprite);
            }
        }

        [Test]
        public void Render_AddsSortingGroupWithLayerSortingAndAuthoredSortAtRoot()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            obj.SortingGroup = new TestSortingGroup { SortAtRoot = true };
            var go = new GameObject("NeoTileGridRenderer sorting group test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var objectRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1");
                Assert.IsNotNull(objectRoot);
                // The component sits on the object, which sits at its sort point.
                Assert.IsTrue(objectRoot!.TryGetComponent(
                    out UnityEngine.Rendering.SortingGroup sortingGroup));
                Assert.IsNotNull(objectRoot.Find("Content"));
                Assert.IsTrue(sortingGroup.sortAtRoot);
                Assert.AreEqual("Default", sortingGroup.sortingLayerName);
                // The layer's order; membership rank never adds to it.
                Assert.AreEqual(12, sortingGroup.sortingOrder);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_OmitsSortingGroupWhenObjectAuthoredNone()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            var go = new GameObject("NeoTileGridRenderer ungrouped object test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var objectRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1");
                Assert.IsNotNull(objectRoot);
                Assert.IsFalse(objectRoot!.TryGetComponent(
                    out UnityEngine.Rendering.SortingGroup _));
                Assert.IsNull(objectRoot.Find("Content"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_GroupedObjectSitsAtSortPointAndLeavesArtInPlace()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            var root = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var part = (TestComposedObject)SpawnAnimationTestObject(client, new Vector2Int(5, 5)).Info;
            part.Name = "Part";
            part.Position = new NeoReadOnlyVector3(1, 2, 0);
            part.Children = new INeoWorldObjectValue[]
            {
                new TestSpriteChild { Name = "Art", Position = new(0.25f, 0.5f, 0), Size = new(2, 3, 0) },
            };
            root.Children = new INeoWorldObjectValue[]
            {
                part, new TestSpriteChild { Name = "Base", Position = new(-1, 0, 0) },
            };
            GameObject? go = null;
            NeoTileGridRenderer RenderInto(string name)
            {
                go = new GameObject(name);
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.CellSize = 2;
                renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(root, "Default", 12) });
                return renderer;
            }
            try
            {
                var ungroupedRenderer = RenderInto("Ungrouped");
                var ungrouped = go!.GetComponentsInChildren<SpriteRenderer>(true)
                    .ToDictionary(sprite => sprite.name, sprite => sprite.transform.position);
                int ungroupedTransforms = go.GetComponentsInChildren<Transform>(true).Length;
                Assert.IsTrue(ungroupedRenderer.TryGetObjectRoot("object-1", out var ungroupedRoot));
                var corner = ungroupedRoot.transform.localPosition;
                Assert.AreEqual(2, ungrouped.Count);
                Assert.IsEmpty(go.GetComponentsInChildren<UnityEngine.Rendering.SortingGroup>(true));
                UnityEngine.Object.DestroyImmediate(go);

                root.SortingGroup = SortingGroupOf(client, root);
                part.SortingGroup = SortingGroupOf(client, part);
                WriteSortPoint(root, new Vector2(1.25f, 0.4f));
                WriteSortPoint(part, new Vector2(0.5f, 0.75f));
                var renderer = RenderInto("Grouped");

                // Every renderer is still found, and each one is exactly where
                // the ungrouped render put it: the pair moves no art.
                var grouped = go!.GetComponentsInChildren<SpriteRenderer>(true);
                CollectionAssert.AreEquivalent(ungrouped.Keys, grouped.Select(sprite => sprite.name));
                foreach (var sprite in grouped)
                    AssertSamePosition(ungrouped[sprite.name], sprite.transform.position);
                // Two groups, one Content each; nothing else is added.
                Assert.AreEqual(ungroupedTransforms + 2, go.GetComponentsInChildren<Transform>(true).Length);

                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var content = placed.transform.Find("Content");
                AssertSamePosition(corner + new Vector3(2.5f, 0.8f, 0), placed.transform.localPosition);
                AssertSamePosition(new Vector3(-2.5f, -0.8f, 0), content.localPosition);
                Assert.IsTrue(placed.TryGetComponent(out UnityEngine.Rendering.SortingGroup sortingGroup));
                Assert.AreEqual(12, sortingGroup.sortingOrder);
                Assert.IsNotNull(content.Find("Base"));

                // The composition child sits at its own sort point, measured
                // from that child's origin.
                var partRoot = content.Find("Part");
                AssertSamePosition(new Vector3(3, 5.5f, 0), partRoot.localPosition);
                Assert.IsTrue(partRoot.TryGetComponent(out UnityEngine.Rendering.SortingGroup _));
                AssertSamePosition(new Vector3(-1, -1.5f, 0), partRoot.Find("Content").localPosition);
                Assert.IsNotNull(partRoot.Find("Content/Art"));
            }
            finally
            {
                if (go != null)
                    UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Render_SortPointWriteMovesTheOwnerAndNotItsArtInTheSameRefresh(bool composition)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            // A composition child's Position stays unchanged throughout, so
            // only the group filter can refresh it.
            var (root, grouped) = BuildSortPointOwner(client, composition);
            var go = new GameObject("Live sort point");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var owner = composition ? placed.transform.Find("Part") : placed.transform;
                var content = owner.Find("Content");
                var drawn = go.GetComponentInChildren<SpriteRenderer>();
                var artWorld = drawn.transform.position;
                var artLocal = drawn.transform.localPosition;
                var rootLocal = placed.transform.localPosition;
                AssertSamePosition(new Vector3(-1, 0, 0), content.localPosition);
                var corner = owner.localPosition + content.localPosition;

                foreach (var point in new[] { new Vector2(1.5f, 0.25f), new Vector2(-0.5f, 2f) })
                {
                    WriteSortPoint(grouped, point);
                    AssertSamePosition(new Vector3(point.x * 2, point.y * 2, 0), -content.localPosition);
                    AssertSamePosition(corner, owner.localPosition + content.localPosition);
                    AssertSamePosition(artWorld, drawn.transform.position);
                    Assert.AreEqual(artLocal, drawn.transform.localPosition);
                    if (composition)
                        Assert.AreEqual(rootLocal, placed.transform.localPosition);
                }

                // A frame's writes coalesce into its one refresh.
                client.BeginAnimationFrame();
                WriteSortPoint(grouped, new Vector2(3, 3));
                WriteSortPoint(grouped, new Vector2(0.75f, 0.125f));
                client.EndAnimationFrame();
                AssertSamePosition(new Vector3(1.5f, 0.25f, 0), -content.localPosition);
                AssertSamePosition(artWorld, drawn.transform.position);

                // Nothing was respawned.
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var after));
                Assert.AreSame(placed, after);
                Assert.AreSame(drawn, go.GetComponentInChildren<SpriteRenderer>());

                // Edit Mode never dispatches OnDestroy, so the bindings outlive
                // the destroyed hierarchy; a later write must not reach it.
                UnityEngine.Object.DestroyImmediate(go);
                Assert.DoesNotThrow(() => WriteSortPoint(grouped, Vector2.one));
            }
            finally
            {
                if (go != null)
                    UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Render_VariantSortPointWriteMovesTheOwnerAndNotItsArt(bool composition)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            var (root, grouped) = BuildSortPointOwner(client, composition);
            var go = new GameObject("Variant sort point");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var owner = composition ? placed.transform.Find("Part") : placed.transform;
                var content = owner.Find("Content");
                var drawn = go.GetComponentInChildren<SpriteRenderer>();
                var artWorld = drawn.transform.position;
                var rootLocal = placed.transform.localPosition;
                var corner = owner.localPosition + content.localPosition;

                // An in-place variant swap writes the group's SortPoint row.
                var group = ((TestNodeSortingGroup)grouped.SortingGroup!).BackingNode;
                string pointId = group.Get<NeoMemberVector2>("SortPoint").value!.id;
                client.PrepareVariantApply(
                    NeoGeneratedTypesSupport.AsWritable(grouped.BackingNode),
                    _ => client.SetWritableValue(NeoValueOwnership.Session, new Vector2MemberValue
                    {
                        id = pointId,
                        value = new NeoVector2Value { x = 1.5f, y = 0.25f },
                    }));

                AssertSamePosition(new Vector3(3, 0.5f, 0), -content.localPosition);
                AssertSamePosition(corner, owner.localPosition + content.localPosition);
                AssertSamePosition(artWorld, drawn.transform.position);
                if (composition)
                    Assert.AreEqual(rootLocal, placed.transform.localPosition);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var after));
                Assert.AreSame(placed, after);
                Assert.AreSame(drawn, go.GetComponentInChildren<SpriteRenderer>());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Render_SortingGroupReplacementMovesTheOwnerToTheNewGroup(bool composition)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            var (root, grouped) = BuildSortPointOwner(client, composition);
            var go = new GameObject("Replaced sort point");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var owner = composition ? placed.transform.Find("Part") : placed.transform;
                var content = owner.Find("Content");
                var drawn = go.GetComponentInChildren<SpriteRenderer>();
                var artWorld = drawn.transform.position;
                var corner = owner.localPosition + content.localPosition;

                // Assigning a new group disposes the node the pivot read from.
                var previous = ((TestNodeSortingGroup)grouped.SortingGroup!).BackingNode;
                Assert.DoesNotThrow(() => AssignSortingGroup(client, grouped, new Vector2(1.5f, 0.25f)));
                Assert.IsTrue(previous.isDisposed);
                AssertSamePosition(new Vector3(3, 0.5f, 0), -content.localPosition);
                AssertSamePosition(corner, owner.localPosition + content.localPosition);
                AssertSamePosition(artWorld, drawn.transform.position);

                // The pivot follows the new group's own writes.
                WriteSortPoint(grouped, new Vector2(-0.5f, 2f));
                AssertSamePosition(new Vector3(-1, 4, 0), -content.localPosition);

                // A later Position write moves the owner and keeps the pivot.
                var ownerWorld = owner.position;
                Assert.DoesNotThrow(() => WritePosition(grouped, new Vector3(2, 3, 0)));
                Assert.AreNotEqual(ownerWorld, owner.position);
                AssertSamePosition(new Vector3(-1, 4, 0), -content.localPosition);
                AssertSamePosition(artWorld + (owner.position - ownerWorld), drawn.transform.position);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Render_NullSortingGroupKeepsThePivotUntilTheNextGroup(bool composition)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            var (root, grouped) = BuildSortPointOwner(client, composition);
            var go = new GameObject("Null sort point");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var owner = composition ? placed.transform.Find("Part") : placed.transform;
                var content = owner.Find("Content");
                AssignSortingGroup(client, grouped, new Vector2(1.5f, 0.25f));
                AssertSamePosition(new Vector3(3, 0.5f, 0), -content.localPosition);

                // Null keeps the group node but clears its value, so its
                // SortPoint is gone; the pivot keeps its last point.
                var node = ((TestNodeSortingGroup)grouped.SortingGroup!).BackingNode;
                Assert.DoesNotThrow(() => AssignSortingGroup(client, grouped, null));
                Assert.IsNull(grouped.SortingGroup);
                Assert.IsFalse(node.isDisposed);
                Assert.DoesNotThrow(() => WritePosition(grouped, new Vector3(2, 3, 0)));
                AssertSamePosition(new Vector3(3, 0.5f, 0), -content.localPosition);
                var corner = owner.localPosition + content.localPosition;

                // The next group takes over the pivot.
                Assert.DoesNotThrow(() => AssignSortingGroup(client, grouped, new Vector2(0.75f, 1f)));
                AssertSamePosition(new Vector3(1.5f, 2, 0), -content.localPosition);
                AssertSamePosition(corner, owner.localPosition + content.localPosition);
                WriteSortPoint(grouped, new Vector2(-0.5f, 2f));
                AssertSamePosition(new Vector3(-1, 4, 0), -content.localPosition);
                AssertSamePosition(corner, owner.localPosition + content.localPosition);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        /// <summary>
        /// Writes a new sorting group at <paramref name="point"/>, or null,
        /// into the owner's <c>SortingGroup</c> key, as a generated setter
        /// assigning a value does.
        /// </summary>
        private static void AssignSortingGroup(NeoClient client, TestComposedObject obj, Vector2? point)
        {
            NeoValueWritePayload? payload = null;
            if (point is { } sortPoint)
            {
                var group = NeoGeneratedTypesSupport.CreateWritableClassValue(
                    client,
                    SortingGroupClassId,
                    new NeoGeneratedConstructorValue("SortPoint", "sorting-group-sort-point-member", sortPoint));
                payload = NeoGeneratedTypesSupport.ValueReference(new TestNodeSortingGroup(client, group));
            }
            NeoGeneratedTypesSupport.SetValue(
                NeoGeneratedTypesSupport.AsWritable(obj.BackingNode), "SortingGroup", payload);
        }

        /// <summary>
        /// A Position write the renderer reads back through the test double.
        /// </summary>
        private static void WritePosition(TestComposedObject obj, Vector3 position)
        {
            obj.Position = new NeoReadOnlyVector3(position);
            NeoGeneratedTypesSupport.SetValue(
                NeoGeneratedTypesSupport.AsWritable(obj.BackingNode),
                "Position",
                NeoValueWritePayload.FromValue(position));
        }

        /// <summary>
        /// A placed root whose group lives on the root itself or, with
        /// <paramref name="composition"/>, on its one composition child
        /// <c>Part</c>. Either way the group carries one art child.
        /// </summary>
        private static (TestComposedObject Root, TestComposedObject Grouped) BuildSortPointOwner(
            NeoClient client,
            bool composition)
        {
            var root = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var art = new TestSpriteChild { Name = "Art", Position = new(0.25f, 0.5f, 0) };
            var grouped = root;
            if (composition)
            {
                grouped = (TestComposedObject)SpawnAnimationTestObject(client, new Vector2Int(5, 5)).Info;
                grouped.Name = "Part";
                grouped.Position = new NeoReadOnlyVector3(1, 2, 0);
                grouped.Children = new INeoWorldObjectValue[] { art };
                root.Children = new INeoWorldObjectValue[] { grouped };
            }
            else
            {
                root.Children = new INeoWorldObjectValue[] { art };
            }
            grouped.SortingGroup = SortingGroupOf(client, grouped);
            return (root, grouped);
        }

        private static NeoTileGridRenderer RenderSortPointOwner(
            GameObject go,
            NeoClient client,
            TestComposedObject root)
        {
            var renderer = go.AddComponent<NeoTileGridRenderer>();
            renderer.CellSize = 2;
            renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                new List<ReadOnlyNeoTileLayerRuntime>(),
                new[] { ObjectLayerWithSingleInstance(root, "Default", 12) });
            return renderer;
        }

        [Test]
        public void Render_ObjectsOrderBySortPointYAndSwapWithIt()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            var a = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var b = (TestComposedObject)SpawnAnimationTestObject(client, new Vector2Int(5, 5)).Info;
            b.Position = new NeoReadOnlyVector3(1, 0, 0);
            foreach (var obj in new[] { a, b })
            {
                obj.Children = new INeoWorldObjectValue[] { new TestSpriteChild { Name = "Art" } };
                obj.SortingGroup = SortingGroupOf(client, obj);
            }
            WriteSortPoint(a, new Vector2(0.5f, 0.2f));
            WriteSortPoint(b, new Vector2(0.5f, 0.8f));
            var layer = new TestObjectLayerRuntime("object-layer", "Objects", ObjectClassId, "Default", 12,
                new[]
                {
                    new NeoObjectProjection("object-a", "object-layer", Vector2Int.zero, new[] { Vector2Int.zero }, a, 1),
                    new NeoObjectProjection("object-b", "object-layer", Vector2Int.right, new[] { Vector2Int.right }, b, 2),
                });
            var go = new GameObject("Sort point order");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(), new[] { layer });
                Assert.IsTrue(renderer.TryGetObjectRoot("object-a", out var rootA));
                Assert.IsTrue(renderer.TryGetObjectRoot("object-b", out var rootB));
                var groupA = rootA.GetComponentInChildren<UnityEngine.Rendering.SortingGroup>();
                var groupB = rootB.GetComponentInChildren<UnityEngine.Rendering.SortingGroup>();
                var artA = rootA.GetComponentInChildren<SpriteRenderer>().transform.position;
                var artB = rootB.GetComponentInChildren<SpriteRenderer>().transform.position;
                // Unity resolves draw order on the render thread and exposes no
                // order to a headless EditMode test. What it sorts by is: equal
                // sorting layer and order, then distance along the camera's
                // transparency sort axis — (0, 1, 0) in Neowyn — measured at
                // each group's own transform. Equal keys plus those positions
                // are therefore the observable stacking.
                Assert.AreEqual(groupA.sortingLayerID, groupB.sortingLayerID);
                Assert.AreEqual(groupA.sortingOrder, groupB.sortingOrder);
                Assert.Greater(groupB.transform.position.y, groupA.transform.position.y,
                    "B sorts farther along the axis, so it draws first and A draws in front.");

                WriteSortPoint(a, new Vector2(0.5f, 0.8f));
                WriteSortPoint(b, new Vector2(0.5f, 0.2f));
                Assert.Greater(groupA.transform.position.y, groupB.transform.position.y,
                    "Swapping the points swaps the stacking.");
                AssertSamePosition(artA, rootA.GetComponentInChildren<SpriteRenderer>().transform.position);
                AssertSamePosition(artB, rootB.GetComponentInChildren<SpriteRenderer>().transform.position);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_VisibilityChangeDoesNotReadUnchangedPlacementPosition()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            var (root, _) = BuildSortPointOwner(client, composition: false);
            root.EnabledFromNode = true;
            var go = new GameObject("Visibility without movement");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.That(renderer.TryGetObjectRoot("object-1", out var placed), Is.True);
                var node = NeoGeneratedTypesSupport.AsWritable(root.BackingNode);
                root.PositionReads = 0;
                node.Get<NeoMemberBoolWritable>("Enabled").Set(false);
                Assert.That(placed.activeSelf, Is.False);
                node.Get<NeoMemberBoolWritable>("Enabled").Set(true);
                Assert.That(placed.activeSelf, Is.True);
                Assert.That(root.PositionReads, Is.Zero, "Visibility does not move the placement.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_MovedObjectWritesItsPositionBackWithoutMovingAgain()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            var (root, _) = BuildSortPointOwner(client, composition: false);
            root.PositionFromNode = true;
            var go = new GameObject("Position write-back test");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var transform = placed.transform;
                var start = root.Position.Value;
                var pivot = transform.localPosition;
                int changes = 0;
                using var watch = root.WatchAnyChange((_, _, _) => changes++);

                // A body moves the object; the move is written back in cells
                // and the write does not move the object again.
                transform.localPosition = pivot + new Vector3(3, -1, 0);
                LateUpdate(renderer);
                AssertSamePosition(start + new Vector3(1.5f, -0.5f, 0), root.Position.Value);
                Assert.AreEqual(pivot + new Vector3(3, -1, 0), transform.localPosition);
                Assert.Greater(changes, 0);

                // An object nothing moved writes nothing.
                changes = 0;
                LateUpdate(renderer);
                Assert.AreEqual(0, changes);

                // Any other Position write still moves the object, and is not
                // written back as a move.
                NeoGeneratedTypesSupport.SetPlacementVector3(
                    root.WritableBackingNode,
                    "Position",
                    new NeoReadOnlyVector3(start + new Vector3(2, 1, 0)));
                AssertSamePosition(pivot + new Vector3(4, 2, 0), transform.localPosition);
                changes = 0;
                LateUpdate(renderer);
                Assert.AreEqual(0, changes);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_MoveTheGridRejectsPutsTheObjectBack()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.values["other-shop"] = new ObjectMemberValue
            {
                id = "other-shop",
                classId = ObjectClassId,
                containerId = "objects-link-objects",
                value = new Dictionary<string, string> { ["Position"] = "other-position" }
            };
            data.values["other-position"] = new Vector3MemberValue
            {
                id = "other-position",
                value = new NeoVector3Value { x = 12, y = 20 }
            };
            SetPlacementTiles(data, "other-shop", Vector2Int.zero);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var obj = (TestComposedObject)BuildClassBackedWritableFactories()[ObjectClassId](
                client, WritableObject(client, "shop-1"));
            obj.PositionFromNode = true;
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            // Moves are validated against the layer's committed index.
            primitive.LookupCache.ObjectRecords(ObjectsLayerClassId);
            NeoGeneratedTypesSupport.SetPlacementVector3(obj.WritableBackingNode, "Position", new NeoReadOnlyVector3(10, 20, 0));
            var go = new GameObject("Rejected write-back test");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(primitive,
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var start = placed.transform.localPosition;

                // The other shop holds cell (12, 20).
                placed.transform.localPosition = start + new Vector3(2, 0, 0);
                LateUpdate(renderer);
                Assert.AreEqual(new Vector3(10, 20, 0), obj.Position.Value);
                Assert.AreEqual(start, placed.transform.localPosition);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_ObjectSitsAtItsFractionalPositionFromItsLinkOrigin()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            var (root, _) = BuildSortPointOwner(client, composition: false);
            // The projection's cell (0, 0) holds the rounded Position, so the
            // link origin is (-2, -1).
            root.Position = new NeoReadOnlyVector3(2.25f, 1, 0);
            var go = new GameObject("Fractional position test");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                // (Position - origin) * CellSize + sort point.
                AssertSamePosition(new Vector3(1.5f, 0, 0), placed.transform.localPosition);
                WritePosition(root, new Vector3(3.5f, 1.75f, 0));
                AssertSamePosition(new Vector3(4, 1.5f, 0), placed.transform.localPosition);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_AuthoredColliderStaysOnTheArtAsTheSortPointMoves()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildSortPointProjectData());
            var (root, grouped) = BuildSortPointOwner(client, composition: false);
            root.Collider = new TestObjectCollider
            {
                Size = new NeoReadOnlyVector2(1, 1),
                Offset = new NeoReadOnlyVector2(0.5f, 0.5f),
            };
            var go = new GameObject("Sort point collider test");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var collider = placed.GetComponent<BoxCollider2D>();
                var center = placed.transform.TransformPoint(collider.offset);
                WriteSortPoint(grouped, new Vector2(1.5f, 0.25f));
                AssertSamePosition(center, placed.transform.TransformPoint(collider.offset));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        // Unity calls it after physics and game updates; EditMode tests do not.
        private static void LateUpdate(NeoTileGridRenderer renderer) =>
            typeof(NeoTileGridRenderer)
                .GetMethod("LateUpdate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(renderer, null);

        private static void AssertSamePosition(Vector3 expected, Vector3 actual) =>
            Assert.Less((expected - actual).sqrMagnitude, 1e-8f, $"Expected {expected:F4}, got {actual:F4}.");

        /// <summary>
        /// <see cref="BuildPlacementAnimationProjectData"/> with a
        /// <c>NeoSortingGroup</c>-shaped member on the object class, backed
        /// by real nodes, so a <c>SortPoint</c> write notifies the renderer
        /// the way a generated value's does.
        /// </summary>
        private static ProjectData BuildSortPointProjectData()
        {
            var data = BuildPlacementAnimationProjectData();
            data.classes[SortingGroupClassId] = new NeoSchemaClass
            {
                id = SortingGroupClassId,
                projectId = "project-a",
                name = "Sorting Group",
                schema = new Dictionary<string, string> { ["SortPoint"] = "sorting-group-sort-point-member" },
                system = JObject.FromObject(new { worldKind = "sortingGroup" }),
            };
            data.members["sorting-group-sort-point-member"] = new Vector2Member
            {
                id = "sorting-group-sort-point-member",
                projectId = "project-a",
                name = "SortPoint",
                kind = MemberKind.Vector2,
                DeclaredStorage = NeoMemberStorage.Session,
            };
            data.members["object-sorting-group-member"] = new ClassMember
            {
                id = "object-sorting-group-member",
                projectId = "project-a",
                name = "SortingGroup",
                kind = MemberKind.Class,
                DeclaredClassId = SortingGroupClassId,
                DeclaredStorage = NeoMemberStorage.Session,
            };
            data.classes[ObjectClassId].schema["SortingGroup"] = "object-sorting-group-member";
            ((ObjectMemberValue)data.values["shop-object"]).value!["SortingGroup"] = "shop-object-sorting-group";
            data.values["shop-object-sorting-group"] = new ObjectMemberValue
            {
                id = "shop-object-sorting-group",
                classId = SortingGroupClassId,
                value = new Dictionary<string, string> { ["SortPoint"] = "shop-object-sort-point" },
            };
            data.values["shop-object-sort-point"] = new Vector2MemberValue
            {
                id = "shop-object-sort-point",
                value = new NeoVector2Value { x = 0.5f, y = 0 },
            };
            return data;
        }

        private static TestNodeSortingGroup SortingGroupOf(NeoClient client, TestComposedObject obj) =>
            new(client, obj.BackingNode.Get<NeoMemberClass>("SortingGroup"));

        private static void WriteSortPoint(TestComposedObject obj, Vector2 point) =>
            NeoGeneratedTypesSupport.SetVector2(
                NeoGeneratedTypesSupport.AsWritable(((TestNodeSortingGroup)obj.SortingGroup!).BackingNode),
                "SortPoint",
                point);

        [Test]
        public void Render_AppliesAuthoredSpriteFlipsAndMaskInteraction()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            var childSprite = CreateTestSprite("masked-child");
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestSpriteChild
                {
                    Name = "Masked Child",
                    Sprite = childSprite,
                    FlipX = true,
                    FlipY = true,
                    MaskInteraction =
                        NeoSpriteMaskInteraction.VisibleInsideMask.OptionId(),
                },
            };
            var go = new GameObject("NeoTileGridRenderer sprite state test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var child = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1")
                    ?.Find("Masked Child");
                Assert.IsNotNull(child);
                var childRenderer = child!.GetComponent<SpriteRenderer>();
                Assert.IsTrue(childRenderer.flipX);
                Assert.IsTrue(childRenderer.flipY);
                Assert.AreEqual(
                    SpriteMaskInteraction.VisibleInsideMask,
                    childRenderer.maskInteraction);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(childSprite);
            }
        }

        [Test]
        public void Render_AddsAuthoredSpriteSortingOrderToLayerOrder()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            var nudgedSprite = CreateTestSprite("nudged");
            var plainSprite = CreateTestSprite("plain");
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestSpriteChild
                {
                    Name = "Nudged",
                    Sprite = nudgedSprite,
                    SortingOrder = 5,
                },
                new TestSpriteChild
                {
                    Name = "Plain",
                    Sprite = plainSprite,
                },
            };
            var go = new GameObject("NeoTileGridRenderer sprite order test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var objectRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1");
                Assert.IsNotNull(objectRoot);
                var nudged = objectRoot!.Find("Nudged");
                var plain = objectRoot.Find("Plain");
                Assert.IsNotNull(nudged);
                Assert.IsNotNull(plain);
                // Layer 12 + the authored offset 5.
                Assert.AreEqual(
                    17,
                    nudged!.GetComponent<SpriteRenderer>().sortingOrder);
                // A later sibling gains nothing from its position in Children.
                Assert.AreEqual(
                    12,
                    plain!.GetComponent<SpriteRenderer>().sortingOrder);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(nudgedSprite);
                DestroyTestSprite(plainSprite);
            }
        }

        [Test]
        public void Render_RendersPlacedSpriteObjectThroughItsContract()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var factories =
                new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
                {
                    [ObjectClassId] = (resolvedClient, node) =>
                        new TestSpriteObject(resolvedClient, node),
                };
            var obj = (TestSpriteObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var sprite = CreateTestSprite("placed-sprite");
            obj.Name = "Placed Sprite";
            obj.Sprite = sprite;
            obj.FlipX = true;
            obj.SortingOrder = -2;
            var go = new GameObject("NeoTileGridRenderer sprite object test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var child = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1")
                    ?.Find("Placed Sprite");
                Assert.IsNotNull(child);
                var childRenderer = child!.GetComponent<SpriteRenderer>();
                Assert.AreSame(sprite, childRenderer.sprite);
                Assert.IsTrue(childRenderer.flipX);
                Assert.IsFalse(childRenderer.flipY);
                Assert.AreEqual(10, childRenderer.sortingOrder);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(sprite);
            }
        }

        /// <summary>
        /// A sprite with children renders as an object node with its art on
        /// a child GameObject, so the art's cell-span scale never reaches its
        /// children. A leaf sprite keeps its art on its own GameObject (P111 §4).
        /// </summary>
        [Test]
        public void Render_RendersASpriteWithChildrenAsANodeWithAnArtChild()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            var armSprite = CreateTestSprite("arm");
            var swordSprite = CreateTestSprite("sword");
            var arm = new TestSpriteChild
            {
                Name = "Arm",
                Sprite = armSprite,
                Size = new NeoReadOnlyVector3(new Vector3(2, 1, 0)),
                Position = new NeoReadOnlyVector3(new Vector3(1, 0, 0)),
            };
            var sword = new TestSpriteChild { Name = "Sword", Sprite = swordSprite };
            obj.Children = new INeoWorldObjectValue[] { arm };
            var go = new GameObject("NeoTileGridRenderer sprite node test");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                void Render() => renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });
                Render();
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var root));
                var leaf = root.transform.Find("Arm");
                Assert.AreSame(armSprite, leaf.GetComponent<SpriteRenderer>().sprite, "a leaf sprite draws on its own GameObject");

                arm.Children = new INeoWorldObjectValue[] { sword };
                Render();

                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out root));
                var node = root.transform.Find("Arm");
                Assert.IsNull(node.GetComponent<SpriteRenderer>());
                Assert.AreEqual(Vector3.one, node.localScale);
                Assert.AreSame(armSprite, node.Find("Arm").GetComponent<SpriteRenderer>().sprite);
                Assert.AreSame(swordSprite, node.Find("Sword").GetComponent<SpriteRenderer>().sprite);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(armSprite);
                DestroyTestSprite(swordSprite);
            }
        }

        [Test]
        public void Render_DeactivatesDisabledSpriteChildInsteadOfSkippingIt()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            var hatSprite = CreateTestSprite("hat");
            var hairSprite = CreateTestSprite("hair");
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestSpriteChild
                {
                    Name = "Hat",
                    Sprite = hatSprite,
                    Enabled = false,
                },
                new TestSpriteChild
                {
                    Name = "Hair",
                    Sprite = hairSprite,
                },
            };
            var go = new GameObject("NeoTileGridRenderer disabled sprite child test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var objectRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1");
                Assert.IsNotNull(objectRoot);
                var hat = objectRoot!.Find("Hat");
                Assert.IsNotNull(
                    hat,
                    "a disabled child must still be built, then deactivated");
                Assert.IsFalse(hat!.gameObject.activeSelf);
                Assert.AreSame(
                    hatSprite,
                    hat.GetComponent<SpriteRenderer>().sprite,
                    "the subtree must be intact so a runtime write can reveal it");
                var hair = objectRoot.Find("Hair");
                Assert.IsNotNull(hair);
                Assert.IsTrue(hair!.gameObject.activeSelf);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(hatSprite);
                DestroyTestSprite(hairSprite);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Render_ColliderOnlyChildPreservesItsGeometryAndVisibility(bool enabled)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestComposedChild
                {
                    Name = "SleepTrigger", Enabled = enabled, Position = new NeoReadOnlyVector3(0, -1, 0),
                    Collider = new TestObjectCollider { Size = new NeoReadOnlyVector2(.25f, 1),
                        Offset = new NeoReadOnlyVector2(.5f, .34f), IsTrigger = true },
                },
            };
            var go = new GameObject("Collider-only child");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(), new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });
                var collider = go.GetComponentInChildren<BoxCollider2D>(true);
                Assert.IsNotNull(collider);
                Assert.AreEqual("SleepTrigger", collider.name);
                Assert.AreEqual(enabled, collider.gameObject.activeSelf);
                Assert.AreEqual(new Vector2(.25f, 1), collider.size);
                Assert.AreEqual(new Vector2(.5f, .34f), collider.offset);
                Assert.AreEqual(new Vector3(0, -1, 0), collider.transform.localPosition);
                Assert.IsTrue(collider.isTrigger);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_DisabledCompositionPartAtDepthTwoHidesItsWholeSubtree()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            var hatSprite = CreateTestSprite("hat");
            var hat = new TestSpriteChild { Name = "Hat", Sprite = hatSprite };
            var head = new TestComposedChild
            {
                Name = "Head",
                Enabled = false,
                Children = new INeoWorldObjectValue[] { hat },
            };
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestComposedChild
                {
                    Name = "Body",
                    Children = new INeoWorldObjectValue[] { head },
                },
            };
            var go = new GameObject("NeoTileGridRenderer nested visibility test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var body = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1")
                    ?.Find("Body");
                Assert.IsNotNull(body);
                Assert.IsTrue(body!.gameObject.activeSelf);
                var headRoot = body.Find("Head");
                Assert.IsNotNull(headRoot);
                Assert.IsFalse(headRoot!.gameObject.activeSelf);
                var hatRoot = headRoot.Find("Hat");
                Assert.IsNotNull(
                    hatRoot,
                    "the whole subtree of a disabled part must still be built");
                // Unity's activeInHierarchy model: the parent hides the subtree
                // while each child keeps its own value and its own activeSelf.
                Assert.IsTrue(hatRoot!.gameObject.activeSelf);
                Assert.IsFalse(hatRoot.gameObject.activeInHierarchy);
                Assert.IsTrue(hat.Enabled, "a parent must not rewrite a child's value");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(hatSprite);
            }
        }

        [Test]
        public void Render_ReEnablingAPartRestoresExactlyWhatWasThere()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            var client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            var obj = (TestComposedObject)placed.Info;
            var hairSprite = CreateTestSprite("hair");
            var scarSprite = CreateTestSprite("scar");
            var head = new TestComposedChild
            {
                Name = "Head",
                Enabled = false,
                Children = new INeoWorldObjectValue[]
                {
                    new TestSpriteChild { Name = "Hair", Sprite = hairSprite },
                    new TestSpriteChild
                    {
                        Name = "Scar",
                        Sprite = scarSprite,
                        Enabled = false,
                    },
                },
            };
            obj.Children = new INeoWorldObjectValue[] { head };
            var go = new GameObject("NeoTileGridRenderer re-enable test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var headRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1")
                    ?.Find("Head");
                Assert.IsNotNull(headRoot);
                Assert.IsFalse(headRoot!.gameObject.activeSelf);
                var hair = headRoot.Find("Hair");
                var scar = headRoot.Find("Scar");
                Assert.IsNotNull(hair);
                Assert.IsNotNull(scar);
                Assert.IsTrue(hair!.gameObject.activeSelf);
                Assert.IsFalse(scar!.gameObject.activeSelf);

                head.Enabled = true;
                NotifyObjectVisibilityChanged(obj);

                Assert.IsTrue(headRoot.gameObject.activeSelf);
                Assert.IsTrue(
                    hair.gameObject.activeInHierarchy,
                    "re-enabling the parent must restore its enabled children");
                Assert.IsFalse(
                    scar.gameObject.activeSelf,
                    "an independently disabled child must stay disabled");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(hairSprite);
                DestroyTestSprite(scarSprite);
            }
        }

        [Test]
        public void Render_DisabledObjectContributesNoActiveCollider()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            obj.Enabled = false;
            obj.Collider = new TestObjectCollider
            {
                Size = new NeoReadOnlyVector2(2f, 3f),
            };
            var hatSprite = CreateTestSprite("hat");
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestSpriteChild { Name = "Hat", Sprite = hatSprite },
            };
            var go = new GameObject("NeoTileGridRenderer disabled collider test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.AddSpriteBoundsColliders = true;
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var objectRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1");
                Assert.IsNotNull(objectRoot);
                Assert.IsFalse(objectRoot!.gameObject.activeSelf);
                Assert.IsTrue(
                    objectRoot.TryGetComponent(out BoxCollider2D rootCollider),
                    "the authored collider is still attached, just not active");
                Assert.IsFalse(rootCollider.isActiveAndEnabled);
                var hat = objectRoot.Find("Hat");
                Assert.IsNotNull(hat);
                Assert.IsTrue(hat!.TryGetComponent(out BoxCollider2D childCollider));
                Assert.IsFalse(
                    childCollider.isActiveAndEnabled,
                    "a disabled object's subtree contributes no collider either");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(hatSprite);
            }
        }

        [Test]
        public void Render_DisabledPlacedRootStillSpawnsItsBehaviourDeactivated()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            obj.Enabled = false;
            var hatSprite = CreateTestSprite("hat");
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestSpriteChild { Name = "Hat", Sprite = hatSprite },
            };
            var go = new GameObject("NeoTileGridRenderer disabled root test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var objectRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1");
                Assert.IsNotNull(
                    objectRoot,
                    "a disabled placed object is deactivated, never skipped");
                Assert.IsFalse(objectRoot!.gameObject.activeSelf);
                Assert.IsTrue(
                    objectRoot.TryGetComponent(out NeoObjectBehaviour behaviour));
                Assert.AreSame(obj, behaviour.Object);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var foundRoot));
                Assert.AreSame(objectRoot.gameObject, foundRoot);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(hatSprite);
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        public void Render_NestedPositionWritesPreserveAnchorsAndOnlyMoveTheirOwnTransforms(bool composition, bool destroyComponent)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildPlacementAnimationProjectData());
            var root = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var part = (TestComposedObject)SpawnAnimationTestObject(client, new Vector2Int(5, 5)).Info;
            part.Name = "Part";
            part.Position = new NeoReadOnlyVector3(1, 2, 0);
            var sprite = new TestSpriteObject(client, part.BackingNode)
            {
                Name = "Part",
                Position = part.Position,
                Size = new NeoReadOnlyVector3(2, 3, 0),
            };
            part.Children = new INeoWorldObjectValue[] { new TestSpriteChild { Name = "Art" } };
            var sibling = new TestSpriteChild { Name = "Sibling" };
            root.Children = new INeoWorldObjectValue[] { composition ? part : sprite, sibling };
            void Write(Vector3 position)
            {
                part.Position = sprite.Position = new NeoReadOnlyVector3(position);
                NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(part.BackingNode),
                    "Position", NeoValueWritePayload.FromValue(position));
            }
            var go = new GameObject("Nested positions");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.CellSize = 2;
                renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(root, "Default", 12) });
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var target = placed.transform.Find("Part");
                var other = placed.transform.Find("Sibling");
                var anchor = composition ? Vector3.zero : new Vector3(2, 3, 0);
                Write(new Vector3(-.0625f, 0, 0));
                Assert.AreEqual(anchor + new Vector3(-.125f, 0, 0), target.localPosition);
                var otherPosition = other.localPosition;
                var child = composition ? target.Find("Art") : null;
                var childPosition = child != null ? child.localPosition : Vector3.zero;
                foreach (var offset in new[] { Vector3.zero, new Vector3(.125f, -.25f, 1), Vector3.zero })
                {
                    client.BeginAnimationFrame();
                    Write(Vector3.one);
                    Write(offset);
                    client.EndAnimationFrame();
                    Assert.AreEqual(anchor + offset * 2, target.localPosition);
                    Assert.AreEqual(otherPosition, other.localPosition);
                    if (child != null)
                        Assert.AreEqual(childPosition, child.localPosition);
                }
                // A queued animation callback must not survive teardown.
                client.BeginAnimationFrame();
                Write(Vector3.one);
                var beforeDestroy = target.localPosition;
                if (destroyComponent)
                    UnityEngine.Object.DestroyImmediate(renderer);
                else
                    renderer.Clear();
                Assert.DoesNotThrow(() => client.EndAnimationFrame());
                Assert.DoesNotThrow(() => Write(new Vector3(5, 6, 0)));
                if (destroyComponent)
                    Assert.AreEqual(beforeDestroy, target.localPosition);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [UnityTest]
        public IEnumerator Render_NestedPositionsStopUpdatingAfterRendererDestruction()
        {
            // Unity dispatches OnDestroy for these runtime components in Play Mode.
            yield return new EnterPlayMode();
            Render_NestedPositionWritesPreserveAnchorsAndOnlyMoveTheirOwnTransforms(false, true);
            Render_NestedPositionWritesPreserveAnchorsAndOnlyMoveTheirOwnTransforms(true, true);
            yield return new ExitPlayMode();
        }

        [Test]
        public void Render_RuntimeEnabledWriteTogglesAnAlreadyRenderedObject()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            var client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            var obj = (TestComposedObject)placed.Info;
            var hatSprite = CreateTestSprite("hat");
            var hat = new TestSpriteChild
            {
                Name = "Hat",
                Sprite = hatSprite,
                Enabled = false,
            };
            obj.Children = new INeoWorldObjectValue[] { hat };
            var go = new GameObject("NeoTileGridRenderer runtime visibility test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var hatRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1")
                    ?.Find("Hat");
                Assert.IsNotNull(hatRoot);
                Assert.IsFalse(hatRoot!.gameObject.activeSelf);

                // The conductor's `hat.Enabled = true`. The test double is a
                // plain object, so the member write that carries the change to
                // the renderer's per-object subscription is issued separately.
                hat.Enabled = true;
                NotifyObjectVisibilityChanged(obj);

                // Read back through the transform cached before the write: a
                // re-render would have destroyed it, so this also proves the
                // toggle reuses the GameObject that was already built.
                Assert.IsTrue(
                    hatRoot.gameObject.activeSelf,
                    "a runtime Enabled write must reveal the object without a re-render");

                hat.Enabled = false;
                NotifyObjectVisibilityChanged(obj);

                Assert.IsFalse(hatRoot.gameObject.activeSelf);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(hatSprite);
            }
        }

        /// <summary>
        /// The hot path: a clip animating a placement writes a leaf on the
        /// placement itself every frame, and none of those writes can carry an
        /// <c>Enabled</c>. Reconciling visibility on them would put the whole
        /// rendered subtree on the per-frame budget.
        /// </summary>
        [Test]
        public void Render_UnrelatedMemberWriteLeavesTheVisibilityIndexAlone()
        {
            ProjectData data = BuildPlacementAnimationProjectData();
            var client = NeoTestSaveStack.ClientFromSchema(data);
            NeoObjectProjection placed = SpawnAnimationTestObject(client);
            var obj = (TestComposedObject)placed.Info;
            var hatSprite = CreateTestSprite("hat");
            var hat = new TestSpriteChild
            {
                Name = "Hat",
                Sprite = hatSprite,
                Enabled = false,
            };
            obj.Children = new INeoWorldObjectValue[] { hat };
            var go = new GameObject("NeoTileGridRenderer visibility gate test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var hatRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1")
                    ?.Find("Hat");
                Assert.IsNotNull(hatRoot);
                Assert.IsFalse(hatRoot!.gameObject.activeSelf);

                // Linking a key the placement does not carry yet rewrites the
                // record itself, which the renderer honours conservatively. The
                // write under test is the second one: a pure leaf write, the
                // shape every subsequent clip frame takes.
                NotifyObjectPositionChanged(obj);

                hat.Enabled = true;
                NotifyObjectPositionChanged(obj);

                Assert.IsFalse(
                    hatRoot.gameObject.activeSelf,
                    "a Position write must not walk the visibility index");

                // The subscription is live and the index is reachable, so the
                // assertion above is a real gate rather than a dead one.
                NotifyObjectVisibilityChanged(obj);

                Assert.IsTrue(
                    hatRoot.gameObject.activeSelf,
                    "an Enabled write must still reconcile visibility");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(hatSprite);
            }
        }

        /// <summary>
        /// Every object in a placed hierarchy gets its own behaviour and
        /// hooks, sprite nodes and leaves included: parents spawn first and
        /// despawn last, a placed move updates every behaviour's cell, and a
        /// respawn despawns each object exactly once (P111 §5).
        /// </summary>
        [UnityTest]
        public IEnumerator Render_RunsSpawnHooksOnEveryObjectInTheHierarchyParentFirst()
        {
            yield return new EnterPlayMode();
            using var client = NeoTestSaveStack.ClientFromSchema(BuildShopSpriteProjectData());
            var sprite = CreateTestSprite("part");
            var hierarchy = new HookedSpriteHierarchy(client, sprite);
            var calls = hierarchy.Calls;
            var behaviours = hierarchy.Behaviours;
            var go = new GameObject("Hierarchy spawn hooks");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                hierarchy.Render(renderer);

                CollectionAssert.AreEqual(new[] { "spawned shop-1", "spawned shop-arm", "spawned shop-sword" }, calls);
                Assert.IsTrue(renderer.TryGetObjectRoot("shop-1", out var root));
                Assert.IsTrue(behaviours["shop-1"].IsRoot);
                Assert.AreSame(root, behaviours["shop-1"].gameObject);
                foreach (string id in new[] { "shop-arm", "shop-sword" })
                {
                    Assert.IsFalse(behaviours[id].IsRoot);
                    Assert.AreEqual(id, behaviours[id].gameObject.name);
                    Assert.AreEqual(behaviours["shop-1"].InstanceId, behaviours[id].InstanceId);
                }
                Assert.IsNull(behaviours["shop-arm"].GetComponent<SpriteRenderer>(), "a sprite node keeps its art on a child");
                Assert.AreSame(sprite, behaviours["shop-sword"].GetComponent<SpriteRenderer>().sprite, "a leaf sprite draws on its own GameObject");
                Assert.AreSame(behaviours["shop-arm"],
                    behaviours["shop-sword"].transform.parent.GetComponentInParent<NeoObjectBehaviour>(),
                    "a child finds its parent object's behaviour");

                calls.Clear();
                NeoAnimationCompiler.WriteMember(client, WritableObject(client, "shop-1"), "Position",
                    NeoAnimationCompiler.Payload(new Vector3MemberValue { value = new NeoVector3Value { x = 12, y = 20 } }));

                CollectionAssert.IsEmpty(calls, "a placed move keeps the hierarchy");
                foreach (var behaviour in behaviours.Values)
                    Assert.AreEqual(new Vector2Int(12, 20), behaviour.Cell);

                // Dropping the sword turns the arm into a leaf: a new shape.
                hierarchy.Arm.Children = Array.Empty<INeoWorldObjectValue>();
                hierarchy.Primitive.NotifyChanged(new NeoTileGridChangedArgs("town-grid", objectLayers: new[]
                {
                    new NeoObjectLayerChangedArgs(hierarchy.Layer.LayerId, Array.Empty<NeoObjectInstanceId>(),
                        new NeoObjectInstanceId[] { "shop-1" }, Array.Empty<Vector2Int>(),
                        NeoTileGridChangeSourceKind.Direct, null),
                }));

                CollectionAssert.AreEqual(new[]
                {
                    "despawned shop-sword", "despawned shop-arm", "despawned shop-1",
                    "spawned shop-1", "spawned shop-arm",
                }, calls);

                calls.Clear();
                renderer.Clear();

                CollectionAssert.AreEqual(new[] { "despawned shop-arm", "despawned shop-1" }, calls);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(sprite);
            }
            yield return new ExitPlayMode();
        }

        [Test]
        public void Render_GivesEveryObjectABehaviourButRunsNoHooksInEditMode()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildShopSpriteProjectData());
            var sprite = CreateTestSprite("part");
            var hierarchy = new HookedSpriteHierarchy(client, sprite);
            var go = new GameObject("Edit-mode hierarchy hooks");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                hierarchy.Render(renderer);
                Assert.IsTrue(renderer.TryGetObjectRoot("shop-1", out var root));
                Assert.AreEqual(3, root.GetComponentsInChildren<NeoObjectBehaviour>(true).Length);
                renderer.Clear();

                CollectionAssert.IsEmpty(hierarchy.Calls);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(sprite);
            }
        }

        /// <summary>
        /// shop-1 composes shop-arm, a sprite node, whose child shop-sword is
        /// a leaf sprite. Every object records its hooks.
        /// </summary>
        private sealed class HookedSpriteHierarchy
        {
            public readonly List<string> Calls = new();
            public readonly Dictionary<string, NeoObjectBehaviour> Behaviours = new();
            public readonly NeoReadOnlyTileGridPrimitive Primitive;
            public readonly IReadOnlyNeoObjectLayerRuntime Layer;
            private readonly Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> factories = BuildClassBackedReadOnlyFactories();
            private readonly Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories = BuildClassBackedWritableFactories();
            private readonly Sprite sprite;

            public HookedSpriteHierarchy(NeoClient client, Sprite sprite)
            {
                this.sprite = sprite;
                factories[ObjectClassId] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(c, n, () => Create(c, n, true));
                writableFactories[ObjectClassId] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(c, n, () => Create(c, n, false));
                factories[SpriteObjectClassId] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(c, n, () => Create(c, n, true));
                Primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, writableFactories);
                Layer = Primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            }

            public TestSpriteObject Arm => (TestSpriteObject)Resolve(Primitive.Client, "shop-arm");

            public void Render(NeoTileGridRenderer renderer) => renderer.Render(
                new TestTileGridContent(Primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(), new[] { Layer }));

            private INeoWorldObjectValue Resolve(NeoClient client, string id) =>
                (INeoWorldObjectValue)NeoGeneratedTypesSupport.ResolveClassValue(client, id, factories, writableFactories)!;

            private NeoGeneratedClassValue Create(NeoClient client, NeoMemberClass node, bool isReadOnly)
            {
                string id = node.value!.id;
                void Spawned(NeoObjectBehaviour behaviour)
                {
                    Calls.Add("spawned " + id);
                    Behaviours[id] = behaviour;
                }
                void Despawned(NeoObjectBehaviour behaviour) => Calls.Add("despawned " + id);
                if (id == "shop-1")
                {
                    return new TestComposedObject(client, node, isReadOnly)
                    {
                        Name = id,
                        Children = new[] { Resolve(client, "shop-arm") },
                        Spawned = Spawned,
                        Despawned = Despawned,
                    };
                }
                return new TestSpriteObject(client, node, SpriteObjectClassId)
                {
                    Name = id,
                    Sprite = sprite,
                    Children = id == "shop-arm" ? new[] { Resolve(client, "shop-sword") } : Array.Empty<INeoWorldObjectValue>(),
                    Spawned = Spawned,
                    Despawned = Despawned,
                };
            }
        }

        [UnityTest]
        public IEnumerator Render_FlattensCarriedLinksIntoTheTilemapAndAnswersTryGetGameObject()
        {
            // Spawn hooks only run in play mode.
            yield return new EnterPlayMode();
            using var client = NeoTestSaveStack.ClientFromSchema(BuildNestedCarriedLinkProjectData());
            var tileSprite = CreateTestSprite("carried-tile");
            var partSprite = CreateTestSprite("part");
            var factories = BuildClassBackedReadOnlyFactories(tileSprite);
            var writableFactories = BuildClassBackedWritableFactories();
            T Resolve<T>(string id) where T : class =>
                (T)(object)NeoGeneratedTypesSupport.ResolveClassValue(client, id, factories, writableFactories)!;
            bool partReadyAtSpawn = false;
            bool partReadyAtDespawn = false, carriedLinkReadyAtDespawn = false, gridLinkReadyAtDespawn = false;
            GameObject? spawnedPart = null;
            // Resolving any row of shop-1's graph wraps shop-1 first, so the
            // composition is wired in the factory rather than after the fact.
            TestComposedObject Composed(NeoClient c, NeoMemberClass n, bool isReadOnly) => n.value?.id switch
            {
                "shop-1" => new TestComposedObject(c, n, isReadOnly)
                {
                    Children = new INeoWorldObjectValue[]
                    {
                        Resolve<TestTileLayerLink>("shop-floor-link"),
                        Resolve<TestComposedObject>("shop-part"),
                    },
                    Spawned = _ => partReadyAtSpawn = Resolve<TestComposedObject>("shop-part").TryGetGameObject(out spawnedPart),
                    Despawned = behaviour =>
                    {
                        partReadyAtDespawn = Resolve<TestComposedObject>("shop-part").TryGetGameObject(out _);
                        carriedLinkReadyAtDespawn = Resolve<TestTileLayerLink>("part-link").TryGetGameObject(out _);
                        gridLinkReadyAtDespawn = Resolve<TestObjectLayerLink>("objects-link").TryGetGameObject(out _);
                    },
                },
                "shop-part" => new TestComposedObject(c, n, isReadOnly)
                {
                    Name = "Part",
                    Children = new INeoWorldObjectValue[]
                    {
                        new TestSpriteChild { Name = "Art", Sprite = partSprite },
                        Resolve<TestTileLayerLink>("part-link"),
                    },
                },
                _ => new TestComposedObject(c, n, isReadOnly),
            };
            factories[ObjectClassId] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(c, n, () => Composed(c, n, true));
            writableFactories[ObjectClassId] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(c, n, () => Composed(c, n, false));
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, writableFactories);
            var go = new GameObject("Carried link flattening");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                void Render() => renderer.Render(new TestTileGridContent(primitive,
                    new[] { primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(BackgroundLayerClassId, new[] { TileClassId }) },
                    new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
                Render();

                var tilemap = go.GetComponentInChildren<Tilemap>();
                Assert.AreSame(tileSprite, tilemap.GetSprite(new Vector3Int(9, 22, 0)), "a direct child link");
                Assert.AreSame(tileSprite, tilemap.GetSprite(new Vector3Int(14, 21, 0)), "a nested link at shop + part + link + cell");
                Assert.IsTrue(renderer.TryGetObjectRoot("shop-1", out var root));
                CollectionAssert.AreEqual(
                    new[] { partSprite },
                    root.GetComponentsInChildren<SpriteRenderer>().Select(drawn => drawn.sprite).ToArray(),
                    "no link draws under the object");

                INeoWorldObjectValue part = Resolve<TestComposedObject>("shop-part");
                INeoWorldObjectValue partLink = Resolve<TestTileLayerLink>("part-link");
                INeoWorldObjectValue floorLink = Resolve<TestTileLayerLink>("shop-floor-link");
                INeoWorldObjectValue objectsLink = Resolve<TestObjectLayerLink>("objects-link");
                Assert.IsTrue(partReadyAtSpawn, "a spawn hook can already read its parts");
                Assert.IsTrue(part.TryGetGameObject(out var partGo));
                Assert.AreSame(spawnedPart, partGo);
                Assert.AreEqual("Part", partGo!.name);
                Assert.AreSame(root.transform, partGo.transform.parent);
                Assert.IsTrue(Resolve<TestComposedObject>("shop-1").TryGetGameObject(out var shopGo));
                Assert.AreSame(root, shopGo);
                Assert.IsTrue(partLink.TryGetGameObject(out var partLinkGo));
                Assert.AreSame(tilemap.gameObject, partLinkGo);
                Assert.IsTrue(floorLink.TryGetGameObject(out var floorLinkGo));
                Assert.AreSame(tilemap.gameObject, floorLinkGo);
                Assert.IsTrue(objectsLink.TryGetGameObject(out var layerRoot));
                Assert.AreSame(root.transform.parent.gameObject, layerRoot);
                Assert.IsTrue(Resolve<TestTileLayerLink>("background-link").TryGetGameObject(out var gridLinkGo));
                Assert.AreSame(tilemap.gameObject, gridLinkGo, "a grid link answers with its layer's Tilemap");

                renderer.Clear();

                Assert.IsTrue(partReadyAtDespawn, "clearing runs despawn hooks while parts still answer");
                Assert.IsTrue(carriedLinkReadyAtDespawn, "clearing runs despawn hooks while carried links still answer");
                Assert.IsTrue(gridLinkReadyAtDespawn, "clearing runs despawn hooks while grid links still answer");
                Assert.IsFalse(part.TryGetGameObject(out var clearedPart));
                Assert.IsNull(clearedPart);
                Assert.IsFalse(partLink.TryGetGameObject(out _));
                Assert.IsFalse(objectsLink.TryGetGameObject(out _));

                partReadyAtDespawn = gridLinkReadyAtDespawn = false;
                Render();
                Assert.IsTrue(part.TryGetGameObject(out _));
                client.SetWritableValue(NeoValueOwnership.Save, new ObjectMemberValue
                {
                    id = "shop-1",
                    classId = ObjectClassId,
                    containerId = "objects-link-objects",
                    mark = NeoValueMarks.Removed,
                });
                Assert.IsFalse(renderer.TryGetObjectRoot("shop-1", out _));
                Assert.IsTrue(partReadyAtDespawn, "removal runs despawn hooks while parts still answer");
                Assert.IsTrue(gridLinkReadyAtDespawn, "removal runs despawn hooks while grid links still answer");
                Assert.IsFalse(part.TryGetGameObject(out _));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(tileSprite);
                DestroyTestSprite(partSprite);
            }
            yield return new ExitPlayMode();
        }

        [Test]
        public void Render_LinkOnlyChildrenKeepTheObjectSpriteAndTheirPartsGameObject()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildNestedCarriedLinkProjectData());
            var shopSprite = CreateTestSprite("shop");
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            T Resolve<T>(string id) where T : class =>
                (T)(object)NeoGeneratedTypesSupport.ResolveClassValue(client, id, factories, writableFactories)!;
            // The part's only child is a link, so nothing draws under it.
            NeoGeneratedClassValue Composed(NeoClient c, NeoMemberClass n, bool isReadOnly) => n.value?.id switch
            {
                "shop-1" => new TestComposedSpriteObject(c, n)
                {
                    Sprite = shopSprite,
                    Children = new INeoWorldObjectValue[]
                    {
                        Resolve<TestTileLayerLink>("shop-floor-link"),
                        Resolve<TestComposedObject>("shop-part"),
                    },
                },
                "shop-part" => new TestComposedObject(c, n, isReadOnly)
                {
                    Name = "Part",
                    Children = new INeoWorldObjectValue[] { Resolve<TestTileLayerLink>("part-link") },
                },
                _ => new TestComposedObject(c, n, isReadOnly),
            };
            factories[ObjectClassId] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(c, n, () => Composed(c, n, true));
            writableFactories[ObjectClassId] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(c, n, () => Composed(c, n, false));
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, writableFactories);
            var go = new GameObject("Link-only children");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(new TestTileGridContent(primitive, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                    new[] { primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));

                Assert.IsTrue(renderer.TryGetObjectRoot("shop-1", out var root));
                CollectionAssert.AreEqual(
                    new[] { shopSprite },
                    root.GetComponentsInChildren<SpriteRenderer>().Select(drawn => drawn.sprite).ToArray(),
                    "links draw nothing under the object, so its own sprite draws");
                Assert.IsTrue(Resolve<TestComposedObject>("shop-part").TryGetGameObject(out var partGo),
                    "a part that draws nothing is still a rendered world object");
                Assert.AreEqual("Part", partGo!.name);
                Assert.AreEqual(0, partGo.transform.childCount);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(shopSprite);
            }
        }

        [Test]
        public void Render_DisabledChildStillCountsSoItsParentCompositionRootSurvives()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            var hatSprite = CreateTestSprite("hat");
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestComposedChild
                {
                    Name = "Head",
                    Children = new INeoWorldObjectValue[]
                    {
                        new TestSpriteChild
                        {
                            Name = "Hat",
                            Sprite = hatSprite,
                            Enabled = false,
                        },
                    },
                },
            };
            var go = new GameObject("NeoTileGridRenderer disabled-only child test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var headRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1")
                    ?.Find("Head");
                Assert.IsNotNull(
                    headRoot,
                    "a disabled child must still count as rendered, or its parent "
                        + "composition root is destroyed as empty");
                Assert.IsTrue(headRoot!.gameObject.activeSelf);
                var hat = headRoot.Find("Hat");
                Assert.IsNotNull(hat);
                Assert.IsFalse(hat!.gameObject.activeSelf);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(hatSprite);
            }
        }

        [Test]
        public void Render_PlacedSpriteWithChildrenDrawsItsArtAndItsChildren()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var factories =
                new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
                {
                    [ObjectClassId] = (resolvedClient, node) =>
                        new TestComposedSpriteObject(resolvedClient, node),
                };
            var obj = (TestComposedSpriteObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var rootSprite = CreateTestSprite("root-sprite");
            var hatSprite = CreateTestSprite("hat");
            obj.Name = "Placed Body";
            obj.Sprite = rootSprite;
            obj.Children = new INeoWorldObjectValue[]
            {
                new TestSpriteChild
                {
                    Name = "Hat",
                    Sprite = hatSprite,
                    Enabled = false,
                },
            };
            var go = new GameObject("NeoTileGridRenderer placed sprite with children test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var objectRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1");
                Assert.IsNotNull(objectRoot);
                Assert.AreSame(rootSprite, objectRoot!.Find("Placed Body").GetComponent<SpriteRenderer>().sprite);
                var hat = objectRoot.Find("Hat");
                Assert.AreSame(hatSprite, hat.GetComponent<SpriteRenderer>().sprite);
                Assert.IsFalse(hat.gameObject.activeSelf);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(rootSprite);
                DestroyTestSprite(hatSprite);
            }
        }

        /// <summary>
        /// The other half of the empty-part edge, and the sharper one: a part
        /// that renders nothing at all is destroyed and does not count, so an
        /// object whose only child is such a part falls back to drawing its own
        /// root sprite — as if it had no composition. Pinned because the
        /// consequence lands on the parent, not on the empty part.
        /// </summary>
        [Test]
        public void Render_ObjectWhoseOnlyChildRendersNothingFallsBackToItsRootSprite()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var factories =
                new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
                {
                    [ObjectClassId] = (resolvedClient, node) =>
                        new TestComposedSpriteObject(resolvedClient, node),
                };
            var obj = (TestComposedSpriteObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            var rootSprite = CreateTestSprite("root-sprite");
            obj.Name = "Placed Body";
            obj.Sprite = rootSprite;
            obj.Children = new INeoWorldObjectValue[]
            {
                // Enabled, but empty: nothing under it renders, so its
                // composition root stays empty and contributes no count.
                new TestComposedChild { Name = "Head" },
            };
            var go = new GameObject("NeoTileGridRenderer empty part fallback test");

            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(
                    NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });

                var objectRoot = go.transform
                    .Find("Object Layer - Objects")
                    ?.Find("Object - object-1");
                Assert.IsNotNull(objectRoot);
                Assert.AreEqual(
                    0,
                    objectRoot!.Find("Head").childCount,
                    "a part that renders nothing is kept, empty");
                var placedBody = objectRoot.Find("Placed Body");
                Assert.IsNotNull(
                    placedBody,
                    "with no rendered children left, the parent draws its own "
                        + "root sprite — the flip an empty part causes");
                Assert.AreSame(
                    rootSprite,
                    placedBody!.GetComponent<SpriteRenderer>().sprite);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(rootSprite);
            }
        }

        /// <summary>
        /// Issues a real <c>Enabled</c> write on a placed object so the
        /// renderer's per-object subscription fires with a member the renderer
        /// treats as visibility-bearing. Generated values raise this themselves
        /// on an <c>Enabled</c> write anywhere in the placement's subtree; the
        /// renderer test doubles hold <c>Enabled</c> as a plain property, so a
        /// test sets the property and drives the notification explicitly.
        /// </summary>
        private static void NotifyObjectVisibilityChanged(TestComposedObject target)
        {
            var node = NeoGeneratedTypesSupport.AsWritable(target.BackingNode).Get<NeoMemberBoolWritable>("Enabled");
            // This test double explicitly drives a notification after changing
            // a detached child; ordinary generated setters suppress equal writes.
            node.Set(target.Enabled);
        }

        /// <summary>
        /// Issues a member write the renderer must NOT treat as
        /// visibility-bearing — the shape every frame of a clip animating the
        /// placement itself takes.
        /// </summary>
        private static void NotifyObjectPositionChanged(TestComposedObject target)
        {
            NeoGeneratedTypesSupport.SetValue(
                NeoGeneratedTypesSupport.AsWritable(target.BackingNode),
                "Position",
                NeoValueWritePayload.FromValue(Vector3.zero));
        }

        [Test]
        public void AuthoredObjectLayerReadsSortingOrderFromItsAuthoredMember()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[ObjectsLayerClassId].schema["SortingOrder"] =
                "objects-layer-sorting-order-member";
            data.members["objects-layer-sorting-order-member"] = SortingOrderMember(
                "objects-layer-sorting-order-member",
                42);
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var layer = primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(
                ObjectsLayerClassId,
                new[] { ObjectClassId });

            Assert.AreEqual(42, layer.SortingOrder);
        }

        [Test]
        public void AuthoredTileLayerReadsSortingOrderFromItsAuthoredMember()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.classes[BackgroundLayerClassId].schema["SortingOrder"] =
                "background-layer-sorting-order-member";
            data.members["background-layer-sorting-order-member"] = SortingOrderMember(
                "background-layer-sorting-order-member",
                7);
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories());

            var layer = primitive.BindReadOnlyTileLayer<TestAuthoredTileLayer>(
                BackgroundLayerClassId,
                new[] { TileClassId });

            Assert.AreEqual(7, layer.SortingOrder);
        }

        [Test]
        public void RendererReadsWorldObjectMembersThroughContractsNotReflection()
        {
            var rendererSourcePath = RendererSourcePath();
            Assert.IsTrue(
                File.Exists(rendererSourcePath),
                $"Renderer source not found at '{rendererSourcePath}'.");

            var source = File.ReadAllText(rendererSourcePath);
            Assert.IsFalse(
                source.Contains("GetProperty"),
                "NeoTileGridRenderer must read world object members through the "
                    + "generated runtime contracts, not property reflection.");
            Assert.IsFalse(
                source.Contains("using System.Reflection;"),
                "NeoTileGridRenderer must not import System.Reflection.");
        }

        /// <summary>
        /// The spawn hook must observe an active, fully-built root, so the
        /// placed root's visibility is applied only after
        /// <c>NeoObjectBehaviour.Initialize</c>. EditMode cannot observe this
        /// behaviourally — <c>INeoObjectSpawnHooks</c> is gated on
        /// <c>Application.isPlaying</c> — so the ordering is pinned in source,
        /// the same guard style as the reflection check above.
        /// </summary>
        [Test]
        public void RendererAppliesPlacedRootVisibilityOnlyAfterTheSpawnHookRan()
        {
            var rendererSourcePath = RendererSourcePath();
            Assert.IsTrue(
                File.Exists(rendererSourcePath),
                $"Renderer source not found at '{rendererSourcePath}'.");

            var source = File.ReadAllText(rendererSourcePath);
            var initializeIndex = source.IndexOf(
                "AttachObjectBehaviours(go, layer, instance)",
                StringComparison.Ordinal);
            var syncIndex = source.IndexOf(
                "SyncObjectVisibility(instance.InstanceId)",
                StringComparison.Ordinal);
            Assert.Greater(
                initializeIndex,
                -1,
                "SpawnObject must still initialize the NeoObjectBehaviours.");
            Assert.Greater(
                syncIndex,
                initializeIndex,
                "SpawnObject must apply the placed root's Enabled state after "
                    + "NeoObjectBehaviour.Initialize, so the spawn hook still sees "
                    + "an active, fully-built root.");
        }

        /// <summary>
        /// The same contract, extended to composition children: a hook calling
        /// <c>GetComponentsInChildren</c> must not silently miss a disabled
        /// layer, so no render path may deactivate anything while it builds.
        /// <c>SyncObjectVisibility</c> — which the test above pins to after
        /// <c>Initialize</c> — is therefore the renderer's single visibility
        /// write. Pinned in source for the same reason as the test above:
        /// <c>INeoObjectSpawnHooks</c> never fires in EditMode.
        /// </summary>
        [Test]
        public void RendererDeactivatesObjectsOnlyFromSyncObjectVisibility()
        {
            var rendererSourcePath = RendererSourcePath();
            Assert.IsTrue(
                File.Exists(rendererSourcePath),
                $"Renderer source not found at '{rendererSourcePath}'.");

            var source = File.ReadAllText(rendererSourcePath);
            var syncStart = source.IndexOf(
                "private void SyncObjectVisibility(",
                StringComparison.Ordinal);
            Assert.Greater(syncStart, -1, "SyncObjectVisibility must still exist.");
            var syncEnd = source.IndexOf(
                "\n        private ",
                syncStart + 1,
                StringComparison.Ordinal);
            Assert.Greater(
                syncEnd,
                syncStart,
                "SyncObjectVisibility must be followed by another member.");

            var occurrences = 0;
            for (var index = source.IndexOf(".SetActive(", StringComparison.Ordinal);
                index >= 0;
                index = source.IndexOf(".SetActive(", index + 1, StringComparison.Ordinal))
            {
                occurrences++;
                Assert.IsTrue(
                    index > syncStart && index < syncEnd,
                    "Every SetActive in NeoTileGridRenderer must live in "
                        + "SyncObjectVisibility. Deactivating a child while the "
                        + "composition is still building hides it from a spawn "
                        + "hook's GetComponentsInChildren.");
            }
            Assert.AreEqual(
                1,
                occurrences,
                "SyncObjectVisibility is the renderer's single visibility write.");
        }

        private static string RendererSourcePath(
            [CallerFilePath] string testSourcePath = "")
        {
            var testsDirectory = Path.GetDirectoryName(testSourcePath)!;
            return Path.Combine(
                Path.GetDirectoryName(testsDirectory)!,
                "Runtime",
                "NeoTileGridRenderer.cs");
        }

        private static IntMember SortingOrderMember(string memberId, int value)
        {
            return new IntMember
            {
                id = memberId,
                projectId = "project-a",
                name = "SortingOrder",
                kind = MemberKind.Int,
                defaultValue = new NumberMemberValueBase { value = value },
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static TestComposedObject ResolveComposedTestObject(NeoClient client)
        {
            var factories =
                new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
                {
                    [ObjectClassId] = (resolvedClient, node) =>
                        new TestComposedObject(resolvedClient, node),
                };
            return (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                "shop-object",
                factories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
        }

        private static TestObjectLayerRuntime ObjectLayerWithSingleInstance(
            NeoGeneratedClassValue obj,
            string? sortingLayerName,
            int? sortingOrder)
        {
            return new TestObjectLayerRuntime(
                "object-layer",
                "Objects",
                ObjectClassId,
                sortingLayerName,
                sortingOrder,
                new[]
                {
                    new NeoObjectProjection(
                        "object-1",
                        "object-layer",
                        new Vector2Int(0, 0),
                        new[] { new Vector2Int(0, 0) },
                        obj,
                        1),
                });
        }

        [Test]
        public void TryResolveObjectColliderSpec_ReadsAuthoredColliderMembers()
        {
            var source = new TestColliderSource
            {
                Collider = new TestObjectCollider
                {
                    Size = new NeoReadOnlyVector2(2.5f, 3.5f),
                    Offset = new NeoReadOnlyVector2(0.25f, -0.5f),
                    IsTrigger = true,
                },
            };

            Assert.IsTrue(NeoTileGridRenderer.TryResolveObjectColliderSpec(source, out var spec));
            Assert.AreEqual(2.5f, spec.Size.x);
            Assert.AreEqual(3.5f, spec.Size.y);
            Assert.AreEqual(0.25f, spec.Offset.x);
            Assert.AreEqual(-0.5f, spec.Offset.y);
            Assert.IsTrue(spec.IsTrigger);
        }

        [Test]
        public void TryResolveObjectColliderSpec_DefaultsUnsetOffsetAndTrigger()
        {
            var source = new TestColliderSource
            {
                Collider = new TestObjectCollider
                {
                    Size = new NeoReadOnlyVector2(4f, 5.25f),
                },
            };

            Assert.IsTrue(NeoTileGridRenderer.TryResolveObjectColliderSpec(source, out var spec));
            Assert.AreEqual(4f, spec.Size.x);
            Assert.AreEqual(5.25f, spec.Size.y);
            Assert.AreEqual(Vector2.zero, spec.Offset);
            Assert.IsFalse(spec.IsTrigger);
        }

        [Test]
        public void TryResolveObjectColliderSpec_RejectsColliderWithoutSize()
        {
            var source = new TestColliderSource
            {
                Collider = new TestObjectCollider
                {
                    Size = new NeoReadOnlyVector2(0f, 0f),
                    Offset = new NeoReadOnlyVector2(Vector2.one),
                },
            };

            Assert.IsFalse(NeoTileGridRenderer.TryResolveObjectColliderSpec(source, out _));
        }

        [Test]
        public void TryResolveObjectColliderSpec_RejectsObjectWithoutCollider()
        {
            Assert.IsFalse(
                NeoTileGridRenderer.TryResolveObjectColliderSpec(
                    new TestColliderSource(),
                    out _));
        }

        private sealed class TestTile : NeoGeneratedClassValue, INeoSmartTileSource, INeoTileSpriteSource
        {
            public int SpriteCount => 1;
            public Sprite? ResolveTileSprite(int index) => Sprite;


            public TestTile(NeoClient client, NeoMemberClass node, bool isReadOnly = true)
                : base(client, node, TileClassId, isReadOnly)
            {
            }

            public Sprite? Sprite
            {
                get; set;
            }
            public INeoSmartTile? SmartTile
            {
                get; set;
            }
        }

        private sealed class TestSmartTile : INeoSmartTile
        {
            public string DefaultCollider
            {
                get; set;
            } =
                NeoSmartTileOptionIds.ColliderSprite;

            public List<INeoSmartTileRule> Rules { get; } = new();

            IReadOnlyList<INeoSmartTileRule> INeoSmartTile.Rules => Rules;
        }

        private sealed class TestSmartTileRule : INeoSmartTileRule
        {
            public List<INeoSmartTileNeighbor> Neighbors { get; } = new();

            public List<Sprite> Sprites { get; } = new();

            public string Output { get; set; } = NeoSmartTileOptionIds.OutputSingle;

            public string Collider { get; set; } = NeoSmartTileOptionIds.ColliderSprite;

            public string RuleTransform
            {
                get; set;
            } =
                NeoSmartTileOptionIds.TransformFixed;

            public float MinAnimationSpeed { get; set; } = 1f;

            public float MaxAnimationSpeed { get; set; } = 1f;

            public int SortingOrder
            {
                get; set;
            }

            IReadOnlyList<INeoSmartTileNeighbor> INeoSmartTileRule.Neighbors => Neighbors;

            IReadOnlyList<Sprite?> INeoSmartTileRule.Sprites => Sprites;
        }

        private sealed class TestSmartTileNeighbor : INeoSmartTileNeighbor
        {
            public Vector2Int Cell
            {
                get; set;
            }

            public string Condition { get; set; } = NeoSmartTileOptionIds.ConditionThis;

            public string? TileClassId
            {
                get; set;
            }
        }

        private sealed class MutableTestTileLayerRuntime : ReadOnlyNeoTileLayerRuntime
        {
            private readonly Dictionary<Vector2Int, NeoTileProjection> tilesByCell =
                new();

            public MutableTestTileLayerRuntime(
                string layerId,
                string displayName,
                string expectedClassId)
                : base(layerId, displayName, expectedClassId, null, null)
            {
            }

            public void SetTile(NeoTileProjection tile)
            {
                tilesByCell[tile.Cell] = tile;
            }

            internal override IReadOnlyList<NeoTileProjection> GetTileProjections() =>
                new List<NeoTileProjection>(tilesByCell.Values);

            internal override NeoTileProjection? GetTileProjection(Vector2Int cell) =>
                tilesByCell.TryGetValue(cell, out var tile) ? tile : null;
        }

        /// <summary>
        /// Stands in for a generated <c>NeoTileLayerLink</c>: a layer group
        /// base is an object base, so it is a world object value as well as a
        /// tile layer link.
        /// </summary>
        private sealed class TestTileLayerLink
            : NeoGeneratedWorldObjectValue,
              INeoTileLayerLinkValue,
              INeoWorldObjectValue
        {
            private NeoList<string>? tiles;

            public TestTileLayerLink(
                NeoClient client,
                NeoMemberClass node,
                bool isReadOnly = true)
                : base(client, node, TileLayerLinkClassId, isReadOnly)
            {
            }

            public string Name { get; set; } = "";
            public NeoReadOnlyVector3 Position { get; set; } = new(Vector3.zero);
            public NeoReadOnlyVector3 Size { get; set; } = new(Vector3.one);

            public bool Enabled { get; set; } = true;

            public NeoList<string> Tiles =>
                tiles ??= new NeoList<string>(
                    client,
                    writableNode.Get<NeoMemberListWritable>("Tiles"),
                    () => writableNode.GetOrCreateCollection<NeoMemberListWritable>("Tiles"),
                    (_, __) => "",
                    item => NeoGeneratedTypesSupport.Value(item),
                    () => ThrowIfReadOnly("TestTileLayerLink.Tiles"),
                    () => IsReadOnly);

            public NeoPlacementOutcome TrySet(Vector2Int cell, NeoGeneratedClassValue tile) =>
                TryPlaceLayerEntry(cell, tile, true);

            public void ClearTiles()
            {
                Tiles.Clear();
            }
        }

        // Generated object layer links inherit NeoObjectBase, so they are world objects.
        private sealed class TestObjectLayerLink
            : NeoGeneratedWorldObjectValue,
              INeoObjectLayerLinkValue,
              INeoWorldObjectValue
        {
            public TestObjectLayerLink(NeoClient client, NeoMemberClass node, bool isReadOnly = true)
                : base(client, node, ObjectLayerLinkClassId, isReadOnly)
            {
            }

            public NeoPlacementOutcome TrySpawn(Vector2Int cell, NeoGeneratedClassValue value) =>
                TryPlaceLayerEntry(cell, value, false);

            public string Name => "";
            public bool WorldFieldsFromNode
            {
                get; set;
            }
            public NeoReadOnlyVector3 Position => WorldFieldsFromNode ? new(BackingNode.Get<NeoMemberVector3>("Position")) : new(Vector3.zero);
            public bool RotationFromNode
            {
                get; set;
            }
            public NeoReadOnlyVector3 Rotation => RotationFromNode ? new(BackingNode.Get<NeoMemberVector3>("Rotation")) : NeoReadOnlyVector3.Zero;
            public NeoReadOnlyVector3 Size => new(Vector3.one);
            public bool Enabled => !WorldFieldsFromNode || BackingNode.Get<NeoMemberBool>("Enabled").value?.value != false;
        }

        private sealed class TestAuthoredTileLayer : NeoGeneratedTileLayerValue
        {
            public TestAuthoredTileLayer(
                NeoClient client,
                NeoMemberClass node,
                bool isReadOnly = true)
                : base(client, node, BackgroundLayerClassId, isReadOnly, node.ownership)
            {
            }

            public string? Name => node.Get<NeoMemberString>("Name").Text;

            public string? Description =>
                node.Get<NeoMemberString>("Description").Text;

            public void SetDescription(string value) =>
                writableNode.Get<NeoMemberStringWritable>("Description").Set(value);

            public NeoPlacementOutcome Place<TAsset>(Vector2Int cell)
                where TAsset : class => TrySetClass<TAsset>(cell);
            public NeoPlacementOutcome SetConstructed(Vector2Int cell, NeoGeneratedClassValue tile) => TrySetConstructedTile(cell, tile);
        }

        private sealed class TestPaddedTileLayer : NeoGeneratedTileLayerValue, INeoTileLayerRenderTargetProvider
        {
            private readonly float padding;

            public TestPaddedTileLayer(NeoClient client, NeoMemberClass node, float padding)
                : base(client, node, BackgroundLayerClassId, true, node.ownership) => this.padding = padding;

            public NeoTileLayerRenderTarget CreateRenderTarget(NeoTileLayerCreateContext context)
            {
                var root = new GameObject("Padded tile layer");
                root.transform.SetParent(context.Parent, false);
                var map = root.AddComponent<Tilemap>();
                var renderer = root.AddComponent<TilemapRenderer>();
                renderer.detectChunkCullingBounds = TilemapRenderer.DetectChunkCullingBounds.Manual;
                renderer.chunkCullingBounds = new Vector3(padding, padding, 0);
                return new NeoTileLayerRenderTarget(root, map);
            }

            public void OnRenderTargetCreated(NeoTileLayerRenderTargetContext context)
            {
            }
            public void OnInitiallyRendered(NeoTileLayerRenderTargetContext context)
            {
            }
            public void OnRenderTargetChanged(NeoTileLayerRenderTargetChangedContext context)
            {
            }
            public void OnRenderTargetDestroying(NeoTileLayerRenderTargetDestroyContext context)
            {
            }
            public void OnRenderTargetDestroyed(NeoTileLayerRenderTargetDestroyedContext context)
            {
            }
        }

        private sealed class TestAuthoredObjectLayer : NeoGeneratedObjectLayerValue
        {
            public TestAuthoredObjectLayer(
                NeoClient client,
                NeoMemberClass node,
                bool isReadOnly = true)
                : base(client, node, ObjectsLayerClassId, isReadOnly)
            {
            }

            public NeoPlacementOutcome SpawnConstructed(Vector2Int cell)
            {
                var constructed = NeoGeneratedTypesSupport.CreateWritableClassValue(
                    client, ObjectClassId, Array.Empty<NeoGeneratedConstructorValue>());
                return TrySpawnConstructedObject(cell, new TestComposedObject(client, constructed, false));
            }

            public NeoPlacementOutcome Spawn(Vector2Int cell, NeoGeneratedClassValue value) =>
                TrySpawnConstructedObject(cell, value);

            public NeoPlacementOutcome SpawnClone(Vector2Int cell, INeoValueReference asset)
            {
                string cloneId = client.CloneValueReference(asset.valueId!);
                var clone = (NeoGeneratedClassValue)NeoGeneratedTypesSupport.ResolveClassValue(
                    client, cloneId, BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories())!;
                return TrySpawnConstructedObject(cell, clone);
            }

        }

        private sealed class TestOtherTile : NeoGeneratedClassValue
        {
            public TestOtherTile(NeoClient client, NeoMemberClass node)
                : base(client, node, OtherTileClassId)
            {
            }
        }

        private sealed class RecordingTileSetLifecycle : NeoTileGridLifecycle
        {
            public JObject? ExistingInstance
            {
                get; private set;
            }

            public override void BeforeSetTile(NeoTileSetContext context)
            {
                ExistingInstance = context.ExistingInstance;
            }
        }

        private sealed class TestTileLayerRuntime : ReadOnlyNeoTileLayerRuntime
        {
            private readonly IReadOnlyList<NeoTileProjection> tiles;

            public TestTileLayerRuntime(
                string layerId,
                string displayName,
                string expectedClassId,
                string? sortingLayerName,
                int? sortingOrder,
                IReadOnlyList<NeoTileProjection>? tiles = null)
                : base(
                    layerId,
                    displayName,
                    expectedClassId,
                    sortingLayerName,
                    sortingOrder)
            {
                this.tiles = tiles ?? new List<NeoTileProjection>();
            }

            internal override IReadOnlyList<NeoTileProjection> GetTileProjections() => tiles;
        }

        private sealed class RecordingProviderTileLayerRuntime
            : ReadOnlyNeoTileLayerRuntime, INeoTileLayerRenderTargetProvider
        {
            private IReadOnlyList<NeoTileProjection> tiles;
            private readonly List<string>? phases;

            public RecordingProviderTileLayerRuntime(
                string layerId,
                string displayName,
                string expectedClassId,
                string? sortingLayerName = null,
                int? sortingOrder = null,
                IReadOnlyList<NeoTileProjection>? tiles = null,
                List<string>? phases = null)
                : base(
                    layerId,
                    displayName,
                    expectedClassId,
                    sortingLayerName,
                    sortingOrder)
            {
                this.tiles = tiles ?? Array.Empty<NeoTileProjection>();
                this.phases = phases;
            }

            public Func<NeoTileLayerCreateContext, NeoTileLayerRenderTarget?>?
                TargetFactory
            {
                get; set;
            }

            public Action<NeoTileLayerRenderTargetContext>? CreatedCallback
            {
                get; set;
            }

            public Action<NeoTileLayerRenderTargetContext>?
                InitiallyRenderedCallback
            {
                get; set;
            }

            public Action<NeoTileLayerRenderTargetChangedContext>? ChangedCallback
            {
                get; set;
            }

            public List<NeoTileLayerRenderTarget> CreatedTargets { get; } = new();

            public List<NeoTileLayerRenderTargetChangedContext> ChangedContexts { get; } = new();

            public List<NeoTileLayerRenderTargetDestroyContext> DestroyingContexts { get; } = new();

            public List<NeoTileLayerRenderTargetDestroyedContext> DestroyedContexts { get; } = new();

            internal override IReadOnlyList<NeoTileProjection> GetTileProjections() => tiles;

            internal override NeoTileProjection? GetTileProjection(Vector2Int cell) =>
                tiles.FirstOrDefault(tile => tile.Cell == cell);

            public void SetTiles(IReadOnlyList<NeoTileProjection> nextTiles)
            {
                tiles = nextTiles;
            }

            public NeoTileLayerRenderTarget? CreateRenderTarget(
                NeoTileLayerCreateContext context)
            {
                phases?.Add("create");
                return TargetFactory?.Invoke(context);
            }

            public void OnRenderTargetCreated(NeoTileLayerRenderTargetContext context)
            {
                phases?.Add("provider-created");
                CreatedTargets.Add(context.Target);
                CreatedCallback?.Invoke(context);
            }

            public void OnInitiallyRendered(NeoTileLayerRenderTargetContext context)
            {
                phases?.Add("initially-rendered");
                InitiallyRenderedCallback?.Invoke(context);
            }

            public void OnRenderTargetChanged(NeoTileLayerRenderTargetChangedContext context)
            {
                ChangedContexts.Add(context);
                ChangedCallback?.Invoke(context);
            }

            public void OnRenderTargetDestroying(
                NeoTileLayerRenderTargetDestroyContext context)
            {
                DestroyingContexts.Add(context);
            }

            public void OnRenderTargetDestroyed(
                NeoTileLayerRenderTargetDestroyedContext context)
            {
                DestroyedContexts.Add(context);
            }
        }

        private sealed class TestObjectLayerRuntime : ReadOnlyNeoObjectLayerRuntime
        {
            private readonly IReadOnlyList<NeoObjectProjection> objects;

            public TestObjectLayerRuntime(
                string layerId,
                string displayName,
                string expectedClassId,
                string? sortingLayerName,
                int? sortingOrder,
                IReadOnlyList<NeoObjectProjection>? objects = null)
                : base(
                    layerId,
                    displayName,
                    expectedClassId,
                    sortingLayerName,
                    sortingOrder)
            {
                this.objects = objects ?? new List<NeoObjectProjection>();
            }

            internal override IReadOnlyList<NeoObjectProjection> GetObjectProjections() =>
                objects;

            internal override NeoObjectProjection? GetObjectProjection(NeoObjectInstanceId id) =>
                objects.FirstOrDefault(obj => obj.InstanceId == id);
        }

        private class TestGeneratedTileLayerRuntime
            : ReadOnlyNeoGeneratedTileLayer<TestTile>
        {
            public TestGeneratedTileLayerRuntime(NeoReadOnlyTileGridPrimitive primitive)
                : base(
                    primitive,
                    BackgroundLayerClassId,
                    "Background",
                    TileClassId,
                    null,
                    null)
            {
            }
        }

        private sealed class ThrowingAfterInitialTileLayerRuntime
            : TestGeneratedTileLayerRuntime
        {
            public ThrowingAfterInitialTileLayerRuntime(
                NeoReadOnlyTileGridPrimitive primitive)
                : base(primitive)
            {
            }

            public int GetTilesCalls
            {
                get; private set;
            }
            public int GetRenderSnapshotCalls
            {
                get; private set;
            }
            public bool ThrowOnGetTiles
            {
                get; set;
            }
            public bool ThrowOnGetRenderSnapshot
            {
                get; set;
            }
            public bool ThrowOnGetTile
            {
                get; set;
            }

            internal override NeoTileLayerRenderSnapshot GetRenderSnapshot()
            {
                GetRenderSnapshotCalls += 1;
                if (ThrowOnGetRenderSnapshot)
                {
                    throw new InvalidOperationException(
                        "Live sync must not rebuild the tile layer snapshot.");
                }
                return base.GetRenderSnapshot();
            }

            internal override IReadOnlyList<NeoTileProjection> GetTileProjections()
            {
                GetTilesCalls += 1;
                if (ThrowOnGetTiles)
                {
                    throw new InvalidOperationException(
                        "Live sync must not reconcile the whole tile layer.");
                }
                return base.GetTileProjections();
            }

            internal override NeoTileProjection? GetTileProjection(Vector2Int cell)
            {
                if (ThrowOnGetTile)
                {
                    throw new InvalidOperationException(
                        "Live sync should use cached source deltas for simple clears.");
                }
                return base.GetTileProjection(cell);
            }
        }

        /// <summary>A tile layer above <c>below</c> that holds one tile at one cell.</summary>
        private sealed class TestOverlayTileLayer : IReadOnlyNeoTileLayerRuntime
        {
            private readonly IReadOnlyNeoTileLayerRuntime below;
            private readonly Vector2Int cell;
            private readonly NeoGeneratedClassValue tile;

            public TestOverlayTileLayer(IReadOnlyNeoTileLayerRuntime below, Vector2Int cell, NeoGeneratedClassValue tile)
            {
                this.below = below;
                this.cell = cell;
                this.tile = tile;
            }

            public string? valueId => below.valueId;
            public string LayerId => "overlay-layer";
            public string LayerClassId => below.LayerClassId;
            public string? LayerOverrideValueId => null;
            public string DisplayName => "Overlay";
            public string ExpectedClassId => below.ExpectedClassId;
            public string? SortingLayerName => null;
            public int? SortingOrder => null;
            public IReadOnlyList<NeoGeneratedClassValue> GetTiles() => new[] { tile };
            public NeoGeneratedClassValue? GetTile(Vector2Int queried) => queried == cell ? tile : null;
            public NeoGeneratedClassValue? ResolveTile(Vector2Int queried) => GetTile(queried);
            public IDisposable OnChanged(Action<NeoTileLayerChangedArgs> handler) => below.OnChanged(_ => { });
        }

        private sealed class TestTileGridContent : INeoTileGridContent
        {
            public TestTileGridContent(
                NeoReadOnlyTileGridPrimitive primitive,
                IReadOnlyList<IReadOnlyNeoTileLayerRuntime> tileLayers,
                IReadOnlyList<IReadOnlyNeoObjectLayerRuntime>? objectLayers = null)
            {
                Primitive = primitive;
                TileLayersInOrder = tileLayers;
                ObjectLayersInOrder = objectLayers ?? Array.Empty<IReadOnlyNeoObjectLayerRuntime>();
            }

            public NeoReadOnlyTileGridPrimitive Primitive
            {
                get;
            }
            public IReadOnlyList<IReadOnlyNeoTileLayerRuntime> TileLayersInOrder
            {
                get;
            }
            public IReadOnlyList<IReadOnlyNeoObjectLayerRuntime> ObjectLayersInOrder
            {
                get;
            }
            public NeoTileGridRenderer? Renderer => Primitive.Renderer;
            public IDisposable OnChanged(Action<NeoTileGridChangedArgs> handler) =>
                Primitive.OnChanged(handler);
        }

        /// <summary>
        /// Stands in for a generated <c>NeoObject</c>: world kind
        /// <c>object</c>, so it carries the composition, collider, and
        /// sorting group contracts on top of the object base contract.
        /// </summary>
        private sealed class TestComposedObject
            : NeoGeneratedWorldObjectValue,
              INeoWorldObjectValue,
              INeoObjectCompositionSource,
              INeoColliderSource,
              INeoSortingGroupSource,
              INeoObjectSpawnHooks
        {
            public TestComposedObject(
                NeoClient client,
                NeoMemberClass node,
                bool isReadOnly = true)
                : base(client, node, ObjectClassId, isReadOnly)
            {
            }

            public Sprite? Sprite
            {
                get; set;
            }
            public string Name { get; set; } = "";
            private NeoReadOnlyVector3 position = new(Vector3.zero);
            public int PositionReads;

            /// <summary>Reads the stored Position, as a generated getter does.</summary>
            public bool PositionFromNode
            {
                get; set;
            }
            public NeoReadOnlyVector3 Position
            {
                get
                {
                    PositionReads++;
                    return PositionFromNode
                        ? new NeoReadOnlyVector3(BackingNode.Get<NeoMemberVector3>("Position"))
                        : position;
                }
                set => position = value;
            }

            /// <summary>Reads the stored Rotation, as a generated getter does.</summary>
            public bool RotationFromNode
            {
                get; set;
            }
            public NeoReadOnlyVector3 Rotation => RotationFromNode
                ? new NeoReadOnlyVector3(BackingNode.Get<NeoMemberVector3>("Rotation"))
                : NeoReadOnlyVector3.Zero;
            public NeoReadOnlyVector3 Size { get; set; } = new(Vector3.one);

            private bool enabled = true;
            public bool EnabledFromNode
            {
                get; set;
            }
            public bool Enabled
            {
                get => EnabledFromNode ? BackingNode.Get<NeoMemberBool>("Enabled").value?.value != false : enabled; set => enabled = value;
            }
            public IReadOnlyList<INeoWorldObjectValue> Children
            {
                get; set;
            } =
                new List<INeoWorldObjectValue>();
            public INeoCollider? Collider
            {
                get; set;
            }
            private INeoSortingGroup? sortingGroup;

            /// <summary>
            /// A node-backed group reads the owner's current child node as a
            /// generated getter does: null when that node's value is null,
            /// otherwise a group over the node, so replacing it is seen.
            /// </summary>
            public INeoSortingGroup? SortingGroup
            {
                get
                {
                    if (sortingGroup is not TestNodeSortingGroup current)
                        return sortingGroup;
                    var node = BackingNode.Get<NeoMemberClass>(nameof(SortingGroup));
                    if (node.value?.value is null)
                        return null;
                    if (!ReferenceEquals(current.BackingNode, node))
                        sortingGroup = new TestNodeSortingGroup(Client, node);
                    return sortingGroup;
                }
                set => sortingGroup = value;
            }

            public Action<NeoObjectBehaviour>? Spawned
            {
                get; set;
            }
            public Action<NeoObjectBehaviour>? Despawned
            {
                get; set;
            }
            public void OnObjectSpawned(NeoObjectBehaviour behaviour) => Spawned?.Invoke(behaviour);
            public void OnObjectDespawned(NeoObjectBehaviour behaviour) => Despawned?.Invoke(behaviour);
        }

        /// <summary>
        /// Stands in for a generated <c>NeoSpriteObject</c>: world kind
        /// <c>spriteObject</c>, a leaf that carries the SpriteRenderer state.
        /// </summary>
        private sealed class TestSpriteChild : INeoSpriteObjectValue, INeoColliderSource, INeoObjectCompositionSource
        {
            public bool TryGetGameObject([NotNullWhen(true)] out GameObject? gameObject)
            {
                gameObject = null;
                return false;
            }

            public IReadOnlyList<INeoWorldObjectValue> Children
            {
                get; set;
            } =
                Array.Empty<INeoWorldObjectValue>();
            public INeoCollider? Collider
            {
                get; set;
            }
            public string? valueId => null;
            public string Name { get; set; } = "";
            public NeoReadOnlyVector3 Position { get; set; } = new(Vector3.zero);
            public NeoReadOnlyVector3 Rotation { get; set; } = NeoReadOnlyVector3.Zero;
            public NeoReadOnlyVector3 Size { get; set; } = new(Vector3.one);

            public bool Enabled { get; set; } = true;
            public Sprite Sprite { get; set; } = null!;
            public bool FlipX
            {
                get; set;
            }
            public bool FlipY
            {
                get; set;
            }
            public string MaskInteraction
            {
                get; set;
            } =
                NeoSpriteMaskInteraction.None.OptionId();
            public int? SortingOrder
            {
                get; set;
            }
        }

        /// <summary>
        /// Stands in for a generated <c>NeoSpriteObject</c>, a <c>NeoObject</c>
        /// since P111: a resolvable class value with children and spawn hooks.
        /// </summary>
        private sealed class TestSpriteObject
            : NeoGeneratedWorldObjectValue,
              INeoSpriteObjectValue,
              INeoObjectCompositionSource,
              INeoObjectSpawnHooks
        {
            public TestSpriteObject(NeoClient client, NeoMemberClass node, string classId = ObjectClassId)
                : base(client, node, classId)
            {
            }

            public IReadOnlyList<INeoWorldObjectValue> Children
            {
                get; set;
            } =
                Array.Empty<INeoWorldObjectValue>();
            public Action<NeoObjectBehaviour>? Spawned
            {
                get; set;
            }
            public Action<NeoObjectBehaviour>? Despawned
            {
                get; set;
            }
            public void OnObjectSpawned(NeoObjectBehaviour behaviour) => Spawned?.Invoke(behaviour);
            public void OnObjectDespawned(NeoObjectBehaviour behaviour) => Despawned?.Invoke(behaviour);
            public string Name { get; set; } = "";
            public NeoReadOnlyVector3 Position { get; set; } = new(Vector3.zero);
            public NeoReadOnlyVector3 Size { get; set; } = new(Vector3.one);

            public bool Enabled { get; set; } = true;
            public Sprite Sprite { get; set; } = null!;
            public bool FlipX
            {
                get; set;
            }
            public bool FlipY
            {
                get; set;
            }
            public string MaskInteraction
            {
                get; set;
            } =
                NeoSpriteMaskInteraction.None.OptionId();
            public int? SortingOrder
            {
                get; set;
            }
        }

        /// <summary>
        /// Stands in for a generated <c>NeoSpriteObject</c> whose
        /// <c>SortingOrder</c> is a computed property.
        /// </summary>
        private sealed class TestComputedSpriteChild
            : NeoGeneratedWorldObjectValue,
              INeoSpriteObjectValue
        {
            public TestComputedSpriteChild(NeoClient client, NeoMemberClass node)
                : base(client, node, ObjectClassId)
            {
            }

            public string Name => "";
            public NeoReadOnlyVector3 Position { get; } = new(Vector3.zero);
            public NeoReadOnlyVector3 Size { get; } = new(Vector3.one);
            public bool Enabled => true;
            public Sprite Sprite => null!;
            public bool FlipX => false;
            public bool FlipY => false;
            public string MaskInteraction => NeoSpriteMaskInteraction.None.OptionId();
            public int? SortingOrder => Convert.ToInt32(ComputeProperty("SortingOrder").value);
        }

        /// <summary>
        /// Stands in for a nested generated <c>NeoObject</c> composition part —
        /// the character-rig shape, where a part owns its own sprite layers and
        /// hiding it must hide the whole subtree.
        /// </summary>
        private sealed class TestComposedChild
            : INeoWorldObjectValue,
              INeoObjectCompositionSource, INeoColliderSource
        {
            public bool TryGetGameObject([NotNullWhen(true)] out GameObject? gameObject)
            {
                gameObject = null;
                return false;
            }

            public INeoCollider? Collider
            {
                get; set;
            }
            public string? valueId => null;
            public string Name { get; set; } = "";
            public NeoReadOnlyVector3 Position { get; set; } = new(Vector3.zero);
            public NeoReadOnlyVector3 Size { get; set; } = new(Vector3.one);

            public bool Enabled { get; set; } = true;
            public IReadOnlyList<INeoWorldObjectValue> Children
            {
                get; set;
            } =
                new List<INeoWorldObjectValue>();
        }

        /// <summary>
        /// Stands in for a placed generated sprite with children (P111): it
        /// carries both a composition and its own sprite state.
        /// </summary>
        private sealed class TestComposedSpriteObject
            : NeoGeneratedWorldObjectValue,
              INeoObjectCompositionSource,
              INeoSpriteObjectValue
        {
            public TestComposedSpriteObject(NeoClient client, NeoMemberClass node)
                : base(client, node, ObjectClassId)
            {
            }

            public string Name { get; set; } = "";
            public NeoReadOnlyVector3 Position { get; set; } = new(Vector3.zero);
            public NeoReadOnlyVector3 Size { get; set; } = new(Vector3.one);

            public bool Enabled { get; set; } = true;
            public IReadOnlyList<INeoWorldObjectValue> Children
            {
                get; set;
            } =
                new List<INeoWorldObjectValue>();
            public Sprite Sprite { get; set; } = null!;
            public bool FlipX
            {
                get; set;
            }
            public bool FlipY
            {
                get; set;
            }
            public string MaskInteraction
            {
                get; set;
            } =
                NeoSpriteMaskInteraction.None.OptionId();
            public int? SortingOrder
            {
                get; set;
            }
        }

        private sealed class TestSortingGroup : INeoSortingGroup
        {
            public string? valueId => null;
            public bool SortAtRoot
            {
                get; set;
            }
            public NeoReadOnlyVector2 SortPoint { get; set; } = new(0.5f, 0f);
        }

        /// <summary>
        /// Stands in for a generated <c>NeoSortingGroup</c> over a real node.
        /// <see cref="SortPoint"/> mirrors the generated getter: one cached
        /// view that reads the live member.
        /// </summary>
        private sealed class TestNodeSortingGroup : NeoGeneratedClassValue, INeoSortingGroup
        {
            public TestNodeSortingGroup(NeoClient client, NeoMemberClass node)
                : base(client, node, SortingGroupClassId)
            {
            }

            public bool SortAtRoot => false;

            public NeoReadOnlyVector2 SortPoint
            {
                get
                {
                    var memberNode = node.Get<NeoMemberVector2>("SortPoint");
                    if (TryGetStoredView<NeoReadOnlyVector2>("SortPoint", memberNode, out var cached))
                        return cached;
                    return CacheStoredView("SortPoint", memberNode, new NeoReadOnlyVector2(memberNode));
                }
            }
        }

        private sealed class TestObjectCollider : INeoCollider
        {
            public string? valueId => null;
            public NeoReadOnlyVector2 Size { get; set; } = new(Vector2.one);
            public NeoReadOnlyVector2? Offset
            {
                get; set;
            }
            public bool? IsTrigger
            {
                get; set;
            }
        }

        private sealed class TestColliderSource : INeoColliderSource
        {
            public INeoCollider? Collider
            {
                get; set;
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void Render_EmptySpriteKeepsRenderer(bool nested, bool colliders)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            NeoGeneratedClassValue obj;
            if (nested)
            {
                var composed = ResolveComposedTestObject(client);
                composed.Children = new INeoWorldObjectValue[] { new TestSpriteChild() };
                obj = composed;
            }
            else
            {
                obj = (NeoGeneratedClassValue)NeoGeneratedTypesSupport.ResolveClassValue(client, "shop-object",
                    new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
                    {
                        [ObjectClassId] = (c, node) => new TestSpriteObject(c, node),
                    }, new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>())!;
            }
            var go = new GameObject("Empty sprite test");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.AddSpriteBoundsColliders = colliders;
                renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });
                var sprites = go.GetComponentsInChildren<SpriteRenderer>(true);
                Assert.AreEqual(1, sprites.Length);
                Assert.IsNull(sprites[0].sprite);
                Assert.AreEqual(Vector3.one, sprites[0].transform.localScale);
                Assert.IsFalse(sprites[0].TryGetComponent<BoxCollider2D>(out var collider)
                    && collider.enabled);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Render_SortingOrderWritesUpdateExistingSprite(bool nested)
        {
            var data = BuildPlacementAnimationProjectData();
            data.members["sort-notification"] = new IntMember
            {
                id = "sort-notification",
                kind = MemberKind.Int,
                name = "SortingOrder",
                defaultValue = new NumberMemberValueBase { value = 0 },
            };
            data.classes[ObjectClassId].schema["SortingOrder"] = "sort-notification";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var obj = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var child = new TestSpriteChild { SortingOrder = 5 };
            TestSpriteObject? placed = null;
            NeoGeneratedClassValue root = obj;
            if (nested)
                obj.Children = new INeoWorldObjectValue[] { child };
            else
            {
                placed = new TestSpriteObject(client, obj.BackingNode) { SortingOrder = 5 };
                root = placed;
            }
            var go = new GameObject("Live sprite sorting test");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(root, "Default", 12) });
                var drawn = go.GetComponentInChildren<SpriteRenderer>();
                Assert.That(drawn.sortingOrder, Is.EqualTo(17));
                int notification = 0;
                foreach (int? offset in new int?[] { -4, null, 30, 5 })
                {
                    child.SortingOrder = offset;
                    if (placed != null)
                        placed.SortingOrder = offset;
                    NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(obj.BackingNode),
                        "SortingOrder", NeoValueWritePayload.FromValue(++notification));
                    Assert.That(drawn.sortingOrder, Is.EqualTo(12 + (offset ?? 0)));
                    Assert.That(go.GetComponentInChildren<SpriteRenderer>(), Is.SameAs(drawn));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_NestedComputedSpriteStateFollowsItsGetter()
        {
            var data = BuildPlacementAnimationProjectData();
            var intType = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            data.members["object-shade-member"] = new IntMember
            {
                id = "object-shade-member",
                projectId = "project-a",
                name = "Shade",
                kind = MemberKind.Int,
                defaultValue = new NumberMemberValueBase { value = 0 },
                createdAt = "x",
                updatedAt = "x",
            };
            // SortingOrder => this.Shade;
            data.members["object-sorting-getter"] = new NSPropertyMember
            {
                id = "object-sorting-getter",
                projectId = "project-a",
                name = "SortingOrder",
                kind = MemberKind.NSProperty,
                code = "return this.Shade;",
                returnTypeInfo = intType,
                getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = intType,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = new KeyOfPointer
                            {
                                type = PointerKind.KeyOf,
                                keyOf = new KeyOf
                                {
                                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" },
                                    key = new ValuePointer
                                    {
                                        type = PointerKind.Value,
                                        value = new Value
                                        {
                                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                                            value = JToken.FromObject("Shade"),
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
                createdAt = "x",
                updatedAt = "x",
            };
            data.classes[ObjectClassId].schema["Shade"] = "object-shade-member";
            data.classes[ObjectClassId].schema["SortingOrder"] = "object-sorting-getter";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var obj = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var part = (NeoGeneratedClassValue)SpawnAnimationTestObject(client, new Vector2Int(8, 8)).Info;
            obj.Children = new INeoWorldObjectValue[] { new TestComputedSpriteChild(client, part.BackingNode) };
            var go = new GameObject("Nested computed sprite test");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });
                var drawn = go.GetComponentInChildren<SpriteRenderer>();
                Assert.That(drawn.sortingOrder, Is.EqualTo(12));
                foreach (int shade in new[] { 3, -2 })
                {
                    NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(part.BackingNode),
                        "Shade", NeoValueWritePayload.FromValue(shade));
                    Assert.That(drawn.sortingOrder, Is.EqualTo(12 + shade),
                        "A nested part redraws when a row its computed SortingOrder read changes.");
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_NoncenteredSpritesKeepBoundsAcrossFlipsAndPositionWrites()
        {
            var data = BuildPlacementAnimationProjectData();
            foreach (string key in new[] { "FlipX", "FlipY" })
            {
                string id = "audit-" + key;
                data.members[id] = new BoolMember
                {
                    id = id,
                    kind = MemberKind.Bool,
                    name = key,
                    defaultValue = new BoolMemberValueBase { value = false }
                };
                data.classes[ObjectClassId].schema[key] = id;
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var root = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var part = (TestComposedObject)SpawnAnimationTestObject(client, new Vector2Int(5, 5)).Info;
            var texture = new Texture2D(2, 4);
            var art = Sprite.Create(texture, new Rect(0, 0, 2, 4), Vector2.zero);
            var child = new TestSpriteObject(client, part.BackingNode)
            {
                Name = "Art",
                Position = new(1, 2, 0),
                Size = new(2, 3, 0),
                Sprite = art,
            };
            root.Children = new INeoWorldObjectValue[] { child };
            var go = new GameObject("Noncentered sprite position");
            try
            {
                var gridRenderer = go.AddComponent<NeoTileGridRenderer>();
                gridRenderer.CellSize = 2;
                gridRenderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(), new[] { ObjectLayerWithSingleInstance(root, "Default", 12) });
                var drawn = go.GetComponentInChildren<SpriteRenderer>();
                void Check()
                {
                    var center = drawn.transform.parent.InverseTransformPoint(drawn.bounds.center);
                    var expected = (Vector3)child.Position.Value * 2 + new Vector3(2, 3, 0);
                    Assert.That(Vector3.Distance(center, expected), Is.LessThan(.001f));
                    Assert.That(drawn.bounds.size.x, Is.EqualTo(4).Within(.001f));
                    Assert.That(drawn.bounds.size.y, Is.EqualTo(6).Within(.001f));
                }
                Check();
                // These test adapters expose Children as a CLR array, so notify
                // the root as well as the nested node, as a stored child write does.
                child.FlipX = true;
                NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(part.BackingNode), "FlipX", NeoValueWritePayload.FromValue(true));
                NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(root.BackingNode), "FlipX", NeoValueWritePayload.FromValue(true));
                Check();
                child.Position = new(-1, 2, 0);
                NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(part.BackingNode), "Position", NeoValueWritePayload.FromValue(child.Position.Value));
                Check();
                child.FlipY = true;
                NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(part.BackingNode), "FlipY", NeoValueWritePayload.FromValue(true));
                NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(root.BackingNode), "FlipY", NeoValueWritePayload.FromValue(true));
                Check();
                child.FlipX = false;
                NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(part.BackingNode), "FlipX", NeoValueWritePayload.FromValue(false));
                NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(root.BackingNode), "FlipX", NeoValueWritePayload.FromValue(false));
                Check();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(art);
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void Render_SpriteChangesRefreshGeometryAndKeepEmptyBinding()
        {
            var data = BuildPlacementAnimationProjectData();
            data.members["sprite-notification"] = new BoolMember
            {
                id = "sprite-notification",
                kind = MemberKind.Bool,
                name = "FlipX",
                defaultValue = new BoolMemberValueBase { value = false },
            };
            data.classes[ObjectClassId].schema["FlipX"] = "sprite-notification";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var obj = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var child = new TestSpriteChild
            {
                Size = new NeoReadOnlyVector3(2f, 3f, 0f),
                Collider = new TestObjectCollider { Size = new(.5f, .25f), Offset = new(.25f, .5f) }
            };
            obj.Children = new INeoWorldObjectValue[] { child };
            var go = new GameObject("Sprite lifecycle test");
            var texture = new Texture2D(2, 4);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 2, 4), Vector2.zero);
            var other = CreateTestSprite("replacement");
            bool notification = false;
            void Notify()
            {
                notification = !notification;
                NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(obj.BackingNode),
                    "FlipX", NeoValueWritePayload.FromValue(notification));
            }
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.AddSpriteBoundsColliders = true;
                renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });
                var drawn = go.GetComponentInChildren<SpriteRenderer>();
                Assert.IsNotNull(drawn);
                foreach (var art in new[] { sprite, other, null, sprite })
                {
                    child.Sprite = art!;
                    Notify();
                    Assert.AreSame(art, drawn.sprite);
                    var collider = drawn.GetComponent<BoxCollider2D>();
                    Assert.AreEqual(art != null, collider.enabled);
                    if (art == null)
                        continue;
                    Assert.That(drawn.transform.localScale.x, Is.EqualTo(2f / art.bounds.size.x).Within(.001f));
                    Assert.That(drawn.transform.localScale.y, Is.EqualTo(3f / art.bounds.size.y).Within(.001f));
                    Assert.AreEqual((Vector2)art.bounds.size, collider.size);
                    var drawnCenter = drawn.transform.parent.InverseTransformPoint(drawn.bounds.center);
                    Assert.That(drawnCenter.x, Is.EqualTo(1f).Within(.001f));
                    Assert.That(drawnCenter.y, Is.EqualTo(1.5f).Within(.001f));
                    var physical = drawn.GetComponents<BoxCollider2D>()[1];
                    var physicalCenter = drawn.transform.parent.InverseTransformPoint(physical.transform.TransformPoint(physical.offset));
                    Assert.That(physicalCenter.x, Is.EqualTo(.25f).Within(.001f));
                    Assert.That(physicalCenter.y, Is.EqualTo(.5f).Within(.001f));
                }
                child.FlipX = child.FlipY = true;
                Notify();
                Assert.AreEqual(-(Vector2)sprite.bounds.center, drawn.GetComponent<BoxCollider2D>().offset);
                var flippedCenter = drawn.transform.parent.InverseTransformPoint(drawn.bounds.center);
                Assert.That(flippedCenter.x, Is.EqualTo(1f).Within(.001f));
                Assert.That(flippedCenter.y, Is.EqualTo(1.5f).Within(.001f));
                var physicalFlipped = drawn.GetComponents<BoxCollider2D>()[1];
                var physicalFlippedCenter = drawn.transform.parent.InverseTransformPoint(physicalFlipped.transform.TransformPoint(physicalFlipped.offset));
                Assert.That(physicalFlippedCenter.x, Is.EqualTo(.25f).Within(.001f));
                Assert.That(physicalFlippedCenter.y, Is.EqualTo(.5f).Within(.001f));
                UnityEngine.Object.DestroyImmediate(sprite);
                Notify();
                Assert.IsFalse(drawn.GetComponent<BoxCollider2D>().enabled);
                Assert.AreEqual(Vector3.one, drawn.transform.localScale);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(sprite);
                UnityEngine.Object.DestroyImmediate(texture);
                DestroyTestSprite(other);
            }
        }

        [UnityTest]
        public IEnumerator Render_SpawnHookSpriteAssignmentReachesRenderer()
        {
            yield return new EnterPlayMode();
            using var client = NeoTestSaveStack.ClientFromSchema(BuildTileGridProjectData());
            var obj = ResolveComposedTestObject(client);
            var child = new TestSpriteChild();
            obj.Children = new INeoWorldObjectValue[] { child };
            var sprite = CreateTestSprite("spawned");
            obj.Spawned = _ => child.Sprite = sprite;
            var go = new GameObject("Spawn sprite test");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.AddSpriteBoundsColliders = true;
                renderer.Render(NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid"),
                    new List<ReadOnlyNeoTileLayerRuntime>(),
                    new[] { ObjectLayerWithSingleInstance(obj, "Default", 12) });
                var drawn = go.GetComponentInChildren<SpriteRenderer>();
                Assert.AreSame(sprite, drawn.sprite);
                Assert.IsTrue(drawn.GetComponent<BoxCollider2D>().enabled);
                Assert.That(drawn.transform.localScale.x, Is.EqualTo(1f / sprite.bounds.size.x).Within(.001f));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                DestroyTestSprite(sprite);
            }
            yield return new ExitPlayMode();
        }

        private static Sprite CreateTestSprite(string name)
        {
            var texture = new Texture2D(1, 1);
            var sprite = Sprite.Create(
                texture,
                new Rect(0, 0, 1, 1),
                new Vector2(0.5f, 0.5f));
            sprite.name = name;
            return sprite;
        }

        private static void DestroyTestSprite(Sprite sprite)
        {
            UnityEngine.Object.DestroyImmediate(sprite.texture);
            UnityEngine.Object.DestroyImmediate(sprite);
        }

        private static TestSmartTile SmartTileWithSelfNeighbor(
            Sprite connectedSprite,
            string condition)
        {
            var rule = new TestSmartTileRule();
            rule.Sprites.Add(connectedSprite);
            rule.Neighbors.Add(new TestSmartTileNeighbor
            {
                Cell = new Vector2Int(1, 0),
                Condition = condition,
            });
            var smartTile = new TestSmartTile();
            smartTile.Rules.Add(rule);
            return smartTile;
        }

        private static TestSmartTile SmartTileWithInheritsClassNeighbor(
            Sprite connectedSprite,
            string tileClassId)
        {
            var rule = new TestSmartTileRule();
            rule.Sprites.Add(connectedSprite);
            rule.Neighbors.Add(new TestSmartTileNeighbor
            {
                Cell = new Vector2Int(1, 0),
                Condition = NeoSmartTileOptionIds.ConditionInheritsFromClass,
                TileClassId = tileClassId,
            });
            var smartTile = new TestSmartTile();
            smartTile.Rules.Add(rule);
            return smartTile;
        }

        private static Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            BuildInheritanceTileFactories()
        {
            NeoGeneratedTypesSupport.ReadOnlyClassFactory factory =
                (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestTile(resolvedClient, node));
            return new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = factory,
                [BaseTileClassId] = factory,
                [SubTileClassId] = factory,
                [OtherTileClassId] = factory,
            };
        }

        private static Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            BuildReadOnlyFactories()
        {
            return new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestTile(resolvedClient, node)),
                [TileLayerLinkClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestTileLayerLink(resolvedClient, node)),
                [ObjectLayerLinkClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestObjectLayerLink(resolvedClient, node)),
            };
        }

        private static Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>
            BuildWritableFactories()
        {
            return new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>
            {
                [TileClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestTile(resolvedClient, node)),
                [TileLayerLinkClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestTileLayerLink(
                            resolvedClient,
                            node,
                            isReadOnly: false)),
            };
        }

        private static void SeedWritableTileLayerLink(NeoClient client)
        {
            client.AddSaveValue(
                "shop-floor-link",
                new ObjectMemberValue
                {
                    id = "shop-floor-link",
                    classId = TileLayerLinkClassId,
                    value = new Dictionary<string, string>
                    {
                        ["TileLayer"] = "shop-floor-link-layer",
                        ["Tiles"] = "shop-floor-link-tiles",
                    },
                });
            client.AddSaveValue(
                "shop-floor-link-tiles",
                new ArrayMemberValue
                {
                    id = "shop-floor-link-tiles",
                    value = new[] { "floor-local" },
                });
        }

        private const string SpriteObjectClassId = "sprite-object-class";

        /// <summary>
        /// Placed shop-1 composes shop-arm, a <c>NeoSpriteObject</c> (an object
        /// since P111) whose own child shop-sword is another sprite.
        /// </summary>
        private static ProjectData BuildShopSpriteProjectData(ProjectData? data = null)
        {
            data ??= BuildClassBackedTileGridProjectData();
            data.classes[SpriteObjectClassId] = new NeoSchemaClass
            {
                id = SpriteObjectClassId,
                projectId = "project-a",
                name = "Sprite Object",
                extendsClassId = ObjectClassId,
                schema = new Dictionary<string, string>(),
                system = JObject.FromObject(new { worldKind = "spriteObject" }),
            };
            ((ArrayMemberValue)data.values["shop-1-children"]).value = new[] { "shop-floor-link", "shop-arm" };
            foreach (var (id, children) in new[] { ("shop-arm", new[] { "shop-sword" }), ("shop-sword", Array.Empty<string>()) })
            {
                data.values[id] = new ObjectMemberValue
                {
                    id = id,
                    classId = SpriteObjectClassId,
                    value = new Dictionary<string, string>
                    {
                        ["Position"] = id + "-position",
                        ["Children"] = id + "-children",
                    },
                };
                data.values[id + "-position"] = new Vector3MemberValue { id = id + "-position", value = new NeoVector3Value() };
                data.values[id + "-children"] = new ArrayMemberValue { id = id + "-children", value = children };
            }
            return data;
        }

        /// <summary>
        /// shop-1 at (10, 20) also carries a part at (3, 1) whose link at
        /// (1, 0) holds one tile at (0, 0). Enabled and Position are session
        /// storage and every nested one is an explicit row, so runtime writes
        /// to them are leaf writes.
        /// </summary>
        private static ProjectData BuildNestedCarriedLinkProjectData()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.members["object-position-member"].DeclaredStorage = NeoMemberStorage.Session;
            data.members["object-enabled-member"].DeclaredStorage = NeoMemberStorage.Session;
            data.classes[TileLayerLinkClassId].schema["Position"] = "object-position-member";
            data.classes[TileLayerLinkClassId].schema["Enabled"] = "object-enabled-member";
            ((ArrayMemberValue)data.values["shop-1-children"]).value = new[] { "shop-floor-link", "shop-part" };
            data.values["shop-part"] = new ObjectMemberValue
            {
                id = "shop-part",
                classId = ObjectClassId,
                value = new Dictionary<string, string>
                {
                    ["Position"] = "shop-part-position",
                    ["Enabled"] = "shop-part-enabled",
                    ["Children"] = "shop-part-children",
                },
            };
            data.values["shop-part-position"] = new Vector3MemberValue
            {
                id = "shop-part-position",
                value = new NeoVector3Value { x = 3, y = 1, z = 0 },
            };
            data.values["shop-part-enabled"] = new BoolMemberValue { id = "shop-part-enabled", value = true };
            data.values["shop-part-children"] = new ArrayMemberValue { id = "shop-part-children", value = new[] { "part-link" } };
            data.values["part-link"] = new ObjectMemberValue
            {
                id = "part-link",
                classId = TileLayerLinkClassId,
                value = new Dictionary<string, string>
                {
                    ["TileLayer"] = "shop-floor-link-layer",
                    ["Tiles"] = "part-link-tiles",
                    ["Position"] = "part-link-position",
                    ["Enabled"] = "part-link-enabled",
                },
            };
            data.values["part-link-position"] = new Vector3MemberValue
            {
                id = "part-link-position",
                value = new NeoVector3Value { x = 1, y = 0, z = 0 },
            };
            data.values["part-link-enabled"] = new BoolMemberValue { id = "part-link-enabled", value = true };
            data.values["part-link-tiles"] = new ArrayMemberValue { id = "part-link-tiles", value = new[] { "part-tile" } };
            data.values["part-tile"] = new ObjectMemberValue
            {
                id = "part-tile",
                classId = TileClassId,
                value = new Dictionary<string, string> { ["Cell"] = "part-tile-cell" },
            };
            data.values["part-tile-cell"] = new Vector2MemberValue
            {
                id = "part-tile-cell",
                value = new NeoVector2Value { x = 0, y = 0 },
            };
            return data;
        }

        private const string GridClassId = "grid-class";
        private const string ObjectLayerLinkClassId = "object-layer-link-class";

        private static string PlacedChildPositionId(NeoClient client, string placementId)
        {
            var root = (ObjectMemberValue)client.saveValues[placementId];
            var children = (ArrayMemberValue)client.saveValues[root.value!["Children"]];
            var child = (ObjectMemberValue)client.saveValues[children.value![0]];
            return child.value!["Position"];
        }

        private static ProjectData BuildPlacementAnimationProjectData()
        {
            const string clipClassId = "animation-clip-class";
            const string frameClassId = "animation-frame-class";
            const string childOverrideClassId = "animation-child-override-class";
            const string trackClassId = "animation-track-class";
            ProjectData data = BuildClassBackedTileGridProjectData();

            data.members["object-child-entry-member"] = new ClassMember
            {
                id = "object-child-entry-member",
                projectId = "project-a",
                name = "Child",
                kind = MemberKind.Class,
                DeclaredClassId = ObjectClassId,
                createdAt = "x",
                updatedAt = "x",
            };
            ((ListMember)data.members["object-children-member"]).entryMemberId =
                "object-child-entry-member";
            data.members["object-position-member"].DeclaredStorage = NeoMemberStorage.Session;
            // Session-storage Enabled, the shape section 1.1 of the spec calls
            // for on a class that wants visibility written at runtime.
            data.members["object-enabled-member"].DeclaredStorage = NeoMemberStorage.Session;

            data.classes[ObjectClassId].schema["Animate"] = "animate-member";
            data.classes[ObjectClassId].schema["TrackAnimate"] = "track-animate-member";
            data.classes[ObjectClassId].schema["ChildAnimate"] = "child-animate-member";
            data.members["animate-member"] = ClipMember(
                "animate-member",
                "Animate",
                clipClassId,
                "parent-clip");
            data.members["track-animate-member"] = ClipMember(
                "track-animate-member",
                "TrackAnimate",
                clipClassId,
                "track-parent-clip");
            data.members["child-animate-member"] = ClipMember(
                "child-animate-member",
                "ChildAnimate",
                clipClassId,
                "child-clip");

            data.classes[clipClassId] = new NeoSchemaClass
            {
                id = clipClassId,
                projectId = "project-a",
                name = "Animation Clip",
                schema = new Dictionary<string, string>
                {
                    ["FPS"] = "animation-fps-member",
                    ["Duration"] = "animation-duration-member",
                    ["Frames"] = "animation-frames-member",
                    ["Tracks"] = "animation-tracks-member",
                },
                system = JObject.FromObject(new { worldKind = "animationClip" }),
            };
            data.classes[frameClassId] = new NeoSchemaClass
            {
                id = frameClassId,
                projectId = "project-a",
                name = "Animation Frame",
                schema = new Dictionary<string, string>
                {
                    ["Index"] = "animation-index-member",
                    ["Overrides"] = "animation-overrides-member",
                    ["ChildOverrides"] = "animation-child-overrides-member",
                },
            };
            data.classes[childOverrideClassId] = new NeoSchemaClass
            {
                id = childOverrideClassId,
                projectId = "project-a",
                name = "Animation Child Override",
                schema = new Dictionary<string, string>
                {
                    ["Selector"] = "animation-selector-member",
                    ["Overrides"] = "animation-child-values-member",
                },
            };
            data.classes[trackClassId] = new NeoSchemaClass
            {
                id = trackClassId,
                projectId = "project-a",
                name = "Animation Child Track",
                // P48 §2.2 dispatches a Tracks row by its own class's world
                // kind, so a child track has to say it is one.
                system = JObject.FromObject(new { worldKind = "animationChildTrack" }),
                schema = new Dictionary<string, string>
                {
                    ["Selector"] = "animation-track-selector-member",
                    ["ClipKey"] = "animation-track-key-member",
                    ["StartFrame"] = "animation-track-start-member",
                    // P48 §2.1's authored playback, on the shared base and so
                    // on this child track too.
                    ["Direction"] = "animation-track-direction-member",
                    ["OffsetStartIndex"] = "animation-track-offset-start-member",
                    ["OffsetEndIndex"] = "animation-track-offset-end-member",
                },
            };
            data.enums[PlayDirectionEnumId] = new NeoCompose.Runtime.Json.Enum
            {
                id = PlayDirectionEnumId,
                projectId = "project-a",
                name = "NeoPlayDirection",
                options = new Dictionary<string, EnumOption>
                {
                    [NeoPlayDirection.Forward.OptionId()] = new EnumOption { text = "Forward" },
                    [NeoPlayDirection.Reverse.OptionId()] = new EnumOption { text = "Reverse" },
                },
                optionKeyOrder = new List<string>
                {
                    NeoPlayDirection.Forward.OptionId(),
                    NeoPlayDirection.Reverse.OptionId(),
                },
                createdAt = "x",
                updatedAt = "x",
            };

            data.members["animation-fps-member"] = IntMember(
                "animation-fps-member",
                "FPS");
            data.members["animation-duration-member"] = IntMember(
                "animation-duration-member",
                "Duration");
            data.members["animation-index-member"] = IntMember(
                "animation-index-member",
                "Index");
            data.members["animation-track-start-member"] = IntMember(
                "animation-track-start-member",
                "StartFrame");
            data.members["animation-track-offset-start-member"] = IntMember(
                "animation-track-offset-start-member",
                "OffsetStartIndex");
            data.members["animation-track-offset-end-member"] = IntMember(
                "animation-track-offset-end-member",
                "OffsetEndIndex");
            data.members["animation-track-direction-member"] = new EnumMember
            {
                id = "animation-track-direction-member",
                projectId = "project-a",
                name = "Direction",
                kind = MemberKind.Enum,
                enumId = PlayDirectionEnumId,
                Selection = NeoMemberSelectionKind.Single,
                createdAt = "x",
                updatedAt = "x",
            };
            data.members["animation-frames-member"] = ListMember(
                "animation-frames-member",
                "Frames",
                "animation-frame-entry-member");
            data.members["animation-frame-entry-member"] = ClassMember(
                "animation-frame-entry-member",
                "Frame",
                frameClassId);
            data.members["animation-tracks-member"] = ListMember(
                "animation-tracks-member",
                "Tracks",
                "animation-track-entry-member");
            data.members["animation-track-entry-member"] = ClassMember(
                "animation-track-entry-member",
                "Track",
                trackClassId);
            data.members["animation-overrides-member"] = ClassMember(
                "animation-overrides-member",
                "Overrides",
                ObjectClassId);
            data.members["animation-child-overrides-member"] = ListMember(
                "animation-child-overrides-member",
                "ChildOverrides",
                "animation-child-override-entry-member");
            data.members["animation-child-override-entry-member"] = ClassMember(
                "animation-child-override-entry-member",
                "ChildOverride",
                childOverrideClassId);
            data.members["animation-selector-member"] = SelectorMember(
                "animation-selector-member",
                "Selector");
            data.members["animation-child-values-member"] = ClassMember(
                "animation-child-values-member",
                "Overrides",
                ObjectClassId);
            data.members["animation-track-selector-member"] = SelectorMember(
                "animation-track-selector-member",
                "Selector");
            data.members["animation-track-key-member"] = new StringMember
            {
                id = "animation-track-key-member",
                projectId = "project-a",
                name = "ClipKey",
                kind = MemberKind.String,
                Format = NeoStringFormatKind.Plain,
                createdAt = "x",
                updatedAt = "x",
            };

            ((ObjectMemberValue)data.values["shop-object"]).value!["Children"] =
                "shop-authored-children";
            data.values["shop-authored-children"] = ArrayValue(
                "shop-authored-children",
                "shop-authored-child");
            data.values["shop-authored-child"] = new ObjectMemberValue
            {
                id = "shop-authored-child",
                classId = ObjectClassId,
                value = new Dictionary<string, string>
                {
                    ["Position"] = "shop-authored-child-position",
                },
            };
            data.values["shop-authored-child-position"] = VectorValue(
                "shop-authored-child-position",
                1);

            data.values["parent-clip"] = ClipValue(
                clipClassId,
                "parent-clip",
                "parent-clip-fps",
                "parent-clip-duration",
                "parent-clip-frames",
                "parent-clip-tracks");
            data.values["parent-clip-fps"] = NumberValue("parent-clip-fps", 10);
            data.values["parent-clip-duration"] = NumberValue("parent-clip-duration", 1);
            data.values["parent-clip-frames"] = ArrayValue(
                "parent-clip-frames",
                "parent-frame-0");
            data.values["parent-clip-tracks"] = ArrayValue("parent-clip-tracks");
            data.values["parent-frame-0"] = new ObjectMemberValue
            {
                id = "parent-frame-0",
                classId = frameClassId,
                value = new Dictionary<string, string>
                {
                    ["Index"] = "parent-frame-0-index",
                    ["ChildOverrides"] = "parent-frame-0-child-overrides",
                },
            };
            data.values["parent-frame-0-index"] = NumberValue("parent-frame-0-index", 0);
            data.values["parent-frame-0-child-overrides"] = ArrayValue(
                "parent-frame-0-child-overrides",
                "parent-child-override");
            data.values["parent-child-override"] = new ObjectMemberValue
            {
                id = "parent-child-override",
                classId = childOverrideClassId,
                value = new Dictionary<string, string>
                {
                    ["Selector"] = "parent-child-lookup",
                    ["Overrides"] = "parent-child-values",
                },
            };
            data.values["parent-child-lookup"] = AnimationSelectorValue(
                "parent-child-lookup",
                "shop-authored-child");
            data.values["parent-child-values"] = new ObjectMemberValue
            {
                id = "parent-child-values",
                classId = ObjectClassId,
                value = new Dictionary<string, string>
                {
                    ["Position"] = "parent-child-position-override",
                },
            };
            data.values["parent-child-position-override"] = VectorValue(
                "parent-child-position-override",
                9);

            data.values["child-clip"] = ClipValue(
                clipClassId,
                "child-clip",
                "child-clip-fps",
                "child-clip-duration",
                "child-clip-frames",
                "child-clip-tracks");
            data.values["child-clip-fps"] = NumberValue("child-clip-fps", 10);
            data.values["child-clip-duration"] = NumberValue("child-clip-duration", 1);
            data.values["child-clip-frames"] = ArrayValue(
                "child-clip-frames",
                "child-frame-0");
            data.values["child-clip-tracks"] = ArrayValue("child-clip-tracks");
            data.values["child-frame-0"] = new ObjectMemberValue
            {
                id = "child-frame-0",
                classId = frameClassId,
                value = new Dictionary<string, string>
                {
                    ["Index"] = "child-frame-0-index",
                    ["Overrides"] = "child-frame-0-values",
                },
            };
            data.values["child-frame-0-index"] = NumberValue("child-frame-0-index", 0);
            data.values["child-frame-0-values"] = new ObjectMemberValue
            {
                id = "child-frame-0-values",
                classId = ObjectClassId,
                value = new Dictionary<string, string>
                {
                    ["Position"] = "child-position-override",
                },
            };
            data.values["child-position-override"] = VectorValue(
                "child-position-override",
                7);

            data.values["track-parent-clip"] = ClipValue(
                clipClassId,
                "track-parent-clip",
                "track-parent-fps",
                "track-parent-duration",
                "track-parent-frames",
                "track-parent-tracks");
            data.values["track-parent-fps"] = NumberValue("track-parent-fps", 10);
            data.values["track-parent-duration"] = NumberValue("track-parent-duration", 2);
            data.values["track-parent-frames"] = ArrayValue("track-parent-frames");
            data.values["track-parent-tracks"] = ArrayValue(
                "track-parent-tracks",
                "track-parent-child");
            data.values["track-parent-child"] = new ObjectMemberValue
            {
                id = "track-parent-child",
                classId = trackClassId,
                value = new Dictionary<string, string>
                {
                    ["Selector"] = "track-parent-child-lookup",
                    ["ClipKey"] = "track-parent-child-key",
                    ["StartFrame"] = "track-parent-child-start",
                },
            };
            data.values["track-parent-child-lookup"] = AnimationSelectorValue(
                "track-parent-child-lookup",
                "shop-authored-child");
            data.values["track-parent-child-key"] = new StringMemberValue
            {
                id = "track-parent-child-key",
                value = "ChildAnimate",
            };
            data.values["track-parent-child-start"] = NumberValue(
                "track-parent-child-start",
                1);
            return data;

            static ClassMember ClipMember(
                string id,
                string name,
                string classId,
                string valueId) => new()
                {
                    id = id,
                    projectId = "project-a",
                    name = name,
                    kind = MemberKind.Class,
                    DeclaredClassId = classId,
                    valueId = valueId,
                    Storage = NeoMemberStorage.Immutable,
                    createdAt = "x",
                    updatedAt = "x",
                };
            static IntMember IntMember(string id, string name) => new()
            {
                id = id,
                projectId = "project-a",
                name = name,
                kind = MemberKind.Int,
                createdAt = "x",
                updatedAt = "x",
            };
            static ListMember ListMember(string id, string name, string entryId) => new()
            {
                id = id,
                projectId = "project-a",
                name = name,
                kind = MemberKind.List,
                entryMemberId = entryId,
                createdAt = "x",
                updatedAt = "x",
            };
            static ClassMember ClassMember(string id, string name, string classId) => new()
            {
                id = id,
                projectId = "project-a",
                name = name,
                kind = MemberKind.Class,
                DeclaredClassId = classId,
                createdAt = "x",
                updatedAt = "x",
            };
            static DelegateMember SelectorMember(
                string id,
                string name) => new()
                {
                    id = id,
                    projectId = "project-a",
                    name = name,
                    kind = MemberKind.NSDelegate,
                    Requirement = NeoMemberRequirementKind.Required,
                    returnTypeInfo = new ClassTypeInfo
                    {
                        type = MemberKind.Class,
                        required = true,
                        classId = ObjectClassId,
                    },
                    argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                    createdAt = "x",
                    updatedAt = "x",
                };
            static ArrayMemberValue ArrayValue(string id, params string[] values) => new()
            {
                id = id,
                value = values,
            };
            static NumberMemberValue NumberValue(string id, double value) => new()
            {
                id = id,
                value = value,
            };
            static Vector3MemberValue VectorValue(string id, float x) => new()
            {
                id = id,
                value = new NeoVector3Value { x = x, y = 0, z = 0 },
            };
            static ObjectMemberValue ClipValue(
                string classId,
                string id,
                string fps,
                string duration,
                string frames,
                string tracks) => new()
                {
                    id = id,
                    classId = classId,
                    value = new Dictionary<string, string>
                    {
                        ["FPS"] = fps,
                        ["Duration"] = duration,
                        ["Frames"] = frames,
                        ["Tracks"] = tracks,
                    },
                };
        }

        private static ProjectData BuildClassBackedTileGridProjectData()
        {
            var data = BuildTileGridProjectData();
            data.metadata = new ProjectExportMetadata
            {
                schemaVersion = NeoProjectExportContract.CurrentSchemaVersion,
                projectId = "project-a",
                versionId = "version-relations",
            };
            data.classes[TileLayerLinkSystemBaseClassId] = new NeoSchemaClass
            {
                id = TileLayerLinkSystemBaseClassId,
                projectId = "project-a",
                name = "Neo Tile Layer Link",
                schema = new Dictionary<string, string>
                {
                    ["Tiles"] = "tile-layer-link-tiles-member",
                },
                Modifier = NeoClassModifierKind.Abstract,
                system = JObject.FromObject(new { worldKind = "tileLayerLink" }),
            };
            data.classes[ObjectLayerLinkSystemBaseClassId] = new NeoSchemaClass
            {
                id = ObjectLayerLinkSystemBaseClassId,
                projectId = "project-a",
                name = "Neo Object Layer Link",
                schema = new Dictionary<string, string>
                {
                    ["Objects"] = "object-layer-link-objects-member",
                },
                Modifier = NeoClassModifierKind.Abstract,
                system = JObject.FromObject(new { worldKind = "objectLayerLink" }),
            };
            data.classes[TileLayerLinkClassId].extendsClassId =
                TileLayerLinkSystemBaseClassId;
            data.classes[TileLayerLinkClassId].schema.Remove("TileLayer");
            data.classes[TileLayerLinkClassId].schema.Remove("Tiles");
            data.classes[ObjectLayerLinkClassId].extendsClassId =
                ObjectLayerLinkSystemBaseClassId;
            data.classes[ObjectLayerLinkClassId].schema.Remove("ObjectLayer");
            data.classes[ObjectLayerLinkClassId].schema.Remove("Objects");
            data.classes[BackgroundLayerClassId] = new NeoSchemaClass
            {
                id = BackgroundLayerClassId,
                projectId = "project-a",
                name = "Background Tile Layer",
                schema = new Dictionary<string, string>
                {
                    ["Name"] = "background-layer-name-member",
                    ["Description"] = "background-layer-description-member",
                },
                system = JObject.FromObject(new { worldKind = "tileLayer" }),
            };
            data.classes[ObjectsLayerClassId] = new NeoSchemaClass
            {
                id = ObjectsLayerClassId,
                projectId = "project-a",
                name = "Objects Layer",
                schema = new Dictionary<string, string>(),
                system = JObject.FromObject(new { worldKind = "objectLayer" }),
            };
            data.members["background-layer-name-member"] = new StringMember
            {
                id = "background-layer-name-member",
                projectId = "project-a",
                name = "Name",
                kind = MemberKind.String,
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase
                {
                    value = "Default Background",
                },
                createdAt = "x",
                updatedAt = "x",
            };
            data.members["background-layer-description-member"] = new StringMember
            {
                id = "background-layer-description-member",
                projectId = "project-a",
                name = "Description",
                kind = MemberKind.String,
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase
                {
                    value = "Default layer description",
                },
                createdAt = "x",
                updatedAt = "x",
            };
            data.internalRecordRelations = new Dictionary<string, InternalRecordRelation>
            {
                ["relation-grid-layer"] = Relation(
                    "relation-grid-layer",
                    InternalRecordRelationKinds.WorldGridTileLayer,
                    GridClassId,
                    BackgroundLayerClassId,
                    "a0"),
                ["relation-grid-import"] = Relation(
                    "relation-grid-import",
                    InternalRecordRelationKinds.WorldGridTileImport,
                    GridClassId,
                    TileClassId),
                ["relation-tile-compatible"] = Relation(
                    "relation-tile-compatible",
                    InternalRecordRelationKinds.WorldTileCompatibleLayer,
                    TileClassId,
                    BackgroundLayerClassId),
                ["relation-grid-object-layer"] = Relation(
                    "relation-grid-object-layer",
                    InternalRecordRelationKinds.WorldGridObjectLayer,
                    GridClassId,
                    ObjectsLayerClassId,
                    "b0"),
                ["relation-grid-object-import"] = Relation(
                    "relation-grid-object-import",
                    InternalRecordRelationKinds.WorldGridObjectImport,
                    GridClassId,
                    ObjectClassId),
                ["relation-object-compatible"] = Relation(
                    "relation-object-compatible",
                    InternalRecordRelationKinds.WorldObjectCompatibleLayer,
                    ObjectClassId,
                    ObjectsLayerClassId),
                ["relation-link-target"] = Relation(
                    "relation-link-target",
                    InternalRecordRelationKinds.WorldTileLayerLinkTarget,
                    TileLayerLinkClassId,
                    BackgroundLayerClassId),
                ["relation-object-link-target"] = Relation(
                    "relation-object-link-target",
                    InternalRecordRelationKinds.WorldObjectLayerLinkTarget,
                    ObjectLayerLinkClassId,
                    ObjectsLayerClassId),
            };

            var backgroundLink = (ObjectMemberValue)data.values["background-link"];
            backgroundLink.value!["layerClassId"] = BackgroundLayerClassId;
            backgroundLink.value["layerOverrideValueId"] = "background-layer-override";
            backgroundLink.value.Remove("TileLayer");
            data.values["background-layer-override"] = new ObjectMemberValue
            {
                id = "background-layer-override",
                classId = BackgroundLayerClassId,
                containerId = "background-link",
                value = new Dictionary<string, string>
                {
                    ["Name"] = "background-layer-override-name",
                },
            };
            data.values["background-layer-override-name"] = new StringMemberValue
            {
                id = "background-layer-override-name",
                value = "Override Background",
            };
            var objectsLink = (ObjectMemberValue)data.values["objects-link"];
            objectsLink.value!["layerClassId"] = ObjectsLayerClassId;
            objectsLink.value.Remove("ObjectLayer");
            var shopFloorLink = (ObjectMemberValue)data.values["shop-floor-link"];
            shopFloorLink.value!["layerClassId"] = BackgroundLayerClassId;
            shopFloorLink.value.Remove("TileLayer");
            ((ArrayMemberValue)data.values["background-link-tiles"]).value =
                new[] { "class-backed-placement" };
            data.values["class-backed-placement"] = new ObjectMemberValue
            {
                id = "class-backed-placement",
                classId = TileClassId,
                containerId = "background-link-tiles",
                value = new Dictionary<string, string>
                {
                    ["Cell"] = "class-backed-placement-cell",
                },
            };
            data.values["class-backed-placement-cell"] = new Vector2MemberValue
            {
                id = "class-backed-placement-cell",
                value = new NeoVector2Value { x = 2, y = 3 },
            };
            ((ArrayMemberValue)data.values["town-grid-children"]).value =
                new[] { "background-link", "objects-link", "blocked-path-link" };
            data.values["blocked-path-link"] = new ObjectMemberValue
            {
                id = "blocked-path-link",
                classId = TileLayerLinkClassId,
                value = new Dictionary<string, string>
                {
                    ["layerClassId"] = BackgroundLayerClassId,
                    ["Tiles"] = "blocked-path-tiles",
                },
            };
            data.values["blocked-path-tiles"] = new ArrayMemberValue
            {
                id = "blocked-path-tiles",
                value = new[] { "blocked-path-placement" },
            };
            data.values["blocked-path-placement"] = new ObjectMemberValue
            {
                id = "blocked-path-placement",
                classId = TileClassId,
                value = new Dictionary<string, string>
                {
                    ["Cell"] = "blocked-path-cell",
                },
            };
            data.values["blocked-path-cell"] = new Vector2MemberValue
            {
                id = "blocked-path-cell",
                value = new NeoVector2Value { x = 12, y = 13 },
            };
            return data;
        }

        private static ConstructorRecord ConfigureSparseListConstructor(
            NeoClient client,
            string constructorId,
            string classId,
            string listMemberId,
            string parameterName,
            string entryClassId)
        {
            var classes = (Dictionary<string, NeoSchemaClass>)client.classes;
            var members = (Dictionary<string, NeoCompose.Runtime.Json.Member>)client.members;
            var constructors = (Dictionary<string, ConstructorRecord>)client.constructors;
            // The parameter belongs to this concrete constructor. An inherited
            // list initializer must be an override in the same lexical class.
            if (!classes[classId].schema.ContainsValue(listMemberId))
            {
                var field = (ListMember)members[listMemberId].ShallowClone();
                field.extendsMemberId = listMemberId;
                field.id = constructorId + "-list";
                members[field.id] = field;
                classes[classId].schema[parameterName] = field.id;
                listMemberId = field.id;
            }
            ((ListMember)members[listMemberId]).defaultValue = new ArrayMemberValueBase
            {
                init = new InitializerBody { code = parameterName },
            };
            var constructor = new ConstructorRecord
            {
                id = constructorId,
                projectId = "project-a",
                classId = classId,
                argumentTypes = new[]
                {
                    new FunctionArgumentTypeInfo
                    {
                        name = parameterName,
                        type = MemberKind.List,
                        required = true,
                        entryTypeInfo = new ClassTypeInfo
                        {
                            type = MemberKind.Class,
                            required = true,
                            classId = entryClassId,
                        },
                    },
                },
            };
            ((ListMember)members[listMemberId]).defaultValue!.init!.compiled = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[] {
                    new Variable { id = "__this__", typeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = classId } },
                    new Variable { id = "__root__", typeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = "__root__" } },
                    new Variable { id = "__arg_0__", typeInfo = constructor.argumentTypes[0] } },
                typeInfo = new CollectionTypeInfo
                {
                    type = MemberKind.List,
                    required = true,
                    entryTypeInfo = constructor.argumentTypes[0].entryTypeInfo
                },
                instructions = new Instruction[] { new ReturnInstruction {
                    type = InstructionKind.Return,
                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__arg_0__" } } },
            };
            constructor.action = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = ((ListMember)members[listMemberId]).defaultValue!.init!.compiled!.parameters,
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = Array.Empty<Instruction>(),
            };
            constructors[constructor.id] = constructor;
            classes[classId].constructorIds = new[] { constructor.id };
            client.InvalidateSchemaResolutionCaches();
            return constructor;
        }

        private static void ConfigureObjectPlacementFootprint(
            ProjectData data,
            Vector2Int visualSize,
            params Vector2Int[] placementCells)
        {
            ConfigureObjectPlacementFootprint(
                data,
                "shop-1",
                visualSize,
                placementCells);
        }

        private static void ConfigureObjectPlacementFootprint(
            ProjectData data,
            string objectValueId,
            Vector2Int visualSize,
            params Vector2Int[] placementCells)
        {
            data.classes[ObjectClassId].schema["Size"] = "object-size-member";
            data.members["object-size-member"] = new Vector3Member
            {
                id = "object-size-member",
                projectId = "project-a",
                name = "Size",
                kind = MemberKind.Vector3,
            };
            string sizeValueId = $"{objectValueId}-size";
            ((ObjectMemberValue)data.values[objectValueId]).value!["Size"] = sizeValueId;
            data.values[sizeValueId] = new Vector3MemberValue
            {
                id = sizeValueId,
                value = new NeoVector3Value
                {
                    x = visualSize.x,
                    y = visualSize.y,
                    z = 0,
                },
            };
            SetPlacementTiles(data, objectValueId, placementCells);
        }

        /// <summary>
        /// Replaces an object's PlacementTiles. An object without placement tiles
        /// reserves no cells, so fixture objects that are queried or moved by cell
        /// carry an origin tile.
        /// </summary>
        private static void SetPlacementTiles(
            ProjectData data,
            string objectValueId,
            params Vector2Int[] placementCells)
        {
            string placementTilesValueId = $"{objectValueId}-placement-tiles";
            if (data.values.TryGetValue(placementTilesValueId, out var previous))
            {
                for (int index = 0; index < ((ArrayMemberValue)previous).value!.Length; index += 1)
                {
                    data.values.Remove($"{objectValueId}-placement-{index}");
                    data.values.Remove($"{objectValueId}-placement-cell-{index}");
                }
            }
            ((ObjectMemberValue)data.values[objectValueId]).value!["PlacementTiles"] =
                placementTilesValueId;

            var placementValueIds = new string[placementCells.Length];
            for (int index = 0; index < placementCells.Length; index += 1)
            {
                string placementValueId = $"{objectValueId}-placement-{index}";
                string cellValueId = $"{objectValueId}-placement-cell-{index}";
                placementValueIds[index] = placementValueId;
                data.values[placementValueId] = new ObjectMemberValue
                {
                    id = placementValueId,
                    classId = PlacementTileClassId,
                    containerId = placementTilesValueId,
                    value = new Dictionary<string, string>
                    {
                        ["Cell"] = cellValueId,
                    },
                };
                data.values[cellValueId] = new Vector2MemberValue
                {
                    id = cellValueId,
                    value = new NeoVector2Value
                    {
                        x = placementCells[index].x,
                        y = placementCells[index].y,
                    },
                };
            }
            data.values[placementTilesValueId] = new ArrayMemberValue
            {
                id = placementTilesValueId,
                value = placementValueIds,
            };
        }

        private static InternalRecordRelation Relation(
            string id,
            string kind,
            string sourceClassId,
            string targetClassId,
            string? orderKey = null)
        {
            return new InternalRecordRelation
            {
                id = id,
                projectId = "project-a",
                relationKind = kind,
                sourceRecordKind = "class",
                sourceRecordId = sourceClassId,
                targetRecordKind = "class",
                targetRecordId = targetClassId,
                orderKey = orderKey,
                createdAt = "2026-01-01T00:00:00.000Z",
                updatedAt = "2026-01-01T00:00:00.000Z",
            };
        }

        private static Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            BuildClassBackedReadOnlyFactories(Sprite? tileSprite = null)
        {
            return new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestTile(resolvedClient, node) { Sprite = tileSprite }),
                [OtherTileClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestOtherTile(resolvedClient, node)),
                [ObjectClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestComposedObject(resolvedClient, node)),
                [TileLayerLinkClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestTileLayerLink(resolvedClient, node)),
                [ObjectLayerLinkClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestObjectLayerLink(resolvedClient, node)),
                [BackgroundLayerClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestAuthoredTileLayer(resolvedClient, node)),
                [ObjectsLayerClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestAuthoredObjectLayer(resolvedClient, node)),
            };
        }

        private static Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>
            BuildClassBackedWritableFactories()
        {
            return new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>
            {
                [ObjectClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestComposedObject(
                            resolvedClient,
                            node,
                            isReadOnly: false)),
                [BackgroundLayerClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestAuthoredTileLayer(
                            resolvedClient,
                            node,
                            isReadOnly: false)),
                [ObjectsLayerClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestAuthoredObjectLayer(
                            resolvedClient,
                            node,
                            isReadOnly: false)),
                [TileLayerLinkClassId] = (resolvedClient, node) =>
                    NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                        resolvedClient,
                        node,
                        () => new TestTileLayerLink(
                            resolvedClient,
                            node,
                            isReadOnly: false)),
            };
        }

        /// <summary>
        /// Values-native world fixture: the grid value's "Children" ordered
        /// list carries a (empty) direct tile layer link plus an object layer
        /// link whose placed object "shop-1" (at 10,20) carries a
        /// TileLayerLink child "shop-floor-link" projecting "floor-local"
        /// (local cell -1,2 -> grid cell 9,22) into "background-layer".
        /// </summary>
        private static ProjectData BuildTileGridProjectData()
        {
            var rootClass = new NeoSchemaClass
            {
                id = "root-class",
                projectId = "project-a",
                name = "Root",
                schema = new Dictionary<string, string>(),
            };
            var gridClass = new NeoSchemaClass
            {
                id = GridClassId,
                projectId = "project-a",
                name = "Grid",
                schema = new Dictionary<string, string>
                {
                    ["Children"] = "grid-children-member",
                },
                system = JObject.FromObject(new { worldKind = "tileGrid" }),
            };
            var tileClass = new NeoSchemaClass
            {
                id = TileClassId,
                projectId = "project-a",
                name = "Tile",
                extendsClassId = BaseTileClassId,
                schema = new Dictionary<string, string>(),
            };
            var objectClass = new NeoSchemaClass
            {
                id = ObjectClassId,
                projectId = "project-a",
                name = "Object",
                schema = new Dictionary<string, string>
                {
                    ["Position"] = "object-position-member",
                    // The renderer tells a visibility write apart from every
                    // other member write by schema key, so the fixture carries
                    // NeoObjectBase.Enabled as a real member rather than only
                    // as a property on the test double.
                    ["Enabled"] = "object-enabled-member",
                    ["Children"] = "object-children-member",
                    ["PlacementTiles"] = "object-placement-tiles-member",
                },
                system = JObject.FromObject(new { worldKind = "object" }),
            };
            var placementTileClass = new NeoSchemaClass
            {
                id = PlacementTileClassId,
                projectId = "project-a",
                name = "Placement Tile",
                schema = new Dictionary<string, string> { ["Cell"] = "object-placement-cell-member" },
                system = JObject.FromObject(new { worldKind = "placementTile" }),
            };
            var tileLayerLinkClass = new NeoSchemaClass
            {
                id = TileLayerLinkClassId,
                projectId = "project-a",
                name = "Tile Layer Link",
                schema = new Dictionary<string, string>
                {
                    ["TileLayer"] = "tile-layer-link-layer-member",
                    ["Tiles"] = "tile-layer-link-tiles-member",
                },
            };
            var objectLayerLinkClass = new NeoSchemaClass
            {
                id = ObjectLayerLinkClassId,
                projectId = "project-a",
                name = "Object Layer Link",
                schema = new Dictionary<string, string>
                {
                    ["ObjectLayer"] = "object-layer-link-layer-member",
                    ["Objects"] = "object-layer-link-objects-member",
                },
            };
            var baseTileClass = new NeoSchemaClass
            {
                id = BaseTileClassId,
                projectId = "project-a",
                name = "Base Tile",
                schema = new Dictionary<string, string>
                {
                    ["Cell"] = "tile-instance-cell-member",
                },
                system = JObject.FromObject(new { worldKind = "tile" }),
            };
            var subTileClass = new NeoSchemaClass
            {
                id = SubTileClassId,
                projectId = "project-a",
                name = "Sub Tile",
                extendsClassId = BaseTileClassId,
                schema = new Dictionary<string, string>(),
            };
            var otherTileClass = new NeoSchemaClass
            {
                id = OtherTileClassId,
                projectId = "project-a",
                name = "Other Tile",
                extendsClassId = BaseTileClassId,
                schema = new Dictionary<string, string>(),
            };
            var data = new ProjectData
            {
                project = new Project
                {
                    id = "project-a",
                    _id = "project-a",
                    name = "World Test",
                    rootAssetsMemberId = "root-assets",
                    rootSaveFileMemberId = "root-save",
                    rootSessionMemberId = "root-session",
                },
                members = new Dictionary<string, NeoCompose.Runtime.Json.Member>
                {
                    ["root-assets"] = RootMember("root-assets", "root-assets-value", rootClass.id),
                    ["root-save"] = RootMember("root-save", "root-save-value", rootClass.id),
                    ["root-session"] = RootMember("root-session", "root-session-value", rootClass.id),
                    ["grid-children-member"] = new ListMember
                    {
                        id = "grid-children-member",
                        projectId = "project-a",
                        name = "Children",
                        kind = MemberKind.List,
                        entryMemberId = "grid-child-entry-member",
                    },
                    ["grid-child-entry-member"] = new ClassMember
                    {
                        id = "grid-child-entry-member",
                        projectId = "project-a",
                        name = "Child",
                        kind = MemberKind.Class,
                        DeclaredClassId = TileLayerLinkClassId,
                    },
                    ["object-position-member"] = new Vector3Member
                    {
                        id = "object-position-member",
                        projectId = "project-a",
                        name = "Position",
                        kind = MemberKind.Vector3,
                    },
                    ["object-enabled-member"] = new BoolMember
                    {
                        id = "object-enabled-member",
                        projectId = "project-a",
                        name = "Enabled",
                        kind = MemberKind.Bool,
                        defaultValue = new BoolMemberValueBase { value = true },
                    },
                    ["object-children-member"] = new ListMember
                    {
                        id = "object-children-member",
                        projectId = "project-a",
                        name = "Children",
                        kind = MemberKind.List,
                        entryMemberId = "grid-child-entry-member",
                    },
                    ["object-placement-tiles-member"] = new ListMember
                    {
                        id = "object-placement-tiles-member",
                        projectId = "project-a",
                        name = "PlacementTiles",
                        kind = MemberKind.List,
                        entryMemberId = "object-placement-tile-entry-member",
                    },
                    ["object-placement-tile-entry-member"] = new ClassMember
                    {
                        id = "object-placement-tile-entry-member",
                        projectId = "project-a",
                        name = "PlacementTile",
                        kind = MemberKind.Class,
                        DeclaredClassId = PlacementTileClassId,
                    },
                    ["object-placement-cell-member"] = new Vector2IntMember
                    {
                        id = "object-placement-cell-member",
                        projectId = "project-a",
                        name = "Cell",
                        kind = MemberKind.Vector2Int,
                    },
                    ["tile-instance-cell-member"] = new Vector2IntMember
                    {
                        id = "tile-instance-cell-member",
                        projectId = "project-a",
                        name = "Cell",
                        kind = MemberKind.Vector2Int,
                    },
                    ["tile-layer-link-layer-member"] = new LookupMember
                    {
                        id = "tile-layer-link-layer-member",
                        projectId = "project-a",
                        name = "TileLayer",
                        kind = MemberKind.Lookup,
                        collectionMemberId = "grid-children-member",
                    },
                    ["tile-layer-link-tiles-member"] = new ListMember
                    {
                        id = "tile-layer-link-tiles-member",
                        projectId = "project-a",
                        name = "Tiles",
                        kind = MemberKind.List,
                        entryMemberId = "tile-layer-link-tile-entry-member",
                        Storage = NeoMemberStorage.Save,
                    },
                    ["tile-layer-link-tile-entry-member"] = new ClassMember
                    {
                        id = "tile-layer-link-tile-entry-member",
                        projectId = "project-a",
                        name = "Tile",
                        kind = MemberKind.Class,
                        DeclaredClassId = BaseTileClassId,
                    },
                    ["object-layer-link-layer-member"] = new LookupMember
                    {
                        id = "object-layer-link-layer-member",
                        projectId = "project-a",
                        name = "ObjectLayer",
                        kind = MemberKind.Lookup,
                        collectionMemberId = "grid-children-member",
                    },
                    ["object-layer-link-objects-member"] = new ListMember
                    {
                        id = "object-layer-link-objects-member",
                        projectId = "project-a",
                        name = "Objects",
                        kind = MemberKind.List,
                        entryMemberId = "object-layer-link-object-entry-member",
                        ListKind = NeoListKind.Unordered,
                    },
                    ["object-layer-link-object-entry-member"] = new ClassMember
                    {
                        id = "object-layer-link-object-entry-member",
                        projectId = "project-a",
                        name = "Object",
                        kind = MemberKind.Class,
                        DeclaredClassId = ObjectClassId,
                    },
                },
                values = new Dictionary<string, MemberValue>
                {
                    ["root-assets-value"] = ObjectValue("root-assets-value", rootClass.id),
                    ["root-save-value"] = ObjectValue("root-save-value", rootClass.id),
                    ["root-session-value"] = ObjectValue("root-session-value", rootClass.id),
                    ["floor-tile"] = ObjectValue("floor-tile", TileClassId),
                    ["base-tile"] = ObjectValue("base-tile", BaseTileClassId),
                    // A SECOND placement value of the SAME tile class. Smart
                    // tile `This` is definition identity, so these two must see
                    // each other even though the renderer caches one TileBase
                    // per placement value id.
                    ["base-tile-twin"] = ObjectValue("base-tile-twin", BaseTileClassId),
                    ["sub-tile"] = ObjectValue("sub-tile", SubTileClassId),
                    ["other-tile"] = ObjectValue("other-tile", OtherTileClassId),
                    ["shop-object"] = ObjectValue("shop-object", ObjectClassId),
                    ["town-grid"] = new ObjectMemberValue
                    {
                        id = "town-grid",
                        classId = GridClassId,
                        value = new Dictionary<string, string>
                        {
                            ["Children"] = "town-grid-children",
                        },
                    },
                    ["town-grid-children"] = new ArrayMemberValue
                    {
                        id = "town-grid-children",
                        value = new[] { "background-link", "objects-link" },
                    },
                    ["background-link"] = new ObjectMemberValue
                    {
                        id = "background-link",
                        classId = TileLayerLinkClassId,
                        value = new Dictionary<string, string>
                        {
                            ["TileLayer"] = "background-link-layer",
                            ["Tiles"] = "background-link-tiles",
                        },
                    },
                    ["background-link-layer"] = new ArrayMemberValue
                    {
                        id = "background-link-layer",
                        value = new[] { "background-layer" },
                    },
                    ["background-link-tiles"] = new ArrayMemberValue
                    {
                        id = "background-link-tiles",
                        value = System.Array.Empty<string>(),
                    },
                    ["objects-link"] = new ObjectMemberValue
                    {
                        id = "objects-link",
                        classId = ObjectLayerLinkClassId,
                        value = new Dictionary<string, string>
                        {
                            ["ObjectLayer"] = "objects-link-layer",
                            ["Objects"] = "objects-link-objects",
                        },
                    },
                    ["objects-link-layer"] = new ArrayMemberValue
                    {
                        id = "objects-link-layer",
                        value = new[] { "object-layer" },
                    },
                    ["objects-link-objects"] = new ArrayMemberValue
                    {
                        id = "objects-link-objects",
                        value = System.Array.Empty<string>(),
                    },
                    // Membership by join: shop-1 carries the Objects list
                    // value id as its containerId.
                    ["shop-1"] = new ObjectMemberValue
                    {
                        id = "shop-1",
                        classId = ObjectClassId,
                        containerId = "objects-link-objects",
                        value = new Dictionary<string, string>
                        {
                            ["Position"] = "shop-1-position",
                            ["Children"] = "shop-1-children",
                        },
                    },
                    ["shop-1-position"] = new Vector3MemberValue
                    {
                        id = "shop-1-position",
                        value = new NeoVector3Value { x = 10, y = 20, z = 0 },
                    },
                    ["shop-1-children"] = new ArrayMemberValue
                    {
                        id = "shop-1-children",
                        value = new[] { "shop-floor-link" },
                    },
                    ["shop-floor-link"] = new ObjectMemberValue
                    {
                        id = "shop-floor-link",
                        classId = TileLayerLinkClassId,
                        value = new Dictionary<string, string>
                        {
                            ["TileLayer"] = "shop-floor-link-layer",
                            ["Tiles"] = "shop-floor-link-tiles",
                        },
                    },
                    ["shop-floor-link-layer"] = new ArrayMemberValue
                    {
                        id = "shop-floor-link-layer",
                        value = new[] { "background-layer" },
                    },
                    ["shop-floor-link-tiles"] = new ArrayMemberValue
                    {
                        id = "shop-floor-link-tiles",
                        value = new[] { "floor-local" },
                    },
                    ["floor-local"] = new ObjectMemberValue
                    {
                        id = "floor-local",
                        classId = TileClassId,
                        value = new Dictionary<string, string>
                        {
                            ["Cell"] = "floor-local-cell",
                        },
                    },
                    ["floor-local-cell"] = new Vector2MemberValue
                    {
                        id = "floor-local-cell",
                        value = new NeoVector2Value { x = -1, y = 2 },
                    },
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [GridClassId] = gridClass,
                    [TileClassId] = tileClass,
                    [ObjectClassId] = objectClass,
                    [PlacementTileClassId] = placementTileClass,
                    [TileLayerLinkClassId] = tileLayerLinkClass,
                    [ObjectLayerLinkClassId] = objectLayerLinkClass,
                    [BaseTileClassId] = baseTileClass,
                    [SubTileClassId] = subTileClass,
                    [OtherTileClassId] = otherTileClass,
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot();
            SetPlacementTiles(data, "shop-object", Vector2Int.zero);
            SetPlacementTiles(data, "shop-1", Vector2Int.zero);
            return data;
        }

        private static ClassMember RootMember(
            string id,
            string valueId,
            string classId)
        {
            return new ClassMember
            {
                id = id,
                projectId = "project-a",
                name = id,
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                valueId = valueId,
                DeclaredClassId = classId,
            };
        }

        private static ObjectMemberValue ObjectValue(string id, string classId)
        {
            return new ObjectMemberValue
            {
                id = id,
                classId = classId,
                value = new Dictionary<string, string>(),
            };
        }
    }
}
