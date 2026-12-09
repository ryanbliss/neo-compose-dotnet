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
    /// A member or collection write through a local list, nested list, or
    /// <c>is</c> binding lands on the Save row the local holds, and an Asset
    /// row reached that way is refused. The cases are a verbatim copy of
    /// neo-compose's <c>cli/src/commands/__fixtures__/local-save-row-write-parity.json</c>;
    /// <c>cli/src/commands/local-save-row-write-parity.test.ts</c> writes the export
    /// when <c>NEO_LOCAL_SAVE_ROW_WRITE_PARITY_EXPORT</c> names this package's copy.
    /// </summary>
    public class LocalSaveRowWriteParityTests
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
            Assert.AreEqual(Fixture()["returns"]![probe]!.Value<long>(), Convert.ToInt64(InvokeProbe(client, probe)), probe);
        }

        // The written value reaches the next execution only through its stored rows.
        [TestCaseSource(nameof(Persists))]
        public void ProbePersists(string probe)
        {
            using NeoClient initial = Client();
            using NeoClient reloaded = NeoTestSaveStack.WriteAndReload(initial, probe);
            Assert.AreEqual(Fixture()["persists"]![probe]!.Value<long>(), Convert.ToInt64(InvokeProbe(reloaded, probe)), probe);
        }

        // .NET only: `neo test` sets no writability host, so TS accepts this write.
        [Test]
        public void RefusesAnAssetRowReachedThroughALocal()
        {
            using NeoClient client = Client();
            var error = Assert.Catch<NSGetterRuntimeError>(() => InvokeProbe(client, "AssetWrite"));
            StringAssert.Contains("value is Asset-owned", error!.Message);
        }

        private static NeoClient Client()
        {
            ProjectData data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "local-save-row-write-parity-export.json")));
            return NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
        }

        private static JObject Fixture() =>
            JObject.Parse(File.ReadAllText(Path.Combine(PackageRoot, "local-save-row-write-parity-fixture.json")));

        private static object? InvokeProbe(NeoClient client, string name)
        {
            Member function = client.members.Values.Single(member =>
                member is NSFunctionMember && member.name == name);
            return NeoMemberNSFunction.GetOrCreateStatic(client, function.id)
                .InvokeStatic(Array.Empty<object?>());
        }
    }
}
