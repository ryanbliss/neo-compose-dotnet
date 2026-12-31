// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// An object authored in one grid that a save places in another. Its class
    /// defaults have no stored link from its row, so the save's rows for them
    /// belong to it only through its replay. Every load here is a cold start: a
    /// fresh <see cref="ProjectData"/> that no earlier client loaded grids into.
    /// </summary>
    public partial class NeoValuePartitionTests
    {
        private const string CaveListValueId = "cave-tiles";

        /// <summary>The partition stamps a save holds for the rows its walker owns.</summary>
        public enum Stamps
        {
            Current,

            /// <summary>The grid the walker left, as 0.110.3 saved a moved object's rows.</summary>
            Left,

            /// <summary>None, as 0.110.3 saved a spawned object's rows and a script's writes.</summary>
            Missing,
        }

        [Test]
        public void MovedObject_LoadsInEveryGridOrder(
            [Values] NeoListKind parts, [Values("town", "cave", "town,cave", "cave,town")] string loads, [Values] Stamps stamps)
        {
            using NeoClient again = ColdStart(parts, Restamp(Travelled(parts), stamps));

            Load(again, loads);
            if (loads == "town")
            {
                CollectionAssert.AreEqual(new[] { "floor-1" }, again.GetUnorderedListEntryIds(TilesListValueId));
                again.LoadValuePartition(CavePartitionKey);
            }
            AssertWalker(again, CaveListValueId);
        }

        [Test]
        public void MovedObject_StampsWhatItOwnsWithItsGrid([Values] NeoListKind parts)
        {
            string save = Travelled(parts);
            using (NeoClient client = ColdStart(parts, save))
            {
                client.LoadValuePartition(CavePartitionKey);
                // A script's first write over a default is a bare row at the default's id.
                string enabledId = TileNode(client, "badge", NeoValueOwnership.Save).Get<NeoMemberBoolWritable>("Enabled").value!.id;
                client.SetSaveValue(new BoolMemberValue { id = enabledId, value = false });
                save = client.SerializeSaveData();
                Assert.IsTrue(SavedRows(save).ContainsKey(enabledId));
            }
            JObject rows = SavedRows(save);
            foreach (JProperty row in OwnedRows(rows))
                Assert.AreEqual(CavePartitionKey, (string?)row.Value["mapKey"], row.Name);
            CollectionAssert.IsSubsetOf(new[] { "walker", "part", "badge" }, OwnedRows(rows).Select(row => row.Name));
        }

        /// <summary>Each stop saves, cold starts and travels on. The first save can hold the stamps of an earlier release.</summary>
        [Test]
        public void MovedObject_TravelsOnAfterEachColdStart([Values] NeoListKind parts, [Values] Stamps stamps)
        {
            string save = Restamp(Travelled(parts), stamps);
            for (int trip = 0; trip < 3; trip++)
            {
                bool home = trip % 2 == 0;
                string expected = home ? WorldPartitionKey : CavePartitionKey;
                using (NeoClient client = ColdStart(parts, save))
                {
                    Load(client, "town,cave");
                    Travel(client, home ? CaveListValueId : TilesListValueId, home ? TilesListValueId : CaveListValueId);
                    // A field first written after the trip joins the object's new grid.
                    SetEnabled(client, "walker", home);
                    save = client.SerializeSaveData();
                }
                foreach (JProperty row in OwnedRows(SavedRows(save)))
                    Assert.AreEqual(expected, (string?)row.Value["mapKey"], $"trip {trip}: {row.Name}");
                using NeoClient again = ColdStart(parts, save);
                Load(again, home ? "town" : "cave");
                AssertWalker(again, home ? TilesListValueId : CaveListValueId, enabled: home);
            }
        }

        /// <summary>
        /// Neither a save nor a collection drops rows while a grid is unloaded,
        /// whichever stamp each one has.
        /// </summary>
        [Test]
        public void SavingBeforeEveryGridLoads_KeepsTheObjectsRows(
            [Values] NeoListKind parts, [Values("town", "cave")] string loads, [Values] Stamps stamps, [Values] Stamps rowStamps)
        {
            string travelled = Travelled(parts);
            foreach (JProperty row in OwnedRows(SavedRows(travelled)).Where(row => row.Name != "walker"))
            {
                string save = Restamp(travelled, stamps, row.Name, rowStamps);
                using (NeoClient client = ColdStart(parts, save))
                {
                    Load(client, loads);
                    Assert.AreEqual(0, client.RunGarbageCollector(), row.Name);
                    save = client.SerializeSaveData();
                }
                using NeoClient again = ColdStart(parts, save);
                Load(again, "town,cave");
                AssertWalker(again, CaveListValueId);
            }
        }

        [Test]
        public void SpawnedObject_StampsWhatItOwnsWithItsGrid([Values] NeoListKind parts)
        {
            string save;
            using (NeoClient client = ColdStart(parts, null))
            {
                client.LoadValuePartition(CavePartitionKey);
                client.SetWritableValue(NeoValueOwnership.Session, Walker("spawned"));
                AddPart(client, "spawned", "part", NeoValueOwnership.Session);
                AddPart(client, "part", "badge", NeoValueOwnership.Session);
                List(client, "tile-layer-link-tiles-member", CaveListValueId, NeoValueOwnership.Save)
                    .AddSerialized(NeoValueWritePayload.FromValueReference("spawned"));
                save = client.SerializeSaveData();
            }
            foreach (JProperty row in OwnedRows(SavedRows(save)))
                Assert.AreEqual(CavePartitionKey, (string?)row.Value["mapKey"], row.Name);
            using NeoClient again = ColdStart(parts, save);
            Load(again, "town,cave");
            AssertParts(again, "spawned");
        }

        /// <summary>
        /// Constructions outside every grid can load both grids during the
        /// first replay. The walker's new list is a default of the cave's
        /// house, so the walker waits in that replay for the house.
        /// </summary>
        [Test]
        public void GridsThatLoadInOneReplay_ConstructAMovedObjectOnce([Values] bool moved, [Values] Stamps stamps)
        {
            string save = Saved(NeoListKind.Unordered, client =>
            {
                Load(client, "town,cave");
                AddPart(client, "walker", "part");
                AddPart(client, "part", "badge");
                SetEnabled(client, "walker", false);
                if (moved)
                    Travel(client, TilesListValueId, HouseList(client));
            });

            using NeoClient again = ColdStart(NeoListKind.Unordered, Restamp(save, stamps), data =>
            {
                PlaceMarker(data, "floor-1");
                data.values["cave-marker"] = Constructed("cave-marker", "marker-class", "cave-floor");
                AddRootMember(data, new ClassMember
                {
                    id = "cave-marker-member",
                    name = "CaveMarker",
                    kind = MemberKind.Class,
                    DeclaredClassId = "marker-class",
                });
                ((ObjectMemberValue)data.values["root-assets-value"]).value!["CaveMarker"] = "cave-marker";
            });

            CollectionAssert.AreEquivalent(new[] { WorldPartitionKey, CavePartitionKey }, again.LoadedValuePartitions);
            AssertWalker(again, moved ? HouseList(again) : TilesListValueId);
        }

        [Test]
        public void MovedObject_ArrivesThroughLiveContent([Values] NeoListKind parts, [Values("", "town", "cave", "town,cave")] string loads, [Values] Stamps stamps)
        {
            string save = Travelled(parts);
            using NeoClient client = ColdStart(parts, null);
            Load(client, loads);

            client.ApplyExternalSaveContent(Restamp(save, stamps));

            Load(client, "town,cave");
            AssertWalker(client, CaveListValueId);
        }

        /// <summary>With no row of its own in the save, the walker is known only to its grid.</summary>
        [Test]
        public void ObjectThatStaysInItsGrid_Loads([Values] NeoListKind parts, [Values] bool walkerSaved, [Values] Stamps stamps)
        {
            string save;
            using (NeoClient client = ColdStart(parts, null))
            {
                client.LoadValuePartition(WorldPartitionKey);
                AddPart(client, "walker", "part");
                AddPart(client, "part", "badge");
                SetEnabled(client, "walker", false);
                if (walkerSaved)
                    client.EnsureWritableShadow(NeoValueOwnership.Save, "walker");
                save = client.SerializeSaveData();
            }
            Assert.AreEqual(walkerSaved, SavedRows(save).ContainsKey("walker"));
            using NeoClient again = ColdStart(parts, Restamp(save, stamps));
            Load(again, "cave,town");
            AssertWalker(again, TilesListValueId);
        }

        /// <summary>A recipe no object owns still fails, though another object waits for its grid.</summary>
        [Test]
        public void UnownedRecipe_StillFailsToLoad(
            [Values] bool objectAwaitsGrid,
            [Values("lost", "abcdefghijklmn5", "zzzzzzzz-zzzz-5zzz-8zzz-zzzzzzzzzzzz", "00000000-0000-5000-0000-000000000000")] string lostId)
        {
            JObject save = JObject.Parse(objectAwaitsGrid ? Travelled(NeoListKind.Ordered) : Saved(NeoListKind.Ordered, _ =>
            {
            }));
            JObject lost = JObject.FromObject(Part(lostId));
            lost["createdAt"] = 1;
            lost["updatedAt"] = 1;
            ((JObject)save["values"]!)[lostId] = lost;

            var error = Assert.Throws<InvalidOperationException>(() => ColdStart(NeoListKind.Ordered, save.ToString()));
            StringAssert.Contains($"'{lostId}' is not reachable", error!.Message);
        }

        /// <summary>A recipe that only an unloaded grid's object could own fails once every grid has loaded without one.</summary>
        [Test]
        public void RecipeWhoseOwnerNeverLoads_FailsWithTheLastGrid()
        {
            JObject save = JObject.Parse(Restamp(Travelled(NeoListKind.Ordered), Stamps.Left));
            var values = (JObject)save["values"]!;
            values["lost"] = values["part"]!.DeepClone();
            values["lost"]!["id"] = "lost";
            string slot = NeoClient.VirtualValueId("gone", "slot");
            values[slot] = new JObject
            {
                ["id"] = slot,
                ["createdAt"] = 1,
                ["updatedAt"] = 1,
                ["mapKey"] = WorldPartitionKey,
                ["value"] = new JArray("lost"),
            };
            using NeoClient client = ColdStart(NeoListKind.Ordered, save.ToString());
            client.LoadValuePartition(WorldPartitionKey);

            var error = Assert.Throws<InvalidOperationException>(() => client.LoadValuePartition(CavePartitionKey));
            StringAssert.Contains("'lost' is not reachable", error!.Message);
            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
        }

        // The walker is authored in town, and a house of the same class in the
        // cave. Their Enabled and Parts are defaults, and each part's
        // constructor turns Enabled off.
        private static NeoClient ColdStart(NeoListKind parts, string? save, Action<ProjectData>? configure = null)
        {
            JObject walker = PartitionRow("walker", "walker-class", new JObject(), TilesListValueId);
            JObject house = PartitionRow("house", "walker-class", new JObject(), CaveListValueId);
            foreach (JObject row in new[] { walker, house })
            {
                row["instanceConstructorId"] = null;
                row["constructorArgs"] = new JObject();
            }
            ProjectData data = BuildPartitionedProjectData(withCave: true,
                townRows: new List<JObject> { walker },
                caveRows: new List<JObject> { house, PartitionRow("cave-floor", TileClassId, new JObject(), CaveListValueId) });
            SaveTiles(data);
            data.classes["root-class"].schema["Areas"] = "areas-member";
            ((ObjectMemberValue)data.values["root-assets-value"]).value!["Areas"] = "areas";
            foreach (string classId in new[] { "walker-class", "part-class" })
                data.classes[classId] = new NeoSchemaClass
                {
                    id = classId,
                    projectId = "project-a",
                    name = classId,
                    extendsClassId = TileClassId,
                    schema = new Dictionary<string, string> { ["Parts"] = "parts-member" },
                };
            data.members["parts-member"] = new ListMember
            {
                id = "parts-member",
                projectId = "project-a",
                name = "Parts",
                kind = MemberKind.List,
                entryMemberId = "part-member",
                Requirement = NeoMemberRequirementKind.Required,
                ListKind = parts,
                defaultValue = new ArrayMemberValueBase { value = Array.Empty<string>() },
            };
            data.members["part-member"] = new ClassMember
            {
                id = "part-member",
                projectId = "project-a",
                name = "Part",
                kind = MemberKind.Class,
                DeclaredClassId = TileClassId,
            };
            AddConstructor(data, "part-class", TargetArgument(TileClassId), new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true }, value = false },
            });
            configure?.Invoke(data);
            return NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: save);
        }

        private static ObjectMemberValue Walker(string id) => new()
        {
            id = id,
            classId = "walker-class",
            value = new Dictionary<string, string>(),
            instanceConstructorId = null,
            constructorArgs = new Dictionary<string, JToken?>(),
        };

        private static ObjectMemberValue Part(string id) => Constructed(id, "part-class", "floor-tile");

        private static string HouseList(NeoClient client) =>
            TileNode(client, "house", NeoValueOwnership.Save).Get<NeoMemberList>("Parts").value!.id;

        private static string Saved(NeoListKind parts, Action<NeoClient> play)
        {
            using NeoClient client = ColdStart(parts, null);
            play(client);
            return client.SerializeSaveData();
        }

        /// <summary>A save whose walker gained nested parts in town, then moved to the cave.</summary>
        private static string Travelled(NeoListKind parts) => Saved(parts, client =>
        {
            Load(client, "town,cave");
            AddPart(client, "walker", "part");
            AddPart(client, "part", "badge");
            SetEnabled(client, "walker", false);
            Travel(client, TilesListValueId, CaveListValueId);
        });

        private static void Load(NeoClient client, string grids)
        {
            foreach (string grid in grids.Split(',', StringSplitOptions.RemoveEmptyEntries))
                client.LoadValuePartition(NeoClient.MakeWorldPartitionKey(grid + "-grid"));
        }

        /// <summary>Moves the walker as a script does: what it removes from one layer it adds to the next.</summary>
        private static void Travel(NeoClient client, string from, string to)
        {
            client.EnsureWritableShadow(NeoValueOwnership.Save, "walker");
            var walker = (ObjectMemberValue)client.saveValues["walker"];
            Assert.AreEqual(from, walker.containerId);
            client.SetSaveValue(walker.WithContainer(MemberValue.NoContainer));
            List(client, "tile-layer-link-tiles-member", to, NeoValueOwnership.Save)
                .AddSerialized(NeoValueWritePayload.FromValueReference("walker"));
        }

        private static NeoMemberListWritable List(NeoClient client, string memberId, string valueId, NeoValueOwnership ownership) =>
            (NeoMemberListWritable)NeoMember.CreateWritable(client, client.members[memberId], valueId, ownership);

        private static NeoMemberClassWritable TileNode(NeoClient client, string valueId, NeoValueOwnership ownership) =>
            (NeoMemberClassWritable)NeoMember.CreateWritable(
                client, client.members["tile-layer-link-tile-entry-member"], valueId, ownership);

        private static void AddPart(NeoClient client, string ownerId, string partId, NeoValueOwnership ownership = NeoValueOwnership.Save)
        {
            client.SetWritableValue(NeoValueOwnership.Session, Part(partId));
            TileNode(client, ownerId, ownership).Get<NeoMemberListWritable>("Parts")
                .AddSerialized(NeoValueWritePayload.FromValueReference(partId));
        }

        private static void SetEnabled(NeoClient client, string valueId, bool enabled) =>
            TileNode(client, valueId, NeoValueOwnership.Save).Get<NeoMemberBoolWritable>("Enabled").Set(enabled);

        private static JObject SavedRows(string save) => (JObject)JObject.Parse(save)["values"]!;

        /// <summary>Every row a walker owns: all the save holds here except authored rows.</summary>
        private static List<JProperty> OwnedRows(JObject rows) =>
            rows.Properties().Where(row => row.Name != TilesListValueId && row.Name != CaveListValueId).ToList();

        /// <summary>
        /// The save with the stamps an earlier release wrote, one row's apart
        /// from the rest if named. The walker's own row always names its grid.
        /// </summary>
        private static string Restamp(string save, Stamps stamps, string? rowId = null, Stamps rowStamps = Stamps.Current)
        {
            JObject root = JObject.Parse(save);
            foreach (JProperty row in OwnedRows((JObject)root["values"]!).Where(row => row.Name != "walker"))
            {
                Stamps rowStamp = row.Name == rowId ? rowStamps : stamps;
                if (rowStamp != Stamps.Current)
                    ((JObject)row.Value)["mapKey"] = rowStamp == Stamps.Left ? WorldPartitionKey : null;
            }
            return root.ToString();
        }

        private static void AssertWalker(NeoClient client, string listId, bool enabled = false)
        {
            CollectionAssert.Contains(client.GetUnorderedListEntryIds(listId), "walker");
            foreach (string otherId in new[] { TilesListValueId, CaveListValueId }.Where(id => id != listId))
                CollectionAssert.DoesNotContain(client.GetUnorderedListEntryIds(otherId), "walker");
            Assert.AreEqual(enabled, ReadEnabled(client, "walker"));
            AssertParts(client, "walker");
            CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());
        }

        private static void AssertParts(NeoClient client, string ownerId)
        {
            foreach (var (owner, part) in new[] { (ownerId, "part"), ("part", "badge") })
            {
                var parts = TileNode(client, owner, NeoValueOwnership.Save).Get<NeoMemberList>("Parts");
                CollectionAssert.AreEqual(new[] { part }, parts.Select(node => ((NeoMemberClass)node).value!.id));
                // Only the part's own replay turns Enabled off.
                Assert.IsFalse(ReadEnabled(client, part), part);
            }
        }
    }
}
