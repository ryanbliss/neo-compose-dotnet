// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using NUnit.Framework;
using UnityEngine;

namespace NeoCompose.Tests
{
    public partial class NeoTileGridRendererTests
    {
        [Test]
        public void NestedPlacementPlansKeepTheirRowsAndReleaseTheirOptions()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var key = (NeoValueOwnership.Session, "entry");
            NeoWritePlan first;
            using (var outer = new NeoWritePlan.Immediate(client))
            {
                first = outer.Plan;
                first.Remove(key.Item1, key.Item2, silent: true);
                first.AfterCommit(() => Assert.Fail("stale commit"));
                first.AfterNotifications(() => Assert.Fail("stale completion"));
                first.RecordSingleRemoval("list", key.Item2);
                first.MarkInstalled();
                using (var inner = new NeoWritePlan.Immediate(client))
                {
                    Assert.IsEmpty(inner.Plan.Rows);
                    Assert.IsFalse(inner.Plan.IsSilent(key));
                    inner.Plan.Remove(key.Item1, key.Item2);
                }
                Assert.IsTrue(outer.Plan.Rows.ContainsKey(key));
                Assert.IsTrue(outer.Plan.IsSilent(key));
            }
            using var next = new NeoWritePlan.Immediate(client);
            Assert.AreSame(first, next.Plan);
            Assert.IsFalse(next.Plan.Installed);
            Assert.AreEqual(0, next.Plan.Version);
            Assert.AreEqual(client.WriteRevision, next.Plan.BaseRevision);
            Assert.IsEmpty(next.Plan.Rows);
            Assert.IsFalse(next.Plan.IsSilent(key));
            next.Plan.RecordSingleRemoval("other", "replacement");
            CollectionAssert.AreEqual(new[] { "replacement" }, next.Plan.RemovedObjectEntries!["other"]);
            Assert.IsFalse(next.Plan.RemovedObjectEntries.ContainsKey("list"));
            next.Plan.NotifyCommitted();
            next.Plan.NotifyCompleted();
        }

        [Test]
        public void DelayedContainerNotificationsKeepTheirWritePlan()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            using var suspend = client.SuspendContainerNotifications();
            NeoWritePlan held;
            using (var first = new NeoWritePlan.Immediate(client))
            {
                held = first.Plan;
                held.Remove(NeoValueOwnership.Session, "entry", silent: true);
            }
            using var nested = new NeoWritePlan.Immediate(client);
            Assert.AreNotSame(held, nested.Plan);
            Assert.IsTrue(held.IsSilent((NeoValueOwnership.Session, "entry")));
            Assert.IsEmpty(nested.Plan.Rows);
        }

        [Test]
        public void UnslottedFieldsLeaveScalarReadsLocalUntilAListEscapes()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.members["art"] = new SpriteMember { id = "art", name = "Art", kind = MemberKind.Sprite };
            data.classes[ObjectClassId].schema["Art"] = "art";
            ((ListMember)data.members["object-children-member"]).defaultValue =
                new ArrayMemberValueBase { value = Array.Empty<string>() };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var layout = NeoGeneratedTypesSupport.ResolveDetachedClassPlan(client, ObjectClassId)!;
            var local = NeoGeneratedTypesSupport.CreateDetached(layout,
                Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>(), ctx)!;
            Assert.AreEqual(true, ReadField(local, ctx, "Enabled"));
            Assert.IsNull(local.attachedId);
            Assert.IsNotNull(ReadField(local, ctx, "Children"));
            Assert.IsNotNull(local.attachedId);
        }

        [Test]
        public void RequiredNullDefaultRejectsPlacementBeforeAttachment()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.members["label"] = new StringMember
            {
                id = "label",
                name = "Label",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new StringMemberValueBase(),
            };
            data.classes[ObjectClassId].schema["Label"] = "label";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var ctx = new NSGetterEvaluator.Context(client, null, null, valueOwnership: NeoValueOwnership.Session);
            var layout = NeoGeneratedTypesSupport.ResolveDetachedClassPlan(client, ObjectClassId)!;
            var local = new NeoScriptObject(client, layout, ctx.allocationTracker);
            var link = WritableObjectLink(client, "objects-link");
            var list = (NeoMemberListWritable)link.WritableBackingNode.Get<NeoMemberList>("Objects");
            long before = client.WriteRevision;
            Assert.Throws<InvalidOperationException>(() =>
                NeoGeneratedTypesSupport.StageLocalPlacement(local, new NeoWritePlan(client), list, (80, 90), ctx));
            Assert.AreEqual(before, client.WriteRevision);
            Assert.IsNull(local.attachedId);
        }

        private static ClassMember AddCloneTemplate(ProjectData data)
        {
            var reward = new ClassMember
            {
                id = "reward",
                kind = MemberKind.Class,
                name = "Reward",
                DeclaredClassId = "reward-class",
                Storage = NeoMemberStorage.Inherit,
                Requirement = NeoMemberRequirementKind.Optional,
                defaultValue = new ObjectMemberValueBase(),
            };
            data.members[reward.id] = reward;
            data.members["reward-count"] = new IntMember
            {
                id = "reward-count",
                kind = MemberKind.Int,
                name = "Count",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 5 },
            };
            data.classes["reward-class"] = new NeoSchemaClass
            {
                id = "reward-class",
                name = "Reward",
                allowedStorage = NeoMemberStorage.Inherit,
                schema = new Dictionary<string, string> { ["Count"] = "reward-count" },
            };
            data.classes["root-class"].schema["Reward"] = reward.id;
            ((ObjectMemberValue)data.values["root-assets-value"]).value!["Reward"] = "template";
            data.values["template"] = new ObjectMemberValue
            {
                id = "template",
                classId = "reward-class",
                value = new Dictionary<string, string>(),
                instanceConstructorId = null,
                constructorArgs = new(),
            };
            data.classes[ObjectClassId].schema["Reward"] = reward.id;
            return reward;
        }

        private sealed class StoredPlacement : NeoGeneratedWorldObjectValue
        {
            internal StoredPlacement(NeoClient client, NeoDetachedValue value, bool readOnly)
                : base(client, value, readOnly) { }
        }

        private sealed class FailedReward : NeoGeneratedClassValue
        {
            internal FailedReward(NeoClient client, NeoDetachedValue value, bool readOnly)
                : base(client, value, readOnly) { }

            protected override void LazyInitialize()
            {
                Assert.IsNotNull(valueId);
                throw new InvalidOperationException("Failed initialization");
            }
        }

        private sealed class StoredReward : NeoGeneratedClassValue
        {
            internal string? InitialId;

            internal StoredReward(NeoClient client, NeoDetachedValue value, bool readOnly)
                : base(client, value, readOnly) { }

            protected override void LazyInitialize()
            {
                InitialId = valueId;
            }
        }

        private sealed class PendingReward : NeoGeneratedClassValue
        {
            internal PendingReward(NeoClient client, NeoDetachedValue value, bool readOnly)
                : base(client, value, readOnly) { }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RepeatedScriptSpawnsSaveTheirOwnValuesAcrossGraphRebuild(bool clear) =>
            CheckStoredSpawns(clear, dispose: false);

        [Test]
        public void ClientDisposesUnopenedPlacementAndChildWithoutExpandingThem() =>
            CheckStoredSpawns(clear: false, dispose: true);

        private void CheckStoredSpawns(bool clear, bool dispose)
        {
            var data = BuildClassBackedTileGridProjectData();
            var reward = AddCloneTemplate(data);
            ((Vector3Member)data.members["object-position-member"]).defaultValue =
                new Vector3MemberValueBase { value = new NeoVector3Value() };
            foreach (var name in new[] { "object-children-member", "object-placement-tiles-member" })
                ((ListMember)data.members[name]).defaultValue = new ArrayMemberValueBase { value = Array.Empty<string>() };
            AddSpawnCounter(data);
            data.members["object-layer-link-objects-member"].Storage = NeoMemberStorage.Save;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var grid = NeoTileGridPrimitive.ResolveForSave(client, "town-grid",
                BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var ctx = client.CreateGetterContext(NeoValueOwnership.Save);
            var schema = NeoGeneratedTypesSupport.ResolveDetachedClassPlan(client, ObjectClassId)!;
            var ids = new List<string>();
            var pendingClones = new List<NeoScriptObject>();
            bool failOnce = clear;
            client.RegisterGeneratedDetachedClassFactories(
                new Dictionary<string, Func<NeoClient, NeoDetachedValue, bool, NeoGeneratedClassValue?>>
                {
                    [ObjectClassId] = (owner, input, saved) => new StoredPlacement(owner, input, !saved),
                    ["reward-class"] = (owner, input, saved) =>
                    {
                        Assert.AreEqual("reward-class", NeoGeneratedTypesSupport.DetachedClassId(input));
                        if (dispose)
                            return new PendingReward(owner, input, !saved);
                        if (failOnce)
                        {
                            failOnce = false;
                            return new FailedReward(owner, input, !saved);
                        }
                        return new StoredReward(owner, input, !saved);
                    },
                });
            NeoScriptObject? last = null;
            client.RunTransaction(() =>
            {
                for (int i = 0; i < 3; i++)
                {
                    client.CloneValueReference("template", NeoValueOwnership.Asset, reward, ctx.allocationTracker, out var clone);
                    var local = NeoGeneratedTypesSupport.CreateDetached(schema, new NeoGeneratedTypesSupport.RuntimeConstructorField[]
                    {
                        new() { schemaKey = "Reward", memberId = reward.id, value = clone },
                        new() { schemaKey = "Counter", memberId = "spawn-counter", value = (double)(i + 1) },
                    }, ctx)!;
                    var placement = NeoPlacementEntry.FromScript(local, false, ctx);
                    Assert.That(grid.TryPlaceConstructedLayerEntry(ObjectsLayerClassId, new Vector2Int(80 + i, 90),
                        placement, false, NeoValueOwnership.Save, ctx).Ok, Is.True);
                    ids.Add(local.attachedId!);
                    pendingClones.Add(clone!);
                    last = local;
                }
                if (dispose)
                    return;
                // A generated child can request its id during initialization.
                // Binding the parent first must not create a competing child node.
                var parent = (ObjectMemberValue)client.saveValues[ids[2]];
                Assert.IsNotNull(parent.inlineFields?.pendingSnapshot);
                Assert.IsNull(pendingClones[2].privatePlacement);
                var placementView = client.OpenStoredView(parent, null)!;
                if (failOnce)
                {
                    Assert.Throws<InvalidOperationException>(() => placementView.TryReadDetached("Reward", out _));
                    Assert.IsFalse(failOnce);
                }
                Assert.IsTrue(placementView.TryReadDetached("Reward", out var child));
                var rewardView = (StoredReward)child!;
                Assert.IsNotNull(rewardView.InitialId);
                Assert.AreEqual(pendingClones[2].attachedId, rewardView.InitialId);
                var bound = placementView.BackingNode.Get<NeoMemberClass>("Reward");
                Assert.AreSame(bound, rewardView.BackingNode);
            });
            if (dispose)
            {
                var parent = (ObjectMemberValue)client.saveValues[ids[2]];
                var owner = client.OpenStoredView(parent, null)!;
                Assert.IsTrue(owner.TryReadDetached("Reward", out var child));
                Assert.IsInstanceOf<PendingReward>(child);
                Assert.IsNotNull(parent.inlineFields?.pendingSnapshot);
                client.Dispose();
                Assert.IsTrue(owner.IsDisposed);
                Assert.IsTrue(((PendingReward)child!).IsDisposed);
                Assert.IsNotNull(parent.inlineFields?.pendingSnapshot);
                Assert.IsNull(parent.inlineFields?.pendingView);
                Assert.IsFalse(parent.HasMaterializedMap);
                return;
            }
            var clones = pendingClones.Select(clone => clone.attachedId!).ToList();
            Assert.That(clones, Is.Unique);
            var row = (ObjectMemberValue)client.saveValues[ids[2]];
            Assert.That(schema.placements?.Values.Any(layout => layout.Valid), Is.True);
            Assert.That(row.inlineFields, Is.Not.Null);
            int count = row.StoredCount;
            var children = new List<string>();
            NeoClient.CollectPlacementChildIds(row, children);
            CollectionAssert.Contains(children, clones[2]);
            Assert.AreEqual(count, children.Count);
            Assert.IsTrue(client.HasFieldOrEntryPlacementParent(clones[2]));
            Assert.IsTrue(client.TryFindOwnedParent(NeoValueOwnership.Save, clones[2], out string? holder));
            Assert.AreEqual(ids[2], holder);
            Assert.AreEqual(count, row.StoredCount);
            Assert.IsFalse(row.HasMaterializedMap);
            var view = client.ResolveRegisteredGeneratedClassValue(ids[2], NeoValueOwnership.Save)!.WritableBackingNode;
            Assert.IsTrue(view.HasInstance);
            Assert.That(view.ChildValueId("Reward"), Is.EqualTo(clones[2]));
            Assert.That(last!["Reward"], Is.EqualTo(clones[2]));
            Assert.IsTrue(last.ContainsKey("Counter"));
            NeoValueNode? held = null;
            var record = (IDictionary<string, object?>)NSGetterEvaluator.ReadReference(ids[2], false, ref held,
                client.CreateGetterContext(NeoValueOwnership.Save))!;
            Assert.AreEqual(clones[2], record["Reward"]);
            Assert.IsTrue(record.ContainsKey("Children"));
            Assert.IsFalse(record.TryGetValue("Missing", out _));
            Assert.IsFalse(last.TryGetValue("Missing", out _));
            Assert.AreEqual(count, row.StoredCount);
            Assert.IsFalse(row.HasMaterializedMap);
            Assert.IsTrue(last.ContainsKey("PlacementTiles"));
            Assert.IsNull(row.StoredFieldId("PlacementTiles", expand: false));
            if (clear)
            {
                var before = client.saveValues.Keys.ToArray();
                var link = WritableObjectLink(client, "objects-link");
                new NeoLayerQuery(client, link, false, true, ctx).Clear();
                foreach (string removed in ids.Concat(clones).Concat(children))
                    Assert.IsFalse(client.saveValues.ContainsKey(removed), removed);
                CollectionAssert.IsSubsetOf(client.saveValues.Keys, before.Concat(data.values.Keys));
                Assert.IsEmpty(client.pendingFields);
                Assert.IsFalse(row.HasMaterializedMap);
                Assert.IsNull(row.StoredFieldId("PlacementTiles", expand: false));
                return;
            }
            Assert.AreEqual(count, row.Materialized!.Count);
            Assert.IsNull(row.inlineFields!.childId);
            Assert.IsFalse(row.Materialized.ContainsKey("Children"));
            Assert.IsNotNull(view.ChildValueId("Children"));
            Assert.AreEqual(count + 1, row.Materialized.Count);
            Assert.IsFalse(row.Materialized.ContainsKey("PlacementTiles"));
            // A host editing the script dictionary must not mutate Save.
            record["Counter"] = "temporary";
            Assert.AreEqual("temporary", record["Counter"]);
            Assert.AreNotEqual("temporary", row.StoredFieldId("Counter"));
            grid.LookupCache.Primitive.ForgetPlacementGraph();
            var save = client.SerializeSaveData();
            Assert.That(grid.LookupCache.DependsOn(row.value!["PlacementTiles"]), Is.True);
            Assert.That(grid.LookupCache.DependsOn(row.value!["Children"]), Is.True);
            using var reload = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: save);
            for (int i = 0; i < ids.Count; i++)
            {
                var placed = (ObjectMemberValue)reload.ResolveValueRow(ids[i])!;
                Assert.That(placed.value!["Reward"], Is.EqualTo(clones[i]));
                Assert.That(((NumberMemberValue)reload.ResolveClassChildRow(placed, "Counter")!).value, Is.EqualTo(i + 1));
                var copy = (ObjectMemberValue)reload.ResolveValueRow(clones[i])!;
                Assert.That(((NumberMemberValue)reload.ResolveClassChildRow(copy, "Count")!).value, Is.EqualTo(5));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LocalCloneMaterializesWithItsFirstOwner(bool readBeforeSpawn)
        {
            var data = BuildClassBackedTileGridProjectData();
            AddPlacementResultSchema(data);
            var reward = AddCloneTemplate(data);
            data.members["art"] = new SpriteMember
            {
                id = "art",
                name = "Art",
                kind = MemberKind.Sprite,
                Requirement = NeoMemberRequirementKind.Optional,
                defaultValue = new SpriteMemberValueBase(),
            };
            data.classes[ObjectClassId].schema["Art"] = "art";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var ctx = new NSGetterEvaluator.Context(client, null, null, valueOwnership: NeoValueOwnership.Session);
            Assert.IsNull(client.CloneValueReference("template", NeoValueOwnership.Asset, reward, ctx.allocationTracker, out var clone));
            Assert.IsNotNull(clone);
            Assert.IsNull(clone!.attachedId);
            if (readBeforeSpawn)
            {
                Assert.AreEqual(5, ReadField(clone, ctx, "Count"));
                Assert.AreEqual(NeoValueOwnership.Session, NSGetterEvaluator.FindRowOwnershipByReference(clone, ctx));

                Assert.IsNull(client.CloneValueReference("template", NeoValueOwnership.Asset, reward, ctx.allocationTracker, out var other));
                var view = NeoGeneratedTypesSupport.ReadNSPropertyClass<NeoMemberClass>(client, other, true, true,
                    null, (_, node) => node, (_, _, _) => throw new AssertionException("Clone needs a row-backed view."));
                Assert.IsNotNull(other!.attachedId);
                Assert.AreEqual(NeoValueOwnership.Session, view!.ownership);
                Assert.AreEqual(other.attachedId, view.value!.id);
                Assert.AreNotEqual(clone.attachedId, other.attachedId);
                return;
            }

            var layout = NeoGeneratedTypesSupport.ResolveDetachedClassPlan(client, ObjectClassId)!;
            var local = NeoGeneratedTypesSupport.CreateDetached(layout, new NeoGeneratedTypesSupport.RuntimeConstructorField[]
            {
                new() { schemaKey = "Reward", memberId = reward.id, value = clone },
                new() { schemaKey = "Art", memberId = "art", value = null },
            }, ctx)!;
            var link = WritableObjectLink(client, "objects-link");
            var list = (NeoMemberListWritable)link.WritableBackingNode.Get<NeoMemberList>("Objects");
            var abandoned = new NeoWritePlan(client);
            NeoGeneratedTypesSupport.StageLocalPlacement(local, abandoned, list, (80, 90), ctx);
            Assert.IsNull(clone.attachedId);
            Assert.IsNull(local.attachedId);

            int publications = 0;
            client.OnWritableValuesPublished += (_, plan) =>
            {
                publications++;
                Assert.AreEqual(plan.Version, plan.FreshPlacementVersion);
            };
            Assert.IsTrue(NeoLayerLinkRuntime.TryInvoke(NeoLayerLinkRuntime.TrySpawnId, link,
                new object?[] { new Vector2Int(80, 90), local }, ctx, out _));
            Assert.AreEqual(1, publications);
            Assert.AreEqual(NeoValueOwnership.Save, NSGetterEvaluator.FindRowOwnershipByReference(clone, ctx));
            Assert.IsFalse(client.HasWritableValue(NeoValueOwnership.Session, clone.attachedId!));
            var row = (ObjectMemberValue)client.ResolveValueRow(local.attachedId!)!;
            Assert.AreEqual(clone.attachedId, row.value!["Reward"]);
            Assert.AreEqual(5, ReadField(clone, ctx, "Count"));
            Assert.AreEqual(5, ReadField(local, ctx, "Reward", "Count"));
            string saved = client.SerializeSaveData();
            using var reload = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            var restored = (ObjectMemberValue)reload.ResolveValueRow(clone.attachedId!)!;
            Assert.AreEqual(5, ((NumberMemberValue)reload.ResolveClassChildRow(restored, "Count")!).value);
        }

        [Test]
        public void LocalSpawnKeepsSessionPositionAndItsHeight()
        {
            var data = BuildClassBackedTileGridProjectData();
            AddPlacementResultSchema(data);
            var position = (Vector3Member)data.members["object-position-member"];
            position.DeclaredStorage = NeoMemberStorage.Session;
            position.defaultValue = new Vector3MemberValueBase { value = new NeoVector3Value { z = 7 } };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var ctx = new NSGetterEvaluator.Context(client, null, null, valueOwnership: NeoValueOwnership.Session);
            var layout = NeoGeneratedTypesSupport.ResolveDetachedClassPlan(client, ObjectClassId)!;
            var local = new NeoScriptObject(client, layout, ctx.allocationTracker);
            var link = WritableObjectLink(client, "objects-link");

            Assert.IsTrue(NeoLayerLinkRuntime.TryInvoke(NeoLayerLinkRuntime.TrySpawnId, link,
                new object?[] { new Vector2Int(80, 90), local }, ctx, out _));

            var root = (ObjectMemberValue)client.ResolveValueRow(local.attachedId!)!;
            string id = root.value!["Position"];
            Assert.IsTrue(client.HasWritableValue(NeoValueOwnership.Session, id));
            Assert.IsFalse(client.HasWritableValue(NeoValueOwnership.Save, id));
            Assert.AreEqual(80d, ReadField(local, ctx, "Position", "x"));
            Assert.AreEqual(7d, ReadField(local, ctx, "Position", "z"));
        }

        [Test]
        public void LocalSpawnAttachesOnlyOnSuccessAndPublishesDirectlyToSave()
        {
            var data = BuildClassBackedTileGridProjectData();
            AddPlacementResultSchema(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var ctx = new NSGetterEvaluator.Context(client, null, null, valueOwnership: NeoValueOwnership.Session);
            var layout = NeoGeneratedTypesSupport.ResolveDetachedClassPlan(client, ObjectClassId)!;
            Assert.IsTrue(layout.directPlacement);
            var local = new NeoScriptObject(client, layout, ctx.allocationTracker);
            var link = WritableObjectLink(client, "objects-link");
            var abandoned = new NeoWritePlan(client);
            var list = (NeoMemberListWritable)link.WritableBackingNode.Get<NeoMemberList>("Objects");
            string tentative = NeoGeneratedTypesSupport.StageLocalPlacement(local, abandoned, list, (80, 90), ctx);
            Assert.IsFalse(client.HasWritableValue(NeoValueOwnership.Session, tentative));
            Assert.IsFalse(client.HasWritableValue(NeoValueOwnership.Save, tentative));
            Assert.IsNull(local.attachedId);

            var removed = new HashSet<string>();
            client.OnWritableValuesPublished += (_, plan) =>
            {
                foreach (var row in plan.Rows)
                    if (row.Key.ownership == NeoValueOwnership.Session && row.Value is null)
                        removed.Add(row.Key.id);
            };
            Assert.IsTrue(NeoLayerLinkRuntime.TryInvoke(NeoLayerLinkRuntime.TrySpawnId, link,
                new object?[] { new Vector2Int(80, 90), local }, ctx, out _));
            Assert.IsNotNull(local.attachedId);
            Assert.IsEmpty(removed);
            Assert.AreEqual(NeoValueOwnership.Save, NSGetterEvaluator.FindRowOwnershipByReference(local, ctx));
            Assert.AreEqual(80d, ReadField(local, ctx, "Position", "x"));
            Assert.That(client.SerializeSaveData(), Does.Contain(local.attachedId));
        }

        [Test]
        public void FreshScriptEntryCanMoveWithoutCreatingANativeView()
        {
            var data = BuildClassBackedTileGridProjectData();
            AddPlacementResultSchema(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var ctx = new NSGetterEvaluator.Context(client, null, null, valueOwnership: NeoValueOwnership.Session);
            string id = client.CloneValueReference("shop-object");
            ctx.allocationTracker.RegisterSessionRoot(client, id);
            var local = NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), ctx);
            var entry = NeoPlacementEntry.FromScript(local, false, ctx);
            Assert.IsNull(entry.View);
            var link = WritableObjectLink(client, "objects-link");
            Assert.IsTrue(NeoLayerLinkRuntime.TryInvoke(NeoLayerLinkRuntime.TrySpawnId, link,
                new object?[] { new Vector2Int(80, 90), local }, ctx, out _));
            Assert.AreEqual(NeoValueOwnership.Save, NSGetterEvaluator.FindRowOwnershipByReference(local, ctx));
            Assert.AreEqual(80d, ReadField(local, ctx, "Position", "x"));
            Assert.IsFalse(client.TryGetGeneratedClassValue(NeoGeneratedTypesSupport.UnplacedClassMemberId(entry.ClassId!),
                id, NeoValueOwnership.Session, out _));
        }

        [TestCase("shared")]
        [TestCase("private")]
        [TestCase("retired")]
        [TestCase("cross")]
        [TestCase("foreign")]
        public void SpawnKeepsScriptLocalsWritableAfterSessionAdoption(string contextKind)
        {
            var data = BuildClassBackedTileGridProjectData();
            AddPlacementResultSchema(data);
            AddSpawnCounter(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            var entry = ClonePlacementObject(client);
            string id = entry.valueId!;
            var ctx = contextKind is "private" or "foreign" ? new NSGetterEvaluator.Context(client, null, null, valueOwnership: NeoValueOwnership.Session)
                : client.CreateGetterContext(NeoValueOwnership.Session);
            var local = NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), ctx);
            Assert.AreEqual(NeoValueOwnership.Session, NSGetterEvaluator.FindRowOwnershipByReference(local, ctx));
            var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid");
            var occupied = grid.BuildObjectLayerRecords(ObjectsLayerClassId, null)[0].Cell;
            var link = WritableObjectLink(client, "objects-link");
            Assert.IsFalse(link.TrySpawn(occupied, entry).Ok);
            Assert.AreEqual(NeoValueOwnership.Session, NSGetterEvaluator.FindRowOwnershipByReference(local, ctx));
            if (contextKind == "retired")
            {
                typeof(NeoClient).GetMethod("InvalidateSharedEvaluationContext",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(client, null);
                _ = client.CreateGetterContext(NeoValueOwnership.Session);
            }
            var originContext = ctx;
            if (contextKind == "foreign")
                ctx = new NSGetterEvaluator.Context(client, null, null);
            Assert.IsTrue(NeoLayerLinkRuntime.TryInvoke(NeoLayerLinkRuntime.TrySpawnId, link,
                new object?[] { new Vector2Int(80, 90), local }, ctx, out _));
            // The script reads the spawn's own write through the record it
            // held, including when a commit replaced the shared context.
            Assert.AreEqual(80d, ReadField(local, originContext, "Position", "x"));
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, id, out ObjectMemberValue? placed));
            Assert.IsFalse(client.HasWritableValue(NeoValueOwnership.Session, id));
            Assert.That(grid.BuildObjectLayerRecords(ObjectsLayerClassId, null).Any(row => row.InstanceId == id), Is.True);
            if (contextKind == "cross")
                ctx = new NSGetterEvaluator.Context(client, null, null);
            Assert.AreEqual(NeoValueOwnership.Save, NSGetterEvaluator.FindRowOwnershipByReference(local, ctx));
            if (contextKind == "foreign")
                ctx = originContext;
            Assert.AreEqual(0d, ReadField(local, ctx, "Counter"));
            WriteSpawnCounter(client, ctx, local!, WritabilityKind.Session);
            placed = (ObjectMemberValue)client.ResolveValueRow(id)!;
            Assert.AreEqual(17, ((NumberMemberValue)client.ResolveClassChildRow(placed, "Counter")!).value);
            Assert.That(client.SerializeSaveData(), Does.Contain(id));
        }

        [Test]
        public void PrivateContextObservesNullAndClassChangesAfterNativeWrites()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildClassBackedTileGridProjectData());
            var ctx = new NSGetterEvaluator.Context(client, null, null, valueOwnership: NeoValueOwnership.Session);
            object? Replace(string classId, bool empty = false)
            {
                var plan = new NeoWritePlan(client);
                plan.Set(NeoValueOwnership.Session, new ObjectMemberValue
                {
                    id = "local-record",
                    classId = classId,
                    value = empty ? null : new(),
                });
                plan.Commit();
                return NSGetterEvaluator.EvaluatePointer(Reference("local-record"), new NeoScriptScope(0), ctx);
            }
            Assert.IsNotNull(Replace(ObjectClassId));
            Assert.IsNull(Replace(ObjectClassId, empty: true));
            Assert.IsNotNull(Replace(ObjectClassId));
            Assert.AreEqual(ObjectsLayerClassId, NSGetterEvaluator.FindRowReference(Replace(ObjectsLayerClassId), ctx)?.classId);
        }

        // #606: a placement commit inside a script can open the context that
        // crosses the shared row cache's bound, and that context enrolls the
        // script's record. The script must still find the record's row.
        [Test]
        public void ScriptLocalKeepsItsRowWhenANestedContextBoundsTheRowCache()
        {
            var data = BuildClassBackedTileGridProjectData();
            string[] fillers = AddRowCacheFillers(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            string id = ClonePlacementObject(client).valueId!;
            var script = client.CreateGetterContext(NeoValueOwnership.Session);
            var local = NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), script);
            ReadRowCacheFillers(script, fillers);

            var nested = client.CreateGetterContext(NeoValueOwnership.Session);
            NSGetterEvaluator.TrackPlacementAlias(local, nested);

            Assert.AreEqual(id, NSGetterEvaluator.FindRowReference(local, script)?.valueId);
            Assert.AreSame(script.rowUnwrapCache, nested.rowUnwrapCache);
            Assert.AreEqual(0, nested.rowUnwrapCache.Count);
        }

        // The bound keeps a record's aliases, so a write after it still
        // reaches a record the script read before it: the spawn's promotion
        // retargets it to Save, and a later read finds the same row.
        [Test]
        public void ScriptLocalFollowsItsRowThroughASpawnAfterTheRowCacheIsBounded()
        {
            var data = BuildClassBackedTileGridProjectData();
            AddPlacementResultSchema(data);
            AddSpawnCounter(data);
            string[] fillers = AddRowCacheFillers(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            string id = ClonePlacementObject(client).valueId!;
            var script = client.CreateGetterContext(NeoValueOwnership.Session);
            var local = NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), script)!;
            // Builds the alias index the spawn's promotion walks.
            Assert.IsNotNull(script.rowAliases);
            BoundRowCache(client, script, fillers);

            var link = WritableObjectLink(client, "objects-link");
            Assert.IsTrue(NeoLayerLinkRuntime.TryInvoke(NeoLayerLinkRuntime.TrySpawnId, link,
                new object?[] { new Vector2Int(80, 90), local }, script, out _));
            Assert.AreEqual(NeoValueOwnership.Save, NSGetterEvaluator.FindRowOwnershipByReference(local, script));
            WriteSpawnCounter(client, script, local, WritabilityKind.Session);

            var again = NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), script);
            Assert.AreEqual(17d, ReadField(local, script, "Counter"));
            Assert.AreEqual(17d, ReadField(again, script, "Counter"));
            Assert.AreSame(again, NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), script));
        }

        // The bound forgets each row's unwrap memo with its cache entry. A
        // memo that outlived it would hand a read after the row's eviction
        // a record the eviction already dropped from the reverse index.
        [Test]
        public void RowReadAfterTheRowCacheIsBoundedStaysEvictable()
        {
            var data = BuildClassBackedTileGridProjectData();
            string[] fillers = AddRowCacheFillers(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RegisterGeneratedClassFactories(BuildClassBackedReadOnlyFactories(), BuildClassBackedWritableFactories());
            string id = ClonePlacementObject(client).valueId!;
            var script = client.CreateGetterContext(NeoValueOwnership.Session);
            _ = NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), script);
            BoundRowCache(client, script, fillers);

            _ = NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), script);
            NSGetterEvaluator.EvictCachedRow(script, NeoValueOwnership.Session, id);
            var reread = NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), script);

            Assert.AreEqual(id, NSGetterEvaluator.FindRowReference(reread, script)?.valueId);
        }

        // One more row than the shared row cache holds, each a structured
        // value an unwrap caches.
        private static string[] AddRowCacheFillers(ProjectData data)
        {
            var ids = new string[NeoClient.SharedRowCacheLimit + 1];
            for (int i = 0; i < ids.Length; i++)
            {
                string id = $"row-cache-filler-{i}";
                data.values[id] = new Vector2MemberValue { id = id, value = new NeoVector2Value { x = i } };
                ids[i] = id;
            }
            return ids;
        }

        private static void ReadRowCacheFillers(NSGetterEvaluator.Context ctx, string[] fillers)
        {
            foreach (string id in fillers)
                NSGetterEvaluator.EvaluatePointer(Reference(id), new NeoScriptScope(0), ctx);
        }

        private static void BoundRowCache(NeoClient client, NSGetterEvaluator.Context script, string[] fillers)
        {
            ReadRowCacheFillers(script, fillers);
            Assert.That(script.rowUnwrapCache.Count, Is.GreaterThan(NeoClient.SharedRowCacheLimit));
            _ = client.CreateGetterContext(NeoValueOwnership.Session);
            Assert.AreEqual(0, script.rowUnwrapCache.Count);
        }

        private static void AddSpawnCounter(ProjectData data)
        {
            data.members["spawn-counter"] = new IntMember
            {
                id = "spawn-counter",
                kind = MemberKind.Int,
                name = "Counter",
                Storage = NeoMemberStorage.Inherit,
                defaultValue = new NumberMemberValueBase { value = 0 },
            };
            data.classes[ObjectClassId].schema["Counter"] = "spawn-counter";
        }

        // Reads local.key1.key2… the way a script's member access does.
        internal static object? ReadField(object? local, NSGetterEvaluator.Context ctx, params string[] path)
        {
            Pointer pointer = new VariablePointer { type = PointerKind.Variable, variableId = "local" };
            foreach (string key in path)
            {
                pointer = new KeyOfPointer
                {
                    type = PointerKind.KeyOf,
                    keyOf = new KeyOf
                    {
                        pointer = pointer,
                        key = new ValuePointer
                        {
                            type = PointerKind.Value,
                            value = new Value
                            {
                                typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                                value = key,
                            }
                        },
                    },
                };
            }
            var scope = new NeoScriptScope(1);
            scope.SetLocal("local", local);
            return NSGetterEvaluator.EvaluatePointer(pointer, scope, ctx);
        }

        [Test]
        public void AuthoredOccurrenceUsesDeclaredSaveFieldStorage()
        {
            var data = BuildClassBackedTileGridProjectData();
            data.members["spawn-counter"] = new IntMember
            {
                id = "spawn-counter",
                kind = MemberKind.Int,
                name = "Counter",
                Storage = NeoMemberStorage.Save,
                defaultValue = new NumberMemberValueBase { value = 0 },
            };
            data.classes["occurrence-class"] = new NeoSchemaClass
            {
                id = "occurrence-class",
                name = "Occurrence",
                allowedStorage = NeoMemberStorage.Immutable,
                schema = new Dictionary<string, string> { ["Counter"] = "spawn-counter" },
            };
            data.values["occurrence"] = new ObjectMemberValue
            {
                id = "occurrence",
                classId = "occurrence-class",
                value = new Dictionary<string, string>(),
            };
            data.members["occurrence-member"] = new ClassMember
            {
                id = "occurrence-member",
                name = "Occurrence",
                kind = MemberKind.Class,
                DeclaredClassId = "occurrence-class",
                Storage = NeoMemberStorage.Immutable,
            };
            data.classes["root-class"].schema["Occurrence"] = "occurrence-member";
            ((ObjectMemberValue)data.values["root-assets-value"]).value!["Occurrence"] = "occurrence";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var ctx = client.CreateGetterContext(NeoValueOwnership.Asset);
            object local = NSGetterEvaluator.EvaluatePointer(Reference("occurrence"), new NeoScriptScope(0), ctx)!;
            Assert.AreEqual(NeoValueOwnership.Asset, NSGetterEvaluator.FindRowOwnershipByReference(local, ctx));
            WriteSpawnCounter(client, ctx, local, WritabilityKind.Runtime);
            var row = (ObjectMemberValue)client.ResolveValueRow("occurrence")!;
            var field = client.ResolveClassChildRow(row, "Counter")!;
            Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, field.id, out NumberMemberValue? saved));
            Assert.AreEqual(17, saved!.value);
        }

        private static void WriteSpawnCounter(NeoClient client, NSGetterEvaluator.Context ctx, object local, string writability)
        {
            var integer = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            var action = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[] { new AssignInstruction
                {
                    type = InstructionKind.Assign, operatorValue = "=",
                    target = new WriteTarget
                    {
                        writability = writability, typeInfo = integer,
                        pointer = new KeyOfPointer
                        {
                            type = PointerKind.KeyOf,
                            keyOf = new KeyOf
                            {
                                pointer = new VariablePointer { type = PointerKind.Variable, variableId = "local" },
                                key = new ValuePointer { type = PointerKind.Value, value = new Value
                                {
                                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true }, value = "Counter",
                                } },
                            },
                        },
                    },
                    pointer = new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = integer, value = 17 } },
                } },
            };
            NeoScriptExecutor.Execute(client, action, new Dictionary<string, object?> { ["local"] = local }, ctx);
        }
    }
}
