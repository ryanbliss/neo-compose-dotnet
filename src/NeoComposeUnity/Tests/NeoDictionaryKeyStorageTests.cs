// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    public class NeoDictionaryKeyStorageTests
    {
        private static ProjectData Schema()
        {
            ProjectData data = NeoGenericTestFixture.BuildProjectData();
            data.classes["map-host"] = new NeoSchemaClass
            {
                id = "map-host",
                projectId = "project-a",
                name = "MapHost",
                schema = new Dictionary<string, string> { ["Items"] = "items" },
            };
            data.members["key"] = new IntMember
            {
                id = "key",
                projectId = "project-a",
                name = "Key",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["entry"] = new StringMember
            {
                id = "entry",
                projectId = "project-a",
                name = "Entry",
                kind = MemberKind.String,
                Format = NeoStringFormatKind.Plain,
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["items"] = new DictionaryMember
            {
                id = "items",
                projectId = "project-a",
                name = "Items",
                kind = MemberKind.Dictionary,
                KeyKind = NeoDictionaryKeyKind.Value,
                keyMemberId = "key",
                entryMemberId = "entry",
                Requirement = NeoMemberRequirementKind.Required,
            };
            return data;
        }

        private static void PlaceInSave(ProjectData data, Dictionary<string, string> pairs)
        {
            data.classes["save-root-class"].schema["Items"] = "items";
            ((ObjectMemberValue)data.values["root-save-value"]).value!["Items"] = "map";
            data.values["map"] = new ObjectMemberValue { id = "map", value = pairs };
        }

        private static NeoScriptObject NewTemporary(NeoClient client, NSGetterEvaluator.Context ctx)
        {
            var plan = NeoGeneratedTypesSupport.ResolveDetachedClassPlan(client, "wrapper")!;
            return new NeoScriptObject(client, plan, ctx.allocationTracker);
        }

        private static ProjectData TemporarySchema()
        {
            var data = Schema();
            ((DictionaryMember)data.members["items"]).defaultValue = new ObjectMemberValueBase { value = new() };
            data.members["tags"] = new SetMember
            {
                id = "tags",
                name = "Tags",
                kind = MemberKind.Set,
                Requirement = NeoMemberRequirementKind.Required,
                entryMemberId = "entry",
                defaultValue = new ArrayMemberValueBase { value = Array.Empty<string>() },
            };
            data.classes["map-host"].schema["Tags"] = "tags";
            data.members["names"] = new ListMember
            {
                id = "names",
                name = "Names",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Required,
                entryMemberId = "entry",
                defaultValue = new ArrayMemberValueBase { value = Array.Empty<string>() },
            };
            data.classes["map-host"].schema["Names"] = "names";
            data.classes["wrapper"] = new NeoSchemaClass
            {
                id = "wrapper",
                name = "Wrapper",
                schema = new() { ["Child"] = "child" },
            };
            data.members["child"] = new ClassMember
            {
                id = "child",
                name = "Child",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                DeclaredClassId = "map-host",
                defaultValue = new ObjectMemberValueBase { classId = "map-host", value = new() },
            };
            return data;
        }

        private static T Read<T>(NeoScriptObject owner, string key, NSGetterEvaluator.Context ctx)
        {
            Assert.IsTrue(NSGetterEvaluator.TryReadDetachedMember(owner, key, ctx, out var result), key);
            return (T)result!;
        }

        [TestCase("items", "map-host")]
        [TestCase("tags", "map-host")]
        [TestCase("child", "wrapper")]
        public void ADefaultWithListenersRequiresRows(string memberId, string classId)
        {
            var data = TemporarySchema();
            data.members[memberId].ChainDefault!.changeListeners = new NeoChangeListenerMap();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.IsNull(NeoGeneratedTypesSupport.ResolveDetachedClassPlan(client, classId));
        }

        [Test]
        public void EmptyFieldsStayLocalAndFollowTheirOwnerWhenStored()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(TemporarySchema());
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            int before = client.sessionValues.Count;
            var root = NewTemporary(client, ctx);
            var child = Read<NeoScriptObject>(root, "Child", ctx);
            var map = Read<RuntimeDictionary>(child, "Items", ctx);
            var set = Read<RuntimeSet>(child, "Tags", ctx);
            var scope = new NeoScriptScope();
            void Add(object receiver, TypeInfo type, params object?[] arguments)
            {
                var target = new WriteTarget { pointer = new CallGetterPointer(), typeInfo = type, writability = WritabilityKind.Session };
                NeoScriptExecutor.ApplyCollectionBuiltin(receiver, target, CollectionMutationKind.Add,
                    arguments, false, scope, ctx, child);
            }
            var text = new PrimitiveTypeInfo { type = MemberKind.String, required = true };
            var setType = new LookupTypeInfo { type = MemberKind.Set, entryTypeInfo = text };
            var mapType = new CollectionTypeInfo
            {
                type = MemberKind.Dictionary,
                entryTypeInfo = text,
                keyTypeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
            };
            Add(map, mapType, 1d, "old");
            map.SetKey(1d, "new");
            Add(set, setType, "x");
            Add(set, setType, "x");
            Assert.AreEqual(1, set.Count);
            Assert.AreSame(map, Read<RuntimeDictionary>(child, "Items", ctx));
            var other = Read<NeoScriptObject>(NewTemporary(client, ctx), "Child", ctx);
            Assert.AreEqual(0, Read<RuntimeDictionary>(other, "Items", ctx).Count);
            Assert.AreEqual(0, Read<RuntimeSet>(other, "Tags", ctx).Count);
            Assert.AreEqual(before, client.sessionValues.Count);
            Assert.AreEqual(0, client.Comparers?.StoredIndexes.Count ?? 0);

            NSGetterEvaluator.AttachDetached(root, ctx);
            var row = (ObjectMemberValue)client.sessionValues[child.attachedId!];
            var items = (ObjectMemberValue)client.sessionValues[row.value!["Items"]];
            var tags = (ArrayMemberValue)client.sessionValues[row.value["Tags"]];
            Assert.AreEqual("new", ((StringMemberValue)client.sessionValues[items.value!.Single().Value]).value);
            Assert.AreEqual("x", ((StringMemberValue)client.sessionValues[tags.value!.Single()]).value);
            Assert.AreEqual(items.id, NSGetterEvaluator.ValueIdOf(NSGetterEvaluator.RuntimeCollection(map, ctx), ctx));
            Assert.AreEqual(tags.id, NSGetterEvaluator.ValueIdOf(NSGetterEvaluator.RuntimeCollection(set, ctx), ctx));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference UseTemporary(NeoClient client, NSGetterEvaluator.Context ctx)
        {
            var root = NewTemporary(client, ctx);
            var child = Read<NeoScriptObject>(root, "Child", ctx);
            var map = Read<RuntimeDictionary>(child, "Items", ctx);
            var set = Read<RuntimeSet>(child, "Tags", ctx);
            var list = Read<object?[]>(child, "Names", ctx);
            NSGetterEvaluator.InvalidateCollectionOrdering(list);
            NSGetterEvaluator.RuntimeCollection(list, ctx);
            NSGetterEvaluator.InvalidateCollectionOrdering(map);
            NSGetterEvaluator.InvalidateCollectionOrdering(set);
            map.SetKey(1d, "x");
            set.Add("x", "x");
            NSGetterEvaluator.RuntimeCollection(set, ctx);
            NSGetterEvaluator.RuntimeCollection(map, ctx);
            return new WeakReference(root);
        }

        [Test]
        public void TemporaryCollectionsDoNotRootTheirOwnerInTheClientOrLookupCaches()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(TemporarySchema());
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var weak = UseTemporary(client, ctx);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.IsFalse(weak.IsAlive);
            GC.KeepAlive(ctx);
        }

        [Test]
        public void KeyAloneCarriesTheOwnerTypeParameter()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(Schema());
            var dictionary = new DictionaryMember
            {
                id = "generic-map",
                name = "BySpeed",
                kind = MemberKind.Dictionary,
                KeyKind = NeoDictionaryKeyKind.Value,
                keyMemberId = "member-speed",
                entryMemberId = "entry",
                Requirement = NeoMemberRequirementKind.Required,
            };
            var env = NeoGenericTestFixture.FloatMemberEnv();
            var closed = NeoGenericResolution.SubstituteOwnedMember(client, dictionary, env);
            Assert.IsInstanceOf<FloatMember>(client.TryResolveDictionaryKeyMember(closed));
            Assert.IsInstanceOf<StringMember>(client.TryResolveCollectionEntryMember(closed));
            var signature = NeoGenericResolution.SignatureOfMember(client, dictionary, env);
            Assert.AreEqual(MemberKind.Float, signature.key!.type);
            Assert.AreEqual(MemberKind.String, signature.entry!.type);
        }

        [Test]
        public void ConstructorOwnsTupleKeysAndClonesBothSides()
        {
            ProjectData data = Schema();
            data.members["tuple"] = new TupleMember
            {
                id = "tuple",
                projectId = "project-a",
                name = "Position",
                kind = MemberKind.Tuple,
                elementMemberIds = new[] { "key", "key" },
                Requirement = NeoMemberRequirementKind.Required,
            };
            var member = (DictionaryMember)data.members["items"];
            member.keyMemberId = "tuple";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var entries = new Dictionary<(int, int), string> { [(3, -4)] = "tile" };
            using var holder = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "map-host",
                new NeoGeneratedConstructorValue("Items", "items", entries));
            var map = holder.Get<NeoMemberDictionary>("Items").value!;
            var pair = map.value!.Single();
            var links = client.EnumerateOwnedChildLinks(map, member).ToArray();
            CollectionAssert.AreEqual(new[] { pair.Key, pair.Value }, links.Select(link => link.valueId));
            CollectionAssert.AreEqual(new[] { "tuple", "entry" }, links.Select(link => link.member!.id));
            Assert.IsTrue(client.TryInferMemberForValueId(pair.Key, out var inferred));
            Assert.AreEqual("tuple", inferred!.id);
            var tuple = (ArrayMemberValue)client.sessionValues[pair.Key];
            CollectionAssert.AreEqual(new double?[] { 3, -4 },
                tuple.value!.Select(id => ((NumberMemberValue)client.sessionValues[id]).value));
            string clone = client.CloneOwnedValueReferenceForNewParent(
                NeoValueOwnership.Session, NeoValueOwnership.Session, map.id, member);
            var copied = ((ObjectMemberValue)client.sessionValues[clone]).value!.Single();
            Assert.AreNotEqual(pair.Key, copied.Key);
            Assert.AreNotEqual(pair.Value, copied.Value);
            var copiedTuple = (ArrayMemberValue)client.sessionValues[copied.Key];
            CollectionAssert.IsEmpty(copiedTuple.value!.Intersect(tuple.value!));
            Assert.AreEqual("tile", ((StringMemberValue)client.sessionValues[copied.Value]).value);
        }

        [Test]
        public void RuntimeDictionaryStoresActualKeysInsteadOfLocalSlots()
        {
            ProjectData data = Schema();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var member = (DictionaryMember)data.members["items"];
            var context = client.CreateGetterContext(NeoValueOwnership.Session);
            var equality = NSGetterEvaluator.StoredEquality(new ObjectMemberValue(), NSGetterEvaluator.DictionaryKeyType(member, client),
                NeoValueOwnership.Session, context);
            var runtime = new RuntimeDictionary(equality);
            runtime.AddKey(-12, "one");
            runtime.AddKey(7, "two");
            using var holder = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "map-host",
                new NeoGeneratedConstructorValue("Items", "items", runtime));
            var map = holder.Get<NeoMemberDictionary>("Items").value!;
            CollectionAssert.AreEqual(new double?[] { -12, 7 },
                map.value!.Keys.Select(id => ((NumberMemberValue)client.sessionValues[id]).value));
        }

        [Test]
        public void ResolvedConstructorArgumentReadsKeyRowsAndCopiesComparer()
        {
            ProjectData data = Schema();
            PlaceInSave(data, new Dictionary<string, string> { ["number"] = "text" });
            data.values["number"] = new NumberMemberValue { id = "number", value = 42 };
            data.values["text"] = new StringMemberValue { id = "text", value = "answer" };
            var descriptor = new NSGetterEvaluator.NeoBuiltInComparer(
                NeoBuiltInComparerKind.Default, NeoComparerFamilyKind.Equality, TypeBinding.Closed(new TypeHead(MemberKind.Int, true)));
            data.values["map"].comparer = new NeoCollectionComparer
            {
                kind = NeoCollectionComparerKind.BuiltIn,
                comparer = descriptor.StoredPayload(),
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var context = client.CreateGetterContext(NeoValueOwnership.Save);
            object? source = NSGetterEvaluator.ResolveValueIfId("map", context, NeoValueOwnership.Save, data.members["items"]);
            object? resolved = NSGetterEvaluator.ResolveStoredCollection(source, context);
            using var holder = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "map-host",
                new NeoGeneratedConstructorValue("Items", "items", resolved));
            var map = holder.Get<NeoMemberDictionary>("Items");
            Assert.AreEqual(NeoCollectionComparerKind.BuiltIn, map.value!.comparer?.kind);
            Assert.AreNotSame(data.values["map"].comparer!.comparer, map.value.comparer!.comparer);
            Assert.IsTrue(map.TryGetByKey(42, out var entry));
            Assert.AreEqual("answer", ((NeoMemberString)entry!).value!.value);
        }

        [Test]
        public void SaveReloadOverwriteRemovalAndClearRetainExactlyTheOwnedRows()
        {
            ProjectData data = Schema();
            PlaceInSave(data, new Dictionary<string, string>());
            string snapshot;
            KeyValuePair<string, string> first;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var map = client.save.Get<NeoMemberDictionaryWritable>("Items");
                map.SetSerialized(17, NeoValueWritePayload.FromValue("one"));
                first = map.value!.value!.Single();
                Assert.AreNotEqual("17", first.Key);
                Assert.AreEqual(17, ((NumberMemberValue)client.saveValues[first.Key]).value);
                Assert.IsTrue(client.TryFindOwnedParent(NeoValueOwnership.Save, first.Key, out var parent));
                Assert.AreEqual("map", parent);
                map.SetSerialized(17, NeoValueWritePayload.FromValue("updated"));
                Assert.AreEqual(first, map.value!.value!.Single());
                map.SetSerialized(-3, NeoValueWritePayload.FromValue("two"));
                snapshot = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: snapshot);
            var restored = reopened.save.Get<NeoMemberDictionaryWritable>("Items");
            Assert.IsTrue(restored.TryGetByKey(17, out var value));
            Assert.AreEqual("updated", ((NeoMemberString)value!).value!.value);
            Assert.IsTrue(restored.RemoveSerialized(17));
            Assert.IsFalse(reopened.saveValues.ContainsKey(first.Key));
            Assert.IsFalse(reopened.saveValues.ContainsKey(first.Value));
            var last = restored.value!.value!.Single();
            restored.ClearSerialized();
            Assert.IsFalse(reopened.saveValues.ContainsKey(last.Key));
            Assert.IsFalse(reopened.saveValues.ContainsKey(last.Value));
        }

        [Test]
        public void EqualAuthoredKeysKeepBothGraphsAndExposeFirstValue()
        {
            ProjectData data = Schema();
            PlaceInSave(data, new Dictionary<string, string> { ["a"] = "x", ["b"] = "y" });
            data.values["a"] = new NumberMemberValue { id = "a", value = 5 };
            data.values["b"] = new NumberMemberValue { id = "b", value = 5 };
            data.values["x"] = new StringMemberValue { id = "x", value = "first" };
            data.values["y"] = new StringMemberValue { id = "y", value = "second" };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var map = client.save.Get<NeoMemberDictionaryWritable>("Items");
            Assert.AreEqual(1, map.Count);
            Assert.IsTrue(map.TryGetByKey(5, out var entry));
            Assert.AreEqual("first", ((NeoMemberString)entry!).value!.value);
            Assert.AreEqual(4, client.EnumerateOwnedChildLinks(map.value!, data.members["items"]).Count());
            Assert.IsTrue(map.RemoveSerialized(5));
            Assert.IsTrue(map.TryGetByKey(5, out entry));
            Assert.AreEqual("second", ((NeoMemberString)entry!).value!.value);
        }

        [Test]
        public void ClassKeyAcquiresAnOwnerAndCannotBeAdoptedTwice()
        {
            ProjectData data = Schema();
            ((DictionaryMember)data.members["items"]).keyMemberId = "member-money";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            using var card = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "class-card-base");
            string key = card.value!.id;
            using var holder = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "map-host",
                new Dictionary<string, string> { ["Items"] = "first" }, Rows("first"));
            Assert.IsTrue(client.TryFindOwnedParent(NeoValueOwnership.Session, key, out string? owner));
            Assert.AreEqual("first", owner);
            int before = client.sessionValues.Count;
            StringAssert.Contains("already owned", Assert.Throws<InvalidOperationException>(() =>
                NeoGeneratedTypesSupport.CreateWritableClassValue(client, "map-host",
                    new Dictionary<string, string> { ["Items"] = "second" }, Rows("second")))!.Message);
            Assert.AreEqual(before, client.sessionValues.Count);

            MemberValue[] Rows(string id) => new MemberValue[]
            {
                new ObjectMemberValue { id = id, value = new Dictionary<string, string> { [key] = id + "-entry" } },
                new StringMemberValue { id = id + "-entry", value = id },
            };
        }

        [Test]
        public void ConstructorCopyOfStoredMapKeepsAllPhysicalKeys()
        {
            ProjectData data = Schema();
            PlaceInSave(data, new Dictionary<string, string> { ["a"] = "x", ["b"] = "y" });
            data.values["a"] = new NumberMemberValue { id = "a", value = 5 };
            data.values["b"] = new NumberMemberValue { id = "b", value = 5 };
            data.values["x"] = new StringMemberValue { id = "x", value = "one" };
            data.values["y"] = new StringMemberValue { id = "y", value = "two" };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var node = client.save.Get<NeoMemberDictionary>("Items");
            var view = new NeoReadOnlyDictionary<int, string>(client, node, (_, entry) => ((NeoMemberString)entry).value!.value!);
            using var holder = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "map-host",
                new NeoGeneratedConstructorValue("Items", "items", view));
            var map = holder.Get<NeoMemberDictionary>("Items");
            Assert.AreEqual(1, map.Count);
            var pairs = map.value!.value!;
            Assert.AreEqual(2, pairs.Count);
            CollectionAssert.IsEmpty(pairs.Keys.Intersect(node.value!.value!.Keys));
            CollectionAssert.AreEqual(new[] { "one", "two" },
                pairs.Values.Select(id => ((StringMemberValue)client.sessionValues[id]).value));
        }

        [Test]
        public void SparseInstanceReplaysKeyAndValueIdentitiesAfterRemovingAnEarlierPair()
        {
            ProjectData data = Schema();
            ((DictionaryMember)data.members["items"]).defaultValue = new ObjectMemberValueBase
            {
                value = new Dictionary<string, string> { ["a"] = "x", ["b"] = "y" },
            };
            data.values["a"] = new NumberMemberValue { id = "a", value = 10 };
            data.values["b"] = new NumberMemberValue { id = "b", value = 20 };
            data.values["x"] = new StringMemberValue { id = "x", value = "first" };
            data.values["y"] = new StringMemberValue { id = "y", value = "second" };
            data.members["host"] = new ClassMember
            {
                id = "host",
                projectId = "project-a",
                name = "Host",
                kind = MemberKind.Class,
                DeclaredClassId = "map-host",
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.classes["save-root-class"].schema["Host"] = "host";
            ((ObjectMemberValue)data.values["root-save-value"]).value!["Host"] = "instance";
            var host = new ObjectMemberValue { id = "instance", classId = "map-host", value = new() };
            NeoClient.StampConstructionProvenance(host, null, new());
            data.values[host.id] = host;
            string snapshot;
            KeyValuePair<string, string> second;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var map = client.save.Get<NeoMemberClassWritable>("Host").Get<NeoMemberDictionaryWritable>("Items");
                second = map.value!.value!.Last();
                Assert.AreNotEqual("b", second.Key);
                Assert.AreNotEqual("y", second.Value);
                Assert.IsTrue(map.RemoveSerialized(10));
                snapshot = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: snapshot);
            var restored = reopened.save.Get<NeoMemberClass>("Host").Get<NeoMemberDictionary>("Items");
            Assert.AreEqual(second, restored.value!.value!.Single());
            Assert.IsTrue(restored.TryGetByKey(20, out var entry));
            Assert.AreEqual("second", ((NeoMemberString)entry!).value!.value);
        }

        [Test]
        public void LegacyTextSlotMatchingAClassIdDoesNotAcquireOwnership()
        {
            ProjectData data = Schema();
            var member = (DictionaryMember)data.members["items"];
            member.KeyKind = NeoDictionaryKeyKind.String;
            member.keyMemberId = null;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            using var card = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "class-card-base");
            string key = card.value!.id;
            using var holder = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "map-host",
                new NeoGeneratedConstructorValue("Items", "items", new Dictionary<string, string> { [key] = "literal" }));
            Assert.IsFalse(client.TryFindOwnedParent(NeoValueOwnership.Session, key, out _));
            var map = holder.Get<NeoMemberDictionary>("Items").value!;
            Assert.AreEqual(1, client.EnumerateOwnedChildLinks(map, member).Count());
        }

        [Test]
        public void ConstructorRejectsWrongKeyShapeBeforePublication()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(Schema());
            int before = client.sessionValues.Count;
            var rows = new MemberValue[]
            {
                new ObjectMemberValue { id = "map", value = new Dictionary<string, string> { ["a"] = "x" } },
                new StringMemberValue { id = "a", value = "5" },
                new StringMemberValue { id = "x", value = "text" },
            };
            StringAssert.Contains("row shape", Assert.Throws<InvalidOperationException>(() =>
                NeoGeneratedTypesSupport.CreateWritableClassValue(client, "map-host",
                    new Dictionary<string, string> { ["Items"] = "map" }, rows))!.Message);
            Assert.AreEqual(before, client.sessionValues.Count);
        }
    }
}
