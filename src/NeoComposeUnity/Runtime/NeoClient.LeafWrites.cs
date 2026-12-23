// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // A runtime leaf write replaces one scalar row at its stable id. The
        // row keeps its type, class, container and map key. With no change
        // to the graph, the write skips the write plan,
        // candidate replay and validation walk: it stores the row, bumps the
        // revision, forgets the getters that read it and fans out the
        // notifications a committed plan would. Every other write still goes
        // through CommitWritePlan.
        //
        // The grid indexes read two scalar members: an object's Position and
        // a tile's Cell. Writers of those members call the placement API in
        // NeoClient.Placement.cs instead. The only other leaves the grid reads
        // are the Enabled flags its carried tile links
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
            {
                if (HeldLeafBatch(ownership, next, member, ref node) is { } pending)
                {
                    pending.HoldLeaf(ownership, next, changedField);
                    return true;
                }
                return TryWriteLeafOutsideBatch(ownership, next, member, changedField, node);
            }
            if (scriptWriteBatch != null)
                ObserveScriptWrites(next.id, node);
            if (!CanWriteLeaf(ownership, next, member, ref node))
                return false;
#if NEO_COMPOSE_PROFILING
            using var marker = LeafWriteMarker.Auto();
#endif
            // Getter watchers hear the write once the grid it re-flattens is
            // current.
            HoldGetterChanges();
            List<NeoTileGridLookupCache>? gridLeaf = null;
            try
            {
                StoreLeaf(ownership, next, node!);
                gridLeaf = InvalidateGridLeaf(next);
                NotifyWritableValueChanged(ownership, next.id, changedField, membershipChanged: false, node: node);
                if (gridLeaf != null)
                    PublishGridLeaf(gridLeaf, ownership, next.id);
            }
            finally
            {
                if (gridLeaf != null)
                    EndGridChange();
                ReleaseGetterChanges();
            }
            return true;
        }

        /// <summary>
        /// <see cref="TryWriteLeaf"/> for a caller that hooks the plan a held
        /// execution commits the leaf with.
        /// </summary>
        internal bool TryWriteLeafTracked(
            NeoValueOwnership ownership, MemberValue next, Member member, string? changedField,
            out NeoWritePlan? pendingPlan, NeoValueNode? node = null)
        {
            pendingPlan = null;
            if (HeldLeafBatch(ownership, next, member, ref node) is { } pending)
            {
                pendingPlan = pending.Plan;
                pendingPlan.SetLeaf(ownership, next, changedField, NeoWritePlan.LeafStage.Script);
                return true;
            }
            return TryWriteLeafOutsideBatch(ownership, next, member, changedField, node);
        }

        // A held execution must prepare its leaf and wiring writes together.
        // Keep the direct leaf fast path for writes outside that batch.
        private NeoWriteBatch? HeldLeafBatch(
            NeoValueOwnership ownership, MemberValue next, Member member, ref NeoValueNode? node)
        {
            if (!CanHoldScriptWrites)
                return null;
            // A pending first pin is already visible to the assignment, but
            // its store has no row yet for CanWriteLeaf to replace.
            if (node is { live: true, save: null } && ownership == NeoValueOwnership.Save && node.id == next.id
                && next is NumberMemberValue or BoolMemberValue && scriptWriteBatch?.Marked(node) == true
                && PendingLeaf(next.id, ownership, node, observe: false) != null && CanPinScalar(node, null, next))
            {
                CheckRowWrite(ownership, next);
                return scriptWriteBatch;
            }
            if (!CanWriteLeaf(ownership, next, member, ref node))
                return null;
            return ScriptWriteBatch(next.id);
        }

        private bool TryWriteLeafOutsideBatch(
            NeoValueOwnership ownership, MemberValue next, Member member, string? changedField, NeoValueNode? node)
        {
            if (scriptWriteBatch != null)
                ObserveScriptWrites(next.id, node);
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
        internal bool CanWriteStructuredLeaf(NeoValueOwnership ownership, MemberValue next, ref NeoValueNode? node, bool unchanged = false)
        {
            if (scriptWriteBatch?.Touches(next.id, node) == true)
            {
                var batch = ReadableLeaves(next.id);
                if (!unchanged && batch?.AdmittedComponent(ownership, next.id) == true)
                    return CanWriteLeaf(ownership, next, null, ref node) && !gridInputs.ContainsKey(next.id);
                if (batch?.Leaf(ownership, next.id) == null)
                    ObserveScriptWrites(next.id, node);
            }
            if (!CanWriteLeaf(ownership, next, null, ref node))
                return false;
            // An existing component kept bit-for-bit cannot move a placement.
            // Recheck the stored row after any pending writes above.
            return unchanged
                ? ReferenceEquals(next, StoredRow(node, ownership)) && node is { subscribers: null }
                    && ownership != NeoValueOwnership.User && !hasListenerSources && OnWritableValueChanged == null
                    && (ownership != PersistedOwnership || OnSaveValueChanged == null)
                    && !GridDependsOn(next.id)
                : !PlacementMayReadLeaf(next);
        }

        /// <summary>
        /// Stores a field write <see cref="CanWriteStructuredLeaf"/> admitted.
        /// Component edits share the scalar overlay. The next component
        /// reads the entire staged row, including previous component edits.
        /// </summary>
        internal void WriteStructuredLeaf(NeoValueOwnership ownership, MemberValue next, NeoValueNode node)
        {
            if (ScriptWriteBatch(next.id) is { } batch)
                batch.HoldLeaf(ownership, next, null, component: true);
            else
                WriteLeafNow(ownership, next, null, node);
        }

        // Structured writes can change a tile or transform before its grid
        // is built. Their owner is a direct edge. Other inputs (such as
        // Enabled on carried tiles) are recorded by the grid that read them.
        internal bool PlacementMayReadLeaf(MemberValue leaf)
        {
            if (gridInputs.ContainsKey(leaf.id))
                return true;
            if (leaf is not (Vector2MemberValue or Vector3MemberValue or ColorMemberValue or SpriteMemberValue))
                return false;
            var parents = RentIdList();
            try
            {
                CollectPlacementParents(leaf.id, parents);
                foreach (string id in parents)
                {
                    var parent = PeekValueRow(id);
                    if (parent is ArrayMemberValue)
                        return true;
                    if (parent is not ObjectMemberValue row)
                        continue;
                    var kinds = WorldKinds(row.classId);
                    if (string.IsNullOrEmpty(row.classId) || HasWorldKind(kinds, "tile") || HasWorldKind(kinds, "placementTile"))
                        return true;
                    if ((HasWorldKind(kinds, "object") || HasWorldKind(kinds, "objectLayerLink")
                        || HasWorldKind(kinds, "tileLayerLink")) && (row.inlineFields != null
                        ? StoresGeometryChild(row, leaf.id) : ClassChildValueId(row, PositionKey) == leaf.id))
                        return true;
                }
                return false;
            }
            finally
            {
                ReturnIdList(parents);
            }
        }

        private static bool StoresGeometryChild(ObjectMemberValue row, string id) =>
            row.StoredFieldId(PositionKey, expand: false) == id
            || row.StoredFieldId("PlacementTiles", expand: false) == id
            || row.StoredFieldId("Children", expand: false) == id;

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
            List<NeoTileGridLookupCache>? gridLeaf = null;
            try
            {
                MemberValue? previous = null;
                if (recordListeners)
                    TryGetValue(ownership, next.id, out previous);
                StoreLeaf(ownership, next, node);
                if (recordListeners)
                    RecordListenerRow(ownership, previous, next);
                gridLeaf = InvalidateGridLeaf(next);
                NotifyWritableValueChanged(ownership, next.id, changedField, membershipChanged: false, node: node);
                if (gridLeaf != null)
                    PublishGridLeaf(gridLeaf, ownership, next.id);
            }
            finally
            {
                if (gridLeaf != null)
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
        /// Whether leaves may commit without a plan's candidate replay and
        /// validation walk: nothing replays, captures or reads a candidate
        /// around the commit, and its pooled scratch is free.
        /// </summary>
        private bool CommitsLeavesDirectly =>
            candidateReplay is null && candidateReadPlan is null && nestedConstructorCapture is null
            && replayAllocationScope is null && replayDefaultGraph is null && !isReplayingVirtualInstance
            && staticInitializationPlans.Count == 0 && !commitScratchInUse;

        /// <summary>
        /// Commits a plan that stages only replacements of leaves its stores
        /// already hold. Such rows change no structure, so the commit skips
        /// the candidate replay and the validation walk. Returns false,
        /// having changed nothing, when the plan needs either.
        /// </summary>
        private bool TryCommitLeaves(NeoWritePlan plan)
        {
            if (!plan.StagesOnlyLeaves || !ReferenceEquals(plan.Client, this)
                || plan.BaseRevision < foreignWriteRevision || !CommitsLeavesDirectly)
                return false;
            foreach (var pair in plan.Rows)
            {
                if (!CanPublishLeaf(pair.Key.ownership, pair.Value, plan.HeldBy != null))
                    return false;
            }
            List<NeoWriteBatch.HeldLeaf> leaves = commitLeavesScratch;
            foreach (var pair in plan.Rows)
                leaves.Add(new NeoWriteBatch.HeldLeaf(pair.Key.ownership, pair.Value!, plan.ChangedField(pair.Key)));
            CommitLeaves(leaves, plan, plan.HeldBy is not null);
            return true;
        }

        /// <summary>
        /// Commits <paramref name="next"/> over the leaf its store holds at
        /// the same id, as a plan whose only staging is that row's
        /// <see cref="StageInPlaceReplacement"/> commits it: now, even while
        /// a script batch is held. Returns false, having stored nothing, when
        /// the write needs the plan.
        /// </summary>
        /// <param name="member">The member <paramref name="next"/> is a value of, if the caller knows it.</param>
        /// <param name="baseRevision">The <see cref="WriteRevision"/> the caller read before it prepared the write.</param>
        /// <param name="committed">Runs where a plan's commit callbacks run: once the row is stored, before any notification.</param>
        internal bool TryReplaceStoredLeaf(
            NeoValueOwnership ownership, MemberValue next, Member? member, long baseRevision,
            INeoPlanCallback? committed = null)
        {
            // The plan resolves the row it replaces, which notes the read.
            NoteValueRead(next.id, scriptWriteBatch != null ? ExistingValueNode(next.id) : null);
            // A virtual root's replacement releases its footprint through the plan.
            if (ownership == NeoValueOwnership.Asset || baseRevision < foreignWriteRevision || !CommitsLeavesDirectly
                || virtualFootprintByRoot.ContainsKey(next.id) || nestedReplayRootsByOwner.ContainsKey(next.id)
                || !ReplacesStoredLeaf(ownership, next, out MemberValue? previous))
                return false;
            // A leaf row owns nothing its replacement would release.
            foreach (var _ in EnumerateOwnedChildLinks(previous, member))
                return false;
            CheckRowWrite(ownership, next);
            if (next.genericBindings is null && next.typeSource is null)
            {
                next.genericBindings = previous.genericBindings;
                next.typeSource = previous.typeSource;
            }
            CommitLeafNow(ownership, next, replacement: true, committed);
            return true;
        }

        /// <summary>The refusals a plan's staging raises for a write of <paramref name="next"/>.</summary>
        internal void CheckRowWrite(NeoValueOwnership ownership, MemberValue next)
        {
            ThrowIfUserWrite(ownership);
            CheckDelegateRow(ownership, next);
            ThrowIfDepartedWrite(next.id);
            ThrowIfConstantWrite(next.id);
        }

        /// <summary>
        /// Commits one checked leaf no plan staged, now, even while a script
        /// batch is held.
        /// </summary>
        private void CommitLeafNow(
            NeoValueOwnership ownership, MemberValue next, bool replacement, INeoPlanCallback? committed)
        {
            NeoScript.NSGetterEvaluator.InvalidateStoredEquality(this, ownership, next.id, next);
            bool held = scriptWriteBatch is not null;
            if (held)
                commitsUnderScriptBatch++;
            List<NeoWriteBatch.HeldLeaf> leaves = commitLeavesScratch;
            leaves.Add(new NeoWriteBatch.HeldLeaf(ownership, next, null));
            try
            {
                CommitLeaves(leaves, null, heldByScript: false, replacement, committed);
            }
            finally
            {
                if (held)
                    commitsUnderScriptBatch--;
            }
        }

        /// <summary>
        /// Whether a script mutation of an option id array can commit
        /// <paramref name="next"/> through <see cref="CommitOptionArrayLeaf"/>
        /// instead of the one-row plan it would otherwise prepare and commit
        /// now: the row replaces <paramref name="current"/>, the row
        /// <paramref name="ownership"/>'s store holds, with nothing but its
        /// ids changed, and nothing replays, captures, reads a candidate or
        /// holds a pending set removal around the write. False, having
        /// changed nothing, when the write needs the plan.
        /// </summary>
        /// <param name="member">The array's member: an option id names no row, so the array is a leaf.</param>
        internal bool CanCommitOptionArrayLeaf(
            NeoValueOwnership ownership, ArrayMemberValue current, ArrayMemberValue next, Member member) =>
            ownership != NeoValueOwnership.Asset
            && member is EnumMember
            && SetRemovals is null
            && CommitsLeavesDirectly
            && scriptWriteBatch?.Touches(next.id) != true
            && !virtualFootprintByRoot.ContainsKey(next.id)
            && !nestedReplayRootsByOwner.ContainsKey(next.id)
            && ReplacesStoredLeaf(ownership, next, out MemberValue? previous, member)
            && ReferenceEquals(previous, current);

        /// <summary>
        /// Commits a write <see cref="CanCommitOptionArrayLeaf"/> admitted,
        /// with the checks and notifications of the plan it replaces. That
        /// plan names no changed field, so neither does this.
        /// </summary>
        /// <param name="committed">Runs where the plan's commit callbacks run.</param>
        internal void CommitOptionArrayLeaf(NeoValueOwnership ownership, ArrayMemberValue next, INeoPlanCallback committed)
        {
            CheckRowWrite(ownership, next);
            CommitLeafNow(ownership, next, replacement: false, committed);
        }

        /// <summary>
        /// Commits the leaves a held batch kept out of its plan, as that plan
        /// would have. Returns false, having changed nothing, when they need
        /// the plan: the batch then stages them into it.
        /// </summary>
        private bool TryCommitHeldLeaves(NeoWriteBatch batch)
        {
            if (batch.HeldLeaves is not { Count: > 0 } leaves || !CommitsLeavesDirectly)
                return false;
            for (int i = 0; i < leaves.Count; i++)
            {
                if (!CanPublishLeaf(leaves[i].Ownership, leaves[i].Row, held: true))
                    return false;
            }
            batch.TakeLeaves();
            commitsUnderScriptBatch++;
            try
            {
                CommitLeaves(leaves, null, heldByScript: true);
            }
            finally
            {
                commitsUnderScriptBatch--;
                batch.ReturnLeaves(leaves);
            }
            ParkLeaves(batch);
            return true;
        }

        private void ParkLeaves(NeoWriteBatch batch)
        {
            // A native read can settle the last leaf before script exit.
            // Only release a successfully drained batch, after callbacks had
            // the chance to stage more writes or start their own batch.
            if (batch.CanParkLeaves)
            {
                if (ReferenceEquals(scriptWriteBatch, batch))
                {
                    batch.pendingIds = null;
                    scriptWriteBatch = null;
                }
                spareLeaves ??= batch;
            }
        }

        /// <summary>
        /// Stores and publishes leaves <see cref="ReplacesStoredLeaf"/>
        /// admitted, in the order <see cref="TryCommitPreparedPlan"/> commits a
        /// plan's rows. It empties <paramref name="leaves"/> before any
        /// notification that can commit again, so a commit a listener makes
        /// finds <see cref="commitLeavesScratch"/> empty.
        /// </summary>
        /// <param name="plan">The plan that staged them, whose callbacks run, if one did.</param>
        /// <param name="heldByScript">Whether a held script batch staged them: its own commits are not foreign to it.</param>
        /// <param name="replacement">Whether they are one in-place replacement no plan staged, which listeners hear as a plan's.</param>
        /// <param name="committed">That replacement's commit callback, if it has one.</param>
        private void CommitLeaves(
            List<NeoWriteBatch.HeldLeaf> leaves, NeoWritePlan? plan, bool heldByScript,
            bool replacement = false, INeoPlanCallback? committed = null)
        {
            commitScratchInUse = true;
            var listenerRows = commitListenerRowsScratch;
            HashSet<(NeoValueOwnership ownership, string valueId)> changed = commitChangedScratch;
            bool batched = false;
            bool held = false;
            userFlushHolds++;
            try
            {
                SavedValueScope? mutableScope = TakeMutableWriteScope();
                bool recordListeners = hasListenerSources;
                bool publishPlan = plan != null;
                for (int i = 0; i < leaves.Count; i++)
                {
                    publishPlan |= !leaves[i].Component;
                    NeoValueOwnership ownership = leaves[i].Ownership;
                    MemberValue next = leaves[i].Row;
                    if (nestedConstructedRows is not null && nestedConstructedRows.TryGetValue(next.id, out var producer))
                        producer.HasExternalWrites = true;
                    if (mutableScope is not null && ownership == NeoValueOwnership.Session)
                        mutableScope.MutableRows.Add(next.id);
                    if (recordListeners)
                    {
                        TryGetValue(ownership, next.id, out MemberValue? previous);
                        if (CurrentChangeSource != NeoChangeSource.External
                            || !NeoSemanticJson.MemberRowsEqual(previous, next, ignoreChangeListeners: true))
                            listenerRows.Add((ownership, previous, next));
                    }
                    changed.Add((ownership, next.id));
                }
                bool persisted = false;
                for (int i = 0; i < leaves.Count; i++)
                {
                    StoreWritableValue(leaves[i].Ownership, leaves[i].Row);
                    persisted |= leaves[i].Ownership == PersistedOwnership;
                }
                if (persisted)
                    PersistedData.updatedAt = NeoTimestamp.Now();
                plan?.MarkInstalled();
                WriteRevision++;
                if (!heldByScript)
                    foreignWriteRevision = WriteRevision;
                BeginChangeBatch();
                batched = true;
                foreach (var row in listenerRows)
                    RecordListenerRow(row.scope, row.before, row.after);
                HoldGetterChanges();
                held = true;
                InvalidateGetterMemoForRows(changed, heldByScript, plan);
                // Component edits publish their rows. A whole-value edit or
                // an actual plan also publishes the batch once.
                if (publishPlan && OnWritableValuesPublished is { } published)
                    published(changed, plan ?? new NeoWritePlan(this));
                plan?.NotifyCommitted();
                // A plan's commit callbacks run here; a replacement's run below, as it always has.
                if (!replacement)
                    committed?.Run();
                if (publishPlan)
                    OnWritableValuesChanged?.Invoke(changed);
                if (replacement)
                {
                    // As a plan's callbacks run: the replacement is recorded even when the callback fails.
                    try
                    {
                        committed?.Run();
                    }
                    finally
                    {
                        RecordListenerReplacement(leaves[0].Ownership, leaves[0].Row.id);
                    }
                }
                using (SuspendContainerNotifications())
                {
                    for (int i = 0; i < leaves.Count; i++)
                        NotifyWritableValueChanged(leaves[i].Ownership, leaves[i].Row.id, leaves[i].ChangedField,
                            membershipChanged: false, plan: plan);
                }
                plan?.NotifyCompleted();
            }
            finally
            {
                changed.Clear();
                listenerRows.Clear();
                leaves.Clear();
                commitScratchInUse = false;
                try
                {
                    if (held)
                        ReleaseGetterChanges();
                }
                finally
                {
                    if (batched)
                        EndChangeBatch();
                    if (--userFlushHolds == 0 && getterChangeHolds == 0)
                        FlushUserChanges();
                }
            }
        }

        /// <summary>
        /// Whether <paramref name="next"/> replaces a leaf of the same shape
        /// that <paramref name="ownership"/>'s store holds, which no placement
        /// validation or grid index reads. A first write over an authored or
        /// saved row joins the store's indexes through the plan.
        /// </summary>
        private bool CanPublishLeaf(NeoValueOwnership ownership, MemberValue? next, bool held)
        {
            if (ReplacesStoredLeaf(ownership, next, out _))
                return true;
            // A pending first override still needs the same sparse placement
            // and default at publication. Otherwise use plan validation.
            return held && ownership == NeoValueOwnership.Save && next is NumberMemberValue or BoolMemberValue
                && CanPinScalar(ExistingValueNode(next.id), null, next);
        }

        /// <param name="previous">The stored row <paramref name="next"/> replaces.</param>
        /// <param name="member">The member <paramref name="next"/> is a value of, which makes an option id array a leaf.</param>
        private bool ReplacesStoredLeaf(
            NeoValueOwnership ownership, MemberValue? next, [NotNullWhen(true)] out MemberValue? previous, Member? member = null)
        {
            previous = null;
            if (ownership == NeoValueOwnership.Asset || next is null || !IsPlainLeaf(next, member))
                return false;
            previous = GetWritableStore(ownership).values.GetValueOrDefault(next.id);
            if (previous is not { IsRemoved: false })
                return false;
            // The plan stamps an unset map key from the row it replaces.
            string? mapKey = string.IsNullOrEmpty(next.mapKey) ? previous.mapKey : next.mapKey;
            if (previous.GetType() != next.GetType() || previous.classId != next.classId
                || previous.containerId != next.containerId || previous.mapKey != mapKey
                || previous.sourceValueId != next.sourceValueId && !CanClearCopiedSource(previous, next)
                || PlacementMayReadLeaf(next))
                return false;
            next.mapKey = mapKey;
            return true;
        }

        /// <summary>
        /// Drops the carried tiles that read the written row, before value
        /// notifications run, so nothing reads the grid stale. When it drops
        /// any, a grid change is pending until <see cref="PublishGridLeaf"/>.
        /// </summary>
        private List<NeoTileGridLookupCache>? InvalidateGridLeaf(MemberValue next)
        {
            // Positions publish through ObjectMove or a full plan.
            if (next is not BoolMemberValue)
                return null;
            string valueId = next.id;
            List<NeoTileGridLookupCache>? affected = null;
            for (var reader = ReadersOf(valueId); reader != null; reader = reader.Next)
                if (reader.Grid.InvalidateLeaf(valueId))
                    (affected ??= new()).Add(reader.Grid);
            if (affected != null)
                BeginGridChange();
            return affected;
        }

        private static void PublishGridLeaf(List<NeoTileGridLookupCache> affected, NeoValueOwnership ownership, string valueId)
        {
            foreach (var cache in affected)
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
            CheckRowWrite(ownership, next);
            if (!CanStageWrites)
                return false;
            if (HasLeafMetadata(next))
                return false;
            // The first write over a virtual (sparse) child materializes it
            // through the plan; from then on the store holds the row. The
            // row's node answers every lookup below.
            if (node is not { live: true } || node.id != next.id)
                node = ValueNode(next.id);
            if (node is null)
                return false;
            MemberValue? authored = node.Asset(data);
            MemberValue? stored = StoredRow(node, ownership);
            MemberValue? previous = stored
                ?? (ownership == NeoValueOwnership.Session ? node.save : null)
                ?? authored;
            if (previous is null)
                return false;
            if (string.IsNullOrEmpty(next.mapKey))
                next.mapKey = previous.mapKey;
            return !previous.IsRemoved && previous.GetType() == next.GetType()
                && previous.classId == next.classId && previous.containerId == next.containerId
                && previous.mapKey == next.mapKey
                && (previous.sourceValueId == next.sourceValueId
                    || stored != null && CommitsLeavesDirectly && CanClearCopiedSource(previous, next)
                        && !gridInputs.ContainsKey(next.id));
        }

        internal static bool IsPlainScalar(MemberValue row) =>
            row is NumberMemberValue or BoolMemberValue
            && row is { typeSource: null, genericBindings: null, valueType: null, comparer: null };

        // Assigning a scalar to a copied field drops its source id, just as
        // StageInPlaceReplacement does. Only a plain, independently stored
        // row can do so without publishing a replacement to plan listeners.
        private bool CanClearCopiedSource(MemberValue previous, MemberValue next) =>
            next.sourceValueId == null && IsPlainScalar(previous) && IsPlainScalar(next)
            && !hasListenerSources && OnWritableValuesPublished == null && OnWritableValuesChanged == null
            && !HasLeafMetadata(previous) && !IsSharedValue(next.id)
            && !virtualFootprintByRoot.ContainsKey(next.id) && !nestedReplayRootsByOwner.ContainsKey(next.id);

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
                if (next is NumberMemberValue or StringMemberValue or BoolMemberValue)
                    scalarReplacements++;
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

        private static bool IsPlainLeaf(MemberValue row, Member? member) =>
            IsLeafRow(row, member) && !HasLeafMetadata(row);

        private static bool HasLeafMetadata(MemberValue row) =>
            row.IsRemoved || row.hasInstanceConstructorId || row.constructorArgs is not null
            || row.instanceVariantId is not null || row.instanceVariantRowValueId is not null
            || row.hasInstanceAppliedVariant || row.copiedChangeListeners is not null;

        private static bool IsLeafRow(MemberValue row, Member? member) => row switch
        {
            NumberMemberValue or StringMemberValue or BoolMemberValue
                or Vector2MemberValue or Vector3MemberValue or ColorMemberValue
                or FileMemberValue or SpriteMemberValue => true,
            ArrayMemberValue => member is EnumMember or LookupMember or DialogueLookupMember,
            _ => false,
        };
    }
}
