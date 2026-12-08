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
    /// Declared unordered List entries: the Unity half of the parity gate. The
    /// cases and their source are a verbatim copy of neo-compose's
    /// <c>cli/src/commands/__fixtures__/declared-unordered-entries.json</c>;
    /// the export is that source's <c>neo export</c>, which neo-compose's
    /// <c>cli/src/commands/declared-unordered-entries.test.ts</c> writes when
    /// <c>NEO_DECLARED_UNORDERED_PARITY_EXPORT</c> names this package's copy.
    /// </summary>
    public class DeclaredUnorderedEntriesParityTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        public static IEnumerable<string> Returns() =>
            Fixture()["returns"]!.Children<JProperty>().Select(property => property.Name);

        public static IEnumerable<string> Persists() =>
            Fixture()["persists"]!.Children<JProperty>().Select(property => property.Name);

        [TestCaseSource(nameof(Returns))]
        public void ProbeReturns(string probe)
        {
            using NeoClient client = Client();
            AssertProbe(Fixture()["returns"]![probe]!, InvokeProbe(client, probe), probe);
        }

        // The written value reaches the next execution only through its stored rows.
        [TestCaseSource(nameof(Persists))]
        public void ProbePersists(string probe)
        {
            using NeoClient initial = Client();
            using NeoClient reloaded = NeoTestSaveStack.WriteAndReload(initial, probe);
            AssertProbe(Fixture()["persists"]![probe]!, InvokeProbe(reloaded, probe), probe);
        }

        [Test]
        public void RemovedDefaultKeepsItsIdentityAcrossReloads()
        {
            for (int i = 0; i < 6; i++)
            {
                using NeoClient first = Client();
                using NeoClient reloaded = NeoTestSaveStack.WriteAndReload(first, "FieldRemove");
                Assert.AreEqual("1:2", InvokeProbe(reloaded, "FieldRemove"));
            }
        }

        private static void AssertProbe(JToken expected, object? value, string probe)
        {
            JToken actual = value is null ? JValue.CreateNull() : JToken.FromObject(value);
            if (expected.Type is JTokenType.Integer or JTokenType.Float)
                Assert.That(actual.Value<double>(), Is.EqualTo(expected.Value<double>()), probe);
            else
                Assert.That(JToken.DeepEquals(expected, actual), Is.True, $"{probe}: {actual}");
        }

        private static NeoClient Client()
        {
            ProjectData data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "declared-unordered-entries-parity-export.json")));
            return NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
        }

        private static JObject Fixture() =>
            JObject.Parse(File.ReadAllText(Path.Combine(PackageRoot, "declared-unordered-entries-parity-fixture.json")));

        private static object? InvokeProbe(NeoClient client, string name)
        {
            Member function = client.members.Values.Single(member =>
                member is NSFunctionMember && member.name == name);
            return NeoMemberNSFunction.GetOrCreateStatic(client, function.id)
                .InvokeStatic(Array.Empty<object?>());
        }
    }
}
