// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using NeoCompose.Runtime.NeoScript.Hashing;

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>Evaluator-only ordered membership; host and stored values remain arrays.</summary>
    internal sealed class RuntimeSet : IEnumerable<object?>
    {
        internal NSGetterEvaluator.SequenceTag sequenceTag;
        internal NeoGeneratedTypesSupport.DetachedCollectionOrigin? origin;

        private static readonly object NullKey = new();
        private readonly OrderedMap<object, object?> entries;
        internal readonly NeoHashTable<object?, object?>? Table;
        internal readonly NSGetterEvaluator.BoundEquality? Equality;
        private readonly Dictionary<object, Action<object?>> validations = new();
        internal readonly bool Reference;
        internal readonly bool EnumEntries;
        internal readonly bool DecimalEntries;
        internal readonly object?[] Source;

        internal RuntimeSet(object?[] source, bool reference, bool enumEntries, bool decimalEntries, IEqualityComparer<object?> comparer)
        {
            Source = source;
            Reference = reference;
            EnumEntries = enumEntries;
            DecimalEntries = decimalEntries;
            entries = new OrderedMap<object, object?>(comparer);
        }

        internal RuntimeSet(NeoHashTable<object?, object?> table, NSGetterEvaluator.BoundEquality equality, IEnumerable<object?>? order = null)
        {
            Source = Array.Empty<object?>();
            Table = table;
            Equality = equality;
            // The hash table owns equality; this identity map only remembers
            // insertion order without making additional authored calls.
            entries = new OrderedMap<object, object?>(NeoReferenceEqualityComparer.Instance);
            foreach (object? key in order ?? table.Keys())
                entries.Add(key ?? NullKey, key);
        }

        internal int Count => Table?.Count ?? entries.Count;
        internal bool Contains(object? key) => Table?.Contains(key) ?? entries.Contains(key ?? NullKey);
        internal bool TryGetValue(object? key, out object? value)
        {
            if (Table is null)
                return entries.TryGetValue(key ?? NullKey, out value);
            int slot = Table.IndexOf(key);
            value = slot < 0 ? null : Table.KeyAt(slot);
            return slot >= 0;
        }

        internal void Add(object? key, object? value)
        {
            if (Table is not null)
            {
                foreach (var validate in validations.Values)
                    validate(value);
                if (Table.Add(key, value, NeoInsertBehavior.None))
                {
                    entries.Add(key ?? NullKey, key);
                    origin?.Changed();
                }
                return;
            }
            key ??= NullKey;
            if (entries.Contains(key))
                return;
            foreach (var validate in validations.Values)
                validate(value);
            entries.Add(Reference ? key : NSGetterEvaluator.SnapshotSetKey(key), value);
            if (Reference && value is not null)
                NSGetterEvaluator.TrackRuntimeSetReference(value, this);
        }
        internal void RetargetReference(object oldKey, object newKey, object originalEntry)
        {
            if (entries.TryGetValue(oldKey, out object? entry) && ReferenceEquals(entry, originalEntry))
                entries.Retarget(oldKey, newKey);
        }
        internal void Remove(object? key)
        {
            if (Table is not null)
            {
                if (Table.Remove(key, out object? stored))
                {
                    entries.Remove(stored ?? NullKey);
                    origin?.Changed();
                }
            }
            else
                entries.Remove(key ?? NullKey);
        }
        internal void Clear()
        {
            if (Count != 0)
                origin?.Changed();
            Table?.Clear();
            entries.Clear();
        }
        internal void Validate(object type, Action<object?> validate)
        {
            if (validations.ContainsKey(type))
                return;
            foreach (object? entry in this)
                validate(entry);
            validations.Add(type, validate);
        }
        internal long Insertions => entries.Insertions;
        internal LinkedListNode<object?>[] SnapshotNodes() => entries.SnapshotNodes();
        internal object?[] Snapshot() => entries.Snapshot();
        public IEnumerator<object?> GetEnumerator() => entries.Values.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Identity changes update live indexes without retaining discarded sets.</summary>
    internal sealed class RuntimeSetReferences
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<RuntimeSet, object> sets = new();

        internal void Track(RuntimeSet set, object entry) => sets.AddOrUpdate(set, entry);

        internal void Retarget(object oldKey, object newKey)
        {
            foreach (var pair in sets)
                pair.Key.RetargetReference(oldKey, newKey, pair.Value);
        }
    }
}
