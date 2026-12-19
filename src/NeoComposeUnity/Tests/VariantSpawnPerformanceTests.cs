// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Variant swaps, variant construction and spawns on a populated world:
    /// a saved field of crops, each a placed object with a sprite child and
    /// stage variants that author Initialize, Apply, Overrides and
    /// ChildOverrides. The export is the CLI source fixture's, written by
    /// <c>writeSourceParityExport</c> from
    /// <c>variant-spawn-performance-source.json</c>.
    /// </summary>
    public class VariantSpawnPerformanceTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";
        private const int Crops = 64;
        private const int PerSample = 10;
        private const int Samples = 9;

        public static IEnumerable<string> Returns()
        {
            foreach (JProperty testCase in Fixture()["returns"]!.Children<JProperty>())
                yield return testCase.Name;
        }

        [TestCaseSource(nameof(Returns))]
        public void ProbeReturns(string probe)
        {
            using NeoClient client = Client();

            Assert.AreEqual(Fixture()["returns"]![probe]!.ToObject<object>(), InvokeProbe(client, probe));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HeldSpriteReadsTheNewOverrideAfterAVariantSwap(bool pin)
        {
            using NeoClient client = Client();
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var grown = client.variants.Values.Single(variant => variant.name == "Grown");
            var crop = NeoVariantSupport.InitializeNode(client, sprout.classId, sprout);
            var sprite = (NeoMemberClassWritable)crop.Get<NeoMemberList>("Children").Single();
            var pivot = sprite.Get<NeoMemberVector2Writable>("Pivot");
            if (pin)
                pivot.Set(new UnityEngine.Vector2(2, 1));
            Assert.That(pivot.value!.value!.y, Is.EqualTo(pin ? 1f : 0f));

            NeoVariantSupport.ApplyToNode(client, grown, crop, crop.ownership);

            Assert.IsFalse(sprite.isDisposed);
            var current = sprite.Get<NeoMemberVector2Writable>("Pivot");
            Assert.IsFalse(current.isDisposed);
            Assert.AreSame(client.ResolveValueRow(current.value!.id), current.value);
            Assert.That(current.value.value!.y, Is.EqualTo(0.125f));
        }

        [Test]
        public void NewVariantStillValidatesWorldObjectsInsideOrdinaryFields()
        {
            var data = NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "variant-spawn-performance-export.json")));
            // Crop.Data is a nested default, outside the crop's own geometry.
            // Give it the tile contract without the required Cell.
            data.classes.Values.Single(type => type.name == "Growth").system = JObject.FromObject(new
            {
                worldKind = "tile"
            });
            using var client = Client(data);
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            int originals = client.sessionValues.Count;
            var error = Assert.Throws<NeoPlacementValidationException>(() => NeoVariantSupport.TryInitializeRow(client, sprout, null, null));
            Assert.AreEqual("tile-cell-invalid", error!.ErrorCode);
            Assert.AreEqual(originals, client.sessionValues.Count);
        }

        [Test]
        public void FirstScriptVariantInstallsItsOwnSessionRow()
        {
            using var client = Client();
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            long revision = client.WriteRevision;
            client.EnterScriptWrites();
            try
            {
                var row = NeoVariantSupport.TryInitializeRow(client, sprout, null, null)!;
                Assert.AreSame(row, client.sessionValues[row.id]);
                Assert.AreEqual(revision, client.WriteRevision);
                Assert.IsTrue(client.TryGetVirtualClassChildValueId(row.id, "Shade", out var id));
                Assert.AreEqual(0, ((NumberMemberValue)client.ResolveValueRow(id!)!).value);
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [Test]
        public void PromotingAScriptVariantEvictsTheSessionViewOfItsDefault()
        {
            using var client = Client();
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var ctx = client.CreateGetterContext(NeoValueOwnership.Session);
            client.EnterScriptWrites();
            try
            {
                var row = NeoVariantSupport.TryInitializeRow(client, sprout, null, null)!;
                Assert.IsTrue(client.TryGetVirtualClassChildValueId(row.id, "Data", out var id));
                var field = client.ResolveValueRow(id!)!;
                var key = new NSGetterEvaluator.RowKey(NeoValueOwnership.Session, id!);
                NSGetterEvaluator.UnwrapRow(field, ctx, NeoValueOwnership.Session);
                Assert.IsTrue(ctx.rowUnwrapCache.ContainsKey(key));

                Assert.AreEqual(row.id, client.ImportValueReference(NeoValueOwnership.Save, row.id));
                Assert.IsFalse(ctx.rowUnwrapCache.ContainsKey(key));
                Assert.IsTrue(client.TryGetValue(NeoValueOwnership.Save, id!, out MemberValue? promoted));
                Assert.AreSame(field, promoted);
                var view = NSGetterEvaluator.UnwrapRow(promoted!, ctx, NeoValueOwnership.Save);
                Assert.AreEqual(NeoValueOwnership.Save, NSGetterEvaluator.FindRowReference(view, ctx)?.ownership);
            }
            finally
            {
                client.ExitScriptWrites();
            }
        }

        [TestCase("publish")]
        [TestCase("capture")]
        [TestCase("reject")]
        public void FirstScalarOverrideTracksTheLatestPendingValue(string path)
        {
            using var client = Client();
            InvokeProbe(client, "Setup", 1);
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var crop = client.saveValues.Values.Single(row => row.instanceVariantId == sprout.id);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(crop.id, "Shade", out var id));
            var node = client.ValueNode(id!)!;
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, crop.id, "test-shade", NeoValueOwnership.Save);
            client.RunTransaction(() =>
            {
                client.EnterScriptWrites();
                try
                {
                    for (int value = 1; value <= 2; value++)
                    {
                        var next = new NumberMemberValue { id = id!, value = value };
                        if (value == 1)
                            Assert.IsTrue(client.TryPinScalar(node, crop.id, next));
                        else
                            Assert.IsTrue(client.TryWriteLeaf(NeoValueOwnership.Save, next,
                                client.members[client.classes[sprout.classId].schema["Shade"]], "value", node));
                        Assert.IsNull(client.FindMemoizedGetter(key));
                        var prior = client.BeginGetterReadCapture();
                        var read = (NumberMemberValue)client.ResolveValueRow(id!)!;
                        client.MemoizeGetter(key, read.value, null, client.EndGetterReadCapture(prior));
                        Assert.AreSame(next, read);
                        Assert.AreEqual(value, client.FindMemoizedGetter(key)?.ReadScalar());
                        Assert.IsFalse(client.saveValues.ContainsKey(id!));
                    }
                    if (path == "reject")
                    {
                        client.PendingScriptWrites!.Plan.Set(NeoValueOwnership.Session, new ObjectMemberValue
                        {
                            id = "bad-variant",
                            classId = sprout.classId,
                            value = new(),
                            instanceVariantId = "missing-variant"
                        });
                        Assert.Catch<System.Exception>(() => client.CommitScriptWrites());
                        Assert.IsNull(client.FindMemoizedGetter(key));
                        Assert.IsFalse(client.saveValues.ContainsKey(id!));
                        return;
                    }
                    if (path == "capture")
                    {
                        var prior = client.BeginGetterReadCapture();
                        client.CommitScriptWrites();
                        client.RecycleGetterCapture(client.EndGetterReadCapture(prior));
                    }
                }
                finally
                {
                    client.ExitScriptWrites();
                }
            });
            Assert.AreEqual(path == "reject" ? 0 : 2, ((NumberMemberValue)client.ResolveValueRow(id!)!).value);
        }

        [Test]
        public void UnobservedSparseFieldNeedsNoNodeBeforeItsFirstOverride()
        {
            using var client = Client();
            InvokeProbe(client, "Setup", 1);
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var crop = client.saveValues.Values.Single(row => row.instanceVariantId == sprout.id);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(crop.id, "Shade", out var id));
            const NeoValueOwnership owner = NeoValueOwnership.Save;
            NeoValueNode? node = null;
            Assert.IsNull(client.ExistingValueNode(id!));
            Assert.AreEqual(0, ((NumberMemberValue)client.ReadScriptRow(owner, id!, ref node)!).value);
            Assert.IsNull(node);
            var context = new NSGetterEvaluator.Context(client, null, null);
            var scope = new NeoScriptScope();
            var field = new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                memberId = client.classes[sprout.classId].schema["Shade"],
                keyOf = new KeyOf
                {
                    pointer = new ReferencePointer { type = PointerKind.Reference, valueId = crop.id },
                    key = new ValuePointer
                    {
                        type = PointerKind.Value,
                        value = new Value
                        {
                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                            value = new JValue("Shade"),
                        },
                    },
                },
            };
            object? ReadShade() => NSGetterEvaluator.EvaluatePointer(field, scope, context);
            Assert.AreEqual(0d, ReadShade());
            Assert.AreEqual(0d, ReadShade());
            Assert.IsNull(client.ExistingValueNode(id!));
            var next = new NumberMemberValue { id = id!, value = 7 };
            client.RunTransaction(() =>
            {
                client.EnterScriptWrites();
                try
                {
                    Assert.IsTrue(client.TryPinScalar(null, crop.id, next));
                    Assert.AreSame(next, client.ReadScriptRow(owner, id!, ref node));
                    Assert.IsNull(node);
                    Assert.AreEqual(7d, ReadShade());
                    Assert.IsFalse(client.saveValues.ContainsKey(id!));
                }
                finally
                {
                    client.ExitScriptWrites();
                }
            });
            Assert.AreSame(next, client.saveValues[id!]);
            Assert.AreEqual(7d, ReadShade());
            Assert.AreSame(next, client.ReadScriptRow(owner, id!, ref node));
            Assert.IsNotNull(node);
        }

        [TestCase("plain")]
        [TestCase("observer")]
        [TestCase("metadata")]
        [TestCase("late-observer")]
        public void CopiedBooleanUsesTheReplacementPathWhenRequired(string mode)
        {
            using var client = Client();
            const NeoValueOwnership owner = NeoValueOwnership.Session;
            var previous = new BoolMemberValue { id = "flag", sourceValueId = "source-flag", value = true };
            if (mode == "metadata")
                previous.copiedChangeListeners = new();
            client.SetWritableValue(owner, previous);
            var member = new BoolMember { id = "test-flag", kind = MemberKind.Bool };
            var next = new BoolMemberValue { id = previous.id, value = false };
            int publications = 0;
            if (mode == "observer")
                client.OnWritableValuesPublished += (_, _) => publications++;
            client.EnterScriptWrites();
            try
            {
                bool accepted = client.TryWriteLeaf(owner, next, member, "value");
                Assert.AreEqual(mode is "plain" or "late-observer", accepted);
                Assert.AreSame(previous, client.sessionValues[previous.id]);
                if (mode == "late-observer")
                    client.OnWritableValuesPublished += (_, _) => publications++;
            }
            finally
            {
                client.ExitScriptWrites();
            }
            Assert.AreEqual(mode == "late-observer" ? 1 : 0, publications);
            Assert.AreSame(mode is "plain" or "late-observer" ? next : previous, client.sessionValues[previous.id]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CopiedScalarAssignmentKeepsItsSlotAndNotifiesObservers(bool observePlan)
        {
            using var client = Client();
            InvokeProbe(client, "Setup", 1);
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var crop = client.saveValues.Values.Single(row => row.instanceVariantId == sprout.id);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(crop.id, "Data", out var data));
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(data!, "DaysGrown", out var days));
            const NeoValueOwnership owner = NeoValueOwnership.Save;
            var source = new NumberMemberValue { id = days!, value = 3, mapKey = "days", sourceValueId = "template" };
            client.SetWritableValue(owner, source);
            using var view = new NeoMemberClassWritable(client, client.classes[sprout.classId].schema["Data"], data!, owner);
            int changes = 0;
            int plans = 0;
            view.OnChanged += _ => changes++;
            if (observePlan)
                client.OnWritableValuesPublished += (_, _) => plans++;
            view.SetSerializedValue("DaysGrown", NeoValueWritePayload.FromValue(4));
            var next = (NumberMemberValue)client.saveValues[days!];
            Assert.AreEqual(4, next.value);
            Assert.AreEqual("days", next.mapKey);
            Assert.IsNull(next.sourceValueId);
            Assert.AreEqual(3, source.value);
            Assert.AreEqual("template", source.sourceValueId);
            Assert.AreEqual(1, changes);
            Assert.AreEqual(observePlan ? 1 : 0, plans);
        }

        [Test]
        public void SparseBooleanAndCopiedNumberShareOneScriptPublication()
        {
            using var client = Client();
            InvokeProbe(client, "Setup", 1);
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var crop = client.saveValues.Values.Single(row => row.instanceVariantId == sprout.id);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(crop.id, "Data", out var data));
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(data!, "Planted", out var planted));
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(data!, "DaysGrown", out var days));
            var fields = client.classes.Values.Single(c => c.name == "Growth").schema;
            const NeoValueOwnership owner = NeoValueOwnership.Save;
            var original = new NumberMemberValue { id = days!, value = 3, sourceValueId = "seed-days" };
            client.SetWritableValue(owner, original);
            Assert.IsNull(client.ExistingValueNode(planted!));
            var context = new NSGetterEvaluator.Context(client, null, null);
            long before = client.WriteRevision;
            client.RunTransaction(() =>
            {
                client.EnterScriptWrites();
                try
                {
                    NeoScriptExecutor.WriteConstructedClassMember(client, data!, "Planted",
                        client.members[fields["Planted"]], owner, false, context);
                    Assert.IsNull(client.ExistingValueNode(planted!));
                    NeoScriptExecutor.WriteConstructedClassMember(client, data!, "DaysGrown",
                        client.members[fields["DaysGrown"]], owner, 4d, context);
                    Assert.AreEqual(false, ((BoolMemberValue)client.ResolveValueRow(planted!)!).value);
                    Assert.AreEqual(4, ((NumberMemberValue)client.ResolveValueRow(days!)!).value);
                    Assert.AreSame(original, client.saveValues[days!]);
                    Assert.IsFalse(client.saveValues.ContainsKey(planted!));
                    Assert.AreEqual(before, client.WriteRevision);
                }
                finally
                {
                    client.ExitScriptWrites();
                }
            });
            Assert.AreEqual(before + 1, client.WriteRevision);
            Assert.AreEqual(false, ((BoolMemberValue)client.saveValues[planted!]).value);
            Assert.AreEqual(4, ((NumberMemberValue)client.saveValues[days!]).value);
            Assert.IsNull(client.saveValues[days!].sourceValueId);
            Assert.AreEqual("seed-days", original.sourceValueId);
        }

        [Test]
        public void CapturedPublicationPinsANestedVariantField()
        {
            using var client = Client();
            InvokeProbe(client, "Setup", 1);
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var crop = client.saveValues.Values.Single(row => row.instanceVariantId == sprout.id);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(crop.id, "Data", out var data));
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(data!, "DaysGrown", out var days));
            var node = client.ValueNode(days!)!;
            client.RunTransaction(() =>
            {
                client.EnterScriptWrites();
                try
                {
                    var next = new NumberMemberValue { id = days!, value = 7 };
                    Assert.IsTrue(client.TryPinScalar(node, data!, next));
                    Assert.AreSame(next, client.ResolveValueRow(days!));
                    Assert.IsFalse(client.saveValues.ContainsKey(days!));
                    var prior = client.BeginGetterReadCapture();
                    try
                    {
                        client.CommitScriptWrites();
                    }
                    finally
                    {
                        client.RecycleGetterCapture(client.EndGetterReadCapture(prior));
                    }
                }
                finally
                {
                    client.ExitScriptWrites();
                }
            });
            Assert.AreEqual(7, ((NumberMemberValue)client.saveValues[days!]).value);
            InvokeProbe(client, "Swap", 0, true);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(crop.id, "Data", out var afterData));
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(afterData!, "DaysGrown", out var afterDays));
            Assert.AreEqual(7, ((NumberMemberValue)client.ResolveValueRow(afterDays!)!).value);
        }

        [TestCase("none")]
        [TestCase("before")]
        [TestCase("after")]
        public void RestoredScriptVariantSettlesEarlierLeavesOnlyForObservers(string subscribe)
        {
            using NeoClient client = Client();
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var first = NeoVariantSupport.InitializeNode(client, sprout.classId, sprout);
            var firstChild = (NeoMemberClassWritable)first.Get<NeoMemberList>("Children").Single();
            var pivot = firstChild.Get<NeoMemberVector2Writable>("Pivot");
            pivot.Set(new UnityEngine.Vector2(2, 1));
            var before = client.WriteRevision;
            var published = new List<string>();
            void Subscribe() => client.OnWritableValuesChanged += changes => published.AddRange(changes.Select(change => change.valueId));
            if (subscribe == "before")
                Subscribe();
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch("unrelated")!;
                var point = (Vector2MemberValue)client.CloneRowForWrite(pivot.value!);
                point.value = new NeoVector2Value { x = 2, y = 3 };
                batch.HoldLeaf(NeoValueOwnership.Session, point, null);
                string secondId;
                if (subscribe == "after")
                {
                    // Select the remembered recipe before an observer makes
                    // private installation ineligible at commit time.
                    var root = (ObjectMemberValue)client.CloneRowForWrite(first.value!);
                    root.id = System.Guid.NewGuid().ToString();
                    var plan = new NeoWritePlan(client);
                    plan.Set(NeoValueOwnership.Session, root, silent: true);
                    plan.NewVariant = root;
                    plan.VariantRecipe = client.RepeatedVariant(root);
                    Assert.IsNotNull(plan.VariantRecipe);
                    Assert.AreSame(batch, client.PendingScriptWrites);
                    Assert.AreEqual(before, client.WriteRevision);
                    secondId = root.id;
                    Subscribe();
                    plan.Commit();
                    Assert.AreSame(root, client.sessionValues[secondId]);
                }
                else
                    secondId = NeoVariantSupport.InitializeNode(client, sprout.classId, sprout).value!.id;
                Assert.AreNotEqual(first.value!.id, secondId);
                if (subscribe != "none")
                {
                    Assert.IsNull(client.PendingScriptWrites);
                    Assert.Greater(client.WriteRevision, before);
                    Assert.That(published.IndexOf(point.id), Is.GreaterThanOrEqualTo(0));
                    Assert.That(published.IndexOf(secondId), Is.GreaterThan(published.IndexOf(point.id)));
                    Assert.AreEqual(1, published.Count(id => id == secondId));
                }
                else
                {
                    Assert.AreSame(batch, client.PendingScriptWrites);
                    Assert.AreEqual(before, client.WriteRevision);
                }
            }
            finally
            {
                client.ExitScriptWrites();
            }
            Assert.AreEqual(3, pivot.value!.value!.y);
        }

        [Test]
        public void ConstructorCollectionCanHoldEditsWithoutReplayingItsRoot()
        {
            using var client = Client();
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var crop = NeoVariantSupport.InitializeNode(client, sprout.classId, sprout);
            var children = crop.Get<NeoMemberList>("Children");
            string list = children.value!.id;
            var before = client.VirtualConstructionCount;
            client.EnterScriptWrites();
            try
            {
                Assert.IsNull(client.ScriptWriteBatch(crop.value!.id));
                Assert.IsNotNull(client.ScriptWriteBatch(list));
            }
            finally
            {
                client.ExitScriptWrites();
            }
            Assert.AreEqual(before, client.VirtualConstructionCount);
        }

        [Test]
        public void RepeatedVariantInitializationsOwnTheirRowsAndNestedFields()
        {
            using NeoClient client = Client();
            var sprout = client.variants.Values.Single(variant => variant.name == "Sprout");
            var first = NeoVariantSupport.InitializeNode(client, sprout.classId, sprout);
            var before = client.VirtualConstructionCount;
            var second = NeoVariantSupport.InitializeNode(client, sprout.classId, sprout);
            Assert.AreEqual(before, client.VirtualConstructionCount);
            Assert.AreNotEqual(first.value!.id, second.value!.id);

            var a = (NeoMemberClassWritable)first.Get<NeoMemberList>("Children").Single();
            var b = (NeoMemberClassWritable)second.Get<NeoMemberList>("Children").Single();
            Assert.AreNotEqual(a.value!.id, b.value!.id);
            a.Get<NeoMemberVector2Writable>("Pivot").Set(new UnityEngine.Vector2(2, 1));
            Assert.AreEqual(0, b.Get<NeoMemberVector2Writable>("Pivot").value!.value!.y);

            var grown = client.variants.Values.Single(variant => variant.name == "Grown");
            NeoVariantSupport.ApplyToNode(client, grown, second, second.ownership);
            Assert.AreEqual(0.125f, b.Get<NeoMemberVector2Writable>("Pivot").value!.value!.y);
            Assert.AreEqual(1, a.Get<NeoMemberVector2Writable>("Pivot").value!.value!.y);
        }

        [Test]
        public void SwappingAPlacedCropAppliesEveryLayerEachTime()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "Setup", 3);

            for (int round = 0; round < 3; round++)
            {
                InvokeProbe(client, "Swap", 1, true);
                Assert.That(InvokeProbe(client, "ReadFrame", 1), Is.EqualTo(3));
                InvokeProbe(client, "Swap", 1, true);
                Assert.That(InvokeProbe(client, "ReadFrame", 1), Is.EqualTo(3));
                InvokeProbe(client, "Swap", 1, false);
                Assert.That(InvokeProbe(client, "ReadFrame", 1), Is.EqualTo(1));
            }
            Assert.That(InvokeProbe(client, "ReadFrame", 0), Is.EqualTo(1));
            Assert.That(InvokeProbe(client, "ReadFrame", 2), Is.EqualTo(1));
        }

        [Test]
        public void FieldWritesReachTheGettersThatReadTheirLeaf()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "SetupTally");
            Assert.That(InvokeProbe(client, "TallyTotal"), Is.EqualTo(0));

            Assert.That(InvokeProbe(client, "Tick", 4), Is.EqualTo(2004));

            Assert.That(InvokeProbe(client, "TallyTotal"), Is.EqualTo(6));
        }

        /// <summary>
        /// A field write over a stored row commits no plan: a placed crop's
        /// SortPoint, and a plain class's Progress. The crop's Position still
        /// commits one, which validates and indexes the move. A spawned crop
        /// keeps its construction sparse, as after a cold load, so its first
        /// SortPoint write materializes the row.
        /// </summary>
        [Test]
        public void FieldWritesOutsideAPlacementCommitNoPlan()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "Setup", 2);
            InvokeProbe(client, "SetupTally");
            InvokeProbe(client, "MoveCropSortX", 1, 3);
            int plans = 0;
            client.OnWritableValuesPublished += (_, _) => plans++;

            Assert.That(InvokeProbe(client, "Tick", 4), Is.EqualTo(2004));
            InvokeProbe(client, "MoveCropSortX", 1, 4);
            Assert.That(plans, Is.Zero);
            Assert.That(InvokeProbe(client, "CropSortX", 1), Is.EqualTo(4));

            InvokeProbe(client, "MoveCropX", 1, 6);
            Assert.That(plans, Is.GreaterThan(0));
            Assert.That(InvokeProbe(client, "CropX", 1), Is.EqualTo(6));
        }

        /// <summary>
        /// The first field write over a class default materializes its row
        /// through the plan. The next one replaces the stored row.
        /// </summary>
        [Test]
        public void FirstFieldWriteOverAClassDefaultCommitsThePlan()
        {
            using NeoClient client = Client();
            int plans = 0;
            client.OnWritableValuesPublished += (_, _) => plans++;

            InvokeProbe(client, "MoveHomeX", 2);
            Assert.That(plans, Is.GreaterThan(0));
            plans = 0;
            InvokeProbe(client, "MoveHomeX", 3);
            Assert.That(plans, Is.Zero);

            Assert.That(InvokeProbe(client, "HomeX"), Is.EqualTo(3));
        }

        /// <summary>A field write on an entry of a list a script built commits no plan.</summary>
        [Test]
        public void ListEntryFieldWriteCommitsNoPlan()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "SetupPack");
            InvokeProbe(client, "MovePackSpotX", 1);
            int plans = 0;
            client.OnWritableValuesPublished += (_, _) => plans++;

            InvokeProbe(client, "MovePackSpotX", 2);

            Assert.That(plans, Is.Zero);
            Assert.That(InvokeProbe(client, "PackSpotX"), Is.EqualTo(2));
        }

        /// <summary>
        /// A field write commits on its own while the script holds a pending
        /// add to the list above it, as the plan it replaces does: the batch
        /// commits after it, not before.
        /// </summary>
        [Test]
        public void FieldWriteUnderAPendingAddCommitsBeforeTheBatch()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "SetupPack");
            var changes = new List<string>();
            client.OnSaveValueChanged += changes.Add;
            InvokeProbe(client, "MovePackSpotX", 1);
            Assert.That(changes, Has.Count.EqualTo(1));
            string spot = changes[0];
            changes.Clear();

            InvokeProbe(client, "AddAndMove", 5);

            Assert.That(changes[0], Is.EqualTo(spot));
            Assert.That(changes, Has.Count.GreaterThan(1));
            Assert.That(InvokeProbe(client, "PackSpotX"), Is.EqualTo(5));
            Assert.That(InvokeProbe(client, "PackCount"), Is.EqualTo(2));
        }

        [Test]
        [Explicit("Variant and spawn measurement; run serially by name.")]
        public void Performance_VariantSwap()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "Setup", Crops);
            int flip = 0;
            void Swaps()
            {
                flip++;
                for (int i = 0; i < PerSample; i++)
                    InvokeProbe(client, "Swap", i * (Crops / PerSample), flip % 2 == 1);
            }
            Swaps();
            Measure(client, "swap", Swaps);
        }

        [Test]
        [Explicit("Variant and spawn measurement; run serially by name.")]
        public void Performance_VariantReapply()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "Setup", Crops);
            void Reapplies()
            {
                for (int i = 0; i < PerSample; i++)
                    InvokeProbe(client, "Swap", i * (Crops / PerSample), false);
            }
            Reapplies();
            Measure(client, "reapply", Reapplies);
        }

        [Test]
        [Explicit("Variant and spawn measurement; run serially by name.")]
        public void Performance_VariantInitialize()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "Setup", Crops);
            void Initializes()
            {
                for (int i = 0; i < PerSample; i++)
                    InvokeProbe(client, "Initialize");
            }
            Initializes();
            Measure(client, "initialize", Initializes);
        }

        [Test]
        [Explicit("Variant and spawn measurement; run serially by name.")]
        public void Performance_Drop()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "Setup", Crops);
            void Drops()
            {
                InvokeProbe(client, "ClearDrops");
                for (int i = 0; i < PerSample; i++)
                    InvokeProbe(client, "Drop", i, 3);
            }
            Drops();
            Measure(client, "drop", Drops);
        }

        /// <summary>
        /// A script that recounts a criterion's progress, one vector field
        /// write per step: <c>Tick(64)</c> writes 98 fields.
        /// </summary>
        [Test]
        [Explicit("Variant and spawn measurement; run serially by name.")]
        public void Performance_FieldWrites()
        {
            using NeoClient client = Client();
            InvokeProbe(client, "Setup", Crops);
            InvokeProbe(client, "SetupTally");
            void Ticks()
            {
                for (int i = 0; i < PerSample; i++)
                    InvokeProbe(client, "Tick", 64);
            }
            Ticks();
            Measure(client, "fieldWrites", Ticks);
        }

        private static void Measure(NeoClient client, string name, System.Action action)
        {
            int replays = client.VirtualReplayCount;
            int constructions = client.VirtualConstructionCount;
            var samples = PerformanceSampling.Repeat(Samples, action);
            TestContext.WriteLine(
                $"VariantSpawn {name} replaysPerOp={(client.VirtualReplayCount - replays) / (double)(Samples * PerSample):F2} " +
                $"constructionsPerOp={(client.VirtualConstructionCount - constructions) / (double)(Samples * PerSample):F2}");
            PerformanceSampling.Report("VariantSpawn", name, $"crops={Crops}", samples, PerSample);
        }

        private static NeoClient Client(ProjectData? input = null)
        {
            ProjectData data = input ?? NeoTestExport.Read(File.ReadAllText(Path.Combine(PackageRoot, "variant-spawn-performance-export.json")));
            NeoClient client = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            client.RegisterGeneratedClassFactories(
                client.classes.Keys.ToDictionary(id => id,
                    _ => (NeoGeneratedTypesSupport.ReadOnlyClassFactory)((owner, node) => new TestClassView(owner, node, true))),
                client.classes.Keys.ToDictionary(id => id,
                    _ => (NeoGeneratedTypesSupport.WritableClassFactory)((owner, node) => new TestClassView(owner, node, false))));
            return client;
        }

        private sealed class TestClassView : NeoGeneratedClassValue
        {
            internal TestClassView(NeoClient client, NeoMemberClass node, bool readOnly)
                : base(client, node, node.ClassId, readOnly) { }
        }

        private static JObject Fixture() =>
            JObject.Parse(File.ReadAllText(Path.Combine(PackageRoot, "variant-spawn-performance-source.json")));

        private static object? InvokeProbe(NeoClient client, string name, params object?[] args)
        {
            Member function = client.members.Values.Single(member =>
                member is NSFunctionMember && member.name == name);
            var context = new NSGetterEvaluator.Context(client, null, null, valueOwnership: NeoValueOwnership.Session);
            return NeoNSFunctionRuntime.InvokeImmediate(client, function.id, null, args, context);
        }
    }
}
