// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
#if NEO_COMPOSE_PROFILING
        private static readonly Unity.Profiling.ProfilerMarker PrepareReplayMarker = new("NeoCompose.Write.PrepareReplay");
        private static readonly Unity.Profiling.ProfilerMarker InstallReplayMarker = new("NeoCompose.Write.InstallReplay");
        private static readonly Unity.Profiling.ProfilerMarker FindReplayMarker = new("NeoCompose.Write.FindReplay");
        private static readonly Unity.Profiling.ProfilerMarker ExpandReplayMarker = new("NeoCompose.Write.ExpandReplay");
#endif
        private CandidateReplay? currentCandidateReplay;
        private CandidateReplay? candidateReplay
        {
            get => currentCandidateReplay;
            set => SetReadScope(ref currentCandidateReplay, value);
        }
        internal MemberValue? ReplayAllocation(string id) =>
            candidateReplay is not null && candidateReplay.Allocations.TryGetValue(id, out MemberValue? row) ? row : null;

        private CandidateReplay? PrepareCandidateExpansions(NeoWritePlan plan)
        {
            if (!virtualInstanceReplayReady || isReplayingVirtualInstance)
                return null;
            // Clearing only the container does not change constructor inputs.
            if (plan.DetachedObjects is { Count: 1 } detached && plan.Rows.Count == 1
                && plan.Bindings.Count == 0 && preparedVariant is null && plan.ClonedGraphs is null
                && CurrentChangeSource != NeoChangeSource.External)
            {
                foreach (var pair in plan.Rows)
                    if (detached.TryGetValue(pair.Key.id, out var row) && ReferenceEquals(row, pair.Value)
                        && TryGetCommittedOwnership(pair.Key.id, out var previousStore) && previousStore == pair.Key.ownership
                        && TryGetCommittedValue(pair.Key.ownership, pair.Key.id, out MemberValue? previous)
                        && previous is ObjectMemberValue source && row is ObjectMemberValue next
                        && ReferenceEquals(source.value, next.value) && !ChangesConstruction(source, next))
                        return null;
            }
            Queue<string> pending = RentIdQueue();
            HashSet<string> visited = RentIdSet();
            try
            {
                return PrepareCandidateExpansions(plan, pending, visited);
            }
            finally
            {
                ReturnIdQueue(pending);
                ReturnIdSet(visited);
            }
        }

        private CandidateReplay? PrepareCandidateExpansions(
            NeoWritePlan plan,
            Queue<string> pending,
            HashSet<string> visited)
        {
            CandidateReplay? candidate = null;
            var copiedRows = CurrentCloneIds(plan);
            if (copiedRows is not null)
                foreach (var graph in plan.ClonedGraphs!)
                    if (graph.Immutable.Count != 0 && graph.IsCurrent(plan))
                    {
                        candidate ??= RentReplay(plan);
                        candidate.Add(PrepareClonedExpansion(graph));
                    }
            HashSet<string>? completeLocalRoots = null;
            HashSet<string>? changedPaths = null;
            foreach (var write in plan.Rows)
                pending.Enqueue(write.Key.id);
            // A variant apply has already prepared its receiver's declarative
            // answers, even when clearing a nested override did not write the receiver.
            if (preparedVariant is { } prepared && ReferenceEquals(prepared.Plan, plan))
                AddRoot(prepared.Expansion.Root.id, requiresReplay: true);
            // P130 §2. A materialized root keeps its construction output. Only
            // a new identity, changed constructor inputs, a store move or a variant
            // reselection prepares an expansion; a write never replays a root
            // because its constructor read the written row.
            using (ReadCandidate(plan))
            {
                while (pending.Count != 0)
                {
                    string id = pending.Dequeue();
                    if (!visited.Add(id))
                        continue;
                    if (copiedRows?.Contains(id) == true)
                        continue;
                    // A materialized root whose row is nulled or removed is a
                    // constructor input change too; its row no longer resolves as a class.
                    // An object in an unloaded grid replays when the grid loads.
                    if ((virtualFootprintByRoot.ContainsKey(id)
                            || ResolveValueRow(id) is ObjectMemberValue row && IsStoredClassDefaultRoot(row) && !AwaitsPartition(row))
                        && RequiresExpansion(plan, id))
                        AddRoot(id);
                    if (TryCommittedPlacement(id, out var placement)
                        && placement.rootId != id && ReselectsVariant(plan, id))
                        AddRoot(placement.rootId);
                }
            }
            if (candidate is null)
                return null;
            foreach (var write in plan.Rows)
                if (write.Value is ObjectMemberValue next
                    && TryGetCommittedOverlaidValue(write.Key.ownership, write.Key.id, out ObjectMemberValue? previous)
                    && ChangesConstruction(previous, next))
                    candidate.ReplacedConstructionRoots.Add(write.Key.id);
            return candidate;

            void AddRoot(string id, bool requiresReplay = false)
            {
                if (candidate?.AffectedRoots.Contains(id) == true)
                    return;
                if (!requiresReplay && completeLocalRoots?.Contains(id) == true)
                    return;
                if (!requiresReplay && CanUseCompleteLocalGraph(plan, id, ref changedPaths))
                {
                    (completeLocalRoots ??= new HashSet<string>()).Add(id);
                    return;
                }
                candidate ??= RentReplay(plan);
                if (!candidate.AffectedRoots.Add(id))
                    return;
                pending.Enqueue(id);
                if (nestedReplayRootsByOwner.TryGetValue(id, out var nestedRoots))
                    foreach (string nestedRoot in nestedRoots)
                        AddRoot(nestedRoot, requiresReplay: true);
                if (virtualValueIdsByRoot.TryGetValue(id, out var values))
                    candidate.HiddenVirtualIds.UnionWith(values);
            }
        }

        /// <summary>
        /// Constructs every affected root, or stops at the first that needs
        /// an unloaded grid and returns false. That grid's objects can be
        /// affected roots too, so the caller loads it and finds them again.
        /// </summary>
        private bool PrepareCandidateRoots(CandidateReplay candidate)
        {
            constructionRestarts = true;
            try
            {
                foreach (string id in candidate.ReplayOrder)
                    PrepareCandidateRoot(id);
            }
            catch (Exception) when (neededPartition is not null)
            {
            }
            finally { constructionRestarts = false; }
            return neededPartition is null;
        }

        /// <summary>
        /// Whether a written row needs construction: a new identity, or a
        /// root whose constructor inputs change or, once materialized, whose store
        /// changes (P130 §2).
        /// </summary>
        private bool RequiresExpansion(NeoWritePlan plan, string id)
        {
            if (virtualFootprintByRoot.ContainsKey(id))
                return plan.WritesRow(id)
                    && (ChangesConstruction(PreviousReplayRow(id), plan.Resolve(id))
                        || plan.TryGetOwnership(id, out var next)
                            && TryGetCommittedOwnership(id, out var previous) && next != previous);
            // A nested construction inside another root's graph rematerializes
            // when its own constructor inputs change, through its boundary.
            if (TryFootprintRoot(id, out _))
                return nestedReplayBoundaries.ContainsKey(id) && plan.WritesRow(id)
                    && ChangesConstruction(PreviousReplayRow(id), plan.Resolve(id));
            // An unchanged or merely moved stored root keeps its graph.
            return CurrentChangeSource == NeoChangeSource.External
                || !TryGetCommittedValue(id, out MemberValue? committed)
                || !TryGetCommittedOwnership(id, out NeoValueOwnership before)
                || !plan.TryGetOwnership(id, out NeoValueOwnership after)
                || before != after
                || !ReplayRowsEqual(committed, plan.Resolve(id), ignorePlacement: true);
        }

        /// <summary>The construction provenance P130 §2 rematerializes on.</summary>
        private static bool ChangesConstruction(MemberValue? before, MemberValue? after)
        {
            if (before is not ObjectMemberValue previous || after is not ObjectMemberValue next)
                return !ReferenceEquals(before, after);
            return ConstructorInputsDidChange(previous, next)
                || next.instanceAppliedVariantId != previous.instanceAppliedVariantId
                || next.instanceAppliedVariantRowValueId != previous.instanceAppliedVariantRowValueId;
        }

        private bool CanUseCompleteLocalGraph(NeoWritePlan plan, string rootId, ref HashSet<string>? changedPaths)
        {
            // Fresh constructors and clones already supply their complete graph.
            // Replaying them only to recover defaults duplicates construction.
            // Graphs with virtual defaults and changed constructor inputs still require replay.
            if (CurrentChangeSource == NeoChangeSource.External
                || virtualValueIdsByRoot.TryGetValue(rootId, out var virtualIds) && virtualIds.Count != 0
                || virtualClassParentIdsByRoot.TryGetValue(rootId, out var virtualParents) && virtualParents.Count != 0
                || plan.Resolve(rootId) is not ObjectMemberValue { classId: not null, HasPayload: true } root)
                return false;
            if (TryGetCommittedValue(rootId, out MemberValue? previous)
                && !NeoSemanticJson.MemberRowsEqual(previous, root, ignoreObjectFields: true, ignorePlacement: true))
                return false;
            if (!plan.TryGetOwnership(rootId, out NeoValueOwnership rootOwnership))
                return false;
            // Only a previously expanded root can reuse an unchanged
            // subtree. A new graph needs no walk up its placement ancestry.
            var touched = previous is ObjectMemberValue { HasPayload: true } && virtualFootprintByRoot.ContainsKey(rootId)
                ? changedPaths ??= ChangedReplayPaths(plan) : null;
            var visited = new HashSet<(NeoValueOwnership, string)>();
            return Complete(rootId, null, rootOwnership);

            bool Complete(string id, Member? member, NeoValueOwnership ownership)
            {
                if (!visited.Add((ownership, id)))
                    return true;
                MemberValue? row;
                if (!plan.TryGetWritable(ownership, id, out row)
                    && !data.values.TryGetValue(id, out row))
                    return false;
                if (row is null || row.IsRemoved)
                    return false;
                // Shared assets already resolve their own defaults. They are not
                // part of the writable construction we are checking.
                if (IsImmutableAsset(row))
                    return true;
                if (row is ObjectMemberValue { classId: null, HasPayload: true } && member is ClassMember)
                    return false;
                if (row is ObjectMemberValue { classId: { } objectClassId, value: not null } obj)
                    foreach (var field in ResolveInstanceSurfaceSchema(objectClassId))
                        if (TryGetMember(field.memberId, out Member? fieldMember)
                            && NeoGeneratedTypesSupport.IsStoredConstructorMember(fieldMember)
                            && !obj.value.ContainsKey(field.schemaKey))
                        {
                            // Literal defaults and shared constants resolve
                            // directly from the declaration, including fixed lists.
                            if ((HasDirectMemberDefault(fieldMember) || NeoGeneratedTypesSupport.IsConstantMember(this, fieldMember))
                                && PreviousReplayRow(id) is ObjectMemberValue { value: not null } before
                                && !before.value.ContainsKey(field.schemaKey)
                                && !(virtualClassChildren.TryGetValue(id, out var defaults)
                                    && defaults.ContainsKey(field.schemaKey)))
                                continue;
                            // A previous expansion with no virtual defaults
                            // established this absent field. Changes to actual
                            // constructor inputs bypass this path in AddRoot.
                            if (id == rootId && previous is ObjectMemberValue { value: not null } oldRoot
                                && !oldRoot.value.ContainsKey(field.schemaKey)
                                && virtualFootprintByRoot.ContainsKey(rootId))
                                continue;
                            return false;
                        }
                foreach (var link in EnumerateOwnedChildLinks(row, member))
                {
                    // An existing expansion with no virtual remainder already
                    // proved unchanged children. Visit only newly attached data,
                    // never an unrelated inventory or world under a sibling.
                    if (id == rootId && touched is not null && !touched.Contains(link.valueId)
                        && previous is ObjectMemberValue { value: not null } prior
                        && row is ObjectMemberValue { value: not null } current
                        && UnchangedField(current.value, prior.value, link.valueId))
                        continue;
                    if (!Complete(link.valueId, link.member, ChildOwnership(link.member, ownership)))
                        return false;
                }
                // Unordered entries are independent rows in this write plan;
                // they are validated and considered for replay individually.
                return true;
            }
        }

        private static bool HasDirectMemberDefault(Member member) => member switch
        {
            NullMember { defaultValue: { init: null } } => true,
            BoolMember { defaultValue: { init: null } } => true,
            IntMember { defaultValue: { init: null } } => true,
            FloatMember { defaultValue: { init: null } } => true,
            StringMember { defaultValue: { init: null } } => true,
            Vector2Member { defaultValue: { init: null } } => true,
            Vector3Member { defaultValue: { init: null } } => true,
            ColorMember { defaultValue: { init: null } } => true,
            SpriteMember { defaultValue: { init: null } } => true,
            ClassMember { defaultValue: { init: null, value: null } } => true,
            _ => false,
        };

        private static bool UnchangedField(Dictionary<string, string> current, Dictionary<string, string> prior, string id)
        {
            foreach (var field in current)
                if (field.Value == id && prior.TryGetValue(field.Key, out var oldId) && oldId == id)
                    return true;
            return false;
        }

        private HashSet<string> ChangedReplayPaths(NeoWritePlan plan)
        {
            var paths = new HashSet<string>();
            var pending = new Queue<string>(plan.Rows.Count);
            foreach (var key in plan.Rows.Keys)
                pending.Enqueue(key.id);
            foreach (var write in plan.Rows)
            {
                if (write.Value?.containerId is string next)
                    pending.Enqueue(next);
                if (PreviousReplayRow(write.Key.id)?.containerId is string previous)
                    pending.Enqueue(previous);
            }
            while (pending.Count != 0)
            {
                string id = pending.Dequeue();
                if (!paths.Add(id))
                    continue;
                using var parents = new PlacementParents(this, id);
                foreach (string parent in parents.Ids)
                    pending.Enqueue(parent);
            }
            return paths;
        }

        private string? OverlayingRoot(string id, ObjectMemberValue row) =>
            !IsVirtualInstanceRoot(row)
                && TryFootprintRoot(id, out string? root)
                && root != id
                ? root
                : null;

        private void PrepareCandidateRoot(string rootId)
        {
            CandidateReplay candidate = candidateReplay!;
            if (candidate.RetainedRoots.Contains(rootId) || candidate.Expansions.ContainsKey(rootId))
                return;
            nestedReplayBoundaries.TryGetValue(rootId, out var boundary);
            string? ownerRoot = boundary?.OwnerRootId
                ?? (TryFootprintRoot(rootId, out var owner) ? owner : null);
            if (ownerRoot is not null && ownerRoot != rootId && candidate.AffectedRoots.Contains(ownerRoot)
                && !replayingVirtualRootIds.Contains(ownerRoot))
            {
                PrepareCandidateRoot(ownerRoot);
                if (candidate.Expansions.ContainsKey(rootId))
                    return;
                if (boundary is not null && candidate.Expansions.ContainsKey(ownerRoot)
                    && candidate.ClassChildren.ContainsKey(rootId))
                    return;
            }
            if (!virtualFootprintByRoot.ContainsKey(rootId)
                && candidate.Placements.TryGetValue(rootId, out var preparedPlacement)
                && preparedPlacement.rootId != rootId
                && candidate.Expansions.TryGetValue(preparedPlacement.rootId, out var preparedOwner)
                && preparedOwner.Footprint.Contains(rootId))
                return;
            bool rootWritten = candidate.Plan.WritesRow(rootId);
            ObjectMemberValue? root = rootWritten ? candidate.Plan.Resolve(rootId) as ObjectMemberValue
                : boundary?.Root ?? ResolveValueRow(rootId) as ObjectMemberValue;
            // Null is local to its writable store. Rebuild the immutable
            // source defaults while retiring the removed writable graph.
            NeoValueOwnership? replayOwnership = rootWritten && candidate.Plan.TryGetOwnership(rootId, out var writtenOwnership)
                ? writtenOwnership : null;
            if (root is ObjectMemberValue { HasPayload: false }
                && data.values.TryGetValue(rootId, out var authored)
                && authored is ObjectMemberValue { value: not null } authoredRoot)
            {
                root = authoredRoot;
                replayOwnership = NeoValueOwnership.Asset;
            }
            if (root is null || !IsStoredClassDefaultRoot(root))
                return;
            // A materialized node inside a sparse root is overlaid by that
            // root's expansion. Replaying it again as a separate default root
            // would replace stable descendant paths with a new id namespace.
            if (OverlayingRoot(rootId, root) is string containingRoot && candidate.AffectedRoots.Contains(containingRoot))
                return;
            // A stored nested instance is the placing root's spine exactly
            // when that root's replay claims it (IsMaterializedSpine).
            if (IsVirtualInstanceRoot(root)
                && TryCommittedPlacement(rootId, out var slot)
                && slot.rootId != rootId && candidate.AffectedRoots.Contains(slot.rootId))
            {
                if (!replayingVirtualRootIds.Contains(slot.rootId))
                    PrepareCandidateRoot(slot.rootId);
                // The placing root can read this child and prepare it recursively.
                // Replaying it twice would treat its candidate defaults as stored rows.
                if (candidate.Expansions.ContainsKey(rootId) || candidate.RetainedRoots.Contains(rootId))
                    return;
                if (candidate.Expansions.TryGetValue(slot.rootId, out var placing)
                    ? placing.Footprint.Contains(rootId)
                    : TryFootprintRoot(rootId, out string? spineOwner) && spineOwner == slot.rootId)
                    return;
            }
            // A constructor can return fully materialized nested instances.
            // If this child has never owned a separate expansion, the enclosing
            // replay already constructed it and all its declaration defaults.
            if (!virtualFootprintByRoot.ContainsKey(rootId)
                && TryFootprintRoot(rootId, out var enclosing)
                && enclosing != rootId
                && (candidate.RetainedRoots.Contains(enclosing)
                    || candidate.Values.ContainsKey(rootId) && candidate.Expansions.ContainsKey(enclosing)))
                return;
            if (!IsVirtualInstanceRoot(root)
                && (!TryInferMemberForValueId(rootId, out Member? member)
                    || member is not ClassMember placement || placement.Payload == NeoMemberPayloadKind.Partial))
                return;
            bool rehome = replayOwnership is { } targetOwnership
                && TryGetCommittedOwnership(rootId, out var sourceOwnership) && sourceOwnership != targetOwnership;
            if (preparedVariant?.Expansion.Root.id != rootId
                && CanRetainCandidateRoot(candidate, root) && (!rehome || CanRetainNestedExpansions(candidate, rootId)))
            {
                // Reuse the expansion's values and indexes throughout candidate reads.
                if (rehome)
                {
                    var moved = RehomeVirtualExpansion(root, replayOwnership!.Value, candidate.Plan);
                    candidate.Add(moved);
                    RetainMoved(moved);
                    return;

                    void RetainMoved(PreparedVirtualExpansion expansion)
                    {
                        candidate.RetainedRoots.Add(expansion.Root.id);
                        candidate.RehomedRoots.Add(expansion.Root.id);
                        if (virtualValueIdsByRoot.TryGetValue(expansion.Root.id, out var values))
                            candidate.HiddenVirtualIds.ExceptWith(values);
                        foreach (var child in expansion.Nested)
                            RetainMoved(child);
                    }
                }
                candidate.RetainedRoots.Add(rootId);
                if (virtualValueIdsByRoot.TryGetValue(rootId, out var retainedIds))
                    candidate.HiddenVirtualIds.ExceptWith(retainedIds);
                return;
            }
            if (TryReusePreparedVariant(candidate, root, replayOwnership, boundary))
                return;
            replayingVirtualRootIds.Enter(this, root);
            try
            {
                candidate.Add(ExpandVirtualInstanceRootCore(root, prepareOnly: true, replayOwnership: replayOwnership));
            }
            catch (Exception error) when (!IsVirtualInstanceRoot(root) && neededPartition is null)
            {
                // As on load: a row without a recipe reports the defaults it
                // cannot evaluate, and commits with no virtual values.
                ReportUnavailableOmittedDefaults(root, error);
            }
            finally { replayingVirtualRootIds.Remove(rootId); }
        }

        /// <summary>
        /// Whether a write changes a stored nested instance's variant
        /// selection, which decides whether it is its placing root's spine
        /// (IsMaterializedSpine), so that root must replay.
        /// </summary>
        private bool ReselectsVariant(NeoWritePlan plan, string id)
            => (plan.Rows.TryGetValue((NeoValueOwnership.Session, id), out MemberValue? next)
                    || plan.Rows.TryGetValue((NeoValueOwnership.Save, id), out next)
                    || plan.Rows.TryGetValue((NeoValueOwnership.User, id), out next))
                && next is ObjectMemberValue
                && PreviousReplayRow(id) is ObjectMemberValue previous
                && !SameVariantSelection(previous, next);

        private bool CanRetainNestedExpansions(CandidateReplay candidate, string rootId)
        {
            if (nestedReplayRootsByOwner.TryGetValue(rootId, out var nested))
                foreach (string child in nested)
                    if (!CanRetainCandidateRoot(candidate, nestedReplayBoundaries[child].Root)
                        || !CanRetainNestedExpansions(candidate, child))
                        return false;
            return true;
        }

        private bool CanRetainCandidateRoot(CandidateReplay candidate, ObjectMemberValue root)
        {
            if (!virtualFootprintByRoot.ContainsKey(root.id)
                || ChangesConstruction(PreviousReplayRow(root.id), root))
                return false;
            foreach (var write in candidate.Plan.Rows.Keys)
                if (TryCommittedPlacement(write.id, out var placement)
                    && placement.rootId == root.id && ReselectsVariant(candidate.Plan, write.id))
                    return false;
            if (virtualValueIdsByRoot.TryGetValue(root.id, out var values))
                foreach (string id in values)
                    if (candidate.Values.TryGetValue(id, out var proposed)
                        && VirtualRow(id, out var current) && !ReplayRowsEqual(current, proposed))
                        return false;
            return true;
        }

        private bool ReplayRowsEqual(MemberValue? previous, MemberValue? next, bool ignorePlacement = false)
        {
            if (NeoSemanticJson.MemberRowsEqual(previous, next, ignorePlacement: ignorePlacement))
                return true;
            if (previous is not ObjectMemberValue { classId: not null } oldObject
                || next is not ObjectMemberValue newObject
                || !virtualClassChildren.TryGetValue(previous.id, out var defaults)
                || oldObject.value is null || newObject.value is null
                || !NeoSemanticJson.MemberRowsEqual(previous, next, ignoreObjectFields: true, ignorePlacement: ignorePlacement))
                return false;
            foreach (var field in oldObject.value)
                if (field.Value != (newObject.value.TryGetValue(field.Key, out var id) ? id : defaults.GetValueOrDefault(field.Key)))
                    return false;
            foreach (var field in newObject.value)
                if (field.Value != (oldObject.value.TryGetValue(field.Key, out var id) ? id : defaults.GetValueOrDefault(field.Key)))
                    return false;
            return true;
        }

        private CandidateReplay? ValidatePreparedWrite(NeoWritePlan plan, ref bool holdingGetters, out bool isolatedPlacement, out bool retry,
            out Dictionary<(NeoValueOwnership ownership, NeoValueOwnership scope, string rootId), NeoChangeListenerMap>? preparedListeners)
        {
#if NEO_COMPOSE_PROFILING
            using var marker = PrepareReplayMarker.Auto();
#endif
            // An isolated promotion can prove both that construction is
            // unchanged and that only one grid receives a placement.
            int version = plan.Version;
            int validationCallbacks = plan.AfterCommitCount;
            isolatedPlacement = false;
            if (plan.ObjectInsertion is { } insertion && plan.PlacementGridId == insertion.gridId
                && IsIsolatedPlacement(plan, insertion.instanceId))
            {
                using (ReadCandidate(plan))
                    isolatedPlacement = TryValidateObjectInsertion(plan, grids: null);
            }
            CandidateReplay? candidate;
#if NEO_COMPOSE_PROFILING
            using (FindReplayMarker.Auto())
#endif
            {
                candidate = isolatedPlacement ? null : PrepareCandidateExpansions(plan);
            }
            if (candidate != null)
            {
                // Read parent links before hiding the previous virtual graph.
                // Preparing ancestors first avoids false cycles from row order.
                if (candidate.AffectedRoots.Count <= 1)
                    candidate.ReplayOrder.AddRange(candidate.AffectedRoots);
                else
                    using (ReadCandidate(plan))
                        OrderCandidateRoots(candidate.AffectedRoots, candidate.ReplayOrder);
                candidateReplay = candidate;
            }
            try
            {
                using (ReadCandidate(plan))
                {
                    if (candidate != null)
                    {
#if NEO_COMPOSE_PROFILING
                        using (ExpandReplayMarker.Auto())
#endif
                        {
                            retry = !PrepareCandidateRoots(candidate);
                        }
                        if (retry)
                        {
                            plan.DiscardValidation(validationCallbacks, plan.AfterCommitCount);
                            preparedListeners = null;
                            return candidate;
                        }
                        // Private installation has no readers of the new defaults.
                        if (!candidate.FreshVariant)
                            candidate.ChangedDefaults = CompareDefaults(candidate);
                    }
                    if (!isolatedPlacement)
                        ValidateWritePlan(plan);

                    int hookCallbacks = plan.AfterCommitCount;
                    // Listener moves and copy adoption rewrite the plan. Prepare
                    // them once, after the last hook that changed its inputs.
                    retry = !isolatedPlacement && candidate?.FreshVariant != true
                        && UnloadBeforeWrite(plan, candidate, ref holdingGetters);
                    if (retry)
                    {
                        // The next pass validates the rows the hooks left and
                        // registers its own callbacks. Keep the hooks' callbacks.
                        plan.DiscardValidation(validationCallbacks, hookCallbacks);
                        preparedListeners = null;
                        return candidate;
                    }
                    PrepareListenerMoves(plan);
                    PrepareCopiedListeners(plan);
                    preparedListeners = PrepareListenerEntries(plan);
                    isolatedPlacement &= plan.Version == version;
                }
                return candidate;
            }
            finally
            {
                if (candidate != null)
                {
                    candidate.CloseViews();
                    candidateReplay = null;
                }
            }
        }

        private void OrderCandidateRoots(HashSet<string> roots, List<string> ordered)
        {
            var path = new Stack<string>();
            HashSet<string> visited = RentIdSet();
            try
            {
                foreach (string root in NeoCollections.SortedKeys(roots))
                {
                    string current = root;
                    while (visited.Add(current))
                    {
                        path.Push(current);
                        if (!TryGetGridQueryParent(current, out string? parent, out _))
                            break;
                        current = parent;
                    }
                    while (path.Count != 0)
                    {
                        string id = path.Pop();
                        if (roots.Contains(id))
                            ordered.Add(id);
                    }
                }
            }
            finally
            {
                ReturnIdSet(visited);
            }
        }

        /// <summary>
        /// The rows whose views <paramref name="candidate"/> retires. Runs
        /// before the plan stores its rows, so a row the plan writes still
        /// reads as it was.
        /// </summary>
        private HashSet<string>? RetiredReplayRows(CandidateReplay? candidate)
        {
            if (candidate is null)
                return null;
#if NEO_COMPOSE_PROFILING
            using var marker = InstallReplayMarker.Auto();
#endif
            HashSet<string>? retired = null;
            bool external = CurrentChangeSource == NeoChangeSource.External;
            foreach (string root in candidate.AffectedRoots)
            {
                if (!external && !candidate.ReplacedConstructionRoots.Contains(root))
                    continue;
                if (virtualValueIdsByRoot.TryGetValue(root, out var oldIds))
                    foreach (string id in oldIds)
                        Consider(id);
                if (virtualClassChildIdsByRoot.TryGetValue(root, out var oldChildren))
                    foreach (string id in oldChildren)
                        if (oldIds?.Contains(id) != true)
                            Consider(id);
                if (candidate.Expansions.TryGetValue(root, out var next))
                    foreach (var pair in next.Values)
                        if (oldIds?.Contains(pair.Key) != true && oldChildren?.Contains(pair.Key) != true)
                            Consider(pair.Key);
            }
            return retired;

            void Consider(string id)
            {
                // Retirement only disposes live views. Most default fields have
                // none, so resolving both sides of their replacement is wasted.
                if (!nodesByValueId.ContainsKey(id) && !generatedValuesByValueId.ContainsKey(id))
                    return;
                if (candidate.ReplacedConstructionRoots.Contains(id)
                    && candidate.Plan.Resolve(id) is ObjectMemberValue nextRoot
                    && VirtualRow(id, out var previousRoot)
                    && nextRoot.classId == previousRoot.classId)
                    return;
                // A local variant change preserves views of the same identity.
                if (external || !SameReplayIdentity(PreviousReplayRow(id), InstalledReplayRow(candidate, id)))
                    (retired ??= new()).Add(id);
            }
        }

        // Placement and publication observe the same prepared answers. Changing
        // a save partition alone neither moves an object nor changes its value.
        private List<string> CompareDefaults(CandidateReplay candidate)
        {
            var changes = candidate.DefaultChanges;
            changes.Clear();
            foreach (var pair in candidate.Values)
            {
                string id = pair.Key;
                if (candidate.HiddenVirtualIds.Contains(id)
                    && TryVirtualValue(id, out var previous)
                    && previous.owner == candidate.Ownership[id]
                    && previous.row.containerId == pair.Value.containerId
                    && NeoSemanticJson.MemberRowsEqual(previous.row, pair.Value, ignorePlacement: true))
                    continue;
                changes.Add(id);
            }
            return changes;
        }

        private void InstallCandidateExpansions(CandidateReplay? candidate, HashSet<string>? retired,
            HashSet<(NeoValueOwnership ownership, string valueId)> changed)
        {
            if (candidate is null)
                return;
#if NEO_COMPOSE_PROFILING
            using var marker = InstallReplayMarker.Auto();
#endif
            if (retired is not null)
                DisposeWrappersTouchingRows(retired);
            if (candidate.FreshVariant)
            {
                foreach (var pair in candidate.Values)
                    changed.Add((candidate.Ownership[pair.Key], pair.Key));
            }
            else
            {
                foreach (string id in candidate.ChangedDefaults ?? CompareDefaults(candidate))
                {
                    changed.Add((candidate.Ownership[id], id));
                    if (candidate.HiddenVirtualIds.Contains(id) && VirtualOwner(id, out var old))
                        changed.Add((old, id));
                }
            }
            foreach (string id in candidate.HiddenVirtualIds)
            {
                if (candidate.Values.ContainsKey(id) || !VirtualOwner(id, out var oldOwnership))
                    continue;
                // The plan is installed. A surviving stored selection hides
                // its old default, so retiring that default changes nothing.
                if (oldOwnership != NeoValueOwnership.Asset
                    && GetWritableStore(oldOwnership).values.TryGetValue(id, out var row)
                    && row is ArrayMemberValue { IsRemoved: false }
                    && TryInferMemberForValueId(id, out Member? member)
                    && member is LookupMember or DialogueLookupMember or EnumMember)
                    continue;
                changed.Add((oldOwnership, id));
            }
            // A single-root variant often changes only leaf values. No
            // neighbouring replay can claim a child while we retain its links.
            bool retainLinks = false;
            foreach (string root in candidate.AffectedRoots)
            {
                if (candidate.RetainedRoots.Contains(root))
                    continue;
                var replacement = candidate.RehomedRoots.Contains(root)
                    ? null : candidate.Expansions.GetValueOrDefault(root);
                retainLinks = replacement is not null && candidate.AffectedRoots.Count == 1
                    && candidate.Expansions.Count == 1 && replacement.Nested.Count == 0
                    && replacement.Boundary is null;
                ClearVirtualInstanceRoot(root, replacement, retainLinks, planned: true);
            }
            // Candidate expansions already include their nested boundaries.
            foreach (PreparedVirtualExpansion expansion in candidate.Expansions.Values)
            {
                if (candidate.RehomedRoots.Contains(expansion.Root.id))
                    InstallRehomedExpansion(expansion);
                else
                    InstallVirtualExpansion(expansion, includeNested: false, changed: changed, retainLinks: retainLinks, planned: true);
                // Installation owns the entries. Both a fresh replay and a
                // move can release the temporary indexes now.
                if (preparedVariant == null)
                    RecycleExpansion(expansion);
            }
            foreach (string root in candidate.AffectedRoots)
                if (!candidate.RetainedRoots.Contains(root))
                    foreach (NeoMember node in IndexedNodes(root))
                        if (!node.isDisposed && node is NeoMemberClass classNode
                            && TryGetOverlaidValue(node.ownership, root, out ObjectMemberValue? _))
                            classNode.RefreshCommittedValue();
        }

        /// <summary>The row <paramref name="id"/> resolves to once <paramref name="candidate"/> installs.</summary>
        private MemberValue? InstalledReplayRow(CandidateReplay candidate, string id) =>
            // Clearing an override removes the stored row, but the same
            // field can still resolve through the incoming variant. A
            // tombstone or a move to another store still retires the view.
            candidate.Plan.RemovesRow(id)
                ? candidate.Ownership.TryGetValue(id, out var owner)
                    && candidate.Plan.Rows.TryGetValue((owner, id), out var pin) && pin is null
                    && candidate.Values.TryGetValue(id, out var inherited) ? inherited : null
            : candidate.Plan.WritesRow(id) ? candidate.Plan.Resolve(id)
            : sessionData.values.TryGetValue(id, out var session) ? session
            : saveData.values.TryGetValue(id, out var save) ? save
            : userSource.userData.values.TryGetValue(id, out var user) ? user
            : data.values.TryGetValue(id, out var asset) ? asset
            : candidate.Values.TryGetValue(id, out var replayed) ? replayed
            : !candidate.HiddenVirtualIds.Contains(id) && VirtualRow(id, out var kept) ? kept
            : null;

        internal bool HasVirtualValue(string id) => TryResolveVirtualValue(id, out _);

        private bool TryResolveVirtualValue(string id, [NotNullWhen(true)] out MemberValue? value)
        {
            for (var graph = replayDefaultGraph; graph is not null; graph = graph.Parent)
                if (graph.TryGetVirtualRow(id, out value))
                    return true;

            if (candidateReplay is not null)
            {
                if (candidateReplay.Values.TryGetValue(id, out value))
                    return true;
                if (candidateReplay.HiddenVirtualIds.Contains(id))
                {
                    value = null!;
                    return false;
                }
            }
            return VirtualRow(id, out value)
                || AttachedUserClient?.VirtualRow(id, out value) == true;
        }

        private bool TryResolveVirtualOwnership(string id, out NeoValueOwnership ownership)
        {
            for (var graph = replayDefaultGraph; graph is not null; graph = graph.Parent)
                if (graph.TryGetOwnership(id, out ownership))
                    return true;

            if (candidateReplay is not null)
            {
                if (candidateReplay.Ownership.TryGetValue(id, out ownership))
                    return true;
                if (candidateReplay.HiddenVirtualIds.Contains(id))
                {
                    ownership = default;
                    return false;
                }
            }
            return VirtualOwner(id, out ownership)
                || AttachedUserClient?.VirtualOwner(id, out ownership) == true;
        }

        private bool TryResolveVirtualPlacement(string id, out VirtualClassPlacement placement)
        {
            if (candidateReplay is not null)
            {
                if (candidateReplay.Placements.TryGetValue(id, out placement))
                    return true;
                if (TryCommittedPlacement(id, out var previous)
                    && candidateReplay.AffectedRoots.Contains(previous.rootId)
                    && !candidateReplay.RetainedRoots.Contains(previous.rootId))
                {
                    placement = default;
                    return false;
                }
            }
            return TryCommittedPlacement(id, out placement)
                || AttachedUserClient?.TryCommittedPlacement(id, out placement) == true;
        }

        private bool TryResolveVirtualClassChildren(string parentId, [NotNullWhen(true)] out Dictionary<string, string>? children)
        {
            if (ReadsDepartedRows(parentId))
                return departedClassChildren.TryGetValue(parentId, out children);
            if (candidateReplay is not null)
            {
                if (candidateReplay.ClassChildren.TryGetValue(parentId, out children))
                    return true;
                if (TryFootprintRoot(parentId, out var rootId)
                    && candidateReplay.AffectedRoots.Contains(rootId)
                    && !candidateReplay.RetainedRoots.Contains(rootId))
                {
                    children = null!;
                    return false;
                }
            }
            return virtualClassChildren.TryGetValue(parentId, out children)
                || AttachedUserClient?.virtualClassChildren.TryGetValue(parentId, out children) == true;
        }

        // Validation returns the expansions to the caller, but its temporary
        // rows and wrappers die together before publication. Reuse only their
        // empty indexes, leaving the proposed graph with its original owner.
        private CandidateReplay? spareReplay;

        private CandidateReplay RentReplay(NeoWritePlan plan)
        {
            var replay = spareReplay ?? new CandidateReplay();
            spareReplay = null;
            replay.Plan = plan;
            return replay;
        }

        private sealed class CandidateReplay : IDisposable
        {
            internal NeoWritePlan Plan = null!;
            internal bool PreparingVariant;
            internal PreparedVariant? PreparedVariant;
            internal readonly Dictionary<string, MemberValue> Allocations = new();
            internal readonly Dictionary<NeoNodeKey, NeoMember> Nodes = new();
            internal readonly Dictionary<NeoNodeKey, NeoGeneratedClassValue> GeneratedValues = new();
            internal readonly Dictionary<string, (string rootId, Dictionary<string, NeoDelegateValue[]> members)> ConstructionDefaults = new();
            internal readonly Dictionary<string, HashSet<string>> ContainerMembers = new();
            private Dictionary<string, object>? parents;
            internal readonly Dictionary<string, HashSet<string>> VirtualContainerMembers = new();
            internal readonly Dictionary<string, PreparedVirtualExpansion> Expansions = new();
            // A replaced expansion's construction, for the replay that replaces it.
            internal readonly Dictionary<string, ConstructionSnapshot> Constructions = new();
            private ExpansionRows rows = ExpansionRows.Empty;
            internal Dictionary<(NeoValueOwnership scope, string ownerId), Dictionary<string, NeoDelegateValue[]>> ListenerDefaults => rows.ListenerDefaults;
            internal Dictionary<string, MemberValue> Values => rows.Values;
            internal Dictionary<string, NeoValueOwnership> Ownership => rows.Ownership;
            internal Dictionary<string, Dictionary<string, string>> ClassChildren => rows.ClassChildren;
            internal Dictionary<string, VirtualClassPlacement> Placements => rows.Placements;
            internal readonly HashSet<string> AffectedRoots = new();
            internal readonly HashSet<string> RetainedRoots = new();
            internal readonly HashSet<string> RehomedRoots = new();
            internal readonly HashSet<string> ReplacedConstructionRoots = new();
            internal readonly HashSet<string> HiddenVirtualIds = new();
            internal readonly List<string> ReplayOrder = new();
            internal readonly List<string> DefaultChanges = new();
            internal bool FreshVariant => Plan.NewVariant is { } root && Plan.Rows.Count == 1
                && HiddenVirtualIds.Count == 0 && AffectedRoots.Count == 1 && Expansions.ContainsKey(root.id);
            internal List<string>? ChangedDefaults;
            private ReplaySessionRows? sessionRows;
            internal IReadOnlyDictionary<string, MemberValue> SessionRows =>
                sessionRows ??= new ReplaySessionRows(Plan.Client.sessionData.values, Allocations, Plan);

            // Many replays never walk up from a temporary row. Build the
            // reverse links on the first such walk, as for staged writes.
            internal void CollectParents(string childId, ICollection<string> into)
            {
                if (Allocations.Count == 0)
                    return;
                if (parents is null)
                {
                    parents = Plan.Client.RentParentIndex();
                    foreach (var row in Allocations.Values)
                        IndexAllocation(row, true);
                }
                NeoWritePlan.CollectParents(parents, childId, into);
            }

            private void IndexAllocation(MemberValue row, bool add)
            {
                if (parents is not null && (row is ObjectMemberValue or ArrayMemberValue || row.comparer is not null))
                    Plan.IndexParents(parents, row, add);
            }

            internal void StampArguments(ObjectMemberValue row, string? constructorId, Dictionary<string, Newtonsoft.Json.Linq.JToken?> arguments)
            {
                IndexAllocation(row, false);
                StampConstructionProvenance(row, constructorId, arguments);
                IndexAllocation(row, true);
            }

            internal void SetAllocation(string id, MemberValue? row)
            {
                if (Allocations.TryGetValue(id, out var previous))
                {
                    IndexAllocation(previous, false);
                    if (previous.containerId is string oldContainer && ContainerMembers.TryGetValue(oldContainer, out var oldMembers))
                        oldMembers.Remove(id);
                }
                else if (row is not null)
                    Plan.Client.RecordReplayAllocation(id);
                if (row is null)
                {
                    Allocations.Remove(id);
                    return;
                }
                Allocations[id] = row;
                IndexAllocation(row, true);
                if (row.containerId is string container)
                {
                    if (!ContainerMembers.TryGetValue(container, out var members))
                        ContainerMembers[container] = members = new HashSet<string>();
                    members.Add(id);
                }
            }

            internal void Add(PreparedVirtualExpansion expansion)
            {
                Remove(expansion.Root.id);
                // Most swaps replace one root. Read its tables directly
                // until a second expansion requires a combined index.
                if (Expansions.Count == 0)
                    rows = expansion;
                else
                {
                    if (rows is PreparedVirtualExpansion first)
                    {
                        rows = new ExpansionRows();
                        rows.Include(first);
                    }
                    rows.Include(expansion);
                }
                Expansions[expansion.Root.id] = expansion;
                // Collect placement seeds while indexing the actual expansion.
                // Constructors may produce different children for the same variant.
                bool newVariant = FreshVariant;
                expansion.WorldDefaults?.Clear();
                foreach (var pair in expansion.Values)
                {
                    if (newVariant && pair.Value is ObjectMemberValue obj
                        && (string.IsNullOrEmpty(obj.classId) || Plan.Client.WorldKinds(obj.classId).Length != 0))
                        (expansion.WorldDefaults ??= new()).Add(pair.Key);
                    if (pair.Value.containerId is string container)
                    {
                        if (!VirtualContainerMembers.TryGetValue(container, out var members))
                            VirtualContainerMembers[container] = members = new HashSet<string>();
                        members.Add(pair.Key);
                    }
                }
                foreach (var nested in expansion.Nested)
                    Add(nested);
            }

            /// <summary>
            /// Withdraws a root's expansion for a replay that replaces it: the
            /// rows it answered hide, and its views refresh, once the replay
            /// installs. The constructions it and its nested roots took stay
            /// available to that replay.
            /// </summary>
            internal void Replace(string rootId)
            {
                AffectedRoots.Add(rootId);
                if (Plan.Client.virtualValueIdsByRoot.TryGetValue(rootId, out var previous))
                    HiddenVirtualIds.UnionWith(previous);
                if (Expansions.TryGetValue(rootId, out var replaced))
                    KeepConstructions(replaced);
                Remove(rootId);
            }

            private void KeepConstructions(PreparedVirtualExpansion expansion)
            {
                if (expansion.Construction is { } construction)
                    Constructions[expansion.Root.id] = construction;
                foreach (var nested in expansion.Nested)
                    KeepConstructions(nested);
            }

            /// <summary>Withdraws a root's expansion from the proposed graph.</summary>
            internal void Remove(string rootId)
            {
                if (!Expansions.Remove(rootId, out var previous))
                    return;
                foreach (var nested in previous.Nested)
                    Remove(nested.Root.id);
                if (Expansions.Count == 0)
                    rows = ExpansionRows.Empty;
                else
                    rows.Exclude(previous);
                foreach (var pair in previous.Values)
                    if (pair.Value.containerId is string container
                        && VirtualContainerMembers.TryGetValue(container, out var members))
                    {
                        members.Remove(pair.Key);
                        if (members.Count == 0)
                            VirtualContainerMembers.Remove(container);
                    }
            }

            internal void ValidateAllocation(NeoValueOwnership scope, string id)
            {
                // Testing a temporary id for collision is not a getter dependency.
                if (scope != NeoValueOwnership.Session
                    || (!Allocations.ContainsKey(id) && Plan.Client.HasReplayCollision(id)))
                    throw new InvalidOperationException($"Stored constructor replay cannot change existing value '{id}'.");
            }

            internal void Apply(NeoWritePlan plan)
            {
                if (PreparingVariant && !Plan.Client.isReplayingVirtualInstance)
                {
                    foreach (var pair in plan.Rows)
                    {
                        if (pair.Value is null)
                            Plan.Remove(pair.Key.ownership, pair.Key.id);
                        else
                            Plan.Set(pair.Key.ownership, pair.Value,
                            plan.ChangedField(pair.Key), plan.IsSilent(pair.Key));
                        // Promotion removes a constructed Session allocation
                        // while preserving the same id in its destination store.
                        if (Allocations.ContainsKey(pair.Key.id))
                            SetAllocation(pair.Key.id, null);
                    }
                    if (plan.ListenerEntries is not null)
                        foreach (var entry in plan.ListenerEntries)
                            Plan.SetListenerEntry(entry.Key.ownership, entry.Key.rootId, entry.Key.ownerId, entry.Value, entry.Key.scope);
                    foreach (var binding in plan.Bindings)
                        Plan.Bind(binding.Key.ownership, binding.Key.memberId, binding.Value.present, binding.Value.valueId);
                    if (plan.ConstructionBindings is not null)
                        foreach (var binding in plan.ConstructionBindings)
                            Plan.BindConstruction(binding.Key.ownership, binding.Key.memberId, binding.Key.construction, binding.Value);
                    foreach (var binding in plan.NodeBindings)
                        Plan.BindNode(binding.Key, binding.Value);
                    plan.NotifyCommitted();
                    foreach (NeoMember node in NeoCollections.Snapshot(Nodes.Values))
                        if (!node.isDisposed && (node.overrideValueId ?? node.value?.id) is string id && plan.Rows.ContainsKey((node.ownership, id)))
                            node.RefreshCommittedValue();
                    plan.NotifyCompleted();
                    return;
                }
                if (plan.Bindings.Count != 0 || plan.ConstructionBindings?.Count > 0)
                    throw new InvalidOperationException("Stored constructor replay cannot change global bindings.");
                foreach (var key in plan.Rows.Keys)
                    ValidateAllocation(key.ownership, key.id);
                foreach (var pair in plan.Rows)
                {
                    SetAllocation(pair.Key.id, pair.Value);
                }
                plan.NotifyCommitted();
                plan.NotifyCompleted();
            }

            // The views belong to validation, but their proposed rows stay
            // live through installation and the final notifications.
            internal void CloseViews()
            {
                foreach (NeoGeneratedClassValue value in NeoCollections.Snapshot(GeneratedValues.Values))
                    value.Dispose();
                GeneratedValues.Clear();
                foreach (NeoMember node in NeoCollections.Snapshot(Nodes.Values))
                    node.Dispose();
                Nodes.Clear();
                Allocations.Clear();
                if (parents is not null)
                {
                    Plan.Client.ReturnParentIndex(parents);
                    parents = null;
                }
            }

            public void Dispose()
            {
                var client = Plan.Client;
                if (client.spareReplay != null || Allocations.EnsureCapacity(0) > 1024
                    || Nodes.EnsureCapacity(0) > 1024 || GeneratedValues.EnsureCapacity(0) > 1024
                    || AffectedRoots.Count > 128 || HiddenVirtualIds.Count > 1024 || DefaultChanges.Capacity > 1024
                    || ContainerMembers.Count > 128 || VirtualContainerMembers.Count > 128)
                    return;
                rows = ExpansionRows.Empty;
                ReplayOrder.Clear();
                DefaultChanges.Clear();
                ChangedDefaults = null;
                Plan = null!;
                sessionRows = null;
                PreparedVariant = null;
                PreparingVariant = false;
                ConstructionDefaults.Clear();
                ContainerMembers.Clear();
                VirtualContainerMembers.Clear();
                Expansions.Clear();
                Constructions.Clear();
                AffectedRoots.Clear();
                RetainedRoots.Clear();
                RehomedRoots.Clear();
                ReplacedConstructionRoots.Clear();
                HiddenVirtualIds.Clear();
                client.spareReplay = this;
            }
        }

        private IReadOnlyCollection<string> RemoveReplayAllocationGraph(string valueId)
        {
            var removed = new HashSet<string>();
            Remove(valueId, null);
            return removed;
            void Remove(string id, Member? member)
            {
                if (!removed.Add(id) || !candidateReplay!.Allocations.TryGetValue(id, out MemberValue? row))
                    return;
                foreach (var child in EnumerateOwnedChildLinks(row, member))
                    Remove(child.valueId, child.member);
                if (candidateReplay.ContainerMembers.TryGetValue(id, out var members))
                    foreach (string child in NeoCollections.Snapshot(members))
                        Remove(child, null);
                candidateReplay.SetAllocation(id, null);
            }
        }

        private sealed class ReplaySessionRows : IReadOnlyDictionary<string, MemberValue>
        {
            private readonly IReadOnlyDictionary<string, MemberValue> stored;
            private readonly IReadOnlyDictionary<string, MemberValue> allocated;
            private readonly NeoWritePlan plan;
            internal ReplaySessionRows(IReadOnlyDictionary<string, MemberValue> stored, IReadOnlyDictionary<string, MemberValue> allocated, NeoWritePlan plan)
            {
                this.stored = stored;
                this.allocated = allocated;
                this.plan = plan;
            }
            public MemberValue this[string key] => TryGetValue(key, out var row) ? row : throw new KeyNotFoundException(key);
            public IEnumerable<string> Keys
            {
                get
                {
                    foreach (var pair in this)
                        yield return pair.Key;
                }
            }
            public IEnumerable<MemberValue> Values
            {
                get
                {
                    foreach (var pair in this)
                        yield return pair.Value;
                }
            }
            public int Count
            {
                get
                {
                    int count = 0;
                    foreach (var pair in this)
                        count++;
                    return count;
                }
            }
            public bool ContainsKey(string key) => TryGetValue(key, out _);
            public bool TryGetValue(string key, [NotNullWhen(true)] out MemberValue? value)
            {
                if (allocated.TryGetValue(key, out value))
                    return true;
                if (plan.Rows.TryGetValue((NeoValueOwnership.Session, key), out var staged))
                {
                    value = staged!;
                    return staged is not null;
                }
                return stored.TryGetValue(key, out value);
            }
            public IEnumerator<KeyValuePair<string, MemberValue>> GetEnumerator()
            {
                foreach (var pair in allocated)
                    yield return pair;
                foreach (var pair in plan.Rows)
                    if (pair.Key.ownership == NeoValueOwnership.Session && pair.Value is not null && !allocated.ContainsKey(pair.Key.id))
                        yield return new KeyValuePair<string, MemberValue>(pair.Key.id, pair.Value);
                foreach (var pair in stored)
                    if (!allocated.ContainsKey(pair.Key) && !plan.Rows.ContainsKey((NeoValueOwnership.Session, pair.Key)))
                        yield return pair;
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
