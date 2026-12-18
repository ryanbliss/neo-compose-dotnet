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
using W = NeoCompose.Tests.WrappedTypeParameterConstructions;

namespace NeoCompose.Tests
{
    /// <summary>
    /// A construction inside a generic class that wraps the class's own type
    /// parameter, such as <c>new Bag&lt;List&lt;T&gt;&gt;()</c> in
    /// <c>Holder&lt;T&gt;</c> (neo-compose#1423): the Unity half of the parity
    /// gate. The cases and their source are a verbatim copy of neo-compose's
    /// <c>cli/src/commands/__fixtures__/wrapped-type-parameter-constructions.json</c>;
    /// the export and generated C# are that source's <c>neo export</c>, which
    /// neo-compose's <c>cli/src/commands/wrapped-type-parameter-constructions.test.ts</c>
    /// writes when <c>NEO_WRAPPED_TYPE_PARAMETER_EXPORT</c> names this package's copy.
    /// </summary>
    public class WrappedTypeParameterConstructionsParityTests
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
            using var project = new W.TestProjectNeo(client);
            AssertProbe(Fixture()["returns"]![probe]!, InvokeProbe(client, probe), probe);
        }

        // The written value reaches the next execution only through its stored rows.
        [TestCaseSource(nameof(Persists))]
        public void ProbePersists(string probe)
        {
            using NeoClient initial = Client();
            using NeoClient reloaded = NeoTestSaveStack.WriteAndReload(initial, probe);
            using var project = new W.TestProjectNeo(reloaded);
            AssertProbe(Fixture()["persists"]![probe]!, InvokeProbe(reloaded, probe), probe);
        }

        [Test]
        public void GeneratedReturnReadsTheClosedConstruction()
        {
            using NeoClient client = Client();
            using var project = new W.TestProjectNeo(client);

            W.IReadOnlyBag<NeoList<string>> bag = W.Store.H.Make();
            Assert.That(bag, Is.TypeOf<W.Bag<NeoList<string>>>());
            Assert.That(bag.Items.Count, Is.EqualTo(0));
        }

        private static void AssertProbe(JToken expected, object? value, string probe)
        {
            JToken actual = value is null ? JValue.CreateNull() : JToken.FromObject(value);
            Assert.That(JToken.DeepEquals(expected, actual), Is.True, $"{probe}: {actual}");
        }

        private static NeoClient Client()
        {
            ProjectData data = NeoTestExport.ReadShared(Path.Combine(PackageRoot, "wrapped-type-parameter-constructions-parity-export.json"));
            return NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
        }

        private static JObject Fixture() =>
            JObject.Parse(File.ReadAllText(Path.Combine(PackageRoot, "wrapped-type-parameter-constructions-parity-fixture.json")));

        private static object? InvokeProbe(NeoClient client, string name)
        {
            Member function = client.members.Values.Single(member =>
                member is NSFunctionMember && member.name == name);
            return NeoMemberNSFunction.GetOrCreateStatic(client, function.id)
                .InvokeStatic(Array.Empty<object?>());
        }
    }
}
