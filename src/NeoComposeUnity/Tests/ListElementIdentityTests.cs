// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// neo-compose #2572 and #3397. A saved field of a list element follows the
    /// element through every edit to its list. The fixture is a copy of
    /// neo-compose's <c>list-element-identity.json</c>, and that repository's
    /// <c>list-element-identity.test.ts</c> writes the export and pins the
    /// same ids. <c>listener-below-list-element.json</c> is shared the same way.
    /// </summary>
    public class ListElementIdentityTests
    {
        private const string Root = "Packages/com.ryanbliss.neocompose/Tests/";

        [Test]
        public void SavedDefaultsFollowTheirListElementThroughEditsToItsList()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "list-element-identity-parity-fixture.json"));
            string export = File.ReadAllText(Root + "list-element-identity-parity-export.json");
            using NeoClient client = Open(export);
            Assert.That(Invoke(client, "Learned"), Is.EqualTo(fixture["returns"]!.Value<string>("Learned")));
            Invoke(client, "LearnWrite");
            string saved = client.SerializeSaveData();
            foreach (string perk in new[] { "first", "second" })
                foreach (string id in fixture["learnedIds"]![perk]!.Values<string>())
                    StringAssert.Contains($"\"{id}\"", saved);

            foreach (JToken edit in fixture["edits"]!)
            {
                using NeoClient reopened = Open(WithPerks(export, fixture["perkIds"]!, edit["order"]!), saved);
                Assert.That(Invoke(reopened, "Learned"), Is.EqualTo(edit.Value<string>("reads")), edit.Value<string>("name"));
            }
        }

        [Test]
        public void StoredCopiesKeepTheIdsTheyWereStoredWith()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "list-element-identity-parity-fixture.json"));
            JToken copies = fixture["storedCopies"]!;
            JObject project = JObject.Parse(File.ReadAllText(Root + "list-element-identity-parity-export.json"));
            var values = (JObject)project["values"]!;
            JToken owner = values[copies.Value<string>("owner")!]!;
            owner["value"] = copies["value"];
            foreach (JProperty stored in ((JObject)copies["rows"]!).Properties())
            {
                var row = (JObject)stored.Value.DeepClone();
                row["id"] = stored.Name;
                foreach (string key in new[] { "projectId", "createdAt", "updatedAt" })
                    row[key] = owner[key];
                values[stored.Name] = row;
            }
            string export = project.ToString(Newtonsoft.Json.Formatting.None);

            using NeoClient client = Open(export);
            Assert.That(Invoke(client, "Learned"), Is.EqualTo(copies.Value<string>("reads")));
            Invoke(client, "LearnWrite");
            string saved = client.SerializeSaveData();
            foreach (string perk in new[] { "first", "second" })
                foreach (string id in copies["learnedIds"]![perk]!.Values<string>())
                    StringAssert.Contains($"\"{id}\"", saved);
            // The stored level's place would otherwise derive this id.
            StringAssert.DoesNotContain(fixture["learnedIds"]!["first"]![2]!.Value<string>()!, saved);

            using NeoClient reopened = Open(export, saved);
            Assert.That(Invoke(reopened, "Learned"), Is.EqualTo(fixture["persists"]!.Value<string>("Learn")));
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
        public void ADefaultListenerFollowsItsListElementThroughEditsToItsList()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "list-element-identity-parity-fixture.json"));
            string export = AddListener(
                File.ReadAllText(Root + "list-element-identity-parity-export.json"), fixture["listener"]!);
            using NeoClient client = Open(export);
            Invoke(client, "Practice");
            Assert.That(Invoke(client, "LastLevel"), Is.EqualTo(3));

            foreach (JToken edit in fixture["edits"]!)
            {
                using NeoClient edited = Open(WithPerks(export, fixture["perkIds"]!, edit["order"]!));
                Invoke(edited, "Practice");
                // Practice writes to the last perk, and only the second has a listener.
                bool heard = edit["order"]!.Last!.Value<string>() == "second";
                Assert.That(Invoke(edited, "LastLevel"), Is.EqualTo(heard ? 3 : 0), edit.Value<string>("name"));
            }
        }

        [Test]
        public void ADefaultListenerKeepsItsOwnRowBelowAnEntryWithNoSource()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "listener-below-list-element-parity-fixture.json"));
            string export = File.ReadAllText(Root + "listener-below-list-element-parity-export.json");
            foreach (JToken listener in fixture["listeners"]!)
                export = AddListener(export, listener);
            using NeoClient client = Open(export);
            Invoke(client, "Write");
            Assert.That(Invoke(client, "ReadLog"), Is.EqualTo(fixture.Value<string>("log")));
        }

        [Test]
        public void ValuesSavedOnRowsAConstructorClonesSurviveAReload()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "listener-below-list-element-parity-fixture.json"));
            string export = File.ReadAllText(Root + "listener-below-list-element-parity-export.json");
            using NeoClient client = Open(export);
            Invoke(client, "CloneWrite");
            string saved = client.SerializeSaveData();
            foreach (JProperty place in ((JObject)fixture["cloneIds"]!).Properties())
                StringAssert.Contains($"\"{place.Value.Value<string>()}\"", saved, place.Name);

            using NeoClient reopened = Open(export, saved);
            Assert.That(Invoke(reopened, "Clone"), Is.EqualTo(fixture["persists"]!.Value<string>("Clone")));
        }

        [Test]
        public void ValuesSavedOnAnArgumentAndItsCloneSurviveAReload()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "cloned-argument-identity-parity-fixture.json"));
            string export = File.ReadAllText(Root + "cloned-argument-identity-parity-export.json");
            foreach (JProperty probe in ((JObject)fixture["persists"]!).Properties())
            {
                using NeoClient client = Open(export);
                Invoke(client, probe.Name + "Write");
                using NeoClient reopened = Open(export, client.SerializeSaveData());
                Assert.That(Invoke(reopened, probe.Name), Is.EqualTo(probe.Value.Value<string>()), probe.Name);
            }
        }

        [Test]
        public void ClearingAFieldThatHoldsAnArgumentKeepsItsClone()
        {
            string export = File.ReadAllText(Root + "cloned-argument-identity-parity-export.json");
            using NeoClient client = Open(export);
            NeoGeneratedTypesSupport.StaticBinding(
                client, client.members.Values.Single(member => member.name == "E").id, NeoValueOwnership.Save)
                .GetRequiredNode<NeoMemberClassWritable>().SetSerializedValue("Kept", null);
            using NeoClient reopened = Open(export, client.SerializeSaveData());
            Assert.That(Invoke(reopened, "Nulled"), Is.EqualTo("0 1"));
        }

        [Test]
        public void AnArgumentAndItsCloneHaveTheWebsIds()
        {
            JObject fixture = JObject.Parse(File.ReadAllText(Root + "cloned-argument-identity-parity-fixture.json"));
            JObject export = JObject.Parse(File.ReadAllText(Root + "cloned-argument-identity-parity-export.json"));
            AssertIds();
            // An edit stores the default that Part.Copy clones.
            string part = fixture["ids"]!["Part"]!.Value<string>("Kept.Rank")!;
            JToken stored = export["values"]![fixture["ids"]!["Tagged"]!.Value<string>("Kept")!]!.DeepClone();
            stored["id"] = part;
            export["values"]![part] = stored;
            AssertIds();

            void AssertIds()
            {
                using NeoClient client = Open(export.ToString(Newtonsoft.Json.Formatting.None));
                ProjectData project = client.ProjectDataForRuntime;
                foreach (JProperty pair in ((JObject)fixture["ids"]!).Properties())
                {
                    string classId = project.classes.Values.Single(type => type.name == pair.Name).id;
                    string root = project.values.Values.First(row => row is ObjectMemberValue instance && instance.classId == classId).id;
                    foreach (JProperty place in ((JObject)pair.Value).Properties())
                        Assert.That(
                            place.Name.Split('.').Aggregate(root, (owner, key) => ChildId(client, owner, key)),
                            Is.EqualTo(place.Value.Value<string>()), place.Path);
                }
            }

            static string ChildId(NeoClient client, string owner, string key)
            {
                switch (client.ResolveValueRow(owner))
                {
                    case ArrayMemberValue list:
                        return list.value![int.Parse(key)];
                    case ObjectMemberValue row when row.value!.TryGetValue(key, out string? stored):
                        return stored;
                    default:
                        Assert.IsTrue(client.TryGetVirtualClassChildValueId(owner, key, out string? child), $"{owner}.{key}");
                        return child!;
                }
            }
        }

        // The web names an overridden field by its default too.
        [Test]
        public void AFieldAVariantOverridesKeepsItsDefaultsId()
        {
            const string placed = "7d0f1c5e-6a55-4d4c-9f0b-1d1b5d1f3a01";
            const string size = "b1c5f0f4-6d0e-4c39-8f43-0a4e5f1c2d02";
            JObject project = JObject.Parse(File.ReadAllText(Root + "VariantSwapInPlace/variant-swap.json"));
            JToken Named(string records, string name) =>
                project[records]!.Children<JProperty>().Select(entry => entry.Value).First(record => record.Value<string>("name") == name);
            var values = (JObject)project["values"]!;
            JToken machine = Named("classes", "Machine");
            Named("members", "Collider")["defaultValue"]!["value"]!["Size"] = size;
            values[size] = StoredRow(size, project, new JObject { ["x"] = 1, ["y"] = 1 });
            JObject instance = StoredRow(placed, project, new JObject());
            instance["classId"] = machine["id"];
            instance["instanceConstructorId"] = machine["requiredConstructorId"];
            instance["constructorArgs"] = new JObject { ["__arg_0__"] = Named("members", "Machine")["valueId"] };
            values[placed] = instance;
            var slot = (JObject)Named("members", "Machine").DeepClone();
            slot["id"] = slot["name"] = "Placed";
            slot["classId"] = machine["id"];
            slot["valueId"] = placed;
            project["members"]!["Placed"] = slot;
            Named("classes", "Items")["schema"]!["Placed"] = "Placed";

            string expected = NeoClient.VirtualValueId(placed, size);
            Assert.That(ColliderSize(), Is.EqualTo((expected, 1d)));
            instance["instanceVariantId"] = Named("variants", "Built")["id"];
            Assert.That(ColliderSize(), Is.EqualTo((expected, 0.875d)));

            (string? id, double x) ColliderSize()
            {
                using NeoClient client = Open(project.ToString(Newtonsoft.Json.Formatting.None));
                Assert.IsTrue(client.TryGetVirtualClassChildValueId(placed, "Collider", out string? collider));
                Assert.IsTrue(client.TryGetVirtualClassChildValueId(collider!, "Size", out string? id));
                return (id, ((Vector2MemberValue)client.ResolveValueRow(id!)!).value!.x);
            }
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

        private static JObject StoredRow(string id, JObject project, JToken value) => new()
        {
            ["id"] = id,
            ["projectId"] = project["project"]!["id"],
            ["createdAt"] = 1,
            ["updatedAt"] = 1,
            ["value"] = value,
        };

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

        private static string WithPerks(string export, JToken perkIds, JToken order)
        {
            string first = perkIds.Value<string>("first")!;
            string second = perkIds.Value<string>("second")!;
            string inserted = perkIds.Value<string>("inserted")!;
            JObject project = JObject.Parse(export);
            var perk = (JObject)project["values"]![first]!.DeepClone();
            perk["id"] = inserted;
            perk["value"] = new JObject();
            project["values"]![inserted] = perk;
            string authored = $"\"{first}\",\"{second}\"";
            string json = project.ToString(Newtonsoft.Json.Formatting.None);
            StringAssert.Contains(authored, json);
            return json.Replace(authored, string.Join(",", order.Select(name => $"\"{perkIds.Value<string>(name.Value<string>()!)}\"")));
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
