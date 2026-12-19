#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using NeoCompose.Tests.VariantSwapInPlace;
using Newtonsoft.Json.Linq;
using UnityEngine;
namespace NeoCompose.Tests
{
    public class VariantSwapInPlaceTests
    {
        private const string ExportPath = "Packages/com.ryanbliss.neocompose/Tests/VariantSwapInPlace/variant-swap.json";
        private NeoClient client = null!;
        private TestProjectNeo project = null!;
        private NeoAssetDatabase database = null!;
        private GameObject root = null!;
        private Sprite placedSprite = null!;
        private Sprite readySprite = null!;

        [SetUp]
        public void Setup()
        {
            client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(File.ReadAllText(ExportPath)), assumeCurrentSchema: false);
            project = new TestProjectNeo(client);
            placedSprite = CreateSprite("placed");
            readySprite = CreateSprite("ready");
            database = ScriptableObject.CreateInstance<NeoAssetDatabase>();
            RegisterSprites(Items.Machine.PlacedSprite.FileId, placedSprite, readySprite);
            client.assetDatabase = database;
            root = new GameObject("Variant swap grid");
        }

        [TearDown]
        public void Cleanup()
        {
            Object.DestroyImmediate(root);
            project.Dispose();
            client.Dispose();
            Object.DestroyImmediate(database);
            Object.DestroyImmediate(placedSprite.texture);
            Object.DestroyImmediate(readySprite.texture);
        }

        [Test]
        public void PlacementStatusReadsLeaveSessionUnchanged()
        {
            int before = client.sessionValues.Count;
            var first = NeoPlacementResult.FromOutcome(client, NeoPlacementOutcome.Error("occupied", "Cell is full"));
            for (int i = 0; i < 32; i++)
            {
                var placed = NeoPlacementResult.FromOutcome(client, NeoPlacementOutcome.Success());
                Assert.IsTrue(placed.Ok);
                Assert.IsNull(placed.ErrorCode);
                Assert.IsNull(placed.Message);
            }

            Assert.IsFalse(first.Ok);
            Assert.AreEqual("occupied", first.ErrorCode);
            Assert.AreEqual("Cell is full", first.Message);
            Assert.AreEqual(before, client.sessionValues.Count);
        }

        [Test]
        public void PlacementResultCanBeClonedAndStoredOnDemand()
        {
            var result = NeoPlacementResult.FromOutcome(client, NeoPlacementOutcome.Error("occupied", "Cell is full"));
            var clone = result.Clone();
            string id = result.valueId!;
            Assert.IsTrue(client.sessionValues.ContainsKey(id));
            Assert.AreEqual(id, result.valueId);
            Assert.AreNotEqual(id, clone.valueId);
            Assert.IsFalse(clone.Ok);
            Assert.AreEqual(result.ErrorCode, clone.ErrorCode);
            Assert.AreEqual(result.Message, clone.Message);
        }

        [Test]
        public void BoundLayerCountTracksSpawnAndReloadWithoutAnInstanceRow()
        {
            var garden = Stored.Grid.Content.Garden;
            int initial = garden.Count;
            Spawn();
            Assert.AreEqual(initial + 1, garden.Count);
            Reload();
            Assert.AreEqual(initial + 1, Stored.Grid.Content.Garden.Count);
        }

        // After a spawn, the first swap also clears the pins Initialize() left.
        private static readonly object[] Swaps =
        {
            new object[] { new[] { "Idle" } },
            new object[] { new[] { "Ready" } },
            new object[] { new[] { "Ready", "Idle", "Ready" } },
            new object[] { new[] { "Ready", "Base" } },
            new object[] { new[] { "Ready", "Base", "Idle", "Base" } },
        };

        // #637: a same-class ToVariant writes the new layer onto the placed
        // machine. The rendered GameObject and child renderer survive, no
        // constructor runs, and the new sprite shows.
        [TestCaseSource(nameof(Swaps))]
        public void SwapKeepsTheRenderedObjectsAndRunsNoConstructor(string[] variants)
        {
            var machine = Spawn();

            AssertSwapsInPlace(machine, variants);
        }

        [TestCaseSource(nameof(Swaps))]
        public void SwapAfterAColdLoadKeepsTheRenderedObjectsAndRunsNoConstructor(string[] variants)
        {
            Swap(Spawn(), "Idle");
            Reload();

            AssertSwapsInPlace(PlacedMachine(), variants);
        }

        [Test]
        public void ReapplyingOverridesKeepsTheUntouchedVirtualField()
        {
            var machine = Spawn();
            Probe.ToIdle(machine);
            var before = machine.BackingNode.Get<NeoMemberBool>("Enabled").value!;
            Assert.IsNotNull(before);
            Assert.IsTrue(client.HasVirtualValue(before.id));
            Probe.ToReady(machine);
            Assert.AreSame(before, machine.BackingNode.Get<NeoMemberBool>("Enabled").value);
            string ready = Observe(machine);
            Reload();
            Assert.AreEqual(ready, Observe(PlacedMachine()));
        }

        [Test]
        public void SpawnThenSwapInOneExecutionKeepsTheNewPlacementAcrossReload()
        {
            var machine = (Machine)Machine.Variants.Built.Initialize();
            client.EnterScriptWrites();
            try
            {
                Place(machine);
                Probe.ToReady(machine);
            }
            finally
            {
                client.ExitScriptWrites();
            }
            string ready = Observe(machine);
            Assert.AreEqual(ready, Observe(PlacedMachine()));
            Reload();
            Assert.AreEqual(ready, Observe(PlacedMachine()));
        }

        [Test]
        public void TwoSwapsInOneTransactionKeepIndependentFieldsAcrossReload()
        {
            var first = Spawn();
            var second = (Machine)Machine.Variants.Built.Initialize();
            Assert.IsTrue(((GardenLink)Probe.Link()).TrySpawn(new Vector2Int(3, 1), second).Ok);

            project.RunTransaction(() =>
            {
                Probe.ToReady(first);
                Probe.ToIdle(second);
            });

            var ready = Observe(first);
            var idle = Observe(second);
            Assert.AreNotEqual(ready, idle);
            Reload();
            CollectionAssert.AreEquivalent(
                new[] { ready, idle },
                Stored.Grid.Content.Garden.OfType<Machine>().Select(Observe).ToArray()
            );
        }

        [TestCaseSource(nameof(Swaps))]
        public void SwapEqualsAColdLoadOfTheSameSave(string[] variants)
        {
            var machine = Spawn();
            foreach (string variant in variants)
                Swap(machine, variant);
            string swapped = Observe(machine);

            Reload();

            Assert.AreEqual(swapped, Observe(PlacedMachine()));
        }

        [Test]
        public void UnswappedPlacementWithReplacedDataReadsItsPositionAcrossContexts()
        {
            var machine = (Machine)Machine.Variants.Built.Initialize();
            var replacement = machine.Data.Clone();
            replacement.Count = 7;
            machine.Data = replacement;
            Place(machine);
            var script = client.CreateGetterContext(NeoValueOwnership.Save);
            var placed = NSGetterEvaluator.UnwrapGeneratedValue(PlacedMachine(), script);
            var later = new NSGetterEvaluator.Context(client, null, null, valueOwnership: NeoValueOwnership.Save);
            Assert.AreEqual(7d, NeoTileGridRendererTests.ReadField(placed, later, "Data", "Count"));
            Assert.AreEqual(1d, NeoTileGridRendererTests.ReadField(placed, later, "Position", "x"));
            Assert.AreEqual(1d, NeoTileGridRendererTests.ReadField(placed, script, "Position", "x"));
            Reload();
            Assert.AreEqual(7, PlacedMachine().Data.Count);
        }

        // #638: Initialize() keeps the construction it ran. Whatever follows,
        // the machine and its nested Art each construct exactly once, and the
        // machine equals a cold load of the same save.
        [TestCase("Spawn")]
        [TestCase("SpawnThenSwap")]
        [TestCase("ToVariantUnspawned")]
        [TestCase("ColdLoad")]
        [TestCase("WriteThenSpawn")]
        [TestCase("ScriptSpawnThenSwap")]
        public void NewInstanceConstructsOnceAndEqualsAColdLoad(string flow)
        {
            // NeoScript's Place() runs Initialize(), TrySpawn and ToVariant.
            var machine = flow == "ScriptSpawnThenSwap"
                ? (Machine)Probe.Place()
                : (Machine)Machine.Variants.Built.Initialize();
            switch (flow)
            {
                case "Spawn":
                    Place(machine);
                    break;
                case "SpawnThenSwap":
                    Place(machine);
                    Probe.ToReady(machine);
                    break;
                case "ToVariantUnspawned":
                    Probe.ToReady(machine);
                    AssertConstructedOnce(machine, flow);
                    // Only a placed machine reaches the save.
                    Place(machine);
                    break;
                case "WriteThenSpawn":
                    // Writes before the spawn reach the save with the machine.
                    machine.Data.Count = 7;
                    ArtOf(machine).FlipX = true;
                    Place(machine);
                    Assert.AreEqual(7, machine.Data.Count, flow);
                    Assert.IsTrue(ArtOf(machine).FlipX, flow);
                    break;
                case "ScriptSpawnThenSwap":
                    break;
                case "ColdLoad":
                    Place(machine);
                    Probe.ToReady(machine);
                    Reload();
                    machine = PlacedMachine();
                    break;
                default:
                    throw new System.ArgumentOutOfRangeException(nameof(flow), flow, null);
            }
            AssertConstructedOnce(machine, flow);
            string live = Snapshot(machine);

            Reload();

            var cold = PlacedMachine();
            AssertConstructedOnce(cold, "cold load");
            Assert.AreEqual(live, Snapshot(cold));
        }

        private void AssertConstructedOnce(Machine machine, string flow)
        {
            Assert.AreEqual(1, client.ConstructorRunCount(machine.classId!), flow + ": Machine");
            Assert.AreEqual(1, client.ConstructorRunCount(ArtOf(machine).classId!), flow + ": Art");
        }

        // The rows the machine resolves, its wrappers, and the sprite it renders.
        private string Snapshot(Machine machine)
        {
            var renderer = new GameObject("Snapshot renderer");
            renderer.transform.SetParent(root.transform);
            renderer.AddComponent<NeoTileGridRenderer>().Render(Stored.Grid.Content);
            Assert.IsTrue(machine.TryGetGameObject(out var placed));
            var wrappers = new object[] { machine }
                .Concat(((INeoObjectCompositionSource)machine).Children)
                .Select(wrapper => wrapper.GetType().Name);
            return string.Join(
                "\n",
                Observe(machine),
                $"wrappers={string.Join(",", wrappers)}",
                $"rendered={placed!.GetComponentInChildren<SpriteRenderer>().sprite.name}",
                Rows(machine.WritableBackingNode).ToString());
        }

        private static JToken Rows(NeoMember node)
        {
            switch (node)
            {
                case NeoMemberClass fields:
                    var row = new JObject
                    {
                        ["$node"] = node.GetType().Name,
                        ["$class"] = fields.value?.classId,
                        ["$variant"] = fields.value?.instanceVariantId,
                        ["$applied"] = fields.value?.instanceAppliedVariantId,
                    };
                    foreach (var field in fields.OrderBy(field => field.Key, System.StringComparer.Ordinal))
                        row[field.Key] = Rows(field.Value);
                    return row;
                case IEnumerable<NeoMember> items:
                    return new JArray(items.Select(Rows));
                default:
                    return new JObject
                    {
                        ["$node"] = node.GetType().Name,
                        ["value"] = node.value is null ? null : JObject.FromObject(node.value)["value"],
                    };
            }
        }

        private void AssertSwapsInPlace(Machine machine, string[] variants)
        {
            root.AddComponent<NeoTileGridRenderer>().Render(Stored.Grid.Content);
            Assert.IsTrue(machine.TryGetGameObject(out var placed));
            var art = placed!.GetComponentInChildren<SpriteRenderer>();
            Assert.AreSame(placedSprite, art.sprite);

            foreach (string variant in variants)
            {
                int constructions = client.VirtualConstructionCount;
                Swap(machine, variant);

                Assert.AreEqual(constructions, client.VirtualConstructionCount, variant);
                Assert.IsTrue(machine.TryGetGameObject(out var current), variant);
                Assert.AreSame(placed, current, variant);
                Assert.AreSame(art, current!.GetComponentInChildren<SpriteRenderer>(), variant);
                Assert.AreSame(variant == "Ready" ? readySprite : placedSprite, art.sprite, variant);
            }
        }

        private static Machine Spawn()
        {
            var machine = (Machine)Machine.Variants.Built.Initialize();
            Place(machine);
            return machine;
        }

        private static void Place(Machine machine)
        {
            Assert.IsTrue(((GardenLink)Probe.Link()).TrySpawn(new Vector2Int(1, 1), machine).Ok);
        }

        private void Reload()
        {
            string save = client.SerializeSaveData();
            ProjectData schema = client.Synchronizer.Schema;
            project.Dispose();
            client.Dispose();
            client = NeoTestSaveStack.ClientFromSchema(schema, loadedSaveContent: save);
            client.assetDatabase = database;
            project = new TestProjectNeo(client);
        }

        private static void Swap(Machine machine, string variant)
        {
            switch (variant)
            {
                case "Ready":
                    Probe.ToReady(machine);
                    break;
                case "Idle":
                    Probe.ToIdle(machine);
                    break;
                case "Base":
                    Probe.ToBase(machine);
                    break;
                default:
                    throw new System.ArgumentOutOfRangeException(nameof(variant), variant, null);
            }
        }

        private static Machine PlacedMachine()
        {
            return Stored.Grid.Content.Garden.OfType<Machine>().Single();
        }

        // Everything the variants layer: the root overrides, the child
        // override, and the call-site values the constructor gave the child.
        private static string Observe(Machine machine)
        {
            var art = ArtOf(machine);
            return string.Join(
                "\n",
                $"sprite={art.Sprite.TargetId}",
                $"art={art.Name} {art.Size}",
                $"collider={machine.Collider!.Size} {machine.Collider.Offset}",
                $"sortPoint={machine.SortingGroup!.SortPoint}",
                $"count={machine.Data.Count}");
        }

        private static Art ArtOf(Machine machine)
        {
            return (Art)((INeoObjectCompositionSource)machine).Children.Single();
        }

        private void RegisterSprites(string fileId, params Sprite[] sprites)
        {
            database.SetFile(
                fileId,
                fileId + ".png",
                "Assets/Neo/Files/" + fileId + ".png",
                updatedAt: "",
                lastDownloadedAt: "",
                fileRecordHash: "",
                templateId: null,
                templateRecordHash: "",
                importSettingsVersion: "",
                sprites: sprites);
        }

        private static Sprite CreateSprite(string name)
        {
            var texture = new Texture2D(4, 4);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f), 4);
            sprite.name = name;
            return sprite;
        }
    }
}
