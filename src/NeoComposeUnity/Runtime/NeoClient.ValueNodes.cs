// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // Nodes exist only for ids some store holds. Each store mutation
        // refreshes the node it touches, so a read costs one lookup.
        private readonly Dictionary<string, NeoValueNode> valueNodes = new(System.StringComparer.Ordinal);

        /// <summary>The node for <paramref name="id"/>, or null when no store holds it.</summary>
        internal NeoValueNode? ValueNode(string id)
        {
            if (valueNodes.TryGetValue(id, out NeoValueNode node))
                return departedReads == DepartedReads.Prefer && !node.live ? departedNodes[id] : node;
            return departedNodes.Count == 0 ? CreateValueNode(id) : DepartedValueNode(id);
        }

        private NeoValueNode? CreateValueNode(string id)
        {
            // Removed and unwritten ids are read often; a miss makes no node.
            sessionData.values.TryGetValue(id, out MemberValue? session);
            saveData.values.TryGetValue(id, out MemberValue? save);
            userSource.userData.values.TryGetValue(id, out MemberValue? user);
            TryGetVirtualRow(id, out MemberValue? virtualRow, out NeoValueOwnership virtualOwnership);
            MemberValue? asset = null;
            bool stored = session is not null || save is not null || user is not null || virtualRow is not null;
            if (!stored && (!data.values.TryGetValue(id, out asset) || asset is null))
                return null;
            var node = new NeoValueNode(id)
            {
                session = session,
                save = save,
                user = user,
                virtualRow = virtualRow,
                virtualOwnership = virtualOwnership,
            };
            if (!stored)
                node.SeedAsset(asset, data.valuesEpoch);
            writableValueSubscriptions.TryGetValue(id, out node.subscribers);
            valueNodes.Add(id, node);
            return node;
        }

        /// <summary>
        /// The node of a Session row published under a new id. No other
        /// store holds a new id, so the node needs none of the lookups
        /// <see cref="CreateValueNode"/> makes on the row's first read.
        /// </summary>
        private void SeedConstructedValueNode(MemberValue row)
        {
            if (VerifiesReplayShortcuts
                && (saveData.values.ContainsKey(row.id)
                    || userSource.userData.values.ContainsKey(row.id)
                    || TryGetVirtualRow(row.id, out _, out _)
                    || data.values.ContainsKey(row.id)))
            {
                throw new System.InvalidOperationException(
                    $"Constructed row '{row.id}' reuses an id another store holds.");
            }
            var node = new NeoValueNode(row.id)
            {
                session = row,
            };
            // A later authored row under this id moves the epoch, and the
            // node reads it then.
            node.SeedAsset(null, data.valuesEpoch);
            writableValueSubscriptions.TryGetValue(row.id, out node.subscribers);
            // A node already there means the id was not new: re-read it.
            if (!valueNodes.TryAdd(row.id, node))
                SyncValueNode(row.id);
        }

        private bool HoldsRow(string id) =>
            sessionData.values.ContainsKey(id)
            || saveData.values.ContainsKey(id)
            || userSource.userData.values.ContainsKey(id)
            || TryGetVirtualRow(id, out _, out _)
            || data.values.ContainsKey(id);

        /// <summary>The node for <paramref name="id"/> if one was already made.</summary>
        internal NeoValueNode? ExistingValueNode(string id) =>
            valueNodes.TryGetValue(id, out NeoValueNode node) ? node : null;

        /// <summary>Re-reads a node's rows after a store changed <paramref name="id"/>.</summary>
        private void SyncValueNode(string id)
        {
            if (valueNodes.TryGetValue(id, out NeoValueNode node) && !FillValueNode(node))
                DropValueNode(node);
        }

        /// <summary>
        /// Clears a node's Session row after the Session store removed
        /// <paramref name="id"/>. Only that store's slot changed, so the
        /// node's other slots still hold and need no second lookup.
        /// </summary>
        private void SyncRemovedSessionValueNode(string id)
        {
            if (!valueNodes.TryGetValue(id, out NeoValueNode node))
                return;
            node.session = null;
            node.retainedRoot = null;
            if (node.save is null && node.user is null && node.virtualRow is null && node.Asset(data) is null)
                DropValueNode(node);
        }

        /// <summary>
        /// Points a node at the row a store write just set. Only that
        /// store's slot changed, so the node's other slots still hold.
        /// </summary>
        /// <param name="node">The live node of <paramref name="value"/>'s id, when the caller holds it.</param>
        private void SyncStoredValueNode(NeoValueOwnership ownership, MemberValue value, NeoValueNode? node)
        {
            if (node is null && !valueNodes.TryGetValue(value.id, out node))
                return;
            switch (ownership)
            {
                case NeoValueOwnership.Session:
                    node.session = value;
                    if (value.IsRemoved)
                        node.retainedRoot = null;
                    break;
                case NeoValueOwnership.Save:
                    node.save = value;
                    break;
                default:
                    node.user = value;
                    break;
            }
        }

        /// <summary>The row a node holds for a writable store, or null for Asset.</summary>
        private static MemberValue? StoredRow(NeoValueNode? node, NeoValueOwnership ownership) => ownership switch
        {
            NeoValueOwnership.Session => node?.session,
            NeoValueOwnership.Save => node?.save,
            NeoValueOwnership.User => node?.user,
            NeoValueOwnership.Asset => null,
            _ => throw new System.InvalidOperationException($"Unknown value ownership '{ownership}'."),
        };

        /// <summary>
        /// A virtual row and its ownership. A save client's User virtual rows
        /// live in its user client, which replays them (P104 §4.3).
        /// </summary>
        private bool TryGetVirtualRow(string id, out MemberValue? row, out NeoValueOwnership ownership)
        {
            if (virtualValues.TryGetValue(id, out row))
            {
                virtualValueOwnership.TryGetValue(id, out ownership);
                return true;
            }
            if (!ReferenceEquals(userSource, this) && userSource.virtualValues.TryGetValue(id, out row))
            {
                ownership = NeoValueOwnership.User;
                return true;
            }
            ownership = default;
            return false;
        }

        private bool FillValueNode(NeoValueNode node)
        {
            sessionData.values.TryGetValue(node.id, out node.session);
            if (node.session is null || node.session.IsRemoved)
                node.retainedRoot = null;
            saveData.values.TryGetValue(node.id, out node.save);
            userSource.userData.values.TryGetValue(node.id, out node.user);
            TryGetVirtualRow(node.id, out node.virtualRow, out node.virtualOwnership);
            return node.session is not null
                || node.save is not null
                || node.user is not null
                || node.virtualRow is not null
                || node.Asset(data) is not null;
        }

        private void ClearVirtualValueNodes()
        {
            List<NeoValueNode>? empty = null;
            foreach (NeoValueNode node in valueNodes.Values)
            {
                if (node.virtualRow is null)
                    continue;
                node.virtualRow = null;
                if (node.session is null && node.save is null && node.user is null && node.Asset(data) is null)
                    (empty ??= new List<NeoValueNode>()).Add(node);
            }
            if (empty is not null)
                foreach (NeoValueNode node in empty)
                    DropValueNode(node);
        }

        internal void RegisterRetainedRootContract(string id, Member member)
        {
            if (ValueNode(id) is { live: true, session: { IsRemoved: false } row } node)
                node.retainedRoot = new NeoValueNode.RetainedRootContract(member, SchemaResolution, row, ReadRow);
        }

        // Counts every root ever marked, so none marked skips the walk.
        private int releasedRootMarks;

        internal void MarkReleasedRoot(string id)
        {
            if (ValueNode(id) is { live: true, session: { IsRemoved: false }, releasedRoot: false } node)
            {
                node.releasedRoot = true;
                releasedRootMarks++;
            }
        }

        internal bool IsReleasedRoot(string id) => ExistingValueNode(id)?.releasedRoot == true;

        /// <summary>
        /// P127: true when the collections above <paramref name="parentValueId"/>
        /// end at a released root that was not placed again. A class row
        /// below the root still owns its own fields. The adoption refusal and
        /// every list or dictionary assignment read it.
        /// </summary>
        internal bool HeldByReleasedRoot(string parentValueId, NeoValueOwnership parentOwnership)
        {
            // Only a Session row can be a released root.
            if (parentOwnership != NeoValueOwnership.Session || releasedRootMarks == 0)
                return false;
            string? id = parentValueId;
            NeoValueOwnership ownership = parentOwnership;
            var seen = new HashSet<string>();
            while (id is not null && seen.Add(id))
            {
                if (ownership == NeoValueOwnership.Session && IsReleasedRoot(id))
                    return !TryFindOwnedParent(ownership, id, out _);
                if (IsClassRow(ownership, id) || !TryFindOwnedParent(ownership, id, out id, out ownership))
                    return false;
            }
            return false;
        }

        private bool IsClassRow(NeoValueOwnership ownership, string id) =>
            TryGetValue(ownership, id, out MemberValue? row)
            && row is ObjectMemberValue objectRow
            && (objectRow.classId is not null || (TryInferMemberForValueId(id, out Member? member) && member is ClassMember));

        private MemberValueBase? ReadRow(string id) => TryGetValue(id, out MemberValue? found) ? found : null;

        private bool TryRetainedRootMember(string id, NeoValueOwnership? ownership, out Member? member)
        {
            member = null;
            if (ownership is not null && ownership != NeoValueOwnership.Session)
                return false;
            if (ExistingValueNode(id) is not { live: true, session: { IsRemoved: false } row, retainedRoot: { } contract })
                return false;
            // Do not reinterpret an escaped root after its schema or binding
            // contract changed. Current typed placement was already tried.
            if (!ReferenceEquals(contract.schema, SchemaResolution)
                || !contract.MatchesType(row, ReadRow)
                || !(contract.member is ListMember && row is ArrayMemberValue
                    || contract.member is DictionaryMember && row is ObjectMemberValue { classId: null }))
                throw new System.InvalidOperationException($"Retained collection '{id}' no longer has its validated schema contract.");
            member = contract.member;
            return true;
        }

        private void DropValueNode(NeoValueNode node)
        {
            node.live = false;
            node.retainedRoot = null;
            valueNodes.Remove(node.id);
        }
    }
}
