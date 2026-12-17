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
    internal static class NeoCollections
    {
        // An index only needs a set once two rows share the same key.
        internal static HashSet<T> Pair<T>(T first, T second, IEqualityComparer<T>? comparer = null)
        {
            var items = new HashSet<T>(2, comparer);
            items.Add(first);
            items.Add(second);
            return items;
        }

        // Callbacks and replay can mutate the source while we walk it.
        internal static T[] Snapshot<T>(IReadOnlyCollection<T> items)
        {
            if (items.Count == 0)
                return Array.Empty<T>();
            var copy = new T[items.Count];
            if (items is ICollection<T> collection)
                collection.CopyTo(copy, 0);
            else
            {
                int i = 0;
                foreach (var item in items)
                    copy[i++] = item;
            }
            return copy;
        }

        internal static string[] SortedKeys(IReadOnlyCollection<string> keys)
        {
            var sorted = Snapshot(keys);
            Array.Sort(sorted, StringComparer.Ordinal);
            return sorted;
        }

        internal static IEnumerable<string> OrderedKeys(IEnumerable<string>? order, IEnumerable<string> keys)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (order is not null)
                foreach (string key in order)
                    if (seen.Add(key))
                        yield return key;
            foreach (string key in keys)
                if (seen.Add(key))
                    yield return key;
        }

        // Unity 6's span comparison dereferences null elements on Mono.
        internal static bool SameItems<T>(T[] left, T[] right)
        {
            if (left.Length != right.Length)
                return false;
            var comparer = EqualityComparer<T>.Default;
            for (int i = 0; i < left.Length; i++)
                if (!comparer.Equals(left[i], right[i]))
                    return false;
            return true;
        }

        internal static bool Includes<T>(IReadOnlyList<T> items, T value)
        {
            var comparer = EqualityComparer<T>.Default;
            for (int i = 0; i < items.Count; i++)
                if (comparer.Equals(items[i], value))
                    return true;
            return false;
        }

        internal static T Only<T>(IReadOnlyCollection<T> items)
        {
            if (items.Count == 1)
                foreach (var item in items)
                    return item;
            throw new InvalidOperationException("Expected exactly one item.");
        }

        internal static bool ContainsId(IEnumerable<string> items, string id)
        {
            foreach (var item in items)
                if (item == id)
                    return true;
            return false;
        }

        internal static bool HasItems<T>(IEnumerable<T> items)
        {
            using var cursor = items.GetEnumerator();
            return cursor.MoveNext();
        }
    }

    internal static class NeoCollectionValueEquality<T>
    {
        private static readonly bool CanHaveClassIdentity = !typeof(T).IsValueType;

        internal static bool Equal(T left, T right)
        {
            if (CanHaveClassIdentity && left is NeoGeneratedClassValue a && right is NeoGeneratedClassValue b)
            {
                if (!ReferenceEquals(a.Client, b.Client))
                    return false;
                if (ReferenceEquals(a, b) || (a.valueId is { } id && id == b.valueId))
                    return true;
            }
            return EqualityComparer<T>.Default.Equals(left, right);
        }
    }

    public enum NeoListChangeKind
    {
        Unknown = 0,
        Add = 1,
        Set = 2,
        Remove = 3,
        Clear = 4,
        Replace = 5,
    }

    /// <summary>
    /// P112 §8. A collection view, which a reference to the collection names by its row.
    /// </summary>
    internal interface INeoCollectionView
    {
        /// <summary>The collection's node, or null for a pending Set that has none.</summary>
        NeoClient? CollectionClient
        {
            get;
        }
        NeoMember? CollectionNode
        {
            get;
        }
    }

    public sealed class NeoListChangedArgs
    {
        public static readonly NeoListChangedArgs Unknown =
            new(NeoListChangeKind.Unknown);

        public NeoListChangedArgs(
            NeoListChangeKind kind,
            IReadOnlyList<string>? removedValueIds = null,
            IReadOnlyList<string>? addedValueIds = null,
            IReadOnlyList<string>? replacedValueIds = null)
        {
            Kind = kind;
            RemovedValueIds = removedValueIds ?? Array.Empty<string>();
            AddedValueIds = addedValueIds ?? Array.Empty<string>();
            ReplacedValueIds = replacedValueIds ?? Array.Empty<string>();
        }

        public NeoListChangeKind Kind
        {
            get;
        }
        public IReadOnlyList<string> RemovedValueIds
        {
            get;
        }
        public IReadOnlyList<string> AddedValueIds
        {
            get;
        }
        public IReadOnlyList<string> ReplacedValueIds
        {
            get;
        }

        /// <summary>
        /// Whether a change inside the replaced entry raised this, rather than
        /// a write to the list itself.
        /// </summary>
        internal bool IsDescendantEdit
        {
            get; set;
        }

        internal static NeoListChangedArgs DescendantEdit(string entryValueId) =>
            new(NeoListChangeKind.Set, replacedValueIds: Array.AsReadOnly(new[] { entryValueId }))
            {
                IsDescendantEdit = true,
            };
    }

    internal static class NeoCollectionSubscription
    {
        /// <summary>
        /// Shared wiring for collection change subscriptions: relays the
        /// wrapper node's change event to the handler with the collection and
        /// the client's current change source, until the returned
        /// subscription is disposed.
        /// </summary>
        public static IDisposable Watch<TCollection>(
            NeoMember node,
            NeoClient client,
            TCollection collection,
            Action<TCollection, NeoChangeSource> handler)
        {
            if (handler is null)
                throw new ArgumentNullException(nameof(handler));
            void Handle(NeoMember changed) => handler(collection, client.CurrentChangeSource);
            node.OnChanged += Handle;
            return new NeoDisposableSubscription(() => node.OnChanged -= Handle);
        }

        public static IDisposable WatchList<T>(
            NeoMemberList node,
            NeoClient client,
            NeoReadOnlyList<T> collection,
            Action<NeoReadOnlyList<T>, NeoListChangedArgs, NeoChangeSource> handler)
        {
            if (handler is null)
                throw new ArgumentNullException(nameof(handler));
            void Handle(NeoMember changed) =>
                handler(
                    collection,
                    node.ActiveListChange ?? NeoListChangedArgs.Unknown,
                    client.CurrentChangeSource);
            node.OnChanged += Handle;
            return new NeoDisposableSubscription(() => node.OnChanged -= Handle);
        }
    }

    public class NeoReadOnlyList<T> : IReadOnlyList<T>, INeoCollectionView
    {
        protected readonly NeoClient client;
        private NeoMemberList? nodeStore;
        private protected NeoReadOnlyList<T>? readOnlyView;
        protected readonly Func<NeoClient, NeoMember, T> createItem;
        /// <summary>The pending view whose List slot this list reads until it attaches.</summary>
        private readonly NeoGeneratedClassValue? detachedOwner;
        private readonly string? detachedKey;
        private readonly Func<object?, T>? readDetachedEntry;

        public NeoReadOnlyList(
            NeoClient client,
            NeoMemberList node,
            Func<NeoClient, NeoMember, T> createItem)
        {
            this.client = client;
            nodeStore = node;
            this.createItem = createItem;
        }

        /// <summary>
        /// A List member of a view over a pending NeoScript temporary: entries
        /// read from its slot, and anything else attaches the owner and reads
        /// its row.
        /// </summary>
        internal NeoReadOnlyList(
            NeoClient client,
            NeoGeneratedClassValue owner,
            string key,
            Func<object?, T> readEntry,
            Func<NeoClient, NeoMember, T> createItem)
        {
            this.client = client;
            this.createItem = createItem;
            detachedOwner = owner;
            detachedKey = key;
            readDetachedEntry = readEntry;
        }

        protected NeoMemberList node
        {
            get => nodeStore ??= detachedOwner!.WritableBackingNode.Get<NeoMemberListWritable>(detachedKey!);
            set
            {
                nodeStore = value;
                // The first write can bind an initially absent member to a new node.
                if (readOnlyView is not null)
                    readOnlyView.nodeStore = value;
            }
        }

        private object?[]? DetachedEntries() =>
            nodeStore is null && detachedOwner!.TryReadDetached(detachedKey!, out object? entries)
                ? entries as object?[]
                : null;

        /// <summary>
        /// Subscribes to any change inside this list (adds, removes, item
        /// edits). Mirrors the generated field subscription shape: the handler
        /// receives the current value (this list) and the change source.
        /// Dispose the returned subscription to stop listening.
        /// </summary>
        public IDisposable OnChanged(Action<NeoReadOnlyList<T>, NeoChangeSource> handler)
        {
            return NeoCollectionSubscription.Watch(node, client, this, handler);
        }

        public IDisposable OnChanged(
            Action<NeoReadOnlyList<T>, NeoListChangedArgs, NeoChangeSource> handler)
        {
            return NeoCollectionSubscription.WatchList(node, client, this, handler);
        }

        public T this[int index] => DetachedEntries() is { } entries
            ? readDetachedEntry!(entries[index])
            : createItem(client, node[index]);

        /// <summary>
        /// Resolves a List member by its stable value id. The underlying
        /// identity map is allocated lazily on first use.
        /// </summary>
        public T this[string valueId]
        {
            get
            {
                if (valueId is null)
                    throw new ArgumentNullException(nameof(valueId));
                if (!node.TryGetChildById(valueId, out NeoMember? child))
                {
                    throw new KeyNotFoundException(
                        $"Value '{valueId}' is not a member of List member '{node.member.id}'.");
                }
                return createItem(client, child);
            }
        }

        public bool TryGetById(
            string valueId,
            [MaybeNullWhen(false)] out T item)
        {
            if (valueId is null)
                throw new ArgumentNullException(nameof(valueId));
            if (node.TryGetChildById(valueId, out NeoMember? child))
            {
                item = createItem(client, child);
                return true;
            }
            item = default!;
            return false;
        }

        public bool ContainsId(string valueId)
        {
            if (valueId is null)
                throw new ArgumentNullException(nameof(valueId));
            return node.ContainsValueId(valueId);
        }

        /// <summary>Whether this list contains the value. Class views compare by client and row identity.</summary>
        public bool Contains(T item) => IndexOf(item) >= 0;

        /// <summary>The first matching value's index, or -1. Class views compare by client and row identity.</summary>
        public int IndexOf(T item)
        {
            for (int i = 0; i < Count; i++)
            {
                if (NeoCollectionValueEquality<T>.Equal(this[i], item))
                    return i;
            }
            return -1;
        }

        public int Count => DetachedEntries() is { } entries ? entries.Length : node.PendingSetCount ?? node.Count;

        NeoClient INeoCollectionView.CollectionClient => client;
        NeoMember? INeoCollectionView.CollectionNode => node;

        /// <summary>
        /// P112 §8. The writable view of this list, when its store takes writes and its member isn't readonly.
        /// </summary>
        public bool TryWritable(out NeoList<T> writable)
        {
            if (this is NeoList<T> match && !match.IsReadOnly)
            {
                writable = match;
                return true;
            }

            writable = null!;
            return false;
        }

        public Enumerator GetEnumerator()
        {
            object?[]? entries = DetachedEntries();
            return entries is null ? new(this, node.ChildEnumerator()) : new(this, entries);
        }

        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>
        /// Enumerates the list's items. A struct, so a <c>foreach</c> over the
        /// list allocates nothing.
        /// </summary>
        public struct Enumerator : IEnumerator<T>
        {
            private readonly NeoReadOnlyList<T> list;
            private readonly object?[]? entries;
            private List<NeoMember>.Enumerator children;
            private int index;
            private T current;

            internal Enumerator(NeoReadOnlyList<T> list, object?[] entries)
            {
                this.list = list;
                this.entries = entries;
                children = default;
                index = 0;
                current = default!;
            }

            internal Enumerator(NeoReadOnlyList<T> list, List<NeoMember>.Enumerator children)
            {
                this.list = list;
                entries = null;
                this.children = children;
                index = 0;
                current = default!;
            }

            public readonly T Current => current;

            readonly object? IEnumerator.Current => current;

            public bool MoveNext()
            {
                if (entries is not null)
                {
                    if (index == entries.Length)
                        return false;
                    current = list.readDetachedEntry!(entries[index++]);
                    return true;
                }
                if (!children.MoveNext())
                    return false;
                current = list.createItem(list.client, children.Current);
                return true;
            }

            readonly void IEnumerator.Reset() => throw new NotSupportedException();

            public readonly void Dispose()
            {
            }
        }
    }

    public class NeoList<T> : NeoReadOnlyList<T>, IList<T>
    {
        private readonly Func<NeoMemberListWritable> getWritableNode;
        private readonly Func<T, NeoValueWritePayload?> serializeItem;
        private readonly Action? beforeWrite;
        private readonly Func<bool>? isReadOnly;

        public NeoList(
            NeoClient client,
            NeoMemberListWritable node,
            Func<NeoClient, NeoMember, T> createItem,
            Func<T, NeoValueWritePayload?> serializeItem)
            : this(client, node, () => node, createItem, serializeItem)
        {
        }

        public NeoList(
            NeoClient client,
            NeoMemberList node,
            Func<NeoMemberListWritable> getWritableNode,
            Func<NeoClient, NeoMember, T> createItem,
            Func<T, NeoValueWritePayload?> serializeItem,
            Action? beforeWrite = null,
            Func<bool>? isReadOnly = null)
            : base(client, node, createItem)
        {
            this.getWritableNode = getWritableNode ?? throw new ArgumentNullException(nameof(getWritableNode));
            this.serializeItem = serializeItem;
            this.beforeWrite = beforeWrite;
            this.isReadOnly = isReadOnly;
        }

        internal NeoList(
            NeoClient client,
            NeoGeneratedClassValue owner,
            string key,
            Func<object?, T> readEntry,
            Func<NeoClient, NeoMember, T> createItem,
            Func<T, NeoValueWritePayload?> serializeItem,
            Action? beforeWrite,
            Func<bool>? isReadOnly)
            : base(client, owner, key, readEntry, createItem)
        {
            getWritableNode = () => owner.WritableBackingNode.GetOrCreateCollection<NeoMemberListWritable>(key);
            this.serializeItem = serializeItem;
            this.beforeWrite = beforeWrite;
            this.isReadOnly = isReadOnly;
        }

        private NeoMemberListWritable RequireWritableNode()
        {
            beforeWrite?.Invoke();
            var writableNode = getWritableNode();
            node = writableNode;
            return writableNode;
        }

        public new T this[int index]
        {
            get => base[index];
            set => RequireWritableNode().SetSerialized(index, serializeItem(value));
        }

        /// <summary>
        /// Getter-only stable-id overload. Replacement remains positional so
        /// assigning through a String key cannot be confused with changing an
        /// entry's identity.
        /// </summary>
        public new T this[string valueId] => base[valueId];

        public bool IsReadOnly => isReadOnly?.Invoke() ?? false;

        public NeoReadOnlyList<T> AsReadOnly() =>
            readOnlyView ??= new NeoReadOnlyList<T>(client, node, createItem);

        public void Add(T item) => RequireWritableNode().AddSerialized(serializeItem(item));

        public void Clear()
        {
            RequireWritableNode().ClearSerialized();
        }

        public void CopyTo(T[] array, int arrayIndex)
        {
            if (array is null)
                throw new ArgumentNullException(nameof(array));
            for (int i = 0; i < Count; i++)
            {
                array[arrayIndex + i] = this[i];
            }
        }

        public void Insert(int index, T item)
        {
            throw new NotSupportedException(
                "NeoList.Insert is not supported yet; append with Add instead.");
        }

        public bool Remove(T item)
        {
            int index = IndexOf(item);
            if (index < 0)
                return false;
            RemoveAt(index);
            return true;
        }

        public void RemoveAt(int index) => RequireWritableNode().RemoveAt(index);
    }

    public class NeoReadOnlyDictionary<T>
        : IReadOnlyDictionary<string, T>,
          INeoGeneratedConstructorDictionary,
          INeoCollectionView
    {
        protected readonly NeoClient client;
        protected NeoMemberDictionary node;
        private NeoReadOnlyDictionary<T>? readOnlyView;
        protected readonly Func<NeoClient, NeoMember, T> createItem;

        public NeoReadOnlyDictionary(
            NeoClient client,
            NeoMemberDictionary node,
            Func<NeoClient, NeoMember, T> createItem)
        {
            this.client = client;
            this.node = node;
            this.createItem = createItem;
        }

        public NeoReadOnlyDictionary<T> AsReadOnly() =>
            readOnlyView ??= new NeoReadOnlyDictionary<T>(client, node, createItem);

        private protected void BindWritableNode(NeoMemberDictionary writable)
        {
            node = writable;
            if (readOnlyView is not null)
                readOnlyView.node = writable;
        }

        /// <summary>
        /// Subscribes to any change inside this dictionary. Mirrors the
        /// generated field subscription shape: the handler receives the
        /// current value (this dictionary) and the change source. Dispose the
        /// returned subscription to stop listening.
        /// </summary>
        public IDisposable OnChanged(Action<NeoReadOnlyDictionary<T>, NeoChangeSource> handler)
        {
            return NeoCollectionSubscription.Watch(node, client, this, handler);
        }

        /// <summary>
        /// Attaches a change subscription for an outer collection that
        /// delegates its storage to this one (the typed two-arity
        /// wrappers), so the outer surface can offer the same
        /// <c>OnChanged</c> shape without reaching into the node.
        /// </summary>
        internal IDisposable WatchNode<TCollection>(
            TCollection collection,
            Action<TCollection, NeoChangeSource> handler)
        {
            return NeoCollectionSubscription.Watch(node, client, collection, handler);
        }

        public IEqualityComparer<string> Comparer => node.DictionaryComparer<string>();

        internal IEqualityComparer<TKey> KeyComparer<TKey>() => node.DictionaryComparer<TKey>();

        internal TKey ReadKey<TKey>(string slot)
        {
            var child = node.KeyNode(slot);
            return NeoGenericBindings.ResolveForMember<TKey>(client, child.member, child).Read(child);
        }

        internal bool HasKey(object key) => node.TryGetByKey(key, out _);

        public T this[string key] => createItem(client, node[key]);

        public IEnumerable<string> Keys
        {
            get
            {
                foreach (var kvp in node)
                {
                    yield return kvp.Key;
                }
            }
        }

        public IEnumerable<T> Values
        {
            get
            {
                foreach (var kvp in node)
                {
                    yield return createItem(client, kvp.Value);
                }
            }
        }

        public int Count => node.Count;

        NeoClient INeoCollectionView.CollectionClient => client;
        NeoMember? INeoCollectionView.CollectionNode => node;

        /// <summary>
        /// P112 §8. The writable view of this dictionary, when its store takes writes and its member isn't readonly.
        /// </summary>
        public bool TryWritable(out NeoDictionary<T> writable)
        {
            if (this is NeoDictionary<T> match && !match.IsReadOnly)
            {
                writable = match;
                return true;
            }

            writable = null!;
            return false;
        }

        public bool ContainsKey(string key) => node.ContainsKey(key);

        public bool ContainsValue(T value)
        {
            foreach (var pair in this)
            {
                if (NeoCollectionValueEquality<T>.Equal(pair.Value, value))
                    return true;
            }
            return false;
        }

        public Enumerator GetEnumerator() => new(this, node.ChildEnumerator());

        IEnumerator<KeyValuePair<string, T>> IEnumerable<KeyValuePair<string, T>>.GetEnumerator() =>
            GetEnumerator();

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out T value) => TryRead(key, out value);

        internal bool TryRead(object key, [MaybeNullWhen(false)] out T value)
        {
            if (node.TryGetByKey(key, out NeoMember? child))
            {
                value = createItem(client, child);
                return true;
            }
            value = default!;
            return false;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        IEnumerable<NeoGeneratedConstructorDictionaryEntry>
            INeoGeneratedConstructorDictionary
                .EnumerateGeneratedConstructorEntries()
        {
            foreach (KeyValuePair<string, T> pair in this)
            {
                yield return new NeoGeneratedConstructorDictionaryEntry(
                    pair.Key,
                    pair.Value);
            }
        }

        /// <summary>
        /// Enumerates the dictionary's entries. A struct, so a <c>foreach</c>
        /// over the dictionary allocates nothing.
        /// </summary>
        public struct Enumerator : IEnumerator<KeyValuePair<string, T>>
        {
            private readonly NeoReadOnlyDictionary<T> dictionary;
            private Dictionary<string, NeoMember>.Enumerator children;
            private KeyValuePair<string, T> current;

            internal Enumerator(
                NeoReadOnlyDictionary<T> dictionary,
                Dictionary<string, NeoMember>.Enumerator children)
            {
                this.dictionary = dictionary;
                this.children = children;
                current = default;
            }

            public readonly KeyValuePair<string, T> Current => current;

            readonly object IEnumerator.Current => current;

            public bool MoveNext()
            {
                if (!children.MoveNext())
                    return false;
                KeyValuePair<string, NeoMember> child = children.Current;
                current = new KeyValuePair<string, T>(
                    child.Key,
                    dictionary.createItem(dictionary.client, child.Value));
                return true;
            }

            readonly void IEnumerator.Reset() => throw new NotSupportedException();

            public readonly void Dispose()
            {
            }
        }
    }

    public class NeoDictionary<T> : NeoReadOnlyDictionary<T>, IDictionary<string, T>
    {
        private readonly Func<NeoMemberDictionaryWritable> getWritableNode;
        private readonly Func<T, NeoValueWritePayload?> serializeItem;
        private readonly Action? beforeWrite;
        private readonly Func<bool>? isReadOnly;

        public NeoDictionary(
            NeoClient client,
            NeoMemberDictionaryWritable node,
            Func<NeoClient, NeoMember, T> createItem,
            Func<T, NeoValueWritePayload?> serializeItem)
            : this(client, node, () => node, createItem, serializeItem)
        {
        }

        public NeoDictionary(
            NeoClient client,
            NeoMemberDictionary node,
            Func<NeoMemberDictionaryWritable> getWritableNode,
            Func<NeoClient, NeoMember, T> createItem,
            Func<T, NeoValueWritePayload?> serializeItem,
            Action? beforeWrite = null,
            Func<bool>? isReadOnly = null)
            : base(client, node, createItem)
        {
            this.getWritableNode = getWritableNode ?? throw new ArgumentNullException(nameof(getWritableNode));
            this.serializeItem = serializeItem;
            this.beforeWrite = beforeWrite;
            this.isReadOnly = isReadOnly;
        }

        private NeoMemberDictionaryWritable RequireWritableNode()
        {
            beforeWrite?.Invoke();
            var writableNode = getWritableNode();
            BindWritableNode(writableNode);
            return writableNode;
        }

        public new T this[string key]
        {
            get => base[key];
            set => RequireWritableNode().SetSerialized(key, serializeItem(value));
        }

        public new ICollection<string> Keys
        {
            get
            {
                var keys = new List<string>();
                foreach (var key in base.Keys)
                    keys.Add(key);
                return keys;
            }
        }

        public new ICollection<T> Values
        {
            get
            {
                var values = new List<T>();
                foreach (var value in base.Values)
                    values.Add(value);
                return values;
            }
        }

        public bool IsReadOnly => isReadOnly?.Invoke() ?? false;

        public void Add(string key, T value) => SetKey(key, value, addOnly: true);

        internal void SetKey(object key, T value, bool addOnly = false) =>
            RequireWritableNode().SetSerialized(key, serializeItem(value), addOnly);

        internal bool RemoveKey(object key) => RequireWritableNode().RemoveSerialized(key);

        public void Add(KeyValuePair<string, T> item) => Add(item.Key, item.Value);

        public void Clear() => RequireWritableNode().ClearSerialized();

        public bool Contains(KeyValuePair<string, T> item)
        {
            if (!TryGetValue(item.Key, out var existing))
                return false;
            return NeoCollectionValueEquality<T>.Equal(existing, item.Value);
        }

        public void CopyTo(KeyValuePair<string, T>[] array, int arrayIndex)
        {
            if (array is null)
                throw new ArgumentNullException(nameof(array));
            foreach (var kvp in this)
            {
                array[arrayIndex++] = kvp;
            }
        }

        public bool Remove(string key) => RequireWritableNode().RemoveSerialized(key);

        public bool Remove(KeyValuePair<string, T> item)
        {
            if (!Contains(item))
                return false;
            return Remove(item.Key);
        }
    }

    /// <summary>
    /// A typed dictionary. Enum keys use their option ids, other keys use
    /// owned key rows. Both share the string dictionary's value storage.
    /// </summary>
    public class NeoReadOnlyDictionary<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>, INeoCollectionView, INeoGeneratedConstructorDictionary
        where TKey : notnull
    {
        protected readonly NeoReadOnlyDictionary<TValue> entries;
        protected readonly Func<string, TKey> fromOptionId;
        protected readonly Func<TKey, string>? toOptionId;

        public IEqualityComparer<TKey> Comparer => entries.KeyComparer<TKey>();

        public NeoReadOnlyDictionary(
            NeoClient client,
            NeoMemberDictionary node,
            Func<NeoClient, NeoMember, TValue> createItem,
            Func<string, TKey>? fromOptionId = null,
            Func<TKey, string>? toOptionId = null)
            : this(
                new NeoReadOnlyDictionary<TValue>(client, node, createItem),
                fromOptionId,
                toOptionId)
        {
        }

        protected NeoReadOnlyDictionary(
            NeoReadOnlyDictionary<TValue> entries,
            Func<string, TKey>? fromOptionId = null,
            Func<TKey, string>? toOptionId = null)
        {
            this.entries = entries ?? throw new ArgumentNullException(nameof(entries));
            if ((fromOptionId is null) != (toOptionId is null))
                throw new ArgumentException("Both enum key conversions must be supplied together.");
            this.fromOptionId = fromOptionId ?? entries.ReadKey<TKey>;
            this.toOptionId = toOptionId;
        }

        /// <summary>
        /// Subscribes to any change inside this dictionary. Mirrors the
        /// generated field subscription shape: the handler receives the
        /// current value (this dictionary) and the change source. Dispose the
        /// returned subscription to stop listening.
        /// </summary>
        public IDisposable OnChanged(
            Action<NeoReadOnlyDictionary<TKey, TValue>, NeoChangeSource> handler)
        {
            return entries.WatchNode(this, handler);
        }

        protected object LookupKey(TKey key) => toOptionId is null ? key : toOptionId(key);

        public TValue this[TKey key] => TryGetValue(key, out var value)
            ? value : throw new KeyNotFoundException();

        public IEnumerable<TKey> Keys
        {
            get
            {
                foreach (var key in entries.Keys)
                {
                    yield return fromOptionId(key);
                }
            }
        }

        public IEnumerable<TValue> Values => entries.Values;

        public int Count => entries.Count;

        NeoClient? INeoCollectionView.CollectionClient => ((INeoCollectionView)entries).CollectionClient;
        NeoMember? INeoCollectionView.CollectionNode => ((INeoCollectionView)entries).CollectionNode;

        /// <summary>
        /// P112 §8. The writable view of this dictionary, when its store takes writes and its member isn't readonly.
        /// </summary>
        public bool TryWritable(out NeoDictionary<TKey, TValue> writable)
        {
            if (this is NeoDictionary<TKey, TValue> match && !match.IsReadOnly)
            {
                writable = match;
                return true;
            }

            writable = null!;
            return false;
        }

        public NeoReadOnlyDictionary<TKey, TValue> AsReadOnly() =>
            new(entries.AsReadOnly(), toOptionId is null ? null : fromOptionId, toOptionId);

        public bool ContainsValue(TValue value) => entries.ContainsValue(value);

        public bool ContainsKey(TKey key) => entries.HasKey(LookupKey(key));

        public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value) =>
            entries.TryRead(LookupKey(key), out value);

        IEnumerable<NeoGeneratedConstructorDictionaryEntry> INeoGeneratedConstructorDictionary.EnumerateGeneratedConstructorEntries()
        {
            foreach (var pair in this)
                yield return new NeoGeneratedConstructorDictionaryEntry(pair.Key, pair.Value);
        }

        public Enumerator GetEnumerator() => new(entries.GetEnumerator(), fromOptionId);

        IEnumerator<KeyValuePair<TKey, TValue>> IEnumerable<KeyValuePair<TKey, TValue>>.GetEnumerator() =>
            GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>
        /// Enumerates the dictionary's entries. A struct, so a <c>foreach</c>
        /// over the dictionary allocates nothing.
        /// </summary>
        public struct Enumerator : IEnumerator<KeyValuePair<TKey, TValue>>
        {
            private NeoReadOnlyDictionary<TValue>.Enumerator entries;
            private readonly Func<string, TKey> fromOptionId;
            private KeyValuePair<TKey, TValue> current;

            internal Enumerator(
                NeoReadOnlyDictionary<TValue>.Enumerator entries,
                Func<string, TKey> fromOptionId)
            {
                this.entries = entries;
                this.fromOptionId = fromOptionId;
                current = default;
            }

            public readonly KeyValuePair<TKey, TValue> Current => current;

            readonly object IEnumerator.Current => current;

            public bool MoveNext()
            {
                if (!entries.MoveNext())
                    return false;
                KeyValuePair<string, TValue> entry = entries.Current;
                current = new KeyValuePair<TKey, TValue>(fromOptionId(entry.Key), entry.Value);
                return true;
            }

            readonly void IEnumerator.Reset() => throw new NotSupportedException();

            public readonly void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// Writable typed dictionary. Its underlying node owns lookup, key
    /// materialization and change notifications for both key encodings.
    /// </summary>
    public class NeoDictionary<TKey, TValue>
        : NeoReadOnlyDictionary<TKey, TValue>, IDictionary<TKey, TValue>
        where TKey : notnull
    {
        private readonly NeoDictionary<TValue> writableEntries;

        public NeoDictionary(
            NeoClient client,
            NeoMemberDictionaryWritable node,
            Func<NeoClient, NeoMember, TValue> createItem,
            Func<TValue, NeoValueWritePayload?> serializeItem,
            Func<string, TKey>? fromOptionId = null,
            Func<TKey, string>? toOptionId = null)
            : this(
                new NeoDictionary<TValue>(client, node, createItem, serializeItem),
                fromOptionId,
                toOptionId)
        {
        }

        public NeoDictionary(
            NeoClient client,
            NeoMemberDictionary node,
            Func<NeoMemberDictionaryWritable> getWritableNode,
            Func<NeoClient, NeoMember, TValue> createItem,
            Func<TValue, NeoValueWritePayload?> serializeItem,
            Func<string, TKey>? fromOptionId = null,
            Func<TKey, string>? toOptionId = null,
            Action? beforeWrite = null,
            Func<bool>? isReadOnly = null)
            : this(
                new NeoDictionary<TValue>(
                    client,
                    node,
                    getWritableNode,
                    createItem,
                    serializeItem,
                    beforeWrite,
                    isReadOnly),
                fromOptionId,
                toOptionId)
        {
        }

        private NeoDictionary(
            NeoDictionary<TValue> entries,
            Func<string, TKey>? fromOptionId = null,
            Func<TKey, string>? toOptionId = null)
            : base(entries, fromOptionId, toOptionId)
        {
            writableEntries = entries;
        }

        public new TValue this[TKey key]
        {
            get => base[key];
            set => writableEntries.SetKey(LookupKey(key), value);
        }

        public new ICollection<TKey> Keys
        {
            get
            {
                var keys = new List<TKey>();
                foreach (var key in base.Keys)
                    keys.Add(key);
                return keys;
            }
        }

        public new ICollection<TValue> Values => writableEntries.Values;

        public bool IsReadOnly => writableEntries.IsReadOnly;

        public void Add(TKey key, TValue value) =>
            writableEntries.SetKey(LookupKey(key), value, addOnly: true);

        public void Add(KeyValuePair<TKey, TValue> item) => Add(item.Key, item.Value);

        public void Clear() => writableEntries.Clear();

        public bool Contains(KeyValuePair<TKey, TValue> item) =>
            TryGetValue(item.Key, out var existing) && NeoCollectionValueEquality<TValue>.Equal(existing, item.Value);

        public void CopyTo(KeyValuePair<TKey, TValue>[] array, int arrayIndex)
        {
            if (array is null)
                throw new ArgumentNullException(nameof(array));
            foreach (var kvp in this)
            {
                array[arrayIndex++] = kvp;
            }
        }

        public bool Remove(TKey key) => writableEntries.RemoveKey(LookupKey(key));

        public bool Remove(KeyValuePair<TKey, TValue> item)
        {
            if (!Contains(item))
                return false;
            return Remove(item.Key);
        }
    }

    internal sealed class NeoSelectionComparer<T> : IEqualityComparer<T>
    {
        internal static readonly NeoSelectionComparer<T> Instance = new();

        public bool Equals(T? x, T? y) =>
            ReferenceEquals(x, y) || (NeoGeneratedTypesSupport.ValueId(x) is { } id && id == NeoGeneratedTypesSupport.ValueId(y));

        public int GetHashCode(T item) => NeoGeneratedTypesSupport.ValueId(item)?.GetHashCode() ?? 0;
    }

    public class NeoReadOnlyLookupSet<T> : INeoReadOnlySet<T>, INeoCollectionView, INeoKeyedSet<T>
    {
        protected readonly NeoClient client;
        protected NeoMemberLookup node;
        private NeoReadOnlyLookupSet<T>? readOnlyView;
        private readonly Func<NeoMember, T>? createItem;
        // P112 §8. A value slot has no node to resolve, so its item is made from the id.
        private readonly Func<string, T>? createFromId;

        public NeoReadOnlyLookupSet(
            NeoClient client,
            NeoMemberLookup node,
            Func<NeoMember, T> createItem)
        {
            this.client = client;
            this.node = node;
            this.createItem = createItem;
        }

        public NeoReadOnlyLookupSet(
            NeoClient client,
            NeoMemberLookup node,
            Func<string, T> createFromId)
        {
            this.client = client;
            this.node = node;
            this.createFromId = createFromId;
        }

        public NeoReadOnlyLookupSet<T> AsReadOnly() =>
            readOnlyView ??= createFromId is not null
                ? new NeoReadOnlyLookupSet<T>(client, node, createFromId)
                : new NeoReadOnlyLookupSet<T>(client, node, createItem!);

        private protected void BindWritableNode(NeoMemberLookup writable)
        {
            node = writable;
            if (readOnlyView is not null)
                readOnlyView.node = writable;
        }

        /// <summary>
        /// Subscribes to any change to this lookup set's selection. Mirrors
        /// the generated field subscription shape: the handler receives the
        /// current value (this set) and the change source. Dispose the
        /// returned subscription to stop listening.
        /// </summary>
        public IDisposable OnChanged(Action<NeoReadOnlyLookupSet<T>, NeoChangeSource> handler)
        {
            return NeoCollectionSubscription.Watch(node, client, this, handler);
        }

        public int Count => node.PendingSetCount ?? node.Selected().Length;

        NeoClient INeoCollectionView.CollectionClient => client;
        NeoMember? INeoCollectionView.CollectionNode => node;

        /// <summary>
        /// P112 §8. The writable view of this set, when its store takes writes and its member isn't readonly.
        /// </summary>
        public bool TryWritable(out ICollection<T> writable)
        {
            if (this is NeoLookupSet<T> match && !match.IsReadOnly)
            {
                writable = match;
                return true;
            }

            writable = null!;
            return false;
        }

        public IReadOnlyList<string> Ids => node.Selected();

        public bool Contains(string valueId)
        {
            foreach (var selectedId in node.Selected())
            {
                if (selectedId == valueId)
                    return true;
            }
            return false;
        }

        public bool Contains(T item)
        {
            string? valueId = NeoGeneratedTypesSupport.ValueId(item);
            return valueId is not null && Contains(valueId);
        }

        public IEqualityComparer<T> Comparer => NeoSelectionComparer<T>.Instance;

        public bool TryGetValue(T equalValue, [MaybeNullWhen(false)] out T actualValue)
        {
            var ids = node.Selected();
            int index = NeoGeneratedTypesSupport.ValueId(equalValue) is { } id ? Array.IndexOf(ids, id) : -1;
            if (index >= 0)
            {
                actualValue = createFromId is { } fromId
                    ? fromId(ids[index])
                    : createItem!(node.ResolveSelectedAt(index, ids[index], node.ResolveSelectionScope(out var ownership), ownership));
                return true;
            }
            actualValue = default;
            return false;
        }

        string? INeoKeyedSet<T>.KeyOf(T item) => NeoGeneratedTypesSupport.ValueId(item);

        bool INeoKeyedSet<T>.HoldsKey(string key) => Contains(key);

        List<string> INeoKeyedSet<T>.EntryKeys() => new(node.Selected());

        public bool IsSubsetOf(IEnumerable<T> other) => NeoSetAlgebra.IsSubsetOf(this, other);

        public bool IsProperSubsetOf(IEnumerable<T> other) => NeoSetAlgebra.IsProperSubsetOf(this, other);

        public bool IsSupersetOf(IEnumerable<T> other) => NeoSetAlgebra.IsSupersetOf(this, other);

        public bool IsProperSupersetOf(IEnumerable<T> other) => NeoSetAlgebra.IsProperSupersetOf(this, other);

        public bool Overlaps(IEnumerable<T> other) => NeoSetAlgebra.Overlaps(this, other);

        public bool SetEquals(IEnumerable<T> other) => NeoSetAlgebra.SetEquals(this, other);

        public Enumerator GetEnumerator() => new(this, node.Selected());

        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>
        /// Enumerates the selected items, resolving each as it is reached. A
        /// struct, so a <c>foreach</c> over the set allocates nothing.
        /// </summary>
        public struct Enumerator : IEnumerator<T>
        {
            private readonly NeoReadOnlyLookupSet<T> set;
            private readonly NeoMemberLookup node;
            private readonly string[] ids;
            private readonly Member? entry;
            private readonly NeoValueOwnership targetOwnership;
            private int index;
            private T current;

            internal Enumerator(NeoReadOnlyLookupSet<T> set, string[] ids)
            {
                this.set = set;
                node = set.node;
                this.ids = ids;
                targetOwnership = default;
                entry = ids.Length == 0 || set.createFromId is not null ? null : node.ResolveSelectionScope(out targetOwnership);
                index = 0;
                current = default!;
            }

            public readonly T Current => current;

            readonly object? IEnumerator.Current => current;

            public bool MoveNext()
            {
                if (index == ids.Length)
                    return false;
                current = set.createFromId is { } fromId
                    ? fromId(ids[index])
                    : set.createItem!(node.ResolveSelectedAt(index, ids[index], entry!, targetOwnership));
                index++;
                return true;
            }

            readonly void IEnumerator.Reset() => throw new NotSupportedException();

            public readonly void Dispose()
            {
            }
        }
    }

    public class NeoLookupSet<T> : NeoReadOnlyLookupSet<T>, ISet<T>, INeoMutableKeyedSet<T>
    {
        private readonly Func<NeoMemberLookupWritable> getWritableNode;
        private readonly Action? beforeWrite;
        private readonly Func<bool>? isReadOnly;

        public NeoLookupSet(
            NeoClient client,
            NeoMemberLookupWritable node,
            Func<NeoMember, T> createItem)
            : this(client, node, () => node, createItem)
        {
        }

        public NeoLookupSet(
            NeoClient client,
            NeoMemberLookup node,
            Func<NeoMemberLookupWritable> getWritableNode,
            Func<NeoMember, T> createItem,
            Action? beforeWrite = null,
            Func<bool>? isReadOnly = null)
            : base(client, node, createItem)
        {
            this.getWritableNode = getWritableNode ?? throw new ArgumentNullException(nameof(getWritableNode));
            this.beforeWrite = beforeWrite;
            this.isReadOnly = isReadOnly;
        }

        public NeoLookupSet(
            NeoClient client,
            NeoMemberLookup node,
            Func<NeoMemberLookupWritable> getWritableNode,
            Func<string, T> createFromId,
            Action? beforeWrite = null,
            Func<bool>? isReadOnly = null)
            : base(client, node, createFromId)
        {
            this.getWritableNode = getWritableNode ?? throw new ArgumentNullException(nameof(getWritableNode));
            this.beforeWrite = beforeWrite;
            this.isReadOnly = isReadOnly;
        }

        private NeoMemberLookupWritable RequireWritableNode()
        {
            beforeWrite?.Invoke();
            var writableNode = getWritableNode();
            BindWritableNode(writableNode);
            return writableNode;
        }

        public bool IsReadOnly => isReadOnly?.Invoke() ?? false;

        public bool Add(T item)
        {
            if (item is NeoReference reference)
            {
                return RequireWritableNode().Add(reference);
            }
            string? valueId = NeoGeneratedTypesSupport.ValueId(item);
            if (valueId is null)
            {
                throw new InvalidOperationException(
                    "Lookup set item must be a generated Neo value reference.");
            }
            return RequireWritableNode().Add(valueId);
        }

        void ICollection<T>.Add(T item) => Add(item);

        public bool Add(string valueId) => RequireWritableNode().Add(valueId);

        public void Clear() => RequireWritableNode().Clear();

        public void CopyTo(T[] array, int arrayIndex) => this.CopyTo(array, arrayIndex, Count);

        public int RemoveWhere(Predicate<T> match) => NeoSetAlgebra.RemoveWhere(this, match);

        public void UnionWith(IEnumerable<T> other) => NeoSetAlgebra.UnionWith(this, other);

        public void ExceptWith(IEnumerable<T> other) => NeoSetAlgebra.ExceptWith(this, other);

        public void IntersectWith(IEnumerable<T> other) => NeoSetAlgebra.IntersectWith(this, other);

        public void SymmetricExceptWith(IEnumerable<T> other) => NeoSetAlgebra.SymmetricExceptWith(this, other);

        void INeoMutableKeyedSet<T>.RemoveKeys(IEnumerable<string> keys)
        {
            var ids = node.Selected();
            var next = NeoSetAlgebra.Excluding(ids, keys);
            if (next.Length < ids.Length)
                RequireWritableNode().Set(next);
        }

        public bool Remove(T item)
        {
            string? valueId = NeoGeneratedTypesSupport.ValueId(item);
            return valueId is not null && RequireWritableNode().Remove(valueId);
        }

        public bool Remove(string valueId) => RequireWritableNode().Remove(valueId);
    }

    /// <summary>
    /// Read-only set of <see cref="NeoDialogueReference"/>s backing a multi-select
    /// DialogueLookup. Unlike <see cref="NeoReadOnlyLookupSet{T}"/> it is
    /// non-generic and resolves the stored <c>dialogueId</c>s directly (no
    /// collection <c>GetSelected()</c> walk). See spec §5.3.
    /// </summary>
    public class NeoReadOnlyDialogueReferenceSet : INeoReadOnlySet<NeoDialogueReference>, INeoCollectionView, INeoKeyedSet<NeoDialogueReference>
    {
        protected readonly NeoClient client;
        protected NeoMemberDialogueLookup node;
        private NeoReadOnlyDialogueReferenceSet? readOnlyView;

        public NeoReadOnlyDialogueReferenceSet(NeoClient client, NeoMemberDialogueLookup node)
        {
            this.client = client;
            this.node = node;
        }

        public NeoReadOnlyDialogueReferenceSet AsReadOnly() =>
            readOnlyView ??= new NeoReadOnlyDialogueReferenceSet(client, node);

        private protected void BindWritableNode(NeoMemberDialogueLookup writable)
        {
            node = writable;
            if (readOnlyView is not null)
                readOnlyView.node = writable;
        }

        /// <summary>
        /// Subscribes to any change to this set's selection. Mirrors the
        /// generated field subscription shape; dispose to stop listening.
        /// </summary>
        public IDisposable OnChanged(Action<NeoReadOnlyDialogueReferenceSet, NeoChangeSource> handler)
        {
            return NeoCollectionSubscription.Watch(node, client, this, handler);
        }

        public int Count => node.PendingSetCount ?? node.Selected().Length;

        NeoClient INeoCollectionView.CollectionClient => client;
        NeoMember? INeoCollectionView.CollectionNode => node;

        /// <summary>
        /// P112 §8. The writable view of this set, when its store takes writes and its member isn't readonly.
        /// </summary>
        public bool TryWritable(out ICollection<NeoDialogueReference> writable)
        {
            if (this is NeoDialogueReferenceSet match && !match.IsReadOnly)
            {
                writable = match;
                return true;
            }

            writable = null!;
            return false;
        }

        public IReadOnlyList<string> Ids => node.Selected();

        public bool Contains(string dialogueId)
        {
            foreach (var id in node.Selected())
            {
                if (id == dialogueId)
                    return true;
            }
            return false;
        }

        public bool Contains(NeoDialogueReference item) =>
            item is not null && Contains(item.Id);

        public IEqualityComparer<NeoDialogueReference> Comparer => NeoSelectionComparer<NeoDialogueReference>.Instance;

        public bool TryGetValue(NeoDialogueReference equalValue, [MaybeNullWhen(false)] out NeoDialogueReference actualValue)
        {
            var ids = node.Selected();
            int index = NeoGeneratedTypesSupport.ValueId(equalValue) is { } id ? Array.IndexOf(ids, id) : -1;
            if (index >= 0)
            {
                actualValue = new NeoDialogueReference(client, ids[index]);
                return true;
            }
            actualValue = default;
            return false;
        }

        string? INeoKeyedSet<NeoDialogueReference>.KeyOf(NeoDialogueReference item) => NeoGeneratedTypesSupport.ValueId(item);

        bool INeoKeyedSet<NeoDialogueReference>.HoldsKey(string key) => Contains(key);

        List<string> INeoKeyedSet<NeoDialogueReference>.EntryKeys() => new(node.Selected());

        public bool IsSubsetOf(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.IsSubsetOf(this, other);

        public bool IsProperSubsetOf(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.IsProperSubsetOf(this, other);

        public bool IsSupersetOf(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.IsSupersetOf(this, other);

        public bool IsProperSupersetOf(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.IsProperSupersetOf(this, other);

        public bool Overlaps(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.Overlaps(this, other);

        public bool SetEquals(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.SetEquals(this, other);

        public Enumerator GetEnumerator() => new(client, node.Selected());

        IEnumerator<NeoDialogueReference> IEnumerable<NeoDialogueReference>.GetEnumerator() =>
            GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>
        /// Enumerates the selected dialogues. A struct, so a <c>foreach</c>
        /// over the set allocates only the references it yields.
        /// </summary>
        public struct Enumerator : IEnumerator<NeoDialogueReference>
        {
            private readonly NeoClient client;
            private readonly string[] ids;
            private int index;
            private NeoDialogueReference? current;

            internal Enumerator(NeoClient client, string[] ids)
            {
                this.client = client;
                this.ids = ids;
                index = 0;
                current = null;
            }

            public readonly NeoDialogueReference Current => current!;

            readonly object IEnumerator.Current => current!;

            public bool MoveNext()
            {
                if (index == ids.Length)
                    return false;
                current = new NeoDialogueReference(client, ids[index++]);
                return true;
            }

            readonly void IEnumerator.Reset() => throw new NotSupportedException();

            public readonly void Dispose()
            {
            }
        }
    }

    public class NeoDialogueReferenceSet
        : NeoReadOnlyDialogueReferenceSet, ISet<NeoDialogueReference>, INeoMutableKeyedSet<NeoDialogueReference>
    {
        private readonly Func<NeoMemberDialogueLookupWritable> getWritableNode;
        private readonly Action? beforeWrite;
        private readonly Func<bool>? isReadOnly;

        public NeoDialogueReferenceSet(
            NeoClient client,
            NeoMemberDialogueLookupWritable node)
            : this(client, node, () => node)
        {
        }

        public NeoDialogueReferenceSet(
            NeoClient client,
            NeoMemberDialogueLookup node,
            Func<NeoMemberDialogueLookupWritable> getWritableNode,
            Action? beforeWrite = null,
            Func<bool>? isReadOnly = null)
            : base(client, node)
        {
            this.getWritableNode = getWritableNode ?? throw new ArgumentNullException(nameof(getWritableNode));
            this.beforeWrite = beforeWrite;
            this.isReadOnly = isReadOnly;
        }

        private NeoMemberDialogueLookupWritable RequireWritableNode()
        {
            beforeWrite?.Invoke();
            var writableNode = getWritableNode();
            BindWritableNode(writableNode);
            return writableNode;
        }

        public bool IsReadOnly => isReadOnly?.Invoke() ?? false;

        public bool Add(NeoDialogueReference item)
        {
            if (item is null)
                throw new ArgumentNullException(nameof(item));
            // The writable node enforces the dialogueGroupId scope.
            return RequireWritableNode().Add(item.Id);
        }

        void ICollection<NeoDialogueReference>.Add(NeoDialogueReference item) => Add(item);

        public bool Add(string dialogueId) => RequireWritableNode().Add(dialogueId);

        public void Clear() => RequireWritableNode().Clear();

        public void CopyTo(NeoDialogueReference[] array, int arrayIndex) => this.CopyTo(array, arrayIndex, Count);

        public int RemoveWhere(Predicate<NeoDialogueReference> match) => NeoSetAlgebra.RemoveWhere(this, match);

        public void UnionWith(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.UnionWith(this, other);

        public void ExceptWith(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.ExceptWith(this, other);

        public void IntersectWith(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.IntersectWith(this, other);

        public void SymmetricExceptWith(IEnumerable<NeoDialogueReference> other) => NeoSetAlgebra.SymmetricExceptWith(this, other);

        void INeoMutableKeyedSet<NeoDialogueReference>.RemoveKeys(IEnumerable<string> keys)
        {
            var ids = node.Selected();
            var next = NeoSetAlgebra.Excluding(ids, keys);
            if (next.Length < ids.Length)
                RequireWritableNode().Set(next);
        }

        public bool Remove(NeoDialogueReference item) =>
            item is not null && RequireWritableNode().Remove(item.Id);

        public bool Remove(string dialogueId) => RequireWritableNode().Remove(dialogueId);
    }
}
