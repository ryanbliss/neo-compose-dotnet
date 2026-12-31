// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace NeoCompose.Tests
{
    /// <summary>
    /// P98 data hooks on the effect fixture. Check only counts its runs, so
    /// every record is a hook's:
    /// <code>
    /// class Plant : IOnLoad, IOnUnload {
    ///   void OnLoad() { Record(this.Count + 1000); }
    ///   void OnUnload() { Record(this.Count + 2000); } }
    /// </code>
    /// The listener tests give the Session root an action plants subscribe to:
    /// <code>
    /// class SessionRoot { NeoAction OnTick = []; }
    /// class Plant { void Tick() { Record(this.Count + 4000); } }
    /// </code>
    /// </summary>
    public partial class NeoEffectTests
    {
        private const string OnLoadInterfaceId = "system_c1b7f48c-5615-4e61-a071-5ff8b2a70c97";
        private const string OnUnloadInterfaceId = "system_c64e99f9-e8be-4d0a-927f-de20bdf9cdeb";
        private const string OnTickValueId = "value-on-tick";

        [Test]
        public void OnLoadRunsOnceForEveryLiveInstanceAndOnAttach()
        {
            using Fixture fixture = BuildHooked(plants: 2);
            fixture.client.StartScriptRuntime();
            fixture.client.StartScriptRuntime();

            CollectionAssert.AreEquivalent(
                new[] { ("plant-derived", 1000), ("plant-0", 1000), ("plant-1", 1001) },
                fixture.recorded,
                "A row no root holds is not live.");

            fixture.recorded.Clear();
            fixture.WriteNumber("plant-0-count", "member-count", 5);
            Assert.AreEqual(0, fixture.recorded.Count, "A write is no transition.");

            fixture.client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[]
            {
                Number("plant-new-count", 2),
                Number("plant-new-runs", 0),
                Plant("plant-new", "class-plant"),
                PlantList("plant-derived", "plant-0", "plant-1", "plant-new"),
            });
            CollectionAssert.AreEqual(new[] { ("plant-new", 1002) }, fixture.recorded);
        }

        [Test]
        public void AttachingTrackedCloneRunsOnLoad()
        {
            using Fixture fixture = BuildHooked(plants: 1, configure: data =>
                {
                    data.classes["class-root"].schema["Plant"] = "member-plant-entry";
                    ((NSFunctionMember)data.members["member-check"]).Effect = NeoEffectKind.None;
                });
            fixture.client.StartScriptRuntime();
            fixture.recorded.Clear();
            string clone = fixture.client.CloneValueReference("plant-0", NeoValueOwnership.Save);
            Assert.IsEmpty(fixture.recorded, "An unattached clone is not live.");
            fixture.client.SetWritableValues(NeoValueOwnership.Session, new MemberValue[]
            {
                ObjectValue("value-session", "class-root", ("Plant", clone)),
            });
            CollectionAssert.AreEqual(new[] { (clone, 1000) }, fixture.recorded);
        }

        [Test]
        public void OnLoadRunsOnceForEachOfAThousandInstances()
        {
            // P98 §8: start runs each OnLoad once, and attaching one runs one.
            const int plants = 1_000;
            using Fixture fixture = BuildHooked(plants);
            fixture.client.StartScriptRuntime();
            var loaded = new HashSet<string>();
            foreach (var (plant, _) in fixture.recorded)
                Assert.IsTrue(loaded.Add(plant), plant);
            Assert.AreEqual(plants + 1, loaded.Count);

            fixture.recorded.Clear();
            var plantIds = new string[plants + 2];
            plantIds[0] = "plant-derived";
            for (int i = 0; i < plants; i++)
                plantIds[i + 1] = $"plant-{i}";
            plantIds[^1] = "plant-new";
            fixture.client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[]
            {
                Number("plant-new-count", 2),
                Number("plant-new-runs", 0),
                Plant("plant-new", "class-plant"),
                PlantList(plantIds),
            });

            CollectionAssert.AreEqual(new[] { ("plant-new", 1002) }, fixture.recorded);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void UnloadKeepsAnOpenedFieldOnlyWhenTheNewClassUsesIt(bool write, bool keep)
        {
            using Fixture fixture = BuildHooked(plants: 2, onLoad: Array.Empty<Instruction>(),
                onUnload: write ? new Instruction[] { Assign(KeyOf(This(), "Count"), Literal(7)) } : null,
                configure: data => ((NSFunctionMember)data.members["member-check"]).Effect = NeoEffectKind.None);
            var client = fixture.client;
            var plant = (ObjectMemberValue)client.saveValues["plant-1"];
            plant.value!.Remove("Count");
            var clone = new NeoClient.FlatClone(plant, 1);
            clone.Fields[0] = ("Count", "count-default", new NumberMemberValue { id = "clone-source", value = 17 });
            plant.inlineFields = new NeoGeneratedTypesSupport.InlinePlacement { client = client, clone = clone };
            client.pendingFields.Add(plant.id, plant);
            client.StartScriptRuntime();
            string id = NeoClient.VirtualValueId(plant.id, "count-default");
            if (keep)
            {
                var next = Plant(plant.id, "class-derived-plant");
                next.value!["Count"] = id;
                var swap = new NeoWritePlan(client);
                swap.Set(NeoValueOwnership.Save, Number("plant-1-runs", 9));
                swap.Set(NeoValueOwnership.Save, next);
                client.RunTransaction(() =>
                {
                    swap.Commit();
                    Assert.AreEqual(7, fixture.ReadNumber(id));
                    Assert.AreEqual(9, fixture.RunsOf(plant.id));
                });
                Assert.AreEqual(19, fixture.RunsOf(plant.id), "The incoming class's Plain effect adds ten.");
            }
            else
            {
                RemovePlant(fixture, "plant-1", "plant-derived", "plant-0");
                if (!write)
                    CollectionAssert.AreEqual(new[] { ("plant-1", 2017) }, fixture.recorded);
                Assert.IsFalse(client.saveValues.ContainsKey(id));
                Assert.IsNull(client.ResolveValueRow(id));
            }
            Assert.IsFalse(client.pendingFields.ContainsKey(plant.id));
        }

        [Test]
        public void OnUnloadReadsTheRemovedInstancesLastRows()
        {
            using Fixture fixture = BuildHooked(plants: 2);
            fixture.client.StartScriptRuntime();
            fixture.recorded.Clear();

            RemovePlant(fixture, "plant-1", "plant-derived", "plant-0");

            CollectionAssert.AreEqual(new[] { ("plant-1", 2001) }, fixture.recorded);
            Assert.IsFalse(
                fixture.client.TryGetValue(NeoValueOwnership.Save, "plant-1-count", out _),
                "The removal dropped the old rows.");
        }

        [Test]
        public void UnloadReadsItsOwnWriteBeforeRemoval()
        {
            using Fixture fixture = BuildHooked(plants: 1, onUnload: new Instruction[]
            {
                Assign(KeyOf(This(), "Runs"), Literal(7)),
                RecordCall(KeyOf(This(), "Runs")),
            });
            fixture.client.StartScriptRuntime();
            fixture.recorded.Clear();
            RemovePlant(fixture, "plant-0", "plant-derived");
            CollectionAssert.AreEqual(new[] { ("plant-0", 7) }, fixture.recorded);
            Assert.IsNull(fixture.client.ResolveValueRow("plant-0-runs"));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void SwapOverwritesOnlyTheFieldsItSetsAfterUnload(bool callNative, bool held)
        {
            var unload = new List<Instruction>
            {
                Assign(KeyOf(This(), "Count"), Literal(7)),
                Assign(KeyOf(This(), "Runs"), Add(KeyOf(This(), "Count"), Literal(1))),
            };
            if (callNative)
                unload.Add(RecordCall(KeyOf(This(), "Count")));
            using Fixture fixture = BuildHooked(plants: 1, onUnload: unload.ToArray(), onLoad: new Instruction[]
            {
                RecordCall(KeyOf(This(), "Count")),
                RecordCall(KeyOf(This(), "Runs")),
            }, configure: data => ((NSFunctionMember)data.members["member-check"]).Effect = NeoEffectKind.None);
            var client = fixture.client;
            client.StartScriptRuntime();
            fixture.recorded.Clear();
            client.RunTransaction(() =>
            {
                long revision = client.WriteRevision;
                if (held)
                    client.EnterScriptWrites();
                try
                {
                    if (held)
                    {
                        Assert.IsTrue(client.TryGetMember("member-count", out var count));
                        Assert.IsTrue(client.TryWriteLeaf(NeoValueOwnership.Save, Number("plant-derived-count", 12), count!, "value"));
                        Assert.IsNotNull(client.PendingScriptWrites);
                    }
                    var swap = new NeoWritePlan(client);
                    swap.Set(NeoValueOwnership.Save, Number("plant-0-count", 9));
                    swap.Set(NeoValueOwnership.Save, Plant("plant-0", "class-derived-plant"));
                    swap.Commit();
                }
                finally
                {
                    if (held)
                        client.ExitScriptWrites();
                }
                if (held)
                    Assert.AreEqual(12, ((NumberMemberValue)client.saveValues["plant-derived-count"]).value);
                // A native call must see the hook's intermediate writes.
                Assert.AreEqual(revision + (callNative ? 2 : 1), client.WriteRevision);
                if (callNative)
                    CollectionAssert.AreEqual(new[] { ("plant-0", 7) }, fixture.recorded);
                else
                    Assert.IsEmpty(fixture.recorded);
                Assert.IsFalse(client.IsDeparted("plant-0"));
            });
            CollectionAssert.AreEqual(callNative
                ? new[] { ("plant-0", 7), ("plant-0", 9), ("plant-0", 8) }
                : new[] { ("plant-0", 9), ("plant-0", 8) }, fixture.recorded);
        }

        [Test]
        public void UnloadCannotPublishAStaleListOverANativeSiblingRemoval()
        {
            using Fixture fixture = BuildHooked(plants: 2, onUnload: new Instruction[]
            {
                RecordCall(Add(KeyOf(This(), "Count"), Literal(2000))),
                Assign(KeyOf(This(), "Count"), Literal(7)),
            });
            var client = fixture.client;
            client.StartScriptRuntime();
            fixture.recorded.Clear();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["member-record"] = (_, receiver, args, _) =>
                {
                    var id = NeoGeneratedTypesSupport.ValueId(receiver)!;
                    int value = Convert.ToInt32(args[0]);
                    fixture.recorded.Add((id, value));
                    if (id == "plant-0" && value == 2000)
                        RemovePlant(fixture, "plant-1", "plant-derived", "plant-0");
                    return null;
                },
            });
            client.EnterScriptWrites();
            try
            {
                fixture.WriteNumber("plant-derived-count", "member-count", 12);
                Assert.IsNotNull(client.PendingScriptWrites);
                var error = Assert.Throws<InvalidOperationException>(() => RemovePlant(fixture, "plant-0", "plant-derived", "plant-1"));
                StringAssert.Contains(PlantsListId, error!.Message);
            }
            finally { client.ExitScriptWrites(); }
            CollectionAssert.AreEqual(new[] { "plant-derived", "plant-0" }, ((ArrayMemberValue)client.saveValues[PlantsListId]).value);
            Assert.IsFalse(client.saveValues.ContainsKey("plant-1"));
            Assert.AreEqual(12, fixture.ReadNumber("plant-derived-count"));
            Assert.AreEqual(7, fixture.ReadNumber("plant-0-count"));
            CollectionAssert.AreEqual(new[] { ("plant-0", 2000), ("plant-1", 2001), ("plant-0", 1007) }, fixture.recorded);
            Assert.AreEqual(2, fixture.RunsOf("plant-0"), "The surviving plant resumes its effect.");
        }

        [Test]
        public void UnloadRefusesAnEditInsideAnUnfinishedCollectionMutation()
        {
            using Fixture fixture = BuildHooked(plants: 1);
            var client = fixture.client;
            client.StartScriptRuntime();
            fixture.recorded.Clear();
            client.EnterScriptWrites();
            try
            {
                var batch = client.ScriptWriteBatch(PlantsListId)!;
                var error = Assert.Throws<InvalidOperationException>(() => batch.Stage(_ =>
                {
                    using (client.ReadCommitted())
                        RemovePlant(fixture, "plant-0", "plant-derived");
                }));
                StringAssert.Contains("collection mutation", error!.Message);
            }
            finally { client.ExitScriptWrites(); }
            Assert.IsEmpty(fixture.recorded);
            Assert.AreEqual(1, fixture.RunsOf("plant-0"));
        }

        [Test]
        public void UnloadInACommitCallbackCannotPublishTheEnclosingScriptsWrites()
        {
            using Fixture fixture = BuildHooked(plants: 1);
            var client = fixture.client;
            client.StartScriptRuntime();
            fixture.recorded.Clear();
            client.EnterScriptWrites();
            try
            {
                fixture.WriteNumber("plant-derived-count", "member-count", 12);
                var pending = client.PendingScriptWrites;
                Assert.IsNotNull(pending);
                var edit = new NeoWritePlan(client);
                edit.Set(NeoValueOwnership.Save, Plant("plant-0", "class-plant"));
                edit.AfterCommit(() => RemovePlant(fixture, "plant-0", "plant-derived"));

                var error = Assert.Throws<InvalidOperationException>(() => edit.Commit());
                StringAssert.Contains("nested batch commit", error!.Message);
                Assert.AreSame(pending, client.PendingScriptWrites);
                Assert.AreEqual(0, ((NumberMemberValue)client.saveValues["plant-derived-count"]).value);
                Assert.IsTrue(client.saveValues.ContainsKey("plant-0"));
            }
            finally { client.ExitScriptWrites(); }
            Assert.IsEmpty(fixture.recorded);
            Assert.AreEqual(12, fixture.ReadNumber("plant-derived-count"));
        }

        [TestCase("Pause")]
        [TestCase("Stop")]
        public void OnLoadControlsEveryPlantThroughTheSameCallSite(string control)
        {
            using var fixture = Build(plants: 2, configure: data =>
                AddHook(data, "member-on-load", "OnLoad", OnLoadInterfaceId, new Instruction[] { ControlCheck(control) }));
            var client = fixture.client;
            client.StartScriptRuntime();
            Assert.AreEqual(0, fixture.RunsOf("plant-0"));
            Assert.AreEqual(0, fixture.RunsOf("plant-1"));

            var plan = new NeoWritePlan(client);
            plan.Set(NeoValueOwnership.Save, Plant("plant-1", "class-plant"));
            plan.Commit();
            fixture.WriteNumber("plant-1-count", "member-count", 5);
            Assert.AreEqual(0, fixture.RunsOf("plant-1"));
            client.RunTransaction(() => client.ControlEffect("plant-1", "member-check", "Resume"));
            Assert.AreEqual(1, fixture.RunsOf("plant-1"));
            fixture.WriteNumber("plant-1-count", "member-count", 6);
            Assert.AreEqual(2, fixture.RunsOf("plant-1"));
            fixture.WriteNumber("plant-0-count", "member-count", 1);
            Assert.AreEqual(0, fixture.RunsOf("plant-0"));
        }

        [Test]
        public void AClassSwapRunsTheOldOnUnloadThenTheNewOnLoad()
        {
            // class DerivedPlant : Plant { override void OnLoad() { Record(this.Count + 3000); } }
            using Fixture fixture = BuildHooked(plants: 1, configure: data =>
            {
                data.members["member-on-load-derived"] = ScriptFunction(
                    "member-on-load-derived", "OnLoad", null, "member-on-load",
                    RecordCall(Add(KeyOf(This(), "Count"), Literal(3000))));
                data.classes["class-derived-plant"].schema["OnLoad"] = "member-on-load-derived";
            });
            fixture.client.StartScriptRuntime();
            fixture.recorded.Clear();

            var same = new NeoWritePlan(fixture.client);
            same.Set(NeoValueOwnership.Save, Plant("plant-0", "class-plant"));
            same.Commit();
            Assert.AreEqual(0, fixture.recorded.Count, "A replacement of the same class is the same instance.");

            var swap = new NeoWritePlan(fixture.client);
            swap.Set(NeoValueOwnership.Save, Plant("plant-0", "class-derived-plant"));
            swap.Commit();

            CollectionAssert.AreEqual(new[] { ("plant-0", 2000), ("plant-0", 3000) }, fixture.recorded);
        }

        [Test]
        public void OnUnloadAnswersFromTheMemoWhereItReadsNoDepartedRow()
        {
            // void OnUnload() { Record(root.Save.Watcher.Seen + 2000); }
            using Fixture fixture = BuildHooked(plants: 1, onUnload: new Instruction[]
            {
                RecordCall(Add(KeyOf(RootSave("Watcher"), "Seen"), Literal(2000))),
            });
            fixture.client.StartScriptRuntime();
            fixture.recorded.Clear();
            var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
            Assert.AreEqual(0, Convert.ToInt32(watcher.Get<NeoMemberNSProperty>("Seen").Compute("value-watcher").value));
            NeoClient.GetterMemoEntry? seen = fixture.client.FindMemoizedGetter(
                new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-seen", NeoValueOwnership.Save));
            Assert.IsNotNull(seen);
            // Only an answer the memo serves can carry this mark.
            seen!.scalar = Convert.ChangeType(77, seen.scalar!.GetType());

            RemovePlant(fixture, "plant-0", "plant-derived");

            CollectionAssert.AreEqual(new[] { ("plant-0", 2077) }, fixture.recorded);
        }

        [Test]
        public void UnrelatedRemovalKeepsNestedGetterDependenciesDuringUnload()
        {
            using Fixture fixture = BuildHooked(plants: 1,
                onUnload: new Instruction[] { RecordCall(KeyOf(RootSave("Watcher"), "Outer")) },
                configure: data =>
                {
                    data.members["member-outer"] = Getter("member-outer", "Outer", KeyOf(This(), "Seen"));
                    data.classes["class-watcher"].schema["Outer"] = "member-outer";
                });
            var client = fixture.client;
            client.StartScriptRuntime();
            fixture.recorded.Clear();
            RemovePlant(fixture, "plant-0", "plant-derived");

            CollectionAssert.AreEqual(new[] { ("plant-0", 0) }, fixture.recorded);
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "value-watcher", "member-outer", NeoValueOwnership.Save);
            var outer = client.FindMemoizedGetter(key);
            Assert.That(outer!.deps, Has.Count.EqualTo(1));
            Assert.That(outer.deps![0].entry.key.memberId, Is.EqualTo("member-seen"));
            Assert.IsFalse(outer.reads?.Contains("value-signal") == true);

            client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[] { Number("value-signal", 3) });
            Assert.IsNull(client.FindMemoizedGetter(key));
        }

        [Test]
        public void AnEffectKeepsItsGetterEdgeAcrossAnUnrelatedRemoval()
        {
            using Fixture fixture = BuildHooked(plants: 2, configure: data =>
                AddTotals(data, Add(KeyOf(This(), "Total"), RootSave("Target"))));
            var client = fixture.client;
            client.StartScriptRuntime();
            client.RunTransaction(() =>
            {
                RemovePlant(fixture, "plant-1", "plant-derived", "plant-0");
                fixture.WriteNumber("value-target", "member-target", 2);
            });
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));

            // The effect ran after plant-1 left. A flat copy of
            // Total's inputs would run it again when those inputs cancel out.
            client.RunTransaction(() =>
            {
                fixture.WriteNumber("plant-0-count", "member-count", 1);
                fixture.WriteNumber("value-native-only", "member-native-only", -1);
            });
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));
            fixture.WriteNumber("plant-0-count", "member-count", 2);
            Assert.AreEqual(3, fixture.RunsOf("plant-0"));
        }

        [Test]
        public void EqualLiveInputAfterRemovalKeepsTheGetterAndEffect()
        {
            using Fixture fixture = BuildHooked(plants: 2, configure: data =>
                AddTotals(data, KeyOf(RootSave("Watcher"), "Seen")));
            var client = fixture.client;
            client.StartScriptRuntime();
            const NeoValueOwnership save = NeoValueOwnership.Save;
            var inner = new NeoClient.GetterMemoKey(save, "value-watcher", "member-seen", save);
            var outer = new NeoClient.GetterMemoKey(save, "value-watcher", "member-native-seen", save);
            var original = client.FindMemoizedGetter(inner)!;
            var frame = client.BeginGetterReadCapture();
            client.ReplayGetterReads(original);
            var shared = client.MemoizeGetter(outer, 1, null, client.EndGetterReadCapture(frame))!;
            var answer = original.scalar;
            client.RunTransaction(() =>
            {
                RemovePlant(fixture, "plant-1", "plant-derived", "plant-0");
                client.InvalidateGetterMemoForRow("value-signal");
                Assert.IsTrue(shared.suspect);

                // The live answer now depends on the absence of a removed row.
                var previous = client.BeginGetterReadCapture();
                client.NoteRowRead("plant-1-count");
                client.MemoizeGetter(inner, answer, null, client.EndGetterReadCapture(previous));
                Assert.AreSame(shared, client.FindMemoizedGetter(outer));
            });
            Assert.AreEqual(1, fixture.RunsOf("plant-0"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnloadAndLoadReadTheirOwnFieldsAcrossAClassSwap(bool nested)
        {
            // class Plant { int Tally => this.Count + 100;
            //   void OnUnload() { Record(this.Tally + 2000); } }
            // class DerivedPlant : Plant { override void OnLoad() { Record(this.Tally + 3000); } }
            Pointer ReadTally() => nested ? KeyOf(RootSave("Watcher"), "Projected") : KeyOf(This(), "Tally");
            using Fixture fixture = BuildHooked(
                plants: 1,
                onUnload: new Instruction[] { RecordCall(Add(ReadTally(), Literal(2000))) },
                configure: data =>
                {
                    if (nested)
                    {
                        data.members["member-projected"] = Getter("member-projected", "Projected",
                            KeyOf(new KeyOfPointer
                            {
                                type = PointerKind.KeyOf,
                                keyOf = new KeyOf { pointer = RootSave("Plants"), key = Literal(1) },
                            }, "Tally"));
                        data.classes["class-watcher"].schema["Projected"] = "member-projected";
                    }
                    data.members["member-tally"] = Getter("member-tally", "Tally", Add(KeyOf(This(), "Count"), Literal(100)));
                    data.classes["class-plant"].schema["Tally"] = "member-tally";
                    data.members["member-on-load-derived"] = ScriptFunction(
                        "member-on-load-derived", "OnLoad", null, "member-on-load",
                        RecordCall(Add(ReadTally(), Literal(3000))));
                    data.classes["class-derived-plant"].schema["OnLoad"] = "member-on-load-derived";
                });
            fixture.client.StartScriptRuntime();
            fixture.recorded.Clear();
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "plant-0", "member-tally", NeoValueOwnership.Save);

            // The replacement holds a new Count row, so its Tally differs.
            var swap = new NeoWritePlan(fixture.client);
            swap.Set(NeoValueOwnership.Save, Number("plant-0-count-new", 5));
            ObjectMemberValue replacement = ObjectValue("plant-0", "class-derived-plant",
                ("Count", "plant-0-count-new"), ("Runs", "plant-0-runs"));
            replacement.containerId = PlantsListId;
            swap.Set(NeoValueOwnership.Save, replacement);
            swap.Remove(NeoValueOwnership.Save, "plant-0-count");
            swap.Commit();

            CollectionAssert.AreEqual(new[] { ("plant-0", 2100), ("plant-0", 3105) }, fixture.recorded);
            Assert.AreEqual(105, Convert.ToInt32(fixture.client.FindMemoizedGetter(key)!.scalar));
            var plant = new NeoMemberClassWritable(fixture.client, "member-plant-entry", "plant-0", NeoValueOwnership.Save);
            Assert.AreEqual(105, Convert.ToInt32(plant.Get<NeoMemberNSProperty>("Tally").Compute("plant-0").value));
        }

        [TestCase(NeoValueOwnership.Session)]
        [TestCase(NeoValueOwnership.Save)]
        public void DepartureHookReadsTheOriginalStoreAfterRemoval(NeoValueOwnership store)
        {
            using Fixture fixture = BuildHooked(plants: 0);
            var client = fixture.client;
            client.StartScriptRuntime();
            const string id = "temporary-plant";
            client.SetWritableValues(store, new MemberValue[]
            {
                Plant(id, "class-plant", containerId: null),
                Number(id + "-count", 7),
                Number(id + "-runs", 0),
            });
            fixture.recorded.Clear();
            // A queued hook can run after its receiver and children have
            // left the store. Only the hook can still read those rows.
            var node = client.ResolveClassNode("class-plant");
            var hook = client.EffectFunction(node.HookMember(NeoLifecycleHooks.OnUnload), store);
            client.RunTransaction(() =>
            {
                client.RemoveTemporaryWritableValueGraph(store, id);
                Assert.IsTrue(client.IsDeparted(id));
                Assert.IsFalse(client.TryGetValue(store, id, out MemberValue? _));
                client.RunLifecycleHook(node, NeoLifecycleHooks.OnUnload, hook, id, Array.Empty<object?>(), departure: true);
            });
            CollectionAssert.AreEqual(new[] { (id, 2007) }, fixture.recorded);
            Assert.IsFalse(client.IsDeparted(id));
        }

        [Test]
        public void PartitionReplayRetiresOnlyPublishedRowsForUnloadHooks()
        {
            using Fixture fixture = BuildHooked(plants: 0, configure: data =>
            {
                data.members["member-check"] = ScriptFunction("member-check", "Check", NeoEffectKind.Auto, null);
                ((IntMember)data.members["member-count"]).defaultValue = new NumberMemberValueBase { value = 7 };
                ((IntMember)data.members["member-runs"]).defaultValue = new NumberMemberValueBase { value = 0 };
                var plant = ObjectValue("bed-plant", "class-plant");
                plant.containerId = PlantsListId;
                NeoClient.StampConstructionProvenance(plant, null, new());
                data.valuePartitions = NeoTestExport.Partitions(new Dictionary<string, JToken>
                {
                    ["garden"] = new JObject { [plant.id] = JObject.FromObject(plant) },
                });
            });
            var client = fixture.client;
            client.StartScriptRuntime();
            client.RunTransaction(() =>
            {
                client.LoadValuePartition("garden");
                Assert.IsTrue(client.TryGetVirtualClassChildValueId("bed-plant", "Count", out _));
                Assert.IsFalse(client.HasDepartedRows, "Constructor scratch rows never entered the world.");
            });
            Assert.AreEqual(("bed-plant", 1007), fixture.recorded[^1]);
            client.UnloadValuePartition("garden");
            Assert.AreEqual(("bed-plant", 2007), fixture.recorded[^1]);
        }

        [Test]
        public void APartitionUnloadRunsOnUnloadOverItsDepartedRows()
        {
            using Fixture fixture = BuildHooked(plants: 0, configure: data =>
            {
                AddGarden(data);
            });
            fixture.client.StartScriptRuntime();
            fixture.client.LoadValuePartition("garden");
            Assert.AreEqual(("bed-plant", 1007), fixture.recorded[^1]);

            fixture.client.UnloadValuePartition("garden");

            Assert.AreEqual(("bed-plant", 2007), fixture.recorded[^1]);
        }

        /// <summary>Only the hook reads departed rows. An effect that reruns beside it reads the partition again.</summary>
        [Test]
        public void AnEffectThatReadsIntoAnUnloadedPartitionLoadsItAgain()
        {
            using Fixture fixture = BuildHooked(plants: 0, configure: data =>
            {
                AddGarden(data);
                data.members["member-watch"] = ScriptFunction("member-watch", "Watch", NeoEffectKind.Auto, null,
                    Assign(RootSave("Target"), KeyOf(new ReferencePointer { type = PointerKind.Reference, valueId = "bed-plant" }, "Count")));
            });
            fixture.client.StartScriptRuntime();
            Assert.AreEqual(7, fixture.ReadNumber("value-target"));
            fixture.recorded.Clear();

            fixture.client.UnloadValuePartition("garden");

            CollectionAssert.AreEqual(new[] { ("bed-plant", 2007), ("bed-plant", 1007) }, fixture.recorded);
            Assert.IsTrue(fixture.client.IsValuePartitionLoaded("garden"));
        }

        [Test]
        public void APartitionUnloadsOnUnloadUnsubscribesFromASessionAction()
        {
            using Fixture fixture = BuildHooked(
                plants: 0,
                onUnload: new Instruction[] { RecordCall(Add(KeyOf(This(), "Count"), Literal(2000))), Unsubscribe() },
                onLoad: new Instruction[] { Subscribe() },
                configure: data =>
                {
                    AddSessionAction(data);
                    AddGarden(data);
                });
            fixture.client.StartScriptRuntime();
            fixture.client.LoadValuePartition("garden");
            CollectionAssert.AreEquivalent(new[] { "plant-derived", "bed-plant" }, TickListeners(fixture));

            fixture.client.UnloadValuePartition("garden");

            Assert.AreEqual(("bed-plant", 2007), fixture.recorded[^1]);
            CollectionAssert.AreEqual(new[] { "plant-derived" }, TickListeners(fixture));
        }

        [Test]
        public void OnUnloadRemovesItsListenerFromASessionAction()
        {
            using Fixture fixture = BuildSubscribed(plants: 1);
            CollectionAssert.AreEquivalent(new[] { "plant-derived", "plant-0" }, TickListeners(fixture));

            RemovePlant(fixture, "plant-0", "plant-derived");

            CollectionAssert.AreEqual(new[] { "plant-derived" }, TickListeners(fixture));
            TickAction(fixture).Invoke();
            CollectionAssert.AreEqual(new[] { ("plant-derived", 4000) }, fixture.recorded);
        }

        [Test]
        public void ASameClassReplacementKeepsItsListenersFiring()
        {
            using Fixture fixture = BuildSubscribed(plants: 1);
            fixture.WriteNumber("plant-0-count", "member-count", 5);

            var same = new NeoWritePlan(fixture.client);
            same.Set(NeoValueOwnership.Save, Plant("plant-0", "class-plant"));
            same.Commit();
            TickAction(fixture).Invoke();

            CollectionAssert.AreEquivalent(new[] { ("plant-derived", 4000), ("plant-0", 4005) }, fixture.recorded);
        }

        [Test]
        public void AGetterTemporaryNeverRunsOnLoad()
        {
            // class Watcher { int Fresh => new Plant { Count = 9 }.Count; }
            using Fixture fixture = BuildHooked(plants: 0, configure: data =>
            {
                var plant = new ClassTypeInfo { type = MemberKind.Class, classId = "class-plant", required = true };
                var fresh = new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new ClassConstructorFunction
                    {
                        type = FunctionKind.ClassConstructor,
                        info = new FunctionClassConstructorInfo
                        {
                            schemaClassInfo = plant,
                            fields = new[]
                            {
                                new FunctionClassConstructorField { schemaKey = "Count", memberId = "member-count", valuePointer = Literal(9) },
                            },
                        },
                    },
                };
                data.members["member-fresh"] = Getter("member-fresh", "Fresh", KeyOf(fresh, "Count"));
                data.classes["class-watcher"].schema["Fresh"] = "member-fresh";
            });
            fixture.client.StartScriptRuntime();
            fixture.recorded.Clear();

            NSGetterResult fresh = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save)
                .Get<NeoMemberNSProperty>("Fresh")
                .Compute("value-watcher");
            fixture.WriteNumber("value-target", "member-target", 1);

            Assert.AreEqual(9, Convert.ToInt32(fresh.value), fresh.error);
            Assert.AreEqual(0, fixture.recorded.Count);
        }

        [Test]
        public void DisposingTheClientRunsEveryLiveOnUnload()
        {
            Fixture fixture = BuildHooked(plants: 1);
            fixture.client.StartScriptRuntime();
            fixture.recorded.Clear();

            fixture.Dispose();

            CollectionAssert.AreEquivalent(new[] { ("plant-derived", 2000), ("plant-0", 2000) }, fixture.recorded);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void TombstonedInstanceUnloadsOnceBeforeClientDisposal(bool authored, bool removeDuringLoad)
        {
            using Fixture fixture = BuildHooked(plants: 0, configure: data =>
            {
                if (!authored)
                    return;
                data.members["member-runs"].Storage = NeoMemberStorage.Save;
                data.values["removed-plant"] = Plant("removed-plant", "class-plant", containerId: null);
                data.values["removed-plant-count"] = Number("removed-plant-count", 7);
                data.values["removed-plant-runs"] = Number("removed-plant-runs", 0);
            });
            if (!authored)
                fixture.client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[]
                {
                    Plant("removed-plant", "class-plant"),
                    Number("removed-plant-count", 7),
                    Number("removed-plant-runs", 0),
                    PlantList("plant-derived", "removed-plant"),
                });
            if (removeDuringLoad)
                fixture.client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
                {
                    ["member-record"] = (client, receiver, args, _) =>
                    {
                        string id = NeoGeneratedTypesSupport.ValueId(receiver)!;
                        int value = Convert.ToInt32(args[0]);
                        fixture.recorded.Add((id, value));
                        if (id == "removed-plant" && value == 1007)
                            client.WriteRemovalTombstone(NeoValueOwnership.Save, id);
                        return null;
                    },
                });
            fixture.client.StartScriptRuntime();
            Assert.That(fixture.recorded, Does.Contain(("removed-plant", 1007)));
            if (!removeDuringLoad)
            {
                fixture.recorded.Clear();
                fixture.client.WriteRemovalTombstone(NeoValueOwnership.Save, "removed-plant");
            }

            CollectionAssert.AreEqual(new[] { ("removed-plant", 2007) },
                fixture.recorded.FindAll(record => record.value >= 2000));
            Assert.IsFalse(fixture.client.IsDeparted("removed-plant"));
            fixture.recorded.Clear();
            fixture.Dispose();
            CollectionAssert.AreEqual(new[] { ("plant-derived", 2000) }, fixture.recorded,
                "Disposal must not attempt to unload the tombstone again.");
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void TombstoningAnInstanceUnsubscribesItsListener()
        {
            using Fixture fixture = BuildSubscribed(plants: 1);
            Assert.That(TickListeners(fixture), Does.Contain("plant-0"));
            fixture.client.WriteRemovalTombstone(NeoValueOwnership.Save, "plant-0");
            Assert.That(TickListeners(fixture), Does.Not.Contain("plant-0"));
            fixture.recorded.Clear();
            TickAction(fixture).Invoke();
            CollectionAssert.AreEqual(new[] { ("plant-derived", 4000) }, fixture.recorded);
            fixture.Dispose();
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DepartedSparseInstanceUnloadsWithItsDerivedFields(bool replace)
        {
            using Fixture fixture = BuildHooked(plants: 0, configure: data =>
            {
                ((IntMember)data.members["member-count"]).defaultValue = new NumberMemberValueBase { value = 7 };
                data.members["member-runs"].Storage = NeoMemberStorage.Save;
                var plant = ObjectValue("sparse-plant", "class-derived-plant", ("Runs", "sparse-runs"));
                plant.instanceConstructorId = null;
                plant.containerId = PlantsListId;
                data.values[plant.id] = plant;
                data.values["sparse-runs"] = Number("sparse-runs", 0);
            });
            fixture.client.StartScriptRuntime();
            Assert.That(fixture.recorded, Does.Contain(("sparse-plant", 1007)));
            Assert.IsTrue(fixture.client.TryGetVirtualClassChildValueId("sparse-plant", "Count", out _));
            fixture.recorded.Clear();

            if (replace)
                fixture.client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[]
                {
                    Number("replacement-count", 9),
                    new ObjectMemberValue
                    {
                        id = "sparse-plant", classId = "class-plant", containerId = PlantsListId,
                        value = new Dictionary<string, string> { ["Count"] = "replacement-count", ["Runs"] = "sparse-runs" },
                    },
                });
            else
                fixture.client.WriteRemovalTombstone(NeoValueOwnership.Save, "sparse-plant");

            CollectionAssert.AreEqual(replace
                ? new[] { ("sparse-plant", 2007), ("sparse-plant", 1009) }
                : new[] { ("sparse-plant", 2007) }, fixture.recorded);
            fixture.recorded.Clear();
            fixture.Dispose();
            CollectionAssert.AreEquivalent(replace
                ? new[] { ("plant-derived", 2000), ("sparse-plant", 2009) }
                : new[] { ("plant-derived", 2000) }, fixture.recorded);
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void AReloadRunsOnlyTheOnLoadAClassGained()
        {
            ProjectData schema = null!;
            using Fixture fixture = Build(plants: 1, plantCheck: CountCheckRun(), configure: data => schema = data);
            fixture.client.StartScriptRuntime();

            AddHook(schema, "member-on-load", "OnLoad", OnLoadInterfaceId, RecordCall(Add(KeyOf(This(), "Count"), Literal(1000))));
            fixture.client.InvalidateSchemaResolutionCaches();
            CollectionAssert.AreEquivalent(new[] { ("plant-derived", 1000), ("plant-0", 1000) }, fixture.recorded);

            fixture.client.InvalidateSchemaResolutionCaches();
            Assert.AreEqual(2, fixture.recorded.Count, "A reload that changes no hook runs none.");
        }

        [Test]
        public void AFailingHookLogsAndTheOthersRun()
        {
            using Fixture fixture = BuildHooked(plants: 2);
            fixture.throwFor = "plant-0";

            LogAssert.Expect(LogType.Exception, new Regex("Record failed for plant-0"));
            fixture.client.StartScriptRuntime();

            CollectionAssert.AreEquivalent(new[] { ("plant-derived", 1000), ("plant-1", 1001) }, fixture.recorded);
            // Disposal runs OnUnload, which records too.
            fixture.throwFor = null;
        }

        private static Fixture BuildHooked(
            int plants,
            Instruction[]? onUnload = null,
            Instruction[]? onLoad = null,
            Action<ProjectData>? configure = null) =>
            Build(plants, plantCheck: CountCheckRun(), configure: data =>
            {
                AddHook(data, "member-on-load", "OnLoad", OnLoadInterfaceId,
                    onLoad ?? new Instruction[] { RecordCall(Add(KeyOf(This(), "Count"), Literal(1000))) });
                AddHook(data, "member-on-unload", "OnUnload", OnUnloadInterfaceId,
                    onUnload ?? new Instruction[] { RecordCall(Add(KeyOf(This(), "Count"), Literal(2000))) });
                configure?.Invoke(data);
            });

        // OnLoad subscribes this.Tick to the Session action and OnUnload
        // unsubscribes it. Started, with nothing recorded.
        private static Fixture BuildSubscribed(int plants)
        {
            Fixture fixture = BuildHooked(
                plants,
                onUnload: new Instruction[] { Unsubscribe() },
                onLoad: new Instruction[] { Subscribe() },
                configure: AddSessionAction);
            fixture.client.StartScriptRuntime();
            return fixture;
        }

        /// <summary>Authors one plant, whose Count is 7, in the garden partition.</summary>
        private static void AddGarden(ProjectData data)
        {
            // An authored plant has no Save row for Check to count in.
            data.members["member-check"] = ScriptFunction("member-check", "Check", NeoEffectKind.Auto, null);
            data.valuePartitions = NeoTestExport.Partitions(new Dictionary<string, JToken>
            {
                ["garden"] = JObject.FromObject(new Dictionary<string, MemberValue>
                {
                    ["value-bed"] = new ArrayMemberValue { id = "value-bed", value = Array.Empty<string>() },
                    ["bed-plant-count"] = Number("bed-plant-count", 7),
                    ["bed-plant-runs"] = Number("bed-plant-runs", 0),
                    ["bed-plant"] = Plant("bed-plant", "class-plant", containerId: "value-bed"),
                }),
            });
        }

        private static void AddSessionAction(ProjectData data)
        {
            data.members["member-on-tick"] = new ActionMember
            {
                id = "member-on-tick",
                projectId = ProjectId,
                name = "OnTick",
                kind = MemberKind.NSAction,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                defaultValue = new ActionMemberValueBase { value = new NeoActionValue() },
            };
            data.members["member-tick"] = ScriptFunction("member-tick", "Tick", null, null,
                RecordCall(Add(KeyOf(This(), "Count"), Literal(4000))));
            data.classes["class-plant"].schema["Tick"] = "member-tick";
            data.classes["class-session-root"] = Class("class-session-root", null, ("OnTick", "member-on-tick"));
            ((ClassMember)data.members["member-root-session"]).DeclaredClassId = "class-session-root";
            data.values["value-session"] = ObjectValue("value-session", "class-session-root", ("OnTick", OnTickValueId));
            data.values[OnTickValueId] = new ActionMemberValue { id = OnTickValueId, value = new NeoActionValue() };
        }

        // root.Session.OnTick += this.Tick;
        private static AddActionListenerInstruction Subscribe() => new()
        {
            type = InstructionKind.AddActionListener,
            target = TickTarget(),
            listener = TickListener(),
        };

        // root.Session.OnTick -= this.Tick;
        private static RemoveActionListenerInstruction Unsubscribe() => new()
        {
            type = InstructionKind.RemoveActionListener,
            target = TickTarget(),
            listener = TickListener(),
        };

        private static WriteTarget TickTarget() => new()
        {
            pointer = KeyOf(KeyOf(new VariablePointer { type = PointerKind.Variable, variableId = "__root__" }, "Session"), "OnTick"),
            typeInfo = TickType(),
            writability = WritabilityKind.Session,
        };

        // The literal a method group lowers to; the evaluator binds it to this.
        private static ValuePointer TickListener() => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = TickType(),
                value = new JObject { ["memberId"] = "member-tick", ["valueId"] = JValue.CreateNull() },
            },
        };

        private static ActionTypeInfo TickType() => new()
        {
            type = MemberKind.NSAction,
            required = true,
            argumentTypes = Array.Empty<TypeInfo>(),
        };

        private static NeoMemberAction TickAction(Fixture fixture) =>
            new(fixture.client, "member-on-tick", OnTickValueId, NeoValueOwnership.Session);

        // The rows the Session action's listeners bind, in stored order.
        private static List<string?> TickListeners(Fixture fixture)
        {
            var rows = new List<string?>();
            foreach (NeoDelegateValue listener in TickAction(fixture).CurrentListeners())
                rows.Add(listener.valueId);
            return rows;
        }

        // Check counts its runs and records nothing.
        private static Instruction CountCheckRun() => Assign(KeyOf(This(), "Runs"), Add(KeyOf(This(), "Runs"), Literal(1)));

        // Plant implements the hook's interface with a script member.
        private static void AddHook(ProjectData data, string memberId, string name, string interfaceId, params Instruction[] body)
        {
            data.members[memberId] = ScriptFunction(memberId, name, null, null, body);
            NeoSchemaClass plant = data.classes["class-plant"];
            plant.schema[name] = memberId;
            (plant.implementsInterfaces ??= new List<InterfaceConstruction>()).Add(new InterfaceConstruction { interfaceId = interfaceId });
        }

        private static void RemovePlant(Fixture fixture, string plantId, params string[] kept)
        {
            var removal = new NeoWritePlan(fixture.client);
            removal.Set(NeoValueOwnership.Save, PlantList(kept));
            removal.Remove(NeoValueOwnership.Save, plantId);
            removal.Remove(NeoValueOwnership.Save, $"{plantId}-count");
            removal.Remove(NeoValueOwnership.Save, $"{plantId}-runs");
            removal.Commit();
        }
    }
}
