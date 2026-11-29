// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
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

        /// <summary>
        /// ryanbliss/neo-compose-dotnet#531. A tuple read through First() or
        /// passed to Remove keeps its class value owned after it is removed.
        /// ryanbliss/neo-compose-dotnet#544. A tuple added to an unstored
        /// value's List&lt;object&gt; is published twice. The SDK still
        /// refuses these; remove them here once it releases.
        /// </summary>
        private static readonly HashSet<string> KnownDivergences = new()
        {
            "SetRemovedEntryReleases",
            "SetReadThenClearedReleases",
            "ListRemovedValueReleases",
            "BoxedEntryRemovedReleases",
        };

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
            using var reloaded = persists ? NeoTestSaveStack.WriteAndReload(initial, name) : null;
            NeoClient client = reloaded ?? initial;
            var probe = client.ProjectDataForRuntime.classes.Values.Single(type => type.name == "Probe");
            object? Invoke() => NeoMemberNSFunction.GetOrCreateStatic(client, probe.schema[name]).InvokeStatic(Array.Empty<object?>());
            if (KnownDivergences.Contains(name))
            {
                StringAssert.Contains("already owned", Assert.Catch(() => Invoke()).ToString(), name);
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
    }
}
