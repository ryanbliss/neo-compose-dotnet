// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using JsonMember = NeoCompose.Runtime.Json.Member;
using JsonEnum = NeoCompose.Runtime.Json.Enum;

namespace NeoCompose.Tests
{
    public class NeoListIndexTests
    {
        [Test]
        public void ClasslessListRowUsesItsEntryDeclaration()
        {
            var data = BuildProjectData(1, null);
            var row = (ObjectMemberValue)data.values["item-0"];
            row.classId = null;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreEqual("item-class", NeoGeneratedTypesSupport.ResolveClassValueClassId(client, row.id, row));
        }

        [Test]
        public void UnchangedInlineEntriesReuseTheStoredArray()
        {
            var data = BuildProjectData(2, null);
            var list = (ArrayMemberValue)data.values["items-value"];
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreSame(list.value, NeoMemberList.ResolveEntryValueIds(client, list, isUnordered: true));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void JoiningEntriesPreservesInlineOrderAndSkipsDuplicates(bool filter)
        {
            var data = BuildProjectData(4, null);
            var list = (ArrayMemberValue)data.values["items-value"];
            list.value = filter
                ? new[] { "item-1", "missing", "item-1", "item-3", "", "item-0" }
                : new[] { "item-1", "item-0" };
            data.values["item-2"].containerId = list.id;
            data.values["item-3"].containerId = list.id;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var expected = filter
                ? new[] { "item-1", "item-3", "item-0", "item-2" }
                : new[] { "item-1", "item-0", "item-2", "item-3" };
            CollectionAssert.AreEqual(expected, NeoMemberList.ResolveEntryValueIds(client, list, isUnordered: true));
        }

        [Test]
        public void RetiredEntryIsReboundWithoutChangingMembership()
        {
            var node = LoadItems(3, out NeoClient client);
            using (client)
            {
                var list = Wrap(client, node);
                Assert.That(list.ContainsId("item-1"), Is.True);
                var before = node[1];
                before.Dispose();
                var after = (NeoMemberClass)node[1];
                Assert.That(after.isDisposed, Is.False);
                Assert.That(after, Is.Not.SameAs(before));
                Assert.That(after.Get<NeoMemberString>("Slug").value!.value, Is.EqualTo("slug-1"));
                Assert.That(list["item-1"].Node, Is.SameAs(after));
                Assert.That(node.Count, Is.EqualTo(3));
            }
        }

        [Test]
        public void DescendantNotificationsRetainImmutableIdsAndRestoreOuterReentrantEvent()
        {
            var node = LoadItems(3, out NeoClient client);
            using (client)
            {
                var items = Wrap(client, node);
                var first = ((NeoMemberClassWritable)node[0]).Get<NeoMemberStringWritable>("Slug");
                var second = ((NeoMemberClassWritable)node[1]).Get<NeoMemberStringWritable>("Slug");
                NeoListChangedArgs? retained = null;
                var seen = new List<string>();
                bool nested = false;
                using var subscription = items.OnChanged((_, args, _) =>
                {
                    seen.Add(args.ReplacedValueIds[0]);
                    if (nested)
                        return;
                    retained = args;
                    nested = true;
                    second.Set("inner");
                    Assert.That(node.ActiveListChange, Is.SameAs(args));
                });
                first.Set("outer");
                Assert.That(node.ActiveListChange, Is.Null);
                CollectionAssert.AreEqual(new[] { "item-0", "item-1" }, seen);
                Assert.That(retained!.ReplacedValueIds[0], Is.EqualTo("item-0"));
                Assert.Throws<NotSupportedException>(() => ((IList<string>)retained.ReplacedValueIds)[0] = "corrupt");
                first.Set("later");
                Assert.That(retained.ReplacedValueIds[0], Is.EqualTo("item-0"));
            }
        }

        [Test]
        public void IndexBindsOnlyItsKeyUntilAListenerNeedsTheWholeEntry()
        {
            var node = LoadItems(3, out NeoClient client);
            using (client)
            {
                var slug = new NeoUniqueListIndex<string, TestItem>(client, node, "Slug", CreateItem);
                Assert.AreEqual("item-1", slug["slug-1"]!.Id);
                var entry = (NeoMemberClassWritable)node[1];
                Assert.That(entry.BoundChildren.Count, Is.EqualTo(1));
                var key = entry.Get<NeoMemberStringWritable>("Slug");
                key.Set("edited");
                Assert.IsNull(slug["slug-1"]);
                Assert.AreEqual("item-1", slug["edited"]!.Id);
                Assert.That(entry.BoundChildren.Count, Is.EqualTo(1));
                using var subscription = Wrap(client, node).OnChanged((_, _, _) => { });
                Assert.That(entry.BoundChildren.Count, Is.EqualTo(2));
            }
        }

        [Test]
        public void AnEditInsideAnEntryKeepsTheEntryAndUpdatesDerivedIndexes()
        {
            NeoMemberListWritable node = LoadItems(3, out NeoClient client);
            using (client)
            {
                var items = Wrap(client, node);
                var slug = new NeoUniqueListIndex<string, TestItem>(client, node, "Slug", CreateItem);
                var entry = items["item-1"].Node;
                Assert.AreEqual("item-1", slug["slug-1"]!.Id);
                NeoListChangedArgs? observed = null;
                using var subscription = items.OnChanged((_, args, _) => observed = args);
                ((NeoMemberClassWritable)node[1]).Get<NeoMemberStringWritable>("Slug").Set("edited");
                Assert.That(observed!.IsDescendantEdit, Is.True);
                CollectionAssert.AreEqual(new[] { "item-1" }, observed.ReplacedValueIds);
                Assert.That(items["item-1"].Node, Is.SameAs(entry));
                Assert.IsNull(slug["slug-1"]);
                Assert.AreEqual("item-1", slug["edited"]!.Id);
            }
        }

        [Test]
        public void ABatchRendersOnceEveryChangeItRaisedIsDelivered()
        {
            NeoMemberListWritable node = LoadItems(3, out NeoClient client);
            using (client)
            {
                int delivered = 0;
                var rendered = new List<int>();
                // A renderer watches nodes, as WatchAnyChange does.
                Action refresh = () => rendered.Add(delivered);
                void Deliver(NeoMember _)
                {
                    delivered++;
                    client.RefreshAnimationRendering(refresh);
                }
                node.OnChanged += Deliver;
                node[0].OnChanged += Deliver;
                client.RunTransaction(() => ((NeoMemberClassWritable)node[0]).Get<NeoMemberStringWritable>("Slug").Set("edited"));
                node.OnChanged -= Deliver;
                node[0].OnChanged -= Deliver;
                Assert.AreEqual(2, delivered);
                CollectionAssert.AreEqual(new[] { 2 }, rendered,
                    "Rendering must follow every handler and finish before the batch returns.");
            }
        }

        [Test]
        public void AWriteInsideAHandlerRendersBeforeItReturns()
        {
            NeoMemberListWritable node = LoadItems(3, out NeoClient client);
            using (client)
            {
                var first = ((NeoMemberClassWritable)node[0]).Get<NeoMemberStringWritable>("Slug");
                var second = ((NeoMemberClassWritable)node[1]).Get<NeoMemberStringWritable>("Slug");
                string? drawn = null;
                string? drawnAfterInnerWrite = null;
                Action render = () => drawn = second.value!.value;
                void RenderSecond(NeoMember _) => client.RefreshAnimationRendering(render);
                void WriteSecond(NeoMember _)
                {
                    if (drawnAfterInnerWrite is not null)
                        return;
                    client.RunTransaction(() => second.Set("inner"));
                    drawnAfterInnerWrite = drawn ?? "";
                }
                node[1].OnChanged += RenderSecond;
                node[0].OnChanged += WriteSecond;
                client.RunTransaction(() => first.Set("outer"));
                node[1].OnChanged -= RenderSecond;
                node[0].OnChanged -= WriteSecond;
                Assert.AreEqual("inner", drawnAfterInnerWrite, "A nested write must be rendered when it returns.");
            }
        }

        [Test]
        public void ValueIdIndexer_IsLazy_AndMissingContractsAreUnambiguous()
        {
            NeoMemberListWritable node = LoadItems(4, out NeoClient client);
            var items = Wrap(client, node);

            Assert.AreEqual(0, node.IndexDiagnostics.IdentityBuildCount);
            Assert.AreEqual("item-2", items["item-2"].Id);
            Assert.AreEqual(1, node.IndexDiagnostics.IdentityBuildCount);
            Assert.AreEqual(4, node.IndexDiagnostics.IdentityBuildEntryCount);

            Assert.IsTrue(items.ContainsId("item-1"));
            Assert.IsTrue(items.TryGetById("item-3", out TestItem? found));
            Assert.AreEqual("item-3", found!.Id);
            Assert.IsFalse(items.TryGetById("missing", out _));
            Assert.Throws<KeyNotFoundException>(() => _ = items["missing"]);
            Assert.Throws<ArgumentNullException>(() => items.ContainsId(null!));
        }

        [Test]
        public void StringAndEnumIndexes_ReturnUniqueAndManyResults()
        {
            NeoMemberListWritable node = LoadItems(6, out NeoClient client);
            var slug = new NeoUniqueListIndex<string, TestItem>(
                client, node, "Slug", CreateItem);
            var category = new NeoMultiListIndex<string, TestItem>(
                client, node, "Category", CreateItem);

            Assert.AreEqual("item-4", slug["slug-4"]!.Id);
            Assert.IsNull(slug["not-present"]);
            CollectionAssert.AreEqual(
                new[] { "item-0", "item-2", "item-4" },
                category["even"].Select(item => item.Id).ToArray());
            Assert.IsEmpty(category["not-present"]);
            Assert.AreEqual(6, slug.Count);
            Assert.AreEqual(2, category.Count);
        }

        [Test]
        public void TypedIndexes_AreReadOnlyDictionaries_AndSupportLinq()
        {
            NeoMemberListWritable node = LoadItems(6, out NeoClient client);
            var slug = new NeoUniqueListIndex<string, TestItem>(
                client, node, "Slug", CreateItem);
            var category = new NeoMultiListIndex<string, TestItem>(
                client, node, "Category", CreateItem);

            IReadOnlyDictionary<string, TestItem> uniqueDictionary = slug;
            IReadOnlyDictionary<string, IReadOnlyList<TestItem>> manyDictionary = category;

            Assert.AreEqual(
                "item-4",
                slug.FirstOrDefault(entry => entry.Key == "slug-4").Value.Id);
            Assert.AreEqual(
                3,
                category.FirstOrDefault(entry => entry.Key == "even").Value.Count);
            Assert.AreEqual(6, uniqueDictionary.Count);
            Assert.AreEqual(2, manyDictionary.Count);
            Assert.IsTrue(category.TryGetValue("even", out IReadOnlyList<TestItem> even));
            Assert.AreEqual(3, even.Count);
            Assert.Throws<KeyNotFoundException>(() => _ = uniqueDictionary["missing"]);
            Assert.Throws<KeyNotFoundException>(() => _ = manyDictionary["missing"]);
            Assert.IsNull(slug["missing"]);
            Assert.IsEmpty(category["missing"]);
        }

        [Test]
        public void MaterializedIndexes_UpdateAfterIndexedFieldEditAndRemoval()
        {
            NeoMemberListWritable node = LoadItems(5, out NeoClient client);
            var slug = new NeoUniqueListIndex<string, TestItem>(
                client, node, "Slug", CreateItem);
            var category = new NeoMultiListIndex<string, TestItem>(
                client, node, "Category", CreateItem);

            Assert.AreEqual("item-2", slug["slug-2"]!.Id);
            Assert.AreEqual(3, category["even"].Count);
            long builds = node.IndexDiagnostics.DerivedBuildCount;

            var item = (NeoMemberClassWritable)node[2];
            item.Get<NeoMemberStringWritable>("Slug").Set("renamed");
            item.Get<NeoMemberEnumWritable>("Category").Set(new[] { "odd" });

            Assert.IsNull(slug["slug-2"]);
            Assert.AreEqual("item-2", slug["renamed"]!.Id);
            Assert.AreEqual(2, category["even"].Count);
            Assert.AreEqual(3, category["odd"].Count);
            Assert.AreEqual(builds, node.IndexDiagnostics.DerivedBuildCount,
                "a leaf edit should update warm indexes instead of rebuilding them");
            Assert.Greater(node.IndexDiagnostics.DerivedIncrementalUpdateCount, 0);

            NeoMember retainedLast = node[4];
            node.RemoveById("item-2");
            Assert.AreSame(retainedLast, node[3]);
            Assert.IsFalse(retainedLast.isDisposed);
            Assert.IsNull(slug["renamed"]);
            Assert.AreEqual(2, category["odd"].Count);
            Assert.IsFalse(node.ContainsValueId("item-2"));
        }

        [Test]
        public void UniqueCollision_InvalidatesWholeIndex_AndCanBeRepaired()
        {
            NeoMemberListWritable node = LoadItems(
                3,
                out NeoClient client,
                slugFor: i => i < 2 ? "duplicate" : "other");
            var slug = new NeoUniqueListIndex<string, TestItem>(
                client, node, "Slug", CreateItem);

            var invalid = Assert.Throws<InvalidOperationException>(
                () => _ = slug["other"]);
            StringAssert.Contains("duplicate", invalid!.Message);

            ((NeoMemberClassWritable)node[1])
                .Get<NeoMemberStringWritable>("Slug")
                .Set("repaired");

            Assert.AreEqual("item-0", slug["duplicate"]!.Id);
            Assert.AreEqual("item-1", slug["repaired"]!.Id);
        }

        [Test]
        public void WarmLookup_OperationCountsProveConstantWorkAtHundredsOfItems()
        {
            const int itemCount = 500;
            NeoMemberListWritable node = LoadItems(itemCount, out NeoClient client);
            var items = Wrap(client, node);
            var slug = new NeoUniqueListIndex<string, TestItem>(
                client, node, "Slug", CreateItem);

            Assert.AreEqual("item-499", slug["slug-499"]!.Id);
            Assert.AreEqual(1, node.IndexDiagnostics.IdentityBuildCount);
            Assert.AreEqual(itemCount, node.IndexDiagnostics.IdentityBuildEntryCount);
            Assert.AreEqual(1, node.IndexDiagnostics.DerivedBuildCount);
            Assert.AreEqual(itemCount, node.IndexDiagnostics.DerivedBuildEntryCount);

            long identityBuildWork = node.IndexDiagnostics.IdentityBuildEntryCount;
            long derivedBuildWork = node.IndexDiagnostics.DerivedBuildEntryCount;
            for (int i = 0; i < 10_000; i++)
            {
                Assert.IsNotNull(slug["slug-499"]);
                Assert.IsTrue(items.ContainsId("item-499"));
            }

            Assert.AreEqual(identityBuildWork, node.IndexDiagnostics.IdentityBuildEntryCount,
                "warm identity lookup must not rescan List membership");
            Assert.AreEqual(derivedBuildWork, node.IndexDiagnostics.DerivedBuildEntryCount,
                "warm custom-index lookup must not reread indexed fields");
            Assert.GreaterOrEqual(node.IndexDiagnostics.DerivedLookupCount, 10_001);
        }

        [TestCase(8)]
        [TestCase(64)]
        public void GetterIndexDependencies_AreBoundedAndInvalidateOnlyChangedIndexes(int count)
        {
            var node = LoadItems(count, out NeoClient client);
            using (client)
            {
                var slug = node.GetDerivedIndex("Slug", true);
                var category = node.GetDerivedIndex("Category", false);
                _ = slug.Count;
                _ = category.Count;
                long buildWork = node.IndexDiagnostics.DerivedBuildEntryCount;
                var slugKey = new NeoClient.GetterMemoKey(NeoValueOwnership.Save,
                    "receiver", "slug-getter", NeoValueOwnership.Save);
                var categoryKey = new NeoClient.GetterMemoKey(NeoValueOwnership.Save,
                    "receiver", "category-getter", NeoValueOwnership.Save);
                var outer = client.BeginGetterReadCapture();
                Assert.That(slug.TryGetUnique("missing", out _), Is.False);
                var slugEntry = client.MemoizeGetter(slugKey, null, null, client.EndGetterReadCapture(outer))!;
                outer = client.BeginGetterReadCapture();
                Assert.That(category.GetMany("even").Count, Is.EqualTo(count / 2));
                var categoryEntry = client.MemoizeGetter(categoryKey, count / 2, null, client.EndGetterReadCapture(outer))!;
                Assert.That(slugEntry.reads!.Count, Is.EqualTo(1), "Index captures must not scan every key row.");
                Assert.That(categoryEntry.reads!.Count, Is.EqualTo(1));
                var first = ((NeoMemberClassWritable)node[0]).Get<NeoMemberStringWritable>("Slug");
                first.Set("missing");
                Assert.That(client.FindMemoizedGetter(slugKey), Is.Null, "An empty unique lookup must hear a newly matching key.");
                Assert.That(client.FindMemoizedGetter(categoryKey), Is.SameAs(categoryEntry), "An unrelated index remains cached.");
                Assert.That(slug.TryGetUnique("missing", out string? found), Is.True);
                Assert.That(found, Is.EqualTo("item-0"));
                Assert.That(node.IndexDiagnostics.DerivedBuildEntryCount, Is.EqualTo(buildWork), "Key edits must update indexes without rebuilding them.");
            }
        }

        [Test]
        public void ListIndexDefinition_DeserializesWithAndWithoutIndexes()
        {
            var indexed = JsonConvert.DeserializeObject<JsonMember>(
                "{\"id\":\"items\",\"projectId\":\"p\",\"name\":\"Items\","
                + "\"kind\":6,\"entryMemberId\":\"entry\","
                + "\"indexes\":[{\"schemaKey\":\"Slug\",\"kind\":1}]}"
            ) as ListMember;
            Assert.IsNotNull(indexed);
            Assert.AreEqual("Slug", indexed!.indexes![0].schemaKey);
            Assert.AreEqual(NeoListIndexKind.Unique, indexed.indexes[0].Kind);

            var withoutIndexes = JsonConvert.DeserializeObject<JsonMember>(
                "{\"id\":\"items\",\"projectId\":\"p\",\"name\":\"Items\","
                + "\"kind\":6,\"entryMemberId\":\"entry\"}"
            ) as ListMember;
            Assert.IsNotNull(withoutIndexes);
            Assert.IsNull(withoutIndexes!.indexes);
        }

        [Test]
        public void NeoScript_StringKeyOfAndListIndex_ResolveByIdentityAndDeclaredKey()
        {
            LoadItems(4, out NeoClient client);
            var context = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: null,
                valueOwnership: NeoValueOwnership.Asset);

            object? byId = NSGetterEvaluator.Evaluate(
                Getter(new KeyOfPointer
                {
                    type = PointerKind.KeyOf,
                    keyOf = new KeyOf
                    {
                        pointer = new ReferencePointer
                        {
                            type = PointerKind.Reference,
                            valueId = "items-value",
                        },
                        key = StringLiteral("item-2"),
                    },
                }),
                context);
            Assert.AreEqual("item-2", NSGetterEvaluator.FindRowIdByReference(byId, context));

            object? bySlug = NSGetterEvaluator.Evaluate(
                Getter(new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new ListIndexFunction
                    {
                        type = FunctionKind.ListIndex,
                        info = new FunctionListIndexInfo
                        {
                            collectionPointer = new ReferencePointer
                            {
                                type = PointerKind.Reference,
                                valueId = "items-value",
                            },
                            listMemberId = "items",
                            schemaKey = "Slug",
                            unique = true,
                            keyKind = ListIndexKeyKind.String,
                            keyPointer = StringLiteral("slug-3"),
                        },
                    },
                }),
                context);
            Assert.AreEqual("item-3", NSGetterEvaluator.FindRowIdByReference(bySlug, context));

            object? firstBySlug = NSGetterEvaluator.Evaluate(
                Getter(new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new FirstOrDefaultFunction
                    {
                        type = FunctionKind.FirstOrDefault,
                        info = new FunctionCollectionOptionalBoolInfo
                        {
                            collectionPointer = new FunctionPointer
                            {
                                type = PointerKind.Function,
                                function = new ListIndexFunction
                                {
                                    type = FunctionKind.ListIndex,
                                    info = new FunctionListIndexInfo
                                    {
                                        collectionPointer = new ReferencePointer
                                        {
                                            type = PointerKind.Reference,
                                            valueId = "items-value",
                                        },
                                        listMemberId = "items",
                                        schemaKey = "Slug",
                                        unique = true,
                                        keyKind = ListIndexKeyKind.String,
                                    },
                                },
                            },
                        },
                    },
                }),
                context);
            Assert.AreEqual(
                "item-0",
                NSGetterEvaluator.FindRowIdByReference(firstBySlug, context));
        }

        [Test]
        public void NeoScript_ListIndexFunction_DeserializesFromWireShape()
        {
            Function? function = JsonConvert.DeserializeObject<Function>(
                "{\"type\":\"listIndex\",\"info\":{"
                + "\"collectionPointer\":{\"type\":\"reference\",\"valueId\":\"list\"},"
                + "\"listMemberId\":\"items\",\"schemaKey\":\"Slug\","
                + "\"unique\":true,\"keyKind\":\"string\","
                + "\"keyPointer\":{\"type\":\"value\",\"value\":{"
                + "\"typeInfo\":{\"type\":3,\"required\":true},\"value\":\"wood\"}}}}"
            );
            var listIndex = function as ListIndexFunction;
            Assert.IsNotNull(listIndex);
            Assert.AreEqual("items", listIndex!.info.listMemberId);
            Assert.AreEqual("Slug", listIndex.info.schemaKey);
            Assert.IsTrue(listIndex.info.unique);
        }

        private static FunctionWithReturnType Getter(Pointer pointer)
        {
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = pointer,
                    },
                },
                typeInfo = new UnknownTypeInfo
                {
                    type = MemberKind.Unknown,
                    required = false,
                },
            };
        }

        private static ValuePointer StringLiteral(string value)
        {
            return new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.String,
                        required = true,
                    },
                    value = new JValue(value),
                },
            };
        }

        private static NeoList<TestItem> Wrap(NeoClient client, NeoMemberListWritable node)
        {
            return new NeoList<TestItem>(
                client,
                node,
                CreateItem,
                _ => throw new NotSupportedException("Test wrapper is read-only"));
        }

        private static TestItem CreateItem(NeoClient _, NeoMember node) =>
            new((NeoMemberClass)node);

        private static NeoMemberListWritable LoadItems(
            int count,
            out NeoClient client,
            Func<int, string>? slugFor = null)
        {
            client = NeoTestSaveStack.ClientFromSchema(BuildProjectData(count, slugFor));
            var member = (ListMember)client.ProjectDataForRuntime.members["items"];
            return (NeoMemberListWritable)NeoMember.CreateWritable(
                client,
                member,
                null,
                NeoValueOwnership.Save);
        }

        private static ProjectData BuildProjectData(
            int count,
            Func<int, string>? slugFor)
        {
            const string projectId = "list-index-tests";
            var rootClass = new NeoSchemaClass
            {
                id = "root-class",
                projectId = projectId,
                name = "Root",
                schema = new Dictionary<string, string>(),
            };
            var itemClass = new NeoSchemaClass
            {
                id = "item-class",
                projectId = projectId,
                name = "Item",
                schema = new Dictionary<string, string>
                {
                    ["Slug"] = "slug",
                    ["Category"] = "category",
                },
            };
            var members = new Dictionary<string, JsonMember>
            {
                ["root-assets"] = RootMember("root-assets", "root-assets-value", rootClass.id),
                ["root-save"] = RootMember("root-save", "root-save-value", rootClass.id),
                ["root-session"] = RootMember("root-session", "root-session-value", rootClass.id),
                ["items"] = new ListMember
                {
                    id = "items",
                    projectId = projectId,
                    name = "Items",
                    kind = MemberKind.List,
                    Requirement = NeoMemberRequirementKind.Required,
                    valueId = "items-value",
                    entryMemberId = "item-entry",
                    indexes = new[]
                    {
                        new ListIndexDefinition { schemaKey = "Slug", Kind = NeoListIndexKind.Unique },
                        new ListIndexDefinition { schemaKey = "Category" },
                    },
                },
                ["item-entry"] = new ClassMember
                {
                    id = "item-entry",
                    projectId = projectId,
                    name = "Item",
                    kind = MemberKind.Class,
                    Requirement = NeoMemberRequirementKind.Required,
                    DeclaredClassId = itemClass.id,
                },
                ["slug"] = new StringMember
                {
                    id = "slug",
                    projectId = projectId,
                    name = "Slug",
                    kind = MemberKind.String,
                    Requirement = NeoMemberRequirementKind.Required,
                    Format = NeoStringFormatKind.Plain,
                },
                ["category"] = new EnumMember
                {
                    id = "category",
                    projectId = projectId,
                    name = "Category",
                    kind = MemberKind.Enum,
                    Requirement = NeoMemberRequirementKind.Required,
                    enumId = "category-enum",
                    Selection = NeoMemberSelectionKind.Single,
                },
            };
            var values = new Dictionary<string, MemberValue>
            {
                ["root-assets-value"] = ObjectValue("root-assets-value", rootClass.id, new()),
                ["root-save-value"] = ObjectValue("root-save-value", rootClass.id, new()),
                ["root-session-value"] = ObjectValue("root-session-value", rootClass.id, new()),
            };
            var ids = new string[count];
            for (int i = 0; i < count; i++)
            {
                string id = $"item-{i}";
                string slugId = $"slug-value-{i}";
                string categoryId = $"category-value-{i}";
                ids[i] = id;
                values[id] = ObjectValue(id, itemClass.id, new Dictionary<string, string>
                {
                    ["Slug"] = slugId,
                    ["Category"] = categoryId,
                });
                values[slugId] = new StringMemberValue
                {
                    id = slugId,
                    value = slugFor?.Invoke(i) ?? $"slug-{i}",
                    neoLocalizationMode = NeoStringLocalizationMode.Literal,
                };
                values[categoryId] = new ArrayMemberValue
                {
                    id = categoryId,
                    value = new[] { i % 2 == 0 ? "even" : "odd" },
                };
            }
            values["items-value"] = new ArrayMemberValue
            {
                id = "items-value",
                value = ids,
            };

            return new ProjectData
            {
                project = new Project
                {
                    id = projectId,
                    _id = projectId,
                    name = "List Index Tests",
                    rootAssetsMemberId = "root-assets",
                    rootSaveFileMemberId = "root-save",
                    rootSessionMemberId = "root-session",
                },
                members = members,
                values = values,
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [itemClass.id] = itemClass,
                },
                enums = new Dictionary<string, JsonEnum>
                {
                    ["category-enum"] = new JsonEnum
                    {
                        id = "category-enum",
                        projectId = projectId,
                        name = "Category",
                        options = new Dictionary<string, EnumOption>
                        {
                            ["even"] = new EnumOption { text = "Even" },
                            ["odd"] = new EnumOption { text = "Odd" },
                        },
                        optionKeyOrder = new List<string> { "even", "odd" },
                    },
                },
            }.WithUserRoot();
        }

        private static ClassMember RootMember(
            string id,
            string valueId,
            string classId)
        {
            return new ClassMember
            {
                id = id,
                projectId = "list-index-tests",
                name = id,
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                valueId = valueId,
                DeclaredClassId = classId,
            };
        }

        private static ObjectMemberValue ObjectValue(
            string id,
            string classId,
            Dictionary<string, string> record)
        {
            return new ObjectMemberValue
            {
                id = id,
                classId = classId,
                value = record,
            };
        }

        private sealed class TestItem
        {
            internal TestItem(NeoMemberClass node)
            {
                Node = node;
            }

            internal NeoMemberClass Node
            {
                get;
            }
            internal string Id => Node.value!.id;
        }
    }
}
