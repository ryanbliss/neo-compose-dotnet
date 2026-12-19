// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Member = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Wrapper for a List-typed member. Children are positionally
    /// indexed; each child is a <see cref="NeoMember"/> for the
    /// list's entry member (per
    /// <see cref="ListMember.entryMemberId"/>) bound to the
    /// value referenced from the list.
    /// </summary>
    public class NeoMemberList
        : NeoMember<ListMember, ArrayMemberValue>,
          IEnumerable<NeoMember>
    {
        protected Member entryMember;
        protected List<NeoMember> childMembers = new();
        // The entry ids and declaration the children were last built from.
        // Committed id arrays are never written in place, so a refresh over
        // the same array and declaration has nothing to rebuild.
        private IReadOnlyList<string>? childrenEntryIds;
        private Member? childrenEntryMember;
        private bool childrenNeedRefresh;
        private bool childrenEnumerated;
        private System.Action<NeoMember>? childDisposedHandler;

        // Ordinary list additions and writable overlays on authored lists
        // both install an entry by its immutable container stamp.
        internal string ImportUnorderedEntry(NeoWritePlan plan, NeoValueOwnership entryOwnership,
            ArrayMemberValue container, string sourceId, out bool moved)
        {
            string id = client.ImportValueReference(plan, entryOwnership, sourceId, out HashSet<string>? rows,
                requestedSlot: (container.id, null), unorderedSlot: (entryMember, container));
            moved = rows is not null;
            if (!moved || !ReferenceEquals(plan.PromotedRows, rows))
            {
                client.RestampAdoptedValue(plan, entryOwnership, id, entryMember, container);
                StampContainerId(plan, entryOwnership, id, container.id);
            }
            return id;
        }

        private void StampContainerId(
            NeoWritePlan plan,
            NeoValueOwnership entryOwnership,
            string entryValueId,
            string containerValueId)
        {
            if (!plan.TryGetWritable(entryOwnership, entryValueId, out MemberValue? row))
            {
                throw new System.InvalidOperationException(
                    $"Cannot stamp containerId on '{entryValueId}': the imported entry row is not present in the {entryOwnership} store.");
            }
            if (row.IsRemoved)
            {
                // Re-adding a previously-removed authored member resurrects it.
                if (!client.values.TryGetValue(entryValueId, out var authored))
                {
                    throw new System.InvalidOperationException(
                        $"Cannot re-add '{entryValueId}' to unordered list '{containerValueId}': the row is tombstoned and has no authored backing to resurrect.");
                }
                if (authored.containerId == containerValueId)
                {
                    // The authored membership stamp suffices — drop the
                    // tombstone shadow so the authored member resurfaces.
                    plan.Remove(entryOwnership, entryValueId);
                    return;
                }
                var resurrected = client.CloneRowForWrite(authored);
                if (!string.IsNullOrEmpty(resurrected.containerId))
                {
                    throw new System.InvalidOperationException(
                        $"Value '{entryValueId}' already belongs to unordered list '{resurrected.containerId}'; containerId is immutable — remove and recreate to move it to '{containerValueId}'.");
                }
                resurrected.containerId = containerValueId;
                plan.Set(entryOwnership, resurrected);
                return;
            }
            if (row.containerId == containerValueId)
                return;
            if (!string.IsNullOrEmpty(row.containerId))
            {
                throw new System.InvalidOperationException(
                    $"Value '{entryValueId}' already belongs to unordered list '{row.containerId}'; containerId is immutable — remove and recreate to move it to '{containerValueId}'.");
            }
            MemberValue candidate;
            if (row is ObjectMemberValue obj)
                candidate = obj.WithContainer(containerValueId);
            else
            {
                candidate = client.CloneRowForWrite(row);
                candidate.containerId = containerValueId;
            }
            plan.Set(entryOwnership, candidate);
            plan.HeldBy?.Gain(entryOwnership, entryValueId, containerValueId);
        }

        private protected void ObserveChildren()
        {
            ObserveScriptWrites();
            if (childrenNeedRefresh)
                ReinitializeChildren();
        }

        private protected void HoldChild(NeoMember child)
        {
            child.Hold(this);
            child.OnDisposed += childDisposedHandler ??= ChildDisposed;
        }

        private protected void ReleaseChild(NeoMember child)
        {
            child.OnDisposed -= childDisposedHandler;
            child.Release(this);
        }

        private void ChildDisposed(NeoMember child)
        {
            // A removed row can retire before the list publishes. Keep
            // the old slots until we apply the validated membership changes.
            if (RemovedEntries() is not { } removed || child.overrideValueId is not string id
                || removed.BinarySearch(id, StringComparer.Ordinal) < 0)
                ForgetChildrenSource();
            childrenNeedRefresh = true;
            InvalidateAllIndexes();
        }

        private protected void ForgetChildrenSource() => childrenEntryIds = null;
        private Dictionary<string, NeoMember>? childrenByValueId;
        private readonly Dictionary<string, NeoRawListIndex> derivedIndexes = new();
        // P108 value-kind Set entries by key, and back. Class entries key by
        // value id, so they use the identity index instead.
        private NeoSetEntryIndex? valueIdsBySetKey;
        private Dictionary<string, string>? setKeysByValueId;
        private long setKeyLocalizationRevision;

        /// <summary>
        /// Operation counters used by tests and development diagnostics to
        /// verify that warm index lookup does not regress to a linear scan.
        /// They deliberately count work rather than wall-clock time so the
        /// signal is stable across Mono, IL2CPP, and CI hardware.
        /// </summary>
        internal NeoListIndexDiagnostics IndexDiagnostics { get; } = new();

        /// <summary>
        /// The (stamp-substituted) entry member children are constructed
        /// from. Exposed for <see cref="NeoGenericBindings"/> so collection
        /// codecs can resolve entry codecs before any entry node exists.
        /// </summary>
        internal Member EntryMember => entryMember;

        /// <summary>
        /// True when the member declares <see cref="NeoListKind.Unordered"/>
        /// through its numeric <c>listKind</c> enum value:
        /// the stored value is only the null-vs-present discriminator
        /// (<c>null</c> or <c>[]</c>) and membership resolves by join over
        /// <see cref="MemberValue.containerId"/>, enumerated id-sorted.
        /// </summary>
        public bool IsUnordered
        {
            get;
        }

        public NeoMemberList(NeoClient client, string memberId, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, memberId, overrideValueId, ownership)
        {
            entryMember = ResolveEntryMember();
            IsUnordered = client.IsUnorderedList(member);
            ReinitializeChildren();
            client.WatchValuePartitions(this);
        }

        public NeoMemberList(NeoClient client, ListMember member, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership)
        {
            entryMember = ResolveEntryMember();
            IsUnordered = client.IsUnorderedList(member);
            ReinitializeChildren();
            client.WatchValuePartitions(this);
        }

        // Membership needs entry identities. Only descendant listeners,
        // and set equality need all fields. An index opens its own key.
        private protected bool DeferEntryFields => !SubtreeWatched && member is not SetMember;

        private protected override void OnWatched()
        {
            ObserveChildren();
            foreach (var child in childMembers)
                child.WatchSubtree();
        }

        protected virtual NeoMember CreateChild(
            NeoClient client,
            Member childMember,
            string? overrideValueId)
        {
            return CreateOwnedChild(client, childMember, overrideValueId, writableFamily: false, DeferEntryFields);
        }

        public NeoMember this[int index]
        {
            get
            {
                ObserveChildren();
                return childMembers[index];
            }
        }

        public int Count
        {
            get
            {
                ObserveChildren();
                return childMembers.Count;
            }
        }

        internal NeoListChangedArgs? ActiveListChange
        {
            get; private set;
        }

        internal override NeoListChangedArgs? PendingListChange => ActiveListChange;

        internal override void InvokeChanged(NeoMember changed, NeoListChangedArgs? listChange)
        {
            if (listChange is null)
            {
                base.InvokeChanged(changed, null);
                return;
            }
            var previousChange = ActiveListChange;
            ActiveListChange = listChange;
            try
            {
                base.InvokeChanged(changed, null);
            }
            finally
            {
                ActiveListChange = previousChange;
            }
        }

        public IEnumerator<NeoMember> GetEnumerator()
        {
            ObserveChildren();
            childrenEnumerated = true;
            return childMembers.GetEnumerator();
        }

        internal List<NeoMember>.Enumerator ChildEnumerator()
        {
            ObserveChildren();
            childrenEnumerated = true;
            return childMembers.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        protected override void Initialize(ArrayMemberValue value)
        {
            base.Initialize(value);
            // entryMember isn't set yet on the first base-ctor pass;
            // ReinitializeChildren runs after the derived ctor wires it.
        }

        protected override void RefreshValueIdChain()
        {
            // The mutator's commit callback runs before writable listeners.
            if (!ReferenceEquals(client.PublishingPlan?.RefreshedInsertionList, this))
                RefreshList(null);
        }

        internal void RefreshList(NeoWritePlan? plan)
        {
            base.RefreshValueIdChain();
            // The newly-bound row may carry a genericBindings stamp the
            // construction-time row lacked (or vice versa) — re-substitute
            // the entry member before re-walking children.
            entryMember = ResolveEntryMember();
            bool updated = TryUpdatePlacements(plan);
            if (!updated)
                ReinitializeChildren();
            if (plan is not null && plan.ObjectInsertion?.listId == valueId && plan.ValidatedObjectSlot.HasValue)
                plan.RefreshedInsertionList = this;
            InvalidateAllIndexes();
        }

        private void KeepEnumerators()
        {
            if (!childrenEnumerated)
                return;
            childMembers = new List<NeoMember>(childMembers);
            childrenEnumerated = false;
        }

        private List<string>? RemovedEntries() => valueId is { } id
            && client.PublishingPlan?.RemovedObjectEntries?.TryGetValue(id, out var entries) == true ? entries : null;

        internal bool CanDeferMembershipChange => !SubtreeWatched && derivedIndexes.Count == 0;
        internal void DeferMembershipChange()
        {
            if (!childrenNeedRefresh)
                InvalidateAllIndexes();
            childrenNeedRefresh = true;
        }

        private bool TryUpdatePlacements(NeoWritePlan? plan)
        {
            if (!IsUnordered || value?.value is not { Length: 0 }
                || !ReferenceEquals(childrenEntryMember, entryMember)
                || childrenEntryIds is not List<string> ids || ids.Count != childMembers.Count)
                return false;
            if (childrenNeedRefresh)
                return false;
            if (RemovedEntries() is { } removed)
            {
                KeepEnumerators();
                for (int i = removed.Count - 1; i >= 0; i--)
                {
                    int index = ids.BinarySearch(removed[i], StringComparer.Ordinal);
                    if (index < 0)
                        return false;
                    var retiring = childMembers[index];
                    childMembers.RemoveAt(index);
                    ids.RemoveAt(index);
                    ReleaseChild(retiring);
                }
                childrenNeedRefresh = false;
                return true;
            }
            if (childrenNeedRefresh || plan is not { ValidatedObjectSlot: int slot, ObjectInsertion: { } added }
                || added.listId != value.id || slot < 0 || slot > ids.Count
                || slot > 0 && string.CompareOrdinal(ids[slot - 1], added.instanceId) >= 0
                || slot < ids.Count && string.CompareOrdinal(ids[slot], added.instanceId) <= 0)
                return false;
            NeoMember child = CreateChild(client, entryMember, added.instanceId);
            HoldChild(child);
            KeepEnumerators();
            childMembers.Insert(slot, child);
            ids.Insert(slot, added.instanceId);
            return true;
        }

        protected override void OnValueIdChainChanged()
        {
            RefreshValueIdChain();
            NotifyListChanged(NeoListChangedArgs.Unknown, applyToIndexes: false);
        }

        public override void Dispose()
        {
            if (!BeginDisposeChildren())
                return;
            client.UnwatchValuePartitions(this);
            foreach (var child in childMembers)
            {
                ReleaseChild(child);
            }
            childMembers.Clear();
            childrenEntryIds = null;
            childrenByValueId?.Clear();
            childrenByValueId = null;
            derivedIndexes.Clear();
            valueIdsBySetKey = null;
            setKeysByValueId = null;
            base.Dispose();
        }

        internal void HandleValuePartitionChanged()
        {
            if (isDisposed)
                return;
            // A partition may add/remove unordered members or rows below an
            // ordered member while keeping the same stable ids. Force fresh
            // child nodes so indexed fields cannot retain unloaded values.
            foreach (NeoMember child in childMembers)
            {
                ReleaseChild(child);
                // Retired even while another container holds it.
                child.Dispose();
            }
            childMembers = new List<NeoMember>();
            childrenEntryIds = null;
            entryMember = ResolveEntryMember();
            ReinitializeChildren();
            InvalidateAllIndexes();
            NotifyListChanged(NeoListChangedArgs.Unknown, applyToIndexes: false);
        }

        /// <summary>
        /// Looks up a materialized child by its stable value id. The map is
        /// built lazily, then maintained with List membership changes.
        /// </summary>
        internal bool TryGetChildById(
            string valueId,
            [NotNullWhen(true)] out NeoMember? child)
        {
            if (valueId is null)
                throw new ArgumentNullException(nameof(valueId));
            ObserveChildren();
            EnsureIdentityIndex();
            IndexDiagnostics.IdentityLookupCount += 1;
            return childrenByValueId!.TryGetValue(valueId, out child);
        }

        internal bool ContainsValueId(string valueId)
        {
            if (valueId is null)
                throw new ArgumentNullException(nameof(valueId));
            ObserveChildren();
            EnsureIdentityIndex();
            IndexDiagnostics.IdentityLookupCount += 1;
            return childrenByValueId!.ContainsKey(valueId);
        }

        /// <summary>
        /// The id of the entry whose P108 §3 key is <paramref name="key"/>,
        /// or null when no entry holds it. The value-kind map is built lazily,
        /// then maintained with List membership changes.
        /// </summary>
        internal IEqualityComparer<T> SetComparer<T>()
        {
            ObserveChildren();
            if (member is not SetMember || entryMember is GenericMember)
                return EqualityComparer<T>.Default;
            var context = client.CreateGetterContext(ownership);
            context.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, context));
            var type = NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, entryMember,
                entryMember.ownerEnvironment ?? NeoGenericResolution.EmptyEnv, new HashSet<string>(StringComparer.Ordinal), NeoNSFunctionRuntime.BindingTypeProjection.Stored);
            return NSGetterEvaluator.HostComparer<T>(value, NeoTypeBindings.FromTypeInfo(type), ownership, context);
        }

        internal bool UsesSetEquality()
        {
            ObserveChildren();
            if (member is not SetMember || entryMember is GenericMember)
                return false;
            var context = client.CreateGetterContext(ownership);
            var type = NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, entryMember,
                entryMember.ownerEnvironment ?? NeoGenericResolution.EmptyEnv, new HashSet<string>(StringComparer.Ordinal), NeoNSFunctionRuntime.BindingTypeProjection.Stored);
            var binding = NeoTypeBindings.FromTypeInfo(type);
            return value is { } row ? NSGetterEvaluator.UsesStoredEquality(row, binding, context)
                : !NSGetterEvaluator.SelectEquality(binding, context).KeyEquivalent;
        }

        internal bool TrySetEquality(object? item, out NSGetterEvaluator.StoredEqualityIndex? index, out object? candidate, out string? found, HashSet<string>? matches = null)
        {
            if (StoredSetIndex() is not { } lookup)
            {
                index = null;
                candidate = null;
                found = null;
                return false;
            }
            index = lookup.Index;
            candidate = NeoScriptValueMarshaller.Normalize(client, ownership, item, lookup.Type, lookup.Context, "set lookup");
            found = index.Find(candidate, matches);
            return true;
        }

        internal (NSGetterEvaluator.StoredEqualityIndex Index, TypeInfo Type, NSGetterEvaluator.Context Context)? StoredSetIndex()
        {
            ObserveChildren();
            if (member is not SetMember || value is not { } row || entryMember is GenericMember)
                return null;
            var context = client.CreateGetterContext(ownership);
            var type = NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, entryMember,
                entryMember.ownerEnvironment ?? NeoGenericResolution.EmptyEnv, new HashSet<string>(StringComparer.Ordinal), NeoNSFunctionRuntime.BindingTypeProjection.Stored);
            var binding = NeoTypeBindings.FromTypeInfo(type);
            if (!NSGetterEvaluator.UsesStoredEquality(row, binding, context))
                return null;
            context.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, context));
            var index = NSGetterEvaluator.GetStoredEqualityIndex(row, binding, ownership, context, row.value ?? Array.Empty<string>(),
                id => NSGetterEvaluator.ResolveValueIfId(id, context, preferredOwnership: ownership, member: entryMember));
            return (index, type, context);
        }

        internal string? FindSetEntry(string key)
        {
            if (key is null)
                throw new ArgumentNullException(nameof(key));
            ObserveChildren();
            if (childMembers.Count == 0)
                return null;
            if (entryMember is ClassMember && key != NeoSetEntryKey.NullEntryKey)
            {
                EnsureIdentityIndex();
                return childrenByValueId!.ContainsKey(key) ? key : null;
            }
            EnsureSetKeyIndex();
            return valueIdsBySetKey!.TryGetValue(key, out string? valueId) ? valueId : null;
        }

        /// <summary>The P108 §3 key a value-kind entry built from <paramref name="payload"/> would hold.</summary>
        internal string SetEntryKeyOf(NeoValueWritePayload? payload) =>
            NeoSetEntryKey.OfPayload(entryMember, payload?.value, client,
                contextRow: entryMember is TupleMember && value is not null ? (value, member) : null);

        /// <summary>The P108 §3 key of one of this list's entries.</summary>
        internal string SetEntryKeyOfEntry(NeoMember child)
        {
            if (entryMember is ClassMember { Requirement: NeoMemberRequirementKind.Required })
                return EntryValueId(child);
            MemberValue row = child.value ?? throw new InvalidOperationException(
                $"Entry '{EntryValueId(child)}' of Set member '{member.id}' has no value row.");
            return NeoSetEntryKey.Of(entryMember, row, client);
        }

        private void EnsureSetKeyIndex()
        {
            if (valueIdsBySetKey is not null
                && (entryMember is not TupleMember || setKeyLocalizationRevision == client.Localization.Revision))
                return;
            var byKey = new NeoSetEntryIndex(childMembers.Count);
            var byValueId = new Dictionary<string, string>(childMembers.Count, StringComparer.Ordinal);
            foreach (NeoMember child in childMembers)
            {
                if (child.value is null)
                    continue;
                string key = NeoSetEntryKey.Of(entryMember, child.value, client);
                string id = EntryValueId(child);
                byValueId[id] = key;
                byKey.Add(key, id);
            }
            valueIdsBySetKey = byKey;
            setKeysByValueId = byValueId;
            setKeyLocalizationRevision = client.Localization.Revision;
        }

        private void ForgetSetKey(string valueId)
        {
            if (!setKeysByValueId!.Remove(valueId, out string? key))
                return;
            valueIdsBySetKey!.Remove(key, valueId);
        }

        private void RecordSetKey(string valueId)
        {
            EnsureIdentityIndex();
            if (!childrenByValueId!.TryGetValue(valueId, out NeoMember? child) || child.value is null)
                return;
            string key = NeoSetEntryKey.Of(entryMember, child.value, client);
            setKeysByValueId![valueId] = key;
            valueIdsBySetKey!.Add(key, valueId);
        }

        internal NeoRawListIndex GetDerivedIndex(string schemaKey, bool unique)
        {
            if (schemaKey is null)
                throw new ArgumentNullException(nameof(schemaKey));
            ListIndexDefinition definition = ResolveIndexDefinition(schemaKey);
            if (definition.Kind == NeoListIndexKind.Unique != unique)
            {
                throw new InvalidOperationException(
                    $"List index '{schemaKey}' on member '{member.id}' is declared "
                    + $"{(definition.Kind == NeoListIndexKind.Unique ? "unique" : "many")}, but the generated runtime view expects "
                    + $"{(unique ? "unique" : "many")}.");
            }
            if (!derivedIndexes.TryGetValue(schemaKey, out NeoRawListIndex? index))
            {
                // ReadRawKey binds the indexed field. Its changes bubble through
                // the entry without binding every other field and nested list.
                index = new NeoRawListIndex(this, definition);
                derivedIndexes.Add(schemaKey, index);
            }
            return index;
        }

        private ListIndexDefinition ResolveIndexDefinition(string schemaKey)
        {
            if (member.indexes is not null)
            {
                foreach (ListIndexDefinition definition in member.indexes)
                {
                    if (definition is not null
                        && string.Equals(definition.schemaKey, schemaKey, StringComparison.Ordinal))
                    {
                        return definition;
                    }
                }
            }
            throw new KeyNotFoundException(
                $"List member '{member.id}' has no declared index named '{schemaKey}'.");
        }

        internal void EnsureIdentityIndex()
        {
            if (childrenByValueId is not null)
                return;
            var map = new Dictionary<string, NeoMember>(childMembers.Count, StringComparer.Ordinal);
            foreach (NeoMember child in childMembers)
            {
                string id = EntryValueId(child);
                IndexDiagnostics.IdentityBuildEntryCount += 1;
                if (!map.TryAdd(id, child))
                {
                    throw new InvalidOperationException(
                        $"List member '{member.id}' value '{value?.id ?? "<unbound>"}' "
                        + $"contains duplicate entry value id '{id}'.");
                }
            }
            childrenByValueId = map;
            IndexDiagnostics.IdentityBuildCount += 1;
        }

        internal string EntryValueId(NeoMember child)
        {
            string? id = child.overrideValueId ?? child.value?.id;
            if (string.IsNullOrEmpty(id))
            {
                throw new InvalidOperationException(
                    $"Entry of List member '{member.id}' has no stable value id.");
            }
            return id!;
        }

        /// <summary>
        /// The list's current entry value ids. Ordered lists read the inline
        /// array as-is (array order is the list order). Unordered lists read
        /// the discriminator first — a null value resolves to no entries —
        /// then join the membership index (id-sorted), tolerating legacy
        /// inline ids (e.g. factory-minted session rows) ahead of the join.
        /// </summary>
        protected internal IReadOnlyList<string> ResolveEntryValueIds() =>
            ResolveEntryValueIds(client, value, IsUnordered);

        internal static IReadOnlyList<string> ResolveEntryValueIds(
            NeoClient client, ArrayMemberValue? value, bool isUnordered)
        {
            if (value?.value is null)
                return System.Array.Empty<string>();
            if (!isUnordered)
                return value.value;
            if (value.value.Length == 0)
                return client.GetUnorderedListEntryIds(value.id);
            // Most inline lists already contain their live entries in order.
            // Copy the prefix only when a filter or membership join changes it.
            string[] entries = value.value;
            var seen = client.RentIdSet();
            try
            {
                List<string>? ids = null;
                for (int i = 0; i < entries.Length; i++)
                {
                    string id = entries[i];
                    if (!string.IsNullOrEmpty(id) && seen.Add(id) && client.ResolveValueRow(id) is { IsRemoved: false })
                    {
                        ids?.Add(id);
                        continue;
                    }
                    if (ids == null)
                    {
                        ids = new List<string>(entries.Length);
                        for (int j = 0; j < i; j++)
                            ids.Add(entries[j]);
                    }
                }
                var joined = client.GetUnorderedListEntryIds(value.id);
                for (int i = 0; i < joined.Count; i++)
                {
                    if (!seen.Add(joined[i]))
                        continue;
                    ids ??= new List<string>(entries);
                    ids.Add(joined[i]);
                }
                return ids is null ? entries : ids;
            }
            finally
            {
                client.ReturnIdSet(seen);
            }
        }

        protected void ReinitializeChildren()
        {
            if (childrenNeedRefresh)
                ForgetChildrenSource();
            childrenNeedRefresh = false;
            var previousChildren = childMembers;
            var entryValueIds = ResolveEntryValueIds();
            if (value?.value is not null
                && ReferenceEquals(entryValueIds, childrenEntryIds)
                && ReferenceEquals(entryMember, childrenEntryMember))
                return;
            // The ids the children were built for, one per child, while the
            // entry member that built them stands.
            IReadOnlyList<string>? previousIds = ReferenceEquals(entryMember, childrenEntryMember) ? childrenEntryIds : null;
            childrenEntryIds = null;
            childMembers = new(entryValueIds.Count);
            childrenEnumerated = false;
            if (value?.value is null)
            {
                foreach (var child in previousChildren)
                {
                    ReleaseChild(child);
                }
                return;
            }
            // Keep the unchanged leading entries in place, so an append or a
            // removal from the end walks the list without building a map.
            int prefix = 0;
            if (previousIds is string[] previousArray && entryValueIds is string[] nextArray)
            {
                // Ordered lists hold their row arrays; indexing them through
                // IReadOnlyList costs Mono an interface call per entry.
                prefix = NeoClient.SharedPrefix(previousArray, nextArray);
            }
            else if (previousIds is not null)
            {
                int shared = Math.Min(previousIds.Count, entryValueIds.Count);
                while (prefix < shared && previousIds[prefix] == entryValueIds[prefix])
                    prefix++;
            }
            else
            {
                while (prefix < previousChildren.Count
                    && prefix < entryValueIds.Count
                    && !previousChildren[prefix].isDisposed
                    && previousChildren[prefix].member.id == entryMember.id
                    && EntryValueId(previousChildren[prefix]) == entryValueIds[prefix])
                    prefix++;
            }
            if (prefix == previousChildren.Count)
                childMembers.AddRange(previousChildren);
            else
                for (int i = 0; i < prefix; i++)
                    childMembers.Add(previousChildren[i]);
            // Match the rest by identity so removing an earlier entry keeps
            // later wrappers alive even when their ordinal changes.
            Dictionary<string, NeoMember>? previousById = null;
            if (prefix < previousChildren.Count && prefix < entryValueIds.Count)
            {
                previousById = new Dictionary<string, NeoMember>(previousChildren.Count - prefix, StringComparer.Ordinal);
                for (int i = prefix; i < previousChildren.Count; i++)
                    previousById[EntryValueId(previousChildren[i])] = previousChildren[i];
            }
            HashSet<NeoMember>? retained = null;
            for (int i = prefix; i < entryValueIds.Count; i++)
            {
                string entryValueId = entryValueIds[i];
                if (previousById is not null
                    && previousById.TryGetValue(entryValueId, out var existing)
                    && !existing.isDisposed
                    && existing.member.id == entryMember.id)
                {
                    childMembers.Add(existing);
                    (retained ??= new HashSet<NeoMember>()).Add(existing);
                    continue;
                }
                NeoMember child = CreateChild(client, entryMember, entryValueId);
                HoldChild(child);
                childMembers.Add(child);
                // A changed member declaration can replace the wrapper at
                // an existing id. New ids enter the index through the change
                // event so duplicate detection stays in one place.
                if (childrenByValueId is not null
                    && childrenByValueId.ContainsKey(entryValueId))
                {
                    childrenByValueId[entryValueId] = child;
                }
            }
            for (int i = prefix; i < previousChildren.Count; i++)
            {
                NeoMember child = previousChildren[i];
                if (retained?.Contains(child) != true)
                {
                    ReleaseChild(child);
                }
            }
            // The incremental placement path edits a private list. Other
            // views and active enumerators may still hold the published ids.
            childrenEntryIds = IsUnordered && value?.value is { Length: 0 }
                ? new List<string>(entryValueIds) : entryValueIds;
            childrenEntryMember = entryMember;
        }

        // A descendant edit always reports the same immutable entry id. Weak
        // keys release cached messages when entries leave the node graph.
        private System.Runtime.CompilerServices.ConditionalWeakTable<NeoMember, NeoListChangedArgs>? childChangeNotifications;

        protected internal override void HandleChildChanged(NeoMember changed, NeoMember child)
        {
            // The entry is the held child passing the change on, not a walk up
            // from where it started: a node shared by key has one parent but
            // many holders.
            string id = EntryValueId(child);
            childChangeNotifications ??= new();
            if (!childChangeNotifications.TryGetValue(child, out var change) || change.ReplacedValueIds[0] != id)
            {
                childChangeNotifications.Remove(child);
                change = NeoListChangedArgs.DescendantEdit(id);
                childChangeNotifications.Add(child, change);
            }
            NotifyListChanged(change);
        }

        protected void NotifyListChanged(
            NeoListChangedArgs change,
            bool applyToIndexes = true)
        {
            if (applyToIndexes)
                ApplyListChangeToIndexes(change);
            var previousChange = ActiveListChange;
            ActiveListChange = change ?? NeoListChangedArgs.Unknown;
            try
            {
                NotifyChanged();
            }
            finally
            {
                ActiveListChange = previousChange;
            }
        }

        private void ApplyListChangeToIndexes(NeoListChangedArgs change)
        {
            if (change.Kind == NeoListChangeKind.Unknown)
            {
                InvalidateAllIndexes();
                return;
            }

            if (childrenByValueId is not null)
            {
                for (int i = 0; i < change.RemovedValueIds.Count; i++)
                {
                    string removedId = change.RemovedValueIds[i];
                    childrenByValueId.Remove(removedId);
                }
                if (change.Kind == NeoListChangeKind.Clear)
                {
                    childrenByValueId.Clear();
                }
                for (int i = 0; i < change.AddedValueIds.Count; i++)
                {
                    string addedId = change.AddedValueIds[i];
                    NeoMember child = FindChildByIdLinear(addedId);
                    if (!childrenByValueId.TryAdd(addedId, child))
                    {
                        throw new InvalidOperationException(
                            $"List member '{member.id}' contains duplicate entry value id '{addedId}'.");
                    }
                }
                // An edit inside an entry leaves the entry itself in place.
                for (int i = 0; !change.IsDescendantEdit && i < change.ReplacedValueIds.Count; i++)
                {
                    string replacedId = change.ReplacedValueIds[i];
                    childrenByValueId[replacedId] = FindChildByIdLinear(replacedId);
                }
            }

            if (valueIdsBySetKey is not null)
            {
                for (int i = 0; i < change.RemovedValueIds.Count; i++)
                {
                    ForgetSetKey(change.RemovedValueIds[i]);
                }
                if (change.Kind == NeoListChangeKind.Clear)
                {
                    valueIdsBySetKey.Clear();
                    setKeysByValueId!.Clear();
                }
                for (int i = 0; i < change.AddedValueIds.Count; i++)
                {
                    RecordSetKey(change.AddedValueIds[i]);
                }
                for (int i = 0; i < change.ReplacedValueIds.Count; i++)
                {
                    string replacedId = change.ReplacedValueIds[i];
                    ForgetSetKey(replacedId);
                    RecordSetKey(replacedId);
                }
            }

            foreach (NeoRawListIndex index in derivedIndexes.Values)
            {
                for (int i = 0; i < change.RemovedValueIds.Count; i++)
                {
                    string removedId = change.RemovedValueIds[i];
                    index.RemoveEntry(removedId);
                }
                if (change.Kind == NeoListChangeKind.Clear)
                {
                    index.Clear();
                }
                for (int i = 0; i < change.AddedValueIds.Count; i++)
                {
                    string addedId = change.AddedValueIds[i];
                    index.UpdateEntry(addedId);
                }
                for (int i = 0; i < change.ReplacedValueIds.Count; i++)
                {
                    string replacedId = change.ReplacedValueIds[i];
                    index.UpdateEntry(replacedId);
                }
            }

            if (change.Kind == NeoListChangeKind.Replace
                && change.RemovedValueIds.Count == 0
                && change.AddedValueIds.Count == 0
                && change.ReplacedValueIds.Count == 0)
            {
                InvalidateAllIndexes();
            }
        }

        private NeoMember FindChildByIdLinear(string valueId)
        {
            foreach (NeoMember child in childMembers)
            {
                if (string.Equals(EntryValueId(child), valueId, StringComparison.Ordinal))
                {
                    return child;
                }
            }
            throw new InvalidOperationException(
                $"List member '{member.id}' reported added entry '{valueId}', but no child is materialized for it.");
        }

        private void InvalidateDerivedIndexes()
        {
            foreach (NeoRawListIndex index in derivedIndexes.Values)
            {
                index.Invalidate();
            }
            valueIdsBySetKey = null;
            setKeysByValueId = null;
        }

        private void InvalidateAllIndexes()
        {
            childrenByValueId = null;
            InvalidateDerivedIndexes();
        }

        protected Member ResolveEntryMember()
        {
            if (!client.TryGetMember(member.entryMemberId, out Member? match))
            {
                throw new System.ArgumentOutOfRangeException(
                    nameof(member.entryMemberId),
                    $"No member for {nameof(member)}.{nameof(member.entryMemberId)} {member.entryMemberId}");
            }
            // Entry substitution is lazy via the row's genericBindings stamp
            // over the collection's owner environment
            // (specs/class-generics.md Decision 9), or the declaring class's
            // environment for a declaration default. An open entry with
            // neither keeps the raw record until a stamped row binds, at
            // which point OnValueIdChainChanged re-substitutes.
            return NeoGenericResolution.SubstituteEntryMember(
                client,
                match,
                NeoGenericResolution.CollectionEntryEnv(client, member, value, valueId is null));
        }
    }

    public class NeoMemberListWritable : NeoMemberList
    {
        public NeoMemberListWritable(NeoClient client, string memberId, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, memberId, overrideValueId, ownership) { }

        public NeoMemberListWritable(NeoClient client, ListMember member, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership) { }

        protected override NeoMember CreateChild(
            NeoClient client,
            Member childMember,
            string? overrideValueId)
        {
            return CreateOwnedChild(client, childMember, overrideValueId, writableFamily: true, DeferEntryFields);
        }

        /// <summary>
        /// Appends a new entry to the end of the list. Clone-on-writes the
        /// list's own array row (shadowing the authored default at its
        /// stable id) before appending; mints + binds an empty array row
        /// first when the list has no bound value yet.
        /// </summary>
        internal void AddSerialized(NeoValueWritePayload? entryValue, NSGetterEvaluator.StoredEqualityIndex? equality = null, object? candidate = null, int candidateHash = 0)
        {
            // Commits a held script batch before the plan takes its base revision.
            ObserveChildren();
            var plan = new NeoWritePlan(client);
            try
            {
                PrepareAddSerialized(plan, entryValue, equality, candidate, candidateHash);
                plan.Commit();
            }
            catch
            {
                if (equality is not null)
                    NSGetterEvaluator.DiscardStoredEquality(client);
                throw;
            }
        }

        // Keep the reference-transfer capture out of the writers, so an entry
        // that moved nothing allocates no closure. The entry member is read
        // once the plan commits.
        private void RetargetMovedReferenceAfterCommit(
            NeoWritePlan plan, NeoValueWritePayload entryValue, string valueId, NeoValueOwnership entryOwnership)
        {
            plan.AfterCommit(() => entryValue.RetargetMovedReference(client, entryMember, valueId, entryOwnership));
        }

        internal string PrepareAddSerialized(NeoWritePlan plan, NeoValueWritePayload? entryValue, NSGetterEvaluator.StoredEqualityIndex? equality = null, object? candidate = null, int candidateHash = 0)
        {
            ObserveChildren();
            string id = PrepareAddSerializedCore(plan, entryValue, equality, candidate, candidateHash);
            ReportAddition(plan, id);
            return id;
        }

        // Newly staged rows already have their final ownership and partition.
        // They still pass the same slot checks and publish the same list event.
        internal void PrepareFreshEntry(NeoWritePlan plan, ArrayMemberValue container, string id)
        {
            ObserveChildren();
            ValidateAddition(NeoValueWritePayload.FromValueReference(id));
            NeoTypeSources.PlaceCreatedUnder(client, plan, container.id, container, member, id);
            ReportAddition(plan, id);
        }

        private void ReportAddition(NeoWritePlan plan, string id)
        {
            plan.ReportsOwnChange(this);
            plan.RefreshAfterCommit(this);
            plan.AfterNotifications(new AddedNotification(this, id));
        }

        private sealed class AddedNotification : INeoPlanCallback
        {
            private readonly NeoMemberListWritable list;
            private readonly string valueId;

            internal AddedNotification(NeoMemberListWritable list, string valueId)
            {
                this.list = list;
                this.valueId = valueId;
            }

            public void Run() => list.NotifyListChanged(new NeoListChangedArgs(
                NeoListChangeKind.Add, addedValueIds: new[] { valueId }));
        }

        private void ValidateAddition(NeoValueWritePayload? entryValue)
        {
            client.RequireStoredValue(entryMember, entryValue, $"[{Count}]", pathContainerId: valueId, pathContainerMember: member);
            client.RequireSlotAdmits(entryMember, null, member.name, entryValue, entryMember.ownerEnvironment ?? NeoGenericResolution.EmptyEnv);
            client.RequireNoGenericStaticTargets(entryMember, null, member.name, entryValue);
        }

        private string PrepareAddSerializedCore(NeoWritePlan plan, NeoValueWritePayload? entryValue, NSGetterEvaluator.StoredEqualityIndex? equality = null, object? candidate = null, int candidateHash = 0)
        {
            ValidateAddition(entryValue);
            if (IsUnordered)
            {
                return PrepareAddSerializedUnordered(plan, entryValue);
            }
            NeoTimestamp nowIso = NeoTimestamp.Now();
            NeoValueOwnership entryOwnership =
                client.ChildOwnership(entryMember, ownership);
            ArrayMemberValue parentRow = EnsureWritableArray(plan, nowIso, replacesEntries: true);

            string newValueId;
            if (entryValue?.isValueReference == true)
            {
                newValueId = client.ImportValueReference(
                    plan,
                    entryOwnership,
                    entryValue.valueId!,
                    out bool sourceMoved, requestedSlot: (parentRow.id, null));
                client.RestampAdoptedValue(plan, entryOwnership, newValueId, entryMember, parentRow);
                if (sourceMoved)
                {
                    RetargetMovedReferenceAfterCommit(plan, entryValue, newValueId, entryOwnership);
                }
            }
            else
            {
                newValueId = System.Guid.NewGuid().ToString();
                MemberValue newValueRow = MemberValueFactory.Create(
                    entryMember, entryValue?.value, newValueId, nowIso, nowIso);
                newValueRow.mapKey = client.ResolveCreatedValueMapKey(
                    entryMember,
                    parentRow.mapKey,
                    parentRow.classId);
                client.StageWritablePayloadRows(plan, entryOwnership, entryValue?.value);
                plan.Set(entryOwnership, newValueRow);
            }

            string[] currentArr = parentRow.value ?? System.Array.Empty<string>();
            string[] nextArr = new string[currentArr.Length + 1];
            System.Array.Copy(currentArr, nextArr, currentArr.Length);
            nextArr[currentArr.Length] = newValueId;
            parentRow.value = nextArr;
            parentRow.updatedAt = nowIso;
            if (equality is { Valid: true })
            {
                equality.Add(newValueId, candidate, candidateHash);
                equality.PendingEntries.Add(newValueId);
                NSGetterEvaluator.PreserveStoredEquality(equality, parentRow, plan);
            }
            plan.Set(ownership, parentRow);
            NeoTypeSources.PlaceCreatedUnder(client, plan, parentRow.id, parentRow, member, newValueId);
            return newValueId;
        }

        /// <summary>
        /// Replaces the entry at <paramref name="index"/>. Reuses the
        /// existing entry's stable id (other references to it see the
        /// change) and clone-on-writes the list's own array row only when a
        /// value-reference swap changes which id sits in the slot.
        /// </summary>
        internal void SetSerialized(int index, NeoValueWritePayload? entryValue)
        {
            ObserveChildren();
            if (IsUnordered)
            {
                throw new System.InvalidOperationException(
                    $"List member '{member.id}' is unordered; entries have no position to replace at. Remove the entry and add the replacement instead.");
            }
            client.RequireStoredValue(entryMember, entryValue, $"[{index}]", pathContainerId: valueId, pathContainerMember: member);
            client.RequireSlotAdmits(entryMember, null, member.name, entryValue, entryMember.ownerEnvironment ?? NeoGenericResolution.EmptyEnv);
            client.RequireNoGenericStaticTargets(entryMember, null, member.name, entryValue);
            if (value?.value is null || index < 0 || index >= value.value.Length)
            {
                throw new System.ArgumentOutOfRangeException(nameof(index));
            }
            var plan = new NeoWritePlan(client);
            NeoTimestamp nowIso = NeoTimestamp.Now();
            string entryValueId = value.value[index];
            NeoValueOwnership entryOwnership =
                client.ChildOwnership(entryMember, ownership);

            if (entryValue?.isValueReference == true)
            {
                string importedValueId = client.ImportValueReference(
                    plan,
                    entryOwnership,
                    entryValue.valueId!,
                    out bool sourceMoved,
                    entryValueId);
                if (sourceMoved)
                    RetargetMovedReferenceAfterCommit(plan, entryValue, importedValueId, entryOwnership);
                if (importedValueId == entryValueId)
                {
                    NeoTypeSources.PlaceCreatedUnder(client, plan, value.id, value, member, importedValueId);
                    plan.Commit();
                    return;
                }
                ArrayMemberValue parentRow = EnsureWritableArray(plan, nowIso, replacesEntries: false);
                client.RestampAdoptedValue(plan, entryOwnership, importedValueId, entryMember, parentRow);
                parentRow.value![index] = importedValueId;
                parentRow.updatedAt = nowIso;
                plan.Set(ownership, parentRow);
                NeoTypeSources.PlaceCreatedUnder(client, plan, parentRow.id, parentRow, member, importedValueId);
                client.StageUnlinkedRemovals(plan, entryOwnership, entryValueId, entryMember);
                // Inside the commit, so it merges with what the old entry heard.
                plan.AfterNotifications(() =>
                {
                    value = parentRow;
                    NeoMember previousChild = childMembers[index];
                    ReleaseChild(previousChild);
                    NeoMember replacementChild = CreateChild(
                        client, entryMember, importedValueId);
                    HoldChild(replacementChild);
                    childMembers[index] = replacementChild;
                    ForgetChildrenSource();
                    NotifyListChanged(new NeoListChangedArgs(
                        NeoListChangeKind.Replace,
                        removedValueIds: new[] { entryValueId },
                        addedValueIds: new[] { importedValueId },
                        replacedValueIds: new[] { entryValueId }));
                });
                CommitOwnChange(plan);
                return;
            }

            if (!client.TryGetValue(entryOwnership, entryValueId, out MemberValue? existing))
            {
                throw new System.InvalidOperationException(
                    $"List entry value '{entryValueId}' at index {index} not found");
            }
            MemberValue next = MemberValueFactory.Create(
                entryMember,
                entryValue?.value,
                entryValueId,
                existing.createdAt,
                nowIso);
            // A binding node keeps its stamp; the rest of its placement is
            // derived again once it is staged.
            next.genericBindings = existing.genericBindings;
            next.mapKey = existing.mapKey;
            client.StageWritablePayloadRows(plan, entryOwnership, entryValue?.value);
            client.StageInPlaceReplacement(plan, entryOwnership, next, entryMember);
            NeoTypeSources.PlaceCreatedUnder(client, plan, value.id, value, member, entryValueId);
            // Inside the commit, so it merges with the Set the entry bubbled.
            plan.AfterNotifications(() =>
            {
                NeoMember replacedChild = childMembers[index];
                ReleaseChild(replacedChild);
                NeoMember newChild = CreateChild(client, entryMember, entryValueId);
                HoldChild(newChild);
                childMembers[index] = newChild;
                NotifyListChanged(new NeoListChangedArgs(
                    NeoListChangeKind.Set,
                    replacedValueIds: new[] { entryValueId }));
            });
            CommitOwnChange(plan);
        }

        /// <summary>
        /// Removes the entry at <paramref name="index"/>. Clone-on-writes
        /// the list's own array row so the shrink shadows the authored
        /// default at its stable id, disposes the child
        /// <see cref="NeoMember"/> bound to that slot, and cascade-deletes
        /// the orphaned value graph from the writable store.
        /// </summary>
        public void RemoveAt(int index) => RemoveAt(index, null);

        internal void RemoveAt(int index, NSGetterEvaluator.StoredEqualityIndex? equality)
        {
            ObserveChildren();
            if (IsUnordered)
            {
                var entryIds = ResolveEntryValueIds();
                if (index < 0 || index >= entryIds.Count)
                {
                    throw new System.ArgumentOutOfRangeException(nameof(index));
                }
                RemoveById(entryIds[index]);
                return;
            }
            if (value?.value is null || index < 0 || index >= value.value.Length)
            {
                throw new System.ArgumentOutOfRangeException(nameof(index));
            }
            var plan = new NeoWritePlan(client);
            NeoTimestamp nowIso = NeoTimestamp.Now();
            ArrayMemberValue parentRow = EnsureWritableArray(plan, nowIso, replacesEntries: true);
            string[] currentArr = parentRow.value!;
            string removedValueId = currentArr[index];

            string[] nextArr = new string[currentArr.Length - 1];
            for (int i = 0, j = 0; i < currentArr.Length; i++)
            {
                if (i == index)
                    continue;
                nextArr[j++] = currentArr[i];
            }
            parentRow.value = nextArr;
            parentRow.updatedAt = nowIso;
            equality?.Remove(removedValueId);
            NSGetterEvaluator.PreserveStoredEquality(equality, parentRow, plan);
            plan.Set(ownership, parentRow);
            NeoValueOwnership entryOwnership = client.ChildOwnership(entryMember, ownership);
            client.StageUnlinkedRemovals(plan, entryOwnership, removedValueId, entryMember);
            CommitOwnChange(plan);
            value = parentRow;

            RefreshCommittedValue();

            NotifyListChanged(new NeoListChangedArgs(
                NeoListChangeKind.Remove,
                removedValueIds: new[] { removedValueId }));
        }

        /// <summary>
        /// Removes every entry in <paramref name="entryValueIds"/> from this
        /// ordered list with one write.
        /// </summary>
        internal void RemoveByIds(HashSet<string> entryValueIds)
        {
            ObserveChildren();
            if (IsUnordered)
            {
                throw new System.InvalidOperationException(
                    $"RemoveByIds requires an ordered list; list member '{member.id}' is unordered.");
            }
            if (entryValueIds.Count == 0 || value?.value is null)
            {
                return;
            }
            var plan = new NeoWritePlan(client);
            NeoTimestamp nowIso = NeoTimestamp.Now();
            ArrayMemberValue parentRow = EnsureWritableArray(plan, nowIso, replacesEntries: true);
            string[] currentArr = parentRow.value!;
            var kept = new List<string>(currentArr.Length);
            var removedValueIds = new List<string>(entryValueIds.Count);
            foreach (string id in currentArr)
            {
                if (entryValueIds.Contains(id))
                    removedValueIds.Add(id);
                else
                    kept.Add(id);
            }
            if (removedValueIds.Count == 0)
            {
                return;
            }
            parentRow.value = kept.ToArray();
            parentRow.updatedAt = nowIso;
            var equality = NSGetterEvaluator.CachedStoredEquality(client, ownership, parentRow.id);
            try
            {
                equality?.RemoveSetEntries(entryValueIds);
                NSGetterEvaluator.PreserveStoredEquality(equality, parentRow, plan);
                plan.Set(ownership, parentRow);
                client.StageUnlinkedRemovals(plan, client.ChildOwnership(entryMember, ownership), removedValueIds, entryMember);
                CommitOwnChange(plan);
            }
            catch
            {
                if (equality is not null)
                    equality.Valid = false;
                throw;
            }
            value = parentRow;

            RefreshCommittedValue();

            NotifyListChanged(new NeoListChangedArgs(
                NeoListChangeKind.Remove,
                removedValueIds: removedValueIds));
        }

        internal void ClearSerialized()
        {
            ObserveChildren();
            if (IsUnordered)
            {
                ClearSerializedUnordered();
                return;
            }
            if (value?.value is null || value.value.Length == 0)
            {
                return;
            }

            var plan = new NeoWritePlan(client);
            NeoTimestamp nowIso = NeoTimestamp.Now();
            ArrayMemberValue parentRow = EnsureWritableArray(plan, nowIso, replacesEntries: true);
            string[] removedValueIds = parentRow.value ?? System.Array.Empty<string>();
            if (removedValueIds.Length == 0)
            {
                return;
            }

            parentRow.value = System.Array.Empty<string>();
            parentRow.updatedAt = nowIso;
            plan.Set(ownership, parentRow);
            client.StageUnlinkedRemovals(plan, client.ChildOwnership(entryMember, ownership), removedValueIds, entryMember);
            CommitOwnChange(plan);
            value = parentRow;

            foreach (var child in childMembers)
            {
                ReleaseChild(child);
            }
            childMembers.Clear();
            ForgetChildrenSource();

            NotifyListChanged(new NeoListChangedArgs(
                NeoListChangeKind.Clear,
                removedValueIds: removedValueIds));
        }

        /// <summary>
        /// Removes the entry bound to <paramref name="entry"/> — the
        /// preferred removal verb for unordered lists (positions are
        /// meaningless); also works for ordered lists.
        /// </summary>
        public void Remove(NeoMember entry)
        {
            ObserveChildren();
            if (entry is null)
                throw new System.ArgumentNullException(nameof(entry));
            string? entryValueId = entry.value?.id;
            if (entryValueId is null)
            {
                throw new System.InvalidOperationException(
                    $"Cannot remove entry from list '{member.id}': the entry node has no bound value row.");
            }
            RemoveById(entryValueId);
        }

        /// <summary>
        /// Removes the entry whose value row is <paramref name="entryValueId"/>.
        /// For unordered lists: an authored member is subtracted with a
        /// removal tombstone in the entry ownership; an overlay-created
        /// member row is dropped along with its owned descendants.
        /// </summary>
        public void RemoveById(string entryValueId) => RemoveById(entryValueId, null);

        internal void RemoveById(string entryValueId, NSGetterEvaluator.StoredEqualityIndex? equality)
        {
            ObserveChildren();
            if (!IsUnordered)
            {
                var orderedIds = ResolveEntryValueIds();
                for (int i = 0; i < orderedIds.Count; i++)
                {
                    if (orderedIds[i] != entryValueId)
                        continue;
                    RemoveAt(i, equality);
                    return;
                }
                throw new System.ArgumentOutOfRangeException(
                    nameof(entryValueId),
                    $"Value '{entryValueId}' is not an entry of list member '{member.id}'.");
            }

            var entryIds = ResolveEntryValueIds();
            bool isEntry = false;
            foreach (var id in entryIds)
            {
                if (id != entryValueId)
                    continue;
                isEntry = true;
                break;
            }
            if (!isEntry)
            {
                throw new System.ArgumentOutOfRangeException(
                    nameof(entryValueId),
                    $"Value '{entryValueId}' is not an entry of unordered list member '{member.id}'.");
            }

            NeoValueOwnership entryOwnership =
                client.ChildOwnership(entryMember, ownership);
            RemoveUnorderedEntry(entryOwnership, entryValueId);
            ReinitializeChildren();
            NotifyListChanged(new NeoListChangedArgs(
                NeoListChangeKind.Remove,
                removedValueIds: new[] { entryValueId }));
        }

        private string PrepareAddSerializedUnordered(NeoWritePlan plan, NeoValueWritePayload? entryValue)
        {
            NeoTimestamp nowIso = NeoTimestamp.Now();
            NeoValueOwnership entryOwnership =
                client.ChildOwnership(entryMember, ownership);
            ArrayMemberValue containerRow = ResolveUnorderedContainerForAdd(plan, nowIso);
            string containerValueId = containerRow.id;
            // Storage partitions (spec §6): created member rows live in their
            // container's partition. The member row itself would inherit
            // through its containerId at the write chokepoint; payload rows
            // (owned children of the new member) have no containment edge, so
            // they are stamped here.
            string? partitionMapKey =
                client.ResolveValueRow(containerValueId)?.mapKey ?? containerRow.mapKey;
            if (partitionMapKey is not null && entryValue?.value is NeoValuePayload wrappedPayload)
            {
                foreach (var payloadRow in wrappedPayload.valueRows)
                {
                    if (!string.IsNullOrEmpty(payloadRow.mapKey))
                        continue;
                    payloadRow.mapKey = partitionMapKey;
                }
            }

            string newValueId;
            if (entryValue?.isValueReference == true)
            {
                newValueId = ImportUnorderedEntry(plan, entryOwnership, containerRow, entryValue.valueId!, out bool sourceMoved);
                NeoTypeSources.PlaceCreatedUnder(client, plan, containerValueId, containerRow, member, newValueId);
                if (sourceMoved)
                {
                    RetargetMovedReferenceAfterCommit(plan, entryValue, newValueId, entryOwnership);
                }
            }
            else
            {
                newValueId = System.Guid.NewGuid().ToString();
                MemberValue newValueRow = MemberValueFactory.Create(
                    entryMember, entryValue?.value, newValueId, nowIso, nowIso);
                newValueRow.containerId = containerValueId;
                client.StageWritablePayloadRows(plan, entryOwnership, entryValue?.value);
                plan.Set(entryOwnership, newValueRow);
                NeoTypeSources.PlaceCreatedUnder(client, plan, containerValueId, containerRow, member, newValueId);
            }

            return newValueId;
        }

        private void ClearSerializedUnordered()
        {
            var removedValueIds = new List<string>(ResolveEntryValueIds());
            if (removedValueIds.Count == 0)
                return;
            var plan = new NeoWritePlan(client);
            foreach (string id in removedValueIds)
                PrepareRemoveUnorderedEntry(plan, id);
            CommitOwnChange(plan);
            value = valueData;
            ReinitializeChildren();
            NotifyListChanged(new NeoListChangedArgs(
                NeoListChangeKind.Clear, removedValueIds: removedValueIds));
        }

        /// <summary>
        /// Whole-list assignment translated to unordered semantics: clear the
        /// current membership, then either destroy the list instance
        /// (assigning null sets the discriminator to <c>null</c>) or start a
        /// fresh present instance (<c>[]</c>) and add each referenced entry.
        /// </summary>
        internal void AssignSerialized(NeoValueWritePayload? setValue)
        {
            // Commits a held script batch before the plan takes its base revision.
            ObserveChildren();
            var plan = new NeoWritePlan(client);
            PrepareAssignSerialized(plan, setValue);
            plan.Commit();
        }

        internal void PrepareAssignSerialized(NeoWritePlan plan, NeoValueWritePayload? setValue)
        {
            ObserveChildren();
            if (!IsUnordered)
                throw new System.InvalidOperationException($"List '{member.id}' is ordered.");
            bool isNull = setValue is null || setValue.isNull;
            if (!isNull && setValue!.value is not null && setValue.value is not string[])
                throw new System.InvalidOperationException($"Unordered list '{member.id}' assignment expects entry value ids.");
            string[] requested = isNull ? System.Array.Empty<string>() : setValue!.value as string[] ?? System.Array.Empty<string>();
            var nextIds = new HashSet<string>();
            foreach (string id in requested)
                if (!nextIds.Add(id))
                    throw new System.InvalidOperationException($"List '{member.id}' contains duplicate value '{id}'.");
            var previousIds = new HashSet<string>(ResolveEntryValueIds());
            foreach (string id in previousIds)
                if (!nextIds.Contains(id))
                    PrepareRemoveUnorderedEntry(plan, id);
            NeoTimestamp now = NeoTimestamp.Now();
            ArrayMemberValue container = EnsureWritableArray(plan, now, replacesEntries: true);
            container.value = isNull ? null : System.Array.Empty<string>();
            container.updatedAt = now;
            plan.Set(ownership, container);
            foreach (string id in requested)
            {
                if (previousIds.Contains(id))
                {
                    MemberValue? retained = plan.Resolve(id);
                    if (retained is not null && retained.containerId != container.id)
                    {
                        MemberValue adopted = client.CloneRowForWrite(retained);
                        adopted.containerId = container.id;
                        plan.Set(client.ChildOwnership(entryMember, ownership), adopted);
                    }
                    continue;
                }
                PrepareAddSerializedCore(plan, NeoValueWritePayload.FromValueReference(id, null));
            }
            plan.AfterCommit(() =>
            {
                value = valueData;
                ReinitializeChildren();
            });
            plan.ReportsOwnChange(this);
            plan.AfterNotifications(() => NotifyListChanged(new NeoListChangedArgs(NeoListChangeKind.Replace)));
        }

        /// <summary>
        /// Removes one unordered member per the overlay rules: authored
        /// members (or members living in a lower overlay) get a removal
        /// tombstone in <paramref name="entryOwnership"/>; members created in
        /// that overlay are dropped with their owned descendants. Legacy
        /// inline ids (referenced from the array rather than joined) fall
        /// back to array removal + garbage collection.
        /// </summary>
        private void RemoveUnorderedEntry(NeoValueOwnership entryOwnership, string entryValueId)
        {
            var plan = new NeoWritePlan(client);
            PrepareRemoveUnorderedEntry(plan, entryValueId);
            CommitOwnChange(plan);
            value = valueData;
        }

        private static string[] WithoutEntry(string[]? entries, string removed) =>
            System.Array.FindAll(entries ?? System.Array.Empty<string>(), id => id != removed);

        internal void PrepareRemoveUnorderedEntry(NeoWritePlan plan, string entryValueId, MemberValue? resolved = null)
        {
            NeoValueOwnership entryOwnership = client.ChildOwnership(entryMember, ownership);
            MemberValue? row = resolved ?? plan.Resolve(entryValueId);
            string? listId = valueId;
            NSGetterEvaluator.Context? context = client.ActiveScriptContext;
            if (plan.HeldBy is { } batch && context is not null && row is not null && listId is not null)
            {
                batch.RemoveUnordered(ownership, entryOwnership, listId, row, member, entryMember, context);
                return;
            }
            bool joined = row?.containerId == listId
                || (client.TryResolveContainerIdForValueId(entryValueId, out string? containerId) && containerId == listId);
            if (!joined)
            {
                var container = EnsureWritableArray(plan, NeoTimestamp.Now(), replacesEntries: true);
                container.value = WithoutEntry(container.value, entryValueId);
                plan.Set(ownership, container);
            }
            bool tombstone = client.values.ContainsKey(entryValueId)
                || !plan.TryGetWritable(entryOwnership, entryValueId, out _);
            // A script can keep reading a removed entry or place the same
            // tile or object again. Detach only its membership until it returns.
            if (row is ObjectMemberValue root && (joined || root.containerId is null)
                && context is { } script && script.allocationTracker.ActiveExecutionCount > 0)
            {
                if (NSGetterEvaluator.HasClassAliases(script, entryOwnership, entryValueId)
                    || tombstone && NSGetterEvaluator.HasClassAliases(script, NeoValueOwnership.Asset, entryValueId))
                {
                    var detached = root.containerId is null ? root : root.WithContainer(null);
                    if (joined && root.containerId != null && !tombstone)
                    {
                        plan.DetachedList = this;
                        plan.DetachedSource = root;
                    }
                    plan.Set(entryOwnership, detached);
                    (plan.DetachedObjects ??= new())[entryValueId] = detached;
                    plan.AfterDetach(script.allocationTracker, entryValueId, entryOwnership, entryMember, tombstone);
                    return;
                }
            }
            // A local that a removed row backs keeps its contents as a released
            // row of its own. Without that, its cached view would keep row ids
            // that no longer resolve and read them as values.
            client.StageOwnedRemoval(plan, entryOwnership, entryValueId, entryMember, tombstone,
                context is null ? null : removed => NSGetterEvaluator.RetainRemovedOwnedAliases(plan, context, entryOwnership, removed));
        }

        /// <summary>
        /// Resolves the discriminator row an unordered Add joins against —
        /// no container write happens for an existing present list (the
        /// authored row's stable id is all membership needs). Mints + binds
        /// a fresh empty row when nothing is bound yet; throws when the list
        /// is explicitly null (adding requires a present instance).
        /// </summary>
        private ArrayMemberValue ResolveUnorderedContainerForAdd(NeoWritePlan plan, NeoTimestamp nowIso)
        {
            string? id = plan.TryGetNodeBinding(this, out string? plannedId) ? plannedId : valueId;
            var resolved = id is not null ? plan.Resolve(ownership, id) as ArrayMemberValue : value ?? valueData;
            if (resolved is not null)
            {
                if (resolved.value is null)
                {
                    throw new System.InvalidOperationException(
                        $"Unordered list member '{member.id}' (value '{resolved.id}') is null; assign an empty list before adding entries.");
                }
                return resolved;
            }
            ArrayMemberValue minted = new()
            {
                id = System.Guid.NewGuid().ToString(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = System.Array.Empty<string>(),
            };
            BindNewValue(plan, minted);
            // The freshly placed row may close generic entry references
            // the construction-time (row-less) resolution left raw.
            plan.AfterCommit(() => entryMember = ResolveEntryMember());
            return minted;
        }

        /// <summary>
        /// Returns the list's own array row guaranteed writable (a
        /// clone-on-write shadow at the stable id), minting + binding a
        /// fresh array seeded from the visible defaults when nothing is bound yet.
        /// </summary>
        /// <param name="replacesEntries">The caller assigns a new entries array rather than editing this one.</param>
        private ArrayMemberValue EnsureWritableArray(NeoWritePlan plan, NeoTimestamp nowIso, bool replacesEntries)
        {
            var writable = WritableCandidate(plan, sharesArrayEntries: replacesEntries);
            if (writable is not null)
            {
                writable.value ??= System.Array.Empty<string>();
                return writable;
            }
            ArrayMemberValue parentRow = new()
            {
                id = System.Guid.NewGuid().ToString(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = value?.value is { } defaults ? (string[])defaults.Clone() : System.Array.Empty<string>(),
            };
            BindNewValue(plan, parentRow);
            // The freshly placed row may close generic entry references
            // the construction-time (row-less) resolution left raw.
            plan.AfterCommit(() => entryMember = ResolveEntryMember());
            return parentRow;
        }
    }
}
