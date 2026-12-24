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
    /// Fields filled from constructor arguments: the Unity half of the parity
    /// gate. The cases and their source are a verbatim copy of neo-compose's
    /// <c>cli/src/commands/__fixtures__/constructor-argument-fields.json</c>;
    /// the export is that source's <c>neo export</c>, which neo-compose's
    /// <c>cli/src/commands/constructor-argument-fields.test.ts</c> writes when
    /// <c>NEO_CONSTRUCTOR_ARGUMENT_FIELDS_EXPORT</c> names this package's copy.
    /// </summary>
    public class ConstructorArgumentFieldsParityTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        public static IEnumerable<string> Persists() =>
            Fixture()["persists"]!.Children<JProperty>().Select(property => property.Name);

        [TestCaseSource(nameof(Persists))]
        public void ProbePersists(string probe)
        {
            string expected = Fixture()["persists"]![probe]!.Value<string>()!;
            string saved;
            using (NeoClient written = Client())
            {
                Invoke(written, probe + "Write");
                Assert.AreEqual(expected, Invoke(written, probe), "in the session that wrote it");
                saved = written.SerializeSaveData();
            }
            using (NeoClient reloaded = Client(saved))
            {
                Assert.AreEqual(expected, Invoke(reloaded, probe), "after a reload");
                saved = reloaded.SerializeSaveData();
            }
            using NeoClient again = Client(saved);
            Assert.AreEqual(expected, Invoke(again, probe), "after a second reload");
        }

        [TestCase("Ordered")]
        [TestCase("Loose")]
        public void AProjectThatStoresFieldAndArgumentAsOneListPersists(string crew)
        {
            // CLI 0.124.0 and earlier store one list for both.
            JObject export = JObject.Parse(File.ReadAllText(ExportPath));
            JObject values = (JObject)export["values"]!;
            string rootId = export["members"]!.Children<JProperty>()
                .Single(member => member.Value.Value<string>("name") == crew + "AddedValue")
                .Value.Value<string>("valueId")!;
            values[rootId]!["constructorArgs"]!["__arg_0__"] = values[rootId]!["value"]!["Men"];
            string json = export.ToString();
            object? expected;
            string saved;
            using (NeoClient written = Client(NeoTestExport.Read(json)))
            {
                Invoke(written, crew + "AddedWrite");
                expected = Invoke(written, crew + "Added");
                saved = written.SerializeSaveData();
            }
            using NeoClient reloaded = Client(NeoTestExport.Read(json), saved);
            Assert.AreEqual(expected, Invoke(reloaded, crew + "Added"));
        }

        private static string ExportPath =>
            Path.Combine(PackageRoot, "constructor-argument-fields-parity-export.json");

        private static NeoClient Client(string? saved = null) => Client(NeoTestExport.ReadShared(ExportPath), saved);

        private static NeoClient Client(ProjectData schema, string? saved = null) =>
            NeoTestSaveStack.ClientFromSchema(schema, assumeCurrentSchema: false, loadedSaveContent: saved);

        private static JObject Fixture() =>
            JObject.Parse(File.ReadAllText(Path.Combine(PackageRoot, "constructor-argument-fields-parity-fixture.json")));

        private static object? Invoke(NeoClient client, string name)
        {
            Member function = client.members.Values.Single(member =>
                member is NSFunctionMember && member.name == name);
            return NeoMemberNSFunction.GetOrCreateStatic(client, function.id)
                .InvokeStatic(Array.Empty<object?>());
        }
    }
}
