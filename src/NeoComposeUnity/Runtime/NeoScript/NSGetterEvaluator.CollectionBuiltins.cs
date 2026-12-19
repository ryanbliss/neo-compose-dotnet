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
        // A lookup only needs one slot of a derived dictionary. Bind that slot
        // to this reader, leaving nested dictionaries in other slots untouched.
        // Only value reads need the referenced row. ContainsKey uses the index alone.
        private sealed class DictionaryLookup : IGetterConsumer
        {
            [ThreadStatic] private static DictionaryLookup? spare;
            private FunctionCollectionBuiltinInfo info = null!;
            private NeoScriptScope scope = null!;
            internal object? Key;
            internal bool Probed;
            internal bool Found;
            internal object? Value;

            internal static DictionaryLookup Rent(FunctionCollectionBuiltinInfo info, NeoScriptScope scope)
            {
                var lookup = spare ?? new DictionaryLookup();
                spare = null;
                lookup.info = info;
                lookup.scope = scope;
                return lookup;
            }

            internal void Release()
            {
                info = null!;
                scope = null!;
                Key = null;
                Value = null;
                Probed = false;
                Found = false;
                spare = this;
            }

            // Only a stored string can bypass ordinary argument evaluation.
            // Never run an accessor before a possible retry.
            private static string? ReadFieldKey(KeyOfPointer field, NeoScriptScope scope, Context ctx)
            {
                try
                {
                    return TryReadOwnLocal(field.keyOf.pointer, scope, ctx, out var receiver)
                        && TryReadCurrentField(receiver, field.keyOf, ctx, out var value) ? value as string : null;
                }
                catch (Exception error) when (field.source != null && ctx.trace.Attach(error, field.source))
                {
                    throw;
                }
            }

            public object? Read(MemoizedCollection memo, Context ctx)
            {
                if (memo.index == null && (memo.keys == null || memo.keyType?.Head?.Type != MemberKind.String))
                    return ResolveMemoizedCollection(memo, ctx);
                // If a selected entry has expired, keep the key for the retry.
                string? text;
                if (info.args[0] is KeyOfPointer field)
                {
                    text = ReadFieldKey(field, scope, ctx);
                    Key = text;
                    Probed = text != null;
                }
                else
                {
                    Key = EvalPointer(info.args[0], scope, ctx);
                    text = Key as string;
                    Probed = true;
                }
                if (text == null)
                    return ResolveMemoizedCollection(memo, ctx);
                // Only default string equality can produce this index.
                int slot = memo.index != null
                    ? memo.index.IndexOf(text, NeoHashes.String(text), EqualityComparer<object?>.Default)
                    : Array.IndexOf(memo.keys!, text);
                Found = slot >= 0;
                return !Found || info.op == "ContainsKey" || ResolveMemoizedEntry(memo.entries![slot], ctx, out Value) ? this : null;
            }
        }

        private static object? EvalCollectionBuiltin(FunctionCollectionBuiltinInfo info, NeoScriptScope scope, Context ctx)
        {
            // Capture the owner too. A sparse field may have no reverse row mapping yet.
            object? owner = info.target.pointer is KeyOfPointer field ? EvalPointer(field.keyOf.pointer, scope, ctx) : null;
            DictionaryLookup? lookup = null;
            WriteTarget? localOut = null;
            var args = NeoArgumentArrays.Rent(info.args.Length);
            try
            {
                object? collection;
                if (info.target.pointer is KeyOfPointer key)
                    collection = EvaluateKeyOf(key, owner, scope, ctx);
                else if (info.target.pointer is CallGetterPointer getter
                    && info.target.typeInfo is CollectionTypeInfo { type: MemberKind.Dictionary, keyTypeInfo: null or { type: MemberKind.String } }
                    && info.op is "GetValueOrDefault" or "ContainsKey" or "TryGetValue"
                    && info.args is { Length: > 0 } && (info.args[0] is ValuePointer or VariablePointer
                        || info.args[0] is KeyOfPointer { keyOf.pointer: VariablePointer }))
                {
                    lookup = DictionaryLookup.Rent(info, scope);
                    collection = EvaluateConsumedGetter(getter, scope, ctx, lookup);
                    if (!ReferenceEquals(collection, lookup))
                        collection = RuntimeCollection(collection, ctx);
                }
                else
                    collection = EvalPointer(info.target.pointer, scope, ctx);
                for (int i = 0; i < args.Length; i++)
                {
                    if (i == 0 && lookup is { Probed: true })
                        args[i] = lookup.Key;
                    else if (i == 1 && info.op is "TryGetValue" or "Remove" && info.args[i] is OutPointer output)
                        args[i] = NeoScriptExecutor.PrepareImmediateOut(output, scope, ctx, out localOut);
                    else if (info.op == "TryAdd" && i == 1 || info.op == "Add" && i == 0)
                        args[i] = EvaluateCollectionInsertionArgument(info.args[i], CollectionEntryTypeOf(info.target.typeInfo)!, scope, ctx);
                    else
                        args[i] = EvalPointer(info.args[i], scope, ctx);
                }
                return CollectionBuiltin(info.op, collection, info.target.typeInfo, args, scope, ctx,
                    info.destination ?? info.target, info.reference, owner, localOut);
            }
            finally
            {
                lookup?.Release();
                NeoArgumentArrays.Return(args);
            }
        }

        internal static object? CollectionBuiltin(string op, object? collection, TypeInfo type, object?[] args,
            NeoScriptScope scope, Context ctx, WriteTarget? target = null, bool reference = false, object? owner = null, WriteTarget? localOut = null)
        {
            collection = DeclaredRuntimeSet(collection, type, ctx);
            if (collection is null)
                throw new NSGetterRuntimeError(NullReferenceMessage, NeoErrorContract.NeoNullReferenceError);
            TypeInfo entry = CloseContextType(CollectionEntryTypeOf(type)
                ?? throw new NSGetterRuntimeError($"{op} requires a collection entry type."), ctx);
            target ??= new WriteTarget { typeInfo = type, writability = WritabilityKind.Runtime };
            if (type.type == MemberKind.Dictionary)
                return DictionaryBuiltin(op, collection, entry, args, scope, ctx, target, owner, localOut);

            bool Change(string mutation, object? value)
            {
                value = CoerceNumericBinding(value, entry, "collection mutation entry", ctx);
                var local = FindRowReference(collection, ctx) is null ? collection as RuntimeSet : null;
                int count = local?.Count ?? 0;
                if (local is null && SetLookup(collection, value, entry, ctx, out _) == (mutation == CollectionMutationKind.Add))
                    return false;
                NeoScriptExecutor.ApplyCollectionBuiltin(collection, target, mutation, new[] { value }, reference, scope, ctx, owner);
                return local is null || count != local.Count;
            }

            if (op is "Add" or "Remove")
                return Box(Change(op, args[0]));
            if (op == "TryGetValue")
            {
                bool found = SetLookup(collection, CoerceNumericBinding(args[0], entry, op, ctx), entry, ctx, out object? held);
                NeoScriptExecutor.AssignImmediateOut(localOut, (NeoOutReference?)args[1], found ? held : DefaultOf(entry, ctx.client), scope, ctx);
                return Box(found);
            }
            if (op == "CopyTo")
            {
                CopySetEntries(collection, args, entry, target, ctx);
                return null;
            }
            object argument = args[0]
                ?? throw new NSGetterRuntimeError($"{op} requires a non-null argument.", NeoErrorContract.NeoArgumentNullError);
            if (op == "RemoveWhere")
            {
                int removed = 0;
                foreach (object? item in ReadQuerySource(new EnumerableQuery(collection, entry), ctx))
                {
                    if (JsTruthy(InvokeDelegate(argument, new[] { item }, ctx)) && Change(CollectionMutationKind.Remove, item))
                        removed++;
                }
                return Box(removed);
            }
            if (entry.type == MemberKind.Enum && OptionIdComparison(op, collection, argument, ctx) is { } compared)
                return compared;

            // Probe directly when a single item can decide the result. Otherwise
            // snapshot under the receiver's equality before changing either input.
            bool probe = op is "Overlaps" or "IsSupersetOf";
            bool overlaps = op == "Overlaps";
            if (overlaps && CollectionLength(collection) == 0)
                return BoxedFalse;
            var other = probe ? null : new NeoHashTable<object?, object?>(SetEquality(collection, entry, ctx), NeoHashTableKind.Set);
            var cursor = new CollectionCursor(new EnumerableQuery(argument, entry), ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    object? item = cursor.ResolveEntry(ctx);
                    if (other is not null)
                        other.Add(item, item, NeoInsertBehavior.None);
                    else if (SetLookup(collection, item, entry, ctx, out _) == overlaps)
                        return Box(overlaps);
                }
            }
            catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
            finally
            {
                cursor.Dispose();
            }
            if (other is null)
                return Box(!overlaps);
            if (op == "UnionWith")
            {
                foreach (object? item in other.Keys())
                    Change(CollectionMutationKind.Add, item);
                return null;
            }
            if (op is "ExceptWith" or "SymmetricExceptWith")
            {
                // Probe the distinct argument keys. Only a stored set can
                // contain more than one physical row for an equal key.
                int physicalCount = FindRowReference(collection, ctx) is null ? 1 : CollectionLength(collection);
                foreach (object? item in other.Keys())
                {
                    bool removed = false;
                    for (int i = 0; i < physicalCount; i++)
                    {
                        if (!Change(CollectionMutationKind.Remove, item))
                            break;
                        removed = true;
                    }
                    if (!removed && op == "SymmetricExceptWith")
                        Change(CollectionMutationKind.Add, item);
                }
                return null;
            }
            if (op == "IntersectWith")
            {
                if (other.Count == 0)
                {
                    if (CollectionLength(collection) != 0)
                        NeoScriptExecutor.ApplyCollectionBuiltin(collection, target, CollectionMutationKind.Clear,
                            Array.Empty<object?>(), reference, scope, ctx, owner);
                    return null;
                }
                foreach (object? item in ReadQuerySource(new EnumerableQuery(collection, entry), ctx))
                    if (other.IndexOf(item) < 0)
                        Change(CollectionMutationKind.Remove, item);
                return null;
            }
            // The insert-only argument table has dense slots. Count a match
            // once per slot even when several stored rows equal the same key.
            var matched = new bool[other.Count];
            bool subset = true;
            int shared = 0;
            foreach (object? item in ReadQuerySource(new EnumerableQuery(collection, entry), ctx))
            {
                int slot = other.IndexOf(item);
                if (slot < 0)
                    subset = false;
                else if (!matched[slot])
                {
                    matched[slot] = true;
                    shared++;
                }
            }
            return op switch
            {
                "IsSubsetOf" => Box(subset),
                "IsProperSubsetOf" => Box(subset && shared < other.Count),
                "IsProperSupersetOf" => Box(!subset && shared == other.Count),
                "SetEquals" => Box(subset && shared == other.Count),
                _ => throw new NSGetterRuntimeError($"Unknown Set operation '{op}'."),
            };
        }

        // Two enum sets keyed by option id compare by membership alone, so no
        // entry becomes an enum value and no argument table is built.
        private static object? OptionIdComparison(string op, object collection, object argument, Context ctx)
        {
            if (op is not ("Overlaps" or "IsSupersetOf" or "IsSubsetOf" or "IsProperSubsetOf" or "IsProperSupersetOf" or "SetEquals"))
                return null;
            if (OptionIdSet(collection, ctx) is not { } held || OptionIdSet(argument, ctx) is not { } given)
                return null;
            if (op == "Overlaps")
            {
                foreach (object? option in given)
                {
                    if (held.Contains(RuntimeSetKey(option, held, ctx)))
                        return BoxedTrue;
                }
                return BoxedFalse;
            }
            // Both sets hold distinct ids, so one containment and the counts decide the rest.
            bool subsetOf = op is "IsSubsetOf" or "IsProperSubsetOf" or "SetEquals";
            RuntimeSet smaller = subsetOf ? held : given;
            RuntimeSet larger = subsetOf ? given : held;
            bool contained = smaller.Count <= larger.Count;
            if (contained)
            {
                foreach (object? option in smaller)
                {
                    if (!larger.Contains(RuntimeSetKey(option, larger, ctx)))
                    {
                        contained = false;
                        break;
                    }
                }
            }
            return op switch
            {
                "IsSubsetOf" or "IsSupersetOf" => Box(contained),
                "SetEquals" => Box(contained && held.Count == given.Count),
                _ => Box(contained && smaller.Count < larger.Count),
            };
        }

        private static BoundEquality SetEquality(object collection, TypeInfo entry, Context ctx)
        {
            if (collection is RuntimeSet { Equality: { } equality })
                return equality;
            var binding = RuntimeTypeOf(entry);
            if (FindRowReference(collection, ctx) is { } reference
                && ctx.client.ReadValue(reference.ownership, reference.valueId, ref reference.node) is { } row)
                return StoredEquality(row, binding, reference.ownership, ctx);
            return new BoundEquality(binding, null, ctx);
        }

        private static bool SetLookup(object collection, object? key, TypeInfo entry, Context ctx, out object? value)
        {
            if (collection is RuntimeSet set)
            {
                bool found = set.TryGetValue(RuntimeSetKey(key, set, ctx), out value);
                if (found && entry.type == MemberKind.Enum && value is string option)
                    value = EnumOption(option);
                return found;
            }
            if (FindRowReference(collection, ctx) is { } reference
                && reference.CollectionMember(ctx.client) is SetMember
                && ctx.client.ReadValue(reference.ownership, reference.valueId, ref reference.node) is ArrayMemberValue row)
            {
                object? Resolve(string id) => ResolveValueIfId(id, ctx, preferredOwnership: reference.ownership, member: reference.EntryMember(ctx.client));
                var index = GetStoredEqualityIndex(row, RuntimeTypeOf(entry), reference.ownership, ctx, row.value ?? Array.Empty<string>(), Resolve);
                string? id = index.Find(key);
                value = id is null ? null : Resolve(id);
                return id is not null;
            }
            var equality = SetEquality(collection, entry, ctx);
            foreach (object? held in ReadQuerySource(new EnumerableQuery(collection, entry), ctx))
            {
                if (!equality.Equals(held, key))
                    continue;
                value = held;
                return true;
            }
            value = null;
            return false;
        }

        private static object? DictionaryBuiltin(string op, object collection, TypeInfo entry, object?[] args,
            NeoScriptScope scope, Context ctx, WriteTarget target, object? owner, WriteTarget? localOut)
        {
            object? key = args[0];
            if (key is null)
                throw new NSGetterRuntimeError("Value cannot be null. (Parameter 'key')", NeoErrorContract.NeoArgumentNullError);
            if (KeyEnumIdOf(target.typeInfo) is not null && key is object?[] { Length: 1 } option)
                key = option[0];
            bool adding = op is "TryAdd" or "Add";
            object? inserted = adding ? CoerceNumericBinding(args[1], entry, "collection mutation entry", ctx) : null;
            bool found;
            object? value = null;
            var reference = collection is DictionaryLookup ? null : FindRowReference(collection, ctx);
            if (collection is DictionaryLookup lookup)
            {
                found = lookup.Found;
                if (found && op != "ContainsKey")
                    value = RuntimeCollection(ReadNestedCollectionAlias(lookup.Value, ctx), ctx);
            }
            else if (reference is null && owner is null && target.pointer is not StaticMemberPointer && collection is RuntimeDictionary local)
            {
                if (adding)
                {
                    if (!local.TryAddKey(key, inserted))
                        return BoxedFalse;
                    ctx.allocationTracker.ActiveGeneratorRetention?.Mutation(local, inserted);
                    InvalidateCollectionOrdering(local);
                    return BoxedTrue;
                }
                found = op == "Remove" ? local.TryRemoveKey(key, out value) : local.TryGetKeyValue(key, out value);
                if (found && op == "Remove")
                    InvalidateCollectionOrdering(local);
                if (found && op != "ContainsKey" && (op != "Remove" || args.Length == 2))
                    value = RuntimeCollection(ReadNestedCollectionAlias(value, ctx), ctx);
            }
            else
            {
                string? slot;
                if (reference is not null && reference.CollectionMember(ctx.client) is DictionaryMember member
                    && ctx.client.ReadValue(reference.ownership, reference.valueId, ref reference.node) is ObjectMemberValue row)
                    slot = StoredDictionaryKey(row, reference.ownership, key, ctx, out _, member);
                else
                    slot = key as string;
                var record = AsObjectRecord(collection)
                    ?? throw new NSGetterRuntimeError($"{op} requires a Dictionary.");
                // A field can still hold a runtime dictionary before its first stored write.
                found = reference is null && record is RuntimeDictionary runtime
                    ? runtime.TryGetKeyValue(key, out value)
                    : slot is not null && record.TryGetValue(slot, out value);
                if (adding)
                {
                    if (!found)
                        NeoScriptExecutor.ApplyCollectionBuiltin(collection, target, CollectionMutationKind.Add, new[] { key, inserted }, false, scope, ctx, owner);
                    return Box(!found);
                }
                if (found && op != "ContainsKey" && (op != "Remove" || args.Length == 2))
                {
                    if (value is string id && (reference is not null || record is not RuntimeDictionary && !HoldsValues(collection)))
                        value = ResolveValueIfId(id, ctx, RowOwnership(reference, collection), CollectionEntryMember(reference, collection, ctx));
                    else
                        value = RuntimeCollection(ReadNestedCollectionAlias(value, ctx), ctx);
                }
                if (found && op == "Remove")
                    NeoScriptExecutor.ApplyCollectionBuiltin(collection, target, CollectionMutationKind.Remove, new[] { key }, false, scope, ctx, owner);
            }
            if (op == "GetValueOrDefault")
            {
                if (found)
                    return value;
                return args.Length == 2 ? CoerceNumericBinding(args[1], entry, op, ctx) : DefaultOf(entry, ctx.client);
            }
            if (op == "TryGetValue" || op == "Remove" && args.Length == 2)
                NeoScriptExecutor.AssignImmediateOut(localOut, (NeoOutReference?)args[1], found ? value : DefaultOf(entry, ctx.client), scope, ctx);
            return Box(found);
        }

        private static void CopySetEntries(object collection, object?[] args, TypeInfo entry, WriteTarget target, Context ctx)
        {
            if (RuntimeCollection(args[0], ctx) is not object?[] list)
                throw new NSGetterRuntimeError("CopyTo requires a destination list.", NeoErrorContract.NeoArgumentNullError);
            int index = args.Length > 1 ? (int)Number(args[1]!) : 0;
            if (index < 0)
                throw new NSGetterRuntimeError("CopyTo arrayIndex must be non-negative.", NeoErrorContract.NeoArgumentOutOfRangeError);
            object?[] snapshot = ReadQuerySource(new EnumerableQuery(collection, entry), ctx);
            int count = args.Length > 2 ? (int)Number(args[2]!) : snapshot.Length;
            if (count < 0)
                throw new NSGetterRuntimeError("CopyTo count must be non-negative.", NeoErrorContract.NeoArgumentOutOfRangeError);
            if (count > list.Length - index)
                throw new NSGetterRuntimeError("CopyTo destination is too short.", NeoErrorContract.NeoArgumentError);

            var scope = new NeoScriptScope(2);
            scope.SetLocal("$list", list);
            var slot = new WriteTarget
            {
                typeInfo = entry,
                writability = FindRowReference(list, ctx) is null ? WritabilityKind.Local : target.writability,
                pointer = new KeyOfPointer
                {
                    type = PointerKind.KeyOf,
                    keyOf = new KeyOf
                    {
                        pointer = new VariablePointer { type = PointerKind.Variable, variableId = "$list" },
                        key = new VariablePointer { type = PointerKind.Variable, variableId = "$index" },
                    },
                },
            };
            for (int i = 0; i < Math.Min(count, snapshot.Length); i++)
            {
                scope.SetLocal("$index", Box(index + i));
                NeoScriptExecutor.AssignTarget(ctx.client, slot, snapshot[i], scope, ctx);
            }
        }
    }
}
