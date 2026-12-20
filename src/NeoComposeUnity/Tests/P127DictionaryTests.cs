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
using NeoCompose.Runtime.NeoScript.Hashing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    public sealed class P127DictionaryTests
    {
        private NeoClient client = null!;
        private NSGetterEvaluator.Context ctx = null!;
        private NeoScriptScope scope = null!;
        private string comparerClass = null!;
        private ProjectData data = null!;
        private static TypeInfo Type(MemberKind kind) => new PrimitiveTypeInfo { type = kind, required = true };
        private static Pointer Value(object? value) => new ValuePointer { type = PointerKind.Value, primitiveResolved = true, primitive = value };
        private static Pointer Ref(string id) => new ReferencePointer { type = PointerKind.Reference, valueId = id };
        private static CollectionTypeInfo Collection(bool set) => new() { type = set ? MemberKind.Set : MemberKind.Dictionary, required = true, entryTypeInfo = Type(set ? MemberKind.String : MemberKind.Int) };
        [SetUp]
        public void SetUp()
        {
            data = NeoTestExport.Read(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/p127-equality-parity-export.json"));
            comparerClass = data.classes.Values.Single(c => c.name == "Ci").id;
            var save = (ClassMember)data.members[data.project.rootSaveFileMemberId!];
            var root = (ObjectMemberValue)data.values[save.valueId!];
            foreach (string name in new[] { "S", "T", "D", "E" })
            {
                bool set = name is "S" or "T";
                string id = "b6-dict-" + name;
                data.members[id] = set
                    ? new SetMember { id = id, name = name, kind = MemberKind.Set, entryMemberId = id + "-entry", Requirement = NeoMemberRequirementKind.Required }
                    : new DictionaryMember { id = id, name = name, kind = MemberKind.Dictionary, entryMemberId = id + "-entry", Requirement = NeoMemberRequirementKind.Required };
                data.members[id + "-entry"] = set
                    ? new StringMember { id = id + "-entry", name = name + " entry", kind = MemberKind.String, Format = NeoStringFormatKind.Plain, Requirement = NeoMemberRequirementKind.Required }
                    : new IntMember { id = id + "-entry", name = name + " entry", kind = MemberKind.Int, Requirement = NeoMemberRequirementKind.Required };
                data.classes[save.DeclaredClassId!].schema[name] = id;
                root.value![name] = id;
                data.values[id] = set ? new ArrayMemberValue { id = id, value = Array.Empty<string>() }
                    : new ObjectMemberValue { id = id, value = new() };
            }
            data.classes["b6-bag"] = new NeoSchemaClass { id = "b6-bag", name = "ComparerBag", schema = new() { ["S"] = "b6-dict-S", ["T"] = "b6-dict-T" } };
            Open(NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false));
        }
        private void Open(NeoClient value)
        {
            client = value;
            ctx = new NSGetterEvaluator.Context(client, null, null);
            scope = new NeoScriptScope();
        }
        [TearDown] public void TearDown() => client.Dispose();
        private object? Eval(Pointer pointer) => NSGetterEvaluator.EvaluatePointer(pointer, scope, ctx);
        [Test]
        public void MutatingAnEvaluatedDictionaryDoesNotEditItsMemoOrAnotherReader()
        {
            var type = Collection(false);
            type.keyTypeInfo = Type(MemberKind.String);
            var literal = new DictLiteralPointer
            {
                type = PointerKind.DictLiteral,
                typeInfo = type,
                entries = new[]
                {
                    new DictLiteralPair { key = Value("one"), value = Value(1d) },
                    new DictLiteralPair { key = Value("two"), value = Value(2d) },
                },
            };
            var original = (RuntimeDictionary)Eval(literal)!;
            var capture = client.EndGetterReadCapture(client.BeginGetterReadCapture());
            try
            {
                var memo = NSGetterEvaluator.MemoizableCollection(original, ctx, capture)!;
                Assert.IsNotNull(memo.index);
                RuntimeDictionary Read() => (RuntimeDictionary)NSGetterEvaluator.ResolveMemoizedCollection(memo, ctx)!;
                var first = Read();
                original.Clear();
                first["one"] = 10d;
                first.Remove("two");
                first.Add("three", 3d);
                var next = Read();
                Assert.AreEqual(1d, next["one"]);
                Assert.AreEqual(2d, next["two"]);
                Assert.IsFalse(next.ContainsKey("three"));
                Assert.AreEqual(10d, first["one"]);
            }
            finally
            {
                client.RecycleGetterCapture(capture);
            }
        }

        [Test]
        public void ValueKeysRetainTheirTypeWhenCopiedAndExported()
        {
            var type = Collection(false);
            type.keyTypeInfo = Type(MemberKind.Int);
            var literal = new DictLiteralPointer
            {
                type = PointerKind.DictLiteral,
                typeInfo = type,
                entries = new[]
                {
                    new DictLiteralPair { key = Value(1d), value = Value(3d) },
                    new DictLiteralPair { key = Value(-1d), value = Value(9d) },
                },
            };
            var copy = (RuntimeDictionary)Eval(new DictLiteralPointer
            {
                type = PointerKind.DictLiteral,
                typeInfo = type,
                copyFrom = literal,
                entries = Array.Empty<DictLiteralPair>(),
            })!;
            Assert.That(copy.TryGetKeyValue(-1d, out var found), Is.True);
            Assert.That(found, Is.EqualTo(9d));
            Assert.That(copy.TryAddKey(-1d, 7d), Is.False);
            Assert.That(copy.TryRemoveKey(1d, out var removed), Is.True);
            Assert.That(removed, Is.EqualTo(3d));
            Assert.That(NSGetterEvaluator.ResolveHostCollection(copy, ctx),
                Is.EqualTo(new[] { new KeyValuePair<object, object?>(-1d, 9d) }));
        }

        [Test]
        public void EnumKeyedDictionaryAcceptsEnumValuesAtEveryEntryPoint()
        {
            // An enum key dictionary stores option ids. Every entry point,
            // given the enum value itself, must find the same entry.
            var type = Collection(false);
            type.keyEnumId = "mood";
            var dictionary = (RuntimeDictionary)Eval(new DictLiteralPointer
            {
                type = PointerKind.DictLiteral,
                typeInfo = type,
                entries = new[] { new DictLiteralPair { key = Value("sad"), value = Value(4d) } },
            })!;
            static object Option(string id) => new object?[] { id };
            bool KeysContain(string id) => (bool)Eval(new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ContainsFunction
                {
                    type = FunctionKind.Contains,
                    info = new FunctionCollectionContainsInfo { collectionPointer = Value(dictionary), valuePointer = Value(Option(id)), keys = true }
                }
            })!;
            Assert.That(KeysContain("sad"), Is.True);
            Assert.That(KeysContain("calm"), Is.False);
            Assert.That(dictionary.ContainsRuntimeKey(Option("sad")), Is.True);
            Assert.That(dictionary.TryGetKeyValue(Option("sad"), out var found), Is.True);
            Assert.That(found, Is.EqualTo(4d));
            Assert.That(dictionary.TryAddKey(Option("sad"), 1d), Is.False);
            dictionary.SetKey(Option("calm"), 5d);
            Assert.That(dictionary.ContainsKey("calm"), Is.True);
            Assert.That(dictionary.Count, Is.EqualTo(2));
            Assert.That(dictionary.TryRemoveKey(Option("calm"), out var removed), Is.True);
            Assert.That(removed, Is.EqualTo(5d));

            var view = new NSGetterEvaluator.CollectionView(client, dictionary, type, false);
            Assert.That(NSGetterEvaluator.CollectionMember(view, "ContainsKey", new[] { Option("sad") }, scope, ctx), Is.True);
            Assert.That(NSGetterEvaluator.CollectionMember(view, "GetItem", new[] { Option("sad") }, scope, ctx), Is.EqualTo(4d));
            NSGetterEvaluator.CollectionMember(view, "SetItem", new[] { Option("happy"), 6d }, scope, ctx);
            Assert.That(dictionary.ContainsKey("happy"), Is.True);
            Assert.That(dictionary.Count, Is.EqualTo(2));
            var keys = new NSGetterEvaluator.CollectionView(client, dictionary, type, true, "Keys");
            Assert.That(NSGetterEvaluator.CollectionMember(keys, "Contains", new[] { Option("happy") }, scope, ctx), Is.True);
            Assert.That(NSGetterEvaluator.CollectionMember(view, "Remove", new[] { Option("happy") }, scope, ctx), Is.True);
            Assert.That(dictionary.Count, Is.EqualTo(1));
        }

        [Test]
        public void ProjectedEntriesKeepOneClosedTypeAfterDisposal()
        {
            var type = Collection(false);
            var entries = new Dictionary<string, object?> { ["first"] = 1d, ["second"] = 2d };
            var view = new NSGetterEvaluator.CollectionView(client, entries, type, true);
            var cursor = view.GetEnumerator(ctx);
            NSGetterEvaluator.RuntimePair Next()
            {
                Assert.IsTrue(cursor.MoveNext(ctx));
                return (NSGetterEvaluator.RuntimePair)cursor.Current(ctx)!;
            }
            var first = Next();
            var second = Next();
            cursor.Dispose(ctx);
            Assert.AreEqual(NSGetterEvaluator.RuntimeTypeOf(view.ElementType), first.Type);
            Assert.AreSame(first.Type, second.Type);
        }

        [Test]
        public void CollectionViewCallsHoldNoSchemaSitesPerCall()
        {
            var dictionaryType = Collection(false);
            var setType = Collection(true);
            object stored = Eval(Ref("b6-dict-D"))!;
            object storedSet = Eval(Ref("b6-dict-S"))!;
            object local = Eval(new DictLiteralPointer
            {
                type = PointerKind.DictLiteral,
                typeInfo = dictionaryType,
                entries = new[] { new DictLiteralPair { key = Value("a"), value = Value(1d) } },
            })!;
            object? Call(object source, CollectionTypeInfo type, string name, params object?[] args) =>
                NSGetterEvaluator.CollectionMember(new NSGetterEvaluator.CollectionView(client, source, type, false), name, args, scope, ctx);
            void Exercise()
            {
                foreach (object source in new[] { stored, local })
                {
                    Call(source, dictionaryType, "SetItem", "k", 2d);
                    Assert.That(Call(source, dictionaryType, "GetItem", "k"), Is.EqualTo(2d));
                    Assert.That(Call(source, dictionaryType, "ContainsKey", "k"), Is.True);
                    Assert.That(Call(source, dictionaryType, "Remove", "k"), Is.True);
                    Call(source, dictionaryType, "Add", "k", 3d);
                    Assert.That(Call(source, dictionaryType, "Remove", "k"), Is.True);
                }
                Call(storedSet, setType, "Add", "x");
                Assert.That(Call(storedSet, setType, "Contains", "x"), Is.True);
                Call(storedSet, setType, "CopyTo", new object?[1], 0d);
                Assert.That(Call(storedSet, setType, "Remove", "x"), Is.True);
            }
            Exercise();
            // A view builds its pointers per call; none of them may register
            // with the client, or the client would hold one per call.
            int sites = client.SchemaResolutionSiteCount;
            for (int i = 0; i < 3; i++)
                Exercise();
            Assert.That(client.SchemaResolutionSiteCount, Is.EqualTo(sites));
        }

        [Test]
        public void InterfaceCountOnlyIncludesVisibleDictionarySlots()
        {
            client.Dispose();
            const string id = "b6-dict-D";
            var member = (DictionaryMember)data.members[id];
            member.KeyKind = NeoDictionaryKeyKind.Value;
            member.keyMemberId = id + "-key";
            data.members[member.keyMemberId] = new IntMember
            {
                id = member.keyMemberId,
                name = "Key",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
            };
            foreach (string key in new[] { "first", "second" })
            {
                data.values[key] = new NumberMemberValue { id = key, value = 7 };
                data.values[key + "-value"] = new NumberMemberValue { id = key + "-value", value = 1 };
                ((ObjectMemberValue)data.values[id]).value![key] = key + "-value";
            }
            Open(NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false));
            var type = Collection(false);
            type.keyTypeInfo = Type(MemberKind.Int);
            var source = Eval(Ref(id))!;
            foreach (string projection in new[] { "entries", "Keys", "Values" })
            {
                var view = new NSGetterEvaluator.CollectionView(client, source, type, true, projection);
                Assert.That(NSGetterEvaluator.CollectionMember(view, "Count", Array.Empty<object?>(), scope, ctx), Is.EqualTo(1), projection);
            }
        }

        private CollectionTypeInfo OpenIntDictionary(string id)
        {
            client.Dispose();
            var member = (DictionaryMember)data.members[id];
            member.KeyKind = NeoDictionaryKeyKind.Value;
            member.keyMemberId = id + "-key";
            data.members[member.keyMemberId] = new IntMember
            {
                id = member.keyMemberId,
                name = "Key",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
            };
            Open(NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false));
            var type = Collection(false);
            type.keyTypeInfo = Type(MemberKind.Int);
            return type;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AssignedTypedDictionaryKeepsKeysAfterReplacement(bool isStatic)
        {
            const string id = "b6-dict-D";
            var save = (ClassMember)data.members[data.project.rootSaveFileMemberId!];
            Pointer destination = KeyOfRow(save.valueId!, "D");
            if (isStatic)
            {
                var member = (DictionaryMember)data.members[id];
                member.Storage = NeoMemberStorage.Save;
                member.Modifier = NeoMemberModifierKind.Static;
                member.valueId = id;
                ((ObjectMemberValue)data.values[save.valueId!]).value!.Remove("D");
                destination = new StaticMemberPointer { type = PointerKind.StaticMember, memberId = id };
            }
            var type = OpenIntDictionary(id);
            RuntimeDictionary Local() => (RuntimeDictionary)Eval(new DictLiteralPointer
            {
                type = PointerKind.DictLiteral,
                typeInfo = type,
                entries = Array.Empty<DictLiteralPair>(),
            })!;
            void Store(RuntimeDictionary value)
            {
                var assignment = Assignment("D", Value(value));
                assignment.target.pointer = destination;
                assignment.target.typeInfo = type;
                Run(assignment);
            }
            KeyOfPointer Entry(Pointer source) => new()
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf { pointer = source, key = Value(4d) },
            };
            var local = Local();
            local.AddKey(4d, 7d);
            Store(local);
            Assert.That(Eval(Entry(destination)), Is.EqualTo(7d));
            Assert.That(Eval(Entry(Value(local))), Is.EqualTo(7d));
            Run(new AssignInstruction
            {
                type = InstructionKind.Assign,
                operatorValue = "=",
                target = new WriteTarget { pointer = Entry(destination), typeInfo = Type(MemberKind.Int), writability = WritabilityKind.Save },
                pointer = Value(9d),
            });
            Assert.That(Eval(Entry(Value(local))), Is.EqualTo(9d));
            Store(Local());
            Assert.That(Eval(Entry(Value(local))), Is.EqualTo(9d));
            Assert.That(Eval(destination), Is.Empty);
        }

        [Test]
        public void ScriptWritesOwnKeyRowsAndReuseEqualKeys()
        {
            const string id = "b6-dict-D";
            var type = OpenIntDictionary(id);
            var target = new WriteTarget { pointer = Ref(id), typeInfo = type, writability = WritabilityKind.Save };
            var index = new KeyOfPointer { type = PointerKind.KeyOf, keyOf = new KeyOf { pointer = Ref(id), key = Value(12d) } };
            Run(new CollectionCallInstruction
            {
                type = InstructionKind.CollectionCall,
                mutation = "Add",
                target = target,
                args = new[] { Value(12d), Value(3d) },
            });
            Assert.That(Eval(index), Is.EqualTo(3d));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, id, out ObjectMemberValue? row));
            string slot = row!.value!.Keys.Single();
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, slot, out NumberMemberValue? key));
            Assert.That(key!.value, Is.EqualTo(12d));
            Run(new AssignInstruction
            {
                type = InstructionKind.Assign,
                operatorValue = "=",
                target = new WriteTarget { pointer = index, typeInfo = Type(MemberKind.Int), writability = WritabilityKind.Save },
                pointer = Value(9d),
            });
            Assert.That(Eval(index), Is.EqualTo(9d));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, id, out row));
            Assert.That(row!.value!.Keys.Single(), Is.EqualTo(slot));
            Run(new CollectionCallInstruction
            {
                type = InstructionKind.CollectionCall,
                mutation = "Remove",
                target = target,
                args = new[] { Value(12d) },
            });
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, id, out row));
            Assert.That(row!.value, Is.Empty);
            Assert.IsFalse(client.TryGetValue(NeoValueOwnership.Save, slot, out NumberMemberValue? _));
            Run(new CollectionCallInstruction
            {
                type = InstructionKind.CollectionCall,
                mutation = "Add",
                target = target,
                args = new[] { Value(-5d), Value(7d) },
            });
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, id, out row));
            string secondSlot = row!.value!.Keys.Single();
            Run(new CollectionCallInstruction
            {
                type = InstructionKind.CollectionCall,
                mutation = "Clear",
                target = target,
                args = Array.Empty<Pointer>(),
            });
            Assert.IsFalse(client.TryGetValue(NeoValueOwnership.Save, secondSlot, out NumberMemberValue? _));
        }

        private Pointer NewComparer() => new FunctionPointer
        {
            type = PointerKind.Function,
            function = new ClassConstructorFunction
            {
                type = FunctionKind.ClassConstructor,
                info = new FunctionClassConstructorInfo
                {
                    schemaClassInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = comparerClass },
                    fields = Array.Empty<FunctionClassConstructorField>()
                }
            }
        };
        private Pointer NewCollection(bool set, Pointer comparer) => set
            ? new FunctionPointer
            {
                type = PointerKind.Function,
                function = new CollectionQueryFunction
                {
                    type = FunctionKind.CollectionQuery,
                    info = new FunctionCollectionQueryInfo
                    {
                        op = "ToSet",
                        collectionPointer = Value(new object?[] { "q" }),
                        equality = new EqualitySite { type = Type(MemberKind.String), comparer = comparer }
                    }
                }
            }
            : new DictLiteralPointer
            {
                type = PointerKind.DictLiteral,
                typeInfo = Collection(false),
                equality = new EqualitySite { type = Type(MemberKind.String), comparer = comparer },
                entries = new[] { new DictLiteralPair { key = Value("q"), value = Value(1d) } }
            };
        private AssignInstruction Assignment(string name, Pointer collection) => new()
        {
            type = InstructionKind.Assign,
            operatorValue = "=",
            target = new WriteTarget { pointer = Ref("b6-dict-" + name), typeInfo = Collection(name is "S" or "T"), writability = WritabilityKind.Save },
            pointer = collection
        };
        private NeoScriptExecutionResult Run(params Instruction[] instructions) => NeoScriptExecutor.Execute(client, new FunctionWithReturnType
        {
            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
            parameters = Array.Empty<Variable>(),
            typeInfo = Type(MemberKind.Null),
            instructions = instructions
        }, scope, ctx);
        private void Assign(string name, Pointer collection) => Run(Assignment(name, collection));
        private bool Contains(string name, string key) => (bool)Eval(ContainsPointer(name, key))!;
        private static Pointer ContainsPointer(string name, string key) => new FunctionPointer
        {
            type = PointerKind.Function,
            function = new ContainsFunction
            {
                type = FunctionKind.Contains,
                info = new FunctionCollectionContainsInfo { collectionPointer = Ref("b6-dict-" + name), valuePointer = Value(key), keys = name is "D" or "E" ? true : null }
            }
        };

        [TestCase(false)]
        [TestCase(true)]
        public void StoredInterfaceListInsertionKeepsClosedArguments(bool text)
        {
            client.Dispose();
            data = NeoTestExport.Read(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/p127-equality-parity-export.json"));
            const string listId = "b6-interface-list";
            const string entryId = "b6-interface-entry";
            string interfaceId = NeoPrimitiveConformance.InterfaceId("IComparable`1");
            string parameter = data.interfaces[interfaceId].genericParams!.Single().id;
            var held = TestTypeBindings.FromKey(text ? "string" : "int");
            data.members[entryId] = new ClassMember
            {
                id = entryId,
                name = "Item",
                kind = MemberKind.Class,
                DeclaredInterfaceId = interfaceId,
                interfaceArguments = new() { [parameter] = held },
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members[listId] = new ListMember
            {
                id = listId,
                name = "Interfaces",
                kind = MemberKind.List,
                entryMemberId = entryId,
                ListKind = NeoListKind.Ordered,
                Requirement = NeoMemberRequirementKind.Required,
            };
            var save = (ClassMember)data.members[data.project.rootSaveFileMemberId!];
            data.classes[save.DeclaredClassId!].schema["Interfaces"] = listId;
            ((ObjectMemberValue)data.values[save.valueId!]).value!["Interfaces"] = listId;
            data.values[listId] = new ArrayMemberValue { id = listId, value = Array.Empty<string>() };
            Open(NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false));
            var entryType = new InterfaceTypeInfo
            {
                type = MemberKind.Interface,
                required = true,
                interfaceId = interfaceId,
                typeArguments = new() { [parameter] = Type(text ? MemberKind.String : MemberKind.Int) },
            };
            object input = text ? "item" : NeoBox.Of(held, 7d);
            var target = new WriteTarget
            {
                pointer = Ref(listId),
                writability = WritabilityKind.Save,
                typeInfo = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = entryType },
            };
            Run(new AssignInstruction { type = InstructionKind.Assign, operatorValue = "=", target = target, pointer = Value(new object?[] { input }) });
            Run(new CollectionCallInstruction
            {
                type = InstructionKind.CollectionCall,
                mutation = CollectionMutationKind.Add,
                target = target,
                args = new[] { Value(input) },
            });
            string saved = client.SerializeSaveData();
            client.Dispose();
            Open(NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false, loadedSaveContent: saved));
            Assert.That(client.TryGetValue(NeoValueOwnership.Save, listId, out ArrayMemberValue? list), Is.True);
            Assert.That(list!.value, Has.Length.EqualTo(2));
            Assert.That(client.TryGetValue(NeoValueOwnership.Save, list.value![0], out MemberValue? row), Is.True);
            Assert.That(row!.valueType, Is.EqualTo(held));
            object? read = NSGetterEvaluator.UnwrapRow(row, ctx, NeoValueOwnership.Save, client.members[entryId]);
            Assert.That(read is NeoBox box ? box.Payload : read, Is.EqualTo(text ? (object)"item" : 7d));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void StoredComparerRoundTripsThroughSave(bool set)
        {
            string name = set ? "S" : "D";
            Assign(name, NewCollection(set, NewComparer()));
            Assert.That(client.TryGetValue(NeoValueOwnership.Save, "b6-dict-" + name, out MemberValue? row), Is.True);
            Assert.That(row!.comparer!.kind, Is.EqualTo(NeoCollectionComparerKind.Value));
            string comparerId = row.comparer.valueId!;
            Assert.That(client.TryGetValue(NeoValueOwnership.Save, comparerId, out MemberValue? firstComparer), Is.True, "comparer row before save");
            Assert.That(firstComparer!.classId, Is.EqualTo(comparerClass));
            Assert.That(Contains(name, "Q"), Is.True);
            string save = client.SerializeSaveData();
            client.Dispose();
            Open(NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false, loadedSaveContent: save));
            Assert.That(Contains(name, "Q"), Is.True);
            Assert.That(client.TryGetValue(NeoValueOwnership.Save, comparerId, out MemberValue? restored), Is.True);
            Assert.That(restored!.classId, Is.EqualTo(comparerClass));
        }
        [TestCase(true)]
        [TestCase(false)]
        public void OwnedComparerCannotAttachToAnotherStoredCollection(bool set)
        {
            var local = new VariablePointer { type = PointerKind.Variable, variableId = "cmp" };
            var error = Assert.Catch<NSGetterRuntimeError>(() => Run(
                new VariableInstruction { type = InstructionKind.Variable, variable = new Variable { id = "cmp", typeInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = comparerClass }, pointer = NewComparer() } },
                Assignment(set ? "S" : "D", NewCollection(set, local)),
                Assignment(set ? "T" : "E", NewCollection(set, local))));
            string owner = set ? "S" : "D";
            string destination = set ? "T" : "E";
            Assert.That(error!.Message, Is.EqualTo($"A value of type 'Ci' is already owned by 'Save.{owner}.Comparer' and cannot be attached to 'Save.{destination}.Comparer'. Call Clone() explicitly."));
        }
        [TestCase(true)]
        [TestCase(false)]
        public void DefaultComparerReplacementDropsStoredMetadata(bool set)
        {
            string name = set ? "S" : "D";
            Assign(name, NewCollection(set, NewComparer()));
            object defaultComparer = Eval(new CollectionComparerPointer { type = PointerKind.CollectionComparer, op = "Comparer", collection = Value(new Dictionary<string, object?>()), elementType = Type(MemberKind.String) })!;
            Assign(name, NewCollection(set, Value(defaultComparer)));
            Assert.That(Contains(name, "Q"), Is.False);
            Assert.That(Contains(name, "q"), Is.True);
            Assert.That(client.TryGetValue(NeoValueOwnership.Save, "b6-dict-" + name, out MemberValue? row), Is.True);
            Assert.That(row!.comparer, Is.Null);
        }
        [TestCase(true)]
        [TestCase(false)]
        public void PendingMembershipUsesTheStoredComparer(bool set)
        {
            string name = set ? "S" : "D";
            var result = NeoScriptExecutor.Execute(client, new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = Type(MemberKind.Bool),
                instructions = new Instruction[]
                {
                    Assignment(name, NewCollection(set, NewComparer())),
                    new CollectionCallInstruction { type = InstructionKind.CollectionCall, mutation = "Add", target = Assignment(name, Value(null)).target,
                        args = set ? new[] { Value("a") } : new[] { Value("a"), Value(2d) } },
                    new ReturnInstruction { type = InstructionKind.Return, pointer = ContainsPointer(name, "A") },
                }
            }, scope, ctx);
            Assert.That(result.ReturnValue, Is.EqualTo(true));
        }
        [Test]
        public void ScriptDictionaryAddRejectsTheEqualEntry()
        {
            Assign("D", NewCollection(false, NewComparer()));
            string save = client.SerializeSaveData();
            var error = Assert.Catch(() => Run(
                new CollectionCallInstruction { type = InstructionKind.CollectionCall, mutation = "Add", target = Assignment("D", Value(null)).target, args = new[] { Value("Q"), Value(2d) } }));
            Assert.That(error!.Message, Does.Contain("An item with the same key has already been added. Key: Q"));
            Assert.That(client.TryGetValue(NeoValueOwnership.Save, "b6-dict-D", out ObjectMemberValue? row), Is.True);
            Assert.That(row!.value!.Keys, Is.EqualTo(new[] { "q" }));
            Assert.That(Eval(KeyOfRow(row.id, "Q")), Is.EqualTo(1d));
            Assert.That(client.SerializeSaveData(), Is.EqualTo(save));
        }
        [Test]
        public void ScriptDictionaryIndexerReplacesTheEqualEntry()
        {
            Assign("D", NewCollection(false, NewComparer()));
            Run(new AssignInstruction
            {
                type = InstructionKind.Assign,
                operatorValue = "=",
                target = new WriteTarget { pointer = KeyOfRow("b6-dict-D", "Q"), typeInfo = Type(MemberKind.Float), writability = WritabilityKind.Save },
                pointer = Value(2d)
            });
            Assert.That(client.TryGetValue(NeoValueOwnership.Save, "b6-dict-D", out ObjectMemberValue? row), Is.True);
            Assert.That(row!.value!.Keys, Is.EqualTo(new[] { "q" }));
            Assert.That(Eval(KeyOfRow(row.id, "q")), Is.EqualTo(2d));
        }
        private KeyOfPointer KeyOfRow(string rowId, string key) => new KeyOfPointer { type = PointerKind.KeyOf, keyOf = new KeyOf { pointer = Ref(rowId), key = Value(key) } };
        [TestCase("empty")]
        [TestCase("literal")]
        [TestCase("comparer")]
        [TestCase("toDictionary")]
        [TestCase("stored")]
        [TestCase("storedRow")]
        public void NativeHostReadsEvaluatorDictionaries(string shape)
        {
            var floats = new CollectionTypeInfo { type = MemberKind.Dictionary, required = true, entryTypeInfo = Type(MemberKind.Float) };
            var literal = new DictLiteralPointer { type = PointerKind.DictLiteral, typeInfo = floats };
            if (shape == "comparer")
            {
                Assign("D", NewCollection(false, NewComparer()));
                literal.equality = new EqualitySite
                {
                    type = Type(MemberKind.String),
                    comparer = new CollectionComparerPointer { type = PointerKind.CollectionComparer, op = "Comparer", collection = Ref("b6-dict-D"), elementType = Type(MemberKind.String) },
                };
            }
            var dictionary = (IDictionary<string, object?>)Eval(literal)!;
            if (shape != "empty")
            {
                dictionary.Add("a", 1d);
                dictionary.Add("b", 2d);
                dictionary.Add("c", 3d);
                dictionary.Remove("a");
                dictionary.Add("d", 4d);
            }
            Pointer argument = Value(dictionary);
            if (shape == "toDictionary")
            {
                FunctionWithReturnType Selector(TypeInfo type, Pointer result) => new()
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[] { new Variable { id = "item", typeInfo = Type(MemberKind.String) } },
                    typeInfo = type,
                    instructions = new Instruction[] { new ReturnInstruction { type = InstructionKind.Return, pointer = result } },
                };
                argument = new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new CollectionQueryFunction
                    {
                        type = FunctionKind.CollectionQuery,
                        info = new FunctionCollectionQueryInfo
                        {
                            op = "ToDictionary",
                            collectionPointer = Value(new object?[] { "b", "c", "d" }),
                            function = Selector(Type(MemberKind.String), new VariablePointer { type = PointerKind.Variable, variableId = "item" }),
                            valueFunction = Selector(Type(MemberKind.Float), Value(2d)),
                            equality = new EqualitySite { type = Type(MemberKind.String) },
                        },
                    },
                };
            }
            if (shape is "stored" or "storedRow")
            {
                data.members["b6-dict-D-entry"] = new FloatMember { id = "b6-dict-D-entry", name = "D entry", kind = MemberKind.Float, Requirement = NeoMemberRequirementKind.Required };
                client.InvalidateSchemaResolutionCaches();
                Run(new AssignInstruction
                {
                    type = InstructionKind.Assign,
                    operatorValue = "=",
                    target = new WriteTarget { pointer = Ref("b6-dict-D"), typeInfo = floats, writability = WritabilityKind.Save },
                    pointer = argument,
                });
                if (shape == "storedRow")
                    argument = Ref("b6-dict-D");
            }
            const string nativeId = "b6-host-dictionary";
            data.members[nativeId] = new FunctionMember
            {
                id = nativeId,
                name = "HostDictionary",
                kind = MemberKind.Function,
                Modifier = NeoMemberModifierKind.Static,
                argumentTypes = new[] { new FunctionArgumentTypeInfo { name = "values", type = MemberKind.Dictionary, required = true, entryTypeInfo = Type(MemberKind.Float) } },
                returnTypeInfo = Type(MemberKind.Float),
            };
            IReadOnlyDictionary<string, float>? received = null;
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [nativeId] = (_, _, args, _) =>
                {
                    // The codec used by the generated native Dictionary parameter stub.
                    received = NeoGeneratedTypesSupport.ReadScriptDictionary<float>(args[0], Convert.ToSingle);
                    return (double)received.Values.Sum();
                },
            });
            object? result = Eval(new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = nativeId,
                receiver = new CallReceiver { kind = CallReceiverKind.Static, memberId = nativeId },
                args = new[] { argument },
            });
            Assert.That(result, Is.EqualTo(shape == "empty" ? 0d : shape == "toDictionary" ? 6d : 9d));
            Assert.That(received!.Keys, Is.EqualTo(shape == "empty" ? Array.Empty<string>() : new[] { "b", "c", "d" }));
            Assert.That(dictionary.Keys, Is.EqualTo(shape == "empty" ? Array.Empty<string>() : new[] { "b", "c", "d" }), "Host conversion leaves the evaluator dictionary unchanged.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GeneratedReaderReadsReturnedLiteralAndNestedSet(bool nested)
        {
            TypeInfo entry = nested ? new CollectionTypeInfo { type = MemberKind.Set, required = true, entryTypeInfo = Type(MemberKind.Int) } : Type(MemberKind.Float);
            var dictionaryType = new CollectionTypeInfo { type = MemberKind.Dictionary, required = true, entryTypeInfo = entry };
            Pointer value = nested ? new ListLiteralPointer
            {
                type = PointerKind.ListLiteral,
                typeInfo = (CollectionTypeInfo)entry,
                entries = new[] { Value(2d), Value(3d), Value(2d) },
            } : Value(2d);
            var template = data.members.Values.OfType<NSFunctionMember>().Single(m => m.name == "DorLit");
            var function = new NSFunctionMember
            {
                id = "b6-return-dictionary",
                name = "ReturnDictionary",
                kind = MemberKind.NSFunction,
                Modifier = NeoMemberModifierKind.Static,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                returnTypeInfo = dictionaryType,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = template.action!.parameters,
                    typeInfo = dictionaryType,
                    instructions = new Instruction[] { new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new DictLiteralPointer { type = PointerKind.DictLiteral, typeInfo = dictionaryType,
                            entries = new[] { new DictLiteralPair { key = Value("items"), value = value } } },
                    } },
                },
            };
            data.members[function.id] = function;
            object? returned = new NeoMemberNSFunction(client, function, null, NeoValueOwnership.Session).InvokeStatic();
            if (nested)
            {
                var result = NeoGeneratedTypesSupport.ReadScriptDictionary(returned,
                    item => NeoGeneratedTypesSupport.ReadScriptSet<int>(item, number => Convert.ToInt32(number)));
                Assert.That(result["items"], Is.EquivalentTo(new[] { 2, 3 }));
            }
            else
                Assert.That(NeoGeneratedTypesSupport.ReadScriptDictionary<float>(returned, Convert.ToSingle)["items"], Is.EqualTo(2f));
        }

        [Test]
        public void HostArgumentMarksDetachedObjectsInsideEvaluatorDictionary()
        {
            string classId = data.classes.Values.Single(c => c.name == "Box").id;
            var detached = (NeoScriptObject)Eval(new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo { schemaClassInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = classId }, fields = Array.Empty<FunctionClassConstructorField>() }
                },
            })!;
            var dictionary = (IDictionary<string, object?>)Eval(new DictLiteralPointer { type = PointerKind.DictLiteral, typeInfo = Collection(false) })!;
            dictionary["child"] = detached;
            Assert.That(detached.hasHostReference, Is.False);
            NSGetterEvaluator.MarkHostArgument(null, dictionary, ctx);
            Assert.That(detached.hasHostReference, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TupleStorageRetainsNestedDictionaryComparer(bool stored)
        {
            object dictionaryValue;
            if (stored)
            {
                Assign("D", NewCollection(false, NewComparer()));
                dictionaryValue = Eval(Ref("b6-dict-D"))!;
            }
            else
                dictionaryValue = (RuntimeDictionary)Eval(NewCollection(false, NewComparer()))!;
            var binding = TestTypeBindings.FromKey("(Dictionary<string,int>,int)");
            var type = (TupleTypeInfo)NeoTypeBindings.ToTypeInfo(binding);
            var member = (TupleMember)NeoTypeBindingViews.PayloadView(binding, out string invalid)!;
            Assert.That(invalid, Is.Empty);
            var tuple = new RuntimeTuple(new object?[] { dictionaryValue, 7d }, type);
            var payload = (NeoValuePayload)NeoGeneratedTypesSupport.MaterializeCollectionAssignment(
                client, member, tuple, NeoValueOwnership.Save, ctx)!;
            var entries = (string[])payload.value!;
            var dictionary = payload.valueRows.Single(row => row.id == entries[0]);
            Assert.That(dictionary.comparer, Is.Not.Null, "Internal tuple storage must retain the dictionary's comparer metadata.");
            Assert.That(dictionary.comparer!.kind, Is.EqualTo(NeoCollectionComparerKind.Value));
            string entryId = ((ObjectMemberValue)dictionary).value!["q"];
            Assert.That(((NumberMemberValue)payload.valueRows.Single(row => row.id == entryId)).value, Is.EqualTo(1d));
        }

        [TestCase("literal")]
        [TestCase("capacity")]
        [TestCase("comparer")]
        [TestCase("copy")]
        public void DictionaryRemovalThenInsertionAppendsOnEveryLocalPath(string shape)
        {
            var pointer = new DictLiteralPointer { type = PointerKind.DictLiteral, typeInfo = Collection(false) };
            if (shape == "comparer")
                Assign("D", NewCollection(false, NewComparer()));
            if (shape != "literal")
                pointer.equality = new EqualitySite
                {
                    type = Type(MemberKind.String),
                    comparer = shape == "comparer" ? new CollectionComparerPointer
                    {
                        type = PointerKind.CollectionComparer,
                        op = "Comparer",
                        collection = Ref("b6-dict-D"),
                        elementType = Type(MemberKind.String),
                    } : null,
                };
            if (shape == "capacity")
                pointer.capacity = Value(8d);
            var dictionary = (IDictionary<string, object?>)Eval(pointer)!;
            dictionary.Add("a", 1d);
            dictionary.Add("b", 2d);
            dictionary.Add("c", 3d);
            Assert.That(dictionary.Remove(shape == "comparer" ? "A" : "a"), Is.True);
            dictionary["d"] = 4d;
            dictionary[shape == "comparer" ? "B" : "b"] = 20d;
            dictionary["b"] = 2d;
            if (shape == "copy")
                dictionary = (IDictionary<string, object?>)Eval(new DictLiteralPointer
                {
                    type = PointerKind.DictLiteral,
                    typeInfo = Collection(false),
                    equality = pointer.equality,
                    copyFrom = Value(dictionary),
                })!;
            Assert.That(dictionary.Keys, Is.EqualTo(new[] { "b", "c", "d" }));
            Assert.That(dictionary.Values, Is.EqualTo(new object?[] { 2d, 3d, 4d }));
            Assert.That(string.Concat(dictionary.Select(pair => pair.Key + pair.Value)), Is.EqualTo("b2c3d4"));
            dictionary.Clear();
            dictionary.Add("z", 9d);
            Assert.That(dictionary.Keys, Is.EqualTo(new[] { "z" }));
        }

        [Test]
        public void CopyConstructorPreservesReferenceEntries()
        {
            var reference = new NSSlotReference("target", null, Type(MemberKind.Int), null);
            var source = new Dictionary<string, object?> { ["first"] = reference };
            var copy = (IDictionary<string, object?>)Eval(new DictLiteralPointer { type = PointerKind.DictLiteral, typeInfo = Collection(false), copyFrom = Value(source) })!;
            Assert.That(copy["first"], Is.SameAs(reference));
        }
        [TestCase(true)]
        [TestCase(false)]
        public void ConstructorEvaluatesComparerBeforeArgumentValidation(bool capacity)
        {
            var calls = new List<string>();
            var invokers = new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>();
            Pointer Native(string id, TypeInfo type, object? value)
            {
                if (value is null)
                    type.required = false;
                client.ProjectDataForRuntime.members[id] = new FunctionMember { id = id, name = id, kind = MemberKind.Function, Modifier = NeoMemberModifierKind.Static, argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(), returnTypeInfo = type };
                invokers[id] = (_, _, _, _) => { calls.Add(id); return value; };
                client.RegisterNativeFunctionInvokers(invokers);
                return new CallDelegatePointer { type = PointerKind.CallDelegate, @delegate = Value(new NeoDelegateValue { memberId = id }), args = Array.Empty<Pointer>() };
            }
            var pointer = new DictLiteralPointer { type = PointerKind.DictLiteral, typeInfo = Collection(false), equality = new EqualitySite { type = Type(MemberKind.String), comparer = Native("comparer", Type(MemberKind.Object), null) } };
            if (capacity)
                pointer.capacity = Native("argument", Type(MemberKind.Int), -1d);
            else
                pointer.copyFrom = Native("argument", Collection(false), null);
            var error = Assert.Catch<Exception>(() => Eval(pointer));
            Assert.That(calls, Is.EqualTo(new[] { "argument", "comparer" }));
            Assert.That(error is NSGetterRuntimeError runtime ? runtime.DiagnosticMessage : error!.Message, Is.EqualTo(capacity ? "Specified argument was out of the range of valid values. (Parameter 'capacity')" : "Value cannot be null. (Parameter 'dictionary')"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConstructedFieldsOwnTheirComparers(bool share)
        {
            var local = new VariablePointer { type = PointerKind.Variable, variableId = "cmp" };
            var construct = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = "b6-bag" },
                        fields = new[]
                    {
                        new FunctionClassConstructorField { schemaKey = "S", memberId = "b6-dict-S", valuePointer = NewCollection(true, local) },
                        new FunctionClassConstructorField { schemaKey = "T", memberId = "b6-dict-T", valuePointer = NewCollection(true, share ? local : NewComparer()) },
                    }
                    }
                }
            };
            NeoScriptExecutionResult Invoke() => NeoScriptExecutor.Execute(client, new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = "b6-bag" },
                instructions = new Instruction[] {
                new VariableInstruction { type = InstructionKind.Variable, variable = new Variable { id = "cmp", typeInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = comparerClass }, pointer = NewComparer() } },
                new ReturnInstruction { type = InstructionKind.Return, pointer = construct } }
            }, scope, ctx);
            if (share)
            {
                var error = Assert.Catch<NSGetterRuntimeError>(() => Invoke());
                Assert.That(error!.Message, Does.Contain("Comparer").And.Contain("Clone()"));
            }
            else
            {
                object result = Invoke().ReturnValue!;
                var collection = new KeyOfPointer { type = PointerKind.KeyOf, keyOf = new KeyOf { pointer = Value(result), key = Value("S") } };
                Assert.That(Eval(new FunctionPointer { type = PointerKind.Function, function = new ContainsFunction { type = FunctionKind.Contains, info = new FunctionCollectionContainsInfo { collectionPointer = collection, valuePointer = Value("Q") } } }), Is.True);
            }
        }

        [TestCase("capacity")]
        [TestCase("copyFrom")]
        public void ConstructorShapesRejectEvenEmptyEntries(string field)
        {
            var json = new JObject { ["type"] = "dictLiteral", [field] = new JObject { ["type"] = "value" }, ["entries"] = new JArray() };
            Assert.Throws<JsonSerializationException>(() => json.ToObject<Pointer>());
        }
        [TestCase(true)]
        [TestCase(false)]
        public void ConstructorShapesRoundTrip(bool capacity)
        {
            var p = new DictLiteralPointer { type = PointerKind.DictLiteral, typeInfo = Collection(false) };
            var argument = new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = Type(MemberKind.Int), value = 1 } };
            if (capacity)
                p.capacity = argument;
            else
                p.copyFrom = argument;
            var json = JObject.FromObject(p, JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
            Assert.That(json.Property("entries"), Is.Null);
            Assert.DoesNotThrow(() => json.ToObject<Pointer>());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DeconstructedValuesReadStoredKeysWithoutComparisons(bool nonReflexive)
        {
            var comparer = new CountingComparer((entry, key) => !nonReflexive && object.Equals(entry, key));
            var dictionary = new RuntimeDictionary(
                new NSGetterEvaluator.BoundEquality(TestTypeBindings.Of(MemberKind.String), null, ctx),
                new NeoHashTable<object?, object?>(comparer, NeoHashTableKind.Dictionary));
            dictionary.Add("2", 1d);
            dictionary.Add("10", 2d);
            dictionary.Add("a", 3d);

            // The compiler projects the keys and emits an indexed read for the value binding.
            Pointer Read(string key) => new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf { pointer = Value(dictionary), key = Value(key), storedKey = true },
            };
            comparer.Calls = 0;
            Assert.That(dictionary.Keys.Select(key => Eval(Read(key))).ToArray(), Is.EqualTo(new[] { 1d, 2d, 3d }));
            Assert.That(comparer.Calls, Is.Zero);
        }

        [Test]
        public void ExplicitIndexStillUsesStoredDictionaryComparer()
        {
            Assign("D", NewCollection(false, NewComparer()));
            Assert.That(Eval(KeyOfRow("b6-dict-D", "Q")), Is.EqualTo(1d));
            KeyOfPointer projected = KeyOfRow("b6-dict-D", "q");
            projected.keyOf.storedKey = true;
            Assert.That(Eval(projected), Is.EqualTo(1d));
            projected.keyOf.key = Value("Q");
            Assert.Throws<NSGetterRuntimeError>(() => Eval(projected));
        }

        // Select over a dictionary with an authored comparer. Reading entries
        // calls it zero times. In the mutating shapes the callback, on key
        // "a", overwrites "c", removes "b" and adds a key back: "b" as the same
        // string object or a fresh equal one, or "B" under a case-insensitive
        // comparer. In all three cases reinsertion invalidates the cursor,
        // even when the exact key object was reused (#2851).
        [TestCase("counting")]
        [TestCase("nonReflexive")]
        [TestCase("clearNonReflexive")]
        [TestCase("sameKey")]
        [TestCase("freshKey")]
        [TestCase("caseInsensitive")]
        public void SelectReadsDictionaryEntriesWithoutTheComparer(string shape)
        {
            bool mutate = shape is "sameKey" or "freshKey" or "caseInsensitive";
            var comparer = new CountingComparer(shape switch
            {
                "nonReflexive" or "clearNonReflexive" => (_, _) => false,
                "caseInsensitive" => (entry, candidate) => string.Equals((string?)entry, (string?)candidate, StringComparison.OrdinalIgnoreCase),
                _ => (entry, candidate) => object.Equals(entry, candidate),
            });
            var dictionary = new RuntimeDictionary(
                new NSGetterEvaluator.BoundEquality(TestTypeBindings.Of(MemberKind.String), null, ctx),
                new NeoHashTable<object?, object?>(comparer, NeoHashTableKind.Dictionary));
            const string removed = "b";
            dictionary.Add("a", 1d);
            if (shape == "caseInsensitive")
            {
                dictionary.Add("temporary", -1d);
                Assert.IsTrue(dictionary.Remove("TEMPORARY"));
            }
            dictionary.Add(removed, 2d);
            dictionary.Add("c", 3d);
            const string hostId = "b6-select-host";
            data.members[hostId] = new FunctionMember
            {
                id = hostId,
                name = "SelectHost",
                kind = MemberKind.Function,
                Modifier = NeoMemberModifierKind.Static,
                argumentTypes = new[]
                {
                    new FunctionArgumentTypeInfo { name = "k", type = MemberKind.String, required = true },
                    new FunctionArgumentTypeInfo { name = "v", type = MemberKind.Float, required = true },
                },
                returnTypeInfo = Type(MemberKind.Float),
            };
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                [hostId] = (_, _, args, _) =>
                {
                    if (shape == "clearNonReflexive" && (string)args[0]! == "a")
                    {
                        comparer.Paused = true;
                        dictionary.Clear();
                        dictionary.Add(new string('b', 1), 7d);
                        comparer.Paused = false;
                    }
                    if (mutate && (string)args[0]! == "a")
                    {
                        // The callback's own lookups may use the comparer.
                        comparer.Paused = true;
                        dictionary["c"] = 30d;
                        dictionary.Remove(removed);
                        dictionary.Add(shape switch
                        {
                            "sameKey" => removed,
                            "freshKey" => new string(removed[0], 1),
                            _ => "B",
                        }, 99d);
                        comparer.Paused = false;
                    }
                    return args[1];
                },
            });
            Pointer Read(string id) => new VariablePointer { type = PointerKind.Variable, variableId = id };
            comparer.Calls = 0;
            var select = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new SelectFunction
                {
                    type = FunctionKind.Select,
                    info = new FunctionCollectionSelectInfo
                    {
                        collectionPointer = Value(dictionary),
                        function = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            parameters = new[]
                            {
                                new Variable { id = "k", typeInfo = Type(MemberKind.String) },
                                new Variable { id = "v", typeInfo = Type(MemberKind.Float) },
                            },
                            typeInfo = Type(MemberKind.Float),
                            instructions = new Instruction[]
                            {
                                new ReturnInstruction
                                {
                                    type = InstructionKind.Return,
                                    pointer = new CallFunctionPointer
                                    {
                                        type = PointerKind.CallFunction,
                                        memberId = hostId,
                                        receiver = new CallReceiver { kind = CallReceiverKind.Static, memberId = hostId },
                                        args = new[] { Read("k"), Read("v") },
                                        callSiteId = "select-host",
                                    },
                                },
                            },
                        },
                    },
                },
            };
            if (mutate || shape == "clearNonReflexive")
            {
                var error = Assert.Throws<NSGetterRuntimeError>(() => Eval(select));
                Assert.That(error!.Message, Is.EqualTo("Collection was modified; enumeration operation may not execute."));
            }
            else
            {
                Assert.That(Eval(select), Is.EqualTo(new object[] { 1d, 2d, 3d }));
            }
            Assert.That(comparer.Calls, Is.Zero, "the cursor never calls the authored comparer");
            if (mutate)
                Assert.That(dictionary.Keys, Is.EqualTo(new[] { "a", "c", shape == "caseInsensitive" ? "B" : "b" }));
        }

        // A constant hash puts every key in one bucket, so any lookup by key
        // compares against the whole chain.
        private sealed class CountingComparer : IEqualityComparer<object?>
        {
            private readonly Func<object?, object?, bool> equals;

            internal CountingComparer(Func<object?, object?, bool> equals)
            {
                this.equals = equals;
            }

            internal int Calls
            {
                get;
                set;
            }

            internal bool Paused
            {
                get;
                set;
            }

            public new bool Equals(object? entry, object? candidate)
            {
                Count();
                return equals(entry, candidate);
            }

            public int GetHashCode(object? key)
            {
                Count();
                return 0;
            }

            private void Count()
            {
                if (!Paused)
                    Calls++;
            }
        }
    }
}
