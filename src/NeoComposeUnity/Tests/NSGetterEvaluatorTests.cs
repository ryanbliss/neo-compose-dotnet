// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using Assets.Scripts.Neo;
using NUnit.Framework;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.TestTools;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Integration coverage for the NSProperty evaluator port. The synth
    /// fixture's three NSProperty members
    /// (<c>member-score</c>, <c>member-manifest</c>, <c>member-active</c>)
    /// were authored on the TS side specifically to exercise every
    /// pointer kind, both operations, and the major function variants
    /// (where, count). Running them through
    /// <see cref="NeoMemberNSProperty.Compute"/> verifies that the
    /// C# evaluator produces the same value the TS evaluator would.
    ///
    /// <para>This isn't comprehensive parity coverage with the TS
    /// 80-case test suite — that's a follow-up. These tests pin the
    /// happy paths through every pointer kind plus a handful of
    /// runtime-error edge cases.</para>
    /// </summary>
    public partial class NSGetterEvaluatorTests
    {
        [Test]
        public void SettlingResizedListsKeepsLiveAliasesUntilRemoval()
        {
            var aliases = new NSGetterEvaluator.RowAliasIndex();
            var row = new NSGetterEvaluator.RowReference("items", NeoValueOwnership.Save);
            var held = new List<object>();
            for (int i = 0; i < 48; i++)
            {
                var array = new object?[i];
                held.Add(array);
                aliases.Add(array, row);
                aliases.Settle(array, row);
            }
            var current = new List<object>();
            aliases.GetPatchableInto(row.ownership, row.valueId, current);
            Assert.IsEmpty(current);
            aliases.GetInto(row.ownership, row.valueId, current);
            CollectionAssert.AreEquivalent(held, current);
            aliases.Remove(row.ownership, row.valueId);
            Assert.IsEmpty(aliases.Get(row.ownership, row.valueId));
        }

        private const string PackageRoot =
            "Packages/com.ryanbliss.neocompose/Tests";

        private static string LoadFixture(string fileName)
        {
            return File.ReadAllText(Path.Combine(PackageRoot, fileName));
        }

        private static NeoClient LoadClient()
        {
            return NeoTestSaveStack.LoadClient(LoadFixture("synth-example.json"));
        }

        [Test]
        public void ScalarBoxCachePreservesBitsAndDoesNotSerializeRuntimeState()
        {
            using var client = LoadClient();
            var context = new NSGetterEvaluator.Context(client, null, null);
            var row = new NumberMemberValue { id = "number", value = 0d };
            object first = NSGetterEvaluator.UnwrapRow(row, context)!;
            Assert.That(NSGetterEvaluator.UnwrapRow(row, context), Is.SameAs(first));
            row.value = System.BitConverter.Int64BitsToDouble(long.MinValue);
            Assert.That(System.BitConverter.DoubleToInt64Bits((double)NSGetterEvaluator.UnwrapRow(row, context)!), Is.EqualTo(long.MinValue));
            row.value = null;
            Assert.That(NSGetterEvaluator.UnwrapRow(row, context), Is.Null);
            row.value = 42;
            Assert.That(NSGetterEvaluator.UnwrapRow(row, context), Is.EqualTo(42));
            var json = Newtonsoft.Json.Linq.JObject.FromObject(row);
            Assert.That(json.Property("BoxedValue"), Is.Null);
            Assert.That(json.Property("cachedNumber"), Is.Null);
        }

        [Test]
        public void EnumLiteral_SharesOneArrayAcrossEvaluations()
        {
            // An enum option literal converts once, and nothing writes an
            // enum value in place, so every evaluation reads the same array.
            using var client = LoadClient();
            var context = new NSGetterEvaluator.Context(client, null, null);
            var literal = new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = new EnumTypeInfo { type = MemberKind.Enum, required = true, enumId = "enum" },
                    value = new JArray("option-a"),
                },
            };
            var scope = new Dictionary<string, object?>();

            var first = (object?[])NSGetterEvaluator.EvaluatePointer(literal, scope, context)!;

            CollectionAssert.AreEqual(new object?[] { "option-a" }, first);
            Assert.AreSame(first, NSGetterEvaluator.EvaluatePointer(literal, scope, context));
        }

        [Test]
        public void MemberDispatchIndexesAreSharedAcrossCallsAndClearedWithSchemaChanges()
        {
            var data = NeoTestExport.Read(LoadFixture("synth-example.json"))!;
            data.classes["wide"] = new NeoSchemaClass { id = "wide", name = "Wide", schema = new Dictionary<string, string>() };
            for (int i = 0; i < 2000; i++)
            {
                string key = "Field" + i;
                data.classes["wide"].schema[key] = key;
                data.members[key] = new IntMember { id = key, name = key, kind = MemberKind.Int };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var last = client.ResolveInstanceSurfaceMember("wide", "Field1999");
            Assert.AreEqual("Field1999", last!.memberId);
            Assert.AreSame(last, client.ResolveInstanceSurfaceMember("wide", "Field1999"));
            Assert.IsNull(client.ResolveClassNode("wide").SurfaceMember("fIELD1999"));
            data.classes["wide"].schema["field1999"] = "Field1";
            Assert.IsNotNull(client.FindSchemaPlacement("Field1999"));
            Assert.IsNull(client.FindSchemaPlacement("not-a-member"));
            var firstContext = client.CreateGetterContext(NeoValueOwnership.Session);
            firstContext.callableDispatchCache[("wide", "Method")] = "original";
            Assert.AreSame(firstContext.callableDispatchCache, client.CreateGetterContext(NeoValueOwnership.Save).callableDispatchCache);
            data.classes["wide"].schema["Field1999"] = "Field0";
            client.InvalidateSchemaResolutionCaches();
            Assert.AreEqual("Field0", client.ResolveInstanceSurfaceMember("wide", "Field1999")!.memberId);
            Assert.AreEqual("Field1", client.ResolveClassNode("wide").SurfaceMember("field1999")!.memberId);
            Assert.IsNull(client.ResolveClassNode("wide").SurfaceMember("FIELD1999"));
            Assert.IsEmpty(firstContext.callableDispatchCache);
            Assert.IsNull(client.FindSchemaPlacement("Field1999"));
            Assert.IsNotNull(client.FindSchemaPlacement("Field0"));
        }

        private static NSPropertyMember RequireNSGetter(NeoClient client, string id)
        {
            if (!client.TryGetMember(id, out NSPropertyMember? member))
            {
                Assert.Fail($"Fixture is missing NSPropertyMember '{id}'");
                throw new System.InvalidOperationException("unreachable");
            }
            return member;
        }

        private static T RequireMember<T>(NeoClient client, string id)
            where T : NeoCompose.Runtime.Json.Member
        {
            if (!client.TryGetMember(id, out T? member))
            {
                Assert.Fail($"Fixture is missing member '{id}' of type {typeof(T).Name}");
                throw new System.InvalidOperationException("unreachable");
            }
            return member;
        }

        [Test]
        public void ScalarReadsDoNotAllocateIdentityIndexesAndObserveCurrentValues()
        {
            using var client = LoadClient();
            var context = new NSGetterEvaluator.Context(client, null, null);
            var number = new NumberMemberValue { id = "scalar-number", value = 1 };
            var boolean = new BoolMemberValue { id = "scalar-bool", value = false };
            var text = new StringMemberValue { id = "scalar-text", value = "before" };
            Assert.That(NSGetterEvaluator.UnwrapRow(number, context), Is.EqualTo(1));
            Assert.That(NSGetterEvaluator.UnwrapRow(boolean, context), Is.False);
            Assert.That(NSGetterEvaluator.UnwrapRow(text, context), Is.EqualTo("before"));
            number.value = 2;
            boolean.value = true;
            text.value = "after";
            Assert.That(NSGetterEvaluator.UnwrapRow(number, context), Is.EqualTo(2));
            Assert.That(NSGetterEvaluator.UnwrapRow(boolean, context), Is.True);
            Assert.That(NSGetterEvaluator.UnwrapRow(text, context), Is.EqualTo("after"));
            long before = System.GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                NSGetterEvaluator.UnwrapRow(number, context);
            Assert.That(System.GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(40000),
                "Only the numeric result may be boxed; reads must not construct string keys or row indexes.");
            Assert.That(context.rowUnwrapCache, Is.Empty);
        }

        [Test]
        public void CachedRowWriteAndEvictionOnlyVisitThatRowsAliases()
        {
            using var client = LoadClient();
            var context = new NSGetterEvaluator.Context(client, null, null);
            var changed = new ObjectMemberValue
            {
                id = "changed-row",
                classId = "before",
                value = new Dictionary<string, string> { ["Field"] = "before-child" }
            };
            var alias = (IDictionary<string, object?>)NSGetterEvaluator.UnwrapRow(changed, context, NeoValueOwnership.Save)!;
            // Invalidation leaves a local alias alive while the next read creates
            // another canonical CLR object for the same row.
            NSGetterEvaluator.InvalidateCachedCollection(changed.id, NeoValueOwnership.Save, context);
            var current = (IDictionary<string, object?>)NSGetterEvaluator.UnwrapRow(changed, context, NeoValueOwnership.Save)!;
            var sessionAlias = NSGetterEvaluator.UnwrapRow(changed, context, NeoValueOwnership.Session)!;
            for (int i = 0; i < 5000; i++)
                NSGetterEvaluator.UnwrapRow(new ObjectMemberValue
                {
                    id = "unrelated-" + i,
                    value = new Dictionary<string, string>()
                }, context, NeoValueOwnership.Save);
            var updated = new ObjectMemberValue
            {
                id = changed.id,
                classId = "after",
                value = new Dictionary<string, string> { ["Field"] = "after-child" }
            };
            NSGetterEvaluator.RefreshCachedRowAfterWrite(updated, context, NeoValueOwnership.Save);
            long before = System.GC.GetAllocatedBytesForCurrentThread();
            NSGetterEvaluator.RefreshCachedRowAfterWrite(updated, context, NeoValueOwnership.Save);
            long allocated = System.GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(allocated, Is.LessThan(32768), "A one-row write must not snapshot all 5000 unrelated aliases.");
            Assert.That(alias["Field"], Is.EqualTo("after-child"));
            Assert.That(current["Field"], Is.EqualTo("after-child"));
            Assert.That(((IDictionary<string, object?>)sessionAlias)["Field"], Is.EqualTo("before-child"));
            Assert.That(context.rowReverseIndex.TryGetValue(alias, out var reference), Is.True);
            Assert.That(reference.classId, Is.EqualTo("after"));
            NSGetterEvaluator.EvictCachedRows(context, NeoValueOwnership.Save, new[] { changed.id });
            Assert.That(context.rowReverseIndex.TryGetValue(alias, out _), Is.False);
            Assert.That(context.rowReverseIndex.TryGetValue(current, out _), Is.False);
            Assert.That(context.rowReverseIndex.TryGetValue(sessionAlias, out _), Is.True);
            Assert.That(context.rowUnwrapCache.Count, Is.EqualTo(5001));
        }

        [TestCase("handler", "inventory", true)]
        [TestCase("other", "inventory", false)]
        [TestCase("handler", "other-inventory", false)]
        [TestCase("handler", null, false)]
        public void BoundDelegateEqualityUsesMemberAndReceiver(string memberId, string? receiverId, bool expected)
        {
            using var client = LoadClient();
            var left = new NeoDelegateValue { memberId = "handler", valueId = "inventory" };
            var right = new NeoDelegateValue { memberId = memberId, valueId = receiverId };
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = System.Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true },
                instructions = new Instruction[] { new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new OperationPointer
                    {
                        type = PointerKind.Operation,
                        operation = new BooleanOperation
                        {
                            type = OperationKind.Boolean,
                            expression = new BooleanExpression { condition = new Condition
                            {
                                type = OperatorKind.EqualTo,
                                operand1 = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" },
                                operand2 = new VariablePointer { type = PointerKind.Variable, variableId = "__root__" },
                            } },
                        },
                    },
                } },
            };
            Assert.That(NSGetterEvaluator.Evaluate(getter, new NSGetterEvaluator.Context(client, left, right)), Is.EqualTo(expected));
        }

        [TestCase(false, false, false)]
        [TestCase(false, true, true)]
        [TestCase(true, false, false)]
        [TestCase(true, true, true)]
        public void ReferenceEqualityComparesIdentityNotFields(bool reference, bool same, bool expected)
        {
            using var client = LoadClient();
            var left = new Dictionary<string, object?> { ["Health"] = 30d };
            object right = same ? left : new Dictionary<string, object?> { ["Health"] = 30d };
            var condition = new Condition
            {
                type = OperatorKind.EqualTo,
                operand1 = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" },
                operand2 = new VariablePointer { type = PointerKind.Variable, variableId = "__root__" },
                reference = reference,
            };
            Pointer pointer = new OperationPointer
            {
                type = PointerKind.Operation,
                operation = new BooleanOperation
                {
                    type = OperationKind.Boolean,
                    expression = new BooleanExpression { condition = condition },
                },
            };
            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(pointer, MemberKind.Bool),
                new NSGetterEvaluator.Context(client, left, right));
            Assert.That(result, Is.EqualTo(expected));
        }

        [TestCase("indexOf", 1)]
        [TestCase("contains", true)]
        public void ReferenceContainsComparesEntriesUnresolved(string type, object expected)
        {
            Pointer pointer = JsonConvert.DeserializeObject<Pointer>(@"{
                'type':'function','function':{'type':'__TYPE__','info':{
                    'collectionPointer':{'type':'variable','variableId':'__this__'},
                    'valuePointer':{'type':'variable','variableId':'__root__'},
                    'reference':true}}}".Replace("__TYPE__", type))!;
            using NeoClient client = LoadClient();
            var target = new Dictionary<string, object?> { ["Health"] = 30d };
            // The twin matches by value only; the unknown id is never read.
            var entries = new object?[] { new Dictionary<string, object?> { ["Health"] = 30d }, target, "missing-id" };
            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(pointer, expected is bool ? MemberKind.Bool : MemberKind.Int),
                new NSGetterEvaluator.Context(client, entries, target));
            Assert.That(result, Is.EqualTo(expected));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void StringCollectionSearchComparesTextRatherThanStorageIds(bool dictionary, bool indexOf)
        {
            var data = NeoTestExport.Read(LoadFixture("synth-example.json"))!;
            var entry = StringMember("qa-search-entry", "Entry");
            entry.DeclaredFormat = NeoStringFormatKind.Plain;
            NeoCompose.Runtime.Json.Member collectionMember = dictionary
                ? DictionaryMember("qa-search", "Search", entry.id)
                : ListMember("qa-search", "Search", entry.id);
            data.members[entry.id] = entry;
            data.members[collectionMember.id] = collectionMember;
            data.values["storage-id"] = StringValue("storage-id", "actual text");
            data.values["other-id"] = StringValue("other-id", "storage-id");
            MemberValue collectionRow = dictionary
                ? ObjectValue("qa-search-row", null, new Dictionary<string, string> { ["a"] = "storage-id", ["b"] = "other-id" })
                : ArrayValue("qa-search-row", "storage-id", "other-id");
            data.values[collectionRow.id] = collectionRow;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var context = new NSGetterEvaluator.Context(client, null, null);
            object? collection = NSGetterEvaluator.UnwrapRow(collectionRow, context, NeoValueOwnership.Asset, collectionMember);
            var search = JsonConvert.DeserializeObject<Pointer>(@"{
                'type':'function','function':{'type':'__TYPE__','info':{
                    'collectionPointer':{'type':'variable','variableId':'collection'},
                    'valuePointer':{'type':'variable','variableId':'target'}}}}".Replace("__TYPE__", indexOf ? "indexOf" : "contains"))!;
            object? Find(string target) => NSGetterEvaluator.EvaluatePointer(search,
                new Dictionary<string, object?> { ["collection"] = collection, ["target"] = target }, context);
            Assert.That(Find("other-id"), Is.EqualTo(indexOf ? (object)(-1) : false), "A row id is not a string entry.");
            Assert.That(Find("storage-id"), Is.EqualTo(indexOf ? (object)1 : true), "Match the text in the second row.");
            Assert.That(Find("actual text"), Is.EqualTo(indexOf ? (object)0 : true));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MediaReferencePayloadsUseTheSharedWriteConversion(bool json)
        {
            object sprite = new Dictionary<string, object?> { ["fileId"] = "image", ["sliceIndex"] = 2d };
            object audio = new Dictionary<string, object?> { ["fileId"] = "audio" };
            if (json)
            {
                sprite = JObject.FromObject(sprite);
                audio = JObject.FromObject(audio);
            }
            var spriteRow = (SpriteMemberValue)MemberValueFactory.Create(
                new SpriteMember { id = "sprite", kind = MemberKind.Sprite }, sprite, "s", "x", "x");
            var audioRow = (FileMemberValue)MemberValueFactory.Create(
                new AudioMember { id = "audio", kind = MemberKind.Audio }, audio, "a", "x", "x");
            Assert.AreEqual("image", spriteRow.value!.fileId);
            Assert.AreEqual(2, spriteRow.value.sliceIndex);
            Assert.AreEqual("audio", audioRow.value!.fileId);
        }

        [TestCase("&&", false, true)]
        [TestCase("||", true, true)]
        [TestCase("&&", true, false)]
        [TestCase("||", false, false)]
        public void BooleanConnectiveEvaluatesTheRightSideOnlyWhenNeeded(
            string connective, bool head, bool shortCircuits)
        {
            Pointer pointer = JsonConvert.DeserializeObject<Pointer>(@"{
                'type':'operation', 'operation':{'type':'boolean','expression':{
                    'condition':{'type':'equalTo',
                        'operand1':{'type':'value','value':{'typeInfo':{'type':1,'required':true},'value':__HEAD__}},
                        'operand2':{'type':'value','value':{'typeInfo':{'type':1,'required':true},'value':true}}},
                    'connective':{'type':'__OP__','to':{'condition':{'type':'equalTo',
                        'operand1':{'type':'forceUnwrap','pointer':{'type':'value','value':{'typeInfo':{'type':1,'required':false},'value':null}}},
                        'operand2':{'type':'value','value':{'typeInfo':{'type':1,'required':true},'value':true}}}}}
                }}}
            ".Replace("__HEAD__", head ? "true" : "false").Replace("__OP__", connective))!;
            using NeoClient client = LoadClient();
            var context = new NSGetterEvaluator.Context(client, null, null);
            FunctionWithReturnType function = ReturnFunction(pointer, MemberKind.Bool);

            if (shortCircuits)
                Assert.AreEqual(head, NSGetterEvaluator.Evaluate(function, context));
            else
                Assert.Catch<NSGetterRuntimeError>(() => NSGetterEvaluator.Evaluate(function, context));
        }

        [Test]
        public void SwitchExpression_RoundTripsAndSkipsUnselectedResults()
        {
            var pointer = JsonConvert.DeserializeObject<Pointer>(
                @"{
                    'type':'switchExpression', 'selectorId':'switch', 'selectorTypeInfo':{'type':1,'required':true},
                    'selector':{'type':'value','value':{'typeInfo':{'type':1,'required':true},'value':true}},
                    'arms':[
                      {'pattern':{'kind':'constant','constant':{'typeInfo':{'type':1,'required':true},'value':true}},
                       'value':{'type':'value','value':{'typeInfo':{'type':3,'required':true},'value':'chosen'}}},
                      {'pattern':{'kind':'discard'},
                       'value':{'type':'forceUnwrap','pointer':{'type':'value','value':{'typeInfo':{'type':3,'required':false},'value':null}}}}
                    ]
                }");
            Assert.IsInstanceOf<SwitchExpressionPointer>(pointer);
            FunctionWithReturnType getter = ReturnFunction(pointer!, MemberKind.String);
            getter.compilerRevision = FunctionWithReturnType.CurrentCompilerRevision;
            Assert.AreEqual("chosen", NSGetterEvaluator.Evaluate(getter, new NSGetterEvaluator.Context(LoadClient(), thisValue: null, rootValue: null)));
        }

        [Test]
        public void SwitchExpression_BindsEachArmAndSkipsFalseGuards()
        {
            var number = new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true }, value = 7L } };
            var selection = new SwitchExpressionPointer
            {
                type = PointerKind.SwitchExpression,
                selectorId = "selector",
                selectorTypeInfo = number.value.typeInfo,
                selector = number,
                arms = new[]
                {
                    new SwitchExpressionArm
                    {
                        pattern = new SwitchExpressionPattern { kind = "type", checkType = number.value.typeInfo, bindingId = "first" },
                        guard = new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true }, value = false } },
                        value = new VariablePointer { type = PointerKind.Variable, variableId = "missing" }
                    },
                    new SwitchExpressionArm
                    {
                        pattern = new SwitchExpressionPattern { kind = "type", checkType = number.value.typeInfo, bindingId = "second" },
                        value = new VariablePointer { type = PointerKind.Variable, variableId = "second" }
                    }
                }
            };
            using var client = LoadClient();
            var getter = ReturnFunction(selection, MemberKind.Int);
            getter.compilerRevision = FunctionWithReturnType.CurrentCompilerRevision;
            Assert.AreEqual(7, NSGetterEvaluator.Evaluate(getter, new NSGetterEvaluator.Context(client, null, null)));
        }

        [TestCase("{'kind':'unknown'}")]
        [TestCase("{'kind':'type','checkType':{'type':1,'required':false}}")]
        [TestCase("{'kind':'constant','constant':{'typeInfo':{'type':1,'required':true},'value':'true'}}")]
        public void SwitchExpression_RejectsMalformedPatterns(string pattern)
        {
            var json = "{'type':'switchExpression','selectorId':'s','selectorTypeInfo':{'type':1,'required':true},'selector':{'type':'value','value':{'typeInfo':{'type':1,'required':true},'value':true}},'arms':[{'pattern':" + pattern + ",'value':{'type':'variable','variableId':'s'}}]}";
            Assert.Throws<JsonSerializationException>(() => JsonConvert.DeserializeObject<Pointer>(json));
        }

        [Test]
        public void ConditionalPointer_RoundTripsAndDoesNotEvaluateTheUnselectedBranch()
        {
            var pointer = JsonConvert.DeserializeObject<Pointer>(
                @"{
                    'type':'conditional',
                    'condition':{'type':'value','value':{'typeInfo':{'type':1,'required':true},'value':true}},
                    'whenTrue':{'type':'value','value':{'typeInfo':{'type':3,'required':true},'value':'chosen'}},
                    'whenFalse':{'type':'forceUnwrap','pointer':{'type':'value','value':{'typeInfo':{'type':3,'required':false},'value':null}}}
                }");

            Assert.IsInstanceOf<ConditionalPointer>(pointer);
            var conditional = (ConditionalPointer)pointer!;
            Assert.IsInstanceOf<ValuePointer>(conditional.condition);
            Assert.IsInstanceOf<ForceUnwrapPointer>(conditional.whenFalse);

            FunctionWithReturnType getter = ReturnFunction(
                conditional,
                MemberKind.String);
            getter.compilerRevision = FunctionWithReturnType.CurrentCompilerRevision;
            object? result = NSGetterEvaluator.Evaluate(
                getter,
                new NSGetterEvaluator.Context(
                    LoadClient(),
                    thisValue: null,
                    rootValue: null));

            Assert.AreEqual("chosen", result);
        }

        [Test]
        public void GenericEqualsPointer_RoundTripsAndRejectsMalformedFallback()
        {
            const string json = @"{
                'type':'callFunction',
                'memberKey':'Equals',
                'receiver':{
                    'kind':'instance',
                    'pointer':{'type':'value','value':{'typeInfo':{'type':2,'required':true},'value':7}}
                },
                'args':[{'type':'value','value':{'typeInfo':{'type':2,'required':true},'value':7}}],
                'missingMemberFallback':'valueEquality',
                'callSiteId':'generic-equals-json'
            }";

            var pointer = JsonConvert.DeserializeObject<Pointer>(json);
            Assert.IsInstanceOf<CallFunctionPointer>(pointer);
            Assert.AreEqual(
                "valueEquality",
                ((CallFunctionPointer)pointer!).missingMemberFallback);

            string malformed = json.Replace(
                "'args':[{'type':'value','value':{'typeInfo':{'type':2,'required':true},'value':7}}]",
                "'args':[]");
            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<Pointer>(malformed));
        }

        [Test]
        public void Json_FunctionMemberAndGeneralCallIR_Deserializes()
        {
            var member = JsonConvert.DeserializeObject<Member>(
                @"{
                    ""id"": ""member-fn"",
                    ""_id"": ""member-fn"",
                    ""projectId"": ""test-project"",
                    ""name"": ""BeginAnimation"",
                    ""kind"": 13,
                    ""createdAt"": ""2024-01-01T00:00:00.000Z"",
                    ""updatedAt"": ""2024-01-01T00:00:00.000Z"",
                    ""returnTypeInfo"": { ""type"": ""Void"", ""required"": true },
                    ""argumentTypes"": [
                        { ""name"": ""animationName"", ""type"": 3, ""required"": true }
                    ]
                }");

            Assert.IsInstanceOf<FunctionMember>(member);
            var function = (FunctionMember)member!;
            Assert.IsInstanceOf<VoidTypeInfo>(function.returnTypeInfo);
            Assert.AreEqual(MemberKind.Void, function.returnTypeInfo.type);
            Assert.AreEqual("animationName", function.argumentTypes[0].name);
            Assert.AreEqual(MemberKind.String, function.argumentTypes[0].type);
            Assert.AreEqual(false, function.Dispatch == NeoFunctionDispatchKind.Asynchronous);

            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<TypeInfo>(
                    @"{ ""type"": ""Void"", ""required"": true }"));
            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<FunctionArgumentTypeInfo>(
                    @"{ ""name"": ""bad"", ""type"": ""Void"", ""required"": true }"));

            var instruction = JsonConvert.DeserializeObject<Instruction>(
                @"{
                    ""type"": ""functionCall"",
                    ""call"": {
                        ""type"": ""callFunction"",
                        ""memberId"": ""member-fn"",
                        ""callSiteId"": ""body:1:1#0"",
                        ""receiver"": {
                            ""kind"": ""instance"",
                            ""pointer"": {
                                ""type"": ""value"",
                                ""value"": {
                                    ""typeInfo"": { ""type"": 3, ""required"": true },
                                    ""value"": ""receiver""
                                }
                            }
                        },
                        ""args"": []
                    }
                }");

            Assert.IsInstanceOf<FunctionCallInstruction>(instruction);
            Assert.IsInstanceOf<CallFunctionPointer>(
                ((FunctionCallInstruction)instruction!).call);
            Assert.AreEqual(
                "body:1:1#0",
                ((FunctionCallInstruction)instruction).call.callSiteId);

            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<Instruction>(
                    @"{ ""type"": ""nativeCall"", ""call"": {} }"));
            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<Pointer>(
                    @"{
                        ""type"": ""callNativeFunction"",
                        ""memberId"": ""member-fn"",
                        ""thisPointer"": { ""type"": ""variable"", ""variableId"": ""__this__"" },
                        ""args"": []
                    }"));
            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<Pointer>(
                    @"{
                        ""type"": ""nativeFunctionErrorCheck"",
                        ""mode"": ""throws"",
                        ""call"": {}
                    }"));
            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<Pointer>(
                    @"{
                        ""type"": ""callFunction"",
                        ""memberId"": ""member-fn"",
                        ""callSiteId"": ""body:1:1#0"",
                        ""receiver"": { ""kind"": ""instance"", ""pointer"": { ""type"": ""variable"", ""variableId"": ""__this__"" } }
                    }"));
            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<Pointer>(
                    @"{
                        ""type"": ""callFunction"",
                        ""memberId"": ""member-fn"",
                        ""callSiteId"": ""body:1:1#0"",
                        ""args"": []
                    }"));
            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<Pointer>(
                    @"{
                        ""type"": ""functionErrorCheck"",
                        ""mode"": ""sometimes"",
                        ""call"": {
                            ""type"": ""callFunction"",
                            ""memberId"": ""member-fn"",
                            ""callSiteId"": ""body:1:1#0"",
                            ""receiver"": { ""kind"": ""instance"", ""pointer"": { ""type"": ""variable"", ""variableId"": ""__this__"" } },
                            ""args"": []
                        }
                    }"));
            Assert.Throws<JsonSerializationException>(() =>
                JsonConvert.DeserializeObject<Instruction>(
                    @"{ ""type"": ""functionCall"" }"));
        }

        [Test]
        public void Json_ClassCloneFunctionIR_DeserializesExactNeoSchemaClass()
        {
            var pointer = JsonConvert.DeserializeObject<Pointer>(
                @"{
                    ""type"": ""function"",
                    ""function"": {
                        ""type"": ""classClone"",
                        ""info"": {
                            ""receiverPointer"": {
                                ""type"": ""variable"",
                                ""variableId"": ""__this__""
                            },
                            ""schemaClassInfo"": {
                                ""type"": 7,
                                ""required"": true,
                                ""classId"": ""class-hero""
                            }
                        }
                    }
                }");

            Assert.IsInstanceOf<FunctionPointer>(pointer);
            var clone = ((FunctionPointer)pointer!).function as ClassCloneFunction;
            Assert.IsNotNull(clone);
            Assert.AreEqual("class-hero", ((ClassTypeInfo)clone!.info.schemaClassInfo).classId);
            Assert.IsTrue(clone.info.schemaClassInfo.required);
        }

        [Test]
        public void Evaluate_ClassClone_ReturnsFreshParentlessSessionValue()
        {
            var client = LoadClient();
            var sourceRow = new ObjectMemberValue
            {
                id = "clone-source",
                classId = "class-hero",
                createdAt = "x",
                updatedAt = "x",
                value = new Dictionary<string, string>(),
            };
            client.SetSaveValue(sourceRow);
            var context = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: null,
                valueOwnership: NeoValueOwnership.Save);
            var source = NSGetterEvaluator.UnwrapRow(
                sourceRow,
                context,
                NeoValueOwnership.Save);
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = System.Array.Empty<Variable>(),
                typeInfo = new ClassTypeInfo
                {
                    type = MemberKind.Class,
                    required = true,
                    classId = "class-hero",
                },
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new FunctionPointer
                        {
                            type = PointerKind.Function,
                            function = new ClassCloneFunction
                            {
                                type = FunctionKind.ClassClone,
                                info = new FunctionClassCloneInfo
                                {
                                    receiverPointer = new VariablePointer
                                    {
                                        type = PointerKind.Variable,
                                        variableId = "__this__",
                                    },
                                    schemaClassInfo = new ClassTypeInfo
                                    {
                                        type = MemberKind.Class,
                                        required = true,
                                        classId = "class-hero",
                                    },
                                },
                            },
                        },
                    },
                },
            };

            var result = NSGetterEvaluator.Evaluate(
                getter,
                context.WithThis(source));
            string? cloneId = NSGetterEvaluator.FindRowIdByReference(
                result,
                context);

            Assert.IsNotNull(cloneId);
            Assert.AreNotEqual(sourceRow.id, cloneId);
            Assert.IsTrue(client.TryGetValueOwnership(
                cloneId!,
                out NeoValueOwnership ownership));
            Assert.AreEqual(NeoValueOwnership.Session, ownership);
            Assert.AreEqual(0, sourceRow.value!.Count);
        }

        [Test]
        public void Evaluate_CallNativeFunction_InvokesRegisteredBridge()
        {
            var client = LoadClient();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["member-native"] = (_, receiver, args, _) => $"{receiver}:{args[0]}",
            });
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new Variable[0],
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new CallFunctionPointer
                        {
                            type = PointerKind.CallFunction,
                            memberId = "member-native",
                            receiver = CallReceiver.Instance(StringValuePointer("receiver")),
                            args = new Pointer[] { StringValuePointer("hello") },
                            callSiteId = "native-bridge",
                        },
                    },
                },
            };

            var result = NSGetterEvaluator.Evaluate(
                getter,
                new NSGetterEvaluator.Context(client, null, null));

            Assert.AreEqual("receiver:hello", result);
        }

        [Test]
        public void Evaluate_InterfaceFunctionMember_ResolvesRuntimeSchemaKey()
        {
            var client = LoadNativeFunctionClient(out _);
            client.RegisterNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    ["member-native-ping"] = (_, _, args, _) => $"dynamic:{args[0]}",
                });
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = System.Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new CallFunctionPointer
                        {
                            type = PointerKind.CallFunction,
                            memberKey = "Ping",
                            receiver = CallReceiver.Instance(new ReferencePointer
                            {
                                type = PointerKind.Reference,
                                valueId = "v-native-receiver",
                            }),
                            args = new Pointer[] { StringValuePointer("hello") },
                            callSiteId = "interface-ping",
                        },
                    },
                },
            };

            var result = NSGetterEvaluator.Evaluate(
                getter,
                new NSGetterEvaluator.Context(client, null, null));

            Assert.AreEqual("dynamic:hello", result);
        }

        [Test]
        public void Evaluate_CallFunctionRejectsStaleArityBeforeNativeInvoker()
        {
            var client = LoadNativeFunctionClient(out _);
            int invocationCount = 0;
            client.RegisterNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    ["member-native-ping"] = (_, _, _, _) =>
                    {
                        invocationCount++;
                        return "unexpected";
                    },
                });
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = "member-native-ping",
                receiver = CallReceiver.Instance(new ReferencePointer
                {
                    type = PointerKind.Reference,
                    valueId = "v-native-receiver",
                }),
                args = System.Array.Empty<Pointer>(),
                callSiteId = "bad-arity",
            };

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(call, MemberKind.String),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("Function 'Ping' (member-native-ping) expects 1 arguments", error.Message);
            StringAssert.Contains("stale/corrupt", error.Message);
            Assert.AreEqual(0, invocationCount);
        }

        [Test]
        public void Evaluate_CallFunctionRejectsWrongArgumentShapeBeforeNativeInvoker()
        {
            var client = LoadNativeFunctionClient(out _);
            int invocationCount = 0;
            client.RegisterNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    ["member-native-ping"] = (_, _, _, _) =>
                    {
                        invocationCount++;
                        return "unexpected";
                    },
                });
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = "member-native-ping",
                receiver = CallReceiver.Instance(new ReferencePointer
                {
                    type = PointerKind.Reference,
                    valueId = "v-native-receiver",
                }),
                args = new Pointer[]
                {
                    new ValuePointer
                    {
                        type = PointerKind.Value,
                        value = new Value
                        {
                            typeInfo = new PrimitiveTypeInfo
                            {
                                type = MemberKind.Int,
                                required = true,
                            },
                            value = JToken.FromObject(7),
                        },
                    },
                },
                callSiteId = "bad-shape",
            };

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(call, MemberKind.String),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("argument 0 'message'", error.Message);
            StringAssert.Contains("declared String", error.Message);
            StringAssert.Contains("stale/corrupt", error.Message);
            Assert.AreEqual(0, invocationCount);
        }

        [Test]
        public void Evaluate_CallNativeFunction_ResolvesGeneratedWrapperAndUsesCachedHandler()
        {
            var client = LoadNativeFunctionClient(out ClassMember receiverMember);
            var readOnlyFactories =
                new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
                {
                    ["class-native-receiver"] = (factoryClient, node) =>
                        FunctionTestValue.Create(factoryClient, node),
                };
            var savedFactories =
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["member-native-ping"] = (invokeClient, receiver, args, _) =>
                {
                    var target = NeoGeneratedTypesSupport.ResolveNativeFunctionReceiver<FunctionTestValue>(
                        invokeClient,
                        receiver,
                        readOnlyFactories,
                        savedFactories,
                        "Ping",
                        "member-native-ping");
                    return target.Ping((string)args[0]!);
                },
            });
            var node = (NeoMemberClass)NeoMember.Create(
                client,
                receiverMember,
                "v-native-receiver");
            var wrapper = FunctionTestValue.Create(client, node);
            var handler = new TestFunctionHandler();
            wrapper.FunctionHandler = handler;
            var result = NSGetterEvaluator.Evaluate(
                PingGetter("v-native-receiver"),
                new NSGetterEvaluator.Context(client, null, null));

            Assert.AreEqual("handled:hello", result);
            Assert.AreSame(
                wrapper,
                FunctionTestValue.Create(client, node),
                "Generated wrapper cache should preserve the assigned FunctionHandler.");
            Assert.AreEqual(1, handler.CallCount);
        }

        [Test]
        public void Evaluate_CallNativeFunction_ReachesHandlerOfCSharpConstructedValue()
        {
            var client = LoadNativeFunctionClient(out _);
            var readOnlyFactories =
                new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>();
            var savedFactories =
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>
                {
                    ["class-native-receiver"] = (factoryClient, node) =>
                        FunctionTestValue.Create(factoryClient, node),
                };
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["member-native-ping"] = (invokeClient, receiver, args, _) =>
                {
                    var target = NeoGeneratedTypesSupport.ResolveNativeFunctionReceiver<FunctionTestValue>(
                        invokeClient,
                        receiver,
                        readOnlyFactories,
                        savedFactories,
                        "Ping",
                        "member-native-ping");
                    return target.Ping((string)args[0]!);
                },
            });
            // Generated `new X()`: a Session value no member holds.
            var wrapper = FunctionTestValue.Construct(client);
            var handler = new TestFunctionHandler();
            wrapper.FunctionHandler = handler;

            var result = NSGetterEvaluator.Evaluate(
                PingGetter(wrapper.valueId!),
                new NSGetterEvaluator.Context(client, null, null));

            Assert.AreEqual("handled:hello", result);
            Assert.AreEqual(1, handler.CallCount);
        }

        private static FunctionWithReturnType PingGetter(string receiverValueId)
        {
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new Variable[0],
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new CallFunctionPointer
                        {
                            type = PointerKind.CallFunction,
                            memberId = "member-native-ping",
                            receiver = CallReceiver.Instance(new ReferencePointer
                            {
                                type = PointerKind.Reference,
                                valueId = receiverValueId,
                            }),
                            args = new Pointer[] { StringValuePointer("hello") },
                            callSiteId = "generated-ping",
                        },
                    },
                },
            };
        }

        [Test]
        public void Evaluate_NativeFunctionErrorCheck_HandlesSuccessAndThrow()
        {
            var client = LoadClient();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["member-ok"] = (_, _, _, _) => null,
                ["member-throws"] = (_, _, _, _) => throw new NeoFunctionHandlerMissingException("missing handler"),
            });
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new Variable[0],
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.Bool,
                    required = true,
                },
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new FunctionErrorCheckPointer
                        {
                            type = PointerKind.FunctionErrorCheck,
                            mode = FunctionErrorCheckKind.Throws,
                            call = new CallFunctionPointer
                            {
                                type = PointerKind.CallFunction,
                                memberId = "member-throws",
                                receiver = CallReceiver.Instance(StringValuePointer("receiver")),
                                args = new Pointer[0],
                                callSiteId = "throws-check",
                            },
                        },
                    },
                },
            };

            var result = NSGetterEvaluator.Evaluate(
                getter,
                new NSGetterEvaluator.Context(client, null, null));

            Assert.AreEqual(true, result);
        }

        [Test]
        public void Evaluate_CallNativeFunction_WithoutGeneratedWrapperThrowsClearError()
        {
            var client = LoadClient();
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new Variable[0],
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.Null,
                    required = false,
                },
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new CallFunctionPointer
                        {
                            type = PointerKind.CallFunction,
                            memberId = "member-native",
                            receiver = CallReceiver.Instance(StringValuePointer("receiver")),
                            args = new Pointer[] { StringValuePointer("hello") },
                            callSiteId = "missing-wrapper",
                        },
                    },
                },
            };

            // Unavailability remains an NSGetterRuntimeError at the
            // public boundary, with an internal subtype so authored try/catch
            // can distinguish infrastructure from catchable script failures.
            var error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    getter,
                    new NSGetterEvaluator.Context(client, null, null)));

            StringAssert.Contains("generated ProjectNeo client wrapper", error!.Message);
        }

        private static ValuePointer StringValuePointer(string value)
        {
            return new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    },
                    value = JToken.FromObject(value),
                },
            };
        }

        // ---------------------------------------------------------------
        // member-score — exercises the gnarliest IR shape:
        //   local int x = 1 + 2;                       (variable + arithmetic + value)
        //   local string label = (this.Name ?? "Unknown")!;  (forceUnwrap + coalesce + keyOf + value)
        //   if ((label is string) && (x != 0)) {       (boolean op + isCheck + comparison)
        //     return [1,2,3].Where(n => n != 0).Count();  (listLiteral + where + count)
        //   } else { throw "bad"; }
        //   return;                                    (bare return)
        //
        // The fixture binds `__this__` to a Class of class-hero. We pass
        // an explicit thisValue so the test doesn't rely on the parent-
        // chain walk (covered separately).
        // ---------------------------------------------------------------

        [Test]
        public void Compute_AttrScore_RunsFullIR_ReturnsCount()
        {
            var client = LoadClient();
            var scoreMember = RequireNSGetter(client, "member-score");
            var node = new NeoMemberNSProperty(client, scoreMember, null);

            // `__this__` is a Class record with a Name field; the IR
            // reads `this.Name`. v-name is "hero" in the fixture.
            var thisValue = new Dictionary<string, object?>
            {
                { "Name", "v-name" }, // resolves through the schema → member-name → row v-name
            };

            var result = node.Compute(thisValue);

            Assert.IsTrue(result.ok, $"Expected ok; got error: {result.error}");
            // [1,2,3].Where(n => n != 0).Count() = 3
            Assert.AreEqual(3.0, result.value);
        }

        // ---------------------------------------------------------------
        // member-manifest — stringify + dictLiteral coverage. The IR is:
        //   return $"{ {[ "k1" ]: 1} }";
        //   → stringify(dictLiteral([{key: "k1", value: 1}]))
        //   → Dictionary<int> formatted via formatForInterp
        //
        // The dictLiteral has no source row to reference-equality-match
        // against, so the formatted output should fall back to
        // "(Dictionary<int>, Value<<unknown>>)".
        // ---------------------------------------------------------------

        [Test]
        public void Compute_AttrManifest_StringifiesDictLiteral()
        {
            var client = LoadClient();
            var manifestMember = RequireNSGetter(client, "member-manifest");
            var node = new NeoMemberNSProperty(client, manifestMember, null);

            var result = node.Compute();

            Assert.IsTrue(result.ok, $"Expected ok; got error: {result.error}");
            Assert.AreEqual("(Dictionary<int>, Value<<unknown>>)", result.value);
        }

        // ---------------------------------------------------------------
        // member-active — callGetter + toBool coverage. The IR is:
        //   return Boolean(this.Score);
        //   → toBool(callGetter("member-score", receiver = __this__))
        //
        // member-score is invoked via dispatchNSGetterById; the result
        // (a number) is coerced to bool via JsTruthy. Number 3 → true.
        // ---------------------------------------------------------------

        [Test]
        public void Compute_AttrActive_DispatchesCallGetterAndCoercesToBool()
        {
            var client = LoadClient();
            var activeMember = RequireNSGetter(client, "member-active");
            var node = new NeoMemberNSProperty(client, activeMember, null);

            var thisValue = new Dictionary<string, object?>
            {
                { "Name", "v-name" },
            };

            var result = node.Compute(thisValue);

            Assert.IsTrue(result.ok, $"Expected ok; got error: {result.error}");
            Assert.AreEqual(true, result.value);
        }

        [Test]
        public void Evaluate_SyntheticClassId_ReturnsBackingRowId()
        {
            var client = LoadClient();
            var ctx = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null);
            var row = new ObjectMemberValue
            {
                id = "outpost-row",
                classId = "class-hero",
                createdAt = "x",
                updatedAt = "x",
                value = new Dictionary<string, string>(),
            };
            var thisValue = NSGetterEvaluator.UnwrapRow(row, ctx);
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new Variable[0],
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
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
                                pointer = new VariablePointer
                                {
                                    type = PointerKind.Variable,
                                    variableId = "__this__",
                                },
                                key = new ValuePointer
                                {
                                    type = PointerKind.Value,
                                    value = new Value
                                    {
                                        typeInfo = new PrimitiveTypeInfo
                                        {
                                            type = MemberKind.String,
                                            required = true,
                                        },
                                        value = JToken.FromObject("Id"),
                                    },
                                },
                            },
                        },
                    },
                },
            };

            var result = NSGetterEvaluator.Evaluate(getter, ctx.WithThis(thisValue));

            Assert.AreEqual("outpost-row", result);
        }

        [Test]
        public void AnimationFrameGetterCacheObservesWritesAndEndsWithTheFrame()
        {
            using var client = LoadClient();
            client.BeginAnimationFrame();
            var first = client.CreateGetterContext(NeoValueOwnership.Save);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "v-str", out MemberValue? row));
            Assert.AreEqual("hello", NSGetterEvaluator.UnwrapRow(row!, first, NeoValueOwnership.Save));
            client.SetSaveValue(new StringMemberValue { id = "v-str", value = "changed" });
            var second = client.CreateGetterContext(NeoValueOwnership.Save);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "v-str", out row));
            Assert.AreEqual("changed", NSGetterEvaluator.UnwrapRow(row!, second, NeoValueOwnership.Save));
            client.EndAnimationFrame();
            client.SetSaveValue(new StringMemberValue { id = "v-str", value = "next frame" });
            var next = client.CreateGetterContext(NeoValueOwnership.Save);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "v-str", out row));
            Assert.AreEqual("next frame", NSGetterEvaluator.UnwrapRow(row!, next, NeoValueOwnership.Save));
        }

        [Test]
        public void Evaluate_GeneratedClassThis_AllowsSchemaMemberAccess()
        {
            var client = LoadClient();
            if (!client.TryGetMember("member-hero", out ClassMember? heroMember))
            {
                Assert.Fail("Fixture is missing member-hero");
                return;
            }
            client.SetSaveValue(new ObjectMemberValue
            {
                id = "generated-this-row",
                classId = "class-hero",
                createdAt = "x",
                updatedAt = "x",
                value = new Dictionary<string, string>
                {
                    ["Name"] = "v-str",
                },
            });
            var node = (NeoMemberClass)NeoMember.Create(
                client,
                heroMember,
                "generated-this-row");
            var generatedThis = Hero.Create(client, node);
            var getter = ReturnFunction(
                KeyOf(
                    new VariablePointer
                    {
                        type = PointerKind.Variable,
                        variableId = "__this__",
                    },
                    "Name"),
                MemberKind.String);
            var ctx = new NSGetterEvaluator.Context(
                client,
                thisValue: generatedThis,
                rootValue: null);

            var result = NSGetterEvaluator.Evaluate(getter, ctx);

            Assert.AreEqual("hello", result);
        }

        [Test]
        public void Evaluate_ReadonlyClassDefaultDispatchesConcreteOverrideOfAbstractMember()
        {
            NeoClient client = LoadAbstractReadonlyClassDefaultClient(
                out ObjectMemberValue rootRow,
                out ClassMember statsMember,
                out IntMember abstractDamage);
            var context = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: null);
            object? root = NSGetterEvaluator.UnwrapRow(
                rootRow,
                context,
                NeoValueOwnership.Asset);
            KeyOfPointer stats = KeyOf(ThisPointer(), "Stats");
            stats.memberId = statsMember.id;
            KeyOfPointer damage = KeyOf(stats, "Damage");
            damage.memberId = abstractDamage.id;

            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(damage, MemberKind.Int),
                context.WithThis(root));

            Assert.AreEqual(42.0, result);
        }

        [Test]
        public void Evaluate_GeneratedClassThis_AllKnownMemberKinds_ReadOnlyAndWritable()
        {
            var client = LoadGeneratedValueSurfaceClient(
                out ClassMember testMember,
                out ObjectMemberValue readOnlyRow,
                out ObjectMemberValue savedRow);
            var readOnlyNode = (NeoMemberClass)NeoMember.Create(
                client,
                testMember,
                readOnlyRow.id);
            var writableNode = (NeoMemberClassWritable)NeoMember.CreateWritable(
                client,
                testMember,
                savedRow.id);

            AssertGeneratedValueSurface(
                client,
                new TestReadOnlyGeneratedValue(client, readOnlyNode));
            AssertGeneratedValueSurface(
                client,
                new TestGeneratedValue(client, writableNode));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Compute_StoredListResultHoldsEntryValues(bool where)
        {
            var client = LoadGeneratedValueSurfaceClient(
                out ClassMember testMember,
                out ObjectMemberValue readOnlyRow,
                out _);
            // A Where result holds its source's row ids too.
            Pointer list = KeyOf(ThisPointer(), "List");
            RequireMember<NSPropertyMember>(client, "member-getter").getter =
                ReturnFunction(where ? KeepAll(list) : list, MemberKind.List);
            var node = (NeoMemberClass)NeoMember.Create(client, testMember, readOnlyRow.id);
            var getter = node.Get<NeoMemberNSProperty>("Getter");
            var key = new NeoClient.GetterMemoKey(
                NeoValueOwnership.Asset, readOnlyRow.id, "member-getter", NeoValueOwnership.Asset);

            // The second read answers from the getter memo.
            for (int read = 0; read < 2; read++)
            {
                NSGetterResult result = getter.Compute(readOnlyRow.id);
                Assert.IsTrue(result.ok, result.error);
                Assert.That(result.value, Is.EqualTo(new object?[] { "first", "second" }));
            }

            Assert.IsNotNull(client.FindMemoizedGetter(key));
            client.SetSaveValue(StringValue("v-list-1", "changed"));
            Assert.IsNull(client.FindMemoizedGetter(key), "A watch hears an entry change.");
        }

        [Test]
        public void Compute_MemoizedEnumResultReplaysItsReads()
        {
            var client = LoadGeneratedValueSurfaceClient(
                out ClassMember testMember,
                out ObjectMemberValue readOnlyRow,
                out _);
            // A computed enum memoizes its option id. A stored one memoizes its row.
            var enumType = new EnumTypeInfo { type = MemberKind.Enum, required = true, enumId = "enum-color" };
            var red = new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = enumType, value = new JArray("red") } };
            var pick = new ConditionalPointer
            {
                type = PointerKind.Conditional,
                condition = KeyOf(ThisPointer(), "Bool"),
                whenTrue = red,
                whenFalse = red,
            };
            FunctionWithReturnType body = ReturnFunction(pick, MemberKind.Enum);
            body.typeInfo = enumType;
            RequireMember<NSPropertyMember>(client, "member-getter").getter = body;
            var node = (NeoMemberClass)NeoMember.Create(client, testMember, readOnlyRow.id);
            var getter = node.Get<NeoMemberNSProperty>("Getter");
            var key = new NeoClient.GetterMemoKey(
                NeoValueOwnership.Asset, readOnlyRow.id, "member-getter", NeoValueOwnership.Asset);

            NSGetterResult first = getter.Compute(readOnlyRow.id);
            Assert.IsTrue(first.ok, first.error);
            Assert.IsNotNull(client.FindMemoizedGetter(key));
            NSGetterResult second = getter.Compute(readOnlyRow.id);
            Assert.That(second.value, Is.EqualTo(new object?[] { "red" }));
            Assert.AreNotSame(first.value, second.value, "A memo hit hands each read its own array.");
            var reads = new HashSet<string>();
            using (client.CaptureValueReads(reads))
                Assert.That(getter.Compute(readOnlyRow.id).value, Is.EqualTo(new object?[] { "red" }));
            Assert.That(reads, Does.Contain("v-bool"), "A memo hit replays the reads a watch depends on.");
        }

        [Test]
        public void Compute_FailedGetterFormatsItsErrorWhenRead()
        {
            var client = LoadGeneratedValueSurfaceClient(
                out ClassMember testMember,
                out ObjectMemberValue readOnlyRow,
                out _);
            var unwrapNull = JsonConvert.DeserializeObject<Pointer>(
                "{'type':'forceUnwrap','pointer':{'type':'value','value':{'typeInfo':{'type':3,'required':false},'value':null}}}");
            RequireMember<NSPropertyMember>(client, "member-getter").getter =
                ReturnFunction(unwrapNull!, MemberKind.String);
            var node = (NeoMemberClass)NeoMember.Create(client, testMember, readOnlyRow.id);

            NSGetterResult result = node.Get<NeoMemberNSProperty>("Getter").Compute(readOnlyRow.id);

            Assert.IsFalse(result.ok);
            StringAssert.Contains("Unexpectedly found null", result.error);
            Assert.AreEqual(NeoScriptDebug.FormatError(result.failure!), result.error);
        }

        [Test]
        public void EnumerableQueryPreservesStoredNumericEntryIds()
        {
            using var client = LoadClient();
            client.SetSaveValue(new NumberMemberValue { id = "query-one", value = 1 });
            client.SetSaveValue(new NumberMemberValue { id = "query-two", value = 2 });
            client.SetSaveValue(new ArrayMemberValue { id = "query-list", value = new[] { "query-one", "query-two" } });
            var source = new ReferencePointer { type = PointerKind.Reference, valueId = "query-list" };
            var query = new SequenceConversionPointer
            {
                type = PointerKind.SequenceConversion,
                operation = "queryEnumerable",
                elementType = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                pointer = source,
            };
            var direct = KeepAll(source);
            var enumerated = KeepAll(query);
            ((WhereFunction)direct.function).info.function.parameters[0].typeInfo = query.elementType;
            ((WhereFunction)enumerated.function).info.function.parameters[0].typeInfo = query.elementType;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var scope = new NeoScriptScope(0);
            var expected = NSGetterEvaluator.EvaluatePointer(direct, scope, ctx);
            Assert.That(expected, Is.EqualTo(new object?[] { "query-one", "query-two" }));
            Assert.That(NSGetterEvaluator.EvaluatePointer(enumerated, scope, ctx), Is.EqualTo(expected));
        }

        // `collection.Where(entry => true)`.
        private static FunctionPointer KeepAll(Pointer collection) => new FunctionPointer
        {
            type = PointerKind.Function,
            function = new WhereFunction
            {
                type = FunctionKind.Where,
                info = new FunctionCollectionBoolInfo
                {
                    collectionPointer = collection,
                    function = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[]
                        {
                            new Variable
                            {
                                id = "entry",
                                typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                                pointer = new VariablePointer { type = PointerKind.Variable, variableId = "entry" },
                            },
                        },
                        typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true },
                        instructions = new Instruction[]
                        {
                            new ReturnInstruction { type = InstructionKind.Return, pointer = BoolPointer(true) },
                        },
                    },
                },
            },
        };

        [TestCase(NeoMemberSelectionKind.Single, false)]
        [TestCase(NeoMemberSelectionKind.Single, true)]
        [TestCase(NeoMemberSelectionKind.Multi, false)]
        [TestCase(NeoMemberSelectionKind.Multi, true)]
        public void Evaluate_SingletonLookupPreservesResolvedSelection(
            NeoMemberSelectionKind selection, bool inherited)
        {
            var client = LoadGeneratedValueSurfaceClient(
                out ClassMember testMember, out ObjectMemberValue row, out _,
                selection, inherited, singletonLookup: true);
            var node = (NeoMemberClass)NeoMember.Create(client, testMember, row.id);
            var generated = new TestReadOnlyGeneratedValue(client, node);

            if (selection == NeoMemberSelectionKind.Multi)
            {
                Assert.That(
                    EvaluateThisMember(client, generated, "LookupSet"),
                    Is.EqualTo(new object?[] { "v-list-1" }));
                return;
            }
            // P112 §3.1: a single selection over a scalar list is a
            // reference, which a value read goes through.
            object? result = EvaluatePointer(client, generated, new DerefPointer
            {
                type = PointerKind.Deref,
                pointer = KeyOf(ThisPointer(), "LookupSet"),
            });
            Assert.That(result, Is.EqualTo("first"));
        }

        [Test]
        public void Evaluate_GeneratedClassThis_LocalizesStringDereference()
        {
            var client = LoadGeneratedValueSurfaceClient(
                out ClassMember testMember,
                out ObjectMemberValue readOnlyRow,
                out _);
            RequireMember<StringMember>(client, "member-string").DeclaredFormat = NeoStringFormatKind.Localized;
            ((StringMemberValue)client.values["v-string"]).value = "text-string";
            var readOnlyNode = (NeoMemberClass)NeoMember.Create(
                client,
                testMember,
                readOnlyRow.id);

            var result = EvaluateThisMember(
                client,
                new TestReadOnlyGeneratedValue(client, readOnlyNode),
                "String");

            Assert.AreEqual("Localized string", result);
        }

        [Test]
        public void Evaluate_StaticStringMember_ReturnsLocalizedText()
        {
            var client = LoadGeneratedValueSurfaceClient(
                out _,
                out _,
                out _);
            StringMember member = RequireMember<StringMember>(client, "member-string");
            member.DeclaredFormat = NeoStringFormatKind.Localized;
            member.DeclaredModifier = NeoMemberModifierKind.Static;
            member.DeclaredStorage = NeoMemberStorage.Immutable;
            member.valueId = "v-string";
            ((StringMemberValue)client.values["v-string"]).value = "text-string";

            var pointer = new StaticMemberPointer
            {
                type = PointerKind.StaticMember,
                memberId = member.id,
            };
            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(pointer, MemberKind.String),
                new NSGetterEvaluator.Context(client, null, null));

            Assert.AreEqual("Localized string", result);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Evaluate_StringInterpolation_LocalizesEnumOptionText(bool setType)
        {
            var client = LoadGeneratedValueSurfaceClient(
                out ClassMember testMember,
                out ObjectMemberValue readOnlyRow,
                out _);
            client.enums["enum-color"].options["red"].text = "text-red";
            var readOnlyNode = (NeoMemberClass)NeoMember.Create(
                client,
                testMember,
                readOnlyRow.id);

            var enumType = new EnumTypeInfo
            {
                type = MemberKind.Enum,
                enumId = "enum-color",
                required = true,
            };
            var result = EvaluatePointer(
                client,
                new TestReadOnlyGeneratedValue(client, readOnlyNode),
                new StringifyPointer
                {
                    type = PointerKind.Stringify,
                    pointer = KeyOf(ThisPointer(), "Enum"),
                    sourceType = setType ? new LookupTypeInfo
                    {
                        type = MemberKind.Lookup,
                        entryTypeInfo = enumType,
                        required = true,
                    } : enumType,
                });

            Assert.AreEqual("Localized red", result);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Evaluate_IsSetChecksEntryTypes(bool validEntries)
        {
            var setType = new LookupTypeInfo
            {
                type = MemberKind.Lookup,
                required = true,
                entryTypeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
            };
            var pointer = new IsCheckPointer
            {
                type = PointerKind.IsCheck,
                checkType = setType,
                pointer = new ValuePointer
                {
                    type = PointerKind.Value,
                    value = new Value
                    {
                        typeInfo = setType,
                        value = validEntries ? new JArray(1, 2) : new JArray(1, "wrong"),
                    },
                },
            };
            Assert.AreEqual(validEntries, NSGetterEvaluator.Evaluate(
                ReturnFunction(pointer, MemberKind.Bool),
                new NSGetterEvaluator.Context(LoadClient(), null, null)));
        }

        [Test]
        public void Evaluate_EnumSetWhereSelectIdentityReturnsCanonicalEnumList()
        {
            var enumType = new EnumTypeInfo
            {
                type = MemberKind.Enum,
                required = true,
                enumId = "enum-color",
            };
            var setType = new LookupTypeInfo
            {
                type = MemberKind.Lookup,
                required = true,
                entryTypeInfo = enumType,
            };
            VariablePointer EntryPointer() => new VariablePointer
            {
                type = PointerKind.Variable,
                variableId = "entry",
            };
            FunctionWithReturnType Callback(TypeInfo resultType, Pointer result) =>
                new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        new Variable
                        {
                            id = "entry",
                            typeInfo = enumType,
                            pointer = EntryPointer(),
                        },
                    },
                    typeInfo = resultType,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = result,
                        },
                    },
                };
            var where = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new WhereFunction
                {
                    type = FunctionKind.Where,
                    info = new FunctionCollectionBoolInfo
                    {
                        collectionPointer = new ValuePointer
                        {
                            type = PointerKind.Value,
                            value = new Value
                            {
                                typeInfo = setType,
                                value = new JArray("red", "blue"),
                            },
                        },
                        function = Callback(
                            new PrimitiveTypeInfo
                            {
                                type = MemberKind.Bool,
                                required = true,
                            },
                            new ValuePointer
                            {
                                type = PointerKind.Value,
                                value = new Value
                                {
                                    typeInfo = new PrimitiveTypeInfo
                                    {
                                        type = MemberKind.Bool,
                                        required = true,
                                    },
                                    value = JToken.FromObject(true),
                                },
                            }),
                    },
                },
            };
            var select = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new SelectFunction
                {
                    type = FunctionKind.Select,
                    info = new FunctionCollectionSelectInfo
                    {
                        collectionPointer = where,
                        function = Callback(enumType, EntryPointer()),
                    },
                },
            };

            using NeoClient client = LoadClient();
            object? result = NSGetterEvaluator.EvaluatePointer(
                select,
                new Dictionary<string, object?>(),
                new NSGetterEvaluator.Context(client, null, null));

            Assert.IsInstanceOf<object?[]>(result);
            var values = (object?[])result!;
            Assert.AreEqual(2, values.Length);
            CollectionAssert.AreEqual(new[] { "red" }, (object?[])values[0]!);
            CollectionAssert.AreEqual(new[] { "blue" }, (object?[])values[1]!);
        }

        [Test]
        public void Evaluate_StringInterpolation_DescribesNestedSets()
        {
            var setType = new LookupTypeInfo
            {
                type = MemberKind.Lookup,
                required = true,
                entryTypeInfo = new LookupTypeInfo
                {
                    type = MemberKind.Lookup,
                    required = true,
                    entryTypeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                },
            };
            var pointer = new StringifyPointer
            {
                type = PointerKind.Stringify,
                sourceType = setType,
                pointer = new ValuePointer
                {
                    type = PointerKind.Value,
                    value = new Value { typeInfo = setType, value = new JArray() },
                },
            };
            Assert.AreEqual("(Set<Set<int>>, Value<<unknown>>)", NSGetterEvaluator.Evaluate(
                ReturnFunction(pointer, MemberKind.String),
                new NSGetterEvaluator.Context(LoadClient(), null, null)));
        }

        [Test]
        public void Evaluate_VisitCountAndHasVisited_ReadDialogueMemoryStore()
        {
            var client = LoadClient();
            var memory = new TestMemoryStore();
            var dialogueMemory = memory.GetOrCreateTestDialogueMemory("dialogue-1");
            dialogueMemory.VisitCount = 2;
            var textNodeMemory = (TestTextNodeMemory)dialogueMemory
                .GetOrCreateTextNodeMemory("text-1");
            textNodeMemory.VisitCount = 3;
            textNodeMemory.AddChoice("option-1", "now");
            var ctx = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: null,
                memoryStore: memory);

            Assert.AreEqual(
                2,
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(
                        new FunctionPointer
                        {
                            type = PointerKind.Function,
                            function = new VisitCountFunction
                            {
                                type = FunctionKind.VisitCount,
                                info = new FunctionDialogueMemoryInfo
                                {
                                    pointer = StringPointer("dialogue-1"),
                                },
                            },
                        },
                        MemberKind.Int),
                    ctx));
            Assert.AreEqual(
                3,
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(
                        new FunctionPointer
                        {
                            type = PointerKind.Function,
                            function = new VisitCountFunction
                            {
                                type = FunctionKind.VisitCount,
                                info = new FunctionDialogueMemoryInfo
                                {
                                    pointer = StringPointer("dialogue-1,text-1"),
                                },
                            },
                        },
                        MemberKind.Int),
                    ctx));
            Assert.AreEqual(
                true,
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(
                        new FunctionPointer
                        {
                            type = PointerKind.Function,
                            function = new HasVisitedFunction
                            {
                                type = FunctionKind.HasVisited,
                                info = new FunctionDialogueMemoryInfo
                                {
                                    pointer = StringPointer("dialogue-1,text-1,option-1"),
                                },
                            },
                        },
                        MemberKind.Bool),
                    ctx));
            Assert.AreEqual(
                false,
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(
                        new FunctionPointer
                        {
                            type = PointerKind.Function,
                            function = new HasVisitedFunction
                            {
                                type = FunctionKind.HasVisited,
                                info = new FunctionDialogueMemoryInfo
                                {
                                    pointer = StringPointer("dialogue-1,text-1,option-2"),
                                },
                            },
                        },
                        MemberKind.Bool),
                    ctx));
        }

        [Test]
        public void Evaluate_VisitCount_ReturnsZeroForUnknownOrInvalidPointers()
        {
            var client = LoadClient();
            var memory = new TestMemoryStore();
            var ctx = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: null,
                memoryStore: memory);

            Assert.AreEqual(
                0,
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(
                        new FunctionPointer
                        {
                            type = PointerKind.Function,
                            function = new VisitCountFunction
                            {
                                type = FunctionKind.VisitCount,
                                info = new FunctionDialogueMemoryInfo
                                {
                                    pointer = StringPointer("missing"),
                                },
                            },
                        },
                        MemberKind.Int),
                    ctx));
            Assert.AreEqual(
                0,
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(
                        new FunctionPointer
                        {
                            type = PointerKind.Function,
                            function = new VisitCountFunction
                            {
                                type = FunctionKind.VisitCount,
                                info = new FunctionDialogueMemoryInfo
                                {
                                    pointer = StringPointer("dialogue-1,,option-1"),
                                },
                            },
                        },
                        MemberKind.Int),
                    ctx));
        }

        // ---------------------------------------------------------------
        // resolvedGetter / resolvedReturnTypeInfo — pin the chain-walk.
        // member-score has its own getter + returnTypeInfo so resolution
        // shouldn't need to walk anywhere.
        // ---------------------------------------------------------------

        [Test]
        public void ResolvedGetter_ReturnsInstanceGetter_WhenPresent()
        {
            var client = LoadClient();
            var scoreMember = RequireNSGetter(client, "member-score");
            var node = new NeoMemberNSProperty(client, scoreMember, null);

            Assert.AreSame(scoreMember.getter, node.resolvedGetter);
        }

        [Test]
        public void ResolvedReturnTypeInfo_ReturnsInstanceTypeInfo_WhenPresent()
        {
            var client = LoadClient();
            var scoreMember = RequireNSGetter(client, "member-score");
            var node = new NeoMemberNSProperty(client, scoreMember, null);

            Assert.AreSame(scoreMember.returnTypeInfo, node.resolvedReturnTypeInfo);
            Assert.AreEqual(MemberKind.Int, node.resolvedReturnTypeInfo!.type);
        }

        // ---------------------------------------------------------------
        // Runtime-error paths.
        // ---------------------------------------------------------------

        [Test]
        public void Compute_NoCompiledGetter_ReturnsErrorResult()
        {
            // Synthesize a fresh NSPropertyMember with no `getter` and
            // no extends chain — simulates an unsaved override.
            var client = LoadClient();
            var member = new NSPropertyMember
            {
                id = "test-orphan-getter",
                projectId = "p",
                name = "Orphan",
                kind = MemberKind.NSProperty,
                code = "// not compiled",
                returnTypeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.Int,
                    required = true,
                },
                getter = null!,  // simulate "no getter yet"
                createdAt = "x",
                updatedAt = "x",
            };
            var node = new NeoMemberNSProperty(client, member, null);

            var result = node.Compute();

            Assert.IsFalse(result.ok);
            Assert.That(result.error, Does.Contain("Compiled `getter`"));
        }

        [Test]
        public void Compute_OptionalChaining_SurvivesNullThis()
        {
            // member-score reads `this?.Name ?? "Unknown"` — the keyOf
            // is optional, so a null `__this__` short-circuits to null,
            // the coalesce substitutes "Unknown", and the function
            // continues to its tail (which doesn't depend on `this`).
            // Pinning that the optional/coalesce path resolves cleanly
            // without throwing — the TS evaluator's behavior we're
            // mirroring.
            var client = LoadClient();
            var scoreMember = RequireNSGetter(client, "member-score");
            var node = new NeoMemberNSProperty(client, scoreMember, null);

            var result = node.Compute();  // no thisValue, no parent

            Assert.IsTrue(result.ok, $"Expected ok via optional chaining; got: {result.error}");
            Assert.AreEqual(3.0, result.value);
        }

        [Test]
        public void ForceUnwrap_OnNullValue_ThrowsRuntimeError()
        {
            // Build a tiny getter that just force-unwraps a null literal.
            // Pins the force-unwrap-throws-on-null path that the TS
            // evaluator uses.
            var client = LoadClient();
            var member = new NSPropertyMember
            {
                id = "test-force-unwrap-null",
                projectId = "p",
                name = "ForceUnwrapNull",
                kind = MemberKind.NSProperty,
                code = "// `return (null as string?)!;`",
                returnTypeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new Variable[0],
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    },
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = "return",
                            pointer = new ForceUnwrapPointer
                            {
                                type = "forceUnwrap",
                                pointer = new ValuePointer
                                {
                                    type = "value",
                                    value = new Value
                                    {
                                        typeInfo = new PrimitiveTypeInfo
                                        {
                                            type = MemberKind.String,
                                            required = false,
                                        },
                                        value = null,
                                    },
                                },
                            },
                        },
                    },
                },
                createdAt = "x",
                updatedAt = "x",
            };
            var node = new NeoMemberNSProperty(client, member, null);

            var result = node.Compute();

            Assert.IsFalse(result.ok);
            Assert.That(result.error, Does.Contain("force-unwrapping"));
        }

        // ---------------------------------------------------------------
        // Auto-resolution of __this__ from the parent chain.
        //
        // Build a wrapper tree where a Class record contains an
        // NSProperty as one of its schema-keyed children. When we look
        // up that NSProperty via the parent and Compute() with no
        // explicit thisValue, the evaluator should walk parent up to
        // find the Class record.
        // ---------------------------------------------------------------

        [Test]
        public void Compute_AutoResolvesThisValue_FromParentChain()
        {
            var client = LoadClient();
            // member-hero is a Class of class-hero whose schema has
            // { Name: member-name, Health: member-health }. Bind to v-dict
            // (which has `{ Name: "v-name", Level: "v-level" }` —
            // Level isn't in the schema so only Name walks).
            var heroMember = client.TryGetMember("member-hero", out ClassMember? ha)
                ? ha
                : null;
            Assert.IsNotNull(heroMember);
            var hero = (NeoMemberClass)NeoMember.Create(client, heroMember!, "v-dict");

            // Now manually attach an NSProperty child under the hero.
            var scoreMember = RequireNSGetter(client, "member-score");
            var nsg = new NeoMemberNSProperty(client, scoreMember, null);
            nsg.parent = hero;  // simulates collection-side wiring

            var result = nsg.Compute();  // no explicit thisValue

            Assert.IsTrue(result.ok, $"Expected ok via parent walk; got: {result.error}");
            Assert.AreEqual(3.0, result.value);
        }

        private static FunctionWithReturnType ReturnFunction(
            Pointer pointer,
            MemberKind returnType)
        {
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new Variable[0],
                typeInfo = new PrimitiveTypeInfo
                {
                    type = returnType,
                    required = true,
                },
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = pointer,
                    },
                },
            };
        }

        private static void AssertGeneratedValueSurface(
            NeoClient client,
            NeoGeneratedClassValue generated)
        {
            Assert.IsNull(EvaluateThisMember(client, generated, "Null"));
            Assert.AreEqual(true, EvaluateThisMember(client, generated, "Bool"));
            Assert.AreEqual(7.0, EvaluateThisMember(client, generated, "Int"));
            Assert.AreEqual(2.5, EvaluateThisMember(client, generated, "Float"));
            Assert.AreEqual("hello", EvaluateThisMember(client, generated, "String"));
            Assert.AreEqual("computed", EvaluateThisMember(client, generated, "Getter"));

            var list = EvaluateThisMember(client, generated, "List") as object?[];
            Assert.IsNotNull(list);
            Assert.AreEqual(2, list!.Length);
            Assert.AreEqual("v-list-1", list[0]);

            var dictionary = EvaluateThisMember(client, generated, "Dictionary")
                as IDictionary<string, object?>;
            Assert.IsNotNull(dictionary);
            Assert.AreEqual("v-dict-value", dictionary!["first"]);

            Assert.AreEqual(
                "child",
                EvaluatePointer(
                    client,
                    generated,
                    KeyOf(ThisPointer(), "ClassChild", "Text")));

            var selectedEnum = EvaluateThisMember(client, generated, "Enum") as object?[];
            Assert.IsNotNull(selectedEnum);
            Assert.AreEqual("red", selectedEnum![0]);

            var lookup = EvaluateThisMember(client, generated, "LookupSet") as object?[];
            Assert.IsNotNull(lookup);
            Assert.AreEqual(2, lookup!.Length);
            Assert.AreEqual("v-list-2", lookup[1]);
        }

        private static object? EvaluateThisMember(
            NeoClient client,
            NeoGeneratedClassValue generated,
            string key)
        {
            return EvaluatePointer(client, generated, KeyOf(ThisPointer(), key));
        }

        private static object? EvaluatePointer(
            NeoClient client,
            NeoGeneratedClassValue generated,
            Pointer pointer)
        {
            return NSGetterEvaluator.Evaluate(
                ReturnFunction(pointer, MemberKind.String),
                new NSGetterEvaluator.Context(
                    client,
                    thisValue: generated,
                    rootValue: null));
        }

        private static NeoClient LoadNativeFunctionClient(
            out ClassMember receiverMember)
        {
            var functionMember = new FunctionMember
            {
                id = "member-native-ping",
                projectId = "project-native-function",
                name = "Ping",
                kind = MemberKind.Function,
                returnTypeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                argumentTypes = new FunctionArgumentTypeInfo[]
                {
                    new FunctionArgumentTypeInfo
                    {
                        name = "message",
                        type = MemberKind.String,
                        required = true,
                    },
                },
                Dispatch = NeoFunctionDispatchKind.Synchronous,
                createdAt = "x",
                updatedAt = "x",
            };
            receiverMember = ClassMember(
                "member-native-receiver",
                "NativeReceiver",
                "class-native-receiver");
            receiverMember.valueId = "v-native-receiver";
            var rootMember = ClassMember(
                "member-native-root",
                "Root",
                "class-native-root");
            var rootSaveMember = ClassMember(
                "member-native-save",
                "Save",
                "class-native-root");
            var rootSessionMember = ClassMember(
                "member-native-session",
                "Session",
                "class-native-root");
            var receiverClass = NeoSchemaClass(
                "class-native-receiver",
                "NativeReceiver",
                new Dictionary<string, string>
                {
                    ["Ping"] = functionMember.id,
                });
            var rootClass = NeoSchemaClass(
                "class-native-root",
                "NativeRoot",
                new Dictionary<string, string>());
            var data = new ProjectData
            {
                project = new Project
                {
                    id = "project-native-function",
                    name = "Native Function",
                    rootAssetsMemberId = rootMember.id,
                    rootSaveFileMemberId = rootSaveMember.id,
                    rootSessionMemberId = rootSessionMember.id,
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = new Dictionary<string, NeoCompose.Runtime.Json.Member>
                {
                    [functionMember.id] = functionMember,
                    [receiverMember.id] = receiverMember,
                    [rootMember.id] = rootMember,
                    [rootSaveMember.id] = rootSaveMember,
                    [rootSessionMember.id] = rootSessionMember,
                },
                values = new Dictionary<string, MemberValue>
                {
                    ["v-native-root"] = ObjectValue(
                        "v-native-root",
                        rootClass.id,
                        new Dictionary<string, string>()),
                    ["v-native-receiver"] = ObjectValue(
                        "v-native-receiver",
                        receiverClass.id,
                        new Dictionary<string, string>()),
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [receiverClass.id] = receiverClass,
                },
            }.WithUserRoot();
            return NeoTestSaveStack.ClientFromSchema(data);
        }

        private static NeoClient LoadGeneratedValueSurfaceClient(
            out ClassMember testMember,
            out ObjectMemberValue readOnlyRow,
            out ObjectMemberValue savedRow,
            NeoMemberSelectionKind lookupSelection = NeoMemberSelectionKind.Multi,
            bool inheritLookupSelection = false,
            bool singletonLookup = false)
        {
            var childTextMember = StringMember("member-child-text", "ChildText");
            var childClass = NeoSchemaClass("class-child", "Child", new Dictionary<string, string>
            {
                ["Text"] = childTextMember.id,
            });

            var nullMember = NullMember("member-null", "Null");
            var boolMember = BoolMember("member-bool", "Bool");
            var intMember = IntMember("member-int", "Int");
            var floatMember = FloatMember("member-float", "Float");
            var stringMember = StringMember("member-string", "String");
            var listEntryMember = StringMember("member-list-entry", "ListEntry");
            var listMember = ListMember("member-list", "List", listEntryMember.id);
            var dictionaryEntryMember = StringMember("member-dict-entry", "DictionaryEntry");
            var dictionaryMember = DictionaryMember(
                "member-dictionary",
                "Dictionary",
                dictionaryEntryMember.id);
            var classChildMember = ClassMember("member-class-child", "ClassChild", childClass.id);
            var enumModel = new NeoCompose.Runtime.Json.Enum
            {
                id = "enum-color",
                projectId = "project-generated-surface",
                name = "Color",
                options = new Dictionary<string, EnumOption>
                {
                    ["red"] = new EnumOption { text = "Red" },
                },
                createdAt = "x",
                updatedAt = "x",
            };
            var enumMember = EnumMember("member-enum", "Enum", enumModel.id);
            var lookupMember = LookupMember(
                "member-lookup-set",
                "LookupSet",
                listMember.id,
                "v-list");
            lookupMember.Selection = lookupSelection;
            var baseLookupMember = lookupMember;
            if (inheritLookupSelection)
            {
                lookupMember = new LookupMember
                {
                    id = "member-lookup-override",
                    projectId = lookupMember.projectId,
                    name = lookupMember.name,
                    kind = MemberKind.Lookup,
                    extendsMemberId = baseLookupMember.id,
                    collectionMemberId = listMember.id,
                    createdAt = "x",
                    updatedAt = "x",
                };
            }
            var getterMember = NSPropertyMember("member-getter", "Getter");

            testMember = ClassMember("member-test", "Test", "class-test");
            var rootMember = ClassMember("member-root", "Root", "class-root");
            var rootSaveMember = ClassMember("member-save", "Save", "class-root");
            var testType = NeoSchemaClass("class-test", "GeneratedSurface", new Dictionary<string, string>
            {
                ["Null"] = nullMember.id,
                ["Bool"] = boolMember.id,
                ["Int"] = intMember.id,
                ["Float"] = floatMember.id,
                ["String"] = stringMember.id,
                ["List"] = listMember.id,
                ["Dictionary"] = dictionaryMember.id,
                ["ClassChild"] = classChildMember.id,
                ["Enum"] = enumMember.id,
                ["LookupSet"] = lookupMember.id,
                ["Getter"] = getterMember.id,
            });
            var rootClass = NeoSchemaClass("class-root", "Root", new Dictionary<string, string>());

            var values = new Dictionary<string, MemberValue>
            {
                ["v-assets"] = ObjectValue("v-assets", "class-root", new Dictionary<string, string>()),
                ["v-null"] = NullValue("v-null"),
                ["v-bool"] = BoolValue("v-bool", true),
                ["v-int"] = NumberValue("v-int", 7),
                ["v-float"] = NumberValue("v-float", 2.5),
                ["v-string"] = StringValue("v-string", "hello"),
                ["v-list-1"] = StringValue("v-list-1", "first"),
                ["v-list-2"] = StringValue("v-list-2", "second"),
                ["v-list"] = ArrayValue("v-list", "v-list-1", "v-list-2"),
                ["v-dict-value"] = StringValue("v-dict-value", "dict"),
                ["v-dictionary"] = ObjectValue(
                    "v-dictionary",
                    null,
                    new Dictionary<string, string>
                    {
                        ["first"] = "v-dict-value",
                    }),
                ["v-child-text"] = StringValue("v-child-text", "child"),
                ["v-child"] = ObjectValue(
                    "v-child",
                    childClass.id,
                    new Dictionary<string, string>
                    {
                        ["Text"] = "v-child-text",
                    }),
                ["v-enum"] = ArrayValue("v-enum", "red"),
                ["v-lookup"] = singletonLookup
                    ? ArrayValue("v-lookup", "v-list-1")
                    : ArrayValue("v-lookup", "v-list-1", "v-list-2"),
            };
            readOnlyRow = ObjectValue(
                "v-readonly-test",
                testType.id,
                GeneratedValueSurfaceMap());
            savedRow = ObjectValue(
                "v-saved-test",
                testType.id,
                GeneratedValueSurfaceMap());
            values[readOnlyRow.id] = readOnlyRow;
            var data = new ProjectData
            {
                project = new Project
                {
                    id = "project-generated-surface",
                    name = "Generated Surface",
                    rootAssetsMemberId = rootMember.id,
                    rootSaveFileMemberId = rootSaveMember.id,
                    rootSessionMemberId = rootSaveMember.id,
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = new Dictionary<string, NeoCompose.Runtime.Json.Member>
                {
                    [rootMember.id] = rootMember,
                    [rootSaveMember.id] = rootSaveMember,
                    [testMember.id] = testMember,
                    [nullMember.id] = nullMember,
                    [boolMember.id] = boolMember,
                    [intMember.id] = intMember,
                    [floatMember.id] = floatMember,
                    [stringMember.id] = stringMember,
                    [listEntryMember.id] = listEntryMember,
                    [listMember.id] = listMember,
                    [dictionaryEntryMember.id] = dictionaryEntryMember,
                    [dictionaryMember.id] = dictionaryMember,
                    [classChildMember.id] = classChildMember,
                    [childTextMember.id] = childTextMember,
                    [enumMember.id] = enumMember,
                    [lookupMember.id] = lookupMember,
                    [getterMember.id] = getterMember,
                },
                values = values,
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [testType.id] = testType,
                    [childClass.id] = childClass,
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>
                {
                    [enumModel.id] = enumModel,
                },
                localization = new ProjectLocalizationExport
                {
                    schemaVersion = 1,
                    mainLocale = "en-US",
                    supportedLocales = new[]
                    {
                        new ProjectLocalizationLocale { locale = "en-US" },
                    },
                    textIds = new[] { "text-string", "text-red" },
                    mainLocaleFileName = "en-US.json",
                    localeFileNames = new Dictionary<string, string>
                    {
                        ["en-US"] = "en-US.json",
                    },
                    formatting = new ProjectLocalizationFormatting
                    {
                        syntax = "smart-format",
                        sourceSyntax = "icu",
                    },
                },
            }.WithUserRoot();
            data.members[baseLookupMember.id] = baseLookupMember;
            var client = NeoTestSaveStack.ClientFromSchema(data);
            client.Localization.TryAddLoadedLocale(new ProjectLocalizationLocaleFile
            {
                schemaVersion = 1,
                projectId = data.project.id,
                versionId = "version-1",
                locale = "en-US",
                formattingSyntax = "smart-format",
                values = new Dictionary<string, string?>
                {
                    ["text-string"] = "Localized string",
                    ["text-red"] = "Localized red",
                },
            });
            client.SetSaveValue(savedRow);
            return client;
        }

        /// <summary>
        /// A localized string read carries no format arguments, so the value
        /// is the localized template. Formatting it anyway could only
        /// succeed on placeholder-free text and warned — with a stack
        /// capture — on every read of a template that expects arguments
        /// (Neowyn's seed DescriptionTemplate, ~2000 warnings per session).
        /// </summary>
        [Test]
        public void LocalizedStringRead_ReturnsTheTemplateWithoutFormatting()
        {
            var description = StringMember("member-localized-description", "Description");
            var rootAssetsMember = ClassMember("member-localized-root-assets", "Assets", "class-localized-root");
            rootAssetsMember.valueId = "value-localized-root";
            var rootSaveMember = ClassMember("member-localized-root-save", "Save", "class-localized-root");
            rootSaveMember.DeclaredStorage = NeoMemberStorage.Save;
            var rootSessionMember = ClassMember("member-localized-root-session", "Session", "class-localized-root");
            rootSessionMember.DeclaredStorage = NeoMemberStorage.Session;
            var rootClass = NeoSchemaClass(
                "class-localized-root",
                "LocalizedRoot",
                new Dictionary<string, string> { ["Description"] = description.id });
            var rootRow = ObjectValue(
                "value-localized-root",
                rootClass.id,
                new Dictionary<string, string> { ["Description"] = "value-localized-description" });
            var data = new ProjectData
            {
                project = new Project
                {
                    id = "project-localized-read",
                    name = "Localized Read",
                    rootAssetsMemberId = rootAssetsMember.id,
                    rootSaveFileMemberId = rootSaveMember.id,
                    rootSessionMemberId = rootSessionMember.id,
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = new Dictionary<string, NeoCompose.Runtime.Json.Member>
                {
                    [rootAssetsMember.id] = rootAssetsMember,
                    [rootSaveMember.id] = rootSaveMember,
                    [rootSessionMember.id] = rootSessionMember,
                    [description.id] = description,
                },
                values = new Dictionary<string, MemberValue>
                {
                    [rootRow.id] = rootRow,
                    ["value-localized-description"] = new StringMemberValue
                    {
                        id = "value-localized-description",
                        value = "seed-description",
                        neoLocalizationMode = NeoStringLocalizationMode.TextId,
                    },
                },
                classes = new Dictionary<string, NeoSchemaClass> { [rootClass.id] = rootClass },
            }.WithUserRoot();
            const string template = "A seed that grows into a {PlantName} during the {Season}.";
            var localization = NeoLocalization.CreateEmpty(null);
            Assert.IsTrue(localization.TryAddLoadedLocale(new ProjectLocalizationLocaleFile
            {
                schemaVersion = 1,
                projectId = data.project.id,
                versionId = "version-1",
                locale = "en-US",
                formattingSyntax = "smart-format",
                values = new Dictionary<string, string?> { ["seed-description"] = template },
            }));
            using var client = NeoTestSaveStack.ClientFromSchema(data, localization: localization);

            object? evaluated = NSGetterEvaluator.Evaluate(
                ReturnFunction(
                    KeyOf(new ReferencePointer { type = PointerKind.Reference, valueId = rootRow.id }, "Description"),
                    MemberKind.String),
                new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null));
            Assert.AreEqual(template, evaluated);
            Assert.AreEqual(template, new NeoMemberString(client, description, "value-localized-description").Text);
            LogAssert.NoUnexpectedReceived();
        }

        /// <summary>
        /// A localized String entry stores its text id. Reading it through
        /// its List or Dictionary resolves the text, as a member read does:
        /// indexing, foreach, and collection callbacks all see the entry.
        /// </summary>
        [Test]
        public void LocalizedCollectionEntryReads_ResolveTheirText()
        {
            var commandEntry = StringMember("member-command-entry", "Item");
            var commands = ListMember("member-commands", "Commands", commandEntry.id);
            var labelEntry = StringMember("member-label-entry", "Item");
            var labels = DictionaryMember("member-labels", "Labels", labelEntry.id);
            var rootAssetsMember = ClassMember("member-entries-root-assets", "Assets", "class-entries-root");
            rootAssetsMember.valueId = "value-entries-root";
            var rootSaveMember = ClassMember("member-entries-root-save", "Save", "class-entries-root");
            rootSaveMember.DeclaredStorage = NeoMemberStorage.Save;
            var rootSessionMember = ClassMember("member-entries-root-session", "Session", "class-entries-root");
            rootSessionMember.DeclaredStorage = NeoMemberStorage.Session;
            var rootClass = NeoSchemaClass(
                "class-entries-root",
                "EntriesRoot",
                new Dictionary<string, string> { ["Commands"] = commands.id, ["Labels"] = labels.id });
            var rootRow = ObjectValue(
                "value-entries-root",
                rootClass.id,
                new Dictionary<string, string> { ["Commands"] = "value-commands", ["Labels"] = "value-labels" });
            var data = new ProjectData
            {
                project = new Project
                {
                    id = "project-localized-entries",
                    name = "Localized Entries",
                    rootAssetsMemberId = rootAssetsMember.id,
                    rootSaveFileMemberId = rootSaveMember.id,
                    rootSessionMemberId = rootSessionMember.id,
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = new Dictionary<string, NeoCompose.Runtime.Json.Member>
                {
                    [rootAssetsMember.id] = rootAssetsMember,
                    [rootSaveMember.id] = rootSaveMember,
                    [rootSessionMember.id] = rootSessionMember,
                    [commands.id] = commands,
                    [commandEntry.id] = commandEntry,
                    [labels.id] = labels,
                    [labelEntry.id] = labelEntry,
                },
                values = new Dictionary<string, MemberValue>
                {
                    [rootRow.id] = rootRow,
                    ["value-commands"] = ArrayValue("value-commands", "value-command"),
                    ["value-command"] = StringValue("value-command", "text-command"),
                    ["value-labels"] = ObjectValue(
                        "value-labels",
                        null,
                        new Dictionary<string, string> { ["first"] = "value-label" }),
                    ["value-label"] = StringValue("value-label", "text-label"),
                },
                classes = new Dictionary<string, NeoSchemaClass> { [rootClass.id] = rootClass },
            }.WithUserRoot();
            var localization = NeoLocalization.CreateEmpty(null);
            Assert.IsTrue(localization.TryAddLoadedLocale(new ProjectLocalizationLocaleFile
            {
                schemaVersion = 1,
                projectId = data.project.id,
                versionId = "version-1",
                locale = "en-US",
                formattingSyntax = "smart-format",
                values = new Dictionary<string, string?>
                {
                    ["text-command"] = "add pickaxe.stone",
                    ["text-label"] = "First",
                },
            }));
            using var client = NeoTestSaveStack.ClientFromSchema(data, localization: localization);
            var root = new ReferencePointer { type = PointerKind.Reference, valueId = rootRow.id };
            object? Evaluate(Pointer pointer, MemberKind returnType) => NSGetterEvaluator.Evaluate(
                ReturnFunction(pointer, returnType),
                new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null));

            var indexed = new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf { pointer = KeyOf(root, "Commands"), key = IntPointer(0) },
            };
            Assert.AreEqual("add pickaxe.stone", Evaluate(indexed, MemberKind.String), "list[i]");
            Assert.AreEqual("First", Evaluate(KeyOf(root, "Labels", "first"), MemberKind.String), "dictionary[key]");
            var contains = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ContainsFunction
                {
                    type = FunctionKind.Contains,
                    info = new FunctionCollectionContainsInfo
                    {
                        collectionPointer = KeyOf(root, "Commands"),
                        valuePointer = StringPointer("add pickaxe.stone"),
                    },
                },
            };
            Assert.AreEqual(true, Evaluate(contains, MemberKind.Bool), "collection callbacks");
            // A string equal to a storage id still compares against localized text.
            ((ContainsFunction)contains.function).info.valuePointer = StringPointer("value-command");
            var enclosing = client.BeginGetterReadCapture();
            Assert.AreEqual(false, Evaluate(contains, MemberKind.Bool), "storage ids are not string values");
            var capture = client.EndGetterReadCapture(enclosing);
            Assert.IsTrue(capture.reads!.Contains("value-command"), "the resolved text determines membership");
            client.RecycleGetterCapture(capture);
            var ctx = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null);
            object? list = NSGetterEvaluator.Evaluate(ReturnFunction(KeyOf(root, "Commands"), MemberKind.List), ctx);
            var listEntries = new NSGetterEvaluator.CollectionSnapshot();
            listEntries.Take(list, ctx);
            Assert.AreEqual(
                "add pickaxe.stone",
                listEntries.Resolve(0, ctx),
                "foreach");
            FunctionPointer Where(bool keep) => new FunctionPointer
            {
                type = PointerKind.Function,
                function = new WhereFunction
                {
                    type = FunctionKind.Where,
                    info = new FunctionCollectionBoolInfo
                    {
                        collectionPointer = KeyOf(root, "Commands"),
                        function = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            parameters = new[]
                            {
                                new Variable
                                {
                                    id = "entry",
                                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "entry" },
                                },
                            },
                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true },
                            instructions = new Instruction[]
                            {
                                new ReturnInstruction { type = InstructionKind.Return, pointer = BoolPointer(keep) },
                            },
                        },
                    },
                },
            };
            FunctionPointer where = Where(keep: true);
            var whereIndexed = new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf { pointer = where, key = IntPointer(0) },
            };
            Assert.AreEqual("add pickaxe.stone", Evaluate(whereIndexed, MemberKind.String), "Where(...)[i]");
            // An empty result can be the shared empty array; filtering to
            // nothing repeatedly must not register it twice.
            FunctionPointer none = Where(keep: false);
            CollectionAssert.IsEmpty((object?[])Evaluate(none, MemberKind.List)!, "first empty Where");
            var empty = (object?[])Evaluate(none, MemberKind.List)!;
            CollectionAssert.IsEmpty(empty, "second empty Where");
            Assert.IsNull(NSGetterEvaluator.CollectionEntryMember(empty, ctx), "a shared empty array carries no entry member");
            object? filtered = NSGetterEvaluator.Evaluate(ReturnFunction(where, MemberKind.List), ctx);
            var filteredEntries = new NSGetterEvaluator.CollectionSnapshot();
            filteredEntries.Take(filtered, ctx);
            Assert.AreEqual(
                "add pickaxe.stone",
                filteredEntries.Resolve(0, ctx),
                "foreach over Where");
            var scope = new Dictionary<string, object?> { ["commands"] = filtered };
            var local = new VariablePointer { type = PointerKind.Variable, variableId = "commands" };
            void MutateLocal(string mutation, string text) => NeoScriptExecutor.Execute(client, new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new Variable[0],
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[]
                {
                    new CollectionCallInstruction
                    {
                        type = InstructionKind.CollectionCall,
                        target = new WriteTarget
                        {
                            pointer = local,
                            typeInfo = new CollectionTypeInfo
                            {
                                type = MemberKind.List,
                                required = true,
                                entryTypeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                            },
                            writability = WritabilityKind.Local,
                        },
                        mutation = mutation,
                        args = new Pointer[] { StringPointer(text) },
                    },
                },
            }, scope, ctx);
            MutateLocal(CollectionMutationKind.Add, "look");
            var localIndexed = new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf { pointer = local, key = IntPointer(0) },
            };
            Assert.AreEqual("add pickaxe.stone", NSGetterEvaluator.EvaluatePointer(localIndexed, scope, ctx), "mutated local[i]");
            MutateLocal(CollectionMutationKind.Remove, "add pickaxe.stone");
            CollectionAssert.AreEqual(new object?[] { "look" }, (object?[])scope["commands"]!, "local Remove by text");
        }

        private static NeoClient LoadAbstractReadonlyClassDefaultClient(
            out ObjectMemberValue rootRow,
            out ClassMember statsMember,
            out IntMember abstractDamage)
        {
            abstractDamage = IntMember("member-abstract-damage", "Damage");
            abstractDamage.DeclaredRequirement = NeoMemberRequirementKind.Required;
            abstractDamage.DeclaredStorage = NeoMemberStorage.Immutable;
            abstractDamage.DeclaredModifier = NeoMemberModifierKind.Abstract;
            abstractDamage.DeclaredMutability = NeoMemberMutabilityKind.ReadOnly;

            var concreteDamage = IntMember("member-concrete-damage", "Damage");
            concreteDamage.DeclaredRequirement = NeoMemberRequirementKind.Required;
            concreteDamage.DeclaredStorage = NeoMemberStorage.Immutable;
            concreteDamage.DeclaredModifier = NeoMemberModifierKind.Virtual;
            concreteDamage.DeclaredMutability = NeoMemberMutabilityKind.ReadOnly;
            concreteDamage.extendsMemberId = abstractDamage.id;
            concreteDamage.defaultValue = new NumberMemberValueBase { value = 42 };

            statsMember = ClassMember(
                "member-readonly-stats",
                "Stats",
                "class-abstract-stats");
            statsMember.DeclaredRequirement = NeoMemberRequirementKind.Required;
            statsMember.DeclaredStorage = NeoMemberStorage.Immutable;
            statsMember.DeclaredMutability = NeoMemberMutabilityKind.ReadOnly;
            statsMember.defaultValue = new ObjectMemberValueBase
            {
                classId = "class-concrete-stats",
                value = new Dictionary<string, string>(),
            };

            var rootAssetsMember = ClassMember(
                "member-abstract-readonly-root-assets",
                "Assets",
                "class-abstract-readonly-root");
            rootAssetsMember.valueId = "value-abstract-readonly-root";
            var rootSaveMember = ClassMember(
                "member-abstract-readonly-root-save",
                "Save",
                "class-abstract-readonly-root");
            rootSaveMember.DeclaredStorage = NeoMemberStorage.Save;
            var rootSessionMember = ClassMember(
                "member-abstract-readonly-root-session",
                "Session",
                "class-abstract-readonly-root");
            rootSessionMember.DeclaredStorage = NeoMemberStorage.Session;

            var rootClass = NeoSchemaClass(
                "class-abstract-readonly-root",
                "AbstractReadonlyRoot",
                new Dictionary<string, string> { ["Stats"] = statsMember.id });
            var abstractStatsClass = NeoSchemaClass(
                "class-abstract-stats",
                "AbstractStats",
                new Dictionary<string, string> { ["Damage"] = abstractDamage.id });
            abstractStatsClass.DeclaredModifier = NeoClassModifierKind.Abstract;
            var concreteStatsClass = NeoSchemaClass(
                "class-concrete-stats",
                "ConcreteStats",
                new Dictionary<string, string> { ["Damage"] = concreteDamage.id });
            concreteStatsClass.extendsClassId = abstractStatsClass.id;

            rootRow = ObjectValue(
                "value-abstract-readonly-root",
                rootClass.id,
                new Dictionary<string, string>());
            var data = new ProjectData
            {
                project = new Project
                {
                    id = "project-abstract-readonly-evaluator",
                    name = "Abstract Readonly Evaluator",
                    rootAssetsMemberId = rootAssetsMember.id,
                    rootSaveFileMemberId = rootSaveMember.id,
                    rootSessionMemberId = rootSessionMember.id,
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = new Dictionary<string, NeoCompose.Runtime.Json.Member>
                {
                    [rootAssetsMember.id] = rootAssetsMember,
                    [rootSaveMember.id] = rootSaveMember,
                    [rootSessionMember.id] = rootSessionMember,
                    [statsMember.id] = statsMember,
                    [abstractDamage.id] = abstractDamage,
                    [concreteDamage.id] = concreteDamage,
                },
                values = new Dictionary<string, MemberValue>
                {
                    [rootRow.id] = rootRow,
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [abstractStatsClass.id] = abstractStatsClass,
                    [concreteStatsClass.id] = concreteStatsClass,
                },
            }.WithUserRoot();
            return NeoTestSaveStack.ClientFromSchema(data);
        }

        private static Dictionary<string, string> GeneratedValueSurfaceMap()
        {
            return new Dictionary<string, string>
            {
                ["Null"] = "v-null",
                ["Bool"] = "v-bool",
                ["Int"] = "v-int",
                ["Float"] = "v-float",
                ["String"] = "v-string",
                ["List"] = "v-list",
                ["Dictionary"] = "v-dictionary",
                ["ClassChild"] = "v-child",
                ["Enum"] = "v-enum",
                ["LookupSet"] = "v-lookup",
            };
        }

        private static ValuePointer BoolPointer(bool value)
        {
            return new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Bool,
                        required = true,
                    },
                    value = JToken.FromObject(value),
                },
            };
        }

        private static ValuePointer IntPointer(int value)
        {
            return new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Int,
                        required = true,
                    },
                    value = JToken.FromObject(value),
                },
            };
        }

        private static ValuePointer StringPointer(string value)
        {
            return new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    },
                    value = JToken.FromObject(value),
                },
            };
        }

        private static KeyOfPointer KeyOf(Pointer receiver, string key)
        {
            return new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf
                {
                    pointer = receiver,
                    key = StringPointer(key),
                },
            };
        }

        private static KeyOfPointer KeyOf(Pointer receiver, string firstKey, string secondKey)
        {
            return KeyOf(KeyOf(receiver, firstKey), secondKey);
        }

        private static VariablePointer ThisPointer()
        {
            return new VariablePointer
            {
                type = PointerKind.Variable,
                variableId = "__this__",
            };
        }

        private static NeoSchemaClass NeoSchemaClass(
            string id,
            string name,
            Dictionary<string, string> schema)
        {
            return new NeoSchemaClass
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                schema = schema,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static NullMember NullMember(string id, string name)
        {
            return new NullMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.Null,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static BoolMember BoolMember(string id, string name)
        {
            return new BoolMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.Bool,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static IntMember IntMember(string id, string name)
        {
            return new IntMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.Int,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static FloatMember FloatMember(string id, string name)
        {
            return new FloatMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.Float,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static StringMember StringMember(string id, string name)
        {
            return new StringMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.String,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static ListMember ListMember(
            string id,
            string name,
            string entryMemberId)
        {
            return new ListMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.List,
                entryMemberId = entryMemberId,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static DictionaryMember DictionaryMember(
            string id,
            string name,
            string entryMemberId)
        {
            return new DictionaryMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.Dictionary,
                entryMemberId = entryMemberId,
                KeyKind = NeoDictionaryKeyKind.String,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static ClassMember ClassMember(
            string id,
            string name,
            string classId)
        {
            return new ClassMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.Class,
                DeclaredClassId = classId,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static EnumMember EnumMember(
            string id,
            string name,
            string enumId)
        {
            return new EnumMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.Enum,
                enumId = enumId,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static LookupMember LookupMember(
            string id,
            string name,
            string collectionMemberId,
            string collectionValueId)
        {
            return new LookupMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.Lookup,
                collectionMemberId = collectionMemberId,
                collectionValueId = collectionValueId,
                Selection = NeoMemberSelectionKind.Multi,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static NSPropertyMember NSPropertyMember(string id, string name)
        {
            return new NSPropertyMember
            {
                id = id,
                projectId = "project-generated-surface",
                name = name,
                kind = MemberKind.NSProperty,
                code = "return \"computed\";",
                returnTypeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                getter = ReturnFunction(StringPointer("computed"), MemberKind.String),
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static NullMemberValue NullValue(string id)
        {
            return new NullMemberValue
            {
                id = id,
                createdAt = "x",
                updatedAt = "x",
                value = null,
            };
        }

        private static BoolMemberValue BoolValue(string id, bool value)
        {
            return new BoolMemberValue
            {
                id = id,
                createdAt = "x",
                updatedAt = "x",
                value = value,
            };
        }

        private static NumberMemberValue NumberValue(string id, double value)
        {
            return new NumberMemberValue
            {
                id = id,
                createdAt = "x",
                updatedAt = "x",
                value = value,
            };
        }

        private static StringMemberValue StringValue(string id, string value)
        {
            return new StringMemberValue
            {
                id = id,
                createdAt = "x",
                updatedAt = "x",
                value = value,
            };
        }

        private static ArrayMemberValue ArrayValue(string id, params string[] value)
        {
            return new ArrayMemberValue
            {
                id = id,
                createdAt = "x",
                updatedAt = "x",
                value = value,
            };
        }

        private static ObjectMemberValue ObjectValue(
            string id,
            string? classId,
            Dictionary<string, string> value)
        {
            return new ObjectMemberValue
            {
                id = id,
                classId = classId,
                createdAt = "x",
                updatedAt = "x",
                value = value,
            };
        }

        private sealed class TestReadOnlyGeneratedValue : NeoGeneratedClassValue
        {
            public TestReadOnlyGeneratedValue(NeoClient client, NeoMemberClass node)
                : base(client, node, "class-test")
            {
            }
        }

        private sealed class TestGeneratedValue : NeoGeneratedClassValue
        {
            public TestGeneratedValue(NeoClient client, NeoMemberClassWritable node)
                : base(client, node, "class-test")
            {
            }
        }

        private interface IFunctionTestValueFunctionHandler
        {
            string Ping(string message);
        }

        private sealed class TestFunctionHandler : IFunctionTestValueFunctionHandler
        {
            public int CallCount
            {
                get; private set;
            }

            public string Ping(string message)
            {
                CallCount += 1;
                return $"handled:{message}";
            }
        }

        private sealed class FunctionTestValue : NeoGeneratedClassValue
        {
            private FunctionTestValue(NeoClient client, NeoMemberClass node)
                : base(client, node, "class-native-receiver")
            {
            }

            public IFunctionTestValueFunctionHandler? FunctionHandler
            {
                get => FunctionHandlerObject as IFunctionTestValueFunctionHandler;
                set => FunctionHandlerObject = value;
            }

            public static FunctionTestValue Create(
                NeoClient client,
                NeoMemberClass node)
            {
                return NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                    client,
                    node,
                    () => new FunctionTestValue(client, node));
            }

            /// <summary>Mirrors a generated public constructor.</summary>
            public static FunctionTestValue Construct(NeoClient client)
            {
                return new FunctionTestValue(
                    client,
                    NeoGeneratedTypesSupport.CreateWritableClassValue(client, "class-native-receiver"));
            }

            public string Ping(string message)
            {
                if (FunctionHandler is null)
                {
                    throw new NeoFunctionHandlerMissingException(
                        "Cannot invoke Function 'Ping' on FunctionTestValue because FunctionHandler is not set.");
                }
                return FunctionHandler.Ping(message);
            }
        }

        private sealed class TestMemoryStore : INeoDialogueMemoryStore
        {
            private readonly Dictionary<string, TestDialogueMemory> dialogues = new();

            public TestDialogueMemory GetOrCreateTestDialogueMemory(string dialogueId)
            {
                return (TestDialogueMemory)GetOrCreateDialogueMemory(dialogueId);
            }

            public INeoDialogueMemory GetOrCreateDialogueMemory(string dialogueId)
            {
                if (!dialogues.TryGetValue(dialogueId, out TestDialogueMemory memory))
                {
                    memory = new TestDialogueMemory();
                    dialogues[dialogueId] = memory;
                }
                return memory;
            }

            public INeoDialogueMemory? FindDialogueMemory(string dialogueId)
            {
                return dialogues.TryGetValue(dialogueId, out TestDialogueMemory memory)
                    ? memory
                    : null;
            }
        }

        private sealed class TestDialogueMemory : INeoDialogueMemory
        {
            private readonly Dictionary<string, TestTextNodeMemory> textNodes = new();

            public int VisitCount
            {
                get; set;
            }
            public string? LastVisitedAt
            {
                get; set;
            }

            public INeoTextNodeMemory GetOrCreateTextNodeMemory(string textNodeId)
            {
                if (!textNodes.TryGetValue(textNodeId, out TestTextNodeMemory memory))
                {
                    memory = new TestTextNodeMemory();
                    textNodes[textNodeId] = memory;
                }
                return memory;
            }

            public INeoTextNodeMemory? FindTextNodeMemory(string textNodeId)
            {
                return textNodes.TryGetValue(textNodeId, out TestTextNodeMemory memory)
                    ? memory
                    : null;
            }
        }

        private sealed class TestTextNodeMemory : INeoTextNodeMemory
        {
            private readonly HashSet<string> choices = new();

            public int VisitCount
            {
                get; set;
            }
            public string? LastVisitedAt
            {
                get; set;
            }
            public string? MostRecentChoiceId
            {
                get; set;
            }

            public bool HasChoice(string choiceId)
            {
                return choices.Contains(choiceId);
            }

            public void AddChoice(string choiceId, string createdAt)
            {
                choices.Add(choiceId);
            }
        }
    }
}
