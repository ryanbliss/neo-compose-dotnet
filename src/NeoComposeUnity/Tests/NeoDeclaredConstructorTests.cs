// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Tests
{
    /// <summary>
    /// P43 §1 / §6 / §8 — NeoScript initializers and declared class
    /// constructors, exercised over a hand-built schema in the style of
    /// <see cref="NeoStaticBindingTests"/>.
    ///
    /// <para>The schema is deliberately small and every constructor body is
    /// hand-built IR, so each test names exactly one behavior: the four-step
    /// construction order, run-then-overwrite, base chaining, optional-member
    /// initializers, the construction depth cap, and the
    /// metadata-before-arguments ordering invariant.</para>
    /// </summary>
    public class NeoDeclaredConstructorTests
    {
        private const string ProjectId = "ctor-project";

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void Constructor_BindsStoredSelectorInsideDefaultTrackList(bool initializedTrack, bool replay)
        {
            var data = BuildProjectData();
            data.members["select-self"] = new NSFunctionMember
            {
                id = "select-self",
                projectId = ProjectId,
                name = "SelectSelf",
                kind = MemberKind.NSFunction,
                code = "return this;",
                returnTypeInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = "selector-host" },
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    typeInfo = ClassType("selector-host"),
                    parameters = new[]
                    {
                        new Variable { id = "__this__", typeInfo = ClassType("selector-host") },
                        new Variable { id = "__root__", typeInfo = ClassType("root-class") },
                    },
                    instructions = new Instruction[] { new ReturnInstruction { type = InstructionKind.Return, pointer = ThisPointer() } },
                },
            };
            data.members["selector"] = new DelegateMember
            {
                id = "selector",
                projectId = ProjectId,
                name = "Selector",
                kind = MemberKind.NSDelegate,
                returnTypeInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = "selector-host" },
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
            };
            data.classes["selector-track"] = new NeoSchemaClass
            {
                id = "selector-track",
                projectId = ProjectId,
                name = "Track",
                schema = new Dictionary<string, string> { ["Selector"] = "selector" },
            };
            data.members["selector-track-entry"] = new ClassMember
            {
                id = "selector-track-entry",
                projectId = ProjectId,
                name = "Track",
                kind = MemberKind.Class,
                DeclaredClassId = "selector-track",
            };
            data.members["selector-tracks"] = new ListMember
            {
                id = "selector-tracks",
                projectId = ProjectId,
                name = "Tracks",
                kind = MemberKind.List,
                entryMemberId = "selector-track-entry",
                defaultValue = new ArrayMemberValueBase { value = new[] { "stored-selector-track" } },
            };
            data.classes["selector-host"] = new NeoSchemaClass
            {
                id = "selector-host",
                projectId = ProjectId,
                name = "Host",
                schema = new Dictionary<string, string> { ["Tracks"] = "selector-tracks", ["SelectSelf"] = "select-self" },
            };
            data.values["stored-selector-track"] = ObjectValue("stored-selector-track", "selector-track");
            ((ObjectMemberValue)data.values["stored-selector-track"]).value!["Selector"] = "stored-selector";
            data.values["stored-selector"] = new DelegateMemberValue
            {
                id = "stored-selector",
                value = new NeoDelegateValue { memberId = "select-self", valueId = null },
            };
            if (initializedTrack)
            {
                ((DelegateMember)data.members["selector"]).defaultValue = new DelegateMemberValueBase
                {
                    value = new NeoDelegateValue { memberId = "select-self", valueId = null },
                };
                data.values["stored-selector-track"] = new ObjectMemberValue
                {
                    id = "stored-selector-track",
                    init = new InitializerBody
                    {
                        code = "new Track()",
                        compiled = InitializerGetter(ClassType("selector-track"),
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = DeclaredConstructorPointer(
                                ClassType("selector-track"), null, Array.Empty<DeclaredConstructorArgument>(), Array.Empty<FunctionClassConstructorField>())
                            }),
                    },
                };
            }
            if (replay)
            {
                for (int i = 0; i < 2; i++)
                {
                    string key = "Host" + i;
                    data.members[key] = new ClassMember
                    {
                        id = key,
                        projectId = ProjectId,
                        name = key,
                        kind = MemberKind.Class,
                        DeclaredClassId = "selector-host",
                    };
                    data.classes["root-class"].schema[key] = key;
                    var host = ObjectValue("host-" + i, "selector-host");
                    host.instanceConstructorId = null;
                    host.constructorArgs = new Dictionary<string, JToken?>();
                    data.values[host.id] = host;
                    ((ObjectMemberValue)data.values["value-save"]).value![key] = host.id;
                }
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            for (int i = 0; i < 2; i++)
            {
                using var instance = replay ? client.save.Get<NeoMemberClassWritable>("Host" + i)
                    : NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                        client, "selector-host", null, Array.Empty<NeoDeclaredConstructorArgument>());
                var track = (NeoMemberClass)instance.Get<NeoMemberList>("Tracks")[0];
                DelegateMemberValue selector = track.Get<NeoMemberDelegate>("Selector").value!;
                Assert.AreEqual(instance.value.id, selector!.value!.valueId);
                var ctx = new NSGetterEvaluator.Context(client, null, null);
                object? selected = NSGetterEvaluator.InvokeDelegate(selector.value, Array.Empty<object?>(), ctx);
                Assert.AreEqual(instance.value.id, NSGetterEvaluator.FindRowIdByReference(selected, ctx));
            }
            Assert.IsNull(((DelegateMemberValue)data.values["stored-selector"]).value!.valueId);
        }

        [TestCase(MemberKind.Int, false)]
        [TestCase(MemberKind.Float, false)]
        [TestCase(MemberKind.Bool, false)]
        [TestCase(MemberKind.String, false)]
        [TestCase(MemberKind.Decimal, false)]
        [TestCase(MemberKind.Vector2, false)]
        [TestCase(MemberKind.Vector3, false)]
        [TestCase(MemberKind.Color, false)]
        [TestCase(MemberKind.Sprite, false)]
        [TestCase(MemberKind.Audio, false)]
        [TestCase(MemberKind.Int, true)]
        [TestCase(MemberKind.NSAction, false)]
        [TestCase(MemberKind.List, false)]
        [TestCase(MemberKind.Dictionary, false)]
        [TestCase(MemberKind.List, true)]
        [TestCase(MemberKind.Dictionary, true)]
        [TestCase(MemberKind.Int, false, true)]
        [TestCase(MemberKind.List, false, true)]
        [TestCase(MemberKind.Dictionary, false, true)]
        public void Constructor_ClonesExportedNullInClassListDefault(
            MemberKind kind, bool required, bool typedSource = false)
        {
            var data = BuildProjectData();
            var member = new JObject
            {
                ["id"] = "track-end",
                ["projectId"] = ProjectId,
                ["name"] = "OffsetEndIndex",
                ["kind"] = (int)kind,
                ["entryMemberId"] = "track-entry",
                ["argumentTypes"] = new JArray(),
                ["requirement"] = (int)(required ? NeoMemberRequirementKind.Required : NeoMemberRequirementKind.Optional),
            }.ToObject<JsonMember>()!;
            // A stored explicit null must not fall back to a non-null declaration default.
            if (member is IntMember number)
                number.defaultValue = new NumberMemberValueBase { value = 99 };
            data.members[member.id] = member;
            data.classes["null-track"] = new NeoSchemaClass
            {
                id = "null-track",
                projectId = ProjectId,
                name = "Track",
                schema = new Dictionary<string, string> { ["OffsetEndIndex"] = member.id },
            };
            data.members["track-entry"] = new ClassMember
            {
                id = "track-entry",
                projectId = ProjectId,
                name = "Track",
                kind = MemberKind.Class,
                DeclaredClassId = "null-track",
            };
            data.members["tracks-default"] = new ListMember
            {
                id = "tracks-default",
                projectId = ProjectId,
                name = "Tracks",
                kind = MemberKind.List,
                entryMemberId = "track-entry",
                defaultValue = new ArrayMemberValueBase { value = new[] { "stored-track" } },
            };
            data.classes["null-host"] = new NeoSchemaClass
            {
                id = "null-host",
                projectId = ProjectId,
                name = "Host",
                schema = new Dictionary<string, string> { ["Tracks"] = "tracks-default" },
            };
            data.values["stored-track"] = ObjectValue("stored-track", "null-track");
            ((ObjectMemberValue)data.values["stored-track"]).value!["OffsetEndIndex"] = "stored-null";
            // Exercise shape-based export deserialization, which produces NullMemberValue.
            var source = JObject.Parse("{'id':'stored-null','value':null}").ToObject<MemberValue>()!;
            Assert.IsInstanceOf<NullMemberValue>(source);
            if (typedSource)
                source = MemberValueFactory.Create<object?>(member, null, source.id, "", "");
            data.values[source.id] = source;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable Construct() => NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                client, "null-host", null, Array.Empty<NeoDeclaredConstructorArgument>());
            if (required)
            {
                StringAssert.Contains("null required value", Assert.Throws<InvalidOperationException>(() => Construct())!.Message);
                return;
            }
            if (kind == MemberKind.NSAction)
            {
                StringAssert.Contains("cannot supply member", Assert.Throws<InvalidOperationException>(() => Construct())!.Message);
                return;
            }

            using var result = Construct();

            Assert.IsTrue(client.TryGetValue(result.value!.value!["Tracks"], out ArrayMemberValue? tracks));
            Assert.IsTrue(client.TryGetValue(tracks!.value![0], out ObjectMemberValue? track));
            Assert.IsTrue(client.TryGetValue(track!.value!["OffsetEndIndex"], out MemberValue? cloned));
            Assert.AreNotEqual(source.id, cloned!.id);
            Assert.AreNotEqual(typeof(NullMemberValue), cloned.GetType(), "The clone must use the member's typed carrier.");
            var payload = JObject.FromObject(cloned)["value"]!;
            // Lists and dictionaries keep their null, as the web's default
            // clone does (#521, ryanbliss/neo-compose#2612).
            Assert.AreEqual(JTokenType.Null, payload.Type);
            Assert.AreSame(source, data.values[source.id], "Cloning must not replace the authored row.");
            Assert.AreEqual(JTokenType.Null, JObject.FromObject(source)["value"]!.Type);
        }

        // -------------------------------------------------------------------
        // Construction order.
        // -------------------------------------------------------------------

        [Test]
        public void ThreeLevelInitializerArgumentsFollowEveryBaseForwardingAndInvalidateWithSchema()
        {
            ProjectData data = BuildProjectData();
            var tag = (StringMember)data.members["part-tag"];
            tag.defaultValue = new StringMemberValueBase { init = new InitializerBody { code = "Prefix", compiled = BaseClauseGetter("part-class", 1, ArgumentPointer(0)) } };
            data.constructors["ctor-sub"].compiledBaseArguments![0] = BaseClauseGetter("sub-class", 1, StringPointer("base-only"));
            var leaf = new NeoSchemaClass { id = "leaf-class", projectId = ProjectId, name = "Leaf", extendsClassId = "sub-class", schema = new Dictionary<string, string>(), constructorIds = new[] { "ctor-leaf" } };
            data.classes[leaf.id] = leaf;
            ConstructorRecord ctor = ConstructorFor("ctor-leaf", leaf.id, new[] { StringArgument("Ignored"), StringArgument("Forwarded") });
            ctor.baseArguments = new[] { new ConstructorBaseArgument { name = "Suffix", code = "Forwarded" } };
            ctor.compiledBaseArguments = new[] { BaseClauseGetter(leaf.id, 2, ArgumentPointer(1)) };
            data.constructors[ctor.id] = ctor;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            string ConstructTag()
            {
                var ctx = new NSGetterEvaluator.Context(client, null, null);
                object? result = NSGetterEvaluator.Evaluate(ReturnFunction(DeclaredConstructorPointer(ClassType(leaf.id), ctor.id,
                    new[] { new DeclaredConstructorArgument { name = "Ignored", valuePointer = StringPointer("wrong") }, new DeclaredConstructorArgument { name = "Forwarded", valuePointer = StringPointer("derived-only") } }, Array.Empty<FunctionClassConstructorField>())), ctx);
                return ReadString(client, RequireConstructedRoot(client, ctx, result), "Tag");
            }
            Assert.AreEqual("base-only", ConstructTag());
            // The client schema dictionaries are normally immutable. Tooling's explicit
            // invalidation seam must discard initializer ownership together with merged schemas.
            client.classes["part-class"].schema.Remove("Tag");
            client.classes["sub-class"].schema["Tag"] = "part-tag";
            client.InvalidateSchemaResolutionCaches();
            Assert.AreEqual("derived-only", ConstructTag());
        }

        [Test]
        public void InitializerArgumentPreparationStopsBeforeABaseClauseReadsThis()
        {
            using NeoClient client = BuildClient();
            ConstructorRecord record = client.constructors["ctor-sub-reads-this"];
            var link = NeoGeneratedTypesSupport.ResolveConstructorLink(client, record, new HashSet<string>());
            var method = typeof(NeoGeneratedTypesSupport).GetMethod("PrepareConstructorInitializerArguments", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var result = (NeoGeneratedTypesSupport.ConstructorChainArguments)method.Invoke(null, new object[] { client, link, Array.Empty<object?>(), new Dictionary<string, NeoGenericEnvEntry>(), new NSGetterEvaluator.Context(client, null, null) })!;
            Assert.IsTrue(result.TryGet("sub-class", out _));
            Assert.IsFalse(result.TryGet(link.baseLink!.record!.classId, out _));
            Assert.IsNull(result.At(1));
        }

        [Test]
        public void TypedIrWalkerDistinguishesLiteralPayloadsFromNestedIr()
        {
            var stringType = new PrimitiveTypeInfo
            {
                type = MemberKind.String,
                required = true,
            };
            var body = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = stringType,
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new ListLiteralPointer
                        {
                            type = PointerKind.ListLiteral,
                            typeInfo = new CollectionTypeInfo
                            {
                                type = MemberKind.List,
                                required = true,
                                entryTypeInfo = stringType,
                            },
                            entries = new Pointer[]
                            {
                                new ValuePointer
                                {
                                    type = PointerKind.Value,
                                    value = new Value
                                    {
                                        typeInfo = stringType,
                                        value = JObject.FromObject(new
                                        {
                                            type = PointerKind.Variable,
                                            variableId = "__this__",
                                        }),
                                    },
                                },
                            },
                        },
                    },
                },
            };

            Assert.IsFalse(NeoScriptIrWalker.AnyPointer(
                body.instructions,
                pointer => pointer is VariablePointer variable
                    && variable.variableId == "__this__"));

            ((ListLiteralPointer)((ReturnInstruction)body.instructions[0]).pointer!)
                .entries = new Pointer[]
                {
                    new DelegateClosurePointer
                    {
                        type = PointerKind.DelegateClosure,
                        captures = Array.Empty<Pointer>(),
                        action = ReturnFunction(new VariablePointer
                        {
                            type = PointerKind.Variable,
                            variableId = "__this__",
                        }),
                    },
                };
            Assert.IsTrue(NeoScriptIrWalker.AnyPointer(
                body.instructions,
                pointer => pointer is VariablePointer variable
                    && variable.variableId == "__this__"));
        }

        [Test]
        public void TypedIrWalkerFindsVariablesInsideExecutedCollectionCallbacks()
        {
            FunctionWithReturnType callback = ReturnFunction(
                new VariablePointer
                {
                    type = PointerKind.Variable,
                    variableId = "__this__",
                });
            Instruction[] instructions =
            {
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new FunctionPointer
                    {
                        type = PointerKind.Function,
                        function = new SelectFunction
                        {
                            type = FunctionKind.Select,
                            info = new FunctionCollectionSelectInfo
                            {
                                collectionPointer = new ListLiteralPointer
                                {
                                    type = PointerKind.ListLiteral,
                                    typeInfo = new CollectionTypeInfo
                                    {
                                        type = MemberKind.List,
                                        required = true,
                                        entryTypeInfo = callback.typeInfo,
                                    },
                                    entries = Array.Empty<Pointer>(),
                                },
                                function = callback,
                            },
                        },
                    },
                },
            };

            Assert.IsTrue(NeoScriptIrWalker.AnyPointer(
                instructions,
                pointer => pointer is VariablePointer variable
                    && variable.variableId == "__this__"));
        }

        [Test]
        public void InheritedInitializer_UsesItsDeclaringConstructorArguments()
        {
            ProjectData data = BuildProjectData();
            var part = data.classes["part-class"];
            var tag = (StringMember)data.members[part.schema["Tag"]];
            tag.defaultValue = new StringMemberValueBase
            {
                init = new InitializerBody
                {
                    code = "Prefix",
                    compiled = BaseClauseGetter(part.id, 1, ArgumentPointer(0))
                }
            };
            ConstructorRecord derived = data.constructors["ctor-sub"];
            derived.argumentTypes = new[] { StringArgument("Suffix"), StringArgument("Other") };
            derived.action!.parameters = new[] { EnvelopeParameter("__this__", ClassType("sub-class")), EnvelopeParameter("__root__", ClassType("root-class")), EnvelopeParameter("__arg_0__", StringArgument("Suffix")), EnvelopeParameter("__arg_1__", StringArgument("Other")) };
            derived.compiledBaseArguments![0].parameters = derived.action.parameters;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            object? result = NSGetterEvaluator.Evaluate(ReturnFunction(DeclaredConstructorPointer(
                ClassType("sub-class"), "ctor-sub", new[] { new DeclaredConstructorArgument { name = "Suffix", valuePointer = StringPointer("base-value") }, new DeclaredConstructorArgument { name = "Other", valuePointer = StringPointer("different") } },
                Array.Empty<FunctionClassConstructorField>())), ctx);
            ObjectMemberValue root = RequireConstructedRoot(client, ctx, result);
            Assert.AreEqual("base-value", ReadString(client, root, "Tag"));
            Assert.NotNull(client.AuthoredIndexes.initializers);
            Assert.IsNull(client.AuthoredIndexes.initializers!.rows,
                "A declared initializer must not traverse aggregate defaults.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DeclaredConstructor_MemberInitializersRunThenTheBodyOverwrites(bool readOnly)
        {
            ProjectData data = BuildProjectData();
            if (readOnly)
                data.members["part-label"].Mutability = NeoMemberMutabilityKind.ReadOnly;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var ctx = new NSGetterEvaluator.Context(client, null, null);

            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(PartConstructorPointer(
                    "ctor-part",
                    StringPointer("hi"))),
                ctx);

            ObjectMemberValue root = RequireConstructedRoot(client, ctx, result);
            // The body overwrote the member initializer's "base".
            Assert.AreEqual("hi", ReadString(client, root, "Label"));
            // A literal member initializer the body never touched survives.
            Assert.AreEqual(1, ReadNumber(client, root, "Level"));
            if (readOnly)
            {
                // The body bound its own value; the shared constant is untouched.
                Assert.IsTrue(client.TryGetMember("part-label", out JsonMember? label));
                Assert.IsTrue(client.TryGetValue(client.ConstantDeclarationValueId(label!)!, out MemberValue? shared));
                Assert.AreEqual("base", ((StringMemberValue)shared!).value);
            }
        }

        [Test]
        public void DeclaredConstructor_BodyRunsOnADetachedInstanceUntilItsRowIsNeeded()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            int before = client.sessionValues.Count;

            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(PartConstructorPointer(
                    "ctor-part",
                    StringPointer("hi"))),
                ctx);

            Assert.IsInstanceOf<NeoScriptObject>(result);
            Assert.AreEqual(before, client.sessionValues.Count, "Nothing needed the instance's rows yet.");
            // Its row, once needed, carries the body's writes and the recipe.
            ObjectMemberValue root = RequireConstructedRoot(client, ctx, result);
            Assert.AreEqual("hi", ReadString(client, root, "Label"));
            Assert.AreEqual(1, ReadNumber(client, root, "Level"));
            Assert.AreEqual("ctor-part", root.instanceConstructorId);
            Assert.AreEqual(1, root.constructorArgs!.Count);
        }

        [Test]
        public void OptionalConstructedClass_CanBeClearedAndReplaced()
        {
            var data = BuildProjectData();
            data.classes["root-class"].schema["Part"] = "optional-part";
            data.members["optional-part"] = new ClassMember
            {
                id = "optional-part",
                projectId = ProjectId,
                name = "Part",
                kind = MemberKind.Class,
                DeclaredClassId = "part-class",
                Requirement = NeoMemberRequirementKind.Optional,
                defaultValue = new ObjectMemberValueBase { value = null },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            foreach (string label in new[] { "first", "replacement" })
            {
                using var part = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client, "part-class", "ctor-part",
                    new[] { new NeoDeclaredConstructorArgument("Prefix", label) });
                client.save.SetSerializedValue("Part", NeoValueWritePayload.FromValueReference(part.value!.id));
                var stored = client.save.Get<NeoMemberClassWritable>("Part");
                Assert.AreEqual(label, stored.Get<NeoMemberString>("Label").value!.value);
                Assert.AreEqual("init-tag", stored.Get<NeoMemberString>("Tag").value!.value);
                Assert.DoesNotThrow(() => client.save.Unset("Part"));
                Assert.IsNull(stored.value);
                Assert.IsFalse(stored.TryGet<NeoMember>("Tag", out _));
            }
        }

        [Test]
        public void DeclaredConstructor_OptionalMemberInitializerMaterializes()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);

            // The implicit `new()` — member initializers only, no body.
            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(PartConstructorPointer(null)),
                ctx);

            ObjectMemberValue root = RequireConstructedRoot(client, ctx, result);
            Assert.AreEqual("base", ReadString(client, root, "Label"));
            // `Tag` is OPTIONAL. Before P43 an optional member got no row at
            // all; an initializer is an explicit statement that it has a value,
            // so it materializes anyway.
            Assert.AreEqual("init-tag", ReadString(client, root, "Tag"));
        }

        [Test]
        public void MemberInitializerRunsInItsFrameUnderABoundThis()
        {
            NeoClient client = BuildClient();
            var receiver = new object();
            var ctx = new NSGetterEvaluator.Context(client, receiver, null);

            // Run on the context as its owner: the public entry forks it.
            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(PartConstructorPointer(null)),
                ctx,
                Array.Empty<object?>(),
                handlerFrame: -1);

            ObjectMemberValue root = RequireConstructedRoot(client, ctx, result);
            Assert.AreEqual("init-tag", ReadString(client, root, "Tag"));
            Assert.AreSame(receiver, ctx.thisValue, "The initializer's frame restores the caller's this.");
            Assert.IsTrue(ctx.allocationTracker.ReusableContext, "The initializer clears this in its frame, not on a fork.");
        }

        [Test]
        public void DeclaredConstructor_CallSiteFieldWinsOverTheBody()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);

            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(PartConstructorPointer(
                    "ctor-part",
                    StringPointer("body"),
                    LabelField(StringPointer("call-site")))),
                ctx);

            ObjectMemberValue root = RequireConstructedRoot(client, ctx, result);
            Assert.AreEqual("call-site", ReadString(client, root, "Label"));
        }

        [Test]
        public void DeclaredConstructor_OverriddenMemberInitializerStillRuns()
        {
            NeoClient client = BuildClient();

            // `Bad`'s initializer throws. Overriding `Bad` at the call site
            // must NOT suppress it: §1.2 pins run-then-overwrite, and a
            // throwing initializer is exactly what makes the difference
            // observable.
            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(BoomConstructorPointer(
                        new FunctionClassConstructorField
                        {
                            schemaKey = "Bad",
                            memberId = "boom-bad",
                            valuePointer = StringPointer("overridden"),
                        })),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("initializer exploded", error.Message);
        }

        [Test]
        public void DeclaredConstructor_BaseChainRunsBeforeTheDerivedBody()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);

            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(SubConstructorPointer(StringPointer("S"))),
                ctx);

            ObjectMemberValue root = RequireConstructedRoot(client, ctx, result);
            // The base constructor received the `: base(Prefix: Suffix)`
            // argument and wrote Label...
            Assert.AreEqual("S", ReadString(client, root, "Label"));
            // ...and the derived body, which copies Label into Extra, saw it —
            // which is only true if the base ran first.
            Assert.AreEqual("S", ReadString(client, root, "Extra"));
        }

        [Test]
        public void DeclaredConstructor_BaseArgumentReadsTheConstructedInstance()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);

            // `Sub() : base(Prefix: this.Tag)`. Step 1 has already run every
            // member initializer by the time a base argument is evaluated, so
            // `this.Tag` reads the initializer's product — which is what
            // evaluateBaseConstructorArguments binds on the TS side.
            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(DeclaredConstructorPointer(
                    ClassType("sub-class"),
                    "ctor-sub-reads-this",
                    Array.Empty<DeclaredConstructorArgument>(),
                    Array.Empty<FunctionClassConstructorField>())),
                ctx);

            ObjectMemberValue root = RequireConstructedRoot(client, ctx, result);
            Assert.AreEqual("init-tag", ReadString(client, root, "Label"));
        }

        [Test]
        public void DeclaredConstructor_CallSiteFieldExpressionsRunAfterTheBody()
        {
            NeoClient client = BuildClient();

            // The body throws, and the call-site field expression would throw a
            // DIFFERENT error if it ran first. C# runs an object initializer's
            // expressions only once the constructor has returned, and §6.1
            // step 4 pins the same order, so the body's message is the one that
            // must escape.
            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(PartConstructorPointer(
                        "ctor-part-throw",
                        null,
                        LabelField(new ForceUnwrapPointer
                        {
                            type = PointerKind.ForceUnwrap,
                            pointer = NullPointer(),
                        }))),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("body boom", error.Message);
        }

        [Test]
        public void DeclaredConstructor_ThrowingBodyDoesNotLeakThePublishedGraph()
        {
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;

            Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(PartConstructorPointer("ctor-part-throw")),
                    new NSGetterEvaluator.Context(client, null, null)));

            // Step 1 publishes the whole instance graph BEFORE the body runs,
            // so a throwing body leaves rows behind unless the root is owned by
            // the allocation tracker from the moment it is published.
            Assert.AreEqual(
                before,
                client.sessionValues.Count,
                "A construction that threw must not leave its published rows in sessionData.");
        }

        [Test]
        public void DeclaredConstructor_ExplicitNullCallSiteFieldClearsAnOptionalMember()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);

            // `new Part() { Tag = null }`. These fields are the call site's
            // initializer block, not positional parameters, so an explicit null
            // is an assignment that wins over the member initializer — not an
            // "omit this argument" sentinel.
            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(PartConstructorPointer(
                    null,
                    null,
                    TagField(NullPointer()))),
                ctx);

            ObjectMemberValue root = RequireConstructedRoot(client, ctx, result);
            Assert.IsTrue(
                root.value!.TryGetValue("Tag", out string tagValueId),
                "An explicitly nulled optional member keeps its slot.");
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                tagValueId,
                out StringMemberValue? tag));
            Assert.IsNull(
                tag!.value,
                "An explicit null at the call site must beat the member initializer.");
        }

        [Test]
        public void DeclaredConstructor_ExplicitNullCallSiteFieldOnARequiredMemberIsRejected()
        {
            NeoClient client = BuildClient();

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(PartConstructorPointer(
                        null,
                        null,
                        LabelField(NullPointer()))),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("is required and cannot be null", error.Message);
        }

        // -------------------------------------------------------------------
        // Ordering invariant, depth, and allocation.
        // -------------------------------------------------------------------

        [Test]
        public void DeclaredConstructor_StaleMetadataFailsBeforeArgumentEvaluation()
        {
            NeoClient client = BuildClient();

            // The field names a schema key that does not exist, and the
            // argument pointer force-unwraps null. Whichever runs first
            // decides the message.
            var pointer = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new DeclaredConstructorFunction
                {
                    type = FunctionKind.DeclaredConstructor,
                    info = new DeclaredConstructorInfo
                    {
                        schemaClassInfo = PartType(),
                        constructorId = "ctor-part",
                        args = new[]
                        {
                            new DeclaredConstructorArgument
                            {
                                name = "Prefix",
                                valuePointer = new ForceUnwrapPointer
                                {
                                    type = PointerKind.ForceUnwrap,
                                    pointer = NullPointer(),
                                },
                            },
                        },
                        fields = new[]
                        {
                            new FunctionClassConstructorField
                            {
                                schemaKey = "LegacyLabel",
                                memberId = "part-label",
                                valuePointer = StringPointer("x"),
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
            Assert.That(
                error.Message,
                Does.Not.Contain("force-unwrapping"),
                "Metadata must be validated before any argument pointer runs.");
        }

        [Test]
        public void DeclaredConstructor_MissingRecordFailsClosed()
        {
            NeoClient client = BuildClient();

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(PartConstructorPointer("ctor-does-not-exist")),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("ctor-does-not-exist", error.Message);
            StringAssert.Contains("Run `neo pull` and `neo export`.", error.Message);
        }

        [Test]
        public void DeclaredConstructor_DepthCapNamesTheConstructionChain()
        {
            NeoClient client = BuildClient();

            // Cycle's only member initializer constructs another Cycle.
            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(CycleConstructorPointer()),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("construction depth exceeded 64", error.Message);
            // Every construction step gets its own frame, initializers
            // included, exactly as `pushConstructionFrame` /
            // `evaluateInitializerInContext` label them in evaluateNSGetter.ts.
            // Counting the initializer is what keeps the two runtimes tripping
            // at the same nesting on the same graph.
            StringAssert.Contains("Cycle -> Self initializer -> Cycle", error.Message);
        }

        [Test]
        public void DeclaredConstructor_UnescapedConstructionIsCollectedAtTerminal()
        {
            NeoClient client = BuildClient();
            int before = client.sessionValues.Count;

            object? result = NSGetterEvaluator.Evaluate(
                new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    },
                    instructions = new Instruction[]
                    {
                        new VariableInstruction
                        {
                            type = InstructionKind.Variable,
                            variable = new Variable
                            {
                                id = "local",
                                typeInfo = PartType(),
                                pointer = PartConstructorPointer(
                                    "ctor-part",
                                    StringPointer("temp")),
                            },
                        },
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = StringPointer("done"),
                        },
                    },
                },
                new NSGetterEvaluator.Context(client, null, null));

            Assert.AreEqual("done", result);
            Assert.AreEqual(
                before,
                client.sessionValues.Count,
                "A constructed instance that never escaped must be reclaimed.");
        }

        // -------------------------------------------------------------------
        // The generated-C# seam.
        // -------------------------------------------------------------------

        [Test]
        public void EvaluateDeclaredConstructor_RunsTheBodyWithMarshalledArguments()
        {
            NeoClient client = BuildClient();

            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "part-class",
                    "ctor-part",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Prefix", "from-csharp"),
                    });

            ObjectMemberValue root = node.value!;
            Assert.AreEqual("from-csharp", ReadString(client, root, "Label"));
            Assert.AreEqual("init-tag", ReadString(client, root, "Tag"));
        }

        [Test]
        public void EvaluateDeclaredConstructor_NullIdRunsMemberInitializersOnly()
        {
            NeoClient client = BuildClient();

            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "part-class",
                    null,
                    Array.Empty<NeoDeclaredConstructorArgument>());

            ObjectMemberValue root = node.value!;
            Assert.AreEqual("base", ReadString(client, root, "Label"));
            Assert.AreEqual("init-tag", ReadString(client, root, "Tag"));
        }

        [Test]
        public void EvaluateDeclaredConstructor_UndeclaredArgumentIsRejected()
        {
            NeoClient client = BuildClient();

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                        client,
                        "part-class",
                        "ctor-part",
                        new[]
                        {
                            new NeoDeclaredConstructorArgument("Nope", "x"),
                        }))!;

            StringAssert.Contains("Prefix", error.Message);
        }

        // -------------------------------------------------------------------
        // P49 §1 — required constructors.
        // -------------------------------------------------------------------

        [Test]
        public void RequiredConstructor_EvaluatesThroughTheGeneratedSeam()
        {
            NeoClient client = BuildClient();

            // `Gear` declares its parameter on the class header, so its
            // constructor record is reached through `requiredConstructorId`
            // rather than `constructorIds` — the seam otherwise behaves
            // exactly like a declared constructor.
            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "gear-class",
                    "ctor-gear",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Bar", "from-header"),
                    });

            ObjectMemberValue root = node.value!;
            Assert.AreEqual("from-header", ReadString(client, root, "Label"));
            Assert.AreEqual("init-tag", ReadString(client, root, "Tag"));
        }

        [Test]
        public void RequiredConstructor_ImplicitNewIsRejected()
        {
            NeoClient client = BuildClient();

            // §1.3 — the header parameter list IS the statement that `Bar` is
            // not optional, so the implicit parameterless `new` is gone.
            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                        client,
                        "gear-class",
                        null,
                        Array.Empty<NeoDeclaredConstructorArgument>()))!;

            StringAssert.Contains("Gear", error.Message);
            StringAssert.Contains("Bar", error.Message);
            StringAssert.Contains(
                "implicit parameterless new",
                error.Message);
        }

        [Test]
        public void EvaluateDeclaredConstructor_CallSiteValuesWinOverTheBody()
        {
            NeoClient client = BuildClient();

            // §4.4 — the optional members a generated constructor appends after
            // its declared parameters travel as the call-site initializer
            // block, which is applied last (§2.5).
            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "gear-class",
                    "ctor-gear",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Bar", "from-header"),
                    },
                    new[]
                    {
                        new NeoGeneratedConstructorValue(
                            "Label",
                            "gear-label",
                            "from-call-site"),
                        new NeoGeneratedConstructorValue(
                            "Tag",
                            "gear-tag",
                            "call-site-tag"),
                    });

            ObjectMemberValue root = node.value!;
            Assert.AreEqual("from-call-site", ReadString(client, root, "Label"));
            Assert.AreEqual("call-site-tag", ReadString(client, root, "Tag"));
        }

        [Test]
        public void EvaluateDeclaredConstructor_NullCallSiteValueOmitsAnOptionalMember()
        {
            NeoClient client = BuildClient();

            // A generated `= null` default means the caller omitted the
            // parameter, so `Tag` keeps what its initializer produced. That is
            // the opposite of a NeoScript block's explicit `Tag = null`, where
            // the author wrote the null and it clears the member.
            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "gear-class",
                    "ctor-gear",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Bar", "from-header"),
                    },
                    new[]
                    {
                        new NeoGeneratedConstructorValue("Tag", "gear-tag", null),
                    });

            ObjectMemberValue root = node.value!;
            Assert.AreEqual("init-tag", ReadString(client, root, "Tag"));
        }

        [Test]
        public void EvaluateDeclaredConstructor_StaleCallSiteValueIsRejected()
        {
            NeoClient client = BuildClient();

            // The omit rule must not swallow a stale generated field: the whole
            // supplied set is validated against the merged schema before the
            // nulls are dropped.
            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                        client,
                        "gear-class",
                        "ctor-gear",
                        new[]
                        {
                            new NeoDeclaredConstructorArgument("Bar", "from-header"),
                        },
                        new[]
                        {
                            new NeoGeneratedConstructorValue(
                                "LegacyTag",
                                "gear-tag",
                                null),
                        }))!;

            StringAssert.Contains("stale field", error.Message);
        }

        // -------------------------------------------------------------------
        // P49 §4.4 — every member kind the member-wise factory accepts must
        // also travel as the generated call-site initializer block. These are
        // the kinds whose stored payload is not the value the caller passes:
        // a list expands into entry ROWS, an enum into option ids, a dictionary
        // into keyed entry rows, and a class entry has to be adopted.
        // -------------------------------------------------------------------

        [Test]
        public void EvaluateDeclaredConstructor_ListCallSiteValueMaterializesEntryRows()
        {
            NeoClient client = BuildClient();

            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "gear-class",
                    "ctor-gear",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Bar", "from-header"),
                    },
                    new[]
                    {
                        new NeoGeneratedConstructorValue(
                            "Parts",
                            "gear-parts",
                            new List<string> { "left", "right" }),
                    });

            ObjectMemberValue root = node.value!;
            string[] entryIds = ReadArray(client, root, "Parts")!;
            Assert.AreEqual(2, entryIds.Length);
            Assert.AreEqual("left", ReadStringRow(client, entryIds[0]));
            Assert.AreEqual("right", ReadStringRow(client, entryIds[1]));
        }

        [Test]
        public void EvaluateDeclaredConstructor_EnumCallSiteValueBecomesOptionIds()
        {
            NeoClient client = BuildClient();

            // Generated enums arrive as enum values, not as the option-id
            // array the row stores.
            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "gear-class",
                    "ctor-gear",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Bar", "from-header"),
                    },
                    new[]
                    {
                        new NeoGeneratedConstructorValue(
                            "Mode",
                            "gear-mode",
                            NeoTestEnumOptions.FromOptionId("option-fast")),
                    });

            ObjectMemberValue root = node.value!;
            CollectionAssert.AreEqual(
                new[] { "option-fast" },
                ReadArray(client, root, "Mode"));
        }

        [Test]
        public void EvaluateDeclaredConstructor_DictionaryCallSiteValueMaterializesEntryRows()
        {
            NeoClient client = BuildClient();

            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "gear-class",
                    "ctor-gear",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Bar", "from-header"),
                    },
                    new[]
                    {
                        new NeoGeneratedConstructorValue(
                            "Slots",
                            "gear-slots",
                            new Dictionary<string, string>
                            {
                                ["primary"] = "one",
                            }),
                    });

            ObjectMemberValue root = node.value!;
            Dictionary<string, string> entries =
                ReadObject(client, root, "Slots")!;
            Assert.AreEqual(1, entries.Count);
            Assert.AreEqual("one", ReadStringRow(client, entries["primary"]));
        }

        [Test]
        public void EvaluateDeclaredConstructor_ListCallSiteValueAdoptsClassEntries()
        {
            NeoClient client = BuildClient();

            NeoMemberClassWritable part =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "part-class",
                    "ctor-part",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Prefix", "linked"),
                    });
            string partValueId = part.value!.id;

            // A Class value inside a supplied collection has no write target of
            // its own, so the seam adopts it: a parentless Session row attaches
            // at its own id rather than being copied.
            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "gear-class",
                    "ctor-gear",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Bar", "from-header"),
                    },
                    new[]
                    {
                        new NeoGeneratedConstructorValue(
                            "Links",
                            "gear-links",
                            new List<INeoValueReference>
                            {
                                new TestValueReference(partValueId),
                            }),
                    });

            ObjectMemberValue root = node.value!;
            string[] entryIds = ReadArray(client, root, "Links")!;
            CollectionAssert.AreEqual(new[] { partValueId }, entryIds);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                partValueId,
                out ObjectMemberValue? linked));
            Assert.AreEqual("linked", ReadString(client, linked!, "Label"));
        }

        // -------------------------------------------------------------------
        // P49 §1.3/§1.4 — the member-wise paths are closed on an S1 class.
        // -------------------------------------------------------------------

        [Test]
        public void RequiredConstructor_MemberWiseFactoryIsRejected()
        {
            NeoClient client = BuildClient();

            // The generated member-wise factory settles members without
            // invoking a constructor — the one path a required constructor
            // exists to disable.
            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoGeneratedTypesSupport.CreateWritableClassValue(
                        client,
                        "gear-class",
                        new NeoGeneratedConstructorValue(
                            "Label",
                            "gear-label",
                            "member-wise")))!;

            StringAssert.Contains("Gear", error.Message);
            StringAssert.Contains("Bar", error.Message);
            StringAssert.Contains(
                "cannot be constructed without one",
                error.Message);
            ((StringMember)client.members["gear-tag"]).defaultValue = new StringMemberValueBase { value = "tag" };
            var unbound = new NeoMemberClassWritable(client, new ClassMember
            {
                id = "unbound-gear",
                name = "Gear",
                kind = MemberKind.Class,
                DeclaredClassId = "gear-class",
            }, null, NeoValueOwnership.Save);
            int rowCount = client.saveValues.Count;
            var writeError = Assert.Throws<InvalidOperationException>(() =>
                unbound.SetSerializedValue("Label", NeoValueWritePayload.FromValue("member-wise")));
            StringAssert.Contains("required constructor", writeError!.Message);
            Assert.AreEqual(rowCount, client.saveValues.Count);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void NestedLiteralDefaultCopiesExistingValuesAndPreservesConstructorProvenance(bool constructed, bool omitArguments)
        {
            ProjectData data = BuildProjectData();
            ((StringMember)data.members["gear-tag"]).defaultValue = new StringMemberValueBase { value = "tag" };
            data.classes["default-wrapper"] = new NeoSchemaClass
            {
                id = "default-wrapper",
                projectId = ProjectId,
                name = "Wrapper",
                schema = new Dictionary<string, string> { ["Gear"] = "default-gear" },
            };
            data.members["default-gear"] = new ClassMember
            {
                id = "default-gear",
                projectId = ProjectId,
                name = "Gear",
                kind = MemberKind.Class,
                DeclaredClassId = "gear-class",
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.classes["default-host"] = new NeoSchemaClass
            {
                id = "default-host",
                projectId = ProjectId,
                name = "Host",
                schema = new Dictionary<string, string> { ["Wrapper"] = "host-wrapper" },
            };
            data.members["host-wrapper"] = new ClassMember
            {
                id = "host-wrapper",
                projectId = ProjectId,
                name = "Wrapper",
                kind = MemberKind.Class,
                DeclaredClassId = "default-wrapper",
                defaultValue = new ObjectMemberValueBase
                {
                    value = new Dictionary<string, string> { ["Gear"] = "gear-default" },
                },
            };
            var source = ObjectValue("gear-default", "gear-class");
            if (constructed)
            {
                source.instanceConstructorId = "ctor-gear";
                source.constructorArgs = omitArguments ? null
                    : new Dictionary<string, JToken?> { ["__arg_0__"] = new JValue("constructed") };
            }
            source.value!["Label"] = "gear-default-label";
            data.values["gear-default-label"] = new StringMemberValue { id = "gear-default-label", value = "constructed" };
            data.values[source.id] = source;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable Construct() => NeoGeneratedTypesSupport.CreateWritableClassValue(
                client, "default-host", new Dictionary<string, string>(), Array.Empty<MemberValue>());
            if (omitArguments)
            {
                StringAssert.Contains("missing argument", Assert.Throws<InvalidOperationException>(() => Construct())!.Message);
                return;
            }
            var gear = Construct().Get<NeoMemberClassWritable>("Wrapper").Get<NeoMemberClassWritable>("Gear");
            Assert.AreEqual(constructed ? "ctor-gear" : null, gear.value!.instanceConstructorId);
            Assert.AreEqual("constructed", gear.Get<NeoMemberStringWritable>("Label").value!.value);
        }

        [TestCase(NeoMemberRequirementKind.Required, "Remove")]
        [TestCase(NeoMemberRequirementKind.Optional, "Remove")]
        [TestCase(NeoMemberRequirementKind.Required, "Add")]
        [TestCase(NeoMemberRequirementKind.Optional, "Add")]
        [TestCase(NeoMemberRequirementKind.Required, "Clear")]
        [TestCase(NeoMemberRequirementKind.Optional, "Clear")]
        public void LiteralCollectionDefaultMutationsPersistPerInstance(NeoMemberRequirementKind requirement, string operation)
        {
            ProjectData data = BuildProjectData();
            data.classes["default-holder"] = new NeoSchemaClass
            {
                id = "default-holder",
                projectId = ProjectId,
                name = "Holder",
                schema = new Dictionary<string, string> { ["Values"] = "holder-values" },
            };
            data.members["holder-entry"] = new IntMember
            {
                id = "holder-entry",
                projectId = ProjectId,
                name = "Entry",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["holder-values"] = new ListMember
            {
                id = "holder-values",
                projectId = ProjectId,
                name = "Values",
                kind = MemberKind.List,
                entryMemberId = "holder-entry",
                Requirement = requirement,
                defaultValue = new ArrayMemberValueBase { value = new[] { "default-one", "default-two" } },
            };
            data.values["default-one"] = new NumberMemberValue { id = "default-one", value = 1 };
            data.values["default-two"] = new NumberMemberValue { id = "default-two", value = 2 };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable Construct() => NeoGeneratedTypesSupport.CreateWritableClassValue(
                client, "default-holder", new Dictionary<string, string>(), Array.Empty<MemberValue>());
            NeoList<int> Read(NeoMemberClassWritable holder) => new NeoList<int>(
                client, holder.Get<NeoMemberListWritable>("Values"),
                (_, member) => (int)((NeoMemberInt)member).value!.value,
                NeoGeneratedTypesSupport.Value);
            NeoMemberClassWritable first = Construct();
            NeoMemberClassWritable second = Construct();
            switch (operation)
            {
                case "Remove":
                    Assert.IsTrue(Read(first).Remove(1));
                    break;
                case "Add":
                    Read(first).Add(3);
                    break;
                case "Clear":
                    Read(first).Clear();
                    break;
            }
            int[] expected = operation switch
            {
                "Remove" => new[] { 2 },
                "Add" => new[] { 1, 2, 3 },
                _ => Array.Empty<int>(),
            };
            CollectionAssert.AreEqual(expected, Read(first));
            CollectionAssert.AreEqual(new[] { 1, 2 }, Read(second));
            CollectionAssert.AreEqual(new[] { 1, 2 }, Read(Construct()));
        }

        [Test]
        public void RequiredConstructor_SchemaDerivedNewIsRejected()
        {
            NeoClient client = BuildClient();
            var ctx = new NSGetterEvaluator.Context(client, null, null);

            // §1.4's `Foo c = new { Bar = "bar" }`: the schema-derived
            // `classConstructor` arm, reached when no constructor is named at
            // all. Settling a member is not the same as satisfying the
            // constructor.
            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = Array.Empty<Variable>(),
                        typeInfo = ClassType("gear-class"),
                        instructions = new Instruction[]
                        {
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
                                            schemaClassInfo =
                                                ClassType("gear-class"),
                                            fields = new[]
                                            {
                                                new FunctionClassConstructorField
                                                {
                                                    schemaKey = "Label",
                                                    memberId = "gear-label",
                                                    valuePointer =
                                                        StringPointer("settled"),
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                    ctx))!;

            StringAssert.Contains("Gear", error.Message);
            StringAssert.Contains("Bar", error.Message);
            StringAssert.Contains(
                "cannot be constructed without one",
                error.Message);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HeaderBaseWithoutArgumentsUsesInitializersUnlessBaseIsCallable(bool parameterless)
        {
            ProjectData data = BuildProjectData();
            data.classes["gear-class"].requiredConstructorId = null;
            data.classes["gear-class"].constructorIds = new[] { "ctor-gear" };
            ConstructorRecord baseConstructor = data.constructors["ctor-gear"];
            baseConstructor.code = "Label = \"base-constructor\";";
            baseConstructor.action.instructions = new Instruction[]
            {
                LabelAssignment(StringPointer("base-constructor")),
            };
            if (parameterless)
            {
                baseConstructor.argumentTypes[0].defaultValue =
                    new ParameterDefaultValue { value = "default" };
            }
            ConstructorRecord derived = data.constructors["ctor-cog"];
            derived.baseArguments = null;
            derived.compiledBaseArguments = null;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable node = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                client,
                "cog-class",
                derived.id,
                new[] { new NeoDeclaredConstructorArgument("Seed", "seeded") });
            Assert.AreEqual(parameterless ? "base-constructor" : "base", ReadString(client, node.value!, "Label"));
            Assert.AreEqual("from-base-clause", ReadString(client, node.value!, "Tag"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ImplicitConstructionRunsTheNearestCallableBaseAndKeepsItsOwnRecipe(bool intermediate)
        {
            ProjectData data = BuildProjectData();
            data.classes["cog-class"].requiredConstructorId = null;
            data.constructors.Remove("ctor-cog");
            data.constructors["ctor-gear"].argumentTypes[0].defaultValue =
                new ParameterDefaultValue { value = "base default" };
            if (intermediate)
            {
                data.classes["middle"] = new NeoSchemaClass
                {
                    id = "middle",
                    name = "Middle",
                    projectId = ProjectId,
                    extendsClassId = "gear-class",
                    schema = new Dictionary<string, string>(),
                };
                data.classes["cog-class"].extendsClassId = "middle";
            }

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var call = ReturnFunction(new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = ClassType("cog-class"),
                        fields = Array.Empty<FunctionClassConstructorField>(),
                    },
                },
            });
            call.typeInfo = ClassType("cog-class");
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            ObjectMemberValue root = RequireConstructedRoot(client, ctx, NSGetterEvaluator.Evaluate(call, ctx));
            Assert.AreEqual("base default", ReadString(client, root, "Label"));
            Assert.AreEqual("cog-class", root.classId);
            Assert.IsNull(root.instanceConstructorId);
            Assert.IsEmpty(root.constructorArgs!);

            var generated = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "cog-class");
            Assert.AreEqual("base default", ReadString(client, generated.value!, "Label"));
            var supplied = NeoGeneratedTypesSupport.CreateWritableClassValue(
                client, "cog-class", new NeoGeneratedConstructorValue("Label", "gear-label", "override"));
            Assert.AreEqual("override", ReadString(client, supplied.value!, "Label"));
        }

        [Test]
        public void HeaderBaseFillsATypeDefaultParameter()
        {
            ProjectData data = BuildProjectData();
            data.classes["gear-class"].requiredConstructorId = null;
            data.classes["gear-class"].constructorIds = new[] { "ctor-gear" };
            ConstructorRecord baseConstructor = data.constructors["ctor-gear"];
            baseConstructor.action.instructions = new Instruction[]
            {
                LabelAssignment(StringPointer("base-constructor")),
            };
            // P127 §4.1: `string Bar = default` fills null when the base call omits it.
            baseConstructor.argumentTypes[0].defaultValue = new ParameterDefaultValue { isDefault = true };
            ConstructorRecord derived = data.constructors["ctor-cog"];
            derived.baseArguments = null;
            derived.compiledBaseArguments = null;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable node = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                client,
                "cog-class",
                derived.id,
                new[] { new NeoDeclaredConstructorArgument("Seed", "seeded") });
            Assert.AreEqual("base-constructor", ReadString(client, node.value!, "Label"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EmptyBaseCallCannotSkipRequiredBaseOrUseDeclaredConstructorFallback(bool requiredBase)
        {
            ProjectData data = BuildProjectData();
            if (!requiredBase)
            {
                data.classes["gear-class"].requiredConstructorId = null;
                data.classes["gear-class"].constructorIds = new[] { "ctor-gear" };
                data.classes["cog-class"].requiredConstructorId = null;
                data.classes["cog-class"].constructorIds = new[] { "ctor-cog" };
            }
            data.constructors["ctor-cog"].baseArguments = null;
            data.constructors["ctor-cog"].compiledBaseArguments = null;
            var error = Assert.Throws<InvalidOperationException>(() =>
            {
                using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "cog-class",
                    "ctor-cog",
                    new[] { new NeoDeclaredConstructorArgument("Seed", "seeded") });
            });
            StringAssert.Contains("must call a base constructor", error!.Message);
        }

        [Test]
        public void RequiredConstructor_BaseClauseSettlesInheritedMembers()
        {
            NeoClient client = BuildClient();

            // `class Cog(string Seed) : Gear(Seed) { Tag = "from-base-clause" }`
            // — the clause's arguments reach the base's required constructor,
            // which is not listed in `constructorIds`, and its block then
            // settles an inherited member.
            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "cog-class",
                    "ctor-cog",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Seed", "seeded"),
                    });

            ObjectMemberValue root = node.value!;
            Assert.AreEqual("seeded", ReadString(client, root, "Label"));
            Assert.AreEqual("from-base-clause", ReadString(client, root, "Tag"));
        }

        [Test]
        public void StoredPlacementFollowsNamedBaseOverloadParameterForwarding()
        {
            NeoClient client = BuildClient();
            var classes = (Dictionary<string, NeoSchemaClass>)client.classes;
            var members = (Dictionary<string, JsonMember>)client.members;
            var constructors = (Dictionary<string, ConstructorRecord>)client.constructors;
            var values = (Dictionary<string, MemberValue>)client.values;

            // Exercise a declared base overload, not the required-constructor
            // shortcut: Cog(Seed) -> Gear(Bar: Seed), where Bar settles Parts.
            classes["gear-class"].requiredConstructorId = null;
            classes["gear-class"].constructorIds = new[] { "ctor-gear" };
            var parts = new ClassMember
            {
                id = "gear-parts",
                projectId = ProjectId,
                name = "Parts",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Optional,
                DeclaredClassId = "gear-class",
                defaultValue = new ObjectMemberValueBase
                {
                    init = new InitializerBody { code = "Bar" },
                },
            };
            members[parts.id] = parts;
            foreach (string constructorId in new[] { "ctor-gear", "ctor-cog" })
            {
                constructors[constructorId].argumentTypes[0].type = MemberKind.Class;
                constructors[constructorId].argumentTypes[0].classId = "gear-class";
            }

            var part = new ObjectMemberValue
            {
                id = "forwarded-part",
                classId = "gear-class",
                value = new Dictionary<string, string>(),
            };
            var root = new ObjectMemberValue
            {
                id = "forwarded-cog",
                classId = "cog-class",
                value = new Dictionary<string, string>(),
                instanceConstructorId = "ctor-cog",
                constructorArgs = new Dictionary<string, JToken?>
                {
                    [NeoClient.ConstructorParameterId(
                        constructors["ctor-cog"],
                        0)] = part.id,
                },
            };
            values[part.id] = part;
            values[root.id] = root;
            client.InvalidateSchemaResolutionCaches();

            Assert.AreSame(part, client.ResolveClassChildRow(root, "Parts"));
            Assert.IsTrue(client.TryInferMemberForValueId(
                part.id,
                out JsonMember? inferred));
            Assert.AreEqual(parts.id, inferred!.id);
            root.value = null;
            Assert.IsTrue(client.StillHasOwnedChildReference(NeoValueOwnership.Asset, root.id, part.id, new()),
                "Settled constructor arguments remain inspectable when the parent body is null.");
            Assert.IsFalse(client.StillHasOwnedChildReference(NeoValueOwnership.Asset, root.id, "unrelated", new()));
        }

        [Test]
        public void RequiredConstructor_CallSiteBlockBeatsTheBaseClauseBlock()
        {
            NeoClient client = BuildClient();

            // §2.5's two-block collision: the base clause belongs to the
            // subclass's declaration, the call site is the only one the author
            // can see from where they are standing, so the call site wins.
            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "cog-class",
                    "ctor-cog",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Seed", "seeded"),
                    },
                    new[]
                    {
                        new NeoGeneratedConstructorValue(
                            "Tag",
                            "gear-tag",
                            "from-call-site"),
                    });

            ObjectMemberValue root = node.value!;
            Assert.AreEqual("from-call-site", ReadString(client, root, "Tag"));
        }

        [Test]
        public void RequiredConstructor_UnknownBaseInitializerKeyFailsClosed()
        {
            ProjectData data = BuildProjectData();
            data.constructors["ctor-cog"].baseInitializerFields = new[]
            {
                new ConstructorBaseInitializerField
                {
                    name = "Nope",
                    code = "\"x\"",
                },
            };
            NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                        client,
                        "cog-class",
                        "ctor-cog",
                        new[]
                        {
                            new NeoDeclaredConstructorArgument("Seed", "seeded"),
                        }))!;

            StringAssert.Contains("Nope", error.Message);
            StringAssert.Contains("does not declare", error.Message);
        }

        [Test]
        public void RequiredConstructor_AbsentAuthoredCodeMatchesAnEmptyBody()
        {
            // P49 §1.2 — `class Cog(string Seed) : Gear(Seed) { … }` declares no
            // `init` block, so its record ships no authored code at all. The
            // SDK executes the compiled action and never the source, so a null
            // `code` has to load and construct exactly like the `""` an
            // explicitly-empty block stores.
            (string? label, string? tag) absent = ConstructCog(code: null);
            (string? label, string? tag) empty = ConstructCog(code: "");

            Assert.AreEqual(empty, absent);
            Assert.AreEqual("seeded", absent.label);
            Assert.AreEqual("from-base-clause", absent.tag);
        }

        [TestCase(false, false, false, "tag")]
        [TestCase(false, false, true, "tag")]
        [TestCase(true, false, false, "from-base-clause")]
        [TestCase(true, true, false, "from-body")]
        public void RequiredConstructor_ReadonlyConstantBindsOnlyWhereAStageWritesIt(
            bool baseBlock,
            bool body,
            bool required,
            string expected)
        {
            ProjectData data = BuildProjectData();
            var tag = (StringMember)data.members["gear-tag"];
            tag.Mutability = NeoMemberMutabilityKind.ReadOnly;
            // A required constant no stage writes is still complete: it reads the shared value.
            if (required)
                tag.Requirement = NeoMemberRequirementKind.Required;
            tag.defaultValue = new StringMemberValueBase { value = "tag" };
            ConstructorRecord cog = data.constructors["ctor-cog"];
            if (!baseBlock)
            {
                cog.baseInitializerFields = null;
                cog.compiledBaseInitializerFields = null;
            }
            if (body)
                cog.action = ConstructorAction(1, ThisFieldAssignment("Tag", StringPointer("from-body")));
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Member member = client.members["gear-tag"];
            Assert.IsTrue(NeoGeneratedTypesSupport.IsConstantMember(client, member));

            ObjectMemberValue root = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                client,
                "cog-class",
                "ctor-cog",
                new[]
                {
                    new NeoDeclaredConstructorArgument("Seed", "seeded"),
                }).value!;

            // An instance no stage wrote stores nothing and reads the shared value.
            Assert.AreEqual(baseBlock, root.value.ContainsKey("Tag"));
            if (baseBlock)
                Assert.AreEqual(expected, ReadString(client, root, "Tag"));
            Assert.IsTrue(client.TryGetValue(client.ConstantDeclarationValueId(member)!, out MemberValue? shared));
            Assert.AreEqual("tag", ((StringMemberValue)shared!).value);
        }

        /// <summary>
        /// Loads a client whose `Cog` required constructor carries
        /// <paramref name="code"/> as its authored body and returns the two
        /// members its base clause settles.
        /// </summary>
        private static (string? label, string? tag) ConstructCog(string? code)
        {
            ProjectData data = BuildProjectData();
            data.constructors["ctor-cog"].code = code;
            NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClassWritable node =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "cog-class",
                    "ctor-cog",
                    new[]
                    {
                        new NeoDeclaredConstructorArgument("Seed", "seeded"),
                    });

            ObjectMemberValue root = node.value!;
            return (
                ReadString(client, root, "Label"),
                ReadString(client, root, "Tag"));
        }

        // -------------------------------------------------------------------
        // Load-time record validation.
        // -------------------------------------------------------------------

        [Test]
        public void ConstructorRecords_RequiredConstructorIsOwnedWithoutConstructorIds()
        {
            ProjectData data = BuildProjectData();

            // §1.1/§1.3 — the required constructor record is deliberately absent
            // from its class's `constructorIds`, so the disowned-record guard
            // has to accept a record claimed through `requiredConstructorId`.
            Assert.DoesNotThrow(() => NeoTestSaveStack.ClientFromSchema(data));
        }

        [Test]
        public void ConstructorRecords_RequiredConstructorBesideOverloadsIsRejected()
        {
            ProjectData data = BuildProjectData();
            data.classes["gear-class"].constructorIds = new[] { "ctor-gear-extra" };

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains("Gear", error.Message);
            StringAssert.Contains("only way in", error.Message);
        }

        [Test]
        public void ConstructorRecords_MissingRequiredConstructorIsRejected()
        {
            ProjectData data = BuildProjectData();
            data.classes["gear-class"].requiredConstructorId = "ctor-gear-missing";
            data.constructors.Remove("ctor-gear");

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains("ctor-gear-missing", error.Message);
            StringAssert.Contains("missing from the export", error.Message);
        }

        [Test]
        public void ConstructorRecords_RequiredConstructorOfAnotherClassIsRejected()
        {
            ProjectData data = BuildProjectData();
            data.classes["gear-class"].requiredConstructorId = "ctor-part";
            data.constructors.Remove("ctor-gear");

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains("ctor-part", error.Message);
            StringAssert.Contains("as its owner", error.Message);
        }

        [Test]
        public void ConstructorRecords_BaseInitializerBlockWithoutGettersIsRejected()
        {
            ProjectData data = BuildProjectData();
            data.constructors["ctor-cog"].compiledBaseInitializerFields = null;

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains(
                "compiled base initializer getters",
                error.Message);
            StringAssert.Contains("Run `neo pull` and `neo export`.", error.Message);
        }

        [Test]
        public void ConstructorRecords_DanglingIdIsRejected()
        {
            ProjectData data = BuildProjectData();
            data.classes["part-class"].constructorIds = new[] { "ctor-missing" };
            data.constructors.Remove("ctor-part");

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains("ctor-missing", error.Message);
            StringAssert.Contains("missing from the export", error.Message);
        }

        [Test]
        public void ConstructorRecords_DisownedRecordIsRejected()
        {
            ProjectData data = BuildProjectData();
            data.classes["part-class"].constructorIds = Array.Empty<string>();

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains("ctor-part", error.Message);
            StringAssert.Contains("not listed in the constructorIds", error.Message);
        }

        [Test]
        public void ConstructorRecords_NameOnlyDistinctOverloadsAreRejected()
        {
            ProjectData data = BuildProjectData();
            ConstructorRecord twin = ConstructorFor(
                "ctor-part-twin",
                "part-class",
                new[] { StringArgument("Other") },
                LabelAssignment(ArgumentPointer(0)));
            data.constructors[twin.id] = twin;
            data.classes["part-class"].constructorIds =
                new[] { "ctor-part", twin.id };

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains("same positional signature", error.Message);
            StringAssert.Contains("parameter name", error.Message);
        }

        [Test]
        public void ConstructorRecords_NonVoidBodyIsRejected()
        {
            ProjectData data = BuildProjectData();
            data.constructors["ctor-part"].action.typeInfo = new PrimitiveTypeInfo
            {
                type = MemberKind.String,
                required = true,
            };

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains("required Null return type", error.Message);
        }

        [Test]
        public void ConstructorRecords_StaleArgumentEnvelopeIsRejected()
        {
            ProjectData data = BuildProjectData();
            data.constructors["ctor-part"].action.parameters[2].id = "__arg_7__";

            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains("__arg_0__", error.Message);
        }

        /// <summary>
        /// P127 §3.4: a decimal constructor argument records as its canonical
        /// string, which keeps every digit of the envelope, its scale and a
        /// zero's sign, and replay reads that string back.
        /// </summary>
        [TestCase("79228162514264337593543950335")]
        [TestCase("-79228162514264337593543950335")]
        [TestCase("0.1234567890123456789012345678")]
        [TestCase("-0")]
        [TestCase("-0.00")]
        public void DeclaredConstructor_RecordsADecimalArgumentAsItsCanonicalString(string text)
        {
            ProjectData data = BuildProjectData();
            AddOverload(data, "ctor-amount", "amount", new FunctionArgumentTypeInfo
            {
                name = "Amount",
                type = MemberKind.Decimal,
                required = true,
            });
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var amount = new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Decimal,
                        required = true,
                    },
                    value = JToken.FromObject(text),
                },
            };

            object? result = NSGetterEvaluator.Evaluate(
                ReturnFunction(DeclaredConstructorPointer(
                    PartType(),
                    "ctor-amount",
                    new[]
                    {
                        new DeclaredConstructorArgument { name = "Amount", valuePointer = amount },
                    },
                    Array.Empty<FunctionClassConstructorField>())),
                ctx);

            JToken recorded = RequireConstructedRoot(client, ctx, result).constructorArgs!["__arg_0__"]!;
            Assert.AreEqual(JTokenType.String, recorded.Type);
            Assert.AreEqual(text, recorded.Value<string>());
            Assert.AreEqual(text, NeoClient.StoredDecimalArgument(recorded));
        }

        [Test]
        public void ConstructorRecords_CollectionElementTypeDistinguishesOverloads()
        {
            ProjectData data = BuildProjectData();
            AddOverload(data, "ctor-list-int", "A", ListArgument("A", MemberKind.Int));
            AddOverload(data, "ctor-list-string", "B", ListArgument("B", MemberKind.String));

            // `Foo(List<int> A)` and `Foo(List<string> B)` generate two
            // distinct C# constructors, so the push side accepts them. A
            // signature key that stops at the outer MemberKind collapses both
            // to "List" and rejects the whole project at load.
            Assert.DoesNotThrow(() => NeoTestSaveStack.ClientFromSchema(data));
        }

        [Test]
        public void ConstructorRecords_DictionaryValueTypeDistinguishesOverloads()
        {
            ProjectData data = BuildProjectData();
            AddOverload(
                data,
                "ctor-map-part",
                "A",
                DictionaryArgument("A", ClassType("part-class")));
            AddOverload(
                data,
                "ctor-map-sub",
                "B",
                DictionaryArgument("B", ClassType("sub-class")));

            Assert.DoesNotThrow(() => NeoTestSaveStack.ClientFromSchema(data));
        }

        [Test]
        public void ConstructorRecords_TypeArgumentsDistinguishOverloads()
        {
            ProjectData data = BuildProjectData();
            AddOverload(
                data,
                "ctor-box-int",
                "A",
                ClosedGenericArgument("A", MemberKind.Int));
            AddOverload(
                data,
                "ctor-box-string",
                "B",
                ClosedGenericArgument("B", MemberKind.String));

            Assert.DoesNotThrow(() => NeoTestSaveStack.ClientFromSchema(data));
        }

        [Test]
        public void ConstructorRecords_IdenticalCollectionOverloadsAreStillRejected()
        {
            ProjectData data = BuildProjectData();
            AddOverload(data, "ctor-list-a", "A", ListArgument("A", MemberKind.Int));
            AddOverload(data, "ctor-list-b", "B", ListArgument("B", MemberKind.Int));

            // The recursion must not become a blanket accept: two `List<int>`
            // parameters differing only by name are still one C# signature.
            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    NeoTestSaveStack.ClientFromSchema(data))!;

            StringAssert.Contains("same positional signature", error.Message);
        }

        // -------------------------------------------------------------------
        // Literal materialization of a computed default.
        // -------------------------------------------------------------------

        [Test]
        public void MemberValueFactory_InitBackedDefaultFailsClosed()
        {
            var member = new StringMember
            {
                id = "computed-member",
                projectId = ProjectId,
                name = "Computed",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase
                {
                    init = new InitializerBody { code = "Compute()" },
                },
            };

            // Without this guard a literal read of an initializer default
            // would read back as null.
            InvalidOperationException error =
                Assert.Throws<InvalidOperationException>(() =>
                    MemberValueFactory.CreateFromDefault(
                        member,
                        "__neo_default:computed-member",
                        "x",
                        "x"))!;

            StringAssert.Contains("computed default", error.Message);
            StringAssert.Contains("Computed", error.Message);
        }

        // -------------------------------------------------------------------
        // Value-container union.
        // -------------------------------------------------------------------

        [Test]
        public void MemberDefault_CarryingBothValueAndInitIsRejected()
        {
            const string json = @"{
  'id':'member-both','projectId':'ctor-project','name':'Both','kind':3,
  'requirement':1,
  'defaultValue':{'value':'literal','init':{'code':'Compute()'}},
  'createdAt':'x','updatedAt':'x'
}";
            Newtonsoft.Json.JsonSerializationException error =
                Assert.Throws<Newtonsoft.Json.JsonSerializationException>(() =>
                    Newtonsoft.Json.JsonConvert.DeserializeObject<JsonMember>(
                        json.Replace('\'', '"')))!;

            StringAssert.Contains("both 'value' and 'init'", error.Message);
        }

        [Test]
        public void InitBackedDefault_WithoutCompiledBodyFailsClosed()
        {
            ProjectData data = BuildProjectData();
            ((StringMember)data.members["part-tag"]).defaultValue =
                new StringMemberValueBase
                {
                    init = new InitializerBody { code = "InitTag()" },
                };
            NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NSGetterRuntimeError error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    ReturnFunction(PartConstructorPointer(null)),
                    new NSGetterEvaluator.Context(client, null, null)))!;

            StringAssert.Contains("no compiled body", error.Message);
            StringAssert.Contains("Run `neo pull` and `neo export`.", error.Message);
        }

        // -------------------------------------------------------------------
        // Assertion helpers.
        // -------------------------------------------------------------------

        private static ObjectMemberValue RequireConstructedRoot(
            NeoClient client,
            NSGetterEvaluator.Context ctx,
            object? result)
        {
            Assert.IsNotNull(result);
            string? valueId = NSGetterEvaluator.FindRowIdByReference(result, ctx);
            Assert.IsNotNull(valueId, "Constructed value has no backing row.");
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                valueId!,
                out ObjectMemberValue? row));
            return row!;
        }

        private static string? ReadString(
            NeoClient client,
            ObjectMemberValue root,
            string schemaKey)
        {
            Assert.IsTrue(
                root.value!.TryGetValue(schemaKey, out string childId),
                $"Constructed row has no '{schemaKey}'. Keys: {string.Join(",", root.value.Keys)}");
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                childId,
                out StringMemberValue? child));
            return child!.value;
        }

        private static string[]? ReadArray(
            NeoClient client,
            ObjectMemberValue root,
            string schemaKey)
        {
            Assert.IsTrue(
                root.value!.TryGetValue(schemaKey, out string childId),
                $"Constructed row has no '{schemaKey}'. Keys: {string.Join(",", root.value.Keys)}");
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                childId,
                out ArrayMemberValue? child));
            return child!.value;
        }

        private static Dictionary<string, string>? ReadObject(
            NeoClient client,
            ObjectMemberValue root,
            string schemaKey)
        {
            Assert.IsTrue(
                root.value!.TryGetValue(schemaKey, out string childId),
                $"Constructed row has no '{schemaKey}'. Keys: {string.Join(",", root.value.Keys)}");
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                childId,
                out ObjectMemberValue? child));
            return child!.value;
        }

        private static string? ReadStringRow(NeoClient client, string valueId)
        {
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                valueId,
                out StringMemberValue? row),
                $"No string row '{valueId}'.");
            return row!.value;
        }

        /// <summary>
        /// Stands in for a generated Class wrapper inside a supplied
        /// collection: the seam resolves such an entry through
        /// <see cref="INeoValueReference"/>, which is the one thing every
        /// generated wrapper is.
        /// </summary>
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

        private static double? ReadNumber(
            NeoClient client,
            ObjectMemberValue root,
            string schemaKey)
        {
            Assert.IsTrue(
                root.value!.TryGetValue(schemaKey, out string childId),
                $"Constructed row has no '{schemaKey}'.");
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                childId,
                out NumberMemberValue? child));
            return child!.value;
        }

        // -------------------------------------------------------------------
        // IR builders.
        // -------------------------------------------------------------------

        private static FunctionWithReturnType ReturnFunction(Pointer pointer)
        {
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = PartType(),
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

        private static ClassTypeInfo PartType() => ClassType("part-class");

        private static ClassTypeInfo ClassType(string classId)
        {
            return new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = classId,
            };
        }

        private static FunctionPointer PartConstructorPointer(
            string? constructorId,
            Pointer? prefix = null,
            params FunctionClassConstructorField[] fields)
        {
            var args = new List<DeclaredConstructorArgument>();
            if (prefix is not null)
            {
                args.Add(new DeclaredConstructorArgument
                {
                    name = "Prefix",
                    valuePointer = prefix,
                });
            }
            return DeclaredConstructorPointer(
                PartType(),
                constructorId,
                args.ToArray(),
                fields);
        }

        private static FunctionPointer SubConstructorPointer(Pointer suffix)
        {
            return DeclaredConstructorPointer(
                ClassType("sub-class"),
                "ctor-sub",
                new[]
                {
                    new DeclaredConstructorArgument
                    {
                        name = "Suffix",
                        valuePointer = suffix,
                    },
                },
                Array.Empty<FunctionClassConstructorField>());
        }

        private static FunctionPointer BoomConstructorPointer(
            params FunctionClassConstructorField[] fields)
        {
            return DeclaredConstructorPointer(
                ClassType("boom-class"),
                null,
                Array.Empty<DeclaredConstructorArgument>(),
                fields);
        }

        private static FunctionPointer CycleConstructorPointer()
        {
            return DeclaredConstructorPointer(
                ClassType("cycle-class"),
                null,
                Array.Empty<DeclaredConstructorArgument>(),
                Array.Empty<FunctionClassConstructorField>());
        }

        private static FunctionPointer DeclaredConstructorPointer(
            ClassTypeInfo schemaClassInfo,
            string? constructorId,
            DeclaredConstructorArgument[] args,
            FunctionClassConstructorField[] fields)
        {
            return new FunctionPointer
            {
                type = PointerKind.Function,
                function = new DeclaredConstructorFunction
                {
                    type = FunctionKind.DeclaredConstructor,
                    info = new DeclaredConstructorInfo
                    {
                        schemaClassInfo = schemaClassInfo,
                        constructorId = constructorId,
                        args = args,
                        fields = fields,
                    },
                },
            };
        }

        private static FunctionClassConstructorField LabelField(Pointer value)
        {
            return new FunctionClassConstructorField
            {
                schemaKey = "Label",
                memberId = "part-label",
                valuePointer = value,
            };
        }

        private static FunctionClassConstructorField TagField(Pointer value)
        {
            return new FunctionClassConstructorField
            {
                schemaKey = "Tag",
                memberId = "part-tag",
                valuePointer = value,
            };
        }

        // -------------------------------------------------------------------
        // Overload-signature builders (§6.1.1).
        // -------------------------------------------------------------------

        private static FunctionArgumentTypeInfo ListArgument(
            string name,
            MemberKind entryKind)
        {
            return new FunctionArgumentTypeInfo
            {
                name = name,
                type = MemberKind.List,
                required = true,
                entryTypeInfo = new PrimitiveTypeInfo
                {
                    type = entryKind,
                    required = true,
                },
            };
        }

        private static FunctionArgumentTypeInfo DictionaryArgument(
            string name,
            TypeInfo entryTypeInfo)
        {
            return new FunctionArgumentTypeInfo
            {
                name = name,
                type = MemberKind.Dictionary,
                required = true,
                entryTypeInfo = entryTypeInfo,
            };
        }

        private static FunctionArgumentTypeInfo ClosedGenericArgument(
            string name,
            MemberKind typeArgumentKind)
        {
            return new FunctionArgumentTypeInfo
            {
                name = name,
                type = MemberKind.Class,
                required = true,
                classId = "part-class",
                typeArguments = new Dictionary<string, TypeInfo>
                {
                    ["T"] = new PrimitiveTypeInfo
                    {
                        type = typeArgumentKind,
                        required = true,
                    },
                },
            };
        }

        /// <summary>
        /// Registers one more constructor on <c>part-class</c> whose body just
        /// writes a constant, so the test's only variable is the parameter's
        /// declared type.
        /// </summary>
        private static void AddOverload(
            ProjectData data,
            string constructorId,
            string parameterName,
            FunctionArgumentTypeInfo argument)
        {
            var record = new ConstructorRecord
            {
                id = constructorId,
                projectId = ProjectId,
                classId = "part-class",
                argumentTypes = new[] { argument },
                code = "// hand-built",
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        EnvelopeParameter("__this__", PartType()),
                        EnvelopeParameter("__root__", ClassType("root-class")),
                        EnvelopeParameter("__arg_0__", argument),
                    },
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                    instructions = new Instruction[]
                    {
                        LabelAssignment(StringPointer(parameterName)),
                    },
                },
                createdAt = "x",
                updatedAt = "x",
            };
            data.constructors[record.id] = record;
            var ids = new List<string>(
                data.classes["part-class"].constructorIds
                    ?? Array.Empty<string>())
            {
                record.id,
            };
            data.classes["part-class"].constructorIds = ids.ToArray();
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

        private static VariablePointer ArgumentPointer(int index)
        {
            return new VariablePointer
            {
                type = PointerKind.Variable,
                variableId = $"__arg_{index}__",
            };
        }

        private static VariablePointer ThisPointer()
        {
            return new VariablePointer
            {
                type = PointerKind.Variable,
                variableId = "__this__",
            };
        }

        private static KeyOfPointer ThisFieldPointer(string schemaKey)
        {
            return new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf
                {
                    pointer = ThisPointer(),
                    key = StringPointer(schemaKey),
                },
            };
        }

        private static AssignInstruction ThisFieldAssignment(
            string schemaKey,
            Pointer value)
        {
            return new AssignInstruction
            {
                type = InstructionKind.Assign,
                target = new WriteTarget
                {
                    pointer = ThisFieldPointer(schemaKey),
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    },
                    writability = WritabilityKind.Session,
                },
                operatorValue = "=",
                pointer = value,
            };
        }

        private static AssignInstruction LabelAssignment(Pointer value) =>
            ThisFieldAssignment("Label", value);

        /// <summary>
        /// A compiled getter with no parameters of its own — the shape an
        /// <c>init</c> body has, since an initializer reads no instance.
        /// </summary>
        private static FunctionWithReturnType InitializerGetter(
            TypeInfo returnType,
            params Instruction[] instructions)
        {
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = returnType,
                instructions = instructions,
            };
        }

        private static FunctionWithReturnType ConstructorAction(
            int argumentCount,
            params Instruction[] instructions)
        {
            var parameters = new List<Variable>(argumentCount + 2)
            {
                EnvelopeParameter("__this__", PartType()),
                EnvelopeParameter("__root__", ClassType("root-class")),
            };
            for (int i = 0; i < argumentCount; i++)
            {
                parameters.Add(EnvelopeParameter(
                    $"__arg_{i}__",
                    new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    }));
            }
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = parameters.ToArray(),
                // A constructor body is void; `this` is the product.
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.Null,
                    required = true,
                },
                instructions = instructions,
            };
        }

        /// <summary>
        /// A compiled base-clause getter — an argument expression or an
        /// initializer-block entry. Both run in the DECLARING constructor's
        /// parameter envelope, so the parameter list mirrors that constructor's
        /// rather than the base's.
        /// </summary>
        private static FunctionWithReturnType BaseClauseGetter(
            string classId,
            int argumentCount,
            Pointer result)
        {
            var parameters = new List<Variable>(argumentCount + 2)
            {
                EnvelopeParameter("__this__", ClassType(classId)),
                EnvelopeParameter("__root__", ClassType("root-class")),
            };
            for (int i = 0; i < argumentCount; i++)
            {
                parameters.Add(EnvelopeParameter(
                    $"__arg_{i}__",
                    new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    }));
            }
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = parameters.ToArray(),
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
                        pointer = result,
                    },
                },
            };
        }

        private static Variable EnvelopeParameter(string id, TypeInfo typeInfo)
        {
            return new Variable
            {
                id = id,
                typeInfo = typeInfo,
                pointer = new VariablePointer
                {
                    type = PointerKind.Variable,
                    variableId = id,
                },
            };
        }

        private static FunctionArgumentTypeInfo StringArgument(string name)
        {
            return new FunctionArgumentTypeInfo
            {
                name = name,
                type = MemberKind.String,
                required = true,
            };
        }

        private static ConstructorRecord ConstructorFor(
            string id,
            string classId,
            FunctionArgumentTypeInfo[] argumentTypes,
            params Instruction[] instructions)
        {
            return new ConstructorRecord
            {
                id = id,
                projectId = ProjectId,
                classId = classId,
                argumentTypes = argumentTypes,
                code = "// hand-built",
                action = ConstructorAction(argumentTypes.Length, instructions),
                createdAt = "x",
                updatedAt = "x",
            };
        }

        // -------------------------------------------------------------------
        // Schema.
        // -------------------------------------------------------------------

        private static NeoClient BuildClient()
        {
            return NeoTestSaveStack.ClientFromSchema(BuildProjectData());
        }

        private static ProjectData BuildProjectData()
        {
            var rootClass = new NeoSchemaClass
            {
                id = "root-class",
                projectId = ProjectId,
                name = "Root",
                schema = new Dictionary<string, string>(),
            };
            var partClass = new NeoSchemaClass
            {
                id = "part-class",
                projectId = ProjectId,
                name = "Part",
                schema = new Dictionary<string, string>
                {
                    ["Label"] = "part-label",
                    ["Tag"] = "part-tag",
                    ["Level"] = "part-level",
                },
                constructorIds = new[] { "ctor-part", "ctor-part-throw" },
            };
            var subClass = new NeoSchemaClass
            {
                id = "sub-class",
                projectId = ProjectId,
                name = "Sub",
                extendsClassId = partClass.id,
                schema = new Dictionary<string, string>
                {
                    ["Extra"] = "sub-extra",
                },
                constructorIds = new[] { "ctor-sub", "ctor-sub-reads-this" },
            };
            var boomClass = new NeoSchemaClass
            {
                id = "boom-class",
                projectId = ProjectId,
                name = "Boom",
                schema = new Dictionary<string, string>
                {
                    ["Bad"] = "boom-bad",
                },
            };
            var cycleClass = new NeoSchemaClass
            {
                id = "cycle-class",
                projectId = ProjectId,
                name = "Cycle",
                schema = new Dictionary<string, string>
                {
                    ["Self"] = "cycle-self",
                },
            };
            // P49 §1.1 — `class Gear(string Bar)`. The parameter list is on the
            // header, so the constructor record is reached through
            // `requiredConstructorId` and `constructorIds` stays empty: a
            // required constructor is the class's only way in (§1.3).
            var gearClass = new NeoSchemaClass
            {
                id = "gear-class",
                projectId = ProjectId,
                name = "Gear",
                schema = new Dictionary<string, string>
                {
                    ["Label"] = "gear-label",
                    ["Tag"] = "gear-tag",
                    // P49 §4.4 — the optional members a generated constructor
                    // appends after its declared parameters. Every one of them
                    // is a kind whose stored payload is NOT the value the
                    // caller hands over, which is what makes the seam's
                    // marshalling observable.
                    ["Parts"] = "gear-parts",
                    ["Mode"] = "gear-mode",
                    ["Slots"] = "gear-slots",
                    ["Links"] = "gear-links",
                },
                requiredConstructorId = "ctor-gear",
            };
            var cogClass = new NeoSchemaClass
            {
                id = "cog-class",
                projectId = ProjectId,
                name = "Cog",
                extendsClassId = gearClass.id,
                schema = new Dictionary<string, string>(),
                requiredConstructorId = "ctor-cog",
            };

            var rootAssets = RootMember("root-assets", "Assets", NeoMemberStorage.Immutable, "value-assets");
            var rootSave = RootMember("root-save", "Save", NeoMemberStorage.Save, "value-save");
            var rootSession = RootMember("root-session", "Session", NeoMemberStorage.Session, "value-session");

            var partLabel = new StringMember
            {
                id = "part-label",
                projectId = ProjectId,
                name = "Label",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase { value = "base" },
            };
            // P43 §8's open decision, resolved: an OPTIONAL member with an
            // initializer materializes at construction.
            var partTag = new StringMember
            {
                id = "part-tag",
                projectId = ProjectId,
                name = "Tag",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Optional,
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase
                {
                    init = new InitializerBody
                    {
                        code = "InitTag()",
                        compiled = InitializerGetter(
                            new PrimitiveTypeInfo
                            {
                                type = MemberKind.String,
                                required = true,
                            },
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = StringPointer("init-tag"),
                            }),
                    },
                },
            };
            var partLevel = new IntMember
            {
                id = "part-level",
                projectId = ProjectId,
                name = "Level",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 1 },
            };
            var subExtra = new StringMember
            {
                id = "sub-extra",
                projectId = ProjectId,
                name = "Extra",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase { value = "extra" },
            };
            var boomBad = new StringMember
            {
                id = "boom-bad",
                projectId = ProjectId,
                name = "Bad",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase
                {
                    init = new InitializerBody
                    {
                        code = "Explode()",
                        compiled = InitializerGetter(
                            new PrimitiveTypeInfo
                            {
                                type = MemberKind.String,
                                required = true,
                            },
                            new ThrowInstruction
                            {
                                type = InstructionKind.Throw,
                                pointer = StringPointer("initializer exploded"),
                            }),
                    },
                },
            };
            var gearLabel = new StringMember
            {
                id = "gear-label",
                projectId = ProjectId,
                name = "Label",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase { value = "base" },
            };
            var gearTag = new StringMember
            {
                id = "gear-tag",
                projectId = ProjectId,
                name = "Tag",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Optional,
                Format = NeoStringFormatKind.Plain,
                defaultValue = new StringMemberValueBase
                {
                    init = new InitializerBody
                    {
                        code = "InitTag()",
                        compiled = InitializerGetter(
                            new PrimitiveTypeInfo
                            {
                                type = MemberKind.String,
                                required = true,
                            },
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = StringPointer("init-tag"),
                            }),
                    },
                },
            };
            // Optional, default-less collection/selection members: absent
            // unless the call site supplies them, so a test that reads one back
            // is reading exactly what the seam marshalled.
            var gearPartEntry = new StringMember
            {
                id = "gear-part-entry",
                projectId = ProjectId,
                name = "Part",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
            };
            var gearParts = new ListMember
            {
                id = "gear-parts",
                projectId = ProjectId,
                name = "Parts",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Optional,
                entryMemberId = gearPartEntry.id,
            };
            var gearMode = new EnumMember
            {
                id = "gear-mode",
                projectId = ProjectId,
                name = "Mode",
                kind = MemberKind.Enum,
                Requirement = NeoMemberRequirementKind.Optional,
                enumId = "gear-mode-enum",
                Selection = NeoMemberSelectionKind.Single,
            };
            var gearSlotEntry = new StringMember
            {
                id = "gear-slot-entry",
                projectId = ProjectId,
                name = "Slot",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                Format = NeoStringFormatKind.Plain,
            };
            var gearSlots = new DictionaryMember
            {
                id = "gear-slots",
                projectId = ProjectId,
                name = "Slots",
                kind = MemberKind.Dictionary,
                Requirement = NeoMemberRequirementKind.Optional,
                entryMemberId = gearSlotEntry.id,
                KeyKind = NeoDictionaryKeyKind.String,
            };
            var gearLinkEntry = new ClassMember
            {
                id = "gear-link-entry",
                projectId = ProjectId,
                name = "Link",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                DeclaredClassId = partClass.id,
            };
            var gearLinks = new ListMember
            {
                id = "gear-links",
                projectId = ProjectId,
                name = "Links",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Optional,
                entryMemberId = gearLinkEntry.id,
            };
            var cycleSelf = new ClassMember
            {
                id = "cycle-self",
                projectId = ProjectId,
                name = "Self",
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                DeclaredClassId = cycleClass.id,
                defaultValue = new ObjectMemberValueBase
                {
                    init = new InitializerBody
                    {
                        code = "new()",
                        compiled = InitializerGetter(
                            ClassType("cycle-class"),
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = CycleConstructorPointer(),
                            }),
                    },
                },
            };

            ConstructorRecord partConstructor = ConstructorFor(
                "ctor-part",
                partClass.id,
                new[] { StringArgument("Prefix") },
                LabelAssignment(ArgumentPointer(0)));

            // `: base(Prefix: Suffix)` — the derived body then copies what the
            // base wrote, which is what makes the ordering observable.
            ConstructorRecord subConstructor = ConstructorFor(
                "ctor-sub",
                subClass.id,
                new[] { StringArgument("Suffix") },
                ThisFieldAssignment("Extra", ThisFieldPointer("Label")));
            subConstructor.baseArguments = new[]
            {
                new ConstructorBaseArgument { name = "Prefix", code = "Suffix" },
            };
            subConstructor.compiledBaseArguments = new[]
            {
                new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        EnvelopeParameter("__this__", ClassType("sub-class")),
                        EnvelopeParameter("__root__", ClassType("root-class")),
                        EnvelopeParameter(
                            "__arg_0__",
                            new PrimitiveTypeInfo
                            {
                                type = MemberKind.String,
                                required = true,
                            }),
                    },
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
                            pointer = ArgumentPointer(0),
                        },
                    },
                },
            };

            // A body that throws outright — the observable seam for two
            // separate guarantees: the call site's initializer block has NOT
            // run yet when the body fails, and the rows step 1 already
            // published are reclaimed rather than stranded.
            ConstructorRecord throwingConstructor = ConstructorFor(
                "ctor-part-throw",
                partClass.id,
                Array.Empty<FunctionArgumentTypeInfo>(),
                new ThrowInstruction
                {
                    type = InstructionKind.Throw,
                    pointer = StringPointer("body boom"),
                });

            // `Sub() : base(Prefix: this.Tag)` — a base argument reading the
            // instance the member initializers just built.
            ConstructorRecord subReadsThisConstructor = ConstructorFor(
                "ctor-sub-reads-this",
                subClass.id,
                Array.Empty<FunctionArgumentTypeInfo>(),
                ThisFieldAssignment("Extra", StringPointer("extra")));
            subReadsThisConstructor.baseArguments = new[]
            {
                new ConstructorBaseArgument { name = "Prefix", code = "this.Tag" },
            };
            subReadsThisConstructor.compiledBaseArguments = new[]
            {
                new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        EnvelopeParameter("__this__", ClassType("sub-class")),
                        EnvelopeParameter("__root__", ClassType("root-class")),
                    },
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
                            pointer = ThisFieldPointer("Tag"),
                        },
                    },
                },
            };

            // `class Gear(string Bar) { … }` — the header parameter list is the
            // whole construction contract, and the body assigns from it.
            ConstructorRecord gearConstructor = ConstructorFor(
                "ctor-gear",
                gearClass.id,
                new[] { StringArgument("Bar") },
                LabelAssignment(ArgumentPointer(0)));

            // `class Cog(string Seed) : Gear(Seed) { Tag = "from-base-clause" }`
            // — a base clause carrying both halves of a construction
            // expression. The body is empty on purpose: everything the tests
            // read back then comes from the clause and the call site alone.
            ConstructorRecord cogConstructor = ConstructorFor(
                "ctor-cog",
                cogClass.id,
                new[] { StringArgument("Seed") });
            cogConstructor.baseArguments = new[]
            {
                new ConstructorBaseArgument { name = "Bar", code = "Seed" },
            };
            cogConstructor.compiledBaseArguments = new[]
            {
                BaseClauseGetter(cogClass.id, 1, ArgumentPointer(0)),
            };
            cogConstructor.baseInitializerFields = new[]
            {
                new ConstructorBaseInitializerField
                {
                    name = "Tag",
                    code = "\"from-base-clause\"",
                },
            };
            cogConstructor.compiledBaseInitializerFields = new[]
            {
                BaseClauseGetter(
                    cogClass.id,
                    1,
                    StringPointer("from-base-clause")),
            };

            return new ProjectData
            {
                project = new Project
                {
                    id = ProjectId,
                    name = "Constructor Tests",
                    rootAssetsMemberId = rootAssets.id,
                    rootSaveFileMemberId = rootSave.id,
                    rootSessionMemberId = rootSession.id,
                },
                members = new Dictionary<string, JsonMember>
                {
                    [rootAssets.id] = rootAssets,
                    [rootSave.id] = rootSave,
                    [rootSession.id] = rootSession,
                    [partLabel.id] = partLabel,
                    [partTag.id] = partTag,
                    [partLevel.id] = partLevel,
                    [subExtra.id] = subExtra,
                    [boomBad.id] = boomBad,
                    [cycleSelf.id] = cycleSelf,
                    [gearLabel.id] = gearLabel,
                    [gearTag.id] = gearTag,
                    [gearParts.id] = gearParts,
                    [gearPartEntry.id] = gearPartEntry,
                    [gearMode.id] = gearMode,
                    [gearSlots.id] = gearSlots,
                    [gearSlotEntry.id] = gearSlotEntry,
                    [gearLinks.id] = gearLinks,
                    [gearLinkEntry.id] = gearLinkEntry,
                },
                values = new Dictionary<string, MemberValue>
                {
                    ["value-assets"] = ObjectValue("value-assets", rootClass.id),
                    ["value-save"] = ObjectValue("value-save", rootClass.id),
                    ["value-session"] = ObjectValue("value-session", rootClass.id),
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [partClass.id] = partClass,
                    [subClass.id] = subClass,
                    [boomClass.id] = boomClass,
                    [cycleClass.id] = cycleClass,
                    [gearClass.id] = gearClass,
                    [cogClass.id] = cogClass,
                },
                constructors = new Dictionary<string, ConstructorRecord>
                {
                    [partConstructor.id] = partConstructor,
                    [subConstructor.id] = subConstructor,
                    [throwingConstructor.id] = throwingConstructor,
                    [subReadsThisConstructor.id] = subReadsThisConstructor,
                    [gearConstructor.id] = gearConstructor,
                    [cogConstructor.id] = cogConstructor,
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>
                {
                    ["gear-mode-enum"] = new NeoCompose.Runtime.Json.Enum
                    {
                        id = "gear-mode-enum",
                        projectId = ProjectId,
                        name = "GearMode",
                        options = new Dictionary<string, EnumOption>
                        {
                            ["option-fast"] = new EnumOption { text = "Fast" },
                            ["option-slow"] = new EnumOption { text = "Slow" },
                        },
                        optionKeyOrder = new List<string>
                        {
                            "option-fast",
                            "option-slow",
                        },
                    },
                },
            }.WithUserRoot();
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
                projectId = ProjectId,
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
    }
}
