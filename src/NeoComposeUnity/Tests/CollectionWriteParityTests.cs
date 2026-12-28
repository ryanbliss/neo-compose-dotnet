// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// ryanbliss/neo-compose#2786, #2616 and #2728, and #695. Writes through a
    /// getter's collection, index writes to a list that grows, values assigned
    /// to two entries, float vector division and overrides that repeat their
    /// base's body, as in the CLI fixtures.
    /// </summary>
    public class CollectionWriteParityTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        private static IEnumerable<TestCaseData> Cases()
        {
            foreach (string fixture in new[] { "getter-collection-writes-parity", "list-and-vector-writes-parity", "override-bodies-parity" })
            {
                var source = JObject.Parse(File.ReadAllText(Path.Combine(PackageRoot, fixture + "-fixture.json")));
                foreach (var probe in source["returns"]!.Children<JProperty>())
                    yield return new TestCaseData(fixture, probe.Name, probe.Value.ToObject<object>()).SetName(probe.Name);
            }
        }

        [TestCaseSource(nameof(Cases))]
        public void ProbeReturns(string fixture, string probe, object expected)
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                NeoTestExport.ReadShared(Path.Combine(PackageRoot, fixture + "-export.json")),
                assumeCurrentSchema: false);
            Member function = client.members.Values.Single(member =>
                member is NSFunctionMember && member.name == probe);
            object? actual = NeoMemberNSFunction.GetOrCreateStatic(client, function.id)
                .InvokeStatic(Array.Empty<object?>());
            Assert.That(actual, Is.EqualTo(expected));
        }
    }
}
