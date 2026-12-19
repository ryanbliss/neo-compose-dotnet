// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// The read side every P108 set shares: owned Sets, multi-select Enums,
    /// and multi-select Lookups. This extends the BCL read-only set on
    /// modern profiles and supplies its queries on Unity 6.
    /// </summary>
    public interface INeoReadOnlySet<T>
#if NET5_0_OR_GREATER || NET10_0_OR_GREATER
        : IReadOnlySet<T>
    {
#else
        : IReadOnlyCollection<T>
    {
        bool Contains(T item);

        bool IsSubsetOf(IEnumerable<T> other);

        bool IsProperSubsetOf(IEnumerable<T> other);

        bool IsSupersetOf(IEnumerable<T> other);

        bool IsProperSupersetOf(IEnumerable<T> other);

        bool Overlaps(IEnumerable<T> other);

        bool SetEquals(IEnumerable<T> other);
#endif

        IEqualityComparer<T> Comparer
        {
            get;
        }

        bool TryGetValue(T equalValue, [MaybeNullWhen(false)] out T actualValue);

        /// <summary>
        /// P112 §8. The writable view of this set, when its store takes
        /// writes and its member isn't readonly.
        /// </summary>
        bool TryWritable(out ICollection<T> writable);
    }

    public static class NeoSetExtensions
    {
        public static void CopyTo<T>(this INeoReadOnlySet<T> set, T[] array) =>
            set.CopyTo(array, 0, set.Count);

        public static void CopyTo<T>(this INeoReadOnlySet<T> set, T[] array, int arrayIndex) =>
            set.CopyTo(array, arrayIndex, set.Count);

        public static void CopyTo<T>(this INeoReadOnlySet<T> set, T[] array, int arrayIndex, int count)
        {
            if (array is null)
                throw new ArgumentNullException(nameof(array));
            if (arrayIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(arrayIndex));
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (arrayIndex > array.Length - count)
                throw new ArgumentException("The destination array has insufficient space.", nameof(array));
            if (count == 0)
                return;
            foreach (T item in set)
            {
                array[arrayIndex++] = item;
                if (--count == 0)
                    break;
            }
        }
    }

    /// <summary>
    /// What <see cref="NeoSetAlgebra"/> needs from a set: entry keys, and the
    /// key an item would hold (null when it can match no entry).
    /// </summary>
    internal interface INeoKeyedSet<T>
    {
        int Count
        {
            get;
        }

        string? KeyOf(T item);

        bool HoldsKey(string key);

        List<string> EntryKeys();
    }

    internal interface INeoMutableKeyedSet<T> : INeoKeyedSet<T>, IEnumerable<T>, INeoCollectionView
    {
        bool Add(T item);

        bool Remove(T item);

        /// <summary>Removes the entries holding <paramref name="keys"/> with one write.</summary>
        void RemoveKeys(IEnumerable<string> keys);
    }

    public partial class NeoClient
    {
        // Predicate callbacks can reach this row through another view. Keep
        // at most one pending filter per client, and detach it before writing
        // so the write's own reads cannot recursively flush it.
        private PendingSetRemovals? currentSetRemovals;
        internal PendingSetRemovals? SetRemovals
        {
            get => currentSetRemovals;
            set => SetReadScope(ref currentSetRemovals, value);
        }
    }

    internal sealed class PendingSetRemovals
    {
        private readonly NeoClient client;
        private readonly Action<HashSet<string>> apply;
        private readonly bool ownsEntries;
        private readonly HashSet<string> removed = new(StringComparer.Ordinal);
        private string[] indexedIds;
        private string? rowId;
        private NeoValueOwnership ownership;

        internal PendingSetRemovals(NeoClient client, string[] snapshot, Action<HashSet<string>> apply, bool ownsEntries)
        {
            this.client = client;
            indexedIds = snapshot;
            this.apply = apply;
            this.ownsEntries = ownsEntries;
        }

        internal string[]? CurrentIds(INeoCollectionView set)
        {
            if (client.SetRemovals == this)
                return indexedIds;
            client.SetRemovals?.Flush();
            var node = set.CollectionNode!;
            if (node.value is not ArrayMemberValue { value: { } ids } row)
                return null;
            rowId = row.id;
            ownership = node.ownership;
            indexedIds = ids;
            return ids;
        }

        internal bool Remove(string? id)
        {
            if (id is null || !removed.Add(id))
                return false;
            client.SetRemovals = this;
            return true;
        }

        internal int? CountFor(NeoValueOwnership owner, string? id) =>
            owner == ownership && id == rowId ? indexedIds.Length - removed.Count : null;

        internal bool Touches(string? id) => id == rowId || (ownsEntries && id is not null && removed.Contains(id));

        // A predicate may edit a survivor whose hash depends on the edited
        // row. Finish the removals before invalidating that set's index.
        internal bool AffectedByWrite(string id)
        {
            if (Touches(id))
                return true;
            if (client.Comparers is { } cache && cache.EqualityReaders.TryGetValue(id, out var indexes))
                foreach (var index in indexes)
                    if (index.Key == (ownership, rowId))
                        return true;
            return false;
        }

        internal void Observe(string? id)
        {
            if (Touches(id))
                Flush();
        }

        internal void Flush()
        {
            if (client.SetRemovals != this)
                return;
            client.SetRemovals = null;
            apply(removed);
            removed.Clear();
        }
    }

    /// <summary>
    /// The <see cref="ISet{T}"/> operations, written once over entry keys so
    /// owned and enum sets agree on equality. Each snapshots
    /// <c>other</c> before writing, so <c>set.UnionWith(set)</c> is safe.
    /// </summary>
    internal static class NeoSetAlgebra
    {
        private readonly struct Snapshot<T>
        {
            internal readonly List<T> Items;
            internal readonly HashSet<string> Keys;
            // Items no entry can equal, e.g. new Class values.
            internal readonly int Unkeyed;

            internal Snapshot(INeoKeyedSet<T> set, IEnumerable<T> other)
            {
                if (other is null)
                    throw new ArgumentNullException(nameof(other));
                Items = new List<T>(other);
                Keys = new HashSet<string>(StringComparer.Ordinal);
                Unkeyed = 0;
                foreach (T item in Items)
                {
                    if (set.KeyOf(item) is { } key)
                        Keys.Add(key);
                    else
                        Unkeyed++;
                }
            }

            internal int DistinctCount => Keys.Count + Unkeyed;
        }

        // A comparer can put several stored rows in one bucket. Consume
        // them in storage order, as repeated calls to Remove(item) would.
        // Wrap the key so null participates in the same comparer as other items.
        private sealed class RemovalComparer<T> : IEqualityComparer<ValueTuple<T>>
        {
            private readonly IEqualityComparer<T> comparer;

            internal RemovalComparer(IEqualityComparer<T> comparer) => this.comparer = comparer;

            public bool Equals(ValueTuple<T> left, ValueTuple<T> right) => comparer.Equals(left.Item1, right.Item1);

            public int GetHashCode(ValueTuple<T> key) => key.Item1 is null ? 0 : comparer.GetHashCode(key.Item1);
        }

        private static Func<T, string?> RemovalLookup<T>(NeoSet<T> set, string[] ids)
        {
            var buckets = new Dictionary<ValueTuple<T>, Queue<string>>(ids.Length, new RemovalComparer<T>(set.Comparer));
            int index = 0;
            foreach (var item in set)
            {
                var key = ValueTuple.Create(item);
                if (!buckets.TryGetValue(key, out var queue))
                    buckets.Add(key, queue = new());
                queue.Enqueue(ids[index++]);
            }
            return item => buckets.TryGetValue(ValueTuple.Create(item), out var queue) && queue.Count > 0 ? queue.Dequeue() : null;
        }

        internal static int RemoveWhere<T>(INeoMutableKeyedSet<T> set, Predicate<T> match, Action<HashSet<string>>? removeOwned = null, Action? beforeWrite = null)
        {
            if (match is null)
                throw new ArgumentNullException(nameof(match));
            beforeWrite?.Invoke();
            int removed = 0;
            var client = set.CollectionClient!;
            // Stored arrays are immutable. Pair each snapshot item with its
            // physical id, even when multiple owned values compare equal.
            client.RunTransaction(() =>
            {
                if (set.CollectionNode!.value is not ArrayMemberValue { value: { Length: > 0 } ids })
                    return;
                var items = new List<T>(set);
                var pending = new PendingSetRemovals(client, ids, removeOwned ?? (keys => set.RemoveKeys(keys)), removeOwned is not null);
                try
                {
                    string[]? indexed = null;
                    Func<T, string?>? find = null;
                    NeoScript.NSGetterEvaluator.StoredEqualityIndex? equality = null;
                    HashSet<string>? live = null;
                    for (int i = 0; i < items.Count; i++)
                    {
                        T item = items[i];
                        if (!match(item))
                            continue;
                        // A field edit or a locale switch can change equality
                        // without replacing the array of physical ids.
                        if (equality is { Valid: false })
                        {
                            pending.Flush();
                            indexed = null;
                        }
                        if (pending.CurrentIds(set) is not { } current)
                            continue;
                        if (!ReferenceEquals(indexed, current))
                        {
                            // Only nested writes can replace the immutable array.
                            // Owned values may be reinserted with new row ids.
                            bool replaced = !ReferenceEquals(current, ids);
                            if (set is NeoSet<T> owned)
                            {
                                equality = owned.StoredSetIndex();
                                find = replaced || equality is not null ? RemovalLookup(owned, current) : null;
                            }
                            else if (replaced)
                                live = new HashSet<string>(current, StringComparer.Ordinal);
                            indexed = current;
                        }
                        if (live?.Contains(ids[i]) == false)
                            continue;
                        if (pending.Remove(find is null ? ids[i] : find(item)))
                            removed++;
                    }
                }
                finally
                {
                    pending.Flush();
                }
            });
            return removed;
        }

        internal static string[] Excluding(string[] ids, IEnumerable<string> keys)
        {
            var removed = new HashSet<string>(keys, StringComparer.Ordinal);
            return Array.FindAll(ids, id => !removed.Contains(id));
        }

        internal static void UnionWith<T>(INeoMutableKeyedSet<T> set, IEnumerable<T> other)
        {
            foreach (T item in new Snapshot<T>(set, other).Items)
                set.Add(item);
        }

        internal static void ExceptWith<T>(INeoMutableKeyedSet<T> set, IEnumerable<T> other)
        {
            var snapshot = new Snapshot<T>(set, other);
            if (snapshot.Keys.Count > 0)
                set.RemoveKeys(snapshot.Keys);
        }

        internal static void IntersectWith<T>(INeoMutableKeyedSet<T> set, IEnumerable<T> other)
        {
            var snapshot = new Snapshot<T>(set, other);
            var removed = new List<string>();
            foreach (string key in set.EntryKeys())
            {
                if (!snapshot.Keys.Contains(key))
                    removed.Add(key);
            }
            if (removed.Count > 0)
                set.RemoveKeys(removed);
        }

        internal static void SymmetricExceptWith<T>(INeoMutableKeyedSet<T> set, IEnumerable<T> other)
        {
            var snapshot = new Snapshot<T>(set, other);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (T item in snapshot.Items)
            {
                string? key = set.KeyOf(item);
                if (key is null)
                {
                    set.Add(item);
                    // Adding the first entry can resolve an open generic slot.
                    if (set.KeyOf(item) is { } addedKey)
                        seen.Add(addedKey);
                    continue;
                }
                if (!seen.Add(key))
                    continue;
                if (set.HoldsKey(key))
                    set.Remove(item);
                else
                    set.Add(item);
            }
        }

        internal static bool IsSubsetOf<T>(INeoKeyedSet<T> set, IEnumerable<T> other) =>
            IsSubsetOf(set, new Snapshot<T>(set, other));

        internal static bool IsProperSubsetOf<T>(INeoKeyedSet<T> set, IEnumerable<T> other)
        {
            var snapshot = new Snapshot<T>(set, other);
            return snapshot.DistinctCount > set.Count && IsSubsetOf(set, snapshot);
        }

        internal static bool IsSupersetOf<T>(INeoKeyedSet<T> set, IEnumerable<T> other)
        {
            if (other is null)
                throw new ArgumentNullException(nameof(other));
            var keys = new HashSet<string>(set.EntryKeys(), StringComparer.Ordinal);
            foreach (T item in other)
                if (set.KeyOf(item) is not { } key || !keys.Contains(key))
                    return false;
            return true;
        }

        internal static bool IsProperSupersetOf<T>(INeoKeyedSet<T> set, IEnumerable<T> other)
        {
            var snapshot = new Snapshot<T>(set, other);
            return set.Count > snapshot.DistinctCount && IsSupersetOf(set, snapshot);
        }

        internal static bool Overlaps<T>(INeoKeyedSet<T> set, IEnumerable<T> other)
        {
            if (other is null)
                throw new ArgumentNullException(nameof(other));
            if (set.Count == 0)
                return false;
            var keys = new HashSet<string>(set.EntryKeys(), StringComparer.Ordinal);
            foreach (T item in other)
                if (set.KeyOf(item) is { } key && keys.Contains(key))
                    return true;
            return false;
        }

        internal static bool SetEquals<T>(INeoKeyedSet<T> set, IEnumerable<T> other)
        {
            var snapshot = new Snapshot<T>(set, other);
            return snapshot.DistinctCount == set.Count && IsSubsetOf(set, snapshot);
        }

        private static bool IsSubsetOf<T>(INeoKeyedSet<T> set, Snapshot<T> snapshot)
        {
            foreach (string key in set.EntryKeys())
            {
                if (!snapshot.Keys.Contains(key))
                    return false;
            }
            return true;
        }

        private static bool IsSupersetOf<T>(INeoKeyedSet<T> set, Snapshot<T> snapshot)
        {
            if (snapshot.Unkeyed > 0)
                return false;
            return snapshot.Keys.IsSubsetOf(set.EntryKeys());
        }
    }

    /// <summary>
    /// A P108 Set member: an ordered List whose entries are unique by their
    /// §3 key. Enumeration follows stored order, and indexed wrappers reuse
    /// the List's index accessors.
    /// </summary>
    public class NeoReadOnlySet<T> : NeoReadOnlyList<T>, INeoReadOnlySet<T>, INeoKeyedSet<T>
    {
        private protected readonly Func<T, NeoValueWritePayload?> serializeItem;

        public NeoReadOnlySet(
            NeoClient client,
            NeoMemberList node,
            Func<NeoClient, NeoMember, T> createItem,
            Func<T, NeoValueWritePayload?> serializeItem)
            : base(client, node, createItem)
        {
            this.serializeItem = serializeItem ?? throw new ArgumentNullException(nameof(serializeItem));
        }

        /// <summary>
        /// Subscribes to any change inside this set (adds, removes, entry
        /// edits). The handler receives this set and the change source.
        /// Dispose the returned subscription to stop listening.
        /// </summary>
        public IDisposable OnChanged(Action<NeoReadOnlySet<T>, NeoChangeSource> handler)
        {
            return NeoCollectionSubscription.Watch(node, client, this, handler);
        }

        public IEqualityComparer<T> Comparer => node.SetComparer<T>();

        public bool IsSubsetOf(IEnumerable<T> other) => node.UsesSetEquality()
            ? new HashSet<T>(this, Comparer).IsSubsetOf(other) : NeoSetAlgebra.IsSubsetOf(this, other);

        public bool IsProperSubsetOf(IEnumerable<T> other) => node.UsesSetEquality()
            ? new HashSet<T>(this, Comparer).IsProperSubsetOf(other) : NeoSetAlgebra.IsProperSubsetOf(this, other);

        public bool IsSupersetOf(IEnumerable<T> other)
        {
            if (!node.UsesSetEquality())
                return NeoSetAlgebra.IsSupersetOf(this, other);
            if (other is null)
                throw new ArgumentNullException(nameof(other));
            foreach (T item in other)
                if (!Contains(item))
                    return false;
            return true;
        }

        public bool IsProperSupersetOf(IEnumerable<T> other) => node.UsesSetEquality()
            ? new HashSet<T>(this, Comparer).IsProperSupersetOf(other) : NeoSetAlgebra.IsProperSupersetOf(this, other);

        public bool Overlaps(IEnumerable<T> other)
        {
            if (!node.UsesSetEquality())
                return NeoSetAlgebra.Overlaps(this, other);
            if (other is null)
                throw new ArgumentNullException(nameof(other));
            foreach (T item in other)
                if (Contains(item))
                    return true;
            return false;
        }

        public bool SetEquals(IEnumerable<T> other) => node.UsesSetEquality()
            ? new HashSet<T>(this, Comparer).SetEquals(other) : NeoSetAlgebra.SetEquals(this, other);

        string? INeoKeyedSet<T>.KeyOf(T item) => KeyOf(serializeItem(item));

        bool INeoKeyedSet<T>.HoldsKey(string key) => node.FindSetEntry(key) is not null;

        List<string> INeoKeyedSet<T>.EntryKeys()
        {
            var keys = new List<string>(node.Count);
            foreach (NeoMember child in node)
                keys.Add(node.SetEntryKeyOfEntry(child));
            return keys;
        }

        private string? FindEntry(T item)
        {
            if (node.TrySetEquality(item, out _, out _, out string? found))
                return found;
            return KeyOf(serializeItem(item)) is { } key ? node.FindSetEntry(key) : null;
        }

        public new bool Contains(T item) => FindEntry(item) is not null;

        public bool TryGetValue(T equalValue, [MaybeNullWhen(false)] out T actualValue)
        {
            if (FindEntry(equalValue) is { } id && node.TryGetChildById(id, out var child))
            {
                actualValue = createItem(client, child);
                return true;
            }
            actualValue = default;
            return false;
        }

        /// <summary>
        /// P112 §8. The writable view of this set, when its store takes writes and its member isn't readonly.
        /// </summary>
        public bool TryWritable(out ICollection<T> writable)
        {
            if (this is NeoSet<T> match && !match.IsReadOnly)
            {
                writable = match;
                return true;
            }

            writable = null!;
            return false;
        }

        /// <summary>
        /// The key an entry written from <paramref name="payload"/> would
        /// hold, or null when it cannot equal a stored entry. A stored
        /// null uses the same key for every reference type.
        /// </summary>
        private protected string? KeyOf(NeoValueWritePayload? payload)
        {
            if (payload is { isValueReference: true })
                return payload.valueId;
            // An empty generic Set has no stamp, so its entry member is
            // still the unbound slot; nothing can match an empty Set anyway.
            if (node.Count == 0 && node.EntryMember is GenericMember)
                return null;
            if (payload is null || payload.isNull)
                return NeoSetEntryKey.NullEntryKey;
            if (node.EntryMember is ClassMember)
                return null;
            return node.SetEntryKeyOf(payload);
        }
    }

    /// <summary>
    /// Writable <see cref="NeoReadOnlySet{T}"/>. <see cref="Add"/> returns
    /// false and writes nothing when an equal entry exists.
    /// </summary>
    public class NeoSet<T> : NeoReadOnlySet<T>, ISet<T>, INeoMutableKeyedSet<T>
    {
        private readonly Func<NeoMemberListWritable> getWritableNode;
        private readonly Action? beforeWrite;
        private readonly Func<bool>? isReadOnly;

        public NeoSet(
            NeoClient client,
            NeoMemberListWritable node,
            Func<NeoClient, NeoMember, T> createItem,
            Func<T, NeoValueWritePayload?> serializeItem)
            : this(client, node, () => node, createItem, serializeItem)
        {
        }

        public NeoSet(
            NeoClient client,
            NeoMemberList node,
            Func<NeoMemberListWritable> getWritableNode,
            Func<NeoClient, NeoMember, T> createItem,
            Func<T, NeoValueWritePayload?> serializeItem,
            Action? beforeWrite = null,
            Func<bool>? isReadOnly = null)
            : base(client, node, createItem, serializeItem)
        {
            this.getWritableNode = getWritableNode ?? throw new ArgumentNullException(nameof(getWritableNode));
            this.beforeWrite = beforeWrite;
            this.isReadOnly = isReadOnly;
        }

        private NeoMemberListWritable WritableNode()
        {
            var writableNode = getWritableNode();
            node = writableNode;
            return writableNode;
        }

        public bool IsReadOnly => isReadOnly?.Invoke() ?? false;

        public NeoReadOnlySet<T> AsReadOnly() =>
            (NeoReadOnlySet<T>)(readOnlyView ??= new NeoReadOnlySet<T>(client, node, createItem, serializeItem));

        /// <summary>
        /// Appends <paramref name="item"/> unless an equal entry exists.
        /// Returns false, writing nothing, when one does.
        /// </summary>
        public bool Add(T item)
        {
            beforeWrite?.Invoke();
            var writable = WritableNode();
            if (writable.TrySetEquality(item, out var equality, out var candidate, out string? found))
            {
                if (found is not null)
                    return false;
                int hash = equality!.ProbeHash;
                writable.AddSerialized(serializeItem(item), equality, candidate, hash);
                return true;
            }
            NeoValueWritePayload? payload = serializeItem(item);
            if (KeyOf(payload) is { } key && node.FindSetEntry(key) is not null)
                return false;
            writable.AddSerialized(payload);
            return true;
        }

        void ICollection<T>.Add(T item) => Add(item);

        public bool Remove(T item)
        {
            beforeWrite?.Invoke();
            return RemoveItem(item);
        }

        private bool RemoveItem(T item)
        {
            if (node.TrySetEquality(item, out var equality, out _, out string? found))
            {
                if (found is null)
                    return false;
                try
                {
                    WritableNode().RemoveById(found, equality);
                }
                catch { NeoScript.NSGetterEvaluator.DiscardStoredEquality(client); throw; }
                return true;
            }
            if (KeyOf(serializeItem(item)) is not { } key)
                return false;
            if (node.FindSetEntry(key) is not { } valueId)
                return false;
            WritableNode().RemoveById(valueId);
            return true;
        }

        public void Clear()
        {
            beforeWrite?.Invoke();
            WritableNode().ClearSerialized();
        }

        internal NeoScript.NSGetterEvaluator.StoredEqualityIndex? StoredSetIndex() => node.StoredSetIndex()?.Index;

        public int RemoveWhere(Predicate<T> match) =>
            NeoSetAlgebra.RemoveWhere(this, match, ids => WritableNode().RemoveByIds(ids), beforeWrite);

        public void CopyTo(T[] array, int arrayIndex) => this.CopyTo(array, arrayIndex, Count);

        public void UnionWith(IEnumerable<T> other)
        {
            if (!node.UsesSetEquality())
            {
                NeoSetAlgebra.UnionWith(this, other);
                return;
            }
            if (other is null)
                throw new ArgumentNullException(nameof(other));
            foreach (T item in new List<T>(other))
                Add(item);
        }

        public void ExceptWith(IEnumerable<T> other)
        {
            if (!node.UsesSetEquality())
            {
                NeoSetAlgebra.ExceptWith(this, other);
                return;
            }
            if (other is null)
                throw new ArgumentNullException(nameof(other));
            if (ReferenceEquals(this, other))
            {
                Clear();
                return;
            }
            ApplyDifference(other, symmetric: false);
        }

        public void IntersectWith(IEnumerable<T> other)
        {
            if (!node.UsesSetEquality())
            {
                NeoSetAlgebra.IntersectWith(this, other);
                return;
            }
            var keep = new HashSet<T>(other ?? throw new ArgumentNullException(nameof(other)), Comparer);
            RemoveMatching(item => !keep.Contains(item));
        }

        public void SymmetricExceptWith(IEnumerable<T> other)
        {
            if (!node.UsesSetEquality())
            {
                NeoSetAlgebra.SymmetricExceptWith(this, other);
                return;
            }
            ApplyDifference(other ?? throw new ArgumentNullException(nameof(other)), symmetric: true);
        }

        // Probe the cached index once per distinct argument key. A changed
        // comparer can put several physical rows under the same key.
        private void ApplyDifference(IEnumerable<T> other, bool symmetric)
        {
            var removed = new HashSet<string>(StringComparer.Ordinal);
            List<T>? additions = null;
            foreach (T item in new HashSet<T>(other, Comparer))
            {
                node.TrySetEquality(item, out _, out _, out string? found, removed);
                if (symmetric && found is null)
                    (additions ??= new List<T>()).Add(item);
            }
            if (removed.Count > 0)
            {
                beforeWrite?.Invoke();
                WritableNode().RemoveByIds(removed);
            }
            if (additions is not null)
                foreach (T item in additions)
                    Add(item);
        }

        // Unlike RemoveWhere, the membership predicate depends only on the
        // snapshot of the other set. Unlink the selected rows in one write.
        private void RemoveMatching(Predicate<T> matches)
        {
            var removed = new HashSet<string>(StringComparer.Ordinal);
            foreach (NeoMember child in node)
                if (matches(createItem(client, child)))
                    removed.Add(node.EntryValueId(child));
            if (removed.Count == 0)
                return;
            beforeWrite?.Invoke();
            WritableNode().RemoveByIds(removed);
        }

        void INeoMutableKeyedSet<T>.RemoveKeys(IEnumerable<string> keys)
        {
            beforeWrite?.Invoke();
            var valueIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                if (node.FindSetEntry(key) is { } valueId)
                    valueIds.Add(valueId);
            }
            if (valueIds.Count > 0)
                WritableNode().RemoveByIds(valueIds);
        }
    }

    /// <summary>
    /// A NeoScript getter's or native argument's Set, read once. Entries are
    /// already unique; generated values compare by value id, the way stored
    /// Class entries key.
    /// </summary>
    internal sealed class NeoScriptSet<T> : INeoReadOnlySet<T>
    {
        private readonly T[] entries;
        private HashSet<T>? lookup;

        internal NeoScriptSet(T[] entries)
        {
            this.entries = entries;
        }

        public int Count => entries.Length;

        public bool TryWritable(out ICollection<T> writable)
        {
            writable = null!;
            return false;
        }

        public IEqualityComparer<T> Comparer => IdentityComparer.Instance;

        private HashSet<T> Lookup => lookup ??= new HashSet<T>(entries, Comparer);

        public bool Contains(T item) => Lookup.Contains(item);

        public bool TryGetValue(T equalValue, [MaybeNullWhen(false)] out T actualValue) =>
            Lookup.TryGetValue(equalValue, out actualValue);

        public bool IsSubsetOf(IEnumerable<T> other) => Lookup.IsSubsetOf(other);

        public bool IsProperSubsetOf(IEnumerable<T> other) => Lookup.IsProperSubsetOf(other);

        public bool IsSupersetOf(IEnumerable<T> other) => Lookup.IsSupersetOf(other);

        public bool IsProperSupersetOf(IEnumerable<T> other) => Lookup.IsProperSupersetOf(other);

        public bool Overlaps(IEnumerable<T> other) => Lookup.Overlaps(other);

        public bool SetEquals(IEnumerable<T> other) => Lookup.SetEquals(other);

        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)entries).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => entries.GetEnumerator();

        private sealed class IdentityComparer : IEqualityComparer<T>
        {
            internal static readonly IdentityComparer Instance = new();

            public bool Equals(T? x, T? y)
            {
                if (x is INeoValueReference left && y is INeoValueReference right)
                    return left.valueId is not null && left.valueId == right.valueId;
                return EqualityComparer<T>.Default.Equals(x!, y!);
            }

            public int GetHashCode(T value)
            {
                if (value is INeoValueReference reference)
                    return reference.valueId?.GetHashCode() ?? 0;
                return value is null ? 0 : EqualityComparer<T>.Default.GetHashCode(value);
            }
        }
    }

    /// <summary>
    /// A long selection's membership, built for one stored array. A write
    /// replaces the array rather than editing it, so another array is
    /// another selection. A selection under <see cref="MinimumLength"/> is
    /// searched instead.
    /// </summary>
    internal sealed class NeoOptionIndex
    {
        internal const int MinimumLength = 12;

        private readonly HashSet<string> options;
        private string[] ids;

        internal NeoOptionIndex(string[] ids)
        {
            this.ids = ids;
            options = new HashSet<string>(ids, StringComparer.Ordinal);
        }

        /// <summary>The array this index describes.</summary>
        internal string[] Ids => ids;

        internal bool Holds(string optionId) => options.Contains(optionId);

        /// <summary>
        /// Follows a write of <see cref="Ids"/> that added or removed
        /// <paramref name="optionId"/> and stored <paramref name="next"/>.
        /// False, still describing the array it did, when it cannot: a
        /// repeated id survives removing its first copy, so only an index
        /// of distinct ids follows a removal.
        /// </summary>
        internal bool MoveTo(string[] next, string optionId, bool added)
        {
            if (added)
                options.Add(optionId);
            else if (options.Count != ids.Length)
                return false;
            else
                options.Remove(optionId);
            ids = next;
            return true;
        }
    }

    /// <summary>
    /// A multi-select Enum as a set of options (P108 §5.2). Enumeration
    /// follows stored order; stale option ids read through
    /// <c>fromOptionId</c> exactly like dangling Enum values do.
    /// </summary>
    public class NeoReadOnlyEnumSet<TEnum> : INeoReadOnlySet<TEnum>, INeoCollectionView, INeoKeyedSet<TEnum>
        where TEnum : struct, System.Enum
    {
        protected readonly NeoClient? client;
        protected NeoMemberEnum? node;
        private NeoReadOnlyEnumSet<TEnum>? readOnlyView;
        private readonly string[]? detachedOptionIds;
        protected readonly Func<string, TEnum> fromOptionId;
        protected readonly Func<TEnum, string> toOptionId;

        public NeoReadOnlyEnumSet(
            NeoClient client,
            NeoMemberEnum node,
            Func<string, TEnum> fromOptionId,
            Func<TEnum, string> toOptionId)
            : this(fromOptionId, toOptionId)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.node = node ?? throw new ArgumentNullException(nameof(node));
        }

        /// <summary>A snapshot of option ids, e.g. a NeoScript getter's result.</summary>
        internal NeoReadOnlyEnumSet(
            string[] optionIds,
            Func<string, TEnum> fromOptionId,
            Func<TEnum, string> toOptionId)
            : this(fromOptionId, toOptionId)
        {
            detachedOptionIds = optionIds ?? throw new ArgumentNullException(nameof(optionIds));
        }

        private NeoReadOnlyEnumSet(Func<string, TEnum> fromOptionId, Func<TEnum, string> toOptionId)
        {
            this.fromOptionId = fromOptionId ?? throw new ArgumentNullException(nameof(fromOptionId));
            this.toOptionId = toOptionId ?? throw new ArgumentNullException(nameof(toOptionId));
        }

        public NeoReadOnlyEnumSet<TEnum> AsReadOnly() =>
            node is null ? this : readOnlyView ??= new NeoReadOnlyEnumSet<TEnum>(client!, node, fromOptionId, toOptionId);

        private protected void BindWritableNode(NeoMemberEnumWritable writable)
        {
            node = writable;
            if (readOnlyView is not null)
                readOnlyView.node = writable;
        }

        private protected string[] OptionIds => node?.Selected() ?? detachedOptionIds!;

        // Like the rest of a set, it is for the thread that owns the client.
        private NeoOptionIndex? index;

        private protected bool Holds(string[] ids, string optionId)
        {
            if (ids.Length < NeoOptionIndex.MinimumLength)
                return Array.IndexOf(ids, optionId) >= 0;
            if (!ReferenceEquals(ids, index?.Ids))
                index = new NeoOptionIndex(ids);
            return index!.Holds(optionId);
        }

        /// <summary>
        /// Moves the index from <paramref name="previous"/> to the array this
        /// set just wrote, so a run of adds or removes builds it once.
        /// </summary>
        private protected void Reindex(string[] previous, string[] next, string optionId, bool added)
        {
            if (ReferenceEquals(previous, index?.Ids))
                index!.MoveTo(next, optionId, added);
        }

        /// <summary>
        /// Subscribes to any change to this set's selection. The handler
        /// receives this set and the change source. Dispose the returned
        /// subscription to stop listening.
        /// </summary>
        public IDisposable OnChanged(Action<NeoReadOnlyEnumSet<TEnum>, NeoChangeSource> handler)
        {
            if (node is null)
            {
                throw new InvalidOperationException(
                    "A NeoScript result enum set is a snapshot; it has no stored member to watch.");
            }
            return NeoCollectionSubscription.Watch(node, client!, this, handler);
        }

        public int Count => node?.PendingSetCount ?? OptionIds.Length;

        NeoClient? INeoCollectionView.CollectionClient => client;
        NeoMember? INeoCollectionView.CollectionNode => node;

        /// <summary>
        /// P112 §8. The writable view of this set, when its store takes writes and its member isn't readonly.
        /// </summary>
        public bool TryWritable(out ICollection<TEnum> writable)
        {
            if (this is NeoEnumSet<TEnum> match && !match.IsReadOnly)
            {
                writable = match;
                return true;
            }

            writable = null!;
            return false;
        }

        // Every option has a key, so the other side is just its distinct ids.
        private HashSet<string> KeysOf(IEnumerable<TEnum> other)
        {
            if (other is null)
                throw new ArgumentNullException(nameof(other));
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (TEnum item in other)
                keys.Add(toOptionId(item));
            return keys;
        }

        private static bool AllIn(string[] ids, HashSet<string> keys)
        {
            foreach (string id in ids)
            {
                if (!keys.Contains(id))
                    return false;
            }
            return true;
        }

        public bool IsSubsetOf(IEnumerable<TEnum> other)
        {
            // The other side first: enumerating it can change this set.
            HashSet<string> keys = KeysOf(other);
            return AllIn(OptionIds, keys);
        }

        public bool IsProperSubsetOf(IEnumerable<TEnum> other)
        {
            HashSet<string> keys = KeysOf(other);
            return keys.Count > Count && AllIn(OptionIds, keys);
        }

        // Probes the selection's index, rather than copying the selection
        // into a new set on every call as the shared algebra does.
        public bool IsSupersetOf(IEnumerable<TEnum> other)
        {
            if (other is null)
                throw new ArgumentNullException(nameof(other));
            string[] ids = OptionIds;
            foreach (TEnum item in other)
            {
                if (!Holds(ids, toOptionId(item)))
                    return false;
            }
            return true;
        }

        public bool IsProperSupersetOf(IEnumerable<TEnum> other)
        {
            HashSet<string> keys = KeysOf(other);
            if (Count <= keys.Count)
                return false;
            string[] ids = OptionIds;
            foreach (string key in keys)
            {
                if (!Holds(ids, key))
                    return false;
            }
            return true;
        }

        public bool Overlaps(IEnumerable<TEnum> other)
        {
            if (other is null)
                throw new ArgumentNullException(nameof(other));
            if (Count == 0)
                return false;
            string[] ids = OptionIds;
            foreach (TEnum item in other)
            {
                if (Holds(ids, toOptionId(item)))
                    return true;
            }
            return false;
        }

        public bool SetEquals(IEnumerable<TEnum> other)
        {
            HashSet<string> keys = KeysOf(other);
            return keys.Count == Count && AllIn(OptionIds, keys);
        }

        string? INeoKeyedSet<TEnum>.KeyOf(TEnum item) => toOptionId(item);

        bool INeoKeyedSet<TEnum>.HoldsKey(string key) => Holds(OptionIds, key);

        List<string> INeoKeyedSet<TEnum>.EntryKeys() => new(OptionIds);

        public IEqualityComparer<TEnum> Comparer => EqualityComparer<TEnum>.Default;

        public bool TryGetValue(TEnum equalValue, out TEnum actualValue)
        {
            // The held id equals the sought one, so either reads as the same option.
            string optionId = toOptionId(equalValue);
            bool found = Holds(OptionIds, optionId);
            actualValue = found ? fromOptionId(optionId) : default;
            return found;
        }

        public bool Contains(TEnum item) => Holds(OptionIds, toOptionId(item));

        public Enumerator GetEnumerator() => new(OptionIds, fromOptionId);

        IEnumerator<TEnum> IEnumerable<TEnum>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>
        /// Enumerates the selected options. A struct, so a <c>foreach</c>
        /// over the set allocates nothing.
        /// </summary>
        public struct Enumerator : IEnumerator<TEnum>
        {
            private readonly string[] optionIds;
            private readonly Func<string, TEnum> fromOptionId;
            private int index;
            private TEnum current;

            internal Enumerator(string[] optionIds, Func<string, TEnum> fromOptionId)
            {
                this.optionIds = optionIds;
                this.fromOptionId = fromOptionId;
                index = 0;
                current = default;
            }

            public readonly TEnum Current => current;

            readonly object IEnumerator.Current => current;

            public bool MoveNext()
            {
                if (index == optionIds.Length)
                    return false;
                current = fromOptionId(optionIds[index++]);
                return true;
            }

            readonly void IEnumerator.Reset() => throw new NotSupportedException();

            public readonly void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// Writable <see cref="NeoReadOnlyEnumSet{TEnum}"/>. In-place writes
    /// replace the stored option-id array; <see cref="Add"/> returns false
    /// and writes nothing when the option is already selected.
    /// </summary>
    public class NeoEnumSet<TEnum> : NeoReadOnlyEnumSet<TEnum>, ISet<TEnum>, INeoMutableKeyedSet<TEnum>
        where TEnum : struct, System.Enum
    {
        private readonly Func<NeoMemberEnumWritable> getWritableNode;
        private readonly Action? beforeWrite;
        private readonly Func<bool>? isReadOnly;

        public NeoEnumSet(
            NeoClient client,
            NeoMemberEnumWritable node,
            Func<string, TEnum> fromOptionId,
            Func<TEnum, string> toOptionId)
            : this(client, node, () => node, fromOptionId, toOptionId)
        {
        }

        public NeoEnumSet(
            NeoClient client,
            NeoMemberEnum node,
            Func<NeoMemberEnumWritable> getWritableNode,
            Func<string, TEnum> fromOptionId,
            Func<TEnum, string> toOptionId,
            Action? beforeWrite = null,
            Func<bool>? isReadOnly = null)
            : base(client, node, fromOptionId, toOptionId)
        {
            this.getWritableNode = getWritableNode ?? throw new ArgumentNullException(nameof(getWritableNode));
            this.beforeWrite = beforeWrite;
            this.isReadOnly = isReadOnly;
        }

        private void Write(string[] optionIds)
        {
            var writableNode = getWritableNode();
            BindWritableNode(writableNode);
            writableNode.Set(optionIds, owned: true);
        }

        public bool IsReadOnly => isReadOnly?.Invoke() ?? false;

        public bool Add(TEnum item)
        {
            beforeWrite?.Invoke();
            string optionId = toOptionId(item);
            string[] current = OptionIds;
            if (Holds(current, optionId))
                return false;
            var next = new string[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[current.Length] = optionId;
            Write(next);
            Reindex(current, next, optionId, added: true);
            return true;
        }

        void ICollection<TEnum>.Add(TEnum item) => Add(item);

        public bool Remove(TEnum item)
        {
            beforeWrite?.Invoke();
            string[] current = OptionIds;
            string optionId = toOptionId(item);
            // A miss writes nothing; only a hit needs the position the copy skips.
            if (!Holds(current, optionId))
                return false;
            int index = Array.IndexOf(current, optionId);
            var next = new string[current.Length - 1];
            Array.Copy(current, next, index);
            Array.Copy(current, index + 1, next, index, current.Length - index - 1);
            Write(next);
            Reindex(current, next, optionId, added: false);
            return true;
        }

        public void Clear()
        {
            beforeWrite?.Invoke();
            if (OptionIds.Length == 0)
                return;
            Write(Array.Empty<string>());
        }

        public int RemoveWhere(Predicate<TEnum> match) => NeoSetAlgebra.RemoveWhere(this, match);

        public void CopyTo(TEnum[] array, int arrayIndex) => this.CopyTo(array, arrayIndex, Count);

        public void UnionWith(IEnumerable<TEnum> other) => NeoSetAlgebra.UnionWith(this, other);

        public void ExceptWith(IEnumerable<TEnum> other) => NeoSetAlgebra.ExceptWith(this, other);

        public void IntersectWith(IEnumerable<TEnum> other) => NeoSetAlgebra.IntersectWith(this, other);

        public void SymmetricExceptWith(IEnumerable<TEnum> other) => NeoSetAlgebra.SymmetricExceptWith(this, other);

        void INeoMutableKeyedSet<TEnum>.RemoveKeys(IEnumerable<string> keys)
        {
            beforeWrite?.Invoke();
            var next = NeoSetAlgebra.Excluding(OptionIds, keys);
            if (next.Length < OptionIds.Length)
                Write(next);
        }
    }
}
