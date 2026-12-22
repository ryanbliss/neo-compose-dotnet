// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        /// <summary>
        /// Moves whenever a node's writable, user or virtual rows change or a
        /// node is dropped. With it and <see cref="ValuePartitionEpoch"/>
        /// unchanged, every node reads the rows it read before.
        /// </summary>
        internal long NodeRevision
        {
            get; private set;
        }

        /// <summary>
        /// Whether a committed read records and commits nothing: no overlay,
        /// held script batch, set removal scope or read capture is active.
        /// Such a read can repeat an earlier one's answer while
        /// <see cref="NodeRevision"/> stays.
        /// </summary>
        internal bool ReadsUnobserved =>
            getterReadCapture == null && readScopes == 0
            // Removed rows can wait for a lifecycle callback for the entire
            // transaction. Only a callback reading that history sees an overlay.
            && (departedReads == DepartedReads.None || departedNodes.Count == 0);

        // ReadsWithoutCapture lets a caller still using ReadValue skip capture work.
        // Cached rows also require CanReuseRow. Placement shortcuts require
        // CanReadPrivatePlacement, since links depend on other rows. Local
        // slots only need HoldsScriptAliases when they can change owners.
        internal bool ReadsWithoutCapture =>
            getterReadCapture == null && readScopes == (scriptWriteBatch == null ? 0 : 1)
            && (departedReads == DepartedReads.None || departedNodes.Count == 0);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool CanReuseRow(NeoValueNode? node) =>
            node is { live: true } && getterReadCapture == null && !RequiresObservation(node.id, node)
            && (departedReads == DepartedReads.None || departedNodes.Count == 0);

        // Only scopes that affect value resolution. Getter dependencies are
        // recorded by tracked reads and NoteRowRead even when this is zero.
        // Code that skips both must use CanReuseRow or ReadsWithoutCapture.
        private int readScopes;

        private void SetReadScope<T>(ref T? field, T? next) where T : class
        {
            if (field == null && next != null)
                readScopes++;
            else if (field != null && next == null)
                readScopes--;
            field = next;
        }

        /// <summary>The node for <paramref name="id"/>, or null when no store holds it.</summary>
        internal NeoValueNode? ValueNode(string id)
        {
            rowIndex.TryGetValue(id, out var slot);
            if (slot.node is { } node)
                return departedReads == DepartedReads.Prefer && !node.live ? ReadDepartedNode(id) : node;
            return departedNodes.Count == 0 ? CreateValueNode(id, slot) : DepartedValueNode(id, slot);
        }

        // Match CommittedRow: only the requested store or an asset can shadow
        // this virtual row. A first write also needs exclusive ownership.
        private MemberValue? SparseDefault(NeoValueOwnership owner, string id, in RowSlot slot) =>
            slot.node == null && slot.row != null && slot.owner == owner
            && owner is NeoValueOwnership.Save or NeoValueOwnership.Session
            && !GetWritableStore(owner).values.ContainsKey(id) && !data.values.ContainsKey(id) ? slot.row : null;

        private MemberValue? PrivateDefault(NeoValueOwnership owner, string id, in RowSlot slot) =>
            SparseDefault(owner, id, slot) is { } row
            && !(owner == NeoValueOwnership.Save ? sessionData : saveData).values.ContainsKey(id)
            && !userSource.userData.values.ContainsKey(id) && !authoredOwnership.ContainsKey(id) ? row : null;

        internal MemberValue? ReadPrivateDefault(NeoValueOwnership owner, string id) =>
            ReadsWithoutCapture && scriptWriteBatch?.Touches(id) != true && rowIndex.TryGetValue(id, out var slot)
                ? PrivateDefault(owner, id, slot) : null;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal MemberValue? ReadScriptRow(NeoValueOwnership owner, string id, ref NeoValueNode? node)
        {
            return node != null || !ReadsWithoutCapture
                ? ReadValue(owner, id, ref node)
                : ReadUnboundScriptRow(owner, id, ref node);
        }

        private MemberValue? ReadUnboundScriptRow(NeoValueOwnership owner, string id, ref NeoValueNode? node)
        {
            if (scriptWriteBatch?.Touches(id) == true)
                return PendingLeaf(id, owner) ?? ReadValue(owner, id, ref node);
            rowIndex.TryGetValue(id, out var slot);
            if (SparseDefault(owner, id, slot) is { } row)
                return row;
            node = slot.node ?? CreateValueNode(id, slot);
            return CommittedRow(owner, id, node);
        }

        private NeoValueNode? CreateValueNode(string id, RowSlot slot)
        {
            // Removed and unwritten ids are read often; a miss makes no node.
            sessionData.values.TryGetValue(id, out MemberValue? session);
            saveData.values.TryGetValue(id, out MemberValue? save);
            userSource.userData.values.TryGetValue(id, out MemberValue? user);
            TryGetVirtualRow(id, in slot, out var virtualRow, out var virtualOwnership);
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
            scriptWriteBatch?.BindNode(node);
            slot.node = node;
            rowIndex[id] = slot;
            return node;
        }

        private bool HasReplayCollision(string id)
        {
            // A collision probe has no consumer for a value node. Test the
            // stores directly, including rows hidden or added by this replay.
            if (departedReads == DepartedReads.None)
                return sessionData.values.ContainsKey(id) || saveData.values.ContainsKey(id)
                    || userSource.userData.values.ContainsKey(id) || data.values.ContainsKey(id)
                    || TryResolveVirtualValue(id, out _);
            NeoValueNode? node = ValueNode(id);
            return node?.session is not null || node?.save is not null || node?.user is not null
                || node?.Asset(data) is not null || CommittedVirtualRow(id, node) is not null;
        }

        internal bool HoldsRow(string id) =>
            sessionData.values.ContainsKey(id)
            || saveData.values.ContainsKey(id)
            || userSource.userData.values.ContainsKey(id)
            || TryGetVirtualRow(id, out _, out _)
            || data.values.ContainsKey(id);

        /// <summary>The node for <paramref name="id"/> if one was already made.</summary>
        internal NeoValueNode? ExistingValueNode(string id) =>
            rowIndex.TryGetValue(id, out var slot) ? slot.node : null;

        /// <summary>Re-reads a node's rows after a store changed <paramref name="id"/>.</summary>
        private void SyncValueNode(string id)
        {
            NodeRevision++;
            if (ExistingValueNode(id) is { } node && !FillValueNode(node))
                DropValueNode(node);
        }

        /// <summary>
        /// Clears a node's Session row after the Session store removed
        /// <paramref name="id"/>. Only that store's slot changed, so the
        /// node's other slots still hold and need no second lookup.
        /// </summary>
        private void SyncRemovedSessionValueNode(string id)
        {
            NodeRevision++;
            if (ExistingValueNode(id) is not { } node)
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
        private void SyncStoredValueNode(NeoValueOwnership ownership, MemberValue value, NeoValueNode? node, bool fromSession = false)
        {
            NodeRevision++;
            if (node is null && (node = ExistingValueNode(value.id)) == null)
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
                    if (fromSession)
                    {
                        node.session = null;
                        node.retainedRoot = null;
                    }
                    break;
                default:
                    node.user = value;
                    break;
            }
        }

        /// <summary>The row a node holds for a writable store, or null for Asset.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static MemberValue? StoredRow(NeoValueNode? node, NeoValueOwnership ownership) => ownership switch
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
            rowIndex.TryGetValue(id, out var slot);
            return TryGetVirtualRow(id, in slot, out row, out ownership);
        }

        private bool TryGetVirtualRow(string id, in RowSlot slot, out MemberValue? row, out NeoValueOwnership ownership)
        {
            if (slot.row != null)
            {
                row = slot.row;
                ownership = slot.owner;
                return true;
            }
            if (!ReferenceEquals(userSource, this) && userSource.VirtualRow(id, out row))
            {
                ownership = NeoValueOwnership.User;
                return true;
            }
            ownership = default;
            row = null;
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

        // Replay changes only the virtual layer. The other slots are maintained
        // by store writes, even while an expansion is being replaced.
        private void SyncVirtualValueNode(string id, MemberValue? row, NeoValueOwnership ownership)
        {
            SyncVirtualValueNode(ExistingValueNode(id), row, ownership);
        }

        private void SyncVirtualValueNode(NeoValueNode? node, MemberValue? row, NeoValueOwnership ownership)
        {
            NodeRevision++;
            if (node == null)
                return;
            if (row is null && !ReferenceEquals(userSource, this) && userSource.VirtualRow(node.id, out row))
                ownership = NeoValueOwnership.User;
            node.virtualRow = row;
            node.virtualOwnership = row is null ? default : ownership;
            if (row is null && node.session is null && node.save is null && node.user is null && node.Asset(data) is null)
                DropValueNode(node);
        }

        private void ClearVirtualValueNodes()
        {
            NodeRevision++;
            List<NeoValueNode>? empty = null;
            var keep = new Dictionary<string, RowSlot>(System.StringComparer.Ordinal);
            foreach (var entry in rowIndex.Values)
            {
                if (entry.node is not { } node)
                    continue;
                keep[node.id] = new RowSlot { node = node };
                node.childrenStamp = 0;
                if (node.virtualRow is null)
                    continue;
                node.virtualRow = null;
                if (node.session is null && node.save is null && node.user is null && node.Asset(data) is null)
                    (empty ??= new List<NeoValueNode>()).Add(node);
            }
            rowIndex = keep;
            if (empty is not null)
                foreach (NeoValueNode node in empty)
                    DropValueNode(node);
        }

        internal void RegisterRetainedRootContract(string id, Member member, bool slotLetGo = true)
        {
            if (ValueNode(id) is { live: true, session: { IsRemoved: false } row } node)
                node.retainedRoot = new NeoValueNode.RetainedRootContract(member, SchemaResolution, row, ReadRow, slotLetGo);
        }

        /// <summary>
        /// Makes a collection a slot let go of an ordinary row once a slot
        /// takes it: its new slot types it. Returns whether it was one.
        /// </summary>
        internal bool ForgetRetainedRoot(NeoWritePlan plan, string id)
        {
            if (ExistingValueNode(id) is not { retainedRoot: { } contract } node)
                return false;
            void Forget()
            {
                if (ReferenceEquals(node.retainedRoot, contract))
                    node.retainedRoot = null;
            }
            // A held write can type the row by its new slot before it commits.
            if (plan.HeldBy is { } batch)
            {
                Forget();
                batch.OnRollback(() => node.retainedRoot = contract);
            }
            else
                plan.AfterCommit(Forget);
            return true;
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
        /// Whether a slot in <paramref name="target"/> takes the row of a
        /// collection another slot let go of. The probe only reads.
        /// </summary>
        internal bool TakesRetainedRoot(NeoValueOwnership source, string id, NeoValueOwnership target)
        {
            if (source != NeoValueOwnership.Session || ExistingValueNode(id)?.retainedRoot is not { slotLetGo: true }
                || (target != NeoValueOwnership.Session && target != PersistedOwnership))
                return false;
            commitsUnderScriptBatch++;
            try
            {
                return !TryFindOwnedParent(source, id, out _);
            }
            finally
            {
                commitsUnderScriptBatch--;
            }
        }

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
            // A release the script batch holds can hide the slots that share a row.
            if (sharedValueIds.TryGetValue(id, out SharedOwners? shared) && shared.member is { } held)
            {
                member = held;
                return true;
            }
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
            if (rowIndex.TryGetValue(node.id, out var slot))
            {
                slot.node = null;
                PutRowSlot(node.id, slot);
            }
            ReleaseValueNode(node);
        }

        private void ReleaseValueNode(NeoValueNode node)
        {
            NodeRevision++;
            node.live = false;
            node.retainedRoot = null;
            if (node.unwrapMemo != null)
                NeoScript.NSGetterEvaluator.UnwrapMemo.Release(node);
        }
    }
}
