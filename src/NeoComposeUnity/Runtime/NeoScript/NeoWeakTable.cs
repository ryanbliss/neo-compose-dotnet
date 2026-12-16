// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Runtime.CompilerServices;

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>
    /// A <see cref="ConditionalWeakTable{TKey, TValue}"/> that remembers its
    /// latest answers. A weak-table lookup takes a lock and costs about 40 ns,
    /// and the evaluator asks about the same few collections on every
    /// expression. A remembered key answers from one slot, direct-mapped by
    /// identity hash, which never changes for an object on either of Unity's
    /// runtimes. A slot holds its key and value strongly until another key
    /// takes it or <see cref="Forget"/> runs. A slot is two references
    /// written with no lock: the evaluator runs on one thread, as its
    /// pooled state already requires, and so must every caller.
    /// </summary>
    internal sealed class NeoWeakTable<TKey, TValue>
        where TKey : class
        where TValue : class
    {
        private struct Entry
        {
            internal TKey? key;
            internal TValue? value;
        }

        private const int Capacity = 256;
        private const int IndexShift = 24;
        private readonly ConditionalWeakTable<TKey, TValue> table = new();
        private readonly Entry[] recent = new Entry[Capacity];

        /// <summary>
        /// The value held for <paramref name="key"/>, or null. It comes back
        /// as the return value: an <c>out</c> store pays a GC write barrier.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal TValue? Find(TKey key)
        {
            ref Entry entry = ref recent[IndexOf(key)];
            return ReferenceEquals(entry.key, key) ? entry.value : Lookup(key, ref entry);
        }

        private TValue? Lookup(TKey key, ref Entry entry)
        {
            table.TryGetValue(key, out TValue? value);
            entry.key = key;
            entry.value = value;
            return value;
        }

        internal TValue GetValue(TKey key, ConditionalWeakTable<TKey, TValue>.CreateValueCallback create)
        {
            if (Find(key) is { } found)
                return found;
            TValue value = table.GetValue(key, create);
            recent[IndexOf(key)].value = value;
            return value;
        }

        internal void Add(TKey key, TValue value)
        {
            table.Add(key, value);
            Remember(key, value);
        }

        internal void AddOrUpdate(TKey key, TValue value)
        {
            table.AddOrUpdate(key, value);
            Remember(key, value);
        }

        internal void Remove(TKey key)
        {
            table.Remove(key);
            Remember(key, null);
        }

        /// <summary>Drops every remembered answer, so no slot keeps a key alive.</summary>
        internal void Forget() => Array.Clear(recent, 0, Capacity);

        /// <summary>Drops the remembered answer for <paramref name="key"/>, so its slot no longer keeps it alive.</summary>
        internal void Forget(TKey key)
        {
            ref Entry entry = ref recent[IndexOf(key)];
            if (ReferenceEquals(entry.key, key))
                entry = default;
        }

        // Only the key's own slot can hold an answer for it.
        private void Remember(TKey key, TValue? value)
        {
            ref Entry entry = ref recent[IndexOf(key)];
            if (ReferenceEquals(entry.key, key))
                entry.value = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int IndexOf(TKey key) =>
            (int)((uint)RuntimeHelpers.GetHashCode(key) * 2654435769u >> IndexShift);
    }
}
