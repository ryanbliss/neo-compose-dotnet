// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using NeoCompose.Runtime.NeoScript.Hashing;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>A dictionary whose scripted comparer observes the F4 hash table's calls.</summary>
    internal sealed class RuntimeDictionary : IDictionary<string, object?>, IDictionary
    {
        internal NSGetterEvaluator.SequenceTag sequenceTag;
        internal NeoGeneratedTypesSupport.DetachedCollectionOrigin? origin;

        internal readonly NSGetterEvaluator.BoundEquality Equality;
        internal readonly NeoHashTable<object?, object?> Table;
        // A cursor needs stable identities across removals. Plain lookups
        // and writes use only the comparer table until a slot can be reused.
        private OrderedMap<object, KeyValuePair<object, object?>>? order;
        private OrderedMap<object, KeyValuePair<object, object?>> Entries
        {
            get
            {
                if (order == null)
                {
                    order = new(NeoReferenceEqualityComparer.Instance);
                    foreach (var pair in Table.LiveEntries())
                        order.Add(pair.Key!, new KeyValuePair<object, object?>(pair.Key!, pair.Value));
                }
                return order;
            }
        }
        // Built only if enumeration encounters a removed identity. The TS
        // dictionary projects overwrites and removals onto exact key texts.
        private Dictionary<string, object?>? cursorValuesByText;
        // Only consumers of the legacy string-slot interface need opaque ids.
        private Dictionary<object, string>? slots;
        private Dictionary<string, object>? runtimeKeys;
        private int nextSlot;
        internal bool HasValueKeys => Equality.Default.Type.Head!.Type is not (MemberKind.String or MemberKind.Enum);

        private string Slot(object key)
        {
            if (!HasValueKeys)
                return StoredKeyText(key);
            if (slots is not null && slots.TryGetValue(key, out var slot))
                return slot;
            slot = $"k{nextSlot++}";
            BindSlot(key, slot);
            return slot;
        }

        private void BindSlot(object key, string slot)
        {
            (slots ??= new Dictionary<object, string>(NeoReferenceEqualityComparer.Instance)).Add(key, slot);
            (runtimeKeys ??= new Dictionary<string, object>(StringComparer.Ordinal)).Add(slot, key);
        }

        // Stored lookups use the key row id. Local lookups use the same key
        // object through the comparer, even while this alias names a saved row.
        internal void AddStoredEntry(string slot, object key, string valueId)
        {
            AddKey(key, valueId);
            BindSlot(key, slot);
        }

        internal void CopyEntriesTo(RuntimeDictionary target)
        {
            foreach (var entry in Entries.Values)
                target.AddKey(entry.Key, entry.Value);
        }

        internal object RuntimeKey(string slot) => HasValueKeys ? runtimeKeys![slot] : slot;

        internal object ProjectKey(object key) => HasValueKeys ? key : StoredKeyText(key);

        // Every key goes through here, so all entry points agree on one form.
        // An enum key dictionary bound with string equality stores option ids,
        // so an enum value is unwrapped to its option id here.
        private object? Probe(object? key)
        {
            if (HasValueKeys)
                return key;
            if (key is string text)
                return Equality.DictionaryKey(text);
            if (key is object?[] { Length: 1 } option && option[0] is string id && Equality.Default.Type.Head!.Type == MemberKind.String)
                return id;
            return key;
        }

        internal RuntimeDictionary(NSGetterEvaluator.BoundEquality equality, int capacity = 0)
        {
            Equality = equality;
            Table = new NeoHashTable<object?, object?>(equality, NeoHashTableKind.Dictionary, capacity, equality.KeyText);
        }
        internal RuntimeDictionary(NSGetterEvaluator.BoundEquality equality, NeoHashTable<object?, object?> table, RuntimeDictionary? source = null)
        {
            Equality = equality;
            Table = table;
            if (source?.order != null)
            {
                order = new(NeoReferenceEqualityComparer.Instance);
                foreach (var entry in source.order.Values)
                    order.Add(entry.Key, entry);
            }
        }
        public object? this[string key]
        {
            get => TryGetValue(key, out object? value) ? value : throw new KeyNotFoundException();
            set => SetKey(RuntimeKey(key), value);
        }
        /// <summary>A stored key's text: an enum key's option id, or the key itself.</summary>
        internal static string StoredKeyText(object? key) => key is object?[] options ? (string)options[0]! : (string)key!;
        internal long Insertions => Entries.Insertions;
        public int Count => Table.Count;
        public bool IsReadOnly => false;
        public ICollection<string> Keys
        {
            get
            {
                var keys = new List<string>(Count);
                foreach (var entry in Entries.Values)
                    keys.Add(Slot(entry.Key));
                return keys;
            }
        }
        public ICollection<object?> Values
        {
            get
            {
                var values = new List<object?>(Count);
                foreach (var entry in Entries.Values)
                    values.Add(entry.Value);
                return values;
            }
        }
        private bool Insert(object? key, object? value, NeoInsertBehavior behavior)
        {
            if (order == null && Table.HasFreeSlots)
                _ = Entries;
            if (!Table.Add(Probe(key), value, behavior, out object? storedKey))
                return false;
            order?.Set(storedKey!, new KeyValuePair<object, object?>(storedKey!, value));
            origin?.Changed();
            if (cursorValuesByText is not null)
                cursorValuesByText[StoredKeyText(storedKey)] = value;
            return true;
        }

        internal void AddKey(object? key, object? value) => Insert(key, value, NeoInsertBehavior.Throw);
        internal void SetKey(object? key, object? value) => Insert(key, value, NeoInsertBehavior.Overwrite);
        internal bool TryAddKey(object? key, object? value) => Insert(key, value, NeoInsertBehavior.None);
        internal bool ContainsRuntimeKey(object? key) => Table.Contains(Probe(key));
        internal bool RemoveKey(object? key) => TryRemoveKey(key, out _);
        internal bool TryRemoveKey(object? key, out object? value)
        {
            value = null;
            if (!Table.Remove(Probe(key), out object? removed, out value))
                return false;
            order?.Remove(removed!);
            origin?.Changed();
            if (slots is not null && slots.TryGetValue(removed!, out var slot))
            {
                slots.Remove(removed!);
                runtimeKeys!.Remove(slot);
            }
            cursorValuesByText?.Remove(StoredKeyText(removed));
            return true;
        }

        public void Add(string key, object? value) => AddKey(RuntimeKey(key), value);
        public bool ContainsKey(string key) => HasValueKeys ? runtimeKeys?.ContainsKey(key) == true : ContainsRuntimeKey(key);
        public bool Remove(string key) => RemoveKey(RuntimeKey(key));
        /// <summary>
        /// The stored keys in insertion order. <see cref="TryGetStoredValue"/>
        /// reads each back without calling the scripted comparer.
        /// </summary>
        internal object[] StoredKeys()
        {
            KeyValuePair<object, object?>[] snapshot = Entries.Snapshot();
            var keys = new object[snapshot.Length];
            for (int i = 0; i < keys.Length; i++)
                keys[i] = snapshot[i].Key;
            return keys;
        }

        /// <summary>
        /// A stored key's current value, found by identity. A key removed since
        /// may have been re-added by a callback as another key object with
        /// the same text.
        /// </summary>
        internal bool TryGetStoredValue(object storedKey, out object? value)
        {
            if (Entries.TryGetValue(storedKey, out KeyValuePair<object, object?> entry))
            {
                value = entry.Value;
                return true;
            }
            if (HasValueKeys)
            {
                value = null;
                return false;
            }
            // Cursors can overlap. Once a snapshot needs text lookup, keep the
            // index until Clear so subsequent snapshots can reuse it.
            if (cursorValuesByText is null)
            {
                cursorValuesByText = new Dictionary<string, object?>(Entries.Count, StringComparer.Ordinal);
                foreach (var pair in Entries.Values)
                    cursorValuesByText[StoredKeyText(pair.Key)] = pair.Value;
            }
            return cursorValuesByText.TryGetValue(StoredKeyText(storedKey), out value);
        }

        public bool TryGetValue(string key, out object? value)
        {
            if (!HasValueKeys)
                return TryGetKeyValue(key, out value);
            if (runtimeKeys is not null && runtimeKeys.TryGetValue(key, out var stored))
                return TryGetStoredValue(stored, out value);
            value = null;
            return false;
        }

        internal bool TryGetKeyValue(object? key, out object? value)
        {
            int slot = Table.IndexOf(Probe(key));
            value = slot < 0 ? null : Table.ValueAt(slot);
            return slot >= 0;
        }
        public void Clear()
        {
            if (Count != 0)
                origin?.Changed();
            Table.Clear();
            order?.Clear();
            cursorValuesByText = null;
            slots?.Clear();
            runtimeKeys?.Clear();
        }
        public void Add(KeyValuePair<string, object?> item) => Add(item.Key, item.Value);
        public bool Contains(KeyValuePair<string, object?> item) => TryGetValue(item.Key, out object? value) && ReferenceEquals(value, item.Value);
        public bool Remove(KeyValuePair<string, object?> item) => Contains(item) && Remove(item.Key);
        public void CopyTo(KeyValuePair<string, object?>[] array, int index)
        {
            foreach (var pair in this)
                array[index++] = pair;
        }
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            foreach (var entry in Entries.Values)
                yield return new KeyValuePair<string, object?>(Slot(entry.Key), entry.Value);
        }
        object? IDictionary.this[object key]
        {
            get => key is string text && TryGetValue(text, out object? value) ? value : null;
            set => this[(string)key] = value;
        }
        bool IDictionary.IsFixedSize => false;
        ICollection IDictionary.Keys => (ICollection)Keys;
        ICollection IDictionary.Values => (ICollection)Values;
        bool ICollection.IsSynchronized => false;
        object ICollection.SyncRoot => this;
        void IDictionary.Add(object key, object? value) => Add((string)key, value);
        bool IDictionary.Contains(object key) => key is string text && ContainsKey(text);
        void IDictionary.Remove(object key)
        {
            if (key is string text)
                Remove(text);
        }
        void ICollection.CopyTo(Array array, int index)
        {
            foreach (var pair in this)
                array.SetValue(array is DictionaryEntry[]? new DictionaryEntry(pair.Key, pair.Value) : (object)pair, index++);
        }
        IDictionaryEnumerator IDictionary.GetEnumerator() => new EntryEnumerator(GetEnumerator());
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class EntryEnumerator : IDictionaryEnumerator, IDisposable
        {
            private readonly IEnumerator<KeyValuePair<string, object?>> entries;
            internal EntryEnumerator(IEnumerator<KeyValuePair<string, object?>> entries) => this.entries = entries;
            public DictionaryEntry Entry => new(entries.Current.Key, entries.Current.Value);
            public object Key => entries.Current.Key;
            public object? Value => entries.Current.Value;
            public object Current => Entry;
            public bool MoveNext() => entries.MoveNext();
            public void Reset() => entries.Reset();
            public void Dispose() => entries.Dispose();
        }
    }
}
