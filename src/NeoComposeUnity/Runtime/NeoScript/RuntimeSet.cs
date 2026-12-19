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
        private readonly OrderedMap<object, object?>? order;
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

        internal RuntimeSet(NeoHashTable<object?, object?> table, NSGetterEvaluator.BoundEquality equality)
        {
            Source = Array.Empty<object?>();
            Table = table;
            Equality = equality;
        }

        internal int Count => Table?.Count ?? order!.Count;
        internal bool Contains(object? key) => Table?.Contains(key) ?? order!.Contains(key ?? NullKey);
        internal bool TryGetValue(object? key, out object? value)
        {
            if (Table is null)
                return order!.TryGetValue(key ?? NullKey, out value);
            int slot = Table.IndexOf(key);
            value = slot < 0 ? null : Table.KeyAt(slot);
            return slot >= 0;
        }

        internal void Add(object? key, object? value)
        {
            if (Table is not null)
            {
                ValidateEntry(value);
                if (Table.Add(key, value, NeoInsertBehavior.None))
                {
                    snapshot = null;
                    origin?.Changed();
                }
                return;
            }
            key ??= NullKey;
            if (order!.Contains(key))
                return;
            ValidateEntry(value);
            order!.Add(Reference ? key : NSGetterEvaluator.SnapshotSetKey(key), value);
            if (Reference && value is not null)
                NSGetterEvaluator.TrackRuntimeSetReference(value, this);
        }
        internal void RetargetReference(object oldKey, object newKey, object originalEntry)
        {
            if (order!.TryGetValue(oldKey, out object? entry) && ReferenceEquals(entry, originalEntry))
                order!.Retarget(oldKey, newKey);
        }
        internal void Remove(object? key)
        {
            if (Table is not null)
            {
                if (Table.Remove(key))
                {
                    snapshot = null;
                    origin?.Changed();
                }
            }
            else
                order!.Remove(key ?? NullKey);
        }
        internal void Clear()
        {
            if (Count != 0)
                origin?.Changed();
            snapshot = null;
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
        internal long Insertions => Table?.Insertions ?? order!.Insertions;
        internal LinkedListNode<object?>[] SnapshotNodes() => order!.SnapshotNodes();
        private object?[]? snapshot;

        // Shared until the next edit. Consumers only read this array.
        internal object?[] Snapshot()
        {
            if (Table == null)
                return order!.Snapshot();
            if (snapshot != null)
                return snapshot;
            var values = new object?[Table.Count];
            int index = 0;
            foreach (int i in Table.Slots())
                values[index++] = Table.KeyAt(i);
            return snapshot = values;
        }

        public IEnumerator<object?> GetEnumerator()
        {
            if (Table != null)
            {
                foreach (int i in Table.Slots())
                    yield return Table.KeyAt(i);
            }
            else
                foreach (var item in order!.Values)
                    yield return item;
        }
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
