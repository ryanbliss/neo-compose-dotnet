// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using UnityEngine;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        internal bool IsPreparingVariant => candidateReplay?.PreparingVariant == true;

        // A variant's Apply closure and declarative override removal form one
        // data edit. Execute against scoped wrappers, then validate the complete
        // graph through the same plan used by ordinary and remote writes.
        internal void PrepareVariantApply(NeoMemberClassWritable receiver,
            Action<NeoMemberClassWritable> apply)
        {
            string? receiverId = receiver.overrideValueId ?? receiver.value?.id;
            var placement = FindVariantPlacement(receiverId);
            using var immediate = new NeoWritePlan.Immediate(this);
            var plan = immediate.Plan;
            var candidate = RentReplay(plan);
            candidate.PreparingVariant = true;
            PreparedVariant? prepared = null;
            if (candidateReplay is not null)
                throw new InvalidOperationException("A candidate graph is already active.");
            candidateReplay = candidate;
            try
            {
                using (ReadCandidate(plan))
                {
                    var scoped = new NeoMemberClassWritable(this, receiver.member,
                        receiver.overrideValueId ?? receiver.value?.id, receiver.ownership, bindsOnRead: true);
                    apply(scoped);
                    if (placement is not null)
                    {
                        var row = ResolveValueRow(receiverId!) as ObjectMemberValue;
                        if (row is null)
                            throw PlacementError("object-variant-placement-removed", $"Variant removed placed object '{receiverId}'.");
                        var (primitive, cells) = placement.Value;
                        var next = primitive.ReadObjectFootprint(row, WorldPlacementOrigin(row.id).origin, null);
                        if (!cells.SetEquals(next))
                            throw PlacementError("object-variant-footprint-changed", $"Variant must preserve the occupied cells of placed object '{receiverId}'.");
                    }
                    foreach (var allocation in candidate.Allocations)
                        plan.Set(NeoValueOwnership.Session, allocation.Value);
                }
                // Keep the root even when its expansion contains nested roots.
                // Commit must prepare the complete variant graph after clearing overrides.
                prepared = candidate.PreparedVariant;
            }
            finally
            {
                candidate.CloseViews();
                candidateReplay = null;
                candidate.Dispose();
            }
            try
            {
                preparedVariant = prepared;
                plan.Commit();
            }
            finally
            {
                preparedVariant = null;
                if (prepared is not null)
                    RecycleExpansion(prepared.Expansion);
            }
        }

        private (NeoReadOnlyTileGridPrimitive primitive, HashSet<Vector2Int> cells)? FindVariantPlacement(string? receiverId)
        {
            if (receiverId is null || !HasWorldKind(ResolveValueRow(receiverId)?.classId, "object"))
                return null;
            if (IndexedGridOf(receiverId, out _) is { } gridId
                && gridLookupCaches[gridId] is { } cacheForGrid
                && cacheForGrid.TryGetIndexedObject(receiverId, out _, out var placed))
                return (cacheForGrid.Primitive, new HashSet<Vector2Int>(placed!.Value.Footprint));
            var visited = new HashSet<string>();
            string id = receiverId;
            while (visited.Add(id))
            {
                if (ResolveValueRow(id) is ObjectMemberValue row
                    && HasWorldKind(NeoGeneratedTypesSupport.ResolveClassValueClassId(this, id, row), "tileGrid"))
                {
                    var primitive = NeoReadOnlyTileGridPrimitive.Resolve(this, id);
                    var cache = primitive.LookupCache;
                    var layers = candidateReadPlan is null ? cache.Primitive : primitive;
                    foreach (string layerId in layers.ResolveObjectLayerIds())
                    {
                        var record = cache.ObjectPlacement(layerId, receiverId);
                        if (record is not null)
                            return (primitive, new HashSet<Vector2Int>(record.Value.Footprint));
                    }
                }
                if (!TryGetGridQueryParent(id, out string? parent, out _))
                    break;
                id = parent;
            }
            return null;
        }

        internal bool DeferVariantAliasRetarget(NeoGeneratedClassValue value, ClassMember member,
            string valueId, NeoValueOwnership ownership)
        {
            CandidateReplay? candidate = candidateReplay;
            if (candidate?.PreparingVariant != true)
                return false;
            foreach (var node in candidate.Nodes.Values)
                if (ReferenceEquals(node, value.BackingNode))
                    return false;
            candidate.Plan.AfterCommit(() => value.RetargetWritableReference(member, valueId, ownership));
            return true;
        }

        private void RefreshPreparedVariant(NeoMemberClassWritable node, ObjectMemberValue root)
        {
            CandidateReplay candidate = candidateReplay!;
            // A variant replays its root for the new selection, and again when
            // its declarative halves clear a pin. A replay must not read the
            // previous one's defaults as stored rows: it would omit them, and
            // Add discards the old ones.
            candidate.Replace(root.id);
            replayingVirtualRootIds.Enter(this, root);
            try
            {
                int version = candidate.Plan.Version;
                long writeRevision = WriteRevision;
                var expansion = ExpandVirtualInstanceRootCore(root, prepareOnly: true);
                candidate.Add(expansion);
                candidate.PreparedVariant = new PreparedVariant(candidate.Plan, version, writeRevision, expansion);
            }
            finally { replayingVirtualRootIds.Remove(root.id); }
            node.RefreshCommittedValue();
            RefreshVirtualWrapperTree(node);
        }

        // The replay validated and applied these overrides already. The
        // second pass only clears stored pins. Prove that an entire answer
        // is virtual before skipping it, including sparse pins below it.
        internal bool HasOnlyVariantDefaults(NeoMemberClass target, NeoMemberClass overrides)
        {
            if (candidateReplay?.PreparedVariant is not { } prepared
                || prepared.Plan.Version != prepared.Version || prepared.WriteRevision != WriteRevision
                || (target.overrideValueId ?? target.value?.id) is not string id
                || overrides.value?.value is not { } fields)
                return false;
            var expansion = prepared.Expansion;
            if (!expansion.ClassChildren.TryGetValue(id, out var links))
                return false;
            foreach (var key in fields.Keys)
                if (!links.TryGetValue(key, out var child) || !EntirelyVirtual(id, child))
                    return false;
            return true;

            bool EntirelyVirtual(string parent, string child)
            {
                if (!expansion.Placements.TryGetValue(child, out var placement)
                    || placement.parentValueId != parent || !expansion.Values.TryGetValue(child, out var row)
                    || row is ArrayMemberValue || row.valueType is not null
                    || TryGetWritableValue(expansion.Ownership[child], child, out _))
                    return false;
                if (row is ObjectMemberValue { value: { } children })
                {
                    if (expansion.ClassChildren.ContainsKey(child))
                        return false;
                    foreach (var field in children.Values)
                        if (field is null || !EntirelyVirtual(child, field))
                            return false;
                }
                return true;
            }
        }

        // The last replay of a variant apply, kept for its commit.
        private PreparedVariant? preparedVariant;

        /// <summary>
        /// A variant apply's final replay of its root, against its plan at
        /// <see cref="Version"/> and the committed graph at
        /// <see cref="WriteRevision"/>. The commit's validation reuses it
        /// rather than replaying the root again when it would read the same
        /// graph.
        /// </summary>
        private sealed class PreparedVariant
        {
            internal readonly NeoWritePlan Plan;
            internal readonly int Version;
            internal readonly long WriteRevision;
            internal readonly PreparedVirtualExpansion Expansion;
            // Virtual rows copy the root's map key, which the commit can stamp in place.
            internal readonly string? MapKey;
            internal readonly Dictionary<string, (ObjectMemberValue root, string? mapKey)> NestedRoots = new();

            internal bool NestedMapKeysMatch()
            {
                foreach (var entry in NestedRoots.Values)
                    if (entry.root.mapKey != entry.mapKey)
                        return false;
                return true;
            }

            internal PreparedVariant(NeoWritePlan plan, int version, long writeRevision, PreparedVirtualExpansion expansion)
            {
                Plan = plan;
                Version = version;
                WriteRevision = writeRevision;
                Expansion = expansion;
                MapKey = expansion.Root.mapKey;
                CaptureNested(expansion);

                void CaptureNested(PreparedVirtualExpansion parent)
                {
                    foreach (var nested in parent.Nested)
                    {
                        NestedRoots.Add(nested.Root.id, (nested.Root, nested.Root.mapKey));
                        CaptureNested(nested);
                    }
                }
            }
        }

        /// <summary>
        /// Whether <paramref name="root"/>'s commit replay would read exactly
        /// what its variant apply's last replay did: the same plan and
        /// committed graph, unchanged since, the same root row and ownership,
        /// and no unrelated expansion in the proposed graph. Nested expansions
        /// captured by the same replay are installed together.
        /// </summary>
        private bool TryReusePreparedVariant(CandidateReplay candidate, ObjectMemberValue root,
            NeoValueOwnership? replayOwnership, NestedReplayBoundary? boundary)
        {
            if (preparedVariant is not { } prepared
                || !ReferenceEquals(prepared.Plan, candidate.Plan)
                || prepared.Version != candidate.Plan.Version
                || prepared.WriteRevision != WriteRevision
                || !ReferenceEquals(prepared.Expansion.Root, root)
                || prepared.MapKey != root.mapKey
                || boundary is not null
                || candidate.Values.Count != 0
                || candidate.Allocations.Count != 0)
                return false;
            NeoValueOwnership ownership = replayOwnership ?? (TryGetValueOwnership(root.id, out var resolved)
                ? resolved : ResolveAuthoredOwnership(root.id, root));
            if (ownership != prepared.Expansion.RootOwnership)
                return false;
            foreach (string id in candidate.AffectedRoots)
            {
                if (id == root.id || prepared.NestedRoots.ContainsKey(id))
                    continue;
                if (virtualFootprintByRoot.ContainsKey(id))
                    return false;
                if (ResolveValueRow(id) is not ObjectMemberValue spine || OverlayingRoot(id, spine) != root.id)
                    return false;
            }
            if (!prepared.NestedMapKeysMatch())
                return false;
            foreach (string nested in prepared.NestedRoots.Keys)
                candidate.Replace(nested);
            candidate.Add(prepared.Expansion);
            return true;

        }
    }
}
