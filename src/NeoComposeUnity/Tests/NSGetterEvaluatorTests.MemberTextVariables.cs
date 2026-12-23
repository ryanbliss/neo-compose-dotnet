// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Tests
{
    /// <summary>
    /// P128: a Localized member string reads with its text's tokens filled
    /// from the member's variables, with <c>this</c> bound to the instance
    /// that owns the string.
    /// </summary>
    public partial class NSGetterEvaluatorTests
    {
        [Test]
        public void MemberTextVariables_ReadThroughEveryPath()
        {
            using var client = MemberTemplateClient(out ClassMember assets);
            var root = AssetsRoot();

            Assert.AreEqual("Hi Lotus, score 7.", EvaluateString(client, KeyOf(root, "Greeting")), "field read");
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            Assert.AreEqual("Hi Lotus, score 7.", node.Get<NeoMemberString>("Greeting").Text, "member wrapper");
            var motto = new StaticMemberPointer { type = PointerKind.StaticMember, memberId = "m-template-motto" };
            Assert.AreEqual("Motto 7", EvaluateString(client, motto), "a static reads root");
        }

        [Test]
        public void MemberTextVariables_DetachedDefaultReadsItsInstance()
        {
            using var client = MemberTemplateClient(out _);
            Assert.AreEqual("Card Fern", EvaluateString(client, KeyOf(NewCard(), "Caption")));
        }

        [Test]
        public void MemberTextVariables_TextWithoutTokensKeepsItsParse()
        {
            using var client = MemberTemplateClient(out _);
            Assert.IsTrue(client.TryGetMember("m-template-name", out Member? name));
            Assert.IsTrue(client.TryGetMember("m-node-label", out Member? label));

            Assert.AreEqual("Lotus", EvaluateString(client, KeyOf(AssetsRoot(), "Name")));
            Assert.IsNull(((StringMember)name!).textVariables, "a member without variables has nowhere to keep a parse");

            // Label's French text has none of its tokens.
            client.Localization.SetLocale("fr");
            Assert.AreEqual("Etiquette", EvaluateString(client, KeyOf(AssetsRoot(), "Tree", "Label")));
            NeoTextMemo memo = ((StringMember)label!).textVariables!.memos!["text-label"];
            Assert.AreEqual(client.Localization.Revision, memo.revision, "the member's variables keep that parse");
            Assert.AreEqual("Etiquette", EvaluateString(client, KeyOf(AssetsRoot(), "Tree", "Label")));
            Assert.AreSame(memo, ((StringMember)label).textVariables!.memos!["text-label"], "a second read reuses it");
            client.Localization.SetLocale("en-US");
            Assert.AreEqual("Label Leaf", EvaluateString(client, KeyOf(AssetsRoot(), "Tree", "Label")));
        }

        [Test]
        public void MemberTextVariables_TokenTheMemberDoesNotDeclareFails()
        {
            using var client = MemberTemplateClient(out _);
            Assert.IsTrue(client.Localization.TryAddLoadedLocale(LocaleFile("project-member-templates", "en-US", new Dictionary<string, string?>
            {
                ["text-title"] = "Title {{neo-var:v-gone}}",
            })));

            var error = Assert.Catch<NSGetterRuntimeError>(() => EvaluateString(client, KeyOf(AssetsRoot(), "Title")));
            StringAssert.Contains("Text 'text-title' on member 'Title' references missing text variable 'v-gone'.", error!.Message);
        }

        [Test]
        public void MemberTextVariables_PlainRichTextFillsItsLiteral()
        {
            using var client = MemberTemplateClient(out ClassMember assets, configure: data =>
            {
                var note = StringMember("m-template-note", "Note");
                note.Format = NeoStringFormatKind.Plain;
                note.textVariables = TextVariables(CompiledVariable("v-name", KeyOf(ThisPointer(), "Name"), StringType));
                var tag = StringMember("m-template-tag", "Tag");
                tag.Format = NeoStringFormatKind.Plain;
                data.members[note.id] = note;
                data.members[tag.id] = tag;
                data.classes["class-template"].schema["Note"] = note.id;
                data.classes["class-template"].schema["Tag"] = tag.id;
                data.values["v-template-note"] = StringValue("v-template-note", "<b>Hi</b> {{neo-var:v-name}}");
                data.values["v-template-tag"] = StringValue("v-template-tag", "{{neo-var:v-name}}");
                ((ObjectMemberValue)data.values["v-template-root"]).value!["Note"] = "v-template-note";
                ((ObjectMemberValue)data.values["v-template-root"]).value!["Tag"] = "v-template-tag";
            });

            Assert.AreEqual("<b>Hi</b> Lotus", EvaluateString(client, KeyOf(AssetsRoot(), "Note")), "field read");
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            Assert.AreEqual("<b>Hi</b> Lotus", node.Get<NeoMemberString>("Note").Text, "member wrapper");
            Assert.AreEqual("{{neo-var:v-name}}", EvaluateString(client, KeyOf(AssetsRoot(), "Tag")), "a Plain member without variables reads its literal");
        }

        [Test]
        public void MemberTextVariables_OverrideInheritsItsBasesVariables()
        {
            // Override rows as the export writes them: sparse, naming their base.
            using var client = MemberTemplateClient(out _, configure: data =>
            {
                foreach (string json in new[]
                {
                    "{'id':'m-greeting-inherits','name':'Greeting','kind':" + (int)MemberKind.String + ",'extendsMemberId':'m-template-greeting'}",
                    "{'id':'m-label-inherits','name':'Label','kind':" + (int)MemberKind.String + ",'extendsMemberId':'m-node-label'}",
                    "{'id':'m-greeting-own','name':'Greeting','kind':" + (int)MemberKind.String + ",'extendsMemberId':'m-template-greeting'," +
                        "'textVariables':{'v-name':" + JsonConvert.SerializeObject(CompiledVariable("v-name", KeyOf(ThisPointer(), "Name"), StringType)) + "}}",
                })
                {
                    var member = JsonConvert.DeserializeObject<NeoCompose.Runtime.Json.Member>(json)!;
                    data.members[member.id] = member;
                }
            });
            Assert.IsTrue(client.TryGetMember("m-template-greeting", out Member? greeting));
            Assert.IsTrue(client.TryGetMember("m-greeting-inherits", out Member? inherits));
            Assert.IsTrue(client.TryGetMember("m-greeting-own", out Member? own));
            var row = (StringMemberValue)client.values["v-template-greeting"];
            var root = new NSGetterEvaluator.RowReference("v-template-root", NeoValueOwnership.Asset, "class-template");
            var ctx = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null, valueOwnership: NeoValueOwnership.Asset);

            Assert.AreSame(((StringMember)greeting!).textVariables, ((StringMember)inherits!).textVariables);
            Assert.AreEqual("Hi Lotus, score 7.", ResolveFor(root, row, (StringMember)inherits, ctx));
            var error = Assert.Catch<NSGetterRuntimeError>(() =>
                ResolveFor(root, row, (StringMember)own!, ctx));
            StringAssert.Contains("references missing text variable 'v-score'", error!.Message, "an override's own table replaces its base's");

            // Two instances read Label's one row through an override. Each fills and keeps its own text.
            Assert.IsTrue(client.TryGetMember("m-label-inherits", out Member? labelOverride));
            var shared = (StringMemberValue)client.values["v-node-label-shared"];
            var leaf = new NSGetterEvaluator.RowReference("v-node-leaf", NeoValueOwnership.Asset, "class-node");
            var middle = new NSGetterEvaluator.RowReference("v-node-middle", NeoValueOwnership.Asset, "class-node");
            for (int i = 0; i < 2; i++)
            {
                Assert.AreEqual("Label Leaf", ResolveFor(leaf, shared, (StringMember)labelOverride!, ctx), $"leaf, read {i}");
                Assert.AreEqual("Label Middle", ResolveFor(middle, shared, (StringMember)labelOverride, ctx), $"middle, read {i}");
            }
        }

        // A field read names the instance it read the row from. A test that
        // resolves a row directly names it the same way.
        private static string? ResolveFor(
            NSGetterEvaluator.RowReference receiver,
            StringMemberValue row,
            StringMember member,
            NSGetterEvaluator.Context ctx)
        {
            ctx.client.textReceiver = receiver;
            ctx.client.textReceiverArmed = true;
            try
            {
                return NSGetterEvaluator.ResolveStringValue(row, member, ctx, NeoValueOwnership.Asset);
            }
            finally
            {
                ctx.client.textReceiverArmed = false;
            }
        }

        [Test]
        public void MemberTextVariables_NullValueReadsAsEmptyText()
        {
            using var client = MemberTemplateClient(out _);

            Assert.AreEqual("[]", EvaluateString(client, KeyOf(AssetsRoot(), "Empty")));
        }

        [Test]
        public void MemberTextVariables_ThrowingVariableNamesItsTextAndVariable()
        {
            using var client = MemberTemplateClient(out _);

            var error = Assert.Catch<NSGetterRuntimeError>(() => EvaluateString(client, KeyOf(AssetsRoot(), "Broken")));
            StringAssert.Contains("Text variable 'v-broken' in text 'text-broken' on member 'Broken'", error!.Message);
            Assert.AreEqual(NeoErrorContract.NeoNullReferenceError, error.Payload.ClassId, "the failure keeps its error class");
        }

        [Test]
        public void MemberTextVariables_AFailureInsideNestedTextsRunsEachTextOnce()
        {
            // Line reads "{this.Up.Line}>" down a chain of instances. The
            // last one's Line force-unwraps its null Nick.
            const int depth = 12;
            using var client = MemberTemplateClient(out _, configure: data =>
            {
                var nick = StringMember("m-deep-nick", "Nick");
                nick.Format = NeoStringFormatKind.Plain;
                nick.DeclaredRequirement = NeoMemberRequirementKind.Optional;
                var up = ClassMember("m-deep-up", "Up", "class-deep");
                up.DeclaredRequirement = NeoMemberRequirementKind.Optional;
                var line = StringMember("m-deep-line", "Line");
                line.textVariables = TextVariables(
                    CompiledVariable("v-up", KeyOf(ThisPointer(), "Up", "Line"), StringType),
                    CompiledVariable(
                        "v-nick",
                        new ForceUnwrapPointer { type = PointerKind.ForceUnwrap, pointer = KeyOf(ThisPointer(), "Nick") },
                        StringType));
                foreach (var member in new NeoCompose.Runtime.Json.Member[] { nick, up, line })
                    data.members[member.id] = member;
                var deepClass = NeoSchemaClass("class-deep", "Deep", new Dictionary<string, string>
                {
                    ["Nick"] = nick.id,
                    ["Up"] = up.id,
                    ["Line"] = line.id,
                });
                data.classes[deepClass.id] = deepClass;
                data.values["v-deep-nick"] = StringValue("v-deep-nick", null!);
                data.values["v-deep-0-line"] = StringValue("v-deep-0-line", "text-deep-end");
                data.values["v-deep-0"] = ObjectValue("v-deep-0", deepClass.id, new Dictionary<string, string>
                {
                    ["Nick"] = "v-deep-nick",
                    ["Line"] = "v-deep-0-line",
                });
                for (int i = 1; i < depth; i++)
                {
                    data.values[$"v-deep-{i}-line"] = StringValue($"v-deep-{i}-line", "text-deep");
                    data.values[$"v-deep-{i}"] = ObjectValue($"v-deep-{i}", deepClass.id, new Dictionary<string, string>
                    {
                        ["Up"] = $"v-deep-{i - 1}",
                        ["Line"] = $"v-deep-{i}-line",
                    });
                }
                var deep = ClassMember("m-template-deep", "Deep", deepClass.id);
                data.members[deep.id] = deep;
                data.classes["class-template"].schema["Deep"] = deep.id;
                ((ObjectMemberValue)data.values["v-template-root"]).value!["Deep"] = $"v-deep-{depth - 1}";
            });
            NSGetterRuntimeError error = CatchCountingThrows(client, KeyOf(AssetsRoot(), "Deep", "Line"), out int thrown);

            StringAssert.Contains("Text variable 'v-nick' in text 'text-deep-end' on member 'Line'", error.Message, "the text that failed names its variable");
            StringAssert.DoesNotContain("Text variable 'v-up'", error.Message, "the texts around it pass that error on");
            // Running again at every level would throw 2^depth times.
            Assert.GreaterOrEqual(thrown, depth, "every level saw the failure pass");
            Assert.Less(thrown, depth * 8, "the failed text ran its variables again once; no text around it ran again");
            Assert.AreEqual(0, client.Localization.InterpolatingTexts.Count, "a failed read leaves no text open");
        }

        [Test]
        public void MemberTextVariables_AFailureAGetterCaughtLeavesTheNextOneNamed()
        {
            // Mixed is "{this.Guarded} {this.Nick!}". Guarded reads Broken,
            // which fails and names its variable, and catches that. Nick is
            // null, so Mixed's own second variable fails.
            using var client = MemberTemplateClient(out _, withErrorClasses: true, configure: data =>
            {
                var mixed = StringMember("m-template-mixed", "Mixed");
                mixed.textVariables = TextVariables(
                    CompiledVariable("v-guarded", KeyOf(ThisPointer(), "Guarded"), StringType),
                    CompiledVariable(
                        "v-nick-now",
                        new ForceUnwrapPointer { type = PointerKind.ForceUnwrap, pointer = KeyOf(ThisPointer(), "Nick") },
                        StringType));
                data.members[mixed.id] = mixed;
                data.classes["class-template"].schema["Mixed"] = mixed.id;
                data.values["v-template-mixed"] = StringValue("v-template-mixed", "text-mixed");
                ((ObjectMemberValue)data.values["v-template-root"]).value!["Mixed"] = "v-template-mixed";
            });

            for (int read = 0; read < 2; read++)
            {
                var error = Assert.Catch<NSGetterRuntimeError>(() => EvaluateString(client, KeyOf(AssetsRoot(), "Mixed")));
                StringAssert.Contains("Text variable 'v-nick-now' in text 'text-mixed' on member 'Mixed'", error!.Message, $"read {read}");
                Assert.AreEqual(0, client.Localization.InterpolatingTexts.Count, "a failed read leaves no text open");
            }
        }

        [Test]
        public void MemberTextVariables_AFailureInsideASortComparisonRunsTheSortOnce()
        {
            // Sorted is "{this.Ranked}". Ranked sorts a list, and its
            // comparison reads Broken, which fails and names its variable.
            var intType = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            var intList = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = intType };
            var numbers = new VariablePointer { type = PointerKind.Variable, variableId = "numbers" };
            Variable Parameter(string id) => new()
            {
                id = id,
                typeInfo = intType,
                pointer = IntPointer(0)
            };
            using var client = MemberTemplateClient(out _, configure: data =>
            {
                // List<int> numbers = [2, 1]; numbers.Sort((x, y) => { string text = Assets.Broken; return 0; }); return "ranked";
                var ranked = NSPropertyMember("m-template-ranked", "Ranked");
                ranked.getter = new FunctionWithReturnType
                {
                    typeInfo = StringType,
                    parameters = Array.Empty<Variable>(),
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    instructions = new Instruction[]
                    {
                        new VariableInstruction
                        {
                            variable = new Variable
                            {
                                id = "numbers",
                                typeInfo = intList,
                                pointer = new ListLiteralPointer
                                {
                                    type = PointerKind.ListLiteral,
                                    typeInfo = intList,
                                    entries = new Pointer[] { IntPointer(2), IntPointer(1) },
                                },
                            },
                        },
                        new CollectionCallInstruction
                        {
                            target = new WriteTarget { pointer = numbers, typeInfo = intList, writability = WritabilityKind.Local },
                            mutation = CollectionMutationKind.Sort,
                            args = Array.Empty<Pointer>(),
                            comparison = new FunctionWithReturnType
                            {
                                typeInfo = intType,
                                parameters = new[] { Parameter("x"), Parameter("y") },
                                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                                instructions = new Instruction[]
                                {
                                    new VariableInstruction
                                    {
                                        variable = new Variable { id = "text", typeInfo = StringType, pointer = KeyOf(AssetsRoot(), "Broken") },
                                    },
                                    new ReturnInstruction { pointer = IntPointer(0) },
                                },
                            },
                        },
                        new ReturnInstruction { pointer = StringPointer("ranked") },
                    },
                };
                var sorted = StringMember("m-template-sorted", "Sorted");
                sorted.textVariables = TextVariables(CompiledVariable("v-sorted", KeyOf(ThisPointer(), "Ranked"), StringType));
                data.members[ranked.id] = ranked;
                data.members[sorted.id] = sorted;
                data.classes["class-template"].schema["Ranked"] = ranked.id;
                data.classes["class-template"].schema["Sorted"] = sorted.id;
                data.values["v-template-sorted"] = StringValue("v-template-sorted", "text-sorted");
                ((ObjectMemberValue)data.values["v-template-root"]).value!["Sorted"] = "v-template-sorted";
            });

            // The first read also throws whatever only a first read does.
            CatchCountingThrows(client, KeyOf(AssetsRoot(), "Ranked"), out _);
            CatchCountingThrows(client, KeyOf(AssetsRoot(), "Ranked"), out int sortAlone);
            NSGetterRuntimeError error = CatchCountingThrows(client, KeyOf(AssetsRoot(), "Sorted"), out int throughText);

            StringAssert.Contains("Failed to compare two elements in the array.", error.Message);
            StringAssert.Contains("Text variable 'v-broken' in text 'text-broken' on member 'Broken'", error.ToString(), "the failed text's name is in the error the sort wraps");
            // Sorted running its variable again would run the sort twice.
            Assert.Greater(sortAlone, 4, "the sort's failure is most of the throws");
            Assert.Less(throughText, sortAlone + sortAlone / 2, "the text around the sort passed the error on");
            Assert.AreEqual(0, client.Localization.InterpolatingTexts.Count, "a failed read leaves no text open");
        }

        [Test]
        public void MemberTextVariables_AHostErrorKeepsTheMarkOfTheFailureItHolds()
        {
            // A sparse instance's replay reports a failure this way.
            var named = NeoTextInterpolator.Named(new NSGetterRuntimeError("named"));
            var replay = new InvalidOperationException("replay", named);
            Assert.IsTrue(new NSGetterRuntimeError("read", replay).NamedByText);
            Assert.IsTrue(new NSGetterRuntimeError("read", new InvalidOperationException("outer replay", replay)).NamedByText);

            // An error that dropped the mark on purpose hides the one it wraps.
            var kept = new NSGetterRuntimeError("static construction", NeoErrorContract.NeoInvalidOperationError, named);
            Assert.IsFalse(new NSGetterRuntimeError("read", new InvalidOperationException("replay", kept)).NamedByText);
        }

        [Test]
        public void MemberTextVariables_FailureMatchesACatchOfItsClass()
        {
            using var client = MemberTemplateClient(out _, withErrorClasses: true);

            Assert.AreEqual("null", NSGetterEvaluator.Evaluate(GuardedBrokenGetter(), new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null)));
        }

        [Test]
        public void MemberTextVariables_AFailureTheClientKeepsIsNamedByEveryRead()
        {
            // Stock and Shelf each read Failing<int>.Value, whose initializer
            // divides by zero. The client keeps that failure and throws the
            // same error at every later read.
            var intType = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            var construction = new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = "class-failing",
                typeArguments = new() { ["T"] = intType },
            };
            Pointer Integer(int number) => new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value { typeInfo = intType, value = new JValue(number) },
            };
            using var client = MemberTemplateClient(out _, configure: data =>
            {
                var failing = NeoSchemaClass("class-failing", "Failing", new Dictionary<string, string>
                {
                    ["Value"] = "m-failing-value",
                });
                failing.genericParams = new() { new() { id = "T", name = "T" } };
                data.classes[failing.id] = failing;
                data.members["m-failing-value"] = new IntMember
                {
                    id = "m-failing-value",
                    name = "Value",
                    kind = MemberKind.Int,
                    Modifier = NeoMemberModifierKind.Static,
                    Storage = NeoMemberStorage.Session,
                    Requirement = NeoMemberRequirementKind.Required,
                    valueId = "v-failing-value",
                };
                data.values["v-failing-value"] = new NumberMemberValue
                {
                    id = "v-failing-value",
                    createdAt = "x",
                    updatedAt = "x",
                    init = new InitializerBody
                    {
                        code = "1 / 0",
                        compiled = new FunctionWithReturnType
                        {
                            typeInfo = intType,
                            parameters = Array.Empty<Variable>(),
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            instructions = new Instruction[]
                            {
                                new ReturnInstruction
                                {
                                    pointer = new PrimitiveMemberPointer
                                    {
                                        type = PointerKind.PrimitiveMember,
                                        primitive = intType,
                                        member = "op_Division",
                                        args = new[] { Integer(1), Integer(0) },
                                    },
                                },
                            },
                        },
                    },
                };
                foreach (string name in new[] { "Stock", "Shelf" })
                {
                    string key = name.ToLowerInvariant();
                    var member = StringMember($"m-template-{key}", name);
                    member.textVariables = TextVariables(CompiledVariable(
                        $"v-{key}",
                        new StaticMemberPointer { type = PointerKind.StaticMember, memberId = "m-failing-value", staticConstruction = construction },
                        StringType));
                    data.members[member.id] = member;
                    data.classes["class-template"].schema[name] = member.id;
                    data.values[$"v-template-{key}"] = StringValue($"v-template-{key}", $"text-{key}");
                    ((ObjectMemberValue)data.values["v-template-root"]).value![name] = $"v-template-{key}";
                }
            });

            for (int read = 0; read < 2; read++)
            {
                var error = Assert.Catch<NSGetterRuntimeError>(() => EvaluateString(client, KeyOf(AssetsRoot(), "Stock")));
                StringAssert.Contains("Text variable 'v-stock' in text 'text-stock' on member 'Stock'", error!.Message, $"read {read}");
                StringAssert.Contains("The type initializer for", error.Message, $"read {read}");
            }
            var other = Assert.Catch<NSGetterRuntimeError>(() => EvaluateString(client, KeyOf(AssetsRoot(), "Shelf")));
            StringAssert.Contains("Text variable 'v-shelf' in text 'text-shelf' on member 'Shelf'", other!.Message, "another text that reads it");
        }

        [Test]
        public void MemberTextVariables_SharedTextReadsEachOwner()
        {
            using var client = MemberTemplateClient(out _);
            // Two instances share one Path row; the top instance has its own.
            // Path's text is "{this.Parent.Path}/x".
            var middle = KeyOf(AssetsRoot(), "Tree", "Parent");

            Assert.AreEqual("top/x/x", EvaluateString(client, KeyOf(AssetsRoot(), "Tree", "Path")), "leaf");
            Assert.AreEqual("top/x", EvaluateString(client, KeyOf(middle, "Path")), "middle");
            Assert.AreEqual("top/x/x", EvaluateString(client, KeyOf(AssetsRoot(), "Tree", "Path")), "leaf again");
            for (int i = 0; i < 2; i++)
            {
                Assert.AreEqual("Label Leaf", EvaluateString(client, KeyOf(AssetsRoot(), "Tree", "Label")));
                Assert.AreEqual("Label Middle", EvaluateString(client, KeyOf(middle, "Label")));
            }
            Assert.AreEqual(0, client.Localization.InterpolatingTexts.Count);
        }

        [Test]
        public void MemberTextVariables_WrappersSharingARowKeepTheirOwnText()
        {
            using var client = MemberTemplateClient(out _);
            var leaf = ClassReference(client, "m-ref-leaf", "v-node-leaf");
            var middle = ClassReference(client, "m-ref-middle", "v-node-middle");
            Assert.AreSame(
                leaf.Get<NeoMemberString>("Label").value,
                middle.Get<NeoMemberString>("Label").value,
                "both instances read Label's one row");
            // Tag reads its member default.
            foreach (string key in new[] { "Label", "Tag" })
            {
                var leafText = leaf.Get<NeoMemberString>(key);
                var middleText = middle.Get<NeoMemberString>(key);
                Assert.AreNotSame(leafText, middleText, key);
                string leafKept = leafText.Text!;
                string middleKept = middleText.Text!;
                Assert.AreEqual($"{key} Leaf", leafKept);
                Assert.AreEqual($"{key} Middle", middleKept);
                for (int i = 0; i < 2; i++)
                {
                    Assert.AreSame(leafKept, leafText.Text, $"{key}: the leaf keeps its text");
                    Assert.AreSame(middleKept, middleText.Text, $"{key}: the middle keeps its text");
                }
            }
        }

        [Test]
        public void MemberTextVariables_OnlyTheirMembersWrappersKeepAText()
        {
            using var client = MemberTemplateClient(out ClassMember assets);
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");

            Assert.AreEqual(typeof(NeoMemberString), node.Get<NeoMemberString>("Name").GetType(), "a member without variables");
            var greeting = node.Get<NeoMemberString>("Greeting");
            Assert.IsInstanceOf<NeoMemberTemplatedString>(greeting);
            string kept = greeting.Text!;
            Assert.AreEqual("Hi Lotus, score 7.", kept);
            Assert.AreSame(kept, greeting.Text);
            Assert.IsInstanceOf<NeoMemberTemplatedStringWritable>(
                ((NeoMemberClass)NeoMember.CreateWritable(client, assets, "v-template-root", NeoValueOwnership.Save)).Get<NeoMemberString>("Greeting"));

            // A wrapper built directly keeps none, and reads the client's memo.
            Assert.IsTrue(client.TryGetMember("m-template-greeting", out Member? member));
            var direct = new NeoMemberString(client, (StringMember)member!, "v-template-greeting");
            for (int i = 0; i < 2; i++)
                Assert.AreEqual("Hi Lotus, score 7.", direct.Text);
            ((NumberMemberValue)client.values["v-template-score"]).value = 8;
            client.InvalidateGetterMemoForRow("v-template-score");
            Assert.AreEqual("Hi Lotus, score 8.", direct.Text);
            Assert.AreEqual("Hi Lotus, score 8.", greeting.Text);
        }

        [Test]
        public void MemberTextVariables_ASiteThatReadsAgainReadsEachReceiver()
        {
            using var client = MemberTemplateClient(out _);
            var ctx = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null);
            ctx.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, ctx));
            // Both instances read Label's one row. A site's second read
            // takes the member it resolved on its first.
            FunctionWithReturnType leaf = ReturnFunction(KeyOf(AssetsRoot(), "Tree", "Label"), MemberKind.String);
            FunctionWithReturnType middle = ReturnFunction(KeyOf(KeyOf(AssetsRoot(), "Tree", "Parent"), "Label"), MemberKind.String);

            for (int i = 0; i < 3; i++)
            {
                Assert.AreEqual("Label Leaf", NSGetterEvaluator.Evaluate(leaf, ctx));
                Assert.AreEqual("Label Middle", NSGetterEvaluator.Evaluate(middle, ctx));
            }
            ((StringMemberValue)client.values["v-node-name-leaf"]).value = "Bud";
            client.InvalidateGetterMemoForRow("v-node-name-leaf");
            for (int i = 0; i < 2; i++)
            {
                Assert.AreEqual("Label Bud", NSGetterEvaluator.Evaluate(leaf, ctx));
                Assert.AreEqual("Label Middle", NSGetterEvaluator.Evaluate(middle, ctx));
            }
        }

        [Test]
        public void MemberTextVariables_AnInstanceReadsMoreTextsThanItsReferenceKeeps()
        {
            // A reference keeps the texts of eight fields; the rest read the client's memo.
            const int fields = 12;
            using var client = MemberTemplateClient(out _, configure: data =>
            {
                var name = StringMember("m-wide-name", "Name");
                name.Format = NeoStringFormatKind.Plain;
                data.members[name.id] = name;
                data.values["v-wide-name"] = StringValue("v-wide-name", "Wide");
                var schema = new Dictionary<string, string> { ["Name"] = name.id };
                var row = new Dictionary<string, string> { ["Name"] = "v-wide-name" };
                for (int i = 0; i < fields; i++)
                {
                    var field = StringMember($"m-wide-{i}", $"F{i}");
                    field.textVariables = TextVariables(CompiledVariable("v-tag", KeyOf(ThisPointer(), "Name"), StringType));
                    data.members[field.id] = field;
                    data.values[$"v-wide-{i}"] = StringValue($"v-wide-{i}", "text-tag");
                    schema[field.name] = field.id;
                    row[field.name] = $"v-wide-{i}";
                }
                var wideClass = NeoSchemaClass("class-wide", "Wide", schema);
                data.classes[wideClass.id] = wideClass;
                data.values["v-wide"] = ObjectValue("v-wide", wideClass.id, row);
                var wide = ClassMember("m-template-wide", "Wide", wideClass.id);
                data.members[wide.id] = wide;
                data.classes["class-template"].schema["Wide"] = wide.id;
                ((ObjectMemberValue)data.values["v-template-root"]).value!["Wide"] = "v-wide";
            });
            var ctx = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null);
            ctx.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, ctx));
            var reads = new FunctionWithReturnType[fields];
            for (int i = 0; i < fields; i++)
                reads[i] = ReturnFunction(KeyOf(AssetsRoot(), "Wide", $"F{i}"), MemberKind.String);

            for (int pass = 0; pass < 3; pass++)
            {
                for (int i = 0; i < fields; i++)
                    Assert.AreEqual("Tag Wide", NSGetterEvaluator.Evaluate(reads[i], ctx), $"F{i}, pass {pass}");
            }
            ((StringMemberValue)client.values["v-wide-name"]).value = "Broad";
            client.InvalidateGetterMemoForRow("v-wide-name");
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < fields; i++)
                    Assert.AreEqual("Tag Broad", NSGetterEvaluator.Evaluate(reads[i], ctx), $"F{i} after the change, pass {pass}");
            }
        }

        [Test]
        public void MemberTextVariables_ReadTheirOwnerUnderTheReadsOwnership()
        {
            using var client = MemberTemplateClient(out _);
            // The leaf's Save shadow names another Name row; an Asset read keeps the authored one.
            Assert.IsTrue(client.EnsureWritableShadow(NeoValueOwnership.Save, "v-node-leaf"));
            Assert.IsTrue(client.TryGetWritableValue(NeoValueOwnership.Save, "v-node-leaf", out ObjectMemberValue? shadow));
            shadow!.value!["Name"] = "v-node-name-middle";
            var assetRead = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null, valueOwnership: NeoValueOwnership.Asset);
            var saveRead = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null);
            FunctionWithReturnType readLabel = ReturnFunction(KeyOf(AssetsRoot(), "Tree", "Label"), MemberKind.String);

            Assert.AreEqual("Label Leaf", NSGetterEvaluator.Evaluate(readLabel, assetRead));
            // A Save script that reaches the authored instance fills the text
            // in its own context, against that instance.
            Assert.AreEqual("Label Leaf", NSGetterEvaluator.Evaluate(readLabel, saveRead));
            Assert.AreEqual("Label Leaf", NSGetterEvaluator.Evaluate(readLabel, assetRead));
        }

        [Test]
        public void MemberTextVariables_PinnedStorageKeepsATextPerOwnerView()
        {
            using var client = MemberTemplateClient(out _);
            Assert.IsTrue(client.EnsureWritableShadow(NeoValueOwnership.Save, "v-node-leaf"));
            Assert.IsTrue(client.TryGetWritableValue(NeoValueOwnership.Save, "v-node-leaf", out ObjectMemberValue? shadow));
            shadow!.value!["Name"] = "v-node-name-middle";
            // Pinned stores its row in Asset, so the leaf's Save and Asset
            // views read the same row, each as its own owner.
            Assert.IsTrue(client.TryGetMember("m-node-pinned", out Member? pinned));
            var row = (StringMemberValue)client.values["v-node-pinned"];
            var saveView = new NSGetterEvaluator.RowReference("v-node-leaf", NeoValueOwnership.Save, "class-node");
            var assetView = new NSGetterEvaluator.RowReference("v-node-leaf", NeoValueOwnership.Asset, "class-node");
            var ctx = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null, valueOwnership: NeoValueOwnership.Asset);

            for (int i = 0; i < 2; i++)
            {
                Assert.AreEqual("Pinned Middle", ResolveFor(saveView, row, (StringMember)pinned!, ctx), "the Save view");
                Assert.AreEqual("Pinned Leaf", ResolveFor(assetView, row, (StringMember)pinned!, ctx), "the Asset view");
            }
        }

        [Test]
        public void MemberTextVariables_TextThatReadsItselfFails()
        {
            using var client = MemberTemplateClient(out _);

            var error = Assert.Catch<NSGetterRuntimeError>(() => EvaluateString(client, KeyOf(AssetsRoot(), "Loop")));
            StringAssert.Contains("Text 'text-loop' reads itself through its variables: 'text-loop' -> 'text-loop'.", error!.Message);
            Assert.AreEqual(0, client.Localization.InterpolatingTexts.Count, "a failed read leaves no text open");
        }

        [Test]
        public void LocalizedGetterMemo_ReplaysGeneratorReadsForWatchersAndEnclosingGetters()
        {
            using var client = MemberTemplateClient(out ClassMember assets, configure: data =>
            {
                var names = (NSPropertyMember)data.members["m-template-greeting-getter"];
                names.returnTypeInfo = names.getter!.typeInfo = new InterfaceTypeInfo
                {
                    type = MemberKind.Interface,
                    required = true,
                    interfaceId = NeoSequenceContract.Enumerable,
                    typeArguments = new() { [NeoSequenceContract.EnumerableElement] = StringType },
                };
                names.getter.generator = new GeneratorBody { kind = "enumerable", elementType = StringType };
                names.getter.instructions = new Instruction[] {
                    new YieldReturnInstruction { type = InstructionKind.YieldReturn, yields = true, pointer = KeyOf(ThisPointer(), "Name") }
                };
            });
            const string root = "v-template-root";
            var node = (NeoMemberClass)NeoMember.Create(client, assets, root);
            var getter = node.Get<NeoMemberNSProperty>("GreetingGetter");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            void Check(string expected)
            {
                var sequence = (NSGetterEvaluator.ScriptSequence)getter.Compute(root).value!;
                var cursor = sequence.GetEnumerator(ctx);
                try
                {
                    Assert.IsTrue(cursor.MoveNext(ctx));
                    Assert.AreEqual(expected, cursor.Current(ctx));
                    Assert.IsFalse(cursor.MoveNext(ctx));
                }
                finally { cursor.Dispose(ctx); }
            }
            using var watch = client.WatchGetters(root, node);
            int changes = 0;
            node.OnChanged += child => { if (child == getter) changes++; };
            Check("Lotus");
            var previous = client.BeginGetterReadCapture(edges: false);
            Check("Lotus");
            var capture = client.EndGetterReadCapture(previous);
            bool replayed = capture.reads!.Contains(NeoClient.LocaleDependency);
            client.RecycleGetterCapture(capture);
            client.Localization.SetLocale("fr");
            Check("Lotus-fr");
            Assert.AreEqual(1, changes);
            Assert.IsTrue(replayed);
            client.Localization.TryAddLoadedLocale(LocaleFile("project-member-templates", "fr", new Dictionary<string, string?> { ["text-name"] = "Lys" }));
            Check("Lys");
            Assert.AreEqual(2, changes);
        }

        [Test]
        public void LocalizedGetterMemo_WarmIndexBuiltFromAnAlreadyMemoizedPlainTemplate()
        {
            using var client = MemberTemplateClient(out ClassMember assets, configure: data =>
            {
                var greeting = (StringMember)data.members["m-template-greeting"];
                greeting.Format = NeoStringFormatKind.Plain;
                data.values["v-template-greeting"] = StringValue("v-template-greeting", "Hi {{neo-var:v-name}}");
            });
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            var greeting = node.Get<NeoMemberString>("Greeting");
            Assert.AreEqual("Hi Lotus", greeting.Text);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            var row = new ArrayMemberValue { id = "names", value = new[] { "v-template-greeting" } };
            NSGetterEvaluator.StoredEqualityIndex Build() => NSGetterEvaluator.GetStoredEqualityIndex(row,
                NeoTypeBindings.FromTypeInfo(StringType), NeoValueOwnership.Asset, ctx, row.value, _ => greeting.Text);
            Assert.IsNotNull(Build().Find("Hi Lotus"));
            var previous = client.BeginGetterReadCapture();
            Assert.IsNull(Build().Find("Hi Lotus-fr"));
            var capture = client.EndGetterReadCapture(previous);
            Assert.IsTrue(capture.reads!.Contains(NeoClient.LocaleDependency));
            client.RecycleGetterCapture(capture);
            client.Localization.SetLocale("fr");
            Assert.IsNotNull(Build().Find("Hi Lotus-fr"));
        }

        [TestCase(false, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, true, true)]
        [TestCase(true, true, false)]
        public void LocalizedGetterMemo_WarmEqualityProbesReplayOnlyActualLocaleReads(bool dictionary, bool localized, bool useComparer)
        {
            using var client = MemberTemplateClient(out _);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            var type = NeoTypeBindings.FromTypeInfo(StringType);
            var map = new ObjectMemberValue { id = "localized-map", value = new() { ["name"] = "item" } };
            MemberValue row = dictionary ? map : new ArrayMemberValue { id = "localized-set", value = new[] { "name" } };
            if (useComparer)
            {
                var comparer = new NSGetterEvaluator.NeoBuiltInComparer(NeoBuiltInComparerKind.Default, NeoComparerFamilyKind.Equality, type);
                row.comparer = new NeoCollectionComparer { kind = NeoCollectionComparerKind.BuiltIn, comparer = comparer.StoredPayload(), runtimeIdentity = comparer };
            }
            const NeoValueOwnership store = NeoValueOwnership.Asset;
            NSGetterEvaluator.StoredEqualityIndex Build() => NSGetterEvaluator.GetStoredEqualityIndex(row, type, store, ctx, new[] { "name" },
                _ => localized ? client.ReadLocalization().ResolveText("text-name") : "Lotus", valueKeys: dictionary);
            var index = Build();
            Assert.IsNull(index.Find("Lotus-fr"));
            var previous = client.BeginGetterReadCapture();
            var cached = dictionary ? NSGetterEvaluator.DictionaryIndex(map, store, new DictionaryMember(), ctx) : Build();
            Assert.AreSame(index, cached);
            Assert.IsNull(cached.Find("Lotus-fr"));
            var capture = client.EndGetterReadCapture(previous);
            bool observed = capture.reads!.Contains(NeoClient.LocaleDependency);
            client.RecycleGetterCapture(capture);
            Assert.AreEqual(localized, observed);
            client.Localization.SetLocale("fr");
            Assert.AreEqual(localized ? "name" : null, Build().Find("Lotus-fr"));
        }

        [Test]
        public void LocalizedGetterMemo_FollowsLocaleChangesAndLoadsWithoutEvictingUnrelatedGetters()
        {
            using var client = MemberTemplateClient(out ClassMember assets, configure: data =>
            {
                var outer = NSPropertyMember("m-template-outer", "Outer");
                outer.getter = ReturnFunction(KeyOf(ThisPointer(), "GreetingGetter"), MemberKind.String);
                data.members[outer.id] = outer;
                data.classes["class-template"].schema["Outer"] = outer.id;
            });
            const string root = "v-template-root";
            var node = (NeoMemberClass)NeoMember.Create(client, assets, root);
            var greeting = node.Get<NeoMemberNSProperty>("GreetingGetter");
            var outer = node.Get<NeoMemberNSProperty>("Outer");
            var score = node.Get<NeoMemberNSProperty>("ScoreLineGetter");
            object? previousScore = score.Compute(root).value;
            object? previousGreeting = greeting.Compute(root).value;
            Assert.AreEqual("Hi Lotus, score 7.", previousGreeting);
            Assert.AreEqual(previousGreeting, outer.Compute(root).value);
            client.Localization.SetLocale("en-US");
            Assert.AreSame(previousGreeting, greeting.Compute(root).value, "an unchanged locale keeps the memo");

            client.Localization.SetLocale("fr");
            Assert.AreEqual("Hi Lotus-fr, score 7.", outer.Compute(root).value);
            Assert.AreEqual("Hi Lotus-fr, score 7.", greeting.Compute(root).value);
            Assert.IsTrue(client.Localization.TryAddLoadedLocale(LocaleFile("project-member-templates", "fr", new Dictionary<string, string?>
            {
                ["text-name"] = "Lys",
            })));
            Assert.AreEqual("Hi Lys, score 7.", outer.Compute(root).value);
            Assert.AreSame(previousScore, score.Compute(root).value, "a getter that reads only numbers stays cached");
        }

        [Test]
        public void LocalizedGetterMemo_CapturesAnAlreadyCachedTemplate()
        {
            using var client = MemberTemplateClient(out ClassMember assets, configure: data =>
            {
                var shout = NSPropertyMember("m-template-shout", "Shout");
                shout.getter = ReturnFunction(KeyOf(ThisPointer(), "Greeting"), MemberKind.String);
                data.members[shout.id] = shout;
                data.classes["class-template"].schema["Shout"] = shout.id;
            });
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            var shout = node.Get<NeoMemberNSProperty>("Shout");
            Assert.AreEqual("Hi Lotus, score 7.", node.Get<NeoMemberString>("Greeting").Text);
            Assert.AreEqual("Hi Lotus, score 7.", shout.Compute("v-template-root").value);
            using IDisposable watch = client.WatchGetters("v-template-root", node);
            NeoMember? changed = null;
            node.OnChanged += child => changed = child;
            client.Localization.SetLocale("fr");
            Assert.AreSame(shout, changed);
            Assert.AreEqual("Salut Lotus-fr.", shout.Compute("v-template-root").value);
        }

        [Test]
        public void NamedArguments_KeepValuesOutOfTheFormatAndRejectDuplicateNames()
        {
            using var client = MemberTemplateClient(out ClassMember assets);
            var greeting = ((NeoMemberClass)NeoMember.Create(client, assets, "v-template-root")).Get<NeoMemberString>("Greeting");
            void Set(string text) => client.Localization.TryAddLoadedLocale(LocaleFile("project-member-templates", "en-US", new Dictionary<string, string?>
            {
                ["text-greeting"] = text,
                ["text-name"] = "A{n}B",
            }));
            Set("[icu:n={{neo-var:v-score}}]{n} {{neo-var:v-name}}");
            Assert.AreEqual("7 A{n}B", greeting.Text);
            Set("[icu:n={{neo-var:v-score}}][icu:n={{neo-var:v-name}}]{n}");
            string error = Assert.Throws<NSGetterRuntimeError>(() => _ = greeting.Text)!.Message;
            StringAssert.Contains("duplicate ICU argument", error);
            StringAssert.Contains("text-greeting", error);
            StringAssert.Contains("Greeting", error);
        }

        [Test]
        public void NamedArguments_UseTheFallbackLanguageAndPreserveEscapes()
        {
            using var client = MemberTemplateClient(out ClassMember assets);
            var field = ((NeoMemberClass)NeoMember.Create(client, assets, "v-template-root")).Get<NeoMemberString>("ScoreLine");
            client.Localization.TryAddLoadedLocale(LocaleFile("project-member-templates", "en-US", new Dictionary<string, string?>
            {
                ["text-score-line"] = @"[icu:n={{neo-var:v-line-score}}]{n:plural:One seed|{n} seeds} \{gold\} {n:N2}"
            }));
            client.Localization.SetLocale("fr");
            Assert.AreEqual("7 seeds {gold} 7.00", field.Text);
            Assert.AreEqual("0 seeds {gold} 0.00", client.Localization.ResolveText("text-score-line", new Dictionary<string, object?> { ["n"] = 0 }));
        }

        [TestCase("zz-ZZ")]
        [TestCase("hy")]
        public void NamedArguments_RespectExportedPluralRulesWhenTheEngineHasNone(string locale)
        {
            string value = new NeoSmartFormatLocalizationFormatter().FormatLocalized(locale,
                "{n:plural(en):one seed|{n} seeds}", new Dictionary<string, object?> { ["n"] = 5 });
            Assert.AreEqual("5 seeds", value);
        }

        [TestCase(MemberKind.Decimal, "12.5", "12.50")]
        [TestCase(MemberKind.Int, "", "0.00")]
        public void NamedArguments_CoerceNumericDisplayValues(MemberKind kind, string display, string expected)
        {
            using var client = MemberTemplateClient(out ClassMember assets, configure: data =>
            {
                var line = (StringMember)data.members["m-template-score-line"];
                var variable = line.textVariables!["v-line-score"];
                variable.typeInfo = new PrimitiveTypeInfo { type = kind, required = false };
                variable.getter = ConcatGetter(StringPointer(""), StringPointer(display));
            });
            client.Localization.TryAddLoadedLocale(LocaleFile("project-member-templates", "en-US", new Dictionary<string, string?>
            {
                ["text-score-line"] = "[icu:n={{neo-var:v-line-score}}]{n:N2}"
            }));
            var field = ((NeoMemberClass)NeoMember.Create(client, assets, "v-template-root")).Get<NeoMemberString>("ScoreLine");
            Assert.AreEqual(expected, field.Text);
        }

        [Test]
        public void NamedArguments_FormatMemberVariablesThroughWrappersAndScript()
        {
            using var client = MemberTemplateClient(out ClassMember assets);
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            var field = node.Get<NeoMemberString>("ScoreLine");
            Assert.AreEqual("Score 7.", field.Text);
            client.Localization.TryAddLoadedLocale(LocaleFile("project-member-templates", "en-US", new Dictionary<string, string?>
            {
                ["text-score-line"] = "[icu:n={{neo-var:v-line-score}}]{n:plural:One seed|{n} seeds} ({n:N0})"
            }));
            Assert.AreEqual("7 seeds (7)", field.Text);
            Assert.AreEqual(field.Text, EvaluateString(client, KeyOf(AssetsRoot(), "ScoreLine")));
            client.Localization.TryAddLoadedLocale(LocaleFile("project-member-templates", "fr", new Dictionary<string, string?>
            {
                ["text-score-line"] = "[icu:n={{neo-var:v-line-score}}]{n:N2} graines"
            }));
            client.Localization.SetLocale("fr");
            Assert.AreEqual("7,00 graines", field.Text);
        }

        [Test]
        public void MemberTextVariables_FollowTheLocale()
        {
            using var client = MemberTemplateClient(out _);

            client.Localization.SetLocale("fr");
            Assert.AreEqual("Salut Lotus-fr.", EvaluateString(client, KeyOf(AssetsRoot(), "Greeting")));
            client.Localization.SetLocale("en-US");
            Assert.AreEqual("Hi Lotus, score 7.", EvaluateString(client, KeyOf(AssetsRoot(), "Greeting")));
            client.Localization.SetLocale("fr");
            Assert.AreEqual("Salut Lotus-fr.", EvaluateString(client, KeyOf(AssetsRoot(), "Greeting")), "switching back");
        }

        [Test]
        public void MemberTextVariables_FollowTheLocaleOfWhatTheyRead()
        {
            using var client = MemberTemplateClient(out _);
            // Title's text has no French translation and falls back to the
            // same English template; the Name it reads has one.
            Assert.AreEqual("Title Lotus", EvaluateString(client, KeyOf(AssetsRoot(), "Title")));
            client.Localization.SetLocale("fr");
            Assert.AreEqual("Title Lotus-fr", EvaluateString(client, KeyOf(AssetsRoot(), "Title")), "a locale switch");
            client.Localization.SetLocale("en-US");
            Assert.AreEqual("Title Lotus", EvaluateString(client, KeyOf(AssetsRoot(), "Title")));

            Assert.IsTrue(client.Localization.TryAddLoadedLocale(LocaleFile("project-member-templates", "en-US", new Dictionary<string, string?>
            {
                ["text-name"] = "Lily",
                ["text-title"] = "Title {{neo-var:v-title}}",
            })));
            Assert.AreEqual("Title Lily", EvaluateString(client, KeyOf(AssetsRoot(), "Title")), "a locale load");
        }

        [Test]
        public void MemberTextVariables_FailedReadIsCapturedByTheGetterThatCaughtIt()
        {
            using var client = MemberTemplateClient(out _, withErrorClasses: true);
            // Broken reads this.Nick!, and Nick is null.
            Assert.AreEqual("null", EvaluateString(client, KeyOf(AssetsRoot(), "Guarded")));

            ((StringMemberValue)client.values["v-template-nick"]).value = "Nico";
            client.InvalidateGetterMemoForRow("v-template-nick");
            Assert.AreEqual("read", EvaluateString(client, KeyOf(AssetsRoot(), "Guarded")), "the getter read Nick before it failed");
            Assert.AreEqual("Broken Nico", EvaluateString(client, KeyOf(AssetsRoot(), "Broken")));
        }

        [Test]
        public void MemberTextVariables_ReadsAreCapturedByTheEnclosingGetter()
        {
            using var client = MemberTemplateClient(out _);

            var enclosing = client.BeginGetterReadCapture();
            EvaluateString(client, KeyOf(AssetsRoot(), "Greeting"));
            var capture = client.EndGetterReadCapture(enclosing);

            Assert.IsTrue(capture.reads!.Contains("v-template-score"), "a Score change invalidates the read");
            client.RecycleGetterCapture(capture);
        }

        [Test]
        public void MemberTextVariables_AChangeTellsTheWatcherOfAGetterThatReadTheText()
        {
            // string Shout => this.Greeting;
            using var client = MemberTemplateClient(out ClassMember assets, configure: data =>
            {
                var shout = NSPropertyMember("m-template-shout", "Shout");
                shout.getter = ReturnFunction(KeyOf(ThisPointer(), "Greeting"), MemberKind.String);
                data.members[shout.id] = shout;
                data.classes["class-template"].schema["Shout"] = shout.id;
            });
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            var shout = node.Get<NeoMemberNSProperty>("Shout");
            Assert.AreEqual("Hi Lotus, score 7.", shout.Compute("v-template-root").value);
            using IDisposable watch = client.WatchGetters("v-template-root", node);
            NeoMember? changed = null;
            node.OnChanged += child => changed = child;

            ((NumberMemberValue)client.values["v-template-score"]).value = 8;
            client.InvalidateGetterMemoForRow("v-template-score");

            Assert.AreSame(shout, changed, "Score is read by the text the getter read");
            Assert.AreEqual("Hi Lotus, score 8.", shout.Compute("v-template-root").value);
        }

        [Test]
        public void MemberTextVariables_AChangeTellsTheListenersOfTheText()
        {
            using var client = MemberTemplateClient(out ClassMember assets);
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            var greeting = node.Get<NeoMemberString>("Greeting");
            var heard = new List<string?>();
            void Hear(NeoMember changed)
            {
                Assert.AreSame(greeting, changed);
                heard.Add(greeting.Text);
            }

            // Nothing has read the text yet.
            greeting.OnChanged += Hear;
            SetScore(8);
            SetScore(9);
            client.InvalidateGetterMemoForRow("v-template-nick");
            CollectionAssert.AreEqual(new[] { "Hi Lotus, score 8.", "Hi Lotus, score 9." }, heard);

            greeting.OnChanged -= Hear;
            Assert.IsFalse(client.WatchesGetters("v-template-root"), "no listener, no watch");
            SetScore(10);
            Assert.AreEqual(2, heard.Count);

            greeting.OnChanged += Hear;
            greeting.Dispose();
            Assert.IsFalse(client.WatchesGetters("v-template-root"), "a disposed text is not watched");
            greeting.OnChanged -= Hear;
            greeting.OnChanged += Hear;
            Assert.IsFalse(client.WatchesGetters("v-template-root"), "nor is one listened to after it");

            void SetScore(double score)
            {
                ((NumberMemberValue)client.values["v-template-score"]).value = score;
                client.InvalidateGetterMemoForRow("v-template-score");
            }
        }

        [Test]
        public void MemberTextVariables_AChangeTellsTheViewsThatWatchTheField()
        {
            using var client = MemberTemplateClient(out ClassMember assets);
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            using var view = new TemplateView(client, node);
            var greetings = new List<string?>();
            var titles = new List<string?>();
            using IDisposable greeting = view.Watch("Greeting", greetings.Add);
            using IDisposable title = view.Watch("Title", titles.Add);

            ((NumberMemberValue)client.values["v-template-score"]).value = 8;
            client.InvalidateGetterMemoForRow("v-template-score");
            CollectionAssert.AreEqual(new[] { "Hi Lotus, score 8." }, greetings);
            // A text that fills the same skips the view, as an equal getter does.
            client.InvalidateGetterMemoForRow("v-template-score");
            Assert.AreEqual(1, greetings.Count);
            Assert.IsEmpty(titles, "Title doesn't read Score");

            ((StringMemberValue)client.values["v-template-name"]).neoLocalizationMode = NeoStringLocalizationMode.Literal;
            ((StringMemberValue)client.values["v-template-name"]).value = "Rose";
            client.InvalidateGetterMemoForRow("v-template-name");
            Assert.AreEqual("Hi Rose, score 8.", greetings[^1]);
            CollectionAssert.AreEqual(new[] { "Title Rose" }, titles);
        }

        [Test]
        public void MemberTextVariables_AChangeTellsOnlyTheOwnerThatReadIt()
        {
            using var client = MemberTemplateClient(out _);
            var leaf = ClassReference(client, "m-ref-leaf", "v-node-leaf").Get<NeoMemberString>("Label");
            var middle = ClassReference(client, "m-ref-middle", "v-node-middle").Get<NeoMemberString>("Label");
            Assert.AreSame(leaf.value, middle.value, "both instances read Label's one row");
            int leafChanges = 0;
            int middleChanges = 0;
            leaf.OnChanged += _ => leafChanges++;
            middle.OnChanged += _ => middleChanges++;

            ((StringMemberValue)client.values["v-node-name-leaf"]).value = "Bud";
            client.InvalidateGetterMemoForRow("v-node-name-leaf");

            Assert.AreEqual((1, 0), (leafChanges, middleChanges));
            Assert.AreEqual("Label Bud", leaf.Text);
        }

        /// <summary>SDK #758: instances bound through one member share Label's row, and each text reads its own instance.</summary>
        [TestCase(false)]
        [TestCase(true)]
        public void MemberTextVariables_InstancesOfOneMemberKeepTheirOwnText(bool writable)
        {
            using var client = MemberTemplateClient(out _);
            NeoMemberString Label(string valueId)
            {
                var tree = (ClassMember)client.members["m-template-tree"];
                var node = writable
                    ? NeoMember.CreateWritable(client, tree, valueId, NeoValueOwnership.Save)
                    : NeoMember.Create(client, tree, valueId);
                return ((NeoMemberClass)node).Get<NeoMemberString>("Label");
            }
            var leaf = Label("v-node-leaf");
            int leafChanges = 0;
            leaf.OnChanged += _ => leafChanges++;
            var middle = Label("v-node-middle");
            int middleChanges = 0;
            middle.OnChanged += _ => middleChanges++;

            Assert.AreEqual(("Label Leaf", "Label Middle"), (leaf.Text, middle.Text));
            Assert.AreSame(leaf, Label("v-node-leaf"), "an instance keeps its wrapper");
            Assert.AreSame(middle, Label("v-node-middle"));

            ((StringMemberValue)client.values["v-node-name-leaf"]).value = "Bud";
            client.InvalidateGetterMemoForRow("v-node-name-leaf");
            Assert.AreEqual((1, 0), (leafChanges, middleChanges));
            Assert.AreEqual(("Label Bud", "Label Middle"), (leaf.Text, middle.Text));

            // The second owner's wrapper outlives the first's.
            leaf.parent!.Dispose();
            Assert.IsTrue(leaf.isDisposed);
            Assert.IsFalse(middle.isDisposed);
            Assert.AreEqual("Label Bud", Label("v-node-leaf").Text);
            client.DisposeWrappersTouchingRows(new[] { "v-node-label-shared" });
            Assert.IsTrue(middle.isDisposed, "the client finds every owner's wrapper by row");
        }

        [Test]
        public void MemberTextVariables_AListenerHearsAFailedTextRecover()
        {
            using var client = MemberTemplateClient(out ClassMember assets);
            var broken = ((NeoMemberClass)NeoMember.Create(client, assets, "v-template-root")).Get<NeoMemberString>("Broken");
            string? heard = null;
            broken.OnChanged += _ => heard = broken.Text;
            Assert.Throws<NSGetterRuntimeError>(() => _ = broken.Text);

            ((StringMemberValue)client.values["v-template-nick"]).value = "Nico";
            client.InvalidateGetterMemoForRow("v-template-nick");

            Assert.AreEqual("Broken Nico", heard);
        }

        [Test]
        public void MemberTextVariables_AListenerHearsAStaticText()
        {
            using var client = MemberTemplateClient(out _);
            Assert.IsTrue(client.TryGetMember("m-template-motto", out Member? member));
            var motto = (NeoMemberString)NeoMember.Create(client, member!, null);
            string? heard = null;
            motto.OnChanged += _ => heard = motto.Text;

            ((NumberMemberValue)client.values["v-template-score"]).value = 8;
            client.InvalidateGetterMemoForRow("v-template-score");

            Assert.AreEqual("Motto 8", heard);
        }

        [Test]
        public void MemberTextVariables_AWrittenTextStopsHearingItsVariables()
        {
            using var client = MemberTemplateClient(out _);
            Assert.IsTrue(client.TryGetMember("m-template-session", out Member? session));
            var node = (NeoMemberClassWritable)NeoMember.CreateWritable(client, session!, "v-template-root", NeoValueOwnership.Session);
            var greeting = node.Get<NeoMemberStringWritable>("Greeting");
            var heard = new List<string?>();
            greeting.OnChanged += _ => heard.Add(greeting.Text);

            node.Get<NeoMemberIntWritable>("Score").Set(8);
            CollectionAssert.AreEqual(new[] { "Hi Lotus, score 8." }, heard);
            greeting.Set("Hello");
            node.Get<NeoMemberIntWritable>("Score").Set(9);
            CollectionAssert.AreEqual(new[] { "Hi Lotus, score 8.", "Hello" }, heard);
            greeting.ClearOverride();
            node.Get<NeoMemberIntWritable>("Score").Set(10);
            CollectionAssert.AreEqual(new[] { "Hi Lotus, score 8.", "Hello", "Hi Lotus, score 9.", "Hi Lotus, score 10." }, heard);
        }

        [Test]
        public void MemberTextVariables_ARejectedCommitTellsNoListenerOfAnUnchangedText()
        {
            using var client = MemberTemplateClient(out _);
            Assert.IsTrue(client.TryGetMember("m-template-session", out Member? session));
            var node = (NeoMemberClassWritable)NeoMember.CreateWritable(client, session!, "v-template-root", NeoValueOwnership.Session);
            var greeting = node.Get<NeoMemberStringWritable>("Greeting");
            var score = node.Get<NeoMemberIntWritable>("Score");
            score.Set(8);
            var heard = new List<string?>();
            greeting.OnChanged += _ => heard.Add(greeting.Text);

            client.EnterScriptWrites();
            try
            {
                score.Set(9);
                client.PendingScriptWrites!.Plan.Set(NeoValueOwnership.Session, new ObjectMemberValue
                {
                    id = "v-template-rejected",
                    classId = "class-template",
                    value = new(),
                    instanceVariantId = "missing-variant",
                });
                Assert.Catch<Exception>(() => client.CommitScriptWrites());
            }
            finally
            {
                client.ExitScriptWrites();
            }

            Assert.AreEqual("Hi Lotus, score 8.", greeting.Text);
            Assert.IsEmpty(heard, "the commit was rejected, so the text never changed");
            score.Set(10);
            CollectionAssert.AreEqual(new[] { "Hi Lotus, score 10." }, heard);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MemberTextVariables_AListenerOfAWrapperBuiltDirectlyHearsItsText(bool writable)
        {
            using var client = MemberTemplateClient(out _);
            Assert.IsTrue(client.TryGetMember("m-template-motto", out StringMember? member));
            var motto = writable ? new NeoMemberStringWritable(client, member!, null) : new NeoMemberString(client, member!, null);
            string rowId = motto.value!.id;
            var heard = new List<string?>();
            void Hear(NeoMember _) => heard.Add(motto.Text);

            motto.OnChanged += Hear;
            SetScore(8);
            SetScore(9);
            CollectionAssert.AreEqual(new[] { "Motto 8", "Motto 9" }, heard);

            motto.OnChanged -= Hear;
            Assert.IsFalse(client.WatchesGetters(rowId), "no listener, no watch");
            motto.OnChanged += Hear;
            Assert.IsTrue(client.WatchesGetters(rowId));
            motto.Dispose();
            Assert.IsFalse(client.WatchesGetters(rowId), "a disposed text is not watched");

            void SetScore(double score)
            {
                ((NumberMemberValue)client.values["v-template-score"]).value = score;
                client.InvalidateGetterMemoForRow("v-template-score");
            }
        }

        [Test]
        public void MemberTextVariables_TextsThatShareARowEachTellTheirListener()
        {
            // Two fields hold one row, and each fills it from variables of its own.
            using var client = MemberTemplateClient(out ClassMember assets, configure: data =>
            {
                var nickname = StringMember("m-template-nickname", "Nickname");
                nickname.textVariables = TextVariables(CompiledVariable("v-tag", KeyOf(ThisPointer(), "Nick"), StringType));
                var title = StringMember("m-template-scored", "Scored");
                title.textVariables = TextVariables(CompiledVariable("v-tag", KeyOf(ThisPointer(), "Name"), StringType));
                data.values["v-template-tag"] = StringValue("v-template-tag", "text-tag");
                foreach (var field in new[] { nickname, title })
                {
                    data.members[field.id] = field;
                    data.classes["class-template"].schema[field.name] = field.id;
                    ((ObjectMemberValue)data.values["v-template-root"]).value![field.name] = "v-template-tag";
                }
            });
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            var byNick = node.Get<NeoMemberString>("Nickname");
            var byName = node.Get<NeoMemberString>("Scored");
            using var view = new TemplateView(client, node);
            var texts = new List<string?>();
            var fields = new List<string?>();
            byNick.OnChanged += _ => texts.Add("nick " + byNick.Text);
            byName.OnChanged += _ => texts.Add("name " + byName.Text);
            using IDisposable first = view.Watch("Nickname", text => fields.Add("nick " + text));
            using IDisposable second = view.Watch("Scored", text => fields.Add("name " + text));

            SetText("v-template-nick", "Nico");
            CollectionAssert.AreEqual(new[] { "nick Tag Nico" }, texts);
            CollectionAssert.AreEqual(new[] { "nick Tag Nico" }, fields);
            SetText("v-template-name", "Rose");
            CollectionAssert.AreEqual(new[] { "nick Tag Nico", "name Tag Rose" }, texts);
            CollectionAssert.AreEqual(new[] { "nick Tag Nico", "name Tag Rose" }, fields);

            void SetText(string id, string text)
            {
                var row = (StringMemberValue)client.values[id];
                row.neoLocalizationMode = NeoStringLocalizationMode.Literal;
                row.value = text;
                client.InvalidateGetterMemoForRow(id);
            }
        }

        private sealed class TemplateView : NeoGeneratedClassValue
        {
            internal TemplateView(NeoClient client, NeoMemberClass node) : base(client, node, "class-template", false, node.ownership) { }

            internal IDisposable Watch(string key, Action<string?> handler) => WatchField(
                new NeoField<string?>(key), (value, _) => handler(value), () => node.Get<NeoMemberString>(key).Text);
        }

        [Test]
        public void MemberTextVariables_KeepTheirTextUntilAReadChanges()
        {
            using var client = MemberTemplateClient(out _);
            Assert.AreEqual("Hi Lotus, score 7.", EvaluateString(client, KeyOf(AssetsRoot(), "Greeting")));

            var enclosing = client.BeginGetterReadCapture();
            Assert.AreEqual("Hi Lotus, score 7.", EvaluateString(client, KeyOf(AssetsRoot(), "Greeting")));
            var capture = client.EndGetterReadCapture(enclosing);
            Assert.IsTrue(capture.reads!.Contains("v-template-score"), "a kept text reports what it read");
            client.RecycleGetterCapture(capture);

            ((NumberMemberValue)client.values["v-template-score"]).value = 8;
            client.InvalidateGetterMemoForRow("v-template-score");
            Assert.AreEqual("Hi Lotus, score 8.", EvaluateString(client, KeyOf(AssetsRoot(), "Greeting")));
        }

        [Test]
        [Explicit("Text read measurement; run serially by name.")]
        public void Performance_MemberTextReads()
        {
            using var client = MemberTemplateClient(out ClassMember assets);
            var node = (NeoMemberClass)NeoMember.Create(client, assets, "v-template-root");
            var name = node.Get<NeoMemberString>("Name");
            var greeting = node.Get<NeoMemberString>("Greeting");
            var rootRow = (ObjectMemberValue)client.values["v-template-root"];
            Assert.IsTrue(client.TryGetMember("m-template-greeting", out Member? greetingMember));
            var variables = ((StringMember)greetingMember!).textVariables!;
            FunctionWithReturnType nameGetter = variables["v-name"].getter;
            FunctionWithReturnType scoreGetter = variables["v-score"].getter;
            FunctionWithReturnType readName = ReturnFunction(KeyOf(AssetsRoot(), "Name"), MemberKind.String);
            var leaf = KeyOf(AssetsRoot(), "Tree");
            var middle = KeyOf(AssetsRoot(), "Tree", "Parent");
            FunctionWithReturnType readLeafLabel = ReturnFunction(KeyOf(leaf, "Label"), MemberKind.String);
            FunctionWithReturnType readMiddleLabel = ReturnFunction(KeyOf(middle, "Label"), MemberKind.String);
            FunctionWithReturnType readLeafLabelGetter = ReturnFunction(KeyOf(leaf, "LabelGetter"), MemberKind.String);
            FunctionWithReturnType readMiddleLabelGetter = ReturnFunction(KeyOf(middle, "LabelGetter"), MemberKind.String);
            FunctionWithReturnType readCaption = ReturnFunction(KeyOf(NewCard(), "Caption"), MemberKind.String);
            FunctionWithReturnType readCaptionGetter = ReturnFunction(KeyOf(NewCard(), "CaptionGetter"), MemberKind.String);
            FunctionWithReturnType readGreetingGetter = ReturnFunction(KeyOf(AssetsRoot(), "GreetingGetter"), MemberKind.String);
            FunctionWithReturnType readGreeting = ReturnFunction(KeyOf(AssetsRoot(), "Greeting"), MemberKind.String);
            FunctionWithReturnType readScoreLine = ReturnFunction(KeyOf(AssetsRoot(), "ScoreLine"), MemberKind.String);
            FunctionWithReturnType readScoreLineGetter = ReturnFunction(KeyOf(AssetsRoot(), "ScoreLineGetter"), MemberKind.String);
            FunctionWithReturnType readRecap = ReturnFunction(KeyOf(AssetsRoot(), "Recap"), MemberKind.String);
            FunctionWithReturnType readRecapGetter = ReturnFunction(KeyOf(AssetsRoot(), "RecapGetter"), MemberKind.String);
            var scoreLine = node.Get<NeoMemberString>("ScoreLine");
            var recap = node.Get<NeoMemberString>("Recap");
            var greetingGetterNode = node.Get<NeoMemberNSProperty>("GreetingGetter");
            var scoreLineGetterNode = node.Get<NeoMemberNSProperty>("ScoreLineGetter");
            var recapGetterNode = node.Get<NeoMemberNSProperty>("RecapGetter");
            var greetingReplaceGetterNode = node.Get<NeoMemberNSProperty>("GreetingReplaceGetter");
            FunctionWithReturnType readGreetingReplaceGetter = ReturnFunction(KeyOf(AssetsRoot(), "GreetingReplaceGetter"), MemberKind.String);
            var evaluatorCtx = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null);
            var leafTag = ClassReference(client, "m-ref-leaf", "v-node-leaf").Get<NeoMemberString>("Tag");
            var middleTag = ClassReference(client, "m-ref-middle", "v-node-middle").Get<NeoMemberString>("Tag");

            TextBench.Run(new (string Name, string Expected, Func<string?> Read)[]
            {
                ("node-no-variables", "Lotus", () => name.Text),
                ("node-2-variables", "Hi Lotus, score 7.", () => greeting.Text),
                ("node-two-owners-default", "Tag Middle", () =>
                {
                    _ = leafTag.Text;
                    return middleTag.Text;
                }),
                ("invalidate-only", "x", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return "x";
                }),
                ("node-2-variables-recompute", "Hi Lotus, score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return greeting.Text;
                }),
                ("evaluator-2-variables-recompute", "Hi Lotus, score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)NSGetterEvaluator.Evaluate(readGreeting, evaluatorCtx);
                }),
                ("evaluator-nsproperty-getter-recompute", "Hi Lotus, score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)NSGetterEvaluator.Evaluate(readGreetingGetter, evaluatorCtx);
                }),
                // Each recompute pair reads a text and the getter that builds
                // the same string, after a change to a row both read.
                ("node-1-variable-recompute", "Score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return scoreLine.Text;
                }),
                ("node-1-variable-getter-recompute", "Score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)scoreLineGetterNode.Compute("v-template-root").value;
                }),
                ("node-nsproperty-getter-recompute", "Hi Lotus, score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)greetingGetterNode.Compute("v-template-root").value;
                }),
                // The same string from a localized template field whose
                // placeholders a getter replaces.
                ("node-2-variables-replace-getter-recompute", "Hi Lotus, score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)greetingReplaceGetterNode.Compute("v-template-root").value;
                }),
                ("evaluator-2-variables-replace-getter-recompute", "Hi Lotus, score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)NSGetterEvaluator.Evaluate(readGreetingReplaceGetter, evaluatorCtx);
                }),
                ("node-3-variables-recompute", "Hi Lotus, score 7, bye Lotus.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return recap.Text;
                }),
                ("node-3-variables-getter-recompute", "Hi Lotus, score 7, bye Lotus.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)recapGetterNode.Compute("v-template-root").value;
                }),
                ("evaluator-1-variable-recompute", "Score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)NSGetterEvaluator.Evaluate(readScoreLine, evaluatorCtx);
                }),
                ("evaluator-1-variable-getter-recompute", "Score 7.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)NSGetterEvaluator.Evaluate(readScoreLineGetter, evaluatorCtx);
                }),
                ("evaluator-3-variables-recompute", "Hi Lotus, score 7, bye Lotus.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)NSGetterEvaluator.Evaluate(readRecap, evaluatorCtx);
                }),
                ("evaluator-3-variables-getter-recompute", "Hi Lotus, score 7, bye Lotus.", () =>
                {
                    client.InvalidateGetterMemoForRow("v-template-score");
                    return (string?)NSGetterEvaluator.Evaluate(readRecapGetter, evaluatorCtx);
                }),
                ("evaluator-no-variables", "Lotus", () => (string?)NSGetterEvaluator.Evaluate(readName, evaluatorCtx)),
                ("evaluator-2-variables", "Hi Lotus, score 7.", () => (string?)NSGetterEvaluator.Evaluate(readGreeting, evaluatorCtx)),
                ("evaluator-two-owners", "Label Middle", () =>
                {
                    NSGetterEvaluator.Evaluate(readLeafLabel, evaluatorCtx);
                    return (string?)NSGetterEvaluator.Evaluate(readMiddleLabel, evaluatorCtx);
                }),
                ("evaluator-two-owners-nsproperty-getter", "Label Middle", () =>
                {
                    NSGetterEvaluator.Evaluate(readLeafLabelGetter, evaluatorCtx);
                    return (string?)NSGetterEvaluator.Evaluate(readMiddleLabelGetter, evaluatorCtx);
                }),
                ("evaluator-nsproperty-getter", "Hi Lotus, score 7.", () => (string?)NSGetterEvaluator.Evaluate(readGreetingGetter, evaluatorCtx)),
                ("detached-1-variable", "Card Fern", () => (string?)NSGetterEvaluator.Evaluate(readCaption, evaluatorCtx)),
                ("detached-nsproperty-getter", "Card Fern", () => (string?)NSGetterEvaluator.Evaluate(readCaptionGetter, evaluatorCtx)),
                ("getter-2-replace", "Hi Lotus, score 7.", () =>
                {
                    // A hand-written getter on the instance: Localize("Hi {A}, score {B}.") with two replaces.
                    string template = "Hi {A}, score {B}.";
                    var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Asset);
                    ctx.BindThis(NSGetterEvaluator.UnwrapRow(rootRow, ctx, NeoValueOwnership.Asset, (NeoValueNode?)null));
                    string result = template
                        .Replace("{A}", (string)NSGetterEvaluator.Evaluate(nameGetter, ctx, Array.Empty<object?>(), handlerFrame: -1)!)
                        .Replace("{B}", (string)NSGetterEvaluator.Evaluate(scoreGetter, ctx, Array.Empty<object?>(), handlerFrame: -1)!);
                    client.ReturnDirectFunctionContext(ctx, result);
                    return result;
                }),
            });
        }

        /// <summary><c>new Card { CardName = "Fern" }</c></summary>
        private static FunctionPointer NewCard()
        {
            var cardType = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = "class-card" };
            return new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = cardType,
                        fields = new[]
                        {
                            new FunctionClassConstructorField
                            {
                                schemaKey = "CardName",
                                memberId = "m-card-name",
                                valuePointer = StringPointer("Fern"),
                            },
                        },
                    },
                },
            };
        }

        /// <summary>A class reference's wrapper of an instance: its children are its own.</summary>
        private static NeoMemberClass ClassReference(NeoClient client, string memberId, string valueId)
        {
            var reference = ClassMember(memberId, memberId, "class-node");
            reference.useDeclarationDefaults = true;
            return (NeoMemberClass)NeoMember.Create(client, reference, valueId);
        }

        private static ReferencePointer AssetsRoot() =>
            new()
            {
                type = PointerKind.Reference,
                valueId = "v-template-root"
            };

        // A text's variables run in the context that reads it, as a getter
        // does, so the context binds the root a script's would.
        private static object? EvaluateString(NeoClient client, Pointer pointer)
        {
            var ctx = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null);
            ctx.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, ctx));
            return NSGetterEvaluator.Evaluate(ReturnFunction(pointer, MemberKind.String), ctx);
        }

        /// <summary>
        /// The error a read fails with, and the throws this thread raised on
        /// the way. Every run of a failing text throws, so they count the runs.
        /// </summary>
        private static NSGetterRuntimeError CatchCountingThrows(NeoClient client, Pointer pointer, out int thrown)
        {
            int count = 0;
            int thread = Environment.CurrentManagedThreadId;
            void Count(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs raised)
            {
                if (Environment.CurrentManagedThreadId == thread)
                    count++;
            }

            AppDomain.CurrentDomain.FirstChanceException += Count;
            try
            {
                return Assert.Catch<NSGetterRuntimeError>(() => EvaluateString(client, pointer))!;
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= Count;
                thrown = count;
            }
        }

        /// <summary><c>try { string text = this.Broken; } catch (NeoNullReferenceError error) { return "null"; } return "read";</c></summary>
        private static FunctionWithReturnType GuardedBrokenGetter()
        {
            // string? value = null; try { string text = value!; } catch (NeoNullReferenceError error) { return "null"; } return "wrong";
            var getter = ErrorFixture()["cases"]!
                .First(test => test["name"]!.Value<string>() == "null taxonomy")["getter"]!
                .ToObject<FunctionWithReturnType>()!;
            var guarded = (TryInstruction)getter.instructions[1];
            ((VariableInstruction)guarded.instructions[0]).variable.pointer = KeyOf(AssetsRoot(), "Broken");
            ((ReturnInstruction)getter.instructions[2]).pointer = StringPointer("read");
            return getter;
        }

        private static JObject ErrorFixture() =>
            JObject.Parse(File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/structured-errors-parity-fixture.json"));

        private static NeoClient MemberTemplateClient(out ClassMember assets, bool withErrorClasses = false, Action<ProjectData>? configure = null)
        {
            var stringType = StringType;
            var intType = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            // Each body reads through pointers of its own, as compiled bodies do.
            static Pointer ThisName() => KeyOf(ThisPointer(), "Name");
            static Pointer ThisScore() => KeyOf(ThisPointer(), "Score");
            var name = StringMember("m-template-name", "Name");
            var score = IntMember("m-template-score", "Score");
            var greeting = StringMember("m-template-greeting", "Greeting");
            var loop = StringMember("m-template-loop", "Loop");
            var broken = StringMember("m-template-broken", "Broken");
            var empty = StringMember("m-template-empty", "Empty");
            var nick = StringMember("m-template-nick", "Nick");
            nick.Format = NeoStringFormatKind.Plain;
            nick.DeclaredRequirement = NeoMemberRequirementKind.Optional;
            var title = StringMember("m-template-title", "Title");
            // try { string text = this.Broken; } catch (NeoNullReferenceError error) { return "null"; } return "read";
            var guarded = NSPropertyMember("m-template-guarded", "Guarded");
            guarded.getter = GuardedBrokenGetter();
            var motto = StringMember("m-template-motto", "Motto");
            motto.DeclaredModifier = NeoMemberModifierKind.Static;
            motto.DeclaredStorage = NeoMemberStorage.Immutable;
            motto.valueId = "v-template-motto";
            assets = ClassMember("m-template-assets", "Assets", "class-template");
            assets.valueId = "v-template-root";
            var save = ClassMember("m-template-save", "Save", "class-template");
            save.DeclaredStorage = NeoMemberStorage.Save;
            var session = ClassMember("m-template-session", "Session", "class-template");
            session.DeclaredStorage = NeoMemberStorage.Session;
            var tree = ClassMember("m-template-tree", "Tree", "class-node");
            var nodePath = StringMember("m-node-path", "Path");
            var nodeParent = ClassMember("m-node-parent", "Parent", "class-node");
            nodeParent.DeclaredRequirement = NeoMemberRequirementKind.Optional;
            var nodeName = StringMember("m-node-name", "Name");
            nodeName.Format = NeoStringFormatKind.Plain;
            var nodeLabel = StringMember("m-node-label", "Label");
            var nodePinned = StringMember("m-node-pinned", "Pinned");
            nodePinned.DeclaredStorage = NeoMemberStorage.Immutable;
            var nodeTag = StringMember("m-node-tag", "Tag");
            nodeTag.DeclaredRequirement = NeoMemberRequirementKind.Required;
            nodeTag.defaultValue = new StringMemberValueBase { value = "text-tag" };
            // The hand-written equivalent of Label: "Label " + this.Name.
            var nodeLabelGetter = NSPropertyMember("m-node-label-getter", "LabelGetter");
            nodeLabelGetter.getter = ReturnFunction(
                new OperationPointer
                {
                    type = PointerKind.Operation,
                    operation = new ArithmeticOperation
                    {
                        type = OperationKind.Arithmetic,
                        arithmetic = new ArithmeticOpInfo
                        {
                            type = ArithmeticOpKind.Addition,
                            pointers = new Pointer[] { StringPointer("Label "), KeyOf(ThisPointer(), "Name") },
                        },
                    },
                },
                MemberKind.String);
            var nodeClass = NeoSchemaClass("class-node", "Node", new Dictionary<string, string>
            {
                ["Path"] = nodePath.id,
                ["Parent"] = nodeParent.id,
                ["Name"] = nodeName.id,
                ["Label"] = nodeLabel.id,
                ["Tag"] = nodeTag.id,
                ["Pinned"] = nodePinned.id,
                ["LabelGetter"] = nodeLabelGetter.id,
            });
            var cardName = StringMember("m-card-name", "CardName");
            cardName.Format = NeoStringFormatKind.Plain;
            cardName.DeclaredRequirement = NeoMemberRequirementKind.Required;
            cardName.defaultValue = new StringMemberValueBase { value = "" };
            var caption = StringMember("m-card-caption", "Caption");
            caption.DeclaredRequirement = NeoMemberRequirementKind.Required;
            caption.defaultValue = new StringMemberValueBase { value = "text-caption" };
            // The hand-written equivalent of Caption: "Card " + this.CardName.
            var captionGetter = NSPropertyMember("m-card-caption-getter", "CaptionGetter");
            captionGetter.getter = ReturnFunction(
                new OperationPointer
                {
                    type = PointerKind.Operation,
                    operation = new ArithmeticOperation
                    {
                        type = OperationKind.Arithmetic,
                        arithmetic = new ArithmeticOpInfo
                        {
                            type = ArithmeticOpKind.Addition,
                            pointers = new Pointer[] { StringPointer("Card "), KeyOf(ThisPointer(), "CardName") },
                        },
                    },
                },
                MemberKind.String);
            var cardClass = NeoSchemaClass("class-card", "Card", new Dictionary<string, string>
            {
                ["CardName"] = cardName.id,
                ["Caption"] = caption.id,
                ["CaptionGetter"] = captionGetter.id,
            });
            // The hand-written equivalent of Greeting: "Hi " + this.Name + ", score " + this.Score + ".".
            var greetingGetter = NSPropertyMember("m-template-greeting-getter", "GreetingGetter");
            greetingGetter.getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                parameters = new Variable[0],
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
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
                                        StringPointer("Hi "),
                                        KeyOf(ThisPointer(), "Name"),
                                        StringPointer(", score "),
                                        KeyOf(ThisPointer(), "Score"),
                                        StringPointer("."),
                                    },
                                },
                            },
                        },
                    },
                },
            };
            // One and three variable texts, and the getters that build the same strings.
            var scoreLine = StringMember("m-template-score-line", "ScoreLine");
            scoreLine.textVariables = TextVariables(CompiledVariable("v-line-score", KeyOf(ThisPointer(), "Score"), intType));
            var scoreLineGetter = NSPropertyMember("m-template-score-line-getter", "ScoreLineGetter");
            scoreLineGetter.getter = ConcatGetter(StringPointer("Score "), ThisScore(), StringPointer("."));
            var recap = StringMember("m-template-recap", "Recap");
            recap.textVariables = TextVariables(
                CompiledVariable("v-recap-name", ThisName(), stringType),
                CompiledVariable("v-recap-score", KeyOf(ThisPointer(), "Score"), intType),
                CompiledVariable("v-recap-bye", ThisName(), stringType));
            var recapGetter = NSPropertyMember("m-template-recap-getter", "RecapGetter");
            recapGetter.getter = ConcatGetter(
                StringPointer("Hi "),
                ThisName(),
                StringPointer(", score "),
                ThisScore(),
                StringPointer(", bye "),
                ThisName(),
                StringPointer("."));
            // Greeting as an app fills a text itself: a localized template
            // field and a getter that replaces its placeholders.
            // this.GreetingTemplate.Replace("{Name}", this.Name).Replace("{Score}", "" + this.Score)
            var greetingTemplate = StringMember("m-template-greeting-template", "GreetingTemplate");
            var greetingReplaceGetter = NSPropertyMember("m-template-greeting-replace-getter", "GreetingReplaceGetter");
            greetingReplaceGetter.getter = ReturnFunction(
                Replace(
                    Replace(KeyOf(ThisPointer(), "GreetingTemplate"), "{Name}", ThisName()),
                    "{Score}",
                    Sum(StringPointer(""), ThisScore())),
                MemberKind.String);
            greeting.textVariables = TextVariables(
                CompiledVariable("v-name", ThisName(), stringType),
                CompiledVariable("v-score", KeyOf(ThisPointer(), "Score"), intType));
            title.textVariables = TextVariables(CompiledVariable("v-title", ThisName(), stringType));
            nodeLabel.textVariables = TextVariables(CompiledVariable("v-label", ThisName(), stringType));
            nodeTag.textVariables = TextVariables(CompiledVariable("v-tag", ThisName(), stringType));
            nodePinned.textVariables = TextVariables(CompiledVariable("v-pinned", ThisName(), stringType));
            loop.textVariables = TextVariables(CompiledVariable("v-loop", KeyOf(ThisPointer(), "Loop"), stringType));
            broken.textVariables = TextVariables(
                CompiledVariable(
                    "v-broken",
                    new ForceUnwrapPointer { type = PointerKind.ForceUnwrap, pointer = KeyOf(ThisPointer(), "Nick") },
                    stringType));
            empty.textVariables = TextVariables(TextVariable("v-null", NullableStringGetter()));
            motto.textVariables = TextVariables(TextVariable("v-motto", StringifyGetter(RootPointer("Assets", "Score"), intType)));
            caption.textVariables = TextVariables(CompiledVariable("v-card", KeyOf(ThisPointer(), "CardName"), stringType));
            // Path's "top" text has no tokens.
            nodePath.textVariables = TextVariables(CompiledVariable("v-up", KeyOf(ThisPointer(), "Parent", "Path"), stringType));
            var members = new NeoCompose.Runtime.Json.Member[]
            {
                name, score, greeting, loop, broken, empty, nick, title, guarded, motto, cardName, caption, captionGetter, greetingGetter,
                scoreLine, scoreLineGetter, recap, recapGetter, greetingTemplate, greetingReplaceGetter,
                tree, nodePath, nodeParent, nodeName, nodeLabel, nodeTag, nodePinned, nodeLabelGetter,
            };
            var schema = new Dictionary<string, string>();
            foreach (var member in members)
            {
                if (member != cardName && member != caption && member != captionGetter
                    && member != nodePath && member != nodeParent && member != nodeName && member != nodeLabel && member != nodeTag && member != nodePinned && member != nodeLabelGetter)
                    schema[member.name] = member.id;
            }
            var templateClass = NeoSchemaClass("class-template", "Template", schema);
            var data = new ProjectData
            {
                project = new Project
                {
                    id = "project-member-templates",
                    name = "Member Templates",
                    rootAssetsMemberId = assets.id,
                    rootSaveFileMemberId = save.id,
                    rootSessionMemberId = session.id,
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = new Dictionary<string, NeoCompose.Runtime.Json.Member>
                {
                    [assets.id] = assets,
                    [save.id] = save,
                    [session.id] = session,
                },
                values = new Dictionary<string, MemberValue>
                {
                    ["v-template-root"] = ObjectValue("v-template-root", templateClass.id, new Dictionary<string, string>
                    {
                        ["Name"] = "v-template-name",
                        ["Score"] = "v-template-score",
                        ["Greeting"] = "v-template-greeting",
                        ["Loop"] = "v-template-loop",
                        ["Broken"] = "v-template-broken",
                        ["Empty"] = "v-template-empty",
                        ["Nick"] = "v-template-nick",
                        ["Title"] = "v-template-title",
                        ["Tree"] = "v-node-leaf",
                        ["ScoreLine"] = "v-template-score-line",
                        ["Recap"] = "v-template-recap",
                        ["GreetingTemplate"] = "v-template-greeting-template",
                    }),
                    ["v-node-leaf"] = ObjectValue("v-node-leaf", nodeClass.id, new Dictionary<string, string>
                    {
                        ["Path"] = "v-node-path-shared",
                        ["Parent"] = "v-node-middle",
                        ["Name"] = "v-node-name-leaf",
                        ["Label"] = "v-node-label-shared",
                        ["Pinned"] = "v-node-pinned",
                    }),
                    ["v-node-middle"] = ObjectValue("v-node-middle", nodeClass.id, new Dictionary<string, string>
                    {
                        ["Path"] = "v-node-path-shared",
                        ["Parent"] = "v-node-top",
                        ["Name"] = "v-node-name-middle",
                        ["Label"] = "v-node-label-shared",
                    }),
                    ["v-node-top"] = ObjectValue("v-node-top", nodeClass.id, new Dictionary<string, string>
                    {
                        ["Path"] = "v-node-path-top",
                        ["Parent"] = "v-node-top-parent",
                    }),
                    ["v-node-path-shared"] = StringValue("v-node-path-shared", "text-path"),
                    ["v-node-path-top"] = StringValue("v-node-path-top", "text-top"),
                    ["v-node-top-parent"] = new NullMemberValue { id = "v-node-top-parent", createdAt = "x", updatedAt = "x" },
                    ["v-template-name"] = StringValue("v-template-name", "text-name"),
                    ["v-template-score"] = NumberValue("v-template-score", 7),
                    ["v-template-greeting"] = StringValue("v-template-greeting", "text-greeting"),
                    ["v-template-loop"] = StringValue("v-template-loop", "text-loop"),
                    ["v-template-broken"] = StringValue("v-template-broken", "text-broken"),
                    ["v-template-empty"] = StringValue("v-template-empty", "text-empty"),
                    ["v-template-nick"] = StringValue("v-template-nick", null!),
                    ["v-template-title"] = StringValue("v-template-title", "text-title"),
                    ["v-template-score-line"] = StringValue("v-template-score-line", "text-score-line"),
                    ["v-template-recap"] = StringValue("v-template-recap", "text-recap"),
                    ["v-template-greeting-template"] = StringValue("v-template-greeting-template", "text-greeting-template"),
                    ["v-node-label-shared"] = StringValue("v-node-label-shared", "text-label"),
                    ["v-node-pinned"] = StringValue("v-node-pinned", "text-pinned"),
                    ["v-node-name-leaf"] = StringValue("v-node-name-leaf", "Leaf"),
                    ["v-node-name-middle"] = StringValue("v-node-name-middle", "Middle"),
                    ["v-template-motto"] = StringValue("v-template-motto", "text-motto"),
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [templateClass.id] = templateClass,
                    [cardClass.id] = cardClass,
                    [nodeClass.id] = nodeClass,
                },
            }.WithUserRoot();
            foreach (var member in members)
                data.members[member.id] = member;
            if (withErrorClasses)
            {
                JObject errors = ErrorFixture();
                foreach (JToken row in (JArray)errors["classes"]!)
                    data.classes[row["id"]!.Value<string>()!] = row.ToObject<NeoSchemaClass>()!;
                foreach (JToken row in (JArray)errors["members"]!)
                    data.members[row["id"]!.Value<string>()!] = row.ToObject<NeoCompose.Runtime.Json.Member>()!;
                foreach (JToken row in (JArray)errors["constructors"]!)
                    data.constructors[row["id"]!.Value<string>()!] = row.ToObject<ConstructorRecord>()!;
            }

            configure?.Invoke(data);

            var export = new ProjectLocalizationExport
            {
                schemaVersion = 1,
                mainLocale = "en-US",
                supportedLocales = new[]
                {
                    new ProjectLocalizationLocale { locale = "en-US" },
                    new ProjectLocalizationLocale { locale = "fr", sourceLocale = "en-US" },
                },
            };
            var localization = NeoLocalization.CreateEmpty(export);
            Assert.IsTrue(localization.TryAddLoadedLocale(LocaleFile(data.project.id, "en-US", new Dictionary<string, string?>
            {
                ["text-name"] = "Lotus",
                ["text-greeting"] = "Hi {{neo-var:v-name}}, score {{neo-var:v-score}}.",
                ["text-score-line"] = "Score {{neo-var:v-line-score}}.",
                ["text-recap"] = "Hi {{neo-var:v-recap-name}}, score {{neo-var:v-recap-score}}, bye {{neo-var:v-recap-bye}}.",
                ["text-greeting-template"] = "Hi {Name}, score {Score}.",
                ["text-title"] = "Title {{neo-var:v-title}}",
                ["text-label"] = "Label {{neo-var:v-label}}",
                ["text-tag"] = "Tag {{neo-var:v-tag}}",
                ["text-pinned"] = "Pinned {{neo-var:v-pinned}}",
                ["text-loop"] = "Loop {{neo-var:v-loop}}",
                ["text-broken"] = "Broken {{neo-var:v-broken}}",
                ["text-sorted"] = "{{neo-var:v-sorted}}",
                ["text-empty"] = "[{{neo-var:v-null}}]",
                ["text-motto"] = "Motto {{neo-var:v-motto}}",
                ["text-caption"] = "Card {{neo-var:v-card}}",
                ["text-path"] = "{{neo-var:v-up}}/x",
                ["text-top"] = "top",
                ["text-deep"] = "{{neo-var:v-up}}>",
                ["text-deep-end"] = "{{neo-var:v-nick}}!",
                ["text-mixed"] = "{{neo-var:v-guarded}} {{neo-var:v-nick-now}}",
                ["text-stock"] = "Stock {{neo-var:v-stock}}",
                ["text-shelf"] = "Shelf {{neo-var:v-shelf}}",
            })));
            Assert.IsTrue(localization.TryAddLoadedLocale(LocaleFile(data.project.id, "fr", new Dictionary<string, string?>
            {
                ["text-name"] = "Lotus-fr",
                ["text-label"] = "Etiquette",
                ["text-greeting"] = "Salut {{neo-var:v-name}}.",
            })));
            localization.SetLocale("en-US");
            return NeoTestSaveStack.ClientFromSchema(data, localization: localization);
        }

        private static PrimitiveTypeInfo StringType => new() { type = MemberKind.String, required = true };

        private static ProjectLocalizationLocaleFile LocaleFile(string projectId, string locale, Dictionary<string, string?> values) =>
            new()
            {
                schemaVersion = 1,
                projectId = projectId,
                versionId = "version-1",
                locale = locale,
                formattingSyntax = "smart-format",
                values = values,
            };

        private static TextVariableTable TextVariables(params TextVariable[] variables)
        {
            var byId = new TextVariableTable();
            foreach (var variable in variables)
                byId[variable.id] = variable;
            return byId;
        }

        private static TextVariable TextVariable(string id, FunctionWithReturnType getter) =>
            new()
            {
                id = id,
                sourcePath = id,
                displayPath = id,
                label = id,
                typeInfo = getter.typeInfo,
                pointer = getter.instructions[0] is ReturnInstruction { pointer: { } pointer } ? pointer : null!,
                getter = getter,
            };

        /// <summary>
        /// A text variable as the compiler writes it: <c>"" + value</c>,
        /// with a stringify around a value that is no primitive.
        /// </summary>
        private static TextVariable CompiledVariable(string id, Pointer value, TypeInfo sourceType)
        {
            bool primitive = sourceType is PrimitiveTypeInfo { type: MemberKind.String or MemberKind.Bool or MemberKind.Int or MemberKind.Float };
            TextVariable variable = TextVariable(id, ConcatGetter(
                StringPointer(""),
                primitive ? value : new StringifyPointer { type = PointerKind.Stringify, pointer = value, sourceType = sourceType }));
            variable.typeInfo = sourceType;
            return variable;
        }

        /// <summary>A String getter that returns the sum of <paramref name="parts"/>.</summary>
        private static FunctionWithReturnType ConcatGetter(params Pointer[] parts) =>
            ReturnFunction(Sum(parts), MemberKind.String);

        private static Pointer Sum(params Pointer[] parts) =>
            new OperationPointer
            {
                type = PointerKind.Operation,
                operation = new ArithmeticOperation
                {
                    type = OperationKind.Arithmetic,
                    arithmetic = new ArithmeticOpInfo
                    {
                        type = ArithmeticOpKind.Addition,
                        pointers = parts,
                    },
                },
            };

        private static Pointer Replace(Pointer text, string search, Pointer replacement) =>
            new FunctionPointer
            {
                type = PointerKind.Function,
                function = new StringOpFunction
                {
                    type = FunctionKind.StringOp,
                    info = new FunctionStringOpInfo
                    {
                        op = StringOpKind.Replace,
                        receiverPointer = text,
                        argPointer = StringPointer(search),
                        replacementPointer = replacement,
                    },
                },
            };

        private static FunctionWithReturnType StringifyGetter(Pointer pointer, TypeInfo sourceType) =>
            new()
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                parameters = new Variable[0],
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new StringifyPointer { type = PointerKind.Stringify, pointer = pointer, sourceType = sourceType },
                    },
                },
            };

        private static FunctionWithReturnType NullableStringGetter() =>
            new()
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = false },
                parameters = new Variable[0],
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new ValuePointer
                        {
                            type = PointerKind.Value,
                            value = new Value
                            {
                                typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = false },
                                value = JValue.CreateNull(),
                            },
                        },
                    },
                },
            };

        private static Pointer RootPointer(params string[] keys)
        {
            Pointer pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__root__" };
            foreach (var key in keys)
                pointer = KeyOf(pointer, key);
            return pointer;
        }
    }
}
