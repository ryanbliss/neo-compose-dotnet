// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Runtime.CompilerServices;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime.NeoScript
{
    public static partial class NSGetterEvaluator
    {
        internal static RuntimeTuple? ReadStoredTuple(TupleMember member, ArrayMemberValue row, NeoValueOwnership ownership, Context ctx)
        {
            if (row.value is null)
                return null;
            if (row.value.Length != member.elementMemberIds.Length)
                throw new NSGetterRuntimeError($"Tuple row '{row.id}' has {row.value.Length} elements; expected {member.elementMemberIds.Length}.");
            // A tuple read from its owner's field reads its typeSource under
            // the member it is placed in (P127 §12.1).
            if (member.ownerEnvironment is null
                && NeoGenericResolution.ReadsOwnerParams(ctx.client, member)
                && ctx.client.TryInferMemberForValueId(row.id, out Member? placed)
                && placed is TupleMember placedTuple)
            {
                member = placedTuple;
            }
            var env = NeoGenericResolution.CollectionEntryEnv(ctx.client, member, row, false);
            var type = NeoReferenceTypes.SlotTypeInfo(ctx.client, member, env) as TupleTypeInfo
                ?? throw new NSGetterRuntimeError($"Tuple '{member.name}' has an unresolved element type.");
            var elements = new object?[row.value.Length];
            for (int i = 0; i < elements.Length; i++)
            {
                if (!ctx.client.TryGetMember(member.elementMemberIds[i], out Member? descriptor))
                    throw new NSGetterRuntimeError($"Tuple '{member.name}' element {i + 1} has no member descriptor.");
                descriptor = NeoGenericResolution.SubstituteEntryMember(ctx.client, descriptor, env);
                // An element read from the tuple follows its row, as in a
                // tuple a local holds, so a pending one needs no commit here.
                if (ctx.client.PendingScriptWrites is { HasCollections: true } batch
                    && batch.Collection(ownership, row.value[i]) is { } pending)
                    elements[i] = PendingView(pending, descriptor, ctx);
                elements[i] ??= ResolveValueIfId(row.value[i], ctx, ownership, descriptor);
            }
            return new RuntimeTuple(elements, type, ctx);
        }

        private static TupleTypeInfo RuntimeTupleType(TupleTypeInfo type, Context ctx)
        {
            TypeInfo closed = type;
            if (NeoFunctionTypeArguments.Contains(closed))
            {
                if (ctx.functionTypeArguments is not { } arguments)
                    throw new NSGetterRuntimeError("A generic tuple requires the function's type arguments.");
                closed = NeoFunctionTypeArguments.Bind(closed, arguments);
            }
            if (NeoNSFunctionRuntime.ContainsGeneric(closed))
            {
                var env = ctx.thisValue is { } receiver
                    ? NeoNSFunctionRuntime.ResolveReceiverGenericEnv(ctx.client, receiver, ctx, "A generic tuple")
                    : ctx.initializerGenericEnv ?? throw new NSGetterRuntimeError("A generic tuple requires its Class receiver.");
                closed = NeoGenericResolution.SubstituteTypeInfo(ctx.client, closed, env);
            }
            return (TupleTypeInfo)closed;
        }

        private static RuntimeTuple EvalTupleCreate(FunctionTupleCreateInfo info, NeoScriptScope scope, Context ctx)
        {
            TupleTypeInfo type = TupleCreateType(info, ctx);
            var elements = new object?[info.elementPointers.Length];
            for (int i = 0; i < elements.Length; i++)
                elements[i] = TupleCreateElement(info, type, i, scope, ctx);
            return new RuntimeTuple(elements, type, ctx, literal: true);
        }

        // A literal's type names a type parameter or never does, so the
        // answer is kept on the literal.
        private static TupleTypeInfo TupleCreateType(FunctionTupleCreateInfo info, Context ctx)
        {
            if (info.closed == 0)
            {
                TypeInfo type = info.typeInfo;
                info.closed = NeoTypeRules.ContainsParameter(type) ? (sbyte)-1 : (sbyte)1;
            }
            return info.closed > 0 ? info.typeInfo : RuntimeTupleType(info.typeInfo, ctx);
        }

        private static object? TupleCreateElement(FunctionTupleCreateInfo info, TupleTypeInfo type, int index, NeoScriptScope scope, Context ctx) =>
            CoerceNumericBinding(EvalPointer(info.elementPointers[index], scope, ctx), type.elements[index].typeInfo, "tuple element", ctx);

        /// <summary>
        /// Whether a local of <paramref name="declared"/> type keeps a tuple
        /// literal's tuple as it is: the literal's type is closed and the
        /// same type, and binding each item again changes nothing (a number,
        /// bool, text or other primitive that is no list, decimal or type
        /// parameter). Its literal may then fill a tuple the local owns.
        /// </summary>
        internal static bool IsPlainTupleLiteral(TypeInfo declared, FunctionTupleCreateInfo info)
        {
            if (declared is not TupleTypeInfo tuple || !TupleTypeInfo.Same(tuple, info.typeInfo))
                return false;
            if (NeoTypeRules.ContainsParameter(tuple))
                return false;
            if (info.elementPointers.Length != tuple.elements.Length || tuple.elements.Length > 4)
                return false;
            foreach (TupleElementTypeInfo element in tuple.elements)
            {
                if (element.typeInfo is not PrimitiveTypeInfo { type: not (MemberKind.List or MemberKind.Decimal or MemberKind.Generic or MemberKind.Tuple) })
                    return false;
            }
            return true;
        }

        /// <summary>
        /// A plain tuple literal (<see cref="IsPlainTupleLiteral"/>) as
        /// <see cref="EvalPointer"/> evaluates it, filling
        /// <paramref name="buffer"/> when it is a literal tuple of this type,
        /// else leaving a new tuple there. Every item is evaluated before
        /// any is written, so a throw leaves the buffer as it was.
        /// </summary>
        internal static void EvalTupleInto(Pointer pointer, FunctionTupleCreateInfo info, NeoScriptScope scope, Context ctx, ref object? buffer)
        {
            if (pointer.source is null)
            {
                FillTuple(info, scope, ctx, ref buffer);
                return;
            }
            // EvalPointerAtSource's trace handling.
            long previous = ctx.trace.CurrentPosition;
            ctx.trace.Position(pointer.source);
            try
            {
                FillTuple(info, scope, ctx, ref buffer);
            }
            catch (Exception error) when (ctx.trace.Attach(error))
            {
                throw;
            }
            finally
            {
                ctx.trace.Position(previous);
            }
        }

        private static void FillTuple(FunctionTupleCreateInfo info, NeoScriptScope scope, Context ctx, ref object? buffer)
        {
            TupleTypeInfo type = TupleCreateType(info, ctx);
            int count = info.elementPointers.Length;
            object? first = TupleCreateElement(info, type, 0, scope, ctx);
            object? second = TupleCreateElement(info, type, 1, scope, ctx);
            object? third = count > 2 ? TupleCreateElement(info, type, 2, scope, ctx) : null;
            object? fourth = count > 3 ? TupleCreateElement(info, type, 3, scope, ctx) : null;
            if (buffer is RuntimeTuple { Literal: true } owned && ReferenceEquals(owned.TypeInfo, type))
            {
                owned.Overwrite(0, first);
                owned.Overwrite(1, second);
                if (count > 2)
                    owned.Overwrite(2, third);
                if (count > 3)
                    owned.Overwrite(3, fourth);
                return;
            }
            object?[] elements = count switch
            {
                2 => new[] { first, second },
                3 => new[] { first, second, third },
                _ => new[] { first, second, third, fourth },
            };
            buffer = new RuntimeTuple(elements, type, ctx, literal: true);
        }

        private static object? EvalTupleElement(FunctionTupleElementInfo info, NeoScriptScope scope, Context ctx, bool refreshCollection = true)
        {
            object? receiver = EvalPointer(info.tuplePointer, scope, ctx);
            if (receiver is null && info.optional)
                return null;
            if (receiver is not RuntimeTuple value)
                throw new NSGetterRuntimeError("Tuple element read requires a tuple.");
            if (info.index < 0 || info.index >= value.Count)
                throw new NSGetterRuntimeError("Tuple element index is out of range.");
            return refreshCollection ? ReadNestedCollectionAlias(value[info.index], ctx) : value[info.index];
        }

        private static bool TupleEqual(object? left, object? right, TupleTypeInfo type, Context ctx)
        {
            if (left is null || right is null)
                return left is null && right is null;
            if (left is not RuntimeTuple a || right is not RuntimeTuple b)
                throw new NSGetterRuntimeError("Tuple equality requires two tuples.");
            if (a.Count != type.elements.Length || b.Count != type.elements.Length)
                return false;
            for (int i = 0; i < a.Count; i++)
            {
                object? x = a[i];
                object? y = b[i];
                if (x is null || y is null)
                {
                    if (x is not null || y is not null)
                        return false;
                    continue;
                }
                TypeInfo element = type.elements[i].typeInfo;
                bool equal = element switch
                {
                    TupleTypeInfo nested => TupleEqual(x, y, nested, ctx),
                    { type: MemberKind.Decimal } => NeoSetEntryKey.DecimalKey(CoerceDecimalOperand(x, "tuple equality")) == NeoSetEntryKey.DecimalKey(CoerceDecimalOperand(y, "tuple equality")),
                    ReferenceTypeInfo reference when NeoReferenceTypes.Category(reference.targetTypeInfo, ctx.client) == NeoReferenceCategory.Handle => TupleHandleEqual(x, y, ctx),
                    { type: MemberKind.Reference } => x is NSSlotReference rx && y is NSSlotReference ry && rx.TargetId == ry.TargetId,
                    _ when TupleHandle(element.type) => TupleHandleEqual(x, y, ctx),
                    { type: MemberKind.Sprite or MemberKind.Audio } => ValueOperatorEqual(x, y, ctx),
                    _ => JsEqual(x, y, ctx),
                };
                if (!equal)
                    return false;
            }
            return true;
        }

        private static bool TupleHandle(MemberKind kind) => kind is MemberKind.Class or MemberKind.Interface
            or MemberKind.List or MemberKind.Set or MemberKind.Dictionary or MemberKind.Lookup;

        private static int TupleHash(RuntimeTuple tuple, Context ctx, JsValueComparer values)
        {
            int hash = 17;
            for (int i = 0; i < tuple.Count; i++)
            {
                object? value = tuple[i];
                TypeInfo type = tuple.TypeInfo.elements[i].typeInfo;
                int elementHash;
                if (value is null)
                    elementHash = 0;
                else if (type.type == MemberKind.Decimal)
                    elementHash = StringComparer.Ordinal.GetHashCode(NeoSetEntryKey.DecimalKey(CoerceDecimalOperand(value, "tuple key")));
                else if (TupleHandle(type.type) || type is ReferenceTypeInfo reference && NeoReferenceTypes.Category(reference.targetTypeInfo, ctx.client) == NeoReferenceCategory.Handle)
                {
                    object? identity = TupleReferenceKey(value, ctx);
                    elementHash = identity is NeoVariantReference variant ? variant.GetHashCode()
                        : StringComparer.Ordinal.GetHashCode(TupleHandleKey(value, ctx));
                }
                else
                    elementHash = values.Hash(value);
                hash = unchecked(hash * 31 + elementHash);
            }
            return hash;
        }
    }
}
