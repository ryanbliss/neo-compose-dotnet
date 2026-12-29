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
    internal static class NeoSourceParityFixture
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        private static JObject Read(string fixtureFile) => NeoTestExport.ReadJson(Path.Combine(PackageRoot, fixtureFile));

        internal static IEnumerable<string> Cases(string fixtureFile) => Read(fixtureFile)["cases"]!.Values<string>()!;

        /// <summary>A client over the fixture's schema, which its other clients share: treat it as read-only.</summary>
        internal static NeoClient CreateClient(string fixtureFile, string baseExport = "sequence-generated-export.json") =>
            NeoTestSaveStack.ClientFromSchema(
                NeoTestExport.ReadShared(fixtureFile + " over " + baseExport, () => ReadProject(fixtureFile, baseExport)),
                assumeCurrentSchema: false);

        /// <summary>The fixture's schema as the caller's own copy, free to edit.</summary>
        internal static ProjectData ReadProject(string fixtureFile, string baseExport = "sequence-generated-export.json")
        {
            // The base export supplies system sequence declarations. Each fixture
            // supplies its authored types and any runtime error dependencies.
            JObject fixture = Read(fixtureFile);
            var project = (JObject)Read(baseExport).DeepClone();
            foreach (string field in new[] { "members", "classes", "constructors", "values", "interfaces", "enums" })
            {
                if (fixture[field] is JObject records)
                    ((JObject)project[field]!).Merge(records, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
            }
            return NeoTestExport.Read(project.ToString());
        }

        internal static void AssertTrueCase(string fixtureFile, string name, Action<NeoClient>? before = null, Action<NeoClient>? after = null, string baseExport = "sequence-generated-export.json")
        {
            JObject fixture = Read(fixtureFile);
            using NeoClient client = CreateClient(fixtureFile, baseExport);
            string id = ((JObject)fixture["members"]!).Properties().Single(property => (string?)property.Value["name"] == name).Name;
            before?.Invoke(client);
            object? result = NeoMemberNSFunction.GetOrCreateStatic(client, id).InvokeStatic(Array.Empty<object?>());
            Assert.That(result, Is.EqualTo(true), name);
            after?.Invoke(client);
        }
    }
}
