// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    internal static class NeoDialogueTextInterpolator
    {
        private const string VariableTokenPrefix = "{{neo-var:";
        private const string VariableTokenSuffix = "}}";

        internal static string Interpolate(
            NeoClient client,
            string text,
            string? textId,
            NeoDialogueContext dialogueContext,
            INeoDialogueMemoryStore? memoryStore,
            string ownerKind,
            string ownerId)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf(VariableTokenPrefix, StringComparison.Ordinal) < 0)
            {
                return text;
            }

            NeoTextTemplate template = Template(client, text, textId, ownerKind, ownerId);
            string[] literals = template.literals;
            TextVariable[] variables = template.variables;
            if (variables.Length == 0)
                return text;
            // One context serves every variable of this read.
            var ctx = NeoDialogueConditionEvaluator.BuildContext(client, dialogueContext, memoryStore);
            if (variables.Length == 1)
            {
                return string.Concat(
                    literals[0],
                    EvaluateVariable(variables[0], ctx, ownerKind, ownerId),
                    literals[1]);
            }

            string[] values = ArrayPool<string>.Shared.Rent(variables.Length);
            try
            {
                int length = literals[0].Length;
                for (int i = 0; i < variables.Length; i++)
                {
                    values[i] = EvaluateVariable(variables[i], ctx, ownerKind, ownerId);
                    length += values[i].Length + literals[i + 1].Length;
                }
                return string.Create(length, (literals, values), static (span, state) =>
                {
                    int position = 0;
                    for (int i = 0; i < state.literals.Length; i++)
                    {
                        if (i > 0)
                        {
                            string value = state.values[i - 1];
                            value.AsSpan().CopyTo(span.Slice(position));
                            position += value.Length;
                        }
                        string literal = state.literals[i];
                        literal.AsSpan().CopyTo(span.Slice(position));
                        position += literal.Length;
                    }
                });
            }
            finally
            {
                Array.Clear(values, 0, variables.Length);
                ArrayPool<string>.Shared.Return(values);
            }
        }

        /// <summary>
        /// The text's literals and variables, parsed on its first read and kept
        /// until its locale template changes.
        /// </summary>
        private static NeoTextTemplate Template(
            NeoClient client,
            string text,
            string? textId,
            string ownerKind,
            string ownerId)
        {
            if (textId == null)
                return Parse(text, null, ownerKind, ownerId);
            var templates = client.Localization.TextTemplates;
            // Locale templates are stable instances until the locale data changes.
            if (templates.TryGetValue(textId, out var cached) && ReferenceEquals(cached.source, text))
                return cached;
            var parsed = Parse(text, client.Localization.TextVariables(textId), ownerKind, ownerId);
            templates[textId] = parsed;
            return parsed;
        }

        private static NeoTextTemplate Parse(
            string text,
            IReadOnlyDictionary<string, TextVariable>? variables,
            string ownerKind,
            string ownerId)
        {
            var literals = new List<string>();
            var slots = new List<TextVariable>();
            int literalStart = 0;
            int index = 0;
            while (index < text.Length)
            {
                int tokenStart = text.IndexOf(VariableTokenPrefix, index, StringComparison.Ordinal);
                if (tokenStart < 0)
                    break;

                int idStart = tokenStart + VariableTokenPrefix.Length;
                int tokenEnd = text.IndexOf(VariableTokenSuffix, idStart, StringComparison.Ordinal);
                if (tokenEnd < 0)
                    break;

                string variableId = text.Substring(idStart, tokenEnd - idStart);
                literals.Add(text.Substring(literalStart, tokenStart - literalStart));
                slots.Add(Variable(variables, variableId, ownerKind, ownerId));
                index = tokenEnd + VariableTokenSuffix.Length;
                literalStart = index;
            }
            literals.Add(text.Substring(literalStart));
            return new NeoTextTemplate(text, literals.ToArray(), slots.ToArray());
        }

        private static TextVariable Variable(
            IReadOnlyDictionary<string, TextVariable>? variables,
            string variableId,
            string ownerKind,
            string ownerId)
        {
            if (string.IsNullOrEmpty(variableId)
                || variables == null
                || !variables.TryGetValue(variableId, out var variable))
            {
                throw new KeyNotFoundException(
                    $"Dialogue {ownerKind} '{ownerId}' references missing text variable '{variableId}'.");
            }

            if (variable.getter == null)
            {
                throw new NSGetterRuntimeError(
                    $"Dialogue text variable '{variableId}' on {ownerKind} '{ownerId}' has no compiled getter.");
            }
            return variable;
        }

        private static string EvaluateVariable(
            TextVariable variable,
            NSGetterEvaluator.Context ctx,
            string ownerKind,
            string ownerId)
        {
            // The context is this read's own, so the body binds its handlers
            // there instead of on a fork. They are immutable per client, so
            // binding them again for the next variable changes nothing.
            object? result = NSGetterEvaluator.Evaluate(variable.getter!, ctx, Array.Empty<object?>(), handlerFrame: -1);
            if (result is string text)
                return text;
            if (result is null)
            {
                throw new NSGetterRuntimeError(
                    $"Dialogue text variable '{variable.id}' on {ownerKind} '{ownerId}' returned null; expected string.");
            }
            throw new NSGetterRuntimeError(
                $"Dialogue text variable '{variable.id}' on {ownerKind} '{ownerId}' returned {ResultTypeName(result)}; expected string.");
        }

        private static string ResultTypeName(object value)
        {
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

    /// <summary>A text's literal runs around its variables: <c>literals.Length == variables.Length + 1</c>.</summary>
    internal sealed class NeoTextTemplate
    {
        internal readonly string source;
        internal readonly string[] literals;
        internal readonly TextVariable[] variables;

        internal NeoTextTemplate(string source, string[] literals, TextVariable[] variables)
        {
            this.source = source;
            this.literals = literals;
            this.variables = variables;
        }
    }
}
