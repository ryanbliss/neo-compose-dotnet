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
    /// ryanbliss/neo-compose#2422, #2365. Lifted operators over nullable
    /// value types and <c>Nullable&lt;T&gt;</c>'s members, as in the CLI
    /// source fixture.
    /// </summary>
    public class NullableValueParityTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        public static IEnumerable<string> Returns() => Cases("returns");

        public static IEnumerable<string> Refuses() => Cases("refuses");

        [TestCaseSource(nameof(Returns))]
        public void ProbeReturns(string probe)
        {
            using NeoClient client = Client();
            Assert.AreEqual(Fixture()["returns"]![probe]!.ToObject<object>(), Invoke(client, probe));
        }

        [TestCaseSource(nameof(Refuses))]
        public void ProbeRefuses(string probe)
        {
            using NeoClient client = Client();
            var error = Assert.Catch<NSGetterRuntimeError>(() => Invoke(client, probe))!;
            StringAssert.Contains((string)Fixture()["refuses"]![probe]!, error.Message);
        }

        private static object? Invoke(NeoClient client, string probe)
        {
            Member function = client.members.Values.Single(member =>
                member is NSFunctionMember && member.name == probe);
            return NeoMemberNSFunction.GetOrCreateStatic(client, function.id)
                .InvokeStatic(Array.Empty<object?>());
        }

        private static IEnumerable<string> Cases(string kind)
        {
            foreach (JProperty testCase in Fixture()[kind]!.Children<JProperty>())
                yield return testCase.Name;
        }

        private static NeoClient Client() =>
            NeoTestSaveStack.ClientFromSchema(
                NeoTestExport.ReadShared(Path.Combine(PackageRoot, "nullable-value-parity-export.json")),
                assumeCurrentSchema: false);

        private static JObject Fixture() =>
            JObject.Parse(File.ReadAllText(Path.Combine(PackageRoot, "nullable-value-parity-fixture.json")));
    }
}
