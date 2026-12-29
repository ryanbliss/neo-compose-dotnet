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
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Parity = NeoCompose.Tests.P127TypesParity;

namespace NeoCompose.Tests
{
    /// <summary>
    /// P127 B2 types core: the Unity half of the parity gate. The cases and
    /// their source are a verbatim copy of neo-compose's
    /// <c>src/models/neoscript/p127-types-parity-fixture.json</c>; the export
    /// is that source's <c>neo export</c>, which neo-compose's
    /// <c>cli/src/commands/p127-types-parity.test.ts</c> writes when
    /// <c>NEO_P127_TYPES_PARITY_EXPORT</c> names this package's copy.
    /// </summary>
    public class P127TypesParityTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        public static IEnumerable<string> Returns() =>
            Fixture()["returns"]!.Children<JProperty>().Select(property => property.Name);

        public static IEnumerable<string> Refuses() =>
            Fixture()["refuses"]!.Children<JProperty>().Select(property => property.Name);

        public static IEnumerable<string> Persists() =>
            Fixture()["persists"]!.Children<JProperty>().Select(property => property.Name);

        public static IEnumerable<TestCaseData> AssetIdentities() =>
            Fixture()["assetIdentity"]!.Children<JObject>().Select(test => new TestCaseData(test).SetName("AssetIdentity_" + test["name"]!.Value<string>()));

        [TestCaseSource(nameof(AssetIdentities))]
        public void AssetIdentityMatchesSharedFixture(JObject test)
        {
            using NeoClient client = Client();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var kind = (MemberKind)System.Enum.Parse(typeof(MemberKind), test["kind"]!.Value<string>()!);
            TypeBinding type = TypeBinding.Closed(new TypeHead(kind, true));
            NeoBox Box(string side) => NeoBox.Of(type, test[side]!.ToObject<Dictionary<string, object?>>()!);
            NeoBox left = Box("left");
            NeoBox right = Box("right");
            Assert.That(ReferenceEquals(left.Payload, right.Payload), Is.False);
            Assert.That(NSGetterEvaluator.ReferenceEqual(left, right, ctx), Is.EqualTo(test["equal"]!.Value<bool>()));
        }

        [TestCaseSource(nameof(Returns))]
        public void ProbeReturns(string probe)
        {
            using NeoClient client = ProbeClient(probe);
            NSFunctionMember function = Probe(client, probe);
            object? value = NeoMemberNSFunction.GetOrCreateStatic(client, function.id).InvokeStatic(Array.Empty<object?>());
            JToken actual = value is null ? JValue.CreateNull() : JToken.FromObject(value);
            JToken expected = Fixture()["returns"]![probe]!;
            // A float probe's result is the single nearest the fixture's decimal spelling.
            if (function.returnTypeInfo.type == MemberKind.Float)
                Assert.That((float)actual.Value<double>(), Is.EqualTo((float)expected.Value<double>()), probe);
            else if (expected.Type is JTokenType.Integer or JTokenType.Float)
                Assert.That(actual.Value<double>(), Is.EqualTo(expected.Value<double>()), probe);
            else
                Assert.That(JToken.DeepEquals(expected, actual), Is.True, $"{probe}: {actual}");
            if (NestedSetConstructorReturns().Contains(probe))
                AssertNestedConstructorPayload(client, probe, NeoValueOwnership.Session);
        }

        // The written value reaches the next execution only through its stored rows.
        [TestCaseSource(nameof(Persists))]
        public void ProbePersists(string probe)
        {
            using NeoClient initial = ProbeClient(probe);
            using NeoClient reloaded = NeoTestSaveStack.WriteAndReload(initial, probe);
            object? value = InvokeProbe(reloaded, probe);
            JToken actual = value is null ? JValue.CreateNull() : JToken.FromObject(value);
            JToken expected = Fixture()["persists"]![probe]!;
            // NeoScript numbers reach C# as doubles.
            if (expected.Type is JTokenType.Integer or JTokenType.Float)
                Assert.That(actual.Value<double>(), Is.EqualTo(expected.Value<double>()), probe);
            else
                Assert.That(JToken.DeepEquals(expected, actual), Is.True, $"{probe}: {actual}");
        }

        /// <summary>
        /// #2540. <c>RrStrArgHold.TL</c> builds its list field from an argument
        /// under a binding view. The field's entries get their own ids, and a
        /// saved row at one of them reads through the instance after it
        /// replays on load.
        /// </summary>
        [Test]
        public void ViewPositionedArgumentCopiesReplayUnderStableIds()
        {
            ProjectData data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "p127-types-parity-export.json")));
            NeoSchemaClass hold = data.classes.Values.Single(type => type.name == "RrStrArgHold");
            // A Session static never reaches the save, so store TL where one does.
            data.members[hold.schema["TL"]].Storage = NeoMemberStorage.Save;
            string save;
            using (NeoClient client = Open(data))
            {
                var root = (ObjectMemberValue)client.ResolveValueRow(client.members[hold.schema["TL"]].valueId!)!;
                string[] arguments = ((ArrayMemberValue)client.ResolveValueRow(root.constructorArgs!["__arg_0__"]!.Value<string>()!)!).value!;
                string[] entries = ((ArrayMemberValue)client.ResolveClassChildRow(root, "Value")!).value!;
                Assert.That(entries, Has.Length.EqualTo(2));
                CollectionAssert.AreNotEqual(arguments, entries);
                Assert.AreEqual("bTrueegTruej", InvokeProbe(client, "RrStringsArgument"));
                // A string row holds a text id, so save entry 1 as the text entry 0 holds.
                string first = ((StringMemberValue)client.ResolveValueRow(entries[0])!).value!;
                var plan = new NeoWritePlan(client);
                plan.Set(NeoValueOwnership.Save, new StringMemberValue { id = entries[1], value = first });
                plan.Commit();
                save = client.SerializeSaveData();
            }
            using NeoClient reloaded = Open(data, save);
            // Only TL.Value[1], the fourth segment, reads the saved row.
            Assert.AreEqual("bTrueefTruej", InvokeProbe(reloaded, "RrStringsArgument"));
        }

        public static IEnumerable<string> ReviewFixReturns() => Returns().Where(name =>
            name.StartsWith("GenericTargetBox", StringComparison.Ordinal)
            || name is "StoredBoxTupleReplay" or "StoredBoxNestedTupleReplay" or "StoredBoxDeepTupleReplay"
                or "StoredBoxReplacementReplay" or "StoredBoxTupleIdentity");

        [TestCaseSource(nameof(ReviewFixReturns))]
        public void ReviewFixReturnsAfterSerializedSaveReplay(string probe)
        {
            // The writing and the reading client share no schema, as in separate runs.
            ProjectData Schema(string side) => NeoTestExport.ReadShared(nameof(ReviewFixReturnsAfterSerializedSaveReplay) + side, () =>
            {
                ProjectData data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "p127-types-parity-export.json")));
                NeoSchemaClass statics = data.classes.Values.Single(schema => schema.name == "ReviewStoredBoxes");
                // Exercise the same exported constructors and probe IR with durable static storage.
                foreach (string memberId in statics.schema.Values)
                    data.members[memberId].Storage = NeoMemberStorage.Save;
                return data;
            });
            string serialized;
            using (NeoClient client = Open(Schema("Write")))
            {
                NeoSchemaClass statics = client.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == "ReviewStoredBoxes");
                var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Session);
                try
                {
                    TypeBinding integer = TypeBinding.Closed(new TypeHead(MemberKind.Int, true));
                    TypeBinding list = TypeBinding.Closed(new TypeHead(MemberKind.List, true), new Dictionary<string, TypeBinding> { ["0"] = integer });
                    TypeBinding Pair(TypeBinding a, TypeBinding b) => TypeBinding.Closed(new TypeHead(MemberKind.Tuple, true),
                        new Dictionary<string, TypeBinding> { ["0"] = a, ["1"] = b });
                    RuntimeTuple Tuple(TypeBinding type, object a, object b) => new(new[] { a, b }, (TupleTypeInfo)NeoTypeBindings.ToTypeInfo(type));
                    TypeBinding ints = Pair(integer, integer);
                    foreach (string name in new[] { "Tuple", "Nested", "Deep", "Replacement" })
                    {
                        var member = (ClassMember)client.members[statics.schema[name]];
                        TypeBinding type = name == "Tuple" ? ints : name == "Deep" ? Pair(ints, list) : Pair(list, integer);
                        RuntimeTuple payload = name switch
                        {
                            "Tuple" => Tuple(type, 1d, 2d),
                            "Nested" => Tuple(type, new object?[] { 1d, 2d }, 3d),
                            "Deep" => Tuple(type, Tuple(ints, 1d, 2d), new object?[] { 3d, 4d }),
                            _ => Tuple(type, new object?[] { 5d, 6d }, 7d),
                        };
                        NeoSchemaClass taker = client.ProjectDataForRuntime.classes[member.DeclaredClassId!];
                        var fields = Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>();
                        var resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client,
                            new ClassTypeInfo { type = MemberKind.Class, required = true, classId = taker.id },
                            taker.constructorIds!.Single(), new[] { "item" }, fields);
                        var created = NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved,
                            new object?[] { NeoBox.Of(type, payload) }, fields, ctx);
                        NeoGeneratedTypesSupport.StaticBinding(client, member.id, NeoValueOwnership.Save)
                            .SetValue(NeoValueWritePayload.FromValueReference(created.value.id));
                    }
                    AssertReviewReturn(client, probe);
                    serialized = client.SerializeSaveData();
                }
                finally { client.ReturnDirectFunctionContext(ctx, null); }
            }
            var stored = Newtonsoft.Json.JsonConvert.DeserializeObject<ProjectSaveData>(serialized)!;
            Assert.That(stored.staticBindings, Has.Count.EqualTo(4));
            var visited = new HashSet<string>();
            void AssertDurableChildren(string id)
            {
                Assert.That(stored.values.ContainsKey(id), Is.True, id);
                if (!visited.Add(id) || stored.values[id] is not ArrayMemberValue array)
                    return;
                Assert.That(array.value, Is.Not.Null);
                foreach (string child in array.value!)
                    AssertDurableChildren(child);
            }
            foreach (string? id in stored.staticBindings.Values)
            {
                MemberValue root = stored.values[id!];
                string argumentId = root.constructorArgs!.Values.Single()!.Value<string>()!;
                var argument = (ArrayMemberValue)stored.values[argumentId];
                Assert.That(argument.valueType!.Head!.Type, Is.EqualTo(MemberKind.Tuple));
                Assert.That(argument.value, Has.Length.EqualTo(2));
                AssertDurableChildren(argumentId);
            }
            // Reopen exactly the SDK's serialized output, without warming or repairing its graph.
            using NeoClient reopened = Open(Schema("Read"), serialized);
            AssertReviewReturn(reopened, probe);
            NeoSchemaClass savedStatics = reopened.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == "ReviewStoredBoxes");
            foreach (string name in new[] { "Tuple", "Nested", "Deep", "Replacement" })
            {
                var item = NeoGeneratedTypesSupport.StaticBinding(reopened, savedStatics.schema[name], NeoValueOwnership.Save)
                    .GetRequiredNode<NeoMemberClass>().Get<NeoMemberObject>("Item");
                object? first = NeoGeneratedTypesSupport.ReadObjectValue(item);
                Assert.That(NeoGeneratedTypesSupport.ReadObjectValue(item), Is.SameAs(first), name);
            }
        }

        public static IEnumerable<string> AggregateConstructorReturns() => Returns().Where(name =>
            name.StartsWith("ConstructorAggregate", StringComparison.Ordinal)
            || name is "ConstructorNullableTupleType" or "ConstructorNestedNullableValues");

        [TestCaseSource(nameof(AggregateConstructorReturns))]
        public void AggregateConstructorReturnsAfterSerializedSaveReplay(string probe)
        {
            // The writing and the reading client share no schema, as in separate runs.
            ProjectData Schema(string side) => NeoTestExport.ReadShared(nameof(AggregateConstructorReturnsAfterSerializedSaveReplay) + side, () =>
            {
                ProjectData data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "p127-types-parity-export.json")));
                foreach (NeoSchemaClass store in data.classes.Values.Where(schema => schema.name.StartsWith("R3", StringComparison.Ordinal) && schema.name.EndsWith("Store", StringComparison.Ordinal)))
                    data.members[store.schema["Value"]].Storage = NeoMemberStorage.Save;
                return data;
            });
            string serialized;
            using (NeoClient client = Open(Schema("Write")))
            {
                var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Session);
                try
                {
                    TypeBinding integer = TypeBinding.Closed(new TypeHead(MemberKind.Int, true));
                    TypeBinding obj = TypeBinding.Closed(new TypeHead(MemberKind.Object, true));
                    TypeBinding text = TypeBinding.Closed(new TypeHead(MemberKind.String, true));
                    TypeBinding list = TypeBinding.Closed(new TypeHead(MemberKind.List, true), new Dictionary<string, TypeBinding> { ["0"] = obj });
                    TypeBinding Pair(TypeBinding a, TypeBinding b) => TypeBinding.Closed(new TypeHead(MemberKind.Tuple, true),
                        new Dictionary<string, TypeBinding> { ["0"] = a, ["1"] = b });
                    RuntimeTuple Tuple(TypeBinding type, object? a, object? b) => new(new[] { a, b }, (TupleTypeInfo)NeoTypeBindings.ToTypeInfo(type));
                    TypeBinding ints = Pair(integer, integer);
                    NeoBox BoxInt(int value) => NeoBox.Of(integer, (double)value);
                    NeoBox BoxTuple() => NeoBox.Of(ints, Tuple(ints, 1d, 2d));
                    NeoBox repeated = BoxTuple();
                    TypeBinding nullableTuple = Pair(text, integer);
                    TypeBinding objectText = Pair(obj, text);
                    TypeBinding nested = Pair(nullableTuple, objectText);
                    var inputs = new Dictionary<string, object?>
                    {
                        ["R3ListStore"] = new object?[] { BoxInt(3), BoxTuple() },
                        ["R3AliasStore"] = new object?[] { repeated, repeated },
                        ["R3TupleStore"] = Tuple(Pair(obj, integer), BoxInt(3), 2d),
                        ["R3DictionaryStore"] = new Dictionary<string, object?> { ["a"] = BoxInt(3), ["b"] = BoxTuple() },
                        ["R3SetStore"] = new object?[] { BoxInt(3), BoxTuple() },
                        ["R3SetReadStore"] = new object?[] { BoxInt(3), BoxTuple() },
                        ["R3NestedStore"] = new object?[] { Tuple(Pair(obj, list), BoxInt(3), new object?[] { BoxTuple(), BoxInt(4) }) },
                        ["R3NullTupleStore"] = NeoBox.Of(nullableTuple, Tuple(nullableTuple, null, 2d)),
                        ["R3NullNestedStore"] = NeoBox.Of(nested, Tuple(nested, Tuple(nullableTuple, null, 2d), Tuple(objectText, BoxInt(3), null))),
                    };
                    foreach (var input in inputs)
                    {
                        NeoSchemaClass store = client.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == input.Key);
                        var member = (ClassMember)client.members[store.schema["Value"]];
                        NeoSchemaClass taker = client.ProjectDataForRuntime.classes[member.DeclaredClassId!];
                        var fields = Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>();
                        var resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client,
                            new ClassTypeInfo { type = MemberKind.Class, required = true, classId = taker.id },
                            taker.constructorIds!.Single(), new[] { "item" }, fields);
                        var created = NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved, new[] { input.Value }, fields, ctx);
                        NeoGeneratedTypesSupport.StaticBinding(client, member.id, NeoValueOwnership.Save)
                            .SetValue(NeoValueWritePayload.FromValueReference(created.value.id));
                    }
                    AssertReviewReturn(client, probe);
                    serialized = client.SerializeSaveData();
                }
                finally { client.ReturnDirectFunctionContext(ctx, null); }
            }
            var stored = Newtonsoft.Json.JsonConvert.DeserializeObject<ProjectSaveData>(serialized)!;
            Assert.That(stored.staticBindings, Has.Count.EqualTo(9));
            foreach (string? id in stored.staticBindings.Values)
            {
                string argumentId = stored.values[id!].constructorArgs!.Values.Single()!.Value<string>()!;
                Assert.That(stored.values.ContainsKey(argumentId), Is.True, "The constructor argument must survive even when its body only reads Count.");
            }
            // The second client gets the untouched serialized SDK Save, with no live object caches.
            using NeoClient reopened = Open(Schema("Read"), serialized);
            AssertReviewReturn(reopened, probe);
        }

        [Test]
        public void ConstructorEnumSetRetainsSelectionIdsAfterSerializedSaveReplay()
        {
            const string constructorId = "enum-set-constructor";
            ProjectData Schema()
            {
                ProjectData data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "p127-types-parity-export.json")));
                NeoSchemaClass taker = data.classes.Values.Single(schema => schema.name == "R3SetReadTake");
                ConstructorRecord constructor = Newtonsoft.Json.JsonConvert.DeserializeObject<ConstructorRecord>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(data.constructors[taker.constructorIds!.Single()]))!;
                constructor.id = constructorId;
                var entry = new EnumTypeInfo { type = MemberKind.Enum, required = true, enumId = data.enums.Values.Single(item => item.name == "Planet").id };
                constructor.argumentTypes[0].entryTypeInfo = entry;
                constructor.action.parameters[2].typeInfo = new LookupTypeInfo { type = MemberKind.Lookup, required = true, entryTypeInfo = entry };
                data.constructors[constructorId] = constructor;
                taker.constructorIds = taker.constructorIds.Append(constructorId).ToArray();
                NeoSchemaClass store = data.classes.Values.Single(schema => schema.name == "R3SetReadStore");
                data.members[store.schema["Value"]].Storage = NeoMemberStorage.Save;
                return data;
            }
            string serialized;
            using (NeoClient client = Open(Schema()))
            {
                NeoSchemaClass store = client.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == "R3SetReadStore");
                var member = (ClassMember)client.members[store.schema["Value"]];
                var fields = Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>();
                var resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client,
                    new ClassTypeInfo { type = MemberKind.Class, required = true, classId = member.DeclaredClassId! },
                    constructorId, new[] { "item" }, fields);
                var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Session);
                try
                {
                    object?[] options = client.ProjectDataForRuntime.enums.Values.Single(item => item.name == "Planet").options.Keys.Take(2).Cast<object?>().ToArray();
                    var created = NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved, new object?[] { options }, fields, ctx);
                    NeoGeneratedTypesSupport.StaticBinding(client, member.id, NeoValueOwnership.Save)
                        .SetValue(NeoValueWritePayload.FromValueReference(created.value.id));
                    AssertReviewReturn(client, "ConstructorAggregateSetReadOnly");
                    serialized = client.SerializeSaveData();
                }
                finally { client.ReturnDirectFunctionContext(ctx, null); }
            }
            using NeoClient reopened = Open(Schema(), serialized);
            AssertReviewReturn(reopened, "ConstructorAggregateSetReadOnly");
        }

        public static IEnumerable<string> NestedSetConstructorReturns() => new[]
        {
            "ConstructorTupleSet", "ConstructorTupleSetDictionary", "ConstructorListSet",
            "ConstructorDictionarySet", "ConstructorTupleListBoxes", "ConstructorTupleDictionaryBox",
        };

        [TestCaseSource(nameof(NestedSetConstructorReturns))]
        public void NestedSetConstructorReturnsAfterSerializedSaveReplay(string probe)
        {
            // The writing and the reading client share no schema, as in separate runs.
            ProjectData Schema(string side) => NeoTestExport.ReadShared(nameof(NestedSetConstructorReturnsAfterSerializedSaveReplay) + side, () =>
            {
                ProjectData data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "p127-types-parity-export.json")));
                foreach (NeoSchemaClass store in data.classes.Values.Where(schema => schema.name.StartsWith("R4", StringComparison.Ordinal) && schema.name.EndsWith("Store", StringComparison.Ordinal)))
                    data.members[store.schema["Value"]].Storage = NeoMemberStorage.Save;
                return data;
            });
            string serialized;
            using (NeoClient client = Open(Schema("Write")))
            {
                var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Session);
                try
                {
                    TypeBinding integer = TypeBinding.Closed(new TypeHead(MemberKind.Int, true));
                    TypeBinding obj = TypeBinding.Closed(new TypeHead(MemberKind.Object, true));
                    TypeBinding text = TypeBinding.Closed(new TypeHead(MemberKind.String, true));
                    TypeBinding Pair(TypeBinding a, TypeBinding b) => TypeBinding.Closed(new TypeHead(MemberKind.Tuple, true),
                        new Dictionary<string, TypeBinding> { ["0"] = a, ["1"] = b });
                    TypeBinding Collection(MemberKind kind) => TypeBinding.Closed(new TypeHead(kind, true),
                        new Dictionary<string, TypeBinding> { ["0"] = obj });
                    TypeBinding dictionary = TypeBinding.Closed(new TypeHead(MemberKind.Dictionary, true),
                        new Dictionary<string, TypeBinding> { ["0"] = text, ["1"] = obj });
                    RuntimeTuple Tuple(TypeBinding type, object? a, object? b) => new(new[] { a, b }, (TupleTypeInfo)NeoTypeBindings.ToTypeInfo(type));
                    TypeBinding ints = Pair(integer, integer);
                    object?[] Boxes() => new object?[] { NeoBox.Of(integer, 3d), NeoBox.Of(ints, Tuple(ints, 1d, 2d)) };
                    Dictionary<string, object?> Dictionary() => new()
                    {
                        ["x"] = NeoBox.Of(integer, 4d)
                    };
                    var inputs = new Dictionary<string, object?>
                    {
                        ["R4TupleSetStore"] = Tuple(Pair(Collection(MemberKind.Set), integer), Boxes(), 2d),
                        ["R4TupleSetDictionaryStore"] = Tuple(Pair(Collection(MemberKind.Set), dictionary), Boxes(), Dictionary()),
                        ["R4ListSetStore"] = new object?[] { Boxes() },
                        ["R4DictionarySetStore"] = new Dictionary<string, object?> { ["x"] = Boxes() },
                        ["R4TupleListBoxesStore"] = Tuple(Pair(Collection(MemberKind.List), integer), Boxes(), 2d),
                        ["R4TupleDictionaryBoxStore"] = Tuple(Pair(dictionary, integer), Dictionary(), 2d),
                    };
                    foreach (var input in inputs)
                    {
                        NeoSchemaClass store = client.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == input.Key);
                        var member = (ClassMember)client.members[store.schema["Value"]];
                        NeoSchemaClass taker = client.ProjectDataForRuntime.classes[member.DeclaredClassId!];
                        var fields = Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>();
                        var resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client,
                            new ClassTypeInfo { type = MemberKind.Class, required = true, classId = taker.id },
                            taker.constructorIds!.Single(), new[] { "item" }, fields);
                        var created = NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved, new[] { input.Value }, fields, ctx);
                        NeoGeneratedTypesSupport.StaticBinding(client, member.id, NeoValueOwnership.Save)
                            .SetValue(NeoValueWritePayload.FromValueReference(created.value.id));
                    }
                    AssertReviewReturn(client, probe);
                    AssertNestedConstructorPayload(client, probe, NeoValueOwnership.Save);
                    serialized = client.SerializeSaveData();
                }
                finally { client.ReturnDirectFunctionContext(ctx, null); }
            }
            var stored = Newtonsoft.Json.JsonConvert.DeserializeObject<ProjectSaveData>(serialized)!;
            Assert.That(stored.staticBindings, Has.Count.EqualTo(6));
            ProjectData schema = Schema("Read");
            var containerEntries = stored.values.Values.Where(row => row.containerId is not null).ToLookup(row => row.containerId!);
            foreach (var binding in stored.staticBindings)
            {
                var root = (ObjectMemberValue)stored.values[binding.Value!];
                var member = (ClassMember)schema.members[binding.Key];
                Assert.That(root.classId, Is.EqualTo(member.DeclaredClassId));
                Assert.That(root.instanceConstructorId, Is.EqualTo(schema.classes[member.DeclaredClassId!].constructorIds!.Single()));
                Assert.That(root.constructorArgs, Has.Count.EqualTo(1));
                string argumentId = root.constructorArgs!.Values.Single()!.Value<string>()!;
                var visited = new HashSet<string>();
                var numbers = new List<double>();
                var boxes = new List<MemberKind>();
                void ReadPayload(string id)
                {
                    Assert.That(stored.values.ContainsKey(id), Is.True, id);
                    if (!visited.Add(id))
                        return;
                    MemberValue row = stored.values[id];
                    if (row.valueType?.Head is { } held)
                        boxes.Add(held.Type);
                    if (row is NumberMemberValue number)
                        numbers.Add(number.value!.Value);
                    if (row is ArrayMemberValue array)
                        foreach (string child in array.value ?? Array.Empty<string>())
                            ReadPayload(child);
                    if (row is ObjectMemberValue dictionaryRow && dictionaryRow.value is not null)
                        foreach (string child in dictionaryRow.value.Values)
                            ReadPayload(child);
                    foreach (MemberValue child in containerEntries[id])
                        ReadPayload(child.id);
                }
                ReadPayload(argumentId);
                string name = schema.classes[root.classId!].name;
                double[] expected = name switch
                {
                    "R4TupleSetTake" or "R4TupleListBoxesTake" => new[] { 3d, 1d, 2d, 2d },
                    "R4TupleSetDictionaryTake" => new[] { 3d, 1d, 2d, 4d },
                    "R4TupleDictionaryBoxTake" => new[] { 4d, 2d },
                    _ => new[] { 3d, 1d, 2d },
                };
                Assert.That(numbers, Is.EquivalentTo(expected), name);
                Assert.That(boxes, Does.Contain(MemberKind.Int), name);
                if (name != "R4TupleDictionaryBoxTake")
                    Assert.That(boxes, Does.Contain(MemberKind.Tuple), name);
            }
            // Reopen the untouched SDK output with a new client and no live value caches.
            using NeoClient reopened = Open(schema, serialized);
            AssertReviewReturn(reopened, probe);
            AssertNestedConstructorPayload(reopened, probe, NeoValueOwnership.Save);
        }

        private static void AssertNestedConstructorPayload(NeoClient client, string probe, NeoValueOwnership ownership)
        {
            string storeName = "R4" + probe.Substring("Constructor".Length) + "Store";
            NeoSchemaClass store = client.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == storeName);
            var item = NeoGeneratedTypesSupport.StaticBinding(client, store.schema["Value"], ownership)
                .GetRequiredNode<NeoMemberClass>().Get<NeoMember>("Item");
            var ctx = client.RentDirectFunctionContext(item.ownership);
            try
            {
                object? payload = NSGetterEvaluator.ResolveHostCollection(
                    NSGetterEvaluator.UnwrapRow(item.value!, ctx, item.ownership, item.member), ctx);
                var numbers = new List<double>();
                var boxes = new List<MemberKind>();
                void Read(object? value)
                {
                    switch (value)
                    {
                        case NeoBox box:
                            boxes.Add(box.ValueType.Head!.Type);
                            Read(NSGetterEvaluator.ResolveHostCollection(box.Payload, ctx));
                            break;
                        case Dictionary<string, object?> dictionary:
                            foreach (object? child in dictionary.Values)
                                Read(child);
                            break;
                        case IEnumerable<object?> sequence:
                            foreach (object? child in sequence)
                                Read(child);
                            break;
                        case double or int:
                            numbers.Add(Convert.ToDouble(value));
                            break;
                        default:
                            Assert.Fail($"{probe}: unexpected constructor payload {value} ({value?.GetType()}).");
                            break;
                    }
                }
                Read(payload);
                double[] expected = probe switch
                {
                    "ConstructorTupleSet" or "ConstructorTupleListBoxes" => new[] { 3d, 1d, 2d, 2d },
                    "ConstructorTupleSetDictionary" => new[] { 3d, 1d, 2d, 4d },
                    "ConstructorTupleDictionaryBox" => new[] { 4d, 2d },
                    _ => new[] { 3d, 1d, 2d },
                };
                Assert.That(numbers, Is.EquivalentTo(expected), probe);
                MemberKind[] expectedBoxes = probe switch
                {
                    "ConstructorTupleSetDictionary" => new[] { MemberKind.Int, MemberKind.Tuple, MemberKind.Int },
                    "ConstructorTupleDictionaryBox" => new[] { MemberKind.Int },
                    _ => new[] { MemberKind.Int, MemberKind.Tuple },
                };
                Assert.That(boxes, Is.EquivalentTo(expectedBoxes), probe);
            }
            finally { client.ReturnDirectFunctionContext(ctx, null); }
        }

        public static IEnumerable<string> BoxedSetConstructorReturns() => new[]
        {
            "ConstructorBoxedTupleSetPayload", "ConstructorBoxedListSetPayload", "ConstructorBoxedDictionarySetPayload",
            "ConstructorNestedBoxedTupleSetPayload", "ConstructorNestedTupleSetPayload", "ConstructorBoxedSetPayload",
            "ConstructorBoxedTupleSetDictionaryPayload", "ConstructorBoxedNullableSetListPayload", "ConstructorBoxedEmptySetPayload",
        };

        [TestCaseSource(nameof(BoxedSetConstructorReturns))]
        public void BoxedSetConstructorReturnsAfterSerializedSaveReplay(string probe)
        {
            string storeName = "R5" + probe.Substring("Constructor".Length).Replace("Payload", "Store");
            // The writing and the reading client share no schema, as in separate runs.
            ProjectData Schema(string side) => NeoTestExport.ReadShared(nameof(BoxedSetConstructorReturnsAfterSerializedSaveReplay) + side, () =>
            {
                ProjectData data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "p127-types-parity-export.json")));
                foreach (NeoSchemaClass store in data.classes.Values.Where(schema => schema.name.StartsWith("R5", StringComparison.Ordinal) && schema.name.EndsWith("Store", StringComparison.Ordinal)))
                    data.members[store.schema["Value"]].Storage = NeoMemberStorage.Save;
                return data;
            });
            string serialized;
            using (NeoClient client = Open(Schema("Write")))
            {
                var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Session);
                try
                {
                    TypeBinding integer = TypeBinding.Closed(new TypeHead(MemberKind.Int, true));
                    TypeBinding obj = TypeBinding.Closed(new TypeHead(MemberKind.Object, true));
                    TypeBinding text = TypeBinding.Closed(new TypeHead(MemberKind.String, true));
                    TypeBinding Pair(TypeBinding a, TypeBinding b) => TypeBinding.Closed(new TypeHead(MemberKind.Tuple, true),
                        new Dictionary<string, TypeBinding> { ["0"] = a, ["1"] = b });
                    TypeBinding Collection(MemberKind kind, TypeBinding entry) => TypeBinding.Closed(new TypeHead(kind, true),
                        new Dictionary<string, TypeBinding> { ["0"] = entry });
                    TypeBinding DictionaryType(TypeBinding entry) => TypeBinding.Closed(new TypeHead(MemberKind.Dictionary, true),
                        new Dictionary<string, TypeBinding> { ["0"] = text, ["1"] = entry });
                    RuntimeTuple Tuple(TypeBinding type, object? a, object? b) => new(new[] { a, b }, (TupleTypeInfo)NeoTypeBindings.ToTypeInfo(type));
                    TypeBinding ints = Pair(integer, integer);
                    TypeBinding set = Collection(MemberKind.Set, obj);
                    TypeBinding setTuple = Pair(set, integer);
                    RuntimeSet Set(bool empty = false) => NSGetterEvaluator.MakeRuntimeSet(empty ? Array.Empty<object?>()
                        : new object?[] { NeoBox.Of(integer, 3d), NeoBox.Of(ints, Tuple(ints, 1d, 2d)) }, false, false, ctx);
                    RuntimeTuple TupleSet() => Tuple(setTuple, Set(), 7d);
                    TypeBinding objectDictionary = DictionaryType(obj);
                    NeoBox input = probe switch
                    {
                        "ConstructorBoxedTupleSetPayload" => NeoBox.Of(setTuple, TupleSet()),
                        "ConstructorBoxedListSetPayload" => NeoBox.Of(Collection(MemberKind.List, set), new object?[] { Set() }),
                        "ConstructorBoxedDictionarySetPayload" => NeoBox.Of(DictionaryType(set), new Dictionary<string, object?> { ["x"] = Set() }),
                        "ConstructorNestedBoxedTupleSetPayload" => NeoBox.Of(Pair(obj, integer), Tuple(Pair(obj, integer), NeoBox.Of(setTuple, TupleSet()), 9d)),
                        "ConstructorNestedTupleSetPayload" => NeoBox.Of(Pair(setTuple, integer), Tuple(Pair(setTuple, integer), TupleSet(), 9d)),
                        "ConstructorBoxedSetPayload" => NeoBox.Of(set, Set()),
                        "ConstructorBoxedTupleSetDictionaryPayload" => NeoBox.Of(Pair(set, objectDictionary), Tuple(Pair(set, objectDictionary), Set(), new Dictionary<string, object?> { ["x"] = NeoBox.Of(integer, 4d) })),
                        // Box type identity erases reference annotations; its payload view still admits null Set entries.
                        "ConstructorBoxedNullableSetListPayload" => NeoBox.Of(Collection(MemberKind.List, set), new object?[] { Set(), null }),
                        "ConstructorBoxedEmptySetPayload" => NeoBox.Of(set, Set(empty: true)),
                        _ => throw new ArgumentOutOfRangeException(nameof(probe)),
                    };
                    NeoSchemaClass store = client.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == storeName);
                    var member = (ClassMember)client.members[store.schema["Value"]];
                    NeoSchemaClass taker = client.ProjectDataForRuntime.classes[member.DeclaredClassId!];
                    var fields = Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>();
                    var resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client,
                        new ClassTypeInfo { type = MemberKind.Class, required = true, classId = taker.id },
                        taker.constructorIds!.Single(), new[] { "item" }, fields);
                    var created = NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved, new object?[] { input }, fields, ctx);
                    NeoGeneratedTypesSupport.StaticBinding(client, member.id, NeoValueOwnership.Save)
                        .SetValue(NeoValueWritePayload.FromValueReference(created.value.id));
                    AssertReviewReturn(client, probe);
                    serialized = client.SerializeSaveData();
                }
                finally { client.ReturnDirectFunctionContext(ctx, null); }
            }
            var stored = Newtonsoft.Json.JsonConvert.DeserializeObject<ProjectSaveData>(serialized)!;
            Assert.That(stored.staticBindings, Has.Count.EqualTo(1));
            var root = (ObjectMemberValue)stored.values[stored.staticBindings.Values.Single()!];
            Assert.That(root.instanceConstructorId, Is.Not.Null.And.Not.Empty);
            Assert.That(root.constructorArgs, Has.Count.EqualTo(1));
            string argumentId = root.constructorArgs!.Values.Single()!.Value<string>()!;
            Assert.That(stored.values[argumentId].valueType, Is.Not.Null);
            var entries = stored.values.Values.Where(row => row.containerId is not null).ToLookup(row => row.containerId!);
            var visited = new HashSet<string>();
            var numbers = new List<double>();
            void ReadPayload(string id)
            {
                Assert.That(stored.values.ContainsKey(id), Is.True, id);
                if (!visited.Add(id))
                    return;
                MemberValue row = stored.values[id];
                if (row is NumberMemberValue number)
                    numbers.Add(number.value!.Value);
                if (row is ArrayMemberValue array)
                    foreach (string child in array.value ?? Array.Empty<string>())
                        ReadPayload(child);
                if (row is ObjectMemberValue dictionary && dictionary.value is not null)
                    foreach (string child in dictionary.value.Values)
                        ReadPayload(child);
                foreach (MemberValue child in entries[id])
                    ReadPayload(child.id);
            }
            ReadPayload(argumentId);
            double[] expected = probe switch
            {
                "ConstructorBoxedTupleSetPayload" => new[] { 3d, 1d, 2d, 7d },
                "ConstructorNestedBoxedTupleSetPayload" or "ConstructorNestedTupleSetPayload" => new[] { 3d, 1d, 2d, 7d, 9d },
                "ConstructorBoxedTupleSetDictionaryPayload" => new[] { 3d, 1d, 2d, 4d },
                "ConstructorBoxedEmptySetPayload" => Array.Empty<double>(),
                _ => new[] { 3d, 1d, 2d },
            };
            Assert.That(numbers, Is.EquivalentTo(expected), probe);
            using NeoClient reopened = Open(Schema("Read"), serialized);
            AssertReviewReturn(reopened, probe);
        }

        private static void AssertReviewReturn(NeoClient client, string probe)
        {
            object? value = InvokeProbe(client, probe);
            JToken actual = value is null ? JValue.CreateNull() : JToken.FromObject(value);
            JToken expected = Fixture()["returns"]![probe]!;
            if (expected.Type is JTokenType.Integer or JTokenType.Float)
                Assert.That(actual.Value<double>(), Is.EqualTo(expected.Value<double>()), probe);
            else
                Assert.That(JToken.DeepEquals(expected, actual), Is.True, $"{probe}: {actual}");
        }

        [TestCaseSource(nameof(Refuses))]
        public void ProbeRefuses(string probe)
        {
            using NeoClient client = Client();
            string message = Assert.Catch(() => InvokeProbe(client, probe))!.Message;
            StringAssert.Contains(Fixture()["refuses"]![probe]!.Value<string>(), message);
            if (probe is "UnplacedStaticTwoSlots" or "UnplacedNestedTwoSlotsPlaced")
            {
                string holder = probe == "UnplacedStaticTwoSlots" ? "UgFarm" : "UgWorld.One";
                StringAssert.Contains($"A value of type 'UgCat' is already owned by '{holder}.Cats[1]' and cannot be attached to '{holder}.Pet'. Call Clone() explicitly.", message);
            }
            if (probe == "Om_SC_RtWhole")
                StringAssert.Contains("A value of type 'OmNg' is already owned by 'ScRt.B' and cannot be attached to 'ScRt.T'. Call Clone() explicitly.", message);
        }

        /// <summary>
        /// P109 §4. A generic static's initializer that takes another static's
        /// constructed child throws because the child is already owned.
        /// </summary>
        [TestCase("Om_SC_GS")]
        [TestCase("Om_SC_GO")]
        [TestCase("Om_SC_GL")]
        [TestCase("Om_SC_GD")]
        public void GenericStaticRefusesAnotherStaticsChild(string probe)
        {
            using NeoClient client = Client();
            Exception error = Assert.Catch(() => InvokeProbe(client, probe))!;
            Exception cause = error;
            while (cause.InnerException is not null)
                cause = cause.InnerException;
            StringAssert.Contains("is already owned by", cause.Message, error.ToString());
        }

        /// <summary>
        /// P127 §8.1. A graph the host holds after an invocation is placed,
        /// though no slot holds it, so storing it in the next one checks what
        /// it shares: a row a static owns refuses.
        /// </summary>
        [Test]
        public void HostHeldGraphRefusesARowAStaticOwns()
        {
            using NeoClient client = Client();
            object? held = InvokeProbe(client, "HostShared");
            Exception error = Assert.Catch(() => NeoMemberNSFunction.GetOrCreateStatic(client, Probe(client, "HostPlaced").id)
                .InvokeStatic(new[] { held }))!;
            Exception cause = error;
            while (cause.InnerException is not null)
                cause = cause.InnerException;
            StringAssert.Contains("is already owned by", cause.Message, error.ToString());
        }

        [Test]
        public void CSharpBoxesAnIntArgumentToAnObjectParameter()
        {
            using var app = new Parity.TestProjectNeo(Client());

            Assert.AreEqual(5, Parity.Probe.Unbox(5));
        }

        [Test]
        public void CSharpInvokesCollectionBuiltinsThroughGeneratedMethods()
        {
            using var app = new Parity.TestProjectNeo(Client());
            Assert.IsTrue(Parity.Probe.BuiltinDictionaryEquality());
            Assert.IsTrue(Parity.Probe.BuiltinSetEquality());
            Assert.IsTrue(Parity.Probe.BuiltinReadOnly());
        }

        [Test]
        public void CSharpWritesANullListDefault()
        {
            using var app = new Parity.TestProjectNeo(Client());
            var holder = new Parity.NlHolder();
            Parity.IReadOnlyNlHolder view = holder;
            Assert.IsNull(view.L);
            Assert.IsNull(view.S);
            CollectionAssert.AreEqual(new[] { 1 }, holder.Filled!);

            var source = new Parity.NlHolder(
                L: new[] { new Parity.NlCat() }, S: new[] { 3 }, Filled: Array.Empty<int>());
            Assert.IsNotNull(source.Filled);
            Assert.AreEqual(0, source.Filled!.Count);
            holder.L = source.L;
            holder.S = source.S;
            Assert.AreEqual(1, view.L!.Count);
            Assert.IsFalse(holder.S!.Add(3));
            Assert.IsTrue(holder.S.Add(7));
            CollectionAssert.AreEqual(new[] { 3 }, source.S!);
            holder.L!.Clear();
            Assert.AreEqual(0, view.L!.Count);
            Assert.AreEqual(1, source.L!.Count);

            holder.L = null;
            holder.S = null;
            holder.Filled = null;
            Assert.IsNull(view.L);
            Assert.IsNull(view.S);
            Assert.IsNull(view.Filled);

            var nested = new Parity.NlNest();
            Assert.IsNull(nested.Val);
            var populated = new Parity.NlNest(new[] { new[] { 3, 5 } });
            nested.Val = populated.Val;
            CollectionAssert.AreEqual(new[] { 3, 5 }, nested.Val![0]);
            nested.Val = null;
            Assert.IsNull(nested.Val);
        }

        [Test]
        public void CSharpNullableStaticListAndDictionaryDistinguishNullFromEmpty()
        {
            using var app = new Parity.TestProjectNeo(Client());
            Assert.IsNull(Parity.NlStore.Plain);
            Parity.NlStore.Plain = new Parity.NlHolder().Filled;
            CollectionAssert.AreEqual(new[] { 1 }, Parity.NlStore.Plain!);
            Parity.NlStore.Plain = null;
            Assert.IsNull(Parity.NlStore.Plain);

            var holder = new Parity.NullableDictionaryDefault();
            Assert.IsNull(holder.Items);
            var source = new Parity.NullableDictionaryDefault(new Dictionary<string, int> { ["a"] = 2 });
            holder.Items = source.Items;
            Assert.IsTrue(holder.Items!.ContainsValue(2));
            holder.Items!.Clear();
            Assert.AreEqual(0, holder.Items!.Count);
            Assert.AreEqual(2, source.Items!["a"]);
            holder.Items = null;
            Assert.IsNull(holder.Items);
        }

        [Test]
        public void StoredBoxConstructorArgumentRecordsTheExistingRow()
        {
            using NeoClient client = Client();
            NeoSchemaClass taker = client.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == "Taker");
            var row = new NumberMemberValue
            {
                id = "stored-constructor-box",
                value = 7,
                valueType = TypeBinding.Closed(new TypeHead(MemberKind.Int, true)),
            };
            client.SetWritableValue(NeoValueOwnership.Session, row);
            NSGetterEvaluator.Context ctx = client.RentDirectFunctionContext(NeoValueOwnership.Session);
            try
            {
                var slot = new ObjectMember { id = "box-slot", name = "Box", kind = MemberKind.Object };
                object? box = NSGetterEvaluator.UnwrapRow(row, ctx, NeoValueOwnership.Session, slot);
                var fields = Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>();
                var resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client,
                    new ClassTypeInfo { type = MemberKind.Class, required = true, classId = taker.id },
                    taker.constructorIds!.Single(), new[] { "item" }, fields);
                var created = NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved, new[] { box }, fields, ctx);
                Assert.That(created.value.constructorArgs!.Values.Single()!.Value<string>(), Is.EqualTo(row.id));
            }
            finally
            {
                client.ReturnDirectFunctionContext(ctx, null);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConstructorArgumentsSurviveSerializedSaveReplay(bool outArgument)
        {
            ProjectData Schema()
            {
                ProjectData data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "p127-types-parity-export.json")));
                NeoSchemaClass taker = data.classes.Values.Single(schema => schema.name == "Taker");
                if (outArgument)
                {
                    ConstructorRecord constructor = data.constructors[taker.constructorIds!.Single()];
                    constructor.argumentTypes[0].mode = NeoParameterModeKind.Out;
                    var assignment = new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        operatorValue = "=",
                        target = new WriteTarget { pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__arg_0__" }, typeInfo = new ObjectTypeInfo { type = MemberKind.Object, required = true }, writability = WritabilityKind.Local },
                        pointer = new BoxPointer
                        {
                            type = PointerKind.Box,
                            sourceType = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                            pointer = new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true }, value = new JValue(7) } },
                        },
                    };
                    constructor.action.instructions = new Instruction[] { assignment }.Concat(constructor.action.instructions).ToArray();
                    foreach (ObjectMemberValue row in data.values.Values.OfType<ObjectMemberValue>())
                        if (row.instanceConstructorId == constructor.id)
                            row.constructorArgs!["__arg_0__"] = new JObject { ["out"] = true };
                }
                var save = (ClassMember)data.members[data.project.rootSaveFileMemberId];
                data.classes[save.DeclaredClassId!].schema["SavedTaker"] = "saved-taker";
                data.members["saved-taker"] = new ClassMember
                {
                    id = "saved-taker",
                    name = "SavedTaker",
                    projectId = data.project.id,
                    kind = MemberKind.Class,
                    DeclaredClassId = taker.id,
                    Requirement = NeoMemberRequirementKind.Optional,
                };
                return data;
            }
            string serialized;
            using (NeoClient client = Open(Schema()))
            {
                NeoSchemaClass taker = client.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == "Taker");
                var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Session);
                try
                {
                    var list = TypeBinding.Closed(new TypeHead(MemberKind.List, true), new Dictionary<string, TypeBinding>
                    {
                        ["0"] = TypeBinding.Closed(new TypeHead(MemberKind.Int, true)),
                    });
                    var fields = Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>();
                    var resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client,
                        new ClassTypeInfo { type = MemberKind.Class, required = true, classId = taker.id },
                        taker.constructorIds!.Single(), new[] { "item" }, fields);
                    NeoOutReference output = NeoOutReference.Discard();
                    var created = NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved,
                        new object?[] { outArgument ? (object)output : NeoBox.Of(list, new object?[] { 1d, 2d }) }, fields, ctx);
                    if (outArgument)
                    {
                        Assert.That(((NeoBox)output.Read()!).Payload, Is.EqualTo(7d));
                        Assert.That(JToken.DeepEquals(created.value.constructorArgs!["__arg_0__"], new JObject { ["out"] = true }), Is.True);
                    }
                    NeoGeneratedTypesSupport.SetValue(client.save, "SavedTaker", NeoValueWritePayload.FromValueReference(created.value.id));
                    serialized = client.SerializeSaveData();
                }
                finally { client.ReturnDirectFunctionContext(ctx, null); }
            }
            using NeoClient reopened = Open(Schema(), serialized);
            var item = reopened.save.Get<NeoMemberClass>("SavedTaker").Get<NeoMemberObject>("Item");
            if (outArgument)
                Assert.That(NeoGeneratedTypesSupport.ReadObjectValue(item), Is.EqualTo(7));
            else
            {
                var values = (System.Collections.IEnumerable)NeoGeneratedTypesSupport.ReadObjectValue(item)!;
                Assert.That(values.Cast<object>().ToArray(), Is.EqualTo(new object[] { 1, 2 }));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TupleConstructorArgumentsAdoptFreshChildrenAndRefuseOwnedChildren(bool owned)
        {
            using NeoClient client = Client();
            NeoSchemaClass taker = client.ProjectDataForRuntime.classes.Values.Single(schema => schema.name == "Taker");
            var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Session);
            try
            {
                TypeBinding integer = TypeBinding.Closed(new TypeHead(MemberKind.Int, true));
                TypeBinding list = TypeBinding.Closed(new TypeHead(MemberKind.List, true), new Dictionary<string, TypeBinding> { ["0"] = integer });
                TypeBinding tuple = TypeBinding.Closed(new TypeHead(MemberKind.Tuple, true), new Dictionary<string, TypeBinding> { ["0"] = list, ["1"] = integer });
                var fields = Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>();
                var resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client,
                    new ClassTypeInfo { type = MemberKind.Class, required = true, classId = taker.id },
                    taker.constructorIds!.Single(), new[] { "item" }, fields);
                var child = new object?[] { 1d };
                if (owned)
                    NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved, new object?[] { NeoBox.Of(list, child) }, fields, ctx);
                var box = NeoBox.Of(tuple, new RuntimeTuple(new object?[] { child, 2d }, (TupleTypeInfo)NeoTypeBindings.ToTypeInfo(tuple)));
                if (owned)
                {
                    int before = client.sessionValues.Count;
                    var error = Assert.Throws<NSGetterRuntimeError>(() => NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved, new object?[] { box }, fields, ctx))!;
                    Assert.That(error.Message, Is.EqualTo("Writing a boxed (List<int>, int) into constructor argument '__arg_0__' would share a collection already owned by another slot. Call Clone() or use Reference."));
                    Assert.That(client.sessionValues.Count, Is.EqualTo(before));
                }
                else
                {
                    NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(resolved, new object?[] { box }, fields, ctx);
                    Assert.That(NSGetterEvaluator.FindRowReference(child, ctx), Is.Not.Null);
                }
            }
            finally
            {
                client.ReturnDirectFunctionContext(ctx, null);
            }
        }

        // The Om_CA_Dict cases add a key to a stored boxed dictionary. Its row keeps
        // the changed dictionary, so the next client of the same schema would read it.
        private static NeoClient ProbeClient(string probe) =>
            Client(ownCopy: probe.StartsWith("Om_CA_Dict", StringComparison.Ordinal));

        private static NeoClient Client(bool ownCopy = false)
        {
            Assert.That(Directory.Exists(Path.Combine(PackageRoot, "P127TypesParity/Generated")), Is.True, "Vendor the compiled types generated artifact.");
            string export = Path.Combine(PackageRoot, "p127-types-parity-export.json");
            return Open(ownCopy ? NeoTestExport.Read(File.ReadAllText(export)) : NeoTestExport.ReadShared(export));
        }

        // A constructor argument's stored strings resolve at load, when its instance replays.
        private static NeoClient Open(ProjectData data, string? serialized = null) =>
            NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: serialized, assumeCurrentSchema: false,
                localization: NeoTestExport.Localization(data, Path.Combine(PackageRoot, "p127-types-parity-export.locale.json")));

        private static JObject Fixture() =>
            NeoTestExport.ReadJson(Path.Combine(PackageRoot, "p127-types-parity-fixture.json"));

        private static NSFunctionMember Probe(NeoClient client, string name) =>
            (NSFunctionMember)client.members.Values.Single(member => member is NSFunctionMember && member.name == name);

        private static object? InvokeProbe(NeoClient client, string name) =>
            NeoMemberNSFunction.GetOrCreateStatic(client, Probe(client, name).id).InvokeStatic(Array.Empty<object?>());
    }
}
