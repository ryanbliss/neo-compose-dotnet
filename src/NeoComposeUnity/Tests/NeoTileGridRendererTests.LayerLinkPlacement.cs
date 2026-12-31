// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;
using UnityEngine;

namespace NeoCompose.Tests
{
    public partial class NeoTileGridRendererTests
    {
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void ScriptTrySetReplacesARangeCell(bool defaultCell, bool shared)
        {
            var data = BuildClassBackedTileGridProjectData();
            AddPlacementResultSchema(data);
            data.classes[OtherTileClassId].extendsClassId = TileClassId;
            if (defaultCell)
                ((Vector2IntMember)data.members["tile-instance-cell-member"]).defaultValue =
                    new Vector2MemberValueBase { value = new NeoVector2Value() };
            var row = (ObjectMemberValue)data.values["class-backed-placement"];
            row.tileSize = new[] { 64, 64 };
            row.classId = OtherTileClassId;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var index = grid.LookupCache.TileRanges(BackgroundLayerClassId);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            var link = new TestTileLayerLink(client, (NeoMemberClass)NeoMember.CreateWritable(client,
                new ClassMember { id = "link", kind = MemberKind.Class, DeclaredClassId = TileLayerLinkClassId },
                "background-link", NeoValueOwnership.Save), false);
            var cell = new Vector2Int(11, 12);
            var entry = new TestTile(client, NeoGeneratedTypesSupport.CreateWritableClassValue(client, TileClassId, Array.Empty<NeoGeneratedConstructorValue>()), false);
            var original = (ObjectMemberValue)client.ResolveValueRow(entry.valueId!)!;
            string? vector = original.StoredFieldId("Cell", expand: false);
            if (shared)
            {
                Assert.NotNull(vector);
                client.SetWritableValue(NeoValueOwnership.Session, new ObjectMemberValue
                {
                    id = "second-parent",
                    classId = TileClassId,
                    value = new Dictionary<string, string> { { "Cell", vector! } },
                });
            }
            var changes = new List<Vector2Int>();
            using var sub = grid.OnChanged(args => changes.AddRange(args.TileLayers.Single().ChangedCells));
            Assert.IsTrue(NeoLayerLinkRuntime.TryInvoke(NeoLayerLinkRuntime.TrySetId, link, new object?[] { cell, entry }, ctx, out _));
            Assert.AreEqual(NeoTileRange.CellId("background-link", cell), entry.valueId);
            CollectionAssert.AreEqual(new[] { cell }, changes);
            if (shared)
            {
                Assert.IsInstanceOf<Vector2MemberValue>(client.ResolveValueRow(vector!));
                Assert.AreNotSame(index, grid.LookupCache.TileRanges(BackgroundLayerClassId));
            }
            else
                Assert.AreSame(index, grid.LookupCache.TileRanges(BackgroundLayerClassId));
        }

        [Test]
        public void LayerLinkPlacementUsesEffectiveCollectionStorage(
            [Values(false, true)] bool tile, [Values(false, true)] bool native,
            [Values(NeoMemberStorage.Save, NeoMemberStorage.Session, NeoMemberStorage.Immutable, NeoMemberStorage.Inherit)] NeoMemberStorage storage)
        {
            ProjectData data = BuildClassBackedTileGridProjectData();
            if (native)
                AddPlacementResultSchema(data);
            string classId = tile ? TileLayerLinkClassId : ObjectLayerLinkClassId;
            string memberId = tile ? "tile-layer-link-tiles-member" : "object-layer-link-objects-member";
            string key = tile ? "Tiles" : "Objects";
            string linkId = tile ? "background-link" : "objects-link";
            var inherited = (ListMember)data.members[memberId];
            inherited.Storage = NeoMemberStorage.Immutable;
            var field = (ListMember)inherited.ShallowClone();
            field.id = "placement-storage-override";
            field.extendsMemberId = inherited.id;
            field.Storage = storage;
            field.ListKind = NeoListKind.Unordered;
            data.members[field.id] = field;
            data.classes[classId].schema[key] = field.id;
            data.classes[classId].allowedStorage = NeoMemberStorage.Immutable;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var node = (NeoMemberClass)NeoMember.Create(client,
                new ClassMember { id = "asset-link-view", kind = MemberKind.Class, DeclaredClassId = classId }, linkId);
            NeoGeneratedClassValue entry = tile
                ? new TestTile(client, NeoGeneratedTypesSupport.CreateWritableClassValue(client, TileClassId, Array.Empty<NeoGeneratedConstructorValue>()), false)
                : ClonePlacementObject(client);
            string entryId = entry.valueId!;
            var cell = new Vector2Int(80, 90);
            var tileLink = tile ? new TestTileLayerLink(client, node) : null;
            var objectLink = tile ? null : new TestObjectLayerLink(client, node);
            NeoGeneratedClassValue link = tile ? tileLink! : objectLink!;
            Assert.IsTrue(link.IsReadOnly, "The immutable link wrapper does not determine its collection's storage.");
            Assert.AreEqual(NeoValueOwnership.Asset, link.ValueOwnership);
            void Place()
            {
                if (native)
                {
                    var context = client.CreateGetterContext(NeoValueOwnership.Asset);
                    object? receiver = NSGetterEvaluator.EvaluatePointer(new ReferencePointer
                    {
                        type = PointerKind.Reference,
                        valueId = linkId,
                    }, new NeoScriptScope(0), context);
                    Assert.IsTrue(NeoLayerLinkRuntime.TryInvoke(tile ? NeoLayerLinkRuntime.TrySetId : NeoLayerLinkRuntime.TrySpawnId,
                        receiver, new object?[] { cell, entry }, context, out object? result));
                    Assert.IsNotNull(result);
                }
                else
                {
                    var result = tile ? tileLink!.TrySet(cell, entry) : objectLink!.TrySpawn(cell, entry);
                    Assert.IsTrue(result.Ok, result.Message);
                }
            }

            if (storage == NeoMemberStorage.Immutable || storage == NeoMemberStorage.Inherit)
            {
                Assert.Throws<InvalidOperationException>(() => Place());
                Assert.IsNull(client.ResolveValueRow(entryId)!.containerId);
                Assert.AreEqual(NeoValueOwnership.Session, entry.ValueOwnership);
                Assert.IsEmpty(client.saveValues);
                return;
            }

            var writable = native ? null : link.WritableBackingNode;
            Place();
            if (writable is not null)
            {
                Assert.That(client.TryGetNode(writable.RegistryKey, out var current), Is.True);
                Assert.That(current, Is.SameAs(writable),
                    "A fresh writable view per placement leaves another holder on the shared list.");
            }
            NeoValueOwnership expected = storage == NeoMemberStorage.Save ? NeoValueOwnership.Save : NeoValueOwnership.Session;
            Assert.AreEqual(expected, entry.ValueOwnership);
            Assert.IsTrue(client.TryGetValue(expected, entryId, out ObjectMemberValue? placed));
            Assert.AreEqual(tile ? "background-link-tiles" : "objects-link-objects", placed!.containerId);
            Assert.IsFalse(data.values.ContainsKey(entryId), "Placement must preserve authored values.");
            if (tile)
            {
                Assert.IsTrue(grid.BuildTileLayerRecords(BackgroundLayerClassId).Ranges!.ById.ContainsKey(entryId));
                Assert.AreEqual(NeoTileRange.CellId(linkId, cell), entry.valueId);
                Assert.AreEqual(entry.valueId, tileLink!.GetTile(cell)?.valueId);
            }
            else
                Assert.IsTrue(grid.BuildObjectLayerRecords(ObjectsLayerClassId, null).Any(row => row.InstanceId == entryId));
        }

        [Test]
        public void LayerLinkSpawnRetainsPlacementGraphAcrossInsertions()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var primitive = grid.LookupCache.Primitive;
            _ = primitive.LookupCache.ObjectRecords(ObjectsLayerClassId);
            var link = WritableObjectLink(client, "objects-link");
            for (int i = 0; i < 5; i++)
            {
                var entry = ClonePlacementObject(client);
                var before = primitive.PlacementGraph;
                var outcome = link.TrySpawn(new Vector2Int(50 + i * 10, 60), entry);
                Assert.IsTrue(outcome.Ok, outcome.Message);
                Assert.AreSame(before, primitive.PlacementGraph);
                var ids = before.Ordered.Select(node => node.Row.id).ToArray();
                var offsets = before.Ordered.Select(node => node.Offset).ToArray();
                var parents = before.Ordered.Select(node => node.Parent?.Row.id).ToArray();
                var dependencies = before.Dependencies.ToArray();
                primitive.ForgetPlacementGraph();
                var rebuilt = primitive.PlacementGraph;
                CollectionAssert.AreEqual(ids, rebuilt.Ordered.Select(node => node.Row.id));
                CollectionAssert.AreEqual(offsets, rebuilt.Ordered.Select(node => node.Offset));
                CollectionAssert.AreEqual(parents, rebuilt.Ordered.Select(node => node.Parent?.Row.id));
                CollectionAssert.AreEquivalent(dependencies, rebuilt.Dependencies);
            }
        }

        [Test]
        public void LayerLinkSpawnValidatesSiblingContentAndWritesToTheCalledLink()
        {
            ProjectData data = BuildClassBackedTileGridProjectData();
            data.values["second-link"] = new ObjectMemberValue
            {
                id = "second-link",
                classId = ObjectLayerLinkClassId,
                value = new Dictionary<string, string> { ["Objects"] = "second-objects" }
            };
            data.values["second-objects"] = new ArrayMemberValue { id = "second-objects", value = Array.Empty<string>() };
            var children = (ArrayMemberValue)data.values["town-grid-children"];
            children.value = children.value!.Concat(new[] { "second-link" }).ToArray();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var link = WritableObjectLink(client, "second-link");
            NeoGeneratedClassValue entry = ClonePlacementObject(client);
            string id = entry.valueId!;
            var before = (ObjectMemberValue)client.CloneRowForWrite(client.ResolveValueRow(id)!);
            Vector2Int occupied = primitive.BuildObjectLayerRecords(ObjectsLayerClassId, null)[0].Footprint[0];

            NeoPlacementOutcome blocked = link.TrySpawn(occupied, entry);

            Assert.That(blocked.Ok, Is.False);
            Assert.That(blocked.ErrorCode, Is.EqualTo("tile-grid-object-cell-occupied"));
            Assert.That(((ObjectMemberValue)client.ResolveValueRow(id)!).value, Is.EquivalentTo(before.value));
            Assert.That(client.ResolveValueRow(id)!.containerId, Is.Null);
            NeoPlacementOutcome placed = link.TrySpawn(new Vector2Int(50, 60), entry);
            Assert.That(placed.Ok, Is.True, placed.Message);
            Assert.That(client.ResolveValueRow(id)!.containerId, Is.EqualTo("second-objects"));
            Assert.That(primitive.BuildObjectLayerRecords(ObjectsLayerClassId, null).Single(item => item.InstanceId == id).Cell,
                Is.EqualTo(new Vector2Int(50, 60)));
        }

        [TestCase(16777217)]
        [TestCase(int.MaxValue - 10)]
        public void LayerLinkSpawnPreservesIntegerCellPrecision(int x)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var link = WritableObjectLink(client, "objects-link");
            var entry = ClonePlacementObject(client);
            var cell = new Vector2Int(x, 1000);
            var result = link.TrySpawn(cell, entry);
            Assert.That(result.Ok, Is.True, result.Message);
            Assert.That(grid.BuildObjectLayerRecords(ObjectsLayerClassId, null).Single(row => row.InstanceId == entry.valueId).Cell, Is.EqualTo(cell));
            Assert.That(link.TrySpawn(cell, ClonePlacementObject(client)).Ok, Is.False);
        }

        [Test]
        public void DetachedLayerLinkSpawnChecksOnlyItsOwnFootprints()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var node = NeoGeneratedTypesSupport.CreateWritableClassValue(client, ObjectLayerLinkClassId, Array.Empty<NeoGeneratedConstructorValue>());
            var link = new TestObjectLayerLink(client, node, false);
            NeoGeneratedClassValue first = ClonePlacementObject(client);
            NeoGeneratedClassValue second = ClonePlacementObject(client);
            NeoPlacementOutcome placed = link.TrySpawn(new Vector2Int(10, 20), first);
            Assert.That(placed.Ok, Is.True, placed.Message);
            NeoPlacementOutcome blocked = link.TrySpawn(new Vector2Int(10, 20), second);
            Assert.That(blocked.Ok, Is.False);
            Assert.That(blocked.ErrorCode, Is.EqualTo("tile-grid-object-cell-occupied"));
            Assert.That(second.ValueOwnership, Is.EqualTo(NeoValueOwnership.Session));
            Assert.That(client.ResolveValueRow(second.valueId!)!.containerId, Is.Null);
            Assert.That(link.TrySpawn(new Vector2Int(70, 80), second).Ok, Is.True);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CarriedTileLinkTrySetUsesGridCoordinatesAndReplacesItsOwnTile(bool rectangle)
        {
            var data = BuildClassBackedTileGridProjectData();
            if (rectangle)
            {
                ((ObjectMemberValue)data.values["floor-local"]).tileSize = new[] { 2, 1 };
                ((Vector2MemberValue)data.values["class-backed-placement-cell"]).value = new NeoVector2Value { x = 9, y = 22 };
                data.values["class-backed-placement"].updatedAt = new NeoTimestamp(500);
                data.values["floor-local"].updatedAt = new NeoTimestamp(900);
                ((ObjectMemberValue)data.values["floor-local"]).tilePlacedAt = 100;
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var linkNode = (NeoMemberClass)NeoMember.CreateWritable(client,
                new ClassMember { id = "test-tile-link-member", kind = MemberKind.Class, DeclaredClassId = TileLayerLinkClassId },
                "shop-floor-link", NeoValueOwnership.Save);
            var link = new TestTileLayerLink(client, linkNode, false);
            var cell = new Vector2Int(9, 22);
            var before = primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, cell);
            Assert.True(before.Any(row => row.SourceTileLayerLinkId == "shop-floor-link"));
            void SessionEdit(Vector2Int at, string? type)
            {
                var range = primitive.LookupCache.TileRanges(BackgroundLayerClassId)!.ById["floor-local"];
                var plan = new NeoWritePlan(client);
                client.StageTileCell(plan, NeoValueOwnership.Session, range, at, type);
                plan.Commit();
            }
            if (rectangle)
            {
                Assert.AreEqual("background-link", before.Last().SourceTileLayerLinkId);
                SessionEdit(cell + Vector2Int.right, TileClassId);
            }
            var tileNode = NeoGeneratedTypesSupport.CreateWritableClassValue(client, TileClassId, Array.Empty<NeoGeneratedConstructorValue>());
            var tile = new TestTile(client, tileNode, false);
            NeoPlacementOutcome result = link.TrySet(cell, tile);
            Assert.That(result.Ok, Is.True, result.Message);
            Assert.AreEqual(NeoTileRange.CellId("shop-floor-link", new Vector2Int(-1, 2)), tile.valueId);
            var placed = primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, cell).Single(row => row.PlacementValueId == tile.valueId);
            Assert.AreEqual(tile.valueId, primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, cell).Last().PlacementValueId);
            Assert.That(placed.Cell, Is.EqualTo(cell));
            Assert.That(placed.SourceTileLayerLinkId, Is.EqualTo("shop-floor-link"));
            Assert.That(link.GetTile(cell)?.valueId, Is.EqualTo(tile.valueId), "A carried link query uses the same grid cell as TrySet.");
            Assert.That(primitive.BuildTileLayerRecords(BackgroundLayerClassId).Records.Any(row => row.PlacementValueId == "floor-local"), Is.False);
            var value = (ObjectMemberValue)client.ResolveValueRow(tile.valueId!)!;
            var local = (Vector2MemberValue)client.ResolveClassChildRow(value, "Cell")!;
            Assert.That(local.value!.x, Is.EqualTo(-1));
            Assert.That(local.value.y, Is.EqualTo(2));
            if (rectangle)
            {
                SessionEdit(cell, string.Empty);
                Assert.AreEqual("background-link", primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, cell).Last().SourceTileLayerLinkId);
                SessionEdit(cell, null);
                Assert.AreEqual(tile.valueId, primitive.LookupCache.TileCandidatesAt(BackgroundLayerClassId, cell).Last().PlacementValueId);
                var save = client.SerializeSaveData();
                ((ObjectMemberValue)data.values["floor-local"]).tileSize = new[] { 1, 1 };
                using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: save);
                var reloaded = NeoReadOnlyTileGridPrimitive.Resolve(loaded, "town-grid", BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
                Assert.AreEqual(tile.valueId, reloaded.LookupCache.TileCandidatesAt(BackgroundLayerClassId, cell).Last().PlacementValueId);
            }
            var query = new NeoLayerQuery(client, link, true, true, null);
            Assert.True(query.Contains(tile));
            Assert.True(query.Remove(tile));
            Assert.False(query.Contains(tile));
            if (rectangle)
                Assert.IsNotNull(link.GetTile(cell + Vector2Int.right));
        }

        [Test]
        public void LayerLinkNativeUsesTheSdkPlacementAndReturnsTheSchemaResult()
        {
            ProjectData data = BuildClassBackedTileGridProjectData();
            AddPlacementResultSchema(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var link = WritableObjectLink(client, "objects-link");
            var entry = ClonePlacementObject(client);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            Assert.That(NeoLayerLinkRuntime.TryInvoke(NeoLayerLinkRuntime.TrySpawnId, link,
                new object?[] { new Vector2Int(80, 90), entry }, ctx, out object? result), Is.True);
            var scope = new NeoScriptScope(0);
            scope.SetLocal("result", result);
            object? ReadResult(string key) => NSGetterEvaluator.EvaluatePointer(new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf
                {
                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "result" },
                    key = new ValuePointer
                    {
                        type = PointerKind.Value,
                        value = new Value
                        {
                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                            value = key,
                        }
                    },
                },
            }, scope, ctx);
            Assert.That(ReadResult("Ok"), Is.EqualTo(true));
            Assert.That(ReadResult("ErrorCode"), Is.Null);
            Assert.That(client.ResolveValueRow(entry.valueId!)!.containerId, Is.EqualTo("objects-link-objects"));
        }

        [Test]
        public void LayerLinkUsesTheOwningGridLifecycleBeforeAnyWrite()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var hook = new RejectLinkSpawn();
            grid.Lifecycle = hook;
            var link = WritableObjectLink(client, "objects-link");
            var entry = ClonePlacementObject(client);
            Assert.Throws<InvalidOperationException>(() => link.TrySpawn(new Vector2Int(80, 90), entry));
            Assert.That(hook.Calls, Is.EqualTo(1));
            Assert.That(client.ResolveValueRow(entry.valueId!)!.containerId, Is.Null);
            grid.Lifecycle = null;
            Assert.That(link.TrySpawn(new Vector2Int(80, 90), entry).Ok, Is.True);
        }

        private static void AddPlacementResultSchema(ProjectData data)
        {
            var seed = JObject.Parse(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/layer-link-result-seed.json"));
            foreach (var item in seed["classes"]!)
            {
                var value = item.ToObject<NeoSchemaClass>()!;
                data.classes[value.id] = value;
            }
            foreach (var item in seed["members"]!)
            {
                var value = item.ToObject<Member>()!;
                data.members[value.id] = value;
            }
            data.constructors ??= new Dictionary<string, ConstructorRecord>();
            foreach (var item in seed["constructors"]!)
            {
                var value = item.ToObject<ConstructorRecord>()!;
                data.constructors[value.id] = value;
            }
        }

        private sealed class RejectLinkSpawn : NeoTileGridLifecycle
        {
            internal int Calls;
            public override void BeforeSpawnObject(NeoObjectSpawnContext context)
            {
                Calls++;
                throw new InvalidOperationException("Rejected by gameplay.");
            }
        }

        private static TestObjectLayerLink WritableObjectLink(NeoClient client, string id)
        {
            var node = (NeoMemberClass)NeoMember.CreateWritable(client,
                new ClassMember { id = "test-link-member", kind = MemberKind.Class, DeclaredClassId = ObjectLayerLinkClassId }, id, NeoValueOwnership.Save);
            return new TestObjectLayerLink(client, node, false);
        }

        private static NeoGeneratedClassValue ClonePlacementObject(NeoClient client)
        {
            string id = client.CloneValueReference("shop-object");
            return (NeoGeneratedClassValue)NeoGeneratedTypesSupport.ResolveClassValue(client, id,
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories())!;
        }
    }
}
