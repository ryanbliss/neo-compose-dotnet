// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime.NeoScript
{
    public static partial class NSGetterEvaluator
    {
        // A selection over a fixed table depends on the table and the one
        // scalar supplied by the caller. Keep one answer per script function.
        internal sealed class AssetSelection
        {
            private static readonly AssetSelection None = new();
            private Instruction[]? source;
            private KeyOfPointer? list;
            private Pointer? argument;
            private string? itemClass;
            private object? table, key, answer;
            private int epoch;

            internal static AssetSelection Analyze(FunctionWithReturnType action)
            {
                var instructions = action.instructions;
                if (instructions.Length == 2 && instructions[0] is ForEachInstruction early)
                    return Lookup(instructions, early);
                if (instructions.Length != 3
                    || instructions[0] is not VariableInstruction { variable.pointer: ValuePointer { primitiveResolved: true, primitive: null } } init
                    || instructions[1] is not ForEachInstruction loop
                    || loop.collectionTypeInfo.type != MemberKind.List
                    || loop.collectionPointer is not KeyOfPointer { keyOf.pointer: VariablePointer { variableId: "__this__" } } collection
                    || !Stored(collection)
                    || loop.instructions.Length != 1
                    || loop.instructions[0] is not IfInstruction { branches.Length: 1, elseInstructions: null } test
                    || test.branches[0].instructions.Length != 1
                    || test.branches[0].instructions[0] is not AssignInstruction
                    { bindings: null, operatorValue: "=", target.pointer: VariablePointer lhs, pointer: VariablePointer rhs }
                    || rhs.variableId != loop.binding.id || lhs.variableId != init.variable.id
                    || instructions[2] is not ReturnInstruction { pointer: VariablePointer returned } || returned.variableId != lhs.variableId)
                    return None;
                string item = loop.binding.id;
                string best = lhs.variableId;
                var plan = new AssetSelection { source = instructions, list = collection };
                bool Inspect(Pointer op)
                {
                    if (op is KeyOfPointer field)
                    {
                        if (field == collection)
                            return false;
                        if (!Stored(field) || field.keyOf.resolvedMembers!.entry?.member is not (Json.IntMember or Json.FloatMember)
                            || field.keyOf.pointer is not VariablePointer receiver)
                            return true;
                        if (receiver.variableId == "__arg_0__" && plan.argument == null)
                            plan.argument = field;
                        else if (receiver.variableId != item && receiver.variableId != best || !plan.AssetColumn(field))
                            return true;
                        return false;
                    }
                    if (op is VariablePointer local)
                        return local.variableId != item && local.variableId != best
                            && local != collection.keyOf.pointer && local != (plan.argument as KeyOfPointer)?.keyOf.pointer;
                    return op is not (ValuePointer or OperationPointer { operation: BooleanOperation });
                }
                // Reading a cache key must not evaluate a short-circuited operand.
                var first = test.branches[0].expression.condition.operand1;
                while (first is OperationPointer { operation: BooleanOperation operation })
                    first = operation.expression.condition.operand1;
                return NeoScriptIrWalker.AnyPointer(instructions, Inspect) || plan.argument == null || first != plan.argument
                    ? None : plan;
            }

            // Only a result returned inside the loop depends exclusively
            // on the matching row. The fallback is arbitrary script.
            private static AssetSelection Lookup(Instruction[] instructions, ForEachInstruction loop)
            {
                if (loop.collectionTypeInfo.type != MemberKind.List
                    || loop.collectionPointer is not KeyOfPointer collection || !Stored(collection)
                    || collection.keyOf.pointer is not VariablePointer { variableId: "__this__" }
                        && !(collection.keyOf.pointer is KeyOfPointer { keyOf.pointer: VariablePointer { variableId: "__this__" } } owner && Stored(owner))
                    || loop.instructions.Length != 1
                    || loop.instructions[0] is not IfInstruction { branches.Length: 1, elseInstructions: null } test
                    || test.branches[0].expression is not { connective: null, condition: { type: "equalTo", operand1: KeyOfPointer field, operand2: VariablePointer { variableId: "__arg_0__" } arg } }
                    || test.branches[0].instructions.Length != 1
                    || test.branches[0].instructions[0] is not ReturnInstruction { pointer: KeyOfPointer output }
                    || !Column(field) || !Column(output))
                    return None;
                var plan = new AssetSelection { source = instructions, list = collection, argument = arg };
                return plan.AssetColumn(field) && plan.AssetColumn(output) ? plan : None;

                bool Column(KeyOfPointer field) => field.keyOf.pointer is VariablePointer r && r.variableId == loop.binding.id
                    && Stored(field) && field.keyOf.resolvedMembers!.entry?.member is Json.EnumMember or Json.IntMember or Json.FloatMember;
            }

            private bool AssetColumn(KeyOfPointer field)
            {
                var target = field.keyOf.resolvedMembers!;
                itemClass ??= target.classNode.Id;
                return itemClass == target.classNode.Id &&
                    NeoMemberStorageResolution.ChildOwnership(target.entry!.member!.Storage, NeoValueOwnership.Asset) == NeoValueOwnership.Asset;
            }

            // A fixed list can still point at writable rows or subclasses with
            // different columns. Prove the entire table once for each array.
            private bool FixedTable(object? rows, Context ctx)
            {
                if (rows is not object?[] ids || FindRowReference(rows, ctx) is not { } reference ||
                    reference.CollectionMember(ctx.client) is not ListMember ||
                    reference.EntryMember(ctx.client) is not ClassMember member ||
                    ctx.client.ChildOwnership(member, NeoValueOwnership.Asset) != NeoValueOwnership.Asset)
                    return false;
                foreach (var value in ids)
                {
                    if (value is not string id || !ctx.client.values.TryGetValue(id, out var item)
                        || item is not ObjectMemberValue || item.classId != itemClass)
                        return false;
                }
                return true;
            }

            private static bool Stored(KeyOfPointer field) =>
                field.keyOf.key is ValuePointer { primitive: string name }
                && field.keyOf.resolvedMembers is { plain: true, next: null } site && name == site.schemaKey;

            private bool Inputs(FunctionWithReturnType action, NeoScriptScope scope, Context ctx, out object? rows, out object? scalar)
            {
                rows = scalar = null;
                if (source != action.instructions || !action.HasValidatedBody || !ctx.client.ReadsUnobserved || ctx.client.IsReplayingVirtualInstance ||
                    ctx.client.HasPendingScriptWrites || ctx.client.HoldsScriptAliases || !ReferenceEquals(ctx.client.SchemaResolution, list!.keyOf.resolvedMembers?.schemaResolution))
                    return false;
                if (!Read(list, scope, ctx, out rows) || rows == null
                    || FindRowReference(rows, ctx) is not { ownership: NeoValueOwnership.Asset })
                    return false;
                if (argument is VariablePointer input)
                {
                    if (scope.TryReadOwnNumber(input, out double number))
                    {
                        scalar = NeoNumbers.Box(number);
                        return true;
                    }
                    if (!scope.TryReadSlotValue(input, out scalar))
                        return false;
                    if (scalar is object?[] { Length: 1 } options)
                        scalar = options[0];
                    return scalar is string or double;
                }
                return Read((KeyOfPointer)argument!, scope, ctx, out scalar) && scalar is double;
            }

            private static bool Read(KeyOfPointer field, NeoScriptScope scope, Context ctx, out object? value)
            {
                value = null;
                object? owner;
                if (field.keyOf.pointer is KeyOfPointer parent)
                {
                    if (!Read(parent, scope, ctx, out owner))
                        return false;
                }
                else if (!scope.TryReadOwnValue((VariablePointer)field.keyOf.pointer, out owner))
                    return false;
                return owner is NeoObjectRecord { HasLocalFields: false, reference: { } row } record && record.referenceIndex == ctx.rowReverseIndex
                    && field.keyOf.key is ValuePointer { primitive: string name }
                    && TryReadStoredField(record, row, record.Source, field.keyOf, name, ctx, out value);
            }

            internal bool TryEvaluate(FunctionWithReturnType action, NeoScriptScope scope, Context ctx, out object? result)
            {
                result = answer;
                return table != null && epoch == ctx.client.ValuePartitionEpoch &&
                    (answer is not NeoObjectRecord record || (!record.HasLocalFields && record.valueOwnership == NeoValueOwnership.Asset && record.referenceIndex == ctx.rowReverseIndex)) &&
                    Inputs(action, scope, ctx, out var rows, out var scalar) && ReferenceEquals(table, rows) &&
                    (scalar is string text && key is string old && text == old || scalar is double number && key is double previous && previous == number);
            }

            internal void Remember(FunctionWithReturnType action, NeoScriptScope scope, Context ctx, object? result, bool returnedFromLoop)
            {
                if (argument is VariablePointer ? !returnedFromLoop || result is not double
                    : result is not NeoObjectRecord { reference.ownership: NeoValueOwnership.Asset })
                    return;
                if (!Inputs(action, scope, ctx, out var rows, out var scalar))
                    return;
                if ((!ReferenceEquals(table, rows) || epoch != ctx.client.ValuePartitionEpoch) && !FixedTable(rows, ctx))
                    return;
                table = rows;
                key = scalar;
                answer = result;
                epoch = ctx.client.ValuePartitionEpoch;
            }
        }
    }
}
