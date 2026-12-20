// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Effects that read memoized getters. The plant gains:
    /// <code>
    /// int Total => this.Count + root.Save.NativeOnly;
    /// int Doubled => this.Total + this.Total;
    /// </code>
    /// and the watcher <c>int Total => root.Save.Target + root.Save.NativeOnly;</c>.
    /// </summary>
    public partial class NeoEffectTests
    {
        private static Fixture Memo(NeoEffectKind kind, string name = "Total")
        {
            var fixture = Build(plants: 1, configure: data =>
            {
                AddTotals(data, KeyOf(This(), name));
                var total = (NSPropertyMember)data.members["member-total"];
                total.memo = kind;
                if (kind != NeoEffectKind.None)
                    total.effectFrames = 3;
            });
            fixture.client.StartScriptRuntime();
            return fixture;
        }

        [TestCase("Total")]
        [TestCase("Doubled")]
        public void ReadingDuringDebounceRefreshesOnlyTheRead(string name)
        {
            using var fixture = Memo(NeoEffectKind.Debounce, name);
            var client = fixture.client;
            using var plant = new NeoMemberClassWritable(client, "member-plant-entry", "plant-0", NeoValueOwnership.Save);
            var getter = plant.Get<NeoMemberNSProperty>(name);
            using var watch = client.WatchGetters("plant-0", plant);
            int heard = 0;
            plant.OnChanged += changed =>
            {
                if (ReferenceEquals(changed, getter))
                    heard++;
            };
            fixture.WriteNumber("plant-0-count", "member-count", 1);
            client.AdvanceEffects(2, 0);
            fixture.WriteNumber("plant-0-count", "member-count", 2);
            client.AdvanceEffects(3, 0);
            Assert.AreEqual(name == "Total" ? 2 : 4, Convert.ToInt32(getter.Compute("plant-0").value));
            client.AdvanceEffects(4, 0);
            Assert.AreEqual(1, fixture.RunsOf("plant-0"));
            Assert.AreEqual(0, heard);
            client.AdvanceEffects(5, 0);
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));
            Assert.AreEqual(1, heard);
            client.AdvanceEffects(20, 0);
            Assert.AreEqual(1, heard);
        }

        [Test]
        public void DebounceFollowsOnlyChangesInTheValueOfAnIntermediateGetter()
        {
            using var fixture = Build(1, configure: data =>
            {
                AddTotals(data, KeyOf(This(), "Total"));
                var check = (NSFunctionMember)data.members["member-check"];
                check.Effect = NeoEffectKind.Debounce;
                check.effectFrames = 3;
            });
            fixture.client.StartScriptRuntime();
            fixture.client.RunTransaction(() =>
            {
                fixture.WriteNumber("plant-0-count", "member-count", 1);
                fixture.WriteNumber("value-native-only", "member-native-only", -1);
            });
            fixture.client.AdvanceEffects(3, 0);
            Assert.AreEqual(1, fixture.RunsOf("plant-0"));
            fixture.WriteNumber("plant-0-count", "member-count", 2);
            fixture.client.AdvanceEffects(5, 0);
            fixture.WriteNumber("plant-0-count", "member-count", 3);
            fixture.client.AdvanceEffects(6, 0);
            Assert.AreEqual(1, fixture.RunsOf("plant-0"));
            fixture.client.AdvanceEffects(8, 0);
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));
        }

        [Test]
        public void DebouncedEffectWaitsForTheGettersOwnDeadline()
        {
            using var fixture = Build(plants: 1, configure: data =>
            {
                AddTotals(data, KeyOf(This(), "Total"));
                var total = (NSPropertyMember)data.members["member-total"];
                total.memo = NeoEffectKind.Debounce;
                total.effectFrames = 3;
                var check = (NSFunctionMember)data.members["member-check"];
                check.Effect = NeoEffectKind.Debounce;
                check.effectFrames = 2;
            });
            fixture.client.StartScriptRuntime();
            fixture.WriteNumber("plant-0-count", "member-count", 1);
            fixture.client.AdvanceEffects(3, 0);
            Assert.AreEqual(1, fixture.RunsOf("plant-0"));
            fixture.client.AdvanceEffects(5, 0);
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));
        }

        [Test]
        public void EarlyReadDoesNotReplaceTheSubscribersBaseline()
        {
            using var fixture = Memo(NeoEffectKind.Debounce);
            using var plant = new NeoMemberClassWritable(fixture.client, "member-plant-entry", "plant-0", NeoValueOwnership.Save);
            fixture.WriteNumber("plant-0-count", "member-count", 1);
            Assert.AreEqual(1, Convert.ToInt32(plant.Get<NeoMemberNSProperty>("Total").Compute("plant-0").value));
            fixture.WriteNumber("plant-0-count", "member-count", 0);
            fixture.client.AdvanceEffects(3, 0);
            Assert.AreEqual(1, fixture.RunsOf("plant-0"));
        }

        [TestCase("membership", 0)]
        [TestCase("receiver", 1)]
        [TestCase("all", 1)]
        public void OnlyRetiringTheReceiverEndsTheWait(string change, int immediate)
        {
            using var fixture = Memo(NeoEffectKind.Debounce);
            var client = fixture.client;
            using var plant = new NeoMemberClassWritable(client, "member-plant-entry", "plant-0", NeoValueOwnership.Save);
            var getter = plant.Get<NeoMemberNSProperty>("Total");
            using var watch = client.WatchGetters("plant-0", plant);
            int heard = 0;
            plant.OnChanged += changed =>
            {
                if (ReferenceEquals(changed, getter))
                    heard++;
            };
            client.RunTransaction(() =>
            {
                fixture.WriteNumber("plant-0-count", "member-count", 1);
                if (change == "all")
                    client.InvalidateGetterMemo();
                else
                {
                    // Attaching the field invalidates both ids. Only an
                    // explicit write to the receiver should retire it.
                    var child = Number("plant-0-count", 2);
                    child.containerId = "plant-0";
                    var attach = new NeoWritePlan(client);
                    attach.Set(NeoValueOwnership.Save, child);
                    if (change == "receiver")
                        attach.Set(NeoValueOwnership.Save, Plant("plant-0", "class-plant"));
                    attach.Commit();
                }
            });
            Assert.AreEqual(immediate, heard);
            client.AdvanceEffects(3, 0);
            Assert.AreEqual(1, heard);
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void AnEqualInputDoesNotStartAGetterThrottle(bool timedSource, bool readEarly)
        {
            using var fixture = Build(1, configure: data =>
            {
                AddTotals(data, KeyOf(This(), "Doubled"));
                if (timedSource)
                {
                    var total = (NSPropertyMember)data.members["member-total"];
                    total.memo = NeoEffectKind.Debounce;
                    total.effectFrames = 1;
                }
                var doubled = (NSPropertyMember)data.members["member-doubled"];
                doubled.memo = NeoEffectKind.Throttle;
                doubled.effectFrames = 3;
            });
            fixture.client.StartScriptRuntime();
            fixture.client.RunTransaction(() =>
            {
                fixture.WriteNumber("plant-0-count", "member-count", 1);
                fixture.WriteNumber("value-native-only", "member-native-only", -1);
            });
            if (readEarly)
            {
                using var plant = new NeoMemberClassWritable(fixture.client, "member-plant-entry", "plant-0", NeoValueOwnership.Save);
                Assert.AreEqual(0, Convert.ToInt32(plant.Get<NeoMemberNSProperty>("Doubled").Compute("plant-0").value));
            }
            fixture.client.AdvanceEffects(1, 0);
            Assert.AreEqual(1, fixture.RunsOf("plant-0"));
            fixture.WriteNumber("plant-0-count", "member-count", 2);
            fixture.client.AdvanceEffects(2, 0);
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));
        }

        [Test]
        public void GetterThrottleNotifiesOnTheLeadingAndTrailingChanges()
        {
            using var fixture = Memo(NeoEffectKind.Throttle);
            fixture.WriteNumber("plant-0-count", "member-count", 1);
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));
            fixture.WriteNumber("plant-0-count", "member-count", 2);
            fixture.client.AdvanceEffects(2, 0);
            fixture.WriteNumber("plant-0-count", "member-count", 3);
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));
            fixture.client.AdvanceEffects(3, 0);
            Assert.AreEqual(3, fixture.RunsOf("plant-0"));
        }

        [Test]
        public void UncachedGetterLeavesDependenciesWithItsCaller()
        {
            using var fixture = Memo(NeoEffectKind.None);
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "plant-0", "member-total", NeoValueOwnership.Save);
            Assert.IsNull(fixture.client.FindMemoizedGetter(key));
            fixture.WriteNumber("plant-0-count", "member-count", 1);
            Assert.AreEqual(2, fixture.RunsOf("plant-0"));
            Assert.IsNull(fixture.client.FindMemoizedGetter(key));
        }

        // Check: this.Runs = this.Runs + 1; Record(this.<getter>);
        [TestCase("Total", -1, 1)]
        [TestCase("Total", 0, 2)]
        [TestCase("Doubled", -1, 1)]
        [TestCase("Doubled", 0, 2)]
        public void AnEffectReadingAGetterRunsOnlyWhenTheGetterValueMoves(string getter, int nativeOnly, int runs)
        {
            using Fixture fixture = Build(plants: 1, configure: data => AddTotals(data, KeyOf(This(), getter)));
            fixture.client.StartScriptRuntime();
            Assert.AreEqual(1, fixture.RunsOf("plant-0"));

            // Count 0 → 1 moves Total unless NativeOnly 0 → -1 cancels it.
            fixture.client.RunTransaction(() =>
            {
                fixture.WriteNumber("plant-0-count", "member-count", 1);
                fixture.WriteNumber("value-native-only", "member-native-only", nativeOnly);
            });

            Assert.AreEqual(runs, fixture.RunsOf("plant-0"));
        }

        [Test]
        public void AStableGetterKeepsOnlyTheLiveLinksOfTheEffectsThatReadIt()
        {
            // Check: this.Runs = this.Runs + 1; Record(this.Total + root.Save.Target);
            using Fixture fixture = Build(plants: 1,
                configure: data => AddTotals(data, Add(KeyOf(This(), "Total"), RootSave("Target"))));
            fixture.client.StartScriptRuntime();

            // Each Target write reruns the effect with the same edge to Total.
            for (int i = 1; i <= 100; i++)
                fixture.WriteNumber("value-target", "member-target", i);

            Assert.AreEqual(101, fixture.RunsOf("plant-0"));
            NeoClient.GetterMemoEntry? total = fixture.client.FindMemoizedGetter(
                new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "plant-0", "member-total", NeoValueOwnership.Save));
            Assert.IsNotNull(total, "The effect's reads keep Total memoized.");
            Assert.AreEqual(1, total!.dependents?.Count, "An unchanged dependency keeps its reverse link.");
        }

        [Test]
        public void ACappedEffectHearsTheNextChangeThroughAGetter()
        {
            // Plant: root.Save.Signal = root.Save.Watcher.Total + 1; Watcher: root.Save.Target = root.Save.Signal.
            using Fixture fixture = Build(plants: 1,
                plantCheck: Assign(RootSave("Signal"), Add(KeyOf(RootSave("Watcher"), "Total"), Literal(1))),
                configure: AddWatcherTotal);
            LogAssert.Expect(LogType.Exception, new Regex("NeoEffectCycleException"));
            fixture.client.StartScriptRuntime();

            // The plant runs first in this drain, so it is the effect capped,
            // and its last queue came through Total.
            LogAssert.Expect(LogType.Exception, new Regex("NeoEffectCycleException"));
            fixture.WriteNumber("value-native-only", "member-native-only", 1_000);
            double signal = fixture.ReadNumber("value-signal");

            LogAssert.Expect(LogType.Exception, new Regex("NeoEffectCycleException"));
            fixture.WriteNumber("value-native-only", "member-native-only", 10_000);

            Assert.Greater(fixture.ReadNumber("value-signal"), signal + 5_000, "The plant ran again after its cap.");
        }

        private static ConditionalPointer WhenCountIsZero(Pointer whenTrue, Pointer whenFalse) =>
            new ConditionalPointer
            {
                type = PointerKind.Conditional,
                condition = new OperationPointer
                {
                    type = PointerKind.Operation,
                    operation = new BooleanOperation
                    {
                        type = OperationKind.Boolean,
                        expression = new BooleanExpression
                        {
                            condition = new Condition
                            {
                                type = OperatorKind.EqualTo,
                                operand1 = KeyOf(This(), "Count"),
                                operand2 = Literal(0),
                            },
                        },
                    },
                },
                whenTrue = whenTrue,
                whenFalse = whenFalse,
            };

        [TestCase(false)]
        [TestCase(true)]
        public void EffectAddsAndDropsAnInputBetweenTwoStableReads(bool replace)
        {
            var conditional = WhenCountIsZero(KeyOf(This(), "Runs"), replace ? RootSave("NativeOnly") : Literal(0));
            using Fixture fixture = Build(1, RecordCall(Add(conditional, RootSave("Target"))));
            fixture.client.StartScriptRuntime();

            fixture.WriteNumber("plant-0-count", "member-count", 1);
            fixture.WriteNumber("plant-0-runs", "member-runs", 8);
            Assert.AreEqual(2, fixture.RecordedCount("plant-0"));

            fixture.WriteNumber("value-target", "member-target", 4);
            Assert.AreEqual(("plant-0", 4), fixture.recorded[^1]);
            fixture.WriteNumber("plant-0-count", "member-count", 0);
            Assert.AreEqual(("plant-0", 12), fixture.recorded[^1]);
            fixture.WriteNumber("plant-0-runs", "member-runs", 10);
            Assert.AreEqual(("plant-0", 14), fixture.recorded[^1]);
            fixture.WriteNumber("value-native-only", "member-native-only", 3);
            Assert.AreEqual(5, fixture.RecordedCount("plant-0"));
        }

        [Test]
        public void AGetterKeptAtAnEqualValueReplaysItsInputsNewReads()
        {
            // Pick => this.Count == 0 ? root.Save.Target : root.Save.Signal;
            // Picked => this.Pick + 1;
            using Fixture fixture = Build(plants: 1, configure: data =>
            {
                Pointer pick = WhenCountIsZero(RootSave("Target"), RootSave("Signal"));
                data.members["member-pick"] = Getter("member-pick", "Pick", pick);
                data.members["member-picked"] = Getter("member-picked", "Picked", Add(KeyOf(This(), "Pick"), Literal(1)));
                data.classes["class-plant"].schema["Pick"] = "member-pick";
                data.classes["class-plant"].schema["Picked"] = "member-picked";
            });
            using var plant = new NeoMemberClassWritable(fixture.client, "member-plant-entry", "plant-0", NeoValueOwnership.Save);
            NeoMemberNSProperty picked = plant.Get<NeoMemberNSProperty>("Picked");
            var before = new HashSet<string>();
            using (fixture.client.CaptureValueReads(before))
                Assert.AreEqual(1, Convert.ToInt32(picked.Compute("plant-0").value));
            Assert.That(before, Does.Contain("value-target"));

            // Pick moves from Target to Signal, both 0, so Picked stays memoized.
            fixture.WriteNumber("plant-0-count", "member-count", 1);
            var after = new HashSet<string>();
            using (fixture.client.CaptureValueReads(after))
                Assert.AreEqual(1, Convert.ToInt32(picked.Compute("plant-0").value));

            Assert.That(after, Does.Contain("value-signal").And.Not.Contain("value-target"));
        }

        private static void AddTotals(ProjectData data, Pointer recorded)
        {
            data.members["member-total"] = Getter("member-total", "Total", Add(KeyOf(This(), "Count"), RootSave("NativeOnly")));
            data.members["member-doubled"] = Getter("member-doubled", "Doubled", Add(KeyOf(This(), "Total"), KeyOf(This(), "Total")));
            data.classes["class-plant"].schema["Total"] = "member-total";
            data.classes["class-plant"].schema["Doubled"] = "member-doubled";
            data.members["member-check"] = ScriptFunction("member-check", "Check", NeoEffectKind.Auto, null,
                Assign(KeyOf(This(), "Runs"), Add(KeyOf(This(), "Runs"), Literal(1))),
                RecordCall(recorded));
        }

        private static void AddWatcherTotal(ProjectData data)
        {
            data.members["member-watcher-total"] = Getter("member-watcher-total", "Total", Add(RootSave("Target"), RootSave("NativeOnly")));
            data.classes["class-watcher"].schema["Total"] = "member-watcher-total";
        }
    }
}
