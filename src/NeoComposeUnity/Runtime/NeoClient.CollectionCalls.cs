// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        /// <summary>
        /// A stored collection whose mutating call is evaluating its arguments.
        /// Replacing its row's contents leaves the ones the call named in
        /// <see cref="replaced"/>.
        /// </summary>
        internal sealed class CollectionCallTarget
        {
            internal NeoValueOwnership ownership;
            internal string valueId;
            internal object? replaced;

            internal CollectionCallTarget(NeoValueOwnership ownership, string valueId)
            {
                this.ownership = ownership;
                this.valueId = valueId;
            }
        }

        /// <summary>
        /// Whether a detached object's list field was replaced while a script
        /// held its list. Until then no list read has to look for one.
        /// </summary>
        internal bool ReleasedDetachedLists
        {
            get; set;
        }

        private readonly List<CollectionCallTarget> collectionCalls = new();

        internal CollectionCallTarget BeginCollectionCall(NeoValueOwnership ownership, string valueId)
        {
            var call = new CollectionCallTarget(ownership, valueId);
            collectionCalls.Add(call);
            return call;
        }

        internal void EndCollectionCall(CollectionCallTarget call) => collectionCalls.Remove(call);

        // An argument can move the receiver into another field or store.
        // Follow the same row transition as a local holding the receiver.
        internal void MoveCalledCollection(NeoValueOwnership source, string sourceId, NeoValueOwnership target, string targetId)
        {
            for (int i = 0; i < collectionCalls.Count; i++)
            {
                var call = collectionCalls[i];
                if (call.replaced is null && call.ownership == source && call.valueId == sourceId)
                {
                    call.ownership = target;
                    call.valueId = targetId;
                }
            }
        }

        internal bool HasCollectionCall(NeoValueOwnership ownership, string valueId)
        {
            foreach (var call in collectionCalls)
                if (call.replaced is null && call.valueId == valueId && call.ownership == ownership)
                    return true;
            return false;
        }

        internal void KeepCalledCollection(NeoValueOwnership ownership, string valueId, object collection)
        {
            foreach (var call in collectionCalls)
                if (call.replaced is null && call.valueId == valueId && call.ownership == ownership)
                    call.replaced = collection;
        }

        // The same, for lists whose owner has no row yet. Calls nest, so they
        // end in reverse order.
        private readonly List<(NeoScriptObject owner, int slot, object?[]? replaced)> detachedListCalls = new();

        internal void BeginDetachedListCall(NeoScriptObject owner, int slot) =>
            detachedListCalls.Add((owner, slot, null));

        /// <summary>Ends the innermost call. Returns the list it named when its slot no longer holds it.</summary>
        internal object?[]? EndDetachedListCall()
        {
            int last = detachedListCalls.Count - 1;
            object?[]? replaced = detachedListCalls[last].replaced;
            detachedListCalls.RemoveAt(last);
            return replaced;
        }

        internal bool HasDetachedListCall(NeoScriptObject owner, int slot)
        {
            foreach (var call in detachedListCalls)
                if (call.replaced is null && call.slot == slot && ReferenceEquals(call.owner, owner))
                    return true;
            return false;
        }

        internal void KeepCalledDetachedList(NeoScriptObject owner, int slot, object?[] entries)
        {
            for (int index = 0; index < detachedListCalls.Count; index++)
            {
                var call = detachedListCalls[index];
                if (call.replaced is null && call.slot == slot && ReferenceEquals(call.owner, owner))
                    detachedListCalls[index] = (owner, slot, entries);
            }
        }
    }
}
