// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime.NeoScript
{
    public static partial class NSGetterEvaluator
    {
        // Stored collections retain duplicate rows. Buckets retain their source
        // order, unlike an in-memory HashSet, so lookup always returns the first.
        internal sealed class StoredEqualityIndex
        {
            private readonly BoundEquality equality;
            private readonly Dictionary<int, List<(string Id, object? Value)>> buckets = new();
            private readonly Dictionary<string, int> hashes = new(StringComparer.Ordinal);
            private readonly NeoLocalization localization;
            // For owned keys, keep only the first of each equal group in the runtime view.
            internal readonly Dictionary<string, object?>? VisibleKeys;
            private readonly long localizationRevision;
            private bool valid = true;
            // Localized values can change equality and hashes without a row write.
            internal bool Valid
            {
                get => valid && localization.Revision == localizationRevision;
                set => valid = value;
            }
            internal int ProbeHash;
            internal object? ProbeValue;
            internal MemberValue? PendingRow;
            internal readonly HashSet<string> PendingEntries = new(StringComparer.Ordinal);
            // Whether a write below the entries can stale this index.
            internal readonly bool ReachesDescendants;
            internal StoredEqualityIndex(BoundEquality equality, NeoLocalization localization, bool reachesDescendants, bool valueKeys = false)
            {
                this.equality = equality;
                this.localization = localization;
                localizationRevision = localization.Revision;
                ReachesDescendants = reachesDescendants;
                if (valueKeys)
                    VisibleKeys = new Dictionary<string, object?>(StringComparer.Ordinal);
            }
            internal string? Find(object? candidate, HashSet<string>? matches = null)
            {
                int hash = candidate is null ? 0 : equality.GetHashCode(candidate);
                try
                {
                    if (!buckets.TryGetValue(hash, out var entries))
                        return null;
                    string? first = null;
                    foreach (var entry in entries)
                    {
                        if (!equality.Equals(entry.Value, candidate))
                            continue;
                        if (matches is null)
                            return entry.Id;
                        first ??= entry.Id;
                        matches.Add(entry.Id);
                    }
                    return first;
                }
                finally
                {
                    // Authored equality can perform a nested lookup on this index.
                    ProbeValue = candidate;
                    ProbeHash = hash;
                }
            }
            internal void Add(string id, object? value, int? knownHash = null)
            {
                int hash = knownHash ?? (value is null ? 0 : equality.GetHashCode(value));
                if (!buckets.TryGetValue(hash, out var entries))
                    buckets.Add(hash, entries = new());
                if (VisibleKeys is not null)
                {
                    bool first = true;
                    if (!knownHash.HasValue)
                    {
                        foreach (var existing in entries)
                        {
                            if (equality.Equals(existing.Value, value))
                            {
                                first = false;
                                break;
                            }
                        }
                    }
                    if (first)
                        VisibleKeys.Add(id, value);
                }
                entries.Add((id, value));
                hashes.Add(id, hash);
            }
            internal void Remove(string id)
            {
                if (!hashes.Remove(id, out int hash))
                    return;
                var entries = buckets[hash];
                if (VisibleKeys is not null && VisibleKeys.Remove(id) && VisibleKeys.Count != hashes.Count)
                    Valid = false;
                entries.RemoveAll(entry => entry.Id == id);
                if (entries.Count == 0)
                    buckets.Remove(hash);
            }
            // Compact each affected bucket once, even if a single comparer
            // key matches many stored ids. Keep surviving hashes intact.
            internal void RemoveSetEntries(HashSet<string> ids)
            {
                var affected = new HashSet<int>();
                foreach (string id in ids)
                    if (hashes.Remove(id, out int hash))
                        affected.Add(hash);
                foreach (int hash in affected)
                {
                    var entries = buckets[hash];
                    entries.RemoveAll(entry => ids.Contains(entry.Id));
                    if (entries.Count == 0)
                        buckets.Remove(hash);
                }
            }

            internal void Clear()
            {
                buckets.Clear();
                hashes.Clear();
                VisibleKeys?.Clear();
            }
        }

        private interface IHostComparer
        {
            NeoClient Client
            {
                get;
            }
            object Value
            {
                get;
            }
        }

        internal static object? UnwrapHostComparer(object? value, NeoClient client)
        {
            if (value is not IHostComparer comparer)
                return value;
            if (!ReferenceEquals(comparer.Client, client))
                throw new InvalidOperationException("An SDK value belongs to a different project client.");
            if (client.IsDisposed)
                throw new ObjectDisposedException(nameof(NeoClient));
            return comparer.Value;
        }

        private sealed class HostEqualityComparer<T> : IEqualityComparer<T>, System.Collections.IEqualityComparer, IHostComparer
        {
            private readonly BoundEquality equality;
            private readonly Context context;
            private readonly NeoValueOwnership ownership;
            internal HostEqualityComparer(BoundEquality equality, Context context, NeoValueOwnership ownership)
            {
                this.equality = equality;
                this.context = context;
                this.ownership = ownership;
            }
            NeoClient IHostComparer.Client => context.client;
            object IHostComparer.Value => equality.Comparer ?? DefaultComparer(equality.Default.Type, NeoComparerFamilyKind.Equality, context);
            private object? Value(T? value) => value is null ? null : NeoScriptValueMarshaller.Normalize(
                context.client, ownership, value, equality.Default.StaticType, context, "comparer argument");
            bool System.Collections.IEqualityComparer.Equals(object? x, object? y) => x is null ? y is null : y is not null && Equals((T)x, (T)y);
            int System.Collections.IEqualityComparer.GetHashCode(object obj) => obj is null ? 0 : GetHashCode((T)obj);
            public bool Equals(T? x, T? y) => equality.Equals(Value(x), Value(y));
            public int GetHashCode(T value) => equality.GetHashCode(Value(value));
            public override bool Equals(object? value) => value is HostEqualityComparer<T> other && SameEquality(equality, other.equality, context);
            public override int GetHashCode() => ObjectHash(equality.Comparer ?? DefaultComparer(equality.Default.Type, NeoComparerFamilyKind.Equality, context), null, context);
        }

        internal static IEqualityComparer<T> HostComparer<T>(MemberValue? row, TypeBinding type, NeoValueOwnership ownership, Context context)
        {
            var equality = row is null ? new BoundEquality(type, null, context) : StoredEquality(row, type, ownership, context);
            object value = equality.Comparer ?? DefaultComparer(type, NeoComparerFamilyKind.Equality, context);
            var adapters = ComparerCache(context).HostComparers.GetValue(value, _ => new());
            if (!adapters.TryGetValue(typeof(T), out var adapter))
            {
                // Authored comparer rows cross as their generated implementation,
                // just as the same row does through a comparer slot.
                IEqualityComparer<T>? generated = null;
                if (context.client.HasGeneratedClassFactories
                    && ConstructorReferenceOf(value, context) is { valueId: { } id } reference)
                    generated = context.client.ResolveRegisteredGeneratedClassValue(id, reference.ownership ?? ownership)
                        as IEqualityComparer<T>;
                adapter = generated ?? new HostEqualityComparer<T>(equality, context, ownership);
                adapters.Add(typeof(T), adapter);
            }
            return (IEqualityComparer<T>)adapter;
        }

        internal static bool UsesStoredEquality(MemberValue row, TypeBinding type, Context ctx) =>
            row.comparer is not null || !SelectEquality(type, ctx).KeyEquivalent;

        internal static BoundEquality StoredEquality(MemberValue row, TypeBinding type, NeoValueOwnership ownership, Context ctx)
        {
            object? comparer = row.comparer switch
            {
                { kind: NeoCollectionComparerKind.BuiltIn, comparer: { } payload } descriptor =>
                    ComparerCache(ctx).CollectionComparers.GetValue(descriptor.runtimeIdentity ?? descriptor,
                        identity => identity as NeoBuiltInComparer ?? ReadBuiltInComparer(payload, ctx)),
                { kind: NeoCollectionComparerKind.Value, valueId: { } id } => ResolveValueIfId(id, ctx, preferredOwnership: ownership),
                _ => null,
            };
            return new BoundEquality(type, comparer, ctx);
        }

        internal static StoredEqualityIndex GetStoredEqualityIndex(MemberValue row, TypeBinding type, NeoValueOwnership ownership,
            Context ctx, IEnumerable<string> ids, Func<string, object?> resolve, bool valueKeys = false)
        {
            var cache = ComparerCache(ctx);
            var key = (ownership, row.id);
            if (cache.StoredIndexes.TryGetValue(key, out var index) && index.Valid)
                return index;
            index = new StoredEqualityIndex(StoredEquality(row, type, ownership, ctx), ctx.client.Localization,
                valueKeys || ReachesDescendants(row, type), valueKeys);
            // Publish only after every entry hashes successfully.
            foreach (string id in ids)
                index.Add(id, resolve(id));
            DropStoredIndex(cache, key);
            cache.StoredIndexes.Add(key, index);
            if (index.ReachesDescendants)
                cache.DescendantStoredIndexes++;
            return index;
        }

        // Without an authored comparer row, string and enum keys live in the dictionary,
        // and a set of strings or plain values lives in its row and entries.
        // Any other index can read rows further down.
        private static bool ReachesDescendants(MemberValue row, TypeBinding type)
        {
            if (row.comparer is { kind: NeoCollectionComparerKind.Value })
                return true;
            if (row is ObjectMemberValue)
                return type.Head!.Type is not (MemberKind.String or MemberKind.Enum);
            bool leafEntries = type is { Kind: TypeBindingKind.Closed, Head: { Type: var kind } }
                && (kind == MemberKind.String || (kind != MemberKind.Tuple && NeoTypeRules.IsValueKind(kind)));
            return !leafEntries;
        }

        private static void DropStoredIndex(ComparerSchemaCache cache, (NeoValueOwnership, string) key)
        {
            if (!cache.StoredIndexes.Remove(key, out var index))
                return;
            index.Valid = false;
            if (index.ReachesDescendants)
                cache.DescendantStoredIndexes--;
        }

        internal static StoredEqualityIndex? CachedStoredEquality(NeoClient client, NeoValueOwnership ownership, string rowId) =>
            comparerCaches.TryGetValue(client, out var cache) && cache.StoredIndexes.TryGetValue((ownership, rowId), out var index) && index.Valid
                ? index : null;

        internal static void PreserveStoredEquality(StoredEqualityIndex? index, MemberValue row, NeoWritePlan plan)
        {
            if (index is not { Valid: true } || ReferenceEquals(index.PendingRow, row))
                return;
            index.PendingRow = row;
            plan.AfterNotifications(() => { index.PendingRow = null; index.PendingEntries.Clear(); });
        }

        internal static void DiscardStoredEquality(NeoClient client)
        {
            if (!comparerCaches.TryGetValue(client, out var cache))
                return;
            foreach (var index in cache.StoredIndexes.Values)
                index.Valid = false;
            cache.StoredIndexes.Clear();
            cache.DescendantStoredIndexes = 0;
        }

        internal static bool HasStoredEqualityIndexes(NeoClient client) =>
            comparerCaches.TryGetValue(client, out var cache) && cache.StoredIndexes.Count != 0;

        internal static void InvalidateStoredEquality(NeoClient client, NeoValueOwnership ownership, string rowId, MemberValue? stagedRow = null)
        {
            if (!comparerCaches.TryGetValue(client, out var cache) || cache.StoredIndexes.Count == 0)
                return;
            // Unless an index reaches below its entries, only the written row
            // and its parent can hold one this write stales. Two steps can't
            // cycle, so only the full walk tracks the rows it visited.
            int steps = cache.DescendantStoredIndexes == 0 ? 2 : int.MaxValue;
            var visited = steps == 2 ? null : new HashSet<(NeoValueOwnership, string)>();
            string current = rowId;
            string? child = null;
            do
            {
                if (visited?.Add((ownership, current)) == false)
                    break;
                bool valueOnly = child is not null && cache.StoredIndexes.ContainsKey((ownership, current))
                    && client.TryGetValue(ownership, current, out ObjectMemberValue? dictionary)
                    && dictionary.comparer?.valueId != child
                    && dictionary.value?.ContainsKey(child) != true;
                if (!valueOnly && cache.StoredIndexes.TryGetValue((ownership, current), out var index))
                {
                    bool ownMutation = child is null && index.PendingRow is { } expected
                        && (stagedRow is not null ? ReferenceEquals(expected, stagedRow)
                            : client.TryGetValue(ownership, current, out MemberValue? actual) && ReferenceEquals(expected, actual));
                    bool newEntry = stagedRow is null && child is not null && index.PendingEntries.Contains(child);
                    if (!ownMutation && !newEntry)
                        DropStoredIndex(cache, (ownership, current));
                }
                child = current;
            }
            while (--steps > 0 && cache.StoredIndexes.Count != 0
                && client.TryFindOwnedParent(ownership, current, out current!, out ownership));
        }

        internal static object? StoredDictionaryRuntimeKey(ObjectMemberValue row, NeoValueOwnership ownership, string slot, Context ctx)
        {
            ctx.client.TryInferMemberForValueId(row.id, out var member);
            if (member is not DictionaryMember { keyMemberId: not null } dictionary)
                return slot;
            return DictionaryIndex(row, ownership, dictionary, ctx).VisibleKeys![slot];
        }

        internal static StoredEqualityIndex DictionaryIndex(ObjectMemberValue row, NeoValueOwnership ownership, DictionaryMember dictionary, Context ctx)
        {
            if (CachedStoredEquality(ctx.client, ownership, row.id) is { } cached)
                return cached;
            var keyMember = ctx.client.TryResolveDictionaryKeyMember(dictionary, row);
            object? KeyValue(string item) => keyMember is not null
                ? ResolveValueIfId(item, ctx, preferredOwnership: ownership, member: keyMember)
                : dictionary.KeyKind == NeoDictionaryKeyKind.Enum ? MarkEnumValue(new object?[] { item }) : item;
            var type = keyMember is null ? DictionaryKeyType(dictionary, ctx.client) : DictionaryKeyBinding(keyMember, ctx.client);
            return GetStoredEqualityIndex(row, type, ownership, ctx,
                row.value?.Keys ?? (IEnumerable<string>)Array.Empty<string>(), KeyValue, keyMember is not null);
        }

        internal static string? StoredDictionaryKey(ObjectMemberValue row, NeoValueOwnership ownership, object? key, Context ctx,
            out StoredEqualityIndex? index, DictionaryMember? declared = null)
        {
            index = null;
            if (declared is null && ctx.client.TryInferMemberForValueId(row.id, out var member))
                declared = member as DictionaryMember;
            if (row.comparer is null && declared?.keyMemberId is null)
            {
                if (key is object?[] { Length: 1 } ids)
                    key = ids[0];
                return key is string text && row.value?.ContainsKey(text) == true ? text : null;
            }
            if (declared is not { } dictionary)
                throw new NSGetterRuntimeError($"Dictionary '{row.id}' has no declared key type.");
            index = DictionaryIndex(row, ownership, dictionary, ctx);
            return index.Find(dictionary.KeyKind == NeoDictionaryKeyKind.Enum && key is string option
                ? MarkEnumValue(new object?[] { option }) : key);
        }

        private static bool TryStoredSetContains(object? collection, object? candidate, BoundEquality requested, Context ctx, out bool contains)
        {
            contains = false;
            if (FindRowReference(collection, ctx) is not { } reference || reference.CollectionMember(ctx.client) is not SetMember
                || ctx.client.ReadValue(reference.ownership, reference.valueId, ref reference.node) is not ArrayMemberValue row)
                return false;
            if (requested.Comparer is not null)
                return false;
            if (!SetDecidesByEquality(row, requested.Default.Type, ctx))
            {
                contains = SetHoldsKey(collection, candidate, reference.EntryMember(ctx.client)!, ctx);
                return true;
            }
            contains = StoredSetEqualityIndex(row, requested.Default.Type, reference, reference.EntryMember(ctx.client), ctx).Find(candidate) is not null;
            return true;
        }

        // The resolver closes over its arguments, so it has its own method: a
        // closure in a caller would allocate on every probe of any set.
        private static StoredEqualityIndex StoredSetEqualityIndex(ArrayMemberValue row, TypeBinding entryType, RowReference reference,
            Member? entryMember, Context ctx) =>
            GetStoredEqualityIndex(row, entryType, reference.ownership, ctx, row.value ?? Array.Empty<string>(),
                id => ResolveValueIfId(id, ctx, preferredOwnership: reference.ownership, member: entryMember));
    }
}
