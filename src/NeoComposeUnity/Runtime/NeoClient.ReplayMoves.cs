// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        private void InstallRehomedExpansion(PreparedVirtualExpansion expansion)
        {
            foreach (var pair in expansion.Ownership)
            {
                var slotValue = rowIndex[pair.Key];
                var previous = slotValue.owner;
                if (previous == pair.Value)
                    continue;
                InvalidateListenerOwner(previous, pair.Key);
                InvalidateListenerOwner(pair.Value, pair.Key);
                if (!slotValue.noScriptViews)
                    EvictSharedEvaluationRow(pair.Key);
                slotValue.owner = pair.Value;
                slotValue.noScriptViews = true;
                rowIndex[pair.Key] = slotValue;
                var row = slotValue.row!;
                NoteEffectRowChange(previous, pair.Key, row);
                NoteEffectRowChange(pair.Value, pair.Key, row);
                SyncVirtualValueNode(slotValue.node, row, pair.Value);
            }
            if (virtualClassParentIdsByRoot.TryGetValue(expansion.Root.id, out var parents))
                foreach (var pair in expansion.ClassParentOwnership)
                    parents[pair.Key] = pair.Value;
            foreach (var pair in expansion.Placements)
            {
                var previous = rowIndex[pair.Key].placement!.Value;
                var next = pair.Value;
                if (previous.ownership != next.ownership || previous.parentOwnership != next.parentOwnership)
                    PlaceVirtualClassChild(pair.Key, next);
            }
            if (expansion.Boundary is not null)
                InstallNestedReplayBoundary(expansion.Boundary);
            if (expansion.ListenerDefaults.Count != 0)
            {
                ClearListenerDefaults(expansion.Root.id);
                InstallListenerDefaults(expansion);
            }
        }

        // Moving an unchanged instance between stores changes inherited storage,
        // not its evaluated defaults. Rebuild only the storage indexes.
        private PreparedVirtualExpansion RehomeVirtualExpansion(ObjectMemberValue root, NeoValueOwnership ownership, NeoWritePlan plan)
        {
            var result = TakeExpansion(root);
            result.RootOwnership = ownership;
            var scopes = result.MoveScopes ??= new();
            scopes[root.id] = ownership;
            NeoValueOwnership Scope(string id)
            {
                if (scopes.TryGetValue(id, out var scope))
                    return scope;
                if (TryCommittedPlacement(id, out var slot) && slot.parentValueId != id)
                    scope = ChildOwnership(slot.member, Scope(slot.parentValueId));
                else if (!plan.TryGetOwnership(id, out scope))
                    scope = NeoValueOwnership.Asset;
                scopes[id] = scope;
                return scope;
            }
            if (virtualValueIdsByRoot.TryGetValue(root.id, out var values))
                foreach (string id in values)
                {
                    var scope = Scope(id);
                    var slotValue = rowIndex[id];
                    if (scope != slotValue.owner)
                    {
                        result.Values[id] = slotValue.row!;
                        result.Ownership[id] = scope;
                    }
                }
            if (virtualClassParentIdsByRoot.TryGetValue(root.id, out var parents))
                foreach (string id in parents.Keys)
                {
                    var scope = Scope(id);
                    if (scope != parents[id])
                    {
                        result.ClassChildren[id] = virtualClassChildren[id];
                        result.ClassParentOwnership[id] = scope;
                    }
                }
            if (virtualClassChildIdsByRoot.TryGetValue(root.id, out var children))
                foreach (string id in children)
                {
                    var slot = rowIndex[id].placement!.Value;
                    if (Scope(id) == slot.ownership && Scope(slot.parentValueId) == slot.parentOwnership)
                        continue;
                    result.Placements[id] = new VirtualClassPlacement(slot.address, Scope(id), Scope(slot.parentValueId));
                }
            if (virtualFootprintByRoot.TryGetValue(root.id, out var footprint))
                // A move changes inherited storage only. Keep the existing membership.
                result.Footprint = footprint;
            if (defaultListenerOwnersByExpansion.TryGetValue(root.id, out var owners))
                foreach (var owner in owners)
                    if (defaultChangeListeners.TryGetValue(owner, out var defaults))
                        result.ListenerDefaults[(Scope(owner.ownerId), owner.ownerId)] = defaults.members;
            if (nestedReplayBoundaries.TryGetValue(root.id, out var boundary))
            {
                var copy = new NestedReplayBoundary
                {
                    Root = root,
                    NamespaceRoot = boundary.NamespaceRoot,
                    OwnerRootId = boundary.OwnerRootId,
                    IncomingAnswers = boundary.IncomingAnswers,
                    Ownership = ownership,
                    Path = boundary.Path,
                    IdentityScope = boundary.IdentityScope
                };
                foreach (var field in boundary.Fields)
                    copy.Fields.Add(field.Key, field.Value);
                foreach (var id in boundary.Ids)
                    copy.Ids.Add(id.Key, id.Value);
                result.Boundary = copy;
            }
            if (nestedReplayRootsByOwner.TryGetValue(root.id, out var nested))
                foreach (string id in nested)
                    result.Nested.Add(RehomeVirtualExpansion(nestedReplayBoundaries[id].Root, Scope(id), plan));
            return result;
        }
    }
}
