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
    /// P106 getter subscriptions. The Save root holds a watcher and a box:
    /// <code>
    /// class Watcher { int Left; int Right;
    ///   int Value { get => this.Left; set { this.Left = value; } }
    ///   int Sum => this.Left + this.Right;
    ///   int Echo => root.Save.Other;
    ///   int Boom => this.Left + this.Explode(); }
    /// class LoudWatcher : Watcher { override int Value => this.Left + 100; }
    /// class Box&lt;T&gt; { T Item; T Current => this.Item; }
    /// class SaveRoot { Watcher Watcher; Box&lt;int&gt; Box; int Other;
    ///   void Listen() { this.Watcher.Value.OnChanged += this.Heard; this.Watcher.Left = this.Watcher.Left + 1; }
    ///   void Stop() { this.Watcher.Value.OnChanged -= this.Heard; }
    ///   void StopAll() { this.Watcher.Value.OnChanged.Clear(); } }
    /// </code>
    /// <c>Heard</c>, <c>Also</c>, and <c>Explode</c> are native.
    /// </summary>
    public partial class NeoGetterListenerTests
    {
        [Test]
        public void GetterHintsSurviveAHashCollisionAndRetirementOfTheFirstEntry()
        {
            var receiver = new NSGetterEvaluator.RowReference("watcher", NeoValueOwnership.Save);
            // The same id instance always selects the same starting slot.
            const string member = "member-echo";
            NeoClient.GetterMemoEntry Remember(NeoValueOwnership readOwnership)
            {
                var entry = new NeoClient.GetterMemoEntry
                {
                    key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "watcher", member, readOwnership),
                };
                receiver.RememberGetter(member, entry);
                return entry;
            }
            var save = Remember(NeoValueOwnership.Save);
            var session = Remember(NeoValueOwnership.Session);
            Assert.AreSame(save, receiver.MemoizedGetter(member, NeoValueOwnership.Save));
            Assert.AreSame(session, receiver.MemoizedGetter(member, NeoValueOwnership.Session));
            save.forgotten = true;
            Assert.IsNull(receiver.MemoizedGetter(member, NeoValueOwnership.Save));
            Assert.AreSame(session, receiver.MemoizedGetter(member, NeoValueOwnership.Session));
            Assert.AreSame(Remember(NeoValueOwnership.Save), receiver.MemoizedGetter(member, NeoValueOwnership.Save));
        }

        [Test]
        public void AFullGetterCacheOnlyEvictsForANewEntry()
        {
            const NeoValueOwnership save = NeoValueOwnership.Save;
            var receiver = new NSGetterEvaluator.RowReference("watcher", save);
            var entries = new NeoClient.GetterMemoEntry[9];
            for (int i = 0; i < entries.Length; i++)
            {
                var member = "member-" + i;
                entries[i] = new NeoClient.GetterMemoEntry
                {
                    key = new NeoClient.GetterMemoKey(save, "watcher", member, save),
                };
                if (i < 8)
                    receiver.RememberGetter(member, entries[i]);
            }
            int Hits() => Array.FindAll(entries, item =>
                ReferenceEquals(item, receiver.MemoizedGetter(item.key.memberId, save))).Length;
            for (int i = 0; i < 8; i++)
                receiver.RememberGetter(entries[i].key.memberId, entries[i]);
            Assert.AreEqual(8, Hits());
            receiver.RememberGetter(entries[8].key.memberId, entries[8]);
            Assert.AreSame(entries[8], receiver.MemoizedGetter(entries[8].key.memberId, save));
            Assert.AreEqual(8, Hits());
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AssetSelectionNeedsACurrentRecordButNotANodeMemo(bool shared)
        {
            using var fixture = Build();
            var client = fixture.client;
            fixture.WriteLeft(4);
            var ctx = shared
                ? client.CreateGetterContext(NeoValueOwnership.Save)
                : new NSGetterEvaluator.Context(client, null, null);
            var scope = new NeoScriptScope(new NeoScriptScopeLayout(new[] { Parameter("other") }, Array.Empty<Instruction>()));
            var field = KeyOf(new VariablePointer { type = PointerKind.Variable, variableId = "other" }, "Left");
            field.memberId = "member-left";
            scope["other"] = NSGetterEvaluator.EvaluatePointer(
                new ReferencePointer { type = PointerKind.Reference, valueId = "value-watcher" }, scope, ctx);
            Assert.AreEqual(4, NSGetterEvaluator.EvaluatePointer(field, scope, ctx));
            NSGetterEvaluator.UnwrapMemo.Forget(ctx, "value-watcher");
            Assert.IsTrue(NSGetterEvaluator.AssetSelection.TryReadInput(field, scope, ctx, out var before));
            Assert.AreEqual(4, before);

            var plan = new NeoWritePlan(client);
            plan.Set(NeoValueOwnership.Save, ObjectValue("value-watcher", "class-watcher",
                ("Left", "watcher-right"), ("Right", "watcher-left")));
            plan.Commit();

            // Publication patches the shared record in place. A private context
            // still holds the original field map and must take the ordinary read.
            Assert.AreEqual(shared, NSGetterEvaluator.AssetSelection.TryReadInput(field, scope, ctx, out var after));
            if (shared)
                Assert.AreEqual(0, after);
            Assert.AreEqual(0, NSGetterEvaluator.EvaluatePointer(field, scope, ctx));

            // Eviction leaves the local pointing at the same source row, but
            // the next unwrap creates a different record for that row.
            NSGetterEvaluator.ClearRowUnwrapCache(ctx);
            Assert.IsFalse(NSGetterEvaluator.AssetSelection.TryReadInput(field, scope, ctx, out _));
            Assert.AreEqual(0, NSGetterEvaluator.EvaluatePointer(field, scope, ctx));
        }

        [Test]
        public void GetterCannotReplayAClassFromAnotherContextAsADictionary()
        {
            using var fixture = Build();
            var client = fixture.client;
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "value-watcher", out MemberValue? row));
            var origin = new NSGetterEvaluator.Context(client, null, null);
            var reader = new NSGetterEvaluator.Context(client, null, null);
            var record = NSGetterEvaluator.UnwrapRow(row!, origin, NeoValueOwnership.Save)!;
            Assert.That(NSGetterEvaluator.FindRowReference(record, reader), Is.Null);
            Assert.That(NSGetterEvaluator.MemoizableCollection(record, reader, default), Is.Null);
            Assert.That(NSGetterEvaluator.MemoizableCollection(new[] { record }, reader, default), Is.Null);
            Assert.That(NSGetterEvaluator.MemoizableCollection(record, origin, default)!.row!.valueId, Is.EqualTo(row!.id));
        }

        [Test]
        public void WrapperIndexAndEscapedGraphsNeverCallAuthoredEquality()
        {
            using var fixture = Build();
            using var node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var first = new ThrowingEqualityView(fixture.client, node);
            using var second = new ThrowingEqualityView(fixture.client, node);
            fixture.client.RegisterGeneratedClassValue(first, new NeoNodeKey("first-view", "value-watcher", NeoValueOwnership.Save));
            fixture.client.RegisterGeneratedClassValue(second, new NeoNodeKey("second-view", "value-watcher", NeoValueOwnership.Save));

            var context = new NSGetterEvaluator.Context(fixture.client, null, null);
            context.allocationTracker.MarkEscaped(new object[] { first, second, first }, context,
                new Dictionary<string, NeoScriptAllocationTracker>());

            fixture.client.DisposeWrappersTouchingRows(new[] { "value-watcher" });
            Assert.That(first.Disposed, Is.True);
            Assert.That(second.Disposed, Is.True);
        }

        private sealed class ThrowingEqualityView : NeoGeneratedClassValue
        {
            internal ThrowingEqualityView(NeoClient client, NeoMemberClass node)
                : base(client, node, "class-watcher", false, node.ownership) { }

            internal bool Disposed
            {
                get; private set;
            }
            public override bool Equals(object? other) => throw new InvalidOperationException("Authored Equals must not run here.");
            public override int GetHashCode() => throw new InvalidOperationException("Authored GetHashCode must not run here.");

            public override void Dispose()
            {
                Disposed = true;
                base.Dispose();
            }
        }

        [Test]
        public void SharedGetterWatchTracksIndividualFieldsAndLastDisposal()
        {
            using var fixture = Build(data =>
            {
                data.values["watcher-left"].containerId = "value-watcher";
                data.values["watcher-right"].containerId = "value-watcher";
            });
            using var node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var view = new GetterWatchView(fixture.client, node);
            var calls = new List<string>();
            using var first = view.Watch("Sum", _ => calls.Add("first"));
            using var second = view.Watch("Sum", _ => calls.Add("second"));
            using var other = view.Watch("Value", _ => calls.Add("other"));
            var right = node.Get<NeoMemberIntWritable>("Right");
            right.Set(1);
            first.Dispose();
            right.Set(2);
            second.Dispose();
            right.Set(3);
            node.Get<NeoMemberIntWritable>("Left").Set(4);
            CollectionAssert.AreEqual(new[] { "first", "second", "second", "other" }, calls);
            other.Dispose();
            Assert.That(fixture.client.WatchesGetters("value-watcher"), Is.False);
            using var again = view.Watch("Sum", _ => calls.Add("again"));
            right.Set(4);
            Assert.That(calls[calls.Count - 1], Is.EqualTo("again"));
        }

        [Test]
        public void SharedGetterPreparationMovesWithTheWritableView()
        {
            using var fixture = Build(data =>
            {
                data.values["next-watcher"] = ObjectValue("next-watcher", "class-watcher",
                    ("Left", "next-left"), ("Right", "next-right"));
                data.values["next-left"] = Number("next-left", 0);
                data.values["next-right"] = Number("next-right", 0);
                data.values["next-left"].containerId = "next-watcher";
                data.values["next-right"].containerId = "next-watcher";
            });
            using var node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var view = new GetterWatchView(fixture.client, node);
            var sums = new List<int>();
            using var watch = view.Watch("Sum", sums.Add);
            view.RetargetWritableReference(node.member, "next-watcher", NeoValueOwnership.Save);
            Assert.IsFalse(fixture.client.WatchesGetters("value-watcher"));
            Assert.IsTrue(fixture.client.WatchesGetters("next-watcher"));
            view.WritableBackingNode.Get<NeoMemberIntWritable>("Right").Set(7);
            CollectionAssert.AreEqual(new[] { 7 }, sums);
            watch.Dispose();
            Assert.IsFalse(fixture.client.WatchesGetters("next-watcher"));
        }

        [Test]
        public void RepeatedInvalidationReclaimsDeadReadersAndPreservesOtherSubscriptions()
        {
            using var fixture = Build(data =>
            {
                data.values["watcher-left"].containerId = "value-watcher";
                data.values["watcher-right"].containerId = "value-watcher";
            });
            using var node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var view = new GetterWatchView(fixture.client, node);
            int leftCalls = 0, sumCalls = 0, sum = 0, echo = 0;
            using var leftWatch = view.Watch("Value", _ => leftCalls++);
            using var sumWatch = view.Watch("Sum", value => { sum = value; sumCalls++; });
            using var echoWatch = view.WatchEcho(value => echo = value);
            var right = node.Get<NeoMemberIntWritable>("Right");
            for (int i = 1; i <= 6000; i++)
                right.Set(i);
            Assert.That(leftCalls, Is.Zero);
            Assert.That(sumCalls, Is.EqualTo(6000));
            Assert.That(sum, Is.EqualTo(6000));
            fixture.Write("value-other", "member-other", 42);
            Assert.That(echo, Is.EqualTo(42), "Cleanup must preserve a live subscription in another bucket.");
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            int Count(string name) => (int)typeof(NeoClient).GetField(name, flags)!.GetValue(fixture.client)!;
            int indexed = 0;
            foreach (string name in new[] { "getterMemoEntriesByRow", "getterMemoEntriesByGridCell", "getterMemoEntriesByPlacement", "getterMemoEntriesByLayer", "getterMemoEntriesByGrid" })
            {
                var index = (System.Collections.IDictionary)typeof(NeoClient).GetField(name, flags)!.GetValue(fixture.client)!;
                foreach (System.Collections.ICollection bucket in index.Values)
                    indexed += bucket.Count;
            }
            Assert.That(Count("memoIndexEntries"), Is.EqualTo(indexed));
            Assert.That(Count("deadMemoIndexEntries"), Is.InRange(0, indexed));
            Assert.That(indexed, Is.LessThan(5000), "Dead reader storage must remain bounded across many cleanup cycles.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StoredLeafWritesInvalidateReadersWithoutInvalidatingSiblingGetters(bool commitPlan)
        {
            using var fixture = Build(data =>
            {
                data.values["watcher-left"].containerId = "value-watcher";
                data.values["watcher-right"].containerId = "value-watcher";
            });
            using var node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var view = new GetterWatchView(fixture.client, node);
            var left = new List<int>();
            var sum = new List<int>();
            using var leftWatch = view.Watch("Value", value => left.Add(value));
            using var sumWatch = view.Watch("Sum", value => sum.Add(value));
            void Write(string key, string memberId, int value)
            {
                var row = Number(key, value);
                row.containerId = "value-watcher";
                if (commitPlan)
                {
                    var plan = new NeoWritePlan(fixture.client);
                    plan.Set(NeoValueOwnership.Save, row);
                    plan.Commit();
                }
                else
                {
                    Assert.That(fixture.client.TryGetMember(memberId, out JsonMember? member), Is.True);
                    Assert.That(fixture.client.TryWriteLeaf(NeoValueOwnership.Save, row, member!, "value"), Is.True);
                }
            }
            Write("watcher-right", "member-right", 2);
            CollectionAssert.IsEmpty(left, "A getter that only reads Left must not hear a Right write.");
            CollectionAssert.AreEqual(new[] { 2 }, sum);
            Write("watcher-left", "member-left", 3);
            Write("watcher-right", "member-right", 4);
            CollectionAssert.AreEqual(new[] { 3 }, left);
            CollectionAssert.AreEqual(new[] { 2, 5, 7 }, sum, "Actual dependencies must remain subscribed after repeated writes.");
        }

        [Test]
        public void UncachedGetterDoesNotKeepAListenerOrArmARead()
        {
            using var fixture = Build(data => ((NSPropertyMember)data.members["member-value"]).memo = NeoEffectKind.None);
            fixture.Subscribe("member-value");
            Assert.IsFalse(fixture.client.WatchesGetters("value-watcher"));
            fixture.WriteLeft(1);
            Assert.IsEmpty(fixture.heard);
        }

        [Test]
        public void WatchingOneGetterDoesNotEvaluateAnUnwatchedInvalidatedGetter()
        {
            using var fixture = Build();
            using var node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var view = new GetterWatchView(fixture.client, node);
            var heard = new List<int>();
            using var subscription = view.Watch("Value", value => heard.Add(value));
            node.Get<NeoMemberNSProperty>("Boom").Compute("value-watcher");
            fixture.explode = true;
            Assert.DoesNotThrow(() => fixture.Write("watcher-left", "member-left", 2));
            CollectionAssert.AreEqual(new[] { 2 }, heard);
        }

        [Test]
        public void ComputedGetterSubscriptionSurvivesAdoption()
        {
            using var fixture = Build();
            var constructed = NeoGeneratedTypesSupport.CreateWritableClassValue(fixture.client, "class-watcher",
                new NeoGeneratedConstructorValue("Left", "member-left", 0),
                new NeoGeneratedConstructorValue("Right", "member-right", 0));
            using var view = new GetterWatchView(fixture.client, constructed);
            var heard = new List<int>();
            string originalId = view.valueId!;
            var subscription = view.Watch("Sum", value => heard.Add(value));
            Assert.That(fixture.client.WatchesGetters(originalId), Is.True);
            fixture.client.save.SetSerializedValue("Watcher", NeoValueWritePayload.FromValueReference(originalId, view));
            string adoptedId = view.valueId!;
            Assert.That(view.WritableBackingNode, Is.Not.SameAs(constructed));
            Assert.That(fixture.client.WatchesGetters(adoptedId), Is.True);
            heard.Clear();
            view.WritableBackingNode.Get<NeoMemberIntWritable>("Left").Set(3);
            CollectionAssert.AreEqual(new[] { 3 }, heard);
            subscription.Dispose();
            Assert.That(fixture.client.WatchesGetters(originalId), Is.False);
            Assert.That(fixture.client.WatchesGetters(adoptedId), Is.False);
            view.WritableBackingNode.Get<NeoMemberIntWritable>("Left").Set(4);
            CollectionAssert.AreEqual(new[] { 3 }, heard);
        }

        [Test]
        public void ThrowingGetterSubscriberDoesNotDisarmAnotherGetter()
        {
            using var fixture = Build();
            using var node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var view = new GetterWatchView(fixture.client, node);
            var heard = new List<int>();
            var failing = view.Watch("Value", _ => throw new InvalidOperationException("subscriber failed"));
            using var surviving = view.Watch("Sum", value => heard.Add(value));
            Assert.Throws<InvalidOperationException>(() => fixture.Write("watcher-left", "member-left", 2));
            failing.Dispose();
            heard.Clear();
            fixture.Write("watcher-left", "member-left", 3);
            Assert.That(heard, Is.Not.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CSharpWatchCreatedDuringScriptCommitArmsAfterTheBatch(bool disposeBeforeExit)
        {
            using Fixture fixture = Build();
            var client = fixture.client;
            using var node = new NeoMemberClassWritable(client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var view = new GetterWatchView(client, node);
            IDisposable? subscription = null;
            var heard = new List<int>();
            client.OnWritableValuesChanged += _ =>
            {
                if (subscription is not null)
                    return;
                Assert.IsFalse(client.CanMemoizeGetters, "Reproduce a spawn hook under a committing script batch.");
                subscription = view.WatchEcho(value => heard.Add(value));
            };
            client.EnterScriptWrites();
            try
            {
                var plan = new NeoWritePlan(client);
                plan.Set(NeoValueOwnership.Save, Number("watcher-left", 1));
                Assert.IsNotNull(client.ScriptWriteBatch("unrelated-collection"));
                plan.Commit();
                Assert.IsNotNull(subscription);
                if (disposeBeforeExit)
                    view.Dispose();
            }
            finally
            {
                client.ExitScriptWrites();
            }
            Assert.IsEmpty(heard, "Arming is not a change notification.");
            fixture.Write("value-other", "member-other", 3);
            fixture.Write("value-other", "member-other", 5);
            CollectionAssert.AreEqual(disposeBeforeExit ? Array.Empty<int>() : new[] { 3, 5 }, heard);
            subscription!.Dispose();
        }

        private sealed class GetterWatchView : NeoGeneratedClassValue
        {
            public GetterWatchView(NeoClient client, NeoMemberClass node) : base(client, node, "class-watcher", false, node.ownership) { }
            public IDisposable Watch(string key, Action<int> handler) => WatchField(new NeoField<int>(key),
                (value, _) => handler(value), () => Convert.ToInt32(ComputeProperty(key).value));
            public IDisposable WatchEcho(Action<int> handler) => WatchField(new NeoField<int>("Echo"),
                (value, _) => handler(value), () => Convert.ToInt32(ComputeProperty("Echo").value));
            public IDisposable WatchList(string key, Action<object?> handler) => WatchField(new NeoField<object?>(key),
                (value, _) => handler(value), () => ComputeProperty(key).value);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void IntegerThresholdOnlySkipsReadsThatStayOnTheSameSide(bool alsoReadValue)
        {
            var sum = new CallGetterPointer
            {
                type = PointerKind.CallGetter,
                memberId = "member-sum",
                receiver = CallReceiver.Instance(This()),
            };
            var shifted = Add(sum, Literal(1));
            ((ArithmeticOperation)shifted.operation).arithmetic.numeric = ArithmeticNumeric.Int;
            var test = new ConditionalPointer
            {
                type = PointerKind.Conditional,
                condition = new OperationPointer
                {
                    type = PointerKind.Operation,
                    operation = new BooleanOperation
                    {
                        type = OperationKind.Boolean,
                        expression = new BooleanExpression
                        {
                            condition = new Condition { type = OperatorKind.LessThan, operand1 = shifted, operand2 = Literal(4) },
                        },
                    },
                },
                whenTrue = alsoReadValue ? sum : Literal(10),
                whenFalse = Literal(20),
            };
            using Fixture fixture = Build(data => data.members["member-echo"] = Getter("member-echo", "Echo", test));
            fixture.Subscribe("member-echo");
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-echo", NeoValueOwnership.Save);
            long first = fixture.client.FindMemoizedGetter(key)!.evaluationId;
            fixture.WriteLeft(2);
            Assert.AreEqual(alsoReadValue ? 1 : 0, fixture.heard.Count);
            Assert.AreEqual(!alsoReadValue, first == fixture.client.FindMemoizedGetter(key)!.evaluationId);
            fixture.WriteLeft(3);
            Assert.AreEqual(20, fixture.heard[fixture.heard.Count - 1].value);
            fixture.WriteLeft(int.MaxValue);
            Assert.AreEqual(alsoReadValue ? int.MaxValue : 10, fixture.heard[fixture.heard.Count - 1].value);
        }

        [Test]
        public void ChangedEffectReadsBalanceEqualIdsFromDifferentSources()
        {
            using Fixture fixture = Build();
            var client = fixture.client;
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "probe",
                NeoValueOwnership.Save, NeoClient.DependentKind.Effect);
            NeoClient.GetterMemoEntry Capture(params string[] ids)
            {
                var prior = client.BeginGetterReadCapture(edges: false);
                foreach (var id in ids)
                    client.NoteRowRead(id);
                return client.MemoizeGetter(key, null, null, client.EndGetterReadCapture(prior))!;
            }

            string second = new string("same".ToCharArray());
            var entry = Capture("a", "same", second, "b");
            Assert.AreEqual(4, entry.rowMemberships);
            Assert.AreSame(entry, Capture("c", second, "d"));
            Assert.AreEqual(3, entry.rowMemberships);
            Assert.AreSame(entry, Capture("e", second, "same", "f"));
            Assert.AreEqual(4, entry.rowMemberships);
        }

        [Test]
        public void ReadBetweenCaptureAndMemoizationKeepsIndependentReplayAndDirectReads()
        {
            using Fixture fixture = Build();
            NeoClient client = fixture.client;
            var input = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-value", NeoValueOwnership.Save);
            var outer = client.BeginGetterReadCapture();
            var inner = client.BeginGetterReadCapture();
            client.NoteRowRead("a");
            var captured = client.EndGetterReadCapture(inner);
            client.NoteRowRead("b");
            client.MemoizeGetter(input, 1, null, captured);
            var frame = client.EndGetterReadCapture(outer);
            Assert.IsNotNull(frame.deps);
            Assert.AreEqual(1, frame.deps!.Count);
            Assert.IsNull(frame.deps[0].entry.replayReads);
            Assert.AreEqual(1, frame.reads!.Count);
            Assert.IsTrue(frame.reads.Contains("b"));
            client.RecycleGetterCapture(frame);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReplacedInputPreservesTheReadsOfItsInFlightConsumer(bool isolated)
        {
            using Fixture fixture = Build();
            var client = fixture.client;
            var input = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-value", NeoValueOwnership.Save);
            var reader = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-echo", NeoValueOwnership.Save);
            var probe = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-sum", NeoValueOwnership.Save);
            var parent = client.BeginGetterReadCapture();
            var first = client.BeginGetterReadCapture();
            client.NoteRowRead("a");
            client.MemoizeGetter(input, 1, null, client.EndGetterReadCapture(first));
            client.MemoizeGetter(probe, 1, null, client.EndGetterReadCapture(parent));

            var prior = client.BeginGetterReadCapture();
            client.ReplayGetterReads(client.FindMemoizedGetter(input)!);
            client.InvalidateGetterMemoForRow("a");
            if (isolated)
            {
                // Verifying the probe suspends the outer capture and runs
                // Value against its real source (Left is zero).
                Assert.IsNull(client.FindMemoizedGetter(probe));
                Assert.IsNotNull(client.FindMemoizedGetter(input));
            }
            else
            {
                var second = client.BeginGetterReadCapture();
                client.NoteRowRead("b");
                client.MemoizeGetter(input, 2, null, client.EndGetterReadCapture(second));
            }
            client.MemoizeGetter(reader, 3, null, client.EndGetterReadCapture(prior));
            Assert.IsNotNull(client.FindMemoizedGetter(reader));
            client.InvalidateGetterMemoForRow("a");
            Assert.IsNull(client.FindMemoizedGetter(reader));
        }

        [Test]
        public void EqualResultsRefreshTransitiveReadsWhenTheSourceMoves()
        {
            using Fixture fixture = Build();
            NeoClient client = fixture.client;
            NeoClient.GetterMemoKey Key(string member) =>
                new(NeoValueOwnership.Save, "value-watcher", member, NeoValueOwnership.Save);
            var input = Key("member-value");
            var middle = Key("member-sum");
            var reader = Key("member-echo");

            void StoreInput(string row, int value)
            {
                var frame = client.BeginGetterReadCapture();
                client.NoteRowRead(row);
                client.MemoizeGetter(input, value, null, client.EndGetterReadCapture(frame));
            }

            var outer = client.BeginGetterReadCapture();
            var inner = client.BeginGetterReadCapture();
            StoreInput("a", 1);
            client.MemoizeGetter(middle, 2, null, client.EndGetterReadCapture(inner));
            client.MemoizeGetter(reader, 3, null, client.EndGetterReadCapture(outer));
            foreach (var key in new[] { reader, middle })
            {
                var entry = client.FindMemoizedGetter(key)!;
                Assert.AreEqual(1, entry.deps!.Count);
                Assert.IsNull(entry.replayReads);
                Assert.IsFalse(entry.reads?.Contains("a") == true);
            }

            client.InvalidateGetterMemoForRow("a");
            StoreInput("b", 1);
            var current = client.FindMemoizedGetter(reader);
            Assert.AreEqual(3, current?.ReadScalar());
            var frame = client.BeginGetterReadCapture(edges: false, readsOnly: true);
            client.ReplayGetterReads(current!);
            var capture = client.EndGetterReadCapture(frame);
            Assert.IsTrue(capture.reads!.Contains("b"));
            Assert.IsFalse(capture.reads.Contains("a"));
            client.RecycleGetterCapture(capture);

            client.InvalidateGetterMemoForRow("b");
            StoreInput("b", 1);
            Assert.AreEqual(3, client.FindMemoizedGetter(reader)?.ReadScalar());
            client.InvalidateGetterMemoForRow("b");
            StoreInput("b", 2);
            Assert.IsNull(client.FindMemoizedGetter(reader));
        }

        [Test]
        public void ConstructedResultSurvivesAnEqualInputButNeverAReplacement()
        {
            using Fixture fixture = Build();
            NeoClient client = fixture.client;
            NeoClient.GetterMemoKey Key(string member) =>
                new(NeoValueOwnership.Save, "value-watcher", member, NeoValueOwnership.Save);
            var input = Key("member-value");
            var constructed = Key("member-sum");
            var reader = Key("member-echo");

            void StoreInput(int value)
            {
                var frame = client.BeginGetterReadCapture();
                client.NoteRowRead("input");
                client.MemoizeGetter(input, value, null, client.EndGetterReadCapture(frame));
            }

            // A scalar getter feeds a constructed result, then another getter reads it.
            var outer = client.BeginGetterReadCapture();
            var inner = client.BeginGetterReadCapture();
            StoreInput(1);
            var result = new object();
            client.MemoizeGetter(constructed, result, null, client.EndGetterReadCapture(inner));
            client.MemoizeGetter(reader, 10, null, client.EndGetterReadCapture(outer));

            client.InvalidateGetterMemoForRow("input");
            StoreInput(1);
            Assert.AreEqual(10, client.FindMemoizedGetter(reader)?.ReadScalar());
            Assert.AreSame(result, client.FindMemoizedGetter(constructed)?.ReadScalar());

            // Reuse the memo slot with the same dependencies before the reader checks it.
            client.ForgetMemoizedGetter(constructed);
            inner = client.BeginGetterReadCapture();
            client.ReplayGetterReads(client.FindMemoizedGetter(input)!);
            client.MemoizeGetter(constructed, new object(), null, client.EndGetterReadCapture(inner));
            Assert.IsNull(client.FindMemoizedGetter(reader));
            client.InvalidateGetterMemoForRow("input");
            StoreInput(2);
            Assert.IsNull(client.FindMemoizedGetter(constructed));
        }

        private static Fixture ScoresFixture(CollectionTypeInfo listType, Action<ProjectData>? configure = null) =>
            Build(data =>
            {
                data.members["member-score"] = IntMember("member-score", "Score");
                data.members["member-scores"] = new ListMember
                {
                    id = "member-scores",
                    projectId = ProjectId,
                    name = "Scores",
                    kind = MemberKind.List,
                    entryMemberId = "member-score",
                    Requirement = NeoMemberRequirementKind.Required,
                };
                data.members["member-all-scores"] = Getter("member-all-scores", "AllScores", KeyOf(This(), "Scores"), returnType: listType);
                data.classes["class-watcher"].schema["Scores"] = "member-scores";
                data.classes["class-watcher"].schema["AllScores"] = "member-all-scores";
                ((ObjectMemberValue)data.values["value-watcher"]).value!["Scores"] = "value-scores";
                data.values["value-scores"] = new ArrayMemberValue { id = "value-scores", value = new[] { "score-0", "score-1" }, containerId = "value-watcher" };
                data.values["score-0"] = new NumberMemberValue { id = "score-0", value = 1, containerId = "value-scores" };
                data.values["score-1"] = new NumberMemberValue { id = "score-1", value = 2, containerId = "value-scores" };
                ((FunctionMember)data.members["member-heard"]).argumentTypes[0] = new FunctionArgumentTypeInfo
                {
                    name = "next",
                    type = MemberKind.List,
                    required = true,
                    entryTypeInfo = IntType(),
                };
                configure?.Invoke(data);
            });

        [Test]
        public void OuterGetterWatchingAListResultTracksItsSelectedEntry()
        {
            var listType = new CollectionTypeInfo { type = MemberKind.List, entryTypeInfo = IntType(), required = true };
            using var fixture = ScoresFixture(listType, data =>
            {
                var list = new CallGetterPointer
                {
                    type = PointerKind.CallGetter,
                    memberId = "member-all-scores",
                    receiver = CallReceiver.Instance(This()),
                };
                var read = KeyOf(list, "unused");
                read.keyOf.key = Literal(0);
                data.members["first-score"] = Getter("first-score", "FirstScore", read);
                data.classes["class-watcher"].schema["FirstScore"] = "first-score";
            });
            using var node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var view = new GetterWatchView(fixture.client, node);
            var heard = new List<int>();
            using var watch = view.Watch("FirstScore", heard.Add);
            Assert.IsTrue(fixture.client.TryGetMember("member-score", out JsonMember? score));
            Assert.IsTrue(fixture.client.TryWriteLeaf(NeoValueOwnership.Save,
                new NumberMemberValue { id = "score-0", value = 5, containerId = "value-scores" }, score!, "value"));
            CollectionAssert.AreEqual(new[] { 5 }, heard);
        }

        [Test]
        public void StoredFieldCaptureSeesTheCandidateWithoutReplacingTheCommittedGetter()
        {
            using var fixture = Build();
            var client = fixture.client;
            using var watcher = new NeoMemberClassWritable(client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            var getter = watcher.Get<NeoMemberNSProperty>("Sum");
            int Sum() => Convert.ToInt32(getter.Compute("value-watcher").value);
            Assert.AreEqual(0, Sum());
            var plan = new NeoWritePlan(client);
            plan.Set(NeoValueOwnership.Save, Number("watcher-left", 42));
            using (client.ReadCandidate(plan))
            {
                var outer = client.BeginGetterReadCapture();
                int result = Sum();
                var capture = client.EndGetterReadCapture(outer);
                try
                {
                    Assert.AreEqual(42, result);
                    Assert.IsTrue(capture.reads?.Contains("watcher-left"));
                }
                finally
                {
                    client.RecycleGetterCapture(capture);
                }
            }
            Assert.AreEqual(0, Sum());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ClearingAnEmptyListPreservesItsGetterAndSeesPendingAdds(bool emptyDefault)
        {
            var listType = new CollectionTypeInfo { type = MemberKind.List, entryTypeInfo = IntType(), required = true };
            CollectionCallInstruction Change(string mutation, params Pointer[] args) => new()
            {
                type = InstructionKind.CollectionCall,
                target = new WriteTarget
                {
                    pointer = KeyOf(KeyOf(This(), "Watcher"), "Scores"),
                    typeInfo = listType,
                    writability = WritabilityKind.Save,
                },
                mutation = mutation,
                args = args,
            };
            using Fixture fixture = ScoresFixture(listType, data =>
            {
                if (emptyDefault)
                    ((ArrayMemberValue)data.values["value-scores"]).value = Array.Empty<string>();
                data.members["clear"] = ScriptFunction("clear", "ClearScores", Change(CollectionMutationKind.Clear));
                data.members["add-clear"] = ScriptFunction("add-clear", "AddThenClear",
                    Change(CollectionMutationKind.Add, Literal(3)), Change(CollectionMutationKind.Clear));
                data.classes["class-save-root"].schema["ClearScores"] = "clear";
                data.classes["class-save-root"].schema["AddThenClear"] = "add-clear";
            });
            NeoClient client = fixture.client;
            using var watcher = new NeoMemberClassWritable(client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            var getter = watcher.Get<NeoMemberNSProperty>("AllScores");
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-all-scores", NeoValueOwnership.Save);
            Assert.IsFalse(client.TryGetWritableValue(NeoValueOwnership.Save, "value-scores", out _));
            fixture.Run("clear");
            Assert.IsTrue(client.TryGetWritableValue(NeoValueOwnership.Save, "value-scores", out ArrayMemberValue? pinned));
            Assert.IsEmpty(pinned!.value!);
            getter.Compute("value-watcher");
            var memo = client.FindMemoizedGetter(key);
            Assert.IsNotNull(memo);
            var revision = client.WriteRevision;
            fixture.Run("clear");
            Assert.AreEqual(revision, client.WriteRevision);
            Assert.AreSame(memo, client.FindMemoizedGetter(key));
            fixture.Run("add-clear");
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, "value-scores", out ArrayMemberValue? scores));
            Assert.IsEmpty(scores!.value!);
        }

        // Getter cutoff: a getter that returns the same stored list row is
        // "equal" by row id, but its entries moved. A listener that re-reads
        // the list must still observe the new entries.
        [TestCase("script")]
        [TestCase("view")]
        public void ListGetterListenerObservesEntryWritesToTheSameListRow(string path)
        {
            var listType = new CollectionTypeInfo { type = MemberKind.List, entryTypeInfo = IntType(), required = true };
            using Fixture fixture = ScoresFixture(listType);
            var heard = new List<string>();
            IDisposable? watch = null;
            NeoMemberClassWritable? node = null;
            GetterWatchView? view = null;
            if (path == "script")
            {
                fixture.client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    ["member-heard"] = (_, _, args, _) =>
                    {
                        heard.Add(Entries(args[0]));
                        return null;
                    },
                });
                fixture.Subscribe("member-all-scores", observedType: listType);
            }
            else
            {
                node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
                view = new GetterWatchView(fixture.client, node);
                watch = view.WatchList("AllScores", value => heard.Add(Entries(value)));
            }
            void WriteScore(string valueId, int value)
            {
                Assert.IsTrue(fixture.client.TryGetMember("member-score", out JsonMember? member));
                Assert.IsTrue(fixture.client.TryWriteLeaf(NeoValueOwnership.Save,
                    new NumberMemberValue { id = valueId, value = value, containerId = "value-scores" }, member!, "value"));
            }
            var scores = new NeoMemberListWritable(fixture.client, "member-scores", "value-scores", NeoValueOwnership.Save);
            try
            {
                if (path == "script")
                {
                    // A script subscription's read does not track the entries
                    // themselves, so drive it with membership changes: the
                    // list row keeps its id each time.
                    scores.AddSerialized(NeoValueWritePayload.FromInt(9));
                    CollectionAssert.AreEqual(new[] { "1,2,9" }, heard, "The first add.");
                    WriteScore("score-0", 5);
                    scores.AddSerialized(NeoValueWritePayload.FromInt(11));
                    CollectionAssert.AreEqual(new[] { "1,2,9", "5,2,9,11" }, heard, "The second add.");
                }
                else
                {
                    WriteScore("score-0", 5);
                    CollectionAssert.AreEqual(new[] { "5,2" }, heard, "The first entry write.");
                    WriteScore("score-1", 7);
                    CollectionAssert.AreEqual(new[] { "5,2", "5,7" }, heard, "The second entry write.");
                    scores.AddSerialized(NeoValueWritePayload.FromInt(9));
                    CollectionAssert.AreEqual(new[] { "5,2", "5,7", "5,7,9" }, heard, "The add.");
                }
            }
            finally
            {
                scores.Dispose();
                watch?.Dispose();
                view?.Dispose();
                node?.Dispose();
            }
        }

        // A view drops a getter change that re-reads equal only when every
        // listener on the node re-reads that getter. One that hears every
        // change keeps it heard.
        [TestCase(false)]
        [TestCase(true)]
        public void AnAnyChangeWatcherKeepsEqualGetterChangesHeard(bool anyChange)
        {
            using Fixture fixture = Build();
            using var node = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var view = new GetterWatchView(fixture.client, node);
            var heard = new List<int>();
            using IDisposable sum = view.Watch("Sum", heard.Add);
            using IDisposable? any = anyChange ? view.WatchAnyChange((_, _, _) => { }) : null;

            fixture.client.RunTransaction(() =>
            {
                fixture.WriteLeft(1);
                fixture.Write("watcher-right", "member-right", -1);
            });

            CollectionAssert.AreEqual(anyChange ? new[] { 0 } : Array.Empty<int>(), heard, "Sum stayed 0.");
        }

        // The handler re-reads the list it was given.
        private static string Entries(object? value)
        {
            if (value is not System.Collections.IEnumerable entries || value is string)
                throw new AssertionException($"Expected a list, got {value?.GetType().FullName ?? "null"}.");
            var text = new List<string>();
            foreach (object? entry in entries)
                text.Add(Convert.ToInt32(entry).ToString(System.Globalization.CultureInfo.InvariantCulture));
            return string.Join(",", text);
        }

        private const string ProjectId = "project-getter-listeners";
        private const string BoxParam = "box-t";

        [TestCase(false)]
        [TestCase(true)]
        public void HandlerWritesNotifyBeforeTheNextHandlerWithACSharpGetterWatcher(bool csharpGetterWatch)
        {
            using Fixture fixture = Build();
            using var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            Assert.AreEqual(0, Convert.ToInt32(watcher.Get<NeoMemberNSProperty>("Echo").Compute("value-watcher").value));
            using IDisposable? watch = csharpGetterWatch ? fixture.client.WatchGetters("value-watcher", watcher) : null;
            int storedHeard = 0;
            watcher.OnChanged += changed =>
            {
                if (changed is not NeoMemberNSProperty)
                    storedHeard++;
            };
            fixture.Subscribe("member-echo");
            fixture.Subscribe("member-echo", "member-also");
            int storedHeardWhenAlsoRan = -1;
            fixture.onHeard = handler =>
            {
                if (handler == "member-heard")
                    fixture.Write("watcher-right", "member-right", 7);
                else
                    storedHeardWhenAlsoRan = storedHeard;
            };
            fixture.Write("value-other", "member-other", 3);
            Assert.AreEqual(1, storedHeard);
            Assert.AreEqual(1, storedHeardWhenAlsoRan, "Heard's own write must finish its notification batch before Also runs.");
        }

        private sealed class Fixture : IDisposable
        {
            internal NeoClient client = null!;
            internal readonly List<(string handler, int value)> heard = new();
            internal Action<string>? onHeard;
            internal bool explode;
            internal Action? onExplode;

            internal void Subscribe(string getterId, string handler = "member-heard", bool add = true,
                string ownerId = "value-watcher", TypeInfo? observedType = null) =>
                client.EditMemberChangeListener(ownerId, NeoValueOwnership.Save, getterId, observedType ?? IntType(),
                    new NeoDelegateValue { memberId = handler, valueId = "value-save" }, add);

            internal void Write(string valueId, string memberId, int value)
            {
                Assert.IsTrue(client.TryGetMember(memberId, out JsonMember? member));
                Assert.IsTrue(client.TryWriteLeaf(NeoValueOwnership.Save, Number(valueId, value), member!, "value"));
            }

            internal void WriteLeft(int value) => Write("watcher-left", "member-left", value);

            internal void Run(string functionId) =>
                new NeoMemberNSFunction(client, functionId, null, NeoValueOwnership.Save).Invoke("value-save", Array.Empty<object?>());

            public void Dispose() => client.Dispose();
        }

        [Test]
        public void VectorPropertyCompoundCapturesReceiverAndAppliesOperatorOnce()
        {
            var vectorType = new PrimitiveTypeInfo { type = MemberKind.Vector2Int, required = true };
            VariablePointer Local(string name) => new()
            {
                type = PointerKind.Variable,
                variableId = name
            };
            using Fixture fixture = Build(data =>
            {
                data.members["member-point"] = new Vector2IntMember
                {
                    id = "member-point",
                    projectId = ProjectId,
                    name = "Point",
                    kind = MemberKind.Vector2Int,
                    Requirement = NeoMemberRequirementKind.Required,
                };
                data.classes["class-watcher"].schema["Point"] = "member-point";
                data.classes["class-watcher"].schema["Vector"] = "member-vector";
                ((ObjectMemberValue)data.values["value-watcher"]).value!["Point"] = "watcher-point";
                data.values["watcher-point"] = new Vector2MemberValue { id = "watcher-point", value = new NeoVector2Value { x = 3, y = 4 } };
                var setter = Assign(KeyOf(This(), "Point"), Local("__value__"));
                setter.target.typeInfo = vectorType;
                data.members["member-vector"] = Getter("member-vector", "Vector", KeyOf(This(), "Point"), setter, returnType: vectorType);
            });
            var receiver = new ObjectInitializerPointer
            {
                type = PointerKind.ObjectInitializer,
                receiver = new Variable
                {
                    id = "receiver",
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Unknown, required = true },
                    pointer = new ReferencePointer { type = PointerKind.Reference, valueId = "value-watcher" }
                },
                assignments = new[] { Assign(KeyOf(Local("receiver"), "Left"), Add(KeyOf(Local("receiver"), "Left"), Literal(1))) },
            };
            var target = new CallGetterPointer { type = PointerKind.CallGetter, memberId = "member-vector", receiver = CallReceiver.Instance(Local("$assignment_0")) };
            var body = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                instructions = new Instruction[]
                {
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign, operatorValue = "*=",
                        bindings = new[] { new Variable { id = "$assignment_0", typeInfo = new PrimitiveTypeInfo { type = MemberKind.Unknown, required = true }, pointer = receiver } },
                        target = new WriteTarget { pointer = target, typeInfo = vectorType, writability = WritabilityKind.Setter },
                        pointer = new FunctionPointer { type = PointerKind.Function, function = new VectorOpFunction { type = FunctionKind.VectorOp,
                            info = new FunctionVectorOpInfo { kind = "Vector2Int", op = "multiply", argPointers = new Pointer[] { target, Literal(2) } } } },
                    },
                },
            };
            NeoScriptExecutor.Execute(fixture.client, body, new Dictionary<string, object?>(), new NSGetterEvaluator.Context(fixture.client, null, null));
            var point = new NeoMemberVector2Int(fixture.client, "member-point", "watcher-point", NeoValueOwnership.Save);
            Assert.AreEqual(6d, point.value!.value!.x);
            Assert.AreEqual(8d, point.value.value.y);
            Assert.IsTrue(fixture.client.TryGetValue(NeoValueOwnership.Save, "watcher-left", out NumberMemberValue? calls));
            Assert.AreEqual(1d, calls!.value);
        }

        [Test]
        public void VectorDerivedGetterInvalidatesForComponentAndWholeValueWrites()
        {
            using Fixture fixture = Build(data =>
            {
                data.members["member-point"] = new Vector2IntMember
                {
                    id = "member-point",
                    projectId = ProjectId,
                    name = "Point",
                    kind = MemberKind.Vector2Int,
                    Requirement = NeoMemberRequirementKind.Required,
                };
                data.classes["class-watcher"].schema["Point"] = "member-point";
                ((ObjectMemberValue)data.values["value-watcher"]).value!["Point"] = "watcher-point";
                data.values["watcher-point"] = new Vector2MemberValue { id = "watcher-point", value = new NeoVector2Value { x = 3, y = 4 } };
                data.members["member-value"] = Getter("member-value", "Value", new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new VectorOpFunction
                    {
                        type = FunctionKind.VectorOp,
                        info = new FunctionVectorOpInfo { kind = "Vector2Int", op = "sqrMagnitude", argPointers = new Pointer[] { KeyOf(This(), "Point") } },
                    },
                });
            });
            fixture.Subscribe("member-value");
            var point = new NeoMemberVector2IntWritable(fixture.client, "member-point", "watcher-point", NeoValueOwnership.Save);
            new NeoVector2Int(point).x = 6;
            point.Set(new UnityEngine.Vector2Int(1, 2));
            CollectionAssert.AreEqual(new[] { ("member-heard", 52), ("member-heard", 5) }, fixture.heard);
        }

        [Test]
        public void BitwiseGetterTracksStoredOperandsAndCallsOnChange()
        {
            Pointer Bitwise(Pointer value) => new FunctionPointer
            {
                type = PointerKind.Function,
                function = new BitwiseOpFunction
                {
                    type = FunctionKind.BitwiseOp,
                    info = new FunctionBitwiseOpInfo { op = "or", argPointers = new[] { value, Literal(2) } },
                },
            };
            using Fixture fixture = Build(data =>
            {
                data.members["member-value"] = Getter("member-value", "Value", Bitwise(KeyOf(This(), "Left")));
            });
            fixture.Subscribe("member-value");
            fixture.WriteLeft(8);
            var target = KeyOf(new ReferencePointer { type = PointerKind.Reference, valueId = "value-watcher" }, "Left");
            NeoScriptExecutor.Execute(fixture.client, new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                instructions = new Instruction[] { Assign(target, Bitwise(target)) },
            }, new Dictionary<string, object?>(), new NSGetterEvaluator.Context(fixture.client, null, null));
            // The compound write leaves the result at 10, so it calls nothing.
            CollectionAssert.AreEqual(new[] { ("member-heard", 10) }, fixture.heard);
            fixture.WriteLeft(16);
            CollectionAssert.AreEqual(new[] { ("member-heard", 10), ("member-heard", 18) }, fixture.heard);
        }

        [Test]
        public void SubscribingArmsAndAReadWriteCallsOnceWithTheNewResult()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-value");
            Assert.That(fixture.heard, Is.Empty);

            fixture.WriteLeft(5);

            CollectionAssert.AreEqual(new[] { ("member-heard", 5) }, fixture.heard);
        }

        [Test]
        public void ASetterWriteCallsIt()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-value");
            Assert.IsTrue(fixture.client.TryGetMember("member-value", out JsonMember? value));

            NSSetterResult result = new NeoMemberNSProperty(fixture.client, (NSPropertyMember)value!, null, NeoValueOwnership.Save)
                .Set("value-watcher", 8);

            Assert.IsTrue(result.ok, result.error);
            CollectionAssert.AreEqual(new[] { ("member-heard", 8) }, fixture.heard);
        }

        [Test]
        public void EqualResultsAndUnreadWritesCallNothing()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-sum");
            fixture.Subscribe("member-value", "member-also");

            fixture.Write("value-other", "member-other", 4);
            fixture.client.RunTransaction(() =>
            {
                fixture.WriteLeft(1);
                fixture.Write("watcher-right", "member-right", -1);
            });
            fixture.Write("watcher-right", "member-right", -2);

            CollectionAssert.AreEquivalent(new[]
            {
                ("member-also", 1),
                ("member-heard", -1),
            }, fixture.heard, "Sum stayed 0 and called nothing; Value never read Right or Other.");
        }

        [Test]
        public void HeldWritesCallOnceAfterTheOutermostRelease()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-value");

            fixture.client.EnterScriptWrites();
            fixture.WriteLeft(1);
            fixture.client.EnterScriptWrites();
            fixture.WriteLeft(2);
            fixture.client.ExitScriptWrites();
            Assert.That(fixture.heard, Is.Empty);
            fixture.client.ExitScriptWrites();
            fixture.client.RunTransaction(() =>
            {
                fixture.WriteLeft(3);
                fixture.WriteLeft(4);
            });

            CollectionAssert.AreEqual(new[] { ("member-heard", 2), ("member-heard", 4) }, fixture.heard);
        }

        [Test]
        public void SubscriptionCreatedByAnEffectObservesTheNextEffect()
        {
            using Fixture fixture = Build(data =>
            {
                var arm = ScriptFunction("member-arm", "Arm", new FunctionCallInstruction
                {
                    type = InstructionKind.FunctionCall,
                    call = new CallFunctionPointer
                    {
                        type = PointerKind.CallFunction,
                        memberId = "member-explode",
                        receiver = CallReceiver.Instance(This()),
                        args = Array.Empty<Pointer>(),
                        callSiteId = "arm",
                    },
                });
                arm.Effect = NeoEffectKind.Auto;
                var consume = ScriptFunction("member-consume", "Consume",
                    Assign(KeyOf(This(), "Left"), KeyOf(This(), "Right")));
                consume.Effect = NeoEffectKind.Auto;
                data.members[arm.id] = arm;
                data.members[consume.id] = consume;
                data.classes["class-watcher"].schema["Arm"] = arm.id;
                data.classes["class-watcher"].schema["Consume"] = consume.id;
            });
            fixture.client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["member-heard"] = (_, _, args, _) =>
                {
                    fixture.heard.Add(("member-heard", Convert.ToInt32(args[0])));
                    return null;
                },
                ["member-explode"] = (_, _, _, _) =>
                {
                    fixture.Subscribe("member-value");
                    fixture.WriteLeft(5);
                    fixture.Write("watcher-right", "member-right", 2);
                    return 0;
                },
            });
            fixture.client.StartScriptRuntime();
            CollectionAssert.AreEqual(new[] { ("member-heard", 2) }, fixture.heard);
        }

        [Test]
        public void FailedArmingLeavesOtherSubscriptionsAndEffectsRecoverable()
        {
            using Fixture fixture = Build(data =>
            {
                var consume = ScriptFunction("member-consume", "Consume",
                    Assign(KeyOf(This(), "Left"), KeyOf(This(), "Right")));
                consume.Effect = NeoEffectKind.Auto;
                data.members[consume.id] = consume;
                data.classes["class-watcher"].schema["Consume"] = consume.id;
            });
            fixture.explode = true;
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("InvalidOperationException: Boom."));
            Assert.Throws<NeoScriptException>(() => fixture.client.RunTransaction(() =>
            {
                fixture.Subscribe("member-boom");
                fixture.Subscribe("member-value", "member-also");
                fixture.Write("watcher-right", "member-right", 3);
                fixture.client.StartScriptRuntime();
            }));
            fixture.explode = false;
            fixture.client.RunTransaction(() => fixture.Write("watcher-right", "member-right", 4));
            Assert.That(fixture.heard, Does.Contain(("member-also", 4)));
            Assert.That(fixture.heard, Does.Contain(("member-heard", 4)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AdoptedSubscriptionClearsConsumedValueAndKeepsNullAfterReload(bool delayed)
        {
            using Fixture fixture = Build(data =>
            {
                ((ClassMember)data.members["member-watcher"]).Requirement = NeoMemberRequirementKind.Optional;
                data.members["member-slots"] = new ListMember
                {
                    id = "member-slots",
                    projectId = ProjectId,
                    name = "Slots",
                    kind = MemberKind.List,
                    entryMemberId = "member-watcher",
                    Requirement = NeoMemberRequirementKind.Required,
                };
                data.classes["class-save-root"].schema["Slots"] = "member-slots";
                ((ObjectMemberValue)data.values["value-save"]).value!["Slots"] = "value-slots";
                data.values["value-slots"] = new ArrayMemberValue { id = "value-slots", value = new[] { "value-empty" }, containerId = "value-save" };
                data.values["value-empty"] = new NullMemberValue { id = "value-empty", containerId = "value-slots" };
                var consume = ScriptFunction("member-consume", "Consume",
                    Assign(KeyOf(This(), "Left"), KeyOf(This(), "Right")));
                consume.Effect = NeoEffectKind.Auto;
                data.members[consume.id] = consume;
                data.classes["class-watcher"].schema["Consume"] = consume.id;
            });
            fixture.client.save.SetSerializedValue("Watcher", null);
            if (!delayed)
                fixture.client.StartScriptRuntime();
            var constructed = NeoGeneratedTypesSupport.CreateWritableClassValue(fixture.client, "class-watcher",
                new NeoGeneratedConstructorValue("Left", "member-left", 5),
                new NeoGeneratedConstructorValue("Right", "member-right", 0));
            using var view = new GetterWatchView(fixture.client, constructed);
            var slots = fixture.client.save.Get<NeoMemberListWritable>("Slots");
            fixture.onHeard = _ => slots.SetSerialized(0, null);
            fixture.client.RunTransaction(() =>
            {
                fixture.client.EditMemberChangeListener(view.valueId!, NeoValueOwnership.Session, "member-value", IntType(),
                    new NeoDelegateValue { memberId = "member-heard", valueId = "value-save" }, true);
                slots.SetSerialized(0, NeoValueWritePayload.FromValueReference(view.valueId!, view));
            });
            if (delayed)
                fixture.client.StartScriptRuntime();
            CollectionAssert.AreEqual(new[] { ("member-heard", 0) }, fixture.heard);
            void AssertEmpty(NeoClient client)
            {
                Assert.That(client.TryGetValue(NeoValueOwnership.Save, "value-save", out ObjectMemberValue? root), Is.True);
                Assert.That(client.TryGetValue(NeoValueOwnership.Save, root!.value!["Slots"], out ArrayMemberValue? list), Is.True);
                Assert.That(list!.value, Has.Length.EqualTo(1));
                Assert.That(client.TryGetValue(NeoValueOwnership.Save, list.value![0], out MemberValue? slot), Is.True);
                Assert.That(JObject.FromObject(slot!)["value"]!.Type, Is.EqualTo(JTokenType.Null));
            }
            AssertEmpty(fixture.client);
            using var reopened = NeoTestSaveStack.ClientFromSchema(fixture.client.ProjectDataForRuntime,
                loadedSaveContent: fixture.client.SerializeSaveData());
            AssertEmpty(reopened);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NewSubscriptionObservesAnEffectInTheSameBoundary(bool withDeparture)
        {
            using Fixture fixture = Build(data =>
            {
                var consume = ScriptFunction("member-consume", "Consume",
                    Assign(KeyOf(This(), "Left"), KeyOf(This(), "Right")));
                consume.Effect = NeoEffectKind.Auto;
                data.members[consume.id] = consume;
                data.classes["class-watcher"].schema["Consume"] = consume.id;
                if (withDeparture)
                {
                    var unload = ScriptFunction("member-unload", "OnUnload");
                    data.members[unload.id] = unload;
                    data.classes["class-watcher"].schema["OnUnload"] = unload.id;
                    data.classes["class-watcher"].implementsInterfaces = new List<InterfaceConstruction>
                    {
                        new() { interfaceId = "system_c64e99f9-e8be-4d0a-927f-de20bdf9cdeb" }
                    };
                }
            });
            fixture.client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[] { Number("temporary-row", 0) });
            fixture.client.StartScriptRuntime();
            fixture.client.RunTransaction(() =>
            {
                if (withDeparture)
                {
                    // An unrelated removal in a schema with unload hooks must
                    // not postpone the new subscription.
                    var removal = new NeoWritePlan(fixture.client);
                    removal.Remove(NeoValueOwnership.Save, "temporary-row");
                    removal.Commit();
                }
                fixture.Subscribe("member-value");
                fixture.WriteLeft(5);
                fixture.Write("watcher-right", "member-right", 1);
                Assert.That(fixture.heard, Is.Empty);
            });
            CollectionAssert.AreEqual(new[] { ("member-heard", 1) }, fixture.heard,
                "The subscribing script is silent, but its queued effect must be observed.");
        }

        [Test]
        public void AScriptSubscriptionHearsLaterWritesButNotItsOwn()
        {
            using Fixture fixture = Build();

            fixture.Run("member-listen");
            Assert.That(fixture.heard, Is.Empty, "Listen's own Left write committed before the arming read.");
            fixture.WriteLeft(9);
            fixture.Run("member-stop");
            fixture.WriteLeft(10);

            CollectionAssert.AreEqual(new[] { ("member-heard", 9) }, fixture.heard);
        }

        [TestCase("member-value")]
        [TestCase("member-left")]
        public void ANeoScriptHandlerSeesRoot(string observed)
        {
            using Fixture fixture = Build();
            fixture.Subscribe(observed, "member-mirror");

            fixture.WriteLeft(7);

            Assert.IsTrue(fixture.client.TryGetValue(NeoValueOwnership.Save, "value-other", out MemberValue? other));
            Assert.AreEqual(7d, ((NumberMemberValue)other!).value);
        }

        [Test]
        public void IdentityFollowsP62()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-value", add: false);
            fixture.Subscribe("member-value");
            fixture.Subscribe("member-value");
            fixture.WriteLeft(1);
            fixture.Subscribe("member-value", add: false);
            fixture.WriteLeft(2);

            CollectionAssert.AreEqual(new[] { ("member-heard", 1) }, fixture.heard);
        }

        [Test]
        public void HandlersRunInOrderAndARemovalWaitsForTheNextDispatch()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-value");
            fixture.Subscribe("member-value", "member-also");
            fixture.onHeard = handler =>
            {
                if (handler == "member-heard")
                    fixture.Subscribe("member-value", "member-also", add: false);
            };

            fixture.WriteLeft(1);
            fixture.WriteLeft(2);

            CollectionAssert.AreEqual(new[]
            {
                ("member-heard", 1),
                ("member-also", 1),
                ("member-heard", 2),
            }, fixture.heard);
        }

        [Test]
        public void BaseAndDerivedSpellingsAreOneSubscriptionThatReadsTheOverride()
        {
            using Fixture fixture = Build(data => ((ObjectMemberValue)data.values["value-watcher"]).classId = "class-loud-watcher");
            fixture.Subscribe("member-value");
            fixture.Subscribe("member-value-loud");

            fixture.WriteLeft(1);

            CollectionAssert.AreEqual(new[] { ("member-heard", 101) }, fixture.heard);
        }

        [Test]
        public void AGenericReceiverDeliversTheSubstitutedType()
        {
            using Fixture fixture = Build();
            var error = Assert.Catch<NSGetterRuntimeError>(() => fixture.Subscribe("member-current", ownerId: "value-box",
                observedType: new PrimitiveTypeInfo { type = MemberKind.String, required = true }));
            StringAssert.Contains("no longer matches its compiled type", error!.Message);
            fixture.Subscribe("member-current", ownerId: "value-box");

            fixture.Write("box-item", "member-box-binding", 6);

            CollectionAssert.AreEqual(new[] { ("member-heard", 6) }, fixture.heard);
        }

        [Test]
        public void ANewInstanceInTheSlotStartsWithNoSubscriptions()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-value");

            fixture.client.SetWritableValue(NeoValueOwnership.Save, ObjectValue("value-watcher", "class-loud-watcher",
                ("Left", "watcher-left"), ("Right", "watcher-right")));
            fixture.WriteLeft(1);

            Assert.That(fixture.heard, Is.Empty);
        }

        [Test]
        public void RemovingTheReceiverRowEndsItsSubscriptions()
        {
            using Fixture fixture = Build();
            fixture.client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[]
            {
                Number("spare-left", 0),
                Number("spare-right", 0),
                ObjectValue("value-spare", "class-watcher", ("Left", "spare-left"), ("Right", "spare-right")),
            });
            fixture.Subscribe("member-value", ownerId: "value-spare");
            System.Collections.IDictionary subscriptions = GetterSubscriptions(fixture.client);
            Assert.That(subscriptions.Contains("value-spare"), Is.True);

            Assert.IsTrue(fixture.client.TryGetMember("member-watcher", out JsonMember? watcher));
            var plan = new NeoWritePlan(fixture.client);
            fixture.client.StageOwnedRemoval(plan, NeoValueOwnership.Save, "value-spare", watcher);
            plan.Commit();

            Assert.That(subscriptions.Contains("value-spare"), Is.False);
            Assert.That(fixture.heard, Is.Empty);
        }

        [Test]
        public void ASubscriptionWhoseHandlerReceiversAreGoneEndsAtTheNextChange()
        {
            using Fixture fixture = Build();
            fixture.client.SetWritableValue(NeoValueOwnership.Save, ObjectValue("value-listener", "class-save-root"));
            fixture.client.EditMemberChangeListener("value-watcher", NeoValueOwnership.Save, "member-value", IntType(),
                new NeoDelegateValue { memberId = "member-heard", valueId = "value-listener" }, add: true);
            System.Collections.IDictionary subscriptions = GetterSubscriptions(fixture.client);

            var plan = new NeoWritePlan(fixture.client);
            fixture.client.StageOwnedRemoval(plan, NeoValueOwnership.Save, "value-listener", null);
            plan.Commit();
            Assert.That(subscriptions.Contains("value-watcher"), Is.True, "Nothing it read changed yet.");
            fixture.WriteLeft(1);

            Assert.That(subscriptions.Contains("value-watcher"), Is.False);
            Assert.That(fixture.heard, Is.Empty);
        }

        [Test]
        public void ClearEndsTheSubscriptionUntilTheNextOne()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-value");
            fixture.Subscribe("member-value", "member-also");

            fixture.Run("member-stop-all");
            fixture.WriteLeft(1);
            Assert.That(GetterSubscriptions(fixture.client).Contains("value-watcher"), Is.False);
            fixture.Subscribe("member-value");
            fixture.WriteLeft(2);

            CollectionAssert.AreEqual(new[] { ("member-heard", 2) }, fixture.heard);
        }

        [Test]
        public void AThrowingHandlerAbortsTheFlushAndTheNextWriteDispatches()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-value");
            fixture.Subscribe("member-value", "member-also");
            bool fail = true;
            fixture.onHeard = handler =>
            {
                if (fail && handler == "member-heard")
                    throw new InvalidOperationException("Heard failed.");
            };

            Assert.That(() => fixture.WriteLeft(1), Throws.InstanceOf<Exception>());
            fail = false;
            fixture.WriteLeft(2);

            CollectionAssert.AreEqual(new[]
            {
                ("member-heard", 1),
                ("member-heard", 2),
                ("member-also", 2),
            }, fixture.heard);
        }

        [Test]
        public void AGetterThatThrowsOnRearmKeepsItsSubscription()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-boom");

            fixture.explode = true;
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Exception, new System.Text.RegularExpressions.Regex("Boom"));
            Assert.That(() => fixture.WriteLeft(1), Throws.InstanceOf<Exception>());
            fixture.explode = false;
            fixture.WriteLeft(2);

            CollectionAssert.AreEqual(new[] { ("member-heard", 2) }, fixture.heard);
        }

        [Test]
        public void ACSharpWatchAndANeoScriptSubscriptionEachHearOneChange()
        {
            using Fixture fixture = Build();
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            // Echo => root.Save.Other, so only the getter tells the view it changed.
            Assert.AreEqual(0, Convert.ToInt32(watcher.Get<NeoMemberNSProperty>("Echo").Compute("value-watcher").value));
            int csharp = 0;
            using IDisposable watch = fixture.client.WatchGetters("value-watcher", watcher);
            watcher.OnChanged += _ => csharp++;
            fixture.Subscribe("member-echo");

            fixture.Write("value-other", "member-other", 3);

            Assert.AreEqual(1, csharp);
            CollectionAssert.AreEqual(new[] { ("member-heard", 3) }, fixture.heard);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void YieldGetterDoesNotStoreItsReceiverToFindAMemoKey(bool shared)
        {
            using var fixture = Build(data =>
            {
                ConfigureSequenceGetter(data);
                var body = ((NSPropertyMember)data.members["member-echo"]).getter!;
                body.instructions = new Instruction[]
                {
                    new YieldReturnInstruction { type = InstructionKind.YieldReturn, yields = true, pointer = Literal(7) }
                };
            });
            var client = fixture.client;
            var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            var layout = NeoGeneratedTypesSupport.ResolveDetachedClassPlan(client, "class-watcher")!;
            var local = new NeoScriptObject(client, layout, ctx.allocationTracker);
            if (shared)
                local.ShareGetterResult();
            var sequence = (NSGetterEvaluator.ScriptSequence)NSGetterEvaluator.DispatchNSGetterById("member-echo", local, ctx)!;
            Assert.IsNull(local.attachedId);
            var cursor = sequence.GetEnumerator(ctx);
            Assert.IsTrue(cursor.MoveNext(ctx));
            cursor.Dispose(ctx);
            Assert.IsNull(local.attachedId);
        }

        private sealed class ThrowOnKeyRead : IEqualityComparer<string>
        {
            public bool Equals(string? a, string? b) => a == b;

            public int GetHashCode(string id) =>
                id == "key-row" ? throw new InvalidOperationException("key read") : id.GetHashCode();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LookingUpOneNestedDictionaryKeepsItsEntriesPrivateAndTracksItsInputs(bool integerKeys)
        {
            var text = new PrimitiveTypeInfo { type = MemberKind.String, required = true };
            CollectionTypeInfo DictionaryOf(TypeInfo entry) => new()
            {
                type = MemberKind.Dictionary,
                required = true,
                entryTypeInfo = entry,
                keyTypeInfo = text,
            };
            var inner = DictionaryOf(IntType());
            var outer = DictionaryOf(inner);
            if (integerKeys)
                outer.keyTypeInfo = IntType();
            Pointer OuterKey(string key) => integerKeys ? Literal(key[0]) : Key(key);
            Pointer Key(string key) => new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value { typeInfo = text, value = JToken.FromObject(key) },
            };
            DictLiteralPointer Nested(Pointer value) => new()
            {
                type = PointerKind.DictLiteral,
                typeInfo = inner,
                entries = new[] { new DictLiteralPair { key = Key("n"), value = value } },
            };
            using Fixture fixture = Build(data =>
            {
                var literal = new DictLiteralPointer
                {
                    type = PointerKind.DictLiteral,
                    typeInfo = outer,
                    entries = new[]
                    {
                        new DictLiteralPair { key = OuterKey("a"), value = Nested(KeyOf(This(), "Left")) },
                        new DictLiteralPair { key = OuterKey("b"), value = Nested(Literal(7)) },
                    },
                };
                data.members["member-echo"] = Getter("member-echo", "Echo", literal, returnType: outer);
                data.members["key-base"] = new StringMember { id = "key-base", name = "Key", kind = MemberKind.String, projectId = ProjectId };
                data.members["key-override"] = new StringMember
                {
                    id = "key-override",
                    name = "Key",
                    kind = MemberKind.String,
                    projectId = ProjectId,
                    extendsMemberId = "key-base",
                };
                data.classes["class-watcher"].schema["Key"] = "key-base";
                data.classes["class-loud-watcher"].schema["Key"] = "key-override";
                data.values["key-row"] = new StringMemberValue { id = "key-row", value = "a", neoLocalizationMode = NeoStringLocalizationMode.Literal };
                data.values["key-object"] = ObjectValue("key-object", "class-loud-watcher", ("Key", "key-row"));
                data.classes["class-computed-key"] = Class("class-computed-key", "class-watcher", ("Key", "key-getter"));
                data.members["key-getter"] = Getter("key-getter", "Key", Key("a"), extendsMemberId: "key-base", returnType: text);
                data.values["computed-key"] = ObjectValue("computed-key", "class-computed-key");
            });
            var ctx = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            var scope = new NeoScriptScope(new NeoScriptScopeLayout(new[] { Parameter("other") }, Array.Empty<Instruction>()));
            var other = new VariablePointer { type = PointerKind.Variable, variableId = "other" };
            var field = KeyOf(other, "Key");
            field.memberId = "key-base";
            var getter = new CallGetterPointer
            {
                type = PointerKind.CallGetter,
                memberId = "member-echo",
                receiver = CallReceiver.Instance(new ReferencePointer { type = PointerKind.Reference, valueId = "value-watcher" }),
            };
            object? Read(string key, string op = "GetValueOrDefault", Pointer? argument = null) => NSGetterEvaluator.EvaluatePointer(new FunctionPointer
            {
                type = PointerKind.Function,
                function = new CollectionBuiltinFunction
                {
                    type = FunctionKind.CollectionBuiltin,
                    info = new FunctionCollectionBuiltinInfo
                    {
                        op = op,
                        target = new WriteTarget { pointer = getter, typeInfo = outer },
                        args = new[] { argument ?? OuterKey(key) },
                    },
                },
            }, scope, ctx);
            fixture.WriteLeft(4);
            // Warm under a read capture so the diagnostic probe below can
            // replay the same memo when its own capture is active.
            using (fixture.client.CaptureValueReads(new HashSet<string>()))
                Assert.That(Read("a", "ContainsKey"), Is.True);
            Assert.That(Read("missing", "ContainsKey"), Is.False);
            var result = (RuntimeDictionary)Read("a")!;
            Assert.That(result["n"], Is.EqualTo(4));
            result.Clear();
            Assert.That(((RuntimeDictionary)Read("a")!)["n"], Is.EqualTo(4));
            Assert.That(((RuntimeDictionary)Read("b")!)["n"], Is.EqualTo(7));

            if (!integerKeys)
            {
                // A missing row makes a value read recompute the getter. Presence
                // only consults the key and must leave the memo intact.
                var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-echo", NeoValueOwnership.Save);
                var memo = fixture.client.FindMemoizedGetter(key, out _)!.list!;
                memo.entries![0] = new NSGetterEvaluator.RowReference("missing-value", NeoValueOwnership.Save);
                object? Receiver(string id) => NSGetterEvaluator.EvaluatePointer(
                    new ReferencePointer { type = PointerKind.Reference, valueId = id }, scope, ctx);
                scope["other"] = Receiver("key-object");
                // Warm the local slot. Its actual class supplies a stored
                // override of the declaration named by the key expression.
                Assert.AreEqual("a", NSGetterEvaluator.EvaluatePointer(field, scope, ctx));
                Assert.IsTrue((bool)Read("a", "ContainsKey", field)!);
                // A failure while observing the key belongs to the argument,
                // even when the dictionary result is already memoized.
                field.source = new NeoScriptSourcePosition { line = 17, column = 8 };
                ctx.trace.Push(new FunctionWithReturnType { instructions = Array.Empty<Instruction>() });
                try
                {
                    using var capture = fixture.client.CaptureValueReads(new HashSet<string>(new ThrowOnKeyRead()));
                    var error = Assert.Throws<InvalidOperationException>(() => Read("a", "ContainsKey", field))!;
                    Assert.AreEqual("key read", error.Message);
                    var frames = (IReadOnlyList<NeoScriptStackFrame>)error.Data["neoScriptFrames"]!;
                    Assert.AreEqual(17, frames[0].Line);
                    Assert.AreEqual(8, frames[0].Column);
                }
                finally
                {
                    ctx.trace.Pop();
                }
                Assert.AreSame(memo, fixture.client.FindMemoizedGetter(key, out _)!.list);
                Assert.IsTrue((bool)Read("a", "ContainsKey")!);
                Assert.AreSame(memo, fixture.client.FindMemoizedGetter(key, out _)!.list);
                Assert.That(((RuntimeDictionary)Read("a")!)["n"], Is.EqualTo(4));
                Assert.AreNotSame(memo, fixture.client.FindMemoizedGetter(key, out _)!.list);

                // An inherited local or a computed override must evaluate in
                // normal argument order. The expired entry forces a full read.
                void ExpectFullRead()
                {
                    var before = fixture.client.FindMemoizedGetter(key, out _)!.list!;
                    before.entries![0] = new NSGetterEvaluator.RowReference("missing-value", NeoValueOwnership.Save);
                    Assert.IsTrue((bool)Read("a", "ContainsKey", field)!);
                    Assert.AreNotSame(before, fixture.client.FindMemoizedGetter(key, out _)!.list);
                }
                var parent = scope;
                scope = parent.CreateChild();
                ExpectFullRead();
                scope = parent;
                scope["other"] = Receiver("computed-key");
                Assert.AreEqual("a", NSGetterEvaluator.EvaluatePointer(field, scope, ctx));
                ExpectFullRead();
            }
            fixture.WriteLeft(9);
            Assert.That(((RuntimeDictionary)Read("a")!)["n"], Is.EqualTo(9));
            Assert.That(result, Is.Empty);
        }

        [Test]
        public void OnlyCompletedGetterScansReplayAndUnrelatedWritesLeaveThemWarm()
        {
            using Fixture fixture = Build(ConfigureSequenceGetter);
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            var property = watcher.Get<NeoMemberNSProperty>("Echo");
            var ctx = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            NSGetterEvaluator.ScriptSequence Read() => (NSGetterEvaluator.ScriptSequence)property.Compute("value-watcher").value!;
            void Scan(NSGetterEvaluator.ScriptSequence sequence, int expected, bool replay)
            {
                int generation = ctx.allocationTracker.Generation;
                var cursor = sequence.GetEnumerator(ctx);
                for (int i = 0; i < 2; i++)
                {
                    Assert.That(cursor.MoveNext(ctx), Is.True);
                    Assert.That(cursor.Current(ctx), Is.EqualTo(expected));
                }
                Assert.That(cursor.MoveNext(ctx), Is.False);
                cursor.Dispose(ctx);
                Assert.That(ctx.allocationTracker.Generation == generation, Is.EqualTo(replay),
                    "Only a replay skips entering the generator body.");
            }

            var retained = Read();
            var partial = retained.GetEnumerator(ctx);
            Assert.That(partial.MoveNext(ctx), Is.True);
            partial.Dispose(ctx);
            Scan(retained, 0, false);
            Scan(retained, 0, true);
            fixture.client.EnterScriptWrites();
            try
            {
                fixture.WriteLeft(9);
                var pending = fixture.client.PendingScriptWrites;
                Assert.IsNotNull(pending);
                Scan(Read(), 0, true);
                Assert.AreSame(pending, fixture.client.PendingScriptWrites);
                fixture.Write("value-other", "member-other", 1);
                Scan(Read(), 1, false);
                Scan(Read(), 1, true);
            }
            finally
            {
                fixture.client.ExitScriptWrites();
            }
            Scan(Read(), 1, true);
            var active = Read().GetEnumerator(ctx);
            Assert.That(active.MoveNext(ctx), Is.True);
            fixture.Write("value-other", "member-other", 3);
            Assert.That(active.MoveNext(ctx), Is.True);
            Assert.That(active.Current(ctx), Is.EqualTo(3));
            Assert.That(active.MoveNext(ctx), Is.False);
            active.Dispose(ctx);
            Scan(Read(), 3, false);
            Scan(Read(), 3, true);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConditionalYieldReplaysForReadOnlyConsumersOrCompletedEmptyScans(bool empty)
        {
            using Fixture fixture = Build(data =>
            {
                ConfigureSequenceGetter(data);
                var body = ((NSPropertyMember)data.members["member-echo"]).getter!;
                var first = (YieldReturnInstruction)body.instructions[0];
                body.instructions[0] = new IfInstruction
                {
                    type = InstructionKind.If,
                    yields = true,
                    branches = new[]
                    {
                        new ConditionalBranch
                        {
                            expression = new BooleanExpression
                            {
                                condition = new Condition { type = OperatorKind.EqualTo, operand1 = first.pointer, operand2 = Literal(0) }
                            },
                            instructions = new Instruction[] { first },
                        }
                    },
                };
                if (empty)
                    body.instructions = new[] { body.instructions[0] };
            });
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            var property = watcher.Get<NeoMemberNSProperty>("Echo");
            var ctx = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            NSGetterEvaluator.ScriptCursor Open() =>
                ((NSGetterEvaluator.ScriptSequence)property.Compute("value-watcher").value!).GetEnumerator(ctx);

            if (empty)
            {
                fixture.Write("value-other", "member-other", 1);
                for (int pass = 0; pass < 2; pass++)
                {
                    var cursor = Open();
                    int before = ctx.allocationTracker.Generation;
                    Assert.That(cursor.MoveNext(ctx), Is.False);
                    Assert.That(ctx.allocationTracker.Generation == before, Is.EqualTo(pass == 1));
                    cursor.Dispose(ctx);
                }
                fixture.Write("value-other", "member-other", 0);
                var changed = Open();
                Assert.That(changed.MoveNext(ctx), Is.True);
                Assert.That(changed.Current(ctx), Is.EqualTo(0));
                changed.Dispose(ctx);
                return;
            }

            for (int pass = 0; pass < 2; pass++)
            {
                var scan = Open();
                NSGetterEvaluator.ConsumeImmediately(scan);
                int before = ctx.allocationTracker.Generation;
                Assert.That(scan.MoveNext(ctx), Is.True);
                Assert.That(scan.MoveNext(ctx), Is.True);
                Assert.That(scan.MoveNext(ctx), Is.False);
                Assert.That(ctx.allocationTracker.Generation == before, Is.EqualTo(pass == 1));
                scan.Dispose(ctx);
            }

            var live = Open();
            Assert.That(live.MoveNext(ctx), Is.True);
            fixture.Write("value-other", "member-other", 5);
            Assert.That(live.MoveNext(ctx), Is.True, "A changed condition must not skip the next unconditional yield.");
            Assert.That(live.Current(ctx), Is.EqualTo(5));
            live.Dispose(ctx);
            var refreshed = Open();
            NSGetterEvaluator.ConsumeImmediately(refreshed);
            Assert.That(refreshed.MoveNext(ctx), Is.True);
            Assert.That(refreshed.Current(ctx), Is.EqualTo(5));
            Assert.That(refreshed.MoveNext(ctx), Is.False);
            refreshed.Dispose(ctx);
        }

        [Test]
        public void OversizedGetterKeepsStreamingPastTheReplayLimit()
        {
            using Fixture fixture = Build(ConfigureSequenceGetter);
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            var property = watcher.Get<NeoMemberNSProperty>("Echo");
            var ctx = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            var body = property.resolvedGetter!;
            var instructions = new Instruction[4097];
            Array.Fill(instructions, new YieldReturnInstruction { type = InstructionKind.YieldReturn, yields = true, pointer = Literal(1) });
            body.instructions = instructions;

            for (int pass = 0; pass < 2; pass++)
            {
                var scan = ((NSGetterEvaluator.ScriptSequence)property.Compute("value-watcher").value!).GetEnumerator(ctx);
                int before = ctx.allocationTracker.Generation;
                int count = 0;
                while (scan.MoveNext(ctx))
                    count++;
                scan.Dispose(ctx);
                Assert.That(count, Is.EqualTo(instructions.Length));
                Assert.That(ctx.allocationTracker.Generation, Is.GreaterThan(before));
            }
        }

        [Test]
        public void ReplacingGeneratorInstructionsDiscardsTheResultAndRechecksEligibility()
        {
            using Fixture fixture = Build(ConfigureSequenceGetter);
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            var property = watcher.Get<NeoMemberNSProperty>("Echo");
            var ctx = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            var body = property.resolvedGetter!;
            NSGetterEvaluator.ScriptCursor Open() =>
                ((NSGetterEvaluator.ScriptSequence)property.Compute("value-watcher").value!).GetEnumerator(ctx);
            var old = Open();
            while (old.MoveNext(ctx))
                Assert.That(old.Current(ctx), Is.EqualTo(0));
            old.Dispose(ctx);
            body.instructions = new Instruction[]
            {
                new YieldReturnInstruction { type = InstructionKind.YieldReturn, yields = true, pointer = Literal(7) }
            };
            var edited = Open();
            Assert.That(edited.MoveNext(ctx), Is.True);
            Assert.That(edited.Current(ctx), Is.EqualTo(7));
            Assert.That(edited.MoveNext(ctx), Is.False);
            edited.Dispose(ctx);
            body.instructions = new Instruction[]
            {
                new YieldReturnInstruction { type = InstructionKind.YieldReturn, yields = true, pointer = new CallFunctionPointer() }
            };
            Assert.That(NSGetterEvaluator.CanReplayGenerator(body), Is.False);
        }

        [Test]
        public void SequenceWatchTracksOnlyConsumedReadsAndRetiresOldCursors()
        {
            using Fixture fixture = Build(ConfigureSequenceGetter);
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            var property = watcher.Get<NeoMemberNSProperty>("Echo");
            var context = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            var warm = ((NSGetterEvaluator.ScriptSequence)property.Compute("value-watcher").value!).GetEnumerator(context);
            Assert.That(warm.MoveNext(context), Is.True);
            Assert.That(warm.MoveNext(context), Is.True);
            Assert.That(warm.MoveNext(context), Is.False);
            warm.Dispose(context);

            int changes = 0;
            watcher.OnChanged += _ => changes++;
            IDisposable watch = fixture.client.WatchGetters("value-watcher", watcher);
            var first = (NSGetterEvaluator.ScriptSequence)property.Compute("value-watcher").value!;
            var second = (NSGetterEvaluator.ScriptSequence)property.Compute("value-watcher").value!;
            Assert.That(second, Is.Not.SameAs(first));
            var old = first.GetEnumerator(context);
            fixture.Write("value-other", "member-other", 1);
            Assert.That(changes, Is.Zero, "Creating a cursor reads no generator body.");
            Assert.That(old.MoveNext(context), Is.True);
            Assert.That(old.Current(context), Is.EqualTo(1d));
            fixture.Write("value-other", "member-other", 2);
            Assert.That(changes, Is.EqualTo(1));
            property.Compute("value-watcher");
            Assert.That(old.MoveNext(context), Is.True);
            fixture.Write("value-other", "member-other", 3);
            Assert.That(changes, Is.EqualTo(1), "A cursor from the invalidated generation cannot append.");
            var live = ((NSGetterEvaluator.ScriptSequence)property.Compute("value-watcher").value!).GetEnumerator(context);
            Assert.That(live.MoveNext(context), Is.True);
            watch.Dispose();
            watch = fixture.client.WatchGetters("value-watcher", watcher);
            property.Compute("value-watcher");
            Assert.That(live.MoveNext(context), Is.True);
            fixture.Write("value-other", "member-other", 4);
            Assert.That(changes, Is.EqualTo(1), "A future watch cannot revive a dropped generation.");
            watch.Dispose();
        }

        [Test]
        public void RetainedGeneratorRootsUseTheConsumingContextAfterCacheReplacement()
        {
            using Fixture fixture = Build(ConfigureSequenceGetter);
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            var property = watcher.Get<NeoMemberNSProperty>("Echo");
            var sequence = (NSGetterEvaluator.ScriptSequence)property.Compute("value-watcher").value!;
            fixture.client.InvalidateSchemaResolutionCaches();
            fixture.Write("value-other", "member-other", 3);
            var consumer = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            var cursor = sequence.GetEnumerator(consumer);
            Assert.That(cursor.MoveNext(consumer), Is.True);
            Assert.That(cursor.Current(consumer), Is.EqualTo(3d));
            fixture.client.InvalidateSchemaResolutionCaches();
            fixture.Write("value-other", "member-other", 4);
            consumer = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            Assert.That(cursor.MoveNext(consumer), Is.True);
            Assert.That(cursor.Current(consumer), Is.EqualTo(4d));
            cursor.Dispose(consumer);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SequenceOnChangedDoesNotEnumerateAndReceivesFreshValues(bool cursorResult)
        {
            TypeInfo? observed = null;
            using Fixture fixture = Build(data =>
            {
                ConfigureSequenceGetter(data);
                var property = (NSPropertyMember)data.members["member-echo"];
                if (cursorResult)
                {
                    observed = new InterfaceTypeInfo
                    {
                        type = MemberKind.Interface,
                        required = true,
                        interfaceId = NeoSequenceContract.Enumerator,
                        typeArguments = new() { [NeoSequenceContract.EnumeratorElement] = IntType() }
                    };
                    property.returnTypeInfo = observed;
                    property.getter!.typeInfo = observed;
                    property.getter.generator!.kind = "enumerator";
                }
                else
                    observed = property.returnTypeInfo;
                var protocol = (InterfaceTypeInfo)observed!;
                ((FunctionMember)data.members["member-heard"]).argumentTypes[0] = new FunctionArgumentTypeInfo
                {
                    name = "next",
                    type = MemberKind.Interface,
                    required = true,
                    interfaceId = protocol.interfaceId,
                    typeArguments = protocol.typeArguments,
                };
            });
            var received = new List<object?>();
            fixture.client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["member-heard"] = (_, _, args, _) =>
                {
                    received.Add(args[0]);
                    return null;
                },
            });
            fixture.Subscribe("member-echo", observedType: observed);
            fixture.Write("value-other", "member-other", 1);
            Assert.That(received, Is.Empty);
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            var property = watcher.Get<NeoMemberNSProperty>("Echo");
            var context = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            object value = property.Compute("value-watcher").value!;
            var cursor = cursorResult ? (NSGetterEvaluator.ScriptCursor)value : ((NSGetterEvaluator.ScriptSequence)value).GetEnumerator(context);
            Assert.That(cursor.MoveNext(context), Is.True);
            fixture.Write("value-other", "member-other", 2);
            Assert.That(received, Has.Count.EqualTo(1));
            Assert.That(received[0], Is.Not.SameAs(value));
            if (cursorResult)
                Assert.That(() => ((NSGetterEvaluator.ScriptCursor)received[0]!).Current(context), Throws.Exception);
            Assert.That(cursor.MoveNext(context), Is.True);
            fixture.Write("value-other", "member-other", 3);
            Assert.That(received, Has.Count.EqualTo(1), "A retired cursor cannot restore the listener's dependencies.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NativeSequenceArgumentsPreserveCollectionIdentityAndValidateElementTypes(bool generic)
        {
            using Fixture fixture = Build(data =>
            {
                var function = (FunctionMember)data.members["member-heard"];
                if (generic)
                    function.genericParams = new[] { new FunctionGenericParam { name = "T" } };
                function.argumentTypes[0] = new FunctionArgumentTypeInfo
                {
                    name = "next",
                    type = MemberKind.Interface,
                    required = true,
                    interfaceId = NeoSequenceContract.Enumerable,
                    typeArguments = new() { [NeoSequenceContract.EnumerableElement] = generic ? new FunctionGenericTypeInfo { type = MemberKind.Generic, required = true, ownerMemberId = "member-heard", index = 0 } : IntType() },
                };
            });
            object? received = null;
            fixture.client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["member-heard"] = (_, _, args, _) =>
                {
                    received = args[0];
                    return null;
                },
            });
            var context = fixture.client.CreateGetterContext(NeoValueOwnership.Save);
            var list = NSGetterEvaluator.TagSequenceCollection(new object[] { 1d, 2d },
                new CollectionTypeInfo { type = MemberKind.List, entryTypeInfo = IntType(), required = true }, context);
            fixture.client.InvokeNativeFunction(fixture.client.ResolveNativeFunction("member-heard"), new object(), new object[] { list }, generic ? new TypeInfo[] { IntType() } : null);
            Assert.That(received, Is.SameAs(list));
            var wrong = NSGetterEvaluator.TagSequenceCollection(new object[] { "value" },
                new CollectionTypeInfo
                {
                    type = MemberKind.List,
                    entryTypeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                    required = true
                }, context);
            Assert.That(() => fixture.client.InvokeNativeFunction(fixture.client.ResolveNativeFunction("member-heard"), new object(), new object[] { wrong }, generic ? new TypeInfo[] { IntType() } : null), Throws.Exception);
        }

        [Test]
        public void SequenceClassificationIncludesNullableAndDerivedInterfaces()
        {
            using Fixture fixture = Build(data => data.interfaces["derived-sequence"] = new Interface
            {
                id = "derived-sequence",
                name = "DerivedSequence",
                extendsInterfaces = new List<InterfaceConstruction> { new() { interfaceId = NeoSequenceContract.Enumerable } },
            });
            Assert.That(fixture.client.IsSequenceType(new InterfaceTypeInfo
            {
                type = MemberKind.Interface,
                interfaceId = "derived-sequence",
                required = false
            }), Is.True);
            Assert.That(fixture.client.IsSequenceType(new InterfaceTypeInfo
            {
                type = MemberKind.Interface,
                interfaceId = NeoSequenceContract.Enumerator,
                required = false
            }), Is.True);
            Assert.That(fixture.client.IsSequenceType(IntType()), Is.False);
        }

        [Test]
        public void ASequenceTracksAPendingScalarWithoutPublishingIt()
        {
            using var fixture = Build(ConfigureSequenceGetter);
            var client = fixture.client;
            using var watcher = new NeoMemberClassWritable(client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var watch = client.WatchGetters("value-watcher", watcher);
            var context = new NSGetterEvaluator.Context(client, null, null);
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-echo", NeoValueOwnership.Save);
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch("watcher-left")!;
                batch.HoldLeaf(NeoValueOwnership.Save, Number("watcher-left", 42), "value");
                var outer = client.BeginGetterReadCapture();
                var sequence = client.MemoizeSequenceReads(key, client.EndGetterReadCapture(outer))!;
                client.ActiveSequenceOwners = new[] { sequence };
                try
                {
                    var result = NSGetterEvaluator.ResolveValueIfId("watcher-left", context, NeoValueOwnership.Save);
                    Assert.AreEqual(42, result);
                    Assert.AreSame(batch, client.PendingScriptWrites);
                    Assert.IsTrue(sequence.Entries[0].reads!.Contains("watcher-left"));
                }
                finally
                {
                    client.ActiveSequenceOwners = null;
                }
                batch.HoldLeaf(NeoValueOwnership.Save, Number("watcher-left", 43), "value");
                Assert.IsFalse(sequence.Live);
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [Test]
        public void OneSequenceGenerationRetiresAcrossReadOwnershipContexts()
        {
            using Fixture fixture = Build(ConfigureSequenceGetter);
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            using var watch = fixture.client.WatchGetters("value-watcher", watcher);
            NeoClient.SequenceGeneration Capture(NeoValueOwnership readOwnership)
            {
                var enclosing = fixture.client.BeginGetterReadCapture();
                return fixture.client.MemoizeSequenceReads(new NeoClient.GetterMemoKey(NeoValueOwnership.Save,
                    "value-watcher", "member-echo", readOwnership), fixture.client.EndGetterReadCapture(enclosing))!;
            }
            var first = Capture(NeoValueOwnership.Save);
            fixture.client.ActiveSequenceOwners = new[] { first };
            try
            {
                fixture.client.NoteValueRead("repeated");
                var second = Capture(NeoValueOwnership.Session);
                Assert.That(second, Is.SameAs(first));
                Assert.That(first.Entries, Has.Count.EqualTo(2));
                fixture.client.NoteValueRead("repeated");
                fixture.client.NoteRowRead("repeated");
                foreach (var entry in first.Entries)
                    Assert.That(entry.reads!.Count, Is.EqualTo(1));
            }
            finally
            {
                fixture.client.ActiveSequenceOwners = null;
            }
            fixture.client.InvalidateGetterMemo();
            Assert.That(first.Live, Is.False);
            Assert.That(Capture(NeoValueOwnership.Save), Is.Not.SameAs(first));
        }

        private static void ConfigureSequenceGetter(ProjectData data)
        {
            var property = (NSPropertyMember)data.members["member-echo"];
            var sequenceType = new InterfaceTypeInfo
            {
                type = MemberKind.Interface,
                required = true,
                interfaceId = NeoSequenceContract.Enumerable,
                typeArguments = new() { [NeoSequenceContract.EnumerableElement] = IntType() },
            };
            Pointer read = ((ReturnInstruction)property.getter!.instructions[0]).pointer!;
            property.returnTypeInfo = sequenceType;
            property.getter.typeInfo = sequenceType;
            property.getter.generator = new GeneratorBody { kind = "enumerable", elementType = IntType() };
            property.getter.instructions = new Instruction[]
            {
                    new YieldReturnInstruction { type = InstructionKind.YieldReturn, yields = true, pointer = read },
                    new YieldReturnInstruction { type = InstructionKind.YieldReturn, yields = true, pointer = read },
            };
        }

        [Test]
        public void ConstructionCodeCantSubscribe()
        {
            using Fixture fixture = Build();
            using (fixture.client.BeginConstructionListeners())
            {
                var error = Assert.Catch<NSGetterRuntimeError>(() => fixture.Subscribe("member-value"));
                StringAssert.Contains("so a constructor can't make one", error!.Message);
                error = Assert.Catch<NSGetterRuntimeError>(() =>
                    fixture.client.ClearMemberChangeListeners("value-watcher", NeoValueOwnership.Save, "member-value", IntType()));
                StringAssert.Contains("so a constructor can't clear one", error!.Message);
            }
        }

        [Test]
        public void NothingReachesTheSaveOrSession()
        {
            using Fixture fixture = Build();
            fixture.Subscribe("member-value");
            fixture.WriteLeft(1);

            string save = fixture.client.SerializeSaveData();
            Assert.That(JObject.Parse(save)["changeListeners"], Is.Null);
            StringAssert.DoesNotContain("member-heard", save);
            Assert.IsTrue(fixture.client.TryGetValue(NeoValueOwnership.Session, "value-session", out MemberValue? session));
            Assert.That(((ObjectMemberValue)session!).changeListeners, Is.Null);
        }

        private static System.Collections.IDictionary GetterSubscriptions(NeoClient client) =>
            (System.Collections.IDictionary)typeof(NeoClient)
                .GetField("getterSubscriptionsByRow", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(client)!;

        private static Fixture Build(Action<ProjectData>? configure = null)
        {
            var members = new List<JsonMember>
            {
                RootMember("member-root-assets", "value-assets", "class-root", NeoMemberStorage.Inherit),
                RootMember("member-root-save", "value-save", "class-save-root", NeoMemberStorage.Save),
                RootMember("member-root-session", "value-session", "class-root", NeoMemberStorage.Session),
                new ClassMember
                {
                    id = "member-watcher", projectId = ProjectId, name = "Watcher", kind = MemberKind.Class,
                    DeclaredClassId = "class-watcher", Requirement = NeoMemberRequirementKind.Required,
                },
                new ClassMember
                {
                    id = "member-box", projectId = ProjectId, name = "Box", kind = MemberKind.Class,
                    DeclaredClassId = "class-box", Requirement = NeoMemberRequirementKind.Required,
                },
                new GenericMember
                {
                    id = "member-item", projectId = ProjectId, name = "Item", kind = MemberKind.Generic,
                    genericParamId = BoxParam,
                },
                IntMember("member-box-binding", "Item"),
                IntMember("member-left", "Left"),
                IntMember("member-right", "Right"),
                IntMember("member-other", "Other"),
                Native("member-heard", "Heard", IntType()),
                Native("member-also", "Also", IntType()),
                Native("member-explode", "Explode", null),
                ScriptFunction("member-listen", "Listen",
                    Subscription(add: true),
                    Assign(KeyOf(KeyOf(This(), "Watcher"), "Left"), Add(KeyOf(KeyOf(This(), "Watcher"), "Left"), Literal(1)))),
                ScriptFunction("member-stop", "Stop", Subscription(add: false)),
                ScriptFunction("member-stop-all", "StopAll", new ClearChangeListenersInstruction
                {
                    type = InstructionKind.ClearChangeListeners,
                    target = WatcherValue(),
                }),
                Mirror(),
                Getter("member-value", "Value", KeyOf(This(), "Left"), setter: Assign(KeyOf(This(), "Left"), new VariablePointer
                {
                    type = PointerKind.Variable,
                    variableId = "__value__",
                })),
                Getter("member-value-loud", "Value", Add(KeyOf(This(), "Left"), Literal(100)), extendsMemberId: "member-value"),
                Getter("member-sum", "Sum", Add(KeyOf(This(), "Left"), KeyOf(This(), "Right"))),
                Getter("member-echo", "Echo", KeyOf(KeyOf(new VariablePointer { type = PointerKind.Variable, variableId = "__root__" }, "Save"), "Other")),
                Getter("member-boom", "Boom", Add(KeyOf(This(), "Left"), new CallFunctionPointer
                {
                    type = PointerKind.CallFunction,
                    memberId = "member-explode",
                    receiver = CallReceiver.Instance(This()),
                    args = Array.Empty<Pointer>(),
                    callSiteId = "explode",
                })),
                Getter("member-current", "Current", KeyOf(This(), "Item"),
                    returnType: new GenericTypeInfo { type = MemberKind.Generic, required = true, ownerClassId = "class-box", genericParamId = BoxParam }),
            };
            var values = new List<MemberValue>
            {
                ObjectValue("value-assets", "class-root"),
                ObjectValue("value-session", "class-root"),
                ObjectValue("value-save", "class-save-root", ("Watcher", "value-watcher"), ("Box", "value-box"), ("Other", "value-other")),
                ObjectValue("value-watcher", "class-watcher", ("Left", "watcher-left"), ("Right", "watcher-right")),
                ObjectValue("value-box", "class-box", ("Item", "box-item")),
                Number("watcher-left", 0),
                Number("watcher-right", 0),
                Number("box-item", 0),
                Number("value-other", 0),
            };
            ((ObjectMemberValue)values[4]).genericBindings = TestTypeBindings.Stamp((BoxParam, TestTypeBindings.Of(MemberKind.Int)));
            var box = Class("class-box", null, ("Item", "member-item"), ("Current", "member-current"));
            box.genericParams = new List<GenericParamDeclaration> { new() { id = BoxParam, name = "T" } };
            var data = new ProjectData
            {
                project = new Project
                {
                    id = ProjectId,
                    name = "Getter listeners",
                    rootAssetsMemberId = "member-root-assets",
                    rootSaveFileMemberId = "member-root-save",
                    rootSessionMemberId = "member-root-session",
                    createdAt = "x",
                    updatedAt = "x",
                },
                members = new Dictionary<string, JsonMember>(),
                values = new Dictionary<string, MemberValue>(),
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    ["class-root"] = Class("class-root", null),
                    ["class-save-root"] = Class("class-save-root", null,
                        ("Watcher", "member-watcher"), ("Box", "member-box"), ("Other", "member-other"),
                        ("Heard", "member-heard"), ("Also", "member-also"), ("Listen", "member-listen"), ("Stop", "member-stop"),
                        ("Mirror", "member-mirror")),
                    ["class-watcher"] = Class("class-watcher", null,
                        ("Left", "member-left"), ("Right", "member-right"), ("Value", "member-value"),
                        ("Sum", "member-sum"), ("Echo", "member-echo"), ("Boom", "member-boom"), ("Explode", "member-explode")),
                    ["class-loud-watcher"] = Class("class-loud-watcher", "class-watcher", ("Value", "member-value-loud")),
                    ["class-box"] = box,
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot();
            foreach (JsonMember member in members)
                data.members[member.id] = member;
            foreach (MemberValue value in values)
                data.values[value.id] = value;
            configure?.Invoke(data);

            var fixture = new Fixture();
            fixture.client = NeoTestSaveStack.ClientFromSchema(data);
            NeoClient.NeoNativeFunctionInvoker Record(string handler) => (_, _, args, _) =>
            {
                fixture.heard.Add((handler, Convert.ToInt32(args[0])));
                fixture.onHeard?.Invoke(handler);
                return null;
            };
            fixture.client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["member-heard"] = Record("member-heard"),
                ["member-also"] = Record("member-also"),
                ["member-explode"] = (_, _, _, _) =>
                {
                    fixture.onExplode?.Invoke();
                    return fixture.explode ? throw new InvalidOperationException("Boom.") : 0;
                },
            });
            return fixture;
        }

        private static ChangeListenerEditInstruction Subscription(bool add)
        {
            ChangeListenerEditInstruction instruction = add
                ? new AddChangeListenerInstruction { type = InstructionKind.AddChangeListener }
                : new RemoveChangeListenerInstruction { type = InstructionKind.RemoveChangeListener };
            instruction.target = WatcherValue();
            instruction.listener = new MemberTargetPointer
            {
                type = PointerKind.MemberTarget,
                memberId = "member-heard",
                receiver = CallReceiver.Instance(This()),
            };
            return instruction;
        }

        private static ChangeListenerTarget WatcherValue() => new()
        {
            owner = KeyOf(This(), "Watcher"),
            memberId = "member-value",
            typeInfo = IntType(),
            writability = WritabilityKind.Session,
        };

        // void Mirror(int next) { root.Save.Other = next; }
        private static NSFunctionMember Mirror()
        {
            NSFunctionMember mirror = ScriptFunction("member-mirror", "Mirror", Assign(
                KeyOf(KeyOf(new VariablePointer { type = PointerKind.Variable, variableId = "__root__" }, "Save"), "Other"),
                new VariablePointer { type = PointerKind.Variable, variableId = "__arg_0__" }));
            mirror.argumentTypes = new[] { new FunctionArgumentTypeInfo { name = "next", type = MemberKind.Int, required = true } };
            mirror.action!.parameters = new[] { Parameter("__this__"), Parameter("__root__"), Parameter("__arg_0__", IntType()) };
            return mirror;
        }

        private static PrimitiveTypeInfo IntType() => new() { type = MemberKind.Int, required = true };

        private static FunctionMember Native(string id, string name, TypeInfo? argument) => new()
        {
            id = id,
            projectId = ProjectId,
            name = name,
            kind = MemberKind.Function,
            returnTypeInfo = argument is null ? IntType() : new VoidTypeInfo { type = MemberKind.Void, required = true },
            argumentTypes = argument is null
                ? Array.Empty<FunctionArgumentTypeInfo>()
                : new[] { new FunctionArgumentTypeInfo { name = "next", type = argument.type, required = true } },
            Dispatch = NeoFunctionDispatchKind.Synchronous,
        };

        private static ClassMember RootMember(string id, string valueId, string classId, NeoMemberStorage storage) => new()
        {
            id = id,
            projectId = ProjectId,
            name = id,
            kind = MemberKind.Class,
            DeclaredClassId = classId,
            valueId = valueId,
            Storage = storage,
            Requirement = NeoMemberRequirementKind.Required,
        };

        private static IntMember IntMember(string id, string name) => new()
        {
            id = id,
            projectId = ProjectId,
            name = name,
            kind = MemberKind.Int,
            Requirement = NeoMemberRequirementKind.Required,
        };

        private static NSFunctionMember ScriptFunction(string id, string name, params Instruction[] instructions) => new()
        {
            id = id,
            projectId = ProjectId,
            name = name,
            kind = MemberKind.NSFunction,
            code = "compiled test function",
            returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
            argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
            Dispatch = NeoFunctionDispatchKind.Synchronous,
            action = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[] { Parameter("__this__"), Parameter("__root__") },
                instructions = instructions,
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
            },
        };

        private static NSPropertyMember Getter(string id, string name, Pointer result, AssignInstruction? setter = null,
            string? extendsMemberId = null, TypeInfo? returnType = null) => new()
            {
                id = id,
                projectId = ProjectId,
                name = name,
                kind = MemberKind.NSProperty,
                code = "compiled test getter",
                extendsMemberId = extendsMemberId,
                returnTypeInfo = returnType ?? IntType(),
                getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction { type = InstructionKind.Return, pointer = result },
                    },
                    typeInfo = returnType ?? IntType(),
                },
                setterCode = setter is null ? null : "this.Left = value;",
                setter = setter is null ? null : new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    instructions = new Instruction[] { setter },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                },
            };

        private static Variable Parameter(string id, TypeInfo? typeInfo = null) => new()
        {
            id = id,
            typeInfo = typeInfo ?? new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
            pointer = new VariablePointer { type = PointerKind.Variable, variableId = id },
        };

        private static NeoSchemaClass Class(string id, string? extendsClassId, params (string key, string memberId)[] schema)
        {
            var entries = new Dictionary<string, string>();
            foreach (var (key, memberId) in schema)
                entries[key] = memberId;
            return new NeoSchemaClass
            {
                id = id,
                projectId = ProjectId,
                name = id,
                schema = entries,
                extendsClassId = extendsClassId,
            };
        }

        private static ObjectMemberValue ObjectValue(string id, string classId, params (string key, string valueId)[] entries)
        {
            var value = new Dictionary<string, string>();
            foreach (var (key, valueId) in entries)
                value[key] = valueId;
            return new ObjectMemberValue { id = id, classId = classId, value = value };
        }

        private static NumberMemberValue Number(string id, double value) => new() { id = id, value = value };

        private static AssignInstruction Assign(KeyOfPointer target, Pointer value) => new()
        {
            type = InstructionKind.Assign,
            operatorValue = "=",
            target = new WriteTarget
            {
                pointer = target,
                typeInfo = IntType(),
                writability = WritabilityKind.Save,
            },
            pointer = value,
        };

        private static VariablePointer This() => new() { type = PointerKind.Variable, variableId = "__this__" };

        private static KeyOfPointer KeyOf(Pointer receiver, string key) => new()
        {
            type = PointerKind.KeyOf,
            keyOf = new KeyOf
            {
                pointer = receiver,
                key = new ValuePointer
                {
                    type = PointerKind.Value,
                    value = new Value
                    {
                        typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                        value = JToken.FromObject(key),
                    },
                },
            },
        };

        private static ValuePointer Literal(int value) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = IntType(),
                value = JToken.FromObject(value),
            },
        };

        private static OperationPointer Add(Pointer left, Pointer right) => new()
        {
            type = PointerKind.Operation,
            operation = new ArithmeticOperation
            {
                type = OperationKind.Arithmetic,
                arithmetic = new ArithmeticOpInfo
                {
                    type = ArithmeticOpKind.Addition,
                    pointers = new[] { left, right },
                },
            },
        };
    }
}
