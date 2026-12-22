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
