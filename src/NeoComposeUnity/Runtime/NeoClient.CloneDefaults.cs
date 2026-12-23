// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // A clone copies resolved defaults as well as stored overrides. The
        // defaults stay outside writable storage, exactly as on the source.
        internal sealed class ClonedGraph
        {
            internal readonly NeoValueOwnership Ownership;
            internal ObjectMemberValue? Root;
            internal bool IdentitySensitive;
            internal readonly Dictionary<string, MemberValue> Rows = new();
            internal readonly HashSet<string> Immutable = new();
            internal readonly Dictionary<string, NeoValueOwnership> Stores = new();
            internal readonly Dictionary<string, Dictionary<string, string>> Fields = new();
            internal readonly Dictionary<string, (string parent, Member member, string path, string? key, string? identity, IdentityScope? identityScope)> Placements = new();
            internal ClonedGraph(NeoValueOwnership ownership) => Ownership = ownership;

            // Each snapshot belongs to one plan. Reuse a successful check
            // until a write or rollback changes the staged rows.
            private int verifiedVersion = -1;

            internal bool IsCurrent(NeoWritePlan plan)
            {
                if (Root is null || IdentitySensitive)
                    return false;
                if (verifiedVersion == plan.Version)
                    return true;
                foreach (var row in Rows)
                    if (!Immutable.Contains(row.Key)
                        && (!plan.Rows.TryGetValue((Stores[row.Key], row.Key), out var staged) || !ReferenceEquals(staged, row.Value)))
                        return false;
                verifiedVersion = plan.Version;
                return true;
            }
        }

        // A single clone already indexes its copied ids. Only multiple
        // copies need a union.
        private static ICollection<string>? CurrentCloneIds(NeoWritePlan plan)
        {
            if (plan.ClonedGraphs is not { } copies)
                return null;
            if (copies.Count == 1)
                return copies[0].IsCurrent(plan) ? copies[0].Rows.Keys : null;
            HashSet<string>? ids = null;
            foreach (var copy in copies)
                if (copy.IsCurrent(plan))
                    (ids ??= new()).UnionWith(copy.Rows.Keys);
            return ids;
        }

        // A flat copy needs only the source and its resolved fields. With no
        // nested ownership, generic placement or listeners, the only work is
        // to give the root and each independent field a new identity.
        private readonly Dictionary<string, FlatClone> immutableCopies = new();
        private FlatClone? FlatCloneOf(NeoValueOwnership store, ObjectMemberValue source, ClassMember declaration)
        {
            string id = source.id;
            bool asset = store == NeoValueOwnership.Asset;
            if (candidateReplay is not null || isReplayingVirtualInstance || candidateReadPlan is not null
                || TracksRowReads || scriptWriteBatch?.Touches(id) == true
                || !TryGetCommittedOwnership(id, out var committed) || store != committed)
                return null;
            // Only an authored root in the immutable store has an epoch we
            // can use across copies. A replayed field can change independently.
            bool authored = asset && ReferenceEquals(source, data.values.GetValueOrDefault(id));
            if (authored && !hasListenerSources && authoredListenerRoots.Count == 0 && PersistedData.changeListeners is not { Count: > 0 }
                && immutableCopies.TryGetValue(id, out var cached) && ReferenceEquals(cached.Source, source)
                && cached.AssetsEpoch == data.valuesEpoch && cached.Declaration.id == declaration.id)
            {
                if (cached.Inputs != null)
                    foreach (string input in cached.Inputs)
                        if (!Available(input))
                            return null;
                return cached;
            }
            if (source is not
                {
                    classId: { } classId, value: { } storedFields, genericBindings: null,
                    typeSource: null, valueType: null, copiedChangeListeners: null, comparer: null
                }
                || ResolveClassNode(classId) is { DeclaresParam: true } or { Tracked: true }
                || identitySensitiveExpansionRoots.Contains(id) || IsAuthoredPartialValue(id))
                return null;
            bool explicitFields = storedFields.Count != 0;
            Dictionary<string, string>? fields;
            if (explicitFields)
            {
                if (IsVirtualInstanceRoot(source) || source.constructorArgs != null || source.inlineFields != null
                    || TryFootprintRoot(id, out var parent) && identitySensitiveExpansionRoots.Contains(parent))
                    return null;
                if (TryResolveVirtualClassChildren(id, out var defaults))
                    foreach (string key in defaults.Keys)
                        if (!storedFields.ContainsKey(key))
                            return null;
                fields = storedFields;
            }
            else if (!authored || !TryResolveVirtualClassChildren(id, out fields))
                return null;
            foreach (var link in EnumerateConstructorSettledAggregateLinks(source, declaration))
                return null;
            bool cacheable = authored && !explicitFields;
            List<string>? inputs = null;
            foreach (var input in EnumerateTypedConstructorReferences(source, NeoValueOwnership.Session))
            {
                // Aggregate inputs can acquire new owned rows between copies.
                if (input.type.type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary || TupleTypeInfo.From(input.type) != null)
                    cacheable = false;
                else
                    (inputs ??= new()).Add(input.id);
                if (!Available(input.id))
                    return null;
            }
            string root = authoredListenerRoots.Count == 0 && PersistedData.changeListeners is not { Count: > 0 }
                ? id : ListenerBindingRoot(id, store);
            if (HasInheritedListenerSlots(root, id, store)
                || PersistedData.changeListeners?.GetValueOrDefault(root)?.GetValueOrDefault(id) is { Count: > 0 }
                || CopiedListenerBaseline(store, id, out _) is { Count: > 0 }
                || !asset && PendingConstructionListeners(id) is { Count: > 0 })
                return null;

            var snapshot = new FlatClone(source, fields.Count) { Declaration = declaration };
            int index = 0;
            foreach (var field in fields)
            {
                if (TryResolveOwnedChildMember(source, declaration, field.Key) is not { } member
                    || member.Storage == NeoMemberStorage.Immutable || ChildOwnership(member, store) != store
                    || scriptWriteBatch?.Touches(field.Value) == true
                    || !TryGetValue(store, field.Value, out var child)
                    || child.valueType is not null || child.typeSource is not null || child.genericBindings is not null
                    || virtualFootprintByRoot.ContainsKey(child.id))
                    return null;
                bool scalar = child is BoolMemberValue or NumberMemberValue or StringMemberValue or SpriteMemberValue
                    || member is LookupMember && child is ArrayMemberValue;
                string? identity = null;
                if (explicitFields)
                {
                    // A stored leaf gets a fresh id. Collections with contents,
                    // comparer rows or unordered members need graph copying.
                    bool independent = scalar || (member, child) switch
                    {
                        (DictionaryMember, ObjectMemberValue { value.Count: 0 }) => true,
                        (ListMember list, ArrayMemberValue { value.Length: 0 }) => !IsUnorderedList(list),
                        _ => false
                    };
                    if (!independent || child.IsRemoved || child.copiedChangeListeners != null
                        || child.comparer != null || child.classId != null || child.constructorArgs != null
                        || child.containerId != null || IsVirtualInstanceRoot(child)
                        || TryResolveVirtualPlacement(child.id, out var position)
                            && (position.identityScope?.Root.Id == id || position.rootId == id))
                        return null;
                }
                else
                {
                    if (!scalar
                        || !TryResolveVirtualPlacement(child.id, out var placement) || placement.rootId != id
                        || placement.parentValueId != id || placement.schemaKey != field.Key
                        || placement.identityScope?.Id != id || placement.identity == null)
                        return null;
                    identity = placement.identity;
                }
                snapshot.Fields[index++] = (field.Key, identity, child);
            }
            snapshot.Inputs = inputs;
            if (cacheable)
            {
                snapshot.AssetsEpoch = data.valuesEpoch;
                immutableCopies[id] = snapshot;
            }
            return snapshot;

            bool Available(string input) => data.values.ContainsKey(input) && !sessionValues.ContainsKey(input)
                && scriptWriteBatch?.Touches(input) != true;
        }

        // Keep the resolved immutable inputs, including virtual constructor
        // answers. Each materialization owns its ids and mutable rows.
        internal sealed class FlatClone
        {
            internal List<string>? Inputs;
            internal int AssetsEpoch;
            internal NeoGeneratedTypesSupport.DetachedClassPlan? LocalPlan;
            internal ClassMember Declaration = null!;
            internal readonly ObjectMemberValue Source;
            internal readonly (string key, string? identity, MemberValue value)[] Fields;
            // A flat clone is either all defaults with deterministic identities
            // or all explicit rows with fresh ids. No field can mix the two.
            internal bool CanDefer => Fields.Length == 0 || Fields[0].identity != null;

            internal FlatClone(ObjectMemberValue source, int count)
            {
                Source = source;
                Fields = new (string, string?, MemberValue)[count];
            }

            private ObjectMemberValue? template;

            internal ObjectMemberValue Begin(NeoClient client, string id)
            {
                if (client.HasReplayCollision(id))
                    throw new InvalidOperationException($"Clone identity '{id}' is already in use.");
                if (template is null || !ReferenceEquals(template.inlineFields!.client, client))
                {
                    template = (ObjectMemberValue)client.FreshCopy(Source, id, clonedSpine: false);
                    template.inlineFields = new NeoGeneratedTypesSupport.InlinePlacement { client = client, clone = this };
                }
                else
                    client.NotePendingRead(Source.id);
                return template.Instantiate(id);
            }

            internal bool Expand(NeoClient client, ObjectMemberValue parent, string? requested,
                NeoValueOwnership store = NeoValueOwnership.Save, bool departed = false)
            {
                foreach (var field in Fields)
                {
                    if (requested != null ? field.key != requested : parent.Materialized!.ContainsKey(field.key))
                        continue;
                    if (field.identity == null)
                        throw new InvalidOperationException("Only default fields can expand lazily.");
                    var id = VirtualValueId(parent.id, field.identity);
                    if (client.HasReplayCollision(id))
                        throw new InvalidOperationException($"Clone identity '{id}' is already in use.");
                    var child = client.FreshCopy(field.value, id, clonedSpine: true);
                    var member = NeoGeneratedTypesSupport.ResolveRuntimeClassPlan(client, parent.classId!).membersBySchemaKey[field.key];
                    child.mapKey = client.ResolveCreatedValueMapKey(member, parent.mapKey, parent.classId);
                    client.InstallPrivate(client.ChildOwnership(member, store), child, departed);
                    parent.Materialized!.Add(field.key, id);
                    if (requested != null)
                        break;
                }
                return parent.Materialized!.Count == Fields.Length;
            }

            internal ObjectMemberValue Stage(NeoClient client, List<MemberValue> rows)
            {
                using var hash = CanDefer ? System.Security.Cryptography.SHA1.Create() : null;
                var copy = (ObjectMemberValue)client.FreshCopy(Source, NeoGeneratedTypesSupport.NewRowId(), clonedSpine: false);
                if (client.HasReplayCollision(copy.id))
                    throw new InvalidOperationException($"Clone identity '{copy.id}' is already in use.");
                copy.value!.EnsureCapacity(Fields.Length);
                foreach (var field in Fields)
                {
                    var id = field.identity == null ? NeoGeneratedTypesSupport.NewRowId() : VirtualValueId(copy.id, field.identity, hash!);
                    if (client.HasReplayCollision(id))
                        throw new InvalidOperationException($"Clone identity '{id}' is already in use.");
                    copy.value[field.key] = id;
                    rows.Add(client.FreshCopy(field.value, id, clonedSpine: field.identity != null));
                }
                rows.Add(copy);
                return copy;
            }
        }

        // Only the standalone clone path calls this. A complete graph of new
        // Session identities has no old bindings or placements to invalidate,
        // just like a newly constructed graph. Copies with listener wiring,
        // replay defaults, or retained external inputs use the ordinary plan.
        private bool TryPublishFreshSessionClone(NeoWritePlan plan)
        {
            if (candidateReplay is not null || isReplayingVirtualInstance
                || plan.ClonedGraphs is not { Count: 1 })
                return false;
            ClonedGraph graph = plan.ClonedGraphs[0];
            if (graph.Ownership != NeoValueOwnership.Session || graph.Immutable.Count != 0
                || graph.Root is null || graph.IdentitySensitive || graph.Rows.Count != plan.Rows.Count)
                return false;
            foreach (var pair in plan.Rows)
                if (pair.Key.ownership != NeoValueOwnership.Session || pair.Value is null
                    || pair.Value.IsRemoved || pair.Value.copiedChangeListeners is not null
                    || pair.Value is ObjectMemberValue { classId: { } classId } && ResolveClassNode(classId).Tracked
                    || !graph.Rows.TryGetValue(pair.Key.id, out var copy) || !ReferenceEquals(pair.Value, copy)
                    || HasReplayCollision(pair.Key.id))
                    return false;
            var rows = new List<MemberValue>(plan.Rows.Count);
            foreach (var pair in plan.Rows)
            {
                MemberValue row = pair.Value!;
                if (!string.IsNullOrEmpty(row.containerId))
                    StampMapKeyForWrite(pair.Key.ownership, row);
                rows.Add(row);
            }
            PublishConstructedSessionRows(rows);
            return true;
        }

        private void CopyCloneDependencies(ClonedGraph graph, ClonedValueOccurrence copies)
        {
            string? Resolve(string id) => copies.ResolveIdentity(this, id);
            foreach (var copy in copies.Values)
            {
                string id = copy.Key.id;
                if (!graph.IdentitySensitive && identitySensitiveExpansionRoots.Count != 0
                    && (virtualFootprintByRoot.ContainsKey(id) && identitySensitiveExpansionRoots.Contains(id)
                        || TryFootprintRoot(id, out var root) && identitySensitiveExpansionRoots.Contains(root)))
                    graph.IdentitySensitive = true;
                if (graph.Immutable.Contains(copy.Value.id))
                {
                    var row = graph.Rows[copy.Value.id];
                    if (row is ObjectMemberValue { constructorArgs: { Count: > 0 } } construction)
                        RemapConstructedReferences(construction, copy.Value.member as ClassMember, Resolve);
                    if (row is DelegateMemberValue { value: { valueId: { } receiver } } selector
                        && Resolve(receiver) is { } target)
                        selector.value.valueId = target;
                    if (copy.Value.member is LookupMember && row is ArrayMemberValue { value: not null } lookup)
                        for (int index = 0; index < lookup.value.Length; index++)
                            if (Resolve(lookup.value[index]) is { } selected)
                                lookup.value[index] = selected;
                }
                if (TryResolveVirtualPlacement(id, out var slot)
                    && copies.TryResolve((slot.parentOwnership, slot.parentValueId), out var parent)
                    && graph.Rows.ContainsKey(parent!))
                    graph.Placements[copy.Value.id] = (parent!, slot.member, slot.path, slot.schemaKey, slot.identity,
                        slot.identityScope is { } scope && Resolve(scope.Root.Id) is { } copiedRoot
                            ? copies.CopyScope(scope, copiedRoot) : null);
            }
        }

        private PreparedVirtualExpansion PrepareClonedExpansion(ClonedGraph graph)
        {
            var expansion = new PreparedVirtualExpansion(graph.Root!) { RootOwnership = graph.Ownership };
            NeoValueOwnership Scope(string id) => graph.Immutable.Contains(id) ? NeoValueOwnership.Asset : graph.Stores[id];
            foreach (string id in graph.Immutable)
            {
                expansion.Values[id] = graph.Rows[id];
                expansion.Ownership[id] = NeoValueOwnership.Asset;
            }
            foreach (var fields in graph.Fields)
            {
                expansion.ClassChildren[fields.Key] = fields.Value;
                expansion.ClassParentOwnership[fields.Key] = Scope(fields.Key);
            }
            foreach (var placement in graph.Placements)
            {
                var slot = placement.Value;
                expansion.TrackPlacement(slot.parent, placement.Key, slot.member, Scope(placement.Key), Scope(slot.parent), slot.path, slot.key);
                if (slot.identityScope is not null)
                {
                    var address = expansion.Placements[placement.Key].address;
                    address.identity = slot.identity;
                    address.identityScope = slot.identityScope;
                }
            }
            expansion.Footprint.UnionWith(graph.Rows.Keys);
            return expansion;
        }
    }
}
