// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript.Hashing;
namespace NeoCompose.Runtime.NeoScript
{
    public static partial class NSGetterEvaluator
    {
        private static bool DefaultTupleElementEquals(TypeBinding type, object? a, object? b, Context ctx) =>
            SelectEquality(type, ctx).Equals(a, b, ctx);

        private static int DefaultTupleElementCompare(TypeBinding type, object? a, object? b, Context ctx) =>
            SelectComparison(type, ctx).Compare(a, b, ctx);

        private static string ClrTypeName(TypeBinding type, Context ctx)
        {
            if (!type.Head!.Required && TypeBindings.IsValueType(type.Head))
                return $"System.Nullable`1[{ClrTypeName(type.WithRequired(true), ctx)}]";
            return type.Head.Type switch
            {
                MemberKind.Int => "System.Int32",
                MemberKind.Float => "System.Single",
                MemberKind.Decimal => "System.Decimal",
                MemberKind.Bool => "System.Boolean",
                MemberKind.String => "System.String",
                MemberKind.Enum when type.Head.EnumId == NeoPrimitiveConformance.NumberStylesEnumId => "System.Globalization.NumberStyles",
                MemberKind.Enum when type.Head.EnumId == NeoPrimitiveConformance.DigitShapesEnumId => "System.Globalization.DigitShapes",
                MemberKind.Vector2 or MemberKind.Vector2Int or MemberKind.Vector3 or MemberKind.Vector3Int or MemberKind.Color => "UnityEngine." + type.Head.Type,
                MemberKind.Tuple => ClrTupleTypeName(type, 0, ctx),
                MemberKind.Object when type.Head.ObjectType is null => "System.Object",
                MemberKind.Object when type.Head.ObjectType is NeoObjectTypeKind.CultureInfo or NeoObjectTypeKind.NumberFormatInfo => "System.Globalization." + NeoTypeNames.ObjectName(type.Head.ObjectType),
                MemberKind.Object when type.Head.ObjectType == NeoObjectTypeKind.Enum => "System.Enum",
                MemberKind.Object when type.Head.ObjectType == NeoObjectTypeKind.ValueType => "System.ValueType",
                _ => TypeName(type, ctx),
            };
        }

        private static string ClrTupleTypeName(TypeBinding type, int start, Context ctx)
        {
            int remaining = type.Bindings!.Count - start;
            var names = new string[Math.Min(remaining, 8)];
            for (int i = 0; i < Math.Min(remaining, 7); i++)
                names[i] = ClrTypeName(type.At(start + i), ctx);
            if (remaining > 7)
                names[7] = ClrTupleTypeName(type, start + 7, ctx);
            return $"System.ValueTuple`{names.Length}[{string.Join(",", names)}]";
        }

        private static object?[] TupleObjectElements(RuntimeTuple tuple, TypeBinding type)
        {
            var elements = new object?[tuple.Count];
            for (int i = 0; i < elements.Length; i++)
            {
                var value = tuple[i];
                if (value is not null and not NeoBox)
                {
                    var binding = type.At(i);
                    if (TypeBindings.IsValueType(binding.Head!))
                        value = NeoBox.Of(binding.WithRequired(true), value);
                }
                elements[i] = value;
            }
            return elements;
        }

        private static object InvokeTupleStructural(string member, RuntimeTuple tuple, TypeBinding type, object?[] args, Context ctx)
        {
            object? comparer = args[member == "StructuralGetHashCode" ? 0 : 1];
            if (comparer is null)
                throw new NSGetterRuntimeError(NullReferenceMessage, NeoErrorContract.NeoNullReferenceError);
            var adapter = new TupleStructuralComparer(type, comparer, ctx);
            object?[] self = TupleObjectElements(tuple, type);
            if (member == "StructuralGetHashCode")
                return NeoTuples.TupleStructuralHash(self, adapter);
            var other = args[0] is NeoBox box && box.ValueType.Equals(type) && box.Payload is RuntimeTuple otherTuple
                ? TupleObjectElements(otherTuple, type) : null;
            return member == "StructuralEquals" ? NeoTuples.TupleStructuralEquals(self, other, adapter)
                : NeoTuples.TupleStructuralCompareTo(self, other, args[0] is null, adapter, () => ClrTypeName(type, ctx));
        }

        private sealed class TupleStructuralComparer : INeoStructuralEqualityComparer<object?>, INeoStructuralOrderComparer<object?>
        {
            private readonly TypeBinding type;
            private readonly object receiver;
            private readonly Context ctx;
            internal TupleStructuralComparer(TypeBinding type, object receiver, Context ctx)
            {
                this.type = type;
                this.receiver = receiver;
                this.ctx = ctx;
            }
            private object? Call(string contract, string name, params object?[] args)
            {
                string id = NeoPrimitiveConformance.InterfaceId(contract);
                var construction = TypeBinding.Closed(new TypeHead(MemberKind.Interface, true, interfaceId: id));
                string memberId = ctx.client.ProjectDataForRuntime.interfaces[id].members[name].id!;
                return InvokeMappedInterface(receiver, construction, memberId, args, ctx);
            }
            public new bool Equals(object? a, object? b) => Call("IEqualityComparer", "Equals", a, b) is true;
            public int Hash(object? value) => (int)Number(Call("IEqualityComparer", "GetHashCode", value)!);
            public int Compare(object? a, object? b) => (int)Number(Call("IComparer", "Compare", a, b)!);
            public object Rest(IReadOnlyList<object?> elements, int start)
            {
                var types = new TupleElementTypeInfo[elements.Count - start];
                var values = new object?[types.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    types[i] = new TupleElementTypeInfo { typeInfo = NeoTypeBindings.ToTypeInfo(type.At(start + i)) };
                    var value = elements[start + i];
                    values[i] = value is NeoBox box ? box.Payload : value;
                }
                var restType = new TupleTypeInfo { type = MemberKind.Tuple, required = true, elements = types };
                return NeoBox.Of(RuntimeTypeOf(restType), new RuntimeTuple(values, restType, structuralRest: true));
            }
        }
    }
}
