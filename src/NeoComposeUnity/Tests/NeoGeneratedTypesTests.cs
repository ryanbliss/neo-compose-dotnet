// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.IO;
using System.Collections.Generic;
using System.Linq;
using Assets.Scripts.Neo;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace NeoCompose.Tests
{
    public class NeoGeneratedTypesTests
    {
        private const string PackageRoot =
            "Packages/com.ryanbliss.neocompose/Tests";

        private static string LoadFixture(string fileName)
        {
            return File.ReadAllText(Path.Combine(PackageRoot, fileName));
        }

        private static TestProjectNeo LoadGeneratedClient(
            out string saveBuffer,
            NeoDialogueRuntimeOptions? dialogueOptions = null)
        {
            var stack = NeoTestSaveStack.Create(LoadFixture("synth-example.json"));
            var app = new TestProjectNeo(NeoTestSaveStack.LoadSynchronously(stack.Synchronizer), dialogueOptions);
            saveBuffer = app.SerializeSaveData();
            return app;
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

        /// <summary>
        /// Inbound live save sessions (specs/live-save-sessions.md): a merged
        /// content blob applies into the running value graph in place, raising
        /// the same typed change events local writes raise, and rows the blob
        /// no longer carries fall back to authored defaults.
        /// </summary>
        [Test]
        public void ApplyExternalSaveContent_AppliesInboundLiveEditsInPlace()
        {
            var app = LoadGeneratedClient(out _);

            // Capture content with Score=2 as the "inbound co-editor edit".
            app.Save.Score = 2;
            var inbound = app.SerializeSaveData();

            // The running game has since moved on locally.
            app.Save.Score = 1;
            Assert.AreEqual(1, app.Save.Score);

            var changed = new System.Collections.Generic.List<int>();
            var sources = new System.Collections.Generic.List<NeoChangeSource>();
            using var subscription = app.Save.OnChanged(
                Root.Fields.Score, (score, source) =>
                {
                    changed.Add(score);
                    sources.Add(source);
                });

            app.Client.ApplyExternalSaveContent(inbound);

            Assert.AreEqual(2, app.Save.Score, "the inbound row re-shadowed the value");
            Assert.That(changed, Has.Count.EqualTo(1), "typed subscription fired once");
            Assert.AreEqual(
                NeoChangeSource.External,
                sources[0],
                "the inbound apply reports an external change source");

            // Re-applying identical content disturbs nothing.
            app.Client.ApplyExternalSaveContent(inbound);
            Assert.That(changed, Has.Count.EqualTo(1));

            // A plain local write reports Local.
            app.Save.Score = 3;
            Assert.AreEqual(NeoChangeSource.Local, sources[^1]);
        }

        /// <summary>
        /// Shadows the inbound content no longer carries (the web's "Reset to
        /// default") fall back to the authored value graph.
        /// </summary>
        [Test]
        public void ApplyExternalSaveContent_RestoresDroppedShadowsToAuthored()
        {
            var app = LoadGeneratedClient(out _);
            var authoredScore = app.Save.Score;
            var pristine = app.SerializeSaveData();

            app.Save.Score = authoredScore + 5;
            Assert.AreEqual(authoredScore + 5, app.Save.Score);

            app.Client.ApplyExternalSaveContent(pristine);

            Assert.AreEqual(
                authoredScore,
                app.Save.Score,
                "the dropped shadow falls back to the authored default");
        }

        /// <summary>
        /// The client subscribes to <see cref="INeoLiveContentSource"/> on
        /// construction and applies inbound live content itself — games never
        /// wire the synchronizer to the client by hand. Disposal detaches it.
        /// </summary>
        [Test]
        public async System.Threading.Tasks.Task LiveContentSource_AppliesInboundContentWithoutManualWiring()
        {
            using var store = await LoadCurrentStoreAsync();
            var loader = new LiveContentLoader(store.Open("test-save"));
            var app = await TestProjectNeo.Load(loader);

            app.Save.Score = 7;
            var inbound = app.SerializeSaveData();
            app.Save.Score = 1;

            var sources = new List<NeoChangeSource>();
            using var subscription = app.Save.OnChanged(
                Root.Fields.Score, (_, source) => sources.Add(source));

            loader.RaiseLiveContent(inbound);

            Assert.AreEqual(7, app.Save.Score, "the client applied the inbound content itself");
            Assert.AreEqual(NeoChangeSource.External, sources[0]);

            app.Dispose();
            loader.RaiseLiveContent(inbound);
            Assert.That(
                sources,
                Has.Count.EqualTo(1),
                "a disposed client detaches from the live content source");
        }

        [Test]
        public async System.Threading.Tasks.Task LiveContentSource_KeepsLatestUpdateDuringInitialization()
        {
            using var source = LoadGeneratedClient(out _);
            source.Save.Score = 7;
            var first = source.SerializeSaveData();
            source.Save.Score = 9;
            var latest = source.SerializeSaveData();
            using var store = await LoadCurrentStoreAsync();
            var loader = new LiveContentLoader(store.Open("test-save"));
            var pending = TestProjectNeo.Load(loader);
            Assert.IsFalse(pending.GetAwaiter().IsCompleted);
            loader.RaiseLiveContent(first);
            loader.RaiseLiveContent(latest);
            using var app = await pending;
            Assert.AreEqual(9, app.Save.Score, "Load must include the latest update received while it yielded.");
            Assert.AreEqual(1, loader.SubscriberCount, "Only the normal live subscription should remain.");
            loader.RaiseLiveContent(first);
            Assert.AreEqual(7, app.Save.Score, "Live updates still work after initialization.");
            app.Dispose();
            Assert.AreEqual(0, loader.SubscriberCount);
        }

        [Test]
        public async System.Threading.Tasks.Task LiveContentSource_CancellationDetachesInitializationListener()
        {
            using var store = await LoadCurrentStoreAsync();
            var loader = new LiveContentLoader(store.Open("test-save"));
            using var cancellation = new System.Threading.CancellationTokenSource();
            var pending = TestProjectNeo.Load(loader, cancellationToken: cancellation.Token);
            Assert.IsFalse(pending.GetAwaiter().IsCompleted);
            Assert.AreEqual(1, loader.SubscriberCount);
            cancellation.Cancel();
            try
            {
                using var unexpected = await pending;
                Assert.Fail("Loading should have been canceled.");
            }
            catch (System.OperationCanceledException) { }
            Assert.AreEqual(0, loader.SubscriberCount);
        }

        [Test]
        public async System.Threading.Tasks.Task LiveContentSource_FailedInitializationDetachesListener()
        {
            using var store = await LoadCurrentStoreAsync();
            var loader = new LiveContentLoader(store.Open("test-save"));
            var pending = TestProjectNeo.Load(loader);
            loader.RaiseLiveContent("invalid-save-content");
            try
            {
                using var unexpected = await pending;
                Assert.Fail("Loading should reject malformed buffered content.");
            }
            catch (System.InvalidOperationException error)
            {
                StringAssert.Contains("could not be parsed", error.Message);
            }
            Assert.AreEqual(0, loader.SubscriberCount);
        }

        // A custom loader reads the current store's schema and user file.
        private static async System.Threading.Tasks.Task<NeoProjectStore> LoadCurrentStoreAsync()
        {
            var store = new NeoProjectStore(
                dataSource: NeoTestExport.Source(LoadFixture("synth-example.json")),
                localStore: new NeoInMemoryLocalSaveStore());
            await store.LoadAsync();
            return store;
        }

        /// <summary>
        /// Wraps the current store's synchronizer so the test controls when live
        /// content arrives (the real synchronizer only raises it from a live
        /// session's websocket push).
        /// </summary>
        private sealed class LiveContentLoader : INeoSaveLoader, INeoLiveContentSource
        {
            private readonly INeoSaveLoader inner;

            public LiveContentLoader(INeoSaveLoader inner)
            {
                this.inner = inner;
            }

            public ProjectData Schema => inner.Schema;
            public string CustomId => inner.CustomId;

            public UnityEngine.Awaitable<string?> LoadSaveContentAsync() =>
                inner.LoadSaveContentAsync();

            public UnityEngine.Awaitable CommitSaveContentAsync(string content, bool replaceSnapshot) =>
                inner.CommitSaveContentAsync(content, replaceSnapshot);

            public event System.Action<string>? OnLiveContentChanged;
            public int SubscriberCount => OnLiveContentChanged?.GetInvocationList().Length ?? 0;

            public void RaiseLiveContent(string content) =>
                OnLiveContentChanged?.Invoke(content);
        }

        private sealed class VectorFunctionHandler : IHeroFunctionHandler
        {
            public Vector3 MoveTo(Vector3 destination, Vector2Int? cell)
            {
                return cell.HasValue
                    ? destination + new Vector3(cell.Value.x, cell.Value.y, 0)
                    : destination;
            }

            public float Total(IReadOnlyList<float> amounts, IReadOnlyDictionary<string, float>? scales)
            {
                float scale = scales is not null && scales.TryGetValue("all", out float all) ? all : 1f;
                return amounts.Sum() * scale;
            }
        }

        private sealed class DeferredTransformHandler : IGenericFunctionContractFunctionHandler<Hero>
        {
            public Hero Transform(Hero value) => value;

            public void TransformLater(Hero value, NeoDeferredFunction<Hero> deferred)
            {
                deferred.Complete(value);
            }

            public IReadOnlyGenericFunctionBox<Hero> TransformBox(
                IReadOnlyGenericFunctionBox<Hero> value) => value;
        }

        [Test]
        public void GeneratedRootClient_WrapsClientAndEnumHelpersSupportUnknownIds()
        {
            var app = LoadGeneratedClient(out _);
            INeoClient host = app;

            Assert.IsNotNull(app.Client);
            Assert.IsNotNull(app.Assets);
            Assert.IsNotNull(app.Save);
            Assert.IsNotNull(app.Session);
            Assert.AreSame(app.Client.SessionRoot, host.SessionRoot);
            Assert.IsNotNull(host.FindUnlinkedSaveValueIds());
            // The option id is whatever the fixture's enum declares, so read
            // it off the generated member rather than restating it — what
            // matters is that the generated lookup round-trips it.
            Assert.IsNotEmpty(Element.fire.OptionId());
            Assert.AreEqual(Element.fire, ElementOptions.FromOptionId(Element.fire.OptionId()));
            Assert.IsTrue(ElementOptions.IsKnown(Element.fire.OptionId()));
            Assert.IsFalse(ElementOptions.IsKnown("modded-element"));
        }

        [Test]
        public void GeneratedPropertySetter_WritesThroughReadOnlyInterfaceReceiver()
        {
            var app = LoadGeneratedClient(out _);
            IReadOnlyRoot readOnlyRoot = app.Save;

            readOnlyRoot.Active = true;

            Assert.AreEqual(true, app.Session.Flag);
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedLoad_PassesCustomSaveNameBuilderToNeoClient()
        {
            var stack = NeoTestSaveStack.Create(LoadFixture("synth-example.json"));
            var app = await TestProjectNeo.Load(
                stack.Synchronizer,
                saveOptions: new NeoSaveOptions { BuildSaveName = () => "patient-comet-808" });

            Assert.IsNotNull(app);
            var save = JsonConvert.DeserializeObject<ProjectSaveData>(app.SerializeSaveData());
            Assert.AreEqual("patient-comet-808", save!.name);
        }

        [Test]
        public void GeneratedEnum_TextResolvesThroughLocalization()
        {
            var app = LoadGeneratedClient(out _);
            app.Client.Localization.TryAddLoadedLocale(new ProjectLocalizationLocaleFile
            {
                schemaVersion = 1,
                projectId = "test-project",
                versionId = "version-1",
                locale = "en-US",
                formattingSyntax = "smart-format",
                values = new Dictionary<string, string?>
                {
                    ["Fire"] = "Localized Fire",
                },
            });

            Assert.AreEqual("Fire", Element.fire.TextId());
            Assert.AreEqual("Localized Fire", Element.fire.Text());
            Assert.AreEqual("Localized Fire", Element.fire.Text(app.Client));
            // An undeclared option id has no authored text, so its id stands in.
            Assert.AreEqual(
                "modded-element",
                ElementOptions.FromOptionId("modded-element").TextId());
        }

        [Test]
        public void GeneratedRootClient_DisposeForwardsToRuntimeClient()
        {
            var app = LoadGeneratedClient(out _);
            var client = app.Client;
            System.IDisposable disposable = app;

            disposable.Dispose();

            Assert.IsTrue(client.IsDisposed);
            Assert.Throws<System.ObjectDisposedException>(() =>
            {
                app.Dialogues.Standard.TryTrigger();
            });
            Assert.DoesNotThrow(() => disposable.Dispose());
        }

        [TestCase(NeoValueOwnership.Save)]
        [TestCase(NeoValueOwnership.Session)]
        public void ReadOnlyGeneratedViewKeepsBackingStoreForComputedMemberContext(NeoValueOwnership ownership)
        {
            var app = LoadGeneratedClient(out _);
            var member = RequireMember<ClassMember>(app.Client, "member-derived");
            var writable = new Derived(app.Client,
                new NeoMemberClassWritable(app.Client, member, null, ownership), false, ownership);
            writable.Name = "Stored receiver";
            using var view = new Derived(app.Client,
                new NeoMemberClass(app.Client, member, writable.valueId, ownership), true);
            Assert.IsTrue(view.IsReadOnly);
            Assert.IsFalse(view.TryWritable(out Derived _));
            Assert.AreEqual("Stored receiver", view.WritableBackingNode.Get<NeoMemberString>("Name").Text,
                "Computed members and functions use this context even through a read-only interface.");
        }

        [Test]
        public void GeneratedInheritance_ReadsInheritedAndOwnedMembers()
        {
            var app = LoadGeneratedClient(out _);
            var derivedMember = RequireMember<ClassMember>(app.Client, "member-derived");
            var derivedNode = (NeoMemberClassWritable)NeoMember.CreateWritable(
                app.Client,
                derivedMember,
                null,
                NeoValueOwnership.Save);

            var generatedSaved = Derived.CreateWritable(app.Client, derivedNode);
            generatedSaved.Name = "Ancestor Name";
            generatedSaved.Health = 33;

            IReadOnlyBase asBase = generatedSaved;

            Assert.AreEqual("Ancestor Name", asBase.Name);
            Assert.AreEqual(33, generatedSaved.Health);
            Assert.IsTrue(asBase.TryWritable(out Derived writableDerived));
            Assert.AreSame(generatedSaved, writableDerived);
        }

        [Test]
        public void GeneratedSavedInheritance_SettersUpdateRuntimeValues()
        {
            var app = LoadGeneratedClient(out _);
            var derivedMember = RequireMember<ClassMember>(app.Client, "member-derived");
            var derivedNode = (NeoMemberClassWritable)NeoMember.CreateWritable(
                app.Client,
                derivedMember,
                null,
                NeoValueOwnership.Save);

            var generated = Derived.CreateWritable(app.Client, derivedNode);

            generated.Name = "Saved Name";
            generated.Health = 44;

            Assert.AreEqual("Saved Name", generated.Name);
            Assert.AreEqual(44, generated.Health);
            Assert.IsTrue(app.SerializeSaveData().Contains("Saved Name"));
        }

        [Test]
        public void GeneratedWrapper_DisposeUnsubscribesFromMemberChanges()
        {
            var app = LoadGeneratedClient(out _);
            var derivedMember = RequireMember<ClassMember>(app.Client, "member-derived");
            var derivedNode = (NeoMemberClassWritable)NeoMember.CreateWritable(
                app.Client,
                derivedMember,
                null);
            var generated = Derived.CreateWritable(app.Client, derivedNode);
            int changes = 0;
            generated.OnChanged(Derived.Fields.Name, (_, _) => changes++);

            generated.Name = "Before Dispose";
            Assert.Greater(changes, 0);

            int beforeDispose = changes;
            generated.Dispose();
            var generatedSaved = Derived.CreateWritable(app.Client, derivedNode);
            generatedSaved.Name = "After Dispose";
            Assert.AreEqual(beforeDispose, changes);
        }

        [Test]
        public void FieldSetsCheckTokenIdentityAndRejectMissingReaders()
        {
            var first = new NeoField<int>("Same", static _ => 1);
            var other = new NeoField<int>("Same", static _ => 2);
            var fields = new NeoFieldSet(first);
            Assert.Throws<System.ArgumentException>(() => new NeoFieldSet(other, first));
            Assert.Throws<System.ArgumentException>(() => new NeoFieldSet(new NeoField<int>("Missing")));
            var second = new NeoFieldSet(other);
            Assert.That(fields.Contains(first));
            Assert.That(fields.Contains(other), Is.False);
            Assert.That(second.Contains(first), Is.False);
        }

        [Test]
        public void FieldReadersFollowTheDeclaringTypeEvenWhenTheSlotMatches()
        {
            var app = LoadGeneratedClient(out _);
            var member = RequireMember<ClassMember>(app.Client, "member-derived");
            var node = (NeoMemberClassWritable)NeoMember.CreateWritable(app.Client, member, null);
            var value = Derived.CreateWritable(app.Client, node);
            string? observed = null;
            using var subscription = value.OnChanged(Base.Fields.Name, (name, _) => observed = name);
            value.Name = "Inherited";
            Assert.That(observed, Is.EqualTo("Inherited"));
            Assert.That(value.GetLocalizedTextId(Base.Fields.Name), Is.EqualTo(value.GetLocalizedTextId(Derived.Fields.Name)));
            Assert.That(value.GetLocalizedTextId(Derived.Fields.Health), Is.Null);
            var foreign = new NeoField<string?>("Name", static _ => "wrong");
            _ = new NeoFieldSet(foreign);
            Assert.Throws<System.ArgumentException>(() => value.OnChanged(foreign, (_, _) => { }));
        }

        [Test]
        public void CachedViewsSurviveUnrelatedRegistrationsAndExpireForEveryAliasOnDisposal()
        {
            var app = LoadGeneratedClient(out _);
            var client = app.Client;
            var member = RequireMember<ClassMember>(client, "member-derived");
            var node = new NeoMemberClassWritable(client, member, null);
            var alias = new NeoMemberClassWritable(client, member, null);
            var first = Derived.CreateWritable(client, node);
            Assert.That(Derived.CreateWritable(client, alias), Is.SameAs(first));
            int version = node.keptGeneration;
            var unrelated = RequireMember<ClassMember>(client, "member-hero");
            using (Hero.CreateWritable(client, new NeoMemberClassWritable(client, unrelated, null)))
                Assert.That(Derived.CreateWritable(client, node), Is.SameAs(first));
            Assert.That(Derived.CreateWritable(client, node), Is.SameAs(first));
            Assert.That(node.keptGeneration, Is.EqualTo(version));
            first.Dispose();
            var next = Derived.CreateWritable(client, alias);
            Assert.That(next, Is.Not.SameAs(first));
            Assert.That(Derived.CreateWritable(client, node), Is.SameAs(next));
        }

        [Test]
        public void GeneratedWrapper_FieldOnChanged_ReceivesTypedValue()
        {
            var app = LoadGeneratedClient(out _);
            var derivedMember = RequireMember<ClassMember>(app.Client, "member-derived");
            var derivedNode = (NeoMemberClassWritable)NeoMember.CreateWritable(
                app.Client,
                derivedMember,
                null);
            var generated = Derived.CreateWritable(app.Client, derivedNode);
            string? observed = null;
            int changes = 0;
            using var subscription = generated.OnChanged(Derived.Fields.Name, (value, _) =>
            {
                observed = value;
                changes++;
            });

            generated.Name = "Typed Name";

            Assert.AreEqual("Typed Name", observed);
            Assert.AreEqual(1, changes);

            generated.Name = "Typed Name Again";

            Assert.AreEqual("Typed Name Again", observed);
            Assert.AreEqual(2, changes);
        }

        [Test]
        public void GeneratedWrapper_FieldOnChanged_IgnoresSiblingFieldWrites()
        {
            var app = LoadGeneratedClient(out _);
            var derivedMember = RequireMember<ClassMember>(app.Client, "member-derived");
            var derivedNode = (NeoMemberClassWritable)NeoMember.CreateWritable(
                app.Client,
                derivedMember,
                null);
            var generated = Derived.CreateWritable(app.Client, derivedNode);
            // The first write creates the row, which every field hears.
            generated.Name = "Created";
            int nameChanges = 0;
            int healthChanges = 0;
            using var name = generated.OnChanged(Derived.Fields.Name, (_, _) => nameChanges++);
            using var health = generated.OnChanged(Derived.Fields.Health, (_, _) => healthChanges++);

            generated.Health = 12;

            Assert.AreEqual(0, nameChanges);
            Assert.AreEqual(1, healthChanges);

            generated.Name = "Sibling";

            Assert.AreEqual(1, nameChanges);
            Assert.AreEqual(1, healthChanges);
        }

        [Test]
        public void GeneratedWrapper_GetLocalizedTextId_ReturnsTextIdForFieldTokens()
        {
            var app = LoadGeneratedClient(out _);
            var derivedMember = RequireMember<ClassMember>(app.Client, "member-derived");
            var derivedNode = (NeoMemberClassWritable)NeoMember.CreateWritable(
                app.Client,
                derivedMember,
                null,
                NeoValueOwnership.Save);
            var generated = Derived.CreateWritable(app.Client, derivedNode);

            generated.Name = "text-hero-name";
            var nameNode = derivedNode.Get<NeoMemberStringWritable>("Name");
            nameNode.value!.neoLocalizationMode = NeoStringLocalizationMode.TextId;
            app.Client.SetWritableValue(NeoValueOwnership.Save, nameNode.value);

            Assert.AreEqual(
                "text-hero-name",
                generated.GetLocalizedTextId(Derived.Fields.Name));
            Assert.IsNull(generated.GetLocalizedTextId(Derived.Fields.Health));

            generated.Name = "Literal Name";

            Assert.IsNull(generated.GetLocalizedTextId(Derived.Fields.Name));
            Assert.Throws<System.ArgumentException>(
                () => generated.GetLocalizedTextId(Hero.Fields.Name));
        }

        [Test]
        public void GeneratedChangesIgnoreDependencyNotificationsAfterRowRemoval()
        {
            using var app = LoadGeneratedClient(out _);
            var hero = new Hero(Name: "Removed", Health: 7);
            var node = hero.BackingNode;
            var name = node.Get<NeoMemberString>("Name");
            int notifications = 0;
            using var batch = hero.OnChanged(_ => notifications++);
            using var field = hero.OnChanged(Hero.Fields.Name, (_, _) => notifications++);
            var signal = (System.Action<NeoMember>)System.Delegate.CreateDelegate(typeof(System.Action<NeoMember>), node,
                typeof(NeoMember).GetMethod("NotifyChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    null, new[] { typeof(NeoMember) }, null)!);
            // Grid dependencies publish before removed member views are retired.
            // A final notification must not re-evaluate a deleted receiver.
            app.Client.OnWritableValuesPublished += (_, _) => { signal(name); signal(node); };
            var plan = new NeoWritePlan(app.Client);
            plan.Remove(hero.ValueOwnership, hero.valueId!);
            plan.Commit();
            Assert.That(notifications, Is.Zero);
        }

        [Test]
        public void GeneratedWrapper_AcceptsAncestorFieldTokens()
        {
            var app = LoadGeneratedClient(out _);
            var derivedMember = RequireMember<ClassMember>(app.Client, "member-derived");
            var derivedNode = (NeoMemberClassWritable)NeoMember.CreateWritable(
                app.Client,
                derivedMember,
                null);
            var generated = Derived.CreateWritable(app.Client, derivedNode);
            string? observed = null;
            NeoChangedArgs<Derived.Fields>? batch = null;
            using var field = generated.OnChanged(Base.Fields.Name, (value, _) => observed = value);
            using var batchSubscription = generated.OnChanged(args => batch = args);

            generated.Name = "Inherited Name";

            Assert.AreEqual("Inherited Name", observed);
            Assert.IsTrue(batch!.Has(Base.Fields.Name));
            Assert.IsTrue(batch.TryGet(Base.Fields.Name, out string? name));
            Assert.AreEqual("Inherited Name", name);
            Assert.IsFalse(batch.Has(Hero.Fields.Health));
            Assert.IsNull(generated.GetLocalizedTextId(Base.Fields.Name));
            Assert.Throws<System.ArgumentException>(
                () => generated.OnChanged(Hero.Fields.Name, (_, _) => { }));
        }

        [Test]
        public void GeneratedWrapper_BatchOnChanged_ReportsChangedField()
        {
            var app = LoadGeneratedClient(out _);
            var derivedMember = RequireMember<ClassMember>(app.Client, "member-derived");
            var derivedNode = (NeoMemberClassWritable)NeoMember.CreateWritable(
                app.Client,
                derivedMember,
                null);
            var generated = Derived.CreateWritable(app.Client, derivedNode);
            NeoChangedArgs<Derived.Fields>? observed = null;
            using var subscription = generated.OnChanged(args => observed = args);

            generated.Health = 42;

            Assert.IsNotNull(observed);
            Assert.IsTrue(observed!.TryGet(Derived.Fields.Health, out int? health));
            Assert.AreEqual(42, health);
            Assert.IsFalse(observed.Has(Derived.Fields.Name));
            var retained = observed;
            Assert.That(retained.Changes.Count, Is.EqualTo(1));
            CollectionAssert.AreEqual(new INeoField[] { Derived.Fields.Health }, retained.Changes.Keys);
            CollectionAssert.AreEqual(new object?[] { 42 }, retained.Changes.Values);
            Assert.Throws<System.ArgumentNullException>(() => retained.Changes.ContainsKey(null!));
            generated.Health = 99;
            Assert.That(retained.Changes[Derived.Fields.Health], Is.EqualTo(42));
            Assert.That(observed!.Changes[Derived.Fields.Health], Is.EqualTo(99));
        }

        [Test]
        public void GeneratedConstructor_AddsClassListEntryReadableThroughGeneratedRoot()
        {
            var app = LoadGeneratedClient(out _);

            app.Client.save.GetOrCreateCollection<NeoMemberListWritable>("Heroes");
            app.Save.Heroes!.Add(new Hero(Name: "Ada", Health: 7));

            Assert.AreEqual(1, app.Save.Heroes!.Count);
            var hero = app.Save.Heroes![0];
            Assert.IsNotNull(hero);
            Assert.AreEqual("Ada", hero!.Name);
            Assert.AreEqual(7, hero.Health);

            var heroesNode = app.Client.save.Get<NeoMemberListWritable>("Heroes");
            var childNode = (NeoMemberClass)heroesNode[0];
            Assert.IsNotNull(childNode.overrideValueId);
            Assert.IsTrue(app.Client.TryGetValue<ObjectMemberValue>(
                childNode.overrideValueId!,
                out ObjectMemberValue? row));
            Assert.AreEqual("class-hero", row!.classId);
            Assert.IsTrue(app.SerializeSaveData().Contains("Ada"));
        }

        [Test]
        public void GeneratedConstructor_UsesMemberDefaultsForOmittedArguments()
        {
            var app = LoadGeneratedClient(out _);
            RequireMember<StringMember>(app.Client, "member-name").DeclaredRequirement = NeoMemberRequirementKind.Required;
            RequireMember<IntMember>(app.Client, "member-health").DeclaredRequirement = NeoMemberRequirementKind.Required;

            var hero = new Hero();

            Assert.AreEqual("Hero", hero.Name);
            Assert.AreEqual(100, hero.Health);
        }

        [Test]
        public void StoredViews_ReuseWrappersAndReadCurrentValues()
        {
            var app = LoadGeneratedClient(out _);
            var hero = new Hero(Position: new NeoVector3(1, 2, 3),
                GridCell: new NeoVector3Int(4, 5, 6),
                Path: new[] { new NeoVector3(7, 8, 9) });
            var position = hero.Position;
            var path = hero.Path;
            var readOnlyPath = ((IReadOnlyHero)hero).Path;
            Assert.AreSame(position, hero.Position);
            Assert.AreSame(path, hero.Path);
            Assert.AreSame(readOnlyPath, ((IReadOnlyHero)hero).Path);
            Assert.AreNotSame(path, readOnlyPath);

            hero.Position = new Vector3(10, 11, 12);
            Assert.AreEqual(new Vector3(10, 11, 12), (Vector3)hero.Position);
            // Existing views read current state while their backing node survives.
            Assert.AreEqual((Vector3)hero.Position, (Vector3)position);
            path.Add(new Vector3(13, 14, 15));
            Assert.AreEqual(2, hero.Path.Count);
            Assert.AreEqual(2, readOnlyPath.Count);

            hero.GridCell = null;
            Assert.IsNull(hero.GridCell);
            hero.GridCell = new Vector3Int(20, 21, 22);
            Assert.AreEqual(20, hero.GridCell!.x);
            Assert.AreSame(hero.GridCell, hero.GridCell);
        }

        [Test]
        public void StoredViews_CollectionReplacementUsesCurrentBackingNode()
        {
            var app = LoadGeneratedClient(out _);
            var hero = new Hero(Path: new[] { new NeoVector3(1, 2, 3) });
            app.Client.save.GetOrCreateCollection<NeoMemberListWritable>("Heroes");
            app.Save.Heroes!.Add(hero);
            var previous = hero.Path;
            var parent = JsonConvert.DeserializeObject<ObjectMemberValue>(
                JsonConvert.SerializeObject(hero.WritableBackingNode.value))!;
            app.Client.SetSaveValue(new ArrayMemberValue
            {
                id = "replacement-path",
                createdAt = "now",
                updatedAt = "now",
                value = System.Array.Empty<string>(),
            });
            parent.value!["Path"] = "replacement-path";
            app.Client.SetSaveValue(parent);
            var current = hero.Path;
            Assert.AreNotSame(previous, current);
            Assert.AreSame(current, hero.Path);
            Assert.AreEqual(0, current.Count);
            current.Add(new Vector3(7, 8, 9));
            Assert.AreEqual(1, hero.Path.Count);
            Assert.AreEqual(7, hero.Path[0].x);
        }

        [Test]
        public void StoredViews_PromotionRebindsViewsToSaveOwnership()
        {
            var app = LoadGeneratedClient(out _);
            var hero = new Hero(Position: new NeoVector3(1, 2, 3),
                Path: new[] { new NeoVector3(4, 5, 6) });
            var sessionPosition = hero.Position;
            var sessionPath = hero.Path;
            app.Client.save.GetOrCreateCollection<NeoMemberListWritable>("Heroes");
            app.Save.Heroes!.Add(hero);
            Assert.AreNotSame(sessionPosition, hero.Position);
            Assert.AreNotSame(sessionPath, hero.Path);
            Assert.AreSame(hero.Path, hero.Path);
            hero.Position = new Vector3(30, 31, 32);
            hero.Path.Add(new Vector3(40, 41, 42));
            Assert.AreEqual(30, hero.Position.x);
            Assert.AreEqual(2, hero.Path.Count);
            Assert.IsTrue(app.SerializeSaveData().Contains("42"));
        }

        [Test]
        public void GeneratedVectorProperties_ReadAndMutateComponents()
        {
            var app = LoadGeneratedClient(out _);

            var assetHero = (Hero)app.ResolveValue("v-dict")!;
            Vector3 authoredPosition = assetHero.Position;
            Vector3 pathEntry = assetHero.Path[0];

            Assert.AreEqual(new Vector3(1, 2, 3), authoredPosition);
            Assert.AreEqual(1f, assetHero.Position.x);
            Assert.AreEqual(4, assetHero.GridCell!.x);
            Assert.AreEqual(new Vector3(1, 2, 3), pathEntry);

            var hero = new Hero(
                Position: new NeoVector3(7, 8, 9),
                GridCell: new NeoVector3Int(1, 2, 3),
                Path: new[] { new NeoVector3(3, 4, 5) });

            // Assignment convention (specs/color-member.md §6): wrappers
            // expose no component setters; a per-component update is a
            // whole-value reassignment through the generated setter.
            hero.Position = new Vector3(10, hero.Position.y, hero.Position.z);
            Assert.AreEqual(10f, hero.Position.x);

            hero.Position = new Vector3(11, 12, 13);
            Vector3 replaced = hero.Position;
            Assert.AreEqual(new Vector3(11, 12, 13), replaced);

            hero.GridCell = new Vector3Int(hero.GridCell!.x, hero.GridCell.y, 99);
            Assert.AreEqual(99, hero.GridCell!.z);

            hero.GridCell = null;
            Assert.IsNull(hero.GridCell);

            hero.Path.Add(new Vector3(21, 22, 23));
            Vector3 appended = hero.Path[1];
            Assert.AreEqual(new Vector3(21, 22, 23), appended);
        }

        /// <summary>
        /// Decision D5, collection-element half: the write-through guard must
        /// hold on EVERY access path to a bound structured leaf, not just the
        /// direct property.
        ///
        /// <para>A generated collection getter on the writable family reads
        /// through <c>writableNode</c>, which is materialized without
        /// consulting <see cref="NeoGeneratedClassValue.IsReadOnly"/>, so its
        /// element nodes are the <c>*Writable</c> kind even on a read-only
        /// instance. That defeats the guard's node-kind signal, leaving the
        /// owner signal as the only thing standing between a read-only value
        /// and a silent write. If the element factory mints the wrapper with
        /// the single-argument bound ctor, <c>hero.Path[0].x = 1f</c> writes
        /// while <c>hero.Position.y = 1f</c> throws — the guard reads as
        /// covered and is not.</para>
        /// </summary>
        [Test]
        public void GeneratedCollectionElementLeaf_ReadOnlyOwnerRefusesFieldWrite()
        {
            var app = LoadGeneratedClient(out _);
            var assetHero = (Hero)app.ResolveValue("v-dict")!;
            Assert.IsTrue(assetHero.IsReadOnly);

            Vector3 before = assetHero.Path[0];

            // The direct property has always been guarded...
            var propertyError = Assert.Throws<System.InvalidOperationException>(
                () => assetHero.Position.y = 42f);
            StringAssert.Contains("read-only", propertyError!.Message);

            // ...and the collection element must be guarded identically.
            var elementError = Assert.Throws<System.InvalidOperationException>(
                () => assetHero.Path[0].x = 42f);
            StringAssert.Contains("read-only", elementError!.Message);
            StringAssert.Contains("x", elementError.Message);

            // Nothing was written.
            Assert.AreEqual(before, (Vector3)assetHero.Path[0]);
        }

        /// <summary>
        /// The other half of the same guard: a writable instance's collection
        /// element still writes through, so D5 closes the escape hatch without
        /// disabling P42 §4.1 write-through where it is legitimate.
        /// </summary>
        [Test]
        public void GeneratedCollectionElementLeaf_WritableOwnerWritesFieldThrough()
        {
            var app = LoadGeneratedClient(out _);
            var hero = new Hero(Path: new[] { new NeoVector3(3, 4, 5) });
            Assert.IsFalse(hero.IsReadOnly);

            hero.Path[0].y = 41f;

            Assert.AreEqual(new Vector3(3, 41, 5), (Vector3)hero.Path[0]);

            // A second element is independent — the write rewrote one leaf.
            hero.Path.Add(new Vector3(7, 8, 9));
            hero.Path[1].z = 90f;
            Assert.AreEqual(new Vector3(3, 41, 5), (Vector3)hero.Path[0]);
            Assert.AreEqual(new Vector3(7, 8, 90), (Vector3)hero.Path[1]);
        }

        [Test]
        public void GeneratedVectorFunction_UsesUnityNativeSignature()
        {
            var app = LoadGeneratedClient(out _);
            var hero = (Hero)app.ResolveValue("v-dict")!;
            hero.FunctionHandler = new VectorFunctionHandler();

            var moved = hero.MoveTo(new Vector3(1, 2, 3), new Vector2Int(4, 5));

            Assert.AreEqual(new Vector3(5, 7, 3), moved);
        }

        [Test]
        public void GeneratedNativeFunction_ReadsScriptCollectionArguments()
        {
            var app = LoadGeneratedClient(out _);
            var hero = (Hero)app.ResolveValue("v-dict")!;
            hero.FunctionHandler = new VectorFunctionHandler();

            // NeoScript hands natives its own collections, holding doubles.
            object? total = app.Client.InvokeNativeFunction(
                "member-total",
                hero,
                new object?[]
                {
                    new List<object?> { 1.5d, 2.25d },
                    new Dictionary<string, object?> { ["all"] = 2d },
                });

            Assert.AreEqual(7.5d, total);
        }

        [Test]
        public void GeneratedUserInterface_DeferredFunctionReturnsCompletedTaskResult()
        {
            var app = LoadGeneratedClient(out _);
            var hero = (Hero)app.ResolveValue("v-dict")!;
            var wrapper = new GenericFunctionHeroContract(hero);
            var handler = new DeferredTransformHandler();
            wrapper.FunctionHandler = handler;
            IHeroDeferredTransform contract = wrapper;

            System.Threading.Tasks.Task<IReadOnlyHero> task =
                contract.TransformLater(hero);

            Assert.IsTrue(task.IsCompleted);
            Assert.AreSame(hero, task.GetAwaiter().GetResult());
        }

        [Test]
        public void GeneratedConstructor_RecursivelyCreatesNestedClassDefaults()
        {
            var app = LoadGeneratedClient(out _);
            RequireMember<StringMember>(app.Client, "member-name").DeclaredRequirement = NeoMemberRequirementKind.Required;
            RequireMember<IntMember>(app.Client, "member-health").DeclaredRequirement = NeoMemberRequirementKind.Required;
            var heroMember = RequireMember<ClassMember>(app.Client, "member-hero");
            heroMember.DeclaredRequirement = NeoMemberRequirementKind.Required;
            heroMember.defaultValue!.value = new Dictionary<string, string>();
            var classes = (Dictionary<string, NeoSchemaClass>)app.Client.classes;
            classes["class-default-holder"] = new NeoSchemaClass
            {
                id = "class-default-holder",
                name = "DefaultHolder",
                schema = new Dictionary<string, string> { ["Hero"] = "member-hero" },
                createdAt = "1970-01-01T00:00:00.000Z",
                updatedAt = "1970-01-01T00:00:00.000Z",
            };

            var holder = NeoGeneratedTypesSupport.CreateWritableClassValue(
                app.Client,
                "class-default-holder",
                new Dictionary<string, string>(),
                System.Array.Empty<MemberValue>());
            var hero = holder.Get<NeoMemberClassWritable>("Hero");

            Assert.AreEqual(
                "Hero",
                hero.Get<NeoMemberString>("Name").value?.value);
            Assert.AreEqual(
                100,
                NeoGeneratedTypesSupport.ReadInt(
                    hero.Get<NeoMemberInt>("Health")));
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedConstructor_ClonesSparseConstructedDefaultsWithTheirRecipe()
        {
            var stack = NeoTestSaveStack.Create(LoadFixture("synth-example.json"));
            ProjectData data = stack.Synchronizer.Schema;
            const string now = "1970-01-01T00:00:00.000Z";
            const string countedClassId = "class-sparse-default-counted";
            const string nestedClassId = "class-sparse-default-nested";
            const string containerClassId = "class-sparse-default-container";
            const string holderClassId = "class-sparse-default-holder";
            const string sourceValueId = "value-sparse-default-counted";
            const string nestedSourceValueId = "value-sparse-default-nested";
            const string constructorId = "constructor-sparse-default-counted";

            var countMember = new IntMember
            {
                id = "member-sparse-default-count",
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 5 },
                createdAt = now,
                updatedAt = now,
            };
            var nestedEntryMember = new StringMember
            {
                id = "member-sparse-default-nested-entry",
                name = "Nested entry",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = now,
                updatedAt = now,
            };
            var nestedMember = new ListMember
            {
                id = "member-sparse-default-nested",
                name = "Nested",
                kind = MemberKind.List,
                entryMemberId = nestedEntryMember.id,
                ListKind = NeoListKind.Unordered,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ArrayMemberValueBase
                {
                    init = new InitializerBody { code = "Nested" },
                },
                createdAt = now,
                updatedAt = now,
            };
            var countedMember = new ClassMember
            {
                id = "member-sparse-default-counted",
                name = "Counted",
                kind = MemberKind.Class,
                DeclaredClassId = countedClassId,
                valueId = sourceValueId,
                Requirement = NeoMemberRequirementKind.Required,
                createdAt = now,
                updatedAt = now,
            };
            var containerMember = new ClassMember
            {
                id = "member-sparse-default-container",
                name = "Container",
                kind = MemberKind.Class,
                DeclaredClassId = containerClassId,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase
                {
                    classId = containerClassId,
                    value = new Dictionary<string, string>
                    {
                        ["Counted"] = sourceValueId,
                    },
                },
                createdAt = now,
                updatedAt = now,
            };
            data.members[countMember.id] = countMember;
            data.members[nestedEntryMember.id] = nestedEntryMember;
            data.members[nestedMember.id] = nestedMember;
            data.members[countedMember.id] = countedMember;
            data.members[containerMember.id] = containerMember;
            data.classes[nestedClassId] = new NeoSchemaClass
            {
                id = nestedClassId,
                name = "SparseDefaultNested",
                allowedStorage = NeoMemberStorage.Session,
                schema = new Dictionary<string, string>(),
                createdAt = now,
                updatedAt = now,
            };
            data.classes[countedClassId] = new NeoSchemaClass
            {
                id = countedClassId,
                name = "SparseDefaultCounted",
                allowedStorage = NeoMemberStorage.Session,
                schema = new Dictionary<string, string>
                {
                    ["Count"] = countMember.id,
                    ["Nested"] = nestedMember.id,
                },
                constructorIds = new[] { constructorId },
                createdAt = now,
                updatedAt = now,
            };
            data.classes[containerClassId] = new NeoSchemaClass
            {
                id = containerClassId,
                name = "SparseDefaultContainer",
                allowedStorage = NeoMemberStorage.Session,
                schema = new Dictionary<string, string>
                {
                    ["Counted"] = countedMember.id,
                },
                createdAt = now,
                updatedAt = now,
            };
            data.classes[holderClassId] = new NeoSchemaClass
            {
                id = holderClassId,
                name = "SparseDefaultHolder",
                allowedStorage = NeoMemberStorage.Session,
                schema = new Dictionary<string, string>
                {
                    ["Container"] = containerMember.id,
                },
                createdAt = now,
                updatedAt = now,
            };
            var labelArgument = new FunctionArgumentTypeInfo
            {
                name = "Label",
                type = MemberKind.String,
                required = true,
            };
            var nestedArgument = new FunctionArgumentTypeInfo
            {
                name = "Nested",
                type = MemberKind.List,
                entryTypeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                required = true,
            };
            var constructor = new ConstructorRecord
            {
                id = constructorId,
                projectId = data.project.id,
                classId = countedClassId,
                argumentTypes = new[] { labelArgument, nestedArgument },
                code = "",
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        new Variable
                        {
                            id = "__this__",
                            typeInfo = new ClassTypeInfo
                            {
                                type = MemberKind.Class,
                                required = true,
                                classId = countedClassId,
                            },
                        },
                        new Variable
                        {
                            id = "__root__",
                            typeInfo = new ClassTypeInfo
                            {
                                type = MemberKind.Class,
                                required = true,
                                classId = ((ClassMember)data.members[
                                    data.project.rootSessionMemberId]).DeclaredClassId,
                            },
                        },
                        new Variable { id = "__arg_0__", typeInfo = labelArgument },
                        new Variable
                        {
                            id = "__arg_1__",
                            typeInfo = new CollectionTypeInfo
                            {
                                type = MemberKind.List,
                                required = true,
                                entryTypeInfo = new PrimitiveTypeInfo
                                {
                                    type = MemberKind.String,
                                    required = true,
                                },
                            },
                        },
                    },
                    instructions = System.Array.Empty<Instruction>(),
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                },
            };
            data.constructors ??= new Dictionary<string, ConstructorRecord>();
            data.constructors[constructor.id] = constructor;
            ((ArrayMemberValueBase)nestedMember.defaultValue!).init!.compiled =
                new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = constructor.action.parameters,
                    typeInfo = new CollectionTypeInfo
                    {
                        type = MemberKind.List,
                        required = true,
                        entryTypeInfo = new PrimitiveTypeInfo
                        {
                            type = MemberKind.String,
                            required = true,
                        },
                    },
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = new VariablePointer
                            {
                                type = PointerKind.Variable,
                                variableId = "__arg_1__",
                            },
                        },
                    },
                };
            var sparseSource = new ObjectMemberValue
            {
                id = sourceValueId,
                classId = countedClassId,
                value = new Dictionary<string, string>(),
                constructorArgs = new Dictionary<string, Newtonsoft.Json.Linq.JToken?>
                {
                    [NeoClient.ConstructorParameterId(constructor, 0)] = "source label",
                    [NeoClient.ConstructorParameterId(constructor, 1)] = nestedSourceValueId,
                },
                instanceConstructorId = constructorId,
                createdAt = now,
                updatedAt = now,
            };
            data.values[nestedSourceValueId] = new ArrayMemberValue
            {
                id = nestedSourceValueId,
                value = System.Array.Empty<string>(),
                createdAt = now,
                updatedAt = now,
            };
            data.values["value-sparse-default-nested-entry"] =
                new StringMemberValue
                {
                    id = "value-sparse-default-nested-entry",
                    containerId = nestedSourceValueId,
                    value = "entry",
                    createdAt = now,
                    updatedAt = now,
                };
            data.values[sparseSource.id] = sparseSource;

            using TestProjectNeo app = await TestProjectNeo.Load(stack.Synchronizer);
            NeoMemberClassWritable holder =
                NeoGeneratedTypesSupport.CreateWritableClassValue(
                    app.Client,
                    holderClassId,
                    new Dictionary<string, string>(),
                    System.Array.Empty<MemberValue>());
            NeoMemberClassWritable counted = holder
                .Get<NeoMemberClassWritable>("Container")
                .Get<NeoMemberClassWritable>("Counted");

            Assert.AreEqual(
                5,
                NeoGeneratedTypesSupport.ReadInt(
                    counted.Get<NeoMemberInt>("Count")),
                "the clone must read the constructor-replayed effective child, not the sparse stored body");
            ObjectMemberValue cloned = (ObjectMemberValue)app.Client
                .ResolveValueRow(counted.value!.id)!;
            Assert.IsTrue(cloned.hasInstanceConstructorId);
            Assert.AreEqual(constructorId, cloned.instanceConstructorId);
            Assert.AreEqual(
                "source label",
                cloned.constructorArgs!["__arg_0__"]!.ToObject<string>());
            NeoMemberList clonedNested = counted.Get<NeoMemberList>("Nested");
            string clonedNestedId = clonedNested.value!.id;
            Assert.AreEqual(
                nestedSourceValueId,
                cloned.constructorArgs!["__arg_1__"]!.ToObject<string>(),
                "a list argument stays the source's row; only the field's list is copied");
            Assert.AreNotEqual(nestedSourceValueId, clonedNestedId);
            Assert.AreNotEqual(sourceValueId, cloned.id);
            Assert.IsEmpty(((ArrayMemberValue)clonedNested.value).value!);
            string clonedEntryId = app.Client
                .GetUnorderedListEntryIds(clonedNestedId)
                .Single();
            Assert.AreNotEqual("value-sparse-default-nested-entry", clonedEntryId);
            Assert.AreEqual(
                clonedNestedId,
                app.Client.ResolveValueRow(clonedEntryId)!.containerId);
        }

        [Test]
        public void GeneratedNSGetterProperty_ComputesThroughRuntimeNode()
        {
            var app = LoadGeneratedClient(out _);

            NeoGeneratedTypesSupport.SetValue(
                app.Client.save,
                "Manifest",
                NeoGeneratedTypesSupport.Value<object?>(null));

            var result = app.Save.Manifest;
            var direct = app.Client.save.Get<NeoMemberNSProperty>("Manifest").Compute();

            Assert.IsTrue(direct.ok, direct.error);
            Assert.AreEqual(direct.value?.ToString(), result);
        }

        [Test]
        public void GeneratedDialogueValueResolver_ReturnsRichGeneratedWrappers()
        {
            var app = LoadGeneratedClient(out _);

            var assetResolved = app.ResolveValue("v-dict");

            Assert.IsInstanceOf<Hero>(assetResolved);
            var assetHero = (Hero)assetResolved!;
            Assert.IsTrue(assetHero.IsReadOnly);
            Assert.IsFalse(assetHero.TryWritable(out Hero assetWritable));
            Assert.IsNull(assetWritable);
            Assert.AreEqual("v-dict", assetHero.valueId);

            var savedHero = new Hero(Name: "Saved Hero", Health: 9);
            var savedResolved = app.ResolveValue(savedHero.valueId!);

            Assert.IsInstanceOf<Hero>(savedResolved);
            var writableHero = (Hero)savedResolved!;
            Assert.IsFalse(writableHero.IsReadOnly);
            Assert.IsTrue(writableHero.TryWritable(out Hero resolvedWritable));
            Assert.AreSame(writableHero, resolvedWritable);
            Assert.AreEqual("Saved Hero", writableHero.Name);
        }

        [Test]
        public void GeneratedClassValues_ExposeReadOnlyStateAndGuardWrites()
        {
            var app = LoadGeneratedClient(out _);

            Assert.IsTrue(app.Assets.IsReadOnly);
            Assert.IsInstanceOf<Root>(app.Assets);
            var assetRoot = (Root)app.Assets;
            Assert.IsTrue(assetRoot.IsReadOnly);
            Assert.IsFalse(assetRoot.TryWritable(out Root assetWritable));
            Assert.IsNull(assetWritable);
            Assert.IsFalse(app.Assets.TryWritable(out Root assetWritableFromInterface));
            Assert.IsNull(assetWritableFromInterface);

            var scoreBefore = assetRoot.Score;
            var setterError = Assert.Throws<System.InvalidOperationException>(() =>
                assetRoot.Score = scoreBefore + 1);
            StringAssert.Contains("Root.Score", setterError!.Message);

            Assert.IsNull(assetRoot.Heroes);
            var collectionError = Assert.Throws<System.InvalidOperationException>(() =>
                assetRoot.Heroes = null);
            StringAssert.Contains("Root.Heroes", collectionError!.Message);
            Assert.Throws<System.InvalidOperationException>(() => assetRoot.Lucky.Clear());

            Assert.IsFalse(app.Save.IsReadOnly);
            Assert.IsTrue(app.Save.TryWritable(out Root writableRoot));
            Assert.AreSame(app.Save, writableRoot);

            app.Save.Score = scoreBefore + 1;
            Assert.AreEqual(scoreBefore + 1, app.Save.Score);
            Assert.IsNull(app.Save.Heroes);
            app.Client.save.GetOrCreateCollection<NeoMemberListWritable>("Heroes");
            Assert.DoesNotThrow(() => app.Save.Heroes!.Clear());
            Assert.AreEqual(0, app.Save.Heroes!.Count);
            app.Save.Heroes = null;
            Assert.IsNull(app.Save.Heroes);
        }

        [Test]
        public void GeneratedInheritedStorage_SaveBackedConcreteDescendantMutatesInheritedListFromAssetPath()
        {
            var app = LoadGeneratedClient(out _);
            var assetRoot = (Root)app.Assets;

            Assert.IsInstanceOf<SampleBlockedPath>(assetRoot.SampleLayerGroup);
            var blocked = (SampleBlockedPath)assetRoot.SampleLayerGroup;

            Assert.IsFalse(blocked.IsReadOnly);
            Assert.AreEqual(1, blocked.Tiles.Count);

            blocked.Tiles.Clear();

            Assert.AreEqual(0, blocked.Tiles.Count);
            StringAssert.Contains(
                "v-sample-tiles",
                app.SerializeSaveData(),
                "clearing the asset-authored inherited list should shadow the list row into the save store");
        }

        [Test]
        public void ConstructedValueSubscriptionsSurviveAdoptionAndCanBeRemoved()
        {
            using var app = LoadGeneratedClient(out _);
            var blocked = (SampleBlockedPath)((Root)app.Assets).SampleLayerGroup!;
            var tile = new SampleTileInstance(Value: 1);
            int fieldChanges = 0, allChanges = 0, anyChanges = 0;
            var field = tile.OnChanged(SampleTileInstance.Fields.Value, (_, _) => fieldChanges++);
            var all = tile.OnChanged(_ => allChanges++);
            var any = tile.WatchAnyChange((_, _, _) => anyChanges++);
            blocked.Tiles.Add(tile);
            fieldChanges = allChanges = anyChanges = 0;
            tile.Value = 2;
            Assert.That(fieldChanges, Is.EqualTo(1));
            Assert.That(allChanges, Is.EqualTo(1));
            Assert.That(anyChanges, Is.EqualTo(1));
            field.Dispose();
            all.Dispose();
            any.Dispose();
            tile.Value = 3;
            Assert.That(fieldChanges + allChanges + anyChanges, Is.EqualTo(3));
        }

        [Test]
        public void GeneratedInheritedStorage_AttachingConstructedListEntriesRetargetsHeldReferencesToSave()
        {
            var app = LoadGeneratedClient(out _);
            var assetRoot = (Root)app.Assets;
            var blocked = (SampleBlockedPath)assetRoot.SampleLayerGroup!;

            var tile = new SampleTileInstance(Value: 121212);
            blocked.Tiles.Add(tile);
            tile.Value = 343434;

            Assert.AreSame(tile, blocked.Tiles[blocked.Tiles.Count - 1]);
            Assert.AreEqual(343434, tile.Value);
            Assert.AreEqual(343434, blocked.Tiles[blocked.Tiles.Count - 1].Value);

            var saveData = app.SerializeSaveData();
            StringAssert.Contains(
                "343434",
                saveData,
                "the constructed list entry should write through the save-owned list path after attachment");
            StringAssert.DoesNotContain(
                "121212",
                saveData,
                "the initial session-only list entry value should not remain as a stale save row after the held reference is mutated");
        }

        [Test]
        public void GeneratedNSFunction_ConstructSampleMutatesReceiverAndReturnsAttachableSessionValue()
        {
            var app = LoadGeneratedClient(out _);
            var assetRoot = (Root)app.Assets;
            var blocked = (SampleBlockedPath)assetRoot.SampleLayerGroup!;
            SampleTileInstance receiver = blocked.Tiles[0];

            Assert.AreEqual(7, receiver.Value);

            IReadOnlySampleTileInstance returned = receiver.ConstructSample();

            Assert.AreEqual(
                1,
                receiver.Value,
                "the NSFunction body should allow its runtime write to the Save-backed receiver");
            Assert.IsTrue(returned.TryWritable(out SampleTileInstance constructed));
            Assert.IsNotNull(constructed.valueId);
            Assert.IsTrue(app.Client.TryGetValueOwnership(
                constructed.valueId!,
                out NeoValueOwnership initialOwnership));
            Assert.AreEqual(
                NeoValueOwnership.Session,
                initialOwnership,
                "an escaped NeoScript constructor result should remain in Session until attached");

            const int constructedValue = 646464;
            constructed.Value = constructedValue;
            Assert.AreEqual(constructedValue, constructed.Value);
            StringAssert.DoesNotContain(
                constructedValue.ToString(),
                app.SerializeSaveData(),
                "an unattached constructor result must not leak into Save");

            blocked.Tiles.Add(constructed);

            Assert.IsTrue(app.Client.TryGetValueOwnership(
                constructed.valueId!,
                out NeoValueOwnership attachedOwnership));
            Assert.AreEqual(NeoValueOwnership.Save, attachedOwnership);
            Assert.AreSame(constructed, blocked.Tiles[blocked.Tiles.Count - 1]);
            StringAssert.Contains(
                constructedValue.ToString(),
                app.SerializeSaveData(),
                "attaching the returned constructor value should promote its graph into Save");
        }

        [Test]
        public void GeneratedInheritedStorage_PropagatesThroughExplicitSaveSessionAndStaticChildren()
        {
            var app = LoadGeneratedClient(out _);
            var assetRoot = (Root)app.Assets;
            var storageA = assetRoot.StorageInherit;

            Assert.IsTrue(storageA.IsReadOnly);
            var assetError = Assert.Throws<System.InvalidOperationException>(() =>
                storageA.Value = 111111);
            StringAssert.Contains("StorageA.Value", assetError!.Message);

            var storageC = storageA.SaveChild.InheritChild;
            Assert.IsFalse(storageC.IsReadOnly);
            storageC.Value = 333333;
            Assert.AreEqual(333333, storageC.Value);
            StringAssert.Contains(
                "333333",
                app.SerializeSaveData(),
                "the inherit child under the explicit Save segment should write to the save overlay");

            var storageE = storageC.SessionChild.InheritChild;
            Assert.IsFalse(storageE.IsReadOnly);
            storageE.Value = 555555;
            Assert.AreEqual(555555, storageE.Value);
            StringAssert.DoesNotContain(
                "555555",
                app.SerializeSaveData(),
                "the inherit child under the explicit Session segment should stay out of serialized save data");

            Assert.IsInstanceOf<StorageF>(storageE.StaticChild);
            var storageF = (StorageF)storageE.StaticChild;
            Assert.IsInstanceOf<StorageG>(storageF.InheritChild);
            var storageG = (StorageG)storageF.InheritChild;

            Assert.IsTrue(storageG.IsReadOnly);
            Assert.IsFalse(storageG.TryWritable(out StorageG writableG));
            Assert.IsNull(writableG);
            var valueProperty = typeof(StorageG).GetProperty(nameof(StorageG.Value));
            Assert.IsNotNull(valueProperty);
            Assert.IsNull(
                valueProperty!.SetMethod,
                "the inherit child under the explicit Static segment should expose no public setter");
            Assert.Throws<System.ArgumentException>(() =>
                valueProperty.SetValue(storageG, 777777));
        }

        [Test]
        public void ConstructedSaveFieldsRemainUsableBeforeAdoption()
        {
            var app = LoadGeneratedClient(out _);
            var value = new StorageA(SaveChild: new StorageB(InheritChild: new StorageC(Value: 42)));
            Assert.AreEqual(42, value.SaveChild!.InheritChild!.Value);
            value.SaveChild.InheritChild.Value = 43;
            Assert.AreEqual(43, value.SaveChild.InheritChild.Value);
            var absent = new StorageA();
            absent.SaveChild = new StorageB(InheritChild: new StorageC(Value: 55));
            Assert.AreEqual(55, absent.SaveChild!.InheritChild!.Value);
            ((Root)app.Save).StorageInherit = value;
            Assert.AreEqual(43, value.SaveChild!.InheritChild!.Value);
            value.SaveChild.InheritChild.Value = 44;
            StringAssert.Contains("44", app.SerializeSaveData());
        }

        [Test]
        public void GeneratedInheritedStorage_AttachingConstructedValuesRetargetsHeldReferencesToSave()
        {
            var app = LoadGeneratedClient(out _);
            var saveRoot = (Root)app.Save;

            var storageA = new StorageA();
            saveRoot.StorageInherit = storageA;
            storageA.Value = 818181;

            var storageB = new StorageB();
            storageA.SaveChild = storageB;

            var storageC = new StorageC(Value: 101010);
            storageB.InheritChild = storageC;
            storageC.Value = 202020;

            Assert.AreSame(storageA, saveRoot.StorageInherit);
            Assert.AreSame(storageB, storageA.SaveChild);
            Assert.AreSame(storageC, storageB.InheritChild);
            var attachedA = saveRoot.StorageInherit!;
            Assert.AreEqual(818181, attachedA.Value);
            Assert.AreEqual(202020, attachedA.SaveChild!.InheritChild!.Value);

            var saveData = app.SerializeSaveData();
            StringAssert.Contains(
                "818181",
                saveData,
                "the constructed parent should write through the save-owned reference it was attached to");
            StringAssert.Contains(
                "202020",
                saveData,
                "the constructed inherit child should move from session to the save path after attachment");
            StringAssert.DoesNotContain(
                "101010",
                saveData,
                "the initial session-only value should not remain as a stale save row after the held reference is mutated");
        }

        [Test]
        public void GeneratedDialogueMemoryStore_FirstWritePersistsThroughFind()
        {
            var app = LoadGeneratedClient(out _);

            var created = app.Save.NeoMemory.GetOrCreateDialogueMemory("direct-dialogue");
            created.VisitCount += 1;

            var found = app.Save.NeoMemory.FindDialogueMemory("direct-dialogue");
            Assert.IsNotNull(found);
            Assert.AreEqual(1, found!.VisitCount);
            StringAssert.Contains("direct-dialogue", app.SerializeSaveData());
        }

        [Test]
        public void GeneratedDialogueGroup_TryTriggerTakesOptionalOnFinish()
        {
            var methods = typeof(StandardDialogues).GetMethods(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(method => method.Name == "TryTrigger")
                .ToArray();

            Assert.AreEqual(1, methods.Length);
            var parameters = methods[0].GetParameters();
            Assert.AreEqual(typeof(bool), methods[0].ReturnType);
            Assert.AreEqual(1, parameters.Length);
            Assert.AreEqual(typeof(System.Action), parameters[0].ParameterType);
            Assert.AreEqual("onFinish", parameters[0].Name);
            Assert.IsTrue(parameters[0].IsOptional);
            Assert.IsNull(parameters[0].DefaultValue);
        }

        [Test]
        public void GeneratedDialogue_RepeatedVisitsKeepHistoryAndRefreshDisposedLinks()
        {
            using var app = LoadGeneratedClient(out _);
            var shown = new List<NeoDialogueTextNode>();
            app.Dialogues.OnTrigger += dialogue => dialogue.OnShow += node =>
            {
                shown.Add(node);
                Assert.AreSame(node.Primary, node.LinkedValues["v-dict"]);
                Assert.AreSame(dialogue.Primary, node.Primary);
                node.Options[0].Select();
            };
            const string id = "dialogue-linked-hero";
            Assert.IsTrue(app.Dialogues.TryTrigger(id));
            var first = (Hero)shown[0].Primary!;
            Assert.IsTrue(app.Dialogues.TryTrigger(id));
            Assert.AreSame(first, shown[1].Primary);
            first.Dispose();
            Assert.IsTrue(app.Dialogues.TryTrigger(id));
            Assert.AreNotSame(first, shown[2].Primary);
            Assert.AreSame(first, shown[0].LinkedValues["v-dict"]);
            Assert.Throws<System.ObjectDisposedException>(() => shown[0].Options[0].Select());
            var memory = app.Save.NeoMemory.FindDialogueMemory(id)!;
            var text = (NeoTextNodeMemory)memory.FindTextNodeMemory("dialogue-linked-hero-text")!;
            Assert.AreEqual(3, memory.VisitCount);
            Assert.AreEqual(3, text.VisitCount);
            Assert.AreEqual(1, text.ChoiceHistory.Count);
            Assert.Zero(app.Client.ActiveDialogueCount);
        }

        [Test]
        public void GeneratedDialogueGroup_UsesGeneratedValueResolverAndMemoryStore()
        {
            var now = new System.DateTime(
                2026,
                5,
                7,
                12,
                0,
                0,
                System.DateTimeKind.Utc);
            var app = LoadGeneratedClient(
                out _,
                new NeoDialogueRuntimeOptions
                {
                    UtcNow = () => now,
                    RandomDouble = () => 0,
                });

            NeoDialogue? dialogue = null;
            NeoDialogueTextNode? shown = null;
            app.Dialogues.OnTrigger += presented =>
            {
                dialogue = presented;
                presented.OnShow += node => shown = node;
            };

            Assert.IsTrue(app.Dialogues.Standard.TryTrigger());

            Assert.AreEqual("dialogue-linked-hero", dialogue!.Id);
            Assert.IsInstanceOf<Hero>(dialogue.Primary);
            Assert.IsTrue(dialogue.LinkedValues.TryGetValue("v-dict", out object? linked));
            Assert.IsInstanceOf<Hero>(linked);
            Assert.IsNotNull(shown);
            Assert.IsInstanceOf<Hero>(shown!.Primary);
            Assert.IsTrue(shown.LinkedValues.TryGetValue("v-dict", out object? textLinked));
            Assert.IsInstanceOf<Hero>(textLinked);
            Assert.AreEqual(1, shown.Options.Count);

            shown.Options[0].Select();

            var memory = (NeoDialogueMemory)app.Save.NeoMemory
                .FindDialogueMemory("dialogue-linked-hero")!;
            Assert.AreEqual(1, memory.VisitCount);
            Assert.AreEqual(now.ToString("o"), memory.LastVisitedAt);

            var textMemory = (NeoTextNodeMemory)memory
                .FindTextNodeMemory("dialogue-linked-hero-text")!;
            Assert.AreEqual(1, textMemory.VisitCount);
            Assert.AreEqual(now.ToString("o"), textMemory.LastVisitedAt);
            Assert.AreEqual(
                "dialogue-linked-hero-option",
                textMemory.MostRecentChoiceId);
            Assert.IsTrue(textMemory.HasChoice("dialogue-linked-hero-option"));
            Assert.AreEqual(1, textMemory.ChoiceHistory.Count);
            Assert.AreEqual(
                "dialogue-linked-hero-option",
                textMemory.ChoiceHistory[0].ChoiceId);
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedSession_MutationsDoNotSerializeOrResetOnCommit()
        {
            var app = LoadGeneratedClient(out _);
            const int transientScore = 424242;

            app.Session.Score = transientScore;
            Assert.AreEqual(transientScore, app.Session.Score);

            string serializedBeforeCommit = app.SerializeSaveData();
            Assert.IsFalse(serializedBeforeCommit.Contains(transientScore.ToString()));

            await app.CommitAsync();

            Assert.AreEqual(transientScore, app.Session.Score);
            Assert.IsFalse(app.SerializeSaveData().Contains(transientScore.ToString()));
        }

        [Test]
        public async System.Threading.Tasks.Task GeneratedSession_ReloadStartsFromAuthoredDefaults()
        {
            var stack = NeoTestSaveStack.Create(LoadFixture("synth-example.json"));

            var first = await TestProjectNeo.Load(stack.Synchronizer);
            first.Session.Score = 777777;
            first.Save.Score = 12;
            await first.CommitAsync();

            var second = await TestProjectNeo.Load(stack.Reopen());

            Assert.AreEqual(12, second.Save.Score);
            Assert.AreEqual(10, second.Session.Score);
            Assert.IsFalse(stack.PersistedContent()!.Contains("777777"));
        }

        [Test]
        public void GeneratedConstructor_CreatesTransientSessionValueThenPromotesToSave()
        {
            var app = LoadGeneratedClient(out _);

            var transient = new Hero(Name: "Transient Hero", Health: 1);
            Assert.IsNotNull(transient.valueId);
            Assert.IsTrue(app.Client.TryGetValueOwnership(
                transient.valueId!,
                out NeoValueOwnership initialOwnership));
            Assert.AreEqual(NeoValueOwnership.Session, initialOwnership);
            Assert.IsFalse(app.SerializeSaveData().Contains("Transient Hero"));
            Assert.AreEqual(0, app.RunGarbageCollector());
            Assert.IsTrue(app.Client.TryGetValue<ObjectMemberValue>(
                transient.valueId!,
                out _));

            app.Client.save.GetOrCreateCollection<NeoMemberListWritable>("Heroes");
            app.Save.Heroes!.Add(transient);

            Assert.IsTrue(app.Client.TryGetValueOwnership(
                transient.valueId!,
                out NeoValueOwnership promotedOwnership));
            Assert.AreEqual(NeoValueOwnership.Save, promotedOwnership);
            Assert.IsTrue(app.SerializeSaveData().Contains("Transient Hero"));
        }

        [Test]
        public void ClassAssignment_SameSessionStoreRequiresParentlessValueAndAllowsSelfRebind()
        {
            var app = LoadGeneratedClient(out _);
            var hero = new Hero(Name: "Session-owned", Health: 4);
            string sourceId = hero.valueId!;

            app.Client.session.GetOrCreateCollection<NeoMemberListWritable>("Heroes");
            app.Session.Heroes!.Add(hero);
            Assert.AreEqual(sourceId, app.Session.Heroes![app.Session.Heroes!.Count - 1]!.valueId);

            int index = app.Session.Heroes!.Count - 1;
            Assert.DoesNotThrow(() => app.Session.Heroes![index] = hero);

            var ex = Assert.Throws<System.InvalidOperationException>(
                () => app.Session.Heroes!.Add(hero))!;
            StringAssert.Contains("type 'Hero' is already owned by 'Root.Heroes[", ex.Message);
            StringAssert.Contains("Call Clone()", ex.Message);
            Assert.AreEqual(sourceId, app.Session.Heroes![index]!.valueId);
        }

        [Test]
        public void ClassAssignment_SameSaveStoreRejectsSecondParent()
        {
            var app = LoadGeneratedClient(out _);
            var hero = new Hero(Name: "Save-owned", Health: 7);
            string sourceId = hero.valueId!;

            app.Client.save.GetOrCreateCollection<NeoMemberListWritable>("Heroes");
            app.Save.Heroes!.Add(hero); // parentless Session -> Save promotion
            Assert.IsTrue(app.Client.TryGetValueOwnership(sourceId, out var ownership));
            Assert.AreEqual(NeoValueOwnership.Save, ownership);

            var ex = Assert.Throws<System.InvalidOperationException>(
                () => app.Save.Heroes!.Add(hero))!;
            StringAssert.Contains("type 'Hero' is already owned by 'Root.Heroes[", ex.Message);
            StringAssert.Contains("Call Clone()", ex.Message);
        }

        [Test]
        public void GeneratedClassPropertySetter_EnforcesOwnershipAndPreservesUnparentedId()
        {
            var app = LoadGeneratedClient(out _);
            var source = new StorageB();
            var firstDestination = new StorageA();
            var secondDestination = new StorageA();
            string sourceId = source.valueId!;

            // SaveChild is explicitly Save-stamped, so assigning the
            // parentless factory value promotes it while retaining its id.
            firstDestination.SaveChild = source;
            Assert.AreEqual(sourceId, firstDestination.SaveChild!.valueId);
            Assert.IsTrue(app.Client.TryGetValueOwnership(sourceId, out var ownership));
            Assert.AreEqual(NeoValueOwnership.Save, ownership);

            Assert.DoesNotThrow(() => firstDestination.SaveChild = source);
            Assert.AreEqual(sourceId, firstDestination.SaveChild!.valueId);
            Assert.IsTrue(app.Client.TryGetValue(sourceId, out ObjectMemberValue? _));

            var ex = Assert.Throws<System.InvalidOperationException>(
                () => secondDestination.SaveChild = source)!;
            StringAssert.Contains("type 'StorageB' is already owned by another 'StorageA.SaveChild'", ex.Message);
            StringAssert.Contains("Call Clone()", ex.Message);
        }

        [Test]
        public void GeneratedClone_DeepCopiesOwnedClassListAndDictionaryRows()
        {
            var app = LoadGeneratedClient(out _);
            var source = new Hero(
                Name: "Original",
                Health: 11,
                Path: new[]
                {
                    new NeoVector3(1, 2, 3),
                    new NeoVector3(4, 5, 6),
                },
                ElementAffinity: new Dictionary<string, string?>
                {
                    ["Fire"] = "Hot",
                    ["Water"] = "Cold",
                });

            // Add a runtime-only Lookup field so the clone assertion covers
            // the crucial distinction between the owned Lookup row and its
            // reference-style target ids.
            const string lookupMemberId = "member-clone-lookup";
            const string lookupValueId = "value-clone-lookup";
            var members = (Dictionary<string, Member>)app.Client.members;
            members[lookupMemberId] = new LookupMember
            {
                id = lookupMemberId,
                name = "CloneLookup",
                kind = MemberKind.Lookup,
                collectionMemberId = "member-heroes",
                createdAt = "1970-01-01T00:00:00.000Z",
                updatedAt = "1970-01-01T00:00:00.000Z",
            };
            var classes = (Dictionary<string, NeoSchemaClass>)app.Client.classes;
            classes["class-hero"].schema!["CloneLookup"] = lookupMemberId;
            app.Client.InvalidateSchemaResolutionCaches();
            Assert.IsTrue(app.Client.TryGetValue(source.valueId!, out ObjectMemberValue? writableSourceRoot));
            writableSourceRoot!.value!["CloneLookup"] = lookupValueId;
            app.Client.SetWritableValue(NeoValueOwnership.Session, writableSourceRoot);
            app.Client.SetWritableValue(NeoValueOwnership.Session, new ArrayMemberValue
            {
                id = lookupValueId,
                createdAt = "1970-01-01T00:00:00.000Z",
                updatedAt = "1970-01-01T00:00:00.000Z",
                value = new[] { "asset-reference-a", "asset-reference-b" },
            });

            var clone = source.Clone();
            Assert.AreNotEqual(source.valueId, clone.valueId);
            Assert.IsTrue(app.Client.TryGetValueOwnership(clone.valueId!, out var cloneOwnership));
            Assert.AreEqual(NeoValueOwnership.Session, cloneOwnership);

            Assert.IsTrue(app.Client.TryGetValue(source.valueId!, out ObjectMemberValue? sourceRoot));
            Assert.IsTrue(app.Client.TryGetValue(clone.valueId!, out ObjectMemberValue? cloneRoot));
            CollectionAssert.AreEquivalent(sourceRoot!.value!.Keys, cloneRoot!.value!.Keys);
            foreach (string key in sourceRoot.value.Keys)
            {
                Assert.AreNotEqual(
                    sourceRoot.value[key],
                    cloneRoot.value[key],
                    $"owned row for '{key}' must receive a fresh id");
            }

            string sourcePathId = sourceRoot.value["Path"];
            string clonePathId = cloneRoot.value["Path"];
            Assert.IsTrue(app.Client.TryGetValue(sourcePathId, out ArrayMemberValue? sourcePath));
            Assert.IsTrue(app.Client.TryGetValue(clonePathId, out ArrayMemberValue? clonePath));
            Assert.AreEqual(sourcePath!.value!.Length, clonePath!.value!.Length);
            for (int i = 0; i < sourcePath.value.Length; i++)
            {
                Assert.AreNotEqual(sourcePath.value[i], clonePath.value[i]);
            }

            string sourceDictionaryId = sourceRoot.value["ElementAffinity"];
            string cloneDictionaryId = cloneRoot.value["ElementAffinity"];
            Assert.IsTrue(app.Client.TryGetValue(sourceDictionaryId, out ObjectMemberValue? sourceDictionary));
            Assert.IsTrue(app.Client.TryGetValue(cloneDictionaryId, out ObjectMemberValue? cloneDictionary));
            foreach (string key in sourceDictionary!.value!.Keys)
            {
                Assert.AreNotEqual(sourceDictionary.value[key], cloneDictionary!.value![key]);
            }

            string cloneLookupId = cloneRoot.value["CloneLookup"];
            Assert.AreNotEqual(lookupValueId, cloneLookupId);
            Assert.IsTrue(app.Client.TryGetValue(cloneLookupId, out ArrayMemberValue? cloneLookup));
            CollectionAssert.AreEqual(
                new[] { "asset-reference-a", "asset-reference-b" },
                cloneLookup!.value,
                "Lookup selections remain references rather than cloned owned children");

            clone.Name = "Clone";
            Assert.AreEqual("Original", source.Name);
            Assert.AreEqual("Clone", clone.Name);
            app.Client.session.GetOrCreateCollection<NeoMemberListWritable>("Heroes");
            Assert.DoesNotThrow(() => app.Session.Heroes!.Add(clone));
            Assert.AreEqual(clone.valueId, app.Session.Heroes![app.Session.Heroes!.Count - 1]!.valueId);
        }

        [Test]
        public void ScriptCollectionsConvertNestedAndNullableEntries()
        {
            var source = new object?[] { new Dictionary<string, object?> { ["a"] = 12d, ["missing"] = null }, null };
            var result = NeoGeneratedTypesSupport.ReadScriptList(source, entry => entry is null ? null :
                NeoGeneratedTypesSupport.ReadScriptDictionary<int?>(entry, item => item is null ? null : (int)(double)item));
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0]!["a"], Is.EqualTo(12));
            Assert.That(result[0]!["missing"], Is.Null);
            Assert.That(result[1], Is.Null);
        }

        [Test]
        public void CloneValueReference_PreservesAnImplicitConcreteClassAfterDetaching()
        {
            using var app = LoadGeneratedClient(out _);
            const string classId = "implicit-concrete-clone";
            const string valueId = "implicit-concrete-value";
            ((Dictionary<string, NeoSchemaClass>)app.Client.classes)[classId] = new NeoSchemaClass
            {
                id = classId,
                name = "Concrete",
                schema = new Dictionary<string, string>(),
            };
            ((Dictionary<string, Member>)app.Client.members)["implicit-concrete-member"] = new ClassMember
            {
                id = "implicit-concrete-member",
                name = "Concrete",
                kind = MemberKind.Class,
                DeclaredClassId = classId,
                valueId = valueId,
            };
            app.Client.SetWritableValue(NeoValueOwnership.Session, new ObjectMemberValue
            {
                id = valueId,
                value = new Dictionary<string, string>(),
            });
            string clone = app.Client.CloneValueReference(valueId, NeoValueOwnership.Session,
                app.Client.members["implicit-concrete-member"]);
            Assert.That(app.Client.TryGetValue(NeoValueOwnership.Session, clone, out ObjectMemberValue? row), Is.True);
            Assert.That(row!.classId, Is.EqualTo(classId), "A detached clone must retain the concrete class previously supplied by its member.");
        }

        [Test]
        public void CloneValueReference_RejectsStaticOnlyRuntimeClass()
        {
            var app = LoadGeneratedClient(out _);
            const string classId = "class-test-static-clone";
            const string valueId = "value-test-static-clone";
            var classes = (Dictionary<string, NeoSchemaClass>)app.Client.classes;
            classes[classId] = new NeoSchemaClass
            {
                id = classId,
                name = "StaticClone",
                allowedStorage = NeoMemberStorage.Immutable,
                schema = new Dictionary<string, string>(),
                createdAt = "1970-01-01T00:00:00.000Z",
                updatedAt = "1970-01-01T00:00:00.000Z",
            };
            app.Client.SetWritableValue(NeoValueOwnership.Session, new ObjectMemberValue
            {
                id = valueId,
                classId = classId,
                createdAt = "1970-01-01T00:00:00.000Z",
                updatedAt = "1970-01-01T00:00:00.000Z",
                value = new Dictionary<string, string>(),
            });

            var ex = Assert.Throws<System.InvalidOperationException>(
                () => app.Client.CloneValueReference(valueId))!;
            StringAssert.Contains(valueId, ex.Message);
            StringAssert.Contains("immutable-only", ex.Message);
        }

        [Test]
        public void OwnedParentDetection_InspectsSaveAndSessionRowsWithTheSameIdIndependently()
        {
            var app = LoadGeneratedClient(out _);
            const string parentClassId = "class-parent-detection-probe";
            const string childMemberId = "member-parent-detection-child";
            const string parentValueId = "value-parent-detection-shared";
            const string childValueId = "value-parent-detection-child";
            var now = "1970-01-01T00:00:00.000Z";

            var members = (Dictionary<string, Member>)app.Client.members;
            members[childMemberId] = new ClassMember
            {
                id = childMemberId,
                name = "Child",
                kind = MemberKind.Class,
                DeclaredClassId = "class-hero",
                Storage = NeoMemberStorage.Save,
                createdAt = now,
                updatedAt = now,
            };
            var classes = (Dictionary<string, NeoSchemaClass>)app.Client.classes;
            classes[parentClassId] = new NeoSchemaClass
            {
                id = parentClassId,
                name = "ParentDetectionProbe",
                schema = new Dictionary<string, string> { ["Child"] = childMemberId },
                createdAt = now,
                updatedAt = now,
            };

            app.Client.SetWritableValue(NeoValueOwnership.Save, new ObjectMemberValue
            {
                id = childValueId,
                classId = "class-hero",
                createdAt = now,
                updatedAt = now,
                value = new Dictionary<string, string>(),
            });
            app.Client.SetWritableValue(NeoValueOwnership.Save, new ObjectMemberValue
            {
                id = parentValueId,
                classId = parentClassId,
                createdAt = now,
                updatedAt = now,
                value = new Dictionary<string, string> { ["Child"] = childValueId },
            });
            // Global TryGetValue resolves this Session row first; it
            // intentionally has no child edge and must not hide the Save row.
            app.Client.SetWritableValue(NeoValueOwnership.Session, new ObjectMemberValue
            {
                id = parentValueId,
                classId = parentClassId,
                createdAt = now,
                updatedAt = now,
                value = new Dictionary<string, string>(),
            });

            Assert.IsTrue(app.Client.TryFindOwnedParent(
                NeoValueOwnership.Save,
                childValueId,
                out string? detectedParent,
                out NeoValueOwnership detectedOwnership));
            Assert.AreEqual(parentValueId, detectedParent);
            Assert.AreEqual(NeoValueOwnership.Save, detectedOwnership);

            string clonedSaveParentId = app.Client.CloneValueReference(
                parentValueId,
                NeoValueOwnership.Save);
            Assert.IsTrue(app.Client.TryGetValue(
                NeoValueOwnership.Session,
                clonedSaveParentId,
                out ObjectMemberValue? clonedSaveParent));
            Assert.IsTrue(
                clonedSaveParent!.value!.ContainsKey("Child"),
                "explicit clone must use the requested Save row, not the same-id Session row");
            Assert.AreNotEqual(childValueId, clonedSaveParent.value["Child"]);

            // The index is now warm. Replacements in either store must remove
            // old candidate edges while preserving the other store's edge.
            app.Client.SetWritableValue(NeoValueOwnership.Session, new ObjectMemberValue
            {
                id = parentValueId,
                classId = parentClassId,
                value = new Dictionary<string, string> { ["Child"] = childValueId },
            });
            app.Client.SetWritableValue(NeoValueOwnership.Save, new ObjectMemberValue
            {
                id = parentValueId,
                classId = parentClassId,
                value = new(),
            });
            Assert.IsTrue(app.Client.TryFindOwnedParent(NeoValueOwnership.Save, childValueId, out detectedParent));
            Assert.AreEqual(parentValueId, detectedParent);
            app.Client.SetWritableValue(NeoValueOwnership.Session, new ObjectMemberValue
            {
                id = parentValueId,
                classId = parentClassId,
                value = new(),
            });
            Assert.IsFalse(app.Client.TryFindOwnedParent(NeoValueOwnership.Save, childValueId, out _));
        }

        [Test]
        public void OwnedParentDetection_AuthoredSaveRootIsNotHiddenBySameIdSessionRow()
        {
            var app = LoadGeneratedClient(out _);
            string saveRootId = app.Client.save.value!.id;
            app.Client.SetWritableValue(NeoValueOwnership.Session, new ObjectMemberValue
            {
                id = saveRootId,
                classId = app.Client.save.value!.classId,
                createdAt = "1970-01-01T00:00:00.000Z",
                updatedAt = "1970-01-01T00:00:00.000Z",
                value = new Dictionary<string, string>(),
            });

            Assert.IsTrue(app.Client.TryFindOwnedParent(
                NeoValueOwnership.Save,
                saveRootId,
                out string? detectedParent));
            StringAssert.StartsWith("member:", detectedParent);
        }
    }
}
