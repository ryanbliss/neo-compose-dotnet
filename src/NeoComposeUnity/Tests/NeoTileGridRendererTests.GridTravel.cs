// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace NeoCompose.Tests
{
    /// <summary>An object that a script takes out of one grid and spawns in another, with the saved rows it owns.</summary>
    public partial class NeoTileGridRendererTests
    {
        private static readonly string[] TravelGrids = { "home", "cave" };
        private static readonly string HomeKey = NeoClient.MakeWorldPartitionKey("home");
        private static readonly string CaveKey = NeoClient.MakeWorldPartitionKey("cave");

        /// <summary>Two grids that ship in their own partitions, and objects that carry a bag of items.</summary>
        private static ProjectData BuildTravelProjectData(int authoredItems = -1, int looseItem = -1)
        {
            var data = BuildClassBackedTileGridProjectData();
            AddPlacementResultSchema(data);
            data.members["object-layer-link-objects-member"].Storage = NeoMemberStorage.Save;
            data.members["grid-children-member"].storageKey = "world:$parent";
            data.classes[ObjectClassId].schema["Bag"] = "bag-member";
            data.classes["item-class"] = new NeoSchemaClass
            {
                id = "item-class",
                projectId = "project-a",
                name = "Item",
                schema = new Dictionary<string, string> { ["Count"] = "count-member", ["Seen"] = "seen-member", ["Pet"] = "pet-member" },
            };
            data.members["bag-member"] = new ListMember
            {
                id = "bag-member",
                projectId = "project-a",
                name = "Bag",
                kind = MemberKind.List,
                entryMemberId = "item-member",
            };
            data.members["item-member"] = new ClassMember
            {
                id = "item-member",
                projectId = "project-a",
                name = "Item",
                kind = MemberKind.Class,
                DeclaredClassId = "item-class",
            };
            data.members["count-member"] = new IntMember
            {
                id = "count-member",
                projectId = "project-a",
                name = "Count",
                kind = MemberKind.Int,
            };
            data.members["seen-member"] = new IntMember
            {
                id = "seen-member",
                projectId = "project-a",
                name = "Seen",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Session,
            };
            data.classes["pet-class"] = new NeoSchemaClass
            {
                id = "pet-class",
                projectId = "project-a",
                name = "Pet",
                schema = new Dictionary<string, string> { ["Count"] = "count-member" },
            };
            data.members["pet-member"] = new ClassMember
            {
                id = "pet-member",
                projectId = "project-a",
                name = "Pet",
                kind = MemberKind.Class,
                DeclaredClassId = "pet-class",
                Storage = NeoMemberStorage.Session,
            };
            var partitions = new Dictionary<string, JToken>();
            foreach (string grid in TravelGrids)
            {
                data.values[grid] = new ObjectMemberValue
                {
                    id = grid,
                    classId = GridClassId,
                    value = new Dictionary<string, string> { ["Children"] = grid + "-children" },
                };
                data.members[grid + "-member"] = new ClassMember
                {
                    id = grid + "-member",
                    projectId = "project-a",
                    name = grid,
                    kind = MemberKind.Class,
                    DeclaredClassId = GridClassId,
                };
                data.classes["root-class"].schema[grid] = grid + "-member";
                ((ObjectMemberValue)data.values["root-assets-value"]).value![grid] = grid;
                partitions[NeoClient.MakeWorldPartitionKey(grid)] = new JObject
                {
                    [grid + "-children"] = Row(grid + "-children", new JArray(grid + "-link")),
                    [grid + "-link"] = Row(grid + "-link", new JObject { ["Objects"] = grid + "-objects" }, ObjectLayerLinkClassId),
                    [grid + "-objects"] = Row(grid + "-objects", new JArray()),
                };
            }
            var home = (JObject)partitions[HomeKey];
            if (looseItem >= 0)
                foreach (MemberValue row in ItemRows(looseItem))
                {
                    row.createdAt = row.updatedAt = NeoTimestamp.Now();
                    home[row.id] = JObject.FromObject(row);
                }
            if (authoredItems >= 0)
            {
                foreach (MemberValue row in TravellerRows(authoredItems))
                {
                    row.createdAt = row.updatedAt = NeoTimestamp.Now();
                    home[row.id] = JObject.FromObject(row);
                }
                home["traveller"]!["containerId"] = "home-objects";
            }
            data.valuePartitions = NeoTestExport.Partitions(partitions);
            return data;

            static JObject Row(string id, JToken value, string? classId = null)
            {
                var row = new JObject { ["id"] = id, ["createdAt"] = 1, ["updatedAt"] = 1, ["value"] = value };
                if (classId != null)
                    row["classId"] = classId;
                return row;
            }
        }

        private static IEnumerable<MemberValue> TravellerRows(int items)
        {
            yield return new ObjectMemberValue
            {
                id = "traveller",
                classId = ObjectClassId,
                value = new Dictionary<string, string> { ["Bag"] = "bag", ["Position"] = "traveller-position", ["PlacementTiles"] = "tiles" },
            };
            yield return new ArrayMemberValue { id = "tiles", value = new[] { "tile" } };
            yield return new ObjectMemberValue
            {
                id = "tile",
                classId = PlacementTileClassId,
                value = new Dictionary<string, string> { ["Cell"] = "tile-cell" },
            };
            yield return new Vector2MemberValue { id = "tile-cell", value = new NeoVector2Value() };
            yield return new Vector3MemberValue { id = "traveller-position", value = new NeoVector3Value() };
            yield return new ArrayMemberValue { id = "bag", value = Enumerable.Range(0, items).Select(i => "item-" + i).ToArray() };
            for (int i = 0; i < items; i++)
                foreach (MemberValue row in ItemRows(i))
                    yield return row;
        }

        private static IEnumerable<MemberValue> ItemRows(int index)
        {
            yield return new ObjectMemberValue
            {
                id = "item-" + index,
                classId = "item-class",
                value = new Dictionary<string, string> { ["Count"] = "count-" + index },
            };
            yield return new NumberMemberValue { id = "count-" + index, value = index };
        }

        private static NeoClient TravelClient(string? save = null, int authoredItems = -1) =>
            NeoTestSaveStack.ClientFromSchema(BuildTravelProjectData(authoredItems), loadedSaveContent: save);

        private static void LoadTravelGrids(NeoClient client)
        {
            foreach (string grid in TravelGrids)
                client.LoadValuePartition(NeoClient.MakeWorldPartitionKey(grid));
        }

        private static NeoGeneratedClassValue Traveller(NeoClient client) =>
            (NeoGeneratedClassValue)NeoGeneratedTypesSupport.ResolveClassValue(client, "traveller",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories())!;

        private static NeoGeneratedClassValue SpawnTraveller(NeoClient client, int items)
        {
            LoadTravelGrids(client);
            foreach (MemberValue row in TravellerRows(items).Reverse())
                client.SetWritableValue(NeoValueOwnership.Session, row);
            var traveller = Traveller(client);
            Assert.IsTrue(WritableObjectLink(client, "home-link").TrySpawn(new Vector2Int(1, 1), traveller).Ok);
            Assert.AreEqual("traveller", traveller.valueId);
            return traveller;
        }

        /// <summary>Removes the traveller from one grid and spawns it in the other, in one script execution.</summary>
        private static void TravelTo(NeoClient client, NeoGeneratedClassValue traveller, string from, string to,
            string? refusedBy = null, Action? inScript = null)
        {
            var source = WritableObjectLink(client, from + "-link");
            var target = WritableObjectLink(client, to + "-link");
            var list = NeoGeneratedTypesSupport.AsWritable(source.BackingNode, source.StorageOwnership).Get<NeoMemberListWritable>("Objects");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch(list.value!.id)!;
                batch.Stage(_ => batch.RemoveUnordered(list.ownership, NeoValueOwnership.Save, list.value!.id,
                    client.ResolveValueRow("traveller")!, (ListMember)list.member!,
                    client.TryResolveCollectionEntryMember(list.member!)!, ctx));
                if (refusedBy is not null)
                    Assert.IsFalse(WritableObjectLink(client, refusedBy + "-link").TrySpawn(new Vector2Int(5, 5), traveller).Ok);
                Assert.IsTrue(NeoLayerLinkRuntime.TryInvoke(NeoLayerLinkRuntime.TrySpawnId, target,
                    new object?[] { new Vector2Int(2, 2), traveller }, ctx, out _));
                inScript?.Invoke();
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        private static NeoMemberListWritable Bag(NeoClient client) =>
            (NeoMemberListWritable)NeoMember.CreateWritable(client, client.members["bag-member"], "bag", NeoValueOwnership.Save);

        private static void AddItem(NeoClient client, int index)
        {
            foreach (MemberValue row in ItemRows(index))
                client.SetWritableValue(NeoValueOwnership.Session, row);
            Bag(client).AddSerialized(NeoValueWritePayload.FromValueReference("item-" + index));
        }

        /// <summary>The save, whose traveller owns only rows stamped with its grid and arrives whole in a cold start.</summary>
        private static string AssertTravelled(NeoClient client, string grid, int items)
        {
            string save = client.SerializeSaveData();
            var rows = (JObject)JObject.Parse(save)["values"]!;
            foreach (string id in TravellerRows(items).Select(row => row.id))
                Assert.AreEqual(NeoClient.MakeWorldPartitionKey(grid), (string?)rows[id]?["mapKey"], id);
            foreach (string first in TravelGrids)
            {
                using var again = TravelClient(save);
                again.LoadValuePartition(NeoClient.MakeWorldPartitionKey(first));
                LoadTravelGrids(again);
                foreach (string other in TravelGrids)
                    CollectionAssert.AreEqual(other == grid ? new[] { "traveller" } : Array.Empty<string>(),
                        again.GetUnorderedListEntryIds(other + "-objects"));
                AssertBag(again, items);
                CollectionAssert.IsEmpty(again.FindUnlinkedSaveValueIds());
            }
            return save;
        }

        private static void AssertBag(NeoClient client, int items)
        {
            CollectionAssert.AreEqual(Enumerable.Range(0, items).Select(i => "item-" + i), ((ArrayMemberValue)client.ResolveValueRow("bag")!).value);
            for (int i = 0; i < items; i++)
                Assert.AreEqual(i, ((NumberMemberValue)client.ResolveValueRow("count-" + i)!).value);
        }

        [Test]
        public void GridTravel_SavesWhatTheObjectOwnsWithItsGrid([Values(1, 2, 3)] int trips)
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            for (int trip = 0; trip < trips; trip++)
                TravelTo(client, traveller, TravelGrids[trip % 2], TravelGrids[(trip + 1) % 2]);

            AssertTravelled(client, TravelGrids[trips % 2], 3);
        }

        [Test]
        public void GridTravel_StampsTheRowsTheObjectOwnsWithoutReplacingThem()
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            string[] owned = TravellerRows(3).Select(row => row.id).Except(new[] { "traveller", "traveller-position" }).ToArray();
            var before = owned.Select(id => client.saveValues[id]).ToArray();

            TravelTo(client, traveller, "home", "cave");

            CollectionAssert.AreEqual(Enumerable.Repeat(CaveKey, owned.Length), before.Select(row => row.mapKey));
            for (int i = 0; i < owned.Length; i++)
                Assert.AreSame(before[i], client.saveValues[owned[i]], owned[i]);
        }

        /// <summary>The save must copy rows that only the project holds before it can stamp them.</summary>
        [Test]
        public void GridTravel_SavesAnAuthoredObjectsRows()
        {
            using var client = TravelClient(authoredItems: 3);
            LoadTravelGrids(client);
            client.EnsureWritableShadow(NeoValueOwnership.Save, "traveller");
            TravelTo(client, Traveller(client), "home", "cave");

            string save = client.SerializeSaveData();

            var rows = (JObject)JObject.Parse(save)["values"]!;
            foreach (string id in TravellerRows(3).Select(row => row.id))
                Assert.AreEqual(CaveKey, (string?)rows[id]?["mapKey"], id);
            using var again = TravelClient(save, authoredItems: 3);
            again.LoadValuePartition(CaveKey);
            AssertBag(again, 3);
            again.LoadValuePartition(HomeKey);
            CollectionAssert.IsEmpty(again.GetUnorderedListEntryIds("home-objects"));
            AssertBag(again, 3);
        }

        [Test]
        public void GridTravel_LeavesNothingInTheGridThatUnloads([Values] bool sessionWrite)
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            if (sessionWrite)
                client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = "count-1", value = 1, mapKey = HomeKey });
            TravelTo(client, traveller, "home", "cave");

            client.UnloadValuePartition(HomeKey);

            AssertBag(client, 3);
            if (sessionWrite)
                Assert.AreEqual(CaveKey, client.sessionValues["count-1"].mapKey);
            AssertTravelled(client, "cave", 3);
        }

        [Test]
        public void GridTravel_StampsWhatTheObjectGainsOnTheWay([Values] bool beforeTravel)
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 2);
            if (beforeTravel)
                AddItem(client, 2);
            TravelTo(client, traveller, "home", "cave");
            if (!beforeTravel)
                AddItem(client, 2);

            AssertTravelled(client, "cave", 3);
        }

        [Test]
        public void GridTravel_IgnoresAGridThatRefusedTheObject()
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            TravelTo(client, traveller, "home", "cave");

            var blocker = ClonePlacementObject(client);
            Assert.IsTrue(WritableObjectLink(client, "home-link").TrySpawn(new Vector2Int(5, 5), blocker).Ok);

            TravelTo(client, traveller, "cave", "cave", refusedBy: "home");

            var rows = (JObject)JObject.Parse(client.SerializeSaveData())["values"]!;
            foreach (string id in TravellerRows(3).Select(row => row.id))
                Assert.AreEqual(CaveKey, (string?)rows[id]?["mapKey"], id);
        }

        /// <summary>A worker serializes a captured save while the game goes on, so what it captured can't change.</summary>
        [Test]
        public void GridTravel_LeavesACapturedSaveAsItWas()
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            var count = (NeoMemberIntWritable)NeoMember.CreateWritable(
                client, client.members["count-member"], "count-1", NeoValueOwnership.Save);
            var capture = client.CaptureSave();

            TravelTo(client, traveller, "home", "cave");
            client.UnloadValuePartition(HomeKey);

            var rows = (JObject)capture.Serialize()["values"]!;
            foreach (string id in TravellerRows(3).Select(row => row.id))
                Assert.AreEqual(HomeKey, (string?)rows[id]?["mapKey"], id);
            // The member reads the row that replaced the captured one.
            count.Set(7);
            Assert.AreEqual(CaveKey, client.saveValues["count-1"].mapKey);
            count.Set(1);
            AssertTravelled(client, "cave", 3);
        }

        /// <summary>The item is adopted in one grid, and then its owner in another.</summary>
        [Test]
        public void GridTravel_StampsAnItemWithItsOwnersLastGrid([Values] bool whileSaving, [Values] bool authoredItem)
        {
            string save;
            using (var before = TravelClient())
            {
                TravelTo(before, SpawnTraveller(before, 2), "home", "cave");
                save = before.SerializeSaveData();
            }
            using var client = NeoTestSaveStack.ClientFromSchema(
                BuildTravelProjectData(looseItem: authoredItem ? 2 : -1), loadedSaveContent: save);
            LoadTravelGrids(client);
            foreach (MemberValue row in ItemRows(2))
            {
                row.mapKey = HomeKey;
                // The save holds an authored item, and reads its count from the project.
                if (!authoredItem || row.id == "item-2")
                    client.SetWritableValue(NeoValueOwnership.Save, row);
            }
            var capture = whileSaving ? client.CaptureSave() : null;

            Bag(client).AddSerialized(NeoValueWritePayload.FromValueReference("item-2"));
            TravelTo(client, Traveller(client), "cave", "home");

            var rows = (JObject)JObject.Parse(client.SerializeSaveData())["values"]!;
            foreach (string id in TravellerRows(3).Select(row => row.id))
                if (rows[id] is { } stamped)
                    Assert.AreEqual(HomeKey, (string?)stamped["mapKey"], id);
            AssertBag(client, 3);
            capture?.Serialize();
            if (!authoredItem)
                AssertTravelled(client, "home", 3);
        }

        [Test]
        public void GridTravel_CopiesTheObjectInItsNewGrid([Values("traveller", "item-1")] string source, [Values] bool inScript)
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            string? copy = null;
            void Copy() => copy = client.CloneValueReference(source);
            TravelTo(client, traveller, "home", "cave", inScript: inScript ? Copy : null);
            if (!inScript)
                Copy();

            CollectionAssert.AreEqual(new[] { CaveKey }, client.sessionValues.Values.Select(row => row.mapKey).Distinct());
            client.UnloadValuePartition(HomeKey);
            Assert.IsNotNull(client.ResolveValueRow(copy!));
        }

        /// <summary>A save client reads the user client's rows as they are.</summary>
        [Test]
        public async Task GridTravel_StampsWhatAUserObjectOwnsForTheSaveClient()
        {
            ProjectData data = BuildTravelProjectData();
            using var user = await NeoClient.CreateAsync(new NeoTestSaveStack.SchemaOnlyLoader(data), null, null,
                NeoLocalization.CreateEmpty(null), null, default, NeoValueOwnership.User);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.AttachUserClient(user);
            LoadTravelGrids(client);
            user.SetWritableValue(NeoValueOwnership.User, new ArrayMemberValue { id = "bag", value = Array.Empty<string>(), mapKey = CaveKey });
            foreach (MemberValue row in ItemRows(0))
            {
                row.mapKey = HomeKey;
                user.SetWritableValue(NeoValueOwnership.User, row);
            }
            var bag = (NeoMemberListWritable)NeoMember.CreateWritable(user, user.members["bag-member"], "bag", NeoValueOwnership.User);
            bag.AddSerialized(NeoValueWritePayload.FromValueReference("item-0"));
            CollectionAssert.AreEqual(new[] { "item-0" }, ((ArrayMemberValue)client.ResolveValueRow("bag")!).value);

            string copy = client.CloneValueReference("item-0");

            CollectionAssert.AreEqual(new[] { CaveKey }, client.sessionValues.Values.Select(row => row.mapKey).Distinct());
            client.UnloadValuePartition(HomeKey);
            Assert.IsNotNull(client.ResolveValueRow(copy));
            Assert.IsFalse(client.AwaitsPartition(client.ResolveValueRow("count-0")!));
        }

        /// <summary>A Session field of a saved row is in no save, but it keeps its partition loaded.</summary>
        [Test]
        public void GridTravel_TakesTheSessionFieldsAlong([Values] bool beforeTravel)
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            var item = (NeoMemberClassWritable)NeoMember.CreateWritable(
                client, client.members["item-member"], "item-1", NeoValueOwnership.Save);
            if (beforeTravel)
                item.SetSerializedValue("Seen", NeoValueWritePayload.FromValue(5));
            TravelTo(client, traveller, "home", "cave");
            if (!beforeTravel)
                item.SetSerializedValue("Seen", NeoValueWritePayload.FromValue(5));

            client.UnloadValuePartition(HomeKey);

            Assert.AreEqual(CaveKey, client.sessionValues.Values.Single().mapKey);
            Assert.AreEqual(5, ((NumberMemberValue)item.Get<NeoMemberIntWritable>("Seen").value!).value);
            AssertTravelled(client, "cave", 3);
        }

        /// <summary>What a saved item holds only for this session leaves its slot, or is copied, in the item's grid.</summary>
        [Test]
        public void GridTravel_TakesASessionObjectAlong(
            [Values("before", "in script", "after")] string assigned, [Values] bool copied)
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            var item = (NeoMemberClassWritable)NeoMember.CreateWritable(
                client, client.members["item-member"], "item-1", NeoValueOwnership.Save);
            void Assign()
            {
                client.SetWritableValue(NeoValueOwnership.Session, new NumberMemberValue { id = "pet-count", value = 4 });
                client.SetWritableValue(NeoValueOwnership.Session, new ObjectMemberValue
                {
                    id = "pet",
                    classId = "pet-class",
                    value = new Dictionary<string, string> { ["Count"] = "pet-count" },
                });
                item.SetSerializedValue("Pet", NeoValueWritePayload.FromValueReference("pet"));
            }
            string? copy = null;
            void Use()
            {
                if (copied)
                    copy = client.CloneValueReference("pet");
                else
                    item.SetSerializedValue("Pet", null);
            }
            if (assigned == "before")
                Assign();
            TravelTo(client, traveller, "home", "cave", inScript: assigned != "in script" ? null : () =>
            {
                Assign();
                Use();
            });
            if (assigned == "after")
                Assign();
            if (assigned != "in script")
                Use();

            CollectionAssert.IsSubsetOf(client.sessionValues.Values.Select(row => row.mapKey).Distinct(), new[] { CaveKey });
            client.UnloadValuePartition(HomeKey);

            if (copied)
                Assert.IsNotNull(client.ResolveValueRow(copy!));
            AssertTravelled(client, "cave", 3);
        }

        /// <summary>A copy stages the first move's stamps, which the way back must replace.</summary>
        [Test]
        public void GridTravel_ReturnsInOnePlanAfterACopy([Values] bool withOwner)
        {
            using var client = TravelClient();
            SpawnTraveller(client, 3);
            var plan = new NeoWritePlan(client);
            Member item = client.members["item-member"];
            if (withOwner)
                client.RestampAdoptedGraph(plan, NeoValueOwnership.Save, "bag", client.members["bag-member"], CaveKey);
            else
                client.RestampAdoptedGraph(plan, NeoValueOwnership.Save, "item-1", item, CaveKey);
            using (client.ReadCandidate(plan))
                client.CloneValueReference("item-1", NeoValueOwnership.Save, item);
            client.RestampAdoptedGraph(plan, NeoValueOwnership.Save, "item-1", item, HomeKey);
            plan.Commit();

            Assert.AreEqual(HomeKey, client.saveValues["item-1"].mapKey);
            Assert.AreEqual(HomeKey, client.saveValues["count-1"].mapKey);
            Assert.AreEqual(withOwner ? CaveKey : HomeKey, client.saveValues["count-0"].mapKey);
        }

        /// <summary>The save holds the item, but only the project holds the bag that takes it to the other grid.</summary>
        [Test]
        public void GridTravel_ReturnsInOnePlanFromAnAuthoredOwner()
        {
            using var client = TravelClient(authoredItems: 3);
            LoadTravelGrids(client);
            foreach (MemberValue row in ItemRows(1))
            {
                row.mapKey = HomeKey;
                client.SetWritableValue(NeoValueOwnership.Save, row);
            }
            var plan = new NeoWritePlan(client);
            client.RestampAdoptedGraph(plan, NeoValueOwnership.Save, "bag", client.members["bag-member"], CaveKey);
            var bag = (ArrayMemberValue)client.CloneRowForWrite(plan.Resolve("bag")!);
            bag.value = new[] { "item-0", "item-2" };
            plan.Set(NeoValueOwnership.Save, bag);
            client.RestampAdoptedGraph(plan, NeoValueOwnership.Save, "item-1", client.members["item-member"], HomeKey);
            plan.Commit();

            Assert.AreEqual(HomeKey, client.saveValues["item-1"].mapKey);
            Assert.AreEqual(HomeKey, client.saveValues["count-1"].mapKey);
            Assert.AreEqual(CaveKey, client.saveValues["count-0"].mapKey);
        }

        /// <summary>A stamp is no change to announce, but a write that it joins still is.</summary>
        [Test]
        public void GridTravel_AnnouncesOnlyWhatTheScriptWrote()
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            var count = (NeoMemberIntWritable)NeoMember.CreateWritable(
                client, client.members["count-member"], "count-1", NeoValueOwnership.Save);
            var announced = new List<string>();
            client.OnWritableValueChanged += (_, id) => announced.Add(id);

            client.EnterScriptWrites();
            try
            {
                count.Set(77);
                TravelTo(client, traveller, "home", "cave");
            }
            finally
            {
                client.ExitScriptWrites();
            }

            Assert.AreEqual(77, ((NumberMemberValue)client.saveValues["count-1"]).value);
            Assert.AreEqual(CaveKey, client.saveValues["count-1"].mapKey);
            Assert.AreEqual(1, announced.Count(id => id == "count-1"));
            CollectionAssert.DoesNotContain(announced, "count-2");
        }

        /// <summary>Small writes share one plan, which must forget where the last one moved an object.</summary>
        [Test]
        public void GridTravel_ForgetsAnEarlierMoveInAReusedPlan()
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 2);
            TravelTo(client, traveller, "home", "cave");
            foreach (MemberValue row in ItemRows(2))
            {
                row.mapKey = HomeKey;
                client.SetWritableValue(NeoValueOwnership.Save, row);
            }
            NeoWritePlan first;
            using (var immediate = new NeoWritePlan.Immediate(client))
            {
                first = immediate.Plan;
                Bag(client).PrepareAddSerialized(first, NeoValueWritePayload.FromValueReference("item-2"));
                first.Commit();
            }
            Assert.AreEqual(CaveKey, client.saveValues["count-2"].mapKey);
            TravelTo(client, traveller, "cave", "home");

            using (var immediate = new NeoWritePlan.Immediate(client))
            {
                Assert.AreSame(first, immediate.Plan);
                immediate.Plan.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "count-0", value = 0 });
                immediate.Plan.Commit();
            }

            AssertTravelled(client, "home", 3);
        }

        /// <summary>A save can land while a script still holds its writes, which commit after it.</summary>
        [Test]
        public void GridTravel_KeepsItsStampsWhenASaveLandsInTheScript()
        {
            using var client = TravelClient();
            var traveller = SpawnTraveller(client, 3);
            TravelTo(client, traveller, "home", "cave", inScript: () =>
            {
                var count = (NeoMemberIntWritable)NeoMember.CreateWritable(
                    client, client.members["count-member"], "count-1", NeoValueOwnership.Save);
                count.Set(7);
                client.SerializeSaveData();
                count.Set(1);
            });

            AssertTravelled(client, "cave", 3);
        }
    }
}
