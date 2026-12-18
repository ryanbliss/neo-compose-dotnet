// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>
    /// A NeoScript <c>new C(...)</c> temporary that has not become rows yet.
    /// Its stored members live in plain slots laid out by a
    /// <see cref="NeoGeneratedTypesSupport.DetachedClassPlan"/>, so building,
    /// filling and reading a result object costs no store traffic.
    ///
    /// <para>The first time anything needs a row — its id, a write the slots
    /// cannot take, an assignment into a stored owner — the
    /// object materializes as one Session graph through the ordinary
    /// constructor staging path, together with every detached object it owns.
    /// From then on it forwards to that row: the evaluator swaps in the row's
    /// canonical record, and this dictionary view reads the live row.</para>
    /// </summary>
    internal sealed class NeoScriptObject : NeoDetachedValue, IDictionary<string, object?>, INeoValueReference
    {
        internal const byte DefaultSlot = 0;
        /// <summary>A default was read into the slot; materialization still leaves it to the class default.</summary>
        internal const byte DefaultReadSlot = 1;
        internal const byte WrittenSlot = 2;

        internal readonly NeoClient client;
        internal readonly NeoGeneratedTypesSupport.DetachedClassPlan plan;
        // A plan of up to InlineSlots slots keeps them in fields, so the
        // object is one allocation; a wider plan keeps them in an array.
        internal const int InlineSlots = 8;
        private object? slot0, slot1, slot2, slot3, slot4, slot5, slot6, slot7;
        private readonly object?[]? wideSlots;
        // Slot states as bitmasks, so a plan of up to 64 slots allocates no
        // state array; a wider plan keeps one byte per slot. A written slot
        // never returns to a default state.
        private ulong writtenSlots;
        private ulong defaultReadSlots;
        private readonly byte[]? wideStates;
        // Slots whose current array a read handed out, so its alias origin is recorded.
        private ulong exposedArraySlots;
        /// <summary>Registered with its tracker to seal its List slots' append buffers.</summary>
        internal bool listBuffersNoted;
        /// <summary>The detached object whose slot holds this one; it materializes through that root.</summary>
        internal NeoScriptObject? owner;
        internal NeoClient.FlatClone? flatClone;
        private string? attachedValueId;
        internal RuntimeSetReferences? setReferences;
        internal string? attachedId
        {
            get => attachedValueId;
            set
            {
                object previousKey = attachedValueId ?? (object)this;
                if (value is not null)
                {
                    NSGetterEvaluator.AttachTupleHandle(client, this, value);
                    client.Random.FindInstance(this, value);
                }
                attachedValueId = value;
                setReferences?.Retarget(previousKey, value ?? (object)this);
            }
        }
        // A getter result has an independent lifetime. Its graph may be read
        // and mutated by callers, but a stored owner must take a copy.
        internal bool sharedGetterResult;
        internal void ShareGetterResult()
        {
            NeoScriptObject root = Root();
            if (root.sharedGetterResult)
                return;
            // Mark each owned object once so every later field read and
            // assignment checks one flag, independent of graph depth.
            Stack<NeoScriptObject>? pending = null;
            NeoScriptObject current = root;
            while (true)
            {
                current.sharedGetterResult = true;
                for (int i = 0; i < current.SlotCount; i++)
                {
                    // The slot shapes that own children, as ReleaseDetachedSlot
                    // reads them; exact type tests skip the covariant
                    // interface check every scalar slot would pay.
                    object? value = current.Slot(i);
                    if (value is NeoScriptObject child)
                    {
                        if (!child.sharedGetterResult)
                            (pending ??= new()).Push(child);
                    }
                    else if (value is object?[] array)
                    {
                        PushUnshared(array, ref pending);
                    }
                    else if (value is List<object?> buffer)
                    {
                        PushUnshared(buffer, ref pending);
                    }
                }
                if (pending is null || pending.Count == 0)
                    break;
                current = pending.Pop();
            }
        }

        // The id a getter capture notes when it reads a field of this shared
        // graph, so a later write to it reaches the getter as a row write
        // would, while the graph stays in slots. Kept on the graph's root.
        // The getters that return the graph read it too, so a caller's write
        // leaves their next answer as it was.
        private string? sharedReadKey;
        private static long sharedReadKeys;

        internal NeoScriptObject Root()
        {
            NeoScriptObject root = this;
            while (root.owner is not null)
                root = root.owner;
            return root;
        }

        internal string SharedReadKey()
        {
            NeoScriptObject root = Root();
            return root.sharedReadKey ??= "neo.shared:" + ++sharedReadKeys;
        }

        /// <summary>Notes a getter's read of this shared result's fields.</summary>
        internal void NoteSharedRead() => client.NoteRowRead(SharedReadKey());

        /// <summary>Tells the getters that read this shared result that it changed.</summary>
        internal void NoteSharedChange()
        {
            if (Root().sharedReadKey is { } key)
                client.InvalidateGetterMemoForRow(key);
        }

        /// <summary>
        /// Once this shared root is rows, a write lands there and never
        /// reaches its read key. Its readers keep their answers and read the
        /// rows instead, as does a capture still running.
        /// </summary>
        internal void NoteSharedMaterialized(List<MemberValue> rows)
        {
            if (sharedReadKey is null)
                return;
            client.MoveGetterReaders(sharedReadKey, rows);
            if (!client.IsCapturingGetterReads)
                return;
            foreach (MemberValue row in rows)
                client.NoteRowRead(row.id);
        }

        private static void PushUnshared(IReadOnlyList<object?> entries, ref Stack<NeoScriptObject>? pending)
        {
            for (int j = 0; j < entries.Count; j++)
            {
                if (entries[j] is NeoScriptObject entry && !entry.sharedGetterResult)
                    (pending ??= new()).Push(entry);
            }
        }

        /// <summary>
        /// The P75 creation recipe of a declared construction, serialized onto
        /// the row at materialization; null for a schema-derived construction.
        /// </summary>
        internal object?[]? constructorArgs;
        internal ConstructorRecord? constructor;
        /// <summary>A declared constructor is still running, so a materialization may leave required members unset.</summary>
        internal bool constructing;
        /// <summary>The local list each List slot was stored from during construction, so a constructor argument the body stored records as that field's row.</summary>
        internal object?[]? storedLists;
        internal NeoTileGridLookupCache? privateCache;
        internal Vector3MemberValue? privatePosition;
        internal long privateRevision;
        internal readonly NeoScriptAllocationTracker tracker;
        internal readonly int trackerGeneration;
        /// <summary>A host caller explicitly holds this object, rather than only its owning graph.</summary>
        internal bool hasHostReference;
        /// <summary>A frame other than the one that built this graph holds it, such as a caller or a suspended generator.</summary>
        internal bool escaped;
        /// <summary>The generated C# view handed out for this object, so C# sees one identity.</summary>
        internal NeoGeneratedClassValue? view;
        /// <summary>
        /// A NeoCellPattern's offsets read from its slots, kept while its
        /// offsets slot holds the same array (<see cref="NeoCellPatternOffsets"/>).
        /// </summary>
        internal object? nativeValue;

        internal NeoScriptObject(
            NeoClient client,
            NeoGeneratedTypesSupport.DetachedClassPlan plan,
            NeoScriptAllocationTracker tracker)
        {
            this.client = client;
            this.plan = plan;
            if (plan.slots.Length > InlineSlots)
                wideSlots = new object?[plan.slots.Length];
            if (plan.slots.Length > 64)
                wideStates = new byte[plan.slots.Length];
            this.tracker = tracker;
            trackerGeneration = tracker.Generation;
        }

        // A host view already promises a Session identity. Only private
        // objects from this execution can acquire their first store on spawn.
        internal bool IsPrivateTo(NeoScriptAllocationTracker current) =>
            tracker == current && trackerGeneration == current.Generation && attachedId is null
            && view is null && !hasHostReference && !escaped && !constructing && !sharedGetterResult;

        internal int SlotCount => plan.slots.Length;

        /// <summary>Slot <paramref name="index"/>'s storage.</summary>
        internal ref object? Slot(int index)
        {
            if (wideSlots is not null)
                return ref wideSlots[index];
            switch (index)
            {
                case 0:
                    return ref slot0;
                case 1:
                    return ref slot1;
                case 2:
                    return ref slot2;
                case 3:
                    return ref slot3;
                case 4:
                    return ref slot4;
                case 5:
                    return ref slot5;
                case 6:
                    return ref slot6;
                case 7:
                    return ref slot7;
                default:
                    throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        internal byte State(int index)
        {
            if (wideStates is not null)
                return wideStates[index];
            ulong bit = 1UL << index;
            if ((writtenSlots & bit) != 0)
                return WrittenSlot;
            return (defaultReadSlots & bit) != 0 ? DefaultReadSlot : DefaultSlot;
        }

        /// <summary>
        /// Moves on every slot write and default read, so a getter result
        /// cached against a stamp is known stale once any slot may differ.
        /// </summary>
        internal int stamp;

        internal void MarkWritten(int index)
        {
            stamp++;
            if (wideStates is not null)
                wideStates[index] = WrittenSlot;
            else
                writtenSlots |= 1UL << index;
            if (sharedGetterResult)
                NoteSharedChange();
        }

        /// <summary>Takes <paramref name="source"/>'s slot states, for a copy of its slots.</summary>
        internal void CopySlotStates(NeoScriptObject source)
        {
            stamp++;
            writtenSlots = source.writtenSlots;
            defaultReadSlots = source.defaultReadSlots;
            if (wideStates is not null)
                Array.Copy(source.wideStates!, wideStates, wideStates.Length);
        }

        /// <summary>Marks the slot's current array handed out; false when it already was.</summary>
        internal bool MarkArrayExposed(int index)
        {
            if (index >= 64)
                return true;
            ulong bit = 1UL << index;
            if ((exposedArraySlots & bit) != 0)
                return false;
            exposedArraySlots |= bit;
            return true;
        }

        internal void ClearArrayExposed(int index)
        {
            if (index < 64)
                exposedArraySlots &= ~(1UL << index);
        }

        internal void MarkDefaultRead(int index)
        {
            stamp++;
            if (wideStates is not null)
                wideStates[index] = DefaultReadSlot;
            else
                defaultReadSlots |= 1UL << index;
        }

        public string? valueId => NSGetterEvaluator.AttachDetached(this, null);

        private Dictionary<string, string> Live()
        {
            string id = NSGetterEvaluator.AttachDetached(this, null);
            return client.TryGetValueOwnership(id, out NeoValueOwnership ownership)
                && client.TryGetValue(ownership, id, out ObjectMemberValue? row)
                && row!.value is not null
                    ? row.value
                    : new Dictionary<string, string>();
        }

        public object? this[string key]
        {
            get => Live()[key];
            set => throw new NotSupportedException();
        }

        public ICollection<string> Keys => Live().Keys;

        public ICollection<object?> Values
        {
            get
            {
                var result = new List<object?>();
                foreach (string id in Live().Values)
                    result.Add(id);
                return result;
            }
        }

        public int Count => Live().Count;

        public bool IsReadOnly => true;

        public bool ContainsKey(string key) => Live().ContainsKey(key);

        public bool TryGetValue(string key, out object? value)
        {
            bool found = Live().TryGetValue(key, out string? id);
            value = id;
            return found;
        }

        public bool Contains(KeyValuePair<string, object?> item) =>
            Live().TryGetValue(item.Key, out string? id) && Equals(id, item.Value);

        public void CopyTo(KeyValuePair<string, object?>[] array, int arrayIndex)
        {
            foreach (KeyValuePair<string, object?> pair in this)
                array[arrayIndex++] = pair;
        }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            foreach (KeyValuePair<string, string> pair in Live())
                yield return new KeyValuePair<string, object?>(pair.Key, pair.Value);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Add(string key, object? value) => throw new NotSupportedException();

        public void Add(KeyValuePair<string, object?> item) => throw new NotSupportedException();

        public bool Remove(string key) => throw new NotSupportedException();

        public bool Remove(KeyValuePair<string, object?> item) => throw new NotSupportedException();

        public void Clear() => throw new NotSupportedException();
    }
}
