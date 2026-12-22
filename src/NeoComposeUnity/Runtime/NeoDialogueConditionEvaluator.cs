// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    internal static class NeoDialogueConditionEvaluator
    {
        internal static bool EvaluateAll(
            NeoClient client,
            LogicCondition[]? conditions,
            NeoDialogueContext dialogueContext,
            INeoDialogueMemoryStore? memoryStore = null)
        {
            if (conditions == null || conditions.Length == 0)
                return true;
            foreach (var condition in conditions)
            {
                if (!Evaluate(client, condition, dialogueContext, memoryStore))
                    return false;
            }
            return true;
        }

        private static bool Evaluate(
            NeoClient client,
            LogicCondition condition,
            NeoDialogueContext dialogueContext,
            INeoDialogueMemoryStore? memoryStore)
        {
            var getter = condition switch
            {
                UILogicCondition ui => ui.getter,
                CodeLogicCondition code => code.getter,
                _ => null,
            };
            if (getter == null)
            {
                throw new NSGetterRuntimeError("Dialogue condition has no compiled getter.");
            }

            NSGetterEvaluator.Context ctx = RentContext(client, dialogueContext, memoryStore);
            // The context is this evaluation's own, so the body binds its
            // handlers there instead of on a fork.
            var result = NSGetterEvaluator.Evaluate(getter, ctx, System.Array.Empty<object?>(), handlerFrame: -1);
            client.ReturnDirectFunctionContext(ctx, result);
            if (result is bool b)
                return b;
            throw new NSGetterRuntimeError(
                $"Dialogue condition returned {ResultTypeName(result)}; expected bool.");
        }

        /// <summary>
        /// A pooled context bound to one dialogue evaluation. The caller hands
        /// it back through <see cref="NeoClient.ReturnDirectFunctionContext"/>
        /// once the evaluation completes. A nested evaluation rents another.
        /// </summary>
        internal static NSGetterEvaluator.Context RentContext(
            NeoClient client,
            NeoDialogueContext dialogueContext,
            INeoDialogueMemoryStore? memoryStore)
        {
            NSGetterEvaluator.Context ctx = client.RentDirectFunctionContext(NeoValueOwnership.Save);
            ctx.BindDialogue(dialogueContext.CurrentPrimary, dialogueContext.ScriptValue, memoryStore);
            return ctx;
        }

        private static string ResultTypeName(object? value)
        {
            if (value is null)
                return "null";
            if (value is bool)
                return "bool";
            if (value is string)
                return "string";
            if (value is double || value is float || value is int || value is long)
                return "number";
            if (value is object?[])
                return "list";
            if (value is IDictionary<string, object?>)
                return "object";
            return NeoDiagnostic.NameOf(value);
        }
    }
}
