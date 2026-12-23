// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Replaces a text's <c>{{neo-var:id}}</c> tokens with its variables'
    /// values. Dialogue text reads its dialogue's context; member text reads
    /// the instance that owns the string as <c>this</c>.
    /// </summary>
    internal static class NeoTextInterpolator
    {
        private const string VariableTokenPrefix = "{{neo-var:";
        private const string VariableTokenSuffix = "}}";

        internal static string InterpolateDialogue(
            NeoClient client,
            string text,
            string? textId,
            NeoDialogueContext dialogueContext,
            INeoDialogueMemoryStore? memoryStore,
            string ownerKind,
            string ownerId,
            string? optionId = null)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf(VariableTokenPrefix, StringComparison.Ordinal) < 0)
            {
                return client.Localization.FormatResolvedText(text);
            }

            if (optionId != null)
                ownerId = $"{ownerId}/{optionId}";
            NeoTextTemplate template = Template(client, text, textId, ownerKind, ownerId);
            if (template.variables.Length == 0)
                return client.Localization.FormatResolvedText(text);
            // One context serves every variable of this read.
            NSGetterEvaluator.Context ctx = NeoDialogueConditionEvaluator.RentContext(client, dialogueContext, memoryStore);
            string result = Fill(client, template, textId, null, ctx, ownerKind, ownerId);
            client.ReturnDirectFunctionContext(ctx, result);
            return template.arguments == null ? client.Localization.FormatResolvedText(result) : result;
        }

        /// <summary>
        /// A member string's text with the member's variables filled in, or
        /// its plain template when the text has no tokens. A Plain member's
        /// <paramref name="textId"/> is its literal. The member keeps
        /// each text's parse. A stored row's owner keeps the result, as a
        /// getter's memo does, until something a variable read changes or
        /// the locale does.
        /// </summary>
        internal static string InterpolateMember(
            NeoClient client,
            string textId,
            StringMember member,
            StringMemberValue row,
            in NeoTextOwner owner)
        {
            // A warm parse skips text resolution but still depends on its locale.
            long revision = member.Format == NeoStringFormatKind.Plain
                ? client.Localization.Revision
                : client.ReadLocalization().Revision;
            bool keeps = owner.Stored && !string.IsNullOrEmpty(row.id) && client.CanMemoizeGetters;
            string? ownerId = null;
            NeoValueOwnership ownerOwnership = default;
            NeoKeptText? kept = null;
            if (keeps)
            {
                // A shared row, such as a member default, keeps a text per owner.
                ownerId = owner.MemoOwnerId(out ownerOwnership);
                // The text the owner last kept names its parse, so reading
                // it again skips the member's lookup.
                kept = owner.KeptText(row.id, ownerId, ownerOwnership);
                if (kept is { entry: { forgotten: false } hit }
                    && ReferenceEquals(hit.scalar, kept)
                    && kept.Holds(member, textId, revision)
                    && client.HoldsCurrentReads(hit))
                {
                    client.ReplayGetterReads(hit);
                    return kept.text;
                }
            }
            // A parse for this locale skips the template lookup. The member's
            // last read text, often its default, skips hashing the id too.
            TextVariableTable table = member.textVariables!;
            NeoTextMemo? memo = table.lastMemo;
            if (memo is null || !ReferenceEquals(memo.textId, textId) || memo.revision != revision)
            {
                if (table.memos is not { } memos
                    || !memos.TryGetValue(textId, out memo)
                    || memo.revision != revision)
                {
                    memo = Prepare(client, textId, member, table);
                    // Resolving the text can load its locale.
                    revision = memo.revision;
                }
                table.lastMemo = memo;
            }
            // This locale's text may have no tokens.
            if (memo.template.variables.Length == 0)
                return memo.template.source;
            if (keeps)
                return InterpolateMemoized(client, member, row, memo, owner, ownerId, ownerOwnership, revision, kept);
            return owner.Reader is { } reader
                ? FillInReader(client, memo, owner, reader, member.name)
                : FillRented(client, memo, owner, member.name);
        }

        /// <summary>
        /// The table's parse of <paramref name="textId"/> for the current
        /// locale. A Plain member's literal is its own text and its own id.
        /// A token the table does not declare fails the read.
        /// </summary>
        // Out of line, so a read of a parsed text keeps its frame small.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static NeoTextMemo Prepare(NeoClient client, string textId, StringMember member, TextVariableTable table)
        {
            NeoLocalization localization = client.Localization;
            bool plain = member.Format == NeoStringFormatKind.Plain;
            string text = plain ? textId : localization.ResolveTextTemplate(textId);
            Dictionary<string, NeoTextMemo> memos = table.memos ??= new Dictionary<string, NeoTextMemo>(StringComparer.Ordinal);
            if (!memos.TryGetValue(textId, out NeoTextMemo? memo) || (!plain && !ReferenceEquals(memo.template.source, text)))
            {
                // A failed parse keeps nothing, so every read reports it.
                var template = Parse(text, textId, table, "member", member.name, !plain);
                memos[textId] = memo = new NeoTextMemo(textId, table, template);
            }
            memo.revision = localization.Revision;
            return memo;
        }

        // Out of line, so the read that cannot keep its text pays for none of this.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string InterpolateMemoized(
            NeoClient client,
            StringMember member,
            StringMemberValue row,
            NeoTextMemo memo,
            in NeoTextOwner owner,
            string? ownerId,
            NeoValueOwnership ownerOwnership,
            long revision,
            NeoKeptText? kept)
        {
            // An owner keys its text as it keys its getters, by the member. A
            // row that fixes its owner stands in for it. Built once: the key
            // hashes both its ids.
            var key = new NeoClient.GetterMemoKey(ownerOwnership, ownerId ?? row.id, member.id, owner.readOwnership);
            if (memo.TryRead(client, key, row.id, revision, owner, out string? read))
                return read;
            NeoClient.GetterCaptureFrame enclosing = client.BeginGetterReadCapture();
            string? result = null;
            try
            {
                if (member.Format != NeoStringFormatKind.Plain)
                    client.ReadLocalization();
                result = owner.Reader is { } reader
                    ? FillInReader(client, memo, owner, reader, member.name)
                    : FillRented(client, memo, owner, member.name);
            }
            finally
            {
                // Ending the capture hands what the read got through, failed
                // or not, to the enclosing one.
                memo.Remember(client, key, row.id, revision, owner, ownerId, ownerOwnership, result, client.EndGetterReadCapture(enclosing), kept);
            }
            return result;
        }

        private static string FillRented(NeoClient client, NeoTextMemo memo, in NeoTextOwner owner, string memberName)
        {
            var ctx = client.RentDirectFunctionContext(owner.ownership);
            ctx.BindThis(owner.ResolveThis(ctx, out object? identity));
            string result = Fill(client, memo.template, memo.textId, identity, ctx, "member", memberName);
            // A failed read drops its context instead of returning it.
            client.ReturnDirectFunctionContext(ctx, result);
            return result;
        }

        /// <summary>
        /// Fills the text in the context reading it, as that context runs a
        /// getter: in a frame of its own whose <c>this</c> is the owner. The
        /// frame starts an empty getter stack, so a variable that reads back
        /// into the text fails as a text cycle.
        /// </summary>
        private static string FillInReader(
            NeoClient client,
            NeoTextMemo memo,
            in NeoTextOwner owner,
            NSGetterEvaluator.Context reader,
            string memberName)
        {
            object? self = owner.ResolveThis(reader, out object? identity);
            int frame = reader.EnterGetter(client.EmptyCallFrames, self);
            try
            {
                return Fill(client, memo.template, memo.textId, identity, reader, "member", memberName, frame);
            }
            finally
            {
                reader.ExitFunction(frame);
            }
        }

        /// <summary>
        /// The text with each variable's value in its place: one run of the
        /// text's joined body, in the read's frame or on a context of the
        /// read's own (-1).
        /// </summary>
        private static string Fill(
            NeoClient client,
            NeoTextTemplate template,
            string? textId,
            object? owner,
            NSGetterEvaluator.Context ctx,
            string ownerKind,
            string ownerId,
            int frame = -1)
        {
            NeoOpenTexts reading = client.Localization.InterpolatingTexts;
            if (template.joined is { } joined)
            {
                int open = textId != null ? reading.Enter(textId, owner) : reading.Count;
                try
                {
                    string text = (string)NSGetterEvaluator.Evaluate(joined, ctx, Array.Empty<object?>(), frame)!;
                    reading.Close(open);
                    return text;
                }
                // The filter closes the text before any handler above runs.
                // Control faults keep their class. For an ordinary failure,
                // the variables run again below, each alone, which names
                // the one that failed. A text read inside this one that
                // failed has named its own, so its error passes through:
                // running again at every level would double the work at each.
                catch (Exception error) when (reading.Close(open)
                    && !IsNamed(error)
                    && NeoScriptErrorClassification.IsRewrappable(error))
                {
                }
            }
            return FillEach(client, template, textId, owner, ctx, ownerKind, ownerId, frame);
        }

        /// <summary>
        /// <see cref="Fill"/> for a text with no joined body, and for one
        /// whose joined body failed: each variable runs alone. One exception
        /// filter serves the whole read: it closes the text on the way out
        /// and renames a variable's failure.
        /// </summary>
        private static string FillEach(
            NeoClient client,
            NeoTextTemplate template,
            string? textId,
            object? owner,
            NSGetterEvaluator.Context ctx,
            string ownerKind,
            string ownerId,
            int frame)
        {
            NeoOpenTexts reading = client.Localization.InterpolatingTexts;
            int depth = textId != null ? reading.Enter(textId, owner) : reading.Count;
            TextVariable? evaluating = null;
            try
            {
                string[] literals = template.literals;
                TextVariable[] variables = template.variables;
                string text;
                if (template.arguments is { } arguments)
                {
                    var values = new Dictionary<string, object?>(variables.Length, StringComparer.Ordinal);
                    for (int i = 0; i < variables.Length; i++)
                    {
                        evaluating = variables[i];
                        object? value = Evaluate(evaluating, ctx, frame);
                        string display = value as string ?? Text(value, evaluating, textId, ownerKind, ownerId);
                        values.Add(arguments.names[i], i < arguments.namedCount ? ArgumentValue(evaluating, display) : display);
                        evaluating = null;
                    }
                    text = client.Localization.FormatNamedText(textId, arguments.format, values);
                }
                else if (variables.Length != 1)
                    text = Concat(template, ctx, textId, ownerKind, ownerId, frame, ref evaluating);
                else
                {
                    evaluating = variables[0];
                    object? value = Evaluate(evaluating, ctx, frame);
                    evaluating = null;
                    text = string.Concat(literals[0], value as string ?? Text(value, variables[0], textId, ownerKind, ownerId), literals[1]);
                }
                reading.Close(depth);
                return text;
            }
            // The filter runs before any handler above it, so the text is
            // closed before anything can read it again. Control faults keep
            // their class. An ordinary failure is renamed and keeps its
            // payload, so an authored catch still sees its error. One a
            // text read inside this one already named keeps that name.
            catch (Exception error) when (reading.Close(depth)
                && evaluating is not null
                && !IsNamed(error)
                && NeoScriptErrorClassification.IsRewrappable(error))
            {
                throw Renamed((NSGetterRuntimeError)error, evaluating, textId, ownerKind, ownerId);
            }
        }

        private static string Concat(
            NeoTextTemplate template,
            NSGetterEvaluator.Context ctx,
            string? textId,
            string ownerKind,
            string ownerId,
            int frame,
            ref TextVariable? evaluating)
        {
            string[] literals = template.literals;
            TextVariable[] variables = template.variables;
            string[] values = ArrayPool<string>.Shared.Rent(variables.Length);
            try
            {
                int length = literals[0].Length;
                for (int i = 0; i < variables.Length; i++)
                {
                    evaluating = variables[i];
                    object? value = Evaluate(evaluating, ctx, frame);
                    evaluating = null;
                    values[i] = value as string ?? Text(value, variables[i], textId, ownerKind, ownerId);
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

        // Text getters return invariant display strings. Only the compiler's
        // numeric source types opt into number and plural formatting. Strings
        // such as postal codes must keep their leading zeroes.
        private static object ArgumentValue(TextVariable variable, string display)
        {
            if (variable.typeInfo is PrimitiveTypeInfo type)
            {
                if (display.Length == 0 && type.type is MemberKind.Int or MemberKind.Float or MemberKind.Decimal)
                    return 0;
                if (type.type == MemberKind.Decimal && decimal.TryParse(display, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount))
                    return amount;
                if (type.type == MemberKind.Int && int.TryParse(display, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
                    return integer;
                if (type.type == MemberKind.Float && float.TryParse(display, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    return number;
            }
            return display;
        }

        // The body binds its handlers in the read's frame, or on a context
        // of the read's own (-1), instead of on a fork. They are immutable
        // per client, so binding them again for the next variable changes
        // nothing.
        private static object? Evaluate(TextVariable variable, NSGetterEvaluator.Context ctx, int frame) =>
            NSGetterEvaluator.Evaluate(variable.getter!, ctx, Array.Empty<object?>(), frame);

        private static NSGetterRuntimeError Renamed(
            NSGetterRuntimeError failure,
            TextVariable variable,
            string? textId,
            string ownerKind,
            string ownerId)
        {
            // The inner error lends its payload and NeoScript frames.
            return Named(new NSGetterRuntimeError(
                $"Text variable '{variable.id}' in text '{textId}' on {ownerKind} '{ownerId}' failed: {failure.DiagnosticMessage}",
                failure));
        }

        /// <summary>
        /// <paramref name="error"/>, a new error of a text's own, marked as
        /// naming that text. An error that wraps it keeps the mark, so it
        /// survives the frames between two texts. An authored catch that
        /// recovers, or throws an error of its own, leaves the next failure
        /// unmarked.
        /// </summary>
        internal static NSGetterRuntimeError Named(NSGetterRuntimeError error)
        {
            error.NamedByText = true;
            return error;
        }

        private static bool IsNamed(Exception error) =>
            error is NSGetterRuntimeError { NamedByText: true };

        /// <summary>A variable's value that isn't a string: null reads as empty text.</summary>
        private static string Text(
            object? value,
            TextVariable variable,
            string? textId,
            string ownerKind,
            string ownerId)
        {
            if (value is null)
                return string.Empty;
            throw Named(new NSGetterRuntimeError(
                $"Text variable '{variable.id}' in text '{textId}' on {ownerKind} '{ownerId}' returned {ResultTypeName(value)}; expected string."));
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
                return Parse(text, null, null, ownerKind, ownerId);
            var templates = client.Localization.TextTemplates;
            // Locale templates are stable instances until the locale data changes.
            if (templates.TryGetValue(textId, out var cached) && ReferenceEquals(cached.source, text))
                return cached;
            var parsed = Parse(text, textId, client.Localization.TextVariables(textId), ownerKind, ownerId);
            templates[textId] = parsed;
            return parsed;
        }

        private static NeoTextTemplate Parse(
            string text,
            string? textId,
            TextVariableTable? variables,
            string ownerKind,
            string ownerId, bool localized = true)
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
                slots.Add(Variable(variables, variableId, textId, ownerKind, ownerId));
                index = tokenEnd + VariableTokenSuffix.Length;
                literalStart = index;
            }
            literals.Add(text.Substring(literalStart));
            string[] runs = literals.ToArray();
            TextVariable[] read = slots.ToArray();
            NeoTextArguments? arguments;
            try
            {
                arguments = localized ? NeoTextArguments.Parse(text, read) : null;
            }
            catch (FormatException error)
            {
                throw Named(new NSGetterRuntimeError($"Text '{textId}' on {ownerKind} '{ownerId}': {error.Message}"));
            }
            return new NeoTextTemplate(text, runs, read, variables is null || arguments != null ? null : Join(runs, read, variables), arguments);
        }

        /// <summary>
        /// The text as one getter body: its literals joined with each
        /// variable's expression, as the compiler joins a getter written to
        /// build the same string. Null when the text has no variables, or
        /// one is not an expression that yields text; each then runs alone.
        /// </summary>
        private static FunctionWithReturnType? Join(
            string[] literals,
            TextVariable[] variables,
            TextVariableTable table)
        {
            if (variables.Length == 0)
                return null;
            Variable[]? parameters = variables[0].getter.parameters;
            NeoScriptScopeLayout layout = table.layout ??= new NeoScriptScopeLayout(parameters, Expressions(table));
            // The leading literal, empty or not, makes the sum a join.
            var parts = new List<Pointer>(literals.Length + variables.Length) { Literal(literals[0]) };
            for (int i = 0; i < variables.Length; i++)
            {
                FunctionWithReturnType getter = variables[i].getter;
                if (TextExpression(getter) is not { } expression || !Declares(layout, getter.parameters))
                    return null;
                parts.Add(Operand(expression, variables[i]));
                if (literals[i + 1].Length > 0)
                    parts.Add(Literal(literals[i + 1]));
            }
            return new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                parameters = parameters!,
                instructions = new Instruction[]
                {
                    new ReturnInstruction { type = InstructionKind.Return, pointer = Sum(parts.ToArray()) },
                },
                scopeLayout = layout,
            };
        }

        /// <summary>
        /// The expression a variable's body only returns, when it always
        /// yields text: a stringify, or an untyped sum with a text literal,
        /// which is how the compiler stringifies a variable.
        /// </summary>
        private static Pointer? TextExpression(FunctionWithReturnType getter)
        {
            if (getter.compilerRevision != FunctionWithReturnType.CurrentCompilerRevision
                || getter.generator is not null
                || getter.typeInfo is null
                || NeoScriptExecutor.CallbackExpression(getter) is not { } expression)
            {
                return null;
            }
            if (expression is StringifyPointer)
                return expression;
            return TextSum(expression) is { } operands && Array.Exists(operands, operand => TextLiteral(operand) is not null)
                ? expression
                : null;
        }

        /// <summary>The operands of an untyped sum, which joins when one is text; else null.</summary>
        private static Pointer[]? TextSum(Pointer expression) =>
            expression is OperationPointer
            {
                operation: ArithmeticOperation
                {
                    arithmetic: { type: ArithmeticOpKind.Addition, numeric: null, isDecimal: not true, pointers: { } operands }
                }
            }
                ? operands
                : null;

        /// <summary>The text of a text literal; else null.</summary>
        private static string? TextLiteral(Pointer pointer) =>
            pointer is ValuePointer { value: { typeInfo: PrimitiveTypeInfo { type: MemberKind.String }, value: JValue { Value: string text } } }
                ? text
                : null;

        /// <summary>
        /// What a variable adds to the joined sum. The compiler writes a
        /// variable as <c>"" + value</c>; text and a stringify join as the
        /// value itself. Any other value keeps its own sum, which formats a
        /// number without boxing it.
        /// </summary>
        private static Pointer Operand(Pointer expression, TextVariable variable)
        {
            if (TextSum(expression) is { Length: 2 } operands
                && TextLiteral(operands[0]) is { Length: 0 }
                && (operands[1] is StringifyPointer || variable.typeInfo is PrimitiveTypeInfo { type: MemberKind.String }))
            {
                return operands[1];
            }
            return expression;
        }

        private static Instruction[] Expressions(TextVariableTable table)
        {
            var returns = new List<Instruction>(table.Count);
            foreach (TextVariable variable in table.Values)
            {
                if (variable.getter is { instructions: { Length: 1 } body } && body[0] is ReturnInstruction)
                    returns.Add(body[0]);
            }
            return returns.ToArray();
        }

        /// <summary>Whether the layout's slots are exactly <paramref name="parameters"/>, in order.</summary>
        private static bool Declares(NeoScriptScopeLayout layout, Variable[]? parameters)
        {
            int count = parameters?.Length ?? 0;
            if (layout.Slots.Count != count)
                return false;
            for (int i = 0; i < count; i++)
            {
                if (!layout.Slots.TryGetValue(parameters![i].id, out int slot) || slot != i)
                    return false;
            }
            return true;
        }

        private static ValuePointer Literal(string text) =>
            new()
            {
                type = PointerKind.Value,
                value = new Value
                {
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true },
                    value = new JValue(text),
                },
            };

        private static OperationPointer Sum(Pointer[] operands) =>
            new()
            {
                type = PointerKind.Operation,
                operation = new ArithmeticOperation
                {
                    type = OperationKind.Arithmetic,
                    arithmetic = new ArithmeticOpInfo { type = ArithmeticOpKind.Addition, pointers = operands },
                },
            };

        private static TextVariable Variable(
            TextVariableTable? variables,
            string variableId,
            string? textId,
            string ownerKind,
            string ownerId)
        {
            if (string.IsNullOrEmpty(variableId))
            {
                throw Named(new NSGetterRuntimeError(
                    $"Text '{textId}' on {ownerKind} '{ownerId}' has a text variable token with no id."));
            }
            if (variables == null)
            {
                throw Named(new NSGetterRuntimeError(
                    $"Text '{textId}' on {ownerKind} '{ownerId}' references text variable '{variableId}', but declares no text variables."));
            }
            if (!variables.TryGetValue(variableId, out var variable))
            {
                throw Named(new NSGetterRuntimeError(
                    $"Text '{textId}' on {ownerKind} '{ownerId}' references missing text variable '{variableId}'."));
            }

            if (variable.getter == null)
            {
                throw Named(new NSGetterRuntimeError(
                    $"Text variable '{variableId}' in text '{textId}' on {ownerKind} '{ownerId}' has no compiled getter."));
            }
            return variable;
        }

        private static string ResultTypeName(object value)
        {
            if (value is bool)
                return "bool";
            if (value is double || value is float || value is int || value is long)
                return "number";
            if (value is object?[])
                return "list";
            if (value is IDictionary<string, object?>)
                return "object";
            return NeoDiagnostic.NameOf(value);
        }
    }

    /// <summary>
    /// Where a member string's variables find <c>this</c>: the instance that
    /// owns the string. Resolved only when the text has variables.
    /// </summary>
    internal readonly struct NeoTextOwner
    {
        private readonly NeoMemberString? node;
        private readonly MemberValue? row;
        private readonly NSGetterEvaluator.RowReference? receiver;
        private readonly object? thisValue;
        private readonly NSGetterEvaluator.Context? reader;
        private readonly bool hasThis;
        internal readonly NeoValueOwnership ownership;
        // The ownership the variables read under, which keys the kept text
        // as a getter's read ownership keys its memo.
        internal readonly NeoValueOwnership readOwnership;

        private NeoTextOwner(
            NeoMemberString? node,
            MemberValue? row,
            NSGetterEvaluator.RowReference? receiver,
            object? thisValue,
            bool hasThis,
            NeoValueOwnership ownership,
            NSGetterEvaluator.Context? reader = null)
        {
            this.node = node;
            this.row = row;
            this.receiver = receiver;
            this.thisValue = thisValue;
            this.hasThis = hasThis;
            this.ownership = ownership;
            this.reader = reader;
            readOwnership = reader is not null ? reader.valueOwnership : ownership;
        }

        /// <summary>A member wrapper's string: <c>this</c> is its nearest instance ancestor.</summary>
        internal static NeoTextOwner Of(NeoMemberString node) => new(node, null, null, null, false, node.ownership);

        /// <summary>
        /// A stored row's string: <c>this</c> is the instance that holds the
        /// row. <paramref name="reader"/> is the context reading the row, if any.
        /// </summary>
        internal static NeoTextOwner OfRow(MemberValue row, NeoValueOwnership ownership, NSGetterEvaluator.Context? reader = null) =>
            new(null, row, null, null, false, ownership, reader);

        /// <summary>
        /// A stored field's string read from <paramref name="receiver"/>:
        /// <c>this</c> is that instance, even when other instances read
        /// the same row, as they do a member's default.
        /// <paramref name="record"/> is the view of it the field was read
        /// from, if any, and <paramref name="reader"/> the context reading
        /// the field.
        /// </summary>
        internal static NeoTextOwner OfReceiver(
            NSGetterEvaluator.RowReference receiver,
            object? record,
            NeoValueOwnership ownership,
            NSGetterEvaluator.Context? reader = null) =>
            new(null, null, receiver, record, false, ownership, reader);

        /// <summary>
        /// A string whose <c>this</c> is already known, such as an object
        /// no row holds yet. <paramref name="reader"/> is the context
        /// reading the string.
        /// </summary>
        internal static NeoTextOwner OfThis(object? value, NeoValueOwnership ownership, NSGetterEvaluator.Context reader) =>
            new(null, null, null, value, true, ownership, reader);

        /// <summary>
        /// The context reading the string, where its variables run as a
        /// getter of the owner would. Null when the read rents a context of
        /// its own.
        /// </summary>
        internal NSGetterEvaluator.Context? Reader => reader;

        /// <summary>Whether the owner follows from where the string row is stored or read.</summary>
        internal bool Stored => node is not null || row is not null || receiver is not null;

        /// <summary>
        /// The id of the instance whose kept text this is, the receiver or
        /// the wrapper's parent, and the ownership that instance is read
        /// under. Many instances' fields share one default row, and a field
        /// that pins its storage is shared by its instance's views. Null
        /// when the row fixes its owner.
        /// </summary>
        internal string? MemoOwnerId(out NeoValueOwnership ownerOwnership)
        {
            if (receiver is not null)
            {
                ownerOwnership = receiver.ownership;
                return receiver.valueId;
            }
            if (node is not null && NodeOwner(node, out ownerOwnership) is { } parent)
                return parent.id;
            ownerOwnership = ownership;
            return null;
        }

        /// <summary>The text the owner last kept of the row, current or not, or null.</summary>
        internal NeoKeptText? KeptText(string rowId, string? ownerId, NeoValueOwnership ownerOwnership)
        {
            if (receiver is not null)
                return receiver.KeptText(rowId, readOwnership);
            return node?.KeptText is { } kept && kept.Keeps(rowId, ownerId, ownerOwnership) ? kept : null;
        }

        /// <summary>
        /// A receiver keeps a text per field row. A wrapper keeps the one
        /// it last read, whose kept text names its row and owner.
        /// </summary>
        internal void KeepText(string rowId, NeoKeptText text)
        {
            if (receiver is not null)
                receiver.KeepText(rowId, readOwnership, text);
            else if (node is not null)
                node.KeptText = text;
        }

        /// <summary>
        /// The owning instance, or null when the string has none, such as a
        /// static member's value. <paramref name="identity"/> is stable across
        /// reads of the same owner: its row, or the bound value itself.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal object? ResolveThis(NSGetterEvaluator.Context ctx, out object? identity)
        {
            if (hasThis)
            {
                identity = thisValue;
                return thisValue;
            }
            return ResolveOwner(ctx, out identity);
        }

        private object? ResolveOwner(NSGetterEvaluator.Context ctx, out object? identity)
        {
            if (receiver is not null)
            {
                var instance = ctx.client.ReadReplayReference(receiver.valueId, ref receiver.node, receiver.ownership) as ObjectMemberValue;
                identity = instance;
                if (instance is null)
                    return null;
                // The record the reader read the field from, or the same
                // view: the same member's, through the same node.
                return thisValue ?? NSGetterEvaluator.UnwrapRow(instance, ctx, receiver.ownership, receiver.member, receiver.node);
            }
            ObjectMemberValue? owner = null;
            NeoValueOwnership ownerOwnership = ownership;
            if (node is not null)
            {
                if (NodeOwner(node, out ownerOwnership) is { } parentRow)
                {
                    // The parent's node unwraps its row through the node's memo, as a getter's receiver does.
                    identity = parentRow;
                    return NSGetterEvaluator.UnwrapRow(parentRow, ctx, ownerOwnership, node.parent!.HeldValueNode(parentRow.id));
                }
                // A node outside its owner's tree finds the owner its row is stored under.
                owner = node.value is { } nodeRow ? RowOwner(nodeRow, node.ownership, ctx.client, out ownerOwnership) : null;
            }
            else if (row is not null)
            {
                owner = RowOwner(row, ownership, ctx.client, out ownerOwnership);
            }
            if (owner is null)
            {
                // A string no instance owns, such as a static's, is told
                // apart by its row: another's text can have the same id.
                identity = row ?? node?.value;
                return null;
            }
            identity = owner;
            return NSGetterEvaluator.UnwrapRow(owner, ctx, ownerOwnership, (NeoValueNode?)null);
        }

        // Texts with variables are fields of a class instance, never
        // collection entries, so the owner is the parent.
        private static ObjectMemberValue? NodeOwner(NeoMember node, out NeoValueOwnership ownership)
        {
            if (node.parent is { value: ObjectMemberValue { classId: not null } obj } parent)
            {
                ownership = parent.ownership;
                return obj;
            }
            ownership = node.ownership;
            return null;
        }

        private static ObjectMemberValue? RowOwner(MemberValue row, NeoValueOwnership ownership, NeoClient client, out NeoValueOwnership ownerOwnership)
        {
            ownerOwnership = ownership;
            NeoValueNode? parentNode = null;
            if (!client.TryFindOwnedParent(ownership, row.id, out string? parentId, out NeoValueOwnership parentOwnership)
                || client.ReadReplayReference(parentId, ref parentNode, parentOwnership) is not ObjectMemberValue { classId: not null } owner)
            {
                return null;
            }
            ownerOwnership = parentOwnership;
            return owner;
        }
    }

    /// <summary>
    /// The texts whose variables are being read, innermost last, each with
    /// the owner it reads. Reading a text again for the same owner before it
    /// finishes can never finish. The same text for another owner, such as a
    /// shared default reading its instance's parent, is ordinary recursion.
    /// </summary>
    internal sealed class NeoOpenTexts
    {
        /// <summary>Reads nested past this depth are a cycle the owner check missed.</summary>
        private const int MaxNestedTexts = 64;

        // Entries are structs, so storing one skips the covariant array store check.
        private Entry[] open = new Entry[4];

        internal int Count
        {
            get; private set;
        }

        /// <summary>Opens <paramref name="textId"/> for <paramref name="owner"/>; returns the depth to close back to.</summary>
        internal int Enter(string textId, object? owner)
        {
            int count = Count;
            for (int i = 0; i < count; i++)
            {
                if (ReferenceEquals(open[i].owner, owner) && open[i].textId == textId)
                    throw CycleError(i, textId);
            }
            if (count >= MaxNestedTexts)
            {
                throw NeoTextInterpolator.Named(new NSGetterRuntimeError(
                    $"Text '{textId}' nests more than {MaxNestedTexts} texts deep through its variables."));
            }
            if (count == open.Length)
                Array.Resize(ref open, count * 2);
            open[count] = new Entry(textId, owner);
            Count = count + 1;
            return count;
        }

        /// <summary>Closes every text opened since <paramref name="depth"/>. Always true, for an exception filter.</summary>
        internal bool Close(int depth)
        {
            for (int i = depth; i < Count; i++)
                open[i] = default;
            Count = depth;
            return true;
        }

        private readonly struct Entry
        {
            internal readonly string textId;
            internal readonly object? owner;

            internal Entry(string textId, object? owner)
            {
                this.textId = textId;
                this.owner = owner;
            }
        }

        private NSGetterRuntimeError CycleError(int start, string textId)
        {
            var chain = new List<string>(Count - start + 1);
            for (int i = start; i < Count; i++)
                chain.Add($"'{open[i].textId}'");
            chain.Add($"'{textId}'");
            return NeoTextInterpolator.Named(new NSGetterRuntimeError(
                $"Text '{textId}' reads itself through its variables: {string.Join(" -> ", chain)}."));
        }
    }

    /// <summary>
    /// One text's parse against its member's variables. Each owner keeps
    /// its filled text in the client's memo.
    /// </summary>
    internal sealed class NeoTextMemo
    {
        internal readonly string textId;
        // The table the template was parsed against, which keeps it.
        internal readonly TextVariableTable variables;
        internal readonly NeoTextTemplate template;
        // The locale revision the template is current for. Revisions are
        // unique across clients, so a member they share re-resolves for each.
        internal long revision;

        internal NeoTextMemo(string textId, TextVariableTable variables, NeoTextTemplate template)
        {
            this.textId = textId;
            this.variables = variables;
            this.template = template;
        }

        /// <summary>
        /// The text the client's memo keeps for the owner when nothing it
        /// read changed, the locale included. The owner's own kept text
        /// already missed. A hit reports those reads to an enclosing
        /// capture, as evaluating again would.
        /// </summary>
        internal bool TryRead(
            NeoClient reader,
            in NeoClient.GetterMemoKey key,
            string rowId,
            long localeRevision,
            in NeoTextOwner owner,
            [NotNullWhen(true)] out string? text)
        {
            if (reader.FindMemoizedGetter(key) is { scalar: NeoKeptText kept } hit
                && kept.Current(this, localeRevision))
            {
                owner.KeepText(rowId, kept);
                reader.ReplayGetterReads(hit);
                text = kept.text;
                return true;
            }
            text = null;
            return false;
        }

        /// <summary>
        /// Keeps <paramref name="result"/> in the memo, which forgets it once
        /// a read changes. The owner's last text, <paramref name="retired"/>,
        /// holds it when no memo entry holds that text any more.
        /// </summary>
        internal void Remember(
            NeoClient client,
            in NeoClient.GetterMemoKey key,
            string rowId,
            long localeRevision,
            in NeoTextOwner owner,
            string? ownerId,
            NeoValueOwnership ownerOwnership,
            string? result,
            NeoClient.GetterCaptureFrame capture,
            NeoKeptText? retired)
        {
            // A failed read keeps only what it read, so a watch hears the
            // change that lets it succeed.
            if (result is null)
            {
                if (client.CanMemoizeGetters)
                    client.MemoizeGetterReads(key, capture);
                else
                    client.RecycleGetterCapture(capture);
                return;
            }
            NeoKeptText text;
            if (retired is not null && !retired.Held)
            {
                text = retired;
                text.Refill(result, this, localeRevision);
            }
            else
                text = new NeoKeptText(result, this, localeRevision, rowId, ownerId, ownerOwnership);
            if (client.MemoizeGetter(key, text, null, capture) is { } entry)
            {
                text.entry = entry;
                owner.KeepText(rowId, text);
            }
        }
    }

    /// <summary>
    /// A kept text and what it was filled from. A variable can read another
    /// localized text, so the text holds only for the locale it was filled in.
    /// </summary>
    /// <remarks>
    /// One row's text for one owner, which keeps it: filling it again
    /// refills it once no memo entry holds it. The memo forgets an entry's
    /// result with the entry, and only <see cref="entry"/> can hold it, so
    /// nothing reads a text while it is refilled.
    /// </remarks>
    internal sealed class NeoKeptText
    {
        internal string text;
        // The parse it was filled from: a text, under one table of
        // variables. A member with another table parses its own; an override
        // shares its base's table, and so its parses.
        private NeoTextMemo parse;
        private long revision;
        // The row and owner it was filled for, so a wrapper can tell its own kept text.
        private readonly string rowId;
        private readonly string? ownerId;
        private readonly NeoValueOwnership ownerOwnership;
        // The memo entry that last took this text. It holds the text while
        // it remembers it.
        internal NeoClient.GetterMemoEntry? entry;

        internal NeoKeptText(string text, NeoTextMemo parse, long revision, string rowId, string? ownerId, NeoValueOwnership ownerOwnership)
        {
            this.text = text;
            this.parse = parse;
            this.revision = revision;
            this.rowId = rowId;
            this.ownerId = ownerId;
            this.ownerOwnership = ownerOwnership;
        }

        /// <summary>Whether a memo entry still holds this text.</summary>
        internal bool Held => entry is { forgotten: false } held && ReferenceEquals(held.scalar, this);

        internal void Refill(string text, NeoTextMemo parse, long revision)
        {
            this.text = text;
            if (!ReferenceEquals(this.parse, parse))
                this.parse = parse;
            this.revision = revision;
        }

        internal bool Current(NeoTextMemo parse, long localeRevision) =>
            revision == localeRevision && ReferenceEquals(this.parse, parse);

        /// <summary>Whether it was filled from <paramref name="textId"/> under the member's variables in this locale.</summary>
        internal bool Holds(StringMember member, string textId, long localeRevision) =>
            revision == localeRevision && ReferenceEquals(parse.variables, member.textVariables) && parse.textId == textId;

        internal bool Keeps(string rowId, string? ownerId, NeoValueOwnership ownerOwnership) =>
            this.rowId == rowId && this.ownerId == ownerId && this.ownerOwnership == ownerOwnership;
    }

    /// <summary>
    /// A localized template opts into named arguments with one or more
    /// leading [icu:name={{neo-var:id}}] declarations. Ordinary holes in
    /// its body are data too, so their values cannot inject format syntax.
    /// </summary>
    internal sealed class NeoTextArguments
    {
        private const string Prefix = "[icu:";
        private const string Token = "{{neo-var:";
        internal readonly string[] names;
        internal readonly int namedCount;
        internal readonly string format;

        private NeoTextArguments(string[] names, int namedCount, string format)
        {
            this.names = names;
            this.namedCount = namedCount;
            this.format = format;
        }

        internal static NeoTextArguments? Parse(string source, TextVariable[] variables)
        {
            int slots = variables.Length;
            if (!source.StartsWith(Prefix, StringComparison.Ordinal) || slots == 0)
                return null;
            var names = new string[slots];
            int cursor = ReadDeclarations(source, names, out int count);
            if (cursor == 0)
                return null;
            for (int i = 0; i < count; ++i)
                if (variables[i].typeInfo is EnumTypeInfo or LookupTypeInfo { entryTypeInfo: EnumTypeInfo })
                    throw new FormatException($"Use .ToString() for ICU argument '{names[i]}' to select by enum name across translations.");
            if (count == slots)
                return new NeoTextArguments(names, slots, source.Substring(cursor));
            var body = new StringBuilder();
            for (int i = count; i < slots; i++)
            {
                int start = source.IndexOf(Token, cursor, StringComparison.Ordinal);
                body.Append(source, cursor, start - cursor);
                names[i] = "__neo" + i.ToString(CultureInfo.InvariantCulture);
                body.Append('{').Append(names[i]).Append('}');
                cursor = source.IndexOf("}}", start + Token.Length, StringComparison.Ordinal) + 2;
            }
            return new NeoTextArguments(names, count, body.Append(source, cursor, source.Length - cursor).ToString());
        }

        internal static int ReadDeclarations(string source) => ReadDeclarations(source, null, out _);

        private static int ReadDeclarations(string source, string[]? names, out int index)
        {
            int cursor = 0;
            index = 0;
            HashSet<string>? seen = null;
            while (source.AsSpan(cursor).StartsWith(Prefix.AsSpan(), StringComparison.Ordinal))
            {
                int start = cursor + Prefix.Length;
                int end = start;
                while (end < source.Length && (source[end] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' ||
                    (end > start && source[end] is >= '0' and <= '9')))
                    end++;
                if (end == start || !source.AsSpan(end).StartsWith(("=" + Token).AsSpan(), StringComparison.Ordinal))
                    break;
                int id = end + 1 + Token.Length;
                int close = source.IndexOf('}', id);
                if (close <= id || !source.AsSpan(close).StartsWith("}}]".AsSpan(), StringComparison.Ordinal))
                    break;
                if (names != null)
                {
                    string name = source.Substring(start, end - start);
                    if (name.StartsWith("__neo", StringComparison.Ordinal) || !(seen ??= new HashSet<string>(StringComparer.Ordinal)).Add(name))
                        throw new FormatException($"Invalid or duplicate ICU argument '{name}'.");
                    names[index++] = name;
                }
                cursor = close + 3;
            }
            return cursor;
        }
    }

    /// <summary>A text's literal runs around its variables: <c>literals.Length == variables.Length + 1</c>.</summary>
    internal sealed class NeoTextTemplate
    {
        internal readonly string source;
        internal readonly string[] literals;
        internal readonly TextVariable[] variables;
        // The whole text as one getter body, or null when its variables run each alone.
        internal readonly FunctionWithReturnType? joined;

        internal readonly NeoTextArguments? arguments;

        internal NeoTextTemplate(string source, string[] literals, TextVariable[] variables, FunctionWithReturnType? joined, NeoTextArguments? arguments)
        {
            this.arguments = arguments;
            this.source = source;
            this.literals = literals;
            this.variables = variables;
            this.joined = joined;
        }
    }
}
