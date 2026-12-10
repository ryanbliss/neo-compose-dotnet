// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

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

            // Each Target write reruns the effect, which links to Total again.
            for (int i = 1; i <= 100; i++)
                fixture.WriteNumber("value-target", "member-target", i);

            Assert.AreEqual(101, fixture.RunsOf("plant-0"));
            NeoClient.GetterMemoEntry? total = fixture.client.FindMemoizedGetter(
                new NeoClient.GetterMemoKey(NeoValueOwnership.Save, "plant-0", "member-total", NeoValueOwnership.Save));
            Assert.IsNotNull(total, "The effect's reads keep Total memoized.");
            Assert.That(total!.dependents?.Count ?? 0, Is.InRange(1, 16), "Spent links compact away.");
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
