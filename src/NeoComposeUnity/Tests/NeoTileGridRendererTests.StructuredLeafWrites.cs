// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// A NeoScript field write (<c>obj.Position.x = 3</c>) stores its row as a
    /// leaf write unless the plan's validation walk would reach a placement
    /// from it. Those keep the plan, which validates and indexes the move. No
    /// grid is resolved here, so no built index answers for the walk.
    /// </summary>
    public partial class NeoTileGridRendererTests
    {
        [Test]
        public void ObjectReferenceReplacementIsALeafButChildrenAreNot()
        {
            var data = BuildClassBackedTileGridProjectData();
            var source = new LookupMember
            {
                id = "source-member",
                projectId = "project-a",
                name = "Source",
                kind = MemberKind.Lookup,
                declaredTypeInfo = new ClassTypeInfo { classId = ObjectClassId, type = MemberKind.Class },
            };
            data.members[source.id] = source;
            data.classes[ObjectClassId].schema["Source"] = source.id;
            ((ObjectMemberValue)data.values["shop-1"]).value!["Source"] = "shop-source";
            data.values["shop-source"] = new ArrayMemberValue { id = "shop-source", value = System.Array.Empty<string>() };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RunTransaction(() =>
            {
                var plan = new NeoWritePlan(client);
                client.StageInPlaceReplacement(plan, NeoValueOwnership.Save,
                    new ArrayMemberValue { id = "shop-source", value = new[] { "shop-1" } }, source);
                Assert.IsTrue(plan.StagesOnlyLeaves);
                plan.Commit();
                CollectionAssert.AreEqual(new[] { "shop-1" }, ((ArrayMemberValue)client.ResolveValueRow("shop-source")!).value);

                var children = new NeoWritePlan(client);
                client.StageInPlaceReplacement(children, NeoValueOwnership.Save,
                    new ArrayMemberValue { id = "shop-1-children", value = System.Array.Empty<string>() },
                    data.members[data.classes[ObjectClassId].schema["Children"]]);
                Assert.IsFalse(children.StagesOnlyLeaves);
            });
        }

        [TestCase(2)]
        [TestCase(12)]
        public void GridReadsLeaveUnrelatedWritesInTheScriptBatch(int count)
        {
            var data = BuildClassBackedTileGridProjectData();
            var member = new IntMember { id = "shade", name = "Shade", kind = MemberKind.Int };
            data.members[member.id] = member;
            data.classes[ObjectClassId].schema[member.name] = member.id;
            ((ObjectMemberValue)data.values["shop-1"]).value!["Shade"] = "shade-0";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            for (int i = 0; i < count; i++)
                client.AddSaveValue($"shade-{i}", new NumberMemberValue { id = $"shade-{i}", value = 0 });
            var cache = client.GetGridLookupCache("town-grid");
            var objects = cache.ObjectRecords(ObjectsLayerClassId);
            var tiles = cache.TileRecords(BackgroundLayerClassId);
            var graph = cache.Primitive.PlacementGraph;
            Assert.IsFalse(client.HasGridInput("shade-0"));
            int publications = 0;
            client.OnWritableValuesChanged += _ => publications++;
            client.EnterScriptWrites();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var next = new NumberMemberValue { id = $"shade-{i}", value = 1 };
                    Assert.IsTrue(client.TryWriteLeaf(NeoValueOwnership.Save, next, member, "value"));
                    Assert.AreSame(next, client.ResolveValueRow(next.id));
                    Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, next.id, out MemberValue? pending));
                    Assert.AreSame(next, pending);
                    client.CommitScriptWritesForGrid();
                    Assert.AreEqual(0, publications);
                }
            }
            finally
            {
                client.ExitScriptWrites();
            }
            Assert.AreEqual(1, publications);
            Assert.AreEqual(1, ((NumberMemberValue)client.ResolveValueRow("shade-0")!).value);
            Assert.AreSame(graph, cache.Primitive.PlacementGraph);
            Assert.AreSame(objects, cache.ObjectRecords(ObjectsLayerClassId));
            Assert.AreSame(tiles, cache.TileRecords(BackgroundLayerClassId));
        }

        [Test]
        public void GridReadsLeaveUnrelatedStructuralChangesPending()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var cache = client.GetGridLookupCache("town-grid");
            var objects = cache.ObjectRecords(ObjectsLayerClassId);
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch("inventory")!;
                batch.Stage(_ => batch.Plan.Set(NeoValueOwnership.Save,
                    new ArrayMemberValue { id = "inventory", value = System.Array.Empty<string>() }));
                var plan = batch.Plan;
                client.CommitScriptWritesForGrid();
                Assert.IsFalse(plan.Installed);
                Assert.AreSame(objects, cache.ObjectRecords(ObjectsLayerClassId));
                Assert.IsFalse(plan.Installed);
            }
            finally
            {
                client.ExitScriptWrites();
            }
            Assert.IsInstanceOf<ArrayMemberValue>(client.ResolveValueRow("inventory"));
        }

        [Test]
        public void HandingOffRowsRetiresEveryDestinationInThatPlan()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch("inventory")!;
                batch.Stage(_ => batch.Plan.Set(NeoValueOwnership.Save,
                    new ArrayMemberValue { id = "inventory", value = System.Array.Empty<string>() }));
                batch.Plan.PlacementGridId = "first";
                batch.Placed();
                batch.Plan.PlacementGridId = "second";
                batch.Placed();
                var rows = batch.TakeRows()!;
                Assert.IsFalse(batch.HasPlacement);
                rows.Commit();
                client.CommitScriptWritesForGrid("first");
                Assert.AreSame(batch, client.PendingScriptWrites);
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [Test]
        public void CombiningGridDependenciesKeepsBothOriginalSetsUnchanged()
        {
            var left = new NeoClient.GridSet();
            var right = new NeoClient.GridSet();
            for (int i = 0; i < 70; i++)
            {
                left = left.With("grid" + i);
                right = right.With("grid" + (i + 35));
            }
            var both = left.Union(right);
            for (int i = 0; i < 105; i++)
                Assert.IsTrue(both.Contains("grid" + i));
            Assert.IsFalse(left.Contains("grid104"));
            Assert.IsFalse(right.Contains("grid0"));
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch("objects-link")!;
                batch.Plan.PlacementGridId = "grid99";
                batch.Placed();
                Assert.IsFalse(left.Pending(batch));
                Assert.IsTrue(both.Pending(batch));
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [TestCase("first")]
        [TestCase("second")]
        public void StagedDestinationsRemainVisibleAfterAnotherPlacement(string queried)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            client.EnterScriptWrites();
            try
            {
                // Neither grid has a registered input. Only the placement itself
                // can make the query a barrier.
                var batch = client.ScriptWriteBatch("objects-link")!;
                batch.Plan.PlacementGridId = "first";
                batch.Placed();
                batch.Plan.PlacementGridId = "second";
                batch.Placed();
                client.CommitScriptWritesForGrid("unrelated");
                Assert.AreSame(batch, client.PendingScriptWrites);
                client.CommitScriptWritesForGrid(queried);
                Assert.IsNull(client.PendingScriptWrites);
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [Test]
        public void FailedStageRestoresGridInputsAndARetryMarksTheSameRow()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildNestedCarriedLinkProjectData());
            var tiles = client.GetGridLookupCache("town-grid").TileRecords(BackgroundLayerClassId);
            const string input = "shop-part-enabled";
            Assert.IsTrue(client.HasGridInput(input));
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch(input)!;
                Assert.Throws<System.InvalidOperationException>(() => batch.Stage(edit =>
                {
                    edit.Touch(input);
                    Assert.IsTrue(edit.Affects("town-grid"));
                    throw new System.InvalidOperationException("reject");
                }));
                Assert.IsFalse(batch.Touches(input));
                Assert.IsFalse(batch.AffectsGrid);
                batch.Stage(edit => edit.Touch(input));
                Assert.IsTrue(batch.Affects("town-grid"));
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [Test]
        public void QueryPublishesOnlyWhenItsGridUsesThePendingRow()
        {
            var data = BuildNestedCarriedLinkProjectData();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var cache = client.GetGridLookupCache("town-grid");
            var tiles = cache.TileRecords(BackgroundLayerClassId);
            Assert.IsTrue(client.HasGridInput("shop-part-enabled"));
            client.EnterScriptWrites();
            try
            {
                Assert.IsTrue(client.TryWriteLeaf(NeoValueOwnership.Session,
                    new BoolMemberValue { id = "shop-part-enabled", value = false },
                    data.members["object-enabled-member"], "value"));
                var batch = client.PendingScriptWrites;
                Assert.IsNotNull(batch);
                client.CommitScriptWritesForGrid("other-grid");
                Assert.AreSame(batch, client.PendingScriptWrites);
                Assert.AreSame(tiles, cache.TileRecords(BackgroundLayerClassId));
                client.CommitScriptWritesForGrid("town-grid");
                Assert.Less(cache.TileRecords(BackgroundLayerClassId).Count, tiles.Count);
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [Test]
        public void CarriedLinkObservesEnabledBeforeItsFirstTileQuery()
        {
            var data = BuildNestedCarriedLinkProjectData();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var cache = client.GetGridLookupCache("town-grid");
            var objects = cache.ObjectRecords(ObjectsLayerClassId);
            Assert.IsTrue(cache.Primitive.PlacementGraph.Nodes["part-link"].Enabled);

            void SetEnabled(bool enabled) => Assert.IsTrue(client.TryWriteLeaf(NeoValueOwnership.Session,
                new BoolMemberValue { id = "shop-part-enabled", value = enabled },
                data.members["object-enabled-member"], "value"));

            SetEnabled(false);
            var tiles = cache.TileRecords(BackgroundLayerClassId);
            Assert.IsFalse(cache.Primitive.PlacementGraph.Nodes["part-link"].Enabled);
            SetEnabled(true);
            Assert.Greater(cache.TileRecords(BackgroundLayerClassId).Count, tiles.Count);
            Assert.AreSame(objects, cache.ObjectRecords(ObjectsLayerClassId));
        }

        [Test]
        public void EmptyObjectLinkTracksItsOriginBeforeTheFirstSpawn()
        {
            var data = BuildNestedObjectPlacementData();
            ((ArrayMemberValue)data.values["objects-link-objects"]).value = System.Array.Empty<string>();
            data.values.Remove("shop-1");
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var cache = client.GetGridLookupCache("town-grid");
            Assert.Zero(cache.ObjectRecords(ObjectsLayerClassId).Count);
            Assert.IsTrue(cache.DependsOn("root-link-position"));
            var spawned = ClonePlacementObject(client);
            Assert.IsTrue(WritableObjectLink(client, "objects-link").TrySpawn(new UnityEngine.Vector2Int(60, 60), spawned).Ok);
            client.SetWritableValue(NeoValueOwnership.Session, new Vector3MemberValue
            {
                id = "root-link-position",
                value = new NeoVector3Value { x = 2, y = 0, z = 0 },
            });
            Assert.AreEqual(new UnityEngine.Vector2Int(62, 60), cache.ObjectRecord(ObjectsLayerClassId, spawned.valueId!)!.Value.Cell);
        }

        [Test]
        public void TileLayerIgnoresPositionsThatCannotMoveItsTiles()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ArrayMemberValue)data.values["shop-1-children"]).value = System.Array.Empty<string>();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var cache = client.GetGridLookupCache("town-grid");
            var tiles = cache.TileRecords(BackgroundLayerClassId);
            Assert.IsFalse(cache.DependsOn("shop-1-position"));
            Assert.IsTrue(client.HasGridInput("shop-1-position"));
            cache.ObjectRecords(ObjectsLayerClassId);
            Assert.IsTrue(cache.DependsOn("shop-1-position"));
            client.SetWritableValue(NeoValueOwnership.Save, new Vector3MemberValue
            {
                id = "shop-1-position",
                value = new NeoVector3Value { x = 23, y = 20, z = 0 },
            });
            Assert.AreSame(tiles, cache.TileRecords(BackgroundLayerClassId));
            Assert.AreEqual(23, cache.ObjectRecord(ObjectsLayerClassId, "shop-1")!.Value.Cell.x);
            cache.Dispose();
            Assert.IsFalse(client.HasGridInput("shop-1-position"));
        }

        [Test]
        public void PlacedObjectPositionFieldWriteKeepsThePlan()
        {
            Assert.IsFalse(CanWriteStructuredLeaf(BuildClassBackedTileGridProjectData(), "shop-1-position"));
        }

        [Test]
        public void TileCellFieldWriteKeepsThePlan()
        {
            Assert.IsFalse(CanWriteStructuredLeaf(BuildClassBackedTileGridProjectData(), "class-backed-placement-cell"));
        }

        [Test]
        public void FieldWriteUnderATileKeepsThePlan()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["class-backed-placement"]).value!["Offset"] = "class-backed-placement-offset";
            data.values["class-backed-placement-offset"] = new Vector2MemberValue
            {
                id = "class-backed-placement-offset",
                value = new NeoVector2Value { x = 0, y = 0 },
            };

            Assert.IsFalse(CanWriteStructuredLeaf(data, "class-backed-placement-offset"));
        }

        [Test]
        public void TileColorUsesTheStructuredWritePlan()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["class-backed-placement"]).value!["Tint"] = "tile-color";
            data.values["tile-color"] = new ColorMemberValue { id = "tile-color", value = new NeoColorValue() };
            Assert.IsFalse(CanWriteStructuredLeaf(data, "tile-color"));
        }

        [Test]
        public void FieldWriteInAListUnderAGridKeepsThePlan()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ArrayMemberValue)data.values["blocked-path-tiles"]).value =
                new[] { "blocked-path-placement", "blocked-path-mark" };
            data.values["blocked-path-mark"] = new Vector2MemberValue
            {
                id = "blocked-path-mark",
                value = new NeoVector2Value { x = 0, y = 0 },
            };

            Assert.IsFalse(CanWriteStructuredLeaf(data, "blocked-path-mark"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ClearingACopiedGridInputsSourceRequiresAPlan(bool held)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var cache = client.GetGridLookupCache("town-grid");
            const string id = "copied-flag";
            var original = new BoolMemberValue { id = id, sourceValueId = "template-flag", value = true };
            var next = new BoolMemberValue { id = id, value = false };
            var member = new BoolMember { id = "flag-member", kind = MemberKind.Bool };
            client.SetWritableValue(NeoValueOwnership.Save, original);
            client.AddGridInput(cache, id);
            if (held)
                client.EnterScriptWrites();
            try
            {
                Assert.IsFalse(client.TryWriteLeaf(NeoValueOwnership.Save, next, member, "value"));
            }
            finally
            {
                if (held)
                    client.ExitScriptWrites();
                client.RemoveGridInput(cache, id);
            }
            Assert.AreSame(original, client.saveValues[id]);
        }

        [Test]
        public void AGridThatStartsReadingAHeldComponentPreventsAnotherDirectEdit()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var cache = client.GetGridLookupCache("town-grid");
            const string id = "new-input";
            client.AddSaveValue(id, new Vector2MemberValue { id = id, value = new NeoVector2Value() });
            var row = new Vector2MemberValue { id = id, value = new NeoVector2Value { x = 1 } };
            var node = client.ValueNode(id);
            client.EnterScriptWrites();
            try
            {
                Assert.IsTrue(client.CanWriteStructuredLeaf(NeoValueOwnership.Save, row, ref node));
                client.WriteStructuredLeaf(NeoValueOwnership.Save, row, node!);
                client.AddGridInput(cache, id);
                Assert.IsTrue(client.PendingScriptWrites!.Affects("town-grid"));
                Assert.IsFalse(client.CanWriteStructuredLeaf(NeoValueOwnership.Save, row, ref node));
            }
            finally
            {
                client.RemoveGridInput(cache, id);
                client.ExitScriptWrites();
            }
        }

        [TestCase(2)]
        [TestCase(8)]
        public void RepeatedComponentEditsKeepOneSlotPerRowAndPublishTogether(int count)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var ids = new string[count];
            for (int i = 0; i < count; i++)
            {
                string id = $"point-{i}";
                ids[i] = id;
                client.AddSaveValue(id, new Vector2MemberValue { id = id, value = new NeoVector2Value() });
            }
            int plans = 0;
            client.OnWritableValuesPublished += (_, _) => plans++;
            long revision = client.WriteRevision;
            client.EnterScriptWrites();
            try
            {
                for (int edit = 1; edit <= 3; edit++)
                {
                    foreach (var id in ids)
                    {
                        NeoValueNode? node = null;
                        var before = (Vector2MemberValue)client.ReadValue(NeoValueOwnership.Save, id, ref node)!;
                        var row = new Vector2MemberValue { id = id, value = new NeoVector2Value { x = edit } };
                        Assert.IsTrue(client.CanWriteStructuredLeaf(NeoValueOwnership.Save, row, ref node));
                        client.WriteStructuredLeaf(NeoValueOwnership.Save, row, node!);
                        Assert.AreEqual(edit - 1, before.value!.x);
                        Assert.AreSame(row, client.ReadValue(NeoValueOwnership.Save, id, ref node));
                    }
                    Assert.AreEqual(count, client.PendingScriptWrites!.HeldLeaves!.Count);
                }
                Assert.AreEqual(revision, client.WriteRevision);
            }
            finally
            {
                client.ExitScriptWrites();
            }
            Assert.Zero(plans);
            Assert.AreEqual(revision + 1, client.WriteRevision);
            foreach (var id in ids)
                Assert.AreEqual(3, ((Vector2MemberValue)client.ResolveValueRow(id)!).value!.x);
        }

        [Test]
        public void PlacedObjectFieldOutsideItsPlacementWritesAsALeaf()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["shop-1"]).value!["SortPoint"] = "shop-1-sort-point";
            data.values["shop-1-sort-point"] = new Vector2MemberValue
            {
                id = "shop-1-sort-point",
                value = new NeoVector2Value { x = 0, y = 0 },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var next = (Vector2MemberValue)client.CloneRowForWrite(client.ResolveValueRow("shop-1-sort-point")!);
            NeoValueNode? node = null;
            long revision = client.WriteRevision;

            Assert.IsTrue(client.CanWriteStructuredLeaf(NeoValueOwnership.Save, next, ref node));
            next.value = new NeoVector2Value { x = 4, y = 0 };
            client.WriteStructuredLeaf(NeoValueOwnership.Save, next, node!);

            Assert.AreEqual(revision + 1, client.WriteRevision);
            Assert.AreEqual(4, ((Vector2MemberValue)client.ResolveValueRow("shop-1-sort-point")!).value!.x);

            revision = client.WriteRevision;
            client.EnterScriptWrites();
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    var staged = (Vector2MemberValue)client.CloneRowForWrite(client.ReadValue(
                        NeoValueOwnership.Save, next.id, ref node)!);
                    Assert.IsTrue(client.CanWriteStructuredLeaf(NeoValueOwnership.Save, staged, ref node));
                    if (i == 0)
                        staged.value!.x = 6;
                    else
                        staged.value!.y = 7;
                    client.WriteStructuredLeaf(NeoValueOwnership.Save, staged, node!);
                }
                Assert.AreEqual(revision, client.WriteRevision);
                Assert.AreEqual(4, next.value!.x);
            }
            finally
            {
                client.ExitScriptWrites();
            }
            var result = (Vector2MemberValue)client.ResolveValueRow(next.id)!;
            Assert.AreEqual(6, result.value!.x);
            Assert.AreEqual(7, result.value!.y);
        }

        /// <summary>Asks before a field write of <paramref name="rowId"/>, which must change nothing.</summary>
        private static bool CanWriteStructuredLeaf(ProjectData data, string rowId)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            MemberValue next = client.CloneRowForWrite(client.ResolveValueRow(rowId)!);
            NeoValueNode? node = null;
            long revision = client.WriteRevision;
            bool admitted = client.CanWriteStructuredLeaf(NeoValueOwnership.Save, next, ref node);
            Assert.AreEqual(revision, client.WriteRevision);
            return admitted;
        }
    }
}
