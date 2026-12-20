// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using NUnit.Framework;
using Unity.Profiling;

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
        private const int BenchSamples = 9;
        private const double BenchSampleMs = 20;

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
                // Each benchmark variable returns this.Name.
                data.localization!.textVariables!["text-one"] = BenchVariables("a");
                data.localization.textVariables["text-three"] = BenchVariables("a", "b", "c");
            });
            var plainMember = new StringMember { id = "plain", Format = NeoStringFormatKind.Plain };
            var localizedMember = new StringMember { id = "localized", Format = NeoStringFormatKind.Localized };
            var plainRow = new StringMemberValue { id = "plain-row", value = "Hello there." };
            var localizedRow = new StringMemberValue { id = "localized-row", value = "text-plain" };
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
                ("dialogue-context", "", () =>
                {
                    NeoDialogueConditionEvaluator.BuildContext(client, context);
                    return "";
                }),
                ("dialogue-no-variables", "Hello there.", () => DialogueText(client, "text-plain", context)),
                ("dialogue-1-variable", "Hello Compass.", () => DialogueText(client, "text-one", context)),
                ("dialogue-3-variables", "Compass, Compass and Compass.", () => DialogueText(client, "text-three", context)),
                ("getter-1-replace", "Hello Compass.", () =>
                {
                    string template = client.Localization.ResolveTextTemplate("text-one-getter");
                    var ctx = NeoDialogueConditionEvaluator.BuildContext(client, context);
                    return template.Replace("{A}", GetterText(name, ctx));
                }),
                ("getter-3-replace", "Compass, Compass and Compass.", () =>
                {
                    string template = client.Localization.ResolveTextTemplate("text-three-getter");
                    var ctx = NeoDialogueConditionEvaluator.BuildContext(client, context);
                    return template
                        .Replace("{A}", GetterText(name, ctx))
                        .Replace("{B}", GetterText(name, ctx))
                        .Replace("{C}", GetterText(name, ctx));
                }),
            };

            using ProfilerRecorder allocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            foreach (var probe in probes)
            {
                for (int warm = 0; warm < 5; warm++)
                    Assert.AreEqual(probe.Expected, probe.Read(), probe.Name);
                var timer = Stopwatch.StartNew();
                for (int call = 0; call < 100; call++)
                    probe.Read();
                int calls = Math.Max(100, (int)(BenchSampleMs * 100 / Math.Max(timer.Elapsed.TotalMilliseconds, 0.0001)));
                var nanos = new double[BenchSamples];
                var bytes = new long[BenchSamples];
                for (int sample = 0; sample < BenchSamples; sample++)
                {
                    long before = allocated.CurrentValue;
                    timer.Restart();
                    for (int call = 0; call < calls; call++)
                        probe.Read();
                    timer.Stop();
                    nanos[sample] = timer.Elapsed.TotalMilliseconds * 1_000_000 / calls;
                    bytes[sample] = (allocated.CurrentValue - before) / calls;
                }
                Array.Sort(nanos);
                Array.Sort(bytes);
                TestContext.WriteLine(
                    $"TextBench {probe.Name} medianNs={nanos[BenchSamples / 2]:F1} minNs={nanos[0]:F1} maxNs={nanos[BenchSamples - 1]:F1} " +
                    $"bytes={bytes[BenchSamples / 2]} calls={calls}");
            }
        }

        private static string GetterText(FunctionWithReturnType getter, NSGetterEvaluator.Context ctx)
        {
            return (string)NSGetterEvaluator.Evaluate(getter, ctx, Array.Empty<object?>(), handlerFrame: -1)!;
        }

        private static Dictionary<string, TextVariable> BenchVariables(params string[] ids)
        {
            var variables = new Dictionary<string, TextVariable>();
            foreach (string id in ids)
                variables[id] = Variable(id, KeyOfPointer(ThisPointer(), "Name"), StringTypeInfo());
            return variables;
        }

        private static string DialogueText(NeoClient client, string textId, NeoDialogueContext context)
        {
            string template = client.Localization.ResolveTextTemplate(textId);
            return NeoDialogueTextInterpolator.Interpolate(client, template, textId, context, null, "node", "node-bench");
        }
    }
}
