// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

using System.IO;
using System.Linq;
using System.Collections.Generic;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Tilemaps;
using HelloWorld.Assets.Scripts;
using HelloWorld.Assets.Scripts.Neo;

namespace HelloWorld.Assets.Tests
{
    /// <summary>
    /// Sample-level tests for the generated <see cref="HelloWorldNeo"/> client and the
    /// menu's reachability. Gameplay behavior lives in
    /// <see cref="HelloWorldGameplayTests"/>.
    /// </summary>
    public class HelloWorldSampleTests
    {
        // Fixtures for the sample tests live alongside the test sources
        // under `Assets/Tests/`. Unity treats the project's working
        // directory as the project root, so a leading-slashless
        // `Assets/...` path resolves through the standard asset
        // pipeline. (The package's own tests load from
        // `Packages/com.ryanbliss.neocompose/Tests/` because that's
        // where the fixtures live inside the package — different file
        // tree, different prefix.)
        private const string FixturesRoot = "Assets/Tests";

        private readonly List<System.IDisposable> ownedResources = new();

        [TearDown]
        public void TearDown()
        {
            for (var index = ownedResources.Count - 1; index >= 0; index -= 1)
            {
                ownedResources[index].Dispose();
            }
            ownedResources.Clear();
        }
        private const string BlockedPathValueId = "432f5226-99d8-4d59-8cf0-4d86ca64462f";
        // Canonical system class ids. Both moved into the reserved `system_`
        // namespace when the sample was re-identified, and the per-project ids
        // they carried before the run are gone from the export.
        private const string NeoTileLayerLinkClassId = "system_c45e7270-954c-4eb5-8cf1-709e877d4d59";
        private const string NeoObjectLayerLinkClassId = "system_04ef83b0-3171-4299-9580-902708690750";
        private const string ObjectLayerLinkClassId = "f1b08825-2ad0-4666-acf1-3df7ffbda64e";
        private const string ObjectLayerLinkRelationId = "neo-tile-grid-record-relations-v1-relation-62fe5d6862a5acb378441d9ba0d0745a";
        private const string ObjectLayerLinkRootValueId = "0e638a67-3d86-45c3-a13b-e0888a46d538";
        private const string ObjectLayerLinkObjectsMemberId = "system_f8e217b1-da89-4819-9c8d-e9c9da2bdfb2";
        // UUIDv5 for the authored link root and the Objects declaration path.
        private const string ObjectLayerLinkObjectsValueId = "9342c926-b84f-554f-b42f-56e17c68632a";
        private const string ObjectLayerLinkTargetClassId = "neo-tile-grid-record-relations-v1-class-d1b21a408630eedaf664ccf5720d874f";
        private const string OldConsoleWorldPartitionKey = "world:8f96912d-5bbb-428c-84eb-8932ef588161";
        private static readonly string[] OldConsoleLandingDialogueIds =
        {
            "2a49e84a-ab1f-4468-a9a3-f29796cbf086",
            "d755935f-4c3a-4d43-8c40-4ba3f7d28063",
            "12729fbc-56a7-4d8f-b04a-ac039604dfe9",
            "d5a8097d-f02b-41c7-8356-9442a4a29412",
            "7a6bcb67-d42a-4eb8-9934-0263d506e85c",
            "da73bce9-0d39-4c27-bb09-32b538f97f61",
            "bbda459e-c77e-4084-9047-22b1dfbb0bff",
        };
        private static readonly IReadOnlyDictionary<string, string> OldConsoleLandingExpectedTextByDialogueId =
            new Dictionary<string, string>
            {
                ["2a49e84a-ab1f-4468-a9a3-f29796cbf086"] =
                    "A wall of teal light hums across the corridor",
                ["d755935f-4c3a-4d43-8c40-4ba3f7d28063"] =
                    "The field collapses into a line of falling sparks.",
                ["12729fbc-56a7-4d8f-b04a-ac039604dfe9"] =
                    "The dark tile wakes under your boots",
                ["d5a8097d-f02b-41c7-8356-9442a4a29412"] =
                    "Relaying now.",
                ["7a6bcb67-d42a-4eb8-9934-0263d506e85c"] =
                    "Your ship's launch console idles",
                ["da73bce9-0d39-4c27-bb09-32b538f97f61"] =
                    "RECOVERY CACHE AHEAD",
                ["bbda459e-c77e-4084-9047-22b1dfbb0bff"] =
                    "SEAL RELEASED",
            };

        [Test]
        public void Menu_CanBeInstantiated()
        {
            // Verifies the sample can reference + use the package's surface: adding the
            // menu brings up the store-backed save list.
            var go = new GameObject("HelloWorld Menu");
            try
            {
                var menu = go.AddComponent<HelloWorldMenu>();
                Assert.IsNotNull(menu);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [TestCase(
            true,
            false,
            "This only deletes the save from this device. Sign in again to restore its cloud copy.")]
        [TestCase(
            true,
            true,
            "Your save file will be recoverable at app.neocompose.com")]
        [TestCase(
            false,
            false,
            "This permanently deletes the local save file. It has no cloud copy, so it cannot be recovered.")]
        public void DeleteConfirmationSubtitle_ExplainsLocalAndCloudEffects(
            bool existsRemotely,
            bool cloudSessionSignedIn,
            string expected)
        {
            Assert.AreEqual(
                expected,
                HelloWorldMenu.DeleteConfirmationSubtitle(
                    existsRemotely,
                    cloudSessionSignedIn));
        }

        [Test]
        public async System.Threading.Tasks.Task NeoLoader_LoadsTheSampleFixtureFromAConsumerAssembly()
        {
            // The sample consumes the loader as any other package consumer does —
            // no friend access, no generated facade. Builds a client through the
            // save stack (project store → synchronizer) over the sample's own
            // fixture copy, then reads the loaded schema back off the public
            // surface. NeoLoader's own behavior lives in the package's tests.
            var client = await LoadRawClient(
                NeoJsonProjectDataSource.FromFile(Path.Combine(FixturesRoot, "SynthExample/project.json")));

            Assert.AreEqual(10d, client.AssetsRoot.Get<NeoMemberInt>("Score").value!.value);
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedSampleTypes_ComputeNSGetterFromSampleProject()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());

            Assert.AreEqual(Planet.earth, client.Save.World);
            Assert.AreEqual("Hello", client.Assets.Computed.baseText);

            Assert.AreEqual("Hello Earth!", client.Assets.Computed.fullText);
        }

        [Test]
        public void PlacementTilesRemainStandaloneAndKeepTheirOriginalCellIdentity()
        {
            Assert.IsFalse(typeof(NeoTile).IsAssignableFrom(typeof(NeoPlacementTile)));
            Assert.AreEqual(typeof(NeoList<NeoPlacementTile>), typeof(NeoObject).GetProperty("PlacementTiles")!.PropertyType);
            Assert.IsNull(typeof(NeoPlacementTile).GetProperty("Sprite"));
            Assert.IsFalse(typeof(NeoPlacementTile).GetMethods().Any(method => method.Name == "TryConvert"));
            var project = JObject.Parse(SampleProjectFixture.Json);
            var placement = project["classes"]!["system_ccc3330c-2db5-44dc-9c8e-5ebfe430dec9"]!;
            Assert.IsNull(placement["extendsClassId"]?.Value<string>());
            Assert.AreEqual("system_b0b3c45c-a87d-4218-b056-7418ef46aac5", placement["schema"]!["Cell"]!.Value<string>());
            Assert.AreEqual("system_ccc3330c-2db5-44dc-9c8e-5ebfe430dec9",
                project["members"]!["system_96c7650a-1805-5b27-ae99-d1e49d3cb207"]!["classId"]!.Value<string>());
        }

        [Test]
        public void ObjectLayerLinkSplit_PreservesAuthoredRootAndCanonicalChildIdentities_UsesAbstractSystemBase()
        {
            Assert.IsTrue(typeof(NeoTileLayerLink).IsAbstract);
            Assert.IsTrue(typeof(NeoObjectLayerLink).IsAbstract);
            Assert.AreEqual(typeof(NeoObjectLayerLink), typeof(ObjectLayerLink).BaseType);

            var project = JObject.Parse(SampleProjectFixture.Json);
            var classes = (JObject)project["classes"]!;
            var tileSystemBase = (JObject)classes[NeoTileLayerLinkClassId]!;
            var systemBase = (JObject)classes[NeoObjectLayerLinkClassId]!;
            var authoredLink = (JObject)classes[ObjectLayerLinkClassId]!;

            Assert.AreEqual(
                (int)NeoClassModifierKind.Abstract,
                tileSystemBase["modifier"]!.Value<int>());
            Assert.AreEqual("NeoTileLayerLink", tileSystemBase["name"]!.Value<string>());
            Assert.AreEqual("tileLayerLink", tileSystemBase["system"]!["worldKind"]!.Value<string>());
            Assert.AreEqual(
                "system_98655d2b-ad0b-45e2-a901-62600b4d3a22",
                tileSystemBase["schema"]!["Tiles"]!.Value<string>());

            Assert.AreEqual(
                (int)NeoClassModifierKind.Abstract,
                systemBase["modifier"]!.Value<int>());
            Assert.AreEqual("NeoObjectLayerLink", systemBase["name"]!.Value<string>());
            Assert.AreEqual("objectLayerLink", systemBase["system"]!["worldKind"]!.Value<string>());
            Assert.AreEqual(
                "worldAuthoring",
                systemBase["system"]!["kind"]!.Value<string>());
            Assert.AreEqual(
                ObjectLayerLinkObjectsMemberId,
                systemBase["schema"]!["Objects"]!.Value<string>());

            Assert.AreEqual("ObjectLayerLink", authoredLink["name"]!.Value<string>());
            Assert.AreEqual(NeoObjectLayerLinkClassId, authoredLink["extendsClassId"]!.Value<string>());
            Assert.AreEqual(0, ((JObject)authoredLink["schema"]!).Count);
            Assert.IsNull(authoredLink["system"]);

            var relation = project["internalRecordRelations"]![ObjectLayerLinkRelationId]!;
            Assert.AreEqual(ObjectLayerLinkClassId, relation["sourceRecordId"]!.Value<string>());
            Assert.AreEqual(
                "world.object-layer-link.target",
                relation["relationKind"]!.Value<string>());
            Assert.AreEqual(
                ObjectLayerLinkTargetClassId,
                relation["targetRecordId"]!.Value<string>());

            var relations = ((JObject)project["internalRecordRelations"]!)
                .Properties()
                .Select(property => property.Value);
            Assert.IsFalse(relations.Any(candidate =>
                candidate["sourceRecordId"]!.Value<string>() == NeoTileLayerLinkClassId));
            Assert.IsFalse(relations.Any(candidate =>
                candidate["sourceRecordId"]!.Value<string>() == NeoObjectLayerLinkClassId));

            var partitions = SampleProjectFixture.Partitions().ToList();
            var allValues = partitions
                .SelectMany(partition => partition.rows.Properties())
                .Select(property => property.Value).OfType<JObject>();
            Assert.IsFalse(allValues.Any(value =>
                value["classId"]?.Value<string>() == NeoTileLayerLinkClassId));
            Assert.IsFalse(allValues.Any(value =>
                value["classId"]?.Value<string>() == NeoObjectLayerLinkClassId));

            var worldRows = partitions.Single(partition => partition.key == OldConsoleWorldPartitionKey).rows;
            var linkValue = worldRows[ObjectLayerLinkRootValueId]!;
            Assert.AreEqual(ObjectLayerLinkClassId, linkValue["classId"]!.Value<string>());
            Assert.AreEqual(
                ObjectLayerLinkObjectsValueId,
                linkValue["value"]!["Objects"]!.Value<string>());
            var objectsValue = worldRows[ObjectLayerLinkObjectsValueId];
            Assert.IsNotNull(objectsValue);
            Assert.AreEqual(ObjectLayerLinkObjectsValueId, objectsValue!["id"]!.Value<string>());
            Assert.AreEqual(JTokenType.Array, objectsValue["value"]!.Type);
            // The relation above is the canonical target. Current exports no
            // longer duplicate it as a legacy layerClassId child value.
            Assert.IsNull(linkValue["value"]!["layerClassId"]);
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedSampleTypes_ExplicitSpanishLocalizationResolvesLocalizableTextAndPreservesEnumLiterals()
        {
            var client = await LoadSampleClient(SpanishLocalizationOptions());

            Assert.AreEqual("es-ES", client.Localization.CurrentLocale);
            Assert.AreEqual("Hola", client.Assets.Computed.baseText);
            // P39 de-localized enum option display text; only authored
            // localizable-text records flow through the locale bundle.
            Assert.AreEqual("Earth", Planet.earth.Text());
            Assert.AreEqual("Earth", client.Save.Visited[0].World.Text());
            Assert.AreEqual("Hola Earth!", client.Assets.Computed.fullText);
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedSampleTypes_LoadUsesResourcesConfigWhenLocalizationOptionsAreNull()
        {
            var configOptions = NeoComposeConfig.LoadDefault()!.ToLocalizationOptions();

            var (store, defaultClient) = await LoadSampleStack(localizationOptions: null);
            var explicitConfigClient = await ReopenSampleClient(store, configOptions);

            Assert.AreEqual(explicitConfigClient.Localization.CurrentLocale, defaultClient.Localization.CurrentLocale);
            Assert.AreEqual(explicitConfigClient.Assets.Computed.baseText, defaultClient.Assets.Computed.baseText);
            Assert.AreEqual(explicitConfigClient.Assets.Computed.fullText, defaultClient.Assets.Computed.fullText);
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedEnumValues_RoundTripOptionIds()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());

            var savedWorld = client.Save.World;
            Assert.AreEqual(Planet.earth, savedWorld);

            var earthOutpost = client.Assets.Outposts.FirstOrDefault(outpost =>
                outpost.Planet == Planet.earth);
            Assert.IsNotNull(earthOutpost);
            if (earthOutpost == null)
                return;

            Assert.AreEqual(Planet.earth, earthOutpost.Planet);
            Assert.AreEqual(Planet.earth, PlanetOptions.FromOptionId(Planet.earth.OptionId()));

            var customPlanet = PlanetOptions.FromOptionId("modded-planet");
            Assert.AreEqual(customPlanet, PlanetOptions.FromOptionId("modded-planet"));
            Assert.AreEqual("modded-planet", customPlanet.OptionId());
            Assert.IsFalse(PlanetOptions.IsKnown("modded-planet"));
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedDialogue_LinkedTextNodePrimaryResolvesTypedAsset()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());

            var capitol = client.Assets.Outposts.FirstOrDefault(outpost =>
                outpost.Name == "Capitol OG");
            Assert.IsNotNull(capitol);
            if (capitol == null)
                return;

            var shown = new System.Collections.Generic.List<NeoDialogueTextNode>();
            bool finished = false;
            client.Dialogues.OnTrigger += dialogue =>
            {
                dialogue.OnShow += node =>
                {
                    shown.Add(node);
                    Assert.IsInstanceOf<Outpost>(node.Primary);
                    var primary = (Outpost)node.Primary!;
                    Assert.AreEqual(capitol.valueId, primary.valueId);
                    Assert.AreEqual("Capitol OG", primary.Name);
                    if (node.Options.Count > 0)
                    {
                        node.Options[0].Select();
                        return;
                    }
                    node.Next();
                };
                dialogue.OnFinish += () => finished = true;
            };

            Assert.IsTrue(client.Dialogues.Outposts.Introductions.TryTrigger(capitol));

            Assert.IsTrue(finished);
            Assert.GreaterOrEqual(shown.Count, 1);
            CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds(), client.SerializeSaveData());
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedDialogue_OldConsoleLandingFlowsAreAuthoredNeoDialogues()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());

            var shown = new System.Collections.Generic.List<NeoDialogueTextNode>();
            bool finished = false;
            client.Dialogues.OnTrigger += dialogue =>
            {
                dialogue.OnShow += node =>
                {
                    shown.Add(node);
                    if (node.Primary is not null)
                    {
                        Assert.IsInstanceOf<BlockedPath>(node.Primary);
                    }
                    if (node.Options.Count > 0)
                    {
                        Assert.IsFalse(string.IsNullOrWhiteSpace(node.Options[0].Text));
                        node.Options[0].Select();
                        return;
                    }
                    node.Next();
                };
                dialogue.OnFinish += () => finished = true;
            };

            foreach (var dialogueId in OldConsoleLandingDialogueIds)
            {
                shown.Clear();
                finished = false;
                Assert.IsTrue(
                    client.Dialogues.TryTrigger(dialogueId),
                    $"Expected old-console landing dialogue '{dialogueId}' to trigger directly.");

                Assert.IsTrue(finished, dialogueId);
                Assert.GreaterOrEqual(shown.Count, 1, dialogueId);
                Assert.IsTrue(
                    shown.Any(node => node.Text.Contains(OldConsoleLandingExpectedTextByDialogueId[dialogueId])),
                    dialogueId);
            }
        }

        /// <summary>
        /// The shipped export must be stamped at the single compiler revision
        /// the SDK executes. Anything older is a body no dialogue, member or
        /// constructor in the sample can run; re-pull the project from a
        /// deployment at that revision instead of hand-editing the stamp.
        /// </summary>
        [Test]
        public void SampleExport_IsStampedAtTheCurrentCompilerRevision()
        {
            var export = Resources.Load<TextAsset>("Neo/project");
            Assert.IsNotNull(export, "The sample export is not in Resources.");

            var stale = new List<string>();
            var bodies = 0;
            foreach (var body in JObject.Parse(export.text)
                .DescendantsAndSelf()
                .OfType<JObject>())
            {
                // The compiled-body wire shape: a parameter list plus an
                // instruction list.
                if (body["parameters"] is not JArray
                    || body["instructions"] is not JArray)
                {
                    continue;
                }
                bodies += 1;
                var stamp = body["compilerRevision"];
                if (stamp != null
                    && stamp.Type == JTokenType.Integer
                    && stamp.Value<int>()
                        == FunctionWithReturnType.CurrentCompilerRevision)
                {
                    continue;
                }
                stale.Add($"{body.Path} = {stamp?.ToString() ?? "absent"}");
            }

            Assert.Greater(bodies, 0, "The sample export carries no compiled bodies.");
            CollectionAssert.IsEmpty(
                stale,
                "Re-pull the sample export from a deployment at compiler revision "
                    + FunctionWithReturnType.CurrentCompilerRevision + ".");
        }

        [Test]
        public void DialogueUI_RendersAboveSceneCameras()
        {
            var dialogueUI = new DialogueUI();
            try
            {
                dialogueUI.Show("Console", null, "The dialogue should sit above the active scene camera.");

                var root = GameObject.Find("Dialogue UI");
                Assert.IsNotNull(root);
                var canvas = root!.GetComponent<Canvas>();
                Assert.IsNotNull(canvas);
                Assert.AreEqual(RenderMode.ScreenSpaceOverlay, canvas.renderMode);
                Assert.GreaterOrEqual(canvas.sortingOrder, 1000);
            }
            finally
            {
                dialogueUI.Dispose();
            }
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedNSGetters_InRepeatedClassValuesResolveAgainstEachOutpost()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());

            _ = client.Save.Location.FullDisplayText;
            var displayTexts = client.Assets.Outposts
                .Select(outpost => outpost.FullDisplayText)
                .ToArray();

            Assert.Greater(displayTexts.Length, 3);
            Assert.Contains("Mercurial, Mercury", displayTexts);
            Assert.Contains("Venusian, Venus", displayTexts);
            Assert.Contains("Capitol OG, Earth", displayTexts);
            Assert.Greater(displayTexts.Distinct().Count(), 3);
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedNSGetters_SaveUnsafeResolvesPerOutpost()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());

            var outposts = client.Assets.Outposts.ToArray();
            Assert.Greater(outposts.Length, 3);

            foreach (var outpost in outposts)
            {
                Assert.IsNotNull(outpost.SaveUnsafe, outpost.FullDisplayText);
                Assert.AreEqual(
                    outpost.valueId,
                    client.Save.OutpostSaveMap.First(pair => pair.Value.valueId == outpost.SaveUnsafe!.valueId).Key,
                    outpost.FullDisplayText);
            }

            Assert.AreEqual(outposts.Length, client.Save.OutpostSaveMap.Count);
            Assert.AreEqual(
                outposts.Length,
                outposts.Select(outpost => outpost.SaveUnsafe!.valueId).Distinct().Count());
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedReadOnlyOutpost_AllowsSaveBackedChildMutation()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());

            IReadOnlyOutpost outpost = client.Assets.Outposts.First();
            Assert.IsTrue(outpost.IsReadOnly);
            Assert.IsInstanceOf<Outpost>(outpost);
            Assert.IsFalse(outpost.TryWritable(out Outpost writableOutpost));
            Assert.IsNull(writableOutpost);

            var before = outpost.Save.VisitCount;
            outpost.Save.VisitCount = before + 1;

            Assert.AreEqual(before + 1, outpost.Save.VisitCount);
            var serialized = client.SerializeSaveData();
            StringAssert.Contains($"\"value\":{before + 1}", serialized);
            CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedSaveBackedDescendant_AllowsWritableCastFromBaseInterface()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());

            IReadOnlyNeoLayerGroupBase group = client.Assets.Worlds.OldConsoleLanding.Children
                .First(check => check.Name == "Blocked Path");

            Assert.IsFalse(group.IsReadOnly);
            Assert.IsTrue(group.TryWritable(out BlockedPath blocked));
            Assert.IsFalse(blocked.IsReadOnly);
            Assert.Greater(blocked.Count, 0);

            Assert.IsTrue(blocked.ClearPath());
            Assert.AreEqual(0, blocked.Count);
            // Clearing preserves the authored rectangle and records empty
            // cells so the removal survives a later split in the editor.
            StringAssert.Contains("\"tileState\"", client.SerializeSaveData());
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedChildAccessors_ResolveTypedChildrenFromTheLiveList()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var grid = client.Assets.Worlds.OldConsoleLanding;

            // GetComponent-style: first assignable child, writable-resolved.
            var blocked = grid.GetRequiredChild<BlockedPath>();
            Assert.IsFalse(blocked.IsReadOnly);
            Assert.Greater(blocked.Count, 0);

            Assert.AreSame(blocked, grid.GetChild<BlockedPath>());
            Assert.AreSame(blocked, grid.GetChild<BlockedPath>("Blocked Path"));
            Assert.IsNull(grid.GetChild<BlockedPath>("Not A Real Group"));

            Assert.IsTrue(grid.TryGetChild(out BlockedPath viaTry));
            Assert.AreSame(blocked, viaTry);

            // Assignability: querying by the base link type also matches.
            Assert.IsNotNull(grid.GetChild<NeoTileLayerLink>());
            CollectionAssert.Contains(grid.GetChildren<BlockedPath>().ToArray(), blocked);

            var missing = Assert.Throws<System.InvalidOperationException>(
                () => grid.GetRequiredChild<JupiterOutpost>());
            StringAssert.Contains("has no child of type 'JupiterOutpost'", missing!.Message);
        }

        [Test]
        public async System.Threading.Tasks.Task CellPatternQueries_FindNearbyTilesAndObjectsNearestFirst()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var content = client.Assets.Worlds.OldConsoleLanding.Content;
            var blocked = client.Assets.Worlds.OldConsoleLanding.GetRequiredChild<BlockedPath>();
            var reach = NeoCellPattern.Cross(1);

            // The seal barrier projects a collision tile at (0, 1): standing on
            // it or beside it is within reach, the far side of the map is not.
            Assert.IsNotNull(content.GetTile(blocked, new Vector2Int(0, 1), reach));
            Assert.IsNotNull(content.GetTile(blocked, new Vector2Int(1, 1), reach));
            Assert.IsNull(content.GetTile(blocked, new Vector2Int(9, 0), reach));

            // Typed tile query: the boot glyph at (-7, -6) is reachable from a neighbor.
            Assert.IsNotNull(
                content.Background.GetTile<BootGlyphTile>(new Vector2Int(-7, -5), reach));
            Assert.IsNull(
                content.Background.GetTile<BootGlyphTile>(new Vector2Int(0, 0), reach));

            // Typed object query: the player spawn at (-7, 2) from one cell away.
            Assert.IsNotNull(
                content.Objects.GetObject<PlayerSpawnObject>(new Vector2Int(-6, 2), reach));
            Assert.IsNull(
                content.Objects.GetObject<PlayerSpawnObject>(new Vector2Int(9, 0), reach));

            // Nearest-first: standing on the barrier, the center cell wins.
            var nearest = content.GetTile<NeoTile>(blocked, new Vector2Int(0, 1), reach);
            Assert.AreEqual(new Vector2Int(0, 1), nearest!.Cell.Value);
        }

        [Test]
        public async System.Threading.Tasks.Task NeoObjectGetTiles_ReadsEachOccupiedCellShiftedByTheOffset()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var content = client.Assets.Worlds.OldConsoleLanding.Content;
            var spawn = content.GetObject<PlayerSpawnObject>(new Vector2Int(-7, 2))!;
            // The boot glyph sits eight rows below the spawn, at (-7, -6).
            var below = new Vector2Int(0, -8);

            var tiles = spawn.GetTiles(NeoCellPattern.Center, below).ToList();
            Assert.IsInstanceOf<BootGlyphTile>(tiles.Single());
            Assert.AreEqual(tiles[0].valueId, spawn.GetTile(NeoCellPattern.Center, below)?.valueId);
            CollectionAssert.IsEmpty(spawn.GetTiles(NeoCellPattern.Center, new Vector2Int(50, 50)));
        }

        [Test]
        public async System.Threading.Tasks.Task GetObjects_Offsets_QueriesFromPlacedObjectsAndTiles()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var content = client.Assets.Worlds.OldConsoleLanding.Content;
            var spawn = content.GetObject<PlayerSpawnObject>(new Vector2Int(-7, 2))!;
            var glyph = content.Background.GetTile<BootGlyphTile>(new Vector2Int(-7, -6))!;
            var cells = new[] { Vector2Int.left, Vector2Int.zero, Vector2Int.zero };
            var pattern = NeoCellPattern.Box(2);
            var selected = cells.Where(pattern.Contains);

            CollectionAssert.AreEqual(new[] { spawn.valueId, spawn.valueId },
                glyph.GetObjects<IReadOnlyPlayerSpawnObject>(selected, new Vector2Int(0, 8)).Select(obj => obj.valueId));
            Assert.AreEqual(spawn.valueId, spawn.GetObjects(new[] { Vector2Int.zero }).First().valueId);
        }

        [Test]
        public async System.Threading.Tasks.Task GetLayer_UsesThePlacementReturnedByContent()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var grid = client.Assets.Worlds.OldConsoleLanding;
            var content = grid.Content;
            var glyph = content.Background.GetTile<BootGlyphTile>(new Vector2Int(-7, -6))!;
            Assert.AreSame(content.Background, glyph.GetLayer<IReadOnlyBackgroundTileLayer>());
            Assert.IsNull(glyph.GetLayer<IReadOnlyCollisionTileLayer>());
            Assert.IsNull(glyph.GetLayerLink<IReadOnlyBlockedPath>());
            Assert.IsTrue(glyph.GetLayerLink()!.Contains(glyph));

            var spawn = content.GetObject<PlayerSpawnObject>(new Vector2Int(-7, 2))!;
            Assert.AreSame(content.Objects, spawn.GetLayer());
            Assert.IsTrue(spawn.GetLayerLink<IReadOnlyObjectLayerLink>()!.Contains(spawn));
            Assert.IsNull(new VaultPlaqueObject().GetLayerLink());
        }

        [Test]
        public async System.Threading.Tasks.Task GetArea_AnswersTheGridThatOwnsEachPlacedValue()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var grid = client.Assets.Worlds.OldConsoleLanding;
            var content = grid.Content;
            var spawn = content.GetObject<PlayerSpawnObject>(new Vector2Int(-7, 2))!;

            Assert.AreEqual(grid.valueId, spawn.GetArea<IReadOnlyOldConsoleLandingGrid>()?.valueId);
            Assert.AreEqual(grid.valueId, spawn.GetArea()?.valueId);
            // The spawn's sprite is a class-default child it never stored.
            Assert.AreEqual(grid.valueId, spawn.First().GetArea<IReadOnlyOldConsoleLandingGrid>()?.valueId);
            Assert.AreEqual(grid.valueId, content.Background.GetTile<BootGlyphTile>(new Vector2Int(-7, -6))!.GetArea()?.valueId);
            Assert.AreEqual(grid.valueId, grid.GetRequiredChild<BlockedPath>().GetTiles<NeoTile>().First().GetArea()?.valueId);
            Assert.IsNull(new VaultPlaqueObject().GetArea(), "A value no grid holds is in no area.");
        }

        [Test]
        public async System.Threading.Tasks.Task ObjectLayerLinkRemoval_ExecutesExportedNeoScriptAgainstUnorderedStorage()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var grid = client.Assets.Worlds.OldConsoleLanding;
            var authored = grid.Children.OfType<ObjectLayerLink>().First(candidate => candidate.Count >= 2);
            var link = authored.Clone();
            var entries = link.ToArray();

            Assert.IsTrue(link.Remove(entries[1]));
            Assert.IsFalse(link.Remove(new VaultPlaqueObject()));
            Assert.AreEqual(entries.Length - 1, link.Count);
            CollectionAssert.AreEqual(entries.Where((_, index) => index != 1).Select(entry => entry.valueId),
                link.Select(entry => entry.valueId));
            link.RemoveAt(0);
            CollectionAssert.AreEqual(entries.Skip(2).Select(entry => entry.valueId), link.Select(entry => entry.valueId));
            Assert.AreEqual(entries.Length, authored.Count, "Removing cloned entries must preserve authored objects.");
        }

        [Test]
        public async System.Threading.Tasks.Task TileLayerLinkConvertsItsOwnTilesWithoutBindingTheRenderer()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var link = client.Assets.Worlds.OldConsoleLanding.GetRequiredChild<BlockedPath>();
            var cell = new Vector2Int(0, 1);
            var id = link.GetTile<SealBarrierTile>(cell)!.valueId;
            Assert.AreEqual(1, link.ConvertAll<SealBarrierTile, HullPlatingTile>(NeoCellPattern.Center, cell));
            Assert.AreEqual(id, link.GetTile<HullPlatingTile>(cell)!.valueId);
            Assert.AreEqual(1, link.ConvertAll<HullPlatingTile, SealBarrierTile>());
            Assert.AreEqual(id, link.GetTile<SealBarrierTile>(cell)!.valueId);
        }

        [Test]
        public async System.Threading.Tasks.Task TileLayerLinkRemoval_ExecutesExportedNeoScriptAgainstUnorderedStorage()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var grid = client.Assets.Worlds.OldConsoleLanding;
            var link = grid.GetRequiredChild<BlockedPath>();
            var entries = link.ToArray();
            Assert.GreaterOrEqual(entries.Length, 2);

            Assert.IsTrue(link.Remove(entries[1]));
            Assert.IsFalse(link.Remove(new SealBarrierTile()));
            Assert.AreEqual(entries.Length - 1, link.Count);
            CollectionAssert.AreEqual(entries.Where((_, index) => index != 1).Select(entry => entry.valueId),
                link.Select(entry => entry.valueId));
            link.RemoveAt(0);
            CollectionAssert.AreEqual(entries.Skip(2).Select(entry => entry.valueId), link.Select(entry => entry.valueId));
            Assert.IsFalse(grid.Content.Collisions.GetTiles<NeoTile>().Any(entry => entry.valueId == entries[0].valueId || entry.valueId == entries[1].valueId));
        }

        [Test]
        public async System.Threading.Tasks.Task TileLayerLinkQueries_MatchTheTilesTheLinkProjectsOntoItsLayer()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var content = client.Assets.Worlds.OldConsoleLanding.Content;
            var blocked = client.Assets.Worlds.OldConsoleLanding.GetRequiredChild<BlockedPath>();

            var tiles = blocked.GetTiles<NeoTile>();
            Assert.AreEqual(blocked.Count, tiles.Count);
            foreach (var tile in tiles)
            {
                // The link's grid-space cells line up with the Collisions layer.
                Assert.AreEqual(
                    tile.valueId,
                    content.Collisions.GetTile(tile.Cell)?.valueId);
            }

            var barrier = tiles.First();
            Assert.IsInstanceOf<SealBarrierTile>(barrier);
            Assert.IsNotNull(blocked.GetTile(barrier.Cell));
            Assert.IsNotNull(blocked.GetTile<SealBarrierTile>(barrier.Cell));

            // Pattern overloads: adjacent is within reach, far away is not.
            var reach = NeoCellPattern.Cross(1);
            Assert.IsNotNull(blocked.GetTile(barrier.Cell + Vector2Int.right, reach));
            Assert.IsNull(blocked.GetTile(barrier.Cell + new Vector2Int(50, 50), reach));
        }

        [Test]
        public async System.Threading.Tasks.Task TileLayerLinkQueries_SeeTheCurrentTilesDuringChangeCallbacks()
        {
            // Regression guard for the notification-ordering trap: value rows
            // update before change events fire, while wrapper child nodes can
            // lag one dispatch behind. The link projection must read current
            // state even inside a collision-layer change callback.
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var content = client.Assets.Worlds.OldConsoleLanding.Content;
            var blocked = client.Assets.Worlds.OldConsoleLanding.GetRequiredChild<BlockedPath>();
            var go = new GameObject("Link projection callback test");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);
                int notifications = 0;
                int projectionDuringCallback = -1;
                using var subscription = content.Collisions.OnChanged(_ =>
                {
                    notifications++;
                    projectionDuringCallback = blocked.GetTiles<NeoTile>().Count;
                });

                blocked.Clear();

                Assert.Greater(
                    notifications,
                    0,
                    "The collision layer subscription should hear the link clear.");
                Assert.AreEqual(0, projectionDuringCallback);
                Assert.AreEqual(0, blocked.GetTiles<NeoTile>().Count);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public async System.Threading.Tasks.Task ComputeCellBounds_SpansTheAuthoredWorld()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var content = client.Assets.Worlds.OldConsoleLanding.Content;

            var bounds = content.ComputeCellBounds();

            Assert.AreNotEqual(Vector3Int.zero, bounds.size);
            // Known authored extremes from the landing grid.
            Assert.IsTrue(bounds.Contains(new Vector3Int(-9, 2, 0)), "exit prompt cell");
            Assert.IsTrue(bounds.Contains(new Vector3Int(9, 0, 0)), "glass floor cell");
            Assert.IsTrue(bounds.Contains(new Vector3Int(-7, -6, 0)), "boot glyph cell");
            Assert.IsTrue(bounds.Contains(new Vector3Int(-6, 5, 0)), "void tile cell");
            Assert.AreEqual(1, bounds.size.z);
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedClassValues_ReturnCachedInstances()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());

            var firstRead = client.Assets.Outposts.ToArray();
            var secondRead = client.Assets.Outposts.ToArray();
            Assert.Greater(firstRead.Length, 3);
            Assert.AreEqual(firstRead.Length, secondRead.Length);

            for (int i = 0; i < firstRead.Length; i++)
            {
                Assert.AreSame(firstRead[i], secondRead[i], firstRead[i].FullDisplayText);
            }

            var outpost = firstRead[0];
            Assert.AreSame(outpost.Save, outpost.Save);
            Assert.AreSame(outpost.SaveUnsafe, outpost.SaveUnsafe);
        }

        [Test]
        public async System.Threading.Tasks.Task TileGridRenderer_RendersOldConsoleLandingGeneratedContent()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var content = client.Assets.Worlds.OldConsoleLanding.Content;

            Assert.IsInstanceOf<VoidTile>(
                content.Background.GetTile(new Vector2Int(-6, 5)));
            Assert.IsInstanceOf<BootGlyphTile>(
                content.Background.GetTile(new Vector2Int(-7, -6)));
            BootGlyphTile typedBootGlyph =
                content.Background.GetTile<BootGlyphTile>(new Vector2Int(-7, -6));
            Assert.IsNotNull(typedBootGlyph);
            Assert.IsInstanceOf<RedNovaWarningTile>(
                content.Background.GetTile(new Vector2Int(1, 1)));
            Assert.IsInstanceOf<GlassFloorTile>(
                content.Background.GetTile(new Vector2Int(9, 0)));
            Assert.IsInstanceOf<SealBarrierTile>(
                content.Collisions.GetTile(new Vector2Int(0, 1)));
            Assert.IsNull(content.Collisions.GetTile(new Vector2Int(1, 1)));
            Assert.IsNull(content.Collisions.GetTile(new Vector2Int(2, 1)));
            Assert.IsInstanceOf<PlayerSpawnObject>(
                content.Objects.GetObject(new Vector2Int(-7, 2)));
            PlayerSpawnObject typedPlayerSpawn =
                content.Objects.GetObject<PlayerSpawnObject>(new Vector2Int(-7, 2));
            Assert.IsNotNull(typedPlayerSpawn);

            var go = new GameObject("Neo TileGrid Renderer Smoke");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();

                renderer.Render(content);

                var tilemaps = go.GetComponentsInChildren<Tilemap>();
                Assert.AreEqual(2, tilemaps.Length);
                var backgroundTilemap = tilemaps.Single(tilemap =>
                    tilemap.gameObject.name == "Tile Layer - Background");
                Assert.IsNotNull(backgroundTilemap.GetTile(new Vector3Int(-6, 5, 0)));
                Assert.IsNotNull(backgroundTilemap.GetTile(new Vector3Int(-7, -6, 0)));
                var collisionTilemap = tilemaps.Single(tilemap =>
                    tilemap.gameObject.name == "Tile Layer - Collisions");
                Assert.IsNotNull(collisionTilemap.GetTile(new Vector3Int(0, 1, 0)));
                Assert.IsNull(backgroundTilemap.GetComponent<TilemapCollider2D>());
                Assert.IsNotNull(collisionTilemap.GetComponent<TilemapCollider2D>());

                var objectLayer = go.transform.Find("Object Layer - Objects");
                Assert.IsNotNull(
                    objectLayer,
                    "Expected the generated object layer to render as a child root.");
                Assert.AreEqual(2, objectLayer!.childCount);
                AssertRenderedObject(
                    objectLayer,
                    RenderedInstanceId(content, new Vector2Int(-7, 2)),
                    new Vector3(-7f, 2f, 0f),
                    InstanceHasCollider(content, new Vector2Int(-7, 2)),
                    "4bdf7916-db7e-42f9-8b75-02ab429ac1f2-player-spawn-object");
                AssertRenderedObject(
                    objectLayer,
                    RenderedInstanceId(content, new Vector2Int(6, 2)),
                    new Vector3(6f, 2f, 0f),
                    InstanceHasCollider(content, new Vector2Int(6, 2)),
                    "ea87154e-d1dd-49f4-8050-96f1493a81fc-recovery-cache-object");
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        /// <summary>
        /// Resolves a placed instance's id from the content data so renderer
        /// assertions survive instances being deleted and re-placed in the
        /// editor (re-placement mints a new instance id; the cell is the
        /// stable authoring intent).
        /// </summary>
        private static string RenderedInstanceId(
            ReadOnlyOldConsoleLandingGridContent content,
            Vector2Int cell)
        {
            var instance = content.Objects.GetObject(cell);
            if (instance is null)
            {
                throw new System.InvalidOperationException(
                    $"No object instance is placed at cell {cell} in the OldConsoleLanding grid.");
            }

            return instance.valueId;
        }

        /// <summary>
        /// True when the placed instance's own value model resolves a collider —
        /// an explicit record on the instance; a missing or null-valued
        /// Collider reads as "no collider" and must render without a
        /// BoxCollider2D.
        /// </summary>
        private static bool InstanceHasCollider(
            ReadOnlyOldConsoleLandingGridContent content,
            Vector2Int cell)
        {
            return content.Objects.GetObject(cell) is NeoObject obj
                && obj.Collider is not null;
        }

        private static void AssertRenderedObject(
            Transform objectLayer,
            string instanceId,
            Vector3 expectedLocalPosition,
            bool expectCollider,
            params string[] expectedSpriteNameFragments)
        {
            var rendered = objectLayer.Find($"Object - {instanceId}");
            Assert.IsNotNull(rendered, $"Expected object instance '{instanceId}' to render.");
            Assert.AreEqual(expectedLocalPosition, rendered!.localPosition);

            var behaviour = rendered.GetComponent<NeoObjectBehaviour>();
            Assert.IsNotNull(
                behaviour,
                $"Expected object instance '{instanceId}' to carry a NeoObjectBehaviour bridge.");
            Assert.AreEqual(instanceId, behaviour!.InstanceId.Value);
            Assert.IsInstanceOf<NeoObject>(
                behaviour.Object,
                $"Expected NeoObjectBehaviour on '{instanceId}' to expose the generated object value.");

            var spriteNames = rendered.GetComponentsInChildren<SpriteRenderer>()
                .Select(spriteRenderer => spriteRenderer.sprite == null
                    ? string.Empty
                    : spriteRenderer.sprite.name)
                .ToArray();
            Assert.Greater(
                spriteNames.Length,
                0,
                "Expected object composition children to render sprite output.");
            foreach (var expectedSpriteNameFragment in expectedSpriteNameFragments)
            {
                Assert.IsTrue(
                    spriteNames.Any(spriteName => spriteName.Contains(expectedSpriteNameFragment)),
                    $"Expected object instance '{instanceId}' to render sprite '{expectedSpriteNameFragment}'. Rendered: {string.Join(", ", spriteNames)}");
            }
            Assert.IsFalse(
                spriteNames.Any(spriteName =>
                    spriteName.Contains("First world icon")
                    || spriteName.Contains("Ship (thruster)")
                    || spriteName.Contains("Vault plaque")),
                $"Object instance '{instanceId}' rendered an old placeholder sprite. Rendered: {string.Join(", ", spriteNames)}");
            foreach (var spriteRenderer in rendered.GetComponentsInChildren<SpriteRenderer>())
            {
                Assert.LessOrEqual(
                    spriteRenderer.bounds.size.x,
                    1.0001f,
                    $"Object instance '{instanceId}' rendered '{spriteRenderer.sprite.name}' wider than one cell.");
                Assert.LessOrEqual(
                    spriteRenderer.bounds.size.y,
                    1.0001f,
                    $"Object instance '{instanceId}' rendered '{spriteRenderer.sprite.name}' taller than one cell.");
            }
            Assert.AreEqual(
                expectCollider,
                rendered.GetComponent<BoxCollider2D>() != null,
                $"Object instance '{instanceId}' collider presence should match its resolved Collider value.");
        }

        [Test]
        public async System.Threading.Tasks.Task TileGridSaveMutation_RemovesOldConsoleLandingCollisionBarrier()
        {
            var (store, client) = await LoadSampleStack(EnglishLocalizationOptions());
            var blockerCell = new Vector2Int(0, 1);
            var saveContent = client.Assets.Worlds.OldConsoleLanding.SaveContent;

            var blocker = client.Assets.Worlds.OldConsoleLanding.Content.Collisions.GetTiles<NeoTile>()
                .Single(tile => tile.Cell == blockerCell);
            Assert.AreEqual(blocker.valueId,
                client.Assets.Worlds.OldConsoleLanding.GetRequiredChild<BlockedPath>().GetTile(blockerCell)?.valueId);
            Assert.IsInstanceOf<SealBarrierTile>(blocker);

            AssertPlacementOk(saveContent.Collisions.TryRemove(blocker.valueId));
            Assert.IsNull(client.Assets.Worlds.OldConsoleLanding.Content.Collisions.GetTile(blockerCell));
            await client.CommitAsync();

            var reopened = await ReopenSampleClient(store, EnglishLocalizationOptions());
            Assert.IsNull(reopened.Assets.Worlds.OldConsoleLanding.Content.Collisions.GetTile(blockerCell));
            Assert.IsInstanceOf<SealBarrierTile>(
                reopened.Assets.Worlds.OldConsoleLanding.Content.Collisions.GetTile(new Vector2Int(0, 2)));
            Assert.IsNull(reopened.Assets.Worlds.OldConsoleLanding.Content.Collisions.GetTile(new Vector2Int(1, 1)));
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedBlockedPathClearPath_RemovesLinkedCollisionTiles()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (store, client) = await LoadSampleStack(EnglishLocalizationOptions());
            TestContext.WriteLine($"CLEAR_PATH_LOAD elapsedMs={clock.Elapsed.TotalMilliseconds:F3}");
            var blocked = client.Assets.Worlds.OldConsoleLanding.Children
                .First(check => check.Name == "Blocked Path") as BlockedPath;
            Assert.IsNotNull(blocked);

            var blockerCells = blocked!.GetTiles<NeoTile>()
                .Select(tile => tile.Cell.Value)
                .ToArray();
            Assert.Greater(blockerCells.Length, 0);

            clock.Restart();
            Assert.IsTrue(blocked!.ClearPath());
            TestContext.WriteLine($"CLEAR_PATH_WRITE elapsedMs={clock.Elapsed.TotalMilliseconds:F3}");

            CollectionAssert.IsEmpty(
                blocked!.GetTiles<NeoTile>()
                    .Select(tile => tile.Cell.Value)
                    .ToArray());
            foreach (var cell in blockerCells)
            {
                Assert.IsNull(client.Assets.Worlds.OldConsoleLanding.Content.Collisions.GetTile(cell));
            }
            Assert.AreEqual(0, blocked.Count);
            CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());

            await client.CommitAsync();
            var reopened = await ReopenSampleClient(store, EnglishLocalizationOptions());
            foreach (var cell in blockerCells)
            {
                Assert.IsNull(reopened.Assets.Worlds.OldConsoleLanding.Content.Collisions.GetTile(cell));
            }
        }

        [Test]
        public async System.Threading.Tasks.Task TileGridRenderer_LiveSyncClearsOldConsoleLandingBarrierWhenSourceTilesClear()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var content = client.Assets.Worlds.OldConsoleLanding.Content;
            var blocked = client.Assets.Worlds.OldConsoleLanding.Children
                .First(check => check.Name == "Blocked Path") as BlockedPath;
            Assert.IsNotNull(blocked);
            var blockerCells = blocked!.GetTiles<NeoTile>()
                .Select(tile => tile.Cell.Value)
                .ToArray();
            Assert.Greater(blockerCells.Length, 0);

            var go = new GameObject("Neo TileGrid Renderer Live Barrier Clear");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(content);

                Assert.IsTrue(renderer.IsLiveSynced);
                Assert.AreSame(content, renderer.CurrentContent);
                var collisionTilemap = go.GetComponentsInChildren<Tilemap>()
                    .Single(tilemap => tilemap.gameObject.name == "Tile Layer - Collisions");
                foreach (var cell in blockerCells)
                {
                    Assert.IsNotNull(collisionTilemap.GetTile(new Vector3Int(cell.x, cell.y, 0)));
                }

                NeoTileLayerChangedArgs observedLayerChange = null;
                using var layerSubscription = content.Collisions.OnChanged(args =>
                    observedLayerChange = args);
                blocked!.Clear();

                Assert.IsNotNull(observedLayerChange);
                // Published data changes describe the final layer delta across all links.
                Assert.AreEqual(NeoTileGridChangeSourceKind.Direct, observedLayerChange!.SourceKind);
                Assert.IsNull(observedLayerChange.SourceId);
                CollectionAssert.AreEquivalent(blockerCells, observedLayerChange.CellsToClear);
                Assert.AreEqual(0, observedLayerChange.CellsToSetOrRefresh.Count);
                foreach (var cell in blockerCells)
                {
                    Assert.IsNull(collisionTilemap.GetTile(new Vector3Int(cell.x, cell.y, 0)));
                }
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public async System.Threading.Tasks.Task TileGridContent_CellLookupsResolveLayersObjectsAndLiveDeltas()
        {
            var client = await LoadSampleClient(EnglishLocalizationOptions());
            var content = client.Assets.Worlds.OldConsoleLanding.Content;
            var blocked = client.Assets.Worlds.OldConsoleLanding.Children
                .First(check => check.Name == "Blocked Path") as BlockedPath;
            Assert.IsNotNull(blocked);

            var blocker = blocked!.GetTiles<NeoTile>().First();
            var blockerCell = blocker.Cell;
            var playerSpawn = content.Objects.GetObjects<NeoObject>()
                .Single(instance => instance is PlayerSpawnObject);

            Assert.IsInstanceOf<SealBarrierTile>(content.Collisions.GetTile(blockerCell));
            Assert.AreEqual(blocker.valueId, content.GetTile(blockerCell)?.valueId);
            Assert.AreEqual(blocker.valueId, blocked!.GetTile(content, blockerCell)?.valueId);
            Assert.IsInstanceOf<PlayerSpawnObject>(content.GetObject(new Vector2Int(Mathf.RoundToInt(playerSpawn.Position.x), Mathf.RoundToInt(playerSpawn.Position.y))));

            blocked.Clear();

            Assert.IsNull(content.Collisions.GetTile(blockerCell));
            Assert.IsNull(blocked.GetTile(content, blockerCell));
        }

        [Test]
        public async System.Threading.Tasks.Task LayerLinkNativePlacesNeoScriptConstructedTemporaries()
        {
            var sample = await LoadSampleClient(EnglishLocalizationOptions());
            var fixture = JObject.Parse(File.ReadAllText(Path.Combine(FixturesRoot, "layer-link-temporaries.json")));
            var body = fixture["body"]!.ToObject<FunctionWithReturnType>()!;
            var context = new NSGetterEvaluator.Context(sample.Client, null, null, null);
            Assert.That(NSGetterEvaluator.Evaluate(body, context), Is.EqualTo(true), fixture["code"]!.ToString());
        }

        [Test]
        public async System.Threading.Tasks.Task BuiltInGridAndTileCallsExecuteWithoutDeveloperNativeRegistration()
        {
            var sample = await LoadSampleClient(EnglishLocalizationOptions());
            var client = sample.Client;
            var player = sample.Assets.Worlds.OldConsoleLanding.Children.OfType<NeoObjectLayerLink>()
                .SelectMany(link => link).OfType<PlayerSpawnObject>().Single();
            var context = new NSGetterEvaluator.Context(client, player, null, NeoCellPattern.Center);
            // Use the same compiled call instructions as NeoScript. Loading the
            // ordinary generated client above is the only registration step.
            object Evaluate(Pointer pointer, MemberKind resultKind) => NSGetterEvaluator.Evaluate(new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                instructions = new Instruction[] { new ReturnInstruction { type = "return", pointer = pointer } },
                typeInfo = new PrimitiveTypeInfo { type = resultKind, required = true },
            }, context)!;
            var receiverPointer = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" };
            object Call(string memberId, bool withPattern, MemberKind resultKind) => Evaluate(new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = memberId,
                callSiteId = "sample-native-" + memberId,
                receiver = CallReceiver.Instance(receiverPointer),
                args = withPattern ? new Pointer[] { new VariablePointer { type = PointerKind.Variable, variableId = "__context__" } }
                    : System.Array.Empty<Pointer>(),
            }, resultKind);
            var cell = (NeoVector2Value)Call("system_df1c2d06-eeec-5340-addc-740f3668c9e4", false, MemberKind.Vector2Int);
            Assert.AreEqual(Mathf.RoundToInt(player.Position.x), cell.x);
            Assert.AreEqual(Mathf.RoundToInt(player.Position.y), cell.y);
            var neighbors = Call("system_f5ca386c-990c-54a1-8473-2d49d2cd887d", true, MemberKind.Class);
            Assert.That(NeoSequences.ReadEnumerable(client, neighbors,
                new ClassTypeInfo { type = MemberKind.Class, required = true, classId = player.classId }, value => value), Is.Not.Empty);
            object tile = Call("system_593e6208-e2ca-505e-9933-04b17102b6d2", true, MemberKind.Class);
            Assert.IsNotNull(tile);
            var cellForConversion = new Vector2Int(20, 20);
            var content = sample.Assets.Worlds.OldConsoleLanding.SaveContent;
            AssertPlacementOk(content.Background.TrySet<GlassFloorTile>(cellForConversion));
            AssertPlacementOk(content.Objects.TrySpawn(cellForConversion, new VaultPlaqueObject()));
            var placed = content.Objects.GetObject<NeoObject>(cellForConversion)!;
            context = new NSGetterEvaluator.Context(client, placed, null, NeoCellPattern.Center);
            string targetClassId = new RedNovaWarningTile().classId!;
            Assert.AreEqual(true, Evaluate(new TileConvertPointer
            {
                type = PointerKind.TileConvert,
                callSiteId = "sample-native-conversion",
                receiverPointer = new CallFunctionPointer
                {
                    type = PointerKind.CallFunction,
                    memberId = "system_593e6208-e2ca-505e-9933-04b17102b6d2",
                    callSiteId = "sample-native-get-conversion-tile",
                    receiver = CallReceiver.Instance(receiverPointer),
                    args = new Pointer[] { new VariablePointer { type = PointerKind.Variable, variableId = "__context__" } },
                },
                targetClassId = targetClassId,
            }, MemberKind.Bool));
            Assert.IsInstanceOf<RedNovaWarningTile>(content.Background.GetTile(cellForConversion));
        }

        [Test]
        public async System.Threading.Tasks.Task TileGridSaveAndSessionMutation_PreservesRawTileIdentity()
        {
            var (store, client) = await LoadSampleStack(EnglishLocalizationOptions());
            var cell = new Vector2Int(20, 20);
            var saveContent = client.Assets.Worlds.OldConsoleLanding.SaveContent;

            Assert.IsNull(client.Assets.Worlds.OldConsoleLanding.Content.Background.GetTile(cell));
            AssertPlacementOk(
                saveContent.Background.TrySet<GlassFloorTile>(cell),
                "set GlassFloorTile class default");
            var placed = saveContent.Background.GetTiles<NeoTile>()
                .Single(tile => tile.Cell == cell);
            Assert.IsInstanceOf<GlassFloorTile>(placed);
            Assert.IsNotNull(placed.valueId);

            Assert.IsTrue(placed.TryConvert<RedNovaWarningTile>(),
                "convert the placed tile to RedNovaWarningTile in Save");
            Assert.IsInstanceOf<RedNovaWarningTile>(
                client.Assets.Worlds.OldConsoleLanding.Content.Background.GetTile(cell));
            await client.CommitAsync();

            var reopened = await ReopenSampleClient(store, EnglishLocalizationOptions());
            var reopenedTile = reopened.Assets.Worlds.OldConsoleLanding.Content.Background.GetTiles<NeoTile>()
                .Single(tile => tile.Cell == cell);
            Assert.AreEqual(placed.valueId, reopenedTile.valueId);
            Assert.IsInstanceOf<RedNovaWarningTile>(reopenedTile);

            var sessionContent = OldConsoleLandingGridContent.ResolveForSession(
                reopened.Client,
                reopened.Assets.Worlds.OldConsoleLanding.valueId!);
            AssertPlacementOk(
                sessionContent.Background.TryConvert<BootGlyphTile>(placed.valueId),
                "convert persisted placement to BootGlyphTile class default in Session");

            Assert.IsInstanceOf<BootGlyphTile>(
                reopened.Assets.Worlds.OldConsoleLanding.Content.Background.GetTile(cell));

            var persistedAfterSession = await ReopenSampleClient(store, EnglishLocalizationOptions());
            var persistedTile = persistedAfterSession.Assets.Worlds.OldConsoleLanding.Content.Background.GetTiles<NeoTile>()
                .Single(tile => tile.Cell == cell);
            Assert.AreEqual(placed.valueId, persistedTile.valueId);
            Assert.IsInstanceOf<RedNovaWarningTile>(persistedTile);
        }

        [Test]
        public async System.Threading.Tasks.Task TileGridSaveMutation_UsesClassDefaultObjects()
        {
            var (store, client) = await LoadSampleStack(EnglishLocalizationOptions());
            var cell = new Vector2Int(21, 20);
            var saveContent = client.Assets.Worlds.OldConsoleLanding.SaveContent;

            Assert.IsNull(client.Assets.Worlds.OldConsoleLanding.Content.Objects.GetObject(cell));
            AssertPlacementOk(saveContent.Objects.TrySpawn(cell, new VaultPlaqueObject()));

            var placed = client.Assets.Worlds.OldConsoleLanding.Content.Objects.GetObject<NeoObject>(cell)!;
            Assert.IsInstanceOf<VaultPlaqueObject>(placed);
            Assert.IsNotNull(placed.valueId);

            var duplicate = saveContent.Objects.TrySpawn(cell, new PlayerSpawnObject());
            Assert.IsFalse(duplicate.Ok);
            Assert.AreEqual("tile-grid-object-cell-occupied", duplicate.ErrorCode);

            await client.CommitAsync();

            var reopened = await ReopenSampleClient(store, EnglishLocalizationOptions());
            var reopenedInstance = reopened.Assets.Worlds.OldConsoleLanding.Content.Objects.GetObject<NeoObject>(cell)!;
            Assert.AreEqual(placed.valueId, reopenedInstance.valueId);
            Assert.IsInstanceOf<VaultPlaqueObject>(reopenedInstance);

            var reopenedSaveContent = reopened.Assets.Worlds.OldConsoleLanding.SaveContent;
            AssertPlacementOk(reopenedSaveContent.Objects.TryDespawn(reopenedInstance.valueId));
            Assert.IsNull(reopened.Assets.Worlds.OldConsoleLanding.Content.Objects.GetObject(cell));
            await reopened.CommitAsync();

            var persistedAfterDespawn = await ReopenSampleClient(store, EnglishLocalizationOptions());
            Assert.IsNull(
                persistedAfterDespawn.Assets.Worlds.OldConsoleLanding.Content.Objects.GetObject(cell));
        }

        [Test]
        public async System.Threading.Tasks.Task SpawnedPlayerPositionResetsWithSessionWhileIdentityAndFootprintPersist()
        {
            var (store, client) = await LoadSampleStack(EnglishLocalizationOptions());
            var cell = new Vector2Int(21, 20);
            var content = client.Assets.Worlds.OldConsoleLanding.SaveContent;
            var player = new PlayerSpawnObject();
            AssertPlacementOk(content.Objects.TrySpawn(cell, player));
            string id = player.valueId!;
            Assert.AreEqual(new Vector3(cell.x, cell.y, 0), player.Position.Value);
            Assert.IsInstanceOf<NeoPlacementTile>(player.PlacementTiles.Single());

            // PlayerSpawnObject explicitly declares Session Position. Its Save
            // membership and footprint survive, while that coordinate resets.
            await client.CommitAsync();
            var reopened = await ReopenSampleClient(store, EnglishLocalizationOptions());
            var restored = reopened.Assets.Worlds.OldConsoleLanding.Content.Objects
                .GetObjects<PlayerSpawnObject>().Single(value => value.valueId == id);
            Assert.AreEqual(Vector3.zero, restored.Position.Value);
            Assert.IsInstanceOf<NeoPlacementTile>(restored.PlacementTiles.Single());
            Assert.AreEqual(Vector2Int.zero, restored.PlacementTiles.Single().Cell.Value);
            Assert.IsNull(reopened.Assets.Worlds.OldConsoleLanding.Content.Objects.GetObject(cell));
        }

        // Builds the generated sample client over the Phase 9 save stack (project
        // store → save synchronizer) in place of the removed loadSave/handleSave
        // delegates. Await initialization so constructor replay can yield.
        private async System.Threading.Tasks.Task<HelloWorldNeo> LoadSampleClient(NeoLocalizationOptions localizationOptions = null)
        {
            return await LoadSampleClient(SampleProjectFixture.Source, localizationOptions);
        }

        private async System.Threading.Tasks.Task<HelloWorldNeo> LoadSampleClient(
            IProjectDataSource projectSource,
            NeoLocalizationOptions localizationOptions)
        {
            var store = Own(new NeoProjectStore(
                dataSource: projectSource,
                localStore: new NeoInMemoryLocalSaveStore()));
            await store.LoadAsync();
            return Own(await HelloWorldNeo.Load(
                    store.Open("save"),
                    localizationOptions: localizationOptions));
        }

        private async System.Threading.Tasks.Task<(NeoProjectStore Store, HelloWorldNeo Client)> LoadSampleStack(
            NeoLocalizationOptions localizationOptions)
        {
            var store = Own(new NeoProjectStore(
                dataSource: SampleProjectFixture.Source,
                localStore: new NeoInMemoryLocalSaveStore()));
            await store.LoadAsync();
            return (store, await ReopenSampleClient(store, localizationOptions));
        }

        private async System.Threading.Tasks.Task<HelloWorldNeo> ReopenSampleClient(
            NeoProjectStore store,
            NeoLocalizationOptions localizationOptions)
        {
            return Own(await HelloWorldNeo.Load(
                    store.Open("save"),
                    localizationOptions: localizationOptions));
        }

        private static void AssertPlacementOk(NeoPlacementResult result, string context = null)
        {
            Assert.IsTrue(
                result.Ok,
                $"{context ?? "placement"}: {result.Message ?? result.ErrorCode}");
        }

        // Builds a raw NeoClient (not the generated HelloWorld facade) over the save
        // stack — for smoke-testing the loader against an arbitrary project schema.
        private async System.Threading.Tasks.Task<NeoClient> LoadRawClient(IProjectDataSource dataSource)
        {
            var store = Own(new NeoProjectStore(
                dataSource: dataSource,
                localStore: new NeoInMemoryLocalSaveStore()));
            await store.LoadAsync();
            return Own(await new NeoLoader().Load(store.Open("save")));
        }

        private T Own<T>(T resource) where T : System.IDisposable
        {
            ownedResources.Add(resource);
            return resource;
        }

        private static NeoLocalizationOptions EnglishLocalizationOptions()
        {
            return new NeoLocalizationOptions
            {
                localeOverride = "en-US",
                preloadSystemLocale = false,
            };
        }

        private static NeoLocalizationOptions SpanishLocalizationOptions()
        {
            return new NeoLocalizationOptions
            {
                localeOverride = "es-ES",
                preloadSystemLocale = false,
            };
        }
    }
}
