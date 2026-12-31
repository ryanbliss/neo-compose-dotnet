// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        private AuthoredValueInferenceIndex? authoredValueInferenceIndex;

        private string[] OrderedCommittedParents(NeoValueOwnership ownership, string childId, IReadOnlyDictionary<string, MemberValue> rows)
        {
            NeoClient owner = PlacementIndexOwner(ownership);
            owner.EnsureWritablePlacementParents();
            var edges = owner.Edges(ownership);
            if (edges.Ordered.TryGetValue(childId, out var ordered))
                return ordered;
            object? parents = edges.Parents.GetValueOrDefault(childId);
            // A staged parent can make the candidate set ambiguous while the
            // committed store still has zero or one parent. Neither needs sorting.
            if (parents is string single)
                return edges.Ordered[childId] = new[] { single };
            if (parents is not HashSet<string> set || set.Count == 0)
                return Array.Empty<string>();
            if (set.Count == 1)
                return edges.Ordered[childId] = new[] { NeoCollections.Only(set) };
            int count = set.Count;
            var result = new List<string>(count);
            foreach (string id in rows.Keys)
                if (HasPlacementParent(parents, id))
                {
                    result.Add(id);
                    if (result.Count == count)
                        break;
                }
            return edges.Ordered[childId] = result.ToArray();
        }

        // Authored rows are immutable between partition/schema changes.
        // Writable parent edges are maintained by the shared write path.
        private AuthoredValueInferenceIndex ValueInferenceIndex =>
            authoredValueInferenceIndex ??= new AuthoredValueInferenceIndex(data);

        // Ownership belongs to the loaded schema, so clients of one export
        // share the groups. Only the target of each binding can change between
        // reachability walks.
        private IReadOnlyList<Member> StaticMembers(NeoValueOwnership ownership)
        {
            Dictionary<NeoValueOwnership, List<Member>> groups;
            lock (authoredIndexes)
                groups = authoredIndexes.staticMembers ??= GroupStaticMembers();
            return groups.TryGetValue(ownership, out var entries) ? entries : Array.Empty<Member>();
        }

        private Dictionary<NeoValueOwnership, List<Member>> GroupStaticMembers()
        {
            var groups = new Dictionary<NeoValueOwnership, List<Member>>();
            foreach (var member in data.members.Values)
            {
                if (member.Modifier != NeoMemberModifierKind.Static || NeoExtensionRuntime.Descriptor(member) is not null)
                    continue;
                var scope = ResolveStaticOwnership(member);
                if (!groups.TryGetValue(scope, out var group))
                    groups.Add(scope, group = new List<Member>());
                group.Add(member);
            }
            return groups;
        }

        /// <summary>Whether <see cref="InferMemberParents"/> reads only committed parent edges.</summary>
        internal bool InfersCommittedParents => candidateReplay is null && candidateReadPlan is null;

        /// <summary>Indexed parents plus those staged by the active read candidate or replay.</summary>
        private void CollectInferredParentCandidates(string childId, HashSet<string> candidates)
        {
            CollectPlacementParents(childId, candidates);
            CollectStagedParentCandidates(childId, candidates);
        }

        private void CollectStagedParentCandidates(string childId, HashSet<string> candidates)
        {
            if (candidateReadPlan is null)
                return;
            candidateReadPlan.CollectParentCandidates(childId, candidates);
            candidateReplay?.CollectParents(childId, candidates);
        }

        // Reuse the owner index only for the exact published row. A staged
        // replacement can have the same id but different entries.
        private bool ArrayHolds(ArrayMemberValue array, string child)
        {
            if (array.value is not { } entries)
                return false;
            if (entries.Length > 16 && array.comparer == null)
            {
                string id = array.id;
                if (ReferenceEquals(array, saveData.values.GetValueOrDefault(id)))
                    return HasPlacementParent(IndexedPlacementParents(NeoValueOwnership.Save, child), id);
                if (ReferenceEquals(array, sessionData.values.GetValueOrDefault(id)))
                    return HasPlacementParent(IndexedPlacementParents(NeoValueOwnership.Session, child), id);
                if (ReferenceEquals(array, userSource.userData.values.GetValueOrDefault(id)))
                    return HasPlacementParent(IndexedPlacementParents(NeoValueOwnership.User, child), id);
                if (ReferenceEquals(array, data.values.GetValueOrDefault(id)))
                    return HasIndexedChildReference(id, array, ResolveAuthoredOwnership(id, array), child);
                if (candidateReadPlan?.IndexesEntry(array, child) == true)
                    return true;
            }
            return Array.IndexOf(entries, child) >= 0;
        }

        /// <summary>Whether an indexed parent places the row through a field or collection entry.</summary>
        internal bool HasFieldOrEntryPlacementParent(string childId)
        {
            // Shared reference targets can have thousands of indexed parents. A
            // single live field or entry settles the question, even during replay.
            if (HasIndexedParent(NeoValueOwnership.Save) || HasIndexedParent(NeoValueOwnership.Session)
                || HasIndexedParent(NeoValueOwnership.User))
                return true;
            if (ValueInferenceIndex.Parents.TryGetValue(childId, out var authored))
                foreach (var parent in authored)
                    if (PlacesChild(parent.Key))
                        return true;
            if (TryResolveVirtualPlacement(childId, out var placement) && PlacesChild(placement.parentValueId))
                return true;
            if (candidateReadPlan is null)
                return false;
            HashSet<string> staged = RentIdSet();
            try
            {
                CollectStagedParentCandidates(childId, staged);
                foreach (string parentId in staged)
                    if (PlacesChild(parentId))
                        return true;
                return false;
            }
            finally
            {
                ReturnIdSet(staged);
            }

            bool HasIndexedParent(NeoValueOwnership ownership)
            {
                object? indexed = IndexedPlacementParents(ownership, childId);
                if (indexed is string parent)
                    return PlacesChild(parent);
                if (indexed is HashSet<string> parents)
                    foreach (string id in parents)
                        if (PlacesChild(id))
                            return true;
                return false;
            }

            bool PlacesChild(string parentId) =>
                TryGetValue(parentId, out MemberValue? parent)
                && (parent is ObjectMemberValue obj && (obj.StoresChild(childId)
                        || obj.HasField(childId) && TryInferMemberForValueId(parentId, out Member? owner)
                            && TryResolveDictionaryKeyMember(owner, parent) is not null)
                    || parent is ArrayMemberValue array && ArrayHolds(array, childId));
        }

        // During a full replay most children have only authored parents.
        // Check the live stores before building a candidate set. A writable
        // overlay can also name a child through a variant argument, which
        // the writable reverse index does not include.
        private IEnumerable<KeyValuePair<string, MemberValue>> ReplayInferenceParents(string childId)
        {
            if (!isInitializingVirtualInstanceValues || !InfersCommittedParents)
                return InferMemberParents(childId);

            // Keep the same point of first indexing and flush any held
            // replay parent before inspecting the reverse edges.
            EnsureWritablePlacementParents();
            if (!ReferenceEquals(userSource, this))
                userSource.EnsureWritablePlacementParents();
            ValueInferenceIndex.Parents.TryGetValue(childId, out var parents);
            if (sessionData.values.Count != 0 || saveData.values.Count != 0 || userSource.userData.values.Count != 0)
            {
                if (sessionData.values.Count != 0 && Edges(NeoValueOwnership.Session).Parents.ContainsKey(childId)
                    || saveData.values.Count != 0 && Edges(NeoValueOwnership.Save).Parents.ContainsKey(childId)
                    || userSource.userData.values.Count != 0 && userSource.Edges(NeoValueOwnership.User).Parents.ContainsKey(childId)
                    || TryResolveVirtualPlacement(childId, out _))
                    return InferMemberParents(childId);
                if (parents is not null)
                    foreach (var parent in parents)
                        if (sessionData.values.ContainsKey(parent.Key) || saveData.values.ContainsKey(parent.Key)
                            || userSource.userData.values.ContainsKey(parent.Key))
                            return InferMemberParents(childId);
            }
            IEnumerable<KeyValuePair<string, MemberValue>> result =
                parents is null ? Array.Empty<KeyValuePair<string, MemberValue>>() : parents;
            if (VerifiesReplayShortcuts && !SameParents(result, InferMemberParents(childId)))
                throw new InvalidOperationException($"Authored inference missed a parent of '{childId}'.");
            return result;
        }

        private static bool SameParents(IEnumerable<KeyValuePair<string, MemberValue>> expected,
            IEnumerable<KeyValuePair<string, MemberValue>> actual)
        {
            using var cursor = actual.GetEnumerator();
            foreach (var pair in expected)
                if (!cursor.MoveNext() || !pair.Equals(cursor.Current))
                    return false;
            return !cursor.MoveNext();
        }

        internal IEnumerable<KeyValuePair<string, MemberValue>> InferMemberParents(string childId)
        {
            HashSet<string> candidates = RentIdSet();
            try
            {
                CollectInferredParentCandidates(childId, candidates);
                // A committed read finds a writable parent only in the store
                // itself, so a store holding no candidate yields none.
                if (candidateReadPlan is not null || HoldsAny(sessionData.values, candidates))
                    foreach (var pair in IndexedWritableParents(childId, NeoValueOwnership.Session, sessionData.values, candidates))
                        yield return pair;
                if (candidateReadPlan is not null || HoldsAny(saveData.values, candidates))
                    foreach (var pair in IndexedWritableParents(childId, NeoValueOwnership.Save, saveData.values, candidates))
                        yield return pair;
                if (candidateReadPlan is not null || HoldsAny(userSource.userData.values, candidates))
                    foreach (var pair in IndexedWritableParents(childId, NeoValueOwnership.User, userSource.userData.values, candidates))
                        yield return pair;
                if (ValueInferenceIndex.Parents.TryGetValue(childId, out var parents))
                    foreach (var pair in parents)
                        yield return pair;
                if (candidateReadPlan is not null)
                    foreach (string id in candidates)
                        if (!sessionData.values.ContainsKey(id) && !saveData.values.ContainsKey(id)
                            && !userSource.userData.values.ContainsKey(id)
                            && !data.values.ContainsKey(id)
                            && !TryGetWritableValue(NeoValueOwnership.Session, id, out MemberValue? _)
                            && !TryGetWritableValue(NeoValueOwnership.Save, id, out MemberValue? _)
                            && !TryGetWritableValue(NeoValueOwnership.User, id, out MemberValue? _)
                            && ResolveValueRow(id) is MemberValue row && MightReferenceChildValueId(row, childId))
                            yield return new KeyValuePair<string, MemberValue>(id, row);
            }
            finally
            {
                ReturnIdSet(candidates);
            }
        }

        private static bool HoldsAny(Dictionary<string, MemberValue> rows, HashSet<string> ids)
        {
            if (rows.Count == 0)
                return false;
            foreach (string id in ids)
            {
                if (rows.ContainsKey(id))
                    return true;
            }
            return false;
        }

        private IEnumerable<KeyValuePair<string, MemberValue>> IndexedWritableParents(
            string childId, NeoValueOwnership ownership,
            IReadOnlyDictionary<string, MemberValue> rows, HashSet<string> candidates)
        {
            KeyValuePair<string, MemberValue>? first = null;
            foreach (string id in candidates)
            {
                MemberValue? row;
                bool found = candidateReadPlan is null
                    ? rows.TryGetValue(id, out row)
                    : TryGetWritableValue(ownership, id, out row);
                if (!found || (!HasIndexedChildReference(id, row!, ownership, childId)
                    && !MightReferenceChildValueId(row!, childId)))
                    continue;
                if (first is not null)
                {
                    // Replacements retain their store position; new staged rows
                    // and private allocations follow existing rows. Only ambiguous
                    // references need this ordered fallback.
                    foreach (string orderedId in OrderedWritableParentIds(ownership, rows, childId, candidates))
                    {
                        if (!candidates.Contains(orderedId))
                            continue;
                        found = candidateReadPlan is null
                            ? rows.TryGetValue(orderedId, out row)
                            : TryGetWritableValue(ownership, orderedId, out row);
                        if (found && (HasIndexedChildReference(orderedId, row!, ownership, childId)
                            || MightReferenceChildValueId(row!, childId)))
                            yield return new KeyValuePair<string, MemberValue>(orderedId, row!);
                    }
                    yield break;
                }
                first = new KeyValuePair<string, MemberValue>(id, row!);
            }
            if (first is not null)
                yield return first.Value;
        }

        private IEnumerable<string> OrderedWritableParentIds(
            NeoValueOwnership ownership, IReadOnlyDictionary<string, MemberValue> rows,
            string childId, HashSet<string> candidates)
        {
            object? parents = IndexedPlacementParents(ownership, childId);
            bool needsFullOrder = false;
            if (candidateReadPlan is not null)
                foreach (string id in candidates)
                    if (rows.ContainsKey(id) && !HasPlacementParent(parents, id))
                    {
                        needsFullOrder = true;
                        break;
                    }
            // A staged replacement can introduce a new parent at an existing
            // store position. Preserve the full ordering for that uncommon case.
            IEnumerable<string> committed = needsFullOrder ? rows.Keys : OrderedCommittedParents(ownership, childId, rows);
            foreach (string id in committed)
                yield return id;
            if (candidateReadPlan is null)
                yield break;
            foreach (var pair in candidateReadPlan.Rows)
                if (pair.Key.ownership == ownership && !rows.ContainsKey(pair.Key.id))
                    yield return pair.Key.id;
            if (ownership == NeoValueOwnership.Session && candidateReplay is not null)
                foreach (string id in candidateReplay.Allocations.Keys)
                    if (!rows.ContainsKey(id) && !candidateReadPlan.Rows.ContainsKey((ownership, id)))
                        yield return id;
        }

        /// <summary>
        /// A row's owner, used by grid queries and candidate replay ordering.
        /// A collection move the script batch holds pending answers first, and a collection
        /// that released the row leaves it no owner. <paramref name="stamped"/>
        /// says the owner is an unordered list holding the row by its stamp.
        /// </summary>
        internal bool TryGetGridQueryParent(string childId, [NotNullWhen(true)] out string? parentId, out bool stamped)
        {
            stamped = false;
            if (scriptWriteBatch?.TryGetEntryParent(childId, out parentId) == true)
                return parentId is not null;
            if (TryGetValue(childId, out MemberValue? child) && EffectiveContainer(child) is { Length: > 0 } containerId)
            {
                stamped = true;
                parentId = containerId;
                return true;
            }
            if (TryGetValueOwnership(childId, out NeoValueOwnership ownership)
                && ownership != NeoValueOwnership.Asset
                && TryFindOwnedParent(ownership, childId, out parentId))
                return true;
            if (TryResolveVirtualPlacement(childId, out var placement))
            {
                parentId = placement.parentValueId;
                return true;
            }
            return TryGetAuthoredOwner(childId, out parentId);
        }

        /// <summary>
        /// The authored row that owns <paramref name="childId"/>, unless a
        /// writable overlay of it has released the row. Authored rows change
        /// only with the index, so each child's owner is found once.
        /// </summary>
        private bool TryGetAuthoredOwner(string childId, [NotNullWhen(true)] out string? ownerId)
        {
            AuthoredValueInferenceIndex index = ValueInferenceIndex;
            if (!index.Owners.TryGetValue(childId, out ownerId))
            {
                if (!index.Parents.TryGetValue(childId, out var parents))
                    return false;
                ownerId = null;
                foreach (var pair in parents)
                {
                    if (OwnsChild(pair.Key, pair.Value, childId))
                    {
                        ownerId = pair.Key;
                        break;
                    }
                }
                index.Owners[childId] = ownerId;
            }
            if (ownerId is null || !TryGetValue(ownerId, out MemberValue? owner))
                return false;
            return ReferenceEquals(owner, data.values[ownerId]) || OwnsChild(ownerId, owner, childId);
        }

        private bool OwnsChild(string parentId, MemberValue parent, string childId)
        {
            Member? member = TryInferMemberForValueId(parentId, out Member? inferred) ? inferred : null;
            foreach (var link in EnumerateOwnedChildLinks(parent, member))
            {
                if (link.valueId == childId)
                    return true;
            }
            return false;
        }

        // Partial class fields stay partial recursively. Collection entries
        // are complete replacements and therefore stop this inheritance.
        private bool IsAuthoredPartialValue(string id)
        {
            if (!data.values.TryGetValue(id, out var row) || row is not ObjectMemberValue { classId: not null })
                return false;
            var index = ValueInferenceIndex;
            if (index.Partials.TryGetValue(id, out bool partial))
                return partial;
            // A malformed ownership cycle must not recurse indefinitely.
            index.Partials[id] = false;
            partial = TryInferMemberForValueId(id, out var member)
                && member is ClassMember { Payload: NeoMemberPayloadKind.Partial };
            if (!partial && index.Parents.TryGetValue(id, out var parents))
                foreach (var parent in parents)
                    if (parent.Value is ObjectMemberValue { classId: not null } && IsAuthoredPartialValue(parent.Key))
                    {
                        partial = true;
                        break;
                    }
            index.Partials[id] = partial;
            return partial;
        }

        private sealed class AuthoredValueInferenceIndex
        {
            // Only a lookup binding reads the next two, so a load that
            // resolves none does not build them.
            private readonly ProjectData data;
            private Dictionary<string, HashSet<string>>? schemaKeysByMember;
            private Dictionary<string, List<ObjectMemberValue>>? objectRowsByField;
            private readonly Dictionary<NeoValueOwnership, HashSet<string>> staticDefaults = new();

            internal HashSet<string> StaticDefaults(NeoClient client, NeoValueOwnership ownership)
            {
                if (staticDefaults.TryGetValue(ownership, out var roots))
                    return roots;
                roots = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in client.StaticMembers(ownership))
                    if (member.valueId is string id)
                        roots.Add(id);
                return staticDefaults[ownership] = roots;
            }

            internal readonly Dictionary<string, Member> Members = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, bool> Partials = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, List<Member>> MembersByValueId = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, List<KeyValuePair<string, MemberValue>>> Parents;
            // Each asked child's authored owner, or null when only references name it.
            internal readonly Dictionary<string, string?> Owners = new(StringComparer.Ordinal);

            internal Dictionary<string, HashSet<string>> SchemaKeysByMember
            {
                get
                {
                    if (schemaKeysByMember is null)
                    {
                        schemaKeysByMember = new(StringComparer.Ordinal);
                        foreach (var schemaClass in data.classes.Values)
                            foreach (var entry in schemaClass.schema)
                            {
                                if (!schemaKeysByMember.TryGetValue(entry.Value, out var keys))
                                    schemaKeysByMember[entry.Value] = keys = new(StringComparer.Ordinal);
                                keys.Add(entry.Key);
                            }
                    }
                    return schemaKeysByMember;
                }
            }

            internal Dictionary<string, List<ObjectMemberValue>> ObjectRowsByField
            {
                get
                {
                    if (objectRowsByField is null)
                    {
                        objectRowsByField = new(StringComparer.Ordinal);
                        foreach (MemberValue row in data.values.Values)
                        {
                            if (row is not ObjectMemberValue { value: { } fields } obj)
                                continue;
                            foreach (string key in fields.Keys)
                            {
                                if (!objectRowsByField.TryGetValue(key, out var rows))
                                    objectRowsByField[key] = rows = new();
                                rows.Add(obj);
                            }
                        }
                    }
                    return objectRowsByField;
                }
            }

            internal AuthoredValueInferenceIndex(ProjectData data)
            {
                this.data = data;
                Parents = new(data.values.Count, StringComparer.Ordinal);
                // Preserve the first declaration and parent iteration order used
                // by the ordinary inference path, including ambiguous references.
                foreach (Member member in data.members.Values)
                {
                    if (member.valueId != null)
                    {
                        Members.TryAdd(member.valueId, member);
                        if (!MembersByValueId.TryGetValue(member.valueId, out var declared))
                            MembersByValueId[member.valueId] = declared = new List<Member>(1);
                        declared.Add(member);
                    }
                }
                foreach (var pair in data.values)
                    IndexRow(pair);
                epoch = data.valuesEpoch;
            }

            private int epoch;

            private HashSet<string>? unresolvedKeys;

            // A newly resolved dictionary key needs its old parent's position.
            // Otherwise all added parents follow the ones we already indexed.
            internal bool Extend(IReadOnlyDictionary<string, MemberValue> added)
            {
                if (epoch != data.valuesEpoch || unresolvedKeys?.Overlaps(added.Keys) == true)
                    return false;
                foreach (var pair in added)
                    IndexRow(pair);
                Owners.Clear();
                Partials.Clear();
                objectRowsByField = null;
                epoch++;
                return true;
            }

            private void IndexRow(KeyValuePair<string, MemberValue> pair)
            {
                if (pair.Value is ObjectMemberValue obj)
                {
                    if (obj.value != null)
                        foreach (var field in obj.value)
                        {
                            if (obj.classId is null)
                            {
                                if (data.values.ContainsKey(field.Key))
                                    Add(field.Key, pair);
                                else if (data.valuePartitions.Count != 0)
                                    (unresolvedKeys ??= new(StringComparer.Ordinal)).Add(field.Key);
                            }
                            Add(field.Value, pair);
                        }
                    if (obj.constructorArgs != null)
                        foreach (JToken? argument in obj.constructorArgs.Values)
                            if (ConstructorArgumentRowId(argument) is string argumentId)
                                Add(argumentId, pair);
                }
                else if (pair.Value is ArrayMemberValue array && array.value != null)
                    foreach (string childId in array.value)
                        Add(childId, pair);
            }

            private void Add(string? childId, KeyValuePair<string, MemberValue> parent)
            {
                if (childId == null)
                    return;
                if (!Parents.TryGetValue(childId, out var parents))
                    Parents[childId] = parents = new List<KeyValuePair<string, MemberValue>>(1);
                if (parents.Count == 0 || parents[parents.Count - 1].Key != parent.Key)
                    parents.Add(parent);
            }
        }
    }
}
