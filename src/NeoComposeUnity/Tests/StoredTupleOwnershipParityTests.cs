// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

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

        /// <summary>
        /// The box re-add cases that throw #553's error, and whether Unity
        /// also logs it. A static or constructor destination throws it
        /// directly, unlogged.
        /// </summary>
        private static readonly (string name, bool logged)[] UnbackedReadds =
        {
            ("RefuseBoxReaddStored", true),
            ("RefuseBoxReaddLocal", true),
            ("BoxReadd", true),
            ("BoxReaddToField", true),
            ("BoxReaddToStatic", false),
            ("BoxReaddToTupleField", true),
            ("BoxReaddToTupleEntry", true),
            ("BoxReaddToDictEntry", true),
            ("BoxReaddFromTupleEntry", true),
            ("BoxReaddToConstructor", false),
            ("BoxReaddWholeList", true),
            ("BoxReaddWholeDict", true),
            ("BoxReaddWholeTupleList", true),
            ("BoxReaddFieldReleases", true),
            ("BoxReaddStaticReleases", false),
            ("RefuseBoxReaddToFieldThenList", true),
            ("RefuseBoxReaddToStaticThenList", false),
            ("RefuseBoxReaddToTupleThenList", true),
            ("RefuseBoxReaddToTupleEntryThenList", true),
            ("RefuseBoxReaddToDictEntryThenList", true),
            ("RefuseBoxReaddToConstructorThenList", false),
            ("RefuseBoxReaddWholeListThenList", true),
            ("RefuseBoxReaddTwice", true),
            ("RefuseBoxReaddWholeListTwice", true),
            ("RefuseBoxReaddTuplesTwice", true),
            ("BoxReaddSlots", true),
            ("BoxReaddAfterReload", true),
            ("BoxReaddWhole", true),
        };

        /// <summary>
        /// Each case the SDK still fails, with the error it throws now, or
        /// null when it still accepts a write the CLI refuses, and whether
        /// Unity also logs that error as an exception.
        /// ryanbliss/neo-compose-dotnet#553. Storing a boxed list again after
        /// it leaves its List&lt;object&gt; entry throws "is not backed by a Neo value",
        /// in any object slot, and so does moving a List&lt;Item&gt; to another
        /// entry of its dictionary. A boxed list re-added to its
        /// List&lt;(object, int)&gt; throws "Cannot set IntMember".
        /// ryanbliss/neo-compose-dotnet#565. A class value of a let-go entry is
        /// removed when a declared-default instance's collection takes it.
        /// ReplacedFieldFreeBox is #553's "would share" refusal of a box that
        /// left its slot.
        /// A persists case's error can come from its write.
        /// Remove a case here once the SDK passes it.
        /// </summary>
        private static readonly Dictionary<string, (string? error, bool logged)> KnownDivergences = WithReleaseDivergences(new()
        {
            ["BoxReaddIntsToField"] = ("Cannot set IntMember", true),
            ["BoxReaddTuplesToField"] = ("requires a tuple value", true),
            ["BoxReaddTupleEntryInts"] = ("Cannot set IntMember", true),
            ["TypedReaddToOtherEntry"] = (Unbacked, true),
            ["ReplacedFieldFreeBox"] = ("would share", false),
        });

        private const string Unbacked = "is not backed by a Neo value";

        private static Dictionary<string, (string? error, bool logged)> WithReleaseDivergences(
            Dictionary<string, (string? error, bool logged)> divergences)
        {
            foreach (var (name, logged) in UnbackedReadds)
                divergences[name] = (Unbacked, logged);
            // #553. Storing a removed box again throws before the owner check
            // can refuse a class value that gained another owner meanwhile; a
            // boxed tuple list throws "requires a tuple value" there.
            foreach (string destination in new[] { "Field", "Static", "DictEntry", "TupleField", "TupleEntry", "ListAdd", "WholeList", "WholeDict", "WholeTupleList", "Constructor", "Local" })
            {
                bool logged = destination is not ("Static" or "Constructor");
                divergences[$"RefuseFreeBox{destination}List"] = (Unbacked, logged);
                divergences[$"RefuseFreeBox{destination}Dict"] = (Unbacked, logged);
                divergences[$"RefuseFreeBox{destination}Tuples"] = ("requires a tuple value", logged);
            }
            return divergences;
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

        public static IEnumerable<TestCaseData> Cases()
        {
            foreach (var (file, export, prefix) in new[]
            {
                (Fixture, Export, "StoredTuple_"),
                (Root + "object-slot-ownership.json", Root + "object-slot-ownership-export.json", "ObjectSlot_"),
            })
            {
                JObject fixture = JObject.Parse(File.ReadAllText(file));
                foreach (string section in new[] { "returns", "refuses", "persists" })
                    foreach (var test in fixture[section]!.Children<JProperty>())
                        yield return new TestCaseData(export, test.Name, test.Value, section == "refuses", section == "persists")
                            .SetName(prefix + test.Name);
            }
        }

        [TestCaseSource(nameof(Cases))]
        public void RunsEverySharedCase(string export, string name, JToken expected, bool refusal, bool persists)
        {
            using var initial = NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(File.ReadAllText(export)), assumeCurrentSchema: false);
            NeoClient? reloaded = null;
            // A persists case writes and reloads inside the call, so a
            // divergence its write throws is caught like the read's.
            object? Invoke()
            {
                if (persists)
                    reloaded ??= NeoTestSaveStack.WriteAndReload(initial, name);
                NeoClient client = reloaded ?? initial;
                var probe = client.ProjectDataForRuntime.classes.Values.Single(type => type.name == "Probe");
                return NeoMemberNSFunction.GetOrCreateStatic(client, probe.schema[name]).InvokeStatic(Array.Empty<object?>());
            }
            try
            {
                if (export == Export && KnownDivergences.TryGetValue(name, out var current))
                {
                    if (current.error is null)
                    {
                        Assert.That(Invoke(), Is.True, name);
                        return;
                    }
                    if (current.logged)
                        LogAssert.Expect(LogType.Exception, new Regex(Regex.Escape(current.error)));
                    StringAssert.Contains(current.error, Assert.Catch(() => Invoke()).ToString(), name);
                    return;
                }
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
            }
            finally
            {
                reloaded?.Dispose();
            }
        }
    }
}
