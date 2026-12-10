#nullable enable
using System.IO;
using System.Linq;
using NUnit.Framework;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Tests.VariantSwapInPlace;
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

        // After a spawn, the first swap also clears the pins Initialize() left.
        private static readonly object[] Swaps =
        {
            new object[] { new[] { "Idle" } },
            new object[] { new[] { "Ready" } },
            new object[] { new[] { "Ready", "Idle", "Ready" } },
            new object[] { new[] { "Ready", "Base" } },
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
            Assert.IsTrue(((GardenLink)Probe.Link()).TrySpawn(new Vector2Int(1, 1), machine).Ok);
            return machine;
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
            var art = (Art)((INeoObjectCompositionSource)machine).Children.Single();
            return string.Join(
                "\n",
                $"sprite={art.Sprite.TargetId}",
                $"art={art.Name} {art.Size}",
                $"collider={machine.Collider!.Size} {machine.Collider.Offset}",
                $"sortPoint={machine.SortingGroup!.SortPoint}",
                $"count={machine.Data.Count}");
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
