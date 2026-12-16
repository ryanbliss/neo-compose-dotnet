// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using static NeoCompose.Runtime.NeoScript.NSGetterEvaluator;

namespace NeoCompose.Runtime
{
    public static partial class NeoSequences
    {
        /// <summary>Generated reads and writes of a closed collection element.</summary>
        public readonly struct Codec<T>
        {
            internal readonly TypeInfo Type;
            internal readonly Func<object?, T> Read;
            internal readonly Func<T, object?> Write;

            public Codec(TypeInfo type, Func<object?, T> read, Func<T, object?> write)
            {
                Type = type;
                Read = read;
                Write = write;
            }

            internal object? Encode(T value, Context context) =>
                NeoScriptValueMarshaller.NormalizeResolved(context.client, context.valueOwnership,
                    Write(value), Type, context, "Collection element");
        }

        private static Codec<KeyValuePair<K, V>> PairCodec<K, V>(NeoClient client, Codec<K> key, Codec<V> value)
        {
            var type = NeoCollectionContract.Pair(key.Type, value.Type);
            TypeBinding? binding = null;
            return new Codec<KeyValuePair<K, V>>(type,
                item => ReadKeyValuePair(client, item, key, value)!.Value,
                pair => EncodePair(client, pair, key, value, binding ??= RuntimeTypeOf(type)));
        }

        public static KeyValuePair<K, V>? ReadKeyValuePair<K, V>(NeoClient client, object? source, Codec<K> key, Codec<V> value)
        {
            if (source is null)
                return null;
            using var op = new Operation(client);
            var pair = PairFields(source, op.Context);
            return new KeyValuePair<K, V>(key.Read(pair.Key), value.Read(pair.Value));
        }

        public static object? WriteKeyValuePair<K, V>(NeoClient client, KeyValuePair<K, V>? source, Codec<K> key, Codec<V> value)
        {
            if (source is not { } pair)
                return null;
            return EncodePair(client, pair, key, value, RuntimeTypeOf(NeoCollectionContract.Pair(key.Type, value.Type)));
        }

        private static RuntimePair EncodePair<K, V>(NeoClient client, KeyValuePair<K, V> pair, Codec<K> key, Codec<V> value, TypeBinding type)
        {
            using var op = new Operation(client);
            return new RuntimePair(key.Encode(pair.Key, op.Context), value.Encode(pair.Value, op.Context), type);
        }

        private static CollectionView AsView(NeoClient client, object source, bool readOnly = true)
        {
            using var op = new Operation(client);
            return ViewOf(source, op.Context, readOnly);
        }

        private static object? Invoke(CollectionView view, string name, params object?[] args)
        {
            using var op = new Operation(view.Owner);
            return CollectionMember(view, name, args, new NeoScriptScope(), op.Context);
        }

        private static object? Encode<T>(NeoClient client, Codec<T> codec, T item)
        {
            using var op = new Operation(client);
            return codec.Encode(item, op.Context);
        }

        private class ReadView<T> : IReadOnlyCollection<T>, IScriptSequenceView
        {
            protected readonly CollectionView View;
            protected readonly Codec<T> Element;
            public NeoClient Owner => View.Owner;
            public object Source => View;
            public int Count => Convert.ToInt32(Invoke(View, "Count"));

            internal ReadView(CollectionView view, Codec<T> element)
            {
                View = view;
                Element = element;
            }

            public IEnumerator<T> GetEnumerator() => new EnumerableView<T>(Owner, View, Element.Type, Element.Read).GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class ListView<T> : ReadView<T>, IReadOnlyList<T>
        {
            internal ListView(CollectionView view, Codec<T> element) : base(view, element) { }

            public T this[int index] => Element.Read(Invoke(View, "GetItem", (double)index));
        }

        private class MutableView<T> : ReadView<T>, ICollection<T>
        {
            internal MutableView(CollectionView view, Codec<T> element) : base(view, element) { }

            public bool IsReadOnly => (bool)Invoke(View, "IsReadOnly")!;
            private object? InvokeItem(string name, T item)
            {
                using var op = new Operation(Owner);
                var args = new[] { Element.Encode(item, op.Context) };
                return CollectionMember(View, name, args, new NeoScriptScope(), op.Context, pairOverload: View.Projection == "entries");
            }

            public void Add(T item) => InvokeItem("Add", item);
            public bool Remove(T item) => (bool)InvokeItem("Remove", item)!;
            public bool Contains(T item) => (bool)InvokeItem("Contains", item)!;
            public void Clear() => Invoke(View, "Clear");

            public void CopyTo(T[] array, int arrayIndex)
            {
                if (array is null)
                    throw new ArgumentNullException(nameof(array));
                if (arrayIndex < 0)
                    throw new ArgumentOutOfRangeException(nameof(arrayIndex));
                if (array.Length - arrayIndex < Count)
                    throw new ArgumentException("The destination is too short.", nameof(array));
                foreach (var item in this)
                    array[arrayIndex++] = item;
            }
        }

        private sealed class SetView<T> : ReadView<T>, INeoReadOnlySet<T>
        {
            internal SetView(CollectionView view, Codec<T> element) : base(view, element) { }

            public IEqualityComparer<T> Comparer
            {
                get
                {
                    using var op = new Operation(Owner);
                    return ViewComparer<T>(View, op.Context);
                }
            }

            public bool Contains(T item) => (bool)Invoke(View, "Contains", Encode(Owner, Element, item))!;

            public bool TryGetValue(T equalValue, [MaybeNullWhen(false)] out T actualValue)
            {
                var output = NeoOutReference.Discard();
                bool found = (bool)Invoke(View, "TryGetValue", Encode(Owner, Element, equalValue), output)!;
                actualValue = found ? Element.Read(output.Read()) : default!;
                return found;
            }

            public bool TryWritable(out ICollection<T> writable)
            {
                writable = null!;
                return false;
            }

            private bool Compare(string name, IEnumerable<T> other) =>
                (bool)Invoke(View, name, WriteEnumerable(Owner, other, Element.Type, Element.Write))!;

            public bool IsSubsetOf(IEnumerable<T> other) => Compare("IsSubsetOf", other);
            public bool IsProperSubsetOf(IEnumerable<T> other) => Compare("IsProperSubsetOf", other);
            public bool IsSupersetOf(IEnumerable<T> other) => Compare("IsSupersetOf", other);
            public bool IsProperSupersetOf(IEnumerable<T> other) => Compare("IsProperSupersetOf", other);
            public bool SetEquals(IEnumerable<T> other) => Compare("SetEquals", other);
            public bool Overlaps(IEnumerable<T> other) => Compare("Overlaps", other);
        }

        private static bool Lookup<K, V>(CollectionView view, Codec<K> key, Codec<V> value, K probe, [MaybeNullWhen(false)] out V result)
        {
            var output = NeoOutReference.Discard();
            bool found = (bool)Invoke(view, "TryGetValue", Encode(view.Owner, key, probe), output)!;
            result = found ? value.Read(output.Read()) : default!;
            return found;
        }

        private sealed class DictionaryView<K, V> : ReadView<KeyValuePair<K, V>>, IReadOnlyDictionary<K, V>
        {
            private readonly Codec<K> keys;
            private readonly Codec<V> values;

            internal DictionaryView(CollectionView view, Codec<K> key, Codec<V> value) : base(view, PairCodec(view.Owner, key, value))
            {
                keys = key;
                values = value;
            }

            public IEnumerable<K> Keys => ReadEnumerable(Owner, Invoke(View, "Keys"), keys.Type, keys.Read)!;
            public IEnumerable<V> Values => ReadEnumerable(Owner, Invoke(View, "Values"), values.Type, values.Read)!;
            public V this[K key] => values.Read(Invoke(View, "GetItem", Encode(Owner, keys, key)));
            public bool ContainsKey(K key) => (bool)Invoke(View, "ContainsKey", Encode(Owner, keys, key))!;
            public bool TryGetValue(K key, [MaybeNullWhen(false)] out V value) => Lookup(View, keys, values, key, out value);
        }

        private sealed class MutableDictionaryView<K, V> : MutableView<KeyValuePair<K, V>>, IDictionary<K, V>
        {
            private readonly Codec<K> keys;
            private readonly Codec<V> values;

            internal MutableDictionaryView(CollectionView view, Codec<K> key, Codec<V> value) : base(view, PairCodec(view.Owner, key, value))
            {
                keys = key;
                values = value;
            }

            public ICollection<K> Keys => new MutableView<K>((CollectionView)Invoke(View, "Keys")!, keys);
            public ICollection<V> Values => new MutableView<V>((CollectionView)Invoke(View, "Values")!, values);
            public V this[K key]
            {
                get => values.Read(Invoke(View, "GetItem", Encode(Owner, keys, key)));
                set => Invoke(View, "SetItem", Encode(Owner, keys, key), Encode(Owner, values, value));
            }
            public bool ContainsKey(K key) => (bool)Invoke(View, "ContainsKey", Encode(Owner, keys, key))!;
            public bool TryGetValue(K key, [MaybeNullWhen(false)] out V value) => Lookup(View, keys, values, key, out value);
            public void Add(K key, V value) => Invoke(View, "Add", Encode(Owner, keys, key), Encode(Owner, values, value));
            public bool Remove(K key) => (bool)Invoke(View, "Remove", Encode(Owner, keys, key))!;
        }

        public static IReadOnlyCollection<T>? ReadReadOnlyCollection<T>(NeoClient client, object? source, Codec<T> item) =>
            source is null ? null : Original<IReadOnlyCollection<T>>(client, source) ?? new ReadView<T>(AsView(client, source), item);

        public static IReadOnlyList<T>? ReadReadOnlyList<T>(NeoClient client, object? source, Codec<T> item) =>
            source is null ? null : Original<IReadOnlyList<T>>(client, source) ?? new ListView<T>(AsView(client, source), item);

        public static INeoReadOnlySet<T>? ReadReadOnlySet<T>(NeoClient client, object? source, Codec<T> item) =>
            source is null ? null : Original<INeoReadOnlySet<T>>(client, source) ?? new SetView<T>(AsView(client, source), item);

        public static ICollection<T>? ReadCollection<T>(NeoClient client, object? source, Codec<T> item) =>
            source is null ? null : Original<ICollection<T>>(client, source) ?? new MutableView<T>(AsView(client, source, false), item);

        public static IReadOnlyDictionary<K, V>? ReadReadOnlyDictionary<K, V>(NeoClient client, object? source, Codec<K> key, Codec<V> value) =>
            source is null ? null : Original<IReadOnlyDictionary<K, V>>(client, source) ?? new DictionaryView<K, V>(AsView(client, source), key, value);

        public static IDictionary<K, V>? ReadDictionary<K, V>(NeoClient client, object? source, Codec<K> key, Codec<V> value) =>
            source is null ? null : Original<IDictionary<K, V>>(client, source) ?? new MutableDictionaryView<K, V>(AsView(client, source, false), key, value);

        // Foreign CLR sources stay live and retain their own comparer and mutation policy.
        internal interface IHostCollection
        {
            object Original
            {
                get;
            }
            string Contract
            {
                get;
            }
            TypeInfo? KeyType
            {
                get;
            }
            TypeInfo ValueType
            {
                get;
            }
            object? Invoke(string name, object?[] args, Context context, bool pairOverload = false);
        }

        private static T? Original<T>(NeoClient client, object source) where T : class
        {
            if (source is not IHostCollection host)
                return null;
            RequireOwner(client, ((ScriptSequence)source).Owner);
            return host.Original as T;
        }

        private class HostCollection<T> : ScriptSequence, IHostCollection
        {
            protected readonly IEnumerable<T> Items;
            protected readonly Codec<T> Item;
            public object Original => Items;
            public string Contract
            {
                get;
            }
            public virtual TypeInfo? KeyType => null;
            public virtual TypeInfo ValueType => Item.Type;

            internal HostCollection(NeoClient client, IEnumerable<T> items, Codec<T> item, string contract)
                : base(client, item.Type)
            {
                Items = items;
                Item = item;
                Contract = contract;
            }

            protected override ScriptCursor CreateCursor(Context ctx) =>
                new ForeignCursor<T>(Owner, Items.GetEnumerator(), ElementType, Item.Write);

            public virtual object? Invoke(string name, object?[] args, Context context, bool pairOverload = false)
            {
                RequireOwner(context.client, Owner);
                if (name == "Count")
                    return Box(Items is IReadOnlyCollection<T> read ? read.Count : ((ICollection<T>)Items).Count);
                if (name == "GetItem" && Items is IReadOnlyList<T> list)
                    return Item.Encode(list[Convert.ToInt32(args[0])], context);
                if (Contract == NeoCollectionContract.IReadOnlySet && Items is INeoReadOnlySet<T> set)
                {
                    if (name == "Contains")
                        return Box(set.Contains(Item.Read(args[0])));
                    var other = ReadEnumerable(Owner, args[0], Item.Type, Item.Read) ?? throw new ArgumentNullException("other");
                    return Box(name switch
                    {
                        "IsSubsetOf" => set.IsSubsetOf(other),
                        "IsProperSubsetOf" => set.IsProperSubsetOf(other),
                        "IsSupersetOf" => set.IsSupersetOf(other),
                        "IsProperSupersetOf" => set.IsProperSupersetOf(other),
                        "Overlaps" => set.Overlaps(other),
                        "SetEquals" => set.SetEquals(other),
                        _ => throw new InvalidOperationException($"Unknown set operation '{name}'.")
                    });
                }
                if (Contract is NeoCollectionContract.ICollection or NeoCollectionContract.IDictionary && Items is ICollection<T> collection)
                {
                    switch (name)
                    {
                        case "IsReadOnly":
                            return Box(collection.IsReadOnly);
                        case "Contains":
                            return Box(collection.Contains(Item.Read(args[0])));
                        case "Add":
                            collection.Add(Item.Read(args[0]));
                            return null;
                        case "Remove":
                            return Box(collection.Remove(Item.Read(args[0])));
                        case "Clear":
                            collection.Clear();
                            return null;
                        case "CopyTo":
                            CopyViewEntries(this, args, context);
                            return null;
                    }
                }
                throw new NotSupportedException($"Collection does not support '{name}'.");
            }
        }

        private sealed class HostDictionary<K, V> : HostCollection<KeyValuePair<K, V>>
        {
            private readonly Codec<K> keys;
            private readonly Codec<V> values;
            public override TypeInfo KeyType => keys.Type;
            public override TypeInfo ValueType => values.Type;

            internal HostDictionary(NeoClient client, IEnumerable<KeyValuePair<K, V>> source, Codec<K> key, Codec<V> value, string contract)
                : base(client, source, PairCodec(client, key, value), contract)
            {
                keys = key;
                values = value;
            }

            public override object? Invoke(string name, object?[] args, Context context, bool pairOverload = false)
            {
                RequireOwner(context.client, Owner);
                if (pairOverload || name is "Count" or "IsReadOnly" or "Clear" or "CopyTo")
                    return base.Invoke(name, args, context, pairOverload);
                var read = Items as IReadOnlyDictionary<K, V>;
                var write = Contract == NeoCollectionContract.IDictionary ? (IDictionary<K, V>)Items : null;
                if (name == "Keys")
                    return write is null ? WriteEnumerable(Owner, read!.Keys, keys.Type, keys.Write) : WriteCollection(Owner, write.Keys, keys);
                if (name == "Values")
                    return write is null ? WriteEnumerable(Owner, read!.Values, values.Type, values.Write) : WriteCollection(Owner, write.Values, values);
                K key = keys.Read(args[0]);
                switch (name)
                {
                    case "GetItem":
                        return values.Encode(write is null ? read![key] : write[key], context);
                    case "ContainsKey":
                        return Box(write is null ? read!.ContainsKey(key) : write.ContainsKey(key));
                    case "TryGetValue":
                        V result;
                        bool found = write is null ? read!.TryGetValue(key, out result!) : write.TryGetValue(key, out result!);
                        ((NeoOutReference)args[1]!).Write(found ? values.Encode(result, context) : DefaultOf(values.Type, Owner));
                        return Box(found);
                    case "Remove" when write is not null:
                        return Box(write.Remove(key));
                    case "Add" when write is not null:
                        write.Add(key, values.Read(args[1]));
                        return null;
                    case "SetItem" when write is not null:
                        write[key] = values.Read(args[1]);
                        return null;
                    default:
                        throw new NotSupportedException($"Dictionary does not support '{name}'.");
                }
            }
        }

        private static object? KnownCollection(NeoClient client, object source, bool readOnly)
        {
            var value = KnownSource(client, source);
            if (value is null || source is NeoGeneratedClassValue)
                return value;
            return AsView(client, value, readOnly);
        }

        public static object? WriteReadOnlyList<T>(NeoClient client, IReadOnlyList<T>? source, Codec<T> item) =>
            source is null ? null : KnownCollection(client, source, true) ?? new HostCollection<T>(client, source, item, NeoCollectionContract.IReadOnlyList);

        public static object? WriteReadOnlyCollection<T>(NeoClient client, IReadOnlyCollection<T>? source, Codec<T> item) =>
            source is null ? null : KnownCollection(client, source, true) ?? new HostCollection<T>(client, source, item, NeoCollectionContract.IReadOnlyCollection);

        public static object? WriteReadOnlySet<T>(NeoClient client, INeoReadOnlySet<T>? source, Codec<T> item) =>
            source is null ? null : KnownCollection(client, source, true) ?? new HostCollection<T>(client, source, item, NeoCollectionContract.IReadOnlySet);

        public static object? WriteCollection<T>(NeoClient client, ICollection<T>? source, Codec<T> item) =>
            source is null ? null : KnownCollection(client, source, false) ?? new HostCollection<T>(client, source, item, NeoCollectionContract.ICollection);

        public static object? WriteReadOnlyDictionary<K, V>(NeoClient client, IReadOnlyDictionary<K, V>? source, Codec<K> key, Codec<V> value) =>
            source is null ? null : KnownCollection(client, source, true) ?? new HostDictionary<K, V>(client, source, key, value, NeoCollectionContract.IReadOnlyDictionary);

        public static object? WriteDictionary<K, V>(NeoClient client, IDictionary<K, V>? source, Codec<K> key, Codec<V> value) =>
            source is null ? null : KnownCollection(client, source, false) ?? new HostDictionary<K, V>(client, source, key, value, NeoCollectionContract.IDictionary);
    }
}
