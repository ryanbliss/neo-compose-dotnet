// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // Data hooks run on the live graph before a plan publishes. Renderer
        // callbacks and partition teardown can still arrive after removal.

        internal enum DepartedReads
        {
            // Outside lifecycle hooks: departed rows are invisible.
            None,
            // A removed id reads its departed rows; a replacement wins.
            Fallback,
            // A departure hook whose receiver left: departed rows win.
            Prefer,
        }

        // The store layer a mutation replaces.
        private enum RowLayer
        {
            Session,
            Save,
            User,
            Virtual,
            Asset,
        }

        // Most departures have at most one Session or Save row over a
        // virtual default. Keep those rows directly until a hook reads them.
        private readonly Dictionary<string, (NeoValueNode? node, MemberValue? stored, RowLayer layer,
            MemberValue? virtualRow, NeoValueOwnership virtualOwnership)>
            departedNodes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, string>> departedClassChildren = new(StringComparer.Ordinal);
        // Nodes made for a departed id's replacement. They stay out of
        // live so every holder resolves through ValueNode until the drain ends.
        private readonly List<NeoValueNode> heldReplacements = new();
        private DepartedReads departedReads;

        private bool NeedsRendererRows => scriptRuntimeStarted && (pendingUnityEvents.Count != 0
            || (schemaHooks & (NeoLifecycleHooks.OnDisable | NeoLifecycleHooks.OnDestroy)) != 0);

        private bool KeepsDepartedRows => NeedsRendererRows || scriptRuntimeStarted && (schemaHooks & NeoLifecycleHooks.OnUnload) != 0;

        /// <summary>
        /// Keeps the rows at <paramref name="id"/> before a mutation sets
        /// <paramref name="layer"/> to <paramref name="next"/>, null for a
        /// removal, when the id stops resolving or changes class.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void NoteDeparture(string id, RowLayer layer, MemberValue? next)
        {
            // A leaf overwrite never departs: a row's kind is its member's.
            if (KeepsDepartedRows && next is null or { IsRemoved: true } or ObjectMemberValue)
                CaptureDeparture(id, layer, next);
        }

        /// <summary>
        /// Notes every departure a plan makes, judged by the rows the whole
        /// plan leaves, so a row it moves between the Session and Save stores stays.
        /// </summary>
        private void NoteDepartures(NeoWritePlan plan)
        {
            if (!NeedsRendererRows)
                return;
            foreach (var pair in plan.Rows)
            {
                if (pair.Value is null or { IsRemoved: true } or ObjectMemberValue)
                {
                    CaptureDeparture(pair.Key.id, Layer(pair.Key.ownership), pair.Value, plan.Rows);
                }
            }
        }

        // The virtual default has already left the index. Any remaining
        // overlay or authored value continues to answer reads of this id.
        private bool RetireVirtualNode(string id, in RowSlot removed, bool retain)
        {
            if (removed.node is { } node)
            {
                if (node.session != null || node.save != null || node.user != null || node.Asset(data) != null)
                {
                    return false;
                }
                ReleaseValueNode(node);
            }
            if (!retain || removed.node == null && (saveData.values.ContainsKey(id) || sessionData.values.ContainsKey(id)
                || data.values.ContainsKey(id) || userSource.userData.values.ContainsKey(id)))
                return true;
            if (removed.row is { IsRemoved: false } row && departedNodes.TryAdd(id, (null, null, default, row, removed.owner)))
                CaptureDepartedClass(id, row);
            return true;
        }

        /// <param name="planRows">The rows a plan writes, which decide its writable layers.</param>
        private void CaptureDeparture(
            string id,
            RowLayer layer,
            MemberValue? next,
            Dictionary<(NeoValueOwnership ownership, string id), MemberValue?>? planRows = null, bool detached = false)
        {
            if (departedNodes.ContainsKey(id))
                return;
            MemberValue? session, save, user, asset, virtualRow;
            NeoValueOwnership virtualOwnership = default;
            rowIndex.TryGetValue(id, out var slot);
            var node = slot.node;
            if (node != null)
            {
                session = node.session;
                save = node.save;
                user = node.user;
                asset = node.Asset(data);
                virtualRow = node.virtualRow;
                virtualOwnership = node.virtualOwnership;
            }
            else
            {
                sessionData.values.TryGetValue(id, out session);
                saveData.values.TryGetValue(id, out save);
                userSource.userData.values.TryGetValue(id, out user);
                data.values.TryGetValue(id, out asset);
                TryGetVirtualRow(id, in slot, out virtualRow, out virtualOwnership);
            }
            MemberValue? previous = session ?? save ?? user ?? asset ?? virtualRow;
            if (previous is null or { IsRemoved: true })
                return;
            MemberValue? afterSession = layer == RowLayer.Session ? next : session;
            MemberValue? afterSave = layer == RowLayer.Save ? next : save;
            MemberValue? afterUser = layer == RowLayer.User ? next : user;
            if (planRows is not null)
            {
                if (planRows.TryGetValue((NeoValueOwnership.Session, id), out MemberValue? planned))
                    afterSession = planned;
                if (planRows.TryGetValue((NeoValueOwnership.Save, id), out planned))
                    afterSave = planned;
                if (planRows.TryGetValue((NeoValueOwnership.User, id), out planned))
                    afterUser = planned;
            }
            // If the same plan retires the sparse root and its pin, its
            // default leaves too. Departure hooks must see the pin.
            bool retiresDefault = virtualRow != null && planRows != null && slot.root is string rootId
                && planRows.TryGetValue((virtualOwnership, rootId), out var root) && root == null;
            MemberValue? after = afterSession
                ?? afterSave
                ?? afterUser
                ?? (layer == RowLayer.Asset ? next : asset)
                ?? (layer == RowLayer.Virtual ? next : retiresDefault ? null : virtualRow);
            if (after is { IsRemoved: false }
                && (previous is not ObjectMemberValue old
                    || after is ObjectMemberValue { classId: var classId } && classId == old.classId))
                return;
            CaptureDepartedClass(id, previous, detached);
            if (user is null && asset is null && (session is null || save is null))
                departedNodes.Add(id, (null, session ?? save, session is null ? RowLayer.Save : RowLayer.Session, virtualRow, virtualOwnership));
            else
                departedNodes.Add(id, (NeoValueNode.Departed(id, session, save, user, asset, virtualRow, virtualOwnership), null, default, null, default));
            // Holders resolve the id again, and meet the departed rows or the
            // replacement.
            if (node is not null)
                DropValueNode(node);
        }

        private void CaptureDepartedClass(string id, MemberValue previous, bool detached = false)
        {
            if (previous is not ObjectMemberValue)
                return;
            if (!detached && HasWorldKind(previous.classId, "object"))
                scriptGridQueries?.CaptureDeparture(id);
            // Sparse fields live in the replay's child map, not the stored
            // object row. Published maps are replaced, never mutated, so retain
            // this map with the rows until departure hooks finish.
            if (virtualClassChildren.TryGetValue(id, out var children)
                    || AttachedUserClient?.virtualClassChildren.TryGetValue(id, out children) == true)
                departedClassChildren[id] = children;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void NoteDeparture(NeoValueOwnership ownership, string id, MemberValue? next) =>
            NoteDeparture(id, Layer(ownership), next);

        private static RowLayer Layer(NeoValueOwnership ownership) => ownership switch
        {
            NeoValueOwnership.Session => RowLayer.Session,
            NeoValueOwnership.User => RowLayer.User,
            _ => RowLayer.Save,
        };

        private NeoValueNode ReadDepartedNode(string id)
        {
            var entry = departedNodes[id];
            if (entry.node is not null)
                return entry.node;
            var node = NeoValueNode.Departed(id,
                entry.layer == RowLayer.Session ? entry.stored : null,
                entry.layer == RowLayer.Save ? entry.stored : null,
                null, null, entry.virtualRow, entry.virtualOwnership);
            departedNodes[id] = (node, null, default, null, default);
            return node;
        }

        /// <summary>ValueNode's miss path while departed rows are kept.</summary>
        private NeoValueNode? DepartedValueNode(string id, RowSlot slot)
        {
            NeoValueNode? node = CreateValueNode(id, slot);
            if (node is null)
                return departedReads != DepartedReads.None && departedNodes.ContainsKey(id) ? ReadDepartedNode(id) : null;
            if (!departedNodes.ContainsKey(id))
                return node;
            node.live = false;
            heldReplacements.Add(node);
            return departedReads == DepartedReads.Prefer ? ReadDepartedNode(id) : node;
        }

        internal bool ReadsDepartedRows(string id) => departedReads != DepartedReads.None
            && IsDeparted(id) && (departedReads == DepartedReads.Prefer || !HoldsRow(id));

        internal LiveRowsScope ReadLiveRows() => new(this);

        internal readonly struct LiveRowsScope : IDisposable
        {
            private readonly NeoClient client;
            private readonly DepartedReads previous;

            internal LiveRowsScope(NeoClient client)
            {
                this.client = client;
                previous = client.departedReads;
                client.departedReads = DepartedReads.None;
            }

            public void Dispose() => client.departedReads = previous;
        }

        internal bool HasDepartedRows => departedNodes.Count != 0;

        internal bool IsDeparted(string id) => HasDepartedRows && departedNodes.ContainsKey(id);

        /// <summary>A lifecycle hook may not write a row that left the data (P98 §2.4).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ThrowIfDepartedWrite(string id)
        {
            if (departedReads != DepartedReads.None && departedNodes.Count != 0)
                CheckDepartedWrite(id);
        }

        private void CheckDepartedWrite(string id)
        {
            if (!departedNodes.ContainsKey(id))
                return;
            if (departedReads == DepartedReads.Fallback && HoldsRow(id))
                return;
            throw ScriptOperationFailure(
                $"Value '{id}' left the data in this boundary, so a lifecycle hook cannot write it.");
        }

        private void ReleaseDepartedRows()
        {
            scriptGridQueries?.ReleaseDepartures();
            departedNodes.Clear();
            departedClassChildren.Clear();
            if (departingPlacements is { Count: > 0 })
            {
                foreach (var row in departingPlacements)
                    ReleasePlacement(row);
                departingPlacements.Clear();
            }
            foreach (NeoValueNode node in heldReplacements)
                if (ReferenceEquals(ExistingValueNode(node.id), node))
                    node.live = true;
            heldReplacements.Clear();
        }
    }
}
