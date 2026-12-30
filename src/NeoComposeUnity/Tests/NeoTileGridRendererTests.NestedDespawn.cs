// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace NeoCompose.Tests
{
    public partial class NeoTileGridRendererTests
    {
        private sealed class NestedParcel : NeoGeneratedClassValue
        {
            public NestedParcel(NeoClient client, NeoMemberClass node) : base(client, node, node.value!.classId!, false)
            {
            }
        }

        // Exercise the physical ownership path retained for pre-migration
        // standalone entries. Public TrySet now binds to a cell address.
        private static void PlaceStandalone(NeoClient client, TestTileLayerLink link, Vector2Int cell, TestTile tile)
        {
            var list = link.WritableBackingNode.Get<NeoMemberListWritable>("Tiles");
            var plan = new NeoWritePlan(client);
            client.PrepareConstructedPlacement(plan, list, tile, (cell.x, cell.y), true, client.CheckPlacementOwnership(list.ownership, tile));
            plan.Commit();
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void TransactionReclaimsDepartedRowsTogether(bool saveInside, bool fail)
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ListMember)data.members["tile-layer-link-tiles-member"]).ListKind = NeoListKind.Unordered;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var link = new TestTileLayerLink(client, (NeoMemberClass)NeoMember.CreateWritable(client,
                new ClassMember { id = "link", kind = MemberKind.Class, DeclaredClassId = TileLayerLinkClassId },
                "background-link", NeoValueOwnership.Save), false);
            string Place(int x)
            {
                var tile = new TestTile(client, NeoGeneratedTypesSupport.CreateWritableClassValue(client,
                    TileClassId, Array.Empty<NeoGeneratedConstructorValue>()), false);
                PlaceStandalone(client, link, new Vector2Int(x, 90), tile);
                return tile.valueId!;
            }
            void Remove(string id)
            {
                var context = client.CreateGetterContext(NeoValueOwnership.Save);
                NeoValueNode? held = null;
                var receiver = NSGetterEvaluator.ReadReference(id, false, ref held, context);
                client.EnterScriptWrites();
                context.allocationTracker.EnterExecution();
                client.ActiveScriptContext = context;
                try
                {
                    Assert.That(new NeoLayerQuery(client, link, true, true, context).ContainsId(id, remove: true), Is.True);
                }
                finally
                {
                    client.ActiveScriptContext = null;
                    context.allocationTracker.ExitExecution(client, context, default);
                    client.ExitScriptWrites();
                }
                GC.KeepAlive(receiver);
            }

            string first = Place(80);
            string second = Place(81);
            string third = Place(82);
            var moved = new TestTile(client, NeoGeneratedTypesSupport.CreateWritableClassValue(client,
                TileClassId, Array.Empty<NeoGeneratedConstructorValue>()), false);
            PlaceStandalone(client, link, new Vector2Int(83, 90), moved);
            string movedId = moved.valueId!;
            var destination = new Vector2Int(84, 90);
            int reclaimed = 0;
            int reentered = 0;
            client.OnWritableValuesPublished += (_, plan) =>
            {
                if (!plan.Rows.TryGetValue((NeoValueOwnership.Save, first), out var row) || row is not null)
                    return;
                reclaimed++;
                Assert.That(plan.Rows.ContainsKey((NeoValueOwnership.Save, second)), Is.True);
            };
            client.OnSaveValueChanged += id =>
            {
                if (id == first && !client.saveValues.ContainsKey(first))
                {
                    reentered++;
                    client.RunTransaction(() => Remove(third));
                }
            };
            void Swing()
            {
                client.RunTransaction(() => Remove(first));
                Remove(second);
                Remove(movedId);
                PlaceStandalone(client, link, destination, moved);
                Assert.That(grid.LookupCache.TileCandidatesAt(BackgroundLayerClassId, new Vector2Int(80, 90))
                    .Any(candidate => candidate.PlacementValueId == first), Is.False);
                Assert.That(reclaimed, Is.Zero);
                if (saveInside)
                {
                    // A pending RemoveWhere can publish another removal during capture.
                    string last = Place(85);
                    var pending = new PendingSetRemovals(client, new[] { "key" }, _ => Remove(last), ownsEntries: false);
                    pending.Remove("key");
                    var saved = JObject.Parse(client.SerializeSaveData())["values"]!;
                    Assert.That(saved[last], Is.Null);
                    Assert.That(client.saveValues.ContainsKey(last), Is.False);
                    Assert.That(saved[first], Is.Null);
                    Assert.That(saved[second], Is.Null);
                    Assert.That(saved[third], Is.Null);
                    Assert.That(client.saveValues.ContainsKey(third), Is.False);
                    Assert.That(reclaimed, Is.EqualTo(1));
                }
                if (fail)
                    throw new InvalidOperationException("end of swing");
            }
            if (fail)
                Assert.That(() => client.RunTransaction(Swing), Throws.InvalidOperationException.With.Message.EqualTo("end of swing"));
            else
                client.RunTransaction(Swing);
            Assert.That(reclaimed, Is.EqualTo(1));
            Assert.That(reentered, Is.EqualTo(1));
            Assert.That(grid.LookupCache.TileCandidatesAt(BackgroundLayerClassId, destination)
                .Single().PlacementValueId, Is.EqualTo(movedId));
            Assert.That(client.saveValues.ContainsKey(movedId), Is.True);
            foreach (string id in new[] { first, second, third })
                Assert.That(client.saveValues.ContainsKey(id), Is.False);
        }

        [Test]
        public void RemovedTileRemainsReadableUntilScriptExit([Values] bool replace, [Values] bool unordered)
        {
            var data = BuildClassBackedTileGridProjectData();
            if (unordered)
                ((ListMember)data.members["tile-layer-link-tiles-member"]).ListKind = NeoListKind.Unordered;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var link = new TestTileLayerLink(client, (NeoMemberClass)NeoMember.CreateWritable(client,
                new ClassMember { id = "link", kind = MemberKind.Class, DeclaredClassId = TileLayerLinkClassId },
                "background-link", NeoValueOwnership.Save), false);
            TestTile NewTile() => new TestTile(client, NeoGeneratedTypesSupport.CreateWritableClassValue(client,
                TileClassId, Array.Empty<NeoGeneratedConstructorValue>()), false);
            var cell = new Vector2Int(80, 90);
            var tile = NewTile();
            PlaceStandalone(client, link, cell, tile);
            string id = tile.valueId!;
            var context = client.CreateGetterContext(NeoValueOwnership.Save);
            NeoValueNode? held = null;
            var receiver = NSGetterEvaluator.ReadReference(id, false, ref held, context);
            Assert.That(NSGetterEvaluator.HasClassAliases(context, NeoValueOwnership.Save, id), Is.True);
            context.allocationTracker.EnterExecution();
            client.ActiveScriptContext = context;
            try
            {
                if (replace)
                    Assert.That(link.TrySet(cell, NewTile()).Ok, Is.True);
                else
                    Assert.That(new NeoLayerQuery(client, link, true, true, context).ContainsId(id, remove: true), Is.True);
                Assert.That(grid.LookupCache.TileCandidatesAt(BackgroundLayerClassId, cell)
                    .Any(candidate => candidate.PlacementValueId == id), Is.False);
                Assert.That(NeoLayerLinkRuntime.View(receiver, context).valueId, Is.EqualTo(id));
                var row = (ObjectMemberValue)client.saveValues[id];
                Assert.That(row.containerId, Is.Null);
                Assert.That(((Vector2MemberValue)client.ResolveClassChildRow(row, "Cell")!).value!.x, Is.EqualTo(cell.x));
            }
            finally
            {
                client.ActiveScriptContext = null;
                context.allocationTracker.ExitExecution(client, context, default);
            }
            Assert.That(client.saveValues.ContainsKey(id), Is.False);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void AuthoredPlacementLeavesItsLayerWithItsOriginalIdentity(bool reattach, bool changeLink)
        {
            string id = changeLink ? "door" : "shop-1";
            string listId = changeLink ? "nested-objects" : "objects-link-objects";
            var data = changeLink ? BuildNestedObjectPlacementData() : BuildClassBackedTileGridProjectData();
            if (changeLink)
            {
                ((ArrayMemberValue)data.values[listId]).value = Array.Empty<string>();
                data.values[id].containerId = listId;
                data.members["object-position-member"].DeclaredStorage = NeoMemberStorage.Save;
            }
            data.members["object-layer-link-objects-member"].Storage = NeoMemberStorage.Save;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var layer = grid.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            var link = WritableObjectLink(client, changeLink ? "nested-objects-link" : "objects-link");
            var target = new Vector2Int(80, 90);
            var context = client.CreateGetterContext(NeoValueOwnership.Save);
            NeoValueNode? held = null;
            var receiver = NSGetterEvaluator.ReadReference(id, false, ref held, context);
            var view = NeoLayerLinkRuntime.View(receiver, context);
            Assert.That(view.IsReadOnly, Is.True);
            var asset = (ObjectMemberValue)data.values[id];
            var fields = asset.value!;
            var position = fields["Position"];
            Assert.Throws<InvalidOperationException>(() => link.TrySpawn(target, view));
            context.allocationTracker.EnterExecution();
            client.ActiveScriptContext = context;
            try
            {
                Assert.That(new NeoLayerQuery(client, link, false, true, context).ContainsId(id, remove: true), Is.True);
                Assert.That(client.GetUnorderedListEntryIds(listId), Does.Not.Contain(id));
                Assert.That(((ObjectMemberValue)client.saveValues[id]).value, Is.SameAs(fields));
                Assert.That(view.valueId, Is.EqualTo(id));
                Assert.That(NSGetterEvaluator.FindRowOwnershipByReference(receiver, context), Is.EqualTo(NeoValueOwnership.Asset));
                Assert.That(view.IsReadOnly, Is.True);
                if (reattach)
                {
                    var moved = WritableObjectLink(client, "objects-link").TrySpawn(target, view);
                    Assert.That(moved.Ok, Is.True, moved.Message);
                    Assert.That(layer.GetObjects(target).Select(o => o.valueId), Is.EquivalentTo(new[] { id }), "before save");
                    Assert.That(NSGetterEvaluator.FindRowOwnershipByReference(receiver, context), Is.EqualTo(NeoValueOwnership.Asset));
                    Assert.Throws<InvalidOperationException>(() => link.TrySpawn(target + Vector2Int.right, view));
                }
            }
            finally
            {
                client.ActiveScriptContext = null;
                context.allocationTracker.ExitExecution(client, context, default);
            }

            Assert.That(view.IsReadOnly, Is.True);
            Assert.That(asset.containerId, Is.EqualTo(listId));
            Assert.That(asset.value, Is.SameAs(fields));
            Assert.That(fields["Position"], Is.EqualTo(position));
            if (reattach)
            {
                Assert.That(((ObjectMemberValue)client.saveValues[id]).value, Is.SameAs(fields));
                Assert.That(client.saveValues.Keys, Is.EquivalentTo(new[] { id, position }));
            }
            using var loaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: client.SerializeSaveData());
            if (changeLink)
                Assert.That(loaded.GetUnorderedListEntryIds(listId), Does.Not.Contain(id));
            Assert.That(loaded.GetUnorderedListEntryIds("objects-link-objects").Contains(id), Is.EqualTo(reattach));
            if (reattach)
            {
                var restored = NeoTileGridPrimitive.ResolveForSave(loaded, "town-grid",
                    BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
                Assert.That(restored.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId,
                    new[] { ObjectClassId }).GetObjects(target).Select(o => o.valueId), Is.EquivalentTo(new[] { id }), "after load");
            }
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, true, true)]
        public void NestedDespawnPublishesGridRemoval(bool dropFirst, bool throughLayer, bool reattach)
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ArrayMemberValue)data.values["town-grid-children"]).value = new[] { "objects-link" };
            JObject fixture = JObject.Parse(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/nested-despawn.json"));
            var classes = (JObject)fixture["classes"]!;
            string toyId = classes.Properties().Single(p => (string?)p.Value["name"] == "Toy").Name;
            string linkId = classes.Properties().Single(p => (string?)p.Value["name"] == "Link").Name;
            string areaId = classes.Properties().Single(p => (string?)p.Value["name"] == "Area").Name;
            string childrenId = (string)classes[areaId]!["schema"]!["Children"]!;
            string objectsId = (string)classes[linkId]!["schema"]!["Objects"]!;
            var replacements = new Dictionary<string, string>
            {
                [toyId] = ObjectClassId,
                [areaId] = GridClassId,
                [childrenId] = "grid-children-member",
                [linkId] = ObjectLayerLinkClassId,
                [objectsId] = "object-layer-link-objects-member",
            };
            foreach (JValue value in fixture.Descendants().OfType<JValue>())
                if (value.Type == JTokenType.String && replacements.TryGetValue((string)value!, out string? mapped))
                    value.Value = mapped;
            var authored = new ProjectData
            {
                classes = fixture["classes"]!.ToObject<Dictionary<string, NeoSchemaClass>>()!,
                members = fixture["members"]!.ToObject<Dictionary<string, Member>>()!,
                constructors = fixture["constructors"]!.ToObject<Dictionary<string, ConstructorRecord>>()!,
                values = fixture["values"]!.ToObject<Dictionary<string, MemberValue>>()!,
            };
            foreach (var pair in authored.classes)
                if (data.classes.TryGetValue(pair.Value.id, out var existing))
                {
                    foreach (var field in pair.Value.schema)
                        existing.schema[field.Key] = field.Value;
                    existing.schemaKeyOrder = existing.schema.Keys.ToArray();
                }
                else
                    data.classes[pair.Value.id] = pair.Value;
            foreach (var pair in authored.members)
                if (pair.Value.id == "grid-children-member")
                    continue;
                else if (pair.Value.id != "object-layer-link-objects-member")
                    data.members[pair.Value.id] = pair.Value;
                else
                    ((ListMember)data.members[pair.Value.id]).defaultValue = ((ListMember)pair.Value).defaultValue;
            foreach (var pair in authored.constructors)
                data.constructors[pair.Key] = pair.Value;
            foreach (var pair in authored.values)
                data.values[pair.Key] = pair.Value;
            string MemberId(string name) => authored.members.Values.Single(m => m.name == name).id;
            // An immutable link has a constructor-derived, Save-backed list.
            ((ObjectMemberValue)data.values["objects-link"]).value!.Remove("Objects");
            string tilesId = ((ObjectMemberValue)data.values["shop-object"]).value!["PlacementTiles"];
            ((ListMember)data.members["object-placement-tiles-member"]).defaultValue = new ArrayMemberValueBase { value = ((ArrayMemberValue)data.values[tilesId]).value };
            data.members["object-layer-link-objects-member"].Storage = NeoMemberStorage.Save;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            string gridId = "town-grid";
            string placedLinkId = "objects-link";
            ((ReturnInstruction)((NSFunctionMember)data.members[MemberId("GetArea")]).action!.instructions[0]).pointer = new ReferencePointer { type = PointerKind.Reference, valueId = gridId };
            var factories = BuildClassBackedReadOnlyFactories();
            var writableFactories = BuildClassBackedWritableFactories();
            string parcelId = authored.classes.Values.Single(c => c.name == "Parcel").id;
            factories[parcelId] = (c, n) => new NestedParcel(c, n);
            writableFactories[parcelId] = (c, n) => new NestedParcel(c, n);
            client.RegisterGeneratedClassFactories(factories, writableFactories);
            var primitive = NeoTileGridPrimitive.ResolveForSave(client, gridId, factories, writableFactories);
            var layer = primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId });
            var node = new NeoMemberClassWritable(client,
                new ClassMember { id = "test-objects-link", kind = MemberKind.Class, DeclaredClassId = ObjectLayerLinkClassId }, placedLinkId, NeoValueOwnership.Asset);
            var objects = node.Get<NeoMemberListWritable>("Objects");
            int drops = 0;
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [MemberId("Drop")] = (c, receiver, args, _) =>
                {
                    // Match generated native bindings before invoking the no-op host callback.
                    Assert.That(NeoGeneratedTypesSupport.ResolveNativeFunctionClassArgument<NestedParcel>(c, args[0], true, factories, writableFactories, "parcel"), Is.Not.Null);
                    Assert.That(NeoGeneratedTypesSupport.ResolveNativeFunctionClassArgument<TestComposedObject>(c, receiver, true, factories, writableFactories, "this"), Is.Not.Null);
                    drops++;
                    return null;
                },
            });
            var placedNode = NeoGeneratedTypesSupport.CreateWritableClassValue(client, ObjectClassId, Array.Empty<NeoGeneratedConstructorValue>());
            var placed = (NeoGeneratedClassValue)NeoGeneratedTypesSupport.ResolveClassValue(client, placedNode.value!.id, factories, writableFactories)!;
            string placedId = placed.valueId!;
            var cell = new Vector2Int(80, 90);
            var placement = WritableObjectLink(client, placedLinkId).TrySpawn(cell, placed);
            Assert.That(placement.Ok, Is.True, placement.Message);
            var details = (ObjectMemberValue)client.ResolveClassChildRow((ObjectMemberValue)client.ResolveValueRow(placedId)!, "Data")!;
            var quality = (NumberMemberValue)client.ResolveClassChildRow(details, "Quality")!;
            var nextQuality = (NumberMemberValue)client.CloneRowForWrite(quality);
            nextQuality.value = 10;
            client.SetWritableValue(NeoValueOwnership.Save, nextQuality);
            client.StartScriptRuntime();
            Assert.That(objects.ResolveEntryValueIds(), Does.Contain(placedId));
            var changes = new List<NeoTileGridChangedArgs>();
            using var subscription = primitive.OnChanged(changes.Add);
            Assert.That(layer.GetObjects(cell).Any(value => value.valueId == placedId), Is.True);
            using var action = new NeoMemberNSFunction(client, MemberId(dropFirst ? "Hit" : "Despawn"), null, NeoValueOwnership.Save);
            if (throughLayer)
            {
                // A transform edit can evict the graph while the layer index survives.
                // Removing from that index must restore the graph for the next edit.
                var indexed = primitive.LookupCache.Primitive;
                indexed.ForgetPlacementGraph();
                bool usedIndex = false;
                client.OnWritableValuesPublished += (_, plan) =>
                    usedIndex |= plan.ValidatedObjectRemovalGrid == gridId;
                var context = client.CreateGetterContext(NeoValueOwnership.Save);
                NeoValueNode? held = null;
                object? receiver = NSGetterEvaluator.ReadReference(placedId, false, ref held, context);
                Assert.That(NSGetterEvaluator.HasClassAliases(context, NeoValueOwnership.Save, placedId), Is.True);
                int copies = 0;
                client.OnWritableValuesPublished += (_, plan) =>
                    copies += plan.Rows.Count(pair => pair.Key.ownership == NeoValueOwnership.Session && pair.Value is not null);
                context.allocationTracker.EnterExecution();
                client.ActiveScriptContext = context;
                try
                {
                    var query = new NeoLayerQuery(client, WritableObjectLink(client, placedLinkId), false, true, context);
                    Assert.That(query.ContainsId(placedId, remove: true), Is.True);
                    Assert.That(usedIndex, Is.True);
                    Assert.That(indexed.CachedPlacementGraph, Is.Not.Null);
                    Assert.That(indexed.CachedPlacementGraph!.Nodes.ContainsKey(placedId), Is.False);
                    Assert.That(objects.ResolveEntryValueIds(), Does.Not.Contain(placedId));
                    Assert.That(ReadField(receiver, context, "Data", "Quality"), Is.EqualTo(10d));
                    if (reattach)
                    {
                        var view = NeoLayerLinkRuntime.View(receiver, context);
                        Assert.That(view.valueId, Is.EqualTo(placedId));
                        var moved = WritableObjectLink(client, placedLinkId).TrySpawn(cell + Vector2Int.right, view);
                        Assert.That(moved.Ok, Is.True, moved.Message);
                    }
                }
                finally
                {
                    client.ActiveScriptContext = null;
                    context.allocationTracker.ExitExecution(client, context, default);
                }
                GC.KeepAlive(receiver);
                Assert.That(copies, Is.Zero, "A departing receiver must not generate a Session copy.");
                if (reattach)
                {
                    Assert.That(objects.ResolveEntryValueIds(), Does.Contain(placedId));
                    Assert.That(layer.GetObjects(cell + Vector2Int.right).Single().valueId, Is.EqualTo(placedId));
                    Assert.That(client.ResolveClassChildRow((ObjectMemberValue)client.ResolveValueRow(placedId)!, "Data")!.id,
                        Is.EqualTo(details.id));
                }
                else
                    Assert.That(client.ResolveValueRow(placedId), Is.Null);
            }
            else
                action.Invoke(placedId, Array.Empty<object?>());
            Assert.That(drops, Is.EqualTo(dropFirst ? 1 : 0));
            if (!reattach)
                Assert.That(objects.ResolveEntryValueIds(), Does.Not.Contain(placedId));
            Assert.That(layer.GetObjects(cell).Any(value => value.valueId == placedId), Is.False);
            Assert.That(changes.SelectMany(change => change.ObjectLayers).SelectMany(change => change.RemovedInstances).Count(id => id == placedId), Is.EqualTo(1));
        }
    }
}
