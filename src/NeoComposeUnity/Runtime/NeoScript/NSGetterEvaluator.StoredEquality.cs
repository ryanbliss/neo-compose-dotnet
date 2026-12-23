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
            private bool readsLocale;

            // A warm lookup skips resolving and hashing every stored entry.
            // Replay its locale input even when the probe finds no match.
            internal StoredEqualityIndex Observe()
            {
                if (readsLocale)
                    client.ReadLocalization();
                return this;
            }
            private bool valid = true;
            // Localized values can change equality and hashes without a row write.
            internal bool Valid
            {
                get => valid && localization.Revision == localizationRevision;
                set => valid = value;
            }
            // A probe outside candidate evaluation must not execute authored code.
            internal bool UsesPrimitiveEquality => equality.Comparer == null
                && equality.Default.Type.Head?.Type is MemberKind.String or MemberKind.Int or MemberKind.Bool;
            internal int ProbeHash;
            internal object? ProbeValue;
            internal MemberValue? PendingRow;
            internal readonly HashSet<string> PendingEntries = new(StringComparer.Ordinal);
            internal readonly (NeoValueOwnership Ownership, string Id) Key;
            private readonly NeoClient client;
            private readonly bool ownedEntries;
            private readonly bool composite;
            private readonly bool hashesWithScript;
            private readonly string? comparerId;
            private ComparerSchemaCache? cache;
            private readonly Dictionary<string, HashSet<string>>? entryReads;
            private HashSet<string>? probeReads;
            private Dictionary<string, int>? inputCounts;

            internal StoredEqualityIndex(BoundEquality equality, Context ctx, MemberValue row, NeoValueOwnership ownership, bool valueKeys)
            {
                this.equality = equality;
                client = ctx.client;
                localization = client.Localization;
                localizationRevision = localization.Revision;
                Key = (ownership, row.id);
                ownedEntries = valueKeys || row is ArrayMemberValue;
                comparerId = row.comparer?.valueId;
                var type = equality.Default.Type;
                composite = !(type is { Kind: TypeBindingKind.Closed, Head: { Type: var kind } }
                    && (kind == MemberKind.String || (kind != MemberKind.Tuple && NeoTypeRules.IsValueKind(kind))));
                // A Create delegate can read the same inputs for scalar and
                // composite keys. Set equality hashes the elements of the set.
                hashesWithScript = equality.Comparer switch
                {
                    null => composite && NeedsEqualityDispatch(type, ctx, hashOnly: true),
                    NeoBuiltInComparer { Kind: NeoBuiltInComparerKind.ReferenceEquality } => false,
                    NeoBuiltInComparer { Kind: NeoBuiltInComparerKind.Default or NeoBuiltInComparerKind.SetEquality } builtIn =>
                        NeedsEqualityDispatch(builtIn.Type!, ctx, hashOnly: true),
                    _ => true,
                };
                if (composite || hashesWithScript || comparerId is not null)
                    entryReads = new(StringComparer.Ordinal);
                if (valueKeys)
                    VisibleKeys = new Dictionary<string, object?>(StringComparer.Ordinal);
            }

            // Use the evaluator's existing read capture, including reads
            // outside the key's store. No traversal of a sparse payload.
            private readonly struct Capture : IDisposable
            {
                private readonly NeoClient client;
                private readonly NeoClient.ValueReadCapture values;
                private readonly NeoClient.GetterCaptureFrame previous;
                internal readonly HashSet<string> Reads;
                private readonly HashSet<string>? previousHeld;

                internal Capture(NeoClient client)
                {
                    this.client = client;
                    Reads = client.RentIdSet();
                    values = client.CaptureValueReads(Reads);
                    previousHeld = client.HeldMemberReads;
                    client.HeldMemberReads = Reads;
                    previous = client.BeginGetterReadCapture(edges: false, readsOnly: true);
                }

                public void Dispose()
                {
                    var frame = client.EndGetterReadCapture(previous);
                    if (frame.reads is { } rows)
                        for (int i = 0; i < rows.Count; i++)
                            Reads.Add(rows.items[i]);
                    client.RecycleGetterCapture(frame);
                    client.HeldMemberReads = previousHeld;
                    values.Dispose();
                }
            }

            internal void Build(IEnumerable<string> ids, Func<string, object?> resolve)
            {
                // Per-entry captures already cover composite keys and authored
                // hash functions. For scalar strings, one capture sees both
                // direct localization and a memoized template's replayed reads.
                if (entryReads is null && equality.Default.Type.Head?.Type == MemberKind.String)
                {
                    var previous = client.BeginGetterReadCapture(edges: false, readsOnly: true);
                    try
                    {
                        foreach (string id in ids)
                            Add(id, resolve(id));
                    }
                    finally
                    {
                        var capture = client.EndGetterReadCapture(previous);
                        readsLocale = capture.reads!.Contains(NeoClient.LocaleDependency);
                        client.RecycleGetterCapture(capture);
                    }
                    return;
                }
                foreach (string id in ids)
                {
                    if (entryReads is null)
                        Add(id, resolve(id));
                    else
                    {
                        var capture = new Capture(client);
                        using (capture)
                            Add(id, resolve(id));
                        RememberInputs(id, capture.Reads);
                    }
                }
            }

            private void RememberInputs(string id, HashSet<string> reads)
            {
                // An incremental insert can introduce a localized comparer input.
                readsLocale |= reads.Remove(NeoClient.LocaleDependency);
                reads.Remove(Key.Id);
                if (ownedEntries)
                    reads.Remove(id);
                if (hashesWithScript && reads.Count != 0)
                    client.ExcludeStaticHashInputs(reads);
                if (composite)
                    reads.UnionWith(client.EnumerateContainerMemberValueIds(Key.Ownership, id));
                if (reads.Count == 0)
                {
                    client.ReturnIdSet(reads);
                    return;
                }
                entryReads!.Add(id, reads);
                if (cache is not null)
                    foreach (string input in reads)
                        Watch(input);
            }

            internal void Publish(ComparerSchemaCache target)
            {
                cache = target;
                if (comparerId is not null)
                {
                    Watch(comparerId);
                    foreach (string input in client.EnumerateContainerMemberValueIds(Key.Ownership, comparerId))
                        Watch(input);
                }
                if (ownedEntries)
                    foreach (string id in hashes.Keys)
                        Watch(id);
                if (entryReads is not null)
                    foreach (var reads in entryReads.Values)
                        foreach (string input in reads)
                            Watch(input);
            }

            private void Watch(string id)
            {
                // Several entries can depend on the same row. Removing one
                // only releases its own edges.
                if (entryReads is not null)
                {
                    inputCounts ??= new(StringComparer.Ordinal);
                    if (inputCounts.TryGetValue(id, out int count))
                    {
                        inputCounts[id] = count + 1;
                        return;
                    }
                    inputCounts.Add(id, 1);
                }
                Subscribe(id);
            }

            internal void Subscribe(string id)
            {
                var readers = cache!.EqualityReaders;
                if (!readers.TryGetValue(id, out var indexes))
                    readers.Add(id, indexes = new());
                indexes.Add(this);
            }

            private void Unsubscribe(string id)
            {
                if (cache!.EqualityReaders.TryGetValue(id, out var indexes)
                    && indexes.Remove(this) && indexes.Count == 0)
                    cache.EqualityReaders.Remove(id);
            }

            internal void Unpublish()
            {
                Valid = false;
                if (inputCounts is not null)
                {
                    foreach (string id in inputCounts.Keys)
                        Unsubscribe(id);
                }
                else if (ownedEntries)
                    foreach (string id in hashes.Keys)
                        Unsubscribe(id);
                cache = null;
            }

            private void Unwatch(string id)
            {
                if (inputCounts is not null)
                {
                    if (--inputCounts[id] != 0)
                        return;
                    inputCounts.Remove(id);
                }
                Unsubscribe(id);
            }

            private void ForgetEntry(string id)
            {
                if (cache is null)
                    return;
                if (ownedEntries)
                    Unwatch(id);
                if (entryReads is not null && entryReads.Remove(id, out var reads))
                {
                    foreach (string input in reads)
                        Unwatch(input);
                    client.ReturnIdSet(reads);
                }
            }

            private int Hash(object? value) => value is null ? 0 : equality.GetHashCode(value);

            internal string? Find(object? candidate, HashSet<string>? matches = null)
            {
                int hash;
                HashSet<string>? reads = null;
                if (entryReads is null)
                    hash = Hash(candidate);
                else
                {
                    var capture = new Capture(client);
                    using (capture)
                        hash = Hash(candidate);
                    reads = capture.Reads;
                }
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
                    if (probeReads is not null)
                        client.ReturnIdSet(probeReads);
                    probeReads = reads;
                }
            }
            internal void Add(string id, object? value, int? knownHash = null)
            {
                int hash = knownHash ?? Hash(value);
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
                if (cache is not null)
                {
                    if (ownedEntries)
                        Watch(id);
                    if (entryReads is not null)
                    {
                        RememberInputs(id, probeReads ?? client.RentIdSet());
                        probeReads = null;
                    }
                }
            }
            internal void Remove(string id)
            {
                if (!hashes.Remove(id, out int hash))
                    return;
                ForgetEntry(id);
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
                    {
                        ForgetEntry(id);
                        affected.Add(hash);
                    }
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
                foreach (string id in hashes.Keys)
                    ForgetEntry(id);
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
                return index.Observe();
            index = new StoredEqualityIndex(StoredEquality(row, type, ownership, ctx), ctx, row, ownership, valueKeys);
            // Publish only after every entry hashes successfully.
            index.Build(ids, resolve);
            DropStoredIndex(cache, key);
            cache.StoredIndexes.Add(key, index);
            index.Publish(cache);
            return index;
        }

        private static void DropStoredIndex(ComparerSchemaCache cache, (NeoValueOwnership, string) key)
        {
            if (cache.StoredIndexes.Remove(key, out var index))
                index.Unpublish();
        }

        internal static StoredEqualityIndex? CachedStoredEquality(NeoClient client, NeoValueOwnership ownership, string rowId) =>
            client.Comparers is { } cache && cache.StoredIndexes.TryGetValue((ownership, rowId), out var index) && index.Valid
                ? index.Observe() : null;

        internal static void PreserveStoredEquality(StoredEqualityIndex? index, MemberValue row, NeoWritePlan plan)
        {
            if (index is not { Valid: true } || ReferenceEquals(index.PendingRow, row))
                return;
            index.PendingRow = row;
            plan.AfterNotifications(() => { index.PendingRow = null; index.PendingEntries.Clear(); });
        }

        internal static void DiscardStoredEquality(NeoClient client)
        {
            if (client.Comparers is not { } cache)
                return;
            foreach (var index in cache.StoredIndexes.Values)
                index.Valid = false;
            cache.StoredIndexes.Clear();
            cache.EqualityReaders.Clear();
        }

        internal static bool HasStoredEqualityIndexes(NeoClient client) =>
            client.Comparers is { } cache && cache.StoredIndexes.Count != 0;

        internal static void InvalidateStoredEquality(NeoClient client, NeoValueOwnership ownership, string rowId, MemberValue? stagedRow = null)
        {
            if (client.Comparers is not { } cache || cache.StoredIndexes.Count == 0)
                return;
            var key = (ownership, rowId);
            if (cache.StoredIndexes.TryGetValue(key, out var index))
            {
                bool ownMutation = index.PendingRow is { } expected
                    && (stagedRow is not null ? ReferenceEquals(expected, stagedRow)
                        : client.TryGetValue(ownership, rowId, out MemberValue? actual) && ReferenceEquals(expected, actual));
                if (!ownMutation)
                    DropStoredIndex(cache, key);
            }
            if (!cache.EqualityReaders.Remove(rowId, out var readers))
                return;
            // Detach the bucket before unpublishing its readers. Nested keys
            // can be inputs to several indexes at once.
            foreach (var reader in readers)
            {
                if (stagedRow is null && reader.PendingEntries.Contains(rowId))
                    reader.Subscribe(rowId);
                else
                    DropStoredIndex(cache, reader.Key);
            }
        }

        internal static bool ObservesEquality(NeoClient client, NeoValueOwnership ownership, string id) =>
            client.Comparers is { } cache && (cache.StoredIndexes.ContainsKey((ownership, id))
                || cache.EqualityReaders.ContainsKey(id));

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
                : dictionary.KeyKind == NeoDictionaryKeyKind.Enum ? EnumOption(item) : item;
            var type = keyMember is null ? DictionaryKeyType(dictionary, ctx.client) : CollectionKeyBinding(keyMember, ctx.client);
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
                ? EnumOption(option) : key);
        }

        private static bool TryStoredSetContains(object? collection, object? candidate, BoundEquality? requested, Context ctx, out bool contains)
        {
            contains = false;
            if (requested?.Comparer != null || FindRowReference(collection, ctx) is not { } reference
                || reference.CollectionMember(ctx.client) is not SetMember)
                return false;
            var live = ctx.client.ReadTrackedReference(reference.valueId, ref reference.node, reference.ownership);
            var row = (reference.CollectionSource ?? live) as ArrayMemberValue;
            var member = reference.EntryMember(ctx.client);
            if (requested != null)
            {
                if (row == null)
                    return false;
                if (SetDecidesByEquality(row, requested.Default.Type, ctx))
                {
                    contains = HasMatch(row, requested.Default.Type);
                    return true;
                }
            }
            if (member == null)
                return false;
            // A typed call can have a different static type from the stored entry.
            if (row != null && (row.comparer != null || MayHaveAuthoredEquality(member, ctx)))
            {
                var type = NeoTypeBindings.FromTypeInfo(NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                    ctx.client, member, NeoScriptExecutor.CollectionRowEnv(ctx.client, row), new HashSet<string>()));
                if (SetDecidesByEquality(row, type, ctx))
                {
                    contains = HasMatch(row, type);
                    return true;
                }
            }
            if (candidate == null)
                return true;
            // A tracked probe must still observe each entry once per capture.
            // Otherwise reuse the primitive index already maintained by writes.
            if (row != null && ReferenceEquals(row, live) && ctx.client.ReadsWithoutCapture
                && CachedStoredEquality(ctx.client, reference.ownership, row.id) is { UsesPrimitiveEquality: true } index)
            {
                contains = index.Find(candidate) != null;
                return true;
            }
            string? key = member is ClassMember
                ? ReferenceKeyOf(candidate, ctx) as string
                : StoredSetProbeKey(member, candidate, ctx, row);
            contains = key != null && StoredSetKeysOf(collection, row, member, ctx).Contains(key);
            return true;

            // An old array has no live buckets. Use the snapshot's comparer
            // without publishing an index under the replacement's row id.
            bool HasMatch(ArrayMemberValue source, TypeBinding type) => ReferenceEquals(source, live)
                ? StoredSetEqualityIndex(source, type, reference, member, ctx).Find(candidate) != null
                : EqualityIndexOf(collection, candidate, StoredEquality(source, type, reference.ownership, ctx), false, ctx) >= 0;
        }

        // The resolver closes over its arguments, so it has its own method: a
        // closure in a caller would allocate on every probe of any set.
        private static StoredEqualityIndex StoredSetEqualityIndex(ArrayMemberValue row, TypeBinding entryType, RowReference reference,
            Member? entryMember, Context ctx) =>
            GetStoredEqualityIndex(row, entryType, reference.ownership, ctx, row.value ?? Array.Empty<string>(),
                id => ResolveValueIfId(id, ctx, preferredOwnership: reference.ownership, member: entryMember));
    }
}
