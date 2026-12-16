// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>Keyed membership with insertion order and constant-time deletion.</summary>
    internal sealed class OrderedMap<TKey, TValue> where TKey : notnull
    {
        private readonly Dictionary<TKey, (LinkedListNode<TValue> node, long order)> keys;
        private readonly LinkedList<TValue> entries = new();
        private TValue[]? snapshot;
        private LinkedListNode<TValue>[]? nodes;
        private long nextOrder;
        internal OrderedMap(IEqualityComparer<TKey> comparer) => keys = new(comparer);
        internal int Count => keys.Count;
        internal long Insertions => nextOrder;
        internal IEnumerable<TValue> Values => entries;
        internal bool Contains(TKey key) => keys.ContainsKey(key);
        internal bool Add(TKey key, TValue value)
        {
            if (keys.ContainsKey(key))
                return false;
            keys.Add(key, (entries.AddLast(value), nextOrder++));
            nodes = null;
            snapshot = null;
            return true;
        }
        internal void Set(TKey key, TValue value)
        {
            if (keys.TryGetValue(key, out var entry))
            {
                entry.node.Value = value;
                snapshot = null;
            }
            else
                Add(key, value);
        }
        internal bool Remove(TKey key)
        {
            if (!keys.TryGetValue(key, out var node))
                return false;
            keys.Remove(key);
            entries.Remove(node.node);
            nodes = null;
            snapshot = null;
            return true;
        }
        internal bool TryGetValue(TKey key, out TValue value)
        {
            if (keys.TryGetValue(key, out var entry))
            {
                value = entry.node.Value;
                return true;
            }
            value = default!;
            return false;
        }
        internal void Retarget(TKey oldKey, TKey newKey)
        {
            if (keys.Comparer.Equals(oldKey, newKey) || !keys.TryGetValue(oldKey, out var source))
                return;
            if (keys.TryGetValue(newKey, out var target))
            {
                // Two aliases became one identity. Keep the first insertion.
                if (target.order < source.order)
                {
                    Remove(oldKey);
                    return;
                }
                Remove(newKey);
            }
            keys.Remove(oldKey);
            keys.Add(newKey, source);
        }
        internal void Clear()
        {
            keys.Clear();
            entries.Clear();
            nodes = null;
            snapshot = null;
        }
        // A removed node loses its List, so a cursor skips it without
        // invoking the key's equality comparer a second time.
        internal LinkedListNode<TValue>[] SnapshotNodes()
        {
            if (nodes is not null)
                return nodes;
            nodes = new LinkedListNode<TValue>[Count];
            int index = 0;
            for (var node = entries.First; node is not null; node = node.Next)
                nodes[index++] = node;
            return nodes;
        }
        internal TValue[] Snapshot()
        {
            if (snapshot is not null)
                return snapshot;
            snapshot = new TValue[Count];
            entries.CopyTo(snapshot, 0);
            return snapshot;
        }
    }
}
