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
        private OrderedMap<object, object?>? order;
        private OrderedMap<object, object?> Entries
        {
            get
            {
                if (order == null)
                {
                    order = new(NeoReferenceEqualityComparer.Instance);
                    foreach (var pair in Table!.LiveEntries())
                        order.Add(pair.Key ?? NullKey, pair.Key);
                }
                return order;
            }
        }
        internal readonly NeoHashTable<object?, object?>? Table;
        internal readonly NSGetterEvaluator.BoundEquality? Equality;
        private Dictionary<object, Action<object?>>? validations;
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
            order = new OrderedMap<object, object?>(comparer);
        }

        internal RuntimeSet(NeoHashTable<object?, object?> table, NSGetterEvaluator.BoundEquality equality, IEnumerable<object?>? order = null)
        {
            Source = Array.Empty<object?>();
            Table = table;
            Equality = equality;
            if (order is null or RuntimeSet { order: null })
                return;
            this.order = new(NeoReferenceEqualityComparer.Instance);
            foreach (object? key in order)
                this.order.Add(key ?? NullKey, key);
        }

        internal int Count => Table?.Count ?? Entries.Count;
        internal bool Contains(object? key) => Table?.Contains(key) ?? Entries.Contains(key ?? NullKey);
        internal bool TryGetValue(object? key, out object? value)
        {
            if (Table is null)
                return Entries.TryGetValue(key ?? NullKey, out value);
            int slot = Table.IndexOf(key);
            value = slot < 0 ? null : Table.KeyAt(slot);
            return slot >= 0;
        }

        internal void Add(object? key, object? value)
        {
            if (Table is not null)
            {
                ValidateEntry(value);
                if (order == null && Table.HasFreeSlots)
                    _ = Entries;
                if (Table.Add(key, value, NeoInsertBehavior.None))
                {
                    order?.Add(key ?? NullKey, key);
                    origin?.Changed();
                }
                return;
            }
            key ??= NullKey;
            if (Entries.Contains(key))
                return;
            ValidateEntry(value);
            Entries.Add(Reference ? key : NSGetterEvaluator.SnapshotSetKey(key), value);
            if (Reference && value is not null)
                NSGetterEvaluator.TrackRuntimeSetReference(value, this);
        }
        internal void RetargetReference(object oldKey, object newKey, object originalEntry)
        {
            if (Entries.TryGetValue(oldKey, out object? entry) && ReferenceEquals(entry, originalEntry))
                Entries.Retarget(oldKey, newKey);
        }
        internal void Remove(object? key)
        {
            if (Table is not null)
            {
                if (Table.Remove(key, out object? stored))
                {
                    order?.Remove(stored ?? NullKey);
                    origin?.Changed();
                }
            }
            else
                Entries.Remove(key ?? NullKey);
        }
        internal void Clear()
        {
            if (Count != 0)
                origin?.Changed();
            Table?.Clear();
            order?.Clear();
        }
        private void ValidateEntry(object? value)
        {
            if (validations != null)
                foreach (var validate in validations.Values)
                    validate(value);
        }
        internal void Validate(object type, Action<object?> validate)
        {
            if (validations?.ContainsKey(type) == true)
                return;
            if (Count != 0)
                foreach (object? entry in this)
                    validate(entry);
            (validations ??= new()).Add(type, validate);
        }
        internal long Insertions => Entries.Insertions;
        internal LinkedListNode<object?>[] SnapshotNodes() => Entries.SnapshotNodes();
        internal object?[] Snapshot() => Entries.Snapshot();
        public IEnumerator<object?> GetEnumerator() => Entries.Values.GetEnumerator();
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
