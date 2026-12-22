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
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// ryanbliss/neo-compose#2596. Script-written tuples store one row per
    /// element: they survive a reload, and a class element has one owner.
    /// </summary>
    public sealed class StoredTupleOwnershipParityTests
    {
        private const string Root = "Packages/com.ryanbliss.neocompose/Tests/";
        private const string Fixture = Root + "stored-tuple-ownership-parity-fixture.json";
        private const string Export = Root + "stored-tuple-ownership-parity-export.json";
        private const string HeldAliasExport = Root + "held-collection-alias-parity-export.json";
        private const string ObjectSlotExport = Root + "object-slot-ownership-export.json";

        [Test]
        public void ReplacedOwnersBoxCanMoveToAStaticOnlyOnce()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(File.ReadAllText(Export)), assumeCurrentSchema: false);
            var probe = client.classes.Values.Single(type => type.name == "Probe");
            NSFunctionMember Function(string name) => (NSFunctionMember)client.members[probe.schema[name]];
            var move = Function("ReplacedFieldFreeBox");
            // Insert St.SO = o before St.B.O = o. The second store must see the static owner.
            var toStatic = Function("BoxReaddToStatic").action!.instructions.OfType<AssignInstruction>().Last();
            var body = move.action!;
            var instructions = body.instructions.ToList();
            instructions.Insert(instructions.FindLastIndex(step => step is AssignInstruction), toStatic);
            body.instructions = instructions.ToArray();
            var error = Assert.Catch(() => NeoMemberNSFunction.GetOrCreateStatic(client, move.id).InvokeStatic());
            StringAssert.Contains("into O would share", error.ToString());
        }

        [TestCase("Generic")]
        [TestCase("Field")]
        [TestCase("Dict")]
        public void RemovedTupleElementCanMoveToAnotherOwner(string destination)
        {
            var data = NeoTestExport.Read(File.ReadAllText(Root + "released-tuple-destinations-export.json"));
            using var client = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            var probe = data.classes.Values.Single(type => type.name == "Probe");
            Assert.That(NeoMemberNSFunction.GetOrCreateStatic(client, probe.schema[destination]).InvokeStatic(), Is.True);
        }

        [Test]
        public void RetainedTupleReadsItsElementTypesFromTheCopiedBox()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(File.ReadAllText(Export)), assumeCurrentSchema: false);
            // Run up to St.B.OL.Add([(x, 1)]), before the original probe removes the box.
            var write = client.members.Values.OfType<NSFunctionMember>().Single(member => member.name == "RelOLAssignTupleListStored");
            var body = write.action!;
            body.instructions = body.instructions.TakeWhile(instruction => instruction is not AssignInstruction).ToArray();
            body.typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true };
            NeoScriptExecutor.Execute(client, body, new Dictionary<string, object?>(), new NSGetterEvaluator.Context(client, null, null));
            var box = client.sessionValues.Values.OfType<ArrayMemberValue>().Single(row => row.valueType is not null);
            var member = client.members[client.classes.Values.Single(type => type.name == "Bag").schema["O"]];
            var plan = new NeoWritePlan(client);
            var retainedRows = new Dictionary<(NeoValueOwnership scope, string id), string>();
            string copy = client.StageClassRetention(plan, NeoValueOwnership.Session, box.id, member, retainedRows);
            Assert.That(copy, Is.Not.EqualTo(box.id));
            var sourced = retainedRows.Where(pair => client.sessionValues[pair.Key.id].typeSource?.ValueId == box.id).ToArray();
            Assert.That(sourced, Is.Not.Empty);
            foreach (var pair in sourced)
            {
                var original = client.sessionValues[pair.Key.id];
                var retained = plan.Resolve(NeoValueOwnership.Session, pair.Value)!;
                Assert.That(retained.id, Is.Not.EqualTo(original.id));
                Assert.That(retained.typeSource?.ValueId, Is.EqualTo(copy));
                Assert.That(retained.typeSource!.Path, Is.EqualTo(original.typeSource!.Path));
            }
        }

        [Test]
        public void ReplacementCannotIgnoreAnOwnerRetainedByTheHost()
        {
            var data = NeoTestExport.ReadShared(Root + "object-slot-ownership-export.json");
            using var client = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            var probe = data.classes.Values.Single(type => type.name == "Probe");
            // After the first invocation, the host holds a second path to Store.A through Home.Parent.
            var pair = NeoMemberNSFunction.GetOrCreateStatic(client, probe.schema["HostShared"]).InvokeStatic();
            var swap = NeoMemberNSFunction.GetOrCreateStatic(client, probe.schema["HostSwap"]);
            var error = Assert.Catch(() => swap.InvokeStatic(new[] { pair }));
            StringAssert.Contains("already owned", error.ToString());
        }

        /// <summary>
        /// A publication rebuilds the dictionary's rows, so one per write makes the loop quadratic.
        /// </summary>
        [Test]
        public void WritesThroughAHeldDictionaryPublishOnce() =>
            Assert.That(PublicationsOf("GrowHeldDictionary", 51), Is.LessThan(5));

        /// <summary>
        /// Reading a list a held write moved stores the list's new owner,
        /// once, and not the growing collection that owner is in.
        /// </summary>
        [Test]
        public void ReadsOfAMovedListPublishOnce() =>
            Assert.That(PublicationsOf("ReadReleasedLists", 100), Is.LessThan(55));

        private static int PublicationsOf(string name, int result)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.ReadShared(HeldAliasExport), assumeCurrentSchema: false);
            int publications = 0;
            client.OnWritableValuesPublished += (_, _) => publications++;
            Assert.That(InvokeProbe(client, name), Is.EqualTo(result));
            return publications;
        }

        private static object? InvokeProbe(NeoClient client, string name)
        {
            var probe = client.ProjectDataForRuntime.classes.Values.Single(type => type.name == "Probe");
            return NeoMemberNSFunction.GetOrCreateStatic(client, probe.schema[name]).InvokeStatic(Array.Empty<object?>());
        }

        public static IEnumerable<TestCaseData> Cases()
        {
            foreach (var (file, export, prefix) in new[]
            {
                (Fixture, Export, "StoredTuple_"),
                (Root + "object-slot-ownership.json", ObjectSlotExport, "ObjectSlot_"),
                // SDK #556, #532 and #401: class values released or added after capture, as `neo test` stores them.
                (Root + "class-value-release-parity-fixture.json", Root + "class-value-release-parity-export.json", "ClassValueRelease_"),
                // neo-compose #2404: writable stored fields implement abstract settable properties.
                (Root + "abstract-settable-implementations-parity-fixture.json", Root + "abstract-settable-implementations-parity-export.json", "AbstractSettable_"),
                // neo-compose #2467 and #2468: interface mapping and delegate variance.
                (Root + "interface-generic-conformance-parity-fixture.json", Root + "interface-generic-conformance-parity-export.json", "InterfaceGenericConformance_"),
                // SDK #749, #752 and #757: locals and views of collections a script replaces, removes or stores twice.
                (Root + "held-collection-alias-parity-fixture.json", HeldAliasExport, "HeldCollectionAlias_"),
            })
            {
                JObject fixture = JObject.Parse(File.ReadAllText(file));
                foreach (string section in new[] { "returns", "refuses", "persists" })
                    foreach (var test in fixture[section]?.Children<JProperty>() ?? Enumerable.Empty<JProperty>())
                        yield return new TestCaseData(export, test.Name, test.Value, section == "refuses", section == "persists")
                            .SetName(prefix + test.Name);
            }
        }

        [TestCase("UntouchedNestedBoxesReplaced", 20, 1)]
        [TestCase("GrowingDictionaryCountedThroughCasts", 10300, 4)]
        public void LoopsDontPublishEachPass(string name, int expected, int expectedPublications)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.ReadShared(ObjectSlotExport), assumeCurrentSchema: false);
            int publications = 0;
            client.OnWritableValuesPublished += (_, _) => publications++;
            Assert.That(InvokeProbe(client, name), Is.EqualTo(expected));
            Assert.That(publications, Is.EqualTo(expectedPublications));
        }

        [TestCaseSource(nameof(Cases))]
        public void RunsEverySharedCase(string export, string name, JToken expected, bool refusal, bool persists)
        {
            using var initial = NeoTestSaveStack.ClientFromSchema(NeoTestExport.ReadShared(export), assumeCurrentSchema: false);
            NeoClient? reloaded = null;
            // A persists case writes and reloads inside the call, so a
            // divergence its write throws is caught like the read's.
            object? Invoke()
            {
                if (persists)
                    reloaded ??= NeoTestSaveStack.WriteAndReload(initial, name);
                NeoClient client = reloaded ?? initial;
                return InvokeProbe(client, name);
            }
            try
            {
                if (refusal)
                {
                    Exception error = Assert.Catch(() => Invoke());
                    StringAssert.Contains(expected.Value<string>(), error.ToString());
                    return;
                }
                // SDK #630. Both whole assignments store two independent copies. The CLI additionally
                // shares their live views with the original local until the current execution ends.
                if (export != Export && name is "LiveBoxes" or "LiveTyped")
                    Assert.That(Invoke(), Is.EqualTo(211), name);
                else
                    Assert.That(Invoke(), Is.EqualTo(expected.ToObject<object>()), name);
                // A function reads its locals from slots once it has run, so
                // a second run reads them another way.
                if (export == HeldAliasExport)
                {
                    InvokeProbe(initial, "Reset");
                    Assert.That(Invoke(), Is.EqualTo(expected.ToObject<object>()), name + " again");
                }
            }
            finally
            {
                reloaded?.Dispose();
            }
        }
    }
}
