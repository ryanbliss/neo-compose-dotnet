// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Storage partitions (specs/list-member-and-tilegrid-scaling.md §6):
    /// project.json ships non-main value rows under
    /// <c>valuePartitions[mapKey]</c>, lazily parsed; a world grid's
    /// <c>world:&lt;gridValueId&gt;</c> placement partition loads when its
    /// content is read (the grid root + light metadata stay in main, so every
    /// grid can be listed and named without one); overlay writes inherit the
    /// partition stamp; commits split the overlay by partition.
    /// </summary>
    public partial class NeoValuePartitionTests
    {
        [Test]
        public void CompactWorldRowsRetainIdentityOrderAndPhysicalCells()
        {
            const string json = @"{
                ""p"": [""tile"",""dirt"",""tiles"",""c"",1,2],
                ""c"": [""xy"",-10,20,3,4],
                ""other"": {""id"":""other"",""value"":42,""createdAt"":5,""updatedAt"":6}
            }";
            var files = new Dictionary<string, string> { [WorldPartitionKey] = "town" };
            var partitions = new NeoValuePartitions(files, _ => json);
            Assert.IsFalse(partitions.TryGetLoaded(WorldPartitionKey, out _));
            var loaded = partitions.Load(WorldPartitionKey);
            var rows = loaded.Rows;
            CollectionAssert.AreEqual(new[] { "p", "c", "other" }, rows.Keys);
            var placement = (ObjectMemberValue)rows["p"];
            Assert.AreEqual("p", placement.id);
            Assert.AreEqual("tiles", placement.containerId);
            Assert.AreEqual("dirt", placement.classId);
            Assert.AreEqual("c", placement.value!["Cell"]);
            Assert.AreEqual(new NeoTimestamp(1), placement.createdAt);
            Assert.AreEqual(new NeoTimestamp(2), placement.updatedAt);
            var cell = (Vector2MemberValue)rows["c"];
            Assert.AreEqual("c", cell.id);
            Assert.AreEqual(new NeoTimestamp(3), cell.createdAt);
            Assert.AreEqual(new NeoTimestamp(4), cell.updatedAt);
            Assert.AreEqual(-10, cell.value!.x);
            Assert.AreEqual(20, cell.value.y);
            Assert.IsTrue(rows.Values.All(row => row.mapKey == WorldPartitionKey));
            Assert.AreSame(loaded, partitions.Load(WorldPartitionKey));
        }

        [TestCase("world:g", "['xy',1.5,0,1,2]")]
        [TestCase("world:g", "['xy',2147483648,0,1,2]")]
        [TestCase("world:g", "['tile','class','container',null,1,2]")]
        [TestCase("world:g", "['tile','class','container','child',1,2,3]")]
        [TestCase("other", "['xy',1,0,1,2]")]
        public void InvalidCompactRowsFailClosed(string key, string tuple)
        {
            var partitions = new NeoValuePartitions(new Dictionary<string, string> { [key] = "file" }, _ => "{'id':" + tuple + "}");
            Assert.Throws<Newtonsoft.Json.JsonSerializationException>(() => partitions.Load(key));
            Assert.IsFalse(partitions.TryGetLoaded(key, out _));
        }

        private const string GridClassId = "grid-class";
        private const string TileClassId = "tile-class";
        private const string TileLayerBaseClassId = "tile-layer-base-class";
        private const string TileLayerClassId = "background-layer";
        private const string TileLayerLinkBaseClassId = "tile-layer-link-base-class";
        private const string TileLayerLinkClassId = "tile-layer-link-class";
        private const string WorldPartitionKey = "world:town-grid";
        private const string CavePartitionKey = "world:cave-grid";
        private const string TilesListValueId = "background-link-tiles";

        // ------------------------------------------------------------------
        // Lazy parse + load.
        // ------------------------------------------------------------------

        [TestCase(false, false, 0)]
        [TestCase(false, false, 6)]
        [TestCase(false, false, 10)]
        [TestCase(false, true, 10)]
        [TestCase(false, true, 150)]
        [TestCase(false, false, 150)]
        [TestCase(true, false, 10)]
        [TestCase(true, true, 10)]
        public void ReplaySnapshotKeepsFirstPositionAndLastRow(bool userOnly, bool malformed, int extraRows)
        {
            var authored = new Dictionary<string, MemberValue>
            {
                ["a"] = new StringMemberValue { id = "a" },
                ["b"] = new StringMemberValue { id = "b" },
                ["c"] = new StringMemberValue { id = "c" },
            };
            for (int i = 0; i < extraRows; i++)
                authored[$"extra{i}"] = new StringMemberValue { id = $"extra{i}" };
            if (malformed)
            {
                authored["other"] = new StringMemberValue { id = "a" };
                authored["missing"] = new StringMemberValue { id = null! };
            }
            var saved = new Dictionary<string, MemberValue>
            {
                ["d"] = new StringMemberValue { id = "d" },
                ["b"] = new StringMemberValue { id = "b" },
                ["e"] = new StringMemberValue { id = "e" },
            };
            var session = new Dictionary<string, MemberValue>
            {
                ["b"] = new StringMemberValue { id = "b" },
                ["f"] = new StringMemberValue { id = "f" },
                ["d"] = new StringMemberValue { id = "d" },
            };
            session["missing"] = new StringMemberValue { id = null! };
            session["alias"] = new StringMemberValue { id = "e" };

            var userRows = userOnly ? authored.Values.Where(row => row.id != "c").ToList() : null;
            var expected = (userRows?.AsEnumerable() ?? authored.Values)
                .Concat(saved.Values).Concat(session.Values).GroupBy(row => row.id).Select(group => group.Last()).ToArray();
            var actual = NeoClient.SnapshotVirtualRows(authored, saved.Values, session.Values, userRows);
            Assert.AreEqual(expected.Length, actual.Count);
            for (int i = 0; i < expected.Length; i++)
                Assert.AreSame(expected[i], actual[i], $"row {i}");
        }

        [Test]
        public void SparseReplayKeepsOrdinalIdsAndLastOverlayEvenWhenStoreKeysDiffer()
        {
            var authored = new Dictionary<string, MemberValue>(System.StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < 64; i++)
                authored.Add($"row{i}", new StringMemberValue { id = $"row{i}" });
            var saved = new Dictionary<string, MemberValue>
            {
                ["one"] = new StringMemberValue { id = "ROW0" },
                ["two"] = new StringMemberValue { id = "row15" },
            };
            var session = new Dictionary<string, MemberValue>
            {
                ["three"] = new StringMemberValue { id = "row15" },
                ["four"] = new StringMemberValue { id = "row0" },
            };

            var rows = NeoClient.SnapshotVirtualRows(authored, saved.Values, session.Values);
            Assert.AreEqual(65, rows.Count);
            Assert.AreSame(session["four"], rows[0]);
            Assert.AreSame(session["three"], rows[15]);
            Assert.AreSame(saved["one"], rows[64]);
        }

        [Test]
        public void ReplaySharesUnchangedRowsAndIsolatesMovesBetweenSaves()
        {
            var authored = new Dictionary<string, MemberValue>
            {
                ["a"] = new StringMemberValue { id = "a" },
                ["b"] = new StringMemberValue { id = "b" },
            };
            var partition = new NeoLoadedValuePartition(authored);
            var saved = new Dictionary<string, MemberValue>
            {
                ["other"] = new StringMemberValue { id = "other", mapKey = CavePartitionKey },
            };
            Assert.AreSame(authored.Values, partition.ReplayRows(WorldPartitionKey, saved));

            saved["a"] = new StringMemberValue { id = "a", mapKey = CavePartitionKey };
            saved["b"] = new StringMemberValue { id = "b" };
            saved["c"] = new StringMemberValue { id = "c", mapKey = WorldPartitionKey };
            var replay = partition.ReplayRows(WorldPartitionKey, saved);
            var expected = new[] { saved["b"], saved["c"] };
            saved.Clear();

            CollectionAssert.AreEquivalent(expected, replay);
            CollectionAssert.AreEquivalent(new[] { "a", "b" }, partition.Rows.Keys);
            Assert.AreSame(authored.Values, partition.ReplayRows(WorldPartitionKey, saved));
        }

        [Test]
        public void PartitionRows_AreAbsentBeforeLoad()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());

            CollectionAssert.IsEmpty(client.LoadedValuePartitions);
            // The grid root lives in main — enumerable/nameable without the
            // placement partition loaded.
            Assert.IsTrue(client.values.ContainsKey("town-grid"));
            // The Children placement subtree is not merged yet.
            Assert.IsFalse(client.values.ContainsKey("town-grid-children"));
            Assert.IsFalse(client.values.ContainsKey("floor-1"));
            // Membership joins of not-loaded rows resolve to nothing — same
            // as before the level existed. No throw on lookup.
            CollectionAssert.IsEmpty(client.GetUnorderedListEntryIds(TilesListValueId));
        }

        /// <summary>
        /// Creating a grid's wrapper reads only its main-partition fields.
        /// Its placements load when <c>Children</c> is read.
        /// </summary>
        [Test]
        public void GridInRootTree_LoadsItsPartitionOnlyWhenChildrenAreRead()
        {
            ProjectData data = BuildPartitionedProjectData();
            BindGridToRoot(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);

            var grid = client.assets.Get<NeoMemberClass>("Grid");
            Assert.AreEqual("Town", grid.Get<NeoMemberString>("Title").value!.value);
            CollectionAssert.IsEmpty(client.LoadedValuePartitions);

            Assert.AreEqual(1, grid.Get<NeoMemberList>("Children").Count);
            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
            CollectionAssert.Contains(client.GetUnorderedListEntryIds(TilesListValueId).ToArray(), "floor-1");
        }

        [Test]
        public void GridsOfOneClass_LoadIndependently()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData(withCave: true));
            using var town = GridNode(client, "town-grid");
            using var cave = GridNode(client, "cave-grid");

            Assert.AreEqual(1, town.Get<NeoMemberList>("Children").Count);
            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
            Assert.AreEqual(1, cave.Get<NeoMemberList>("Children").Count);
            CollectionAssert.AreEquivalent(new[] { WorldPartitionKey, CavePartitionKey }, client.LoadedValuePartitions);

            client.UnloadValuePartition(WorldPartitionKey);
            Assert.IsTrue(client.values.ContainsKey("cave-children"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NeoScriptChildrenRead_LoadsOnlyThatGrid(bool overridden)
        {
            ProjectData data = BuildPartitionedProjectData(withCave: true);
            if (overridden)
            {
                // A sparse override takes its storage key from the member it extends.
                data.members["grid-children-override"] = new ListMember
                {
                    id = "grid-children-override",
                    projectId = "project-a",
                    name = "Children",
                    kind = MemberKind.List,
                    extendsMemberId = "grid-children-member",
                };
                data.classes[GridClassId].schema["Children"] = "grid-children-override";
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var context = new NSGetterEvaluator.Context(client, null, null, NeoValueOwnership.Asset);

            Assert.AreEqual("Town", NSGetterEvaluator.Evaluate(FieldGetter("town-grid", "Title"), context));
            CollectionAssert.IsEmpty(client.LoadedValuePartitions);

            Assert.That(NSGetterEvaluator.Evaluate(FieldGetter("town-grid", "Children"), context), Has.Length.EqualTo(1));
            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
        }

        [Test]
        public void VirtualContentOfSparseGrid_BelongsToThatGrid()
        {
            ProjectData data = BuildPartitionedProjectData();
            ((ListMember)data.members["grid-children-member"]).defaultValue = new ArrayMemberValueBase { value = new[] { "default-link" } };
            data.values["default-link"] = ObjectValue("default-link", TileLayerLinkClassId);
            data.values["sparse-grid"] = new ObjectMemberValue
            {
                id = "sparse-grid",
                classId = GridClassId,
                value = new Dictionary<string, string>(),
                constructorArgs = new Dictionary<string, JToken?>(),
                instanceConstructorId = null,
            };
            BindGridToRoot(data, "sparse-grid");
            using var client = NeoTestSaveStack.ClientFromSchema(data);

            var children = client.assets.Get<NeoMemberClass>("Grid").Get<NeoMemberList>("Children");
            Assert.IsFalse(client.values.ContainsKey(children.value!.id), "Exercise a virtual list, not an authored row.");
            Assert.AreEqual("world:sparse-grid", children.value.mapKey);
            Assert.AreEqual("world:sparse-grid", ((NeoMemberClass)children.Single()).value!.mapKey);
            CollectionAssert.IsEmpty(client.LoadedValuePartitions);
        }

        [Test]
        public void GridList_KeepsItsWrappersWhileEachGridLoads()
        {
            ProjectData data = BuildPartitionedProjectData(withCave: true);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            using var areas = new NeoMemberList(client, "areas-member", "areas");
            NeoMember[] before = areas.ToArray();

            foreach (NeoMember area in areas)
                Assert.AreEqual(1, ((NeoMemberClass)area).Get<NeoMemberList>("Children").Count);

            Assert.AreEqual(2, before.Length);
            CollectionAssert.AreEqual(before, areas.ToArray());
            Assert.IsFalse(before.Any(area => area.isDisposed));
            Assert.AreEqual(2, client.LoadedValuePartitions.Count);
        }

        [Test]
        public void GridWrapper_ReadsChildrenAgainAfterUnload()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            using var grid = GridNode(client, "town-grid");
            var first = grid.Get<NeoMemberList>("Children");

            client.UnloadValuePartition(WorldPartitionKey);
            Assert.IsTrue(first.isDisposed);

            var second = grid.Get<NeoMemberList>("Children");
            Assert.IsFalse(second.isDisposed);
            Assert.AreEqual(1, second.Count);
        }

        /// <summary>
        /// A stored instance outside every grid can name a placed object as
        /// its constructor argument, as an NPC's route names a door.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ConstructorArgumentInsideGrid_LoadsOnlyThatGrid(bool list)
        {
            ProjectData data = BuildPartitionedProjectData(withCave: true, townRows: DisabledFloor());
            PlaceMarker(data, "floor-1");
            if (list)
            {
                FunctionArgumentTypeInfo target = data.constructors["marker-class-constructor"].argumentTypes[0];
                AddConstructor(data, "marker-class", new FunctionArgumentTypeInfo
                {
                    name = "targets",
                    type = MemberKind.List,
                    required = true,
                    entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = target.classId },
                }, EnabledOf(KeyOf(Argument, MemberKind.Int, 0)));
                data.values["targets"] = new ArrayMemberValue { id = "targets", value = new[] { "floor-1" } };
                ((ObjectMemberValue)data.values["marker"]).constructorArgs!["__arg_0__"] = "targets";
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);

            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
            Assert.IsFalse(MarkerEnabled(client));
        }

        /// <summary>
        /// The placed object that a stored instance names can stand beside one
        /// that names that instance. The instance names it as its argument, or
        /// its constructor follows a reference its argument holds.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ConstructorReachingIntoGrid_GridNamesTheInstanceBack(bool reference)
        {
            var rows = DisabledFloor();
            rows.Add(SignRow("marker"));
            ProjectData data = BuildPartitionedProjectData(townRows: rows);
            BindGridToRoot(data);
            PlaceMarker(data, "floor-1");
            AddSignClass(data, "marker-class");
            if (reference)
            {
                PlaceMarkerThroughStop(data, "floor-1");
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);

            Assert.IsFalse(MarkerEnabled(client));
            Assert.IsFalse(ReadEnabled(client, "sign"));
        }

        /// <summary>
        /// The object a constructor reads can itself need a grid. The test
        /// fails if anything reports the stopped construction as an error.
        /// </summary>
        [Test]
        public void ConstructorReadingAnObjectThatNeedsAGrid_ReportsNoError()
        {
            ProjectData data = BuildPartitionedProjectData(townRows: DisabledFloor());
            BindGridToRoot(data);
            data.classes[TileClassId].system = null;
            PlaceMarker(data, "floor-1");
            AddSignClass(data, TileClassId);
            // Constructed after the marker, so the marker's construction reaches it first.
            AddRootMember(data, new ClassMember { id = "zz-sign-member", name = "ZzSign", kind = MemberKind.Class, DeclaredClassId = "sign-class" });
            data.values["zz-sign"] = Constructed("zz-sign", "sign-class", "floor-1");
            ((ObjectMemberValue)data.values["root-assets-value"]).value!["ZzSign"] = "zz-sign";
            PlaceMarkerThroughStop(data, "zz-sign");
            using var client = NeoTestSaveStack.ClientFromSchema(data);

            Assert.IsFalse(MarkerEnabled(client));
        }

        /// <summary>
        /// Loading a grid can write a row that the write that needs the grid
        /// replaces. An effect of the grid's objects waits for that write. A
        /// change handler doesn't, so the write is refused.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void WriteThatLoadsAGrid_KeepsWhatTheLoadWrites(bool effect)
        {
            var rows = DisabledFloor();
            if (effect)
                rows.Add(PartitionRow("glow", "glow-class", new JObject(), TilesListValueId));
            ProjectData data = BuildPartitionedProjectData(townRows: rows);
            BindGridToRoot(data);
            SaveTiles(data);
            PlaceMarker(data, "floor-1");
            ((ObjectMemberValue)data.values["root-assets-value"]).value!.Remove("Marker");
            data.values.Remove("marker");
            AddRootMember(data, new BoolMember { id = "flag-member", name = "Flag", kind = MemberKind.Bool });
            if (effect)
                AddGlowClass(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.StartScriptRuntime();
            var save = (NeoMemberClassWritable)(NeoMemberClass)client.save;
            if (!effect)
            {
                client.OnValuePartitionChanged += _ => NeoGeneratedTypesSupport.SetValue(save, "Flag", NeoValueWritePayload.FromValue(true));
                Assert.Throws<System.InvalidOperationException>(PlaceSavedMarker);
            }
            // The refused write already loaded the grid, so it goes through now.
            PlaceSavedMarker();

            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
            Assert.IsTrue(save.Get<NeoMemberBool>("Flag").value!.value);
            Assert.IsFalse(save.Get<NeoMemberClass>("Marker").Get<NeoMemberBool>("Enabled").value!.value);

            void PlaceSavedMarker()
            {
                var root = (ObjectMemberValue)client.ResolveValueRow("root-save-value")!;
                var plan = new NeoWritePlan(client);
                plan.Set(NeoValueOwnership.Save, Constructed("saved-marker", "marker-class", "floor-1"));
                plan.Set(NeoValueOwnership.Save, new ObjectMemberValue
                {
                    id = root.id,
                    classId = root.classId,
                    value = new Dictionary<string, string>(root.value!) { ["Marker"] = "saved-marker" },
                });
                plan.Commit();
            }
        }

        [Test]
        public void ConstructorArgumentInsideGrid_SaveHoldsItsOwnCopy()
        {
            string save;
            using (var client = NeoTestSaveStack.ClientFromSchema(Build()))
            {
                client.EnsureWritableShadow(NeoValueOwnership.Save, "floor-1");
                save = client.SerializeSaveData();
            }
            using var again = NeoTestSaveStack.ClientFromSchema(Build(), loadedSaveContent: save);
            Assert.IsFalse(MarkerEnabled(again));

            static ProjectData Build()
            {
                ProjectData data = BuildPartitionedProjectData(townRows: DisabledFloor());
                BindGridToRoot(data);
                SaveTiles(data);
                PlaceMarker(data, "floor-1");
                return data;
            }
        }

        /// <summary>
        /// An object the player placed is saved with its constructor's
        /// arguments. It has no place until its grid loads, so it waits.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void SavedObjectInGrid_WaitsForTheGridToLoad(bool external)
        {
            string save;
            using (var client = NeoTestSaveStack.ClientFromSchema(Build()))
            {
                client.LoadValuePartition(WorldPartitionKey);
                client.SetSaveValue(Constructed("sign", "sign-class", "floor-1", TilesListValueId));
                Assert.AreEqual(WorldPartitionKey, client.saveValues["sign"].mapKey);
                save = client.SerializeSaveData();
            }

            using var again = NeoTestSaveStack.ClientFromSchema(Build(), loadedSaveContent: external ? null : save);
            if (external)
                again.ApplyExternalSaveContent(save);
            CollectionAssert.IsEmpty(again.LoadedValuePartitions);
            Assert.AreEqual(1, GridNode(again, "town-grid").Get<NeoMemberList>("Children").Count);
            CollectionAssert.AreEquivalent(new[] { "floor-1", "sign" }, again.GetUnorderedListEntryIds(TilesListValueId));
            Assert.IsFalse(ReadEnabled(again, "sign"));

            static ProjectData Build()
            {
                ProjectData data = BuildPartitionedProjectData(townRows: DisabledFloor());
                BindGridToRoot(data);
                SaveTiles(data);
                AddSignClass(data, TileClassId);
                return data;
            }
        }

        /// <summary>
        /// Live content can bring an object placed in an unloaded grid and an
        /// instance outside it that names that grid's content, even the new object.
        /// </summary>
        [TestCase("floor-1")]
        [TestCase("sign")]
        public void LiveContentReachingIntoGrid_ConstructsItsSavedObjectsToo(string targetId)
        {
            string save;
            using (var client = NeoTestSaveStack.ClientFromSchema(Build()))
            {
                client.LoadValuePartition(WorldPartitionKey);
                client.SetSaveValue(Constructed("sign", "sign-class", "floor-1", TilesListValueId));
                client.SetSaveValue(Constructed("saved-marker", "marker-class", targetId));
                client.EnsureWritableShadow(NeoValueOwnership.Save, "root-save-value");
                var root = (ObjectMemberValue)client.saveValues["root-save-value"];
                client.SetSaveValue(new ObjectMemberValue
                {
                    id = root.id,
                    classId = root.classId,
                    value = new Dictionary<string, string>(root.value!) { ["Marker"] = "saved-marker" },
                });
                save = client.SerializeSaveData();
            }

            using var again = NeoTestSaveStack.ClientFromSchema(Build());
            again.ApplyExternalSaveContent(save);

            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, again.LoadedValuePartitions);
            Assert.IsFalse(again.save.Get<NeoMemberClass>("Marker").Get<NeoMemberBool>("Enabled").value!.value);
            Assert.IsFalse(ReadEnabled(again, "sign"));

            static ProjectData Build()
            {
                ProjectData data = BuildPartitionedProjectData(townRows: DisabledFloor());
                BindGridToRoot(data);
                SaveTiles(data);
                PlaceMarker(data, "floor-1");
                ((ObjectMemberValue)data.values["root-assets-value"]).value!.Remove("Marker");
                data.values.Remove("marker");
                AddSignClass(data, TileClassId);
                return data;
            }
        }

        /// <summary>An argument can name a child that another instance outside every grid constructs, which no row stores.</summary>
        [Test]
        public void ConstructorArgumentOutsideEveryGrid_ReadsNoPartitionFile()
        {
            string child;
            using (var client = NeoTestSaveStack.ClientFromSchema(Build("floor-tile")))
                child = client.assets.Get<NeoMemberClass>("Box").Get<NeoMemberClass>("Inner").value!.id;
            var reads = new List<string>();

            using var again = NeoTestSaveStack.ClientFromSchema(Build(child, reads));

            Assert.IsTrue(MarkerEnabled(again));
            CollectionAssert.IsEmpty(reads);

            static ProjectData Build(string markerTarget, List<string>? reads = null)
            {
                ProjectData data = BuildPartitionedProjectData(reads: reads);
                PlaceMarker(data, markerTarget);
                data.classes["box-class"] = new NeoSchemaClass
                {
                    id = "box-class",
                    projectId = "project-a",
                    name = "Box",
                    schema = new Dictionary<string, string> { ["Inner"] = "inner-member", ["Enabled"] = "tile-instance-enabled-member" },
                };
                AddConstructor(data, "box-class", TargetArgument(TileClassId), EnabledOf(Argument));
                data.members["inner-member"] = new ClassMember
                {
                    id = "inner-member",
                    projectId = "project-a",
                    name = "Inner",
                    kind = MemberKind.Class,
                    DeclaredClassId = TileClassId,
                    Requirement = NeoMemberRequirementKind.Required,
                    defaultValue = new ObjectMemberValueBase { classId = TileClassId, value = new Dictionary<string, string>() },
                };
                data.members["box-member"] = new ClassMember
                {
                    id = "box-member",
                    projectId = "project-a",
                    name = "Box",
                    kind = MemberKind.Class,
                    DeclaredClassId = "box-class",
                };
                data.classes["root-class"].schema["Box"] = "box-member";
                data.values["box"] = Constructed("box", "box-class", "floor-tile");
                ((ObjectMemberValue)data.values["root-assets-value"]).value!["Box"] = "box";
                return data;
            }
        }

        [Test]
        public void ReferenceToObjectInsideGrid_LoadsOnlyThatGrid([Values] bool script, [Values] bool multi)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildWithDoor(multi));
            CollectionAssert.IsEmpty(client.LoadedValuePartitions);

            AssertDoorDisabled(client, script, multi);
            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
        }

        /// <summary>Clients of one project data share its rows, so a grid that one loads is there for the other.</summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ReferenceToObjectInsideGrid_AnotherClientLoadedTheGrid(bool script)
        {
            ProjectData data = BuildWithDoor(multi: false);
            using var first = NeoTestSaveStack.ClientFromSchema(data);
            using var second = NeoTestSaveStack.ClientFromSchema(data);
            first.LoadValuePartition(WorldPartitionKey);

            AssertDoorDisabled(second, script, multi: false);
        }

        [Test]
        public void ScriptNamingAnObjectInsideGrid_LoadsThatGrid()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildWithDoor(multi: false));

            Assert.IsFalse(ReadEnabled(client, DoorTileId));
            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
        }

        // NeoScript looks for a partition only under an id a project can hold.
        private const string DoorTileId = "0f7c1c5e-3f0b-4a55-9d0e-6f2f3c1f7a11";

        /// <summary>Assets.Door refers to a disabled tile in the town grid.</summary>
        private static ProjectData BuildWithDoor(bool multi)
        {
            ProjectData data = BuildPartitionedProjectData(withCave: true, townRows: new List<JObject>
            {
                PartitionRow(DoorTileId, TileClassId, new JObject { ["Enabled"] = "tile-enabled" }, TilesListValueId),
                PartitionRow("tile-enabled", null, false),
            });
            LookupMember member = TileReference("door-member", "Door");
            if (multi)
                member.Selection = NeoMemberSelectionKind.Multi;
            AddRootMember(data, member);
            data.values["door"] = new ArrayMemberValue { id = "door", value = new[] { DoorTileId } };
            ((ObjectMemberValue)data.values["root-assets-value"]).value!["Door"] = "door";
            return data;
        }

        private static void AssertDoorDisabled(NeoClient client, bool script, bool multi)
        {
            if (script)
            {
                FunctionWithReturnType getter = FieldGetter("root-assets-value", "Door");
                var result = (ReturnInstruction)getter.instructions[0];
                result.pointer = EnabledOf(multi ? KeyOf(result.pointer!, MemberKind.Int, 0) : result.pointer!);
                Assert.AreEqual(false, NSGetterEvaluator.Evaluate(getter, new NSGetterEvaluator.Context(client, null, null, NeoValueOwnership.Asset)));
            }
            else
            {
                NeoMemberLookup lookup = client.assets.Get<NeoMemberLookup>("Door");
                var door = (NeoMemberClass)(multi ? lookup.GetSelected()[0] : lookup.GetFirstSelected()!);
                Assert.IsFalse(door.Get<NeoMemberBool>("Enabled").value!.value);
            }
        }

        [Test]
        public void ConstructorArgumentInNoPartition_FailsTheLoad()
        {
            ProjectData data = BuildPartitionedProjectData(withCave: true);
            PlaceMarker(data, "deleted-tile");

            var error = Assert.Throws<System.InvalidOperationException>(() => NeoTestSaveStack.ClientFromSchema(data));
            StringAssert.Contains("Constructor argument references missing value 'deleted-tile'", error!.Message);
        }

        [Test]
        public void GridListener_LoadsNothingUntilContentIsRead()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            using var grid = GridNode(client, "town-grid");

            grid.OnChanged += _ => { };
            CollectionAssert.IsEmpty(client.LoadedValuePartitions);

            Assert.AreEqual(1, grid.Get<NeoMemberList>("Children").Count);
            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
        }

        [Test]
        public void CloneOfUnloadedGrid_CopiesItsContentIntoItsOwnPartition()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());

            string clone = client.CloneValueReference("town-grid");

            Assert.AreNotEqual("town-grid", clone);
            var root = (ObjectMemberValue)client.ResolveValueRow(clone)!;
            Assert.IsNull(root.mapKey);
            MemberValue children = client.ResolveValueRow(root.value!["Children"])!;
            string key = NeoClient.MakeWorldPartitionKey(clone);
            Assert.AreEqual(key, children.mapKey);
            string link = ((ArrayMemberValue)children).value!.Single();
            Assert.AreEqual(key, client.ResolveValueRow(link)!.mapKey);
            Assert.AreEqual(WorldPartitionKey, client.ResolveValueRow("town-grid-children")!.mapKey);
        }

        [Test]
        public void ClassDefaultGrid_LoadsThePartitionOfItsDeclaringClass()
        {
            ProjectData data = BuildPartitionedProjectData();
            const string defaultKey = "world:areas-class";
            data.members["default-grid-member"] = new ClassMember
            {
                id = "default-grid-member",
                projectId = "project-a",
                name = "Area",
                kind = MemberKind.Class,
                DeclaredClassId = GridClassId,
                defaultValue = new ObjectMemberValueBase
                {
                    classId = GridClassId,
                    value = new Dictionary<string, string> { ["Children"] = "default-children" },
                },
            };
            data.classes["areas-class"] = new NeoSchemaClass
            {
                id = "areas-class",
                projectId = "project-a",
                name = "Areas",
                schema = new Dictionary<string, string> { ["Area"] = "default-grid-member" },
            };
            JObject children = PartitionRow("default-children", null, new JArray());
            children["mapKey"] = defaultKey;
            data.valuePartitions = NeoTestExport.Partitions(new Dictionary<string, JToken>
            {
                [defaultKey] = new JObject { ["default-children"] = children },
                ["world:unrelated"] = new JObject(),
            });
            using var client = NeoTestSaveStack.ClientFromSchema(data);

            using var areas = NeoGeneratedTypesSupport.CreateWritableClassValue(client, "areas-class");
            var grid = areas.Get<NeoMemberClass>("Area");

            CollectionAssert.AreEqual(new[] { defaultKey }, client.LoadedValuePartitions);
            var copy = (ObjectMemberValue)client.ResolveValueRow(grid.value!.id)!;
            Assert.AreEqual(
                NeoClient.MakeWorldPartitionKey(copy.id),
                client.ResolveValueRow(copy.value!["Children"])!.mapKey);
        }

        [Test]
        public void LoadValuePartition_MergesRowsAndMembershipIndex()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());

            client.LoadValuePartition(WorldPartitionKey);

            Assert.IsTrue(client.IsValuePartitionLoaded(WorldPartitionKey));
            CollectionAssert.AreEquivalent(
                new[] { WorldPartitionKey }, client.LoadedValuePartitions);
            // The Children placement subtree merged in from the partition.
            Assert.IsTrue(client.values.ContainsKey("town-grid-children"));
            Assert.IsTrue(client.values.ContainsKey("floor-1"));
            Assert.AreEqual(WorldPartitionKey, client.values["floor-1"].mapKey);
            CollectionAssert.AreEqual(
                new[] { "floor-1" },
                client.GetUnorderedListEntryIds(TilesListValueId).ToArray());

            // Idempotent: a second load is a no-op, not a duplicate merge.
            Assert.DoesNotThrow(() => client.LoadValuePartition(WorldPartitionKey));
            CollectionAssert.AreEqual(
                new[] { "floor-1" },
                client.GetUnorderedListEntryIds(TilesListValueId).ToArray());
        }

        [Test]
        public async Task PreloadingCachesTheWorldFileWithoutActivatingIt()
        {
            var reads = new List<string>();
            ProjectData data = BuildPartitionedProjectData(reads: reads);
            await data.valuePartitions.PreloadWorldsAsync(default);
            Assert.IsTrue(data.valuePartitions.TryGetLoaded(WorldPartitionKey, out _));
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            CollectionAssert.IsEmpty(client.LoadedValuePartitions);
            client.LoadValuePartition(WorldPartitionKey);
            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, reads);
            Assert.IsTrue(client.values.ContainsKey("floor-1"));
        }

        [Test]
        public void PartitionFile_IsReadOncePerProjectData()
        {
            var reads = new List<string>();
            ProjectData data = BuildPartitionedProjectData(reads: reads);
            using var first = NeoTestSaveStack.ClientFromSchema(data);
            CollectionAssert.IsEmpty(reads, "Construction reads no named partition.");

            first.LoadValuePartition(WorldPartitionKey);
            first.UnloadValuePartition(WorldPartitionKey);
            using var second = NeoTestSaveStack.ClientFromSchema(data);
            second.LoadValuePartition(WorldPartitionKey);

            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, reads);
            Assert.IsTrue(data.valuePartitions.TryGetLoaded(WorldPartitionKey, out _));
            Assert.IsTrue(second.values.ContainsKey("floor-1"));
        }

        [Test]
        public void GridRead_AdoptsPartitionASiblingClientLoaded()
        {
            ProjectData data = BuildPartitionedProjectData();
            using var first = NeoTestSaveStack.ClientFromSchema(data);
            using var firstGrid = GridNode(first, "town-grid");
            Assert.AreEqual(1, firstGrid.Get<NeoMemberList>("Children").Count);

            // A client over the same schema adopts the rows its sibling
            // merged, so it has nothing left to load; loading again would
            // collide with those rows.
            using var second = NeoTestSaveStack.ClientFromSchema(data);
            Assert.IsTrue(second.IsValuePartitionLoaded(WorldPartitionKey));
            using var secondGrid = GridNode(second, "town-grid");
            Assert.AreEqual(1, secondGrid.Get<NeoMemberList>("Children").Count);
        }

        [Test]
        public void LoadValuePartition_UnknownKeyThrowsWithAvailableKeys()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());

            var exception = Assert.Throws<System.ArgumentOutOfRangeException>(
                () => client.LoadValuePartition("world:missing-grid"));
            StringAssert.Contains("world:missing-grid", exception!.Message);
            StringAssert.Contains(WorldPartitionKey, exception.Message);
        }

        [Test]
        public void MainValuesRow_WithPartitionStamp_IsRejectedLoudly()
        {
            var data = BuildPartitionedProjectData();
            data.values["floor-tile"].mapKey = WorldPartitionKey;

            var exception = Assert.Throws<System.InvalidOperationException>(
                () => NeoTestSaveStack.ClientFromSchema(data));
            StringAssert.Contains("floor-tile", exception!.Message);
            StringAssert.Contains(WorldPartitionKey, exception.Message);
        }

        [TestCase("world:$parentClass", "$parentClass")]
        [TestCase("world:$parent-x", "$parent-x")]
        [TestCase("$self", "$self")]
        public void StorageKey_WithUnknownTokenIsRejected(string storageKey, string token)
        {
            var data = BuildPartitionedProjectData();
            var client = NeoTestSaveStack.ClientFromSchema(data);
            var member = data.members["grid-children-member"];
            member.storageKey = storageKey;

            var exception = Assert.Throws<System.InvalidOperationException>(
                () => client.ResolveCreatedValueMapKey(member, null, "town-grid"));
            StringAssert.Contains($"unknown token '{token}'", exception!.Message);
        }

        // ------------------------------------------------------------------
        // Auto-load on grid content access.
        // ------------------------------------------------------------------

        [Test]
        public void GridPrimitiveResolution_AutoLoadsTheWorldPartition()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());

            var primitive = ResolvePrimitive(client);
            var tiles = primitive.GetTileProjections("background-layer", TileClassId);

            Assert.IsTrue(client.IsValuePartitionLoaded(WorldPartitionKey));
            Assert.AreEqual(1, tiles.Count);
            Assert.AreEqual(new Vector2Int(3, 4), tiles[0].Cell);
        }

        [Test]
        public void GridContentAccess_AfterUnload_ReloadsTransparently()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            var primitive = ResolvePrimitive(client);
            Assert.AreEqual(1, primitive.GetTileProjections("background-layer", TileClassId).Count);

            client.UnloadValuePartition(WorldPartitionKey);
            Assert.IsFalse(client.IsValuePartitionLoaded(WorldPartitionKey));

            // The same primitive keeps working: the query path re-ensures the
            // partition and rebuilds the spatial index.
            Assert.AreEqual(1, primitive.GetTileProjections("background-layer", TileClassId).Count);
            Assert.IsTrue(client.IsValuePartitionLoaded(WorldPartitionKey));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GridSubscription_SurvivesPartitionChangesWithoutAnotherQuery(bool reloadOwnPartition)
        {
            ProjectData data = BuildPartitionedProjectData(withUnrelatedPartition: true);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var primitive = ResolvePrimitive(client);
            var changes = new List<NeoTileGridChangedArgs>();
            using var subscription = primitive.OnChanged(changes.Add);

            if (reloadOwnPartition)
            {
                client.UnloadValuePartition(WorldPartitionKey);
                Assert.IsFalse(client.IsValuePartitionLoaded(WorldPartitionKey));
                client.LoadValuePartition(WorldPartitionKey);
            }
            else
            {
                client.LoadValuePartition("world:unrelated");
                client.UnloadValuePartition("world:unrelated");
            }

            client.SetSaveValue(new Vector2MemberValue
            {
                id = "floor-1-cell",
                value = new NeoVector2Value { x = 8, y = 9 },
            });

            Assert.AreEqual(1, changes.Count);
            CollectionAssert.AreEquivalent(new[] { new Vector2Int(3, 4) }, changes[0].TileLayers[0].CellsToClear);
            CollectionAssert.AreEquivalent(new[] { new Vector2Int(8, 9) }, changes[0].TileLayers[0].CellsToSetOrRefresh);
        }

        // ------------------------------------------------------------------
        // Unload.
        // ------------------------------------------------------------------

        [Test]
        public void UnloadValuePartition_DropsRowsAndMembershipIndex()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            client.LoadValuePartition(WorldPartitionKey);

            client.UnloadValuePartition(WorldPartitionKey);

            CollectionAssert.IsEmpty(client.LoadedValuePartitions);
            Assert.IsFalse(client.values.ContainsKey("town-grid-children"));
            Assert.IsFalse(client.values.ContainsKey("floor-1"));
            CollectionAssert.IsEmpty(client.GetUnorderedListEntryIds(TilesListValueId));
            // Main-partition rows are untouched: the grid root (nameable
            // without the placement subtree) and the referenced tile asset.
            Assert.IsTrue(client.values.ContainsKey("town-grid"));
            Assert.IsTrue(client.values.ContainsKey("floor-tile"));
        }

        [Test]
        public void PartitionLoadAndUnloadBuildAndTearDownVirtualPlacementRows()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            client.ProjectDataForRuntime.values["unrelated-malformed-root"] =
                new ObjectMemberValue
                {
                    id = "unrelated-malformed-root",
                    classId = TileClassId,
                    value = new Dictionary<string, string>(),
                    constructorArgs = new Dictionary<string, JToken?>(),
                    instanceConstructorId = null,
                };

            // Partition replay is scoped to its newly loaded roots; an
            // unrelated malformed sparse root must not poison the load.
            client.LoadValuePartition(WorldPartitionKey);
            var placementMember = (ClassMember)client.ProjectDataForRuntime.members[
                "tile-layer-link-tile-entry-member"];
            using var placement = new NeoMemberClass(
                client,
                placementMember,
                "floor-1");
            NeoMemberBool enabled = placement.Get<NeoMemberBool>("Enabled");
            string virtualId = enabled.value!.id;

            Assert.AreEqual(true, enabled.value.value);
            Assert.AreEqual(
                WorldPartitionKey,
                client.ResolveValueRow(virtualId)!.mapKey);

            client.UnloadValuePartition(WorldPartitionKey);
            Assert.IsNull(client.ResolveValueRow(virtualId));

            client.LoadValuePartition(WorldPartitionKey);
            Assert.AreEqual(
                true,
                ((BoolMemberValue)client.ResolveValueRow(virtualId)!).value);
        }

        [Test]
        public void UnloadValuePartition_NotLoadedThrows()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());

            var exception = Assert.Throws<System.InvalidOperationException>(
                () => client.UnloadValuePartition(WorldPartitionKey));
            StringAssert.Contains("not loaded", exception!.Message);
        }

        [Test]
        public void UnloadValuePartition_WithOverlayShadowThrows()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            client.LoadValuePartition(WorldPartitionKey);
            // Shadow an authored partition row into the save overlay — a
            // pending write the unload must refuse to strand.
            Assert.IsTrue(client.EnsureWritableShadow(NeoValueOwnership.Save, "floor-1"));

            var exception = Assert.Throws<System.InvalidOperationException>(
                () => client.UnloadValuePartition(WorldPartitionKey));
            StringAssert.Contains("floor-1", exception!.Message);
            StringAssert.Contains(WorldPartitionKey, exception.Message);
        }

        // ------------------------------------------------------------------
        // Overlay writes inherit the partition stamp.
        // ------------------------------------------------------------------

        [TestCase(NeoValueOwnership.Save)]
        [TestCase(NeoValueOwnership.Session)]
        public void FirstVirtualScalarWriteRetainsPartitionWithoutRebuildingDefaults(NeoValueOwnership ownership)
        {
            var data = BuildPartitionedProjectData();
            foreach (string key in new[] { "SortingOrder", "Unrelated" })
            {
                data.classes[TileLayerLinkClassId].schema[key] = key;
                data.members[key] = new IntMember
                {
                    id = key,
                    name = key,
                    kind = MemberKind.Int,
                    defaultValue = new NumberMemberValueBase { value = 70 },
                };
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.LoadValuePartition(WorldPartitionKey);
            using var link = new NeoMemberClassWritable(client,
                (ClassMember)data.members["grid-child-entry-member"], "background-link", ownership);
            var before = link.Get<NeoMemberInt>("SortingOrder").value!;
            var unrelated = link.Get<NeoMemberInt>("Unrelated").value!;
            Assert.AreEqual(WorldPartitionKey, before.mapKey);
            Assert.IsFalse(client.values.ContainsKey(before.id), "Exercise a virtual leaf, not an authored row.");
            int plans = 0;
            client.OnWritableValuesPublished += (_, plan) =>
            {
                plans++;
                Assert.That(plan.PreparedTileLayers, Is.Null.Or.Empty);
                Assert.That(plan.PreparedObjectLayers, Is.Null.Or.Empty);
            };
            foreach (int value in new[] { 70, 71 })
            {
                link.SetSerializedValue("SortingOrder", NeoValueWritePayload.FromValue(value));
                Assert.IsTrue(client.TryGetWritableValue(ownership, before.id, out NumberMemberValue? written));
                Assert.AreEqual(WorldPartitionKey, written!.mapKey);
                Assert.AreEqual(value, written.value);
                Assert.IsTrue(client.TryGetValue(unrelated.id, out MemberValue? after));
                Assert.AreSame(unrelated, after, "The sibling default must not be replayed.");
            }
            // The first write pins the sparse default through the plan even
            // though the value is unchanged; the second stores in place.
            Assert.AreEqual(1, plans);
        }

        [Test]
        public void SaveShadow_OfAuthoredPartitionRow_InheritsTheStamp()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            client.LoadValuePartition(WorldPartitionKey);

            Assert.IsTrue(client.EnsureWritableShadow(NeoValueOwnership.Save, "floor-1-cell"));

            Assert.IsTrue(client.saveValues.TryGetValue("floor-1-cell", out var shadow));
            Assert.AreEqual(WorldPartitionKey, shadow!.mapKey);
        }

        [Test]
        public void CreatedMemberRow_InheritsTheContainerStamp()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            client.LoadValuePartition(WorldPartitionKey);

            client.SetSaveValue(new ObjectMemberValue
            {
                id = "painted-1",
                classId = TileClassId,
                containerId = TilesListValueId,
                value = new Dictionary<string, string>(),
            });

            Assert.AreEqual(WorldPartitionKey, client.saveValues["painted-1"].mapKey);
            CollectionAssert.AreEqual(
                new[] { "floor-1", "painted-1" },
                client.GetUnorderedListEntryIds(TilesListValueId).ToArray());
        }

        [Test]
        public void RemovalTombstone_OfPartitionRow_InheritsTheStamp()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            client.LoadValuePartition(WorldPartitionKey);

            client.WriteRemovalTombstone(NeoValueOwnership.Save, "floor-1");

            Assert.IsTrue(client.saveValues.TryGetValue("floor-1", out var tombstone));
            Assert.IsTrue(tombstone!.IsRemoved);
            Assert.AreEqual(WorldPartitionKey, tombstone.mapKey);
        }

        [Test]
        public void MainPartitionWrites_StayUnstamped()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());

            client.SetSaveValue(new StringMemberValue
            {
                id = "plain-save-row",
                value = "hello",
            });

            Assert.IsNull(client.saveValues["plain-save-row"].mapKey);
        }

        [Test]
        public void SaveRoundTrip_PreservesTheStamp()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildPartitionedProjectData());
            client.LoadValuePartition(WorldPartitionKey);
            client.WriteRemovalTombstone(NeoValueOwnership.Save, "floor-1");

            string serialized = client.SerializeSaveData();
            var save = LocalGameSaveLoader.Load(serialized);
            Assert.IsTrue(save.TryDeserializeValues(out var rows));
            Assert.AreEqual(WorldPartitionKey, rows["floor-1"].mapKey);
        }

        // ------------------------------------------------------------------
        // Commit split.
        // ------------------------------------------------------------------

        [Test]
        public void Split_UnstampedOverlay_PassesThroughZeroCopy()
        {
            var merged = NeoSaveValues.FromTypedValues(new Dictionary<string, MemberValue>
            {
                ["row-a"] = new StringMemberValue { id = "row-a", value = "x" },
            });

            var (mainValues, partitions) = NeoSaveValuePartitions.Split(merged);

            Assert.IsNull(partitions);
            Assert.AreSame(merged, mainValues);
        }

        [Test]
        public void Split_RoutesRowsByStamp()
        {
            var merged = NeoSaveValues.FromTypedValues(new Dictionary<string, MemberValue>
            {
                ["row-a"] = new StringMemberValue { id = "row-a", value = "x" },
                ["row-b"] = new ObjectMemberValue
                {
                    id = "row-b",
                    mapKey = WorldPartitionKey,
                    value = new Dictionary<string, string>(),
                },
            });

            var (mainValues, partitions) = NeoSaveValuePartitions.Split(merged);

            var mainObject = (JObject)mainValues.Raw;
            Assert.IsNotNull(mainObject["row-a"]);
            Assert.IsNull(mainObject["row-b"]);
            Assert.IsNotNull(partitions);
            CollectionAssert.AreEquivalent(new[] { WorldPartitionKey }, partitions!.Keys);
            var partitionObject = (JObject)partitions[WorldPartitionKey].Raw;
            Assert.IsNotNull(partitionObject["row-b"]);
        }

        [Test]
        public async Task CommitRequest_SplitsTheOverlayByPartition()
        {
            var api = new FakeApiClient();
            var local = new NeoInMemoryLocalSaveStore();
            var store = new NeoProjectStore(
                dataSource: NeoTestExport.Source(NeoSaveTestSupport.ProjectJson),
                localStore: local,
                apiClient: api,
                targetReleaseChannelId: NeoSaveTestSupport.TargetChannel);
            await store.LoadAsync();
            api.commitResults.Enqueue(
                NeoCommitResult.Committed(NeoSaveTestSupport.Remote("save-1", "head-1")));

            var sync = store.CreateNew("save-1");
            string values =
                "{\"main-row\":{\"id\":\"main-row\",\"createdAt\":1,\"updatedAt\":1,\"value\":\"x\"}," +
                "\"world-row\":{\"id\":\"world-row\",\"createdAt\":1,\"updatedAt\":1," +
                "\"mapKey\":\"" + WorldPartitionKey + "\",\"value\":\"y\"}}";
            await sync.CommitSaveContentAsync(
                NeoSaveTestSupport.SaveContent("Local", values), replaceSnapshot: false);

            Assert.That(api.commits, Has.Count.EqualTo(1));
            var request = api.commits[0].request;
            var mainObject = (JObject)request.values.Raw;
            Assert.IsNotNull(mainObject["main-row"]);
            Assert.IsNull(mainObject["world-row"], "Stamped rows leave the main overlay.");
            Assert.IsNotNull(request.valuePartitions);
            CollectionAssert.AreEquivalent(
                new[] { WorldPartitionKey }, request.valuePartitions!.Keys);
            Assert.IsNotNull(((JObject)request.valuePartitions[WorldPartitionKey].Raw)["world-row"]);
        }

        // ------------------------------------------------------------------
        // Fixture.
        // ------------------------------------------------------------------

        /// <summary>Tile resolution requires a generated-value factory for
        /// the tile type; queries otherwise mirror production wiring.</summary>
        /// <summary>
        /// The authored ownership map is built once at construction over the
        /// main map. A Save-declared unordered list inside a partition (a
        /// world grid's placed objects) only becomes reachable when the
        /// partition merges, so the map must be rebuilt on load — and forget
        /// those rows on unload. Neowyn's authored boulder threw "Cannot
        /// mutate value ... because it is not save-owned" from ApplyDamage
        /// because the walk never saw its partition-resident container.
        /// </summary>
        [Test]
        public void PartitionLoad_ClassifiesSaveDeclaredEntries_AndUnloadForgetsThem()
        {
            ProjectData data = BuildPartitionedProjectData();
            data.members["tile-layer-link-tiles-member"].Storage = NeoMemberStorage.Save;
            BindGridToRoot(data);
            var client = NeoTestSaveStack.ClientFromSchema(data);

            // The load follows the constructor's own ownership pass.
            client.LoadValuePartition(WorldPartitionKey);
            AssertOwnership(client, "floor-1", NeoValueOwnership.Save);
            AssertOwnership(client, "floor-1-cell", NeoValueOwnership.Save);
            AssertOwnership(client, "background-link", NeoValueOwnership.Asset);

            client.UnloadValuePartition(WorldPartitionKey);
            Assert.IsFalse(client.TryGetValueOwnership("floor-1", out _));

            client.LoadValuePartition(WorldPartitionKey);
            AssertOwnership(client, "floor-1", NeoValueOwnership.Save);

            // The throwing path (NeoScriptExecutor.EnsureWritableRow) consults
            // exactly this ownership answer before staging a Save write.
            Assert.IsTrue(client.EnsureWritableShadow(NeoValueOwnership.Save, "floor-1"));
            Assert.IsTrue(client.saveValues.TryGetValue("floor-1", out var shadow));
            Assert.AreEqual(WorldPartitionKey, shadow!.mapKey);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LaterPartitionInheritsStorageAcrossAnUnorderedContainer(bool loadEntryFirst)
        {
            var data = BuildPartitionedProjectData(withCave: true, caveRows: new List<JObject>
            {
                PartitionRow("late-tile", TileClassId, new JObject { ["Cell"] = "late-cell" }, TilesListValueId),
                PartitionRow("late-cell", null, new JObject { ["x"] = 8, ["y"] = 5 }),
            });
            data.members["tile-layer-link-tiles-member"].Storage = NeoMemberStorage.Save;
            BindGridToRoot(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.LoadValuePartition(loadEntryFirst ? CavePartitionKey : WorldPartitionKey);
            client.LoadValuePartition(loadEntryFirst ? WorldPartitionKey : CavePartitionKey);
            AssertOwnership(client, "late-tile", NeoValueOwnership.Save);
            AssertOwnership(client, "late-cell", NeoValueOwnership.Save);
            client.UnloadValuePartition(CavePartitionKey);
            Assert.IsFalse(client.TryGetValueOwnership("late-cell", out _));
            AssertOwnership(client, "floor-1-cell", NeoValueOwnership.Save);
            client.LoadValuePartition(CavePartitionKey);
            AssertOwnership(client, "late-cell", NeoValueOwnership.Save);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LoadingLinkedAreasMatchesIndexingTheMountedRows(bool resolvesDictionaryKey)
        {
            ProjectData Schema()
            {
                var data = BuildPartitionedProjectData(withCave: true, townRows: new List<JObject>
                {
                    PartitionRow("background-link", TileLayerLinkClassId,
                        new JObject { ["Tiles"] = TilesListValueId, ["Title"] = "cave-title" }),
                }, caveRows: new List<JObject> { PartitionRow("cave-title", null, "Cave") });
                BindGridToRoot(data);
                data.classes[TileLayerLinkClassId].schema["Title"] = "grid-title-member";
                data.members["grid-title-member"].Storage = NeoMemberStorage.Save;
                data.members["tile-layer-link-tiles-member"].Storage = NeoMemberStorage.Save;
                if (resolvesDictionaryKey)
                    data.values["map"] = new ObjectMemberValue
                    {
                        id = "map",
                        value = new Dictionary<string, string> { ["floor-1-cell"] = "town-grid" },
                    };
                return data;
            }

            using var client = NeoTestSaveStack.ClientFromSchema(Schema());
            // Build the reverse index while neither area is present.
            Assert.IsEmpty(client.InferMemberParents("floor-1-cell"));
            client.LoadValuePartition(WorldPartitionKey);
            CollectionAssert.AreEqual(new[] { WorldPartitionKey }, client.LoadedValuePartitions);
            Assert.That(client.InferMemberParents("floor-1-cell").Select(pair => pair.Key),
                Is.EqualTo(resolvesDictionaryKey ? new[] { "map", "floor-1" } : new[] { "floor-1" }));
            client.LoadValuePartition(CavePartitionKey);
            AssertOwnership(client, "cave-title", NeoValueOwnership.Save);

            var mounted = Schema();
            foreach (var key in new[] { WorldPartitionKey, CavePartitionKey })
                foreach (var pair in mounted.valuePartitions.Load(key).Rows)
                    mounted.values.Add(pair.Key, pair.Value);
            using var full = NeoTestSaveStack.ClientFromSchema(mounted);
            void Compare()
            {
                CollectionAssert.AreEquivalent(full.AuthoredIndexes.ownership, client.AuthoredIndexes.ownership);
                CollectionAssert.AreEquivalent(full.AuthoredIndexes.storageRoots, client.AuthoredIndexes.storageRoots);
                CollectionAssert.AreEquivalent(full.AuthoredIndexes.storedSlots.Select(pair => (pair.Key, pair.Value.id)),
                    client.AuthoredIndexes.storedSlots.Select(pair => (pair.Key, pair.Value.id)));
                foreach (string id in mounted.values.Keys)
                    CollectionAssert.AreEqual(full.InferMemberParents(id).Select(pair => pair.Key),
                        client.InferMemberParents(id).Select(pair => pair.Key), id);
            }
            Compare();
            client.UnloadValuePartition(CavePartitionKey);
            Assert.IsFalse(client.TryGetValueOwnership("cave-title", out _));
            client.InferMemberParents("cave-title").ToArray();
            client.LoadValuePartition(CavePartitionKey);
            Compare();
        }

        private static void AssertOwnership(NeoClient client, string valueId, NeoValueOwnership expected)
        {
            Assert.IsTrue(client.TryGetValueOwnership(valueId, out var ownership), valueId);
            Assert.AreEqual(expected, ownership, valueId);
        }

        private static void BindGridToRoot(ProjectData data, string gridValueId = "town-grid")
        {
            data.classes["root-class"].schema["Grid"] = "root-grid-member";
            data.members["root-grid-member"] = new ClassMember
            {
                id = "root-grid-member",
                projectId = "project-a",
                name = "Grid",
                kind = MemberKind.Class,
                DeclaredClassId = GridClassId,
            };
            ((ObjectMemberValue)data.values["root-assets-value"]).value["Grid"] = gridValueId;
        }

        /// <summary>Stores <c>new Marker(target)</c> in Assets. It copies its target's Enabled.</summary>
        private static void PlaceMarker(ProjectData data, string targetId)
        {
            const string classId = "marker-class";
            data.classes[classId] = new NeoSchemaClass
            {
                id = classId,
                projectId = "project-a",
                name = "Marker",
                schema = new Dictionary<string, string> { ["Enabled"] = "tile-instance-enabled-member" },
            };
            AddConstructor(data, classId, TargetArgument(TileClassId), EnabledOf(Argument));
            data.members["marker-member"] = new ClassMember
            {
                id = "marker-member",
                projectId = "project-a",
                name = "Marker",
                kind = MemberKind.Class,
                DeclaredClassId = classId,
            };
            data.classes["root-class"].schema["Marker"] = "marker-member";
            data.values["marker"] = Constructed("marker", classId, targetId);
            ((ObjectMemberValue)data.values["root-assets-value"]).value!["Marker"] = "marker";
        }

        /// <summary>Makes the marker <c>new Marker(stop)</c>, which copies Enabled from the object <c>stop.Door</c> names.</summary>
        private static void PlaceMarkerThroughStop(ProjectData data, string doorId)
        {
            data.classes["stop-class"] = new NeoSchemaClass
            {
                id = "stop-class",
                projectId = "project-a",
                name = "Stop",
                schema = new Dictionary<string, string> { ["Door"] = "door-member" },
            };
            data.members["door-member"] = TileReference("door-member", "Door");
            data.values["stop"] = new ObjectMemberValue
            {
                id = "stop",
                classId = "stop-class",
                value = new Dictionary<string, string> { ["Door"] = "door" },
            };
            data.values["door"] = new ArrayMemberValue { id = "door", value = new[] { doorId } };
            AddConstructor(data, "marker-class", TargetArgument("stop-class"), EnabledOf(KeyOf(Argument, MemberKind.String, "Door")));
            ((ObjectMemberValue)data.values["marker"]).constructorArgs!["__arg_0__"] = "stop";
        }

        private static void AddRootMember(ProjectData data, Member member)
        {
            member.projectId = "project-a";
            data.members[member.id] = member;
            data.classes["root-class"].schema[member.name] = member.id;
        }

        /// <summary>A tile whose effect sets the save root's Flag.</summary>
        private static void AddGlowClass(ProjectData data)
        {
            data.members["glow-effect"] = new NSFunctionMember
            {
                id = "glow-effect",
                projectId = "project-a",
                name = "Glow",
                kind = MemberKind.NSFunction,
                code = "",
                Effect = NeoEffectKind.Auto,
                Dispatch = NeoFunctionDispatchKind.Synchronous,
                returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                argumentTypes = System.Array.Empty<FunctionArgumentTypeInfo>(),
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        Parameter("__this__", new PrimitiveTypeInfo { type = MemberKind.Null, required = true }),
                        Parameter("__root__", new PrimitiveTypeInfo { type = MemberKind.Null, required = true }),
                    },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = new Instruction[]
                    {
                        new AssignInstruction
                        {
                            type = InstructionKind.Assign,
                            operatorValue = "=",
                            target = new WriteTarget
                            {
                                pointer = KeyOf(new ReferencePointer { type = PointerKind.Reference, valueId = "root-save-value" }, MemberKind.String, "Flag"),
                                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true },
                                writability = WritabilityKind.Save,
                            },
                            pointer = new ValuePointer
                            {
                                type = PointerKind.Value,
                                value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true }, value = true },
                            },
                        },
                    },
                },
            };
            data.classes["glow-class"] = new NeoSchemaClass
            {
                id = "glow-class",
                projectId = "project-a",
                name = "Glow",
                extendsClassId = TileClassId,
                schema = new Dictionary<string, string> { ["Glow"] = "glow-effect" },
            };
        }

        /// <summary>A tile whose constructor copies Enabled from an instance of <paramref name="targetClassId"/>.</summary>
        private static void AddSignClass(ProjectData data, string targetClassId)
        {
            data.classes["sign-class"] = new NeoSchemaClass
            {
                id = "sign-class",
                projectId = "project-a",
                name = "Sign",
                extendsClassId = TileClassId,
                schema = new Dictionary<string, string>(),
            };
            AddConstructor(data, "sign-class", TargetArgument(targetClassId), EnabledOf(Argument));
        }

        private static JObject SignRow(string targetId)
        {
            JObject sign = PartitionRow("sign", "sign-class", new JObject(), TilesListValueId);
            sign["instanceConstructorId"] = "sign-class-constructor";
            sign["constructorArgs"] = new JObject { ["__arg_0__"] = targetId };
            return sign;
        }

        /// <summary>floor-1 with Enabled set to false, which is true by default.</summary>
        private static List<JObject> DisabledFloor() => new()
        {
            PartitionRow("floor-1", TileClassId, new JObject { ["Cell"] = "floor-1-cell", ["Enabled"] = "floor-1-enabled" }, TilesListValueId),
            PartitionRow("floor-1-enabled", null, false),
        };

        private static ObjectMemberValue Constructed(string id, string classId, string targetId, string? containerId = null) => new()
        {
            id = id,
            classId = classId,
            containerId = containerId,
            value = new Dictionary<string, string>(),
            instanceConstructorId = classId + "-constructor",
            constructorArgs = new Dictionary<string, JToken?> { ["__arg_0__"] = targetId },
        };

        private static LookupMember TileReference(string id, string name) => new()
        {
            id = id,
            projectId = "project-a",
            name = name,
            kind = MemberKind.Lookup,
            declaredTypeInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = TileClassId },
        };

        private static void SaveTiles(ProjectData data)
        {
            data.members["tile-layer-link-tiles-member"].Storage = NeoMemberStorage.Save;
            data.classes[TileClassId].system = null;
        }

        private static bool MarkerEnabled(NeoClient client) =>
            client.assets.Get<NeoMemberClass>("Marker").Get<NeoMemberBool>("Enabled").value!.value == true;

        private static bool ReadEnabled(NeoClient client, string valueId) =>
            (bool)NSGetterEvaluator.Evaluate(
                FieldGetter(valueId, "Enabled"), new NSGetterEvaluator.Context(client, null, null, NeoValueOwnership.Asset))!;

        private static FunctionArgumentTypeInfo TargetArgument(string classId) => new()
        {
            name = "target",
            type = MemberKind.Class,
            required = true,
            classId = classId,
        };

        /// <summary>Gives a class the constructor <c>class(target) { Enabled = source; }</c>.</summary>
        private static void AddConstructor(ProjectData data, string classId, FunctionArgumentTypeInfo target, Pointer source)
        {
            string id = classId + "-constructor";
            data.classes[classId].requiredConstructorId = id;
            data.constructors[id] = new ConstructorRecord
            {
                id = id,
                projectId = "project-a",
                classId = classId,
                argumentTypes = new[] { target },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        Parameter("__this__", new ClassTypeInfo { type = MemberKind.Class, required = true, classId = classId }),
                        Parameter("__root__", new ClassTypeInfo { type = MemberKind.Class, required = true, classId = "__root__" }),
                        Parameter("__arg_0__", target),
                    },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = new Instruction[]
                    {
                        new AssignInstruction
                        {
                            type = InstructionKind.Assign,
                            operatorValue = "=",
                            target = new WriteTarget
                            {
                                pointer = EnabledOf(new VariablePointer { type = PointerKind.Variable, variableId = "__this__" }),
                                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Bool, required = true },
                            },
                            pointer = source,
                        },
                    },
                },
            };
        }

        private static Pointer Argument => new VariablePointer { type = PointerKind.Variable, variableId = "__arg_0__" };

        private static Pointer EnabledOf(Pointer owner) => KeyOf(owner, MemberKind.String, "Enabled");

        private static Pointer KeyOf(Pointer owner, MemberKind keyKind, JToken key) => new KeyOfPointer
        {
            type = PointerKind.KeyOf,
            keyOf = new KeyOf
            {
                pointer = owner,
                key = new ValuePointer
                {
                    type = PointerKind.Value,
                    value = new Value { typeInfo = new PrimitiveTypeInfo { type = keyKind, required = true }, value = key },
                },
            },
        };

        private static Variable Parameter(string id, TypeInfo type) => new()
        {
            id = id,
            typeInfo = type,
        };

        private static FunctionWithReturnType FieldGetter(string valueId, string key) => new()
        {
            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
            parameters = new Variable[0],
            typeInfo = new UnknownTypeInfo { type = MemberKind.Unknown },
            instructions = new Instruction[]
            {
                new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = new KeyOfPointer
                    {
                        type = PointerKind.KeyOf,
                        keyOf = new KeyOf
                        {
                            pointer = new ReferencePointer { type = PointerKind.Reference, valueId = valueId },
                            key = new ValuePointer
                            {
                                type = PointerKind.Value,
                                value = new Value
                                {
                                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                                    value = new JValue(key),
                                },
                            },
                        },
                    },
                },
            },
        };

        private static NeoMemberClass GridNode(NeoClient client, string gridValueId) =>
            new(client, (ClassMember)client.members["area-member"], gridValueId);

        private static NeoReadOnlyTileGridPrimitive ResolvePrimitive(NeoClient client)
        {
            var readOnlyFactories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [TileClassId] = (resolvedClient, node) => new TestTile(resolvedClient, node),
            };
            return NeoReadOnlyTileGridPrimitive.Resolve(
                client,
                "town-grid",
                readOnlyFactories,
                new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>());
        }

        private sealed class TestTile : NeoGeneratedClassValue
        {
            public TestTile(NeoClient client, NeoMemberClass node)
                : base(client, node, TileClassId)
            {
            }
        }

        /// <summary>
        /// A grid whose <c>Children</c> placement subtree ships in
        /// <c>valuePartitions["world:town-grid"]</c> (keyed on the grid's
        /// value id): Children list → tile layer link → unordered
        /// Tiles list ← one raw tile row carrying Cell. The grid root row
        /// itself lives in the MAIN partition (unstamped).
        /// A class-default tile sample also stays in the main partition.
        /// </summary>
        private static ProjectData BuildPartitionedProjectData(
            bool withUnrelatedPartition = false,
            bool withCave = false,
            List<string>? reads = null,
            List<JObject>? townRows = null,
            List<JObject>? caveRows = null)
        {
            var rootClass = new NeoSchemaClass
            {
                id = "root-class",
                projectId = "project-a",
                name = "Root",
                schema = new Dictionary<string, string>(),
            };
            var gridClass = new NeoSchemaClass
            {
                id = GridClassId,
                projectId = "project-a",
                name = "Grid",
                schema = new Dictionary<string, string>
                {
                    ["Children"] = "grid-children-member",
                    ["Title"] = "grid-title-member",
                },
            };
            var tileClass = new NeoSchemaClass
            {
                id = TileClassId,
                projectId = "project-a",
                name = "Tile",
                schema = new Dictionary<string, string>
                {
                    ["Cell"] = "tile-instance-cell-member",
                    ["Enabled"] = "tile-instance-enabled-member",
                },
                system = JObject.FromObject(new { worldKind = "tile" }),
            };
            var tileLayerClass = new NeoSchemaClass
            {
                id = TileLayerClassId,
                projectId = "project-a",
                name = "Background",
                extendsClassId = TileLayerBaseClassId,
                schema = new Dictionary<string, string>(),
            };
            var tileLayerBaseClass = new NeoSchemaClass
            {
                id = TileLayerBaseClassId,
                projectId = "project-a",
                name = "Neo Tile Layer",
                schema = new Dictionary<string, string>(),
                Modifier = NeoClassModifierKind.Abstract,
                system = JObject.FromObject(new { worldKind = "tileLayer" }),
            };
            var tileLayerLinkBaseClass = new NeoSchemaClass
            {
                id = TileLayerLinkBaseClassId,
                projectId = "project-a",
                name = "Neo Tile Layer Link",
                Modifier = NeoClassModifierKind.Abstract,
                schema = new Dictionary<string, string>
                {
                    ["Tiles"] = "tile-layer-link-tiles-member",
                },
                system = JObject.FromObject(new { worldKind = "tileLayerLink" }),
            };
            var tileLayerLinkClass = new NeoSchemaClass
            {
                id = TileLayerLinkClassId,
                projectId = "project-a",
                name = "Tile Layer Link",
                extendsClassId = TileLayerLinkBaseClassId,
                schema = new Dictionary<string, string>(),
            };

            JObject floorPlacement = PartitionRow(
                "floor-1",
                TileClassId,
                new JObject
                {
                    ["Cell"] = "floor-1-cell",
                },
                containerId: TilesListValueId);

            var partition = new JObject
            {
                ["town-grid-children"] = PartitionRow(
                    "town-grid-children", null, new JArray("background-link")),
                ["background-link"] = PartitionRow(
                    "background-link",
                    TileLayerLinkClassId,
                    new JObject
                    {
                        ["Tiles"] = TilesListValueId,
                    }),
                [TilesListValueId] = PartitionRow(TilesListValueId, null, new JArray()),
                ["floor-1"] = floorPlacement,
                ["floor-1-cell"] = PartitionRow(
                    "floor-1-cell", null, new JObject { ["x"] = 3, ["y"] = 4 }),
            };
            foreach (JObject row in townRows ?? new List<JObject>())
                partition[(string)row["id"]!] = row;
            var partitions = new Dictionary<string, JToken> { [WorldPartitionKey] = partition };
            if (withUnrelatedPartition)
                partitions["world:unrelated"] = new JObject();
            if (withCave)
            {
                var cave = new JObject
                {
                    ["cave-children"] = PartitionRow("cave-children", null, new JArray("cave-link")),
                    ["cave-link"] = PartitionRow("cave-link", TileLayerLinkClassId, new JObject { ["Tiles"] = "cave-tiles" }),
                    ["cave-tiles"] = PartitionRow("cave-tiles", null, new JArray()),
                };
                foreach (JObject row in caveRows ?? new List<JObject>())
                    cave[(string)row["id"]!] = row;
                foreach (JProperty row in cave.Properties())
                    row.Value["mapKey"] = CavePartitionKey;
                partitions[CavePartitionKey] = cave;
            }

            var data = new ProjectData
            {
                project = new Project
                {
                    id = "project-a",
                    _id = "project-a",
                    name = "Partition Test",
                    rootAssetsMemberId = "root-assets",
                    rootSaveFileMemberId = "root-save",
                    rootSessionMemberId = "root-session",
                },
                members = new Dictionary<string, NeoCompose.Runtime.Json.Member>
                {
                    ["root-assets"] = RootMember("root-assets", "root-assets-value", rootClass.id),
                    ["root-save"] = RootMember("root-save", "root-save-value", rootClass.id),
                    ["root-session"] = RootMember("root-session", "root-session-value", rootClass.id),
                    ["grid-children-member"] = new ListMember
                    {
                        id = "grid-children-member",
                        projectId = "project-a",
                        name = "Children",
                        kind = MemberKind.List,
                        entryMemberId = "grid-child-entry-member",
                        storageKey = "world:$parent",
                    },
                    ["grid-title-member"] = new StringMember
                    {
                        id = "grid-title-member",
                        projectId = "project-a",
                        name = "Title",
                        kind = MemberKind.String,
                        Format = NeoStringFormatKind.Plain,
                    },
                    ["areas-member"] = new ListMember
                    {
                        id = "areas-member",
                        projectId = "project-a",
                        name = "Areas",
                        kind = MemberKind.List,
                        entryMemberId = "area-member",
                    },
                    ["area-member"] = new ClassMember
                    {
                        id = "area-member",
                        projectId = "project-a",
                        name = "Area",
                        kind = MemberKind.Class,
                        DeclaredClassId = GridClassId,
                    },
                    ["grid-child-entry-member"] = new ClassMember
                    {
                        id = "grid-child-entry-member",
                        projectId = "project-a",
                        name = "Child",
                        kind = MemberKind.Class,
                        DeclaredClassId = TileLayerLinkClassId,
                    },
                    ["tile-instance-cell-member"] = new Vector2IntMember
                    {
                        id = "tile-instance-cell-member",
                        projectId = "project-a",
                        name = "Cell",
                        kind = MemberKind.Vector2Int,
                        Requirement = NeoMemberRequirementKind.Required,
                        defaultValue = new Vector2MemberValueBase
                        {
                            value = new NeoVector2Value { x = 0, y = 0 },
                        },
                    },
                    ["tile-instance-enabled-member"] = new BoolMember
                    {
                        id = "tile-instance-enabled-member",
                        projectId = "project-a",
                        name = "Enabled",
                        kind = MemberKind.Bool,
                        Requirement = NeoMemberRequirementKind.Required,
                        defaultValue = new BoolMemberValueBase { value = true },
                    },
                    ["tile-layer-link-tiles-member"] = new ListMember
                    {
                        id = "tile-layer-link-tiles-member",
                        projectId = "project-a",
                        name = "Tiles",
                        kind = MemberKind.List,
                        entryMemberId = "tile-layer-link-tile-entry-member",
                        ListKind = NeoListKind.Unordered,
                    },
                    ["tile-layer-link-tile-entry-member"] = new ClassMember
                    {
                        id = "tile-layer-link-tile-entry-member",
                        projectId = "project-a",
                        name = "Tile",
                        kind = MemberKind.Class,
                        DeclaredClassId = TileClassId,
                    },
                },
                values = new Dictionary<string, MemberValue>
                {
                    ["root-assets-value"] = ObjectValue("root-assets-value", rootClass.id),
                    ["root-save-value"] = ObjectValue("root-save-value", rootClass.id),
                    ["root-session-value"] = ObjectValue("root-session-value", rootClass.id),
                    // The grid ROOT + its light metadata live in the main
                    // partition (unstamped): only the Children placement subtree
                    // is partitioned.
                    ["town-grid"] = new ObjectMemberValue
                    {
                        id = "town-grid",
                        classId = GridClassId,
                        value = new Dictionary<string, string>
                        {
                            ["Children"] = "town-grid-children",
                            ["Title"] = "town-title",
                        },
                    },
                    ["town-title"] = new StringMemberValue { id = "town-title", value = "Town" },
                    ["floor-tile"] = ObjectValue("floor-tile", TileClassId),
                },
                valuePartitions = NeoTestExport.Partitions(partitions, reads),
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [GridClassId] = gridClass,
                    [TileClassId] = tileClass,
                    [TileLayerBaseClassId] = tileLayerBaseClass,
                    [TileLayerClassId] = tileLayerClass,
                    [TileLayerLinkBaseClassId] = tileLayerLinkBaseClass,
                    [TileLayerLinkClassId] = tileLayerLinkClass,
                },
                internalRecordRelations = new Dictionary<string, InternalRecordRelation>
                {
                    ["grid-background-layer"] = ClassRelation(
                        "grid-background-layer",
                        InternalRecordRelationKinds.WorldGridTileLayer,
                        GridClassId,
                        TileLayerClassId,
                        "a0"),
                    ["background-link-target"] = ClassRelation(
                        "background-link-target",
                        InternalRecordRelationKinds.WorldTileLayerLinkTarget,
                        TileLayerLinkClassId,
                        TileLayerClassId),
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            };
            if (withCave)
            {
                data.values["cave-grid"] = new ObjectMemberValue
                {
                    id = "cave-grid",
                    classId = GridClassId,
                    value = new Dictionary<string, string> { ["Children"] = "cave-children" },
                };
                data.values["areas"] = new ArrayMemberValue
                {
                    id = "areas",
                    value = new[] { "town-grid", "cave-grid" },
                };
            }
            return data.WithUserRoot();
        }

        private static InternalRecordRelation ClassRelation(
            string id,
            string relationKind,
            string sourceClassId,
            string targetClassId,
            string? orderKey = null)
        {
            return new InternalRecordRelation
            {
                id = id,
                projectId = "project-a",
                relationKind = relationKind,
                sourceRecordKind = "class",
                sourceRecordId = sourceClassId,
                targetRecordKind = "class",
                targetRecordId = targetClassId,
                orderKey = orderKey,
                createdAt = "2026-07-17T00:00:00.000Z",
                updatedAt = "2026-07-17T00:00:00.000Z",
            };
        }

        private static JObject PartitionRow(
            string id,
            string? classId,
            JToken value,
            string? containerId = null)
        {
            var row = new JObject
            {
                ["id"] = id,
                ["createdAt"] = 1,
                ["updatedAt"] = 1,
                ["mapKey"] = WorldPartitionKey,
                ["value"] = value,
            };
            if (classId is not null)
                row["classId"] = classId;
            if (containerId is not null)
                row["containerId"] = containerId;
            return row;
        }

        private static ClassMember RootMember(
            string id,
            string valueId,
            string classId)
        {
            return new ClassMember
            {
                id = id,
                projectId = "project-a",
                name = id,
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                valueId = valueId,
                DeclaredClassId = classId,
            };
        }

        private static ObjectMemberValue ObjectValue(string id, string classId)
        {
            return new ObjectMemberValue
            {
                id = id,
                classId = classId,
                value = new Dictionary<string, string>(),
            };
        }
    }
}
