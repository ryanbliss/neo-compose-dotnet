// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Verifies unstored getter results against `neo test`: a field that holds
    /// another getter's result, and a result's list passed as an argument.
    /// </summary>
    public class UnstoredResultFieldTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        [TestCase("ListParameter")]
        [TestCase("LocalListParameter")]
        [TestCase("GetterResultField")]
        [TestCase("SelfTypedGetterResultField")]
        [TestCase("GetterResultFieldAfterChange")]
        [TestCase("GetterResultInLocalField")]
        [TestCase("AliasedListParameter")]
        [TestCase("ForwardedListParameter")]
        [TestCase("ReturnedList")]
        [TestCase("CalleeRewritesList")]
        [TestCase("AttachedOwnerListParameter")]
        public void MatchesCli(string probe)
        {
            using NeoClient client = Client();
            Assert.AreEqual(true, Invoke(client, probe), probe);
        }

        // A reader's write to a getter's unstored result changes only the
        // reader's value. The getter's next answer is unchanged.
        [TestCase("WriteThenReadNeedsTotal", 5)]
        [TestCase("AddThenReadNeedsCount", 2)]
        [TestCase("CalleeAddThenReadNeedsCount", 32)]
        [TestCase("CalleeAddToReadThenReadNeedsCount", 2)]
        [TestCase("WriteEntryThenReadFreshLines", 1)]
        [TestCase("AddThenReadNeedsScoresCount", 2)]
        [TestCase("WriteThenReadNestedNeedsTotal", 505)]
        [TestCase("BagsEntryWrite", 707)]
        public void ReaderWriteLeavesTheGetterUnchanged(string probe, double expected)
        {
            using NeoClient client = Client();
            Assert.AreEqual(expected, Convert.ToDouble(Invoke(client, probe)), probe);
        }

        // A forgotten entry revives when the getter reads the same rows
        // again, though each evaluation returns a new result.
        [TestCase("Needs", false)]
        [TestCase("Needs", true)]
        [TestCase("FreshLines", false)]
        [TestCase("Evaluation", false)]
        [TestCase("NestedNeeds", false)]
        [TestCase("BagG", false)]
        [TestCase("Bags", false)]
        [TestCase("NeedsScores", false)]
        [TestCase("Outer", false)]
        [TestCase("FirstPlus", false)]
        public void ForgottenEntryRevivesOverANewResult(string getter, bool materialize)
        {
            using NeoClient client = Client();
            var node = NeoGeneratedTypesSupport.StaticBinding(client, Member(client, "P").id, NeoValueOwnership.Session)
                .GetRequiredNode<NeoMemberClassWritable>();
            using var view = new WatchView(client, node, client.classes.Values.Single(type => type.name == "Plant").id);
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Session, view.valueId!, Property(client, getter).id, NeoValueOwnership.Session);
            object? first = view.Compute(getter);
            if (materialize)
                Assert.IsNotNull(((NeoScriptObject)first!).valueId);
            NeoClient.GetterMemoEntry entry = client.FindMemoizedGetter(key)!;
            Assert.IsNotNull(entry);

            Assert.IsTrue(client.ForgetMemoizedGetter(key));
            _ = view.Compute(getter);

            Assert.AreSame(entry, client.FindMemoizedGetter(key));
        }

        // A revived entry listens to its new result alone: a write to the
        // old one, which a caller may still hold, leaves it.
        [Test]
        public void RevivedEntryListensToItsNewResultAlone()
        {
            using NeoClient client = Client();
            var node = NeoGeneratedTypesSupport.StaticBinding(client, Member(client, "P").id, NeoValueOwnership.Session)
                .GetRequiredNode<NeoMemberClassWritable>();
            using var view = new WatchView(client, node, client.classes.Values.Single(type => type.name == "Plant").id);
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Session, view.valueId!, Property(client, "Needs").id, NeoValueOwnership.Session);
            var old = (NeoScriptObject)view.Compute("Needs")!;
            NeoClient.GetterMemoEntry entry = client.FindMemoizedGetter(key)!;
            client.ForgetMemoizedGetter(key);
            var revived = (NeoScriptObject)view.Compute("Needs")!;
            Assert.AreNotSame(old, revived);

            client.InvalidateGetterMemoForRow(old.SharedReadKey());
            Assert.AreSame(entry, client.FindMemoizedGetter(key));
            Assert.AreSame(revived, view.Compute("Needs"));

            client.InvalidateGetterMemoForRow(revived.SharedReadKey());
            Assert.IsNull(client.FindMemoizedGetter(key));
        }

        // A C# caller that needs an id makes Needs' result rows. The memo
        // keeps the result, and a later write to its rows still leaves the
        // getter's next answer unchanged.
        [Test]
        public void MaterializedResultStaysMemoizedUntilAReaderWrites()
        {
            using NeoClient client = Client();
            var node = NeoGeneratedTypesSupport.StaticBinding(client, Member(client, "P").id, NeoValueOwnership.Session)
                .GetRequiredNode<NeoMemberClassWritable>();
            using var view = new WatchView(client, node, client.classes.Values.Single(type => type.name == "Plant").id);
            var needs = (NeoScriptObject)view.Compute("Needs")!;

            Assert.IsNotNull(needs.valueId);
            Assert.AreSame(needs, view.Compute("Needs"));
            Assert.AreEqual(5.0, Convert.ToDouble(Invoke(client, "WriteThenReadNeedsTotal")));
        }

        // NeighborEvaluation builds a cell pattern after it stores Needs in its
        // result, so the pattern becomes temporary rows that its own read reclaims.
        [TestCase("Evaluation", "EvaluationTotal")]
        [TestCase("NeighborEvaluation", "NeighborTotal")]
        public void WatchedGetterHoldingAnotherGettersResultSettles(string getter, string total)
        {
            using NeoClient client = Client();
            // Unloads has OnUnload, so the temporary rows a read reclaims stay
            // departed until the drain ends.
            client.StartScriptRuntime();
            Invoke(client, total);
            var node = NeoGeneratedTypesSupport.StaticBinding(client, Member(client, "P").id, NeoValueOwnership.Session)
                .GetRequiredNode<NeoMemberClassWritable>();
            using var view = new WatchView(client, node, client.classes.Values.Single(type => type.name == "Plant").id);
            int prepares = 0;
            node.PrepareChanged += _ =>
            {
                if (++prepares > 20)
                    throw new InvalidOperationException("The watched getter kept changing.");
            };
            int heard = 0;
            using IDisposable watch = view.Watch(getter, () => heard++);

            Assert.AreEqual(2.0, Invoke(client, "Bump"));

            Assert.AreEqual(1, heard);
            Assert.AreEqual(10.0, Invoke(client, total));
        }

        // Evaluation reads Needs' fields and stores Needs in its own result.
        // Both stay in memory: the stored member is a copy, and Needs never
        // becomes rows to be read or copied.
        [Test]
        public void HoldingAnotherGettersResultKeepsBothInMemory()
        {
            using NeoClient client = Client();
            var node = NeoGeneratedTypesSupport.StaticBinding(client, Member(client, "P").id, NeoValueOwnership.Session)
                .GetRequiredNode<NeoMemberClassWritable>();
            using var view = new WatchView(client, node, client.classes.Values.Single(type => type.name == "Plant").id);

            var evaluation = (NeoScriptObject)view.Compute("Evaluation")!;
            var needs = (NeoScriptObject)view.Compute("Needs")!;

            Assert.IsNull(needs.attachedId, "Reading Needs' fields leaves it in memory.");
            Assert.IsNull(evaluation.attachedId);
            var stored = (NeoScriptObject)evaluation.Slot(evaluation.plan.slotByKey["Needs"])!;
            Assert.AreNotSame(needs, stored, "The stored member is a copy.");
            Assert.AreSame(evaluation, stored.owner, "The copy belongs to Evaluation's result.");
            Assert.AreEqual(5.0, Invoke(client, "EvaluationTotal"));
        }

        // A generator's yielded objects stay in memory, as a callee's do: a
        // yield retains them without turning them into rows.
        [Test]
        public void YieldedObjectsStayInMemory()
        {
            using NeoClient client = Client();
            var node = NeoGeneratedTypesSupport.StaticBinding(client, Member(client, "P").id, NeoValueOwnership.Session)
                .GetRequiredNode<NeoMemberClassWritable>();
            using var view = new WatchView(client, node, client.classes.Values.Single(type => type.name == "Plant").id);

            var needs = (NeoScriptObject)view.Compute("YieldedNeeds")!;

            Assert.IsNull(needs.attachedId);
            object?[] lines = ((System.Collections.IEnumerable)needs.Slot(needs.plan.slotByKey["Scores"])!)
                .Cast<object?>()
                .ToArray();
            Assert.AreEqual(2, lines.Length);
            Assert.That(lines, Has.All.Matches<object?>(line => line is NeoScriptObject { attachedId: null }));
            Assert.AreEqual(5.0, Invoke(client, "YieldedTotal"));
        }

        // A caller's write to Needs' result is its own, so a watched getter
        // that read Needs' fields, or copied Needs into its own result, keeps
        // its answer. So does one read after a store made Needs rows.
        [TestCase("Evaluation", "WriteNeedsTotal", "EvaluationTotal", 5)]
        [TestCase("Wrap", "WriteNeedsTotal", "WrapTotal", 5)]
        [TestCase("FirstPlus", "WriteNeedsEntry", "FirstPlusValue", 3)]
        [TestCase("Wrap", "WriteNeedsEntry", "WrapFirstScore", 2)]
        [TestCase("Evaluation", "StoreNeedsThenWrite", "EvaluationTotal", 5)]
        [TestCase("Collected", "WriteNeedsTotal", "CollectedTotal", 5)]
        public void WatchedGetterKeepsItsAnswerAfterACallerWritesToTheResultItRead(string getter, string write, string read, double expected)
        {
            using NeoClient client = Client();
            var node = NeoGeneratedTypesSupport.StaticBinding(client, Member(client, "P").id, NeoValueOwnership.Session)
                .GetRequiredNode<NeoMemberClassWritable>();
            using var view = new WatchView(client, node, client.classes.Values.Single(type => type.name == "Plant").id);
            using IDisposable watch = view.Watch(getter, () => { });

            Invoke(client, write);

            Assert.AreEqual(expected, Invoke(client, read));
        }

        // Each host step is its own execution. The generator holds an object
        // across a step that makes it rows, and the next step still reads it.
        [Test]
        public void GeneratorKeepsAnObjectItHoldsAcrossHostSteps()
        {
            using NeoClient client = Client();
            var sequence = (NSGetterEvaluator.ScriptSequence)Invoke(client, "HeldAcrossSteps")!;
            var ctx = client.CreateGetterContext(NeoValueOwnership.Session);
            var cursor = sequence.GetEnumerator(ctx);

            Assert.IsTrue(cursor.MoveNext(ctx));
            Assert.AreEqual(2.0, Convert.ToDouble(cursor.Current(ctx)));
            Assert.IsTrue(cursor.MoveNext(ctx));
            Assert.AreEqual(16.0, Convert.ToDouble(cursor.Current(ctx)));
            Assert.IsFalse(cursor.MoveNext(ctx));
        }

        // The function makes an object the generator captured rows after
        // creating the generator: an argument, an entry of a list argument,
        // the receiver, or an object's list or vector field. Those rows
        // outlive the function's execution, so the host's first step still
        // reads them. `neo test` reads 5 for the vector field too
        // (LeafThenStoredValue).
        [TestCase("AdoptedThenStored", 1)]
        [TestCase("CapturedThenStored", 5)]
        [TestCase("CapturedListThenStored", 6)]
        [TestCase("ReceiverThenStored", 4)]
        [TestCase("SlotListThenStored", 3)]
        [TestCase("LeafThenStored", 5)]
        public void GeneratorKeepsACapturedObjectThatBecomesRowsBeforeItsFirstStep(string probe, double expected)
        {
            using NeoClient client = Client();
            var sequence = (NSGetterEvaluator.ScriptSequence)Invoke(client, probe)!;
            var ctx = client.CreateGetterContext(NeoValueOwnership.Session);
            var cursor = sequence.GetEnumerator(ctx);

            Assert.IsTrue(cursor.MoveNext(ctx));
            Assert.AreEqual(expected, Convert.ToDouble(cursor.Current(ctx)));
            Assert.IsFalse(cursor.MoveNext(ctx));
        }

        private static NeoClient Client()
        {
            ProjectData data = NeoTestExport.Read(File.ReadAllText(PackageRoot + "/unstored-result-fields-export.json"));
            return NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
        }

        private static Member Member(NeoClient client, string name) =>
            client.members.Values.Single(member => member.name == name);

        private static NSPropertyMember Property(NeoClient client, string name) =>
            client.members.Values.OfType<NSPropertyMember>().Single(member => member.name == name);

        private static object? Invoke(NeoClient client, string probe) =>
            NeoMemberNSFunction.GetOrCreateStatic(client, Member(client, probe).id).InvokeStatic(Array.Empty<object?>());

        private sealed class WatchView : NeoGeneratedClassValue
        {
            internal WatchView(NeoClient client, NeoMemberClass node, string classId)
                : base(client, node, classId, false, node.ownership)
            {
            }

            internal object? Compute(string key) => ComputeProperty(key).value;

            internal IDisposable Watch(string key, Action handler) =>
                WatchField(new NeoField<object?>(key), (_, _) => handler(), () => ComputeProperty(key).value);
        }
    }
}
