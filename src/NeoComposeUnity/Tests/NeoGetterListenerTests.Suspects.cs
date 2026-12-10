// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Watched getters on several rows that share one dependency node. The
    /// fixture gains:
    /// <code>
    /// class Watcher { int Level => this.Boom; }
    /// class Spray { int Sprays => root.Save.Watcher.Level; }
    /// class SaveRoot { Spray Spray0; Spray Spray1; Spray Spray2; }
    /// </code>
    /// </summary>
    public partial class NeoGetterListenerTests
    {
        private const int Sprays = 3;

        private sealed class SprayView : NeoGeneratedClassValue
        {
            public SprayView(NeoClient client, NeoMemberClass node) : base(client, node, "class-spray", false, node.ownership) { }
            public IDisposable Watch(Action<int> handler) => WatchField(new NeoField<int>("Sprays"),
                (value, _) => handler(value), () => Convert.ToInt32(ComputeProperty("Sprays").value));
        }

        // Verifying a suspect evaluates its dependencies. Anything that
        // evaluation reaches may open and close a change boundary (here the
        // native Explode inside Boom), which flushes and verifies re-entrantly
        // while the outer flush is still walking its suspects. A busy boundary
        // also raises a change of its own (Echo) mid-walk. Nothing reads
        // Sprays but the watchers themselves.
        [TestCase("view", false)]
        [TestCase("view", true)]
        [TestCase("script", false)]
        [TestCase("script", true)]
        public void EveryRowSharingANodeHearsEachWriteWhenVerificationReenters(string path, bool busy)
        {
            using Fixture fixture = Build(AddSprays);
            var heard = new List<int>[Sprays];
            var watches = new List<IDisposable>();
            try
            {
                for (int i = 0; i < Sprays; i++)
                {
                    if (path == "script")
                    {
                        fixture.Subscribe("member-sprays", ownerId: $"value-spray-{i}");
                        continue;
                    }
                    List<int> row = heard[i] = new List<int>();
                    var node = new NeoMemberClassWritable(fixture.client, $"member-spray-{i}", $"value-spray-{i}", NeoValueOwnership.Save);
                    var view = new SprayView(fixture.client, node);
                    watches.Add(node);
                    watches.Add(view);
                    watches.Add(view.Watch(row.Add));
                }
                var echoes = new List<int>();
                if (busy)
                {
                    var watcher = new NeoMemberClassWritable(fixture.client, "member-watcher", "value-watcher", NeoValueOwnership.Save);
                    var echo = new GetterWatchView(fixture.client, watcher);
                    watches.Add(watcher);
                    watches.Add(echo);
                    watches.Add(echo.WatchEcho(echoes.Add));
                }
                bool reentered = false;
                fixture.onExplode = () =>
                {
                    if (reentered)
                        return;
                    reentered = true;
                    fixture.client.RunTransaction(() =>
                    {
                        if (busy)
                            fixture.Write("value-other", "member-other", 7);
                    });
                };

                fixture.WriteLeft(1);
                fixture.WriteLeft(2);

                Assert.IsTrue(reentered, "Verification evaluated Boom.");
                CollectionAssert.AreEqual(busy ? new[] { 7 } : Array.Empty<int>(), echoes, "The nested boundary raised its own change.");
                if (path == "script")
                    CollectionAssert.AreEqual(Enumerable.Repeat(1, Sprays).Concat(Enumerable.Repeat(2, Sprays)),
                        fixture.heard.Select(entry => entry.value), "Every subscription heard both writes.");
                else
                    for (int i = 0; i < Sprays; i++)
                        CollectionAssert.AreEqual(new[] { 1, 2 }, heard[i], $"Spray{i} heard both writes.");
            }
            finally
            {
                for (int i = watches.Count - 1; i >= 0; i--)
                    watches[i].Dispose();
            }
        }

        private static void AddSprays(ProjectData data)
        {
            data.members["member-level"] = Getter("member-level", "Level", KeyOf(This(), "Boom"));
            data.classes["class-watcher"].schema["Level"] = "member-level";
            data.members["member-sprays"] = Getter("member-sprays", "Sprays", KeyOf(KeyOf(KeyOf(
                new VariablePointer { type = PointerKind.Variable, variableId = "__root__" }, "Save"), "Watcher"), "Level"));
            data.classes["class-spray"] = Class("class-spray", null, ("Sprays", "member-sprays"));
            var save = (ObjectMemberValue)data.values["value-save"];
            for (int i = 0; i < Sprays; i++)
            {
                data.members[$"member-spray-{i}"] = new ClassMember
                {
                    id = $"member-spray-{i}",
                    projectId = ProjectId,
                    name = $"Spray{i}",
                    kind = MemberKind.Class,
                    DeclaredClassId = "class-spray",
                    Requirement = NeoMemberRequirementKind.Required,
                };
                data.classes["class-save-root"].schema[$"Spray{i}"] = $"member-spray-{i}";
                save.value![$"Spray{i}"] = $"value-spray-{i}";
                data.values[$"value-spray-{i}"] = ObjectValue($"value-spray-{i}", "class-spray");
            }
        }
    }
}
