// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;

namespace NeoCompose.Runtime.NeoScript.Hashing
{
    /// <summary><c>HashSet&lt;T&gt;</c> allows a null element; <c>Dictionary&lt;TKey, TValue&gt;</c> rejects a null key.</summary>
    internal enum NeoHashTableKind
    {
        Set,
        Dictionary,
    }

    /// <summary>What <c>Add</c> does with a key it already holds: <c>Add</c>/<c>TryAdd</c> keep the entry, the indexer overwrites.</summary>
    internal enum NeoInsertBehavior
    {
        None,
        Overwrite,
        Throw,
    }

    /// <summary>
    /// P127 §9.4's in-memory hash table: .NET 10's <c>HashSet&lt;T&gt;</c> and
    /// <c>Dictionary&lt;TKey, TValue&gt;</c> (HashSet.cs, Dictionary.cs,
    /// HashHelpers.cs; dotnet/runtime release/10.0 at
    /// 8f4c012be1d11eef2a7c1991cdb6302479f23b74), transcribed so an authored
    /// comparer sees the same calls in the same order and enumeration follows
    /// the same slots, including free-list reuse after <c>Remove</c>. The
    /// comparer's <c>Equals</c> receives the stored entry first (§9.2), and a
    /// set never hashes null, which hashes to 0. Each entry keeps the hash
    /// computed when it was inserted; lookups store nothing. .NET's switch
    /// from its non-randomized string comparer after 100 collisions isn't
    /// transcribed: it runs no authored code. The compose twin is
    /// <c>hashing/hash-table.ts</c>.
    /// </summary>
    internal sealed class NeoHashTable<TKey, TValue>
    {
        private const int StartOfFreeList = -3;
        private const int ShrinkThreshold = 3;

        private readonly Func<TKey, string> keyText;
        private int[]? buckets;
        private int[] hashCodes = Array.Empty<int>();
        private int[] nexts = Array.Empty<int>();
        private TKey[] keyAt = Array.Empty<TKey>();
        private TValue[] valueAt = Array.Empty<TValue>();
        private int count;
        private int freeList = -1;
        private int freeCount;

        /// <summary>
        /// <c>new HashSet&lt;T&gt;(capacity, comparer)</c> or
        /// <c>new Dictionary&lt;K, V&gt;(capacity, comparer)</c>.
        /// <paramref name="keyText"/> is a key's <c>ToString()</c>, for the
        /// duplicate-key message.
        /// </summary>
        internal NeoHashTable(
            IEqualityComparer<TKey> comparer,
            NeoHashTableKind kind,
            int capacity = 0,
            Func<TKey, string>? keyText = null)
        {
            Comparer = comparer;
            Kind = kind;
            this.keyText = keyText ?? (key => key?.ToString() ?? "");
            if (capacity < 0)
                throw NeoHashingErrors.CapacityRange();
            if (capacity > 0)
                Initialize(capacity);
        }

        internal IEqualityComparer<TKey> Comparer
        {
            get;
        }

        internal NeoHashTableKind Kind
        {
            get;
        }

        internal int Count => count - freeCount;
        // A script cursor follows insertion order, but the hash algorithm
        // must still reuse slots exactly like .NET. Slot order suffices up
        // to the first reuse. Links never hold a second key or value.
        private (int previous, int next)[]? links;
        private int first = -1;
        private int last = -1;
        internal long Insertions
        {
            get; private set;
        }

        internal int FirstSlot => links == null ? NextSlot(-1) : first;

        internal int NextSlot(int slot)
        {
            if (slot >= count)
                return -1;
            if (links != null)
            {
                do
                    slot = links[slot].next;
                while (slot >= 0 && nexts[slot] < -1);
                return slot;
            }
            while (++slot < count)
                if (nexts[slot] >= -1)
                    return slot;
            return -1;
        }

        internal IEnumerable<int> Slots()
        {
            long started = Insertions;
            for (int i = FirstSlot; i >= 0; i = NextSlot(i))
            {
                yield return i;
                if (Insertions != started)
                    throw new InvalidOperationException("Collection modified during enumeration.");
            }
        }

        private void Append(int index)
        {
            if (last < 0)
                first = index;
            else
                links![last].next = index;
            links![index] = (last, -1);
            last = index;
        }

        private void CopyOrder(NeoHashTable<TKey, TValue> source, int[]? compacted = null)
        {
            if (source.links == null)
                return;
            links = new (int, int)[nexts.Length];
            for (int i = source.first; i >= 0; i = source.links[i].next)
                Append(compacted == null ? i : compacted[i]);
        }

        /// <summary>
        /// <c>new HashSet&lt;T&gt;(collection, comparer)</c> for a collection
        /// of known count that isn't a <c>HashSet</c> with an equal comparer
        /// (<c>ToSet</c>, and <c>Distinct</c> materialized by a consumer).
        /// </summary>
        internal static NeoHashTable<TKey, TValue> FromValues(
            IEqualityComparer<TKey> comparer,
            IEnumerable<TKey> values,
            int valueCount)
        {
            var table = new NeoHashTable<TKey, TValue>(comparer, NeoHashTableKind.Set);
            if (valueCount > 0)
                table.Initialize(valueCount);
            foreach (TKey value in values)
                table.Add(value, default!, NeoInsertBehavior.None);
            if (table.count > 0 && table.nexts.Length / table.count > ShrinkThreshold)
                table.TrimExcess();
            return table;
        }

        /// <summary>
        /// <c>new HashSet&lt;T&gt;(source, comparer)</c> when the source is a
        /// <c>HashSet</c> whose comparer equals this one (<c>ConstructFrom</c>):
        /// its slots are copied, or re-added when they would fit a smaller table.
        /// </summary>
        /// <param name="preserveHashes">The evaluator's equal-comparer copy
        /// contract retains hashes even when compacting a sparse table.</param>
        /// <param name="comparer">The destination's equal comparer, when supplied.</param>
        internal static NeoHashTable<TKey, TValue> CopySet(NeoHashTable<TKey, TValue> source, bool preserveHashes = false, IEqualityComparer<TKey>? comparer = null)
        {
            var table = new NeoHashTable<TKey, TValue>(comparer ?? source.Comparer, NeoHashTableKind.Set);
            if (source.Count == 0 || source.buckets is null)
                return table;
            if (NeoHashPrimes.ExpandPrime(source.Count + 1) >= source.buckets.Length)
            {
                table.buckets = (int[])source.buckets.Clone();
                table.hashCodes = (int[])source.hashCodes.Clone();
                table.nexts = (int[])source.nexts.Clone();
                table.keyAt = (TKey[])source.keyAt.Clone();
                table.valueAt = (TValue[])source.valueAt.Clone();
                table.freeList = source.freeList;
                table.freeCount = source.freeCount;
                table.count = source.count;
                table.CopyOrder(source);
                return table;
            }
            table.Initialize(source.Count);
            if (preserveHashes)
            {
                table.CompactFrom(source);
                return table;
            }
            for (int i = 0; i < source.count; i++)
            {
                if (source.nexts[i] >= -1)
                    table.Add(source.keyAt[i], default!, NeoInsertBehavior.None);
            }
            return table;
        }

        /// <summary>
        /// <c>new Dictionary&lt;K, V&gt;(source, comparer)</c>. With the
        /// source's own comparer object the live entries are copied compacted,
        /// keeping their hashes; with another they are added in slot order.
        /// </summary>
        internal static NeoHashTable<TKey, TValue> CopyDictionary(
            NeoHashTable<TKey, TValue> source,
            IEqualityComparer<TKey> comparer,
            Func<TKey, string>? keyText = null,
            bool sameComparer = false)
        {
            var table = new NeoHashTable<TKey, TValue>(comparer, NeoHashTableKind.Dictionary, source.Count, keyText);
            if (source.Count == 0)
                return table;
            if (sameComparer || ReferenceEquals(comparer, source.Comparer))
            {
                table.CompactFrom(source);
                return table;
            }
            for (int i = 0; i < source.count; i++)
            {
                if (source.nexts[i] >= -1)
                    table.Add(source.keyAt[i], source.valueAt[i], NeoInsertBehavior.Throw);
            }
            return table;
        }

        // A memoized dictionary has stable keys but resolves its values
        // in each caller's context. Never retain the caller or its comparer.
        internal bool CanShareKeys => Kind == NeoHashTableKind.Dictionary && count != 0
            && freeCount == 0 && links == null && buckets != null;

        internal sealed class KeyIndex
        {
            private readonly int[] buckets;
            private readonly int[] hashes;
            private readonly int[] next;
            private readonly TKey[] keys;
            private readonly int count;

            internal KeyIndex(NeoHashTable<TKey, TValue> source)
            {
                if (!source.CanShareKeys)
                    throw new InvalidOperationException("Only a dense dictionary can share its key index.");
                buckets = source.buckets!;
                hashes = source.hashCodes;
                next = source.nexts;
                keys = source.keyAt;
                count = source.count;
                source.sharedKeys = true;
            }

            internal int Capacity => keys.Length;

            internal int IndexOf(TKey key, int hash, IEqualityComparer<TKey> comparer) =>
                FindSlot(key, hash, comparer, buckets, hashes, next, keys);

            internal NeoHashTable<TKey, TValue> Bind(IEqualityComparer<TKey> comparer, Func<TKey, string> text, TValue[] values)
            {
                if (values.Length != Capacity)
                    throw new ArgumentException("Value storage must match the key index.", nameof(values));
                return new NeoHashTable<TKey, TValue>(comparer, NeoHashTableKind.Dictionary, keyText: text)
                {
                    buckets = this.buckets,
                    hashCodes = hashes,
                    nexts = next,
                    keyAt = keys,
                    count = this.count,
                    Insertions = this.count,
                    valueAt = values,
                    sharedKeys = true,
                };
            }
        }

        private bool sharedKeys;

        private void OwnKeys()
        {
            buckets = (int[])buckets!.Clone();
            hashCodes = (int[])hashCodes.Clone();
            nexts = (int[])nexts.Clone();
            keyAt = (TKey[])keyAt.Clone();
            sharedKeys = false;
        }

        /// <summary>Projects values without invoking the key comparer again.</summary>
        internal NeoHashTable<TKey, TResult> MapValues<TResult>(Func<TValue, TResult> project, NeoHashTableKind kind)
        {
            var table = new NeoHashTable<TKey, TResult>(Comparer, kind, keyText: keyText)
            {
                buckets = buckets is null ? null : (int[])buckets.Clone(),
                hashCodes = (int[])hashCodes.Clone(),
                nexts = (int[])nexts.Clone(),
                keyAt = (TKey[])keyAt.Clone(),
                valueAt = new TResult[valueAt.Length],
                count = count,
                freeList = freeList,
                freeCount = freeCount,
            };
            if (links != null)
            {
                table.links = ((int, int)[])links.Clone();
                table.first = first;
                table.last = last;
            }
            for (int i = 0; i < count; i++)
                if (nexts[i] >= -1)
                    table.valueAt[i] = project(valueAt[i]);
            return table;
        }

        /// <summary>The slot holding <paramref name="key"/> (<c>FindItemIndex</c>/<c>FindValue</c>), or -1.</summary>
        internal int IndexOf(TKey key)
        {
            CheckKey(key);
            if (buckets is null)
                return -1;
            return FindSlot(key, HashOf(key), Comparer, buckets, hashCodes, nexts, keyAt);
        }

        private static int FindSlot(TKey key, int hashCode, IEqualityComparer<TKey> comparer,
            int[] buckets, int[] hashCodes, int[] nexts, TKey[] keyAt)
        {
            int i = buckets[(uint)hashCode % (uint)buckets.Length] - 1;
            while (i >= 0)
            {
                if (hashCodes[i] == hashCode && comparer.Equals(keyAt[i], key))
                    return i;
                i = nexts[i];
            }
            return -1;
        }

        internal bool Contains(TKey key) => IndexOf(key) >= 0;

        /// <summary>The key stored in a slot <see cref="IndexOf"/> returned.</summary>
        internal TKey KeyAt(int index) => keyAt[index];

        /// <summary>The value stored in a slot <see cref="IndexOf"/> returned.</summary>
        internal TValue ValueAt(int index) => valueAt[index];

        /// <summary><c>AddIfNotPresent</c>/<c>TryInsert</c>: true when the key was added (or, overwriting, its value set).</summary>
        internal bool Add(TKey key, TValue value, NeoInsertBehavior behavior) => Insert(key, value, behavior, out _, out _);

        internal bool AddAt(TKey key, TValue value, NeoInsertBehavior behavior, out int slot) =>
            Insert(key, value, behavior, out _, out slot);

        internal bool GetOrAdd(TKey key, TValue value, out TValue stored) => Insert(key, value, NeoInsertBehavior.None, out stored, out _);

        private bool Insert(TKey key, TValue value, NeoInsertBehavior behavior, out TValue stored, out int slot)
        {
            stored = value;
            slot = -1;
            CheckKey(key);
            if (buckets is null)
                Initialize(0);
            int[] table = buckets!;
            int hashCode = HashOf(key);
            uint bucket = (uint)hashCode % (uint)table.Length;
            int i = table[bucket] - 1;
            while (i >= 0)
            {
                if (hashCodes[i] == hashCode && Comparer.Equals(keyAt[i], key))
                {
                    slot = i;
                    if (behavior == NeoInsertBehavior.Overwrite)
                    {
                        valueAt[i] = value;
                        return true;
                    }
                    if (behavior == NeoInsertBehavior.Throw)
                        throw NeoHashingErrors.DuplicateKey(keyText(key));
                    stored = valueAt[i];
                    return false;
                }
                i = nexts[i];
            }
            if (sharedKeys && count < nexts.Length)
            {
                OwnKeys();
                table = buckets!;
            }
            int index;
            if (freeCount > 0)
            {
                if (links == null)
                {
                    links = new (int, int)[nexts.Length];
                    for (int live = 0; live < count; live++)
                        if (nexts[live] >= -1)
                            Append(live);
                }
                index = freeList;
                freeCount--;
                freeList = StartOfFreeList - nexts[index];
            }
            else
            {
                if (count == nexts.Length)
                {
                    Resize(NeoHashPrimes.ExpandPrime(count));
                    table = buckets!;
                    bucket = (uint)hashCode % (uint)table.Length;
                }
                index = count++;
            }
            slot = index;
            Insertions++;
            if (links != null)
                Append(index);
            hashCodes[index] = hashCode;
            nexts[index] = table[bucket] - 1;
            keyAt[index] = key;
            valueAt[index] = value;
            table[bucket] = index + 1;
            return true;
        }

        /// <summary><c>Remove</c>: frees the key's slot, which the next insert reuses first.</summary>
        internal bool Remove(TKey key) => Remove(key, out _);

        internal bool Remove(TKey key, out TKey removed) => Remove(key, out removed, out _);

        internal bool Remove(TKey key, out TKey removed, out TValue value) =>
            Remove(key, out removed, out value, out _);

        internal bool Remove(TKey key, out TKey removed, out TValue value, out int slot)
        {
            slot = -1;
            value = default!;
            removed = default!;
            CheckKey(key);
            if (buckets is null)
                return false;
            int hashCode = HashOf(key);
            uint bucket = (uint)hashCode % (uint)buckets.Length;
            int previousInBucket = -1;
            int i = buckets[bucket] - 1;
            while (i >= 0)
            {
                if (hashCodes[i] == hashCode && Comparer.Equals(keyAt[i], key))
                {
                    if (sharedKeys)
                        OwnKeys();
                    if (previousInBucket < 0)
                        buckets[bucket] = nexts[i] + 1;
                    else
                        nexts[previousInBucket] = nexts[i];
                    if (links != null)
                    {
                        // Keep this slot's successor for an active cursor.
                        // Reuse increments Insertions and invalidates it.
                        var (before, after) = links[i];
                        if (before < 0)
                            first = after;
                        else
                            links[before].next = after;
                        if (after < 0)
                            last = before;
                        else
                            links[after].previous = before;
                    }
                    nexts[i] = StartOfFreeList - freeList;
                    slot = i;
                    removed = keyAt[i];
                    value = valueAt[i];
                    keyAt[i] = default!;
                    valueAt[i] = default!;
                    freeList = i;
                    freeCount++;
                    return true;
                }
                previousInBucket = i;
                i = nexts[i];
            }
            return false;
        }

        /// <summary><c>Clear</c>: empties the table and keeps its capacity.</summary>
        internal void Clear()
        {
            int cleared = count;
            first = -1;
            last = -1;
            links = null;
            if (cleared == 0)
                return;
            if (sharedKeys)
            {
                Initialize(nexts.Length);
                count = 0;
                return;
            }
            Array.Clear(buckets!, 0, buckets!.Length);
            count = 0;
            freeList = -1;
            freeCount = 0;
            Array.Clear(hashCodes, 0, cleared);
            Array.Clear(nexts, 0, cleared);
            Array.Clear(keyAt, 0, cleared);
            Array.Clear(valueAt, 0, cleared);
        }

        /// <summary>The keys in slot order.</summary>
        internal List<TKey> Keys()
        {
            var keys = new List<TKey>(Count);
            for (int i = 0; i < count; i++)
            {
                if (nexts[i] >= -1)
                    keys.Add(keyAt[i]);
            }
            return keys;
        }

        /// <summary>The values in slot order.</summary>
        internal List<TValue> Values()
        {
            var values = new List<TValue>(Count);
            for (int i = 0; i < count; i++)
            {
                if (nexts[i] >= -1)
                    values.Add(valueAt[i]);
            }
            return values;
        }

        private void CheckKey(TKey key)
        {
            if (Kind == NeoHashTableKind.Dictionary && key is null)
                throw NeoRuntimeError.ArgumentNull("key");
        }

        private int HashOf(TKey key) => key is null ? 0 : Comparer.GetHashCode(key);

        private void Initialize(int capacity)
        {
            sharedKeys = false;
            int size = NeoHashPrimes.GetPrime(capacity);
            buckets = new int[size];
            hashCodes = new int[size];
            nexts = new int[size];
            keyAt = new TKey[size];
            valueAt = new TValue[size];
            freeList = -1;
        }

        private void Resize(int newSize)
        {
            sharedKeys = false;
            Array.Resize(ref hashCodes, newSize);
            Array.Resize(ref nexts, newSize);
            if (links != null)
                Array.Resize(ref links, newSize);
            Array.Resize(ref keyAt, newSize);
            Array.Resize(ref valueAt, newSize);
            var table = new int[newSize];
            for (int i = 0; i < count; i++)
            {
                if (nexts[i] >= -1)
                {
                    uint bucket = (uint)hashCodes[i] % (uint)newSize;
                    nexts[i] = table[bucket] - 1;
                    table[bucket] = i + 1;
                }
            }
            buckets = table;
        }

        /// <summary><c>TrimExcess()</c>: the live entries, compacted into the smallest prime table that holds them.</summary>
        private void TrimExcess()
        {
            int newSize = NeoHashPrimes.GetPrime(Count);
            if (newSize >= nexts.Length)
                return;
            int oldCount = count;
            int[] oldHashCodes = hashCodes;
            int[] oldNexts = nexts;
            TKey[] oldKeys = keyAt;
            TValue[] oldValues = valueAt;
            Initialize(newSize);
            CompactFrom(oldCount, oldHashCodes, oldNexts, oldKeys, oldValues);
        }

        /// <summary><c>CopyEntries</c>: appends the source's live entries in slot order into this freshly initialized table.</summary>
        private void CompactFrom(NeoHashTable<TKey, TValue> source)
        {
            var slots = source.links == null ? null : new int[source.count];
            CompactFrom(source.count, source.hashCodes, source.nexts, source.keyAt, source.valueAt, slots);
            CopyOrder(source, slots);
        }

        private void CompactFrom(int sourceCount, int[] sourceHashCodes, int[] sourceNexts, TKey[] sourceKeys, TValue[] sourceValues, int[]? slots = null)
        {
            int[] table = buckets!;
            int copied = 0;
            for (int i = 0; i < sourceCount; i++)
            {
                if (sourceNexts[i] < -1)
                    continue;
                if (slots != null)
                    slots[i] = copied;
                int hashCode = sourceHashCodes[i];
                uint bucket = (uint)hashCode % (uint)table.Length;
                hashCodes[copied] = hashCode;
                keyAt[copied] = sourceKeys[i];
                valueAt[copied] = sourceValues[i];
                nexts[copied] = table[bucket] - 1;
                table[bucket] = copied + 1;
                copied++;
            }
            count = copied;
            freeCount = 0;
        }
    }

    /// <summary><c>HashHelpers</c> prime sizes.</summary>
    internal static class NeoHashPrimes
    {
        private const int MaxPrimeArrayLength = 0x7FFFFFC3;
        private const int HashPrime = 101;

        private static readonly int[] Primes =
        {
            3, 7, 11, 17, 23, 29, 37, 47, 59, 71, 89, 107, 131, 163, 197, 239, 293, 353, 431, 521, 631, 761, 919,
            1103, 1327, 1597, 1931, 2333, 2801, 3371, 4049, 4861, 5839, 7013, 8419, 10103, 12143, 14591,
            17519, 21023, 25229, 30293, 36353, 43627, 52361, 62851, 75431, 90523, 108631, 130363, 156437,
            187751, 225307, 270371, 324449, 389357, 467237, 560689, 672827, 807403, 968897, 1162687, 1395263,
            1674319, 2009191, 2411033, 2893249, 3471899, 4166287, 4999559, 5999471, 7199369,
        };

        internal static int GetPrime(int min)
        {
            foreach (int prime in Primes)
            {
                if (prime >= min)
                    return prime;
            }
            for (int i = min | 1; i < int.MaxValue; i += 2)
            {
                if (IsPrime(i) && (i - 1) % HashPrime != 0)
                    return i;
            }
            return min;
        }

        internal static int ExpandPrime(int oldSize)
        {
            int newSize = 2 * oldSize;
            if ((uint)newSize > MaxPrimeArrayLength && MaxPrimeArrayLength > oldSize)
                return MaxPrimeArrayLength;
            return GetPrime(newSize);
        }

        private static bool IsPrime(int candidate)
        {
            if ((candidate & 1) == 0)
                return candidate == 2;
            int limit = (int)Math.Sqrt(candidate);
            for (int divisor = 3; divisor <= limit; divisor += 2)
            {
                if (candidate % divisor == 0)
                    return false;
            }
            return true;
        }
    }
}
