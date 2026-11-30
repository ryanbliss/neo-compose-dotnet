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
        // them. Only these can have more than one owned parent.
        private readonly HashSet<string> sharedValueIds = new(System.StringComparer.Ordinal);

        internal void NoteExecutionRoot(string valueId) => executionRootIds.Add(valueId);

        internal void ForgetExecutionRoots(IEnumerable<string> valueIds)
        {
            foreach (string id in valueIds)
                executionRootIds.Remove(id);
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
            if (sharedValueIds.Count == 0 || !sharedValueIds.Contains(childValueId))
                return TryFindSingleOwnedParent(childOwnership, childValueId, out parentValueId, out parentOwnership);
            var parents = new List<(string id, NeoValueOwnership ownership)>();
            CollectOwnedParents(childOwnership, childValueId, parents);
            parentOwnership = childOwnership;
            parentValueId = null;
            if (parents.Count == 0)
                return false;
            (parentValueId, parentOwnership) = parents[0];
            foreach (var parent in parents)
                if (IsPlacedValue(parent.ownership, parent.id))
                {
                    (parentValueId, parentOwnership) = parent;
                    break;
                }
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
            if (!sharedValueIds.Contains(id))
            {
                if (!TryFindSingleOwnedParent(ownership, id, out string? parentId, out NeoValueOwnership parentOwnership))
                    return !executionRootIds.Contains(id);
                return IsPlacedValue(parentOwnership, parentId, seen);
            }
            var parents = new List<(string id, NeoValueOwnership ownership)>();
            CollectOwnedParents(ownership, id, parents);
            if (parents.Count == 0)
                return !executionRootIds.Contains(id);
            foreach (var parent in parents)
                if (IsPlacedValue(parent.ownership, parent.id, seen))
                    return true;
            return false;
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
        private void ShareValue(string valueId) => sharedValueIds.Add(valueId);

        internal bool IsSharedValue(string valueId) => sharedValueIds.Count != 0 && sharedValueIds.Contains(valueId);

        /// <summary>
        /// Storing an unplaced graph makes each of its slots an owner, so
        /// every aggregate it reaches needs exactly one: its slot here. A
        /// value two of its slots share, or one a stored slot also holds,
        /// refuses.
        /// </summary>
        private void AssertPlaceableGraph(NeoWritePlan plan, NeoValueOwnership ownership, string rootId)
        {
            // Only sharing gives a row a second owner.
            if (sharedValueIds.Count == 0)
                return;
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
                    if (sharedValueIds.Contains(child.valueId))
                    {
                        parents.Clear();
                        CollectOwnedParents(ownership, child.valueId, parents);
                        foreach (var owner in parents)
                            if (owner.id != parentId && IsPlacedValue(owner.ownership, owner.id))
                                throw AlreadyOwned(child.valueId, owner.id);
                    }
                    pending.Push((child.valueId, child.member));
                }
            }
        }

        // A row that holds other rows is shared by reference; a scalar row is a value.
        private static bool IsSharedAggregate(MemberValue row) =>
            row is ObjectMemberValue { value: not null, valueType: null } or ArrayMemberValue { value: not null };

        private static System.InvalidOperationException AlreadyOwned(string valueId, string parentId) =>
            new($"Class value '{valueId}' is already owned by parent value '{parentId}' and cannot be assigned to another parent. Use .Clone() to create an independent Class value before assigning it.");

        /// <summary>
        /// The rows of a graph about to be removed that another owner still
        /// holds, with what they hold. Removal skips them.
        /// </summary>
        private HashSet<string>? SharedRowsKept(NeoValueOwnership ownership, ICollection<string> removals)
        {
            if (sharedValueIds.Count == 0)
                return null;
            HashSet<string>? removing = null;
            HashSet<string>? kept = null;
            var parents = new List<(string id, NeoValueOwnership ownership)>();
            foreach (string id in removals)
            {
                if (!sharedValueIds.Contains(id))
                    continue;
                removing ??= removals as HashSet<string> ?? new HashSet<string>(removals, System.StringComparer.Ordinal);
                parents.Clear();
                CollectOwnedParents(ownership, id, parents);
                foreach (var parent in parents)
                    if (!removing.Contains(parent.id))
                    {
                        CollectOwnedGraph(ownership, id, kept ??= new HashSet<string>(System.StringComparer.Ordinal));
                        break;
                    }
            }
            return kept;
        }

        /// <summary>The rows <paramref name="rootId"/>'s graph owns in its own store, and the root.</summary>
        private void CollectOwnedGraph(NeoValueOwnership ownership, string rootId, HashSet<string> into)
        {
            var pending = new Stack<(string id, Member? member)>();
            pending.Push((rootId, TryInferMemberForValueId(rootId, out Member? rootMember) ? rootMember : null));
            while (pending.Count != 0)
            {
                var (id, member) = pending.Pop();
                if (!into.Add(id) || !TryGetValue(ownership, id, out MemberValue? row))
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
            foreach (string id in sharedValueIds)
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
