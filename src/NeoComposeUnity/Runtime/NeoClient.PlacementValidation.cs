// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // Edges belong to a single store. Keep both directions and their
        // cached traversal order together so each lookup uses only the row id.
        private sealed class PlacementEdges
        {
            internal readonly Dictionary<string, object> Parents = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, string[]> Children = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, string[]> Ordered = new(StringComparer.Ordinal);
        }

        private PlacementEdges[]? placementEdges;
        private PlacementEdges Edges(NeoValueOwnership scope) => placementEdges![(int)scope];

        private readonly List<string> placementChildScratch = new();

        internal static IEnumerable<string> PlacementChildIds(MemberValue row)
        {
            if (row is ObjectMemberValue { value: not null } obj)
                foreach (var pair in obj.value)
                {
                    // The index only nominates parents. Ownership is confirmed
                    // against the declaration, including for text matching a row id.
                    if (obj.classId is null)
                        yield return pair.Key;
                    yield return pair.Value;
                }
            else if (row is ArrayMemberValue { value: not null } array)
                foreach (string child in array.value)
                    yield return child;
            if (row is ObjectMemberValue { constructorArgs: { } arguments })
                foreach (var token in arguments.Values)
                    if (token?.Type == Newtonsoft.Json.Linq.JTokenType.String && (string?)token is string child)
                        yield return child;
            if (OwnedComparerValueId(row) is string comparer)
                yield return comparer;
        }

        /// <summary>
        /// P127 §9.5. The owned row of a Set's or Dictionary's authored
        /// comparer, or null for the default and a built-in comparer.
        /// </summary>
        internal static string? OwnedComparerValueId(MemberValue row) =>
            row.comparer is { kind: NeoCollectionComparerKind.Value, valueId: string valueId } ? valueId : null;

        /// <summary><see cref="PlacementChildIds"/> without its enumerator, for the per-row index.</summary>
        internal static void CollectPlacementChildIds(MemberValue row, List<string> into)
        {
            if (row is ObjectMemberValue objectRow)
            {
                foreach (var pair in new ObjectMemberValue.StoredFields(objectRow))
                {
                    if (objectRow.classId is null)
                        into.Add(pair.Key);
                    into.Add(pair.Value);
                }
                if (objectRow.constructorArgs is not null)
                    foreach (var pair in objectRow.constructorArgs)
                        if (pair.Value?.Type == JTokenType.String && (string?)pair.Value is string child)
                            into.Add(child);
            }
            else if (row is ArrayMemberValue { value: not null } array)
                into.AddRange(array.value);
            if (OwnedComparerValueId(row) is string comparer)
                into.Add(comparer);
        }

        // A replay publishes temporary rows and reclaims most of them before
        // anyone asks for their children. Hold them, in the order published,
        // until the first index read or the next write of another row. A
        // reclaimed row leaves an empty place.
        private readonly List<MemberValue?> heldReplayParents = new();
        private readonly Dictionary<string, int> heldReplayParentAt = new(StringComparer.Ordinal);

        private void IndexConstructedParent(MemberValue row)
        {
            if (placementEdges is null || (row is not (ObjectMemberValue or ArrayMemberValue) && row.comparer is null))
                return;
            if (!isReplayingVirtualInstance || replayAllocationScope is null)
            {
                IndexPlacementParent(NeoValueOwnership.Session, row);
                return;
            }
            if (heldReplayParentAt.Count == 0)
                heldReplayParents.Clear();
            heldReplayParentAt.Add(row.id, heldReplayParents.Count);
            heldReplayParents.Add(row);
        }

        private void FlushReplayParents()
        {
            if (heldReplayParentAt.Count == 0)
                return;
            // Emptied first: linking a row must not ask for this flush again.
            heldReplayParentAt.Clear();
            foreach (MemberValue? held in heldReplayParents)
            {
                if (held is not null)
                    LinkPlacementParent(NeoValueOwnership.Session, held);
            }
            heldReplayParents.Clear();
        }

        private void IndexPlacementParent(NeoValueOwnership ownership, MemberValue row)
        {
            if (placementEdges is null)
                return;
            if (heldReplayParentAt.Count != 0)
            {
                // Stamping the recipe in place only appends its argument links.
                if (ownership == NeoValueOwnership.Session
                    && heldReplayParentAt.TryGetValue(row.id, out int at)
                    && ReferenceEquals(row, heldReplayParents[at]))
                {
                    return;
                }
                FlushReplayParents();
            }
            LinkPlacementParent(ownership, row);
        }

        private void LinkPlacementParent(NeoValueOwnership ownership, MemberValue row)
        {
            // An array row's ids are its children; only a record's, or a
            // Set's with an owned comparer, are collected.
            string[]? ids = row.comparer is null ? (row as ArrayMemberValue)?.value : null;
            List<string> scratch = placementChildScratch;
            scratch.Clear();
            if (ids is null)
                CollectPlacementChildIds(row, scratch);
            IReadOnlyList<string> next = (IReadOnlyList<string>?)ids ?? scratch;
            var children = Edges(ownership).Children;
            if (!children.TryGetValue(row.id, out string[]? previous))
            {
                if (next.Count == 0)
                    return;
                // A promotion keeps its child ids. The committed array is
                // immutable, so both indexes can share it until Session drops it.
                if (ids is null && ownership == NeoValueOwnership.Save
                    && Edges(NeoValueOwnership.Session).Children.TryGetValue(row.id, out var source)
                    && source.Length == next.Count && SharedPrefix(source, null, scratch) == source.Length)
                    ids = source;
                children[row.id] = ids ?? scratch.ToArray();
                AddPlacementParents(ownership, ids, scratch, 0, next.Count, row.id);
                return;
            }
            // Relink only between the unchanged leading and trailing children,
            // so appending, popping or removing one entry of a long row touches
            // the entries that changed. Every child in previous is linked to
            // this row, so the shared ones need no relink.
            int prefix = SharedPrefix(previous, ids, scratch);
            if (prefix == previous.Length && prefix == next.Count)
                return;
            int suffix = SharedSuffix(previous, ids, scratch, prefix);
            int previousEnd = previous.Length - suffix;
            HashSet<string>? nextSet = null;
            bool few = previousEnd - prefix <= 4;
            for (int i = prefix; i < previousEnd; i++)
            {
                string child = previous[i];
                if (!HoldsChild(next, child, few, ref nextSet))
                    RemovePlacementParent(ownership, child, row.id);
            }
            AddPlacementParents(ownership, ids, scratch, prefix, next.Count - suffix, row.id);
            // Committed id arrays are never written in place, so an array
            // row's own ids are already the snapshot the next relink diffs.
            if (next.Count == 0)
                children.Remove(row.id);
            else
                children[row.id] = ids ?? scratch.ToArray();
        }

        // Indexes an id array directly; Mono calls an array's IReadOnlyList
        // indexer through an interface thunk.
        private void AddPlacementParents(NeoValueOwnership ownership, string[]? ids, List<string> collected, int from, int to, string parentId)
        {
            if (ids is not null)
            {
                for (int i = from; i < to; i++)
                    AddPlacementParent(ownership, ids[i], parentId);
                return;
            }
            for (int i = from; i < to; i++)
                AddPlacementParent(ownership, collected[i], parentId);
        }

        /// <summary>
        /// How many trailing children <paramref name="previous"/> shares with
        /// a row's children, short of the <paramref name="prefix"/> both share:
        /// its id array when it has one, else <paramref name="collected"/>.
        /// </summary>
        private static int SharedSuffix(string[] previous, string[]? ids, List<string> collected, int prefix)
        {
            int count = ids?.Length ?? collected.Count;
            int limit = Math.Min(previous.Length, count) - prefix;
            int suffix = 0;
            while (suffix < limit
                && string.Equals(
                    previous[previous.Length - 1 - suffix],
                    ids is not null ? ids[count - 1 - suffix] : collected[count - 1 - suffix],
                    StringComparison.Ordinal))
                suffix++;
            return suffix;
        }

        /// <summary>
        /// How many leading children <paramref name="previous"/> shares with a
        /// row's children: its id array when it has one, else
        /// <paramref name="collected"/>.
        /// </summary>
        internal static int SharedPrefix(string[] previous, string[]? ids, List<string> collected)
        {
            if (ids is not null)
                return SharedPrefix(previous, ids);
            int prefix = 0;
            int shared = Math.Min(previous.Length, collected.Count);
            while (prefix < shared && string.Equals(previous[prefix], collected[prefix], StringComparison.Ordinal))
                prefix++;
            return prefix;
        }

        /// <summary>
        /// How many leading ids two id arrays share. An appended array keeps
        /// the committed id instances, so an inlined identity test answers
        /// almost every entry without a call to <c>string.Equals</c>.
        /// </summary>
        internal static int SharedPrefix(string[] previous, string[] next)
        {
            if (ReferenceEquals(previous, next))
                return previous.Length;
            int prefix = 0;
            int shared = Math.Min(previous.Length, next.Length);
            while (prefix < shared
                && (ReferenceEquals(previous[prefix], next[prefix])
                    || string.Equals(previous[prefix], next[prefix], StringComparison.Ordinal)))
                prefix++;
            return prefix;
        }

        // A scan for a few probes, and a set built once past that.
        private static bool HoldsChild(IReadOnlyList<string> children, string child, bool few, ref HashSet<string>? set)
        {
            if (few)
            {
                for (int i = 0; i < children.Count; i++)
                    if (string.Equals(children[i], child, StringComparison.Ordinal))
                        return true;
                return false;
            }
            return (set ??= new HashSet<string>(children, StringComparer.Ordinal)).Contains(child);
        }

        private void AddPlacementParent(NeoValueOwnership ownership, string child, string parent)
        {
            var edges = Edges(ownership);
            if (!edges.Parents.TryGetValue(child, out object? parents))
            {
                edges.Ordered.Remove(child);
                edges.Parents[child] = parent;
            }
            else if (parents is HashSet<string> set)
            {
                if (set.Add(parent))
                    edges.Ordered.Remove(child);
            }
            else if (!string.Equals((string)parents, parent, StringComparison.Ordinal))
            {
                edges.Ordered.Remove(child);
                edges.Parents[child] = NeoCollections.Pair((string)parents, parent, StringComparer.Ordinal);
            }
        }

        private void RemovePlacementParent(NeoValueOwnership ownership, string child, string parent)
        {
            var edges = Edges(ownership);
            if (!edges.Parents.TryGetValue(child, out object? parents))
                return;
            edges.Ordered.Remove(child);
            if (parents is HashSet<string> set)
            {
                if (set.Remove(parent) && set.Count == 0)
                    edges.Parents.Remove(child);
            }
            else if (string.Equals((string)parents, parent, StringComparison.Ordinal))
                edges.Parents.Remove(child);
        }

        private void UnindexPlacementParent(NeoValueOwnership ownership, string id)
        {
            if (ownership == NeoValueOwnership.Session && heldReplayParentAt.Count != 0 && heldReplayParentAt.Remove(id, out int at))
            {
                heldReplayParents[at] = null;
                return;
            }
            if (placementEdges is null
                || !Edges(ownership).Children.Remove(id, out string[]? children))
                return;
            foreach (string child in children)
                RemovePlacementParent(ownership, child, id);
        }

        /// <summary>The children the committed placement index links from a stored row, if any.</summary>
        internal string[]? IndexedPlacementChildren(NeoValueOwnership ownership, string id)
        {
            NeoClient index = PlacementIndexOwner(ownership);
            index.EnsureWritablePlacementParents();
            return index.Edges(ownership).Children.TryGetValue(id, out string[]? children) ? children : null;
        }

        // The user client keeps the User layer's placement index (P104 §4.3).
        private NeoClient PlacementIndexOwner(NeoValueOwnership ownership) =>
            ownership == NeoValueOwnership.User ? userSource : this;

        private object? IndexedPlacementParents(NeoValueOwnership ownership, string childId)
        {
            NeoClient index = PlacementIndexOwner(ownership);
            index.EnsureWritablePlacementParents();
            return index.Edges(ownership).Parents.TryGetValue(childId, out object? parents) ? parents : null;
        }

        private void EnsureWritablePlacementParents()
        {
            FlushReplayParents();
            if (placementEdges is not null)
                return;
            placementEdges = new PlacementEdges[(int)NeoValueOwnership.User + 1];
            for (int i = 0; i < placementEdges.Length; i++)
                placementEdges[i] = new PlacementEdges();
            foreach (MemberValue row in saveData.values.Values)
                IndexPlacementParent(NeoValueOwnership.Save, row);
            foreach (MemberValue row in sessionData.values.Values)
                IndexPlacementParent(NeoValueOwnership.Session, row);
            if (ReferenceEquals(userSource, this))
                foreach (MemberValue row in userData.values.Values)
                    IndexPlacementParent(NeoValueOwnership.User, row);
        }

        internal static bool HasPlacementParent(object? parents, string parent) =>
            parents is HashSet<string> set ? set.Contains(parent) : string.Equals(parents as string, parent, StringComparison.Ordinal);

        // Each level of a recursive walk borrows its own buffer. Keep
        // the same parent sources and ordering for validation and replay.
        private readonly struct PlacementParents : IDisposable
        {
            private readonly NeoClient client;
            internal readonly List<string> Ids;

            internal PlacementParents(NeoClient client, string id)
            {
                this.client = client;
                Ids = client.RentIdList();
                client.CollectPlacementParents(id, Ids);
            }

            public void Dispose() => client.ReturnIdList(Ids);
        }

        private void CollectPlacementParents(string childId, ICollection<string> into)
        {
            EnsureWritablePlacementParents();
            Edges(NeoValueOwnership.Save).Parents.TryGetValue(childId, out object? saved);
            Edges(NeoValueOwnership.Session).Parents.TryGetValue(childId, out object? session);
            if (saved is HashSet<string> savedSet)
                foreach (string parent in savedSet)
                    into.Add(parent);
            else if (saved is string savedParent)
                into.Add(savedParent);
            if (session is HashSet<string> sessionSet)
            {
                foreach (string parent in sessionSet)
                {
                    if (!HasPlacementParent(saved, parent))
                        into.Add(parent);
                }
            }
            else if (session is string sessionParent && !HasPlacementParent(saved, sessionParent))
            {
                into.Add(sessionParent);
            }
            object? user = IndexedPlacementParents(NeoValueOwnership.User, childId);
            if (user is HashSet<string> userSet)
                foreach (string parent in userSet)
                    into.Add(parent);
            else if (user is string userParent)
                into.Add(userParent);
            if (ValueInferenceIndex.Parents.TryGetValue(childId, out var authored))
                foreach (var parent in authored)
                    into.Add(parent.Key);
            if (TryResolveVirtualPlacement(childId, out var placement))
                into.Add(placement.parentValueId);
        }

        // Caller has resolved the collection's declaration and entry storage.
        // The scoped reverse index proves the payload link without rescanning
        // a long ordered list for every scalar entry write.
        private bool HasCollectionEntryLink(NeoValueOwnership scope, string parentId, string childId, MemberValue parent)
        {
            if (scope != NeoValueOwnership.Asset && GetWritableStore(scope).values.ContainsKey(parentId))
            {
                if (IndexedPlacementParents(scope, childId) is not { } parents
                    || !HasPlacementParent(parents, parentId))
                    return false;
            }
            else if (TryResolveVirtualPlacement(childId, out var placement)
                && placement.parentValueId == parentId && placement.parentOwnership == scope)
                return true;
            else
            {
                bool found = false;
                if (ValueInferenceIndex.Parents.TryGetValue(childId, out var authored))
                    foreach (var candidate in authored)
                        if (candidate.Key == parentId)
                        {
                            found = true;
                            break;
                        }
                if (!found)
                    return false;
            }
            // Constructor argument references are candidates but not entries.
            return parent is not ObjectMemberValue record || !ConstructorArgsReference(record, childId)
                || record.StoresChild(childId);
        }

        // Every commit asks this for each row it walks past; the answer only
        // changes with the schema, which clears the cache with the class caches.
        // Each class's world kinds across its inheritance chain.
        private readonly Dictionary<string, string[]> worldKindsByClass = new(StringComparer.Ordinal);

        // A layer-link class's validated target layer, cleared with the class caches.
        internal readonly Dictionary<(string classId, bool tile), string> LayerLinkTargetByClass = new();

        internal bool HasWorldKind(string? classId, string kind) => HasWorldKind(WorldKinds(classId), kind);

        private static bool HasWorldKind(string[] kinds, string kind)
        {
            for (int i = 0; i < kinds.Length; i++)
            {
                if (kinds[i] == kind)
                    return true;
            }
            return false;
        }

        private string[] WorldKinds(string? classId)
        {
            if (string.IsNullOrEmpty(classId))
                return Array.Empty<string>();
            if (worldKindsByClass.TryGetValue(classId!, out string[]? kinds))
                return kinds;
            List<string>? found = null;
            foreach (NeoSchemaClass type in ResolveClassInheritanceChain(classId!))
                if (type.system?["worldKind"]?.ToString() is string kind)
                    (found ??= new List<string>()).Add(kind);
            kinds = found?.ToArray() ?? Array.Empty<string>();
            worldKindsByClass[classId!] = kinds;
            return kinds;
        }

        // The walk below runs on every commit. Its collections are reused
        // between commits; a validation nested inside another (a candidate
        // replay) gets its own throwaway set.
        /// <summary>
        /// Membership of long collections, as sets keyed by the array or map
        /// that holds them and built when a walk asks after one a second time:
        /// one that releases or stages N entries of it asks N times, which
        /// scans would make N², while most walks ask once.
        /// </summary>
        internal sealed class CollectionMembership
        {
            private Dictionary<object, HashSet<string>?>? sets;

            internal bool Holds(string[] ids, string id)
            {
                if (ids.Length <= 16)
                    return Scan(ids, id);
                sets ??= new Dictionary<object, HashSet<string>?>();
                if (!sets.TryGetValue(ids, out HashSet<string>? set))
                {
                    sets[ids] = null;
                    return Scan(ids, id);
                }
                if (set is null)
                    sets[ids] = set = new HashSet<string>(ids, StringComparer.Ordinal);
                return set.Contains(id);
            }

            internal bool Holds(ObjectMemberValue row, string id)
            {
                if (row.StoredCount <= 16 || row.inlineFields != null)
                    return row.StoresChild(id);
                var fields = row.Materialized!;
                sets ??= new Dictionary<object, HashSet<string>?>();
                if (!sets.TryGetValue(fields, out HashSet<string>? set))
                {
                    sets[fields] = null;
                    return fields.ContainsValue(id);
                }
                if (set is null)
                    sets[fields] = set = new HashSet<string>(fields.Values, StringComparer.Ordinal);
                return set.Contains(id);
            }

            internal void Clear() => sets?.Clear();

            // From the end: the child a commit writes is usually the one it
            // appended, and it usually shares the array's id instance, which
            // the inlined identity test answers without a call.
            private static bool Scan(string[] ids, string id)
            {
                for (int i = ids.Length - 1; i >= 0; i--)
                    if (ReferenceEquals(ids[i], id) || string.Equals(ids[i], id, StringComparison.Ordinal))
                        return true;
                return false;
            }
        }

        private sealed class WriteValidationScratch
        {
            internal readonly Queue<string> pending = new();
            internal readonly HashSet<string> writtenDescendants = new(StringComparer.Ordinal);
            internal readonly HashSet<string> visited = new(StringComparer.Ordinal);
            internal readonly HashSet<string> grids = new(StringComparer.Ordinal);
            internal readonly HashSet<string> tiles = new(StringComparer.Ordinal);
            internal readonly HashSet<string> objects = new(StringComparer.Ordinal);
            internal readonly List<string> parents = new();
            internal readonly Dictionary<string, NeoReadOnlyTileGridPrimitive> primitives = new(StringComparer.Ordinal);
            internal readonly CollectionMembership children = new();
            // Each array parent's member, which every child's edge asks for.
            internal readonly Dictionary<string, Member?> arrayMembers = new(StringComparer.Ordinal);
            // Siblings and the subsequent walk of their parent all see one
            // candidate. Never carry those answers across validation passes.
            private readonly Dictionary<string, (MemberValue? next, MemberValue? before)> parentsById = new(StringComparer.Ordinal);

            internal (MemberValue? next, MemberValue? before) Parent(NeoWritePlan plan, string id)
            {
                if (!parentsById.TryGetValue(id, out var pair))
                {
                    var next = plan.Resolve(id);
                    plan.Client.TryGetCommittedValue(id, out MemberValue? previous);
                    pair = (next, previous);
                    parentsById.Add(id, pair);
                }
                return pair;
            }

            // Every changed child of an object asks about the same three edges.
            internal readonly Dictionary<ObjectMemberValue, (string? position, string? tiles, string? children)> geometry = new();
            internal readonly List<NeoValidatedObjectRefresh> refreshes = new();
            internal readonly List<ObjectCellConflict> objectConflicts = new();
            internal bool inUse;

            internal void Clear()
            {
                pending.Clear();
                writtenDescendants.Clear();
                visited.Clear();
                grids.Clear();
                tiles.Clear();
                objects.Clear();
                parents.Clear();
                primitives.Clear();
                children.Clear();
                arrayMembers.Clear();
                parentsById.Clear();
                geometry.Clear();
                refreshes.Clear();
                objectConflicts.Clear();
            }
        }

        private readonly struct ObjectCellConflict
        {
            internal readonly string GridId;
            internal readonly string LayerId;
            internal readonly Vector2Int Cell;
            internal readonly NeoObjectPlacementRecord First;
            internal readonly NeoObjectPlacementRecord Second;

            internal ObjectCellConflict(string gridId, string layerId, Vector2Int cell, NeoObjectPlacementRecord first, NeoObjectPlacementRecord second)
            {
                GridId = gridId;
                LayerId = layerId;
                Cell = cell;
                First = first;
                Second = second;
            }
        }

        private WriteValidationScratch? writeValidationScratch;

#if NEO_COMPOSE_PROFILING
        private static readonly Unity.Profiling.ProfilerMarker ValidatePlacementsMarker = new("NeoCompose.Write.ValidatePlacements");
        private static readonly Unity.Profiling.ProfilerMarker ValidateGridMarker = new("NeoCompose.Write.ValidateGrid");
#endif
        internal void ValidateWritePlan(NeoWritePlan plan)
        {
#if NEO_COMPOSE_PROFILING
            using var sample = ValidatePlacementsMarker.Auto();
#endif
            if (plan.Rows.Count == 0 && plan.Bindings.Count == 0 || IsTemporaryReplayWrite(plan))
                return;
            WriteValidationScratch scratch;
            if (writeValidationScratch is null)
                scratch = writeValidationScratch = new WriteValidationScratch();
            else
                scratch = writeValidationScratch.inUse ? new WriteValidationScratch() : writeValidationScratch;
            scratch.inUse = true;
            try
            {
                ValidateWritePlan(plan, scratch);
            }
            finally
            {
                scratch.Clear();
                scratch.inUse = false;
            }
        }

        private bool IsTemporaryReplayWrite(NeoWritePlan plan)
        {
            if (!isReplayingVirtualInstance || replayAllocationScope is null
                || plan.Bindings.Count != 0 || plan.PlacementGridId is not null)
                return false;
            foreach (var row in plan.Rows)
                if (row.Key.ownership != NeoValueOwnership.Session
                    || !replayAllocationScope.Ids.Contains(row.Key.id)
                    || data.values.ContainsKey(row.Key.id) || TryVirtualValue(row.Key.id, out _)
                    || saveData.values.ContainsKey(row.Key.id) || userSource.userData.values.ContainsKey(row.Key.id))
                    return false;
            return true;
        }

        // Publication reports a change of store for every moved default.
        // Placement validates the moved root and explicit edits in plan.Rows.
        // RehomeVirtualExpansion retains the very same default rows and edges.
        private void EnqueuePlacementDefaults(CandidateReplay replay, Queue<string> pending, ICollection<string>? copied)
        {
            if (replay.FreshVariant)
            {
                // A new instance has its own id namespace and no previous
                // parents. Start at each world owner, which reads its complete
                // geometry, instead of climbing back from every default field.
                // An untyped object can still be a grid through its declaration.
                foreach (var pair in replay.Expansions)
                    if (pair.Value.WorldDefaults is { } seeds)
                        foreach (string id in seeds)
                            pending.Enqueue(id);
                return;
            }
            foreach (string id in replay.ChangedDefaults ?? CompareDefaults(replay))
            {
                if (copied?.Contains(id) == true)
                    continue;
                if (replay.RehomedRoots.Count != 0 && rowIndex.TryGetValue(id, out var slot)
                    && ReferenceEquals(slot.row, replay.Values[id]))
                    continue;
                pending.Enqueue(id);
            }
        }

        private void ValidateWritePlan(NeoWritePlan plan, WriteValidationScratch scratch)
        {
            // Only a fully validated, geometry-preserving conversion qualifies.
            var recolor = plan.Recolor;
            if (recolor != null && !recolor.IsCurrent(plan))
                recolor = null;
            if (recolor is { StandaloneCount: 0 })
                return;
            // Mixed batches still validate the individual rows and their
            // containment routes against the candidate placement graph.
            plan.Recolor = null;
            if (plan.ObjectInsertion is null && TryValidateCachedObjectRemoval(plan))
                return;
            var copied = CurrentCloneIds(plan);
            Queue<string> pending = scratch.pending;
            if (plan.PlacementGridId is not null)
                pending.Enqueue(plan.PlacementGridId);
            HashSet<string> writtenDescendants = scratch.writtenDescendants;
            // Pairs throughout: a dictionary's Keys or Values view allocates.
            foreach (var pair in plan.Rows)
            {
                if (copied?.Contains(pair.Key.id) == true)
                    continue;
                writtenDescendants.Add(pair.Key.id);
                pending.Enqueue(pair.Key.id);
                // The walk reaches the container of the row it resolves, unless
                // that row is an unmoved object. A shadowed write it never resolves.
                if (pair.Value is null || ReferenceEquals(plan.Resolve(pair.Key.id), pair.Value))
                    continue;
                if (!string.IsNullOrEmpty(pair.Value.containerId))
                    pending.Enqueue(pair.Value.containerId!);
            }
            foreach (var binding in plan.Bindings)
                if (binding.Value.valueId is not null)
                    pending.Enqueue(binding.Value.valueId);
            if (candidateReplay is { } replay)
                EnqueuePlacementDefaults(replay, pending, copied);
            HashSet<string> visited = scratch.visited;
            HashSet<string> grids = scratch.grids;
            HashSet<string> tiles = scratch.tiles;
            HashSet<string> objects = scratch.objects;
            List<string> parentList = scratch.parents;
            while (pending.Count > 0)
            {
                string id = pending.Dequeue();
                if (!visited.Add(id))
                    continue;
                var (candidate, previous) = scratch.Parent(plan, id);
                string[] kinds = WorldKinds(candidate?.classId);
                string? gridClass = (candidate ?? previous) is ObjectMemberValue placementOwner
                    ? NeoGeneratedTypesSupport.ResolveClassValueClassId(this, id, placementOwner) : null;
                if (HasWorldKind(gridClass, "tileGrid"))
                    grids.Add(id);
                if (HasWorldKind(kinds, "tile"))
                    tiles.Add(id);
                if (HasWorldKind(kinds, "object"))
                {
                    objects.Add(id);
                    // An object that still places as its index records changes
                    // no placement around it. The walk stops here, and the
                    // object is validated alone rather than its whole grid.
                    if (TryValidateUnmovedObject(plan, candidate, previous, scratch.refreshes))
                        continue;
                }
                if (EffectiveContainer(candidate) is { Length: > 0 } container)
                    pending.Enqueue(container);
                if (EffectiveContainer(previous) is { Length: > 0 } priorContainer)
                    pending.Enqueue(priorContainer);
                parentList.Clear();
                CollectPlacementParents(id, parentList);
                for (int parentIndex = 0; parentIndex < parentList.Count; parentIndex++)
                {
                    string parent = parentList[parentIndex];
                    if (!IsPlacementEdge(plan, scratch, parent, id))
                        continue;
                    bool written = writtenDescendants.Contains(id);
                    if (written)
                        writtenDescendants.Add(parent);
                    if (written && scratch.Parent(plan, parent).next is ObjectMemberValue owner && HasWorldKind(owner.classId, "tile"))
                    {
                        CheckFields(owner.value);
                        if (TryResolveVirtualClassChildren(parent, out var defaults))
                            CheckFields(defaults);
                        void CheckFields(Dictionary<string, string>? fields)
                        {
                            if (fields is null)
                                return;
                            foreach (var field in fields)
                                if (field.Key != "Cell" && field.Value == id)
                                    throw PlacementError("tile-instance-member", $"Tile '{parent}' cannot write instance member '{field.Key}'; only Cell is writable.");
                        }
                    }
                    pending.Enqueue(parent);
                }
                parentList.Clear();
                plan.CollectParentCandidates(id, parentList);
                for (int parentIndex = 0; parentIndex < parentList.Count; parentIndex++)
                    if (IsPlacementEdge(plan, scratch, parentList[parentIndex], id))
                        pending.Enqueue(parentList[parentIndex]);
            }
            plan.ValidatedObjectRefreshes = null;
            foreach (NeoValidatedObjectRefresh refresh in scratch.refreshes)
                if (!grids.Contains(refresh.GridValueId))
                    (plan.ValidatedObjectRefreshes ??= new()).Add(refresh);
            // These builders read rows and declarations only. Do not resolve
            // generated wrappers or populate persistent layer caches here.
            Dictionary<string, NeoReadOnlyTileGridPrimitive> primitives = scratch.primitives;
            foreach (string gridId in grids)
            {
                var candidate = NeoReadOnlyTileGridPrimitive.Resolve(this, gridId);
                candidate.PlacementGraphRetention = NeoPlacementGraphRetention.Scoped;
                primitives[gridId] = candidate;
            }
            using (ReadCandidate(plan))
            {
                foreach (string objectId in objects)
                    if (ResolveValueRow(objectId) is ObjectMemberValue obj && !obj.IsRemoved)
                        ValidateObjectFootprint(obj);
                if (TryValidateObjectRemoval(plan, grids))
                    return;
                if (plan.ObjectInsertion is not null && TryValidateObjectInsertion(plan, primitives))
                    return;
                if (TryValidateDirectTileConversions(plan, scratch, recolor))
                {
                    plan.Recolor = recolor;
                    return;
                }
                foreach (string tileId in tiles)
                    ValidateTileRow(tileId);
#if NEO_COMPOSE_PROFILING
                using var gridSample = ValidateGridMarker.Auto();
#endif
                foreach (string gridId in grids)
                    ValidateGridPlacements(plan, gridId, primitives[gridId], scratch.objectConflicts);
            }
            RejectIntroducedObjectConflicts(scratch.objectConflicts);
        }

        /// <summary>
        /// Rejects the write for an occupied cell it introduced. A conflict
        /// between two objects that both place exactly as they did before the
        /// write, under the same parent and link, such as stacked objects a
        /// save loaded, belongs to no write, so it must not fail every later
        /// one. The baseline is rebuilt from committed rows, never from a
        /// cache a candidate read could have seeded, and only when a conflict
        /// exists.
        /// </summary>
        private void RejectIntroducedObjectConflicts(List<ObjectCellConflict> conflicts)
        {
            if (conflicts.Count == 0)
                return;
            var committedLayers = new Dictionary<(string gridId, string layerId), Dictionary<string, NeoObjectPlacementRecord>>();
            foreach (ObjectCellConflict conflict in conflicts)
            {
                var key = (conflict.GridId, conflict.LayerId);
                if (!committedLayers.TryGetValue(key, out var committed))
                {
                    committed = new Dictionary<string, NeoObjectPlacementRecord>(StringComparer.Ordinal);
                    using (ReadCommitted())
                    {
                        if (ResolveValueRow(conflict.GridId) is ObjectMemberValue { IsRemoved: false })
                            foreach (var record in NeoReadOnlyTileGridPrimitive.Resolve(this, conflict.GridId).BuildObjectLayerRecords(conflict.LayerId, null))
                                committed[record.InstanceId] = record;
                    }
                    committedLayers[key] = committed;
                }
                if (PlacesAsCommitted(committed, conflict.First) && PlacesAsCommitted(committed, conflict.Second))
                    continue;
                throw PlacementError("tile-grid-object-cell-occupied", $"Object layer '{conflict.LayerId}' has objects '{conflict.First.InstanceId}' and '{conflict.Second.InstanceId}' at {conflict.Cell}.");
            }
        }

        private static bool PlacesAsCommitted(Dictionary<string, NeoObjectPlacementRecord> committed, NeoObjectPlacementRecord candidate)
        {
            if (!committed.TryGetValue(candidate.InstanceId, out var before))
                return false;
            if (before.Cell != candidate.Cell)
                return false;
            if (before.ParentObjectId != candidate.ParentObjectId)
                return false;
            if (before.SourceLayerLinkId != candidate.SourceLayerLinkId)
                return false;
            if (before.Footprint.Count != candidate.Footprint.Count)
                return false;
            for (int i = 0; i < before.Footprint.Count; i++)
            {
                if (before.Footprint[i] != candidate.Footprint[i])
                    return false;
            }
            return true;
        }

        // The parent index also contains lookup selections and constructor
        // arguments. Those are references, not containment: editing a catalog
        // or config row must not walk every world object that references it.
        // Replayed outputs are validated separately above.
        private bool IsPlacementEdge(NeoWritePlan plan, WriteValidationScratch scratch, string parentId, string childId)
        {
            var (next, previous) = scratch.Parent(plan, parentId);
            // Only the Children list contributes placements to a grid.
            // Other descendants (such as counters) still validate their own
            // writes, but cannot move anything in this grid.
            if (ReferenceEquals(next, previous) && next is ObjectMemberValue grid
                && HasWorldKind(grid.classId, "tileGrid") && grid.StoredFieldId("Children") is { } children)
                return childId == children;
            if (HasWorldKind(next?.classId ?? previous?.classId, "object"))
                return GeometryChild(next as ObjectMemberValue)
                    || !ReferenceEquals(next, previous) && GeometryChild(previous as ObjectMemberValue);
            if (TryResolveVirtualPlacement(childId, out var placement)
                && placement.parentValueId == parentId)
                return true;
            return Owns(next) || Owns(previous);

            bool GeometryChild(ObjectMemberValue? row)
            {
                if (row is null)
                    return false;
                // A deferred literal has no child row until read. Validation
                // must not add one after a removal collected the stored ids.
                if (row.inlineFields != null)
                    return StoresGeometryChild(row, childId);
                if (!scratch.geometry.TryGetValue(row, out var ids))
                {
                    ids = (ResolveClassChildRow(row, "Position")?.id,
                        ResolveClassChildRow(row, "PlacementTiles")?.id,
                        ResolveClassChildRow(row, "Children")?.id);
                    scratch.geometry.Add(row, ids);
                }
                return ids.position == childId || ids.tiles == childId || ids.children == childId;
            }

            bool Owns(MemberValue? row)
            {
                if (row is ObjectMemberValue obj)
                    return scratch.children.Holds(obj, childId)
                        || obj.classId is null && obj.HasField(childId)
                            && TryResolveDictionaryKeyMember(PlannedMember(plan, parentId), obj) is not null;
                if (row is not ArrayMemberValue { value: not null } array
                    || !scratch.children.Holds(array.value, childId))
                    return false;
                if (!scratch.arrayMembers.TryGetValue(parentId, out Member? arrayMember))
                    scratch.arrayMembers[parentId] = arrayMember = PlannedMember(plan, parentId);
                return arrayMember is ListMember;
            }
        }

        /// <summary>
        /// The member of row <paramref name="id"/>: the collection mutator
        /// behind <paramref name="plan"/> knows its own, others are inferred.
        /// </summary>
        private Member? PlannedMember(NeoWritePlan plan, string id) =>
            plan.ReportingMember(id) ?? (TryInferMemberForValueId(id, out Member? member) ? member : null);

        private void ValidateTileRow(string tileId)
        {
            if (ResolveValueRow(tileId) is not ObjectMemberValue tile || tile.IsRemoved)
                return;
            if (!TryGetClass(tile.classId!, out NeoSchemaClass? type)
                || type.IsAbstract)
                throw PlacementError("tile-class-abstract", $"Tile '{tileId}' must have a concrete class.");
            // Virtual rows include class defaults for reading. Only a physical
            // instance row stores overrides; defaults are not instance writes.
            bool stored = data.values.ContainsKey(tileId)
                || (candidateReadPlan is null
                    ? sessionData.values.ContainsKey(tileId) || saveData.values.ContainsKey(tileId)
                    : candidateReadPlan.TryGetWritable(NeoValueOwnership.Session, tileId, out MemberValue? _)
                        || candidateReadPlan.TryGetWritable(NeoValueOwnership.Save, tileId, out MemberValue? _));
            if (stored && tile.value is not null)
                foreach (string key in tile.value.Keys)
                    if (key != "Cell")
                        throw PlacementError("tile-instance-member", $"Tile '{tileId}' cannot store instance member '{key}'; only Cell is writable.");
            ValidatePlacementCell(tile);
        }

        private void ValidatePlacementCell(ObjectMemberValue tile)
        {
            string tileId = tile.id;
            MemberValue? cell = ResolveClassChildRow(tile, "Cell");
            NeoVector2Value? point = (cell as Vector2MemberValue)?.value;
            if (cell is null && tile.value?.ContainsKey("Cell") != true)
            {
                foreach (var field in ResolveInstanceSurfaceSchema(tile.classId!))
                    if (field.schemaKey == "Cell" && TryGetMember(field.memberId, out Member? declaration)
                        && declaration is Vector2IntMember vectorDeclaration)
                    {
                        point = vectorDeclaration.defaultValue?.value;
                        break;
                    }
            }
            if (point is null || !Finite(point.x) || !Finite(point.y)
                || point.x < int.MinValue || point.x > int.MaxValue
                || point.y < int.MinValue || point.y > int.MaxValue
                || !NeoNumbers.IsWhole(point.x)
                || !NeoNumbers.IsWhole(point.y))
                throw PlacementError("tile-cell-invalid", $"Tile '{tileId}' requires an integer Cell.");
        }

        private void ValidateGridPlacements(
            NeoWritePlan plan, string gridId, NeoReadOnlyTileGridPrimitive primitive,
            List<ObjectCellConflict> objectConflicts)
        {
            if (ResolveValueRow(gridId) is not ObjectMemberValue grid || grid.IsRemoved)
                return;
            string gridClass = NeoGeneratedTypesSupport.ResolveClassValueClassId(this, gridId, grid)
                ?? throw PlacementError("placement-class-missing", $"Grid '{gridId}' has no class.");
            if (ValidatePlacementCollectionField(grid, "Children") is ArrayMemberValue children)
                foreach (string childId in PlacementListEntries(children))
                {
                    ObjectMemberValue link = RequirePlacementClass(childId, null);
                    if (HasWorldKind(link.classId, "tileLayerLink"))
                        ValidatePlacementCollectionField(link, "Tiles");
                    if (HasWorldKind(link.classId, "objectLayerLink"))
                        ValidatePlacementCollectionField(link, "Objects");
                }
            foreach (NeoGridLayerLinkModel link in primitive.ResolveGridLinks(null))
            {
                foreach (string entryId in PlacementListEntries(link.ListValueId))
                {
                    ObjectMemberValue entry = RequirePlacementClass(entryId, link.IsTileLink ? "tile" : "object");
                    if (link.IsTileLink)
                        ValidateTileRow(entryId);
                    else
                    {
                        ValidateObjectPosition(entry);
                        ValidateObjectFootprint(entry);
                    }
                }
            }
            foreach (string layerId in primitive.ResolveTileLayerIds())
            {
                var occupied = new HashSet<(string source, Vector2Int cell)>();
                var build = primitive.BuildTileLayerRecords(layerId);
                (plan.PreparedTileLayers ??= new())[(gridId, layerId)] = build;
                if (build.Ranges is { } ranges)
                    foreach (var range in ranges.Items)
                    {
                        ValidateTileRow(range.Row.id);
                        foreach (var type in range.State.Palette)
                            if (type.Length != 0)
                                ValidateLayerClass(type, layerId, gridClass, true);
                        if (!ranges.Exclusive)
                            foreach (var cell in range.Cells())
                                if (!occupied.Add((range.Anchor.SourceTileLayerLinkId, cell)))
                                    throw PlacementError("tile-cell-occupied", $"Duplicate tile at {cell}.");
                    }
                foreach (NeoTilePlacementRecord tile in build.Records)
                {
                    if (build.Ranges is { Exclusive: true } index && index.At(tile.Cell) is { } overlaps)
                        foreach (var range in overlaps)
                            if (range.Anchor.SourceTileLayerLinkId == tile.SourceTileLayerLinkId && range.TypeAt(tile.Cell).Length != 0)
                                throw PlacementError("tile-cell-occupied", $"Duplicate tile at {tile.Cell}.");
                    ValidateTileRow(tile.PlacementValueId);
                    ValidateLayerClass(tile.AssetClassId, layerId, gridClass, true);
                    if (!occupied.Add((tile.SourceTileLayerLinkId, tile.Cell)))
                        throw PlacementError("tile-cell-occupied", $"Tile link '{tile.SourceTileLayerLinkId}' has more than one tile at {tile.Cell}.");
                }
            }
            foreach (string layerId in primitive.ResolveObjectLayerIds())
            {
                var occupied = new Dictionary<Vector2Int, NeoObjectPlacementRecord>();
                var dependencies = new HashSet<string>();
                var records = primitive.BuildObjectLayerRecords(layerId, dependencies);
                (plan.PreparedObjectLayers ??= new())[(gridId, layerId)] = new NeoPreparedLayerRecords<NeoObjectPlacementRecord>(records, dependencies);
                foreach (NeoObjectPlacementRecord obj in records)
                {
                    ValidateLayerClass(obj.AssetClassId, layerId, gridClass, false);
                    if (ResolveValueRow(obj.InstanceId) is ObjectMemberValue row)
                    {
                        RequirePlacementClass(row.id, "object");
                        ValidateObjectPosition(row);
                        ValidateObjectFootprint(row);
                        ValidateObjectVariant(row, obj.AssetClassId);
                    }
                    foreach (Vector2Int cell in obj.Footprint)
                    {
                        if (occupied.TryGetValue(cell, out var other) && other.InstanceId != obj.InstanceId)
                            objectConflicts.Add(new ObjectCellConflict(gridId, layerId, cell, other, obj));
                        occupied[cell] = obj;
                    }
                }
            }
        }

        private void ValidateObjectPosition(ObjectMemberValue owner)
        {
            if (ResolveClassChildRow(owner, "Position") is MemberValue position
                && (position is not Vector3MemberValue { value: not null } vector
                    || !Finite(vector.value.x) || !Finite(vector.value.y) || !Finite(vector.value.z)))
                throw PlacementError("object-position-invalid", $"Object '{owner.id}' requires a finite Position.");
        }

        private bool HasBaseClass(string classId, string expected)
        {
            var chain = ResolveClassInheritanceChain(classId);
            for (int i = 0; i < chain.Count; i++)
                if (chain[i].id == expected)
                    return true;
            return false;
        }

        private void ValidateObjectVariant(ObjectMemberValue owner, string classId)
        {
            if (owner.instanceVariantId is string variantId
                && (!data.variants.TryGetValue(variantId, out VariantRecord? variant)
                    || !HasBaseClass(classId, variant.classId)))
                throw PlacementError("object-variant-invalid", $"Object '{owner.id}' has an incompatible variant '{variantId}'.");
            if (owner.instanceAppliedVariantId is string appliedVariantId
                && (!data.variants.TryGetValue(appliedVariantId, out VariantRecord? applied)
                    || !HasBaseClass(classId, applied.classId)))
                throw PlacementError("object-variant-invalid", $"Object '{owner.id}' has an incompatible applied variant '{appliedVariantId}'.");
        }

        private void ValidateObjectFootprint(ObjectMemberValue owner)
        {
            ValidateCompositionChildren(owner);
            if (ValidatePlacementCollectionField(owner, "PlacementTiles") is not ArrayMemberValue footprint)
                return;
            string? entryClassId = null;
            foreach (var field in ResolveInstanceSurfaceSchema(owner.classId!))
                if (field.schemaKey == "PlacementTiles"
                    && TryGetMember(field.memberId, out Member? member) && member is ListMember list
                    && TryGetMember(list.entryMemberId, out Member? entry) && entry is ClassMember classEntry)
                {
                    entryClassId = classEntry.DeclaredClassId;
                    break;
                }
            if (string.IsNullOrEmpty(entryClassId))
                throw PlacementError("placement-list-invalid", $"Object '{owner.id}' PlacementTiles requires a declared class entry type.");
            foreach (string tileId in PlacementListEntries(footprint))
            {
                ObjectMemberValue tile = RequirePlacementClass(tileId, null);
                if (!HasBaseClass(tile.classId!, entryClassId))
                    throw PlacementError("object-footprint-class-invalid", $"Object '{owner.id}' footprint '{tileId}' must inherit '{entryClassId}'.");
                ValidatePlacementCell(tile);
            }
        }

        private void ValidateCompositionChildren(ObjectMemberValue owner)
        {
            var visiting = RentIdSet();
            try
            {
                ValidateCompositionChildren(owner, visiting);
            }
            finally
            {
                ReturnIdSet(visiting);
            }
        }

        private void ValidateCompositionChildren(ObjectMemberValue owner, HashSet<string> visiting)
        {
            if (!visiting.Add(owner.id) || visiting.Count > NeoReadOnlyTileGridPrimitive.MaxCompositionDepth)
                throw PlacementError("placement-containment-cycle", $"Invalid composition ownership at '{owner.id}'.");
            if (ValidatePlacementCollectionField(owner, "Children") is ArrayMemberValue children)
                foreach (string id in PlacementListEntries(children))
                {
                    ObjectMemberValue child = RequirePlacementClass(id, null);
                    if (ValidatePlacementCollectionField(child, "PlacementTiles") is ArrayMemberValue footprint
                        && NeoCollections.HasItems(PlacementListEntries(footprint)))
                        throw PlacementError("composition-child-placement", $"Direct child '{id}' has placement tiles. Place it inside an object layer link instead.");
                    ValidateCompositionChildren(child, visiting);
                }
            visiting.Remove(owner.id);
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private ObjectMemberValue RequirePlacementClass(string valueId, string? kind)
        {
            if (ResolveValueRow(valueId) is not ObjectMemberValue { classId: { } placementClassId } row
                || !TryGetClass(placementClassId, out NeoSchemaClass? type)
                || type.IsAbstract
                || (kind is not null && !HasWorldKind(row.classId, kind)))
                throw PlacementError("placement-class-invalid", $"Placement '{valueId}' must be a concrete {kind ?? "world"} class row.");
            return row;
        }

        private ArrayMemberValue? ValidatePlacementCollectionField(ObjectMemberValue owner, string key)
        {
            MemberValue? row = ResolveClassChildRow(owner, key);
            if (row is null)
            {
                if (owner.StoredFieldId(key) is string id
                    && ResolveValueRow(id)?.IsRemoved != true)
                    throw PlacementError("placement-row-missing", $"Placement '{owner.id}' field '{key}' references missing row '{id}'.");
                return null;
            }
            if (row.IsRemoved)
                return null;
            if (row is not ArrayMemberValue array)
                throw PlacementError("placement-list-invalid", $"Placement '{owner.id}' field '{key}' must be a List row.");
            return array;
        }

        private IEnumerable<string> PlacementListEntries(string listId)
        {
            if (ResolveValueRow(listId) is not ArrayMemberValue list)
                throw PlacementError("placement-list-invalid", $"Placement list '{listId}' is not a List row.");
            return PlacementListEntries(list);
        }

        private IEnumerable<string> PlacementListEntries(ArrayMemberValue list)
        {
            if (list.value is { Length: 0 })
                return LiveContainerEntries(list.id);
            return ValidateInlineEntries(list);
        }

        private IEnumerable<string> ValidateInlineEntries(ArrayMemberValue list)
        {
            string listId = list.id;
            if (list.value is null)
            {
                if (TryInferMemberForValueId(listId, out Member? member)
                    && member.Requirement == NeoMemberRequirementKind.Required)
                    throw PlacementError("placement-list-required", $"Placement list '{listId}' cannot be null.");
                yield break;
            }
            var seen = new HashSet<string>();
            foreach (string id in list.value)
            {
                MemberValue? row = ResolveValueRow(id);
                if (row?.IsRemoved == true)
                    continue;
                if (row is null)
                    throw PlacementError("placement-row-missing", $"Placement list '{listId}' references missing row '{id}'.");
                if (!seen.Add(id))
                    throw PlacementError("placement-row-duplicate", $"Placement list '{listId}' contains row '{id}' more than once.");
                yield return id;
            }
            foreach (string id in LiveContainerEntries(listId))
                if (seen.Add(id))
                    yield return id;
        }

        private void ValidateLayerClass(string classId, string layerId, string gridClass, bool tile)
        {
            string imports = tile ? InternalRecordRelationKinds.WorldGridTileImport : InternalRecordRelationKinds.WorldGridObjectImport;
            if (!InternalRecordRelations.HasTarget(imports, gridClass, classId))
                throw PlacementError("tile-grid-asset-not-imported", $"Class '{classId}' is not imported by the grid.");
            string relation = tile ? InternalRecordRelationKinds.WorldTileCompatibleLayer : InternalRecordRelationKinds.WorldObjectCompatibleLayer;
            if (!InternalRecordRelations.HasTarget(relation, classId, layerId))
                throw PlacementError("placement-layer-incompatible", $"Class '{classId}' is not compatible with layer '{layerId}'.");
        }

        private static NeoPlacementValidationException PlacementError(string code, string message) => new(code, message);
    }
}
