// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Wrapper for a Dictionary-typed member. Children are keyed by
    /// user-set strings; each child is a <see cref="NeoMember"/>
    /// for the entry member (per
    /// <see cref="DictionaryMember.entryMemberId"/>) bound to
    /// the value referenced from the dict.
    /// </summary>
    public class NeoMemberDictionary
        : NeoMember<DictionaryMember, ObjectMemberValue>,
          IEnumerable<KeyValuePair<string, NeoMember>>
    {
        protected Member entryMember;
        protected Dictionary<string, NeoMember> childMembers = new();
        private Dictionary<string, NeoMember>? keyNodes;
        private bool childrenNeedRefresh;
        private System.Action<NeoMember>? childDisposedHandler;

        private protected void ObserveChildren()
        {
            ObserveScriptWrites();
            if (childrenNeedRefresh)
                ReinitializeChildren();
        }

        private protected override void OnWatched()
        {
            foreach (var child in childMembers.Values)
                child.WatchSubtree();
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

        private void ChildDisposed(NeoMember child) => childrenNeedRefresh = true;

        protected internal override void HandleChildChanged(NeoMember changed, NeoMember child)
        {
            // A map mutation stages both its own row and the changed entry.
            // The mutator raises one change once all keys and values are current.
            if (client.PublishingPlan?.IsReportingOwnChange(this) != true)
                NotifyChanged();
        }

        /// <summary>
        /// The (stamp-substituted) entry member children are constructed
        /// from. Exposed for <see cref="NeoGenericBindings"/> so collection
        /// codecs can resolve entry codecs before any entry node exists.
        /// </summary>
        internal Member EntryMember => entryMember;

        public NeoMemberDictionary(NeoClient client, string memberId, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, memberId, overrideValueId, ownership)
        {
            entryMember = ResolveEntryMember();
            ReinitializeChildren();
        }

        public NeoMemberDictionary(NeoClient client, DictionaryMember member, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership)
        {
            entryMember = ResolveEntryMember();
            ReinitializeChildren();
        }

        protected virtual NeoMember CreateChild(
            NeoClient client,
            Member childMember,
            string? overrideValueId)
        {
            return CreateOwnedChild(client, childMember, overrideValueId, writableFamily: false);
        }

        internal IEqualityComparer<T> DictionaryComparer<T>()
        {
            ObserveChildren();
            var context = client.CreateGetterContext(ownership);
            context.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, context));
            return NSGetterEvaluator.HostComparer<T>(value, NSGetterEvaluator.DictionaryKeyType(member, client, value), ownership, context);
        }

        internal NeoMember KeyNode(string slot)
        {
            ObserveChildren();
            keyNodes ??= new Dictionary<string, NeoMember>();
            if (keyNodes.TryGetValue(slot, out NeoMember? node) && !node.isDisposed)
                return node;
            var keyMember = client.TryResolveDictionaryKeyMember(member, value)
                ?? throw new System.InvalidOperationException($"Dictionary '{member.id}' does not store key rows.");
            // Read through the same storage family as the value. Forcing the
            // asset family loses keys created in Session or Save.
            node = CreateChild(client, keyMember, slot);
            HoldChild(node);
            keyNodes[slot] = node;
            return node;
        }

        private protected void ReleaseKey(string slot)
        {
            if (keyNodes is not null && keyNodes.Remove(slot, out var key))
                ReleaseChild(key);
        }

        private protected string? EqualityKey(object key, out NSGetterEvaluator.StoredEqualityIndex? index,
            out NSGetterEvaluator.Context? context, out object candidate)
        {
            if (key is null)
                throw new System.ArgumentNullException(nameof(key));
            index = null;
            context = null;
            candidate = key;
            if (member.KeyKind != NeoDictionaryKeyKind.Value && value?.comparer is null)
                return key is string text && childMembers.ContainsKey(text) ? text : null;
            context = client.CreateGetterContext(ownership);
            context.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, context));
            if (client.TryResolveDictionaryKeyMember(member, value) is { } keyMember)
            {
                var type = NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, keyMember,
                    keyMember.ownerEnvironment ?? NeoGenericResolution.EmptyEnv, new HashSet<string>(),
                    NeoNSFunctionRuntime.BindingTypeProjection.Stored);
                candidate = NeoScriptValueMarshaller.Normalize(client, ownership, key, type, context, "dictionary key")
                    ?? throw new System.ArgumentNullException(nameof(key));
            }
            return value is { } row
                ? NSGetterEvaluator.StoredDictionaryKey(row, ownership, candidate, context, out index, member)
                : null;
        }

        internal bool TryGetByKey(object key, [NotNullWhen(true)] out NeoMember? child)
        {
            ObserveChildren();
            if (EqualityKey(key, out _, out _, out _) is { } slot)
                return childMembers.TryGetValue(slot, out child);
            child = null;
            return false;
        }

        public NeoMember this[string key]
        {
            get
            {
                return TryGetByKey(key, out var child) ? child : throw new KeyNotFoundException();
            }
        }

        private Dictionary<string, NeoMember> VisibleChildren()
        {
            ObserveChildren();
            if (member.KeyKind != NeoDictionaryKeyKind.Value || value is not { } row)
                return childMembers;
            var index = NSGetterEvaluator.CachedStoredEquality(client, ownership, row.id);
            if (index is null)
            {
                var context = client.CreateGetterContext(ownership);
                context.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, context));
                index = NSGetterEvaluator.DictionaryIndex(row, ownership, member, context);
            }
            if (index.VisibleKeys is not { } visible || visible.Count == childMembers.Count)
                return childMembers;
            var result = new Dictionary<string, NeoMember>(visible.Count);
            foreach (var pair in childMembers)
            {
                if (visible.ContainsKey(pair.Key))
                    result.Add(pair.Key, pair.Value);
            }
            return result;
        }

        public int Count => VisibleChildren().Count;

        public bool ContainsKey(string key)
        {
            ObserveChildren();
            return EqualityKey(key, out _, out _, out _) is not null;
        }

        public bool TryGet<TNeoMember>(string key, [NotNullWhen(true)] out TNeoMember? outMember)
            where TNeoMember : NeoMember
        {
            if (TryGetByKey(key, out var check) && check is TNeoMember match)
            {
                outMember = match;
                return true;
            }
            outMember = null;
            return false;
        }

        public IEnumerator<KeyValuePair<string, NeoMember>> GetEnumerator()
        {
            return VisibleChildren().GetEnumerator();
        }

        internal Dictionary<string, NeoMember>.Enumerator ChildEnumerator()
        {
            return VisibleChildren().GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        protected override void Initialize(ObjectMemberValue value)
        {
            base.Initialize(value);
            // entryMember isn't set yet on the first base-ctor pass;
            // ReinitializeChildren runs after the derived ctor wires it.
        }

        protected override void RefreshValueIdChain()
        {
            base.RefreshValueIdChain();
            // The newly-bound row may carry a genericBindings stamp the
            // construction-time row lacked — re-substitute the entry
            // member before re-walking children.
            entryMember = ResolveEntryMember();
            // The new bound value may have a different keyset — re-walk
            // children so disposed-orphans get released and new keys
            // get nodes.
            ReinitializeChildren();
        }

        public override void Dispose()
        {
            if (!BeginDisposeChildren())
                return;
            if (keyNodes is not null)
                DisposeChildren(keyNodes);
            DisposeChildren(childMembers);
            childMembers.Clear();
            base.Dispose();
        }

        protected void ReinitializeChildren()
        {
            childrenNeedRefresh = false;
            if (keyNodes is not null)
            {
                foreach (string slot in new List<string>(keyNodes.Keys))
                {
                    if (value?.value?.ContainsKey(slot) != true || keyNodes[slot].isDisposed)
                        ReleaseKey(slot);
                }
            }
            var previousChildren = childMembers;
            childMembers = new();
            if (value?.value is null)
            {
                DisposeChildren(previousChildren);
                return;
            }
            foreach (var kvp in value.value)
            {
                if (previousChildren.TryGetValue(kvp.Key, out NeoMember? existing)
                    && !existing.isDisposed
                    && existing.member.id == entryMember.id
                    && (existing.overrideValueId == kvp.Value
                        || existing.value?.id == kvp.Value))
                {
                    childMembers[kvp.Key] = existing;
                    previousChildren.Remove(kvp.Key);
                    continue;
                }
                var child = CreateChild(client, entryMember, kvp.Value);
                HoldChild(child);
                childMembers[kvp.Key] = child;
            }
            DisposeChildren(previousChildren);
        }

        // Over the pairs: a dictionary's Values view is an allocation of its own.
        private void DisposeChildren(Dictionary<string, NeoMember> children)
        {
            foreach (var pair in children)
                ReleaseChild(pair.Value);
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

    public class NeoMemberDictionaryWritable : NeoMemberDictionary
    {
        public NeoMemberDictionaryWritable(NeoClient client, string memberId, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, memberId, overrideValueId, ownership) { }

        public NeoMemberDictionaryWritable(NeoClient client, DictionaryMember member, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership) { }

        protected override NeoMember CreateChild(
            NeoClient client,
            Member childMember,
            string? overrideValueId)
        {
            return CreateOwnedChild(client, childMember, overrideValueId, writableFamily: true);
        }

        // Keep the reference-transfer capture out of SetSerialized, so a write
        // that moved nothing allocates no closure. The entry member is read
        // once the plan commits.
        private void RetargetMovedReferenceAfterCommit(
            NeoWritePlan plan, NeoValueWritePayload setValue, string valueId, NeoValueOwnership entryOwnership)
        {
            plan.AfterCommit(() => setValue.RetargetMovedReference(client, entryMember, valueId, entryOwnership));
        }

        /// <summary>
        /// Sets the dictionary entry under <paramref name="suppliedKey"/>.
        /// Updates an existing entry in place; otherwise creates a
        /// fresh entry value, links it under the parent's value-map,
        /// and re-saves the parent. If the parent itself has no
        /// stored value yet, materialises one first.
        /// </summary>
        internal void SetSerialized(object suppliedKey, NeoValueWritePayload? setValue, bool addOnly = false)
        {
            ObserveChildren();
            string? existingKey = EqualityKey(suppliedKey, out var equality, out var context, out object candidate);
            if (addOnly && existingKey is not null)
                throw new System.ArgumentException($"An item with the same key has already been added. Key: {suppliedKey}");
            int candidateHash = equality?.ProbeHash ?? 0;
            candidate = equality?.ProbeValue ?? candidate;
            client.RequireStoredValue(entryMember, setValue, $"[{suppliedKey}]", pathContainerId: valueId, pathContainerMember: member);
            client.RequireSlotAdmits(entryMember, null, member.name, setValue, entryMember.ownerEnvironment ?? NeoGenericResolution.EmptyEnv);
            client.RequireNoGenericStaticTargets(entryMember, null, member.name, setValue);
            var plan = new NeoWritePlan(client);
            NeoTimestamp nowIso = NeoTimestamp.Now();
            NeoValueOwnership entryOwnership = client.ChildOwnership(entryMember, ownership);
            ObjectMemberValue parentRow = EnsureWritableObject(plan, nowIso);
            bool createKey = existingKey is null && member.KeyKind == NeoDictionaryKeyKind.Value;
            string key = existingKey ?? (createKey
                ? NeoGeneratedTypesSupport.MaterializeDictionaryKey(plan, ownership, parentRow, member, candidate, context!)
                : (string)suppliedKey);
            parentRow.value!.TryGetValue(key, out string? previousId);
            MemberValue? previous = previousId is null ? null : plan.Resolve(entryOwnership, previousId);
            string nextId;
            if (setValue?.isValueReference == true)
            {
                nextId = client.ImportValueReference(plan, entryOwnership, setValue.valueId!, out bool sourceMoved, previousId, requestedSlot: (parentRow.id, key));
                if (nextId == previousId)
                    return;
                client.RestampAdoptedValue(plan, entryOwnership, nextId, entryMember, parentRow);
                if (sourceMoved)
                    RetargetMovedReferenceAfterCommit(plan, setValue, nextId, entryOwnership);
            }
            else
            {
                nextId = previous?.id ?? System.Guid.NewGuid().ToString();
                MemberValue next = MemberValueFactory.Create(entryMember, setValue?.value, nextId, previous?.createdAt ?? nowIso, nowIso);
                next.genericBindings = previous?.genericBindings;
                next.mapKey = previous?.mapKey ?? client.ResolveCreatedValueMapKey(entryMember, parentRow.mapKey, parentRow.classId);
                client.StageWritablePayloadRows(plan, entryOwnership, setValue?.value);
                client.StageInPlaceReplacement(plan, entryOwnership, next, entryMember);
            }
            parentRow.value[key] = nextId;
            parentRow.updatedAt = nowIso;
            try
            {
                if (equality is { Valid: true })
                {
                    if (existingKey is null)
                        equality.Add(key, candidate, candidateHash);
                    NSGetterEvaluator.PreserveStoredEquality(equality, parentRow, plan);
                }
                plan.Set(ownership, parentRow);
                NeoTypeSources.PlaceCreatedUnder(client, plan, parentRow.id, parentRow, member, nextId);
                if (createKey)
                    NeoTypeSources.PlaceCreatedUnder(client, plan, parentRow.id, parentRow, member, key);
                if (previousId is not null && previousId != nextId)
                    client.StageUnlinkedRemovals(plan, entryOwnership, previousId, entryMember);
                CommitOwnChange(plan);
            }
            catch
            {
                NSGetterEvaluator.DiscardStoredEquality(client);
                throw;
            }
            value = parentRow;
            if (childMembers.TryGetValue(key, out NeoMember? previousChild))
                ReleaseChild(previousChild);
            var nextChild = CreateChild(client, entryMember, nextId);
            HoldChild(nextChild);
            childMembers[key] = nextChild;
            NotifyChanged();
        }

        public void Remove(string key) => RemoveSerialized(key);

        internal bool RemoveSerialized(object suppliedKey)
        {
            ObserveChildren();
            if (EqualityKey(suppliedKey, out var equality, out _, out _) is not { } key)
                return false;
            NeoTimestamp nowIso = NeoTimestamp.Now();

            // Clone-on-write the dict row (shadowing the authored default at
            // its stable id) and drop the key.
            var plan = new NeoWritePlan(client);
            ObjectMemberValue parentRow = EnsureWritableObject(plan, nowIso);
            string removedValueId = parentRow.value![key];
            parentRow.value.Remove(key);
            parentRow.updatedAt = nowIso;
            try
            {
                equality?.Remove(key);
                NSGetterEvaluator.PreserveStoredEquality(equality, parentRow, plan);
                plan.Set(ownership, parentRow);
                NeoValueOwnership entryOwnership = client.ChildOwnership(entryMember, ownership);
                client.StageUnlinkedRemovals(plan, entryOwnership, removedValueId, entryMember);
                if (client.TryResolveDictionaryKeyMember(member, parentRow) is { } keyMember)
                    client.StageUnlinkedRemovals(plan, client.ChildOwnership(keyMember, ownership), key, keyMember);
                CommitOwnChange(plan);
            }
            catch
            {
                NSGetterEvaluator.DiscardStoredEquality(client);
                throw;
            }
            value = parentRow;

            ReleaseKey(key);
            // Dispose the child node (recursive — its own Dispose
            // disposes any grandchildren) and drop our reference.
            if (childMembers.TryGetValue(key, out NeoMember? child))
            {
                ReleaseChild(child);
                childMembers.Remove(key);
            }

            NotifyChanged();
            return true;
        }

        internal void ClearSerialized()
        {
            ObserveChildren();
            if (value?.value is not { Count: > 0 })
                return;
            var plan = new NeoWritePlan(client);
            var parentRow = EnsureWritableObject(plan, NeoTimestamp.Now());
            var removed = new List<string>(parentRow.value!.Values);
            var keyMember = client.TryResolveDictionaryKeyMember(member, parentRow);
            var removedKeys = keyMember is null ? null : new List<string>(parentRow.value.Keys);
            parentRow.value.Clear();
            plan.Set(ownership, parentRow);
            if (removedKeys is not null)
                client.StageUnlinkedRemovals(plan, client.ChildOwnership(keyMember!, ownership), removedKeys, keyMember!);
            foreach (string id in removed)
                client.StageUnlinkedRemovals(plan, client.ChildOwnership(entryMember, ownership), id, entryMember);
            CommitOwnChange(plan);
            value = parentRow;
            ReinitializeChildren();
            NotifyChanged();
        }

        internal override void BindChildValueId(NeoWritePlan plan, NeoMember child, string childValueId)
        {
            string? key = null;
            foreach (var pair in childMembers)
            {
                if (ReferenceEquals(pair.Value, child))
                {
                    key = pair.Key;
                    break;
                }
            }
            if (key is null)
            {
                throw new System.InvalidOperationException(
                    $"Cannot bind a child value on Dictionary '{member.id}': child is not a registered entry.");
            }
            NeoTimestamp nowIso = NeoTimestamp.Now();
            ObjectMemberValue parentRow = EnsureWritableObject(plan, nowIso);
            parentRow.value![key] = childValueId;
            parentRow.updatedAt = nowIso;
            NSGetterEvaluator.PreserveStoredEquality(NSGetterEvaluator.CachedStoredEquality(client, ownership, parentRow.id), parentRow, plan);
            plan.Set(ownership, parentRow);
            NeoTypeSources.PlaceCreatedUnder(client, plan, parentRow.id, parentRow, member, childValueId);
            // The bound child reports its own change.
            plan.ReportsOwnChange(this);
            plan.AfterCommit(() =>
            {
                value = parentRow;
                ReinitializeChildren();
            });
        }

        /// <summary>
        /// Returns the dictionary's own object row guaranteed writable (a
        /// clone-on-write shadow at the stable id), minting + binding a
        /// fresh row through the parent when nothing is bound yet. The freshly
        /// minted row is seeded from the currently-effective map (the authored
        /// default's entries), NOT an empty map — otherwise Remove/Clear would
        /// index keys the caller can see but the fresh row lacks (throwing
        /// KeyNotFoundException), and an overwrite of one key would silently
        /// drop the sibling default entries.
        /// </summary>
        private ObjectMemberValue EnsureWritableObject(NeoWritePlan plan, NeoTimestamp nowIso)
        {
            var writable = WritableCandidate(plan);
            if (writable is not null)
            {
                writable.value ??= new Dictionary<string, string>();
                return writable;
            }
            ObjectMemberValue parentRow = new()
            {
                id = System.Guid.NewGuid().ToString(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = value?.value is null
                    ? new Dictionary<string, string>()
                    : new Dictionary<string, string>(value.value),
            };
            BindNewValue(plan, parentRow);
            // The freshly placed row may close generic entry references
            // the construction-time (row-less) resolution left raw.
            plan.AfterCommit(() => entryMember = ResolveEntryMember());
            return parentRow;
        }
    }
}
