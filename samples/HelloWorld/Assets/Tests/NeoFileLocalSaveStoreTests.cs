// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NUnit.Framework;

namespace HelloWorld.Assets.Tests
{
    /// <summary>
    /// Round-trips the default file-backed <c>INeoLocalSaveStore</c>: write, list,
    /// read, and delete saves by <c>customId</c> over <c>save-{customId}.json</c> files.
    /// </summary>
    public class NeoFileLocalSaveStoreTests
    {
        private string directory;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), "neo-folder-store-" + Path.GetRandomFileName());
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        [Test]
        public async System.Threading.Tasks.Task ReplacementLeavesAnOpenReaderOnTheCompletePreviousSave()
        {
            var store = new NeoFileLocalSaveStore(directory);
            await store.CommitSaveAsync("hero", "before");
            using var reader = new StreamReader(new FileStream(Path.Combine(directory, "save-hero.json"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            await store.CommitSaveAsync("hero", "after");
            Assert.AreEqual("before", reader.ReadToEnd());
            Assert.AreEqual("after", await store.LoadSaveAsync("hero"));
            Assert.AreEqual(1, Directory.GetFiles(directory).Length);
        }

        [TestCase("../other")]
        [TestCase("nested/file")]
        [TestCase("")]
        public void StoreKeysMustBeSingleFileNames(string id)
        {
            var store = new NeoFileLocalSaveStore(directory);
            Assert.Throws<System.ArgumentException>(() => store.LoadSaveAsync(id));
            Assert.Throws<System.ArgumentException>(() => store.LoadUserAsync(id));
        }

        [Test]
        public async System.Threading.Tasks.Task ExistingPlatformFileNamesRoundTripAndBlankIdsDoNotList()
        {
            var store = new NeoFileLocalSaveStore(directory);
            if (Path.DirectorySeparatorChar == '\\')
                Assert.Throws<System.ArgumentException>(() => store.LoadSaveAsync(@"nested\file"));
            string key = Path.GetInvalidFileNameChars().Contains(':') ? "slot-1" : @"slot:1\name";
            File.WriteAllText(Path.Combine(directory, "save-" + key + ".json"), "original");
            File.WriteAllText(Path.Combine(directory, "save-.json"), "ignored");
            CollectionAssert.AreEqual(new[] { key }, await store.ListSaveIdsAsync());
            Assert.AreEqual("original", await store.LoadSaveAsync(key));
            await store.CommitSaveAsync(key, "updated");
            Assert.AreEqual("updated", await store.LoadSaveAsync(key));
        }

        [Test]
        public async System.Threading.Tasks.Task NextSaveReclaimsInterruptedStagingFile()
        {
            var store = new NeoFileLocalSaveStore(directory);
            var staging = Directory.CreateDirectory(Path.Combine(directory, ".neo-pending"));
            File.WriteAllText(Path.Combine(staging.FullName, "save-hero.json"), "partial");
            Assert.IsEmpty(await store.ListSaveIdsAsync());
            await store.CommitSaveAsync("hero", "complete");
            Assert.IsEmpty(staging.GetFiles());
            Assert.AreEqual("complete", await store.LoadSaveAsync("hero"));
        }

        [Test]
        public void UserKeyCannotAliasASave()
        {
            var store = new NeoFileLocalSaveStore(directory);
            Assert.Throws<System.ArgumentException>(() => store.LoadUserAsync("save-hero"));
        }

        [Test]
        public void RelativeDirectoryIsResolvedAtConstruction()
        {
            var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), directory);
            var store = new NeoFileLocalSaveStore(relative);
            Assert.AreEqual(directory, store.DirectoryPath);
        }

        [Test]
        public async System.Threading.Tasks.Task FailedPublishReleasesPendingWriteAndRemovesTemporaryFile()
        {
            var store = new NeoFileLocalSaveStore(directory);
            string destination = Path.Combine(directory, "save-hero.json");
            Directory.CreateDirectory(destination);
            try
            {
                await store.CommitSaveAsync("hero", "pending");
                Assert.Fail("A directory cannot be replaced with a save.");
            }
            catch (System.Exception error) when (error is IOException or System.UnauthorizedAccessException)
            {
            }
            Assert.IsNull(await store.LoadSaveAsync("hero"));
            Assert.IsEmpty(Directory.GetFiles(directory, "*", SearchOption.AllDirectories));
            Directory.Delete(destination);
            await store.CommitSaveAsync("hero", "retry");
            Assert.AreEqual("retry", File.ReadAllText(destination));
        }

        [Test]
        public async System.Threading.Tasks.Task CommitListLoadDelete_RoundTripsByCustomId()
        {
            var store = new NeoFileLocalSaveStore(directory);

            Assert.IsEmpty(store.ListSaveIdsAsync().GetAwaiter().GetResult());
            Assert.IsNull(store.LoadSaveAsync("alpha").GetAwaiter().GetResult(), "Absent save reads as null.");

            await store.CommitSaveAsync("alpha", "{\"name\":\"alpha\"}");
            await store.CommitSaveAsync("beta", "{\"name\":\"beta\"}");

            CollectionAssert.AreEquivalent(
                new[] { "alpha", "beta" },
                store.ListSaveIdsAsync().GetAwaiter().GetResult().ToArray());
            Assert.AreEqual(
                "{\"name\":\"alpha\"}",
                store.LoadSaveAsync("alpha").GetAwaiter().GetResult());

            // Overwrite in place.
            await store.CommitSaveAsync("alpha", "{\"name\":\"alpha-2\"}");
            Assert.AreEqual(
                "{\"name\":\"alpha-2\"}",
                store.LoadSaveAsync("alpha").GetAwaiter().GetResult());

            store.DeleteSaveAsync("alpha").GetAwaiter().GetResult();
            CollectionAssert.AreEquivalent(
                new[] { "beta" },
                store.ListSaveIdsAsync().GetAwaiter().GetResult().ToArray());
            Assert.IsNull(store.LoadSaveAsync("alpha").GetAwaiter().GetResult());
        }

        [Test]
        public async System.Threading.Tasks.Task UnawaitedCommitsAndDelete_KeepCallOrder()
        {
            var store = new NeoFileLocalSaveStore(directory);

            var first = store.CommitSaveAsync("alpha", "{\"name\":\"alpha-1\"}");
            var second = store.CommitSaveAsync("alpha", "{\"name\":\"alpha-2\"}");
            Assert.AreEqual(
                "{\"name\":\"alpha-2\"}",
                store.LoadSaveAsync("alpha").GetAwaiter().GetResult(),
                "A read sees the newest commit before its write lands.");
            await first;
            await second;
            Assert.AreEqual(
                "{\"name\":\"alpha-2\"}",
                File.ReadAllText(Path.Combine(directory, "save-alpha.json")),
                "The older write never lands over the newer one.");

            var stale = store.CommitSaveAsync("alpha", "{\"name\":\"alpha-3\"}");
            store.DeleteSaveAsync("alpha").GetAwaiter().GetResult();
            await stale;
            Assert.IsFalse(
                File.Exists(Path.Combine(directory, "save-alpha.json")),
                "A delete supersedes a write still in flight.");
            Assert.IsNull(store.LoadSaveAsync("alpha").GetAwaiter().GetResult());
        }

        [Test]
        public async System.Threading.Tasks.Task Files_AreNamedBySaveCustomIdConvention()
        {
            var store = new NeoFileLocalSaveStore(directory);
            await store.CommitSaveAsync("hero-42", "{}");

            Assert.IsTrue(
                File.Exists(Path.Combine(directory, "save-hero-42.json")),
                "Each save is persisted as save-{customId}.json.");
        }
    }
}
