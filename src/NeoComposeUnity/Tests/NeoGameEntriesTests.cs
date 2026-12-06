// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NeoCompose.Runtime;
using NeoCompose.Unity.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace NeoCompose.Tests
{
    public partial class NeoTileGridRendererTests
    {
        /// <summary>
        /// The public entries games read instead of rebuilding SDK state: a
        /// save's write time, a placement check that commits nothing, and the
        /// post-sync generation's status. Nested here so the placement cases
        /// share this suite's grid fixture.
        /// </summary>
        public sealed class NeoGameEntriesTests
        {
            // shop-1 sits at (10, 20) and covers (10, 20) and (11, 21); the
            // spawned clone of shop-object covers its cell and the cell (3, 1)
            // away, so at (8, 20) its own cell is free and its footprint is not.
            private static readonly Vector2Int OccupiedCell = new(10, 20);
            private static readonly Vector2Int FootprintReachesOccupiedCell = new(8, 20);
            private static readonly Vector2Int FreeCell = new(40, 40);

            [Test]
            public async Task LastWriteTimeUtcIsTheCommittedSaveFilesTime()
            {
                string directory = TemporaryDirectory();
                try
                {
                    var store = new NeoFileLocalSaveStore(directory);
                    Assert.That(store.LastWriteTimeUtc("committed"), Is.Null);
                    await store.CommitSaveAsync("committed", "{}");

                    // The store's documented file name, save-{customId}.json.
                    string file = Path.Combine(directory, "save-committed.json");
                    Assert.That(File.Exists(file), Is.True);
                    Assert.That(store.LastWriteTimeUtc("committed"), Is.EqualTo(File.GetLastWriteTimeUtc(file)));
                }
                finally
                {
                    Directory.Delete(directory, recursive: true);
                }
            }

            [Test]
            public async Task LastWriteTimeUtcIsNullOnceTheSaveIsDeleted()
            {
                string directory = TemporaryDirectory();
                try
                {
                    var store = new NeoFileLocalSaveStore(directory);
                    await store.CommitSaveAsync("deleted", "{}");
                    await store.DeleteSaveAsync("deleted");

                    Assert.That(store.LastWriteTimeUtc("deleted"), Is.Null);
                }
                finally
                {
                    Directory.Delete(directory, recursive: true);
                }
            }

            [Test]
            public async Task LastWriteTimeUtcCountsAnUnwrittenCommitFromWhenItWasQueued()
            {
                string directory = TemporaryDirectory();
                try
                {
                    var store = new NeoFileLocalSaveStore(directory);
                    DateTime before = DateTime.UtcNow;
                    Awaitable writing = store.CommitSaveAsync("queued", "{}");
                    DateTime? queued = store.LastWriteTimeUtc("queued");
                    DateTime after = DateTime.UtcNow;
                    await writing;

                    Assert.That(queued, Is.Not.Null);
                    Assert.That(queued!.Value, Is.InRange(before, after));
                }
                finally
                {
                    Directory.Delete(directory, recursive: true);
                }
            }

            [TestCase(false)]
            [TestCase(true)]
            public void CheckSpawnEqualsTrySpawnOnAFreeCell(bool readOnlyLayer)
            {
                using var client = GridClient(readOnlyLayer);
                var layer = BindLayer(client, readOnlyLayer);

                AssertCheckEqualsSpawn(client, layer, FreeCell, ClonePlacementObject(client), expectedError: null);
                Assert.That(layer.GetObject(FreeCell), Is.Not.Null, "TrySpawn placed what CheckSpawn accepted.");
            }

            [TestCase(false)]
            [TestCase(true)]
            public void CheckSpawnEqualsTrySpawnOnAnOccupiedCell(bool readOnlyLayer)
            {
                using var client = GridClient(readOnlyLayer);
                var layer = BindLayer(client, readOnlyLayer);
                Assert.That(layer.GetObject(OccupiedCell), Is.Not.Null);

                AssertCheckEqualsSpawn(client, layer, OccupiedCell, ClonePlacementObject(client),
                    expectedError: "tile-grid-object-cell-occupied");
            }

            [TestCase(false)]
            [TestCase(true)]
            public void CheckSpawnEqualsTrySpawnWhenTheFootprintReachesAnOccupiedCell(bool readOnlyLayer)
            {
                using var client = GridClient(readOnlyLayer);
                var layer = BindLayer(client, readOnlyLayer);
                // A cell-by-cell GetObject check of the spawn cell misses this.
                Assert.That(layer.GetObject(FootprintReachesOccupiedCell), Is.Null);

                NeoPlacementOutcome spawned = AssertCheckEqualsSpawn(client, layer, FootprintReachesOccupiedCell,
                    ClonePlacementObject(client), expectedError: "tile-grid-object-cell-occupied");
                StringAssert.Contains("(11, 21)", spawned.Message);
            }

            [TestCase(false)]
            [TestCase(true)]
            public void CheckSpawnEqualsTrySpawnForAnObjectOfAnotherClient(bool readOnlyLayer)
            {
                using var client = GridClient(readOnlyLayer);
                using var other = GridClient(readOnlyLayer);
                var layer = BindLayer(client, readOnlyLayer);
                NeoGeneratedClassValue foreign = ClonePlacementObject(other);
                string before = Snapshot(client, layer, foreign);

                var checkedError = Assert.Throws<ArgumentException>(() => layer.CheckSpawn(FreeCell, foreign));
                Assert.That(Snapshot(client, layer, foreign), Is.EqualTo(before));
                var spawnedError = Assert.Throws<ArgumentException>(() => layer.Spawn(FreeCell, foreign));

                Assert.That(checkedError!.Message, Is.EqualTo(spawnedError!.Message));
                Assert.That(Snapshot(client, layer, foreign), Is.EqualTo(before));
            }

            [UnityTest]
            public IEnumerator CurrentReportsAFailedGenerationAndIsNullAfterARunThatClears()
            {
                NeoComposeConfig? config = NeoComposeConfig.LoadDefault();
                Assert.That(config, Is.Not.Null, "HelloWorld's Neo Compose config.");
                string missing = $"Assets/neo-game-entries-{Guid.NewGuid():N}/project.json";
                LogAssert.Expect(LogType.Error, new Regex("could not be found"));

                NeoComposePostSynchronize.Schedule(config!, missing);
                Assert.That(NeoComposePostSynchronize.Current?.Status, Is.EqualTo("Pending"));
                DateTime deadline = DateTime.UtcNow.AddMinutes(1);
                while (NeoComposePostSynchronize.Current is { Failed: false })
                {
                    Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "The run over a missing export never failed.");
                    yield return null;
                }

                NeoComposePostSynchronize.Generation? failed = NeoComposePostSynchronize.Current;
                Assert.That(failed, Is.Not.Null, "A failed generation stays until the next Schedule.");
                Assert.That(failed!.Failed, Is.True);
                Assert.That(failed.Status, Is.EqualTo("Failed"));
                Assert.That(failed.Error, Is.EqualTo("The synchronized Neo Compose project export could not be found."));

                // HelloWorld's export, copied beside no asset database, so the
                // run leaves the sample's generated tile assets alone.
                NeoComposeConfig scratch = UnityEngine.Object.Instantiate(config!);
                scratch.projectJsonDirectory = $"Temp/neo-game-entries-{Guid.NewGuid():N}";
                try
                {
                    string exported = NeoComposePostSynchronize.ProjectJsonPath(scratch);
                    CopyExport(NeoComposePostSynchronize.ProjectJsonPath(config!), exported);

                    NeoComposePostSynchronize.Schedule(scratch, exported);
                    deadline = DateTime.UtcNow.AddMinutes(5);
                    while (NeoComposePostSynchronize.Current is { } generation)
                    {
                        Assert.That(generation.Failed, Is.False, generation.Error);
                        Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "HelloWorld's post-sync run never cleared.");
                        yield return null;
                    }
                }
                finally
                {
                    if (Directory.Exists(scratch.projectJsonDirectory))
                        Directory.Delete(scratch.projectJsonDirectory, recursive: true);
                    UnityEngine.Object.DestroyImmediate(scratch);
                }
            }

            // project.json and the partition files beside it, without Unity's .meta files.
            private static void CopyExport(string projectJson, string copy)
            {
                string from = Path.GetDirectoryName(projectJson)!;
                string to = Path.GetDirectoryName(copy)!;
                Directory.CreateDirectory(Path.Combine(to, "Partitions"));
                File.Copy(projectJson, copy);
                foreach (string partition in Directory.GetFiles(Path.Combine(from, "Partitions"), "*.json"))
                    File.Copy(partition, Path.Combine(to, "Partitions", Path.GetFileName(partition)));
            }

            private static string TemporaryDirectory() =>
                Path.Combine(Path.GetTempPath(), "neo-game-entries-" + Guid.NewGuid().ToString("N"));

            private static NeoClient GridClient(bool readOnlyLayer)
            {
                var data = BuildClassBackedTileGridProjectData();
                ConfigureObjectPlacementFootprint(data, "shop-1", Vector2Int.one,
                    Vector2Int.zero, new Vector2Int(1, 1));
                ConfigureObjectPlacementFootprint(data, "shop-object", Vector2Int.one,
                    Vector2Int.zero, new Vector2Int(3, 1));
                // A read-only layer places through its grid's object link,
                // which takes saved content.
                if (readOnlyLayer)
                    data.members["object-layer-link-objects-member"].DeclaredStorage = NeoMemberStorage.Save;
                return NeoTestSaveStack.ClientFromSchema(data);
            }

            private static TestAuthoredObjectLayer BindLayer(NeoClient client, bool readOnlyLayer)
            {
                var primitive = NeoTileGridPrimitive.ResolveForSave(
                    client,
                    "town-grid",
                    BuildClassBackedReadOnlyFactories(),
                    BuildClassBackedWritableFactories(),
                    new Dictionary<Type, string> { [typeof(TestComposedObject)] = ObjectClassId });
                var importedClassIds = new[] { ObjectClassId };
                return readOnlyLayer
                    ? primitive.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, importedClassIds)
                    : primitive.BindWritableObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, importedClassIds);
            }

            private static NeoPlacementOutcome AssertCheckEqualsSpawn(
                NeoClient client,
                TestAuthoredObjectLayer layer,
                Vector2Int cell,
                NeoGeneratedClassValue entry,
                string? expectedError)
            {
                string before = Snapshot(client, layer, entry);
                NeoPlacementOutcome checkedOutcome = layer.CheckSpawn(cell, entry);
                Assert.That(Snapshot(client, layer, entry), Is.EqualTo(before), "CheckSpawn committed nothing.");

                NeoPlacementOutcome spawned = layer.Spawn(cell, entry);

                Assert.That((checkedOutcome.Ok, checkedOutcome.ErrorCode, checkedOutcome.Message),
                    Is.EqualTo((spawned.Ok, spawned.ErrorCode, spawned.Message)));
                Assert.That(spawned.ErrorCode, Is.EqualTo(expectedError), spawned.Message);
                return spawned;
            }

            // The layer's objects, the saved rows and where the entry sits.
            private static string Snapshot(NeoClient client, NeoGeneratedObjectLayerValue layer, NeoGeneratedClassValue entry) =>
                string.Join("|",
                    string.Join(",", layer.GetObjects().Select(value => value.valueId)),
                    string.Join(",", client.saveValues.Keys.OrderBy(id => id, StringComparer.Ordinal)),
                    entry.Client.ResolveValueRow(entry.valueId!)?.containerId ?? "");
        }
    }
}
