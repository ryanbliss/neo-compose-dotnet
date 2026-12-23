// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>
    /// Traverses deserialized NeoScript IR without inspecting literal payloads.
    /// </summary>
    internal static class NeoScriptIrWalker
    {
        internal static bool AnyPointer(
            Instruction[]? instructions,
            Func<Pointer, bool> predicate)
        {
            foreach (Instruction instruction in instructions ?? Array.Empty<Instruction>())
            {
                if (AnyPointer(instruction, predicate))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Whether an instruction may call a Function, run an object
        /// initializer or an increment anywhere in it, nested bodies included. IR the walker
        /// does not know counts as calling.
        /// </summary>
        internal static bool MayCall(Instruction instruction)
        {
            try
            {
                if (instruction is CollectionCallInstruction { equality: not null } or CollectionCallInstruction { ordering: not null })
                    return true;
                if (instruction is ForEachInstruction { collectionTypeInfo: { type: MemberKind.Interface or MemberKind.Class } })
                    return true;
                return AnyPointer(instruction, IsCall);
            }
            catch (NotSupportedException)
            {
                return true;
            }
        }

        private static readonly Func<Pointer, bool> IsCall =
            pointer => pointer is FunctionPointer { function: ContainsFunction { info: { equality: not null } } or IndexOfFunction { info: { equality: not null } } or CollectionQueryFunction { info: { equality: not null } or { ordering: not null } } }
                or GlobalizationMemberPointer { member: "GetInstance" }
                or PrimitiveMemberPointer { member: "ToString" or "Parse" or "TryParse" }
                or CallFunctionPointer or ObjectInitializerPointer or IncrementPointer or SequenceConversionPointer { operation: not "retainCollectionType" };

        private static bool AnyPointer(
            Instruction instruction,
            Func<Pointer, bool> predicate)
        {
            switch (instruction)
            {
                case DebugInstruction debug:
                    return AnyPointer(debug.message, predicate) || (debug.condition is not null && AnyPointer(debug.condition, predicate));
                case VariableInstruction variable:
                    return AnyPointer(variable.variable.pointer, predicate);
                case IfInstruction conditional:
                    foreach (ConditionalBranch branch in
                        conditional.branches ?? Array.Empty<ConditionalBranch>())
                    {
                        if (AnyPointer(branch.expression, predicate)
                            || AnyPointer(branch.instructions, predicate))
                            return true;
                    }
                    return AnyPointer(conditional.elseInstructions, predicate);
                case YieldReturnInstruction yielded:
                    return AnyPointer(yielded.pointer, predicate);
                case YieldBreakInstruction:
                    return false;
                case ReturnInstruction result:
                    return result.pointer is not null
                        && AnyPointer(result.pointer, predicate);
                case ThrowInstruction thrown:
                    return AnyPointer(thrown.pointer, predicate);
                case AssignInstruction assign:
                    foreach (Variable binding in assign.bindings ?? Array.Empty<Variable>())
                        if (AnyPointer(binding.pointer, predicate))
                            return true;
                    return AnyPointer(assign.target.pointer, predicate)
                        || AnyPointer(assign.pointer, predicate);
                case CollectionCallInstruction collectionCall:
                    if (AnyPointer(collectionCall.target.pointer, predicate))
                        return true;
                    return Optional(collectionCall.equality?.comparer, predicate)
                        || Optional(collectionCall.ordering?.comparer, predicate)
                        || Optional(collectionCall.index, predicate) || Optional(collectionCall.count, predicate)
                        || AnyPointer(collectionCall.args, predicate) || (collectionCall.comparison is not null && AnyPointer(collectionCall.comparison.instructions, predicate));
                case FunctionCallInstruction functionCall:
                    return AnyPointer(functionCall.call, predicate);
                case WhileInstruction loop:
                    return AnyPointer(loop.condition, predicate)
                        || AnyPointer(loop.instructions, predicate);
                case ForInstruction loop:
                    return AnyPointer(loop.initializer.pointer, predicate)
                        || AnyPointer(loop.condition, predicate)
                        || AnyPointer(loop.iterator, predicate)
                        || AnyPointer(loop.instructions, predicate);
                case ForEachInstruction loop:
                    return AnyPointer(loop.collectionPointer, predicate)
                        || AnyPointer(loop.instructions, predicate);
                case SwitchInstruction selection:
                    if (AnyPointer(selection.selector, predicate))
                        return true;
                    foreach (SwitchSection section in
                        selection.sections ?? Array.Empty<SwitchSection>())
                    {
                        if (AnyPointer(section.instructions, predicate))
                            return true;
                    }
                    return AnyPointer(selection.defaultInstructions, predicate);
                case TryInstruction guarded:
                    if (AnyPointer(guarded.instructions, predicate))
                        return true;
                    foreach (CatchClause clause in
                        guarded.catches ?? Array.Empty<CatchClause>())
                    {
                        if ((clause.filter is not null
                                && AnyPointer(clause.filter, predicate))
                            || AnyPointer(clause.instructions, predicate))
                            return true;
                    }
                    return AnyPointer(guarded.finallyInstructions, predicate);
                case ActionListenerInstruction listener:
                    return AnyPointer(listener.target.pointer, predicate)
                        || AnyPointer(listener.listener, predicate);
                case ChangeListenerEditInstruction listener:
                    return listener.target.owner is not null && AnyPointer(listener.target.owner, predicate)
                        || AnyPointer(listener.listener, predicate);
                case ClearChangeListenersInstruction clear:
                    return clear.target.owner is not null && AnyPointer(clear.target.owner, predicate);
                case BreakInstruction:
                case ContinueInstruction:
                case RethrowInstruction:
                    return false;
                default:
                    throw new NotSupportedException(
                        $"Unsupported NeoScript instruction {NeoDiagnostic.NameOf(instruction)}.");
            }
        }

        private static bool AnyPointer(
            BooleanExpression expression,
            Func<Pointer, bool> predicate)
        {
            if (AnyPointer(expression.condition.operand1, predicate)
                || AnyPointer(expression.condition.operand2, predicate))
                return true;
            return expression.connective is not null
                && AnyPointer(expression.connective.to, predicate);
        }

        private static bool AnyPointer(
            Pointer[]? pointers,
            Func<Pointer, bool> predicate)
        {
            foreach (Pointer pointer in pointers ?? Array.Empty<Pointer>())
            {
                if (AnyPointer(pointer, predicate))
                    return true;
            }
            return false;
        }

        private static bool Optional(Pointer? pointer, Func<Pointer, bool> predicate) =>
            pointer is not null && AnyPointer(pointer, predicate);

        internal static bool AnyPointer(
            Pointer pointer,
            Func<Pointer, bool> predicate)
        {
            if (predicate(pointer))
                return true;
            switch (pointer)
            {
                case OperationPointer operation:
                    return AnyPointer(operation.operation, predicate);
                case FunctionPointer function:
                    return AnyPointer(function.function, predicate);
                case KeyOfPointer keyOf:
                    return AnyPointer(keyOf.keyOf.pointer, predicate)
                        || AnyPointer(keyOf.keyOf.key, predicate);
                case ListLiteralPointer list:
                    return AnyPointer(list.entries, predicate);
                case CollectionComparerPointer comparer:
                    return Optional(comparer.collection, predicate);
                case DictLiteralPointer dictionary:
                    if (Optional(dictionary.capacity, predicate) || Optional(dictionary.copyFrom, predicate)
                        || Optional(dictionary.equality?.comparer, predicate))
                        return true;
                    foreach (DictLiteralPair entry in
                        dictionary.entries ?? Array.Empty<DictLiteralPair>())
                    {
                        if (AnyPointer(entry.key, predicate)
                            || AnyPointer(entry.value, predicate))
                            return true;
                    }
                    return false;
                case ForceUnwrapPointer unwrap:
                    return AnyPointer(unwrap.pointer, predicate);
                case RowOfPointer rowOf:
                    return AnyPointer(rowOf.place, predicate);
                case DerefPointer deref:
                    return AnyPointer(deref.pointer, predicate);
                case IsCheckPointer check:
                    return AnyPointer(check.pointer, predicate);
                case TypeParameterStaticPointer staticCall:
                    foreach (Pointer argument in staticCall.operation.args ?? System.Array.Empty<Pointer>())
                        if (AnyPointer(argument, predicate))
                            return true;
                    return false;
                case LetPointer let:
                    foreach (Variable binding in let.bindings)
                        if (AnyPointer(binding.pointer, predicate))
                            return true;
                    return AnyPointer(let.pointer, predicate);
                case GlobalizationMemberPointer globalization:
                    return globalization.receiver is not null && AnyPointer(globalization.receiver, predicate)
                        || AnyPointer(globalization.args, predicate);
                case PrimitiveMemberPointer primitive:
                    return primitive.receiver is not null && AnyPointer(primitive.receiver, predicate)
                        || AnyPointer(primitive.args, predicate);
                case CallGetterPointer getter:
                    return AnyPointer(getter.receiver, predicate);
                case MemberTargetPointer target:
                    return AnyPointer(target.receiver, predicate);
                case CoalescePointer coalesce:
                    return AnyPointer(coalesce.left, predicate)
                        || AnyPointer(coalesce.right, predicate);
                case ObjectInitializerPointer initializer:
                    return AnyPointer(initializer.receiver.pointer, predicate)
                        || AnyPointer(initializer.assignments, predicate);
                case OutPointer output:
                    foreach (Variable binding in output.bindings ?? System.Array.Empty<Variable>())
                        if (AnyPointer(binding.pointer, predicate))
                            return true;
                    return output.target is not null && AnyPointer(output.target.pointer, predicate);
                case IncrementPointer increment:
                    return AnyPointer(increment.assign, predicate)
                        || AnyPointer(increment.result, predicate);
                case SwitchExpressionPointer selection:
                    if (AnyPointer(selection.selector, predicate))
                        return true;
                    foreach (SwitchExpressionArm arm in selection.arms)
                    {
                        if (arm.guard is not null && AnyPointer(arm.guard, predicate))
                            return true;
                        if (AnyPointer(arm.value, predicate))
                            return true;
                    }
                    return false;
                case RangePointer range:
                    return AnyPointer(range.start, predicate) || AnyPointer(range.end, predicate);
                case SequenceConversionPointer conversion:
                    return AnyPointer(conversion.pointer, predicate);
                case ConditionalPointer conditional:
                    return AnyPointer(conditional.condition, predicate)
                        || AnyPointer(conditional.whenTrue, predicate)
                        || AnyPointer(conditional.whenFalse, predicate);
                case DelegateClosurePointer closure:
                    return Optional(closure.target, predicate) || AnyPointer(closure.captures, predicate)
                        || AnyPointer(closure.action.instructions, predicate);
                case ToBoolPointer boolean:
                    return AnyPointer(boolean.pointer, predicate);
                case StringifyPointer stringify:
                    return AnyPointer(stringify.pointer, predicate);
                case TileConvertPointer convert:
                    return AnyPointer(convert.receiverPointer, predicate)
                        || (convert.targetPointer is not null && AnyPointer(convert.targetPointer, predicate));
                case CallFunctionPointer call:
                    return AnyPointer(call.receiver, predicate)
                        || AnyPointer(call.args, predicate);
                case CallDelegatePointer call:
                    return AnyPointer(call.@delegate, predicate)
                        || AnyPointer(call.args, predicate);
                case CallActionPointer call:
                    return AnyPointer(call.action, predicate)
                        || AnyPointer(call.args, predicate);
                case FunctionErrorCheckPointer errorCheck:
                    return AnyPointer(errorCheck.call, predicate);
                case BoxPointer box:
                    return AnyPointer(box.pointer, predicate);
                case FormatPointer format:
                    return AnyPointer(format.pointer, predicate);
                case CastPointer cast:
                    return AnyPointer(cast.pointer, predicate);
                case ConvertPointer convert:
                    return AnyPointer(convert.pointer, predicate);
                case ObjectMemberPointer member:
                    return (member.receiver is not null && AnyPointer(member.receiver, predicate))
                        || AnyPointer(member.args, predicate);
                case TypeMemberPointer member:
                    return AnyPointer(member.receiver, predicate)
                        || AnyPointer(member.args, predicate);
                case DefaultPointer:
                case TypeOfPointer:
                case NewObjectPointer:
                case ReferencePointer:
                case VariablePointer:
                case ValuePointer:
                case StaticMemberPointer:
                case VariantPointer:
                    return false;
                default:
                    throw new NotSupportedException(
                        $"Unsupported NeoScript pointer {NeoDiagnostic.NameOf(pointer)}.");
            }
        }

        private static bool AnyPointer(
            CallReceiver receiver,
            Func<Pointer, bool> predicate) =>
            !receiver.IsStatic
            && receiver.pointer is not null
            && AnyPointer(receiver.pointer, predicate);

        private static bool AnyPointer(
            Operation operation,
            Func<Pointer, bool> predicate) => operation switch
            {
                ArithmeticOperation arithmetic =>
                    AnyPointer(arithmetic.arithmetic.pointers, predicate),
                BooleanOperation boolean =>
                    AnyPointer(boolean.expression, predicate),
                _ => throw new NotSupportedException(
                    $"Unsupported NeoScript operation {NeoDiagnostic.NameOf(operation)}."),
            };

        private static bool AnyPointer(
            Function function,
            Func<Pointer, bool> predicate)
        {
            switch (function)
            {
                case WorldLayerFunction layer:
                    return AnyPointer(layer.info.receiverPointer, predicate);
                case ClassCloneFunction clone:
                    return AnyPointer(clone.info.receiverPointer, predicate);
                case ClassConstructorFunction constructor:
                    return AnyPointer(constructor.info.fields, predicate);
                case DeclaredConstructorFunction constructor:
                    foreach (DeclaredConstructorArgument argument in
                        constructor.info.args ?? Array.Empty<DeclaredConstructorArgument>())
                    {
                        if (AnyPointer(argument.valuePointer, predicate))
                            return true;
                    }
                    return AnyPointer(constructor.info.fields, predicate);
                case SelectFunction select:
                    return AnyPointer(select.info.collectionPointer, predicate)
                        || AnyPointer(select.info.function.instructions, predicate);
                case CollectionBuiltinFunction builtin:
                    return AnyPointer(builtin.info.target.pointer, predicate) || AnyPointer(builtin.info.args, predicate);
                case CollectionQueryFunction query:
                    return Optional(query.info.capacity, predicate) || Optional(query.info.equality?.comparer, predicate)
                        || Optional(query.info.ordering?.comparer, predicate) || AnyPointer(query.info.collectionPointer, predicate)
                        || (query.info.countPointer is not null && AnyPointer(query.info.countPointer, predicate))
                        || (query.info.otherPointer is not null && AnyPointer(query.info.otherPointer, predicate))
                        || (query.info.seedPointer is not null && AnyPointer(query.info.seedPointer, predicate))
                        || (query.info.valueFunction is not null && AnyPointer(query.info.valueFunction.instructions, predicate))
                        || (query.info.function is not null && AnyPointer(query.info.function.instructions, predicate));
                case WhereFunction where:
                    return AnyPointer(where.info.collectionPointer, predicate)
                        || AnyPointer(where.info.function.instructions, predicate);
                case FirstFunction first:
                    return AnyPointer(first.info.collectionPointer, predicate)
                        || (first.info.function is not null
                            && AnyPointer(first.info.function.instructions, predicate));
                case FirstOrDefaultFunction first:
                    return AnyPointer(first.info.collectionPointer, predicate)
                        || (first.info.function is not null
                            && AnyPointer(first.info.function.instructions, predicate));
                case CountFunction count:
                    return AnyPointer(count.info.collectionPointer, predicate)
                        || (count.info.function is not null
                            && AnyPointer(count.info.function.instructions, predicate));
                case ContainsFunction contains:
                    return Optional(contains.info.equality?.comparer, predicate) || AnyPointer(contains.info.collectionPointer, predicate)
                        || AnyPointer(contains.info.valuePointer, predicate);
                case IndexOfFunction indexOf:
                    return Optional(indexOf.info.equality?.comparer, predicate) || AnyPointer(indexOf.info.collectionPointer, predicate)
                        || AnyPointer(indexOf.info.valuePointer, predicate);
                case VisitCountFunction visitCount:
                    return AnyPointer(visitCount.info.pointer, predicate);
                case HasVisitedFunction hasVisited:
                    return AnyPointer(hasVisited.info.pointer, predicate);
                case DialogueGroupFunction group:
                    return (group.info.valuePointer is not null
                            && AnyPointer(group.info.valuePointer, predicate))
                        || (group.info.valuePointers is { } inputs && AnyPointer(inputs, predicate))
                        || (group.info.onFinishPointer is not null
                            && AnyPointer(group.info.onFinishPointer, predicate));
                case DialogueFunction dialogue:
                    return AnyPointer(dialogue.info.dialogueIdPointer, predicate)
                        || (dialogue.info.onFinishPointer is not null
                            && AnyPointer(dialogue.info.onFinishPointer, predicate));
                case TupleCreateFunction tuple:
                    return AnyPointer(tuple.info.elementPointers, predicate);
                case TupleElementFunction tuple:
                    return AnyPointer(tuple.info.tuplePointer, predicate);
                case TupleEqualFunction tuple:
                    return Optional(tuple.info.equality?.comparer, predicate) || AnyPointer(tuple.info.left, predicate) || AnyPointer(tuple.info.right, predicate);
                case VectorConstructorFunction vector:
                    return AnyPointer(vector.info.componentPointers, predicate);
                case ImageSliceFunction slice:
                    return AnyPointer(slice.info.filePointer, predicate)
                        || AnyPointer(slice.info.sliceIndexPointer, predicate);
                case StringOpFunction text:
                    return AnyPointer(text.info.receiverPointer, predicate)
                        || (text.info.argPointer is not null
                            && AnyPointer(text.info.argPointer, predicate))
                        || (text.info.replacementPointer is not null
                            && AnyPointer(text.info.replacementPointer, predicate));
                case DecimalOpFunction number:
                    return AnyPointer(number.info.receiverPointer, predicate)
                        || (number.info.argPointer is not null
                            && AnyPointer(number.info.argPointer, predicate))
                        || (number.info.digitsPointer is not null
                            && AnyPointer(number.info.digitsPointer, predicate));
                case BitwiseOpFunction bitwiseOp:
                    return AnyPointer(bitwiseOp.info.argPointers, predicate);
                case VectorOpFunction vectorOp:
                    return AnyPointer(vectorOp.info.argPointers, predicate);
                case MathOpFunction math:
                    return AnyPointer(math.info.argPointers, predicate);
                case ListRepeatFunction repeat:
                    return AnyPointer(repeat.info.valuePointer, predicate)
                        || AnyPointer(repeat.info.countPointer, predicate);
                case TextOpFunction text:
                    return AnyPointer(text.info.argPointers, predicate);
                case ListIndexFunction index:
                    return AnyPointer(index.info.collectionPointer, predicate)
                        || (index.info.keyPointer is not null
                            && AnyPointer(index.info.keyPointer, predicate));
                case VariantInitializeFunction initialize:
                    return AnyPointer(initialize.info.variantPointer, predicate)
                        || (initialize.info.rowPointer is not null
                            && AnyPointer(initialize.info.rowPointer, predicate));
                case VariantApplyFunction apply:
                    return AnyPointer(apply.info.receiverPointer, predicate)
                        || AnyPointer(apply.info.variantPointer, predicate)
                        || (apply.info.rowPointer is not null
                            && AnyPointer(apply.info.rowPointer, predicate));
                default:
                    throw new NotSupportedException(
                        $"Unsupported NeoScript function {NeoDiagnostic.NameOf(function)}.");
            }
        }

        private static bool AnyPointer(
            FunctionClassConstructorField[]? fields,
            Func<Pointer, bool> predicate)
        {
            foreach (FunctionClassConstructorField field in
                fields ?? Array.Empty<FunctionClassConstructorField>())
            {
                if (AnyPointer(field.valuePointer, predicate))
                    return true;
            }
            return false;
        }
    }
}
