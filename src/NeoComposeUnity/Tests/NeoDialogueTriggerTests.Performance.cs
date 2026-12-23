// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Times string reads: plain and localized member reads, dialogue text
    /// with and without variables, and the hand-written equivalent of a text
    /// with variables (resolve a localized template, evaluate a getter per
    /// placeholder, <see cref="string.Replace(string, string)"/>).
    /// </summary>
    public partial class NeoDialogueTriggerTests
    {
        [Test]
        [Explicit("Text read measurement; run serially by name.")]
        public void Performance_TextReads()
        {
            NeoClient client = CreateClientWithLocalization(new Dictionary<string, string?>
            {
                ["text-plain"] = "Hello there.",
                ["text-one"] = "Hello {{neo-var:a}}.",
                ["text-three"] = "{{neo-var:a}}, {{neo-var:b}} and {{neo-var:c}}.",
                ["text-one-getter"] = "Hello {A}.",
                ["text-three-getter"] = "{A}, {B} and {C}.",
            },
            data =>
            {
                // Each dialogue benchmark variable returns this.Name.
                data.localization!.textVariables!["text-one"] = BenchVariables("a");
                data.localization.textVariables["text-three"] = BenchVariables("a", "b", "c");
            });
            var plainMember = new StringMember { id = "plain", Format = NeoStringFormatKind.Plain };
            var localizedMember = new StringMember { id = "localized", Format = NeoStringFormatKind.Localized };
            // Its variables each return this.Name.
            var templatedMember = new StringMember
            {
                id = "templated",
                Format = NeoStringFormatKind.Localized,
                textVariables = BenchVariables("a", "b", "c"),
            };
            var plainRow = new StringMemberValue { id = "plain-row", value = "Hello there." };
            var localizedRow = new StringMemberValue { id = "localized-row", value = "text-plain" };
            var oneRow = new StringMemberValue { id = "one-row", value = "text-one" };
            var threeRow = new StringMemberValue { id = "three-row", value = "text-three" };
            // The instance that owns the member strings with variables.
            var instance = new Dictionary<string, object?> { ["Name"] = "Compass" };
            var reader = new NSGetterEvaluator.Context(client, thisValue: null, rootValue: null, valueOwnership: NeoValueOwnership.Asset);
            var owner = NeoTextOwner.OfThis(instance, NeoValueOwnership.Asset, reader);
            var context = new NeoDialogueContext(
                "dialogue-bench",
                null,
                trigger: null,
                primary: null,
                linkedValues: new Dictionary<string, object?>())
            {
                CurrentPrimary = new Dictionary<string, object?> { ["Name"] = "Compass" },
            };
            FunctionWithReturnType name = StringGetterFromPointer(
                KeyOfPointer(ThisPointer(), "Name"),
                StringTypeInfo());

            var probes = new (string Name, string Expected, Func<string?> Read)[]
            {
                ("plain-member", "Hello there.", () => NeoMemberString.ResolveText(client, plainMember, plainRow)),
                ("localized-member", "Hello there.", () => NeoMemberString.ResolveText(client, localizedMember, localizedRow)),
                ("templated-member-no-tokens", "Hello there.", () => NeoMemberString.ResolveText(client, templatedMember, localizedRow, owner)),
                ("localized-member-1-variable", "Hello Compass.", () => NeoMemberString.ResolveText(client, templatedMember, oneRow, owner)),
                ("localized-member-3-variables", "Compass, Compass and Compass.", () =>
                    NeoMemberString.ResolveText(client, templatedMember, threeRow, owner)),
                ("member-getter-1-replace", "Hello Compass.", () =>
                {
                    string template = client.Localization.ResolveTextTemplate("text-one-getter");
                    var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Asset);
                    ctx.BindThis(instance);
                    string result = template.Replace("{A}", GetterText(name, ctx));
                    client.ReturnDirectFunctionContext(ctx, result);
                    return result;
                }),
                ("member-getter-3-replace", "Compass, Compass and Compass.", () =>
                {
                    string template = client.Localization.ResolveTextTemplate("text-three-getter");
                    var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Asset);
                    ctx.BindThis(instance);
                    string result = template
                        .Replace("{A}", GetterText(name, ctx))
                        .Replace("{B}", GetterText(name, ctx))
                        .Replace("{C}", GetterText(name, ctx));
                    client.ReturnDirectFunctionContext(ctx, result);
                    return result;
                }),
                ("dialogue-context", "", () =>
                {
                    client.ReturnDirectFunctionContext(NeoDialogueConditionEvaluator.RentContext(client, context, null), null);
                    return "";
                }),
                ("dialogue-no-variables", "Hello there.", () => DialogueText(client, "text-plain", context)),
                ("dialogue-1-variable", "Hello Compass.", () => DialogueText(client, "text-one", context)),
                ("dialogue-3-variables", "Compass, Compass and Compass.", () => DialogueText(client, "text-three", context)),
                ("getter-1-replace", "Hello Compass.", () =>
                {
                    string template = client.Localization.ResolveTextTemplate("text-one-getter");
                    var ctx = NeoDialogueConditionEvaluator.RentContext(client, context, null);
                    string result = template.Replace("{A}", GetterText(name, ctx));
                    client.ReturnDirectFunctionContext(ctx, result);
                    return result;
                }),
                ("getter-3-replace", "Compass, Compass and Compass.", () =>
                {
                    string template = client.Localization.ResolveTextTemplate("text-three-getter");
                    var ctx = NeoDialogueConditionEvaluator.RentContext(client, context, null);
                    string result = template
                        .Replace("{A}", GetterText(name, ctx))
                        .Replace("{B}", GetterText(name, ctx))
                        .Replace("{C}", GetterText(name, ctx));
                    client.ReturnDirectFunctionContext(ctx, result);
                    return result;
                }),
            };

            TextBench.Run(probes);
        }

        [Test]
        [Explicit("Run serially by name in EditMode on both revisions.")]
        public void Performance_DialogueRuntime()
        {
            const int size = 256;
            using var client = CreateClientWithLocalization(new Dictionary<string, string?>
            {
                ["Hello there."] = "Hello there.",
                ["Pick one."] = "Pick one.",
                ["A"] = "A",
                ["B"] = "B",
                ["You picked A."] = "You picked A.",
            }, data =>
            {
                string? parent = null;
                for (int i = 0; i < 8; i++)
                {
                    string id = $"folder-{i}";
                    data.dialogueGroups[id] = new FolderDialogueGroup { id = id, parentDialogueGroupId = parent };
                    parent = id;
                }
                foreach (string id in new[] { "ordered", "limited", "conditional", "last", "tied", "score" })
                    data.dialogueGroups[id] = new StandardDialogueGroup { id = id, parentDialogueGroupId = parent };
                for (int i = 0; i < size; i++)
                {
                    Add(Dialogue($"ordered-{i}", "Ordered", "ordered", relativeOrder: size - i));
                    Add(Dialogue($"limited-{i}", "Limited", "limited", occurrenceLimit: 1));
                    Add(Dialogue($"conditional-{i}", "Conditional", "conditional",
                        conditions: new[] { Condition(ContextEquals("groupId", "conditional")) }));
                    Add(Dialogue($"last-{i}", "Last", "last",
                        conditions: new[] { Condition(ContextEquals("dialogueId", $"last-{size - 1}")) }));
                    Add(Dialogue($"score-{i}", "Score", "score",
                        conditions: new[] { Condition(ScoreEquals(i)) }));
                    Add(Dialogue($"lookup-{i}", "Lookup", "group-lookup", "npc", relativeOrder: i));
                    Add(Dialogue($"tied-{i}", "Tied", "tied"));
                }

                void Add(Dialogue dialogue) => data.dialogues.Add(dialogue.id, dialogue);
            });
            var memory = new TestMemoryStore();
            for (int i = 0; i < size; i++)
            {
                memory.GetOrCreateDialogueMemory($"limited-{i}").VisitCount = 1;
                memory.GetOrCreateDialogueMemory($"tied-{i}").LastVisitedAt = Now;
            }
            var root = new TestDialogues(client, new NeoDialogueRuntimeOptions
            {
                UtcNow = () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                RandomDouble = () => 0.5,
            }, memory);
            var ordered = new TestStandardDialogueGroup(root, "ordered");
            var limited = new TestStandardDialogueGroup(root, "limited");
            var conditional = new TestStandardDialogueGroup(root, "conditional");
            var last = new TestStandardDialogueGroup(root, "last");
            var tied = new TestStandardDialogueGroup(root, "tied");
            var lookup = new TestLookupDialogueGroup(root, "group-lookup");
            var npc = new TestLookupValue("npc");
            var missing = new TestLookupValue("absent");
            SampleDialogue("literal", 10000, () => client.Localization.FormatResolvedText("Hello there.") == "Hello there.");
            SampleDialogue("direct", 10000, () => root.CanTrigger("ordered-0"));
            SampleDialogue("standard", 1000, ordered.CanTrigger);
            SampleDialogue("conditional", 500, conditional.CanTrigger);
            SampleDialogue("conditional-last", 100, last.CanTrigger);
            SampleDialogue("limited-miss", 1000, () => !limited.CanTrigger());
            SampleDialogue("lookup", 1000, () => lookup.CanTrigger(npc));
            SampleDialogue("lookup-miss", 10000, () => !lookup.CanTrigger(missing));

            root.OnTrigger -= root.Present;
            root.OnTrigger += dialogue => dialogue.OnShow += Advance;
            var small = new TestStandardDialogueGroup(root, "group-priority");
            SampleDialogue("small", 5000, () => small.TryTrigger());
            SampleDialogue("ranked", 500, () => ordered.TryTrigger());
            SampleDialogue("ranked-lookup", 500, () => lookup.TryTrigger(npc));
            SampleDialogue("recency", 256, () => tied.TryTrigger());
            var scoreGroup = new TestStandardDialogueGroup(root, "score");
            client.SetSaveValue(new NumberMemberValue { id = "score-value", createdAt = Now, updatedAt = Now, value = size - 1 });
            SampleDialogue("save-last", 100, scoreGroup.CanTrigger);
            client.SetSaveValue(new NumberMemberValue { id = "score-value", createdAt = Now, updatedAt = Now, value = -1 });
            Assert.IsFalse(scoreGroup.CanTrigger());
            client.SetSaveValue(new NumberMemberValue { id = "score-value", createdAt = Now, updatedAt = Now, value = 1 });
            SampleDialogue("action", 3000, () => root.TryTrigger("dialogue-action-assign"));
            Assert.IsTrue(client.TryGetValue("score-value", out NumberMemberValue? score));
            Assert.AreEqual(5, score!.value);
            SampleDialogue("choice", 10000, () => root.TryTrigger("dialogue-options"));
            SampleDialogue("history", 10000, () => root.HasVisited("dialogue-options,text-choice,option-a"));
            NeoDialogueTextNode? choice = null;
            var instance = root.Create("dialogue-options");
            instance.OnShow += node => choice = node;
            instance.Start();
            SampleDialogue("node-visited", 10000, () => choice!.HasVisited());
            SampleDialogue("option-chosen", 10000, () => choice!.Options[0].HasChosen());
            instance.Dispose();
            Assert.Zero(client.ActiveDialogueCount);

            var indexed = new IndexedTestMemoryStore();
            for (int i = 0; i < size; i++)
                indexed.GetOrCreateDialogueMemory($"tied-{i}").LastVisitedAt = Now;
            var indexedRoot = new TestDialogues(client, new NeoDialogueRuntimeOptions
            {
                UtcNow = () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                RandomDouble = () => 0.5,
            }, indexed);
            indexedRoot.OnTrigger -= indexedRoot.Present;
            indexedRoot.OnTrigger += dialogue => dialogue.OnShow += Advance;
            var indexedGroup = new TestStandardDialogueGroup(indexedRoot, "tied");
            SampleDialogue("indexed-recency", 256, () => indexedGroup.TryTrigger());
            Assert.Zero(client.ActiveDialogueCount);

            using var project = new global::Assets.Scripts.Neo.TestProjectNeo(
                NeoTestSaveStack.LoadClient(LoadFixture("synth-example.json")));
            project.Dialogues.OnTrigger += dialogue => dialogue.OnShow += Advance;
            SampleDialogue("generated-can", 1000, () => project.Dialogues.CanTrigger("dialogue-linked-hero"));
            SampleDialogue("generated-play", 1000, () => project.Dialogues.TryTrigger("dialogue-linked-hero"));
            SampleDialogue("generated-history", 1000, () => project.Dialogues.HasVisited("dialogue-linked-hero"));
            Assert.Zero(project.Client.ActiveDialogueCount);

            var generated = project.Client.ProjectDataForRuntime;
            generated.dialogueGroups["tied"] = new StandardDialogueGroup { id = "tied" };
            for (int i = 0; i < size; i++)
            {
                string id = $"tied-{i}";
                generated.dialogues[id] = Dialogue(id, "Tied", "tied");
                project.Save.NeoMemory.GetOrCreateDialogueMemory(id).LastVisitedAt = Now;
            }
            var generatedRoot = new TestDialogues(project, new NeoDialogueRuntimeOptions
            {
                UtcNow = () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                RandomDouble = () => 0.5,
            });
            generatedRoot.OnTrigger -= generatedRoot.Present;
            generatedRoot.OnTrigger += dialogue => dialogue.OnShow += Advance;
            var generatedGroup = new TestStandardDialogueGroup(generatedRoot, "tied");
            SampleDialogue("generated-recency", 256, () => generatedGroup.TryTrigger());
            bool flag = false;
            SampleDialogue("generated-recency-write", 256, () =>
            {
                flag = !flag;
                project.Save.Flag = flag;
                return generatedGroup.TryTrigger();
            });
            Assert.Zero(project.Client.ActiveDialogueCount);

            static void Advance(NeoDialogueTextNode node)
            {
                if (node.Options.Count == 0)
                    node.Next();
                else
                    node.Options[0].Select();
            }
        }

        private static void SampleDialogue(string name, int count, Func<bool> probe)
        {
            void Batch()
            {
                for (int i = 0; i < count; i++)
                {
                    if (!probe())
                        throw new InvalidOperationException(name);
                }
            }

            Batch();
            PerformanceSampling.Report("Dialogue", name, "warm", PerformanceSampling.Repeat(7, Batch), count);
        }

        private static string GetterText(FunctionWithReturnType getter, NSGetterEvaluator.Context ctx)
        {
            return (string)NSGetterEvaluator.Evaluate(getter, ctx, Array.Empty<object?>(), handlerFrame: -1)!;
        }

        private static TextVariableTable BenchVariables(params string[] ids)
        {
            var variables = new TextVariableTable();
            foreach (string id in ids)
                variables[id] = Variable(id, KeyOfPointer(ThisPointer(), "Name"), StringTypeInfo());
            return variables;
        }

        private static string DialogueText(NeoClient client, string textId, NeoDialogueContext context)
        {
            string template = client.Localization.ResolveTextTemplate(textId);
            return NeoTextInterpolator.InterpolateDialogue(client, template, textId, context, null, "node", "node-bench");
        }
    }
}
