// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using NUnit.Framework;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace NeoCompose.Tests
{
    public class NeoLoaderTests
    {
        private const string PackageRoot =
            "Packages/com.ryanbliss.neocompose/Tests";

        private static string LoadFixture(string fileName)
        {
            return File.ReadAllText(Path.Combine(PackageRoot, fileName));
        }

        [Test]
        public async Task NeoLoader_CommitPersistsGeneratedSaveWithNumericTimestamps()
        {
            // A fresh draft builds default save data; committing persists it to the
            // local store (the durable round-trip the removed handleSave delegate used
            // to perform), so the persisted JSON can be inspected here.
            var stack = NeoTestSaveStack.Create(LoadFixture("synth-example.json"));
            var client = stack.Load();
            Assert.IsNotNull(client);
            await client.CommitAsync();
            string saveBuffer = stack.PersistedContent()!;
            var save = JsonConvert.DeserializeObject<ProjectSaveData>(saveBuffer);
            Assert.IsNotNull(save);
            AssertGeneratedSaveName(save!.name);
            Assert.AreEqual("test-project", save!.projectId);
            Assert.AreEqual("version-1", save.version.id);
            Assert.AreEqual("0.1.0", save.version.label);
            Assert.Greater(save.createdAt.EpochMilliseconds, 0d);
            Assert.GreaterOrEqual(save.updatedAt.EpochMilliseconds, save.createdAt.EpochMilliseconds);

            var serialized = JObject.Parse(saveBuffer);
            Assert.AreNotEqual(JTokenType.String, serialized["createdAt"]!.Type);
            Assert.AreNotEqual(JTokenType.String, serialized["updatedAt"]!.Type);
        }

        [Test]
        public void NeoLoader_UsesCustomSaveNameBuilderForNewSaves()
        {
            var client = NeoTestSaveStack.LoadClient(
                LoadFixture("synth-example.json"),
                localizationOptions: null,
                localizationFileSource: null,
                options: new NeoSaveOptions { BuildSaveName = () => "careful-lantern-777" });

            Assert.IsNotNull(client);
            var save = JsonConvert.DeserializeObject<ProjectSaveData>(client.SerializeSaveData());
            Assert.AreEqual("careful-lantern-777", save!.name);
        }

        [Test]
        public async Task NeoLoader_WritesSaveDiagnosticsAndDedupesByCapturedValues()
        {
            var stack = NeoTestSaveStack.Create(LoadFixture("synth-example.json"));
            var client = stack.Load();
            await client.CommitAsync();

            var serialized = JObject.Parse(stack.PersistedContent()!);
            Assert.AreEqual(1, serialized["platforms"]!.Count());
            Assert.AreEqual(1, serialized["systems"]!.Count());
            Assert.AreNotEqual(JTokenType.String, serialized["platforms"]![0]!["lastSavedAt"]!.Type);
            Assert.AreNotEqual(JTokenType.String, serialized["systems"]![0]!["lastSavedAt"]!.Type);
        }

        [Test]
        public async Task NeoLoader_CommitStampsTheSnapshotItComparedAndThenSkipsANoOp()
        {
            var stack = NeoTestSaveStack.Create(LoadFixture("synth-example.json"));
            var client = stack.Load();
            await client.CommitAsync();

            // The stamped header must match a full re-serialize exactly.
            string committed = stack.PersistedContent()!;
            Assert.AreEqual(client.SerializeSaveData(), committed);

            await client.CommitAsync();
            Assert.AreEqual(committed, stack.PersistedContent());
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task NeoLoader_QueuedCommitsSettleInCallOrder(bool firstFails)
        {
            // A custom loader reads the current store's schema and user file.
            using var store = new NeoProjectStore(
                dataSource: NeoTestExport.Source(LoadFixture("synth-example.json")),
                localStore: new NeoInMemoryLocalSaveStore());
            await store.LoadAsync();
            var loader = new GatedSaveLoader(store.Schema!);
            var app = await global::Assets.Scripts.Neo.TestProjectNeo.Load(loader);

            app.Save.Score = 1;
            var first = app.CommitAsync();
            app.Save.Score = 2;
            var second = app.CommitAsync();
            Assert.IsTrue(app.Client.IsCommitting);

            await loader.WaitForCommits(1);
            if (firstFails)
                loader.gates[0].SetException(new System.InvalidOperationException("offline"));
            else
                loader.gates[0].SetResult();
            try
            {
                await first;
                Assert.IsFalse(firstFails);
            }
            catch (System.InvalidOperationException)
            {
                Assert.IsTrue(firstFails);
            }
            Assert.IsTrue(app.Client.IsCommitting, "the queued commit has not settled");

            await loader.WaitForCommits(2);
            loader.gates[1].SetResult();
            await second;
            Assert.IsFalse(app.Client.IsCommitting);
            Assert.AreEqual(app.SerializeSaveData(), loader.committed.Last(),
                "the queued commit persists the state at its turn");
            Assert.AreEqual(firstFails ? 1 : 2, loader.committed.Count);
            app.Dispose();
        }

        /// <summary>Holds each commit until the test settles its gate.</summary>
        private sealed class GatedSaveLoader : INeoSaveLoader
        {
            public readonly List<AwaitableCompletionSource> gates = new();
            public readonly List<string> committed = new();

            public GatedSaveLoader(ProjectData schema) => Schema = schema;

            public ProjectData Schema
            {
                get;
            }
            public string CustomId => "save-1";

            public Awaitable<string?> LoadSaveContentAsync() =>
                NeoAwaitable.FromResult<string?>(null);

            public async Awaitable CommitSaveContentAsync(string content, bool replaceSnapshot)
            {
                var gate = new AwaitableCompletionSource();
                gates.Add(gate);
                await gate.Awaitable;
                committed.Add(content);
            }

            // Each commit serializes on a worker before it reaches the loader.
            public async Task WaitForCommits(int count)
            {
                var deadline = System.DateTime.UtcNow.AddSeconds(30);
                while (gates.Count < count)
                {
                    Assert.Less(System.DateTime.UtcNow, deadline, "commit never reached the loader");
                    await Task.Yield();
                }
            }
        }

        [Test]
        public async Task NeoLoader_ClearsSaveDiagnosticsWhenDisabledAtRuntime()
        {
            var stack = NeoTestSaveStack.Create(LoadFixture("synth-example.json"));
            var client = stack.Load();

            client.SaveOptions.DiagnosticsEnabled = false;
            await client.CommitAsync();

            var serialized = JObject.Parse(stack.PersistedContent()!);
            Assert.AreEqual(JTokenType.Null, serialized["platforms"]!.Type);
            Assert.AreEqual(JTokenType.Null, serialized["systems"]!.Type);
            Assert.AreEqual(JTokenType.Null, serialized["inputDevices"]!.Type);
        }

        [Test]
        public void NeoLoader_PreservesLoadedSaveName()
        {
            var saveBuffer = @"{
  ""name"": ""ancient-button-321"",
  ""projectId"": ""project-1"",
  ""version"": { ""id"": ""version-1"", ""label"": ""0.1.0"" },
  ""createdAt"": 100,
  ""updatedAt"": 123,
  ""values"": {},
  ""staticBindings"": {},
  ""requiredSaveFormatRevision"": 3
}";
            var client = LoadLocalizedStringClient(localized: true, saveBuffer);

            var serialized = JObject.Parse(client.SerializeSaveData());
            Assert.AreEqual("ancient-button-321", serialized["name"]!.Value<string>());
        }

        [Test]
        public void SaveData_SerializeDoesNotChangeUpdatedAt()
        {
            var saveBuffer = @"{
  ""name"": ""quiet-fox-456"",
  ""projectId"": ""project-1"",
  ""version"": { ""id"": ""version-1"", ""label"": ""0.1.0"" },
  ""createdAt"": 100,
  ""updatedAt"": 123,
  ""values"": {},
  ""staticBindings"": {},
  ""requiredSaveFormatRevision"": 3
}";
            var client = LoadLocalizedStringClient(localized: true, saveBuffer);

            var serializedBeforeSave = JObject.Parse(client.SerializeSaveData());
            Assert.AreEqual("quiet-fox-456", serializedBeforeSave["name"]!.Value<string>());
            Assert.AreEqual(100d, serializedBeforeSave["createdAt"]!.Value<double>());
            var updatedAtBeforeSave = serializedBeforeSave["updatedAt"]!.Value<double>();

            var serializedAgain = JObject.Parse(client.SerializeSaveData());
            Assert.AreEqual(updatedAtBeforeSave, serializedAgain["updatedAt"]!.Value<double>());

        }

        [Test]
        public void SaveData_UpdatedAtChangesWhenSaveOverrideValueChanges()
        {
            var client = LoadLocalizedStringClient(
                localized: true,
                @"{
  ""name"": ""quiet-fox-456"",
  ""projectId"": ""project-1"",
  ""version"": { ""id"": ""version-1"", ""label"": ""0.1.0"" },
  ""createdAt"": 100,
  ""updatedAt"": 123,
  ""values"": {},
  ""staticBindings"": {},
  ""requiredSaveFormatRevision"": 3
}");
            var member = RequireMember<StringMember>(client, "member-title");
            var node = new NeoMemberStringWritable(client, member, null, NeoValueOwnership.Save);

            node.SetLiteralOverride("Manual Title");

            var serialized = JObject.Parse(client.SerializeSaveData());
            Assert.AreEqual(100d, serialized["createdAt"]!.Value<double>());
            Assert.Greater(serialized["updatedAt"]!.Value<double>(), 123d);
        }

        [Test]
        public void SaveData_UpdatedAtDoesNotChangeWhenSessionOverrideValueChanges()
        {
            var client = LoadLocalizedStringClient(
                localized: true,
                @"{
  ""name"": ""quiet-fox-456"",
  ""projectId"": ""project-1"",
  ""version"": { ""id"": ""version-1"", ""label"": ""0.1.0"" },
  ""createdAt"": 100,
  ""updatedAt"": 123,
  ""values"": {},
  ""staticBindings"": {},
  ""requiredSaveFormatRevision"": 3
}");
            var member = RequireMember<StringMember>(client, "member-title");
            var node = new NeoMemberStringWritable(client, member, null, NeoValueOwnership.Session);

            node.SetLiteralOverride("Session Title");

            var serialized = JObject.Parse(client.SerializeSaveData());
            Assert.AreEqual(100d, serialized["createdAt"]!.Value<double>());
            Assert.AreEqual(123d, serialized["updatedAt"]!.Value<double>());
        }

        private static void AssertGeneratedSaveName(string name)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(name));
            var parts = name.Split('-');
            Assert.AreEqual(3, parts.Length);
            Assert.IsFalse(string.IsNullOrWhiteSpace(parts[0]));
            Assert.IsFalse(string.IsNullOrWhiteSpace(parts[1]));
            Assert.IsTrue(int.TryParse(parts[2], out var suffix));
            Assert.GreaterOrEqual(suffix, 100);
            Assert.LessOrEqual(suffix, 999);
        }

        [Test]
        public void ProjectData_DeserializesLocalizationMetadata()
        {
            var data = NeoTestExport.Read(
                @"{
  ""metadata"": {
    ""schemaVersion"": 49,
    ""projectId"": ""project-1"",
    ""versionId"": ""version-1""
  },
  ""project"": { ""id"": ""project-1"" },
  ""variantFolders"": {},
  ""members"": {},
  ""values"": {},
  ""classes"": {},
  ""enums"": {},
  ""localization"": {
    ""schemaVersion"": 1,
    ""mainLocale"": ""en-US"",
    ""supportedLocales"": [
      { ""locale"": ""en-US"", ""sourceLocale"": null },
      { ""locale"": ""es-ES"", ""sourceLocale"": ""en-US"" }
    ],
    ""textIds"": [""text-title""],
    ""mainLocaleFileName"": ""en-US.json"",
    ""localeFileNames"": {
      ""en-US"": ""en-US.json"",
      ""es-ES"": ""es-ES.json""
    },
    ""formatting"": {
      ""syntax"": ""smart-format"",
      ""sourceSyntax"": ""icu""
    }
  }
}");

            Assert.IsNotNull(data);
            Assert.IsNotNull(data!.localization);
            Assert.AreEqual("en-US", data.localization!.mainLocale);
            Assert.AreEqual(2, data.localization.supportedLocales.Length);
            Assert.AreEqual("es-ES", data.localization.supportedLocales[1].locale);
            Assert.AreEqual("en-US", data.localization.supportedLocales[1].sourceLocale);
            Assert.AreEqual("text-title", data.localization.textIds[0]);
            Assert.AreEqual("es-ES.json", data.localization.localeFileNames["es-ES"]);
            Assert.AreEqual("smart-format", data.localization.formatting.syntax);
            Assert.AreEqual("icu", data.localization.formatting.sourceSyntax);
        }

        [Test]
        public void ProjectLocalizationLocaleFile_DeserializesNullValues()
        {
            var file = JsonConvert.DeserializeObject<ProjectLocalizationLocaleFile>(
                @"{
  ""schemaVersion"": 1,
  ""projectId"": ""project-1"",
  ""versionId"": ""version-1"",
  ""locale"": ""es-ES"",
  ""sourceLocale"": ""en-US"",
  ""formattingSyntax"": ""smart-format"",
  ""values"": {
    ""text-title"": ""Hola"",
    ""text-missing"": null
  }
}");

            Assert.IsNotNull(file);
            Assert.AreEqual("es-ES", file!.locale);
            Assert.AreEqual("en-US", file.sourceLocale);
            Assert.AreEqual("Hola", file.values["text-title"]);
            Assert.IsTrue(file.values.ContainsKey("text-missing"));
            Assert.IsNull(file.values["text-missing"]);
        }

        [Test]
        public void NeoLoader_LoadsRootLocalizationLocale()
        {
            var projectJson = AddLocalizationMetadata(
                LoadFixture("synth-example.json"),
                "en-US",
                "es-MX");
            var source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = new ProjectLocalizationLocaleFile
            {
                schemaVersion = 1,
                projectId = "test-project",
                versionId = "version-1",
                locale = "en-US",
                formattingSyntax = "smart-format",
                values = new Dictionary<string, string?>
                {
                    ["text-title"] = "Hello",
                },
            };

            var client = NeoTestSaveStack.LoadClient(projectJson, new NeoLocalizationOptions(), source);

            Assert.AreEqual("en-US", client.Localization.MainLocale);
            Assert.AreEqual("en-US", client.Localization.CurrentLocale);
            CollectionAssert.AreEqual(new[] { "en-US", "es-MX" }, client.Localization.SupportedLocales);
            CollectionAssert.AreEqual(new[] { "en-US" }, client.Localization.LoadedLocales.ToArray());
        }

        [Test]
        public void NeoLoader_SelectsExactLocaleOverride()
        {
            var client = LoadClientWithLocalization(new NeoLocalizationOptions
            {
                localeOverride = "es-MX",
                preloadSystemLocale = false,
            });

            Assert.AreEqual("es-MX", client.Localization.CurrentLocale);
        }

        [Test]
        public void NeoLoader_SelectsLanguageLocaleOverride()
        {
            var client = LoadClientWithLocalization(new NeoLocalizationOptions
            {
                localeOverride = "es-ES",
                preloadSystemLocale = false,
            });

            Assert.AreEqual("es-MX", client.Localization.CurrentLocale);
        }

        [Test]
        public void NeoLocalization_SetLocaleFallsBackToRoot()
        {
            var client = LoadClientWithLocalization(new NeoLocalizationOptions
            {
                localeOverride = "fr-FR",
                preloadSystemLocale = false,
            });

            Assert.AreEqual("en-US", client.Localization.CurrentLocale);

            client.Localization.SetLocale("es-AR");

            Assert.AreEqual("es-MX", client.Localization.CurrentLocale);

            client.Localization.SetLocale("ja-JP");

            Assert.AreEqual("en-US", client.Localization.CurrentLocale);
        }

        [Test]
        public void NeoLocalization_ResolvesThroughFallbackChainAndCachesLoadedLocales()
        {
            var projectJson = AddLocalizationMetadata(
                LoadFixture("synth-example.json"),
                "en-US",
                "es-MX");
            var source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = LocaleFile("en-US", null, ("title", "Hello {name}"), ("root-only", "Root"));
            source.files["es-MX"] = LocaleFile("es-MX", "en-US", ("title", "Hola {name}"), ("missing", null));

            var client = NeoTestSaveStack.LoadClient(
                projectJson,
                new NeoLocalizationOptions
                {
                    localeOverride = "es-MX",
                    preloadSystemLocale = false,
                },
                source);

            var args = new Dictionary<string, object?> { ["name"] = "Ada" };

            Assert.AreEqual("Hola Ada", client.Localization.ResolveText("title", args));
            Assert.AreEqual("Root", client.Localization.ResolveText("root-only"));
            CollectionAssert.AreEquivalent(new[] { "en-US", "es-MX" }, client.Localization.LoadedLocales);
            Assert.AreEqual(1, source.loadCounts["es-MX"]);
            Assert.AreEqual(1, source.loadCounts["en-US"]);

            Assert.AreEqual("Hola Ada", client.Localization.ResolveText("title", args));
            Assert.AreEqual(1, source.loadCounts["es-MX"]);
        }

        [Test]
        public void NeoLocalization_StreamingModeDoesNotSynchronouslyLoadNonMainLocales()
        {
            var projectJson = AddLocalizationMetadata(
                LoadFixture("synth-example.json"),
                "en-US",
                "es-MX");
            var source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = LocaleFile("en-US", null, ("title", "Hello"));
            source.files["es-MX"] = LocaleFile("es-MX", "en-US", ("title", "Hola"));

            var client = NeoTestSaveStack.LoadClient(
                projectJson,
                new NeoLocalizationOptions
                {
                    localeOverride = "es-MX",
                    preloadSystemLocale = false,
                    useStreamingAssetsForNonMainLocales = true,
                },
                source);

            Assert.AreEqual("Hello", client.Localization.ResolveText("title"));
            Assert.IsFalse(source.loadCounts.ContainsKey("es-MX"));
            CollectionAssert.AreEqual(new[] { "en-US" }, client.Localization.LoadedLocales.ToArray());
        }

        [Test]
        public async System.Threading.Tasks.Task NeoLocalization_LoadAsyncLoadsStreamingFallbackChain()
        {
            var projectJson = AddLocalizationMetadata(
                LoadFixture("synth-example.json"),
                "en-US",
                "es-MX");
            var source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = LocaleFile("en-US", null, ("title", "Hello"));
            source.streamingFiles["es-MX"] = LocaleFile("es-MX", "en-US", ("title", "Hola"));

            var client = NeoTestSaveStack.LoadClient(
                projectJson,
                new NeoLocalizationOptions
                {
                    localeOverride = "es-MX",
                    preloadSystemLocale = false,
                    useStreamingAssetsForNonMainLocales = true,
                },
                source);

            Assert.AreEqual("Hello", client.Localization.ResolveText("title"));

            await client.Localization.LoadAsync();

            Assert.AreEqual("Hola", client.Localization.ResolveText("title"));
            CollectionAssert.AreEquivalent(new[] { "en-US", "es-MX" }, client.Localization.LoadedLocales);
            Assert.AreEqual(1, source.streamingLoadCounts["es-MX"]);
        }

        [Test]
        public async System.Threading.Tasks.Task NeoLocalization_LoadLocaleAsyncCachesStreamingLocale()
        {
            var client = LoadClientWithStreamingLocalization(out var source);

            Assert.IsTrue(await client.Localization.LoadLocaleAsync("es-MX"));
            Assert.IsTrue(await client.Localization.LoadLocaleAsync("es-MX"));

            Assert.AreEqual("Hola", client.Localization.ResolveText("title"));
            Assert.AreEqual(1, source.streamingLoadCounts["es-MX"]);
        }

        [Test]
        public void NeoLocalization_RecoversFromUnknownTextIdAndFormatterErrors()
        {
            var projectJson = AddLocalizationMetadata(
                LoadFixture("synth-example.json"),
                "en-US",
                "es-MX");
            var source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = LocaleFile("en-US", null, ("bad-format", "{missing"));

            var client = NeoTestSaveStack.LoadClient(
                projectJson,
                new NeoLocalizationOptions { preloadSystemLocale = false },
                source);

            Assert.AreEqual("unknown", client.Localization.ResolveText("unknown"));
            Assert.AreEqual("{missing", client.Localization.ResolveText("bad-format"));
        }

        [Test]
        public void NeoLocalization_WarnsOnlyOncePerMissingTextId()
        {
            var localization = NeoLocalization.CreateEmpty(null);
            LogAssert.Expect(
                LogType.Warning,
                "Neo Compose localized text id 'missing-description' was not found.");

            Assert.AreEqual("missing-description", localization.ResolveText("missing-description"));
            Assert.AreEqual("missing-description", localization.ResolveText("missing-description"));
        }

        [Test]
        public void ResourcesLocalizationLocaleFileSource_RecoversFromInvalidJson()
        {
            const string assetPath = "Assets/Resources/Neo/Localization/bad-json.json";
            Directory.CreateDirectory(Path.GetDirectoryName(assetPath)!);
            File.WriteAllText(assetPath, "{ invalid json");
            AssetDatabase.Refresh();

            try
            {
                var localization = new ProjectLocalizationExport
                {
                    mainLocale = "en-US",
                    localeFileNames = new Dictionary<string, string>
                    {
                        ["en-US"] = "bad-json.json",
                    },
                };

                var source = new NeoResourcesLocalizationLocaleFileSource();

                Assert.IsFalse(source.TryLoadResourcesLocale(localization, "en-US", out var file));
                Assert.IsNull(file);
            }
            finally
            {
                AssetDatabase.DeleteAsset(assetPath);
                AssetDatabase.Refresh();
            }
        }

        [Test]
        public void NeoMemberString_TextResolvesLocalizableTextIds()
        {
            var client = LoadLocalizedStringClient(localized: true);
            var member = RequireMember<StringMember>(client, "member-title");
            var node = new NeoMemberString(client, member, null);

            Assert.AreEqual("text-title", node.TextId);
            Assert.AreEqual("Localized Title", node.Text);
        }

        [Test]
        public void NeoMemberString_KeepsTemplatesAndLiteralOverridesUnformatted()
        {
            using var client = LoadLocalizedStringClient(localized: true);
            client.Localization.TryAddLoadedLocale(LocaleFile("en-US", null, ("text-title", "Use {{wisely}}")));
            var member = RequireMember<StringMember>(client, "member-title");
            var node = new NeoMemberStringWritable(client, member, null, NeoValueOwnership.Save);

            Assert.AreEqual("Use {{wisely}}", node.Text);
            Assert.AreEqual("Use {wisely}", client.Localization.FormatResolvedText(node.Text!));
            Assert.AreEqual("text-title", node.TextId);
            node.SetLiteralOverride("Use {{literally}}");
            Assert.AreEqual("Use {{literally}}", node.Text);
            Assert.IsNull(node.TextId);
        }

        [TestCase("Hello {name}", "name")]
        [TestCase("{count:plural:1 seed|{} seeds}", "count")]
        public void NeoMemberString_PreservesArgumentsForItsConsumer(string template, string argument)
        {
            using var client = LoadLocalizedStringClient(localized: true);
            client.Localization.TryAddLoadedLocale(LocaleFile("en-US", null, ("text-title", template)));
            var node = new NeoMemberString(client, RequireMember<StringMember>(client, "member-title"), null);

            Assert.AreEqual(template, node.Text);
            StringAssert.Contains(argument, node.Text);
            Assert.AreEqual("text-title", node.TextId);
        }

        [Test]
        public void NeoMemberString_ArgumentsResolveThroughTextId()
        {
            using var client = LoadLocalizedStringClient(localized: true);
            client.Localization.TryAddLoadedLocale(LocaleFile("en-US", null, ("text-title", "Hello {name}")));
            var node = new NeoMemberString(client, RequireMember<StringMember>(client, "member-title"), null);

            Assert.AreEqual("Hello Ryan", client.Localization.ResolveText(node.TextId,
                new Dictionary<string, object?> { ["name"] = "Ryan" }));
        }

        [Test]
        public void NeoMemberString_TemplateFormatsAfterSaveReload()
        {
            const string template = "A seed that grows into a {PlantName} during the {Season}. Harvest after {GrowthDays} days.";
            string saved;
            using (var original = LoadLocalizedStringClient(localized: true))
            {
                original.Localization.TryAddLoadedLocale(LocaleFile("en-US", null, ("text-title", template)));
                var node = new NeoMemberString(original, RequireMember<StringMember>(original, "member-title"), null);
                Assert.AreEqual(template, node.Text);
                saved = original.SerializeSaveData();
            }
            using var reopened = LoadLocalizedStringClient(localized: true, initialSave: saved);
            reopened.Localization.TryAddLoadedLocale(LocaleFile("en-US", null, ("text-title", template)));
            var restored = new NeoMemberString(reopened, RequireMember<StringMember>(reopened, "member-title"), null);
            Assert.AreEqual(template, restored.Text);
            Assert.AreEqual("A seed that grows into a Sunflower during the Summer. Harvest after 4 days.",
                reopened.Localization.FormatResolvedText(restored.Text!, new Dictionary<string, object?>
                {
                    ["PlantName"] = "Sunflower",
                    ["Season"] = "Summer",
                    ["GrowthDays"] = 4,
                }));
        }

        [Test]
        public void NeoMemberString_EmptyPrimaryTextHasNoLocalizationIdentity()
        {
            var client = LoadLocalizedStringClient(localized: true, storedValue: "");
            var member = RequireMember<StringMember>(client, "member-title");
            var node = new NeoMemberString(client, member, null);

            Assert.IsNull(node.TextId);
            Assert.AreEqual("", node.Text);
        }

        [Test]
        public void NeoMemberString_TextKeepsNonLocalizableStringsLiteral()
        {
            var client = LoadLocalizedStringClient(localized: false);
            var member = RequireMember<StringMember>(client, "member-title");
            var node = new NeoMemberString(client, member, null);

            Assert.IsNull(node.TextId);
            Assert.AreEqual("text-title", node.Text);
        }

        [Test]
        public void NeoMemberString_SetLiteralOverrideDoesNotOverwriteLocalizedValue()
        {
            var client = LoadLocalizedStringClient(localized: true);
            var member = RequireMember<StringMember>(client, "member-title");
            var node = new NeoMemberStringWritable(client, member, null, NeoValueOwnership.Save);

            Assert.AreEqual("Localized Title", node.Text);

            node.SetLiteralOverride("Manual Title");

            Assert.AreEqual("Manual Title", node.Text);
            Assert.IsNull(node.TextId);
            Assert.AreEqual(NeoStringLocalizationMode.Literal, node.value!.neoLocalizationMode);

            node.ClearOverride();

            Assert.AreEqual("Localized Title", node.Text);
            Assert.AreEqual("text-title", node.TextId);
        }

        [Test]
        public void NeoMemberString_SetLiteralOverrideSupportsNullUnlessRequired()
        {
            var client = LoadLocalizedStringClient(localized: true);
            var member = RequireMember<StringMember>(client, "member-title");
            var node = new NeoMemberStringWritable(client, member, null, NeoValueOwnership.Save);

            node.SetLiteralOverride(null);

            Assert.IsNull(node.Text);
            Assert.IsNull(node.TextId);
            Assert.AreEqual(NeoStringLocalizationMode.Literal, node.value!.neoLocalizationMode);

            member.DeclaredRequirement = NeoMemberRequirementKind.Required;

            Assert.Throws<System.ArgumentNullException>(() => node.SetLiteralOverride(null));
        }

        private static NeoClient LoadClientWithLocalization(NeoLocalizationOptions options)
        {
            var projectJson = AddLocalizationMetadata(
                LoadFixture("synth-example.json"),
                "en-US",
                "es-MX");
            var source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = new ProjectLocalizationLocaleFile
            {
                schemaVersion = 1,
                projectId = "test-project",
                versionId = "version-1",
                locale = "en-US",
                formattingSyntax = "smart-format",
            };

            return NeoTestSaveStack.LoadClient(projectJson, options, source);
        }

        private static NeoClient LoadLocalizedStringClient(bool localized, string initialSave = "", string storedValue = "text-title")
        {
            var projectJson = $@"{{
  ""metadata"": {{
    ""schemaVersion"": 49,
    ""projectId"": ""project-1"",
    ""versionId"": ""version-1""
  }},
  ""project"": {{
    ""id"": ""project-1"",
    ""rootAssetsMemberId"": ""root-assets"",
    ""rootSaveFileMemberId"": ""root-save"",
    ""rootSessionMemberId"": ""root-session"",
    ""rootUserMemberId"": ""root-user""
  }},
  ""internalRecordRelations"": {{}},
  ""variantFolders"": {{}},
  ""members"": {{
    ""root-assets"": {{
      ""id"": ""root-assets"",
      ""projectId"": ""project-1"",
      ""name"": ""Assets"",
      ""kind"": 7,
      ""classId"": ""class-root"",
      ""valueId"": ""assets-value""
    }},
    ""root-save"": {{
      ""id"": ""root-save"",
      ""projectId"": ""project-1"",
      ""name"": ""Save"",
      ""kind"": 7,
      ""classId"": ""class-root""
    }},
    ""root-session"": {{
      ""id"": ""root-session"",
      ""projectId"": ""project-1"",
      ""name"": ""Session"",
      ""kind"": 7,
      ""classId"": ""class-root""
    }},
    ""root-user"": {{
      ""id"": ""root-user"",
      ""projectId"": ""project-1"",
      ""name"": ""User"",
      ""kind"": 7,
      ""storage"": 5,
      ""classId"": ""class-user""
    }},
    ""member-title"": {{
      ""id"": ""member-title"",
      ""projectId"": ""project-1"",
      ""name"": ""Title"",
      ""kind"": 3,
      ""valueId"": ""title-value"",
      ""format"": {(localized ? 0 : 1)}
    }}
  }},
  ""classes"": {{
    ""class-root"": {{
      ""id"": ""class-root"",
      ""projectId"": ""project-1"",
      ""name"": ""Root"",
      ""members"": {{ ""Title"": ""member-title"" }}
    }},
    ""class-user"": {{
      ""id"": ""class-user"",
      ""projectId"": ""project-1"",
      ""name"": ""User"",
      ""schema"": {{}},
      ""allowedStorage"": 5,
      ""uiVisibility"": 1
    }}
  }},
  ""values"": {{
    ""assets-value"": {{
      ""id"": ""assets-value"",
      ""createdAt"": ""1970-01-01T00:00:00.000Z"",
      ""updatedAt"": ""1970-01-01T00:00:00.000Z"",
      ""value"": {{ ""Title"": ""title-value"" }},
      ""classId"": ""class-root""
    }},
    ""title-value"": {{
      ""id"": ""title-value"",
      ""createdAt"": ""1970-01-01T00:00:00.000Z"",
      ""updatedAt"": ""1970-01-01T00:00:00.000Z"",
      ""value"": ""{storedValue}""
    }}
  }},
  ""enums"": {{}},
  ""dialogues"": {{}},
  ""dialogueGroups"": {{}},
  ""priorityGroups"": {{}},
  ""localization"": {{
    ""schemaVersion"": 1,
    ""mainLocale"": ""en-US"",
    ""supportedLocales"": [
      {{ ""locale"": ""en-US"", ""sourceLocale"": null }}
    ],
    ""textIds"": [""text-title""],
    ""mainLocaleFileName"": ""en-US.json"",
    ""localeFileNames"": {{ ""en-US"": ""en-US.json"" }},
    ""formatting"": {{ ""syntax"": ""smart-format"", ""sourceSyntax"": ""icu"" }}
  }}
}}";
            var source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = LocaleFile("en-US", null, ("text-title", "Localized Title"));

            return NeoTestSaveStack.LoadClient(
                projectJson,
                new NeoLocalizationOptions { preloadSystemLocale = false },
                source,
                initialSaveContent: string.IsNullOrEmpty(initialSave) ? null : initialSave);
        }

        private static T RequireMember<T>(NeoClient client, string id)
            where T : Member
        {
            if (!client.TryGetMember(id, out T? member))
            {
                Assert.Fail($"Fixture is missing member '{id}' of type {typeof(T).Name}");
                throw new System.InvalidOperationException("unreachable");
            }
            return member;
        }

        private static NeoClient LoadClientWithStreamingLocalization(
            out FakeLocalizationLocaleFileSource source)
        {
            var projectJson = AddLocalizationMetadata(
                LoadFixture("synth-example.json"),
                "en-US",
                "es-MX");
            source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = LocaleFile("en-US", null, ("title", "Hello"));
            source.streamingFiles["es-MX"] = LocaleFile("es-MX", "en-US", ("title", "Hola"));

            return NeoTestSaveStack.LoadClient(
                projectJson,
                new NeoLocalizationOptions
                {
                    localeOverride = "es-MX",
                    preloadSystemLocale = false,
                    useStreamingAssetsForNonMainLocales = true,
                },
                source);
        }

        private static string AddLocalizationMetadata(
            string projectJson,
            string mainLocale,
            string childLocale)
        {
            var json = JObject.Parse(projectJson);
            json["localization"] = JObject.Parse($@"{{
  ""schemaVersion"": 1,
  ""mainLocale"": ""{mainLocale}"",
  ""supportedLocales"": [
    {{ ""locale"": ""{mainLocale}"", ""sourceLocale"": null }},
    {{ ""locale"": ""{childLocale}"", ""sourceLocale"": ""{mainLocale}"" }}
  ],
  ""textIds"": [""text-title""],
  ""mainLocaleFileName"": ""{mainLocale}.json"",
  ""localeFileNames"": {{
    ""{mainLocale}"": ""{mainLocale}.json"",
    ""{childLocale}"": ""{childLocale}.json""
  }},
  ""formatting"": {{
    ""syntax"": ""smart-format"",
    ""sourceSyntax"": ""icu""
  }}
}}");
            return json.ToString(Formatting.None);
        }

        private static ProjectLocalizationExport RegionalLocales() => new()
        {
            mainLocale = "en-US",
            supportedLocales = new ProjectLocalizationLocale[]
            {
                new() { locale = "en-US" },
                new() { locale = "pt-PT" },
                new() { locale = "pt-BR" },
            },
        };

        [Test]
        public void UnderscoreLocaleKeepsItsRegion()
        {
            var localization = NeoLocalization.CreateEmpty(RegionalLocales());
            localization.SetLocale("pt_BR");
            Assert.AreEqual("pt-BR", localization.CurrentLocale);
        }

        [Test]
        public void LocaleFileCasingDoesNotCauseRepeatedLoads()
        {
            var source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = LocaleFile("en-us", null, ("key", "ok"));
            var localization = NeoLocalization.LoadMain(RegionalLocales(), source);
            Assert.IsTrue(localization.LoadLocale("en-US"));
            Assert.IsTrue(localization.LoadLocale("en-US"));
            Assert.AreEqual(1, source.loadCounts["en-US"]);
        }

        [Test]
        public async Task WrongLocaleCannotReplaceFallbackText()
        {
            var source = new FakeLocalizationLocaleFileSource();
            source.files["en-US"] = LocaleFile("en-US", null, ("key", "original"));
            source.streamingFiles["pt-BR"] = LocaleFile("en-US", null, ("key", "wrong"));
            var localization = NeoLocalization.LoadMain(RegionalLocales(), source,
                new NeoLocalizationOptions { useStreamingAssetsForNonMainLocales = true, localeOverride = "pt-BR" });
            Assert.IsFalse(await localization.LoadLocaleAsync("pt-BR"));
            Assert.AreEqual("original", localization.ResolveTextTemplate("key"));
            source.files["pt-BR"] = source.streamingFiles["pt-BR"];
            var resource = NeoLocalization.LoadMain(RegionalLocales(), source);
            Assert.IsFalse(resource.LoadLocale("pt-BR"));
        }

        [Test]
        public async Task StreamingLoadsShareInflightWorkAndAllowRetry()
        {
            var source = new FakeLocalizationLocaleFileSource { pending = new() };
            var localization = NeoLocalization.LoadMain(RegionalLocales(), source,
                new NeoLocalizationOptions { useStreamingAssetsForNonMainLocales = true });
            var first = localization.LoadLocaleAsync("pt-BR");
            var second = localization.LoadLocaleAsync("pt-br");
            source.pending.SetResult(null);
            Assert.IsFalse(await first);
            Assert.IsFalse(await second);
            Assert.AreEqual(1, source.streamingLoadCounts["pt-BR"]);
            source.pending = null;
            source.streamingFiles["pt-BR"] = LocaleFile("pt-BR", null, ("key", "Brazil"));
            Assert.IsTrue(await localization.LoadLocaleAsync("pt-BR"));
            Assert.AreEqual(2, source.streamingLoadCounts["pt-BR"]);
        }

        private sealed class FakeLocalizationLocaleFileSource : INeoLocalizationLocaleFileSource
        {
            public readonly Dictionary<string, ProjectLocalizationLocaleFile> files = new();
            public readonly Dictionary<string, ProjectLocalizationLocaleFile> streamingFiles = new();
            public readonly Dictionary<string, int> loadCounts = new();
            public TaskCompletionSource<ProjectLocalizationLocaleFile?>? pending;
            public readonly Dictionary<string, int> streamingLoadCounts = new();

            public bool TryLoadResourcesLocale(
                ProjectLocalizationExport localization,
                string locale,
                out ProjectLocalizationLocaleFile? file)
            {
                loadCounts[locale] = loadCounts.TryGetValue(locale, out var count) ? count + 1 : 1;
                return files.TryGetValue(locale, out file);
            }

            public System.Threading.Tasks.Task<ProjectLocalizationLocaleFile?> LoadStreamingAssetsLocaleAsync(
                ProjectLocalizationExport localization,
                string locale,
                string streamingAssetsRelativePath)
            {
                streamingLoadCounts[locale] = streamingLoadCounts.TryGetValue(locale, out var count)
                    ? count + 1
                    : 1;
                if (pending != null)
                    return pending.Task;
                streamingFiles.TryGetValue(locale, out var file);
                return System.Threading.Tasks.Task.FromResult<ProjectLocalizationLocaleFile?>(file);
            }
        }

        private static ProjectLocalizationLocaleFile LocaleFile(
            string locale,
            string? sourceLocale,
            params (string id, string? value)[] values)
        {
            return new ProjectLocalizationLocaleFile
            {
                schemaVersion = 1,
                projectId = "test-project",
                versionId = "version-1",
                locale = locale,
                sourceLocale = sourceLocale,
                formattingSyntax = "smart-format",
                values = values.ToDictionary(entry => entry.id, entry => entry.value),
            };
        }
    }
}
