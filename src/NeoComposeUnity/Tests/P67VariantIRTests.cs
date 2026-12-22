#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Tests
{
    /// <summary>
    /// P67 §4.1/§4.2 executed through the compiled IR — the on-device half of
    /// compiler revisions 10-11's `variant` pointer and its two intrinsics.
    ///
    /// <para>The fixture hand-builds variant graphs because that is the only
    /// way to reach the evaluator arms without a live push; the graphs are the
    /// shape the CLI actually emits (a materialized value map, no `init`).</para>
    /// </summary>
    public class P67VariantIRTests
    {
        private const string ProjectId = "p67";
        private const string WidgetClassId = "widget-class";
        private const string VariantClassId = "neo-variant-class";
        private const string BoxClassId = "box-class";
        private const string TagClassId = "tag-class";
        private const string RewardInterfaceId = "reward-interface";
        private const string LookupFolderId = "lookup-folder";
        private const string LookupCollectionMemberId = "lookup-catalog";
        private const string LookupCollectionValueId = "value-catalog";

        [TestCase(null, null, null, null, true)]
        [TestCase("variant-up", null, "variant-up", null, true)]
        [TestCase("variant-up", null, "variant-down", null, false)]
        [TestCase(null, null, "variant-up", null, false)]
        [TestCase("variant-up", "row-a", "variant-up", "row-a", true)]
        [TestCase("variant-up", "row-a", "variant-up", "row-b", false)]
        [TestCase("variant-up", null, "variant-up", "row-a", false)]
        public void VariantEqualityComparesSelection(
            string? leftVariant, string? leftRow, string? rightVariant, string? rightRow, bool expected)
        {
            using NeoClient client = LoadClient();
            foreach (string operation in new[] { OperatorKind.EqualTo, OperatorKind.DoesNotEqual })
            {
                Pointer pointer = new OperationPointer
                {
                    type = PointerKind.Operation,
                    operation = new BooleanOperation
                    {
                        type = OperationKind.Boolean,
                        expression = new BooleanExpression
                        {
                            condition = new Condition
                            {
                                type = operation,
                                reference = true,
                                operand1 = VariantRef(WidgetClassId, leftVariant, leftRow),
                                operand2 = VariantRef(WidgetClassId, rightVariant, rightRow),
                            },
                        },
                    },
                };
                var getter = Getter(Return(pointer));
                getter.typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true };
                Assert.That(NSGetterEvaluator.Evaluate(getter, Context(client)),
                    Is.EqualTo(operation == OperatorKind.EqualTo ? expected : !expected));
            }
        }

        [Test]
        public void VariantEqualityReadsReferencedSelection()
        {
            using NeoClient client = LoadClient();
            var ctx = Context(client);
            var slot = new NSSlotReference("value-target-chosen", null, null, null);
            var same = new NeoVariantReference(WidgetClassId, "variant-up");
            var other = new NeoVariantReference(WidgetClassId, "variant-down");
            Assert.That(NSGetterEvaluator.ReferenceEqual(slot, same, ctx), Is.True);
            Assert.That(NSGetterEvaluator.ReferenceEqual(same, slot, ctx), Is.True);
            Assert.That(NSGetterEvaluator.ReferenceEqual(slot, other, ctx), Is.False);
            Assert.That(NSGetterEvaluator.ReferenceEqual(slot, null, ctx), Is.False);
        }

        [Test]
        public void VariantIdentityIncludesClassAndDistinguishesNull()
        {
            using NeoClient client = LoadClient();
            var ctx = Context(client);
            var selection = new NeoVariantReference(WidgetClassId, null);
            Assert.That(NSGetterEvaluator.ReferenceEqual(selection,
                new NeoVariantReference(BoxClassId, null), ctx), Is.False);
            Assert.That(NSGetterEvaluator.ReferenceEqual(selection, null, ctx), Is.False);
            Assert.That(NSGetterEvaluator.ReferenceEqual(null, selection, ctx), Is.False);
            Assert.That(NSGetterEvaluator.ReferenceEqual(null, null, ctx), Is.True);
        }

        // -------------------------------------------------------------------
        // §3.3 — one variant's initialize delegating to another's Initialize.
        // -------------------------------------------------------------------

        [Test]
        public void VariantInitialize_DelegatesToAnotherVariantsInitialize()
        {
            NeoClient client = LoadClient();

            // Variant "Down" declares `initialize: () => Widget.Variants.Up.Initialize()`.
            // "Up" constructs the widget and labels it.
            VariantRecord down = client.variants["variant-down"];
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client,
                WidgetClassId,
                down);

            Assert.IsNotNull(node.value);
            Assert.AreEqual(WidgetClassId, node.value!.classId);
            // "Up" built it; "Down"'s own Overrides then refined it, proving the
            // delegated construction and the delegating variant's declarative
            // half both ran, in that order (§4.1 steps 1 then 2).
            Assert.AreEqual("down", ReadLabel(client, node));
        }

        [Test]
        public void VariantInitializeCanApplyItselfToTheObjectItJustConstructed()
        {
            ProjectData data = BuildVariantProjectData();
            data.values["value-up-initialize"] = Closure("value-up-initialize",
                Return(VariantApplyPointer(ClassConstructorPointer(WidgetClassId),
                    VariantRef(WidgetClassId, "variant-up"))));
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-up"]);

            Assert.AreEqual("up", ReadLabel(client, node));
            Assert.AreEqual("apply-ran", ReadRowMember(client, node.value!.id, "Trace"));
        }

        [Test]
        public void VariantRecordClosesItsOpenGenericGraph()
        {
            ProjectData data = BuildVariantProjectData();
            data.classes[VariantClassId].genericParams = new List<GenericParamDeclaration>
            {
                new() { id = "target-param", name = "TObject" },
            };
            data.members["variant-overrides"] = new GenericMember
            {
                id = "variant-overrides",
                name = "Overrides",
                kind = MemberKind.Generic,
                genericParamId = "target-param",
                Payload = NeoMemberPayloadKind.Partial,
            };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-up"]);

            Assert.AreEqual("up", ReadLabel(client, node));
        }

        /// <summary>
        /// #638: Initialize() builds the instance as its root's first
        /// expansion, so the constructor runs once and nothing replays it.
        /// </summary>
        [Test]
        public void VariantInitializeDoesNotReplayItsFreshConstruction()
        {
            using NeoClient client = LoadClient();
            int before = client.VirtualConstructionCount;
            var node = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-up"]);
            Assert.AreEqual("up", ReadLabel(client, node));
            Assert.AreEqual(1, client.VirtualConstructionCount - before, "Recording creation provenance must not reconstruct a fresh instance.");
        }

        [Test]
        public void InterleavedSpawnsShareOnlyImmutableConstructionInputs()
        {
            using NeoClient client = LoadClient();
            client.RunTransaction(() =>
            {
                var first = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-up"]);
                first.Get<NeoMemberStringWritable>("Label").Set("changed");
                var other = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-plain"]);
                int before = client.VirtualConstructionCount;
                var second = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-up"]);

                Assert.AreEqual(before, client.VirtualConstructionCount);
                Assert.AreNotEqual(first.value!.id, second.value!.id);
                Assert.AreEqual("changed", ReadLabel(client, first));
                Assert.AreEqual("plain", ReadLabel(client, other));
                Assert.AreEqual("up", ReadLabel(client, second));
            });
        }

        [Test]
        public void ImmutableVariantInputsSurviveTransactionsButNotSchemaChanges()
        {
            using NeoClient client = LoadClient();
            void Spawn(string id) => client.RunTransaction(() =>
            {
                var node = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants[id]);
                Assert.AreEqual(id == "variant-up" ? "up" : "plain", ReadLabel(client, node));
                node.Get<NeoMemberStringWritable>("Label").Set("changed");
            });

            Spawn("variant-up");
            Spawn("variant-plain");
            int before = client.VirtualConstructionCount;
            Spawn("variant-up");
            Assert.AreEqual(before, client.VirtualConstructionCount);
            client.InvalidateSchemaResolutionCaches();
            Spawn("variant-up");
            Assert.AreEqual(before + 1, client.VirtualConstructionCount);
        }

        [Test]
        public void FailedVariantConstructorLeavesNoCommittedPlacementEdges()
        {
            using var client = LoadClient();
            var receiver = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-up"]);
            var temporary = new ObjectMemberValue
            {
                id = "candidate-widget",
                classId = WidgetClassId,
                value = new Dictionary<string, string>(),
            };
            var arguments = new Dictionary<string, JToken?> { ["source"] = receiver.value!.id };
            const NeoValueOwnership store = NeoValueOwnership.Session;
            Assert.IsNull(client.IndexedPlacementChildren(store, temporary.id));
            Assert.Throws<OperationCanceledException>(() => client.PrepareVariantApply(receiver, _ =>
            {
                client.PublishConstructedSessionRows(new List<MemberValue> { temporary });
                client.StampLiveConstructionProvenance(temporary, NeoValueOwnership.Session, null, arguments);
                Assert.AreSame(temporary, client.sessionValues[temporary.id]);
                throw new OperationCanceledException();
            }));
            Assert.IsFalse(client.sessionValues.ContainsKey(temporary.id));
            Assert.IsNull(client.IndexedPlacementChildren(store, temporary.id));
        }

        [Test]
        public void BaseInitializeStillRejectsImmutableOnlyClasses()
        {
            var data = BuildVariantProjectData();
            data.classes[WidgetClassId].allowedStorage = NeoMemberStorage.Immutable;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var error = Assert.Throws<InvalidOperationException>(() =>
                NeoVariantSupport.InitializeNode(client, WidgetClassId, null));
            StringAssert.Contains("Cannot construct immutable-only class", error!.Message);
        }

        [TestCase(null)]
        [TestCase("variant-down")] // Down initializes Up in its own replay.
        public void BaseAndNestedInitializeConstructOnceThroughAdoptionAndSwap(string? variant)
        {
            ProjectData data = BuildVariantProjectData();
            AddHeldWidget(data);
            // Use the declared-constructor path counted by ConstructorRunCount.
            data.values["value-up-initialize"] = Closure("value-up-initialize", Return(new FunctionPointer
            {
                type = PointerKind.Function,
                function = new DeclaredConstructorFunction
                {
                    type = FunctionKind.DeclaredConstructor,
                    info = new DeclaredConstructorInfo
                    {
                        schemaClassInfo = ClassType(WidgetClassId),
                        args = Array.Empty<DeclaredConstructorArgument>(),
                        fields = Array.Empty<FunctionClassConstructorField>(),
                    },
                },
            }));
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            int before = client.ConstructorRunCount(WidgetClassId);
            var node = NeoVariantSupport.InitializeNode(client, WidgetClassId, variant is null ? null : client.variants[variant]);
            Assert.AreEqual(before + 1, client.ConstructorRunCount(WidgetClassId), "Initialize");
            client.save.SetSerializedValue("Held", NeoValueWritePayload.FromValueReference(node.value!.id));
            var held = client.save.Get<NeoMemberClassWritable>("Held");
            Assert.AreEqual(variant is null ? "unset" : "down", ReadLabel(client, held));
            Assert.AreEqual(before + 1, client.ConstructorRunCount(WidgetClassId), "Adopt");
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-plain"], held, held.ownership);
            Assert.AreEqual("plain", ReadLabel(client, held));
            Assert.AreEqual(before + 1, client.ConstructorRunCount(WidgetClassId), "Swap");
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: client.SerializeSaveData());
            Assert.AreEqual("plain", ReadLabel(reopened, reopened.save.Get<NeoMemberClass>("Held")));
            Assert.AreEqual(1, reopened.ConstructorRunCount(WidgetClassId), "Cold load");
        }

        [Test]
        public void VariantInitializerReadsEarlierScriptWrites()
        {
            ProjectData data = BuildVariantProjectData();
            data.members["level"] = StringField("level", "Level");
            data.classes["root-class"].schema["Level"] = "level";
            ((ObjectMemberValue)data.values["value-session"]).value!["Level"] = "value-level";
            data.values["value-level"] = StringValue("value-level", "old");
            ((StringMember)data.members["widget-trace"]).defaultValue = new StringMemberValueBase
            {
                init = new InitializerBody
                {
                    code = "root.Session.Level",
                    compiled = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[]
                        {
                            new Variable { id = "__this__", typeInfo = ClassType(WidgetClassId) },
                            new Variable { id = "__root__", typeInfo = ClassType("root-class") },
                        },
                        typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                        instructions = new Instruction[] { Return(PointerKeyOf(VariableMemberRead("__root__", "Session"), "Level")) },
                    },
                },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch("value-level")!;
                batch.Plan.Set(NeoValueOwnership.Session, StringValue("value-level", "new"));
                Assert.IsTrue(client.HasPendingScriptWrites);
                var node = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-up"]);
                Assert.AreEqual("new", node.Get<NeoMemberString>("Trace").value?.value);

                client.ScriptWriteBatch("value-level")!.Plan.Set(NeoValueOwnership.Session, StringValue("value-level", "later"));
                var next = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-up"]);
                Assert.AreEqual("later", next.Get<NeoMemberString>("Trace").value?.value);
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [Test]
        public void FreshVariantRetainsItsRecipeThroughAdoptionAndReload()
        {
            ProjectData data = ClonedBoxProjectData();
            AddHeldWidget(data);
            string saved;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var node = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-up"]);
                Assert.AreEqual("variant-up", node.value!.instanceVariantId);
                client.save.SetSerializedValue("Held", NeoValueWritePayload.FromValueReference(node.value.id));
                var held = client.save.Get<NeoMemberClassWritable>("Held");
                Assert.AreEqual("up", ReadLabel(client, held));
                Assert.AreEqual(1d, held.Get<NeoMemberClassWritable>("Data").Get<NeoMemberIntWritable>("Count").value!.value);
                NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], held, held.ownership);
                Assert.AreEqual("up", ReadLabel(client, held));
                saved = client.SerializeSaveData();
            }
            using NeoClient reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            var restored = reopened.save.Get<NeoMemberClassWritable>("Held");
            Assert.AreEqual("up", ReadLabel(reopened, restored));
            Assert.AreEqual(1d, restored.Get<NeoMemberClassWritable>("Data").Get<NeoMemberIntWritable>("Count").value!.value);
            NeoVariantSupport.ApplyToNode(reopened, reopened.variants["variant-plain"], restored, restored.ownership);
            Assert.AreEqual("plain", ReadLabel(reopened, restored));
            Assert.AreEqual(1d, restored.Get<NeoMemberClassWritable>("Data").Get<NeoMemberIntWritable>("Count").value!.value);
        }

        /// <summary>
        /// #638: a new instance stays sparse until it is adopted. A write
        /// made before then goes with it into the save, whether the save
        /// takes the instance itself or a copy because Session still holds it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void WritesBeforeAdoptionReachTheSave(bool sessionHeld)
        {
            ProjectData data = BuildVariantProjectData();
            AddHeldWidget(data);
            if (sessionHeld)
                AddSessionHeldWidget(data);
            StringMember note = StringField("widget-note", "Note");
            note.Storage = NeoMemberStorage.Inherit;
            data.members[note.id] = note;
            data.classes[WidgetClassId].schema["Note"] = note.id;
            string saved;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var node = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-plain"]);
                if (sessionHeld)
                    client.session.SetSerializedValue("SessionHeld", NeoValueWritePayload.FromValueReference(node.value!.id));
                node.Get<NeoMemberStringWritable>("Note").Set("written");
                client.save.SetSerializedValue("Held", NeoValueWritePayload.FromValueReference(node.value!.id));
                Assert.AreEqual("written", client.save.Get<NeoMemberClass>("Held").Get<NeoMemberString>("Note").value?.value);
                saved = client.SerializeSaveData();
            }
            using NeoClient reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            var held = reopened.save.Get<NeoMemberClass>("Held");
            Assert.AreEqual("written", held.Get<NeoMemberString>("Note").value?.value);
            Assert.AreEqual("plain", ReadLabel(reopened, held));
        }

        /// <summary>
        /// #638: C#'s lookup <c>Initialize(row)</c> records the row it was
        /// given, so the instance constructs once and its save loads.
        /// </summary>
        [Test]
        public void LookupInitializeFromCSharpRecordsItsRow()
        {
            ProjectData data = BuildVariantProjectData();
            AddHeldWidget(data);
            string saved;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data))
            {
                int constructions = client.VirtualConstructionCount;
                var node = NeoVariantSupport.InitializeNode(
                    client, WidgetClassId, client.variants["variant-lookup"], new RowReference("value-target"));
                Assert.AreEqual("value-target", ((ObjectMemberValue)node.value!).instanceVariantRowValueId);
                Assert.AreEqual(1, client.VirtualConstructionCount - constructions);
                client.save.SetSerializedValue("Held", NeoValueWritePayload.FromValueReference(node.value!.id));
                Assert.AreEqual(1, client.VirtualConstructionCount - constructions);
                saved = client.SerializeSaveData();
            }
            using NeoClient reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            var held = (ObjectMemberValue)reopened.save.Get<NeoMemberClass>("Held").value!;
            Assert.AreEqual("variant-lookup", held.instanceVariantId);
            Assert.AreEqual("value-target", held.instanceVariantRowValueId);
        }

        /// <summary>
        /// #638: Initialize()'s construction runs inside its root's first
        /// expansion, but its error is the recipe's own, as before.
        /// </summary>
        [Test]
        public void VariantInitializeThrowsTheRecipesOwnError()
        {
            ProjectData data = BuildVariantProjectData();
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            ((DelegateMemberValue)data.values["value-plain-initialize"]).value!.action!.instructions =
                new Instruction[] { Return(ClassConstructorPointer("missing-variant-class")) };
            int sessionRows = client.sessionValues.Count;

            Exception error = Assert.Catch(() => NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-plain"]))!;

            StringAssert.DoesNotContain("could not replay", error.Message);
            StringAssert.Contains("missing-variant-class", error.Message);
            Assert.AreEqual(sessionRows, client.sessionValues.Count, "A failed Initialize leaves no root.");
        }

        [Test]
        public void VariantInitialize_RunsOverridesButNotApply()
        {
            NeoClient client = LoadClient();
            VariantRecord up = client.variants["variant-up"];

            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client,
                WidgetClassId,
                up);

            // "Up" declares an Apply that would write "applied". §4.1 says the
            // construction path never runs it, so Overrides' "up" survives.
            Assert.AreEqual("up", ReadLabel(client, node));
        }

        // -------------------------------------------------------------------
        // §4.2 — ToVariant through the IR.
        // -------------------------------------------------------------------

        [TestCase(false)]
        [TestCase(true)]
        public void NullableClassOverrideClearsOnInitializeApplyAndReplay(bool objectNullRow)
        {
            ProjectData data = BuildVariantProjectData();
            AddClonedBoxField(data);
            data.members["widget-data"].Requirement = NeoMemberRequirementKind.Optional;
            ((ObjectMemberValue)data.values["value-up-overrides"]).value!["Data"] = "null-data";
            data.values["null-data"] = objectNullRow
                ? new ObjectMemberValue { id = "null-data", value = null }
                : new NullMemberValue { id = "null-data" };
            AddHeldWidget(data);
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var initialized = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-up"]);
                Assert.That(initialized.Get<NeoMemberClass>("Data").value?.value, Is.Null);
                var target = NeoVariantSupport.InitializeNode(client, WidgetClassId, record: null);
                Assert.That(target.Get<NeoMemberClass>("Data").value?.value, Is.Not.Null);
                NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], target, target.ownership);
                Assert.That(target.Get<NeoMemberClass>("Data").value?.value, Is.Null);
                NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], target, target.ownership);
                Assert.That(target.Get<NeoMemberClass>("Data").value?.value, Is.Null);
            }
            ObjectMemberValue saved = ObjectValue("saved-held", WidgetClassId);
            saved.instanceVariantId = "variant-up";
            using NeoClient reloaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: SaveContentHolding(data, saved));
            Assert.That(reloaded.save.Get<NeoMemberClass>("Held").Get<NeoMemberClass>("Data").value?.value, Is.Null);
        }

        [Test]
        public void VariantApply_RunsInPlaceAndReturnsTheReceiver()
        {
            NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);
            string targetId = NewSessionInstance(client);

            object? applied = NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-up")))),
                ctx);

            // §4.2 step 4 — a value, and the receiver's, never a replacement.
            Assert.IsNotNull(applied);
            // P67 §4.2: Apply runs first, then the declarative Label wins.
            // Trace is Apply-only and remains pinned.
            Assert.AreEqual("apply-ran", ReadRowMember(client, targetId, "Trace"));
            Assert.AreEqual("up", ReadRowLabel(client, targetId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                targetId,
                out ObjectMemberValue? root));
            // ToVariant records the layer it applied; the construction stays.
            Assert.AreEqual("variant-up", root!.instanceAppliedVariantId);
            Assert.IsNull(root.instanceVariantId);
        }

        [Test]
        public void VariantApplyKeepsTheCallersCachedChildrenAlive()
        {
            using NeoClient client = LoadClient();
            string targetId = NewSessionInstance(client);
            var member = new ClassMember
            {
                id = "held-widget-view",
                name = "HeldWidget",
                kind = MemberKind.Class,
                DeclaredClassId = WidgetClassId,
            };
            using var held = new NeoMemberClassWritable(client, member, targetId, NeoValueOwnership.Session);
            for (int i = 0; i < 3; i++)
            {
                NSGetterEvaluator.Evaluate(
                    Getter(Return(VariantApplyPointer(Reference(targetId),
                        VariantRef(WidgetClassId, "variant-up")))), Context(client));
                Assert.IsFalse(held.Get<NeoMemberString>("Label").isDisposed,
                    "The temporary ToVariant receiver must not dispose descendants shared with a live view.");
                Assert.AreEqual("up", ReadLabel(client, held));
                Assert.IsFalse(held.Get<NeoMemberString>("Trace").isDisposed);
            }
        }

        /// <summary>
        /// ToVariant restores the root's construction and runs Apply. When
        /// the swap fails after Apply has written, nothing the closure wrote
        /// is published.
        /// </summary>
        [Test]
        public void VariantApplyRejectsAFailedSwapWithoutPublishingItsClosureWrites()
        {
            ProjectData data = BuildVariantProjectData();
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            string targetId = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-plain"]).value!.id;
            var apply = ((DelegateMemberValue)data.values["value-up-apply"]).value!.action!;
            apply.instructions = new List<Instruction>(apply.instructions)
            {
                new ThrowInstruction { type = InstructionKind.Throw, pointer = Literal("apply failed") },
            }.ToArray();
            string beforeSession = Newtonsoft.Json.JsonConvert.SerializeObject(client.sessionValues);
            string beforeSave = client.SerializeSaveData();
            int changes = 0;
            client.OnWritableValueChanged += (_, __) => changes++;

            Assert.Catch<NSGetterRuntimeError>(() => NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(Reference(targetId),
                    VariantRef(WidgetClassId, "variant-up")))), Context(client)));

            Assert.AreEqual(beforeSession, Newtonsoft.Json.JsonConvert.SerializeObject(client.sessionValues));
            Assert.AreEqual(beforeSave, client.SerializeSaveData());
            Assert.AreEqual(0, changes);
        }

        [Test]
        public void VariantApply_ResultsPinAndRepeatedSwapsDoNotGrowTheSession()
        {
            NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);
            string targetId = NewSessionInstance(client);

            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-up")))),
                ctx);

            int firstApplyCount = client.sessionValues.Count;
            Assert.AreEqual("up", ReadRowLabel(client, targetId));

            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-plain")))),
                ctx);
            Assert.AreEqual("plain", ReadRowLabel(client, targetId));

            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-up")))),
                ctx);

            Assert.AreEqual("up", ReadRowLabel(client, targetId));
            Assert.AreEqual(firstApplyCount, client.sessionValues.Count);
        }

        /// <summary>
        /// P67 §4.2 x P75 §6 — the joint contract between an Apply closure's
        /// write and the pin-clear that follows it.
        ///
        /// <para>The FIRST application's closure writes a member the sparse
        /// root has never materialized, so no virtual id exists yet and the
        /// write mints one and lands it in the body. Every application after
        /// that one writes a member the virtual index DOES know, so the write
        /// shadows the deterministic virtual id and leaves the root sparse —
        /// the case where the pin is not a body key at all. Both halves must
        /// be virtual-aware for the declarative Overrides value to win back:
        /// a virtual-blind write forks the member to a random id, and a
        /// virtual-blind clear leaves the wrapper bound to the shadow it just
        /// dropped, which then reads as an authored-empty value.</para>
        ///
        /// <para>The swap in the middle is what puts the member back into the
        /// virtual layer with no shadow of its own, so the LAST application is
        /// the one whose closure writes an already-virtual member.</para>
        /// </summary>
        [Test]
        public void VariantApply_ReappliedClosureWriteToAnOmittedMemberClearsItsPin()
        {
            NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);
            string targetId = NewSessionInstance(client);

            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-up")))),
                ctx);
            int firstApplyCount = client.sessionValues.Count;
            Assert.AreEqual("up", ReadRowLabel(client, targetId));

            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-plain")))),
                ctx);
            Assert.AreEqual("plain", ReadRowLabel(client, targetId));

            // Label is virtual and unshadowed now, so this closure's
            // `Label = "applied"` is a write to an omitted member: it must
            // materialize AT the virtual id rather than mint a second one, and
            // the clear that follows has to find it there.
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(
                targetId,
                "Label",
                out string? virtualLabelId));

            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-up")))),
                ctx);

            Assert.AreEqual(
                "up",
                ReadRowLabel(client, targetId),
                "the declarative Overrides value must win back after the pin is cleared");
            Assert.AreEqual(
                virtualLabelId,
                ReadRowMemberValueId(client, targetId, "Label"),
                "the member must still resolve at its deterministic virtual id");
            Assert.IsFalse(
                client.TryGetValue(NeoValueOwnership.Session, targetId, out ObjectMemberValue? root)
                    && root!.value!.ContainsKey("Label"),
                "clearing the pin must leave the root sparse, not materialize the key");
            Assert.AreEqual(
                firstApplyCount,
                client.sessionValues.Count,
                "re-applying must not grow the session");
        }

        [Test]
        public void CreatingAnotherRootPreservesTheFirstParentsChildLinks()
        {
            using var client = LoadClient();
            string first = NewSessionInstance(client);
            long links = client.VirtualChildrenStamp(client.ValueNode(first));
            Assert.Greater(links, 0);
            string second = NewSessionInstance(client);
            Assert.AreNotEqual(links, client.VirtualChildrenStamp(client.ValueNode(second)));
            Assert.AreEqual(links, client.VirtualChildrenStamp(client.ValueNode(first)));
        }

        /// <summary>
        /// Re-applying the current variant is how a game refreshes an object
        /// whose state may not have moved it (a plant's nightly stage check).
        /// With nothing pinned over its declarative layer there is nothing to
        /// replay or publish. A pin it answers is still cleared.
        /// </summary>
        [Test]
        public void VariantApply_ReapplyingTheCurrentVariantChangesOnlyWhatItAnswers()
        {
            using NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);
            string targetId = NewSessionInstance(client);
            object? ApplyPlain() => NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-plain")))),
                ctx);
            long links = client.VirtualChildrenStamp(client.ValueNode(targetId));
            Assert.Greater(links, 0);
            int before = client.VirtualReplayCount;
            ApplyPlain();
            int replayed = client.VirtualReplayCount;
            Assert.Greater(replayed, before, "moving to a new variant replays the root");
            Assert.AreEqual(links, client.VirtualChildrenStamp(client.ValueNode(targetId)), "the existing child ids still resolve");
            Assert.AreEqual("plain", ReadRowLabel(client, targetId));
            int sessionRows = client.sessionValues.Count;
            int changes = 0;
            client.OnWritableValueChanged += (_, __) => changes++;

            ApplyPlain();

            Assert.AreEqual(replayed, client.VirtualReplayCount, "re-applying replays nothing");
            Assert.AreEqual(0, changes, "an unchanged re-application publishes nothing");
            Assert.AreEqual("plain", ReadRowLabel(client, targetId));
            Assert.AreEqual(sessionRows, client.sessionValues.Count);

            var member = new ClassMember
            {
                id = "pinned-widget-view",
                name = "PinnedWidget",
                kind = MemberKind.Class,
                DeclaredClassId = WidgetClassId,
            };
            using (var view = new NeoMemberClassWritable(client, member, targetId, NeoValueOwnership.Session))
                view.Get<NeoMemberStringWritable>("Label").Set("pinned");
            Assert.AreEqual("pinned", ReadRowLabel(client, targetId));

            ApplyPlain();

            Assert.AreEqual("plain", ReadRowLabel(client, targetId), "the answered pin clears");
            Assert.AreEqual(sessionRows, client.sessionValues.Count);
        }

        /// <summary>
        /// The shape a nightly refresh has: an Apply closure that pins members
        /// from its row. Pinning the same values again leaves the expansion
        /// current, so re-applying replays nothing.
        /// </summary>
        [Test]
        public void VariantApply_ReapplyingTheCurrentRowVariantDoesNotReplay()
        {
            using NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);
            string targetId = NewSessionInstance(client);
            object? ApplyLookup() => NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-lookup"),
                    Reference("value-target")))),
                ctx);
            long links = client.VirtualChildrenStamp(client.ValueNode(targetId));
            Assert.Greater(links, 0);
            int before = client.VirtualReplayCount;
            ApplyLookup();
            int replayed = client.VirtualReplayCount;
            Assert.Greater(replayed, before, "moving to a new variant replays the root");
            Assert.AreEqual(links, client.VirtualChildrenStamp(client.ValueNode(targetId)), "the existing child ids still resolve");

            ApplyLookup();

            Assert.AreEqual(replayed, client.VirtualReplayCount, "re-applying replays nothing");
            Assert.AreEqual("target", ReadRowLabel(client, targetId));
        }

        /// <summary>
        /// Neowyn's plant growth stages: `PlacedItem.Data = item.DefaultData.Clone()`
        /// and a Day1 variant whose Initialize writes `placed.Data.DaysGrown = 1`.
        /// ToVariant replays the root's construction, that Initialize, inside the
        /// variant candidate, so the field initializer's clone runs while the
        /// candidate's replay plan is open. The replay plan is not an enclosing
        /// write: the clone must commit through the replay's Apply as
        /// allocations, or its rows are not session-owned and the closure's
        /// write to the clone is refused.
        /// </summary>
        [Test]
        public void VariantApply_ReplayedInitializeWritesIntoAFieldInitializersClone()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(ClonedBoxProjectData());
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-up"]);

            Assert.DoesNotThrow(() => NeoVariantSupport.ApplyToNode(
                client, client.variants["variant-plain"], node, node.ownership));

            Assert.AreEqual("plain", ReadLabel(client, node));
            Assert.AreEqual(1d, node.Get<NeoMemberClassWritable>("Data").Get<NeoMemberIntWritable>("Count").value?.value);
            // Up's Apply writes Trace once; after that a cycle adds no rows.
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], node, node.ownership);
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-plain"], node, node.ownership);
            int sessionRows = client.sessionValues.Count;
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], node, node.ownership);
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-plain"], node, node.ownership);
            Assert.AreEqual("plain", ReadLabel(client, node));
            Assert.AreEqual(sessionRows, client.sessionValues.Count, "replayed clones must not leak rows");
        }

        /// <summary>
        /// P67 §4.2: ToVariant applies Apply, Overrides, and ChildOverrides to
        /// the instance as it stands. The target's Initialize, which would
        /// write the clone's Count, never runs, and the root remembers both
        /// the variant that built it and the one applied over it.
        /// </summary>
        [Test]
        public void VariantApply_KeepsTheConstructionAndSkipsTheTargetsInitialize()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(ClonedBoxProjectData());
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-plain"]);

            NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], node, node.ownership);

            Assert.AreEqual(5d, node.Get<NeoMemberClassWritable>("Data").Get<NeoMemberIntWritable>("Count").value?.value);
            Assert.AreEqual("up", ReadLabel(client, node));
            Assert.AreEqual("apply-ran", node.Get<NeoMemberStringWritable>("Trace").value?.value);
            var root = (ObjectMemberValue)node.value!;
            Assert.AreEqual("variant-plain", root.instanceVariantId);
            Assert.AreEqual("variant-up", root.instanceAppliedVariantId);
        }

        /// <summary>
        /// Replacing a variant-stamped instance's <c>Data</c> replays its root
        /// inside the write's own candidate, which reruns its Initialize. Its
        /// clone must still commit as a replay allocation rather than join the
        /// write being validated.
        /// </summary>
        [Test]
        public void WriteToAVariantInstance_ReplaysAnInitializeWritingIntoAFieldInitializersClone()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(ClonedBoxProjectData());
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-up"]);
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-plain"], node, node.ownership);

            Assert.DoesNotThrow(() => node.SetSerializedValue(
                "Data", NeoValueWritePayload.FromValueReference("value-assets-box")));

            Assert.AreEqual("plain", ReadLabel(client, node));
            int sessionRows = client.sessionValues.Count;
            node.SetSerializedValue("Data", NeoValueWritePayload.FromValueReference("value-assets-box"));
            Assert.AreEqual(sessionRows, client.sessionValues.Count, "replayed clones must not leak rows");
        }

        /// <summary>
        /// A swap to a new variant replays its root once: the stamp's replay
        /// already reads the new selection, and the commit reuses it. Up's
        /// Overrides answer the Label its own Apply pins, and clearing that pin
        /// changes what a replay reads, so that swap replays again. After the
        /// root's first expansion no replay runs the constructor: each expands
        /// the stored construction snapshot. Initialize() is that first
        /// expansion (#638).
        /// </summary>
        [Test]
        public void VariantApply_ReplaysTheRootAgainOnlyForAClearedPin()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildVariantProjectData());
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-plain"]);
            // The first swap restores Initialize()'s construction.
            int constructions = client.VirtualConstructionCount;
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], node, node.ownership);
            Assert.AreEqual(constructions, client.VirtualConstructionCount);
            int before = client.VirtualReplayCount;
            constructions = client.VirtualConstructionCount;

            NeoVariantSupport.ApplyToNode(client, client.variants["variant-plain"], node, node.ownership);

            Assert.AreEqual(1, client.VirtualReplayCount - before);
            before = client.VirtualReplayCount;
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], node, node.ownership);
            Assert.AreEqual(2, client.VirtualReplayCount - before);
            Assert.AreEqual(constructions, client.VirtualConstructionCount);
            Assert.AreEqual("up", ReadLabel(client, node));
        }

        [Test]
        public void VariantApply_ReusesThePreparedNestedGraph()
        {
            ProjectData data = BuildVariantProjectData();
            AddOverriddenBoxGroup(data);
            AddHeldWidget(data);
            ((ClassMember)data.members["widget-group"]).Storage = NeoMemberStorage.Inherit;
            ((IntMember)data.members["box-count"]).Storage = NeoMemberStorage.Inherit;
            // Neither selection runs an Apply closure that would clear another pin.
            ((ObjectMemberValue)data.values["value-variant-up"]).value!.Remove("Apply");
            ((ObjectMemberValue)data.values["value-variant-up"]).value!["Initialize"] = "value-plain-initialize";
            ObjectMemberValue saved = ObjectValue("saved-held", WidgetClassId, ("Group", "saved-group"));
            saved.instanceVariantId = "variant-plain";
            JObject content = JObject.Parse(SaveContentHolding(data, saved));
            var nested = ObjectValue("saved-group", BoxClassId);
            nested.instanceConstructorId = null;
            nested.constructorArgs = new Dictionary<string, JToken?>();
            content["values"]![nested.id] = JObject.FromObject(nested);
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: content.ToString());
            var node = client.save.Get<NeoMemberClassWritable>("Held");
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-plain"], node, node.ownership);
            var group = node.Get<NeoMemberClassWritable>("Group");
            for (int i = 0; i < 3; i++)
            {
                int before = client.VirtualReplayCount;
                int constructions = client.VirtualConstructionCount;
                NeoVariantSupport.ApplyToNode(client, client.variants[i % 2 == 0 ? "variant-up" : "variant-plain"], node, node.ownership);
                Assert.AreEqual(2, client.VirtualReplayCount - before,
                    "The root and nested Group replay once, then commit installs that prepared graph.");
                Assert.AreEqual(constructions, client.VirtualConstructionCount, "A swap runs no constructor.");
                Assert.AreSame(group, node.Get<NeoMemberClassWritable>("Group"));
                Assert.AreEqual(7d, group.Get<NeoMemberIntWritable>("Count").value?.value);
            }
        }

        /// <summary>
        /// A loaded child with its own construction recipe must receive the new
        /// variant's overrides even when its parent restores a construction snapshot.
        /// </summary>
        [Test]
        public void LoadedVariantUpdatesStoredNestedOverrideOnFirstSwap()
        {
            ProjectData data = BuildVariantProjectData();
            AddOverriddenBoxGroup(data);
            AddHeldWidget(data);
            ((ClassMember)data.members["widget-group"]).Storage = NeoMemberStorage.Inherit;
            ((IntMember)data.members["box-count"]).Storage = NeoMemberStorage.Inherit;
            ((ObjectMemberValue)data.values["value-up-overrides"]).value!["Group"] = "value-up-override-group";
            data.values["value-up-override-group"] = ObjectValue("value-up-override-group", BoxClassId, ("Count", "value-up-group-count"));
            data.values["value-up-group-count"] = new NumberMemberValue
            {
                id = "value-up-group-count",
                value = 3,
                createdAt = "x",
                updatedAt = "x",
            };
            ObjectMemberValue saved = ObjectValue("saved-held", WidgetClassId, ("Group", "saved-group"));
            saved.instanceVariantId = "variant-plain";
            JObject content = JObject.Parse(SaveContentHolding(data, saved));
            var groupRow = ObjectValue("saved-group", BoxClassId, ("Count", "saved-count"));
            // An empty argument map records an independent implicit constructor.
            groupRow.instanceConstructorId = null;
            groupRow.constructorArgs = new Dictionary<string, JToken?>();
            content["values"]!["saved-group"] = JObject.FromObject(groupRow);
            content["values"]!["saved-count"] = JObject.FromObject(new NumberMemberValue
            {
                id = "saved-count",
                value = 7,
                createdAt = "x",
                updatedAt = "x",
            });
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: content.ToString());
            var node = client.save.Get<NeoMemberClassWritable>("Held");
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-plain"], node, node.ownership);
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], node, node.ownership);
            Assert.AreEqual(3, node.Get<NeoMemberClass>("Group").Get<NeoMemberInt>("Count").value!.value);
        }

        /// <summary>
        /// A swap is in place: a nested class the new variant keeps keeps the
        /// views its holders built, and they read the new variant.
        /// </summary>
        [Test]
        public void VariantApply_KeepsTheViewsOfANestedClassItKeeps()
        {
            ProjectData data = BuildVariantProjectData();
            AddOverriddenBoxGroup(data);
            // Up's Overrides: `Group = new { Count = 3 }`.
            ((ObjectMemberValue)data.values["value-up-overrides"]).value!["Group"] = "value-up-override-group";
            data.values["value-up-override-group"] = ObjectValue(
                "value-up-override-group", BoxClassId, ("Count", "value-up-override-group-count"));
            data.values["value-up-override-group-count"] = new NumberMemberValue
            {
                id = "value-up-override-group-count",
                value = 3,
                createdAt = "x",
                updatedAt = "x",
            };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            VariantRecord plain = client.variants["variant-plain"];
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(client, WidgetClassId, plain);
            // Initialize() pins the whole graph; reapplying plain unpins Group's Count.
            NeoVariantSupport.ApplyToNode(client, plain, node, node.ownership);
            NeoMemberClassWritable group = node.Get<NeoMemberClassWritable>("Group");
            Assert.AreEqual(7d, group.Get<NeoMemberIntWritable>("Count").value?.value);

            NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], node, node.ownership);

            Assert.IsFalse(group.isDisposed);
            Assert.AreSame(group, node.Get<NeoMemberClassWritable>("Group"));
            Assert.AreEqual(3d, group.Get<NeoMemberIntWritable>("Count").value?.value);
            NeoVariantSupport.ApplyToNode(client, plain, node, node.ownership);
            Assert.IsFalse(group.isDisposed);
            Assert.AreEqual(7d, group.Get<NeoMemberIntWritable>("Count").value?.value);
        }

        /// <summary>
        /// A placed plant is built by <c>Variants.X.Initialize()</c>, then
        /// refreshes to that same variant. The refresh clears the pin its
        /// Overrides answer on the nested <c>Box Group = new()</c>; with the
        /// root never expanded, that row replayed its own declaration and
        /// read Count 0. The ToVariant inside the Initialize closure lands on
        /// a fresh construction, so it records nothing.
        /// </summary>
        [Test]
        public void VariantApply_ReapplyingTheInitializedVariantKeepsItsNestedOverride()
        {
            ProjectData data = BuildVariantProjectData();
            AddOverriddenBoxGroup(data);
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            VariantRecord plain = client.variants["variant-plain"];
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(client, WidgetClassId, plain);
            double? ReadCount() => node.Get<NeoMemberClassWritable>("Group").Get<NeoMemberIntWritable>("Count").value?.value;
            Assert.AreEqual(7d, ReadCount());
            Assert.AreEqual("variant-plain", ((ObjectMemberValue)node.value!).instanceVariantId);
            Assert.IsFalse(((ObjectMemberValue)node.value!).hasInstanceAppliedVariant);

            NeoVariantSupport.ApplyToNode(client, plain, node, node.ownership);

            Assert.AreEqual(7d, ReadCount());
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], node, node.ownership);
            Assert.AreEqual(7d, ReadCount(), "a variant without the override keeps the construction's");
            NeoVariantSupport.ApplyToNode(client, plain, node, node.ownership);
            Assert.AreEqual(7d, ReadCount());
        }

        /// <summary>
        /// P113 §4.2: <c>Reward</c> defaults to a Box, and variant-plain's
        /// Overrides name a Tag there. The Tag replaces the Box rather than
        /// writing its Points into the Box.
        /// </summary>
        [Test]
        public void VariantApply_ReplacesAnInterfaceSlotsRowOfAnotherClass()
        {
            ProjectData data = BuildVariantProjectData();
            AddOverriddenInterfaceReward(data);
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            VariantRecord plain = client.variants["variant-plain"];
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(client, WidgetClassId, plain);
            NeoMemberClassWritable ReadReward() => node.Get<NeoMemberClassWritable>("Reward");

            Assert.AreEqual(TagClassId, ReadReward().ClassId);
            Assert.AreEqual(3d, ReadReward().Get<NeoMemberIntWritable>("Points").value?.value);

            NeoVariantSupport.ApplyToNode(client, plain, node, node.ownership);

            Assert.AreEqual(TagClassId, ReadReward().ClassId);
            Assert.AreEqual(3d, ReadReward().Get<NeoMemberIntWritable>("Points").value?.value);
        }

        // -------------------------------------------------------------------
        // Issue #261 — stored rows that omit a field with a computed default.
        // -------------------------------------------------------------------

        /// <summary>
        /// The issue's repro: an authored lookup entry without its
        /// <c>Box Data = root.Assets.Box.Clone()</c> row. Its default
        /// projection runs the initializer, so the entry reads a clone.
        /// </summary>
        [Test]
        public void SparseLookupEntryEvaluatesItsOmittedFieldInitializer()
        {
            ProjectData data = ClonedBoxProjectData();
            ((ObjectMemberValue)data.values["value-target"]).value!.Remove("Data");
            data.values.Remove("value-target-data");

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClass entry = CatalogEntry(client);
            NeoMemberClass box = entry.Get<NeoMemberClass>("Data");
            Assert.AreEqual("target", ReadLabel(client, entry));
            Assert.AreEqual(5, box.Get<NeoMemberInt>("Count").value!.value);
            Assert.AreNotEqual("value-assets-box", box.value!.id, "the field holds a clone");
        }

        /// <summary>
        /// A saved Widget row with no <c>Data</c> key, as a save written
        /// before the field existed has. It loads with the initializer's
        /// clone at the row's deterministic virtual id.
        /// </summary>
        [Test]
        public void SparseSavedRowEvaluatesItsOmittedFieldInitializer()
        {
            ProjectData data = ClonedBoxProjectData();
            AddHeldWidget(data);
            string content = SaveContentHolding(data, ObjectValue("saved-held", WidgetClassId));

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: content);

            NeoMemberClass held = client.save.Get<NeoMemberClass>("Held");
            Assert.AreEqual("saved-held", held.value!.id);
            NeoMemberClass box = held.Get<NeoMemberClass>("Data");
            Assert.AreEqual(5, box.Get<NeoMemberInt>("Count").value!.value);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId("saved-held", "Data", out string? virtualId));
            Assert.AreEqual(virtualId, box.value!.id);
        }

        /// <summary>
        /// A saved Widget stamped with variant Up and an empty body. Replay
        /// runs Up's Initialize, so the omitted <c>Data</c> reads its
        /// <c>placed.Data.Count = 1</c> over the field initializer's 5.
        /// </summary>
        [Test]
        public void VariantStampedSparseSavedRowReadsItsVariantsInitialize()
        {
            ProjectData data = ClonedBoxProjectData();
            AddHeldWidget(data);
            ObjectMemberValue saved = ObjectValue("saved-held", WidgetClassId);
            saved.instanceVariantId = "variant-up";
            string content = SaveContentHolding(data, saved);

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: content);

            NeoMemberClass held = client.save.Get<NeoMemberClass>("Held");
            Assert.AreEqual("up", ReadLabel(client, held));
            Assert.AreEqual(1, held.Get<NeoMemberClass>("Data").Get<NeoMemberInt>("Count").value!.value);
        }

        /// <summary>
        /// Neowyn's pickaxe: <c>new InventoryItemStack(item, 1, plant.Data)</c>,
        /// then the plant despawns. A loaded variant root's replay adopts its
        /// stored <c>Data</c> clone and what that owns into its footprint, and
        /// the despawn removes that footprint. The stack's recipe names
        /// <c>Data</c>, so <c>Data</c> and everything it owns must survive.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void RemovingALoadedVariantsDataKeepsWhatARecipesInputOwns(bool clearThroughVariant)
        {
            ProjectData data = ClonedBoxProjectData();
            AddHeldWidget(data);
            // Saved with the Widget, as a placed plant's Data is.
            ((ClassMember)data.members["widget-data"]).Storage = NeoMemberStorage.Inherit;
            ((IntMember)data.members["box-count"]).Storage = NeoMemberStorage.Inherit;
            AddBoxRecipe(data);
            ObjectMemberValue held = ObjectValue("saved-held", WidgetClassId, ("Data", "saved-held-data"));
            held.instanceVariantId = "variant-up";
            ObjectMemberValue heldData = ObjectValue("saved-held-data", BoxClassId, ("Count", "saved-held-count"));
            heldData.sourceValueId = "value-assets-box";
            JObject content = JObject.Parse(SaveContentHolding(data, held));
            content["values"]![heldData.id] = JObject.FromObject(heldData);
            content["values"]!["saved-held-count"] = JObject.FromObject(new NumberMemberValue
            {
                id = "saved-held-count",
                value = 42,
                createdAt = "x",
                updatedAt = "x",
            });

            if (clearThroughVariant)
            {
                ((ClassMember)data.members["widget-data"]).Requirement = NeoMemberRequirementKind.Optional;
                ((ObjectMemberValue)data.values["value-plain-overrides"]).value!["Data"] = "null-data";
                data.values["null-data"] = new NullMemberValue { id = "null-data" };
            }
            string saved;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: content.ToString()))
            {
                NeoMemberClassWritable owner = client.save.Get<NeoMemberClassWritable>("Held");
                using var input = new BoxValue(client, owner.Get<NeoMemberClassWritable>("Data"));
                Assert.AreEqual("saved-held-data", input.valueId);
                using NeoMemberClassWritable recipe = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client, BoxRecipeClassId, "box-recipe-ctor",
                    new[] { new NeoDeclaredConstructorArgument("config", input) });

                if (clearThroughVariant)
                {
                    NeoVariantSupport.ApplyToNode(client, client.variants["variant-plain"], owner, owner.ownership);
                    Assert.IsNull(owner.Get<NeoMemberClass>("Data").value?.value);
                }
                else
                {
                    // NeoTileGridPrimitive.RemoveMemberRow's write.
                    var root = (ObjectMemberValue)client.CloneRowForWrite(client.save.value!);
                    root.value!.Remove("Held");
                    var plan = new NeoWritePlan(client);
                    plan.Set(NeoValueOwnership.Save, root);
                    client.StageOwnedRemoval(plan, NeoValueOwnership.Save, "saved-held",
                        client.TryInferMemberForValueId("saved-held", out JsonMember? member) ? member : null);
                    plan.Commit();
                    Assert.IsFalse(client.saveValues.ContainsKey("saved-held"), "The owner itself still goes.");
                }

                NeoGeneratedTypesSupport.SetValue(client.save, "Recipe",
                    NeoGeneratedTypesSupport.ValueReference(new BoxRecipeValue(client, recipe)));
                client.RunGarbageCollector();
                saved = client.SerializeSaveData();
            }

            JObject values = (JObject)JObject.Parse(saved)["values"]!;
            Assert.IsNotNull(values["saved-held-data"], "The recipe's input outlives its owner.");
            Assert.IsNotNull(values["saved-held-count"], "So does what the input owns.");
            using NeoClient reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            NeoMemberClass restored = reopened.save.Get<NeoMemberClass>("Recipe");
            Assert.AreEqual("saved-held-data", restored.value!.constructorArgs!["__arg_0__"]!.Value<string>());
            Assert.IsTrue(reopened.TryGetValue("saved-held-data", out ObjectMemberValue? storedInput));
            Assert.IsTrue(reopened.TryGetValue(storedInput!.value!["Count"], out NumberMemberValue? count));
            Assert.AreEqual(42, count!.value);
        }

        /// <summary>
        /// Neowyn: a split stack names its source's <c>Data</c>, and a dropped
        /// reward holding a clone of it leaves its layer but stays stored. That
        /// placed recipe is unreachable, so the save keeps it and replays it on
        /// load. Removing the source must keep its <c>Data</c> whichever path
        /// stages the removal.
        /// </summary>
        [TestCase(RemovalPath.Owned)]
        [TestCase(RemovalPath.Unlinked)]
        [TestCase(RemovalPath.InPlaceReplacement)]
        public void RemovingAnOwnerKeepsTheInputOfAnUnreachableStoredRecipe(RemovalPath path)
        {
            ProjectData data = ClonedBoxProjectData();
            AddHeldWidget(data);
            ((ClassMember)data.members["widget-data"]).Storage = NeoMemberStorage.Inherit;
            ((IntMember)data.members["box-count"]).Storage = NeoMemberStorage.Inherit;
            AddBoxRecipe(data);
            ObjectMemberValue held = ObjectValue("saved-held", WidgetClassId, ("Data", "saved-held-data"));
            ObjectMemberValue heldData = ObjectValue("saved-held-data", BoxClassId, ("Count", "saved-held-count"));
            heldData.sourceValueId = "value-assets-box";
            ObjectMemberValue recipe = ObjectValue("dropped-recipe", BoxRecipeClassId);
            recipe.instanceConstructorId = "box-recipe-ctor";
            recipe.constructorArgs = new Dictionary<string, JToken?> { ["__arg_0__"] = heldData.id };
            ObjectMemberValue dropped = ObjectValue("dropped", "root-class", ("Recipe", recipe.id));
            JObject content = JObject.Parse(SaveContentHolding(data, held));
            content["values"]![heldData.id] = JObject.FromObject(heldData);
            content["values"]!["saved-held-count"] = JObject.FromObject(new NumberMemberValue
            {
                id = "saved-held-count",
                value = 42,
                createdAt = "x",
                updatedAt = "x",
            });
            content["values"]![recipe.id] = JObject.FromObject(recipe);
            content["values"]![dropped.id] = JObject.FromObject(dropped);

            string saved;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: content.ToString()))
            {
                var root = (ObjectMemberValue)client.CloneRowForWrite(client.save.value!);
                root.value!.Remove("Held");
                JsonMember? rootMember = client.TryInferMemberForValueId(root.id, out JsonMember? inferred) ? inferred : null;
                JsonMember? heldMember = client.TryInferMemberForValueId(held.id, out inferred) ? inferred : null;
                var plan = new NeoWritePlan(client);
                switch (path)
                {
                    case RemovalPath.Owned:
                        plan.Set(NeoValueOwnership.Save, root);
                        client.StageOwnedRemoval(plan, NeoValueOwnership.Save, held.id, heldMember);
                        break;
                    case RemovalPath.Unlinked:
                        plan.Set(NeoValueOwnership.Save, root);
                        client.StageUnlinkedRemovals(plan, NeoValueOwnership.Save, held.id, heldMember);
                        break;
                    case RemovalPath.InPlaceReplacement:
                        client.StageInPlaceReplacement(plan, NeoValueOwnership.Save, root, rootMember);
                        break;
                }
                plan.Commit();
                Assert.IsFalse(client.saveValues.ContainsKey(held.id), "The owner itself still goes.");
                saved = client.SerializeSaveData();
            }

            JObject values = (JObject)JObject.Parse(saved)["values"]!;
            Assert.IsNotNull(values[recipe.id], "The save keeps the placed, unreachable recipe.");
            Assert.IsNotNull(values[heldData.id], "So its input outlives the owner.");
            Assert.IsNotNull(values["saved-held-count"], "So does what the input owns.");
            using NeoClient reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.IsTrue(reopened.TryGetValue(heldData.id, out ObjectMemberValue? storedInput));
            Assert.IsTrue(reopened.TryGetValue(storedInput!.value!["Count"], out NumberMemberValue? count));
            Assert.AreEqual(42, count!.value);
        }

        public enum RemovalPath
        {
            Owned,
            Unlinked,
            InPlaceReplacement,
        }

        /// <summary>
        /// An optional Class field nobody assigned has no row and reads null.
        /// A null object has no children, so its class's computed fields are
        /// never materialized.
        /// </summary>
        [Test]
        public void UnsetOptionalFieldOfAClassWithComputedFieldsLoadsAsNull()
        {
            ProjectData data = ClonedBoxProjectData();
            AddHeldWidget(data);

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClass held = client.save.Get<NeoMemberClass>("Held");
            Assert.IsNull(held.value?.value);
            Assert.IsFalse(held.TryGet("Label", out NeoMemberString? _));
            Assert.IsFalse(held.TryGet("Data", out NeoMemberClass? _));
        }

        /// <summary>
        /// When an omitted field's initializer cannot run (the asset box it
        /// clones is unset), the loader names that row and loads the rest.
        /// </summary>
        [Test]
        public void UnevaluableOmittedFieldReportsItsRowWithoutFailingTheLoad()
        {
            ProjectData data = ClonedBoxProjectData();
            ((ObjectMemberValue)data.values["value-assets"]).value!.Remove("Box");
            data.values.Remove("value-assets-box");
            data.values.Remove("value-assets-box-count");
            ((ObjectMemberValue)data.values["value-target"]).value!.Remove("Data");
            data.values.Remove("value-target-data");
            LogAssert.Expect(
                UnityEngine.LogType.Error,
                new System.Text.RegularExpressions.Regex("Stored row 'value-target' of class 'widget-class'"));

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClass entry = CatalogEntry(client);
            Assert.AreEqual("target", ReadLabel(client, entry));
            Assert.IsFalse(entry.TryGet("Data", out NeoMemberClass? _));
        }

        // -------------------------------------------------------------------
        // P68 §4 — the row argument through both evaluator intrinsics.
        // -------------------------------------------------------------------

        [Test]
        public void LookupVariantInitialize_ReceivesAnExplicitCollectionRow()
        {
            NeoClient client = LoadClient();

            object? made = NSGetterEvaluator.Evaluate(
                Getter(Return(VariantInitializePointer(
                    VariantRef(WidgetClassId, "variant-lookup"),
                    Reference("value-target")))),
                Context(client));

            Assert.IsNotNull(made);
        }

        [Test]
        public void LookupVariantApply_ThreadsTheRowAndReturnsTheReceiver()
        {
            NeoClient client = LoadClient();
            string targetId = NewSessionInstance(client);
            NSGetterEvaluator.Context ctx = Context(client);
            object? receiver = NSGetterEvaluator.Evaluate(
                Getter(Return(Reference(targetId))),
                ctx);

            object? applied = NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-lookup"),
                    Reference("value-target")))),
                ctx);

            Assert.AreSame(receiver, applied);
            Assert.AreEqual("target", ReadRowLabel(client, targetId));
        }

        [Test]
        public void LookupVariantInitialize_UsesARowBoundOnTheVariantValue()
        {
            NeoClient client = LoadClient();

            object? made = NSGetterEvaluator.Evaluate(
                Getter(Return(VariantInitializePointer(
                    VariantRef(
                        WidgetClassId,
                        "variant-lookup",
                        rowValueId: "value-target")))),
                Context(client));

            Assert.IsNotNull(made);
        }

        [Test]
        public void LookupVariant_RejectsARowOutsideTheBoundCollection()
        {
            NeoClient client = LoadClient();

            var error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    Getter(Return(VariantInitializePointer(
                        VariantRef(WidgetClassId, "variant-lookup"),
                        Reference("value-assets")))),
                    Context(client)))!;

            StringAssert.Contains("not an entry", error.Message);
            StringAssert.Contains(LookupCollectionValueId, error.Message);
        }

        [Test]
        public void BaseVariant_RejectsALookupRowOnBothPaths()
        {
            NeoClient client = LoadClient();
            string targetId = NewSessionInstance(client);

            Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    Getter(Return(VariantInitializePointer(
                        VariantRef(WidgetClassId, variantId: null),
                        Reference("value-target")))),
                    Context(client)));
            Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    Getter(Return(VariantApplyPointer(
                        Reference(targetId),
                        VariantRef(WidgetClassId, variantId: null),
                        Reference("value-target")))),
                    Context(client)));
        }

        [Test]
        public void VariantApply_SkipsTheClosureWhenTheVariantDeclaresNone()
        {
            NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);
            string targetId = NewSessionInstance(client);
            NeoMemberClassWritable initialized = NeoVariantSupport.InitializeNode(
                client,
                WidgetClassId,
                client.variants["variant-plain"]);
            Assert.AreEqual("plain", ReadLabel(client, initialized));

            // "Plain" authors no Apply value — declarative-only application.
            // The member is still declared on the class, so "absent" has to be
            // read off the value, not off the schema.
            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-plain")))),
                ctx);

            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                targetId,
                out ObjectMemberValue? root));
            Assert.AreEqual("variant-plain", root!.instanceAppliedVariantId);
            Assert.IsFalse(
                root.value!.ContainsKey("Label"),
                $"stored root keys: {string.Join(",", root.value.Keys)}");
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(
                targetId,
                "Label",
                out string? virtualLabelId));
            Assert.AreEqual(
                "plain",
                ((StringMemberValue)client.ResolveValueRow(virtualLabelId!)!).value);
            Assert.AreEqual("plain", ReadRowLabel(client, targetId));
        }

        // -------------------------------------------------------------------
        // §3.4 — the base selection through both paths.
        // -------------------------------------------------------------------

        [Test]
        public void BaseSelection_InitializeIsTheClassesOwnConstruction()
        {
            NeoClient client = LoadClient();

            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client,
                WidgetClassId,
                record: null);

            Assert.IsNotNull(node.value);
            Assert.AreEqual(WidgetClassId, node.value!.classId);
        }

        [Test]
        public void BaseSelection_ApplyRetiresTheAppliedVariant()
        {
            NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);
            string targetId = NewSessionInstance(client);
            string before = ReadRowLabel(client, targetId);

            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-plain")))),
                ctx);
            Assert.AreEqual("plain", ReadRowLabel(client, targetId));

            object? applied = NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, variantId: null)))),
                ctx);

            Assert.IsNotNull(applied);
            // Base has no layers, but it removes the applied declarative layer.
            Assert.AreEqual(before, ReadRowLabel(client, targetId));
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session,
                targetId,
                out ObjectMemberValue? root));
            Assert.IsTrue(root!.hasInstanceAppliedVariant);
            Assert.IsNull(root.instanceAppliedVariantId);
        }

        /// <summary>
        /// Base removes only the applied layer: the built-by variant's
        /// Overrides resume, and what Apply wrote stays written.
        /// </summary>
        [Test]
        public void BaseSelection_ApplyRestoresTheConstructionsLayer()
        {
            using NeoClient client = LoadClient();
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-plain"]);
            NeoVariantSupport.ApplyToNode(client, client.variants["variant-up"], node, node.ownership);
            Assert.AreEqual("up", ReadLabel(client, node));

            NeoVariantSupport.ApplyToNode(client, record: null, node, node.ownership);

            Assert.AreEqual("plain", ReadLabel(client, node));
            Assert.AreEqual("apply-ran", node.Get<NeoMemberStringWritable>("Trace").value?.value);
            var root = (ObjectMemberValue)node.value!;
            Assert.AreEqual("variant-plain", root.instanceVariantId);
            Assert.IsNull(root.instanceAppliedVariantId);
        }

        /// <summary>
        /// A saved instance keeps both layers across a reload, and the
        /// retirement of its applied layer reloads too.
        /// </summary>
        [Test]
        public void SavedAppliedVariantReloadsAndItsRetirementPersists()
        {
            ProjectData data = BuildVariantProjectData();
            AddHeldWidget(data);
            ObjectMemberValue saved = ObjectValue("saved-held", WidgetClassId);
            saved.instanceVariantId = "variant-plain";
            saved.instanceAppliedVariantId = "variant-up";
            string content = SaveContentHolding(data, saved);

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: content);
            NeoMemberClassWritable held = client.save.Get<NeoMemberClassWritable>("Held");
            Assert.AreEqual("up", ReadLabel(client, held));

            NeoVariantSupport.ApplyToNode(client, record: null, held, held.ownership);

            Assert.AreEqual("plain", ReadLabel(client, held));
            string retired = client.SerializeSaveData();
            var written = (JObject)JObject.Parse(retired)["values"]!["saved-held"]!;
            Assert.AreEqual("variant-plain", written.Value<string>("instanceVariantId"));
            Assert.AreEqual(JTokenType.Null, written["instanceAppliedVariantId"]!.Type);
            using NeoClient reloaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: retired);
            Assert.AreEqual("plain", ReadLabel(reloaded, reloaded.save.Get<NeoMemberClass>("Held")));
        }

        [Test]
        public void VariantPointer_RejectsAnIdThatIsNotInTheExport()
        {
            NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);

            var error = Assert.Catch<NSGetterRuntimeError>(() =>
                NSGetterEvaluator.Evaluate(
                    Getter(Return(VariantInitializePointer(
                        VariantRef(WidgetClassId, "variant-missing")))),
                    ctx))!;

            StringAssert.Contains("variant-missing", error.Message);
        }

        // -------------------------------------------------------------------
        // 6 - a Variant MEMBER read, which is the shape the resolver actually
        // emits for `item.Variant` (an ordinary member pointer, not the static
        // `variant` pointer every other test here builds).
        // -------------------------------------------------------------------

        private static KeyOfPointer MemberRead(string valueId, string schemaKey) =>
            PointerKeyOf(Reference(valueId), schemaKey);

        [Test]
        public void VariantMemberRead_YieldsTheStoredPair()
        {
            // Regression: ExtractWireValue had no VariantMemberValue arm, so a
            // member read fell to `_ => null` on device while the web evaluator
            // returned the pair - a silent web/device split on a shipped kind.
            NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);

            object? read = NSGetterEvaluator.Evaluate(
                Getter(Return(MemberRead("value-target", "Chosen"))),
                ctx);

            Assert.IsNotNull(read);
        }

        [Test]
        public void VariantMemberRead_DrivesInitializeWithoutAStaticPath()
        {
            NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);

            object? made = NSGetterEvaluator.Evaluate(
                Getter(Return(VariantInitializePointer(MemberRead("value-target", "Chosen")))),
                ctx);

            // "Up" constructs the widget and Overrides labels it.
            Assert.IsNotNull(made);
        }

        [TestCase(null)]
        [TestCase("lookup-row")]
        public void VariantMemberRead_DrivesToVariantWithoutAStaticPath(string? rowValueId)
        {
            NeoClient client = LoadClient();
            var row = (VariantMemberValue)client.ProjectDataForRuntime.values["value-target-chosen"];
            row.value!.rowValueId = rowValueId;
            string json = Newtonsoft.Json.JsonConvert.SerializeObject(row);
            var decoded = Newtonsoft.Json.JsonConvert.DeserializeObject<MemberValue>(json);
            Assert.IsInstanceOf<VariantMemberValue>(decoded);
            Assert.AreEqual(rowValueId, ((VariantMemberValue)decoded!).value!.rowValueId);
            var decodedDefault = Newtonsoft.Json.JsonConvert.DeserializeObject<MemberValueBase>(json);
            Assert.IsInstanceOf<VariantMemberValueBase>(decodedDefault);
            Assert.AreEqual(rowValueId, ((VariantMemberValueBase)decodedDefault!).value!.rowValueId);
            // This plain variant needs no lookup argument; exercise its actual
            // application after validating that wire identity survived parsing.
            ((VariantMemberValue)decoded).value!.rowValueId = null;
            client.ProjectDataForRuntime.values[row.id] = decoded;
            // Replacing a loaded authored row moves the export's epoch, as a
            // partition load would, so the client re-reads it.
            client.ProjectDataForRuntime.valuesEpoch++;
            NSGetterEvaluator.Context ctx = Context(client);
            string targetId = NewSessionInstance(client);

            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointerFrom(
                    Reference(targetId),
                    MemberRead("value-target", "Chosen")))),
                ctx);

            Assert.AreEqual("up", ReadRowLabel(client, targetId));
        }

        [Test]
        public void VariantMemberRead_OfAnEmptySelectionIsNull()
        {
            // `item.Variant == null` must agree with the web, which returns the
            // stored pair - and null when there is no selection.
            NeoClient client = LoadClient();
            NSGetterEvaluator.Context ctx = Context(client);
            client.ProjectDataForRuntime.values["value-empty-holder"] =
                ObjectValue(
                    "value-empty-holder",
                    WidgetClassId,
                    ("Label", "value-target-label"),
                    ("Chosen", "value-target-empty-choice"));

            object? read = NSGetterEvaluator.Evaluate(
                Getter(Return(MemberRead("value-empty-holder", "Chosen"))),
                ctx);

            Assert.IsNull(read);
        }

        // -------------------------------------------------------------------
        // 2.2 / 11 - a variant graph is rooted at its RECORD, not at a member,
        // so the load-time reachability walk must treat it as live.
        // -------------------------------------------------------------------

        [Test]
        public void VariantGraphs_LoadWithoutAnUnreferencedValueWarning()
        {
            // Every other value row is reachable from Assets/Save/Session. A
            // variant's is reachable only from its variant record, so a walk
            // that did not know about variant roots would report the whole
            // graph as unreferenced (or drop it).
            ProjectData data = BuildVariantProjectData();

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            // No warning was logged during load: an unhandled Debug.LogWarning
            // fails an EditMode test through the log handler, so reaching here
            // with the graph intact is the assertion.
            LogAssert.NoUnexpectedReceived();
            Assert.IsTrue(client.TryGetVariant("variant-up", out VariantRecord? record));
            Assert.IsTrue(client.TryGetValue(
                record!.valueId,
                out ObjectMemberValue? root));
            Assert.AreEqual(VariantClassId, root!.classId);
            // The graph beneath it is still readable, which is what "live"
            // has to mean for the construction path to work at all.
            Assert.IsTrue(root.value!.ContainsKey("Initialize"));
        }

        [Test]
        public void VirtualReplay_NamedVariantUsesTheStoredGenericStamp()
        {
            const string paramT = "widget-param-t";
            ProjectData data = BuildVariantProjectData();
            NeoSchemaClass widget = data.classes[WidgetClassId];
            widget.genericParams = new List<GenericParamDeclaration>
            {
                new() { id = paramT, name = "T" },
            };
            widget.schema["Payload"] = "widget-payload";
            data.members["widget-payload"] = new GenericMember
            {
                id = "widget-payload",
                projectId = ProjectId,
                name = "Payload",
                kind = MemberKind.Generic,
                genericParamId = paramT,
            };
            ((ClassMember)data.members["lookup-entry"]).classArguments =
                new Dictionary<string, TypeBinding>
                {
                    [paramT] = TestTypeBindings.Of(MemberKind.String, required: false),
                };

            data.classes["root-class"].schema["Stored"] = "stored-widget";
            data.members["stored-widget"] = new ClassMember
            {
                id = "stored-widget",
                projectId = ProjectId,
                name = "Stored",
                kind = MemberKind.Class,
                DeclaredClassId = WidgetClassId,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Save,
                classArguments = new Dictionary<string, TypeBinding>
                {
                    [paramT] = TestTypeBindings.Of(MemberKind.Int, required: false),
                },
            };
            var stored = ObjectValue("stored-widget-value", WidgetClassId);
            stored.value!["Payload"] = "stored-payload";
            data.values["stored-payload"] = new StringMemberValue { id = "stored-payload", value = "from stamp" };
            stored.instanceVariantId = "variant-up";
            stored.genericBindings = TestTypeBindings.Stamp((paramT, TestTypeBindings.Of(MemberKind.String, required: false)));
            data.values[stored.id] = stored;
            ((ObjectMemberValue)data.values["value-save"]).value!["Stored"] = stored.id;
            // P127 §4.9: each variant of the generic Widget closes it.
            foreach (VariantRecord variant in data.variants.Values)
                variant.typeArguments = stored.genericBindings;
            data.variantFolders[LookupFolderId].typeArguments = stored.genericBindings;

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable replayed = client.save
                .Get<NeoMemberClassWritable>("Stored");

            Assert.AreEqual("up", ReadLabel(client, replayed));
            Assert.AreEqual(
                "from stamp",
                replayed.Get<NeoMemberStringWritable>("Payload").value!.value);
        }

        // -------------------------------------------------------------------
        // P127 §4.9 — a generic class's variant targets one closed
        // construction, which its record stores.
        // -------------------------------------------------------------------

        private const string WidgetParamT = "widget-param-t";
        private const string VariantTargetParam = "variant-param-target";

        [Test]
        public void GenericVariantAndFolderRecordsReadTheirClosedTarget()
        {
            const string variantJson = "{\"id\":\"v\",\"projectId\":\"p\",\"classId\":\"box\",\"typeArguments\":{\"box-t\":{\"kind\":0,\"type\":{\"type\":2,\"required\":true}}},\"name\":\"Small\",\"folder\":\"Trees\",\"valueId\":\"value-v\"}";
            const string folderJson = "{\"id\":\"f\",\"classId\":\"box\",\"typeArguments\":{\"box-t\":{\"kind\":0,\"type\":{\"type\":2,\"required\":true}}},\"path\":\"Trees\"}";

            VariantRecord variant = Newtonsoft.Json.JsonConvert.DeserializeObject<VariantRecord>(variantJson)!;
            VariantFolderRecord folder = Newtonsoft.Json.JsonConvert.DeserializeObject<VariantFolderRecord>(folderJson)!;

            Assert.AreEqual(TestTypeBindings.Of(MemberKind.Int), variant.typeArguments!["box-t"]);
            Assert.AreEqual(TestTypeBindings.Of(MemberKind.Int), folder.typeArguments!["box-t"]);
            StringAssert.Contains(
                "\"typeArguments\":{\"box-t\":{\"kind\":0,\"type\":{\"type\":2,\"required\":true}}}",
                Newtonsoft.Json.JsonConvert.SerializeObject(variant));
            Assert.IsNull(Newtonsoft.Json.JsonConvert.DeserializeObject<VariantRecord>(
                "{\"id\":\"v\",\"classId\":\"box\",\"name\":\"Small\",\"valueId\":\"value-v\"}")!.typeArguments);
            var open = Assert.Catch<Newtonsoft.Json.JsonSerializationException>(() =>
                Newtonsoft.Json.JsonConvert.DeserializeObject<VariantRecord>(
                    "{\"id\":\"v\",\"classId\":\"box\",\"typeArguments\":{\"box-t\":{\"kind\":1,\"owner\":{\"type\":7,\"classId\":\"box\"},\"param\":\"box-t\"}},\"name\":\"Small\",\"valueId\":\"value-v\"}"))!;
            StringAssert.Contains("a stamp can't hold yet", open.Message);
        }

        [Test]
        public void GenericVariantInitializeBuildsItsClosedTarget()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(GenericWidgetProjectData());

            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-up"]);

            Assert.AreEqual("up", ReadLabel(client, node));
            Assert.AreEqual(TestTypeBindings.Of(MemberKind.Int), ClosedArgument(client, node));
            // The graph's TObject is the record's Widget<int>, not a stamp.
            Assert.AreEqual(
                TestTypeBindings.Of(MemberKind.Int),
                NeoClient.VariantTarget(client.variants["variant-up"]).Bindings![WidgetParamT]);
        }

        [Test]
        public void GenericVariantAppliesToItsClosedTarget()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(GenericWidgetProjectData());
            string targetId = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-plain"]).value!.id;

            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-up")))),
                Context(client));

            Assert.AreEqual("up", ReadRowLabel(client, targetId));
            Assert.AreEqual("apply-ran", ReadRowMember(client, targetId, "Trace"));
        }

        [Test]
        public void GenericVariantRefusesAnotherConstructionOfItsClass()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(GenericWidgetProjectData());

            Exception error = Assert.Catch(() =>
                NSGetterEvaluator.Evaluate(
                    Getter(Return(VariantApplyPointer(
                        WidgetConstructor(new PrimitiveTypeInfo { type = MemberKind.String, required = true }),
                        VariantRef(WidgetClassId, "variant-up")))),
                    Context(client)))!;

            StringAssert.Contains("binding param 'widget-param-t' of class 'widget-class' to 'int', but the instance binds it to 'string'", error.Message);
        }

        /// <summary>
        /// A construction records every closed parameter, including one no
        /// member reads, so variant admission checks that parameter too.
        /// </summary>
        [Test]
        public void GenericVariantRefusesAnotherConstructionWhoseParamNoMemberReads()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(GenericWidgetProjectData(payload: false));

            Exception error = Assert.Catch(() =>
                NSGetterEvaluator.Evaluate(
                    Getter(Return(VariantApplyPointer(
                        WidgetConstructor(new PrimitiveTypeInfo { type = MemberKind.String, required = true }, payload: false),
                        VariantRef(WidgetClassId, "variant-up")))),
                    Context(client)))!;

            StringAssert.Contains("but the instance binds it to 'string'", error.Message);
        }

        /// <summary>
        /// #638: a generic variant's new instance stores the closed target
        /// its record names, so it keeps its arguments in a slot that spells
        /// none, and through a reload.
        /// </summary>
        [Test]
        public void GenericVariantInitializeStampsItsClosedTarget()
        {
            ProjectData data = GenericWidgetProjectData();
            AddHeldWidget(data);
            string saved;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var node = NeoVariantSupport.InitializeNode(client, WidgetClassId, client.variants["variant-up"]);
                Assert.AreEqual(TestTypeBindings.Of(MemberKind.Int), ((ObjectMemberValue)node.value!).genericBindings![WidgetParamT]);
                node.Get<NeoMemberIntWritable>("Payload").Set(7);
                client.save.SetSerializedValue("Held", NeoValueWritePayload.FromValueReference(node.value!.id));
                saved = client.SerializeSaveData();
            }
            using NeoClient reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            var held = reopened.save.Get<NeoMemberClass>("Held");
            Assert.AreEqual("up", ReadLabel(reopened, held));
            Assert.AreEqual(7d, held.Get<NeoMemberInt>("Payload").value?.value);
        }

        [Test]
        public void GenericVariantRefusesAnInitializeThatBuildsAnotherConstruction()
        {
            ProjectData data = GenericWidgetProjectData();
            data.values["value-up-initialize"] = Closure(
                "value-up-initialize",
                Return(WidgetConstructor(new PrimitiveTypeInfo { type = MemberKind.String, required = true })));
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            Exception error = Assert.Catch(() => NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-up"]))!;

            // #638: Initialize() constructs as its root's first expansion,
            // which closes the construction to the variant's target, as a
            // cold load does.
            StringAssert.Contains("type argument 'widget-param-t' does not match closed class 'widget-class'", error.Message);
        }

        [Test]
        public void GenericLookupVariantThreadsItsRowThroughTheClosedTarget()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(GenericWidgetProjectData());
            NSGetterEvaluator.Context ctx = Context(client);

            object? made = NSGetterEvaluator.Evaluate(
                Getter(Return(VariantInitializePointer(
                    VariantRef(WidgetClassId, "variant-lookup"),
                    Reference("value-target")))),
                ctx);
            string targetId = NeoVariantSupport.InitializeNode(
                client, WidgetClassId, client.variants["variant-plain"]).value!.id;
            NSGetterEvaluator.Evaluate(
                Getter(Return(VariantApplyPointer(
                    Reference(targetId),
                    VariantRef(WidgetClassId, "variant-lookup"),
                    Reference("value-target")))),
                ctx);

            Assert.IsNotNull(made);
            Assert.AreEqual("target", ReadRowLabel(client, targetId));
        }

        [Test]
        public void GenericVariantClosesOverATypeNoMemberDeclares()
        {
            // A type argument is a binding (P127 §12.1), so it needs no member to describe it.
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(GenericWidgetProjectData(TestTypeBindings.Of(MemberKind.Decimal)));

            Assert.AreEqual(
                TestTypeBindings.Of(MemberKind.Decimal),
                NeoClient.VariantTarget(client.variants["variant-lookup"]).Bindings![WidgetParamT]);
        }

        [TestCase("missing", "has no typeArguments, but class 'Widget' is generic")]
        [TestCase("extra", "binds 'stray', which class 'Widget' doesn't declare")]
        [TestCase("unbound", "leaves param 'T' (widget-param-t) of class 'Widget' unbound")]
        [TestCase("folder", "closes class 'widget-class' unlike its folder 'lookup-folder'")]
        [TestCase("plain", "carries typeArguments, but class 'Root' declares no params")]
        public void VariantTypeArgumentsMustCloseTheirClass(string defect, string message)
        {
            ProjectData data = GenericWidgetProjectData();
            VariantRecord lookup = data.variants["variant-lookup"];
            switch (defect)
            {
                case "missing":
                    lookup.typeArguments = null;
                    break;
                case "extra":
                    lookup.typeArguments = new Dictionary<string, TypeBinding>(lookup.typeArguments!)
                    {
                        ["stray"] = TestTypeBindings.Of(MemberKind.Int),
                    };
                    break;
                case "unbound":
                    lookup.typeArguments = new Dictionary<string, TypeBinding>
                    {
                        ["stray"] = TestTypeBindings.Of(MemberKind.Int),
                    };
                    break;
                case "folder":
                    lookup.typeArguments = new Dictionary<string, TypeBinding>
                    {
                        [WidgetParamT] = TestTypeBindings.Of(MemberKind.String),
                    };
                    break;
                case "plain":
                    lookup.classId = "root-class";
                    break;
            }

            var error = Assert.Throws<InvalidOperationException>(() =>
                NeoTestSaveStack.ClientFromSchema(data).Dispose())!;

            StringAssert.Contains(message, error.Message);
        }

        /// <summary>
        /// The variant fixture with Widget made <c>Widget&lt;T&gt;</c>, every
        /// variant and folder closing it with <paramref name="argument"/>
        /// (<c>int</c> by default), and the seeded <c>NeoVariant&lt;TObject&gt;</c>
        /// typing its Overrides by TObject so the record's target closes the graph.
        /// </summary>
        private static ProjectData GenericWidgetProjectData(TypeBinding? argument = null, bool payload = true)
        {
            argument ??= TestTypeBindings.Of(MemberKind.Int);
            ProjectData data = BuildVariantProjectData();
            NeoSchemaClass widget = data.classes[WidgetClassId];
            widget.genericParams = new List<GenericParamDeclaration>
            {
                new() { id = WidgetParamT, name = "T" },
            };
            if (payload)
            {
                widget.schema["Payload"] = "widget-payload";
                data.members["widget-payload"] = new GenericMember
                {
                    id = "widget-payload",
                    projectId = ProjectId,
                    name = "Payload",
                    kind = MemberKind.Generic,
                    genericParamId = WidgetParamT,
                    Requirement = NeoMemberRequirementKind.Optional,
                };
            }
            ((ClassMember)data.members["lookup-entry"]).classArguments = new Dictionary<string, TypeBinding>
            {
                [WidgetParamT] = TestTypeBindings.Of(MemberKind.Int),
            };
            data.classes[VariantClassId].genericParams = new List<GenericParamDeclaration>
            {
                new() { id = VariantTargetParam, name = "TObject" },
            };
            data.members["variant-overrides"] = new GenericMember
            {
                id = "variant-overrides",
                projectId = ProjectId,
                name = "Overrides",
                kind = MemberKind.Generic,
                genericParamId = VariantTargetParam,
                Payload = NeoMemberPayloadKind.Partial,
            };
            foreach (VariantRecord variant in data.variants.Values)
                variant.typeArguments = new Dictionary<string, TypeBinding> { [WidgetParamT] = argument };
            data.variantFolders[LookupFolderId].typeArguments =
                new Dictionary<string, TypeBinding> { [WidgetParamT] = argument };
            TypeInfo closed = NeoTypeBindings.ToTypeInfo(argument);
            data.values["value-up-initialize"] = Closure(
                "value-up-initialize",
                Return(WidgetConstructor(closed, payload)));
            data.values["value-plain-initialize"] = Closure(
                "value-plain-initialize",
                Return(WidgetConstructor(closed, payload)));
            data.values["value-lookup-initialize"] = LookupClosure(
                "value-lookup-initialize",
                Return(WidgetConstructor(closed, payload)));
            return data;
        }

        /// <summary><c>new Widget&lt;argument&gt;(Payload: …)</c>, for an int or string argument; without Payload when the fixture has none.</summary>
        private static FunctionPointer WidgetConstructor(TypeInfo argument, bool payload = true)
        {
            ValuePointer payloadValue = argument.type == MemberKind.Int ? IntLiteral(7) : Literal("seven");
            ClassTypeInfo widget = ClassType(WidgetClassId);
            widget.typeArguments = new Dictionary<string, TypeInfo> { [WidgetParamT] = argument };
            return new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = widget,
                        fields = payload
                            ? new[]
                            {
                                new FunctionClassConstructorField
                                {
                                    schemaKey = "Payload",
                                    memberId = "widget-payload",
                                    valuePointer = payloadValue,
                                },
                            }
                            : Array.Empty<FunctionClassConstructorField>(),
                    },
                },
            };
        }

        /// <summary>The closed type an instance's construction binds Widget's T to.</summary>
        private static TypeBinding ClosedArgument(NeoClient client, NeoMemberClass node) =>
            NeoTypeBindings.OfEntry(client, node.GenericEnv[WidgetParamT], node.GenericEnv);

        // -------------------------------------------------------------------
        // Revision handshake.
        // -------------------------------------------------------------------

        [Test]
        public void CompilerRevision_CurrentIsTwenty()
        {
            Assert.AreEqual(20, FunctionWithReturnType.CurrentCompilerRevision);
        }

        [Test]
        public void ConditionalPointer_PreparesAtTheCurrentRevision()
        {
            NeoClient client = LoadClient();
            var conditional = new ConditionalPointer
            {
                type = PointerKind.Conditional,
                condition = new ValuePointer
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
                },
                whenTrue = Literal("yes"),
                whenFalse = Literal("no"),
            };
            FunctionWithReturnType body = Getter(Return(conditional));
            Assert.DoesNotThrow(() =>
                NeoScriptExecutor.EnterCallback(body, Context(client)));
        }

        [Test]
        public void DelegateClosurePointer_PreparesAtTheCurrentRevision()
        {
            NeoClient client = LoadClient();
            var stringType = new PrimitiveTypeInfo
            {
                type = MemberKind.String,
                required = true,
            };
            var delegateType = new DelegateTypeInfo
            {
                type = MemberKind.NSDelegate,
                required = true,
                returnTypeInfo = stringType,
                argumentTypes = Array.Empty<TypeInfo>(),
            };
            FunctionWithReturnType closureAction = Getter(Return(Literal("yes")));
            var closure = new DelegateClosurePointer
            {
                type = PointerKind.DelegateClosure,
                typeInfo = delegateType,
                action = closureAction,
                captures = Array.Empty<Pointer>(),
            };
            FunctionWithReturnType body = Getter(Return(closure));
            body.typeInfo = delegateType;
            Assert.DoesNotThrow(() =>
                NeoScriptExecutor.EnterCallback(body, Context(client)));
        }

        [Test]
        public void GenericEqualsFallback_PreparesAtTheCurrentRevision()
        {
            NeoClient client = LoadClient();
            var seven = new ValuePointer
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
            };
            var call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberKey = "Equals",
                receiver = CallReceiver.Instance(seven),
                args = new Pointer[] { seven },
                missingMemberFallback = "valueEquality",
                callSiteId = "generic-equals-revision",
            };
            FunctionWithReturnType body = Getter(Return(call));
            body.typeInfo = new PrimitiveTypeInfo
            {
                type = MemberKind.Bool,
                required = true,
            };
            Assert.DoesNotThrow(() =>
                NeoScriptExecutor.EnterCallback(body, Context(client)));
        }

        // -------------------------------------------------------------------
        // Fixture.
        // -------------------------------------------------------------------

        private static NeoClient LoadClient()
        {
            return NeoTestSaveStack.ClientFromSchema(BuildVariantProjectData());
        }

        private static NSGetterEvaluator.Context Context(NeoClient client)
        {
            var ctx = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: null,
                valueOwnership: NeoValueOwnership.Session);
            return ctx.WithRoot(NeoScriptValueMarshaller.ResolveRoot(client, ctx));
        }

        /// <summary>
        /// A Session-owned Widget to apply variants to. Application writes, so
        /// an Asset-owned row is correctly refused as read-only.
        /// </summary>
        private static string NewSessionInstance(NeoClient client)
        {
            NeoMemberClassWritable node = NeoVariantSupport.InitializeNode(
                client,
                WidgetClassId,
                record: null);
            return node.value?.id
                ?? throw new InvalidOperationException("No instance row.");
        }

        private static string ReadLabel(NeoClient client, NeoMemberClass node)
        {
            return node.TryGet("Label", out NeoMemberString? label)
                ? label.value?.value ?? string.Empty
                : string.Empty;
        }

        private static string ReadRowLabel(NeoClient client, string valueId)
        {
            return ReadRowMember(client, valueId, "Label");
        }

        /// <summary>The value id a schema key resolves to on a Session row.</summary>
        private static string? ReadRowMemberValueId(
            NeoClient client,
            string valueId,
            string schemaKey)
        {
            var member = new ClassMember
            {
                id = $"__variant_test_id_{valueId}_{schemaKey}",
                projectId = ProjectId,
                name = "Variant test receiver",
                kind = MemberKind.Class,
                DeclaredClassId = WidgetClassId,
            };
            using var node = new NeoMemberClass(
                client,
                member,
                valueId,
                NeoValueOwnership.Session);
            return node.TryGet(schemaKey, out NeoMemberString? value)
                ? value.value?.id
                : null;
        }

        private static string ReadRowMember(
            NeoClient client,
            string valueId,
            string schemaKey)
        {
            var member = new ClassMember
            {
                id = $"__variant_test_{valueId}_{schemaKey}",
                projectId = ProjectId,
                name = "Variant test receiver",
                kind = MemberKind.Class,
                DeclaredClassId = WidgetClassId,
            };
            using var node = new NeoMemberClass(
                client,
                member,
                valueId,
                NeoValueOwnership.Session);
            return node.TryGet(schemaKey, out NeoMemberString? value)
                ? value.value?.value ?? string.Empty
                : string.Empty;
        }

        private static ProjectData BuildVariantProjectData()
        {
            var rootClass = new NeoSchemaClass
            {
                id = "root-class",
                projectId = ProjectId,
                name = "Root",
                schema = new Dictionary<string, string>
                {
                    ["Catalog"] = LookupCollectionMemberId,
                },
            };
            var widgetClass = new NeoSchemaClass
            {
                id = WidgetClassId,
                projectId = ProjectId,
                name = "Widget",
                schema = new Dictionary<string, string>
                {
                    ["Label"] = "widget-label",
                    // Written only by Apply, never by any Overrides partial, so
                    // a skipped Apply is observable.
                    ["Trace"] = "widget-trace",
                    // P67 6 - a Variant member, read through an ordinary keyOf
                    // member pointer rather than a static Variants path.
                    ["Chosen"] = "widget-chosen",
                },
            };
            // The seeded family, reduced to the shape the handle reads.
            var variantClass = new NeoSchemaClass
            {
                id = VariantClassId,
                projectId = ProjectId,
                name = "NeoVariant",
                schema = new Dictionary<string, string>
                {
                    ["Initialize"] = "variant-initialize",
                    ["Apply"] = "variant-apply",
                    ["Overrides"] = "variant-overrides",
                },
            };

            ClassMember rootAssets = RootMember("root-assets", "Assets", "value-assets");
            ClassMember rootSave = RootMember("root-save", "Save", "value-save", NeoMemberStorage.Save);
            ClassMember rootSession =
                RootMember("root-session", "Session", "value-session", NeoMemberStorage.Session);

            var values = new Dictionary<string, MemberValue>
            {
                ["value-assets"] = ObjectValue(
                    "value-assets",
                    rootClass.id,
                    ("Catalog", LookupCollectionValueId)),
                ["value-save"] = ObjectValue("value-save", rootClass.id),
                ["value-session"] = ObjectValue("value-session", rootClass.id),

                // A pre-existing widget instance for the application path.
                ["value-target"] = ObjectValue(
                    "value-target",
                    WidgetClassId,
                    ("Label", "value-target-label"),
                    ("Chosen", "value-target-chosen")),
                ["value-target-label"] = StringValue("value-target-label", "target"),
                ["value-target-chosen"] = new VariantMemberValue
                {
                    id = "value-target-chosen",
                    value = new VariantRefValue
                    {
                        classId = WidgetClassId,
                        variantId = "variant-up",
                    },
                    createdAt = "x",
                    updatedAt = "x",
                },
                ["value-target-empty-choice"] = new VariantMemberValue
                {
                    id = "value-target-empty-choice",
                    value = null,
                    createdAt = "x",
                    updatedAt = "x",
                },
                [LookupCollectionValueId] = new ArrayMemberValue
                {
                    id = LookupCollectionValueId,
                    value = new[] { "value-target" },
                    createdAt = "x",
                    updatedAt = "x",
                },

                // Variant "Up": constructs the widget, Overrides Label, and
                // declares an Apply so the construction path can be shown to
                // skip it.
                ["value-variant-up"] = ObjectValue(
                    "value-variant-up",
                    VariantClassId,
                    ("Initialize", "value-up-initialize"),
                    ("Apply", "value-up-apply"),
                    ("Overrides", "value-up-overrides")),
                ["value-up-initialize"] = Closure(
                    "value-up-initialize",
                    Return(ClassConstructorPointer(WidgetClassId))),
                ["value-up-apply"] = VoidClosure(
                    "value-up-apply",
                    AssignMember("Label", "applied"),
                    AssignMember("Trace", "apply-ran")),
                ["value-up-overrides"] = ObjectValue(
                    "value-up-overrides",
                    WidgetClassId,
                    ("Label", "value-up-override-label")),
                ["value-up-override-label"] = StringValue("value-up-override-label", "up"),

                // Variant "Down": §3.3's delegating shape — its initialize is
                // `Widget.Variants.Up.Initialize()`.
                ["value-variant-down"] = ObjectValue(
                    "value-variant-down",
                    VariantClassId,
                    ("Initialize", "value-down-initialize"),
                    ("Overrides", "value-down-overrides")),
                ["value-down-initialize"] = Closure(
                    "value-down-initialize",
                    Return(VariantInitializePointer(
                        VariantRef(WidgetClassId, "variant-up")))),
                ["value-down-overrides"] = ObjectValue(
                    "value-down-overrides",
                    WidgetClassId,
                    ("Label", "value-down-override-label")),
                ["value-down-override-label"] =
                    StringValue("value-down-override-label", "down"),

                // Variant "Plain": Overrides only — declarative-only application.
                ["value-variant-plain"] = ObjectValue(
                    "value-variant-plain",
                    VariantClassId,
                    ("Initialize", "value-plain-initialize"),
                    ("Overrides", "value-plain-overrides")),
                ["value-plain-initialize"] = Closure(
                    "value-plain-initialize",
                    Return(ClassConstructorPointer(WidgetClassId))),
                ["value-plain-overrides"] = ObjectValue(
                    "value-plain-overrides",
                    WidgetClassId,
                    ("Label", "value-plain-override-label")),
                ["value-plain-override-label"] =
                    StringValue("value-plain-override-label", "plain"),

                // P68 lookup variant: Initialize consumes the row while
                // constructing; Apply copies the row's Label onto the target,
                // making row-argument threading observable on device.
                ["value-variant-lookup"] = ObjectValue(
                    "value-variant-lookup",
                    VariantClassId,
                    ("Initialize", "value-lookup-initialize"),
                    ("Apply", "value-lookup-apply")),
                ["value-lookup-initialize"] = LookupClosure(
                    "value-lookup-initialize",
                    Return(ClassConstructorPointer(WidgetClassId))),
                ["value-lookup-apply"] = LookupVoidClosure(
                    "value-lookup-apply",
                    AssignMember(
                        "Label",
                        VariableMemberRead("__row__", "Label"))),
            };

            return new ProjectData
            {
                project = new Project
                {
                    id = ProjectId,
                    name = "P67 Variant IR Tests",
                    rootAssetsMemberId = rootAssets.id,
                    rootSaveFileMemberId = rootSave.id,
                    rootSessionMemberId = rootSession.id,
                },
                members = new Dictionary<string, JsonMember>
                {
                    [rootAssets.id] = rootAssets,
                    [rootSave.id] = rootSave,
                    [rootSession.id] = rootSession,
                    ["widget-label"] = StringField("widget-label", "Label"),
                    ["widget-trace"] = StringField("widget-trace", "Trace"),
                    ["widget-chosen"] = new VariantMember
                    {
                        id = "widget-chosen",
                        projectId = ProjectId,
                        name = "Chosen",
                        kind = MemberKind.Variant,
                        Requirement = NeoMemberRequirementKind.Optional,
                        Storage = NeoMemberStorage.Session,
                        createdAt = "x",
                        updatedAt = "x",
                    },
                    ["lookup-entry"] = new ClassMember
                    {
                        id = "lookup-entry",
                        projectId = ProjectId,
                        name = "Entry",
                        kind = MemberKind.Class,
                        DeclaredClassId = WidgetClassId,
                        Requirement = NeoMemberRequirementKind.Required,
                        Storage = NeoMemberStorage.Immutable,
                        createdAt = "x",
                        updatedAt = "x",
                    },
                    [LookupCollectionMemberId] = new ListMember
                    {
                        id = LookupCollectionMemberId,
                        projectId = ProjectId,
                        name = "Catalog",
                        kind = MemberKind.List,
                        entryMemberId = "lookup-entry",
                        Requirement = NeoMemberRequirementKind.Required,
                        Storage = NeoMemberStorage.Immutable,
                        createdAt = "x",
                        updatedAt = "x",
                    },
                    // `Initialize` returns TObject; `Apply` is void (§1).
                    ["variant-initialize"] = DelegateField(
                        "variant-initialize",
                        "Initialize",
                        ClassType(WidgetClassId)),
                    ["variant-apply"] = DelegateField(
                        "variant-apply",
                        "Apply",
                        new VoidTypeInfo { type = MemberKind.Void, required = true }),
                    ["variant-overrides"] = PartialField("variant-overrides", "Overrides"),
                },
                values = values,
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [widgetClass.id] = widgetClass,
                    [variantClass.id] = variantClass,
                },
                variants = new Dictionary<string, VariantRecord>
                {
                    ["variant-up"] = Variant("variant-up", "Up", "value-variant-up"),
                    ["variant-down"] = Variant("variant-down", "Down", "value-variant-down"),
                    ["variant-plain"] = Variant("variant-plain", "Plain", "value-variant-plain"),
                    ["variant-lookup"] = new VariantRecord
                    {
                        id = "variant-lookup",
                        projectId = ProjectId,
                        classId = WidgetClassId,
                        name = "Lookup",
                        folder = "Stages",
                        valueId = "value-variant-lookup",
                        createdAt = "x",
                        updatedAt = "x",
                    },
                },
                variantFolders = new Dictionary<string, VariantFolderRecord>
                {
                    [LookupFolderId] = new VariantFolderRecord
                    {
                        id = LookupFolderId,
                        classId = WidgetClassId,
                        path = "Stages",
                        binding = new VariantFolderBinding
                        {
                            collectionMemberId = LookupCollectionMemberId,
                            collectionValueId = LookupCollectionValueId,
                        },
                    },
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot();
        }

        /// <summary>
        /// The variant fixture with a cloned <c>Box Data</c> field and a
        /// variant-up Initialize that writes into the clone.
        /// </summary>
        private static ProjectData ClonedBoxProjectData()
        {
            ProjectData data = BuildVariantProjectData();
            AddClonedBoxField(data);
            // `var placed = new Widget(); placed.Data.Count = 1; return placed;`
            data.values["value-up-initialize"] = Closure("value-up-initialize",
                new VariableInstruction
                {
                    type = InstructionKind.Variable,
                    variable = new Variable
                    {
                        id = "placed",
                        typeInfo = ClassType(WidgetClassId),
                        pointer = ClassConstructorPointer(WidgetClassId),
                    },
                },
                new AssignInstruction
                {
                    type = InstructionKind.Assign,
                    target = new WriteTarget
                    {
                        pointer = PointerKeyOf(VariableMemberRead("placed", "Data"), "Count"),
                        typeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                    },
                    pointer = IntLiteral(1),
                },
                Return(VariableRef("placed")));
            return data;
        }

        /// <summary>Adds <c>class Box { int Count = 0; }</c>.</summary>
        private static void AddBoxClass(ProjectData data)
        {
            data.classes[BoxClassId] = new NeoSchemaClass
            {
                id = BoxClassId,
                projectId = ProjectId,
                name = "Box",
                schema = new Dictionary<string, string> { ["Count"] = "box-count" },
            };
            data.members["box-count"] = new IntMember
            {
                id = "box-count",
                projectId = ProjectId,
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Optional,
                defaultValue = new NumberMemberValueBase { value = 0 },
                Storage = NeoMemberStorage.Session,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        /// <summary>
        /// The shape of a seed placed from its variant: a Widget field
        /// <c>Box Group = new()</c>, variant-plain's Overrides reduced to
        /// <c>Group = new { Count = 7 }</c>, and an Initialize that applies
        /// variant-plain to the Widget it builds, as a plant's
        /// <c>RefreshVariant()</c> does. Dropping the unset <c>Chosen</c>
        /// leaves that construction complete, so nothing expands it.
        /// </summary>
        private static void AddOverriddenBoxGroup(ProjectData data)
        {
            AddBoxClass(data);
            data.values["value-plain-initialize"] = Closure("value-plain-initialize",
                Return(VariantApplyPointer(ClassConstructorPointer(WidgetClassId),
                    VariantRef(WidgetClassId, "variant-plain"))));
            data.members["widget-group"] = new ClassMember
            {
                id = "widget-group",
                projectId = ProjectId,
                name = "Group",
                kind = MemberKind.Class,
                DeclaredClassId = BoxClassId,
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Session,
                defaultValue = new ObjectMemberValueBase
                {
                    classId = BoxClassId,
                    value = new Dictionary<string, string>(),
                },
                createdAt = "x",
                updatedAt = "x",
            };
            data.classes[WidgetClassId].schema["Group"] = "widget-group";
            data.classes[WidgetClassId].schema.Remove("Chosen");
            ((ObjectMemberValue)data.values["value-plain-overrides"]).value = new Dictionary<string, string>
            {
                ["Group"] = "value-plain-override-group",
            };
            data.values["value-plain-override-group"] = ObjectValue(
                "value-plain-override-group", BoxClassId, ("Count", "value-plain-override-group-count"));
            data.values["value-plain-override-group-count"] = new NumberMemberValue
            {
                id = "value-plain-override-group-count",
                value = 7,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        /// <summary>
        /// A Widget field <c>IReward Reward = new Box()</c>, implemented by Box
        /// and <c>Tag { int Points }</c>, with variant-plain's Overrides reduced
        /// to <c>Reward = new Tag { Points = 3 }</c>.
        /// </summary>
        private static void AddOverriddenInterfaceReward(ProjectData data)
        {
            AddBoxClass(data);
            data.interfaces = new Dictionary<string, Interface>
            {
                [RewardInterfaceId] = new()
                {
                    id = RewardInterfaceId,
                    projectId = ProjectId,
                    name = "IReward",
                    members = new Dictionary<string, InterfaceMember>(),
                },
            };
            data.classes[BoxClassId].implementsInterfaces = new List<InterfaceConstruction> { new() { interfaceId = RewardInterfaceId } };
            data.classes[TagClassId] = new NeoSchemaClass
            {
                id = TagClassId,
                projectId = ProjectId,
                name = "Tag",
                schema = new Dictionary<string, string> { ["Points"] = "tag-points" },
                implementsInterfaces = new List<InterfaceConstruction> { new() { interfaceId = RewardInterfaceId } },
            };
            data.members["tag-points"] = new IntMember
            {
                id = "tag-points",
                projectId = ProjectId,
                name = "Points",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Optional,
                defaultValue = new NumberMemberValueBase { value = 0 },
                Storage = NeoMemberStorage.Session,
                createdAt = "x",
                updatedAt = "x",
            };
            // An interface arm comes from the wire, which marks its declared fields.
            data.members["widget-reward"] = Newtonsoft.Json.JsonConvert.DeserializeObject<JsonMember>(
                $"{{'id':'widget-reward','projectId':'{ProjectId}','name':'Reward','kind':7,"
                    + $"'interfaceId':'{RewardInterfaceId}','requirement':1,'storage':3,"
                    + $"'defaultValue':{{'classId':'{BoxClassId}','value':{{}}}},'createdAt':'x','updatedAt':'x'}}")!;
            data.classes[WidgetClassId].schema["Reward"] = "widget-reward";
            data.classes[WidgetClassId].schema.Remove("Chosen");
            ((ObjectMemberValue)data.values["value-plain-overrides"]).value = new Dictionary<string, string>
            {
                ["Reward"] = "value-plain-override-reward",
            };
            data.values["value-plain-override-reward"] = ObjectValue(
                "value-plain-override-reward", TagClassId, ("Points", "value-plain-override-reward-points"));
            data.values["value-plain-override-reward-points"] = new NumberMemberValue
            {
                id = "value-plain-override-reward-points",
                value = 3,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        /// <summary>
        /// Adds an Asset-held <c>Box { int Count = 5 }</c> at
        /// <c>root.Assets.Box</c> and a Widget field
        /// <c>Box Data = root.Assets.Box.Clone()</c>.
        /// </summary>
        private static void AddClonedBoxField(ProjectData data)
        {
            AddBoxClass(data);
            data.members["assets-box"] = new ClassMember
            {
                id = "assets-box",
                projectId = ProjectId,
                name = "Box",
                kind = MemberKind.Class,
                DeclaredClassId = BoxClassId,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Immutable,
                createdAt = "x",
                updatedAt = "x",
            };
            data.classes["root-class"].schema["Box"] = "assets-box";
            ((ObjectMemberValue)data.values["value-assets"]).value!["Box"] = "value-assets-box";
            data.values["value-assets-box"] = ObjectValue(
                "value-assets-box", BoxClassId, ("Count", "value-assets-box-count"));
            data.values["value-assets-box-count"] = new NumberMemberValue
            {
                id = "value-assets-box-count",
                value = 5,
                createdAt = "x",
                updatedAt = "x",
            };
            data.members["widget-data"] = new ClassMember
            {
                id = "widget-data",
                projectId = ProjectId,
                name = "Data",
                kind = MemberKind.Class,
                DeclaredClassId = BoxClassId,
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Session,
                defaultValue = new ObjectMemberValueBase
                {
                    init = new InitializerBody
                    {
                        code = "root.Assets.Box.Clone()",
                        compiled = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            parameters = new[]
                            {
                                new Variable { id = "__this__", typeInfo = ClassType(WidgetClassId) },
                                new Variable { id = "__root__", typeInfo = ClassType("root-class") },
                            },
                            typeInfo = ClassType(BoxClassId),
                            instructions = new Instruction[]
                            {
                                Return(new FunctionPointer
                                {
                                    type = PointerKind.Function,
                                    function = new ClassCloneFunction
                                    {
                                        type = FunctionKind.ClassClone,
                                        info = new FunctionClassCloneInfo
                                        {
                                            receiverPointer = PointerKeyOf(
                                                VariableMemberRead("__root__", "Assets"),
                                                "Box"),
                                            schemaClassInfo = ClassType(BoxClassId),
                                        },
                                    },
                                }),
                            },
                        },
                    },
                },
                createdAt = "x",
                updatedAt = "x",
            };
            data.classes[WidgetClassId].schema["Data"] = "widget-data";
            // The authored widget carries its evaluated field like an export does.
            ((ObjectMemberValue)data.values["value-target"]).value!["Data"] = "value-target-data";
            data.values["value-target-data"] = ObjectValue("value-target-data", BoxClassId);
        }

        /// <summary>A Session-held <c>Widget? SessionHeld</c> on the root class.</summary>
        private static void AddSessionHeldWidget(ProjectData data)
        {
            data.members["root-session-held"] = new ClassMember
            {
                id = "root-session-held",
                projectId = ProjectId,
                name = "SessionHeld",
                kind = MemberKind.Class,
                DeclaredClassId = WidgetClassId,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Session,
                createdAt = "x",
                updatedAt = "x",
            };
            data.classes["root-class"].schema["SessionHeld"] = "root-session-held";
        }

        /// <summary>A C# handle to a stored row, as a generated wrapper is.</summary>
        private sealed class RowReference : INeoValueReference
        {
            internal RowReference(string valueId)
            {
                this.valueId = valueId;
            }

            public string? valueId
            {
                get;
            }
        }

        /// <summary>
        /// Adds an optional Save-held <c>Widget? Held</c> to the root class.
        /// No root row assigns it.
        /// </summary>
        private static void AddHeldWidget(ProjectData data)
        {
            data.members["root-held"] = new ClassMember
            {
                id = "root-held",
                projectId = ProjectId,
                name = "Held",
                kind = MemberKind.Class,
                DeclaredClassId = WidgetClassId,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Save,
                createdAt = "x",
                updatedAt = "x",
            };
            data.classes["root-class"].schema["Held"] = "root-held";
        }

        private const string BoxRecipeClassId = "box-recipe-class";

        /// <summary>
        /// Adds <c>class BoxRecipe(Box config) { }</c> and a Save-held
        /// <c>BoxRecipe? Recipe</c> to the root class.
        /// </summary>
        private static void AddBoxRecipe(ProjectData data)
        {
            data.classes[BoxRecipeClassId] = new NeoSchemaClass
            {
                id = BoxRecipeClassId,
                projectId = ProjectId,
                name = "BoxRecipe",
                constructorIds = new[] { "box-recipe-ctor" },
                schema = new Dictionary<string, string>(),
            };
            var config = new FunctionArgumentTypeInfo
            {
                name = "config",
                type = MemberKind.Class,
                classId = BoxClassId,
                required = true,
            };
            data.constructors["box-recipe-ctor"] = new ConstructorRecord
            {
                id = "box-recipe-ctor",
                projectId = ProjectId,
                classId = BoxRecipeClassId,
                argumentTypes = new[] { config },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        new Variable { id = "__this__", typeInfo = ClassType(BoxRecipeClassId) },
                        new Variable { id = "__root__", typeInfo = ClassType("root-class") },
                        new Variable { id = "__arg_0__", typeInfo = config },
                    },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            data.members["root-recipe"] = new ClassMember
            {
                id = "root-recipe",
                projectId = ProjectId,
                name = "Recipe",
                kind = MemberKind.Class,
                DeclaredClassId = BoxRecipeClassId,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Save,
                createdAt = "x",
                updatedAt = "x",
            };
            data.classes["root-class"].schema["Recipe"] = "root-recipe";
        }

        private sealed class BoxValue : NeoGeneratedClassValue
        {
            internal BoxValue(NeoClient client, NeoMemberClassWritable node)
                : base(client, node, BoxClassId, isReadOnly: false, inheritedStorageOwnership: NeoValueOwnership.Save)
            {
            }
        }

        private sealed class BoxRecipeValue : NeoGeneratedClassValue
        {
            internal BoxRecipeValue(NeoClient client, NeoMemberClassWritable node)
                : base(client, node, BoxRecipeClassId, isReadOnly: false, inheritedStorageOwnership: NeoValueOwnership.Session)
            {
            }
        }

        /// <summary>Save content whose Save root holds <paramref name="held"/>.</summary>
        private static string SaveContentHolding(ProjectData data, ObjectMemberValue held)
        {
            string content;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data))
                content = client.SerializeSaveData();
            JObject save = JObject.Parse(content);
            save["values"]![held.id] = JObject.FromObject(held);
            save["values"]!["value-save"] = JObject.FromObject(
                ObjectValue("value-save", "root-class", ("Held", held.id)));
            return save.ToString();
        }

        private static NeoMemberClass CatalogEntry(NeoClient client)
        {
            foreach (NeoMember entry in client.assets.Get<NeoMemberList>("Catalog"))
                return (NeoMemberClass)entry;
            throw new InvalidOperationException("The catalog has no entry.");
        }

        private static VariantRecord Variant(string id, string name, string valueId) => new()
        {
            id = id,
            projectId = ProjectId,
            classId = WidgetClassId,
            name = name,
            folder = null,
            valueId = valueId,
            createdAt = "x",
            updatedAt = "x",
        };

        // ---- IR builders ----

        private static ReturnInstruction Return(Pointer pointer) => new()
        {
            type = InstructionKind.Return,
            pointer = pointer,
        };

        private static ValuePointer Literal(string value) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                value = JToken.FromObject(value),
            },
        };

        private static ValuePointer IntLiteral(int value) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                value = JToken.FromObject(value),
            },
        };

        private static VariablePointer VariableRef(string variableId) => new()
        {
            type = PointerKind.Variable,
            variableId = variableId,
        };

        private static KeyOfPointer PointerKeyOf(Pointer pointer, string schemaKey) => new()
        {
            type = PointerKind.KeyOf,
            keyOf = new KeyOf
            {
                pointer = pointer,
                key = Literal(schemaKey),
            },
        };

        private static ReferencePointer Reference(string valueId) => new()
        {
            type = PointerKind.Reference,
            valueId = valueId,
        };

        private static VariantPointer VariantRef(
            string classId,
            string? variantId,
            string? rowValueId = null) => new()
            {
                type = PointerKind.Variant,
                classId = classId,
                variantId = variantId,
                rowValueId = rowValueId,
            };

        private static FunctionPointer VariantInitializePointer(
            Pointer variant,
            Pointer? row = null) => new()
            {
                type = PointerKind.Function,
                function = new VariantInitializeFunction
                {
                    type = FunctionKind.VariantInitialize,
                    info = new FunctionVariantInitializeInfo
                    {
                        variantPointer = variant,
                        rowPointer = row,
                        schemaClassInfo = ClassType(WidgetClassId),
                    },
                },
            };

        private static FunctionPointer VariantApplyPointer(
            Pointer receiver,
            VariantPointer variant,
            Pointer? row = null) => new()
            {
                type = PointerKind.Function,
                function = new VariantApplyFunction
                {
                    type = FunctionKind.VariantApply,
                    info = new FunctionVariantApplyInfo
                    {
                        receiverPointer = receiver,
                        variantPointer = variant,
                        rowPointer = row,
                        schemaClassInfo = ClassType(WidgetClassId),
                    },
                },
            };

        private static FunctionPointer VariantApplyPointerFrom(
            Pointer receiver,
            Pointer variant) => new()
            {
                type = PointerKind.Function,
                function = new VariantApplyFunction
                {
                    type = FunctionKind.VariantApply,
                    info = new FunctionVariantApplyInfo
                    {
                        receiverPointer = receiver,
                        variantPointer = variant,
                        schemaClassInfo = ClassType(WidgetClassId),
                    },
                },
            };

        private static FunctionPointer ClassConstructorPointer(string classId) => new()
        {
            type = PointerKind.Function,
            function = new ClassConstructorFunction
            {
                type = FunctionKind.ClassConstructor,
                info = new FunctionClassConstructorInfo
                {
                    schemaClassInfo = ClassType(classId),
                    fields = Array.Empty<FunctionClassConstructorField>(),
                },
            },
        };

        private static AssignInstruction AssignMember(
            string schemaKey,
            string value)
        {
            return AssignMember(schemaKey, Literal(value));
        }

        private static AssignInstruction AssignMember(
            string schemaKey,
            Pointer value) => new()
            {
                type = InstructionKind.Assign,
                target = new WriteTarget
                {
                    pointer = new KeyOfPointer
                    {
                        type = PointerKind.KeyOf,
                        keyOf = new KeyOf
                        {
                            pointer = new VariablePointer
                            {
                                type = PointerKind.Variable,
                                variableId = "__source__",
                            },
                            key = Literal(schemaKey),
                        },
                    },
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    },
                },
                pointer = value,
            };

        private static KeyOfPointer VariableMemberRead(string variableId, string schemaKey) =>
            PointerKeyOf(VariableRef(variableId), schemaKey);

        private static ClassTypeInfo ClassType(string classId) => new()
        {
            type = MemberKind.Class,
            required = true,
            classId = classId,
        };

        private static FunctionWithReturnType Getter(params Instruction[] instructions) => new()
        {
            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
            parameters = Array.Empty<Variable>(),
            instructions = instructions,
            typeInfo = new PrimitiveTypeInfo { type = MemberKind.Unknown, required = false },
        };

        /// <summary>
        /// A void-body closure — the shape `Apply` compiles to (§1's
        /// `NeoDelegate&lt;void, TObject&gt;`), which returns nothing.
        /// </summary>
        private static DelegateMemberValue VoidClosure(
            string id,
            params Instruction[] instructions)
        {
            DelegateMemberValue closure = Closure(id, instructions);
            var parameters = new List<Variable>(closure.value!.action!.parameters);
            parameters.Insert(2, new Variable { id = "__source__", typeInfo = ClassType(WidgetClassId) });
            closure.value.action.parameters = parameters.ToArray();
            closure.value!.action!.typeInfo = new PrimitiveTypeInfo
            {
                type = MemberKind.Null,
                required = true,
            };
            return closure;
        }

        private static DelegateMemberValue LookupVoidClosure(
            string id,
            params Instruction[] instructions)
        {
            DelegateMemberValue closure = LookupClosure(id, instructions);
            var parameters = new List<Variable>(closure.value!.action!.parameters);
            parameters.Insert(2, new Variable { id = "__source__", typeInfo = ClassType(WidgetClassId) });
            closure.value.action.parameters = parameters.ToArray();
            closure.value!.action!.typeInfo = new PrimitiveTypeInfo
            {
                type = MemberKind.Null,
                required = true,
            };
            return closure;
        }

        private static DelegateMemberValue LookupClosure(
            string id,
            params Instruction[] instructions)
        {
            DelegateMemberValue closure = Closure(id, instructions);
            var parameters = new List<Variable>(closure.value!.action!.parameters)
            {
                new Variable
                {
                    id = "__row__",
                    typeInfo = ClassType(WidgetClassId),
                },
            };
            closure.value.action.parameters = parameters.ToArray();
            return closure;
        }

        private static DelegateMemberValue Closure(
            string id,
            params Instruction[] instructions) => new()
            {
                id = id,
                createdAt = "x",
                updatedAt = "x",
                value = new NeoDelegateValue
                {
                    code = "// hand-built",
                    action = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[]
                    {
                        new Variable
                        {
                            id = "__this__",
                            typeInfo = ClassType(WidgetClassId),
                        },
                        new Variable
                        {
                            id = "__root__",
                            typeInfo = ClassType("root-class"),
                        },
                    },
                        instructions = instructions,
                        typeInfo = new PrimitiveTypeInfo
                        {
                            type = MemberKind.Unknown,
                            required = false,
                        },
                    },
                },
            };

        // ---- record builders ----

        private static ClassMember RootMember(
            string id,
            string name,
            string valueId,
            NeoMemberStorage storage = NeoMemberStorage.Inherit) => new()
            {
                id = id,
                projectId = ProjectId,
                name = name,
                kind = MemberKind.Class,
                DeclaredClassId = "root-class",
                valueId = valueId,
                Storage = storage,
                createdAt = "x",
                updatedAt = "x",
            };

        private static ObjectMemberValue ObjectValue(
            string id,
            string classId,
            params (string key, string valueId)[] entries)
        {
            var map = new Dictionary<string, string>();
            foreach ((string key, string valueId) in entries)
                map[key] = valueId;
            return new ObjectMemberValue
            {
                id = id,
                classId = classId,
                value = map,
                createdAt = "x",
                updatedAt = "x",
            };
        }

        private static StringMemberValue StringValue(string id, string value) => new()
        {
            id = id,
            value = value,
            createdAt = "x",
            updatedAt = "x",
        };

        private static StringMember StringField(string id, string name) => new()
        {
            id = id,
            projectId = ProjectId,
            name = name,
            kind = MemberKind.String,
            // Settleable without a call-site argument, so the base selection's
            // bare construction (§3.4) succeeds.
            Requirement = NeoMemberRequirementKind.Optional,
            defaultValue = new StringMemberValueBase { value = "unset" },
            Format = NeoStringFormatKind.Plain,
            Storage = NeoMemberStorage.Session,
            createdAt = "x",
            updatedAt = "x",
        };

        private static DelegateMember DelegateField(
            string id,
            string name,
            TypeInfo returnTypeInfo) => new()
            {
                id = id,
                projectId = ProjectId,
                name = name,
                kind = MemberKind.NSDelegate,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Immutable,
                returnTypeInfo = returnTypeInfo,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                createdAt = "x",
                updatedAt = "x",
            };

        private static ClassMember PartialField(string id, string name) => new()
        {
            id = id,
            projectId = ProjectId,
            name = name,
            kind = MemberKind.Class,
            DeclaredClassId = WidgetClassId,
            Payload = NeoMemberPayloadKind.Partial,
            Requirement = NeoMemberRequirementKind.Optional,
            Storage = NeoMemberStorage.Immutable,
            createdAt = "x",
            updatedAt = "x",
        };
    }
}
