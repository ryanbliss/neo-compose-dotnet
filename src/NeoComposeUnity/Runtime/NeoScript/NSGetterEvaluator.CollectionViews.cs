// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime.NeoScript
{
    internal static class NeoCollectionContract
    {
        internal const string IReadOnlyCollection = "system_ad6eae46-7c2e-4916-bc6d-94dc7aaedc88";
        internal const string IReadOnlyCollectionT = "system_5f0a2efb-acfb-4c9a-bb23-cd86eecfb963";
        internal const string IReadOnlyList = "system_710a3c4c-cea2-4be5-a154-6564b8909da4";
        internal const string IReadOnlyListT = "system_8b0125ec-c7d2-4e31-9b16-669fb9978033";
        internal const string IReadOnlySet = "system_c9a6d7bb-4cc5-404e-8097-a164d09c9d86";
        internal const string IReadOnlySetT = "system_a70b7cde-5a77-420f-b3b5-714a63e3e5b5";
        internal const string ICollection = "system_cc816caf-7182-408e-af60-3f6cdf27541d";
        internal const string ICollectionT = "system_0ac5709a-543c-4ce9-a664-9f56f375b88b";
        internal const string IReadOnlyDictionary = "system_dad82beb-8fc9-45a4-b1e2-784e957827c1";
        internal const string IReadOnlyDictionaryTKey = "system_03a8fbe7-6467-4dd3-a239-82272470a1ac";
        internal const string IReadOnlyDictionaryTValue = "system_fcae2087-782e-47e9-94b3-2e326009bb97";
        internal const string IDictionary = "system_833f0b8c-57db-4925-b776-ffa67187af9b";
        internal const string IDictionaryTKey = "system_20ed3b47-effb-4aeb-b028-e51c63235aa8";
        internal const string IDictionaryTValue = "system_6f59188a-9cfc-41c0-ab94-07bcea902bbf";
        internal const string KeyValuePair = "system_7c6a9613-4cbf-4a2e-be67-9e853d6726e1";
        internal const string KeyValuePairTKey = "system_af1b4f47-1552-4ff3-89d2-9b8122337966";
        internal const string KeyValuePairTValue = "system_2584a0e3-50da-4707-aa1b-be469d44f44c";

        internal static bool IsCollection(string? id) => id is IReadOnlyCollection or IReadOnlyList or IReadOnlySet
            or IReadOnlyDictionary or IDictionary or ICollection;

        // Reflection and dispatch both close inherited contracts through the schema.
        internal static void VisitInterfaces(TypeBinding current, NeoClient client, Action<TypeBinding> visit)
        {
            MemberKind kind = current.Head?.Type ?? current.Definition!.Type;
            int index = kind == MemberKind.Dictionary ? 1 : 0;
            TypeBinding element = current.Kind == TypeBindingKind.Definition
                ? TypeBinding.Open(current.Definition!, index == 1 ? "1" : "0")
                : current.At(index);
            AddContract(NeoSequenceContract.Enumerable, new()
            {
                [NeoSequenceContract.EnumerableElement] = element
            });
            void AddContract(string id, Dictionary<string, TypeBinding> bindings)
            {
                if (client.TryGetInterface(id, out _))
                    visit(TypeBinding.Closed(new TypeHead(MemberKind.Interface, true, interfaceId: id), bindings));
            }
            if (kind == MemberKind.Dictionary)
            {
                var key = current.Kind == TypeBindingKind.Definition
                    ? TypeBinding.Open(current.Definition!, "0") : current.At(0);
                AddContract(NeoCollectionContract.IReadOnlyDictionary, new()
                {
                    [NeoCollectionContract.IReadOnlyDictionaryTKey] = key,
                    [NeoCollectionContract.IReadOnlyDictionaryTValue] = element
                });
                AddContract(NeoCollectionContract.IDictionary, new()
                {
                    [NeoCollectionContract.IDictionaryTKey] = key,
                    [NeoCollectionContract.IDictionaryTValue] = element
                });
            }
            else
            {
                if (kind == MemberKind.List)
                    AddContract(NeoCollectionContract.IReadOnlyList, new()
                    {
                        [NeoCollectionContract.IReadOnlyListT] = element
                    });
                else
                    AddContract(NeoCollectionContract.IReadOnlySet, new()
                    {
                        [NeoCollectionContract.IReadOnlySetT] = element
                    });
                AddContract(NeoCollectionContract.ICollection, new()
                {
                    [NeoCollectionContract.ICollectionT] = element
                });
            }
        }

        internal static TypeInfo Key(CollectionTypeInfo collection) => collection.keyTypeInfo ??
            (collection.keyEnumId is string id
                ? new EnumTypeInfo { type = MemberKind.Enum, enumId = id, required = true }
                : new PrimitiveTypeInfo { type = MemberKind.String, required = true });

        internal static ClassTypeInfo Pair(CollectionTypeInfo type) => Pair(Key(type), type.entryTypeInfo);

        internal static ClassTypeInfo Pair(TypeInfo key, TypeInfo value) => new()
        {
            type = MemberKind.Class,
            classId = KeyValuePair,
            required = true,
            typeArguments = new Dictionary<string, TypeInfo>
            {
                [KeyValuePairTKey] = key,
                [KeyValuePairTValue] = value
            }
        };
    }

    public static partial class NSGetterEvaluator
    {
        internal sealed class CollectionView : ScriptSequence
        {
            private readonly object source;
            internal readonly CollectionTypeInfo Collection;
            internal readonly string Projection;
            internal readonly bool ReadOnly;

            internal CollectionView(NeoClient client, object source, CollectionTypeInfo type, bool readOnly, string projection = "entries")
                : base(client, Element(type, projection))
            {
                this.source = source;
                if (source is object?[] list && type.type == MemberKind.List)
                    CaptureRuntimeList(list);
                Collection = type;
                ReadOnly = readOnly;
                Projection = projection;
            }

            private static TypeInfo Element(CollectionTypeInfo type, string projection)
            {
                if (type.type != MemberKind.Dictionary || projection == "Values")
                    return type.entryTypeInfo;
                return projection == "Keys" ? NeoCollectionContract.Key(type) : NeoCollectionContract.Pair(type);
            }

            internal object Source(Context ctx, bool write = false)
            {
                RequireSequenceClient(Owner, ctx);
                if (write && ReadOnly)
                    throw new NSGetterRuntimeError("The collection is read-only.", NeoErrorContract.NeoNotSupportedError);
                return RuntimeCollection(source, ctx)!;
            }

            protected override ScriptCursor CreateCursor(Context ctx) => new ViewCursor(this, ctx);

            private sealed class ViewCursor : ScriptCursor
            {
                private readonly CollectionView view;
                private CollectionCursor cursor;
                private PairType? pairType;

                internal ViewCursor(CollectionView view, Context ctx) : base(view.Owner, view.ElementType)
                {
                    this.view = view;
                    cursor = new CollectionCursor(view.Source(ctx), ctx);
                }

                protected override bool Advance(Context ctx, out object? value)
                {
                    if (!cursor.MoveNextUnresolved())
                    {
                        value = null;
                        return false;
                    }
                    if (view.Collection.type != MemberKind.Dictionary || view.Projection == "Values")
                    {
                        value = cursor.ResolveEntry(ctx);
                        return true;
                    }
                    object key = cursor.Key;
                    if (view.Collection.keyEnumId is not null && key is string option)
                        key = EnumOption(option);
                    value = view.Projection == "Keys" ? key
                        : new RuntimePair(key, cursor.ResolveEntry(ctx), pairType ??= new PairType(view.ElementType));
                    return true;
                }

                protected override void Release() => cursor.Dispose();
            }
        }

        // Field reads and deconstruction need only the values. Pairs which
        // escape share one closed type without retaining the cursor or view.
        internal sealed class PairType
        {
            private readonly TypeInfo closed;
            private TypeBinding? binding;

            internal PairType(TypeInfo closed) => this.closed = closed;

            internal TypeBinding Binding => binding ??= RuntimeTypeOf(closed);
        }

        /// <summary>A projected pair keeps its closed type even when read through object.</summary>
        internal sealed class RuntimePair
        {
            internal readonly object? Key;
            internal readonly object? Value;
            private readonly PairType pairType;
            internal TypeBinding Type => pairType.Binding;

            internal RuntimePair(object? key, object? value, PairType type)
            {
                Key = key;
                Value = value;
                pairType = type;
            }
        }

        internal static (object? Key, object? Value) PairFields(object? value, Context ctx)
        {
            if (value is RuntimePair pair)
                return (pair.Key, pair.Value);
            if (value is null)
                throw new NSGetterRuntimeError("Expected a KeyValuePair.");
            return (ReadRecordKey(value, "Key", ctx), ReadRecordKey(value, "Value", ctx));
        }

        private static bool CollectionMatches(object value, string id, Dictionary<string, TypeInfo> arguments, Context ctx)
        {
            bool Matches(string parameter, TypeInfo actual, bool covariant = false)
            {
                if (!arguments.TryGetValue(parameter, out var bound))
                    return false;
                var expected = HeldEntryType(CloseContextType(bound, ctx));
                return covariant ? SequenceElementConverts(actual, expected, ctx) : RuntimeTypesEqual(actual, expected);
            }
            if (value is NeoSequences.IHostCollection host)
            {
                var sequence = (ScriptSequence)value;
                RequireSequenceClient(sequence.Owner, ctx);
                if (id == NeoCollectionContract.IReadOnlyCollection && host.Contract != NeoCollectionContract.ICollection && host.Contract != NeoCollectionContract.IDictionary)
                    return Matches(NeoCollectionContract.IReadOnlyCollectionT, sequence.ElementType, true);
                if (id == NeoCollectionContract.ICollection && host.Contract is NeoCollectionContract.IDictionary or NeoCollectionContract.ICollection)
                    return Matches(NeoCollectionContract.ICollectionT, sequence.ElementType);
                if (id != host.Contract)
                    return false;
                return id switch
                {
                    NeoCollectionContract.IReadOnlyList => Matches(NeoCollectionContract.IReadOnlyListT, host.ValueType, true),
                    NeoCollectionContract.IReadOnlySet => Matches(NeoCollectionContract.IReadOnlySetT, host.ValueType),
                    NeoCollectionContract.IReadOnlyDictionary => Matches(NeoCollectionContract.IReadOnlyDictionaryTKey, host.KeyType!) &&
                        Matches(NeoCollectionContract.IReadOnlyDictionaryTValue, host.ValueType),
                    NeoCollectionContract.IDictionary => Matches(NeoCollectionContract.IDictionaryTKey, host.KeyType!) &&
                        Matches(NeoCollectionContract.IDictionaryTValue, host.ValueType),
                    _ => false
                };
            }
            CollectionView? view = value as CollectionView;
            CollectionTypeInfo? type = view?.Collection ?? HeldCollectionType(value, ctx) as CollectionTypeInfo;
            if (type is null)
                return false;
            if (view is { Projection: not "entries" })
                return id == NeoCollectionContract.ICollection && Matches(NeoCollectionContract.ICollectionT, view.ElementType);
            bool dictionary = type.type == MemberKind.Dictionary;
            var element = dictionary ? NeoCollectionContract.Pair(type) : type.entryTypeInfo;
            return id switch
            {
                NeoCollectionContract.IReadOnlyCollection => Matches(NeoCollectionContract.IReadOnlyCollectionT, element, true),
                NeoCollectionContract.IReadOnlyList => type.type == MemberKind.List && Matches(NeoCollectionContract.IReadOnlyListT, element, true),
                NeoCollectionContract.IReadOnlySet => type.type == MemberKind.Set && Matches(NeoCollectionContract.IReadOnlySetT, element),
                NeoCollectionContract.IReadOnlyDictionary => dictionary &&
                    Matches(NeoCollectionContract.IReadOnlyDictionaryTKey, NeoCollectionContract.Key(type)) &&
                    Matches(NeoCollectionContract.IReadOnlyDictionaryTValue, type.entryTypeInfo),
                NeoCollectionContract.ICollection => view?.ReadOnly != true && Matches(NeoCollectionContract.ICollectionT, element),
                NeoCollectionContract.IDictionary => dictionary && view?.ReadOnly != true &&
                    Matches(NeoCollectionContract.IDictionaryTKey, NeoCollectionContract.Key(type)) &&
                    Matches(NeoCollectionContract.IDictionaryTValue, type.entryTypeInfo),
                _ => false
            };
        }

        internal static bool TryCollectionCall(InterfaceMemberRef? reference, object? receiver, Pointer[] args, NeoScriptScope scope,
            Context ctx, out object? value)
        {
            value = null;
            if (reference is null || !NeoCollectionContract.IsCollection(reference.interfaceId) || receiver is null)
                return false;
            var view = receiver as CollectionView;
            if (view is null && HeldCollectionType(receiver, ctx) is CollectionTypeInfo type)
                view = new CollectionView(ctx.client, receiver, type, false);
            if (view is null && receiver is not NeoSequences.IHostCollection)
                return false;
            var name = NeoInterfaceDispatch.Of(ctx.client).Declaration(InterfaceConstruction(reference, ctx), reference.memberId).Name;
            var values = new object?[args.Length];
            for (int i = 0; i < args.Length; i++)
                values[i] = EvalPointer(args[i], scope, ctx);
            bool pairOverload = reference.interfaceId == NeoCollectionContract.ICollection;
            value = receiver is NeoSequences.IHostCollection host
                ? host.Invoke(name, values, ctx, pairOverload)
                : CollectionMember(view!, name, values, scope, ctx, pairOverload);
            return true;
        }

        internal static void CopyViewEntries(ScriptSequence source, object?[] args, Context ctx) =>
            CopySetEntries(source, args, source.ElementType, new WriteTarget { writability = WritabilityKind.Runtime }, ctx);

        internal static IEqualityComparer<T> ViewComparer<T>(CollectionView view, Context ctx)
        {
            // A comparer can outlive the borrowed invocation context.
            var equality = SetEquality(view.Source(ctx), view.ElementType, ctx);
            var context = ctx.client.CreateGetterContext(ctx.valueOwnership);
            context.BindRoot(NeoScriptValueMarshaller.ResolveRoot(ctx.client, context));
            var retained = new BoundEquality(equality.Default.Type, equality.Comparer, context);
            return new HostEqualityComparer<T>(retained, context, context.valueOwnership);
        }

        internal static object? HostCollectionResult(object? value, string id, Context ctx)
        {
            if (value is null || value is ScriptSequence || HeldCollectionType(value, ctx) is not CollectionTypeInfo collection)
                return value;
            bool readOnly = id is not (NeoCollectionContract.ICollection or NeoCollectionContract.IDictionary);
            return new CollectionView(ctx.client, value, collection, readOnly);
        }

        private static Pointer Constant(object? value) => new ValuePointer { primitiveResolved = true, primitive = value };

        internal static CollectionView ViewOf(object value, Context ctx, bool readOnly)
        {
            if (value is CollectionView view)
            {
                if (readOnly && !view.ReadOnly)
                    return new CollectionView(ctx.client, view.Source(ctx), view.Collection, true, view.Projection);
                return view;
            }
            if (HeldCollectionType(value, ctx) is not CollectionTypeInfo type)
                throw new NSGetterRuntimeError("A collection result has no runtime type.");
            return new CollectionView(ctx.client, value, type, readOnly);
        }

        internal static object? CollectionMember(CollectionView view, string name, object?[] args, NeoScriptScope scope,
            Context ctx, bool pairOverload = false)
        {
            object source = view.Source(ctx, name is "Add" or "Clear" or "Remove" or "SetItem");
            CollectionTypeInfo type = view.Collection;
            bool dictionary = type.type == MemberKind.Dictionary;
            switch (name)
            {
                case "Count":
                    return Box(VisibleCollectionLength(source, ctx));
                case "IsReadOnly":
                    return Box(view.ReadOnly);
                case "Keys":
                case "Values":
                    return new CollectionView(ctx.client, source, type, true, name);
                case "ContainsKey":
                case "TryGetValue":
                case "IsSubsetOf":
                case "IsProperSubsetOf":
                case "IsSupersetOf":
                case "IsProperSupersetOf":
                case "SetEquals":
                case "Overlaps":
                    return CollectionBuiltin(name, source, type, args, scope, ctx);
                case "Contains" when view.Projection == "Keys":
                    return CollectionBuiltin("ContainsKey", source, type, args, scope, ctx);
                case "Contains" when type.type == MemberKind.Set:
                    return Box(SetLookup(source, args[0], type.entryTypeInfo, ctx, out _));
            }
            var frame = scope.CreateChild();
            frame.SetLocal("$collection", source);
            var variable = new VariablePointer { type = PointerKind.Variable, variableId = "$collection" };
            var target = new WriteTarget
            {
                pointer = variable,
                typeInfo = type,
                writability = FindRowReference(source, ctx) is null ? WritabilityKind.Local : WritabilityKind.Runtime
            };
            WriteTarget Entry(object? key, TypeInfo element) => new()
            {
                pointer = new KeyOfPointer
                {
                    type = PointerKind.KeyOf,
                    keyOf = new KeyOf { pointer = variable, key = Constant(key) }
                },
                typeInfo = element,
                writability = target.writability
            };
            if (name == "GetItem")
                return EvaluateKeyOf((KeyOfPointer)Entry(args[0], type.entryTypeInfo).pointer, source, frame, ctx);
            if (name == "SetItem")
            {
                NeoScriptExecutor.AssignTarget(ctx.client, Entry(args[0], type.entryTypeInfo), args[1], frame, ctx);
                return null;
            }
            if (name == "CopyTo")
            {
                CopyViewEntries(view, args, ctx);
                return null;
            }
            if (dictionary && view.Projection == "entries" && pairOverload && name is "Add" or "Remove" or "Contains")
            {
                var pair = PairFields(args[0], ctx);
                if (name != "Add")
                {
                    if (CollectionBuiltin("ContainsKey", source, type, new[] { pair.Key }, scope, ctx) is not true)
                        return Box(false);
                    var actual = EvaluateKeyOf((KeyOfPointer)Entry(pair.Key, type.entryTypeInfo).pointer, source, frame, ctx);
                    if (!BindEquality(new EqualitySite { type = type.entryTypeInfo }, scope, ctx).Equals(actual, pair.Value))
                        return Box(false);
                    if (name == "Contains")
                        return Box(true);
                }
                args = name == "Add" ? new[] { pair.Key, pair.Value } : new[] { pair.Key };
            }
            if (name == "Contains")
            {
                var equality = BindEquality(new EqualitySite { type = type.entryTypeInfo }, scope, ctx);
                var cursor = view.GetEnumerator(ctx);
                try
                {
                    while (cursor.MoveNext(ctx))
                        if (equality.Equals(cursor.Current(ctx), args[0]))
                            return Box(true);
                    return Box(false);
                }
                finally
                {
                    cursor.Dispose(ctx);
                }
            }
            if (name == "Remove" && type.type != MemberKind.List)
                return CollectionBuiltin(name, source, type, args, frame, ctx, target);
            if (name is not ("Add" or "Remove" or "Clear"))
                throw new NSGetterRuntimeError($"Unknown collection member '{name}'.");
            if (name == "Remove")
            {
                var site = new EqualitySite { type = type.entryTypeInfo };
                var candidate = CoerceNumericBinding(args[0], type.entryTypeInfo, "collection mutation entry", ctx);
                int index = EqualityIndexOf(source, candidate, BindEquality(site, scope, ctx), false, ctx);
                if (index < 0)
                    return Box(false);
                NeoScriptExecutor.ApplyCollectionBuiltin(source, target, CollectionMutationKind.RemoveAt, new object?[] { (double)index }, false, frame, ctx, null);
                return Box(true);
            }
            if (dictionary && type.keyEnumId is not null && args.Length != 0 && args[0] is object?[] option)
                args[0] = option[0];
            NeoScriptExecutor.ApplyCollectionBuiltin(source, target, name, args, false, frame, ctx, null);
            return null;
        }
    }
}
