// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NeoCompose.Runtime;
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
        /// ryanbliss/neo-compose-dotnet#543. A class value can't be stored in an
        /// object field.
        /// ryanbliss/neo-compose-dotnet#531. A tuple read through First() or
        /// passed to Remove keeps its class value owned after it is removed.
        /// ryanbliss/neo-compose-dotnet#544. A tuple added to an unstored
        /// value's List&lt;object&gt; is published twice.
        /// ryanbliss/neo-compose-dotnet#546. So is a collection added to an
        /// unstored value's List&lt;object&gt; or Dictionary&lt;string, object&gt;.
        /// ryanbliss/neo-compose-dotnet#547. A class value in a boxed
        /// dictionary or boxed (List&lt;T&gt;, int) can be placed in a second owner.
        /// ryanbliss/neo-compose-dotnet#549. Releasing a boxed list of class
        /// tuples throws "typeSource names missing row".
        /// ryanbliss/neo-compose-dotnet#550. A box in a removed
        /// List&lt;(object, int)&gt; entry keeps its class values owned.
        /// ryanbliss/neo-compose-dotnet#553. Storing a boxed list again after
        /// it leaves its List&lt;object&gt; entry throws "is not backed by a Neo value",
        /// in any object slot, and so does moving a List&lt;Item&gt; to another
        /// entry of its dictionary. A boxed list re-added to its
        /// List&lt;(object, int)&gt; throws "Cannot set IntMember".
        /// ryanbliss/neo-compose-dotnet#554. A whole assignment that lists one
        /// local List&lt;Item&gt; twice stores its class value in two rows.
        /// ryanbliss/neo-compose-dotnet#555. Boxing a collection that lists one
        /// inner list twice is refused "would share".
        /// ryanbliss/neo-compose-dotnet#556. Replacing a static or a list entry
        /// keeps the class values its old instance held owned. After a reload
        /// a replaced list or dictionary entry still owns them, also when it
        /// held them in a plain List&lt;Item&gt;.
        /// ReplacedFieldFreeBox is #553's "would share" refusal of a box that
        /// left its slot. RefuseRemovedEntryTupleEntry is accepted because the
        /// SDK copies a removed entry's graph when it is placed again, where
        /// the CLI keeps the entry owning it (#547).
        /// A persists case's error can come from its write.
        /// Remove a case here once the SDK passes it.
        /// </summary>
        private static readonly Dictionary<string, (string? error, bool logged)> KnownDivergences = WithReleaseDivergences(new()
        {
            ["SetRemovedEntryReleases"] = ("already owned", false),
            ["SetReadThenClearedReleases"] = ("already owned", false),
            ["ListRemovedValueReleases"] = ("already owned", false),
            ["BoxedEntryRemovedReleases"] = ("already owned", false),
            ["BoxedEntryAliasesLocalList"] = (DuplicateRow, true),
            ["RefuseBoxedListEntryThenList"] = (DuplicateRow, true),
            ["RefuseBoxedDictListEntryThenList"] = (DuplicateRow, true),
            ["RefuseMxObjDictThenList"] = (null, false),
            ["RefuseMxObjListInTupleThenList"] = (null, false),
            ["RefuseMxStoredObjDictThenList"] = (null, false),
            ["RefuseMxStoredObjListInTupleThenList"] = (null, false),
            ["RefuseBoxReaddLocal"] = (DuplicateRow, true),
            ["BoxReaddToFieldLocal"] = (DuplicateRow, true),
            ["BoxReaddIntsToField"] = ("Cannot set IntMember", true),
            ["BoxReaddTuplesToField"] = ("requires a tuple value", true),
            ["BoxReaddTupleEntryInts"] = ("Cannot set IntMember", true),
            ["TypedReaddToOtherEntry"] = (Unbacked, true),
            ["RefuseDupClassList"] = (null, false),
            ["DupBoxedField"] = ("would share", false),
            ["ReplacedFieldBoxedItem"] = ("takes a payload from", true),
            ["NulledFieldSiblingBoxedItem"] = ("takes a payload from", true),
            ["ReplacedStaticTupleEntry"] = ("already owned", false),
            ["ReplacedEntryTupleEntry"] = ("already owned", false),
            ["ReloadReplacedEntryTuple"] = ("already owned", false),
            ["ReloadReplacedDefaultListEntry"] = ("already owned", false),
            ["ReloadReplacedDefaultDictEntry"] = ("already owned", false),
            ["ReplacedFieldFreeBox"] = ("would share", false),
            ["RefuseRemovedEntryTupleEntry"] = (null, false),
        });

        private const string DuplicateRow = "An item with the same key has already been added";
        private const string MissingTypeSource = "typeSource names missing row";
        private const string Unbacked = "is not backed by a Neo value";

        /// <summary>
        /// The <c>Rel*</c> cases release a box's class values through the
        /// slot that holds it. Their local forms hit #546; #549 and #550 name
        /// the stored ones.
        /// </summary>
        private static Dictionary<string, (string? error, bool logged)> WithReleaseDivergences(
            Dictionary<string, (string? error, bool logged)> divergences)
        {
            string[] payloads = { "List", "TupleList", "Dict" };
            foreach (string shape in new[] { "OLRemoveAt", "OLClear", "OLAssign", "ORRewrite", "ORRemoveAt", "ORClear", "ODRemove", "ODClear", "ODAssign" })
                foreach (string payload in payloads)
                    divergences[$"Rel{shape}{payload}Local"] = (DuplicateRow, true);
            foreach (string shape in new[] { "OLAssign", "ORRemoveAt", "ORClear", "ODAssign" })
                foreach (string suffix in new[] { "Stored", "" })
                    divergences[$"Rel{shape}TupleList{suffix}"] = (MissingTypeSource, false);
            foreach (string shape in new[] { "ORRemoveAt", "ORClear" })
                foreach (string payload in new[] { "List", "Dict" })
                    foreach (string suffix in new[] { "Stored", "" })
                        divergences[$"Rel{shape}{payload}{suffix}"] = ("already owned", false);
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
            // #546. Adding a boxed collection to a local List<(object, int)> or
            // Dictionary<string, (object, int)> throws its error.
            foreach (string shape in new[] { "EntrySelf", "EntryItem", "Dict" })
                foreach (string payload in new[] { "List", "Dict", "Items", "Tuples" })
                    divergences[$"BoxKeep{shape}{payload}Local"] = (DuplicateRow, true);
            return divergences;
        }

        public static IEnumerable<TestCaseData> Cases()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Fixture));
            foreach (string section in new[] { "returns", "refuses", "persists" })
                foreach (var test in fixture[section]!.Children<JProperty>())
                    yield return new TestCaseData(test.Name, test.Value, section == "refuses", section == "persists").SetName("StoredTuple_" + test.Name);
        }

        [TestCaseSource(nameof(Cases))]
        public void RunsEverySharedCase(string name, JToken expected, bool refusal, bool persists)
        {
            using var initial = NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(File.ReadAllText(Export)), assumeCurrentSchema: false);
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
                if (KnownDivergences.TryGetValue(name, out var current))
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
                Assert.That(Invoke(), Is.EqualTo(expected.Value<bool>()), name);
            }
            finally
            {
                reloaded?.Dispose();
            }
        }
    }
}
