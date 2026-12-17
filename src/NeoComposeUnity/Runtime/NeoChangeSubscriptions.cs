// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Where a change originated: <see cref="Local"/> for writes made by this
    /// process (gameplay code, dialogue actions), <see cref="External"/> for
    /// content applied from outside the process (e.g. a live save session
    /// co-editor patching the running save).
    /// </summary>
    public enum NeoChangeSource
    {
        Local,
        External,
    }

    public interface INeoField
    {
        string Key
        {
            get;
        }
        Type ValueType
        {
            get;
        }
    }

    /// <summary>A generated field token. Only whole-object notifications need boxed reads.</summary>
    public abstract class NeoField : INeoField
    {
        private protected NeoField(string key)
        {
            Key = key;
        }

        public string Key
        {
            get;
        }
        public abstract Type ValueType
        {
            get;
        }
        internal abstract object? ReadBoxed(NeoGeneratedClassValue owner);
        internal abstract bool HasReader
        {
            get;
        }
        internal int Slot = -1;
        private string[]? keyList;
        internal string[] KeyList => keyList ??= new[] { Key };
    }

    public sealed class NeoField<T> : NeoField
    {
        public override Type ValueType => typeof(T);
        internal readonly Func<NeoGeneratedClassValue, T>? Read;
        internal readonly bool Localized;

        public NeoField(string key) : base(key)
        {
        }

        public NeoField(string key, Func<NeoGeneratedClassValue, T> read, bool localized = false) : base(key)
        {
            Read = read ?? throw new ArgumentNullException(nameof(read));
            Localized = localized;
        }

        internal override bool HasReader => Read is not null;
        internal override object? ReadBoxed(NeoGeneratedClassValue owner) => Read!(owner);
    }

    /// <summary>One ordered set per generated Fields class, shared across all instances.</summary>
    public sealed class NeoFieldSet
    {
        internal readonly NeoField[] Ordered;
        private Dictionary<string, NeoField>? byKey;
        private string[]? keys;

        public NeoFieldSet(params NeoField[] fields)
        {
            Ordered = fields;
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i] is not { HasReader: true, Slot: -1 })
                {
                    for (int j = 0; j < i; j++)
                        fields[j].Slot = -1;
                    throw new ArgumentException("Each field must have a reader and belong to only one set.", nameof(fields));
                }
                fields[i].Slot = i;
            }
        }

        // An inherited token must reach the class that declared it, including
        // when a derived token happens to have the same key and slot.
        public bool Contains(NeoField field)
        {
            if (field is null)
                throw new ArgumentNullException(nameof(field));
            return (uint)field.Slot < (uint)Ordered.Length && ReferenceEquals(Ordered[field.Slot], field);
        }

        internal Dictionary<string, NeoField> ByKey
        {
            get
            {
                if (byKey is null)
                {
                    var index = new Dictionary<string, NeoField>(Ordered.Length, StringComparer.Ordinal);
                    foreach (var token in Ordered)
                        index.Add(token.Key, token);
                    byKey = index;
                }
                return byKey;
            }
        }

        internal string[] Keys => keys ??= Array.ConvertAll(Ordered, static token => token.Key);
    }

    public sealed class NeoChangedArgs<TFields> : IReadOnlyDictionary<INeoField, object?>
    {
        private readonly IReadOnlyDictionary<INeoField, object?>? changes;
        private readonly INeoField? singleField;
        private readonly object? singleValue;
        public IReadOnlyDictionary<INeoField, object?> Changes => changes ?? this;
        public NeoChangeSource Source
        {
            get;
        }

        public NeoChangedArgs(
            IReadOnlyDictionary<INeoField, object?> changes,
            NeoChangeSource source)
        {
            this.changes = changes ?? throw new ArgumentNullException(nameof(changes));
            Source = source;
        }

        // A single-field notification is its own immutable dictionary. Callers
        // may retain it across later writes without retaining pooled storage.
        internal NeoChangedArgs(INeoField field, object? value, NeoChangeSource source)
        {
            singleField = field;
            singleValue = value;
            Source = source;
        }

        int IReadOnlyCollection<KeyValuePair<INeoField, object?>>.Count => changes?.Count ?? 1;
        object? IReadOnlyDictionary<INeoField, object?>.this[INeoField key] =>
            Changes.TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();
        bool IReadOnlyDictionary<INeoField, object?>.ContainsKey(INeoField key)
        {
            if (key is null)
                throw new ArgumentNullException(nameof(key));
            return changes?.ContainsKey(key) ?? Equals(key, singleField);
        }
        bool IReadOnlyDictionary<INeoField, object?>.TryGetValue(INeoField key, out object? value)
        {
            if (key is null)
                throw new ArgumentNullException(nameof(key));
            if (changes is not null)
                return changes.TryGetValue(key, out value);
            bool found = Equals(key, singleField);
            value = found ? singleValue : null;
            return found;
        }
        IEnumerable<INeoField> IReadOnlyDictionary<INeoField, object?>.Keys => EnumerateKeys();
        IEnumerable<object?> IReadOnlyDictionary<INeoField, object?>.Values => EnumerateValues();
        private IEnumerable<INeoField> EnumerateKeys()
        {
            if (changes is not null)
            {
                foreach (var key in changes.Keys)
                    yield return key;
            }
            else
                yield return singleField!;
        }
        private IEnumerable<object?> EnumerateValues()
        {
            if (changes is not null)
            {
                foreach (var value in changes.Values)
                    yield return value;
            }
            else
                yield return singleValue;
        }
        IEnumerator<KeyValuePair<INeoField, object?>> IEnumerable<KeyValuePair<INeoField, object?>>.GetEnumerator()
            => changes is not null ? changes.GetEnumerator() : SingleEntry().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
            => ((IEnumerable<KeyValuePair<INeoField, object?>>)this).GetEnumerator();
        private IEnumerable<KeyValuePair<INeoField, object?>> SingleEntry()
        {
            yield return new KeyValuePair<INeoField, object?>(singleField!, singleValue);
        }

        public bool Has<T>(NeoField<T> field)
        {
            return TryGetChange(field, out _);
        }

        public bool TryGet<T>(NeoField<T> field, out T value)
        {
            if (TryGetChange(field, out object? raw))
            {
                if (raw is null)
                {
                    value = default!;
                    return true;
                }
                if (raw is T typed)
                {
                    value = typed;
                    return true;
                }
            }
            value = default!;
            return false;
        }

        // Each generated class declares its own Fields tokens, so an
        // ancestor's token names the same member by its schema key.
        private bool TryGetChange(INeoField field, out object? value)
        {
            if (field is null)
                throw new ArgumentNullException(nameof(field));
            if (changes is null)
            {
                bool found = field.Key == singleField!.Key;
                value = found ? singleValue : null;
                return found;
            }
            if (changes.TryGetValue(field, out value))
                return true;
            foreach (var change in changes)
            {
                if (change.Key.Key == field.Key)
                {
                    value = change.Value;
                    return true;
                }
            }
            value = null;
            return false;
        }
    }

    internal sealed class NeoDisposableSubscription : IDisposable
    {
        private Action? dispose;

        public NeoDisposableSubscription(Action dispose)
        {
            this.dispose = dispose;
        }

        public void Dispose()
        {
            Action? callback = dispose;
            if (callback is null)
                return;
            dispose = null;
            callback();
        }
    }
}
