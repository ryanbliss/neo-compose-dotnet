// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// neo-compose #2572. A saved field of a list element follows the element
    /// when content inserts another before it. The fixture is a copy of
    /// neo-compose's <c>list-element-identity.json</c>, and that repository's
    /// <c>list-element-identity.test.ts</c> writes the export and pins the
    /// same ids.
    /// </summary>
    public class ListElementIdentityTests
    {
        private const string Root = "Packages/com.ryanbliss.neocompose/Tests/";

        [Test]
        public void SavedDefaultsFollowTheirListElementPastAnInsert()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "list-element-identity-parity-fixture.json"));
            string export = File.ReadAllText(Root + "list-element-identity-parity-export.json");
            using NeoClient client = Open(export);
            Assert.That(Invoke(client, "Learned"), Is.EqualTo(fixture["returns"]!.Value<string>("Learned")));
            Invoke(client, "LearnWrite");
            string saved = client.SerializeSaveData();
            foreach (string id in fixture["learnedIds"]!.Values<string>())
                StringAssert.Contains($"\"{id}\"", saved);

            using NeoClient reopened = Open(InsertSecondPerk(export, fixture["perkIds"]!), saved);
            Assert.That(Invoke(reopened, "Learned"), Is.EqualTo(fixture.Value<string>("afterInsert")));
        }

        [Test]
        public void DefaultsMovedToAnotherSlotSurviveAReload([Values("Reorder", "Bench", "Promote")] string probe)
        {
            string export = File.ReadAllText(Root + "list-element-identity-parity-export.json");
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "list-element-identity-parity-fixture.json"));
            string expected = fixture["persists"]!.Value<string>(probe)!;
            using NeoClient client = Open(export);
            Invoke(client, probe + "Write");
            Assert.That(Invoke(client, probe), Is.EqualTo(expected));

            using NeoClient reopened = Open(export, client.SerializeSaveData());
            Assert.That(Invoke(reopened, probe), Is.EqualTo(expected));
        }

        [Test]
        public void ADefaultListenerFollowsItsListElementPastAnInsert()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "list-element-identity-parity-fixture.json"));
            string export = AddListener(
                File.ReadAllText(Root + "list-element-identity-parity-export.json"), fixture["listener"]!);
            using NeoClient client = Open(export);
            Invoke(client, "Practice");
            Assert.That(Invoke(client, "LastLevel"), Is.EqualTo(3));

            using NeoClient inserted = Open(InsertSecondPerk(export, fixture["perkIds"]!));
            Invoke(inserted, "Practice");
            Assert.That(Invoke(inserted, "LastLevel"), Is.EqualTo(3));
        }

        [Test]
        public void ClearingDefaultsAScriptOnlyReadDoesNotCopyThem()
        {
            string export = File.ReadAllText(Root + "list-element-identity-parity-export.json");
            Allocations(export, "ReadActive", "ClearActive");
            int read = Allocations(export, "ReadActive");
            int clear = Allocations(export, "ClearActive");
            Assert.That(read, Is.Positive);
            Assert.That(Allocations(export, "ReadActive", "ClearActive"), Is.LessThanOrEqualTo(read + clear));
        }

        private static int Allocations(string export, params string[] names)
        {
            using NeoClient client = Open(export);
            // Unity Mono does not reliably implement GetAllocatedBytesForCurrentThread.
            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            recorder.enabled = true;
            try
            {
                foreach (string name in names)
                    Invoke(client, name);
            }
            finally
            {
                recorder.enabled = false;
                recorder.CollectFromAllThreads();
            }
            return recorder.sampleBlockCount;
        }

        private static string AddListener(string export, JToken listener)
        {
            string owner = listener.Value<string>("owner")!;
            JObject project = JObject.Parse(export);
            JToken template = project["members"]![listener.Value<string>("member")!]!["defaultValue"]!;
            template["changeListeners"] = new JObject
            {
                [owner] = new JObject
                {
                    [listener.Value<string>("field")!] = new JArray
                    {
                        new JObject { ["memberId"] = listener["handler"], ["valueId"] = null },
                    },
                },
            };
            template["changeListenerEndpoints"] = new JObject { [owner] = listener["endpoint"] };
            return project.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static string InsertSecondPerk(string export, JToken perkIds)
        {
            string first = perkIds.Value<string>("first")!;
            string second = perkIds.Value<string>("second")!;
            string inserted = perkIds.Value<string>("inserted")!;
            JObject project = JObject.Parse(export);
            var perk = (JObject)project["values"]![first]!.DeepClone();
            perk["id"] = inserted;
            perk["value"] = new JObject();
            project["values"]![inserted] = perk;
            return project.ToString(Newtonsoft.Json.Formatting.None).Replace(
                $"\"{first}\",\"{second}\"",
                $"\"{first}\",\"{inserted}\",\"{second}\"");
        }

        private static NeoClient Open(string export, string? save = null) => NeoTestSaveStack.ClientFromSchema(
            NeoTestExport.Read(export),
            assumeCurrentSchema: false,
            loadedSaveContent: save);

        private static object? Invoke(NeoClient client, string name)
        {
            var probe = client.ProjectDataForRuntime.classes.Values.Single(type => type.name == "Probe");
            return NeoMemberNSFunction.GetOrCreateStatic(client, probe.schema[name]).InvokeStatic(Array.Empty<object?>());
        }
    }
}
