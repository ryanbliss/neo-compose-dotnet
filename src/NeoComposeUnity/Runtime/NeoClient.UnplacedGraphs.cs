// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// P127 §8.1. A row is placed when its owner chain reaches a stored root:
    /// a static binding, a member's value, a project root, or a Session row
    /// the host holds. A row a running NeoScript invocation made or let go,
    /// and every row only such rows hold, is unplaced. An unplaced row's
    /// slots refer to their values as a C# local's do, so a value can sit in
    /// one of them and in one other slot at once.
    /// </summary>
    public partial class NeoClient
    {
        // Session roots a running invocation allocated. No stored slot holds
        // them; the invocation's end reclaims them or hands them to the host.
        private readonly HashSet<string> executionRootIds = new(System.StringComparer.Ordinal);

        // Rows a slot took from an unplaced graph's slot, which still holds
        // them. Only these can have more than one owned parent. Each keeps
        // the owners its last search found, so a row many slots share isn't
        // searched again on every write, release or removal.
        private readonly Dictionary<string, SharedOwners> sharedValueIds = new(System.StringComparer.Ordinal);

        private sealed class SharedOwners
        {
            // Whether placed lists the row's placed owners. A search, or a
            // committed write that places the row, makes it true. The end of
            // an invocation, which places what the host holds, makes it false.
            internal bool placedKnown;
            // The placed slots that own the row. A write that places the row
            // refuses when it has another one (AssertPlaceableGraph), and it
            // records the one it adds (NotePlacedOwner), so an owner that
            // lapses leaves the rest, and nothing searches again. Only the
            // host's graphs at the start of an invocation can give it two.
            internal List<(string id, NeoValueOwnership ownership)> placed = new();
            // The owner a write not yet committed gives the row. A read may or
            // may not see that write, so each lookup checks it, and none drops
            // a placed owner that would still stand if the write fails.
            internal (string id, NeoValueOwnership ownership)? staged;
            // The owners the last search found. An owner that let go is
            // dropped when a lookup meets it, so each one costs one check
            // however many lookups follow. Owners added since the search are
            // missing; a lookup that finds none here searches again.
            internal List<(string id, NeoValueOwnership ownership)> holders = new();
            // The member that holds the row, once inferred. Inference reads
            // every slot that ever held the row, so it runs once per row.
            internal bool memberInferred;
            internal Member? member;
            // The evaluation whose write moved the row into Save. Its locals
            // follow the row back when that slot lets go.
            internal NeoScript.NSGetterEvaluator.Context? movedBy;
        }

        // Counts ended invocations, so a commit callback can tell its
        // invocation has ended.
        private int invocationsEnded;

        internal void NoteExecutionRoot(string valueId) => executionRootIds.Add(valueId);

        /// <summary>
        /// Counts an instance as unplaced while its arguments are recorded: no
        /// slot holds it yet. True when <see cref="EndConstructionRoot"/> has to
        /// undo it.
        /// </summary>
        internal bool BeginConstructionRoot(string valueId) => executionRootIds.Add(valueId);

        internal void EndConstructionRoot(string valueId) => executionRootIds.Remove(valueId);

        internal void ForgetExecutionRoots(IEnumerable<string> valueIds)
        {
            foreach (string id in valueIds)
                executionRootIds.Remove(id);
            // A root the host now holds is placed.
            invocationsEnded++;
            foreach (SharedOwners shared in sharedValueIds.Values)
            {
                shared.placedKnown = false;
                shared.placed.Clear();
                shared.staged = null;
            }
            PruneSharedValues();
        }

        /// <summary>
        /// The owned parent of <paramref name="childValueId"/>. A row two
        /// slots share names a placed one when it has one.
        /// </summary>
        internal bool TryFindOwnedParent(
            NeoValueOwnership childOwnership,
            string childValueId,
            [NotNullWhen(true)] out string? parentValueId,
            out NeoValueOwnership parentOwnership)
        {
            if (sharedValueIds.Count == 0 || !sharedValueIds.TryGetValue(childValueId, out SharedOwners? shared))
                return TryFindSingleOwnedParent(childOwnership, childValueId, out parentValueId, out parentOwnership);
            parentOwnership = childOwnership;
            parentValueId = null;
            if ((PlacedOwner(childOwnership, childValueId, shared) ?? FindSharedHolder(childOwnership, childValueId, shared, null))
                is not { } owner)
                return false;
            (parentValueId, parentOwnership) = owner;
            return true;
        }

        /// <summary>Whether a stored root holds <paramref name="valueId"/>, through any owner.</summary>
        internal bool IsPlacedValue(NeoValueOwnership ownership, string valueId) =>
            // With no invocation or replay running, every Session root is the host's.
            executionRootIds.Count == 0 && replayAllocationScope is null || IsPlacedValue(ownership, valueId, null);

        private bool IsUnplacedRoot(string id) =>
            executionRootIds.Contains(id) || replayAllocationScope?.Ids.Contains(id) == true;

        private bool IsPlacedValue(NeoValueOwnership ownership, string id, HashSet<string>? seen)
        {
            if (IsBindingOwner(id) || ownership != NeoValueOwnership.Session)
                return true;
            // A cycle ends as unplaced.
            seen ??= new HashSet<string>(System.StringComparer.Ordinal);
            if (!seen.Add(id))
                return false;
            // Only the active path detects cycles. PlacedOwner can check a holder
            // again while validating the list it just collected.
            try
            {
                if (!sharedValueIds.TryGetValue(id, out SharedOwners? shared))
                {
                    if (!TryFindSingleOwnedParent(ownership, id, out string? parentId, out NeoValueOwnership parentOwnership))
                        return !IsUnplacedRoot(id);
                    return IsPlacedValue(parentOwnership, parentId, seen);
                }
                if (PlacedOwner(ownership, id, shared, null, seen) is not null)
                    return true;
                // A parentless row is placed when the host holds it.
                return FindSharedHolder(ownership, id, shared, null) is null && !IsUnplacedRoot(id);
            }
            finally
            {
                seen.Remove(id);
            }
        }

        /// <summary>
        /// A placed owner of shared row <paramref name="id"/> other than
        /// <paramref name="except"/>, if it has one. The row is searched once
        /// per invocation; after that each lookup checks only the owners
        /// already listed, dropping each one that let go of the row or is no
        /// longer placed.
        /// </summary>
        private (string id, NeoValueOwnership ownership)? PlacedOwner(
            NeoValueOwnership ownership,
            string id,
            SharedOwners shared,
            string? except = null,
            HashSet<string>? seen = null,
            string? replacing = null)
        {
            if (!shared.placedKnown)
            {
                var found = CollectSharedOwners(ownership, id);
                var placed = new List<(string id, NeoValueOwnership ownership)>();
                // A placed check can climb back to this row and look it up
                // again, so the search is stored only once the checks are done.
                foreach (var holder in found)
                    if (IsPlacedValue(holder.ownership, holder.id, seen))
                        placed.Add(holder);
                shared.holders = found;
                shared.placed = placed;
                shared.placedKnown = true;
            }
            // A check below can look this row up again and change the list.
            // Indexing tolerates that.
            List<(string id, NeoValueOwnership ownership)> owners = shared.placed;
            for (int i = 0; i < owners.Count;)
            {
                var owner = owners[i];
                if (!Owns(owner))
                {
                    if (shared.staged is not null)
                        i++;
                    else if (i < owners.Count && owners[i] == owner)
                        owners.RemoveAt(i);
                    continue;
                }
                if (Blocks(owner))
                    return owner;
                i++;
            }
            return shared.staged is { } staged && Owns(staged) && Blocks(staged) ? staged : null;

            bool Owns((string id, NeoValueOwnership ownership) owner) =>
                HoldsSharedRow(owner, ownership, id) && IsPlacedValue(owner.ownership, owner.id, seen);

            // A slot being replaced still owns its graph until commit. Ignore
            // that path for this check only, without evicting cached owners.
            bool Blocks((string id, NeoValueOwnership ownership) owner) =>
                owner.id != except && (replacing is null || !ReleasedByReplacement(owner, replacing));
        }

        private bool ReleasedByReplacement((string id, NeoValueOwnership ownership) owner, string replacing)
        {
            HashSet<string>? seen = null;
            while (!IsBindingOwner(owner.id))
            {
                if (sharedValueIds.TryGetValue(owner.id, out var shared))
                {
                    // A local alias is harmless. A second placed path keeps this row alive.
                    if (PlacedOwner(owner.ownership, owner.id, shared) is not { } placed
                        || PlacedOwner(owner.ownership, owner.id, shared, placed.id) is not null)
                        return false;
                    if (owner.id == replacing)
                        return true;
                    owner = placed;
                }
                else
                {
                    if (owner.id == replacing)
                        return true;
                    if (!TryFindSingleOwnedParent(owner.ownership, owner.id, out string? parent, out var store))
                        return false;
                    owner = (parent, store);
                }
                seen ??= new(System.StringComparer.Ordinal);
                if (!seen.Add(owner.id))
                    return false;
            }
            return false;
        }

        /// <summary>
        /// A slot outside <paramref name="excluded"/> that holds shared row
        /// <paramref name="id"/>. The owners the last search found answer
        /// first, and the row is searched again only when none of them does,
        /// so n slots letting go of one row, or n removed graphs that shared
        /// it, cost O(n) in all.
        /// </summary>
        private (string id, NeoValueOwnership ownership)? FindSharedHolder(
            NeoValueOwnership ownership,
            string id,
            SharedOwners shared,
            System.Predicate<(string id, NeoValueOwnership ownership)>? excluded)
        {
            // A check below can look this row up again and reorder or replace
            // the list. Indexing tolerates that, and a holder it skips is
            // found by the search.
            List<(string id, NeoValueOwnership ownership)> holders = shared.holders;
            for (int i = 0; i < holders.Count;)
            {
                var holder = holders[i];
                if (excluded?.Invoke(holder) == true)
                {
                    i++;
                    continue;
                }
                if (!HoldsSharedRow(holder, ownership, id))
                {
                    if (i >= holders.Count)
                        break;
                    // It let go of the row. Order doesn't matter here.
                    holders[i] = holders[holders.Count - 1];
                    holders.RemoveAt(holders.Count - 1);
                    continue;
                }
                return holder;
            }
            // A slot that took the row since the last search isn't listed.
            var found = CollectSharedOwners(ownership, id);
            shared.holders = found;
            foreach (var holder in found)
                if (excluded is null || !excluded(holder))
                    return holder;
            return null;
        }

        // Into a new list: the search can look the row up again.
        private List<(string id, NeoValueOwnership ownership)> CollectSharedOwners(NeoValueOwnership ownership, string id)
        {
            var found = new List<(string id, NeoValueOwnership ownership)>();
            CollectOwnedParents(ownership, id, found);
            return found;
        }

        /// <summary>
        /// Whether <paramref name="owner"/> still holds shared row
        /// <paramref name="id"/>, by any edge <see cref="CollectOwnedParents"/> finds.
        /// </summary>
        private bool HoldsSharedRow((string id, NeoValueOwnership ownership) owner, NeoValueOwnership ownership, string id)
        {
            if (IsBindingOwner(owner.id))
                return TryFindBindingOwner(ownership, id, out string? binding) && binding == owner.id;
            // An unordered list's entry names its list instead.
            if (TryGetValue(ownership, id, out MemberValue? child) && !child.IsRemoved && child.containerId == owner.id)
                return true;
            if (TryResolveVirtualPlacement(id, out VirtualClassPlacement virtualPlacement)
                && virtualPlacement.parentValueId == owner.id
                && virtualPlacement.ownership == ownership
                && CandidateRetainsVirtualParent(id, virtualPlacement))
                return true;
            MemberValue? row = scriptWriteBatch?.PendingRow(owner.ownership, owner.id);
            if (row is null && !TryGetValue(owner.ownership, owner.id, out row))
                return false;
            return !row.IsRemoved && OwnsChildEdge(owner.id, row, owner.ownership, ownership, id);
        }

        /// <summary>
        /// P127 §8.1. A write that places shared row <paramref name="valueId"/>
        /// makes <paramref name="ownerId"/> its placed owner: the row whose
        /// slot takes it, or a binding when the caller doesn't name one
        /// (null). Until the write commits, reads may or may not see it, so
        /// the owner is only staged. Once it commits, the owner is recorded:
        /// the write's own check found no other placed owner.
        /// </summary>
        private void NotePlacedOwner(NeoWritePlan plan, NeoValueOwnership ownership, string valueId, string? ownerId)
        {
            if (sharedValueIds.Count == 0 || !sharedValueIds.TryGetValue(valueId, out SharedOwners? shared))
                return;
            if (ownerId is not null && shared.placedKnown
                && (shared.staged is not { } earlier || earlier.id == ownerId || !HoldsSharedRow(earlier, ownership, valueId)))
                shared.staged = (ownerId, ownership);
            else
            {
                shared.placedKnown = false;
                shared.placed.Clear();
                shared.staged = null;
            }
            int invocation = invocationsEnded;
            plan.AfterCommit(() =>
            {
                // The host holds what an ended invocation left, which can
                // give the row more placed owners.
                if (invocation == invocationsEnded && sharedValueIds.TryGetValue(valueId, out SharedOwners? current))
                {
                    current.staged = null;
                    RecordPlacedOwner(ownership, valueId, current, ownerId);
                }
            });
        }

        private void RecordPlacedOwner(NeoValueOwnership ownership, string valueId, SharedOwners shared, string? ownerId)
        {
            if (ownerId is null && TryFindBindingOwner(ownership, valueId, out string? binding))
                ownerId = binding;
            // An owner the write doesn't name, or one a later write in its
            // batch let go, leaves the row as it is.
            if (ownerId is null
                || !HoldsSharedRow((ownerId, ownership), ownership, valueId)
                || !IsPlacedValue(ownership, ownerId, null))
                return;
            if (!shared.placedKnown)
            {
                shared.placed.Clear();
                shared.placedKnown = true;
            }
            if (shared.placed.Contains((ownerId, ownership)))
                return;
            shared.placed.Add((ownerId, ownership));
            // It answers the lookups that follow without another search.
            if (shared.holders.Count == 0 || shared.holders[^1] != (ownerId, ownership))
                shared.holders.Add((ownerId, ownership));
        }

        /// <summary>
        /// Whether an unplaced graph owns <paramref name="valueId"/>. A
        /// parentless local keeps the local alias rules. The probe only
        /// reads, so it leaves the held batch pending.
        /// </summary>
        internal bool IsUnplacedOwnedValue(NeoValueOwnership ownership, string valueId)
        {
            if (executionRootIds.Count == 0)
                return false;
            commitsUnderScriptBatch++;
            try
            {
                return TryFindOwnedParent(ownership, valueId, out _, out _) && !IsPlacedValue(ownership, valueId);
            }
            finally
            {
                commitsUnderScriptBatch--;
            }
        }

        /// <summary>
        /// The placed parent that owns <paramref name="valueId"/>, unless its
        /// ancestry reaches a row the write releases; else null. The probe only reads.
        /// </summary>
        internal string? PlacedOwnerOf(NeoValueOwnership ownership, string valueId, string? released, string? alsoReleased)
        {
            commitsUnderScriptBatch++;
            try
            {
                if (!TryFindOwnedParent(ownership, valueId, out string? parentId, out NeoValueOwnership parentOwnership)
                    || !IsPlacedValue(ownership, valueId))
                    return null;
                // A placed row's ancestry ends at its root. A tuple or collection
                // a Clear or Remove let go of is no root.
                string id = parentId;
                var seen = new HashSet<string>(System.StringComparer.Ordinal);
                while (seen.Add(id))
                {
                    if (id == released || id == alsoReleased || replacedStatics?.Contains(id) == true)
                        return null;
                    if (IsBindingOwner(id))
                        return parentId;
                    if (!TryGetValue(parentOwnership, id, out MemberValue? held) || held.IsRemoved)
                        return null;
                    NeoValueOwnership heldIn = parentOwnership;
                    if (!TryFindOwnedParent(heldIn, id, out string? next, out parentOwnership))
                        return IsClassRow(heldIn, id) ? parentId : null;
                    id = next;
                }
                return null;
            }
            finally
            {
                commitsUnderScriptBatch--;
            }
        }

        private static bool IsBindingOwner(string id) =>
            id.StartsWith("member:", System.StringComparison.Ordinal)
            || id.StartsWith("static:", System.StringComparison.Ordinal);

        /// <summary>
        /// Whether the row a slot belongs to is placed. Null names a slot
        /// whose owner the caller doesn't say, which counts as placed.
        /// </summary>
        private bool IsPlacedDestination(NeoValueOwnership ownership, string? destinationParentId) =>
            destinationParentId is null || IsPlacedValue(ownership, destinationParentId);

        /// <summary>Every owned parent of a row an unplaced graph shares.</summary>
        private void CollectOwnedParents(
            NeoValueOwnership childOwnership,
            string childValueId,
            List<(string id, NeoValueOwnership ownership)> into)
        {
            if (TryGetValue(childOwnership, childValueId, out MemberValue? child)
                && !child.IsRemoved
                && child.containerId is string containerId)
            {
                into.Add((containerId, TryFindContainerOwnership(containerId, childOwnership, out NeoValueOwnership containerOwnership)
                    ? containerOwnership
                    : childOwnership));
            }
            if (TryResolveVirtualPlacement(childValueId, out VirtualClassPlacement virtualPlacement)
                && virtualPlacement.ownership == childOwnership
                && CandidateRetainsVirtualParent(childValueId, virtualPlacement))
                into.Add((virtualPlacement.parentValueId, virtualPlacement.parentOwnership));
            CollectOwningParentRows(childOwnership, childValueId, into, out _);
            if (TryFindBindingOwner(childOwnership, childValueId, out string? binding))
                into.Add((binding, childOwnership));
        }

        /// <summary>
        /// P127 §8.1. A slot of a stored row takes a value an unplaced
        /// graph's slot holds, and the graph keeps referring to it.
        /// </summary>
        private void ShareValue(string valueId, Member? member = null)
        {
            if (!sharedValueIds.TryGetValue(valueId, out SharedOwners? shared))
                sharedValueIds.Add(valueId, shared = new SharedOwners());
            if (member is null)
                return;
            shared.member = member;
            shared.memberInferred = true;
        }

        /// <summary>
        /// Whether a Save slot took <paramref name="valueId"/> from an unplaced
        /// Session graph, whose slot names Session and still refers to it.
        /// </summary>
        private bool IsSharedIntoSave(string valueId) =>
            IsSharedValue(valueId)
            && !HasWritableValue(NeoValueOwnership.Session, valueId)
            && HasWritableValue(PersistedOwnership, valueId);

        /// <summary>
        /// Finds a shared row <paramref name="ownership"/> doesn't have. It
        /// moves to Save when a Save slot takes it, and back when that slot
        /// lets go, which reading the row can commit.
        /// </summary>
        internal bool FollowSharedRow(string valueId, ref NeoValueOwnership ownership)
        {
            if (!IsSharedValue(valueId)
                || ownership != NeoValueOwnership.Session && ownership != PersistedOwnership
                || HasWritableValue(ownership, valueId))
                return false;
            NeoValueOwnership other = ownership == NeoValueOwnership.Session ? PersistedOwnership : NeoValueOwnership.Session;
            if (!HasWritableValue(other, valueId))
                return false;
            ownership = other;
            return true;
        }

        /// <summary>
        /// Moves the rows <see cref="SharedRowsKept"/> found
        /// <paramref name="returning"/> back into Session, under the same id.
        /// </summary>
        private void ReturnToUnplacedGraphs(NeoWritePlan plan, List<string> returning, Dictionary<string, Member?> kept)
        {
            HashSet<string>? moved = null;
            NeoScript.NSGetterEvaluator.Context? movedBy = null;
            foreach (string id in returning)
            {
                if (moved?.Contains(id) == true)
                    continue;
                movedBy ??= sharedValueIds[id].movedBy;
                CaptureListenerMove(plan, PersistedOwnership, NeoValueOwnership.Session, id, kept[id]);
                int localRows = -1;
                PromoteValueGraph(plan, PersistedOwnership, NeoValueOwnership.Session, id,
                    moved ??= new HashSet<string>(System.StringComparer.Ordinal), ref localRows, kept[id], null);
            }
            if (moved is null)
                return;
            plan.HeldBy?.MoveAttachments(moved, PersistedOwnership, NeoValueOwnership.Session);
            if (movedBy is not null)
                plan.AfterCommit(() => NeoScript.NSGetterEvaluator.RetargetCachedRowsAfterMove(
                    movedBy, PersistedOwnership, NeoValueOwnership.Session, moved));
        }

        internal void NoteMovedBy(IEnumerable<string> valueIds, NeoScript.NSGetterEvaluator.Context context)
        {
            if (sharedValueIds.Count == 0)
                return;
            foreach (string id in valueIds)
                if (sharedValueIds.TryGetValue(id, out SharedOwners? shared))
                    shared.movedBy = context;
        }

        /// <summary>
        /// The local collections the running script copied into several rows
        /// with one assignment. Null until it does.
        /// </summary>
        private CopiedCollections? copiedCollections;

        private sealed class CopiedCollections
        {
            // Each collection's last copy, which owns it.
            internal readonly Dictionary<object, (NeoValueOwnership ownership, string id)> owners =
                new(NeoScript.NSGetterEvaluator.ReferenceEqualityComparer.Instance);
            // The owners whose contents no write replaced.
            internal readonly HashSet<(NeoValueOwnership ownership, string id)> rows = new();
        }

        // The class values the running script's static assignments replaced. One
        // can stay as its static's authored value, so it still reads as placed.
        private HashSet<string>? replacedStatics;

        internal void NoteReplacedStatic(string valueId)
        {
            if (InScriptWrites)
                (replacedStatics ??= new(System.StringComparer.Ordinal)).Add(valueId);
        }

        internal void NoteCopiedCollection(object collection, NeoValueOwnership ownership, string valueId)
        {
            if (!InScriptWrites)
                return;
            copiedCollections ??= new CopiedCollections();
            if (copiedCollections.owners.TryGetValue(collection, out var previous))
                copiedCollections.rows.Remove(previous);
            copiedCollections.owners[collection] = (ownership, valueId);
            copiedCollections.rows.Add((ownership, valueId));
        }

        internal void ForgetCopiedCollection(NeoValueOwnership ownership, string valueId) =>
            copiedCollections?.rows.Remove((ownership, valueId));

        /// <summary>
        /// The last row <paramref name="collection"/> was copied into, while a
        /// placed slot holds it. That row owns the collection; null without one.
        /// </summary>
        internal (NeoValueOwnership ownership, string id)? CopiedCollectionOwner(NeoWritePlan plan, object collection)
        {
            if (copiedCollections is null
                || !copiedCollections.owners.TryGetValue(collection, out var owner)
                || !copiedCollections.rows.Contains(owner)
                || plan.Resolve(owner.ownership, owner.id) is not { IsRemoved: false }
                || plan.HeldBy?.RemovesReference(owner.ownership, owner.id) == true)
                return null;
            using (ReadCandidate(plan))
                return PlacedOwnerOf(owner.ownership, owner.id, null, null) is not null ? owner : null;
        }

        internal bool IsSharedValue(string valueId) => sharedValueIds.Count != 0 && sharedValueIds.ContainsKey(valueId);

        /// <summary>
        /// P127 §8.1. Whether a slot of <paramref name="slotOwnerId"/> (a row,
        /// or a <c>static:</c> binding) that lets go of <paramref name="valueId"/>
        /// leaves it to another slot. That slot keeps the row and its value,
        /// so the letting-go slot takes a fresh row instead of writing into it.
        /// </summary>
        internal bool ReleasesSharedRow(NeoValueOwnership ownership, string valueId, string slotOwnerId)
        {
            if (sharedValueIds.Count == 0 || !sharedValueIds.TryGetValue(valueId, out SharedOwners? shared))
                return false;
            // A Session slot can hold a row that a Save slot moved to Save.
            NeoValueOwnership rowOwnership = ownership;
            FollowSharedRow(valueId, ref rowOwnership);
            if (FindSharedHolder(rowOwnership, valueId, shared, holder => holder.id == slotOwnerId) is not null)
                return true;
            // Two slots of one row can hold it too.
            if (IsBindingOwner(slotOwnerId) || !TryGetValue(ownership, slotOwnerId, out MemberValue? owner))
                return false;
            int slots = 0;
            switch (scriptWriteBatch?.PendingRow(ownership, slotOwnerId) ?? owner)
            {
                case ObjectMemberValue { value: { } fields } map:
                    if (fields.ContainsKey(valueId) && TryInferMemberForValueId(slotOwnerId, out Member? member)
                        && TryResolveDictionaryKeyMember(member, map) is not null)
                        slots++;
                    foreach (string id in fields.Values)
                        if (id == valueId)
                            slots++;
                    break;
                case ArrayMemberValue { value: { } entries }:
                    foreach (string id in entries)
                        if (id == valueId)
                            slots++;
                    break;
            }
            return slots > 1;
        }

        /// <summary>
        /// Storing a graph makes each of its slots a placed owner, so every
        /// aggregate it reaches needs exactly one: its slot here. A value two
        /// of its slots share, or one another placed slot also holds,
        /// refuses. Each shared row the graph reaches gets its slot here as
        /// its placed owner once the write commits.
        /// </summary>
        private void AssertPlaceableGraph(NeoWritePlan plan, NeoValueOwnership ownership, string rootId, string? replacing, Member? rootMember = null)
        {
            // Only sharing gives a row a second owner.
            if (sharedValueIds.Count == 0)
                return;
            var walk = new PlaceableGraphWalk(rootId, replacing);
            if (rootMember is null && sharedValueIds.TryGetValue(rootId, out SharedOwners? sharedRoot))
                rootMember = SharedMember(rootId, sharedRoot);
            else if (rootMember is null)
                TryInferMemberForValueId(rootId, out rootMember);
            walk.pending.Push((rootId, rootMember));
            while (walk.pending.Count != 0)
            {
                var (parentId, parentMember) = walk.pending.Pop();
                MemberValue? parent = PlanRow(plan, ownership, parentId);
                if (parent is null)
                    continue;
                foreach (var child in EnumerateOwnedChildLinks(parent, parentMember))
                    if (ChildOwnership(child.member, ownership) == ownership)
                        ReachPlacedChild(plan, ownership, walk, parentId, child.valueId, child.member);
                // An unordered list's entries name it as their container
                // instead of being listed in its row.
                if (parentMember is ListMember list && IsUnorderedList(list)
                    && TryResolveCollectionEntryMember(list, parent) is { } entryMember
                    && ChildOwnership(entryMember, ownership) == ownership)
                {
                    var entries = new HashSet<string>(EnumerateContainerMemberValueIds(ownership, parentId), System.StringComparer.Ordinal);
                    entries.UnionWith(plan.ContainerCandidates(parentId));
                    foreach (string entryId in entries)
                        if (PlanRow(plan, ownership, entryId)?.containerId == parentId)
                            ReachPlacedChild(plan, ownership, walk, parentId, entryId, entryMember);
                }
            }
            if (walk.shared is not null)
                foreach (var (valueId, ownerId) in walk.shared)
                    NotePlacedOwner(plan, ownership, valueId, ownerId);
        }

        private sealed class PlaceableGraphWalk
        {
            internal readonly string rootId;
            internal readonly string? replacing;
            internal readonly HashSet<string> reached;
            internal readonly Stack<(string id, Member? member)> pending = new();
            // The shared rows reached, each with its slot's row in the graph.
            internal List<(string valueId, string ownerId)>? shared;

            internal PlaceableGraphWalk(string rootId, string? replacing)
            {
                this.replacing = replacing;
                this.rootId = rootId;
                reached = new HashSet<string>(System.StringComparer.Ordinal) { rootId };
            }
        }

        private void ReachPlacedChild(
            NeoWritePlan plan,
            NeoValueOwnership ownership,
            PlaceableGraphWalk walk,
            string parentId,
            string childId,
            Member? childMember)
        {
            // A Save slot that took the row from this graph owns it.
            NeoValueOwnership store = ownership;
            if (FollowSharedRow(childId, ref store)
                && PlacedOwner(store, childId, sharedValueIds[childId], parentId, replacing: walk.replacing) is { } saved)
                throw new System.InvalidOperationException(OwnershipError(childId, saved.id, SlotName(parentId, childId)));
            MemberValue? row = PlanRow(plan, ownership, childId);
            if (row is null || !IsSharedAggregate(row))
                return;
            if (!walk.reached.Add(childId))
                throw new System.InvalidOperationException(SharedInGraphError(plan, ownership, walk.rootId, childId));
            if (sharedValueIds.TryGetValue(childId, out SharedOwners? shared))
            {
                if (PlacedOwner(ownership, childId, shared, parentId, replacing: walk.replacing) is { } owner)
                    throw new System.InvalidOperationException(OwnershipError(childId, owner.id, SlotName(parentId, childId)));
                (walk.shared ??= new List<(string valueId, string ownerId)>()).Add((childId, parentId));
            }
            walk.pending.Push((childId, childMember));
        }

        // The placement walk visits siblings before descendants. Only on a
        // refusal, follow the owning slots in declaration order so a value in
        // both Cats[1] and Pet names the first declared field as its owner.
        private string SharedInGraphError(NeoWritePlan plan, NeoValueOwnership ownership, string rootId, string sharedId)
        {
            var visited = new HashSet<string>();
            var pending = new Stack<(string id, Member? member, string? parent, string? key, int? index)>();
            TryInferMemberForValueId(rootId, out var rootMember);
            pending.Push((rootId, rootMember, null, null, null));
            string? first = null;
            while (pending.Count != 0)
            {
                var (id, member, parent, key, index) = pending.Pop();
                if (id == sharedId && parent is not null)
                {
                    string? slot = SlotName(parent, id, key, entryIndex: index);
                    if (first is not null)
                        return FormatOwnershipError(sharedId, first, slot);
                    first = slot;
                    continue;
                }
                if (!visited.Add(id) || PlanRow(plan, ownership, id) is not { } row || !IsSharedAggregate(row))
                    continue;
                var children = new List<(string id, Member? member, string? key, int? index)>();
                if (row is ObjectMemberValue { classId: { } classId } obj && TryGetClass(classId, out _))
                {
                    foreach (var entry in ResolveInstanceSurfaceSchema(classId))
                        if (ClassChildValueId(obj, entry.schemaKey) is { } child
                            && TryResolveOwnedChildMember(obj, member, entry.schemaKey) is { } field)
                            children.Add((child, field, entry.schemaKey, null));
                }
                else
                {
                    var links = EnumerateOwnedChildLinks(row, member).GetEnumerator();
                    try
                    {
                        while (links.MoveNext())
                            children.Add((links.Current.valueId, links.Current.member, links.CurrentFieldKey, links.CurrentEntryIndex));
                    }
                    finally
                    {
                        links.Dispose();
                    }
                }
                for (int i = children.Count - 1; i >= 0; i--)
                {
                    var child = children[i];
                    if (ChildOwnership(child.member, ownership) == ownership)
                        pending.Push((child.id, child.member, id, child.key, child.index));
                }
            }
            return FormatOwnershipError(sharedId, first, null);
        }

        private static MemberValue? PlanRow(NeoWritePlan plan, NeoValueOwnership ownership, string id) =>
            plan.HeldBy?.PendingRow(ownership, id) ?? plan.Resolve(ownership, id);

        // A row that holds other rows is shared by reference; a scalar row is a value.
        private static bool IsSharedAggregate(MemberValue row) =>
            row is ObjectMemberValue { HasPayload: true, valueType: null } or ArrayMemberValue { value: not null };

        // Resolve names only on a refusal. Successful graph writes don't walk
        // ancestors or build paths, and anonymous slots never expose row ids.
        internal string OwnershipError(string valueId, string parentId, string? destination)
            => FormatOwnershipError(valueId, SlotName(parentId, valueId), destination);

        private string FormatOwnershipError(string valueId, string? owner, string? destination)
        {
            string subject = "A value";
            if (ResolveValueRow(valueId) is ObjectMemberValue row
                && NeoGeneratedTypesSupport.ResolveClassValueClassId(this, valueId, row) is { } classId
                && TryGetClass(classId, out var type))
                subject += $" of type '{type.name}'";
            string by = owner is null ? "another slot" : $"'{owner}'";
            if (owner is not null && owner == destination)
                by = $"another {by}";
            string to = destination is null ? "" : $" to '{destination}'";
            return $"{subject} is already owned by {by} and cannot be attached{to}. Call Clone() explicitly.";
        }

        internal string? DeclaredSlotName(string memberId) =>
            FindSchemaPlacement(memberId) is { } slot ? $"{slot.ownerClass.name}.{slot.schemaKey}" : null;

        private string? RowPath(string id, HashSet<string> visited)
        {
            if (!visited.Add(id))
                return null;
            if (TryGetValueOwnership(id, out var ownership)
                && TryFindOwnedParent(ownership, id, out string? parent))
                return SlotName(parent, id, visited: visited);
            return TryInferMemberForValueId(id, out var member) ? DeclaredSlotName(member.id) : null;
        }

        private string? SlotName(string parentId, string? childId, string? key = null, HashSet<string>? visited = null, int? entryIndex = null)
        {
            if (IsBindingOwner(parentId))
                return DeclaredSlotName(parentId.Substring(parentId.IndexOf(':') + 1));
            MemberValue? parent = ResolveValueRow(parentId);
            if (scriptWriteBatch is not null && TryGetValueOwnership(parentId, out var store))
                parent = scriptWriteBatch?.PendingRow(store, parentId) ?? parent;
            if (parent is null)
                return null;
            visited ??= new();
            if (childId is not null && parent.comparer?.valueId == childId)
                return RowPath(parentId, visited) is { } collection ? $"{collection}.Comparer" : null;
            if (parent is ObjectMemberValue { value: { } fields } obj)
            {
                if (NeoGeneratedTypesSupport.ResolveClassValueClassId(this, parentId, obj) is { } classId
                    && TryGetClass(classId, out var type))
                {
                    if (key is null && childId is not null)
                        foreach (var entry in ResolveInstanceSurfaceSchema(classId))
                            if (ClassChildValueId(obj, entry.schemaKey) == childId)
                            {
                                key = entry.schemaKey;
                                break;
                            }
                    if (key is null)
                        return null;
                    if (TryGetValueOwnership(parentId, out var ownership)
                        && TryFindOwnedParent(ownership, parentId, out string? holder)
                        && !IsBindingOwner(holder) && visited.Add(parentId)
                        && SlotName(holder, parentId, visited: visited) is { } path)
                        return $"{path}.{key}";
                    return TryResolveMergedSchemaMember(classId, key, out var field)
                        ? DeclaredSlotName(field.id) ?? $"{type.name}.{key}"
                        : null;
                }
                if (childId is not null && fields.ContainsKey(childId)
                    && TryInferMemberForValueId(parentId, out Member? dictionary)
                    && TryResolveDictionaryKeyMember(dictionary, obj) is not null)
                    return RowPath(parentId, visited) is { } owner ? $"{owner}.Keys" : null;
                if (key is null && childId is not null)
                    foreach (var field in fields)
                        if (field.Value == childId)
                        {
                            key = field.Key;
                            break;
                        }
                if (key is null)
                    return null;
                return RowPath(parentId, visited) is { } dict ? $"{dict}[{key}]" : null;
            }
            if (RowPath(parentId, visited) is not { } container)
                return null;
            if (parent is ArrayMemberValue { value: { } entries } && childId is not null)
            {
                int index = entryIndex ?? System.Array.IndexOf(entries, childId);
                if (index >= 0)
                    return TryInferMemberForValueId(parentId, out var member) && member is TupleMember
                        ? $"{container}.Item{index + 1}"
                        : $"{container}[{index}]";
            }
            return container;
        }

        /// <summary>
        /// The rows of a graph about to be removed that another owner still
        /// holds, with what they hold. Removal skips them. The graph's
        /// <paramref name="members"/>, when known, spare inferring each kept
        /// row's member again. Slots in <paramref name="removed"/> go in the
        /// same removal. <paramref name="returning"/> gets the Save rows
        /// that only unplaced Session graphs hold now, and
        /// <paramref name="held"/> every row another owner still holds.
        /// </summary>
        private Dictionary<string, Member?>? SharedRowsKept(
            NeoValueOwnership ownership,
            ICollection<string> removals,
            IReadOnlyDictionary<string, Member?>? members = null,
            List<string>? returning = null,
            List<string>? held = null,
            HashSet<string>? removed = null)
        {
            if (sharedValueIds.Count == 0)
                return null;
            HashSet<string>? removing = null;
            Dictionary<string, Member?>? kept = null;
            foreach (string id in removals)
            {
                if (!sharedValueIds.TryGetValue(id, out SharedOwners? shared))
                    continue;
                removing ??= removals as HashSet<string> ?? new HashSet<string>(removals, System.StringComparer.Ordinal);
                if (FindSharedHolder(ownership, id, shared, holder => LetsGo(holder.id)
                    || ownership == PersistedOwnership && holder.ownership == NeoValueOwnership.Session) is null)
                {
                    // The search just listed every slot that holds the row.
                    if (shared.holders.TrueForAll(holder => LetsGo(holder.id)))
                        continue;
                    returning?.Add(id);
                }
                held?.Add(id);
                CollectOwnedGraph(
                    ownership,
                    id,
                    members is not null && members.TryGetValue(id, out Member? member) ? member : SharedMember(id, shared),
                    kept ??= new Dictionary<string, Member?>(System.StringComparer.Ordinal));
            }
            return kept;

            bool LetsGo(string holderId) => removing!.Contains(holderId) || removed?.Contains(holderId) == true;
        }

        private static readonly IReadOnlyDictionary<string, Member?> NoKeptRows = new Dictionary<string, Member?>();

        /// <summary>
        /// P127 §8.1. The rows of the graph a slot let go of, rooted at
        /// <paramref name="rootId"/>, that a slot outside it and
        /// <paramref name="removed"/> still holds, with what they hold. The
        /// graph's retained copy refers to them, as the let-go object's C#
        /// reference does. Null when no row is shared.
        /// </summary>
        private IReadOnlyDictionary<string, Member?>? RetainedSharedRows(
            NeoWritePlan plan,
            NeoValueOwnership ownership,
            string rootId,
            Member? rootMember,
            HashSet<string>? removed)
        {
            if (sharedValueIds.Count == 0)
                return null;
            using (ReadCandidate(plan))
            {
                var graph = new Dictionary<string, Member?>(System.StringComparer.Ordinal);
                CollectOwnedGraph(ownership, rootId, rootMember, graph);
                return SharedRowsKept(ownership, graph.Keys, graph, removed: removed) ?? NoKeptRows;
            }
        }

        /// <summary>
        /// The row a retained copy uses for shared row <paramref name="id"/>:
        /// the row itself when a slot outside the let-go graph holds it, or
        /// its one copy when the copy already reached it through another of
        /// the graph's slots. Null for a row the copy copies.
        /// </summary>
        private string? RetainedSharedRow(
            NeoWritePlan plan,
            NeoValueOwnership ownership,
            string id,
            ClonedValueOccurrence copies,
            HashSet<string> path,
            string? containerId)
        {
            MemberValue? row;
            string? rowId;
            if (copies.Kept!.ContainsKey(id))
            {
                rowId = id;
                row = PlanRow(plan, ownership, id);
                if (row is not null && containerId is not null && row.containerId != containerId)
                {
                    row = CloneValueRow(row);
                    plan.Set(ownership, row, silent: true);
                }
            }
            else if (IsSharedValue(id) && !path.Contains(id) && copies.TryResolve((ownership, id), out rowId))
            {
                // Two of the copy's slots hold its row now.
                ShareValue(rowId!);
                plan.Rows.TryGetValue((ownership, rowId!), out row);
            }
            else
                return null;
            // An unordered list's entry names its list, which is the copy's now.
            if (row is not null && containerId is not null)
                row.containerId = containerId;
            return rowId;
        }

        /// <summary>
        /// The member that holds shared row <paramref name="valueId"/>. Its
        /// row stores what that member leaves open of its type, so the answer
        /// stands until another slot places the row.
        /// </summary>
        private Member? SharedMember(string valueId, SharedOwners shared)
        {
            if (!shared.memberInferred)
            {
                shared.member = TryInferMemberForValueId(valueId, out Member? member) ? member : null;
                shared.memberInferred = true;
            }
            return shared.member;
        }

        internal void ForgetSharedMember(string valueId)
        {
            if (sharedValueIds.Count != 0 && sharedValueIds.TryGetValue(valueId, out SharedOwners? shared))
                shared.memberInferred = false;
        }

        /// <summary>
        /// The rows <paramref name="rootId"/>'s graph owns in its own store,
        /// and the root, each with the member that holds it.
        /// </summary>
        private void CollectOwnedGraph(
            NeoValueOwnership ownership,
            string rootId,
            Member? rootMember,
            Dictionary<string, Member?> into)
        {
            var pending = new Stack<(string id, Member? member)>();
            pending.Push((rootId, rootMember));
            while (pending.Count != 0)
            {
                var (id, member) = pending.Pop();
                if (!into.TryAdd(id, member) || !TryGetValue(ownership, id, out MemberValue? row))
                    continue;
                foreach (var child in EnumerateOwnedChildLinks(row, member))
                    if (ChildOwnership(child.member, ownership) == ownership)
                        pending.Push((child.valueId, child.member));
                if (member is ListMember list && IsUnorderedList(list)
                    && TryResolveCollectionEntryMember(member) is { } entryMember
                    && ChildOwnership(entryMember, ownership) == ownership)
                    foreach (string entryId in EnumerateContainerMemberValueIds(ownership, id))
                        pending.Push((entryId, entryMember));
            }
        }

        // A shared row whose other owners are gone is an ordinary tree row again.
        private void PruneSharedValues()
        {
            if (sharedValueIds.Count == 0)
                return;
            List<string>? single = null;
            var parents = new List<(string id, NeoValueOwnership ownership)>();
            foreach (string id in sharedValueIds.Keys)
            {
                parents.Clear();
                if (TryGetValueOwnership(id, out NeoValueOwnership ownership))
                    CollectOwnedParents(ownership, id, parents);
                if (parents.Count <= 1)
                    (single ??= new List<string>()).Add(id);
            }
            if (single is not null)
                foreach (string id in single)
                    sharedValueIds.Remove(id);
        }
    }
}
