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
        // A runtime leaf write replaces one scalar row at its stable id. The
        // row keeps its type, class, container, map key and source, so
        // nothing structural can change. Such a write skips the write plan,
        // candidate replay and validation walk: it stores the row, bumps the
        // revision, forgets the getters that read it and fans out the
        // notifications a committed plan would. Every other write still goes
        // through CommitWritePlan.
        //
        // The grid indexes read two scalar members: an object's Position and
        // a tile's Cell. Writers of those members call the placement API in
        // NeoClient.Placement.cs instead. The only other leaves the grid reads
        // are the Enabled and nested Position rows its carried tile links
        // flatten through, which InvalidateGridLeaf re-flattens.
#if NEO_COMPOSE_PROFILING
        private static readonly Unity.Profiling.ProfilerMarker LeafWriteMarker = new("NeoCompose.Write.Leaf");
#endif

        internal bool TracksLeafWrites => hasListenerSources || scriptWriteDepth != 0;

        /// <summary>
        /// Stores <paramref name="next"/> in place of the committed row at the
        /// same id when the write is a plain leaf replacement. Returns false,
        /// having changed nothing, when the write needs a full plan.
        /// </summary>
        /// <param name="node">The caller's node for <paramref name="next"/>'s id, if it holds one.</param>
        internal bool TryWriteLeaf(
            NeoValueOwnership ownership, MemberValue next, Member member, string? changedField, NeoValueNode? node = null)
        {
            if (TracksLeafWrites)
                return TryWriteLeafTracked(ownership, next, member, changedField, out _, node);
            if (scriptWriteBatch?.Touches(next.id) == true)
                ObserveScriptWrites(next.id);
            if (!CanWriteLeaf(ownership, next, member, ref node))
                return false;
#if NEO_COMPOSE_PROFILING
            using var marker = LeafWriteMarker.Auto();
#endif
            // Getter watchers hear the write once the grid it re-flattens is
            // current.
            HoldGetterChanges();
            bool gridLeaf = false;
            try
            {
                StoreLeaf(ownership, next, node!);
                gridLeaf = InvalidateGridLeaf(next.id);
                NotifyWritableValueChanged(ownership, next.id, changedField, membershipChanged: false, node: node);
                if (gridLeaf)
                    PublishGridLeaf(ownership, next.id);
            }
            finally
            {
                if (gridLeaf)
                    EndGridChange();
                ReleaseGetterChanges();
            }
            return true;
        }

        internal bool TryWriteLeafTracked(
            NeoValueOwnership ownership, MemberValue next, Member member, string? changedField,
            out NeoWritePlan? pendingPlan, NeoValueNode? node = null)
        {
            pendingPlan = null;
            // A held execution must prepare its leaf and wiring writes together.
            // Keep the direct leaf fast path for writes outside that batch.
            if (scriptWriteDepth != 0 && CanWriteLeaf(ownership, next, member, ref node)
                && ScriptWriteBatch(next.id) is { } pending)
            {
                pending.Plan.Set(ownership, next, changedField);
                pendingPlan = pending.Plan;
                return true;
            }
            if (scriptWriteBatch?.Touches(next.id) == true)
                ObserveScriptWrites(next.id);
            if (!CanWriteLeaf(ownership, next, member, ref node))
                return false;
            WriteLeafNow(ownership, next, changedField, node!);
            return true;
        }

        /// <summary>
        /// Whether a structured leaf's field write (<c>Progress.x = 1</c>)
        /// can replace its committed row the way a scalar assignment's leaf
        /// write does, through <see cref="WriteStructuredLeaf"/>. The caller
        /// asks with the cloned row before applying the field, so a refused
        /// write reports the errors the plan reports, in the plan's order.
        /// False, having changed nothing, when the write needs that plan: see
        /// <see cref="PlacementMayReadLeaf"/>.
        /// </summary>
        /// <param name="node">The caller's node for <paramref name="next"/>'s id, if it holds one; on success, its live node.</param>
        internal bool CanWriteStructuredLeaf(NeoValueOwnership ownership, MemberValue next, ref NeoValueNode? node)
        {
            if (scriptWriteBatch?.Touches(next.id) == true)
                ObserveScriptWrites(next.id);
            return CanWriteLeaf(ownership, next, null, ref node) && !PlacementMayReadLeaf(next);
        }

        /// <summary>
        /// Stores a field write <see cref="CanWriteStructuredLeaf"/> admitted.
        /// It commits now even while a script batch is held, as the plan it
        /// replaces did, and names no changed field, as that plan did not.
        /// </summary>
        internal void WriteStructuredLeaf(NeoValueOwnership ownership, MemberValue next, NeoValueNode node) =>
            WriteLeafNow(ownership, next, null, node);

        /// <summary>
        /// Whether the plan's validation walk would validate a placement
        /// above <paramref name="leaf"/>, or a built grid index read it. A
        /// scalar assignment knows its member and asks
        /// <see cref="IsPlacementMember"/>; a field write knows only the row,
        /// so this climbs the edges <see cref="ValidateWritePlan"/> climbs.
        /// Reaching an object, a tile or a grid keeps the plan: an object is
        /// reached only through its Position, PlacementTiles or Children, and
        /// a tile's rows other than Cell are rejected there. Rows are read
        /// without noting the read, as the plan reads them inside its commit.
        /// </summary>
        private bool PlacementMayReadLeaf(MemberValue leaf)
        {
            if (GridDependsOn(leaf.id))
                return true;
            List<string> pending = RentIdList();
            List<string> parents = RentIdList();
            try
            {
                pending.Add(leaf.id);
                for (int index = 0; index < pending.Count; index++)
                {
                    string id = pending[index];
                    MemberValue? row = index == 0 ? leaf : PeekValueRow(id);
                    // The plan infers a classless row's grid class.
                    if (row is ObjectMemberValue && string.IsNullOrEmpty(row.classId))
                        return true;
                    string[] kinds = WorldKinds(row?.classId);
                    if (HasWorldKind(kinds, "object") || HasWorldKind(kinds, "tile") || HasWorldKind(kinds, "tileGrid"))
                        return true;
                    if (!string.IsNullOrEmpty(row?.containerId) && !pending.Contains(row!.containerId!))
                        pending.Add(row.containerId!);
                    parents.Clear();
                    CollectPlacementParents(id, parents);
                    foreach (string parentId in parents)
                    {
                        if (!pending.Contains(parentId) && IsCommittedPlacementEdge(parentId, id))
                            pending.Add(parentId);
                    }
                }
            }
            finally
            {
                ReturnIdList(parents);
                ReturnIdList(pending);
            }
            return false;
        }

        /// <summary>
        /// <see cref="IsPlacementEdge"/> over committed rows, for a write
        /// with no plan. An array the placement index names counts as
        /// holding the child, whatever its member: a stale name only keeps
        /// the plan, and trusting it skips both the scan and the member
        /// inference, which would note a read.
        /// </summary>
        private bool IsCommittedPlacementEdge(string parentId, string childId)
        {
            MemberValue? parent = PeekValueRow(parentId);
            if (HasWorldKind(parent?.classId, "object"))
                return parent is ObjectMemberValue owner
                    && (ClassChildValueId(owner, PositionKey) == childId
                    || ClassChildValueId(owner, "PlacementTiles") == childId
                    || ClassChildValueId(owner, "Children") == childId);
            if (TryResolveVirtualPlacement(childId, out var placement)
                && placement.parentValueId == parentId)
                return true;
            if (parent is ObjectMemberValue { value: { } fields })
                return fields.ContainsValue(childId) || parent.classId is null && fields.ContainsKey(childId);
            return parent is ArrayMemberValue;
        }

        /// <summary>
        /// <see cref="ResolveValueRow(string)"/> outside a candidate overlay,
        /// without noting the read.
        /// </summary>
        private MemberValue? PeekValueRow(string valueId)
        {
            if (TryGetReplayDefaultRow(valueId, out MemberValue? staged))
                return staged;
            NeoValueNode? node = ValueNode(valueId);
            return node?.session ?? node?.save ?? node?.user ?? node?.Asset(data) ?? CommittedVirtualRow(valueId, node);
        }

        /// <summary>The store and notifications of a leaf write <see cref="CanWriteLeaf"/> admitted.</summary>
        private void WriteLeafNow(NeoValueOwnership ownership, MemberValue next, string? changedField, NeoValueNode node)
        {
#if NEO_COMPOSE_PROFILING
            using var marker = LeafWriteMarker.Auto();
#endif
            // Getter watchers hear the write once the grid it re-flattens is
            // current.
            bool recordListeners = hasListenerSources;
            HoldGetterChanges();
            if (recordListeners)
                BeginChangeBatch();
            bool gridLeaf = false;
            try
            {
                MemberValue? previous = null;
                if (recordListeners)
                    TryGetValue(ownership, next.id, out previous);
                StoreLeaf(ownership, next, node);
                if (recordListeners)
                    RecordListenerRow(ownership, previous, next);
                gridLeaf = InvalidateGridLeaf(next.id);
                NotifyWritableValueChanged(ownership, next.id, changedField, membershipChanged: false, node: node);
                if (gridLeaf)
                    PublishGridLeaf(ownership, next.id);
            }
            finally
            {
                if (gridLeaf)
                    EndGridChange();
                if (recordListeners)
                {
                    try
                    {
                        ReleaseGetterChanges();
                    }
                    finally
                    {
                        EndChangeBatch();
                    }
                }
                else
                    ReleaseGetterChanges();
            }
        }

        /// <summary>
        /// Drops the carried tiles that read the written row, before value
        /// notifications run, so nothing reads the grid stale. When it drops
        /// any, a grid change is pending until <see cref="PublishGridLeaf"/>.
        /// </summary>
        private bool InvalidateGridLeaf(string valueId)
        {
            bool invalidated = false;
            foreach (NeoTileGridLookupCache cache in gridLookupCacheList)
                invalidated |= cache.InvalidateLeaf(valueId);
            if (invalidated)
                BeginGridChange();
            return invalidated;
        }

        /// <summary>Reports the cells the re-flattened carried tiles changed.</summary>
        private void PublishGridLeaf(NeoValueOwnership ownership, string valueId)
        {
            foreach (NeoTileGridLookupCache cache in gridLookupCacheList)
                cache.PublishLeaf(ownership, valueId);
        }

        /// <summary>
        /// Whether <paramref name="next"/> replaces a committed leaf row of
        /// the same shape at the same id. Stamps the row's map key on the way.
        /// </summary>
        /// <param name="node">A node the caller holds, if any; on success, the live node of <paramref name="next"/>'s id.</param>
        private bool CanWriteLeaf(NeoValueOwnership ownership, MemberValue next, Member? member, ref NeoValueNode? node)
        {
            if (ownership == NeoValueOwnership.Asset || !IsLeafRow(next, member))
                return false;
            ThrowIfUserWrite(ownership);
            CheckDelegateRow(ownership, next);
            ThrowIfDepartedWrite(next.id);
            ThrowIfConstantWrite(next.id);
            if (candidateReplay is not null || candidateReadPlan is not null
                || nestedConstructorCapture is not null || replayAllocationScope is not null
                || isReplayingVirtualInstance)
                return false;
            if (next.IsRemoved || next.hasInstanceConstructorId || next.constructorArgs is not null
                || next.instanceVariantId is not null || next.instanceVariantRowValueId is not null
                || next.hasInstanceAppliedVariant)
                return false;
            // The first write over a virtual (sparse) child materializes it
            // through the plan; from then on the store holds the row. The
            // row's node answers every lookup below.
            if (node is not { live: true } || node.id != next.id)
                node = ValueNode(next.id);
            if (node is null)
                return false;
            MemberValue? authored = node.Asset(data);
            MemberValue? previous = StoredRow(node, ownership)
                ?? (ownership == NeoValueOwnership.Session ? node.save : null)
                ?? authored;
            if (previous is null)
                return false;
            if (string.IsNullOrEmpty(next.mapKey))
                next.mapKey = previous.mapKey;
            return !previous.IsRemoved && previous.GetType() == next.GetType()
                && previous.classId == next.classId && previous.containerId == next.containerId
                && previous.mapKey == next.mapKey && previous.sourceValueId == next.sourceValueId;
        }

        /// <summary>The store half of a leaf write: the row, the revision and the getter memo.</summary>
        private void StoreLeaf(NeoValueOwnership ownership, MemberValue next, NeoValueNode node)
        {
            // Same bookkeeping as a committed plan: a row a nested constructor
            // produced can no longer be replayed from its arguments.
            if (nestedConstructedRows is not null
                && nestedConstructedRows.TryGetValue(next.id, out var producer)
                && !ReferenceEquals(producer, nestedConstructorCapture))
                producer.HasExternalWrites = true;
            // A row replacing its own store's row keeps that row's container,
            // so the store's indexes already hold it. A first write over an
            // authored row joins them, and an enum or lookup array re-links
            // the rows it names.
            if (StoredRow(node, ownership) is null
                || next is ArrayMemberValue)
            {
                StoreWritableValue(ownership, next, node);
            }
            else
            {
                ThrowIfUserWrite(ownership);
                GetWritableStore(ownership).values[next.id] = next;
                SyncStoredValueNode(ownership, next, node);
                if (ownership == NeoValueOwnership.User)
                    NoteUserRowChanged(next.id, next);
            }
            // Every leaf writer stamps the row with the write's clock read,
            // so the save shares it rather than reading the clock again.
            if (ownership == PersistedOwnership)
                PersistedData.updatedAt = next.updatedAt;
            WriteRevision++;
            foreignWriteRevision = WriteRevision;
            InvalidateGetterMemoForRow(next.id);
            // The stable leaf changed; its containing row did not. Readers
            // capture the leaf itself, so siblings keep their memoized results.
        }

        private static bool IsLeafRow(MemberValue row, Member? member) => row switch
        {
            NumberMemberValue or StringMemberValue or BoolMemberValue
                or Vector2MemberValue or Vector3MemberValue or ColorMemberValue
                or FileMemberValue or SpriteMemberValue => true,
            ArrayMemberValue => member is EnumMember or LookupMember or DialogueLookupMember,
            _ => false,
        };

        /// <summary>
        /// Whether two leaf rows hold the same value, so a setter can skip
        /// rewriting an override the store already holds.
        /// </summary>
        internal static bool SameLeafValue(MemberValue before, MemberValue after) => (before, after) switch
        {
            (NumberMemberValue a, NumberMemberValue b) => a.value == b.value,
            (BoolMemberValue a, BoolMemberValue b) => a.value == b.value,
            (StringMemberValue a, StringMemberValue b) => a.value == b.value && a.neoLocalizationMode == b.neoLocalizationMode,
            (ArrayMemberValue a, ArrayMemberValue b) => a.value is null ? b.value is null
                : b.value is not null && System.Linq.Enumerable.SequenceEqual(a.value, b.value),
            (Vector3MemberValue a, Vector3MemberValue b) => a.value is null ? b.value is null
                : b.value is not null && a.value.x == b.value.x && a.value.y == b.value.y && a.value.z == b.value.z,
            (Vector2MemberValue a, Vector2MemberValue b) => a.value is null ? b.value is null
                : b.value is not null && a.value.x == b.value.x && a.value.y == b.value.y,
            (ColorMemberValue a, ColorMemberValue b) => a.value is null ? b.value is null
                : b.value is not null && a.value.r == b.value.r && a.value.g == b.value.g
                    && a.value.b == b.value.b && a.value.a == b.value.a,
            (SpriteMemberValue a, SpriteMemberValue b) => a.value is null ? b.value is null
                : b.value is not null && a.value.fileId == b.value.fileId && a.value.sliceIndex == b.value.sliceIndex,
            (FileMemberValue a, FileMemberValue b) => a.value is null ? b.value is null
                : b.value is not null && a.value.fileId == b.value.fileId,
            _ => false,
        };
    }
}
