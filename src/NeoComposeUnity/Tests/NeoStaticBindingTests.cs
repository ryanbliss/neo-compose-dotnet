// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Tests
{
    public class NeoStaticBindingTests
    {
        [Test]
        public void AuthoredSessionStaticDefaultIsReachableBeforeTheFirstWrite()
        {
            using var client = BuildClient();
            Assert.IsTrue(client.CanProveUnreachable(NeoValueOwnership.Session, new[] { "no-incoming-edges" }));
            Assert.IsFalse(client.CanProveUnreachable(NeoValueOwnership.Session, new[] { "static-count-authored" }));
        }

        [Test]
        public void ClientsOfOneProjectShareStaticMembersUntilTheSchemaChanges()
        {
            string[] added = { "static-added-authored" };
            using var first = BuildClient();
            ProjectData data = first.ProjectDataForRuntime;
            Assert.IsTrue(first.CanProveUnreachable(NeoValueOwnership.Session, added));
            var shared = first.AuthoredIndexes.staticMembers;

            using var second = NeoTestSaveStack.ClientFromSchema(data);
            Assert.IsTrue(second.CanProveUnreachable(NeoValueOwnership.Session, added));
            Assert.AreSame(shared, second.AuthoredIndexes.staticMembers);

            data.members["static-added"] = new IntMember
            {
                id = "static-added",
                name = "Added",
                kind = MemberKind.Int,
                Modifier = NeoMemberModifierKind.Static,
                Storage = NeoMemberStorage.Session,
                valueId = added[0],
            };
            data.classes["rules-class"].schema["Added"] = "static-added";
            first.InvalidateSchemaResolutionCaches();
            Assert.IsFalse(first.CanProveUnreachable(NeoValueOwnership.Session, added));
        }

        [Test]
        public void ClientFindsTheOwnerOfADefaultRowAnotherClientLoads()
        {
            using var loading = BuildClientWithActionPartition();
            using var reading = NeoTestSaveStack.ClientFromSchema(loading.ProjectDataForRuntime);
            MemberValue row = loading.ProjectDataForRuntime.valuePartitions.Load("actions").Rows["profile-tag-default"];
            Assert.IsNull(NeoGeneratedTypesSupport.InitializerActionOwnerMember(reading, row));
            var declarations = reading.AuthoredIndexes.initializers;
            Assert.NotNull(declarations);

            loading.LoadValuePartition("actions");
            Assert.AreEqual("profile-tags", NeoGeneratedTypesSupport.InitializerActionOwnerMember(reading, row));
            Assert.AreSame(declarations, reading.AuthoredIndexes.initializers,
                "Loading default rows must not rebuild the project declarations.");
        }

        [Test]
        public void ClientForgetsTheOwnerOfADefaultRowAnotherClientUnloads()
        {
            using var loading = BuildClientWithActionPartition();
            using var reading = NeoTestSaveStack.ClientFromSchema(loading.ProjectDataForRuntime);
            MemberValue row = loading.ProjectDataForRuntime.valuePartitions.Load("actions").Rows["profile-tag-default"];
            loading.LoadValuePartition("actions");
            // Drops any index built before the load, so this test covers the unload alone.
            loading.InvalidateSchemaResolutionCaches();
            Assert.AreEqual("profile-tags", NeoGeneratedTypesSupport.InitializerActionOwnerMember(reading, row));

            loading.UnloadValuePartition("actions");
            Assert.IsNull(NeoGeneratedTypesSupport.InitializerActionOwnerMember(reading, row));
        }

        /// <summary>The default entry of the instance list <c>Tags</c> is an action row in a named partition.</summary>
        private static NeoClient BuildClientWithActionPartition() => BuildClient(data =>
        {
            data.members["profile-tag-entry"] = new ActionMember
            {
                id = "profile-tag-entry",
                projectId = "static-project",
                name = "Tag",
                kind = MemberKind.NSAction,
                Requirement = NeoMemberRequirementKind.Optional,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Modifier = NeoMemberModifierKind.Virtual,
            };
            data.values.Remove("profile-tag-default");
            data.valuePartitions = NeoTestExport.Partitions(new Dictionary<string, JToken>
            {
                ["actions"] = JObject.Parse("{'profile-tag-default':{'id':'profile-tag-default','value':{'listeners':[]}}}"),
            });
        });

        [Test]
        public void SessionScalar_ReadsAuthoredThenWritesSameStableValueId()
        {
            NeoClient client = BuildClient();
            NeoStaticBinding binding = NeoGeneratedTypesSupport.StaticBinding(
                client,
                "static-count",
                NeoValueOwnership.Session);

            Assert.AreEqual("static-count-authored", binding.ValueId);
            Assert.AreEqual(
                5,
                NeoGeneratedTypesSupport.ReadInt(
                    binding.GetRequiredNode<NeoMemberInt>()));

            binding.SetValue(NeoGeneratedTypesSupport.Value(9));

            Assert.AreEqual("static-count-authored", binding.ValueId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                "static-count-authored",
                out NumberMemberValue? shadow));
            Assert.AreEqual(9, shadow!.value);
            Assert.Throws<ArgumentNullException>(() => binding.Clear());
        }

        [Test]
        public void ScalarWriteFromOnChanged_CommitsOnlyItsOwnLeaf()
        {
            NeoClient client = BuildClient();
            client.LoadValuePartition("scores:rules-class");
            NeoStaticBinding count = NeoGeneratedTypesSupport.StaticBinding(
                client,
                "static-count",
                NeoValueOwnership.Session);
            NeoStaticBinding score = NeoGeneratedTypesSupport.StaticBinding(
                client,
                "static-score",
                NeoValueOwnership.Save);
            // A first write joins the store through a plan; later scalar
            // writes replace the stored leaf through the shared commit scratch.
            count.SetValue(NeoGeneratedTypesSupport.Value(1));
            score.SetValue(NeoGeneratedTypesSupport.Value(1));
            string countId = count.ValueId!;
            string scoreId = score.ValueId!;

            var heardCounts = new List<double>();
            var heardScores = new List<double>();
            count.GetRequiredNode<NeoMemberInt>().OnChanged += _ =>
            {
                heardCounts.Add(StoredNumber(client, NeoValueOwnership.Session, countId));
                // Write once, so a replayed outer row fails an assert instead of recursing.
                if (heardCounts.Count == 1)
                    score.SetValue(NeoGeneratedTypesSupport.Value(20));
            };
            score.GetRequiredNode<NeoMemberInt>().OnChanged += _ =>
                heardScores.Add(StoredNumber(client, NeoValueOwnership.Save, scoreId));

            count.SetValue(NeoGeneratedTypesSupport.Value(9));

            CollectionAssert.AreEqual(new[] { 9d }, heardCounts, "count listener calls");
            CollectionAssert.AreEqual(new[] { 20d }, heardScores, "score listener calls");
            Assert.AreEqual(9d, StoredNumber(client, NeoValueOwnership.Session, countId));
            Assert.AreEqual(20d, StoredNumber(client, NeoValueOwnership.Save, scoreId));
        }

        private static double StoredNumber(NeoClient client, NeoValueOwnership ownership, string valueId)
        {
            Assert.IsTrue(client.TryGetValue(ownership, valueId, out NumberMemberValue? row));
            return row!.value!.Value;
        }

        [Test]
        public void OptionalSaveScalar_MaterializesBindingPersistsAndBecomesCollectableAfterClear()
        {
            NeoClient client = BuildClient();
            client.LoadValuePartition("scores:rules-class");
            NeoStaticBinding binding = NeoGeneratedTypesSupport.StaticBinding(
                client,
                "static-score",
                NeoValueOwnership.Save);

            Assert.IsNull(binding.ValueId);
            binding.SetValue(NeoGeneratedTypesSupport.Value(12));
            string valueId = binding.ValueId!;
            Assert.IsNotEmpty(valueId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                valueId,
                out NumberMemberValue? storedScore));
            Assert.AreEqual("scores:rules-class", storedScore!.mapKey);
            CollectionAssert.DoesNotContain(client.FindUnlinkedSaveValueIds(), valueId);

            ProjectSaveData saved = JsonConvert.DeserializeObject<ProjectSaveData>(
                client.SerializeSaveData())!;
            Assert.AreEqual(valueId, saved.staticBindings["static-score"]);

            binding.Clear();
            Assert.IsNull(binding.ValueId);
            CollectionAssert.Contains(client.FindUnlinkedSaveValueIds(), valueId);
            Assert.GreaterOrEqual(client.RunGarbageCollector(), 1);
            Assert.IsFalse(client.TryGetValue(valueId, out MemberValue? _));

            saved = JsonConvert.DeserializeObject<ProjectSaveData>(
                client.SerializeSaveData())!;
            Assert.IsTrue(saved.staticBindings.ContainsKey("static-score"));
            Assert.IsNull(saved.staticBindings["static-score"]);
            Assert.IsTrue(binding.RestoreAuthored());
            Assert.IsFalse(binding.RestoreAuthored());
        }

        [Test]
        public void RepeatReads_ReuseTheBindingAndItsNodeAcrossRebinds()
        {
            NeoClient client = BuildClient();
            client.LoadValuePartition("scores:rules-class");
            NeoStaticBinding binding = NeoGeneratedTypesSupport.StaticBinding(
                client,
                "static-score",
                NeoValueOwnership.Save);
            binding.SetValue(NeoGeneratedTypesSupport.Value(12));
            NeoMemberInt first = binding.GetRequiredNode<NeoMemberInt>();

            Assert.AreSame(
                binding,
                NeoGeneratedTypesSupport.StaticBinding(client, "static-score", NeoValueOwnership.Save));
            Assert.AreSame(first, binding.GetRequiredNode<NeoMemberInt>());
            Assert.Throws<InvalidOperationException>(() =>
                NeoGeneratedTypesSupport.StaticBinding(client, "static-score", NeoValueOwnership.Session));

            binding.Clear();
            binding.SetValue(NeoGeneratedTypesSupport.Value(7));
            NeoMemberInt rebound = binding.GetRequiredNode<NeoMemberInt>();

            // P112 §4.1: a slot rebinds at its derived id, so its node carries over.
            Assert.AreSame(first, rebound);
            Assert.AreEqual(NSGetterEvaluator.StaticSlotId("static-score"), binding.ValueId);
            Assert.AreEqual(7, NeoGeneratedTypesSupport.ReadInt(rebound));
        }

        [Test]
        public void HashInputsExcludeStaticValuesButKeepTheEnclosingCaptureAndCollection()
        {
            using var client = BuildClient();
            client.LoadValuePartition("scores:rules-class");
            const NeoValueOwnership session = NeoValueOwnership.Session;
            var count = NeoGeneratedTypesSupport.StaticBinding(client, "static-count", session);
            var score = NeoGeneratedTypesSupport.StaticBinding(client, "static-score", NeoValueOwnership.Save);
            var names = NeoGeneratedTypesSupport.StaticBinding(client, "static-names", session);
            score.SetValue(NeoGeneratedTypesSupport.Value(7));
            names.GetOrCreateWritableNode<NeoMemberListWritable>(Array.Empty<string>());
            string countId = count.ValueId!;
            string scoreId = score.ValueId!;
            string namesId = names.ValueId!;
            Assert.AreEqual(NSGetterEvaluator.StaticSlotId("static-score"), scoreId);
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var type = TypeBinding.Closed(new TypeHead(MemberKind.Object, true));
            long revision = client.StaticBindingRevision;
            var previous = client.BeginGetterReadCapture();
            var index = NSGetterEvaluator.GetStoredEqualityIndex(new ArrayMemberValue { id = "prices" }, type,
                session, ctx, new[] { "price" }, _ =>
                {
                    // Replay the same ids without going through a static accessor.
                    client.NoteRowRead(countId);
                    client.NoteRowRead(scoreId);
                    client.NoteRowRead(namesId);
                    return null;
                });
            var capture = client.EndGetterReadCapture(previous);
            Assert.IsTrue(capture.reads!.Contains(countId));
            Assert.IsTrue(capture.reads.Contains(scoreId));
            client.RecycleGetterCapture(capture);
            count.SetValue(NeoGeneratedTypesSupport.Value(1));
            score.SetValue(NeoGeneratedTypesSupport.Value(8));
            Assert.AreEqual(revision, client.StaticBindingRevision);
            Assert.IsTrue(index.Valid);
            score.Clear();
            Assert.Greater(client.StaticBindingRevision, revision);
            Assert.IsTrue(index.Valid);
            NSGetterEvaluator.InvalidateStoredEquality(client, session, namesId);
            Assert.IsFalse(index.Valid);
        }

        [Test]
        public void HeldBindingStillExcludesItsSignalAfterSchemaReset()
        {
            using var client = BuildClient();
            const NeoValueOwnership session = NeoValueOwnership.Session;
            var binding = NeoGeneratedTypesSupport.StaticBinding(client, "static-count", session);
            string? before = binding.ValueId;
            string signal = client.StaticReadKey(binding.MemberId, session);
            client.InvalidateSchemaResolutionCaches();
            var reads = new HashSet<string>();
            using (client.CaptureValueReads(reads))
                Assert.AreEqual(before, binding.ValueId);
            Assert.IsTrue(reads.Contains(signal));
            client.ExcludeStaticHashInputs(reads);
            Assert.IsFalse(reads.Contains(signal));
        }

        [Test]
        public void OptionalSessionList_MaterializesOnlyOnFirstMutation()
        {
            NeoClient client = BuildClient();
            NeoStaticBinding binding = NeoGeneratedTypesSupport.StaticBinding(
                client,
                "static-names",
                NeoValueOwnership.Session);

            NeoMemberListWritable empty =
                binding.GetNodeOrEmpty<NeoMemberListWritable>();
            Assert.AreEqual(0, empty.Count);
            Assert.IsNull(binding.ValueId, "an empty read must not create a zombie row");

            NeoMemberListWritable writable =
                binding.GetOrCreateWritableNode<NeoMemberListWritable>(
                    Array.Empty<string>());
            writable.AddSerialized(NeoGeneratedTypesSupport.Value("Ada"));

            Assert.IsNotNull(binding.ValueId);
            Assert.AreEqual(1, writable.Count);
            Assert.AreEqual(
                "Ada",
                ((NeoMemberString)writable[0]).value?.value);
        }

        [Test]
        public void ReadOnlySessionList_AddsButKeepsItsSlot()
        {
            NeoClient client = BuildClient(data =>
                data.members["static-names"].Mutability = NeoMemberMutabilityKind.ReadOnly);
            NeoStaticBinding binding = NeoGeneratedTypesSupport.StaticBinding(
                client,
                "static-names",
                NeoValueOwnership.Session);

            // #2387: readonly guards the slot, not the list it holds.
            NeoMemberListWritable writable =
                binding.GetOrCreateWritableNode<NeoMemberListWritable>(
                    Array.Empty<string>());
            writable.AddSerialized(NeoGeneratedTypesSupport.Value("Ada"));

            Assert.AreEqual(1, binding.GetRequiredNode<NeoMemberListWritable>().Count);
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                binding.SetValue(null));
            StringAssert.Contains("is read-only", error.Message);
        }

        [Test]
        public void ClassSchemaProjection_ExcludesStaticMembersFromInstances()
        {
            NeoClient client = BuildClient();
            IList<NeoSchemaClass> chain = NeoSchemaClassInheritance.ResolveChain(
                "rules-class",
                id => client.TryGetClass(id, out NeoSchemaClass? schemaClass) ? schemaClass : null);

            Assert.That(
                NeoSchemaClassInheritance.MergeInstanceSchema(
                    chain,
                    id => client.TryGetMember(id, out JsonMember? member)
                        ? member
                        : null),
                Is.Empty);
            Assert.That(
                NeoSchemaClassInheritance.MergeStaticMembers(
                    chain,
                    id => client.TryGetMember(id, out JsonMember? member)
                        ? member
                        : null),
                Has.Count.EqualTo(3));
        }

        [Test]
        public void MemberStorageKey_RoundTripsCanonicalWireName()
        {
            var source = new ListMember
            {
                id = "partitioned-list",
                projectId = "static-project",
                name = "Partitioned",
                kind = MemberKind.List,
                Access = NeoMemberAccessKind.Public,
                entryMemberId = "name-entry",
                storageKey = "values:$parent",
            };

            string json = JsonConvert.SerializeObject(source);
            StringAssert.Contains("\"storageKey\":\"values:$parent\"", json);
            StringAssert.DoesNotContain("storageMap", json);
            JsonMember roundTrip = JsonConvert.DeserializeObject<JsonMember>(json)!;

            Assert.AreEqual("values:$parent", roundTrip.storageKey);
        }

        [Test]
        public void Effect_RunsAgainWhenAStaticItReadIsRebound()
        {
            // class Watcher { @effect void Watch() { this.Record(Rules.Score); } }, with a native Record.
            var thisPointer = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" };
            var nullType = new PrimitiveTypeInfo { type = MemberKind.Null, required = true };
            NeoClient client = BuildClient(data =>
            {
                data.members["watcher-record"] = new FunctionMember
                {
                    id = "watcher-record",
                    projectId = "static-project",
                    name = "Record",
                    kind = MemberKind.Function,
                    argumentTypes = new[]
                    {
                        new FunctionArgumentTypeInfo { name = "score", type = MemberKind.Int, required = false },
                    },
                    returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                    Dispatch = NeoFunctionDispatchKind.Synchronous,
                };
                data.members["watcher-watch"] = new NSFunctionMember
                {
                    id = "watcher-watch",
                    projectId = "static-project",
                    name = "Watch",
                    kind = MemberKind.NSFunction,
                    code = "this.Record(Rules.Score);",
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
                                    memberId = "watcher-record",
                                    receiver = CallReceiver.Instance(thisPointer),
                                    args = new Pointer[]
                                    {
                                        new StaticMemberPointer { type = PointerKind.StaticMember, memberId = "static-score" },
                                    },
                                },
                            },
                        },
                    },
                };
                data.classes["watcher-class"] = new NeoSchemaClass
                {
                    id = "watcher-class",
                    projectId = "static-project",
                    name = "Watcher",
                    schema = new Dictionary<string, string> { ["Watch"] = "watcher-watch" },
                };
                data.values["watcher"] = ObjectValue("watcher", "watcher-class");
            });
            var heard = new List<int?>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["watcher-record"] = (_, _, args, _) =>
                {
                    heard.Add(args[0] is null ? null : Convert.ToInt32(args[0]));
                    return null;
                },
            });
            client.LoadValuePartition("scores:rules-class");
            NeoStaticBinding binding = NeoGeneratedTypesSupport.StaticBinding(client, "static-score", NeoValueOwnership.Save);
            binding.SetValue(NeoGeneratedTypesSupport.Value(12));

            client.StartScriptRuntime();
            CollectionAssert.AreEqual(new int?[] { 12 }, heard);
            binding.Clear();
            binding.SetValue(NeoGeneratedTypesSupport.Value(7));

            CollectionAssert.AreEqual(new int?[] { 12, null, 7 }, heard, "Unbinding and binding again each run it.");
        }

        [Test]
        public void GetterExecution_CanWriteRuntimeStaticMember()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var staticCount = new StaticMemberPointer
            {
                type = PointerKind.StaticMember,
                memberId = "static-count",
            };
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.Int,
                    required = true,
                },
                instructions = new Instruction[]
                {
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        target = new WriteTarget
                        {
                            pointer = staticCount,
                            typeInfo = new PrimitiveTypeInfo
                            {
                                type = MemberKind.Int,
                                required = true,
                            },
                            writability = WritabilityKind.Runtime,
                        },
                        operatorValue = "=",
                        pointer = IntPointer(14),
                    },
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = staticCount,
                    },
                },
            };

            Assert.AreEqual(14L, NSGetterEvaluator.Evaluate(getter, ctx));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                "static-count-authored",
                out NumberMemberValue? value));
            Assert.AreEqual(14, value!.value);
        }

        [TestCase(FunctionKind.Where)]
        [TestCase(FunctionKind.First)]
        [TestCase(FunctionKind.FirstOrDefault)]
        [TestCase(FunctionKind.Select)]
        public void GetterCollectionCallback_UsesSharedWritableExecutor(
            string callbackKind)
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var staticCount = new StaticMemberPointer
            {
                type = PointerKind.StaticMember,
                memberId = "static-count",
            };
            var intType = new PrimitiveTypeInfo
            {
                type = MemberKind.Int,
                required = true,
            };
            bool select = callbackKind == FunctionKind.Select;
            var predicate = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[]
                {
                    new Variable
                    {
                        id = "entry",
                        typeInfo = intType,
                        pointer = new VariablePointer
                        {
                            type = PointerKind.Variable,
                            variableId = "entry",
                        },
                    },
                },
                typeInfo = select
                    ? intType
                    : new PrimitiveTypeInfo
                    {
                        type = MemberKind.Bool,
                        required = true,
                    },
                instructions = new Instruction[]
                {
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        target = new WriteTarget
                        {
                            pointer = staticCount,
                            typeInfo = intType,
                            writability = WritabilityKind.Runtime,
                        },
                        operatorValue = "+=",
                        pointer = new OperationPointer
                        {
                            type = PointerKind.Operation,
                            operation = new ArithmeticOperation
                            {
                                type = OperationKind.Arithmetic,
                                arithmetic = new ArithmeticOpInfo
                                {
                                    type = ArithmeticOpKind.Addition,
                                    pointers = new Pointer[]
                                    {
                                        staticCount,
                                        IntPointer(1),
                                    },
                                },
                            },
                        },
                    },
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = select ? IntPointer(2) : BoolPointer(true),
                    },
                },
            };
            Pointer collection = callbackKind == FunctionKind.FirstOrDefault
                ? new DictLiteralPointer
                {
                    type = PointerKind.DictLiteral,
                    typeInfo = new CollectionTypeInfo
                    {
                        type = MemberKind.Dictionary,
                        required = true,
                        entryTypeInfo = intType,
                    },
                    entries = new[]
                    {
                        new DictLiteralPair
                        {
                            key = StringPointer("first"),
                            value = IntPointer(1),
                        },
                        new DictLiteralPair
                        {
                            key = StringPointer("second"),
                            value = IntPointer(2),
                        },
                        new DictLiteralPair
                        {
                            key = StringPointer("third"),
                            value = IntPointer(3),
                        },
                    },
                }
                : new ListLiteralPointer
                {
                    type = PointerKind.ListLiteral,
                    typeInfo = new CollectionTypeInfo
                    {
                        type = MemberKind.List,
                        required = true,
                        entryTypeInfo = intType,
                    },
                    entries = callbackKind == FunctionKind.First
                        ? new Pointer[]
                        {
                            IntPointer(1),
                            IntPointer(2),
                            IntPointer(3),
                        }
                        : new Pointer[] { IntPointer(1) },
                };
            Function callback = callbackKind switch
            {
                FunctionKind.Where => new WhereFunction
                {
                    type = FunctionKind.Where,
                    info = new FunctionCollectionBoolInfo
                    {
                        collectionPointer = collection,
                        function = predicate,
                    },
                },
                FunctionKind.First => new FirstFunction
                {
                    type = FunctionKind.First,
                    info = new FunctionCollectionOptionalBoolInfo
                    {
                        collectionPointer = collection,
                        function = predicate,
                    },
                },
                FunctionKind.FirstOrDefault => new FirstOrDefaultFunction
                {
                    type = FunctionKind.FirstOrDefault,
                    info = new FunctionCollectionOptionalBoolInfo
                    {
                        collectionPointer = collection,
                        function = predicate,
                    },
                },
                FunctionKind.Select => new SelectFunction
                {
                    type = FunctionKind.Select,
                    info = new FunctionCollectionSelectInfo
                    {
                        collectionPointer = collection,
                        function = predicate,
                    },
                },
                _ => throw new AssertionException(
                    $"Unexpected collection callback '{callbackKind}'."),
            };
            Pointer callbackPointer = new FunctionPointer
            {
                type = PointerKind.Function,
                function = callback,
            };
            Pointer returnPointer = callbackKind is FunctionKind.Where or FunctionKind.Select
                ? new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new CountFunction
                    {
                        type = FunctionKind.Count,
                        info = new FunctionCollectionOptionalBoolInfo
                        {
                            collectionPointer = callbackPointer,
                        },
                    },
                }
                : callbackPointer;
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = intType,
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = returnPointer,
                    },
                },
            };

            Assert.AreEqual(1, NSGetterEvaluator.Evaluate(getter, ctx));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                "static-count-authored",
                out NumberMemberValue? value));
            // The predicate adds one per visit to the authored 5: every
            // callback visits exactly one entry, so a terminal that kept
            // scanning past its first match would count higher.
            Assert.AreEqual(6, value!.value);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void P55FirstOrDefaultWithoutPredicate_ReturnsTheFirstEntry(
            bool dictionary)
        {
            var optionalString = new PrimitiveTypeInfo
            {
                type = MemberKind.String,
                required = false,
            };
            Pointer collection = dictionary
                ? new DictLiteralPointer
                {
                    type = PointerKind.DictLiteral,
                    typeInfo = new CollectionTypeInfo
                    {
                        type = MemberKind.Dictionary,
                        required = true,
                        entryTypeInfo = optionalString,
                    },
                    entries = new[]
                    {
                        new DictLiteralPair
                        {
                            key = StringPointer("first"),
                            value = StringPointer("alpha"),
                        },
                        new DictLiteralPair
                        {
                            key = StringPointer("second"),
                            value = StringPointer("beta"),
                        },
                    },
                }
                : new ListLiteralPointer
                {
                    type = PointerKind.ListLiteral,
                    typeInfo = new CollectionTypeInfo
                    {
                        type = MemberKind.List,
                        required = true,
                        entryTypeInfo = optionalString,
                    },
                    entries = new Pointer[]
                    {
                        NullPointer(),
                        StringPointer("later"),
                    },
                };
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = optionalString,
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new FunctionPointer
                        {
                            type = PointerKind.Function,
                            function = new FirstOrDefaultFunction
                            {
                                type = FunctionKind.FirstOrDefault,
                                info = new FunctionCollectionOptionalBoolInfo
                                {
                                    collectionPointer = collection,
                                    function = null,
                                },
                            },
                        },
                    },
                },
            };
            var ctx = new NSGetterEvaluator.Context(BuildClient(), null, null);

            Assert.AreEqual(
                dictionary ? "alpha" : null,
                NSGetterEvaluator.Evaluate(getter, ctx));
        }

        [Test, Explicit("P55 10,000-entry performance benchmark")]
        public void P55First_BenchmarksTerminalMatchPositions()
        {
            const int size = 10_000;
            var stringType = new PrimitiveTypeInfo
            {
                type = MemberKind.String,
                required = true,
            };
            Pointer[] entries = new Pointer[size];
            for (int index = 0; index < size; index++)
                entries[index] = StringPointer($"entry-{index}");
            var collection = new ListLiteralPointer
            {
                type = PointerKind.ListLiteral,
                typeInfo = new CollectionTypeInfo
                {
                    type = MemberKind.List,
                    required = true,
                    entryTypeInfo = stringType,
                },
                entries = entries,
            };
            FunctionWithReturnType Getter(string? target)
            {
                FunctionWithReturnType? predicate = null;
                if (target is not null)
                {
                    var parameter = new Variable
                    {
                        id = "entry",
                        typeInfo = stringType,
                        pointer = new VariablePointer
                        {
                            type = PointerKind.Variable,
                            variableId = "entry",
                        },
                    };
                    predicate = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[] { parameter },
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
                                                type = OperatorKind.EqualTo,
                                                operand1 = parameter.pointer,
                                                operand2 = StringPointer(target),
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    };
                }
                return new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = stringType,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = new FunctionPointer
                            {
                                type = PointerKind.Function,
                                function = new FirstFunction
                                {
                                    type = FunctionKind.First,
                                    info = new FunctionCollectionOptionalBoolInfo
                                    {
                                        collectionPointer = collection,
                                        function = predicate,
                                    },
                                },
                            },
                        },
                    },
                };
            }
            var cases = new (string Name, string? Target)[]
            {
                ("First()", null),
                ("beginning", "entry-0"),
                ("middle", $"entry-{size / 2}"),
                ("end", $"entry-{size - 1}"),
                ("no-match", "missing"),
            };
            foreach ((string name, string? target) in cases)
            {
                FunctionWithReturnType getter = Getter(target);
                var ctx = new NSGetterEvaluator.Context(BuildClient(), null, null);
                for (int warmup = 0; warmup < 5; warmup++)
                {
                    try
                    {
                        NSGetterEvaluator.Evaluate(getter, ctx);
                    }
                    catch (NSGetterRuntimeError) when (name == "no-match") { }
                }
                var stopwatch = Stopwatch.StartNew();
                for (int iteration = 0; iteration < 25; iteration++)
                {
                    try
                    {
                        NSGetterEvaluator.Evaluate(getter, ctx);
                    }
                    catch (NSGetterRuntimeError) when (name == "no-match") { }
                }
                stopwatch.Stop();
                TestContext.WriteLine(
                    $"{name}: {stopwatch.Elapsed.TotalMilliseconds / 25:F4} ms");
            }
        }

        [Test]
        public void ClassConstructor_ReturnValueEscapesAndOptionalNullIsOmitted()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);

            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(ConstructorPointer("Ada", includeOptionalNull: true)),
                ctx);

            Assert.IsNotNull(result);
            string? valueId = NSGetterEvaluator.FindRowIdByReference(result, ctx);
            Assert.IsNotNull(valueId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                valueId!,
                out ObjectMemberValue? row));
            Assert.IsTrue(row!.value!.TryGetValue("Name", out string nameValueId));
            Assert.IsFalse(row.value.ContainsKey("Title"));
            Assert.IsTrue(row.value.TryGetValue("Level", out string levelValueId));
            Assert.IsTrue(row.value.TryGetValue("Tags", out string tagsValueId));
            Assert.IsTrue(row.value.TryGetValue("Stats", out string statsValueId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                nameValueId,
                out StringMemberValue? name));
            Assert.AreEqual("Ada", name!.value);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                levelValueId,
                out NumberMemberValue? level));
            Assert.AreEqual(3, level!.value);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                tagsValueId,
                out ArrayMemberValue? tags));
            Assert.AreEqual($"profile:{valueId}", tags!.mapKey);
            Assert.That(tags.value, Has.Length.EqualTo(1));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                tags.value![0],
                out StringMemberValue? tag));
            Assert.AreEqual("starter", tag!.value);
            Assert.AreEqual($"profile:{valueId}", tag.mapKey);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                statsValueId,
                out ObjectMemberValue? stats));
            Assert.IsTrue(stats!.value!.TryGetValue("wins", out string winsId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                winsId,
                out NumberMemberValue? wins));
            Assert.AreEqual(4, wins!.value);
        }

        [Test]
        public void GeneratedConstructorMaterializer_PreservesNullableCollectionShape()
        {
            NeoClient client = BuildClient();
            var members =
                (Dictionary<string, JsonMember>)client.members;
            var profileSchema =
                ((Dictionary<string, NeoSchemaClass>)client.classes)["profile-class"]
                    .schema!;
            var nestedStatsEntry = new DictionaryMember
            {
                id = "profile-nested-stats-entry",
                projectId = "static-project",
                name = "Nested Stats Entry",
                kind = MemberKind.Dictionary,
                Requirement = NeoMemberRequirementKind.Optional,
                entryMemberId = "profile-stat-entry",
                KeyKind = NeoDictionaryKeyKind.String,
            };
            var nestedStats = new ListMember
            {
                id = "profile-nested-stats",
                projectId = "static-project",
                name = "Nested Stats",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Optional,
                entryMemberId = nestedStatsEntry.id,
            };
            var enumEntry = new EnumMember
            {
                id = "profile-enum-entry",
                projectId = "static-project",
                name = "Choice",
                kind = MemberKind.Enum,
                Requirement = NeoMemberRequirementKind.Optional,
                enumId = "profile-enum",
                Selection = NeoMemberSelectionKind.Single,
            };
            var enumEntries = new ListMember
            {
                id = "profile-enum-entries",
                projectId = "static-project",
                name = "Choices",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Optional,
                entryMemberId = enumEntry.id,
            };
            members[nestedStatsEntry.id] = nestedStatsEntry;
            members[nestedStats.id] = nestedStats;
            members[enumEntry.id] = enumEntry;
            members[enumEntries.id] = enumEntries;
            ((Dictionary<string, NeoCompose.Runtime.Json.Enum>)client.enums)[
                "profile-enum"] = new NeoCompose.Runtime.Json.Enum
                {
                    id = "profile-enum",
                    projectId = "static-project",
                    name = "Profile Enum",
                    options = new Dictionary<string, EnumOption>
                    {
                        ["ready"] = new EnumOption { text = "Ready" },
                    },
                    optionKeyOrder = new List<string> { "ready" },
                };
            profileSchema["NestedStats"] = nestedStats.id;
            profileSchema["Choices"] = enumEntries.id;

            NeoMemberClassWritable profile =
                NeoGeneratedTypesSupport.CreateWritableClassValue(
                    client,
                    "profile-class",
                    new NeoGeneratedConstructorValue(
                        "Name",
                        "profile-name",
                        "Ada"),
                    new NeoGeneratedConstructorValue(
                        "Tags",
                        "profile-tags",
                        new string?[] { null, "ready" }),
                    new NeoGeneratedConstructorValue(
                        "Stats",
                        "profile-stats",
                        new Dictionary<string, int?>
                        {
                            ["empty"] = null,
                            ["wins"] = 7,
                        }),
                    new NeoGeneratedConstructorValue(
                        "NestedStats",
                        nestedStats.id,
                        new object?[]
                        {
                            new GenericOnlyReadOnlyDictionary<int?>(
                                new Dictionary<string, int?>
                                {
                                    ["empty"] = null,
                                    ["losses"] = 2,
                                }),
                            null,
                        }),
                    new NeoGeneratedConstructorValue(
                        "Choices",
                        enumEntries.id,
                        new object?[]
                        {
                            null,
                            NeoTestEnumOptions.FromOptionId("ready"),
                        }));

            string tagsId = profile.value!.value!["Tags"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                tagsId,
                out ArrayMemberValue? tags));
            Assert.That(tags!.value, Has.Length.EqualTo(2));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                tags.value![0],
                out StringMemberValue? emptyTag));
            Assert.IsNull(emptyTag!.value);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                tags.value[1],
                out StringMemberValue? readyTag));
            Assert.AreEqual("ready", readyTag!.value);

            string statsId = profile.value.value["Stats"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                statsId,
                out ObjectMemberValue? stats));
            CollectionAssert.AreEquivalent(
                new[] { "empty", "wins" },
                stats!.value!.Keys);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                stats.value["empty"],
                out NumberMemberValue? emptyStat));
            Assert.IsNull(emptyStat!.value);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                stats.value["wins"],
                out NumberMemberValue? wins));
            Assert.AreEqual(7, wins!.value);

            string nestedStatsId = profile.value.value["NestedStats"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                nestedStatsId,
                out ArrayMemberValue? nestedStatsRow));
            Assert.That(nestedStatsRow!.value, Has.Length.EqualTo(2));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                nestedStatsRow.value![0],
                out ObjectMemberValue? genericDictionaryRow));
            Assert.IsTrue(genericDictionaryRow!.value!.ContainsKey("empty"));
            Assert.IsTrue(genericDictionaryRow.value.ContainsKey("losses"));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                genericDictionaryRow.value["empty"],
                out NumberMemberValue? nestedEmpty));
            Assert.IsNull(nestedEmpty!.value);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                nestedStatsRow.value[1],
                out ObjectMemberValue? nullDictionaryRow));
            Assert.IsNull(nullDictionaryRow!.value);

            string choicesId = profile.value.value["Choices"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                choicesId,
                out ArrayMemberValue? choicesRow));
            Assert.That(choicesRow!.value, Has.Length.EqualTo(2));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                choicesRow.value![0],
                out ArrayMemberValue? nullEnumRow));
            Assert.IsNull(nullEnumRow!.value);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                choicesRow.value[1],
                out ArrayMemberValue? enumRow));
            CollectionAssert.AreEqual(
                new[] { "ready" },
                enumRow!.value);
        }

        [Test]
        public void GeneratedConstructorMaterializer_UnorderedListUsesContainerMembership()
        {
            NeoClient client = BuildClient();
            var members =
                (Dictionary<string, JsonMember>)client.members;
            var profileSchema =
                ((Dictionary<string, NeoSchemaClass>)client.classes)["profile-class"]
                    .schema!;
            var unorderedTags = new ListMember
            {
                id = "profile-unordered-tags",
                projectId = "static-project",
                name = "Unordered Tags",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Optional,
                entryMemberId = "profile-tag-entry",
                ListKind = NeoListKind.Unordered,
            };
            members[unorderedTags.id] = unorderedTags;
            profileSchema["UnorderedTags"] = unorderedTags.id;

            NeoMemberClassWritable profile =
                NeoGeneratedTypesSupport.CreateWritableClassValue(
                    client,
                    "profile-class",
                    new NeoGeneratedConstructorValue(
                        "Name",
                        "profile-name",
                        "Ada"),
                    new NeoGeneratedConstructorValue(
                        "Tags",
                        "profile-tags",
                        new[] { "ordered-a", "ordered-b" }),
                    new NeoGeneratedConstructorValue(
                        "UnorderedTags",
                        unorderedTags.id,
                        new string?[] { "unordered-a", null, "unordered-b" }));

            string orderedListId = profile.value!.value!["Tags"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                orderedListId,
                out ArrayMemberValue? orderedList));
            Assert.That(orderedList!.value, Has.Length.EqualTo(2));
            foreach (string orderedEntryId in orderedList.value!)
            {
                Assert.IsTrue(client.TryGetValue(
                    NeoValueOwnership.Session,
                    orderedEntryId,
                    out StringMemberValue? orderedEntry));
                Assert.IsNull(orderedEntry!.containerId);
            }

            string unorderedListId = profile.value.value["UnorderedTags"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                unorderedListId,
                out ArrayMemberValue? unorderedList));
            CollectionAssert.IsEmpty(unorderedList!.value!);
            var unorderedValues = new List<string?>();
            foreach (string unorderedEntryId in
                     client.GetUnorderedListEntryIds(unorderedListId))
            {
                Assert.IsTrue(client.TryGetValue(
                    NeoValueOwnership.Session,
                    unorderedEntryId,
                    out StringMemberValue? unorderedEntry));
                Assert.AreEqual(unorderedListId, unorderedEntry!.containerId);
                unorderedValues.Add(unorderedEntry.value);
            }
            CollectionAssert.AreEquivalent(
                new string?[] { "unordered-a", null, "unordered-b" },
                unorderedValues);
        }

        [Test]
        public void GeneratedConstructorMaterializer_UnorderedClassMemberAttachesByIdentity()
        {
            NeoClient client = BuildClient();
            var members =
                (Dictionary<string, JsonMember>)client.members;
            var profileSchema =
                ((Dictionary<string, NeoSchemaClass>)client.classes)["profile-class"]
                    .schema!;
            var childEntry = new ClassMember
            {
                id = "profile-child-entry",
                projectId = "static-project",
                name = "Child",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                DeclaredClassId = "owned-child-class",
            };
            var children = new ListMember
            {
                id = "profile-children",
                projectId = "static-project",
                name = "Children",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Optional,
                entryMemberId = childEntry.id,
                ListKind = NeoListKind.Unordered,
            };
            members[childEntry.id] = childEntry;
            members[children.id] = children;
            profileSchema["Children"] = children.id;
            NeoMemberClassWritable child = CreateOwnedChild(client, "member");
            string childId = child.value!.id;

            NeoMemberClassWritable profile =
                NeoGeneratedTypesSupport.CreateWritableClassValue(
                    client,
                    "profile-class",
                    new NeoGeneratedConstructorValue(
                        "Name",
                        "profile-name",
                        "Ada"),
                    new NeoGeneratedConstructorValue(
                        "Children",
                        children.id,
                        new[] { new TestValueReference(childId) }));

            string listId = profile.value!.value!["Children"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                listId,
                out ArrayMemberValue? list));
            CollectionAssert.IsEmpty(list!.value!);
            CollectionAssert.AreEqual(
                new[] { childId },
                client.GetUnorderedListEntryIds(listId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                childId,
                out ObjectMemberValue? attachedChild));
            Assert.AreEqual(listId, attachedChild!.containerId);
        }

        [Test]
        public void ClassConstructor_RuntimeMismatchStillEvaluatesLaterArguments()
        {
            NeoClient client = BuildClient();
            bool laterArgumentEvaluated = false;
            var effect = new FunctionMember
            {
                id = "static-constructor-effect",
                projectId = "static-project",
                name = "Constructor Effect",
                kind = MemberKind.Function,
                Requirement = NeoMemberRequirementKind.Optional,
                returnTypeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = NeoFunctionDispatchKind.Synchronous,
                Modifier = NeoMemberModifierKind.Static,
            };
            ((Dictionary<string, JsonMember>)client.members)[effect.id] =
                effect;
            client.RegisterNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    [effect.id] = (_, _, _, _) =>
                    {
                        laterArgumentEvaluated = true;
                        return "late";
                    },
                });
            var constructor = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = ProfileType(),
                        fields = new[]
                        {
                            new FunctionClassConstructorField
                            {
                                schemaKey = "Name",
                                memberId = "profile-name",
                                // Wrong at runtime, but pointer evaluation is
                                // still side-effect free and does not validate
                                // the materialized row yet.
                                valuePointer = IntPointer(42),
                            },
                            new FunctionClassConstructorField
                            {
                                schemaKey = "Title",
                                memberId = "profile-title",
                                valuePointer = new CallFunctionPointer
                                {
                                    type = PointerKind.CallFunction,
                                    memberId = effect.id,
                                    receiver = new CallReceiver
                                    {
                                        kind = CallReceiverKind.Static,
                                        memberId = effect.id,
                                    },
                                    args = Array.Empty<Pointer>(),
                                    callSiteId = "constructor-later-effect",
                                },
                            },
                        },
                    },
                },
            };
            int rowsBefore = client.sessionValues.Count;

            Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(constructor),
                    new NSGetterEvaluator.Context(client, null, null)));

            Assert.IsTrue(laterArgumentEvaluated);
            Assert.AreEqual(
                rowsBefore,
                client.sessionValues.Count,
                "Remaining Session rows: " + DescribeSessionRows(client));
        }

        [Test]
        public void ClassConstructor_ReturnedNestedCollectionEscapesWholeAllocationGroup()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new CollectionTypeInfo
                {
                    type = MemberKind.List,
                    required = true,
                    entryTypeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    },
                },
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = KeyOf(
                            ConstructorPointer("Ada", includeOptionalNull: false),
                            "Tags"),
                    },
                },
            };

            object? result = NSGetterEvaluator.Evaluate(getter, ctx);

            Assert.IsNotNull(result);
            string tagsId = NSGetterEvaluator.FindRowIdByReference(result, ctx)!;
            Assert.IsNotNull(tagsId);
            Assert.IsTrue(client.TryFindOwnedParent(
                NeoValueOwnership.Session,
                tagsId,
                out string? profileId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                tagsId,
                out ArrayMemberValue? _));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                profileId!,
                out ObjectMemberValue? _));
        }

        [Test]
        public void ClassConstructor_ReturnedNestedClassEscapesOuterAllocationGroup()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            FunctionPointer parent = OwnedParentConstructorPointer(
                OwnedChildConstructorPointer("nested"));
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = OwnedChildType(),
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = KeyOf(parent, "Child"),
                    },
                },
            };

            object? result = NSGetterEvaluator.Evaluate(getter, ctx);

            Assert.IsNotNull(result);
            string childId = NSGetterEvaluator.FindRowIdByReference(result, ctx)!;
            Assert.IsNotNull(childId);
            Assert.IsTrue(client.TryFindOwnedParent(
                NeoValueOwnership.Session,
                childId,
                out string? parentId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                childId,
                out ObjectMemberValue? _));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                parentId!,
                out ObjectMemberValue? _));
        }

        [Test]
        public void ClassConstructor_MissingRequiredFieldIsRejected()
        {
            NeoClient client = BuildClient();
            var pointer = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = ProfileType(),
                        fields = Array.Empty<FunctionClassConstructorField>(),
                    },
                },
            };

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(pointer),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("missing required field 'Name'/'profile-name'", error.Message);
        }

        [Test]
        public void ClassConstructor_DuplicateFieldIsRejectedWithoutPublishingRows()
        {
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;
            var pointer = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = ProfileType(),
                        fields = new[]
                        {
                            new FunctionClassConstructorField
                            {
                                schemaKey = "Name",
                                memberId = "profile-name",
                                valuePointer = StringPointer("Ada"),
                            },
                            new FunctionClassConstructorField
                            {
                                schemaKey = "Name",
                                memberId = "profile-name",
                                valuePointer = StringPointer("Grace"),
                            },
                        },
                    },
                },
            };

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(pointer),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("duplicate field 'Name'", error.Message);
            Assert.AreEqual(before, client.sessionValues.Count);
        }

        [Test]
        public void ClassConstructor_StaleMetadataFailsBeforeArgumentSideEffects()
        {
            NeoClient client = BuildClient();
            int calls = 0;
            client.RegisterNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    ["static-consume"] = (_, _, _, _) =>
                    {
                        calls++;
                        return "side effect";
                    },
                });
            var pointer = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = ProfileType(),
                        fields = new[]
                        {
                            new FunctionClassConstructorField
                            {
                                schemaKey = "Name",
                                memberId = "profile-name",
                                valuePointer = StringPointer("Ada"),
                            },
                            new FunctionClassConstructorField
                            {
                                schemaKey = "LegacyTitle",
                                memberId = "profile-title",
                                valuePointer = new CallFunctionPointer
                                {
                                    type = PointerKind.CallFunction,
                                    memberId = "static-consume",
                                    receiver = new CallReceiver
                                    {
                                        kind = CallReceiverKind.Static,
                                        memberId = "static-consume",
                                    },
                                    args = new Pointer[]
                                    {
                                        ConstructorPointer(
                                            "Nested",
                                            includeOptionalNull: false),
                                    },
                                    callSiteId = "stale-constructor-side-effect",
                                },
                            },
                        },
                    },
                },
            };

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(pointer),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("contains stale field", error.Message);
            Assert.AreEqual(0, calls);
        }

        [Test]
        public void ClassConstructor_ImmutableOnlyClassIsRejectedWithoutPublishingRows()
        {
            NeoClient client = BuildClient();
            ((Dictionary<string, NeoSchemaClass>)client.classes)["profile-class"]
                .allowedStorage = NeoMemberStorage.Immutable;
            int before = client.sessionValues.Count;

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(ConstructorPointer(
                        "Ada",
                        includeOptionalNull: false)),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("immutable-only class 'Profile'", error.Message);
            Assert.AreEqual(before, client.sessionValues.Count);
        }

        [Test]
        public void GeneratedConstructor_RuntimeShapeFailureIsAtomic()
        {
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;
            var wrongShape = new NumberMemberValue
            {
                id = "wrong-profile-name-shape",
                value = 17,
            };

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                NeoGeneratedTypesSupport.CreateWritableClassValue(
                    client,
                    "profile-class",
                    new Dictionary<string, string>
                    {
                        ["Name"] = wrongShape.id,
                    },
                    new MemberValue[] { wrongShape }))!;

            StringAssert.Contains("incompatible with schema member 'profile-name'", error.Message);
            Assert.AreEqual(before, client.sessionValues.Count);
            Assert.IsFalse(client.HasWritableValue(
                NeoValueOwnership.Session,
                wrongShape.id));
        }

        [Test]
        public void GeneratedConstructor_OrphanStagedRowFailureIsAtomic()
        {
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;
            var name = new StringMemberValue
            {
                id = "reachable-profile-name",
                value = "Ada",
            };
            var orphan = new StringMemberValue
            {
                id = "orphan-constructor-row",
                value = "unreachable",
            };

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                NeoGeneratedTypesSupport.CreateWritableClassValue(
                    client,
                    "profile-class",
                    new Dictionary<string, string>
                    {
                        ["Name"] = name.id,
                    },
                    new MemberValue[] { name, orphan }))!;

            StringAssert.Contains("orphan staged row 'orphan-constructor-row'", error.Message);
            Assert.AreEqual(before, client.sessionValues.Count);
            Assert.IsFalse(client.HasWritableValue(
                NeoValueOwnership.Session,
                name.id));
            Assert.IsFalse(client.HasWritableValue(
                NeoValueOwnership.Session,
                orphan.id));
        }

        [Test]
        public void ClassConstructor_NestedClassAttachesParentlessSessionIdentity()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            FunctionPointer childConstructor = OwnedChildConstructorPointer("nested");
            var parentConstructor = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = OwnedParentClass(),
                        fields = new[]
                        {
                            new FunctionClassConstructorField
                            {
                                schemaKey = "Child",
                                memberId = "owned-parent-child",
                                valuePointer = childConstructor,
                            },
                        },
                    },
                },
            };
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = OwnedParentClass(),
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = parentConstructor,
                    },
                },
            };

            object? result = NSGetterEvaluator.Evaluate(getter, ctx);
            string parentId = NSGetterEvaluator.FindRowIdByReference(result, ctx)!;
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                parentId,
                out ObjectMemberValue? parent),
                $"Returned parent '{parentId}' was collected; Session rows: {string.Join(", ", client.sessionValues.Keys)}");
            string childId = parent!.value!["Child"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                childId,
                out ObjectMemberValue? child),
                $"Nested child '{childId}' was collected; Session rows: {string.Join(", ", client.sessionValues.Keys)}");
            Assert.AreEqual("nested", ReadOwnedChildValue(client, child!));
        }

        [Test]
        public void GeneratedConstructor_ParentlessSessionAttachesIdentityButSecondParentRequiresClone()
        {
            NeoClient client = BuildClient();
            NeoMemberClassWritable child = CreateOwnedChild(client, "shared");
            string childId = child.value!.id;

            NeoMemberClassWritable firstParent = CreateOwnedParent(
                client,
                childId);
            Assert.AreEqual(childId, firstParent.value!.value!["Child"]);
            int beforeSecondParent = client.sessionValues.Count;

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                CreateOwnedParent(client, childId))!;

            Assert.That(error.Message, Is.EqualTo("A value of type 'OwnedChild' is already owned by another 'OwnedParent.Child' and cannot be attached to 'OwnedParent.Child'. Call Clone() explicitly."));
            StringAssert.Contains("Clone()", error.Message);
            Assert.AreEqual(beforeSecondParent, client.sessionValues.Count);
        }

        [Test]
        public void GeneratedConstructor_SessionStaticBindingCountsAsAnOwnedParent()
        {
            NeoClient client = BuildClient();
            NeoMemberClassWritable child = CreateOwnedChild(client, "static");
            string childId = child.value!.id;
            RegisterOwnedChildStatic(
                client,
                "static-owned-child-session",
                NeoValueOwnership.Session);
            client.SetStaticBinding(
                "static-owned-child-session",
                NeoValueOwnership.Session,
                childId);
            int before = client.sessionValues.Count;

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                CreateOwnedParent(client, childId))!;

            StringAssert.Contains(
                "already owned by 'Rules.static-owned-child-session'",
                error.Message);
            StringAssert.Contains("Clone()", error.Message);
            Assert.AreEqual(before, client.sessionValues.Count);
        }

        [Test]
        public void GeneratedConstructor_SaveStaticBindingClonesAggregateIntoSession()
        {
            NeoClient client = BuildClient();
            const string childId = "save-static-child";
            const string valueId = "save-static-child-value";
            SeedOwnedChild(
                client,
                NeoValueOwnership.Save,
                childId,
                valueId,
                "save-static");
            RegisterOwnedChildStatic(
                client,
                "static-owned-child-save",
                NeoValueOwnership.Save);
            client.SetStaticBinding(
                "static-owned-child-save",
                NeoValueOwnership.Save,
                childId);

            NeoMemberClassWritable parent = CreateOwnedParent(client, childId);

            string importedChildId = parent.value!.value!["Child"];
            Assert.AreNotEqual(childId, importedChildId);
            Assert.IsTrue(client.HasWritableValue(
                NeoValueOwnership.Session,
                importedChildId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                importedChildId,
                out ObjectMemberValue? importedChild));
            Assert.AreEqual("save-static", ReadOwnedChildValue(client, importedChild!));
            Assert.AreNotEqual(valueId, importedChild!.value!["Value"]);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                childId,
                out ObjectMemberValue? source));
            Assert.IsNotNull(source);
            Assert.IsTrue(client.TryResolveStaticBinding(
                "static-owned-child-save",
                out _,
                out NeoValueOwnership bindingOwnership,
                out string? bindingValueId));
            Assert.AreEqual(NeoValueOwnership.Save, bindingOwnership);
            Assert.AreEqual(childId, bindingValueId);
        }

        [TestCase(NeoValueOwnership.Asset)]
        [TestCase(NeoValueOwnership.Save)]
        public void GeneratedConstructor_CrossStoreAggregateClonesFreshGraphIntoSession(
            NeoValueOwnership sourceOwnership)
        {
            NeoClient client = BuildClient();
            const string childId = "cross-store-child";
            const string valueId = "cross-store-child-value";
            SeedOwnedChild(
                client,
                sourceOwnership,
                childId,
                valueId,
                sourceOwnership.ToString());

            NeoMemberClassWritable parent = CreateOwnedParent(client, childId);

            string importedChildId = parent.value!.value!["Child"];
            Assert.AreNotEqual(childId, importedChildId);
            Assert.IsTrue(client.HasWritableValue(
                NeoValueOwnership.Session,
                importedChildId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                importedChildId,
                out ObjectMemberValue? importedChild));
            Assert.AreNotEqual(valueId, importedChild!.value!["Value"]);
            Assert.AreEqual(
                sourceOwnership.ToString(),
                ReadOwnedChildValue(client, importedChild!));
            Assert.IsTrue(client.TryGetValue(
                sourceOwnership,
                childId,
                out ObjectMemberValue? sourceChild));
            Assert.IsNotNull(sourceChild);
        }

        [Test]
        public void GeneratedConstructor_SaveOwnedChildRemainsIndependentAfterParentPromotion()
        {
            NeoClient client = BuildClient();
            const string sourceChildId = "promote-source-child";
            const string sourceValueId = "promote-source-value";
            SeedOwnedChild(
                client,
                NeoValueOwnership.Save,
                sourceChildId,
                sourceValueId,
                "source");
            RegisterOwnedChildStatic(
                client,
                "static-promote-source",
                NeoValueOwnership.Save);
            client.SetStaticBinding(
                "static-promote-source",
                NeoValueOwnership.Save,
                sourceChildId);

            NeoMemberClassWritable stagedParent = CreateOwnedParent(
                client,
                sourceChildId);
            string stagedParentId = stagedParent.value!.id;
            string stagedChildId = stagedParent.value.value!["Child"];
            Assert.AreNotEqual(sourceChildId, stagedChildId);

            string savedParentId = client.ImportValueReference(
                NeoValueOwnership.Save,
                stagedParentId,
                out HashSet<string>? movedIds);

            Assert.IsNotNull(movedIds);
            Assert.AreEqual(stagedParentId, savedParentId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                savedParentId,
                out ObjectMemberValue? savedParent));
            string savedChildId = savedParent!.value!["Child"];
            Assert.AreEqual(stagedChildId, savedChildId);
            Assert.AreNotEqual(sourceChildId, savedChildId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                savedChildId,
                out ObjectMemberValue? savedChild));
            Assert.AreNotEqual(sourceValueId, savedChild!.value!["Value"]);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                sourceChildId,
                out ObjectMemberValue? sourceChild));
            Assert.AreEqual(sourceValueId, sourceChild!.value!["Value"]);
            Assert.IsTrue(client.TryFindOwnedParent(
                NeoValueOwnership.Save,
                sourceChildId,
                out string? sourceParent));
            Assert.AreEqual("static:static-promote-source", sourceParent);
            Assert.IsTrue(client.TryFindOwnedParent(
                NeoValueOwnership.Save,
                savedChildId,
                out string? destinationParent));
            Assert.AreEqual(savedParentId, destinationParent);
        }

        [Test]
        public void ImportValueReference_CollidingSessionDescendantClonesWholeGraph()
        {
            NeoClient client = BuildClient();
            const string childId = "legacy-collision-child";
            const string childValueId = "legacy-collision-value";
            const string parentId = "legacy-collision-parent";
            SeedOwnedChild(
                client,
                NeoValueOwnership.Save,
                childId,
                childValueId,
                "save-source");
            RegisterOwnedChildStatic(
                client,
                "static-legacy-collision",
                NeoValueOwnership.Save);
            client.SetStaticBinding(
                "static-legacy-collision",
                NeoValueOwnership.Save,
                childId);
            SeedOwnedChild(
                client,
                NeoValueOwnership.Session,
                childId,
                childValueId,
                "session-copy");
            client.SetWritableValue(
                NeoValueOwnership.Session,
                new ObjectMemberValue
                {
                    id = parentId,
                    classId = "owned-parent-class",
                    value = new Dictionary<string, string>
                    {
                        ["Child"] = childId,
                    },
                });

            string importedParentId = client.ImportValueReference(
                NeoValueOwnership.Save,
                parentId,
                out HashSet<string>? movedIds);

            Assert.IsNull(movedIds);
            Assert.AreNotEqual(parentId, importedParentId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                importedParentId,
                out ObjectMemberValue? importedParent));
            string importedChildId = importedParent!.value!["Child"];
            Assert.AreNotEqual(childId, importedChildId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                importedChildId,
                out ObjectMemberValue? importedChild));
            Assert.AreEqual("session-copy", ReadOwnedChildValue(
                client,
                importedChild!,
                NeoValueOwnership.Save));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                childId,
                out ObjectMemberValue? sourceChild));
            Assert.AreEqual(childValueId, sourceChild!.value!["Value"]);
        }

        [Test]
        public void ImportValueReference_ParentedSessionDescendantClonesInsteadOfMoving()
        {
            NeoClient client = BuildClient();
            NeoMemberClassWritable child = CreateOwnedChild(
                client,
                "session-child");
            string childId = child.value!.id;
            NeoMemberClassWritable parent = CreateOwnedParent(client, childId);
            string parentId = parent.value!.id;

            string importedChildId = client.ImportValueReference(
                NeoValueOwnership.Save,
                childId,
                out HashSet<string>? movedIds);

            Assert.IsNull(movedIds);
            Assert.AreNotEqual(childId, importedChildId);
            Assert.IsTrue(client.TryFindOwnedParent(
                NeoValueOwnership.Session,
                childId,
                out string? retainedParentId));
            Assert.AreEqual(parentId, retainedParentId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                childId,
                out ObjectMemberValue? retainedChild));
            Assert.AreEqual("session-child", ReadOwnedChildValue(
                client,
                retainedChild!));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                importedChildId,
                out ObjectMemberValue? importedChild));
            Assert.AreEqual("session-child", ReadOwnedChildValue(
                client,
                importedChild!,
                NeoValueOwnership.Save));
        }

        [Test]
        public void ClassConstructor_SameStableIdUsesExactSourceOwnership()
        {
            NeoClient client = BuildClient();
            const string sharedChildId = "shared-store-child";
            SeedOwnedChild(
                client,
                NeoValueOwnership.Session,
                sharedChildId,
                "shared-session-value",
                "session");
            SeedOwnedChild(
                client,
                NeoValueOwnership.Save,
                sharedChildId,
                "shared-save-value",
                "save");
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                sharedChildId,
                out ObjectMemberValue? saveChild));
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            object? exactSaveReference = NSGetterEvaluator.UnwrapRow(
                saveChild!,
                ctx,
                NeoValueOwnership.Save);
            ctx = ctx.WithThis(exactSaveReference);
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = OwnedParentClass(),
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = OwnedParentConstructorPointer(
                            new VariablePointer
                            {
                                type = PointerKind.Variable,
                                variableId = "__this__",
                            }),
                    },
                },
            };

            object? result = NSGetterEvaluator.Evaluate(getter, ctx);

            string parentId = NSGetterEvaluator.FindRowIdByReference(result, ctx)!;
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                parentId,
                out ObjectMemberValue? constructedParent));
            string importedChildId = constructedParent!.value!["Child"];
            Assert.AreNotEqual(sharedChildId, importedChildId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                importedChildId,
                out ObjectMemberValue? importedChild));
            Assert.AreEqual("save", ReadOwnedChildValue(client, importedChild!));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                sharedChildId,
                out ObjectMemberValue? sessionChild));
            Assert.AreEqual("session", ReadOwnedChildValue(client, sessionChild!));
        }

        [Test]
        public void CloneOwnedValueReference_CycleAfterPublishedSiblingRollsBackAtomically()
        {
            NeoClient client = BuildClient();
            var members =
                (Dictionary<string, JsonMember>)client.members;
            var classes = (Dictionary<string, NeoSchemaClass>)client.classes;
            var rootClass = new NeoSchemaClass
            {
                id = "atomic-root-class",
                projectId = "static-project",
                name = "AtomicRoot",
                schema = new Dictionary<string, string>
                {
                    ["Good"] = "atomic-good-child",
                    ["Loop"] = "atomic-loop-child",
                },
            };
            var goodMember = new ClassMember
            {
                id = "atomic-good-child",
                projectId = "static-project",
                name = "Good",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                DeclaredClassId = "owned-child-class",
            };
            var loopMember = new ClassMember
            {
                id = "atomic-loop-child",
                projectId = "static-project",
                name = "Loop",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                DeclaredClassId = rootClass.id,
            };
            var rootMember = new ClassMember
            {
                id = "atomic-root",
                projectId = "static-project",
                name = "Atomic Root",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                DeclaredClassId = rootClass.id,
            };
            members[goodMember.id] = goodMember;
            members[loopMember.id] = loopMember;
            members[rootMember.id] = rootMember;
            classes[rootClass.id] = rootClass;
            SeedOwnedChild(
                client,
                NeoValueOwnership.Save,
                "atomic-good-row",
                "atomic-good-value",
                "published-before-cycle");
            client.SetWritableValue(
                NeoValueOwnership.Save,
                new ObjectMemberValue
                {
                    id = "atomic-root-row",
                    classId = rootClass.id,
                    value = new Dictionary<string, string>
                    {
                        ["Good"] = "atomic-good-row",
                        ["Loop"] = "atomic-root-row",
                    },
                });
            var before = new HashSet<string>(client.sessionValues.Keys);

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                client.CloneOwnedValueReferenceForNewParent(
                    NeoValueOwnership.Session,
                    NeoValueOwnership.Save,
                    "atomic-root-row",
                    rootMember))!;

            StringAssert.Contains("cycle", error.Message);
            CollectionAssert.AreEquivalent(before, client.sessionValues.Keys);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GeneratedConstructor_RestampsImportedCloneWithoutChangingSource(bool sharedGetterResult)
        {
            NeoClient client = BuildClient();
            NeoValueOwnership ownership = sharedGetterResult ? NeoValueOwnership.Session : NeoValueOwnership.Save;
            const string childId = "bad-partition-child";
            const string valueId = "bad-partition-value";
            SeedOwnedChild(
                client,
                ownership,
                childId,
                valueId,
                "bad-partition");
            Assert.IsTrue(client.TryGetValue(
                ownership,
                valueId,
                out StringMemberValue? sourceValue));
            sourceValue!.mapKey = "unexpected-partition";
            client.SetWritableValue(ownership, sourceValue);
            if (sharedGetterResult)
                client.ValueNode(childId)!.sharedGetterResult = true;
            var parent = CreateOwnedParent(client, childId);
            string copiedChildId = parent.value!.value!["Child"];
            Assert.AreNotEqual(childId, copiedChildId);
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, copiedChildId, out ObjectMemberValue? copiedChild));
            string copiedValueId = copiedChild!.value!["Value"];
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Session, copiedValueId, out MemberValue? copiedValue));
            Assert.IsNull(copiedValue!.mapKey);
            Assert.AreEqual("unexpected-partition", sourceValue.mapKey);
        }

        [Test]
        public void GeneratedConstructor_IncompatibleRuntimeClassIsRejectedAtomically()
        {
            NeoClient client = BuildClient();
            var wrong = new ObjectMemberValue
            {
                id = "wrong-class-runtime",
                classId = "profile-class",
                value = new Dictionary<string, string>(),
            };
            ((Dictionary<string, MemberValue>)client.values)[wrong.id] = wrong;
            int before = client.sessionValues.Count;

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                CreateOwnedParent(client, wrong.id))!;

            StringAssert.Contains("incompatible runtime class 'profile-class'", error.Message);
            StringAssert.Contains("runtime class 'profile-class'", error.Message);
            Assert.AreEqual(before, client.sessionValues.Count);
        }

        [Test]
        public void ClassConstructor_ClosedNamedGenericSubstitutesAndStampsCollections()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            ClassTypeInfo resultType = ClosedStringBoxType();
            var constructor = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = resultType,
                        fields = new[]
                        {
                            new FunctionClassConstructorField
                            {
                                schemaKey = "Values",
                                memberId = "generic-values",
                                valuePointer = new ListLiteralPointer
                                {
                                    type = PointerKind.ListLiteral,
                                    typeInfo = new CollectionTypeInfo
                                    {
                                        type = MemberKind.List,
                                        required = true,
                                        entryTypeInfo = new PrimitiveTypeInfo
                                        {
                                            type = MemberKind.String,
                                            required = true,
                                        },
                                    },
                                    entries = new Pointer[]
                                    {
                                        StringPointer("one"),
                                        StringPointer("two"),
                                    },
                                },
                            },
                        },
                    },
                },
            };
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = resultType,
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = constructor,
                    },
                },
            };

            object? result = NSGetterEvaluator.Evaluate(getter, ctx);
            string rootId = NSGetterEvaluator.FindRowIdByReference(result, ctx)!;
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                rootId,
                out ObjectMemberValue? root));
            Assert.AreEqual("string-box-class", root!.classId);
            string valuesId = root.value!["Values"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                valuesId,
                out ArrayMemberValue? values));
            // P127 §12.1: the list stores no stamp; its typeSource closes
            // the base's param, which its entries read.
            Assert.IsNull(values!.genericBindings);
            Assert.IsNotNull(values.typeSource);
            Assert.IsTrue(client.TryInferMemberForValueId(valuesId, out JsonMember? valuesMember));
            Assert.AreEqual(
                TestTypeBindings.Of(MemberKind.String),
                NeoTypeSources.EntryStamp(client, values, valuesMember!)!["generic-param"]);
            Assert.That(values.value, Has.Length.EqualTo(2));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                values.value![0],
                out StringMemberValue? first));
            Assert.AreEqual("one", first!.value);
        }

        [Test]
        public void ClassConstructor_OpenGenericWithoutTypeArgumentsIsRejected()
        {
            NeoClient client = BuildClient();
            ClassTypeInfo openType = ClosedStringBoxType();
            openType.classId = "generic-box-class";
            openType.typeArguments = null;
            var constructor = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = openType,
                        fields = Array.Empty<FunctionClassConstructorField>(),
                    },
                },
            };

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = Array.Empty<Variable>(),
                        typeInfo = openType,
                        instructions = new Instruction[]
                        {
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = constructor,
                            },
                        },
                    },
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("Cannot construct open generic class 'GenericBox'", error.Message);
        }

        [Test]
        public void ClassConstructor_UnescapedLocalIsCollectedAtTerminal()
        {
            NeoClient client = BuildClient();
            int rowsBefore = client.sessionValues.Count;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Variable profile = ProfileVariable("profile-local", "Ada");
            var getter = StringFunction(
                new VariableInstruction
                {
                    type = InstructionKind.Variable,
                    variable = profile,
                },
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = StringPointer("done"),
                });

            Assert.AreEqual("done", NSGetterEvaluator.Evaluate(getter, ctx));

            Assert.AreEqual(
                rowsBefore,
                client.sessionValues.Count,
                "Remaining Session rows: " + DescribeSessionRows(client));
            Assert.AreEqual(0, ctx.rowUnwrapCache.Count);
            Assert.AreEqual(0, ctx.rowReverseIndex.Entries.Count());
        }

        [Test]
        public void ClassConstructor_AssignedToStaticParentSurvivesTerminalCleanup()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Variable profile = ProfileVariable("profile-parented", "Ada");
            var getter = StringFunction(
                new VariableInstruction
                {
                    type = InstructionKind.Variable,
                    variable = profile,
                },
                new AssignInstruction
                {
                    type = InstructionKind.Assign,
                    target = new WriteTarget
                    {
                        pointer = new StaticMemberPointer
                        {
                            type = PointerKind.StaticMember,
                            memberId = "static-profile",
                        },
                        typeInfo = ProfileType(),
                        writability = WritabilityKind.Runtime,
                    },
                    operatorValue = "=",
                    pointer = new VariablePointer
                    {
                        type = PointerKind.Variable,
                        variableId = profile.id,
                    },
                },
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = StringPointer("done"),
                });

            Assert.AreEqual("done", NSGetterEvaluator.Evaluate(getter, ctx));

            NeoStaticBinding binding = NeoGeneratedTypesSupport.StaticBinding(
                client,
                "static-profile",
                NeoValueOwnership.Session);
            Assert.IsNotNull(binding.ValueId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                binding.ValueId!,
                out ObjectMemberValue? _));
        }

        [Test]
        public void ClassConstructor_AssignedBelowExternalParentlessSessionValueSurvivesCleanup()
        {
            NeoClient client = BuildClient();
            NeoMemberClassWritable oldChild = CreateOwnedChild(client, "old");
            string oldChildId = oldChild.value!.id;
            NeoMemberClassWritable host = CreateOwnedParent(
                client,
                oldChildId);
            string hostId = host.value!.id;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            object? hostValue = NSGetterEvaluator.UnwrapRow(
                host.value,
                ctx,
                NeoValueOwnership.Session);
            var function = StringFunction(
                new AssignInstruction
                {
                    type = InstructionKind.Assign,
                    target = new WriteTarget
                    {
                        pointer = KeyOf(
                            new VariablePointer
                            {
                                type = PointerKind.Variable,
                                variableId = "__this__",
                            },
                            "Child"),
                        typeInfo = OwnedChildType(),
                        writability = WritabilityKind.Runtime,
                    },
                    operatorValue = "=",
                    pointer = OwnedChildConstructorPointer("new"),
                },
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = StringPointer("done"),
                });

            Assert.AreEqual(
                "done",
                NSGetterEvaluator.Evaluate(function, ctx.WithThis(hostValue)));

            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                hostId,
                out ObjectMemberValue? storedHost));
            string attachedChildId = storedHost!.value!["Child"];
            Assert.AreNotEqual(oldChildId, attachedChildId);
            Assert.IsTrue(client.TryFindOwnedParent(
                NeoValueOwnership.Session,
                attachedChildId,
                out string? attachedParentId));
            Assert.AreEqual(hostId, attachedParentId);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                attachedChildId,
                out ObjectMemberValue? attachedChild));
            Assert.AreEqual("new", ReadOwnedChildValue(client, attachedChild!));
        }

        [Test]
        public void ClassConstructor_PromotionRetargetsLocalAliasesToSaveRows()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Variable profile = ProfileVariable("profile-promoted", "Ada");
            var alias = new Variable
            {
                id = "profile-alias",
                typeInfo = ProfileType(),
                pointer = new VariablePointer
                {
                    type = PointerKind.Variable,
                    variableId = profile.id,
                },
            };
            var function = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = ProfileType(),
                instructions = new Instruction[]
                {
                    new VariableInstruction
                    {
                        type = InstructionKind.Variable,
                        variable = profile,
                    },
                    new VariableInstruction
                    {
                        type = InstructionKind.Variable,
                        variable = alias,
                    },
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        target = new WriteTarget
                        {
                            pointer = new StaticMemberPointer
                            {
                                type = PointerKind.StaticMember,
                                memberId = "static-profile-save",
                            },
                            typeInfo = ProfileType(),
                            writability = WritabilityKind.Save,
                        },
                        operatorValue = "=",
                        pointer = new VariablePointer
                        {
                            type = PointerKind.Variable,
                            variableId = profile.id,
                        },
                    },
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        target = new WriteTarget
                        {
                            pointer = KeyOf(
                                new VariablePointer
                                {
                                    type = PointerKind.Variable,
                                    variableId = alias.id,
                                },
                                "Name"),
                            typeInfo = new PrimitiveTypeInfo
                            {
                                type = MemberKind.String,
                                required = true,
                            },
                            writability = WritabilityKind.Runtime,
                        },
                        operatorValue = "=",
                        pointer = StringPointer("Grace"),
                    },
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new VariablePointer
                        {
                            type = PointerKind.Variable,
                            variableId = alias.id,
                        },
                    },
                },
            };

            object? result = NSGetterEvaluator.Evaluate(function, ctx);

            Assert.IsNotNull(result);
            string rootId = NSGetterEvaluator.FindRowIdByReference(result, ctx)!;
            Assert.AreEqual(
                NeoValueOwnership.Save,
                NSGetterEvaluator.FindRowOwnershipByReference(result, ctx));
            Assert.IsFalse(client.HasWritableValue(
                NeoValueOwnership.Session,
                rootId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                rootId,
                out ObjectMemberValue? savedProfile));
            string nameId = savedProfile!.value!["Name"];
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save,
                nameId,
                out StringMemberValue? savedName));
            Assert.AreEqual("Grace", savedName!.value);
            Assert.IsFalse(ctx.rowUnwrapCache.ContainsKey(
                new NSGetterEvaluator.RowKey(NeoValueOwnership.Session, rootId)));
            Assert.IsTrue(ctx.rowUnwrapCache.ContainsKey(
                new NSGetterEvaluator.RowKey(NeoValueOwnership.Save, rootId)));
        }

        [Test]
        public void ClassConstructor_ThrowPathCollectsUnescapedGraph()
        {
            NeoClient client = BuildClient();
            int rowsBefore = client.sessionValues.Count;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Variable profile = ProfileVariable("profile-before-throw", "Ada");
            var getter = StringFunction(
                new VariableInstruction
                {
                    type = InstructionKind.Variable,
                    variable = profile,
                },
                new ThrowInstruction
                {
                    type = InstructionKind.Throw,
                    pointer = StringPointer("stop"),
                });

            Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(getter, ctx));

            Assert.AreEqual(
                rowsBefore,
                client.sessionValues.Count,
                "Remaining Session rows: " + DescribeSessionRows(client));
            Assert.AreEqual(0, ctx.rowUnwrapCache.Count);
            Assert.AreEqual(0, ctx.rowReverseIndex.Entries.Count());
        }

        [Test]
        public void ClassConstructor_InvalidNSFunctionReturnIsCollectedBeforeEscape()
        {
            NeoClient client = BuildClient();
            NSFunctionMember function = StaticScriptFunction(
                "static-invalid-constructor-return",
                deferred: false,
                new PrimitiveTypeInfo
                {
                    type = MemberKind.Int,
                    required = true,
                },
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = ConstructorPointer(
                        "Ada",
                        includeOptionalNull: false),
                });
            ((Dictionary<string, JsonMember>)client.members)[function.id] =
                function;
            ((Dictionary<string, NeoSchemaClass>)client.classes)["profile-class"]
                .schema![function.id] = function.id;
            int rowsBefore = client.sessionValues.Count;

            Assert.Throws<NeoScriptException>(() =>
                new NeoMemberNSFunction(client, function, null)
                    .InvokeStatic(Array.Empty<object?>()));

            Assert.AreEqual(
                rowsBefore,
                client.sessionValues.Count,
                "Remaining Session rows: " + DescribeSessionRows(client));
        }

        [Test]
        public void ClassConstructor_InvalidDeferredNSFunctionReturnIsCollected()
        {
            NeoClient client = BuildClient();
            NeoDeferredFunction<string>? pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    ["static-wait"] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<string>.From(deferred),
                });
            Variable profile = ProfileVariable(
                "profile-invalid-deferred-return",
                "Ada");
            NSFunctionMember function = StaticScriptFunction(
                "static-invalid-deferred-constructor-return",
                deferred: true,
                new PrimitiveTypeInfo
                {
                    type = MemberKind.Int,
                    required = true,
                },
                new VariableInstruction
                {
                    type = InstructionKind.Variable,
                    variable = profile,
                },
                new FunctionCallInstruction
                {
                    type = InstructionKind.FunctionCall,
                    call = new CallFunctionPointer
                    {
                        type = PointerKind.CallFunction,
                        memberId = "static-wait",
                        receiver = new CallReceiver
                        {
                            kind = CallReceiverKind.Static,
                            memberId = "static-wait",
                        },
                        args = Array.Empty<Pointer>(),
                        callSiteId = "invalid-return-wait",
                    },
                },
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new VariablePointer
                    {
                        type = PointerKind.Variable,
                        variableId = profile.id,
                    },
                });
            ((Dictionary<string, JsonMember>)client.members)[function.id] =
                function;
            ((Dictionary<string, NeoSchemaClass>)client.classes)["profile-class"]
                .schema![function.id] = function.id;
            int rowsBefore = client.sessionValues.Count;

            Task<object?> invocation =
                new NeoMemberNSFunction(client, function, null)
                    .InvokeStaticAsync(Array.Empty<object?>());

            Assert.IsNotNull(pending);
            Assert.Greater(client.sessionValues.Count, rowsBefore);
            pending!.Complete("ready");
            Assert.ThrowsAsync<NeoScriptException>(async () =>
                await invocation);
            Assert.AreEqual(
                rowsBefore,
                client.sessionValues.Count,
                "Remaining Session rows: " + DescribeSessionRows(client));
        }

        [Test]
        public void ClassConstructor_CorruptVoidActionReturnIsCollected()
        {
            NeoClient client = BuildClient();
            int rowsBefore = client.sessionValues.Count;
            var body = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new VoidTypeInfo
                {
                    type = MemberKind.Void,
                    required = true,
                },
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = ConstructorPointer(
                            "Ada",
                            includeOptionalNull: false),
                    },
                },
            };

            Assert.Catch<NSGetterRuntimeError>(() =>
                NeoScriptExecutor.Execute(
                    client,
                    body,
                    new Dictionary<string, object?>(),
                    new NSGetterEvaluator.Context(client, null, null)));

            Assert.AreEqual(rowsBefore, client.sessionValues.Count);
        }

        [Test]
        public void ClassConstructor_DeferredFailureCollectsUnescapedGraph()
        {
            NeoClient client = BuildClient();
            NeoDeferredFunction<string>? pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    ["static-wait"] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<string>.From(deferred),
                });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Variable profile = ProfileVariable("profile-before-wait", "Ada");
            var getter = StringFunction(
                new VariableInstruction
                {
                    type = InstructionKind.Variable,
                    variable = profile,
                },
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new CallFunctionPointer
                    {
                        type = PointerKind.CallFunction,
                        memberId = "static-wait",
                        receiver = new CallReceiver
                        {
                            kind = CallReceiverKind.Static,
                            memberId = "static-wait",
                        },
                        args = Array.Empty<Pointer>(),
                        callSiteId = "constructor-wait",
                    },
                });
            var scope = new Dictionary<string, object?>
            {
                ["__this__"] = null,
                ["__root__"] = null,
                ["__context__"] = null,
            };

            NeoScriptExecutionResult execution = NeoScriptExecutor.Execute(
                client,
                getter,
                scope,
                ctx,
                NeoScriptExecutionOptions.ForDirectFunction(client));

            Assert.IsTrue(execution.IsPaused);
            Assert.IsNotNull(pending);
            string constructedId = AssertSingleConstructedRoot(ctx);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                constructedId,
                out MemberValue? _));
            Exception? observed = null;
            execution.WhenDeferredSettled(
                _ => Assert.Fail("Expected deferred failure."),
                exception => observed = exception);

            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("stop waiting"));
            pending!.Fail(new InvalidOperationException("stop waiting"));

            Assert.IsInstanceOf<NeoScriptException>(observed);
            Assert.AreEqual(NeoErrorContract.HostMessage, observed!.Message);
            Assert.IsFalse(client.TryGetValue(
                NeoValueOwnership.Session,
                constructedId,
                out MemberValue? _));
        }

        [Test]
        public void ClassConstructor_DeferredDialogueDisposalCollectsWithoutResuming()
        {
            NeoClient client = BuildClient();
            NeoDeferredFunction<string>? pending = null;
            client.RegisterDeferredNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
                {
                    ["static-wait"] = (_, _, _, _, deferred) =>
                        pending = NeoDeferredFunction<string>.From(deferred),
                });
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Variable profile = ProfileVariable("profile-before-dispose", "Ada");
            var getter = StringFunction(
                new VariableInstruction
                {
                    type = InstructionKind.Variable,
                    variable = profile,
                },
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new CallFunctionPointer
                    {
                        type = PointerKind.CallFunction,
                        memberId = "static-wait",
                        receiver = new CallReceiver
                        {
                            kind = CallReceiverKind.Static,
                            memberId = "static-wait",
                        },
                        args = Array.Empty<Pointer>(),
                        callSiteId = "constructor-dispose-wait",
                    },
                });
            var scope = new Dictionary<string, object?>
            {
                ["__this__"] = null,
                ["__root__"] = null,
                ["__context__"] = null,
            };

            NeoScriptExecutionResult execution = NeoScriptExecutor.Execute(
                client,
                getter,
                scope,
                ctx,
                NeoScriptExecutionOptions.ForDialogue(client, logger: null));

            Assert.IsTrue(execution.IsPaused);
            Assert.IsNotNull(pending);
            string constructedId = AssertSingleConstructedRoot(ctx);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                constructedId,
                out MemberValue? _));
            bool resumed = false;
            bool failed = false;
            execution.WhenDeferredSettled(
                _ => resumed = true,
                _ => failed = true);

            execution.Deferred!.DisposeFromOwner("dialogue disposed");

            Assert.IsFalse(resumed);
            Assert.IsFalse(failed);
            Assert.IsFalse(client.TryGetValue(
                NeoValueOwnership.Session,
                constructedId,
                out MemberValue? _));
        }

        [Test]
        public void ClassConstructor_ImmediateFunctionArgumentRemainsTracked()
        {
            NeoClient client = BuildClient();
            object? received = null;
            string? receivedId = null;
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            client.RegisterNativeFunctionInvokers(
                new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    ["static-consume"] = (_, _, args, _) =>
                    {
                        received = args[0];
                        receivedId = NSGetterEvaluator.FindRowIdByReference(
                            received,
                            ctx);
                        return "accepted";
                    },
                });
            var getter = StringFunction(
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new CallFunctionPointer
                    {
                        type = PointerKind.CallFunction,
                        memberId = "static-consume",
                        receiver = new CallReceiver
                        {
                            kind = CallReceiverKind.Static,
                            memberId = "static-consume",
                        },
                        args = new Pointer[]
                        {
                            ConstructorPointer("Ada", includeOptionalNull: false),
                        },
                        callSiteId = "constructor-consume",
                    },
                });

            Assert.AreEqual("accepted", NSGetterEvaluator.Evaluate(getter, ctx));
            Assert.IsNotNull(received);
            Assert.IsNotNull(receivedId);
            Assert.IsFalse(client.TryGetValue(
                NeoValueOwnership.Session,
                receivedId!,
                out ObjectMemberValue? _));
            Assert.IsNull(NSGetterEvaluator.FindRowIdByReference(received, ctx));
            Assert.IsFalse(ctx.rowUnwrapCache.ContainsKey(
                new NSGetterEvaluator.RowKey(NeoValueOwnership.Session, receivedId!)));
            foreach (NeoMember node in client.nodes.Values)
            {
                Assert.AreNotEqual(receivedId, node.overrideValueId);
                Assert.AreNotEqual(receivedId, node.value?.id);
            }
        }

        private static NeoClient BuildClient(Action<ProjectData>? configure = null)
        {
            var rootClass = new NeoSchemaClass
            {
                id = "root-class",
                projectId = "static-project",
                name = "Root",
                schema = new Dictionary<string, string>(),
            };
            var rulesClass = new NeoSchemaClass
            {
                id = "rules-class",
                projectId = "static-project",
                name = "Rules",
                schema = new Dictionary<string, string>
                {
                    ["Count"] = "static-count",
                    ["Score"] = "static-score",
                    ["Names"] = "static-names",
                },
            };
            // Deliberately put the optional member before the required one in
            // schema order. Constructor IR follows generated C# order instead:
            // required parameters first, then optional parameters defaulted to
            // null.
            var profileClass = new NeoSchemaClass
            {
                id = "profile-class",
                projectId = "static-project",
                name = "Profile",
                schema = new Dictionary<string, string>
                {
                    ["Title"] = "profile-title",
                    ["Level"] = "profile-level",
                    ["Name"] = "profile-name",
                    ["Tags"] = "profile-tags",
                    ["Stats"] = "profile-stats",
                    ["Current"] = "static-profile",
                    ["Saved"] = "static-profile-save",
                    ["Wait"] = "static-wait",
                    ["Consume"] = "static-consume",
                },
            };
            var genericBoxClass = new NeoSchemaClass
            {
                id = "generic-box-class",
                projectId = "static-project",
                name = "GenericBox",
                schema = new Dictionary<string, string>
                {
                    ["Values"] = "generic-values",
                },
                genericParams = new List<GenericParamDeclaration>
                {
                    new GenericParamDeclaration
                    {
                        id = "generic-param",
                        name = "T",
                    },
                },
            };
            var stringBoxClass = new NeoSchemaClass
            {
                id = "string-box-class",
                projectId = "static-project",
                name = "StringBox",
                schema = new Dictionary<string, string>(),
                extendsClassId = genericBoxClass.id,
                extendsGenericBindings = new Dictionary<string, TypeBinding>
                {
                    ["generic-param"] = TestTypeBindings.Of(MemberKind.String),
                },
            };
            var ownedChildClass = new NeoSchemaClass
            {
                id = "owned-child-class",
                projectId = "static-project",
                name = "OwnedChild",
                schema = new Dictionary<string, string>
                {
                    ["Value"] = "owned-child-value",
                },
            };
            var ownedParentClass = new NeoSchemaClass
            {
                id = "owned-parent-class",
                projectId = "static-project",
                name = "OwnedParent",
                schema = new Dictionary<string, string>
                {
                    ["Child"] = "owned-parent-child",
                },
            };
            var rootAssets = RootMember(
                "root-assets",
                "Assets",
                NeoMemberStorage.Immutable,
                "value-assets");
            var rootSave = RootMember(
                "root-save",
                "Save",
                NeoMemberStorage.Save,
                "value-save");
            var rootSession = RootMember(
                "root-session",
                "Session",
                NeoMemberStorage.Session,
                "value-session");
            var count = new IntMember
            {
                id = "static-count",
                projectId = "static-project",
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Session,
                valueId = "static-count-authored",
                Modifier = NeoMemberModifierKind.Static,
            };
            var score = new IntMember
            {
                id = "static-score",
                projectId = "static-project",
                name = "Score",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Save,
                storageKey = "scores:$parent",
                Modifier = NeoMemberModifierKind.Static,
            };
            var entry = new StringMember
            {
                id = "name-entry",
                projectId = "static-project",
                name = "Name",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
                Modifier = NeoMemberModifierKind.Virtual,
            };
            var names = new ListMember
            {
                id = "static-names",
                projectId = "static-project",
                name = "Names",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Session,
                entryMemberId = entry.id,
                Modifier = NeoMemberModifierKind.Static,
            };
            var profileName = new StringMember
            {
                id = "profile-name",
                projectId = "static-project",
                name = "Name",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
                Modifier = NeoMemberModifierKind.Virtual,
            };
            var profileTitle = new StringMember
            {
                id = "profile-title",
                projectId = "static-project",
                name = "Title",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Optional,
                Format = NeoStringFormatKind.Plain,
                Modifier = NeoMemberModifierKind.Virtual,
            };
            var profileLevel = new IntMember
            {
                id = "profile-level",
                projectId = "static-project",
                name = "Level",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 3 },
                Modifier = NeoMemberModifierKind.Virtual,
            };
            var profileTagEntry = new StringMember
            {
                id = "profile-tag-entry",
                projectId = "static-project",
                name = "Tag",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Optional,
                Format = NeoStringFormatKind.Plain,
                Modifier = NeoMemberModifierKind.Virtual,
            };
            var profileTags = new ListMember
            {
                id = "profile-tags",
                projectId = "static-project",
                name = "Tags",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Required,
                entryMemberId = profileTagEntry.id,
                storageKey = "profile:$parent",
                defaultValue = new ArrayMemberValueBase
                {
                    value = new[] { "profile-tag-default" },
                },
                Modifier = NeoMemberModifierKind.Virtual,
            };
            var profileStatEntry = new IntMember
            {
                id = "profile-stat-entry",
                projectId = "static-project",
                name = "Stat",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Optional,
                Modifier = NeoMemberModifierKind.Virtual,
            };
            var profileStats = new DictionaryMember
            {
                id = "profile-stats",
                projectId = "static-project",
                name = "Stats",
                kind = MemberKind.Dictionary,
                Requirement = NeoMemberRequirementKind.Required,
                entryMemberId = profileStatEntry.id,
                KeyKind = NeoDictionaryKeyKind.String,
                defaultValue = new ObjectMemberValueBase
                {
                    value = new Dictionary<string, string>
                    {
                        ["wins"] = "profile-stat-default",
                    },
                },
                Modifier = NeoMemberModifierKind.Virtual,
            };
            var staticProfile = new ClassMember
            {
                id = "static-profile",
                projectId = "static-project",
                name = "Current",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Session,
                DeclaredClassId = profileClass.id,
                Modifier = NeoMemberModifierKind.Static,
            };
            var staticSaveProfile = new ClassMember
            {
                id = "static-profile-save",
                projectId = "static-project",
                name = "Saved",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Save,
                DeclaredClassId = profileClass.id,
                Modifier = NeoMemberModifierKind.Static,
            };
            var staticWait = new FunctionMember
            {
                id = "static-wait",
                projectId = "static-project",
                name = "Wait",
                kind = MemberKind.Function,
                Requirement = NeoMemberRequirementKind.Optional,
                returnTypeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = NeoFunctionDispatchKind.Asynchronous,
                Modifier = NeoMemberModifierKind.Static,
            };
            var staticConsume = new FunctionMember
            {
                id = "static-consume",
                projectId = "static-project",
                name = "Consume",
                kind = MemberKind.Function,
                Requirement = NeoMemberRequirementKind.Optional,
                returnTypeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                argumentTypes = new[]
                {
                    new FunctionArgumentTypeInfo
                    {
                        name = "Profile",
                        type = MemberKind.Class,
                        required = true,
                        classId = profileClass.id,
                    },
                },
                Dispatch = NeoFunctionDispatchKind.Synchronous,
                Modifier = NeoMemberModifierKind.Static,
            };
            var genericEntry = new GenericMember
            {
                id = "generic-entry",
                projectId = "static-project",
                name = "Entry",
                kind = MemberKind.Generic,
                Requirement = NeoMemberRequirementKind.Required,
                genericParamId = "generic-param",
            };
            var genericValues = new ListMember
            {
                id = "generic-values",
                projectId = "static-project",
                name = "Values",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Required,
                entryMemberId = genericEntry.id,
            };
            var ownedChildValue = new StringMember
            {
                id = "owned-child-value",
                projectId = "static-project",
                name = "Value",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
            };
            var ownedParentChild = new ClassMember
            {
                id = "owned-parent-child",
                projectId = "static-project",
                name = "Child",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                DeclaredClassId = ownedChildClass.id,
            };
            var data = new ProjectData
            {
                project = new Project
                {
                    id = "static-project",
                    name = "Static Tests",
                    rootAssetsMemberId = rootAssets.id,
                    rootSaveFileMemberId = rootSave.id,
                    rootSessionMemberId = rootSession.id,
                },
                members = new Dictionary<string, JsonMember>
                {
                    [rootAssets.id] = rootAssets,
                    [rootSave.id] = rootSave,
                    [rootSession.id] = rootSession,
                    [count.id] = count,
                    [score.id] = score,
                    [entry.id] = entry,
                    [names.id] = names,
                    [profileName.id] = profileName,
                    [profileTitle.id] = profileTitle,
                    [profileLevel.id] = profileLevel,
                    [profileTagEntry.id] = profileTagEntry,
                    [profileTags.id] = profileTags,
                    [profileStatEntry.id] = profileStatEntry,
                    [profileStats.id] = profileStats,
                    [staticProfile.id] = staticProfile,
                    [staticSaveProfile.id] = staticSaveProfile,
                    [staticWait.id] = staticWait,
                    [staticConsume.id] = staticConsume,
                    [genericEntry.id] = genericEntry,
                    [genericValues.id] = genericValues,
                    [ownedChildValue.id] = ownedChildValue,
                    [ownedParentChild.id] = ownedParentChild,
                },
                values = new Dictionary<string, MemberValue>
                {
                    ["value-assets"] = ObjectValue("value-assets", rootClass.id),
                    ["value-save"] = ObjectValue("value-save", rootClass.id),
                    ["value-session"] = ObjectValue("value-session", rootClass.id),
                    ["static-count-authored"] = new NumberMemberValue
                    {
                        id = "static-count-authored",
                        value = 5,
                    },
                    ["profile-tag-default"] = new StringMemberValue
                    {
                        id = "profile-tag-default",
                        value = "starter",
                    },
                    ["profile-stat-default"] = new NumberMemberValue
                    {
                        id = "profile-stat-default",
                        value = 4,
                    },
                },
                valuePartitions = NeoTestExport.Partitions(new Dictionary<string, JToken>
                {
                    ["scores:rules-class"] = new JObject(),
                }),
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [rulesClass.id] = rulesClass,
                    [profileClass.id] = profileClass,
                    [genericBoxClass.id] = genericBoxClass,
                    [stringBoxClass.id] = stringBoxClass,
                    [ownedChildClass.id] = ownedChildClass,
                    [ownedParentClass.id] = ownedParentClass,
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot();
            configure?.Invoke(data);
            return NeoTestSaveStack.ClientFromSchema(data);
        }

        private static FunctionWithReturnType ReturnFunction(Pointer pointer)
        {
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = ProfileType(),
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

        private static FunctionWithReturnType StringFunction(
            params Instruction[] instructions)
        {
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                instructions = instructions,
            };
        }

        private static NSFunctionMember StaticScriptFunction(
            string id,
            bool deferred,
            TypeInfo returnType,
            params Instruction[] instructions)
        {
            return new NSFunctionMember
            {
                id = id,
                projectId = "static-project",
                name = id,
                kind = MemberKind.NSFunction,
                Requirement = NeoMemberRequirementKind.Optional,
                code = "compiled test function",
                returnTypeInfo = returnType,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = deferred ? NeoFunctionDispatchKind.Asynchronous : NeoFunctionDispatchKind.Synchronous,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        new Variable
                        {
                            id = "__this__",
                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                            pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" },
                        },
                        new Variable
                        {
                            id = "__root__",
                            typeInfo = new ClassTypeInfo
                            {
                                type = MemberKind.Class,
                                required = true,
                                classId = "root-class",
                            },
                            pointer = new VariablePointer
                            {
                                type = PointerKind.Variable,
                                variableId = "__root__",
                            },
                        },
                    },
                    typeInfo = returnType,
                    instructions = instructions,
                },
                Modifier = NeoMemberModifierKind.Static,
            };
        }

        private static Variable ProfileVariable(string id, string name)
        {
            return new Variable
            {
                id = id,
                typeInfo = ProfileType(),
                pointer = ConstructorPointer(name, includeOptionalNull: false),
            };
        }

        private static FunctionPointer ConstructorPointer(
            string name,
            bool includeOptionalNull)
        {
            var fields = new List<FunctionClassConstructorField>
            {
                // Required-first order matches generated public C# constructors
                // even though the schema above stores Title first.
                new FunctionClassConstructorField
                {
                    schemaKey = "Name",
                    memberId = "profile-name",
                    valuePointer = StringPointer(name),
                },
            };
            if (includeOptionalNull)
            {
                fields.Add(new FunctionClassConstructorField
                {
                    schemaKey = "Title",
                    memberId = "profile-title",
                    valuePointer = NullPointer(),
                });
                fields.Add(new FunctionClassConstructorField
                {
                    schemaKey = "Level",
                    memberId = "profile-level",
                    valuePointer = NullPointer(),
                });
            }
            return new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = ProfileType(),
                        fields = fields.ToArray(),
                    },
                },
            };
        }

        private static ClassTypeInfo ProfileType()
        {
            return new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = "profile-class",
            };
        }

        private static ClassTypeInfo OwnedChildType()
        {
            return new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = "owned-child-class",
            };
        }

        private static ClassTypeInfo OwnedParentClass()
        {
            return new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = "owned-parent-class",
            };
        }

        private static FunctionPointer OwnedChildConstructorPointer(string value)
        {
            return new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = OwnedChildType(),
                        fields = new[]
                        {
                            new FunctionClassConstructorField
                            {
                                schemaKey = "Value",
                                memberId = "owned-child-value",
                                valuePointer = StringPointer(value),
                            },
                        },
                    },
                },
            };
        }

        private static FunctionPointer OwnedParentConstructorPointer(Pointer child)
        {
            return new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = OwnedParentClass(),
                        fields = new[]
                        {
                            new FunctionClassConstructorField
                            {
                                schemaKey = "Child",
                                memberId = "owned-parent-child",
                                valuePointer = child,
                            },
                        },
                    },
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

        private static NeoMemberClassWritable CreateOwnedChild(
            NeoClient client,
            string value)
        {
            var valueRow = new StringMemberValue
            {
                id = Guid.NewGuid().ToString(),
                value = value,
            };
            return NeoGeneratedTypesSupport.CreateWritableClassValue(
                client,
                "owned-child-class",
                new Dictionary<string, string>
                {
                    ["Value"] = valueRow.id,
                },
                new MemberValue[] { valueRow });
        }

        private static NeoMemberClassWritable CreateOwnedParent(
            NeoClient client,
            string childId)
        {
            return NeoGeneratedTypesSupport.CreateWritableClassValue(
                client,
                "owned-parent-class",
                new Dictionary<string, string>
                {
                    ["Child"] = childId,
                },
                Array.Empty<MemberValue>());
        }

        private static void SeedOwnedChild(
            NeoClient client,
            NeoValueOwnership ownership,
            string childId,
            string valueId,
            string value)
        {
            var valueRow = new StringMemberValue
            {
                id = valueId,
                value = value,
            };
            var childRow = new ObjectMemberValue
            {
                id = childId,
                classId = "owned-child-class",
                value = new Dictionary<string, string>
                {
                    ["Value"] = valueId,
                },
            };
            if (ownership == NeoValueOwnership.Asset)
            {
                var values = (Dictionary<string, MemberValue>)client.values;
                values[valueId] = valueRow;
                values[childId] = childRow;
                return;
            }
            client.SetWritableValue(ownership, valueRow);
            client.SetWritableValue(ownership, childRow);
        }

        private static void RegisterOwnedChildStatic(
            NeoClient client,
            string memberId,
            NeoValueOwnership ownership)
        {
            var member = new ClassMember
            {
                id = memberId,
                projectId = "static-project",
                name = memberId,
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = ownership == NeoValueOwnership.Session
                    ? NeoMemberStorage.Session
                    : NeoMemberStorage.Save,
                DeclaredClassId = "owned-child-class",
                Modifier = NeoMemberModifierKind.Static,
            };
            ((Dictionary<string, JsonMember>)client.members)[memberId] = member;
            ((Dictionary<string, NeoSchemaClass>)client.classes)["rules-class"]
                .schema![memberId] = memberId;
        }

        private static string? ReadOwnedChildValue(
            NeoClient client,
            ObjectMemberValue child,
            NeoValueOwnership ownership = NeoValueOwnership.Session)
        {
            string valueId = child.value!["Value"];
            Assert.IsTrue(client.TryGetValue(
                ownership,
                valueId,
                out StringMemberValue? value));
            return value!.value;
        }

        private static ClassTypeInfo ClosedStringBoxType()
        {
            return new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = "string-box-class",
                typeArguments = new Dictionary<string, TypeInfo>
                {
                    ["generic-param"] = new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    },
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

        private static ValuePointer NullPointer()
        {
            return new ValuePointer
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

        private static string AssertSingleConstructedRoot(
            NSGetterEvaluator.Context ctx)
        {
            var roots = new HashSet<string>();
            foreach (NSGetterEvaluator.RowReference row in ctx.rowReverseIndex.Entries.Select(pair => pair.Value))
            {
                if (row.ownership == NeoValueOwnership.Session)
                {
                    roots.Add(row.valueId);
                }
            }
            Assert.That(roots, Has.Count.EqualTo(1));
            foreach (string root in roots)
                return root;
            throw new AssertionException("Expected one constructed Session root.");
        }

        private static ClassMember RootMember(
            string id,
            string name,
            NeoMemberStorage storage,
            string valueId)
        {
            return new ClassMember
            {
                id = id,
                projectId = "static-project",
                name = name,
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                DeclaredClassId = "root-class",
                Storage = storage,
                valueId = valueId,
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

        private static string DescribeSessionRows(NeoClient client)
        {
            var descriptions = new List<string>();
            foreach (var pair in client.sessionValues)
            {
                string payload = pair.Value switch
                {
                    StringMemberValue text => text.value ?? "<null>",
                    NumberMemberValue number =>
                        number.value?.ToString() ?? "<null>",
                    ObjectMemberValue obj => obj.value is null
                        ? "<null>"
                        : string.Join("|", obj.value.Keys),
                    ArrayMemberValue array => array.value is null
                        ? "<null>"
                        : string.Join("|", array.value),
                    _ => "",
                };
                string parent = client.TryFindOwnedParent(
                    NeoValueOwnership.Session,
                    pair.Key,
                    out string? parentId)
                        ? parentId ?? "<null>"
                        : "<none>";
                descriptions.Add(
                    $"{pair.Key}:{pair.Value.GetType().Name}:{pair.Value.classId}:{payload}:parent={parent}");
            }
            return string.Join(", ", descriptions);
        }

        private sealed class TestValueReference : INeoValueReference
        {
            internal TestValueReference(string valueId)
            {
                this.valueId = valueId;
            }

            public string? valueId
            {
                get;
            }
        }

        /// <summary>
        /// Deliberately implements only the generic read-only dictionary
        /// contract. This exercises the constructor marshaller's cached
        /// KeyValuePair fallback instead of System.Collections.IDictionary.
        /// </summary>
        private sealed class GenericOnlyReadOnlyDictionary<T>
            : IReadOnlyDictionary<string, T>
        {
            private readonly IReadOnlyDictionary<string, T> values;

            internal GenericOnlyReadOnlyDictionary(
                IReadOnlyDictionary<string, T> values)
            {
                this.values = values;
            }

            public T this[string key] => values[key];
            public IEnumerable<string> Keys => values.Keys;
            public IEnumerable<T> Values => values.Values;
            public int Count => values.Count;
            public bool ContainsKey(string key) => values.ContainsKey(key);

            public bool TryGetValue(string key, out T value) =>
                values.TryGetValue(key, out value);

            public IEnumerator<KeyValuePair<string, T>> GetEnumerator() =>
                values.GetEnumerator();

            System.Collections.IEnumerator
                System.Collections.IEnumerable.GetEnumerator() =>
                    GetEnumerator();
        }
    }
}
