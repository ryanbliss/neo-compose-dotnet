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

        private static FunctionWithReturnType? SingleGetter(LogicCondition[] conditions) =>
            conditions.Length == 1 ? Getter(conditions[0]) : null;

        private static FunctionWithReturnType? Getter(LogicCondition condition) =>
            condition switch
            {
                UILogicCondition ui => ui.getter,
                CodeLogicCondition code => code.getter,
                _ => null,
            };

        // A single validated comparison needs no execution frame on later
        // checks. The unlinked trigger context is read-only. Numeric references
        // still read the current row and use NeoScript's comparison rules.
        internal sealed class ScalarTest
        {
            private readonly Pointer body;
            private readonly bool constant;
            private readonly ReferencePointer? reference;
            private readonly ComparisonOp op;
            private readonly double threshold;
            private NeoValueNode? node;

            private ScalarTest(Pointer body, bool constant, ReferencePointer? reference = null,
                ComparisonOp op = default, double threshold = default)
            {
                this.body = body;
                this.constant = constant;
                this.reference = reference;
                this.op = op;
                this.threshold = threshold;
            }

            internal static ScalarTest? Bind(LogicCondition[] conditions, bool result, ScalarTest? previous)
            {
                var expression = SingleGetter(conditions)?.ReturnExpression;
                if (previous != null && ReferenceEquals(previous.body, expression))
                    return previous;
                if (expression is not OperationPointer
                    {
                        operation: BooleanOperation
                        {
                            expression:
                            { connective: null, condition: { plain: true, reference: false } comparison }
                        }
                    })
                    return null;
                if (Fixed(comparison.operand1) && Fixed(comparison.operand2))
                    return new ScalarTest(expression, result);
                if (comparison.operand1 is ReferencePointer { withProvenance: not true } input
                    && comparison.operand2 is ValuePointer { primitiveIsNumber: true } literal
                    && comparison.comparison is not (ComparisonOp.Unknown or ComparisonOp.Unresolved))
                    return new ScalarTest(expression, false, input, comparison.comparison, literal.primitiveNumber);
                return null;
            }

            private static bool Fixed(Pointer operand) =>
                operand is ValuePointer { primitiveResolved: true, primitive: string or bool or double or null }
                or KeyOfPointer
                {
                    memberId: null, keyOf:
                    {
                        storedKey: false,
                        pointer: VariablePointer { variableId: "__context__" },
                        key: ValuePointer { primitive: string }
                    }
                };

            internal bool? Match(NeoClient client, LogicCondition[] conditions)
            {
                if (!ReferenceEquals(body, SingleGetter(conditions)?.ReturnExpression))
                    return null;
                if (reference == null)
                    return constant;
                if (client.ReadsUnobserved && client.InfersCommittedParents
                    && client.TryGetValueOwnership(reference.valueId, ref node, out var owner)
                    && client.ReadTrackedReference(reference.valueId, ref node, owner)
                        is NumberMemberValue { valueType: null, value: double number })
                    return NSGetterEvaluator.CompareNumbers(op, number, threshold);
                return null;
            }
        }

        private static bool Evaluate(
            NeoClient client,
            LogicCondition condition,
            NeoDialogueContext dialogueContext,
            INeoDialogueMemoryStore? memoryStore)
        {
            var getter = Getter(condition);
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
