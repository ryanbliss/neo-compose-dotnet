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
        // the owners its last lookup found, so a row many slots share isn't
        // searched again on every write.
        private readonly Dictionary<string, SharedOwners> sharedValueIds = new(System.StringComparer.Ordinal);

        // Advances when a write places a graph, which can give a shared row a
        // placed owner. A shared row's cached answer holds until then.
        private int placementEpoch;

        private sealed class SharedOwners
        {
            // The epoch the owners were found in; -1 when they are unknown.
            internal int epoch = -1;
            // A slot that holds the row, and the placed slot that owns it, if any.
            internal (string id, NeoValueOwnership ownership)? held;
            internal (string id, NeoValueOwnership ownership)? placed;
        }

        internal void NoteExecutionRoot(string valueId) => executionRootIds.Add(valueId);

        internal void ForgetExecutionRoots(IEnumerable<string> valueIds)
        {
            foreach (string id in valueIds)
                executionRootIds.Remove(id);
            // A root the host now holds is placed.
            placementEpoch++;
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
            if (FindSharedOwners(childOwnership, childValueId, shared) is not { } owner)
                return false;
            (parentValueId, parentOwnership) = owner;
            return true;
        }

        /// <summary>Whether a stored root holds <paramref name="valueId"/>, through any owner.</summary>
        internal bool IsPlacedValue(NeoValueOwnership ownership, string valueId) =>
            // With no invocation running, every Session root is the host's.
            executionRootIds.Count == 0 || IsPlacedValue(ownership, valueId, null);

        private bool IsPlacedValue(NeoValueOwnership ownership, string id, HashSet<string>? seen)
        {
            if (IsBindingOwner(id) || ownership != NeoValueOwnership.Session)
                return true;
            // A cycle ends as unplaced.
            seen ??= new HashSet<string>(System.StringComparer.Ordinal);
            if (!seen.Add(id))
                return false;
            if (!sharedValueIds.TryGetValue(id, out SharedOwners? shared))
            {
                if (!TryFindSingleOwnedParent(ownership, id, out string? parentId, out NeoValueOwnership parentOwnership))
                    return !executionRootIds.Contains(id);
                return IsPlacedValue(parentOwnership, parentId, seen);
            }
            if (FindSharedOwners(ownership, id, shared, seen) is null)
                return !executionRootIds.Contains(id);
            return shared.placed is not null;
        }

        /// <summary>
        /// An owner of shared row <paramref name="id"/>: its placed one when
        /// it has one. The owners a lookup finds stand until one of them lets
        /// go of the row or a write places a graph, so a row any number of
        /// slots share costs one search per such change.
        /// </summary>
        private (string id, NeoValueOwnership ownership)? FindSharedOwners(
            NeoValueOwnership ownership,
            string id,
            SharedOwners shared,
            HashSet<string>? seen = null)
        {
            if (shared.epoch == placementEpoch
                && (shared.placed is not { } placed
                    || (HoldsSharedRow(placed, ownership, id) && IsPlacedValue(placed.ownership, placed.id, seen))))
            {
                if (shared.placed is { } stillPlaced)
                    return stillPlaced;
                if (shared.held is { } held && HoldsSharedRow(held, ownership, id))
                    return held;
            }
            var parents = new List<(string id, NeoValueOwnership ownership)>();
            CollectOwnedParents(ownership, id, parents);
            shared.epoch = placementEpoch;
            shared.held = parents.Count == 0 ? null : parents[0];
            shared.placed = null;
            foreach (var parent in parents)
                if (IsPlacedValue(parent.ownership, parent.id, seen))
                {
                    shared.placed = parent;
                    break;
                }
            return shared.placed ?? shared.held;
        }

        /// <summary>Whether <paramref name="owner"/> still holds shared row <paramref name="id"/> in a slot.</summary>
        private bool HoldsSharedRow((string id, NeoValueOwnership ownership) owner, NeoValueOwnership ownership, string id)
        {
            if (IsBindingOwner(owner.id))
                return TryFindBindingOwner(ownership, id, out string? binding) && binding == owner.id;
            MemberValue? row = scriptWriteBatch?.PendingRow(owner.ownership, owner.id);
            if (row is null && !TryGetValue(owner.ownership, owner.id, out row))
                return false;
            return !row.IsRemoved && OwnsChildEdge(owner.id, row, owner.ownership, ownership, id);
        }

        /// <summary>
        /// A write that places a graph can give a shared row a placed owner,
        /// so each shared row's owners are found again after it commits.
        /// </summary>
        private void NotePlacement(NeoWritePlan plan)
        {
            if (sharedValueIds.Count == 0)
                return;
            placementEpoch++;
            plan.AfterCommit(() => placementEpoch++);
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
            if (TryResolveVirtualPlacement(childValueId, out VirtualClassPlacement? virtualPlacement)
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
        private void ShareValue(string valueId)
        {
            if (!sharedValueIds.ContainsKey(valueId))
                sharedValueIds.Add(valueId, new SharedOwners());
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
            if (!IsSharedValue(valueId))
                return false;
            var parents = new List<(string id, NeoValueOwnership ownership)>();
            CollectOwnedParents(ownership, valueId, parents);
            foreach (var parent in parents)
                if (parent.id != slotOwnerId)
                    return true;
            // Two slots of one row can hold it too.
            if (IsBindingOwner(slotOwnerId) || !TryGetValue(ownership, slotOwnerId, out MemberValue? owner))
                return false;
            int slots = 0;
            switch (scriptWriteBatch?.PendingRow(ownership, slotOwnerId) ?? owner)
            {
                case ObjectMemberValue { value: { } fields }:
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
        /// refuses. A graph that reaches a shared row can give it a placed
        /// owner, so its owners are found again once the write commits.
        /// </summary>
        private void AssertPlaceableGraph(NeoWritePlan plan, NeoValueOwnership ownership, string rootId)
        {
            // Only sharing gives a row a second owner.
            if (sharedValueIds.Count == 0)
                return;
            bool reachesShared = false;
            var reached = new HashSet<string>(System.StringComparer.Ordinal) { rootId };
            var pending = new Stack<(string id, Member? member)>();
            pending.Push((rootId, TryInferMemberForValueId(rootId, out Member? rootMember) ? rootMember : null));
            var parents = new List<(string id, NeoValueOwnership ownership)>();
            while (pending.Count != 0)
            {
                var (parentId, parentMember) = pending.Pop();
                MemberValue? parent = plan.HeldBy?.PendingRow(ownership, parentId) ?? plan.Resolve(ownership, parentId);
                if (parent is null)
                    continue;
                foreach (var child in EnumerateOwnedChildLinks(parent, parentMember))
                {
                    if (ChildOwnership(child.member, ownership) != ownership)
                        continue;
                    MemberValue? row = plan.HeldBy?.PendingRow(ownership, child.valueId) ?? plan.Resolve(ownership, child.valueId);
                    if (row is null || !IsSharedAggregate(row))
                        continue;
                    if (!reached.Add(child.valueId))
                        throw AlreadyOwned(child.valueId, parentId);
                    if (sharedValueIds.ContainsKey(child.valueId))
                    {
                        reachesShared = true;
                        parents.Clear();
                        CollectOwnedParents(ownership, child.valueId, parents);
                        foreach (var owner in parents)
                            if (owner.id != parentId && IsPlacedValue(owner.ownership, owner.id))
                                throw AlreadyOwned(child.valueId, owner.id);
                    }
                    pending.Push((child.valueId, child.member));
                }
            }
            if (reachesShared)
                NotePlacement(plan);
        }

        // A row that holds other rows is shared by reference; a scalar row is a value.
        private static bool IsSharedAggregate(MemberValue row) =>
            row is ObjectMemberValue { value: not null, valueType: null } or ArrayMemberValue { value: not null };

        private static System.InvalidOperationException AlreadyOwned(string valueId, string parentId) =>
            new($"Class value '{valueId}' is already owned by parent value '{parentId}' and cannot be assigned to another parent. Use .Clone() to create an independent Class value before assigning it.");

        /// <summary>
        /// The rows of a graph about to be removed that another owner still
        /// holds, with what they hold. Removal skips them. The graph's
        /// <paramref name="members"/>, when known, spare inferring each kept
        /// row's member again.
        /// </summary>
        private Dictionary<string, Member?>? SharedRowsKept(
            NeoValueOwnership ownership,
            ICollection<string> removals,
            IReadOnlyDictionary<string, Member?>? members = null)
        {
            if (sharedValueIds.Count == 0)
                return null;
            HashSet<string>? removing = null;
            Dictionary<string, Member?>? kept = null;
            var parents = new List<(string id, NeoValueOwnership ownership)>();
            foreach (string id in removals)
            {
                if (!sharedValueIds.ContainsKey(id))
                    continue;
                removing ??= removals as HashSet<string> ?? new HashSet<string>(removals, System.StringComparer.Ordinal);
                parents.Clear();
                CollectOwnedParents(ownership, id, parents);
                foreach (var parent in parents)
                    if (!removing.Contains(parent.id))
                    {
                        CollectOwnedGraph(
                            ownership,
                            id,
                            members is not null && members.TryGetValue(id, out Member? member) ? member : InferredMember(id),
                            kept ??= new Dictionary<string, Member?>(System.StringComparer.Ordinal));
                        break;
                    }
            }
            return kept;
        }

        private Member? InferredMember(string valueId) =>
            TryInferMemberForValueId(valueId, out Member? member) ? member : null;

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
