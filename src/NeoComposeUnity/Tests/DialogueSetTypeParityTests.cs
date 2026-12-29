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
    /// neo-compose#2527: a dialogue set reads as the <c>Set&lt;string&gt;</c> of
    /// dialogue ids the compiler types it as. The cases are a verbatim copy of
    /// neo-compose's <c>src/models/neoscript/dialogue-set-type-parity-fixture.json</c>;
    /// the export is its <c>neo export</c>, which
    /// <c>cli/src/commands/dialogue-set-type-parity.test.ts</c> writes when
    /// <c>NEO_DIALOGUE_SET_TYPE_PARITY_EXPORT</c> names this package's copy.
    /// </summary>
    public class DialogueSetTypeParityTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        public static IEnumerable<string> Returns() =>
            Fixture()["returns"]!.Children<JProperty>().Select(property => property.Name);

        [TestCaseSource(nameof(Returns))]
        public void ProbeReturns(string probe)
        {
            using NeoClient client = Client();
            Member function = client.members.Values.Single(member => member is NSFunctionMember && member.name == probe);
            object? value = NeoMemberNSFunction.GetOrCreateStatic(client, function.id).InvokeStatic(Array.Empty<object?>());
            Assert.AreEqual(Fixture()["returns"]![probe]!.ToObject<object>(), value, probe);
        }

        public static IEnumerable<TestCaseData> CallableReturns() =>
            Fixture("dialogue-set-callable-fixture.json")["returns"]!.Children<JProperty>()
                .Select(property => new TestCaseData(property.Name, property.Value.ToObject<object>()));

        [TestCaseSource(nameof(CallableReturns))]
        public void DialogueSetCallableReturnsItsElements(string method, object expected)
        {
            ProjectData data = NeoTestExport.ReadShared(Path.Combine(PackageRoot, "dialogue-set-callable-export.json"));
            using var client = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            var probe = data.classes.Values.Single(type => type.name == "Probe");
            Assert.That(NeoMemberNSFunction.GetOrCreateStatic(client, probe.schema[method]).InvokeStatic(), Is.EqualTo(expected));
        }

        private static NeoClient Client()
        {
            ProjectData data = NeoTestExport.ReadShared(Path.Combine(PackageRoot, "dialogue-set-type-parity-export.json"));
            return NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false,
                localization: NeoTestExport.Localization(data, Path.Combine(PackageRoot, "dialogue-set-type-parity-export.locale.json")));
        }

        private static JObject Fixture(string fileName = "dialogue-set-type-parity-fixture.json") =>
            NeoTestExport.ReadJson(Path.Combine(PackageRoot, fileName));
    }
}
