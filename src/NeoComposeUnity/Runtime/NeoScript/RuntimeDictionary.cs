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
        // Only the string-slot bridge needs this index. Script cursors and
        // typed calls use the table directly, even with a custom comparer.
        private Dictionary<string, int>? slots;
        private string?[]? names;
        private int nextSlot;
        internal bool HasValueKeys => Equality.Default.Type.Head!.Type is not (MemberKind.String or MemberKind.Enum);

        private string Slot(int index)
        {
            var key = Table.KeyAt(index)!;
            if (!HasValueKeys)
                return StoredKeyText(key);
            if (names != null && index < names.Length && names[index] is { } existing)
                return existing;
            string name;
            do
                name = $"k{nextSlot++}";
            while (slots?.ContainsKey(name) == true);
            BindSlot(name, index);
            return name;
        }

        private void BindSlot(string name, int index)
        {
            if (names == null || index >= names.Length)
                Array.Resize(ref names, Math.Max(index + 1, (names?.Length ?? 2) * 2));
            names[index] = name;
            (slots ??= new(StringComparer.Ordinal)).Add(name, index);
        }

        internal void AddStoredEntry(string slot, object key, string valueId)
        {
            Insert(key, valueId, NeoInsertBehavior.Throw, out int index);
            BindSlot(slot, index);
        }

        internal void CopyEntriesTo(RuntimeDictionary target)
        {
            foreach (int i in Table.Slots())
                target.AddKey(Table.KeyAt(i), Table.ValueAt(i));
        }

        internal object RuntimeKey(string slot) => HasValueKeys ? Table.KeyAt(slots![slot])! : slot;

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
        internal RuntimeDictionary(NSGetterEvaluator.BoundEquality equality, NeoHashTable<object?, object?> table)
        {
            Equality = equality;
            Table = table;
        }
        public object? this[string key]
        {
            get => TryGetValue(key, out object? value) ? value : throw new KeyNotFoundException();
            set => SetKey(RuntimeKey(key), value);
        }
        /// <summary>A stored key's text: an enum key's option id, or the key itself.</summary>
        internal static string StoredKeyText(object? key) => key is object?[] options ? (string)options[0]! : (string)key!;
        public int Count => Table.Count;
        public bool IsReadOnly => false;
        public ICollection<string> Keys
        {
            get
            {
                var keys = new List<string>(Count);
                foreach (int i in Table.Slots())
                    keys.Add(Slot(i));
                return keys;
            }
        }
        public ICollection<object?> Values
        {
            get
            {
                var values = new List<object?>(Count);
                foreach (int i in Table.Slots())
                    values.Add(Table.ValueAt(i));
                return values;
            }
        }
        private bool Insert(object? key, object? value, NeoInsertBehavior behavior, out int index)
        {
            if (!Table.AddAt(Probe(key), value, behavior, out index))
                return false;
            if (slots != null && !HasValueKeys)
                slots[StoredKeyText(Table.KeyAt(index))] = index;
            origin?.Changed();
            return true;
        }

        internal void AddKey(object? key, object? value) => Insert(key, value, NeoInsertBehavior.Throw, out _);
        internal void SetKey(object? key, object? value) => Insert(key, value, NeoInsertBehavior.Overwrite, out _);
        internal bool TryAddKey(object? key, object? value) => Insert(key, value, NeoInsertBehavior.None, out _);
        internal bool ContainsRuntimeKey(object? key) => Table.Contains(Probe(key));
        internal bool RemoveKey(object? key) => TryRemoveKey(key, out _);
        internal bool TryRemoveKey(object? key, out object? value)
        {
            if (!Table.Remove(Probe(key), out object? removed, out value, out int index))
                return false;
            origin?.Changed();
            if (names != null && index < names.Length && names[index] is { } slot)
            {
                names[index] = null;
                slots!.Remove(slot);
            }
            else if (slots != null && !HasValueKeys)
                slots.Remove(StoredKeyText(removed));
            return true;
        }

        public void Add(string key, object? value) => AddKey(RuntimeKey(key), value);
        public bool ContainsKey(string key) => HasValueKeys ? slots?.ContainsKey(key) == true : ContainsRuntimeKey(key);
        public bool Remove(string key) => RemoveKey(RuntimeKey(key));
        // An authored storedKey operation uses exact wire text and must
        // never invoke a scripted comparer.
        internal bool TryGetStoredValue(string key, out object? value)
        {
            if (slots == null && !HasValueKeys)
            {
                slots = new(StringComparer.Ordinal);
                foreach (int i in Table.Slots())
                    slots[StoredKeyText(Table.KeyAt(i))] = i;
            }
            if (slots != null && slots.TryGetValue(key, out int slot))
            {
                value = Table.ValueAt(slot);
                return true;
            }
            value = null;
            return false;
        }

        public bool TryGetValue(string key, out object? value) => HasValueKeys
            ? TryGetStoredValue(key, out value) : TryGetKeyValue(key, out value);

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
            names = null;
            slots?.Clear();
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
            foreach (int i in Table.Slots())
                yield return new KeyValuePair<string, object?>(Slot(i), Table.ValueAt(i));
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
