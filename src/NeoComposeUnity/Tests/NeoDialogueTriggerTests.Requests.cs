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
using Synth = global::Assets.Scripts.Neo;

namespace NeoCompose.Tests
{
    /// <summary>P105: one presenter, one queue, and the NeoScript requests.</summary>
    public partial class NeoDialogueTriggerTests
    {
        [Test]
        public void GroupRequests_RaiseOnTriggerBeforeStart()
        {
            var root = new TestDialogues(CreateClient());
            var states = new List<NeoDialogueState>();
            root.OnTrigger += dialogue => states.Add(dialogue.State);

            Assert.IsTrue(new TestStandardDialogueGroup(root, "group-priority").TryTrigger());
            root.LastPresented.Dispose();
            Assert.IsTrue(new TestLookupDialogueGroup(root, "group-lookup").TryTrigger(new TestLookupValue("lookup-value-b")));

            CollectionAssert.AreEqual(new[] { NeoDialogueState.Created, NeoDialogueState.Created }, states);
            Assert.AreEqual("dialogue-lookup-b", root.LastPresented.Id);
            Assert.IsTrue(root.LastPresented.IsStarted);
        }

        [Test]
        public void TryTrigger_WithoutPresenter_ReturnsFalseAndWarnsOnce()
        {
            var client = CreateClient();
            var root = CreateLoggedDialogues(client, out TestDialogueLogger logger);
            root.OnTrigger -= root.Present;

            Assert.IsFalse(root.TryTrigger("dialogue-direct"));
            Assert.IsFalse(new TestStandardDialogueGroup(root, "group-standard").TryTrigger());

            Assert.AreEqual(1, logger.Warnings.Count);
            StringAssert.Contains("Subscribe to Dialogues.OnTrigger", logger.Warnings[0]);
            Assert.AreEqual(0, client.ActiveDialogueCount);
        }

        [Test]
        public void TryTrigger_DuringDialogue_QueuesAndRunsOnFinishBeforeTheNextTurn()
        {
            var root = new TestDialogues(CreateClient());
            var log = new List<string>();
            NeoDialogueTextNode? shown = null;
            root.OnTrigger += dialogue =>
            {
                log.Add($"trigger {dialogue.Id}");
                dialogue.OnShow += node => shown = node;
            };

            Assert.IsTrue(root.TryTrigger("dialogue-direct", () => log.Add("finish dialogue-direct")));
            Assert.IsTrue(root.TryTrigger("dialogue-priority-high", () => log.Add("finish dialogue-priority-high")));
            CollectionAssert.AreEqual(new[] { "trigger dialogue-direct" }, log);

            shown!.Next();

            CollectionAssert.AreEqual(
                new[] { "trigger dialogue-direct", "finish dialogue-direct", "trigger dialogue-priority-high" },
                log);
        }

        [Test]
        public void TryTrigger_RunningOrQueuedDialogue_ReturnsFalse()
        {
            var root = new TestDialogues(CreateClient());
            NeoDialogueTextNode? shown = null;
            root.OnTrigger += dialogue => dialogue.OnShow += node => shown = node;

            Assert.IsTrue(root.TryTrigger("dialogue-direct"));
            Assert.IsFalse(root.TryTrigger("dialogue-direct"));
            Assert.IsTrue(new TestStandardDialogueGroup(root, "group-priority").TryTrigger());
            Assert.IsFalse(root.TryTrigger("dialogue-priority-high"));

            shown!.Next();
            Assert.AreEqual("dialogue-priority-high", root.LastPresented.Id);
            Assert.IsTrue(root.TryTrigger("dialogue-direct"));
            shown!.Next();

            Assert.AreEqual("dialogue-direct", root.LastPresented.Id);
            Assert.AreEqual(3, root.Presented.Count);
        }

        [Test]
        public void Queue_StartsInRequestOrder_IncludingARequestFromOnFinish()
        {
            var root = new TestDialogues(CreateClient());
            NeoDialogueTextNode? shown = null;
            root.OnTrigger += dialogue => dialogue.OnShow += node => shown = node;

            Assert.IsTrue(root.TryTrigger("dialogue-direct", () => root.TryTrigger("dialogue-visit-b")));
            Assert.IsTrue(root.TryTrigger("dialogue-priority-high"));
            Assert.IsTrue(root.TryTrigger("dialogue-visit-a"));
            for (int i = 0; i < 3; i++)
                shown!.Next();

            CollectionAssert.AreEqual(
                new[] { "dialogue-direct", "dialogue-priority-high", "dialogue-visit-a", "dialogue-visit-b" },
                root.Presented.ConvertAll(dialogue => dialogue.Id));
        }

        [Test]
        public void OnFinish_RunsAfterAFailureAndAPresenterDispose()
        {
            var root = CreateLoggedDialogues(CreateClient(), out TestDialogueLogger logger);
            var finished = new List<string>();

            Assert.IsTrue(root.TryTrigger("dialogue-action-error", () => finished.Add("failed")));
            Assert.AreEqual(NeoDialogueState.Disposed, root.LastPresented.State);
            Assert.AreEqual(1, logger.Exceptions.Count, "The failure is logged once.");
            Assert.IsTrue(root.TryTrigger("dialogue-direct", () => finished.Add("disposed")));
            root.LastPresented.Dispose();

            CollectionAssert.AreEqual(new[] { "failed", "disposed" }, finished);
        }

        [Test]
        public void PresenterThatDisposesAndThrows_IsLoggedAndEndsTheTurn()
        {
            var root = CreateLoggedDialogues(CreateClient(), out TestDialogueLogger logger);
            root.OnTrigger -= root.Present;
            var finished = new List<string>();
            root.OnTrigger += dialogue =>
            {
                dialogue.Dispose();
                throw new InvalidOperationException("presenter boom");
            };

            Assert.IsTrue(root.TryTrigger("dialogue-direct", () => finished.Add("thrown")));

            Assert.AreEqual(1, logger.Exceptions.Count);
            StringAssert.Contains("presenter boom", logger.Exceptions[0].Message);
            CollectionAssert.AreEqual(new[] { "thrown" }, finished);
        }

        [Test]
        public void ClientDispose_DropsTheQueueWithoutOnFinish()
        {
            var client = CreateClient();
            var root = new TestDialogues(client);
            var finished = new List<string>();
            Assert.IsTrue(root.TryTrigger("dialogue-direct", () => finished.Add("running")));
            Assert.IsTrue(root.TryTrigger("dialogue-priority-high", () => finished.Add("queued")));

            client.Dispose();

            CollectionAssert.IsEmpty(finished);
            Assert.AreEqual(1, root.Presented.Count);
            Assert.AreEqual(NeoDialogueState.Disposed, root.Presented[0].State);
        }

        [Test]
        public void QueuedDialogue_RecordsNoVisitUntilItStarts()
        {
            var root = new TestDialogues(CreateClient(), memoryStore: new TestMemoryStore());
            NeoDialogueTextNode? shown = null;
            root.OnTrigger += dialogue => dialogue.OnShow += node => shown = node;

            Assert.IsTrue(root.TryTrigger("dialogue-direct"));
            Assert.IsTrue(root.TryTrigger("dialogue-priority-high"));
            Assert.AreEqual(1, root.VisitCount("dialogue-direct"));
            Assert.AreEqual(0, root.VisitCount("dialogue-priority-high"));

            shown!.Next();

            Assert.AreEqual(1, root.VisitCount("dialogue-priority-high"));
        }

        [Test]
        public void NeoScript_EveryRequestKind_PresentsItsDialogue()
        {
            var client = CreateScriptClient(
                Request(DialogueOp.TryTrigger, StringPointer("dialogue-direct")),
                GroupRequest(DialogueOp.TryTrigger, "group-priority"),
                GroupRequest(DialogueOp.TryTrigger, "group-lookup", LookupDirectValue()),
                Request(DialogueOp.TryTrigger, GreetingId()));
            var root = CreateScriptDialogues(client);

            for (int i = 0; i < 4; i++)
            {
                Assert.AreEqual(true, RunScript(client, i), $"fn-{i}");
                root.LastPresented.Dispose();
            }

            CollectionAssert.AreEqual(
                new[] { "dialogue-direct", "dialogue-priority-high", "dialogue-lookup-direct", "dialogue-visit-a" },
                root.Presented.ConvertAll(dialogue => dialogue.Id));
        }

        [Test]
        public void NeoScript_EveryRequestKind_RunsFromAnOnFinishLambda()
        {
            // TryTrigger("dialogue-direct", () => { Priority.TryTrigger(() => {
            //   Lookup.TryTrigger(entry, () => { Greeting.TryTrigger(); }); }); });
            Pointer reference = Request(DialogueOp.TryTrigger, GreetingId());
            Pointer lookup = GroupRequest(DialogueOp.TryTrigger, "group-lookup", LookupDirectValue(), Lambda(reference));
            Pointer group = GroupRequest(DialogueOp.TryTrigger, "group-priority", onFinish: Lambda(lookup));
            var client = CreateScriptClient(
                Request(DialogueOp.TryTrigger, StringPointer("dialogue-direct"), Lambda(group)));
            var root = CreateScriptDialogues(client);

            Assert.AreEqual(true, RunScript(client, 0));
            for (int i = 0; i < 4; i++)
                root.LastPresented.Dispose();

            CollectionAssert.AreEqual(
                new[] { "dialogue-direct", "dialogue-priority-high", "dialogue-lookup-direct", "dialogue-visit-a" },
                root.Presented.ConvertAll(dialogue => dialogue.Id));
        }

        [Test]
        public void NeoScript_OnFinish_WritesThroughThisAfterTheDialogueEnds()
        {
            // int bonus = 4;
            // root.Dialogues.TryTrigger("dialogue-direct", () => { this.Score = this.Score + bonus; });
            // return root.Dialogues.TryTrigger("dialogue-priority-high", this.TenfoldScore);
            Pointer score = KeyOfPointer(ThisPointer(), "Score");
            Instruction AssignScore(Pointer value) => new AssignInstruction
            {
                type = InstructionKind.Assign,
                target = new WriteTarget
                {
                    pointer = score,
                    typeInfo = IntTypeInfo(),
                    writability = WritabilityKind.Save,
                },
                operatorValue = "=",
                pointer = value,
            };
            var voidType = new VoidTypeInfo
            {
                type = MemberKind.Void,
                required = true,
            };
            var onFinishType = new DelegateTypeInfo
            {
                type = MemberKind.NSDelegate,
                required = false,
                returnTypeInfo = voidType,
                argumentTypes = Array.Empty<TypeInfo>(),
            };
            // A void body's compiled action returns null.
            var actionVoidType = new PrimitiveTypeInfo
            {
                type = MemberKind.Null,
                required = true,
            };
            FunctionWithReturnType closure = ScriptBody(
                actionVoidType,
                AssignScore(ArithmeticPointer(
                    ArithmeticOpKind.Addition,
                    score,
                    new VariablePointer { type = PointerKind.Variable, variableId = "__capture_0_0__" })));
            var bonus = ScriptParameter("__capture_0_0__");
            bonus.typeInfo = IntTypeInfo();
            closure.parameters = new[] { closure.parameters[0], closure.parameters[1], bonus };
            var lambda = new DelegateClosurePointer
            {
                type = PointerKind.DelegateClosure,
                typeInfo = onFinishType,
                action = closure,
                captures = new Pointer[] { new VariablePointer { type = PointerKind.Variable, variableId = "bonus" } },
            };
            var methodGroup = new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = onFinishType,
                    value = new JObject { ["memberId"] = "fn-tenfold", ["valueId"] = null },
                },
            };
            var client = CreateClient(data =>
            {
                data.members["fn-talk"] = InstanceFunction(
                    "fn-talk",
                    "Talk",
                    BoolTypeInfo(),
                    ScriptBody(
                        BoolTypeInfo(),
                        new VariableInstruction
                        {
                            type = InstructionKind.Variable,
                            variable = new Variable
                            {
                                id = "bonus",
                                typeInfo = IntTypeInfo(),
                                pointer = NumberPointer(4),
                            },
                        },
                        new FunctionCallInstruction
                        {
                            type = InstructionKind.FunctionCall,
                            call = Request(DialogueOp.TryTrigger, StringPointer("dialogue-direct"), lambda),
                        },
                        Return(Request(DialogueOp.TryTrigger, StringPointer("dialogue-priority-high"), methodGroup))));
                data.members["fn-tenfold"] = InstanceFunction(
                    "fn-tenfold",
                    "TenfoldScore",
                    voidType,
                    ScriptBody(
                        actionVoidType,
                        AssignScore(ArithmeticPointer(ArithmeticOpKind.Multiplication, score, NumberPointer(10)))));
                data.classes["class-root"].schema["Talk"] = "fn-talk";
                data.classes["class-root"].schema["TenfoldScore"] = "fn-tenfold";
            });
            var root = CreateLoggedDialogues(client, out TestDialogueLogger logger);
            var talk = new NeoMemberNSFunction(client, "fn-talk", null, NeoValueOwnership.Save);

            Assert.AreEqual(true, talk.Invoke("root-save-default-value", Array.Empty<object?>()));
            Assert.AreEqual(1d, SaveScore(client), "onFinish waits for the dialogue to end.");
            root.LastPresented.Dispose();
            CollectionAssert.IsEmpty(logger.Exceptions);
            Assert.AreEqual(5d, SaveScore(client));
            root.LastPresented.Dispose();

            Assert.AreEqual(50d, SaveScore(client));
        }

        [Test]
        public void NeoScript_CanTrigger_MatchesCSharpAndQueuesNothing()
        {
            var client = CreateScriptClient(
                Request(DialogueOp.CanTrigger, StringPointer("dialogue-direct")),
                Request(DialogueOp.CanTrigger, StringPointer("dialogue-condition-false")),
                GroupRequest(DialogueOp.CanTrigger, "group-priority"),
                GroupRequest(DialogueOp.CanTrigger, "group-lookup", LookupDirectValue()),
                Request(DialogueOp.CanTrigger, GreetingId()));
            var root = CreateScriptDialogues(client);
            var expected = new[]
            {
                root.CanTrigger("dialogue-direct"),
                root.CanTrigger("dialogue-condition-false"),
                new TestStandardDialogueGroup(root, "group-priority").CanTrigger(),
                new TestLookupDialogueGroup(root, "group-lookup").CanTrigger(new TestLookupValue("lookup-value-direct")),
                new NeoDialogueReference(client, "dialogue-visit-a").CanTrigger(),
            };

            for (int i = 0; i < expected.Length; i++)
                Assert.AreEqual(expected[i], RunScript(client, i), $"fn-{i}");

            CollectionAssert.AreEqual(new[] { true, false, true, true, true }, expected);
            CollectionAssert.IsEmpty(root.Presented);
            Assert.AreEqual(0, client.ActiveDialogueCount);
        }

        [Test]
        public void NeoScript_CanTriggerInAGetter_RecomputesWhenItsConditionReadChanges()
        {
            var client = CreateClient(data =>
            {
                data.dialogues["dialogue-score-gated"] = Dialogue(
                    "dialogue-score-gated",
                    "Score Gated",
                    "group-standard",
                    conditions: new[]
                    {
                        Condition(BoolExpressionGetter(
                            RootKeyPointer("Save", "Score"),
                            OperatorKind.GreaterThan,
                            NumberPointer(1))),
                    });
                data.members["member-can-gate"] = new NSPropertyMember
                {
                    id = "member-can-gate",
                    projectId = ProjectId,
                    name = "CanGate",
                    kind = MemberKind.NSProperty,
                    code = "compiled test getter",
                    returnTypeInfo = BoolTypeInfo(),
                    getter = ScriptBody(
                        BoolTypeInfo(),
                        Return(Request(DialogueOp.CanTrigger, StringPointer("dialogue-score-gated")))),
                };
                data.classes["class-root"].schema["CanGate"] = "member-can-gate";
            });
            CreateScriptDialogues(client);
            Assert.IsTrue(client.TryGetMember("member-can-gate", out NSPropertyMember? getter));
            var node = new NeoMemberNSProperty(client, getter!, null, NeoValueOwnership.Save);
            Assert.AreEqual(false, node.Compute("root-save-default-value").value);
            Assert.IsTrue(client.TryGetMember("member-score", out Member? score));

            Assert.IsTrue(client.TryWriteLeaf(
                NeoValueOwnership.Save,
                new NumberMemberValue { id = "score-default-value", value = 5 },
                score!,
                "value"));

            Assert.AreEqual(true, node.Compute("root-save-default-value").value);
        }

        /// <summary>
        /// P105 §2.5. The .NET half of the dialogue request parity gate, over a
        /// verbatim copy of the fixture the web evaluator runs.
        /// </summary>
        [Test]
        public void NeoScript_RequestsMatchTheSharedParityFixture()
        {
            NeoClient client = CreateClient();
            TestDialogues root = CreateLoggedDialogues(client, out _);
            root.OnTrigger -= root.Present;
            NSGetterEvaluator.Context ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            var cases = (JArray)JObject.Parse(NeoScriptDialogueRequestParityFixture.Json)["evaluateCases"]!;
            Assert.AreEqual(7, cases.Count, "The vendored fixture lost or gained cases.");

            foreach (JObject testCase in cases)
            {
                string name = testCase["name"]!.Value<string>()!;
                var getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = testCase["pointer"]!.ToObject<Pointer>()!,
                        },
                    },
                    typeInfo = BoolTypeInfo(),
                };
                if (testCase["expectedError"] is JToken expectedError)
                {
                    var error = Assert.Catch<NSGetterRuntimeError>(() => NSGetterEvaluator.Evaluate(getter, ctx), name);
                    Assert.AreEqual(expectedError.Value<string>(), error.Message, name);
                    continue;
                }
                Assert.AreEqual(testCase["expectedResult"]!.ToObject<bool?>(), NSGetterEvaluator.Evaluate(getter, ctx), name);
            }
            CollectionAssert.IsEmpty(root.Presented);
        }

        // Each body is the return value of a static NeoScript function `fn-{i}`.
        // root.Save.Greeting is a NeoDialogueReference to dialogue-visit-a.
        private static NeoClient CreateScriptClient(params Pointer[] bodies)
        {
            return CreateClient(data =>
            {
                for (int i = 0; i < bodies.Length; i++)
                {
                    data.members[$"fn-{i}"] = new NSFunctionMember
                    {
                        id = $"fn-{i}",
                        projectId = ProjectId,
                        name = $"Fn{i}",
                        kind = MemberKind.NSFunction,
                        code = "compiled test function",
                        returnTypeInfo = BoolTypeInfo(),
                        argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                        Dispatch = NeoFunctionDispatchKind.Synchronous,
                        Modifier = NeoMemberModifierKind.Static,
                        action = ScriptBody(BoolTypeInfo(), Return(bodies[i])),
                    };
                }
                data.members["member-greeting"] = new DialogueLookupMember
                {
                    id = "member-greeting",
                    projectId = ProjectId,
                    name = "Greeting",
                    kind = MemberKind.DialogueLookup,
                };
                data.classes["class-root"].schema["Greeting"] = "member-greeting";
                ((ObjectMemberValue)data.values["root-save-default-value"]).value!["Greeting"] = "greeting-value";
                data.values["greeting-value"] = new ArrayMemberValue
                {
                    id = "greeting-value",
                    value = new[] { "dialogue-visit-a" },
                };
            });
        }

        private static NSFunctionMember InstanceFunction(
            string id,
            string name,
            TypeInfo returnType,
            FunctionWithReturnType action)
        {
            return new NSFunctionMember
            {
                id = id,
                projectId = ProjectId,
                name = name,
                kind = MemberKind.NSFunction,
                code = "compiled test function",
                returnTypeInfo = returnType,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = NeoFunctionDispatchKind.Synchronous,
                action = action,
            };
        }

        private static double SaveScore(NeoClient client)
        {
            var read = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                instructions = new Instruction[] { Return(RootKeyPointer("Save", "Score")) },
                typeInfo = IntTypeInfo(),
            };
            NSGetterEvaluator.Context ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            ctx.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, ctx));
            return Convert.ToDouble(NSGetterEvaluator.Evaluate(read, ctx));
        }

        [Test]
        public void TerminalRequestsAreBoundedPerDrain()
        {
            const string a = "dialogue-action-assign", b = "dialogue-action-assign-compound";
            using var client = CreateClient(data =>
            {
                foreach (var id in new[] { a, b })
                {
                    var node = (DialogueActionsNode)data.dialogues[id].nodes["actions-start"];
                    var logic = (UILogicAction)((DialogueLogicEditMemberAction)node.actions[0]).logic;
                    logic.action.instructions = new Instruction[] {new FunctionCallInstruction
                    {
                        type=InstructionKind.FunctionCall, call=Request(DialogueOp.TryTrigger,StringPointer(id == a ? b : a))
                    }};
                    node.toNodeId = null;
                }
            });
            var root = CreateLoggedDialogues(client, out var logger);
            root.OnTrigger += d => { if (root.Presented.Count > 64) d.Dispose(); };
            Assert.IsTrue(root.TryTrigger(a));
            Assert.AreEqual(32, root.Presented.Count);
            Assert.AreEqual(1, logger.Warnings.Count);
            StringAssert.Contains(a, logger.Warnings[0]);
            StringAssert.Contains(b, logger.Warnings[0]);
            Assert.IsTrue(root.TryTrigger(b));
            Assert.AreEqual(64, root.Presented.Count);
            Assert.Zero(client.ActiveDialogueCount);
        }

        [Test]
        public void PresenterDisposalAndCompletionCallbacksShareTheGuard()
        {
            using var client = CreateClient();
            var root = CreateLoggedDialogues(client, out var logger);
            root.OnTrigger += d => d.Dispose();
            int callbacks = 0;
            bool accepted = true;
            void Again()
            {
                if (++callbacks < 20)
                    accepted = root.TryTrigger("dialogue-direct", Again);
            }
            Assert.IsTrue(root.TryTrigger("dialogue-direct", Again));
            Assert.IsFalse(accepted);
            Assert.AreEqual(16, callbacks);
            Assert.AreEqual(1, logger.Warnings.Count);
            Assert.IsTrue(root.TryTrigger("dialogue-direct"));
        }

        [Test]
        public void WaitingAtTheLimitGivesTheNextClickAFreshTurn()
        {
            using var client = CreateClient();
            var root = CreateLoggedDialogues(client, out var logger);
            NeoDialogueTextNode? waiting = null;
            root.OnTrigger += dialogue =>
            {
                if (root.Presented.Count < 16)
                    dialogue.Dispose();
                else
                    dialogue.OnShow += node => waiting = node;
            };
            bool accepted = true;
            void Again()
            {
                if (root.Presented.Count < 17)
                    accepted = root.TryTrigger("dialogue-direct", Again);
            }
            Assert.IsTrue(root.TryTrigger("dialogue-direct", Again));
            Assert.AreEqual(16, root.Presented.Count);
            Assert.IsNotNull(waiting);
            waiting!.Next();
            Assert.IsTrue(accepted);
            Assert.AreEqual(17, root.Presented.Count);
            Assert.IsEmpty(logger.Warnings);
        }

        private sealed class GiftRoute : NeoRoutedDialogueGroup
        {
            public GiftRoute(NeoDialoguesBase root) : base(root, "love") { }
            public bool CanTrigger(TestLookupValue npc, TestLookupValue item) => CanTriggerRoute(npc, item);
            public bool TryTrigger(TestLookupValue npc, TestLookupValue item) => TryTriggerRoute(null, npc, item);
        }

        [Test]
        public void InheritedRoutesAreExactAndPreservePrimaryAndInnerTrigger()
        {
            using var client = CreateClient(data =>
            {
                data.dialogueGroups["between"] = new FolderDialogueGroup
                {
                    id = "between",
                    parentDialogueGroupId = "group-lookup",
                    conditions = new[] { Condition(ThisEqualsContextTrigger()) }
                };
                data.dialogueGroups["byItem"] = new LookupDialogueGroup { id = "byItem", parentDialogueGroupId = "between" };
                data.dialogueGroups["love"] = new StandardDialogueGroup { id = "love", parentDialogueGroupId = "byItem" };
                Add("fan-carrot", "lookup-value-direct", "asset-item-value");
                Add("fan-other", "lookup-value-direct", "asset-item-value-b");
                Add("shop-carrot", "asset-item-value", "asset-item-value");
                void Add(string id, string npc, string item)
                {
                    var line = Dialogue(id, id, "love", primaryLinkedValueId: npc, linkedValueIds: npc == item ? new[] { npc } : new[] { npc, item });
                    line.triggerNode.dialogueGroupSettings!.route = new[]
                    {
                        new DialogueRouteBinding {groupId="group-lookup",valueId=npc},
                        new DialogueRouteBinding {groupId="byItem",valueId=item},
                    };
                    data.dialogues.Add(id, line);
                }
            });
            var root = new TestDialogues(client, valueResolver: id => new TestLookupValue(id));
            var group = new GiftRoute(root);
            var fan = new TestLookupValue("lookup-value-direct");
            var carrot = new DerivedTestLookupValue("asset-item-value");
            var other = new TestLookupValue("asset-item-value-b");
            Assert.IsTrue(group.CanTrigger(fan, carrot));
            Assert.IsFalse(group.CanTrigger(carrot, other));
            Assert.IsFalse(root.CanTriggerGroup("love", null, null));
            Assert.IsTrue(group.TryTrigger(fan, carrot));
            Assert.IsFalse(root.TryTrigger("fan-carrot"));
            Assert.AreEqual("fan-carrot", root.LastPresented.Id);
            Assert.AreSame(carrot, root.LastPresented.Context.Trigger);
            Assert.IsTrue(group.TryTrigger(fan, other));
            root.LastPresented.Dispose();
            Assert.AreEqual("fan-other", root.LastPresented.Id);
            Assert.AreSame(other, root.LastPresented.Context.Trigger);
            root.LastPresented.Dispose();
            Assert.IsTrue(root.TryTrigger("fan-carrot"));
            Assert.AreEqual(fan.valueId, ((TestLookupValue)root.LastPresented.Context.Primary!).valueId);
            Assert.AreEqual(carrot.valueId, ((TestLookupValue)root.LastPresented.Context.Trigger!).valueId);
            root.LastPresented.Dispose();
            Assert.IsTrue(group.TryTrigger(carrot, carrot));
            Assert.AreEqual("shop-carrot", root.LastPresented.Id);
        }

        [Test]
        public void QueuedGiftKeepsItsWinnerAndLinksWhenVisitHistoryChanges()
        {
            const string npc = "lookup-value-direct", item = "asset-item-value";
            using var client = CreateClient(data =>
            {
                data.dialogueGroups["byItem"] = new LookupDialogueGroup { id = "byItem", parentDialogueGroupId = "group-lookup" };
                data.dialogueGroups["love"] = new StandardDialogueGroup { id = "love", parentDialogueGroupId = "byItem" };
                foreach (var id in new[] { "first", "second" })
                {
                    var line = Dialogue(id, id, "love", primaryLinkedValueId: npc, linkedValueIds: new[] { npc, item });
                    line.triggerNode.dialogueGroupSettings!.route = new[]
                    {
                        new DialogueRouteBinding { groupId = "group-lookup", valueId = npc },
                        new DialogueRouteBinding { groupId = "byItem", valueId = item },
                    };
                    line.nodes["text-start"] = TextNode("text-start", id == "first" ? "A Weird carrot!" : "Another carrot!");
                    data.dialogues.Add(id, line);
                }
            });
            var store = new TestMemoryStore();
            store.GetOrCreateTestDialogueMemory("second").VisitCount = 1;
            var root = new TestDialogues(client, memoryStore: store, valueResolver: id => new TestLookupValue(id));
            var group = new GiftRoute(root);
            var fan = new TestLookupValue(npc);
            var carrot = new DerivedTestLookupValue(item);
            NeoDialogueTextNode? shown = null;
            root.OnTrigger += dialogue => dialogue.OnShow += node => shown = node;

            Assert.IsTrue(root.TryTrigger("dialogue-direct"));
            Assert.IsTrue(group.TryTrigger(fan, carrot));
            Assert.Zero(root.VisitCount("first"));
            store.GetOrCreateTestDialogueMemory("first").VisitCount = 5;
            shown!.Next();
            Assert.AreEqual("first", root.LastPresented.Id);
            Assert.AreEqual("A Weird carrot!", shown.Text);
            Assert.AreSame(carrot, root.LastPresented.Context.Trigger);
            Assert.AreEqual(item, ((TestLookupValue)root.LastPresented.Context.LinkedValues[item]!).valueId);
            Assert.AreEqual(6, root.VisitCount("first"));
            shown.Next();
            Assert.IsTrue(group.TryTrigger(fan, carrot));
            Assert.AreEqual("second", root.LastPresented.Id);
        }

        [TestCase("direct", "dialogue-direct")]
        [TestCase("standard", "dialogue-priority-high")]
        [TestCase("lookup", "dialogue-lookup-direct")]
        [TestCase("ineligible", null)]
        [TestCase("self", null)]
        [TestCase("terminal", "dialogue-direct")]
        public void TriggerActionContinuesInOrder(string kind, string? expected)
        {
            const string a = "dialogue-action-assign";
            var client = CreateClient(d =>
            {
                var actions = (DialogueActionsNode)d.dialogues[a].nodes["actions-start"];
                var logic = (UILogicAction)((DialogueLogicEditMemberAction)actions.actions[0]).logic;
                var call = kind switch
                {
                    "standard" => GroupRequest(DialogueOp.TryTrigger, "group-priority"),
                    "lookup" => GroupRequest(DialogueOp.TryTrigger, "group-lookup", LookupDirectValue()),
                    _ => Request(DialogueOp.TryTrigger, StringPointer(kind == "self" ? a : kind == "ineligible" ? "dialogue-condition-false" : "dialogue-direct"))
                };
                logic.action.instructions = new Instruction[] { new FunctionCallInstruction { type = InstructionKind.FunctionCall, call = call } };
                if (kind == "terminal")
                    actions.toNodeId = null;
            });
            var root = CreateScriptDialogues(client);
            var events = new List<string>();
            NeoDialogueTextNode? shown = null;
            root.OnTrigger += d =>
            {
                events.Add("trigger " + d.Id + " " + d.State);
                d.OnShow += n => { shown = n; events.Add("show " + n.Id); };
                d.OnError += e => events.Add("ERROR " + e);
            };
            Assert.IsTrue(root.TryTrigger(a, () => events.Add("finish A")));
            if (kind != "terminal")
            {
                CollectionAssert.AreEqual(new[] { "trigger " + a + " Created", "show text-after-action" }, events);
                shown!.Next();
            }
            int offset = kind == "terminal" ? 1 : 2;
            Assert.AreEqual("finish A", events[offset]);
            Assert.AreEqual(offset + (expected == null ? 1 : 3), events.Count);
            if (expected != null)
                Assert.AreEqual("trigger " + expected + " Created", events[offset + 1]);
            client.Dispose();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TriggerActionUsesGeneratedPrimaryAfterDeferredCall(bool nested)
        {
            const string primary = "v-dict";
            const string speaker = "v-elem-champion-fire";
            var client = NeoTestSaveStack.LoadClient(LoadFixture("synth-example.json"));
            var data = client.ProjectDataForRuntime;
            var wait = DeferredScoreMember();
            data.members.Add(wait.id, wait);
            data.classes["class-root"].schema!.Add(wait.name, wait.id);
            data.dialogueGroups["heroes"] = new LookupDialogueGroup { id = "heroes" };
            var response = nested
                ? Dialogue("response", "Response", "pairs", linkedValueIds: new[] { speaker, primary })
                : Dialogue("response", "Response", "heroes", primary);
            if (nested)
            {
                data.dialogueGroups["pairs"] = new LookupDialogueGroup { id = "pairs", parentDialogueGroupId = "heroes" };
                response.triggerNode!.dialogueGroupSettings!.route = new[]
                {
                    new DialogueRouteBinding { groupId = "heroes", valueId = speaker },
                    new DialogueRouteBinding { groupId = "pairs", valueId = primary },
                };
            }
            data.dialogues.Add(response.id, response);

            Pointer RequestResponse(string op) => nested
                ? GroupRequest(op, "pairs", inputs: new[]
                {
                    new ReferencePointer { type = PointerKind.Reference, valueId = speaker },
                    ThisPointer(),
                })
                : GroupRequest(op, "heroes", ThisPointer());
            DialogueLogicEditMemberAction Call(string id, Pointer call) => EditAction(id, ActionFunction(new Instruction[]
            {
                new FunctionCallInstruction { type = InstructionKind.FunctionCall, call = call },
            }));
            var source = Dialogue("source", "Source", "dialogue-group-standard",
                primaryLinkedValueId: primary, textPrimaryLinkedValueId: speaker,
                linkedValueIds: new[] { primary, speaker });
            source.nodes["text-start"].toNodeId = "actions";
            source.nodes["actions"] = new DialogueActionsNode
            {
                id = "actions",
                type = DialogueNodeType.Actions,
                actions = new DialogueAction[] { Call("wait", DeferredScoreCall()), Call("request", RequestResponse(DialogueOp.TryTrigger)) },
            };
            data.dialogues.Add(source.id, source);

            var logger = new TestDialogueLogger();
            using var project = new Synth.TestProjectNeo(client, new NeoDialogueRuntimeOptions { Logger = logger });
            var presented = new List<NeoDialogue>();
            var check = Condition(ScriptBody(BoolTypeInfo(), Return(RequestResponse(DialogueOp.CanTrigger))));
            bool eligible = false;
            NeoDeferredFunction<int>? pending = null;
            client.RegisterDeferredNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoDeferredNativeFunctionInvoker>
            {
                ["member-deferred-score"] = (_, _, _, _, deferred) =>
                {
                    // Reenter the evaluator while the first action owns the outer scope.
                    eligible = NeoDialogueConditionEvaluator.EvaluateAll(client, new[] { check }, presented[0].Context);
                    pending = NeoDeferredFunction<int>.From(deferred);
                },
            });
            NeoDialogueTextNode? text = null;
            project.Dialogues.OnTrigger += dialogue =>
            {
                presented.Add(dialogue);
                dialogue.OnShow += node => text = node;
            };
            Assert.IsTrue(project.Dialogues.TryTrigger(source.id));
            Assert.IsEmpty(logger.Exceptions);
            Assert.IsNotNull(text);
            Assert.IsInstanceOf<Synth.Hero>(text!.Primary);
            Assert.AreEqual(speaker, ((Synth.Hero)text.Primary!).valueId);
            text.Next();
            Assert.IsEmpty(logger.Exceptions);
            Assert.AreEqual(NeoDialogueState.Paused, presented[0].State);
            Assert.AreEqual(primary, ((Synth.Hero)presented[0].Context.CurrentPrimary!).valueId);
            Assert.AreEqual(1, presented.Count);
            pending!.Complete(0);

            Assert.IsEmpty(logger.Exceptions);
            Assert.IsTrue(eligible);
            Assert.IsEmpty(logger.Warnings);
            CollectionAssert.AreEqual(new[] { "source", "response" }, presented.ConvertAll(d => d.Id));
            Assert.AreEqual(primary, ((Synth.Hero)presented[1].Context.Trigger!).valueId);
            text!.Next();
        }

        [Test]
        public void LookupEligibilityRequiresALiveGeneratedPrimaryFromThisClient()
        {
            const string id = "v-dict";
            var client = NeoTestSaveStack.LoadClient(LoadFixture("synth-example.json"));
            var data = client.ProjectDataForRuntime;
            data.dialogueGroups["heroes"] = new LookupDialogueGroup { id = "heroes" };
            data.dialogues["response"] = Dialogue("response", "Response", "heroes", id);
            using var other = new Synth.TestProjectNeo(NeoTestSaveStack.LoadClient(LoadFixture("synth-example.json")));
            using var project = new Synth.TestProjectNeo(client);
            var check = Condition(ScriptBody(BoolTypeInfo(), Return(GroupRequest(DialogueOp.CanTrigger, "heroes", ThisPointer()))));
            bool Eligible(Synth.Hero primary) => NeoDialogueConditionEvaluator.EvaluateAll(client, new[] { check },
                new NeoDialogueContext("source", null, null, primary, new Dictionary<string, object?>()));

            var local = (Synth.Hero)project.ResolveValue(id)!;
            var foreign = (Synth.Hero)other.ResolveValue(id)!;
            Assert.AreEqual(local.valueId, foreign.valueId);
            Assert.IsTrue(Eligible(local));
            Assert.IsFalse(Eligible(foreign));
            local.Dispose();
            Assert.IsFalse(Eligible(local));
            Assert.IsTrue(Eligible((Synth.Hero)project.ResolveValue(id)!));
        }

        [Test]
        public void ThreeLookupActionPreservesTheInnermostTriggerAndResolvesTheWholeRoute()
        {
            const string source = "dialogue-action-assign";
            const string destination = "gift-witness";
            using var client = CreateClient(data =>
            {
                data.dialogueGroups["item"] = new LookupDialogueGroup { id = "item", parentDialogueGroupId = "group-lookup" };
                data.dialogueGroups["witness"] = new LookupDialogueGroup { id = "witness", parentDialogueGroupId = "item" };
                var line = Dialogue(destination, destination, "witness", linkedValueIds: new[] { "lookup-value-direct", "asset-item-value", "asset-item-value-b" });
                line.triggerNode.dialogueGroupSettings!.route = new[]{
                    new DialogueRouteBinding{groupId="group-lookup",valueId="lookup-value-direct"},
                    new DialogueRouteBinding{groupId="item",valueId="asset-item-value"},
                    new DialogueRouteBinding{groupId="witness",valueId="asset-item-value-b"}
                };
                data.dialogues.Add(destination, line);
                var node = (DialogueActionsNode)data.dialogues[source].nodes["actions-start"];
                var logic = (UILogicAction)((DialogueLogicEditMemberAction)node.actions[0]).logic;
                var call = GroupRequest(DialogueOp.TryTrigger, "witness", inputs: new[]
                {
                    LookupDirectValue(),
                    new ReferencePointer { type = PointerKind.Reference, valueId = "asset-item-value" },
                    new ReferencePointer { type = PointerKind.Reference, valueId = "asset-item-value-b" },
                });
                logic.action.instructions = new Instruction[] { new FunctionCallInstruction { type = InstructionKind.FunctionCall, call = call } };
                node.toNodeId = null;
            });
            var root = CreateScriptDialogues(client);
            Assert.IsTrue(root.TryTrigger(source));
            Assert.AreEqual(destination, root.LastPresented.Id);
            Assert.AreEqual("asset-item-value-b", client.dialogues[destination].triggerNode.dialogueGroupSettings!.route![2].valueId);
            Assert.IsNotNull(root.LastPresented.Context.Trigger);
            root.LastPresented.Dispose();
            Assert.IsTrue(root.TryTrigger(destination));
        }

        [Test]
        public void DistinctDialoguesDoNotConsumeEachOthersSynchronousLimit()
        {
            const int length = 64;
            using var client = CreateClient(data =>
            {
                for (int i = 0; i < length; i++)
                {
                    var id = $"step-{i}";
                    data.dialogues.Add(id, Dialogue(id, id, "group-priority"));
                }
            });
            var root = CreateLoggedDialogues(client, out var logger);
            root.OnTrigger += d => d.Dispose();
            int step = 0;
            void Next()
            {
                if (++step < length)
                    root.TryTrigger($"step-{step}", Next);
            }
            Assert.IsTrue(root.TryTrigger("step-0", Next));
            Assert.AreEqual(length, step);
            Assert.IsEmpty(logger.Warnings);
        }

        [Test]
        public void SparseRoutedGroupsOnlyResolveOnePairsLinks()
        {
            using var client = CreateClient(data =>
            {
                data.dialogueGroups["items"] = new LookupDialogueGroup { id = "items", parentDialogueGroupId = "group-lookup" };
                for (int i = 0; i < 11000; i++)
                {
                    var id = i < 1000 ? $"npc-{i}" : $"item-{i - 1000}";
                    data.values.Add(id, new ObjectMemberValue { id = id, createdAt = Now, updatedAt = Now, value = new Dictionary<string, string>() });
                }
                for (int i = 0; i < 20; i++)
                {
                    var npc = $"npc-{i * 50}";
                    var item = $"item-{i * 500}";
                    var id = $"line-{i}";
                    var line = Dialogue(id, id, "items", linkedValueIds: new[] { npc, item }, conditions: new[] { Condition(ThisEqualsContextTrigger()) });
                    line.triggerNode.dialogueGroupSettings!.route = new[] { new DialogueRouteBinding { groupId = "group-lookup", valueId = npc }, new DialogueRouteBinding { groupId = "items", valueId = item } };
                    data.dialogues.Add(id, line);
                }
            });
            var resolved = new HashSet<string>();
            var root = new TestDialogues(client, valueResolver: id => { resolved.Add(id); return new TestLookupValue(id); });
            var npc = new TestLookupValue("npc-950");
            Assert.IsFalse(root.RequestRoute("items", new object[] { npc, new TestLookupValue("item-0") }, null, false, null));
            Assert.IsEmpty(resolved);
            Assert.IsTrue(root.RequestRoute("items", new object[] { npc, new TestLookupValue("item-9500") }, null, true, null));
            Assert.AreEqual("line-19", root.LastPresented.Id);
            CollectionAssert.AreEquivalent(new[] { "npc-950", "item-9500" }, resolved);
        }

        private static TestDialogues CreateScriptDialogues(NeoClient client)
        {
            return new TestDialogues(
                client,
                valueResolver: valueId => ResolveClientValue(client, valueId));
        }

        private static object? RunScript(NeoClient client, int index)
        {
            return new NeoMemberNSFunction(client, $"fn-{index}", null, NeoValueOwnership.Save).InvokeStatic();
        }

        private static Pointer Request(string op, Pointer dialogueId, Pointer? onFinish = null)
        {
            return new FunctionPointer
            {
                type = PointerKind.Function,
                function = new DialogueFunction
                {
                    type = FunctionKind.Dialogue,
                    info = new FunctionDialogueInfo
                    {
                        op = op,
                        dialogueIdPointer = dialogueId,
                        onFinishPointer = onFinish,
                    },
                },
            };
        }

        private static Pointer GroupRequest(
            string op, string groupId, Pointer? value = null, Pointer? onFinish = null, Pointer[]? inputs = null)
        {
            return new FunctionPointer
            {
                type = PointerKind.Function,
                function = new DialogueGroupFunction
                {
                    type = FunctionKind.DialogueGroup,
                    info = new FunctionDialogueGroupInfo
                    {
                        op = op,
                        groupId = groupId,
                        valuePointer = value,
                        valuePointers = inputs,
                        onFinishPointer = onFinish,
                    },
                },
            };
        }

        private static Pointer LookupDirectValue()
        {
            return new ReferencePointer
            {
                type = PointerKind.Reference,
                valueId = "lookup-value-direct",
            };
        }

        // root.Save.Greeting.TryTrigger() reads the reference's id at index 0.
        private static Pointer GreetingId()
        {
            return new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf
                {
                    pointer = RootKeyPointer("Save", "Greeting"),
                    key = NumberPointer(0),
                },
            };
        }

        // () => { call; }
        private static Pointer Lambda(Pointer call)
        {
            var voidType = new PrimitiveTypeInfo
            {
                type = MemberKind.Null,
                required = false,
            };
            return new DelegateClosurePointer
            {
                type = PointerKind.DelegateClosure,
                typeInfo = new DelegateTypeInfo
                {
                    type = MemberKind.NSDelegate,
                    required = true,
                    returnTypeInfo = voidType,
                    argumentTypes = Array.Empty<TypeInfo>(),
                },
                action = ScriptBody(
                    voidType,
                    new FunctionCallInstruction
                    {
                        type = InstructionKind.FunctionCall,
                        call = call,
                    }),
                captures = Array.Empty<Pointer>(),
            };
        }

        private static FunctionWithReturnType ScriptBody(TypeInfo returnType, params Instruction[] instructions)
        {
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[] { ScriptParameter("__this__"), ScriptParameter("__root__") },
                instructions = instructions,
                typeInfo = returnType,
            };
        }

        private static Variable ScriptParameter(string id)
        {
            return new Variable
            {
                id = id,
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.Null,
                    required = true,
                },
                pointer = new VariablePointer
                {
                    type = PointerKind.Variable,
                    variableId = id,
                },
            };
        }

        private static ReturnInstruction Return(Pointer pointer)
        {
            return new ReturnInstruction
            {
                type = InstructionKind.Return,
                pointer = pointer,
            };
        }
    }
}
