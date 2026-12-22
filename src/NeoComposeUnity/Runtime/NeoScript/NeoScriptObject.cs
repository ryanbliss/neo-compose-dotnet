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
    internal sealed class NeoScriptObject : IDictionary<string, object?>, INeoValueReference
    {
        public static implicit operator NeoDetachedValue(NeoScriptObject value) => new(value);

        internal const byte DefaultSlot = 0;
        /// <summary>A default was read into the slot; materialization still leaves it to the class default.</summary>
        internal const byte DefaultReadSlot = 1;
        internal const byte WrittenSlot = 2;

        internal readonly NeoClient client;
        internal readonly NeoGeneratedTypesSupport.DetachedClassPlan plan;
        internal const int InlineSlots = 4;

        // A script identity can outlive placement. Its construction slots
        // cannot: after the transfer every access goes through the row.
        internal sealed class ConstructionSlots
        {
            internal object? slot0, slot1, slot2, slot3;
            internal object?[]? wideSlots;
            internal ulong writtenSlots, defaultReadSlots, exposedArraySlots;
            internal byte[]? wideStates;

            internal ConstructionSlots(int count)
            {
                if (count > 64)
                    wideStates = new byte[count];
            }
        }

        private object? storage;
        private ConstructionSlots? slots => storage as ConstructionSlots;

        internal void FinishPlacement()
        {
            if (slots is not { } state)
                return;
            storage = null;
            if (plan.spareSlots != null)
                return;
            state.slot0 = state.slot1 = state.slot2 = state.slot3 = null;
            state.writtenSlots = state.defaultReadSlots = state.exposedArraySlots = 0;
            if (state.wideSlots is { } values)
                Array.Clear(values, 0, values.Length);
            if (state.wideStates is { } flags)
                Array.Clear(flags, 0, flags.Length);
            plan.spareSlots = state;
        }

        /// <summary>Registered with its tracker to seal its List slots' append buffers.</summary>
        internal bool listBuffersNoted;
        /// <summary>The detached object whose slot holds this one; it materializes through that root.</summary>
        internal NeoScriptObject? owner;
        internal NeoClient.FlatClone? flatClone;
        private string? attachedValueId;
        // Declared constructors, shared getter results and host views have
        // extra state that ordinary locals and snapshots never use.
        private sealed class Extras
        {
            internal RuntimeSetReferences? setReferences;
            internal string? sharedReadKey;
            internal object?[]? storedLists;
            internal object?[]? constructorArgs;
            internal ConstructorRecord? constructor;
            internal NeoGeneratedClassValue? view;
            internal object? nativeValue;
        }
        private Extras? extras;

        internal RuntimeSetReferences? setReferences
        {
            get => extras?.setReferences;
            set
            {
                if (value != null || extras != null)
                    (extras ??= new()).setReferences = value;
            }
        }
        internal string? attachedId
        {
            get
            {
                if (attachedValueId == null && (storage as ObjectMemberValue)?.inlineFields is { pendingKey: { } key } packed
                    && ReferenceEquals(packed.pendingChild, this) && owner?.attachedId is { } parentId)
                {
                    if (client.pendingFields.TryGetValue(parentId, out var parent))
                        client.MaterializePrivate(parent, key);
                    if (attachedValueId == null)
                        throw new InvalidOperationException("The containing placement has been removed.");
                }
                return attachedValueId;
            }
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
        private string? sharedReadKey
        {
            get => extras?.sharedReadKey;
            set
            {
                if (value != null || extras != null)
                    (extras ??= new()).sharedReadKey = value;
            }
        }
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
            if (!client.TracksRowReads)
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
        internal object?[]? constructorArgs
        {
            get => extras?.constructorArgs;
            set
            {
                if (value != null || extras != null)
                    (extras ??= new()).constructorArgs = value;
            }
        }
        internal ConstructorRecord? constructor
        {
            get => extras?.constructor;
            set
            {
                if (value != null || extras != null)
                    (extras ??= new()).constructor = value;
            }
        }
        /// <summary>A declared constructor is still running, so a materialization may leave required members unset.</summary>
        internal bool constructing;
        /// <summary>The local list each List slot was stored from during construction, so a constructor argument the body stored records as that field's row.</summary>
        internal object?[]? storedLists
        {
            get => extras?.storedLists;
            set
            {
                if (value != null || extras != null)
                    (extras ??= new()).storedLists = value;
            }
        }
        // Hold the row, never a reusable buffer after its owner leaves Save.
        internal ObjectMemberValue? PlacementRow
        {
            set => storage = value;
        }
        // A pending child retains its parent's row only to request its id.
        // The position, grid and revision belong exclusively to the parent.
        internal NeoGeneratedTypesSupport.InlinePlacement? privatePlacement =>
            attachedValueId == null ? null : (storage as ObjectMemberValue)?.inlineFields;
        // The client drops the row from pendingFields on materialization,
        // replacement or removal. Unrelated commits leave its position intact.
        internal bool HasCurrentPlacement(NeoClient reader) =>
            ReferenceEquals(client, reader) && reader.CanReadPrivatePlacement && storage is ObjectMemberValue { inlineFields: { } fields } root
            && attachedValueId == root.id && (fields.Revision == reader.NodeRevision
                || reader.pendingFields.TryGetValue(root.id, out var current) && ReferenceEquals(current, root));
        internal readonly NeoScriptAllocationTracker tracker;
        internal readonly int trackerGeneration;
        /// <summary>A host caller explicitly holds this object, rather than only its owning graph.</summary>
        internal bool hasHostReference;
        /// <summary>A frame other than the one that built this graph holds it, such as a caller or a suspended generator.</summary>
        internal bool escaped;
        /// <summary>The generated C# view handed out for this object, so C# sees one identity.</summary>
        internal NeoGeneratedClassValue? view
        {
            get => extras?.view;
            set
            {
                if (value != null || extras != null)
                    (extras ??= new()).view = value;
            }
        }
        /// <summary>
        /// A NeoCellPattern's offsets read from its slots, kept while its
        /// offsets slot holds the same array (<see cref="NeoCellPatternOffsets"/>).
        /// </summary>
        internal object? nativeValue
        {
            get => extras?.nativeValue;
            set
            {
                if (value != null || extras != null)
                    (extras ??= new()).nativeValue = value;
            }
        }

        internal NeoScriptObject(
            NeoClient client,
            NeoGeneratedTypesSupport.DetachedClassPlan plan,
            NeoScriptAllocationTracker tracker)
        {
            this.client = client;
            this.plan = plan;
            if (plan.slots.Length != 0)
            {
                storage = plan.spareSlots ?? new ConstructionSlots(plan.slots.Length);
                plan.spareSlots = null;
            }
            this.tracker = tracker;
            trackerGeneration = tracker.Generation;
        }

        // A host view already promises a Session identity. Only private
        // objects from this execution can acquire their first store on spawn.
        internal bool IsPrivateTo(NeoScriptAllocationTracker current) =>
            tracker == current && trackerGeneration == current.Generation && attachedId is null
            && view is null && !hasHostReference && !escaped && !constructing && !sharedGetterResult;

        internal int SlotCount => plan.slots.Length;

        // Untouched fields have no value to adopt or copy. In particular,
        // asking for a ref to a far slot would allocate its backing array.
        internal int NextActiveSlot(int start)
        {
            if (start >= SlotCount)
                return SlotCount;
            if (slots!.wideStates is { } states)
            {
                while (start < states.Length && states[start] == DefaultSlot)
                    start++;
                return start;
            }
            var bits = (slots.writtenSlots | slots.defaultReadSlots) >> start;
            if (bits == 0)
                return SlotCount;
#if NET10_0_OR_GREATER
            return start+System.Numerics.BitOperations.TrailingZeroCount(bits);
#else
            while ((bits & 1) == 0)
            {
                start++;
                bits >>= 1;
            }
            return start;
#endif
        }

        /// <summary>Slot <paramref name="index"/>'s storage.</summary>
        internal ref object? Slot(int index)
        {
            if (index >= InlineSlots && index < SlotCount)
            {
                slots!.wideSlots ??= new object?[SlotCount - InlineSlots];
                return ref slots!.wideSlots[index - InlineSlots];
            }
            switch (index)
            {
                case 0:
                    return ref slots!.slot0;
                case 1:
                    return ref slots!.slot1;
                case 2:
                    return ref slots!.slot2;
                case 3:
                    return ref slots!.slot3;
                default:
                    throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        internal byte State(int index)
        {
            if (slots!.wideStates is not null)
                return slots!.wideStates[index];
            ulong bit = 1UL << index;
            if ((slots!.writtenSlots & bit) != 0)
                return WrittenSlot;
            return (slots!.defaultReadSlots & bit) != 0 ? DefaultReadSlot : DefaultSlot;
        }

        /// <summary>
        /// Moves on every slot write and default read, so a getter result
        /// cached against a stamp is known stale once any slot may differ.
        /// </summary>
        internal int stamp;

        internal void MarkWritten(int index)
        {
            MarkInitialized(index);
            if (sharedGetterResult)
                NoteSharedChange();
        }

        internal void MarkInitialized(int index)
        {
            stamp++;
            if (slots!.wideStates is not null)
                slots!.wideStates[index] = WrittenSlot;
            else
                slots!.writtenSlots |= 1UL << index;
        }

        /// <summary>Takes <paramref name="source"/>'s slot states, for a copy of its slots.</summary>
        internal void CopySlotStates(NeoScriptObject source)
        {
            stamp++;
            if (SlotCount == 0)
                return;
            slots!.writtenSlots = source.slots!.writtenSlots;
            slots!.defaultReadSlots = source.slots!.defaultReadSlots;
            if (slots!.wideStates is not null)
                Array.Copy(source.slots!.wideStates!, slots!.wideStates, slots!.wideStates.Length);
        }

        /// <summary>Marks the slot's current array handed out; false when it already was.</summary>
        internal bool MarkArrayExposed(int index)
        {
            if (index >= 64)
                return true;
            ulong bit = 1UL << index;
            if ((slots!.exposedArraySlots & bit) != 0)
                return false;
            slots!.exposedArraySlots |= bit;
            return true;
        }

        /// <summary>Whether a read may have handed out the slot's current array.</summary>
        internal bool IsArrayExposed(int index) =>
            index >= 64 || (slots!.exposedArraySlots & (1UL << index)) != 0;

        internal void ClearArrayExposed(int index)
        {
            if (index < 64)
                slots!.exposedArraySlots &= ~(1UL << index);
        }

        internal void MarkDefaultRead(int index)
        {
            stamp++;
            if (slots!.wideStates is not null)
                slots!.wideStates[index] = DefaultReadSlot;
            else
                slots!.defaultReadSlots |= 1UL << index;
        }

        public string? valueId => NSGetterEvaluator.AttachDetached(this, null);

        private ObjectMemberValue? LiveRow()
        {
            string id = NSGetterEvaluator.AttachDetached(this, null);
            return client.TryGetValueOwnership(id, out NeoValueOwnership ownership)
                && client.TryGetValue(ownership, id, out ObjectMemberValue? row) ? row : null;
        }

        private Dictionary<string, string> Live() => LiveRow()?.value ?? new();

        public object? this[string key]
        {
            get => LiveRow()?.StoredFieldId(key) ?? throw new KeyNotFoundException(key);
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

        public bool ContainsKey(string key) => LiveRow()?.HasField(key) == true;

        public bool TryGetValue(string key, out object? value)
        {
            value = LiveRow()?.StoredFieldId(key);
            return value is not null;
        }

        public bool Contains(KeyValuePair<string, object?> item) =>
            TryGetValue(item.Key, out var id) && Equals(id, item.Value);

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
