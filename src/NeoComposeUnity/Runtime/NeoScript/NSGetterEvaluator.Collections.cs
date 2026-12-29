// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Runtime.CompilerServices;
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript.Ordering;
using NeoCompose.Runtime.NeoScript.Hashing;
using NeoCompose.Runtime.NeoScript.Numerics;

namespace NeoCompose.Runtime.NeoScript
{
    public static partial class NSGetterEvaluator
    {
        private static readonly ConditionalWeakTable<object?[], RuntimeSet> runtimeSets = new();

        internal sealed class RuntimeListIdentity
        {
            internal SequenceTag sequenceTag;
            internal readonly object?[] origin;
            internal object?[] current;
            internal LocalList? growing;
            internal object?[] Snapshot() => growing?.Snapshot() ?? current;
            internal bool captured;
            internal RowReference? reference;
            internal object? referenceIndex;

            internal RuntimeListIdentity(object?[] origin)
            {
                this.origin = origin;
                current = origin;
            }
        }

        private static readonly ConditionalWeakTable<object?[], RuntimeListIdentity> runtimeLists = new();

        internal static bool IsDetachedCollectionAlias(object? value) =>
            value is NeoObjectRecord view ? view.detachedTo is not null
            : value is not null && (NeoGeneratedTypesSupport.HashCollectionOrigin(value) is not null
                || detachedCollectionAliases.Find(value) is not null);

        /// <summary>Whether a stored dictionary's view outlived its slot's contents.</summary>
        internal static bool IsReleasedDictionary(object? value) => value is NeoObjectRecord { detachedTo: not null };

        internal static void ForgetEnumOptions() => Array.Clear(optionsById, 0, optionsById.Length);

        // Every expression's value passes through here, and most are not
        // collections: a primitive leaves on the inlined test.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static object? RuntimeCollection(object? value, Context ctx) =>
            value is null or string or double or bool ? value : RuntimeCollectionOf(value, ctx);

        /// <summary>
        /// Whether a local set aliases no row and no other set, with no held
        /// write to settle: it is then its own runtime collection, has no
        /// value id, and reading it commits nothing.
        /// </summary>
        internal static bool IsPlainLocalSet(RuntimeSet set, Context ctx) =>
            !ctx.client.HoldsScriptAliases
            && !IsDetachedCollectionAlias(set)
            && ctx.CollectionRowReference(set) is null;

        private static object? RuntimeCollectionOf(object value, Context ctx)
        {
            // A list, the usual collection, is none of the types tested
            // below, and its exact type is one compare.
            if (value.GetType() == typeof(object[]))
                return ResolveRuntimeCollection(value, (object?[])value, ctx);
            // A class value only settles a held write, and a stored
            // dictionary's view knows the local it was let go to. Its type is
            // one compare, where an array test is a call.
            if (value is NeoObjectRecord or NeoScriptObject)
            {
                if (value is NeoObjectRecord { detachedTo: { } local })
                    return RuntimeCollectionOf(local, ctx);
                NeoClient holder = ctx.client;
                if (holder.HoldsScriptAliases)
                {
                    holder.CommitRemovedScriptAlias(value, ctx);
                    holder.CommitScriptAttachment(value);
                    // The write just settled can have let this view go.
                    if (value is NeoObjectRecord { detachedTo: { } released })
                        return RuntimeCollectionOf(released, ctx);
                }
                return value;
            }
            if (value is RuntimeSet plainSet && IsPlainLocalSet(plainSet, ctx))
                return plainSet;
            // A tuple or a vector payload is no collection either.
            if (value is RuntimeTuple || IsVectorPayload(value) || value is ValueType)
                return value;
            object?[]? array = AsList(value);
            // The concrete types first: an interface test is the slow one.
            if (array is null && value is not (NeoObjectRecord or NeoScriptObject or RuntimeSet or RuntimeDictionary or IDictionary<string, object?>))
            {
                // A box keeps its own copy of a collection a held write
                // removed, once that write publishes.
                if (value is NeoBox { Payload: { } contents } && ctx.client.HoldsScriptAliases)
                    ctx.client.CommitRemovedScriptAlias(contents, ctx);
                return value;
            }
            return ResolveRuntimeCollection(value, array, ctx);
        }

        /// <summary>
        /// <see cref="RuntimeCollectionOf"/> for a value that may be a
        /// collection: <paramref name="array"/> is its <see cref="AsList"/>.
        /// </summary>
        private static object? ResolveRuntimeCollection(object value, object?[]? array, Context ctx)
        {
            if (NeoGeneratedTypesSupport.HashCollectionOrigin(value) is { } slot)
                return ReadDetachedCollectionAlias(slot, ctx);
            if (detachedCollectionAliases.Find(value) is { } original)
            {
                value = original;
                array = value as object?[];
            }
            NeoClient client = ctx.client;
            if (client.HoldsScriptAliases)
            {
                client.CommitRemovedScriptAlias(value, ctx);
                client.CommitScriptAttachment(value);
                if (detachedCollectionAliases.Find(value) is { } released)
                {
                    value = released;
                    array = value as object?[];
                }
            }
            if (value is RuntimeSet && FindRowReference(value, ctx) is { } setReference
                && client.ReadValue(setReference.ownership, setReference.valueId, ref setReference.node) is ArrayMemberValue setRow
                && ReferenceEquals(FindRowReference(value, ctx), setReference))
            {
                // Keep a local set's identity when another local captures it.
                // Row publication refreshes its entries; reading the row above
                // also publishes any pending write before Count/Contains reads.
                if (assignedCollections.TryGetValue(value, out var index) && ReferenceEquals(index, ctx.rowReverseIndex))
                    return value;
                return TrackAndUnwrap(setRow, ctx, setReference.ownership, setReference.member, setReference.node);
            }
            if (array is null)
                return value;
            if (runtimeSets.Find(array) is { } set)
                return set;
            // Finding a released slot's origin joins the array to the list its aliases kept.
            if (client.ReleasedDetachedLists)
                ctx.ArrayDetachedOrigin(array);
            if (runtimeLists.Find(array) is not { } list)
                return array;
            if (ReferenceEquals(list.referenceIndex, ctx.rowReverseIndex) && list.reference is { } reference
                && client.ReadValue(reference.ownership, reference.valueId, ref reference.node) is ArrayMemberValue { value: not null } row
                // Reading may commit a replacement that detaches this alias.
                && ReferenceEquals(list.reference, reference)
                && ReferenceEquals(list.referenceIndex, ctx.rowReverseIndex))
                return ReadAssignedList(list, row, reference, ctx);
            return list.Snapshot();
        }

        // Insertion traverses a local list's live snapshot without publishing its
        // pending row. Published identities are resolved by the normal import path.
        internal static object? CurrentInsertionList(object? value) =>
            value is object?[] array && runtimeLists.Find(array) is { } identity
                ? identity.Snapshot()
                : value;

        private static object? ReadAssignedList(RuntimeListIdentity identity, ArrayMemberValue row, RowReference reference, Context ctx)
        {
            object? current = TrackAndUnwrap(row, ctx, reference.ownership, reference.member, reference.node);
            if (current is object?[] array && !ReferenceEquals(identity.current, array))
            {
                identity.current = array;
                runtimeLists.AddOrUpdate(array, identity);
            }
            return current;
        }

        // Field handles copy into another field. Only an unowned local list
        // can bind its identity to the destination. Class aliases use the existing
        // retained-class path; tuple and generic entries still copy.
        internal static RuntimeListIdentity? AssignedListIdentity(object? value, ListMember member, Context ctx,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? targetEnv = null)
        {
            if (!ctx.client.TryGetMember(member.entryMemberId, out Member? entry))
                return null;
            // The entry reads through the list row's environment: the
            // target's, or else the one the list member was read in.
            if (entry is GenericMember)
            {
                entry = NeoGenericResolution.SubstituteEntryMember(
                    ctx.client,
                    entry,
                    NeoGenericResolution.SlotRowEnv(ctx.client, member, targetEnv ?? member.ownerEnvironment, null));
            }
            if (entry is TupleMember or GenericMember
                || value is not object?[] array
                || (FindRowReference(array, ctx) is { } reference
                    && ctx.allocationTracker.LocalSelections?.IsPublicationLocal(array, reference) != true)
                || ctx.ArrayDetachedOrigin(array) is not null)
                return null;
            return runtimeLists.Find(array) is { } identity && identity.captured ? identity : null;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> assignedCollections = new();
        private static readonly ConditionalWeakTable<object, object> detachedCollectionAliases = new();

        internal static bool IsUnboundMutableCollection(object? value, Context ctx) =>
            value is RuntimeSet or RuntimeDictionary or Dictionary<string, object?> && FindRowReference(value, ctx) is null;

        /// <param name="entryReplacement">The row about to replace a collection entry's; null for a field's or static's.</param>
        internal static void PrepareAssignedCollectionAlias(
            NeoWritePlan plan, Context ctx, NeoValueOwnership ownership,
            string valueId, Member member, object? assigned,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? targetEnv = null, MemberValue? entryReplacement = null)
        {
            if (member is not (ListMember or DictionaryMember))
                return;
            ctx.client.ForgetCopiedCollection(ownership, valueId);
            // A slot that took a collection another slot let go of leaves it to
            // the locals that named it first.
            bool taken = ctx.client.ForgetRetainedRoot(plan, valueId);
            bool retain = entryReplacement is not null || taken || ctx.client.HeldByReleasedRoot(valueId, ownership);
            if (member is ListMember list and not SetMember)
            {
                if (retain)
                    RetainOwnedAliases(plan, ctx, ownership, valueId, member, null, entryReplacement);
                PrepareAssignedListAlias(plan, ctx, ownership, valueId, list, assigned, targetEnv);
                return;
            }
            object? incoming = IsUnboundMutableCollection(assigned, ctx) ? assigned : null;
            var aliases = new List<object>();
            ctx.rowAliases.GetInto(ownership, valueId, aliases);
            object? outgoing = null;
            RowReference? outgoingReference = null;
            foreach (object alias in aliases)
            {
                if (ReferenceEquals(alias, incoming)
                    || FindRowReference(alias, ctx) is not { } reference
                    || reference.valueId != valueId || reference.ownership != ownership)
                    continue;
                outgoingReference = reference;
                if (assignedCollections.TryGetValue(alias, out var index) && ReferenceEquals(index, ctx.rowReverseIndex))
                {
                    outgoing = alias;
                    break;
                }
            }
            bool called = ctx.client.HasCollectionCall(ownership, valueId);
            if (called)
                outgoingReference ??= new RowReference(valueId, ownership, null, member);
            // A locally assigned set or map already detaches to a snapshot below.
            // Only a stored handle needs a released row of its own.
            if (retain && outgoing is null)
                RetainOwnedAliases(plan, ctx, ownership, valueId, member, null, entryReplacement);
            if (outgoingReference is { } previous && (outgoing is not null || !retain)
                && ctx.client.ReadValue(ownership, valueId, ref previous.node) is { } previousRow
                && previousRow is ArrayMemberValue { value: not null } or ObjectMemberValue { value: not null })
            {
                // The local keeps its entries, as a replaced list's local does (neo-compose#3244).
                object snapshot = CopiedCollectionContents(TrackAndUnwrap(previousRow, ctx, ownership, member, previous.node)!, ctx, shallow: true);
                // Stored handles alone have no local to refill, so the copy is theirs.
                bool refill = outgoing is not null;
                outgoing ??= snapshot is object?[] stored ? StoredSetCopy(stored, previousRow, (SetMember)member, ownership, ctx) : snapshot;
                SequenceType(outgoing, ctx.client, previous.HeldType(ctx.client));
                void Detach()
                {
                    foreach (object alias in aliases)
                    {
                        if (alias is not (RuntimeSet or object?[] or IDictionary<string, object?>)
                            || FindRowReference(alias, ctx) is not { } reference
                            || reference.valueId != valueId || reference.ownership != ownership)
                            continue;
                        ctx.rowAliases.Remove(alias, reference);
                        RemoveRowReference(ctx, alias);
                        if (alias is NeoObjectRecord view)
                            view.detachedTo = outgoing;
                        else if (!ReferenceEquals(alias, outgoing))
                            detachedCollectionAliases.AddOrUpdate(alias, outgoing);
                    }
                    // Mark the canonical local too: evaluating a captured alias
                    // normalizes it before a later write checks its provenance.
                    detachedCollectionAliases.AddOrUpdate(outgoing, outgoing);
                    assignedCollections.Remove(outgoing);
                    InvalidateCachedCollection(valueId, ownership, ctx);
                    if (called)
                        ctx.client.KeepCalledCollection(ownership, valueId, outgoing);
                    if (!refill)
                    {
                        NoteCollectionAlias();
                        return;
                    }
                    if (outgoing is IDictionary<string, object?> dictionary
                        && snapshot is IDictionary<string, object?> values)
                    {
                        dictionary.Clear();
                        if (values is RuntimeDictionary typed && dictionary is RuntimeDictionary local)
                            typed.CopyEntriesTo(local);
                        else
                            foreach (var pair in values)
                                dictionary.Add(pair.Key, pair.Value);
                        KeepDerived(dictionary, null, values: true);
                    }
                    else if (outgoing is RuntimeSet set && snapshot is object?[] entries)
                    {
                        set.Clear();
                        foreach (object? entry in entries)
                            set.Add(RuntimeSetKey(entry, set, ctx), entry);
                    }
                    NoteCollectionAlias();
                }
                // An entry's incoming row is already validated, so its local
                // lets go when the write is held, as a retained alias does.
                if (entryReplacement is not null && plan.HeldBy is { } batch)
                    batch.AfterCommit(Detach);
                else
                {
                    foreach (object alias in aliases)
                        plan.HeldBy?.TrackAttachment(alias);
                    plan.AfterCommit(Detach);
                }
            }
            if (incoming is null)
                return;
            plan.HeldBy?.TrackAttachment(incoming);
            plan.AfterCommit(() =>
            {
                var reference = new RowReference(valueId, ownership, null, member);
                if (ctx.client.ReadValue(ownership, valueId, ref reference.node) is not { } row)
                    return;
                assignedCollections.AddOrUpdate(incoming, ctx.rowReverseIndex);
                SetRowReference(ctx, incoming, reference);
                PatchCachedShape(row, incoming, ctx);
                NoteCollectionAlias();
            });
        }

        // An assigned local list follows its destination until that field is
        // reassigned. Register its identity, not its value-shaped CLR arrays,
        // so row cache refreshes cannot replace their entries with storage ids.
        internal static void PrepareAssignedListAlias(
            NeoWritePlan plan, Context ctx, NeoValueOwnership ownership,
            string valueId, ListMember member, object? assigned,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? targetEnv = null)
        {
            RuntimeListIdentity? incoming = AssignedListIdentity(assigned, member, ctx, targetEnv);
            DetachListAliases(plan, ctx, ownership, valueId, member, incoming);
            if (incoming is not null)
            {
                plan.HeldBy?.TrackAttachment(incoming.origin);
                if (ctx.allocationTracker.LocalSelections?.Find(incoming.origin) is { } incomingSelection)
                    (plan.LocalSelections ??= new LocalCollectionSelections.Publication(plan))
                        .Transition(incomingSelection, valueId, ownership, null);
                plan.AfterCommit(() =>
                {
                    var reference = new RowReference(valueId, ownership, null, member);
                    if (ctx.client.ReadValue(ownership, valueId, ref reference.node) is ArrayMemberValue row)
                    {
                        reference = new RowReference(valueId, ownership, row.classId, member);
                        incoming.growing = null;
                        SetRowReference(ctx, incoming, reference);
                        InvalidateCachedCollection(valueId, ownership, ctx);
                        ReadAssignedList(incoming, row, reference, ctx);
                        NoteCollectionAlias();
                    }
                });
            }
        }

        // The aliases of a replaced list keep its contents as one local list,
        // which they go on sharing.
        private static void DetachListAliases(
            NeoWritePlan plan, Context ctx, NeoValueOwnership ownership,
            string valueId, ListMember member, RuntimeListIdentity? incoming)
        {
            var aliases = new List<object>();
            ctx.rowAliases.GetInto(ownership, valueId, aliases);
            RuntimeListIdentity? kept = null;
            for (int i = aliases.Count - 1; i >= 0; i--)
            {
                RuntimeListIdentity? identity = aliases[i] as RuntimeListIdentity
                    ?? (aliases[i] is object?[] array ? runtimeLists.GetValue(array, origin => new RuntimeListIdentity(origin)) : null);
                if (identity is null || ReferenceEquals(identity, incoming))
                    aliases.RemoveAt(i);
                else
                    kept ??= identity;
            }
            bool called = ctx.client.HasCollectionCall(ownership, valueId);
            if (kept is null && !called)
                return;
            var reference = new RowReference(valueId, ownership, null, member);
            if (ctx.client.ReadValue(ownership, valueId, ref reference.node) is not ArrayMemberValue { value: not null } row)
                return;
            // The local keeps its entries: a held inner list stays the one
            // its own handles name, which keeps its contents when released.
            object snapshot = CopiedCollectionContents(TrackAndUnwrap(row, ctx, ownership, member, reference.node)!, ctx, shallow: true);
            kept ??= new RuntimeListIdentity((object?[])snapshot);
            var selection = ctx.allocationTracker.LocalSelections?.Find(kept.origin);
            if (selection is not null)
                (plan.LocalSelections ??= new LocalCollectionSelections.Publication(plan))
                    .Transition(selection, null, NeoValueOwnership.Session, snapshot);
            plan.AfterCommit(() =>
            {
                // A script names the list, so assigning it back binds it again.
                kept.captured = true;
                SequenceType(kept, ctx.client, reference.HeldType(ctx.client));
                if (called)
                    ctx.client.KeepCalledCollection(ownership, valueId, kept.origin);
                foreach (object alias in aliases)
                {
                    // The commit can have evicted the alias already.
                    if (ctx.TryRowReference(alias, out var held))
                    {
                        if (held.valueId != valueId || held.ownership != ownership)
                            continue;
                        ctx.rowAliases.Remove(alias, held);
                        RemoveRowReference(ctx, alias);
                    }
                    if (alias is RuntimeListIdentity identity)
                    {
                        runtimeLists.AddOrUpdate(identity.origin, kept);
                        runtimeLists.AddOrUpdate(identity.current, kept);
                    }
                    else
                        runtimeLists.AddOrUpdate((object?[])alias, kept);
                }
                InvalidateCachedCollection(valueId, ownership, ctx);
                if (selection is null)
                {
                    runtimeLists.AddOrUpdate(kept.origin, kept);
                    ReplaceRuntimeList(kept.origin, snapshot);
                }
                NoteCollectionAlias();
            });
        }

        private static RuntimeSet StoredSetCopy(object?[] entries, MemberValue row, SetMember member, NeoValueOwnership ownership, Context ctx)
        {
            Member entryMember = ctx.client.TryResolveCollectionEntryMember(member, row)
                ?? throw new NSGetterRuntimeError($"Set member '{member.name}' has no entry member.");
            var equality = StoredEquality(row, CollectionKeyBinding(entryMember, ctx.client), ownership, ctx);
            var table = new NeoHashTable<object?, object?>(equality, NeoHashTableKind.Set, entries.Length);
            foreach (object? entry in entries)
                table.Add(entry, entry, NeoInsertBehavior.None);
            return KeepDerived(new RuntimeSet(table, equality), entryMember, true);
        }

        internal static void BindInsertedCollection(object value, Member member, string id, NeoValueOwnership ownership, Context ctx)
        {
            if (!ctx.client.TryGetValue(ownership, id, out MemberValue? row))
                return;
            var reference = new RowReference(id, ownership, row.classId, member);
            SetRowReference(ctx, value, reference);
            if (value is RuntimeSet or RuntimeDictionary or Dictionary<string, object?>)
            {
                assignedCollections.AddOrUpdate(value, ctx.rowReverseIndex);
                PatchCachedShape(row, value, ctx);
            }
            if (value is object?[] array)
            {
                RuntimeListIdentity identity = runtimeLists.GetValue(array, source => new RuntimeListIdentity(source));
                identity.growing = null;
                SetRowReference(ctx, identity, reference);
            }
            NoteCollectionAlias();
        }

        internal static void InstallLocalSelectionBinding(object value, object? snapshot, Member member,
            string id, NeoValueOwnership ownership, Context ctx)
        {
            if (value is object?[] array && runtimeLists.Find(array) is { } identity)
            {
                if (identity.reference is { } previous && ReferenceEquals(identity.referenceIndex, ctx.rowReverseIndex))
                    ctx.rowAliases.DetachRuntimeList(ctx, previous.ownership, previous.valueId, identity);
                if (snapshot is not null)
                    ReplaceRuntimeList(value, snapshot);
                identity.growing = null;
                SetRowReference(ctx, identity, new RowReference(id, ownership, null, member));
            }
            else
                SetRowReference(ctx, value, new RowReference(id, ownership, null, member));
            NoteCollectionAlias();
        }

        /// <summary>
        /// Whether <paramref name="list"/> is an empty array from C#. The process
        /// shares one per element type, so it never becomes a script's own list. A
        /// script's empty list is a new <c>object[]</c>.
        /// </summary>
        private static bool IsHostEmptyArray(object?[] list) =>
            list.Length == 0
            && (ReferenceEquals(list, Array.Empty<object?>()) || list.GetType() != typeof(object[]));

        internal static void CaptureRuntimeList(object?[] list, Context? ctx = null)
        {
            if (IsHostEmptyArray(list))
                return;
            RuntimeListIdentity identity = runtimeLists.GetValue(list, array => new RuntimeListIdentity(array));
            identity.captured = true;
            if (ctx is not null && ctx.CollectionRowReference(list) is { } reference)
            {
                // Only RemoveRowReference and SetRowReference change an
                // identity's entry, and both keep these fields in step, so an
                // identity that names this reference in this index is indexed
                // already. Re-adding it would only churn the weak table.
                if (ReferenceEquals(identity.reference, reference)
                    && ReferenceEquals(identity.referenceIndex, ctx.rowReverseIndex))
                    PreserveIdentityHash(ctx, identity, reference.valueId);
                else
                    SetRowReference(ctx, identity, reference);
            }
        }

        /// <summary>The local list a replaced slot's aliases go on sharing.</summary>
        internal static RuntimeListIdentity ReleasedRuntimeList(object?[] entries)
        {
            var identity = new RuntimeListIdentity(entries) { captured = true };
            JoinRuntimeList(entries, identity);
            return identity;
        }

        internal static void JoinRuntimeList(object?[] entries, RuntimeListIdentity identity) =>
            runtimeLists.AddOrUpdate(entries, identity);

        internal static void AdvanceRuntimeList(object?[] previous, LocalList growing)
        {
            if (runtimeLists.Find(previous) is not { } identity)
                return;
            identity.growing = growing;
            growing.IdentityOrigin = identity.origin;
        }

        internal static void LinkRuntimeListSnapshot(object?[] origin, object?[] snapshot)
        {
            RuntimeListIdentity identity = runtimeLists.GetValue(origin, array => new RuntimeListIdentity(array));
            identity.current = snapshot;
            runtimeLists.AddOrUpdate(snapshot, identity);
        }

        internal static bool TryGrowRuntimeList(object? value, object? entry, Context ctx)
        {
            if (value is not object?[] array
                || runtimeLists.Find(array) is not { } identity
                || identity.growing is not { } growing)
                return false;
            ctx.allocationTracker.ActiveGeneratorRetention?.Mutation(growing, entry);
            if (growing.Read)
                InvalidateEnumeration(growing.Snapshot());
            growing.Add(entry);
            return true;
        }

        internal static void SetRuntimeListEntry(object?[] list, int index, object? entry) =>
            runtimeLists.Find(list)?.growing?.SetEntry(list, index, entry);

        internal static void CommitRuntimeListSnapshot(object?[] snapshot)
        {
            if (runtimeLists.Find(snapshot) is { } identity)
                identity.growing?.AcceptSnapshot(snapshot);
        }

        internal static void ReplaceRuntimeList(object? previous, object? next)
        {
            if (previous is not object?[] before || next is not object?[] after)
                return;
            if (runtimeLists.Find(before) is not { } identity)
                return;
            identity.growing = null;
            identity.current = after;
            runtimeLists.AddOrUpdate(after, identity);
        }

        internal static RuntimeSet MakeRuntimeSet(object?[] source, bool reference, bool enumEntries, Context ctx, bool cache = true, bool decimalEntries = false)
        {
            var sets = runtimeSets;
            if (cache && sets.Find(source) is { } existing)
                return existing;
            var set = new RuntimeSet(source, reference, enumEntries, decimalEntries,
                reference ? EqualityComparer<object?>.Default : new JsValueComparer(ctx));
            var cursor = new CollectionCursor(source, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    object? entry = cursor.ResolveEntry(ctx);
                    object? key = RuntimeSetKey(entry, set, ctx);
                    set.Add(key, enumEntries ? key : entry);
                }
                KeepDerived(set, CollectionEntryMember(source, ctx), false);
                if (orderedResults.Find(source) is { } ordering)
                    orderedResults.Add(set, ordering);
                if (cache)
                    sets.Add(source, set);
                return set;
            }
            catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
            finally
            {
                cursor.Dispose();
            }
        }

        internal static object? DeclaredRuntimeSet(object? value, TypeInfo type, Context ctx)
        {
            if (type.type != MemberKind.Lookup || value is not object?[] array || FindRowReference(value, ctx) is not null)
                return RuntimeCollection(value, ctx);
            TypeInfo? entryType = type switch
            {
                LookupTypeInfo lookup => lookup.entryTypeInfo,
                FunctionArgumentTypeInfo argument => argument.entryTypeInfo,
                _ => null
            };
            if (entryType is null)
                return value;
            MemberKind entry = entryType.type;
            return MakeRuntimeSet(array, entry is MemberKind.Class or MemberKind.Interface or MemberKind.List or MemberKind.Dictionary or MemberKind.Lookup,
                entry is MemberKind.Enum or MemberKind.DialogueLookup, ctx, decimalEntries: entry == MemberKind.Decimal);
        }

        internal static object? RuntimeSetKey(object? value, RuntimeSet set, Context ctx)
        {
            if (set.Equality is not null)
                return ResolveValueIfId(value, ctx);
            if (set.EnumEntries && value is object?[] { Length: 1 } selected)
                value = selected[0];
            if (set.DecimalEntries && value is not null)
                return NeoSetEntryKey.DecimalKey(CoerceDecimalOperand(value, "set entry"));
            return set.Reference && value is not null ? ReferenceKeyOf(value, ctx) ?? value : value;
        }

        internal static void TrackRuntimeSetReference(object value, RuntimeSet set)
        {
            switch (value)
            {
                case NeoGeneratedClassValue { PendingValue: NeoScriptObject pending }:
                    (pending.setReferences ??= new()).Track(set, value);
                    break;
                case NeoScriptObject detached:
                    (detached.setReferences ??= new()).Track(set, value);
                    break;
                case NeoObjectRecord record:
                    (record.setReferences ??= new()).Track(set, value);
                    break;
            }
        }

        private sealed class LookupKeys
        {
            internal object? scope;
            internal long generation;
            internal RuntimeSet? set;
        }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object?[], LookupKeys> lookupKeys = new();

        private static bool? LookupContains(object? collection, object? target, Context ctx, bool reference) =>
            LookupIndex(collection, ctx, reference) is { } set ? set.Contains(RuntimeSetKey(target, set, ctx)) : null;

        /// <summary>
        /// The option ids of an enum set that can be compared without reading
        /// entries: a plain local set, or a stored selection with no pending edit.
        /// </summary>
        private static RuntimeSet? OptionIdSet(object? value, Context ctx)
        {
            if (value is RuntimeSet { EnumEntries: true, Equality: null, Reference: false, DecimalEntries: false } local)
                return IsPlainLocalSet(local, ctx) ? local : null;
            return LookupIndex(value, ctx, reference: false, requireCurrent: true) is { EnumEntries: true } stored ? stored : null;
        }

        private static RuntimeSet? LookupIndex(object? collection, Context ctx, bool reference, bool requireCurrent = false)
        {
            if (collection is not object?[] array || FindRowReference(collection, ctx) is not { } row
                || requireCurrent && ctx.client.PendingScriptWrites?.Touches(row.valueId, row.node) == true)
                return null;
            Member? member = row.CollectionMember(ctx.client);
            bool enumeration = member is EnumMember { Selection: NeoMemberSelectionKind.Multi } or DialogueLookupMember { Selection: NeoMemberSelectionKind.Multi };
            if (!enumeration && member is not LookupMember { Selection: NeoMemberSelectionKind.Multi })
                return null;
            object? scope = ctx.client.GetterCaptureId != 0 ? ctx.client
                : ctx.allocationTracker.ActiveExecutionCount != 0 ? ctx.allocationTracker : null;
            long generation = ctx.client.GetterCaptureId != 0 ? ctx.client.GetterCaptureId : ctx.allocationTracker.Generation;
            LookupKeys index = lookupKeys.GetOrCreateValue(array);
            if (scope is null || !ReferenceEquals(index.scope, scope) || index.generation != generation || index.set is null)
            {
                index.set = MakeRuntimeSet(array, reference, enumeration, ctx, cache: false);
                index.scope = scope;
                index.generation = generation;
            }
            return index.set;
        }

        internal static void InvalidateCollectionOrdering(object? value)
        {
            if (value is null)
                return;
            ForgetOrdering(value);
            if (value is RuntimeSet set)
                ForgetOrdering(set.Source);
            else if (AsList(value) is { } array && runtimeSets.Find(array) is { } paired)
                ForgetOrdering(paired);
        }

        // Most collections were never ordered. Avoid a write lock on a miss.
        private static void ForgetOrdering(object value)
        {
            if (orderedResults.Find(value) is not null)
                orderedResults.Remove(value);
        }

        private static object? QueryEntry(object? entry, bool? enumEntries) => enumEntries == true && entry is string id ? EnumOption(id) : entry;

        private static object EqualitySetQuery(FunctionCollectionQueryInfo info, object? collection, NeoScriptScope scope, Context ctx)
        {
            int capacity = info.capacity is null ? 0 : NeoInt32.Wrap(Number(EvalPointer(info.capacity, scope, ctx)!));
            var equality = BindEquality(info.equality!, scope, ctx);
            var table = new NeoHashTable<object?, object?>(equality, NeoHashTableKind.Set, capacity);
            if (info.op == "ToSet" && RuntimeCollection(collection, ctx) is RuntimeSet { Table: { } original, Equality: { } sourceEquality } originalSet
                && SameEquality(sourceEquality, equality, ctx))
                return KeepDerived(new RuntimeSet(NeoHashTable<object?, object?>.CopySet(original, preserveHashes: true, comparer: equality), equality), CollectionEntryMember(collection, ctx), true);
            var cursor = new CollectionCursor(collection, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    object? entry = cursor.ResolveEntry(ctx);
                    table.Add(entry, entry, NeoInsertBehavior.None);
                }
            }
            catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
            finally { cursor.Dispose(); }
            if (info.op == "ToSet")
                return KeepDerived(new RuntimeSet(table, equality), CollectionEntryMember(collection, ctx), true);
            return KeepDerived(table.Keys().ToArray(), CollectionEntryMember(collection, ctx), true);
        }

        private static object? EvalCollectionQuery(
            FunctionCollectionQueryInfo info,
            NeoScriptScope scope,
            Context ctx)
        {
            // Any and All read their query and return a bool.
            if (info.lazyElementType is null && info.op is "Any" or "All"
                && IsLendableQuery(info.collectionPointer, out SequenceConversionPointer conversion))
            {
                EnumerableQuery lent = EvalLentQuery(conversion, scope, ctx);
                try
                {
                    return CollectionQueryOf(info, lent, scope, ctx);
                }
                finally
                {
                    ReturnQuery(conversion, lent);
                }
            }
            return CollectionQueryOf(info, ListQueryReceiver(EvalPointer(info.collectionPointer, scope, ctx), ctx), scope, ctx);
        }

        private static object? CollectionQueryOf(
            FunctionCollectionQueryInfo info,
            object? collection,
            NeoScriptScope scope,
            Context ctx)
        {
            bool isList = CollectionIsList(collection);
            if (info.lazyElementType is { } element)
            {
                var deferred = new QuerySequence(info.op, collection, element, info.function, scope, ctx, info);
                if (info.op == "Skip" && deferred.Count == 0 && collection is EnumerableQuery { Source: QuerySequence prior })
                    return prior;
                if (info.op == "Concat")
                {
                    if (deferred.Source.Source is QuerySequence { Window: { Count: 0 } })
                        return deferred.Other!.Source;
                    if (deferred.Other!.Source is QuerySequence { Window: { Count: 0 } })
                        return deferred.Source.Source;
                }
                return deferred;
            }
            if (info.op == "ElementAt")
            {
                int position = NeoInt32.Wrap(Number(EvalPointer(info.countPointer!, scope, ctx)!));
                return QueryEntry(ElementAt(collection, position, ctx), info.enumEntries);
            }
            if (info.op == "Any" && info.function is null && collection is EnumerableQuery input)
            {
                if (QuerySize(input, true, ctx) is int length)
                    return Box(length != 0);
                return Box(QueryEndpoint(input, false, ctx, out _));
            }
            if (info.equality is not null && info.op is "Distinct")
                return EqualitySetQuery(info, collection, scope, ctx);
            if (info.equality is not null && info.op is "ToSet")
                return EqualitySetQuery(info, collection, scope, ctx);
            if (info.op == "ToSet" && info.capacity is not null && Number(EvalPointer(info.capacity, scope, ctx)!) < 0)
                throw NeoHashingErrors.CapacityRange();
            if (info.op is "Aggregate" or "Zip")
                return EvalPairQuery(info, collection, scope, ctx);
            double count = 0;
            if (info.op is "Skip" or "Take")
            {
                if (info.countPointer is null)
                    throw new NSGetterRuntimeError($"{info.op} requires a count.");
                if (!TryAsDouble(EvalPointer(info.countPointer, scope, ctx), out count))
                    throw new NSGetterRuntimeError($"{info.op} count must be a number.");
                if (!NeoNumbers.IsWhole(count))
                    throw new NSGetterRuntimeError($"{info.op} count must be an integer.");
            }
            object? other = null;
            if (info.op == "Concat")
            {
                if (info.otherPointer is null)
                    throw new NSGetterRuntimeError("Concat requires another collection.");
                other = ListQueryReceiver(EvalPointer(info.otherPointer, scope, ctx), ctx);
                CollectionIsList(other);
            }
            if (info.op == "Take" && count <= 0)
                return NewCollectionEntries(0);
            bool projection = info.op is not ("Any" or "All" or "Last" or "LastOrDefault" or "Single" or "SingleOrDefault" or "SkipWhile" or "TakeWhile");
            bool required = info.op is "SelectMany" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" or "MinBy" or "MaxBy" or "GroupBy" or "ToDictionary" or "All" or "SkipWhile" or "TakeWhile";
            if (required && info.function is null)
                throw new NSGetterRuntimeError($"{info.op} requires a callback.");
            PreparedCollectionCallback callback = default;
            bool hasCallback = info.function is not null;
            if (hasCallback)
            {
                callback = new PreparedCollectionCallback(
                    info.function!, scope, ctx, isList,
                    projection ? CollectionCallbackReturnContract.Projection : CollectionCallbackReturnContract.Predicate);
            }
            object? result = null;
            try
            {
                if (info.op is "Last" or "LastOrDefault" && collection is EnumerableQuery { Source: QuerySequence q } query
                    && (!hasCallback || (q.Order is not null && q.Window is null)))
                {
                    bool found;
                    if (!hasCallback)
                        found = QueryEndpoint(query, true, ctx, out result);
                    else
                    {
                        RequireSequenceClient(q.Owner, ctx);
                        var previous = ctx.client.ActiveSequenceOwners;
                        using var depthScope = new QueryDepthScope(ctx, q);
                        q.Dependencies?.Enter(ctx.client);
                        try
                        {
                            found = q.Order!.Extreme(ctx, true, true, ref callback, out result);
                        }
                        finally
                        {
                            ctx.client.ActiveSequenceOwners = previous;
                        }
                    }
                    if (!found && info.op == "Last")
                        throw new NSGetterRuntimeError("Last() found no matching entry.", NeoErrorContract.NeoInvalidOperationError);
                    return result;
                }
                if (info.op is "Sum" or "Average" or "Min" or "Max" or "MinBy" or "MaxBy")
                    return result = ReduceCollection(info, collection, ref callback, scope, ctx);
                if (info.op is "GroupBy" or "ToDictionary")
                    return result = DictionaryQuery(info, collection, ref callback, scope, ctx);
                if (info.op is "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending")
                {
                    object?[] ordered = OrderCollection(collection, info, ref callback, scope, ctx);
                    // Each entry was resolved, so a string there is a value.
                    return KeepDerived(ordered, CollectionEntryMember(collection, ctx), HasString(ordered));
                }
                object?[] values = Array.Empty<object?>();
                int produced = 0;
                int matches = 0;
                bool skipping = true;
                bool all = true;
                object? selected = null;
                HashSet<object?>? seenSetKeys = null;
                var cursor = new CollectionCursor(collection, ctx, borrow: callback.ReadsOnly);
                try
                {
                    while (cursor.MoveNextUnresolved())
                    {
                        object? entry = cursor.ResolveEntry(ctx);
                        switch (info.op)
                        {
                            case "Any":
                            case "All":
                            case "Last":
                            case "LastOrDefault":
                            case "Single":
                            case "SingleOrDefault":
                                bool matched = !hasCallback || callback.Test(in cursor, entry);
                                if (info.op == "All")
                                {
                                    if (!matched)
                                    {
                                        all = false;
                                        goto Finished;
                                    }
                                    break;
                                }
                                if (!matched)
                                    break;
                                matches++;
                                selected = QueryEntry(entry, info.enumEntries);
                                if (info.op == "Any")
                                    goto Finished;
                                if (matches == 2 && info.op is "Single" or "SingleOrDefault")
                                    throw new NSGetterRuntimeError($"{info.op}() found more than one matching entry.");
                                break;
                            case "SelectMany":
                                {
                                    object? inner = callback.Project(in cursor, entry);
                                    var innerCursor = new CollectionCursor(QueryEnumerable(inner, ctx), ctx);
                                    try
                                    {
                                        while (innerCursor.MoveNextUnresolved())
                                            AppendResult(ref values, ref produced, QueryEntry(innerCursor.ResolveEntry(ctx), info.enumEntries));
                                        break;
                                    }
                                    catch (Exception error) when (innerCursor.CaptureFailure(error)) { throw; }
                                    finally
                                    {
                                        innerCursor.Dispose();
                                    }
                                }
                            case "Skip":
                                if (cursor.Index >= count)
                                    AppendResult(ref values, ref produced, QueryEntry(entry, info.enumEntries));
                                break;
                            case "Take":
                                AppendResult(ref values, ref produced, QueryEntry(entry, info.enumEntries));
                                if (produced >= count)
                                    goto Finished;
                                break;
                            case "SkipWhile":
                            case "TakeWhile":
                                if (skipping && !callback.Test(in cursor, entry))
                                    skipping = false;
                                if (info.op == "TakeWhile" && !skipping)
                                    goto Finished;
                                if (info.op == "SkipWhile" && skipping)
                                    break;
                                AppendResult(ref values, ref produced, QueryEntry(entry, info.enumEntries));
                                break;
                            case "Keys":
                                AppendResult(ref values, ref produced, cursor.Key);
                                break;
                            case "Values":
                            case "Reverse":
                            case "Concat":
                                AppendResult(ref values, ref produced, QueryEntry(entry, info.enumEntries));
                                break;
                            case "Distinct":
                            case "ToSet":
                                seenSetKeys ??= new HashSet<object?>(info.reference ? EqualityComparer<object?>.Default : new JsValueComparer(ctx));
                                object? setKey = info.reference && entry is not null
                                    ? cursor.ValueId ?? ReferenceKeyOf(entry, ctx) ?? entry
                                    : entry;
                                if (info.decimalEntries && entry is not null)
                                    setKey = NeoSetEntryKey.DecimalKey(CoerceDecimalOperand(entry, "Distinct entry"));
                                if (seenSetKeys.Add(setKey))
                                    AppendResult(ref values, ref produced, QueryEntry(entry, info.enumEntries));
                                break;
                            default:
                                throw new NSGetterRuntimeError($"Unsupported collection query '{info.op}'.");
                        }
                    }
                Finished:
                    switch (info.op)
                    {
                        case "Any":
                            result = Box(matches != 0);
                            break;
                        case "All":
                            result = Box(all);
                            break;
                        case "Last":
                        case "Single":
                            if (matches == 0)
                                throw new NSGetterRuntimeError($"{info.op}() found no matching entry.");
                            result = selected;
                            break;
                        case "LastOrDefault":
                        case "SingleOrDefault":
                            result = selected;
                            break;
                        default:
                            if (info.op == "Concat")
                            {
                                var otherCursor = new CollectionCursor(other, ctx);
                                try
                                {
                                    while (otherCursor.MoveNextUnresolved())
                                        AppendResult(ref values, ref produced, QueryEntry(otherCursor.ResolveEntry(ctx), info.enumEntries));
                                }
                                catch (Exception error) when (otherCursor.CaptureFailure(error)) { throw; }
                                finally
                                {
                                    otherCursor.Dispose();
                                }
                            }
                            if (info.op == "Reverse")
                                Array.Reverse(values, 0, produced);
                            object?[] trimmed = TrimResult(values, produced);
                            // Each entry was resolved, so a string there is a value.
                            result = KeepDerived(
                                trimmed,
                                info.op is "SelectMany" or "Concat" ? null : CollectionEntryMember(collection, ctx),
                                HasString(trimmed));
                            break;
                    }
                    if (info.op == "ToSet" && result is object?[] setEntries)
                        return MakeRuntimeSet(setEntries.Length == 0 ? NewCollectionEntries(0) : setEntries, info.reference, info.enumEntries == true, ctx, decimalEntries: info.decimalEntries);
                    return result;
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally
                {
                    cursor.Dispose();
                }
            }
            catch (Exception error) when (ctx.trace.Attach(error)) { throw; }
            finally
            {
                if (hasCallback)
                {
                    callback.CompleteOperator(result);
                    callback.Dispose();
                }
            }
        }

        /// <summary>
        /// Set-key equality, including NaN, so ToSet dedupes value entries
        /// in one pass without changing expression or list-search equality.
        /// </summary>
        internal sealed class JsValueComparer : IEqualityComparer<object?>
        {
            private readonly Context context;
            internal JsValueComparer(Context context) => this.context = context;

            bool IEqualityComparer<object?>.Equals(object? x, object? y) =>
                TryAsDouble(x, out double left) && TryAsDouble(y, out double right)
                    ? left.Equals(right)
                    : ValueOperatorEqual(x, y, context);

            int IEqualityComparer<object?>.GetHashCode(object? value) => Hash(value);

            internal int Hash(object? value)
            {
                // Numbers are the common key and match no case below.
                if (value is double number)
                    return number == 0 ? 0 : number.GetHashCode();
                switch (value)
                {
                    case RuntimeTuple tuple:
                        return TupleHash(tuple, context, this);
                    case NeoVector3Value vector:
                        return HashCode.Combine(vector.x, vector.y, vector.z);
                    case NeoVector2Value vector:
                        return HashCode.Combine(vector.x, vector.y);
                    case NeoColorValue color:
                        return HashCode.Combine(color.r, color.g, color.b, color.a);
                    case null:
                        return 0;
                    case string text:
                        return StringComparer.Ordinal.GetHashCode(text);
                    case bool flag:
                        return flag ? 1 : 2;
                    case ValueTuple<string, double?> stored:
                        return stored.GetHashCode();
                    case IDictionary<string, object?> record when TryGetAssetAddress(record, out var address):
                        return address.GetHashCode();
                    case object?[]:
                    case IDictionary<string, object?>:
                        return IdentityHash(value, context);
                    case NeoDelegateValue callable:
                        return DelegateHash(callable, context);
                    case NSSlotReference reference:
                        return StringComparer.Ordinal.GetHashCode(reference.TargetId);
                }
                if (TryAsDouble(value, out double other))
                    return other == 0 ? 0 : other.GetHashCode();
                return IdentityHash(value, context);
            }
        }

        private sealed class OrderedResult
        {
            internal object?[]? Source;
            internal List<NeoOrderLevel<object?>>? TypedLevels;
            internal object?[][] Keys = null!;
            internal List<(string? type, bool descending)> Levels = null!;
        }
        private static readonly ConditionalWeakTable<object, OrderedResult> orderedResults = new();

        private static object?[] OrderCollection(object? collection, FunctionCollectionQueryInfo info, ref PreparedCollectionCallback callback, NeoScriptScope scope, Context ctx)
        {
            if (info.ordering is null && info.keyType is "int" or "float" or "decimal" or "bool" or "string")
                info.ordering = new OrderingSite
                {
                    type = new PrimitiveTypeInfo
                    {
                        type = info.keyType switch
                        {
                            "int" => MemberKind.Int,
                            "float" => MemberKind.Float,
                            "decimal" => MemberKind.Decimal,
                            "bool" => MemberKind.Bool,
                            _ => MemberKind.String,
                        },
                        required = true
                    }
                };
            if (info.ordering is not null)
                return OrderTypedCollection(collection, info, ref callback, scope, ctx);
            bool secondary = info.op is "ThenBy" or "ThenByDescending";
            OrderedResult? previous = null;
            if (secondary && (collection is null || (previous = orderedResults.Find(collection is EnumerableQuery query ? query.Source! : collection)) is null))
                throw new NSGetterRuntimeError($"{info.op} requires an ordered result.");
            var levels = previous is null ? new List<(string? type, bool descending)>() : new(previous.Levels);
            levels.Add((info.keyType, info.op.EndsWith("Descending", StringComparison.Ordinal)));
            var entries = new List<(object? value, object?[] keys)>();
            var cursor = new CollectionCursor(collection, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    object? entry = cursor.ResolveEntry(ctx);
                    var keys = new object?[levels.Count];
                    if (previous is not null)
                        Array.Copy(previous.Keys[cursor.Index], keys, levels.Count - 1);
                    keys[levels.Count - 1] = callback.Project(in cursor, entry);
                    entries.Add((QueryEntry(entry, info.enumEntries), keys));
                }
                var sorted = StableCollectionSort(entries.ToArray(), (a, b) =>
                {
                    for (int level = 0; level < levels.Count; level++)
                    {
                        int order = CompareCollectionKeys(a.keys[level], b.keys[level], levels[level].type);
                        if (order != 0)
                            return levels[level].descending ? -order : order;
                    }
                    return 0;
                });
                var result = new object?[sorted.Length];
                var resultKeys = new object?[sorted.Length][];
                for (int index = 0; index < sorted.Length; index++)
                {
                    result[index] = sorted[index].value;
                    resultKeys[index] = sorted[index].keys;
                }
                orderedResults.Add(result, new OrderedResult { Keys = resultKeys, Levels = levels });
                return result;
            }
            catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
            finally
            {
                cursor.Dispose();
            }
        }

        private static object?[] OrderTypedCollection(object? collection, FunctionCollectionQueryInfo info,
            ref PreparedCollectionCallback callback, NeoScriptScope scope, Context ctx)
        {
            BoundComparison comparison = BindComparison(info.ordering!, scope, ctx);
            bool secondary = info.op is "ThenBy" or "ThenByDescending";
            OrderedResult? previous = null;
            object? source = collection is EnumerableQuery query ? query.Source : collection;
            if (secondary && (source is null || (previous = orderedResults.Find(source)) is null || previous.TypedLevels is null))
                throw new NSGetterRuntimeError($"{info.op} requires an ordered result.");
            source = previous?.Source ?? collection;
            var entries = new List<object?>();
            var positions = new List<CollectionCursor>();
            var cursor = new CollectionCursor(source, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    entries.Add(cursor.ResolveEntry(ctx));
                    positions.Add(cursor);
                }
                var keys = new object?[entries.Count];
                if (entries.Count > 1)
                    for (int index = 0; index < entries.Count; index++)
                    {
                        var position = positions[index];
                        keys[index] = callback.Project(in position, entries[index]);
                    }
                var levels = previous?.TypedLevels is { } existing ? new List<NeoOrderLevel<object?>>(existing) : new();
                levels.Add(new NeoOrderLevel<object?>(keys, comparison.Compare, info.op.EndsWith("Descending", StringComparison.Ordinal),
                    comparison.UsesDefault && TypeBindings.IsValueType(comparison.Default.Type.Head!)));
                var original = entries.ToArray();
                object?[] result = NeoEnumerableOrdering.OrderBy(original, levels,
                    () => "System.Comparison`1[System.Int32]", NeoScriptErrorClassification.IsAuthoredCatchable);
                if (info.enumEntries == true)
                    for (int index = 0; index < result.Length; index++)
                        result[index] = QueryEntry(result[index], true);
                orderedResults.Add(result, new OrderedResult { Source = original, TypedLevels = levels });
                return result;
            }
            catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
            finally { cursor.Dispose(); }
        }

        private static T[] StableCollectionSort<T>(T[] entries, Comparison<T> compare)
        {
            var scratch = new T[entries.Length];
            for (int width = 1; width < entries.Length; width *= 2)
            {
                for (int start = 0; start < entries.Length; start += width * 2)
                {
                    int middle = Math.Min(start + width, entries.Length);
                    int end = Math.Min(start + width * 2, entries.Length);
                    int left = start, right = middle;
                    for (int destination = start; destination < end; destination++)
                    {
                        bool useLeft = left < middle && (right >= end || compare(entries[left], entries[right]) <= 0);
                        scratch[destination] = useLeft ? entries[left++] : entries[right++];
                    }
                }
                (entries, scratch) = (scratch, entries);
            }
            return entries;
        }

        private static int CompareCollectionKeys(object? left, object? right, string? keyType)
        {
            if (left is null)
                return right is null ? 0 : -1;
            if (right is null)
                return 1;
            if (keyType == "decimal")
                return NeoDecimalMath.Compare((string)left, (string)right);
            if (keyType == "string")
                return string.CompareOrdinal((string)left, (string)right);
            if (keyType == "bool")
                return ((bool)left).CompareTo((bool)right);
            if (!TryAsDouble(left, out double a))
                throw new NSGetterRuntimeError("OrderBy left key must be a number.");
            if (!TryAsDouble(right, out double b))
                throw new NSGetterRuntimeError("OrderBy right key must be a number.");
            return a.CompareTo(b);
        }
    }
}
